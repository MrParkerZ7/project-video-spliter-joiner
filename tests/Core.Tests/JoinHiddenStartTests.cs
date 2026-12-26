using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-347 (SPEC-003 I34) without ffmpeg: which clips of a Join get an <c>inpoint</c> and what the result says, over a probe
/// that states each clip's head, and the head read itself over a stated ffprobe answer.
/// </summary>
public sealed class JoinHiddenStartTests : IDisposable
{
    private const string Mp4 = "mov,mp4,m4a,3gp,3g2,mj2";

    private readonly string _dir;

    public JoinHiddenStartTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t347u-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    /// <summary>A head that hides 0.8 s of picture, its sound beginning a little before it.</summary>
    private static readonly ClipHead Hiding = new(S(-0.868), S(-0.8), S(-0.8));

    private static readonly ClipHead Plain = new(S(-0.021), S(0), S(0));

    /// <summary>An open-GOP part: pictures shown before the keyframe it opens on, which is at its start.</summary>
    private static readonly ClipHead Leading = new(S(-0.1), S(-0.1), S(0));

    private static StreamInfo Picture(int index, int width, int height, bool cover = false) =>
        new(index, "h264", "video", width, height, "yuv420p", null, null, "1/15360", StartTime: S(0), IsCoverPicture: cover);

    private sealed class HeadProbe : IMediaProbe, IClipHeadProbe
    {
        private readonly Func<string, ClipHead?> _head;
        private readonly string _container;
        private readonly StreamInfo[] _video;

        private readonly string _sound;

        private readonly int _extras;

        public HeadProbe(Func<string, ClipHead?> head, string container = Mp4, StreamInfo[]? video = null, string sound = "aac", int extras = 0)
        {
            _head = head;
            _container = container;
            _video = video ?? new[] { Picture(0, 320, 240) };
            _sound = sound;
            _extras = extras;
        }

        public List<int> StreamsAsked { get; } = new();

        public List<string> HeadsAsked { get; } = new();

        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) =>
            Task.FromResult(ProbeResult.Success(new MediaInfo(
                S(5), _container,
                _video,
                new[] { new StreamInfo(1, _sound, "audio", null, null, null, 48000, 2, "1/48000") },
                ExtraStreams: _extras)));

        public List<int> SoundAsked { get; } = new();

