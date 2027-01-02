using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VideoSplitJoiner.App.Io;
using VideoSplitJoiner.App.Media;
using VideoSplitJoiner.App.Settings;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Profiles;
using VideoSplitJoiner.Core.Split;
using VideoSplitJoiner.Core.Thumbnails;

namespace VideoSplitJoiner.App.ViewModels;

/// <summary>
/// The batch lifecycle of a Bulk Cut run (D-004 / T-096): mirrors <see cref="BatchOutcome"/> with the
/// two pre-terminal states the tab VM owns (<see cref="Preparing"/> / <see cref="Running"/>).
/// </summary>
public enum BulkBatchState
{
    /// <summary>No run yet, or reset.</summary>
    Idle,

    /// <summary>
    /// Run was pressed while rows in its scope were still settling; the batch starts by itself when they have (T-253,
    /// SPEC-011).
    /// </summary>
    WaitingForScans,

    /// <summary>Building the runnable list + seeding the estimate (before the engine loop starts).</summary>
    Preparing,

    /// <summary>The engine loop is running.</summary>
    Running,

    /// <summary>Every row finished Done.</summary>
    Completed,

    /// <summary>Ran to the end but ≥1 row Failed / Skipped.</summary>
    CompletedWithFailures,

    /// <summary>Cancelled mid-batch.</summary>
    Cancelled,

    /// <summary>A batch disk pre-flight blocked the whole run before any ffmpeg ran.</summary>
    Blocked,

    /// <summary>
    /// T-277 (SPEC-011 I45/I47): the run failed before the engine returned a result — the engine threw. The rows it
    /// queued are back in their computed states; the operation carries the mapped error (SPEC-016).
    /// </summary>
    Failed,
}

/// <summary>
/// The outcome of one apply gesture — ⧉ apply-to-all, a profile apply, or the set-at-playhead fan-out (D-004
/// matrix #17, T-173): how many rows the cut was written to, which of those it <b>invalidated</b> (reported, never
/// silently dropped), which are still waiting for their keyframe scan, and how many in-scope targets were skipped
/// because they have no duration yet. A snapshot of the click (D-005 OQ3) — never re-read from the rows later.
/// Built only by <see cref="ApplyOutcome"/>.
/// </summary>
/// <param name="AppliedCount">Number of target rows the cut was written to.</param>
/// <param name="InvalidatedRows">The applied rows whose cut cannot produce a valid trim: a ready row judged by
/// <see cref="BulkItemViewModel.IsValidCut"/>, a row still scanning only when no snap can rescue it
/// (<see cref="BulkItemViewModel.IsCutHopelessBeforeSnap"/>).</param>
/// <param name="InvalidStillScanningCount">How many of <paramref name="InvalidatedRows"/> were still scanning at the
/// click, so are not red yet.</param>
/// <param name="PendingSnapRows">Applied rows still scanning whose verdict waits for the scan.</param>
/// <param name="SkippedNotLoadedCount">In-scope targets with no duration yet (not probed, or the probe failed), left
/// untouched. Unticked rows are out of scope, never counted here.</param>
public sealed record ApplyToAllReport(
    int AppliedCount,
    IReadOnlyList<BulkItemViewModel> InvalidatedRows,
    int InvalidStillScanningCount,
    IReadOnlyList<BulkItemViewModel> PendingSnapRows,
    int SkippedNotLoadedCount);

/// <summary>
/// T-288 — which part of a row's cut an apply writes onto the other ticked rows. The two "→ all ticked" gestures
/// write only the part they name; the per-row ⧉ "all" button and the profile apply copy <see cref="Both"/>.
/// </summary>
[Flags]
internal enum CutParts
{
    /// <summary>Nothing (never passed; makes the flag set total).</summary>
    None = 0,

    /// <summary>The intro-end, absolute from the start of each file.</summary>
    Intro = 1,

    /// <summary>The outro-start, measured from the END of each file (the source's tail length).</summary>
    Outro = 2,

    /// <summary>Both parts — the whole cut.</summary>
    Both = Intro | Outro,
}

/// <summary>
/// Why a profile-thumbnail attach attempt ended the way it did (T-107 store-and-attach, T-129 reporting).
/// <see cref="Attached"/> is success; every other member is a distinct, user-explainable failure. The
/// DELIBERATE gesture (<see cref="BulkCutViewModel.UploadThumbnail"/>) turns a failure into a message on
/// the screen's existing error surface; the AUTO capture on save
/// (<see cref="BulkCutViewModel.SaveProfileWithAutoThumbnailAsync"/>) keeps ignoring it, because a
/// best-effort side effect of "Save" must never interrupt the save.
/// </summary>
public enum ThumbnailAttachOutcome
{
    /// <summary>The image was copied into the store and its path folded onto the profile.</summary>
    Attached,

    /// <summary>No profile was supplied — there is nothing to hang a thumbnail off.</summary>
    NoProfile,

    /// <summary>No image path was supplied (null / blank) — nothing was chosen.</summary>
    NoImageChosen,

    /// <summary>The named profile is not persisted yet, so a thumbnail cannot be attached to it.</summary>
    ProfileNotSaved,

    /// <summary>The chosen image is missing or unusable as a source (the store refused it).</summary>
    ImageUnreadable,

    /// <summary>
    /// The chosen file is not an image at all — its leading bytes match no format the picker offers
    /// (T-170). Distinct from <see cref="ImageUnreadable"/>, which is a real image the store could not
    /// take; this one never should have been offered to the store.
    /// </summary>
    NotAnImage,

    /// <summary>The store could not copy the image in (locked target, unwritable root, I/O error).</summary>
    StoreFailed,
}

/// <summary>
/// The Bulk Cut tab view-model (D-004 / T-096): a list of <see cref="BulkItemViewModel"/> rows, an
/// aggregate <see cref="OperationViewModel"/> (overall bar + taskbar/title + the batch cancel), the
/// apply-to-all gesture (outro measured FROM END, each target re-snapped + re-validated), and
/// <see cref="RunBatchAsync"/> which <b>delegates</b> the whole batch to the T-095
/// <see cref="IBulkTrimEngine.RunAsync"/> — the VM owns NO batch loop / collision resolution / disk
/// pre-flight / cancel-sweep. Mirrors <see cref="JoinViewModel"/> throughout; deliberately WPF-free.
/// </summary>
public sealed class BulkCutViewModel : ObservableObject
{
    private readonly IMediaProbe _probe;
    private readonly ISplitEngine _splitEngine;
    private readonly IThumbnailService _thumbnails;
    private readonly IAppSettings _settings;
    private readonly IBulkTrimEngine _bulkTrimEngine;
    private readonly ProfileThumbnailStore _thumbnailStore;

    // T-107: width (px) of the auto-captured intro-end frame stored as a profile's default thumbnail
    // (displayed tiny in the picker, but stored crisp so an upload/override reads cleanly too).
    /// <summary>
    /// The ONE width every thumbnail source stores at (SPEC-007 I74) — auto capture, snapshot, and
    /// (since T-169) uploads too.
    ///
    /// <para>Raised 96 -> 320 by T-169's decision. 96 was chosen when the picture was only ever shown in
    /// a 28px chip; the hover preview shows it at several times that, and this app's OTHER hover preview
    /// — the scrub bar's — already captures at 160 and displays 160x90. Leaving profiles at 96 would have
    /// shipped a preview narrower than one the app already has.</para>
    ///
    /// <para>Raised 320 -> 640 by T-172 (G-056), when the hover card's picture box was a fixed 320 DIPs. Since
    /// T-180 (G-058) the box follows the picture's own width up to <c>ProfilePreviewCardMaxWidth</c> (640 in
    /// <c>BulkCutView.xaml</c>), and a test pins that cap EQUAL to this width, so a stored capture shows one
    /// picture pixel per screen pixel at 100% display scaling and the two cannot drift. Measured: a single-frame
    /// grab takes ~119 ms at 320, 640, 960 and 1920 alike, so the width costs bytes, not time — and an
    /// 11-profile backup grows from ~0.10–0.26MB to ~0.23–1.1MB, which is why this is a cap and not "keep the
    /// original".</para>
    ///
    /// <para>Existing pictures keep whatever width they were saved at until they are next used: a profile records
    /// no source video, so nothing can be re-grabbed at rest — but APPLYING a profile supplies one, and since
    /// T-181 an apply re-takes a picture narrower than <see cref="LowResolutionPictureWidth"/> from the video it
    /// was just applied to (<see cref="PendingPictureRefresh"/>). Until then the card says the picture is low
    /// resolution (SPEC-007 I109).</para>
    /// </summary>
    internal const int ProfileThumbnailWidth = 640;

    /// <summary>
    /// T-181 (G-058) — a stored picture narrower than this many pixels is re-taken at
    /// <see cref="ProfileThumbnailWidth"/> when its profile is applied. It is the hover card's minimum box width
    /// (<c>ProfilePreviewCardWidth</c> in <c>BulkCutView.xaml</c>, which a test pins equal), the same width below
    /// which the card shows its low-resolution note — so "the card flags it" and "applying re-takes it" are one
    /// condition.
    /// </summary>
    internal const int LowResolutionPictureWidth = 320;

    /// <summary>
    /// Default settle window (T-115) before a SETTLED row selection opens in the shared preview player.
    /// Short enough to feel instant on a deliberate single click (~250ms is imperceptible), long enough
    /// to coalesce a fast arrow/scroll through rows into ONE FFME open (the heavy decoder init) — only
    /// the row you land on opens, not every row swept past.
    /// </summary>
    public static readonly TimeSpan DefaultSelectionOpenDebounce = TimeSpan.FromMilliseconds(250);

    // §3 — the single bounded scan gate, owned here and shared into every row (max 3 concurrent ffprobe scans).
    private readonly SemaphoreSlim _scanGate = new(3, 3);

    // T-108 — a SEPARATE bounded gate shared into every row so a large batch caps concurrent ffmpeg
    // cut-point frame grabs at 3. Deliberately NOT the scan gate: frame thumbnails are eye-candy, and
    // sharing the scan gate would let ffmpeg grabs starve the ffprobe keyframe scans a run waits for (T-253).
    private readonly SemaphoreSlim _thumbnailGate = new(3, 3);

    // T-205: holds the row, hover and re-take pictures back while a batch reads the disk. Shared into every row and the preview, and by
    // the app with the other screens.
    private readonly ReaderHold _readers;

    // T-253 (SPEC-011): the rows a Run pressed while some of them still scanned will cut, fixed at the click; a row removed
    // while the run waits leaves it (OnItemsChanged). Null when no such run is waiting or running.
    private List<BulkItemViewModel>? _runScope;

    // T-253: completed by RaiseRunState so a waiting run re-checks its scope. Created with RunContinuationsAsynchronously
    // and awaited with the context captured, so the re-check never runs inside the row's own call stack.
    private TaskCompletionSource? _settled;

    // T-108 test seams: the per-row grab debounce + delay func, forwarded into each row. Null ⇒ each row
    // uses its production defaults (BulkItemViewModel.DefaultThumbnailDebounce over Task.Delay).
    private readonly TimeSpan? _thumbnailDebounce;
    private readonly Func<TimeSpan, CancellationToken, Task>? _thumbnailDelay;

    // T-115: the preview-open debounce interval + delay-func seams (mirrors the T-108 thumbnail seams).
    // Production = DefaultSelectionOpenDebounce over Task.Delay; tests inject an immediate/gated delay so
    // the debounced open is deterministic.
    private readonly TimeSpan _selectionOpenDebounce;
    private readonly Func<TimeSpan, CancellationToken, Task> _selectionOpenDelay;

    // T-115: the pending debounced preview-open request. Swapped — and the prior one cancelled — on every
    // selection change (latest-wins), and cancelled outright on a null/clear selection and when a batch run
    // starts, so a stale open can never land after an Unload / after the run's Stop.
    private CancellationTokenSource? _openCts;

    // T-288: the row the NEXT ready of the shared player is for — set just before the debounced open is sent, cleared by a
    // selection change, a cancelled open, an unload or the seek it was waiting for. Seeking from it (and only on the
    // IsReady notification) puts the playhead on the row's requested intro-end once, and never again for that open.
    private BulkItemViewModel? _seekOnReadyRow;

    // T-128 / review finding #3: set while a bulk selection write is in flight so the per-row
    // PropertyChanged fan-out does not trigger one O(N) batch refresh per row.
    // T-144: how a deleted original is disposed of. NULL means deletion is UNAVAILABLE rather than
    // "delete permanently" - a test that forgets to inject one must not be able to bin real files, and
    // the same defensive default is why Exact+ReplaceOriginal refuses without a disposer (T-130).
    private readonly IOriginalDisposer? _originalDisposer;

    private bool _suspendRunStateRefresh;

    private readonly object _progressLock = new();

    // T-298: the listed videos as of the list's last change, for a run that asks from its own thread. Replaced, never edited.
    private volatile string[] _listedNow = Array.Empty<string>();
    private double _lastOverall;

    private BulkBatchState _batchState = BulkBatchState.Idle;
    private CollisionPolicy _collisionPolicy = CollisionPolicy.AutoSuffix;
    private bool _overwrite;
    private bool _replaceOriginal;

    private bool _exactCut;
    private ApplyToAllReport? _applyToAllReport;

    // T-181: the picture re-take on apply. The generation is bumped by every change to a profile's picture or
    // to the profile's existence, from ONE view-model-wide counter, so it only ever increases (a delete bumps the
    // name and keeps the entry — a re-created profile never lands back on a value captured earlier). A refresh
    // attaches only if the generation it captured is still current. One refresh in flight per name.
    private readonly Dictionary<string, long> _pictureGenerations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task> _pictureRefreshes = new(StringComparer.OrdinalIgnoreCase);

    // The report each in-flight re-take will announce under: the latest apply of that profile's name, so re-applying
    // the same profile while its grab is in flight moves the note to the newer summary instead of losing it.
    private readonly Dictionary<string, ApplyToAllReport> _pictureRefreshReports = new(StringComparer.OrdinalIgnoreCase);
    private string? _profilePictureRefreshKeptPath;

    // T-185: the run's own report — what the batch trimmed, what the automatic sweep binned, what the auto-clear took
    // away — without the volatile "Kept in the list" part. A manual delete sweep rebuilds the summary as this plus its
    // own latest line, so retrying never grows the line or leaves a stale clause, and a summary some other gesture
    // wrote since (a profile backup, say) is never mistaken for the run's report. Null when no clean run's report stands.
    private string? _runReport;
    private long _pictureGenerationCounter;
    private string? _profilePictureRefreshNote;
    private IReadOnlyList<BulkTrimItemResult> _lastFailedItems = Array.Empty<BulkTrimItemResult>();
    private BulkItemViewModel? _selectedItem;
    private CutProfile? _selectedProfile;

    // T-313: the Edit popup's pinned profile and the offsets it opened with (what Revert restores).
    private CutProfile? _editedProfile;
    private TimeSpan _editOpenedIntro;
    private TimeSpan? _editOpenedOutro;

    // T-333: the offsets the last nudge of this edit wrote, or null when none has (a new edit, a Revert, a Restore). A
    // move that finds the profile still at them continues the same run and adds no version (D2); a cut that another
    // gesture wrote meanwhile is not this run's own, so the next move keeps it.
    private (TimeSpan Intro, TimeSpan? Outro)? _lastMove;
    private IReadOnlyList<CutProfileVersion> _editedProfileVersions = Array.Empty<CutProfileVersion>();
    private bool _showProfileHistory;

    // T-314: what the Edit popup's name box holds, and the rename failure this VM reported (retracted by the next
    // successful rename, and only it).
    private string _editedProfileName = string.Empty;
    private UserFacingError? _renameError;

    /// <summary>T-314 — how long a picture grab is waited for before ffmpeg is stopped: Rename waits for it too.</summary>
    internal TimeSpan GrabTimeLimit { get; set; } = TimeSpan.FromMinutes(1);

    // T-314: picture grabs not yet landed. Each writes to whoever holds its profile's name when it returns, so Rename
    // waits for them: a rename in between would lose the picture, or give it to a profile that took the old name.
    private int _grabsInFlight;

    // T-129: the LAST failure this VM reported for an explicit thumbnail upload, remembered only so a
    // later successful upload retracts ITS OWN message and never a batch failure sharing the surface.
    private UserFacingError? _thumbnailUploadError;

    /// <summary>
    /// Create the tab VM sharing the App's media probe / split engine / thumbnail service / settings.
    /// When <paramref name="bulkTrimEngine"/> is null a real <see cref="BulkTrimEngine"/> is default-
    /// constructed over the SAME <paramref name="splitEngine"/> + a <see cref="KeptMiddleRequestBuilder"/>
    /// over the SAME <paramref name="probe"/> (no second engine / probe); tests inject a fake.
    /// <paramref name="player"/> is the single shared mini-preview player (T-100): selecting a row opens
    /// that file in THIS one FFME-backed <see cref="PlayerViewModel"/> (never a player per row). The
    /// composition root passes the Bulk tab's own <see cref="FfmeMediaPlayer"/>; when omitted it defaults
    /// to a no-op <see cref="NullMediaPlayer"/> so existing constructions / tests keep compiling.
    /// <paramref name="selectionOpenDebounce"/> / <paramref name="selectionOpenDelay"/> are the T-115 test
    /// seams for the preview-open debounce (default = <see cref="DefaultSelectionOpenDebounce"/> over
    /// <see cref="Task.Delay(TimeSpan, CancellationToken)"/>); tests inject an immediate/gated delay so the
    /// debounced open is deterministic, mirroring the T-108 thumbnail seams.
    /// </summary>
    public BulkCutViewModel(
        IMediaProbe probe,
        ISplitEngine splitEngine,
        IThumbnailService thumbnails,
        IAppSettings settings,
        IBulkTrimEngine? bulkTrimEngine = null,
        IMediaPlayer? player = null,
        ProfileThumbnailStore? thumbnailStore = null,
        TimeSpan? thumbnailDebounce = null,
        Func<TimeSpan, CancellationToken, Task>? thumbnailDelay = null,
        TimeSpan? selectionOpenDebounce = null,
        Func<TimeSpan, CancellationToken, Task>? selectionOpenDelay = null,
        ISmartCutEngine? smartCut = null,
        IOriginalDisposer? originalDisposer = null,
        ReaderHold? readers = null)
    {
        _readers = readers ?? new ReaderHold();
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _splitEngine = splitEngine ?? throw new ArgumentNullException(nameof(splitEngine));
        _thumbnails = thumbnails ?? throw new ArgumentNullException(nameof(thumbnails));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        // T-125: the default batch runner also gets a smart-cut engine, so CutPrecision.Exact has
        // something to route to. Only built when a real ffmpeg runner is available (tests inject their
        // own engine and never reach this branch).
        // T-130: the disposer is passed too, so an Exact cut that replaces originals swaps the produced
        // file in through OriginalReplacer (backup + restore-on-failure + Recycle Bin) instead of the
        // combination being refused.
        _bulkTrimEngine = bulkTrimEngine ?? new BulkTrimEngine(
            _splitEngine,
            new KeptMiddleRequestBuilder(_probe),
            smartCut,
            new RecycleBinOriginalDisposer());
        _thumbnailDebounce = thumbnailDebounce; // T-108 test seams (null ⇒ per-row production defaults)
        _thumbnailDelay = thumbnailDelay;

        // T-115 preview-open debounce seams (null ⇒ production defaults; tests inject immediate/gated).
        _originalDisposer = originalDisposer;

        // T-186: the footer options are remembered. Seeded straight into the fields the run reads - not through the
        // setters - so a restore writes nothing back; absent = off, today's default.
        _overwrite = _settings.BulkOverwrite ?? false;
        _exactCut = _settings.BulkExactCut ?? false;
        _replaceOriginal = _settings.BulkReplaceOriginals ?? false;

        _selectionOpenDebounce = selectionOpenDebounce is { } d && d > TimeSpan.Zero ? d : DefaultSelectionOpenDebounce;
        _selectionOpenDelay = selectionOpenDelay ?? ((wait, ct) => Task.Delay(wait, ct));

        // T-107: the file store for profile thumbnails (T-106). Default = the per-user root; tests inject a
        // store over a temp root. Constructing it is side-effect-free (only resolves a root string).
        _thumbnailStore = thumbnailStore ?? new ProfileThumbnailStore();

        // T-100: the ONE shared preview player, reusing the injected thumbnail service (mirrors how
        // SplitViewModel constructs its Player). Null player → inert NullMediaPlayer (tests / no-preview).
        Player = new PlayerViewModel(player ?? NullMediaPlayer.Instance, _thumbnails, _readers);

        Operation = new OperationViewModel();
        Items = new ObservableCollection<BulkItemViewModel>();
        Items.CollectionChanged += OnItemsChanged;
        Operation.PropertyChanged += OnOperationChanged;

        AddFilesCommand = new RelayCommand(p => _ = AddFilesAsync(AsPaths(p)));
        RemoveCommand = new RelayCommand(p => Remove(p as BulkItemViewModel), _ => true);
        ClearCommand = new RelayCommand(_ => Clear(), _ => CanClear);
        DeleteOriginalsCommand = new RelayCommand(_ => DeleteOriginals(), _ => CanDeleteOriginals);
        ApplyToAllCommand = new RelayCommand(p => ApplyToAll(p as BulkItemViewModel), _ => Items.Count > 1);
        SelectAllItemsCommand = new RelayCommand(_ => SetAllItemsChecked(true), _ => CanChangeSelection);
        SelectNoItemsCommand = new RelayCommand(_ => SetAllItemsChecked(false), _ => CanChangeSelection);
        RunBatchCommand = new RelayCommand(_ => _ = RunBatchAsync(), _ => CanRunBatch);
        SetIntroAtPlayheadCommand = new RelayCommand(_ => SetIntroAtPlayhead(), _ => CanSetCutAtPlayhead);
        SetOutroAtPlayheadCommand = new RelayCommand(_ => SetOutroAtPlayhead(), _ => CanSetCutAtPlayhead);
        SetIntroAtPlayheadForAllCommand = new RelayCommand(_ => SetIntroAtPlayheadForAll(), _ => CanSetCutAtPlayhead);
        SetOutroAtPlayheadForAllCommand = new RelayCommand(_ => SetOutroAtPlayheadForAll(), _ => CanSetCutAtPlayhead);
        CancelCommand = Operation.CancelCommand;

        // T-103: cut-profile commands — thin glue over the T-102 applier/persistence (no new model/persistence).
        Profiles = new ObservableCollection<CutProfile>();
        SaveProfileCommand = new RelayCommand(p => _ = SaveProfileWithAutoThumbnailAsync(p as string), _ => CanSaveProfile);
        ApplyProfileToSelectedCommand = new RelayCommand(_ => ApplyProfileToSelected(), _ => CanApplyProfileToSelected);
        ApplyProfileToAllCommand = new RelayCommand(_ => ApplyProfileToAll(), _ => CanApplyProfileToAll);
        DeleteProfileCommand = new RelayCommand(_ => DeleteSelectedProfile(), _ => HasSelectedProfile);
        ExportProfilesCommand = new RelayCommand(_ => ExportProfiles(), _ => HasProfiles);
        ImportProfilesCommand = new RelayCommand(_ => ImportProfiles());
        SnapshotProfileThumbnailCommand = new RelayCommand(
            _ => _ = SnapshotProfileThumbnailAsync(), _ => CanSnapshotProfileThumbnail);

        // T-313: the Edit popup (move a saved profile's intro / outro by a few seconds).
        EditProfileCommand = new RelayCommand(_ => BeginProfileEdit(), _ => CanBeginProfileEdit);
        EndProfileEditCommand = new RelayCommand(_ => EndProfileEdit(), _ => IsEditingProfile);
        NudgeIntroCommand = new RelayCommand(p => NudgeIntro(p), p => CanNudgeIntro(p));
        NudgeOutroCommand = new RelayCommand(p => NudgeOutro(p), p => CanNudgeOutro(p));
        RevertProfileEditCommand = new RelayCommand(_ => RevertProfileEdit(), _ => CanRevertProfileEdit);
        RestoreProfileVersionCommand = new RelayCommand(p => RestoreProfileVersion(p), p => CanRestoreProfileVersion(p));
        RenameProfileCommand = new RelayCommand(_ => RenameEditedProfile(), _ => CanRenameProfile);

        RefreshProfiles(); // project the persisted CutProfiles into the observable list on construct

        // T-101: the two "set at playhead" gestures enable only with a selected row AND a ready
        // preview player (a null-duration player has no real playhead to capture) — re-raise their
        // guards when the shared player's readiness flips (mirrors SplitViewModel.OnPlayerChanged).
        Player.PropertyChanged += OnPlayerChanged;
    }

