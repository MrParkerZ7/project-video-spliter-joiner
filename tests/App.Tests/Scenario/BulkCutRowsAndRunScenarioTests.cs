using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Media;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.App.Tests.Scenario;

/// <summary>
/// G-060 / T-262 - the Bulk Cut rows-and-run rules (SPEC-011 I1-I46) that nothing proved at the scenario layer, through the
/// real <see cref="BulkCutViewModel"/>, <see cref="BulkItemViewModel"/> and <see cref="CutMarkerViewModel"/> with their real
/// snapping. Only the media probe, the batch engine, the frame grab, the media player and the settings are faked, with the
/// doubles the existing Bulk tests already use (<see cref="BulkFakeProbe"/>, <see cref="FakeBulkTrimEngine"/>,
/// <see cref="ThrowingFakeSplitEngine"/>, <see cref="FakeThumbnailService"/>, <see cref="FakeSettings"/>, <see cref="SnapPlayer"/>).
///
/// <para>One test per case line of the ticket; each carries <c>[Trait("case", id)]</c> and <c>[Trait("serves-spec",
/// "SPEC-011")]</c>, and its method name starts with the case id (<c>-</c> as <c>_</c>). Every test builds its own view model
/// over its own fakes: nothing is shared between tests and none depends on run order.</para>
///
/// <para>No test reads a clock and nothing sleeps (a run goes through <c>OperationViewModel</c>, whose own stopwatch feeds the time-left estimate, which no case
/// here asserts): the two debounce seams (the thumbnail grab and the selection open) are
/// injected immediate, a held keyframe scan is a gate the test releases, and every wait is on the work itself
/// (<c>CurrentScanTask</c>), never on a timer. The one wall-clock value is the 30 s deadlock guard of the Clear case, which
/// a healthy run never reaches. A case that observes a row mid-run does it inside the engine's own seam; none here needs to.
/// Temp files exist only for the one case that reads a size (R45-S2), under a folder named for its case id and deleted in
/// <see cref="Dispose"/>.</para>
/// </summary>
public sealed class BulkCutRowsAndRunScenarioTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    private readonly List<string> _dirs = new();

    public void Dispose()
    {
        foreach (var dir in _dirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
            try { Directory.Delete(Path.GetDirectoryName(dir)!); } catch { /* best-effort: only when empty */ }
        }
    }

    // ---- doubles not in BulkTestFakes.cs ---------------------------------------------------------

    /// <summary>Records Open(path) / Unload / Stop / Play / Pause / Seek in call order (copied from <c>BulkCutViewModelPreviewTests</c>).</summary>
    private sealed class RecordingMediaPlayer : IMediaPlayer
    {
        public List<string> Calls { get; } = new();

        public List<string> Opened { get; } = new();

        public TimeSpan Position { get; set; }

        public TimeSpan? Duration { get; private set; }

        public bool IsPlaying { get; private set; }

        public double Volume { get; set; } = 1.0;

        public bool IsMuted { get; set; }

        public double SpeedRatio { get; set; } = 1.0;

        public void Open(string path)
        {
            Calls.Add("Open");
            Opened.Add(path);
            IsPlaying = false;
            Duration = null;
        }

        public void Play()
        {
            Calls.Add("Play");
            IsPlaying = true;
        }

        public void Pause()
        {
            Calls.Add("Pause");
            IsPlaying = false;
        }

        public void Stop()
        {
            Calls.Add("Stop");
            IsPlaying = false;
            Position = TimeSpan.Zero;
        }

        public void Seek(TimeSpan t)
        {
            Calls.Add("Seek");
            Position = t;
        }

        public void Unload()
        {
            Calls.Add("Unload");
            Duration = null;
            IsPlaying = false;
            Position = TimeSpan.Zero;
        }

        public void StepFrame(int direction) => Calls.Add("StepFrame");

#pragma warning disable CS0067 // Raised by the real player; the recorder never fires them.
        public event EventHandler? PositionChanged;

        public event EventHandler? Seeked;

        public event EventHandler? DurationAvailable;

        public event EventHandler? Ended;

        public event EventHandler<string>? Failed;
#pragma warning restore CS0067
    }

    /// <summary>
    /// A probe that wraps a <see cref="BulkFakeProbe"/>, delegates every member to it, and throws from <see cref="ProbeAsync"/>
    /// for one path - the shape of <c>BulkSpecGapTests.ThrowingKeyframeProbe</c>, which throws from the keyframe scan instead.
    /// </summary>
    private sealed class ProbeAsyncThrowingProbe : IMediaProbe
    {
        private readonly BulkFakeProbe _inner;
        private readonly string _badPath;

        public ProbeAsyncThrowingProbe(BulkFakeProbe inner, string badPath)
        {
            _inner = inner;
            _badPath = badPath;
        }

        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) =>
            string.Equals(path, _badPath, StringComparison.OrdinalIgnoreCase)
                ? throw new IOException("device not ready")
                : _inner.ProbeAsync(path, ct);

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) =>
            _inner.GetKeyframesAsync(path, ct);

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) =>
            _inner.SnapToNearestKeyframe(keyframes, requested);

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => _inner.AverageGop(keyframes);
    }

    // ---- helpers ----------------------------------------------------------------------------------

    private sealed class Rig
    {
        public Rig(
            BulkCutViewModel vm, BulkFakeProbe probe, FakeSettings settings, FakeBulkTrimEngine engine,
            IMediaPlayer player, ThrowingFakeSplitEngine split)
        {
            Vm = vm;
            Probe = probe;
            Settings = settings;
            Engine = engine;
            Player = player;
            Split = split;
        }

        public BulkCutViewModel Vm { get; }

        public BulkFakeProbe Probe { get; }

        public FakeSettings Settings { get; }

        public FakeBulkTrimEngine Engine { get; }

        public IMediaPlayer Player { get; }

        public ThrowingFakeSplitEngine Split { get; }

        /// <summary>The recording player (the rigs that did not name another player).</summary>
        public RecordingMediaPlayer Recorder => (RecordingMediaPlayer)Player;
    }

    /// <summary>
    /// The view model of every case, built as the ticket's design says: the fakes above, both debounce seams immediate, no
    /// original disposer. <paramref name="vmProbe"/> replaces the probe the view model sees (the wrapper of R2-F1); the
    /// <see cref="Rig.Probe"/> stays the scripted <see cref="BulkFakeProbe"/> behind it.
    /// </summary>
    private static Rig Build(IMediaProbe? vmProbe = null, IMediaPlayer? player = null)
    {
        var probe = new BulkFakeProbe();
        var split = new ThrowingFakeSplitEngine();
        var settings = new FakeSettings();
        var engine = new FakeBulkTrimEngine();
        var thePlayer = player ?? new RecordingMediaPlayer();
        var vm = new BulkCutViewModel(
            vmProbe ?? probe,
            split,
            new FakeThumbnailService(),
            settings,
            engine,
            thePlayer,
            thumbnailDebounce: TimeSpan.Zero,
            thumbnailDelay: (_, _) => Task.CompletedTask,
            selectionOpenDebounce: TimeSpan.Zero,
            selectionOpenDelay: (_, _) => Task.CompletedTask);
        return new Rig(vm, probe, settings, engine, thePlayer, split);
    }

    private static TimeSpan Sec(double seconds) => TimeSpan.FromSeconds(seconds);

    private static string P(string name) => $@"C:\v\{name}.mp4";

    private static void Seed(Rig r, string path, double seconds = 60, double step = 2) =>
        r.Probe.SetUniform(path, Sec(seconds), step);

    /// <summary><c>row X (Ds, Gs grid)</c> of the ticket: seed the probe, add the file, take its row and await its scan.</summary>
    private static async Task<BulkItemViewModel> RowAsync(Rig r, string path, double seconds = 60, double step = 2)
    {
        Seed(r, path, seconds, step);
        await r.Vm.AddFilesAsync(new[] { path });
        var row = r.Vm.Items.Single(i => i.Path == path);
        await row.CurrentScanTask;
        return row;
    }

    /// <summary>The ticket's <c>run</c>; the split engine must stay uncalled by it (the batch is the bulk engine's).</summary>
    private static async Task RunAsync(Rig r)
    {
        await r.Vm.RunBatchAsync();
        r.Split.WasCalled.Should().BeFalse("the batch is delegated to the bulk engine, never to the split engine");
    }

    private static BatchResult Ledger(BatchOutcome outcome, params BulkTrimItemResult[] rows) => new(outcome, rows);

    private string TempDirFor(string caseId)
    {
        var dir = Path.Combine(Path.GetTempPath(), "SC_bulk_cut", caseId);
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }

        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    // ---- SPEC-011 I1: one row per normalised path ------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R1-S1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R1_S1_ASourceAddedAgainUnderAnotherSpelling_YieldsNoSecondRow()
    {
        var r = Build();
        Seed(r, @"C:\v\Ep.MP4");

        await r.Vm.AddFilesAsync(new[] { @"C:\v\Ep.MP4" });
        await r.Vm.AddFilesAsync(new[] { @"c:\V\ep.mp4" });

        r.Vm.Items.Should().ContainSingle();
        r.Vm.Items[0].Path.Should().Be(@"C:\v\Ep.MP4", "the first spelling stays");
        r.Probe.GetKeyframesCallCount.Should().Be(1, "the second spelling was never probed or scanned");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R1-S2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R1_S2_ThreeSpellingsOfOneFileInOneCall_YieldOneRow()
    {
        var r = Build();
        Seed(r, @"C:\v\a.mp4");

        await r.Vm.AddFilesAsync(new[] { @"C:\v\a.mp4", @"C:\v\sub\..\a.mp4", @"C:\v\.\a.mp4" });

        r.Vm.Items.Should().ContainSingle("the three spellings normalise by Path.GetFullPath to one source");
        r.Vm.Items[0].Path.Should().Be(@"C:\v\a.mp4");
    }

    // ---- SPEC-011 I2: a row that cannot be probed ------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R2-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R2_F1_AProbeThatThrows_MarksTheRowLoadFailed_AndTheAddCompletes()
    {
        var inner = new BulkFakeProbe();
        var r = Build(vmProbe: new ProbeAsyncThrowingProbe(inner, @"C:\v\bad.mp4"));

        Func<Task> add = () => r.Vm.AddFilesAsync(new[] { @"C:\v\bad.mp4" });
        await add.Should().NotThrowAsync("a probe that throws is a load failure, never an unhandled error");

        var row = r.Vm.Items.Should().ContainSingle().Which;
        row.RowState.Should().Be(RowState.LoadFailed);
        row.IsEnabled.Should().BeFalse();
        row.IsCheckedByUser.Should().BeTrue("the exclusion never writes the user's tick");
        row.ExclusionReason.Should().Be("can't read this file");
        inner.GetKeyframesCallCount.Should().Be(0, "a file that cannot be probed is never scanned");
    }

    // ---- SPEC-011 I3: at most three scans at a time ----------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R3-B1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R3_B1_TheScanBoundIsOneGateSharedAcrossTwoAdds()
    {
        var r = Build();
        r.Probe.GateEverything = true;
        foreach (var name in new[] { "e0", "e1", "e2", "e3" })
        {
            Seed(r, P(name));
        }

        await r.Vm.AddFilesAsync(new[] { P("e0"), P("e1") });
        await r.Vm.AddFilesAsync(new[] { P("e2"), P("e3") });

        r.Probe.PeakScans.Should().Be(3, "one gate of three is shared by the rows of both calls");

        r.Probe.ReleaseScans();
        await Task.WhenAll(r.Vm.Items.Select(i => i.CurrentScanTask));

        r.Probe.PeakScans.Should().Be(3);
        r.Vm.Items.Should().HaveCount(4).And.OnlyContain(i => i.KeyframesReady);
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R3-B2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R3_B2_ExactlyThreeRows_AllScanAtOnce_WithNoneWaiting()
    {
        var r = Build();
        r.Probe.GateEverything = true;
        foreach (var name in new[] { "e0", "e1", "e2" })
        {
            Seed(r, P(name));
        }

        await r.Vm.AddFilesAsync(new[] { P("e0"), P("e1"), P("e2") });

        r.Probe.CurrentScans.Should().Be(3, "three rows sit exactly at the bound, so none waits for a slot");
        r.Probe.PeakScans.Should().Be(3);

        r.Probe.ReleaseScans();
        await Task.WhenAll(r.Vm.Items.Select(i => i.CurrentScanTask));

        r.Vm.Items.Should().HaveCount(3).And.OnlyContain(i => i.KeyframesReady);
    }

    // ---- SPEC-011 I4: the first add selects the first row ----------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R4-S1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R4_S1_AnAddWithASelectionAlreadyMade_SelectsAndOpensNothing()
    {
        var r = Build();
        Seed(r, P("a"));
        Seed(r, P("b"));
        Seed(r, P("c"));
        await r.Vm.AddFilesAsync(new[] { P("a"), P("b") });
        var b = r.Vm.Items.Single(i => i.Path == P("b"));
        r.Vm.SelectedItem.Should().BeSameAs(r.Vm.Items[0], "precondition: the first add auto-selected the first row");
        r.Vm.SelectedItem = b;
        var openedBefore = r.Recorder.Opened.Count;

        await r.Vm.AddFilesAsync(new[] { P("c") });

        r.Vm.SelectedItem.Should().BeSameAs(b, "a selection already exists, so the add keeps it");
        r.Recorder.Opened.Count.Should().Be(openedBefore, "the add opened nothing in the shared player");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R4-T1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R4_T1_AfterClear_TheNextAddSelectsItsFirstRowAgain()
    {
        var r = Build();
        Seed(r, P("a"));
        Seed(r, P("c"));
        await r.Vm.AddFilesAsync(new[] { P("a") });
        r.Vm.Clear();
        r.Vm.SelectedItem.Should().BeNull("precondition: Clear dropped the selection");

        await r.Vm.AddFilesAsync(new[] { P("c") });

        var c = r.Vm.Items.Should().ContainSingle().Which;
        r.Vm.SelectedItem.Should().BeSameAs(c);
        r.Recorder.Opened[^1].Should().Be(P("c"));
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R4-OS1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R4_OS1_AFirstRowThatFailedToProbe_IsStillSelectedAndOpened()
    {
        var r = Build();
        r.Probe.FailProbePaths.Add(P("bad"));
        Seed(r, P("a"));

        await r.Vm.AddFilesAsync(new[] { P("bad"), P("a") });

        var bad = r.Vm.Items[0];
        bad.Path.Should().Be(P("bad"));
        bad.RowState.Should().Be(RowState.LoadFailed);
        r.Vm.SelectedItem.Should().BeSameAs(bad);
        r.Recorder.Opened[^1].Should().Be(P("bad"));
    }

    // ---- SPEC-011 I5: the input folder an add records --------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R5-S1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R5_S1_TheLastAddedFilesFolder_IsRecordedAsTheInputFolder()
    {
        var r = Build();
        Seed(r, @"C:\v\a.mp4");
        Seed(r, @"D:\w\b.mp4");

        await r.Vm.AddFilesAsync(new[] { @"C:\v\a.mp4", @"D:\w\b.mp4" });

        r.Settings.LastInputDir.Should().Be(@"D:\w", "the last-added file's folder");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R5-OS1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R5_OS1_TheFolderRecordedIsThatOfTheLastAddedFile_NotTheLastListedOne()
    {
        var r = Build();
        Seed(r, @"C:\v\a.mp4");
        Seed(r, @"D:\w\b.mp4");
        await r.Vm.AddFilesAsync(new[] { @"C:\v\a.mp4" });

        await r.Vm.AddFilesAsync(new[] { @"D:\w\b.mp4", @"C:\v\a.mp4" });

        r.Settings.LastInputDir.Should().Be(@"D:\w", "a is a duplicate, so the last ADDED file is b");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R5-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R5_F1_AnAddThatAddsNothing_LeavesTheInputFolderAlone()
    {
        var r = Build();
        Seed(r, @"C:\v\a.mp4");
        await r.Vm.AddFilesAsync(new[] { @"C:\v\a.mp4" });
        r.Settings.LastInputDir = @"E:\other";

        await r.Vm.AddFilesAsync(new[] { @"C:\v\a.mp4" });

        r.Settings.LastInputDir.Should().Be(@"E:\other", "a duplicate-only add records nothing");
    }

    // ---- SPEC-011 I8: IsValidCut, the decision table and its boundaries --------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R8-D1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R8_D1_ANegativeIntro_MakesTheCutInvalidWhileEveryOtherConditionHolds()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"));
        r.Vm.ExactCut = true;
        a.IntroEnd.Requested = Sec(-2);
        a.AddOutro(Sec(30));

        a.IsValidCut.Should().BeFalse();
        a.IsNoOpTrim.Should().BeFalse();
        a.RowState.Should().Be(RowState.Invalid);
        a.ExclusionReason.Should().Be("cut is outside the video");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R8-B1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R8_B1_AKeptSpanEqualToMinKeptSpan_IsTooClose()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 0.5);
        a.IntroEnd.Requested = Sec(10);
        a.AddOutro(Sec(11.0));

        a.KeptDuration.Should().Be(Sec(1.0));
        a.IsValidCut.Should().BeFalse("kept == MinKeptSpan is not enough: the comparison is strict");
        a.ExclusionReason.Should().Be("intro and outro are too close — keep at least 1.0s");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R8-B2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R8_B2_AKeptSpanJustOverMinKeptSpan_IsValid()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 0.5);
        a.IntroEnd.Requested = Sec(10);
        a.AddOutro(Sec(11.5));

        a.KeptDuration.Should().Be(Sec(1.5));
        a.IsValidCut.Should().BeTrue();
        a.RowState.Should().Be(RowState.Ready);
        a.ExclusionReason.Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R8-B3")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R8_B3_AnOutroExactlyAtTheDuration_IsStillInsideTheVideo()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"));
        r.Vm.ExactCut = true;
        a.IntroEnd.Requested = Sec(10);
        a.AddOutro(Sec(60.0));

        a.IsValidCut.Should().BeTrue("an outro at the duration is the last legal value");
        a.ExclusionReason.Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R8-B4")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R8_B4_AnOutroOneTenthPastTheDuration_IsOutsideTheVideo()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"));
        r.Vm.ExactCut = true;
        a.IntroEnd.Requested = Sec(10);
        a.AddOutro(Sec(60.1));

        a.IsValidCut.Should().BeFalse();
        a.RowState.Should().Be(RowState.Invalid);
        a.ExclusionReason.Should().Be("cut is outside the video");
    }

    // ---- SPEC-011 I10: IsNoOpTrim and its 0.5 s epsilon ------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R10-B1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R10_B1_AnIntroOfExactlyHalfASecond_IsStillANoOp()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 0.1);
        a.IntroEnd.Requested = Sec(0.5);

        a.IsNoOpTrim.Should().BeTrue("the epsilon is inclusive: 0.5 s trims nothing worth a run");
        a.RowState.Should().Be(RowState.NoOpTrim);
        a.ExclusionReason.Should().Be("nothing to trim yet — set an intro or outro");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R10-B2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R10_B2_AnIntroJustPastHalfASecond_IsARealTrim()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 0.1);
        a.IntroEnd.Requested = Sec(0.6);

        a.IsNoOpTrim.Should().BeFalse();
        a.RowState.Should().Be(RowState.Ready);
        a.KeptDuration!.Value.Should().BeCloseTo(Sec(59.4), TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R10-B3")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R10_B3_ATailOfExactlyHalfASecond_IsStillANoOp()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 0.1);
        a.IntroEnd.Requested = Sec(0);
        a.AddOutro(Sec(59.5));

        a.IsNoOpTrim.Should().BeTrue("an outro 0.5 s from the end removes nothing worth a run");
        a.RowState.Should().Be(RowState.NoOpTrim);
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R10-B4")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R10_B4_ATailJustOverHalfASecond_IsARealTrim()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 0.1);
        a.IntroEnd.Requested = Sec(0);
        a.AddOutro(Sec(59.4));

        a.IsNoOpTrim.Should().BeFalse();
        a.RowState.Should().Be(RowState.Ready);
        a.KeptDuration!.Value.Should().BeCloseTo(Sec(59.4), TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R10-H1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R10_H1_APictureThatStartsLate_IsANoOpUntilItsIntroPassesTheFirstKeyframe_AndTheRunLeavesItOut()
    {
        var r = Build();
        var path = P("late");
        r.Probe.ByPath[path] = (Sec(60), Enumerable.Range(0, 28).Select(i => Sec(3 + (2 * i))).ToArray()); // the picture starts at 3 s
        await r.Vm.AddFilesAsync(new[] { path });
        var late = r.Vm.Items.Single(i => i.Path == path);
        await late.CurrentScanTask;
        var plain = await RowAsync(r, P("a"));
        plain.IntroEnd.Requested = Sec(10);

        late.RowState.Should().Be(RowState.NoOpTrim, "nothing is set, and the snap onto 3 s is the start of the file");
        late.IsExcludedDespiteBeingChecked.Should().BeTrue();

        await RunAsync(r);

        r.Engine.ReceivedItems!.Select(i => i.InputPath).Should().Equal(P("a"));

        late.IntroEnd.Requested = Sec(8);

        late.RowState.Should().Be(RowState.Ready);
    }

    // ---- SPEC-011 I11: the batch overlay outranks the computed state -----------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R11-T1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R11_T1_AfterARun_TheBatchOverlay_OutranksTheComputedState()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"));
        a.IntroEnd.Requested = Sec(10);
        await RunAsync(r);
        a.RowState.Should().Be(RowState.Done);

        a.IntroEnd.Requested = Sec(70);

        a.IsValidCut.Should().BeFalse("the cut now leaves no kept span, so the computed state would be Invalid");
        a.RowState.Should().Be(RowState.Done, "the batch overlay outranks the computed state");
    }

    // ---- SPEC-011 I12: KeptDuration --------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R12-T1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R12_T1_KeptDuration_IsNullWhileTheScanRuns_AndKnownWhenItLands()
    {
        var r = Build();
        Seed(r, P("a"));
        r.Probe.GatedPaths.Add(P("a"));
        await r.Vm.AddFilesAsync(new[] { P("a") });
        var a = r.Vm.Items.Single();
        a.IntroEnd.Requested = Sec(10);
        a.KeyframesReady.Should().BeFalse("precondition: the scan is held open");

        a.KeptDuration.Should().BeNull("there is no kept span before the keyframes are ready");

        r.Probe.ReleaseScans();
        await a.CurrentScanTask;

        a.KeptDuration.Should().Be(Sec(50));
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R12-S1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R12_S1_KeptDuration_FollowsTheEffectiveCut_SnappedInLossless_RequestedUnderExact()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"));
        a.IntroEnd.Requested = Sec(10.6);
        a.AddOutro(Sec(49.4));

        a.KeptDuration.Should().Be(Sec(40), "Lossless cuts at the snapped 10 s and 50 s");

        r.Vm.ExactCut = true;

        a.KeptDuration!.Value.Should().BeCloseTo(Sec(38.8), TimeSpan.FromMilliseconds(1), "Exact cuts at the requested 10.6 s and 49.4 s");
    }

    // ---- SPEC-011 I16: the row's warning ---------------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R16-S1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R16_S1_TheComputedNotes_AreJoinedWithTheLedgerWarnings()
    {
        // A 4 s grid is exactly the coarse threshold: the note fires at 4 s inclusive (SPEC-011 I80, which refines the strict wording of I16).
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 4);
        a.IntroEnd.Requested = Sec(10);
        r.Engine.ResultFactory = (items, _) => Ledger(
            BatchOutcome.Completed,
            new BulkTrimItemResult(items[0], ItemOutcome.Done, @"C:\v\a_trimmed.mp4", null, new[] { "audio track copied as-is" }));

        await RunAsync(r);

        a.Warning.Should().Contain("coarse keyframes — cuts may move ~4.0s");
        a.Warning.Should().Contain("audio track copied as-is");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R16-B1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R16_B1_AnIntroOfHalfASecond_IsNotARealIntro_SoTheTailNoteStaysQuiet()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 0.1);
        a.IntroEnd.Requested = Sec(0.5);
        a.AddOutro(Sec(59.8));

        (a.Warning ?? string.Empty).Should().NotContain("nothing trimmed from the tail");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R16-B2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R16_B2_AnIntroJustOverHalfASecond_IsReal_SoTheTailNoteShows()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 0.1);
        a.IntroEnd.Requested = Sec(0.6);
        a.AddOutro(Sec(59.8));

        a.Warning.Should().Contain("nothing trimmed from the tail");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R16-B3")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R16_B3_AKeepJustUnderMinKeptSpan_ShowsTheVeryShortKeepNote()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 0.1);
        a.IntroEnd.Requested = Sec(10.0);
        a.AddOutro(Sec(10.9));

        a.KeptDuration!.Value.Should().BeCloseTo(Sec(0.9), TimeSpan.FromMilliseconds(1));
        a.Warning.Should().Contain("very short keep (~0.9s)");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R16-B4")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R16_B4_AKeepExactlyMinKeptSpan_ShowsNoVeryShortKeepNote()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 0.1);
        a.IntroEnd.Requested = Sec(10.0);
        a.AddOutro(Sec(11.0));

        a.KeptDuration.Should().Be(Sec(1.0));
        (a.Warning ?? string.Empty).Should().NotContain("very short keep");
    }

    // ---- SPEC-011 I17: the optional outro handle -------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R17-S1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R17_S1_ASecondAddOutro_ReplacesTheFirst()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"));
        a.IntroEnd.Requested = Sec(10);

        a.AddOutro(Sec(50));
        a.AddOutro(Sec(40));

        a.HasOutro.Should().BeTrue();
        a.OutroStart!.Requested.Should().Be(Sec(40));
        a.OutroStart.Snapped.Should().Be(Sec(40));
        a.KeptDuration.Should().Be(Sec(30), "the second add replaced the first");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R17-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R17_F1_ClearingAnOutroThatIsNotThere_ChangesNothing()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"));
        a.IntroEnd.Requested = Sec(10);

        Action clear = () => a.ClearOutro();
        clear.Should().NotThrow();

        a.HasOutro.Should().BeFalse();
        a.OutroStart.Should().BeNull();
        a.RowState.Should().Be(RowState.Ready);
        a.KeptDuration.Should().Be(Sec(50));
    }

    // ---- SPEC-011 I20, I21: apply to all ---------------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R20-S1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R20_S1_ApplyToAll_CopiesTheRequestedIntro_NotTheSourcesSnap()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 5);
        var b = await RowAsync(r, P("b"), step: 2);
        a.IntroEnd.Requested = Sec(12);
        a.IntroEnd.Snapped.Should().Be(Sec(10), "precondition: the source's own snap differs from what was requested");

        r.Vm.ApplyToAll(a);

        b.IntroEnd.Requested.Should().Be(Sec(12));
        b.IntroEnd.Snapped.Should().Be(Sec(12), "the target re-snaps the requested 12 s against its own 2 s grid");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R20-S2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R20_S2_ApplyToAll_CopiesTheOutroFromTheEnd_OfTheRequestedTail()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), seconds: 60, step: 5);
        var b = await RowAsync(r, P("b"), seconds: 100, step: 1);
        a.IntroEnd.Requested = Sec(10);
        a.AddOutro(Sec(47));
        a.OutroStart!.Snapped.Should().Be(Sec(45), "precondition: the source's snapped tail (15 s) differs from its requested tail (13 s)");

        r.Vm.ApplyToAll(a);

        b.OutroStart!.Requested.Should().Be(Sec(87), "100 s minus the requested 13 s tail");
        b.OutroStart.Snapped.Should().Be(Sec(87));
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R20-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R20_F1_ApplyToAll_ATailLongerThanTheTarget_ReportsItInvalid_AndKeepsTheRow()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), seconds: 120);
        var b = await RowAsync(r, P("b"), seconds: 60);
        a.IntroEnd.Requested = Sec(10);
        a.AddOutro(Sec(20));

        var report = r.Vm.ApplyToAll(a);

        b.OutroStart!.Requested.Should().Be(Sec(-40), "60 s minus the 100 s tail");
        b.IsValidCut.Should().BeFalse();
        report!.InvalidatedRows.Should().Contain(b);
        r.Vm.Items.Should().Contain(b, "an invalid row is reported, never dropped");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R21-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R21_F1_ApplyToAll_FromASourceWithNoDuration_ReturnsNull_AndMutatesNothing()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"));
        var b = await RowAsync(r, P("b"));
        a.IntroEnd.Requested = Sec(10);
        var first = r.Vm.ApplyToAll(a);
        r.Probe.FailProbePaths.Add(P("c"));
        Seed(r, P("c"));
        await r.Vm.AddFilesAsync(new[] { P("c") });
        var c = r.Vm.Items.Single(i => i.Path == P("c"));
        c.RowState.Should().Be(RowState.LoadFailed, "precondition: the source has no probed duration");

        var second = r.Vm.ApplyToAll(c);

        second.Should().BeNull();
        r.Vm.ApplyToAllReport.Should().BeSameAs(first, "no new report was written");
        b.IntroEnd.Requested.Should().Be(Sec(10), "nothing was mutated");
    }

    // ---- SPEC-011 I25, I26 -----------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R25-B1")]
    [Trait("serves-spec", "SPEC-011")]
    public void SC_bulk_cut_R25_B1_ApplyToAll_IsDisabledWithNoRows()
    {
        // Pins only the empty list, as the case line says: a gate hard-wired to false would pass it too (the older Bulk suites
        // prove the enabled side).
        var r = Build();

        r.Vm.ApplyToAllCommand.CanExecute(null).Should().BeFalse("zero rows is below the more-than-one gate");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R26-T1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R26_T1_TheApplySummary_IsNullBeforeAnyApply_TheFormattedReportAfter_AndNullAgainAfterClear()
    {
        var r = Build();
        r.Vm.ApplyReportSummary.Should().BeNull("no apply has run yet");
        var a = await RowAsync(r, P("a"));
        await RowAsync(r, P("b"));
        a.IntroEnd.Requested = Sec(10);

        r.Vm.ApplyToAll(a);

        r.Vm.ApplyReportSummary.Should().Be("Applied to 1 row(s).");

        r.Vm.Clear();

        r.Vm.ApplyReportSummary.Should().BeNull("Clear drops the report");
    }

    // ---- SPEC-011 I29, I30: removing a row, clearing ---------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R29-B1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R29_B1_RemovingTheSelectedMiddleRow_SelectsTheRowNowInItsSlot()
    {
        var r = Build();
        await RowAsync(r, P("a"));
        var b = await RowAsync(r, P("b"));
        var c = await RowAsync(r, P("c"));
        r.Vm.SelectedItem = b;

        r.Vm.RemoveCommand.Execute(b);

        r.Vm.SelectedItem.Should().BeSameAs(c, "c now sits where b was");
        r.Recorder.Opened[^1].Should().Be(P("c"));
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R29-B2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R29_B2_RemovingTheSelectedLastRow_SelectsTheNewLastRow()
    {
        var r = Build();
        await RowAsync(r, P("a"));
        var b = await RowAsync(r, P("b"));
        var c = await RowAsync(r, P("c"));
        r.Vm.SelectedItem = c;

        r.Vm.RemoveCommand.Execute(c);

        r.Vm.SelectedItem.Should().BeSameAs(b, "b is the new last row");
        r.Recorder.Opened[^1].Should().Be(P("b"));
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R30-S1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R30_S1_Clear_CancelsEveryHeldScan_WithoutThemBeingReleased()
    {
        var r = Build();
        r.Probe.GateEverything = true;
        Seed(r, P("a"));
        Seed(r, P("b"));
        await r.Vm.AddFilesAsync(new[] { P("a"), P("b") });
        var ra = r.Vm.Items.Single(i => i.Path == P("a"));
        var rb = r.Vm.Items.Single(i => i.Path == P("b"));
        r.Probe.CurrentScans.Should().Be(2, "precondition: both scans are held open");

        r.Vm.Clear();

        r.Vm.Items.Should().BeEmpty();
        await ra.CurrentScanTask.WaitAsync(Deadline);
        await rb.CurrentScanTask.WaitAsync(Deadline);
        ra.Keyframes.Should().BeEmpty();
        rb.Keyframes.Should().BeEmpty();
        ra.IsIndexingKeyframes.Should().BeFalse();
        r.Probe.CurrentScans.Should().Be(0, "the cancelled scans left the probe");
    }

    // ---- SPEC-011 I36: the playhead guards follow the player's readiness -------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R36-T1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R36_T1_AnUnloadingPlayer_ReRaisesThePlayheadGuards()
    {
        var player = new SnapPlayer();
        var r = Build(player: player);
        Seed(r, P("a"));
        await r.Vm.AddFilesAsync(new[] { P("a") });
        var a = r.Vm.Items.Single();
        await a.CurrentScanTask;
        player.MakeReady(Sec(60));
        r.Vm.CanSetCutAtPlayhead.Should().BeTrue("precondition: a row is selected and the player is ready");
        var introRaised = 0;
        var outroRaised = 0;
        r.Vm.SetIntroAtPlayheadCommand.CanExecuteChanged += (_, _) => introRaised++;
        r.Vm.SetOutroAtPlayheadCommand.CanExecuteChanged += (_, _) => outroRaised++;

        r.Vm.Player.Unload();

        r.Vm.CanSetCutAtPlayhead.Should().BeFalse();
        r.Vm.SetIntroAtPlayheadCommand.CanExecute(null).Should().BeFalse();
        r.Vm.SetOutroAtPlayheadCommand.CanExecute(null).Should().BeFalse();
        introRaised.Should().BeGreaterThanOrEqualTo(1);
        outroRaised.Should().BeGreaterThanOrEqualTo(1);
        r.Vm.SelectedItem.Should().BeSameAs(a, "unloading the player does not touch the selection");
    }

    // ---- SPEC-011 I40: the run's collision policy ------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R40-D1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R40_D1_WithOverwriteOff_TheRunCarriesTheChosenPolicy()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"));
        a.IntroEnd.Requested = Sec(10);
        r.Vm.Overwrite = false;
        r.Vm.CollisionPolicy = CollisionPolicy.Skip;

        await RunAsync(r);

        r.Engine.ReceivedOptions.Should().NotBeNull();
        r.Engine.ReceivedOptions!.Collision.Should().Be(CollisionPolicy.Skip);
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R40-D2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R40_D2_WithOverwriteOn_TheRunOverwrites_WhateverPolicyWasChosen()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"));
        a.IntroEnd.Requested = Sec(10);
        r.Vm.Overwrite = true;
        r.Vm.CollisionPolicy = CollisionPolicy.Skip;

        await RunAsync(r);

        r.Engine.ReceivedOptions.Should().NotBeNull();
        r.Engine.ReceivedOptions!.Collision.Should().Be(CollisionPolicy.Overwrite, "Overwrite wins over the chosen policy");
    }

    // ---- SPEC-011 I45, I46: the ledger routed back to the rows -----------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R45-S1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R45_S1_TheRowAdopts_TheCollisionResolvedOutputPath()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"));
        a.IntroEnd.Requested = Sec(10);
        r.Engine.ResultFactory = (items, _) => Ledger(
            BatchOutcome.Completed,
            new BulkTrimItemResult(items[0], ItemOutcome.Done, @"C:\v\a_trimmed_2.mp4", null, Array.Empty<string>()));

        await RunAsync(r);

        a.OutputPath.Should().Be(@"C:\v\a_trimmed_2.mp4", "the path the engine wrote, not the desired C:\\v\\a_trimmed.mp4");
        r.Vm.LastRunOutputPath.Should().Be(@"C:\v\a_trimmed_2.mp4");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R45-S2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R45_S2_ADoneRow_ReadsTheSizeOfTheFileTheEngineWrote()
    {
        var dir = TempDirFor("SC-bulk-cut-R45-S2");
        var source = Path.Combine(dir, "a.mp4");
        File.WriteAllBytes(source, new byte[1048576]);
        var r = Build();
        var a = await RowAsync(r, source);
        a.IntroEnd.Requested = Sec(10);
        r.Engine.ResultFactory = (items, _) =>
        {
            File.WriteAllBytes(Path.Combine(dir, "a_trimmed.mp4"), new byte[2048]);
            return FakeBulkTrimEngine.AllDone(items);
        };

        await RunAsync(r);

        a.RowState.Should().Be(RowState.Done);
        a.SizeAfter.Should().Be(2048);
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R46-T1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R46_T1_ARowTheEngineNeverStarted_ReturnsToItsComputedState_AndRunsAgain()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"));
        a.IntroEnd.Requested = Sec(10);
        r.Engine.ResultFactory = (items, _) => Ledger(
            BatchOutcome.Blocked,
            new BulkTrimItemResult(items[0], ItemOutcome.NotStarted, null, null, Array.Empty<string>()));

        await RunAsync(r);

        a.RowState.Should().Be(RowState.Ready, "a NotStarted entry drops the batch overlay back to the computed state");

        r.Engine.ResultFactory = null;
        await RunAsync(r);

        r.Engine.CallCount.Should().Be(2, "the row was runnable again");
        r.Engine.ReceivedItems.Should().ContainSingle(i => ReferenceEquals(i.Tag, a));
        a.RowState.Should().Be(RowState.Done);
    }
}
