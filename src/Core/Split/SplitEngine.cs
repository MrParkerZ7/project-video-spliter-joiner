using System.Globalization;
using System.Text.RegularExpressions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Media;

namespace VideoSplitJoiner.Core.Split;

/// <summary>
/// Splits a media file into contiguous segments at keyframe-snapped cut points, using
/// lossless stream-copy (<c>-c copy</c>) — near-instant, no quality loss.
/// </summary>
public interface ISplitEngine
{
    /// <summary>
    /// Split <paramref name="req"/>'s input at its cut points. Probes the file, validates and
    /// snaps the cuts to keyframes, and extracts N segments via the segment muxer (single copy
    /// pass; one run a part for a <c>.wmv</c>, T-337), preserving ALL streams. Reports progress 0..1. Cancellation removes any partially
    /// written final output. Throws <see cref="SplitException"/> for a genuinely invalid request
    /// (missing input, unwritable dir, no valid cuts, refused overwrite).
    /// <paramref name="status"/> (optional, T-044) receives a stage transition as the engine enters
    /// each real phase: Preparing → Splitting → Finalizing → Done — synced to the actual work, never
    /// a timer. The numeric <paramref name="progress"/> channel is unchanged.
    /// <paramref name="partProgress"/> (optional, T-069) receives per-part samples as each part is
    /// written — the current 1-based part index, the total part count, and that part's local 0..1
    /// fraction. Both split paths report it: the per-segment subset path from its natural loop, the
    /// fast single-pass muxer path DERIVED from the ffmpeg time it already parses (no extra passes).
    /// Additive — the overall <paramref name="progress"/> and staged <paramref name="status"/>
    /// channels are unchanged.
    /// </summary>
    Task<SplitResult> SplitAsync(
        SplitRequest req,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        IProgress<OperationStatus>? status = null,
        IProgress<PartProgress>? partProgress = null);
}

/// <inheritdoc cref="ISplitEngine" />
public sealed class SplitEngine : ISplitEngine
{
    private readonly IFfmpegRunner _runner;
    private readonly IMediaProbe _probe;
    private readonly ISeekLandingProbe? _landing; // T-237: MediaProbe is one; a probe that is not leaves an MP4 seek at the keyframe, as before
    private readonly IHeadKeyframeProbe? _keyframeTimes; // T-371: the decoding times a scan already holds (Matroska, fragmented MP4, FLV)
    private readonly IClipClockProbe? _clocks; // T-448: where a transport or program stream's clock breaks
    private readonly IKeyframePacketProbe? _packets; // T-330: which video packet each keyframe is, for an AVI the muxer cannot time
    private readonly IHiddenEdgesProbe? _edges; // T-348: what an MP4 or QuickTime file hides at its end, and in its sound
    private readonly ICutKeyframeProbe? _cuts; // T-378: what a cut on a keyframe leaves behind, from its bytes
    private readonly IEditPiecesProbe? _pieces; // T-349: where a video put together from several pieces can be cut
    private readonly IClipContentProbe? _contents; // T-425: how much of the source is there
    private readonly ErrorLogWriter _logWriter;
    private readonly IDiskSpaceProbe _diskProbe;
    private readonly IOriginalDisposer _originalDisposer;

    /// <summary>How the temp sweep waits between tries (T-295); a test replaces it.</summary>
    internal Func<TimeSpan, Task> SweepDelay { get; set; } = Task.Delay;

    /// <summary>Create the engine over the T-002 runner and T-003 probe.</summary>
    public SplitEngine(IFfmpegRunner runner, IMediaProbe probe)
        : this(runner, probe, new ErrorLogWriter())
    {
    }

    /// <summary>
    /// Create the engine with an explicit <see cref="IOriginalDisposer"/> — the app's composition root
    /// uses this to opt a replaced original into the Recycle Bin (T-122) without needing to construct
    /// Core's internal default probes.
    /// </summary>
    public SplitEngine(IFfmpegRunner runner, IMediaProbe probe, IOriginalDisposer originalDisposer)
        : this(runner, probe, new ErrorLogWriter(), new DriveInfoDiskSpaceProbe(), originalDisposer)
    {
    }

    /// <summary>
    /// Create the engine with an explicit <see cref="ErrorLogWriter"/> (used by tests to redirect the
    /// full-error log to a temp directory).
    /// </summary>
    public SplitEngine(IFfmpegRunner runner, IMediaProbe probe, ErrorLogWriter logWriter)
        : this(runner, probe, logWriter, new DriveInfoDiskSpaceProbe(), new KeepOriginalBackupDisposer())
    {
    }

    /// <summary>
    /// Full ctor with an explicit <see cref="IDiskSpaceProbe"/> — tests inject a fake to drive the
    /// SPEC-001 I31 DiskFull / unmeasurable-drive branches of the disk pre-flight deterministically.
    /// </summary>
    public SplitEngine(IFfmpegRunner runner, IMediaProbe probe, ErrorLogWriter logWriter, IDiskSpaceProbe diskProbe)
        : this(runner, probe, logWriter, diskProbe, new KeepOriginalBackupDisposer())
    {
    }

