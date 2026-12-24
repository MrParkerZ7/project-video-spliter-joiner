using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Thumbnails;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-338 (SPEC-005 I38) - a picture asked for in the first 0.13 s of an FLV, AVI or ASF file with a video delay is the source's frame at
/// that time, on real media.
///
/// <para><b>The repro.</b> On a demuxer that does not seek by presentation time, ffmpeg takes <c>3 * 1000000 / 23</c> microseconds off an
/// input <c>-ss</c> when a stream has a video delay, so a time under 0.13 s becomes a time before the file, and ffmpeg goes on from where
/// its stream probe stopped: an FLV showed frame 60 (2 s in) for 0 and 0.05 s, an AVI a picture that is no frame of the file. The
/// references are the grab's own JPEG args with the frame picked by INDEX, and the index is read from ffprobe's frame times, so neither
/// side of the comparison seeks.</para>
/// </summary>
public sealed class ThumbnailStartOfFileIntegrationTests : IDisposable
{
    private const int Width = 320;
    private const int Fps = 30;

    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public ThumbnailStartOfFileIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t338-" + Guid.NewGuid().ToString("N"));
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

    private FfmpegThumbnailService NewService() => new(Runner(), Path.Combine(_dir, "thumbs"));

    /// <summary>A 6 s, 30 fps clip with B-frames and a keyframe every 2 s, in the container <paramref name="name"/> ends in.</summary>
    private Task<string> MakeAsync(string name)
    {
        string[] video = Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".avi" => new[] { "-c:v", "mpeg4", "-bf", "2", "-g", "60", "-q:v", "3" },
            ".divx" => new[] { "-c:v", "mpeg4", "-bf", "2", "-g", "60", "-q:v", "3", "-f", "avi" },
            ".wmv" => new[] { "-c:v", "libx264", "-bf", "2", "-g", "60", "-sc_threshold", "0", "-f", "asf" },
            _ => new[] { "-c:v", "libx264", "-bf", "2", "-g", "60", "-sc_threshold", "0" },
        };
        return SmartCutJointIntegrityTests.MakeFixtureAsync(_dir, name, 6, Fps, video);
    }

    /// <summary>The same streams, copied, with the picture starting half a second after the sound.</summary>
    private async Task<string> MakeLateVideoAsync(string source, string name)
    {
        var path = Path.Combine(_dir, name);
        var run = await Runner().RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-v", "error", "-itsoffset", "0.5")
            .Input(source)
            .Input(source)
            .Raw("-map", "0:v", "-map", "1:a", "-c", "copy")
            .Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    /// <summary>
    /// The index of the first frame at or after <paramref name="time"/> counted from the format start time, from ffprobe's own frame
    /// times: what "the source's frame at that time" means, read without a seek.
    /// </summary>
    private static async Task<int> FrameAtAsync(string source, TimeSpan time)
    {
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(FfmpegArgs.ForFfprobe().Raw(
            "-v", "error", "-select_streams", "v:0", "-read_intervals", "%+3",
            "-show_entries", "format=start_time:frame=best_effort_timestamp_time", "-of", "json", source));
        using var doc = JsonDocument.Parse(json);
        var start = double.Parse(doc.RootElement.GetProperty("format").GetProperty("start_time").GetString()!, CultureInfo.InvariantCulture);
        var index = 0;
        foreach (var frame in doc.RootElement.GetProperty("frames").EnumerateArray())
        {
            var at = double.Parse(frame.GetProperty("best_effort_timestamp_time").GetString()!, CultureInfo.InvariantCulture);
            if (at - start >= time.TotalSeconds - 1e-3)
            {
                return index;
            }

            index++;
        }

        throw new InvalidOperationException($"no frame at {time} in the first three seconds of {source}");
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

    private async Task AssertShowsFrameAsync(string source, string? picture, TimeSpan time)
    {
        var wanted = await FrameAtAsync(source, time);
        var reference = await ReferenceByIndexAsync(source, wanted);
        var what = $"{Path.GetFileName(source)} at {time.TotalSeconds:0.###} s vs frame {wanted}";

        picture.Should().NotBeNull(what);
        (await SameFrameAsync(picture!, reference, what)).Should().BeTrue(what);
    }

    // serves-spec: SPEC-005#I38 - the repro, written first: before the fix an FLV gave frame 60 at 0 and 0.05 s, an AVI a picture that is
    // no frame of the file at 0, 0.05 and 0.1 s. 0.13 is the last time under ffmpeg's offset, 0.2 one past it (today's input seek).
    [Trait("serves-spec", "SPEC-005")]
    [SkippableTheory]
    [InlineData("src.flv", 0)]
    [InlineData("src.flv", 0.05)]
    [InlineData("src.flv", 0.1)]
    [InlineData("src.flv", 0.13)]
    [InlineData("src.flv", 0.2)]
    [InlineData("src.avi", 0)]
    [InlineData("src.avi", 0.05)]
    [InlineData("src.avi", 0.1)]
    [InlineData("src.avi", 0.13)]
    [InlineData("src.avi", 0.2)]
    [InlineData("src.divx", 0)]
    [InlineData("src.divx", 0.05)]
    [InlineData("src.wmv", 0)]
    [InlineData("src.wmv", 0.05)]
    public async Task APictureNearTheStart_IsTheSourcesFrameAtThatTime(string name, double seconds)
    {
        RequireBinaries();
        var src = await MakeAsync(name);
        var time = TimeSpan.FromSeconds(seconds);

        var picture = await NewService().GetExactThumbnailAsync(src, time, Width, CancellationToken.None);

        await AssertShowsFrameAsync(src, picture, time);
    }

    // serves-spec: SPEC-005#I38 - the hover floors to whole seconds, so anywhere in the first second asks for time 0.
    [Trait("serves-spec", "SPEC-005")]
    [SkippableTheory]
    [InlineData("src.flv")]
    [InlineData("src.avi")]
    public async Task AHoverInTheFirstSecond_ShowsTheFirstFrame(string name)
    {
        RequireBinaries();
        var src = await MakeAsync(name);

        var picture = await NewService().GetThumbnailAsync(src, TimeSpan.FromSeconds(0.7), Width, CancellationToken.None);

        await AssertShowsFrameAsync(src, picture, TimeSpan.Zero);
    }

    // serves-spec: SPEC-005#I38 - a picture that starts after the sound: the frame "at" a time before it is the first one.
    [Trait("serves-spec", "SPEC-005")]
    [SkippableTheory]
    [InlineData("flv")]
    [InlineData("avi")]
    public async Task APictureThatStartsAfterTheSound_ShowsItsFirstFrameAtZero(string extension)
    {
        RequireBinaries();
        var src = await MakeLateVideoAsync(await MakeAsync("base." + extension), "late." + extension);

        var picture = await NewService().GetThumbnailAsync(src, TimeSpan.Zero, Width, CancellationToken.None);

        await AssertShowsFrameAsync(src, picture, TimeSpan.Zero);
    }
}
