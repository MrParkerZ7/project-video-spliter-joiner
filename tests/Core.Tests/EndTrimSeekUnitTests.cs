using System.Globalization;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-280 (G-060, SPEC-001 I71 / I75), binary-free: the end trim of an MP4 or QuickTime source whose seek is known to land on its
/// keyframe is one input seek with a video decoding-time bound (<see cref="SmartCutArgsBuilder.EndTrimSeek"/>), the bound read by
/// <see cref="MediaProbe.GetEndTrimBoundAsync"/> from the last GOP before the end; every other case keeps the concat list byte for byte.
/// The real-ffmpeg proof is <see cref="SmartCutEndTrimIntegrationTests"/> and <see cref="EndTrimRouteRegressionTests"/>.
/// </summary>
public sealed class EndTrimSeekUnitTests : IDisposable
{
    private readonly string _dir;

    public EndTrimSeekUnitTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t280-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private const string MovName = "mov,mp4,m4a,3gp,3g2,mj2";

    private string Placeholder(string name)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "placeholder");
        return path;
    }

    // ---- SmartCutArgsBuilder.EndTrimSeek -------------------------------------------------------------------------------------------------

    // serves-spec: SPEC-001#I71 - the command, token for token: -ss before -i, the whole source mapped, a stream copy, the sound before the
    // keyframe dropped, -t the duration, ONE -bsf:v token with the comma escaped and X to six decimals, no -avoid_negative_ts, the output last.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void EndTrimSeek_IsTheInputSeekWithTheDecodingTimeLatch()
    {
        var tokens = SmartCutArgsBuilder.EndTrimSeek(@"C:\in\src.mp4", S(4), S(5.1), S(5), @"C:\out\final.mp4").ToList();

        tokens.Should().Equal(
            "-hide_banner", "-nostdin", "-y", "-ss", "3.998", "-i", @"C:\in\src.mp4", "-map", "0", "-c", "copy", "-copypriorss", "0",
            "-t", "5.102", "-bsf:v", "noise=drop=gte((dts-startdts)*tb\\,5.000000)", @"C:\out\final.mp4");
        SplitArgsBuilder.SatisfiesCopyInvariant(tokens).Should().BeTrue("a stream copy: a bare copy token and no encoder token");
        tokens.Should().NotContain("-avoid_negative_ts", "make_zero moved the picture 9.07 s after the sound again");
        tokens.Should().NotContain(SplitArgsBuilder.ForbiddenEncoderTokens);
    }

    // serves-spec: SPEC-001#I71 - no bound (the file ends before any stop): no -bsf:v at all; the sound is ended by -t.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void EndTrimSeek_WithNoBound_HasNoBitstreamFilter()
    {
        var tokens = SmartCutArgsBuilder.EndTrimSeek("src.mp4", S(9), S(0.95), null, "out.mp4").ToList().ToList();

        tokens.Should().NotContain("-bsf:v");
        tokens.Should().ContainInOrder("-ss", "8.998", "-i", "src.mp4", "-map", "0", "-c", "copy", "-copypriorss", "0", "-t", "0.952", "out.mp4");
        tokens[^1].Should().Be("out.mp4");
        SplitArgsBuilder.SatisfiesCopyInvariant(tokens).Should().BeTrue();
    }

    // serves-spec: SPEC-001#I71 - X is six decimals in the invariant culture (a decimal comma would split the filter list), rounded; the seek
    // and the duration are SplitPlanner's seconds and never negative.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(1.5, "1.500000")]
    [InlineData(0.1166667, "0.116667")]
    [InlineData(12.3456789, "12.345679")]
    [InlineData(9.983333, "9.983333")]
    public void EndTrimSeek_WritesXToSixDecimals_InTheInvariantCulture(double x, string expected)
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var tokens = SmartCutArgsBuilder.EndTrimSeek("src.mp4", S(10.25), S(1.5), S(x), "out.mp4").ToList().ToList();

            tokens[tokens.IndexOf("-bsf:v") + 1].Should().Be($"noise=drop=gte((dts-startdts)*tb\\,{expected})");
            tokens[tokens.IndexOf("-ss") + 1].Should().Be("10.248");
            tokens[tokens.IndexOf("-t") + 1].Should().Be("1.502");
        }
        finally
        {
            CultureInfo.CurrentCulture = saved;
        }
    }

    // serves-spec: SPEC-001#I71 (boundary) - a negative seek or duration is clamped at 0; a blank path is refused.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void EndTrimSeek_ClampsBelowZero_AndRefusesABlankPath()
    {
        var tokens = SmartCutArgsBuilder.EndTrimSeek("src.mp4", S(-0.0004), S(-1), S(0), "out.mp4").ToList().ToList();
        tokens[tokens.IndexOf("-ss") + 1].Should().Be("0");
        tokens[tokens.IndexOf("-t") + 1].Should().Be("0");

        // A seek closer to 0 than the lead starts at 0, and -t covers what it starts early by.
        var nearZero = SmartCutArgsBuilder.EndTrimSeek("src.mp4", S(0.0005), S(1.5), null, "out.mp4").ToList().ToList();
        nearZero[nearZero.IndexOf("-ss") + 1].Should().Be("0");
        nearZero[nearZero.IndexOf("-t") + 1].Should().Be("1.5005");

        var noSource = () => SmartCutArgsBuilder.EndTrimSeek(" ", S(1), S(1), null, "out.mp4");
        var noOutput = () => SmartCutArgsBuilder.EndTrimSeek("src.mp4", S(1), S(1), null, "");
        noSource.Should().Throw<ArgumentException>();
        noOutput.Should().Throw<ArgumentException>();
    }

    // serves-spec: SPEC-001#I71 - T-280 review round 1: a keyframe at 2.0666669 s (a 100 ns timescale) written to the microsecond rounds UP
    // to 2.066667, the keyframe lands 1 tick before the seek, -copypriorss 0 drops it with its GOP and the file has no picture. The seek is
    // the keyframe floored to the microsecond, less 2 ms (under a frame interval; review round 2), and -t runs to the same end:
    // 2.064666 + 0.432334 = 2.497.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void EndTrimSeek_StartsTwoMillisecondsBeforeTheKeyframe_FlooredToTheMicrosecond_AndEndsWhereItWould()
    {
        var keyframe = TimeSpan.FromTicks(20_666_669);
        var end = S(2.497);

        var tokens = SmartCutArgsBuilder.EndTrimSeek("src.mp4", keyframe, end - keyframe, S(0.483334), "out.mp4").ToList().ToList();

        tokens[tokens.IndexOf("-ss") + 1].Should().Be("2.064666", "floor(2.0666669, 1 us) - 2 ms, never above the keyframe");
        tokens[tokens.IndexOf("-t") + 1].Should().Be("0.432334", "the end minus the seek point");
        tokens[tokens.IndexOf("-bsf:v") + 1].Should().EndWith("0.483334)", "X counts from the keyframe, the first packet copied: unchanged");
    }

    // ---- MediaProbe.GetEndTrimBoundAsync, on scripted ffprobe output --------------------------------------------------------------------

    /// <summary>A scripted video packet: presentation and decoding time as ffprobe prints them (null = absent), and the key flag.</summary>
    private readonly record struct Pk(string? Pts, string? Dts, bool Key = false);

    private static Pk K(string pts, string dts) => new(pts, dts, true);

    private static Pk P(string? pts, string? dts) => new(pts, dts);

    private static string Json(IEnumerable<Pk> packets) =>
        "{\"packets\":[" + string.Join(",", packets.Select(p => "{" + string.Join(",", new[]
        {
            p.Pts is null ? null : $"\"pts_time\":\"{p.Pts}\"",
            p.Dts is null ? null : $"\"dts_time\":\"{p.Dts}\"",
            $"\"flags\":\"{(p.Key ? "K__" : "___")}\"",
        }.Where(x => x is not null)) + "}")) + "]}";

    /// <summary>
    /// Answers each <c>-read_intervals FROM%+#COUNT</c> with the first COUNT packets of the list the script gives for FROM (null = ffprobe
    /// fails), and records every interval asked.
    /// </summary>
    private sealed class ScriptedReads : IFfprobeRunner
    {
        private readonly Func<string, IReadOnlyList<Pk>?> _packets;

        public ScriptedReads(Func<string, IReadOnlyList<Pk>?> packets) => _packets = packets;

        public List<string> Intervals { get; } = new();

        public List<IReadOnlyList<string>> Calls { get; } = new();

        public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
        {
            var tokens = args.ToList();
            Calls.Add(tokens);
            var interval = tokens[tokens.ToList().IndexOf("-read_intervals") + 1];
            Intervals.Add(interval);
            var from = interval[..interval.IndexOf('%')];
            var count = int.Parse(interval[(interval.IndexOf('#') + 1)..], CultureInfo.InvariantCulture);
            var packets = _packets(from) ?? throw new FfprobeException(1, new[] { "boom" });
            return Task.FromResult(Json(packets.Take(count)));
        }
    }

    /// <summary>The burst file's GOP at 10.0 s (measured: its keyframe decodes at 0.933 s, the next burst's at 10.933 s), shortened.</summary>
    private static readonly IReadOnlyList<Pk> BurstGop = new[]
    {
        K("10.000000", "0.933333"), P("10.033333", "0.966667"), P("10.166667", "10.000000"), P("10.100000", "10.033333"),
        P("10.966667", "10.866667"), P("10.933333", "10.900000"), K("20.000000", "10.933333"), P("20.133333", "10.966667"),
    };

    private async Task<(EndTrimBound? Bound, ScriptedReads Reads)> BoundAsync(
        Func<string, IReadOnlyList<Pk>?> script, double keyframe, double lastKeyframe, double end)
    {
        var reads = new ScriptedReads(script);
        var bound = await new MediaProbe(reads).GetEndTrimBoundAsync(Placeholder("clip.mp4"), S(keyframe), S(lastKeyframe), S(end));
        return (bound, reads);
    }

    // serves-spec: SPEC-004 / SPEC-001#I75 - the burst cut: the stop is the next burst's keyframe (shown at 20.0 s, after the end, though
    // decoded at 10.933 s, before it), and X is midway between 10.900 and 10.933 s, counted from the keyframe's 0.933 s: 9.983 s. Two reads:
    // the first packet a seek to the keyframe lands on, then the last keyframe's GOP.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Bound_OfTheBurstCut_IsMidwayBeforeTheNextBurstsKeyframe()
    {
        var (bound, reads) = await BoundAsync(from => BurstGop, 10, 10, 11.5);

        bound.Should().NotBeNull();
        bound!.DropFrom.Should().Be(TimeSpan.FromTicks(99_833_335), "(10.900000 + 10.933333) / 2 - 0.933333");
        reads.Intervals.Should().Equal("10%+#1", "10%+#" + MediaProbe.EndTrimPacketsWhenUnknown);
        reads.Calls.Should().OnlyContain(c => c.Contains("-select_streams") && c.Contains("v:0") && c.Contains("packet=pts_time,dts_time,flags"));
    }

    // serves-spec: SPEC-004 - an end exactly at a packet's decoding time: that packet is the stop (>=, not >).
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Bound_WithTheEndExactlyAtAPacketsDecodingTime_StopsAtThatPacket()
    {
        var gop = new[]
        {
            K("4.000000", "3.933333"), P("4.133333", "3.966667"), P("4.066667", "4.000000"), P("4.033333", "4.033333"),
            P("4.100000", "4.066667"), P("4.266667", "4.100000"),
        };

        var (bound, _) = await BoundAsync(_ => gop, 4, 4, 4.066667);

        bound!.DropFrom.Should().Be(TimeSpan.FromTicks(1_166_670), "(4.033333 + 4.066667) / 2 - 3.933333: the packet decoded at 4.066667 s is dropped");
    }

    // serves-spec: SPEC-004 - a keyframe shown exactly at the end is the stop ("at or after"), though it decodes before the end.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Bound_WithAKeyframeShownExactlyAtTheEnd_StopsAtThatKeyframe()
    {
        var gop = new[]
        {
            K("4.000000", "3.933333"), P("4.966667", "4.866667"), P("4.933333", "4.900000"), K("5.000000", "4.933333"),
            P("5.033333", "4.966667"), P("5.066667", "5.000000"),
        };

        var (bound, _) = await BoundAsync(_ => gop, 4, 4, 5.0);

        bound!.DropFrom.Should().Be(TimeSpan.FromTicks(9_833_335), "(4.900000 + 4.933333) / 2 - 3.933333: the keyframe at 5.0 s is the stop");
    }

    // serves-spec: SPEC-004 - an I-frame shown BEFORE the end that the keyframe list lacks is not a stop: the walk goes on to the real stop
    // (kills "a stop at any later keyframe", which the engine alone cannot, since it asks from the last keyframe of its list).
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Bound_WalksPastAKeyframeShownBeforeTheEnd_ToTheRealStop()
    {
        var gop = new[]
        {
            K("10.000000", "0.933333"), P("10.033333", "0.966667"), K("10.500000", "10.400000"), P("10.533333", "10.433333"),
            P("10.900000", "10.866667"), K("20.000000", "10.900000"), P("20.033333", "10.933333"),
        };

        var (bound, _) = await BoundAsync(_ => gop, 10, 10, 11.5);

        bound!.DropFrom.Should().Be(TimeSpan.FromTicks(99_500_005), "(10.866667 + 10.900000) / 2 - 0.933333: the keyframe at 10.5 s is shown before the end");
    }

    // serves-spec: SPEC-004 - the midpoint, to the tick: two decoding times 3 µs apart (the closest the 6-decimal latch can split) give X
    // 1.5 µs above the last kept packet's.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Bound_IsTheMidpoint_ToTheTick()
    {
        var gop = new[] { K("4.000000", "4.000000"), P("4.033333", "4.033333"), K("5.000000", "4.033336") };

        var (bound, _) = await BoundAsync(_ => gop, 4, 4, 4.5);

        bound!.DropFrom.Should().Be(TimeSpan.FromTicks(333_345), "(4.033333 + 4.033336) / 2 - 4.000000");
    }

    // serves-spec: SPEC-004 - a stop whose decoding time is not more than 2 µs above the last kept packet's cannot be split by a 6-decimal X:
    // no answer (the concat stays), rather than a latch that drops the last kept frame.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("4.033333")]
    [InlineData("4.033335")]
    public async Task Bound_WhoseStopDoesNotRiseByMoreThan2Microseconds_IsNoAnswer(string stopDts)
    {
        var gop = new[] { K("4.000000", "4.000000"), P("4.033333", "4.033333"), K("5.000000", stopDts) };

        var (bound, _) = await BoundAsync(_ => gop, 4, 4, 4.5);

        bound.Should().BeNull();
    }

    // serves-spec: SPEC-004 - a packet with no decoding time takes its presentation time; one with neither time makes the answer null.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Bound_TakesAMissingDecodingTimeFromThePresentationTime_AndNeitherTimeIsNoAnswer()
    {
        var withoutDts = new[] { K("4.000000", "4.000000"), P("4.033333", null), P("4.066667", "4.066667") };
        var (bound, _) = await BoundAsync(_ => withoutDts, 4, 4, 4.05);
        bound!.DropFrom.Should().Be(S(0.05), "(4.033333 + 4.066667) / 2 - 4.000000: the packet with no dts decodes at its pts");

        var withNeither = new[] { K("4.000000", "4.000000"), P(null, null), P("4.066667", "4.066667") };
        (await BoundAsync(_ => withNeither, 4, 4, 4.05)).Bound.Should().BeNull();
    }

    // serves-spec: SPEC-004 - the file ends before any stop (the read holds fewer packets than it asked for): DropFrom null, nothing to drop.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Bound_WhenTheFileEndsBeforeAnyStop_HasNoDropFrom()
    {
        var gop = new[] { K("9.000000", "8.933333"), P("9.066667", "8.966667"), P("9.033333", "9.000000"), P("9.966667", "9.900000") };

        var (bound, _) = await BoundAsync(_ => gop, 9, 9, 9.95);

        bound.Should().Be(new EndTrimBound(null));
    }

    // serves-spec: SPEC-004 - the first read must land on the keyframe asked, at its time, and be a keyframe; otherwise no answer.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("8.000000", true)]
    [InlineData("10.003000", true)]
    [InlineData("10.000000", false)]
    public async Task Bound_WhoseFirstReadIsNotTheKeyframe_IsNoAnswer(string landedPts, bool key)
    {
        var (bound, reads) = await BoundAsync(from => from == "10" ? new[] { new Pk(landedPts, "0.933333", key) } : BurstGop, 10, 10, 11.5);

        bound.Should().BeNull();
        reads.Intervals.Should().ContainSingle("the GOP is not read once the landing is wrong");
    }

    // serves-spec: SPEC-004 - the second read starts at the LAST keyframe before the end, not at the cut's keyframe, and may land on an earlier
    // keyframe of the cut (the T-237 file class): it walks on from there, to the same answer. One that lands after the last keyframe is no answer.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Bound_ReadsFromTheLastKeyframe_AndALandingOnAnEarlierKeyframeOfTheCutGivesTheSameAnswer()
    {
        static IReadOnlyList<Pk> Gop(double from) =>
            Enumerable.Range(0, (int)Math.Round((10.0 - from) * 25) + 1)
                .Select(i => from + (i / 25d))
                .Select(t => new Pk(t.ToString("0.000000", CultureInfo.InvariantCulture), t.ToString("0.000000", CultureInfo.InvariantCulture), Math.Abs(t - Math.Round(t / 2) * 2) < 1e-9))
                .ToList();

        IReadOnlyList<Pk> LandsOn(string from, double landing) => from == "4" ? new[] { K("4.000000", "4.000000") } : Gop(landing);

        var (onIt, reads) = await BoundAsync(from => LandsOn(from, 8.0), 4, 8, 9.1);
        var (earlier, _) = await BoundAsync(from => LandsOn(from, 6.0), 4, 8, 9.1);
        var (later, _) = await BoundAsync(from => LandsOn(from, 10.0), 4, 8, 9.1);

        reads.Intervals.Should().HaveCount(2);
        reads.Intervals[0].Should().Be("4%+#1");
        reads.Intervals[1].Should().StartWith("8%+#", "the GOP is read from the last keyframe before the end, not from the cut's");
        onIt!.DropFrom!.Value.Should().BeCloseTo(TimeSpan.FromTicks(51_000_000), TimeSpan.FromTicks(2), "(9.08 + 9.12) / 2 - 4.00");
        earlier.Should().Be(onIt);
        later.Should().BeNull("a landing after the last keyframe could skip the stop");

        // A landing on a keyframe after the last one of the list but shown before the end (an I-frame the list lacks): the list and the
        // file disagree, so no answer either, though the walk from there would find a stop.
        IReadOnlyList<Pk> FromAnUnlistedKeyframe(string from) => from == "4"
            ? new[] { K("4.000000", "4.000000") }
            : new[] { K("8.520000", "8.520000"), P("8.560000", "8.560000"), P("9.080000", "9.080000"), P("9.120000", "9.120000") };
        (await BoundAsync(FromAnUnlistedKeyframe, 4, 8, 9.1)).Bound.Should().BeNull("the read landed after the last keyframe of the list");
    }

    // serves-spec: SPEC-004 - T-280 review round 1 (L): the first read lands right on K, but the read from the last keyframe starts on a packet
    // that is not a keyframe: no answer. (Deleting that check left every other row green.)
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Bound_WhoseSecondReadDoesNotStartOnAKeyframe_IsNoAnswer()
    {
        IReadOnlyList<Pk> Script(string from) => from == "4"
            ? new[] { K("4.000000", "4.000000") }
            : new[] { P("8.000000", "8.000000"), P("8.040000", "8.040000"), P("9.080000", "9.080000"), P("9.120000", "9.120000") };

        var (bound, reads) = await BoundAsync(Script, 4, 8, 9.1);

        bound.Should().BeNull("the read from the last keyframe did not start on one");
        reads.Intervals.Should().HaveCount(2, "both reads were made: the first landed on K");
    }

    // serves-spec: SPEC-004 - a read that ends at its count before the stop is read again with twice the count.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Bound_ReadsAgainWithTwiceTheCount_WhenTheStopIsNotInTheFirstRead()
    {
        var gop = new List<Pk> { K("10.000000", "9.900000") };
        gop.AddRange(Enumerable.Range(1, 799).Select(i => P(F(10 + (i * 0.001)), F(9.9 + (i * 0.001)))));

        var (bound, reads) = await BoundAsync(_ => gop, 10, 10, 10.55);

        reads.Intervals.Should().Equal("10%+#1", "10%+#512", "10%+#1024");
        bound!.DropFrom!.Value.Should().BeCloseTo(TimeSpan.FromTicks(6_495_000), TimeSpan.FromTicks(2), "(10.549 + 10.550) / 2 - 9.900: the stop is the packet decoded at 10.550 s, the 651st");
    }

    // serves-spec: SPEC-004 - more than 16,384 packets read without reaching the stop: no answer (the concat stays), and no read past the cap.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Bound_WhoseStopIsBeyond16384Packets_IsNoAnswer()
    {
        var gop = new List<Pk> { K("10.000000", "9.900000") };
        gop.AddRange(Enumerable.Range(1, 19_999).Select(i => P(F(10 + (i * 0.0001)), F(9.9 + (i * 0.0001)))));

        var (bound, reads) = await BoundAsync(_ => gop, 10, 10, 12.5);

        bound.Should().BeNull();
        reads.Intervals.Skip(1).Should().Equal("10%+#512", "10%+#1024", "10%+#2048", "10%+#4096", "10%+#8192", "10%+#16384");
    }

    // serves-spec: SPEC-004 - a failed ffprobe run, output that is not JSON, a missing file and impossible times are no answer, never an
    // error; a cancellation is not swallowed.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Bound_ThatCannotBeSaid_IsNull_AndACancellationPropagates()
    {
        (await BoundAsync(_ => null, 10, 10, 11.5)).Bound.Should().BeNull("ffprobe failed");
        (await BoundAsync(_ => BurstGop, 10, 10, 10)).Bound.Should().BeNull("an end not after the last keyframe");
        (await BoundAsync(_ => BurstGop, 10, 9, 11.5)).Bound.Should().BeNull("a last keyframe before the keyframe");
        (await BoundAsync(_ => BurstGop, -0.5, 10, 11.5)).Bound.Should().BeNull("a negative keyframe");

        var garbage = new MediaProbe(new FakeFfprobeRunner("not json"));
        (await garbage.GetEndTrimBoundAsync(Placeholder("g.mp4"), S(10), S(10), S(11.5))).Should().BeNull();
        (await new MediaProbe(new ScriptedReads(_ => BurstGop)).GetEndTrimBoundAsync(Path.Combine(_dir, "missing.mp4"), S(10), S(10), S(11.5)))
            .Should().BeNull();

        var cancelled = new MediaProbe(new OperationCancelledFfprobeRunner());
        var act = () => cancelled.GetEndTrimBoundAsync(Placeholder("c.mp4"), S(10), S(10), S(11.5));
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // serves-spec: SPEC-004 - the bound's landing tolerance is the seek aim's (SeekAim.LandingTolerance).
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void Bound_LandingTolerance_IsTheSeekAims()
    {
        MediaProbe.EndTrimLandingTolerance.Should().Be(SeekAim.LandingTolerance);
    }

    private static string F(double seconds) => seconds.ToString("0.000000", CultureInfo.InvariantCulture);

    // ---- SmartCutEngine: the route ---------------------------------------------------------------------------------------------------

    private static readonly IReadOnlyList<TimeSpan> Grid2s = Enumerable.Range(0, 31).Select(i => S(i * 2)).ToList();

    private static MediaInfo Info(string container = MovName, int videoStreams = 1, double formatStart = 0) =>
        new(
            S(60),
            container,
            Enumerable.Range(0, videoStreams).Select(i => new StreamInfo(i, "h264", "video", 1920, 1080, "yuv420p", null, null, "1/30")).ToList(),
            new[] { new StreamInfo(videoStreams, "aac", "audio", null, null, null, 48000, 2, "1/48000") },
            S(formatStart));

    /// <summary>Every aim lands on the keyframe at or before it (a constant-frame-rate file): the aim at a keyframe is OnKeyframe.</summary>
    private static TimeSpan? OnTheGrid(TimeSpan aim) => S(Math.Floor(aim.TotalSeconds / 2) * 2);

    private async Task<(RecordingTimingRunner Runner, ListCapturingRunner Lists, SmartCutResult Result, LandingInfoProbe Probe)> CutAsync(
        LandingInfoProbe probe, double start, double end, string extension = ".mp4", bool captureLists = false)
    {
        var input = Placeholder("clip" + extension);
        var timing = new RecordingTimingRunner();
        var lists = new ListCapturingRunner();
        var result = await new SmartCutEngine(captureLists ? lists : timing, probe)
            .CutAsync(input, S(start), S(end), Path.Combine(_dir, "out", "cut" + extension));
        return (timing, lists, result, probe);
    }

    // serves-spec: SPEC-001#I71 / I75 - an MP4 whose aim at the keyframe lands on it, and a probe that answers the bound: ONE run, the input seek
    // (-ss the keyframe, -t the end minus it, X), asked with the last keyframe before the end (8 s, not the cut's 4 s); no list; the result
    // and the progress total as before.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task EndTrim_OnAnMp4ThatLandsOnItsKeyframe_IsTheSeek_AskedFromTheLastKeyframeBeforeTheEnd()
    {
        var probe = new LandingInfoProbe(Info(), Grid2s, OnTheGrid, _ => new EndTrimBound(S(5)));

        var (runner, _, result, _) = await CutAsync(probe, 4, 9.1);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        result.OutputPath.Should().Be(Path.Combine(_dir, "out", "cut.mp4"));
        result.Strategy.Should().Be(SmartCutStrategy.PureCopy);
        result.EffectiveStart.Should().Be(S(4));
        result.EndSnapped.Should().BeFalse();
        result.ReencodedDuration.Should().Be(TimeSpan.Zero);
        probe.BoundAsked.Should().Equal((S(4), S(8), S(9.1)));
        runner.Runs.Should().ContainSingle();
        var (tokens, total) = runner.Runs.Single();
        total.Should().Be(S(5.1), "the progress total is the end minus the keyframe");
        tokens.Should().NotContain("concat");
        tokens.Take(tokens.Count - 1).Should().Equal(
            "-hide_banner", "-nostdin", "-y", "-ss", "3.998", "-i", Path.Combine(_dir, "clip.mp4"), "-map", "0", "-c", "copy",
            "-copypriorss", "0", "-t", "5.102", "-bsf:v", "noise=drop=gte((dts-startdts)*tb\\,5.000000)");
        Path.GetFileName(Path.GetDirectoryName(tokens[^1])!).Should().StartWith(".vsj-smartcut-", "the run writes into the temp folder");
        File.ReadAllText(result.OutputPath!).Should().Be("seg", "the run's file is moved into place");
        Directory.GetDirectories(Path.Combine(_dir, "out"), ".vsj-smartcut-*").Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I71 - a bound with no DropFrom (the file ends first): the seek with no -bsf:v. A QuickTime file takes the route too.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task EndTrim_WithNoDropFrom_IsTheSeekWithoutTheFilter_AndAQuickTimeFileTakesTheRouteToo()
    {
        var probe = new LandingInfoProbe(Info(), Grid2s, OnTheGrid, _ => new EndTrimBound(null));

        var (runner, _, result, _) = await CutAsync(probe, 58, 59.5, ".mov");

        result.FellBack.Should().BeFalse(result.FallbackReason);
        runner.Runs.Single().Tokens.Should().NotContain("-bsf:v").And.Contain("-copypriorss").And.NotContain("concat");
        probe.BoundAsked.Should().Equal((S(58), S(58), S(59.5)));
    }

    // serves-spec: SPEC-001#I71 / I16 - -ss is the keyframe minus the format start (within the gate's 1 ms).
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task EndTrim_SeeksTheKeyframeMinusTheFormatStart()
    {
        var probe = new LandingInfoProbe(Info(formatStart: 0.0005), Grid2s, OnTheGrid, _ => new EndTrimBound(S(1)));

        var (runner, _, _, _) = await CutAsync(probe, 4, 5.5);

        var tokens = runner.Runs.Single().Tokens;
        tokens[tokens.ToList().IndexOf("-ss") + 1].Should().Be("3.9975", "4 s less the format start, less the 2 ms lead");
        tokens[tokens.ToList().IndexOf("-t") + 1].Should().Be("1.502");
    }

    // serves-spec: SPEC-001#I71 (boundary) - the file's first keyframe: no aim is asked (T-237), the bound is, and its own first read confirms
    // the landing; the seek starts at 0.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task EndTrim_FromTheFirstKeyframe_AsksTheBoundButNoAim()
    {
        var probe = new LandingInfoProbe(Info(), Grid2s, _ => S(99), _ => new EndTrimBound(S(1.25)));

        var (runner, _, result, _) = await CutAsync(probe, 0, 1.5);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        probe.Asked.Should().BeEmpty("no aim is asked for the first keyframe");
        probe.BoundAsked.Should().Equal((S(0), S(0), S(1.5)));
        runner.Runs.Single().Tokens.Should().ContainInOrder("-ss", "0", "-i", "-t", "1.5");
    }

    /// <summary>The landing of a file whose seek to 8 s lands on 6 s for every aim before 8.1 s (T-237's random-drop class): the aim moves to 8.15.</summary>
    private static TimeSpan? EarlyAt8(TimeSpan aim) =>
        aim >= S(8) && aim < S(8.1) ? S(6) : OnTheGrid(aim);

    // serves-spec: SPEC-001#I75 - every case off the route keeps today's concat list, byte for byte, and never asks the bound when it cannot
    // be used: an aim T-237 moved later (8.15 s for the keyframe at 8 s), a landing the probe could not verify, two video streams, an FLV.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("moved", ".mp4", 8.15)]
    [InlineData("unverified", ".mp4", 8.0)]
    [InlineData("twoVideoStreams", ".mp4", 8.0)]
    [InlineData("flv", ".flv", 8.0)]
    public async Task EndTrim_OffTheRoute_KeepsTheConcatList_AndAsksNoBound(string why, string extension, double inpoint)
    {
        Func<TimeSpan, TimeSpan?> landing = why switch
        {
            "moved" => EarlyAt8,
            "unverified" => _ => null,
            _ => OnTheGrid,
        };
        var info = why switch
        {
            "twoVideoStreams" => Info(videoStreams: 2),
            "flv" => Info("flv"),
            _ => Info(),
        };
        var probe = new LandingInfoProbe(info, Grid2s, landing, _ => new EndTrimBound(S(1)));

        var (_, lists, result, _) = await CutAsync(probe, 8, 9.5, extension, captureLists: true);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        result.EffectiveStart.Should().Be(S(8));
        probe.BoundAsked.Should().BeEmpty();
        lists.Lists.Should().ContainSingle().Which.Should().Be(
            SmartCutArgsBuilder.RenderEndTrimList(Path.Combine(_dir, "clip" + extension), S(inpoint), null));
        var command = lists.Commands.Single();
        command.Should().Equal(SmartCutArgsBuilder.EndTrimConcat(command[command.ToList().IndexOf("-i") + 1], S(9.5 - inpoint), command[^1]).ToList(), "the concat command");
    }

    // serves-spec: SPEC-001#I75 - a probe that answers no bound (it cannot say), or throws, keeps today's concat list byte for byte; a
    // cancellation from it is not swallowed.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndTrim_WhenTheBoundCannotBeSaid_KeepsTheConcatList(bool throws)
    {
        var probe = new LandingInfoProbe(Info(), Grid2s, OnTheGrid, _ => throws ? throw new InvalidOperationException("boom") : (EndTrimBound?)null);

        var (_, lists, result, _) = await CutAsync(probe, 4, 9.1, captureLists: true);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        probe.BoundAsked.Should().ContainSingle();
        lists.Lists.Should().ContainSingle().Which.Should().Be(SmartCutArgsBuilder.RenderEndTrimList(Path.Combine(_dir, "clip.mp4"), S(4), null));

        var cancelling = new LandingInfoProbe(Info(), Grid2s, OnTheGrid, _ => throw new OperationCanceledException());
        var act = () => CutAsync(cancelling, 4, 9.1);
        await act.Should().ThrowAsync<OperationCanceledException>();
        Directory.GetDirectories(Path.Combine(_dir, "out"), ".vsj-smartcut-*").Should().BeEmpty("the temp folder is swept");
    }

    /// <summary>A runner that writes a partial output, then fails (exit 1) or is cancelled.</summary>
    private sealed class BrokenRunner : IFfmpegRunner
    {
        private readonly bool _cancel;

        public BrokenRunner(bool cancel) => _cancel = cancel;

        public Task<FfmpegResult> RunAsync(FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            File.WriteAllText(args.ToList()[^1], "half");
            progress?.Report(0.5);
            if (_cancel)
            {
                throw new OperationCanceledException();
            }

            return Task.FromResult(new FfmpegResult(1, new[] { "Invalid data found when processing input" }));
        }
    }

    // serves-spec: SPEC-001#I47 / I71 - the seek run exits non-zero: the same SplitException as the concat's, the temp folder swept and an
    // existing destination untouched; cancelled: the temp folder swept and nothing moved into place. 1.0 is never reported.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EndTrim_WhoseSeekRunFailsOrIsCancelled_LeavesTheDestinationAndNoTempFolder(bool cancel)
    {
        var probe = new LandingInfoProbe(Info(), Grid2s, OnTheGrid, _ => new EndTrimBound(S(5)));
        var input = Placeholder("clip.mp4");
        var outDir = Path.Combine(_dir, "out");
        Directory.CreateDirectory(outDir);
        var dest = Path.Combine(outDir, "cut.mp4");
        File.WriteAllText(dest, "the user's earlier file");
        var reported = new List<double>();

        var act = () => new SmartCutEngine(new BrokenRunner(cancel), probe)
            .CutAsync(input, S(4), S(9.1), dest, new SyncProgress(reported.Add));

        if (cancel)
        {
            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            (await act.Should().ThrowAsync<SplitException>()).Which.Message.Should().Be("Exact cut failed while cutting the end of 'clip.mp4'.");
        }

        File.ReadAllText(dest).Should().Be("the user's earlier file");
        Directory.GetDirectories(outDir, ".vsj-smartcut-*").Should().BeEmpty();
        reported.Should().NotContain(1d);
    }

    /// <summary>
    /// The production probe's three questions over a fixed source (T-280 review round 1's guard): where a seek lands (on the 2 s grid), the
    /// bound (5 s), and, for the run's output (a path in the engine's temp folder), the answers each row scripts.
    /// </summary>
    private sealed class RouteProbe : IMediaProbe, IVideoFrameProbe, ISeekLandingProbe
    {
        public Task<KeyframeEdge?> GetKeyframeEdgeAsync(string path, TimeSpan keyframe, CancellationToken ct = default) =>
            Task.FromResult<KeyframeEdge?>(null);

        public Task<bool?> SoundReachesBackAsync(string path, TimeSpan aim, TimeSpan time, CancellationToken ct = default) =>
            Task.FromResult<bool?>(null);

        private readonly FixedInfoProbe _source = new(Info(), Grid2s);
        private readonly ProbeResult _output;
        private readonly IReadOnlyList<TimeSpan>? _outputFrames;

        public RouteProbe(ProbeResult output, IReadOnlyList<TimeSpan>? outputFrames)
        {
            _output = output;
            _outputFrames = outputFrames;
        }

        private static bool IsOutput(string path) => path.Contains(".vsj-smartcut-", StringComparison.Ordinal);

        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) =>
            IsOutput(path) ? Task.FromResult(_output) : _source.ProbeAsync(path, ct);

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) => _source.GetKeyframesAsync(path, ct);

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) => _source.SnapToNearestKeyframe(keyframes, requested);

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => _source.AverageGop(keyframes);

        public Task<TimeSpan?> FirstVideoFrameAtOrAfterAsync(string path, TimeSpan time, CancellationToken ct = default) => Task.FromResult<TimeSpan?>(null);

        public Task<IReadOnlyList<TimeSpan>?> GetVideoFrameTimesAsync(string path, TimeSpan from, TimeSpan to, CancellationToken ct = default) =>
            Task.FromResult(IsOutput(path) ? _outputFrames : null);

        public Task<bool?> IsIdrKeyframeAsync(string path, TimeSpan keyframeTime, CancellationToken ct = default) => Task.FromResult<bool?>(null);

        public Task<TimeSpan?> GetSeekLandingAsync(string path, TimeSpan aim, CancellationToken ct = default) => Task.FromResult(OnTheGrid(aim));

        public Task<EndTrimBound?> GetEndTrimBoundAsync(string path, TimeSpan keyframe, TimeSpan lastKeyframe, TimeSpan end, CancellationToken ct = default) =>
            Task.FromResult<EndTrimBound?>(new EndTrimBound(S(5)));
    }

    /// <summary>A runner that tags what each run wrote ("seek-output" or "concat-output") and keeps the concat list it read.</summary>
    private sealed class TaggingRunner : IFfmpegRunner
    {
        public List<IReadOnlyList<string>> Commands { get; } = new();

        public List<string> Lists { get; } = new();

        public Task<FfmpegResult> RunAsync(FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            var tokens = args.ToList().ToList();
            Commands.Add(tokens);
            var concat = tokens.Contains("concat");
            if (concat)
            {
                Lists.Add(File.ReadAllText(tokens[tokens.IndexOf("-i") + 1]));
            }

            File.WriteAllText(tokens[^1], concat ? "concat-output" : "seek-output");
            return Task.FromResult(new FfmpegResult(0, Array.Empty<string>()));
        }
    }

    private static MediaInfo AudioOnly() =>
        new(S(1.5), MovName, Array.Empty<StreamInfo>(), new[] { new StreamInfo(0, "aac", "audio", null, null, null, 44100, 1, "1/44100") });

    // serves-spec: SPEC-001#I71 / I47 - T-280 review round 1 (C): a seek run that exits 0 but wrote no picture (no file the probe can read, no
    // video stream, or a video stream with no packet) is never moved into place: it is swept and the cut is today's concat, list and all,
    // with no warning, like any cut off the route. A run whose output has a picture is moved as it is; frames the probe cannot read are
    // not called missing (the stream is there).
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("no streams", false)]
    [InlineData("no video stream", false)]
    [InlineData("no video packet", false)]
    [InlineData("a picture", true)]
    [InlineData("frames cannot be read", true)]
    public async Task EndTrim_WhoseSeekWroteNoPicture_IsNotMovedIntoPlace_AndTheCutIsTheConcat(string output, bool kept)
    {
        var probe = output switch
        {
            "no streams" => new RouteProbe(ProbeResult.Failure("No media streams found"), null),
            "no video stream" => new RouteProbe(ProbeResult.Success(AudioOnly()), null),
            "no video packet" => new RouteProbe(ProbeResult.Success(Info()), Array.Empty<TimeSpan>()),
            "a picture" => new RouteProbe(ProbeResult.Success(Info()), new[] { S(0.001) }),
            _ => new RouteProbe(ProbeResult.Success(Info()), null),
        };
        var input = Placeholder("clip.mp4");
        var dest = Path.Combine(_dir, "out", "cut.mp4");
        var runner = new TaggingRunner();

        var result = await new SmartCutEngine(runner, probe).CutAsync(input, S(4), S(9.1), dest);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        result.OutputPath.Should().Be(dest);
        result.EffectiveStart.Should().Be(S(4));
        result.EndSnapped.Should().BeFalse();
        runner.Commands[0].Should().Contain("-copypriorss", "the seek ran first");
        if (kept)
        {
            runner.Commands.Should().ContainSingle();
            File.ReadAllText(dest).Should().Be("seek-output");
        }
        else
        {
            runner.Commands.Should().HaveCount(2, "the seek, then today's concat");
            runner.Lists.Should().ContainSingle().Which.Should().Be(SmartCutArgsBuilder.RenderEndTrimList(input, S(4), null));
            File.ReadAllText(dest).Should().Be("concat-output", "the seek's file was never moved into place");
        }

        Directory.GetDirectories(Path.Combine(_dir, "out"), ".vsj-smartcut-*").Should().BeEmpty("the temp folder is swept");
    }

    /// <summary>An <see cref="IProgress{T}"/> that reports on the caller's thread (no synchronization context to post to).</summary>
    private sealed class SyncProgress : IProgress<double>
    {
        private readonly Action<double> _report;

        public SyncProgress(Action<double> report) => _report = report;

        public void Report(double value) => _report(value);
    }

    // serves-spec: SPEC-001#I69 - the seek's one run owns the row's fraction: it reports into [0, 1) and 1.0 comes once, after the move.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task EndTrim_TheSeekRun_ReportsTheWholeRow_AndOneAtTheEnd()
    {
        var probe = new LandingInfoProbe(Info(), Grid2s, OnTheGrid, _ => new EndTrimBound(S(5)));
        var reported = new List<double>();

        await new SmartCutEngine(new RecordingTimingRunner(0.25, 0.5, 1.0), probe)
            .CutAsync(Placeholder("clip.mp4"), S(4), S(9.1), Path.Combine(_dir, "out", "cut.mp4"), new SyncProgress(reported.Add));

        reported.Should().Equal(0.25, 0.5, SmartCutEngine.MaxRunProgress, 1d);
    }
}
