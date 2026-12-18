using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Media;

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
    /// time_base) and audio (codec, sample_rate, channels). A missing file or failed probe on any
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
    private readonly ErrorLogWriter _logWriter;

    /// <summary>How the temp sweep and a refused last step wait between tries (T-295, T-304); a test replaces it.</summary>
    internal Func<TimeSpan, Task> SweepDelay { get; set; } = Task.Delay;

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
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _probe = probe ?? throw new ArgumentNullException(nameof(probe));
        _logWriter = logWriter ?? throw new ArgumentNullException(nameof(logWriter));
    }

    /// <inheritdoc />
    public async Task<CompatReport> CheckCompatibilityAsync(
        IReadOnlyList<string> inputPaths,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inputPaths);

        if (inputPaths.Count == 0)
        {
            return CompatReport.Incompatible(new[]
            {
                new Mismatch("input_count", "No inputs supplied — nothing to join."),
            });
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
            return CompatReport.Incompatible(probeFailures);
        }

        return CompatChecker.Compare(infos);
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
        var report = await CheckCompatibilityAsync(req.InputPaths, ct).ConfigureAwait(false);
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

        var outDir = Path.GetDirectoryName(outFull);
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        // --- Write the concat list file + a temp output, then move into place (cancel-safe). ---
        var listFile = Path.Combine(Path.GetTempPath(), "vsj-join-" + Guid.NewGuid().ToString("N") + ".txt");
        var tempOut = outFull + ".vsj-join-" + Guid.NewGuid().ToString("N") + Path.GetExtension(outFull);

        // Set once a refused last step has thrown: its error says whether the working file stayed.
        var accountedFor = false;

        try
        {
            var listBody = JoinArgsBuilder.RenderConcatList(req.InputPaths);
            await File.WriteAllTextAsync(listFile, listBody, ct).ConfigureAwait(false);

            var args = JoinArgsBuilder.ConcatCopy(listFile, tempOut);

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
            if (!result.Success)
            {
                var fullStdErr = result.StdErrText;

                // Persist the FULL stderr (+ command + exit code + timestamp) to a per-run log so the
                // user has the complete output, not just the tail. Best-effort — a write failure
                // returns null and never aborts the (already-failing) op.
                var command = "ffmpeg " + string.Join(" ", args.ToList());
                var logPath = _logWriter.TryWrite("join", command, result.ExitCode, fullStdErr);

                return JoinResult.RefusedWithLog(
                    CompatReport.Incompatible(new[]
                    {
                        new Mismatch(
                            "ffmpeg",
                            $"ffmpeg concat failed (exit {result.ExitCode}). Last output:{Environment.NewLine}{fullStdErr}"),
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
            return JoinResult.Ok(name, warning);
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
        }
    }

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
