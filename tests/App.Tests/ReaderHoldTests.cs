using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Settings;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Profiles;
using VideoSplitJoiner.Core.Split;
using VideoSplitJoiner.Core.Waveform;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-205 — what the app reads on its own (hover and cut-point pictures, the waveform, a picture re-take) yields to a run: cut short
/// when it starts, asked again when it ends (SPEC-010 I88-I89, SPEC-011 I203).
/// </summary>
public sealed class ReaderHoldTests
{
    private const string PathA = @"C:\v\ep01.mp4";
    private const string PathB = @"C:\v\ep02.mp4";

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    // ---- The hold itself ----------------------------------------------------------------------------

    [Fact]
    public async Task ARead_IsCutShortByAHold_AndMadeAgainFromTheStartAfterIt()
    {
        var hold = new ReaderHold();
        var tokens = new List<CancellationToken>();
        var parked = new TaskCompletionSource();
        var read = hold.ReadAsync<string>(PathA, async ct =>
        {
            tokens.Add(ct);
            if (tokens.Count == 1)
            {
                parked.SetResult();
                await NeverAsync(ct);
            }

            return "picture";
        }, default);
        await parked.Task.WaitAsync(Bound);

        var run = hold.NewLease();
        hold.IsHeld.Should().BeFalse("a lease holds nothing until it is taken");
        run.Take([]);

        tokens[0].IsCancellationRequested.Should().BeTrue("the process is killed, not left to finish");
        hold.IsHeld.Should().BeTrue();
        read.IsCompleted.Should().BeFalse();
        tokens.Should().HaveCount(1, "nothing reads while the run holds");

        run.Dispose();
        (await read.WaitAsync(Bound)).Should().Be("picture");
        tokens.Should().HaveCount(2);
    }

    [Fact]
    public async Task AServiceThatAnswersACancelledReadWithNull_IsAskedAgainToo()
    {
        var hold = new ReaderHold();
        var calls = 0;
        var parked = new TaskCompletionSource();
        var read = hold.ReadAsync(PathA, async ct =>
        {
            if (++calls == 1)
            {
                parked.SetResult();
                await NeverAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return null;
            }

            return "picture";
        }, default);
        await parked.Task.WaitAsync(Bound);

        using (var run = hold.NewLease())
        {
            run.Take([]);
        }

        (await read.WaitAsync(Bound)).Should().Be("picture");
    }

    [Fact]
    public async Task ARealNull_IsAnAnswer_AndIsNotAskedAgain()
    {
        var calls = 0;
        var result = await new ReaderHold().ReadAsync<string>(PathA, _ =>
        {
            calls++;
            return Task.FromResult<string?>(null);
        }, default);

        result.Should().BeNull();
        calls.Should().Be(1);
    }

    [Fact]
    public async Task ACancelledRequest_LeavesTheWait_AndNeverReads()
    {
        var hold = new ReaderHold();
        using var run = hold.NewLease();
        run.Take([]);
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var read = hold.ReadAsync(PathA, _ => Task.FromResult<string?>($"{++calls}"), cts.Token);

        await cts.CancelAsync();

        await FluentActions.Awaiting(() => read.WaitAsync(Bound)).Should().ThrowAsync<OperationCanceledException>();
        calls.Should().Be(0);
    }

    [Fact]
    public async Task ARunThatEnds_LeavesTheHoldOfOneThatStartedMeanwhile()
    {
        var hold = new ReaderHold();
        var (first, second) = (hold.NewLease(), hold.NewLease());
        first.Take([]);
        first.Take([]);
        second.Take([]);
        var read = hold.ReadAsync(PathA, _ => Task.FromResult<string?>("picture"), default);

        first.Dispose();
        first.Dispose();
        hold.IsHeld.Should().BeTrue();
        read.IsCompleted.Should().BeFalse();

        second.Dispose();
        (await read.WaitAsync(Bound)).Should().Be("picture");
    }

