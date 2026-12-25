using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-237, binary-free: the aim of the input seek to a keyframe of an MP4 or QuickTime source is asked of the demuxer
/// (<see cref="ISeekLandingProbe"/>) and is the keyframe's own time unless a seek aimed there lands on the keyframe before it
/// (SPEC-001 I75). A first version aimed at the middle of the GOP by a rule on times; a review found a file with idle stretches
/// where that landed one GOP late and the keyframe's own aim was right, so no rule on times is used. The real-ffmpeg proof is
/// <see cref="LosslessBoundaryIntegrationTests"/> (the <c>vfr*</c> shapes).
/// </summary>
public sealed class SeekAimTests : IDisposable
{
    private readonly string _dir;

    public SeekAimTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t237-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private const string MovName = "mov,mp4,m4a,3gp,3g2,mj2";

    /// <summary>A landing probe from a function of the aim; null from the function is "cannot say". Records every aim asked.</summary>
    private sealed class FakeLanding : ISeekLandingProbe
    {
        public Task<KeyframeEdge?> GetKeyframeEdgeAsync(string path, TimeSpan keyframe, CancellationToken ct = default) =>
            Task.FromResult<KeyframeEdge?>(null);

        public Task<bool?> SoundReachesBackAsync(string path, TimeSpan aim, TimeSpan time, CancellationToken ct = default) =>
            Task.FromResult<bool?>(null);

        private readonly Func<TimeSpan, TimeSpan?> _landing;

        public FakeLanding(Func<TimeSpan, TimeSpan?> landing) => _landing = landing;

        public List<TimeSpan> Asked { get; } = new();

        public Task<TimeSpan?> GetSeekLandingAsync(string path, TimeSpan aim, CancellationToken ct = default)
        {
            Asked.Add(aim);
            return Task.FromResult(_landing(aim));
        }

        // T-280: this fake cannot say the end trim's bound, so an end trim over it keeps the concat.
        public Task<EndTrimBound?> GetEndTrimBoundAsync(
            string path, TimeSpan keyframe, TimeSpan lastKeyframe, TimeSpan end, CancellationToken ct = default) =>
            Task.FromResult<EndTrimBound?>(null);
    }

    /// <summary>The landing of a file whose seek lands on the previous keyframe for every aim before <paramref name="landsFrom"/> past the keyframe.</summary>
    private static Func<TimeSpan, TimeSpan?> EarlyUntil(TimeSpan keyframe, TimeSpan previous, double landsFrom) =>
        aim => aim >= keyframe + S(landsFrom) ? keyframe : previous;

    // ---- IsMovContainer ---------------------------------------------------------------------------------------------------

    // serves-spec: SPEC-001#I75 - ffprobe names MP4, QuickTime, M4A, 3GP and 3G2 files "mov,mp4,m4a,3gp,3g2,mj2"; nothing else is.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", true)]
    [InlineData("MOV,MP4,M4A,3GP,3G2,MJ2", true)]
    [InlineData("mp4", true)]
    [InlineData("matroska,webm", false)]
    [InlineData("mpegts", false)]
    [InlineData("avi", false)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData(null, false)]
    public void IsMovContainer_RecognisesFfprobesMp4FormatName(string? container, bool expected) =>
        SplitArgsBuilder.IsMovContainer(container).Should().Be(expected);

    // ---- SeekAim.ChooseAsync ------------------------------------------------------------------------------------------------

    // serves-spec: SPEC-001#I75 - without a probe the aim is the keyframe's own time, as before T-237.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_WithoutAProbe_IsTheKeyframe_Unverified()
    {
        var choice = await SeekAim.ChooseAsync(null, "x.mp4", S(5), S(7.5), default);

        choice.Aim.Should().Be(S(5));
        choice.Outcome.Should().Be(SeekAim.Outcome.Unverified);
    }

    // serves-spec: SPEC-001#I75 - a seek aimed at the keyframe that lands on it keeps the keyframe's own aim, and asks once: every
    // file the aim at the keyframe was right for (constant-frame-rate files, and a file with idle stretches) is untouched.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_WhenTheKeyframesOwnAimLandsOnIt_KeepsItAndAsksOnce()
    {
        var probe = new FakeLanding(_ => S(5));

        var choice = await SeekAim.ChooseAsync(probe, "x.mp4", S(5), S(7.5), default);

        choice.Aim.Should().Be(S(5));
        choice.Outcome.Should().Be(SeekAim.Outcome.OnKeyframe);
        probe.Asked.Should().Equal(S(5));
    }

    // serves-spec: SPEC-001#I75 - a landing within 2 ms of the keyframe is on it (the list's times are rounded), 3 ms is not.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_TheLandingToleranceIsTwoMilliseconds()
    {
        (await SeekAim.ChooseAsync(new FakeLanding(_ => S(5.002)), "x.mp4", S(5), S(7.5), default)).Outcome.Should().Be(SeekAim.Outcome.OnKeyframe);
        (await SeekAim.ChooseAsync(new FakeLanding(_ => S(4.998)), "x.mp4", S(5), S(7.5), default)).Outcome.Should().Be(SeekAim.Outcome.OnKeyframe);
        (await SeekAim.ChooseAsync(new FakeLanding(_ => S(5.003)), "x.mp4", S(5), S(7.5), default)).Outcome.Should().NotBe(SeekAim.Outcome.OnKeyframe);
    }

