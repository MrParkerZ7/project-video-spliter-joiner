using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Io;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-163 (G-052, SPEC-010) — auto-delete the split source, with the opt-in empty-bin.
///
/// <para>The literal request: <i>"on Split feature also add auto remove original and auto clear bin same
/// as bulk cut feature"</i>. The reason is the one [[T-156]] recorded and it bites harder here: a split
/// MULTIPLIES disk usage, so reclaiming by hand after every run is the chore this removes.</para>
///
/// <para><b>The safety, not the feature, is what these tests are about.</b> Auto-delete plus auto-empty
/// is permanent deletion with no undo, firing without a per-run gesture. So the interesting cases are
/// all the ones where it must NOT happen — an incomplete set of parts, an unwired confirmation, the bin
/// box armed on its own, and auto-delete being switched back off after both were on.</para>
/// </summary>
public sealed class SplitAutoDeleteTests : IDisposable
{
    private readonly string _dir;

    public SplitAutoDeleteTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t163-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private string Make(string name, int bytes = 2048)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllBytes(p, new byte[bytes]);
        return p;
    }

    private sealed class RecordingDisposer : IOriginalDisposer
    {
        public List<string> Asked { get; } = new();

        public bool BinIsEmptiedNext { get; set; }

        /// <summary>T-297: what the screen had said at each request.</summary>
        public List<bool> ToldAtEachRequest { get; } = new();

        /// <summary>Where the file goes instead of the bin, when someone else moves it during the delete.</summary>
        public string? MovedAwayTo { get; init; }

        /// <summary>The proof the screen asks for (T-293): a file that left some other way was not binned.</summary>
        public bool DisposeAndConfirmBinned(string path)
        {
            DisposeOriginalBackup(path);
            return MovedAwayTo is null && !File.Exists(path);
        }

        /// <summary>Asked, and the file stays: a lock, or a drive whose bin cannot take it.</summary>
        public bool KeepsFiles { get; init; }

        public void DisposeOriginalBackup(string backupPath)
        {
            Asked.Add(backupPath);
            ToldAtEachRequest.Add(BinIsEmptiedNext);
            if (KeepsFiles)
            {
                return;
            }

            if (MovedAwayTo is not null)
            {
                File.Move(backupPath, MovedAwayTo);
                return;
            }

            try { File.Delete(backupPath); } catch { /* mirrors the best-effort contract */ }
        }
    }

    private sealed class ScriptedSplitEngine : ISplitEngine
    {
        private readonly IReadOnlyList<string> _outputs;
        private readonly Action? _duringRun;

        public ScriptedSplitEngine(IReadOnlyList<string> outputs, Action? duringRun = null)
        {
            _outputs = outputs;
            _duringRun = duringRun;
        }

        public Task<SplitResult> SplitAsync(
            SplitRequest req, IProgress<double>? progress = null, CancellationToken ct = default,
            IProgress<OperationStatus>? status = null, IProgress<PartProgress>? partProgress = null)
        {
            _duringRun?.Invoke();
            return Task.FromResult(new SplitResult(
                _outputs.Select(p => new SplitSegment(p, TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.Zero, TimeSpan.Zero)).ToList(),
                Array.Empty<string>()));
        }
    }

    /// <summary>Build a VM ready to split, WITHOUT running it — so a test can arm flags first.</summary>
    private (SplitViewModel Vm, RecordingDisposer Disposer, FakeSettings Settings, string Source, string[] Parts)
        Ready(
            int partCount = 2, string[]? parts = null, Func<string[], ISplitEngine>? engine = null,
            bool disposerKeepsFiles = false, string? disposerMovesTo = null, SnapPlayer? player = null)
    {
        var source = Make("source.mp4", 4 * 1024 * 1024);
        parts ??= Enumerable.Range(1, partCount).Select(i => Make($"part{i}.mp4")).ToArray();

        var disposer = new RecordingDisposer { KeepsFiles = disposerKeepsFiles, MovedAwayTo = disposerMovesTo };
        var settings = new FakeSettings();
        var vm = new SplitViewModel(
            new BulkFakeProbe(), engine?.Invoke(parts) ?? new ScriptedSplitEngine(parts), player, settings,
            originalDisposer: disposer);

        return (vm, disposer, settings, source, parts);
    }

    private static async Task RunSplit(SplitViewModel vm, string source, string outDir)
    {
        await vm.LoadAsync(source);
        vm.AddCutAtCommand.Execute(TimeSpan.FromSeconds(10));
        vm.OutputDir = outDir;
        await vm.RunSplitAsync();
    }

    // ---- Defaults + persistence ---------------------------------------------------------------

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void BothFlagsDefaultOff_AndPersist()
    {
        var (vm, _, settings, _, _) = Ready();

        vm.AutoDeleteSource.Should().BeFalse("a destructive default is not a default");
        vm.AutoEmptyRecycleBin.Should().BeFalse();

        vm.AutoDeleteSource = true;
        settings.SplitAutoDeleteSource.Should().BeTrue("the choice has to survive a restart");
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void SplitFlagsAreSeparateFromBulkCuts()
    {
        // Arming one screen must not silently arm the other — they are different files at different
        // moments, and the user consented to one of them.
        var (vm, _, settings, _, _) = Ready();

        vm.AutoDeleteSource = true;

        settings.BulkAutoDeleteOriginals.Should().NotBe(true, "Bulk Cut's own flag is untouched");
    }

    // ---- The four arming gates ----------------------------------------------------------------

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void TheBinBoxCannotBeArmedOnItsOwn()
    {
        var (vm, _, settings, _, _) = Ready();
        var asked = 0;
        vm.ConfirmPermanentDeletion = () => { asked++; return true; };   // even with consent available

        vm.AutoEmptyRecycleBin = true;

        vm.AutoEmptyRecycleBin.Should().BeFalse(
            "emptying the bin frees nothing this app put there unless auto-delete is also on");
        vm.CanAutoEmptyRecycleBin.Should().BeFalse("and the checkbox is disabled to say so");
        settings.SplitAutoEmptyRecycleBin.Should().NotBe(true, "nothing was stored");
        asked.Should().Be(0, "the question is not even asked while auto-delete is off");
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void ArmingTheBinBoxRequiresConfirmation_AndAnUnwiredHostCannotArmIt()
    {
        var (vm, _, _, _, _) = Ready();
        vm.AutoDeleteSource = true;

        // ConfirmPermanentDeletion deliberately NOT wired — the default must refuse.
        vm.AutoEmptyRecycleBin = true;

        vm.AutoEmptyRecycleBin.Should().BeFalse(
            "a host that forgot to wire the prompt must not be able to arm permanent deletion");
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void DecliningTheConfirmationLeavesTheBinBoxOff()
    {
        var (vm, _, _, _, _) = Ready();
        vm.AutoDeleteSource = true;
        vm.ConfirmPermanentDeletion = () => false;

        vm.AutoEmptyRecycleBin = true;

        vm.AutoEmptyRecycleBin.Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void TurningAutoDeleteOffDisarmsTheBinBox()
    {
        // The subtle one. Without this, tick-both → untick-first → re-tick-first would silently re-arm
        // PERMANENT deletion on consent given for a configuration that no longer existed.
        var (vm, _, _, _, _) = Ready();
        var asked = 0;
        vm.ConfirmPermanentDeletion = () => { asked++; return true; };

        vm.AutoDeleteSource = true;
        vm.AutoEmptyRecycleBin = true;
        vm.AutoEmptyRecycleBin.Should().BeTrue("precondition — both armed");

        vm.AutoDeleteSource = false;
        vm.AutoEmptyRecycleBin.Should().BeFalse("the bin box disarms with it");

        // Re-arming must ask AGAIN rather than inherit the earlier yes.
        vm.AutoDeleteSource = true;
        vm.AutoEmptyRecycleBin.Should().BeFalse("re-ticking auto-delete does not re-arm the bin");
        vm.AutoEmptyRecycleBin = true;
        asked.Should().Be(2, "consent is asked per arming, never inherited");
    }

    // ---- What the footer says BEFORE Run ------------------------------------------------------

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void TheNoteSaysRecycleBinWhenItIsRecoverable_AndPermanentOnlyWhenItIsNot()
    {
        var (vm, _, _, _, _) = Ready();
        vm.ConfirmPermanentDeletion = () => true;

        vm.DestructiveOutputNote.Should().BeNull("nothing destructive is armed");

        vm.AutoDeleteSource = true;
        vm.DestructiveOutputNote.Should().Contain("Recycle Bin");
        vm.DestructiveOutputNote.Should().NotContain(
            "PERMANENT", "binning IS recoverable, and overstating it teaches people to ignore the warning");

        vm.AutoEmptyRecycleBin = true;
        vm.DestructiveOutputNote.Should().Contain("PERMANENT", "now it really is unrecoverable");
    }

    // ---- Firing, and refusing to fire ---------------------------------------------------------

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public async Task ACleanSplitWithAutoDeleteArmed_BinsTheSourceWithNoFurtherGesture()
    {
        var (vm, disposer, _, source, _) = Ready();
        vm.AutoDeleteSource = true;

        await RunSplit(vm, source, _dir);

        disposer.Asked.Should().ContainSingle().Which.Should().Be(source);
        File.Exists(source).Should().BeFalse("the checkbox WAS the consent");
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public async Task WithTheFlagOff_ACleanSplitDeletesNothing()
    {
        var (vm, disposer, _, source, _) = Ready();

        await RunSplit(vm, source, _dir);

        disposer.Asked.Should().BeEmpty();
        File.Exists(source).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public async Task AnIncompleteSetOfPartsNeverAutoDeletes()
    {
        // The whole point of routing through DeleteOriginal: the all-parts rule still decides, and the
        // skipped confirmation does not become a skipped SAFETY check.
        //
        // Note the disposer is REAL and wired here. T-156's equivalent test was vacuous precisely
        // because its VM had none, so the sweep was inert and the assertion proved nothing.
        var missing = Path.Combine(_dir, "never-written.mp4");
        var (vm, disposer, _, source, _) = Ready(parts: new[] { Make("p1.mp4"), missing });
        vm.AutoDeleteSource = true;

        await RunSplit(vm, source, _dir);

        disposer.Asked.Should().BeEmpty("one part never reached disk — the source is the only copy");
        File.Exists(source).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public async Task AZeroBytePartNeverAutoDeletes()
    {
        var empty = Make("p2.mp4", bytes: 0);
        var (vm, disposer, _, source, _) = Ready(parts: new[] { Make("p1.mp4"), empty });
        vm.AutoDeleteSource = true;

        await RunSplit(vm, source, _dir);

        disposer.Asked.Should().BeEmpty("present-but-empty is still missing footage");
        File.Exists(source).Should().BeTrue();
    }

    // ---- Emptying the bin ----------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public async Task TheBinIsEmptiedOnlyWhenArmed_AndOnlyAfterTheSourceActuallyWent()
    {
        var (vm, _, _, source, _) = Ready();
        var emptied = 0;
        vm.EmptyRecycleBinAction = () => emptied++;
        vm.ConfirmPermanentDeletion = () => true;
        vm.AutoDeleteSource = true;
        vm.AutoEmptyRecycleBin = true;

        await RunSplit(vm, source, _dir);

        File.Exists(source).Should().BeFalse();
        emptied.Should().Be(1);
    }

    /// <summary>T-297: the disposer is told the bin is emptied next only for the armed delete itself.</summary>
    [Trait("serves-spec", "SPEC-010")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheDisposerIsToldWhetherTheBinIsEmptiedNext(bool emptyBin)
    {
        var (vm, disposer, _, source, _) = Ready();
        vm.EmptyRecycleBinAction = () => { };
        vm.ConfirmPermanentDeletion = () => true;
        vm.AutoDeleteSource = true;
        vm.AutoEmptyRecycleBin = emptyBin;

        await RunSplit(vm, source, _dir);

        disposer.ToldAtEachRequest.Should().Equal(emptyBin);
        disposer.BinIsEmptiedNext.Should().BeFalse("a later press of the button is weighed again");
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public async Task ARefusedDeleteNeverEmptiesTheBin()
    {
        // Emptying after a refused delete would destroy unrelated files for no gain whatsoever — the
        // bin is not scoped to this app.
        var missing = Path.Combine(_dir, "never-written.mp4");
        var (vm, _, _, source, _) = Ready(parts: new[] { Make("p1.mp4"), missing });
        var emptied = 0;
        vm.EmptyRecycleBinAction = () => emptied++;
        vm.ConfirmPermanentDeletion = () => true;
        vm.AutoDeleteSource = true;
        vm.AutoEmptyRecycleBin = true;

        await RunSplit(vm, source, _dir);

        File.Exists(source).Should().BeTrue("the delete was refused");
        emptied.Should().Be(0, "so there is nothing of ours in the bin to free, and other files would pay");
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public async Task ASourceThatVanishedBeforeTheDelete_LeavesTheBinAlone()
    {
        // T-293: moved away by the user, or a share or USB drive that dropped. The file is gone, so nothing was
        // binned - and the bin holds only other programs' files.
        var source = Path.Combine(_dir, "source.mp4");
        var moved = Path.Combine(_dir, "moved-elsewhere.mp4");
        var (vm, disposer, _, _, _) = Ready(engine: parts => new ScriptedSplitEngine(parts, () => File.Move(source, moved)));
        var emptied = 0;
        vm.EmptyRecycleBinAction = () => emptied++;
        vm.ConfirmPermanentDeletion = () => true;
        vm.AutoDeleteSource = true;
        vm.AutoEmptyRecycleBin = true;

        await RunSplit(vm, source, _dir);

        File.Exists(moved).Should().BeTrue("precondition - the engine run moved the source away");
        disposer.Asked.Should().BeEmpty("there was nothing left to bin");
        emptied.Should().Be(0, "a file that is merely missing is not one this app put in the bin");
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public async Task ADeleteOfOurOwnThatFails_LeavesTheBinAlone()
    {
        // The disposer is asked and leaves the file: a lock, or a drive the bin cannot take.
        var (vm, _, _, source, _) = Ready(disposerKeepsFiles: true);
        var emptied = 0;
        vm.EmptyRecycleBinAction = () => emptied++;
        vm.ConfirmPermanentDeletion = () => true;
        vm.AutoDeleteSource = true;
        vm.AutoEmptyRecycleBin = true;

        await RunSplit(vm, source, _dir);

        File.Exists(source).Should().BeTrue("precondition - the disposer left it");
        emptied.Should().Be(0);
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public async Task ASourceThatLeavesDuringTheDelete_IsNotCalledBinned_AndTheBinIsLeftAlone()
    {
        // T-293 (review): a drive pulled, or the program that held the file moving it, while the delete runs. The file
        // is gone afterwards, yet nothing went into the bin.
        var moved = Path.Combine(_dir, "moved-elsewhere.mp4");
        var (vm, _, _, source, _) = Ready(disposerMovesTo: moved);
        var emptied = 0;
        vm.EmptyRecycleBinAction = () => emptied++;
        vm.ConfirmPermanentDeletion = () => true;
        vm.AutoDeleteSource = true;
        vm.AutoEmptyRecycleBin = true;

        await RunSplit(vm, source, _dir);

        File.Exists(moved).Should().BeTrue("precondition - the delete found the file taken away");
        emptied.Should().Be(0);
        vm.StatusText.Should().Be("source.mp4 is no longer there — nothing was moved to the Recycle Bin.");
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public async Task ASourceThatLeavesWhileThePlayerLetsGo_IsNotAskedOfTheDisposer_AndTheBinIsLeftAlone()
    {
        var moved = Path.Combine(_dir, "moved-elsewhere.mp4");
        var player = new SnapPlayer();
        var (vm, disposer, _, source, _) = Ready(player: player);
        var emptied = 0;
        vm.EmptyRecycleBinAction = () => emptied++;
        vm.ConfirmPermanentDeletion = () => true;
        vm.AutoDeleteSource = true;
        vm.AutoEmptyRecycleBin = true;
        await vm.LoadAsync(source);
        vm.AddCutAtCommand.Execute(TimeSpan.FromSeconds(10));
        vm.OutputDir = _dir;
        player.OnUnload = () => File.Move(source, moved);   // armed after the load, which unloads too

        await vm.RunSplitAsync();

        File.Exists(moved).Should().BeTrue("precondition - the source left while the player let go");
        disposer.Asked.Should().BeEmpty();
        emptied.Should().Be(0);
    }

    // T-293 - the two conditions that make "binned" mean binned, with no real delete in either.
    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void TheRecycleBinDisposer_DoesNotCallAMissingFileBinned() =>
        new RecycleBinOriginalDisposer().DisposeAndConfirmBinned(Path.Combine(_dir, "never-there.mp4"))
            .Should().BeFalse("gone is not the same as binned");

    private sealed class BinItem : ShellFileOperation.IShellItem
    {
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void TheShellGate_SaysRecycledOnlyForASuccessThatNamesTheBinItem()
    {
        var gate = new ShellFileOperation.RecycleOnlyGate(askOnly: false);
        gate.PreDeleteItem(0x80, null!);

        gate.PostDeleteItem(0, null!, 0, null);
        gate.Answer.Should().Be(ShellDeleteAnswer.WouldRecycle, "no bin item: the file was destroyed or never moved");
        gate.PostDeleteItem(0, null!, -1, new BinItem());
        gate.Answer.Should().Be(ShellDeleteAnswer.WouldRecycle, "the delete failed");
        gate.PostDeleteItem(0, null!, 0, new BinItem());
        gate.Answer.Should().Be(ShellDeleteAnswer.Recycled);
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public async Task AutoDeleteWithoutTheBinFlagLeavesTheBinAlone()
    {
        var (vm, _, _, source, _) = Ready();
        var emptied = 0;
        vm.EmptyRecycleBinAction = () => emptied++;
        vm.AutoDeleteSource = true;

        await RunSplit(vm, source, _dir);

        File.Exists(source).Should().BeFalse("auto-delete fired");
        emptied.Should().Be(0, "but the bin was never armed — the source stays restorable");
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void TheBinActionDefaultsToDoingNothing()
    {
        // A default that empties the developer's Recycle Bin during a test run would be its own bug.
        var (vm, _, _, _, _) = Ready();
        var act = () => vm.EmptyRecycleBinAction();
        act.Should().NotThrow();
    }

    // ---- T-276: the bin flag reads off while auto-delete is off (SPEC-010 I62, R62 reading B) -----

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

    private (SplitViewModel Vm, FakeSettings Settings, Raises Raised, Func<int> Asked) Inconsistent(
        bool autoDelete, bool bin)
    {
        var settings = new FakeSettings { SplitAutoDeleteSource = autoDelete, SplitAutoEmptyRecycleBin = bin };
        var vm = new SplitViewModel(
            new BulkFakeProbe(), new ScriptedSplitEngine(Array.Empty<string>()), player: null, settings,
            originalDisposer: new RecordingDisposer());
        var raised = new Raises(name => name switch
        {
            nameof(SplitViewModel.CanAutoEmptyRecycleBin) => vm.CanAutoEmptyRecycleBin,
            nameof(SplitViewModel.AutoEmptyRecycleBin) => vm.AutoEmptyRecycleBin,
            nameof(SplitViewModel.DestructiveOutputNote) => vm.DestructiveOutputNote,
            _ => null,
        });
        vm.PropertyChanged += (_, e) => raised.Record(e.PropertyName);
        var asked = 0;
        vm.ConfirmPermanentDeletion = () => { asked++; return true; };
        return (vm, settings, raised, () => asked);
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void AnInconsistentFile_ReadsTheBinFlagOffAndSaysNothing_WithoutWritingTheSetting()
    {
        var (vm, settings, _, _) = Inconsistent(autoDelete: false, bin: true);

        vm.AutoEmptyRecycleBin.Should().BeFalse("the bin flag is meaningless while auto-delete is off");
        vm.DestructiveOutputNote.Should().BeNull("nothing destructive is armed");
        settings.SplitAutoEmptyRecycleBin.Should().BeTrue("reading never writes the settings file");
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void BothStoredOn_ReadsArmed_AndTheNoteSaysPermanent()
    {
        var (vm, _, _, _) = Inconsistent(autoDelete: true, bin: true);

        vm.AutoEmptyRecycleBin.Should().BeTrue();
        vm.DestructiveOutputNote.Should().Contain("PERMANENT");
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void FromAnInconsistentFile_TurningAutoDeleteOnNeverArmsTheStaleBinFlag_AndRaisesBoth()
    {
        var (vm, settings, raised, asked) = Inconsistent(autoDelete: false, bin: true);

        vm.AutoDeleteSource = true;

        raised.Should().Contain(nameof(SplitViewModel.CanAutoEmptyRecycleBin));
        raised.Should().Contain(nameof(SplitViewModel.AutoEmptyRecycleBin));
        raised.Should().Contain(nameof(SplitViewModel.DestructiveOutputNote));
        raised.LastRead(nameof(SplitViewModel.CanAutoEmptyRecycleBin)).Should().Be(true, "the screen reads the enabled state when told, and it is on");
        raised.LastRead(nameof(SplitViewModel.AutoEmptyRecycleBin)).Should().Be(false, "a stale true must not read armed when the box is told to refresh");
        ((string?)raised.LastRead(nameof(SplitViewModel.DestructiveOutputNote))).Should().Contain("Recycle Bin").And.NotContain("PERMANENT");
        vm.AutoEmptyRecycleBin.Should().BeFalse("a stale true must not arm permanent deletion");
        settings.SplitAutoEmptyRecycleBin.Should().BeFalse("the stale true is written false first");
        vm.DestructiveOutputNote.Should().Contain("Recycle Bin").And.NotContain("PERMANENT");
        asked().Should().Be(0, "nothing asked yet");

        raised.Clear();
        vm.AutoEmptyRecycleBin = true;   // arming goes through I63's one question
        asked().Should().Be(1);
        vm.AutoEmptyRecycleBin.Should().BeTrue();
        vm.DestructiveOutputNote.Should().Contain("PERMANENT");
        raised.Should().Contain(nameof(SplitViewModel.DestructiveOutputNote), "the footer must be told that permanent deletion is now armed");
        ((string?)raised.LastRead(nameof(SplitViewModel.DestructiveOutputNote))).Should().Contain("PERMANENT", "and what it reads at that moment says so");
        raised.LastRead(nameof(SplitViewModel.AutoEmptyRecycleBin)).Should().Be(true);
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void FromAnInconsistentFile_ARefusedQuestionKeepsTheBinFlagOff()
    {
        var (vm, settings, _, _) = Inconsistent(autoDelete: false, bin: true);
        vm.ConfirmPermanentDeletion = () => false;

        vm.AutoDeleteSource = true;
        vm.AutoEmptyRecycleBin = true;

        vm.AutoEmptyRecycleBin.Should().BeFalse();
        settings.SplitAutoEmptyRecycleBin.Should().NotBe(true);
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void TurningAutoDeleteOff_RaisesTheBinFlagAndTheNote_AndWritesTheStoredFlagOff()
    {
        var (vm, settings, raised, _) = Inconsistent(autoDelete: true, bin: true);

        vm.AutoDeleteSource = false;

        raised.Should().Contain(nameof(SplitViewModel.CanAutoEmptyRecycleBin));
        raised.Should().Contain(nameof(SplitViewModel.AutoEmptyRecycleBin));
        raised.Should().Contain(nameof(SplitViewModel.DestructiveOutputNote));
        raised.LastRead(nameof(SplitViewModel.CanAutoEmptyRecycleBin)).Should().Be(false, "read when told, the box is already disabled");
        raised.LastRead(nameof(SplitViewModel.AutoEmptyRecycleBin)).Should().Be(false, "and already disarmed");
        raised.LastRead(nameof(SplitViewModel.DestructiveOutputNote)).Should().BeNull("and the note already says nothing");
        settings.SplitAutoEmptyRecycleBin.Should().BeFalse(
            "the disarm writes the setting itself; it must not go through the gated getter");
        vm.DestructiveOutputNote.Should().BeNull();
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void ClearingTheBinFlagWhileAutoDeleteIsOff_StillWritesTheStoredFlagOff()
    {
        var (vm, settings, _, _) = Inconsistent(autoDelete: false, bin: true);

        vm.AutoEmptyRecycleBin = false;

        settings.SplitAutoEmptyRecycleBin.Should().BeFalse("a stale stored true is cleared, not skipped");
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void UntickingTheBinBoxWhileAutoDeleteIsOn_RaisesBothAndDropsThePermanentWording()
    {
        var (vm, settings, raised, _) = Inconsistent(autoDelete: true, bin: false);
        vm.AutoEmptyRecycleBin = true;   // armed through a yes to the question
        vm.AutoEmptyRecycleBin.Should().BeTrue("precondition");
        raised.Clear();

        vm.AutoEmptyRecycleBin = false;

        raised.Should().Contain(nameof(SplitViewModel.AutoEmptyRecycleBin));
        raised.Should().Contain(nameof(SplitViewModel.DestructiveOutputNote));
        raised.LastRead(nameof(SplitViewModel.AutoEmptyRecycleBin)).Should().Be(false, "read when told, the box is already clear");
        ((string?)raised.LastRead(nameof(SplitViewModel.DestructiveOutputNote))).Should().Contain("Recycle Bin").And.NotContain("PERMANENT");
        vm.DestructiveOutputNote.Should().Contain("Recycle Bin").And.NotContain("PERMANENT");
        settings.SplitAutoEmptyRecycleBin.Should().BeFalse();
        vm.AutoDeleteSource.Should().BeTrue("only the bin box was cleared");
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public void AutoDeleteTurnedOffInsideTheQuestion_ThenAYes_StoresNoBinFlag()
    {
        var (vm, settings, _, _) = Inconsistent(autoDelete: true, bin: false);
        vm.ConfirmPermanentDeletion = () => { vm.AutoDeleteSource = false; return true; };

        vm.AutoEmptyRecycleBin = true;

        settings.SplitAutoEmptyRecycleBin.Should().NotBe(true, "a yes must not arm bin-on beside auto-delete-off");
        vm.AutoEmptyRecycleBin.Should().BeFalse();
        vm.AutoDeleteSource.Should().BeFalse();
    }
}
