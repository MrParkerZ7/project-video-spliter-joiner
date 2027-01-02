using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VideoSplitJoiner.App.Settings;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;

namespace VideoSplitJoiner.App.ViewModels;

/// <summary>
/// View model for the Join screen (T-008). Gathers clips into an ordered list, probes each for an
/// info chip, runs a live concat-compatibility check on every list change, and — only when the set
/// is compatible and an output path is set — stream-copy concats them via <see cref="IJoinEngine"/>.
/// A refusal (incompatible inputs) surfaces the exact mismatch reasons. All engine work is funnelled
/// through a composed <see cref="OperationViewModel"/> so progress / cancel / friendly-error handling
/// is shared with the Split screen. Deliberately WPF-free and constructor-injected for unit testing.
/// </summary>
public sealed class JoinViewModel : ObservableObject
{
    private readonly IJoinEngine _joinEngine;
    private readonly ReaderHold _readers;
    private readonly IMediaProbe _probe;
    private readonly IAppSettings _settings;

    private CompatReport? _compat;
    private string _compatSummary = "Add at least 2 files to join.";
    private bool _isCompatible;
    private string _outputPath = string.Empty;
    private bool _overwrite;
    private JoinResult? _lastResult;

    // T-303: the listed clips as of the list's last change, for a join that asks from its own thread. Replaced, never edited.
    private volatile string[] _listedNow = Array.Empty<string>();

    // T-215: the compatibility verdict is latest-wins. The count goes up with each pass and each change to the list, and a
    // pass may set the verdict only while the count is still the one it started with.
    private int _compatPass;
    private CancellationTokenSource? _compatCts; // the pass in flight, or null

    /// <summary>
    /// Create the join VM over the join engine + media probe (real or fake). <paramref name="settings"/>
    /// is the cross-session folder memory (T-038); when omitted a real file-backed store is used so
    /// existing constructions keep working.
    /// </summary>
    public JoinViewModel(IJoinEngine joinEngine, IMediaProbe probe, IAppSettings? settings = null, ReaderHold? readers = null)
    {
        _readers = readers ?? new ReaderHold();
        _joinEngine = joinEngine ?? throw new ArgumentNullException(nameof(joinEngine));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _settings = settings ?? new AppSettings();

        Operation = new OperationViewModel();
        Items = new ObservableCollection<JoinItemViewModel>();

        // CanRunJoin depends on the item count → recompute when the collection changes.
        Items.CollectionChanged += OnItemsChanged;

        // Clear all is disabled while a join is running → re-raise its guard when the op state flips.
        Operation.PropertyChanged += OnOperationChanged;

        AddFilesCommand = new RelayCommand(p => _ = AddFilesAsync(AsPaths(p)));
        RemoveCommand = new RelayCommand(p => _ = RemoveAsync(p as JoinItemViewModel), _ => true);
        MoveUpCommand = new RelayCommand(p => _ = MoveUpAsync(p as JoinItemViewModel), CanMoveUp);
        MoveDownCommand = new RelayCommand(p => _ = MoveDownAsync(p as JoinItemViewModel), CanMoveDown);
        RunJoinCommand = new RelayCommand(_ => _ = RunJoinAsync(), _ => CanRunJoin);
        OpenFolderCommand = new RelayCommand(_ => OpenFolder(), _ => !string.IsNullOrWhiteSpace(OutputPath));
        ClearCommand = new RelayCommand(_ => Clear(), _ => CanClear);
        CancelCommand = Operation.CancelCommand;
    }

    // ---- State ------------------------------------------------------------------------------

    /// <summary>The clips to join, in play order. Order is significant (drives the output).</summary>
    public ObservableCollection<JoinItemViewModel> Items { get; }

    /// <summary>The most recent compatibility report; null before the first check.</summary>
    public CompatReport? Compat
    {
        get => _compat;
        private set => SetProperty(ref _compat, value);
    }

    /// <summary>
    /// One-line compat verdict: green "N clips ready to join" when compatible, or a red line naming
    /// the mismatch(es) when not. Bound by the view's banner.
    /// </summary>
    public string CompatSummary
    {
        get => _compatSummary;
        private set => SetProperty(ref _compatSummary, value);
    }

