using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-219, binary-free: the copy commands' cut-time arguments (SPEC-001 I14, I16, I17), the split engine's conversion
/// of the plan's source timestamps to ffmpeg's time base (SPEC-001 I67), and the probe fields it reads (SPEC-004
/// I37-I39). The real-ffmpeg proof that the parts land on their keyframes is
/// <see cref="LosslessBoundaryIntegrationTests"/> (SPEC-001 I66).
/// </summary>
public sealed class LosslessBoundaryTests
{
    private const string In = @"C:\in.ts";
    private const string Out = @"C:\out\seg.ts";

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static string ValueAfter(IReadOnlyList<string> tokens, string flag)
    {
        var i = tokens.ToList().IndexOf(flag);
        i.Should().BeGreaterThanOrEqualTo(0, $"the command must carry {flag}");
        return tokens[i + 1];
    }

    // ---- SplitArgsBuilder.PerSegment: -ss is an offset from the format start_time (SPEC-001 I16/I17) ----------

    // serves-spec: SPEC-001#I16 — the measured TS value: start_time 1.445333 s, keyframe 5.466667 s → -ss 4.021334.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void PerSegment_SourceStartTime_SeeksToTheKeyframeMinusTheStartTime()
    {
        var tokens = SplitArgsBuilder.PerSegment(In, S(5.466667), S(7.466667), S(1.445333), Out).ToList();

        ValueAfter(tokens, "-ss").Should().Be("4.021334");
        ValueAfter(tokens, "-to").Should().Be("2", "-to stays the part's length, end − start, when the seek is not clamped");
        SplitArgsBuilder.SatisfiesCopyInvariant(tokens).Should().BeTrue();
    }

    // serves-spec: SPEC-001#I16 — a zero start time emits exactly the pre-T-219 command.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void PerSegment_ZeroStartTime_EmitsTodaysTokens()
    {
        var tokens = SplitArgsBuilder.PerSegment(@"C:\in.mp4", S(3), S(6), TimeSpan.Zero, @"C:\out\seg.mp4").ToList();

        tokens.Should().Equal(
            "-hide_banner", "-nostdin", "-y", "-ss", "3", "-i", @"C:\in.mp4", "-to", "3",
            "-map", "0", "-c", "copy", "-avoid_negative_ts", "make_zero", @"C:\out\seg.mp4");
    }

    // serves-spec: SPEC-001#I16/I17 (boundary) — a part planned from 0 on a TS: start − start_time < 0 clamps to -ss 0
    // (the file's start), and -to is measured from that seek point, so the part does not run start_time past its end.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void PerSegment_StartBeforeTheStartTime_HasNoSeek_AndMeasuresToFromTheFileStart()
    {
        var tokens = SplitArgsBuilder.PerSegment(In, TimeSpan.Zero, S(3.466667), S(1.443444), Out).ToList();

        tokens.Should().NotContain("-ss", "ffmpeg reads the file from its start (T-245)");
        ValueAfter(tokens, "-to").Should().Be("2.023223", "the seek point is the file's start, 1.443444 s");
    }

    // serves-spec: SPEC-001#I17 (boundary) — an end at or before the clamped seek point gives -to 0, never negative.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void PerSegment_EndBeforeTheClampedSeekPoint_ClampsToToZero()
    {
        var tokens = SplitArgsBuilder.PerSegment(In, TimeSpan.Zero, S(1.0), S(1.443444), Out).ToList();

        tokens.Should().NotContain("-ss");
        ValueAfter(tokens, "-to").Should().Be("0");
    }

    // serves-spec: SPEC-001#I16 (boundary) — a negative format start (an MP4 whose edit list starts before 0) moves the
    // offset the other way: ffmpeg seeks to offset + start_time, which is the keyframe again.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void PerSegment_NegativeStartTime_AddsItsMagnitudeToTheOffset()
    {
        var tokens = SplitArgsBuilder.PerSegment(@"C:\in.mp4", S(3), S(6), S(-0.1), @"C:\out\seg.mp4").ToList();

        ValueAfter(tokens, "-ss").Should().Be("3.1");
        ValueAfter(tokens, "-to").Should().Be("3");
    }

    // serves-spec: SPEC-001#I16/I17 — T-339: the first part is planned from 0. When the format starts before 0 it is still read
    // from the file's start, with no seek and no lead, and -to is counted from the format start.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void PerSegment_FirstPartWithAFormatStartBeforeZero_HasNoSeek_AndMeasuresToFromTheFormatStart()
    {
        var tokens = SplitArgsBuilder.PerSegment(
            In, TimeSpan.Zero, S(3), S(-1.522), Out, seekAnchor: S(0.04), seekLead: S(0.130435)).ToList();

        tokens.Should().NotContain("-ss", "a seek would skip what lies before 0");
        tokens.Should().NotContain("-itsoffset");
        ValueAfter(tokens, "-to").Should().Be("4.522");
    }

    // serves-spec: SPEC-001#I18 — the final part keeps no -to with a start time, and its seek is converted.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void PerSegment_FinalPart_WithStartTime_OmitsTo_AndConvertsTheSeek()
    {
        var tokens = SplitArgsBuilder.PerSegment(In, S(5.466667), null, S(1.445333), Out).ToList();

        tokens.Should().NotContain("-to");
        ValueAfter(tokens, "-ss").Should().Be("4.021334");
        SplitArgsBuilder.SatisfiesCopyInvariant(tokens).Should().BeTrue();
    }

