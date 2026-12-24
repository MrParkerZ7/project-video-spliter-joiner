using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-351 (SPEC-001 I72) - the head of an Exact cut into an MXF file. Real ffmpeg, synthetic media.
///
/// <para><b>The defect.</b> The head is encoded by x264 <c>veryfast</c>, which writes B-frames, and ffmpeg's MXF writer gets
/// the times of B-frames wrong. Over a source that has none, a cut reported Done printed "non monotonically increasing dts"
/// lines on a full decode, and the head's pictures carried times out of order.</para>
///
/// <para><b>The fix under test.</b> A head written into an MXF file gets no B-frames when the source has none. A source that
/// has them keeps them in the head: it prints those lines before any cut, and a head without them over such a copied part
/// printed twenty times as many.</para>
/// </summary>
public sealed class SmartCutMxfHeadIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public SmartCutMxfHeadIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t351-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private void RequireBinaries()
    {
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    private static FfmpegBinaryLocator Locator() => new(
        ffmpegOverride: FfmpegTestBinaries.Ffmpeg, ffprobeOverride: FfmpegTestBinaries.Ffprobe);

    private static MediaProbe Probe() => new(new FfprobeRunner(Locator()));

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    /// <summary>12 s of H.264 at 25 fps with a keyframe every 2 s and one PCM sound track, in MXF.</summary>
    private async Task<string> MakeMxfAsync(int bFrames, string sound = "pcm_s16le")
    {
        var path = Path.Combine(_dir, $"source-bf{bFrames}-{sound}.mxf");
        var run = await new FfmpegRunner(Locator()).RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=12:size=320x240:rate=25")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=12")
            .Raw("-c:v", "libx264", "-bf", bFrames.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Raw("-g", "50", "-keyint_min", "50", "-sc_threshold", "0", "-pix_fmt", "yuv420p")
            .Raw("-c:a", sound)
            .Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    private async Task<(SmartCutResult Result, SmartCutJointTiming.RecordingRealRunner Runner)> CutAsync(
        string source, double start, double end)
    {
        var dest = Path.Combine(_dir, "out", $"cut-{start}-{Path.GetFileName(source)}");
        var runner = new SmartCutJointTiming.RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));
        var result = await new SmartCutEngine(runner, Probe()).CutAsync(source, S(start), S(end), dest);
        _output.WriteLine($"start {start}: {result.Strategy}, fellBack {result.FellBack} ({result.FallbackReason})");
        return (result, runner);
    }

    // serves-spec: SPEC-001#I72 - the repro, written first (T-351): a source without B-frames, cut inside a GOP (a head and a
    // copied part) and inside the last GOP (the whole range re-encoded), decodes with no line at all.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(3.0, 9.0, SmartCutStrategy.HeadReencode, 150, "pcm_s16le")]
    [InlineData(11.0, 11.8, SmartCutStrategy.FullReencode, 20, "pcm_s16le")]
    [InlineData(3.0, 9.0, SmartCutStrategy.HeadReencode, 150, "pcm_s24le")] // T-344: the gate admits 24-bit PCM
    public async Task AnExactCut_OfAnMxfFileWithoutBFrames_DecodesWithNoLine(
        double start, double end, SmartCutStrategy strategy, int frames, string sound)
    {
        RequireBinaries();
        var source = await MakeMxfAsync(bFrames: 0, sound);
        (await SmartCutJointIntegrity.DecodeAsync(source)).Lines.Should().BeEmpty("precondition: the source is clean");

        var (result, _) = await CutAsync(source, start, end);

        result.Strategy.Should().Be(strategy);
        result.FellBack.Should().BeFalse(result.FallbackReason);
        var decode = await SmartCutJointIntegrity.DecodeAsync(result.OutputPath!);
        decode.Lines.Should().BeEmpty("the cut must decode as cleanly as its source");
        var times = await ((IVideoFrameProbe)Probe()).GetVideoFrameTimesAsync(result.OutputPath!, TimeSpan.Zero, S(12));
        times.Should().HaveCount(frames);
        times.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();

        if (strategy == SmartCutStrategy.HeadReencode)
        {
            var joint = await SmartCutJointIntegrity.CheckAsync(
                result.OutputPath!, source, S(start), S(4), Path.Combine(_dir, "md5"), end: S(end));
            _output.WriteLine(joint.Describe());
            joint.Passes.Should().BeTrue(joint.Describe());
        }
    }

    // serves-spec: SPEC-001#I72 - a source with B-frames prints lines before any cut; its head keeps B-frames, and the cut
    // prints no more lines than the source does.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactCut_OfAnMxfFileWithBFrames_PrintsNoMoreThanItsSource()
    {
        RequireBinaries();
        var source = await MakeMxfAsync(bFrames: 2);
        var before = (await SmartCutJointIntegrity.DecodeAsync(source)).Lines.Count;

        var (result, runner) = await CutAsync(source, 3, 9);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        runner.Commands[0].Should().NotContain("-bf");
        var after = (await SmartCutJointIntegrity.DecodeAsync(result.OutputPath!)).Lines;
        _output.WriteLine($"source {before} lines, cut {after.Count}");
        after.Count.Should().BeLessThanOrEqualTo(before);
    }

    // serves-spec: SPEC-001#I72 - which heads are written without B-frames: an MXF file, from a source that has none. Every
    // other head is as it was.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("head.mxf", 0, true)]
    [InlineData("head.MXF", 0, true)]
    [InlineData("head.mxf", 2, false)]
    [InlineData("head.mxf", null, false)]
    [InlineData("head.mp4", 0, false)]
    [InlineData("head.mov", 0, false)]
    public void HeadReencode_TurnsBFramesOff_OnlyForAnMxfHeadOfASourceWithout(string head, int? videoDelay, bool off)
    {
        var video = new StreamInfo(0, "h264", "video", 320, 240, "yuv420p", null, null, "1/25", VideoDelay: videoDelay);
        var info = new MediaInfo(S(12), "mxf", new List<StreamInfo> { video }, Array.Empty<StreamInfo>());

        var tokens = SmartCutArgsBuilder.HeadReencode(@"C:\v\clip.mxf", S(3), S(4), info, "libx264", @"C:\v\" + head)
            .ToList().ToList();

        if (off)
        {
            tokens.Should().ContainInConsecutiveOrder("-bf", "0");
        }
        else
        {
            tokens.Should().NotContain("-bf");
        }
    }
}
