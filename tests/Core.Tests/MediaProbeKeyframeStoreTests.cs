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

    // T-445: where the picture's decoding time stops running on (and the least it goes back, T-447), and a picture with no time. One packet a word, "decode:shown";
    // "-" leaves a time out. Only a step back of over 0.1 s, or one of over an hour ahead, that the next packet goes on from
    // is a clock started again: one damaged time is not.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("0:0 1:1 2:2", null, null, false)]
    [InlineData("10:10 11:11 12:12 10.5:10.5 11.5:11.5", 2.0, 1.5, false)]
    [InlineData("1:1 2:2 1.95:1.95 2.05:2.05", null, null, false)]
    [InlineData("0.5:0.5 0.8:0.8 0.5:0.5 0.54:0.54", 0.3, 0.3, false)]
    [InlineData("0:0 1:1 2:2 1:1 2.08:2.08 2.12:2.12", null, null, false)]
    [InlineData("1:1 9000:9000 1.08:1.08 1.12:1.12", null, null, false)]
    [InlineData("0:0 1:1 2:2 1:1", null, null, false)]
    [InlineData("0.5:0.5 1.5:1.5 95444:95444 95445:95445", 1.0, null, false)]
    [InlineData("0:0 12:12 0.1:0.1 5:5 0.3:0.3 0.4:0.4", 12.0, 4.7, false)]  // two restarts: the shorter step back
    [InlineData("0:0 1:1 900:900", null, null, false)]
    [InlineData("0:0 -:- 2:2 1:1 1.04:1.04", 2.0, 1.0, true)]
    [InlineData("0:0 1:- 2:2", null, null, true)]
    public async Task What_the_clock_does_is_read_with_the_list_and_kept(string packets, double? breaks, double? back, bool untimed)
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
        var expected = new ClipClock(breaks is { } b ? Seconds(b) : null, untimed, back is { } s ? Seconds(s) : null);
        var first = new MediaProbe(new ScanRunner { Packets = json, Duration = 1 }, Store());
        await first.ProbeAsync(file);

        (await first.GetClipClockAsync(file)).Should().Be(expected);

        var runner = new ScanRunner { Packets = json };
        var second = new MediaProbe(runner, Store());
        (await second.GetClipClockAsync(file)).Should().Be(expected);
    }

    // T-447: a step ahead of the picture's decoding time is a jump where the sound jumps with it: a gap in the sound of over
    // 10.5 s that leaves at most 9.5 s of the step with sound, which ffmpeg can mend. One time a word, for picture and sound.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("0 1 2 602 603", "0 1 2 602 603", 2.0, 600.0)]            // the sound jumps with the picture
    [InlineData("0 1 2 602 603", "0 1 2 2.9 601.2 602 603", 2.0, 600.0)]  // sound stored a little apart from its pictures
    [InlineData("0 1 2 22 23", "0 5 10 15 20 23", null, null)]            // it runs on: a picture that stands still
    [InlineData("0 1 2 602 603", "", null, null)]                         // no sound: nothing tells
    [InlineData("0 1 2 602 603", "0 1 2", null, null)]                    // the sound ended before the step
    [InlineData("0 1 2 602 603", "602 603", null, null)]                  // it starts after the step
    [InlineData("0 1 2 12 13", "0 1 2 12 13", null, null)]                // 10 s is a running clock still
    [InlineData("0 1 2 3700 3701", "0 1 2 3700 3701", null, null)]        // over an hour: a clock that started again
    [InlineData("0 30 31 631 632", "0 5 10 15 20 25 30 31 631 632", 31.0, 600.0)] // past a still, to the jump
    [InlineData("0 1 2 602 603", "0 1 2 3 4 5 602 603", 2.0, 600.0)]      // the sound runs on a little past its picture
    [InlineData("0 1 2 602 603", "0 1 2 598 600 601 602 603", 2.0, 600.0)] // and the later one runs a little ahead
    [InlineData("0 1 2 22 23", "0 1 2 8 14 20 22 23", null, null)]        // short gaps in the sound under a still
    [InlineData("0 1 2 16 17", "0 1 2 3 4 5 6 14 16 17", null, null)]     // a sound gap ffmpeg cannot mend (8 of 14 s)
    [InlineData("0 1 2 32 33", "0 1 2 18 19 20 32 33", null, null)]       // one that leaves too much of the step with sound
    [InlineData("0 1 2 14 15", "0 1 2 13.5 14 15", 2.0, 12.0)]            // one it can: 11.5 of 12 s
    public async Task A_step_ahead_the_sound_takes_too_is_a_jump(string picture, string sound, double? from, double? length)
    {
        var runner = new ScanRunner
        {
            Container = "mpegts",
            Duration = 1,
            Packets = Packets(Numbers(picture)),
            Sound = Packets(Numbers(sound)),
        };
        var file = NewFile("a.ts");
        var first = new MediaProbe(runner, Store());
        await first.ProbeAsync(file);

        var jump = await first.GetClockJumpAsync(file);

        jump.Should().Be(from is { } f ? new ClockJump(Seconds(f), Seconds(length!.Value), Seconds(length.Value)) : null);
    }

    // T-447: a short H.264 program stream has no keyframe with a time, so the frame scan lists them; the long steps the
    // packets told are kept all the same.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_jump_is_found_where_the_frame_scan_lists_the_keyframes()
    {
        var runner = new ScanRunner
        {
            Duration = 1,
            Packets = Packets(Numbers("0 1 2 602 603")).Replace("K__", "___"),
            Sound = Packets(Numbers("0 1 2 602 603")),
        };
        var file = NewFile("a.mpg");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);

        (await probe.GetClockJumpAsync(file)).Should().Be(new ClockJump(Seconds(2), Seconds(600), Seconds(600)));
        probe.LastScanPath.Should().Be(KeyframeScanPath.Frames);
    }

    // T-447: the sound is read only where the picture has a long step.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_running_clock_reads_no_sound()
    {
        var runner = new ScanRunner { Container = "mpegts", Duration = 8 };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);
        await probe.GetKeyframesAsync(file);
        var read = runner.PacketCalls;

        (await probe.GetClockJumpAsync(file)).Should().BeNull();

        runner.PacketCalls.Should().Be(read);
    }

    // T-447: a step ahead of over an hour the sound runs through is a still picture, not a clock that started again; a step
    // back after it still is one.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("0 1 3700 3701", null, null)]
    [InlineData("0 1 3700 3701 3690 3691", 3701.0, 11.0)]
    public async Task A_still_of_over_an_hour_with_sound_is_no_break(string picture, double? breaks, double? back)
    {
        var runner = new ScanRunner
        {
            Container = "mpegts",
            Duration = 1,
            Packets = Packets(Numbers(picture)),
            Sound = Packets(Numbers("0 1 900 1800 2700 3600 3700 3701")),
        };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);

        (await probe.GetClipClockAsync(file)).Should().Be(
            new ClipClock(breaks is { } b ? Seconds(b) : null, false, back is { } s ? Seconds(s) : null));
    }

    // T-447: a jump whose sound runs on a little past the picture is no still picture for the split's clock limit either.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_jump_whose_sound_overhangs_is_not_the_longest_still()
    {
        var runner = new ScanRunner
        {
            Container = "mpegts",
            Duration = 1,
            Packets = Packets(Numbers("0 1 2 602 603")),
            Sound = Packets(Numbers("0 1 2 3 3.5 600 602 603")),
        };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);

        (await probe.GetLongestStillAsync(file, withSound: true)).Should().Be(TimeSpan.Zero);
    }

    // T-447: where a file holds a long step that is no jump, the split keeps its longest one with sound inside, the jump among
    // them, as before: a lower limit moves the picture and not the sound.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_jump_beside_a_still_is_still_the_longest_step_for_the_split()
    {
        var runner = new ScanRunner
        {
            Container = "mpegts",
            Duration = 1,
            Packets = Packets(Numbers("0 20 21 46 47")),
            Sound = Packets(Numbers("0 5 10 15 20 21 22 23 24 25 46 47")),
        };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);

        (await probe.GetLongestStillAsync(file, withSound: true)).Should().Be(Seconds(25));
    }

    // T-447: the first jump is named, and the shortest of all of them told, which a split's clock limit is held against.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task Of_several_jumps_the_first_is_given_with_the_shortest_length()
    {
        var times = Packets(Numbers("0 1 2 602 603 633 634"));
        var runner = new ScanRunner { Container = "mpegts", Duration = 1, Packets = times, Sound = times };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);

        (await probe.GetClockJumpAsync(file)).Should().Be(new ClockJump(Seconds(2), Seconds(600), Seconds(30)));
    }

    // T-447: where the sound cannot be read, no jump is told, and a step ahead of over an hour stays a break.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_sound_read_that_fails_tells_of_no_jump_and_keeps_the_break()
    {
        var runner = new ScanRunner
        {
            Container = "mpegts",
            Duration = 1,
            Packets = Packets(Numbers("0 1 2 602 603 7000 7001")),
            SoundFails = true,
        };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);

        (await probe.GetClockJumpAsync(file)).Should().BeNull();
        (await probe.GetClipClockAsync(file))!.BreaksAfter.Should().Be(Seconds(603));
    }

    // T-445, T-447: where the packet query gives nothing and the frame scan lists the keyframes, no clock or jump is told.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_scan_that_read_no_packets_tells_of_no_clock()
    {
        var file = NewFile("a.ts");
        var probe = new MediaProbe(new ScanRunner { Container = "mpegts", Duration = 1, PacketsFail = true }, Store());
        await probe.ProbeAsync(file);

        (await probe.GetClipClockAsync(file)).Should().BeNull();
        (await probe.GetClockJumpAsync(file)).Should().BeNull();
        probe.LastScanPath.Should().Be(KeyframeScanPath.Frames);
    }

    // T-448: the longest gap ffmpeg must allow. Whole seconds, but where the case is about a half.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    // a step of 11 s with under a second of sound at either edge: neither a jump nor sound inside, and kept
    [InlineData("0 1 2 13 14", "0 1 2 2.6 12.4 13 14", 11.0)]
    // a sound that comes back 12 s after its picture: the limit covers the 12 s, and the jump is still mended
    [InlineData("0 1 2 602 603", "0 1 2 614 615", 12.0)]
    // a sound gap far longer than a short step: both are kept
    [InlineData("0 1 2 13 14", "0 1 2 32 33", 30.0)]
    // a still raises the limit to between a later jump's two gaps: the longer one is kept as well
    [InlineData("0 30 31 51 52", "0 5 10 15 20 25 30 31 64 65", 33.0)]
    // a sound that ends before the step, or starts after it, is nothing to fall out of step with
    [InlineData("0 1 2 602 603", "0 1 2", 0.0)]
    [InlineData("0 1 2 602 603", "602 603", 0.0)]
    // a sound gap of over an hour is no limit to pass
    [InlineData("0 1 2 13 14", "0 1 2 4000 4001", 0.0)]
    // two jumps in one gap of the sound, as with a silent recording between them: their sum is what the gap is held against
    [InlineData("0 1 2 602 603 1203 1204", "0 1 2 1214 1215", 12.0)]
    [InlineData("0 1 2 602 603 1203 1204", "0 1 2 1203 1204", 0.0)]
    // a silence longer than the shorter of two jumps: the shorter is kept and the longer mended, not both kept
    [InlineData("0 1 2 14 15 23 28 628 629", "0 1 2 628 629", 26.0)]
    public async Task The_longest_gap_to_keep_takes_the_sound_into_account(string picture, string sound, double allowed)
    {
        var runner = new ScanRunner
        {
            Container = "mpegts",
            Duration = 1,
            Packets = Packets(Numbers(picture)),
            Sound = Packets(Numbers(sound)),
        };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);

        (await probe.GetLongestStillAsync(file, withSound: true)).Should().Be(Seconds(allowed));
    }

    // T-449: a sound's own pause is kept with no long step of the picture, each track on its own, as ffmpeg follows it.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    // one track pauses while the picture runs on
    [InlineData("0 1 2 3", "0 1 2 18 19", "", 16.0)]
    // the second track's pause is filled by the first in the tracks read as one
    [InlineData("0 1 2 3", "0 1 2 3 4 5 6 7 8 9 10 11 12 13 14 15 16 17 18 19 20 21 22", "0 1 2 22 23", 20.0)]
    // after a jump, a second track that comes back 14 s after the first
    [InlineData("0 1 2 602 603", "0 1 2 602 603", "0 1 2 616 617", 14.0)]
    // two stretches of a restarted clock, stored one after the other, are no pause
    [InlineData("600 601 602 0 1 2", "600 601 602 0 1 2", "", 0.0)]
    // one damaged sound time is no pause
    [InlineData("0 1 2 3", "0 1 2 30 4 5 6", "", 0.0)]
    public async Task The_longest_gap_to_keep_takes_each_sound_track(string picture, string first, string second, double allowed)
    {
        static IEnumerable<string> Track(int index, string times) => Numbers(times).Select(t =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{{\"stream_index\":{index},\"dts_time\":\"{t}\"}}"));
        var runner = new ScanRunner
        {
            Container = "mpegts",
            Duration = 1,
            Packets = Packets(Numbers(picture)),
            Sound = "{\"packets\":[" + string.Join(",", Track(1, first).Concat(Track(2, second))) + "]}",
        };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);

        (await probe.GetLongestStillAsync(file, withSound: true)).Should().Be(Seconds(allowed));
    }

    // T-451: a longer limit is weighed by what it costs. Here the second track comes 15 s into a later stretch, 3 s of it,
    // and a limit that keeps it also keeps a jump of 14 s as a still picture: the shorter limit stands.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_longer_limit_that_freezes_more_than_it_saves_is_not_taken()
    {
        static string Seconds1(int from, int to) => string.Join(" ", Enumerable.Range(from, to - from + 1));
        var picture = $"{Seconds1(0, 10)} {Seconds1(0, 20)} {Seconds1(34, 44)}";
        var second = $"{Seconds1(0, 10)} 15 16 17";
        static IEnumerable<string> Track(int index, string times) => Numbers(times).Select(t =>
            string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{{\"stream_index\":{index},\"dts_time\":\"{t}\"}}"));

        var stored = new List<string>();
        var first = true;
        var before = -1.0;
        foreach (var t in Numbers(picture))
        {
            first &= t > before;
            before = t;
            stored.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"video,0,{t},1,N/A"));
            stored.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"audio,1,{t},1,N/A"));
            if (first || t is >= 15 and <= 17)
            {
                stored.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"audio,2,{t},1,N/A"));
            }
        }

        var runner = new ScanRunner
        {
            Container = "mpegts",
            Duration = 1,
            Packets = Packets(Numbers(picture)),
            Sound = "{\"packets\":[" + string.Join(",", Track(1, picture).Concat(Track(2, second))) + "]}",
            Stored = string.Join("\n", stored),
        };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);

        (await probe.GetLongestStillAsync(file, withSound: true)).Should().Be(TimeSpan.Zero);
        (await probe.GetClockStepsAsync(file, Seconds(10))).Should().Contain(s => s.Kind == ClockStepKind.SoundMoved);
    }

    // T-451: a long step like four others is the file's own pace only where such steps are most of it: five jumps of a
    // recording an hour long are told.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(3600, 5)]
    [InlineData(70, 0)]
    public async Task A_few_steps_alike_in_a_long_file_are_no_pace_of_it(double duration, int told)
    {
        var runner = new ScanRunner
        {
            Container = "mpegts",
            Duration = duration,
            Packets = Packets(Numbers("0 1 13 14 26 27 39 40 52 53 65 66")),
        };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);

        (await probe.GetClockStepsAsync(file, Seconds(13))).Count(s => s.Kind == ClockStepKind.UntoldStep).Should().Be(told);
    }

    // T-451: sound that runs on where the picture's clock starts again has not stopped, though what it holds next is a later
    // stretch's; one that stops there, short of its picture, has.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(8.5, 0)]
    [InlineData(3.0, 1)]
    public async Task Sound_that_runs_on_across_a_restart_is_no_stop(double next, int stops)
    {
        var picture = Numbers("0 1 2 3 4 5 6 7 8 9 10");
        var sound = new List<double>(Enumerable.Range(0, 17).Select(i => i / 2.0)); // to 8 s, while the picture runs to 10 s
        sound.AddRange(Enumerable.Range(0, 20).Select(i => next + (i / 2.0)));

        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var stored = picture.Select(t => string.Create(culture, $"video,0,{t},1,N/A"))
            .Concat(sound.Take(17).Select(t => string.Create(culture, $"audio,1,{t},0.5,N/A")))
            .Concat(picture.Select(t => string.Create(culture, $"video,0,{t},1,N/A")))
            .Concat(sound.Skip(17).Select(t => string.Create(culture, $"audio,1,{t},0.5,N/A")));
        var runner = new ScanRunner
        {
            Container = "mpegts",
            Duration = 1,
            Packets = Packets(picture.Concat(picture).ToArray()),
            Sound = "{\"packets\":[" + string.Join(",", sound.Select(t =>
                string.Create(culture, $"{{\"stream_index\":1,\"dts_time\":\"{t}\"}}"))) + "]}",
            Stored = string.Join("\n", stored),
        };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);

        (await probe.GetClockStepsAsync(file, Seconds(10))).Count(s => s.Kind == ClockStepKind.SoundStops).Should().Be(stops);
    }

    // T-449: the sound is read once for a file, whoever asks.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task The_sound_is_read_once()
    {
        var runner = new ScanRunner { Container = "mpegts", Duration = 8, Sound = Packets(Numbers("0 1 2 18 19")) };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);
        await probe.GetKeyframesAsync(file);
        var read = runner.PacketCalls;

        await probe.GetLongestStillAsync(file, withSound: true);
        await probe.GetLongestStillAsync(file, withSound: true);

        runner.PacketCalls.Should().Be(read + 1);
    }

    // T-449: one damaged picture time within the limit is told, from the scan and from the scan kept on disk.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_damaged_picture_time_is_a_clock_step_and_is_kept()
    {
        var runner = new ScanRunner { Container = "mpegts", Duration = 9, Packets = Packets(Numbers("0 1 2 3 9 5 6")) };
        var file = NewFile("a.ts");
        var first = new MediaProbe(runner, Store());
        await first.ProbeAsync(file);

        var expected = new ClockStep(Seconds(3), Seconds(5), ClockStepKind.Damaged);
        (await first.GetClockStepsAsync(file, Seconds(10))).Should().Equal(expected);
        (await first.GetClockStepsAsync(file, Seconds(4))).Should().BeEmpty("further out than the limit is mended there and back");

        var again = new MediaProbe(runner, Store());
        await again.ProbeAsync(file);
        (await again.GetClockStepsAsync(file, Seconds(10))).Should().Equal(expected);
        again.LastScanPath.Should().Be(KeyframeScanPath.Stored);
    }

    // T-449: where the clock starts again, each jump and damaged time says which stretch holds it, from the scan and from the
    // scan kept on disk.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_step_says_the_stretch_that_holds_it()
    {
        var times = Packets(Numbers("0 1 2 602 603 10 11 12 13 20 14 15 615 616"));
        var runner = new ScanRunner { Container = "mpegts", Duration = 616, Packets = times };
        var file = NewFile("a.ts");
        var first = new MediaProbe(runner, Store());
        await first.ProbeAsync(file);

        var expected = new[]
        {
            new ClockStep(Seconds(603), Seconds(-593), ClockStepKind.Restart),
            new ClockStep(Seconds(2), Seconds(600), ClockStepKind.Jump, Stretch: 0),
            new ClockStep(Seconds(15), Seconds(600), ClockStepKind.Jump, Stretch: 1),
            new ClockStep(Seconds(13), Seconds(6), ClockStepKind.Damaged, Stretch: 1),
        };
        (await first.GetClockStepsAsync(file, Seconds(10))).Should().Equal(expected);

        var again = new MediaProbe(runner, Store());
        await again.ProbeAsync(file);
        (await again.GetClockStepsAsync(file, Seconds(10))).Should().Equal(expected);
    }

    // T-449: a sound that cannot be read tells of no damaged sound time and loses no other step; a packet of it with no time
    // is left out.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_sound_that_says_nothing_keeps_the_pictures_damaged_time(bool fails)
    {
        var runner = new ScanRunner
        {
            Container = "mpegts",
            Duration = 9,
            Packets = Packets(Numbers("0 1 2 3 9 5 6")),
            SoundFails = fails,
            Sound = """{"packets":[{"stream_index":1}]}""",
        };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);

        (await probe.GetClockStepsAsync(file, Seconds(10))).Should().Equal(
            new ClockStep(Seconds(3), Seconds(5), ClockStepKind.Damaged));
    }

    // T-448: what a split does at each place of a broken clock, under the limit it passes.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task The_clock_steps_are_each_break_each_jump_and_each_kept_jump()
    {
        var times = Packets(Numbers("20 21 22 34 35 635 636 10 11"));
        var runner = new ScanRunner { Container = "mpegts", Duration = 1, Packets = times, Sound = times };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);

        (await probe.GetClockStepsAsync(file, Seconds(13))).Should().Equal(
            new ClockStep(Seconds(636), Seconds(-626), ClockStepKind.Restart),
            new ClockStep(Seconds(35), Seconds(600), ClockStepKind.Jump, Stretch: 0),
            new ClockStep(Seconds(22), Seconds(12), ClockStepKind.KeptJump, Stretch: 0));
        (await probe.GetClockStepsAsync(file, Seconds(10))).Select(s => s.Kind).Should().Equal(
            ClockStepKind.Restart, ClockStepKind.Jump, ClockStepKind.Jump);
    }

    // T-448: a short step back is moved twice, and a picture stands, where packets of the earlier stretch are stored after ones
    // of the later; sound that ends early is no such thing.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("v5 a5 v6 a6 v0 a0 v1 a1", ClockStepKind.Restart)]
    [InlineData("v5 a5 v6 v0 a6 a0 v1 a1", ClockStepKind.RestartMovedTwice)]
    [InlineData("v5 a5 v6 a0 v0 a6 a0.5 v1", ClockStepKind.RestartMovedTwice)]
    [InlineData("v5 a5 v6 v7 v8 v0 a0 v1 a1", ClockStepKind.Restart)]
    public async Task A_short_restart_is_moved_twice_where_the_stretches_overlap(string stored, ClockStepKind kind)
    {
        var runner = new ScanRunner
        {
            Container = "mpegts",
            Duration = 1,
            Packets = Packets(Numbers("5 6 0 1")),
            Stored = string.Join("\n", stored.Split(' ').Select(w =>
                $"{(w[0] == 'v' ? "video" : "audio")},{(w[0] == 'v' ? 0 : 1)},{w[1..]},1,N/A")),
        };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);

        (await probe.GetClockStepsAsync(file, Seconds(10))).Should().ContainSingle().Which.Kind.Should().Be(kind);
    }

    // T-448: one time the ones around it do not bear out is a damaged time: no break, no limit to raise. T-449: within the
    // limit it is told as damaged, with how far out it is; past it ffmpeg mends it there and back.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("0 1 2 23 4 5", null)]
    [InlineData("0 1 2 5.5 4 5", 2.5)]
    [InlineData("0 1 2 603 4 5", null)]
    [InlineData("10 11 12 3 14 15", -10.0)]
    public async Task A_single_damaged_time_is_no_clock_break(string picture, double? off)
    {
        var times = Packets(Numbers(picture));
        var runner = new ScanRunner { Container = "mpegts", Duration = 1, Packets = times, Sound = times };
        var file = NewFile("a.ts");
        var probe = new MediaProbe(runner, Store());
        await probe.ProbeAsync(file);

        // The sound here has the picture's own times, so a damaged one is told of both.
        var before = Seconds(Numbers(picture)[2]);
        (await probe.GetClockStepsAsync(file, Seconds(10))).Should().Equal(
            off is { } by
                ? new[]
                {
                    new ClockStep(before, Seconds(by), ClockStepKind.Damaged),
                    new ClockStep(before, Seconds(by), ClockStepKind.DamagedSound),
                }
                : Array.Empty<ClockStep>());
        (await probe.GetLongestStillAsync(file, withSound: true)).Should().Be(TimeSpan.Zero);
        (await probe.GetClipClockAsync(file))!.BreaksAfter.Should().BeNull();
    }

    // T-448: a scan that read no packets tells of no step.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_scan_that_read_no_packets_tells_of_no_clock_step()
    {
        var file = NewFile("a.ts");
        var probe = new MediaProbe(new ScanRunner { Container = "mpegts", Duration = 1, PacketsFail = true }, Store());
        await probe.ProbeAsync(file);

        (await probe.GetClockStepsAsync(file, Seconds(10))).Should().BeEmpty();
    }

    private static double[] Numbers(string words) =>
        words.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => double.Parse(w, System.Globalization.CultureInfo.InvariantCulture))
            .ToArray();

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
    [InlineData("""{"v":1,"k":[0,20000000],"s":[],"b":[1]}""")] // half a clock break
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

        /// <summary>The answer to a query of every track's packets in the order stored (T-448).</summary>
        public string Stored { get; init; } = NoPackets;

        /// <summary>The answer to a packet query of the sound tracks.</summary>
        public string Sound { get; init; } = NoPackets;

        public bool SoundFails { get; init; }

        public int MetadataCalls => Volatile.Read(ref _metadata);

        public int PacketCalls => Volatile.Read(ref _packets);

        public int TotalCalls => MetadataCalls + PacketCalls + Volatile.Read(ref _frames);

        public Task RunLinesAsync(FfmpegArgs args, Action<string> onLine, CancellationToken ct = default) =>
            FfprobeCsv.LinesAsync(this, args, onLine, ct);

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

            if (list.Contains("packet=codec_type,stream_index,dts_time,duration_time,pos"))
            {
                Interlocked.Increment(ref _packets);
                return Task.FromResult(Stored);
            }

            if (list.Contains("a"))
            {
                Interlocked.Increment(ref _packets);
                return SoundFails
                    ? Task.FromException<string>(new FfprobeException(1, new[] { "no sound" }))
                    : Task.FromResult(Sound);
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
