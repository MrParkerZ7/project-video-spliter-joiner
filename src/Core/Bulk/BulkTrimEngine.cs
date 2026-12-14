using System.Linq;
using System.Text.RegularExpressions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Split;

namespace VideoSplitJoiner.Core.Bulk;

/// <summary>
/// The D-004 Bulk Cut Core orchestrator: runs many single-kept-segment trims SEQUENTIALLY and
/// FAILURE-ISOLATED over the existing <see cref="ISplitEngine"/>. It owns only the batch loop,
/// failure isolation, cancel semantics, collision policy, batch disk pre-flight, progress rollup,
/// and the result ledger — every row still goes through <see cref="ISplitEngine.SplitAsync"/>, so
/// the <c>-c copy</c> invariant, temp-then-move cancel-safety, and per-run disk pre-flight are all
/// inherited (no second ffmpeg path). UI-free: only BCL + Core types.
/// </summary>
public sealed class BulkTrimEngine : IBulkTrimEngine
{
    /// <summary>
    /// How every "an exact cut was not possible, so this row was cut on a keyframe" warning begins (T-185). The
    /// Bulk Cut screen names such rows in its summary when it clears the finished list — every row whose Exact cut fell
    /// back, whether or not the row already stated the reason before Run (T-189: a row whose source Exact cannot cut
    /// says so in the same words before Run) — so the text is written here, once, and matched there against this
    /// constant rather than against a copy of the sentence.
    /// </summary>
    public const string ExactFallbackPrefix = "exact cut unavailable";

    /// <summary>Container/overhead slack added to each output drive's required-space estimate (mirrors <c>SplitEngine</c>).</summary>
    private const long PreflightMarginBytes = 16L * 1024 * 1024;

    private static readonly IReadOnlyList<string> NoWarnings = Array.Empty<string>();