    // ---- State ------------------------------------------------------------------------------

    /// <summary>The rows to trim, in add order (batch input order).</summary>
    public ObservableCollection<BulkItemViewModel> Items { get; }

    /// <summary>The aggregate operation — overall bar, taskbar/title, and the batch cancel.</summary>
    public OperationViewModel Operation { get; }

    /// <summary>
    /// The single shared mini-preview player (T-100 / G-037) — the ONE FFME-backed decoder the whole
    /// tab reuses. Selecting a row (<see cref="SelectedItem"/>) opens THAT file here; there is never a
    /// player per row. T-101's preview pane binds transport/scrub to this.
    /// </summary>
    public PlayerViewModel Player { get; }

    /// <summary>
    /// The currently-selected row (two-way bound from the list, T-101). Changing it lights the row up
    /// instantly (selection + <see cref="HasSelection"/> + the command CanExecute states are set
    /// synchronously) and, after a short debounce, opens the row's <see cref="BulkItemViewModel.Path"/>
    /// in the ONE shared <see cref="Player"/> (a null selection — list cleared / nothing selected —
    /// cancels any pending open and unloads it instead).
    ///
    /// <para>T-115: the preview open is <b>debounced (~250ms) + latest-wins</b> — a newer selection
    /// cancels the pending open, so arrowing/scrolling through N rows opens only the row you SETTLE on,
    /// never one heavy FFME decoder init per row swept past (the selection-lag root cause). The debounce
    /// is an ADDITIONAL upstream throttle in front of — not a replacement for — the last-line safety:
    /// the settled open still goes through <see cref="PlayerViewModel.Open"/> →
    /// <see cref="FfmeMediaPlayer"/>'s built-in <see cref="MediaReopenGuard"/> (T-080), so even a switch
    /// inside the debounce window never issues Open while a prior Close is still in flight.</para>
    ///
    /// <para>The first <see cref="AddFilesAsync"/> auto-selects the first row for convenience; removing
    /// the selected row re-points the selection at a neighbour (or unloads) so it never opens a
    /// just-removed file.</para>
    /// </summary>
    public BulkItemViewModel? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (SetProperty(ref _selectedItem, value))
            {
                // T-115: the selection and everything cheap that depends on it (highlight, HasSelection,
                // the playhead + profile command CanExecute states) update SYNCHRONOUSLY — the row lights
                // up instantly, never waiting on the heavy FFME preview open. ONLY that open is deferred
                // (debounced + latest-wins) in OpenOrUnloadSelected below, so arrowing through N rows opens
                // just the settled one instead of thrashing the element with N decoder inits.
                OnPropertyChanged(nameof(HasSelection));
                RaisePlayheadCommandStates();
                RaiseProfileCommandStates(); // Save / Apply→selected depend on the selection (T-103)

                OpenOrUnloadSelected(value);
            }
        }
    }

    /// <summary>
    /// True when a row is selected — drives the preview pane (T-101): the pane shows the reused
    /// <see cref="PlayerView"/> when a row is selected, and its "select a video to preview" hint when
    /// not.
    /// </summary>
    public bool HasSelection => _selectedItem is not null;

    // ---- Cut profiles (T-103) ---------------------------------------------------------------

    /// <summary>
    /// The saved cut profiles projected from <see cref="IAppSettings.CutProfiles"/> into an observable
    /// list the profiles-bar <c>ComboBox</c> binds to. Refreshed from settings on construct and after
    /// every <see cref="SaveProfile"/> / <see cref="DeleteSelectedProfile"/> (T-102 owns the persistence).
    /// </summary>
    public ObservableCollection<CutProfile> Profiles { get; }

    /// <summary>The profile chosen in the bar's <c>ComboBox</c> — the source for Apply / Delete.</summary>
    public CutProfile? SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetProperty(ref _selectedProfile, value))
            {
                // T-313 (D2): a selection that becomes ANOTHER profile ends the edit (another chip was clicked, a new
                // profile was saved, a picture landed for another profile). A null never does: the bar's two-way
                // binding pushes one in the middle of every re-projection, which the popup's own saves cause.
                if (_editedProfile is { } edited
                    && value is not null
                    && !string.Equals(value.Name, edited.Name, StringComparison.OrdinalIgnoreCase))
                {
                    EndProfileEdit();
                }

                RaiseProfileCommandStates();
            }
        }
    }

    /// <summary>True when ≥1 profile is saved — drives the profiles bar's full-vs-empty affordance.</summary>
    public bool HasProfiles => Profiles.Count > 0;

    /// <summary>True when a profile is selected in the bar (gates Apply/Delete).</summary>
    public bool HasSelectedProfile => _selectedProfile is not null;

    /// <summary>
    /// T-135 — the snapshot gesture needs a profile to attach to AND a frame on screen to capture.
    /// </summary>
    public bool CanSnapshotProfileThumbnail => _selectedProfile is not null && _selectedItem is not null && Player.IsReady;

    /// <summary>Why the snapshot button is unavailable, or null when it is available.</summary>
    public string? SnapshotUnavailableReason =>
        _selectedProfile is null ? "Pick a cut profile first"
        : _selectedItem is null || !Player.IsReady ? "Play a video in the preview first"
        : null;

    // ---- Edit a saved profile (T-313) ---------------------------------------------------------

    /// <summary>
    /// T-313 (D2) — the persisted profile the Edit popup is moving, or null when no edit is open. Captured when the
    /// edit begins and re-pointed at the persisted profile of the same name (case-insensitive) after every
    /// re-projection of the bar, so the popup's readouts follow each save; the edit ends when there is none.
    /// </summary>
    public CutProfile? EditedProfile
    {
        get => _editedProfile;
        private set
        {
            var changed = SetProperty(ref _editedProfile, value);
            if (changed)
            {
                OnPropertyChanged(nameof(IsEditingProfile));
            }

            // T-333: the list is re-read on every set, an equal record too: it is derived from the settings, not from
            // the record, so it can never be left stale.
            var listed = RefreshProfileVersions();
            if (changed || listed)
            {
                RaiseProfileEditCommandStates();
            }
        }
    }

    // ---- The earlier cuts of the edited profile (T-333) -------------------------------------------

    /// <summary>
    /// T-333 — the edited profile's earlier cuts, newest first, without any that cuts as the profile does now (its
    /// Restore would do nothing). Empty when not editing. When a re-read equals the list held, the same instance stays
    /// and nothing is raised, so a picture landing in the background does not rebuild the rows.
    /// </summary>
    public IReadOnlyList<CutProfileVersion> EditedProfileVersions => _editedProfileVersions;

    /// <summary>T-333 — the toggle's words: the number of lines listed, or none.</summary>
    public string ProfileHistoryLabel =>
        _editedProfileVersions.Count == 0 ? "History" : $"History ({_editedProfileVersions.Count})";

    /// <summary>T-333 — whether there is any earlier cut to show; the toggle is disabled without one.</summary>
    public bool HasProfileVersions => _editedProfileVersions.Count > 0;

    /// <summary>T-333 — why the toggle is unavailable (its tooltip), or null when it is not.</summary>
    public string? ProfileHistoryUnavailableReason =>
        HasProfileVersions ? null : "No earlier cuts yet. One is kept here when you change the intro or the outro.";

    /// <summary>T-333 — whether the toggle is on; off whenever an edit begins.</summary>
    public bool ShowProfileHistory
    {
        get => _showProfileHistory;
        set
        {
            if (SetProperty(ref _showProfileHistory, value))
            {
                OnPropertyChanged(nameof(IsProfileHistoryShown));
            }
        }
    }

    /// <summary>T-333 — whether the list is drawn: the toggle is on and there is something to list.</summary>
    public bool IsProfileHistoryShown => _showProfileHistory && HasProfileVersions;

    /// <summary>Re-read the list of the edited profile. True when it changed (a different instance was taken).</summary>
    private bool RefreshProfileVersions()
    {
        IReadOnlyList<CutProfileVersion> listed = _editedProfile is { } edited
            ? _settings.ProfileHistory(edited.Name).Where(v => !CutsAs(v, edited)).ToList()
            : Array.Empty<CutProfileVersion>();
        if (listed.SequenceEqual(_editedProfileVersions))
        {
            return false;
        }

        _editedProfileVersions = listed;
        OnPropertyChanged(nameof(EditedProfileVersions));
        OnPropertyChanged(nameof(ProfileHistoryLabel));
        OnPropertyChanged(nameof(HasProfileVersions));
        OnPropertyChanged(nameof(ProfileHistoryUnavailableReason));
        OnPropertyChanged(nameof(IsProfileHistoryShown));
        return true;
    }

    /// <summary>An outro of 0 trims nothing (the hover card words it "none"), so it cuts as no outro does.</summary>
    private static bool CutsAs(CutProfileVersion version, CutProfile profile) =>
        version.IntroFromStart == profile.IntroFromStart
        && (version.OutroFromEnd ?? TimeSpan.Zero) == (profile.OutroFromEnd ?? TimeSpan.Zero);

    /// <summary>True while the Edit popup is open (<see cref="EditedProfile"/> is set); its <c>IsOpen</c> binds to this, one way.</summary>
    public bool IsEditingProfile => _editedProfile is not null;

    /// <summary>
    /// T-314 — the Edit popup's name box. Set to the profile's name when an edit begins and after a rename; a move
    /// leaves what the user has typed alone.
    /// </summary>
    public string EditedProfileName
    {
        get => _editedProfileName;
        set
        {
            if (SetProperty(ref _editedProfileName, value ?? string.Empty))
            {
                RaiseRenameStates();
            }
        }
    }

    /// <summary>
    /// T-314 (D2) — why the typed name cannot be taken now, or null when it can (or is unchanged, or nothing is being
    /// edited): blank after the trim, another profile already has it in any letter case (a rename never merges into or
    /// overwrites another profile), or a picture is still being taken.
    /// </summary>
    public string? RenameRefusal
    {
        get
        {
            if (_editedProfile is not { } edited)
            {
                return null;
            }

            var name = _editedProfileName.Trim();
            if (name.Length == 0)
            {
                return "Type a name for the profile.";
            }

            var other = _settings.CutProfiles.FirstOrDefault(
                p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(p.Name, edited.Name, StringComparison.OrdinalIgnoreCase));
            if (other is not null)
            {
                return $"Another profile is already called \"{other.Name}\".";
            }

            return _grabsInFlight > 0 && !string.Equals(name, edited.Name, StringComparison.Ordinal)
                ? "Rename waits until the picture has been taken."
                : null;
        }
    }

    /// <summary>
    /// T-313 (D1) — why the Edit button is unavailable, or null when it is available: with no profile saved, or none
    /// picked. The button is shown disabled with this as its tooltip, never hidden (SPEC-011 I110).
    /// </summary>
    public string? EditProfileUnavailableReason =>
        Profiles.Count == 0 ? "Save a cut profile first"
        : _selectedProfile is null ? "Pick a cut profile first"
        : null;

    /// <summary>Save-current-as is enabled only with a selected source row to capture the cut from.</summary>
    public bool CanSaveProfile => _selectedItem is not null;

    /// <summary>Apply→selected needs both a chosen profile and a selected target row.</summary>
    public bool CanApplyProfileToSelected => _selectedProfile is not null && _selectedItem is not null;

    /// <summary>Apply→all needs a chosen profile and at least one user-checked row to apply it to.</summary>
    public bool CanApplyProfileToAll => _selectedProfile is not null && Items.Any(i => i.IsCheckedByUser);

    /// <summary>The batch lifecycle state.</summary>
    public BulkBatchState BatchState
    {
        get => _batchState;
        private set
        {
            if (SetProperty(ref _batchState, value))
            {
                OnPropertyChanged(nameof(RunScopeSummary));   // T-253: a waiting run's line describes that run
            }
        }
    }

    /// <summary>How output-path collisions are resolved (default <see cref="CollisionPolicy.AutoSuffix"/>).</summary>
    public CollisionPolicy CollisionPolicy
    {
        get => _collisionPolicy;
        set
        {
            if (RefuseRunOptionWrite())
            {
                return;
            }

            SetProperty(ref _collisionPolicy, value);
        }
    }

    /// <summary>
    /// T-253 (SPEC-011): a run uses the options it was pressed with. While a run waits or runs, a write to one of the four
    /// run options is refused — no value change, no settings write — and the property is raised so a bound control snaps
    /// back. The lock is needed for the wait (rows are judged under the live precision, and Replace turned on then would skip
    /// its consent); an ordinary run already read its options at the click, so locking it too is visible but harmless.
    /// </summary>
    private bool RefuseRunOptionWrite([System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
    {
        if (!Operation.IsRunning)
        {
            return false;
        }

        OnPropertyChanged(propertyName);
        return true;
    }

    /// <summary>T-253: whether the run options can be changed now — not while a run waits or runs (the view greys them).</summary>
    public bool CanChangeRunOptions => !Operation.IsRunning;

    /// <summary>T-253: Overwrite is greyed while a run waits or runs, and while Replace originals makes it inert.</summary>
    public bool CanChangeOverwrite => CanChangeRunOptions && !CollisionIsInert;

    /// <summary>
    /// Overwrite toggle — when true the run uses <see cref="CollisionPolicy.Overwrite"/>. Remembered since T-186
    /// (<see cref="IAppSettings.BulkOverwrite"/>). It writes over an existing <c>_trimmed</c> file in place with no
    /// confirmation and no Recycle Bin, so while it is on (and Replace originals is off) the footer's red
    /// <see cref="OverwriteOutputNote"/> says so before Run.
    /// </summary>
    public bool Overwrite
    {
        get => _overwrite;
        set
        {
            if (RefuseRunOptionWrite())
            {
                return;
            }

            if (SetProperty(ref _overwrite, value))
            {
                _settings.BulkOverwrite = value;
                OnPropertyChanged(nameof(OverwriteOutputNote));
            }
        }
    }

    /// <summary>
    /// T-123 (epic G-041): write the trimmed result OVER each original instead of a new <c>_trimmed</c>
    /// file. Destructive and opt-in - the engine still produces to a temp file and only replaces after a
    /// verified-complete run, and the replaced original goes to the Recycle Bin, but a wrong cut is far
    /// costlier here, so <see cref="RunBatchAsync"/> requires an explicit confirmation.
    ///
    /// <para>While on, the collision policy is inert (the destination is always the source) - the view
    /// greys the collision control and <see cref="CollisionIsInert"/> drives that.</para>
    /// </summary>
    public bool ReplaceOriginal
    {
        get => _replaceOriginal;
        set
        {
            if (RefuseRunOptionWrite())
            {
                return;
            }

            if (SetProperty(ref _replaceOriginal, value))
            {
                _settings.BulkReplaceOriginals = value;   // T-186: remembered; every batch still asks before it replaces
                OnPropertyChanged(nameof(CollisionIsInert));
                OnPropertyChanged(nameof(CanChangeOverwrite));   // T-253: Replace makes Overwrite inert, so it greys
                OnPropertyChanged(nameof(OutputNote));
                OnPropertyChanged(nameof(OverwriteOutputNote));   // Replace makes Overwrite inert
            }
        }
    }

    /// <summary>True when the collision controls have no effect (replace-original owns the destination).</summary>
    public bool CollisionIsInert => _replaceOriginal;

    /// <summary>
    /// T-125 (epic G-042): cut EXACTLY where the user set the handles instead of snapping to the
    /// nearest keyframe. Off by default - the lossless path is the app's identity and the right choice
    /// for most batches. On, roughly one GOP (~1-2s of video) is re-encoded per cut and the rest is
    /// still copied untouched; a source whose codecs cannot be reproduced falls back automatically and
    /// says so on the row — before Run as well as after it (T-189: such a row shows its snapped cut and the reason).
    /// </summary>
    public bool ExactCut
    {
        get => _exactCut;
        set
        {
            if (RefuseRunOptionWrite())
            {
                return;
            }

            if (SetProperty(ref _exactCut, value))
            {
                _settings.BulkExactCut = value;   // T-186: remembered
                OnPropertyChanged(nameof(PrecisionNote));
                foreach (var row in Items)
                {
                    row.SetExactCut(value);
                }
            }
        }
    }

    /// <summary>
    /// Plain-language statement of the active precision, so the trade-off is never hidden. Exact names its exceptions
    /// (T-189, T-190, T-202): HEVC, VP8, MPEG-2 and MPEG-4 Part 2 sources (named Xvid, DivX, as users know them), AVI
    /// (<c>.avi</c>) and the transport-stream extensions <c>.ts</c> /
    /// <c>.m2ts</c> / <c>.mts</c> (<see cref="VideoFileFilter"/>) fall back to the keyframe-snapped lossless cut, and each
    /// such row says so before Run; any other case falls back with the row's own reason (timestamps that do not start at
    /// zero, AV1 in another color format). The text wraps in the footer (<c>BulkCutView.xaml</c>), so its length cannot
    /// clip it.
    /// </summary>
    public string PrecisionNote => _exactCut ? ExactPrecisionNote : LosslessPrecisionNote;

    /// <summary>The Exact note (the layout test lays the footer out with it, so its length is checked, not assumed).</summary>
    internal const string ExactPrecisionNote =
        "Exact — cuts land where you set them (re-encodes ~1s per cut; HEVC, VP8, MPEG-2, Xvid, DivX, .avi, .ts, .m2ts and .mts video still snap to keyframes)";

    private const string LosslessPrecisionNote = "Lossless — cuts snap to the nearest keyframe (instant, no quality loss)";

    /// <summary>The footer's plain-language statement of where output goes - it must never lie.</summary>
    public string OutputNote =>
        _replaceOriginal
            ? "Output → REPLACES each original file · originals go to the Recycle Bin"
            : "Output → same folder · _trimmed suffix · originals kept";

    /// <summary>
    /// Confirmation seam for the destructive run (T-123). Given the number of originals that would be
    /// replaced, returns true to proceed. Defaults to REFUSING, so a host that forgets to wire a prompt
    /// can never silently destroy the user's masters; the view supplies the real dialog.
    /// </summary>
    public Func<int, bool> ConfirmReplaceOriginals { get; set; } = _ => false;

    /// <summary>
    /// The most recent apply report (applied count + invalidated rows), or null. Shared surface for
    /// BOTH the per-row apply-to-all gesture (<see cref="ApplyToAll"/>) AND the profile apply commands
    /// (<see cref="ApplyProfileToSelected"/> / <see cref="ApplyProfileToAll"/>, T-103) — same
    /// <see cref="global::VideoSplitJoiner.App.ViewModels.ApplyToAllReport"/> shape, reported not silent.
    /// </summary>
    public ApplyToAllReport? ApplyToAllReport
    {
        get => _applyToAllReport;
        private set
        {
            // T-181: every writer of the report clears the picture note — it belongs to one apply's report, and
            // must never sit under another action's summary.
            SetPictureRefreshNote(null, null);

            if (SetProperty(ref _applyToAllReport, value))
            {
                OnPropertyChanged(nameof(ApplyReportSummary));
            }

            OnPropertyChanged(nameof(IsPictureRefreshLineReserved));
        }
    }

    /// <summary>
    /// T-181 — says that applying a profile re-took its picture at full size, from which file, and where the old
    /// one went; null when there is nothing to say. Shown in the apply-note area under
    /// <see cref="ApplyReportSummary"/>, and cleared whenever <see cref="ApplyToAllReport"/> is written or reset.
    /// A re-take that fails, or is discarded, says nothing (SPEC-007).
    /// </summary>
    public string? ProfilePictureRefreshNote => _profilePictureRefreshNote;

    /// <summary>
    /// T-181 — the copy of the replaced picture in <c>profile-thumbs\replaced</c>, for the note's <i>Show old
    /// picture</i> button (it opens Explorer on the file; the folder is under a hidden AppData path no user would
    /// find from a name — found in the T-181 review). Null when the note has no kept file.
    /// </summary>
    public string? ProfilePictureRefreshKeptPath => _profilePictureRefreshKeptPath;

    /// <summary>
    /// T-181 — whether the apply-note area holds a line for the picture note: while a re-take is in flight for the
    /// CURRENT report, and once its note is shown. Reserving the line from the click means the note arriving a grab
    /// later fills a line that is already laid out, instead of pushing the list down under the pointer (T-181
    /// review). A discard gives the line back.
    /// </summary>
    public bool IsPictureRefreshLineReserved =>
        _profilePictureRefreshNote is not null
        || (_applyToAllReport is { } current && _pictureRefreshReports.Values.Any(r => ReferenceEquals(r, current)));

    private void SetPictureRefreshNote(string? note, string? keptPath)
    {
        var changed = !string.Equals(_profilePictureRefreshNote, note, StringComparison.Ordinal)
            || !string.Equals(_profilePictureRefreshKeptPath, keptPath, StringComparison.Ordinal);
        _profilePictureRefreshNote = note;
        _profilePictureRefreshKeptPath = keptPath;
        if (changed)
        {
            OnPropertyChanged(nameof(ProfilePictureRefreshNote));
            OnPropertyChanged(nameof(ProfilePictureRefreshKeptPath));
            OnPropertyChanged(nameof(IsPictureRefreshLineReserved));
        }
    }

    /// <summary>
    /// A compact, human note for the most recent apply (T-097's apply-to-all, T-103's profile apply, T-133's
    /// set-at-playhead fan-out): how many rows the cut was written to, then — each only when non-zero, in this
    /// order — how many it left invalid and red, how many are certain to be invalid but still scanning, how many are
    /// waiting for their scan, and how many in-scope targets were skipped because they have not loaded (T-173).
    /// The counts are the report's snapshot of the click (D-005 OQ3), never re-read from the rows, which keep their
    /// own state chips. Null ⇒ nothing to show.
    /// </summary>
    public string? ApplyReportSummary => _applyToAllReport is { } r ? FormatApplySummary(r) : null;

    /// <summary>The apply line for <paramref name="report"/> — see <see cref="ApplyReportSummary"/> (T-173).</summary>
    internal static string FormatApplySummary(ApplyToAllReport report)
    {
        var parts = new List<string>
        {
            string.Create(CultureInfo.InvariantCulture, $"Applied to {report.AppliedCount} row(s)"),
        };

        // Only a row that was ready at the click is red. A row still scanning reads `loading…` until its scan
        // lands, so "(see the red rows)" would send the user looking for rows that are not red yet.
        var stillScanning = report.InvalidStillScanningCount;
        var red = report.InvalidatedRows.Count - stillScanning;
        if (red > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{red} now invalid (see the red rows)"));
        }

        if (stillScanning > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{stillScanning} invalid (red when their scan finishes)"));
        }

        // "waiting", not "will snap": under Exact cut nothing snaps, but the run waits for the scan in both precisions.
        if (report.PendingSnapRows.Count > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{report.PendingSnapRows.Count} waiting for their scan"));
        }

        if (report.SkippedNotLoadedCount > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{report.SkippedNotLoadedCount} not loaded, skipped"));
        }

        return string.Join(" · ", parts) + ".";
    }

    /// <summary>
    /// T-171 — the first trimmed file of the last run, which the report's "Open folder" reveals. Captured from the
    /// ledger rather than looked up in the rows, because the automatic clear after a clean batch takes the rows away
    /// while the report stays on screen — a lookup in the list would leave that button doing nothing. Null before a
    /// run, after <see cref="Clear"/>, and while a new run is starting.
    /// </summary>
    public string? LastRunOutputPath { get; private set; }

    /// <summary>The failed rows from the last run — the subset the UI offers to retry (T-097 renders "Retry failed (N)").</summary>
    public IReadOnlyList<BulkTrimItemResult> LastFailedItems
    {
        get => _lastFailedItems;
        private set
        {
            if (SetProperty(ref _lastFailedItems, value))
            {
                OnPropertyChanged(nameof(FailedCount));
            }
        }
    }

    /// <summary>Count of failed rows from the last run (drives the retry relabel).</summary>
    public int FailedCount => _lastFailedItems.Count;

    /// <summary>Cross-session folder memory — exposed so the view's file-picker seeds its initial dir.</summary>
    public IAppSettings Settings => _settings;

    /// <summary>The shared thumbnail service (per-row hover preview, rendered by T-097).</summary>
    public IThumbnailService Thumbnails => _thumbnails;

    /// <summary>T-205: what a row's own hover preview waits on while a run reads the disk.</summary>
    public ReaderHold Readers => _readers;

    /// <summary>
    /// Run is enabled when no run is waiting or in flight and at least one row is in <b>Run's scope</b>
    /// (<see cref="BulkItemViewModel.IsInRunScope"/>, SPEC-011 I37). Since T-253 a row still scanning no longer holds Run
    /// disabled: a run pressed while rows in its scope still scan waits for them, then starts by itself.
    /// </summary>
    public bool CanRunBatch => !Operation.IsRunning && Items.Any(i => i.IsInRunScope);

    /// <summary>
    /// T-253: a run is waiting (or, at the Replace consent, about to wait) for rows of its scope to settle — the Replace
    /// dialog then says "up to N", since a row whose scan shows it cannot be cut will be left out.
    /// </summary>
    public bool RunWaitsForScans => _runScope is { } scope && scope.Any(r => r.IsVerdictPending);

    /// <summary>
    /// T-134 — what Run will actually do, said BEFORE it is pressed. Null when every row will be cut (there
    /// is nothing to explain) or the list is empty.
    ///
    /// <para><b>Why this exists.</b> The information was already available — the button reads
    /// <c>Run bulk cut (N)</c> and every excluded row has carried an <see cref="BulkItemViewModel.ExclusionReason"/>
    /// since T-127 — and it was still not enough: a user imported a batch, set one cut, pressed Run, got one
    /// file, and had to ask why. A count that silently equals 1 beside a list of 12 is the state that
    /// produced that question.</para>
    ///
    /// <para>The reasons are taken VERBATIM from each row's <see cref="BulkItemViewModel.ExclusionReason"/>
    /// rather than restated here, so there is exactly one place the wording lives. Rows the user unticked
    /// deliberately carry no reason (T-127: unticking silences the explanation), so they are counted
    /// separately and phrased calmly — a deliberate choice is not a problem to warn about.</para>
    /// </summary>
    public string? RunScopeSummary
    {
        get
        {
            var total = Items.Count;
            if (total == 0)
            {
                return null;
            }

            if (_batchState == BulkBatchState.WaitingForScans && _runScope is { } scope)
            {
                return WaitingRunSummary(scope, total);
            }

            // T-253: a row whose verdict is still pending is counted under "still scanning", never as a row that will be cut.
            var willCut = Items.Count(i => !i.IsVerdictPending && i.IsEnabled && i.IsValidCut);
            if (willCut == total)
            {
                return null; // everything runs — saying so would be noise
            }

            var parts = new List<string>();

            // T-253: a row whose verdict is pending reads provisionally (an Exact row whose IDR answer is out can read
            // excluded for a moment); it is counted once, under "still scanning" below, never also under a reason.
            foreach (var group in Items
                .Where(i => i.ExclusionReason is not null && !i.IsVerdictPending)
                .GroupBy(i => i.ExclusionReason!, StringComparer.Ordinal)
                .OrderByDescending(g => g.Count()))
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{group.Count()} × {group.Key}"));
            }

            var unticked = Items.Count(i => !i.IsCheckedByUser);
            if (unticked > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{unticked} not ticked"));
            }

            // T-253 (SPEC-011): the ticked rows whose verdict is still pending, split by whether a Run pressed now would wait for
            // them. A load-failed row is never pending, so it is counted only under its own reason (before T-253 it also
            // read as still scanning, because it never gets a duration).
            var waitedFor = 0;
            var notInRun = 0;
            foreach (var row in Items)
            {
                if (!row.IsCheckedByUser || !row.IsVerdictPending)
                {
                    continue;
                }

                if (row.IsInRunScope)
                {
                    waitedFor++;
                }
                else
                {
                    notInRun++;
                }
            }

            if (waitedFor > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{waitedFor} still scanning — Run waits for them"));
            }

            if (notInRun > 0)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{notInRun} still scanning — not in this run"));
            }

            var head = string.Create(CultureInfo.InvariantCulture, $"Will cut {willCut} of {total}");
            return parts.Count == 0 ? head : head + " — " + string.Join(" · ", parts);
        }
    }

    /// <summary>
    /// T-253 (SPEC-011): while a run waits, the line describes that run — <c>Will cut up to S of T — M still scanning, Run waits
    /// for them · P not in this run</c>: S is the run's scope, M its rows still settling, P every row outside it. Each part is
    /// shown only when it is non-zero.
    /// </summary>
    private static string WaitingRunSummary(IReadOnlyCollection<BulkItemViewModel> scope, int total)
    {
        var parts = new List<string>();
        var pending = scope.Count(r => r.IsVerdictPending);
        if (pending > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{pending} still scanning, Run waits for them"));
        }

        var outside = total - scope.Count;
        if (outside > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{outside} not in this run"));
        }

        var head = string.Create(CultureInfo.InvariantCulture, $"Will cut up to {scope.Count} of {total}");
        return parts.Count == 0 ? head : head + " — " + string.Join(" · ", parts);
    }

    /// <summary>
    /// T-134 — whether the shortfall deserves visual weight. A row the user TICKED but the app is excluding
    /// is the surprising case; rows they unticked themselves are not, and alarming them about their own
    /// choice would teach them to ignore the line.
    /// </summary>
    public bool RunScopeIsWarning => Items.Any(i => i.IsExcludedDespiteBeingChecked && !i.IsVerdictPending);

    /// <summary>
    /// Count-aware primary-button label: <c>"Run bulk cut (N)"</c> over the settled enabled+valid rows, or
    /// <c>"Run bulk cut (N + M scanning)"</c> while M rows of Run's scope are still settling (T-253, SPEC-011 I38).
    /// </summary>
    public string RunLabel
    {
        get
        {
            var settled = 0;
            var scanning = 0;
            foreach (var row in Items)
            {
                if (row.IsVerdictPending)
                {
                    if (row.IsInRunScope)
                    {
                        scanning++;
                    }
                }
                else if (row.IsEnabled && row.IsValidCut)
                {
                    settled++;
                }
            }

            return scanning > 0
                ? string.Create(CultureInfo.InvariantCulture, $"Run bulk cut ({settled} + {scanning} scanning)")
                : string.Create(CultureInfo.InvariantCulture, $"Run bulk cut ({settled})");
        }
    }

    /// <summary>
    /// T-144 - the rows whose ORIGINAL can be binned right now. Every clause is a way this feature could
    /// destroy someone's footage, so it is evaluated FRESH on each read rather than remembered from the
    /// run: only a row the batch finished (RowState.Done); whose output exists and is non-empty NOW (the
    /// run may be minutes old and the output may have been moved since); whose output is not the original
    /// itself (under ReplaceOriginal the original already BECAME the output, so binning it destroys the
    /// only copy); and whose original is still there to bin.
    /// </summary>
    private IEnumerable<BulkItemViewModel> DeletableOriginals()
    {
        if (_originalDisposer is null || Operation.IsRunning)
        {
            yield break;
        }

        foreach (var row in Items)
        {
            if (row.RowState != RowState.Done)
            {
                continue;
            }

            var output = row.OutputPath;
            if (string.IsNullOrWhiteSpace(output))
            {
                continue;
            }

            if (FileFacts.Same(output, row.Path))
            {
                continue; // replace-originals: the output IS the original
            }

            if (!FileFacts.IsNonEmpty(output) || !FileFacts.Exists(row.Path))
            {
                continue;
            }

            yield return row;
        }
    }




    /// <summary>T-144 - how many originals could be reclaimed.</summary>
    public int DeletableOriginalCount => DeletableOriginals().Count();

    private long DeletableOriginalBytes => DeletableOriginals().Sum(r => r.SizeBefore);

    /// <summary>T-144 - the delete-originals gate.</summary>
    public bool CanDeleteOriginals => DeletableOriginalCount > 0;

    /// <summary>Count-and-prize label, so the user sees what they get before pressing it.</summary>
    public string DeleteOriginalsLabel
    {
        get
        {
            var n = DeletableOriginalCount;
            return n == 0
                ? "✕ Delete originals"
                : string.Create(CultureInfo.InvariantCulture, $"✕ Delete originals ({n} · {FormatBytes(DeletableOriginalBytes)})");
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024d / 1024d / 1024d:0.#} GB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{Math.Max(1, bytes / 1024 / 1024)} MB");
    }

    /// <summary>
    /// Confirmation gate for <see cref="DeleteOriginals"/> - (count, bytes) =&gt; proceed. Defaults to
    /// false so a host that never wires it can never delete anything, mirroring ConfirmReplaceOriginals.
    /// </summary>
    public Func<int, long, bool> ConfirmDeleteOriginals { get; set; } = (_, _) => false;

    /// <summary>
    /// T-144 - send the eligible originals to the Recycle Bin. Per-row isolated: one file that cannot be
    /// binned never stops the rest, and the summary states binned vs refused. While a clean run's report is still
    /// the summary on screen, the line is added after it rather than replacing it (T-171 for the automatic sweep,
    /// T-185 for a manual one), and a later manual press replaces the earlier manual line.
    /// </summary>
    /// <returns>How many originals THIS call put into the Recycle Bin (T-283); 0 when it did not run.</returns>
    public int DeleteOriginals()
    {
        var rows = DeletableOriginals().ToList();
        if (rows.Count == 0 || _originalDisposer is null)
        {
            return 0;
        }

        if (!ConfirmDeleteOriginals(rows.Count, rows.Sum(r => r.SizeBefore)))
        {
            return 0;
        }

        // T-145: RELEASE OUR OWN HANDLE FIRST. The preview player holds the selected row's file open, so
        // without this the previewed original is refused by the disposer and the user asks to delete N
        // files and gets N-1. Stop() is NOT enough - it only halts playback; Unload closes the media
        // element and releases the handle. The replace-originals path already did exactly this for the
        // same reason (see RunBatchAsync); T-144 needed the same reasoning and did not get it.
        SelectedItem = null;   // or the next interaction re-opens a file we are about to bin
        Player.Unload();

        // T-205: the pictures a run held back start as it ends, which is when this button appears.
        using var held = _readers.NewLease();
        held.TakeAndLetGo();

        var binned = 0;
        var refusedPaths = new List<string>();
        var gonePaths = new List<string>();

        foreach (var row in rows)
        {
            // Re-check at deletion time: the eligibility list was built BEFORE the unload, and the world
            // may have moved since the confirmation dialog was answered.
            if (!FileFacts.Exists(row.Path) || !FileFacts.IsNonEmpty(row.OutputPath))
            {
                continue;
            }

            try
            {
                var intoTheBin = _originalDisposer.DisposeAndConfirmBinned(row.Path);

                // The disposer is best-effort BY CONTRACT, so verify rather than assume it worked.
                if (FileFacts.Exists(row.Path))
                {
                    refusedPaths.Add(row.Path);
                    continue;
                }

                // T-306: gone is not binned. The drive dropped or a program moved it: nothing of ours is in the bin, so
                // it is not counted toward emptying it, and the row does not claim its original was binned.
                if (!intoTheBin)
                {
                    row.IsCheckedByUser = false;   // no source left to trim again; the user can re-tick it
                    gonePaths.Add(row.Path);
                    continue;
                }

                row.MarkOriginalDeleted();
                binned++;
            }
            catch
            {
                refusedPaths.Add(row.Path);
            }
        }

        // Name what was refused, and WHO is holding it. "1 could not be removed" leaves the user hunting
        // for which one; "still in use" without a culprit leaves them unable to do anything about it
        // (T-155). The holder is looked up only for files that actually failed, so the common path pays
        // nothing.
        // T-292: a file can also be left behind because the bin cannot take it at all (a network share, one larger
        // than the bin). That is not "in use", and the disposer is what knows it.
        var unbinnable = new List<(string Kept, string Why)>();
        var inUse = new List<string>();
        foreach (var path in refusedPaths)
        {
            if (WhyTheBinCannotTake(path) is { } why)
            {
                unbinnable.Add((path, why));
            }
            else
            {
                inUse.Add(path);
            }
        }

        var left = new List<string>();
        if (unbinnable.Count > 0)
        {
            left.Add($"Not moved to the Recycle Bin, still on disk: {DescribeUnbinnable(unbinnable)}");
        }

        if (inUse.Count > 0)
        {
            left.Add($"Still in use: {DescribeRefusals(inUse)}");
        }

        if (gonePaths.Count > 0)
        {
            left.Add($"No longer there, so not moved to the Recycle Bin: {string.Join(", ", gonePaths.Select(System.IO.Path.GetFileName))}");
        }

        var line = left.Count == 0
            ? string.Create(CultureInfo.InvariantCulture, $"Sent {binned} original(s) to the Recycle Bin")
            : string.Create(CultureInfo.InvariantCulture, $"Sent {binned} to the Recycle Bin. {string.Join(". ", left)}");

        // T-171 / T-185: while a clean run's report is still the summary on screen, the sweep's line JOINS it — the
        // automatic sweep and a manual one alike. The list may already be cleared, so replacing the summary would leave
        // "Trimmed N" said nowhere. The line goes after the run's report and REPLACES any earlier manual line, so
        // pressing the button again reports the latest attempt instead of piling attempts up.
        if (BatchState == BulkBatchState.Completed
            && _runReport is { } report
            && (Operation.ResultSummary ?? string.Empty).StartsWith(report, StringComparison.Ordinal))
        {
            Operation.ResultSummary = string.Create(CultureInfo.InvariantCulture, $"{report} · {line}");
        }
        else
        {
            Operation.ResultSummary = line;
        }

        RaiseRunState();
        return binned;
    }

    /// <summary>Adds <paramref name="part"/> to the summary line with <c> · </c>, or makes it the line if there is none.</summary>
    private void AppendToRunSummary(string part)
    {
        Operation.ResultSummary = string.IsNullOrEmpty(Operation.ResultSummary)
            ? part
            : string.Create(CultureInfo.InvariantCulture, $"{Operation.ResultSummary} · {part}");
    }

    /// <summary>
    /// "episode1.mp4 (held by ffmpeg.exe)" — the filename plus whoever has it open, when that can be
    /// determined (T-155).
    ///
    /// <para>Naming the holder is the difference between a dead end and an action. If it is this app,
    /// that is our bug to fix; if it is an antivirus scanner or the shell's thumbnail cache, no amount of
    /// releasing our own handles would have helped and the user can decide what to do. The lookup is
    /// injectable so the message is testable without holding a real OS lock.</para>
    /// </summary>
    internal Func<string, IReadOnlyList<string>> LookupFileHolders { get; set; } =
        VideoSplitJoiner.App.Io.FileLockOwner.WhoIsHolding;

    private string? WhyTheBinCannotTake(string path)
    {
        try
        {
            return _originalDisposer?.WhyItStays(path);
        }
        catch
        {
            return null;   // a diagnostic must never break the message it decorates
        }
    }

    /// <summary>"a.mp4, b.mp4 (no Recycle Bin there, as on a network share)" — the names under each reason (T-292).</summary>
    private static string DescribeUnbinnable(IEnumerable<(string Kept, string Why)> files)
        => string.Join(
            "; ",
            files.GroupBy(f => f.Why, StringComparer.Ordinal)
                .Select(g => $"{string.Join(", ", g.Select(f => System.IO.Path.GetFileName(f.Kept)))} ({g.Key})"));

    /// <summary>
    /// T-292 — under Replace originals the run bins each old file itself, as the swap's backup. One the bin cannot
    /// take stays beside the video, and the run's report says so. T-306: it also names one that left some other way,
    /// which is not in the bin.
    /// </summary>
    private void ReportBackupsTheBinCouldNotTake(IReadOnlyList<BulkItemViewModel> ran)
    {
        var kept = new List<(string Kept, string Why)>();
        var gone = new List<string>();
        foreach (var row in ran)
        {
            if (row.RowState != RowState.Done || !FileFacts.Same(row.OutputPath, row.Path))
            {
                continue;
            }

            var backup = row.Path + OriginalReplacer.BackupSuffix;
            if (!FileFacts.Exists(backup))
            {
                if (_originalDisposer is not null && !row.RunBinnedItsOriginal)
                {
                    gone.Add(backup);
                }
            }
            else if (WhyTheBinCannotTake(backup) is { } why)
            {
                kept.Add((backup, why));
            }
        }

        if (kept.Count == 0 && gone.Count == 0)
        {
            return;
        }

        if (kept.Count > 0)
        {
            AppendToRunSummary($"Not moved to the Recycle Bin, still beside the video: {DescribeUnbinnable(kept)}");
        }

        if (gone.Count > 0)
        {
            AppendToRunSummary(
                $"No longer there, so not moved to the Recycle Bin: {string.Join(", ", gone.Select(System.IO.Path.GetFileName))}");
        }

        if (BatchState == BulkBatchState.Completed)
        {
            _runReport = Operation.ResultSummary;   // part of what the run did
        }
    }

    private string DescribeRefusals(IEnumerable<string> refusedPaths)
        => string.Join(
            ", ",
            refusedPaths.Select(p =>
            {
                var name = System.IO.Path.GetFileName(p);
                try
                {
                    var holders = LookupFileHolders(p);
                    return holders.Count == 0
                        ? name
                        : string.Create(
                            CultureInfo.InvariantCulture,
                            $"{name} (held by {string.Join(", ", holders.Take(2))})");
                }
                catch
                {
                    return name;   // a diagnostic must never break the message it decorates
                }
            }));

    /// <summary>
    /// T-156 — delete each original automatically once a batch finishes with no failed rows.
    ///
    /// <para>Reclaiming space is otherwise two manual steps after every batch, which is the difference
    /// between a batch completing and one failing on a full disk. Defaults OFF and persists: a
    /// destructive default is not a default.</para>
    /// </summary>
    public bool AutoDeleteOriginals
    {
        get => _settings.BulkAutoDeleteOriginals ?? false;
        set
        {
            if (AutoDeleteOriginals == value)
            {
                return;
            }

            // T-282 - whichever way this flips, a stored bin flag of true is stale: either it is the disarm
            // (emptying the bin is meaningless without the delete, and leaving it armed would let a later
            // re-tick of THIS box silently re-enable permanent deletion without asking again), or it came from
            // an inconsistent file (auto-delete off, bin flag on) and must not arm permanent deletion on a
            // consent nobody gave. It is written to the SETTING directly, and BEFORE the auto-delete flag, so a
            // crash or failed save between the two writes cannot leave that inconsistent file behind; the getter
            // is gated on this very flag and would read false and skip the write. Arming goes only through
            // AutoEmptyRecycleBin's one question.
            if (_settings.BulkAutoEmptyRecycleBin == true)
            {
                _settings.BulkAutoEmptyRecycleBin = false;
            }

            _settings.BulkAutoDeleteOriginals = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanAutoEmptyRecycleBin));
            OnPropertyChanged(nameof(AutoEmptyRecycleBin));
            OnPropertyChanged(nameof(DestructiveOutputNote));
        }
    }

    /// <summary>
    /// T-156 — empty the Recycle Bin after an automatic delete, since binning alone frees no space.
    ///
    /// <para><b>Together with <see cref="AutoDeleteOriginals"/> this is permanent deletion with no
    /// undo.</b> Everything that makes deleting originals safe to offer — it goes to the bin, you can
    /// restore it, the sweep re-checks eligibility at deletion time — rests on the file still existing
    /// afterwards. So the setter refuses to arm without a caller-supplied confirmation, and an unwired
    /// host can never turn it on.</para>
    /// </summary>
    public bool AutoEmptyRecycleBin
    {
        // T-282 - reads off while auto-delete is off, whatever the file says; reading never writes.
        get => AutoDeleteOriginals && (_settings.BulkAutoEmptyRecycleBin ?? false);
        set
        {
            if (!value && _settings.BulkAutoEmptyRecycleBin == true)
            {
                // Clear the stored flag itself: the gated getter reads false while auto-delete is off, and a
                // comparison against it would skip the write and leave a stale true behind.
                _settings.BulkAutoEmptyRecycleBin = false;
                OnPropertyChanged();
                OnPropertyChanged(nameof(DestructiveOutputNote));
                return;
            }

            if (AutoEmptyRecycleBin == value)
            {
                return;
            }

            if (value)
            {
                // Meaningless on its own, and arming it silently would be the worst possible default.
                // AutoDeleteOriginals is read again after the question: the callback is host code and may have
                // turned auto-delete off, and a yes must not store bin-on beside auto-delete-off.
                if (!AutoDeleteOriginals || !ConfirmPermanentDeletion() || !AutoDeleteOriginals)
                {
                    OnPropertyChanged();   // snap the checkbox back
                    return;
                }
            }

            _settings.BulkAutoEmptyRecycleBin = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(DestructiveOutputNote));
        }
    }

    /// <summary>
    /// T-171 (G-055) — clear the row list automatically once a batch finishes cleanly, without taking the run's
    /// report down with it. Not a destructive option (it discards screen state, never a file), so it is not
    /// gated on the destructive ones. Defaults OFF and persists.
    /// </summary>
    public bool AutoClearAfterRun
    {
        get => _settings.BulkAutoClearAfterRun ?? false;
        set
        {
            if (AutoClearAfterRun == value)
            {
                return;
            }

            _settings.BulkAutoClearAfterRun = value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// T-252 — whether the Profiles card is open or folded to its title line. Remembered across launches.
    /// Absent = open, so a first launch after an upgrade does not hide a card the user knows is there.
    ///
    /// <para>The getter reads the setting, so constructing a view-model writes nothing and a key that is absent
    /// stays absent until the user folds. Only the user's toggle sets this: no profile, selection, run or apply
    /// state touches it. View state only, so it touches no command gate and a fold mid-run is harmless. One thing
    /// follows the fold: going to false ends an open Edit popup (T-313, D2), whose anchor is in the body that folds.</para>
    /// </summary>
    public bool ProfilesExpanded
    {
        get => _settings.BulkProfilesExpanded ?? true;
        set
        {
            if (ProfilesExpanded == value)
            {
                return;
            }

            _settings.BulkProfilesExpanded = value;

            // T-313 (D2): folding the card ends the Edit popup. After the fold is written, so the view that hears the
            // edit end already reads the card as folded and returns focus to the caption toggle, not to the Edit
            // button that is about to collapse. The fold itself stays view state: it gates no command.
            if (!value)
            {
                EndProfileEdit();
            }

            OnPropertyChanged();
        }
    }

    /// <summary>
    /// T-252 — the muted summary the folded Profiles card shows beside its caption. A folded card never hides
    /// that profiles exist (the G-044 / T-136 lesson: a control the user could not see read as a missing feature).
    /// </summary>
    public string ProfilesSummary => Profiles.Count == 0 ? "none saved" : $"{Profiles.Count} saved";

    /// <summary>The bin checkbox is only meaningful once auto-delete is on.</summary>
    public bool CanAutoEmptyRecycleBin => AutoDeleteOriginals;

    /// <summary>
    /// T-156 — asked ONCE, before permanent deletion is armed. Defaults to refusing, so an unwired or
    /// half-wired host cannot arm it; the view supplies the real dialog.
    /// </summary>
    public Func<bool> ConfirmPermanentDeletion { get; set; } = () => false;

    /// <summary>
    /// T-156 — says "permanent" in the footer while it IS permanent, so the state is visible BEFORE Run
    /// is pressed rather than discovered afterwards. Null when nothing destructive is armed.
    /// </summary>
    public string? DestructiveOutputNote =>
        AutoDeleteOriginals && AutoEmptyRecycleBin
            ? "Originals will be deleted PERMANENTLY after each successful batch — not recoverable"
            : AutoDeleteOriginals
                ? "Originals will be sent to the Recycle Bin after each successful batch"
                : null;

    /// <summary>
    /// T-186 — a remembered <see cref="Overwrite"/> must never be silent: it has neither a confirmation nor a Recycle
    /// Bin. Shown in red after <see cref="DestructiveOutputNote"/>, closing the irreversible group (SPEC-011 I146), while
    /// Overwrite is on and Replace originals is off (under Replace the collision policy is inert, so the sentence would be
    /// false). It opens with the checkbox's own name, so it says which box to untick even though that box sits in the
    /// first group. Its own element rather than a clause joined to the delete note: joined, the longest pair measured
    /// ~830px — a TextBlock in the footer's WrapPanel is measured at infinite width, so it ran past a 760px window
    /// instead of wrapping; as a separate child it flows onto the next line when it does not fit. Null when it does not
    /// apply.
    /// </summary>
    public string? OverwriteOutputNote =>
        _overwrite && !_replaceOriginal
            ? "Overwrite existing output is on — existing _trimmed files are replaced in place, not recoverable"
            : null;

    /// <summary>
    /// T-156 — run the delete sweep automatically once a batch finishes, if the user armed it.
    ///
    /// <para>Only after a batch with <b>no failed rows</b>: a partly-failed run is exactly when the
    /// originals are still the good copy. Reuses <see cref="DeleteOriginals"/> unchanged — same
    /// eligibility re-checks, same per-row isolation, same reporting — because a second deletion path
    /// would be a second place for this to go wrong.</para>
    ///
    /// <para>The confirmation is skipped: the checkbox IS the consent, given in advance. The result
    /// summary still says exactly what was binned and what was refused.</para>
    ///
    /// <para>The bin is emptied only when an original actually went into it (T-283): one this sweep binned,
    /// or under Replace originals one the run itself binned. The bin is not this app's own: after a run that
    /// put nothing in it, emptying it would only destroy other programs' files.</para>
    /// </summary>
    /// <param name="runRows">The rows the batch that just ended was given.</param>
    private void RunAutoDeleteIfArmed(IReadOnlyList<BulkItemViewModel> runRows)
    {
        if (!AutoDeleteOriginals || BatchState != BulkBatchState.Completed)
        {
            return;
        }

        var previousConfirm = ConfirmDeleteOriginals;
        int binned;
        try
        {
            ConfirmDeleteOriginals = (_, _) => true;   // consent was given by ticking the box
            TellTheDisposerTheBinIsEmptiedNext(AutoEmptyRecycleBin); // T-297
            binned = DeleteOriginals();   // joins its line to the run's (T-171 I162) - BatchState is Completed here
        }
        finally
        {
            ConfirmDeleteOriginals = previousConfirm;
            TellTheDisposerTheBinIsEmptiedNext(false);
        }

        _runReport = Operation.ResultSummary;   // the automatic sweep is part of what the run did

        if (AutoEmptyRecycleBin && (binned > 0 || runRows.Any(ReplacedItsOriginalIntoTheBin)))
        {
            EmptyRecycleBin();
        }
    }

    /// <summary>
    /// T-297 — with the empty-bin box ticked a clean run's originals are to be gone for good, so a backup the run kept
    /// only for lack of room in the bin goes in now, before the bin is emptied. One kept for any other reason is
    /// refused again.
    /// </summary>
    private void BinKeptBackupsBeforeEmptying(IReadOnlyList<BulkItemViewModel> ran)
    {
        if (!AutoEmptyRecycleBin || BatchState != BulkBatchState.Completed || _originalDisposer is null)
        {
            return;
        }

        foreach (var row in ran)
        {
            if (row.RowState != RowState.Done || !FileFacts.Same(row.OutputPath, row.Path) || row.RunBinnedItsOriginal)
            {
                continue;
            }

            // Asked before the disposer is told: a backup in use, or left for any other reason, is not tried again.
            var backup = row.Path + OriginalReplacer.BackupSuffix;
            if (!FileFacts.Exists(backup) || WhyTheBinCannotTake(backup) != RecycleBinLimits.NoRoom)
            {
                continue;
            }

            try
            {
                TellTheDisposerTheBinIsEmptiedNext(true);
                if (_originalDisposer.DisposeAndConfirmBinned(backup))
                {
                    row.RunBinnedItsOriginal = true;
                }
            }
            catch (Exception)
            {
                // Best-effort, as every disposal is: the report that follows names what stayed.
            }
            finally
            {
                TellTheDisposerTheBinIsEmptiedNext(false);
            }
        }
    }

    private void TellTheDisposerTheBinIsEmptiedNext(bool emptied)
    {
        if (_originalDisposer is not null)
        {
            _originalDisposer.BinIsEmptiedNext = emptied;
        }
    }

    /// <summary>
    /// Under Replace originals the run itself bins each original, as the backup the swap leaves beside the new
    /// file (T-122), so the sweep finds nothing to do. Whether it went into the bin is the disposer's own answer,
    /// carried up in the run's ledger (T-306): a backup that is merely gone proves nothing.
    /// </summary>
    private bool ReplacedItsOriginalIntoTheBin(BulkItemViewModel row) =>
        _originalDisposer is not null
        && row.RowState == RowState.Done
        && row.RunBinnedItsOriginal;

    /// <summary>
    /// T-156 — empty the Recycle Bin so the space is actually freed. Injectable so the destructive step
    /// is testable without emptying the developer's own bin, and defaults to doing NOTHING for exactly
    /// that reason.
    /// </summary>
    public Action EmptyRecycleBinAction { get; set; } = () => { };

    private void EmptyRecycleBin()
    {
        try
        {
            EmptyRecycleBinAction();
        }
        catch
        {
            // Best-effort: the originals are already binned and the batch already succeeded. Failing to
            // free the space must not turn a successful run into a failed one.
        }
    }

    /// <summary>Clear all is enabled with ≥1 row and no run in flight.</summary>
    public bool CanClear => Items.Count > 0 && !Operation.IsRunning;

    /// <summary>T-128 — select all / select none are enabled with ≥1 row and no run in flight.</summary>
    public bool CanChangeSelection => Items.Count > 0 && !Operation.IsRunning;

    /// <summary>
    /// The two "set at playhead" gestures (T-101) are enabled only when a row is selected AND the
    /// shared preview <see cref="Player"/> is ready (its duration is known — i.e. there is a real
    /// playhead position to capture). Mirrors <c>SplitViewModel.CanSetCutAtPlayhead</c>.
    /// </summary>
    public bool CanSetCutAtPlayhead => _selectedItem is not null && Player.IsReady;

    // ---- Commands ---------------------------------------------------------------------------

    /// <summary>Add videos (parameter = paths): dedup + probe + throttled background keyframe scan.</summary>
    public RelayCommand AddFilesCommand { get; }

    /// <summary>Remove a row (parameter = <see cref="BulkItemViewModel"/>); cancels its scan first.</summary>
    public RelayCommand RemoveCommand { get; }

    /// <summary>Clear all rows (cancels every scan, resets the aggregate op) — guarded by <see cref="CanClear"/>.</summary>
    public RelayCommand ClearCommand { get; }

    /// <summary>T-144 - bin the originals of successfully trimmed rows.</summary>
    public RelayCommand DeleteOriginalsCommand { get; }

    /// <summary>Copy one row's cut points to every other enabled row (parameter = the source row).</summary>
    public RelayCommand ApplyToAllCommand { get; }

    /// <summary>T-128 — tick every row in one gesture. Mirrors the Split screen's Select all.</summary>
    public RelayCommand SelectAllItemsCommand { get; }

    /// <summary>T-128 — untick every row in one gesture. Mirrors the Split screen's Select none.</summary>
    public RelayCommand SelectNoItemsCommand { get; }

    /// <summary>Run the batch through the engine (guarded by <see cref="CanRunBatch"/>).</summary>
    public RelayCommand RunBatchCommand { get; }

    /// <summary>"Set intro-end → this video": set the previewed row's intro-end to the preview playhead, snapped, and nothing else (T-288; guarded by <see cref="CanSetCutAtPlayhead"/>).</summary>
    public RelayCommand SetIntroAtPlayheadCommand { get; }

    /// <summary>"Set outro-start → this video": set the previewed row's outro-start to the preview playhead — adds one if none, else moves it; snapped, and nothing else (T-288; guarded by <see cref="CanSetCutAtPlayhead"/>).</summary>
    public RelayCommand SetOutroAtPlayheadCommand { get; }

    /// <summary>"Set intro-end → all ticked": the previewed row's intro-end, then the same intro-end on every other ticked row; outros untouched (T-288; guarded by <see cref="CanSetCutAtPlayhead"/>).</summary>
    public RelayCommand SetIntroAtPlayheadForAllCommand { get; }

    /// <summary>"Set outro-start → all ticked": the previewed row's outro-start, then the same tail length on every other ticked row, measured from each file's end; intro-ends untouched (T-288; guarded by <see cref="CanSetCutAtPlayhead"/>).</summary>
    public RelayCommand SetOutroAtPlayheadForAllCommand { get; }

    /// <summary>Cancel the in-flight batch — delegates to the aggregate op's cancel.</summary>
    public RelayCommand CancelCommand { get; }

    /// <summary>Save the selected row's current cut as a named profile (parameter = the name). T-103.</summary>
    public RelayCommand SaveProfileCommand { get; }

    /// <summary>Apply the selected profile to the selected row only. T-103.</summary>
    public RelayCommand ApplyProfileToSelectedCommand { get; }

    /// <summary>Apply the selected profile to every user-checked row (one click, same-series batch). T-103.</summary>
    public RelayCommand ApplyProfileToAllCommand { get; }

    /// <summary>Delete the selected profile from settings + the bar. T-103.</summary>
    public RelayCommand DeleteProfileCommand { get; }

    /// <summary>T-147 - write all profiles + pictures to one portable file.</summary>
    public RelayCommand ExportProfilesCommand { get; }

    /// <summary>T-147 - restore profiles from such a file.</summary>
    public RelayCommand ImportProfilesCommand { get; }

    /// <summary>T-135 — capture the frame on screen as the selected profile's thumbnail.</summary>
    public RelayCommand SnapshotProfileThumbnailCommand { get; }

    /// <summary>T-313 — open the Edit popup on the selected profile (snapshots its intro and outro for Revert).</summary>
    public RelayCommand EditProfileCommand { get; }

    /// <summary>T-313 — Done / Escape: end the edit. Every move was already saved, so this writes nothing.</summary>
    public RelayCommand EndProfileEditCommand { get; }

    /// <summary>T-313 — move the edited profile's intro by the parameter's signed whole seconds (±1, ±5, ±10).</summary>
    public RelayCommand NudgeIntroCommand { get; }

    /// <summary>T-313 — move the edited profile's outro by the parameter's signed whole seconds (±1, ±5, ±10).</summary>
    public RelayCommand NudgeOutroCommand { get; }

    /// <summary>T-313 (D7) — put back the intro and the outro the popup opened with, keeping the name and the picture as they are now.</summary>
    public RelayCommand RevertProfileEditCommand { get; }

    /// <summary>T-333 — put back the earlier cut the parameter holds, one of <see cref="EditedProfileVersions"/>.</summary>
    public RelayCommand RestoreProfileVersionCommand { get; }

    /// <summary>T-314 — rename the edited profile to <see cref="EditedProfileName"/>, keeping its place, values and picture.</summary>
    public RelayCommand RenameProfileCommand { get; }

    // ---- Add / remove / clear ---------------------------------------------------------------

    /// <summary>
    /// Add one row per NEW path (deduped by normalized <see cref="System.IO.Path.GetFullPath"/> — never a
    /// second row per source, D-004 matrix #11): construct the row, best-effort probe → Duration/SizeBefore
    /// (probe-fail → LoadFailed, excluded), then fire the THROTTLED background keyframe scan. Never throws
    /// for a bad path.
    /// </summary>
    private string? _dropSummary;

    /// <summary>
    /// Why a drop did not add everything you dropped — or null when it did (T-154).
    ///
    /// <para>Several paths discard a dropped file, and all of them used to do it in silence: the
    /// non-video half of a mixed drop, a file already in the list, a folder, and the same path twice in
    /// one payload. From the outside every one of them looks like a dead drop target, which is exactly
    /// how the bug was reported — <i>"why it's work sometime doesn't work some time?"</i>. It was never
    /// intermittent; it depended on the file, and the app never said which case you were in.</para>
    ///
    /// <para><b>One case this cannot speak for.</b> A drag holding <i>no</i> recognised video is refused
    /// by <c>OnDragOver</c> (<see cref="VideoFileFilter.HasAnyVideo"/> → <c>DragDropEffects.None</c>), so
    /// Windows never delivers a drop and no view-model code runs — the no-entry cursor is that case's
    /// feedback. This doc previously listed "an extension the app does not recognise" as something the
    /// note explains; it is only reportable as part of a mixed drop. See ADR-0023 and SPEC-011 I122/I143.</para>
    ///
    /// <para>Deliberately null when nothing was refused. A message on every drop is noise, and noise is
    /// what teaches people to ignore the one that matters.</para>
    /// </summary>
    public string? DropSummary
    {
        get => _dropSummary;
        private set => SetProperty(ref _dropSummary, value);
    }

    /// <summary>
    /// Account for a drop: add what can be added, and explain what could not. Returns the paths actually
    /// added. The counting happens HERE rather than in the view so it is testable without WPF.
    /// </summary>
    public async Task<IReadOnlyList<string>> AddDroppedFilesAsync(IReadOnlyList<string>? dropped)
    {
        if (dropped is null || dropped.Count == 0)
        {
            DropSummary = null;
            return Array.Empty<string>();
        }

        // T-154 (Split/Join mirror): classification moved to the shared DropRefusal vocabulary so all
        // three screens say the same thing about the same event. It also separates two cases the old
        // arithmetic here lumped into "not video files" — a dropped FOLDER (calling it "not a video
        // file" is untrue) and the same path twice inside one payload (collapsed by the filter).
        var tally = DropRefusal.Classify(dropped);

        var before = new HashSet<string>(Items.Select(i => NormalizePath(i.Path)), StringComparer.OrdinalIgnoreCase);
        var alreadyHere = tally.Videos.Count(v => before.Contains(NormalizePath(v)));

        // Set BEFORE the add so the note is on screen immediately rather than after every row has been
        // probed, and so the drop handler can carry it into the dragdrop.log line for the same drop.
        // Every input to it is already known — `before` was snapshotted above.
        DropSummary = DropRefusal.Describe(
            "added",
            tail: null,
            DropRefusal.NotVideo(tally.NotVideo),
            DropRefusal.Folders(tally.Folders),
            DropRefusal.DroppedTwice(tally.DuplicatesInDrop),
            DropRefusal.AlreadyInList(alreadyHere));

        await AddFilesAsync(tally.Videos).ConfigureAwait(true);

        return tally.Videos;
    }

    public async Task AddFilesAsync(IEnumerable<string>? paths)
    {
        if (paths is null)
        {
            return;
        }

        var existing = new HashSet<string>(Items.Select(i => NormalizePath(i.Path)), StringComparer.OrdinalIgnoreCase);
        var added = new List<BulkItemViewModel>();

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            var key = NormalizePath(path);
            if (!existing.Add(key))
            {
                continue; // dedup — already have a row for this source
            }

            // T-108: thread the SHARED thumbnail service + the dedicated bounded thumbnail gate into the row
            // so it grabs its cut-point frames through the same cache (no second frame-grab path), bounded.
            var item = new BulkItemViewModel(
                path,
                _probe,
                _scanGate,
                thumbnails: _thumbnails,
                thumbnailGate: _thumbnailGate,
                thumbnailDebounce: _thumbnailDebounce,
                thumbnailDelay: _thumbnailDelay,
                readers: _readers)
            {
                SizeBefore = SafeFileSize(path),
            };

            // T-176: the ExactCut setter reaches only the rows present at the flip. A row added later must take the
            // tab's precision from its first moment — before its probe and scan — or it is judged on the snapped time
            // (and shows a snap note) while the run cuts it at the requested one. No probe work (SPEC-011 I93).
            item.SetExactCut(_exactCut);
            item.PropertyChanged += OnItemChanged;
            Items.Add(item);
            added.Add(item);
        }

        if (added.Count == 0)
        {
            return;
        }

        var lastAddedDir = SafeGetDirectory(added[^1].Path);
        if (!string.IsNullOrEmpty(lastAddedDir))
        {
            _settings.LastInputDir = lastAddedDir;
        }

        foreach (var item in added)
        {
            await PopulateAsync(item).ConfigureAwait(true);
        }

        // T-100: auto-select the first row for convenience — fires on the first add (nothing selected
        // yet), and again after a Clear/empty selection, opening it in the shared preview player.
        if (SelectedItem is null && Items.Count > 0)
        {
            SelectedItem = Items[0];
        }

        RaiseRunState();
    }

    private async Task PopulateAsync(BulkItemViewModel item)
    {
        ProbeResult probe;
        try
        {
            probe = await _probe.ProbeAsync(item.Path).ConfigureAwait(true);
        }
        catch
        {
            item.MarkLoadFailed();
            return;
        }

        if (probe is ProbeResult.ProbeSucceeded ok)
        {
            // T-346: a video no output of its name can hold is refused on the row, which is then never run.
            if (SplitEngine.TrackRefusal(ok.Info, item.Path) is { } why)
            {
                item.MarkLoadFailed(why);
                return;
            }

            // T-189: the row learns whether Exact can cut its source from the same gate the engine falls back on, before
            // its duration makes it judgeable — so an Exact row of an HEVC file never shows a Requested cut, even briefly.
            item.SetSourceMedia(ok.Info);
            item.Duration = ok.Info.Duration;
            _ = item.StartKeyframeScanAsync(); // throttled background scan (§3)
        }
        else
        {
            item.MarkLoadFailed();
        }
    }

    private void Remove(BulkItemViewModel? item)
    {
        if (item is null || !Items.Contains(item))
        {
            return;
        }

        // T-100: capture whether we're removing the selected row (and its slot) BEFORE it leaves the
        // list, so we can re-point the shared player at a neighbour rather than leave SelectedItem
        // dangling at a just-removed file.
        var removingSelected = ReferenceEquals(_selectedItem, item);
        var index = Items.IndexOf(item);

        item.CancelScan();
        item.PropertyChanged -= OnItemChanged;
        Items.Remove(item);

        if (removingSelected)
        {
            // Neighbour at the same slot (or the new last row), else null → the setter unloads the player.
            SelectedItem = Items.Count > 0 ? Items[Math.Min(index, Items.Count - 1)] : null;
        }

        RaiseRunState();
    }

    /// <summary>Clear all rows: cancel every scan, drop them, reset the aggregate op + batch state.</summary>
    public void Clear()
    {
        if (!CanClear)
        {
            return;
        }

        DropAllRows();
        Operation.Reset();
        BatchState = BulkBatchState.Idle;
        LastFailedItems = Array.Empty<BulkTrimItemResult>();
        LastRunOutputPath = null;
        _runReport = null;
        RaiseRunState();
    }

    /// <summary>
    /// Empty the list — the selection, the shared player, every row, and the notes that describe the list. <b>Not</b>
    /// the run's report: <see cref="Clear"/> resets that as well; the automatic clear after a clean batch (T-171) keeps
    /// it.
    /// </summary>
    private void DropAllRows()
    {
        // T-100: drop the selection (setter unloads the shared player), then blank the player
        // unconditionally so a Clear leaves the preview empty even if nothing was selected.
        SelectedItem = null;
        Player.Unload();

        DropRows(Items.ToList());
        ApplyToAllReport = null;

        // T-154 (Split/Join mirror) — the note was written on drop and cleared by NOTHING but a later
        // drop, so "3 files were not added" survived Clear all and sat over an empty list contradicting
        // it. Found while mirroring this screen's fix onto Split and Join: copying it as-shipped would
        // have reproduced the stale note three times over.
        DropSummary = null;
    }

    /// <summary>
    /// Take <paramref name="rows"/> out of the list: cancel each row's scan, drop its subscription, and unselect it if
    /// it was selected (the setter unloads the preview). Besides <see cref="Remove"/>, this is the only place a row's
    /// scan is cancelled — it is how rows LEAVE the list (SPEC-011 I157). The run-state refresh is suspended for the
    /// loop and raised once, so removing N rows does not re-check every original N times.
    /// </summary>
    private void DropRows(IReadOnlyCollection<BulkItemViewModel> rows)
    {
        if (rows.Count == 0)
        {
            return;
        }

        if (_selectedItem is not null && rows.Contains(_selectedItem))
        {
            SelectedItem = null;
        }

        _suspendRunStateRefresh = true;
        try
        {
            foreach (var item in rows)
            {
                item.CancelScan();   // rows leaving the list - SPEC-011 I157
                item.PropertyChanged -= OnItemChanged;
            }

            if (rows.Count == Items.Count)
            {
                Items.Clear();
            }
            else
            {
                foreach (var item in rows)
                {
                    Items.Remove(item);
                }
            }
        }
        finally
        {
            _suspendRunStateRefresh = false;
        }
    }

    /// <summary>
    /// T-171 (G-055) — once a batch finishes cleanly, take the rows it FINISHED out of the list, keeping the run's
    /// report on screen.
    ///
    /// <para><b>After</b> <see cref="RunAutoDeleteIfArmed"/>, never before: the delete sweep acts on the rows, so
    /// clearing first would silently disarm it. <b>Only</b> on <see cref="BulkBatchState.Completed"/>: after a
    /// partly-failed, cancelled or blocked batch the rows and <see cref="LastFailedItems"/> are the only record of what
    /// went wrong.</para>
    ///
    /// <para><b>T-185 — every row the run finished goes</b>, in every output mode. T-171 kept a row whose original was
    /// still on disk (decision (b)) and a row the run warned on; in the default new-file mode that kept every row, and
    /// the user reported the list as still there (T-183). Instead the summary says what the rows used to: the originals
    /// that are still on disk, and every row whose Exact cut fell back (read from <see cref="BulkItemViewModel.RunWarnings"/>,
    /// which keep the ledger warning — whether or not the row already stated its reason before Run, as a row whose source
    /// Exact cannot cut does since T-189; planner notes were on the row already). A row stays only when it was not in
    /// this run (unticked, no cut yet, added while the batch ran), or — with Auto-delete armed — when its original is
    /// still deletable after the sweep, i.e. the sweep could not bin it: the user asked for it to go, and ✕ Delete
    /// originals on that row is the retry. Such a row is unticked, so the next Run does not trim it again.</para>
    /// </summary>
    private void RunAutoClearIfArmed(IReadOnlyList<BulkItemViewModel> ran)
    {
        if (!AutoClearAfterRun || BatchState != BulkBatchState.Completed)
        {
            return;
        }

        var finished = ran.Where(r => Items.Contains(r) && r.RowState == RowState.Done).ToList();

        // Only with Auto-delete armed does an original still deletable after the sweep mean "it could not be binned".
        var refused = AutoDeleteOriginals
            ? DeletableOriginals().Where(finished.Contains).ToList()
            : new List<BulkItemViewModel>();
        var clear = finished.Except(refused).ToList();

        var originalsOnDisk = clear.Count(r =>
            r.OutputPath is { Length: > 0 } output && !FileFacts.Same(output, r.Path) && FileFacts.Exists(r.Path));
        var notExact = clear
            .Where(r => r.RunWarnings.Any(w => w.StartsWith(BulkTrimEngine.ExactFallbackPrefix, StringComparison.Ordinal)))
            .Select(r => Path.GetFileName(r.Path))
            .ToList();
        var notInRun = Items.Count - finished.Count;

        foreach (var row in refused)
        {
            row.IsCheckedByUser = false;   // kept to retry the delete - never to be trimmed a second time
        }

        var parts = new List<string>();
        if (originalsOnDisk > 0)
        {
            // Normally every cleared row still has its original; if some were moved or binned meanwhile, say both counts
            // rather than state a wrong number of cleared rows.
            parts.Add(originalsOnDisk == clear.Count
                ? originalsOnDisk == 1
                    ? "Cleared 1 from the list — its original is still on disk"
                    : string.Create(CultureInfo.InvariantCulture, $"Cleared {originalsOnDisk} from the list — their originals are still on disk")
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"Cleared {clear.Count} from the list — {originalsOnDisk} original{Plural(originalsOnDisk)} still on disk"));
        }

        if (notExact.Count > 0)
        {
            var names = string.Join(", ", notExact.Take(3));
            parts.Add(notExact.Count > 3
                ? string.Create(CultureInfo.InvariantCulture, $"Not cut exactly (snapped to a keyframe): {names} and {notExact.Count - 3} more")
                : $"Not cut exactly (snapped to a keyframe): {names}");
        }

        if (parts.Count > 0)
        {
            AppendToRunSummary(string.Join(" · ", parts));
        }

        _runReport = Operation.ResultSummary;   // what the clear took away is part of the report; what stays is not

        var kept = new List<string>();
        var unbinnable = refused.Count(r => WhyTheBinCannotTake(r.Path) is not null);
        var held = refused.Count - unbinnable;
        if (held > 0)
        {
            kept.Add(string.Create(CultureInfo.InvariantCulture, $"{held} original{Plural(held)} still in use"));
        }

        if (unbinnable > 0)
        {
            kept.Add(string.Create(CultureInfo.InvariantCulture, $"{unbinnable} original{Plural(unbinnable)} the Recycle Bin cannot take"));
        }

        if (notInRun > 0)
        {
            kept.Add(string.Create(CultureInfo.InvariantCulture, $"{notInRun} not in this run"));
        }

        if (kept.Count > 0)
        {
            AppendToRunSummary("Kept in the list: " + string.Join(", ", kept));
        }

        if (clear.Count == Items.Count)
        {
            DropAllRows();
        }
        else
        {
            DropRows(clear);
        }

        RaiseRunState();

        static string Plural(int n) => n == 1 ? string.Empty : "s";
    }

    /// <summary>
    /// Route a selection change to the ONE shared <see cref="Player"/> (T-100), now DEBOUNCED (T-115):
    /// <list type="bullet">
    /// <item>Any change first <b>cancels the pending debounced open</b> (latest-wins) so a superseded
    /// row never opens — arrowing through N rows collapses to one open of the settled row.</item>
    /// <item>A <b>null</b> selection (list cleared / nothing selected) unloads IMMEDIATELY, having just
    /// cancelled the pending open above — so a stray open can never land after the unload.</item>
    /// <item>A <b>non-null</b> selection schedules <see cref="OpenAfterDebounceAsync"/>: settle for the
    /// debounce window, then — if not superseded — open. The open itself still goes through
    /// <see cref="PlayerViewModel.Open"/> → <see cref="FfmeMediaPlayer"/>'s <see cref="MediaReopenGuard"/>
    /// (T-080), the last-line native-AV safety the debounce sits in front of.</item>
    /// </list>
    /// </summary>
    private void OpenOrUnloadSelected(BulkItemViewModel? item)
    {
        // Latest-wins: a newer selection (or a clear) supersedes any still-pending debounced open.
        CancelPendingOpen();

        if (item is null)
        {
            Player.Unload();
            return;
        }

        var cts = new CancellationTokenSource();
        _openCts = cts;
        _ = OpenAfterDebounceAsync(item, cts);
    }

    /// <summary>
    /// Cancel + dispose the pending debounced open's CTS (if any) so a superseded / cleared / run-preempted
    /// selection never reaches <see cref="PlayerViewModel.Open"/>. Idempotent; safe to call when none is
    /// pending. Mirrors the cancel-prior discipline of the T-108 grabber / <see cref="ThumbnailPreviewViewModel"/>.
    /// </summary>
    private void CancelPendingOpen()
    {
        // T-288: whatever opens next is for a different request (or none), so a ready still to come seeks nowhere.
        _seekOnReadyRow = null;

        var cts = _openCts;
        _openCts = null;
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already retired by its own finally — nothing to cancel.
        }
    }

    /// <summary>
    /// Debounce → open, for one settled selection (T-115). Waits the debounce window off the immediate
    /// call (a newer selection / clear / run cancels the wait via the shared CTS), then — only if this
    /// request is still the current one — opens the file in the shared player.
    ///
    /// <para>Unlike the T-108 frame grabber (which awaits with <c>ConfigureAwait(false)</c> to run ffmpeg
    /// OFF the UI thread and marshals only the tiny result back), the deferred action here IS a UI-thread
    /// operation — <see cref="PlayerViewModel.Open"/> drives the FFME element + raises bound state — so the
    /// whole method stays on the captured context (<c>ConfigureAwait(true)</c>): in the app that resumes on
    /// the WPF dispatcher; under an immediate test delay the already-complete await continues inline, so the
    /// open is observable synchronously. WPF-free: pure <see cref="Task"/> / <see cref="CancellationToken"/>
    /// / delay-func, no PresentationFramework types.</para>
    /// </summary>
    private async Task OpenAfterDebounceAsync(BulkItemViewModel row, CancellationTokenSource cts)
    {
        try
        {
            // Settle before the heavy FFME open. A newer selection cancels this wait (latest-wins).
            await _selectionOpenDelay(_selectionOpenDebounce, cts.Token).ConfigureAwait(true);

            if (cts.Token.IsCancellationRequested)
            {
                return; // superseded after the wait resolved but before we opened
            }

            // T-288: record whose ready this is BEFORE the open is sent, so a player that raises ready synchronously
            // (a fake, or a source that opens at once) still finds it.
            _seekOnReadyRow = row;
            Player.Open(row.Path);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer selection / a clear / a run — drop silently (no open lands).
        }
        finally
        {
            if (ReferenceEquals(_openCts, cts))
            {
                _openCts = null;
            }

            cts.Dispose();
        }
    }

    // ---- Set-at-playhead (T-101) ------------------------------------------------------------

    /// <summary>
    /// Set the selected row's intro-end to the shared preview player's current playhead
    /// (<see cref="PlayerViewModel.Position"/>). Writing <see cref="CutMarkerViewModel.Requested"/>
    /// re-snaps to the row's keyframes automatically — the same path the per-row scrub handles and the
    /// editable IN field use — so the row's scrub bar updates live. No-op without a selection / a ready
    /// player (also guarded by <see cref="CanSetCutAtPlayhead"/> on the command).
    /// </summary>
    public void SetIntroAtPlayhead()
    {
        if (!CanSetCutAtPlayhead)
        {
            return;
        }

        _selectedItem!.IntroEnd.Requested = Player.Position;
    }

    /// <summary>
    /// T-288 — "Set intro-end → all ticked": <see cref="SetIntroAtPlayhead"/>, then the same intro-end on every
    /// other ticked row through <see cref="ApplyCutToTicked"/>. Only the intro is written: every row's outro
    /// (present or absent) stays as it was.
    /// </summary>
    public void SetIntroAtPlayheadForAll()
    {
        if (!CanSetCutAtPlayhead)
        {
            return;
        }

        var row = _selectedItem!;
        row.IntroEnd.Requested = Player.Position;
        ApplyCutToTicked(row, CutParts.Intro);
    }

    /// <summary>
    /// Set the selected row's outro-start to the shared preview player's current playhead: add the
    /// outro handle if the row has none (<see cref="BulkItemViewModel.AddOutro"/>), else move the
    /// existing handle by writing <see cref="CutMarkerViewModel.Requested"/> (re-snaps). No-op without
    /// a selection / a ready player (also guarded by <see cref="CanSetCutAtPlayhead"/> on the command).
    /// </summary>
    public void SetOutroAtPlayhead()
    {
        if (!CanSetCutAtPlayhead)
        {
            return;
        }

        SetOutroOnRow(_selectedItem!);
    }

    /// <summary>
    /// T-288 — "Set outro-start → all ticked": <see cref="SetOutroAtPlayhead"/>, then the same tail length (measured
    /// from the END of each file, so videos of different lengths keep the same tail) on every other ticked row
    /// through <see cref="ApplyCutToTicked"/>. Only the outro is written: every row's intro-end stays as it was.
    /// </summary>
    public void SetOutroAtPlayheadForAll()
    {
        if (!CanSetCutAtPlayhead)
        {
            return;
        }

        var row = _selectedItem!;
        SetOutroOnRow(row);
        ApplyCutToTicked(row, CutParts.Outro);
    }

    /// <summary>Move the row's outro-start to the playhead, or add the outro when it has none (re-snaps either way).</summary>
    private void SetOutroOnRow(BulkItemViewModel row)
    {
        if (row.HasOutro)
        {
            row.OutroStart!.Requested = Player.Position;
        }
        else
        {
            row.AddOutro(Player.Position);
        }
    }

    /// <summary>
    /// The shared player's readiness gates both set-at-playhead gestures — refresh their guards when
    /// it flips (mirrors <c>SplitViewModel.OnPlayerChanged</c>). Position ticks do not affect the
    /// guards, so they are ignored here.
    /// </summary>
    private void OnPlayerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.IsReady) or nameof(PlayerViewModel.Duration))
        {
            RaisePlayheadCommandStates();
        }

        // T-288: on the IsReady notification ONLY. The Duration setter raises Duration before IsReady, and a seek at that
        // moment would run while the scrub slider's Maximum binding (DurationSeconds) still reads 0, where WPF could clamp
        // it back; a later Duration change (T-284 may correct it after open) must never seek again either.
        if (e.PropertyName == nameof(PlayerViewModel.IsReady))
        {
            SeekToRequestedIntroEndOnReady();
        }
    }

    /// <summary>
    /// T-288 — a selected row opens with the playhead already on its intro-end: the time in its IN field
    /// (<see cref="CutMarkerViewModel.Requested"/>, the time the user placed, not the keyframe it snapped to, so
    /// re-selecting a row returns to exactly the frame the user chose), clamped to the opened file's duration. Goes
    /// through <see cref="PlayerViewModel.Scrub"/>, the pause-first seek that arms the seek-target hold (the
    /// <c>Position</c> setter would do nothing when the value is unchanged), so selecting never starts playback. A row
    /// with no intro-end (0) opens at 0:00 as before. Runs once per open: the record is cleared first.
    /// </summary>
    private void SeekToRequestedIntroEndOnReady()
    {
        var row = _seekOnReadyRow;
        if (row is null || !Player.IsReady)
        {
            return;
        }

        _seekOnReadyRow = null;   // every selection change clears it first (CancelPendingOpen), so it names the selected row

        var requested = row.IntroEnd.Requested;
        if (requested <= TimeSpan.Zero)
        {
            return;
        }

        var duration = Player.Duration;
        Player.Scrub(duration is { } d && requested > d ? d : requested);
    }

    private void RaisePlayheadCommandStates()
    {
        OnPropertyChanged(nameof(CanSetCutAtPlayhead));
        SetIntroAtPlayheadCommand.RaiseCanExecuteChanged();
        SetOutroAtPlayheadCommand.RaiseCanExecuteChanged();
        SetIntroAtPlayheadForAllCommand.RaiseCanExecuteChanged();
        SetOutroAtPlayheadForAllCommand.RaiseCanExecuteChanged();

        // T-135 depends on the same selection + player-readiness signals.
        OnPropertyChanged(nameof(CanSnapshotProfileThumbnail));
        OnPropertyChanged(nameof(SnapshotUnavailableReason));
        SnapshotProfileThumbnailCommand.RaiseCanExecuteChanged();
        ExportProfilesCommand.RaiseCanExecuteChanged();
    }

    // ---- Apply-to-all (§2.3) ----------------------------------------------------------------

    /// <summary>
    /// T-128 — write the user's checkbox INTENT across every row in one pass. Deliberately writes
    /// <see cref="BulkItemViewModel.IsCheckedByUser"/>, never the computed <c>IsEnabled</c>: intent is what
    /// the user is expressing, and a row the app currently excludes (no cut set yet) keeps that intent so it
    /// joins the batch the moment it becomes eligible. Pure VM state — no probe, no thumbnail grab, no scan.
    /// </summary>
    public void SetAllItemsChecked(bool checkedByUser)
    {
        // Review finding #3: each row's setter raises BOTH IsCheckedByUser and IsEnabled, and OnItemChanged
        // fans EITHER out to RaiseRunState() — whose getters are themselves O(N). Without this guard a
        // single "Select all" on a large batch costs ~2N whole-list re-projections on the UI thread, so the
        // "refresh once" this method claimed was a comment, not a behaviour. Suspend the per-row fan-out for
        // the duration of the write and refresh exactly once at the end.
        _suspendRunStateRefresh = true;
        try
        {
            foreach (var item in Items)
            {
                item.IsCheckedByUser = checkedByUser;
            }
        }
        finally
        {
            _suspendRunStateRefresh = false;
        }

        RaiseRunState();
    }

    /// <summary>
    /// Copy <paramref name="source"/>'s <b>requested</b> cut points to every other checked row whose duration is
    /// known (<see cref="BulkItemViewModel.CanTakeCut"/> — its keyframe scan may still be running, T-173): the
    /// intro-end absolute (time-from-start), the outro <b>from END</b> (<c>Duration − outroStart</c>) so
    /// uneven-length episodes align (D-004 open-decision 1). Each target re-snaps (setting <c>Requested</c>) against
    /// its own keyframes — at once, or when its scan lands — and is classified by <see cref="ApplyOutcome"/>: invalid
    /// rows are <b>reported</b>, never silently dropped (matrix #17); rows still scanning are reported as waiting;
    /// checked rows with no duration are counted as skipped. No-op (null, no report) if the source itself has no
    /// duration yet.
    /// </summary>
    public ApplyToAllReport? ApplyToAll(BulkItemViewModel? source) => ApplyCutToTicked(source, CutParts.Both);

    /// <summary>
    /// T-288 — the one copy implementation behind the whole-cut gestures (<see cref="ApplyToAll"/>, the per-row ⧉
    /// button, the profile apply) and the two "→ all ticked" set-at-playhead gestures: write <paramref name="parts"/>
    /// of <paramref name="source"/>'s cut onto every other ticked row. The re-snap against each target's own
    /// keyframes, the from-END outro, the <see cref="BulkItemViewModel.CanTakeCut"/> / still-scanning handling and
    /// the <see cref="ApplyOutcome"/> classification are shared, so a part-only apply cannot drift from the whole-cut
    /// one. A part not in <paramref name="parts"/> is never touched on any target — a row's outro (present or absent)
    /// survives an intro-only apply, and its intro-end survives an outro-only one. No-op (null, no report) if the
    /// source itself has no duration yet.
    /// </summary>
    private ApplyToAllReport? ApplyCutToTicked(BulkItemViewModel? source, CutParts parts)
    {
        if (source is null || !source.CanTakeCut)
        {
            return null;
        }

        var writeIntro = parts.HasFlag(CutParts.Intro);
        var writeOutro = parts.HasFlag(CutParts.Outro);
        var sourceDuration = source.Duration.GetValueOrDefault(); // CanTakeCut guarantees a value
        var introReq = source.IntroEnd.Requested;
        TimeSpan? tail = source.HasOutro ? sourceDuration - source.OutroStart!.Requested : (TimeSpan?)null;

        var outcome = new ApplyOutcome();

        foreach (var target in Items)
        {
            if (ReferenceEquals(target, source) || !target.IsCheckedByUser)
            {
                continue; // the source itself, and rows the user has not ticked, are out of scope — never "skipped"
            }

            if (!target.CanTakeCut)
            {
                outcome.SkipNotLoaded(); // no duration to measure the cut against yet (not probed, or the probe failed)
                continue;
            }

            var targetDuration = target.Duration.GetValueOrDefault();

            if (writeIntro)
            {
                target.IntroEnd.Requested = introReq; // re-snaps against the target's own keyframes
            }

            if (writeOutro)
            {
                if (tail is { } t)
                {
                    var outroReq = targetDuration - t; // FROM END, so uneven lengths align
                    if (target.HasOutro)
                    {
                        target.OutroStart!.Requested = outroReq;
                    }
                    else
                    {
                        target.AddOutro(outroReq);
                    }
                }
                else
                {
                    target.ClearOutro(); // mirror the source's no-outro shape
                }
            }

            outcome.Applied(target);
        }

        var report = outcome.ToReport();
        ApplyToAllReport = report;
        RaiseRunState();
        return report;
    }

    // ---- Cut profiles (T-103 — thin glue over the T-102 applier/persistence) ----------------

    /// <summary>
    /// Save the SELECTED row's current cut as a profile named <paramref name="name"/>:
    /// <see cref="CutProfileApplier.BuildProfileFromRow"/> → <see cref="IAppSettings.SaveProfile"/>
    /// (upsert-by-name, case-insensitive) → refresh <see cref="Profiles"/> and select the saved one.
    /// No-op without a selected row or a blank/whitespace name (the name is trimmed).
    /// </summary>
    public void SaveProfile(string? name)
    {
        if (_selectedItem is not { } row)
        {
            return;
        }

        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return; // naming UX: non-empty required (upsert on a duplicate name — T-102 already upserts)
        }

        var profile = CutProfileApplier.BuildProfileFromRow(trimmed, row);
        _settings.SaveProfile(profile);
        BumpPictureGeneration(profile.Name); // T-181: every save, the first included
        RefreshProfiles();
        SelectedProfile = Profiles.FirstOrDefault(
            p => string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// T-316 — move the saved profile named <paramref name="name"/> (case-insensitive) to <paramref name="toIndex"/> in the
    /// user's order. <c>false</c>, changing nothing, when the settings refuse it (no such name, or the place it has). The bar's
    /// one entry is MOVED, never re-projected: clearing <see cref="Profiles"/> would reset the bar's scroll and rebuild every
    /// chip for a change of order. A move changes neither a profile's cut times nor its picture, so no generation is bumped
    /// and a re-take in flight still lands.
    /// </summary>
    public bool MoveProfile(string name, int toIndex)
    {
        if (!_settings.MoveProfile(name, toIndex))
        {
            return false;
        }

        // The destination is read back, not trusted: the settings clamp a position past either end.
        var moved = FindBarProfile(name);
        var to = _settings.CutProfiles.ToList().FindIndex(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        var selected = _selectedProfile?.Name;
        if (moved is not null && to >= 0)
        {
            Profiles.Move(Profiles.IndexOf(moved), to);
        }

        SelectedProfile = selected is null ? null : FindBarProfile(selected);
        RaiseProfileCommandStates();
        return true;
    }

    // ---- Profile thumbnails (T-107 — thin glue over the T-106 ProfileThumbnailStore) --------

    /// <summary>
    /// Save the selected row's cut as <paramref name="name"/> (via <see cref="SaveProfile"/>) AND, best-effort
    /// and OFF the save path, capture the row's intro-end frame as the profile's <b>default thumbnail</b>
    /// (T-107). The profile is persisted + shown FIRST — the save is NEVER blocked on the grab — then a
    /// background <see cref="IThumbnailService.GetExactThumbnailAsync"/> at the row's snapped intro-end is copied
    /// into the <see cref="ProfileThumbnailStore"/> and its stored path folded onto the profile. A null /
    /// failed grab (or a store failure) simply leaves the profile with no thumbnail (the picker shows a
    /// placeholder). This is the async step the <see cref="SaveProfileCommand"/> drives (fire-and-forget);
    /// exposed awaitable for tests. Never throws.
    /// </summary>
    public async Task SaveProfileWithAutoThumbnailAsync(string? name, CancellationToken ct = default)
    {
        // 1. Persist + refresh + select immediately — a slow/failed grab must never delay the save.
        SaveProfile(name);

        if (_selectedItem is not { } row)
        {
            return;
        }

        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || FindPersistedProfile(trimmed) is null)
        {
            return; // blank name / nothing was saved → no thumbnail to attach
        }

        // 2. Best-effort intro-end frame grab (the service seeks + shells ffmpeg off the UI thread and
        //    returns null on any failure — but guard anyway so nothing ever escapes onto the save path).
        using var grab = HoldRename();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(GrabTimeLimit);
        string? framePath;
        try
        {
            // T-196: an exact-time grab at the keyframe the cut lands on, in ffmpeg's base (the keyframe time minus the file's start time).
            framePath = await _thumbnails
                .GetExactThumbnailAsync(
                    row.Path, ThumbnailTimes.ClampBeforeEnd(row.ToSeekOffset(row.IntroEnd.Snapped), row.Duration), ProfileThumbnailWidth, limit.Token)
                .ConfigureAwait(true);
        }
        catch
        {
            return; // a failed grab keeps the null thumbnail (placeholder shows)
        }

        if (string.IsNullOrEmpty(framePath))
        {
            return;
        }

        // 3. Copy the frame into the store + fold its stored path onto the profile (re-persist + refresh).
        AttachThumbnail(trimmed, framePath);
    }

    /// <summary>
    /// Override <paramref name="profile"/>'s thumbnail with a user-chosen <paramref name="imagePath"/> (T-107):
    /// copies the image into the <see cref="ProfileThumbnailStore"/> and folds the stored path onto the
    /// profile (re-persist + refresh + reselect). Returns <c>true</c> only when the thumbnail was actually
    /// attached.
    /// <para><b>T-129 — this is a DELIBERATE user gesture, so it REPORTS.</b> "I picked this file" and
    /// getting neither a picture nor a word is indistinguishable from a broken button, so every failure —
    /// no profile selected, nothing chosen, a profile that was never saved, an unreadable/missing image, a
    /// store copy failure — is surfaced on the screen's existing error block via
    /// <see cref="OperationViewModel.ReportFailure"/>. What does NOT change: the profile's current thumbnail
    /// is still left untouched on failure, and this still never throws. A subsequent successful upload
    /// retracts the message it reported (and only that message — a batch failure sharing the surface
    /// survives). The AUTO capture on save (<see cref="SaveProfileWithAutoThumbnailAsync"/>) is deliberately
    /// NOT changed: it stays best-effort and silent.</para>
    /// </summary>
    /// <summary>
    /// T-135 — make the frame currently on screen the selected profile's thumbnail.
    ///
    /// <para>A THIRD entry point onto the same store-and-attach path, not new machinery: it grabs at
    /// <see cref="PlayerViewModel.Position"/> through the same <see cref="IThumbnailService"/> and at the
    /// same <see cref="ProfileThumbnailWidth"/> the auto path uses, then hands the frame to
    /// <see cref="TryAttachThumbnail"/>. Like the upload gesture and unlike the silent auto-capture, this
    /// is something the user deliberately pressed, so a failure is REPORTED (SPEC-007 I66/I69).</para>
    /// </summary>
    /// <returns>True when the frame became the profile's thumbnail.</returns>
    public async Task<bool> SnapshotProfileThumbnailAsync(CancellationToken ct = default)
    {
        if (_selectedProfile is not { } profile)
        {
            ReportThumbnailUploadFailure(ThumbnailAttachOutcome.NoProfile, null, null, string.Empty);
            return false;
        }

        if (_selectedItem is not { } row || !Player.IsReady)
        {
            // No video on screen means there is no frame to capture — say that rather than grabbing
            // whatever the last row happened to be.
            ReportThumbnailUploadFailure(ThumbnailAttachOutcome.NoImageChosen, profile.Name, null, string.Empty);
            return false;
        }

        using var grab = HoldRename();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(GrabTimeLimit);
        string? framePath;
        try
        {
            // T-196: exact-time, at the player's position as it is (the player reports it from the start of the file, ffmpeg's base).
            // T-284: past the picture the screen shows its last frame, so that frame is the one grabbed.
            var grabAt = Player.LastFrameAt is { } last && Player.Position > last
                ? last
                : ThumbnailTimes.ClampBeforeEnd(Player.Position, Player.Duration ?? row.Duration);
            framePath = await _thumbnails
                .GetExactThumbnailAsync(row.Path, grabAt, ProfileThumbnailWidth, limit.Token)
                .ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            ReportThumbnailUploadFailure(ThumbnailAttachOutcome.ImageUnreadable, profile.Name, row.Path, ex.Message);
            return false;
        }

        if (string.IsNullOrEmpty(framePath))
        {
            ReportThumbnailUploadFailure(ThumbnailAttachOutcome.ImageUnreadable, profile.Name, row.Path, string.Empty);
            return false;
        }

        var outcome = TryAttachThumbnail(profile.Name, framePath, out var detail);
        if (outcome == ThumbnailAttachOutcome.Attached)
        {
            ClearThumbnailUploadError();
            return true;
        }

        ReportThumbnailUploadFailure(outcome, profile.Name, framePath, detail);
        return false;
    }

    /// <summary>
    /// T-147 - export every profile, pictures included, to one file the user chooses. The view supplies
    /// the destination (a save dialog); null/blank cancels. Reports through the same surface the other
    /// deliberate profile gestures use.
    /// </summary>
    public Func<string?>? ChooseProfileExportPath { get; set; }

    /// <summary>T-147 - the view supplies a backup file to import; null/blank cancels.</summary>
    public Func<string?>? ChooseProfileImportPath { get; set; }

    /// <summary>
    /// T-147 - asked when an import would overwrite profiles that already exist. Returning false keeps
    /// the existing ones and imports only the new. Defaults to KEEPING them: an unwired host must never
    /// silently overwrite.
    /// </summary>
    public Func<int, bool> ConfirmProfileOverwrite { get; set; } = _ => false;

    /// <summary>T-147 - write all profiles + their pictures to one portable file.</summary>
    public void ExportProfiles()
    {
        if (ChooseProfileExportPath?.Invoke() is not { Length: > 0 } destination)
        {
            return;
        }

        try
        {
            var (count, images) = ProfileBackup.Export(_settings.CutProfiles, destination);
            Operation.ResultSummary = string.Create(
                CultureInfo.InvariantCulture,
                $"Exported {count} profile(s), {images} with pictures");
            ClearThumbnailUploadError();
        }
        catch (Exception ex)
        {
            ReportProfileBackupFailure("Those profiles could not be exported.", ex.Message);
        }
    }

    /// <summary>
    /// T-147 - restore profiles from a backup. Plans first, so a corrupt file changes NOTHING and a name
    /// collision is the user's decision rather than a silent overwrite.
    /// </summary>
    public void ImportProfiles()
    {
        if (ChooseProfileImportPath?.Invoke() is not { Length: > 0 } source)
        {
            return;
        }

        var plan = ProfileBackup.Plan(source, _settings.CutProfiles);
        if (plan.Failed)
        {
            ReportProfileBackupFailure("That backup could not be imported.", plan.Error ?? string.Empty);
            return;
        }

        if (plan.Total == 0)
        {
            Operation.ResultSummary = "That backup contained no profiles";
            return;
        }

        var overwrite = plan.Colliding.Count > 0 && ConfirmProfileOverwrite(plan.Colliding.Count);

        var (written, restored) = ProfileBackup.Apply(plan, _settings, _thumbnailStore, overwrite);
        foreach (var name in plan.New.Concat(plan.Colliding).Select(p => p.Name))
        {
            BumpPictureGeneration(name); // T-181: a restore may replace any picture in the set
        }

        RefreshProfiles();

        var kept = plan.Colliding.Count > 0 && !overwrite
            ? string.Create(CultureInfo.InvariantCulture, $", kept {plan.Colliding.Count} existing")
            : string.Empty;

        Operation.ResultSummary = string.Create(
            CultureInfo.InvariantCulture,
            $"Imported {written} profile(s), {restored} with pictures{kept}");
        ClearThumbnailUploadError();
    }

    private void ReportProfileBackupFailure(string message, string detail)
    {
        // (category, message, rawTail, hint) - the detail is the COPYABLE body, the hint is the advice.
        Operation.ReportFailure(new UserFacingError(
            ErrorCategory.InvalidArgument,
            message,
            detail,
            "Check the file is a profile backup written by this app, and that you can read and write it."));
    }

    public bool UploadThumbnail(CutProfile? profile, string? imagePath)
    {
        ThumbnailAttachOutcome outcome;
        var detail = string.Empty;

        if (profile is null)
        {
            outcome = ThumbnailAttachOutcome.NoProfile;
        }
        else if (string.IsNullOrWhiteSpace(imagePath))
        {
            outcome = ThumbnailAttachOutcome.NoImageChosen;
        }
        else if (File.Exists(imagePath) && !ImageSignature.IsImage(imagePath))
        {
            // T-170. Checked HERE and not inside TryAttachThumbnail on purpose: this is the trust
            // boundary. An upload is a file the user picked off their disk through a dialog with an
            // "All files" escape hatch; the auto and snapshot paths are frames THIS app just asked
            // ffmpeg to write, so validating them would be checking our own output. The store copies
            // bytes verbatim (SPEC-007 I42) and never looked, which is how a 1-byte file containing
            // the character 'x' came to be attached to a profile in a real store.
            //
            // Guarded on File.Exists so a MISSING pick keeps its own, more useful message: it falls
            // through to the store, which throws FileNotFound -> ImageUnreadable ("may have been moved,
            // renamed or deleted"). "That file is not an image" would be true but unhelpful.
            outcome = ThumbnailAttachOutcome.NotAnImage;
        }
        else
        {
            outcome = TryAttachThumbnail(profile.Name, imagePath, out detail);
        }

        if (outcome == ThumbnailAttachOutcome.Attached)
        {
            ClearThumbnailUploadError();
            return true;
        }

        ReportThumbnailUploadFailure(outcome, profile?.Name, imagePath, detail);
        return false;
    }

    /// <summary>
    /// Clear <paramref name="profile"/>'s thumbnail (T-107): best-effort delete the stored file(s) — by name
    /// (covers any stored extension) and by the exact recorded path — then null the profile's
    /// <see cref="CutProfile.ThumbnailPath"/> (re-persist + refresh + reselect), so the picker reverts to the
    /// placeholder. No-op when the profile is unset or has no persisted entry. Never throws.
    /// </summary>
    public void ClearThumbnail(CutProfile? profile)
    {
        if (profile is null || FindPersistedProfile(profile.Name) is not { } existing)
        {
            return;
        }

        _thumbnailStore.Delete(existing.Name); // best-effort (missing/locked file swallowed)
        if (existing.ThumbnailPath is { } path)
        {
            _thumbnailStore.DeleteByPath(path);
        }

        _settings.SaveProfile(existing with { ThumbnailPath = null });
        BumpPictureGeneration(existing.Name);
        RefreshProfiles();
        SelectedProfile = FindBarProfile(existing.Name);
    }

    /// <summary>
    /// The SILENT store-and-attach wrapper the auto-default (<see cref="SaveProfileWithAutoThumbnailAsync"/>)
    /// uses: attempt the attach and discard the outcome. Best-effort by design — an un-saved profile or a
    /// store failure (blank/missing source, locked target) leaves the profile unchanged and says nothing,
    /// because the thumbnail is a side effect of "Save" and must never interrupt the save (T-107 / T-129).
    /// </summary>
    private void AttachThumbnail(string profileName, string imagePath)
        => TryAttachThumbnail(profileName, imagePath, out _);

    /// <summary>
    /// Shared store-and-attach step for the auto-default and upload paths: copy <paramref name="imagePath"/>
    /// into the store under the persisted profile's name, fold the returned stored path onto the profile,
    /// then re-persist + refresh + reselect. Never throws — it CLASSIFIES instead, so the deliberate
    /// upload gesture can report what went wrong (T-129) while the auto path keeps ignoring it.
    /// <para>On any failure it returns before writing anything: no profile upsert, no
    /// <see cref="RefreshProfiles"/> re-projection, and no file I/O beyond the single store call that
    /// refused — which is what leaves the profile's current thumbnail exactly as it was.</para>
    /// </summary>
    /// <param name="detail">The refusing exception's message (empty on success) — the copyable detail line.</param>
    /// <param name="keepSelection">
    /// T-181: leave the bar's selection on whatever profile it was on (re-pointed at its refreshed instance, or
    /// none) instead of moving it to the thumbnailed profile. Only the background re-take on apply uses it —
    /// the user may have moved on to another profile while its grab was in flight. Every other caller keeps
    /// today's select-the-thumbnailed-profile behaviour.
    /// </param>
    private ThumbnailAttachOutcome TryAttachThumbnail(
        string profileName, string imagePath, out string detail, bool keepSelection = false)
    {
        detail = string.Empty;

        if (FindPersistedProfile(profileName) is not { } existing)
        {
            return ThumbnailAttachOutcome.ProfileNotSaved; // the profile must be saved before a thumbnail can hang off it
        }

        // T-169: normalize BEFORE the store sees it, so every source converges on one width — which is
        // what SPEC-007 I74 has always claimed and, until now, was not true of uploads. Best-effort: a
        // null means "already small enough, or could not be re-encoded", and the original is stored
        // untouched exactly as before. Shrinking only; a 64px picture is never blown up to 320.
        var normalized = ImageNormalizer.ShrinkToWidth(imagePath, ProfileThumbnailWidth);
        var toStore = normalized ?? imagePath;

        string storedPath;
        try
        {
            storedPath = _thumbnailStore.Save(existing.Name, toStore);
        }
        catch (Exception ex)
        {
            detail = ex.Message;

            // A blank/missing source is the PICK being wrong; anything else (locked target, unwritable
            // root, I/O error) is the STORE failing to take the copy — two different things to tell a user.
            return ex is FileNotFoundException or DirectoryNotFoundException or ArgumentException
                ? ThumbnailAttachOutcome.ImageUnreadable
                : ThumbnailAttachOutcome.StoreFailed;
        }

        finally
        {
            // The re-encoded temp file has served its purpose whether the store took it or threw.
            if (normalized is not null)
            {
                try
                {
                    File.Delete(normalized);
                }
                catch
                {
                    // best-effort; a stray temp file is not worth failing an upload over
                }
            }
        }

        var selectedName = _selectedProfile?.Name;
        _settings.SaveProfile(existing with { ThumbnailPath = storedPath });
        BumpPictureGeneration(existing.Name);
        RefreshProfiles();
        SelectedProfile = keepSelection
            ? selectedName is null ? null : FindBarProfile(selectedName)
            : FindBarProfile(existing.Name);
        return ThumbnailAttachOutcome.Attached;
    }

    /// <summary>
    /// T-129: turn a failed <see cref="UploadThumbnail"/> into a message on the screen's EXISTING error
    /// surface (<see cref="OperationViewModel.Error"/> — headline + hint + Copy details), the same block
    /// a failed batch uses. Each outcome gets its own headline and the one action that fixes it; the chosen
    /// path plus the refusing exception's message become the copyable detail.
    /// </summary>
    private void ReportThumbnailUploadFailure(
        ThumbnailAttachOutcome outcome,
        string? profileName,
        string? imagePath,
        string detail)
    {
        var (category, message, hint) = outcome switch
        {
            ThumbnailAttachOutcome.NoProfile => (
                ErrorCategory.InvalidArgument,
                "No cut profile is selected, so there is nothing to give a thumbnail to.",
                "Pick a profile in the profile bar first, then choose an image."),
            ThumbnailAttachOutcome.NoImageChosen => (
                ErrorCategory.InvalidArgument,
                "No image was chosen, so the profile thumbnail was not changed.",
                "Choose a PNG or JPG (or another image file) and try again."),
            ThumbnailAttachOutcome.ProfileNotSaved => (
                ErrorCategory.InvalidArgument,
                string.Create(CultureInfo.InvariantCulture, $"'{profileName}' is not a saved profile yet, so its thumbnail could not be stored."),
                "Save the profile first (Save current as…), then set its thumbnail."),
            ThumbnailAttachOutcome.ImageUnreadable => (
                ErrorCategory.CorruptInput,
                "That image could not be read, so the profile thumbnail was not changed.",
                "The file may have been moved, renamed or deleted. Choose another image."),
            ThumbnailAttachOutcome.NotAnImage => (
                ErrorCategory.InvalidArgument,
                "That file is not an image, so the profile thumbnail was not changed.",
                "Pick a PNG, JPEG, BMP, GIF, WEBP or TIFF. The file dialog's \"All files\" option will "
                + "let you choose anything, including files this app cannot show."),
            _ => (
                ErrorCategory.PermissionDenied,
                "That image could not be stored as the profile's thumbnail.",
                "The file may be open in another program, or the thumbnails folder may not be writable. Try another image."),
        };

        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(imagePath))
        {
            parts.Add(imagePath!);
        }

        if (!string.IsNullOrWhiteSpace(detail))
        {
            parts.Add(detail);
        }

        var error = new UserFacingError(category, message, string.Join(Environment.NewLine, parts), hint);
        _thumbnailUploadError = error;
        Operation.ReportFailure(error);
    }

    /// <summary>
    /// T-129: retract the upload failure THIS VM reported, once a later upload succeeds. Deliberately
    /// reference-scoped — the same surface also carries batch failures (e.g. a Blocked disk pre-flight),
    /// and a successful thumbnail upload must never erase one of those.
    /// </summary>
    private void ClearThumbnailUploadError()
    {
        if (_thumbnailUploadError is null)
        {
            return;
        }

        if (ReferenceEquals(Operation.Error, _thumbnailUploadError))
        {
            Operation.ReportFailure(null);
        }

        _thumbnailUploadError = null;
    }

    /// <summary>The persisted profile whose name matches (case-insensitive), or null.</summary>
    private CutProfile? FindPersistedProfile(string name) => _settings.CutProfiles
        .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The bar's projected profile whose name matches (case-insensitive), or null — used to re-point the selection at the refreshed instance.</summary>
    private CutProfile? FindBarProfile(string name) => Profiles
        .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Apply <see cref="SelectedProfile"/> to the selected row only (<see cref="CutProfileApplier.ApplyProfile"/>),
    /// surfacing the returned <see cref="ApplyToAllReport"/> the same way apply-to-all does. No-op without both.
    /// </summary>
    public ApplyToAllReport? ApplyProfileToSelected()
    {
        if (_selectedProfile is not { } profile || _selectedItem is not { } row)
        {
            return null;
        }

        var report = CutProfileApplier.ApplyProfile(profile, new[] { row });
        ApplyToAllReport = report;
        RaiseRunState();
        StartPictureRefresh(profile, new[] { row }, report);
        return report;
    }

    /// <summary>
    /// Apply <see cref="SelectedProfile"/> to every user-checked row (mirrors the apply-to-all targeting —
    /// the raw <c>IsCheckedByUser</c> intent, so a profile can also re-validate a currently-invalid checked
    /// row). Each target re-snaps + re-validates in the applier; invalidated rows are REPORTED through the
    /// shared <see cref="ApplyToAllReport"/> (and keep their own red per-row chip). No-op without a profile.
    /// </summary>
    public ApplyToAllReport? ApplyProfileToAll()
    {
        if (_selectedProfile is not { } profile)
        {
            return null;
        }

        var targets = Items.Where(i => i.IsCheckedByUser).ToList();
        var report = CutProfileApplier.ApplyProfile(profile, targets);
        ApplyToAllReport = report;
        RaiseRunState();

        // T-181: the picture source is the selected row when it is a target, otherwise the targets in list order.
        var sources = _selectedItem is { } selected && targets.Contains(selected)
            ? targets.Where(t => !ReferenceEquals(t, selected)).Prepend(selected).ToList()
            : targets;
        StartPictureRefresh(profile, sources, report);
        return report;
    }

    /// <summary>
    /// Delete <see cref="SelectedProfile"/> from settings (<see cref="IAppSettings.DeleteProfile"/>) and the
    /// bar, then refresh + re-point the selection at the first remaining profile (or none). No-op if unset.
    /// </summary>
    public void DeleteSelectedProfile()
    {
        if (_selectedProfile is not { } profile)
        {
            return;
        }

        _settings.DeleteProfile(profile.Name);
        BumpPictureGeneration(profile.Name); // T-181: the entry is kept, so a re-created profile starts higher
        RefreshProfiles();
        SelectedProfile = Profiles.FirstOrDefault();
    }

    // ---- T-313: edit a saved profile's intro and outro ---------------------------------------------

    /// <summary>The seconds a nudge button may carry: the six amounts of the Edit popup, and nothing else.</summary>
    private static readonly double[] NudgeAmounts = { -10, -5, -1, 1, 5, 10 };

    /// <summary>
    /// The amount a nudge parameter carries, or null for no amount. The shared parser also reads NaN, infinity and
    /// fractions, so only a parsed value that is one of the six button amounts counts (a parameter that is not one
    /// is no amount, and the nudge does nothing).
    /// </summary>
    private static double? NudgeAmount(object? parameter)
    {
        var seconds = SecondsParameter.Parse(parameter);
        return Array.IndexOf(NudgeAmounts, seconds) >= 0 ? seconds : null;
    }

    private bool CanBeginProfileEdit => _selectedProfile is not null && _editedProfile is null;

    /// <summary>
    /// Open the Edit popup on the selected profile: capture the persisted profile as <see cref="EditedProfile"/> and
    /// snapshot its intro and outro, which <see cref="RevertProfileEditCommand"/> puts back. Nothing is written.
    /// No-op with nothing selected, or while an edit is already open (a second click would reset the snapshot).
    /// </summary>
    private void BeginProfileEdit()
    {
        if (!CanBeginProfileEdit || FindPersistedProfile(_selectedProfile!.Name) is not { } persisted)
        {
            return;
        }

        _editOpenedIntro = persisted.IntroFromStart;
        _editOpenedOutro = persisted.OutroFromEnd;
        _lastMove = null;                   // T-333: a new edit starts a new run of moves,
        ShowProfileHistory = false;         // with the history closed
        EditedProfileName = persisted.Name; // T-314: before the popup opens, and over anything typed in an earlier edit
        EditedProfile = persisted;
    }

    /// <summary>End the edit (Done, Escape, another chip, a delete, a new profile, the fold). Writes nothing.</summary>
    private void EndProfileEdit() => EditedProfile = null;

    private bool CanNudgeIntro(object? parameter) =>
        _editedProfile is { } edited
        && NudgeAmount(parameter) is { } seconds
        && (seconds > 0 || edited.IntroFromStart > TimeSpan.Zero); // D4: a minus is disabled at 0

    private bool CanNudgeOutro(object? parameter) =>
        _editedProfile is { } edited
        && NudgeAmount(parameter) is { } seconds
        && (seconds > 0 || edited.OutroFromEnd is not null); // D5: no outro, no minus

    /// <summary>D4 — the intro plus the amount, floored at 0 ("keeps from the start"). No-op when the nudge cannot execute.</summary>
    private void NudgeIntro(object? parameter)
    {
        if (!CanNudgeIntro(parameter))
        {
            return;
        }

        var amount = TimeSpan.FromSeconds(NudgeAmount(parameter)!.Value);
        CommitEditedOffsets(EditMove.Nudge, current =>
        {
            var intro = SaturatingAdd(current.IntroFromStart, amount);
            return (intro < TimeSpan.Zero ? TimeSpan.Zero : intro, current.OutroFromEnd);
        });
    }

    /// <summary>
    /// D5 — with an outro, the outro plus the amount, where a result of 0 or less removes it (<c>null</c>, the
    /// profile's own no-trim shape); with none, a plus creates one of that many seconds. No-op when the nudge cannot execute.
    /// </summary>
    private void NudgeOutro(object? parameter)
    {
        if (!CanNudgeOutro(parameter))
        {
            return;
        }

        var amount = TimeSpan.FromSeconds(NudgeAmount(parameter)!.Value);
        CommitEditedOffsets(EditMove.Nudge, current =>
        {
            TimeSpan? outro = current.OutroFromEnd is { } existing ? SaturatingAdd(existing, amount) : amount;
            return (current.IntroFromStart, outro > TimeSpan.Zero ? outro : null);
        });
    }

    /// <summary>
    /// <paramref name="value"/> plus <paramref name="amount"/>, held at the ends of the range instead of throwing: the model
    /// has no upper bound (a restored profile can hold <see cref="TimeSpan.MaxValue"/>, SPEC-007 I12), so a plus on it must
    /// not end in the crash dialog. An apply clamps whatever is saved to the file (I20, I21).
    /// </summary>
    private static TimeSpan SaturatingAdd(TimeSpan value, TimeSpan amount)
    {
        if (amount > TimeSpan.Zero && value > TimeSpan.MaxValue - amount)
        {
            return TimeSpan.MaxValue;
        }

        if (amount < TimeSpan.Zero && value < TimeSpan.MinValue - amount)
        {
            return TimeSpan.MinValue;
        }

        return value + amount;
    }

    /// <summary>Which gesture moved the offsets: it decides whether the move continues the run (T-333, D2).</summary>
    private enum EditMove
    {
        Nudge,
        Revert,
        Restore,
    }

    private bool CanRevertProfileEdit =>
        _editedProfile is { } edited
        && (edited.IntroFromStart != _editOpenedIntro || edited.OutroFromEnd != _editOpenedOutro);

    /// <summary>D7 — put back the offsets the popup opened with; the name and the picture stay as they are now.</summary>
    private void RevertProfileEdit()
    {
        if (!CanRevertProfileEdit)
        {
            return;
        }

        var intro = _editOpenedIntro;
        var outro = _editOpenedOutro;
        CommitEditedOffsets(EditMove.Revert, _ => (intro, outro));
    }

    private bool CanRestoreProfileVersion(object? parameter) =>
        _editedProfile is not null && parameter is CutProfileVersion version && _editedProfileVersions.Contains(version);

    /// <summary>
    /// T-333 — put an earlier cut back: a move like any other (D9), so it saves at once, bumps the picture generation,
    /// re-selects, and keeps the cut it replaces, which is then the first line of the list.
    /// </summary>
    private void RestoreProfileVersion(object? parameter)
    {
        if (!CanRestoreProfileVersion(parameter))
        {
            return;
        }

        var version = (CutProfileVersion)parameter!;
        CommitEditedOffsets(EditMove.Restore, _ => (version.IntroFromStart, version.OutroFromEnd));
    }

    /// <summary>
    /// D3 — a move commits at once. Builds the new profile from the CURRENT persisted one (its name and picture as they
    /// are now, only the offsets moved), through the constructor so its validation runs, saves it in place (upsert,
    /// I9), bumps the profile's picture generation so a re-take in flight is discarded (D9), re-projects the bar
    /// (which re-points <see cref="EditedProfile"/>) and selects the profile again, as every profile mutation does:
    /// without that the refresh leaves the bar on null and Apply goes dead after one click.
    /// <para>T-333 (D2, D9) — a nudge or a Revert that finds the profile at the offsets the last nudge wrote continues
    /// that run and adds no version; anything else keeps the cut it replaces. A Restore always does.</para>
    /// </summary>
    private void CommitEditedOffsets(EditMove kind, Func<CutProfile, (TimeSpan Intro, TimeSpan? Outro)> move)
    {
        if (_editedProfile is not { } edited || FindPersistedProfile(edited.Name) is not { } current)
        {
            return;
        }

        var (intro, outro) = move(current);
        var sameEdit = kind != EditMove.Restore && _lastMove == (current.IntroFromStart, current.OutroFromEnd);
        if (kind != EditMove.Nudge)
        {
            _lastMove = null;
        }
        else if (intro != current.IntroFromStart || outro != current.OutroFromEnd)
        {
            _lastMove = (intro, outro); // a nudge that changed nothing (an intro held at the top) leaves it as it was
        }

        _settings.SaveProfile(new CutProfile(current.Name, intro, outro, current.ThumbnailPath), sameEdit);
        BumpPictureGeneration(current.Name);
        RefreshProfiles();
        if (_editedProfile is { } stillEditing)
        {
            SelectedProfile = FindBarProfile(stillEditing.Name);
        }
    }

    // ---- T-314: rename the edited profile ----------------------------------------------------------

    private bool CanRenameProfile =>
        _editedProfile is { } edited
        && RenameRefusal is null
        && !string.Equals(_editedProfileName.Trim(), edited.Name, StringComparison.Ordinal);

    /// <summary>
    /// T-314 — rename the edited profile in place: its index, its values and its picture stay. The order is fixed (D6),
    /// because the re-projection ends an edit whose name is gone: carry the picture, rename in settings, delete the old
    /// file, bump both names' picture generations, re-point the edit, re-project, re-select.
    /// </summary>
    private void RenameEditedProfile()
    {
        if (!CanRenameProfile || FindPersistedProfile(_editedProfile!.Name) is not { } current)
        {
            return;
        }

        var newName = _editedProfileName.Trim();
        var oldPath = current.ThumbnailPath;
        var ownFile = oldPath is not null && !oldPath.Contains('\0') && IsStoreFileOf(oldPath, current.Name); // a hand edit can hold a NUL
        var newPath = oldPath;
        var carried = false;

        // D4: a file that is gone never leaves the profile on the old name's slot, which a later profile of that name
        // would fill. The store's own is pointed at the new name's slot, so an apply still re-takes it (I110).
        if (!File.Exists(oldPath))
        {
            newPath = ownFile ? EmptySlot(newName, oldPath!) : null;
        }

        // 1. A copy first: the old picture stays where it is until the rename has happened. A change of letter case
        // only keeps the same file.
        else if (ownFile && !string.Equals(
                     ProfileThumbnailStore.SafeFileName(current.Name), ProfileThumbnailStore.SafeFileName(newName), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                KeepLeftovers(newName);
                newPath = _thumbnailStore.Save(newName, oldPath!);
                carried = true;
            }
            catch (Exception ex)
            {
                ReportRenameFailure(ex.Message);
                return;
            }
        }

        // 2. In place. The constructor, never `with`, so the name is validated.
        var renamed = new CutProfile(newName, current.IntroFromStart, current.OutroFromEnd, newPath);
        if (!_settings.RenameProfile(current.Name, renamed))
        {
            if (carried)
            {
                _thumbnailStore.DeleteByPath(newPath!);
            }

            RaiseRenameStates(); // the refusal line says why
            return;
        }

        // 3. Best-effort: a file that cannot be deleted is an orphan, nothing points at it. Kept when the settings write
        // did not reach the file, which then still names it.
        if (carried && _settings.LastWriteSucceeded
            && !string.Equals(Path.GetFullPath(oldPath!), Path.GetFullPath(newPath!), StringComparison.OrdinalIgnoreCase))
        {
            _thumbnailStore.DeleteByPath(oldPath!);
        }

        // 4. A re-take in flight for the old name is discarded; a later profile of either name starts higher.
        BumpPictureGeneration(current.Name);
        BumpPictureGeneration(newName);

        // 5 to 7.
        EditedProfile = renamed;
        EditedProfileName = renamed.Name;
        RefreshProfiles();
        SelectedProfile = FindBarProfile(renamed.Name);
        ClearRenameError();

        // A "re-taken" line still on screen names the profile: it follows the name.
        if (_profilePictureRefreshNote is { } note)
        {
            SetPictureRefreshNote(
                note.Replace($"Picture for \"{current.Name}\"", $"Picture for \"{renamed.Name}\"", StringComparison.OrdinalIgnoreCase),
                _profilePictureRefreshKeptPath);
        }
    }

    /// <summary>
    /// T-314 (D4) — whether <paramref name="path"/> is the store's own file for <paramref name="name"/>: directly in its
    /// root, under that name's stem. Only such a file moves with a rename (left under the old name, a later profile of
    /// that name would overwrite it). Only a hand edit makes any other, and it is left alone.
    /// </summary>
    private bool IsStoreFileOf(string path, string name)
    {
        var folder = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(Path.GetFullPath(path)) ?? string.Empty);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_thumbnailStore.Root));

        return string.Equals(folder, root, StringComparison.OrdinalIgnoreCase)
            && string.Equals(
                Path.GetFileNameWithoutExtension(path), ProfileThumbnailStore.SafeFileName(name), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// T-314 — <see cref="ProfileThumbnailStore.Save"/> displaces every file under the stem it writes. No profile has the
    /// new name, so such a file is a leftover; but a settings file that never took an earlier write may still name it,
    /// so a copy is kept in <c>replaced/</c> first. Throws when a copy cannot be made, and then nothing is replaced.
    /// </summary>
    private void KeepLeftovers(string name)
    {
        if (!Directory.Exists(_thumbnailStore.Root))
        {
            return;
        }

        var stem = ProfileThumbnailStore.SafeFileName(name);
        foreach (var file in Directory.EnumerateFiles(_thumbnailStore.Root))
        {
            if (string.Equals(Path.GetFileNameWithoutExtension(file), stem, StringComparison.OrdinalIgnoreCase))
            {
                _thumbnailStore.KeepAside(name, file);
            }
        }
    }

    /// <summary>Where <paramref name="name"/>'s picture would be stored, or null when a leftover file already sits there.</summary>
    private string? EmptySlot(string name, string oldPath)
    {
        var slot = Path.Combine(_thumbnailStore.Root, ProfileThumbnailStore.SafeFileName(name) + Path.GetExtension(oldPath));
        return File.Exists(slot) ? null : slot;
    }

    /// <summary>T-314 — Rename waits while the returned hold is alive: a grab is on its way to the profile's name.</summary>
    private IDisposable HoldRename()
    {
        _grabsInFlight++;
        RaiseRenameStates();
        return new Releaser(() =>
        {
            _grabsInFlight--;
            RaiseRenameStates();
        });
    }

    private sealed class Releaser : IDisposable
    {
        private readonly Action _release;

        public Releaser(Action release) => _release = release;

        public void Dispose() => _release();
    }

    private void RaiseRenameStates()
    {
        OnPropertyChanged(nameof(RenameRefusal));
        RenameProfileCommand.RaiseCanExecuteChanged();
    }

    /// <summary>T-314 (D5) — the picture could not be copied, so nothing was renamed: said on the screen's error block.</summary>
    private void ReportRenameFailure(string detail)
    {
        var error = new UserFacingError(
            ErrorCategory.PermissionDenied,
            "The profile's picture could not be moved, so the profile was not renamed.",
            detail,
            "The picture may be open in another program. Close it and try again.");
        _renameError = error;
        Operation.ReportFailure(error);
    }

    /// <summary>T-314 — retract the rename failure this VM reported, and only it (reference-scoped, as the upload's is).</summary>
    private void ClearRenameError()
    {
        if (_renameError is null)
        {
            return;
        }

        if (ReferenceEquals(Operation.Error, _renameError))
        {
            Operation.ReportFailure(null);
        }

        _renameError = null;
    }

    // ---- T-181: re-take a small picture on apply ----------------------------------------------------

    /// <summary>
    /// Completes when no picture re-take is in flight (<see cref="Task.CompletedTask"/> when none started). Every
    /// test awaits it before asserting — the negative ones too — so "nothing was grabbed" can never pass just
    /// because the background work had not run yet.
    /// </summary>
    internal Task PendingPictureRefresh =>
        _pictureRefreshes.Count == 0 ? Task.CompletedTask : Task.WhenAll(_pictureRefreshes.Values.ToList());

    /// <summary>
    /// T-301 — why the last picture re-take changed nothing; null when it landed or none ran. The re-take is silent to
    /// the user (I66), so this is what a failing test prints.
    /// </summary>
    internal string? PictureRefreshDiscard { get; private set; }

    /// <summary>The picture generation of <paramref name="profileName"/> (case-insensitive); 0 before its first change.</summary>
    internal long PictureGeneration(string profileName) =>
        _pictureGenerations.TryGetValue(profileName, out var generation) ? generation : 0;

    private void BumpPictureGeneration(string profileName) =>
        _pictureGenerations[profileName] = ++_pictureGenerationCounter;

    /// <summary>
    /// Whether the picture at <paramref name="path"/> is one an apply re-takes: a readable file narrower than
    /// <see cref="LowResolutionPictureWidth"/>, or a file that is missing (nothing left to protect). Never a
    /// profile with no picture (removing one is deliberate, I78), and never a file that exists but cannot be
    /// measured — a picture we could not measure is never replaced.
    /// </summary>
    private static bool PictureNeedsRefresh(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        if (!File.Exists(path))
        {
            return true;
        }

        return ImageNormalizer.TryReadPixelWidth(path) is { } width && width < LowResolutionPictureWidth;
    }

    /// <summary>
    /// After an apply, start ONE background re-take of <paramref name="applied"/>'s picture when it qualifies
    /// (<see cref="PictureNeedsRefresh"/>), from the first of <paramref name="sources"/> whose probed duration is
    /// longer than the profile's intro — at the profile's own <c>IntroFromStart</c>, not the row's snapped cut, so
    /// no keyframe scan is needed. Nothing starts while one is already in flight for the same name.
    /// </summary>
    private void StartPictureRefresh(
        CutProfile applied, IReadOnlyList<BulkItemViewModel> sources, ApplyToAllReport report)
    {
        if (FindPersistedProfile(applied.Name) is not { } profile)
        {
            return;
        }

        if (_pictureRefreshes.ContainsKey(profile.Name))
        {
            // One in flight per name. It announces under THIS apply now: a re-apply of the same profile before
            // the grab lands must not leave the picture replaced with no note under either summary (T-181 review).
            _pictureRefreshReports[profile.Name] = report;
            OnPropertyChanged(nameof(IsPictureRefreshLineReserved));
            return;
        }

        if (!PictureNeedsRefresh(profile.ThumbnailPath))
        {
            return;
        }

        var source = sources.FirstOrDefault(r => r.Duration is { } d && d > profile.IntroFromStart);
        if (source is null)
        {
            return;
        }

        // Reserve the slot BEFORE starting: a grab that completes synchronously runs the whole refresh, finally
        // included, inside this call, and must find its own entry to free.
        _pictureRefreshes[profile.Name] = Task.CompletedTask;
        _pictureRefreshReports[profile.Name] = report;
        OnPropertyChanged(nameof(IsPictureRefreshLineReserved));
        var refresh = RefreshPictureAsync(
            profile.Name, source.Path, profile.IntroFromStart, PictureGeneration(profile.Name));
        if (refresh.IsCompleted)
        {
            _pictureRefreshes.Remove(profile.Name);
        }
        else
        {
            _pictureRefreshes[profile.Name] = refresh;
        }
    }

    /// <summary>
    /// The re-take itself. Grabs off the UI thread, then — back on it — re-checks that the profile still exists,
    /// its generation is unchanged and its picture still qualifies; keeps the old file aside (a COPY into
    /// <c>replaced/</c>, never a move); attaches the frame by name without moving the selection; and writes the
    /// note only if the latest apply of its profile is still the current report (a same-profile re-apply adopts it). Any failure or discard is silent and leaves the
    /// old picture where it was. Never throws.
    /// </summary>
    private async Task RefreshPictureAsync(string profileName, string videoPath, TimeSpan time, long generation)
    {
        PictureRefreshDiscard = null;
        try
        {
            string? frame;
            try
            {
                // T-196: exact-time, at the profile's offset from the start of the file as it is (ffmpeg's base, not a keyframe pts).
                // T-205: not while a batch runs, and never from a file the batch has replaced with its trimmed version.
                frame = await _readers
                    .ReadAsync(videoPath, ct => _thumbnails.GetExactThumbnailAsync(videoPath, time, ProfileThumbnailWidth, ct), CancellationToken.None)
                    .ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                PictureRefreshDiscard = $"the grab threw: {ex.Message}";
                return; // silent, like the automatic default (I66)
            }

            if (string.IsNullOrEmpty(frame)
                || FindPersistedProfile(profileName) is not { } current
                || PictureGeneration(profileName) != generation
                || !PictureNeedsRefresh(current.ThumbnailPath))
            {
                PictureRefreshDiscard = string.Create(
                    CultureInfo.InvariantCulture,
                    $"no frame, or the profile or its picture changed (frame '{frame}', generation {PictureGeneration(profileName)} of {generation}, picture width {ImageNormalizer.TryReadPixelWidth(FindPersistedProfile(profileName)?.ThumbnailPath)})");
                return;
            }

            var oldPath = current.ThumbnailPath!;
            var hadFile = File.Exists(oldPath);
            string? kept = null;
            if (hadFile)
            {
                try
                {
                    kept = _thumbnailStore.KeepAside(current.Name, oldPath);
                }
                catch (Exception ex)
                {
                    PictureRefreshDiscard = $"the old picture could not be copied aside: {ex.Message}";
                    return; // no copy, no replacement: the old picture stays exactly where it is
                }
            }

            var outcome = TryAttachThumbnail(current.Name, frame, out var refusal, keepSelection: true);
            if (outcome != ThumbnailAttachOutcome.Attached)
            {
                PictureRefreshDiscard = $"the frame could not be attached ({outcome}): {refusal}";
                // The copy is redundant only if the old picture is verifiably back where it was: the store restores its
                // asides best-effort, and deleting the copy after a double failure would lose the picture (T-181 review).
                if (kept is not null && File.Exists(oldPath))
                {
                    _thumbnailStore.DeleteByPath(kept);
                }

                return;
            }

            if (_pictureRefreshReports.TryGetValue(profileName, out var announceUnder)
                && ReferenceEquals(_applyToAllReport, announceUnder))
            {
                var file = Path.GetFileName(videoPath);
                SetPictureRefreshNote(
                    hadFile
                        ? string.Create(
                            CultureInfo.InvariantCulture,
                            $"Picture for \"{current.Name}\" re-taken at full size from {file} — the old one is kept.")
                        : string.Create(
                            CultureInfo.InvariantCulture,
                            $"Picture for \"{current.Name}\" re-taken at full size from {file} — its old picture file was missing."),
                    kept);
            }
        }
        finally
        {
            _pictureRefreshes.Remove(profileName);
            _pictureRefreshReports.Remove(profileName);
            OnPropertyChanged(nameof(IsPictureRefreshLineReserved));
        }
    }

    /// <summary>Re-project <see cref="IAppSettings.CutProfiles"/> into <see cref="Profiles"/> + re-gate the profile commands.</summary>
    private void RefreshProfiles()
    {
        Profiles.Clear();
        foreach (var profile in _settings.CutProfiles)
        {
            Profiles.Add(profile);
        }

        // T-313 (D2): the edit follows its profile by name across the re-projection, and ends when there is none (a delete).
        if (_editedProfile is { } edited)
        {
            EditedProfile = FindBarProfile(edited.Name);

            // T-314: a save or a restore can re-case the name under the open popup; a box nobody typed in follows it,
            // or Rename would be offering to change it back.
            if (_editedProfile is { } now && !string.Equals(now.Name, edited.Name, StringComparison.Ordinal)
                && string.Equals(_editedProfileName, edited.Name, StringComparison.Ordinal))
            {
                EditedProfileName = now.Name;
            }
        }

        OnPropertyChanged(nameof(HasProfiles));
        OnPropertyChanged(nameof(ProfilesSummary));
        RaiseProfileCommandStates();
    }

    /// <summary>T-313 — every command of the Edit popup tells its bound button to ask again.</summary>
    private void RaiseProfileEditCommandStates()
    {
        EditProfileCommand.RaiseCanExecuteChanged();
        EndProfileEditCommand.RaiseCanExecuteChanged();
        NudgeIntroCommand.RaiseCanExecuteChanged();
        NudgeOutroCommand.RaiseCanExecuteChanged();
        RevertProfileEditCommand.RaiseCanExecuteChanged();
        RestoreProfileVersionCommand.RaiseCanExecuteChanged();
        RaiseRenameStates();
    }

    private void RaiseProfileCommandStates()
    {
        OnPropertyChanged(nameof(HasSelectedProfile));
        OnPropertyChanged(nameof(CanSaveProfile));
        OnPropertyChanged(nameof(CanApplyProfileToSelected));
        OnPropertyChanged(nameof(CanApplyProfileToAll));

        // T-111: re-raise EACH profile command explicitly rather than leaning on the "global requery"
        // side effect of a single SaveProfileCommand.RaiseCanExecuteChanged(). Since RelayCommand now
        // raises its OWN CanExecuteChanged deterministically (not only via CommandManager), the Apply→all /
        // Apply→selected / Delete buttons must be re-raised directly so a profile-selection change (e.g.
        // "no profile → disabled", then "profile picked → enabled") notifies their bound buttons every time
        // — the root cause of "Apply → all works once then its enabled-state goes stale."
        SaveProfileCommand.RaiseCanExecuteChanged();
        ApplyProfileToSelectedCommand.RaiseCanExecuteChanged();
        ApplyProfileToAllCommand.RaiseCanExecuteChanged();
        DeleteProfileCommand.RaiseCanExecuteChanged();

        // T-135: the snapshot gate also depends on WHICH profile is selected.
        OnPropertyChanged(nameof(CanSnapshotProfileThumbnail));
        OnPropertyChanged(nameof(SnapshotUnavailableReason));
        SnapshotProfileThumbnailCommand.RaiseCanExecuteChanged();

        // T-313: the Edit gate depends on the selection, and its reason on both the list and the selection.
        OnPropertyChanged(nameof(EditProfileUnavailableReason));
        RaiseProfileEditCommandStates();
    }

    // ---- Run batch (§4 — DELEGATES to T-095) ------------------------------------------------

    /// <summary>
    /// T-296: the listed videos this run leaves out, which the engine would not otherwise know of, so a new output
    /// never takes their place. Null when the run holds the whole list.
    /// </summary>
    private IReadOnlyList<string>? ListedOutside(IReadOnlyCollection<BulkItemViewModel> rows)
    {
        var outside = Items.Where(i => !rows.Contains(i)).Select(i => i.Path).ToList();
        return outside.Count == 0 ? null : outside;
    }

    /// <summary>
    /// Build the runnable rows' batch inputs (input order) and <b>await</b>
    /// <see cref="IBulkTrimEngine.RunAsync"/> through the aggregate op, fanning per-item + weighted-monotonic
    /// overall progress and the returned ledger back onto the rows. Contains NO batch loop / collision /
    /// disk-preflight / cancel-sweep — all inherited from T-095.
    /// <para>T-253 (SPEC-011): pressed while rows in Run's scope are still settling, the run waits for them inside its
    /// operation, then starts the batch by itself (<see cref="RunAfterScansAsync"/>). With every scope row settled it runs
    /// at once, exactly as before.</para>
    /// </summary>
    public async Task RunBatchAsync()
    {
        if (!CanRunBatch)
        {
            return;
        }

        // T-205: taken where the batch itself starts, ended after the sweeps below, which delete and empty.
        using var held = _readers.NewLease();

        var scope = Items.Where(i => i.IsInRunScope).ToList();
        if (scope.Exists(i => i.IsVerdictPending))
        {
            await RunAfterScansAsync(scope, held).ConfigureAwait(true);
            return;
        }

        // T-100: stop the preview decode before the batch trims — don't waste a decoder/CPU on the
        // shared player while ffmpeg is doing the real work. The file stays selected; it re-plays on demand.
        // T-115: also cancel any still-pending debounced open so a select-then-immediately-run gesture can't
        // let a stale open fire AFTER this Stop (stop-on-run wins over an in-flight preview open).
        CancelPendingOpen();

        // T-123: replacing originals is destructive - require an explicit, counted confirmation before
        // anything runs. Declining leaves the batch entirely untouched (zero engine calls).
        if (_replaceOriginal)
        {
            var atRisk = Items.Count(i => i.IsEnabled && i.IsValidCut);
            if (!ConfirmReplaceOriginals(atRisk))
            {
                return;
            }
        }

        held.Take(Items.Select(i => i.Path));

        // T-100/T-115: stop the preview decode before the batch trims.
        // T-122: under ReplaceOriginal a Stop is NOT enough - Stop only halts playback, while Unload is
        // what closes the media element and RELEASES the file handle. A still-open handle on the selected
        // row would make replacing that very file fail, so unload it outright in this mode.
        if (_replaceOriginal)
        {
            Player.Unload();
        }
        else
        {
            Player.Stop();
        }

        BatchState = BulkBatchState.Preparing;
        _runReport = null;
        ApplyToAllReport = null;
        LastFailedItems = Array.Empty<BulkTrimItemResult>();
        LastRunOutputPath = null;

        var rows = Items.Where(i => i.IsEnabled && i.IsValidCut).ToList();
        var items = rows.Select(r => r.BuildBulkTrimItem()).ToList();
        var weights = rows.Select(RowWeight).ToList();

        foreach (var row in rows)
        {
            row.MarkQueued();
        }

        Operation.SeedEstimatedDuration(TimeSpan.FromSeconds(rows.Sum(r => r.KeptDuration!.Value.TotalSeconds)));

        lock (_progressLock)
        {
            _lastOverall = 0d;
        }

        var options = new BulkTrimOptions(
            Overwrite ? CollisionPolicy.Overwrite : CollisionPolicy,
            _replaceOriginal ? OutputMode.ReplaceOriginal : OutputMode.NewFile,
            _exactCut ? CutPrecision.Exact : CutPrecision.Lossless,
            ListedInputs: ListedOutside(rows),
            ListedNow: () => _listedNow);
        BatchResult? batch = null;

        await Operation.RunWithResultAsync(
            work: async (overallProgress, ct) =>
            {
                BatchState = BulkBatchState.Running;
                var engineProgress = new Progress<BulkTrimProgress>(p => OnBatchProgress(p, weights, rows, overallProgress));

                // DELEGATION: the whole batch is the engine's job — the VM never calls ISplitEngine.SplitAsync.
                batch = await _bulkTrimEngine.RunAsync(items, options, engineProgress, ct).ConfigureAwait(true);

                ApplyLedger(batch, rows);

                // T-278 (SPEC-011 I45/I47): a row the result leaves out keeps its Queued overlay no longer — it reverts to its
                // computed state. The batch outcome and BatchState still come from the result.
                RevertUnsettledRows(rows);

                // Re-throw so the aggregate op lands in Cancelled AFTER the ledger set per-row states.
                if (batch.Outcome == BatchOutcome.Cancelled)
                {
                    ct.ThrowIfCancellationRequested();
                }

                return batch;
            },
            failureSelector: b => b!.Outcome == BatchOutcome.Blocked
                ? new UserFacingError(
                    ErrorCategory.DiskFull,
                    "Not enough space to trim these videos.",
                    string.Empty,
                    "Free up disk space and try again.")
                : null, // Completed / CompletedWithFailures are NOT op-level failures
            runningStatus: "Trimming…").ConfigureAwait(true);

        // T-277 (SPEC-011 I45/I47): no ledger came back, so the engine threw — every row was queued above. Nothing the user
        // can see was started: the rows go back to their computed states, and the state names the failure (or the cancel).
        if (batch is null)
        {
            RevertUnsettledRows(rows);
        }

        BatchState = batch is not null ? MapOutcome(batch) : NoLedgerState();
        _runReport = BatchState == BulkBatchState.Completed ? Operation.ResultSummary : null;
        RaiseRunState();

        BinKeptBackupsBeforeEmptying(rows); // T-297 — first, so the report names only what really stays
        ReportBackupsTheBinCouldNotTake(rows); // T-292
        RunAutoDeleteIfArmed(rows); // T-156 — no-op unless the user armed it, and only on a clean batch
        RunAutoClearIfArmed(rows); // T-171 — after the delete, never before: the delete acts on the rows
    }

    /// <summary>T-253: the status line while a run waits for K rows of its scope (SPEC-011).</summary>
    internal static string WaitingForScansStatus(int left) =>
        string.Create(CultureInfo.InvariantCulture, $"Waiting for scans… ({left} left)");

    /// <summary>T-253 (SPEC-011): what a run that waited says when none of the rows it waited for can be cut.</summary>
    internal static readonly UserFacingError NothingToCutError = new(
        ErrorCategory.InvalidArgument,
        "Nothing was cut — none of the videos Run was waiting for can be cut as set.",
        string.Empty,
        "Each row says why. Fix the cut and press Run again.");

    /// <summary>
    /// T-253 test seam: how many times a waiting run has woken from a signal and re-checked its scope — counted after the
    /// wait returns normally, never on cancellation. A test reads it to know that a wake has really run before it asserts
    /// that something did not happen.
    /// </summary>
    internal int RunWaitWakes { get; private set; }

    /// <summary>
    /// T-253 (SPEC-011): Run pressed while rows in its scope are still settling. The scope is fixed at the click (so the
    /// Replace consent, asked here with "up to N", stays true); the aggregate operation starts in a waiting stage
    /// (<see cref="BulkBatchState.WaitingForScans"/>, "Waiting for scans… (K left)", Cancel live, no fraction so the bar
    /// pulses, no engine call), and when every scope row still in the list has settled the batch starts with no further
    /// gesture, from the scope's rows as they are then — exactly as a Run pressed at that moment would.
    /// <para>The engine never uses a row's snap (it re-derives each cut from the shared keyframe cache), so what the wait
    /// buys is the batch's verdicts: which rows run, their <c>MinKeptSpan</c>, no no-op handed over as Skipped, and the
    /// weights and the time left from resolved keyframes.</para>
    /// </summary>
    private async Task RunAfterScansAsync(List<BulkItemViewModel> scope, ReaderHold.Lease held)
    {
        _runScope = scope;
        var rows = new List<BulkItemViewModel>();
        try
        {
            // I85: the counted consent, exactly once, when Run is pressed — ahead of any wait, the preview release, Preparing
            // and any item build. RunWaitsForScans is already true here, so the dialog says "up to N".
            if (_replaceOriginal && !ConfirmReplaceOriginals(scope.Count))
            {
                return;
            }

            _runReport = null;
            ApplyToAllReport = null;
            LastFailedItems = Array.Empty<BulkTrimItemResult>();
            LastRunOutputPath = null;

            BatchResult? batch = null;
            var rowsQueued = false; // T-277: from here on, a run with no ledger has rows to put back

            await Operation.RunWithResultAsync<BatchResult?>(
                work: async (overallProgress, ct) =>
                {
                    try
                    {
                        BatchState = BulkBatchState.WaitingForScans;
                        await WaitForRunScopeAsync(ct).ConfigureAwait(true);
                        ct.ThrowIfCancellationRequested();

                        // The batch starts. The preview stayed usable for fixing cuts while the run waited; stop it now, and
                        // cancel a debounced open still pending so it cannot land after the Unload and hold the file again
                        // under Replace (T-115, T-122).
                        held.Take(Items.Select(i => i.Path)); // T-205: the pictures were free while the run only waited
                        CancelPendingOpen();
                        if (_replaceOriginal)
                        {
                            Player.Unload();
                        }
                        else
                        {
                            Player.Stop();
                        }

                        BatchState = BulkBatchState.Preparing;

                        // I-C: the scope's rows as they are now — an edit made during the wait is cut, a row its scan showed
                        // cannot be cut is left out with its reason and its tick.
                        var waitedFor = _runScope!;
                        var inScope = new HashSet<BulkItemViewModel>(waitedFor);
                        rows.AddRange(waitedFor.Where(i => i.IsEnabled && i.IsValidCut));
                        if (rows.Count == 0)
                        {
                            return null; // I-E: nothing to cut is said, not done
                        }

                        var clauses = WaitedRunClauses(
                            notCut: waitedFor.Count - rows.Count,
                            notInRun: Items.Count(i => !inScope.Contains(i) && !i.IsVerdictPending && i.IsEnabled && i.IsValidCut));

                        var items = rows.Select(r => r.BuildBulkTrimItem()).ToList();
                        var weights = rows.Select(RowWeight).ToList();
                        foreach (var row in rows)
                        {
                            row.MarkQueued();
                        }

                        rowsQueued = true;

                        // I-D: the wait is never counted in the time left.
                        Operation.RestartEstimate(TimeSpan.FromSeconds(rows.Sum(r => r.KeptDuration!.Value.TotalSeconds)));
                        Operation.StatusText = "Trimming…";

                        lock (_progressLock)
                        {
                            _lastOverall = 0d;
                        }

                        // The options were locked from the click (I-G), so these are the options Run was pressed with.
                        var options = new BulkTrimOptions(
                            Overwrite ? CollisionPolicy.Overwrite : CollisionPolicy,
                            _replaceOriginal ? OutputMode.ReplaceOriginal : OutputMode.NewFile,
                            _exactCut ? CutPrecision.Exact : CutPrecision.Lossless,
                            ListedInputs: ListedOutside(rows),
                            ListedNow: () => _listedNow);

                        BatchState = BulkBatchState.Running;
                        var engineProgress = new Progress<BulkTrimProgress>(p => OnBatchProgress(p, weights, rows, overallProgress));
                        batch = await _bulkTrimEngine.RunAsync(items, options, engineProgress, ct).ConfigureAwait(true);

                        ApplyLedger(batch, rows, clauses);

                        // T-278 (SPEC-011 I45/I47): as on the direct run, a row the result leaves out reverts to its computed state.
                        RevertUnsettledRows(rows);

                        if (batch.Outcome == BatchOutcome.Cancelled)
                        {
                            ct.ThrowIfCancellationRequested();
                        }

                        return batch;
                    }
                    finally
                    {
                        // Cleared here, before the operation leaves Running, so a run started the moment this one
                        // ends never finds its own scope or signal cleared by this one's cleanup.
                        _runScope = null;
                        _settled = null;
                    }
                },
                failureSelector: b => b is null
                    ? NothingToCutError
                    : b.Outcome == BatchOutcome.Blocked
                        ? new UserFacingError(
                            ErrorCategory.DiskFull,
                            "Not enough space to trim these videos.",
                            string.Empty,
                            "Free up disk space and try again.")
                        : null,
                runningStatus: WaitingForScansStatus(scope.Count(r => r.IsVerdictPending))).ConfigureAwait(true);

            // T-277 (SPEC-011 I45/I47): rows were queued but no ledger came back — the engine threw. As on the direct run,
            // the rows go back to their computed states and the state names the failure (or the cancel).
            if (batch is null && rowsQueued)
            {
                RevertUnsettledRows(rows);
            }

            // I-F: cancelled while waiting (or every row it waited for removed) — no batch ran, nothing was touched.
            BatchState = batch is not null
                ? MapOutcome(batch)
                : rowsQueued
                    ? NoLedgerState()
                    : Operation.State == OperationState.Cancelled ? BulkBatchState.Cancelled : BulkBatchState.Idle;
            _runReport = BatchState == BulkBatchState.Completed ? Operation.ResultSummary : null;
        }
        finally
        {
            // A declined consent (or a failure before the wait) leaves the scope set at the click; the run's own work clears
            // it otherwise. Only this run's scope is ever cleared here.
            if (ReferenceEquals(_runScope, scope))
            {
                _runScope = null;
                OnPropertyChanged(nameof(RunWaitsForScans));
            }
        }

        RaiseRunState();
        BinKeptBackupsBeforeEmptying(rows); // T-297 — first, so the report names only what really stays
        ReportBackupsTheBinCouldNotTake(rows); // T-292
        RunAutoDeleteIfArmed(rows); // T-156 — no-op unless armed, and only on a clean batch
        RunAutoClearIfArmed(rows); // T-171 — the rows the batch cut; a scope row left out is "not in this run"
    }

    /// <summary>
    /// T-253: wait, inside the run's operation, until every row of its scope still in the list has settled. Each change to a
    /// row or to the list completes <see cref="_settled"/> (<see cref="RaiseRunState"/>); the wake is posted to the captured
    /// context, so it runs after the row's whole synchronous step, and it re-checks before doing anything: a row reads settled
    /// for an instant between its keyframes landing and its Exact head's question being asked (T-223), and the re-check sees
    /// the question and waits on. The scope emptied by Remove ends the run Cancelled.
    /// </summary>
    private async Task WaitForRunScopeAsync(CancellationToken ct)
    {
        while (true)
        {
            var scope = _runScope!;
            if (scope.Count == 0)
            {
                throw new OperationCanceledException("Every row the run was waiting for was removed.", ct);
            }

            var left = scope.Count(r => r.IsVerdictPending);
            if (left == 0)
            {
                return;
            }

            Operation.StatusText = WaitingForScansStatus(left);
            _settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await _settled.Task.WaitAsync(ct).ConfigureAwait(true);
            RunWaitWakes++;
        }
    }

    /// <summary>
    /// T-253 (SPEC-011): the run line's clauses in a run that waited — the scope rows its scans showed cannot be cut, and
    /// the ticked rows outside the scope that could be cut when the batch started (given a cut, or added, after Run was
    /// pressed). A run that did not wait says nothing new: its scope was announced beside the button (T-134).
    /// </summary>
    private static string WaitedRunClauses(int notCut, int notInRun)
    {
        var text = new StringBuilder();
        if (notCut > 0)
        {
            text.Append(notCut == 1
                ? " · 1 not cut — its row says why"
                : string.Create(CultureInfo.InvariantCulture, $" · {notCut} not cut — each row says why"));
        }

        if (notInRun > 0)
        {
            text.Append(string.Create(CultureInfo.InvariantCulture, $" · {notInRun} not in this run — no cut when Run was pressed"));
        }

        return text.ToString();
    }

    /// <summary>
    /// Progress fan-out: forward the current row's fraction (+ Running) and report the VM-computed,
    /// kept-duration-weighted, monotonic-clamped overall bar (D-004 "monotonic overall" risk).
    /// </summary>
    private void OnBatchProgress(
        BulkTrimProgress p,
        IReadOnlyList<double> weights,
        IReadOnlyList<BulkItemViewModel> rows,
        IProgress<double> overallProgress)
    {
        if (p.Phase == BulkTrimPhase.Item && p.ItemIndex >= 0 && p.ItemIndex < rows.Count)
        {
            var row = rows[p.ItemIndex];
            row.MarkRunning();
            row.SetProgress(p.ItemFraction);
        }

        var overall = WeightedOverall(weights, p.ItemIndex, p.ItemFraction);

        double reported;
        lock (_progressLock)
        {
            if (overall > _lastOverall)
            {
                _lastOverall = overall;
            }

            reported = _lastOverall;
        }

        overallProgress.Report(reported);
    }

    /// <summary>
    /// Weighted overall fraction <c>Σ(wᵢ·fᵢ)/Σwᵢ</c> where rows before the current index are done
    /// (<c>fᵢ = 1</c>), the current row contributes <paramref name="itemFraction"/>, and later rows are 0.
    /// Pure + monotonic in (index, fraction) — unit-tested directly.
    /// </summary>
    internal static double WeightedOverall(IReadOnlyList<double> weights, int itemIndex, double itemFraction)
    {
        double num = 0, den = 0;
        for (var i = 0; i < weights.Count; i++)
        {
            var w = weights[i] > 0 ? weights[i] : 1d;
            var f = i < itemIndex ? 1d : i == itemIndex ? Math.Clamp(itemFraction, 0d, 1d) : 0d;
            num += w * f;
            den += w;
        }

        return den > 0 ? num / den : 0d;
    }

    /// <summary>
    /// Ledger fan-out: route each <see cref="BulkTrimItemResult"/> back to its row by <c>Tag</c>
    /// (terminal RowState / Warning / OutputPath / SizeAfter / Error), and set the aggregate result summary.
    /// <para>T-253: <paramref name="runClauses"/> (a run that waited: what it left out, <see cref="WaitedRunClauses"/>) is
    /// appended to the line here, before the run's report is captured, so the report I162 keeps carries it.</para>
    /// </summary>
    private void ApplyLedger(BatchResult batch, IReadOnlyList<BulkItemViewModel> rows, string runClauses = "")
    {
        foreach (var result in batch.Items)
        {
            if (result.Item.Tag is BulkItemViewModel row)
            {
                row.ApplyResult(result);
            }
        }

        LastFailedItems = batch.FailedItems;
        LastRunOutputPath = batch.Items
            .FirstOrDefault(r => r.Outcome == ItemOutcome.Done && !string.IsNullOrEmpty(r.OutputPath))?.OutputPath;

        Operation.ResultSummary = batch.Outcome switch
        {
            BatchOutcome.CompletedWithFailures =>
                string.Create(CultureInfo.InvariantCulture, $"Trimmed {batch.DoneCount}, {batch.FailedCount} failed") + runClauses,
            BatchOutcome.Completed =>
                string.Create(CultureInfo.InvariantCulture, $"Trimmed {batch.DoneCount}") + runClauses,
            _ => Operation.ResultSummary,
        };
    }

    private static BulkBatchState MapOutcome(BatchResult? batch) => batch?.Outcome switch
    {
        BatchOutcome.Completed => BulkBatchState.Completed,
        BatchOutcome.CompletedWithFailures => BulkBatchState.CompletedWithFailures,
        BatchOutcome.Cancelled => BulkBatchState.Cancelled,
        BatchOutcome.Blocked => BulkBatchState.Blocked,
        _ => BulkBatchState.Idle,
    };

    /// <summary>
    /// T-277 (SPEC-011 I47): the state of a run that queued its rows but got no ledger back — the engine threw. A cancel
    /// that surfaced as an exception is still <see cref="BulkBatchState.Cancelled"/>; anything else is
    /// <see cref="BulkBatchState.Failed"/>, never <see cref="BulkBatchState.Idle"/>.
    /// </summary>
    private BulkBatchState NoLedgerState() =>
        Operation.State == OperationState.Cancelled ? BulkBatchState.Cancelled : BulkBatchState.Failed;

    /// <summary>
    /// T-277 / T-278 (SPEC-011 I45): put every row of the run that no ledger entry settled back to its computed state
    /// (<see cref="BulkItemViewModel.RevertUnsettledBatchState"/>), so no row is left reading Queued or Running.
    /// </summary>
    private static void RevertUnsettledRows(IEnumerable<BulkItemViewModel> rows)
    {
        foreach (var row in rows)
        {
            row.RevertUnsettledBatchState();
        }
    }

    /// <summary>
    /// One row's weight in the batch fraction (<see cref="WeightedOverall"/>, SPEC-011 I165): a row that will really be cut
    /// exactly weighs the <see cref="SmartCutCost"/> of the engine's own plan for it (<c>h·k + c</c>, copy-equivalent seconds,
    /// <see cref="BulkItemViewModel.ExactCutCost"/>), so the batch bar, the taskbar and the time left move during a head encode in
    /// proportion to what the head costs — the same function the engine splits the row's own fraction by. Every other row weighs
    /// its kept duration (seconds), the unit a stream copy costs in.
    /// </summary>
    internal static double RowWeight(BulkItemViewModel row) =>
        row.ExactCutCost is { } cost
            ? cost
            : row.KeptDuration is { } kept && kept.TotalSeconds > 0 ? kept.TotalSeconds : Math.Max(1d, row.SizeBefore);

    // ---- Plumbing ---------------------------------------------------------------------------

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _listedNow = Items.Select(i => i.Path).ToArray();

        // T-253: a row removed while a run waits leaves that run's scope (SPEC-011); a row added never joins it.
        if (_runScope is { } scope)
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                scope.RemoveAll(r => !Items.Contains(r));
            }
            else if (e.OldItems is { } removed)
            {
                foreach (var row in removed.OfType<BulkItemViewModel>())
                {
                    if (!Items.Contains(row))
                    {
                        scope.Remove(row);
                    }
                }
            }
        }

        RaiseRunState();
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BulkItemViewModel.KeyframesReady)
            or nameof(BulkItemViewModel.IsValidCut)
            or nameof(BulkItemViewModel.IsEnabled)
            or nameof(BulkItemViewModel.IsCheckedByUser)
            or nameof(BulkItemViewModel.RowState)
            or nameof(BulkItemViewModel.KeptDuration)
            or nameof(BulkItemViewModel.IsVerdictPending))   // T-253: an Exact head's question asked or answered
        {
            RaiseRunState();
        }
    }

    private void OnOperationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(OperationViewModel.IsRunning) or nameof(OperationViewModel.State))
        {
            RaiseRunState();
        }
    }

    private void RaiseRunState()
    {
        if (_suspendRunStateRefresh)
        {
            return;
        }

        // T-253: a waiting run re-checks its scope on every change (one signal at the END of a suspended block). The
        // completion runs its continuation asynchronously, posted to the context the run captured — never inline here.
        _settled?.TrySetResult();

        OnPropertyChanged(nameof(CanRunBatch));
        OnPropertyChanged(nameof(RunWaitsForScans));
        OnPropertyChanged(nameof(CanChangeRunOptions));
        OnPropertyChanged(nameof(CanChangeOverwrite));
        OnPropertyChanged(nameof(RunLabel));
        OnPropertyChanged(nameof(RunScopeSummary));   // T-134: same inputs as RunLabel
        OnPropertyChanged(nameof(RunScopeIsWarning));
        OnPropertyChanged(nameof(CanClear));
        OnPropertyChanged(nameof(CanChangeSelection));
        OnPropertyChanged(nameof(CanDeleteOriginals));
        OnPropertyChanged(nameof(DeleteOriginalsLabel));
        OnPropertyChanged(nameof(DeletableOriginalCount));
        DeleteOriginalsCommand.RaiseCanExecuteChanged();
        RunBatchCommand.RaiseCanExecuteChanged();
        ClearCommand.RaiseCanExecuteChanged();
        ApplyToAllCommand.RaiseCanExecuteChanged();
        SelectAllItemsCommand.RaiseCanExecuteChanged();
        SelectNoItemsCommand.RaiseCanExecuteChanged();

        // T-111: the profile Apply→all gate (CanApplyProfileToAll) ALSO depends on the checked-row set
        // (Items.Any(IsCheckedByUser)) and on Items membership, both of which change here (rows added/
        // removed, a row's IsEnabled toggled → OnItemsChanged/OnItemChanged → RaiseRunState). Re-raise it
        // directly so its button re-evaluates deterministically instead of only via the global requery.
        OnPropertyChanged(nameof(CanApplyProfileToAll));
        ApplyProfileToAllCommand.RaiseCanExecuteChanged();
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return System.IO.Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    private static string? SafeGetDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        }
        catch
        {
            return null;
        }
    }

    private static long SafeFileSize(string path)
    {
        try
        {
            var fi = new System.IO.FileInfo(path);
            return fi.Exists ? fi.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static IEnumerable<string>? AsPaths(object? parameter) => parameter switch
    {
        null => null,
        string s => new[] { s },
        IEnumerable<string> many => many,
        _ => null,
    };
}
