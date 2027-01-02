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

    // ----- a sound that stops where the picture runs on ---------------------------------------------------------------------

    // serves-spec: SPEC-001#I84 - T-449 repro, written first: the sound's gaps were read only across a long step of the picture,
    // so ffmpeg took the pause for a broken clock and everything after it came out 15 s early.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mpegts")]
    [InlineData("dvd")]
    public async Task A_split_keeps_sound_that_pauses_while_the_picture_runs(string format)
    {
        RequireBinaries();
        var clip = await SourceAsync("pause" + Extension(format), format, 30, soundFilter: "aselect='lt(t,8)+gt(t,23)'");

        var split = await SplitAsync(clip, new[] { 2 });

        var last = split.Segments[^1].Path;
        LongestGap(await SoundAsync(last)).Should().BeApproximately(15, 0.3, "the pause is the file's own");
        await InStepAsync(last);
    }

    // serves-spec: SPEC-001#I84 - T-449 repro: the tracks' times were read as one, so a second track's pause was filled by the
    // first and it came out 20 s early.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_split_keeps_a_second_tracks_pause_over_a_still_picture()
    {
        RequireBinaries();
        var clip = await TwoTracksAsync("two.ts", 40, "select='lt(t,10)+gt(t,24)'", "aselect='lt(t,8)+gt(t,28)'");

        var split = await SplitAsync(clip, new[] { 2 });

        var last = split.Segments[^1].Path;
        await InStepAsync(last);
        await InStepAsync(last, "a:1");
    }

    // serves-spec: SPEC-001#I84 - T-449 repro: after a jump, a second track that comes back 14 s after the first came out 14 s early.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_split_keeps_a_second_track_that_comes_back_late_after_a_jump()
    {
        RequireBinaries();
        var first = await TwoTracksAsync("first.ts", 3, null, null);
        var late = await TwoTracksAsync("late.ts", 24, null, "aselect='gt(t,14)'");
        var clip = EndToEnd("jumped.ts", first, await MovedAsync(late, "moved.ts", "600"));

        var split = await SplitAsync(clip, new[] { 2 });

        var last = split.Segments[^1].Path;
        LongestGap(await PictureAsync(last)).Should().BeLessThan(0.2, "the jump itself is still mended");
        await InStepAsync(last);
        await InStepAsync(last, "a:1");
    }

    // ----- a time two stretches of a restarted clock both have --------------------------------------------------------------

    // serves-spec: SPEC-001#I94 - T-449 repro: a part written on its own was sought in the later stretch.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_part_at_a_time_two_stretches_share_is_written_from_the_first(bool toTheEnd)
    {
        RequireBinaries();
        var first = await SourceAsync("first.ts", "mpegts", 12);
        var second = await SourceAsync("second.ts", "mpegts", 12, source: "testsrc2");
        var clip = EndToEnd("shared.ts", first, await MovedAsync(second, "later.ts", "6.25"));
        var cuts = toTheEnd ? new[] { 9.0 } : new[] { 9.0, 10.2 };

        var split = await SplitAtAsync(clip, cuts, selected: new[] { 2 });

        var part = split.Segments.Single().Path;
        var source = await PictureDataAsync(first);
        var written = await PictureDataAsync(part);
        source.Should().Contain(written[0], "the part starts in the first stretch, which holds its time first");
        var times = await PictureAsync(part);
        var length = times[^1] - times[0];
        if (toTheEnd)
        {
            length.Should().BeGreaterThan(14, "the rest of the first stretch and all of the second");
        }
        else
        {
            length.Should().BeInRange(0.9, 1.5);
        }
    }

    // serves-spec: SPEC-001#I94 - T-449 review: over 10 s into the file, where an input offset would be mended away.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mpegts")]
    [InlineData("dvd")]
    public async Task A_part_far_into_a_shared_time_is_written_from_the_first(string format)
    {
        RequireBinaries();
        var first = await SourceAsync("first" + Extension(format), format, 20);
        var second = await SourceAsync("second" + Extension(format), format, 12, source: "testsrc2");
        var clip = EndToEnd("far" + Extension(format), first, await MovedAsync(second, "later" + Extension(format), "6.25"));

        var split = await SplitAtAsync(clip, new[] { 14.0, 16.0 }, selected: new[] { 2 });

        var part = split.Segments.Single().Path;
        var written = await PictureDataAsync(part);
        var source = (await PictureDataAsync(first)).ToList();
        source.IndexOf(written[0]).Should().BeInRange(345, 400, "the part starts about 14 s into the first stretch");
        var times = await PictureAsync(part);
        (times[^1] - times[0]).Should().BeInRange(0.8, 2.6);
    }

    // serves-spec: SPEC-001#I94 - T-449 review: a cut only the later stretch has a keyframe at: the first stretch's part
    // starts at its own next keyframe, picture and sound together, and that is said.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_part_the_first_stretch_has_no_keyframe_for_says_it_starts_late()
    {
        RequireBinaries();
        var first = await SourceAsync("first.ts", "mpegts", 12);
        var second = await SourceAsync("second.ts", "mpegts", 12, source: "testsrc2");
        var clip = EndToEnd("shared.ts", first, await MovedAsync(second, "later.ts", "6.25"));

        var split = await SplitAtAsync(clip, new[] { 8.0, 10.2 }, selected: new[] { 2 });

        var part = split.Segments.Single().Path;
        (await PictureDataAsync(first)).Should().Contain((await PictureDataAsync(part))[0]);
        split.Warnings.Should().Contain(
            "Part 2 starts under a second after its cut: this video holds two recordings at that time, and the first has no cut point there.");
        var picture = await PictureAsync(part);
        var sound = await SoundAsync(part);
        Math.Abs(picture[0] - sound[0]).Should().BeLessThan(0.2, "sound and picture start together");
    }

    // serves-spec: SPEC-001#I94 - T-449 review: a cut before the part that the first stretch has no keyframe at pushed the
    // part's own start on. And a part with none of the first stretch's keyframes inside it holds nothing of its range.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task An_earlier_cut_the_first_stretch_has_no_keyframe_for_moves_no_later_part()
    {
        RequireBinaries();
        var first = await SourceAsync("first.ts", "mpegts", 20, group: 125);
        var second = await SourceAsync("second.ts", "mpegts", 20, source: "testsrc2", group: 125);
        var clip = EndToEnd("shared.ts", first, await MovedAsync(second, "later.ts", "7.25"));

        var split = await SplitAtAsync(clip, new[] { 12.2, 15.0 }, selected: new[] { 3 });

        var source = (await PictureDataAsync(first)).ToList();
        source.IndexOf((await PictureDataAsync(split.Segments.Single().Path))[0]).Should().Be(375, "its keyframe, 15 s in");
        split.Warnings.Should().NotContain(w => w.Contains("after its cut"));

        var between = () => SplitAtAsync(clip, new[] { 12.2, 15.0 }, selected: new[] { 2 }, into: "between");
        (await between.Should().ThrowAsync<SplitException>()).Which.Message.Should().Contain(
            "the first has no cut point inside the part");
        Directory.GetFiles(In("between")).Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I94 - T-449 review: a recording whose sound starts before its first keyframe is not said late.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_part_of_a_recording_that_starts_between_keyframes_is_not_said_late()
    {
        RequireBinaries();
        var first = await SourceAsync("first.ts", "mpegts", 14, pictureFilter: "select='gte(t,1.3)'");
        var second = await SourceAsync("second.ts", "mpegts", 12, source: "testsrc2");
        var clip = EndToEnd("shared.ts", first, await MovedAsync(second, "later.ts", "6.25"));

        var split = await SplitAtAsync(clip, new[] { 9.0, 10.2 }, selected: new[] { 2 });

        var source = (await PictureDataAsync(first)).ToList();
        source.IndexOf((await PictureDataAsync(split.Segments.Single().Path))[0]).Should().Be(225, "its keyframe, 9 s in");
        split.Warnings.Should().NotContain(w => w.Contains("after its cut"));
    }

    // serves-spec: SPEC-001#I93 - T-449 review: a later stretch's damaged picture is not said of the first stretch's parts.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_later_stretchs_damaged_picture_refuses_nothing_before_it()
    {
        RequireBinaries();
        var first = await SourceAsync("first.ts", "mpegts", 20);
        var second = await SourceAsync("second.ts", "mpegts", 20, source: "testsrc2");
        var later = await MovedAsync(second, "later.ts", "0.25");
        Damage(later, picture: 125, -3);
        var clip = EndToEnd("damaged.ts", first, later);

        var one = await SplitAtAsync(clip, new[] { 14.0 }, selected: new[] { 1 });
        one.Warnings.Should().NotContain(w => w.Contains("damaged"));

        var two = await SplitAtAsync(clip, new[] { 14.0, 16.0 }, selected: new[] { 2 }, into: "two");
        var source = (await PictureDataAsync(first)).ToList();
        source.IndexOf((await PictureDataAsync(two.Segments.Single().Path))[0]).Should().BeInRange(345, 400);
        two.Warnings.Should().NotContain(w => w.Contains("damaged"));
    }

    // serves-spec: SPEC-001#I94 - T-449 review: read from the start, a jump before the part moves it.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_part_at_a_shared_time_after_a_jump_is_refused()
    {
        RequireBinaries();
        var first = await SourceAsync("first.ts", "mpegts", 6);
        var second = await SourceAsync("second.ts", "mpegts", 12, source: "testsrc2");
        var third = await SourceAsync("third.ts", "mpegts", 12);
        var clip = EndToEnd(
            "jumped.ts", first, await MovedAsync(second, "b.ts", "600"), await MovedAsync(third, "c.ts", "606.25"));

        var split = () => SplitAtAsync(clip, new[] { 608.65, 609.6 }, selected: new[] { 2 });

        (await split.Should().ThrowAsync<SplitException>()).Which.Message.Should().Contain("it jumps or is damaged before that cut");
        Written().Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I94 - T-449 review: the clock starts again below where the file begins.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_cut_below_the_files_start_is_refused()
    {
        RequireBinaries();
        var first = await SourceAsync("first.ts", "mpegts", 12);
        var second = await SourceAsync("second.ts", "mpegts", 50, source: "testsrc2");
        var clip = EndToEnd(
            "below.ts", await MovedAsync(first, "a.ts", "600"), await MovedAsync(second, "b.ts", "560"));

        var split = () => SplitAtAsync(clip, new[] { 8.0 }, selected: new[] { 2 });

        (await split.Should().ThrowAsync<SplitException>()).Which.Message.Should().Contain("an earlier time than the video begins at");
        Written().Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I93 - T-449 review: a damaged sound time, which its packet passes on to the frames behind it.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_damaged_sound_time_is_said()
    {
        RequireBinaries();
        var clip = await SourceAsync("damaged.ts", "mpegts", 12);
        Damage(clip, picture: 15, 5, sound: true);

        var split = await SplitAsync(clip, new[] { 12 });

        split.Warnings.Should().Contain(w => w.StartsWith("Part 1 holds a damaged sound time, about 0:0"));
        split.Warnings.Should().Contain(w => w.StartsWith("The cuts after the damaged sound time") && w.EndsWith("about 5 s early."));
    }

    // ----- a program stream with no sound ------------------------------------------------------------------------------------

    // serves-spec: SPEC-001#I84 - T-449 repro: ffmpeg mended the still, so a cut after it was refused as a jumping clock and the
    // still's seconds were gone from the part that held it.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("dvd")]
    [InlineData("mpeg")]
    public async Task A_split_keeps_a_silent_program_streams_still(string format)
    {
        RequireBinaries();
        var clip = await SilentAsync("still" + Extension(format), format, 30, "select='lt(t,3)+gt(t,17)'");

        var before = await SplitAsync(clip, new[] { 2 }, into: "before");
        LongestGap(await PictureAsync(before.Segments[^1].Path)).Should().BeApproximately(14, 0.3);

        var after = await SplitAsync(clip, new[] { 10 }, into: "after");
        after.Segments.Should().HaveCount(2);
        LongestGap(await PictureAsync(after.Segments[0].Path)).Should().BeApproximately(14, 0.3);
        after.Warnings.Should().NotContain(w => w.Contains("clock"));
    }

    // ----- a later stretch whose first keyframe states no decoding time -------------------------------------------------------

    // serves-spec: SPEC-001#I84 - T-449 repro of the review's crafted file: a recording with no sound between two with it, the
    // later ones muxed by ffmpeg's vob muxer.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_split_of_vob_muxed_recordings_keeps_every_picture_in_its_place()
    {
        RequireBinaries();
        var sounded = await SourceAsync("first.vob", "dvd", 9);
        var silent = await SilentAsync("silent.vob", "dvd", 12);
        var clip = EndToEnd(
            "three.vob",
            sounded,
            await MovedAsync(silent, "middle.vob", "600", sound: false, muxer: "vob"),
            await MovedAsync(sounded, "last.vob", "1200", muxer: "vob"));

        var split = await SplitAsync(clip, new[] { 5 });

        foreach (var part in split.Segments)
        {
            LongestGap(await PictureAsync(part.Path)).Should().BeLessThan(0.2, Path.GetFileName(part.Path));
        }

        await InStepAsync(split.Segments[^1].Path);
    }

    // ----- one damaged picture time ------------------------------------------------------------------------------------------

    // serves-spec: SPEC-001#I93 - T-449 repro: ffmpeg acts on one damaged time and never undoes it, and the split said nothing.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(-3, 3)]
    [InlineData(5, 5)]
    public async Task A_damaged_picture_time_is_said(double shift, int seconds)
    {
        RequireBinaries();
        var clip = await SourceAsync("damaged.ts", "mpegts", 12);
        Damage(clip, picture: 125, shift);

        var split = await SplitAsync(clip, new[] { 12 });

        split.Warnings.Should().Contain(
            $"Part 1 holds a damaged picture time, about 0:05 in: it may show one picture, with no sound, for about {seconds} s there.");
        split.Warnings.Should().Contain(
            $"The cuts after the damaged picture time about 0:05 in may fall about {seconds} s early.");
        LongestGap(await PictureAsync(split.Segments[0].Path)).Should().BeGreaterThan(seconds - 0.5, "the break the warning is about");
    }

    // serves-spec: SPEC-001#I93 - a part written on its own after the damaged time is sought past it, and is not told of it.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task A_part_sought_past_a_damaged_time_is_not_told_of_it()
    {
        RequireBinaries();
        var clip = await SourceAsync("damaged.ts", "mpegts", 12);
        Damage(clip, picture: 125, -3);

        var split = await SplitAsync(clip, new[] { 12 }, selected: new[] { 2 });

        split.Warnings.Should().NotContain(w => w.Contains("damaged"));
        var times = await PictureAsync(split.Segments.Single().Path);
        (times[^1] - times[0]).Should().BeInRange(4, 5.5, "from 7.2 s to the end");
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
        string name, string format, int seconds, string? pictureFilter = null, string? soundFilter = null, string source = "testsrc",
        int group = 15)
    {
        var path = In(name);
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", $"{source}=duration={seconds}:size=320x240:rate=25")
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
            .Raw("-c:v", format == "mpegts" ? "libx264" : "mpeg2video", "-bf", format == "mpegts" ? "0" : "2")
            .Raw("-g", group.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Raw("-c:a", format == "mpeg" ? "mp2" : "ac3", "-f", format).Output(path));
        return path;
    }

    /// <summary>Picture only, as <see cref="SourceAsync"/> makes it.</summary>
    private async Task<string> SilentAsync(string name, string format, int seconds, string? pictureFilter = null)
    {
        var path = In(name);
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", $"testsrc=duration={seconds}:size=320x240:rate=25");
        if (pictureFilter is not null)
        {
            args.Raw("-vf", pictureFilter, "-fps_mode", "passthrough");
        }

        await MakeAsync(args
            .Raw("-c:v", format == "mpegts" ? "libx264" : "mpeg2video", "-bf", format == "mpegts" ? "0" : "2", "-g", "15")
            .Raw("-f", format).Output(path));
        return path;
    }

    /// <summary>A transport stream as <see cref="SourceAsync"/> makes it, with a second sound track.</summary>
    private async Task<string> TwoTracksAsync(
        string name, int seconds, string? pictureFilter, string? secondSoundFilter)
    {
        var path = In(name);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", $"testsrc=duration={seconds}:size=320x240:rate=25")
            .Raw("-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={seconds}")
            .Raw("-f", "lavfi", "-i", $"sine=frequency=600:sample_rate=48000:duration={seconds}")
            .Raw("-filter_complex", $"[0:v]{pictureFilter ?? "null"}[v];[2:a]{secondSoundFilter ?? "anull"}[b]")
            .Raw("-map", "[v]", "-map", "1:a", "-map", "[b]", "-fps_mode", "passthrough")
            .Raw("-c:v", "libx264", "-bf", "0", "-g", "15", "-c:a", "ac3", "-f", "mpegts").Output(path));
        return path;
    }

    /// <summary>
    /// A copy with its clock moved on by <paramref name="seconds"/>. A sound that starts late is looked for well into the file.
    /// </summary>
    private async Task<string> MovedAsync(string path, string name, string seconds, bool sound = true, string muxer = "dvd")
    {
        var moved = In(name);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-analyzeduration", "40M", "-probesize", "100M")
            .Input(path).Raw("-map", "0:v").Raw(sound ? new[] { "-map", "0:a" } : Array.Empty<string>()).Raw("-c", "copy")
            .Raw(path.EndsWith(".ts", StringComparison.Ordinal) ? "-output_ts_offset" : "-muxpreload", seconds)
            .Raw("-f", path.EndsWith(".ts", StringComparison.Ordinal) ? "mpegts" : muxer)
            .Output(moved));
        return moved;
    }

    /// <summary>
    /// Moves the times of one packet of a transport stream, by number, in the file's own bytes: a damaged time. The packet is a
    /// picture's, or with <paramref name="sound"/> one of the AC-3 sound's.
    /// </summary>
    private static void Damage(string path, int picture, double seconds, bool sound = false)
    {
        var bytes = File.ReadAllBytes(path);
        var seen = -1;
        for (var at = 0; at + 188 <= bytes.Length; at += 188)
        {
            if ((bytes[at + 1] & 0x40) == 0)
            {
                continue; // no PES packet starts here
            }

            var pes = at + 4 + ((bytes[at + 3] & 0x20) != 0 ? 1 + bytes[at + 4] : 0);
            if (pes + 19 > at + 188 || bytes[pes] != 0 || bytes[pes + 1] != 0 || bytes[pes + 2] != 1
                || (sound ? bytes[pes + 3] != 0xBD : (bytes[pes + 3] & 0xF0) != 0xE0) || ++seen != picture)
            {
                continue;
            }

            if ((bytes[pes + 7] & 0x80) != 0)
            {
                Shift(bytes, pes + 9, seconds);
            }

            if ((bytes[pes + 7] & 0x40) != 0)
            {
                Shift(bytes, pes + 14, seconds);
            }

            File.WriteAllBytes(path, bytes);
            return;
        }

        throw new InvalidOperationException($"no picture {picture}");
    }

    /// <summary>Adds to one 33-bit 90 kHz time of a PES header.</summary>
    private static void Shift(byte[] b, int at, double seconds)
    {
        var time = ((long)((b[at] >> 1) & 7) << 30) | ((long)b[at + 1] << 22) | ((long)(b[at + 2] >> 1) << 15)
            | ((long)b[at + 3] << 7) | (long)(b[at + 4] >> 1);
        time += (long)(seconds * 90000);
        b[at] = (byte)((b[at] & 0xF1) | (int)(((time >> 30) & 7) << 1));
        b[at + 1] = (byte)(time >> 22);
        b[at + 2] = (byte)((((time >> 15) & 0x7F) << 1) | 1);
        b[at + 3] = (byte)(time >> 7);
        b[at + 4] = (byte)(((time & 0x7F) << 1) | 1);
    }

    /// <summary>A checksum of each picture packet's bytes, in the order stored.</summary>
    private static async Task<IReadOnlyList<string>> PictureDataAsync(string path)
    {
        var args = FfmpegArgs.ForFfprobe().Raw("-v", "error", "-select_streams", "v:0", "-show_data_hash", "md5")
            .Raw("-show_entries", "packet=data_hash", "-print_format", "json").Input(path);
        using var json = JsonDocument.Parse(await new FfprobeRunner(Locator()).RunJsonAsync(args));
        return json.RootElement.GetProperty("packets").EnumerateArray()
            .Select(p => p.GetProperty("data_hash").GetString()!)
            .ToList();
    }

    /// <summary>Splits at the first keyframe at or after each of those times, counted from the first keyframe.</summary>
    private async Task<SplitResult> SplitAtAsync(string clip, double[] after, int[]? selected = null, string into = "parts")
    {
        var probe = new MediaProbe(new FfprobeRunner(Locator()));
        await probe.ProbeAsync(clip);
        var keyframes = await probe.GetKeyframesAsync(clip);
        var times = after.Select(s => keyframes.First(k => k >= keyframes[0] + TimeSpan.FromSeconds(s - 0.001))).ToArray();
        return await new SplitEngine(new FfmpegRunner(Locator()), probe, new ErrorLogWriter(In("logs")))
            .SplitAsync(new SplitRequest(clip, times, In(into), SelectedSegmentIndices: selected));
    }

    private static Task<IReadOnlyList<double>> SoundAsync(string path) => TimesAsync(path, "a:0");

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
    private static async Task InStepAsync(string part, string track = "a:0")
    {
        var picture = await PictureAsync(part);
        var sound = await TimesAsync(part, track);
        Math.Abs(picture[^1] - sound[^1]).Should().BeLessThan(0.5, $"{Path.GetFileName(part)} {track}");
    }
}