    /// <summary>Best-effort sweep of the sibling temp an exact cut wrote before falling back (T-130).</summary>
    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // A stray temp must never fail an otherwise-successful row.
        }
    }

    private readonly ISplitEngine _splitEngine;
    private readonly IBulkTrimRequestBuilder _requestBuilder;
    private readonly IDiskSpaceProbe _diskProbe;
    private readonly ISmartCutEngine? _smartCut;
    private readonly IOriginalDisposer? _originalDisposer;

    /// <summary>How a new output takes its name (T-298): a plain move that never writes over a file. Tests refuse one here.</summary>
    internal Action<string, string> Rename { get; init; } = (from, to) => File.Move(from, to);

    /// <summary>Create the batch runner over the shared split engine and request builder (default disk probe).</summary>
    public BulkTrimEngine(ISplitEngine splitEngine, IBulkTrimRequestBuilder requestBuilder)
        : this(splitEngine, requestBuilder, new DriveInfoDiskSpaceProbe())
    {
    }

    /// <summary>
    /// Create the batch runner with a smart-cut engine for <see cref="CutPrecision.Exact"/> (T-125),
    /// defaulting the disk probe. The app's composition root uses this.
    /// </summary>
    public BulkTrimEngine(ISplitEngine splitEngine, IBulkTrimRequestBuilder requestBuilder, ISmartCutEngine? smartCut)
        : this(splitEngine, requestBuilder, new DriveInfoDiskSpaceProbe(), smartCut)
    {
    }

    /// <summary>
    /// Create the batch runner with a smart-cut engine AND the disposer that decides a replaced
    /// original's fate (T-130), defaulting the disk probe. The app's composition root uses this — it is
    /// what makes <see cref="CutPrecision.Exact"/> + <see cref="OutputMode.ReplaceOriginal"/> safe rather
    /// than refused.
    /// </summary>
    public BulkTrimEngine(
        ISplitEngine splitEngine,
        IBulkTrimRequestBuilder requestBuilder,
        ISmartCutEngine? smartCut,
        IOriginalDisposer? originalDisposer)
        : this(splitEngine, requestBuilder, new DriveInfoDiskSpaceProbe(), smartCut, originalDisposer)
    {
    }

    /// <summary>Create the batch runner with an explicit disk-space probe (used by tests to force a shortfall / an unmeasurable drive).</summary>
    public BulkTrimEngine(ISplitEngine splitEngine, IBulkTrimRequestBuilder requestBuilder, IDiskSpaceProbe diskProbe)
        : this(splitEngine, requestBuilder, diskProbe, null)
    {
    }

    /// <summary>
    /// Full ctor, additionally taking the <see cref="ISmartCutEngine"/> used by
    /// <see cref="CutPrecision.Exact"/> (T-125). Null = exact cutting is unavailable and every row
    /// takes the lossless path, so existing callers keep working unchanged.
    /// </summary>
    public BulkTrimEngine(
        ISplitEngine splitEngine,
        IBulkTrimRequestBuilder requestBuilder,
        IDiskSpaceProbe diskProbe,
        ISmartCutEngine? smartCut)
        : this(splitEngine, requestBuilder, diskProbe, smartCut, null)
    {
    }

    /// <summary>
    /// Full ctor, additionally taking the <see cref="IOriginalDisposer"/> that decides a replaced
    /// original's fate (T-130). It is needed ONLY for <see cref="CutPrecision.Exact"/> combined with
    /// <see cref="OutputMode.ReplaceOriginal"/>: the smart cutter writes beside the source and the result
    /// is then swapped in through <see cref="OriginalReplacer"/>, the same machinery the lossless path
    /// uses. Null = that combination is refused rather than performed unsafely (SPEC-002 I54).
    /// </summary>
    public BulkTrimEngine(
        ISplitEngine splitEngine,
        IBulkTrimRequestBuilder requestBuilder,
        IDiskSpaceProbe diskProbe,
        ISmartCutEngine? smartCut,
        IOriginalDisposer? originalDisposer)
    {
        _splitEngine = splitEngine ?? throw new ArgumentNullException(nameof(splitEngine));
        _requestBuilder = requestBuilder ?? throw new ArgumentNullException(nameof(requestBuilder));
        _diskProbe = diskProbe ?? throw new ArgumentNullException(nameof(diskProbe));
        _smartCut = smartCut;
        _originalDisposer = originalDisposer;
    }

    /// <inheritdoc />
    public async Task<BatchResult> RunAsync(
        IReadOnlyList<BulkTrimItem> items,
        BulkTrimOptions options,
        IProgress<BulkTrimProgress>? progress = null,
        CancellationToken ct = default)
    {
        // 1. Guard — nothing to do.
        if (items is null || items.Count == 0)
        {
            return new BatchResult(BatchOutcome.Completed, Array.Empty<BulkTrimItemResult>());
        }

        var opts = options ?? new BulkTrimOptions();
        var n = items.Count;
        var results = new BulkTrimItemResult?[n];
        var effective = new string[n];
        var overwrite = new bool[n];

        progress?.Report(new BulkTrimProgress(0, n, string.Empty, 0.0, 0.0, BulkTrimPhase.Preflight));

        // 2. Collision pre-resolve (per item, before any run). A resolution failure is isolated to
        //    its own row (Failed) — it never aborts the batch.
        var listed = new ListedVideos(items, opts);
        for (var i = 0; i < n; i++)
        {
            var item = items[i];
            try
            {
                var (eff, ow, skip) = ResolveCollision(item, opts, listed);
                effective[i] = eff;
                overwrite[i] = ow;
                if (skip)
                {
                    results[i] = new BulkTrimItemResult(item, ItemOutcome.Skipped, null, null, NoWarnings);
                }
            }
            catch (Exception ex)
            {
                effective[i] = item.DesiredOutputPath;
                results[i] = new BulkTrimItemResult(item, ItemOutcome.Failed, null, WrapError(ex), NoWarnings);
            }
        }

        // 3. Batch disk pre-flight — block the WHOLE batch before any ffmpeg runs on a knowable
        //    shortfall; unmeasurable drives skip the check (never a false-positive block).
        if (IsBlockedByDiskPreflight(items, effective, results))
        {
            var diskErr = new UserFacingError(
                ErrorCategory.DiskFull,
                "Not enough space to write the outputs — free up space or choose another output folder.",
                string.Empty,
                "Free up space on the output drive, or choose a different output folder.");

            for (var i = 0; i < n; i++)
            {
                results[i] = new BulkTrimItemResult(items[i], ItemOutcome.NotStarted, null, diskErr, NoWarnings);
            }

            return new BatchResult(BatchOutcome.Blocked, Materialize(results));
        }

        // 4. Sequential run — head-to-tail, failure-isolated, cancel-aware.
        var runnableTotal = 0;
        for (var i = 0; i < n; i++)
        {
            if (results[i] is null)
            {
                runnableTotal++;
            }
        }

        var runnableDone = 0;
        var cancelled = false;

        for (var i = 0; i < n; i++)
        {
            if (results[i] is not null)
            {
                continue; // pre-skipped or resolution-failed — already decided.
            }

            // Cancelled BEFORE this row starts → this row (and the rest) never started.
            if (ct.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }

            var item = items[i];
            var fileName = Path.GetFileName(item.InputPath);
            var baseDone = runnableDone;

            // A row's fraction never goes backwards (T-191): an Exact cut that falls back after its head ran (the head held no
            // picture) hands the row to the lossless pass, whose own fraction starts again from 0.
            var rowHighWater = 0.0;
            IProgress<double>? rowProgress = progress is null
                ? null
                : new DelegateProgress<double>(local =>
                {
                    // A NaN says nothing new (Clamp01(NaN) is NaN and Math.Max(NaN, x) is NaN, which would freeze the row at NaN): the
                    // row stays where it was.
                    var clamped = double.IsNaN(local) ? rowHighWater : Math.Max(Clamp01(local), rowHighWater);
                    rowHighWater = clamped;
                    var overall = runnableTotal == 0 ? 0.0 : (baseDone + clamped) / runnableTotal;
                    progress.Report(new BulkTrimProgress(i, n, fileName, clamped, overall, BulkTrimPhase.Item));
                });

            // Declared outside the try so a row the lossless pass skips as a no-op keeps the fallback warning that explains
            // why it was not cut exactly (T-189) — the catch below reads it.
            IReadOnlyList<string> rowWarnings = NoWarnings;

            // T-298: with a list that can change during the run, a new output is written beside its name and takes it only
            // once it is whole, after the list is asked again. Null = the row writes its name itself.
            var staged = opts.Output == OutputMode.NewFile && opts.ListedNow is not null
                ? StagePathFor(effective[i])
                : null;
            var writeTo = staged ?? effective[i];

            try
            {
                var producedExactly = false;

                // T-125: exact cutting honours the requested time by re-encoding ~1 GOP. A source whose
                // codecs cannot be reproduced (an HEVC source since T-189, or a cut already on a keyframe) reports
                // FellBack, and the row takes the ordinary lossless path instead of risking a bad file — announced
                // below, except for the already-on-a-keyframe case.
                // SAFETY (2026-08-30): exact cutting is NOT available when the destination is the user's
                // original. SmartCutEngine finishes with MoveIntoPlace, which File.Delete()s the
                // destination before moving the result in — and under ReplaceOriginal the destination IS
                // the source. That would hard-delete the original with no backup, no Recycle Bin and no
                // restore-on-failure, bypassing the entire verify-then-replace guarantee the lossless path
                // provides (SplitEngine.ReplaceOriginalInPlace). Until the exact path is routed through
                // that same machinery, replace-originals falls back to the lossless cut and SAYS SO --
                // reusing the established FellBack idiom rather than silently doing the dangerous thing.
                // T-130: exact cutting CAN now write over the user's original, because the produced file
                // is swapped in by OriginalReplacer -- the same backup + restore-on-failure + disposer
                // machinery the lossless path uses. SmartCutEngine still finishes with its own
                // delete-then-move, so it must never be handed the source as its destination: it writes
                // to a sibling temp and the swap happens here. Without a disposer there is no safe swap,
                // so the combination stays refused (SPEC-002 I54) rather than performed unsafely.
                var replacingOriginal = opts.Output == OutputMode.ReplaceOriginal;
                if (opts.Precision == CutPrecision.Exact && replacingOriginal && _originalDisposer is null)
                {
                    rowWarnings = new[]
                    {
                        $"{ExactFallbackPrefix} (replacing originals) - cut snapped to the nearest keyframe",
                    };
                }
                else if (opts.Precision == CutPrecision.Exact && _smartCut is not null)
                {
                    // Under ReplaceOriginal the resolved destination IS the input, so cut to a sibling
                    // temp first and swap afterwards.
                    var exactTarget = replacingOriginal ? ExactTempFor(effective[i]) : writeTo;

                    var exact = await _smartCut
                        .CutAsync(item.InputPath, item.IntroEnd, item.OutroStart, exactTarget, rowProgress, ct)
                        .ConfigureAwait(false);

                    if (!exact.FellBack)
                    {
                        if (replacingOriginal)
                        {
                            // Verified-produced, then swapped with a backup kept throughout. A failure
                            // here throws and the row is reported failed with the original untouched --
                            // but the sibling temp must not be left beside the user's video, so sweep it
                            // on the way out.
                            try
                            {
                                new OriginalReplacer(_originalDisposer!).Replace(exactTarget, effective[i]);
                            }
                            catch
                            {
                                TryDeleteTempFile(exactTarget);
                                throw;
                            }
                        }

                        producedExactly = true;
                    }
                    else
                    {
                        if (replacingOriginal)
                        {
                            TryDeleteTempFile(exactTarget); // the lossless pass owns the destination
                        }

                        // The substitution is announced in BOTH modes. An earlier version returned here
                        // before reaching this, so a fell-back row that REPLACED the user's original
                        // completed silently -- they asked for a frame-exact cut, got a keyframe-snapped
                        // one, and it was written over the source. Silence is least acceptable exactly
                        // where the original is destroyed.
                        if (exact.FallbackReason is { } fbReason
                            && (exact.Strategy != SmartCutStrategy.PureCopy || exact.EndSnapped))
                        {
                            // Only worth telling the user when exact was genuinely unavailable - an
                            // already-on-a-keyframe cut is exact either way and needs no note, unless the
                            // end it was asked to keep sits inside a GOP and the lossless cut snaps it (T-224).
                            rowWarnings = new[] { $"{ExactFallbackPrefix} ({fbReason}) - cut snapped to the nearest keyframe" };
                        }
                    }
                }

                if (!producedExactly)
                {
                    var req = await _requestBuilder
                        .BuildAsync(item, writeTo, staged is null && overwrite[i], ct)
                        .ConfigureAwait(false);
                    var splitResult = await _splitEngine.SplitAsync(req, rowProgress, ct).ConfigureAwait(false);
                    if (splitResult?.Warnings is { Count: > 0 } w)
                    {
                        rowWarnings = rowWarnings.Count == 0 ? w : rowWarnings.Concat(w).ToList();
                    }
                }

                if (staged is not null)
                {
                    var published = await PublishAsync(staged, i, items, effective, overwrite[i], opts)
                        .ConfigureAwait(false);
                    effective[i] = published.Name;
                    if (published.Warning is { } leftBehind)
                    {
                        rowWarnings = rowWarnings.Append(leftBehind).ToList();
                    }
                }

                results[i] = new BulkTrimItemResult(
                    item, ItemOutcome.Done, effective[i], null, rowWarnings);
                runnableDone++;
                ReportRowComplete(progress, i, n, fileName, runnableDone, runnableTotal);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // In-flight row cancelled: the engine already swept its temp (a partial is NEVER
                // moved into place); classify this row Cancelled and stop before the next.
                results[i] = new BulkTrimItemResult(item, ItemOutcome.Cancelled, null, null, NoWarnings);
                cancelled = true;
                break;
            }
            catch (NoOpTrimException)
            {
                // Both boundaries collapsed → nothing would be removed → a deliberate skip, not a failure. An Exact row that
                // fell back keeps its fallback warning here (T-189): an HEVC intro inside the first GOP snaps to 0, and
                // without it a caller that reaches the engine without the view model would see a skip with no reason.
                results[i] = new BulkTrimItemResult(item, ItemOutcome.Skipped, null, null, rowWarnings);
                runnableDone++;
                ReportRowComplete(progress, i, n, fileName, runnableDone, runnableTotal);
            }
            catch (SplitException ex)
            {
                // Isolated per row — a mid-run ENOSPC on one large file does not abort a smaller later one.
                results[i] = new BulkTrimItemResult(item, ItemOutcome.Failed, null, MapSplitException(ex), NoWarnings);
                runnableDone++;
                ReportRowComplete(progress, i, n, fileName, runnableDone, runnableTotal);
            }
            catch (Exception ex)
            {
                // Defensive: an IOException / UnauthorizedAccessException from a builder or a collision
                // race must not abort the batch. (OperationCanceledException with a genuinely-cancelled
                // token is handled above; anything else lands here as a Failed row.)
                results[i] = new BulkTrimItemResult(item, ItemOutcome.Failed, null, WrapError(ex), NoWarnings);
                runnableDone++;
                ReportRowComplete(progress, i, n, fileName, runnableDone, runnableTotal);
            }
            finally
            {
                // A published cut has left this name; one that could not be published must not stay beside the videos.
                if (staged is not null)
                {
                    TryDeleteTempFile(staged);
                }
            }
        }

        // 5. Finalize — fill any undecided rows (only happens on cancel) as NotStarted, pick the
        //    batch outcome, and report a terminal progress sample.
        for (var i = 0; i < n; i++)
        {
            results[i] ??= new BulkTrimItemResult(items[i], ItemOutcome.NotStarted, null, null, NoWarnings);
        }

        var ledger = Materialize(results);

        if (!cancelled)
        {
            progress?.Report(new BulkTrimProgress(n, n, string.Empty, 1.0, 1.0, BulkTrimPhase.Running));
        }

        var outcome = ResolveBatchOutcome(ledger, cancelled);
        return new BatchResult(outcome, ledger);
    }

    // --- Collision resolution -----------------------------------------------------------------

    /// <summary>
    /// Resolve one item's effective output path + overwrite flag + skip decision per the options.
    /// Under <see cref="OutputMode.NewFile"/> (the default) a listed video is never a write target, the row's own
    /// source or another one (T-296): a policy that would resolve to one takes an AutoSuffix name instead. That
    /// guard is bypassed - deliberately, and only - for the explicitly opt-in
    /// <see cref="OutputMode.ReplaceOriginal"/>, where the source IS the destination by definition.
    /// </summary>
    private static (string Effective, bool Overwrite, bool Skip) ResolveCollision(
        BulkTrimItem item, BulkTrimOptions opts, ListedVideos listed)
    {
        var inputFull = Path.GetFullPath(item.InputPath);

        // T-121: replace-the-original is a destination choice, not a collision outcome - it wins, and
        // the collision policy is moot (the destination is always taken, by the source itself). The
        // engine still writes to a temp file and only replaces the original after a verified run.
        if (opts.Output == OutputMode.ReplaceOriginal)
        {
            return (inputFull, true, false);
        }

        var desiredFull = Path.GetFullPath(item.DesiredOutputPath);

        switch (opts.Collision)
        {
            case CollisionPolicy.Overwrite:
                if (PathsEqual(desiredFull, inputFull) || listed.Contains(desiredFull))
                {
                    return (ResolveAutoSuffix(item.DesiredOutputPath, listed), false, false);
                }

                return (desiredFull, true, false);

            case CollisionPolicy.Skip:
                if (PathsEqual(desiredFull, inputFull))
                {
                    return (ResolveAutoSuffix(item.DesiredOutputPath, listed), false, false);
                }

                return File.Exists(desiredFull)
                    ? (desiredFull, false, true)
                    : (desiredFull, false, false);

            case CollisionPolicy.AutoSuffix:
            default:
                return (ResolveAutoSuffix(item.DesiredOutputPath, listed), false, false);
        }
    }

    /// <summary>
    /// Every video the user listed: the run's inputs plus <see cref="BulkTrimOptions.ListedInputs"/>, known by full
    /// path and, when the run may write over a file that exists (Overwrite), by the file each names, so another
    /// spelling of one is still listed. The other policies only take names no file has.
    /// </summary>
    private sealed class ListedVideos
    {
        private readonly HashSet<string> _paths = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<(uint, ulong, long, long)> _files = new();

        public ListedVideos(
            IReadOnlyList<BulkTrimItem> items,
            BulkTrimOptions opts,
            IReadOnlyList<string>? addedSince = null,
            bool? byFile = null)
        {
            var replacesFiles = byFile
                ?? (opts.Output == OutputMode.NewFile && opts.Collision == CollisionPolicy.Overwrite);
            foreach (var path in items.Select(i => i.InputPath)
                         .Concat(opts.ListedInputs ?? Array.Empty<string>())
                         .Concat(addedSince ?? Array.Empty<string>()))
            {
                try
                {
                    var full = Path.GetFullPath(path);

                    // A path listed twice (a run's input that is also in the list as it is now) is asked about once.
                    if (_paths.Add(full) && replacesFiles && FileIdentity.Of(full) is { } file)
                    {
                        _files.Add(file);
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    // Not a path Windows can name, so no output can land on it; its own row fails on its own.
                }
            }
        }

        public bool Contains(string fullPath) =>
            _paths.Contains(fullPath) || (_files.Count > 0 && FileIdentity.Of(fullPath) is { } file && _files.Contains(file));
    }

    /// <summary>
    /// Return the first free path at/after <paramref name="desiredPath"/>: the base itself when free,
    /// else <c>&lt;stem&gt;_2&lt;ext&gt;</c>, <c>_3</c>, … Never returns a listed video's path, nor one in
    /// <paramref name="planned"/> (the names the run's other rows have been given).
    /// </summary>
    private static string ResolveAutoSuffix(
        string desiredPath, ListedVideos listed, IReadOnlyCollection<string>? planned = null)
    {
        bool Free(string path) =>
            !File.Exists(path) && !listed.Contains(path)
            && planned?.Contains(path, StringComparer.OrdinalIgnoreCase) != true;

        var full = Path.GetFullPath(desiredPath);
        if (Free(full))
        {
            return full;
        }

        var dir = Path.GetDirectoryName(full) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(full);
        var ext = Path.GetExtension(full);

        for (var suffix = 2; suffix <= 10_000; suffix++)
        {
            var candidate = Path.GetFullPath(Path.Combine(dir, $"{stem}_{suffix}{ext}"));
            if (Free(candidate))
            {
                return candidate;
            }
        }

        throw new SplitException($"Could not find a free output name near '{full}' after 10000 attempts.");
    }

    /// <summary>
    /// The name a new output is written under until it is whole (T-298): <c>.vsj-new-&lt;8 hex&gt;&lt;ext&gt;</c> in
    /// <paramref name="target"/>'s folder, so taking the name is one rename and the container stays the extension's. It
    /// does not grow with the target's name, so a name near the file system's limit still cuts.
    /// </summary>
    private static string StagePathFor(string target) =>
        Path.Combine(
            Path.GetDirectoryName(target) ?? string.Empty,
            ".vsj-new-" + Guid.NewGuid().ToString("N")[..8] + Path.GetExtension(target));

    /// <summary>
    /// Put the whole cut at <paramref name="staged"/> under row <paramref name="row"/>'s name and give the name it took
    /// (T-298). The list is asked now, not when the run started: a video added since is never written over, and the cut
    /// takes a numbered name instead. Without Overwrite no file that has appeared there is written over either.
    /// <para>An output it replaces steps aside under a working name and is deleted only once the cut is in place, so a
    /// refused rename loses neither. A rename onto the old file is not used: Windows refuses it while another program has
    /// that file open, even one that lets the file be deleted. A refusal is waited out; one that lasts fails the row.
    /// <c>Warning</c> names an earlier output that could not be deleted.</para>
    /// </summary>
    private async Task<(string Name, string? Warning)> PublishAsync(
        string staged,
        int row,
        IReadOnlyList<BulkTrimItem> items,
        string[] effective,
        bool overwrite,
        BulkTrimOptions opts)
    {
        // The earlier output while it is stepped aside for the cut; null once it is back under its name, or deleted.
        string? aside = null;

        // Back where it was, unless that is refused too: then it stays aside and the next try begins here.
        void PutBack()
        {
            try
            {
                Rename(aside!, effective[row]);
                aside = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Tried again before the next try, and named in the row's error when none succeeds.
            }
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (aside is not null)
                {
                    Rename(aside, effective[row]);
                    aside = null;
                }

                // Asked on every try: a video can be added while a refusal is waited out.
                var target = effective[row];
                var replace = overwrite;
                var listed = new ListedVideos(items, opts, opts.ListedNow!(), byFile: replace && File.Exists(target));
                if (listed.Contains(target) || (!replace && File.Exists(target)))
                {
                    var planned = effective.Where((_, other) => other != row).ToList();
                    target = ResolveAutoSuffix(items[row].DesiredOutputPath, listed, planned);
                    replace = false;
                }

                if (replace && File.Exists(target))
                {
                    // A read-only output is left as it is, as a delete would leave it; a rename would not.
                    if (File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly))
                    {
                        throw new UnauthorizedAccessException($"Access to the path '{target}' is denied.");
                    }

                    var moved = StagePathFor(target);
                    Rename(target, moved);
                    aside = moved;
                }

                Rename(staged, target);
                var warning = aside is not null && !await TryDeleteSoonAsync(aside).ConfigureAwait(false)
                    ? $"The earlier output could not be deleted and is at '{aside}'."
                    : null;
                return (target, warning);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (aside is not null)
                {
                    PutBack();
                }

                if (attempt < SmartCutEngine.SweepBackoff.Count)
                {
                    await Task.Delay(SmartCutEngine.SweepBackoff[attempt]).ConfigureAwait(false);
                    continue;
                }

                TryDeleteTempFile(staged);
                var left = File.Exists(staged) ? $" The cut could not be removed and is at '{staged}'." : string.Empty;
                var old = aside is null ? string.Empty : $" The earlier output is at '{aside}'.";
                throw new IOException($"Could not write '{effective[row]}': {ex.Message}{old}{left}", ex);
            }
        }
    }

    /// <summary>Delete <paramref name="path"/>, waiting out a program that holds it for a moment. False when it is still there.</summary>
    private static async Task<bool> TryDeleteSoonAsync(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            TryDeleteTempFile(path);
            if (!File.Exists(path))
            {
                return true;
            }

            if (attempt == SmartCutEngine.SweepBackoff.Count)
            {
                return false;
            }

            await Task.Delay(SmartCutEngine.SweepBackoff[attempt]).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The sibling temp an Exact cut writes before it is swapped onto <paramref name="original"/>:
    /// <c>&lt;original&gt;.vsj-exact&lt;ext&gt;</c>, or a numbered one when a file already has that name. The temp is
    /// written over and then deleted or moved, so it never takes a file that is there (T-296).
    /// </summary>
    private static string ExactTempFor(string original)
    {
        var ext = Path.GetExtension(original);
        var temp = original + ".vsj-exact" + ext;
        return File.Exists(temp) ? original + ".vsj-exact-" + Guid.NewGuid().ToString("N")[..8] + ext : temp;
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // --- Disk pre-flight ----------------------------------------------------------------------

    /// <summary>
    /// True when a knowable per-drive shortfall means the whole batch should be blocked before any
    /// ffmpeg runs. Source size is a safe UPPER bound on each output (trimming only removes bytes).
    /// Best-effort: an unmeasurable drive, or an input whose size can't be read, skips that root.
    /// </summary>
    private bool IsBlockedByDiskPreflight(
        IReadOnlyList<BulkTrimItem> items,
        IReadOnlyList<string> effective,
        IReadOnlyList<BulkTrimItemResult?> results)
    {
        var byRoot = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < items.Count; i++)
        {
            if (results[i] is not null)
            {
                continue; // skipped / resolution-failed rows do not run, so exclude them.
            }

            var root = Path.GetPathRoot(effective[i]);
            if (string.IsNullOrEmpty(root))
            {
                continue; // unrooted / unmeasurable → skip this row.
            }

            if (!byRoot.TryGetValue(root, out var list))
            {
                list = new List<int>();
                byRoot[root] = list;
            }

            list.Add(i);
        }

        foreach (var (root, idxs) in byRoot)
        {
            var free = _diskProbe.GetAvailableFreeBytes(root);
            if (free is null)
            {
                continue; // unmeasurable drive → skip (never a false-positive block).
            }

            long required = PreflightMarginBytes;
            var measurable = true;
            foreach (var i in idxs)
            {
                try
                {
                    var len = new FileInfo(items[i].InputPath).Length;
                    if (len > 0)
                    {
                        required += len;
                    }
                }
                catch
                {
                    measurable = false;
                    break;
                }
            }

            if (!measurable)
            {
                continue; // could not size the inputs for this root → skip.
            }

            if (free.Value < required)
            {
                return true; // a clear shortfall on any ready drive blocks the whole batch.
            }
        }

        return false;
    }

    // --- Error mapping ------------------------------------------------------------------------

    /// <summary>Map a <see cref="SplitException"/> to a user-facing error, keeping ffmpeg detail when present.</summary>
    private static UserFacingError MapSplitException(SplitException ex)
    {
        if (!string.IsNullOrEmpty(ex.FullStdErr))
        {
            var tail = ex.FullStdErr.Replace("\r\n", "\n").Split('\n');
            var mapped = FfmpegErrorMapper.Map(tail, ParseFfmpegExit(ex.Message));
            return mapped with { LogFilePath = ex.LogFilePath ?? mapped.LogFilePath, FullText = ex.FullStdErr };
        }

        // Validation-only failure (no ffmpeg run) — surface the friendly message, keep any log path.
        return new UserFacingError(
            ErrorCategory.Unknown,
            ex.Message,
            RawTail: string.Empty,
            Hint: null,
            LogFilePath: ex.LogFilePath,
            FullText: null);
    }

    private static UserFacingError WrapError(Exception ex) =>
        new(ErrorCategory.Unknown, ex.Message, RawTail: string.Empty);

    /// <summary>Recover the ffmpeg exit code from a mapped SplitException message (<c>"… (ffmpeg exit -28)."</c>), else 0.</summary>
    private static int ParseFfmpegExit(string? message)
    {
        var m = Regex.Match(message ?? string.Empty, @"ffmpeg exit (-?\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var code) ? code : 0;
    }

    // --- Progress / finalize helpers ----------------------------------------------------------

    private static void ReportRowComplete(
        IProgress<BulkTrimProgress>? progress, int index, int count, string fileName, int done, int total)
    {
        if (progress is null)
        {
            return;
        }

        var overall = total == 0 ? 1.0 : (double)done / total;
        progress.Report(new BulkTrimProgress(index, count, fileName, 1.0, overall, BulkTrimPhase.Item));
    }

    private static BatchOutcome ResolveBatchOutcome(IReadOnlyList<BulkTrimItemResult> ledger, bool cancelled)
    {
        if (cancelled)
        {
            return BatchOutcome.Cancelled;
        }

        var anyImperfect = false;
        foreach (var r in ledger)
        {
            if (r.Outcome is ItemOutcome.Failed or ItemOutcome.Skipped)
            {
                anyImperfect = true;
                break;
            }
        }

        return anyImperfect ? BatchOutcome.CompletedWithFailures : BatchOutcome.Completed;
    }

    private static IReadOnlyList<BulkTrimItemResult> Materialize(BulkTrimItemResult?[] results)
    {
        var ledger = new BulkTrimItemResult[results.Length];
        for (var i = 0; i < results.Length; i++)
        {
            ledger[i] = results[i]!;
        }

        return ledger;
    }

    private static double Clamp01(double v) => v < 0.0 ? 0.0 : v > 1.0 ? 1.0 : v;

    /// <summary>
    /// A minimal synchronous <see cref="IProgress{T}"/> — invokes the handler inline on the reporting
    /// thread (Core has no UI context to marshal to; the App passes a context-marshalling reporter
    /// downstream). Mirrors <c>SplitEngine.SyncProgress</c>.
    /// </summary>
    private sealed class DelegateProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;

        public DelegateProgress(Action<T> handler) => _handler = handler;

        public void Report(T value) => _handler(value);
    }
}
