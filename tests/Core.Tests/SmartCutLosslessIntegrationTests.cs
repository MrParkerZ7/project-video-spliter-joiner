using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-365 (SPEC-001 I45) - an Exact cut of a lossless H.264 MP4 or QuickTime file (what screen recorders write). A lossy
/// re-encoded head made every copied picture decode wrong, with no error line, and the cut was reported done. The pictures
/// are compared after a decode from the file's START: a seek past the head decodes right.
/// </summary>
public sealed class SmartCutLosslessIntegrationTests : IDisposable
{
    private const int Fps = 30;

    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public SmartCutLosslessIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t365-" + Guid.NewGuid().ToString("N"));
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

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static async Task RunAsync(FfmpegArgs args, string path)
    {
        var run = await new FfmpegRunner(Locator()).RunAsync(args.Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
    }

    private async Task<string> MakeAsync(string name, string video, string pixFmt)
    {
        var path = Path.Combine(_dir, name);
        var args = FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", $"testsrc2=size=320x240:rate={Fps}:duration=8")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=8")
            .Raw(video.Split(' '))
            .Raw("-g", "60", "-keyint_min", "60", "-sc_threshold", "0", "-pix_fmt", pixFmt, "-c:a", "aac", "-t", "8");
        await RunAsync(args, path);
        return path;
    }

    private async Task<List<string>> PicturesAsync(string path)
    {
        var list = Path.Combine(_dir, Path.GetFileName(path) + ".md5");
        await RunAsync(
            FfmpegArgs.ForFfmpeg().Raw("-y", "-v", "error").Input(path).Raw("-map", "0:v:0", "-fps_mode", "passthrough", "-f", "framemd5"),
            list);
        return File.ReadAllLines(list).Where(l => !l.StartsWith('#')).Select(l => l.Split(',')[^1].Trim()).ToList();
    }

    private async Task<(SmartCutResult Result, string Dest)> CutAsync(string source, double start, double? end)
    {
        var dest = Path.Combine(_dir, "cut" + Path.GetExtension(source));
        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), new MediaProbe(new FfprobeRunner(Locator())))
            .CutAsync(source, S(start), end is { } e ? S(e) : null, dest);
        return (result, dest);
    }

    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("ll.mp4", "-c:v libx264 -preset ultrafast -qp 0", "yuv420p", 3.0, null)]
    [InlineData("ll.mov", "-c:v libx264 -preset veryfast -qp 0", "yuv420p", 2.5, 6.5)]
    [InlineData("ll444.mp4", "-c:v libx264 -preset veryfast -qp 0", "yuv444p", 3.0, 6.5)]
    [InlineData("ll10.mp4", "-c:v libx264 -preset veryfast -qp 0", "yuv420p10le", 3.0, null)]
    [InlineData("lltail.mp4", "-c:v libx264 -preset veryfast -qp 0", "yuv420p", 6.5, null)]
    [InlineData("llgop.mp4", "-c:v libx264 -preset veryfast -qp 0", "yuv420p", 2.5, 3.5)]
    public async Task AnExactCut_OfALosslessH264File_HoldsTheSourcesOwnPictures(
        string name, string video, string pixFmt, double start, double? end)
    {
        RequireBinaries();
        var source = await MakeAsync(name, video, pixFmt);

        var (result, dest) = await CutAsync(source, start, end);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        var from = (int)Math.Round(start * Fps);
        var count = (int)Math.Round((end ?? 8) * Fps) - from;
        var wanted = (await PicturesAsync(source)).Skip(from).Take(count).ToList();
        var got = await PicturesAsync(dest);
        _output.WriteLine($"{name}: {got.Count} for {wanted.Count}, {got.Zip(wanted).Count(p => p.First == p.Second)} identical");
        got.Count.Should().BeInRange(count, count + (end is null ? 0 : 2)); // a copied part's B-frame overrun (T-220)
        got.Take(count).Should().Equal(wanted);
    }

    // A lossy 4:4:4 file is of the same profile and is still cut exactly, with a lossy head.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactCut_OfALossy444Mp4_IsStillCutExactly()
    {
        RequireBinaries();
        var source = await MakeAsync("lossy444.mp4", "-c:v libx264 -preset veryfast", "yuv444p");

        var (result, dest) = await CutAsync(source, 3.0, 6.5);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        var got = await PicturesAsync(dest);
        got.Skip(30).Take(75).Should().Equal((await PicturesAsync(source)).Skip(120).Take(75), "the copied part is the source's");
    }

    // When the file cannot be told to be lossless or not, the head is lossy and the copied part is compared with the source:
    // a lossless file then falls back with nothing written, and a lossy 4:4:4 one is still cut.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("-c:v libx264 -preset veryfast -qp 0", "yuv420p", true)]
    [InlineData("-c:v libx264 -preset veryfast", "yuv444p", false)]
    public async Task WhenLosslessCannotBeRead_TheCopiedPartIsChecked(string video, string pixFmt, bool fallsBack)
    {
        RequireBinaries();
        var source = await MakeAsync("unread.mp4", video, pixFmt);
        var dest = Path.Combine(_dir, "cut.mp4");

        var result = await new SmartCutEngine(new NoTraceRunner(), new MediaProbe(new FfprobeRunner(Locator())))
            .CutAsync(source, S(3.0), S(6.5), dest);

        result.FellBack.Should().Be(fallsBack, result.FallbackReason);
        File.Exists(dest).Should().Be(!fallsBack);
    }

    /// <summary>The real runner, but the read of the stream's parameters fails.</summary>
    private sealed class NoTraceRunner : IFfmpegRunner
    {
        private readonly FfmpegRunner _inner = new(Locator());

        public async Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            var result = await _inner.RunAsync(args, totalDuration, progress, ct);
            return args.ToList().Contains("trace_headers") ? new FfmpegResult(1, Array.Empty<string>()) : result;
        }
    }
}
