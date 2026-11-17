using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Split;
using VideoSplitJoiner.Core.Waveform;
using Xunit;

namespace VideoSplitJoiner.App.Tests.Scenario;

/// <summary>
/// G-060 / T-264 — the timeline strip and the waveform wiring (SPEC-014) that nothing proved at the scenario layer.
/// The projection cases (the tick list, the click routing) drive the real <see cref="SplitViewModel"/> with its real
/// <see cref="TimelineViewModel"/>, <see cref="CutMarkerViewModel"/> and <see cref="PlayerViewModel"/>; the waveform cases
/// drive the same view model through a gated <see cref="IWaveformService"/> double under a single-threaded pump. The
/// probe, the split engine, the player, the settings and the waveform source are the faked boundary, with the doubles
/// the existing tests already use (<see cref="BulkFakeProbe"/>, <see cref="ThrowingFakeSplitEngine"/>,
/// <see cref="SnapPlayer"/>, <see cref="FakeSettings"/>, <see cref="SplitViewModelWaveformTests.GatedWaveformService"/>,
/// <see cref="SplitViewModelWaveformTests.Pump"/> and <see cref="LoadDuringRunTests.ParkedSplitEngine"/>).
///
/// <para>One test per case line of the ticket; each carries <c>[Trait("case", id)]</c> and
/// <c>[Trait("serves-spec", "SPEC-014")]</c>, and its method name starts with the case id (<c>-</c> as <c>_</c>).
/// Nothing sleeps and no test reads a clock: every wait is a pump drain to a condition, or (R46-S2) a completion source
/// signalled by the view model itself. The pump's 5 s deadline and R46-S2's 5 s wait are deadlock guards that a healthy
/// run never reaches. The paths are fixture strings the fake probe accepts, never opened.</para>
/// </summary>
public sealed class TimelineScenarioTests
{
    private const string T60 = @"C:\videos\t60.mp4";
    private const string T10 = @"C:\videos\t10.mp4";
    private const string B30 = @"C:\videos\b30.mp4";
    private const string PathA = @"C:\videos\a.mp4";
    private const string PathB = @"C:\videos\b.mp4";
    private const string PathAUpper = @"C:\videos\A.mp4";

    // ---- helpers ----------------------------------------------------------------------------------

    private static TimeSpan Sec(double seconds) => TimeSpan.FromSeconds(seconds);

    private sealed record ProjectionRig(BulkFakeProbe Probe, SnapPlayer Player, SplitViewModel Vm);

    /// <summary>A Split view model over the shared fakes, for the projection cases (no waveform service: the inert default).</summary>
    private static ProjectionRig BuildProjection()
    {
        var probe = new BulkFakeProbe();
        var player = new SnapPlayer();
        var vm = new SplitViewModel(probe, new ThrowingFakeSplitEngine(), player, new FakeSettings());
        return new ProjectionRig(probe, player, vm);
    }

    private sealed record WaveRig(BulkFakeProbe Probe, SplitViewModelWaveformTests.GatedWaveformService Waves, SplitViewModel Vm);

    /// <summary>A Split view model over a gated waveform service, for the waveform cases.</summary>
    private static WaveRig BuildWave(
        ISplitEngine? engine = null,
        SplitViewModelWaveformTests.GatedWaveformService? waves = null)
    {
        var probe = new BulkFakeProbe();
        waves ??= new SplitViewModelWaveformTests.GatedWaveformService();
        var vm = new SplitViewModel(
            probe, engine ?? new ThrowingFakeSplitEngine(), new SnapPlayer(), new FakeSettings(), thumbnails: null, waveforms: waves);
        return new WaveRig(probe, waves, vm);
    }

