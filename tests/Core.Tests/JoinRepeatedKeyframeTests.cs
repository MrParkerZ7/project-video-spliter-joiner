using System.Globalization;
using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-393 (SPEC-003 I41) - which joints a Join reads, when it takes a packet for the second copy of a picture, and what it then
/// writes into the concat list and the command. No ffmpeg.
/// </summary>
public sealed class JoinRepeatedKeyframeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-t393u-" + Guid.NewGuid().ToString("N"));

    public JoinRepeatedKeyframeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    // ---- the probe's reading of a joint -----------------------------------------------------------------------------

    private sealed class Reads : IFfprobeRunner
    {
        private readonly string _head;
        private readonly string? _tail;

        public Reads(string head, string? tail)
        {
            _head = head;
            _tail = tail;
        }

        public List<IReadOnlyList<string>> Asked { get; } = new();

        public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
        {
            var tokens = args.ToList();
            Asked.Add(tokens);
            var interval = tokens[tokens.ToList().IndexOf("-read_intervals") + 1];
            return interval is "%+#2" or "%+#1"
                ? Task.FromResult(_head)
                : _tail is { } tail ? Task.FromResult(tail) : throw new FfprobeException(1, new[] { "unreadable" });
        }
    }

    private static string Packet(double pts, string flags, long pos, string hash) =>
        string.Create(CultureInfo.InvariantCulture,
            $$"""{"pts_time":"{{pts:0.000000}}","flags":"{{flags}}","pos":"{{pos}}","data_hash":"MD5:{{hash}}"}""");

    private static string Packets(params string[] packets) => $$"""{"packets":[{{string.Join(",", packets)}}]}""";

    // A part that opens on E, then pictures shown after it.
    private static readonly string Head = Packets(Packet(0.002, "K__", 48, "e"), Packet(0.135, "___", 3617, "p"));

    // The part before it: its last group is E and the two pictures shown before E.
    private static readonly string Tail = Packets(
        Packet(6, "K__", 33699, "e"), Packet(5.933, "___", 37268, "b1"), Packet(5.966, "___", 37314, "b2"));

    private async Task<(RepeatedKeyframe? Found, Reads Runner)> FindAsync(string head, string? tail)
    {
        var before = Path.Combine(_dir, "before.mp4");
        var next = Path.Combine(_dir, "next.mp4");
        File.WriteAllText(before, "clip");
        File.WriteAllText(next, "clip");
        var runner = new Reads(head, tail);
        var found = await new MediaProbe(runner).FindRepeatedKeyframeAsync(before, 0, S(6.033), next, 1);
        return (found, runner);
    }

    [Fact]
    public async Task TheKeyframeTheClipBeforeEndsWith_IsFound_ByItsBytes()
    {
        var (found, runner) = await FindAsync(Head, Tail);

        found.Should().Be(new RepeatedKeyframe(48, S(6), S(0.002)));
        runner.Asked.Should().HaveCount(2);
        runner.Asked[0].Should().ContainInOrder("-select_streams", "1", "-read_intervals", "%+#2");
        runner.Asked[1].Should().ContainInOrder("-select_streams", "0", "-read_intervals", "6.033%+#64");
        runner.Asked[1].Should().ContainInOrder("-show_data_hash", "md5");
    }

    public static TheoryData<string, string, string?> NoRepeat() => new()
    {
        { "the next file opens between keyframes", Packets(Packet(0, "___", 48, "e")), Tail },
        { "the next file holds a picture shown before its keyframe",
            Packets(Packet(0.066, "K__", 48, "e"), Packet(0, "___", 3617, "b")), Tail },
        { "the next file holds no packet", Packets(), Tail },
        { "the other keyframe holds other bytes", Head,
            Packets(Packet(6, "K__", 33699, "x"), Packet(5.933, "___", 37268, "b1")) },
        { "nothing follows the keyframe before", Head, Packets(Packet(6, "K__", 33699, "e")) },
        { "a picture shown after the keyframe follows it", Head,
            Packets(Packet(6, "K__", 33699, "e"), Packet(5.933, "___", 37268, "b1"), Packet(6.133, "___", 37314, "p")) },
        { "the same bytes are not the last keyframe", Head,
            Packets(Packet(4, "K__", 100, "e"), Packet(6, "K__", 33699, "x"), Packet(5.9, "___", 37268, "b1")) },
        { "the two copies sit at one position", Head,
            Packets(Packet(6, "K__", 48, "e"), Packet(5.933, "___", 37268, "b1")) },
        { "no keyframe at the end", Head, Packets(Packet(6, "___", 33699, "e")) },
        { "the end cannot be read", Head, null },
    };

    [Theory]
    [MemberData(nameof(NoRepeat))]
    public async Task AnyOtherJoint_FindsNothing(string why, string head, string? tail)
    {
        (await FindAsync(head, tail)).Found.Should().BeNull(why);
    }

    [Fact]
    public async Task AReadThatFillsItsBound_FindsNothing()
    {
        var tail = Enumerable.Range(1, MediaProbe.JointTailPackets - 1)
            .Select(i => Packet(5, "___", 40000 + i, "b"))
            .Prepend(Packet(6, "K__", 33699, "e"))
            .ToArray();

        (await FindAsync(Head, Packets(tail))).Found.Should().BeNull();
    }

    [Fact]
    public async Task AMissingFile_OrNoPicture_IsNotRead()
    {
        var runner = new Reads(Head, Tail);
        var probe = new MediaProbe(runner);
        var there = Path.Combine(_dir, "there.mp4");
        File.WriteAllText(there, "clip");

        (await probe.FindRepeatedKeyframeAsync(there, 0, S(6), Path.Combine(_dir, "gone.mp4"), 0)).Should().BeNull();
        (await probe.FindRepeatedKeyframeAsync(there, 0, S(6), there, -1)).Should().BeNull();
        runner.Asked.Should().BeEmpty();
    }

    // ---- the engine -------------------------------------------------------------------------------------------------

    private static StreamInfo Picture(int index, int? delay, bool cover = false) =>
        new(index, cover ? "mjpeg" : "h264", "video", cover ? 64 : 320, cover ? 64 : 240, "yuv420p", null, null, "1/15360",
            StartTime: S(0), IsCoverPicture: cover, VideoDelay: delay);

    private sealed class JointProbe : IMediaProbe, IRepeatedKeyframeProbe, IClipHeadProbe
    {
        public string Container { get; init; } = "mov,mp4,m4a,3gp,3g2,mj2";

        /// <summary>The head of clip 1; null, as of every other clip, when it cannot be said.</summary>
        public ClipHead? Head { get; init; }

        public Task<ClipHead?> GetClipHeadAsync(
            string path, int videoStreamIndex, IReadOnlyCollection<int> soundTracks, CancellationToken ct = default) =>
            Task.FromResult(Path.GetFileName(path) == "clip1.mp4" ? Head : null);

        public StreamInfo[] Video { get; init; } = { Picture(0, 2) };

        public TimeSpan Start { get; init; } = TimeSpan.Zero;

        public TimeSpan Length { get; init; } = TimeSpan.FromSeconds(6);

        public Func<int, RepeatedKeyframe?> Find { get; init; } =
            _ => new RepeatedKeyframe(48, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(0.002));

        /// <summary>The time of clip 1's first picture packet; null when it cannot be said.</summary>
        public TimeSpan? FirstPacket { get; init; } = TimeSpan.Zero;

        public Task<TimeSpan?> FirstKeyframeTimeAsync(string path, int stream, CancellationToken ct = default) =>
            Task.FromResult(Path.GetFileName(path) == "clip1.mp4" ? FirstPacket : throw new InvalidOperationException(path));

        public List<(string Before, string Next, TimeSpan End)> Asked { get; } = new();

        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) =>
            Task.FromResult(ProbeResult.Success(
                new MediaInfo(Length, Container, Video, Array.Empty<StreamInfo>(), StartTime: Start)));

        public Task<RepeatedKeyframe?> FindRepeatedKeyframeAsync(
            string before, int beforeStream, TimeSpan beforeEnd, string path, int stream, CancellationToken ct = default)
        {
            Asked.Add((Path.GetFileName(before), Path.GetFileName(path), beforeEnd));
            return Task.FromResult(Find(Asked.Count));
        }

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) =>
            throw new NotSupportedException();

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => throw new NotSupportedException();
    }

    private sealed class Writes : IFfmpegRunner
    {
        public List<string> Command { get; private set; } = new();

        public string[] List { get; private set; } = Array.Empty<string>();

        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            Command = args.ToList().ToList();
            List = File.ReadAllLines(Command[Command.IndexOf("-i") + 1]);
            File.WriteAllText(Command[^1], "joined");
            return Task.FromResult(new FfmpegResult(0, Array.Empty<string>()));
        }
    }

    private async Task<Writes> JoinAsync(IMediaProbe probe, int count)
    {
        var clips = Enumerable.Range(1, count).Select(i => Path.Combine(_dir, $"clip{i}.mp4")).ToArray();
        foreach (var clip in clips)
        {
            File.WriteAllText(clip, "clip");
        }

        var runner = new Writes();
        var result = await new JoinEngine(runner, probe, new ErrorLogWriter(Path.Combine(_dir, "logs")))
            .JoinAsync(new JoinRequest(clips, Path.Combine(_dir, "joined-" + Guid.NewGuid().ToString("N") + ".mp4")));
        result.Success.Should().BeTrue();
        result.Warning.Should().BeNull("a joint put right is nothing to tell");
        return runner;
    }

    private static string? Filter(Writes runner, int ordinal = 0)
    {
        var at = runner.Command.IndexOf("-bsf:v:" + ordinal.ToString(CultureInfo.InvariantCulture));
        return at < 0 ? null : runner.Command[at + 1];
    }

    private static string[] Durations(Writes runner) => runner.List.Where(l => l.StartsWith("duration ", StringComparison.Ordinal)).ToArray();

    [Fact]
    public async Task ARepeatedKeyframe_IsDroppedFromTheNextClip_WhichStartsAtThatPicturesOwnTime()
    {
        var probe = new JointProbe();

        var runner = await JoinAsync(probe, 2);

        // E is 4 s into clip 1 and 2 ms into clip 2's own zero, so clip 2 starts 3.998 s in.
        Durations(runner).Should().Equal("duration 3.998");
        runner.List[1].Should().Be("duration 3.998", "it is stated under the clip before");
        Filter(runner).Should().Be(@"noise=drop=key*(eq(pos\,48)*between((pts-startpts)*tb\,3.5\,4.5))");
        runner.Command.Should().ContainInOrder("-c", "copy", "-bsf:v:0");
        JoinArgsBuilder.SatisfiesCopyInvariant(runner.Command).Should().BeTrue();
        probe.Asked.Should().ContainSingle().Which.Should().Be(("clip1.mp4", "clip2.mp4", S(6)));
    }

    [Fact]
    public async Task EveryJoint_IsPlacedAfterTheOnesBeforeIt()
    {
        var runner = await JoinAsync(new JointProbe(), 3);

        Durations(runner).Should().Equal("duration 3.998", "duration 3.998");
        Filter(runner).Should().Be(
            @"noise=drop=key*(eq(pos\,48)*between((pts-startpts)*tb\,3.5\,4.5)"
            + @"+eq(pos\,48)*between((pts-startpts)*tb\,7.498\,8.498))");
    }

    [Fact]
    public async Task AJointWithNoRepeat_KeepsItsOwnLength_AndCountsIt()
    {
        var probe = new JointProbe
        {
            Find = asked => asked == 1 ? null : new RepeatedKeyframe(48, S(4), S(0.002)),
        };

        var runner = await JoinAsync(probe, 3);

        Durations(runner).Should().Equal("duration 3.998");
        runner.List[2].Should().Be("duration 3.998", "under clip 2, the one before the joint that repeats");
        // Clip 1 keeps its 6 s.
        Filter(runner).Should().Be(@"noise=drop=key*(eq(pos\,48)*between((pts-startpts)*tb\,9.5\,10.5))");
    }

    [Fact]
    public async Task ShortClips_AreLookedInAllTheMoreNarrowly()
    {
        var probe = new JointProbe { Length = S(0.6), Find = _ => new RepeatedKeyframe(48, S(0.4), S(0)) };

        var runner = await JoinAsync(probe, 2);

        Filter(runner).Should().Be(@"noise=drop=key*(eq(pos\,48)*between((pts-startpts)*tb\,0.2\,0.6))");
    }

    [Fact]
    public async Task TimesAreCountedFromEachFilesStart()
    {
        var probe = new JointProbe
        {
            Container = "matroska,webm",
            Start = S(10),
            Find = _ => new RepeatedKeyframe(612, S(14), S(10.002)),
        };

        var runner = await JoinAsync(probe, 2);

        probe.Asked.Single().End.Should().Be(S(16), "a read that starts at the file's end");
        Durations(runner).Should().Equal("duration 3.998");
    }

    [Fact]
    public async Task TheWindowIsCountedFromTheFirstClipsFirstPicturePacket()
    {
        // Clip 1 starts at 10 s and its first picture packet is 21 ms later (the sound's priming), so the copy that lands 4 s
        // into the list is 3.979 s behind that packet. The list's length is not changed by it.
        var probe = new JointProbe
        {
            Start = S(10),
            FirstPacket = S(10.021),
            Find = _ => new RepeatedKeyframe(48, S(14), S(10.002)),
        };

        var runner = await JoinAsync(probe, 2);

        Durations(runner).Should().Equal("duration 3.998");
        Filter(runner).Should().Be(@"noise=drop=key*(eq(pos\,48)*between((pts-startpts)*tb\,3.479\,4.479))");
    }

    // serves-spec: SPEC-003#I41 - T-414: a first clip between keyframes has the pictures ahead of its first keyframe copied, so
    // the command writes that first picture first and counts from it, not from the keyframe.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task WhereTheFirstClipStartsBetweenKeyframes_TheWindowIsCountedFromItsFirstPicture()
    {
        var probe = new JointProbe
        {
            Head = new ClipHead(S(0), S(0), S(0.1), BetweenKeyframes: true),
            FirstPacket = S(1.5), // its first keyframe, where a copy would otherwise start
        };

        var runner = await JoinAsync(probe, 2);

        runner.Command.Should().ContainSingle(t => t == "-copyinkf:v");
        // The copy lands 4 s into the list, 3.9 s behind that first picture.
        Filter(runner).Should().Be(@"noise=drop=key*(eq(pos\,48)*between((pts-startpts)*tb\,3.4\,4.4))");
    }

    [Fact]
    public async Task WhereTheFirstClipsFirstPacketCannotBeRead_NothingChanges()
    {
        var runner = await JoinAsync(new JointProbe { FirstPacket = null }, 2);

        Filter(runner).Should().BeNull();
        Durations(runner).Should().BeEmpty("a length without the drop would put both copies at one time");
    }

    [Theory]
    [InlineData("K__", "5.000000", 5.0)]
    [InlineData("___", "5.000000", null)]
    [InlineData("K__", "N/A", null)]
    public async Task TheFirstKeyframesTime_IsSaid_AndNoneWhereThereIsNone(string flags, string pts, double? expected)
    {
        var path = Path.Combine(_dir, "first.mp4");
        File.WriteAllText(path, "clip");
        var one = $$"""{"packets":[{"pts_time":"{{pts}}","flags":"{{flags}}","pos":"48","data_hash":"MD5:e"}]}""";
        var runner = new Reads(one, one);

        var found = await new MediaProbe(runner).FirstKeyframeTimeAsync(path, 0);

        found.Should().Be(expected is { } seconds ? S(seconds) : null);
    }

    // T-394: a clip that starts between keyframes. A copy leaves out what comes ahead of the first one.
    [Fact]
    public async Task WhereAFileStartsBetweenKeyframes_TheFirstKeyframeAfterThatIsRead()
    {
        var path = Path.Combine(_dir, "mid.mp4");
        File.WriteAllText(path, "clip");
        var head = Packets(Packet(0.133, "___", 48, "p"));
        var runner = new Reads(head, Packets(Packet(0.133, "___", 48, "p"), Packet(2.5, "K__", 900, "k")));

        var found = await new MediaProbe(runner).FirstKeyframeTimeAsync(path, 0);

        found.Should().Be(S(2.5));
        runner.Asked[1].Should().ContainInOrder("-read_intervals", "%+60");
    }

    [Fact]
    public async Task WhereNoKeyframeComesInTheFirstMinute_TheWholeFileIsRead()
    {
        var path = Path.Combine(_dir, "long.mp4");
        File.WriteAllText(path, "clip");
        var none = Packets(Packet(0.133, "___", 48, "p"));
        var runner = new Grows(none, none, Packets(Packet(0.133, "___", 48, "p"), Packet(75, "K__", 900, "k")));

        var found = await new MediaProbe(runner).FirstKeyframeTimeAsync(path, 0);

        found.Should().Be(S(75));
        runner.Asked.Should().HaveCount(3);
    }

    /// <summary>Gives its answers one after another.</summary>
    private sealed class Grows(params string[] answers) : IFfprobeRunner
    {
        public List<IReadOnlyList<string>> Asked { get; } = new();

        public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
        {
            Asked.Add(args.ToList());
            return Task.FromResult(answers[Asked.Count - 1]);
        }
    }

    [Fact]
    public async Task TheFilterGoesOnTheMainPicturesStream_NotACovers()
    {
        var probe = new JointProbe { Video = new[] { Picture(0, 0, cover: true), Picture(1, 2) } };

        var runner = await JoinAsync(probe, 2);

        Filter(runner, ordinal: 1).Should().NotBeNull();
        Filter(runner).Should().BeNull();
    }

    [Theory]
    [InlineData("mpegts", 2)] // its split keeps one copy, and its positions were not measured
    [InlineData("avi", 2)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", 0)] // no reordering, so no picture is shown before its keyframe
    public async Task AJointThatCannotRepeatAKeyframe_IsNotRead(string container, int delay)
    {
        var probe = new JointProbe { Container = container, Video = new[] { Picture(0, delay) } };

        var runner = await JoinAsync(probe, 2);

        probe.Asked.Should().BeEmpty();
        Filter(runner).Should().BeNull();
        Durations(runner).Should().BeEmpty();
    }

    [Fact]
    public async Task AnUnknownReordering_IsAsked_AndAKeyframeAtTheStartOfTheClipBeforeIsLeft()
    {
        // The next clip would have to start where this one does: there is no length to give it.
        var probe = new JointProbe { Video = new[] { Picture(0, null) }, Find = _ => new RepeatedKeyframe(48, S(0), S(0)) };

        var runner = await JoinAsync(probe, 2);

        probe.Asked.Should().ContainSingle();
        Filter(runner).Should().BeNull();
        Durations(runner).Should().BeEmpty();
    }

    [Fact]
    public async Task OneClip_HasNoJoint()
    {
        var probe = new JointProbe();

        var runner = await JoinAsync(probe, 1);

        probe.Asked.Should().BeEmpty();
        Filter(runner).Should().BeNull();
    }
}
