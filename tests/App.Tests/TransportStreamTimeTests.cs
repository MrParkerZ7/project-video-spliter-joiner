using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Media;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-302 — the screens count a transport stream's times from the start of the file. A <c>.ts</c> starts late (1.443 s
/// here, its first picture 1.467 s) while its duration is a length, so a keyframe's source timestamp is not the moment the
/// preview, the timeline or a profile names. The keyframes are converted when they arrive, and the engine is asked for
/// source timestamps again. Figures: ffprobe on a 10 s H.264/AAC file remuxed to mpegts, a keyframe every second.
/// </summary>
public class TransportStreamTimeTests
{
    private const string Path = @"C:\v\a.ts";

    private static readonly TimeSpan Start = S(1.443);
    private static readonly TimeSpan Length = S(10.023);

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static BulkFakeProbe TransportStream(string path = Path, string container = "mpegts", TimeSpan? start = null)
    {
        var probe = new BulkFakeProbe();
        probe.ByPath[path] = (Length, Enumerable.Range(0, 10).Select(i => S(1.467 + i)).ToArray());
        probe.SetStartTime(path, start ?? Start);
        probe.SetContainer(path, container);
        return probe;
    }

    private static async Task<(SplitViewModel Vm, Player Player, SplitViewModelTests.FakeSplitEngine Engine)> LoadedSplitAsync(
        BulkFakeProbe probe)
    {
        var player = new Player();
        var engine = new SplitViewModelTests.FakeSplitEngine();
        var vm = new SplitViewModel(probe, engine, player);
        await vm.LoadAsync(Path);
        player.SignalReady(Length);
        return (vm, player, engine);
    }

    [Fact]
    public async Task Split_keyframes_are_counted_from_the_start_of_the_file()
    {
        var (vm, _, _) = await LoadedSplitAsync(TransportStream());

        vm.Keyframes.Take(3).Should().Equal(S(0.024), S(1.024), S(2.024));
    }

    [Fact]
    public async Task Split_cut_at_the_playhead_lands_on_the_keyframe_shown_and_asks_the_engine_for_its_source_time()
    {
        var (vm, player, engine) = await LoadedSplitAsync(TransportStream());

        player.MoveTo(S(5.024));   // the preview reports the frame of the keyframe 6.467 s in the file's own timestamps
        vm.SetCutAtPlayhead();
        await vm.RunSplitAsync();

        vm.Markers.Single().Snapped.Should().Be(S(5.024));
        engine.LastRequest!.CutPoints.Should().Equal(S(6.467));
    }

    [Fact]
    public async Task Split_timeline_click_cuts_at_that_point_of_the_file_and_the_parts_run_from_zero_to_the_length()
    {
        var (vm, _, _) = await LoadedSplitAsync(TransportStream());

        vm.Timeline.ClickAt(0.5);   // 5.01 s of 10.023

        vm.Markers.Single().Snapped.Should().Be(S(5.024));
        vm.Segments.Select(s => (s.Start, s.End)).Should().Equal((TimeSpan.Zero, S(5.024)), (S(5.024), Length));
    }

    [Fact]
    public async Task Split_lists_the_written_parts_in_time_from_the_start_of_the_file()
    {
        var (vm, player, engine) = await LoadedSplitAsync(TransportStream());
        var cut = S(5.024) + Start;
        engine.Handler = _ => Task.FromResult(new SplitResult(
            new[]
            {
                new SplitSegment(@"C:\v\a_part01.ts", TimeSpan.Zero, cut, TimeSpan.Zero, TimeSpan.Zero),
                new SplitSegment(@"C:\v\a_part02.ts", cut, Length + Start, cut, TimeSpan.Zero),
            },
            Array.Empty<string>()));

        player.MoveTo(S(5.024));
        vm.SetCutAtPlayhead();
        await vm.RunSplitAsync();

        vm.LastResult!.Segments.Select(s => (s.Start, s.ActualStart, s.End)).Should().Equal(
            (TimeSpan.Zero, TimeSpan.Zero, cut - Start),
            (cut - Start, cut - Start, Length));
    }

    [Fact]
    public async Task Split_leaves_a_matroska_that_starts_late_on_its_own_timestamps()
    {
        // Matroska's header duration is the END time, so its timestamps and its duration are already on one axis.
        var (vm, player, engine) = await LoadedSplitAsync(TransportStream(container: "matroska,webm", start: S(1.443)));

        player.MoveTo(S(6.467));
        vm.SetCutAtPlayhead();
        await vm.RunSplitAsync();

        vm.Keyframes[0].Should().Be(S(1.467));
        engine.LastRequest!.CutPoints.Should().Equal(S(6.467));
    }

    [Fact]
    public async Task Bulk_row_snaps_in_file_time_and_builds_source_times()
    {
        var probe = TransportStream();
        var row = new BulkItemViewModel(Path, probe, new SemaphoreSlim(3, 3)) { Duration = Length };
        var info = ((Core.Media.ProbeResult.ProbeSucceeded)await probe.ProbeAsync(Path)).Info;
        row.SetSourceMedia(info);
        await row.StartKeyframeScanAsync();

        row.IntroEnd.Requested = S(5.0);
        row.AddOutro(S(8.0));

        row.IntroEnd.Snapped.Should().Be(S(5.024));
        var item = row.BuildBulkTrimItem();
        item.IntroEnd.Should().Be(S(5.0) + Start);
        item.OutroStart.Should().Be(S(8.0) + Start);
        row.BuildRequest().CutPoints.Should().Equal(S(5.0) + Start, S(8.0) + Start);
        row.ToSeekOffset(row.IntroEnd.Snapped).Should().Be(S(5.024), "a frame grab counts from the start of the file too");
    }

    private sealed class Player : IMediaPlayer
    {
        public TimeSpan Position { get; set; }

        public TimeSpan? Duration { get; private set; }

        public bool IsPlaying => false;

        public double Volume { get; set; } = 1.0;

        public bool IsMuted { get; set; }

        public double SpeedRatio { get; set; } = 1.0;

        public void SignalReady(TimeSpan duration)
        {
            Duration = duration;
            DurationAvailable?.Invoke(this, EventArgs.Empty);
        }

        public void MoveTo(TimeSpan t)
        {
            Position = t;
            PositionChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Open(string path)
        {
        }

        public void Play()
        {
        }

        public void Pause()
        {
        }

        public void Stop()
        {
        }

        public void Seek(TimeSpan t) => Position = t;

        public void Unload()
        {
        }

        public void StepFrame(int direction)
        {
        }

        public event EventHandler? PositionChanged;

        public event EventHandler? DurationAvailable;

#pragma warning disable CS0067 // Raised by the real player only.
        public event EventHandler? Seeked;

        public event EventHandler? Ended;

        public event EventHandler<string>? Failed;
#pragma warning restore CS0067
    }
}