    private string? _dropSummary;

    /// <summary>
    /// Why a drop did not add everything you dropped — or null when it did (T-154).
    ///
    /// <para>Bulk Cut got this first; Join was left out of scope and kept discarding in silence, which is
    /// the criterion this closes. Join's clauses are deliberately NOT Bulk Cut's: Join
    /// <b>permits the same clip twice</b> by design (see <see cref="AddFilesAsync"/>), so "already in
    /// the list" would contradict the screen's own rule. What it must report instead is the case where
    /// the shared filter collapses two copies of one path inside a <i>single</i> drop — invisible today,
    /// and inconsistent with adding the same clip twice via the picker.</para>
    ///
    /// <para>Null when nothing was refused, deliberately: a message on every drop is noise, and noise is
    /// what teaches people to ignore the one that matters.</para>
    /// </summary>
    public string? DropSummary
    {
        get => _dropSummary;
        private set => SetProperty(ref _dropSummary, value);
    }

    /// <summary>True when the current item set is concat-compatible (drives the banner colour + run gate).</summary>
    public bool IsCompatible
    {
        get => _isCompatible;
        private set
        {
            if (SetProperty(ref _isCompatible, value))
            {
                OnPropertyChanged(nameof(CanRunJoin));
                RaiseCommandStates();
            }
        }
    }

    /// <summary>Destination path for the joined file.</summary>
    public string OutputPath
    {
        get => _outputPath;
        set
        {
            if (SetProperty(ref _outputPath, value))
            {
                OnPropertyChanged(nameof(CanRunJoin));
                RaiseCommandStates();
            }
        }
    }

    /// <summary>When true, an existing file at <see cref="OutputPath"/> is replaced.</summary>
    public bool Overwrite
    {
        get => _overwrite;
        set => SetProperty(ref _overwrite, value);
    }

    /// <summary>The most recent successful join result (written output path), for the result line.</summary>
    public JoinResult? LastResult
    {
        get => _lastResult;
        private set => SetProperty(ref _lastResult, value);
    }

    /// <summary>The shared progress / cancel / error operation state for the run.</summary>
    public OperationViewModel Operation { get; }

    /// <summary>
    /// The cross-session folder memory (T-038). Exposed so the view's file-picker code-behind can seed
    /// <c>OpenFileDialog.InitialDirectory</c> from <see cref="IAppSettings.LastInputDir"/> (add-files
    /// picker) and the output-save picker from <see cref="IAppSettings.LastOutputDir"/>, sharing the
    /// same instance the VM writes to.
    /// </summary>
    public IAppSettings Settings => _settings;

    /// <summary>
    /// Run is enabled only with ≥2 items, a compatible set, and an output path set. (Single-file
    /// passthrough is deliberately NOT offered by the UI — keep the gate at ≥2.)
    /// </summary>
    public bool CanRunJoin =>
        Items.Count >= 2
        && IsCompatible
        && !string.IsNullOrWhiteSpace(OutputPath)
        // T-157 — and not while one is already running. Like Split's CanRunSplit, this gate checked
        // everything about the REQUEST and nothing about the operation, so a second Run re-entered
        // BeginRun and disposed the first join's CancellationTokenSource mid-run. `CanClear` has
        // carried this clause since T-047; Run had not. (Join's ADD path is unaffected — unlike Split's
        // load, it never touches Operation — so only this door needed closing here.)
        && !Operation.IsRunning;

    /// <summary>
    /// Clear all is enabled only with at least one item AND no join running (T-047) — don't wipe the
    /// list mid-operation.
    /// </summary>
    public bool CanClear => Items.Count > 0 && !Operation.IsRunning;

    /// <summary>True when at least one clip is queued — gates the "Estimated result" panel (T-059).</summary>
    public bool HasClips => Items.Count > 0;

    /// <summary>
    /// Estimated total duration of the joined output (T-059) — the sum of every queued clip's probed
    /// duration, formatted as <c>M:SS</c> / <c>H:MM:SS</c>. Clips not yet probed contribute zero.
    /// </summary>
    public string EstimatedDuration => MediaFormat.FormatDuration(MediaFormat.Estimate(EstimateInputs()).TotalDuration);

