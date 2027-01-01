using System.Globalization;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using Xunit;
using B = VideoSplitJoiner.Core.Tests.MatroskaBuilder;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-369 — <see cref="MediaProbe"/> with a Matroska file's Cues, on built files and a fake ffprobe: the same two windows check the
/// list, it is not kept on disk, it has no decoding times, and a keyframe's lag is read on its own from far enough back.
/// </summary>
[Trait("serves-spec", "SPEC-004")]
public sealed class MediaProbeCuesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-cues-" + Guid.NewGuid().ToString("N"));

    public MediaProbeCuesTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best-effort */ }
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static readonly TimeSpan[] CueList = { S(0), S(1), S(2) };

    private const string Head = """{"packets":[{"pts_time":"0.000000","flags":"K__"},{"pts_time":"0.500000","flags":"___"},{"pts_time":"1.000000","flags":"K__"}]}""";

    private const string Tail = """{"packets":[{"pts_time":"2.000000","flags":"K__"},{"pts_time":"2.100000","flags":"___"}]}""";

    private const string FullScan = """{"packets":[{"pts_time":"0.000000","flags":"K__"},{"pts_time":"1.000000","flags":"K__"},{"pts_time":"2.000000","flags":"K__"},{"pts_time":"3.000000","flags":"K__"}]}""";

    private static AnchorFakeFfprobeRunner Fake(string head = Head, string tail = Tail) =>
        new() { HeadJson = head, TailJson = tail, FullScanJson = FullScan };

    private string NewFile(B? builder = null, string name = "clip.mkv")
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + name);
        File.WriteAllBytes(path, (builder ?? new B()).Build());
        return path;
    }

    [Fact]
    public async Task CuesAndBothWindowsAgree_TheCuesListIsUsed_AndNothingElseIsRead()
    {
        var fake = Fake();
        var probe = new MediaProbe(fake);
        var path = NewFile();

        var keyframes = await probe.GetKeyframesAsync(path);

        keyframes.Should().Equal(CueList);
        probe.LastScanPath.Should().Be(KeyframeScanPath.Cues);
        fake.Runs.Should().HaveCount(2, "the only ffprobe runs are the two anchor windows");
        fake.HeadInterval.Should().Be("%1.001");
        fake.TailInterval.Should().Be("2.001%1000000000");
        (await probe.GetKeyframeSeekPointsAsync(path)).Should().BeNull("the Cues hold no decoding times");
        (await probe.GetKeyframesAndCopyStartAsync(path)).CopyStart.Should().BeNull();
        fake.Runs.Should().HaveCount(2, "all from the one cached scan");
    }

    [Fact]
    public async Task AnAv1FilesTailWindow_StartsOneKeyframeEarlier()
    {
        var fake = Fake(tail: """{"packets":[{"pts_time":"1.000000","flags":"K__"},{"pts_time":"2.000000","flags":"K__"}]}""");
        var probe = new MediaProbe(fake);

        await probe.GetKeyframesAsync(NewFile(new B { TrackEntries = new() { B.Video(1, "V_AV1") } }));

        fake.TailInterval.Should().Be("1.001%1000000000");
        probe.LastScanPath.Should().Be(KeyframeScanPath.Cues);
    }

    [Theory]
    [InlineData("head")]
    [InlineData("tail")]
    public async Task AWindowThatDisagrees_RunsTheWholeFileScan(string end)
    {
        var other = """{"packets":[{"pts_time":"0.000000","flags":"K__"},{"pts_time":"1.500000","flags":"K__"}]}""";
        var fake = end == "head" ? Fake(head: other) : Fake(tail: other);
        var probe = new MediaProbe(fake);

        var keyframes = await probe.GetKeyframesAsync(NewFile());

        keyframes.Should().Equal(S(0), S(1), S(2), S(3));
        probe.LastScanPath.Should().Be(KeyframeScanPath.Packets);
        fake.FullScanRuns.Should().Be(1);
    }

    [Fact]
    public async Task ADeclinedMatroskaFile_RunsTheWholeFileScan_WithNoWindow()
    {
        var fake = Fake();
        var probe = new MediaProbe(fake);

        await probe.GetKeyframesAsync(NewFile(new B { MuxingApp = "Chrome" }));

        probe.LastScanPath.Should().Be(KeyframeScanPath.Packets);
        fake.Runs.Should().ContainSingle();
    }

    [Fact]
    public async Task ACuesList_IsNotKeptOnDisk_AndTheNextRunReadsTheCuesAgain()
    {
        var folder = Path.Combine(_dir, "store");
        var path = NewFile();

        await new MediaProbe(Fake(), new KeyframeDiskStore(folder, "t369", 16, 1_000_000)).GetKeyframesAsync(path);

        (Directory.Exists(folder) ? Directory.GetFiles(folder) : Array.Empty<string>()).Should().BeEmpty();
        var again = new MediaProbe(Fake(), new KeyframeDiskStore(folder, "t369", 16, 1_000_000));
        await again.GetKeyframesAsync(path);
        again.LastScanPath.Should().Be(KeyframeScanPath.Cues);
    }

    [Fact]
    public async Task AMatroskaFileUnderAnMp4Name_IsReadByItsBytes_AndADeclineSaysItsReason()
    {
        var logs = Path.Combine(_dir, "logs");
        var probe = new MediaProbe(Fake(), scanLog: new KeyframeScanLog(logs));

        await probe.GetKeyframesAsync(NewFile(name: "named.mp4"));
        probe.LastScanPath.Should().Be(KeyframeScanPath.Cues);
        File.Exists(new KeyframeScanLog(logs).LogPath).Should().BeFalse("the list came from the index");

        await probe.GetKeyframesAsync(NewFile(new B { WithCues = false }, "named.mp4"));
        File.ReadAllText(new KeyframeScanLog(logs).LogPath).Should().Contain("path=packets").And.Contain("reason=no Cues element");
    }

    // ---- A keyframe's lag, read on its own ------------------------------------------------------------------------------------

    /// <summary>
    /// ffprobe's answers for a file of a keyframe every <paramref name="group"/> packets, 0.1 s apart, each shown 0.2 s after it is
    /// decoded: an interval's read starts on the keyframe at or before its start (no start: the file's), ends before the first
    /// packet past its end, and its first two packets have no decoding time.
    /// </summary>
    private sealed class SeekingFfprobe : IFfprobeRunner
    {
        private readonly int _group;
        private readonly int _packets;

        public SeekingFfprobe(int group, int packets = 200) => (_group, _packets) = (group, packets);

        public bool NoDecodingTimes { get; init; }

        public bool Fails { get; set; }

        public List<string> Reads { get; } = new();

        public TimeSpan Keyframe(int number) => S(number * _group * 0.1);

        public int Keyframes => ((_packets - 1) / _group) + 1;

        public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
        {
            var list = args.ToList().ToList();
            var interval = list[list.IndexOf("-read_intervals") + 1];
            Reads.Add(interval);
            if (Fails)
            {
                throw new FfprobeException(1, new[] { "no" });
            }

            var ends = interval.Split('%');
            var from = ends[0].Length == 0 ? 0 : (int)Math.Floor((double.Parse(ends[0], CultureInfo.InvariantCulture) * 10) + 1e-6);
            var start = Math.Min(from, _packets - 1) / _group * _group;
            var last = (int)Math.Min(_packets - 1, Math.Floor((double.Parse(ends[1], CultureInfo.InvariantCulture) * 10) + 1e-6));
            return Task.FromResult(Json(start, last - start + 1));
        }

        private string Json(int start, int count)
        {
            var packets = Enumerable.Range(start, Math.Max(0, count)).Select(i =>
            {
                var decoded = NoDecodingTimes || i - start < 2
                    ? "N/A"
                    : ((i * 0.1) - 0.2).ToString("F6", CultureInfo.InvariantCulture);
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $$"""{"pts_time":"{{i * 0.1:F6}}","dts_time":"{{decoded}}","flags":"{{(i % _group == 0 ? "K__" : "___")}}"}""");
            });
            return "{\"packets\":[" + string.Join(',', packets) + "]}";
        }

        public string Cues(string path)
        {
            var builder = new B { CuePoints = Enumerable.Range(0, Keyframes).Select(k => ((ulong)(k * _group * 100), 1ul, (ulong?)null)).ToList() };
            File.WriteAllBytes(path, builder.Build());
            return path;
        }
    }

    // The lag question alone: the scan and its two windows are run first, and left out of the reads.
    private async Task<TimeSpan?> LagAsync(SeekingFfprobe ffprobe, TimeSpan keyframe)
    {
        var probe = new MediaProbe(ffprobe);
        var path = ffprobe.Cues(Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".mkv"));
        var fails = ffprobe.Fails;
        ffprobe.Fails = false;
        await probe.GetKeyframesAsync(path);
        probe.LastScanPath.Should().Be(KeyframeScanPath.Cues, "precondition");
        ffprobe.Reads.Clear();
        ffprobe.Fails = fails;
        return await probe.GetKeyframeLagAsync(path, keyframe);
    }

    [Fact]
    public async Task ALag_IsReadFromTheKeyframeBefore_WhenItHoldsEnoughPacketsBefore()
    {
        var ffprobe = new SeekingFfprobe(group: 30);

        (await LagAsync(ffprobe, ffprobe.Keyframe(3))).Should().Be(S(0.2));

        ffprobe.Reads.Should().Equal(new[] { "6%9.001" }, "one read, from the keyframe before it to just past it");
    }

    [Fact]
    public async Task ALag_IsReadFromFurtherBack_WhileTheGroupsBeforeAreShort()
    {
        var ffprobe = new SeekingFfprobe(group: 2);

        (await LagAsync(ffprobe, ffprobe.Keyframe(40))).Should().Be(S(0.2));

        ffprobe.Reads.Should().Equal(new[] { "7.8%8.001", "7.2%8.001", "4.8%8.001" }, "1, 4, then 16 keyframes back");
    }

    [Fact]
    public async Task ALagNearTheFilesStart_IsReadFromTheStart()
    {
        var ffprobe = new SeekingFfprobe(group: 2);

        (await LagAsync(ffprobe, ffprobe.Keyframe(2))).Should().Be(S(0.2));

        ffprobe.Reads.Last().Should().Be("%0.401", "a read with no start begins at the file's");
    }

    [Fact]
    public async Task ALag_IsNull_WhenItCannotBeSaid()
    {
        var ffprobe = new SeekingFfprobe(group: 30);
        (await LagAsync(ffprobe, S(4.5))).Should().BeNull("no keyframe of the list is there");
        (await LagAsync(new SeekingFfprobe(group: 30) { NoDecodingTimes = true }, ffprobe.Keyframe(3))).Should().BeNull();
        (await LagAsync(new SeekingFfprobe(group: 30) { Fails = true }, ffprobe.Keyframe(3))).Should().BeNull();
        (await new MediaProbe(ffprobe).GetKeyframeLagAsync(Path.Combine(_dir, "absent.mkv"), S(1))).Should().BeNull();
        (await new MediaProbe(ffprobe).GetKeyframeLagAsync(" ", S(1))).Should().BeNull();
    }

    [Fact]
    public async Task ACancelledLagQuestion_Throws()
    {
        var ffprobe = new SeekingFfprobe(group: 30);
        var path = ffprobe.Cues(Path.Combine(_dir, "cancel.mkv"));

        var act = async () => await new MediaProbe(ffprobe).GetKeyframeLagAsync(path, ffprobe.Keyframe(3), new CancellationToken(canceled: true));

        await act.Should().ThrowAsync<OperationCanceledException>();
    }
}
