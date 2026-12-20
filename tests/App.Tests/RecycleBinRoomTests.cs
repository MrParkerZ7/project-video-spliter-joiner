using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Io;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Io;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-297 (SPEC-010 / SPEC-011) — originals that together exceed the drive's bin stay on disk, rather than pushing out
/// the ones already sent there. The bin's size is a fake of 1 MB, so the owner's real bin is never filled.
/// </summary>
public sealed class RecycleBinRoomTests : IDisposable
{
    private const int Kb = 1024;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-t297-" + Guid.NewGuid().ToString("N"));

    public RecycleBinRoomTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private string Make(string name, int bytes = 600 * Kb)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    private static RecycleBinOriginalDisposer WithABinOf(int megabytes, RecycleBinRoom? room = null) =>
        new(room ?? new RecycleBinRoom(), (_, _, name) => name == "MaxCapacity" ? megabytes : null);

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(60L, 0L, null)]
    [InlineData(99L, 0L, null)]                              // nothing of ours in it: older things may go
    [InlineData(60L, 39L, null)]
    [InlineData(60L, 40L, RecycleBinLimits.NoRoom)]
    [InlineData(60L, 60L, RecycleBinLimits.NoRoom)]
    [InlineData(100L, 60L, RecycleBinLimits.TooBig)]
    public void AFileThatWouldPushOutOnesAlreadySentIsKept(long bytes, long held, string? reason)
        => RecycleBinLimits.Judge(bytes, turnedOff: false, capacityBytes: 100, held).Should().Be(reason);

    /// <summary>A bin folder of our own, with the records Windows writes: nothing of the owner's is read.</summary>
    private string InAFakeBin(string name, long bytes, DateTime deletedUtc)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "bin")).FullName;
        var item = Path.Combine(folder, "$R" + name);
        var record = Path.Combine(folder, "$I" + name);
        File.WriteAllText(item, "the deleted file");
        using (var writer = new BinaryWriter(File.Create(record)))
        {
            writer.Write(2L);
            writer.Write(bytes);
            writer.Write(deletedUtc.ToFileTimeUtc());
            writer.Write(0);
        }

        File.SetLastWriteTimeUtc(record, deletedUtc);
        return item;
    }

    private static readonly DateTime Noon = new(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void EverythingDeletedSinceTheOldestOfOursCounts_WhoeverDeletedIt()
    {
        InAFakeBin("older.mp4", 5000, Noon.AddHours(-1));
        var ours = InAFakeBin("ours.mp4", 300, Noon);
        InAFakeBin("theirs.mp4", 200, Noon.AddHours(1));
        var room = new RecycleBinRoom();
        room.HeldIn("{d}").Should().Be(0, "nothing of ours is there");

        room.Sent("{d}", ours, 300);

        room.HeldIn("{d}").Should().Be(500);
        room.HeldIn("{c}").Should().Be(0, "another volume has its own bin");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void AnOriginalThatHasLeftTheBinNoLongerCounts()
    {
        var first = InAFakeBin("first.mp4", 300, Noon);
        var second = InAFakeBin("second.mp4", 100, Noon.AddMinutes(10));
        InAFakeBin("theirs.mp4", 200, Noon.AddMinutes(5));
        var room = new RecycleBinRoom();
        room.Sent("{d}", first, 300);
        room.Sent("{d}", second, 100);
        room.HeldIn("{d}").Should().Be(600);

        File.Delete(first);                                       // restored, or the bin emptied
        room.HeldIn("{d}").Should().Be(100, "theirs is older than what is left of ours, so it goes before it");

        File.Delete(second);
        room.HeldIn("{d}").Should().Be(0);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void ARecordWhoseItemIsGoneTakesNoRoom_AndAnOriginalWithNoPathIsAdded()
    {
        var ours = InAFakeBin("ours.mp4", 300, Noon);
        File.Delete(InAFakeBin("orphan.mp4", 9000, Noon.AddMinutes(1)));
        var room = new RecycleBinRoom();
        room.Sent("{d}", ours, 300);
        room.HeldIn("{d}").Should().Be(300);

        room.Sent("{d}", null, 50);

        room.HeldIn("{d}").Should().Be(350);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void WhenTheBinsRecordsCannotBeRead_OurOwnCountStands()
    {
        var room = new RecycleBinRoom();
        room.Sent("{d}", null, 300);
        var unrecorded = InAFakeBin("x.mp4", 1, Noon);
        File.Delete(unrecorded.Replace("$R", "$I"));
        room.Sent("{c}", unrecorded, 400);

        room.HeldIn("{d}").Should().Be(300);
        room.HeldIn("{c}").Should().Be(400);
    }

    /// <summary>The real disposer on real scratch files; the first goes into the real bin and Windows is asked what it holds.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void FilesThatTogetherExceedTheBin_TheOnesThatDoNotFitStay()
    {
        var disposer = WithABinOf(1);
        var first = Make("first.mp4");
        var second = Make("second.mp4");
        var small = Make("small.mp4", 100 * Kb);

        disposer.DisposeAndConfirmBinned(first).Should().BeTrue();
        disposer.DisposeAndConfirmBinned(second).Should().BeFalse();
        disposer.DisposeAndConfirmBinned(small).Should().BeTrue("a later file that still fits goes");

        File.Exists(second).Should().BeTrue();
        disposer.WhyItStays(second).Should().Be(RecycleBinLimits.NoRoom);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheTallyIsSharedByEveryDisposerOfTheApp()
    {
        var room = new RecycleBinRoom();
        WithABinOf(1, room).DisposeAndConfirmBinned(Make("one.mp4")).Should().BeTrue();

        WithABinOf(1, room).DisposeAndConfirmBinned(Make("two.mp4")).Should().BeFalse();
    }

    /// <summary>Windows drops the oldest first, so what others delete after ours leaves less room, not more.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void WhatAnotherProgramDeletedSinceTakesRoomFromOurs()
    {
        var disposer = WithABinOf(1);
        disposer.DisposeAndConfirmBinned(Make("ours.mp4")).Should().BeTrue();
        ShellRecycleBin.TryRecycle(Make("theirs.mp4", 300 * Kb)).Should().BeTrue("another program's delete");

        disposer.DisposeAndConfirmBinned(Make("next.mp4", 200 * Kb))
            .Should().BeFalse("600 of ours and 300 since leave no room for 200 more");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void AFileLeftForRoomKeepsThatReason_ThoughThereIsRoomByTheTimeItIsReported()
    {
        var megabytes = 1;
        var disposer = new RecycleBinOriginalDisposer(
            new RecycleBinRoom(), (_, _, name) => name == "MaxCapacity" ? megabytes : null);
        disposer.DisposeAndConfirmBinned(Make("first.mp4")).Should().BeTrue();
        var second = Make("second.mp4");
        disposer.DisposeAndConfirmBinned(second).Should().BeFalse();

        megabytes = 10;

        disposer.WhyItStays(second).Should().Be(RecycleBinLimits.NoRoom);
        disposer.DisposeAndConfirmBinned(second).Should().BeTrue("asked again, it is weighed again");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheAppsDisposersShareOneRecord()
        => new RecycleBinOriginalDisposer().Room.Should()
            .BeSameAs(new RecycleBinOriginalDisposer().Room).And.BeSameAs(RecycleBinRoom.Shared);

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void WhenTheBinIsEmptiedNext_NothingIsKeptForRoom()
    {
        var disposer = WithABinOf(1);
        disposer.BinIsEmptiedNext = true;

        disposer.DisposeAndConfirmBinned(Make("a.mp4")).Should().BeTrue();
        disposer.DisposeAndConfirmBinned(Make("b.mp4")).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void ARunThatFitsGoesIntoTheBinAsBefore()
    {
        var disposer = WithABinOf(10);

        disposer.DisposeAndConfirmBinned(Make("a.mp4")).Should().BeTrue();
        disposer.DisposeAndConfirmBinned(Make("b.mp4")).Should().BeTrue();
    }

    // ---- The Bulk Cut screen -------------------------------------------------------------------------

    /// <summary>Has room for one file unless the bin is emptied next.</summary>
    private sealed class RoomForOne : IOriginalDisposer
    {
        private int _binned;

        public bool BinIsEmptiedNext { get; set; }

        public List<bool> ToldAtEachDisposal { get; } = new();

        public void DisposeOriginalBackup(string backupPath) => _ = DisposeAndConfirmBinned(backupPath);

        public bool DisposeAndConfirmBinned(string path)
        {
            ToldAtEachDisposal.Add(BinIsEmptiedNext);
            if (_binned > 0 && !BinIsEmptiedNext)
            {
                return false;
            }

            _binned++;
            File.Delete(path);
            return true;
        }

        public string? WhyItStays(string path) =>
            _binned > 0 && !BinIsEmptiedNext ? RecycleBinLimits.NoRoom : null;
    }

    private async Task<(BulkCutViewModel Vm, int Emptied)> RunBatchAsync(
        RoomForOne disposer, bool emptyBin, bool replace, BatchOutcome outcome = BatchOutcome.Completed)
    {
        var probe = new BulkFakeProbe();
        var engine = new FakeBulkTrimEngine();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), new FakeSettings(), engine,
            originalDisposer: disposer);
        var outputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "one.mp4", "two.mp4" })
        {
            var path = Make(name, 64);
            probe.SetUniform(path, TimeSpan.FromSeconds(60), 2);
            await vm.AddFilesAsync(new[] { path });
            vm.Items.Single(i => i.Path == path).IntroEnd.Requested = TimeSpan.FromSeconds(10);
            outputs[path] = replace ? path : Make("out-" + name, 64);
        }

        engine.ResultFactory = (items, _) => new BatchResult(
            outcome,
            items.Select(i =>
            {
                var binned = false;
                if (replace)
                {
                    // What the run does under Replace originals: the old file is the swap's backup, then disposed.
                    var backup = Make(Path.GetFileName(i.InputPath) + OriginalReplacer.BackupSuffix, 64);
                    binned = disposer.DisposeAndConfirmBinned(backup);
                }

                return new BulkTrimItemResult(i, ItemOutcome.Done, outputs[i.InputPath], null, Array.Empty<string>())
                { OriginalBinned = binned };
            }).ToList());

        var emptied = 0;
        vm.EmptyRecycleBinAction = () => emptied++;
        vm.ConfirmPermanentDeletion = () => true;
        vm.ConfirmReplaceOriginals = _ => true;
        vm.AutoDeleteOriginals = true;
        vm.AutoEmptyRecycleBin = emptyBin;
        vm.ReplaceOriginal = replace;

        await vm.RunBatchAsync();

        vm.BatchState.Should().Be(
            outcome == BatchOutcome.Completed ? BulkBatchState.Completed : BulkBatchState.CompletedWithFailures);
        return (vm, emptied);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task TheSweepNamesTheOriginalThatDidNotFit_AndEmptiesNothing()
    {
        var disposer = new RoomForOne();

        var (vm, emptied) = await RunBatchAsync(disposer, emptyBin: false, replace: false);

        vm.Operation.ResultSummary.Should().Contain(
            $"Sent 1 to the Recycle Bin. Not moved to the Recycle Bin, still on disk: two.mp4 ({RecycleBinLimits.NoRoom})");
        File.Exists(Path.Combine(_dir, "two.mp4")).Should().BeTrue();
        emptied.Should().Be(0);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task WithTheEmptyBinBoxTicked_TheSweepKeepsNothingForRoom()
    {
        var disposer = new RoomForOne();

        var (vm, emptied) = await RunBatchAsync(disposer, emptyBin: true, replace: false);

        disposer.ToldAtEachDisposal.Should().Equal(true, true);
        disposer.BinIsEmptiedNext.Should().BeFalse("a later press of the button is weighed again");
        File.Exists(Path.Combine(_dir, "two.mp4")).Should().BeFalse();
        emptied.Should().Be(1);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task UnderReplace_TheBackupThatDidNotFitStaysAndIsNamed()
    {
        var disposer = new RoomForOne();

        var (vm, emptied) = await RunBatchAsync(disposer, emptyBin: false, replace: true);

        vm.Operation.ResultSummary.Should().Contain(
            $"still beside the video: two.mp4{OriginalReplacer.BackupSuffix} ({RecycleBinLimits.NoRoom})");
        File.Exists(Path.Combine(_dir, "two.mp4" + OriginalReplacer.BackupSuffix)).Should().BeTrue();
        emptied.Should().Be(0);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task UnderReplaceWithTheEmptyBinBoxTicked_ACleanRunPutsTheKeptBackupInBeforeEmptying()
    {
        var disposer = new RoomForOne();

        var (vm, emptied) = await RunBatchAsync(disposer, emptyBin: true, replace: true);

        disposer.ToldAtEachDisposal.Should().Equal(false, false, true);
        (vm.Operation.ResultSummary ?? string.Empty).Should().NotContain("still beside the video")
            .And.NotContain("No longer there");
        File.Exists(Path.Combine(_dir, "two.mp4" + OriginalReplacer.BackupSuffix)).Should().BeFalse();
        emptied.Should().Be(1);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task UnderReplaceWithTheBoxTicked_ARunThatWasNotCleanKeepsTheBackup()
    {
        var disposer = new RoomForOne();

        var (_, emptied) = await RunBatchAsync(
            disposer, emptyBin: true, replace: true, BatchOutcome.CompletedWithFailures);

        disposer.ToldAtEachDisposal.Should().Equal(false, false);
        File.Exists(Path.Combine(_dir, "two.mp4" + OriginalReplacer.BackupSuffix)).Should().BeTrue();
        emptied.Should().Be(0);
    }

    /// <summary>A Run pressed while a row still scans ends on its own path (T-253), which must do the same.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void UnderReplaceWithTheBoxTicked_ARunThatWaitedForScansPutsTheKeptBackupInToo()
    {
        using var pump = BulkPumpContext.Install();
        var disposer = new RoomForOne();
        disposer.DisposeAndConfirmBinned(Make("already.mp4", 64)).Should().BeTrue("the room is taken");
        var probe = new BulkFakeProbe();
        var engine = new FakeBulkTrimEngine();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), new FakeSettings(), engine,
            originalDisposer: disposer);
        var path = Make("waited.mp4", 64);
        var backup = path + OriginalReplacer.BackupSuffix;
        probe.SetUniform(path, TimeSpan.FromSeconds(60), 6);
        probe.GateOnly(path);
        var add = vm.AddFilesAsync(new[] { path });
        pump.RunUntil(() => add.IsCompleted, BulkPumpContext.Deadline);
        vm.Items.Single().IntroEnd.Requested = TimeSpan.FromSeconds(13);
        pump.DrainToEmpty();
        engine.ResultFactory = (items, _) =>
        {
            var binned = disposer.DisposeAndConfirmBinned(Make("waited.mp4" + OriginalReplacer.BackupSuffix, 64));
            return new BatchResult(
                BatchOutcome.Completed,
                items.Select(i => new BulkTrimItemResult(i, ItemOutcome.Done, i.InputPath, null, Array.Empty<string>())
                { OriginalBinned = binned }).ToList());
        };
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

        File.Exists(backup).Should().BeFalse();
        emptied.Should().Be(1);
    }
}
