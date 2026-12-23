using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using FluentAssertions;
using VideoSplitJoiner.App.Media;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Profiles;
using Xunit;

namespace VideoSplitJoiner.App.Tests.Scenario;

/// <summary>
/// G-060 / T-263 - the Bulk Cut profile, output and originals rules (SPEC-011 I53-I133 and the contracts R170-R173) that
/// nothing proved at the scenario layer, through the real <see cref="BulkCutViewModel"/>, <see cref="BulkItemViewModel"/>,
/// <see cref="CutMarkerViewModel"/> and <see cref="CutProfileApplier"/>. Only the media probe, the batch engine, the frame
/// grab, the media player, the settings and the original disposer are faked, with the doubles the existing Bulk tests already
/// use (<see cref="BulkFakeProbe"/>, <see cref="FakeBulkTrimEngine"/>, <see cref="ThrowingFakeSplitEngine"/>,
/// <see cref="FakeThumbnailService"/>, <see cref="FakeSettings"/>).
///
/// <para>One test per case line of the ticket; each carries <c>[Trait("case", id)]</c> and <c>[Trait("serves-spec",
/// "SPEC-011")]</c>, and its method name starts with the case id (<c>-</c> as <c>_</c>). Every test builds its own view model
/// over its own fakes: nothing is shared between tests and none depends on run order.</para>
///
/// <para>No test reads a clock and nothing sleeps (a run goes through <c>OperationViewModel</c>, whose own stopwatch feeds the
/// time-left estimate, which no case here asserts): the two debounce seams (the thumbnail grab and the selection open) are
/// injected immediate, or parked until the row cancels them, a held keyframe scan is a gate the test releases, and every wait is
/// on the work itself (<c>CurrentScanTask</c>, <c>InFlightGrabs</c>), never on a timer. The one wall-clock value is the 30 s
/// deadlock guard on a wait for a grab or a scan, which a healthy run never reaches. A case that observes the view model
/// mid-run does it inside the engine's own seam (<c>BeforeReturn</c>), never by racing a second task. Temp files exist only for
/// the cases that read the disk (the originals), under a folder named for the case id and deleted in <see cref="Dispose"/>;
/// the disposer deletes with <c>File.Delete</c>, never the real Recycle Bin.</para>
/// </summary>
public sealed class BulkCutProfilesOutputAndOriginalsScenarioTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    /// <summary>This instance's own temp root (a fresh GUID), so test classes running in parallel never share a folder.</summary>
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SC_bulk_cut_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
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

    /// <summary>Records what it was asked to dispose of, and actually removes it so state is checkable (copied from <c>DeleteOriginalsTests</c>).</summary>
    private sealed class RecordingDisposer : IOriginalDisposer
    {
        public List<string> Disposed { get; } = new();

        /// <summary>Paths this refuses to remove - stands in for a locked file.</summary>
        public HashSet<string> Refuse { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void DisposeOriginalBackup(string backupPath)
        {
            Disposed.Add(backupPath);
            if (Refuse.Contains(backupPath))
            {
                return; // best-effort by contract: it declines without throwing
            }

            try { File.Delete(backupPath); } catch { /* mirrors the real disposer */ }
        }

        public bool DisposeAndConfirmBinned(string path)
        {
            DisposeOriginalBackup(path);
            return !File.Exists(path);
        }
    }

    // ---- helpers ----------------------------------------------------------------------------------

    private sealed class Rig
    {
        public Rig(
            BulkCutViewModel vm, BulkFakeProbe probe, FakeSettings settings, FakeBulkTrimEngine engine,
            FakeThumbnailService thumbs, RecordingMediaPlayer player, RecordingDisposer disposer, ThrowingFakeSplitEngine split)
        {
            Vm = vm;
            Probe = probe;
            Settings = settings;
            Engine = engine;
            Thumbs = thumbs;
            Player = player;
            Disposer = disposer;
            Split = split;
        }

        public BulkCutViewModel Vm { get; }

        public BulkFakeProbe Probe { get; }

        public FakeSettings Settings { get; }

        public FakeBulkTrimEngine Engine { get; }

        public FakeThumbnailService Thumbs { get; }

        public RecordingMediaPlayer Player { get; }

        public RecordingDisposer Disposer { get; }

        public ThrowingFakeSplitEngine Split { get; }
    }

    /// <summary>
    /// The view model of every case, built as the ticket's design says: the fakes above, both debounce seams immediate (the
    /// thumbnail one parked when <paramref name="thumbnailDelay"/> says so), the disposer wired only when
    /// <paramref name="withDisposer"/> is true. <paramref name="profiles"/> are saved into the settings BEFORE the view model
    /// is built, so the bar projects them on construct.
    /// </summary>
    private static Rig Build(
        bool withDisposer = false,
        Func<TimeSpan, CancellationToken, Task>? thumbnailDelay = null,
        IReadOnlyList<CutProfile>? profiles = null)
    {
        var probe = new BulkFakeProbe();
        var split = new ThrowingFakeSplitEngine();
        var settings = new FakeSettings();
        foreach (var profile in profiles ?? Array.Empty<CutProfile>())
        {
            settings.SaveProfile(profile);
        }

        var engine = new FakeBulkTrimEngine();
        var thumbs = new FakeThumbnailService();
        var player = new RecordingMediaPlayer();
        var disposer = new RecordingDisposer();
        var vm = new BulkCutViewModel(
            probe,
            split,
            thumbs,
            settings,
            engine,
            player,
            thumbnailDebounce: TimeSpan.Zero,
            thumbnailDelay: thumbnailDelay ?? ((_, _) => Task.CompletedTask),
            selectionOpenDebounce: TimeSpan.Zero,
            selectionOpenDelay: (_, _) => Task.CompletedTask,
            originalDisposer: withDisposer ? disposer : null);
        return new Rig(vm, probe, settings, engine, thumbs, player, disposer, split);
    }

    /// <summary>A thumbnail delay that waits for cancellation, never for time: a grab behind it stays in flight until its row cancels it.</summary>
    private static Task Parked(TimeSpan _, CancellationToken ct) => Task.Delay(Timeout.InfiniteTimeSpan, ct);

    private static TimeSpan Sec(double seconds) => TimeSpan.FromSeconds(seconds);

    private static string P(string name) => $@"C:\v\{name}.mp4";

    /// <summary><c>row X (Ds, Gs grid)</c> of the ticket: seed the probe, add the file, take its row and await its scan.</summary>
    private static async Task<BulkItemViewModel> RowAsync(Rig r, string path, double seconds = 60, double step = 2)
    {
        r.Probe.SetUniform(path, Sec(seconds), step);
        await r.Vm.AddFilesAsync(new[] { path });
        var row = r.Vm.Items.Single(i => i.Path == path);
        await row.CurrentScanTask;
        return row;
    }

    /// <summary><c>valid</c> of the ticket: intro 10 s on a 60 s, 2 s grid row.</summary>
    private static async Task<BulkItemViewModel> ValidRowAsync(Rig r, string path)
    {
        var row = await RowAsync(r, path);
        row.IntroEnd.Requested = Sec(10);
        return row;
    }

    /// <summary>The ticket's <c>run</c>; the split engine must stay uncalled by it (the batch is the bulk engine's).</summary>
    private static async Task RunAsync(Rig r)
    {
        await r.Vm.RunBatchAsync();
        r.Split.WasCalled.Should().BeFalse("the batch is delegated to the bulk engine, never to the split engine");
    }

    private static BatchResult Ledger(BatchOutcome outcome, params BulkTrimItemResult[] rows) => new(outcome, rows);

    private static BulkTrimItemResult ResultOf(BulkTrimItem item, ItemOutcome outcome) =>
        new(item, outcome, outcome == ItemOutcome.Done ? item.DesiredOutputPath : null, null, Array.Empty<string>());

    /// <summary>The engine wrote each item's output: 512 KiB at its desired path, then every item is Done (the ticket's <c>run writes 512 KiB</c>).</summary>
    private static Func<IReadOnlyList<BulkTrimItem>, CancellationToken, BatchResult> WritesOutputs() =>
        (items, _) =>
        {
            foreach (var item in items)
            {
                File.WriteAllBytes(item.DesiredOutputPath, new byte[512 * 1024]);
            }

            return FakeBulkTrimEngine.AllDone(items);
        };

    private string TempDirFor(string caseId)
    {
        var dir = Path.Combine(_root, caseId);
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>An original of 1 MiB on disk under <paramref name="dir"/>; its path.</summary>
    private static string Original(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, new byte[1024 * 1024]);
        return path;
    }

    // ---- SPEC-011 I53: SaveProfile ---------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R53-S1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R53_S1_ASavedNameIsTrimmed_AndTheSavedProfileIsSelected()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"));
        a.IntroEnd.Requested = Sec(10);
        a.AddOutro(Sec(50));
        r.Vm.SelectedItem.Should().BeSameAs(a, "precondition: the first add selected the row");

        r.Vm.SaveProfile("  Intro skip  ");

        r.Settings.CutProfiles.Should().ContainSingle().Which.Name.Should().Be("Intro skip", "the name is trimmed");
        r.Vm.SelectedProfile.Should().NotBeNull();
        r.Vm.SelectedProfile!.Name.Should().Be("Intro skip");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R53-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R53_F1_SaveProfileWithNoSelectedRow_IsANoOp()
    {
        var r = Build();
        await RowAsync(r, P("a"));
        r.Vm.SelectedItem = null;
        r.Vm.CanSaveProfile.Should().BeFalse("precondition: with no selected row the command gate is closed");

        r.Vm.SaveProfile("A"); // forced, bypassing the command gate

        r.Settings.CutProfiles.Should().BeEmpty();
        r.Vm.Profiles.Should().BeEmpty();
    }

    // ---- SPEC-011 I55: ApplyProfileToSelected ----------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R55-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R55_F1_ApplyProfileToSelected_WithNoSelectedRow_ReturnsNullAndChangesNothing()
    {
        var p = new CutProfile("P", Sec(10), null);
        var r = Build(profiles: new[] { p });
        var a = await RowAsync(r, P("a"));
        a.IntroEnd.Requested = Sec(4);
        r.Vm.SelectedProfile = p;
        r.Vm.SelectedItem = null;
        r.Vm.SelectedProfile.Should().BeSameAs(p, "precondition: a profile is chosen, so only the missing row is the fault");

        var report = r.Vm.ApplyProfileToSelected();

        report.Should().BeNull();
        r.Vm.ApplyToAllReport.Should().BeNull();
        a.IntroEnd.Requested.Should().Be(Sec(4), "nothing was applied");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R55-F2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R55_F2_ApplyProfileToSelected_WithNoProfile_ReturnsNullAndChangesNothing()
    {
        var p = new CutProfile("P", Sec(10), null);
        var r = Build(profiles: new[] { p });
        var a = await RowAsync(r, P("a"));
        a.IntroEnd.Requested = Sec(4);
        r.Vm.SelectedItem.Should().BeSameAs(a, "precondition: the row is selected, so only the missing profile is the fault");
        r.Vm.SelectedProfile = null;

        var report = r.Vm.ApplyProfileToSelected();

        report.Should().BeNull();
        r.Vm.ApplyToAllReport.Should().BeNull();
        a.IntroEnd.Requested.Should().Be(Sec(4), "nothing was applied");
    }

    // ---- SPEC-011 I57: the applier's clamps ------------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R57-B1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R57_B1_AnIntroLongerThanTheFile_IsClampedToTheDuration_AndReportedInvalid()
    {
        var p = new CutProfile("Long", Sec(70), null);
        var r = Build(profiles: new[] { p });
        var a = await RowAsync(r, P("a"));
        a.IsCheckedByUser.Should().BeTrue("precondition: the row is ticked, so it is a target");
        r.Vm.SelectedProfile = p;

        var report = r.Vm.ApplyProfileToAll();
        await r.Vm.PendingPictureRefresh;

        a.IntroEnd.Requested.Should().Be(Sec(60), "70 s is clamped to the 60 s duration");
        a.IsValidCut.Should().BeFalse();
        a.RowState.Should().Be(RowState.Invalid);
        report.Should().NotBeNull();
        report!.InvalidatedRows.Should().Contain(a, "an invalidated row is reported, never dropped");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R57-B2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R57_B2_ATailLongerThanTheFile_PlacesTheOutroAtZero_AndReportsInvalid()
    {
        var p = new CutProfile("Tail", Sec(10), Sec(80));
        var r = Build(profiles: new[] { p });
        var a = await RowAsync(r, P("a"));
        a.IsCheckedByUser.Should().BeTrue("precondition: the row is ticked, so it is a target");
        r.Vm.SelectedProfile = p;

        var report = r.Vm.ApplyProfileToAll();
        await r.Vm.PendingPictureRefresh;

        a.OutroStart.Should().NotBeNull("the profile has a tail, so the row gets an outro");
        a.OutroStart!.Requested.Should().Be(TimeSpan.Zero, "60 - 80 is clamped up to 0");
        a.IsValidCut.Should().BeFalse();
        report.Should().NotBeNull();
        report!.InvalidatedRows.Should().Contain(a);
    }

    // ---- SPEC-011 I58: DeleteSelectedProfile -----------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R58-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R58_F1_DeleteSelectedProfile_WithNoProfileChosen_IsANoOp()
    {
        var r = Build();
        await RowAsync(r, P("a"));
        r.Vm.SaveProfile("A");
        r.Vm.SelectedProfile.Should().NotBeNull("precondition: saving chose the profile");
        r.Vm.SelectedProfile = null;

        r.Vm.DeleteSelectedProfile();

        r.Settings.CutProfiles.Should().ContainSingle(p => p.Name == "A");
        r.Vm.Profiles.Should().HaveCount(1);
        r.Vm.SelectedProfile.Should().BeNull();
    }

    // ---- SPEC-011 I59: the profile-command gates -------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R59-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R59_F1_ApplyProfileToAll_NeedsATickedRow_AndTracksTheTicks()
    {
        var p = new CutProfile("P", Sec(10), null);
        var r = Build(profiles: new[] { p });
        var a = await RowAsync(r, P("a"));
        var b = await RowAsync(r, P("b"));
        r.Vm.SelectedProfile = p;
        r.Vm.CanApplyProfileToAll.Should().BeTrue("precondition: a profile is chosen and the rows are ticked");

        a.IsCheckedByUser = false;
        b.IsCheckedByUser = false;

        r.Vm.CanApplyProfileToAll.Should().BeFalse("no row is ticked");
        r.Vm.ApplyProfileToAllCommand.CanExecute(null).Should().BeFalse();

        b.IsCheckedByUser = true;

        r.Vm.CanApplyProfileToAll.Should().BeTrue("one ticked row is enough");
        r.Vm.ApplyProfileToAllCommand.CanExecute(null).Should().BeTrue();
    }

    // ---- SPEC-011 I65: a cut-point grab is best-effort -------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R65-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R65_F1_AFrameGrabThatThrows_LeavesThePathNull_AndNothingEscapes()
    {
        var r = Build();
        r.Thumbs.ThumbnailFactory = (_, _, _) => throw new IOException("ffmpeg died");

        BulkItemViewModel? a = null;
        Func<Task> add = async () => a = await RowAsync(r, P("a"));
        await add.Should().NotThrowAsync("a grab that throws never reaches the UI");
        Action setIntro = () => a!.IntroEnd.Requested = Sec(10);
        setIntro.Should().NotThrow();

        await a!.InFlightGrabs.WaitAsync(Deadline);

        r.Thumbs.Requests.Should().Contain((P("a"), Sec(10), BulkItemViewModel.ThumbnailWidth), "precondition: the grab really ran, and threw");
        a.IntroThumbnailPath.Should().BeNull("the placeholder shows");
    }

    // ---- SPEC-011 I66: a row that leaves the list cancels its grabs ------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R66-S1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R66_S1_ClearAll_CancelsEveryParkedGrab_SoNoFrameIsRequested()
    {
        var r = Build(thumbnailDelay: Parked);
        var a = await RowAsync(r, P("a"));
        var b = await RowAsync(r, P("b"));
        a.IntroEnd.Requested = Sec(10);
        b.IntroEnd.Requested = Sec(10);
        a.InFlightGrabs.IsCompleted.Should().BeFalse("precondition: the grab is parked until the row cancels it");
        b.InFlightGrabs.IsCompleted.Should().BeFalse("precondition: the grab is parked until the row cancels it");

        r.Vm.Clear();
        await Task.WhenAll(a.InFlightGrabs, b.InFlightGrabs).WaitAsync(Deadline);

        r.Vm.Items.Should().BeEmpty("precondition: Clear dropped the rows");
        r.Thumbs.Requests.Should().BeEmpty("a removed row's parked grab never reaches the service");
        a.IntroThumbnailPath.Should().BeNull();
        b.IntroThumbnailPath.Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R66-S2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R66_S2_TheAutomaticClearAfterACleanBatch_CancelsAParkedGrab()
    {
        var r = Build(thumbnailDelay: Parked);
        r.Vm.AutoClearAfterRun = true;
        var a = await ValidRowAsync(r, P("a"));
        a.InFlightGrabs.IsCompleted.Should().BeFalse("precondition: the grab is parked until the row cancels it");

        await RunAsync(r); // the default engine ledger is all Done

        r.Vm.BatchState.Should().Be(BulkBatchState.Completed, "precondition: a clean batch is what arms the automatic clear");
        r.Vm.Items.Should().BeEmpty();
        await a.InFlightGrabs.WaitAsync(Deadline);
        r.Thumbs.Requests.Should().BeEmpty();
        a.IntroThumbnailPath.Should().BeNull();
    }

    // ---- SPEC-011 I67: frame grabs have a gate of their own --------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R67-S1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R67_S1_AFrameGrab_IsNotBlockedBy_AFullScanGate()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"));
        foreach (var name in new[] { "d", "e", "f" })
        {
            r.Probe.SetUniform(P(name), Sec(60), 2);
            r.Probe.GatedPaths.Add(P(name));
        }

        await r.Vm.AddFilesAsync(new[] { P("d"), P("e"), P("f") });
        r.Probe.CurrentScans.Should().Be(3, "precondition: the scan gate is full");

        a.IntroEnd.Requested = Sec(20);
        await a.InFlightGrabs.WaitAsync(Deadline);

        r.Thumbs.Requests.Should().Contain((P("a"), Sec(20), BulkItemViewModel.ThumbnailWidth), "the grab was served by its own gate");
        r.Probe.CurrentScans.Should().Be(3, "the three scans were still held while the grab ran");

        r.Probe.ReleaseScans();
        await Task.WhenAll(r.Vm.Items.Select(i => i.CurrentScanTask)).WaitAsync(Deadline);
    }

    // ---- SPEC-011 I70: a profile selection re-raises each command --------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R70-S1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R70_S1_ChoosingAProfile_ReRaisesEachProfileCommand()
    {
        var p = new CutProfile("P", Sec(10), null);
        var r = Build(profiles: new[] { p });
        var a = await RowAsync(r, P("a"));
        r.Vm.SelectedItem.Should().BeSameAs(a);
        r.Vm.ApplyProfileToSelectedCommand.CanExecute(null).Should().BeFalse("precondition: with no profile chosen the button is off");

        var raised = new Dictionary<string, int>
        {
            ["save"] = 0,
            ["applySelected"] = 0,
            ["applyAll"] = 0,
            ["delete"] = 0,
        };
        void Watch(string name, ICommand command) => command.CanExecuteChanged += (_, _) => raised[name]++;
        Watch("save", r.Vm.SaveProfileCommand);
        Watch("applySelected", r.Vm.ApplyProfileToSelectedCommand);
        Watch("applyAll", r.Vm.ApplyProfileToAllCommand);
        Watch("delete", r.Vm.DeleteProfileCommand);

        r.Vm.SelectedProfile = p;

        raised["save"].Should().BeGreaterThanOrEqualTo(1);
        raised["applySelected"].Should().BeGreaterThanOrEqualTo(1);
        raised["applyAll"].Should().BeGreaterThanOrEqualTo(1);
        raised["delete"].Should().BeGreaterThanOrEqualTo(1);
        r.Vm.ApplyProfileToSelectedCommand.CanExecute(null).Should().BeTrue();
        r.Vm.DeleteProfileCommand.CanExecute(null).Should().BeTrue();
    }

    // ---- SPEC-011 I74: the snap note -------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R74-S1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R74_S1_TheRowShowsWhereTheCutLanded_AsASnapNote()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 5);

        a.IntroEnd.Requested = Sec(4);

        a.IntroEnd.Snapped.Should().Be(Sec(5));
        a.IntroEnd.SnapNote.Should().Be("\u2192 00:05.0 (+1.0s)");
        a.IntroEnd.HasSnapNote.Should().BeTrue();
    }

    // ---- SPEC-011 I80: the coarse-grid note ------------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R80-B1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R80_B1_AGridJustUnderFourSeconds_RaisesNoCoarseNote()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 3.9);
        r.Probe.AverageGop(a.Keyframes).Should().BeCloseTo(Sec(3.9), Sec(0.001), "precondition: the grid really is 3.9 s");

        a.IntroEnd.Requested = Sec(7.8); // a keyframe, so nothing else adds a note

        a.KeyframesReady.Should().BeTrue();
        (a.Warning ?? string.Empty).Should().NotContain("coarse keyframes");
    }

    // ---- SPEC-011 I81: the snap-moved note -------------------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R81-B1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R81_B1_AHalfSecondSnap_RaisesTheCutMovedNote()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 1);

        a.IntroEnd.Requested = Sec(10.5);

        a.IntroEnd.Snapped.Should().Be(Sec(10), "a tie goes to the earlier keyframe");
        a.Warning.Should().Contain("cut moved 0.5s to the nearest keyframe");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R81-B2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R81_B2_ASnapJustUnderHalfASecond_RaisesNoCutMovedNote()
    {
        var r = Build();
        var a = await RowAsync(r, P("a"), step: 1);

        a.IntroEnd.Requested = Sec(10.4);

        a.IntroEnd.Snapped.Should().Be(Sec(10));
        (a.Warning ?? string.Empty).Should().NotContain("cut moved");
    }

    // ---- SPEC-011 I87: the three run-option axes reach the engine --------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R87-P1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R87_P1_TheDefaults_SendNewFileLosslessAutoSuffix_AndStopThePreview()
    {
        var r = Build();
        await ValidRowAsync(r, P("a"));
        var asked = 0;
        r.Vm.ConfirmReplaceOriginals = _ => { asked++; return true; };
        r.Vm.Overwrite = false;
        r.Vm.ReplaceOriginal = false;
        r.Vm.ExactCut = false;
        r.Vm.CollisionPolicy = CollisionPolicy.AutoSuffix;
        r.Player.Calls.Clear();

        await RunAsync(r);

        (r.Engine.ReceivedOptions! with { ListedNow = null }).Should().Be(new BulkTrimOptions(CollisionPolicy.AutoSuffix, OutputMode.NewFile, CutPrecision.Lossless));
        r.Engine.ReceivedOptions!.ListedNow!().Should().Equal(r.Vm.Items.Select(i => i.Path), "T-298: the run can ask for the list as it is");
        asked.Should().Be(0, "Replace is off, so nobody is asked");
        r.Player.Calls.Should().Contain("Stop").And.NotContain("Unload");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R87-P2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R87_P2_ReplaceWithExactAndSkip_SendsReplaceOriginalExactSkip_AndUnloadsThePreview()
    {
        var r = Build();
        await ValidRowAsync(r, P("a"));
        var asked = 0;
        r.Vm.ConfirmReplaceOriginals = _ => { asked++; return true; };
        r.Vm.Overwrite = false;
        r.Vm.ReplaceOriginal = true;
        r.Vm.ExactCut = true;
        r.Vm.CollisionPolicy = CollisionPolicy.Skip;
        r.Player.Calls.Clear();

        await RunAsync(r);

        (r.Engine.ReceivedOptions! with { ListedNow = null }).Should().Be(new BulkTrimOptions(CollisionPolicy.Skip, OutputMode.ReplaceOriginal, CutPrecision.Exact));
        r.Engine.ReceivedOptions!.ListedNow!().Should().Equal(r.Vm.Items.Select(i => i.Path), "T-298: the run can ask for the list as it is");
        asked.Should().BeGreaterThan(0, "Replace asks for consent (how many it counts is I85, asserted in ReplaceOriginalModeTests)");
        r.Player.Calls.Should().Contain("Unload").And.NotContain("Stop");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R87-P3")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R87_P3_OverwriteWithExact_SendsOverwriteNewFileExact_AndStopsThePreview()
    {
        var r = Build();
        await ValidRowAsync(r, P("a"));
        var asked = 0;
        r.Vm.ConfirmReplaceOriginals = _ => { asked++; return true; };
        r.Vm.Overwrite = true;
        r.Vm.ReplaceOriginal = false;
        r.Vm.ExactCut = true;
        r.Vm.CollisionPolicy = CollisionPolicy.Skip;
        r.Player.Calls.Clear();

        await RunAsync(r);

        (r.Engine.ReceivedOptions! with { ListedNow = null }).Should().Be(new BulkTrimOptions(CollisionPolicy.Overwrite, OutputMode.NewFile, CutPrecision.Exact));
        r.Engine.ReceivedOptions!.ListedNow!().Should().Equal(r.Vm.Items.Select(i => i.Path), "T-298: the run can ask for the list as it is");
        asked.Should().Be(0);
        r.Player.Calls.Should().Contain("Stop").And.NotContain("Unload");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R87-P4")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R87_P4_OverwriteWithReplaceAndLossless_SendsOverwriteReplaceOriginalLossless()
    {
        var r = Build();
        await ValidRowAsync(r, P("a"));
        r.Vm.ConfirmReplaceOriginals = _ => true;
        r.Vm.Overwrite = true;
        r.Vm.ReplaceOriginal = true;
        r.Vm.ExactCut = false;
        r.Vm.CollisionPolicy = CollisionPolicy.Skip;
        r.Player.Calls.Clear();

        await RunAsync(r);

        (r.Engine.ReceivedOptions! with { ListedNow = null }).Should().Be(new BulkTrimOptions(CollisionPolicy.Overwrite, OutputMode.ReplaceOriginal, CutPrecision.Lossless));
        r.Engine.ReceivedOptions!.ListedNow!().Should().Equal(r.Vm.Items.Select(i => i.Path), "T-298: the run can ask for the list as it is");
        r.Player.Calls.Should().Contain("Unload");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R87-P5")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R87_P5_AllThreeOn_OverwriteWinsOverTheAutoSuffixPolicy()
    {
        var r = Build();
        await ValidRowAsync(r, P("a"));
        r.Vm.ConfirmReplaceOriginals = _ => true;
        r.Vm.Overwrite = true;
        r.Vm.ReplaceOriginal = true;
        r.Vm.ExactCut = true;
        r.Vm.CollisionPolicy = CollisionPolicy.AutoSuffix;
        r.Player.Calls.Clear();

        await RunAsync(r);

        (r.Engine.ReceivedOptions! with { ListedNow = null }).Should().Be(new BulkTrimOptions(CollisionPolicy.Overwrite, OutputMode.ReplaceOriginal, CutPrecision.Exact));
        r.Engine.ReceivedOptions!.ListedNow!().Should().Equal(r.Vm.Items.Select(i => i.Path), "T-298: the run can ask for the list as it is");
        r.Player.Calls.Should().Contain("Unload");
    }

    // ---- SPEC-011 I111: which originals Delete originals offers ----------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R111-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R111_F1_NothingIsOffered_WhileARunIsInFlight_AndARowWithoutAnOutputIsNeverOffered()
    {
        var dir = TempDirFor("SC-bulk-cut-R111-F1");
        var r = Build(withDisposer: true);
        var a = await ValidRowAsync(r, Original(dir, "a.mp4"));
        var b = await ValidRowAsync(r, Original(dir, "b.mp4"));
        b.IsCheckedByUser = false;
        r.Engine.ResultFactory = WritesOutputs();

        await RunAsync(r); // run 1: only a is ticked, and its output is written

        a.RowState.Should().Be(RowState.Done);
        a.IsCheckedByUser = false;
        b.IsCheckedByUser = true;
        r.Vm.DeletableOriginalCount.Should().Be(1, "precondition: a is Done with an output, so the run in flight is what excludes it below");

        var midCount = -1;
        var midCan = true;
        r.Engine.BeforeReturn = () =>
        {
            midCount = r.Vm.DeletableOriginalCount;
            midCan = r.Vm.CanDeleteOriginals;
        };
        r.Engine.ResultFactory = (items, _) => FakeBulkTrimEngine.AllDone(items); // run 2 writes no output for b

        await RunAsync(r);

        midCount.Should().Be(0, "a run is in flight");
        midCan.Should().BeFalse();
        b.RowState.Should().Be(RowState.Done, "precondition: b ran, so only its missing output keeps it from being offered");
        File.Exists(Path.Combine(dir, "b_trimmed.mp4")).Should().BeFalse("precondition: run 2 wrote no output for b");
        r.Vm.DeletableOriginalCount.Should().Be(1, "a only: b is Done but its output was never written");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R111-F2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R111_F2_AnOriginalThatIsGone_IsNoLongerOffered()
    {
        var dir = TempDirFor("SC-bulk-cut-R111-F2");
        var r = Build(withDisposer: true);
        var path = Original(dir, "a.mp4");
        await ValidRowAsync(r, path);
        r.Engine.ResultFactory = WritesOutputs();

        await RunAsync(r);

        r.Vm.DeletableOriginalCount.Should().Be(1, "precondition: a is Done with an output and its original");

        File.Delete(path);

        r.Vm.DeletableOriginalCount.Should().Be(0);
        r.Vm.CanDeleteOriginals.Should().BeFalse();
        r.Vm.DeleteOriginalsLabel.Should().Be("\u2715 Delete originals");
    }

    // ---- SPEC-011 I112: the confirmation defaults to No ------------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R112-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R112_F1_DeleteOriginals_WithTheConfirmationLeftAtItsDefault_TouchesNothing()
    {
        var dir = TempDirFor("SC-bulk-cut-R112-F1");
        var r = Build(withDisposer: true);
        var path = Original(dir, "a.mp4");
        var a = await ValidRowAsync(r, path);
        r.Engine.ResultFactory = WritesOutputs();

        await RunAsync(r);

        r.Vm.DeletableOriginalCount.Should().Be(1, "precondition: the original is offered, so only the confirmation can refuse it");

        r.Vm.DeleteOriginals(); // ConfirmDeleteOriginals left at its default

        r.Disposer.Disposed.Should().BeEmpty();
        File.Exists(path).Should().BeTrue();
        a.RowState.Should().Be(RowState.Done);
    }

    // ---- SPEC-011 I133: auto-delete fires only on a Completed batch ------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R133-D1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R133_D1_ACancelledBatch_NeverAutoDeletes_EvenWithADoneRow()
    {
        var dir = TempDirFor("SC-bulk-cut-R133-D1");
        var r = Build(withDisposer: true);
        var pathA = Original(dir, "a.mp4");
        var a = await ValidRowAsync(r, pathA);
        await ValidRowAsync(r, Original(dir, "b.mp4"));
        r.Vm.AutoDeleteOriginals = true;
        r.Engine.BeforeReturn = () => r.Vm.CancelCommand.Execute(null);
        r.Engine.ResultFactory = (items, _) =>
        {
            File.WriteAllBytes(items[0].DesiredOutputPath, new byte[512 * 1024]);
            return Ledger(
                BatchOutcome.Cancelled,
                ResultOf(items[0], ItemOutcome.Done),
                ResultOf(items[1], ItemOutcome.Cancelled));
        };

        await RunAsync(r);

        r.Vm.BatchState.Should().Be(BulkBatchState.Cancelled);
        r.Disposer.Disposed.Should().BeEmpty();
        File.Exists(pathA).Should().BeTrue();
        a.RowState.Should().Be(RowState.Done);
        r.Vm.DeletableOriginalCount.Should().Be(1, "a Done row with an output is offered, so only the batch state stopped the sweep");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R133-D2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R133_D2_ABlockedBatch_NeverAutoDeletes_EvenWithADoneRowFromAnEarlierRun()
    {
        var dir = TempDirFor("SC-bulk-cut-R133-D2");
        var r = Build(withDisposer: true);
        var pathA = Original(dir, "a.mp4");
        var a = await ValidRowAsync(r, pathA);
        var b = await ValidRowAsync(r, Original(dir, "b.mp4"));
        b.IsCheckedByUser = false;
        r.Engine.ResultFactory = WritesOutputs();

        await RunAsync(r); // run 1, auto-delete off: a is Done with an output

        a.RowState.Should().Be(RowState.Done);
        a.IsCheckedByUser = false;
        b.IsCheckedByUser = true;
        r.Vm.AutoDeleteOriginals = true;
        r.Engine.ResultFactory = (items, _) => Ledger(BatchOutcome.Blocked, ResultOf(items.Single(), ItemOutcome.NotStarted));

        await RunAsync(r); // run 2: blocked

        r.Vm.BatchState.Should().Be(BulkBatchState.Blocked);
        r.Disposer.Disposed.Should().BeEmpty();
        File.Exists(pathA).Should().BeTrue();
        r.Vm.DeletableOriginalCount.Should().Be(1, "a is still offered: only the batch state stopped the sweep");
    }

    // ---- contracts: AddFilesAsync, Clear, the Recycle Bin ----------------------------------------

    [Fact]
    [Trait("case", "SC-bulk-cut-R170-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R170_F1_AddFilesAsync_WithANullList_IsANoOp()
    {
        var r = Build();

        Func<Task> add = () => r.Vm.AddFilesAsync(null);
        await add.Should().NotThrowAsync();

        r.Vm.Items.Should().BeEmpty();
        r.Settings.LastInputDir.Should().BeNull();
        r.Vm.SelectedItem.Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R170-F2")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R170_F2_AddFilesAsync_WithOnlyBlankEntries_AddsNothingAndScansNothing()
    {
        var r = Build();

        Func<Task> add = () => r.Vm.AddFilesAsync(new[] { string.Empty, "   " });
        await add.Should().NotThrowAsync();

        r.Vm.Items.Should().BeEmpty();
        r.Probe.GetKeyframesCallCount.Should().Be(0);
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R172-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R172_F1_ClearAll_IsANoOp_WhileARunIsInFlight()
    {
        var r = Build();
        var a = await ValidRowAsync(r, P("a"));
        var b = await ValidRowAsync(r, P("b"));
        r.Vm.CanClear.Should().BeTrue("precondition: before the run the list can be cleared, so the run in flight is the only fault");
        bool? canClear = null;
        var midCount = -1;
        r.Engine.BeforeReturn = () =>
        {
            canClear = r.Vm.CanClear;
            r.Vm.Clear();
            midCount = r.Vm.Items.Count;
        };

        await RunAsync(r);

        canClear.Should().BeFalse();
        midCount.Should().Be(2, "Clear did nothing mid-run");
        r.Vm.Items.Should().HaveCount(2);
        a.RowState.Should().Be(RowState.Done);
        b.RowState.Should().Be(RowState.Done);
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-R173-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public async Task SC_bulk_cut_R173_F1_AFailingRecycleBinEmpty_NeverTurnsASuccessfulBatchIntoAFailedOne()
    {
        var dir = TempDirFor("SC-bulk-cut-R173-F1");
        var r = Build(withDisposer: true);
        var path = Original(dir, "a.mp4");
        await ValidRowAsync(r, path);
        r.Vm.AutoDeleteOriginals = true;
        r.Vm.ConfirmPermanentDeletion = () => true;
        r.Vm.AutoEmptyRecycleBin = true;
        var emptied = 0;
        r.Vm.EmptyRecycleBinAction = () =>
        {
            emptied++;
            throw new InvalidOperationException("shell refused");
        };
        r.Engine.ResultFactory = WritesOutputs();
        r.Vm.AutoEmptyRecycleBin.Should().BeTrue("precondition: the bin sweep is armed");

        Func<Task> run = () => r.Vm.RunBatchAsync();
        await run.Should().NotThrowAsync("the failing bin sweep is swallowed");

        emptied.Should().Be(1, "precondition: the failing action really ran");
        r.Vm.BatchState.Should().Be(BulkBatchState.Completed);
        r.Vm.Operation.State.Should().Be(OperationState.Completed);
        r.Vm.Operation.ResultSummary.Should().Be("Trimmed 1 \u00b7 Sent 1 original(s) to the Recycle Bin");
        File.Exists(path).Should().BeFalse("the original was sent to the bin before the sweep failed");
        r.Split.WasCalled.Should().BeFalse();
    }

    // ---- T-333: the History toggle of the Edit popup (SPEC-011 I201) --------------------------------

    private static Rig EditingWithOneEarlierCut()
    {
        var rig = Build(profiles: new[] { new CutProfile("Series", Sec(32), null) });
        rig.Vm.SelectedProfile = rig.Vm.Profiles.Single();
        rig.Vm.EditProfileCommand.Execute(null);
        rig.Vm.NudgeIntroCommand.Execute("5");
        return rig;
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-screen-R201-S1")]
    [Trait("serves-spec", "SPEC-011")]
    public void SC_bulk_cut_screen_R201_S1_TheHistory_OpensClosed_EveryTime()
    {
        var rig = EditingWithOneEarlierCut();
        rig.Vm.ShowProfileHistory = true;
        rig.Vm.IsProfileHistoryShown.Should().BeTrue("precondition: opened");
        rig.Vm.EndProfileEditCommand.Execute(null);

        rig.Vm.EditProfileCommand.Execute(null);

        rig.Vm.ShowProfileHistory.Should().BeFalse();
        rig.Vm.IsProfileHistoryShown.Should().BeFalse();
        rig.Vm.ProfileHistoryLabel.Should().Be("History (1)");
    }

    [Fact]
    [Trait("case", "SC-bulk-cut-screen-R201-F1")]
    [Trait("serves-spec", "SPEC-011")]
    public void SC_bulk_cut_screen_R201_F1_WithNoEarlierCut_NothingIsShown_AndTheReasonIsGiven()
    {
        var rig = Build(profiles: new[] { new CutProfile("Series", Sec(32), null) });
        rig.Vm.SelectedProfile = rig.Vm.Profiles.Single();
        rig.Vm.EditProfileCommand.Execute(null);

        rig.Vm.ShowProfileHistory = true;

        rig.Vm.HasProfileVersions.Should().BeFalse();
        rig.Vm.IsProfileHistoryShown.Should().BeFalse();
        rig.Vm.ProfileHistoryUnavailableReason.Should().Be("No earlier cuts yet. One is kept here when you change the intro or the outro.");
    }
}