        public Task<ClipHead?> GetClipHeadAsync(
            string path, int videoStreamIndex, IReadOnlyCollection<int> soundTracks, CancellationToken ct = default)
        {
            SoundAsked.AddRange(soundTracks);
            StreamsAsked.Add(videoStreamIndex);
            HeadsAsked.Add(Path.GetFileName(path));
            return Task.FromResult(_head(Path.GetFileName(path)));
        }

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) =>
            throw new NotSupportedException();

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => throw new NotSupportedException();
    }

    private sealed class ListRecorder : IFfmpegRunner
    {
        public string List { get; private set; } = string.Empty;

        public List<string> Tokens { get; private set; } = new();

        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            var tokens = args.ToList().ToList();
            Tokens = tokens;
            List = File.ReadAllText(tokens[tokens.IndexOf("-i") + 1]);
            File.WriteAllText(tokens[^1], "joined");
            return Task.FromResult(new FfmpegResult(0, Array.Empty<string>()));
        }
    }

    private async Task<(JoinResult Result, string[] Lines, List<string> Tokens)> JoinRunAsync(HeadProbe probe, int count, string output)
    {
        var (result, lines, _) = await JoinAsync(probe, count, output);
        return (result, lines, _lastRun!.Tokens);
    }

    private ListRecorder? _lastRun;

    private async Task<(JoinResult Result, string[] Lines, string[] Clips)> JoinAsync(HeadProbe probe, int count, string output = "joined.mp4")
    {
        var clips = Enumerable.Range(1, count).Select(i => Path.Combine(_dir, $"clip{i}.mp4")).ToArray();
        foreach (var clip in clips)
        {
            File.WriteAllText(clip, "clip");
        }

        var run = new ListRecorder();
        _lastRun = run;
        var result = await new JoinEngine(run, probe, new ErrorLogWriter(Path.Combine(_dir, "logs")))
            .JoinAsync(new JoinRequest(clips, Path.Combine(_dir, output)));
        result.Success.Should().BeTrue();
        return (result, run.List.Split('\n', StringSplitOptions.RemoveEmptyEntries), clips);
    }

    // serves-spec: SPEC-003#I34 - a later clip that hides its start gets the earliest packet's time under its own file line.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task ALaterClipThatHidesItsStart_GetsAnInpoint_AndIsNamed()
    {
        var probe = new HeadProbe(name => name == "clip2.mp4" ? Hiding : Plain);

        var (result, lines, clips) = await JoinAsync(probe, 2);

        probe.HeadsAsked.Should().Equal("clip1.mp4", "clip2.mp4");
        lines.Should().Equal(
            $"file {JoinArgsBuilder.QuoteConcatPath(clips[0])}",
            $"file {JoinArgsBuilder.QuoteConcatPath(clips[1])}",
            "inpoint -0.868");
        result.Warning.Should().Be(
            "Clip 2 shows footage its own file hides before its start. This join does not hide it.");
    }

    // serves-spec: SPEC-003#I34 - in a name that cannot hide (T-355), the first clip and a clip joined alone show what they
    // hide: named, with no inpoint, since nothing is before them.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData(1, "joined.mkv")]
    [InlineData(2, "joined.mkv")]
    [InlineData(2, "joined.f4v")]
    [InlineData(2, "joined.ts")]
    public async Task AFirstClipThatHidesItsStart_InANameThatCannotHide_IsNamed_AndGetsNoInpoint(int count, string output)
    {
        var run = await JoinRunAsync(new HeadProbe(name => name == "clip1.mp4" ? Hiding : Plain), count, output);

        run.Lines.Should().HaveCount(count).And.OnlyContain(l => l.StartsWith("file ", StringComparison.Ordinal));
        run.Tokens.Should().NotContain("-copyts");
        run.Result.Warning.Should().StartWith("Clip 1 shows footage its own file hides");
    }

    // serves-spec: SPEC-003#I34 - T-355: in an MP4 or QuickTime name the times are copied as they are, so the first clip keeps
    // what it hides hidden and is not named.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData(1, "joined.mp4")]
    [InlineData(2, "joined.MP4")]
    [InlineData(2, "joined.mov")]
    [InlineData(2, "joined.m4v")]
    [InlineData(2, "joined.3gp")]
    [InlineData(2, "joined.3g2")]
    public async Task AFirstClipThatHidesItsStart_InAnMp4OrQuickTimeName_KeepsItsTimes_AndIsNotNamed(int count, string output)
    {
        var run = await JoinRunAsync(new HeadProbe(name => name == "clip1.mp4" ? Hiding : Plain), count, output);

        run.Lines.Should().HaveCount(count).And.OnlyContain(l => l.StartsWith("file ", StringComparison.Ordinal));
        run.Tokens.Should().ContainSingle(t => t == "-copyts");
        JoinArgsBuilder.SatisfiesCopyInvariant(run.Tokens).Should().BeTrue();
        run.Result.Warning.Should().BeNull();
    }

    // serves-spec: SPEC-003#I34 - T-355: what decides it is what the first clip hides before zero: pictures, or sound longer
    // than an encoder's priming; never a later clip, a head that cannot be read or a file that is not an MP4.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData(-0.072, Mp4, true)]
    [InlineData(-0.046, Mp4, false)]
    [InlineData(0.0, Mp4, false)]
    [InlineData(-0.072, "matroska,webm", false)]
    public async Task OnlyAFirstClipThatHidesSomething_KeepsItsTimes(double earliest, string container, bool keeps)
    {
        var head = new ClipHead(S(earliest), S(0), S(0));

        var run = await JoinRunAsync(new HeadProbe(name => name == "clip1.mp4" ? head : Hiding, container), 2, "joined.mp4");

        run.Tokens.Contains("-copyts").Should().Be(keeps);
    }

    // serves-spec: SPEC-003#I34 - T-355: a later clip that hides does not change the times, and is named as before.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task ALaterClipThatHides_DoesNotKeepTheTimes()
    {
        var run = await JoinRunAsync(new HeadProbe(name => name == "clip2.mp4" ? Hiding : Plain), 2, "joined.mp4");

        run.Tokens.Should().NotContain("-copyts");
        run.Result.Warning.Should().StartWith("Clip 2 shows footage");
    }

    // serves-spec: SPEC-003#I34 - T-355: a picture that also starts late (an empty edit) can still show part of what it hides,
    // so the first clip is still named; its times are copied as they are all the same.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData(0.5, true)]
    [InlineData(0.01, false)]
    public async Task AFirstClipWhosePictureStartsLate_IsStillNamed(double start, bool named)
    {
        var video = new[] { Picture(0, 320, 240) with { StartTime = S(start), AvgFrameRate = 30 } };

        var run = await JoinRunAsync(new HeadProbe(name => name == "clip1.mp4" ? Hiding : Plain, video: video), 1, "joined.mp4");

        run.Tokens.Should().Contain("-copyts");
        (run.Result.Warning is not null).Should().Be(named);
    }

    // serves-spec: SPEC-003#I34 - several such clips are named together; in an MP4 name the first is not among them (T-355).
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData(2, "joined.mkv", "Clips 1 and 2 show footage their own files hide")]
    [InlineData(4, "joined.mkv", "Clips 1, 2, 3 and 4 show footage their own files hide")]
    [InlineData(2, "joined.mp4", "Clip 2 shows footage its own file hides")]
    [InlineData(4, "joined.mp4", "Clips 2, 3 and 4 show footage their own files hide")]
    public async Task SeveralClipsThatHideTheirStart_AreNamedTogether(int count, string output, string named)
    {
        var (result, lines, _) = await JoinAsync(new HeadProbe(_ => Hiding), count, output);

        lines.Count(l => l == "inpoint -0.868").Should().Be(count - 1);
        result.Warning.Should().StartWith(named);
    }

    // serves-spec: SPEC-003#I34 - what the clip's head decides: nothing hidden, a head that cannot be read, a container that is
    // not MP4 or QuickTime (never asked), and an output of another kind (still given the inpoint).
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("plain", Mp4, "joined.mp4", false, true)]
    [InlineData("unread", Mp4, "joined.mp4", false, true)]
    [InlineData("hiding", "matroska,webm", "joined.mp4", false, false)]
    [InlineData("hiding", Mp4, "joined.mkv", true, true)]
    public async Task OnlyAnMp4ThatHidesPicturesGetsAnInpoint(string head, string container, string output, bool inpoint, bool asked)
    {
        var probe = new HeadProbe(
            _ => head switch { "plain" => Plain, "hiding" => Hiding, _ => null }, container);

        var (result, lines, _) = await JoinAsync(probe, 2, output);

        lines.Any(l => l.StartsWith("inpoint", StringComparison.Ordinal)).Should().Be(inpoint);
        (result.Warning is not null).Should().Be(inpoint);
        probe.HeadsAsked.Any().Should().Be(asked);
    }

    // serves-spec: SPEC-003#I34 - the head is read for the main picture: not a cover, and not a small track listed first; a clip
    // whose only picture is a cover is not asked.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task TheHeadRead_IsAskedOfTheMainPicture()
    {
        var probe = new HeadProbe(
            _ => Plain, video: new[] { Picture(0, 640, 640, cover: true), Picture(1, 160, 90), Picture(3, 1920, 1080) });

        await JoinAsync(probe, 2);

        probe.StreamsAsked.Should().Equal(3, 3);

        var coverOnly = new HeadProbe(_ => Hiding, video: new[] { Picture(0, 640, 640, cover: true) });
        await JoinAsync(coverOnly, 2, "cover.mp4");
        coverOnly.HeadsAsked.Should().BeEmpty();
    }

    // serves-spec: SPEC-003#I34 - sound counts only where it leads the picture by up to a second.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("-0.868000", -0.868)]
    [InlineData("-1.800000", -1.8)]
    [InlineData("-1.810000", -0.8)]
    [InlineData("-26.008000", -0.8)]
    public async Task TheHeadRead_CountsSoundThatLeadsThePictureByUpToASecond(string sound, double earliest)
    {
        var head = await ReadHeadAsync(() => Packets((1, sound, null), (0, "-0.800000", null), (1, "0.000000", null)));

        head.Should().Be(new ClipHead(S(earliest), S(-0.8), S(-0.8)));
    }

    // serves-spec: SPEC-003#I34 - a sound track with no packet at or after the picture's start has ended: it does not count,
    // however little it leads by, while another that is still playing does.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task TheHeadRead_LeavesOutASoundTrackThatEndedBeforeThePicture()
    {
        var head = await ReadHeadAsync(() => Packets(
            (5, "-1.300000", null), (1, "-0.868000", null), (0, "-0.800000", null), (1, "0.000000", null)));

        head.Should().Be(new ClipHead(S(-0.868), S(-0.8), S(-0.8)));
    }

    private static readonly ClipHead Gapped = Hiding with { LeavesAGap = true };

    private async Task<JoinResult> RunAsync(HeadProbe probe, int count, string output)
    {
        var clips = Enumerable.Range(1, count).Select(i => Path.Combine(_dir, $"clip{i}.mp4")).ToArray();
        foreach (var clip in clips)
        {
            File.WriteAllText(clip, "clip");
        }

        return await new JoinEngine(new ListRecorder(), probe, new ErrorLogWriter(Path.Combine(_dir, "logs")))
            .JoinAsync(new JoinRequest(clips, Path.Combine(_dir, output)));
    }

    // serves-spec: SPEC-003#I34 - uncompressed sound is asked about, and a later clip whose sound would leave a gap refuses a
    // join into a container that cannot hold one; compressed sound is not asked about.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("joined.mp4")]
    [InlineData("joined.mov")]
    [InlineData("joined.avi")]
    [InlineData("joined.webm")]
    public async Task UncompressedSoundThatWouldLeaveAGap_IsRefused(string output)
    {
        var probe = new HeadProbe(name => name == "clip1.mp4" ? Plain : Gapped, sound: "pcm_s16le");

        var result = await RunAsync(probe, 2, output);

        result.Success.Should().BeFalse();
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("pcm_hidden_start");
        mismatch.Detail.Should().StartWith("Clip 2 has").And.Contain(".mkv").And.Contain("put that clip first");
        File.Exists(Path.Combine(_dir, output)).Should().BeFalse();
        probe.SoundAsked.Should().Equal(1, 1);

        var compressed = new HeadProbe(_ => Plain);
        await JoinAsync(compressed, 2, "aac.mp4");
        compressed.SoundAsked.Should().BeEmpty();
    }

    // serves-spec: SPEC-003#I34 - a Matroska output holds the silent stretch: the clip gets its inpoint.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("joined.mkv")]
    [InlineData("joined.MKV")]
    [InlineData("joined.mka")]
    public async Task UncompressedSoundThatWouldLeaveAGap_IntoMatroska_GetsItsInpoint(string output)
    {
        var probe = new HeadProbe(name => name == "clip1.mp4" ? Plain : Gapped, sound: "pcm_s16le");

        var (result, lines, _) = await JoinAsync(probe, 2, output);

        lines.Should().ContainSingle(l => l.StartsWith("inpoint ", StringComparison.Ordinal));
        result.Warning.Should().StartWith("Clip 2 shows footage").And.NotContain("cleanly");
    }

    // serves-spec: SPEC-003#I34 - T-356 review: "first" moved an ended sound track's next part seconds early, and Matroska
    // refuses some uncompressed formats; neither is offered then. A .mk3d name ffmpeg cannot write at all.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("pcm_s16le", true, "joined.mp4", true, false)]
    [InlineData("pcm_s32be", false, "joined.mp4", true, true)]
    [InlineData("pcm_f32be", false, "joined.mp4", false, true)]
    [InlineData("pcm_s8", false, "joined.mp4", false, true)]
    [InlineData("pcm_s16le", false, "joined.mk3d", true, true)]
    public async Task TheRefusal_LeavesOutAWayThatFailsForTheSound(string sound, bool ended, string output, bool mkv, bool first)
    {
        var probe = new HeadProbe(
            name => name == "clip1.mp4" ? Plain : Gapped with { SoundEnded = ended }, sound: sound);

        var result = await RunAsync(probe, 2, output);

        var detail = result.Refusal!.Mismatches.Single().Detail;
        detail.Contains(".mkv", StringComparison.Ordinal).Should().Be(mkv);
        detail.Contains("clip first", StringComparison.Ordinal).Should().Be(first);
    }

    // serves-spec: SPEC-003#I34 - a way out is offered only where it works: not "first" where a second such clip would still
    // be a later one, the first clip counted; not ".mkv" where a clip has a track Matroska may not take.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData(3, 0, "Clips 2 and 3 have", true, false)]
    [InlineData(2, 0, "Clip 2 has", true, false)]
    [InlineData(2, 1, "Clip 2 has", false, true)]
    [InlineData(3, 1, "Clips 2 and 3 have", false, false)]
    public async Task TheRefusal_OffersOnlyAWayThatWorks(int count, int extras, string start, bool mkv, bool first)
    {
        var gappedFirst = count == 2 && extras == 0;
        var probe = new HeadProbe(
            name => name == "clip1.mp4" && !gappedFirst ? Plain : Gapped, sound: "pcm_s16le", extras: extras);

        var result = await RunAsync(probe, count, "joined.mp4");

        var detail = result.Refusal!.Mismatches.Single().Detail;
        detail.Should().StartWith(start);
        detail.Contains(".mkv", StringComparison.Ordinal).Should().Be(mkv);
        detail.Contains("clip first", StringComparison.Ordinal).Should().Be(first);
        detail.Should().Contain("re-encodes");
    }

    // serves-spec: SPEC-003#I34 - a track that is asked about leaves a gap when it begins more than a tenth of a second after
    // the clip's earliest packet, or has ended.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("-4.000000", "0.000000", false)]
    [InlineData("-3.900000", "0.000000", false)]
    [InlineData("-1.010000", "0.000000", true)]
    [InlineData("-6.000000", null, true)]
    public async Task TheHeadRead_SaysWhenASoundTrackWouldLeaveAGap(string first, string? later, bool gap)
    {
        var packets = new List<(int, string?, string?)> { (1, first, null), (0, "-4.000000", null) };
        if (later is not null)
        {
            packets.Add((1, later, null));
        }

        var head = await ReadHeadAsync(() => Packets(packets.ToArray()));

        head!.Value.LeavesAGap.Should().Be(gap);
        head.Value.SoundEnded.Should().Be(later is null);
    }

    // serves-spec: SPEC-003#I34 - an open-GOP part has pictures before its keyframe: after the first it gets the inpoint, and it
    // is named nowhere, since nothing its owner trimmed away is shown.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task AClipWithPicturesBeforeItsOpeningKeyframe_GetsTheInpoint_AndNoNote()
    {
        var (result, lines, _) = await JoinAsync(new HeadProbe(_ => Leading), 2);

        lines.Should().ContainSingle(l => l == "inpoint -0.1");
        result.Warning.Should().BeNull();
    }

    private sealed class StatedFfprobe : IFfprobeRunner
    {
        private readonly Func<string> _answer;

        public StatedFfprobe(Func<string> answer) => _answer = answer;

        public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default) => Task.FromResult(_answer());
    }

    private static string Packets(params (int Stream, string? Pts, string? Dts)[] packets) =>
        "{\"packets\":[" + string.Join(",", packets.Select(p =>
            "{\"codec_type\":\"" + (p.Stream is 0 or 4 ? "video" : p.Stream is 1 or 5 ? "audio" : p.Stream == 2 ? "subtitle" : "data")
            + "\",\"stream_index\":" + p.Stream
            + (p.Pts is null ? string.Empty : ",\"pts_time\":\"" + p.Pts + "\"")
            + (p.Dts is null ? string.Empty : ",\"dts_time\":\"" + p.Dts + "\"") + "}")) + "]}";

    private async Task<ClipHead?> ReadHeadAsync(Func<string> answer, bool exists = true)
    {
        var path = Path.Combine(_dir, "head.mp4");
        if (exists)
        {
            File.WriteAllText(path, "clip");
        }

        return await new MediaProbe(new StatedFfprobe(answer)).GetClipHeadAsync(path, 0, new[] { 1 });
    }

    // serves-spec: SPEC-003#I34 - the earliest packet of the picture or the sound (a subtitle, chapter or second picture track's
    // packet far before them does not count), the picture's own earliest and first in file order, a packet without a pts counted by its dts and one with
    // neither left out.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task TheHeadRead_TakesTheEarliestOfAllStreams_AndOfThePicture()
    {
        var head = await ReadHeadAsync(() => Packets(
            (1, "-0.868000", "-0.868000"),
            (2, "-15.000000", "-15.000000"),
            (3, "-300.000000", "-300.000000"),
            (4, "-600.000000", "-600.000000"),
            (0, "-0.800000", "-0.866667"),
            (0, null, "-0.833333"),
            (0, "N/A", "N/A"),
            (1, "-0.846667", null),
            (1, "0.000000", null)));

        head.Should().Be(new ClipHead(S(-0.868), TimeSpan.FromTicks(-8_333_330), S(-0.8)));
    }

    // serves-spec: SPEC-003#I34 - what cannot be said is null, never an error: no packet of the picture, no packet at all, an
    // answer that is not JSON, a failed ffprobe and a file that is not there.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("sound-only")]
    [InlineData("empty")]
    [InlineData("not-json")]
    [InlineData("failed")]
    [InlineData("no-file")]
    public async Task TheHeadRead_ThatCannotSay_IsNull(string answer)
    {
        var head = await ReadHeadAsync(
            () => answer switch
            {
                "sound-only" => Packets((1, "0.000000", null)),
                "empty" => "{}",
                "not-json" => "not json",
                "failed" => throw new FfprobeException(1, Array.Empty<string>()),
                _ => Packets((0, "0.000000", null)),
            },
            exists: answer != "no-file");

        head.Should().BeNull();
    }
}