    // serves-spec: SPEC-001#I75 - T-237 repro: the keyframe's own aim lands on the keyframe before it (the phone-style file: it needs 0.035
    // to 0.1 s more), so the aim moves later in small steps and the first that lands is the answer.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_WhenTheSeekLandsEarly_TheFirstLaterAimThatLandsIsUsed()
    {
        var probe = new FakeLanding(EarlyUntil(S(5), S(2.5), 0.1));

        var choice = await SeekAim.ChooseAsync(probe, "x.mp4", S(5), S(7.5), default);

        choice.Aim.Should().Be(S(5.15), "0.04 and 0.08 past the keyframe still land early; 0.15 lands");
        choice.Outcome.Should().Be(SeekAim.Outcome.Anchored);
        probe.Asked.Should().Equal(S(5), S(5.04), S(5.08), S(5.15));
    }

    // serves-spec: SPEC-001#I75 - the first step already lands for the usual phone-style gap.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_AGapOfAFewHundredthsOfASecond_IsFoundAtTheFirstStep()
    {
        var probe = new FakeLanding(EarlyUntil(S(5), S(2.5), 0.035));

        var choice = await SeekAim.ChooseAsync(probe, "x.mp4", S(5), S(7.5), default);

        choice.Aim.Should().Be(S(5.04));
        probe.Asked.Should().Equal(S(5), S(5.04));
    }

    // serves-spec: SPEC-001#I75 - no aim in reach lands: Unresolved, the aim is the keyframe's own. The ladder is walked to its end and
    // the last aim in reach (the bound minus the margin) is tried too: when that still lands early, no aim does (the landing never moves back).
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_WhenNoAimLands_IsUnresolved_AndTheAimIsTheKeyframe()
    {
        var probe = new FakeLanding(_ => S(2.5));

        var choice = await SeekAim.ChooseAsync(probe, "x.mp4", S(5), S(9), default);

        choice.Aim.Should().Be(S(5));
        choice.Outcome.Should().Be(SeekAim.Outcome.Unresolved);
        probe.Asked.Should().Equal(S(5), S(5.04), S(5.08), S(5.15), S(5.3), S(5.6), S(6.2), S(9) - SeekAim.Margin);
    }

    // serves-spec: SPEC-001#I75 - an aim never goes past what bounds it (the next keyframe, the file's end, the cut's end), within 5 ms.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_NeverAimsPastTheUpperBoundMinusTheMargin()
    {
        var probe = new FakeLanding(_ => S(2.5));

        var choice = await SeekAim.ChooseAsync(probe, "x.mp4", S(5), S(5.1), default);

        choice.Outcome.Should().Be(SeekAim.Outcome.Unresolved);
        probe.Asked.Should().Equal(new[] { S(5), S(5.04), S(5.08), S(5.1) - SeekAim.Margin }, "5.15 is past the bound; its last aim in reach is tried");
        probe.Asked.Skip(1).Should().OnlyContain(a => a <= S(5.1) - SeekAim.Margin);
    }

    // serves-spec: SPEC-001#I75 - an upper bound with no room (the margin and then some) is not probed at all.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_WhenTheBoundLeavesNoRoom_AsksOnlyAboutTheKeyframe()
    {
        var probe = new FakeLanding(_ => S(2.5));

        var choice = await SeekAim.ChooseAsync(probe, "x.mp4", S(5), S(5.008), default);

        choice.Outcome.Should().Be(SeekAim.Outcome.Unresolved);
        probe.Asked.Should().Equal(S(5));
    }

    /// <summary>The landing of a file in which an aim lands on <paramref name="keyframe"/> from <paramref name="from"/> to before <paramref name="until"/> seconds past it, on <paramref name="previous"/> before and on <paramref name="next"/> after.</summary>
    private static Func<TimeSpan, TimeSpan?> Window(TimeSpan keyframe, TimeSpan previous, TimeSpan next, double from, double until) =>
        aim => aim < keyframe + S(from) ? previous : aim < keyframe + S(until) ? keyframe : next;

    // serves-spec: SPEC-001#I75 - T-237 review 3: the stretch of aims that land can sit between two ladder steps (0.15 and 0.3 here); the
    // ladder alone called that unresolved. The first late answer and the last early one bound a bisection.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_AStretchBetweenTwoLadderSteps_IsFoundByBisection()
    {
        var probe = new FakeLanding(Window(S(5), S(2.5), S(7.5), 0.2, 0.28));

        var choice = await SeekAim.ChooseAsync(probe, "x.mp4", S(5), S(7.5), default);

        choice.Outcome.Should().Be(SeekAim.Outcome.Anchored);
        choice.Aim.TotalSeconds.Should().BeApproximately(5.225, 1e-6, "halfway between 5.15, which lands early, and 5.3, which lands late");
        probe.Asked.Should().HaveCount(6);
        probe.Asked.Take(5).Should().Equal(S(5), S(5.04), S(5.08), S(5.15), S(5.3));
    }

