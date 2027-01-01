using System.Text.Json;
using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-448: a split of a transport or program stream across a broken clock was reported done with a still stretch or with
/// picture and sound out of step, and a cut after the break failed with the segment muxer's own message or landed somewhere
/// else. Every clip here ends its picture and its sound together, so a part that holds the end of one must too.
/// </summary>
public sealed class SplitBrokenClockIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public SplitBrokenClockIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t448-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    // ----- a clock that goes back by no more than the split's limit --------------------------------------------------------

    // serves-spec: SPEC-001#I93 - the repro, written first: both stretches' picture and sound stood still for as long as the
    // clock went back, and the split reported done with no word of it.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(9)]
    public async Task A_split_says_the_still_stretch_a_short_restart_leaves(int seconds)
    {
        RequireBinaries();
        var clip = await RestartedAsync("mpegts", seconds);

        var split = await SplitAsync(clip, new[] { 2 });

        LongestGap(await PictureAsync(split.Segments[^1].Path)).Should().BeGreaterThan(seconds - 0.5, "the stretch the warning is about");
        split.Warnings.Should().Contain(
            $"Part 2 holds a place where the video's clock goes back, about 0:0{seconds} in: it may show one picture, "
            + $"with no sound, for about {seconds} s there.");
    }

    // serves-spec: SPEC-001#I93 - a part that does not hold the break is said nothing of.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_part_before_a_short_restart_is_not_warned()
    {
        RequireBinaries();
        var clip = await RestartedAsync("mpegts", 8);

        var split = await SplitAsync(clip, new[] { 2 }, selected: new[] { 1 });

        split.Warnings.Should().NotContain(w => w.Contains("clock"));
    }

    // serves-spec: SPEC-001#I93 - a clock that goes back by more than the limit, and any in a program stream, is mended.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mpegts", 12)]
    [InlineData("dvd", 3)]
    public async Task A_restart_ffmpeg_mends_is_split_with_no_warning(string format, int seconds)
    {
        RequireBinaries();
        var clip = await RestartedAsync(format, seconds);

        var split = await SplitAsync(clip, new[] { 2 });

        split.Warnings.Should().NotContain(w => w.Contains("clock"));
        var last = split.Segments[^1].Path;
        LongestGap(await PictureAsync(last)).Should().BeLessThan(0.2);
        await InStepAsync(last);
    }

    // ----- a cut after a clock break ---------------------------------------------------------------------------------------

    // serves-spec: SPEC-001#I94 - the repro, written first: "Expected segment ... was not produced by ffmpeg (got fewer
    // segments than planned)", which says nothing of the clock.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mpegts", null)]
    [InlineData("dvd", null)]
    [InlineData("mpegts", 1)]
    public async Task A_cut_after_a_jump_says_why_it_cannot_be_made(string format, int? part)
    {
        RequireBinaries();
        var clip = await JumpedAsync(format);

        var split = () => SplitAsync(clip, new[] { 7 }, selected: part is { } p ? new[] { p } : null);

        (await split.Should().ThrowAsync<SplitException>()).Which.Message.Should().Be(
            "This video's clock jumps 9:57 ahead about 0:03 in, so a part cannot run across that point to a cut after it. "
            + "Nothing was written. To cut there: split at a point before 0:03 first, then cut the last part.");
        Written().Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I94 - a part that starts after the jump runs across nothing, and is written as before.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mpegts")]
    [InlineData("dvd")]
    public async Task A_part_that_starts_after_a_jump_is_written(string format)
    {
        RequireBinaries();
        var clip = await JumpedAsync(format);

        var split = await SplitAsync(clip, new[] { 7 }, selected: new[] { 2 });

        var picture = await PictureAsync(split.Segments.Single().Path);
        (picture[^1] - picture[0]).Should().BeInRange(1.5, 3.5);
        await InStepAsync(split.Segments.Single().Path);
    }

    // serves-spec: SPEC-001#I94 - the way the message names works.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mpegts")]
    [InlineData("dvd")]
    public async Task A_jumped_clip_split_before_the_jump_can_then_be_cut_past_it(string format)
    {
        RequireBinaries();
        var first = await SplitAsync(await JumpedAsync(format), new[] { 2 });

        var second = await SplitAsync(first.Segments[1].Path, new[] { 6 }, into: "again");

        second.Segments.Should().HaveCount(2);
        foreach (var part in second.Segments)
        {
            LongestGap(await PictureAsync(part.Path)).Should().BeLessThan(0.2);
        }

        await InStepAsync(second.Segments[1].Path);
    }

    // serves-spec: SPEC-001#I94 - a clock that goes back by 6 s and runs on past where the first stretch ended: a cut at one of
    // the later times landed about 6 s early in a split into all parts, which was reported done.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_cut_after_a_restart_is_refused_for_the_part_that_runs_across_it()
    {
        RequireBinaries();
        var stream = await SourceAsync("half.ts", "mpegts", 12);
        var clip = EndToEnd("back.ts", stream, await MovedAsync(stream, "later.ts", "6"));

        var split = () => SplitAsync(clip, new[] { -3 });

        (await split.Should().ThrowAsync<SplitException>()).Which.Message.Should().Be(
            "This video's clock starts again about 0:12 in, so a part cannot run across that point to a cut after it. "
            + "Nothing was written. To cut there: split at a point before 0:12 first, then cut the last part.");
        Written().Should().BeEmpty();

        // The part after the cut, written alone, is sought in the later stretch and is right: about the last second.
        var after = await SplitAsync(clip, new[] { -3 }, selected: new[] { 2 }, into: "after");
        var picture = await PictureAsync(after.Segments.Single().Path);
        (picture[^1] - picture[0]).Should().BeInRange(0.8, 1.8);
    }

    // serves-spec: SPEC-001#I94 - review: three recordings each from the start of its clock. The second restart's time is one the
    // first stretch covers too, and a correct split was refused.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mpegts")]
    [InlineData("dvd")]
    public async Task A_cut_in_the_first_of_three_recordings_is_written(string format)
    {
        RequireBinaries();
        var longest = await SourceAsync("long" + Extension(format), format, 24);
        var shortest = await SourceAsync("short" + Extension(format), format, 12);
        var last = await SourceAsync("last" + Extension(format), format, 36);
        var clip = EndToEnd("three" + Extension(format), longest, shortest, last);

        var split = await SplitAsync(clip, new[] { 30 });

        split.Segments.Should().HaveCount(2);
        var picture = await PictureAsync(split.Segments[0].Path);
        (picture[^1] - picture[0]).Should().BeInRange(17, 19);
        LongestGap(picture).Should().BeLessThan(0.2);
        await InStepAsync(split.Segments[^1].Path);
    }

    // serves-spec: SPEC-001#I93 - review: sound that ends before its picture does is no reason to say a still stretch.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_restart_after_sound_that_ended_early_is_not_warned()
    {
        RequireBinaries();
        var quiet = await SourceAsync("quiet.ts", "mpegts", 12, soundFilter: "aselect='lt(t,6)'");
        var clip = EndToEnd("back.ts", quiet, await MovedAsync(await SourceAsync("half.ts", "mpegts", 12), "later.ts", "9"));

        var split = await SplitAsync(clip, new[] { 2 });

        split.Warnings.Should().NotContain(w => w.Contains("clock"));
        LongestGap(await PictureAsync(split.Segments[^1].Path)).Should().BeLessThan(0.2);
    }

    // ----- a step of the picture with sound in only some of it --------------------------------------------------------------

    // serves-spec: SPEC-001#I84 - the repro, written first: with under a second of sound at either edge the step was neither a
    // jump nor a still picture, so ffmpeg moved the picture and not the sound (10.6 s and 11.4 s out of step).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mpegts", 13.6, 13.1, 3.5)]
    [InlineData("mpegts", 14.4, 13.5, 3.9)]
    [InlineData("dvd", 13.6, 13.1, 3.5)]
    [InlineData("dvd", 14.4, 13.5, 3.9)]
    public async Task A_split_keeps_a_step_with_sound_only_at_its_edges(
        string format, double pictureFrom, double soundFrom, double soundTo)
    {
        RequireBinaries();
        var clip = await SteppedAsync(format, 28, pictureFrom, soundTo, soundFrom);

        var split = await SplitAsync(clip, new[] { 2 });

        var last = split.Segments[^1].Path;
        LongestGap(await PictureAsync(last)).Should().BeApproximately(pictureFrom - 3, 0.2);
        await InStepAsync(last);
    }

    // serves-spec: SPEC-001#I84 - the repro, written first: a program stream is never given a larger limit, so a step over 10 s
    // whose sound stops for only part of it put picture and sound out of step, and a cut after it failed.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("dvd", 2)]
    [InlineData("mpeg", 2)]
    [InlineData("dvd", 10)]
    [InlineData("mpeg", 10)]
    public async Task A_split_keeps_a_program_streams_still_where_the_sound_stops_for_part_of_it(string format, int keyframe)
    {
        RequireBinaries();
        var clip = await SteppedAsync(format, 30, 17, 3, 11);

        var split = await SplitAsync(clip, new[] { keyframe });

        split.Segments.Should().HaveCount(2);
        var holdsIt = split.Segments[keyframe == 2 ? 1 : 0].Path;
        LongestGap(await PictureAsync(holdsIt)).Should().BeApproximately(14, 0.3);
        await InStepAsync(holdsIt);
        await InStepAsync(split.Segments[^1].Path);
    }

    // serves-spec: SPEC-001#I84 - review: a recording with no sound between two that have it, each later on the clock, is one
    // gap of the sound over two jumps of the picture. Held against either jump alone it was kept, as stills of 10 minutes.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mpegts")]
    [InlineData("dvd")]
    public async Task A_split_mends_two_jumps_with_a_silent_recording_between_them(string format)
    {
        RequireBinaries();
        var sounded = await SourceAsync("first" + Extension(format), format, 9);
        var silent = await SilentAsync("silent" + Extension(format), format, 12);
        var clip = EndToEnd(
            "three" + Extension(format),
            sounded,
            await MovedAsync(silent, "middle" + Extension(format), "600", sound: false),
            await MovedAsync(sounded, "last" + Extension(format), "1200"));

        var split = await SplitAsync(clip, new[] { 5 });

        var last = split.Segments[^1].Path;
        LongestGap(await PictureAsync(last)).Should().BeLessThan(0.2);
        await InStepAsync(last);
        split.Warnings.Should().NotContain(w => w.Contains("clock"));
    }

    // ----- a jump whose sound comes back well after its picture -------------------------------------------------------------

    // serves-spec: SPEC-001#I84 - the repro, written first: ffmpeg mended the picture's step and the sound's apart, and left them
    // 12 s apart.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mpegts")]
    [InlineData("dvd")]
    public async Task A_split_keeps_sound_that_comes_back_after_a_jumps_picture(string format)
    {
        RequireBinaries();
        var first = await SourceAsync("first" + Extension(format), format, 3);
        var silent = await SourceAsync("silent" + Extension(format), format, 24, soundFilter: "aselect='gt(t,12)'");
        var clip = EndToEnd("late" + Extension(format), first, await MovedAsync(silent, "moved" + Extension(format), "600"));

        var split = await SplitAsync(clip, new[] { 2 });

        var last = split.Segments[^1].Path;
        LongestGap(await PictureAsync(last)).Should().BeLessThan(0.2, "the jump itself is still mended");
        await InStepAsync(last);
    }

    // ----- helpers ----------------------------------------------------------------------------------------------------------

    private void RequireBinaries()
    {
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    private static FfmpegBinaryLocator Locator() => new(
        ffmpegOverride: FfmpegTestBinaries.Ffmpeg, ffprobeOverride: FfmpegTestBinaries.Ffprobe);

    private string In(string name) => Path.Combine(_dir, name);

    private static string Extension(string format) => format switch { "mpegts" => ".ts", "dvd" => ".vob", _ => ".mpg" };

    private static async Task MakeAsync(FfmpegArgs args)
    {
        var run = await new FfmpegRunner(Locator()).RunAsync(args);
        run.ExitCode.Should().Be(0, run.StdErrText);
    }

    /// <summary>
    /// Picture and sound at 25 fps with a keyframe every 15 pictures. A transport stream's H.264 has no B-pictures, so that no
    /// keyframe is decoded long before it is shown.
    /// </summary>
    private async Task<string> SourceAsync(
        string name, string format, int seconds, string? pictureFilter = null, string? soundFilter = null)
    {
        var path = In(name);
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", $"testsrc=duration={seconds}:size=320x240:rate=25")
            .Raw("-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={seconds}");
        if (pictureFilter is not null)
        {
            args.Raw("-vf", pictureFilter, "-fps_mode", "passthrough");
        }

        if (soundFilter is not null)
        {
            args.Raw("-af", soundFilter);
        }

        await MakeAsync(args
            .Raw("-c:v", format == "mpegts" ? "libx264" : "mpeg2video", "-bf", format == "mpegts" ? "0" : "2", "-g", "15")
            .Raw("-c:a", format == "mpeg" ? "mp2" : "ac3", "-f", format).Output(path));
        return path;
    }

    /// <summary>Picture only, as <see cref="SourceAsync"/> makes it.</summary>
    private async Task<string> SilentAsync(string name, string format, int seconds)
    {
        var path = In(name);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", $"testsrc=duration={seconds}:size=320x240:rate=25")
            .Raw("-c:v", format == "mpegts" ? "libx264" : "mpeg2video", "-bf", format == "mpegts" ? "0" : "2", "-g", "15")
            .Raw("-f", format).Output(path));
        return path;
    }

    /// <summary>
    /// A copy with its clock moved on by <paramref name="seconds"/>. A sound that starts late is looked for well into the file.
    /// </summary>
    private async Task<string> MovedAsync(string path, string name, string seconds, bool sound = true)
    {
        var moved = In(name);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-analyzeduration", "40M", "-probesize", "100M")
            .Input(path).Raw("-map", "0:v").Raw(sound ? new[] { "-map", "0:a" } : Array.Empty<string>()).Raw("-c", "copy")
            .Raw(path.EndsWith(".ts", StringComparison.Ordinal) ? "-output_ts_offset" : "-muxpreload", seconds)
            .Raw("-f", path.EndsWith(".ts", StringComparison.Ordinal) ? "mpegts" : "dvd")
            .Output(moved));
        return moved;
    }

    /// <summary>The files put end to end, byte for byte: each part keeps its own clock.</summary>
    private string EndToEnd(string name, params string[] parts)
    {
        var path = In(name);
        using var joined = File.Create(path);
        foreach (var part in parts)
        {
            joined.Write(File.ReadAllBytes(part));
        }

        return path;
    }

    private async Task<string> RestartedAsync(string format, int seconds)
    {
        var stream = await SourceAsync("half" + Extension(format), format, seconds);
        return EndToEnd("restart" + Extension(format), stream, stream);
    }

    /// <summary>3 s, then the same 3 s with its clock 10 minutes ahead.</summary>
    private async Task<string> JumpedAsync(string format)
    {
        var first = await SourceAsync("first" + Extension(format), format, 3);
        return EndToEnd("jumped" + Extension(format), first, await MovedAsync(first, "later" + Extension(format), "600"));
    }

    /// <summary>
    /// A picture that stops at 3 s and goes on at <paramref name="pictureFrom"/>, with sound until <paramref name="soundTo"/>
    /// and again from <paramref name="soundFrom"/>.
    /// </summary>
    private Task<string> SteppedAsync(string format, int seconds, double pictureFrom, double soundTo, double soundFrom) =>
        SourceAsync(
            "step" + Extension(format), format, seconds,
            FormattableString.Invariant($"select='lt(t,3)+gt(t,{pictureFrom})'"),
            FormattableString.Invariant($"aselect='lt(t,{soundTo})+gt(t,{soundFrom})'"));

    /// <summary>
    /// Splits at the keyframes of those numbers, a negative one counted from the end (<c>-1</c> is the last).
    /// </summary>
    private async Task<SplitResult> SplitAsync(string clip, int[] cuts, int[]? selected = null, string into = "parts")
    {
        var probe = new MediaProbe(new FfprobeRunner(Locator()));
        await probe.ProbeAsync(clip);
        var keyframes = await probe.GetKeyframesAsync(clip);
        var times = cuts.Select(c => keyframes[c < 0 ? keyframes.Count + c : c]).ToArray();
        return await new SplitEngine(new FfmpegRunner(Locator()), probe, new ErrorLogWriter(In("logs")))
            .SplitAsync(new SplitRequest(clip, times, In(into), SelectedSegmentIndices: selected));
    }

    private string[] Written() =>
        Directory.Exists(In("parts")) ? Directory.GetFileSystemEntries(In("parts")) : Array.Empty<string>();

    /// <summary>The presentation times of one stream's packets, in order, a program stream's missing ones worked out.</summary>
    private static async Task<IReadOnlyList<double>> TimesAsync(string path, string stream)
    {
        var args = FfmpegArgs.ForFfprobe().Raw("-v", "error", "-fflags", "+genpts", "-select_streams", stream)
            .Raw("-show_entries", "packet=pts_time", "-print_format", "json").Input(path);
        using var json = JsonDocument.Parse(await new FfprobeRunner(Locator()).RunJsonAsync(args));
        return json.RootElement.GetProperty("packets").EnumerateArray()
            .Where(p => p.TryGetProperty("pts_time", out _))
            .Select(p => double.Parse(p.GetProperty("pts_time").GetString()!, System.Globalization.CultureInfo.InvariantCulture))
            .Order()
            .ToList();
    }

    private static Task<IReadOnlyList<double>> PictureAsync(string path) => TimesAsync(path, "v:0");

    private static double LongestGap(IReadOnlyList<double> times) => times.Zip(times.Skip(1), (a, b) => b - a).Max();

    /// <summary>The picture and the sound of a part that holds the end of its clip end together, as the clip's do.</summary>
    private static async Task InStepAsync(string part)
    {
        var picture = await PictureAsync(part);
        var sound = await TimesAsync(part, "a:0");
        Math.Abs(picture[^1] - sound[^1]).Should().BeLessThan(0.5, Path.GetFileName(part));
    }
}