    /// <summary>
    /// Full ctor, additionally taking the <see cref="IOriginalDisposer"/> that decides the fate of an
    /// original's backup after a replace-in-place write (T-122). The app injects a Recycle-Bin
    /// implementation so a replaced original stays recoverable; Core defaults to KEEPING the backup.
    /// </summary>
    public SplitEngine(
        IFfmpegRunner runner,
        IMediaProbe probe,
        ErrorLogWriter logWriter,
        IDiskSpaceProbe diskProbe,
        IOriginalDisposer originalDisposer)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _landing = probe as ISeekLandingProbe;
        _keyframeTimes = probe as IHeadKeyframeProbe;
        _clocks = probe as IClipClockProbe;
        _packets = probe as IKeyframePacketProbe;
        _edges = probe as IHiddenEdgesProbe;
        _cuts = probe as ICutKeyframeProbe;
        _pieces = probe as IEditPiecesProbe;
        _contents = probe as IClipContentProbe; // one that cannot say leaves a short part unsaid
        _logWriter = logWriter ?? throw new ArgumentNullException(nameof(logWriter));
        _diskProbe = diskProbe ?? throw new ArgumentNullException(nameof(diskProbe));
        _originalDisposer = originalDisposer ?? throw new ArgumentNullException(nameof(originalDisposer));
    }

    /// <summary>
    /// T-346 (SPEC-001 I95): why no cut of <paramref name="inputPath"/> can be written under its own name, naming the track, or
    /// null. The screens ask it as a file is loaded, so the refusal is made before Run; <see cref="SplitAsync"/> asks it too.
    /// </summary>
    public static string? TrackRefusal(MediaInfo info, string inputPath) => PartMuxer.For(info, OutputExtensionOf(inputPath)).Refusal;

    /// <summary>True when the probe this engine was built over can say where a seek lands (<see cref="ISeekLandingProbe"/>), so an MP4 or QuickTime part's seek is aimed where it lands on its keyframe (T-237); pinned for the production graph, because false is silent.</summary>
    internal bool SeekLandingActive => _landing is not null;

    /// <inheritdoc />
    public async Task<SplitResult> SplitAsync(
        SplitRequest req,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        IProgress<OperationStatus>? status = null,
        IProgress<PartProgress>? partProgress = null)
    {
        ArgumentNullException.ThrowIfNull(req);
        ValidateRequestShape(req);

        // T-044: entering the prepare phase — probe + cut-point planning/snapping.
        // T-093: enrich the detail so the Preparing stage reads "Preparing — scanning keyframes…"
        // rather than a bare "Preparing…". No numeric fraction is reported here, so the operation VM
        // keeps IsIndeterminate = true and the bar shows the busy pulse (never a frozen 0%).
        status?.Report(new OperationStatus("Preparing", "scanning keyframes…"));

        // --- Probe the input for duration + keyframes (via T-003, which uses T-002). ---
        // T-093: ProbeAsync is a metadata-only query (-show_streams/-show_format, no packet or frame
        // decode). T-193: it is also cached per file version by MediaProbe, so after the load's probe of the
        // same unchanged file this is a cache hit and Preparing starts no ffprobe for it.
        var probeResult = await _probe.ProbeAsync(req.InputPath, ct).ConfigureAwait(false);
        if (probeResult is not ProbeResult.ProbeSucceeded ok)
        {
            var reason = probeResult is ProbeResult.ProbeFailed f ? f.Reason : "unknown probe error";
            throw new SplitException($"Cannot split '{req.InputPath}': {reason}");
        }

        var duration = ok.Info.Duration;

        // T-346 (SPEC-001 I95): the muxer the parts are written with; a source no muxer of their name can hold is refused here,
        // before anything is read or written.
        var writer = PartMuxer.For(ok.Info, GetOutputExtension(req));
        if (writer.Refusal is { } refusal)
        {
            throw new SplitException(refusal);
        }

        // T-093: the heavy keyframe scan. With MediaProbe's in-flight dedup + shared cache (see
        // MediaProbe.GetKeyframesAsync), the load-time background scan the UI already kicked off is
        // REUSED here — this call awaits that running scan or hits its cached result rather than
        // launching a SECOND full ffprobe pass. Zero redundant scan when the UI already has (or is
        // computing) the keyframes.
        var (keyframes, copyStart) = await _probe.GetKeyframesAndCopyStartAsync(req.InputPath, ct).ConfigureAwait(false);
        var averageGop = _probe.AverageGop(keyframes);

        // T-340: where the segment muxer's time base starts, null when no keyframe is known.
        copyStart = keyframes.Count == 0 ? null : copyStart ?? keyframes[0];

        // T-348: what the source's edit list hides. A keyframe in a hidden end is no place to cut: the part from it would show nothing.
        var edges = await HiddenEdgesAsync(req.InputPath, ok.Info, ct).ConfigureAwait(false);
        var cutKeyframes = edges?.HiddenFrom is { } hiddenFrom ? keyframes.Where(k => k < hiddenFrom).ToList() : keyframes;

        // --- Plan (pure): validate cuts, snap, build contiguous ranges. ---
        var plan = SplitPlanner.Plan(
            duration,
            req.CutPoints,
            cutKeyframes,
            _probe.SnapToNearestKeyframe,
            averageGop,
            index => ResolveOutputPath(req, index),
            ok.Info.TimelineStart);

        // T-049: resolve which contiguous parts the caller actually wants written. null selection =
        // ALL parts (today's behaviour, the fast muxer path). A strict SUBSET keeps each part's
        // ORIGINAL 1-based index (so a selected middle part is still …_part02) and is extracted via
        // the per-segment -ss/-to copy path — unselected parts are never written.
        var (selected, isFullSet) = ResolveSelectedSegments(req, plan);

        // The end of the file — used so the FINAL selected part extracts to EOF (omit -to).
        var fileDuration = duration;

        // --- T-273 (SPEC-001 I38): refuse a pattern that gives two SELECTED parts one file, before anything is written. ---
        // Each move would replace the part moved before it, leaving one file while the result lists every part. Overwrite
        // does not make it valid. One selected part with a literal name (no {index}) is fine: the Bulk Cut kept-middle
        // request is exactly that.
        EnsureSelectedOutputNamesDiffer(req, selected);

        // --- T-349: refuse a cut at a time that names two places of the file, before anything is written. ---
        var pieceWarnings = await CheckPiecesAsync(req, ok.Info, keyframes, plan, selected, ct).ConfigureAwait(false);

        // --- T-448: refuse a part that cannot be cut across a broken clock, before anything is written, and say what a part keeps of one. ---
        var clockStep = await ClockStepAsync(_keyframeTimes, req.InputPath, ok.Info, ct).ConfigureAwait(false);
        var clockPlan = await CheckClockAsync(req, ok.Info, keyframes, selected, plan.Segments.Count, clockStep, ct).ConfigureAwait(false);

        // --- Refuse to clobber existing outputs unless Overwrite (only the SELECTED outputs). ---
        if (!req.Overwrite)
        {
            foreach (var seg in selected)
            {
                if (File.Exists(seg.Planned.OutputPath))
                {
                    throw new SplitException(
                        $"Output '{seg.Planned.OutputPath}' already exists. Pass Overwrite=true to replace existing segments.");
                }
            }
        }

        Directory.CreateDirectory(req.OutputDir);

        // --- Pre-flight: fail early + friendly if the output drive clearly can't hold the result. ---
        // A stream-copy split writes ~the input's bytes back out (segments sum to the source size).
        // If the output drive's free space is knowable and clearly below that, stop now with the
        // DiskFull message rather than letting ffmpeg fail mid-write with exit -28 and a confusing
        // tail. Best-effort: any inability to measure (unknown drive, exception) skips the check.
        EnsureEnoughFreeSpace(req.InputPath, req.OutputDir);

        // --- Extract to a temp dir first, then move each into place (cancel-safe). ---
        var tempDir = Path.Combine(req.OutputDir, ".vsj-split-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            // T-044: entering the ffmpeg pass. Report the count of parts actually being written.
            var partCount = selected.Count;
            status?.Report(new OperationStatus(
                "Splitting",
                partCount == 1 ? "1 part" : $"{partCount} parts"));

            // T-049 routing: the full contiguous set → the single-pass segment muxer (unchanged fast
            // path). A strict SUBSET → the per-segment -ss/-to copy path, one ffmpeg run per selected
            // part, so ONLY the chosen ranges are written. T-375: but for an AVI that cannot be sought, whose subset the muxer writes.
            // T-219: both paths convert the plan's source timestamps to ffmpeg's time base from the probe made above
            // (the muxer by the first keyframe, the per-segment seek by the format's start_time).
            // T-337: not the muxer for an ASF file. The muxer cuts on no packet without a presentation time, and a .wmv with a video
            // delay (Windows' own encoder writes one) has none, so it came out as one file. Without a keyframe list (sound only, a cover
            // stored before the video) a part cannot be cut at one, and the muxer is still the better of the two.
            var warnings = new List<string>(plan.Warnings.Concat(pieceWarnings).Concat(clockPlan.Warnings));
            // T-391 (SPEC-001 I88): said once, whichever path writes the parts. T-346: by the muxer that writes them.
            var extension = writer.WrittenAs;
            // T-444 (SPEC-001 I92): a DVD's navigation track is among them, and is said in its own words.
            var navigation = SplitArgsBuilder.LeftOutNavigation(ok.Info, extension).Count;
            if (SplitArgsBuilder.LeftOutTracks(ok.Info, extension).Count > navigation)
            {
                warnings.Add(SplitArgsBuilder.IsQuickTimeName(extension) ? MetadataTracksWarning : DataTracksWarning);
            }

            if (navigation > 0)
            {
                warnings.Add(SplitArgsBuilder.NavigationNote);
            }

            // T-441 (SPEC-001 I91): a sound of no known codec that the part cannot take.
            if (SplitArgsBuilder.LeftOutSounds(ok.Info, extension).Count > 0)
            {
                warnings.Add(UnreadSoundWarning);
            }

            if (writer.LosesCover)
            {
                warnings.Add(CoverPictureWarning);
            }

            var hidden = HiddenIn(req, ok.Info, copyStart, edges, selected, plan.Segments.Count, warnings);
            // T-371: the muxer starts a part at its keyframe's place in the file, after sound shown up to one lag later, so a set with a
            // cut that lags is written one run a part, when every part's seek can be settled first. T-372: so is a set with a cut whose
            // keyframe has leading pictures, which the muxer puts in the next part, where they cannot be decoded.
            var settled = new Dictionary<TimeSpan, SettledAim>();
            // T-451: nor where one clock's pause moves the sound of all that is read past it: a sought part starts after it.
            // T-346: nor where a chapter track is left out: the segment muxer writes no chapters, a part written on its own does.
            var muxer = isFullSet && writer.ChapterTracks.Count == 0
                && (keyframes.Count == 0 || !SplitArgsBuilder.IsAsfContainer(ok.Info.Container))
                && !clockPlan.OneRunAPart
                && !await ReroutesFullSetAsync(req, ok.Info, keyframes, plan, settled, warnings, ct).ConfigureAwait(false)
                && !await CutsAfterALongStillAsync(req.InputPath, ok.Info, plan.InteriorSnappedCuts, ct).ConfigureAwait(false);
            // T-375: an AVI that cannot be sought is read from its start by the muxer; a part not selected stays in the temp folder.
            muxer = muxer || await CannotSeekAviAsync(req.InputPath, ok.Info, keyframes, selected, ct).ConfigureAwait(false);
            // T-391: the muxer puts a QuickTime timecode track, which is one sample at the start, into the first part alone.
            if (muxer && selected.Count > 1 && SplitArgsBuilder.IsQuickTimeName(writer.WrittenAs)
                && ok.Info.UnreadableExtras?.Any(SplitArgsBuilder.IsTimecodeTrack) == true)
            {
                warnings.Add(FirstPartTimecodeWarning);
            }
            // T-378: pictures a cut may cost are said, never lost silently. One warning says it for the whole split.
            if (!warnings.Contains(UncheckedSetWarning)
                && await LostPicturesAsync(req, ok.Info, keyframes, selected, ct).ConfigureAwait(false) is { } lost)
            {
                warnings.Add(lost);
            }

            // T-425 (SPEC-001 I90): a source that holds less than it states gives a short part with exit 0, so the part is said to
            // be short. Held against the range asked for, not the snapped one: such a file has no keyframe past where it stops, so a
            // cut there snaps back to before it, and what is there past that keyframe is not in the part either. Asked before
            // anything is cut: under a replaced original the parts then take the source's name.
            var ranges = selected
                .Select(s => new SourceContent.CutRange(
                    req.NamingPatternIsLiteral ? null : s.OneBasedIndex,
                    req.Asked?.From ?? s.Planned.RequestedStart,
                    req.Asked is { } asked ? asked.To : s.Planned.RequestedEnd,
                    s.Planned.SnappedEnd))
                .ToList();
            if (await SourceContent.ShortCutNoteAsync(_contents, req.InputPath, ok.Info, ranges, ct).ConfigureAwait(false) is { } cutShort)
            {
                warnings.Add(cutShort);
            }

            // T-449 (SPEC-001 I94): a part of the first stretch at a time a later one holds too is not sought. The muxer, which
            // reads the file from its start, writes it, in a pass of its own; the other selected parts are sought.
            var read = muxer ? new List<SelectedSegment>() : selected.Where(s => clockPlan.FromStart.Contains(s.OneBasedIndex)).ToList();
            var sought = muxer ? new List<SelectedSegment>() : selected.Except(read).ToList();
            var produced = new List<(PlannedSegment Planned, string TempFile)>(selected.Count);
            if (muxer)
            {
                produced.AddRange(await ExtractViaSegmentMuxer(
                    req, plan, selected, ok.Info, copyStart, hidden, duration, clockStep, clockPlan.StrayPast, tempDir, null,
                    clockPlan.FromStart.Count > 0 ? warnings : null, progress, partProgress, ct).ConfigureAwait(false));
            }

            for (var i = 0; i < read.Count; i++)
            {
                // Each pass names its files by number, so each has a folder of its own.
                var folder = Directory.CreateDirectory(Path.Combine(tempDir, $"read{i}")).FullName;
                produced.AddRange(await ExtractViaSegmentMuxer(
                    req, plan, new[] { read[i] }, ok.Info, copyStart, hidden, duration, clockStep, clockPlan.StrayPast, folder,
                    warnings, null, Portion(progress, (double)i / selected.Count, (double)(i + 1) / selected.Count), partProgress, ct)
                    .ConfigureAwait(false));
            }

            if (sought.Count > 0)
            {
                produced.AddRange(await ExtractSelectedPerSegment(
                    req, sought, plan.Segments.Count, fileDuration, ok.Info, keyframes, hidden, settled, warnings,
                    clockStep, clockPlan.StrayPast, tempDir, Portion(progress, (double)read.Count / selected.Count, 1), partProgress, ct)
                    .ConfigureAwait(false));
            }

            produced = produced.OrderBy(p => p.Planned.SnappedStart).ToList();

            // T-044: ffmpeg finished — entering the finalize phase (temp→move + verify each segment).
            status?.Report(new OperationStatus("Finalizing"));

            var moved = MoveTempSegmentsIntoPlace(tempDir, produced, req.InputPath, out var originalBinned, ct);

            progress?.Report(1.0);
            status?.Report(new OperationStatus("Done", null, 1.0));
            return new SplitResult(moved, warnings) { OriginalBinned = originalBinned };
        }
        finally
        {
            // T-295: a part can still be held for a moment after a cancel.
            await TempSweep.DeleteAsync(tempDir, SweepDelay).ConfigureAwait(false);
        }
    }

    /// <summary>How the source's hidden footage is kept out of the parts.</summary>
    /// <param name="KeepStart">The first part keeps its timestamps, so what is before the file's start stays hidden (T-341, T-348).</param>
    /// <param name="Until">The source time the last part ends at, or null: it runs to the end of the file.</param>
    private readonly record struct Hidden(bool KeepStart, TimeSpan? Until);

    /// <summary>What an MP4 or QuickTime source's edit list hides (T-348), or null: another container, or it cannot be said.</summary>
    private async Task<HiddenEdges?> HiddenEdgesAsync(string path, MediaInfo info, CancellationToken ct) =>
        _edges is null || !SplitArgsBuilder.IsMovContainer(info.Container)
            ? null
            : await AskAsync(() => _edges.GetHiddenEdgesAsync(path, info.StartTime + info.Duration, ct)).ConfigureAwait(false);

    /// <summary>
    /// T-348: what the source hides, and what of it the parts can hide as well; the rest is said in <paramref name="warnings"/>. An MP4
    /// or QuickTime edit list is the only thing that hides footage: before the start (pictures T-341, sound alone here), and after the end,
    /// where the last part's picture is then ended on the first hidden picture's time. A video that is also delayed by an empty edit keeps showing
    /// what it hides between 0 and its start, which no muxer option can express.
    /// </summary>
    private static Hidden HiddenIn(
        SplitRequest req,
        MediaInfo info,
        TimeSpan? copyStart,
        HiddenEdges? edges,
        IReadOnlyList<SelectedSegment> selected,
        int planPartCount,
        List<string> warnings)
    {
        var ext = GetOutputExtension(req);
        var keepStart = SplitArgsBuilder.HidesItsFirstPictures(info, copyStart, ext);
        var first = selected.Any(s => s.OneBasedIndex == 1);
        var last = selected.Any(s => s.OneBasedIndex == planPartCount);

        if (first && info.VideoStreams.Count > 0 && info.VideoStreams[0].StartTime is { } videoStart
            && SplitArgsBuilder.HidesPicturesBeforeItsStart(info, copyStart))
        {
            var shown = videoStart - (copyStart!.Value > TimeSpan.Zero ? copyStart.Value : TimeSpan.Zero);
            // Under one frame there is nothing to see.
            var frame = info.VideoStreams[0].FrameRate is > 0 and var fps ? TimeSpan.FromSeconds(1 / fps) : TimeSpan.FromSeconds(0.04);
            if (shown >= frame && videoStart >= frame)
            {
                warnings.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Part 1 also shows about {shown.TotalSeconds:0.###} s that the video hides before its start: it starts late, and the hidden pictures cannot stay hidden."));
            }
        }

        if (edges is null)
        {
            return new Hidden(keepStart, null);
        }

        keepStart |= edges.SoundBeforeStart && SplitArgsBuilder.HidesHiddenFootage(ext);

        return new Hidden(keepStart, last ? edges.HiddenFrom : null);
    }

    /// <summary>
    /// T-349 (SPEC-001 I87): an MP4 or QuickTime video whose edit list plays several pieces of its media. Beside a joint one time can name
    /// two places, and neither the segment muxer nor a seek can be told which is meant, so a cut there is refused with the nearest places
    /// that can be cut: moved quietly, it could fall together with another cut and change which part a number names. Only the cuts a
    /// written part starts or ends on are looked at. A part over a joint is written whole, but shows what the video hides there: that is
    /// the returned warning.
    /// </summary>
    private async Task<IReadOnlyList<string>> CheckPiecesAsync(
        SplitRequest req,
        MediaInfo info,
        IReadOnlyList<TimeSpan> keyframes,
        SplitPlan plan,
        IReadOnlyList<SelectedSegment> selected,
        CancellationToken ct)
    {
        var path = req.InputPath;
        if (_pieces is null || keyframes.Count == 0 || !SplitArgsBuilder.IsMovContainer(info.Container) || !_pieces.HasSeveralPieces(path))
        {
            return Array.Empty<string>();
        }

        if (await AskAsync(() => _pieces.GetEditPiecesAsync(path, ct)).ConfigureAwait(false) is not { } pieces)
        {
            throw new SplitException(
                "This video is put together from several pieces of footage, and where it can be cut could not be read. Nothing was written. Try again.");
        }

        string At(TimeSpan source) => (source - info.TimelineStart).TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture) + " s";
        var places = pieces.CleanKeyframes.Where(k => !SplitPlanner.SnapsToFileStart(k, keyframes)).ToList();
        for (var i = 0; i < plan.InteriorSnappedCuts.Count; i++)
        {
            // Cut i ends part i + 1 and starts part i + 2.
            var cut = plan.InteriorSnappedCuts[i];
            if (!selected.Any(s => s.OneBasedIndex == i + 1 || s.OneBasedIndex == i + 2)
                || places.Any(p => (p - cut).Duration() <= SeekAim.LandingTolerance))
            {
                continue;
            }

            if (places.Count == 0)
            {
                throw new SplitException(
                    "This video cannot be split without re-encoding: it is put together from several pieces of footage that overlap in the file, and no place in it can be cut cleanly.");
            }

            var nearest = new[]
            {
                places.Where(p => p < cut).Select(At).LastOrDefault(),
                places.Where(p => p > cut).Select(At).FirstOrDefault(),
            };
            var asked = At(cut - plan.Segments[i + 1].StartDelta);
            var keyframe = asked == At(cut) ? string.Empty : $" (its nearest keyframe is at {At(cut)})";
            throw new SplitException(
                $"Cannot cut at {asked}{keyframe}: this video is put together from several pieces of footage, and they overlap in the file there. Move the cut to {string.Join(" or to ", nearest.Where(n => n is not null))}.");
        }

        var warnings = new List<string>();
        foreach (var part in selected)
        {
            var hidden = pieces.HiddenBetween
                .Where(t => (part.OneBasedIndex == 1 || t >= part.Planned.SnappedStart) && (part.IsFinalPart || t < part.Planned.SnappedEnd))
                .ToList();
            if (hidden.Count > 0)
            {
                // A literal name is one kept part (a Bulk Cut row), which has no number on screen.
                var name = req.NamingPatternIsLiteral ? "The kept part" : $"Part {part.OneBasedIndex.ToString(CultureInfo.InvariantCulture)}";
                warnings.Add(
                    $"{name} may stutter and show footage the video hides, near {At(hidden[0])}: pieces of the video meet there.");
            }
        }

        return warnings;
    }

    /// <summary>
    /// One contiguous part chosen for extraction (T-049): the planned segment plus its ORIGINAL
    /// 1-based index in the full plan and whether it is the plan's LAST part (extracts to EOF).
    /// Keeping the original index means a selected middle part is still named <c>…_part02</c>.
    /// </summary>
    private readonly record struct SelectedSegment(PlannedSegment Planned, int OneBasedIndex, bool IsFinalPart);

    /// <summary>
    /// T-273 (SPEC-001 I38): throw when two SELECTED parts render to the same output path (compared as the Windows file
    /// system does, case ignored) — a naming pattern with no <c>{index}</c> and more than one part. Runs before the overwrite
    /// check, the output folder's creation, the disk pre-flight and the temp dir, so a refused request writes nothing.
    /// </summary>
    private static void EnsureSelectedOutputNamesDiffer(SplitRequest req, IReadOnlyList<SelectedSegment> selected)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var seg in selected)
        {
            if (!seen.Add(seg.Planned.OutputPath))
            {
                var pattern = string.IsNullOrWhiteSpace(req.NamingPattern) ? SplitRequest.DefaultNamingPattern : req.NamingPattern;
                throw new SplitException(
                    $"The naming pattern '{pattern}' gives more than one part the same file name " +
                    $"('{Path.GetFileName(seg.Planned.OutputPath)}'). Add {{index}} to it.");
            }
        }
    }

    /// <summary>
    /// Resolve the caller's <see cref="SplitRequest.SelectedSegmentIndices"/> against the computed
    /// plan (T-049). Returns the ordered list of selected parts (each keeping its ORIGINAL 1-based
    /// index / output path) and a flag telling whether that set is the full contiguous plan (which
    /// stays on the fast segment-muxer path, but for an ASF file). A null selection = all segments. A non-null selection is
    /// deduped and clamped to the planned range; an empty (non-null) selection — or one that clamps to
    /// nothing — is rejected.
    /// </summary>
    private static (IReadOnlyList<SelectedSegment> Selected, bool IsFullSet) ResolveSelectedSegments(
        SplitRequest req,
        SplitPlan plan)
    {
        var n = plan.Segments.Count;

        IReadOnlyList<int> wantedIndices;
        if (req.SelectedSegmentIndices is null)
        {
            // null = all parts, 1..N.
            wantedIndices = Enumerable.Range(1, n).ToList();
        }
        else if (req.SelectedSegmentIndices.Count == 0)
        {
            throw new SplitException(
                "No segments selected — select at least one part to export, or pass a null selection to export all.");
        }
        else
        {
            wantedIndices = req.SelectedSegmentIndices;
        }

        // Keep the distinct, in-range indices in plan order (1-based), building each SelectedSegment.
        var wanted = new HashSet<int>(wantedIndices);
        var selected = new List<SelectedSegment>(n);
        for (var i = 0; i < n; i++)
        {
            var oneBased = i + 1;
            if (wanted.Contains(oneBased))
            {
                selected.Add(new SelectedSegment(plan.Segments[i], oneBased, IsFinalPart: oneBased == n));
            }
        }

        if (selected.Count == 0)
        {
            throw new SplitException(
                "None of the selected segment indices fall within the planned parts — nothing to write.");
        }

        var isFullSet = selected.Count == n;
        return (selected, isFullSet);
    }

    /// <summary>
    /// T-375: true when an AVI cannot be sought to the end of itself: it has no index (an interrupted recording), or one that stops early.
    /// Its demuxer then reads on from wherever it is, so a part cut with an input seek started seconds early and was reported done. Asked
    /// of the last two keyframes after the first, and only when a selected part needs a seek: a file that cannot be sought answers every
    /// seek from one place, which two keyframes cannot both be. A seek that cannot be checked counts as one that fails, since reading the
    /// file from its start is right either way, only slower.
    /// </summary>
    private async Task<bool> CannotSeekAviAsync(
        string path, MediaInfo info, IReadOnlyList<TimeSpan> keyframes, IReadOnlyList<SelectedSegment> selected, CancellationToken ct)
    {
        // A part that starts at or before the first keyframe is read from the file's start and seeks nothing.
        if (_landing is null || !SplitArgsBuilder.IsAviContainer(info.Container) || keyframes.Count == 0
            || selected.All(s => s.Planned.SnappedStart <= keyframes[0]))
        {
            return false;
        }

        foreach (var keyframe in keyframes.Skip(1).TakeLast(2))
        {
            var landed = await SeekAim.LandingAsync(_landing, path, keyframe, ct).ConfigureAwait(false);
            if (landed is null || (landed.Value - keyframe).Duration() > SeekAim.LandingTolerance)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The full-set fast path: one single-pass segment-muxer command writes every contiguous part into
    /// <paramref name="tempDir"/> as part000, part001, … which are then mapped in plan order onto the planned
    /// destinations. T-375: it also writes the subset of an AVI that cannot be sought: every part is written, and only the
    /// <paramref name="selected"/> ones are handed on and reported. T-449: with <paramref name="aloneWarnings"/> it writes one
    /// part of a time two stretches of a restarted clock hold, cut at that part's own cuts, and says there what it has to.
    /// T-451: with <paramref name="restartedWarnings"/>, a split into all parts with a cut at a time two stretches hold, each
    /// part is held against its cut the same way. T-219: the boundaries are handed to the muxer in its own time base
    /// (<see cref="ToMuxerSegmentTimes"/>) with a half-frame tolerance (<see cref="HalfFrameDelta"/>), so on a
    /// B-frame source or one whose video does not start at 0 every part starts on its planned keyframe. (A cut on
    /// the first keyframe would convert to 0, which the muxer does not cut at; the planner
    /// drops such a cut, SPEC-001 I7, so no boundary at 0 reaches the muxer: T-233.) <paramref name="copyStart"/> is the time a
    /// stream copy of the video starts at, null when no keyframe is known: it is where the muxer's time base starts (T-340).
    /// </summary>
    private async Task<IReadOnlyList<(PlannedSegment Planned, string TempFile)>> ExtractViaSegmentMuxer(
        SplitRequest req,
        SplitPlan plan,
        IReadOnlyList<SelectedSegment> selected,
        MediaInfo info,
        TimeSpan? copyStart,
        Hidden hidden,
        TimeSpan duration,
        TimeSpan? clockStep,
        TimeSpan? strayPast,
        string tempDir,
        List<string>? aloneWarnings,
        List<string>? restartedWarnings,
        IProgress<double>? progress,
        IProgress<PartProgress>? partProgress,
        CancellationToken ct)
    {
        var ext = GetOutputExtension(req);
        // T-222: ffmpeg expands every percent sign of this pattern, so the folder's own are escaped; the parts are still
        // read back below by their real names in the real folder.
        var tempPattern = SplitArgsBuilder.SegmentPattern(tempDir, ext);

        // T-340: the muxer counts from the first packet it is handed, and a stream copy drops the video before its first keyframe. That is
        // the video's start on most files, but a recording can start between two keyframes, and an MP4 can hide its first keyframe before 0.
        // First in the file, not the smallest time: they differ when the clock starts again inside it (two recordings joined).
        var video = info.VideoStreams.Count > 0 ? info.VideoStreams[0] : null;
        var origin = video is null ? info.StartTime : copyStart ?? video.StartTime ?? info.StartTime;

        // T-449: with a warnings list, the muxer writes one part alone, of a time two stretches hold. It is given that part's own
        // cuts only: it takes one keyframe a cut, so a cut before it that the first stretch has no keyframe at would push this
        // one on. The part is then the second file, and the muxer lists where it starts.
        var alone = aloneWarnings is null ? (SelectedSegment?)null : selected[0];
        // T-451: the first part has no cut to start at, so it is the muxer's first file and its end is the one cut.
        var wanted = alone is { OneBasedIndex: 1 } ? 0 : 1;
        IReadOnlyList<TimeSpan> cuts = alone is not { } only ? plan.InteriorSnappedCuts
            : only.OneBasedIndex == 1 ? new[] { only.Planned.SnappedEnd }
            : only.IsFinalPart ? new[] { only.Planned.SnappedStart }
            : new[] { only.Planned.SnappedStart, only.Planned.SnappedEnd };
        var segmentList = alone is null && restartedWarnings is null ? null : Path.Combine(tempDir, "list.csv");
        var segmentTimes = ToMuxerSegmentTimes(cuts, origin);
        var delta = HalfFrameDelta(video?.FrameRate);

        // T-330: an AVI with a video delay has no time the muxer can compare with, so it is told the packets to cut at. When they cannot
        // be read, the times are sent as before, the muxer cuts on none and the split fails without writing anything.
        var segmentFrames = _packets is not null && SplitArgsBuilder.LacksPresentationTimes(info)
            ? await _packets.GetKeyframePacketNumbersAsync(req.InputPath, cuts, ct).ConfigureAwait(false)
            : null;

        var writer = PartMuxer.For(info, ext);
        var args = SplitArgsBuilder.SegmentMuxer(
            FfmpegInputPath(req), segmentTimes, tempPattern, delta, hidden.KeepStart, segmentFrames,
            hidden.Until is { } until ? until - info.StartTime : null, info.PictureOrdinal, clockStep,
            SplitArgsBuilder.LeftOutTracks(info, writer.WrittenAs), SplitArgsBuilder.LeftOutSounds(info, writer.WrittenAs), strayPast,
            segmentList, writer.Forced, writer.Experimental);
        AssertCopyInvariant(args);

        // T-069: the muxer stays a SINGLE ffmpeg pass. The runner reports one monotonic overall
        // fraction (elapsed/duration); DERIVE the per-part sample from it — no extra ffmpeg runs.
        // Wrap the overall reporter so each fraction both drives the overall bar (forwarded verbatim)
        // AND is mapped through the pure PartAt(time, boundaries, duration) function to a PartProgress.
        // Its boundaries are not the muxer's: the runner's time= counts from the format's start, whatever the first keyframe is (T-340).
        var partCount = plan.Segments.Count;
        var boundaries = ToMuxerSegmentTimes(plan.InteriorSnappedCuts, info.StartTime);
        IProgress<double>? runnerProgress = progress is null && partProgress is null
            ? null
            : new SyncProgress<double>(fraction =>
            {
                progress?.Report(fraction);
                if (partProgress is not null)
                {
                    var time = TimeSpan.FromSeconds(fraction * duration.TotalSeconds);
                    var (partIndex, partFraction) = PartMapping.PartAt(time, boundaries, duration);

                    // T-375: a part not selected has no row to move; past a selected one, that one is done.
                    if (selected.Any(s => s.OneBasedIndex == partIndex))
                    {
                        partProgress.Report(new PartProgress(partIndex, partCount, partFraction));
                    }
                    else if (selected.LastOrDefault(s => s.OneBasedIndex < partIndex) is { OneBasedIndex: > 0 } passed)
                    {
                        partProgress.Report(new PartProgress(passed.OneBasedIndex, partCount, 1.0));
                    }
                }
            });

        var result = await _runner.RunAsync(args, duration, runnerProgress, ct).ConfigureAwait(false);
        ThrowIfFailed(result, args);

        // Ensure every written part lands as Done even if ffmpeg's last time= sample stopped short of
        // the final boundary (the overall bar is set to 1.0 by the caller after the move phase).
        partProgress?.Report(new PartProgress(selected[^1].OneBasedIndex, partCount, 1.0));

        // The muxer numbers its files from 0 in the order it cuts them, so a cut it missed would hand on another part's file under this
        // part's number: every planned file is there, or none is moved.
        var files = Enumerable.Range(0, cuts.Count + 1).Select(i => Path.Combine(tempDir, $"part{i:000}{ext}")).ToList();

        // T-451: where the muxer's list counts from, asked only where the list is read.
        var listFrom = segmentList is null
            ? TimeSpan.Zero
            : await ListStartAsync(req.InputPath, info, copyStart, ct).ConfigureAwait(false);

        // T-451: before a file is missed, since a cut that slipped on to a later keyframe can be why there are too few.
        if (restartedWarnings is not null)
        {
            CheckTheirStarts(req, listFrom, ReadSegmentList(segmentList!), selected, restartedWarnings);
        }

        if (files.FirstOrDefault(file => !File.Exists(file)) is { } missing)
        {
            throw alone is { } none ? NothingOfTheFirst(req, none) : MissingSegment(missing);
        }

        if (alone is not { } part)
        {
            return selected.Select(s => (s.Planned, files[s.OneBasedIndex - 1])).ToList();
        }

        CheckItsCuts(req, listFrom, ReadSegmentList(segmentList!), part, wanted, aloneWarnings!);
        return new[] { (part.Planned, files[wanted]) };
    }

    /// <summary>
    /// A part the muxer starts or ends no more than this many seconds after its cut did so on it: the times are rounded.
    /// </summary>
    private const double LateStart = 0.1;

    /// <summary>
    /// T-451: the source time the muxer's list counts from: the format's start, or the first picture's decoding time where that
    /// is earlier (B-pictures, with sound that starts after it), since no time is written below zero.
    /// </summary>
    private async Task<TimeSpan> ListStartAsync(string path, MediaInfo info, TimeSpan? copyStart, CancellationToken ct)
    {
        if (_keyframeTimes is null || copyStart is not { } first)
        {
            return info.StartTime;
        }

        var points = await _keyframeTimes.GetKeyframeSeekPointsAsync(path, ct).ConfigureAwait(false);
        foreach (var point in points ?? Array.Empty<KeyframeSeekPoint>())
        {
            if ((point.Presentation - first).Duration() <= SeekAim.LandingTolerance)
            {
                return point.Decoding < info.StartTime ? point.Decoding : info.StartTime;
            }
        }

        return info.StartTime;
    }

    /// <summary>
    /// The start and end of each file the muxer wrote, from its list: a line a file, its name, its start and its end, counted
    /// from <see cref="ListStartAsync"/>. It stops at a line it cannot read.
    /// </summary>
    private static IReadOnlyList<(double Start, double End)> ReadSegmentList(string segmentList)
    {
        var times = new List<(double, double)>();
        foreach (var line in File.Exists(segmentList) ? File.ReadLines(segmentList) : Enumerable.Empty<string>())
        {
            var fields = line.Split(',');
            if (fields.Length < 3 || !double.TryParse(fields[^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var start)
                || !double.TryParse(fields[^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var end))
            {
                break;
            }

            times.Add((start, end));
        }

        return times;
    }

    /// <summary>
    /// T-449: holds a part the muxer wrote alone, the file numbered <paramref name="wanted"/> of its list, against its cuts. At a time two stretches hold,
    /// the first can have no keyframe where only the later one has: its part then starts or ends at the first's next one,
    /// which is said (T-451: the end too), and one that would start at or past its own end holds nothing of its range, so the
    /// split fails.
    /// </summary>
    private static void CheckItsCuts(
        SplitRequest req, TimeSpan listFrom, IReadOnlyList<(double Start, double End)> written, SelectedSegment part, int wanted,
        List<string> warnings)
    {
        if (written.Count <= wanted)
        {
            return;
        }

        var from = listFrom.TotalSeconds + written[wanted].Start;
        RefuseIfNothingOfIt(req, part, from);

        // The next file starts where this one ended; with none, its own stated end.
        var to = listFrom.TotalSeconds + (written.Count > wanted + 1 ? written[wanted + 1].Start : written[wanted].End);
        var startsLate = wanted == 0 ? 0 : from - part.Planned.SnappedStart.TotalSeconds; // the file's start is no cut
        var endsLate = part.IsFinalPart ? 0 : to - part.Planned.SnappedEnd.TotalSeconds;
        var late = new List<string>();
        if (startsLate > LateStart)
        {
            late.Add($"starts {LateBy(startsLate)} after its cut");
        }

        if (endsLate > LateStart)
        {
            late.Add($"ends {LateBy(endsLate)} after its cut");
        }

        if (late.Count > 0)
        {
            warnings.Add($"{NameOf(req, part)} {string.Join(" and ", late)}: {NoCutPointThere}");
        }
    }

    /// <summary>
    /// T-451: holds each part of a split into all parts against its cut, where a cut is at a time two stretches hold. The muxer takes one
    /// keyframe a cut: where the first stretch has none at a cut it cuts at its next one, which is said, and a following cut
    /// on that one slips on by another, which leaves a part with nothing of its range, so the split fails.
    /// </summary>
    private static void CheckTheirStarts(
        SplitRequest req, TimeSpan listFrom, IReadOnlyList<(double Start, double End)> written, IReadOnlyList<SelectedSegment> parts,
        List<string> warnings)
    {
        for (var i = 1; i < Math.Min(written.Count, parts.Count); i++)
        {
            var from = listFrom.TotalSeconds + written[i].Start;
            RefuseIfNothingOfIt(req, parts[i], from);
            var late = from - parts[i].Planned.SnappedStart.TotalSeconds;
            if (late > LateStart)
            {
                warnings.Add($"Part {parts[i - 1].OneBasedIndex.ToString(CultureInfo.InvariantCulture)} ends and part "
                    + $"{parts[i].OneBasedIndex.ToString(CultureInfo.InvariantCulture)} starts {LateBy(late)} after their cut: "
                    + NoCutPointThere);
            }
        }
    }

    private const string NoCutPointThere =
        "this video holds two recordings at that time, and the first has no cut point there.";

    private static void RefuseIfNothingOfIt(SplitRequest req, SelectedSegment part, double from)
    {
        if (!part.IsFinalPart && from >= part.Planned.SnappedEnd.TotalSeconds - LateStart)
        {
            throw NothingOfTheFirst(req, part);
        }
    }

    private static string LateBy(double seconds) =>
        seconds < 1 ? "under a second" : $"about {WholeSeconds(TimeSpan.FromSeconds(seconds))} s";

    private static SplitException NothingOfTheFirst(SplitRequest req, SelectedSegment part) =>
        new($"{NameOf(req, part)} cannot be written: this video holds two recordings at that time, and the first has no cut "
            + "point inside the part. Nothing was written. Move a cut of it.");

    /// <summary>A literal name is one kept part (a Bulk Cut row), which has no number on screen.</summary>
    private static string NameOf(SplitRequest req, SelectedSegment part) =>
        req.NamingPatternIsLiteral ? "The kept part" : $"Part {part.OneBasedIndex.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The share of <paramref name="progress"/> from <paramref name="from"/> to <paramref name="to"/>, for one run of several.</summary>
    private static IProgress<double>? Portion(IProgress<double>? progress, double from, double to) =>
        progress is null || (from <= 0 && to >= 1) ? progress : new SyncProgress<double>(local => progress.Report(from + (local * (to - from))));

    private static SplitException MissingSegment(string tempFile) =>
        new($"Expected segment '{tempFile}' was not produced by ffmpeg (got fewer segments than planned).");

    /// <summary>
    /// T-219: the plan's interior keyframe times (source timestamps), counted from <paramref name="origin"/> and clamped at zero.
    /// For the segment muxer that is the first packet it gets of its reference stream, the first video stream: the file's first keyframe
    /// (T-340), 0 on an ordinary MP4 (so the list is unchanged), 1.47 s on the test suite's TS, 0.021-0.023 s on an MP4 or MKV made
    /// by a <c>-c copy</c> remux or concat; with no keyframe list the video stream's probed <c>start_time</c>, or the format's when
    /// the stream has none. The format's start is not the right base: it is the earliest stream's, and on a TS the audio starts first.
    /// </summary>
    internal static IReadOnlyList<TimeSpan> ToMuxerSegmentTimes(IReadOnlyList<TimeSpan> interiorSnappedCuts, TimeSpan origin)
    {
        ArgumentNullException.ThrowIfNull(interiorSnappedCuts);

        var times = new List<TimeSpan>(interiorSnappedCuts.Count);
        foreach (var cut in interiorSnappedCuts)
        {
            var t = cut - origin;
            times.Add(t < TimeSpan.Zero ? TimeSpan.Zero : t);
        }

        return times.AsReadOnly();
    }

    /// <summary>
    /// T-219: the segment muxer's <c>-segment_time_delta</c> — half the source's frame duration,
    /// <c>1 / (2 × frameRate)</c> (0.016683 s at 30000/1001, 0.016667 s at 30, 0.02 s at 25), ffmpeg's documented
    /// recipe for the option. A null, zero, negative or non-finite <paramref name="frameRate"/> (unknown) gives
    /// <see cref="TimeSpan.Zero"/>: no token, the pre-T-219 command.
    /// </summary>
    internal static TimeSpan HalfFrameDelta(double? frameRate)
    {
        if (frameRate is not { } fps || !double.IsFinite(fps) || fps <= 0)
        {
            return TimeSpan.Zero;
        }

        return TimeSpan.FromSeconds(1.0 / (2.0 * fps));
    }

    /// <summary>
    /// The subset path (T-049): run the per-segment <c>-ss/-to -c copy</c> command once per SELECTED
    /// part, writing ONLY those ranges. Each temp file is named by the part's ORIGINAL 1-based index
    /// (e.g. <c>part002.mp4</c> for a selected middle part) so the identity is preserved through the
    /// move onto the planned destination. The plan's LAST part omits <c>-to</c> and runs to end of
    /// file; interior parts pass an explicit <c>-to == SnappedEnd</c>. Progress is reported coarsely
    /// across the selected parts. The copy invariant is asserted on every command. T-219: each seek is converted from
    /// the plan's source timestamps by the probed format <c>start_time</c> (<paramref name="info"/>), the
    /// time base of ffmpeg's input <c>-ss</c>. <paramref name="keyframes"/> is the source's keyframe list: with it an MP4 or QuickTime
    /// source gets the aim its demuxer lands on the keyframe with (<c>AnchorAsync</c>, T-237). A Matroska source with a video delay gets
    /// ffmpeg's own seek offset made up for (<see cref="SplitArgsBuilder.SeekLead"/>, T-245). A part of an ASF source is read from before its
    /// keyframe, up to which everything is dropped (<see cref="SplitArgsBuilder.PerSegmentFromBefore"/>, T-337). A part that comes out with no
    /// picture is never handed on: an aimed one is cut once more with the plain seek to its keyframe, and one that is still empty
    /// fails the run (T-245). The first part of a source that hides its first pictures (<paramref name="copyStart"/> is before its video's
    /// start) hides them too (T-341). An AVI or FLV source with a video delay gets the same seek lead as Matroska (T-330). <paramref name="warnings"/> collects the notes for the result.
    /// </summary>
    private async Task<IReadOnlyList<(PlannedSegment Planned, string TempFile)>> ExtractSelectedPerSegment(
        SplitRequest req,
        IReadOnlyList<SelectedSegment> selected,
        int planPartCount,
        TimeSpan fileDuration,
        MediaInfo info,
        IReadOnlyList<TimeSpan> keyframes,
        Hidden hidden,
        Dictionary<TimeSpan, SettledAim> settled,
        List<string> warnings,
        TimeSpan? clockStep,
        TimeSpan? strayPast,
        string tempDir,
        IProgress<double>? progress,
        IProgress<PartProgress>? partProgress,
        CancellationToken ct)
    {
        var ext = GetOutputExtension(req);
        var sourceStartTime = info.StartTime;
        var firstVideoIsCover = info.FirstStoredVideoIsCover;
        var produced = new List<(PlannedSegment, string)>(selected.Count);

        // T-377: a sparse track (subtitle, cover, timecode, font) never ends, so a part's run read to the file's end. With two or more
        // parts that end before it, those tracks are read once for the split into a side file instead.
        // Only when picture and sound come first: a part takes them, then the side file's tracks, and keeps the source's order.
        var pictureAndSound = info.VideoStreams.Where(v => !v.IsCoverPicture).Concat(info.AudioStreams).Select(s => s.Index).Order().ToList();
        var writer = PartMuxer.For(info, ext); // T-346: every part, and its side file, is written with this muxer
        var leftOut = SplitArgsBuilder.LeftOutTracks(info, writer.WrittenAs); // T-391: they are no reason for a side file
        var unheard = SplitArgsBuilder.LeftOutSounds(info, writer.WrittenAs); // T-441: a part takes no such sound, from either input
        var side = info.ExtraStreams > leftOut.Count + writer.ChapterTracks.Count
            && TakesSeekRoute(req, info, keyframes) && selected.Count(s => !s.IsFinalPart) >= 2
            && pictureAndSound.Count > 0 && pictureAndSound[^1] == pictureAndSound.Count - 1
            ? await WriteSideStreamsAsync(req, info, pictureAndSound.Except(unheard).ToList(), tempDir, ext, ct).ConfigureAwait(false)
            : null;

        for (var i = 0; i < selected.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            var sel = selected[i];
            var planned = sel.Planned;
            var tempFile = Path.Combine(tempDir, $"part{sel.OneBasedIndex:000}{ext}");

            // The plan's final part runs to EOF → omit -to (matches the muxer's last segment). Interior
            // parts pass their explicit snapped end. Either way the boundaries are keyframe-snapped so
            // the -c copy is clean.
            TimeSpan? end = sel.IsFinalPart ? null : planned.SnappedEnd;
            var until = sel.IsFinalPart ? hidden.Until : null; // T-348

            // T-339: the part planned from 0 is read from the file's start, whatever the format start is: no seek, no lead.
            // T-376: by its number, not its time: a part on a keyframe before a transport stream's clock wraps has a negative time.
            var fromFileStart = sel.OneBasedIndex == 1;

            // The run's length for its progress fraction, in the same time base as the seek (T-219): from the seek
            // point (the planned start, or the file's own start when the plan starts before it or at 0) to the end — for the
            // final part the file's last timestamp, start_time + duration. With a zero start_time this is today's
            // (end ?? duration) − start.
            var seekPoint = fromFileStart || planned.SnappedStart < sourceStartTime ? sourceStartTime : planned.SnappedStart;
            var reportedDuration = (end ?? sourceStartTime + fileDuration) - seekPoint;

            // T-371: MP4, QuickTime and Matroska parts take the input seek that drops by the time shown; the rest, and a part whose
            // seek cannot be checked, keep the -to command below.
            var routed = await SeekRouteAsync(
                req, info, keyframes, planned, sel.OneBasedIndex, end, until, settled, side, tempFile, warnings, ct).ConfigureAwait(false);
            TimeSpan? anchor = null;
            var lead = TimeSpan.Zero;
            var afterALongStill = false;
            FfmpegArgs args;
            if (routed is not null)
            {
                args = routed;
            }
            else
            {
                anchor = await AnchorAsync(
                    req.InputPath, info.Container, planned.SnappedStart, sel.OneBasedIndex, keyframes, sourceStartTime + fileDuration, warnings, ct)
                    .ConfigureAwait(false);

                // The part that starts at or before the first keyframe is the file's start: a lead would skip the sound before that keyframe.
                lead = !fromFileStart && keyframes.Count > 0 && planned.SnappedStart > keyframes[0] ? SplitArgsBuilder.SeekLead(info) : TimeSpan.Zero;
                lead = await LessDecodingLagAsync(req.InputPath, info, planned.SnappedStart, lead, ct).ConfigureAwait(false);
                if (!fromFileStart && SplitArgsBuilder.IsTransportStreamContainer(info.Container))
                {
                    (lead, afterALongStill) = await TransportStreamLeadAsync(req.InputPath, info, planned.SnappedStart, keyframes, ct).ConfigureAwait(false);
                }

                args = SplitArgsBuilder.PerSegment(
                    FfmpegInputPath(req), planned.SnappedStart, end, sourceStartTime, tempFile, anchor, lead, hidden.KeepStart, until,
                    info.PictureOrdinal, clockStep, afterALongStill, leftOut, unheard, strayPast);
            }

            if (SplitArgsBuilder.IsAsfContainer(info.Container) && keyframes.Count > 0 && sel.OneBasedIndex > 1)
            {
                var seekFrom = await AsfSeekFromAsync(req.InputPath, info, planned.SnappedStart, ct).ConfigureAwait(false);
                args = SplitArgsBuilder.PerSegmentFromBefore(
                    FfmpegInputPath(req), planned.SnappedStart, end, sourceStartTime, tempFile, seekFrom, unheard);
            }

            writer.Apply(args);
            AssertCopyInvariant(args);

            // T-069: per-part progress is NATURAL here — one ffmpeg run == one part. Wrap this run's
            // fraction so it drives BOTH the overall bar (mapped across all selected parts: base + local
            // share) AND the per-part channel (this part's ORIGINAL 1-based index + the run's own local
            // fraction). The overall base advances one selected slot per completed part.
            var completedSlots = i;
            var totalSlots = selected.Count;
            var oneBasedIndex = sel.OneBasedIndex;
            var furthest = 0.0;
            IProgress<double>? runProgress = progress is null && partProgress is null
                ? null
                : new SyncProgress<double>(local =>
                {
                    // T-245: a part cut a second time starts its own count again; the bars wait for it to catch up.
                    if (local < furthest)
                    {
                        return;
                    }

                    furthest = local;
                    progress?.Report((completedSlots + local) / totalSlots);
                    partProgress?.Report(new PartProgress(oneBasedIndex, planPartCount, local));
                });

            var result = await _runner.RunAsync(args, reportedDuration, runProgress, ct).ConfigureAwait(false);
            ThrowIfFailed(result, args);

            // T-376: not after a long still stretch, where the plain seek reads the next one's pictures.
            if (result.WroteNoVideo(firstVideoIsCover) && !afterALongStill
                && (routed is not null || anchor is not null || lead > SplitArgsBuilder.SeekRounding || lead < TimeSpan.Zero))
            {
                args = SplitArgsBuilder.PerSegment(
                    FfmpegInputPath(req), planned.SnappedStart, end, sourceStartTime, tempFile, until: until, pictureOrdinal: info.PictureOrdinal,
                    clockStep: clockStep, leftOut: leftOut, unheard: unheard, strayPast: strayPast);
                writer.Apply(args);
                AssertCopyInvariant(args);
                result = await _runner.RunAsync(args, reportedDuration, runProgress, ct).ConfigureAwait(false);
                ThrowIfFailed(result, args);
                warnings.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Part {oneBasedIndex} may not start on its keyframe at {planned.SnappedStart.TotalSeconds:0.###} s: the first cut of it held no picture, so it was cut again with a plain seek."));
            }

            if (result.WroteNoVideo(firstVideoIsCover))
            {
                throw NoPicture(result, args, oneBasedIndex);
            }

            // This part is fully written → mark it Done, and advance the overall bar to the slot mark.
            partProgress?.Report(new PartProgress(oneBasedIndex, planPartCount, 1.0));
            progress?.Report((double)(i + 1) / selected.Count);
            produced.Add((planned, tempFile));
        }

        return produced;
    }

    /// <summary>
    /// T-330: an FLV is sought by DECODING time, and a keyframe is decoded before it is shown, so the lead of its seek is that much less.
    /// Aimed by the shown time, a keyframe that follows within the lag was landed on instead. Any other source keeps <paramref name="lead"/>.
    /// </summary>
    private async Task<TimeSpan> LessDecodingLagAsync(string path, MediaInfo info, TimeSpan keyframe, TimeSpan lead, CancellationToken ct)
    {
        if (lead <= SplitArgsBuilder.SeekRounding || _keyframeTimes is null || !SplitArgsBuilder.IsFlvContainer(info.Container))
        {
            return lead;
        }

        var points = await _keyframeTimes.GetKeyframeSeekPointsAsync(path, ct).ConfigureAwait(false);
        foreach (var point in points ?? Array.Empty<KeyframeSeekPoint>())
        {
            if ((point.Presentation - keyframe).Duration() <= SeekAim.LandingTolerance)
            {
                return lead - (point.Presentation - point.Decoding);
            }
        }

        return lead;
    }

    /// <summary>
    /// T-336: the lead of an MPEG-TS part's seek (<see cref="SplitArgsBuilder.TransportStreamLead"/>), and whether its keyframe ends a long
    /// still stretch (<see cref="SplitArgsBuilder.LongStillLag"/>, T-376). Zero, the plain seek, for the part at the first keyframe, for a
    /// keyframe whose decoding time is not known, and for one decoded so early that the aim would be before the file; after a long still
    /// stretch the plain seek would read the next one, so there such an aim is answered with a read from the file's start.
    /// </summary>
    private async Task<(TimeSpan Lead, bool AfterALongStill)> TransportStreamLeadAsync(
        string path, MediaInfo info, TimeSpan keyframe, IReadOnlyList<TimeSpan> keyframes, CancellationToken ct)
    {
        if (_keyframeTimes is null || keyframes.Count == 0 || keyframe <= keyframes[0])
        {
            return (TimeSpan.Zero, false);
        }

        var points = await _keyframeTimes.GetKeyframeSeekPointsAsync(path, ct).ConfigureAwait(false);
        foreach (var point in points ?? Array.Empty<KeyframeSeekPoint>())
        {
            if ((point.Presentation - keyframe).Duration() <= SeekAim.LandingTolerance)
            {
                var lead = SplitArgsBuilder.TransportStreamLead(point, points!, info.VideoStreams.Any(v => v.VideoDelay > 0));
                var longStill = point.Presentation - point.Decoding > SplitArgsBuilder.LongStillLag;
                var plain = keyframe - info.StartTime;
                if (plain + lead > TimeSpan.Zero)
                {
                    return (lead, longStill);
                }

                return longStill ? (-plain, true) : (TimeSpan.Zero, false);
            }
        }

        return (TimeSpan.Zero, false);
    }

    /// <summary>
    /// T-376, T-448: the step ffmpeg is to allow on a transport or program stream (<see cref="SplitArgsBuilder.ClockStepToAllow"/>), so
    /// that it does not move picture and sound apart where it takes a step for a broken clock: the longest gap it must keep
    /// (<see cref="IHeadKeyframeProbe.GetLongestStillAsync"/>) or, on a transport stream, the longest a keyframe of it is decoded before it
    /// is shown, which no jump of a clock makes and a part aimed past it needs. Null for every other file. A program stream with no
    /// sound is given it too (T-449): mended, its still picture was lost. A join asks it too (T-447): what it allows, a split does not mend.
    /// </summary>
    internal static async Task<TimeSpan?> ClockStepAsync(
        IHeadKeyframeProbe? keyframeTimes, string path, MediaInfo info, CancellationToken ct)
    {
        var transport = SplitArgsBuilder.IsTransportStreamContainer(info.Container);
        var sound = info.AudioStreams.Count > 0;
        if (keyframeTimes is null || !(transport || ProgramStream.Is(path, info.Container)))
        {
            return null;
        }

        var longest = await keyframeTimes.GetLongestStillAsync(path, sound, ct).ConfigureAwait(false) ?? TimeSpan.Zero;
        var points = transport ? await keyframeTimes.GetKeyframeSeekPointsAsync(path, ct).ConfigureAwait(false) : null;
        foreach (var point in points ?? Array.Empty<KeyframeSeekPoint>())
        {
            var lag = point.Presentation - point.Decoding;
            if (lag > longest && lag <= TimeSpan.FromHours(1))
            {
                longest = lag;
            }
        }

        return SplitArgsBuilder.ClockStepToAllow(longest);
    }

    /// <summary>
    /// T-448 (SPEC-001 I93, I94): what a broken clock does to this split of a transport or program stream. ffmpeg, reading the file
    /// itself, moves what follows a clock that starts again, or a step ahead longer than <paramref name="clockStep"/> allows. A part
    /// that starts before such a place and ends at a cut after it is counted in times the file no longer holds, and is refused; one
    /// that starts after it, or runs to the file's end, is written right. A part that holds a place where the clock goes back and
    /// what follows is moved twice, or a jump that is kept, shows one picture with no sound there: those are warnings. So is one
    /// damaged time (T-449), which also moves the cuts after it. A part that starts at a time two stretches hold (T-449)
    /// is read from the file's start when it is the first stretch's, and refused when it is a later one's. T-451: a long step
    /// kept with no sound at it, and a sound track no limit keeps with its picture, are warnings too.
    /// </summary>
    private async Task<ClockPlan> CheckClockAsync(
        SplitRequest req,
        MediaInfo info,
        IReadOnlyList<TimeSpan> keyframes,
        IReadOnlyList<SelectedSegment> selected,
        int partCount,
        TimeSpan? clockStep,
        CancellationToken ct)
    {
        var none = new ClockPlan(Array.Empty<string>(), new HashSet<int>(), null, false);
        if (_clocks is null
            || !(SplitArgsBuilder.IsTransportStreamContainer(info.Container) || ProgramStream.Is(req.InputPath, info.Container)))
        {
            return none;
        }

        var limit = clockStep ?? SplitArgsBuilder.FfmpegClockStep;
        var steps = await _clocks.GetClockStepsAsync(req.InputPath, limit, ct).ConfigureAwait(false);

        // The restarts in the order the file holds them part it into stretches. Breaks of under half a second, added up, move no
        // cut to speak of.
        var drift = TimeSpan.Zero;
        var startsAgain = steps.Where(s => s.Kind is ClockStepKind.Restart or ClockStepKind.RestartMovedTwice).ToList();
        var restarts = startsAgain.Where(s => (drift += s.Length.Duration()) >= SmallestStep).ToList();
        var jumps = steps.Where(s => s.Kind == ClockStepKind.Jump).OrderBy(s => s.From).ToList();
        var kept = steps.Where(s => s.Kind == ClockStepKind.KeptJump).ToList();
        var untold = steps.Where(s => s.Kind == ClockStepKind.UntoldStep).OrderBy(s => s.From).ToList();
        var soundMoves = steps.Where(s => s.Kind == ClockStepKind.SoundMoved).OrderBy(s => s.Stretch).ThenBy(s => s.From).ToList();
        var soundStops = steps.Where(s => s.Kind is ClockStepKind.SoundStops or ClockStepKind.SoundPauses).ToList();
        var soundTaken = steps.Where(s => s.Kind == ClockStepKind.SoundTaken).ToList();
        // T-449: damaged times add up, since each moves all that comes after it: under half a second together there is nothing to see.
        var damaged = steps.Where(s => s.Kind is ClockStepKind.Damaged or ClockStepKind.DamagedSound).OrderBy(s => s.From).ToList();
        if (damaged.Sum(s => s.Length.Duration().Ticks) < SmallestStep.Ticks)
        {
            damaged.Clear();
        }

        // T-449: where a program stream's clock moves, a presentation time worked out across that place is mended.
        var strayPast = ProgramStream.Is(req.InputPath, info.Container)
            && steps.Any(s => s.Kind is ClockStepKind.Restart or ClockStepKind.RestartMovedTwice or ClockStepKind.Jump)
                ? limit
                : (TimeSpan?)null;
        if (restarts.Count == 0 && jumps.Count == 0 && kept.Count == 0 && damaged.Count == 0 && untold.Count == 0 && soundMoves.Count == 0
            && soundStops.Count == 0 && soundTaken.Count == 0)
        {
            return none with { StrayPast = strayPast };
        }

        // A cut is placed by its keyframe's decoding time, which the clock's steps are counted in; a keyframe with none is taken
        // to be decoded a frame and a half before it is shown.
        var points = _keyframeTimes is null
            ? null
            : await _keyframeTimes.GetKeyframeSeekPointsAsync(req.InputPath, ct).ConfigureAwait(false);
        var reorder = TimeSpan.FromSeconds(1.5 / Math.Max(10, info.VideoStreams.FirstOrDefault()?.AvgFrameRate ?? 25));
        TimeSpan Placed(TimeSpan cut)
        {
            foreach (var point in points ?? Array.Empty<KeyframeSeekPoint>())
            {
                if ((point.Presentation - cut).Duration() <= SeekAim.LandingTolerance)
                {
                    return point.Decoding;
                }
            }

            return cut - reorder;
        }

        var exact = TimeSpan.FromMilliseconds(1);

        // A clock can start again at an earlier time than the file begins at: such a time is none of the first stretch's.
        var belowStart = info.StartTime - SmallestStep;
        bool Holds(int stretch, TimeSpan time) =>
            (stretch == 0 ? restarts.Count == 0 || time >= belowStart : time >= restarts[stretch - 1].From + restarts[stretch - 1].Length - exact)
            && (stretch == restarts.Count || time <= restarts[stretch].From + exact);

        // The first stretch that holds a time, as ffmpeg reaches it: one no stretch holds was jumped over at the last restart.
        int StretchOf(TimeSpan time)
        {
            for (var k = 0; k < restarts.Count; k++)
            {
                if (Holds(k, time))
                {
                    return k;
                }
            }

            return restarts.Count;
        }

        // Where the file says in which stretch it holds a step, that counts: one time can be two stretches' (T-449).
        int StretchOfStep(ClockStep step) => step.Stretch is { } stored
            ? Math.Clamp(stored - (startsAgain.Count - restarts.Count), 0, restarts.Count)
            : StretchOf(step.From);

        // The first part is read from the file's start, whatever time it is planned from.
        int StretchAtStart(SelectedSegment part) => part.OneBasedIndex == 1 ? 0 : StretchOf(Placed(part.Planned.SnappedStart));

        bool Crosses(SelectedSegment part, ClockStep step) =>
            Placed(part.Planned.SnappedStart) <= step.From + exact
            && (part.IsFinalPart || Placed(part.Planned.SnappedEnd) > step.From + exact);

        // A clock that starts again below the file's start reads as one a day ahead (T-451): such a stretch's places are named
        // by where it begins.
        string Into(ClockStep step)
        {
            var from = step.Stretch is not null && StretchOfStep(step) is var k && k > 0 && restarts[k - 1].Length > HalfWrap
                ? restarts[k - 1].From
                : step.From;
            return RoundedTime(from > info.StartTime ? from - info.StartTime : TimeSpan.Zero);
        }

        foreach (var part in selected.Where(s => !s.IsFinalPart))
        {
            var first = StretchAtStart(part);
            var across = StretchOf(Placed(part.Planned.SnappedEnd)) > first
                ? restarts[first]
                : jumps.FirstOrDefault(s => StretchOfStep(s) == first && Crosses(part, s));
            if (across is null)
            {
                continue;
            }

            var at = Into(across);
            var what = across.Kind == ClockStepKind.Jump
                ? $"jumps {RoundedTime(across.Length)} ahead about {at} in"
                : $"starts again about {at} in";
            // The Split tab cuts only at a keyframe with a time, and not at the first.
            var way = keyframes.Count > 1 && keyframes[1] < across.From
                ? $"To cut there: split at a point before {at} first, then cut the last part."
                : "There is no place to cut it before that point.";
            throw new SplitException(
                $"This video's clock {what}, so a part cannot run across that point to a cut after it. Nothing was written. {way}");
        }

        // T-449: a part written on its own is sought by its time, and where a later stretch holds that time too the seek can land
        // there. The first stretch's is read from the file's start; a later one's, whose times ffmpeg moves, cannot be.
        var fromStart = new HashSet<int>();
        foreach (var part in selected.Where(s => s.OneBasedIndex > 1))
        {
            var start = Placed(part.Planned.SnappedStart);
            var stretch = StretchOf(start);
            if (restarts.Count > 0 && start < belowStart)
            {
                throw new SplitException(
                    "This video's clock starts again at an earlier time than the video begins at, so the part that starts there "
                    + "cannot be written on its own. Nothing was written. To cut there: split at a point before "
                    + $"{Into(restarts[0])} first, then cut the last part.");
            }

            if (!Enumerable.Range(stretch + 1, restarts.Count - stretch).Any(k => Holds(k, start)))
            {
                continue;
            }

            if (stretch == 0)
            {
                // Read from the start, a jump or a damaged time before the part moves it, by an amount a cut cannot count on.
                var moved = jumps.Concat(damaged).Where(s => StretchOfStep(s) == 0 && s.From < start).OrderBy(s => s.From).FirstOrDefault();
                if (moved is not null)
                {
                    throw new SplitException(
                        "This video's clock starts again, so the time of a cut is in two of its stretches, and it jumps or is "
                        + "damaged before that cut, so the part that starts there cannot be written on its own. Nothing was "
                        + $"written. To cut there: split at a point before {Into(moved)} first, then cut the last part.");
                }

                fromStart.Add(part.OneBasedIndex);
                continue;
            }

            throw new SplitException(
                "This video's clock starts again more than once, and the time of a cut is in two of its stretches, so the part "
                + "that starts there cannot be written on its own. Nothing was written. To cut there: split at a point before "
                + $"{Into(restarts[stretch - 1])} first, then cut the last part.");
        }

        // T-451: with one clock through the file, a sought part starts past a moved sound, which the muxer would carry on to it.
        var oneRunAPart = soundMoves.Count > 0 && restarts.Count == 0;

        // The muxer writes a split into all parts, but for a cut at the end of a long still (T-376).
        var muxed = selected.Count == partCount && !oneRunAPart
            && !await CutsAfterALongStillAsync(req.InputPath, info, selected.Skip(1).Select(s => s.Planned.SnappedStart).ToList(), ct)
                .ConfigureAwait(false);

        var warnings = new List<string>();

        // T-451: a part ended by its time alone, its sound stopped before it, is handed the sound the file holds later, which
        // ffmpeg moves back into it: it is read from the file's start, which takes each packet where it lies.
        foreach (var part in selected.Where(s => !s.IsFinalPart && !muxed))
        {
            var first = part.OneBasedIndex == 1;
            var start = Placed(part.Planned.SnappedStart);
            var end = Placed(part.Planned.SnappedEnd);
            var stretch = StretchOf(end);
            // A part that holds the end of a pause is not handed anything: the sound it goes on to is its own.
            var stops = soundStops.Where(s => StretchOfStep(s) == stretch && s.From < end - SmallestStep
                && (s.Kind == ClockStepKind.SoundStops || s.From + s.Length >= end - SmallestStep)
                && (first || (s.Since ?? s.From) >= start - TimeSpan.FromSeconds(1))).OrderBy(s => s.From).ToList();
            if (stops.Count == 0 || fromStart.Contains(part.OneBasedIndex))
            {
                continue;
            }

            // Read from the start, a part of a later stretch, or one a jump or damaged time before it moves, cannot be cut by
            // its time; and the muxer hands the part after a long still the still's sound.
            var movedBefore = !first && jumps.Concat(damaged).Any(s => StretchOfStep(s) == 0 && s.From < start);
            var still = await CutsAfterALongStillAsync(
                req.InputPath, info, new[] { part.Planned.SnappedStart, part.Planned.SnappedEnd }, ct).ConfigureAwait(false);
            if (stretch == 0 && !movedBefore && !still)
            {
                fromStart.Add(part.OneBasedIndex);
                continue;
            }

            warnings.Add($"{NameOf(req, part)} may end with sound from later in the video: its sound stops about {Into(stops[0])} "
                + "in, before the part does.");
        }

        // T-451: a later recording's sound that leads its picture is mended onto the end of the sound before it, and the
        // muxer, which takes packets as they come, writes it into a part that ends past there.
        foreach (var part in selected.Where(s => !s.IsFinalPart))
        {
            var end = Placed(part.Planned.SnappedEnd);
            var stretch = StretchOf(end);
            // A part that starts past the pictures that sound is laid among never meets it, as after a jump.
            var taken = soundTaken.Where(s => StretchOfStep(s) == stretch && s.From < end - SmallestStep
                && (part.OneBasedIndex == 1 || !(Placed(part.Planned.SnappedStart) > s.Since))).OrderBy(s => s.From).ToList();
            if (taken.Count > 0)
            {
                warnings.Add($"{NameOf(req, part)} may end with sound from later in the video: sound of a later recording "
                    + $"reaches back to about {Into(taken[0])} in.");
            }
        }

        foreach (var part in selected)
        {
            // Only the final part can still hold a restart: it holds every one from its own stretch on.
            var first = StretchAtStart(part);
            bool Holding(ClockStep s) => StretchOfStep(s) == first ? Crosses(part, s) : part.IsFinalPart && StretchOfStep(s) > first;
            var held = restarts
                .Where((s, k) => part.IsFinalPart && k >= first && s.Kind == ClockStepKind.RestartMovedTwice)
                .Concat(kept.Where(Holding))
                .ToList();
            var struck = damaged.Where(Holding).ToList();
            var still = untold.Where(Holding).ToList();

            // T-451: a part read from the file's start meets every move before its end; one that is sought, only those it holds.
            var readFromStart = muxed || part.OneBasedIndex == 1 || fromStart.Contains(part.OneBasedIndex);
            bool Reaching(ClockStep s)
            {
                var ends = part.IsFinalPart ? restarts.Count : StretchOf(Placed(part.Planned.SnappedEnd));
                return part.IsFinalPart || StretchOfStep(s) < ends
                    || (StretchOfStep(s) == ends && s.From < Placed(part.Planned.SnappedEnd));
            }

            // A sought part meets a move only when it also holds sound from before it: early sound lands where that left off.
            var shifted = soundMoves.Where(s => readFromStart ? Reaching(s) : Holding(s)
                && (first < StretchOfStep(s) || (s.Since is { } since && Placed(part.Planned.SnappedStart) < since))).ToList();

            var name = NameOf(req, part);
            if (shifted.Count > 0)
            {
                var most = shifted.Max(s => s.Length.Duration());
                var by = most < TimeSpan.FromMinutes(2) ? $"{WholeSeconds(most)} s" : RoundedTime(most);
                var way = shifted.All(s => s.Length < TimeSpan.Zero) ? " early"
                    : shifted.All(s => s.Length > TimeSpan.Zero) ? " late"
                    : " out";
                warnings.Add(shifted.Count == 1
                    ? $"{name}'s sound may be about {by}{way} from about {Into(shifted[0])} in: it cannot be kept in step "
                        + "with the picture there."
                    : $"{name}'s sound may be up to about {by}{way}, from about {Into(shifted[0])} in: it cannot be kept in "
                        + $"step with the picture in {shifted.Count.ToString(CultureInfo.InvariantCulture)} places.");
            }

            if (still.Count > 0)
            {
                var most = WholeSeconds(still.Max(s => s.Length));
                warnings.Add(still.Count == 1
                    ? $"{name} holds one picture for about {most} s, about {Into(still[0])} in: with no sound there, a still "
                        + "picture and a jump of the video's clock cannot be told apart."
                    : $"{name} holds one picture in {still.Count.ToString(CultureInfo.InvariantCulture)} places, for up to "
                        + $"{most} s at each, the first about {Into(still[0])} in: with no sound there, still pictures and jumps "
                        + "of the video's clock cannot be told apart.");
            }

            if (struck.Count > 0)
            {
                var most = WholeSeconds(struck.Max(s => s.Length.Duration()));
                warnings.Add(struck.Count == 1
                    ? $"{name} holds a damaged {Of(struck)}time, about {Into(struck[0])} in: it may show one picture, with no sound, "
                        + $"for about {most} s there."
                    : $"{name} holds {struck.Count.ToString(CultureInfo.InvariantCulture)} damaged {Of(struck)}times, the first about "
                        + $"{Into(struck[0])} in: it may show one picture, with no sound, for up to {most} s at each.");
            }

            if (held.Count == 0)
            {
                continue;
            }

            var does = held.All(s => s.Kind == ClockStepKind.KeptJump) ? "jumps ahead"
                : held.All(s => s.Kind == ClockStepKind.RestartMovedTwice) ? "goes back"
                : "breaks";
            var longest = WholeSeconds(held.Max(s => s.Length.Duration()));
            warnings.Add(held.Count == 1
                ? $"{name} holds a place where the video's clock {does}, about {Into(held[0])} in: it may show one picture, "
                    + $"with no sound, for about {longest} s there."
                : $"{name} holds {held.Count.ToString(CultureInfo.InvariantCulture)} places where the video's clock {does}, the first "
                    + $"about {Into(held[0])} in: it may show one picture, with no sound, for up to {longest} s at each.");
        }

        // A part that holds a damaged time and ends at a cut is counted in times moved that much later: the cut falls early.
        var early = damaged
            .Where(d => selected.Any(p => !p.IsFinalPart && StretchAtStart(p) == StretchOfStep(d) && Crosses(p, d)))
            .ToList();
        if (early.Count > 0)
        {
            var by = WholeSeconds(TimeSpan.FromTicks(early.Sum(d => d.Length.Duration().Ticks)));
            warnings.Add(early.Count == 1
                ? $"The cuts after the damaged {Of(early)}time about {Into(early[0])} in may fall about {by} s early."
                : $"The cuts after the damaged {Of(early)}times, the first about {Into(early[0])} in, may fall up to {by} s early.");
        }

        return new ClockPlan(warnings, fromStart, strayPast, oneRunAPart);
    }

    /// <summary>What a split's look at the file's clock asks of the run (T-448, T-449).</summary>
    /// <param name="Warnings">What the parts keep of a broken clock.</param>
    /// <param name="FromStart">The parts, by number, that must be read from the file's start rather than sought.</param>
    /// <param name="OneRunAPart">True where a split into all parts writes each in a run of its own (T-451).</param>
    /// <param name="StrayPast">
    /// How far a picture's presentation time may be from its decoding time before it is mended, or null: nothing to mend.
    /// </param>
    private readonly record struct ClockPlan(
        IReadOnlyList<string> Warnings, IReadOnlySet<int> FromStart, TimeSpan? StrayPast, bool OneRunAPart);

    /// <summary>What damaged times are of, for the warnings: "picture ", "sound ", or nothing where they are of both.</summary>
    private static string Of(IReadOnlyList<ClockStep> damaged) =>
        damaged.All(s => s.Kind == ClockStepKind.Damaged) ? "picture "
        : damaged.All(s => s.Kind == ClockStepKind.DamagedSound) ? "sound "
        : string.Empty;

    private static string WholeSeconds(TimeSpan time) =>
        Math.Max(1, Math.Round(time.TotalSeconds)).ToString(CultureInfo.InvariantCulture);

    /// <summary>A step ahead longer than this is the 33-bit clock read as wrapped round: half of its 95,444 s.</summary>
    private static readonly TimeSpan HalfWrap = TimeSpan.FromSeconds(47_722);

    /// <summary>Breaks of the clock that add up to less than this move no cut to speak of, and leave no stretch to see.</summary>
    private static readonly TimeSpan SmallestStep = TimeSpan.FromSeconds(0.5);

    private static string RoundedTime(TimeSpan time) =>
        MediaFormat.FormatDuration(TimeSpan.FromSeconds(Math.Round(time.Duration().TotalSeconds)));

    /// <summary>
    /// T-376: true when a transport stream with sound is cut at the end of a long still stretch (<see cref="SplitArgsBuilder.LongStillLag"/>).
    /// The segment muxer starts a part where the keyframe is stored, so it would hand the part the stretch's sound, shown before it.
    /// </summary>
    private async Task<bool> CutsAfterALongStillAsync(string path, MediaInfo info, IReadOnlyList<TimeSpan> cuts, CancellationToken ct)
    {
        if (_keyframeTimes is null || info.AudioStreams.Count == 0 || !SplitArgsBuilder.IsTransportStreamContainer(info.Container))
        {
            return false;
        }

        var points = await _keyframeTimes.GetKeyframeSeekPointsAsync(path, ct).ConfigureAwait(false);
        return (points ?? Array.Empty<KeyframeSeekPoint>()).Any(p =>
            p.Presentation - p.Decoding > SplitArgsBuilder.LongStillLag
            && cuts.Any(c => (p.Presentation - c).Duration() <= SeekAim.LandingTolerance));
    }

    /// <summary>Where a part's input seek is aimed (T-371): a time, or null for the file's start, which is always right and only slower.</summary>
    private readonly record struct SettledAim(TimeSpan? Aim);

    /// <summary>A cut that lags more than this is not left to the segment muxer (T-371): it hides that much sound.</summary>
    internal static readonly TimeSpan MaxMuxerLag = TimeSpan.FromSeconds(0.25);

    /// <summary>The most earlier keyframes a part's seek is tried at before the file's start (T-371).</summary>
    private const int MaxAimsBack = 8;

    private const string DataTracksWarning = "The video's data tracks (a timecode or a camera's metadata) were not copied.";

    private const string MetadataTracksWarning = "The video's camera metadata tracks were not copied.";

    private const string FirstPartTimecodeWarning = "Only part 1 has the video's timecode.";

    private const string UnreadSoundWarning =
        "A sound track that cannot be read (such as an iPhone's Spatial Audio) was not copied.";

    /// <summary>T-346: the muxer that holds the tracks writes no cover picture, where the one the name picks would have.</summary>
    internal const string CoverPictureWarning = "The cover picture was not copied: a file that holds these tracks does not keep it.";

    private const string UncheckedSetWarning = "Some pictures or sound beside a cut may be missing: the video could not be checked.";

    private const string LostPictureWarning = "Some pictures beside a cut may be missing: they need pictures from the other side of it.";

    private const string TwoVideosWarning =
        "Some pictures beside a cut may be missing: the file has more than one video, and it can be cut cleanly for only one of them.";

    /// <summary>
    /// T-378 (SPEC-001 I86): the warning for a split that may cost pictures at a cut, or null. A file with two or more videos is cut where
    /// the first one has a keyframe, so another one's pictures can end up in neither part: that is said for every cut. An open group at
    /// the keyframe a part ends on leaves the pictures before it in the next part, where they cannot be decoded. I82's route keeps that
    /// keyframe too, and <see cref="ReroutesFullSetAsync"/> has asked each cut of a set that stays on the muxer, so only other files are
    /// asked: by packet times, or, where the container holds no time a picture is shown, by the keyframe's bytes. A keyframe that is only
    /// a recovery point (intra refresh) starts no part cleanly. A cut that cannot be read is said as not checked. Every cut a written
    /// part starts or ends on is asked until one says yes.
    /// </summary>
    private async Task<string?> LostPicturesAsync(
        SplitRequest req,
        MediaInfo info,
        IReadOnlyList<TimeSpan> keyframes,
        IReadOnlyList<SelectedSegment> selected,
        CancellationToken ct)
    {
        var starts = selected.Where(s => s.OneBasedIndex > 1).Select(s => s.Planned.SnappedStart).ToList();
        var ends = selected.Where(s => !s.IsFinalPart).Select(s => s.Planned.SnappedEnd).ToList();
        if (keyframes.Count == 0 || (starts.Count == 0 && ends.Count == 0))
        {
            return null;
        }

        if (info.VideoStreams.Count(v => !v.IsCoverPicture) > 1)
        {
            return TwoVideosWarning;
        }

        if (info.VideoStreams.Count == 0 || info.VideoStreams[0].IsCoverPicture)
        {
            return null;
        }

        var path = req.InputPath;
        var video = info.VideoStreams[0];
        var codec = video.CodecName;
        var h264 = string.Equals(codec, "h264", StringComparison.OrdinalIgnoreCase);
        var unread = false;
        var asked = new Dictionary<TimeSpan, CutKeyframe?>();

        async Task<CutKeyframe?> KeyframeAsync(TimeSpan cut)
        {
            if (!asked.TryGetValue(cut, out var known))
            {
                known = await AskAsync(() => _cuts!.GetCutKeyframeAsync(path, codec, cut, ct)).ConfigureAwait(false);
                asked[cut] = known;
            }

            return known;
        }

        // Without a video delay no picture is stored after a keyframe and shown before it. A probe that cannot answer the question its
        // source needs leaves the split as it was. Of a source with no shown times only a codec whose keyframe can be read is asked:
        // another one's files would all be said unchecked (a Windows-made .wmv is VC-1 with a delay and no B pictures).
        var byBytes = SplitArgsBuilder.HoldsNoShownTimes(info.Container, codec);
        if (video.VideoDelay is > 0 && !TakesSeekRoute(req, info, keyframes)
            && (byBytes ? _cuts is not null && CutKeyframes.Reads(codec) : _landing is not null))
        {
            foreach (var end in ends)
            {
                bool? open;
                if (byBytes)
                {
                    var kind = await KeyframeAsync(end).ConfigureAwait(false);
                    open = kind is null ? null : kind != CutKeyframe.Clean;
                }
                else
                {
                    var edge = await AskAsync(() => _landing!.GetKeyframeEdgeAsync(path, end, ct)).ConfigureAwait(false);
                    open = edge?.HasLeadingPictures;
                }

                if (open == true)
                {
                    return LostPictureWarning;
                }

                unread |= open is null;
            }
        }

        // Only H.264 keyframes are read for intra refresh.
        if (h264 && _cuts is not null)
        {
            foreach (var start in starts)
            {
                var kind = await KeyframeAsync(start).ConfigureAwait(false);
                if (kind == CutKeyframe.Recovery)
                {
                    return LostPictureWarning;
                }

                unread |= kind is null;
            }
        }

        return unread ? UncheckedSetWarning : null;
    }

    /// <summary>
    /// True when the source's parts take <see cref="SplitArgsBuilder.PerSegmentSeek"/> (T-371): an MP4, QuickTime or Matroska file whose
    /// first video stream is a real video and the only one (covers do not count), written under a name of those families, over a probe that can
    /// say where a seek lands.
    /// </summary>
    private bool TakesSeekRoute(SplitRequest req, MediaInfo info, IReadOnlyList<TimeSpan> keyframes) =>
        _landing is not null
        && SplitArgsBuilder.KeepsRouteTimes(GetOutputExtension(req))
        && keyframes.Count > 0
        && (SplitArgsBuilder.IsMovContainer(info.Container) || SplitArgsBuilder.IsMatroskaContainer(info.Container))
        && info.VideoStreams.Count > 0
        && !info.VideoStreams[0].IsCoverPicture
        && info.VideoStreams.Count(v => !v.IsCoverPicture) == 1;

    /// <summary>The command of one selected part on the seek route, or null for a part that keeps the <c>-to</c> command (T-371).</summary>
    private async Task<FfmpegArgs?> SeekRouteAsync(
        SplitRequest req,
        MediaInfo info,
        IReadOnlyList<TimeSpan> keyframes,
        PlannedSegment planned,
        int oneBasedIndex,
        TimeSpan? end,
        TimeSpan? until,
        Dictionary<TimeSpan, SettledAim> settled,
        SideStreams? side,
        string tempFile,
        List<string> warnings,
        CancellationToken ct)
    {
        if (!TakesSeekRoute(req, info, keyframes))
        {
            return null;
        }

        TimeSpan? start = null;
        TimeSpan? aim = null;
        if (oneBasedIndex > 1)
        {
            start = planned.SnappedStart;
            if (!keyframes.Any(k => (k - planned.SnappedStart).Duration() <= SeekAim.LandingTolerance))
            {
                return null;
            }

            if (!settled.TryGetValue(planned.SnappedStart, out var known))
            {
                var found = await SettleAimAsync(req.InputPath, info, keyframes, planned.SnappedStart, ct).ConfigureAwait(false);
                if (found is null)
                {
                    warnings.Add($"Part {oneBasedIndex.ToString(CultureInfo.InvariantCulture)} may hold pictures or sound from outside its range: the video could not be checked.");
                    return null;
                }

                known = found.Value;
            }

            aim = known.Aim;
        }

        var keepEnd = false;
        if (end is { } e && info.VideoStreams[0].VideoDelay is not 0)
        {
            var edge = await AskAsync(() => _landing!.GetKeyframeEdgeAsync(req.InputPath, e, ct)).ConfigureAwait(false);
            keepEnd = edge is null || edge.HasLeadingPictures; // unknown: one frame too many, never one too few
        }

        var writtenAs = PartMuxer.For(info, GetOutputExtension(req)).WrittenAs; // T-346: the caller adds the muxer itself
        return SplitArgsBuilder.PerSegmentSeek(
            FfmpegInputPath(req), start, aim, end, keepEnd, info.StartTime, tempFile, info.VideoStreams[0].TimeBase, until,
            clampEarlyCues: info.ExtraStreams > 0, side, info.PictureOrdinal,
            SplitArgsBuilder.LeftOutTracks(info, writtenAs),
            SplitArgsBuilder.LeftOutSounds(info, writtenAs));
    }

    /// <summary>
    /// T-377: the side file of the tracks that are not picture or sound, or null when it could not be written or read: each part then
    /// takes them from the source, and its run reads further.
    /// </summary>
    private async Task<SideStreams?> WriteSideStreamsAsync(
        SplitRequest req, MediaInfo info, IReadOnlyList<int> pictureAndSound, string tempDir, string ext, CancellationToken ct)
    {
        // A Matroska source's tracks and attachments go into a Matroska file, whatever the parts are named.
        var matroska = SplitArgsBuilder.IsMatroskaContainer(info.Container);
        var path = Path.Combine(tempDir, "side" + (matroska ? ".mkv" : ext));
        var writer = PartMuxer.For(info, ext);
        var args = SplitArgsBuilder.SideStreamsFile(
            FfmpegInputPath(req), path, matroska, SplitArgsBuilder.LeftOutTracks(info, writer.WrittenAs));
        if (!matroska)
        {
            writer.Apply(args); // T-346: a Matroska side file is ffmpeg's Matroska muxer's, which holds what its source held
        }

        AssertCopyInvariant(args);
        var result = await _runner.RunAsync(args, null, null, ct).ConfigureAwait(false);
        if (result.ExitCode != 0
            || await AskAsync(() => _probe.ProbeAsync(path, ct)).ConfigureAwait(false) is not ProbeResult.ProbeSucceeded written)
        {
            return null;
        }

        return new SideStreams(path, written.Info.StartTime, pictureAndSound, matroska);
    }

    /// <summary>
    /// The aim of the part that starts on <paramref name="keyframe"/> (T-371): W, a lead before it, when a seek there lands at or before
    /// the keyframe and, on Matroska, finds the sound that far back; else an earlier keyframe, up to 8 back; else the file's start. Null
    /// when the demuxer could not say where any of the seeks tried lands.
    /// </summary>
    private async Task<SettledAim?> SettleAimAsync(
        string path, MediaInfo info, IReadOnlyList<TimeSpan> keyframes, TimeSpan keyframe, CancellationToken ct)
    {
        var zero = keyframe - SmartCutArgsBuilder.EndTrimSeekLead;
        var asked = false;
        var answered = false;
        var earlier = keyframes.Where(k => k < zero).Reverse().Take(MaxAimsBack);
        foreach (var aim in earlier.Prepend(zero))
        {
            // Nearer the start than the offset ffmpeg takes off a seek by itself, or before 0 where nothing can be asked.
            if (aim < TimeSpan.Zero || aim - info.StartTime <= SplitArgsBuilder.FfmpegSeekOffset)
            {
                break;
            }

            asked = true;
            var landed = await SeekAim.LandingAsync(_landing!, path, aim, ct).ConfigureAwait(false);
            answered |= landed is not null;
            if (landed is null || landed.Value - keyframe > SeekAim.LandingTolerance)
            {
                continue;
            }

            if (SplitArgsBuilder.IsMatroskaContainer(info.Container) && info.AudioStreams.Count > 0
                && await AskAsync(() => _landing!.SoundReachesBackAsync(path, aim, zero, ct)).ConfigureAwait(false) != true)
            {
                continue;
            }

            return new SettledAim(aim);
        }

        // The file's start, which is always right, unless the demuxer could not say where any seek lands.
        return asked && !answered ? null : new SettledAim(null);
    }

    /// <summary>
    /// T-371, T-372: whether an all-parts split is written one run a part instead of by the segment muxer: a cut lags more than
    /// <see cref="MaxMuxerLag"/> (in a file with sound) or its keyframe has leading pictures (an open GOP), and every part's aim is settled
    /// (into <paramref name="settled"/>). Every cut is asked until one says yes: a file can have leading pictures at a late cut only. A set
    /// that stays on the muxer although it should not, or with a cut that could not be checked, says so in <paramref name="warnings"/>.
    /// </summary>
    private async Task<bool> ReroutesFullSetAsync(
        SplitRequest req,
        MediaInfo info,
        IReadOnlyList<TimeSpan> keyframes,
        SplitPlan plan,
        Dictionary<TimeSpan, SettledAim> settled,
        List<string> warnings,
        CancellationToken ct)
    {
        if (!TakesSeekRoute(req, info, keyframes) || info.VideoStreams[0].VideoDelay is not > 0)
        {
            return false;
        }

        var path = req.InputPath;
        var hasSound = info.AudioStreams.Count > 0;
        IReadOnlyList<KeyframeSeekPoint>? points = !hasSound || _keyframeTimes is null
            ? null
            : await AskAsync(() => _keyframeTimes.GetKeyframeSeekPointsAsync(path, ct)).ConfigureAwait(false);
        var unread = false;
        var reroute = false;
        foreach (var cut in plan.InteriorSnappedCuts)
        {
            TimeSpan? lag = null;
            foreach (var point in points ?? Array.Empty<KeyframeSeekPoint>())
            {
                if ((point.Presentation - cut).Duration() <= SeekAim.LandingTolerance)
                {
                    lag = point.Presentation - point.Decoding;
                    break;
                }
            }

            // The scan's lag settles it without reading the cut.
            // A Matroska list read from the file's Cues comes with no decoding times (T-369): this cut's is read on its own.
            var matroska = SplitArgsBuilder.IsMatroskaContainer(info.Container);
            if (hasSound && lag is null && matroska)
            {
                lag = await AskAsync(() => _landing!.GetKeyframeLagAsync(path, cut, ct)).ConfigureAwait(false);
            }

            if (hasSound && lag > MaxMuxerLag)
            {
                reroute = true;
                break;
            }

            var edge = await AskAsync(() => _landing!.GetKeyframeEdgeAsync(path, cut, ct)).ConfigureAwait(false);
            if (edge is null)
            {
                unread = true;
                continue;
            }

            // A Matroska edge's lag is not to be used (ISeekLandingProbe): with no lag from the scan or that read, it is not known.
            if (edge.HasLeadingPictures || (hasSound && lag is null && !matroska && edge.Lag > MaxMuxerLag))
            {
                reroute = true;
                break;
            }

            unread |= hasSound && lag is null && matroska;
        }

        if (!reroute)
        {
            if (unread)
            {
                warnings.Add(UncheckedSetWarning);
            }

            return false;
        }

        foreach (var segment in plan.Segments.Skip(1))
        {
            var aim = keyframes.Any(k => (k - segment.SnappedStart).Duration() <= SeekAim.LandingTolerance)
                ? await SettleAimAsync(path, info, keyframes, segment.SnappedStart, ct).ConfigureAwait(false)
                : null;
            if (aim is null)
            {
                warnings.Add(UncheckedSetWarning);
                return false;
            }

            settled[segment.SnappedStart] = aim.Value;
        }

        return true;
    }

    /// <summary>A probe question that throws (anything but a cancellation) cannot say, which is the same as null.</summary>
    private static async Task<T?> AskAsync<T>(Func<Task<T>> question)
    {
        try
        {
            return await question().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return default;
        }
    }

    /// <summary>
    /// The seek anchor of one selected part (<see cref="SplitArgsBuilder.PerSegment"/>'s <c>seekAnchor</c>), or null for a seek at the
    /// keyframe itself. MP4 and QuickTime (T-237): the keyframe's own time when a seek aimed there lands
    /// on it, else the first later aim that does, asked of the demuxer (<see cref="SeekAim"/>); when none does, the part is written from
    /// the keyframe's own aim and says so in the result's warnings. Every other container, a probe that cannot be asked, a part that
    /// starts at or before the first keyframe (the seek clamps to the file's start) and a start that is no keyframe at all: null.
    /// </summary>
    private async Task<TimeSpan?> AnchorAsync(
        string inputPath,
        string? container,
        TimeSpan start,
        int oneBasedIndex,
        IReadOnlyList<TimeSpan> keyframes,
        TimeSpan fileEnd,
        List<string> warnings,
        CancellationToken ct)
    {
        if (!SplitArgsBuilder.IsMovContainer(container) || _landing is null || keyframes.Count == 0 || start <= TimeSpan.Zero || start <= keyframes[0])
        {
            return null;
        }

        // A part starts on a keyframe, except the first, which starts at the file's start; when the file's first keyframe is before
        // zero (a re-cut made without shifting its timestamps) that start is not a keyframe, and no seek could "land on" it.
        if (!keyframes.Any(k => (k - start).Duration() <= SeekAim.LandingTolerance))
        {
            return null;
        }

        var after = start + TimeSpan.FromMilliseconds(1);
        var next = keyframes.FirstOrDefault(k => k > after);
        var choice = await SeekAim.ChooseAsync(_landing, inputPath, start, next > TimeSpan.Zero ? next : fileEnd, ct).ConfigureAwait(false);
        if (choice.Outcome == SeekAim.Outcome.Unresolved)
        {
            warnings.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Part {oneBasedIndex} may not start on its keyframe at {start.TotalSeconds:0.###} s: a seek to it lands on another keyframe in this video, and no other aim fixed that."));
        }

        return choice.Outcome == SeekAim.Outcome.Anchored ? choice.Aim : null;
    }

    /// <summary>
    /// Where the reading of an ASF part starts (T-337), or null for the file's start, which is always right and only slower. The sound
    /// may be stored ahead of the picture by the file's preroll, so the seek goes that much before the keyframe, and a margin: from the
    /// keyframe before the part, the sound of the part's first seconds would already have gone by. (A writer whose sound is further
    /// ahead than its own preroll and the margin would still lose some; none was found.)
    /// <para>From the file's start: a file whose preroll cannot be read; one with a cover picture, which ffmpeg drops after a seek; a part so
    /// near the start that the seek would fail once ffmpeg has taken its own offset off (<see cref="SplitArgsBuilder.FfmpegSeekOffset"/>);
    /// and a seek the demuxer lands after its aim, or cannot say where, since a file's index can point later than it says.</para>
    /// </summary>
    private async Task<TimeSpan?> AsfSeekFromAsync(string inputPath, MediaInfo info, TimeSpan start, CancellationToken ct)
    {
        if (_landing is null || info.VideoStreams.Any(v => v.IsCoverPicture) || AsfHeader.Preroll(inputPath) is not { } preroll)
        {
            return null;
        }

        var aim = start - preroll - SplitArgsBuilder.AsfRewindMargin;
        if (aim - info.StartTime <= SplitArgsBuilder.FfmpegSeekOffset)
        {
            return null;
        }

        return await SeekAim.LandingAsync(_landing, inputPath, aim, ct).ConfigureAwait(false) <= aim ? aim : null;
    }

    /// <summary>
    /// T-272 (SPEC-001 I22): the input path as ffmpeg is handed it — the full path. The copy-invariant guard compares every
    /// token with <see cref="SplitArgsBuilder.ForbiddenEncoderTokens"/>, and a relative input called <c>aac</c> or <c>h264</c>
    /// used to equal one and be refused as a re-encode. A full path always holds a folder separator, so no path token can
    /// equal a bare flag or codec name. Messages keep naming <see cref="SplitRequest.InputPath"/> as the user gave it.
    /// </summary>
    private static string FfmpegInputPath(SplitRequest req) => Path.GetFullPath(req.InputPath);

    /// <summary>Assert the stream-copy invariant at runtime (not just in tests) before launching ffmpeg.</summary>
    private static void AssertCopyInvariant(FfmpegArgs args)
    {
        if (!SplitArgsBuilder.SatisfiesCopyInvariant(args.ToList()))
        {
            throw new SplitException(
                "Internal error: built ffmpeg command violates the stream-copy invariant (would re-encode). Refusing to run.");
        }
    }

    /// <summary>
    /// Turn a non-zero ffmpeg result into the mapped, friendly <see cref="SplitException"/> (persisting
    /// the full stderr to a per-run log). No-op on success. Shared by both extraction paths.
    /// </summary>
    private void ThrowIfFailed(FfmpegResult result, FfmpegArgs args)
    {
        if (result.Success)
        {
            return;
        }

        // Classify via the signature+exit-code mapper so the CAUSE is the headline — a disk-full write
        // (exit -28 / ENOSPC) is reported as such even when the stderr tail only carries a benign
        // warning that would otherwise be surfaced as the (misleading) failure text.
        var mapped = FfmpegErrorMapper.Map(result);
        var fullStdErr = result.StdErrText;

        // Persist the FULL stderr (+ command + exit code + timestamp) to a per-run log. Best-effort.
        var command = "ffmpeg " + string.Join(" ", args.ToList());
        var logPath = _logWriter.TryWrite("split", command, result.ExitCode, fullStdErr);

        throw new SplitException(
            $"{mapped.Message} (ffmpeg exit {result.ExitCode}).{Environment.NewLine}{fullStdErr}",
            logPath,
            fullStdErr);
    }

    /// <summary>
    /// T-245: the failure of a selected part ffmpeg wrote without any picture. Every planned part starts on a keyframe, so it holds at
    /// least one; ffmpeg exits 0 all the same and leaves a file of about 1 kB, which used to be handed on as a written part (and, when the
    /// original is replaced, in its place).
    /// </summary>
    private SplitException NoPicture(FfmpegResult result, FfmpegArgs args, int oneBasedIndex)
    {
        // No stderr on the exception: ffmpeg reported no error, and the screens would read it for one and lose this sentence. The log has it.
        var logPath = _logWriter.TryWrite("split", "ffmpeg " + string.Join(" ", args.ToList()), result.ExitCode, result.StdErrText);
        return new SplitException(
            $"Part {oneBasedIndex} came out with no picture, so nothing was saved: ffmpeg could not find where it starts.", logPath, fullStdErr: null);
    }

    private static void ValidateRequestShape(SplitRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.InputPath))
        {
            throw new SplitException("Input path is empty.");
        }

        if (!File.Exists(req.InputPath))
        {
            throw new SplitException($"Input file does not exist: '{req.InputPath}'.");
        }

        if (string.IsNullOrWhiteSpace(req.OutputDir))
        {
            throw new SplitException("Output directory is empty.");
        }

        if (req.CutPoints is null || req.CutPoints.Count == 0)
        {
            throw new SplitException("No cut points supplied — nothing to split.");
        }

        // Probe writability early so we fail before probing/running ffmpeg.
        try
        {
            Directory.CreateDirectory(req.OutputDir);
            var probeFile = Path.Combine(req.OutputDir, ".vsj-write-probe-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probeFile, string.Empty);
            File.Delete(probeFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SplitException($"Output directory '{req.OutputDir}' is not writable: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Move the extracted temp outputs onto their planned, user-named destinations (only the parts
    /// that were actually produced — the SELECTED ones, T-049). Doing the move AFTER ffmpeg succeeds
    /// means a cancel mid-run leaves only temp files (cleaned in finally), never a half-written FINAL
    /// segment. The returned <see cref="SplitResult.Segments"/> lists only the written parts.
    /// </summary>
    private IReadOnlyList<SplitSegment> MoveTempSegmentsIntoPlace(
        string tempDir,
        IReadOnlyList<(PlannedSegment Planned, string TempFile)> produced,
        string inputPath,
        out bool originalBinned,
        CancellationToken ct)
    {
        originalBinned = false;

        // T-122: VERIFY EVERY produced part BEFORE touching a single destination. Under
        // OutputMode.ReplaceOriginal a destination IS the user's original, so discovering a missing
        // part halfway through the loop would mean an already-clobbered master. Verify-then-replace
        // is the ordering that makes "a failed run leaves the original intact" true.
        foreach (var (_, tempFile) in produced)
        {
            if (!File.Exists(tempFile))
            {
                throw MissingSegment(tempFile);
            }
        }

        var inputFull = Path.GetFullPath(inputPath);
        var moved = new List<SplitSegment>(produced.Count);

        foreach (var (planned, tempFile) in produced)
        {
            ct.ThrowIfCancellationRequested();

            var dest = planned.OutputPath;

            if (string.Equals(Path.GetFullPath(dest), inputFull, StringComparison.OrdinalIgnoreCase))
            {
                // Replace-in-place: never a delete-then-move (that window leaves the bytes nowhere).
                originalBinned = ReplaceOriginalInPlace(tempFile, dest);
            }
            else
            {
                if (File.Exists(dest))
                {
                    File.Delete(dest); // Overwrite already permission-checked upstream.
                }

                File.Move(tempFile, dest);
            }

            moved.Add(new SplitSegment(
                Path: dest,
                Start: planned.RequestedStart,
                End: planned.RequestedEnd,
                ActualStart: planned.SnappedStart,
                Delta: planned.StartDelta));
        }

        return moved.AsReadOnly();
    }

    /// <summary>
    /// Put <paramref name="tempFile"/> where the user's ORIGINAL lives, keeping a backup throughout
    /// (T-122). The implementation now lives in <see cref="OriginalReplacer"/> so the frame-exact cut
    /// path can reuse the SAME guarantee instead of its own delete-then-move (T-130).
    /// </summary>
    private bool ReplaceOriginalInPlace(string tempFile, string originalPath)
        => new OriginalReplacer(_originalDisposer).Replace(tempFile, originalPath);

    /// <summary>
    /// Best-effort disk-space pre-flight. A stream-copy split reproduces roughly the input's byte
    /// count across its output segments, so if the output drive's available free space is knowably
    /// below the input size (plus a small margin), fail early with the friendly DiskFull message
    /// instead of letting ffmpeg hit ENOSPC (exit -28) mid-write. Free space is measured through the
    /// injected <see cref="IDiskSpaceProbe"/> (SPEC-001 I31 seam): an unmeasurable drive —
    /// unknown/UNC drive, permission, not-ready — returns <c>null</c> and silently skips the check
    /// (never a false-positive block).
    /// </summary>
    private void EnsureEnoughFreeSpace(string inputPath, string outputDir)
    {
        try
        {
            var inputSize = new FileInfo(inputPath).Length;
            if (inputSize <= 0)
            {
                return;
            }

            var root = Path.GetPathRoot(Path.GetFullPath(outputDir));
            if (string.IsNullOrEmpty(root))
            {
                return;
            }

            var free = _diskProbe.GetAvailableFreeBytes(root);
            if (free is null)
            {
                return; // Unmeasurable drive → skip the pre-flight (never a false-positive block).
            }

            // Require the input size plus a small fixed margin (segment/container overhead).
            var required = inputSize + (16L * 1024 * 1024);
            if (free.Value < required)
            {
                throw new SplitException(
                    "Not enough space to write the output — free up space or choose another output folder. " +
                    $"(need ~{inputSize / (1024 * 1024)} MB, {free.Value / (1024 * 1024)} MB free on '{root}')");
            }
        }
        catch (SplitException)
        {
            throw; // Our own friendly block — propagate.
        }
        catch
        {
            // Any measurement failure (FileInfo/Path) → skip the pre-flight.
        }
    }

    private static string ResolveOutputPath(SplitRequest req, int oneBasedIndex)
    {
        var fileName = req.NamingPatternIsLiteral
            ? req.NamingPattern // T-294: a finished name, never expanded.
            : ApplyNamingPattern(
                req.NamingPattern,
                Path.GetFileNameWithoutExtension(req.InputPath),
                GetOutputExtension(req),
                oneBasedIndex);
        return Path.GetFullPath(Path.Combine(req.OutputDir, fileName));
    }

    private static string GetOutputExtension(SplitRequest req) => OutputExtensionOf(req.InputPath);

    /// <summary>The extension a part of <paramref name="inputPath"/> takes: the source's own, or <c>.mp4</c> for none.</summary>
    private static string OutputExtensionOf(string inputPath)
    {
        var ext = Path.GetExtension(inputPath);
        return string.IsNullOrEmpty(ext) ? ".mp4" : ext;
    }

    /// <summary>
    /// Render a segment filename from the pattern. Supports <c>{name}</c>, <c>{ext}</c>,
    /// <c>{index}</c> and a zero-padded form <c>{index:00}</c> / <c>{index:000}</c>.
    /// The pattern is read once: what a token inserts is never expanded again (T-294).
    /// </summary>
    internal static string ApplyNamingPattern(string pattern, string name, string ext, int index)
    {
        var effective = string.IsNullOrWhiteSpace(pattern) ? SplitRequest.DefaultNamingPattern : pattern;

        return NamingTokens.Replace(effective, token => token.Value switch
        {
            "{name}" => name,
            "{ext}" => ext,
            // {index} pads to nothing; {index:00} pads to the number of characters after the colon.
            _ => index.ToString(CultureInfo.InvariantCulture).PadLeft(token.Groups["pad"].Length, '0'),
        });
    }

    private static readonly Regex NamingTokens =
        new(@"\{name\}|\{ext\}|\{index(?::(?<pad>[^{}]*))?\}", RegexOptions.CultureInvariant);

    /// <summary>
    /// A minimal SYNCHRONOUS <see cref="IProgress{T}"/> — invokes the handler inline on the reporting
    /// thread (the ffmpeg stderr reader), unlike <see cref="Progress{T}"/> which posts to a captured
    /// synchronization context. Core has no UI context to marshal to, and the muxer per-part derivation
    /// (T-069) must run in-order on the same thread that parsed each ffmpeg <c>time=</c> line, so a
    /// straight synchronous relay is what we want here (the outer UI reporter the App passes is itself a
    /// context-marshalling <c>Progress&lt;T&gt;</c>, so UI-thread affinity is still honoured downstream).
    /// </summary>
    private sealed class SyncProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;

        public SyncProgress(Action<T> handler) => _handler = handler;

        public void Report(T value) => _handler(value);
    }
}