    // serves-spec: SPEC-001#I75 - a cut that ends soon after its keyframe leaves no ladder step in reach; the last aim in reach is tried.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_WhenTheLadderRunsOutOfRoom_TheLastAimInReachIsTried()
    {
        var probe = new FakeLanding(Window(S(5), S(2.5), S(7.5), 0.19, 0.5));

        var choice = await SeekAim.ChooseAsync(probe, "x.mp4", S(5), S(5.2), default);

        choice.Outcome.Should().Be(SeekAim.Outcome.Anchored);
        choice.Aim.Should().Be(S(5.2) - SeekAim.Margin);
        probe.Asked.Should().Equal(S(5), S(5.04), S(5.08), S(5.15), S(5.2) - SeekAim.Margin);
    }

    // serves-spec: SPEC-001#I75 - and when that last aim lands late, the stretch is between it and the last early aim.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_WhenTheLastAimInReachLandsLate_TheStretchIsBisected()
    {
        var probe = new FakeLanding(Window(S(5), S(2.5), S(7.5), 0.16, 0.18));

        var choice = await SeekAim.ChooseAsync(probe, "x.mp4", S(5), S(5.2), default);

        choice.Outcome.Should().Be(SeekAim.Outcome.Anchored);
        choice.Aim.TotalSeconds.Should().BeApproximately(5.1725, 1e-6);
        probe.Asked.Should().HaveCount(6);
    }

    // serves-spec: SPEC-001#I75 - no stretch at all (early, then late): the search ends within MaxBisections questions, Unresolved.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_WhenThereIsNoStretch_TheBisectionEndsAndItIsUnresolved()
    {
        var probe = new FakeLanding(Window(S(5), S(2.5), S(7.5), 0.2, 0.2));

        var choice = await SeekAim.ChooseAsync(probe, "x.mp4", S(5), S(9), default);

        choice.Outcome.Should().Be(SeekAim.Outcome.Unresolved);
        choice.Aim.Should().Be(S(5));
        probe.Asked.Count.Should().BeLessThanOrEqualTo(1 + SeekAim.LadderSeconds.Count + 1 + SeekAim.MaxBisections);
        probe.Asked.Skip(1).Should().OnlyContain(a => a > S(5) && a <= S(9) - SeekAim.Margin);
    }

    // serves-spec: SPEC-001#I75 - an aim at the keyframe that already lands on a LATER keyframe cannot be fixed by a later aim.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_WhenTheKeyframesOwnAimLandsOnALaterKeyframe_IsUnresolvedAtOnce()
    {
        var probe = new FakeLanding(_ => S(7.5));

        var choice = await SeekAim.ChooseAsync(probe, "x.mp4", S(5), S(9), default);

        choice.Outcome.Should().Be(SeekAim.Outcome.Unresolved);
        probe.Asked.Should().Equal(S(5));
    }

    // serves-spec: SPEC-001#I75 - an answer that is missing in the middle of the search is no answer at all.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_WhenTheProbeCannotSayDuringTheBisection_IsUnverified()
    {
        var probe = new FakeLanding(aim => aim >= S(5.29) ? S(7.5) : aim > S(5.16) ? null : S(2.5));

        var choice = await SeekAim.ChooseAsync(probe, "x.mp4", S(5), S(9), default);

        choice.Outcome.Should().Be(SeekAim.Outcome.Unverified);
        choice.Aim.Should().Be(S(5));
    }

    // serves-spec: SPEC-001#I75 - a probe that cannot say (null), at the keyframe or on the way, is no answer: today's aim, unverified.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_WhenTheProbeCannotSay_IsTheKeyframe_Unverified()
    {
        var first = new FakeLanding(_ => null);
        var choice = await SeekAim.ChooseAsync(first, "x.mp4", S(5), S(7.5), default);
        choice.Aim.Should().Be(S(5));
        choice.Outcome.Should().Be(SeekAim.Outcome.Unverified);
        first.Asked.Should().HaveCount(1);

        var later = new FakeLanding(aim => aim == S(5) ? S(2.5) : null);
        choice = await SeekAim.ChooseAsync(later, "x.mp4", S(5), S(7.5), default);
        choice.Aim.Should().Be(S(5));
        choice.Outcome.Should().Be(SeekAim.Outcome.Unverified, "a half-answered ladder is not an answer");
    }