    // ---- SplitArgsBuilder.SegmentMuxer: the half-frame tolerance (SPEC-001 I14) ---------------------------------

    // serves-spec: SPEC-001#I14 — the delta is emitted as given, formatted by ToFfmpegSeconds, right after the
    // segment times; the copy invariant is unchanged.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void SegmentMuxer_WithDelta_EmitsSegmentTimeDeltaAfterTheSegmentTimes()
    {
        var tokens = SplitArgsBuilder.SegmentMuxer(
            @"C:\in.mp4", new[] { S(3), S(6) }, @"C:\out\part%03d.mp4", S(0.016683)).ToList();

        var list = tokens.ToList();
        var times = list.IndexOf("-segment_times");
        list[times + 1].Should().Be("3,6");
        list[times + 2].Should().Be("-segment_time_delta");
        list[times + 3].Should().Be("0.016683");
        list[times + 4].Should().Be("-reset_timestamps");
        SplitArgsBuilder.SatisfiesCopyInvariant(tokens).Should().BeTrue();
    }

    // serves-spec: SPEC-001#I14 — a zero delta (unknown frame rate) emits no -segment_time_delta: the pre-T-219 command.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void SegmentMuxer_ZeroDelta_EmitsTodaysTokens()
    {
        var tokens = SplitArgsBuilder.SegmentMuxer(
            @"C:\in.mp4", new[] { S(3), S(6) }, @"C:\out\part%03d.mp4", TimeSpan.Zero).ToList();

        tokens.Should().Equal(
            "-hide_banner", "-nostdin", "-y", "-i", @"C:\in.mp4", "-map", "0", "-c", "copy", "-f", "segment",
            "-segment_times", "3,6", "-reset_timestamps", "1", @"C:\out\part%03d.mp4");
    }

    // serves-spec: SPEC-001#I83 - T-330: a source with no presentation times is cut by packet number, not by time.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void SegmentMuxer_WithPacketNumbers_CutsByThemAndNotByTime()
    {
        var tokens = SplitArgsBuilder.SegmentMuxer(
            @"C:\in.avi", new[] { S(3), S(6) }, @"C:\out\part%03d.avi", S(0.016667), segmentFrames: new[] { 90, 180 }).ToList();

        tokens.Should().Equal(
            "-hide_banner", "-nostdin", "-y", "-i", @"C:\in.avi", "-map", "0", "-c", "copy", "-f", "segment",
            "-segment_frames", "90,180", "-reset_timestamps", "1", @"C:\out\part%03d.avi");
        SplitArgsBuilder.SatisfiesCopyInvariant(tokens).Should().BeTrue();
    }