    [Fact]
    public async Task AFileTheRunReplaced_IsNotRead()
    {
        var file = Path.GetTempFileName();
        try
        {
            var hold = new ReaderHold();
            var run = hold.NewLease();
            run.Take([]);
            var calls = 0;
            var read = hold.ReadAsync(file, _ => Task.FromResult<string?>($"{++calls}"), default);

            await File.WriteAllTextAsync(file, "the trimmed version");
            run.Dispose();

            (await read.WaitAsync(Bound)).Should().BeNull("the same time in another video is another picture");
            calls.Should().Be(0);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task AFileReplacedWhileTheCancelledReadWasStillEnding_IsNotReadAgain()
    {
        var file = Path.GetTempFileName();
        try
        {
            var hold = new ReaderHold();
            var (parked, unwound, calls) = (new TaskCompletionSource(), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), 0);
            var read = hold.ReadAsync<string>(file, async _ =>
            {
                calls++;
                parked.TrySetResult();
                await unwound.Task;
                return null;
            }, default);
            await parked.Task.WaitAsync(Bound);

            using (var run = hold.NewLease())
            {
                run.Take([file]);
                await File.WriteAllTextAsync(file, "the trimmed version");
            }

            unwound.SetResult();
            (await read.WaitAsync(Bound)).Should().BeNull();
            calls.Should().Be(1);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task APictureAskedForAfterTheRunHadReplacedItsFile_IsNotTakenEither()
    {
        var file = Path.GetTempFileName();
        try
        {
            var hold = new ReaderHold();
            var run = hold.NewLease();
            run.Take([file]);
            await File.WriteAllTextAsync(file, "the trimmed version");
            var calls = 0;
            var read = hold.ReadAsync(file, _ => Task.FromResult<string?>($"{++calls}"), default);

            run.Dispose();

            (await read.WaitAsync(Bound)).Should().BeNull();
            (await hold.ReadAsync(file, _ => Task.FromResult<string?>("new"), default)).Should().Be("new", "after the run it is a file like any other");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task ADelete_WaitsUntilTheReadersHaveLetGo_ButNotForever()
    {
        var hold = new ReaderHold();
        var (parked, ended) = (new TaskCompletionSource(), false);
        var read = hold.ReadAsync<string>(PathA, async ct =>
        {
            parked.TrySetResult();
            await NeverAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await Task.Delay(100, CancellationToken.None).ConfigureAwait(false); // the process takes a moment to end
            ended = true;
            return null;
        }, default);
        await parked.Task.WaitAsync(Bound);

        using (var delete = hold.NewLease())
        {
            await Task.Run(delete.TakeAndLetGo).WaitAsync(Bound);
            ended.Should().BeTrue();
        }

        var stuck = new TaskCompletionSource<string?>();
        _ = new ReaderHold().ReadAsync(PathA, _ => stuck.Task, default);
        var other = new ReaderHold();
        _ = other.ReadAsync(PathA, _ => stuck.Task, default);
        using var second = other.NewLease();
        await Task.Run(second.TakeAndLetGo).WaitAsync(Bound);
        read.IsCompleted.Should().BeFalse("it is asked again once the delete is over, and parks again");
    }

    // ---- Split --------------------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public async Task Split_PausesThePreviewWhereItIs_AndHoldsItsReaders_UntilTheRunEnds()
    {
        var rig = await LoadSplitAsync();
        rig.Waves.Calls.Should().Be(1, "precondition: the waveform is being extracted");
        rig.Player.MakeReady(TimeSpan.FromSeconds(60));
        rig.Player.MovePlayheadTo(TimeSpan.FromSeconds(12));
        rig.Vm.Player.PlayPause();
        rig.Player.IsPlaying.Should().BeTrue("precondition");

        var run = rig.Vm.RunSplitAsync();

        run.IsCompleted.Should().BeFalse("precondition: the split is running");
        rig.Player.IsPlaying.Should().BeFalse();
        rig.Vm.Player.IsPlaying.Should().BeFalse();
        rig.Player.Position.Should().Be(TimeSpan.FromSeconds(12), "the playhead is where the next cut goes");
        rig.Waves.Tokens[0].IsCancellationRequested.Should().BeTrue();

        rig.Vm.Player.Thumbnail.UpdateHover(TimeSpan.FromSeconds(30), 10);
        await Task.Delay(ThumbnailPreviewViewModel.DefaultDebounce * 3);
        rig.Thumbs.Requests.Should().BeEmpty("a hover reads nothing during the split");
        rig.Waves.Calls.Should().Be(1);

        rig.EndRun.SetResult();
        await run.WaitAsync(Bound);

        await rig.Thumbs.WhenCallCountReaches(1).WaitAsync(Bound);
        await rig.Waves.Second.Task.WaitAsync(Bound);
        rig.Player.IsPlaying.Should().BeFalse("the user starts it again, or not");
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public async Task Split_APausedPreview_IsLeftPaused()
    {
        var rig = await LoadSplitAsync();
        rig.Player.MakeReady(TimeSpan.FromSeconds(60));

        var run = rig.Vm.RunSplitAsync();

        rig.Player.IsPlaying.Should().BeFalse();
        rig.EndRun.SetResult();
        await run.WaitAsync(Bound);
    }

    [Trait("serves-spec", "SPEC-010")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheWaveform_WaitsForTheKeyframeIndex_HoweverItEnds(bool fails)
    {
        var probe = new SplitProbe { Scan = new TaskCompletionSource<IReadOnlyList<TimeSpan>>() };
        var waves = new ParkedWaveforms();
        var vm = new SplitViewModel(probe, new GatedSplit(new TaskCompletionSource()), waveforms: waves);

        await vm.LoadAsync(PathA);
        vm.Waveform.IsLoading.Should().BeTrue("the band says it is coming");
        waves.Calls.Should().Be(0, "the scan that cuts need has the disk first");

        if (fails)
        {
            probe.Scan.SetException(new IOException("gone"));
        }
        else
        {
            probe.Scan.SetResult(new[] { TimeSpan.Zero });
        }

        await waves.First.Task.WaitAsync(Bound);
    }

    [Trait("serves-spec", "SPEC-010")]
    [Fact]
    public async Task AClearBeforeTheIndexEnds_NeverReadsTheWaveform()
    {
        var probe = new SplitProbe { Scan = new TaskCompletionSource<IReadOnlyList<TimeSpan>>() };
        var waves = new ParkedWaveforms();
        var vm = new SplitViewModel(probe, new GatedSplit(new TaskCompletionSource()), waveforms: waves);
        await vm.LoadAsync(PathA);

        vm.Clear();
        probe.Scan.SetResult(new[] { TimeSpan.Zero });

        await Task.Delay(50);
        waves.Calls.Should().Be(0);
        vm.Waveform.IsLoading.Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-010")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Split_NothingReadsTheOriginal_WhileItIsDeleted(bool automatically)
    {
        var folder = Directory.CreateTempSubdirectory("vsj-t205-").FullName;
        try
        {
            var (source, part) = (Path.Combine(folder, "a.mp4"), Path.Combine(folder, "a_part001.mp4"));
            File.WriteAllText(source, "source");
            File.WriteAllText(part, "part");
            var (readers, held) = (new ReaderHold(), new List<bool>());
            var end = new TaskCompletionSource();
            var engine = new GatedSplit(end) { Result = new SplitResult([new SplitSegment(part, TimeSpan.Zero, TimeSpan.FromSeconds(60), TimeSpan.Zero, TimeSpan.Zero)], []) };
            var vm = new SplitViewModel(
                new SplitProbe(), engine, settings: new FakeSettings(), waveforms: new ParkedWaveforms(),
                originalDisposer: new SeenDisposer(() => held.Add(readers.IsHeld)), readers: readers)
            {
                ConfirmDeleteOriginal = (_, _) => true,
                AutoDeleteSource = automatically,
            };
            await vm.LoadAsync(source);
            vm.AddMarker(TimeSpan.FromSeconds(20));
            var run = vm.RunSplitAsync();
            end.SetResult();
            await run.WaitAsync(Bound);
            if (!automatically)
            {
                readers.IsHeld.Should().BeFalse("precondition: the run is over");
                vm.DeleteOriginal();
            }

            held.Should().Equal(true);
            readers.IsHeld.Should().BeFalse();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ---- Bulk Cut -----------------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task Bulk_ARowPictureInFlight_IsCutShort_AndTakenAfterTheBatch_AtTheCutAsItIsThen()
    {
        var rig = await BulkAsync();
        rig.Thumbs.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Row.IntroEnd.Requested = TimeSpan.FromSeconds(20);
        await rig.Thumbs.WhenConcurrentReaches(1).WaitAsync(Bound);
        var before = rig.Thumbs.GetThumbnailCallCount;

        var run = rig.Vm.RunBatchAsync();
        run.IsCompleted.Should().BeFalse("precondition: the batch is running");
        await UntilAsync(() => rig.Thumbs.CurrentConcurrent == 0);
        rig.Row.IntroEnd.Requested = TimeSpan.FromSeconds(40);
        rig.Vm.Player.Thumbnail.SetInput(PathA, TimeSpan.FromSeconds(100));
        rig.Vm.Player.Thumbnail.UpdateHover(TimeSpan.FromSeconds(30), 10);
        await Task.Delay(ThumbnailPreviewViewModel.DefaultDebounce * 3);
        rig.Thumbs.GetThumbnailCallCount.Should().Be(before, "no picture is read during the batch");

        rig.Thumbs.Gate = null;
        rig.Engine.RunGate!.SetResult();
        await run.WaitAsync(Bound);

        await rig.Thumbs.WhenCallCountReaches(before + 2).WaitAsync(Bound);
        rig.Thumbs.ExactRequests[^1].Time.Should().Be(TimeSpan.FromSeconds(40));
        rig.Thumbs.ExactRequests.Skip(before).Should().ContainSingle("the cut it was moved away from is not asked for");
        rig.Thumbs.BucketedRequests.Should().ContainSingle();
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task Bulk_APictureReTake_WaitsForTheBatch()
    {
        var rig = await BulkAsync();
        rig.Vm.SelectedItem = rig.Row;
        var run = rig.Vm.RunBatchAsync();
        run.IsCompleted.Should().BeFalse("precondition: the batch is running");
        var before = rig.Thumbs.GetThumbnailCallCount;

        rig.Vm.SelectedProfile = rig.Vm.Profiles.Single();
        rig.Vm.ApplyProfileToSelected();
        rig.Vm.PendingPictureRefresh.IsCompleted.Should().BeFalse("precondition: the profile's picture file is missing, so it is re-taken");
        rig.Thumbs.Requests.Skip(before).Should().NotContain(r => r.Width == 640);

        rig.Engine.RunGate!.SetResult();
        await run.WaitAsync(Bound);
        await rig.Vm.PendingPictureRefresh.WaitAsync(Bound);
        rig.Thumbs.Requests.Skip(before).Should().ContainSingle(r => r.Width == 640);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task Bulk_ARunThatWaitsForScans_LeavesThePicturesFree_UntilItsBatchStarts()
    {
        var rig = await BulkAsync();
        rig.Probe.SetUniform(PathB, TimeSpan.FromSeconds(100), 2);
        rig.Probe.GateOnly(PathB);
        await rig.Vm.AddFilesAsync(new[] { PathB });
        rig.Vm.Items[1].IntroEnd.Requested = TimeSpan.FromSeconds(10);

        var run = rig.Vm.RunBatchAsync();
        rig.Vm.BatchState.Should().Be(BulkBatchState.WaitingForScans, "precondition");
        var before = rig.Thumbs.GetThumbnailCallCount;
        rig.Row.IntroEnd.Requested = TimeSpan.FromSeconds(50);
        await rig.Thumbs.WhenCallCountReaches(before + 1).WaitAsync(Bound);

        rig.Probe.ReleaseScan(PathB);
        await UntilAsync(() => rig.Engine.CallCount == 1);
        before = rig.Thumbs.GetThumbnailCallCount;
        rig.Row.IntroEnd.Requested = TimeSpan.FromSeconds(60);
        await Task.Delay(50);
        rig.Thumbs.Requests.Skip(before).Should().NotContain(r => r.InputPath == PathA);

        rig.Engine.RunGate!.SetResult();
        await run.WaitAsync(Bound);
        await UntilAsync(() => rig.Thumbs.ExactRequests.ToArray().Any(r => r.InputPath == PathA && r.Time == TimeSpan.FromSeconds(60)));
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task Bulk_ARunThatFails_LetsThePicturesGo()
    {
        var rig = await BulkAsync();
        rig.Engine.RunGate = null;
        rig.Engine.ResultFactory = (_, _) => throw new InvalidOperationException("no ledger");

        await rig.Vm.RunBatchAsync();
        var before = rig.Thumbs.GetThumbnailCallCount;
        rig.Row.IntroEnd.Requested = TimeSpan.FromSeconds(44);

        await rig.Thumbs.WhenCallCountReaches(before + 1).WaitAsync(Bound);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Bulk_NothingReadsTheOriginals_WhileTheyAreDeleted(bool automatically)
    {
        var folder = Directory.CreateTempSubdirectory("vsj-t205-").FullName;
        try
        {
            var source = Path.Combine(folder, "a.mp4");
            File.WriteAllText(source, "source");
            var (readers, held) = (new ReaderHold(), new List<bool>());
            var engine = new FakeBulkTrimEngine
            {
                ResultFactory = (items, _) =>
                {
                    File.WriteAllText(items[0].DesiredOutputPath, "trimmed");
                    return FakeBulkTrimEngine.AllDone(items);
                },
            };
            var probe = new BulkFakeProbe();
            probe.SetUniform(source, TimeSpan.FromSeconds(100), 2);
            var vm = new BulkCutViewModel(
                probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), new FakeSettings(), engine,
                originalDisposer: new SeenDisposer(() => held.Add(readers.IsHeld)), readers: readers)
            {
                ConfirmDeleteOriginals = (_, _) => true,
                AutoDeleteOriginals = automatically,
            };
            await vm.AddFilesAsync(new[] { source });
            vm.Items.Single().IntroEnd.Requested = TimeSpan.FromSeconds(30);

            await vm.RunBatchAsync();
            if (!automatically)
            {
                readers.IsHeld.Should().BeFalse("precondition: the batch is over");
                vm.DeleteOriginals();
            }

            held.Should().NotBeEmpty().And.OnlyContain(h => h);
            readers.IsHeld.Should().BeFalse();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ---- Every hover bar, every screen ----------------------------------------------------------------

    // On the source, as KeyframeStoreWiringTests does for the same root: building the real MainViewModel builds the FFME player.
    [Fact]
    public void TheAppGivesItsThreeScreens_OneHold_AndItsProbeTheTurnsAtADisk()
    {
        var text = File.ReadAllText(RepoPaths.Source("src", "App", "ViewModels", "MainViewModel.cs"));

        text.Should().Contain("WholeFileTurns = new DiskTurns(SpinningDisk.NumberOf)");
        System.Text.RegularExpressions.Regex.Matches(text, @"new ReaderHold\(\)").Should().ContainSingle();
        System.Text.RegularExpressions.Regex.Matches(text, @"readers: readers\)").Should().HaveCount(2);
        text.Should().Contain("new JoinViewModel(joinEngine, probe, settings, readers)");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task Bulk_TheHoverOfARowsOwnBar_WaitsForTheBatchToo()
    {
        var rig = await BulkAsync();
        var bar = new ThumbnailPreviewViewModel(rig.Vm.Thumbnails, rig.Vm.Readers); // what BulkRowScrubView.AttachPreview makes
        bar.SetInput(PathA, TimeSpan.FromSeconds(100));
        var run = rig.Vm.RunBatchAsync();

        bar.UpdateHover(TimeSpan.FromSeconds(30), 10);
        await Task.Delay(ThumbnailPreviewViewModel.DefaultDebounce * 3);
        rig.Thumbs.BucketedRequests.Should().BeEmpty();

        rig.Engine.RunGate!.SetResult();
        await run.WaitAsync(Bound);
        await UntilAsync(() => rig.Thumbs.BucketedRequests.Count == 1);
        File.ReadAllText(RepoPaths.Source("src", "App", "Views", "BulkRowScrubView.xaml.cs"))
            .Should().Contain("new ThumbnailPreviewViewModel(screen.Thumbnails, screen.Readers)");
    }

    // ---- Rigs ---------------------------------------------------------------------------------------

    private static Task NeverAsync(CancellationToken ct) => Task.Delay(Timeout.Infinite, ct);

    private static async Task UntilAsync(Func<bool> done)
    {
        for (var i = 0; !done(); i++)
        {
            i.Should().BeLessThan(1000, "the condition comes within ten seconds");
            await Task.Delay(10);
        }
    }

    private sealed record SplitRig(SplitViewModel Vm, SnapPlayer Player, FakeThumbnailService Thumbs, ParkedWaveforms Waves, TaskCompletionSource EndRun);

    private static async Task<SplitRig> LoadSplitAsync()
    {
        var (player, thumbs, waves, end) = (new SnapPlayer(), new FakeThumbnailService(), new ParkedWaveforms(), new TaskCompletionSource());
        var vm = new SplitViewModel(new SplitProbe(), new GatedSplit(end), player, settings: new FakeSettings(), thumbnails: thumbs, waveforms: waves);
        await vm.LoadAsync(PathA);
        vm.AddMarker(TimeSpan.FromSeconds(20));
        return new SplitRig(vm, player, thumbs, waves, end);
    }

    private sealed record BulkRig(BulkCutViewModel Vm, BulkItemViewModel Row, BulkFakeProbe Probe, FakeThumbnailService Thumbs, FakeBulkTrimEngine Engine);

    private static async Task<BulkRig> BulkAsync()
    {
        var (probe, thumbs, settings) = (new BulkFakeProbe(), new FakeThumbnailService(), new FakeSettings());
        var engine = new FakeBulkTrimEngine { RunGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        settings.SaveProfile(new CutProfile("Series", TimeSpan.FromSeconds(11), null, @"C:\v\no-such-picture.png"));
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), thumbs, settings, engine, new SnapPlayer(),
            thumbnailStore: new ProfileThumbnailStore(Path.Combine(Path.GetTempPath(), "vsj-t205-" + Guid.NewGuid().ToString("N"))),
            thumbnailDelay: (_, _) => Task.CompletedTask, selectionOpenDelay: (_, _) => Task.CompletedTask);
        probe.SetUniform(PathA, TimeSpan.FromSeconds(100), 2);
        await vm.AddFilesAsync(new[] { PathA });
        var row = vm.Items.Single();
        row.IntroEnd.Requested = TimeSpan.FromSeconds(30);
        return new BulkRig(vm, row, probe, thumbs, engine);
    }

    private sealed class SplitProbe : IMediaProbe
    {
        public TaskCompletionSource<IReadOnlyList<TimeSpan>>? Scan { get; init; }

        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) => Task.FromResult(ProbeResult.Success(
            new MediaInfo(TimeSpan.FromSeconds(60), "mp4", Array.Empty<StreamInfo>(), Array.Empty<StreamInfo>())));

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) =>
            Scan?.Task ?? Task.FromResult<IReadOnlyList<TimeSpan>>(Enumerable.Range(0, 61).Select(i => TimeSpan.FromSeconds(i)).ToArray());

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) => new(requested, TimeSpan.Zero);

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => TimeSpan.FromSeconds(1);
    }

    /// <summary>Bins for real, and tells when.</summary>
    private sealed class SeenDisposer(Action seen) : IOriginalDisposer
    {
        public void DisposeOriginalBackup(string path)
        {
            seen();
            File.Delete(path);
        }
    }

    private sealed class GatedSplit(TaskCompletionSource end) : ISplitEngine
    {
        public SplitResult Result { get; init; } = new(Array.Empty<SplitSegment>(), Array.Empty<string>());

        public async Task<SplitResult> SplitAsync(
            SplitRequest req, IProgress<double>? progress = null, CancellationToken ct = default,
            IProgress<VideoSplitJoiner.Core.Ffmpeg.OperationStatus>? status = null, IProgress<PartProgress>? partProgress = null)
        {
            await end.Task;
            return Result;
        }
    }

    /// <summary>Parks the first extraction until its token is cancelled, as ffmpeg runs until it is killed; answers the next ones.</summary>
    private sealed class ParkedWaveforms : IWaveformService
    {
        public List<CancellationToken> Tokens { get; } = new();

        public int Calls => Tokens.Count;

        public TaskCompletionSource First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Second { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<float[]?> GetPeaksAsync(string inputPath, int buckets, CancellationToken ct)
        {
            Tokens.Add(ct);
            if (Calls == 1)
            {
                First.SetResult();
                await NeverAsync(ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                return null;
            }

            Second.TrySetResult();
            return new[] { 1f };
        }

        public void Clear(string inputPath)
        {
        }

        public void ClearAll()
        {
        }
    }
}
