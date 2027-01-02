using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using VideoSplitJoiner.Core.Thumbnails;

namespace VideoSplitJoiner.App.ViewModels;

/// <summary>
/// The lifecycle state of one Bulk Cut row (D-004 / T-096). The pre-batch states
/// (<see cref="Loading"/>/<see cref="Ready"/>/<see cref="Invalid"/>/<see cref="NoOpTrim"/>/<see cref="LoadFailed"/>)
/// are computed from the probe + keyframe scan + the two handles; the batch states
/// (<see cref="Queued"/>→<see cref="Running"/>→<see cref="Done"/>/<see cref="Failed"/>/<see cref="Skipped"/>/<see cref="Cancelled"/>)
/// are driven from the T-095 progress + ledger fan-out.
/// </summary>
public enum RowState
{
    /// <summary>Probe done but the background keyframe scan has not finished yet.</summary>
    Loading,

    /// <summary>Keyframes ready, the cut is valid and non-trivial — eligible for the batch.</summary>
    Ready,

    /// <summary>Keyframes ready but the cut is degenerate (intro ≥ (outro ?? EOF) − MinKeptSpan / out of range).</summary>
    Invalid,

    /// <summary>The net result keeps the whole file (intro ≈ 0 and no outro / outro ≈ EOF) — auto-excluded.</summary>
    NoOpTrim,

    /// <summary>The source could not be probed — excluded from the batch.</summary>
    LoadFailed,

    /// <summary>Selected into a batch that is preparing to run.</summary>
    Queued,

    /// <summary>This row's trim is in flight.</summary>
    Running,

    /// <summary>Trimmed successfully.</summary>
    Done,

    /// <summary>The trim raised an error (the batch continued).</summary>
    Failed,

    /// <summary>Skipped without running (collision Skip, or a no-op trim).</summary>
    Skipped,

    /// <summary>This row was in flight when the batch was cancelled.</summary>
    Cancelled,
}

/// <summary>
/// One Bulk Cut row (D-004 / T-096): a single source video trimmed by KEEPING exactly the middle
/// segment <c>[intro-end → outro-start | EOF]</c>. Holds the Join-item shape (path / duration / size),
/// two <see cref="CutMarkerViewModel"/> handles (intro-end required, outro-start optional/from-end),
/// a per-file background keyframe scan (throttled through the tab VM's shared gate), the computed
/// validity/row-state, its own per-row <see cref="OperationViewModel"/>, and the two T-094 request
/// builders (<see cref="BuildRequest"/> / <see cref="BuildBulkTrimItem"/>).
///
/// <para>Deliberately WPF-free — only <see cref="ObservableObject"/> + Core/BCL types (the discipline
/// is kept by hand; there is no App-layer UI-free guard test).</para>
/// </summary>
public sealed class BulkItemViewModel : ObservableObject
{
    // Snap this close to 0 / EOF counts as "at the boundary" for the no-op / tail-warning checks.
    private static readonly TimeSpan BoundaryEpsilon = TimeSpan.FromMilliseconds(500);

    // A mean GOP at or beyond this is "coarse" - cuts can move noticeably (mirrors the Split screen).
    // T-120: the test is >= , not > . A file whose mean GOP is EXACTLY 4.0s is the very grid that makes
    // snapping surprising (5s and 6s both land on 4s), and the old strict > silently skipped warning it.
    private static readonly TimeSpan CoarseGopThreshold = TimeSpan.FromSeconds(4);

    // T-120: warn whenever a cut ACTUALLY moved more than this, regardless of the mean GOP - the mean
    // hides a locally-coarse stretch, and what surprises the user is the offset on THEIR cut. Matches
    // the planner's own rule (SplitPlan).
    private static readonly TimeSpan NoticeableSnapThreshold = TimeSpan.FromSeconds(0.5);

    private static readonly TimeSpan OneSecond = TimeSpan.FromSeconds(1);

    /// <summary>Width (px) of the per-row cut-point frame thumbnails (T-108) handed to the shared service.</summary>
    public const int ThumbnailWidth = 64;

    /// <summary>
    /// Default settle window before a handle move triggers a per-row frame grab (T-108). Deliberately
    /// slower than the scrub-hover debounce (<see cref="ThumbnailPreviewViewModel.DefaultDebounce"/> = 60ms):
    /// the cut settles, so a slower debounce coalesces a drag into a single grab.
    /// </summary>
    public static readonly TimeSpan DefaultThumbnailDebounce = TimeSpan.FromMilliseconds(200);

    private readonly IMediaProbe _probe;
    private readonly SemaphoreSlim _scanGate;

    // T-108: per-handle frame grabbers (debounce + latest-wins + cancel-prior), null when no thumbnail
    // service was injected (existing BulkItemViewModel tests construct rows without one → grabbers inert).
    private readonly HandleThumbnailGrabber? _introGrabber;
    private readonly HandleThumbnailGrabber? _outroGrabber;

    /// <summary>
    /// Awaitable completion of this row's most recent cut-point frame grabs (T-137). Exposed
    /// <c>internal</c> for tests via <c>InternalsVisibleTo</c>: the grab pipeline is deliberately
    /// fire-and-forget so a handle move never blocks the UI, which left tests with nothing to wait on
    /// but a wall-clock timeout - and a wall-clock wait loses when the machine is busy. Nothing in the
    /// production path reads this.
    /// </summary>
    internal Task InFlightGrabs => Task.WhenAll(
        _introGrabber?.InFlightGrab ?? Task.CompletedTask,
        _outroGrabber?.InFlightGrab ?? Task.CompletedTask);
    private string? _introThumbnailPath;
    private string? _outroThumbnailPath;

    private IReadOnlyList<TimeSpan> _keyframes = Array.Empty<TimeSpan>();
    private bool _isIndexingKeyframes = true;
    private bool _loadFailed;
    private string? _refusal; // T-346: why no cut of this file can be written; said in place of "can't read this file"
    private TimeSpan? _duration;
    private long _sizeBefore;
    private long? _sizeAfter;
    private CutMarkerViewModel? _outroStart;
    private bool _isEnabledByUser = true;

    // Batch phase, when active, overrides the computed base row-state. null ⇒ show the computed state.
    private RowState? _batchState;
    private double _progress;
    private UserFacingError? _error;
    private string? _ledgerOutputPath;
    private IReadOnlyList<string> _ledgerWarnings = Array.Empty<string>();

    private CancellationTokenSource? _scanCts;
    private Task? _currentScanTask;

    /// <summary>
    /// Create a row over a source path, sharing the tab VM's media probe + bounded scan gate.
    /// <paramref name="defaultIntro"/> (unwired in v1 — post-v1 <c>DefaultIntroSeconds</c> pre-seed)
    /// seeds the intro handle; both handles are created optimistically (<c>snapPending: true</c>) and
    /// resolved once the background scan lands.
    ///
    /// <para>T-108: <paramref name="thumbnails"/> is the tab VM's SHARED <see cref="IThumbnailService"/> —
    /// when non-null, the row grabs a small frame at the intro-end (and outro-start) cut point, debounced +
    /// latest-wins + cancel-prior (modelled on <see cref="ThumbnailPreviewViewModel"/>). <paramref name="thumbnailGate"/>
    /// bounds concurrent frame grabs across a large batch (a dedicated <see cref="SemaphoreSlim"/> mirroring
    /// the T-096 scan gate). <paramref name="thumbnailDebounce"/>/<paramref name="thumbnailDelay"/> are test
    /// seams (default = <see cref="DefaultThumbnailDebounce"/> over <see cref="Task.Delay(TimeSpan, CancellationToken)"/>).
    /// A null <paramref name="thumbnails"/> leaves the grabbers inert (existing tests keep compiling / stay
    /// grab-free).</para>
    /// </summary>
    public BulkItemViewModel(
        string path,
        IMediaProbe probe,
        SemaphoreSlim scanGate,
        TimeSpan? defaultIntro = null,
        IThumbnailService? thumbnails = null,
        SemaphoreSlim? thumbnailGate = null,
        TimeSpan? thumbnailDebounce = null,
        Func<TimeSpan, CancellationToken, Task>? thumbnailDelay = null,
        ReaderHold? readers = null)
    {
        Path = path ?? throw new ArgumentNullException(nameof(path));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _scanGate = scanGate ?? throw new ArgumentNullException(nameof(scanGate));

        FileName = System.IO.Path.GetFileName(path);
        if (string.IsNullOrEmpty(FileName))
        {
            FileName = path;
        }

        Operation = new OperationViewModel();
        _kindDelay = thumbnailDelay ?? ((wait, ct) => Task.Delay(wait, ct));

        IntroEnd = new CutMarkerViewModel(_probe, () => Keyframes, defaultIntro ?? TimeSpan.Zero, snapPending: true);
        IntroEnd.PropertyChanged += OnHandleChanged;

        if (thumbnails is not null)
        {
            var debounce = thumbnailDebounce is { } d && d > TimeSpan.Zero ? d : DefaultThumbnailDebounce;
            var delay = thumbnailDelay ?? ((wait, ct) => Task.Delay(wait, ct));
            readers ??= new ReaderHold();
            _introGrabber = new HandleThumbnailGrabber(
                thumbnails, thumbnailGate, ThumbnailWidth, debounce, delay, readers, p => IntroThumbnailPath = p);
            _outroGrabber = new HandleThumbnailGrabber(
                thumbnails, thumbnailGate, ThumbnailWidth, debounce, delay, readers, p => OutroThumbnailPath = p);
        }
    }

