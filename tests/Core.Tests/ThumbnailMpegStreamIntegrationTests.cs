using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Thumbnails;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-358 (SPEC-005 I39) - the picture of an MPEG program stream (.mpg, .vob) and of an MPEG video elementary stream (.m2v, .m1v) is the
/// frame at the time, on real media.
///
/// <para><b>The repro</b> is a 10 s, 30 fps <c>testsrc</c> clip in MPEG-2 with B-frames and a keyframe every 2 s. A program stream's input
/// seek lands on the keyframe after the time (a hover at 1 s showed frame 60, not 30), and an elementary stream has no timestamps to seek
/// by: its grab showed the keyframe one group before (frame 0 at 1 s), and frame 60 at 0 s. The references are the grab's own JPEG args
/// with the frame picked by INDEX, so neither side of the comparison seeks.</para>
/// </summary>
public sealed class ThumbnailMpegStreamIntegrationTests : IDisposable
{
    private const int Width = 320;
    private const int Fps = 30;

    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public ThumbnailMpegStreamIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t358-" + Guid.NewGuid().ToString("N"));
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

    private static FfmpegRunner Runner() => new(Locator());

    /// <summary>The service as the app wires it: the shared probe is the start-time source (<c>MainViewModel</c>).</summary>
    private FfmpegThumbnailService NewService(MediaProbe probe) => new(
        Runner(),
        Path.Combine(_dir, "thumbs"),
        startTimeOf: async (path, ct) => (await probe.ProbeAsync(path, ct)) is ProbeResult.ProbeSucceeded ok ? ok.Info.StartTime : null);

    private static MediaProbe Probe() => new(new FfprobeRunner(Locator()));

    /// <summary>
    /// A 10 s, 30 fps clip with a keyframe every 2 s. A name ending in <c>.m2v</c> or <c>.m1v</c> is the video alone, as an elementary
    /// stream; every other name is a program stream with sound. <c>.m1v</c> and <c>vcd</c> names are MPEG-1.
    /// </summary>
    private async Task<string> MakeAsync(string name)
    {
        var path = Path.Combine(_dir, name);
        var extension = Path.GetExtension(name).ToLowerInvariant();
        var elementary = extension is ".m2v" or ".m1v";
        var codec = extension == ".m1v" || name.StartsWith("vcd", StringComparison.Ordinal) ? "mpeg1video" : "mpeg2video";

        var args = FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", $"testsrc=size=320x240:rate={Fps}:duration=10");
        if (!elementary)
        {
            args.Raw("-f", "lavfi", "-i", "sine=frequency=440:duration=10");
        }

        args.Raw("-c:v", codec, "-g", "60", "-bf", "2", "-sc_threshold", "1000000000", "-q:v", "2", "-pix_fmt", "yuv420p");
        if (elementary)
        {
            args.Raw("-f", codec);
        }
        else
        {
            args.Raw("-c:a", "mp2", "-shortest", "-f", extension == ".vob" ? "vob" : "mpeg");
        }

        var run = await Runner().RunAsync(args.Output(path));
        run.ExitCode.Should().Be(0, "the fixture must be produced before anything is asserted: " + run.StdErrText);
        return path;
    }

    /// <summary>
    /// The index of the first frame at or after <paramref name="time"/>, counted from the format start time (zero for an elementary
    /// stream, which has none): what "the source's frame at that time" means.
    /// </summary>
    private static int ExpectedFrame(MediaInfo info, TimeSpan time)
    {
        var videoStart = info.VideoStreams[0].StartTime ?? info.StartTime;
        var seconds = (info.StartTime + time - videoStart).TotalSeconds;
        return seconds <= 0 ? 0 : (int)Math.Ceiling(seconds * Fps - 1e-3);
    }

    private async Task<string> ReferenceByIndexAsync(string source, int frameIndex)
    {
        var output = Path.Combine(_dir, $"ref-{frameIndex}-{Guid.NewGuid():N}.jpg");
        var select = $"select=eq(n\\,{frameIndex.ToString(CultureInfo.InvariantCulture)}),setpts=PTS-STARTPTS,scale={Width}:-1";
        var run = await Runner().RunAsync(FfmpegArgs.ForFfmpeg()
            .Input(source)
            .Raw("-frames:v", "1")
            .Raw("-vf", select)
            .Raw("-y")
            .Output(output));
        run.ExitCode.Should().Be(0, run.StdErrText);
        File.Exists(output).Should().BeTrue();
        return output;
    }

    private static string Md5(string path) => Convert.ToHexString(MD5.HashData(File.ReadAllBytes(path)));

    private static readonly Regex Average = new(@"PSNR .*average:(?<avg>[0-9.]+|inf)", RegexOptions.Compiled);

    /// <summary>md5-identical, or a PSNR of at least 50 dB (the same fallback as the exact-grab tests).</summary>
    private async Task<bool> SameFrameAsync(string a, string b, string what)
    {
        if (Md5(a) == Md5(b))
        {
            return true;
        }

        var run = await Runner().RunAsync(FfmpegArgs.ForFfmpeg().Input(a).Input(b).Raw("-lavfi", "[0:v][1:v]psnr", "-f", "null").Output("-"));
        var line = run.StdErrTail.LastOrDefault(l => Average.IsMatch(l));
        var db = line is null ? 0d : Average.Match(line).Groups["avg"].Value is "inf" ? 100d : double.Parse(Average.Match(line).Groups["avg"].Value, CultureInfo.InvariantCulture);
        _output.WriteLine($"{what}: not md5-identical, PSNR {db:0.0} dB");
        return db >= 50d;
    }

