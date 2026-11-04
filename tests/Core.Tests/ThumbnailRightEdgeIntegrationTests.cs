using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Thumbnails;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-229 (G-059, SPEC-005 I37) on real media, a synthetic whole-second clip this class generates itself: the right end of the scrub bar maps
/// to <c>time == duration</c>, which the bucketed grab floors to <c>floor(duration)</c>, and a file whose last video frame comes before that
/// second has no frame there - ffmpeg exits non-zero and writes nothing, so the popup showed no picture at the very edge, and the flagged
/// run and its unflagged retry both ran for nothing. The hover view model now asks for <see cref="ThumbnailTimes.ClampBeforeEnd"/> of the
/// time, which floors to the last second the file has; this class asserts what the service answers for exactly that request, and what it
/// answers for the unclamped one (the premise).
/// </summary>
public sealed class ThumbnailRightEdgeIntegrationTests : IDisposable
{
    private const int Width = 160;

    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-t229-real-" + Guid.NewGuid().ToString("N"));

    public ThumbnailRightEdgeIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private void Require()
    {
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    private static FfmpegBinaryLocator Locator() => new(
        ffmpegOverride: FfmpegTestBinaries.FfmpegRequired, ffprobeOverride: FfmpegTestBinaries.FfprobeRequired);

    private static MediaProbe Probe() => new(new FfprobeRunner(Locator()));

    private FfmpegThumbnailService Service(IFfmpegRunner runner)
    {
        var probe = Probe();
        return new FfmpegThumbnailService(
            runner,
            Path.Combine(_dir, "cache-" + Guid.NewGuid().ToString("N")),
            TimeSpan.FromSeconds(1),
            128,
            async (path, ct) => await probe.ProbeAsync(path, ct) is ProbeResult.ProbeSucceeded ok ? ok.Info.StartTime : null);
    }

    private sealed class RecordingRunner : IFfmpegRunner
    {
        private readonly IFfmpegRunner _inner;

        public RecordingRunner(IFfmpegRunner inner) => _inner = inner;

        public int Runs { get; private set; }

        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            Runs++;
            return _inner.RunAsync(args, totalDuration, progress, ct);
        }
    }

    /// <summary>A 12 s, 30 fps H.264 + AAC MP4 (the last video frame is at 11.967 s) and the duration the app would hand the hover.</summary>
    private async Task<(string Clip, TimeSpan Duration)> WholeSecondClipAsync()
    {
        var clip = await SmartCutJointIntegrityTests.MakeFixtureAsync(
            _dir, "whole.mp4", 12, 30, "-c:v", "libx264", "-g", "60", "-keyint_min", "60", "-sc_threshold", "0");
        var probed = (ProbeResult.ProbeSucceeded)await Probe().ProbeAsync(clip);
        probed.Info.StartTime.Should().Be(TimeSpan.Zero, "precondition: the ffmpeg default MP4 starts at exactly 0");
        probed.Info.Duration.Should().BeCloseTo(TimeSpan.FromSeconds(12), TimeSpan.FromMilliseconds(50), "precondition: a whole-second file");
        return (clip, probed.Info.Duration);
    }

    // serves-spec: SPEC-005#I37 - the repro written first: the request the hover makes at the very right edge (the end clamped, as the view
    // model clamps it) is answered with a picture of the file's last second, 160 px wide, in ONE run - the unclamped edge failed its flagged
    // run and then its unflagged retry, two processes for nothing - and a hover in the middle of the file is unchanged.
    [Trait("serves-spec", "SPEC-005")]
    [SkippableFact]
    public async Task TheRightEdgeOfAWholeSecondMp4_ShowsItsLastSecond_InOneRun()
    {
        Require();
        var (clip, duration) = await WholeSecondClipAsync();
        var runner = new RecordingRunner(new FfmpegRunner(Locator()));
        var service = Service(runner);

        var edge = ThumbnailTimes.ClampBeforeEnd(duration, duration);
        var picture = await service.GetThumbnailAsync(clip, edge, Width, CancellationToken.None);

        _output.WriteLine($"edge {edge.TotalSeconds:0.###} s of {duration.TotalSeconds:0.###} s: picture {(picture is null ? "none" : Path.GetFileName(picture))} · runs {runner.Runs}");
        picture.Should().NotBeNull("the clamped right edge floors to 11 s, where the file has frames");
        JpegWidth.Read(picture!).Should().Be(Width);
        runner.Runs.Should().Be(1, "a grab that finds its frame is one run - the failed edge cost the flagged run and the unflagged retry");

        var middle = await service.GetThumbnailAsync(clip, TimeSpan.FromSeconds(5.4), Width, CancellationToken.None);
        middle.Should().NotBeNull("a hover in the middle of the file is unchanged");
        runner.Runs.Should().Be(2);
    }

    // serves-spec: SPEC-005#I37 - the premise of the clamp, kept visible: the unclamped edge (the bucket floor(duration) = 12 s, past the
    // last frame at 11.967 s) has no picture, and costs two runs. A newer ffmpeg that serves the end makes the clamp unnecessary and the
    // test skip, never fail.
    [Trait("serves-spec", "SPEC-005")]
    [SkippableFact]
    public async Task TheUnclampedRightEdgeOfAWholeSecondMp4_HasNoPicture_AndCostsTwoRuns()
    {
        Require();
        var (clip, duration) = await WholeSecondClipAsync();
        var runner = new RecordingRunner(new FfmpegRunner(Locator()));
        var service = Service(runner);

        var picture = await service.GetThumbnailAsync(clip, duration, Width, CancellationToken.None);

        _output.WriteLine($"unclamped edge {duration.TotalSeconds:0.###} s: picture {(picture is null ? "none" : "served")} · runs {runner.Runs}");
        Skip.If(picture is not null, "this ffmpeg serves a picture at the end of the file, so the clamp is no longer needed for it");
        picture.Should().BeNull();
        runner.Runs.Should().Be(2, "the flagged run and its unflagged retry both found nothing");
    }
}
