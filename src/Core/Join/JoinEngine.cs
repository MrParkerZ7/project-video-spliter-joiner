using System.Globalization;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;

namespace VideoSplitJoiner.Core.Join;

/// <summary>
/// Glues several videos into one via lossless stream-copy concat (<c>-c copy</c>, concat
/// demuxer) — but ONLY when the inputs are truly concat-compatible. A pre-flight
/// compatibility check runs first; on any mismatch the join REFUSES and writes nothing,
/// returning a report that names the offending clip and the conflicting field.
/// </summary>
public interface IJoinEngine
{
    /// <summary>
    /// Probe every input (via the T-003 <see cref="IMediaProbe"/>) and compare them for concat
    /// safety, taking the first as the reference. Compares video (codec, width, height, pix_fmt,
    /// time_base) and audio (codec, sample_rate, channels, time_base). A missing file or failed probe on any
    /// input is itself reported as a mismatch — this never throws for a bad input.
    /// </summary>
    Task<CompatReport> CheckCompatibilityAsync(IReadOnlyList<string> inputPaths, CancellationToken ct = default);

    /// <summary>
    /// Run the compatibility check, then — only if compatible — stream-copy concat the inputs
    /// into <see cref="JoinRequest.OutputPath"/>. On incompatibility returns a refusal and writes
    /// NOTHING. Reports progress 0..1 against the summed input duration. A single input is
    /// passed through with the same <c>-c copy</c> command. Cancellation removes any partially
    /// written output.
    /// <paramref name="status"/> (optional, T-044) receives a stage transition as the engine enters
    /// each real phase: Checking compatibility → Joining → Finalizing → Done — synced to the actual
    /// work, never a timer. The numeric <paramref name="progress"/> channel is unchanged.
    /// </summary>
    Task<JoinResult> JoinAsync(
        JoinRequest req,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        IProgress<OperationStatus>? status = null);
}

/// <inheritdoc cref="IJoinEngine" />
public sealed class JoinEngine : IJoinEngine
{
    private readonly IFfmpegRunner _runner;
    private readonly IMediaProbe _probe;
    private readonly IClipHeadProbe? _heads;
    private readonly IOpeningKeyframeProbe? _openings;
    private readonly IRepeatedKeyframeProbe? _repeats;
    private readonly IClipEndProbe? _ends;
    private readonly IEditPiecesProbe? _pieces;
    private readonly IClipContentProbe? _contents;
    private readonly ISoundSpanProbe? _sounds;
    private readonly IClipClockProbe? _clocks;
    private readonly ErrorLogWriter _logWriter;

    /// <summary>What measures the output drive's free space; pinned by a test to be the real drive for the app's engine.</summary>
    internal IDiskSpaceProbe DiskProbe { get; }

    /// <summary>What a join asks the drive for beyond its clips' sizes (T-209): the margin of Split's and Bulk Cut's pre-flights.</summary>
    private const long PreflightMarginBytes = 16L * 1024 * 1024;

    /// <summary>How the temp sweep and a refused last step wait between tries (T-295, T-304); a test replaces it.</summary>
    internal Func<TimeSpan, Task> SweepDelay { get; set; } = Task.Delay;

    /// <summary>
    /// The longest drop filter the command carries itself (T-394); a longer one is read from a file, since Windows takes no command
    /// line past 32767 characters. A test lowers it.
    /// </summary>
    internal int LongestInlineFilter { get; set; } = 8000;

    /// <summary>How the result takes its name (T-304): a plain move that never writes over a file. Tests watch one here.</summary>
    internal Action<string, string> Rename { get; set; } = (from, to) => File.Move(from, to);

    /// <summary>Create the engine over the T-002 runner and T-003 probe.</summary>
    public JoinEngine(IFfmpegRunner runner, IMediaProbe probe)
        : this(runner, probe, new ErrorLogWriter())
    {
    }

    /// <summary>
    /// Create the engine with an explicit <see cref="ErrorLogWriter"/> (used by tests to redirect the
    /// full-error log to a temp directory).
    /// </summary>
    public JoinEngine(IFfmpegRunner runner, IMediaProbe probe, ErrorLogWriter logWriter)
        : this(runner, probe, logWriter, new DriveInfoDiskSpaceProbe())
    {
    }

    /// <summary>
    /// Full ctor with an explicit <see cref="IDiskSpaceProbe"/> (T-209, SPEC-003 I60): tests inject a fake to drive the disk
    /// pre-flight deterministically.
    /// </summary>
    public JoinEngine(IFfmpegRunner runner, IMediaProbe probe, ErrorLogWriter logWriter, IDiskSpaceProbe diskProbe)
    {
        DiskProbe = diskProbe ?? throw new ArgumentNullException(nameof(diskProbe));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _heads = probe as IClipHeadProbe; // MediaProbe is one; a probe that is not leaves the list without inpoints
        _openings = probe as IOpeningKeyframeProbe; // and one that cannot say how a clip opens leaves the result without that note
        _repeats = probe as IRepeatedKeyframeProbe; // and one that cannot compare a joint's two sides leaves every packet in
        _ends = probe as IClipEndProbe; // and one that cannot say where a clip's pictures end leaves every clip to be read whole
        _pieces = probe as IEditPiecesProbe;
        _contents = probe as IClipContentProbe; // and one that cannot say how much of a clip is there names no cut-off one
        _sounds = probe as ISoundSpanProbe; // and one that cannot say where sound lies says nothing of sound out of step
        _clocks = probe as IClipClockProbe; // and one that cannot read a clip's clock refuses none for it
        _logWriter = logWriter ?? throw new ArgumentNullException(nameof(logWriter));
    }

    /// <inheritdoc />
    public async Task<CompatReport> CheckCompatibilityAsync(
        IReadOnlyList<string> inputPaths,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inputPaths);

