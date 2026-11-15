using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Media;
using VideoSplitJoiner.App.Settings;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.App.Tests.Scenario;

/// <summary>
/// G-060 / T-261 — the Split screen rules (SPEC-010) that nothing proved at the scenario layer, through the real
/// <see cref="SplitViewModel"/> with its real <see cref="CutMarkerViewModel"/>, <see cref="SplitSegmentViewModel"/>,
/// <see cref="TimelineViewModel"/> and <see cref="OperationViewModel"/>. The probe, the split engine, the player and
/// the disposer are the faked boundary, with the doubles the existing tests already use (<see cref="BulkFakeProbe"/>,
/// <see cref="ThrowingFakeSplitEngine"/>, <see cref="FakeSettings"/>, <see cref="SnapPlayer"/> and the nested doubles of
/// the Split test classes); the two file-shaped cases use the real <see cref="AppSettings"/> on a temp file.
///
/// <para>One test per case line of the ticket; each carries <c>[Trait("case", id)]</c> and
/// <c>[Trait("serves-spec", "SPEC-010")]</c>, and its method name starts with the case id (<c>-</c> as <c>_</c>).
/// Nothing sleeps and no test reads a clock (the shared pump's 5 s deadline is the only one, and is never reached):
/// posted work runs only through a pump or an
/// <see cref="SplitViewModelPartProgressTests.OrderedSyncContext"/>. Fractions that sit near the 0.01 epsilon are dyadic
/// (0.25, 0.2578125, 0.265625), so no floating-point rounding decides a case.</para>
///
/// <para>Every VM here is built over a <see cref="FakeSettings"/> or an explicit <see cref="AppSettings"/> path under one
/// fresh <c>vsj-sc-split-&lt;guid&gt;</c> folder (deleted in <see cref="Dispose"/>). A VM built without a settings argument
/// falls back to the real store, whose path the test assembly redirects since T-140 (<c>AppSettings.DefaultFilePathOverride</c>);
/// this class does not rely on that redirect.</para>
/// </summary>
public sealed class SplitScreenScenarioTests : IDisposable
{
    private const string Clip = @"C:\videos\clip.mp4";
    private const string PathA = @"C:\videos\a.mp4";
    private const string PathB = @"C:\videos\b.mp4";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-sc-split-" + Guid.NewGuid().ToString("N"));

    public SplitScreenScenarioTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    // ---- helpers ----------------------------------------------------------------------------------

    private static TimeSpan Sec(double seconds) => TimeSpan.FromSeconds(seconds);

    private static BulkFakeProbe UniformProbe(double stepSeconds)
    {
        var probe = new BulkFakeProbe();
        probe.SetUniform(Clip, Sec(60), stepSeconds);
        return probe;
    }

    private static async Task<SplitViewModel> LoadedAsync(
        IMediaProbe probe, ISplitEngine engine, IMediaPlayer? player = null, IAppSettings? settings = null)
    {
        var vm = new SplitViewModel(probe, engine, player, settings ?? new FakeSettings());
        await vm.LoadAsync(Clip);
        return vm;
    }

    /// <summary>A 60 s clip whose only keyframes are <paramref name="keyframes"/>, loaded on a VM that is never run.</summary>
    private static async Task<SplitViewModel> LoadWithKeyframesAsync(params TimeSpan[] keyframes)
    {
        var probe = new BulkFakeProbe();
        probe.ByPath[Clip] = (Sec(60), keyframes);
        return await LoadedAsync(probe, new ThrowingFakeSplitEngine());
    }

    private static IReadOnlyList<TimeSpan> EverySecondTo10() => Enumerable.Range(0, 11).Select(i => Sec(i)).ToArray();

    private static SplitSegment Segment(string path, double start, double end) => new(path, Sec(start), Sec(end), Sec(start), TimeSpan.Zero);

    private static List<(PartRowState WriteState, double PartFraction)> Rows(SplitViewModel vm) =>
        vm.Segments.Select(s => (s.WriteState, s.PartFraction)).ToList();