    // ---- Identity / shape -------------------------------------------------------------------

    /// <summary>Full path of the source file on disk (the dedup key is its normalized <see cref="System.IO.Path.GetFullPath"/>).</summary>
    public string Path { get; }

    /// <summary>Display filename shown in the row.</summary>
    public string FileName { get; }

    /// <summary>Probed duration (upper bound for both handles / outro-EOF fallback); null until probed.</summary>
    public TimeSpan? Duration
    {
        get => _duration;
        set
        {
            if (SetProperty(ref _duration, value))
            {
                RecomputeAll();
            }
        }
    }

    /// <summary>On-disk size before the trim (feeds the shrink estimate + progress-weight fallback).</summary>
    public long SizeBefore
    {
        get => _sizeBefore;
        set => SetProperty(ref _sizeBefore, value);
    }

    /// <summary>On-disk size of the written output, filled from the ledger; null until a Done result lands.</summary>
    public long? SizeAfter
    {
        get => _sizeAfter;
        private set => SetProperty(ref _sizeAfter, value);
    }

    // ---- Handles ----------------------------------------------------------------------------

    /// <summary>The required intro-end handle (start of the kept middle).</summary>
    public CutMarkerViewModel IntroEnd { get; }

    /// <summary>The optional outro-start handle (end of the kept middle); null ⇒ keep runs to EOF.</summary>
    public CutMarkerViewModel? OutroStart
    {
        get => _outroStart;
        private set
        {
            if (ReferenceEquals(_outroStart, value))
            {
                return;
            }

            if (_outroStart is not null)
            {
                _outroStart.PropertyChanged -= OnHandleChanged;
            }

            _outroStart = value;

            if (_outroStart is not null)
            {
                _outroStart.PropertyChanged += OnHandleChanged;
            }

            OnPropertyChanged();
            OnPropertyChanged(nameof(HasOutro));
        }
    }

    /// <summary>True when the optional outro-start handle exists.</summary>
    public bool HasOutro => OutroStart is not null;

    /// <summary>Add (or replace) the outro-start handle at <paramref name="requested"/> (time-from-start), optimistically snapped.</summary>
    public void AddOutro(TimeSpan requested)
    {
        var handle = new CutMarkerViewModel(_probe, () => Keyframes, requested, snapPending: true);

        // T-176: SetExactCut suppresses the note only on the handles that exist at the flip, so a handle added later
        // inherits it here — before the resolve, so a handle added to a scanning row is covered too. T-189: only when
        // Exact really cuts this row; a row whose source Exact cannot cut keeps the readout.
        handle.SuppressSnapNote = ExactCutApplies;
        if (KeyframesReady)
        {
            handle.ResolveSnap();
        }

        OutroStart = handle;
        RecomputeAll();

        // T-108: the resolve above runs BEFORE the OutroStart setter subscribes OnHandleChanged, so the
        // handle event won't fire the first grab — kick it explicitly (also covers a no-change re-snap).
        RequestOutroThumbnail();

        RefreshKeyframeKind(); // T-223: an outro can end the range before the joint, or bring the joint back when it is cleared
    }

    /// <summary>Drop the outro-start handle (keep now runs to EOF).</summary>
    public void ClearOutro()
    {
        OutroStart = null;
        RecomputeAll();

        // T-108: cancel any in-flight outro grab and drop its frame so the (now-hidden) outro chip clears.
        _outroGrabber?.Cancel();
        OutroThumbnailPath = null;

        RefreshKeyframeKind(); // T-223: see AddOutro
    }

    // ---- Cut-point frame thumbnails (T-108) -------------------------------------------------

    /// <summary>
    /// Temp jpg PATH of the frame at the intro-end cut point (or null while loading / if the grab failed).
    /// The view binds it through <c>PathToBitmapConverter</c> (OnLoad → the file isn't held open); null shows
    /// the muted placeholder chip. WPF-free (a plain string) — the grabber is pure Task/CancellationToken.
    /// </summary>
    public string? IntroThumbnailPath
    {
        get => _introThumbnailPath;
        private set => SetProperty(ref _introThumbnailPath, value);
    }

    /// <summary>
    /// Temp jpg PATH of the frame at the outro-start cut point (null while loading / if unavailable / when
    /// there is no outro). Cleared by <see cref="ClearOutro"/>; grabbed at the outro handle's effective cut time
    /// (<see cref="GrabTime"/>, T-174).
    /// </summary>
    public string? OutroThumbnailPath
    {
        get => _outroThumbnailPath;
        private set => SetProperty(ref _outroThumbnailPath, value);
    }

    /// <summary>
    /// The time the run will cut <paramref name="handle"/> at, or null while that time is still provisional
    /// (T-174, G-057 decision 1): no known duration yet, or a snapped cut with the snap still pending. An Exact cut
    /// Exact really makes is never provisional — it cuts where the user set it; a row whose source Exact cannot cut
    /// is cut at the snapped keyframe, as in Lossless (T-189). Agrees with <see cref="EffectiveIntroEnd"/> /
    /// <see cref="EffectiveOutroStart"/> whenever it is not null.
    /// </summary>
    private TimeSpan? GrabTime(CutMarkerViewModel handle) =>
        Duration is null ? null
        : ExactCutApplies ? handle.Requested
        : handle.IsSnapPending ? null
        : handle.Snapped;

    /// <summary>
    /// The ffmpeg SEEK OFFSET of <paramref name="handle"/>'s chip grab (T-196, SPEC-011 I61): <see cref="GrabTime"/> in ffmpeg's base. A
    /// requested time (Exact on a row Exact cuts) is already in it - it came from the player's position or a profile's offset from the
    /// start of the file - but a snapped time is a keyframe pts, and ffmpeg counts <c>-ss</c> from the format <c>start_time</c>, so it
    /// is converted with <see cref="ToSeekOffset"/> (zero conversion on an ordinary MP4; about 1.4 s on an MPEG-TS).
    /// </summary>
    private TimeSpan? GrabSeekTime(CutMarkerViewModel handle) =>
        GrabTime(handle) is { } time
            ? ThumbnailTimes.ClampBeforeEnd(ExactCutApplies ? time : ToSeekOffset(time), Duration)
            : null;

    /// <summary>
    /// A time of this row (a snapped keyframe) as an ffmpeg <c>-ss</c> offset for its file: <c>max(0, source time - StartTime)</c>
    /// over the start time its probe reported (<see cref="MediaInfo.ToSeekOffset"/>, SPEC-004 I47), the source time being the
    /// row's time plus <see cref="MediaInfo.TimelineStart"/> (T-302: on a .ts the two cancel, and the time is its own offset);
    /// the time itself until the row is probed.
    /// </summary>
    internal TimeSpan ToSeekOffset(TimeSpan time)
    {
        var offset = time + _timelineStart - _sourceStartTime;
        return offset > TimeSpan.Zero ? offset : TimeSpan.Zero;
    }

    /// <summary>Re-grab the intro-end frame at its effective cut time (debounced + latest-wins). No-op when inert or provisional.</summary>
    private void RequestIntroThumbnail()
    {
        if (GrabSeekTime(IntroEnd) is { } time)
        {
            _introGrabber?.Request(Path, time);
        }
    }

    /// <summary>Re-grab the outro-start frame at its effective cut time (debounced + latest-wins). No-op without an outro, or while provisional.</summary>
    private void RequestOutroThumbnail()
    {
        if (OutroStart is { } outro && GrabSeekTime(outro) is { } time)
        {
            _outroGrabber?.Request(Path, time);
        }
    }

    /// <summary>Grab both cut-point frames at their effective cut times (on keyframe-resolve, when Snapped becomes real).</summary>
    private void RequestAllThumbnails()
    {
        RequestIntroThumbnail();
        RequestOutroThumbnail();
    }

    // ---- Keyframes --------------------------------------------------------------------------

    /// <summary>Per-file keyframe times (sorted, distinct); empty until the background scan lands.</summary>
    public IReadOnlyList<TimeSpan> Keyframes
    {
        get => _keyframes;
        private set => SetProperty(ref _keyframes, value);
    }

    /// <summary>True while the background keyframe scan is queued or running.</summary>
    public bool IsIndexingKeyframes
    {
        get => _isIndexingKeyframes;
        private set
        {
            if (SetProperty(ref _isIndexingKeyframes, value))
            {
                OnPropertyChanged(nameof(KeyframesReady));
            }
        }
    }

