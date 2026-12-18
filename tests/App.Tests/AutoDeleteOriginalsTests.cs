using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Io;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-156 (SPEC-011) — auto-delete originals after a successful batch, and the optional empty-bin step.
///
/// <para>Requested because the disk fills mid-session: <i>"sometime space remaining too low and require
/// to be clear"</i>. Reclaiming space was two manual steps after every batch.</para>
///
/// <para><b>What is actually being tested here is the safety, not the feature.</b> Auto-delete plus
/// auto-empty is <b>permanent deletion with no undo</b>, and everything that makes deleting originals
/// safe to offer today rests on the file still being in the bin afterwards. The interesting cases are
/// therefore all the ones where it must NOT fire: a partly-failed batch, an unwired confirmation, the
/// bin box armed on its own, and the delete box being switched back off.</para>
/// </summary>
public sealed class AutoDeleteOriginalsTests
{
    private static (BulkCutViewModel Vm, FakeSettings Settings) Build()
    {
        var settings = new FakeSettings();
        var vm = new BulkCutViewModel(
            new BulkFakeProbe(), new ThrowingFakeSplitEngine(), new FakeThumbnailService(),
            settings, new FakeBulkTrimEngine());
        return (vm, settings);
    }

    /// <summary>
    /// Records what was handed to it and actually removes the file, mirroring the real disposer's
    /// best-effort contract. Local to this suite: the equivalent in DeleteOriginalsTests is private.
    /// </summary>
    private sealed class RecordingDisposer : IOriginalDisposer
    {
        public List<string> Disposed { get; } = new();

        public void DisposeOriginalBackup(string backupPath)
        {
            Disposed.Add(backupPath);
            try { File.Delete(backupPath); } catch { /* mirrors the real disposer */ }
        }