    /// <summary>Run <paramref name="body"/> under a single-threaded pump so posted continuations are deterministic (the pattern of SplitViewModelNonBlockingLoadTests).</summary>
    private static void WithPump(Action<SplitViewModelNonBlockingLoadTests.Pump> body)
    {
        var prior = SynchronizationContext.Current;
        var pump = new SplitViewModelNonBlockingLoadTests.Pump();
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

    /// <summary>
    /// Run everything already posted to the pump, so a continuation the VM posted late has run before the next assertion.
    /// <c>RunUntil(KeyframesReady)</c> stops after the first posted continuation; the resolve of a pending cut is posted right
    /// behind it. The shared <c>GatedProbe</c> completes its gate on the thread pool, which then posts both, so a barrier
    /// posted this way could in theory still queue ahead of the second one on a starved machine. That can only miss a
    /// regression (a false pass); it can never fail a correct build.
    /// </summary>
    private static void Settle(SplitViewModelNonBlockingLoadTests.Pump pump)
    {
        var settled = false;
        pump.Post(_ => settled = true, null);
        pump.RunUntil(() => settled);
    }

    /// <summary>Run <paramref name="body"/> with an <see cref="SplitViewModelPartProgressTests.OrderedSyncContext"/> current and a final drain after it (the WithOrderedDispatchAsync pattern, with the context handed to the body so an engine hook can drain INSIDE the run).</summary>
    private static async Task WithOrderedAsync(Func<SplitViewModelPartProgressTests.OrderedSyncContext, Task> body)
    {
        var previous = SynchronizationContext.Current;
        var ctx = new SplitViewModelPartProgressTests.OrderedSyncContext();
        SynchronizationContext.SetSynchronizationContext(ctx);
        try
        {
            await body(ctx).ConfigureAwait(true);
            ctx.Drain();
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    /// <summary>Load the 60 s clip (keyframes every second) and cut it at 20 s and 40 s: three rows, all selected.</summary>
    private static async Task LoadThreeRowsAsync(SplitViewModel vm)
    {
        await vm.LoadAsync(Clip);
        vm.OutputDir = @"C:\out";
        vm.AddMarker(Sec(20));
        vm.AddMarker(Sec(40));
        vm.Segments.Should().HaveCount(3, "precondition: two cuts make three rows");
        vm.Segments.Should().OnlyContain(s => s.IsSelected, "precondition: every row is selected");
    }

    // ---- load (R2, R7, R8, R9) --------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-split-screen-R2-F1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R2_F1_AFileThatCannotBeProbed_LeavesTheScreenUnloadedWithAFriendlyError()
    {
        var probe = new BulkFakeProbe();
        probe.FailProbePaths.Add(@"C:\videos\bad.mp4");
        var vm = new SplitViewModel(probe, new ThrowingFakeSplitEngine(), player: null, new FakeSettings());

        await vm.LoadAsync(@"C:\videos\bad.mp4");

        vm.Operation.Error.Should().NotBeNull();
        vm.Operation.Error!.Category.Should().Be(ErrorCategory.CorruptInput);
        vm.HasFile.Should().BeFalse();
        vm.InputPath.Should().BeNull();
        vm.Segments.Should().BeEmpty();
        vm.ClearCommand.CanExecute(null).Should().BeFalse();
        vm.StatusText.Should().NotBeNullOrWhiteSpace("R2 mirrors a short line into StatusText (beyond the case line, which asserts the rest)");
    }

    [Fact]
    [Trait("case", "SC-split-screen-R7-B1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R7_B1_AMeanGopOfExactlyFourSeconds_RaisesNoWarning()
    {
        var vm = await LoadWithKeyframesAsync(Sec(0), Sec(4.000));

        vm.KeyframesReady.Should().BeTrue();
        vm.KeyframeWarning.Should().BeNull("the threshold is exclusive: 4 s is not coarse");
    }

    [Fact]
    [Trait("case", "SC-split-screen-R7-B2")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R7_B2_AMeanGopJustOverFourSeconds_RaisesTheWarning()
    {
        var vm = await LoadWithKeyframesAsync(Sec(0), Sec(4.001));

        vm.KeyframesReady.Should().BeTrue();
        vm.KeyframeWarning.Should().NotBeNull("4.001 s is over the coarse threshold");
    }

    [Fact]
    [Trait("case", "SC-split-screen-R7-B3")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R7_B3_AMeanGopJustUnderFourSeconds_RaisesNoWarning()
    {
        var vm = await LoadWithKeyframesAsync(Sec(0), Sec(3.999));

        vm.KeyframesReady.Should().BeTrue();
        vm.KeyframeWarning.Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-split-screen-R8-F1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R8_F1_AFileWhoseFolderResolvesToNothing_LeavesTheOutputFolderAlone()
    {
        // The premise of the case: a drive root has no parent folder.
        Path.GetDirectoryName(Path.GetFullPath(@"C:\")).Should().BeNull("precondition: C:\\ has no directory name");
        var vm = new SplitViewModel(new BulkFakeProbe(), new ThrowingFakeSplitEngine(), player: null, new FakeSettings());

        await vm.LoadAsync(@"C:\videos\a.mp4");
        vm.OutputDir.Should().Be(@"C:\videos", "precondition: the first load anchored the output folder");

        await vm.LoadAsync(@"C:\");

        vm.InputPath.Should().Be(@"C:\");
        vm.OutputDir.Should().Be(@"C:\videos", "a null folder must not blank the output folder");
    }

    [Fact]
    [Trait("case", "SC-split-screen-R9-F1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R9_F1_AFailedLoad_DoesNotRecordTheInputFolder()
    {
        var settings = new FakeSettings { LastInputDir = @"D:\keep" };
        var probe = new BulkFakeProbe();
        probe.FailProbePaths.Add(@"C:\videos\bad.mp4");
        var vm = new SplitViewModel(probe, new ThrowingFakeSplitEngine(), player: null, settings);

        await vm.LoadAsync(@"C:\videos\bad.mp4");

        vm.Operation.Error.Should().NotBeNull("precondition: the load really failed");
        settings.LastInputDir.Should().Be(@"D:\keep");
    }

    // ---- adding cuts (R12, R15, R16, R35, R36) ----------------------------------------------------

    [Fact]
    [Trait("case", "SC-split-screen-R12-F1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R12_F1_TwoRequestsThatSnapToTheSameKeyframe_MakeOneMarker()
    {
        var vm = await LoadedAsync(UniformProbe(1.0), new ThrowingFakeSplitEngine());

        vm.AddMarker(Sec(4.6));
        vm.AddMarker(Sec(5.4));

        vm.Markers.Should().ContainSingle();
        vm.Markers[0].Snapped.Should().Be(Sec(5));
    }

    [Fact]
    [Trait("case", "SC-split-screen-R15-F1")]
    [Trait("serves-spec", "SPEC-010")]
    public void SC_split_screen_R15_F1_AMarkerRemovedWhileItsSnapIsPending_IsNotReAddedWhenTheScanLands()
    {
        // Pins the outcome (nothing is re-added), not the guard: the `Markers.Contains` check alone is unobservable, because the
        // re-position step already ignores a marker that is not in the list.
        WithPump(pump =>
        {
            var probe = new SplitViewModelNonBlockingLoadTests.GatedProbe();
            var vm = new SplitViewModel(probe, new ThrowingFakeSplitEngine(), player: null, new FakeSettings());
            var load = vm.LoadAsync(PathA);
            pump.RunUntil(() => load.IsCompleted);

            vm.AddCutAt(Sec(3.4));
            vm.Markers.Should().ContainSingle("precondition: the cut was placed while the scan is gated");
            vm.Markers[0].IsSnapPending.Should().BeTrue("precondition: the cut is waiting on the scan");
            vm.RemoveMarkerCommand.Execute(vm.Markers[0]);
            vm.Markers.Should().BeEmpty();

            probe.Release(PathA, EverySecondTo10());
            pump.RunUntil(() => vm.KeyframesReady);
            Settle(pump);

            vm.Markers.Should().BeEmpty("the resolve of a removed marker re-adds nothing");
        });
    }

    [Fact]
    [Trait("case", "SC-split-screen-R15-F2")]
    [Trait("serves-spec", "SPEC-010")]
    public void SC_split_screen_R15_F2_APendingResolveOfAClearedFile_NeverTouchesTheNextFilesMarkers()
    {
        // Pins the outcome, not the guards: Clear already empties the list, so each staleness guard alone is unobservable here.
        WithPump(pump =>
        {
            var probe = new SplitViewModelNonBlockingLoadTests.GatedProbe();
            var vm = new SplitViewModel(probe, new ThrowingFakeSplitEngine(), player: null, new FakeSettings());
            var loadA = vm.LoadAsync(PathA);
            pump.RunUntil(() => loadA.IsCompleted);
            vm.AddCutAt(Sec(3.4));
            vm.Markers.Should().ContainSingle("precondition: the cut on a is pending");

            vm.ClearCommand.Execute(null);
            vm.Markers.Should().BeEmpty();
            vm.HasFile.Should().BeFalse();

            var loadB = vm.LoadAsync(PathB);
            pump.RunUntil(() => loadB.IsCompleted);
            vm.AddCutAt(Sec(7.0));
            probe.Release(PathB, EverySecondTo10());
            pump.RunUntil(() => vm.KeyframesReady && vm.Markers.Count == 1 && !vm.Markers[0].IsSnapPending);
            Settle(pump);

            vm.Markers.Should().ContainSingle("nothing from a came back");
            vm.Markers[0].Requested.Should().Be(Sec(7.0));
            vm.Markers[0].Snapped.Should().Be(Sec(7));
        });
    }

    [Fact]
    [Trait("case", "SC-split-screen-R16-F1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R16_F1_AnEmptyKeyframeList_FallsBackToAnIdentitySnap()
    {
        var probe = new BulkFakeProbe();
        probe.ByPath[Clip] = (Sec(60), Array.Empty<TimeSpan>());
        var vm = await LoadedAsync(probe, new ThrowingFakeSplitEngine());

        vm.KeyframesReady.Should().BeTrue();
        vm.Keyframes.Should().BeEmpty();

        vm.AddMarker(Sec(3.4));

        var marker = vm.Markers.Should().ContainSingle().Subject;
        marker.IsSnapPending.Should().BeFalse();
        marker.Snapped.Should().Be(Sec(3.4));
        marker.Delta.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    [Trait("case", "SC-split-screen-R35-D1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R35_D1_ManualCaptureAndTimelineClickGestures_ShareOneSnapAndOneDedupe()
    {
        var player = new SnapPlayer();
        var vm = await LoadedAsync(UniformProbe(1.0), new ThrowingFakeSplitEngine(), player);
        player.MakeReady(Sec(60));

        vm.AddMarker(Sec(5.4));
        player.MovePlayheadTo(Sec(4.6));
        vm.CanSetCutAtPlayhead.Should().BeTrue("precondition: the capture gesture is live");
        vm.Player.Position.Should().Be(Sec(4.6), "precondition: the playhead is where the capture reads it");
        vm.Player.Duration.Should().Be(Sec(60), "precondition: the timeline click has a duration to map onto");
        vm.SetCutAtPlayhead();
        vm.Timeline.ClickAt(5.0 / 60.0);

        vm.Markers.Should().ContainSingle("one snap and one dedupe for every gesture");
        vm.Markers[0].Snapped.Should().Be(Sec(5));
    }

    [Fact]
    [Trait("case", "SC-split-screen-R36-B1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R36_B1_TypingTheValueJustSeeded_DoesNotStopThePlayheadFollow()
    {
        var player = new SnapPlayer();
        var vm = await LoadedAsync(new BulkFakeProbe(), new ThrowingFakeSplitEngine(), player);
        player.MakeReady(Sec(60));

        player.MovePlayheadTo(Sec(30));
        vm.NewMarkerPosition.Should().Be(Sec(30));

        vm.NewMarkerPosition = Sec(30);
        player.MovePlayheadTo(Sec(45));

        vm.NewMarkerPosition.Should().Be(Sec(45), "a set equal to the seeded value is not a user edit, so it is still following");
    }

    // ---- running the split (R28, R30, R31, R32, R39) ----------------------------------------------

    [Fact]
    [Trait("case", "SC-split-screen-R28-S1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R28_S1_TheRequestCarriesTheRequestedTimesSortedNotTheSnappedOnes()
    {
        // Pins Requested-not-Snapped. The "sorted" half is unobservable with these inputs: the markers are kept in Snapped order
        // and nearest-keyframe snapping never reverses order, so the requested times are already ascending.
        var engine = new SplitViewModelTests.FakeSplitEngine();
        var vm = await LoadedAsync(UniformProbe(10.0), engine);
        vm.OutputDir = @"C:\out";
        vm.AddMarker(Sec(33));
        vm.AddMarker(Sec(12));
        vm.Markers.Select(m => m.Snapped).Should().Equal(new[] { Sec(10), Sec(30) }, "precondition: the two cuts snapped to 10 s and 30 s");

        await vm.RunSplitAsync();

        engine.LastRequest.Should().NotBeNull();
        engine.LastRequest!.CutPoints.Should().Equal(new[] { Sec(12), Sec(33) });
    }

    [Fact]
    [Trait("case", "SC-split-screen-R30-F1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R30_F1_OverwriteOff_IsPassedToTheEngineAsOff()
    {
        var engine = new SplitViewModelTests.FakeSplitEngine();
        var vm = await LoadedAsync(UniformProbe(1.0), engine);
        vm.OutputDir = @"C:\out";
        vm.AddMarker(Sec(30));
        vm.Overwrite = false;

        await vm.RunSplitAsync();

        engine.LastRequest.Should().NotBeNull();
        engine.LastRequest!.Overwrite.Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-split-screen-R31-S1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R31_S1_ASuccessfulThreePartRun_CompletesWithACountOfThree()
    {
        var engine = new SplitViewModelTests.FakeSplitEngine
        {
            Handler = _ => Task.FromResult(new SplitResult(
                new[] { Segment(@"C:\out\p1.mp4", 0, 20), Segment(@"C:\out\p2.mp4", 20, 40), Segment(@"C:\out\p3.mp4", 40, 60) },
                Array.Empty<string>())),
        };
        var vm = await LoadedAsync(UniformProbe(1.0), engine);
        vm.OutputDir = @"C:\out";
        vm.AddMarker(Sec(20));
        vm.AddMarker(Sec(40));

        await vm.RunSplitAsync();

        vm.Operation.State.Should().Be(OperationState.Completed);
        vm.Operation.ResultSummary.Should().NotBeNullOrEmpty().And.Contain("3");
    }

    [Fact]
    [Trait("case", "SC-split-screen-R31-S2")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R31_S2_ASubsetRun_CompletesWithACountOfTwo()
    {
        var engine = new SplitViewModelTests.FakeSplitEngine
        {
            Handler = _ => Task.FromResult(new SplitResult(
                new[] { Segment(@"C:\out\p1.mp4", 0, 20), Segment(@"C:\out\p3.mp4", 40, 60) },
                Array.Empty<string>())),
        };
        var vm = await LoadedAsync(UniformProbe(1.0), engine);
        vm.OutputDir = @"C:\out";
        vm.AddMarker(Sec(20));
        vm.AddMarker(Sec(40));
        vm.Segments[1].IsSelected = false;

        await vm.RunSplitAsync();

        vm.Operation.State.Should().Be(OperationState.Completed);
        vm.Operation.ResultSummary.Should().NotBeNullOrEmpty().And.Contain("2");
    }

    [Fact]
    [Trait("case", "SC-split-screen-R32-F1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R32_F1_AFailedSplit_DoesNotRecordTheOutputFolder()
    {
        var settings = new FakeSettings { LastOutputDir = @"D:\prev" };
        var engine = new SplitViewModelTests.FakeSplitEngine { Handler = _ => throw new SplitException("disk full") };
        var vm = await LoadedAsync(UniformProbe(1.0), engine, settings: settings);
        vm.OutputDir = @"C:\out";
        vm.AddMarker(Sec(30));

        await vm.RunSplitAsync();

        vm.Operation.State.Should().Be(OperationState.Failed);
        settings.LastOutputDir.Should().Be(@"D:\prev");
    }

    [Fact]
    [Trait("case", "SC-split-screen-R39-T1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R39_T1_ClearAfterAFailedRun_ResetsTheOperationToIdle()
    {
        var engine = new SplitViewModelTests.FakeSplitEngine { Handler = _ => throw new SplitException("x") };
        var vm = await LoadedAsync(UniformProbe(1.0), engine);
        vm.OutputDir = @"C:\out";
        vm.AddMarker(Sec(30));
        await vm.RunSplitAsync();
        vm.Operation.State.Should().Be(OperationState.Failed);
        vm.Operation.Error.Should().NotBeNull();

        vm.ClearCommand.Execute(null);

        vm.Operation.State.Should().Be(OperationState.Idle);
        vm.Operation.Error.Should().BeNull();
        vm.StatusText.Should().BeNull();
    }

    // ---- releasing the source (R55) ---------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-split-screen-R55-T1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R55_T1_ThePlayerIsUnloadedBeforeTheDisposerIsAsked()
    {
        var source = Path.Combine(_dir, "source.mp4");
        var part1 = Path.Combine(_dir, "part1.mp4");
        var part2 = Path.Combine(_dir, "part2.mp4");
        File.WriteAllBytes(source, new byte[1024]);
        File.WriteAllBytes(part1, new byte[1]);
        File.WriteAllBytes(part2, new byte[1]);

        var player = new SnapPlayer();
        var asked = false;
        TimeSpan? durationAtAsk = Sec(-1);
        var disposer = new SplitDeleteOriginalTests.RecordingDisposer
        {
            OnAsked = _ =>
            {
                asked = true;
                durationAtAsk = player.Duration;
            },
        };
        var vm = new SplitViewModel(
            new BulkFakeProbe(), new SplitDeleteOriginalTests.ScriptedSplitEngine(new[] { part1, part2 }), player, new FakeSettings(),
            originalDisposer: disposer);
        await vm.LoadAsync(source);
        player.MakeReady(Sec(60));
        vm.AddCutAtCommand.Execute(Sec(10));
        vm.OutputDir = _dir;
        await vm.RunSplitAsync();
        player.Duration.Should().Be(Sec(60), "precondition: the player still has the source open when the user asks to delete it");

        vm.ConfirmDeleteOriginal = (_, _) => true;
        vm.DeleteOriginal();

        disposer.Asked.Should().Equal(source);
        asked.Should().BeTrue();
        durationAtAsk.Should().BeNull("Unload clears the player's duration; Stop would not");
    }

    // ---- the auto-delete flags (R61) --------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-split-screen-R61-S1")]
    [Trait("serves-spec", "SPEC-010")]
    public void SC_split_screen_R61_S1_BothFlagsPersistedOn_ReadBackOn()
    {
        var settings = new FakeSettings { SplitAutoDeleteSource = true, SplitAutoEmptyRecycleBin = true };

        var vm = new SplitViewModel(new BulkFakeProbe(), new ThrowingFakeSplitEngine(), player: null, settings);

        vm.AutoDeleteSource.Should().BeTrue();
        vm.AutoEmptyRecycleBin.Should().BeTrue();
    }

    [Fact]
    [Trait("case", "SC-split-screen-R61-F1")]
    [Trait("serves-spec", "SPEC-010")]
    public void SC_split_screen_R61_F1_ASettingsFileFromBeforeTheFeature_LeavesBothFlagsOff()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, """{"LastInputDir":"C:\\videos"}""");

        var vm = new SplitViewModel(new BulkFakeProbe(), new ThrowingFakeSplitEngine(), player: null, new AppSettings(path));

        vm.AutoDeleteSource.Should().BeFalse();
        vm.AutoEmptyRecycleBin.Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-split-screen-R61-F2")]
    [Trait("serves-spec", "SPEC-010")]
    public void SC_split_screen_R61_F2_ACorruptSettingsFile_LeavesBothFlagsOff()
    {
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, "{ not json");

        SplitViewModel? vm = null;
        var build = () => vm = new SplitViewModel(new BulkFakeProbe(), new ThrowingFakeSplitEngine(), player: null, new AppSettings(path));

        build.Should().NotThrow();
        vm!.AutoDeleteSource.Should().BeFalse();
        vm.AutoEmptyRecycleBin.Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-split-screen-R61-F3")]
    [Trait("serves-spec", "SPEC-010")]
    public void SC_split_screen_R61_F3_BulkCutsAutoDeleteFlag_DoesNotArmTheSplitScreen()
    {
        var settings = new FakeSettings { BulkAutoDeleteOriginals = true };

        var vm = new SplitViewModel(new BulkFakeProbe(), new ThrowingFakeSplitEngine(), player: null, settings);

        vm.AutoDeleteSource.Should().BeFalse();
    }

    // ---- the part rows during a run (R74, R75, R77, R78, R80, R81, R83, R84) ----------------------

    [Fact]
    [Trait("case", "SC-split-screen-R74-T1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R74_T1_ARunResetsEveryRowToPendingBeforeTheEngineStarts()
    {
        SplitViewModel? vm = null;
        List<(PartRowState WriteState, double PartFraction)>? atStart = null;
        await WithOrderedAsync(async ctx =>
        {
            var engine = new SplitViewModelPartProgressTests.PartScriptEngine
            {
                OnStart = () => atStart = Rows(vm!),
            };
            vm = new SplitViewModel(new SplitViewModelPartProgressTests.FakeProbe(), engine, player: null, new FakeSettings());
            await LoadThreeRowsAsync(vm);
            vm.Segments[0].MarkWriting(0.5);
            vm.Segments[1].MarkWriting(0.3);
            Rows(vm).Should().Contain(r => r.WriteState == PartRowState.Writing, "precondition: the rows are dirty before the run");

            await vm.RunSplitAsync();
        });

        atStart.Should().NotBeNull();
        atStart.Should().HaveCount(3);
        atStart.Should().OnlyContain(r => r.WriteState == PartRowState.Pending && r.PartFraction == 0.0);
    }

    [Fact]
    [Trait("case", "SC-split-screen-R75-S1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R75_S1_ASampleIsPostedToTheContextAndNotAppliedOnTheReportingThread()
    {
        SplitViewModel? vm = null;
        PartRowState? afterReport = null;
        PartRowState? afterDrain = null;
        await WithOrderedAsync(async ctx =>
        {
            var engine = new SplitViewModelPartProgressTests.PartScriptEngine(new PartProgress(1, 3, 0.4))
            {
                AfterReport = _ => afterReport = vm!.Segments[0].WriteState,
                BeforeReturn = () =>
                {
                    ctx.Drain();
                    afterDrain = vm!.Segments[0].WriteState;
                },
            };
            vm = new SplitViewModel(new SplitViewModelPartProgressTests.FakeProbe(), engine, player: null, new FakeSettings());
            await LoadThreeRowsAsync(vm);

            await vm.RunSplitAsync();
        });

        afterReport.Should().Be(PartRowState.Pending, "the sample was posted to the context, not applied on the reporting thread");
        afterDrain.Should().Be(PartRowState.Writing);
    }

    [Fact]
    [Trait("case", "SC-split-screen-R77-B1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R77_B1_ASampleNamingPartZero_IsASilentNoOp()
    {
        SplitViewModel? vm = null;
        List<(PartRowState WriteState, double PartFraction)>? rows = null;
        await WithOrderedAsync(async ctx =>
        {
            var engine = new SplitViewModelPartProgressTests.PartScriptEngine(new PartProgress(0, 3, 0.5))
            {
                BeforeReturn = () =>
                {
                    ctx.Drain();
                    rows = Rows(vm!);
                },
            };
            vm = new SplitViewModel(new SplitViewModelPartProgressTests.FakeProbe(), engine, player: null, new FakeSettings());
            await LoadThreeRowsAsync(vm);

            await vm.RunSplitAsync();
        });

        rows.Should().HaveCount(3);
        rows.Should().OnlyContain(r => r.WriteState == PartRowState.Pending && r.PartFraction == 0.0, "index 0 is below the 1-based range and is the reset active index, so no part transition either");
        vm!.Operation.State.Should().Be(OperationState.Completed);
    }

    [Fact]
    [Trait("case", "SC-split-screen-R78-T1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R78_T1_TheReportedPart_BecomesWritingAtItsFraction()
    {
        SplitViewModel? vm = null;
        PartRowState? state = null;
        double? frac = null;
        bool? writing = null;
        bool? done = null;
        await WithOrderedAsync(async ctx =>
        {
            var engine = new SplitViewModelPartProgressTests.PartScriptEngine(new PartProgress(1, 3, 0.4))
            {
                BeforeReturn = () =>
                {
                    ctx.Drain();
                    var row = vm!.Segments[0];
                    state = row.WriteState;
                    frac = row.PartFraction;
                    writing = row.IsWriting;
                    done = row.IsDone;
                },
            };
            vm = new SplitViewModel(new SplitViewModelPartProgressTests.FakeProbe(), engine, player: null, new FakeSettings());
            await LoadThreeRowsAsync(vm);

            await vm.RunSplitAsync();
        });

        state.Should().Be(PartRowState.Writing);
        frac.Should().Be(0.4);
        writing.Should().BeTrue();
        done.Should().BeFalse();
    }

    // R80 captures part 1's row inside the run, before the post-run sweep: the sample at 0.99 stays Writing, any sample at 1.0 or above is Done with the fraction pinned.
    private static async Task<(PartRowState State, double Fraction)> RunAndReadRowOneAsync(params PartProgress[] script)
    {
        SplitViewModel? vm = null;
        PartRowState? state = null;
        double? frac = null;
        await WithOrderedAsync(async ctx =>
        {
            var engine = new SplitViewModelPartProgressTests.PartScriptEngine(script)
            {
                BeforeReturn = () =>
                {
                    ctx.Drain();
                    state = vm!.Segments[0].WriteState;
                    frac = vm.Segments[0].PartFraction;
                },
            };
            vm = new SplitViewModel(new SplitViewModelPartProgressTests.FakeProbe(), engine, player: null, new FakeSettings());
            await LoadThreeRowsAsync(vm);

            await vm.RunSplitAsync();
        });

        state.Should().NotBeNull("the engine's BeforeReturn hook ran");
        return (state!.Value, frac!.Value);
    }

    [Fact]
    [Trait("case", "SC-split-screen-R80-B1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R80_B1_ASampleJustUnderOne_StaysWriting()
    {
        var (state, frac) = await RunAndReadRowOneAsync(new PartProgress(1, 3, 0.99));

        state.Should().Be(PartRowState.Writing);
        frac.Should().Be(0.99);
    }

    [Fact]
    [Trait("case", "SC-split-screen-R80-B2")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R80_B2_ASampleAtExactlyOne_IsDoneBeforeTheSweep()
    {
        var (state, frac) = await RunAndReadRowOneAsync(new PartProgress(1, 3, 1.0));

        state.Should().Be(PartRowState.Done);
        frac.Should().Be(1.0);
    }

    [Fact]
    [Trait("case", "SC-split-screen-R80-B3")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R80_B3_ASampleOverOne_IsDoneWithTheFractionPinned()
    {
        var (state, frac) = await RunAndReadRowOneAsync(new PartProgress(1, 3, 1.2));

        state.Should().Be(PartRowState.Done);
        frac.Should().Be(1.0, "pinned");
    }

    [Fact]
    [Trait("case", "SC-split-screen-R80-B4")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R80_B4_ATerminalSampleJustAboveTheLastOne_IsNotThrottled()
    {
        var (state, frac) = await RunAndReadRowOneAsync(new PartProgress(1, 3, 0.995), new PartProgress(1, 3, 1.0));

        state.Should().Be(PartRowState.Done);
        frac.Should().Be(1.0, "a terminal sample 0.005 above the last one is not throttled");
    }

    [Fact]
    [Trait("case", "SC-split-screen-R81-S1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R81_S1_RowsAfterTheActivePart_StayPending()
    {
        SplitViewModel? vm = null;
        List<(PartRowState WriteState, double PartFraction)>? rows = null;
        await WithOrderedAsync(async ctx =>
        {
            var engine = new SplitViewModelPartProgressTests.PartScriptEngine(new PartProgress(2, 3, 0.5))
            {
                BeforeReturn = () =>
                {
                    ctx.Drain();
                    rows = Rows(vm!);
                },
            };
            vm = new SplitViewModel(new SplitViewModelPartProgressTests.FakeProbe(), engine, player: null, new FakeSettings());
            await LoadThreeRowsAsync(vm);

            await vm.RunSplitAsync();
        });

        rows.Should().HaveCount(3);
        rows![0].WriteState.Should().Be(PartRowState.Done);
        rows[1].Should().Be((PartRowState.Writing, 0.5));
        rows[2].Should().Be((PartRowState.Pending, 0.0));
    }

    [Fact]
    [Trait("case", "SC-split-screen-R83-S1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R83_S1_ACompletedRun_SweepsTheUndershotRowToDone()
    {
        SplitViewModel? vm = null;
        PartRowState? row3BeforeSweep = null;
        await WithOrderedAsync(async ctx =>
        {
            var engine = new SplitViewModelPartProgressTests.PartScriptEngine(
                new PartProgress(1, 3, 0.5), new PartProgress(2, 3, 0.5), new PartProgress(3, 3, 0.6))
            {
                BeforeReturn = () =>
                {
                    ctx.Drain();
                    row3BeforeSweep = vm!.Segments[2].WriteState;
                },
            };
            vm = new SplitViewModel(new SplitViewModelPartProgressTests.FakeProbe(), engine, player: null, new FakeSettings());
            await LoadThreeRowsAsync(vm);

            await vm.RunSplitAsync();
        });

        row3BeforeSweep.Should().Be(PartRowState.Writing);
        vm!.Operation.State.Should().Be(OperationState.Completed);
        vm.Segments.Should().OnlyContain(s => s.WriteState == PartRowState.Done, "the success sweep, not a 1.0 sample, finished row 3");
    }

    [Fact]
    [Trait("case", "SC-split-screen-R83-F1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R83_F1_AFailedRun_IsNotSweptToDone()
    {
        SplitViewModel? vm = null;
        await WithOrderedAsync(async ctx =>
        {
            var engine = new SplitViewModelPartProgressTests.PartScriptEngine(new PartProgress(1, 3, 0.5))
            {
                BeforeReturn = () => ctx.Drain(),
                ThrowAtEnd = new SplitException("disk full"),
            };
            vm = new SplitViewModel(new SplitViewModelPartProgressTests.FakeProbe(), engine, player: null, new FakeSettings());
            await LoadThreeRowsAsync(vm);

            await vm.RunSplitAsync();
        });

        vm!.Operation.State.Should().Be(OperationState.Failed);
        vm.Segments[0].WriteState.Should().NotBe(PartRowState.Done);
        vm.Segments[1].WriteState.Should().Be(PartRowState.Pending);
        vm.Segments[2].WriteState.Should().Be(PartRowState.Pending);
    }

    // R84: row 1 after a first sample at 0.25 and a second sample, read inside the run.
    private static async Task<double> RunAndReadRowOneFractionAsync(params PartProgress[] script)
    {
        var (_, frac) = await RunAndReadRowOneAsync(script);
        return frac;
    }

    [Fact]
    [Trait("case", "SC-split-screen-R84-B1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R84_B1_AMoveBelowTheEpsilon_IsNotPushed()
    {
        var frac = await RunAndReadRowOneFractionAsync(new PartProgress(1, 3, 0.25), new PartProgress(1, 3, 0.2578125));

        frac.Should().Be(0.25, "a move of 0.0078125 < 0.01 is not pushed");
    }

    [Fact]
    [Trait("case", "SC-split-screen-R84-B2")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R84_B2_AMoveAboveTheEpsilon_IsPushed()
    {
        var frac = await RunAndReadRowOneFractionAsync(new PartProgress(1, 3, 0.25), new PartProgress(1, 3, 0.265625));

        frac.Should().Be(0.265625, "a move of 0.015625 >= 0.01 is pushed");
    }

    [Fact]
    [Trait("case", "SC-split-screen-R84-T1")]
    [Trait("serves-spec", "SPEC-010")]
    public async Task SC_split_screen_R84_T1_TheFirstSampleOfANewPart_LandsAlthoughItEqualsTheLastPushedFraction()
    {
        // Pins the outcome. The tracker reset to -1 and the "row not yet Writing" clause each let this sample through on their own,
        // so only removing both fails the case; the reset by itself is not observable.
        SplitViewModel? vm = null;
        PartRowState? state = null;
        double? frac = null;
        await WithOrderedAsync(async ctx =>
        {
            var engine = new SplitViewModelPartProgressTests.PartScriptEngine(new PartProgress(1, 3, 0.5), new PartProgress(2, 3, 0.5))
            {
                BeforeReturn = () =>
                {
                    ctx.Drain();
                    state = vm!.Segments[1].WriteState;
                    frac = vm.Segments[1].PartFraction;
                },
            };
            vm = new SplitViewModel(new SplitViewModelPartProgressTests.FakeProbe(), engine, player: null, new FakeSettings());
            await LoadThreeRowsAsync(vm);

            await vm.RunSplitAsync();
        });

        state.Should().Be(PartRowState.Writing);
        frac.Should().Be(0.5);
    }
}