    /// <summary>True once the file is probed AND its background keyframe scan has finished.</summary>
    public bool KeyframesReady => Duration is not null && !IsIndexingKeyframes;

    /// <summary>
    /// A row can take a cut once its duration is known; its keyframe snap may follow later (D-005 / T-173). The one
    /// eligibility rule the three copy paths share — profile apply, ⧉ apply-to-all and the set-at-playhead fan-out.
    /// A load-failed row never gets a duration, so it never qualifies.
    /// </summary>
    internal bool CanTakeCut => Duration is not null;

    /// <summary>
    /// No keyframe snap and no precision can make the requested cut valid: both ends are handles and the requested
    /// outro sits at or before the intro (T-173). Nearest-keyframe snapping never reorders two times (exact ties go
    /// to the earlier keyframe), an identity snap moves nothing, and under Exact cut the cut is the request — so this
    /// verdict survives the scan, a failed scan and a precision flip. A no-outro row is never hopeless: its upper
    /// bound, <see cref="Duration"/>, does not snap while its intro does.
    /// </summary>
    internal bool IsCutHopelessBeforeSnap => OutroStart is { } outro && outro.Requested <= IntroEnd.Requested;

    // ---- Run's scope (T-253, SPEC-011) --------------------------------------------------------

    /// <summary>
    /// T-253: this row's verdict can still change without an edit — it has not <b>settled</b>. A row settles when it is
    /// <see cref="KeyframesReady"/> (probe and keyframe scan over, a failed scan included) <b>and</b> no keyframe-kind question
    /// about its Exact head is in flight (T-223: the answer can switch it to its snapped cut). A load-failed row is never
    /// pending: nothing will ever land for it, and a run waiting on it would wait forever.
    /// <para>Raised only when whether a question is in flight changes (<see cref="PublishKindInFlight"/>); a change of
    /// <see cref="KeyframesReady"/> already reaches the list through its own raise.</para>
    /// </summary>
    internal bool IsVerdictPending => !_loadFailed && (!KeyframesReady || _kindAskedFor is not null);

    /// <summary>T-253: the row has a cut set — an intro past the start, or an outro.</summary>
    internal bool HasCutSet => IntroEnd.Requested > TimeSpan.Zero || HasOutro;

    /// <summary>
    /// T-253: whether a Run pressed now would take this row (SPEC-011 I37). A settled row is in when it is enabled and valid;
    /// a pending row (<see cref="IsVerdictPending"/>) is judged on the user's intent instead, since its eligibility is not
    /// known yet: ticked, not binned, with a cut set, and not hopeless before its snap. Read, never raised.
    /// </summary>
    internal bool IsInRunScope => IsVerdictPending
        ? _isEnabledByUser && !_originalDeleted && HasCutSet && !IsCutHopelessBeforeSnap
        : IsEnabled && IsValidCut;

    // T-253: whether a keyframe-kind question was in flight at the last IsVerdictPending raise, so that property is raised
    // on a net change only. Checked at the END of RefreshKeyframeKind and of AskKeyframeKindAsync, never inside
    // CancelKindQuery: that clears the question moments before RefreshKeyframeKind asks the next one.
    private bool _publishedKindInFlight;

    private void PublishKindInFlight()
    {
        var inFlight = _kindAskedFor is not null;
        if (inFlight == _publishedKindInFlight)
        {
            return;
        }

        _publishedKindInFlight = inFlight;
        OnPropertyChanged(nameof(IsVerdictPending));
    }

    // ---- Computed cut state -----------------------------------------------------------------

    private TimeSpan IntroEndSnapped => IntroEnd.Snapped;

    /// <summary>
    /// The intro-end the BATCH will actually cut at — <c>Snapped</c> on the lossless path, <c>Requested</c>
    /// under Exact cut (T-127 review finding #1). Eligibility (<see cref="IsValidCut"/>,
    /// <see cref="IsNoOpTrim"/>, <see cref="KeptDuration"/>) must be computed from this, not from the
    /// snapped value: <see cref="BuildBulkTrimItem"/> hands the engine <c>IntroEnd.Requested</c>, so on a
    /// coarse GOP an Exact-mode row whose request snaps back to 0 would otherwise be judged a no-op and
    /// excluded — and, since T-127, told "nothing to trim yet" for a trim Exact mode performs correctly.
    /// T-189: <c>Requested</c> only when Exact really cuts this row (<see cref="ExactCutApplies"/>); a row whose
    /// source Exact cannot cut falls back to the lossless cut, which lands on <c>Snapped</c>.
    /// </summary>
    private TimeSpan EffectiveIntroEnd => ExactCutApplies ? IntroEnd.Requested : IntroEnd.Snapped;

    /// <summary>The outro-start the batch will actually cut at — see <see cref="EffectiveIntroEnd"/>.</summary>
    private TimeSpan? EffectiveOutroStart =>
        HasOutro ? (ExactCutApplies ? OutroStart!.Requested : OutroStart!.Snapped) : (TimeSpan?)null;

    private TimeSpan? OutroStartSnapped => HasOutro ? OutroStart!.Snapped : (TimeSpan?)null;

    /// <summary>Kept-middle length <c>(OutroStartSnapped ?? Duration) − IntroEndSnapped</c>; null until keyframes ready.</summary>
    public TimeSpan? KeptDuration =>
        KeyframesReady && Duration is { } d ? (EffectiveOutroStart ?? d) - EffectiveIntroEnd : null;

    /// <summary>
    /// T-191 (SPEC-011 I165): what the engine's Exact cut of this row costs, in copy-equivalent seconds — the
    /// <see cref="SmartCutCost.Total"/> (<c>h·k + c</c>) of <see cref="SmartCutPlanner.Plan"/> for the cut this row hands the
    /// engine (<c>IntroEnd.Requested</c> to <c>OutroStart.Requested</c>, or to the end of the file) over this row's own keyframes, so
    /// <c>h</c> and <c>c</c> come from the planner itself, including its 10 ms on-keyframe tolerance (a request within it is a
    /// <c>PureCopy</c>, <c>h</c> = 0; a range with no keyframe inside it is a <c>FullReencode</c>). Null when the row is not cut
    /// exactly (Exact off, or <see cref="ExactCutApplies"/> false: the row's kept duration is its weight then), before the keyframes
    /// are ready, or for a range the planner refuses.
    /// </summary>
    internal double? ExactCutCost
    {
        get
        {
            if (!ExactCutApplies || !KeyframesReady || Duration is not { } duration)
            {
                return null;
            }

            try
            {
                var plan = SmartCutPlanner.Plan(IntroEnd.Requested, HasOutro ? OutroStart!.Requested : null, Keyframes);
                var cost = SmartCutCost.Of(plan, duration).Total;
                return cost > 0 ? cost : null;
            }
            catch (ArgumentException)
            {
                return null; // a hopeless range (the row is not valid, so it is not in the batch anyway)
            }
        }
    }

    /// <summary>Minimum meaningful kept span — <c>max(1s, 1 GOP)</c> (D-004 open-decision 4).</summary>
    public TimeSpan MinKeptSpan
    {
        get
        {
            var gop = _probe.AverageGop(Keyframes);
            return gop > OneSecond ? gop : OneSecond;
        }
    }

    /// <summary>True when the cut is valid + in-range and the kept span exceeds <see cref="MinKeptSpan"/> — gates the run.</summary>
    public bool IsValidCut
    {
        get
        {
            if (!KeyframesReady || Duration is not { } d)
            {
                return false;
            }

            var upper = EffectiveOutroStart ?? d;
            return EffectiveIntroEnd >= TimeSpan.Zero
                && upper <= d
                && EffectiveIntroEnd < upper - MinKeptSpan;
        }
    }

    /// <summary>True when the net result keeps the whole file (intro at its start AND no outro / outro ≈ EOF) — auto-excluded.</summary>
    public bool IsNoOpTrim
    {
        get
        {
            if (!KeyframesReady || Duration is not { } d)
            {
                return false;
            }

            var introAtStart = IsAtFileStart(EffectiveIntroEnd);
            var outroAtEof = HasOutro && d - EffectiveOutroStart!.Value <= BoundaryEpsilon;
            return introAtStart && (!HasOutro || outroAtEof);
        }
    }

    /// <summary>
    /// Whether a cut at <paramref name="time"/> is a cut at the start of the file: within <see cref="BoundaryEpsilon"/> of 0, or at
    /// or before the first keyframe, which the run's plan takes as the start (<see cref="SplitPlanner.SnapsToFileStart"/>, T-241:
    /// a picture that starts after its sound has its first keyframe there). Exact takes a request within its on-keyframe
    /// tolerance as on that keyframe and hands the row to the lossless cut, hence the subtraction on a row Exact cuts; a
    /// snapped time is a keyframe itself and takes none.
    /// </summary>
    private bool IsAtFileStart(TimeSpan time) =>
        time <= BoundaryEpsilon
        || SplitPlanner.SnapsToFileStart(ExactCutApplies ? time - SmartCutPlanner.OnKeyframeTolerance : time, Keyframes);

