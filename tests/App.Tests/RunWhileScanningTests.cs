using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.App.Views;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-253 (SPEC-011, the owner's note T-251) — <b>Run can be pressed while videos are still scanning.</b> The run fixes its
/// scope at the click, waits inside its operation for the rows of that scope to settle (keyframes in, and no Exact head's
/// IDR question still out), then starts the batch by itself, exactly as a Run pressed at that moment would.
///
/// <para><b>How these tests hold time still.</b> Every test runs under <see cref="BulkPumpContext"/>, standing in for the
/// dispatcher: a row's scan, its IDR answer and the run's wake all post their continuations there, and the test runs them.
/// The fakes complete their gates on the thread pool, and the wake goes thread pool → post, so "drain until X" is
/// <c>RunUntil(X)</c> then <c>DrainToEmpty()</c>. An assertion that something did NOT happen (no engine call, still waiting)
/// is made only after the wake it depends on has run (<see cref="BulkCutViewModel.RunWaitWakes"/> has moved). Every
/// deadline is a deadlock guard, never a timing assertion (T-137).</para>
/// </summary>
public sealed class RunWhileScanningTests
{
    private const string PathA = @"C:\v\a.mp4";
    private const string PathB = @"C:\v\b.mp4";
    private const string PathC = @"C:\v\c.mp4";
    private const string PathD = @"C:\v\d.mp4";

    private static readonly TimeSpan Deadline = BulkPumpContext.Deadline;

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static Task Immediate(TimeSpan _, CancellationToken ct) =>
        ct.IsCancellationRequested ? Task.FromCanceled(ct) : Task.CompletedTask;

    /// <summary>A delay that never ends unless cancelled, so nothing it guards ever posts to the pump.</summary>
    private static Task Parked(TimeSpan _, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);

    /// <summary>One Bulk Cut view-model under its own pump, with the fakes a run needs.</summary>
    private sealed class Rig : IDisposable
    {
        public Rig(
            bool idr = false,
            Func<TimeSpan, CancellationToken, Task>? thumbnailDelay = null,
            Func<TimeSpan, CancellationToken, Task>? openDelay = null)
        {
            Pump = BulkPumpContext.Install();
            if (idr)
            {
                Idr = new BulkIdrProbe();
                Probe = Idr.Inner;
            }
            else
            {
                Probe = new BulkFakeProbe();
            }

            Vm = new BulkCutViewModel(
                (IMediaProbe?)Idr ?? Probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), Settings, Engine,
                thumbnailDebounce: TimeSpan.FromMilliseconds(1), thumbnailDelay: thumbnailDelay ?? Immediate,
                selectionOpenDelay: openDelay ?? Immediate);
        }

        public BulkPumpContext Pump { get; }

        public BulkFakeProbe Probe { get; }

        public BulkIdrProbe? Idr { get; }

        public FakeBulkTrimEngine Engine { get; } = new();

        public FakeSettings Settings { get; } = new();

        public BulkCutViewModel Vm { get; }

        public void Dispose() => Pump.Dispose();

        /// <summary>A row whose keyframe scan has landed, with its cut set.</summary>
        public BulkItemViewModel AddReady(string path, double intro, double? outro = null, double seconds = 60, double step = 6)
        {
            Probe.SetUniform(path, S(seconds), step);
            var add = Vm.AddFilesAsync(new[] { path });
            DrainUntil(() => add.IsCompleted);
            add.GetAwaiter().GetResult();
            var row = Vm.Items.Single(i => i.Path == path);
            DrainUntil(() => row.KeyframesReady);
            row.IntroEnd.Requested = S(intro);
            if (outro is double o)
            {
                row.AddOutro(S(o));
            }

            Pump.DrainToEmpty();
            return row;
        }

        /// <summary>A probed row whose keyframe scan is held open until <see cref="BulkFakeProbe.ReleaseScan"/>; no cut yet.</summary>
        public BulkItemViewModel AddScanning(string path, double seconds = 60, double step = 6)
        {
            Probe.SetUniform(path, S(seconds), step);
            Probe.GateOnly(path);
            var add = Vm.AddFilesAsync(new[] { path });
            DrainUntil(() => add.IsCompleted);
            add.GetAwaiter().GetResult();
            var row = Vm.Items.Single(i => i.Path == path);
            row.Duration.Should().NotBeNull("precondition: the row is probed");
            row.KeyframesReady.Should().BeFalse("precondition: its keyframe scan is held open");
            return row;
        }

        /// <summary>A scanning row given a cut (it is then in Run's scope, pending).</summary>
        public BulkItemViewModel AddScanningWithCut(string path, double intro, double? outro = null, double seconds = 60, double step = 6)
        {
            var row = AddScanning(path, seconds, step);
            row.IntroEnd.Requested = S(intro);
            if (outro is double o)
            {
                row.AddOutro(S(o));
            }

            Pump.DrainToEmpty();
            return row;
        }

        /// <summary>Press Run and run what it posted; returns the run, still waiting when a scope row is pending.</summary>
        public Task Press()
        {
            var run = Vm.RunBatchAsync();
            Pump.DrainToEmpty();
            return run;
        }

        public void DrainUntil(Func<bool> done)
        {
            Pump.RunUntil(done, Deadline);
            Pump.DrainToEmpty();
        }

        /// <summary>Drain until the waiting run has woken past <paramref name="wakesBefore"/>, then run what is left.</summary>
        public void DrainPastWake(int wakesBefore) => DrainUntil(() => Vm.RunWaitWakes > wakesBefore);

        /// <summary>Drain until the run has completed, and surface any exception it ended with.</summary>
        public void Finish(Task run)
        {
            DrainUntil(() => run.IsCompleted);
            run.GetAwaiter().GetResult();
        }

        public BulkTrimItem ItemOf(BulkItemViewModel row) => Engine.ReceivedItems!.Single(i => ReferenceEquals(i.Tag, row));
    }

    /// <summary>The A1–A3 shape: a ready, valid row (intro 13 s on a 6 s grid) and a ticked row still scanning, given that cut by ⧉.</summary>
    private static (Rig Rig, BulkItemViewModel Ready, BulkItemViewModel Scanning) ReadyAndScanning()
    {
        var rig = new Rig();
        var ready = rig.AddReady(PathA, intro: 13);
        var scanning = rig.AddScanning(PathB);
        rig.Vm.ApplyToAll(ready);
        rig.Pump.DrainToEmpty();
        scanning.IntroEnd.Requested.Should().Be(S(13), "precondition: the apply reached the scanning row");
        scanning.IsVerdictPending.Should().BeTrue("precondition: its verdict is not in yet");
        return (rig, ready, scanning);
    }

    // ---- A1–A5: the press waits, then cuts by itself ------------------------------------------------

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A1_ARowStillScanning_GivenACut_NoLongerHoldsRun()
    {
        var (rig, _, scanning) = ReadyAndScanning();
        using (rig)
        {
            rig.Vm.CanRunBatch.Should().BeTrue("a scope row still scanning no longer holds Run (before T-253 it did, I37)");
            rig.Vm.RunLabel.Should().Be("Run bulk cut (1 + 1 scanning)");

            rig.Probe.ReleaseScan(PathB);
            rig.DrainUntil(() => scanning.KeyframesReady);
        }
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A2_APressWhileARowScans_StartsTheRunInAWaitingStage()
    {
        var (rig, _, _) = ReadyAndScanning();
        using (rig)
        {
            var vm = rig.Vm;
            var run = rig.Press();

            vm.BatchState.Should().Be(BulkBatchState.WaitingForScans);
            vm.Operation.IsRunning.Should().BeTrue("the wait is a stage of the run's own operation");
            vm.Operation.Progress.Should().Be(0d);
            vm.Operation.IsIndeterminate.Should().BeTrue("no fraction is reported while waiting, so the bar pulses");
            vm.Operation.TaskbarProgressState.Should().Be(System.Windows.Shell.TaskbarItemProgressState.Indeterminate);
            vm.Operation.EtaText.Should().Be("estimating…");
            vm.Operation.StatusText.Should().Be("Waiting for scans… (1 left)");
            MainViewModel.ComposeWindowTitle(vm.Operation).Should().Be("Waiting for scans 0% — Video Split / Join");
            rig.Engine.CallCount.Should().Be(0, "no engine call is made while the run waits");
            vm.CanRunBatch.Should().BeFalse("a second Run is refused while one waits");
            vm.CanClear.Should().BeFalse();
            vm.CanChangeSelection.Should().BeFalse();
            vm.Operation.CancelCommand.CanExecute(null).Should().BeTrue("Cancel is live while the run waits");
            vm.Items.Should().NotContain(i => i.RowState == RowState.Queued, "no row is queued before the batch starts");
            vm.RunScopeSummary.Should().Be("Will cut up to 2 of 2 — 1 still scanning, Run waits for them");

            rig.Probe.ReleaseScan(PathB);
            rig.Finish(run);
        }
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A3_WhenTheScanLands_TheBatchStartsByItself_OnTheResolvedSnap()
    {
        var (rig, _, scanning) = ReadyAndScanning();
        using (rig)
        {
            TimeSpan? snappedAtRun = null;
            BulkTrimItem? handed = null;
            rig.Engine.BeforeReturn = () =>
            {
                snappedAtRun = scanning.IntroEnd.Snapped;
                handed = rig.ItemOf(scanning);
            };

            var run = rig.Press();
            rig.Probe.ReleaseScan(PathB);
            rig.Finish(run);

            snappedAtRun.Should().Be(S(12), "the batch started on the resolved snap, not on the identity 13 s");
            handed!.IntroEnd.Should().Be(S(13), "the engine is handed the requested time and derives the snap itself");
            rig.Engine.CallCount.Should().Be(1, "one engine call, with no further gesture");
            rig.Engine.ReceivedItems.Should().HaveCount(2);
            rig.Vm.BatchState.Should().Be(BulkBatchState.Completed);
            rig.Vm.Operation.ResultSummary.Should().Be("Trimmed 2", "nothing was left out, so the line has no clause");
        }
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A4_TheStatusCountsDown_AsTheScopeRowsSettle_AndOnlyTheLastOneStartsTheBatch()
    {
        using var rig = new Rig();
        var b = rig.AddScanningWithCut(PathB, intro: 13);
        var c = rig.AddScanningWithCut(PathC, intro: 13);
        var d = rig.AddScanningWithCut(PathD, intro: 13);

        var run = rig.Press();
        rig.Vm.Operation.StatusText.Should().Be("Waiting for scans… (3 left)");

        foreach (var (row, path, left) in new[] { (b, PathB, 2), (c, PathC, 1) })
        {
            var wakes = rig.Vm.RunWaitWakes;
            rig.Probe.ReleaseScan(path);
            rig.DrainUntil(() => row.KeyframesReady);
            rig.DrainPastWake(wakes);

            rig.Vm.Operation.StatusText.Should().Be($"Waiting for scans… ({left} left)");
            rig.Engine.CallCount.Should().Be(0, "rows of the scope are still scanning");
        }

        rig.Probe.ReleaseScan(PathD);
        rig.DrainUntil(() => rig.Engine.CallCount == 1);
        rig.Finish(run);

        d.KeyframesReady.Should().BeTrue();
        rig.Engine.ReceivedItems.Should().HaveCount(3);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A5_APressWithNoPendingScopeRow_RunsAtOnce_AndNeverWaits()
    {
        using var rig = new Rig();
        rig.AddReady(PathA, intro: 13);
        rig.AddReady(PathB, intro: 13);
        var noCut = rig.AddScanning(PathC); // still scanning, but with no cut: outside Run's scope

        var states = new List<BulkBatchState>();
        rig.Vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(BulkCutViewModel.BatchState))
            {
                states.Add(rig.Vm.BatchState);
            }
        };

        var run = rig.Press();
        rig.Finish(run);

        states.Should().NotContain(BulkBatchState.WaitingForScans, "nothing in the scope was pending");
        states.Should().ContainInOrder(BulkBatchState.Preparing, BulkBatchState.Running, BulkBatchState.Completed);
        rig.Engine.CallCount.Should().Be(1);
        rig.Engine.ReceivedItems.Should().HaveCount(2).And.NotContain(i => ReferenceEquals(i.Tag, noCut));

        rig.Probe.ReleaseScan(PathC);
        rig.DrainUntil(() => noCut.KeyframesReady);
    }

    // ---- A7: the time left counts from the batch start ----------------------------------------------

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A7_TheBatchSeedsTheTimeLeft_WithItsKeptDurations_AndTheWaitIsNotCounted()
    {
        var (rig, _, _) = ReadyAndScanning();
        using (rig)
        {
            var vm = rig.Vm;
            var now = TimeSpan.Zero;
            vm.Operation.ClockForTest = () => now;

            TimeSpan elapsedAtStart = TimeSpan.MaxValue;
            string? statusAtStart = null;
            BulkBatchState stateAtStart = BulkBatchState.Idle;
            var kept = TimeSpan.Zero;
            rig.Engine.ProgressScript = new[] { new BulkTrimProgress(0, 2, "a.mp4", 1e-9, 0d, BulkTrimPhase.Item) };
            rig.Engine.BeforeReturn = () =>
            {
                elapsedAtStart = vm.Operation.EstimateElapsed;
                statusAtStart = vm.Operation.StatusText;
                stateAtStart = vm.BatchState;
                kept = rig.Engine.ReceivedItems!.Aggregate(
                    TimeSpan.Zero, (sum, item) => sum + ((BulkItemViewModel)item.Tag!).KeptDuration!.Value);
                now = S(62);
            };
            rig.Engine.RunGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var run = rig.Press();
            now = S(60);
            vm.Operation.EstimateElapsed.Should().Be(S(60), "precondition: the run has waited a minute");

            rig.Probe.ReleaseScan(PathB);
            rig.DrainUntil(() => vm.Operation.EtaText?.StartsWith("~", StringComparison.Ordinal) == true);

            elapsedAtStart.Should().Be(TimeSpan.Zero, "the estimate's clock restarted when the batch started");
            statusAtStart.Should().Be("Trimming…");
            stateAtStart.Should().Be(BulkBatchState.Running);
            kept.Should().Be(S(96), "precondition: two rows of 60 s, each cut at its 12 s keyframe");
            vm.Operation.EtaText.Should().Be(
                EtaEstimator.FormatEta(kept - S(2)),
                "the too-small fraction falls back on the seeded kept duration, 2 s after the batch started — the minute "
                + "of waiting is not in it");

            rig.Engine.RunGate.TrySetResult();
            rig.Finish(run);
            vm.BatchState.Should().Be(BulkBatchState.Completed);
        }
    }

    // ---- A8: the Exact IDR answer is part of settled ------------------------------------------------

    /// <summary>An Exact rig with one H.264 row (2 s grid) whose head's IDR question is held open by the probe's gate.</summary>
    private static (Rig Rig, TaskCompletionSource Answer) ExactRig()
    {
        var rig = new Rig(idr: true);
        rig.Vm.ExactCut = true;
        return (rig, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A8_ARunWaitsForAnExactRowsIdrAnswer_ThenCutsOnIt()
    {
        var (rig, answer) = ExactRig();
        using (rig)
        {
            rig.Idr!.Answers[S(4)] = false;
            rig.Idr.Gate = answer;
            var row = rig.AddReady(PathA, intro: 3.4, step: 2);
            rig.Idr.Asked.Should().Contain(S(4), "precondition: the question about the keyframe the head ends on is out");
            row.IsVerdictPending.Should().BeTrue("its keyframes are in, but its IDR answer is not");

            string? reasonAtRun = null;
            var inBatch = false;
            rig.Engine.BeforeReturn = () =>
            {
                reasonAtRun = row.KeyframeKindReason;
                inBatch = rig.Engine.ReceivedItems!.Any(i => ReferenceEquals(i.Tag, row));
            };

            var run = rig.Press();
            rig.Vm.Operation.StatusText.Should().Be("Waiting for scans… (1 left)");
            rig.Engine.CallCount.Should().Be(0);

            answer.TrySetResult();
            rig.DrainUntil(() => rig.Engine.CallCount == 1);
            rig.Finish(run);

            reasonAtRun.Should().Be(SmartCutEngine.NotAnIdrKeyframeReason, "the batch started after the answer was in");
            inBatch.Should().BeTrue("its snapped cut at 4 s is valid");
        }
    }

    /// <summary>
    /// The mutation target. A row reads settled for an instant between its keyframes landing (raised first) and its Exact
    /// head's question being asked; a wait that completed on the keyframes' raise alone would start the batch there.
    /// </summary>
    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A8b_TheInstantBetweenTheScanAndTheQuestion_DoesNotStartTheBatch()
    {
        var (rig, answer) = ExactRig();
        using (rig)
        {
            rig.Idr!.Answers[S(4)] = false;
            rig.Idr.Gate = answer;
            var row = rig.AddScanningWithCut(PathA, intro: 3.4, step: 2);

            var run = rig.Press();
            var wakes = rig.Vm.RunWaitWakes;
            rig.Probe.ReleaseScan(PathA);
            rig.DrainUntil(() => rig.Idr.Asked.Contains(S(4)) && row.KeyframesReady);
            rig.DrainPastWake(wakes);

            rig.Engine.CallCount.Should().Be(0, "the wake re-checked and saw the question in flight");
            rig.Vm.BatchState.Should().Be(BulkBatchState.WaitingForScans);
            run.IsCompleted.Should().BeFalse();
            rig.Vm.Operation.StatusText.Should().Be("Waiting for scans… (1 left)");

            answer.TrySetResult();
            rig.Finish(run);
            rig.Engine.CallCount.Should().Be(1);
        }
    }

    /// <summary>
    /// The common case: the answer is "an IDR", which changes no visible property of the row (its reason stays null), so only
    /// the row's net-change raise of <see cref="BulkItemViewModel.IsVerdictPending"/> can wake the run. Without it the drain
    /// hits its deadline.
    /// </summary>
    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A8d_AnIdrAnswerOfTrue_WakesTheWaitByItself()
    {
        var (rig, answer) = ExactRig();
        using (rig)
        {
            rig.Idr!.Gate = answer;
            var row = rig.AddReady(PathA, intro: 3.4, step: 2);
            row.IsVerdictPending.Should().BeTrue("precondition: the answer is out");

            string? reasonAtRun = "unset";
            var exactAtRun = false;
            BulkTrimItem? handed = null;
            rig.Engine.BeforeReturn = () =>
            {
                reasonAtRun = row.KeyframeKindReason;
                exactAtRun = row.ExactCutApplies;
                handed = rig.ItemOf(row);
            };

            var run = rig.Press();
            answer.TrySetResult();
            rig.DrainUntil(() => rig.Engine.CallCount == 1);
            rig.Finish(run);

            reasonAtRun.Should().BeNull("the keyframe is an IDR, so Exact cuts the row");
            exactAtRun.Should().BeTrue();
            handed!.IntroEnd.Should().Be(S(3.4), "cut where it was set");
        }
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A8c_AnAnswerThatMakesTheRowANoOp_LeavesItOut_AndTheLineSaysSo()
    {
        var (rig, answer) = ExactRig();
        using (rig)
        {
            var ready = rig.AddReady(PathA, intro: 13);           // answered at once (an IDR), before the gate is set
            ready.IsVerdictPending.Should().BeFalse("precondition: the ready row has settled");
            rig.Idr!.Answers[S(2)] = false;
            rig.Idr.Gate = answer;
            var row = rig.AddReady(PathB, intro: 0.9, step: 2);  // its head would end on the 2 s keyframe
            row.IsVerdictPending.Should().BeTrue("precondition: the answer is out");

            var run = rig.Press();
            answer.TrySetResult();
            rig.Finish(run);

            rig.Engine.ReceivedItems.Should().ContainSingle().Which.Tag.Should().BeSameAs(ready);
            row.IsNoOpTrim.Should().BeTrue("not an IDR: 0.9 s snaps to the 0 s keyframe, which cuts nothing");
            rig.Vm.Operation.ResultSummary.Should().Be("Trimmed 1 · 1 not cut — its row says why");
        }
    }

    // ---- A9–A10: rows left out, or nothing to cut ----------------------------------------------------

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A9_AScopeRowItsScanShowsCannotBeCut_IsLeftOut_WithItsReasonAndTick()
    {
        using var rig = new Rig();
        rig.AddReady(PathA, intro: 13);
        var tooClose = rig.AddScanningWithCut(PathB, intro: 50, outro: 51, step: 2);

        var run = rig.Press();
        rig.Probe.ReleaseScan(PathB);
        rig.Finish(run);

        rig.Engine.ReceivedItems.Should().NotContain(i => ReferenceEquals(i.Tag, tooClose));
        tooClose.RowState.Should().Be(RowState.Invalid);
        tooClose.ExclusionReason.Should().Be("intro and outro are too close — keep at least 2.0s");
        tooClose.IsCheckedByUser.Should().BeTrue("the row keeps its tick");
        rig.Vm.Operation.ResultSummary.Should().Be("Trimmed 1 · 1 not cut — its row says why");
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A10_NothingToCut_IsSaid_NotDone()
    {
        using var rig = new Rig();
        rig.AddScanningWithCut(PathB, intro: 50, outro: 51, step: 2);
        rig.AddScanningWithCut(PathC, intro: 50, outro: 51, step: 2);

        var run = rig.Press();
        rig.Probe.ReleaseScan(PathB);
        rig.Probe.ReleaseScan(PathC);
        rig.Finish(run);

        rig.Engine.CallCount.Should().Be(0, "nothing in the scope can be cut");
        rig.Vm.Operation.State.Should().Be(OperationState.Failed, "the owner asked for a batch and got none: said in red");
        rig.Vm.Operation.Error!.Message.Should().Be(
            "Nothing was cut — none of the videos Run was waiting for can be cut as set.");
        rig.Vm.Operation.Error.Hint.Should().Be("Each row says why. Fix the cut and press Run again.");
        rig.Vm.BatchState.Should().Be(BulkBatchState.Idle);
    }

    // ---- A11–A14: what can happen while the run waits -------------------------------------------------

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A11_CancelWhileWaiting_TouchesNothing_AndTheScanGoesOn()
    {
        var (rig, _, scanning) = ReadyAndScanning();
        using (rig)
        {
            var scans = rig.Probe.GetKeyframesCallCount;
            var run = rig.Press();
            rig.Vm.Operation.CancelCommand.Execute(null);
            rig.Finish(run);

            rig.Vm.Operation.State.Should().Be(OperationState.Cancelled);
            rig.Vm.BatchState.Should().Be(BulkBatchState.Cancelled);
            rig.Engine.CallCount.Should().Be(0);
            rig.Vm.Items.Should().NotContain(i => i.RowState == RowState.Queued);

            rig.Probe.ReleaseScan(PathB);
            rig.DrainUntil(() => scanning.KeyframesReady);

            scanning.RowState.Should().Be(RowState.Ready, "its scan kept running and landed");
            rig.Probe.GetKeyframesCallCount.Should().Be(scans, "the cancel started no second scan");
        }
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A12_RemovingThePendingScopeRow_StartsTheBatchWithTheRest()
    {
        var (rig, ready, scanning) = ReadyAndScanning();
        using (rig)
        {
            var run = rig.Press();
            rig.Vm.RemoveCommand.Execute(scanning);
            rig.Finish(run);

            rig.Engine.CallCount.Should().Be(1);
            rig.Engine.ReceivedItems.Should().ContainSingle().Which.Tag.Should().BeSameAs(ready);
            rig.Vm.BatchState.Should().Be(BulkBatchState.Completed);
        }
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A12_RemovingEveryScopeRow_CancelsTheRun()
    {
        using var rig = new Rig();
        var b = rig.AddScanningWithCut(PathB, intro: 13);
        var c = rig.AddScanningWithCut(PathC, intro: 13);

        var run = rig.Press();
        var wakes = rig.Vm.RunWaitWakes;
        rig.Vm.RemoveCommand.Execute(b);
        rig.DrainPastWake(wakes);
        run.IsCompleted.Should().BeFalse("the wake re-checked: one scope row is still waited for");
        rig.Vm.RemoveCommand.Execute(c);
        rig.Finish(run);

        rig.Vm.Operation.State.Should().Be(OperationState.Cancelled);
        rig.Vm.BatchState.Should().Be(BulkBatchState.Cancelled);
        rig.Engine.CallCount.Should().Be(0);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A13_FilesAddedWhileTheRunWaits_AreNotInIt_AndDoNotHoldIt()
    {
        var (rig, _, _) = ReadyAndScanning();
        using (rig)
        {
            var run = rig.Press();
            var added = rig.AddReady(PathC, intro: 13);
            var addedScanning = rig.AddScanningWithCut(PathD, intro: 10);

            rig.Probe.ReleaseScan(PathB);
            rig.DrainUntil(() => rig.Engine.CallCount == 1);
            rig.Finish(run);

            addedScanning.KeyframesReady.Should().BeFalse("the run did not wait for a row added after the click");
            rig.Engine.ReceivedItems.Should().HaveCount(2)
                .And.NotContain(i => ReferenceEquals(i.Tag, added) || ReferenceEquals(i.Tag, addedScanning));

            rig.Probe.ReleaseScan(PathD);
            rig.DrainUntil(() => addedScanning.KeyframesReady);
        }
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A14_AnEditToAScopeRowDuringTheWait_IsCut()
    {
        var (rig, _, scanning) = ReadyAndScanning();
        using (rig)
        {
            var run = rig.Press();
            scanning.IntroEnd.Requested = S(19);
            rig.Probe.ReleaseScan(PathB);
            rig.Finish(run);

            rig.ItemOf(scanning).IntroEnd.Should().Be(S(19), "the batch reads the scope's rows when it starts");
        }
    }

    // ---- A15: the options are locked -----------------------------------------------------------------

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A15_TheRunOptions_AreRefusedWhileTheRunWaits_AndTheRunUsesThoseOfTheClick()
    {
        var (rig, _, _) = ReadyAndScanning();
        using (rig)
        {
            var vm = rig.Vm;
            var run = rig.Press();

            var raised = new List<string>();
            vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? string.Empty);
            var writes = rig.Settings.FooterOptionWrites;

            vm.ExactCut = true;
            vm.ReplaceOriginal = true;
            vm.Overwrite = true;
            vm.CollisionPolicy = CollisionPolicy.Skip;

            vm.ExactCut.Should().BeFalse();
            vm.ReplaceOriginal.Should().BeFalse("turned on while waiting it would skip its consent");
            vm.Overwrite.Should().BeFalse();
            vm.CollisionPolicy.Should().Be(CollisionPolicy.AutoSuffix);
            raised.Should().Contain(new[]
            {
                nameof(BulkCutViewModel.ExactCut), nameof(BulkCutViewModel.ReplaceOriginal),
                nameof(BulkCutViewModel.Overwrite), nameof(BulkCutViewModel.CollisionPolicy),
            }, "each refused write is raised so a bound control snaps back");
            rig.Settings.FooterOptionWrites.Should().Be(writes, "a refused write is not remembered");
            vm.CanChangeRunOptions.Should().BeFalse();
            vm.CanChangeOverwrite.Should().BeFalse();

            rig.Probe.ReleaseScan(PathB);
            rig.Finish(run);

            (rig.Engine.ReceivedOptions! with { ListedNow = null }).Should().Be(
                new BulkTrimOptions(CollisionPolicy.AutoSuffix, OutputMode.NewFile, CutPrecision.Lossless),
                "the run used the options it was pressed with");

            vm.ExactCut = true;
            vm.ExactCut.Should().BeTrue("after the run a write is accepted");
            rig.Settings.FooterOptionWrites.Should().Be(writes + 1);
        }
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A24_CanChangeOverwrite_IsCanChangeRunOptions_AndNotInert()
    {
        var (rig, _, _) = ReadyAndScanning();
        using (rig)
        {
            var vm = rig.Vm;
            void Agrees() => vm.CanChangeOverwrite.Should().Be(vm.CanChangeRunOptions && !vm.CollisionIsInert);

            vm.CanChangeRunOptions.Should().BeTrue();
            vm.CanChangeOverwrite.Should().BeTrue();
            Agrees();

            vm.ReplaceOriginal = true;
            vm.CanChangeOverwrite.Should().BeFalse("Replace originals makes Overwrite inert");
            Agrees();
            vm.ReplaceOriginal = false;

            var run = rig.Press();
            vm.CanChangeRunOptions.Should().BeFalse();
            Agrees();

            rig.Probe.ReleaseScan(PathB);
            rig.Finish(run);
            vm.CanChangeRunOptions.Should().BeTrue();
            Agrees();
        }
    }

    // ---- A17–A20: the edges ----------------------------------------------------------------------------

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A17_ALoadFailedRow_IsNeverWaitedFor_NorCalledStillScanning()
    {
        using (var rig = new Rig())
        {
            rig.AddReady(PathA, intro: 13);
            rig.Probe.FailProbePaths.Add(PathB);
            var add = rig.Vm.AddFilesAsync(new[] { PathB });
            rig.DrainUntil(() => add.IsCompleted);
            var failed = rig.Vm.Items.Single(i => i.Path == PathB);
            failed.RowState.Should().Be(RowState.LoadFailed, "precondition");
            failed.IsCheckedByUser.Should().BeTrue("precondition: it is ticked");

            rig.Vm.RunScopeSummary.Should().NotContain("still scanning", "a load-failed row has no scan to wait for")
                .And.Contain("can't read this file");

            var states = new List<BulkBatchState>();
            rig.Vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(BulkCutViewModel.BatchState))
                {
                    states.Add(rig.Vm.BatchState);
                }
            };

            var run = rig.Press();
            rig.Finish(run);
            states.Should().NotContain(BulkBatchState.WaitingForScans, "a press runs at once");
            rig.Engine.CallCount.Should().Be(1);
        }

        using (var alone = new Rig())
        {
            alone.Probe.FailProbePaths.Add(PathB);
            var add = alone.Vm.AddFilesAsync(new[] { PathB });
            alone.DrainUntil(() => add.IsCompleted);
            alone.Vm.CanRunBatch.Should().BeFalse("alone, a load-failed row gives Run nothing to wait for or cut");
        }
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A18_TheScopesEdges_HopelessAndNoCut_BothSides()
    {
        using (var rig = new Rig())
        {
            rig.AddReady(PathA, intro: 0);                       // ready, no cut: never in the scope
            var pending = rig.AddScanningWithCut(PathB, intro: 10, outro: 10);

            rig.Vm.CanRunBatch.Should().BeFalse("outro == intro is hopeless before any snap: out");
            pending.OutroStart!.Requested = S(10.001);
            rig.Vm.CanRunBatch.Should().BeTrue("outro = intro + 1 ms: in");
        }

        using (var rig = new Rig())
        {
            rig.AddReady(PathA, intro: 0);
            var pending = rig.AddScanning(PathB);                // intro 0, no outro: no cut set

            rig.Vm.CanRunBatch.Should().BeFalse("a pending row with no cut set is outside the scope");
            rig.Vm.RunScopeSummary.Should().Contain("1 still scanning — not in this run");
            pending.IntroEnd.Requested = S(0.001);
            rig.Vm.CanRunBatch.Should().BeTrue("intro 1 ms: in");
            rig.Vm.RunScopeSummary.Should().Contain("1 still scanning — Run waits for them");
        }

        using (var rig = new Rig())
        {
            rig.AddScanningWithCut(PathB, intro: 13);
            rig.Vm.RunLabel.Should().Be("Run bulk cut (0 + 1 scanning)");
            rig.Vm.CanRunBatch.Should().BeTrue();
        }
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A19_ASecondPressWhileWaiting_IsRefused_Quietly()
    {
        var (rig, _, _) = ReadyAndScanning();
        using (rig)
        {
            var run = rig.Press();

            rig.Vm.RunBatchCommand.CanExecute(null).Should().BeFalse();
            var second = rig.Vm.RunBatchAsync();
            second.IsCompletedSuccessfully.Should().BeTrue(
                "the second press returns at once, with no InvalidOperationException (SPEC-008 I45)");
            rig.Engine.CallCount.Should().Be(0);

            rig.Probe.ReleaseScan(PathB);
            rig.Finish(run);
            rig.Engine.CallCount.Should().Be(1, "one batch, for the one run");
        }
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A20_AFailedScan_Settles_AndIsCutAsAPressAfterTheFailureWouldCutIt()
    {
        BulkTrimItem waited;
        using (var rig = new Rig())
        {
            rig.AddReady(PathA, intro: 13);
            var row = rig.AddScanningWithCut(PathB, intro: 13, outro: 48);
            TimeSpan? snapped = null;
            rig.Engine.BeforeReturn = () => snapped = row.IntroEnd.Snapped;

            var run = rig.Press();
            rig.Probe.FailScan(PathB, new InvalidOperationException("scripted scan failure"));
            rig.Finish(run);

            snapped.Should().Be(S(13), "a failed scan settles with identity snaps");
            waited = rig.ItemOf(row);
        }

        BulkTrimItem control;
        using (var rig = new Rig())
        {
            rig.AddReady(PathA, intro: 13);
            var row = rig.AddScanningWithCut(PathB, intro: 13, outro: 48);
            rig.Probe.FailScan(PathB, new InvalidOperationException("scripted scan failure"));
            rig.DrainUntil(() => row.KeyframesReady);

            var run = rig.Press();
            rig.Finish(run);
            control = rig.ItemOf(row);
        }

        waited.Should().BeEquivalentTo(control, o => o.Excluding(i => i.Tag), "the same item a press after the failure hands over");
        waited.IntroEnd.Should().Be(S(13));
        waited.OutroStart.Should().Be(S(48));
    }

    // ---- A25: the dialog sentence ------------------------------------------------------------------------

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A25_TheReplaceQuestion_SaysUpToN_OnlyWhenTheRunWillWait()
    {
        BulkCutView.ReplaceConfirmationText(3, upTo: true).Should().Contain("REPLACE up to 3 original files");
        BulkCutView.ReplaceConfirmationText(1, upTo: false).Should().Contain("REPLACE 1 original file")
            .And.NotContain("up to");
    }

    // ---- A29: a cut given outside the scope while the run waits --------------------------------------------

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A29_ACutGivenOutsideTheScopeDuringTheWait_IsNotCut_AndIsNamed()
    {
        using var rig = new Rig();
        var a = rig.AddReady(PathA, intro: 13);
        var b = rig.AddScanningWithCut(PathB, intro: 13);
        var c = rig.AddReady(PathC, intro: 0);                  // ticked, no cut when Run is pressed

        var run = rig.Press();
        rig.Vm.RunScopeSummary.Should().Be("Will cut up to 2 of 3 — 1 still scanning, Run waits for them · 1 not in this run");

        a.IntroEnd.Requested = S(19);
        rig.Vm.ApplyToAll(a);
        rig.Pump.DrainToEmpty();
        c.IntroEnd.Requested.Should().Be(S(19), "precondition: ⧉ gave the outside row a cut");

        rig.Probe.ReleaseScan(PathB);
        rig.Finish(run);

        rig.Engine.ReceivedItems.Should().NotContain(i => ReferenceEquals(i.Tag, c), "the consent counted the scope, not it");
        rig.ItemOf(a).IntroEnd.Should().Be(S(19), "the new cut, not 13 s");
        rig.ItemOf(b).IntroEnd.Should().Be(S(19));
        rig.Vm.Operation.ResultSummary.Should().Contain("1 not in this run — no cut when Run was pressed");
    }

    // ---- A30: a scan landing and Cancel, in both orders -------------------------------------------------

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A30a_CancelFirst_ThenTheScanLands_Cancelled()
    {
        using var rig = new Rig(thumbnailDelay: Parked, openDelay: Parked);
        rig.AddScanningWithCut(PathB, intro: 13);

        var run = rig.Press();
        rig.Vm.Operation.CancelCommand.Execute(null);
        rig.Probe.ReleaseScan(PathB);
        rig.Finish(run);

        rig.Vm.Operation.State.Should().Be(OperationState.Cancelled);
        rig.Engine.CallCount.Should().Be(0);
    }

    /// <summary>
    /// The wake is queued as settled — its wait has completed normally — and Cancel comes before it runs: the token check
    /// after the wait stops the batch before it is built.
    /// </summary>
    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void A30b_TheWakeIsQueued_ThenCancel_Cancelled_BeforeTheBatchIsBuilt()
    {
        using var rig = new Rig(thumbnailDelay: Parked, openDelay: Parked);
        var row = rig.AddScanningWithCut(PathB, intro: 13);

        var run = rig.Press();
        var wakes = rig.Vm.RunWaitWakes;
        rig.Probe.ReleaseScan(PathB);
        while (!row.KeyframesReady)
        {
            rig.Pump.RunOne(Deadline);
        }

        rig.Pump.WaitUntilQueued(1, Deadline);   // the wait's continuation is queued; its WaitAsync completed normally
        rig.Vm.Operation.CancelCommand.Execute(null);
        rig.Finish(run);

        rig.Vm.Operation.State.Should().Be(OperationState.Cancelled);
        rig.Vm.BatchState.Should().Be(BulkBatchState.Cancelled);
        rig.Engine.CallCount.Should().Be(0);
        rig.Vm.RunWaitWakes.Should().Be(wakes + 1, "the loop woke as settled, and the token check after it stopped the batch");
    }
}
