using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-413 (SPEC-003 I44) - a Join of clips that count a track's time in different steps. Real ffmpeg, synthetic media.
///
/// <para><b>The defect.</b> The concat demuxer takes each track's time base from clip 1 and never rescales a later clip's
/// packets into it. The check compared the picture's time base only, so an MKV (sound in 1/1000) and an MP4 (sound in
/// 1/48000) whose pictures matched passed it, and the join was reported done with sound running minutes past the picture, or
/// piled up at its start; a subtitle went the same way.</para>
/// </summary>
public sealed class JoinTimeBaseIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public JoinTimeBaseIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t413-" + Guid.NewGuid().ToString("N"));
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

    private static MediaProbe Probe() => new(new FfprobeRunner(Locator()));

    private string In(string name) => Path.Combine(_dir, name);

    private JoinEngine Engine() => new(Runner(), Probe(), new ErrorLogWriter(In("logs")));

    private static async Task MakeAsync(FfmpegArgs args)
    {
        var run = await Runner().RunAsync(args);
        run.ExitCode.Should().Be(0, run.StdErrText);
    }

    /// <summary>
    /// 4 s of H.264 at 25 fps with 48 kHz AAC sound, in the container <paramref name="kind"/> names: <c>mkv</c> counts both
    /// tracks in 1/1000; <c>mp4</c> is written to count its picture in 1/1000 too, so only the sound differs (1/48000);
    /// <c>mp4-90000</c> counts its picture as a transport stream does; <c>ts</c> counts both in 1/90000.
    /// </summary>
    private async Task<string> ClipAsync(string kind)
    {
        var path = In($"clip-{kind}.{kind.Split('-')[0]}");
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=4:size=320x240:rate=25")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=4")
            .Raw("-c:v", "libx264", "-g", "25", "-pix_fmt", "yuv420p", "-c:a", "aac");
        if (kind is "mp4" or "mp4-90000")
        {
            args.Raw("-video_track_timescale", kind == "mp4" ? "1000" : "90000", "-use_editlist", "0");
        }

        await MakeAsync(args.Output(path));
        return path;
    }

    /// <summary>4 s of H.264 with one subtitle and no sound: <c>mkv</c> counts the subtitle in 1/1000, <c>mp4</c> in 1/1000000.</summary>
    private async Task<string> SubtitledAsync(string kind)
    {
        var text = In("subtitle.srt");
        await File.WriteAllTextAsync(text, "1\n00:00:01,000 --> 00:00:02,000\nfirst\n");
        var path = In($"subtitled.{kind}");
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=4:size=320x240:rate=25")
            .Input(text)
            .Raw("-map", "0:v", "-map", "1:s", "-c:v", "libx264", "-g", "25", "-pix_fmt", "yuv420p");
        if (kind == "mp4")
        {
            args.Raw("-c:s", "mov_text", "-video_track_timescale", "1000", "-use_editlist", "0");
        }
        else
        {
            args.Raw("-c:s", "srt");
        }

        await MakeAsync(args.Output(path));
        return path;
    }

    private static async Task<double> EndAsync(string path, string selector) =>
        (await SmartCutJointTiming.PacketsAsync(path, selector)).Max(p => p.Pts + p.Duration);

    // serves-spec: SPEC-003#I44 - T-413, the repro written first: the join was reported done with sound minutes past the
    // picture (MKV first), or with the later clip's sound piled onto the first clip's (MP4 first).
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("mkv", "mp4", ".mkv", "1/48000", "1/1000")]
    [InlineData("mkv", "mp4", ".mp4", "1/48000", "1/1000")]
    [InlineData("mp4", "mkv", ".mkv", "1/1000", "1/48000")]
    [InlineData("mp4", "mkv", ".mp4", "1/1000", "1/48000")]
    [InlineData("mp4-90000", "ts", ".mp4", "1/90000", "1/48000")]
    public async Task Join_OfClipsWhoseSoundCountsInDifferentSteps_IsRefused_SayingWhy(
        string first, string second, string extension, string theirs, string mine)
    {
        RequireBinaries();
        var clips = new[] { await ClipAsync(first), await ClipAsync(second) };
        var output = In("joined" + extension);

        var result = await Engine().JoinAsync(new JoinRequest(clips, output));

        var ends = result.Success
            ? $"picture ends at {await EndAsync(output, "v:0"):0.###} s, sound at {await EndAsync(output, "a:0"):0.###} s"
            : "refused";
        result.Success.Should().BeFalse($"a stream copy would put clip 2's sound at the wrong times ({ends})");
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle(m => m.Field == "audio_time_base").Which;
        mismatch.Detail.Should().Contain("clip 2").And.Contain($"'{theirs}'").And.Contain($"'{mine}'").And.Contain(".mkv");
        File.Exists(output).Should().BeFalse("a refused join writes nothing");

        // The screen asks the check alone, before Run.
        var report = await Engine().CheckCompatibilityAsync(clips);
        report.Mismatches.Select(m => m.Field).Should().Contain("audio_time_base");
    }

    // serves-spec: SPEC-003#I44 - T-413: a subtitle counted in other steps was written hours into the joined file.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("mkv", "mp4", ".mkv")]
    [InlineData("mp4", "mkv", ".mp4")]
    public async Task Join_OfClipsWhoseSubtitleCountsInDifferentSteps_IsRefused(string first, string second, string extension)
    {
        RequireBinaries();
        var clips = new[] { await SubtitledAsync(first), await SubtitledAsync(second) };
        var output = In("joined" + extension);

        var result = await Engine().JoinAsync(new JoinRequest(clips, output));

        result.Success.Should().BeFalse("a stream copy would put clip 2's subtitle at the wrong times");
        result.Refusal!.Mismatches.Should().ContainSingle(m => m.Field == "track_time_base")
            .Which.Detail.Should().Contain("clip 2").And.Contain("subtitle").And.Contain(".mkv");
        File.Exists(output).Should().BeFalse();
    }

    // serves-spec: SPEC-003#I44 - T-413: the way the refusal names works. Each clip saved again as .mkv, without re-encoding,
    // joins with its sound ending where its picture does.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("mkv", "mp4", ".mkv")]
    [InlineData("mp4", "mkv", ".mp4")]
    [InlineData("mp4-90000", "ts", ".mkv")]
    [InlineData("ts", "mp4-90000", ".mp4")]
    public async Task Join_OfTheSameClipsEachSavedAsMkv_EndsItsSoundWithItsPicture(string first, string second, string extension)
    {
        RequireBinaries();
        var clips = new List<string>();
        foreach (var kind in new[] { first, second })
        {
            var saved = In($"saved-{kind}.mkv");
            await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(await ClipAsync(kind))
                .Raw("-map", "0", "-c", "copy").Output(saved));
            clips.Add(saved);
        }

        var result = await Engine().JoinAsync(new JoinRequest(clips, In("joined" + extension)));

        result.Success.Should().BeTrue(
            string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        var picture = await EndAsync(result.OutputPath!, "v:0");
        picture.Should().BeApproximately(8, 0.25, "both clips are in the file");
        (await EndAsync(result.OutputPath!, "a:0")).Should().BeApproximately(picture, 0.15);
    }
}
