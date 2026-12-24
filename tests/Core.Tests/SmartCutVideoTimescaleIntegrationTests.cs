using System.Globalization;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;
using static VideoSplitJoiner.Core.Tests.SmartCutJointTiming;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-364 (SPEC-001 I44) - an Exact cut of an MP4 or QuickTime file holds every picture at its own time whatever the video
/// timescale of the file is. The head was written on ffmpeg's own clock and the concat demuxer does not convert the source's
/// times to it, so the copied part of a 90 kHz, 30000 or 600 file was stretched or squeezed and the cut reported done.
/// </summary>
public sealed class SmartCutVideoTimescaleIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public SmartCutVideoTimescaleIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t364-" + Guid.NewGuid().ToString("N"));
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

    private async Task<string> RunAsync(FfmpegArgs args, string path)
    {
        var run = await new FfmpegRunner(Locator()).RunAsync(args.Output(path));
        run.ExitCode.Should().Be(0, "the fixture must be produced before anything is asserted: " + run.StdErrText);
        return path;
    }

    /// <summary>12 s of B-frame video with a 2 s GOP, remuxed to the given video timescale (no packet is re-encoded).</summary>
    private async Task<string> MakeAsync(string extension, int timescale, string rate, string video, bool sound)
    {
        var args = FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", $"testsrc2=size=320x240:rate={rate}:duration=12");
        if (sound)
        {
            args.Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=12");
        }

        args.Raw(video.Split(' ')).Raw("-g", "60", "-keyint_min", "60", "-pix_fmt", "yuv420p");
        if (sound)
        {
            args.Raw("-c:a", "aac");
        }

        var plain = await RunAsync(args.Raw("-t", "12"), Path.Combine(_dir, "plain" + extension));
        return await RunAsync(
            FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(plain).Raw(
                "-map", "0", "-c", "copy", "-video_track_timescale", timescale.ToString(CultureInfo.InvariantCulture)),
            Path.Combine(_dir, "source" + extension));
    }

    private const string H264 = "-c:v libx264 -preset veryfast -bf 2 -sc_threshold 0";

    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".mp4", 15360, "30", H264, true, 7.3, 9.9)]
    [InlineData(".mp4", 90000, "30", H264, true, 7.3, 9.9)]
    [InlineData(".mp4", 30000, "30", H264, true, 7.3, 9.9)]
    [InlineData(".mov", 600, "30", H264, true, 7.3, 9.9)]
    [InlineData(".mp4", 1000, "30", H264, true, 7.3, 9.9)]
    [InlineData(".mp4", 10000000, "30", H264, true, 7.3, 9.9)]
    [InlineData(".mp4", 90000, "30", H264, false, 7.3, 9.9)]
    [InlineData(".mp4", 90000, "30", H264, true, 3.3, null)]
    [InlineData(".mp4", 30000, "30000/1001", H264, true, 7.3, 9.9)]
    [InlineData(".mov", 600, "30000/1001", H264, true, 7.3, 9.9)]
    [InlineData(".mp4", 90000, "25", H264, true, 7.3, 9.91)]
    [InlineData(".mp4", 12800, "25", H264, true, 7.3, 9.91)]
    [InlineData(".mp4", 90000, "30", "-c:v libvpx-vp9 -deadline realtime -cpu-used 8", true, 7.3, 9.9)]
    [InlineData(".mp4", 90000, "30", "-c:v libsvtav1 -preset 12", true, 7.3, 9.9)]
    [InlineData(".m4a", 90000, "30", H264, true, 7.3, 9.9)]
    [InlineData(".psp", 90000, "30", H264, true, 7.3, 9.9)]
    public async Task AnExactCut_OfAnyVideoTimescale_HoldsEveryPictureAtItsOwnTime(
        string extension, int timescale, string rate, string video, bool sound, double start, double? end)
    {
        RequireBinaries();
        var source = await MakeAsync(extension, timescale, rate, video, sound);
        var probe = Probe();
        var dest = Path.Combine(_dir, "cut" + extension);

        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), probe)
            .CutAsync(source, S(start), end is { } e ? S(e) : null, dest);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        result.Strategy.Should().Be(SmartCutStrategy.HeadReencode);
        var from = result.EffectiveStart!.Value;
        var last = S(end ?? 13);
        var wanted = (await probe.GetVideoFrameTimesAsync(source, from, last))!.Where(t => t < last - S(1e-4)).ToList();
        var got = (await probe.GetVideoFrameTimesAsync(dest, TimeSpan.Zero, S(20)))!;
        var headEnd = (await probe.GetKeyframesAsync(source)).First(k => k > from);
        var report = await SmartCutJointIntegrity.CheckAsync(
            dest, source, from, headEnd, Path.Combine(_dir, "work"), end: end is null ? null : last, allowedOverrunFrames: end is null ? 0 : 2);
        var off = wanted.Zip(got, (w, g) => Math.Abs((g - got[0] - (w - wanted[0])).TotalSeconds)).Max();
        _output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{extension} 1/{timescale} {rate}: pictures {got.Count} for {wanted.Count}, last at {(got[^1] - got[0]).TotalSeconds:0.000} for {(wanted[^1] - wanted[0]).TotalSeconds:0.000}, worst {off * 1000:0.0} ms; {report.Describe()}"));

        got.Count.Should().BeInRange(wanted.Count, wanted.Count + (end is null ? 0 : 2));
        off.Should().BeLessThan(0.005, "every picture is at its own time");
        report.Passes.Should().BeTrue(report.Describe());
    }
}
