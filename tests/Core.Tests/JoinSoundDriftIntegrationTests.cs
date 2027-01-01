using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-411 (SPEC-003 I46) - a Join of clips whose uncompressed sound and picture do not end together. Real ffmpeg, synthetic media.
///
/// <para><b>The defect.</b> An MP4, MOV or AVI holds uncompressed (PCM) sound sample after sample, with no times of its own, so
/// where a clip's sound ends before its picture all later sound moves up into the difference: eight clips trimmed with
/// <c>-t 6.35</c> ended with the sound 0.5 s ahead of the picture, reported done with no word.</para>
/// </summary>
public sealed class JoinSoundDriftIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public JoinSoundDriftIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t411-" + Guid.NewGuid().ToString("N"));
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

    private static async Task MakeAsync(FfmpegArgs args)
    {
        var run = await Runner().RunAsync(args);
        run.ExitCode.Should().Be(0, run.StdErrText);
    }

    private static FfmpegArgs Quiet() => FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error");

    /// <summary>8 s of H.264 at 30 fps and PCM sound, as a MOV.</summary>
    private async Task<string> SourceAsync()
    {
        var path = In("source.mov");
        if (!File.Exists(path))
        {
            await MakeAsync(Quiet()
                .Raw("-f", "lavfi", "-i", "testsrc2=duration=8:size=320x240:rate=30")
                .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=8")
                .Raw("-c:v", "libx264", "-g", "30", "-pix_fmt", "yuv420p", "-c:a", "pcm_s16le")
                .Output(path));
        }

        return path;
    }

    /// <summary>The source cut with <c>-t 6.35 -c copy</c>: 6.433 s of picture and 6.357 s of sound.</summary>
    private async Task<string> ShortSoundAsync(string kind = "mov", string name = "clip")
    {
        var trimmed = In("trimmed.mov");
        if (!File.Exists(trimmed))
        {
            await MakeAsync(Quiet().Input(await SourceAsync()).Raw("-t", "6.35", "-c", "copy").Output(trimmed));
        }

        var path = In($"{name}.{kind}");
        if (!File.Exists(path))
        {
            await MakeAsync(Quiet().Input(trimmed).Raw("-c", "copy").Output(path));
        }

        return path;
    }

    private async Task<JoinResult> JoinAsync(string extension, params string[] clips)
    {
        var engine = new JoinEngine(Runner(), Probe(), new Errors.ErrorLogWriter(In("logs")));
        var result = await engine.JoinAsync(new JoinRequest(clips, In($"joined-{Guid.NewGuid():N}.{extension}")));
        result.Success.Should().BeTrue(string.Join(" ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        _output.WriteLine(result.Warning ?? "(no warning)");
        return result;
    }

    /// <summary>Every packet of the first stream of a kind: when it starts and how long it lasts, read here, not by the code under test.</summary>
    private static async Task<List<(double From, double Lasts)>> PacketsAsync(string file, string stream)
    {
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(FfmpegArgs.ForFfprobe()
            .Raw("-v", "error", "-select_streams", stream, "-show_entries", "packet=pts_time,dts_time,duration_time", "-of", "json")
            .Input(file));
        using var document = JsonDocument.Parse(json);
        static double Seconds(JsonElement value) => double.Parse(value.GetString()!, CultureInfo.InvariantCulture);
        return document.RootElement.GetProperty("packets").EnumerateArray()
            .Select(p => (
                Seconds(p.TryGetProperty("pts_time", out var pts) ? pts : p.GetProperty("dts_time")), // AVI states no pts
                p.TryGetProperty("duration_time", out var lasts) ? Seconds(lasts) : 0))
            .OrderBy(p => p.Item1)
            .ToList();
    }

    private static async Task<double> LengthAsync(string file, string stream) =>
        (await PacketsAsync(file, stream)).Max(p => p.From + p.Lasts);

    private const string Ahead =
        "The sound runs about 0.5 s ahead of the picture by clip 8: some clips' uncompressed (PCM) sound does not start or end "
        + "where their pictures do, and this kind of file cannot hold the difference. To keep it in step, give the output a name "
        + "ending in .mkv.";

    // serves-spec: SPEC-003#I46 - T-411, the repro written first: the sound ended 0.6 s before the picture, with no word.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("mov")]
    [InlineData("mp4")]
    [InlineData("avi")]
    public async Task Eight_clips_whose_sound_ends_early_are_said_to_run_out_of_step(string output)
    {
        RequireBinaries();
        var clip = await ShortSoundAsync();

        var result = await JoinAsync(output, Enumerable.Repeat(clip, 8).ToArray());

        var picture = await LengthAsync(result.OutputPath!, "v:0");
        var sound = await LengthAsync(result.OutputPath!, "a:0");
        (picture - sound).Should().BeApproximately(0.59, 0.05, "the drift is there: seven joints and the last clip's own end");
        result.Warning.Should().Be(Ahead);
    }

    // serves-spec: SPEC-003#I46 - a Matroska or AVI clip states no length for its sound: its packets are read.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("mkv")]
    [InlineData("avi")]
    [InlineData("mp4")]
    public async Task Clips_from_another_container_are_measured_the_same(string source)
    {
        RequireBinaries();
        var clip = await ShortSoundAsync(source);

        var result = await JoinAsync("mov", Enumerable.Repeat(clip, 8).ToArray());

        result.Warning.Should().Be(Ahead);
    }

    // serves-spec: SPEC-003#I46 - a sound that ended long before the picture has no packet near the clip's end.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("mov")]
    [InlineData("mkv")]
    public async Task A_sound_that_ended_early_is_measured_from_the_whole_file(string source)
    {
        RequireBinaries();
        var clip = In($"early.{source}");
        await MakeAsync(Quiet()
            .Raw("-f", "lavfi", "-i", "testsrc2=duration=8:size=320x240:rate=30")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=3")
            .Raw("-c:v", "libx264", "-g", "30", "-pix_fmt", "yuv420p", "-c:a", "pcm_s16le")
            .Output(clip));

        var result = await JoinAsync("mov", clip, clip);

        result.Warning.Should().StartWith("The sound runs about 5.0 s ahead of the picture by clip 2:");
    }

    /// <summary>12 s of H.264 at 30 fps with B-frames, a keyframe every <paramref name="group"/> pictures, and PCM sound.</summary>
    private async Task<string> LongAsync(int group)
    {
        var path = In($"long-{group}.mov");
        if (!File.Exists(path))
        {
            await MakeAsync(Quiet()
                .Raw("-f", "lavfi", "-i", "testsrc2=duration=12:size=320x240:rate=30")
                .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=12")
                .Raw("-c:v", "libx264", "-g", $"{group}", "-keyint_min", $"{group}", "-sc_threshold", "0")
                .Raw("-pix_fmt", "yuv420p", "-c:a", "pcm_s16le")
                .Output(path));
        }

        return path;
    }

    // serves-spec: SPEC-003#I46 - the app's own parts, joined back, are in step: their hidden lead-in is not sound gone astray.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task The_apps_own_parts_joined_back_are_not_said_to_drift()
    {
        RequireBinaries();
        var split = await new SplitEngine(Runner(), Probe()).SplitAsync(new SplitRequest(
            await LongAsync(30), new[] { 2, 4, 6, 8, 10 }.Select(s => TimeSpan.FromSeconds(s)).ToArray(), In("parts")));

        var result = await JoinAsync("mov", split.Segments.Select(s => s.Path).ToArray());

        result.Warning.Should().BeNull();
    }

    // serves-spec: SPEC-003#I46 - a cut on a keyframe that runs to the end keeps sound from ahead of it, which plays late.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Sound_kept_ahead_of_a_cut_runs_behind()
    {
        RequireBinaries();
        var clip = In("from-five.mov");
        await MakeAsync(Quiet().Raw("-ss", "5").Input(await LongAsync(30)).Raw("-c", "copy").Output(clip));

        var result = await JoinAsync("mov", Enumerable.Repeat(clip, 8).ToArray());

        result.Warning.Should().Contain("The sound runs about 0.5 s behind the picture by clip 8:");
    }

    // serves-spec: SPEC-003#I46 - a clip read from an inpoint whose sound starts a little after it (I34): the gap is not held.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_gap_after_an_inpoint_is_counted()
    {
        RequireBinaries();
        var clip = In("from-three.mov");
        await MakeAsync(Quiet().Raw("-ss", "3.1").Input(await LongAsync(60)).Raw("-c", "copy").Output(clip));

        var result = await JoinAsync("mov", Enumerable.Repeat(clip, 6).ToArray());

        result.Warning.Should().Contain("The sound runs about 0.5 s ahead of the picture by clip 6:");
    }

    // serves-spec: SPEC-003#I46 - an AVI holds no late start, so the first clip's is lost as well.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_late_start_into_an_avi_is_said_from_the_first_clip()
    {
        RequireBinaries();
        var late = In("late.mov");
        await MakeAsync(Quiet()
            .Raw("-f", "lavfi", "-i", "testsrc2=duration=8:size=320x240:rate=30")
            .Raw("-itsoffset", "0.5").Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=7.5")
            .Raw("-c:v", "libx264", "-g", "30", "-pix_fmt", "yuv420p", "-c:a", "pcm_s16le")
            .Output(late));
        var plain = await SourceAsync();

        var result = await JoinAsync("avi", late, plain, plain);

        result.Warning.Should().Contain("The sound runs about 0.5 s ahead of the picture by clip 1:");
    }

    // serves-spec: SPEC-003#I46 - a Matroska file holds the gap, so the sound of each clip starts with its picture.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Into_matroska_the_sound_stays_with_its_picture_and_nothing_is_said()
    {
        RequireBinaries();
        var clip = await ShortSoundAsync();

        var result = await JoinAsync("mkv", Enumerable.Repeat(clip, 8).ToArray());

        result.Warning.Should().BeNull();
        var lastClip = 7 * 6.433333;
        var sound = await PacketsAsync(result.OutputPath!, "a:0");
        sound.Should().Contain(p => Math.Abs(p.From - lastClip) < 0.01, "the last clip's sound starts where its picture does");
    }

    // serves-spec: SPEC-003#I46 - clips whose tracks end together do not drift.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Untrimmed_clips_join_with_nothing_said()
    {
        RequireBinaries();
        var source = await SourceAsync();

        var result = await JoinAsync("mov", Enumerable.Repeat(source, 8).ToArray());

        result.Warning.Should().BeNull();
    }

    // serves-spec: SPEC-003#I46 - 76 ms is under the tenth of a second that is said; a third clip passes it.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(1, null)]
    [InlineData(2, null)]
    [InlineData(3, "The sound runs about 0.2 s ahead of the picture by clip 3:")]
    public async Task Only_a_difference_past_a_tenth_of_a_second_is_said(int count, string? said)
    {
        RequireBinaries();
        var clip = await ShortSoundAsync();

        var result = await JoinAsync("mov", Enumerable.Repeat(clip, count).ToArray());

        if (said is null)
        {
            result.Warning.Should().BeNull();
        }
        else
        {
            result.Warning.Should().StartWith(said);
        }
    }
}
