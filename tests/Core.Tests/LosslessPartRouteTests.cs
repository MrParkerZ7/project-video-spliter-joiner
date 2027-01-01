using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-371 (SPEC-001 I82): the command of a part on the seek route and the engine's choices around it, over fake probes: the tokens,
/// what a question that cannot be answered gives, and when an all-parts split leaves the segment muxer.
/// </summary>
public sealed class LosslessPartRouteTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-part-route-" + Guid.NewGuid().ToString("N"));

    public LosslessPartRouteTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private const string Mp4 = "mov,mp4,m4a,3gp,3g2,mj2";
    private const string Mkv = "matroska,webm";
    private const string Unchecked = "Some pictures or sound beside a cut may be missing: the video could not be checked.";

    private static readonly IReadOnlyList<TimeSpan> Grid = Enumerable.Range(0, 10).Select(i => S(i)).ToList();

    // serves-spec: SPEC-001#I82 - the command of a middle, a first and a last part, token for token.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void TheCommandOfAPart_IsPinned()
    {
        var middle = SplitArgsBuilder.PerSegmentSeek("in.mp4", S(10), S(10) - S(0.002), S(20), false, TimeSpan.Zero, "out.mp4").ToList();
        middle.Skip(2).Should().Equal(
            "-y", "-ss", "9.998", "-i", "in.mp4", "-t", "9.999998", "-map", "0", "-c", "copy",
            "-copypriorss:v:0", "0", "-copypriorss:a", "0", "-copypriorss:s", "0", "-avoid_negative_ts", "disabled",
            "-bsf:v:0", "noise=drop=not(eq(pts\\,nopts))*(lt(pts*tb\\,0)+gte(pts*tb\\,9.999990))", "out.mp4");

        var first = SplitArgsBuilder.PerSegmentSeek("in.mp4", null, null, S(10), false, S(-1), "out.mp4").ToList();
        first.Skip(2).Should().Equal(
            "-y", "-i", "in.mp4", "-t", "10.997998", "-map", "0", "-c", "copy", "-avoid_negative_ts", "disabled",
            "-bsf:v:0", "noise=drop=not(eq(pts\\,nopts))*(gte(pts*tb\\,10.997990))", "out.mp4");

        var last = SplitArgsBuilder.PerSegmentSeek("in.mp4", S(20), S(10), null, false, TimeSpan.Zero, "out.mp4").ToList();
        last.Skip(2).Should().Equal(
            "-y", "-itsoffset", "-9.998", "-ss", "10", "-i", "in.mp4", "-map", "0", "-c", "copy",
            "-copypriorss:v:0", "0", "-copypriorss:a", "0", "-copypriorss:s", "0", "-avoid_negative_ts", "disabled",
            "-bsf:v:0", "noise=drop=not(eq(pts\\,nopts))*(lt(pts*tb\\,0))", "out.mp4");
        SplitArgsBuilder.SatisfiesCopyInvariant(middle).Should().BeTrue();
    }

    // serves-spec: SPEC-001#I82 - an aim before the part, the file's start, and an end that is kept.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void TheOffset_PutsThePartsZeroTwoMillisecondsBeforeItsKeyframe_WhereverTheReadStarts()
    {
        var earlier = SplitArgsBuilder.PerSegmentSeek("in.mp4", S(10), S(8), S(12), true, TimeSpan.Zero, "out.mp4").ToList();
        earlier.Should().ContainInOrder("-itsoffset", "-1.998", "-ss", "8");
        earlier.Should().ContainInOrder("-t", "1.999998");
        earlier.Should().Contain(t => t.EndsWith("gte(pts*tb\\,2.004000))", StringComparison.Ordinal), "an open GOP keeps its keyframe");

        var fromStart = SplitArgsBuilder.PerSegmentSeek("in.mp4", S(10), null, null, false, S(1.5), "out.mp4").ToList();
        fromStart.Should().NotContain("-ss");
        fromStart.Should().ContainInOrder("-itsoffset", "-8.498");
    }

    private static MediaInfo Info(string container, int? delay = 2) => new(
        S(10),
        container,
        new[] { new StreamInfo(0, "h264", "video", 320, 240, "yuv420p", null, null, "1/1000", 30, null, TimeSpan.Zero, delay) },
        new[] { new StreamInfo(1, "aac", "audio", null, null, null, 44100, 2, "1/1000", null, null, TimeSpan.Zero) },
        TimeSpan.Zero);

    private sealed class Probe : IMediaProbe, ISeekLandingProbe, IHeadKeyframeProbe
    {
        private readonly FixedInfoProbe _inner;

        public Probe(MediaInfo info) => _inner = new FixedInfoProbe(info, Grid);

        public Func<TimeSpan, TimeSpan?> Landing { get; init; } = aim => S(Math.Floor(aim.TotalSeconds));

        public Func<TimeSpan, KeyframeEdge?> Edge { get; init; } = _ => new KeyframeEdge(TimeSpan.Zero, false);

        public Func<TimeSpan, bool?> Sound { get; init; } = _ => true;

        public IReadOnlyList<KeyframeSeekPoint>? Points { get; init; }

        public Func<TimeSpan, TimeSpan?> Lag { get; init; } = _ => null;

        public List<TimeSpan> Lags { get; } = new();

        public List<TimeSpan> Aims { get; } = new();

        public List<TimeSpan> Edges { get; } = new();

        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) => _inner.ProbeAsync(path, ct);

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) => _inner.GetKeyframesAsync(path, ct);

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) => _inner.SnapToNearestKeyframe(keyframes, requested);

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => _inner.AverageGop(keyframes);

        public Task<TimeSpan?> GetSeekLandingAsync(string path, TimeSpan aim, CancellationToken ct = default)
        {
            Aims.Add(aim);
            return Task.FromResult(Landing(aim));
        }

        public Task<EndTrimBound?> GetEndTrimBoundAsync(
            string path, TimeSpan keyframe, TimeSpan lastKeyframe, TimeSpan end, CancellationToken ct = default) =>
            Task.FromResult<EndTrimBound?>(null);

        public Task<KeyframeEdge?> GetKeyframeEdgeAsync(string path, TimeSpan keyframe, CancellationToken ct = default)
        {
            Edges.Add(keyframe);
            return Task.FromResult(Edge(keyframe));
        }

        public Task<bool?> SoundReachesBackAsync(string path, TimeSpan aim, TimeSpan time, CancellationToken ct = default) =>
            Task.FromResult(Sound(aim));

        public Task<TimeSpan?> GetKeyframeLagAsync(string path, TimeSpan keyframe, CancellationToken ct = default)
        {
            Lags.Add(keyframe);
            return Task.FromResult(Lag(keyframe));
        }

        public Task<IReadOnlyList<KeyframeSeekPoint>?> GetKeyframeSeekPointsAsync(string path, CancellationToken ct = default) =>
            Task.FromResult(Points);

        public Task<TimeSpan?> GetSecondKeyframeAsync(string path, CancellationToken ct = default) => Task.FromResult<TimeSpan?>(null);
    }

    private async Task<(RecordingTimingRunner Runner, SplitResult Result)> SplitAsync(
        Probe probe, int[]? parts, string extension = ".mp4")
    {
        var input = Path.Combine(_dir, "src" + extension);
        File.WriteAllText(input, "placeholder");
        var runner = new RecordingTimingRunner();
        var result = await new SplitEngine(runner, probe, new ErrorLogWriter(Path.Combine(_dir, "logs"))).SplitAsync(
            new SplitRequest(input, new[] { S(3), S(6) }, Path.Combine(_dir, "out-" + Guid.NewGuid().ToString("N")), SelectedSegmentIndices: parts));
        return (runner, result);
    }

    // serves-spec: SPEC-001#I82 - T-371 review: the output's muxer is chosen by its name, and only the MP4 and Matroska names keep the
    // route's times (an MP4 named .flv came out with times of 2147483 s and replaced the original).
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(".flv")]
    [InlineData(".avi")]
    [InlineData(".ts")]
    public async Task AFileUnderAnotherContainersName_KeepsTheOldCommand(string extension)
    {
        var (runner, _) = await SplitAsync(new Probe(Info(Mp4)) { Edge = _ => new KeyframeEdge(S(9), false) }, new[] { 2 }, extension);
        runner.Runs.Single().Tokens.Should().NotContain("disabled").And.Contain("make_zero");

        var (all, _) = await SplitAsync(new Probe(Info(Mp4)) { Edge = _ => new KeyframeEdge(S(9), false) }, parts: null, extension);
        all.Runs.Should().ContainSingle();
    }

    private sealed class NoPictureRunner : IFfmpegRunner
    {
        private readonly int _empty;

        public NoPictureRunner(int empty) => _empty = empty;

        public List<IReadOnlyList<string>> Runs { get; } = new();

        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            Runs.Add(args.ToList().ToList());
            File.WriteAllText(Runs[^1][^1], "part");
            return Task.FromResult(new FfmpegResult(0, new[] { $"frame= {(Runs.Count <= _empty ? 0 : 90)} fps=0.0 size=1KiB" }));
        }
    }

    // serves-spec: SPEC-001#I77 / I82 - a part the route writes with no picture is cut again with the -to command; still none fails.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task APartWithNoPicture_IsCutAgainWithTheOldCommand_AndFailsWhenItStillHasNone()
    {
        var input = Path.Combine(_dir, "src.mp4");
        File.WriteAllText(input, "placeholder");
        SplitRequest Request() => new(input, new[] { S(3), S(6) }, Path.Combine(_dir, "again-" + Guid.NewGuid().ToString("N")), SelectedSegmentIndices: new[] { 2 });
        var once = new NoPictureRunner(1);

        var result = await new SplitEngine(once, new Probe(Info(Mp4)), new ErrorLogWriter(Path.Combine(_dir, "logs"))).SplitAsync(Request());

        once.Runs.Should().HaveCount(2);
        once.Runs[1].Should().Contain("-to").And.Contain("make_zero");
        result.Warnings.Should().ContainSingle(w => w.Contains("held no picture", StringComparison.Ordinal));

        var never = () => new SplitEngine(new NoPictureRunner(2), new Probe(Info(Mp4)), new ErrorLogWriter(Path.Combine(_dir, "logs"))).SplitAsync(Request());
        (await never.Should().ThrowAsync<SplitException>()).Which.Message.Should().Contain("no picture");
    }

    /// <summary>What the probe says of <see cref="Info"/> with a cover stored ahead of its video: the picture listed first.</summary>
    private static MediaInfo CoverStoredFirst(MediaInfo info) => info with
    {
        VideoStreams = new[] { info.VideoStreams[0] with { Index = 1 }, info.VideoStreams[0] with { Index = 0, IsCoverPicture = true } },
        AudioStreams = new[] { info.AudioStreams[0] with { Index = 2 } },
        ExtraStreams = 1,
    };

    // serves-spec: SPEC-001#I82 - T-343: a cover stored ahead of the video takes the route, whose filters name the picture by its place.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task ACoverStoredFirst_TakesTheRoute_AndNamesThePictureByItsPlaceInTheFile()
    {
        var (runner, _) = await SplitAsync(new Probe(CoverStoredFirst(Info(Mp4))), new[] { 2 });

        var tokens = runner.Runs.Should().ContainSingle().Which.Tokens;
        tokens.Should().ContainInOrder("-copypriorss:v:1", "0").And.Contain("-bsf:v:1").And.NotContain("-bsf:v:0");
    }

    // serves-spec: SPEC-001#I82 - T-343: the commands off the route drop a hidden end from the picture, not from a cover stored ahead of it.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void TheOtherCommands_NameThePictureByItsPlaceInTheFile()
    {
        var one = SplitArgsBuilder.PerSegment("in.mp4", S(3), null, TimeSpan.Zero, "out.mp4", until: S(9), pictureOrdinal: 1).ToList();
        one.Should().Contain("-bsf:v:1").And.NotContain("-bsf:v:0");

        var all = SplitArgsBuilder.SegmentMuxer("in.mp4", new[] { S(3) }, "part%03d.mp4", TimeSpan.Zero, until: S(9), pictureOrdinal: 1).ToList();
        all.Should().Contain("-bsf:v:1").And.NotContain("-bsf:v:0");
    }

    // serves-spec: SPEC-001#I82 - a probe that cannot say where a seek lands keeps today's path without a word.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task AProbeWithNoLandingQuestion_KeepsTheOldPath()
    {
        var info = Info(Mp4);
        var input = Path.Combine(_dir, "plain.mp4");
        File.WriteAllText(input, "placeholder");
        var runner = new RecordingTimingRunner();
        var result = await new SplitEngine(runner, new FixedInfoProbe(info, Grid)).SplitAsync(
            new SplitRequest(input, new[] { S(3), S(6) }, Path.Combine(_dir, "plain")));
        runner.Runs.Should().ContainSingle().Which.Tokens.Should().Contain("segment");
        result.Warnings.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I82 - no landing can be read: the -to command, and the result says the part was not checked.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task APart_WhoseSeekCannotBeChecked_KeepsTheOldCommand_AndSaysSo()
    {
        var (runner, result) = await SplitAsync(new Probe(Info(Mp4)) { Landing = _ => null }, new[] { 2 });

        runner.Runs.Single().Tokens.Should().ContainInOrder("-ss", "3").And.Contain("-to");
        result.Warnings.Should().ContainSingle().Which.Should().Be(
            "Part 2 may hold pictures or sound from outside its range: the video could not be checked.");
    }

    // serves-spec: SPEC-001#I82 - a seek that lands past the keyframe, or finds Matroska sound too late, goes back keyframe by keyframe
    // to the file's start.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task ASeekThatDoesNotSettle_GoesBackByKeyframes_ThenToTheFilesStart()
    {
        var late = new Probe(Info(Mp4)) { Landing = aim => S(Math.Floor(aim.TotalSeconds) + 4) };
        var (runner, result) = await SplitAsync(late, new[] { 2 });

        late.Aims.Should().Equal(S(2.998), S(2), S(1));
        runner.Runs.Single().Tokens.Should().NotContain("-ss").And.ContainInOrder("-itsoffset", "-2.998");
        result.Warnings.Should().BeEmpty();

        var quiet = new Probe(Info(Mkv)) { Sound = aim => aim < S(2) };
        var (mkv, _) = await SplitAsync(quiet, new[] { 2 }, ".mkv");
        mkv.Runs.Single().Tokens.Should().ContainInOrder("-itsoffset", "-1.998", "-ss", "1");

        var unsaid = new Probe(Info(Mkv)) { Sound = _ => null };
        var (all, _) = await SplitAsync(unsaid, new[] { 2 }, ".mkv");
        all.Runs.Single().Tokens.Should().NotContain("-ss");
    }

    // serves-spec: SPEC-001#I82 - the end's keyframe: unknown is kept (one frame too many, never one too few); no video delay is not asked.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(true, false, "3.001500")]
    [InlineData(true, true, "3.002500")]
    [InlineData(false, false, "3.002500")]
    public async Task TheEndsKeyframe_IsKept_WhenItHasLeadingPictures_OrThatIsNotKnown(bool known, bool leading, string from)
    {
        var probe = new Probe(Info(Mp4)) { Edge = _ => known ? new KeyframeEdge(TimeSpan.Zero, leading) : null };

        var (runner, _) = await SplitAsync(probe, new[] { 2 });

        runner.Runs.Single().Tokens.Should().Contain(t => t.EndsWith($"gte(pts*tb\\,{from}))", StringComparison.Ordinal));

        var flat = new Probe(Info(Mp4, delay: 0));
        await SplitAsync(flat, new[] { 2 });
        flat.Edges.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I82 - the all-parts split leaves the muxer only for a cut that lags more than 0.25 s.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(0.249, 1)]
    [InlineData(0.25, 1)]
    [InlineData(0.251, 3)]
    public async Task AllParts_LeaveTheMuxer_OnlyWhenACutLagsMoreThanAQuarterSecond(double lag, int runs)
    {
        var probe = new Probe(Info(Mp4)) { Edge = cut => new KeyframeEdge(cut == S(6) ? S(lag) : TimeSpan.Zero, false) };

        var (runner, result) = await SplitAsync(probe, parts: null);

        runner.Runs.Should().HaveCount(runs);
        result.Warnings.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I82 - T-372: a cut with leading pictures, however late in the file, takes the route: with or without sound, and
    // on Matroska, whose lag the scan has.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(Mp4, ".mp4", true)]
    [InlineData(Mp4, ".mp4", false)]
    [InlineData(Mkv, ".mkv", true)]
    public async Task AllParts_LeaveTheMuxer_WhenACutHasLeadingPictures(string container, string extension, bool sound)
    {
        var info = Info(container);
        var probe = new Probe(sound ? info : info with { AudioStreams = Array.Empty<StreamInfo>() })
        {
            Edge = cut => new KeyframeEdge(TimeSpan.Zero, cut == S(6)),
            Points = Grid.Select(k => new KeyframeSeekPoint(k, k)).ToList(),
        };

        var (runner, result) = await SplitAsync(probe, parts: null, extension);

        runner.Runs.Should().HaveCount(3);
        result.Warnings.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I82 - T-372: one cut that cannot be read is said, though the others could; and no sound means no lag matters.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task AllParts_SayACutThatCouldNotBeRead_AndAFileWithNoSoundIgnoresLag()
    {
        var half = new Probe(Info(Mp4)) { Edge = cut => cut == S(6) ? null : new KeyframeEdge(TimeSpan.Zero, false) };
        var (runner, result) = await SplitAsync(half, parts: null);
        runner.Runs.Should().ContainSingle();
        result.Warnings.Should().ContainSingle().Which.Should().Be(Unchecked);

        var unscanned = new Probe(Info(Mkv));
        var (kept, said) = await SplitAsync(unscanned, parts: null, ".mkv");
        kept.Runs.Should().ContainSingle();
        said.Warnings.Should().ContainSingle().Which.Should().Be(Unchecked, "a Matroska cut's lag is only the scan's");

        var silent = new Probe(Info(Mp4) with { AudioStreams = Array.Empty<StreamInfo>() }) { Edge = _ => new KeyframeEdge(S(9), false) };
        var (one, quiet) = await SplitAsync(silent, parts: null);
        one.Runs.Should().ContainSingle().Which.Tokens.Should().Contain("segment");
        quiet.Warnings.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I82 - T-369: a Matroska list read from the file's Cues has no decoding times, so each cut's lag is read
    // on its own: a long one leaves the muxer, a short one stays on it with nothing to warn of.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(0.4, 3)]
    [InlineData(0.1, 1)]
    public async Task AllParts_OfAMatroskaListWithNoDecodingTimes_ReadEachCutsLag(double lag, int runs)
    {
        var mkv = new Probe(Info(Mkv)) { Lag = _ => S(lag) };

        var (runner, result) = await SplitAsync(mkv, parts: null, ".mkv");

        runner.Runs.Should().HaveCount(runs);
        result.Warnings.Should().BeEmpty();
        mkv.Lags.Should().Contain(S(3)).And.NotContain(S(0));
    }

    // serves-spec: SPEC-001#I82 - T-369: the lag is asked only where it matters and is not known: not with the scan's own decoding
    // times, not for a file with no sound, and not for an MP4, whose edge says it.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task TheLagIsNotAsked_WhereTheScanHasIt_OrItDoesNotMatter()
    {
        var scanned = new Probe(Info(Mkv)) { Points = Grid.Select(k => new KeyframeSeekPoint(k, k)).ToList() };
        await SplitAsync(scanned, parts: null, ".mkv");
        var silent = new Probe(Info(Mkv) with { AudioStreams = Array.Empty<StreamInfo>() });
        await SplitAsync(silent, parts: null, ".mkv");
        var mp4 = new Probe(Info(Mp4));
        await SplitAsync(mp4, parts: null);

        scanned.Lags.Should().BeEmpty();
        silent.Lags.Should().BeEmpty();
        mp4.Lags.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I82 - the scan's own decoding times answer where it has them (Matroska), and no delay asks nothing.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task AllParts_ReadTheLagFromTheScan_AndAskNothingWithoutAVideoDelay()
    {
        var mkv = new Probe(Info(Mkv)) { Points = Grid.Select(k => new KeyframeSeekPoint(k, k - S(0.4))).ToList() };
        var (runner, _) = await SplitAsync(mkv, parts: null, ".mkv");
        runner.Runs.Should().HaveCount(3);
        mkv.Edges.Should().NotContain(e => e == S(0));

        var flat = new Probe(Info(Mp4, delay: 0)) { Edge = _ => new KeyframeEdge(S(9), false) };
        var (one, result) = await SplitAsync(flat, parts: null);
        one.Runs.Should().ContainSingle();
        flat.Aims.Should().BeEmpty();
        result.Warnings.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I82 - a set that stays on the muxer unchecked says so: no cut answered, or a part's aim cannot be settled.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task AllParts_ThatStayOnTheMuxerUnchecked_SaySo()
    {
        var mute = new Probe(Info(Mp4)) { Edge = _ => null };
        var (runner, result) = await SplitAsync(mute, parts: null);
        runner.Runs.Should().ContainSingle();
        result.Warnings.Should().ContainSingle().Which.Should().Be(Unchecked);

        var blind = new Probe(Info(Mp4)) { Edge = _ => new KeyframeEdge(S(1), false), Landing = _ => null };
        var (one, warned) = await SplitAsync(blind, parts: null);
        one.Runs.Should().ContainSingle().Which.Tokens.Should().Contain("segment");
        warned.Warnings.Should().ContainSingle().Which.Should().Be(Unchecked);
    }
}
