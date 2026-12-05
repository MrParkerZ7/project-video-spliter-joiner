using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-277 (SPEC-011 I45/I47, the owner's answer to T-268's fork 3): <b>a Bulk Cut run whose engine throws puts its rows
/// back and says the run failed.</b> Before it, the rows kept the <see cref="RowState.Queued"/> overlay set before the
/// engine call (no ledger ever reached them) and <see cref="BulkCutViewModel.BatchState"/> read <see cref="BulkBatchState.Idle"/>.
/// <para>Every case runs under <see cref="BulkPumpContext"/> as <c>RunWhileScanningTests</c> does, so the direct run and the
/// run that waits for scans are driven the same way. Every deadline is a deadlock guard, never a timing assertion (T-137).</para>
/// </summary>
public sealed class BulkRunWithoutLedgerTests
{
    private const string PathA = @"C:\v\a.mp4";
    private const string PathB = @"C:\v\b.mp4";

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static Task Immediate(TimeSpan _, CancellationToken ct) =>
        ct.IsCancellationRequested ? Task.FromCanceled(ct) : Task.CompletedTask;

    private static BatchResult Throws(Exception ex) => throw ex;

    /// <summary>One Bulk Cut view-model under its own pump, with the fakes a run needs.</summary>
    private sealed class Rig : IDisposable
    {
        public Rig()
        {
            Pump = BulkPumpContext.Install();
            Vm = new BulkCutViewModel(
                Probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), Settings, Engine,
                thumbnailDebounce: TimeSpan.FromMilliseconds(1), thumbnailDelay: Immediate, selectionOpenDelay: Immediate);
        }

        public BulkPumpContext Pump { get; }

        public BulkFakeProbe Probe { get; } = new();

        public FakeBulkTrimEngine Engine { get; } = new();

        public FakeSettings Settings { get; } = new();

        public BulkCutViewModel Vm { get; }

        public void Dispose() => Pump.Dispose();

        /// <summary>A valid row: 60 s on a 2 s grid, its keyframes in, intro 10 s.</summary>
        public BulkItemViewModel AddReady(string path)
        {
            Probe.SetUniform(path, S(60), 2);
            var add = Vm.AddFilesAsync(new[] { path });
            DrainUntil(() => add.IsCompleted);
            add.GetAwaiter().GetResult();
            var row = Vm.Items.Single(i => i.Path == path);
            DrainUntil(() => row.KeyframesReady);
            row.IntroEnd.Requested = S(10);
            Pump.DrainToEmpty();
            row.RowState.Should().Be(RowState.Ready, "precondition: the row is a valid, ready row");
            return row;
        }

        /// <summary>A row given intro 10 s whose keyframe scan is held open until <see cref="BulkFakeProbe.ReleaseScan"/>.</summary>
        public BulkItemViewModel AddScanningWithCut(string path)
        {
            Probe.SetUniform(path, S(60), 2);
            Probe.GateOnly(path);
            var add = Vm.AddFilesAsync(new[] { path });
            DrainUntil(() => add.IsCompleted);
            add.GetAwaiter().GetResult();
            var row = Vm.Items.Single(i => i.Path == path);
            row.IntroEnd.Requested = S(10);
            Pump.DrainToEmpty();
            row.IsVerdictPending.Should().BeTrue("precondition: the row is still scanning, so Run waits for it");
            return row;
        }

        /// <summary>Press Run, run what it posted, and drain until the run has ended; surfaces what it ended with.</summary>
        public void Run()
        {
            var run = Vm.RunBatchAsync();
            Finish(run);
        }

        public void Finish(Task run)
        {
            DrainUntil(() => run.IsCompleted);
            run.GetAwaiter().GetResult();
        }