        public bool DisposeAndConfirmBinned(string path)
        {
            DisposeOriginalBackup(path);
            return !File.Exists(path);
        }
    }

    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "vsj-t156-" + Guid.NewGuid().ToString("N"));

    private string MakeVideo(string name)
    {
        Directory.CreateDirectory(_dir);
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, "original content");
        return p;
    }

    private async Task<BulkItemViewModel> AddRowAsync(BulkCutViewModel vm, BulkFakeProbe probe, string path)
    {
        probe.SetUniform(path, TimeSpan.FromSeconds(60), 2);
        await vm.AddFilesAsync(new[] { path });
        var row = vm.Items.Single(i => i.Path == path);
        row.IntroEnd.Requested = TimeSpan.FromSeconds(10);
        return row;
    }

    // ---- The gate that protects data: only a CLEAN batch ---------------------------------------------

    /// <summary>
    /// T-156 — a partly-failed batch must never auto-delete.
    ///
    /// <para>This is the whole safety of the feature. A run where some rows failed is precisely when the
    /// originals are still the only good copy, and the user is not present to notice — they armed this in
    /// advance. Deleting there would destroy the source of a trim that did not happen.</para>
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task APartlyFailedBatchNeverAutoDeletes()
    {
        var settings = new FakeSettings();
        var probe = new BulkFakeProbe();
        var engine = new FakeBulkTrimEngine();

        // A REAL disposer. Without one DeleteOriginals() returns immediately and this test passes no
        // matter what the guard does — which is exactly how it first slipped through: the mutation
        // "remove the clean-batch guard" survived, because the sweep was inert either way.
        var disposer = new RecordingDisposer();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), settings, engine,
            originalDisposer: disposer);

        var good = await AddRowAsync(vm, probe, MakeVideo("good.mp4"));
        var bad = await AddRowAsync(vm, probe, MakeVideo("bad.mp4"));

        var goodOut = MakeVideo("good_trimmed.mp4");
        engine.ResultFactory = (items, _) => new BatchResult(
            BatchOutcome.CompletedWithFailures,
            new List<BulkTrimItemResult>
            {
                new(items[0], ItemOutcome.Done, goodOut, null, Array.Empty<string>()),
                new(items[1], ItemOutcome.Failed, null,
                    new UserFacingError(ErrorCategory.Unknown, "boom", "tail"), Array.Empty<string>()),
            });

        vm.AutoDeleteOriginals = true;

        await vm.RunBatchAsync();

        disposer.Disposed.Should().BeEmpty(
            "one row failed — the whole batch is suspect, and the originals are the only good copy left");
        File.Exists(good.Path).Should().BeTrue("not even the row that succeeded");
        File.Exists(bad.Path).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task ACleanBatchAutoDeletes_WithoutAskingAgain()
    {
        var settings = new FakeSettings();
        var probe = new BulkFakeProbe();
        var engine = new FakeBulkTrimEngine();
        var disposer = new RecordingDisposer();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), settings, engine,
            originalDisposer: disposer);

        var row = await AddRowAsync(vm, probe, MakeVideo("clean.mp4"));
        var output = MakeVideo("clean_trimmed.mp4");

        engine.ResultFactory = (items, _) => new BatchResult(
            BatchOutcome.Completed,
            new List<BulkTrimItemResult>
            {
                new(items[0], ItemOutcome.Done, output, null, Array.Empty<string>()),
            });

        var asked = 0;
        vm.ConfirmDeleteOriginals = (_, _) => { asked++; return true; };
        vm.AutoDeleteOriginals = true;

        await vm.RunBatchAsync();

        disposer.Disposed.Should().Contain(row.Path, "the batch was clean and the user armed this");
        asked.Should().Be(0, "the checkbox IS the consent — asking again on every batch defeats the point");
        vm.Operation.ResultSummary.Should().Contain(
            "Recycle Bin", "it still reports what it did, exactly as the manual button does");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task NothingHappensWhenTheOptionIsOff()
    {
        var settings = new FakeSettings();
        var probe = new BulkFakeProbe();
        var engine = new FakeBulkTrimEngine();
        var disposer = new RecordingDisposer();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), settings, engine,
            originalDisposer: disposer);

        var row = await AddRowAsync(vm, probe, MakeVideo("kept.mp4"));
        var output = MakeVideo("kept_trimmed.mp4");
        engine.ResultFactory = (items, _) => new BatchResult(
            BatchOutcome.Completed,
            new List<BulkTrimItemResult>
            {
                new(items[0], ItemOutcome.Done, output, null, Array.Empty<string>()),
            });

        await vm.RunBatchAsync();

        disposer.Disposed.Should().BeEmpty("the default is off, and off must mean nothing happens");
        File.Exists(row.Path).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task TheBinIsOnlyEmptiedWhenBothAreArmed()
    {
        var settings = new FakeSettings();
        var probe = new BulkFakeProbe();
        var engine = new FakeBulkTrimEngine();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), settings, engine,
            originalDisposer: new RecordingDisposer());

        await AddRowAsync(vm, probe, MakeVideo("x.mp4"));
        var output = MakeVideo("x_trimmed.mp4");
        engine.ResultFactory = (items, _) => new BatchResult(
            BatchOutcome.Completed,
            new List<BulkTrimItemResult>
            {
                new(items[0], ItemOutcome.Done, output, null, Array.Empty<string>()),
            });

        var emptied = 0;
        vm.EmptyRecycleBinAction = () => emptied++;
        vm.AutoDeleteOriginals = true;   // bin box left OFF

        await vm.RunBatchAsync();

        emptied.Should().Be(0, "binning is recoverable; emptying is not, and it was never armed");
    }

    // ---- T-283: the bin is emptied only after an original actually went into it -----------------------

    /// <summary>Refuses every file the way a locked one is refused: best-effort, no throw, the file stays.</summary>
    private sealed class RefusingDisposer : IOriginalDisposer
    {
        public List<string> Asked { get; } = new();

        public void DisposeOriginalBackup(string backupPath) => Asked.Add(backupPath);
    }

    private sealed class ThrowingDisposer : IOriginalDisposer
    {
        public void DisposeOriginalBackup(string backupPath) => throw new IOException("in use");
    }

    /// <summary>T-292: leaves every file and says why, as the real one does on a network share.</summary>
    private sealed class NoBinDisposer : IOriginalDisposer
    {
        public const string Why = "no Recycle Bin there, as on a network share";

        public void DisposeOriginalBackup(string backupPath)
        {
        }

        public string? WhyItStays(string path) => Why;
    }

    /// <summary>Bins the named files and refuses every other one.</summary>
    private sealed class PartlyRefusingDisposer : IOriginalDisposer
    {
        private readonly string _refusedName;

        public PartlyRefusingDisposer(string refusedName) => _refusedName = refusedName;

        public void DisposeOriginalBackup(string backupPath)
        {
            if (Path.GetFileName(backupPath) != _refusedName)
            {
                File.Delete(backupPath);
            }
        }

        public bool DisposeAndConfirmBinned(string path)
        {
            DisposeOriginalBackup(path);
            return !File.Exists(path);
        }
    }

    /// <summary>
    /// A clean batch over <paramref name="names"/> with BOTH options armed, run to the end, counting how often the
    /// bin was emptied. <paramref name="outputFor"/> names each row's output; null means a real, non-empty
    /// <c>_trimmed</c> file beside it.
    /// </summary>
    private async Task<(BulkCutViewModel Vm, int Emptied)> RunArmedBatchAsync(
        IOriginalDisposer? disposer, string[] names, Func<string, string?>? outputFor = null, bool replace = false,
        bool autoClear = false, Func<string, bool>? binnedByRun = null)
    {
        var probe = new BulkFakeProbe();
        var engine = new FakeBulkTrimEngine();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), new FakeSettings(), engine,
            originalDisposer: disposer);
        vm.LookupFileHolders = _ => Array.Empty<string>();

        var outputs = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var row = await AddRowAsync(vm, probe, MakeVideo(name));
            outputs[row.Path] = outputFor is null
                ? MakeVideo(Path.GetFileNameWithoutExtension(name) + "_trimmed.mp4")
                : outputFor(row.Path);
        }

        engine.ResultFactory = (items, _) => new BatchResult(
            BatchOutcome.Completed,
            items.Select(i => new BulkTrimItemResult(i, ItemOutcome.Done, outputs[i.InputPath], null, Array.Empty<string>())
            {
                // Under Replace the run's own answer (T-306): a backup left beside the video was not binned.
                OriginalBinned = replace && (binnedByRun?.Invoke(i.InputPath)
                    ?? !File.Exists(i.InputPath + OriginalReplacer.BackupSuffix)),
            }).ToList());

        var emptied = 0;
        vm.EmptyRecycleBinAction = () => emptied++;
        vm.ConfirmPermanentDeletion = () => true;
        vm.AutoDeleteOriginals = true;
        vm.AutoEmptyRecycleBin = true;
        vm.AutoEmptyRecycleBin.Should().BeTrue("precondition: both are armed");
        vm.AutoClearAfterRun = autoClear;
        if (replace)
        {
            vm.ConfirmReplaceOriginals = _ => true;
            vm.ReplaceOriginal = true;
        }

        await vm.RunBatchAsync();

        vm.BatchState.Should().Be(BulkBatchState.Completed, "precondition: the batch was clean, so the sweep ran");
        return (vm, emptied);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AFileTheBinCannotTake_IsReportedWithTheReason_AndTheBinIsNotEmptied()
    {
        var (vm, emptied) = await RunArmedBatchAsync(new NoBinDisposer(), new[] { "a.mp4", "b.mp4" });

        emptied.Should().Be(0, "neither went into the bin, so emptying it would only destroy other files");
        vm.Operation.ResultSummary.Should().Contain(
            $"Sent 0 to the Recycle Bin. Not moved to the Recycle Bin, still on disk: a.mp4, b.mp4 ({NoBinDisposer.Why})");
        vm.Operation.ResultSummary.Should().NotContain("in use", "nothing is holding them");
        File.Exists(Path.Combine(_dir, "a.mp4")).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AFileTheBinCannotTake_StaysInTheList_AndAutoClearSaysWhy()
    {
        var (vm, _) = await RunArmedBatchAsync(new NoBinDisposer(), new[] { "a.mp4" }, autoClear: true);

        vm.Items.Should().ContainSingle("its original is still there to be dealt with");
        vm.Operation.ResultSummary.Should().Contain("Kept in the list: 1 original the Recycle Bin cannot take");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task UnderReplace_ABackupTheBinCannotTake_IsReported_AndTheBinIsNotEmptied()
    {
        var (vm, emptied) = await RunArmedBatchAsync(
            new NoBinDisposer(), new[] { "a.mp4" }, Replaced("a.mp4"), replace: true);

        emptied.Should().Be(0);
        vm.Operation.ResultSummary.Should().Contain(
            $"Not moved to the Recycle Bin, still beside the video: a.mp4.vsj-original ({NoBinDisposer.Why})");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task NoDeletableRow_TheBinIsNotEmptied()
    {
        // Every output is missing from disk, so no original is eligible: the sweep has nothing to bin.
        var (_, emptied) = await RunArmedBatchAsync(
            new RecordingDisposer(), new[] { "a.mp4" }, path => path + ".never-written.mp4");

        emptied.Should().Be(0, "nothing of ours went into the bin, so emptying it only destroys other files");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task EveryRowRefused_TheBinIsNotEmptied_AndTheSummaryStillNamesThem()
    {
        var disposer = new RefusingDisposer();

        var (vm, emptied) = await RunArmedBatchAsync(disposer, new[] { "a.mp4", "b.mp4" });

        disposer.Asked.Should().HaveCount(2, "precondition: both were eligible and both were tried");
        emptied.Should().Be(0);
        vm.Operation.ResultSummary.Should().Contain("Sent 0 to the Recycle Bin").And.Contain("a.mp4").And.Contain("b.mp4");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task EveryDisposeThrows_TheBinIsNotEmptied()
    {
        var (_, emptied) = await RunArmedBatchAsync(new ThrowingDisposer(), new[] { "a.mp4" });

        emptied.Should().Be(0);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task NoDisposer_TheBinIsNotEmptied()
    {
        var (_, emptied) = await RunArmedBatchAsync(disposer: null, new[] { "a.mp4" });

        emptied.Should().Be(0);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task OneOriginalBinned_TheBinIsEmptiedExactlyOnce()
    {
        var (vm, emptied) = await RunArmedBatchAsync(new RecordingDisposer(), new[] { "a.mp4" });

        emptied.Should().Be(1);
        vm.Operation.ResultSummary.Should().Contain("Sent 1 original(s) to the Recycle Bin");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task SeveralOriginalsBinned_TheBinIsStillEmptiedExactlyOnce()
    {
        var (_, emptied) = await RunArmedBatchAsync(new RecordingDisposer(), new[] { "a.mp4", "b.mp4", "c.mp4" });

        emptied.Should().Be(1, "once per sweep, not once per file");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData("a.mp4")]   // the refused row comes first
    [InlineData("b.mp4")]   // and last: the count must not be just the last row's answer
    public async Task SomeBinnedAndSomeRefused_TheBinIsEmptiedOnce(string refused)
    {
        var (vm, emptied) = await RunArmedBatchAsync(new PartlyRefusingDisposer(refused), new[] { "a.mp4", "b.mp4" });

        emptied.Should().Be(1);
        vm.Operation.ResultSummary.Should().Contain("Sent 1 to the Recycle Bin").And.Contain(refused);
    }

    /// <summary>Refuses the file it is asked for, and makes another one vanish meanwhile, as a moved or unplugged file does.</summary>
    private sealed class VanishingDisposer : IOriginalDisposer
    {
        private readonly string _vanishingName;

        public VanishingDisposer(string vanishingName) => _vanishingName = vanishingName;

        public void DisposeOriginalBackup(string backupPath)
        {
            var other = Path.Combine(Path.GetDirectoryName(backupPath)!, _vanishingName);
            if (File.Exists(other))
            {
                File.Delete(other);
            }
        }
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AnOriginalThatVanishedBeforeItsTurn_IsNotCountedAsBinned()
    {
        var (_, emptied) = await RunArmedBatchAsync(new VanishingDisposer("b.mp4"), new[] { "a.mp4", "b.mp4" });

        emptied.Should().Be(0, "a was refused and b was never handed to the bin by this app");
    }

    // ---- T-306: "it is gone" is not "it went into the bin" --------------------------------------------

    /// <summary>
    /// The file leaves during the delete by another road (the drive drops, a program moves it): gone afterwards, and no
    /// proof it went into the bin, so the default <see cref="IOriginalDisposer.DisposeAndConfirmBinned"/> says no.
    /// </summary>
    private sealed class MovedAwayDisposer : IOriginalDisposer
    {
        public void DisposeOriginalBackup(string backupPath) => File.Move(backupPath, backupPath + ".moved-away");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AnOriginalThatLeavesDuringTheDelete_IsNotCountedAsBinned()
    {
        var (vm, emptied) = await RunArmedBatchAsync(new MovedAwayDisposer(), new[] { "a.mp4" });

        emptied.Should().Be(0, "this app put nothing into the bin, so emptying it would only destroy other files");
        vm.Operation.ResultSummary.Should().Contain("Sent 0 to the Recycle Bin")
            .And.Contain("No longer there, so not moved to the Recycle Bin: a.mp4");
        var row = vm.Items.Single();
        row.OriginalDeleted.Should().BeFalse("nothing shows its original was binned");
        row.IsCheckedByUser.Should().BeFalse("its source is gone, so the next Run must not try to trim it again");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task UnderReplace_ABackupThatLeavesSomeOtherWay_DoesNotEmptyTheBin()
    {
        // The ledger says the run put no old file into the bin, and there is no backup beside the video either.
        var (vm, emptied) = await RunArmedBatchAsync(
            new RecordingDisposer(), new[] { "a.mp4" }, Replaced(), replace: true, binnedByRun: _ => false);

        emptied.Should().Be(0, "a backup that is merely gone is no proof of anything in the bin");
        vm.Operation.ResultSummary.Should().Contain(
            "No longer there, so not moved to the Recycle Bin: a.mp4.vsj-original",
            "the old file is not where the user would look for it, so the run says so");
    }

    // Under Replace originals the run bins each old file itself, as the .vsj-original backup of the swap, and the sweep
    // finds nothing to do. A backup that is gone went into the bin; one still beside the video was refused.

    /// <summary>The output of a replaced row is the row's own file; the named rows keep their backup, as after a refused delete.</summary>
    private static Func<string, string?> Replaced(params string[] backupLeftFor) => path =>
    {
        if (backupLeftFor.Contains(Path.GetFileName(path)))
        {
            File.WriteAllText(path + OriginalReplacer.BackupSuffix, "the old file");
        }

        return path;
    };

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task UnderReplace_ARunThatBinnedItsOriginals_EmptiesTheBinOnce()
    {
        var (vm, emptied) = await RunArmedBatchAsync(
            new RecordingDisposer(), new[] { "a.mp4", "b.mp4" }, Replaced(), replace: true);

        emptied.Should().Be(1, "the old files are in the bin, and freeing that space is what the box was ticked for");
        vm.Operation.ResultSummary.Should().NotContain("No longer there", "both went into the bin");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData("a.mp4")]
    [InlineData("b.mp4")]
    public async Task UnderReplace_OneBackupBinnedAndOneRefused_TheBinIsEmptiedOnce(string refused)
    {
        var (_, emptied) = await RunArmedBatchAsync(
            new RecordingDisposer(), new[] { "a.mp4", "b.mp4" }, Replaced(refused), replace: true);

        emptied.Should().Be(1);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task UnderReplace_EveryBackupRefused_TheBinIsNotEmptied()
    {
        var (_, emptied) = await RunArmedBatchAsync(
            new RecordingDisposer(), new[] { "a.mp4", "b.mp4" }, Replaced("a.mp4", "b.mp4"), replace: true);

        emptied.Should().Be(0);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task UnderReplace_NoDisposer_TheBinIsNotEmptied()
    {
        var (_, emptied) = await RunArmedBatchAsync(null, new[] { "a.mp4" }, Replaced(), replace: true);

        emptied.Should().Be(0);
    }

    /// <summary>A Run pressed while a row still scans takes the other run path (T-253): it must hand over its rows too.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void UnderReplace_ARunThatWaitedForScans_StillEmptiesTheBinOnce()
    {
        using var pump = BulkPumpContext.Install();
        var probe = new BulkFakeProbe();
        var engine = new FakeBulkTrimEngine();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), new FakeSettings(), engine,
            originalDisposer: new RecordingDisposer());
        var path = MakeVideo("waited.mp4");
        probe.SetUniform(path, TimeSpan.FromSeconds(60), 6);
        probe.GateOnly(path);
        var add = vm.AddFilesAsync(new[] { path });
        pump.RunUntil(() => add.IsCompleted, BulkPumpContext.Deadline);
        vm.Items.Single().IntroEnd.Requested = TimeSpan.FromSeconds(13);
        pump.DrainToEmpty();
        engine.ResultFactory = (items, _) => new BatchResult(
            BatchOutcome.Completed,
            items.Select(i => new BulkTrimItemResult(i, ItemOutcome.Done, i.InputPath, null, Array.Empty<string>())
            { OriginalBinned = true }).ToList());
        var emptied = 0;
        vm.EmptyRecycleBinAction = () => emptied++;
        vm.ConfirmPermanentDeletion = () => true;
        vm.ConfirmReplaceOriginals = _ => true;
        vm.AutoDeleteOriginals = true;
        vm.AutoEmptyRecycleBin = true;
        vm.ReplaceOriginal = true;

        var run = vm.RunBatchAsync();
        pump.DrainToEmpty();
        vm.BatchState.Should().Be(BulkBatchState.WaitingForScans, "precondition: the run waits for the scan");
        probe.ReleaseScan(path);
        pump.RunUntil(() => run.IsCompleted, BulkPumpContext.Deadline);
        pump.DrainToEmpty();

        vm.BatchState.Should().Be(BulkBatchState.Completed, "precondition: the batch ran and was clean");
        emptied.Should().Be(1);
    }

    /// <summary>T-292: the same run path must report a backup the bin cannot take.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void UnderReplace_ARunThatWaitedForScans_ReportsABackupTheBinCannotTake()
    {
        using var pump = BulkPumpContext.Install();
        var probe = new BulkFakeProbe();
        var engine = new FakeBulkTrimEngine();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), new FakeSettings(), engine,
            originalDisposer: new NoBinDisposer());
        var path = MakeVideo("kept.mp4");
        probe.SetUniform(path, TimeSpan.FromSeconds(60), 6);
        probe.GateOnly(path);
        var add = vm.AddFilesAsync(new[] { path });
        pump.RunUntil(() => add.IsCompleted, BulkPumpContext.Deadline);
        vm.Items.Single().IntroEnd.Requested = TimeSpan.FromSeconds(13);
        pump.DrainToEmpty();
        engine.ResultFactory = (items, _) =>
        {
            File.WriteAllText(path + OriginalReplacer.BackupSuffix, "the old file");
            return new BatchResult(
                BatchOutcome.Completed,
                items.Select(i => new BulkTrimItemResult(i, ItemOutcome.Done, i.InputPath, null, Array.Empty<string>()))
                    .ToList());
        };
        vm.ConfirmReplaceOriginals = _ => true;
        vm.ReplaceOriginal = true;

        var run = vm.RunBatchAsync();
        pump.DrainToEmpty();
        vm.BatchState.Should().Be(BulkBatchState.WaitingForScans, "precondition: the run waits for the scan");
        probe.ReleaseScan(path);
        pump.RunUntil(() => run.IsCompleted, BulkPumpContext.Deadline);
        pump.DrainToEmpty();

        vm.Operation.ResultSummary.Should().Contain(
            $"Not moved to the Recycle Bin, still beside the video: kept.mp4.vsj-original ({NoBinDisposer.Why})");
    }

    /// <summary>Only the rows of the run that just ended count: a row an earlier run replaced must not carry over.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task UnderReplace_ARowAnEarlierRunReplaced_DoesNotEmptyTheBinAgain()
    {
        var probe = new BulkFakeProbe();
        var engine = new FakeBulkTrimEngine();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), new FakeSettings(), engine,
            originalDisposer: new RecordingDisposer());
        var first = await AddRowAsync(vm, probe, MakeVideo("first.mp4"));
        engine.ResultFactory = (items, _) => new BatchResult(
            BatchOutcome.Completed,
            items.Select(i => new BulkTrimItemResult(i, ItemOutcome.Done, i.InputPath, null, Array.Empty<string>())
            { OriginalBinned = !File.Exists(i.InputPath + OriginalReplacer.BackupSuffix) }).ToList());
        var emptied = 0;
        vm.EmptyRecycleBinAction = () => emptied++;
        vm.ConfirmPermanentDeletion = () => true;
        vm.ConfirmReplaceOriginals = _ => true;
        vm.AutoDeleteOriginals = true;
        vm.AutoEmptyRecycleBin = true;
        vm.ReplaceOriginal = true;

        await vm.RunBatchAsync();
        emptied.Should().Be(1, "precondition: the first run binned its original");

        first.IsCheckedByUser = false;
        var second = await AddRowAsync(vm, probe, MakeVideo("second.mp4"));
        File.WriteAllText(second.Path + OriginalReplacer.BackupSuffix, "the old file");
        await vm.RunBatchAsync();

        vm.BatchState.Should().Be(BulkBatchState.Completed, "precondition: the second run was clean");
        emptied.Should().Be(1, "the second run's only backup was refused");
    }

    /// <summary>The count is this sweep's own: an earlier sweep that binned something must not carry over.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(true)]    // the list was cleared between the runs
    [InlineData(false)]   // and kept, the default: the first row is still there, marked as deleted
    public async Task ASecondRunThatBinsNothing_DoesNotEmptyTheBinAgain(bool clearsTheList)
    {
        var probe = new BulkFakeProbe();
        var engine = new FakeBulkTrimEngine();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), new FakeSettings(), engine,
            originalDisposer: new RecordingDisposer());
        var first = await AddRowAsync(vm, probe, MakeVideo("first.mp4"));
        var output = MakeVideo("first_trimmed.mp4");
        engine.ResultFactory = (items, _) => new BatchResult(
            BatchOutcome.Completed,
            items.Select(i => new BulkTrimItemResult(
                i, ItemOutcome.Done, i.InputPath == first.Path ? output : i.InputPath + ".never-written.mp4",
                null, Array.Empty<string>())).ToList());
        var emptied = 0;
        vm.EmptyRecycleBinAction = () => emptied++;
        vm.ConfirmPermanentDeletion = () => true;
        vm.AutoDeleteOriginals = true;
        vm.AutoEmptyRecycleBin = true;

        await vm.RunBatchAsync();
        emptied.Should().Be(1, "precondition: the first run binned its original");

        if (clearsTheList)
        {
            vm.Clear();
        }
        else
        {
            first.IsCheckedByUser = false;
        }

        await AddRowAsync(vm, probe, MakeVideo("second.mp4"));
        await vm.RunBatchAsync();

        emptied.Should().Be(1, "the second sweep binned nothing");
    }

    // ---- Defaults: destructive things are off until asked for ---------------------------------------

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void BothOptionsDefaultOff()
    {
        var (vm, _) = Build();

        vm.AutoDeleteOriginals.Should().BeFalse("a destructive default is not a default");
        vm.AutoEmptyRecycleBin.Should().BeFalse();
        vm.DestructiveOutputNote.Should().BeNull("nothing is armed, so there is nothing to warn about");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheChoicePersists()
    {
        var (vm, settings) = Build();

        vm.AutoDeleteOriginals = true;

        settings.BulkAutoDeleteOriginals.Should().BeTrue("it is a preference, not a per-session toggle");
    }

    // ---- The bin box cannot be armed casually --------------------------------------------------------

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheBinBoxIsMeaninglessUntilAutoDeleteIsOn()
    {
        var (vm, _) = Build();

        vm.CanAutoEmptyRecycleBin.Should().BeFalse();

        vm.ConfirmPermanentDeletion = () => true;
        vm.AutoEmptyRecycleBin = true;

        vm.AutoEmptyRecycleBin.Should().BeFalse(
            "emptying the bin without auto-delete frees nothing this app put there");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void AnUnwiredHostCannotArmPermanentDeletion()
    {
        var (vm, _) = Build();
        vm.AutoDeleteOriginals = true;

        // ConfirmPermanentDeletion deliberately NOT wired — the default must refuse.
        vm.AutoEmptyRecycleBin = true;

        vm.AutoEmptyRecycleBin.Should().BeFalse(
            "the default answer to 'may I delete their files permanently?' is no");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void DecliningTheConfirmationLeavesItOff()
    {
        var (vm, _) = Build();
        vm.AutoDeleteOriginals = true;
        vm.ConfirmPermanentDeletion = () => false;

        vm.AutoEmptyRecycleBin = true;

        vm.AutoEmptyRecycleBin.Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void AcceptingTheConfirmationArmsIt_AndTheFooterSaysPermanent()
    {
        var (vm, _) = Build();
        vm.AutoDeleteOriginals = true;
        vm.ConfirmPermanentDeletion = () => true;

        vm.AutoEmptyRecycleBin = true;

        vm.AutoEmptyRecycleBin.Should().BeTrue();
        vm.DestructiveOutputNote.Should().Contain(
            "PERMANENT", "the state must be visible BEFORE Run is pressed, not discovered afterwards");
        vm.DestructiveOutputNote.Should().Contain("not recoverable");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TurningAutoDeleteOffDisarmsTheBinBoxToo()
    {
        var (vm, _) = Build();
        vm.AutoDeleteOriginals = true;
        vm.ConfirmPermanentDeletion = () => true;
        vm.AutoEmptyRecycleBin = true;

        vm.AutoDeleteOriginals = false;

        vm.AutoEmptyRecycleBin.Should().BeFalse(
            "otherwise re-ticking auto-delete later would silently re-arm permanent deletion without " +
            "asking again — consent given once for a state that was since dismantled");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheConfirmationIsAskedOnce_NotOnEveryBatch()
    {
        var (vm, _) = Build();
        var asked = 0;
        vm.AutoDeleteOriginals = true;
        vm.ConfirmPermanentDeletion = () => { asked++; return true; };

        vm.AutoEmptyRecycleBin = true;
        vm.AutoEmptyRecycleBin = true;   // already on — no state change, no question

        asked.Should().Be(1, "a dialog on every batch is the interruption T-155 just removed");
    }

    // ---- The footer note -----------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void AutoDeleteAloneSaysRecycleBin_NotPermanent()
    {
        var (vm, _) = Build();
        vm.AutoDeleteOriginals = true;

        vm.DestructiveOutputNote.Should().Contain("Recycle Bin");
        vm.DestructiveOutputNote.Should().NotContain(
            "PERMANENT", "binning IS recoverable — overstating it would train people to ignore the note");
    }

    // ---- T-282: the bin flag reads off while auto-delete is off (SPEC-011 I135, the Split rule of T-276) --------

    /// <summary>
    /// The names a view-model raised, and the value each one READ at the moment it was raised: a screen reads a
    /// property when told it changed, so a raise made before the write (or a missing one) shows as a wrong value.
    /// </summary>
    private sealed class Raises : List<string?>
    {
        private readonly Func<string, object?> _read;

        public Raises(Func<string, object?> read) => _read = read;

        public List<(string Name, object? Value)> Reads { get; } = new();

        public void Record(string? name)
        {
            Add(name);
            if (name is not null)
            {
                Reads.Add((name, _read(name)));
            }
        }

        public new void Clear()
        {
            base.Clear();
            Reads.Clear();
        }

        public object? LastRead(string name) => Reads.Last(r => r.Name == name).Value;
    }

    private static (BulkCutViewModel Vm, FakeSettings Settings, Raises Raised, Func<int> Asked) Inconsistent(
        bool autoDelete, bool bin)
    {
        var settings = new FakeSettings { BulkAutoDeleteOriginals = autoDelete, BulkAutoEmptyRecycleBin = bin };
        var vm = new BulkCutViewModel(
            new BulkFakeProbe(), new ThrowingFakeSplitEngine(), new FakeThumbnailService(),
            settings, new FakeBulkTrimEngine());
        settings.DestructiveWrites.Clear();   // what the test built is the starting file, not a write of the VM
        var raised = new Raises(name => name switch
        {
            nameof(BulkCutViewModel.CanAutoEmptyRecycleBin) => vm.CanAutoEmptyRecycleBin,
            nameof(BulkCutViewModel.AutoEmptyRecycleBin) => vm.AutoEmptyRecycleBin,
            nameof(BulkCutViewModel.DestructiveOutputNote) => vm.DestructiveOutputNote,
            _ => null,
        });
        vm.PropertyChanged += (_, e) => raised.Record(e.PropertyName);
        var asked = 0;
        vm.ConfirmPermanentDeletion = () => { asked++; return true; };
        return (vm, settings, raised, () => asked);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void AnInconsistentFile_ReadsTheBinFlagOffAndSaysNothing_WithoutWritingTheSetting()
    {
        var (vm, settings, _, _) = Inconsistent(autoDelete: false, bin: true);

        vm.AutoEmptyRecycleBin.Should().BeFalse("the bin flag is meaningless while auto-delete is off");
        vm.DestructiveOutputNote.Should().BeNull("nothing destructive is armed");
        settings.BulkAutoEmptyRecycleBin.Should().BeTrue("reading never writes the settings file");
        settings.DestructiveWrites.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void BothStoredOn_ReadsArmed_AndTheNoteSaysPermanent()
    {
        var (vm, _, _, _) = Inconsistent(autoDelete: true, bin: true);

        vm.AutoEmptyRecycleBin.Should().BeTrue();
        vm.DestructiveOutputNote.Should().Contain("PERMANENT");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void FromAnInconsistentFile_TurningAutoDeleteOnNeverArmsTheStaleBinFlag_AndRaisesAllThree()
    {
        var (vm, settings, raised, asked) = Inconsistent(autoDelete: false, bin: true);

        vm.AutoDeleteOriginals = true;

        raised.Should().Contain(nameof(BulkCutViewModel.CanAutoEmptyRecycleBin));
        raised.Should().Contain(nameof(BulkCutViewModel.AutoEmptyRecycleBin));
        raised.Should().Contain(nameof(BulkCutViewModel.DestructiveOutputNote));
        raised.LastRead(nameof(BulkCutViewModel.CanAutoEmptyRecycleBin)).Should().Be(true, "the screen reads the enabled state when told, and it is on");
        raised.LastRead(nameof(BulkCutViewModel.AutoEmptyRecycleBin)).Should().Be(false, "a stale true must not read armed when the box is told to refresh");
        ((string?)raised.LastRead(nameof(BulkCutViewModel.DestructiveOutputNote))).Should().Contain("Recycle Bin").And.NotContain("PERMANENT");
        vm.AutoEmptyRecycleBin.Should().BeFalse("a stale true must not arm permanent deletion");
        settings.BulkAutoEmptyRecycleBin.Should().BeFalse("the stale true is written false first");
        vm.DestructiveOutputNote.Should().Contain("Recycle Bin").And.NotContain("PERMANENT");
        asked().Should().Be(0, "nothing asked yet");

        raised.Clear();
        vm.AutoEmptyRecycleBin = true;   // arming goes through I135's one question
        asked().Should().Be(1);
        vm.AutoEmptyRecycleBin.Should().BeTrue();
        vm.DestructiveOutputNote.Should().Contain("PERMANENT");
        raised.Should().Contain(nameof(BulkCutViewModel.DestructiveOutputNote), "the footer must be told that permanent deletion is now armed");
        ((string?)raised.LastRead(nameof(BulkCutViewModel.DestructiveOutputNote))).Should().Contain("PERMANENT", "and what it reads at that moment says so");
        raised.LastRead(nameof(BulkCutViewModel.AutoEmptyRecycleBin)).Should().Be(true);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void FromAnInconsistentFile_ARefusedQuestionKeepsTheBinFlagOff()
    {
        var (vm, settings, _, _) = Inconsistent(autoDelete: false, bin: true);
        vm.ConfirmPermanentDeletion = () => false;

        vm.AutoDeleteOriginals = true;
        vm.AutoEmptyRecycleBin = true;

        vm.AutoEmptyRecycleBin.Should().BeFalse();
        settings.BulkAutoEmptyRecycleBin.Should().NotBe(true);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TurningAutoDeleteOff_WritesTheBinFlagFalseBeforeTheAutoDeleteFlag_AndRaisesAllThree()
    {
        var (vm, settings, raised, _) = Inconsistent(autoDelete: true, bin: true);

        vm.AutoDeleteOriginals = false;

        raised.Should().Contain(nameof(BulkCutViewModel.CanAutoEmptyRecycleBin));
        raised.Should().Contain(nameof(BulkCutViewModel.AutoEmptyRecycleBin));
        raised.Should().Contain(nameof(BulkCutViewModel.DestructiveOutputNote));
        raised.LastRead(nameof(BulkCutViewModel.CanAutoEmptyRecycleBin)).Should().Be(false, "read when told, the box is already disabled");
        raised.LastRead(nameof(BulkCutViewModel.AutoEmptyRecycleBin)).Should().Be(false, "and already disarmed");
        raised.LastRead(nameof(BulkCutViewModel.DestructiveOutputNote)).Should().BeNull("and the note already says nothing");
        settings.BulkAutoEmptyRecycleBin.Should().BeFalse();
        settings.DestructiveWrites.Should().Equal(
            new[] { "Bin=False", "AutoDelete=False" },
            "a crash between the two writes must never leave auto-delete off beside bin on");
        vm.DestructiveOutputNote.Should().BeNull();
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void FromAnInconsistentFile_TurningAutoDeleteOnWritesTheBinFlagFalseFirst()
    {
        var (vm, settings, _, _) = Inconsistent(autoDelete: false, bin: true);

        vm.AutoDeleteOriginals = true;

        settings.DestructiveWrites.Should().Equal(new[] { "Bin=False", "AutoDelete=True" });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void ClearingTheBinFlagWhileAutoDeleteIsOff_StillWritesTheStoredFlagOff()
    {
        var (vm, settings, _, _) = Inconsistent(autoDelete: false, bin: true);

        vm.AutoEmptyRecycleBin = false;

        settings.BulkAutoEmptyRecycleBin.Should().BeFalse("a stale stored true is cleared, not skipped");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void UntickingTheBinBoxWhileAutoDeleteIsOn_RaisesBothAndDropsThePermanentWording()
    {
        var (vm, settings, raised, _) = Inconsistent(autoDelete: true, bin: false);
        vm.AutoEmptyRecycleBin = true;   // armed through a yes to the question
        vm.AutoEmptyRecycleBin.Should().BeTrue("precondition");
        raised.Clear();

        vm.AutoEmptyRecycleBin = false;

        raised.Should().Contain(nameof(BulkCutViewModel.AutoEmptyRecycleBin));
        raised.Should().Contain(nameof(BulkCutViewModel.DestructiveOutputNote));
        raised.LastRead(nameof(BulkCutViewModel.AutoEmptyRecycleBin)).Should().Be(false, "read when told, the box is already clear");
        ((string?)raised.LastRead(nameof(BulkCutViewModel.DestructiveOutputNote))).Should().Contain("Recycle Bin").And.NotContain("PERMANENT");
        vm.DestructiveOutputNote.Should().Contain("Recycle Bin").And.NotContain("PERMANENT");
        settings.BulkAutoEmptyRecycleBin.Should().BeFalse();
        vm.AutoDeleteOriginals.Should().BeTrue("only the bin box was cleared");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheBinBoxCannotBeArmedOnItsOwn_StoresNothingAndAsksNothing()
    {
        var (vm, settings, _, asked) = Inconsistent(autoDelete: false, bin: false);

        vm.AutoEmptyRecycleBin = true;

        vm.AutoEmptyRecycleBin.Should().BeFalse();
        settings.BulkAutoEmptyRecycleBin.Should().NotBe(true);
        asked().Should().Be(0, "the question is not even asked while auto-delete is off");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void AutoDeleteTurnedOffInsideTheQuestion_ThenAYes_StoresNoBinFlag()
    {
        var (vm, settings, _, _) = Inconsistent(autoDelete: true, bin: false);
        vm.ConfirmPermanentDeletion = () => { vm.AutoDeleteOriginals = false; return true; };

        vm.AutoEmptyRecycleBin = true;

        settings.BulkAutoEmptyRecycleBin.Should().NotBe(true, "a yes must not arm bin-on beside auto-delete-off");
        vm.AutoEmptyRecycleBin.Should().BeFalse();
        vm.AutoDeleteOriginals.Should().BeFalse();
    }
}