    /// <summary>The row's lifecycle state (batch phase when running/finished, else the computed pre-batch state).</summary>
    public RowState RowState => _batchState ?? ComputeBaseRowState();

    private RowState ComputeBaseRowState()
    {
        if (_loadFailed)
        {
            return RowState.LoadFailed;
        }

        if (!KeyframesReady)
        {
            return RowState.Loading;
        }

        if (IsNoOpTrim)
        {
            return RowState.NoOpTrim;
        }

        return IsValidCut ? RowState.Ready : RowState.Invalid;
    }

    /// <summary>
    /// T-125: under EXACT cutting the cut lands on the requested time, so the row must stop advertising
    /// a keyframe offset that will not happen. Propagated from the tab's precision choice. T-189: only on a row Exact
    /// really cuts (<see cref="ExactCutApplies"/>) — a row whose source Exact cannot cut keeps its readout.
    /// </summary>
    public void SetExactCut(bool exact)
    {
        if (_exactCut == exact)
        {
            return;
        }

        ApplyPrecisionRule(() => _exactCut = exact);
        RefreshKeyframeKind();
    }

    /// <summary>
    /// T-189 (G-059): record whether Exact can cut this row's source, from the SAME gate the engine falls back on —
    /// <see cref="SmartCutArgsBuilder.TryResolveEncoders"/> on the row's probed <see cref="MediaInfo"/> — so the row and
    /// the run never disagree. Called by the tab when the row's probe succeeds, before its duration is set; a row whose
    /// probe failed never reaches it. Re-evaluates the row exactly as a precision flip does.
    /// </summary>
    internal void SetSourceMedia(MediaInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);

        // The row's output keeps its source's extension, so the source's name stands for both (the engine checks each).
        var reason = SmartCutArgsBuilder.TryResolveEncoders(info, out _, out _, out var why, Path, Path)
            ? null
            : why ?? "this video cannot be cut frame-exactly";

        // T-345: whether a cut that re-encodes is refused for this source depends on where the intro is, so only the fact is kept here.
        _manyVideoTracks = SmartCutArgsBuilder.HasManyVideoTracks(info);
        _matroskaSource = info.Container.Contains("matroska", StringComparison.OrdinalIgnoreCase) ? info : null;
        _matroskaReasons.Clear(); // T-352: a re-probe may be of another file under the same name

        // T-196: the start time belongs to the file, not to the Exact verdict: a re-probe that changes it (the file was replaced) moves
        // every chip's seek offset, even when the verdict is the same.
        var startChanged = _sourceKnown && info.StartTime != _sourceStartTime;
        _sourceStartTime = info.StartTime;
        _timelineStart = info.TimelineStart;
        if (_sourceKnown && string.Equals(reason, _exactUnavailableReason, StringComparison.Ordinal))
        {
            if (startChanged)
            {
                RequestAllThumbnails();
            }

            return;
        }

