using System.Diagnostics;
using System.Text;

namespace VideoSplitJoiner.Core.Ffmpeg;

/// <summary>Runs ffprobe queries and returns their stdout (typically JSON).</summary>
public interface IFfprobeRunner
{
    /// <summary>
    /// Run ffprobe with the given args and return its stdout. Throws
    /// <see cref="FfprobeException"/> on a non-zero exit (a probe failure is exceptional),
    /// <see cref="FfmpegNotFoundException"/> if the binary cannot be located, and
    /// <see cref="OperationCanceledException"/> if cancelled.
    /// </summary>
    Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default);

    /// <summary>
    /// Run ffprobe with the given args and hand its stdout to <paramref name="onLine"/> a line at a time, in order (T-212).
    /// It fails as <see cref="RunJsonAsync"/> does, and what a failed or cancelled run handed over says nothing. This default
    /// reads the whole output first; <see cref="FfprobeRunner"/> hands each line over as it arrives, off the caller's thread,
    /// and keeps none.
    /// </summary>
    async Task RunLinesAsync(FfmpegArgs args, Action<string> onLine, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onLine);
        using var output = new StringReader(await RunJsonAsync(args, ct).ConfigureAwait(false));
        while (output.ReadLine() is { } line)
        {
            onLine(line);
        }
    }
}

/// <summary>
/// Default ffprobe runner. Same process discipline as <see cref="FfmpegRunner"/> but
/// captures stdout (the JSON payload) and treats a non-zero exit as an exception.
/// </summary>
public sealed class FfprobeRunner : IFfprobeRunner
{
    private const int TailSize = 40;

    /// <summary>How long a cancelled run waits for its output to be read out, so that no line follows the cancel.</summary>
    private static readonly TimeSpan DrainLimit = TimeSpan.FromSeconds(5);

    private readonly IFfmpegBinaryLocator _locator;

    /// <summary>Test seam (T-205): called with each child once it is started and its priority is set.</summary>
    internal Action<Process>? Started { get; set; }

    public FfprobeRunner(IFfmpegBinaryLocator locator)
    {
        _locator = locator ?? throw new ArgumentNullException(nameof(locator));
    }

    /// <inheritdoc />
    public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default) =>
        RunAsync(args, (stdout, _) => stdout.ReadToEndAsync(), ct);

    /// <inheritdoc />
    public Task RunLinesAsync(FfmpegArgs args, Action<string> onLine, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onLine);

        // On the pool: a scan may be started from the UI thread, which must not parse its lines.
        return RunAsync(args, (stdout, process) => Task.Run(() =>
        {
            try
            {
                while (stdout.ReadLine() is { } line)
                {
                    onLine(line);
                }
            }
            catch
            {
                // Nobody reads the pipe from here on, and ffprobe would wait on it for ever.
                KilledProcess.Kill(process);
                throw;
            }

            return true;
        }), ct);
    }

    /// <summary>One ffprobe run: <paramref name="read"/> takes its stdout while it runs.</summary>
    private async Task<T> RunAsync<T>(FfmpegArgs args, Func<StreamReader, Process, Task<T>> read, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);

        var exe = _locator.ResolveFfprobe();
        var tail = new RollingTail(TailSize);

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            // ffprobe emits UTF-8 (its JSON payload on stdout, diagnostics on stderr) regardless
            // of the Windows console codepage. Decode both as UTF-8 so unicode paths in the JSON
            // and in error output survive intact instead of becoming mojibake (T-036).
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var a in args.ToList())
        {
            psi.ArgumentList.Add(a);
        }

        using var process = new Process { StartInfo = psi };
        process.Start();
        ChildPriority.Apply(process, args);
        Started?.Invoke(process);

        try
        {
            process.StandardInput.Close();
        }
        catch
        {
            // stdin may already be closed; ignore.
        }

        var stdErrTask = Task.Run(async () =>
        {
            string? line;
            while ((line = await process.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
            {
                tail.Add(line);
            }
        });

        var stdOutTask = read(process.StandardOutput, process);

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await KilledProcess.KillAndWaitAsync(process).ConfigureAwait(false);
            await DrainAsync(stdOutTask).ConfigureAwait(false);
            throw;
        }

        await stdErrTask.ConfigureAwait(false);
        var stdout = await stdOutTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            throw new FfprobeException(process.ExitCode, tail.Snapshot());
        }

        return stdout;
    }

    /// <summary>Waits for a cancelled run's reader, whatever ended it: the cancel is what the caller gets.</summary>
    private static async Task DrainAsync(Task reader)
    {
        try
        {
            await reader.WaitAsync(DrainLimit).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A reader cut off by the kill, or one still busy at the limit.
        }
    }
}