    // serves-spec: SPEC-001#I14 — a negative delta is a caller bug.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void SegmentMuxer_NegativeDelta_Throws()
    {
        var act = () => SplitArgsBuilder.SegmentMuxer(@"C:\in.mp4", new[] { S(3) }, @"C:\out\part%03d.mp4", S(-0.01));

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    // ---- SplitEngine's pure conversions (SPEC-001 I67) ------------------------------------------------------------

    // serves-spec: SPEC-001#I67 — d = 1 / (2 × frame rate), formatted as ffmpeg sees it.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(30000.0 / 1001.0, "0.016683")]
    [InlineData(30.0, "0.016667")]
    [InlineData(25.0, "0.02")]
    [InlineData(60.0, "0.008333")]
    public void HalfFrameDelta_IsHalfTheFrameDuration(double fps, string expected)
    {
        SplitPlanner.ToFfmpegSeconds(SplitEngine.HalfFrameDelta(fps)).Should().Be(expected);
    }

    // serves-spec: SPEC-001#I67 — an unknown or unusable frame rate gives no delta (today's command).
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    [InlineData(-30.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void HalfFrameDelta_UnknownFrameRate_IsZero(double? fps)
    {
        SplitEngine.HalfFrameDelta(fps).Should().Be(TimeSpan.Zero);
    }

    // serves-spec: SPEC-001#I67 — the boundaries are keyframe − origin, clamped at 0; a zero origin leaves
    // the plan's list unchanged.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void ToMuxerSegmentTimes_SubtractsTheOrigin_AndClampsAtZero()
    {
        SplitEngine.ToMuxerSegmentTimes(new[] { S(3), S(6) }, TimeSpan.Zero).Should().Equal(S(3), S(6));
        SplitPlanner.ToSegmentTimes(SplitEngine.ToMuxerSegmentTimes(new[] { S(3.466667), S(5.466667) }, S(1.466667)))
            .Should().Be("2,4");
        SplitEngine.ToMuxerSegmentTimes(new[] { S(1.0), S(5.0) }, S(1.466667))[0].Should().Be(TimeSpan.Zero);

        var act = () => SplitEngine.ToMuxerSegmentTimes(null!, TimeSpan.Zero);
        act.Should().Throw<ArgumentNullException>();
    }

    // ---- SplitEngine, fake runner and fake probe (SPEC-001 I67) ---------------------------------------------------

    private static readonly IReadOnlyList<TimeSpan> TsKeyframes =
        new[] { 1.466667, 3.466667, 5.466667, 7.466667, 9.466667 }.Select(S).ToList();

    private static StreamInfo Video(double? avg = null, double? r = null, TimeSpan? start = null) =>
        new(0, "h264", "video", 320, 240, "yuv420p", null, null, "1/90000", avg, r, start);

    private static StreamInfo Audio(TimeSpan? start = null) =>
        new(1, "aac", "audio", null, null, null, 44100, 2, "1/44100", null, null, start);

    private static MediaInfo Info(TimeSpan duration, TimeSpan startTime, params StreamInfo[] streams) =>
        new(duration, "mpegts", streams.Where(s => s.IsVideo).ToList(), streams.Where(s => s.IsAudio).ToList(), startTime);

    private sealed class Workspace : IDisposable
    {
        public Workspace()
        {
            Dir = Path.Combine(Path.GetTempPath(), "vsj-t219-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            Input = Path.Combine(Dir, "src.ts");
            File.WriteAllText(Input, "placeholder");
            OutDir = Path.Combine(Dir, "out");
            Directory.CreateDirectory(OutDir);
        }

        public string Dir { get; }

        public string Input { get; }

        public string OutDir { get; }

        public void Dispose()
        {
            try { Directory.Delete(Dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    private static async Task<RecordingTimingRunner> FullSplitAsync(MediaInfo info, IReadOnlyList<TimeSpan> keyframes, params double[] cuts)
    {
        using var ws = new Workspace();
        var runner = new RecordingTimingRunner();
        await new SplitEngine(runner, new FixedInfoProbe(info, keyframes)).SplitAsync(
            new SplitRequest(ws.Input, cuts.Select(S).ToList(), ws.OutDir));
        return runner;
    }

    // serves-spec: SPEC-001#I67 — a full split passes half the video stream's frame duration to the muxer.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(30000.0 / 1001.0, "0.016683")]
    [InlineData(30.0, "0.016667")]
    [InlineData(25.0, "0.02")]
    public async Task FullSplit_EmitsHalfTheVideoFrameDuration(double fps, string expected)
    {
        var info = Info(S(30), TimeSpan.Zero, Video(avg: fps, start: TimeSpan.Zero), Audio(TimeSpan.Zero));
        var keyframes = Enumerable.Range(0, 31).Select(i => S(i)).ToList();

        var runner = await FullSplitAsync(info, keyframes, 10, 20);

        var tokens = runner.Runs.Single().Tokens;
        ValueAfter(tokens, "-segment_time_delta").Should().Be(expected);
        ValueAfter(tokens, "-segment_times").Should().Be("10,20", "a zero video start leaves the plan's times unchanged");
        SplitArgsBuilder.SatisfiesCopyInvariant(tokens).Should().BeTrue();
    }

    // serves-spec: SPEC-001#I67 — avg_frame_rate unknown (0/0) falls back to r_frame_rate.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task FullSplit_AvgFrameRateUnknown_UsesTheRFrameRate()
    {
        var info = Info(S(30), TimeSpan.Zero, Video(avg: null, r: 25, start: TimeSpan.Zero));
        var keyframes = Enumerable.Range(0, 31).Select(i => S(i)).ToList();

        var runner = await FullSplitAsync(info, keyframes, 10, 20);

        ValueAfter(runner.Runs.Single().Tokens, "-segment_time_delta").Should().Be("0.02");
    }

    // serves-spec: SPEC-001#I67 — no usable frame rate (or no video stream): no delta token, today's command.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task FullSplit_UnknownFrameRate_OrNoVideo_EmitsNoDelta()
    {
        var keyframes = Enumerable.Range(0, 31).Select(i => S(i)).ToList();

        var unknown = await FullSplitAsync(Info(S(30), TimeSpan.Zero, Video(start: TimeSpan.Zero)), keyframes, 10, 20);
        var audioOnly = await FullSplitAsync(Info(S(30), TimeSpan.Zero, Audio(TimeSpan.Zero)), keyframes, 10, 20);

        foreach (var runner in new[] { unknown, audioOnly })
        {
            var tokens = runner.Runs.Single().Tokens;
            tokens.Should().NotContain("-segment_time_delta");
            ValueAfter(tokens, "-segment_times").Should().Be("10,20");
        }
    }

    // serves-spec: SPEC-001#I67 — on a TS the muxer counts from the first keyframe (1.466667 s, the video's start), not the format's start
    // (1.443444 s, the audio's): keyframes 3.466667 and 5.466667 become 2 and 4.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task FullSplit_OnTs_CountsTheSegmentTimesFromTheVideo_NotTheFormatStart()
    {
        var info = Info(S(10.023223), S(1.443444), Video(avg: 30, start: S(1.466667)), Audio(S(1.443444)));

        var runner = await FullSplitAsync(info, TsKeyframes, 3.5, 5.5);

        ValueAfter(runner.Runs.Single().Tokens, "-segment_times").Should().Be("2,4");
    }

    // serves-spec: SPEC-001#I67 (boundary) — a file with no video stream converts by the format start, with no delta.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task FullSplit_NoVideoStream_ConvertsByTheFormatStart()
    {
        var info = Info(S(10.023223), S(1.443444), Audio(S(1.443444)));

        var runner = await FullSplitAsync(info, TsKeyframes, 3.5, 5.5);

        var tokens = runner.Runs.Single().Tokens;
        ValueAfter(tokens, "-segment_times").Should().Be("2.023223,4.023223");
        tokens.Should().NotContain("-segment_time_delta");
    }

    // serves-spec: SPEC-001#I67 — T-340: the muxer counts from the first packet it gets, which is the first keyframe, whether the
    // video stream starts before it (a recording that starts between keyframes: 1.734144 s against 3.867478 s) or after it (an MP4
    // whose first keyframe is hidden before zero: 0 against -4.4 s).
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(1.734144, new[] { 3.867478, 7.867478, 11.867478, 15.867478 }, 7.9, 15.9, "4,12")]
    [InlineData(-1.4278, new[] { 0.705533, 4.705533, 8.705533, 12.705533 }, 4.7, 8.7, "4,8")]
    [InlineData(0.0, new[] { -4.4, 0.6, 1.6, 2.6, 3.6, 4.6, 5.6 }, 3.6, 5.6, "8,10")]
    public async Task FullSplit_CountsTheSegmentTimesFromTheFirstKeyframe(
        double videoStart, double[] keyframes, double cut1, double cut2, string expected)
    {
        var info = Info(S(20), S(videoStart), Video(avg: 30, start: S(videoStart)), Audio(S(videoStart)));

        var runner = await FullSplitAsync(info, keyframes.Select(S).ToList(), cut1, cut2);

        ValueAfter(runner.Runs.Single().Tokens, "-segment_times").Should().Be(expected);
    }

    // serves-spec: SPEC-001#I67 — T-340 review: the first keyframe is the one that is first in the FILE. Two recordings joined byte for byte
    // have a clock that starts again, so the smallest time of the sorted list can belong to the second one (1.466667 s here), and
    // counted from that every cut landed late. A probe that cannot say which is first leaves the list's first.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(1.7, "2,6")]
    [InlineData(null, "2.233333,6.233333")]
    public async Task FullSplit_OfAFileWhoseClockStartsAgain_CountsFromWhereAStreamCopyStarts(double? copyStart, string expected)
    {
        using var ws = new Workspace();
        var info = Info(S(20), S(1.466667), Video(avg: 30, start: S(1.466667)));
        var keyframes = new[] { 1.466667, 1.7, 3.466667, 3.7, 5.466667, 5.7, 7.466667, 7.7, 9.466667, 9.7 }.Select(S).ToList();
        var runner = new RecordingTimingRunner();

        await new SplitEngine(runner, new FixedInfoProbe(info, keyframes, copyStart is { } c ? S(c) : null)).SplitAsync(
            new SplitRequest(ws.Input, new[] { S(3.7), S(7.7) }, ws.OutDir));

        ValueAfter(runner.Runs.Single().Tokens, "-segment_times").Should().Be(expected);
    }

    // serves-spec: SPEC-001#I67 (boundary) — with no keyframe list the first keyframe is not known: the video stream's start.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task FullSplit_WithoutAKeyframeList_ConvertsByTheVideoStart()
    {
        var info = Info(S(10.023223), S(1.443444), Video(avg: 30, start: S(1.466667)), Audio(S(1.443444)));

        var runner = await FullSplitAsync(info, Array.Empty<TimeSpan>(), 3.466667, 5.466667);

        ValueAfter(runner.Runs.Single().Tokens, "-segment_times").Should().Be("2,4");
    }

    // serves-spec: SPEC-001#I67 + I58 — T-340: ffmpeg's time= counts from the file's start, not from the first keyframe, so the per-part
    // progress keeps boundaries of its own: on a recording whose first keyframe is 2.467478 s after the format's start, the muxer cuts
    // at 4 s of its own count while time= is 6.467478 there (measured: part 2's file was opened between 6.38 and 6.52). Not counted from the
    // video's start (1.734144 s) either, which is later than the sound's.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task FullSplit_OfAFileThatStartsBetweenKeyframes_KeepsThePartProgressOnTheFilesOwnTime()
    {
        using var ws = new Workspace();
        var duration = S(18.467477);
        var info = Info(duration, S(1.4), Video(avg: 30, start: S(1.734144)), Audio(S(1.4)));
        var keyframes = new[] { 3.867478, 7.867478, 11.867478, 15.867478 }.Select(S).ToList();
        double At(double seconds) => seconds / duration.TotalSeconds;
        var runner = new RecordingTimingRunner(At(4.1), At(6.4), At(6.5), At(10.4), At(10.5));
        var samples = new List<PartProgress>();

        await new SplitEngine(runner, new FixedInfoProbe(info, keyframes)).SplitAsync(
            new SplitRequest(ws.Input, new[] { S(7.9), S(11.9) }, ws.OutDir),
            partProgress: new CollectingProgress<PartProgress>(samples.Add));

        ValueAfter(runner.Runs.Single().Tokens, "-segment_times").Should().Be("4,8");
        samples.Take(5).Select(p => p.PartIndex).Should().Equal(1, 1, 2, 2, 3);
    }

    // serves-spec: SPEC-001#I67 + I58 — with a format StartTime of 1.445333 s and no video start, the per-part progress
    // boundaries are the keyframes minus 1.445333: a runner time= just past the first of them (2.021334 s) reports part 2,
    // not part 1 (the unconverted 3.466667 s would). The muxer's own times count from the first keyframe (T-340).
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task FullSplit_OnTs_PartProgressBoundaries_CountFromTheFilesStart()
    {
        using var ws = new Workspace();
        var duration = S(10.023223);
        var info = Info(duration, S(1.445333), Video(avg: 30));
        double At(double seconds) => seconds / duration.TotalSeconds;

        // Just before / just after each boundary (2.021334 and 4.021334).
        var runner = new RecordingTimingRunner(At(2.0), At(2.05), At(4.0), At(4.05));
        var samples = new List<PartProgress>();
        await new SplitEngine(runner, new FixedInfoProbe(info, TsKeyframes)).SplitAsync(
            new SplitRequest(ws.Input, new[] { S(3.5), S(5.5) }, ws.OutDir),
            progress: null,
            ct: default,
            status: null,
            partProgress: new CollectingProgress<PartProgress>(samples.Add));

        ValueAfter(runner.Runs.Single().Tokens, "-segment_times").Should().Be("2,4");
        samples.Take(4).Select(p => p.PartIndex).Should().Equal(new[] { 1, 2, 2, 3 },
            "the boundaries are on the clock ffmpeg's time= counts by");
        samples[^1].Should().Be(new PartProgress(3, 3, 1.0));
    }

    // serves-spec: SPEC-001#I67 — the per-segment path converts its seek by the FORMAT start (ffmpeg's -ss counts from
    // it), not the video's, and measures each run's progress length from its seek point.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(3, "4.023223", null, 1.443444 + 10.023223 - 5.466667)] // the final part: to the file's last timestamp
    [InlineData(2, "2.023223", "2", 2.0)]                                // an interior part: end − start
    [InlineData(1, null, "2.023223", 3.466667 - 1.443444)]              // planned from 0: read from the file's start, no seek
    public async Task Subset_OnTs_SeeksFromTheFormatStart_AndReportsTheRunLengthFromTheSeekPoint(
        int part, string? expectedSs, string? expectedTo, double expectedRunSeconds)
    {
        using var ws = new Workspace();
        var info = Info(S(10.023223), S(1.443444), Video(avg: 30, start: S(1.466667)), Audio(S(1.443444)));
        var runner = new RecordingTimingRunner();

        await new SplitEngine(runner, new FixedInfoProbe(info, TsKeyframes)).SplitAsync(
            new SplitRequest(ws.Input, new[] { S(3.5), S(5.5) }, ws.OutDir, SelectedSegmentIndices: new[] { part }));

        var run = runner.Runs.Single();
        if (expectedSs is null)
        {
            run.Tokens.Should().NotContain("-ss");
        }
        else
        {
            ValueAfter(run.Tokens, "-ss").Should().Be(expectedSs);
        }

        if (expectedTo is null)
        {
            run.Tokens.Should().NotContain("-to");
        }
        else
        {
            ValueAfter(run.Tokens, "-to").Should().Be(expectedTo);
        }

        run.TotalDuration.Should().NotBeNull();
        run.TotalDuration!.Value.TotalSeconds.Should().BeApproximately(expectedRunSeconds, 1e-6);
        SplitArgsBuilder.SatisfiesCopyInvariant(run.Tokens).Should().BeTrue();
    }

    // serves-spec: SPEC-001#I67 — a zero start time keeps the per-segment commands and run lengths of today.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_ZeroStartTime_KeepsTodaysSeekAndRunLength()
    {
        using var ws = new Workspace();
        var info = Info(S(30), TimeSpan.Zero, Video(avg: 30, start: TimeSpan.Zero));
        var runner = new RecordingTimingRunner();

        await new SplitEngine(runner, new FixedInfoProbe(info, Enumerable.Range(0, 31).Select(i => S(i)).ToList())).SplitAsync(
            new SplitRequest(ws.Input, new[] { S(10), S(20) }, ws.OutDir, SelectedSegmentIndices: new[] { 2, 3 }));

        runner.Runs.Should().HaveCount(2);
        ValueAfter(runner.Runs[0].Tokens, "-ss").Should().Be("10");
        ValueAfter(runner.Runs[0].Tokens, "-to").Should().Be("10");
        runner.Runs[0].TotalDuration.Should().Be(S(10));
        ValueAfter(runner.Runs[1].Tokens, "-ss").Should().Be("20");
        runner.Runs[1].Tokens.Should().NotContain("-to");
        runner.Runs[1].TotalDuration.Should().Be(S(10));
    }

    // serves-spec: SPEC-001#I81 — T-341: a part read from the start of a file that hides its first pictures keeps the timestamps as they
    // are, so the output hides them too; make_zero would move them into view. A part that starts later has none before it.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_OfAnMp4ThatHidesItsFirstPictures_KeepsTheTimestampsOfTheFirstPartOnly()
    {
        var runs = (await HiddenStartSplitAsync("mov,mp4,m4a,3gp,3g2,mj2", "src.mp4", -0.8, new[] { 1, 2 })).Runs;

        runs.Should().HaveCount(2);
        ValueAfter(runs[0].Tokens, "-avoid_negative_ts").Should().Be("disabled");
        ValueAfter(runs[1].Tokens, "-avoid_negative_ts").Should().Be("make_zero");
        runs.Should().AllSatisfy(r => SplitArgsBuilder.SatisfiesCopyInvariant(r.Tokens).Should().BeTrue());
    }

    // serves-spec: SPEC-001#I81 — T-341: the same for a split into all the parts, where the muxer otherwise moves everything up to zero.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("src.mp4", -0.8, 0.0, "2.5,5")]
    [InlineData("SRC.MOV", -0.8, 0.0, "2.5,5")]
    [InlineData("src.m4v", -0.8, 0.0, "2.5,5")]
    [InlineData("src.3gp", -0.8, 0.0, "2.5,5")]
    [InlineData("src.3g2", -0.8, 0.0, "2.5,5")]
    [InlineData("src.mp4", -0.033333, 0.0, "1.733333,4.233333")] // one picture hidden
    [InlineData("src.mp4", 0.4, 1.2, "1.3,3.8")]                 // both tracks delayed: hidden before the video's own start, not before zero
    public async Task FullSplit_OfAnMp4ThatHidesItsFirstPictures_KeepsTheTimestamps(string name, double firstKeyframe, double videoStart, string times)
    {
        var tokens = (await HiddenStartSplitAsync("mov,mp4,m4a,3gp,3g2,mj2", name, firstKeyframe, null, videoStart)).Runs.Single().Tokens;

        ValueAfter(tokens, "-avoid_negative_ts").Should().Be("disabled");
        ValueAfter(tokens, "-segment_times").Should().Be(times);
        SplitArgsBuilder.SatisfiesCopyInvariant(tokens).Should().BeTrue();
    }

    // serves-spec: SPEC-001#I81 (boundary) — every other file keeps the command it had: an MP4 whose first keyframe is where its video
    // starts, one a rounding away from it, a container that hides nothing (under its own name or another), an MP4 under a name whose
    // muxer cannot hide a picture, and an MP4 of several edits whose first keyframe in the file is where it starts.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "src.mp4", 0.0)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "src.mp4", -0.000001)]
    [InlineData("matroska,webm", "src.mkv", -0.8)]
    [InlineData("mpegts", "src.ts", -0.8)]
    [InlineData("matroska,webm", "src.mp4", -0.8)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "src.mkv", -0.8)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "src.f4v", -0.8)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "src.mp4", -0.8, 0.0)]
    public async Task Split_OfAFileThatHidesNothing_KeepsTodaysTimestampOption(string container, string name, double smallest, double? firstInFile = null)
    {
        var first = (await HiddenStartSplitAsync(container, name, smallest, new[] { 1 }, firstInFile: firstInFile)).Runs.Single().Tokens;
        var all = (await HiddenStartSplitAsync(container, name, smallest, null, firstInFile: firstInFile)).Runs.Single().Tokens;

        ValueAfter(first, "-avoid_negative_ts").Should().Be("make_zero");
        all.Should().NotContain("-avoid_negative_ts");
    }

    private static async Task<RecordingTimingRunner> HiddenStartSplitAsync(
        string container, string name, double firstKeyframe, int[]? parts, double videoStart = 0, double? firstInFile = null)
    {
        using var ws = new Workspace();
        var input = Path.Combine(ws.Dir, name);
        await File.WriteAllTextAsync(input, "placeholder");
        var info = Info(S(16.7), S(videoStart), Video(avg: 30, start: S(videoStart)), Audio(S(videoStart))) with { Container = container };
        var keyframes = new[] { firstKeyframe, 1.7, 4.2, 6.7, 9.2, 11.7, 14.2 }.Select(S).ToList();
        var runner = new RecordingTimingRunner();
        await new SplitEngine(runner, new FixedInfoProbe(info, keyframes, firstInFile is { } f ? S(f) : null)).SplitAsync(
            new SplitRequest(input, new[] { S(1.7), S(4.2) }, ws.OutDir, SelectedSegmentIndices: parts));
        return runner;
    }

    // ---- MediaProbe mapping, canned JSON (SPEC-004 I37-I39) -------------------------------------------------------

    private static async Task<MediaInfo> ProbeJsonAsync(string json)
    {
        var file = Path.Combine(Path.GetTempPath(), "vsj-t219-probe-" + Guid.NewGuid().ToString("N") + ".ts");
        await File.WriteAllTextAsync(file, "placeholder");
        try
        {
            var result = await new MediaProbe(new FakeFfprobeRunner(json)).ProbeAsync(file);
            return result.Should().BeOfType<ProbeResult.ProbeSucceeded>().Which.Info;
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static string Json(string formatExtra, string videoExtra, string audioExtra = "") => $$$"""
        {"streams":[
          {"index":0,"codec_name":"h264","codec_type":"video","width":320,"height":240,"pix_fmt":"yuv420p","time_base":"1/90000"{{{videoExtra}}}},
          {"index":1,"codec_name":"aac","codec_type":"audio","sample_rate":"44100","channels":2,"time_base":"1/44100"{{{audioExtra}}}}
        ],"format":{"format_name":"mpegts","duration":"10.023223"{{{formatExtra}}}}}
        """;

    // serves-spec: SPEC-004#I37 — format.start_time maps to MediaInfo.StartTime.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(",\"start_time\":\"1.400000\"", 1.4)]
    [InlineData(",\"start_time\":\"1.443444\"", 1.443444)]
    [InlineData(",\"start_time\":\"-0.033333\"", -0.033333)]
    public async Task Probe_FormatStartTime_MapsToStartTime(string formatExtra, double expected)
    {
        var info = await ProbeJsonAsync(Json(formatExtra, ""));

        info.StartTime.TotalSeconds.Should().BeApproximately(expected, 1e-6);
    }

    // serves-spec: SPEC-004#I37 — an absent, N/A or unparsable start_time maps to zero (today's time base).
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("")]
    [InlineData(",\"start_time\":\"N/A\"")]
    [InlineData(",\"start_time\":\"abc\"")]
    [InlineData(",\"start_time\":\"\"")]
    public async Task Probe_FormatStartTime_AbsentOrUnparsable_MapsToZero(string formatExtra)
    {
        var info = await ProbeJsonAsync(Json(formatExtra, ""));

        info.StartTime.Should().Be(TimeSpan.Zero);
    }

    // serves-spec: SPEC-004#I38 — avg_frame_rate "30000/1001" maps to 29.97003 fps, and FrameRate takes it.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Probe_AvgFrameRate_Ntsc_MapsTo29_97003()
    {
        var info = await ProbeJsonAsync(Json("", ",\"avg_frame_rate\":\"30000/1001\",\"r_frame_rate\":\"60000/1001\""));

        var v = info.VideoStreams.Single();
        v.AvgFrameRate.Should().BeApproximately(29.97003, 1e-5);
        v.RFrameRate.Should().BeApproximately(59.94006, 1e-5);
        v.FrameRate.Should().BeApproximately(29.97003, 1e-5, "avg_frame_rate wins when both are known");
    }

    // serves-spec: SPEC-004#I38 — avg_frame_rate 0/0 is unknown, so FrameRate falls back to r_frame_rate.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Probe_AvgFrameRateZeroOverZero_FallsBackToRFrameRate()
    {
        var info = await ProbeJsonAsync(Json("", ",\"avg_frame_rate\":\"0/0\",\"r_frame_rate\":\"30/1\""));

        var v = info.VideoStreams.Single();
        v.AvgFrameRate.Should().BeNull();
        v.RFrameRate.Should().Be(30);
        v.FrameRate.Should().Be(30);
    }

    // serves-spec: SPEC-004#I38 — both missing, or both 0/0, is an unknown frame rate (null); audio rates map to null.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("")]
    [InlineData(",\"avg_frame_rate\":\"0/0\",\"r_frame_rate\":\"0/0\"")]
    public async Task Probe_FrameRateUnknown_IsNull_AndAudioRatesAreNull(string videoExtra)
    {
        var info = await ProbeJsonAsync(Json("", videoExtra, ",\"avg_frame_rate\":\"0/0\",\"r_frame_rate\":\"0/0\""));

        info.VideoStreams.Single().FrameRate.Should().BeNull();
        var a = info.AudioStreams.Single();
        a.AvgFrameRate.Should().BeNull();
        a.RFrameRate.Should().BeNull();
        a.FrameRate.Should().BeNull();
    }

    // serves-spec: SPEC-004#I38 — the rational parser's whole range.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("30000/1001", 29.97003)]
    [InlineData("30/1", 30.0)]
    [InlineData("25", 25.0)]
    [InlineData("24000/1001", 23.976024)]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("N/A", null)]
    [InlineData("0/0", null)]
    [InlineData("30/0", null)]
    [InlineData("0/1", null)]
    [InlineData("-30/1", null)]
    [InlineData("abc", null)]
    [InlineData("30/x", null)]
    [InlineData("1e400/1", null)]
    public void ParseFrameRate_ParsesRationals_AndRejectsUnknownOrBadOnes(string? raw, double? expected)
    {
        var fps = MediaProbe.ParseFrameRate(raw);

        if (expected is null)
        {
            fps.Should().BeNull();
        }
        else
        {
            fps.Should().BeApproximately(expected.Value, 1e-5);
        }
    }

    // serves-spec: SPEC-004#I58 — T-245: has_b_frames maps to StreamInfo.VideoDelay; absent (as for audio) is null, and 0 stays 0.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(",\"has_b_frames\":2", 2)]
    [InlineData(",\"has_b_frames\":0", 0)]
    [InlineData("", null)]
    public async Task Probe_HasBFrames_MapsToVideoDelay(string videoExtra, int? expected)
    {
        var info = await ProbeJsonAsync(Json("", videoExtra));

        info.VideoStreams.Single().VideoDelay.Should().Be(expected);
        info.AudioStreams.Single().VideoDelay.Should().BeNull();
    }

    // serves-spec: SPEC-004#I6 — T-245: a cover picture is marked on its stream; a video with no disposition block, or 0, is not one.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(",\"disposition\":{\"default\":0,\"attached_pic\":1}", true)]
    [InlineData(",\"disposition\":{\"default\":1,\"attached_pic\":0}", false)]
    [InlineData("", false)]
    public async Task Probe_AttachedPic_MarksTheStreamAsACoverPicture(string videoExtra, bool expected)
    {
        var info = await ProbeJsonAsync(Json("", videoExtra));

        info.VideoStreams.Single().IsCoverPicture.Should().Be(expected);
        info.ExtraStreams.Should().Be(expected ? 1 : 0);
        info.AudioStreams.Single().IsCoverPicture.Should().BeFalse();
    }

    // serves-spec: SPEC-004#I39 — each stream's start_time maps to StreamInfo.StartTime; absent or N/A is null.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Probe_StreamStartTime_MapsPerStream_NullWhenAbsentOrNa()
    {
        var both = await ProbeJsonAsync(Json(
            ",\"start_time\":\"1.443444\"", ",\"start_time\":\"1.466667\"", ",\"start_time\":\"1.443444\""));
        both.VideoStreams.Single().StartTime!.Value.TotalSeconds.Should().BeApproximately(1.466667, 1e-6);
        both.AudioStreams.Single().StartTime!.Value.TotalSeconds.Should().BeApproximately(1.443444, 1e-6);
        both.StartTime.TotalSeconds.Should().BeApproximately(1.443444, 1e-6, "the format's start is the earliest stream's");

        var none = await ProbeJsonAsync(Json("", "", ",\"start_time\":\"N/A\""));
        none.VideoStreams.Single().StartTime.Should().BeNull();
        none.AudioStreams.Single().StartTime.Should().BeNull();
    }

    // ---- The new fields are not Join compatibility fields (SPEC-004 I38/I39) -------------------------------------

    // serves-spec: SPEC-004#I38 — two clips that differ only in frame rate (and stream start) are compatible.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void CompatChecker_FrameRateOrStartTimeOnlyDifference_IsNoMismatch()
    {
        var a = new MediaInfo(S(5), "mov,mp4,m4a,3gp,3g2,mj2", new[] { Video(avg: 30, r: 30, start: TimeSpan.Zero) },
            new[] { Audio(TimeSpan.Zero) });
        var b = new MediaInfo(S(5), "mov,mp4,m4a,3gp,3g2,mj2", new[] { Video(avg: 30000.0 / 1001, r: 60, start: S(0.021029)) },
            new[] { Audio(S(0.000001)) }, S(0.5));

        var report = CompatChecker.Compare(new[] { a, b });

        report.Compatible.Should().BeTrue();
        report.Mismatches.Should().BeEmpty();
    }

    // serves-spec: SPEC-004#I38 — FrameRate is AvgFrameRate, else RFrameRate, else null; the defaults keep every
    // pre-T-219 construction compiling with an unknown rate and no start.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void StreamInfo_FrameRate_IsAvgThenR_AndTheNewFieldsDefaultToUnknown()
    {
        Video(avg: 25, r: 50).FrameRate.Should().Be(25);
        Video(avg: null, r: 50).FrameRate.Should().Be(50);
        Video().FrameRate.Should().BeNull();

        var legacy = new StreamInfo(0, "h264", "video", 1920, 1080, "yuv420p", null, null, "1/30");
        legacy.AvgFrameRate.Should().BeNull();
        legacy.RFrameRate.Should().BeNull();
        legacy.StartTime.Should().BeNull();
        new MediaInfo(S(1), "mp4", new[] { legacy }, Array.Empty<StreamInfo>()).StartTime.Should().Be(TimeSpan.Zero);
    }
}

/// <summary>A probe that returns one fixed <see cref="MediaInfo"/> and keyframe list (real snapping), no binary.</summary>
internal sealed class FixedInfoProbe : IMediaProbe
{
    private readonly MediaInfo _info;
    private readonly IReadOnlyList<TimeSpan> _keyframes;
    private readonly MediaProbe _real = new(new FakeFfprobeRunner("{}"));

    private readonly TimeSpan? _copyStart;

    public FixedInfoProbe(MediaInfo info, IReadOnlyList<TimeSpan> keyframes, TimeSpan? copyStart = null)
    {
        _copyStart = copyStart;
        _info = info;
        _keyframes = keyframes;
    }

    public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) =>
        Task.FromResult(ProbeResult.Success(_info));

    public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) =>
        Task.FromResult(_keyframes);

    public Task<(IReadOnlyList<TimeSpan> Keyframes, TimeSpan? CopyStart)> GetKeyframesAndCopyStartAsync(string path, CancellationToken ct = default) =>
        Task.FromResult((_keyframes, _copyStart));

    public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) =>
        _real.SnapToNearestKeyframe(keyframes, requested);

    public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => _real.AverageGop(keyframes);
}

/// <summary>
/// Records each command's tokens and the run length the engine hands the runner (its progress denominator), creates
/// the temp outputs the engine moves into place (the muxer pattern expanded from <c>-segment_times</c>), and reports
/// a scripted list of overall fractions on each run.
/// </summary>
internal sealed class RecordingTimingRunner : IFfmpegRunner
{
    private readonly double[] _fractions;

    public RecordingTimingRunner(params double[] fractions) => _fractions = fractions;

    public List<(IReadOnlyList<string> Tokens, TimeSpan? TotalDuration)> Runs { get; } = new();

    /// <summary>One entry per call: whether the engine handed the runner a progress reporter (<c>progress is not null</c>), T-254.</summary>
    public List<bool> HandedProgress { get; } = new();

    public Task<FfmpegResult> RunAsync(
        FfmpegArgs args,
        TimeSpan? totalDuration = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var tokens = args.ToList().ToList();
        Runs.Add((tokens, totalDuration));
        HandedProgress.Add(progress is not null);

        var output = tokens[^1];
        if (output.Contains("%03d", StringComparison.Ordinal))
        {
            var idx = tokens.IndexOf("-segment_times");
            var count = tokens[idx + 1].Split(',').Length + 1;
            for (var i = 0; i < count; i++)
            {
                File.WriteAllText(output.Replace("%03d", i.ToString("000")), "seg");
            }
        }
        else
        {
            File.WriteAllText(output, "seg");
        }

        foreach (var f in _fractions)
        {
            progress?.Report(f);
        }

        return Task.FromResult(new FfmpegResult(0, new List<string>().AsReadOnly()));
    }
}