        _sourceKnown = true;
        _isH264 = info.HasVideo
            && (string.Equals(info.VideoStreams[0].CodecName, "h264", StringComparison.OrdinalIgnoreCase)
                || string.Equals(info.VideoStreams[0].CodecName, "avc1", StringComparison.OrdinalIgnoreCase));
        ApplyPrecisionRule(() => _exactUnavailableReason = reason);
    }

    /// <summary>
    /// T-223 (G-059): keep <see cref="KeyframeKindReason"/> true to the row's current intro, from the SAME question the engine
    /// falls back on (<see cref="IVideoFrameProbe.IsIdrKeyframeAsync"/> about the keyframe the head ends on), so the row says
    /// before Run what the run would say. Called whenever one of its inputs changes: Exact switched, the keyframes landed, a
    /// handle moved. The probe is asked once per keyframe (the answer is kept), latest-wins, off the UI thread's critical path;
    /// until it answers the row reads as before, like a row whose probe has not said yet.
    /// <para>T-253: every exit says whether a question is now in flight (<see cref="IsVerdictPending"/>, on a net change).</para>
    /// </summary>
    private void RefreshKeyframeKind()
    {
        try
        {
            RefreshKeyframeKindCore();
        }
        finally
        {
            PublishKindInFlight();
        }
    }

    private void RefreshKeyframeKindCore()
    {
        if (!_exactCut
            || _exactUnavailableReason is not null
            || !KeyframesReady)
        {
            CancelKindQuery();
            SetKeyframeKindReason(null);
            return;
        }

        var end = HasOutro ? OutroStart!.Requested : (TimeSpan?)null;
        SmartCutPlan plan;
        try
        {
            plan = SmartCutPlanner.Plan(IntroEnd.Requested, end, Keyframes);
        }
        catch (ArgumentException)
        {
            // A crossed range (the outro at or before the intro) is hopeless before any snap or precision (IsCutHopelessBeforeSnap):
            // nothing to cut, so nothing to ask. A drag past the other handle passes through here on every move.
            CancelKindQuery();
            SetKeyframeKindReason(null);
            return;
        }

        // T-345: the engine refuses every cut that re-encodes a source with two video tracks, with no question to the probe.
        if (_manyVideoTracks && plan.HasReencode)
        {
            CancelKindQuery();
            SetKeyframeKindReason(SmartCutArgsBuilder.ManyVideoTracksReason);
            return;
        }

        // T-352: a Matroska file is also asked about its seek index and its next GOP, whatever its codec and for an end trim
        // too: the engine's own checks, so the row says before Run what the run would say.
        if (_matroskaSource is { } matroska && _probe is IVideoFrameProbe matroskaFrames && _probe is ISeekLandingProbe landing)
        {
            RefreshMatroskaReason(landing, matroskaFrames, matroska, plan);
            return;
        }

        if (!_isH264
            || _probe is not IVideoFrameProbe frames
            || plan.Strategy != SmartCutStrategy.HeadReencode
            || plan.HeadEnd is not { } headEnd)
        {
            CancelKindQuery(); // a start on a keyframe, or none ahead: no joint, nothing to ask
            SetKeyframeKindReason(null);
            return;
        }

        if (_idrByHeadEnd.TryGetValue(headEnd, out var known))
        {
            SetKeyframeKindReason(known ? null : SmartCutEngine.NotAnIdrKeyframeReason);
            return;
        }

        if (_kindUnknownFor == headEnd)
        {
            // The probe could not say about this keyframe, which is the engine's "not provably an IDR": the reason stands until the
            // intro moves to another keyframe (and back), so a transient failure is asked again then and is not kept for good.
            SetKeyframeKindReason(SmartCutEngine.NotAnIdrKeyframeReason);
            return;
        }

        if (_kindAskedFor == headEnd)
        {
            return; // the answer for this keyframe is on its way
        }

        _kindUnknownFor = null;

        CancelKindQuery();
        var cts = _kindCts = new CancellationTokenSource();
        _kindAskedFor = headEnd;
        _ = AskKeyframeKindAsync(frames, headEnd, cts);
    }

    private async Task AskKeyframeKindAsync(IVideoFrameProbe frames, TimeSpan headEnd, CancellationTokenSource cts)
    {
        try
        {
            bool? idr;
            try
            {
                idr = await frames.IsIdrKeyframeAsync(Path, headEnd + _timelineStart, cts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                idr = null; // a probe that throws cannot say: the engine falls back on that too
            }

            if (!ReferenceEquals(_kindCts, cts))
            {
                return; // superseded by a newer keyframe, a precision flip or a removal
            }

            _kindAskedFor = null;
            if (idr is { } answer)
            {
                _idrByHeadEnd[headEnd] = answer;
            }
            else
            {
                _kindUnknownFor = headEnd; // not cached for good: see RefreshKeyframeKind
            }

            RefreshKeyframeKind();
        }
        finally
        {
            // T-253: an answer of "it is an IDR" changes no visible property (SetKeyframeKindReason returns early on the
            // same reason), so this net-change raise is the only signal a run waiting for this row gets (SPEC-011).
            PublishKindInFlight();
        }
    }

    /// <summary>
    /// T-352: the Matroska row's question, <see cref="SmartCutEngine.MatroskaFallbackReasonAsync"/>, latest-wins like the
    /// keyframe one and debounced like a cut-point picture, so a drag asks once it rests. An answer is kept per cut.
    /// </summary>
    private void RefreshMatroskaReason(ISeekLandingProbe landing, IVideoFrameProbe frames, MediaInfo info, SmartCutPlan plan)
    {
        var key = (
            plan.Strategy,
            plan.Start, // the frame snap the run makes depends on the exact start
            plan.HeadEnd,
            plan.End is { } e ? Keyframes.FirstOrDefault(k => k >= e) : (TimeSpan?)null,
            plan.End is { } end && !SmartCutPlanner.IsOnKeyframe(end, Keyframes) && !(Duration is { } length && end >= length));

        if (_matroskaReasons.TryGetValue(key, out var known))
        {
            CancelKindQuery();
            SetKeyframeKindReason(known);
            return;
        }

        if (_matroskaAskedFor == key)
        {
            return; // the answer for this cut is on its way
        }

        CancelKindQuery();
        var cts = _kindCts = new CancellationTokenSource();
        _matroskaAskedFor = key;
        _kindAskedFor = plan.Start; // in flight (IsVerdictPending)
        _ = AskMatroskaReasonAsync(landing, frames, info, plan, key, cts);
    }

    private async Task AskMatroskaReasonAsync(
        ISeekLandingProbe landing,
        IVideoFrameProbe frames,
        MediaInfo info,
        SmartCutPlan plan,
        (SmartCutStrategy, TimeSpan, TimeSpan?, TimeSpan?, bool) key,
        CancellationTokenSource cts)
    {
        try
        {
            string? reason;
            try
            {
                await _kindDelay(KindDebounce, cts.Token).ConfigureAwait(true);
                reason = await SmartCutEngine.MatroskaFallbackReasonAsync(
                    landing, frames, Path, info, Keyframes, plan.Start, plan.End, cts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                reason = SmartCutEngine.SeekIndexReason; // a probe that throws cannot say: the engine falls back on that too
            }

            if (!ReferenceEquals(_kindCts, cts))
            {
                return; // superseded by a newer cut, a precision flip or a removal
            }

            _kindAskedFor = null;
            _matroskaAskedFor = null;
            _matroskaReasons[key] = reason;
            RefreshKeyframeKind();
        }
        finally
        {
            PublishKindInFlight();
        }
    }

    private void CancelKindQuery()
    {
        _kindCts?.Cancel();
        _kindCts = null;
        _kindAskedFor = null;
        _matroskaAskedFor = null;
        _kindUnknownFor = null;
    }

    private void SetKeyframeKindReason(string? reason)
    {
        if (string.Equals(reason, _keyframeKindReason, StringComparison.Ordinal))
        {
            return;
        }

        ApplyPrecisionRule(() => _keyframeKindReason = reason);
    }

    /// <summary>
    /// Change one input of the "does Exact really cut this row?" rule, then follow it everywhere the rule is read: the
    /// handles' snap readout, the derived eligibility set, and each handle's chip.
    /// </summary>
    private void ApplyPrecisionRule(Action change)
    {
        // T-174: the chip shows the cut the run will make, so the flip follows each handle's grab time. Compared
        // before and after rather than tested as Snapped != Requested: a snap-pending handle has Snapped ==
        // Requested (an identity snap), yet its grab time goes from provisional to known when Exact is switched on.
        var introBefore = GrabTime(IntroEnd);
        var outroBefore = OutroStart is { } outroHandle ? GrabTime(outroHandle) : null;

        change();

        var suppress = ExactCutApplies;
        IntroEnd.SuppressSnapNote = suppress;
        if (OutroStart is { } outro)
        {
            outro.SuppressSnapNote = suppress;
        }

        // Review finding #1: the precision flip changes which cut point eligibility is measured against
        // (EffectiveIntroEnd), so it must recompute the whole derived set — not just the warning text.
        RecomputeAll();

        FollowGrabTime(IntroEnd, introBefore, _introGrabber, () => IntroThumbnailPath = null, RequestIntroThumbnail);
        if (OutroStart is { } outroAfter)
        {
            FollowGrabTime(outroAfter, outroBefore, _outroGrabber, () => OutroThumbnailPath = null, RequestOutroThumbnail);
        }
    }

    /// <summary>
    /// T-174: after a precision flip, request <paramref name="handle"/>'s frame when its grab time became known or
    /// moved; when it became provisional, cancel the grab and clear the chip back to the placeholder — exactly what
    /// <see cref="ClearOutro"/> does — rather than keep showing a frame the run will not cut at.
    /// </summary>
    private void FollowGrabTime(
        CutMarkerViewModel handle, TimeSpan? before, HandleThumbnailGrabber? grabber, Action clearPath, Action request)
    {
        var after = GrabTime(handle);
        if (after is null)
        {
            if (before is not null)
            {
                grabber?.Cancel();
                clearPath();
            }
        }
        else if (after != before)
        {
            request();
        }
    }

    private bool _exactCut;

    // T-189: why Exact cannot cut this row's source (null = it can, or the probe has not said yet), and whether the
    // probe has said.
    private string? _exactUnavailableReason;
    private bool _sourceKnown;

    // T-223: why Exact cannot cut this row AT ITS CURRENT INTRO - the keyframe its head would end on is not an IDR picture (an
    // open-GOP H.264 file; the engine falls back on the same question). Unlike _exactUnavailableReason it depends on the cut
    // point, so it follows the intro and is asked of the probe only when the keyframe the head ends on changes.
    // T-345: the same for a source with two video tracks, refused only where the cut would re-encode (no probe question).
    private string? _keyframeKindReason;
    private bool _isH264;
    private bool _manyVideoTracks;

    /// <summary>How long a Matroska row's cut rests before its checks are asked (T-352): each is a few ffprobe reads.</summary>
    private static readonly TimeSpan KindDebounce = TimeSpan.FromMilliseconds(150);

    private readonly Func<TimeSpan, CancellationToken, Task> _kindDelay;

    // T-352: the probed source, kept only for a Matroska file, and what its checks answered.
    private MediaInfo? _matroskaSource;
    private (SmartCutStrategy, TimeSpan, TimeSpan?, TimeSpan?, bool)? _matroskaAskedFor;
    private readonly Dictionary<(SmartCutStrategy, TimeSpan, TimeSpan?, TimeSpan?, bool), string?> _matroskaReasons = new();

    // T-196: the format start time its probe reported (about 1.4 s on an MPEG-TS, zero on an ordinary MP4); the chip's seek offset is
    // a keyframe time minus it. Zero until the row is probed (SetSourceMedia).
    private TimeSpan _sourceStartTime;

    // T-302: MediaInfo.TimelineStart, what the row's times are counted from (zero for every file but a .ts or .mpg).
    private TimeSpan _timelineStart;
    private TimeSpan? _kindAskedFor;
    private TimeSpan? _kindUnknownFor;
    private CancellationTokenSource? _kindCts;
    private readonly Dictionary<TimeSpan, bool> _idrByHeadEnd = new();

    /// <summary>
    /// T-189: why Exact cannot cut this row's source, in the words the run's warning uses
    /// (<see cref="SmartCutArgsBuilder.TryResolveEncoders"/>'s reason) — or null when it can, or before the probe.
    /// </summary>
    internal string? ExactUnavailableReason => _exactUnavailableReason;

    /// <summary>
    /// T-189 (G-059): THE per-row predicate every Exact-gated read uses — Exact is on AND Exact can cut this row. When
    /// false the row behaves exactly as in Lossless: snap readout shown, cut and chip at <c>Snapped</c> (provisional
    /// while the snap is pending), eligibility from <c>Snapped</c>, and the T-120 "cut moved" note.
    /// </summary>
    internal bool ExactCutApplies => _exactCut && _exactUnavailableReason is null && _keyframeKindReason is null;

    /// <summary>
    /// T-223: why Exact cannot cut this row at its current intro - the keyframe the head would end on is not an IDR (see the field) -
    /// or, T-345, the source has two video tracks and the cut would re-encode; null when it can, when the answer has not come yet,
    /// or when the row's source is not H.264 or its probe cannot say (the IDR question only).
    /// </summary>
    internal string? KeyframeKindReason => _keyframeKindReason;

    /// <summary>
    /// T-189: the before-Run statement of an Exact row whose source Exact cannot cut, in the run's own words
    /// (<see cref="BulkTrimEngine"/> writes the same sentence as the row warning when it falls back); null otherwise.
    /// </summary>
    private string? ExactFallbackNote =>
        _exactCut && (_exactUnavailableReason ?? _keyframeKindReason) is { } reason
            ? $"{BulkTrimEngine.ExactFallbackPrefix} ({reason}) - cut snapped to the nearest keyframe"
            : null;

    /// <summary>Largest absolute snap offset across this row's handles (T-120) — how far the cut really moved.</summary>
    private TimeSpan MaxSnapOffset()
    {
        var intro = IntroEnd.Delta.Duration();
        var outro = HasOutro ? OutroStart!.Delta.Duration() : TimeSpan.Zero;
        return intro >= outro ? intro : outro;
    }

    /// <summary>Non-fatal notes: coarse-GOP, "nothing trimmed from the tail", "very short keep", folded with ledger warnings.</summary>
    public string? Warning
    {
        get
        {
            var notes = new List<string>();

            // T-189: an Exact row whose source Exact cannot cut says so BEFORE Run, in the run's own words — it depends on
            // the source alone, so it shows while the keyframes are still scanning too.
            var fallbackNote = ExactFallbackNote;
            if (fallbackNote is not null)
            {
                notes.Add(fallbackNote);
            }

            if (KeyframesReady && Duration is { } d)
            {
                var gop = _probe.AverageGop(Keyframes);
                if (gop >= CoarseGopThreshold)
                {
                    notes.Add(string.Create(CultureInfo.InvariantCulture, $"coarse keyframes — cuts may move ~{gop.TotalSeconds:0.0}s"));
                }

                // T-120: report the snap that actually happened on THIS row, even on a fine mean grid. Zero only where
                // Exact really cuts the row (T-189): a fall-back row's snap is real.
                var worstSnap = ExactCutApplies ? TimeSpan.Zero : MaxSnapOffset();
                if (worstSnap >= NoticeableSnapThreshold)
                {
                    notes.Add(string.Create(CultureInfo.InvariantCulture, $"cut moved {worstSnap.TotalSeconds:0.0}s to the nearest keyframe"));
                }

                if (HasOutro && d - OutroStartSnapped!.Value <= BoundaryEpsilon && IntroEndSnapped > BoundaryEpsilon && !IsNoOpTrim)
                {
                    notes.Add("nothing trimmed from the tail");
                }

                if (KeptDuration is { } kept && kept > BoundaryEpsilon && kept < MinKeptSpan)
                {
                    notes.Add(string.Create(CultureInfo.InvariantCulture, $"very short keep (~{kept.TotalSeconds:0.0}s)"));
                }
            }

            // T-189: the engine writes the same sentence into the ledger when the row falls back. RunWarnings keeps it
            // (the auto-clear summary reads it, SPEC-011 I161); only this text de-duplicates, so the reason shows once.
            notes.AddRange(fallbackNote is null
                ? _ledgerWarnings
                : _ledgerWarnings.Where(w => !string.Equals(w, fallbackNote, StringComparison.Ordinal)));

            return notes.Count == 0 ? null : string.Join("; ", notes);
        }
    }

    /// <summary>
    /// The user's raw checkbox intent — what the row checkbox binds to (T-127). Independent of whether the
    /// row is currently ELIGIBLE: a freshly imported row is a no-op trim and therefore excluded, but the
    /// user's intent to include it is still <c>true</c>, so it starts ticked and stays ticked until they
    /// untick it. Used by apply-to-all targeting (SPEC-011 I56) and as one half of <see cref="IsEnabled"/>.
    /// </summary>
    /// <remarks>
    /// Before T-127 the checkbox bound to <see cref="IsEnabled"/>, which conflated intent with eligibility:
    /// the getter answered false for every freshly imported row while the backing intent field was already
    /// true, so a click wrote true over true, the setter's <c>!=</c> guard short-circuited, and no
    /// <c>PropertyChanged</c> was raised. The gesture was dead, and because nothing pushed the getter back
    /// to the target the box could sit rendering ticked while the row was excluded. Clicking twice wrote
    /// false and silently poisoned the row: it then stayed excluded even after a real cut was set, and
    /// apply-to-all skipped it. Intent is now its own property, and it always notifies.
    /// </remarks>
    public bool IsCheckedByUser
    {
        get => _isEnabledByUser;
        set
        {
            if (_isEnabledByUser != value)
            {
                _isEnabledByUser = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsEnabled));
                OnPropertyChanged(nameof(ExclusionReason));
                OnPropertyChanged(nameof(IsExcludedDespiteBeingChecked));
            }
        }
    }

    /// <summary>
    /// Whether this row will actually be run: the user wants it AND the app judges it usable. Read-only —
    /// the batch and, for a settled row, Run's scope (<see cref="IsInRunScope"/>) filter on this; the user toggles
    /// <see cref="IsCheckedByUser"/>.
    /// </summary>
    public bool IsEnabled => _isEnabledByUser && !IsAutoDisabled;

    // Auto-disabled once the row is known-ineligible (Loading is NOT auto-disabled — a run pressed while it scans waits for it, T-253).
    private bool IsAutoDisabled => _originalDeleted || _loadFailed || (KeyframesReady && (IsNoOpTrim || !IsValidCut));

    /// <summary>
    /// True when the user has ticked this row but the app is still excluding it — the state that used to be
    /// invisible. The UI shows <see cref="ExclusionReason"/> for these rows so "ticked but not counted" is
    /// never silent.
    /// </summary>
    public bool IsExcludedDespiteBeingChecked => _isEnabledByUser && IsAutoDisabled;

    /// <summary>
    /// Why a ticked row is nonetheless excluded, or null when it is not excluded. Phrased as a state, not an
    /// error — "nothing to trim yet" is the normal condition of a row you just imported.
    /// </summary>
    public string? ExclusionReason
    {
        get
        {
            if (!_isEnabledByUser || !IsAutoDisabled)
            {
                return null;
            }

            if (_loadFailed)
            {
                return _refusal ?? "can't read this file";
            }

            // A row that is still scanning is not excluded at all — IsAutoDisabled is false while
            // KeyframesReady is false, so the !IsAutoDisabled guard above has already returned null.

            if (IsNoOpTrim)
            {
                return "nothing to trim yet — set an intro or outro";
            }

            // IsValidCut fails for two materially different reasons and they need different sentences
            // (review finding #2): a handle genuinely outside the file, versus handles that are both
            // inside it but too close together to keep anything.
            if (Duration is { } dur)
            {
                var upper = EffectiveOutroStart ?? dur;
                if (EffectiveIntroEnd >= TimeSpan.Zero && upper <= dur)
                {
                    return string.Create(CultureInfo.InvariantCulture,
                        $"intro and outro are too close — keep at least {MinKeptSpan.TotalSeconds:0.0}s");
                }
            }

            return "cut is outside the video";
        }
    }

    /// <summary>Per-row progress fraction 0..1 (forwarded from the batch progress fan-out).</summary>
    public double Progress
    {
        get => _progress;
        private set => SetProperty(ref _progress, Math.Clamp(value, 0d, 1d));
    }

    /// <summary>The per-row friendly error for a Failed row (from the ledger); null otherwise.</summary>
    public UserFacingError? Error
    {
        get => _error;
        private set => SetProperty(ref _error, value);
    }

    /// <summary>Deterministic base output path <c>&lt;dir&gt;/&lt;name&gt;_trimmed&lt;ext&gt;</c>, or the collision-resolved written path once a Done result lands.</summary>
    public string OutputPath => _ledgerOutputPath ?? ComputeBaseOutputPath();

    /// <summary>Its own per-row progress/state/error operation (the aggregate op owns the real batch cancel).</summary>
    public OperationViewModel Operation { get; }

    // ---- Requests (T-094) -------------------------------------------------------------------

    /// <summary>
    /// Build the single-kept-segment <see cref="SplitRequest"/> for this row via T-094
    /// (<see cref="KeptSegmentSelector.ResolveKeptIndex"/> + <see cref="KeptSegmentSelector.BuildKeptMiddleRequest"/>) —
    /// the same path the engine's request builder funnels through. Powers the preview + validity cross-check.
    /// </summary>
    public SplitRequest BuildRequest(bool overwrite = false)
    {
        if (Duration is not { } d)
        {
            throw new InvalidOperationException("Cannot build a request before the file is probed.");
        }

        var outro = HasOutro ? OutroStart!.Requested : (TimeSpan?)null;
        var idx = KeptSegmentSelector.ResolveKeptIndex(
            d, Keyframes, _probe.SnapToNearestKeyframe, _probe.AverageGop(Keyframes), IntroEnd.Requested, outro);
        return KeptSegmentSelector.BuildKeptMiddleRequest(
            Path, IntroEnd.Requested + _timelineStart, outro + _timelineStart, idx, overwrite);
    }

    /// <summary>Build the T-095 batch input for this row (correlates back through <c>Tag = this</c>).</summary>
    public BulkTrimItem BuildBulkTrimItem() =>
        new(
            Path,
            IntroEnd.Requested + _timelineStart,   // T-302: the engine takes source timestamps
            HasOutro ? OutroStart!.Requested + _timelineStart : null,
            ComputeBaseOutputPath(),
            Tag: this);

    // ---- Background keyframe scan (throttled — §3) ------------------------------------------

    /// <summary>
    /// Start (or restart) this row's background keyframe scan under the shared bounded gate, modelling
    /// <c>SplitViewModel.StartKeyframeIndex</c>: swap a per-row CTS (cancelling any prior scan), flip the
    /// indexing flag, then a captured-context continuation with a stale-CTS guard commits the keyframes,
    /// resolves both handle snaps, and recomputes validity. Returns the scan task (awaitable for tests).
    /// </summary>
    public Task StartKeyframeScanAsync()
    {
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _scanCts, cts);
        previous?.Cancel();
        previous?.Dispose();

        IsIndexingKeyframes = true;

        // Review finding #4: every OTHER mutator of the eligibility inputs funnels through RecomputeAll.
        // This one did not, so RESTARTING a scan on an already-scanned row flipped KeyframesReady (and
        // therefore IsAutoDisabled, IsEnabled and ExclusionReason) with nothing pushed to the view — a
        // stale "nothing to trim yet" line and a stale checkbox meaning, the exact bug class T-127 fixes.
        RecomputeAll();
        OnPropertyChanged(nameof(RowState));

        var task = ScanBodyAsync(cts);
        _currentScanTask = task;
        return task;
    }

    private async Task ScanBodyAsync(CancellationTokenSource cts)
    {
        IReadOnlyList<TimeSpan> scanned;
        try
        {
            await _scanGate.WaitAsync(cts.Token).ConfigureAwait(true);
            var ended = Task.CompletedTask;
            try
            {
                var scan = _probe.StartKeyframeScan(Path, cts.Token);
                ended = scan.Ended;
                scanned = await scan.Keyframes.ConfigureAwait(true);
            }
            finally
            {
                LeaveScanGate(ended);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded or removed — if still current, just clear the flag (keyframes stay empty).
            if (ReferenceEquals(_scanCts, cts))
            {
                IsIndexingKeyframes = false;
                RecomputeAll();
            }

            return;
        }
        catch
        {
            // Scan failed — leave keyframes empty (handles fall back to identity snaps) and clear the flag.
            if (ReferenceEquals(_scanCts, cts))
            {
                IsIndexingKeyframes = false;
                IntroEnd.ResolveSnap();
                OutroStart?.ResolveSnap();
                RecomputeAll();
                RequestAllThumbnails(); // T-108: grab at the (identity-snapped) cut even without keyframes
            }

            return;
        }

        // A newer scan superseded this one → drop the result silently.
        if (!ReferenceEquals(_scanCts, cts))
        {
            return;
        }

        // T-302: the row's times are counted from the start of the file, as the preview reports them.
        var timelineStart = _timelineStart;
        Keyframes = timelineStart == TimeSpan.Zero ? scanned : scanned.Select(k => k - timelineStart).ToArray();
        IsIndexingKeyframes = false;
        IntroEnd.ResolveSnap();
        OutroStart?.ResolveSnap();
        RecomputeAll();

        // T-108 / T-174: keyframes just resolved → the cut-point frame grab at the land. This kick CARRIES every
        // Lossless grab at the land, not just a gap: the Snapped change raised inside ResolveSnap fires while the
        // handle is still pending, so the change-driven route skips it. Contract (SPEC-011 I158): every
        // ResolveSnap on a Bulk handle is followed by a frame request for that handle.
        RequestAllThumbnails();

        RefreshKeyframeKind(); // T-223: the keyframes are known, so is the keyframe the head would end on
    }

    /// <summary>
    /// Give this row's place at the gate back once its file is no longer read (T-198): a cancelled row is done at once, but its ffprobe
    /// takes a moment to stop, and the next row's scan beside it would be one more reader than the gate allows.
    /// </summary>
    private void LeaveScanGate(Task ended)
    {
        if (ended.IsCompleted)
        {
            _scanGate.Release();
            return;
        }

        _ = ended.ContinueWith(
            _ => _scanGate.Release(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Cancel this row's in-flight/queued scan AND any in-flight frame grabs (on Remove / Clear). The
    /// grabber CTS cancel drops a superseded grab so a removed row never touches ffmpeg or updates state.
    /// </summary>
    internal void CancelScan()
    {
        _scanCts?.Cancel();
        _introGrabber?.Cancel();
        _outroGrabber?.Cancel();
        CancelKindQuery();
    }

    /// <summary>The row's current scan task (for tests to await the throttled scans deterministically).</summary>
    internal Task CurrentScanTask => _currentScanTask ?? Task.CompletedTask;

    // ---- Batch fan-out hooks (driven by BulkCutViewModel §4) --------------------------------

    /// <summary>Mark this row queued for a starting batch (resets progress + error).</summary>
    internal void MarkQueued()
    {
        _batchState = RowState.Queued;
        Error = null;
        _ledgerOutputPath = null;
        _ledgerWarnings = Array.Empty<string>();
        Progress = 0;
        OnPropertyChanged(nameof(RowState));
        OnPropertyChanged(nameof(OutputPath));
        OnPropertyChanged(nameof(Warning));
    }

    /// <summary>Advance a queued/running row to Running (never overrides a terminal state — guards late progress posts).</summary>
    internal void MarkRunning()
    {
        if (_batchState is RowState.Queued or RowState.Running)
        {
            if (_batchState != RowState.Running)
            {
                _batchState = RowState.Running;
                OnPropertyChanged(nameof(RowState));
            }
        }
    }

    /// <summary>Forward a per-row progress fraction (ignored once the row reached a terminal batch state).</summary>
    internal void SetProgress(double fraction)
    {
        if (IsTerminalBatchState)
        {
            return;
        }

        Progress = fraction;
    }

    private bool IsTerminalBatchState =>
        _batchState is RowState.Done or RowState.Failed or RowState.Skipped or RowState.Cancelled;

    /// <summary>Fold a T-095 ledger entry back onto the row: terminal state, warnings, output path, size, error.</summary>
    /// <summary>
    /// T-144 - the source file has been sent to the Recycle Bin. The row stays visible (the trim it
    /// produced is real and worth seeing) but it can never be cut again: its source is gone.
    /// </summary>
    internal void MarkOriginalDeleted()
    {
        _originalDeleted = true;
        _isEnabledByUser = false;   // it can no longer take part in a batch
        OnPropertyChanged(nameof(OriginalDeleted));
        OnPropertyChanged(nameof(IsCheckedByUser));
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(ExclusionReason));
        OnPropertyChanged(nameof(IsExcludedDespiteBeingChecked));
        OnPropertyChanged(nameof(Warning));
    }

    private bool _originalDeleted;

    /// <summary>T-306 — the run that last settled this row put its old file into the Recycle Bin (Replace originals), as
    /// the disposer showed it.</summary>
    internal bool RunBinnedItsOriginal { get; set; }

    /// <summary>True once this row's source has been binned (T-144) - it cannot be re-cut.</summary>
    public bool OriginalDeleted => _originalDeleted;

    /// <summary>
    /// T-171 — true when the last run's own result carried a warning for this row (e.g. an exact cut that fell back
    /// to a keyframe).
    /// </summary>
    internal bool HasRunWarnings => _ledgerWarnings.Count > 0;

    /// <summary>
    /// T-185 — the last run's own warnings for this row. The automatic clear after a clean batch takes the row away,
    /// so it names an exact-cut fallback (<see cref="VideoSplitJoiner.Core.Bulk.BulkTrimEngine.ExactFallbackPrefix"/>)
    /// in the summary instead of keeping the row for it.
    /// </summary>
    internal IReadOnlyList<string> RunWarnings => _ledgerWarnings;

    internal void ApplyResult(BulkTrimItemResult result)
    {
        _ledgerWarnings = result.Warnings ?? Array.Empty<string>();
        RunBinnedItsOriginal = result.OriginalBinned;
        if (result.OutputPath is not null)
        {
            _ledgerOutputPath = result.OutputPath;
        }

        Error = result.Error;

        switch (result.Outcome)
        {
            case ItemOutcome.Done:
                _batchState = RowState.Done;
                Progress = 1d;
                SizeAfter = SafeFileSize(OutputPath);
                break;
            case ItemOutcome.Failed:
                _batchState = RowState.Failed;
                break;
            case ItemOutcome.Skipped:
                _batchState = RowState.Skipped;
                break;
            case ItemOutcome.Cancelled:
                _batchState = RowState.Cancelled;
                break;
            case ItemOutcome.NotStarted:
            default:
                // Never started → drop back to the computed state (re-runnable on a retry).
                _batchState = null;
                break;
        }

        OnPropertyChanged(nameof(RowState));
        OnPropertyChanged(nameof(OutputPath));
        OnPropertyChanged(nameof(Warning));
    }

    /// <summary>
    /// T-277 / T-278 (SPEC-011 I45): a row the run queued that no ledger entry settled — the engine threw, or its result
    /// left the row out — drops back to its computed pre-batch state, as a <see cref="ItemOutcome.NotStarted"/> entry does
    /// (I46), so it is re-runnable and never left reading Queued or Running. A row the ledger settled is left alone.
    /// </summary>
    internal void RevertUnsettledBatchState()
    {
        if (_batchState is not (RowState.Queued or RowState.Running))
        {
            return;
        }

        _batchState = null;
        Progress = 0;
        OnPropertyChanged(nameof(RowState));
    }

    /// <summary>Clear the batch phase overlay back to the computed pre-batch state (on Clear / reset).</summary>
    internal void ResetBatchState()
    {
        _batchState = null;
        Error = null;
        _ledgerOutputPath = null;
        _ledgerWarnings = Array.Empty<string>();
        Progress = 0;
        SizeAfter = null;
        RecomputeAll();
    }

    /// <summary>
    /// Mark the row as failed-to-probe (excluded from the batch), or with <paramref name="refusal"/> as one no cut can be made
    /// of (T-346), which the row then says.
    /// </summary>
    internal void MarkLoadFailed(string? refusal = null)
    {
        _refusal = refusal;
        _loadFailed = true;
        IsIndexingKeyframes = false;
        RecomputeAll();
    }

    // ---- Plumbing ---------------------------------------------------------------------------

    private void OnHandleChanged(object? sender, PropertyChangedEventArgs e)
    {
        // A handle's Requested/Snapped change re-validates the row.
        if (e.PropertyName is nameof(CutMarkerViewModel.Snapped)
            or nameof(CutMarkerViewModel.Requested)
            or nameof(CutMarkerViewModel.Display))
        {
            RecomputeAll();
        }

        if (e.PropertyName == nameof(CutMarkerViewModel.Requested))
        {
            RefreshKeyframeKind(); // T-223: the keyframe the head ends on follows the intro
        }

        // T-108 / T-174: a change of the property that IS the cut re-grabs THAT handle's frame — Snapped in Lossless,
        // Requested under Exact (where every drag moves the cut, even within one GOP). The helpers skip a time that
        // is still provisional. T-189: Requested only where Exact really cuts the row — a fall-back row keyed on
        // Requested would grab the OLD Snapped (the Requested setter raises before Resnap) and never re-grab on a drag.
        var cutProperty = ExactCutApplies ? nameof(CutMarkerViewModel.Requested) : nameof(CutMarkerViewModel.Snapped);
        if (e.PropertyName == cutProperty)
        {
            if (ReferenceEquals(sender, IntroEnd))
            {
                RequestIntroThumbnail();
            }
            else if (ReferenceEquals(sender, OutroStart))
            {
                RequestOutroThumbnail();
            }
        }
    }

    private void RecomputeAll()
    {
        OnPropertyChanged(nameof(KeyframesReady));
        OnPropertyChanged(nameof(KeptDuration));
        OnPropertyChanged(nameof(MinKeptSpan));
        OnPropertyChanged(nameof(IsValidCut));
        OnPropertyChanged(nameof(IsNoOpTrim));
        OnPropertyChanged(nameof(Warning));
        OnPropertyChanged(nameof(IsEnabled));
        OnPropertyChanged(nameof(ExclusionReason));
        OnPropertyChanged(nameof(IsExcludedDespiteBeingChecked));
        OnPropertyChanged(nameof(OutputPath));
        OnPropertyChanged(nameof(HasOutro));
        OnPropertyChanged(nameof(RowState));
    }

    private string ComputeBaseOutputPath()
    {
        var full = System.IO.Path.GetFullPath(Path);
        var dir = System.IO.Path.GetDirectoryName(full) ?? string.Empty;
        var name = System.IO.Path.GetFileNameWithoutExtension(full);
        var ext = System.IO.Path.GetExtension(full);
        return System.IO.Path.Combine(dir, $"{name}_trimmed{ext}");
    }

    /// <summary>On-disk byte size of <paramref name="path"/>, or 0 if it can't be read. Never throws.</summary>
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

    /// <summary>
    /// Per-handle cut-point frame grabber (T-108), modelled on <see cref="ThumbnailPreviewViewModel"/>'s
    /// debounce + latest-wins + cancel-prior discipline. Each <see cref="Request"/> cancels the prior
    /// in-flight grab (its debounce wait faults, so a superseded request never reaches ffmpeg), waits the
    /// debounce window off the UI thread, acquires the shared concurrency gate ONLY around the actual grab
    /// (never during the debounce), then — if still the newest request — marshals the resolved path back
    /// onto the captured <see cref="SynchronizationContext"/> (the WPF dispatcher in the app, the test's
    /// pumpable context under xUnit) via <see cref="Progress{T}"/>, exactly like the codebase's other VMs.
    /// WPF-free: pure <see cref="Task"/> / <see cref="CancellationToken"/> / delay-func. Best-effort — any
    /// failure resolves to a null path (the placeholder chip shows) and never throws into the UI.
    /// </summary>
    private sealed class HandleThumbnailGrabber
    {
        private readonly IThumbnailService _thumbnails;
        private readonly SemaphoreSlim? _gate;
        private readonly int _width;
        private readonly TimeSpan _debounce;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly ReaderHold _readers;
        private readonly Action<string?> _apply;
        private readonly IProgress<PathResult> _postResult;

        // The current (latest) request; swapped — and the prior cancelled — on every Request (latest-wins).
        private CancellationTokenSource? _requestCts;

        /// <summary>
        /// The most recently issued grab, kept ONLY so a test can await it (T-137). The pipeline is
        /// fire-and-forget by design; that left tests waiting on the clock, which loses under load.
        /// </summary>
        private Task _inFlight = Task.CompletedTask;

        /// <summary>Awaitable completion of the most recent grab (T-137) - tests only.</summary>
        internal Task InFlightGrab => _inFlight;

        // Monotonic request id; a resolved grab commits its path only when its id is still the newest, so a
        // superseded-but-not-yet-cancelled grab can never clobber a newer result.
        private long _requestId;

        public HandleThumbnailGrabber(
            IThumbnailService thumbnails,
            SemaphoreSlim? gate,
            int width,
            TimeSpan debounce,
            Func<TimeSpan, CancellationToken, Task> delay,
            ReaderHold readers,
            Action<string?> apply)
        {
            _thumbnails = thumbnails;
            _gate = gate;
            _width = width;
            _debounce = debounce;
            _delay = delay;
            _readers = readers;
            _apply = apply;
            _postResult = new Progress<PathResult>(OnResolved);
        }

        /// <summary>
        /// Debounce → (gated) grab → marshal-back for the frame of <paramref name="inputPath"/> at <paramref name="time"/>, latest-wins.
        /// <paramref name="time"/> is an ffmpeg seek offset and the grab is an EXACT-time request (T-196): a cut-point picture shows
        /// the frame the run cuts at and costs one frame's decode at a keyframe, not most of a GOP (on a transport or program
        /// stream, up to the 3 s seek lead of decode: T-361, SPEC-005 I34).
        /// </summary>
        public void Request(string inputPath, TimeSpan time)
        {
            Cancel();
            var cts = new CancellationTokenSource();
            _requestCts = cts;
            var id = ++_requestId;
            _inFlight = GrabAsync(inputPath, time, id, cts);
        }

        /// <summary>Cancel + dispose the in-flight request's CTS (if any) so a superseded/removed grab is dropped.</summary>
        public void Cancel()
        {
            // T-174: advance the id FIRST, before the early return. A grab that already finished has nulled
            // _requestCts in its finally but may still have its result queued on the captured context; OnResolved
            // drops a post only when its id is stale, so without this a cancelled grab could commit its frame after
            // the chip was cleared. Request's own increment after this is harmless.
            ++_requestId;

            var cts = _requestCts;
            _requestCts = null;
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

        private async Task GrabAsync(string inputPath, TimeSpan time, long id, CancellationTokenSource cts)
        {
            try
            {
                // Debounce: settle before touching ffmpeg. A newer Request cancels this wait.
                await _delay(_debounce, cts.Token).ConfigureAwait(false);

                // T-205: not while a batch runs; a grab the batch cut short is made after it.
                var path = await _readers.ReadAsync(inputPath, ct => GrabGatedAsync(inputPath, time, ct), cts.Token).ConfigureAwait(false);

                if (cts.Token.IsCancellationRequested)
                {
                    return;
                }

                _postResult.Report(new PathResult(id, path));
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer request / a Cancel — drop silently (never clobbers a newer result).
            }
            catch
            {
                // Best-effort — any other failure shows the placeholder.
            }
            finally
            {
                if (ReferenceEquals(_requestCts, cts))
                {
                    _requestCts = null;
                }

                cts.Dispose();
            }
        }

        private async Task<string?> GrabGatedAsync(string inputPath, TimeSpan time, CancellationToken ct)
        {
            if (_gate is null)
            {
                return await _thumbnails.GetExactThumbnailAsync(inputPath, time, _width, ct).ConfigureAwait(false);
            }

            // Hold the concurrency permit ONLY around the grab — never during the debounce — so a
            // large batch caps concurrent ffmpeg frame grabs without permits sitting idle.
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                return await _thumbnails.GetExactThumbnailAsync(inputPath, time, _width, ct).ConfigureAwait(false);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Commit a resolved grab on the captured context — only when it is still the newest request.</summary>
        private void OnResolved(PathResult result)
        {
            if (result.Id != _requestId)
            {
                return; // a newer request superseded this grab → drop it
            }

            _apply(string.IsNullOrEmpty(result.Path) ? null : result.Path);
        }

        private readonly record struct PathResult(long Id, string? Path);
    }
}