    // serves-spec: SPEC-001#I75 - a probe that throws is the same as one that cannot say; a cancellation is not swallowed.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Choose_AProbeThatThrows_IsUnverified_ButACancellationPropagates()
    {
        var choice = await SeekAim.ChooseAsync(new ThrowingLanding(new InvalidOperationException("boom")), "x.mp4", S(5), S(7.5), default);
        choice.Outcome.Should().Be(SeekAim.Outcome.Unverified);

        var act = () => SeekAim.ChooseAsync(new ThrowingLanding(new OperationCanceledException()), "x.mp4", S(5), S(7.5), default);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class ThrowingLanding : ISeekLandingProbe
    {
        public Task<KeyframeEdge?> GetKeyframeEdgeAsync(string path, TimeSpan keyframe, CancellationToken ct = default) =>
            Task.FromResult<KeyframeEdge?>(null);

        public Task<bool?> SoundReachesBackAsync(string path, TimeSpan aim, TimeSpan time, CancellationToken ct = default) =>
            Task.FromResult<bool?>(null);

        private readonly Exception _ex;

        public ThrowingLanding(Exception ex) => _ex = ex;

        public Task<TimeSpan?> GetSeekLandingAsync(string path, TimeSpan aim, CancellationToken ct = default) => throw _ex;

        public Task<EndTrimBound?> GetEndTrimBoundAsync(
            string path, TimeSpan keyframe, TimeSpan lastKeyframe, TimeSpan end, CancellationToken ct = default) => throw _ex;
    }

    // ---- The per-segment path (SplitEngine) ----------------------------------------------------------------------------------

    // T-371: a second real video stream keeps these parts on the -to command, whose aim these tests pin; a source with one takes the
    // seek route (LosslessPartRouteTests).
    private static MediaInfo Info(string container) =>
        new(
            S(10),
            container,
            new[]
            {
                new StreamInfo(0, "h264", "video", 320, 240, "yuv420p", null, null, "1/1000", 30, null, TimeSpan.Zero),
                new StreamInfo(2, "h264", "video", 160, 120, "yuv420p", null, null, "1/1000", 30, null, TimeSpan.Zero),
            },
            new[] { new StreamInfo(1, "aac", "audio", null, null, null, 44100, 2, "1/1000", null, null, TimeSpan.Zero) },
            TimeSpan.Zero);

    private static readonly IReadOnlyList<TimeSpan> Keyframes = Enumerable.Range(0, 10).Select(i => S(i)).ToList();

    private async Task<(RecordingTimingRunner Runner, SplitResult Result)> SubsetAsync(
        IMediaProbe probe, string extension, int[] parts, params double[] cuts)
    {
        var input = Path.Combine(_dir, "src" + extension);
        File.WriteAllText(input, "placeholder");
        var outDir = Path.Combine(_dir, "out-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outDir);
        var runner = new RecordingTimingRunner();

        var result = await new SplitEngine(runner, probe).SplitAsync(
            new SplitRequest(input, cuts.Select(S).ToList(), outDir, SelectedSegmentIndices: parts));
        return (runner, result);
    }

    private static string ValueAfter(IReadOnlyList<string> tokens, string flag)
    {
        var i = tokens.ToList().IndexOf(flag);
        i.Should().BeGreaterThanOrEqualTo(0, $"the command must carry {flag}");
        return tokens[i + 1];
    }

    // serves-spec: SPEC-001#I75 - an MP4 whose seek lands on the keyframe is cut with today's tokens, -ss the keyframe, whatever the GOP.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_OnMp4_WhereTheKeyframesOwnAimLands_KeepsTheSeekAtTheKeyframe()
    {
        var probe = new LandingInfoProbe(Info(MovName), Keyframes, aim => S(Math.Floor(aim.TotalSeconds)));

        var (runner, result) = await SubsetAsync(probe, ".mp4", new[] { 2, 3 }, 3, 6);

        ValueAfter(runner.Runs[0].Tokens, "-ss").Should().Be("3");
        ValueAfter(runner.Runs[0].Tokens, "-to").Should().Be("3");
        ValueAfter(runner.Runs[1].Tokens, "-ss").Should().Be("6");
        runner.Runs[1].Tokens.Should().NotContain("-to");
        probe.Asked.Should().Equal(new[] { S(3), S(6) }, "one question per part that does not start at the first keyframe");
        result.Warnings.Should().ContainSingle().Which.Should().Contain("more than one video", "its second video keeps it off the route (I86)");
    }

    // serves-spec: SPEC-001#I75 - T-237: where the seek lands early, -ss is the aim that lands, -to is measured from it so the part still
    // ends at its end, and the run's progress length is still counted from the keyframe.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_OnMp4_WhereTheSeekLandsEarly_AimsAtTheFirstLaterAimThatLands()
    {
        var probe = new LandingInfoProbe(Info(MovName), Keyframes, aim =>
        {
            var k = Math.Floor(aim.TotalSeconds);
            return aim.TotalSeconds - k >= 0.1 ? S(k) : S(k - 1);
        });

        var (runner, result) = await SubsetAsync(probe, ".mov", new[] { 2, 3 }, 3, 6);

        ValueAfter(runner.Runs[0].Tokens, "-ss").Should().Be("3.15");
        ValueAfter(runner.Runs[0].Tokens, "-to").Should().Be("2.85", "the part ends at the keyframe 6: 2.85 s from the aim");
        runner.Runs[0].TotalDuration!.Value.TotalSeconds.Should().BeApproximately(3, 1e-6);
        ValueAfter(runner.Runs[1].Tokens, "-ss").Should().Be("6.15");
        runner.Runs[1].Tokens.Should().NotContain("-to");
        runner.Runs.Should().AllSatisfy(r => SplitArgsBuilder.SatisfiesCopyInvariant(r.Tokens).Should().BeTrue());
        result.Warnings.Should().ContainSingle().Which.Should().Contain("more than one video", "its second video keeps it off the route (I86)");
    }

    // serves-spec: SPEC-001#I75 - when no aim lands, the part is written from the keyframe's own aim and the result says so.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_OnMp4_WhereNoAimLands_KeepsTheKeyframeAndWarns()
    {
        var probe = new LandingInfoProbe(Info(MovName), Keyframes, aim => S(Math.Floor(aim.TotalSeconds) - 1));

        var (runner, result) = await SubsetAsync(probe, ".mp4", new[] { 2 }, 3, 6);

        ValueAfter(runner.Runs.Single().Tokens, "-ss").Should().Be("3");
        result.Warnings.Should().HaveCount(2, "the second video is said too (I86)");
        result.Warnings.Should().ContainSingle(w => w.Contains("Part 2") && w.Contains("3 s"));
    }

    // serves-spec: SPEC-001#I75 (boundary) - the part planned from 0 is read from the file's start (no seek, I16) and asks nothing.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_OnMp4_TheFirstPart_AsksNothing()
    {
        var probe = new LandingInfoProbe(Info(MovName), Keyframes, _ => null);

        var (runner, _) = await SubsetAsync(probe, ".mp4", new[] { 1 }, 3, 6);

        runner.Runs.Single().Tokens.Should().NotContain("-ss");
        probe.Asked.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I75 - T-237 review 3: a file whose first keyframe is before zero (a re-cut made without shifting its timestamps)
    // starts its first part at 0, which is no keyframe and which no seek could land on: nothing is asked and no warning is made up. A part
    // that does start on a keyframe is asked as before.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_OnMp4_WhereTheFirstKeyframeIsBeforeZero_TheFirstPartIsNotAskedAbout()
    {
        var keyframes = new[] { S(-0.8), S(2.2), S(5.2), S(8.2) };
        var alwaysEarly = new LandingInfoProbe(Info(MovName), keyframes, _ => S(-0.8));

        var (_, result) = await SubsetAsync(alwaysEarly, ".mp4", new[] { 1 }, 3, 6);

        alwaysEarly.Asked.Should().BeEmpty("0 s is not a keyframe of this file");
        result.Warnings.Should().NotContain(w => w.StartsWith("Part "), "the coarse-GOP notes are the plan's, not a seek finding");

        var second = new LandingInfoProbe(Info(MovName), keyframes, _ => S(-0.8));
        await SubsetAsync(second, ".mp4", new[] { 2 }, 3, 6);
        second.Asked.Should().StartWith(new[] { S(2.2) }, "the second part starts on the keyframe at 2.2");
    }

    // serves-spec: SPEC-001#I75 - a probe that cannot say leaves the seek at the keyframe; so does a probe that cannot be asked at all.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_OnMp4_WithoutAnAnswer_KeepsTheSeekAtTheKeyframe()
    {
        var silent = new LandingInfoProbe(Info(MovName), Keyframes, _ => null);
        var (runner, result) = await SubsetAsync(silent, ".mp4", new[] { 2 }, 3, 6);
        ValueAfter(runner.Runs.Single().Tokens, "-ss").Should().Be("3");
        result.Warnings.Should().ContainSingle("an answer that cannot be had is not a finding").Which.Should().Contain("more than one video");

        var plain = new FixedInfoProbe(Info(MovName), Keyframes);
        var (runner2, _) = await SubsetAsync(plain, ".mp4", new[] { 2 }, 3, 6);
        ValueAfter(runner2.Runs.Single().Tokens, "-ss").Should().Be("3");
    }

    // serves-spec: SPEC-001#I75 / I74 - Matroska goes by its video delay (T-245) and is never asked; MPEG-TS keeps the keyframe and is not asked.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("matroska,webm", ".mkv", 2, "3.130435")]
    [InlineData("matroska,webm", ".mkv", 0, "3.000001")]
    [InlineData("mpegts", ".ts", 2, "3")]
    public async Task Subset_OnOtherContainers_IsNeverAskedWhereASeekLands(string container, string extension, int delay, string expectedSs)
    {
        var info = Info(container);
        info = info with { VideoStreams = info.VideoStreams.Select(v => v with { VideoDelay = delay }).ToList() };
        var probe = new LandingInfoProbe(info, Keyframes, _ => S(0));

        var (runner, _) = await SubsetAsync(probe, extension, new[] { 2 }, 3, 6);

        ValueAfter(runner.Runs.Single().Tokens, "-ss").Should().Be(expectedSs);
        probe.Asked.Should().BeEmpty();
    }

    private static MediaInfo AviInfo(int delay)
    {
        var info = Info("avi");
        return info with { VideoStreams = info.VideoStreams.Select(v => v with { VideoDelay = delay }).ToList() };
    }

    // serves-spec: SPEC-001#I83 - an AVI's aim goes by its delay (T-330); it is asked only whether it can be sought (T-375): the last two
    // keyframes, once, whatever the number of parts.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(2, "3.130435")]
    [InlineData(0, "3")]
    public async Task Subset_OnAnAviThatCanBeSought_IsCutPartByPart(int delay, string expectedSs)
    {
        var probe = new LandingInfoProbe(AviInfo(delay), Keyframes, aim => aim);

        var (runner, _) = await SubsetAsync(probe, ".avi", new[] { 2, 3 }, 3, 6);

        runner.Runs.Should().HaveCount(2);
        ValueAfter(runner.Runs[0].Tokens, "-ss").Should().Be(expectedSs);
        probe.Asked.Should().Equal(S(8), S(9));
    }

    // serves-spec: SPEC-001#I83 - T-375: a seek that lands elsewhere, or nowhere that can be told, on either keyframe asked: the muxer
    // reads the file from its start, every part is cut and only the selected ones are moved out.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(8.0, 8.0)]
    [InlineData(null, null)]
    [InlineData(8.0, null)]
    public async Task Subset_OnAnAviThatCannotBeSought_IsCutByTheMuxer_AndKeepsOnlyTheSelectedParts(double? forEight, double? forNine)
    {
        var probe = new LandingInfoProbe(
            AviInfo(0), Keyframes, aim => (aim == S(8) ? forEight : forNine) is { } landed ? S(landed) : null);

        var (runner, result) = await SubsetAsync(probe, ".avi", new[] { 2 }, 3, 6);

        var tokens = runner.Runs.Should().ContainSingle().Which.Tokens;
        tokens.Should().Contain("segment").And.NotContain("-ss");
        ValueAfter(tokens, "-segment_times").Split(',').Should().HaveCount(2);
        var part = result.Segments.Should().ContainSingle().Which.Path;
        Path.GetFileName(part).Should().Be("src_part02.avi");
        Directory.GetFiles(Path.GetDirectoryName(part)!).Should().Equal(part);
        Directory.GetDirectories(Path.GetDirectoryName(part)!).Should().BeEmpty();
    }

    private async Task<SplitResult> SplitUnseekableAviAsync(IFfmpegRunner runner, string outDir, IProgress<PartProgress>? parts = null)
    {
        var input = Path.Combine(_dir, "src.avi");
        File.WriteAllText(input, "placeholder");
        Directory.CreateDirectory(outDir);
        return await new SplitEngine(runner, new LandingInfoProbe(AviInfo(0), Keyframes, _ => null)).SplitAsync(
            new SplitRequest(input, new[] { S(3), S(6) }, outDir, SelectedSegmentIndices: new[] { 2 }), partProgress: parts);
    }

    // serves-spec: SPEC-001#I61 / I60 - T-375: the muxer runs through the parts not selected too; no sample names one of them, and the
    // selected part is reported done once the run is past it.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_OnAnAviThatCannotBeSought_ReportsOnlyTheSelectedParts()
    {
        var samples = new List<PartProgress>();

        await SplitUnseekableAviAsync(new RecordingTimingRunner(0.1, 0.45, 0.9), Path.Combine(_dir, "progress"), new CollectingProgress<PartProgress>(samples.Add));

        samples.Should().OnlyContain(p => p.PartIndex == 2 && p.PartCount == 3);
        samples.Select(p => Math.Round(p.PartFraction, 3)).Should().Equal(0.5, 1.0, 1.0);
    }

    /// <summary>A muxer run that writes the first two of its three parts, as one that missed a cut does.</summary>
    private sealed class OnePartShortRunner : IFfmpegRunner
    {
        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            var pattern = args.ToList()[^1];
            for (var i = 0; i < 2; i++)
            {
                File.WriteAllText(pattern.Replace("%03d", i.ToString("000"), StringComparison.Ordinal), "seg");
            }

            return Task.FromResult(new FfmpegResult(0, Array.Empty<string>()));
        }
    }

    // serves-spec: SPEC-001#I83 - T-375: the muxer numbers its files in the order it cuts them, so one short means part 2's file may hold
    // another part: nothing is moved, although the selected part's file is there.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_OnAnAviThatCannotBeSought_WhereAPlannedPartIsMissing_MovesNothing()
    {
        var outDir = Path.Combine(_dir, "short");

        var act = () => SplitUnseekableAviAsync(new OnePartShortRunner(), outDir);

        (await act.Should().ThrowAsync<SplitException>()).WithMessage("*got fewer segments than planned*");
        Directory.GetFileSystemEntries(outDir).Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I83 - T-375: the part at the file's start seeks nothing, so nothing is asked and it is cut alone.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_OfAnAvisFirstPartAlone_IsNotAskedWhetherTheFileCanBeSought()
    {
        var probe = new LandingInfoProbe(AviInfo(0), Keyframes, _ => null);

        var (runner, _) = await SubsetAsync(probe, ".avi", new[] { 1 }, 3, 6);

        runner.Runs.Should().ContainSingle().Which.Tokens.Should().NotContain("segment").And.NotContain("-ss");
        probe.Asked.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I75 - the production graph can ask where a seek lands: MediaProbe is an ISeekLandingProbe and both engines are
    // built over it with the seam active; a probe without the interface leaves both without it (silently, which is why this is pinned).
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void TheProductionGraph_HasTheSeekLandingQuestionActive_AndAPlainProbeDoesNot()
    {
        var locator = new FfmpegBinaryLocator(ffmpegOverride: "ffmpeg", ffprobeOverride: "ffprobe");
        var probe = new MediaProbe(new FfprobeRunner(locator));
        var plain = new FixedInfoProbe(Info(MovName), Keyframes);

        typeof(ISeekLandingProbe).IsAssignableFrom(typeof(MediaProbe)).Should().BeTrue();
        new SmartCutEngine(new FfmpegRunner(locator), probe).SeekLandingActive.Should().BeTrue();
        new SplitEngine(new FfmpegRunner(locator), probe).SeekLandingActive.Should().BeTrue();
        typeof(ISeekLandingProbe).IsAssignableFrom(typeof(FixedInfoProbe)).Should().BeFalse("precondition");
        new SmartCutEngine(new RecordingFakeRunner(), plain).SeekLandingActive.Should().BeFalse();
        new SplitEngine(new RecordingFakeRunner(), plain).SeekLandingActive.Should().BeFalse();
    }

    // ---- The end trim (SmartCutEngine) ------------------------------------------------------------------------------------------

    private static readonly IReadOnlyList<TimeSpan> Grid2s = Enumerable.Range(0, 31).Select(i => S(i * 2)).ToList();

    private static MediaInfo LongInfo(string container) =>
        new(
            S(60),
            container,
            new[] { new StreamInfo(0, "h264", "video", 1920, 1080, "yuv420p", null, null, "1/30") },
            new[] { new StreamInfo(1, "aac", "audio", null, null, null, 48000, 2, "1/48000") },
            TimeSpan.Zero);

    private async Task<(ListCapturingRunner Runner, SmartCutResult Result)> EndTrimAsync(
        ISeekLandingProbe? landing, string container, string extension, double start, double end)
    {
        var input = Path.Combine(_dir, "clip" + extension);
        File.WriteAllText(input, "placeholder");
        var runner = new ListCapturingRunner();
        IMediaProbe probe = landing is null
            ? new FixedInfoProbe(LongInfo(container), Grid2s)
            : new LandingInfoProbe(LongInfo(container), Grid2s, a => landing.GetSeekLandingAsync("", a).Result);

        var result = await new SmartCutEngine(runner, probe).CutAsync(input, S(start), S(end), Path.Combine(_dir, "cut" + extension));
        return (runner, result);
    }

    // serves-spec: SPEC-001#I75 - an end trim whose seek lands on the keyframe keeps the list it always had: inpoint the keyframe.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task EndTrim_WhereTheKeyframesOwnAimLands_KeepsTheInpointAtTheKeyframe()
    {
        var landing = new FakeLanding(aim => S(Math.Floor(aim.TotalSeconds / 2) * 2));

        var (runner, result) = await EndTrimAsync(landing, MovName, ".mp4", 8, 13);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        result.EffectiveStart.Should().Be(S(8));
        runner.Lists.Should().ContainSingle().Which.Should().EndWith("inpoint 8\n");
        runner.Commands.Should().ContainSingle().Which.Should().ContainInOrder("-t", "5");
        landing.Asked.Should().Equal(S(8));
    }

    // serves-spec: SPEC-001#I75 - T-237 repro: where the seek lands early, the list's inpoint is the first later aim that lands, the plan and the
    // reported start stay the keyframe's.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task EndTrim_WhereTheSeekLandsEarly_WritesTheAimThatLandsAsTheInpoint()
    {
        var landing = new FakeLanding(aim =>
        {
            var k = Math.Floor(aim.TotalSeconds / 2) * 2;
            return aim.TotalSeconds - k >= 0.1 ? S(k) : S(k - 2);
        });

        var (runner, result) = await EndTrimAsync(landing, MovName, ".mp4", 8, 13);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        result.EffectiveStart.Should().Be(S(8));
        runner.Lists.Should().ContainSingle().Which.Should().EndWith("inpoint 8.15\n");
        runner.Commands.Should().ContainSingle().Which.Should().ContainInOrder("-t", "4.85");
    }

    // serves-spec: SPEC-001#I75 - T-237 review (blocker on the first version): the inpoint never passes the cut's end, which bounds the aims
    // tried. An end 0.2 s past the keyframe leaves 8.04, 8.08 and 8.15 to try; one 0.06 s past leaves only 8.04.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task EndTrim_TheEndBoundsTheAims_SoTheInpointIsNeverPastTheOutpoint()
    {
        var early = new Func<double, FakeLanding>(from => new FakeLanding(aim =>
            aim.TotalSeconds >= 8 + from ? S(8) : S(6)));

        var (runner, result) = await EndTrimAsync(early(0.1), MovName, ".mp4", 8, 8.2);
        result.FellBack.Should().BeFalse(result.FallbackReason);
        runner.Lists.Should().ContainSingle().Which.Should().EndWith("inpoint 8.15\n");
        runner.Commands.Should().ContainSingle().Which.Should().ContainInOrder("-t", "0.05");

        var probe = early(0.1);
        var (runner2, result2) = await EndTrimAsync(probe, MovName, ".mp4", 8, 8.06);
        result2.FellBack.Should().BeTrue("no aim before the end lands on the keyframe");
        result2.FallbackReason.Should().Be(SmartCutEngine.SeekNotExactReason);
        result2.EndSnapped.Should().BeTrue("the lossless cut the caller runs ends at a keyframe, not at the end asked for");
        runner2.Commands.Should().BeEmpty("nothing is written for a cut that would begin early");
        probe.Asked.Should().OnlyContain(a => a < S(8.06));
    }

    // serves-spec: SPEC-001#I75 - a seek that lands on no aim in reach is a fall back before anything is written, with its own reason
    // (no parentheses, no internal terms), and no temp folder is left behind.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task EndTrim_WhenNoAimLands_FallsBackBeforeAnythingIsWritten()
    {
        var landing = new FakeLanding(_ => S(6));

        var (runner, result) = await EndTrimAsync(landing, MovName, ".mp4", 8, 13);

        result.FellBack.Should().BeTrue();
        result.FallbackReason.Should().Be("frame-exact cutting is not supported yet for this video's timestamps");
        result.OutputPath.Should().BeNull();
        runner.Commands.Should().BeEmpty();
        Directory.GetDirectories(_dir, ".vsj-smartcut-*").Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I75 (boundary) - an end trim from the first keyframe asks nothing (the seek clamps to the file's start), and a
    // container that is not MP4 or QuickTime is never asked either.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task EndTrim_FromTheFirstKeyframe_AsksNothing()
    {
        var landing = new FakeLanding(_ => S(99));

        var (runner, result) = await EndTrimAsync(landing, MovName, ".mp4", 0, 1);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        runner.Lists.Should().ContainSingle().Which.Should().EndWith("inpoint 0\n");
        runner.Commands.Should().ContainSingle().Which.Should().ContainInOrder("-t", "1");
        landing.Asked.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I75 - a probe that cannot say leaves the list as it was.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task EndTrim_WhenTheProbeCannotSay_KeepsTheInpointAtTheKeyframe()
    {
        var (runner, result) = await EndTrimAsync(new FakeLanding(_ => null), MovName, ".mp4", 8, 13);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        runner.Lists.Should().ContainSingle().Which.Should().EndWith("inpoint 8\n");
        runner.Commands.Should().ContainSingle().Which.Should().ContainInOrder("-t", "5");
    }
}

/// <summary>
/// A fixed-info probe that also answers where a seek lands, and (T-280) the end trim's bound: null by default, so an end trim over it
/// keeps the concat unless a test hands it an answer. Records every aim and every bound it was asked.
/// </summary>
internal sealed class LandingInfoProbe : IMediaProbe, ISeekLandingProbe
{
    public Task<KeyframeEdge?> GetKeyframeEdgeAsync(string path, TimeSpan keyframe, CancellationToken ct = default) =>
        Task.FromResult<KeyframeEdge?>(null);

    public Task<bool?> SoundReachesBackAsync(string path, TimeSpan aim, TimeSpan time, CancellationToken ct = default) =>
        Task.FromResult<bool?>(null);

    private readonly FixedInfoProbe _inner;
    private readonly Func<TimeSpan, TimeSpan?> _landing;
    private readonly Func<(TimeSpan Keyframe, TimeSpan LastKeyframe, TimeSpan End), EndTrimBound?> _bound;

    public LandingInfoProbe(
        MediaInfo info,
        IReadOnlyList<TimeSpan> keyframes,
        Func<TimeSpan, TimeSpan?> landing,
        Func<(TimeSpan Keyframe, TimeSpan LastKeyframe, TimeSpan End), EndTrimBound?>? bound = null)
    {
        _inner = new FixedInfoProbe(info, keyframes);
        _landing = landing;
        _bound = bound ?? (_ => null);
    }

    public List<TimeSpan> Asked { get; } = new();

    /// <summary>T-280: the (keyframe, last keyframe, end) of every bound asked.</summary>
    public List<(TimeSpan Keyframe, TimeSpan LastKeyframe, TimeSpan End)> BoundAsked { get; } = new();

    public Task<EndTrimBound?> GetEndTrimBoundAsync(
        string path, TimeSpan keyframe, TimeSpan lastKeyframe, TimeSpan end, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        BoundAsked.Add((keyframe, lastKeyframe, end));
        return Task.FromResult(_bound((keyframe, lastKeyframe, end)));
    }

    public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) => _inner.ProbeAsync(path, ct);

    public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) => _inner.GetKeyframesAsync(path, ct);

    public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) => _inner.SnapToNearestKeyframe(keyframes, requested);

    public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => _inner.AverageGop(keyframes);

    public Task<TimeSpan?> GetSeekLandingAsync(string path, TimeSpan aim, CancellationToken ct = default)
    {
        Asked.Add(aim);
        return Task.FromResult(_landing(aim));
    }
}