        return (await CheckAsync(inputPaths, ct).ConfigureAwait(false)).Report;
    }

    /// <summary>The check, and what the probe said of the clips: of every one of them, in order, where the report is compatible.</summary>
    private async Task<(CompatReport Report, IReadOnlyList<MediaInfo> Clips)> CheckAsync(
        IReadOnlyList<string> inputPaths, CancellationToken ct)
    {
        if (inputPaths.Count == 0)
        {
            return (CompatReport.Incompatible(new[]
            {
                new Mismatch("input_count", "No inputs supplied — nothing to join."),
            }), Array.Empty<MediaInfo>());
        }

        // Probe each input in order. A missing file / probe failure is a reported mismatch, not a throw.
        var infos = new List<MediaInfo>(inputPaths.Count);
        var probeFailures = new List<Mismatch>();

        for (var i = 0; i < inputPaths.Count; i++)
        {
            var clip = i + 1;
            var result = await _probe.ProbeAsync(inputPaths[i], ct).ConfigureAwait(false);
            if (result is ProbeResult.ProbeSucceeded ok)
            {
                infos.Add(ok.Info);
            }
            else
            {
                var reason = result is ProbeResult.ProbeFailed f ? f.Reason : "unknown probe error";
                probeFailures.Add(new Mismatch("probe", $"clip {clip} could not be probed: {reason}"));
            }
        }

        // If any input failed to probe we cannot vouch for compatibility — refuse with those reasons.
        if (probeFailures.Count > 0)
        {
            return (CompatReport.Incompatible(probeFailures), infos);
        }

        return (CompatChecker.Compare(infos), infos);
    }

    /// <inheritdoc />
    public async Task<JoinResult> JoinAsync(
        JoinRequest req,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        IProgress<OperationStatus>? status = null)
    {
        ArgumentNullException.ThrowIfNull(req);

        if (req.InputPaths is null || req.InputPaths.Count == 0)
        {
            return JoinResult.Refused(CompatReport.Incompatible(new[]
            {
                new Mismatch("input_count", "No inputs supplied — nothing to join."),
            }));
        }

        if (string.IsNullOrWhiteSpace(req.OutputPath))
        {
            return JoinResult.Refused(CompatReport.Incompatible(new[]
            {
                new Mismatch("output", "Output path is empty."),
            }));
        }

        // --- T-296: the output never takes the place of a clip, whatever Overwrite says (the move below deletes it). ---
        var outFull = Path.GetFullPath(req.OutputPath);
        for (var i = 0; i < req.InputPaths.Count; i++)
        {
            var clip = req.InputPaths[i];
            if (!string.IsNullOrWhiteSpace(clip) && FileIdentity.SameFile(Path.GetFullPath(clip), outFull))
            {
                return JoinResult.Refused(CompatReport.Incompatible(new[]
                {
                    new Mismatch(
                        "output_is_clip",
                        $"The output name belongs to clip {i + 1} ('{Path.GetFileName(clip)}'), and joining would delete " +
                        "that clip. Choose another output name."),
                }));
            }
        }

        // T-044: entering the compatibility pre-flight.
        status?.Report(new OperationStatus("Checking compatibility"));

        // --- Pre-flight: refuse (write nothing) on any incompatibility. ---
        var (report, clips) = await CheckAsync(req.InputPaths, ct).ConfigureAwait(false);
        if (!report.Compatible)
        {
            return JoinResult.Refused(report);
        }

        // Compatible: gather the summed duration for progress (best-effort). T-193: each ProbeAsync here re-reads
        // the pre-flight's result from MediaProbe's cache; a clip that changed since probes again and may fail.
        var totalDuration = await SumDurationsAsync(req.InputPaths, ct).ConfigureAwait(false);

        // --- Refuse to clobber an existing output unless Overwrite. ---
        if (!req.Overwrite && File.Exists(outFull))
        {
            return JoinResult.Refused(CompatReport.Incompatible(new[]
            {
                new Mismatch(
                    "output_exists",
                    $"Output '{outFull}' already exists. Pass Overwrite=true to replace it."),
            }));
        }

        // T-209 (SPEC-003 I60): a stream copy writes about the clips' bytes again, so a drive that knowably cannot hold them
        // refuses here, before the output's folder or any working file is made.
        if (SpaceRefusal(req.InputPaths, outFull) is { } full)
        {
            return JoinResult.Refused(CompatReport.Incompatible(new[] { new Mismatch("disk_space", full) }));
        }

        var outDir = Path.GetDirectoryName(outFull);
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        // --- Write the concat list file + a temp output, then move into place (cancel-safe). ---
        var listFile = Path.Combine(Path.GetTempPath(), "vsj-join-" + Guid.NewGuid().ToString("N") + ".txt");
        var tempOut = outFull + ".vsj-join-" + Guid.NewGuid().ToString("N") + Path.GetExtension(outFull);
        var filterFile = listFile + ".bsf"; // written only for a drop filter too long for the command line

        // Set once a refused last step has thrown: its error says whether the working file stayed.
        var accountedFor = false;

        try
        {
            // T-353: a data track of no known codec is left out, and so is a track of clip 1's that a later clip's would be written
            // into; refused where that would take sound, picture or subtitles with it.
            var data = DataTracksOf(clips, Path.GetExtension(outFull));

            // T-444: a DVD's LPCM sound and subtitles go into few kinds of file, and some others take them as data nothing reads.
            // Asked ahead of the data track below, whose names would lose them.
            if (data.Refusal is null && DvdTrackRefusal(clips[0], data.OwnTracks, outFull) is { } disc)
            {
                return JoinResult.Refused(CompatReport.Incompatible(new[]
                {
                    new Mismatch("dvd_track", disc),
                }));
            }

            // T-443: a data track ffmpeg knows (a GoPro's gpmd) that the join would copy stops ffmpeg in a kind of file that takes
            // none. Asked ahead of the MP4 subtitle below: the names given here keep both.
            var held = data.Refusal is null && TakesNoDataTrack(outFull) ? KnownDataTracksCopied(clips[0], data.OwnTracks) : 0;
            if (held > 0)
            {
                return JoinResult.Refused(CompatReport.Incompatible(new[]
                {
                    new Mismatch("data_track", DataTrackRefusal(held, clips[0], outFull)),
                }));
            }

            // T-404: Matroska takes no MP4 text subtitle, and a stream copy cannot turn it into one it takes (I21).
            if (IsMatroskaName(outFull) && CompatChecker.HasMp4Subtitle(clips[0]))
            {
                return JoinResult.Refused(CompatReport.Incompatible(new[]
                {
                    new Mismatch("mp4_subtitle", Mp4SubtitleRefusal(req.InputPaths[0], outFull)),
                }));
            }

            // T-446: a subtitle the output's writer does not hold is written as data nothing reads, or left out, and the join
            // reported done. Behind the two above, whose names keep the DVD sound and the data as well.
            if (data.Refusal is null && LostSubtitleRefusal(clips[0], req.InputPaths[0], data.OwnTracks, outFull) is { } lost)
            {
                return JoinResult.Refused(CompatReport.Incompatible(new[]
                {
                    new Mismatch("subtitle_track", lost),
                }));
            }

            if (data.Refusal is not null)
            {
                return JoinResult.Refused(CompatReport.Incompatible(new[]
                {
                    new Mismatch("track_layout", data.Refusal),
                }));
            }

            // T-445, T-447: a stream's broken clock and a program stream's untimed pictures would be written at wrong times, with
            // the join reported done.
            // Read from all its packets, so asked after the cheaper refusals.
            var mistimed = await MistimedAsync(req.InputPaths, clips, outFull, status, ct).ConfigureAwait(false);
            if (mistimed.Count > 0)
            {
                return JoinResult.Refused(CompatReport.Incompatible(mistimed));
            }

            var starts = await HiddenStartsAsync(req.InputPaths, outFull, ct).ConfigureAwait(false);
            var (inpoints, hiding) = (starts.Inpoints, starts.Hiding);

            // T-356: a clip that cannot be joined cleanly into this output refuses the join, before ffmpeg.
            if (starts.Unjoined.Count > 0)
            {
                return JoinResult.Refused(CompatReport.Incompatible(new[]
                {
                    new Mismatch("pcm_hidden_start", PcmGapRefusal(starts)),
                }));
            }

            var midGroup = await MidGroupStartsAsync(req.InputPaths, ct).ConfigureAwait(false);

            var ends = await ClipEndsAsync(req.InputPaths, clips, inpoints, data.Lengths, ct).ConfigureAwait(false);

            // T-412: room is made by stating the clip before longer, and a header can state no length to add to.
            if (UnmeasuredBefore(starts.Behind, clips, ends) is { } unmeasured)
            {
                return JoinResult.Refused(CompatReport.Incompatible(new[]
                {
                    new Mismatch("no_length", NoLengthRefusal(unmeasured)),
                }));
            }

            ends = WithRoomFor(starts.Behind, clips, inpoints, ends);

            var joints = await RepeatedPicturesAsync(req.InputPaths, inpoints, starts.Behind, ends, starts.OpensAt, ct)
                .ConfigureAwait(false);

            // T-415: a clip cut off part way still states its whole length, and the clip after it is placed by that.
            var shortClips = await ShortClipsAsync(req.InputPaths, clips, inpoints, joints.Lengths, ends, status, ct)
                .ConfigureAwait(false);

            // T-411: an MP4, MOV or AVI holds uncompressed sound with no times, so where it ends apart from its pictures the
            // rest of the sound moves.
            var drift = await SoundDriftNoteAsync(req.InputPaths, clips, inpoints, joints.Lengths, ends, outFull, status, ct)
                .ConfigureAwait(false);

            var listBody = JoinArgsBuilder.RenderConcatList(req.InputPaths, inpoints, joints.Lengths, ends.Cuts);
            await File.WriteAllTextAsync(listFile, listBody, ct).ConfigureAwait(false);

            var filter = JoinArgsBuilder.DropFilter(joints.Repeated, joints.Hidden);
            var inFile = filter?.Length > LongestInlineFilter;
            if (inFile)
            {
                await File.WriteAllTextAsync(filterFile, filter, ct).ConfigureAwait(false);
            }

            var args = JoinArgsBuilder.ConcatCopy(
                listFile, tempOut, data.IgnoreUnknown, data.OwnTracks, starts.KeepsTimes, joints.Repeated, joints.PictureOrdinal,
                joints.Hidden, inFile ? filterFile : null, keepLeading: starts.OpensAt is not null,
                // T-444 (SPEC-003 I54): a program stream states a presentation time for some of its packets only.
                workOutTimes: req.InputPaths.Where((path, i) => ProgramStream.Is(path, clips[i].Container)).Any());

            // Enforce the copy invariant at runtime, not just in tests.
            if (!JoinArgsBuilder.SatisfiesCopyInvariant(args.ToList()))
            {
                return JoinResult.Refused(CompatReport.Incompatible(new[]
                {
                    new Mismatch(
                        "invariant",
                        "Internal error: built ffmpeg command violates the stream-copy invariant (would re-encode). Refusing to run."),
                }));
            }

            // T-044: inputs are compatible + the concat list is written — entering the ffmpeg join.
            status?.Report(new OperationStatus(
                "Joining",
                req.InputPaths.Count == 1 ? "1 clip" : $"{req.InputPaths.Count} clips"));

            var result = await _runner.RunAsync(args, totalDuration, progress, ct).ConfigureAwait(false);
            // T-412: ffmpeg takes a clip it cannot go on reading as ended and exits 0, with every clip after it left out.
            var stoppedPartway = result.Success && result.InputFailed;
            if (!result.Success || stoppedPartway)
            {
                var fullStdErr = result.StdErrText;

                // Persist the FULL stderr (+ command + exit code + timestamp) to a per-run log so the
                // user has the complete output, not just the tail. Best-effort — a write failure
                // returns null and never aborts the (already-failing) op.
                var command = "ffmpeg " + string.Join(" ", args.ToList())
                    + (inFile ? Environment.NewLine + "the file it read its filter from held: " + filter : string.Empty);
                var logPath = _logWriter.TryWrite("join", command, result.ExitCode, fullStdErr);

                // T-209: a run that filled the drive is told apart, so the screen says to free space, not to drop a clip.
                var field = FfmpegErrorMapper.Map(result).Category == ErrorCategory.DiskFull ? "disk_space" : "ffmpeg";

                return JoinResult.RefusedWithLog(
                    CompatReport.Incompatible(new[]
                    {
                        new Mismatch(
                            field,
                            (stoppedPartway
                                ? StoppedPartway(result.ReachedTime)
                                : $"ffmpeg concat failed (exit {result.ExitCode}).")
                            + $" Last output:{Environment.NewLine}{fullStdErr}"),
                    }),
                    logPath,
                    fullStdErr);
            }

            // T-044: ffmpeg finished — entering the finalize phase (temp→move into place).
            status?.Report(new OperationStatus("Finalizing"));

            // Move the temp output into place. Only the asked-for name may hold a file to replace, and only under
            // Overwrite; the move refuses any other. T-304: a short hold is waited out, the file replaced steps aside
            // until the result is in place, and a refusal that lasts removes the working file.
            string name;
            string? warning;
            try
            {
                (name, warning) = await OutputPublisher.PublishAsync(
                    tempOut,
                    outFull,
                    "The joined file",
                    () =>
                    {
                        var target = NameToTake(req, outFull);
                        return (target, req.Overwrite && target == outFull);
                    },
                    Rename,
                    SweepDelay).ConfigureAwait(false);
            }
            catch (IOException)
            {
                accountedFor = true;
                throw;
            }

            progress?.Report(1.0);
            status?.Report(new OperationStatus("Done", null, 1.0));
            var notes = new[]
                {
                    ShortNote(shortClips), drift, StartLeftOutNote(starts.StartLeftOut), HiddenStartNote(hiding), PiecesNote(ends.Pieced),
                    MidGroupNote(midGroup), DataTrackNote(data.Dropped), UnreadSoundNote(data.UnreadSounds),
                    FurtherSoundNote(data.FurtherSounds), data.LeftOut, SpareTracksNote(data.SparesLeft), ChapterNote(clips),
                    data.Navigation ? SplitArgsBuilder.NavigationNote : null, warning,
                }
                .Where(n => n is not null)
                .ToList();
            return JoinResult.Ok(name, notes.Count == 0 ? null : string.Join(" ", notes));
        }
        finally
        {
            // However the run ended, no working file stays beside the videos; a published one has left this name. The
            // killed ffmpeg, or a scanner, can still hold it for a moment (T-295). Not after a refused last step: a
            // later delete would remove a file its error has just named.
            if (!accountedFor)
            {
                await TempSweep.DeleteAsync(tempOut, SweepDelay).ConfigureAwait(false);
            }

            await TempSweep.DeleteAsync(listFile, SweepDelay).ConfigureAwait(false);
            await TempSweep.DeleteAsync(filterFile, SweepDelay).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// T-209: why the output's drive knowably cannot hold the joined file, or null. The clips' summed sizes (a clip listed twice
    /// counts twice) and a margin must be free. The working file lies beside the output, so both are on one drive, and a file
    /// being overwritten gives no room: it stays until the result is whole. Best-effort, as SPEC-001 I31: a drive that cannot be
    /// measured, or a clip whose size cannot be read, blocks nothing.
    /// </summary>
    private string? SpaceRefusal(IReadOnlyList<string> inputPaths, string outFull)
    {
        const long MegaByte = 1024 * 1024;
        try
        {
            var root = Path.GetPathRoot(outFull);
            if (string.IsNullOrEmpty(root) || DiskProbe.GetAvailableFreeBytes(root) is not { } free)
            {
                return null;
            }

            var needed = inputPaths.Sum(path => new FileInfo(path).Length) + PreflightMarginBytes;

            // What is needed is rounded up and what is free down, so the two never read as enough.
            return free >= needed
                ? null
                : $"Not enough space on '{root}' for the joined file: it needs about {(needed + MegaByte - 1) / MegaByte} MB, "
                    + $"and {free / MegaByte} MB is free.";
        }
        catch
        {
            return null; // what cannot be measured blocks nothing
        }
    }

    /// <summary>
    /// T-445, T-447 (SPEC-003 I56-I58): why the join would write a program or transport stream's pictures at wrong times; empty
    /// where it would not. A clock that starts again partway puts what follows on top of what went before, and one that jumps
    /// ahead, the sound with it, leaves one picture on screen for the jump, whatever the output. A program stream's picture with
    /// no time, which ffmpeg works out for MPEG-1 and MPEG-2 video only, loses its place where pictures are reordered, unless
    /// the output holds pictures with no time as the clip does (<see cref="HoldsUntimedPictures"/>). A clip whose packets cannot
    /// be read is left to ffmpeg.
    /// </summary>
    private async Task<List<Mismatch>> MistimedAsync(
        IReadOnlyList<string> inputPaths, IReadOnlyList<MediaInfo> clips, string outFull, IProgress<OperationStatus>? status,
        CancellationToken ct)
    {
        var found = new List<Mismatch>();
        var untimed = new List<int>();
        var codecs = new List<string>();
        if (_clocks is null)
        {
            return found;
        }

        for (var i = 0; i < inputPaths.Count; i++)
        {
            var programStream = ProgramStream.Is(inputPaths[i], clips[i].Container);
            if (!(programStream || SplitArgsBuilder.IsTransportStreamContainer(clips[i].Container))
                || MainPicture(clips[i]) is not { } picture)
            {
                continue;
            }

            // Every packet is read, which takes a while for a large file.
            status?.Report(new OperationStatus("Checking compatibility", $"clip {i + 1} of {inputPaths.Count}"));

            ClipClock? clock;
            ClockJump? jump = null;
            var canCut = false; // the Split tab cuts only at a keyframe with a time, and not at the first
            TimeSpan? allowed = null; // the step a split of the file lets its clock take, where over ffmpeg's own limit
            try
            {
                clock = await _clocks.GetClipClockAsync(inputPaths[i], ct).ConfigureAwait(false);
                jump = await _clocks.GetClockJumpAsync(inputPaths[i], ct).ConfigureAwait(false);
                var breakAt = clock?.BreaksAfter is { } into ? clips[i].StartTime + into : jump?.From;
                if (breakAt is { } at)
                {
                    // Only a cut before the break works: after it, the split finds none of its planned times.
                    var keyframes = await _probe.GetKeyframesAsync(inputPaths[i], ct).ConfigureAwait(false);
                    canCut = keyframes.Count > 1 && keyframes[1] < at;
                    allowed = await SplitEngine.ClockStepAsync(_probe as IHeadKeyframeProbe, inputPaths[i], clips[i], ct)
                        .ConfigureAwait(false);
                }
            }
            catch (FfprobeException)
            {
                continue;
            }

            // Where the split allows a long step, for a still picture elsewhere, only a jump well over it is mended: its
            // sound's gap too must be over that step, and up to a limit's worth of the jump may hold sound (measured).
            var jumpsMended = jump is null || allowed is not { } limit || jump.Shortest > limit + MendedStep;
            if (clock?.BreaksAfter is { } after)
            {
                // In a transport stream ffmpeg, reading it for a split, mends a step back only over its limit (measured).
                var splitHelps = programStream
                    || (jumpsMended && (clock.ShortestStepBack is not { } step || step > (allowed ?? MendedStep)));
                found.Add(new Mismatch(
                    "clock_restart", ClockRestartRefusal(i + 1, inputPaths[i], after, programStream, splitHelps, canCut)));
            }
            else if (jump is not null)
            {
                found.Add(new Mismatch(
                    "clock_jump", ClockJumpRefusal(i + 1, inputPaths[i], jump, clips[i].StartTime, jumpsMended, canCut)));
            }

            if (programStream && clock is { UntimedPictures: true } && picture is { VideoDelay: > 0 }
                && picture.CodecName is not ("mpeg1video" or "mpeg2video")
                && !HoldsUntimedPictures(outFull, picture.CodecName))
            {
                untimed.Add(i + 1);
                codecs.Add(MediaFormat.FriendlyCodec(picture.CodecName));
            }
        }

        if (untimed.Count > 0)
        {
            found.Add(new Mismatch("untimed_pictures", UntimedRefusal(untimed, codecs.Distinct().ToList(), outFull)));
        }

        return found;
    }

    /// <summary>
    /// T-445: the output names that hold a picture with no time as a program stream does (measured with the bundled build on
    /// H.264 and HEVC with B-pictures): program and transport streams, and AVI and ASF, which keep H.264 only. An MP4 or MOV
    /// gives such a picture another's time, and Matroska takes none.
    /// </summary>
    private static bool HoldsUntimedPictures(string outputPath, string codec) =>
        IsTransportName(outputPath) || Path.GetExtension(outputPath).ToLowerInvariant() switch
        {
            ".mpg" or ".mpeg" or ".vob" or ".dvd" => true,
            ".avi" or ".asf" or ".wmv" => codec == "h264",
            _ => false,
        };

    /// <summary>The step of a clock ffmpeg takes for running: a larger one it mends where it reads a file itself.</summary>
    private static readonly TimeSpan MendedStep = TimeSpan.FromSeconds(10);

    /// <summary>
    /// T-445, T-447: why a clip whose clock starts again is refused, and the way that works: a split of the file with a cut
    /// before that point writes its times as one running clock, so its parts join. Where <paramref name="canCut"/> is false (no
    /// keyframe there, as in a short file of H.264, whose keyframes mostly have no time) the Split tab has nowhere to cut, and
    /// that is said. Where <paramref name="splitHelps"/> is false (a transport stream whose clock goes back somewhere by no
    /// more than the step a split allows, 10 s unless a still picture raises it, or that holds a jump it would keep) the
    /// parts keep a still stretch, so no split is named.
    /// </summary>
    private static string ClockRestartRefusal(
        int clip, string path, TimeSpan after, bool programStream, bool splitHelps, bool canCut)
    {
        var cause = programStream ? "as a disc can at a title or cell boundary" : "as stream segments put end to end can";
        var way = ClockBreakWay(splitHelps, canCut);
        return $"Clip {clip} ('{Path.GetFileName(path)}') holds a clock that starts again about {RoundedTime(after)} in, {cause}: "
            + "joined as it is, the pictures after that point would be written at wrong times. " + way;
    }

    /// <summary>The way to join a clip whose clock breaks, as the end of its refusal (T-445, T-447).</summary>
    private static string ClockBreakWay(bool splitHelps, bool canCut) =>
        !splitHelps
            ? "It cannot be joined as it is, and a split would not mend its clock. Where it was put together from separate "
                + "files, join those in its place."
            : canCut
                ? "To join: split that file in two on the Split tab with a cut before that point, and join the two parts in its place."
                : "It cannot be joined: the Split tab finds no place to cut it before that point.";

    /// <summary>
    /// T-447: why a clip whose clock jumps ahead, the sound with it, is refused. The way that works is a split with a cut
    /// before the jump: the part that holds it is read as one running clock.
    /// </summary>
    private static string ClockJumpRefusal(
        int clip, string path, ClockJump jump, TimeSpan fileStart, bool splitHelps, bool canCut)
    {
        var into = jump.From > fileStart ? jump.From - fileStart : TimeSpan.Zero;
        return $"Clip {clip} ('{Path.GetFileName(path)}') holds a clock that jumps {RoundedTime(jump.Length)} ahead about "
            + $"{RoundedTime(into)} in, picture and sound together, as recordings put end to end can: joined as it is, one "
            + "picture would stay on screen for that long. " + ClockBreakWay(splitHelps, canCut);
    }

    private static string RoundedTime(TimeSpan time) =>
        MediaFormat.FormatDuration(TimeSpan.FromSeconds(Math.Round(time.TotalSeconds)));

    /// <summary>T-445: why clips whose pictures have no time are refused for this output, and the names that keep them.</summary>
    private static string UntimedRefusal(IReadOnlyList<int> clips, IReadOnlyList<string> codecs, string outFull) =>
        $"{ClipNames(clips)} {(clips.Count == 1 ? "holds" : "hold")} {string.Join(" and ", codecs)} pictures with no time in an "
        + $"MPEG program stream, and a file ending in {Path.GetExtension(outFull).ToLowerInvariant()} cannot hold them at their "
        + "right times. To join: give the output a name ending in .ts or .mpg.";

    /// <summary>
    /// T-415 (SPEC-003 I45): the clips that hold less than they state, as one cut off part way does (a partial download, a
    /// recording that stopped). Its header still states the whole length, and the concat demuxer places the next clip by it,
    /// so the joined file held a stretch with nothing in it, with no word; ffmpeg prints no error where the file stops between
    /// two packets. Each clip is asked where its packets end. Two figures are held against that: where the file says its
    /// picture and sound end (<see cref="StatedEnd"/>), short of which something is lost, and where the join places the next
    /// clip, short of which the result has a gap. A Matroska header's length also counts a subtitle that runs on, so a file
    /// with a subtitle track has lost something only where it is shorter than it says it is, and so has one that states no
    /// size. An AVI, whose length ffmpeg counts from what it holds, is also asked whether its header states
    /// more bytes than it has. Nothing is refused: all the footage there is, is in the result, and a sound file may state more
    /// than its packets show.
    /// </summary>
    private async Task<List<ShortClip>> ShortClipsAsync(
        IReadOnlyList<string> inputPaths, IReadOnlyList<MediaInfo> clips, IReadOnlyList<TimeSpan?> inpoints,
        IReadOnlyList<TimeSpan?> lengths, ClipEnds ends, IProgress<OperationStatus>? status, CancellationToken ct)
    {
        var found = new List<ShortClip>();
        if (_contents is null)
        {
            return found;
        }

        TimeSpan? at = TimeSpan.Zero; // where the clip being looked at starts in the result
        for (var i = 0; i < inputPaths.Count; i++)
        {
            var info = clips[i];
            var from = inpoints[i] ?? info.StartTime;
            var placed = info.StartTime + info.Duration; // where the next clip goes, as a source time of this one
            var followed = i < inputPaths.Count - 1;

            // A clip of several pieces has no one time that ends it: its packets' times run over one another (T-349).
            if (info.Duration > TimeSpan.Zero && SourceContent.StatesItsLength(info.Container) && !ends.Pieced.Contains(i + 1))
            {
                // A clip cut off part way with no index is read whole, which takes a while for a large one.
                status?.Report(new OperationStatus("Checking compatibility", $"clip {i + 1} of {inputPaths.Count}"));

                var held = await SourceContent.ReadAsync(_contents, inputPaths[i], info, ct).ConfigureAwait(false);
                var (cutByHeader, stated, lost) = (held.CutByHeader, held.Stated, held.Lost);
                TimeSpan? gap = null, gapAt = null;
                // A gap is said whatever the header tells of the file: the join places the next clip there either way.
                if (held.Reached is { } reached && followed && placed - reached > SourceContent.ShortSlack(info))
                {
                    gap = placed - reached;
                    gapAt = at + (reached > from ? reached - from : TimeSpan.Zero);
                }

                if (cutByHeader || lost is not null || gap is not null)
                {
                    found.Add(new ShortClip(i + 1, cutByHeader, lost, stated - from, gap, gapAt));
                }
            }

            at += lengths[i]
                ?? (ends.Cuts[i] is { } cut ? cut - from : info.Duration > TimeSpan.Zero ? placed - from : (TimeSpan?)null);
        }

        return found;
    }

    /// <summary>How far the sound may move from its pictures with no word (T-411): about where a viewer starts to notice.</summary>
    private static readonly TimeSpan SoundDriftSaid = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// T-411 (SPEC-003 I46): what a join says where uncompressed (PCM) sound gets out of step with its pictures. An MP4, MOV or
    /// AVI holds such sound sample after sample, with no times of its own, while each clip's pictures are placed by the clip's
    /// length. So where a clip's sound does not last as long as that, all later sound moves by the difference, and it adds up
    /// clip by clip; where a clip's sound starts later in it than the first one's does, it moves as much again. A Matroska
    /// file holds each packet's time, so nothing is asked for one. Each clip is asked where its sound starts, and all but the
    /// last where it ends (<see cref="ISoundSpanProbe"/>). What cannot be measured ends the count there. Nothing is refused and
    /// nothing changed.
    /// </summary>
    private async Task<string?> SoundDriftNoteAsync(
        IReadOnlyList<string> inputPaths, IReadOnlyList<MediaInfo> clips, IReadOnlyList<TimeSpan?> inpoints,
        IReadOnlyList<TimeSpan?> lengths, ClipEnds ends, string outFull, IProgress<OperationStatus>? status, CancellationToken ct)
    {
        var extension = Path.GetExtension(outFull);
        var avi = extension.Equals(".avi", StringComparison.OrdinalIgnoreCase);
        if (_sounds is null || clips.Count < 2 || !(avi || SplitArgsBuilder.HidesHiddenFootage(extension)))
        {
            return null;
        }

        // The concat demuxer matches the sound tracks of the clips by position.
        var tracks = clips[0].AudioStreams.Count;
        var uncompressed = Enumerable.Range(0, tracks)
            .Where(n => clips[0].AudioStreams[n].CodecName.StartsWith("pcm_", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (uncompressed.Count == 0)
        {
            return null;
        }

        var moved = new TimeSpan[tracks]; // how much early each track plays by the clip looked at
        var held = new TimeSpan[tracks]; // how late in the first clip a track starts, where the output can say so
        var worst = TimeSpan.Zero;
        var worstClip = 0;
        for (var i = 0; i < clips.Count; i++)
        {
            var info = clips[i];
            var from = inpoints[i] ?? info.StartTime;

            // T-406: this clip's sound at the position of clip 1's n-th, or null. Counting its sounds would pair another one
            // where clip 1 or this clip has a sound of no known codec that the other has not.
            StreamInfo? At(int n) => info.AudioStreams.FirstOrDefault(a => a.Index == clips[0].AudioStreams[n].Index);
            var present = uncompressed.Where(n => At(n) is not null).ToList();
            status?.Report(new OperationStatus("Checking compatibility", $"clip {i + 1} of {clips.Count}"));

            if (await _sounds.GetSoundStartsAsync(inputPaths[i], inpoints[i], ct).ConfigureAwait(false) is not { } starts)
            {
                break;
            }

            // Where the first sound the join reads of this clip lies, as a source time of the clip. A track not among the
            // file's first packets starts far into it, where its own start time says.
            TimeSpan Begins(int n) => starts.TryGetValue(At(n)!.Index, out var at) ? at : At(n)!.StartTime ?? info.StartTime;

            foreach (var n in present)
            {
                var lead = Begins(n) - from;
                if (i == 0)
                {
                    // An MP4 or MOV can say that its sound starts later than its pictures; an AVI cannot.
                    held[n] = avi && lead > TimeSpan.Zero ? TimeSpan.Zero : lead;
                }

                var apart = moved[n] + lead - held[n];
                if (apart.Duration() > worst.Duration())
                {
                    (worst, worstClip) = (apart, i + 1);
                }
            }

            // How far on the next clip goes, as ShortClipsAsync places it.
            var placed = lengths[i]
                ?? (ends.Cuts[i] is { } cut ? cut - from
                    : info.Duration > TimeSpan.Zero ? info.StartTime + info.Duration - from : (TimeSpan?)null);

            // The last clip moves no later sound. A clip of several pieces has no one time that ends it (T-349).
            if (i == clips.Count - 1 || placed is not { } length || ends.Pieced.Contains(i + 1))
            {
                break;
            }

            IReadOnlyDictionary<int, TimeSpan>? reached = null;
            if (present.Count > 0)
            {
                reached = await _sounds.GetSoundEndsAsync(
                        inputPaths[i], present.Select(n => At(n)!.Index).ToList(),
                        info.StartTime + info.Duration, ends.Cuts[i], ct)
                    .ConfigureAwait(false);
                if (reached is null)
                {
                    break;
                }
            }

            foreach (var n in uncompressed)
            {
                var lasts = TimeSpan.Zero; // a clip without the track, or a track without a packet, adds no sound to it
                if (At(n) is { } sound && reached!.TryGetValue(sound.Index, out var to))
                {
                    lasts = to > Begins(n) ? to - Begins(n) : TimeSpan.Zero;
                }

                moved[n] += length - lasts;
            }
        }

        if (worst.Duration() < SoundDriftSaid)
        {
            return null;
        }

        return $"The sound runs about {MediaFormat.FormatAmount(worst.Duration())} {(worst > TimeSpan.Zero ? "ahead of" : "behind")} the picture "
            + $"by clip {worstClip}: some clips' uncompressed (PCM) sound does not start or end where their pictures do, and this "
            + "kind of file cannot hold the difference." + MatroskaWayOut(clips);
    }

    /// <summary>
    /// How to keep the sound in step (T-411): an <c>.mkv</c> output, which holds every packet's time, said only where Matroska
    /// takes the clips' sound and tracks.
    /// </summary>
    private static string MatroskaWayOut(IReadOnlyList<MediaInfo> clips)
    {
        var takesSound = clips.All(c => c.AudioStreams.All(a =>
            !a.CodecName.StartsWith("pcm_", StringComparison.OrdinalIgnoreCase) || MatroskaPcm.Contains(a.CodecName)));
        if (!takesSound)
        {
            return string.Empty;
        }

        // A data track ffmpeg knows and an MP4 text subtitle are refused there; a track of no known codec is left out (I35),
        // and so is a chapter track (I47). One past clip 1's last track is never mapped (T-442).
        var mapped = CompatChecker.TrackCount(clips[0]);
        var refused = clips.Any(c => c.OtherTracks?.Any(t =>
            t.Index < mapped
            && ((t.Type == "data" && t.CodecName != "unknown" && !CompatChecker.IsChapterTrack(t) && !SplitArgsBuilder.IsDvdNavigation(t))
                || t.CodecName == "mov_text")) == true);
        return refused
            ? " To keep it in step, save the clips again without their subtitle and data tracks, and join them into an .mkv."
            : " To keep it in step, give the output a name ending in .mkv.";
    }

    /// <summary>What a join has to say of how much of a clip is there (T-415).</summary>
    /// <param name="Number">Its number, from 1.</param>
    /// <param name="CutByHeader">True when its file is shorter than its own header says.</param>
    /// <param name="Lost">How much less it holds than it states; null where it holds what it states.</param>
    /// <param name="Stated">The length it states.</param>
    /// <param name="Gap">How long nothing is shown or heard after it in the result; null for no gap, and for the last clip.</param>
    /// <param name="GapAt">Where in the result that gap starts; null where a length ahead of it is not known.</param>
    private sealed record ShortClip(
        int Number, bool CutByHeader, TimeSpan? Lost, TimeSpan Stated, TimeSpan? Gap, TimeSpan? GapAt);

    private static string? ShortNote(IReadOnlyList<ShortClip> clips)
    {
        return clips.Count == 0 ? null : string.Join(" ", clips.Select(Said));

        static string Said(ShortClip clip)
        {
            var where = clip.GapAt is { } at ? $"at {MediaFormat.FormatDuration(at)}" : "there";
            var gap = clip.Gap is { } silent ? $"a gap of about {MediaFormat.FormatAmount(silent)} {where}" : null;
            if (clip.CutByHeader)
            {
                return $"Clip {clip.Number}'s file is shorter than its header says, so it is cut off: what came after the cut is "
                    + "not in the joined video." + (gap is null ? string.Empty : $" The joined video has {gap}.");
            }

            if (clip.Lost is { } lost)
            {
                var said = $"Clip {clip.Number} holds {MediaFormat.FormatAmount(lost)} less than the {MediaFormat.FormatDuration(clip.Stated)} "
                    + "it states, so it may be cut off or damaged";
                return gap is null ? said + ": that part is not in the joined video." : $"{said}. The joined video has {gap}.";
            }

            return $"Clip {clip.Number}'s header states {MediaFormat.FormatAmount(clip.Gap!.Value)} more than its picture and sound last, "
                + $"so the joined video has {gap}.";
        }
    }

    /// <summary>What a join says where ffmpeg stopped reading (T-412): how far into the result is where to look for the clip.</summary>
    private static string StoppedPartway(TimeSpan? reached) =>
        "ffmpeg stopped reading the clips partway"
        + (reached is { } at ? $", about {MediaFormat.FormatDuration(at)} into the joined video" : string.Empty)
        + " (a clip there may be damaged or cut off), so footage would be missing from the joined file.";

    /// <summary>
    /// T-353: the tracks of no known codec in the clips of a join, and which of clip 1's tracks to copy. The concat demuxer takes
    /// its tracks from the first clip and matches the others by their position, so where a clip has such a track:
    /// <list type="bullet">
    /// <item>the pictures and sounds of every clip must sit where the first one's do, as far as both have them;</item>
    /// <item>a later clip's such track must not land on a picture, a sound or a subtitle of the first: the join is refused;</item>
    /// <item>where it would land on the first clip's cover picture, chapter track or a data track ffmpeg knows, that track of
    /// the first clip is not copied: its packets would be written into it, with times that lengthen the file.</item>
    /// </list>
    /// <c>-ignore_unknown</c> is asked for only where the first clip has such a track and every one of them is a data track: a
    /// picture or sound of no known codec is never left out quietly. Where a later clip's track could be written into another
    /// one beyond clip 1's (T-388, <see cref="CompatChecker.SpareTracksCollide"/>), only clip 1's tracks are copied.
    ///
    /// <para><b>Past clip 1's last track (T-442)</b> a later clip's picture, sound, subtitle, cover, font or data track has no
    /// place in the result. Clip 1's tracks alone are mapped then, so that ffmpeg takes none of them in while it reads ahead
    /// (a data track ffmpeg knows would stop the whole join, and an MP4's subtitle a Matroska one), and each is said: a sound
    /// by its clip, a data track by its clip among those not copied, the others by I38's note.</para>
    ///
    /// <para><b>A data track ffmpeg knows (T-405)</b> in a later clip, at the position of a track of another kind of the first
    /// clip's, follows the same rule: refused at a subtitle; else the first clip's cover or data track there is not copied.
    /// So is the first clip's known data track where a later clip has a subtitle or a cover at its position, or a data track of
    /// its kind that counts its time in other steps (T-440, <see cref="CompatChecker.TracksOutOfPlace"/>).</para>
    ///
    /// <para><b>A sound of no known codec (T-406)</b> of clip 1's is not copied where clip 1 also has a sound ffmpeg can read
    /// (<see cref="MediaInfo.UnreadSoundsBesideReadable"/>); the readable pictures and sounds of the later clips must then sit where clip
    /// 1's do. Every clip whose sound is not copied is named.</para>
    ///
    /// <para><b>Chapter tracks (T-404)</b> are never mapped, in any clip set: clip 1's are taken out of its tracks, and one a
    /// later clip has past them would be taken into the output while ffmpeg reads ahead, so clip 1's alone are mapped then.</para>
    ///
    /// <para><b>A DVD's navigation track (T-444)</b> of clip 1's is not mapped where the output's writer refuses it
    /// (<see cref="SplitArgsBuilder.LeftOutNavigation"/>), unless that writer takes no DVD picture either: there the data
    /// refusal of T-443 names the output that works.</para>
    /// </summary>
    private static DataTracks DataTracksOf(IReadOnlyList<MediaInfo> clips, string extension)
    {
        var first = clips[0];
        var dropped = new List<int>();
        for (var i = 0; i < clips.Count; i++)
        {
            if (clips[i].UnreadableExtras is { Count: > 0 })
            {
                dropped.Add(i + 1);
            }
        }

        var unheard = first.UnreadSoundsBesideReadable;
        var spares = CompatChecker.SpareTracksCollide(clips);
        var misplaced = new List<int>();
        var stray = new List<int>();
        var strayInto = new SortedSet<string>(StringComparer.Ordinal);
        var leftOut = new SortedDictionary<int, CompatChecker.TrackKind>();
        var intruders = new HashSet<(CompatChecker.TrackKind Into, CompatChecker.Intruder By)>();
        for (var i = 1; (dropped.Count > 0 || unheard.Count > 0) && i < clips.Count; i++)
        {
            var readable = unheard.Count > 0; // T-406: a sound that is not copied has no say in where the others sit
            if (!PicturesAndSound(first, readable).Zip(PicturesAndSound(clips[i], readable)).All(pair => pair.First == pair.Second))
            {
                misplaced.Add(i + 1);
            }

            foreach (var track in clips[i].UnreadableExtras ?? Array.Empty<StreamInfo>())
            {
                switch (CompatChecker.TargetOfAStrayTrack(first, track.Index))
                {
                    case CompatChecker.TrackKind.Picture:
                        stray.Add(i + 1);
                        strayInto.Add("video");
                        break;
                    case CompatChecker.TrackKind.Sound:
                        stray.Add(i + 1);
                        strayInto.Add("sound");
                        break;
                    case CompatChecker.TrackKind.Subtitle:
                        stray.Add(i + 1);
                        strayInto.Add("subtitle");
                        break;
                    case { } other:
                        leftOut[track.Index] = other;
                        intruders.Add((other, CompatChecker.Intruder.DataTrack));
                        break;
                }
            }
        }

        // T-405: a later clip's data track ffmpeg knows follows the same rule where clip 1's track at its place is of another kind.
        // T-440: so does its subtitle or cover at clip 1's data track, and a data track of that kind in other steps.
        for (var i = 1; i < clips.Count; i++)
        {
            foreach (var (at, into, by) in CompatChecker.TracksOutOfPlace(first, clips[i]))
            {
                if (into == CompatChecker.TrackKind.Subtitle)
                {
                    stray.Add(i + 1);
                    strayInto.Add("subtitle");
                    continue;
                }

                if (by is CompatChecker.Intruder.DataTrack or CompatChecker.Intruder.OtherSteps)
                {
                    dropped.Add(i + 1); // the later clip's track has no place left, and is named with the others not copied
                }

                if (first.UnreadableExtras?.Any(t => t.Index == at) != true) // -ignore_unknown leaves those out already
                {
                    leftOut[at] = into;
                    intruders.Add((into, by));
                }
            }
        }

        // T-406: nor has a later clip's data track a place where clip 1's sound is not copied.
        for (var i = 1; i < clips.Count; i++)
        {
            if (clips[i].OtherTracks?.Any(t => t.Type == "data" && !CompatChecker.IsChapterTrack(t) && unheard.Contains(t.Index)) == true)
            {
                dropped.Add(i + 1);
            }
        }

        var chapters = CompatChecker.ChapterTracks(first);
        var navigation = TakesNoDvdPicture(extension) ? Array.Empty<int>() : SplitArgsBuilder.LeftOutNavigation(first, extension);
        var tracksOfFirst = CompatChecker.TrackCount(first);
        var chapterLeftOut = chapters.Count > 0
            || clips.Skip(1).Any(later => CompatChecker.ChapterTracks(later).Any(at => at >= tracksOfFirst));

        var ignore = first.UnreadableExtras is { Count: > 0 } extras
            && extras.All(s => string.Equals(s.Type, "data", StringComparison.OrdinalIgnoreCase))
            && first.VideoStreams.Concat(first.AudioStreams).All(s => s.CodecName != "unknown" || unheard.Contains(s.Index));
        // T-406, T-442: what a later clip holds past clip 1's last track has no place in the result, and must not be taken in
        // while ffmpeg reads ahead. Each kind is said below: a sound, a picture, subtitle, cover or font, and a data track.
        var spareSound = clips.Skip(1).Any(later => later.AudioStreams.Any(a => a.Index >= tracksOfFirst));
        var spareOther = clips.Skip(1).Any(later => CompatChecker.HasOtherTrackWithNoPlace(first, later, unheard));
        var spareData = Enumerable.Range(1, clips.Count - 1)
            .Where(i => CompatChecker.HasSpareDataTrack(first, clips[i]))
            .Select(i => i + 1)
            .ToList();
        dropped.AddRange(spareData);

        // Null copies every track ffmpeg finds, as ever.
        var own = spares || leftOut.Count > 0 || chapterLeftOut || unheard.Count > 0 || spareSound || spareOther || spareData.Count > 0
                || navigation.Count > 0
            ? Enumerable.Range(0, tracksOfFirst)
                .Where(at => !leftOut.ContainsKey(at) && !chapters.Contains(at) && !unheard.Contains(at) && !navigation.Contains(at)
                    && (!ignore || first.UnreadableExtras?.Any(t => t.Index == at) != true))
                .ToList()
            : null;

        // T-440: where every track of clip 1's is left out, ffmpeg would have nothing to write.
        var refusal = misplaced.Count > 0
                ? TrackLayoutRefusal(misplaced, clips.Any(c => c.UnreadableExtras is { Count: > 0 }), unheard.Count > 0)
            : stray.Count > 0 ? StrayTrackRefusal(stray.Distinct().ToList(), strayInto)
            : own is { Count: 0 } ? "There is nothing to join: clip 1 has no picture or sound, and none of its tracks can be copied."
            : null;

        // Mapped with a track of clip 1's left out, a later clip's other track with no place is left out too, and said (T-404, T-405).
        var sparesLeft = spares
            || spareOther
            || ((chapterLeftOut || leftOut.Count > 0)
                && clips.Skip(1).Any(later => CompatChecker.HasTrackWithNoPlace(first, later, leftOut.Keys)));

        // T-406: the clips whose sound is not in the result. Clip 1's unread one counts only where it is left out; a later
        // clip's never reaches a track that is copied (CompatChecker refuses it there).
        var unread = Enumerable.Range(0, clips.Count)
            .Where(i => i == 0 ? unheard.Count > 0 : clips[i].AudioStreams.Any(MediaInfo.IsUnreadSound))
            .Select(i => i + 1)
            .ToList();
        var further = Enumerable.Range(1, clips.Count - 1) // one entry a sound, by its clip
            .SelectMany(i => clips[i].AudioStreams
                .Where(a => own is not null && !MediaInfo.IsUnreadSound(a) && !own.Contains(a.Index))
                .Select(_ => i + 1))
            .ToList();
        var dataOfFirst = first.OtherTracks?.Count(t => t.Type == "data" && !CompatChecker.IsChapterTrack(t)) ?? 0;
        var named = LeftOutNote(intruders.ToList(), leftOut.Values.Count(kind => kind == CompatChecker.TrackKind.Data), dataOfFirst);
        return new DataTracks(
            ignore, dropped.Distinct().Order().ToList(), refusal, own, named, sparesLeft, unread, further,
            ReadLengths(clips), navigation.Count > 0);
    }

    /// <summary>T-406: what a join says of the sounds it could not read, by the clips that hold them.</summary>
    private static string? UnreadSoundNote(IReadOnlyList<int> clips) =>
        clips.Count == 0
            ? null
            : "A sound track that cannot be read (such as an iPhone's Spatial Audio) was not copied from "
                + $"{ClipNames(clips).ToLowerInvariant()}.";

    /// <summary>
    /// T-406: what a join says of later clips' readable sounds it has no track for; <paramref name="sounds"/> holds the clip of
    /// each such sound.
    /// </summary>
    private static string? FurtherSoundNote(IReadOnlyList<int> sounds) => sounds.Count switch
    {
        0 => null,
        1 => $"A further sound track of clip {sounds[0]} was not copied: the result has no track for it.",
        _ => $"Further sound tracks of {ClipNames(sounds.Distinct().ToList()).ToLowerInvariant()} were not copied: the result "
            + "has no tracks for them.",
    };

    /// <summary>
    /// T-380 (SPEC-003 I40): the length of each clip whose header cannot state it (a never-finished AVI), read from its packets; null
    /// for every other clip. The concat demuxer would place the next clip by the header's figure.
    /// </summary>
    private static IReadOnlyList<TimeSpan?> ReadLengths(IReadOnlyList<MediaInfo> clips) =>
        clips.Select(c => c.LengthFromPackets ? c.Duration : (TimeSpan?)null).ToList();

    private static string? SpareTracksNote(bool sparesLeft) =>
        sparesLeft ? "Only clip 1's tracks were kept: the extra tracks of later clips could not be joined." : null;

    /// <summary>T-404: what a join says where a clip has chapters in a track of its own. The concat demuxer carries none.</summary>
    private static string? ChapterNote(IReadOnlyList<MediaInfo> clips) =>
        clips.Any(c => CompatChecker.ChapterTracks(c).Count > 0) ? "Chapters were not copied: a join does not keep them." : null;

    /// <summary>
    /// T-404: why an MP4 text subtitle of clip 1's is refused for a Matroska output, and the ways that work: an output name of
    /// clip 1's own kind, which takes the subtitle as it is, or clip 1 without it.
    /// </summary>
    private static string Mp4SubtitleRefusal(string first, string outFull)
    {
        var own = Path.GetExtension(first).ToLowerInvariant();
        var keeps = own is ".mp4" or ".m4v" or ".mov" or ".3gp" or ".3g2" ? own : ".mp4";
        return $"Clip 1 has an MP4 text subtitle, which an {Path.GetExtension(outFull).ToLowerInvariant()} file cannot take without "
            + $"converting it. To join: give the output a name ending in {keeps}, which keeps the subtitle, or save clip 1 again "
            + "without its subtitle.";
    }

    /// <summary>
    /// T-443: an output name whose kind of file takes no data track, so ffmpeg stops before it writes anything: Matroska, the
    /// MPEG-4 kinds ffmpeg writes with its <c>ipod</c> muxer, 3GP, F4V, FLV and an <c>.m2ts</c> transport stream (measured with
    /// the bundled build).
    /// </summary>
    private static bool TakesNoDataTrack(string outputPath) =>
        Path.GetExtension(outputPath).ToLowerInvariant() is
            ".mkv" or ".mka" or ".m4v" or ".m4a" or ".m4b" or ".3gp" or ".3g2" or ".f4v" or ".flv" or ".m2ts";

    /// <summary>
    /// T-444: an output name whose writer takes no MPEG-1 or MPEG-2 video, which is all a DVD holds (measured with the bundled
    /// build).
    /// </summary>
    private static bool TakesNoDvdPicture(string extension) =>
        extension.ToLowerInvariant() is ".m4v" or ".m4a" or ".m4b" or ".3gp" or ".3g2" or ".f4v" or ".flv";

    /// <summary>
    /// T-444 (SPEC-003 I55): why a DVD's LPCM sound or subtitles that the join would copy are refused for this output, and the
    /// names that keep them; null where nothing is in the way. LPCM (<c>pcm_dvd</c>) is read back only from a program stream:
    /// a transport stream's writer takes it as data, and the others fail. Subtitles are asked about here for a program stream
    /// source only: it keeps them into <c>.mp4</c>, Matroska and NUT too, and a transport stream takes them as data.
    /// <see cref="LostSubtitleRefusal"/> asks of any other source.
    /// </summary>
    private static string? DvdTrackRefusal(MediaInfo first, IReadOnlyList<int>? mapped, string outFull)
    {
        var extension = Path.GetExtension(outFull).ToLowerInvariant();
        var programStream = extension is ".vob" or ".mpg" or ".mpeg" or ".dvd";
        bool Copied(StreamInfo track) => mapped is null || mapped.Contains(track.Index);
        var sound = !programStream && first.AudioStreams.Any(a => a.CodecName == "pcm_dvd" && Copied(a));
        var subtitles = !programStream && first.Container == "mpeg" && extension is not (".mp4" or ".mkv" or ".mka" or ".nut")
            && first.OtherTracks?.Any(t => t.CodecName == "dvd_subtitle" && Copied(t)) == true;
        if (!sound && !subtitles)
        {
            return null;
        }

        var held = !subtitles ? "DVD LPCM sound" : sound ? "DVD LPCM sound and DVD subtitles" : "DVD subtitles";
        return $"Clip 1 has {held}, which a file ending in {extension} cannot hold. To join: give the output a name ending in "
            + (sound ? ".vob or .mpg." : ".mp4, .mkv or .vob.");
    }

    /// <summary>
    /// T-446 (SPEC-003 I59): why a subtitle the join would copy is refused for this output, and the names that keep it; null where
    /// nothing is in the way. Only the outputs of <see cref="SubtitlesHeld"/> and the codecs of <see cref="SubtitleName"/> are
    /// asked about.
    /// </summary>
    private static string? LostSubtitleRefusal(MediaInfo first, string firstPath, IReadOnlyList<int>? mapped, string outFull)
    {
        var extension = Path.GetExtension(outFull).ToLowerInvariant();
        if (SubtitlesHeld(extension) is not { } held)
        {
            return null;
        }

        var copied = (first.OtherTracks ?? Array.Empty<StreamInfo>())
            .Where(t => SubtitleName(t.CodecName) is not null && (mapped is null || mapped.Contains(t.Index)))
            .ToList();
        var lost = copied.Where(t => !held.Contains(t.CodecName)).ToList();
        if (lost.Count == 0)
        {
            return null;
        }

        var kinds = lost.Select(t => SubtitleName(t.CodecName)!).Distinct().ToList();
        var said = lost.Count > 1
            ? (kinds.Count == 1 ? kinds[0] : $"{string.Join(", ", kinds.Take(kinds.Count - 1))} and {kinds[^1]}") + " subtitles"
            : $"{(kinds[0] is "ASS" or "MP4 text" ? "an" : "a")} {kinds[0]} subtitle";

        // The name holds every subtitle of clip 1's, and what else such a clip has.
        var keeps = OutputThatKeeps(first, firstPath, copied);
        return $"Clip 1 has {said}, which a file ending in {extension} cannot hold. To join: give the output a name ending in "
            + $"{keeps}, which keeps {(copied.Count > 1 ? "them" : "it")}.";
    }

    /// <summary>
    /// T-446: the output named for a clip whose subtitles would be lost. The clip's own kind of file decides, since a name its
    /// subtitles alone would allow can lose its sound or picture: a transport stream's writer takes FLAC, PCM and Vorbis sound
    /// as data. An MP4 or QuickTime clip keeps to its family (a <c>.mov</c> takes what an <c>.mp4</c> does not, and so may a
    /// <c>.3gp</c>); a transport stream to one, by the subtitles it has (Matroska takes neither a Blu-ray's LPCM sound nor
    /// teletext); any other clip goes to <c>.mkv</c>.
    /// </summary>
    private static string OutputThatKeeps(MediaInfo first, string firstPath, IReadOnlyList<StreamInfo> copied)
    {
        bool All(params string[] codecs) => copied.All(t => codecs.Contains(t.CodecName));

        if (first.Container.Contains("mp4", StringComparison.OrdinalIgnoreCase) || copied.Any(t => t.CodecName == "mov_text"))
        {
            var own = Path.GetExtension(firstPath).ToLowerInvariant();
            return own == ".mov" || (own is ".m4v" or ".3gp" or ".3g2" && All("mov_text")) ? own : ".mp4";
        }

        if (first.Container != "mpegts")
        {
            return ".mkv";
        }

        return All("hdmv_pgs_subtitle") ? ".m2ts" : All("dvb_subtitle", "dvb_teletext") ? ".ts" : ".mkv";
    }

    /// <summary>
    /// T-446: the subtitle codecs an output of this name holds (measured with the bundled build); null for a name that is not
    /// asked about, where ffmpeg takes the subtitle or stops by itself. A transport stream holds DVB's two kinds, an
    /// <c>.m2ts</c> the PGS kind only, a program stream a DVD's, and <c>.wmv</c>, <c>.asf</c> and <c>.wma</c> none.
    /// </summary>
    private static string[]? SubtitlesHeld(string extension) => extension switch
    {
        ".ts" or ".mts" or ".m2t" => new[] { "dvb_subtitle", "dvb_teletext" },
        ".m2ts" => new[] { "hdmv_pgs_subtitle" },
        ".vob" or ".mpg" or ".mpeg" or ".dvd" => new[] { "dvd_subtitle" },
        ".wmv" or ".asf" or ".wma" => Array.Empty<string>(),
        _ => null,
    };

    /// <summary>What a subtitle of a measured codec is called; null for a codec that was not measured, which is left as it is.</summary>
    private static string? SubtitleName(string codec) => codec switch
    {
        "dvd_subtitle" => "VobSub",
        "subrip" => "SubRip",
        "ass" => "ASS",
        "webvtt" => "WebVTT",
        "hdmv_pgs_subtitle" => "PGS",
        "dvb_subtitle" => "DVB",
        "dvb_teletext" => "teletext",
        "mov_text" => "MP4 text",
        "ttml" => "TTML",
        _ => null,
    };

    /// <summary>
    /// T-443: how many data tracks ffmpeg knows the join would copy: those of clip 1's that <paramref name="mapped"/> holds (null
    /// for every track), a chapter track aside, which is never mapped (I47). One of no known codec is left out (I35).
    /// </summary>
    private static int KnownDataTracksCopied(MediaInfo first, IReadOnlyList<int>? mapped) =>
        first.OtherTracks?.Count(t => t.Type == "data" && t.CodecName != "unknown" && !CompatChecker.IsChapterTrack(t)
            && (mapped is null || mapped.Contains(t.Index))) ?? 0;

    /// <summary>
    /// T-443: why clip 1's data is refused for this output, and the name that keeps it: <c>.mp4</c> or <c>.mov</c> for a camera's
    /// MP4 or QuickTime clip, <c>.ts</c> for an MPEG stream's (a DVD's <c>.vob</c> holds navigation data an MP4 does not take).
    /// </summary>
    private static string DataTrackRefusal(int tracks, MediaInfo first, string outFull)
    {
        var (named, them) = tracks == 1 ? ("a data track", "it") : ("data tracks", "them");
        var keeps = first.Container.Contains("mpeg", StringComparison.OrdinalIgnoreCase) ? ".ts" : ".mp4 or .mov";
        return $"Clip 1 has {named} (such as a GoPro's telemetry), which a file ending in "
            + $"{Path.GetExtension(outFull).ToLowerInvariant()} cannot hold. To join: give the output a name ending in {keeps}, "
            + $"which keeps {them}.";
    }

    /// <summary>
    /// What a join says of clip 1's tracks it did not copy (T-353), and why: what of the later clips' would have been written into
    /// each, or else that a later clip's data track counts its time in other steps (T-440). A chapter track holds nothing a join
    /// keeps. <paramref name="dataLeftOut"/> of clip 1's <paramref name="dataTracks"/> data tracks are left out here.
    /// </summary>
    private static string? LeftOutNote(
        IReadOnlyList<(CompatChecker.TrackKind Into, CompatChecker.Intruder By)> intruders, int dataLeftOut, int dataTracks)
    {
        var data = dataTracks == 1 ? "The data track that clip 1 has was"
            : dataLeftOut == 1 ? "A data track of clip 1 was"
            : "Data tracks of clip 1 were";
        var said = new List<string>();
        foreach (var (kind, named) in new[]
                 {
                     (CompatChecker.TrackKind.Cover, "Clip 1's cover picture was not copied"),
                     (CompatChecker.TrackKind.Data, $"{data} not copied from any clip"),
                 })
        {
            var by = intruders.Where(t => t.Into == kind).Select(t => t.By).Order().ToList();
            if (by.Count > 0)
            {
                said.Add($"{named}: {WhyLeftOut(by)}.");
            }
        }

        return said.Count == 0 ? null : string.Join(" ", said);
    }

    private static string WhyLeftOut(IReadOnlyList<CompatChecker.Intruder> by)
    {
        var written = by.Where(b => b != CompatChecker.Intruder.OtherSteps)
            .Select(b => b switch
            {
                CompatChecker.Intruder.Subtitle => "subtitle",
                CompatChecker.Intruder.Cover => "cover picture",
                CompatChecker.Intruder.Video => "further video",
                _ => "data track",
            })
            .ToList();
        return written.Count switch
        {
            0 => "a later clip's data track counts its time in other steps",
            1 => $"a later clip's {written[0]} would have been written into it",
            _ => $"a later clip's {string.Join(", ", written.Take(written.Count - 1))} and {written[^1]} would have been written "
                + "into it",
        };
    }

    /// <summary>
    /// The pictures and sounds of a clip by their position in the file, the cover pictures not among them; with
    /// <paramref name="readableOnly"/>, not the sounds of no known codec either (T-406).
    /// </summary>
    private static IEnumerable<(int Index, bool Picture)> PicturesAndSound(MediaInfo info, bool readableOnly) =>
        info.VideoStreams.Where(v => !v.IsCoverPicture).Select(v => (v.Index, Picture: true))
            .Concat(info.AudioStreams.Where(a => !readableOnly || !MediaInfo.IsUnreadSound(a))
                .Select(a => (a.Index, Picture: false)))
            .OrderBy(track => track.Index);

    /// <summary>What <see cref="DataTracksOf"/> found.</summary>
    /// <param name="IgnoreUnknown">True when the command is to leave unknown tracks out.</param>
    /// <param name="Dropped">The numbers (from 1) of the clips with a data track, or one of no known codec, that is not copied.</param>
    /// <param name="Refusal">Why the clips cannot be joined, or null.</param>
    /// <param name="OwnTracks">The positions of clip 1's tracks where they alone are to be copied, else null (T-388).</param>
    /// <param name="LeftOut">What the join says of clip 1's tracks that are not copied for a later clip's sake, or null.</param>
    /// <param name="SparesLeft">True when the extra tracks of later clips are to be left out (T-388).</param>
    /// <param name="UnreadSounds">The numbers of the clips with a sound of no known codec that is not copied (T-406).</param>
    /// <param name="FurtherSounds">The later clips' readable sounds that are not copied, each by its clip's number (T-406).</param>
    /// <param name="Lengths">One per input: the length read from its packets, null for the header's (T-380).</param>
    /// <param name="Navigation">True when clip 1's DVD navigation track is not copied (T-444).</param>
    private sealed record DataTracks(
        bool IgnoreUnknown, List<int> Dropped, string? Refusal, IReadOnlyList<int>? OwnTracks,
        string? LeftOut, bool SparesLeft, IReadOnlyList<int> UnreadSounds, IReadOnlyList<int> FurtherSounds,
        IReadOnlyList<TimeSpan?> Lengths, bool Navigation);

    private static string TrackLayoutRefusal(IReadOnlyList<int> clips, bool dataTracks, bool unreadSound)
    {
        var (among, without) = (dataTracks, unreadSound) switch
        {
            (true, true) => ("a data track and a sound track that cannot be read", "data tracks and sound tracks that cannot be read"),
            (false, _) => ("a sound track that cannot be read", "sound tracks that cannot be read"),
            _ => ("a data track", "data tracks"),
        };
        return $"{ClipNames(clips)} {(clips.Count == 1 ? "has its" : "have their")} picture or sound in other track positions "
            + $"than clip 1, and there is {among} among these clips, so joining without re-encoding would lose or misplace "
            + $"picture or sound. Save the clips again with the same tracks in the same order, without the {without}.";
    }

    private static string StrayTrackRefusal(IReadOnlyList<int> clips, IEnumerable<string> into) =>
        $"{ClipNames(clips)} {(clips.Count == 1 ? "has" : "have")} a data track (a timecode or a camera's metadata) where clip 1 has "
        + $"its {string.Join(" or ", into)} track, so joining without re-encoding would write it into that track. Save the clips "
        + "again without the data tracks.";

    private static string? DataTrackNote(IReadOnlyList<int> clips) =>
        clips.Count == 0
            ? null
            : $"Some data tracks of {ClipNames(clips).ToLowerInvariant()} (a timecode or a camera's metadata) were not copied. "
                + "Of their timecodes, only clip 1's start can carry over.";

    private static string ClipNames(IReadOnlyList<int> clips) =>
        clips.Count == 1
            ? $"Clip {clips[0]}"
            : $"Clips {string.Join(", ", clips.Take(clips.Count - 1))} and {clips[^1]}";

    /// <summary>
    /// T-347: the time the concat list starts each clip at that has pictures before its own start (an MP4 or QuickTime file
    /// trimmed without re-encoding, an open-GOP part), and the trimmed ones, whose hidden pictures the joined file shows. The concat demuxer places a clip by its start time, so
    /// after another clip those packets fell before the joint and were squeezed into it. Such a clip after the first starts at
    /// its earliest packet of picture or sound, and every such packet lands after the clip before. The first clip needs no inpoint: nothing
    /// is before it. A clip whose head cannot be read is left as it is, and is not named.
    ///
    /// <para><b>The first clip (T-355).</b> What it hides before its start is at times below zero, and ffmpeg moves a join's times
    /// up to zero, which showed it all. Where <paramref name="outFull"/> names a file that can hide it (an MP4 or QuickTime
    /// name), the times are copied as they are instead, so the first clip keeps its hidden pictures and sound hidden; it is
    /// then not named, unless its picture also starts a frame or more after the file does, where part of what it hides can
    /// still be shown.</para>
    ///
    /// <para><b>A first clip between keyframes (T-414).</b> ffmpeg copies nothing ahead of a first input's first keyframe, so
    /// where the first clip starts between keyframes (<see cref="ClipHead.BetweenKeyframes"/>) the command is told to copy
    /// those pictures too, as a later clip's are. Not into a transport stream (<see cref="IsTransportName"/>): it states a
    /// decoder's setup only at a keyframe, so after a long run without one no reader finds the picture's size. There they stay
    /// out, and the result says so.</para>
    /// </summary>
    private async Task<HiddenStarts> HiddenStartsAsync(
        IReadOnlyList<string> inputPaths, string outFull, CancellationToken ct)
    {
        var holdsASilentStretch = IsMatroskaName(outFull);
        var canHide = SplitArgsBuilder.HidesHiddenFootage(Path.GetExtension(outFull));
        var keepsTimes = false;
        TimeSpan? opensAt = null;
        var startLeftOut = false;
        var inpoints = new TimeSpan?[inputPaths.Count];
        var behind = new TimeSpan?[inputPaths.Count];
        var hiding = new List<int>();
        var unjoined = new List<int>();
        var gapped = 0;
        var extraTracks = false;
        var soundEnded = false;
        var matroskaRefuses = false;
        if (_heads is null)
        {
            return new HiddenStarts(
                inpoints, behind, hiding, unjoined, gapped, extraTracks, soundEnded, matroskaRefuses, keepsTimes, opensAt,
                startLeftOut);
        }

        for (var i = 0; i < inputPaths.Count; i++)
        {
            if (await _probe.ProbeAsync(inputPaths[i], ct).ConfigureAwait(false) is not ProbeResult.ProbeSucceeded { Info: var info })
            {
                continue;
            }

            // A chapter track is never mapped (T-404), so it does not keep the clips out of an .mkv.
            extraTracks |= info.ExtraStreams > CompatChecker.ChapterTracks(info).Count;
            if (!SplitArgsBuilder.IsMovContainer(info.Container))
            {
                continue;
            }

            var picture = MainPicture(info);
            // Uncompressed sound has no way to hold a silent stretch in an MP4 or MOV: the muxer writes its samples end to end,
            // so a stretch without them moves everything after it earlier.
            var uncompressed = info.AudioStreams
                .Where(a => a.CodecName.StartsWith("pcm_", StringComparison.OrdinalIgnoreCase))
                .Select(a => a.Index)
                .ToList();
            if (picture is null
                || await _heads.GetClipHeadAsync(inputPaths[i], picture.Index, uncompressed, ct).ConfigureAwait(false)
                    is not { } head)
            {
                continue;
            }

            var hidesPictures = SplitArgsBuilder.HidesPicturesBeforeItsStart(info, head.FirstPicture, picture);
            if (i == 0)
            {
                // Hidden sound alone counts too (a cut on a keyframe), but not an encoder's priming.
                keepsTimes = canHide && (hidesPictures || head.EarliestPacket < info.StartTime - MediaProbe.HiddenPriming);
                if (head.BetweenKeyframes)
                {
                    startLeftOut = IsTransportName(outFull);
                    opensAt = startLeftOut ? null : head.OpeningPicture;
                }
            }

            if (hidesPictures)
            {
                if (head.LeavesAGap)
                {
                    gapped++;
                    soundEnded |= head.SoundEnded;
                    matroskaRefuses |= info.AudioStreams.Any(a =>
                        a.CodecName.StartsWith("pcm_", StringComparison.OrdinalIgnoreCase) && !MatroskaPcm.Contains(a.CodecName));
                }

                if (i == 0)
                {
                    // Nothing is before the first clip.
                }
                else if (head.LeavesAGap && !holdsASilentStretch)
                {
                    unjoined.Add(i + 1);
                }
                else if (head.BetweenKeyframes)
                {
                    // T-412: an inpoint is a seek, and this file holds no keyframe for it to land on.
                    var lead = info.StartTime - head.EarliestPacket;
                    behind[i] = lead > TimeSpan.Zero ? lead : TimeSpan.Zero;
                }
                else
                {
                    inpoints[i] = head.EarliestPacket;
                }
            }

            // Named only when the keyframe the clip opens on is itself hidden, a trim. An open-GOP part has pictures before its
            // keyframe and nothing its owner cut away.
            if (SplitArgsBuilder.HidesPicturesBeforeItsStart(info, head.OpeningPicture, picture)
                && !(i == 0 && keepsTimes && !StartsLate(info, picture)))
            {
                hiding.Add(i + 1);
            }
        }

        return new HiddenStarts(
            inpoints, behind, hiding, unjoined, gapped, extraTracks, soundEnded, matroskaRefuses, keepsTimes, opensAt,
            startLeftOut);
    }

    /// <summary>
    /// The number (from 1) of a clip that states no length and is followed by one <see cref="WithRoomFor"/> has to make room
    /// for, or null. A recording never finalised (a Matroska file written to a pipe) is one; an AVI's is read from its packets.
    /// </summary>
    private static int? UnmeasuredBefore(IReadOnlyList<TimeSpan?> behind, IReadOnlyList<MediaInfo> clips, ClipEnds ends)
    {
        for (var i = 1; i < behind.Count; i++)
        {
            if (behind[i] is not null && ends.Lengths[i - 1] is null && clips[i - 1].Duration <= TimeSpan.Zero)
            {
                return i;
            }
        }

        return null;
    }

    private static string NoLengthRefusal(int clip) =>
        $"Clip {clip} states no length, so clip {clip + 1}, which starts between keyframes and hides its start, cannot be "
        + $"placed after it. To join: save clip {clip} again with a tool that writes its length, or put clip {clip + 1} first.";

    /// <summary>
    /// T-412 (SPEC-003 I34): a clip with hidden footage that no inpoint can start (<see cref="ClipHead.BetweenKeyframes"/>) is read
    /// from its own start time, so that footage would land before the joint. The clip before is stated longer by as much
    /// (<paramref name="behind"/>), which puts it, and everything after it, that much later: where an inpoint would have.
    /// </summary>
    private static ClipEnds WithRoomFor(
        IReadOnlyList<TimeSpan?> behind, IReadOnlyList<MediaInfo> clips, IReadOnlyList<TimeSpan?> inpoints, ClipEnds ends)
    {
        var written = ends.Lengths.ToArray();
        for (var i = 1; i < behind.Count; i++)
        {
            if (behind[i] is { } lead)
            {
                var before = clips[i - 1];
                var own = before.Duration - ((inpoints[i - 1] ?? before.StartTime) - before.StartTime);
                written[i - 1] = (written[i - 1] ?? own) + lead;
            }
        }

        return ends with { Lengths = written };
    }

    /// <summary>True when the picture starts a frame or more after its file does (an empty edit delays it).</summary>
    private static bool StartsLate(MediaInfo info, StreamInfo picture)
    {
        var frame = TimeSpan.FromSeconds(picture.FrameRate is > 0 and var fps ? 1 / fps : 0.04);
        return (picture.StartTime ?? info.StartTime) - info.StartTime >= frame;
    }

    /// <summary>The main picture: the largest that is not a cover picture. A cover or a small thumbnail track can be listed first.</summary>
    internal static StreamInfo? MainPicture(MediaInfo info) =>
        info.VideoStreams
            .Where(v => !v.IsCoverPicture)
            .MaxBy(v => (long)(v.Width ?? 0) * (v.Height ?? 0));

    /// <summary>How far past its stated end a clip's last picture may end before the list states the clip's length (T-394).</summary>
    private static readonly TimeSpan ClipEndSlack = TimeSpan.FromMilliseconds(2);

    /// <summary>
    /// T-394 (SPEC-003 I42): where the pictures of each MP4 or QuickTime clip end. A clip trimmed without re-encoding can hide its
    /// end behind an edit list; the concat demuxer hands those pictures out as far as the next keyframe and places the next clip
    /// where the shown length ends, so they showed, or were squeezed onto the next clip. Such a clip gets an <c>outpoint</c> right
    /// after its last shown picture in decoding order, later where shown sound is stored behind that (the pictures read before it
    /// are then left out by the command). The hidden pictures decoded before the last shown one stay, a few at most: shown ones can be
    /// built from them. Every clip followed by another whose last picture ends after its stated length (those, and an ordinary
    /// <c>-t</c> trim's) is given the length that puts the next clip after it. A clip put together from pieces of its video is left
    /// as it is and named.
    /// </summary>
    private async Task<ClipEnds> ClipEndsAsync(
        IReadOnlyList<string> inputPaths, IReadOnlyList<MediaInfo?> clips, IReadOnlyList<TimeSpan?> inpoints,
        IReadOnlyList<TimeSpan?> lengths, CancellationToken ct)
    {
        var written = lengths.ToArray();
        var cuts = new TimeSpan?[inputPaths.Count];
        var dropped = new IReadOnlyList<HiddenPicture>[inputPaths.Count];
        var pieced = new List<int>();
        for (var i = 0; i < inputPaths.Count; i++)
        {
            dropped[i] = Array.Empty<HiddenPicture>();
            if (clips[i] is not { } info
                || !SplitArgsBuilder.IsMovContainer(info.Container)
                || MainPicture(info) is not { } picture)
            {
                continue;
            }

            // The pieces' times run over one another (T-349), so no one time ends such a file.
            if (_pieces?.HasSeveralPieces(inputPaths[i]) == true)
            {
                pieced.Add(i + 1);
                continue;
            }

            var stated = info.StartTime + info.Duration;
            if (_ends is null
                || await _ends.GetClipEndAsync(inputPaths[i], picture.Index, stated, ct).ConfigureAwait(false) is not { } end)
            {
                continue;
            }

            cuts[i] = end.CutAt;
            dropped[i] = end.Dropped;

            // The demuxer places the next clip by the length the list states, else the header's; for a clip with an outpoint, by that.
            if (i < inputPaths.Count - 1 && (end.CutAt is not null || end.PicturesEnd > stated + ClipEndSlack))
            {
                var until = end.PicturesEnd > stated ? end.PicturesEnd : stated;
                written[i] = until - (inpoints[i] ?? info.StartTime);
            }
        }

        return new ClipEnds(written, cuts, dropped, pieced);
    }

    /// <summary>What <see cref="ClipEndsAsync"/> found.</summary>
    /// <param name="Lengths">One per input: the length the list states for it, null for the file's own.</param>
    /// <param name="Cuts">One per input: the time the list stops reading it at, null for a clip read whole.</param>
    /// <param name="Dropped">One per input: the hidden pictures read before its cut, which the command leaves out.</param>
    /// <param name="Pieced">The numbers (from 1) of the clips put together from pieces of their video.</param>
    private sealed record ClipEnds(
        TimeSpan?[] Lengths, TimeSpan?[] Cuts, IReadOnlyList<HiddenPicture>[] Dropped, List<int> Pieced);

    /// <summary>
    /// The furthest to either side of where a hidden picture lands it is looked for (T-394). A short clip is looked in more
    /// narrowly: a copy of it next to it holds the same position one clip's length away.
    /// </summary>
    private static readonly TimeSpan HiddenReach = TimeSpan.FromSeconds(0.25);

    /// <summary>The widest a repeated picture is looked for around its joint, either way (T-393).</summary>
    private static readonly TimeSpan JointReach = TimeSpan.FromSeconds(0.5);

    /// <summary>
    /// T-393 (SPEC-003 I41): the joints where the next clip opens with the picture the one before ends with, as two parts of an
    /// open-GOP video that followed each other do. With both copies in the file an H.264 decoder reads the group after the joint
    /// wrong, and others show the picture twice. So the next clip's copy is left out, and the clip before is given the length that
    /// puts the next one at that picture's own time: every picture and sound after the joint then keeps its place. Asked of MP4,
    /// QuickTime and Matroska clips whose picture is reordered; a clip started at an inpoint or placed behind the one before
    /// (<see cref="WithRoomFor"/>), and a joint that cannot be read, stay as they were.
    /// </summary>
    private async Task<Joints> RepeatedPicturesAsync(
        IReadOnlyList<string> inputPaths, TimeSpan?[] inpoints, TimeSpan?[] behind, ClipEnds ends, TimeSpan? opensAt,
        CancellationToken ct)
    {
        var written = ends.Lengths.ToArray();
        var repeated = new List<RepeatedPicture>();
        var hidden = new List<LeftOutPicture>();
        if (_repeats is null || (inputPaths.Count < 2 && ends.Dropped.All(d => d.Count == 0)))
        {
            return new Joints(written, repeated, 0, hidden);
        }

        var clips = new List<MediaInfo?>(inputPaths.Count);
        foreach (var path in inputPaths)
        {
            clips.Add((await _probe.ProbeAsync(path, ct).ConfigureAwait(false) as ProbeResult.ProbeSucceeded)?.Info);
        }

        var at = TimeSpan.Zero; // where the clip being looked at starts in the result
        for (var i = 0; i < inputPaths.Count; i++)
        {
            if (clips[i] is not { } next)
            {
                return new Joints(written, repeated, 0, hidden); // the times past an unread clip are not known
            }

            if (i > 0 && clips[i - 1] is { } before)
            {
                // What the list states of the clip before, else its header's length, less what an inpoint skips.
                var from = inpoints[i - 1] ?? before.StartTime;
                var length = written[i - 1] ?? before.Duration - (from - before.StartTime);

                // A clip with an outpoint is not asked: the keyframe it would be found to end with may be one it does not write.
                if (inpoints[i] is null && behind[i] is null && ends.Cuts[i - 1] is null && Reads(before) && Reads(next)
                    && MainPicture(before) is { } first && MainPicture(next) is { VideoDelay: not 0 } picture
                    && await _repeats.FindRepeatedKeyframeAsync(
                        inputPaths[i - 1], first.Index, before.StartTime + before.Duration, inputPaths[i], picture.Index, ct)
                        .ConfigureAwait(false) is { } copy)
                {
                    var own = copy.Time - next.StartTime;
                    var upTo = copy.TimeBefore - from - own;
                    if (upTo > TimeSpan.Zero)
                    {
                        var shortest = upTo < next.Duration ? upTo : next.Duration;
                        var reach = shortest / 2 < JointReach ? shortest / 2 : JointReach;
                        written[i - 1] = length = upTo;
                        repeated.Add(new RepeatedPicture(copy.Position, at + length + own, reach));
                    }
                }

                at += length;
            }

            if (ends.Dropped[i] is { Count: > 0 } drop)
            {
                var start = at - (inpoints[i] ?? next.StartTime);
                var reach = HiddenReach;
                foreach (var length in new[] { LengthOf(i), i > 0 ? LengthOf(i - 1) : null })
                {
                    if (length / 2 is { } half && half > TimeSpan.Zero && half < reach)
                    {
                        reach = half;
                    }
                }

                hidden.AddRange(drop.Select(d => new LeftOutPicture(d.Position, start + d.Time, reach)));
            }
        }

        if ((repeated.Count == 0 && hidden.Count == 0) || clips[0] is not { } head || MainPicture(head) is not { } main)
        {
            return new Joints(written, repeated, 0, hidden);
        }

        // The command looks for each packet from the first packet of the picture it writes, so the times above are counted from it:
        // the first clip's first keyframe, or its very first picture where the command copies those ahead of that too (T-414).
        if ((opensAt ?? await _repeats.FirstKeyframeTimeAsync(inputPaths[0], main.Index, ct).ConfigureAwait(false))
            is not { } first0)
        {
            return new Joints(ends.Lengths, Array.Empty<RepeatedPicture>(), 0, Array.Empty<LeftOutPicture>());
        }

        var lead = first0 - head.StartTime;
        return new Joints(
            written,
            repeated.Select(r => r with { At = r.At - lead }).ToList(),
            head.VideoStreams.Count(v => v.Index < main.Index),
            hidden.Select(h => h with { At = h.At - lead }).ToList());

        // How long a clip is in the result: what the list states of it, else its header's length.
        TimeSpan? LengthOf(int i) =>
            written[i] ?? (clips[i] is { } clip ? clip.Duration - ((inpoints[i] ?? clip.StartTime) - clip.StartTime) : null);

        static bool Reads(MediaInfo info) =>
            SplitArgsBuilder.IsMovContainer(info.Container) || SplitArgsBuilder.IsMatroskaContainer(info.Container);
    }

    /// <summary>What <see cref="RepeatedPicturesAsync"/> found.</summary>
    /// <param name="Lengths">One per input: the length the list states for it, null for the file's own.</param>
    /// <param name="Repeated">The packets the command leaves out.</param>
    /// <param name="PictureOrdinal">Which video stream of the output the main picture is.</param>
    /// <param name="Hidden">The hidden pictures the command leaves out too (T-394).</param>
    private sealed record Joints(
        IReadOnlyList<TimeSpan?> Lengths, IReadOnlyList<RepeatedPicture> Repeated, int PictureOrdinal,
        IReadOnlyList<LeftOutPicture> Hidden);

    /// <summary>
    /// T-354: the numbers (from 1) of the clips after the first that open in the middle of a group (an open GOP, as a part split
    /// from an x265 file has): their first pictures need pictures of the video they were cut from. A copy keeps them, and the decoder
    /// reads them against the clip ahead of them in this join. Nothing drops them, since a join of the parts in order needs them. A
    /// clip that cannot be read is not named.
    /// </summary>
    private async Task<List<int>> MidGroupStartsAsync(IReadOnlyList<string> inputPaths, CancellationToken ct)
    {
        var midGroup = new List<int>();
        if (_openings is null)
        {
            return midGroup;
        }

        for (var i = 1; i < inputPaths.Count; i++)
        {
            if (await _probe.ProbeAsync(inputPaths[i], ct).ConfigureAwait(false) is ProbeResult.ProbeSucceeded { Info: var info }
                && MainPicture(info) is { } picture
                && await _openings.OpensMidGroupAsync(inputPaths[i], picture.Index, picture.CodecName, ct).ConfigureAwait(false) == true)
            {
                midGroup.Add(i + 1);
            }
        }

        return midGroup;
    }

    private static string? MidGroupNote(IReadOnlyList<int> clips) =>
        clips.Count switch
        {
            0 => null,
            1 => $"Clip {clips[0]} opens on pictures that need what came before them in the video it was cut from. "
                + "Unless the clip ahead of it here is that part, the joint may show a few broken pictures.",
            _ => $"{ClipNames(clips)} open on pictures that need what came before them in the videos they were cut from. "
                + "Unless the clip ahead of each here is that part, the joints may show a few broken pictures.",
        };

    /// <summary>What <see cref="HiddenStartsAsync"/> found in the clips of a join.</summary>
    /// <param name="Inpoints">One per input, null for a clip as it is.</param>
    /// <param name="Behind">
    /// One per input: how much of a later clip that takes no inpoint lies before its start time (T-412), null for every other.
    /// </param>
    /// <param name="Hiding">The numbers (from 1) of the clips that show what they hide.</param>
    /// <param name="Unjoined">The later clips that cannot be joined cleanly into this output (T-356).</param>
    /// <param name="Gapped">How many clips, the first one counted, would leave a silent stretch after another.</param>
    /// <param name="ExtraTracks">True when a clip has a track that is neither a picture nor sound, a chapter track aside.</param>
    /// <param name="SoundEnded">True when a sound track of such a clip ended before its picture starts.</param>
    /// <param name="MatroskaRefuses">True when such a clip has uncompressed sound that Matroska does not take.</param>
    /// <param name="KeepsTimes">True when the times are copied as they are, so the first clip's hidden footage stays hidden.</param>
    /// <param name="OpensAt">
    /// The time of the first clip's first picture when that clip starts between keyframes (T-414) and the output can hold what
    /// is ahead of its first keyframe, so the command copies it; null otherwise.
    /// </param>
    /// <param name="StartLeftOut">True when the first clip starts between keyframes and the output cannot hold that start.</param>
    private sealed record HiddenStarts(
        TimeSpan?[] Inpoints, TimeSpan?[] Behind, List<int> Hiding, List<int> Unjoined, int Gapped, bool ExtraTracks,
        bool SoundEnded, bool MatroskaRefuses, bool KeepsTimes, TimeSpan? OpensAt, bool StartLeftOut);

    /// <summary>The uncompressed formats ffmpeg writes into Matroska; it refuses others, such as pcm_f32be and pcm_s8.</summary>
    private static readonly HashSet<string> MatroskaPcm = new(StringComparer.OrdinalIgnoreCase)
    {
        "pcm_s16le", "pcm_s16be", "pcm_s24le", "pcm_s24be", "pcm_s32le", "pcm_s32be", "pcm_s64le", "pcm_f32le", "pcm_f64le",
        "pcm_u8", "pcm_alaw", "pcm_mulaw",
    };

    /// <summary>
    /// Why a join is refused (T-356) over the clips whose uncompressed sound starts later than the pictures they hide, and
    /// only the ways out that work: an <c>.mkv</c> name where no clip has a track Matroska may not take, putting the clip
    /// first where it is the only such clip (the first clip counted) and none of its sound tracks has ended: the next clip's
    /// part of an ended track would land seconds early.
    /// </summary>
    private static string PcmGapRefusal(HiddenStarts starts)
    {
        var clips = starts.Unjoined;
        var named = clips.Count == 1
            ? $"Clip {clips[0]} has uncompressed (PCM) sound that does not play from the first of the pictures it hides before its start."
            : $"Clips {string.Join(", ", clips.Take(clips.Count - 1))} and {clips[^1]} have uncompressed (PCM) sound that does not play from the first of the pictures they hide before their start.";

        var ways = new List<string>();
        if (!starts.ExtraTracks && !starts.MatroskaRefuses)
        {
            ways.Add("give the output a name ending in .mkv");
        }

        if (starts.Gapped == 1 && !starts.SoundEnded)
        {
            ways.Add("put that clip first");
        }

        ways.Add(clips.Count == 1 ? "trim it again with a tool that re-encodes" : "trim them again with a tool that re-encodes");

        return named
            + " This output cannot hold the silent stretch between them, so the picture would stutter at the joint and the sound run late."
            + $" To join: {string.Join(", or ", ways)}.";
    }

    /// <summary>
    /// A Matroska output name. Such a file holds a stretch with no sound under its pictures, which an MP4, MOV or AVI does not
    /// (T-356), and it takes no MP4 subtitle (T-353).
    /// </summary>
    private static bool IsMatroskaName(string outputPath) =>
        Path.GetExtension(outputPath).ToLowerInvariant() is ".mkv" or ".mka";

    /// <summary>A transport stream output name: the ones ffmpeg's mpegts muxer takes.</summary>
    private static bool IsTransportName(string outputPath) =>
        Path.GetExtension(outputPath).ToLowerInvariant() is ".ts" or ".m2ts" or ".mts" or ".m2t";

    /// <summary>What a join says where the first clip's start could not go into its output (T-414). Null when it could.</summary>
    private static string? StartLeftOutNote(bool leftOut) =>
        leftOut
            ? "Clip 1 starts between keyframes. This output cannot hold the pictures ahead of its first keyframe, so they are "
              + "left out. Join into an .mp4 or .mkv to keep them."
            : null;

    /// <summary>
    /// What a join says of the clips whose hidden pictures the joined file shows (T-347). Null when there is none.
    /// </summary>
    private static string? HiddenStartNote(IReadOnlyList<int> clips)
    {
        if (clips.Count == 0)
        {
            return null;
        }

        var named = clips.Count == 1
            ? $"Clip {clips[0]} shows footage its own file hides before its start."
            : $"Clips {string.Join(", ", clips.Take(clips.Count - 1))} and {clips[^1]} show footage their own files hide before their start.";
        return named + " This join does not hide it.";
    }

    /// <summary>What a join says of the clips put together from pieces of their video (T-394). Null when there is none.</summary>
    private static string? PiecesNote(IReadOnlyList<int> clips) =>
        clips.Count switch
        {
            0 => null,
            1 => $"Clip {clips[0]} is put together from pieces of its video. The joined file may show what the clip hides "
                + "between and after them, with broken pictures there.",
            _ => $"{ClipNames(clips)} are put together from pieces of their videos. The joined file may show what the clips hide "
                + "between and after them, with broken pictures there.",
        };

    /// <summary>
    /// The name the finished join takes (T-303): <paramref name="outFull"/>, unless it is by now a listed video's, or a
    /// file has appeared there and the request does not overwrite; then the next numbered name that is neither. The list
    /// is asked here, not when the run started, so a video added during the join counts.
    /// </summary>
    private static string NameToTake(JoinRequest req, string outFull)
    {
        var listed = req.ListedNow?.Invoke() ?? Array.Empty<string>();
        bool IsListed(string path) => listed.Any(video => FileIdentity.SameFile(Path.GetFullPath(video), path));

        if (!IsListed(outFull) && (req.Overwrite || !File.Exists(outFull)))
        {
            return outFull;
        }

        return NumberedName.FirstFree(outFull, path => File.Exists(path) || IsListed(path))
            ?? throw new IOException($"Could not find a free output name near '{outFull}' after 10000 attempts.");
    }

    private async Task<TimeSpan?> SumDurationsAsync(IReadOnlyList<string> inputPaths, CancellationToken ct)
    {
        var total = TimeSpan.Zero;
        foreach (var p in inputPaths)
        {
            var result = await _probe.ProbeAsync(p, ct).ConfigureAwait(false);
            if (result is ProbeResult.ProbeSucceeded ok)
            {
                total += ok.Info.Duration;
            }
            else
            {
                // A probe hiccup here only degrades progress reporting, not correctness.
                return null;
            }
        }

        return total;
    }
}