    /// <summary>Run <paramref name="body"/> under a single-threaded pump so the posted continuations are deterministic (the pattern of SplitViewModelWaveformTests).</summary>
    private static void WithPump(Action<SplitViewModelWaveformTests.Pump> body)
    {
        var prior = SynchronizationContext.Current;
        var pump = new SplitViewModelWaveformTests.Pump();
        SynchronizationContext.SetSynchronizationContext(pump);
        try
        {
            body(pump);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prior);
        }
    }

    /// <summary>Load <paramref name="path"/> and drain the pump until the load has returned; a load never throws.</summary>
    private static void Load(SplitViewModel vm, SplitViewModelWaveformTests.Pump pump, string path)
    {
        var load = vm.LoadAsync(path);
        pump.RunUntil(() => load.IsCompleted);
        load.IsCompletedSuccessfully.Should().BeTrue("a load never throws: a refusal or a failure is a status, not an exception");
    }

    /// <summary>Release the gated extraction of <paramref name="path"/> with <paramref name="peaks"/> and drain the pump until the band has resolved.</summary>
    private static void Resolve(WaveRig r, SplitViewModelWaveformTests.Pump pump, string path, float[]? peaks)
    {
        r.Waves.Release(path, peaks);
        pump.RunUntil(() => !r.Vm.Waveform.IsLoading);
    }

    /// <summary>
    /// Run everything already posted to the pump, so a continuation that a release posted instead of running inline has run
    /// before the next assertion (the queue is first-in first-out: the sentinel runs after it).
    /// </summary>
    private static void Flush(SplitViewModelWaveformTests.Pump pump)
    {
        var flushed = false;
        SynchronizationContext.Current!.Post(_ => flushed = true, null);
        pump.RunUntil(() => flushed);
    }

    /// <summary>
    /// Load <see cref="PathA"/>, show its peaks [0.4], cut at 30 s and start a split the engine then parks inside:
    /// the shared set-up of R37-F3 and R49-F2. Returns the running split.
    /// </summary>
    private static Task ParkASplit(WaveRig r, LoadDuringRunTests.ParkedSplitEngine engine, SplitViewModelWaveformTests.Pump pump)
    {
        Load(r.Vm, pump, PathA);
        Resolve(r, pump, PathA, new[] { 0.4f });
        r.Vm.OutputDir = @"C:\out";
        r.Vm.AddMarker(Sec(30));
        r.Vm.CanRunSplit.Should().BeTrue("precondition: the split must be startable");

        var run = r.Vm.RunSplitAsync();
        pump.RunUntil(() => engine.Entered.IsCompleted);
        r.Vm.Operation.IsRunning.Should().BeTrue("precondition: the split really is in flight");
        r.Vm.Waveform.Peaks.Should().Equal(0.4f);
        return run;
    }

    // ---- R9 / R11 / R14 / R16: the tick list and the click routing ----------------------------------

    [Trait("case", "SC-timeline-R9-S1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public async Task SC_timeline_R9_S1_ThreeMarkersProjectToThreeTicksAtTheirSnappedFractionOfTheDuration()
    {
        var (probe, player, vm) = BuildProjection();
        probe.SetUniform(T60, Sec(60), 1.0);
        await vm.LoadAsync(T60);
        player.MakeReady(Sec(60));

        vm.AddCutAt(Sec(40));
        vm.AddCutAt(Sec(10));
        vm.AddCutAt(Sec(20));

        vm.Player.Duration.Should().Be(Sec(60), "precondition: the duration the fractions are taken against is known");
        vm.Markers.Should().HaveCount(3, "precondition: the three cuts landed");
        var ticks = vm.Timeline.MarkerTicks.OrderBy(t => t.Time).ToList();
        ticks.Should().HaveCount(3, "one tick per marker");
        ticks.Select(t => t.Time).Should().Equal(Sec(10), Sec(20), Sec(40));
        ticks[0].Normalized.Should().BeApproximately(1.0 / 6, 1e-9);
        ticks[1].Normalized.Should().BeApproximately(1.0 / 3, 1e-9);
        ticks[2].Normalized.Should().BeApproximately(2.0 / 3, 1e-9);
        foreach (var tick in ticks)
        {
            tick.Ref.Should().BeSameAs(vm.Markers.Single(m => m.Snapped == tick.Time), "each tick refers to its own marker");
        }
    }

    [Trait("case", "SC-timeline-R11-T1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public async Task SC_timeline_R11_T1_RemovingAMarkerReprojectsTheTickList()
    {
        var (probe, player, vm) = BuildProjection();
        probe.SetUniform(T60, Sec(60), 1.0);
        await vm.LoadAsync(T60);
        player.MakeReady(Sec(60));
        vm.AddCutAt(Sec(10));
        vm.AddCutAt(Sec(20));
        vm.Timeline.MarkerTicks.Should().HaveCount(2, "precondition: two ticks before the removal");
        vm.Markers[0].Snapped.Should().Be(Sec(10), "precondition: the first marker is the 10 s one");

        vm.RemoveMarkerCommand.Execute(vm.Markers[0]);

        var tick = vm.Timeline.MarkerTicks.Should().ContainSingle().Subject;
        tick.Time.Should().Be(Sec(20));
        tick.Normalized.Should().BeApproximately(1.0 / 3, 1e-9);
    }

    [Trait("case", "SC-timeline-R11-T2")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public async Task SC_timeline_R11_T2_LoadingAnotherFileEmptiesTheTickList()
    {
        var (probe, player, vm) = BuildProjection();
        probe.SetUniform(T60, Sec(60), 1.0);
        probe.SetUniform(B30, Sec(30), 1.0);
        await vm.LoadAsync(T60);
        player.MakeReady(Sec(60));
        vm.AddCutAt(Sec(10));
        vm.AddCutAt(Sec(20));
        vm.Timeline.MarkerTicks.Should().HaveCount(2, "precondition: two ticks before the second load");

        await vm.LoadAsync(B30);

        vm.InputPath.Should().Be(B30, "precondition: the second file really loaded");
        vm.Timeline.MarkerTicks.Should().BeEmpty("the new load dropped the markers, so the strip re-projected to empty");
    }

    [Trait("case", "SC-timeline-R11-T3")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public async Task SC_timeline_R11_T3_ClearEmptiesTheTickList()
    {
        var (probe, player, vm) = BuildProjection();
        probe.SetUniform(T60, Sec(60), 1.0);
        await vm.LoadAsync(T60);
        player.MakeReady(Sec(60));
        vm.AddCutAt(Sec(10));
        vm.AddCutAt(Sec(20));
        vm.Timeline.MarkerTicks.Should().HaveCount(2, "precondition: two ticks before Clear");

        vm.ClearCommand.Execute(null);

        vm.HasFile.Should().BeFalse("precondition: Clear really ran");
        vm.Timeline.MarkerTicks.Should().BeEmpty();
    }

    [Trait("case", "SC-timeline-R14-F1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public async Task SC_timeline_R14_F1_TwoClicksThatSnapToOneKeyframeLeaveOneMarkerAndOneTick()
    {
        var (probe, player, vm) = BuildProjection();
        probe.SetUniform(T10, Sec(10), 1.0);
        await vm.LoadAsync(T10);
        player.MakeReady(Sec(10));

        vm.Timeline.ClickAt(0.50);
        vm.Timeline.ClickAt(0.52);

        vm.Markers.Should().ContainSingle("5.0 s and 5.2 s both snap to the 5 s keyframe, so AddCutAt dedupes the second");
        vm.Markers[0].Snapped.Should().Be(Sec(5));
        vm.Timeline.MarkerTicks.Should().HaveCount(1);
    }

    [Trait("case", "SC-timeline-R16-B1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public async Task SC_timeline_R16_B1_ADurationOfExactlyZeroDropsNoCut()
    {
        var (probe, player, vm) = BuildProjection();
        probe.SetUniform(T10, Sec(10), 1.0);
        await vm.LoadAsync(T10);
        player.MakeReady(TimeSpan.Zero);
        vm.HasFile.Should().BeTrue("precondition: a file is loaded, so only the zero duration can stop the click");

        vm.Timeline.ClickAt(0.5);

        vm.Markers.Should().BeEmpty("a zero duration is no time to cut at");
    }

    // ---- R37: a load that returns early never starts an extraction -----------------------------------

    [Trait("case", "SC-timeline-R37-F1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R37_F1_ABlankPathNeverStartsAnExtraction()
    {
        WithPump(pump =>
        {
            var r = BuildWave();

            Load(r.Vm, pump, "   ");

            r.Waves.Requests.Should().BeEmpty();
            r.Vm.Waveform.IsLoading.Should().BeFalse();
            r.Vm.Waveform.HasAudio.Should().BeFalse();
            r.Vm.Waveform.Peaks.Should().BeEmpty();
        });
    }

    [Trait("case", "SC-timeline-R37-F2")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R37_F2_AFailedProbeNeverStartsAnExtractionAndKeepsTheBand()
    {
        WithPump(pump =>
        {
            var r = BuildWave();
            Load(r.Vm, pump, PathA);
            Resolve(r, pump, PathA, new[] { 0.3f, 0.6f });
            r.Vm.Waveform.HasAudio.Should().BeTrue("precondition: a's band is drawn");
            r.Probe.FailProbePaths.Add(PathB);

            Load(r.Vm, pump, PathB);

            r.Vm.InputPath.Should().Be(PathA, "precondition: the failed load left a loaded");
            r.Waves.Requests.Should().Equal(PathA);
            r.Vm.Waveform.HasAudio.Should().BeTrue();
            r.Vm.Waveform.Peaks.Should().Equal(0.3f, 0.6f);
            r.Vm.Waveform.IsLoading.Should().BeFalse();
            r.Waves.Cleared.Should().BeEmpty();
        });
    }

    [Trait("case", "SC-timeline-R37-F3")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R37_F3_ALoadRefusedDuringARunningSplitNeverStartsAnExtraction()
    {
        WithPump(pump =>
        {
            var engine = new LoadDuringRunTests.ParkedSplitEngine();
            var r = BuildWave(engine);
            var run = ParkASplit(r, engine, pump);

            Load(r.Vm, pump, PathB);

            r.Vm.InputPath.Should().Be(PathA, "precondition: the load was refused, a stays loaded");
            r.Waves.Requests.Should().Equal(PathA);
            r.Vm.Waveform.Peaks.Should().Equal(0.4f);

            engine.Release();
            pump.RunUntil(() => run.IsCompleted);
        });
    }

    // ---- R39 / R40 / R41 / R42: one extraction at a time, and a superseded one never lands ------------

    [Trait("case", "SC-timeline-R39-S1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R39_S1_EveryRequestAsksForExactly1800Buckets()
    {
        WithPump(pump =>
        {
            var r = BuildWave();
            r.Probe.SetUniform(PathA, Sec(60), 1.0);
            r.Probe.SetUniform(PathB, Sec(7200), 2.0);

            Load(r.Vm, pump, PathA);
            Load(r.Vm, pump, PathB);

            r.Waves.RequestedBuckets.Should().Equal(1800, 1800);
        });
    }

    [Trait("case", "SC-timeline-R40-T1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R40_T1_ALoadOverALoadDropsThePreviousFilesPeaksAtOnce()
    {
        WithPump(pump =>
        {
            var r = BuildWave();
            Load(r.Vm, pump, PathA);
            Resolve(r, pump, PathA, new[] { 0.3f, 0.6f });
            r.Vm.Waveform.HasAudio.Should().BeTrue("precondition: a's band is drawn");

            Load(r.Vm, pump, PathB);

            r.Vm.Waveform.IsLoading.Should().BeTrue();
            r.Vm.Waveform.HasAudio.Should().BeFalse();
            r.Vm.Waveform.Peaks.Should().BeEmpty();
        });
    }

    [Trait("case", "SC-timeline-R40-T2")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R40_T2_TheBandIsLoadingBeforeTheServiceIsCalled()
    {
        WithPump(pump =>
        {
            var r = BuildWave();
            Load(r.Vm, pump, PathA);
            Resolve(r, pump, PathA, new[] { 0.3f, 0.6f });
            bool? loadingAtCall = null;
            int? peaksAtCall = null;
            r.Waves.OnRequest = p =>
            {
                if (p == PathB)
                {
                    loadingAtCall = r.Vm.Waveform.IsLoading;
                    peaksAtCall = r.Vm.Waveform.Peaks.Length;
                }
            };

            Load(r.Vm, pump, PathB);

            loadingAtCall.Should().BeTrue("BeginLoad ran before GetPeaksAsync was called");
            peaksAtCall.Should().Be(0, "the previous file's peaks were already dropped when the service was called");
        });
    }

    [Trait("case", "SC-timeline-R41-T1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R41_T1_ThePreviousExtractionIsCancelledBeforeTheNextRequestIsMade()
    {
        WithPump(pump =>
        {
            var r = BuildWave();
            bool? aCancelledAtCall = null;
            r.Waves.OnRequest = p =>
            {
                if (p == PathB)
                {
                    aCancelledAtCall = r.Waves.RequestTokens[0].IsCancellationRequested;
                }
            };
            Load(r.Vm, pump, PathA);
            r.Waves.RequestTokens[0].IsCancellationRequested.Should().BeFalse("precondition: a's token is live while a is the current extraction");

            Load(r.Vm, pump, PathB);

            aCancelledAtCall.Should().BeTrue("a's token was already cancelled when b's request was made");
        });
    }

    [Trait("case", "SC-timeline-R42-T1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R42_T1_ASupersededExtractionThatIgnoresItsTokenNeverReachesTheBand()
    {
        WithPump(pump =>
        {
            var waves = new SplitViewModelWaveformTests.GatedWaveformService { IgnoreCancellation = true, InlineRelease = true };
            var r = BuildWave(waves: waves);
            Load(r.Vm, pump, PathA);
            Load(r.Vm, pump, PathB);
            r.Waves.RequestTokens[0].IsCancellationRequested.Should().BeTrue("precondition: a was cancelled, but its service ignores the token");

            r.Waves.Release(PathA, new[] { 0.9f, 0.9f });
            Flush(pump);

            r.Vm.Waveform.IsLoading.Should().BeTrue("a's late peaks were dropped: b's extraction is still the current one");
            r.Vm.Waveform.HasAudio.Should().BeFalse();
            r.Vm.Waveform.Peaks.Should().BeEmpty();

            r.Waves.Release(PathB, new[] { 0.2f, 0.4f });

            r.Vm.Waveform.Peaks.Should().Equal(0.2f, 0.4f);
            r.Vm.Waveform.HasAudio.Should().BeTrue();
            r.Vm.Waveform.IsLoading.Should().BeFalse();
        });
    }

    // ---- R45 / R46: how the result is mapped and where it is committed -------------------------------

    [Trait("case", "SC-timeline-R45-F1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R45_F1_AFaultedExtractionHidesTheBandAndRethrowsNothing()
    {
        WithPump(pump =>
        {
            var r = BuildWave();
            Load(r.Vm, pump, PathA);
            r.Vm.Waveform.IsLoading.Should().BeTrue("precondition: a's extraction is in flight");
            r.Waves.Fail(PathA, new IOException("disk gone"));

            Action drain = () => pump.RunUntil(() => !r.Vm.Waveform.IsLoading);

            drain.Should().NotThrow("the continuation maps a faulted task to a hidden band and never rethrows");
            r.Vm.Waveform.HasAudio.Should().BeFalse();
            r.Vm.Waveform.Peaks.Should().BeEmpty();
            r.Vm.Waveform.IsLoading.Should().BeFalse();
        });
    }

    [Trait("case", "SC-timeline-R45-F2")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R45_F2_ACancelledButCurrentExtractionHidesTheBand()
    {
        WithPump(pump =>
        {
            var r = BuildWave();
            Load(r.Vm, pump, PathA);
            r.Vm.Waveform.IsLoading.Should().BeTrue("precondition: a's extraction is in flight");
            r.Waves.RequestTokens[0].IsCancellationRequested.Should().BeFalse("precondition: the task ends cancelled on its own, the view model's token is not cancelled");

            r.Waves.CancelGate(PathA);
            pump.RunUntil(() => !r.Vm.Waveform.IsLoading);

            r.Vm.Waveform.HasAudio.Should().BeFalse();
            r.Vm.Waveform.Peaks.Should().BeEmpty();
            r.Vm.Waveform.IsLoading.Should().BeFalse();
        });
    }

    [Trait("case", "SC-timeline-R46-S1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R46_S1_TheResultIsCommittedOnTheCapturedSynchronizationContext()
    {
        WithPump(pump =>
        {
            var r = BuildWave();
            var testThread = Environment.CurrentManagedThreadId;
            var threads = new List<int>();
            r.Vm.Waveform.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(WaveformViewModel.HasAudio))
                {
                    threads.Add(Environment.CurrentManagedThreadId);
                }
            };
            Load(r.Vm, pump, PathA);

            r.Waves.Release(PathA, new[] { 0.5f });

            r.Vm.Waveform.IsLoading.Should().BeTrue("nothing is applied before the pump runs the posted continuation");
            pump.RunUntil(() => !r.Vm.Waveform.IsLoading);
            r.Vm.Waveform.HasAudio.Should().BeTrue();
            threads.Should().NotBeEmpty("HasAudio changed when the peaks were applied");
            threads.Should().OnlyContain(id => id == testThread, "the result was committed on the pump's (test) thread, not on a thread-pool thread");
        });
    }

    [Trait("case", "SC-timeline-R46-S2")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R46_S2_WithNoSynchronizationContextTheResultIsCommittedOnTheDefaultScheduler()
    {
        var prior = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            SynchronizationContext.Current.Should().BeNull("precondition: this case runs with no synchronization context");
            var r = BuildWave();
#pragma warning disable xUnit1031 // kept synchronous by design (R46-S2): the case needs a thread with no synchronization context, and a blocking wait there cannot deadlock
            r.Vm.LoadAsync(PathA).GetAwaiter().GetResult();
#pragma warning restore xUnit1031
            r.Vm.Waveform.IsLoading.Should().BeTrue("precondition: a's extraction is in flight");
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool? onPoolThread = null;
            r.Vm.Waveform.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(WaveformViewModel.HasAudio) && r.Vm.Waveform.HasAudio)
                {
                    onPoolThread = Thread.CurrentThread.IsThreadPoolThread;
                    done.TrySetResult();
                }
            };

            r.Waves.Release(PathA, new[] { 0.5f });

#pragma warning disable xUnit1031 // kept synchronous by design (R46-S2): see above
            done.Task.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("the result was committed without any context to post to");
#pragma warning restore xUnit1031
            onPoolThread.Should().BeTrue("with no context the continuation runs on TaskScheduler.Default, a thread-pool thread");
            r.Vm.Waveform.HasAudio.Should().BeTrue();
            r.Vm.Waveform.Peaks.Should().Equal(0.5f);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prior);
        }
    }

    // ---- R48: the sweep of the outgoing file's cache is guarded --------------------------------------

    [Trait("case", "SC-timeline-R48-F1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R48_F1_TheFirstLoadSweepsNothing()
    {
        WithPump(pump =>
        {
            var r = BuildWave();

            Load(r.Vm, pump, PathA);

            r.Waves.Requests.Should().ContainSingle().Which.Should().Be(PathA, "precondition: the load really started its extraction");
            r.Waves.Cleared.Should().BeEmpty();
        });
    }

    [Trait("case", "SC-timeline-R48-F2")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R48_F2_ReloadingTheSamePathSweepsNothing()
    {
        WithPump(pump =>
        {
            var r = BuildWave();
            Load(r.Vm, pump, PathA);
            Resolve(r, pump, PathA, new[] { 0.3f });

            Load(r.Vm, pump, PathA);

            r.Waves.Cleared.Should().BeEmpty();
            r.Waves.Requests.Should().Equal(PathA, PathA);
        });
    }

    [Trait("case", "SC-timeline-R48-B1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R48_B1_APathThatDiffersOnlyInCaseIsAnotherPathAndIsSwept()
    {
        WithPump(pump =>
        {
            var r = BuildWave();
            Load(r.Vm, pump, PathA);

            Load(r.Vm, pump, PathAUpper);

            r.Waves.Cleared.Should().Equal(PathA);
        });
    }

    // ---- R49: Clear cancels the extraction, and is a no-op when it cannot run -----------------------

    [Trait("case", "SC-timeline-R49-T1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R49_T1_AnExtractionThatIgnoresItsTokenNeverReShowsTheBandAfterClear()
    {
        WithPump(pump =>
        {
            var waves = new SplitViewModelWaveformTests.GatedWaveformService { IgnoreCancellation = true, InlineRelease = true };
            var r = BuildWave(waves: waves);
            Load(r.Vm, pump, PathA);
            r.Vm.Waveform.IsLoading.Should().BeTrue("precondition: a's extraction is in flight");

            r.Vm.ClearCommand.Execute(null);
            r.Vm.HasFile.Should().BeFalse("precondition: Clear really ran");
            r.Waves.Release(PathA, new[] { 0.5f, 0.5f });
            Flush(pump);

            r.Vm.Waveform.HasAudio.Should().BeFalse();
            r.Vm.Waveform.Peaks.Should().BeEmpty();
            r.Vm.Waveform.IsLoading.Should().BeFalse();
        });
    }

    [Trait("case", "SC-timeline-R49-F1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R49_F1_ClearWithNoFileLoadedIsANoOp()
    {
        WithPump(_ =>
        {
            var r = BuildWave();
            r.Vm.ClearCommand.CanExecute(null).Should().BeFalse("precondition: no file is loaded");

            r.Vm.ClearCommand.Execute(null);

            r.Waves.Cleared.Should().BeEmpty();
            r.Vm.Waveform.IsLoading.Should().BeFalse();
            r.Vm.Waveform.HasAudio.Should().BeFalse();
        });
    }

    [Trait("case", "SC-timeline-R49-F2")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R49_F2_ClearWhileASplitRunsIsANoOp()
    {
        WithPump(pump =>
        {
            var engine = new LoadDuringRunTests.ParkedSplitEngine();
            var r = BuildWave(engine);
            var run = ParkASplit(r, engine, pump);
            r.Vm.CanClear.Should().BeFalse("precondition: a running split disables Clear");

            r.Vm.ClearCommand.Execute(null);

            r.Waves.Cleared.Should().BeEmpty();
            r.Vm.Waveform.HasAudio.Should().BeTrue();
            r.Vm.Waveform.Peaks.Should().Equal(0.4f);

            engine.Release();
            pump.RunUntil(() => run.IsCompleted);
        });
    }

    // ---- R52 / R53: one band, and an inert fallback service -----------------------------------------

    [Trait("case", "SC-timeline-R52-S1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R52_S1_SplitViewModelWaveformIsTheTimelinesBand()
    {
        WithPump(pump =>
        {
            var r = BuildWave();
            r.Vm.Waveform.Should().BeSameAs(r.Vm.Timeline.Waveform, "there is exactly one band view model");
            Load(r.Vm, pump, PathA);

            Resolve(r, pump, PathA, new[] { 0.1f, 0.9f });

            r.Vm.Timeline.Waveform.Peaks.Should().Equal(0.1f, 0.9f);
            r.Vm.Timeline.Waveform.HasAudio.Should().BeTrue();
        });
    }

    [Trait("case", "SC-timeline-R53-S1")]
    [Trait("serves-spec", "SPEC-014")]
    [Fact]
    public void SC_timeline_R53_S1_ANullWaveformServiceLeavesTheBandHiddenAndClearSafe()
    {
        WithPump(pump =>
        {
            var vm = new SplitViewModel(
                new BulkFakeProbe(), new ThrowingFakeSplitEngine(), new SnapPlayer(), new FakeSettings(), thumbnails: null, waveforms: null);
            Load(vm, pump, PathA);
            pump.RunUntil(() => !vm.Waveform.IsLoading);
            vm.HasFile.Should().BeTrue("precondition: the file loaded");

            vm.Waveform.HasAudio.Should().BeFalse();
            vm.Waveform.Peaks.Should().BeEmpty();
            Action clear = () => vm.ClearCommand.Execute(null);
            clear.Should().NotThrow("Clear on the inert service is safe");
            vm.HasFile.Should().BeFalse("precondition: Clear really ran");
            vm.Waveform.IsLoading.Should().BeFalse();
        });
    }
}
