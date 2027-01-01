using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-445: a join of MPEG program streams (<c>.mpg</c>, <c>.vob</c>) wrote pictures at wrong times and reported done. Two
/// causes: a clock that starts again partway through a file (two streams end to end, as a disc can hold at a title or cell
/// boundary), and pictures for which ffmpeg cannot work out a time at all (H.264 with B-pictures in an <c>.mpg</c>).
/// <para>T-447: a transport stream (<c>.ts</c>) whose clock starts again does the same, and a clock that jumps ahead, in
/// either kind, left one picture on screen for the whole jump.</para>
/// </summary>
public sealed class JoinProgramClockIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public JoinProgramClockIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t445-" + Guid.NewGuid().ToString("N"));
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

    private string In(string name) => Path.Combine(_dir, name);

    private static async Task MakeAsync(FfmpegArgs args)
    {
        var run = await new FfmpegRunner(Locator()).RunAsync(args);
        run.ExitCode.Should().Be(0, run.StdErrText);
    }

    /// <summary>3 s of picture and sound (75 pictures), or <paramref name="seconds"/>, as an MPEG program stream.</summary>
    private async Task<string> StreamAsync(
        string name, string codec = "mpeg2video", int bPictures = 2, string format = "dvd", string seconds = "3",
        string? bitRate = null)
    {
        var path = In(name);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=" + seconds + ":size=320x240:rate=25")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=" + seconds)
            .Raw("-c:v", codec, "-bf", bPictures.ToString(), "-g", "15")
            .Raw(bitRate is null ? Array.Empty<string>() : new[] { "-b:v", bitRate })
            .Raw("-c:a", "ac3", "-f", format).Output(path));
        return path;
    }

    /// <summary>The files put end to end, byte for byte: each part keeps its own clock.</summary>
    private string EndToEnd(string name, params string[] parts)
    {
        var path = In(name);
        using var joined = File.Create(path);
        foreach (var part in parts)
        {
            var bytes = File.ReadAllBytes(part);
            joined.Write(bytes);
        }

        return path;
    }

    /// <summary>A disc's file whose clock starts again halfway: 6 s of picture, 150 pictures.</summary>
    private async Task<string> RestartedAsync(string format = "dvd")
    {
        var stream = await StreamAsync(format == "dvd" ? "half.vob" : "half.mpg", format: format);
        return EndToEnd(format == "dvd" ? "restart.vob" : "restart.mpg", stream, stream);
    }

    /// <summary>
    /// The same, where the clock starts again more than a minute below where the file began: ffmpeg reads that as the
    /// 33-bit clock wrapped round, a step of about 26 hours forward.
    /// </summary>
    private async Task<string> WrappedAsync()
    {
        var early = await StreamAsync("early.vob");
        var late = In("late.vob");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(early)
            .Raw("-map", "0:v", "-map", "0:a", "-c", "copy", "-muxpreload", "1000", "-f", "dvd").Output(late));
        return EndToEnd("wrapped.vob", late, early);
    }

    /// <summary>The file without its first bytes, so that it does not start with a pack header, as a cut-out piece of one.</summary>
    private string Headless(string path)
    {
        var headless = In("headless" + Path.GetExtension(path));
        File.WriteAllBytes(headless, File.ReadAllBytes(path)[1000..]);
        return headless;
    }

    private async Task<JoinResult> JoinAsync(string[] clips, string output) =>
        await new JoinEngine(
            new FfmpegRunner(Locator()), new MediaProbe(new FfprobeRunner(Locator())), new ErrorLogWriter(In("logs")))
            .JoinAsync(new JoinRequest(clips, In(output)));

    /// <summary>The times a player shows the pictures at, in the order it shows them; a picture with none is left out.</summary>
    private static async Task<IReadOnlyList<double>> ShownAsync(string path)
    {
        var args = FfmpegArgs.ForFfprobe().Raw("-v", "error", "-select_streams", "v:0")
            .Raw("-show_entries", "frame=best_effort_timestamp_time", "-print_format", "json").Input(path);
        using var json = System.Text.Json.JsonDocument.Parse(await new FfprobeRunner(Locator()).RunJsonAsync(args));
        return json.RootElement.GetProperty("frames").EnumerateArray()
            .Select(f => double.Parse(
                f.GetProperty("best_effort_timestamp_time").GetString()!, System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
    }

    private static async Task<int> PicturesAsync(string path) =>
        (await SmartCutJointTiming.PacketsAsync(path, "v:0")).Count;

    // serves-spec: SPEC-003#I56 - the repro, written first: the later stretch was written over the earlier one, about 3 s of
    // the pictures frozen, and the join reported done.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("dvd", ".mp4")]
    [InlineData("dvd", ".mkv")]
    [InlineData("dvd", ".vob")]
    [InlineData("dvd", ".ts")]
    [InlineData("mpeg", ".mp4")]
    [InlineData("mpeg", ".mpg")]
    public async Task A_clip_whose_clock_starts_again_partway_is_refused(string format, string output)
    {
        RequireBinaries();
        var restarted = await RestartedAsync(format);

        var result = await JoinAsync(new[] { restarted }, "joined" + output);

        result.Success.Should().BeFalse("the file would hold pictures at wrong times");
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Which;
        mismatch.Field.Should().Be("clock_restart", mismatch.Detail);
        File.Exists(In("joined" + output)).Should().BeFalse();
    }

    // serves-spec: SPEC-003#I56 - the clip is named by its number where it is not the first, and a clock that starts again far
    // below the file's start is the same fault.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_later_clip_whose_clock_starts_again_far_below_is_refused_and_named()
    {
        RequireBinaries();
        var whole = await StreamAsync("whole.vob");
        var wrapped = await WrappedAsync();

        var result = await JoinAsync(new[] { whole, wrapped }, "joined.mp4");

        result.Success.Should().BeFalse();
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Which;
        mismatch.Field.Should().Be("clock_restart", mismatch.Detail);
        mismatch.Detail.Should().StartWith("Clip 2 ('wrapped.vob')");
    }

    // serves-spec: SPEC-003#I56 - review: a file cut out of a stream does not start with a pack header, and was joined as before.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("mpeg2video", "clock_restart")]
    [InlineData("libx264", "untimed_pictures")]
    public async Task A_stream_that_starts_inside_a_pack_is_asked_too(string codec, string field)
    {
        RequireBinaries();
        var stream = await StreamAsync("whole.mpg", codec, format: "mpeg", seconds: "8");
        var clip = Headless(field == "clock_restart" ? EndToEnd("twice.mpg", stream, stream) : stream);

        var result = await JoinAsync(new[] { clip }, "joined.mp4");

        result.Success.Should().BeFalse();
        result.Refusal!.Mismatches.Select(m => m.Field).Should().Contain(field);
    }

    // serves-spec: SPEC-003#I54 - review: and an MPEG-2 one gets its missing times worked out like any program stream.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_stream_that_starts_inside_a_pack_has_its_times_worked_out()
    {
        RequireBinaries();
        var clip = Headless(await StreamAsync("whole.vob", seconds: "8"));

        var result = await JoinAsync(new[] { clip, clip }, "joined.mp4");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        var shown = await ShownAsync(result.OutputPath!);
        shown.Zip(shown.Skip(1), (a, b) => b - a).Should().OnlyContain(step => step > 0.005);
    }

    // serves-spec: SPEC-003#I56 - review: a first stretch shorter than half a second is a restart too.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_clock_that_starts_again_early_is_refused()
    {
        RequireBinaries();
        var clip = EndToEnd("early.vob", await StreamAsync("first.vob", seconds: "0.4"), await StreamAsync("rest.vob"));

        var result = await JoinAsync(new[] { clip }, "joined.mp4");

        result.Success.Should().BeFalse();
        result.Refusal!.Mismatches.Should().ContainSingle().Which.Field.Should().Be("clock_restart");
    }

    // serves-spec: SPEC-003#I56 - review: most H.264 pictures of a program stream state no time, so a short file has one keyframe
    // with one, and the Split tab nowhere to cut: the refusal does not send anyone there.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_restarted_clip_with_nowhere_to_cut_is_not_sent_to_the_split_tab()
    {
        RequireBinaries();
        var stream = await StreamAsync("half.mpg", "libx264", format: "mpeg");
        var clip = EndToEnd("restart.mpg", stream, stream);

        var result = await JoinAsync(new[] { clip }, "joined.ts");

        result.Refusal!.Mismatches.Should().ContainSingle().Which.Detail.Should()
            .EndWith("It cannot be joined: the Split tab finds no place to cut it before that point.");
    }

    // serves-spec: SPEC-003#I56 - review: and where it has a place to cut, an H.264 file's two parts join.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_long_restarted_h264_clip_split_in_two_joins()
    {
        RequireBinaries();
        // At a high rate more keyframes start a pack of their own, and so state a time.
        var stream = await StreamAsync("half.mpg", "libx264", format: "mpeg", seconds: "8", bitRate: "3M");
        var restarted = EndToEnd("restart.mpg", stream, stream);
        var probe = new MediaProbe(new FfprobeRunner(Locator()));
        await probe.ProbeAsync(restarted);
        var keyframes = await probe.GetKeyframesAsync(restarted);
        keyframes.Count.Should().BeGreaterThan(1, "precondition: there is a place to cut");
        var split = await new SplitEngine(new FfmpegRunner(Locator()), probe, new ErrorLogWriter(In("logs")))
            .SplitAsync(new SplitRequest(restarted, new[] { keyframes[1] }, In("parts")));

        var result = await JoinAsync(split.Segments.Select(s => s.Path).ToArray(), "joined.ts");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        (await PicturesAsync(result.OutputPath!)).Should().Be(400);
    }

    // serves-spec: SPEC-003#I56 - the way the refusal names: a split writes the file's times as one running clock, and its two
    // parts join with every picture in its place.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_restarted_clip_split_in_two_joins_with_every_picture(bool farBelow)
    {
        RequireBinaries();
        var restarted = farBelow ? await WrappedAsync() : await RestartedAsync();
        var probe = new MediaProbe(new FfprobeRunner(Locator()));
        var info = ((ProbeResult.ProbeSucceeded)await probe.ProbeAsync(restarted)).Info;
        var keyframes = await probe.GetKeyframesAsync(restarted);
        var split = await new SplitEngine(new FfmpegRunner(Locator()), probe, new ErrorLogWriter(In("logs")))
            .SplitAsync(new SplitRequest(restarted, new[] { keyframes[2] }, In("parts")));
        var parts = split.Segments.Select(s => s.Path).ToArray();
        parts.Should().HaveCount(2, info.Duration.ToString());

        var result = await JoinAsync(parts, "joined.mp4");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        var shown = await ShownAsync(result.OutputPath!);
        shown.Should().HaveCount(150).And.BeInAscendingOrder();
        shown.Zip(shown.Skip(1), (a, b) => b - a).Should().OnlyContain(step => step > 0.005 && step < 0.1);
    }

    // serves-spec: SPEC-003#I57 - the names the refusal gives, and the others that hold such pictures as the clip does.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("libx264", ".ts")]
    [InlineData("libx264", ".m2ts")]
    [InlineData("libx264", ".mpg")]
    [InlineData("libx264", ".vob")]
    [InlineData("libx264", ".avi")]
    [InlineData("libx265", ".ts")]
    [InlineData("libx265", ".mpg")]
    public async Task Pictures_with_no_time_join_into_a_file_that_holds_them(string codec, string output)
    {
        RequireBinaries();
        var clip = await StreamAsync("clip.mpg", codec, format: "mpeg");

        var result = await JoinAsync(new[] { clip, clip }, "joined" + output);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        (await PicturesAsync(result.OutputPath!)).Should().Be(150);
    }

    // serves-spec: SPEC-003#I57 - with no B-pictures nothing is reordered: a picture with no time still gets the right one.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mp4")]
    [InlineData(".mkv")]
    public async Task A_clip_without_reordered_pictures_joins_as_before(string output)
    {
        RequireBinaries();
        var clip = await StreamAsync("clip.mpg", "libx264", bPictures: 0, format: "mpeg");

        var result = await JoinAsync(new[] { clip, clip }, "joined" + output);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        var shown = await ShownAsync(result.OutputPath!);
        shown.Should().HaveCount(150).And.BeInAscendingOrder();
    }

    // serves-spec: SPEC-003#I56 - the sentences, which name the clip, where its clock breaks and the way that works.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task The_refusals_say_where_and_what_to_do()
    {
        RequireBinaries();
        var restarted = await RestartedAsync();
        var untimed = await StreamAsync("clip.mpg", "libx264", format: "mpeg");

        var first = await JoinAsync(new[] { restarted }, "a.mp4");
        var second = await JoinAsync(new[] { untimed }, "b.MP4");

        first.Refusal!.Mismatches.Single().Detail.Should().Be(
            "Clip 1 ('restart.vob') holds a clock that starts again about 0:03 in, as a disc can at a title or cell boundary: "
            + "joined as it is, the pictures after that point would be written at wrong times. To join: split that file in two "
            + "on the Split tab with a cut before that point, and join the two parts in its place.");
        second.Refusal!.Mismatches.Single().Detail.Should().Be(
            "Clip 1 holds H.264 pictures with no time in an MPEG program stream, and a file ending in .mp4 cannot hold them at "
            + "their right times. To join: give the output a name ending in .ts or .mpg.");
    }

    // serves-spec: SPEC-003#I57 - the repro, written first: ffmpeg works out no time for H.264 pictures in a program stream, so
    // an .mp4 showed pictures at another picture's time and reported done, and an .mkv stopped with ffmpeg's error.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("libx264", ".mp4")]
    [InlineData("libx264", ".mov")]
    [InlineData("libx264", ".m4v")]
    [InlineData("libx264", ".mkv")]
    [InlineData("libx265", ".mp4")]
    [InlineData("libx265", ".avi")]
    public async Task Pictures_ffmpeg_can_give_no_time_are_refused_where_the_output_needs_one(string codec, string output)
    {
        RequireBinaries();
        var clip = await StreamAsync("clip.mpg", codec, format: "mpeg");

        var result = await JoinAsync(new[] { clip, clip }, "joined" + output);

        result.Success.Should().BeFalse("the output would show pictures at wrong times, or ffmpeg stop");
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Which;
        mismatch.Field.Should().Be("untimed_pictures", mismatch.Detail);
        mismatch.Detail.Should().StartWith("Clips 1 and 2");
        File.Exists(In("joined" + output)).Should().BeFalse();
    }

    // ----- T-447: the same in a transport stream, and a clock that jumps ahead ---------------------------------------------

    /// <summary>A transport stream put end to end with itself, as stream segments that each start their own clock: 150 pictures.</summary>
    private async Task<string> RestartedTransportAsync(string codec = "mpeg2video", string seconds = "3")
    {
        var stream = await StreamAsync("half.ts", codec, format: "mpegts", seconds: seconds);
        return EndToEnd("restart.ts", stream, stream);
    }

    /// <summary>A file whose clock jumps 10 minutes ahead halfway, sound and picture together: 150 pictures.</summary>
    private async Task<string> JumpedAsync(string format, string codec = "mpeg2video", string seconds = "3")
    {
        var extension = format == "mpegts" ? ".ts" : ".vob";
        var first = await StreamAsync("first" + extension, codec, format: format, seconds: seconds);
        var later = In("later" + extension);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(first)
            .Raw("-map", "0:v", "-map", "0:a", "-c", "copy")
            .Raw(format == "mpegts" ? "-output_ts_offset" : "-muxpreload", "600")
            .Raw("-f", format).Output(later));
        return EndToEnd("jumped" + extension, first, later);
    }

    /// <summary>
    /// A screen recording's shape: one picture stands still for 30 s, and the sound runs on under it. Without
    /// <paramref name="sound"/> there is picture only.
    /// </summary>
    private async Task<string> StillAsync(string format, bool sound = true)
    {
        var path = In("still" + (format == "mpegts" ? ".ts" : ".vob"));
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=40:size=320x240:rate=25");
        if (sound)
        {
            args = args.Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=40").Raw("-c:a", "ac3");
        }

        await MakeAsync(args.Raw("-vf", "select='lt(t,5)+gt(t,35)'", "-fps_mode", "passthrough")
            .Raw("-c:v", "mpeg2video", "-bf", "2", "-g", "15", "-f", format).Output(path));
        return path;
    }

    // serves-spec: SPEC-003#I56 - T-447, the repro written first: the second stretch was written over the first, half the
    // pictures sharing a time with another, and the join reported done.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("mpeg2video", ".mp4")]
    [InlineData("mpeg2video", ".mkv")]
    [InlineData("mpeg2video", ".ts")]
    [InlineData("libx264", ".mp4")]
    public async Task A_transport_stream_whose_clock_starts_again_is_refused(string codec, string output)
    {
        RequireBinaries();
        var restarted = await RestartedTransportAsync(codec);

        var result = await JoinAsync(new[] { restarted }, "joined" + output);

        result.Success.Should().BeFalse("the file would hold pictures at wrong times");
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Which;
        mismatch.Field.Should().Be("clock_restart", mismatch.Detail);
        File.Exists(In("joined" + output)).Should().BeFalse();
    }

    // serves-spec: SPEC-003#I58 - T-447, the repro written first: one picture stayed on screen for the 10 minutes the clock
    // jumped, in a file of 603 s, and the join reported done.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("dvd", "mpeg2video", ".mp4")]
    [InlineData("dvd", "mpeg2video", ".vob")]
    [InlineData("mpegts", "mpeg2video", ".mp4")]
    [InlineData("mpegts", "mpeg2video", ".ts")]
    [InlineData("mpegts", "libx264", ".mkv")]
    public async Task A_clip_whose_clock_jumps_ahead_is_refused_and_named(string format, string codec, string output)
    {
        RequireBinaries();
        var whole = await StreamAsync("whole" + (format == "mpegts" ? ".ts" : ".vob"), codec, format: format);
        var jumped = await JumpedAsync(format, codec);

        var result = await JoinAsync(new[] { whole, jumped }, "joined" + output);

        result.Success.Should().BeFalse("one picture would stand for the whole jump");
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Which;
        mismatch.Field.Should().Be("clock_jump", mismatch.Detail);
        mismatch.Detail.Should().StartWith("Clip 2 ('" + Path.GetFileName(jumped) + "')").And.Contain("jumps 9:57 ahead about 0:03 in");
        File.Exists(In("joined" + output)).Should().BeFalse();
    }

    // serves-spec: SPEC-003#I58 - the sentence, which names the clip, how far the clock jumps, where, and the way that works.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task The_jump_refusal_says_where_and_what_to_do()
    {
        RequireBinaries();
        var jumped = await JumpedAsync("mpegts");

        var result = await JoinAsync(new[] { jumped }, "a.mp4");

        result.Refusal!.Mismatches.Single().Detail.Should().Be(
            "Clip 1 ('jumped.ts') holds a clock that jumps 9:57 ahead about 0:03 in, picture and sound together, as recordings "
            + "put end to end can: joined as it is, one picture would stay on screen for that long. To join: split that file in "
            + "two on the Split tab with a cut before that point, and join the two parts in its place.");
    }

    // serves-spec: SPEC-003#I58 - review of the ways named: a split with a cut before the jump gives parts that join with
    // every picture, none standing still.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("dvd")]
    [InlineData("mpegts")]
    public async Task A_jumped_clip_split_before_the_jump_joins(string format)
    {
        RequireBinaries();
        var shown = await SplitThenJoinAsync(await JumpedAsync(format), keyframe: 2);

        shown.Should().HaveCount(150);
        shown.Zip(shown.Skip(1), (a, b) => b - a).Should().OnlyContain(step => step < 0.2);
    }

    // serves-spec: SPEC-003#I56 - T-447: a transport stream whose clock goes back by over 10 s is mended by a split too.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_restarted_transport_stream_split_in_two_joins()
    {
        RequireBinaries();
        var restarted = await RestartedTransportAsync(seconds: "12");
        var refused = await JoinAsync(new[] { restarted }, "refused.mp4");
        refused.Refusal!.Mismatches.Single().Detail.Should()
            .Contain("as stream segments put end to end can")
            .And.EndWith("To join: split that file in two on the Split tab with a cut before that point, and join the two parts in its place.");

        var shown = await SplitThenJoinAsync(restarted, keyframe: 3);

        shown.Should().HaveCount(600);
        shown.Zip(shown.Skip(1), (a, b) => b - a).Should().OnlyContain(step => step < 0.2);
    }

    // serves-spec: SPEC-003#I56 - T-447: one that goes back by 10 s or less keeps a still stretch in the split's parts, so no
    // split is named.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_transport_stream_that_restarts_within_ten_seconds_is_not_sent_to_the_split_tab()
    {
        RequireBinaries();
        var restarted = await RestartedTransportAsync();

        var result = await JoinAsync(new[] { restarted }, "joined.mp4");

        result.Refusal!.Mismatches.Single().Detail.Should().Be(
            "Clip 1 ('restart.ts') holds a clock that starts again about 0:03 in, as stream segments put end to end can: joined "
            + "as it is, the pictures after that point would be written at wrong times. It cannot be joined as it is, and a "
            + "split would not mend its clock. Where it was put together from separate files, join those in its place.");
    }

    // serves-spec: SPEC-003#I56 - T-447: a transport stream whose clock starts again far below the file's start is read as
    // wrapped round, a step far ahead, and a split mends that too.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_transport_stream_that_restarts_far_below_split_in_two_joins()
    {
        RequireBinaries();
        var early = await StreamAsync("early.ts", format: "mpegts");
        var late = In("late.ts");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(early)
            .Raw("-map", "0", "-c", "copy", "-output_ts_offset", "1000").Output(late));
        var restarted = EndToEnd("restart.ts", late, early);
        var refused = await JoinAsync(new[] { restarted }, "refused.mp4");
        refused.Refusal!.Mismatches.Should().ContainSingle().Which.Detail.Should()
            .EndWith("To join: split that file in two on the Split tab with a cut before that point, and join the two parts in its place.");

        var shown = await SplitThenJoinAsync(restarted, keyframe: 2);

        shown.Should().HaveCount(150);
        shown.Zip(shown.Skip(1), (a, b) => b - a).Should().OnlyContain(step => step < 0.2);
    }

    // serves-spec: SPEC-003#I56 - review: one step back of 10 s or less anywhere in a transport stream leaves a still stretch in
    // a split's parts, though the first one goes back further.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_transport_stream_with_a_later_short_restart_is_not_sent_to_the_split_tab()
    {
        RequireBinaries();
        var longer = await StreamAsync("long.ts", format: "mpegts", seconds: "12");
        var shorter = await StreamAsync("short.ts", format: "mpegts", seconds: "5");
        var clip = EndToEnd("three.ts", longer, shorter, shorter);

        var result = await JoinAsync(new[] { clip }, "joined.mp4");

        result.Refusal!.Mismatches.Should().ContainSingle().Which.Detail.Should().EndWith("join those in its place.");
    }

    // serves-spec: SPEC-003#I56 - review: a first stretch with no keyframe to cut at before the restart, and every later one
    // after it: the refusal does not send anyone to the Split tab.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_restart_with_no_keyframe_before_it_is_not_sent_to_the_split_tab()
    {
        RequireBinaries();
        var stream = await StreamAsync("first.ts", format: "mpegts", seconds: "0.4");
        var late = In("late.ts");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(stream)
            .Raw("-map", "0", "-c", "copy", "-output_ts_offset", "1000").Output(late));
        var clip = EndToEnd("restart.ts", late, await StreamAsync("rest.ts", format: "mpegts"));

        var result = await JoinAsync(new[] { clip }, "joined.mp4");

        result.Refusal!.Mismatches.Should().ContainSingle().Which.Detail.Should()
            .EndWith("It cannot be joined: the Split tab finds no place to cut it before that point.");
    }

    // serves-spec: SPEC-003#I58 - review: the first recording's sound runs on past its picture. The split took that for a still
    // picture and kept the jump, so its parts were refused again.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("dvd")]
    [InlineData("mpegts")]
    public async Task A_jumped_clip_whose_sound_overhangs_the_picture_splits_and_joins(string format)
    {
        RequireBinaries();
        var extension = format == "mpegts" ? ".ts" : ".vob";
        var first = In("overhang" + extension);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=3:size=320x240:rate=25")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=4.5")
            .Raw("-c:v", "mpeg2video", "-bf", "2", "-g", "15", "-c:a", "ac3", "-f", format).Output(first));
        var later = In("later" + extension);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(first)
            .Raw("-map", "0:v", "-map", "0:a", "-c", "copy")
            .Raw(format == "mpegts" ? "-output_ts_offset" : "-muxpreload", "600")
            .Raw("-f", format).Output(later));

        var shown = await SplitThenJoinAsync(EndToEnd("jumped" + extension, first, later), keyframe: 2);

        shown.Should().HaveCount(150);
        shown.Zip(shown.Skip(1), (a, b) => b - a).Should().OnlyContain(step => step < 2, "the sound ran 1.5 s longer");
    }

    // serves-spec: SPEC-003#I58 - review: a still picture of over an hour whose sound runs on was refused as a clock that
    // started again.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_still_picture_of_over_an_hour_with_sound_still_joins()
    {
        RequireBinaries();
        var still = In("hour.ts");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=3710:size=160x120:rate=1")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=3710")
            .Raw("-vf", "select='lt(t,5)+gt(t,3700)'", "-fps_mode", "passthrough")
            .Raw("-c:v", "mpeg2video", "-g", "5", "-c:a", "ac3", "-b:a", "64k", "-f", "mpegts").Output(still));

        var result = await JoinAsync(new[] { still }, "joined.mp4");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        var shown = await ShownAsync(result.OutputPath!);
        shown.Zip(shown.Skip(1), (a, b) => b - a).Should().ContainSingle(step => step > 3600);
    }

    // serves-spec: SPEC-001#I84 - review: where the sound stops for part of a still picture, ffmpeg mending the clock at its own
    // limit would move the picture and not the sound, so a split keeps the step, and the join takes the clip as it is.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(3, 17, 11)]  // 14 s of picture, 8 s of it with no sound
    [InlineData(3, 33, 19)]  // 30 s of picture, 16 s with no sound
    public async Task A_split_keeps_picture_and_sound_together_where_the_sound_stops_for_part_of_a_still(
        int from, int pictureTo, int soundTo)
    {
        RequireBinaries();
        var clip = In("partial.ts");
        var length = pictureTo + 13;
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", $"testsrc=duration={length}:size=320x240:rate=25")
            .Raw("-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={length}")
            .Raw("-vf", $"select='lt(t,{from})+gt(t,{pictureTo})'", "-af", $"aselect='lt(t,{from})+gt(t,{soundTo})'")
            .Raw("-fps_mode", "passthrough", "-c:v", "libx264", "-bf", "2", "-g", "15", "-c:a", "aac", "-f", "mpegts")
            .Output(clip));

        var shown = await SplitThenJoinAsync(clip, keyframe: 2);

        var picture = await SmartCutJointTiming.PacketsAsync(In("joined.mp4"), "v:0");
        var sound = await SmartCutJointTiming.PacketsAsync(In("joined.mp4"), "a:0");
        shown.Should().NotBeEmpty();
        Math.Abs(picture.Max(p => p.Pts) - sound.Max(p => p.Pts)).Should().BeLessThan(0.5);
    }

    /// <summary>
    /// A copy of a transport stream with its clock moved on by <paramref name="seconds"/>, its own times kept: read without
    /// <c>-copyts</c>, ffmpeg would take a still picture's step in it for a broken clock and move the picture.
    /// </summary>
    private async Task<string> MovedAsync(string path, string name, string seconds)
    {
        var moved = In(name);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-copyts").Input(path)
            .Raw("-map", "0", "-c", "copy", "-muxdelay", "0", "-output_ts_offset", seconds).Output(moved));
        return moved;
    }

    // serves-spec: SPEC-003#I58 - review: a still picture elsewhere in the file raises the step a split allows, over a short
    // jump, which it then keeps: no split is named.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_jump_a_split_would_keep_is_not_sent_to_the_split_tab()
    {
        RequireBinaries();
        var still = await StillAsync("mpegts");
        var later = await MovedAsync(still, "later.ts", "60");

        var result = await JoinAsync(new[] { EndToEnd("both.ts", still, later) }, "joined.mp4");

        result.Refusal!.Mismatches.Should().ContainSingle().Which.Detail.Should()
            .Contain("holds a clock that jumps").And.EndWith("join those in its place.");
    }

    // serves-spec: SPEC-001#I84 - review: a split of a file with a still and a jump keeps its picture and sound together.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_split_of_a_still_and_a_jump_keeps_picture_and_sound_together()
    {
        RequireBinaries();
        var still = await StillAsync("mpegts");
        var later = await MovedAsync(still, "later.ts", "60");
        var clip = EndToEnd("both.ts", still, later);
        var probe = new MediaProbe(new FfprobeRunner(Locator()));
        await probe.ProbeAsync(clip);
        var keyframes = await probe.GetKeyframesAsync(clip);

        var split = await new SplitEngine(new FfmpegRunner(Locator()), probe, new ErrorLogWriter(In("logs")))
            .SplitAsync(new SplitRequest(clip, new[] { keyframes[2] }, In("parts")));

        foreach (var part in split.Segments)
        {
            var picture = await SmartCutJointTiming.PacketsAsync(part.Path, "v:0");
            var sound = await SmartCutJointTiming.PacketsAsync(part.Path, "a:0");
            Math.Abs(picture.Max(p => p.Pts) - sound.Max(p => p.Pts)).Should().BeLessThan(0.5, Path.GetFileName(part.Path));
        }
    }

    // serves-spec: SPEC-003#I58 - review: one jump a split would keep is enough to name none, though the first is mended; and
    // so beside a clock that starts again.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("140", "200")] // jumps of 100 s and 20 s
    [InlineData("0", "60")]    // a restart, then a jump of 20 s
    public async Task A_later_break_a_split_would_keep_is_not_sent_to_the_split_tab(string second, string third)
    {
        RequireBinaries();
        var still = await StillAsync("mpegts");
        var clip = EndToEnd("three.ts", still, await MovedAsync(still, "second.ts", second), await MovedAsync(still, "third.ts", third));

        var result = await JoinAsync(new[] { clip }, "joined.mp4");

        result.Refusal!.Mismatches.Should().ContainSingle().Which.Detail.Should().EndWith("join those in its place.");
    }

    private async Task<IReadOnlyList<double>> SplitThenJoinAsync(string path, int keyframe)
    {
        var probe = new MediaProbe(new FfprobeRunner(Locator()));
        await probe.ProbeAsync(path);
        var keyframes = await probe.GetKeyframesAsync(path);
        var split = await new SplitEngine(new FfmpegRunner(Locator()), probe, new ErrorLogWriter(In("logs")))
            .SplitAsync(new SplitRequest(path, new[] { keyframes[keyframe] }, In("parts")));
        var parts = split.Segments.Select(s => s.Path).ToArray();
        parts.Should().HaveCount(2);

        var result = await JoinAsync(parts, "joined.mp4");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        return await ShownAsync(result.OutputPath!);
    }

    // serves-spec: SPEC-003#I58 - the other side of the jump: a picture that stands still for long while the sound runs on is
    // the source's own, and the join keeps it.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("dvd")]
    [InlineData("mpegts")]
    public async Task A_long_still_picture_with_sound_still_joins(string format)
    {
        RequireBinaries();
        var still = await StillAsync(format);

        var result = await JoinAsync(new[] { still, still }, "joined.mp4");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        var shown = await ShownAsync(result.OutputPath!);
        var steps = shown.Zip(shown.Skip(1), (a, b) => b - a).ToList();
        steps.Should().OnlyContain(step => step > 0.005);
        steps.Count(step => step > 29 && step < 31).Should().Be(2, "each copy keeps its own still");
    }

    // serves-spec: SPEC-003#I58 - with no sound there is nothing to tell a still picture from a jumped clock by: joined as
    // before, the stated limit.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_long_still_picture_with_no_sound_joins_as_before()
    {
        RequireBinaries();
        var still = await StillAsync("mpegts", sound: false);

        var result = await JoinAsync(new[] { still }, "joined.mp4");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
    }

    // serves-spec: SPEC-003#I56 - a running clock that wraps past its 33 bits is not a restart.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_transport_stream_whose_clock_wraps_joins()
    {
        RequireBinaries();
        var stream = await StreamAsync("plain.ts", format: "mpegts", seconds: "8");
        var wrapped = In("wraps.ts");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(stream)
            .Raw("-map", "0", "-c", "copy", "-output_ts_offset", "95439.7").Output(wrapped));

        var result = await JoinAsync(new[] { wrapped, stream }, "joined.mp4");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        var shown = await ShownAsync(result.OutputPath!);
        shown.Should().HaveCount(400).And.BeInAscendingOrder();
    }
}