    /// <summary>
    /// Estimated approximate size of the joined output (T-059) — the sum of every queued clip's
    /// on-disk size, human-formatted (e.g. <c>"2.8 GB"</c>). Stream-copy concat is lossless, so the
    /// summed input size is a faithful estimate.
    /// </summary>
    public string EstimatedSize => MediaFormat.FormatSize(MediaFormat.Estimate(EstimateInputs()).ApproxBytes);

    private IEnumerable<(TimeSpan Duration, long Bytes)> EstimateInputs() =>
        Items.Select(i => (i.Duration ?? TimeSpan.Zero, i.SizeBytes));

    /// <summary>
    /// Count-aware primary-button label (T-059): <c>"Join"</c> with no clips, <c>"Join 2 clips"</c>
    /// otherwise. Mirrors the Split screen's <c>RunLabel</c> so the gold button reads the same way.
    /// </summary>
    public string RunLabel => Items.Count == 0 ? "Join" : $"Join {Items.Count} clips";

    // ---- Commands ---------------------------------------------------------------------------

    /// <summary>Append clips (parameter = paths); each is probed for its chip, then compat re-checks.</summary>
    public RelayCommand AddFilesCommand { get; }

    /// <summary>Remove a clip (parameter = <see cref="JoinItemViewModel"/>) then re-check compat.</summary>
    public RelayCommand RemoveCommand { get; }

    /// <summary>Move a clip one place earlier in the order (parameter = item) then re-check.</summary>
    public RelayCommand MoveUpCommand { get; }

    /// <summary>Move a clip one place later in the order (parameter = item) then re-check.</summary>
    public RelayCommand MoveDownCommand { get; }

    /// <summary>Run the join through the engine (guarded by <see cref="CanRunJoin"/>).</summary>
    public RelayCommand RunJoinCommand { get; }

    /// <summary>Open the folder containing the output file.</summary>
    public RelayCommand OpenFolderCommand { get; }

    /// <summary>
    /// Clear all queued clips + reset the compat/result state (unload) — guarded by
    /// <see cref="CanClear"/> (items present and no join running). See <see cref="Clear"/> (T-047).
    /// </summary>
    public RelayCommand ClearCommand { get; }

    /// <summary>Cancel the in-flight run — delegates to <see cref="OperationViewModel.CancelCommand"/>.</summary>
    public RelayCommand CancelCommand { get; }

    // ---- Add / remove / reorder -------------------------------------------------------------

    /// <summary>
    /// Account for a drop: add what can be added, and explain what could not (T-154). Returns the video
    /// paths that were added.
    ///
    /// <para>Takes the <b>raw</b> dropped paths rather than pre-filtered ones. That is the whole point:
    /// the old view-side <c>HandleDroppedFiles</c> filtered first and told the VM only about the
    /// survivors, so the VM could not report what had been refused even in principle. Counting happens
    /// here, where it is testable without WPF.</para>
    /// </summary>
    public async Task<IReadOnlyList<string>> AddDroppedFilesAsync(IReadOnlyList<string>? dropped)
    {
        if (dropped is null || dropped.Count == 0)
        {
            DropSummary = null;
            return Array.Empty<string>();
        }

        var tally = DropRefusal.Classify(dropped);

        // No AlreadyInList clause — Join allows the same clip twice on purpose.
        DropSummary = DropRefusal.Describe(
            "added",
            tail: null,
            DropRefusal.NotVideo(tally.NotVideo),
            DropRefusal.Folders(tally.Folders),
            DropRefusal.DroppedTwice(tally.DuplicatesInDrop));

        if (tally.Videos.Count > 0)
        {
            await AddFilesAsync(tally.Videos).ConfigureAwait(true);
        }

        return tally.Videos;
    }

