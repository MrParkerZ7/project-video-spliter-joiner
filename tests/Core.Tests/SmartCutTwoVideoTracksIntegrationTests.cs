using FluentAssertions;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-345 (SPEC-001 I71) - an Exact cut of a file with two video tracks (a dual-lens camera, say). Real ffmpeg, synthetic media.
///
/// <para><b>The defect.</b> The head command re-encodes every video track with the first one's size and pixel format, and the
/// keyframes are the first track's. A cut reported Done then printed "non monotonically increasing dts" lines for the second
/// track on a full decode, with its keyframes on the same instants as the first one's and off them. A cut that only trims the
/// end re-encodes nothing and decoded cleanly.</para>
///
/// <para><b>The fix under test.</b> A cut that would re-encode a source with more than one video track falls back to the
/// lossless cut with <see cref="SmartCutArgsBuilder.ManyVideoTracksReason"/>, before any ffmpeg run; the end trim is as it was.</para>
/// </summary>
public sealed class SmartCutTwoVideoTracksIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public SmartCutTwoVideoTracksIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t345-" + Guid.NewGuid().ToString("N"));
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

    /// <summary>
    /// 12 s, two H.264 video tracks of different sizes and one AAC track. The first track has a keyframe every 2 s;
    /// the second every <paramref name="secondGop"/> frames at 25 fps (50 = the same instants as the first).
    /// </summary>
    private async Task<string> MakeSourceAsync(int secondGop)
    {
        var path = Path.Combine(_dir, $"two-video-{secondGop}.mp4");
        var gop = secondGop.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var run = await new FfmpegRunner(Locator()).RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=12:size=320x240:rate=30")
            .Raw("-f", "lavfi", "-i", "testsrc2=duration=12:size=160x120:rate=25")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:duration=12")
            .Raw("-map", "0:v", "-map", "1:v", "-map", "2:a")
            .Raw("-c:v", "libx264", "-bf", "2", "-sc_threshold", "0", "-pix_fmt", "yuv420p")
            .Raw("-g:v:0", "60", "-keyint_min:v:0", "60")
            .Raw("-g:v:1", gop, "-keyint_min:v:1", gop)
            .Raw("-c:a", "aac")
            .Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    // serves-spec: SPEC-001#I71 - the boundary of the count: one track is not many, and a cover picture, which the probe lists
    // among the video streams, is not a track.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(1, false, false)]
    [InlineData(1, true, false)]
    [InlineData(2, false, true)]
    [InlineData(2, true, true)]
    public void HasManyVideoTracks_CountsRealVideoTracksOnly(int tracks, bool cover, bool many)
    {
        var streams = Enumerable.Range(0, tracks)
            .Select(i => new StreamInfo(i, "h264", "video", 320, 240, "yuv420p", null, null, "1/30"))
            .ToList();
        if (cover)
        {
            streams.Add(new StreamInfo(tracks, "mjpeg", "video", 160, 120, "yuvj420p", null, null, "1/90000", IsCoverPicture: true));
        }

        var info = new MediaInfo(S(12), "mov,mp4,m4a,3gp,3g2,mj2", streams, Array.Empty<StreamInfo>());

        SmartCutArgsBuilder.HasManyVideoTracks(info).Should().Be(many);
    }

    // serves-spec: SPEC-001#I71 - the repro, written first (T-345): a start inside a GOP (a head re-encode) and a start in the
    // last GOP (the whole range re-encoded) are handed to the lossless cut with the reason, before ffmpeg runs.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(40, 3.0, 9.0, SmartCutStrategy.HeadReencode)]
    [InlineData(50, 3.0, 9.0, SmartCutStrategy.HeadReencode)]
    [InlineData(40, 11.0, 11.8, SmartCutStrategy.FullReencode)]
    public async Task AnExactCutThatReencodes_OfATwoVideoTrackFile_FallsBack_BeforeAnyRun(
        int secondGop, double start, double end, SmartCutStrategy strategy)
    {
        RequireBinaries();
        var src = await MakeSourceAsync(secondGop);
        var dest = Path.Combine(_dir, "out", "cut.mp4");
        var runner = new SmartCutJointTiming.RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));

        var result = await new SmartCutEngine(runner, Probe()).CutAsync(src, S(start), S(end), dest);

        _output.WriteLine($"gop {secondGop}, start {start}: {result.Strategy}, fellBack {result.FellBack} ({result.FallbackReason})");
        result.Strategy.Should().Be(strategy, "precondition: the cut would re-encode");
        result.FellBack.Should().BeTrue();
        result.FallbackReason.Should().Be(SmartCutArgsBuilder.ManyVideoTracksReason);
        result.EndSnapped.Should().BeFalse();
        runner.Commands.Should().BeEmpty("nothing is encoded for a cut that is not made");
        File.Exists(dest).Should().BeFalse();
    }

    // serves-spec: SPEC-001#I71 - the other side of the line: a start on a keyframe re-encodes nothing, so the end is still cut
    // where it was asked and the file decodes with no line.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(40)]
    [InlineData(50)]
    public async Task AnEndTrim_OfATwoVideoTrackFile_IsStillExact_AndDecodesCleanly(int secondGop)
    {
        RequireBinaries();
        var src = await MakeSourceAsync(secondGop);
        var dest = Path.Combine(_dir, "out", "cut.mp4");

        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), Probe()).CutAsync(src, S(4), S(9), dest);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        var (_, lines) = await SmartCutJointIntegrity.DecodeAsync(dest);
        lines.Should().BeEmpty("a cut reported Done decodes with no line");
    }

    // serves-spec: SPEC-001#I71 / SPEC-011 - the Bulk row of such a file ends Done by the lossless cut, says why, and keeps both
    // video tracks.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactRow_OfATwoVideoTrackFile_IsDoneByTheLosslessCut_SaysWhy_AndKeepsBothTracks()
    {
        RequireBinaries();
        var src = await MakeSourceAsync(40);
        var dest = Path.Combine(_dir, "trimmed", "cut.mp4");
        var runner = new FfmpegRunner(Locator());
        var probe = Probe();
        var logs = new ErrorLogWriter(Path.Combine(_dir, "logs")); // never %LOCALAPPDATA%
        var split = new SplitEngine(runner, probe, logs, new FakeDiskSpaceProbe(long.MaxValue));
        var batch = new BulkTrimEngine(
            split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue), new SmartCutEngine(runner, probe), null);

        var row = (await batch.RunAsync(
            new[] { new BulkTrimItem(src, S(3), S(9), dest) },
            new BulkTrimOptions(Precision: CutPrecision.Exact))).Items.Single();

        row.Outcome.Should().Be(ItemOutcome.Done, row.Error?.Message);
        row.Warnings.Should().Contain(w =>
            w.StartsWith(BulkTrimEngine.ExactFallbackPrefix) && w.Contains(SmartCutArgsBuilder.ManyVideoTracksReason));
        var made = (await probe.ProbeAsync(dest)).Should().BeOfType<ProbeResult.ProbeSucceeded>().Subject.Info;
        made.VideoStreams.Should().HaveCount(2, "the lossless cut carries every track");
        var (decoderErrors, lines) = await SmartCutJointIntegrity.DecodeAsync(dest);
        foreach (var line in lines.Take(8))
        {
            _output.WriteLine(line);
        }

        decoderErrors.Should().Be(0);
    }
}
