using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-448: what a split says of a broken clock, over a probe that states the clock: 10 s of keyframes a second apart, cut at
/// 3 and 6 s.
/// </summary>
public sealed class SplitBrokenClockUnitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-t448u-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingTimingRunner _runner = new();

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static ClockStep Back(double from, double by, ClockStepKind kind = ClockStepKind.RestartMovedTwice) =>
        new(S(from), S(-by), kind);

    // serves-spec: SPEC-001#I93 - every place a part holds is counted, and the longest of them told.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Two_short_restarts_in_one_part_are_said_in_one_warning()
    {
        var result = await SplitAsync("mpegts", new[] { Back(7, 2), Back(8, 5) });

        result.Warnings.Should().ContainSingle(w => w.Contains("clock")).Which.Should().Be(
            "Part 3 holds 2 places where the video's clock goes back, the first about 0:07 in: it may show one picture, with "
            + "no sound, for up to 5 s at each.");
    }

    // serves-spec: SPEC-001#I93 - a jump the split keeps is said of the part that holds it, whichever that is.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task A_kept_jump_is_said_of_its_part()
    {
        var result = await SplitAsync("mpegts", new[] { new ClockStep(S(4), S(12), ClockStepKind.KeptJump) });

        result.Warnings.Should().ContainSingle(w => w.Contains("clock")).Which.Should().Be(
            "Part 2 holds a place where the video's clock jumps ahead, about 0:04 in: it may show one picture, with no sound, "
            + "for about 12 s there.");
    }

    // serves-spec: SPEC-001#I93 - a Bulk Cut row's kept part has no number on screen.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task A_kept_part_with_a_literal_name_is_named_so()
    {
        var result = await SplitAsync("mpegts", new[] { Back(7, 3) }, literal: true);

        result.Warnings.Should().Contain(w => w.StartsWith("The kept part holds a place"));
    }

    // serves-spec: SPEC-001#I93 - a restart that is mended once leaves no still, and a break under half a second is nothing
    // to see or to refuse.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(ClockStepKind.Restart, 3.0, 7.0)]
    [InlineData(ClockStepKind.RestartMovedTwice, 0.4, 7.0)]
    [InlineData(ClockStepKind.Restart, 0.4, 2.0)]
    public async Task A_break_that_leaves_nothing_wrong_is_not_said(ClockStepKind kind, double back, double from)
    {
        var result = await SplitAsync("mpegts", new[] { Back(from, back, kind) });

        result.Segments.Should().HaveCount(3);
        result.Warnings.Should().NotContain(w => w.Contains("clock"));
    }

    // serves-spec: SPEC-001#I94 - a cut a few pictures past the break is past it; a part that starts after it is written.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task A_part_that_runs_across_a_break_is_refused_and_one_after_it_is_not()
    {
        var steps = new[] { Back(2.9, 100, ClockStepKind.Restart) };

        var across = () => SplitAsync("mpegts", steps);
        (await across.Should().ThrowAsync<SplitException>()).Which.Message.Should().Be(
            "This video's clock starts again about 0:03 in, so a part cannot run across that point to a cut after it. "
            + "Nothing was written. To cut there: split at a point before 0:03 first, then cut the last part.");
        _runner.Runs.Should().BeEmpty();

        var after = await SplitAsync("mpegts", steps, selected: new[] { 2, 3 });
        after.Segments.Should().HaveCount(2);
    }

    // serves-spec: SPEC-001#I94 - review: a later restart of a stretch an earlier, longer one also covers refused a cut that
    // falls in the earlier one. A time is that of the first stretch that holds it.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task A_later_break_an_earlier_stretch_covers_refuses_nothing()
    {
        var steps = new[] { Back(8, 8, ClockStepKind.Restart), Back(2, 2, ClockStepKind.Restart) };

        var result = await SplitAsync("mpegts", steps);

        result.Segments.Should().HaveCount(3);
        result.Warnings.Should().NotContain(w => w.Contains("clock"));
    }

    // serves-spec: SPEC-001#I94 - breaks too small to move a cut are counted up.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Small_breaks_that_add_up_are_refused_like_one()
    {
        var steps = new[] { Back(2, 0.4, ClockStepKind.Restart), Back(4, 0.4, ClockStepKind.Restart) };

        var split = () => SplitAsync("mpegts", steps);

        await split.Should().ThrowAsync<SplitException>().WithMessage("This video's clock starts again about 0:04 in*");
    }

    // serves-spec: SPEC-001#I94 - where no keyframe lies between the file's start and the break, there is nowhere to cut.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(ClockStepKind.Restart, -100, "starts again")]
    [InlineData(ClockStepKind.Jump, 100, "jumps 1:40 ahead")]
    public async Task A_break_with_no_place_before_it_says_so(ClockStepKind kind, int length, string what)
    {
        var split = () => SplitAsync("mpegts", new[] { new ClockStep(S(0.8), S(length), kind) });

        (await split.Should().ThrowAsync<SplitException>()).Which.Message.Should().Be(
            $"This video's clock {what} about 0:01 in, so a part cannot run across that point to a cut after it. "
            + "Nothing was written. There is no place to cut it before that point.");
        _runner.Runs.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I94 - only a transport or program stream is asked where its clock breaks.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Another_container_is_not_asked_for_its_clock()
    {
        var result = await SplitAsync("matroska,webm", new[] { Back(2, 3) });

        result.Segments.Should().HaveCount(3);
        result.Warnings.Should().NotContain(w => w.Contains("clock"));
    }

    // serves-spec: SPEC-001#I93 - one damaged time is said of the part that holds it, and the cuts after it fall that much early.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task A_damaged_time_is_said_of_its_part_and_of_the_cuts_after_it()
    {
        var result = await SplitAsync("mpegts", new[] { new ClockStep(S(4), S(-3), ClockStepKind.Damaged) });

        result.Warnings.Should().Equal(
            "Part 2 holds a damaged picture time, about 0:04 in: it may show one picture, with no sound, for about 3 s there.",
            "The cuts after the damaged picture time about 0:04 in may fall about 3 s early.");
    }

    // serves-spec: SPEC-001#I93 - in the last part no cut comes after it.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task A_damaged_time_in_the_last_part_moves_no_cut()
    {
        var result = await SplitAsync("mpegts", new[] { new ClockStep(S(8), S(5), ClockStepKind.Damaged) });

        result.Warnings.Should().Equal(
            "Part 3 holds a damaged picture time, about 0:08 in: it may show one picture, with no sound, for about 5 s there.");
    }

    // serves-spec: SPEC-001#I93 - two in one part are counted, and their shifts add up.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Two_damaged_times_add_up()
    {
        var steps = new[]
        {
            new ClockStep(S(1), S(2), ClockStepKind.Damaged),
            new ClockStep(S(2), S(-4), ClockStepKind.Damaged),
        };

        var result = await SplitAsync("mpegts", steps);

        result.Warnings.Should().Equal(
            "Part 1 holds 2 damaged picture times, the first about 0:01 in: it may show one picture, with no sound, for up to 4 s at each.",
            "The cuts after the damaged picture times, the first about 0:01 in, may fall up to 6 s early.");
    }

    // serves-spec: SPEC-001#I93 - a part that starts after it is sought past it; under half a second there is nothing to see.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(1.0, -3.0, 2, 3)]
    [InlineData(4.0, -0.4, 1, 2)]
    public async Task A_damaged_time_that_costs_nothing_is_not_said(double from, double by, int first, int second)
    {
        var result = await SplitAsync(
            "mpegts", new[] { new ClockStep(S(from), S(by), ClockStepKind.Damaged) }, selected: new[] { first, second });

        result.Warnings.Should().NotContain(w => w.Contains("damaged"));
    }

    // serves-spec: SPEC-001#I94 - a time the first stretch and a later one both hold: the part is not sought. The muxer, which
    // reads the file from its start, cuts no further than that part and lists where each starts.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task A_part_at_a_shared_time_of_the_first_stretch_is_read_from_the_start()
    {
        var result = await SplitAsync("mpegts", new[] { Back(8, 6, ClockStepKind.Restart) }, selected: new[] { 2 });

        var run = _runner.Runs.Should().ContainSingle().Which.Tokens;
        run.Should().NotContain("-ss");
        run.Should().ContainInOrder("-f", "segment", "-segment_times", "3,6");
        run.Should().ContainInOrder("-segment_list_type", "csv");
        result.Segments.Should().ContainSingle();
    }

    // serves-spec: SPEC-001#I94 - parts of both kinds in one split: a pass of the muxer, and a seek for the other part.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task A_shared_part_and_a_sought_one_are_written_each_their_way()
    {
        var result = await SplitAsync("mpegts", new[] { Back(8, 6, ClockStepKind.Restart) }, selected: new[] { 1, 2 });

        result.Segments.Select(s => Path.GetFileName(s.Path)).Should().Equal("src_part01.ts", "src_part02.ts");
        _runner.Runs.Should().HaveCount(2);
        _runner.Runs[0].Tokens.Should().ContainInOrder("-f", "segment", "-segment_times", "3,6");
        _runner.Runs[1].Tokens.Should().NotContain("segment");
    }

    // serves-spec: SPEC-001#I94 - read from the start, what jumps or is damaged before the part moves it: refused.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(ClockStepKind.Jump, 600.0)]
    [InlineData(ClockStepKind.Damaged, -3.0)]
    [InlineData(ClockStepKind.DamagedSound, 5.0)]
    public async Task A_shared_time_after_a_jump_or_a_damaged_time_is_refused(ClockStepKind kind, double length)
    {
        var steps = new[] { new ClockStep(S(1), S(length), kind), Back(8, 6, ClockStepKind.Restart) };

        var split = () => SplitAsync("mpegts", steps, selected: new[] { 2 });

        (await split.Should().ThrowAsync<SplitException>()).Which.Message.Should().EndWith(
            "To cut there: split at a point before 0:01 first, then cut the last part.");
        _runner.Runs.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I93 - a damaged sound time is said as one; with a picture's, as damaged times.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task A_damaged_sound_time_is_said()
    {
        var alone = await SplitAsync("mpegts", new[] { new ClockStep(S(4), S(5), ClockStepKind.DamagedSound) });
        alone.Warnings.Where(w => w.Contains("damaged")).Should().Equal(
            "Part 2 holds a damaged sound time, about 0:04 in: it may show one picture, with no sound, for about 5 s there.",
            "The cuts after the damaged sound time about 0:04 in may fall about 5 s early.");

        var both = await SplitAsync(
            "mpegts",
            new[] { new ClockStep(S(4), S(5), ClockStepKind.DamagedSound), new ClockStep(S(5), S(-3), ClockStepKind.Damaged) });
        both.Warnings.Should().Contain(w => w.StartsWith("Part 2 holds 2 damaged times, the first about 0:04 in:"));
    }

    // serves-spec: SPEC-001#I93 - a damaged time the file holds in a later stretch is not the first stretch's, whatever its time.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task A_later_stretchs_damaged_time_is_not_the_first_stretchs()
    {
        var steps = new[] { Back(8, 6, ClockStepKind.Restart), new ClockStep(S(4), S(-3), ClockStepKind.Damaged, Stretch: 1) };

        var first = await SplitAsync("mpegts", steps, selected: new[] { 1 });
        first.Warnings.Should().NotContain(w => w.Contains("damaged"));

        _runner.Runs.Clear();
        var shared = await SplitAsync("mpegts", steps, selected: new[] { 2 });
        shared.Segments.Should().ContainSingle("a damaged time of a later stretch moves nothing before it");
    }

    // serves-spec: SPEC-001#I93 - each damaged time moves all after it, so small ones are counted up.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Small_damaged_times_that_add_up_are_said()
    {
        var steps = new[]
        {
            new ClockStep(S(1), S(-0.4), ClockStepKind.Damaged),
            new ClockStep(S(2), S(-0.4), ClockStepKind.Damaged),
            new ClockStep(S(2.5), S(-0.4), ClockStepKind.Damaged),
        };

        var result = await SplitAsync("mpegts", steps);

        result.Warnings.Should().Contain(
            "The cuts after the damaged picture times, the first about 0:01 in, may fall up to 1 s early.");
    }

    // serves-spec: SPEC-001#I94 - a clock that starts again below where the file begins: a seek cannot reach such a time.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task A_cut_below_the_files_start_is_refused()
    {
        var steps = new[] { Back(8, 20, ClockStepKind.Restart) };

        var split = () => SplitAsync("mpegts", steps, selected: new[] { 2 }, startsAt: 5);

        (await split.Should().ThrowAsync<SplitException>()).Which.Message.Should().StartWith(
            "This video's clock starts again at an earlier time than the video begins at, so the part that starts there");
        _runner.Runs.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I94 - a time only its own stretch holds keeps the seek.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task A_part_at_a_time_one_stretch_holds_is_sought()
    {
        await SplitAsync("mpegts", new[] { Back(2, 1, ClockStepKind.Restart) }, selected: new[] { 3 });

        var run = _runner.Runs.Should().ContainSingle().Which.Tokens;
        run.Should().ContainInOrder("-ss", "6", "-i");
        run.Should().NotContain("-copypriorss");
    }

    // serves-spec: SPEC-001#I94 - a later stretch's time that a still later one holds: its times are moved, so it cannot be
    // read from the start, and a seek can land in either.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task A_part_at_a_shared_time_of_a_later_stretch_is_refused()
    {
        var steps = new[] { Back(2, 1, ClockStepKind.Restart), Back(8, 6, ClockStepKind.Restart) };

        var split = () => SplitAsync("mpegts", steps, selected: new[] { 3 });

        (await split.Should().ThrowAsync<SplitException>()).Which.Message.Should().Be(
            "This video's clock starts again more than once, and the time of a cut is in two of its stretches, so the part "
            + "that starts there cannot be written on its own. Nothing was written. To cut there: split at a point before "
            + "0:02 first, then cut the last part.");
        _runner.Runs.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I93 - where a program stream's clock moves, a presentation time worked out across it is mended.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("mpeg", ClockStepKind.Jump, true)]
    [InlineData("mpeg", ClockStepKind.Restart, true)]
    [InlineData("mpeg", ClockStepKind.KeptJump, false)]
    [InlineData("mpegts", ClockStepKind.Jump, false)]
    public async Task A_program_streams_stray_presentation_time_is_mended(string container, ClockStepKind kind, bool mended)
    {
        var length = kind == ClockStepKind.Restart ? -600 : 600;

        await SplitAsync(container, new[] { new ClockStep(S(8), S(length), kind) }, selected: new[] { 3 });

        var run = _runner.Runs.Should().ContainSingle().Which.Tokens;
        // A picture with no time of either kind is left so: H.264 in a program stream has many.
        const string Mend = "setts=pts=if(eq(PTS\\,NOPTS)+eq(DTS\\,NOPTS)\\,PTS\\,if(gt(abs(PTS-DTS)*TB\\,10)\\,DTS\\,PTS))";
        if (mended)
        {
            run.Should().ContainInOrder("-bsf:v:0", Mend);
        }
        else
        {
            run.Should().NotContain(Mend);
        }
    }

    private async Task<SplitResult> SplitAsync(
        string container, ClockStep[] steps, bool literal = false, int[]? selected = null, double startsAt = 0)
    {
        Directory.CreateDirectory(_dir);
        var input = Path.Combine(_dir, container == "mpegts" ? "src.ts" : "src.bin");
        File.WriteAllText(input, "placeholder");
        var picture = new StreamInfo(0, "mpeg2video", "video", 320, 240, "yuv420p", null, null, "1/90000", 25);
        var track = new StreamInfo(1, "ac3", "audio", null, null, null, 48000, 2, "1/90000");
        var info = new MediaInfo(S(10), container, new[] { picture }, new[] { track }) { StartTime = S(startsAt) };
        var keyframes = Enumerable.Range(0, 10).Select(i => S(i)).ToList();
        var request = new SplitRequest(
            input, new[] { S(3), S(6) }, Path.Combine(_dir, "out"), Overwrite: true,
            NamingPattern: literal ? "kept" : SplitRequest.DefaultNamingPattern,
            SelectedSegmentIndices: literal ? new[] { 3 } : selected,
            NamingPatternIsLiteral: literal);
        return await new SplitEngine(_runner, new ClockProbe(info, keyframes, steps), new ErrorLogWriter(Path.Combine(_dir, "logs")))
            .SplitAsync(request);
    }

    private sealed class ClockProbe : IMediaProbe, IClipClockProbe
    {
        private readonly FixedInfoProbe _inner;
        private readonly IReadOnlyList<ClockStep> _steps;

        public ClockProbe(MediaInfo info, IReadOnlyList<TimeSpan> keyframes, IReadOnlyList<ClockStep> steps)
        {
            _inner = new FixedInfoProbe(info, keyframes);
            _steps = steps;
        }

        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) => _inner.ProbeAsync(path, ct);

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) =>
            _inner.GetKeyframesAsync(path, ct);

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) =>
            _inner.SnapToNearestKeyframe(keyframes, requested);

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => _inner.AverageGop(keyframes);

        public Task<ClipClock?> GetClipClockAsync(string path, CancellationToken ct = default) => Task.FromResult<ClipClock?>(null);

        public Task<ClockJump?> GetClockJumpAsync(string path, CancellationToken ct = default) => Task.FromResult<ClockJump?>(null);

        public Task<IReadOnlyList<ClockStep>> GetClockStepsAsync(string path, TimeSpan limit, CancellationToken ct = default) =>
            Task.FromResult(_steps);
    }
}
