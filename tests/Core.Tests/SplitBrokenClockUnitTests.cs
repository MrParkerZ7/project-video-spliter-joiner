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

    private async Task<SplitResult> SplitAsync(string container, ClockStep[] steps, bool literal = false, int[]? selected = null)
    {
        Directory.CreateDirectory(_dir);
        var input = Path.Combine(_dir, container == "mpegts" ? "src.ts" : "src.bin");
        File.WriteAllText(input, "placeholder");
        var picture = new StreamInfo(0, "mpeg2video", "video", 320, 240, "yuv420p", null, null, "1/90000", 25);
        var track = new StreamInfo(1, "ac3", "audio", null, null, null, 48000, 2, "1/90000");
        var info = new MediaInfo(S(10), container, new[] { picture }, new[] { track });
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