    /// <summary>
    /// Append one <see cref="JoinItemViewModel"/> per path (duplicates allowed), fill each info chip
    /// via a best-effort probe, then re-run the compat check. Never throws for a bad path — a probe
    /// failure only leaves that chip blank; the compat check still names the underlying problem.
    /// </summary>
    public async Task AddFilesAsync(IEnumerable<string>? paths)
    {
        if (paths is null)
        {
            return;
        }

        var added = new List<JoinItemViewModel>();
        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            var item = new JoinItemViewModel(path)
            {
                // On-disk size for the estimated-result sum (T-059) — best-effort, 0 if unreadable.
                SizeBytes = SafeFileSize(path),
            };
            Items.Add(item);
            added.Add(item);
        }

        if (added.Count == 0)
        {
            return;
        }

        // Remember the folder the last added file came from (T-038) so next session's add-files picker
        // opens there. Best-effort — persistence failures are swallowed inside the settings store.
        var lastAddedDir = Path.GetDirectoryName(Path.GetFullPath(added[^1].Path));
        if (!string.IsNullOrEmpty(lastAddedDir))
        {
            _settings.LastInputDir = lastAddedDir;
        }

        // Probe each newly-added item for its info chip (best-effort, order-independent).
        foreach (var item in added)
        {
            await PopulateInfoChipAsync(item).ConfigureAwait(true);
        }