    private async Task AssertShowsFrameAsync(string source, MediaProbe probe, string? picture, TimeSpan time)
    {
        var info = ((ProbeResult.ProbeSucceeded)await probe.ProbeAsync(source)).Info;
        var wanted = ExpectedFrame(info, time);
        var what = $"{Path.GetFileName(source)} at {time.TotalSeconds:0.###} s vs frame {wanted}";

        picture.Should().NotBeNull(what);
        var reference = await ReferenceByIndexAsync(source, wanted);
        (await SameFrameAsync(picture!, reference, what)).Should().BeTrue(what);
    }

    private async Task HoverShowsTheFrameAsync(string name, int seconds)
    {
        RequireBinaries();
        var src = await MakeAsync(name);
        var probe = Probe();
        var time = TimeSpan.FromSeconds(seconds);

        var picture = await NewService(probe).GetThumbnailAsync(src, time, Width, CancellationToken.None);

        await AssertShowsFrameAsync(src, probe, picture, time);
    }

    // serves-spec: SPEC-005#I39 - the repro, written first. Before the fix a program stream showed the keyframe after the time (frame 60
    // at 1 s, 120 at 3 s). 0 and 2 s are the boundary cells, a frame that IS a keyframe, which were already right. The name does not
    // decide: a program stream under .mpeg or .dat is read the same way.
    [Trait("serves-spec", "SPEC-005")]
    [SkippableTheory]
    [InlineData("src.mpg", 0)]
    [InlineData("src.mpg", 1)]
    [InlineData("src.mpg", 2)]
    [InlineData("src.mpg", 3)]
    [InlineData("src.mpg", 5)]
    [InlineData("src.mpg", 7)]
    [InlineData("src.vob", 1)]
    [InlineData("src.vob", 5)]
    [InlineData("vcd.mpg", 3)]
    [InlineData("src.dat", 3)]
    public Task OnAProgramStream_AHover_ShowsTheFrameAtTheTime(string name, int seconds) => HoverShowsTheFrameAsync(name, seconds);

    // serves-spec: SPEC-005#I39 - before the fix an elementary stream showed frame 60 at 0 s and the keyframe one group before later
    // (frame 0 at 1 s, 60 at 3 s).
    [Trait("serves-spec", "SPEC-005")]
    [SkippableTheory]
    [InlineData("src.m2v", 0)]
    [InlineData("src.m2v", 1)]
    [InlineData("src.m2v", 3)]
    [InlineData("src.m2v", 5)]
    [InlineData("src.m2v", 7)]
    [InlineData("src.m1v", 1)]
    [InlineData("src.m1v", 5)]
    public Task OnAnElementaryStream_AHover_ShowsTheFrameAtTheTime(string name, int seconds) => HoverShowsTheFrameAsync(name, seconds);

    // serves-spec: SPEC-005#I39 - under 0.13 s an input seek aims before the file: a program stream showed its first frame for a later
    // time, an elementary stream frame 60.
    [Trait("serves-spec", "SPEC-005")]
    [SkippableTheory]
    [InlineData("src.mpg", 0.05)]
    [InlineData("src.mpg", 0.1)]
    [InlineData("src.vob", 0.1)]
    [InlineData("src.m2v", 0)]
    [InlineData("src.m2v", 0.05)]
    [InlineData("src.m2v", 0.1)]
    public async Task APictureNearTheStart_IsTheSourcesFrameAtThatTime(string name, double seconds)
    {
        RequireBinaries();
        var src = await MakeAsync(name);
        var probe = Probe();
        var time = TimeSpan.FromSeconds(seconds);

        var picture = await NewService(probe).GetExactThumbnailAsync(src, time, Width, CancellationToken.None);

        await AssertShowsFrameAsync(src, probe, picture, time);
    }


    // serves-spec: SPEC-005#I39 - T-361: from the seek offset on, an exact request between two keyframes showed the next keyframe (frame 60
    // at 1 s on .mpg and .vob).
    [Trait("serves-spec", "SPEC-005")]
    [SkippableTheory]
    [InlineData("src.mpg", 1)]
    [InlineData("src.mpg", 3)]
    [InlineData("src.mpg", 5)]
    [InlineData("src.vob", 1)]
    [InlineData("vcd.mpg", 3)]
    public async Task OnAProgramStream_AnExactRequestBetweenKeyframes_ShowsTheFrameAtTheTime(string name, int seconds)
    {
        RequireBinaries();
        var src = await MakeAsync(name);
        var probe = Probe();
        var time = TimeSpan.FromSeconds(seconds);

        var picture = await NewService(probe).GetExactThumbnailAsync(src, time, Width, CancellationToken.None);

        await AssertShowsFrameAsync(src, probe, picture, time);
    }

    // serves-spec: SPEC-005#I32 - a keyframe's own time minus the start (a lossless cut's picture) still shows that keyframe.
    [Trait("serves-spec", "SPEC-005")]
    [SkippableTheory]
    [InlineData("src.mpg", 1)]
    [InlineData("src.mpg", 2)]
    [InlineData("src.mpg", 4)]
    [InlineData("src.vob", 2)]
    public async Task OnAProgramStream_AnExactRequestAtAKeyframesOwnTime_ShowsThatKeyframe(string name, int group)
    {
        RequireBinaries();
        var src = await MakeAsync(name);
        var probe = Probe();
        var info = ((ProbeResult.ProbeSucceeded)await probe.ProbeAsync(src)).Info;
        var keyframe = (info.VideoStreams[0].StartTime ?? info.StartTime) + TimeSpan.FromSeconds(2 * group);
        var time = info.ToSeekOffset(keyframe);

        var picture = await NewService(probe).GetExactThumbnailAsync(src, time, Width, CancellationToken.None);

        await AssertShowsFrameAsync(src, probe, picture, time);
    }
}