        public void DrainUntil(Func<bool> done)
        {
            Pump.RunUntil(done, BulkPumpContext.Deadline);
            Pump.DrainToEmpty();
        }
    }

    // ---- T-277: the engine throws instead of returning a ledger ----------------------------------------------

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void AThrownRun_PutsItsRowsBack_AndBatchStateNamesTheFailure()
    {
        using var rig = new Rig();
        var a = rig.AddReady(PathA);
        var b = rig.AddReady(PathB);
        rig.Engine.ResultFactory = (_, _) => Throws(new IOException("the engine fell over"));

        rig.Run();

        rig.Engine.CallCount.Should().Be(1, "the engine was called and threw");
        a.RowState.Should().Be(RowState.Ready, "a run that returned no ledger started nothing the user can see (I46)");
        b.RowState.Should().Be(RowState.Ready);
        rig.Vm.BatchState.Should().Be(BulkBatchState.Failed, "a thrown run names a failure, never Idle");
        rig.Vm.Operation.State.Should().Be(OperationState.Failed);
        rig.Vm.Operation.Error.Should().NotBeNull("the operation carries the mapped error (SPEC-016)");
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void AThrownRun_PutsBackARowThatHadStartedRunning()
    {
        using var rig = new Rig();
        var a = rig.AddReady(PathA);
        var b = rig.AddReady(PathB);
        rig.Engine.ProgressScript = new[] { new BulkTrimProgress(0, 2, "a.mp4", 0.5, 0.25, BulkTrimPhase.Item) };
        RowState? aWhileRunning = null;
        rig.Engine.BeforeReturn = () =>
        {
            rig.Pump.DrainToEmpty();
            aWhileRunning = a.RowState;
        };
        rig.Engine.ResultFactory = (_, _) => Throws(new IOException("the engine fell over"));

        rig.Run();

        aWhileRunning.Should().Be(RowState.Running, "precondition: the progress sample reached the row before the throw");
        a.RowState.Should().Be(RowState.Ready, "a Running overlay with no ledger entry is put back too");
        a.Progress.Should().Be(0d, "no part of the row's fill is left from a run that produced nothing");
        b.RowState.Should().Be(RowState.Ready);
        rig.Vm.BatchState.Should().Be(BulkBatchState.Failed);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void AThrownRun_ThatWaitedForScans_PutsItsRowsBack_AndNamesTheFailure()
    {
        using var rig = new Rig();
        var a = rig.AddReady(PathA);
        var b = rig.AddScanningWithCut(PathB);
        rig.Engine.ResultFactory = (_, _) => Throws(new IOException("the engine fell over"));

        var run = rig.Vm.RunBatchAsync();
        rig.Pump.DrainToEmpty();
        rig.Vm.BatchState.Should().Be(BulkBatchState.WaitingForScans, "precondition: the run waits for b's scan");
        rig.Probe.ReleaseScan(PathB);
        rig.Finish(run);

        rig.Engine.CallCount.Should().Be(1, "the batch started once b had settled, and the engine threw");
        a.RowState.Should().Be(RowState.Ready);
        b.RowState.Should().Be(RowState.Ready);
        rig.Vm.BatchState.Should().Be(BulkBatchState.Failed);
        rig.Vm.Operation.State.Should().Be(OperationState.Failed);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void AfterAThrownRun_RunIsAvailable_AndTheNextRunCompletes()
    {
        using var rig = new Rig();
        var a = rig.AddReady(PathA);
        var b = rig.AddReady(PathB);
        rig.Engine.ResultFactory = (_, _) => Throws(new IOException("the engine fell over"));
        rig.Run();

        rig.Vm.CanRunBatch.Should().BeTrue("the rows are re-runnable and nothing is running");
        rig.Engine.ResultFactory = null; // one Done per item
        rig.Run();

        rig.Engine.CallCount.Should().Be(2);
        a.RowState.Should().Be(RowState.Done);
        b.RowState.Should().Be(RowState.Done);
        rig.Vm.BatchState.Should().Be(BulkBatchState.Completed);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void ARunTheEngineCancelsByThrowing_PutsItsRowsBack_AndReadsCancelled_NotFailed()
    {
        using var rig = new Rig();
        var a = rig.AddReady(PathA);
        var b = rig.AddReady(PathB);
        rig.Engine.ResultFactory = (_, _) => Throws(new OperationCanceledException("cancelled inside the engine"));

        rig.Run();

        a.RowState.Should().Be(RowState.Ready);
        b.RowState.Should().Be(RowState.Ready);
        rig.Vm.BatchState.Should().Be(BulkBatchState.Cancelled, "a cancel is not a failure");
        rig.Vm.Operation.State.Should().Be(OperationState.Cancelled);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void AThrownRun_NeverClearsTheList_EvenWhenAutoClearIsArmed()
    {
        using var rig = new Rig();
        rig.AddReady(PathA);
        rig.AddReady(PathB);
        rig.Vm.AutoClearAfterRun = true;
        rig.Engine.ResultFactory = (_, _) => Throws(new IOException("the engine fell over"));

        rig.Run();

        rig.Vm.Items.Should().HaveCount(2, "auto-clear runs only after a clean (Completed) batch");
        rig.Vm.BatchState.Should().Be(BulkBatchState.Failed);
    }

    // ---- T-278: the ledger comes back but leaves a row out ----------------------------------------------------

    /// <summary>A result that lists only the first <paramref name="kept"/> items, each Done: the rest have no entry.</summary>
    private static BatchResult DoneForFirst(System.Collections.Generic.IReadOnlyList<BulkTrimItem> items, int kept, BatchOutcome outcome = BatchOutcome.Completed) =>
        new(outcome, items.Take(kept)
            .Select(i => new BulkTrimItemResult(i, ItemOutcome.Done, i.DesiredOutputPath, null, Array.Empty<string>()))
            .ToList());

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void ARowTheResultLeavesOut_GoesBackToItsComputedState_NotQueued()
    {
        using var rig = new Rig();
        var a = rig.AddReady(PathA);
        var b = rig.AddReady(PathB);
        rig.Engine.ResultFactory = (items, _) => DoneForFirst(items, 1);

        rig.Run();

        a.RowState.Should().Be(RowState.Done, "a row with an entry takes its outcome (I45)");
        b.RowState.Should().Be(RowState.Ready, "a row the result leaves out reverts to its computed state, never left Queued");
        b.Progress.Should().Be(0d);
        rig.Vm.BatchState.Should().Be(BulkBatchState.Completed, "the batch outcome still comes from the engine's result (I47)");
        rig.Vm.Operation.ResultSummary.Should().Be("Trimmed 1");
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void ARowTheResultLeavesOut_OnARunThatWaitedForScans_GoesBackToItsComputedState()
    {
        using var rig = new Rig();
        var a = rig.AddReady(PathA);
        var b = rig.AddScanningWithCut(PathB);
        rig.Engine.ResultFactory = (items, _) => DoneForFirst(items, 1);

        var run = rig.Vm.RunBatchAsync();
        rig.Pump.DrainToEmpty();
        rig.Vm.BatchState.Should().Be(BulkBatchState.WaitingForScans, "precondition: the run waits for b's scan");
        rig.Probe.ReleaseScan(PathB);
        rig.Finish(run);

        rig.Engine.CallCount.Should().Be(1);
        a.RowState.Should().Be(RowState.Done);
        b.RowState.Should().Be(RowState.Ready, "the left-out row reverts on the waiting path too");
        rig.Vm.BatchState.Should().Be(BulkBatchState.Completed);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void AResultThatCoversEveryRow_IsUnchanged_EachRowTakesItsOwnOutcome()
    {
        using var rig = new Rig();
        var a = rig.AddReady(PathA);
        var b = rig.AddReady(PathB);
        rig.Engine.ResultFactory = (items, _) => new BatchResult(
            BatchOutcome.CompletedWithFailures,
            new[]
            {
                new BulkTrimItemResult(items[0], ItemOutcome.Done, items[0].DesiredOutputPath, null, Array.Empty<string>()),
                new BulkTrimItemResult(items[1], ItemOutcome.Failed, null, null, Array.Empty<string>()),
            });

        rig.Run();

        a.RowState.Should().Be(RowState.Done);
        b.RowState.Should().Be(RowState.Failed, "a settled row is never reverted");
        rig.Vm.BatchState.Should().Be(BulkBatchState.CompletedWithFailures);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void ACancelledRun_KeepsEachEntrysOutcome_AndRevertsARowTheResultLeavesOut()
    {
        using var rig = new Rig();
        var a = rig.AddReady(PathA);
        var b = rig.AddReady(PathB);
        var c = rig.AddReady(@"C:\v\c.mp4");
        var d = rig.AddReady(@"C:\v\d.mp4");
        rig.Engine.ResultFactory = (items, _) => new BatchResult(
            BatchOutcome.Cancelled,
            new[]
            {
                new BulkTrimItemResult(items[0], ItemOutcome.Done, items[0].DesiredOutputPath, null, Array.Empty<string>()),
                new BulkTrimItemResult(items[1], ItemOutcome.Cancelled, null, null, Array.Empty<string>()),
                new BulkTrimItemResult(items[2], ItemOutcome.NotStarted, null, null, Array.Empty<string>()),
            });

        rig.Run();

        a.RowState.Should().Be(RowState.Done);
        b.RowState.Should().Be(RowState.Cancelled, "a Cancelled entry stays (I17)");
        c.RowState.Should().Be(RowState.Ready, "a NotStarted entry reverts (I46)");
        d.RowState.Should().Be(RowState.Ready, "a row with no entry reverts too");
        rig.Vm.BatchState.Should().Be(BulkBatchState.Cancelled);
    }
}
