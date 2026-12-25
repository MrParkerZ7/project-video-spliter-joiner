using System.Globalization;
using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-378 (SPEC-001 I86): a lossless split never loses pictures silently. Every source picture of every video stream is in a part, or the
/// result says that some may be missing. Every source is synthetic, made in the fixture's temp folder.
/// </summary>
public sealed class LostPictureIntegrationTests : IClassFixture<LosslessBoundaryFixtures>, IDisposable
{
    private const string Said = "may be missing";

    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public LostPictureIntegrationTests(LosslessBoundaryFixtures fx, ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(fx.Dir, "lost-" + Guid.NewGuid().ToString("N"));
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

    private async Task<string> MakeAsync(string name, params string[] tokens)
    {
        var path = Path.Combine(_dir, name);
        var run = await LosslessBoundaryFixtures.Runner().RunAsync(
            FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Raw(tokens).Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    private static string[] Lavfi(string source) => new[] { "-f", "lavfi", "-i", source };

    private static string[] Join(params string[][] parts) => parts.SelectMany(p => p).ToArray();

    private static string[] X264(string parameters) =>
        new[] { "-c:v", "libx264", "-x264-params", parameters + ":log-level=error", "-pix_fmt", "yuv420p" };

    private const string Open = "open-gop=1:keyint=60:min-keyint=60:scenecut=0";
    private const string Closed = "keyint=60:min-keyint=60:scenecut=0";
    private const string Intra = "intra-refresh=1:keyint=60:min-keyint=60:scenecut=0";

    private const string Picture = "testsrc=size=320x240:rate=30:duration=12";
    private const string SecondPicture = "testsrc2=size=160x120:rate=30:duration=12";
    private const string Tone = "sine=frequency=440:duration=12";

    private static string[] Sound(string extension) => extension switch
    {
        ".mxf" => new[] { "-c:a", "pcm_s16le", "-ar", "48000" },
        ".wmv" => new[] { "-c:a", "wmav2" },
        _ => new[] { "-c:a", "mp2" },
    };

    private async Task<string> SourceAsync(string shape, string extension)
    {
        switch (shape)
        {
            case "twoopen":
                return await MakeAsync(shape + extension, Join(Lavfi(Picture), Lavfi(SecondPicture),
                    new[] { "-map", "0", "-map", "1" }, X264(Open)));
            case "twoclosed":
                return await MakeAsync(shape + extension, Join(Lavfi(Picture), Lavfi(SecondPicture),
                    new[] { "-map", "0", "-map", "1" }, X264(Closed)));
            case "twoapart": // the second video's keyframes are not where the first's are
                var first = await MakeAsync("apart-a.mp4", Join(Lavfi(Picture), X264(Closed)));
                var second = await MakeAsync("apart-b.mp4", Join(Lavfi(SecondPicture), X264("keyint=45:min-keyint=45:scenecut=0")));
                return await MakeAsync(shape + extension, "-i", first, "-i", second, "-map", "0", "-map", "1", "-c", "copy");
            case "intra":
                return await MakeAsync(shape + extension, Join(Lavfi(Picture), Lavfi(Tone), X264(Intra), new[] { "-c:a", "aac" }));
            case "open":
                return await MakeAsync(shape + extension, Join(Lavfi(Picture), Lavfi(Tone), X264(Open), extension is ".mxf" or ".wmv" or ".mpg" ? Sound(extension) : new[] { "-c:a", "aac" }));
            case "open265":
                return await MakeAsync(shape + extension, Join(Lavfi(Picture), Lavfi(Tone),
                    new[] { "-c:v", "libx265", "-x265-params", Closed + ":open-gop=1:log-level=error", "-pix_fmt", "yuv420p" },
                    extension == ".avi" ? new[] { "-vtag", "HEVC", "-c:a", "mp2" } : new[] { "-c:a", "aac" }));
            case "closed265":
                return await MakeAsync(shape + extension, Join(Lavfi(Picture), Lavfi(Tone),
                    new[] { "-c:v", "libx265", "-x265-params", Closed + ":open-gop=0:log-level=error", "-pix_fmt", "yuv420p" },
                    extension == ".avi" ? new[] { "-vtag", "HEVC", "-c:a", "mp2" } : new[] { "-c:a", "aac" }));
            case "closedmpeg2":
                return await MakeAsync(shape + extension, Join(Lavfi(Picture), Lavfi(Tone),
                    new[] { "-c:v", "mpeg2video", "-g", "60", "-bf", "2", "-sc_threshold", "1000000000", "-flags", "+cgop", "-pix_fmt", "yuv420p" }, Sound(extension)));
            case "openmpeg1":
            case "closedmpeg1":
                return await MakeAsync(shape + extension, Join(Lavfi(Picture), Lavfi(Tone),
                    new[] { "-c:v", "mpeg1video", "-g", "60", "-bf", "2", "-sc_threshold", "1000000000", "-pix_fmt", "yuv420p" },
                    shape == "closedmpeg1" ? new[] { "-flags", "+cgop" } : Array.Empty<string>(), Sound(extension)));
            case "nob2": // MPEG-2 with no B pictures: ffmpeg marks its groups open all the same
                return await MakeAsync(shape + extension, Join(Lavfi(Picture), Lavfi(Tone),
                    new[] { "-c:v", "mpeg2video", "-g", "60", "-bf", "0", "-sc_threshold", "1000000000", "-pix_fmt", "yuv420p" }, Sound(extension)));
            case "openxvid":
            case "closedxvid":
                return await MakeAsync(shape + extension, Join(Lavfi(Picture), Lavfi(Tone),
                    new[] { "-c:v", "libxvid", "-g", "60", "-bf", "2", "-sc_threshold", "1000000000", "-pix_fmt", "yuv420p" },
                    shape == "closedxvid" ? new[] { "-flags", "+cgop" } : Array.Empty<string>(), Sound(extension)));
            case "openmpeg4":
            case "closedmpeg4":
                return await MakeAsync(shape + extension, Join(Lavfi(Picture), Lavfi(Tone),
                    new[] { "-c:v", "mpeg4", "-g", "60", "-bf", "2", "-sc_threshold", "1000000000", "-pix_fmt", "yuv420p" },
                    shape == "closedmpeg4" ? new[] { "-flags", "+cgop" } : Array.Empty<string>(), Sound(extension)));
            case "openmpeg2":
                return await MakeAsync(shape + extension, Join(Lavfi(Picture), Lavfi(Tone),
                    new[] { "-c:v", "mpeg2video", "-g", "60", "-bf", "2", "-sc_threshold", "1000000000", "-pix_fmt", "yuv420p" }, Sound(extension)));
            case "closed":
                return await MakeAsync(shape + extension, Join(Lavfi(Picture), Lavfi(Tone), X264(Closed), extension is ".mxf" or ".wmv" ? Sound(extension) : new[] { "-c:a", "aac" }));
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, "unknown shape");
        }
    }

    /// <summary>The md5 of every picture a video stream decodes to.</summary>
    private async Task<IReadOnlyList<string>> HashesAsync(string path, int videoStream)
    {
        var output = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".framemd5");
        var run = await new FfmpegRunner(Locator()).RunAsync(
            FfmpegArgs.ForFfmpeg()
                .Raw("-v", "error")
                .Input(path)
                .Raw("-map", "0:v:" + videoStream.ToString(CultureInfo.InvariantCulture), "-fps_mode", "passthrough", "-f", "framemd5", "-y")
                .Output(output));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return (await File.ReadAllLinesAsync(output))
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(l => l.Split(',')[^1].Trim())
            .ToList();
    }

    private async Task<(int Lost, IReadOnlyList<string> Warnings)> SplitAsync(
        string shape, string extension, double[] wanted, int[]? parts = null)
    {
        var source = await SourceAsync(shape, extension);
        var probe = new MediaProbe(new FfprobeRunner(Locator()));
        var info = ((ProbeResult.ProbeSucceeded)await probe.ProbeAsync(source)).Info;
        var keyframes = await probe.GetKeyframesAsync(source);
        var cuts = wanted.Select(c => probe.SnapToNearestKeyframe(keyframes, info.TimelineStart + S(c)).Snapped)
            .Distinct().Order().ToList();
        cuts.Should().HaveCount(wanted.Length, "precondition: every cut has its own keyframe");
        var engine = new SplitEngine(new FfmpegRunner(Locator()), probe, new ErrorLogWriter(Path.Combine(_dir, "logs")));

        var result = await engine.SplitAsync(new SplitRequest(
            source, cuts, Path.Combine(_dir, "out-" + Guid.NewGuid().ToString("N")), SelectedSegmentIndices: parts));

        var lost = 0;
        for (var stream = 0; stream < info.VideoStreams.Count; stream++)
        {
            var held = new HashSet<string>();
            foreach (var part in result.Segments)
            {
                held.UnionWith(await HashesAsync(part.Path, stream));
            }

            var missing = (await HashesAsync(source, stream)).Count(h => !held.Contains(h));
            _output.WriteLine($"stream {stream}: {missing} pictures in no part");
            lost += missing;
        }

        foreach (var warning in result.Warnings)
        {
            _output.WriteLine(warning);
        }

        return (lost, result.Warnings);
    }

    // serves-spec: SPEC-001#I86 - T-378 repro: every part of the split. Two video streams and intra refresh lost pictures at each cut with
    // no warning, and an open GOP outside the seek route (.ts) did too.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("twoopen", ".mp4")]
    [InlineData("twoopen", ".mkv")]
    [InlineData("twoapart", ".mp4")]
    [InlineData("twoapart", ".mkv")]
    [InlineData("intra", ".mp4")]
    [InlineData("intra", ".mkv")]
    [InlineData("intra", ".ts")]
    [InlineData("open", ".ts")]
    [InlineData("open265", ".ts")]
    [InlineData("openmpeg2", ".ts")]
    [InlineData("open", ".flv")]
    [InlineData("open", ".mxf")]
    [InlineData("open", ".avi")]
    [InlineData("openmpeg2", ".avi")]
    [InlineData("openmpeg4", ".avi")]
    [InlineData("open", ".wmv")]
    [InlineData("openmpeg2", ".wmv")]
    [InlineData("openmpeg4", ".wmv")]
    [InlineData("openmpeg2", ".mxf")]
    [InlineData("openmpeg1", ".avi")]
    [InlineData("openxvid", ".avi")]
    [InlineData("open265", ".avi")]
    [InlineData("openmpeg2", ".mpg")]
    public async Task EveryPictureIsInAPart_OrTheResultSaysSomeMayBeMissing(string shape, string extension)
    {
        RequireBinaries();

        var (lost, warnings) = await SplitAsync(shape, extension, new[] { 4.0, 8.0 });

        if (lost > 0)
        {
            warnings.Should().Contain(w => w.Contains(Said), $"{lost} pictures are in no part");
        }
    }

    // serves-spec: SPEC-001#I86 - T-378: the same holds for a part picked on its own.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("twoopen", ".mp4", 1)]
    [InlineData("twoapart", ".mp4", 2)]
    [InlineData("intra", ".mp4", 2)]
    [InlineData("intra", ".mkv", 2)]
    [InlineData("open", ".ts", 2)] // on .ts the cut at 5.4 s has no leading pictures; the one at 9.4 s, part 2's end, has
    public async Task APickedPartThatLosesPictures_SaysSo(string shape, string extension, int part)
    {
        RequireBinaries();

        var (_, warnings) = await SplitAsync(shape, extension, new[] { 4.0, 8.0 }, new[] { part });

        warnings.Should().Contain(w => w.Contains(Said));
    }

    // serves-spec: SPEC-001#I86 - T-378: a file with two videos is cut where the first one has a keyframe, and the parts cannot be checked
    // for the other, so any cut says so, a closed GOP with aligned keyframes too.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".mp4")]
    [InlineData(".mkv")]
    public async Task ATwoVideoFile_SaysSo_ForAnyCut(string extension)
    {
        RequireBinaries();

        var (_, warnings) = await SplitAsync("twoclosed", extension, new[] { 4.0, 8.0 });

        warnings.Should().ContainSingle(w => w.Contains(Said) && w.Contains("more than one video"));
    }

    // serves-spec: SPEC-001#I86 - T-378: nothing is said where nothing is lost.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("closed", ".mp4")]
    [InlineData("closed", ".mkv")]
    [InlineData("closed", ".ts")]
    [InlineData("closed", ".avi")]
    [InlineData("closed", ".flv")]
    [InlineData("closed265", ".ts")]
    [InlineData("closedmpeg2", ".ts")]
    [InlineData("closed", ".mxf")]
    [InlineData("closed", ".wmv")]
    [InlineData("closedmpeg2", ".avi")]
    [InlineData("closedmpeg2", ".wmv")]
    [InlineData("closedmpeg4", ".avi")]
    [InlineData("closedmpeg1", ".avi")]
    [InlineData("nob2", ".avi")]
    [InlineData("nob2", ".wmv")]
    [InlineData("closedxvid", ".avi")]
    [InlineData("closed265", ".avi")]
    public async Task AFileWithAllItsPictures_IsNotWarned(string shape, string extension)
    {
        RequireBinaries();

        var (lost, warnings) = await SplitAsync(shape, extension, new[] { 4.0, 8.0 });

        lost.Should().Be(0);
        warnings.Should().NotContain(w => w.Contains(Said));
    }

    // serves-spec: SPEC-001#I86 - T-378 review: an ASF keyframe of a long GOP, which a seek at its own time lands a GOP before, is read
    // and not taken for a cut that could not be checked.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(60, ".wmv")]
    [InlineData(30, ".asf")]
    public async Task ALongGopAsfFile_IsNotWarned(int rate, string extension)
    {
        RequireBinaries();
        var seconds = (600 * 3 / rate) + 2;
        var source = await MakeAsync("long" + extension, Join(
            Lavfi($"testsrc=size=320x240:rate={rate}:duration={seconds}"), Lavfi($"sine=frequency=440:duration={seconds}"),
            X264("keyint=600:min-keyint=600:scenecut=0"), Sound(extension)));
        var probe = new MediaProbe(new FfprobeRunner(Locator()));
        var keyframes = await probe.GetKeyframesAsync(source);
        var engine = new SplitEngine(new FfmpegRunner(Locator()), probe, new ErrorLogWriter(Path.Combine(_dir, "logs")));

        var result = await engine.SplitAsync(new SplitRequest(source, new[] { keyframes[1], keyframes[2] }, Path.Combine(_dir, "long")));

        result.Warnings.Should().NotContain(w => w.Contains(Said));
    }
}