        RaiseEstimate();
        await RefreshCompatAsync().ConfigureAwait(true);
    }

    private async Task RemoveAsync(JoinItemViewModel? item)
    {
        if (item is null || !Items.Remove(item))
        {
            return;
        }

        RaiseEstimate();
        await RefreshCompatAsync().ConfigureAwait(true);
    }

    /// <summary>
    /// The single reorder path: move the item at <paramref name="fromIndex"/> to
    /// <paramref name="toIndex"/> and re-run the SAME compat check the Up/Down buttons and the
    /// drag-reorder gesture (T-017) all funnel through. Invalid or equal indices are a no-op — a
    /// bad/out-of-range index never throws (guarded here so callers, including the drag hit-test,
    /// can pass a raw computed index safely). <see cref="MoveUpAsync"/> / <see cref="MoveDownAsync"/>
    /// delegate here so there is no duplicated reorder logic.
    /// </summary>
    public async Task MoveAsync(int fromIndex, int toIndex)
    {
        var count = Items.Count;
        if (count < 2)
        {
            return; // nothing to reorder
        }

        // Clamp the destination into range; ignore an out-of-range source outright (nothing to move).
        if (fromIndex < 0 || fromIndex >= count)
        {
            return;
        }

        if (toIndex < 0)
        {
            toIndex = 0;
        }
        else if (toIndex >= count)
        {
            toIndex = count - 1;
        }

        if (fromIndex == toIndex)
        {
            return; // same slot → no reorder, no needless recheck
        }

        Items.Move(fromIndex, toIndex);
        await RefreshCompatAsync().ConfigureAwait(true);
    }

    /// <summary>Synchronous convenience wrapper over <see cref="MoveAsync"/> for the drag-reorder code-behind.</summary>
    public void Move(int fromIndex, int toIndex) => _ = MoveAsync(fromIndex, toIndex);

    private Task MoveUpAsync(JoinItemViewModel? item)
    {
        if (item is null)
        {
            return Task.CompletedTask;
        }

        var index = Items.IndexOf(item);
        return MoveAsync(index, index - 1);
    }

    private Task MoveDownAsync(JoinItemViewModel? item)
    {
        if (item is null)
        {
            return Task.CompletedTask;
        }

        var index = Items.IndexOf(item);
        return MoveAsync(index, index + 1);
    }

    private bool CanMoveUp(object? parameter) => parameter is JoinItemViewModel item && Items.IndexOf(item) > 0;

    private bool CanMoveDown(object? parameter) =>
        parameter is JoinItemViewModel item && Items.IndexOf(item) is var i && i >= 0 && i < Items.Count - 1;

    // ---- Compatibility ----------------------------------------------------------------------

    /// <summary>
    /// Re-run the compatibility check over the current item order and update
    /// <see cref="Compat"/> / <see cref="CompatSummary"/> / <see cref="IsCompatible"/>. With fewer
    /// than 2 items the check is skipped: the summary invites more files and the set is not runnable.
    /// A later call, or a change to the list, supersedes this one, which then sets nothing (T-215).
    /// </summary>
    public async Task RefreshCompatAsync(CancellationToken ct = default)
    {
        SupersedeCompatCheck();

        if (Items.Count < 2)
        {
            Compat = null;
            IsCompatible = false;
            CompatSummary = "Add at least 2 files to join.";
            return;
        }

        var paths = Items.Select(i => i.Path).ToList();
        var pass = _compatPass;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _compatCts = cts;

        CompatReport report;
        try
        {
            report = await _joinEngine.CheckCompatibilityAsync(paths, cts.Token).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            if (pass != _compatPass)
            {
                return; // superseded: what stopped it says nothing of the list as it now is
            }

            // A thrown check is unexpected (the engine reports mismatches as data, not throws) —
            // treat it defensively as "not compatible" so Run stays gated.
            Compat = null;
            IsCompatible = false;
            CompatSummary = $"Could not verify compatibility: {ex.Message}";
            return;
        }
        finally
        {
            if (ReferenceEquals(_compatCts, cts))
            {
                _compatCts = null; // disposed on the way out, so no later pass may cancel it
            }
        }

        if (pass != _compatPass)
        {
            return;
        }

        Compat = report;
        IsCompatible = report.Compatible;
        CompatSummary = report.Compatible
            ? $"{Items.Count} clips ready to join."
            : FormatMismatches(report);
    }

    /// <summary>
    /// T-215: make every pass started before now too old to set the verdict, and tell the one in flight to stop. The
    /// count goes up first, since <c>Cancel</c> can run that pass's continuation before it returns.
    /// </summary>
    private void SupersedeCompatCheck()
    {
        _compatPass++;
        var inFlight = _compatCts;
        _compatCts = null;
        inFlight?.Cancel();
    }

    private static string FormatMismatches(CompatReport report)
    {
        if (report.Mismatches.Count == 0)
        {
            return "Inputs are not compatible.";
        }

        var details = report.Mismatches.Select(m => m.Detail);
        return "Cannot join — " + string.Join("; ", details);
    }

    // ---- Run join ---------------------------------------------------------------------------

    /// <summary>
    /// Build a <see cref="JoinRequest"/> from the current items (in list order) and run it through
    /// the engine via <see cref="OperationViewModel.RunWithResultAsync{T}"/>. A refusal result
    /// (<see cref="JoinResult.Success"/> == false) is mapped to a friendly error naming the
    /// mismatches; on success <see cref="LastResult"/> is set.
    /// </summary>
    public async Task RunJoinAsync()
    {
        if (!CanRunJoin)
        {
            return;
        }

        var request = new JoinRequest(
            InputPaths: Items.Select(i => i.Path).ToList().AsReadOnly(),
            OutputPath: OutputPath,
            Overwrite: Overwrite,
            ListedNow: () => _listedNow);

        LastResult = null;
        JoinResult? result = null;

        // T-205: this screen has no such reader of its own; Split's and Bulk Cut's leave the disk to the join.
        using var held = _readers.NewLease();
        held.Take(Array.Empty<string>());

        await Operation.RunWithResultAsync(
            work: async (progress, status, ct) =>
            {
                // T-044: pass the stage reporter so Operation.StatusText tracks each real phase
                // (Checking compatibility → Joining → Finalizing → Done) as the engine progresses.
                result = await _joinEngine.JoinAsync(request, progress, ct, status).ConfigureAwait(true);
                return result;
            },
            // A refusal is reported as a JoinResult with Success == false — turn it into a friendly
            // error that names each mismatch (never surface a broken/half-written file).
            failureSelector: r => r.Success
                ? null
                // T-209: short of space is answered by room, not by touching a clip; the words are the mapper's own for -28.
                : r.Refusal?.Mismatches.FirstOrDefault()?.Field == "disk_space"
                ? FfmpegErrorMapper.Map(Array.Empty<string>(), -28) with
                {
                    RawTail = RefusalDetail(r.Refusal),
                    LogFilePath = r.LogFilePath,
                    FullText = r.FullStdErr,
                }
                : new UserFacingError(
                    ErrorCategory.IncompatibleJoin,
                    "The clips could not be joined.",
                    RefusalDetail(r.Refusal),
                    // T-296: a name that is one of the clips is fixed by another name, not by touching a clip.
                    r.Refusal?.Mismatches.FirstOrDefault()?.Field switch
                    {
                        "output_is_clip" => "Choose a different output name, then try again.",
                        // T-356: the detail names the ways out, which depend on the clips.
                        "pcm_hidden_start" or "no_length" or "mp4_subtitle" or "data_track" or "dvd_track"
                            or "subtitle_track" or "clock_restart" or "clock_jump" or "untimed_pictures" =>
                            "Take one of the ways to join named above, then try again.",
                        // T-413: so does a time base that differs, where nothing else does.
                        _ when r.Refusal?.Mismatches is { Count: > 0 } all && all.All(m => CompatChecker.IsTimeBase(m.Field)) =>
                            "Take one of the ways to join named above, then try again.",
                        _ => "Fix or remove the offending clip, then try again.",
                    },
                    // When the refusal came from a failed ffmpeg run, carry its saved-log path + full
                    // stderr so the error surface is copyable and the "Open log" affordance lights up.
                    // Pre-flight refusals (incompatible inputs) leave both null.
                    LogFilePath: r.LogFilePath,
                    FullText: r.FullStdErr),
            runningStatus: "Joining…").ConfigureAwait(true);

        if (Operation.State == OperationState.Completed && result is { Success: true })
        {
            LastResult = result;

            // T-073: hand the shared operation a human success line for the Completed surface — the
            // real clip count joined + the real written output file name (fall back to the request's
            // OutputPath if the engine didn't echo one back).
            var clipCount = request.InputPaths.Count;
            var outName = Path.GetFileName(result.OutputPath ?? OutputPath);
            Operation.ResultSummary = clipCount == 1
                ? $"Joined 1 clip → {outName}"
                : $"Joined {clipCount} clips → {outName}";

            // T-303: the join took another name than the one asked for, so say which file was left alone.
            if (result.OutputPath is { } written
                && !string.Equals(written, Path.GetFullPath(request.OutputPath), StringComparison.OrdinalIgnoreCase))
            {
                Operation.ResultSummary += $" ({Path.GetFileName(request.OutputPath)} was not written over)";
            }

            // T-304, T-347: what the engine has to say of the result: a clip's hidden start now shown, or a replaced file that
            // could not be deleted and where it is.
            if (result.Warning is { } note)
            {
                Operation.ResultSummary += $". {note}";
            }

            // Remember the folder we just wrote the joined file into (T-038) so it seeds next session's
            // output-save picker. Best-effort — swallowed inside the settings store.
            var outputDir = SafeGetDirectory(OutputPath);
            if (!string.IsNullOrEmpty(outputDir))
            {
                _settings.LastOutputDir = outputDir;
            }
        }
    }

    // ---- Clear ------------------------------------------------------------------------------

    /// <summary>
    /// Clear all queued clips and reset the Join screen back to empty (T-047): drop every item, reset
    /// the compat report/verdict to the "add at least 2 files" baseline (exactly as the &lt;2-items
    /// branch of <see cref="RefreshCompatAsync"/> does), drop the last result, and reset the shared
    /// operation. <see cref="OutputPath"/> is deliberately LEFT intact — the chosen destination is
    /// usually still where the user wants the next join written, so clearing the input list should not
    /// discard it. No-op with no items or while a join is running (guarded by <see cref="CanClear"/>).
    /// </summary>
    public void Clear()
    {
        if (!CanClear)
        {
            return;
        }

        Items.Clear();

        // Reset compat verdict to the empty-list baseline (mirrors RefreshCompatAsync's <2 branch).
        Compat = null;
        IsCompatible = false;
        CompatSummary = "Add at least 2 files to join.";

        // T-154 — the drop note describes a list that no longer exists. Leaving it up is the stale-note
        // bug this ticket also fixed on Bulk Cut, where it shipped.
        DropSummary = null;

        LastResult = null;

        // Reset the shared operation (clears any prior error/progress; not running per CanClear).
        Operation.Reset();

        // OutputPath intentionally preserved (see summary). Re-raise the derived guards + estimate.
        RaiseEstimate();
        OnPropertyChanged(nameof(CanClear));
        RaiseCommandStates();
    }

    /// <summary>On-disk byte size of <paramref name="path"/>, or 0 if it can't be read. Never throws.</summary>
    private static long SafeFileSize(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>The containing folder of <paramref name="path"/>, or null if it can't be resolved. Never throws.</summary>
    private static string? SafeGetDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetDirectoryName(Path.GetFullPath(path));
        }
        catch
        {
            return null;
        }
    }

    private static string RefusalDetail(CompatReport? refusal)
    {
        if (refusal is null || refusal.Mismatches.Count == 0)
        {
            return "The inputs were not concat-compatible.";
        }

        return string.Join(Environment.NewLine, refusal.Mismatches.Select(m => $"[{m.Field}] {m.Detail}"));
    }

    // ---- Info chip --------------------------------------------------------------------------

    private async Task PopulateInfoChipAsync(JoinItemViewModel item)
    {
        try
        {
            var result = await _probe.ProbeAsync(item.Path).ConfigureAwait(true);
            if (result is ProbeResult.ProbeSucceeded ok)
            {
                item.InfoText = FormatInfoChip(ok.Info);
                // Capture the probed duration for the estimated-result sum (T-059).
                item.Duration = ok.Info.Duration;
            }
        }
        catch
        {
            // Info chip is best-effort — a probe failure just leaves it blank; the compat check
            // (which also probes) is the authoritative verdict.
        }
    }

    private static string FormatInfoChip(MediaInfo info)
    {
        var video = info.VideoStreams.Count > 0 ? info.VideoStreams[0] : null;
        if (video is null)
        {
            return info.HasAudio ? "audio only" : info.Container;
        }

        var codec = video.CodecName;
        if (video.Width is int w && video.Height is int h)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{codec} · {w}x{h}");
        }

        return codec;
    }

    // ---- Open folder ------------------------------------------------------------------------

    private void OpenFolder()
    {
        if (string.IsNullOrWhiteSpace(OutputPath))
        {
            return;
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(OutputPath));
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch
        {
            // Best-effort; opening Explorer is non-critical and never runs under tests.
        }
    }

    // ---- Plumbing ---------------------------------------------------------------------------

    private void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // T-215: an answer asked for the list as it was is not shown. An added clip is probed before its own pass starts,
        // and Clear asks nothing, so a new pass alone would not cover either.
        SupersedeCompatCheck();

        _listedNow = Items.Select(i => i.Path).ToArray();
        OnPropertyChanged(nameof(CanRunJoin));
        OnPropertyChanged(nameof(CanClear));
        OnPropertyChanged(nameof(HasClips));
        OnPropertyChanged(nameof(RunLabel));
        RaiseCommandStates();
    }

    /// <summary>Re-raise the estimated-result readouts (T-059) after the queued clips change.</summary>
    private void RaiseEstimate()
    {
        OnPropertyChanged(nameof(HasClips));
        OnPropertyChanged(nameof(EstimatedDuration));
        OnPropertyChanged(nameof(EstimatedSize));
    }

    private void OnOperationChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // A running join disables Clear all (CanClear = Items.Count > 0 && !Operation.IsRunning) →
        // re-raise its guard whenever the operation's running/state changes.
        if (e.PropertyName is nameof(OperationViewModel.IsRunning) or nameof(OperationViewModel.State))
        {
            OnPropertyChanged(nameof(CanClear));
            ClearCommand.RaiseCanExecuteChanged();
        }
    }

    private void RaiseCommandStates()
    {
        RunJoinCommand.RaiseCanExecuteChanged();
        MoveUpCommand.RaiseCanExecuteChanged();
        MoveDownCommand.RaiseCanExecuteChanged();
        OpenFolderCommand.RaiseCanExecuteChanged();
        ClearCommand.RaiseCanExecuteChanged();
    }

    private static IEnumerable<string>? AsPaths(object? parameter) => parameter switch
    {
        null => null,
        string s => new[] { s },
        IEnumerable<string> many => many,
        _ => null,
    };
}
