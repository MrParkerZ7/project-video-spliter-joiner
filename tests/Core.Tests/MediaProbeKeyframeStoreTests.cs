using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-200 — the keyframe scans kept on disk between runs, and the bounded in-memory caches. Every store here lives in a
/// temp folder of the test's own: nothing is written to the user's app data.
/// </summary>
public sealed class MediaProbeKeyframeStoreTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-kfstore-" + Guid.NewGuid().ToString("N"));

    public MediaProbeKeyframeStoreTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    private string StoreFolder => Path.Combine(_dir, "store");

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static TimeSpan Seconds(double s) => TimeSpan.FromSeconds(s);

    private string NewFile(string name, string content = "not really a video")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private KeyframeDiskStore Store(string build = "build-1", int maxEntries = 256, long maxBytes = 32 * 1024 * 1024) =>
        new(StoreFolder, build, maxEntries, maxBytes);

    private string[] Entries() =>
        Directory.Exists(StoreFolder) ? Directory.GetFiles(StoreFolder, "*.json") : Array.Empty<string>();

    /// <summary>Probe, then scan: the order every screen of the app uses, and what gives the store its duration.</summary>
    private static async Task<IReadOnlyList<TimeSpan>> Load(MediaProbe probe, string file)
    {
        await probe.ProbeAsync(file);
        return await probe.GetKeyframesAsync(file);
    }

    // ---- kept between runs ------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_new_probe_over_the_same_store_gives_the_keyframes_and_points_with_no_ffprobe_run()
    {
        var file = NewFile("a.mkv");
        var first = new MediaProbe(new ScanRunner(), Store());
        var keyframes = await Load(first, file);
        var points = await first.GetKeyframeSeekPointsAsync(file);

        var runner = new ScanRunner();
        var second = new MediaProbe(runner, Store());

        (await second.GetKeyframesAsync(file)).Should().Equal(keyframes);
        (await second.GetKeyframeSeekPointsAsync(file)).Should().Equal(points);
        runner.TotalCalls.Should().Be(0);
        second.LastScanPath.Should().Be(KeyframeScanPath.Stored);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_longer_file_is_scanned_again()
    {
        var file = NewFile("a.mkv");
        await Load(new MediaProbe(new ScanRunner(), Store()), file);

        File.AppendAllText(file, "more");
        var runner = new ScanRunner();
        await new MediaProbe(runner, Store()).GetKeyframesAsync(file);

        runner.PacketCalls.Should().Be(1);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_later_write_time_is_scanned_again()
    {
        var file = NewFile("a.mkv");
        await Load(new MediaProbe(new ScanRunner(), Store()), file);

        File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddSeconds(5));
        var runner = new ScanRunner();
        await new MediaProbe(runner, Store()).GetKeyframesAsync(file);

        runner.PacketCalls.Should().Be(1);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task An_entry_written_by_another_build_is_not_read()
    {
        var file = NewFile("a.mkv");
        await Load(new MediaProbe(new ScanRunner(), Store("build-1")), file);

        var runner = new ScanRunner();
        await new MediaProbe(runner, Store("build-2")).GetKeyframesAsync(file);

        runner.PacketCalls.Should().Be(1);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task The_frame_scan_fallback_is_kept_too()
    {
        var file = NewFile("a.avi");
        var first = new MediaProbe(new ScanRunner { Packets = NoPackets }, Store());
        var keyframes = await Load(first, file);
        first.LastScanPath.Should().Be(KeyframeScanPath.Frames);

        var runner = new ScanRunner();
        var second = new MediaProbe(runner, Store());

        (await second.GetKeyframesAsync(file)).Should().Equal(keyframes);
        (await second.GetKeyframeSeekPointsAsync(file)).Should().BeNull("the frame scan reads no packets");
        runner.TotalCalls.Should().Be(0);
    }

    // T-340: where a stream copy starts is the first time in the FILE from its first keyframe on, not the smallest keyframe time: a file
    // whose clock starts again (two recordings joined), and one that starts between keyframes with a first keyframe that has no time.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("3.9__ 4K 4.1__ 6K 0K 2K", 4.0)]
    [InlineData("3.9__ -K 4.1__ 0K 2K 4K 6K", 4.1)]
    [InlineData("-K -K", null)]
    public async Task Where_a_stream_copy_starts_is_read_in_file_order_and_kept_with_the_list(string packets, double? expected)
    {
        var json = "{\"packets\":[" + string.Join(",", packets.Split(' ').Select(p =>
            p[0] == '-' ? "{\"flags\":\"K__\"}" : $"{{\"pts_time\":\"{p[..p.IndexOfAny(new[] { 'K', '_' })]}\",\"flags\":\"{(p.EndsWith('K') ? "K__" : "___")}\"}}")) + "]}";
        var file = NewFile("joined.mkv");
        var first = new MediaProbe(new ScanRunner { Packets = json }, Store());
        await first.ProbeAsync(file);
        var scanned = await first.GetKeyframesAndCopyStartAsync(file);
        scanned.CopyStart.Should().Be(expected is { } e ? Seconds(e) : null);

        var runner = new ScanRunner { Packets = json };
        var kept = await new MediaProbe(runner, Store()).GetKeyframesAndCopyStartAsync(file);
        kept.Keyframes.Should().Equal(scanned.Keyframes);
        kept.CopyStart.Should().Be(scanned.CopyStart);
        runner.TotalCalls.Should().Be(0, "it is kept with the list");
    }

    // T-445: where the picture's decoding time stops running on, and a picture with no time. One packet a word, "decode:shown";
    // "-" leaves a time out. Only a step back of over 0.1 s, or one of over an hour ahead, that the next packet goes on from
    // is a clock started again: one damaged time is not.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("0:0 1:1 2:2", null, false)]
    [InlineData("10:10 11:11 12:12 10.5:10.5 11.5:11.5", 2.0, false)]
    [InlineData("1:1 2:2 1.95:1.95 2.05:2.05", null, false)]
    [InlineData("0.5:0.5 0.8:0.8 0.5:0.5 0.54:0.54", 0.3, false)]
    [InlineData("0:0 1:1 2:2 1:1 2.08:2.08 2.12:2.12", null, false)]
    [InlineData("1:1 9000:9000 1.08:1.08 1.12:1.12", null, false)]
    [InlineData("0:0 1:1 2:2 1:1", null, false)]
    [InlineData("0.5:0.5 1.5:1.5 95444:95444 95445:95445", 1.0, false)]
    [InlineData("0:0 1:1 900:900", null, false)]
    [InlineData("0:0 -:- 2:2 1:1 1.04:1.04", 2.0, true)]
    [InlineData("0:0 1:- 2:2", null, true)]
    public async Task What_the_clock_does_is_read_with_the_list_and_kept(string packets, double? breaks, bool untimed)
    {
        var json = "{\"packets\":[" + string.Join(",", packets.Split(' ').Select(p =>
        {
            var times = p.Split(':');
            var fields = new List<string> { "\"flags\":\"K__\"" };
            if (times[0] != "-")
            {
                fields.Add($"\"dts_time\":\"{times[0]}\"");
            }

            if (times[1] != "-")
            {
                fields.Add($"\"pts_time\":\"{times[1]}\"");
            }

            return "{" + string.Join(",", fields) + "}";
        })) + "]}";
        var file = NewFile("a.vob");
        var expected = new ClipClock(breaks is { } b ? Seconds(b) : null, untimed);
        var first = new MediaProbe(new ScanRunner { Packets = json, Duration = 1 }, Store());
        await first.ProbeAsync(file);

        (await first.GetClipClockAsync(file)).Should().Be(expected);

        var runner = new ScanRunner { Packets = json };
        var second = new MediaProbe(runner, Store());
        (await second.GetClipClockAsync(file)).Should().Be(expected);
    }

    // ---- what is not kept -------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_frame_scan_after_a_failed_packet_query_is_not_kept()
    {
        var file = NewFile("a.ts");
        var first = new MediaProbe(new ScanRunner { PacketsFail = true }, Store());

        (await Load(first, file)).Should().NotBeEmpty("this run still uses what the frame scan read");

        first.LastScanPath.Should().Be(KeyframeScanPath.Frames);
        Entries().Should().BeEmpty("a one-off failure must not cost the file its seek points for good");
    }

    // The file's own start and duration decide the end. Only Matroska states an end time; the others state a length.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("flv", 1000, 600, new double[] { 1000, 1002, 1004, 1006 }, false)]       // cut short, and starting late
    [InlineData("flv", 1000, 8, new double[] { 1000, 1002, 1004, 1006 }, true)]
    [InlineData("mpegts", 100, 8, new double[] { 100, 102, 104, 106 }, true)]
    [InlineData("mpegts", -14, 20, new double[] { -14, -8, -2, 4 }, true)]               // timestamps that wrap
    [InlineData("matroska,webm", 5, 15, new double[] { 5, 7, 9, 11, 13 }, true)]
    public async Task The_end_is_found_from_the_files_own_start(
        string container, double start, double duration, double[] keyframes, bool kept)
    {
        var file = NewFile("late.bin");
        var runner = new ScanRunner { Container = container, Start = start, Duration = duration, Packets = Packets(keyframes) };

        await Load(new MediaProbe(runner, Store()), file);

        Entries().Should().HaveCount(kept ? 1 : 0);
    }


    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_list_that_stops_well_short_of_the_end_is_not_kept()
    {
        var file = NewFile("cut-short.mkv");

        var keyframes = await Load(new MediaProbe(new ScanRunner { Duration = 600 }, Store()), file);

        keyframes.Should().HaveCount(4, "the scan's answer is still used this run");
        Entries().Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_file_that_was_never_probed_is_not_kept()
    {
        var file = NewFile("a.mkv");

        await new MediaProbe(new ScanRunner(), Store()).GetKeyframesAsync(file);

        Entries().Should().BeEmpty("without a duration the list cannot be shown to reach the end");
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task An_empty_list_is_not_kept()
    {
        var file = NewFile("audio-only.mkv");

        var keyframes = await Load(new MediaProbe(new ScanRunner { Packets = NoPackets, NoFrames = true }, Store()), file);

        keyframes.Should().BeEmpty();
        Entries().Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_failed_scan_keeps_nothing()
    {
        var file = NewFile("a.mkv");
        var probe = new MediaProbe(new ScanRunner { PacketsFail = true, FramesFail = true }, Store());
        await probe.ProbeAsync(file);

        var scan = () => probe.GetKeyframesAsync(file);

        await scan.Should().ThrowAsync<FfprobeException>();
        Entries().Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_sample_table_result_is_not_kept()
    {
        var file = NewFile("a.mp4");
        var runner = new ScanRunner { Packets = Packets(0, 2), Duration = 4 };
        var probe = new MediaProbe(runner, Store())
        {
            KeyframeIndexReader = (_, _) => new SampleTableKeyframes(new[] { Seconds(0), Seconds(2) }, 0),
        };

        await Load(probe, file);

        probe.LastScanPath.Should().Be(KeyframeScanPath.Index);
        Entries().Should().BeEmpty("the table already costs milliseconds");
    }

    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(10, 0, true)]    // the last gap is as long as the others
    [InlineData(14, 0, true)]    // the longest gap plus the 2 s allowance, exactly
    [InlineData(14.5, 0, false)] // past it
    [InlineData(600, 0, false)]
    [InlineData(10, 100, true)]  // a transport stream starts late: its times are counted from its own start
    [InlineData(6, 0, true)]     // the last keyframe 2 s past the stated length: the allowance again
    [InlineData(5, 0, false)]    // further past it than that: the two do not describe the same timeline
    public void A_list_reaches_the_end_within_its_longest_gap_plus_two_seconds(double duration, double start, bool reaches)
    {
        var keyframes = new[] { Seconds(start), Seconds(start + 2), Seconds(start + 6), Seconds(start + 8) };

        MediaProbe.ReachesTheEnd(keyframes, Seconds(duration), Seconds(start)).Should().Be(reaches);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(new double[] { 0, 20, 40 }, 60, true)]
    [InlineData(new double[] { 0, 600, 602 }, 632, true)]   // the last stretch is within 30 s + 2 s
    [InlineData(new double[] { 0, 600, 602 }, 700, false)]  // one long still stretch earlier excuses nothing at the end
    public void One_long_gap_excuses_no_more_than_thirty_seconds_at_the_end(double[] keyframes, double duration, bool reaches)
    {
        var times = keyframes.Select(Seconds).ToArray();

        MediaProbe.ReachesTheEnd(times, Seconds(duration), TimeSpan.Zero).Should().Be(reaches);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void No_keyframes_or_no_duration_never_reaches_the_end()
    {
        MediaProbe.ReachesTheEnd(Array.Empty<TimeSpan>(), Seconds(10), TimeSpan.Zero).Should().BeFalse();
        MediaProbe.ReachesTheEnd(new[] { TimeSpan.Zero }, TimeSpan.Zero, TimeSpan.Zero).Should().BeFalse();
    }

    // ---- a bad store is a miss, never an error -----------------------------------------------

    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"v":1,"k":[0,200""")]                        // cut off half way
    [InlineData("""{"v":2,"k":[0,20000000],"s":[]}""")]         // another format
    [InlineData("""{"v":1,"k":[],"s":[]}""")]
    [InlineData("""{"v":1,"k":[20000000,0],"s":[]}""")]         // out of order
    [InlineData("""{"v":1,"k":[0,0],"s":[]}""")]                // not distinct
    [InlineData("""{"v":1,"k":[0,20000000],"s":[0]}""")]        // half a point
    [InlineData("""{"v":1,"k":[0,20000000],"s":[5,0,5,0]}""")]  // points out of order
    [InlineData("""{"v":1,"k":[0,20000000]}""")]
    [InlineData("null")]
    public async Task A_bad_entry_is_scanned_over_and_written_again(string content)
    {
        var file = NewFile("a.mkv");
        var keyframes = await Load(new MediaProbe(new ScanRunner(), Store()), file);
        var entry = Entries().Should().ContainSingle().Subject;
        File.WriteAllText(entry, content);

        var runner = new ScanRunner();
        (await Load(new MediaProbe(runner, Store()), file)).Should().Equal(keyframes);
        runner.PacketCalls.Should().Be(1);

        var after = new ScanRunner();
        (await new MediaProbe(after, Store()).GetKeyframesAsync(file)).Should().Equal(keyframes);
        after.TotalCalls.Should().Be(0, "the scan replaced the bad entry");
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_store_folder_that_cannot_be_made_changes_nothing_but_the_keeping()
    {
        var file = NewFile("a.mkv");
        File.WriteAllText(StoreFolder, "a file where the folder should be");
        var probe = new MediaProbe(new ScanRunner(), Store());

        (await Load(probe, file)).Should().HaveCount(4);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task An_entry_held_open_by_another_program_is_a_miss()
    {
        var file = NewFile("a.mkv");
        await Load(new MediaProbe(new ScanRunner(), Store()), file);
        using var held = new FileStream(Entries()[0], FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var runner = new ScanRunner();
        (await Load(new MediaProbe(runner, Store()), file)).Should().HaveCount(4);
        runner.PacketCalls.Should().Be(1);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_bad_entry_is_deleted_even_when_nothing_replaces_it()
    {
        var file = NewFile("a.mkv");
        await Load(new MediaProbe(new ScanRunner(), Store()), file);
        File.WriteAllText(Entries()[0], "not json");

        await new MediaProbe(new ScanRunner(), Store()).GetKeyframesAsync(file); // no probe, so nothing is kept

        Entries().Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task The_store_is_read_and_written_off_the_callers_context()
    {
        var file = NewFile("a.mkv");
        var store = Store();
        var contexts = new List<SynchronizationContext?>();
        store.BeforeIoForTest = () =>
        {
            lock (contexts)
            {
                contexts.Add(SynchronizationContext.Current);
            }
        };
        var probe = new MediaProbe(new ScanRunner(), store);
        await probe.ProbeAsync(file);
        var ui = new MarkingContext();
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(ui);
        Task<IReadOnlyList<TimeSpan>> scan;
        try
        {
            scan = probe.GetKeyframesAsync(file); // as a screen starts it, from the UI thread
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }

        await scan;

        contexts.Should().HaveCount(2, "one read and one write").And.NotContain(ui);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_read_only_entry_still_answers_and_one_that_cannot_be_replaced_is_only_a_miss()
    {
        var file = NewFile("a.mkv");
        var keyframes = await Load(new MediaProbe(new ScanRunner(), Store()), file);
        var entry = Entries()[0];
        File.SetAttributes(entry, FileAttributes.ReadOnly);
        try
        {
            var runner = new ScanRunner();
            (await new MediaProbe(runner, Store()).GetKeyframesAsync(file)).Should().Equal(keyframes);
            runner.TotalCalls.Should().Be(0, "its write time cannot be refreshed, which costs only its place in the queue");

            File.SetAttributes(entry, FileAttributes.Normal);
            File.WriteAllText(entry, "not json");
            File.SetAttributes(entry, FileAttributes.ReadOnly);

            (await Load(new MediaProbe(new ScanRunner(), Store()), file)).Should().Equal(keyframes);
            Directory.GetFiles(StoreFolder).Should().ContainSingle("no temp file is left when the write is refused");
        }
        finally
        {
            File.SetAttributes(entry, FileAttributes.Normal);
        }
    }

    // ---- bounds on disk ---------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_temp_file_left_behind_for_an_hour_goes_and_a_fresh_one_stays()
    {
        Directory.CreateDirectory(StoreFolder);
        var name = new string('A', 64) + ".json.";
        var abandoned = Path.Combine(StoreFolder, name + new string('1', 32) + ".tmp");
        var fresh = Path.Combine(StoreFolder, name + new string('2', 32) + ".tmp");
        File.WriteAllText(abandoned, "x");
        File.WriteAllText(fresh, "x");
        File.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddHours(-2));

        await Load(new MediaProbe(new ScanRunner(), Store()), NewFile("1.mkv"));

        File.Exists(abandoned).Should().BeFalse();
        File.Exists(fresh).Should().BeTrue("another instance may be writing it now");
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Past_the_entry_limit_the_least_recently_used_entry_goes()
    {
        var files = new[] { NewFile("1.mkv"), NewFile("2.mkv"), NewFile("3.mkv") };
        var store = Store(maxEntries: 2);
        await Load(new MediaProbe(new ScanRunner(), store), files[0]);
        var first = Entries().Single();
        await Load(new MediaProbe(new ScanRunner(), store), files[1]);
        var second = Entries().Single(e => e != first);
        File.SetLastWriteTimeUtc(first, DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(second, DateTime.UtcNow.AddHours(-1));

        // Using the older one makes it the newer one.
        await new MediaProbe(new ScanRunner(), store).GetKeyframesAsync(files[0]);
        await Load(new MediaProbe(new ScanRunner(), store), files[2]);

        Entries().Should().HaveCount(2);
        File.Exists(first).Should().BeTrue("it was read last");
        File.Exists(second).Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Past_the_byte_limit_old_entries_go()
    {
        var store = Store(maxBytes: 1);

        await Load(new MediaProbe(new ScanRunner(), store), NewFile("1.mkv"));

        Entries().Should().BeEmpty("one entry is already over a limit of one byte");
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Only_the_stores_own_files_are_ever_deleted()
    {
        Directory.CreateDirectory(StoreFolder);
        var stranger = Path.Combine(StoreFolder, "settings.json");
        var strangerTemp = Path.Combine(StoreFolder, "work.tmp");
        File.WriteAllText(stranger, "{}");
        File.WriteAllText(strangerTemp, "x");
        File.SetLastWriteTimeUtc(stranger, DateTime.UtcNow.AddDays(-30));
        File.SetLastWriteTimeUtc(strangerTemp, DateTime.UtcNow.AddDays(-30));

        await Load(new MediaProbe(new ScanRunner(), Store(maxEntries: 1)), NewFile("1.mkv"));
        await Load(new MediaProbe(new ScanRunner(), Store(maxEntries: 1)), NewFile("2.mkv"));

        File.Exists(stranger).Should().BeTrue();
        File.Exists(strangerTemp).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task No_path_of_a_users_file_is_written_in_plain_text()
    {
        var file = NewFile("holiday-with-grandma.mkv");

        await Load(new MediaProbe(new ScanRunner(), Store()), file);

        var entry = Entries().Should().ContainSingle().Subject;
        Path.GetFileName(entry).Should().MatchRegex("^[0-9A-F]{64}\\.json$");
        File.ReadAllText(entry, Encoding.UTF8).Should().NotContain("grandma");
        Directory.GetFiles(StoreFolder).Should().ContainSingle("no temp file is left behind");
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void The_default_folder_is_under_the_local_app_data_unless_redirected()
    {
        KeyframeDiskStore.DefaultFolderOverride.Should().BeNull("this assembly never redirects it, and never writes it");

        KeyframeDiskStore.DefaultFolder().Should().Be(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VideoSplitJoiner", "keyframes"));
    }

    // ---- bounded in memory ------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(1, 3)]
    [InlineData(2, 2)]
    public async Task An_evicted_file_is_scanned_again(int capacity, int scans)
    {
        var (a, b) = (NewFile("a.mkv"), NewFile("b.mkv"));
        var runner = new ScanRunner();
        var probe = new MediaProbe(runner, store: null, scanCapacity: capacity, probeCapacity: 8);

        await probe.GetKeyframesAsync(a);
        await probe.GetKeyframesAsync(b);
        await probe.GetKeyframesAsync(a);

        runner.PacketCalls.Should().Be(scans);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Seek_points_are_evicted_with_their_keyframes_never_apart()
    {
        var (a, b) = (NewFile("a.mkv"), NewFile("b.mkv"));
        var probe = new MediaProbe(new ScanRunner(), store: null, scanCapacity: 1, probeCapacity: 8);
        var first = await probe.GetKeyframeSeekPointsAsync(a);

        await probe.GetKeyframesAsync(b);

        (await probe.GetKeyframeSeekPointsAsync(a)).Should().NotBeNull().And.Equal(first);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Seek_points_come_from_their_own_scan_even_if_it_is_evicted_before_the_answer()
    {
        var (a, b) = (NewFile("a.mkv"), NewFile("b.mkv"));
        var store = Store();
        var probe = new MediaProbe(new ScanRunner(), store, scanCapacity: 1, probeCapacity: 8);
        await probe.ProbeAsync(a);
        var evicted = 0;
        store.BeforeIoForTest = () =>
        {
            // The second store call of a's scan is its write, after the list is in memory: b takes its place there.
            if (Interlocked.Increment(ref evicted) == 2)
            {
                probe.GetKeyframesAsync(b).GetAwaiter().GetResult();
            }
        };

        var points = await probe.GetKeyframeSeekPointsAsync(a);

        evicted.Should().BeGreaterThan(2, "b's scan ran inside a's");
        points.Should().HaveCount(4);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(1, 3)]
    [InlineData(2, 2)]
    public async Task An_evicted_file_is_probed_again(int capacity, int probes)
    {
        var (a, b) = (NewFile("a.mkv"), NewFile("b.mkv"));
        var runner = new ScanRunner();
        var probe = new MediaProbe(runner, store: null, scanCapacity: 8, probeCapacity: capacity);

        await probe.ProbeAsync(a);
        await probe.ProbeAsync(b);
        await probe.ProbeAsync(a);

        runner.MetadataCalls.Should().Be(probes);
    }

    // ---- on a real file ---------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-004")]
    [SkippableTheory]
    [InlineData("mkv")]
    [InlineData("ts")]
    public async Task On_a_real_file_a_second_run_reads_the_stored_scan(string container)
    {
        if (FfmpegTestBinaries.SkipIfMissing(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe")
            || FfmpegTestBinaries.SkipIfMissing(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg"))
        {
            return;
        }

        var file = Path.Combine(_dir, "real." + container);
        MakeVideo(file);
        var runner = ProbeCountingFfprobeRunner.Over(
            new FfprobeRunner(new FfmpegBinaryLocator(ffprobeOverride: FfmpegTestBinaries.Ffprobe)));
        var first = new MediaProbe(runner, Store());
        var keyframes = await Load(first, file);
        var points = await first.GetKeyframeSeekPointsAsync(file);
        keyframes.Should().HaveCount(6);
        first.LastScanPath.Should().Be(KeyframeScanPath.Packets);

        var after = new ScanRunner();
        var second = new MediaProbe(after, Store());

        (await second.GetKeyframesAsync(file)).Should().Equal(keyframes);
        (await second.GetKeyframeSeekPointsAsync(file)).Should().Equal(points);
        after.TotalCalls.Should().Be(0);
    }

    private static void MakeVideo(string path)
    {
        var start = new ProcessStartInfo(FfmpegTestBinaries.FfmpegRequired)
        {
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[]
                 {
                     "-v", "error", "-f", "lavfi", "-i", "testsrc=size=160x120:rate=30:duration=12",
                     "-c:v", "mpeg4", "-g", "60", "-bf", "0", "-y", path,
                 })
        {
            start.ArgumentList.Add(arg);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, error);
    }

    private static string Packets(params double[] times) =>
        "{\"packets\":[" + string.Join(",", times.Select(t =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{{\"pts_time\":\"{t:0.000000}\",\"dts_time\":\"{t:0.000000}\",\"flags\":\"K__\"}}"))) + "]}";

    /// <summary>A stand-in for the UI's context: what it runs sees it as the current one.</summary>
    private sealed class MarkingContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) => ThreadPool.QueueUserWorkItem(_ =>
        {
            SetSynchronizationContext(this);
            try
            {
                d(state);
            }
            finally
            {
                SetSynchronizationContext(null);
            }
        });
    }

    private const string NoPackets = """{"packets":[]}""";

    /// <summary>ffprobe by script: a Matroska probe of <see cref="Duration"/> seconds, keyframes, and a count of each query.</summary>
    private sealed class ScanRunner : IFfprobeRunner
    {
        private int _metadata;
        private int _packets;
        private int _frames;

        public double Duration { get; init; } = 8;

        public double? Start { get; init; }

        public string Container { get; init; } = "matroska,webm";

        public string Packets { get; init; } = MediaProbeKeyframeStoreTests.Packets(0, 2, 4, 6);

        public bool PacketsFail { get; init; }

        public bool FramesFail { get; init; }

        public bool NoFrames { get; init; }

        public int MetadataCalls => Volatile.Read(ref _metadata);

        public int PacketCalls => Volatile.Read(ref _packets);

        public int TotalCalls => MetadataCalls + PacketCalls + Volatile.Read(ref _frames);

        public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
        {
            var list = args.ToList();
            if (list.Contains("-show_format"))
            {
                Interlocked.Increment(ref _metadata);
                var format = Start is { } start
                    ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Container}\",\"start_time\":\"{start:0.000000}")
                    : Container;
                return Task.FromResult(ProbeCountingFfprobeRunner.MetadataJson(Duration).Replace("mov,mp4,m4a,3gp,3g2,mj2", format));
            }

            if (list.Contains("-show_packets"))
            {
                Interlocked.Increment(ref _packets);
                return PacketsFail ? Task.FromException<string>(new FfprobeException(1, new[] { "no packets" })) : Task.FromResult(Packets);
            }

            Interlocked.Increment(ref _frames);
            return FramesFail
                ? Task.FromException<string>(new FfprobeException(1, new[] { "no frames" }))
                : Task.FromResult(NoFrames
                    ? """{"frames":[]}"""
                    : """{"frames":[{"pts_time":"0.000000","key_frame":1},{"pts_time":"4.000000","key_frame":1}]}""");
        }
    }
}
