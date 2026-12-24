using System.Globalization;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-280's regression matrix (SPEC-001 I71 / I75, Detail 5), real ffmpeg. Every end trim of the end-trim tests' sources, and one end inside
/// the GOP of EVERY keyframe of each (60 % of the way to the next keyframe, or to the end of the file), plus one end two GOPs on, is cut by
/// the engine and by today's code, built here from the unchanged parts (<see cref="SmartCutArgsBuilder.RenderEndTrimList"/> read by
/// <see cref="SmartCutArgsBuilder.EndTrimConcat"/>, its inpoint the aim T-237 resolves, as <c>ResolveEndTrimInpointAsync</c> always did):
/// <list type="bullet">
/// <item>An end trim the engine still cuts with the concat (an aim T-237 moved later, an <c>Unverified</c> landing, an AVI) is the
/// reference byte for byte.</item>
/// <item>One it cuts with the seek: its decoded frames are the reference's less any GOP that starts at or after E (which it never holds),
/// or, where the concat was cut short by the sound reaching E first, the reference's frames less those GOPs come first in its own and it
/// meets the oracle; its sound (shown and stored) and its length are no further from the oracle than the reference's.</item>
/// </list>
/// Each row writes how many ends differ from the reference, and why.
/// </summary>
public sealed class EndTrimRouteRegressionTests : IClassFixture<LosslessBoundaryFixtures>, IDisposable
{
    private readonly LosslessBoundaryFixtures _fx;
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public EndTrimRouteRegressionTests(LosslessBoundaryFixtures fx, ITestOutputHelper output)
    {
        _fx = fx;
        _output = output;
        _dir = Path.Combine(fx.Dir, "t280-matrix-" + Guid.NewGuid().ToString("N"));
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

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    /// <summary>The end trims the existing real-ffmpeg tests cut, by source shape (SmartCutEndTrimIntegrationTests, the Vfr end trims of LosslessBoundaryIntegrationTests).</summary>
    private static readonly IReadOnlyDictionary<string, (double K, double E)[]> Listed = new Dictionary<string, (double, double)[]>
    {
        ["g50"] = new[] { (0.0, 7.1), (4.0, 9.1), (2.0, 11.3) },
        ["g50bf0"] = new[] { (4.0, 9.1) },
        ["vfr"] = new[] { (5.0, 11.3) },
        ["vfrrandom"] = new[] { (5.233008, 11.0), (7.699674, 14.0), (5.233008, 5.6), (5.233008, 6.0) },
        ["vfrrandommov"] = new[] { (5.233008, 11.0) },
        ["vfr2x"] = new[] { (6.0, 14.2) },
        ["bframes"] = new[] { (3.0, 6.3), (3.0, 3.4), (4.0, 4.1167), (4.0, 4.3), (4.0, 4.5), (9.0, 9.95) },
        ["mov"] = new[] { (3.0, 6.5) },
        ["cfr25"] = new[] { (5.0, 5.3), (5.0, 6.2), (5.0, 6.3), (2.5, 2.6) },
        ["vfrburst"] = new[] { (8.0, 10.0), (8.0, 8.4), (20.0, 23.9) },
        ["burst300"] = new[] { (10.0, 10.2), (10.0, 10.5), (10.0, 10.8), (10.0, 11.5), (0.0, 11.5) },
        ["burst300mov"] = new[] { (10.0, 10.5), (10.0, 11.5) },
        ["opengop"] = new[] { (4.0, 5.95), (4.0, 5.85), (2.0, 7.9) },
        ["g50flv"] = new[] { (4.023, 9.1) }, // an FLV's times start 23 ms in
        // T-280 review round 1: the keyframes whose microsecond times round up (2.0666667 and 5.1666667 s at 100 ns).
        ["ts1e7"] = new[] { (2.066667, 2.497), (5.166667, 5.597) },
        ["ts1e7vo"] = new[] { (2.066667, 2.497), (5.166667, 5.597) },
    };

    /// <summary>A probe whose seek-landing question cannot say (T-237's <c>Unverified</c>), every other question answered by the real one.</summary>
    private sealed class UnverifiedLandingProbe : IMediaProbe, IVideoFrameProbe, ISeekLandingProbe
    {
        public Task<KeyframeEdge?> GetKeyframeEdgeAsync(string path, TimeSpan keyframe, CancellationToken ct = default) =>
            Task.FromResult<KeyframeEdge?>(null);

        public Task<bool?> SoundReachesBackAsync(string path, TimeSpan aim, TimeSpan time, CancellationToken ct = default) =>
            Task.FromResult<bool?>(null);

        private readonly MediaProbe _real;

        public UnverifiedLandingProbe(MediaProbe real) => _real = real;

        public int BoundAsked { get; private set; }

        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) => _real.ProbeAsync(path, ct);

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) => _real.GetKeyframesAsync(path, ct);

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) => _real.SnapToNearestKeyframe(keyframes, requested);

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => _real.AverageGop(keyframes);

        public Task<TimeSpan?> FirstVideoFrameAtOrAfterAsync(string path, TimeSpan time, CancellationToken ct = default) =>
            _real.FirstVideoFrameAtOrAfterAsync(path, time, ct);

        public Task<IReadOnlyList<TimeSpan>?> GetVideoFrameTimesAsync(string path, TimeSpan from, TimeSpan to, CancellationToken ct = default) =>
            _real.GetVideoFrameTimesAsync(path, from, to, ct);

        public Task<bool?> IsIdrKeyframeAsync(string path, TimeSpan keyframeTime, CancellationToken ct = default) =>
            _real.IsIdrKeyframeAsync(path, keyframeTime, ct);

        public Task<TimeSpan?> GetSeekLandingAsync(string path, TimeSpan aim, CancellationToken ct = default) => Task.FromResult<TimeSpan?>(null);

        public Task<EndTrimBound?> GetEndTrimBoundAsync(string path, TimeSpan keyframe, TimeSpan lastKeyframe, TimeSpan end, CancellationToken ct = default)
        {
            BoundAsked++;
            return _real.GetEndTrimBoundAsync(path, keyframe, lastKeyframe, end, ct);
        }
    }

    /// <summary>The ends of the matrix for one source: the listed ones, one inside every keyframe's GOP, and one two GOPs on from the second keyframe.</summary>
    private static IReadOnlyList<(double K, double E)> Ends(string shape, IReadOnlyList<TimeSpan> keyframes, TimeSpan fileEnd)
    {
        var ends = new List<(double, double)>(Listed.TryGetValue(shape, out var listed) ? listed : Array.Empty<(double, double)>());
        for (var i = 0; i < keyframes.Count; i++)
        {
            var next = i + 1 < keyframes.Count ? keyframes[i + 1] : fileEnd;
            var e = keyframes[i] + ((next - keyframes[i]) * 0.6);
            if (e - keyframes[i] > TimeSpan.FromMilliseconds(20) && next - e > TimeSpan.FromMilliseconds(20))
            {
                ends.Add((Math.Round(keyframes[i].TotalSeconds, 6), Math.Round(e.TotalSeconds, 3)));
            }
        }

        if (keyframes.Count > 4)
        {
            ends.Add((Math.Round(keyframes[1].TotalSeconds, 6), Math.Round((keyframes[3] + ((keyframes[4] - keyframes[3]) / 2)).TotalSeconds, 3)));
        }

        return ends.Distinct().ToList();
    }

    /// <summary>The inpoint today's code writes for an end trim from <paramref name="k"/> (T-237, ResolveEndTrimInpointAsync before T-280).</summary>
    private static async Task<TimeSpan> TodaysInpointAsync(ISeekLandingProbe landing, string src, MediaInfo info, IReadOnlyList<TimeSpan> keyframes, TimeSpan k, TimeSpan e)
    {
        if (!SplitArgsBuilder.IsMovContainer(info.Container) || k <= keyframes[0])
        {
            return k;
        }

        var after = k + TimeSpan.FromMilliseconds(1);
        var next = keyframes.FirstOrDefault(t => t > after);
        var upper = next > TimeSpan.Zero ? next : info.StartTime + info.Duration;
        return (await SeekAim.ChooseAsync(landing, src, k, e < upper ? e : upper, default)).Aim;
    }

    private enum Kind
    {
        FellBack,
        ByteIdentical,
        SameFrames,
        LessTheGopAtE,
        ConcatCutShort,
        Wrong,
    }

    // serves-spec: SPEC-001#I71 / I75 - Detail 5's regression matrix, one source at a time.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("g50", false)]
    [InlineData("g50bf0", false)]
    [InlineData("vfr", false)]
    [InlineData("vfrrandom", false)]
    [InlineData("vfrrandommov", false)]
    [InlineData("vfr2x", false)]
    [InlineData("bframes", false)]
    [InlineData("bframes", true)]
    [InlineData("mov", false)]
    [InlineData("cfr25", false)]
    [InlineData("vfrburst", false)]
    [InlineData("burst300", false)]
    [InlineData("burst300mov", false)]
    [InlineData("opengop", false)]
    [InlineData("g50flv", false)]
    [InlineData("ts1e7", false)]
    [InlineData("ts1e7vo", false)]
    public async Task EveryEndTrim_IsTodaysCut_OrItLessTheGopAtTheEnd_AndNoFurtherFromTheOracle(string shape, bool unverifiedLanding)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var real = new MediaProbe(new FfprobeRunner(Locator()));
        var unverified = unverifiedLanding ? new UnverifiedLandingProbe(real) : null;
        IMediaProbe probe = unverified is null ? real : unverified;
        var info = ((ProbeResult.ProbeSucceeded)await real.ProbeAsync(src)).Info;
        var keyframes = await real.GetKeyframesAsync(src);
        var source = await EndTrimOracle.ReadSourceAsync(src, _dir);
        var ends = Ends(shape, keyframes, info.StartTime + info.Duration);
        var gate = new SemaphoreSlim(4);

        var rows = await Task.WhenAll(ends.Select(async cut =>
        {
            await gate.WaitAsync();
            try
            {
                return await RowAsync(shape, src, info, keyframes, source, probe, real, cut.K, cut.E);
            }
            finally
            {
                gate.Release();
            }
        }));

        foreach (var row in rows.OrderBy(r => r.K).ThenBy(r => r.E))
        {
            _output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{shape} {row.K:0.######} -> {row.E:0.###}: {row.Kind} - {row.Why}"));
        }

        var counts = rows.GroupBy(r => r.Kind).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Count()}");
        _output.WriteLine($"{shape}{(unverifiedLanding ? " (Unverified landing)" : string.Empty)}: {rows.Length} ends: {string.Join(", ", counts)}");
        rows.Where(r => r.Kind == Kind.Wrong).Select(r => $"{r.K} -> {r.E}: {r.Why}").Should().BeEmpty();

        if (unverifiedLanding)
        {
            // An Unverified landing keeps the concat; a cut from the file's first keyframe asks no aim (T-237 never does there), so the
            // bound's own first read is what confirms the landing, and that cut takes the seek on any probe (the ticket's route).
            var first = keyframes[0].TotalSeconds;
            rows.Where(r => r.Kind != Kind.FellBack && Math.Abs(r.K - first) > 0.001).Should().OnlyContain(r => r.Kind == Kind.ByteIdentical);
            unverified!.BoundAsked.Should().Be(rows.Count(r => Math.Abs(r.K - first) <= 0.001), "the bound is asked only from the first keyframe");
        }

        if (shape is "g50flv" or "vfrrandom" && !unverifiedLanding)
        {
            rows.Should().Contain(r => r.Kind == Kind.ByteIdentical, "this source keeps the concat (an FLV; aims T-237 moved later)");
        }

        if (shape == "g50flv")
        {
            rows.Where(r => r.Kind != Kind.FellBack).Should().OnlyContain(r => r.Kind == Kind.ByteIdentical, "an FLV never takes the seek");
        }

        if (shape.StartsWith("ts1e7", StringComparison.Ordinal))
        {
            // T-280 review round 1: at 100 ns a keyframe whose microsecond time rounds up was dropped by -copypriorss 0 with its GOP, and the
            // file had no picture. Every cut the seek makes meets the oracle, those keyframes' among them.
            var seek = rows.Where(r => r.Kind is Kind.SameFrames or Kind.LessTheGopAtE or Kind.ConcatCutShort).ToList();
            seek.Should().OnlyContain(r => r.MeetsOracle == true, "every seek cut of a 10 MHz-timescale file meets the oracle");
            seek.Select(r => Math.Round(r.K, 3)).Should().Contain(new[] { 2.067, 5.167 }, "the keyframes that round up take the seek");
        }
    }

    private sealed record Row(double K, double E, Kind Kind, string Why, bool? MeetsOracle = null);

    private async Task<Row> RowAsync(
        string shape, string src, MediaInfo info, IReadOnlyList<TimeSpan> keyframes, EndTrimOracle.Source source, IMediaProbe probe, MediaProbe real,
        double k, double e)
    {
        var name = string.Create(CultureInfo.InvariantCulture, $"{shape}-{k:0.######}-{e:0.###}");
        var dest = Path.Combine(_dir, name + Path.GetExtension(src));
        var runner = new SmartCutJointTiming.RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept-" + name));
        var result = await new SmartCutEngine(runner, probe).CutAsync(src, S(k), S(e), dest);
        if (result.FellBack)
        {
            return new Row(k, e, Kind.FellBack, result.FallbackReason ?? string.Empty);
        }

        var reference = Path.Combine(_dir, name + "-reference" + Path.GetExtension(src));
        var inpoint = await TodaysInpointAsync(probe as ISeekLandingProbe ?? real, src, info, keyframes, S(k), S(e));
        var list = reference + ".txt";
        await File.WriteAllTextAsync(list, SmartCutArgsBuilder.RenderEndTrimList(src, inpoint, info.HasAudio ? null : S(e)));
        var made = await new FfmpegRunner(Locator()).RunAsync(info.HasAudio
            ? SmartCutArgsBuilder.EndTrimConcat(list, S(e) - inpoint, reference)
            : JoinArgsBuilder.ConcatCopy(list, reference));
        made.ExitCode.Should().Be(0, made.StdErrText);

        if (runner.ConcatLists.Count == 1)
        {
            var mineBytes = await File.ReadAllBytesAsync(dest);
            var theirBytes = await File.ReadAllBytesAsync(reference);
            var same = mineBytes.AsSpan().SequenceEqual(theirBytes);
            return new Row(k, e, same ? Kind.ByteIdentical : Kind.Wrong, same ? "the concat, byte for byte" : "the concat route, but not today's bytes");
        }

        var o = await EndTrimOracle.ReadOutputAsync(dest, _dir);
        var r = await EndTrimOracle.ReadOutputAsync(reference, _dir);
        var mine = o.Frames.Select(f => f.Hash).ToList();
        var theirs = EndTrimOracle.LessGopsAtOrAfter(source, r.Frames, e);
        var verdict = EndTrimOracle.Check(source, o, k, e);
        var soundNew = EndTrimOracle.SoundExcess(source, o, k, e);
        var soundRef = EndTrimOracle.SoundExcess(source, r, k, e);
        var lengthNew = EndTrimOracle.LengthExcess(source, o, k, e);
        var lengthRef = EndTrimOracle.LengthExcess(source, r, k, e);
        var figures = string.Create(CultureInfo.InvariantCulture,
            $"new {mine.Count} frames, reference {r.Frames.Count} ({theirs.Count} less the GOPs at or after E); sound outside the oracle {soundNew:0.000} s against {soundRef:0.000} s, length {lengthNew:0.000} s against {lengthRef:0.000} s; {verdict.Describe()}");

        if (EndTrimOracle.LessGopsAtOrAfter(source, o.Frames, e).Count != mine.Count)
        {
            return new Row(k, e, Kind.Wrong, "the seek holds a frame of a GOP that starts at or after E: " + figures);
        }

        if (soundNew > soundRef + 1e-4 || lengthNew > lengthRef + 1e-4)
        {
            return new Row(k, e, Kind.Wrong, "further from the oracle than today's cut: " + figures);
        }

        if (mine.SequenceEqual(theirs))
        {
            return new Row(k, e, theirs.Count == r.Frames.Count ? Kind.SameFrames : Kind.LessTheGopAtE, figures, verdict.Passes);
        }

        // A concat stopped early keeps a prefix in DECODING order, which in presentation order can skip B-frames: a subsequence.
        var cutShort = mine.Count > theirs.Count && IsSubsequence(theirs, mine) && verdict.Passes;
        return new Row(k, e, cutShort ? Kind.ConcatCutShort : Kind.Wrong, figures, verdict.Passes);
    }

    private static bool IsSubsequence(IReadOnlyList<string> part, IReadOnlyList<string> whole)
    {
        var at = 0;
        foreach (var h in whole)
        {
            if (at < part.Count && part[at] == h)
            {
                at++;
            }
        }

        return at == part.Count;
    }
}
