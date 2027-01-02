using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace VideoSplitJoiner.App.ViewModels;

/// <summary>
/// T-205: makes the app's best-effort readers (hover and cut-point pictures, the waveform, a picture re-take) yield to a run. While a
/// run holds them, a read that is going on is cancelled and a new one waits; when the run ends, each is asked again. On a spinning disk
/// a second reader costs the export far more than its own bytes, and lowering its priority does not help the disk.
/// <para>One instance is shared by every screen, since they share the disks. Only for what the app reads on its own: what the user asks
/// for by hand (a snapshot, a save, playing the preview) does not go through here. WPF-free; leases are taken and ended on the UI
/// thread, and the reads wait on any.</para>
/// </summary>
public sealed class ReaderHold
{
    private readonly object _gate = new();
    private readonly Dictionary<string, FileStamp?> _before = new(StringComparer.OrdinalIgnoreCase);
    private int _leases;
    private int _reading;
    private CancellationTokenSource _held = new();
    private TaskCompletionSource _released = Completed();

    /// <summary>True while a run holds the readers back.</summary>
    internal bool IsHeld
    {
        get
        {
            lock (_gate)
            {
                return _leases > 0;
            }
        }
    }

    /// <summary>A lease of one run, not taken yet: <see cref="Lease.Take"/> holds the readers, disposing it lets them go.</summary>
    public Lease NewLease() => new(this);

    /// <summary>
    /// Run <paramref name="read"/> of <paramref name="path"/> while nothing holds the readers, again from the start when a run cut it
    /// short. Null when the read has no result, and when <paramref name="path"/> is no longer the file it was: a run may have replaced
    /// it with its trimmed version, where the same time is another picture. Throws <see cref="OperationCanceledException"/> when
    /// <paramref name="ct"/> is cancelled while it waits.
    /// </summary>
    public async Task<T?> ReadAsync<T>(string path, Func<CancellationToken, Task<T?>> read, CancellationToken ct)
        where T : class
    {
        FileStamp? asked = null;
        for (var first = true; ; first = false)
        {
            Task released;
            CancellationToken held;
            FileStamp? before = null;
            bool known;
            lock (_gate)
            {
                released = _released.Task;
                held = _held.Token;
                known = first && _before.TryGetValue(path, out before);
            }

            if (first)
            {
                // Asked for during a run that reads this very file: what it was before the run, which may have replaced it already.
                asked = known ? before : Stamp(path);
            }

            if (!released.IsCompleted)
            {
                await released.WaitAsync(ct).ConfigureAwait(false);
                continue; // another run may have taken it meanwhile
            }

            if (!first && Stamp(path) != asked)
            {
                return null;
            }

            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, held);
            lock (_gate)
            {
                _reading++;
            }

            try
            {
                // The services answer a cancelled read with null, never with a throw; either way it is asked again.
                if (await read(either.Token).ConfigureAwait(false) is { } result)
                {
                    return result;
                }
            }
            catch (OperationCanceledException) when (held.IsCancellationRequested && !ct.IsCancellationRequested)
            {
            }
            finally
            {
                lock (_gate)
                {
                    _reading--;
                    Monitor.PulseAll(_gate);
                }
            }

            if (!held.IsCancellationRequested || ct.IsCancellationRequested)
            {
                return null;
            }
        }
    }

    private void Take(IEnumerable<string> files)
    {
        var stamps = new List<(string Path, FileStamp? Stamp)>();
        foreach (var file in files)
        {
            stamps.Add((file, Stamp(file)));
        }

        CancellationTokenSource? stop = null;
        lock (_gate)
        {
            foreach (var (path, stamp) in stamps)
            {
                _before.TryAdd(path, stamp);
            }

            if (++_leases == 1)
            {
                _released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                stop = _held;
            }
        }

        stop?.Cancel();
    }

    private void End()
    {
        TaskCompletionSource? go = null;
        lock (_gate)
        {
            if (--_leases == 0)
            {
                // Not disposed: a read that has just been cancelled may still be looking at its token.
                _held = new CancellationTokenSource();
                _before.Clear();
                go = _released;
            }
        }

        go?.SetResult();
    }

    private void WaitUntilQuiet(TimeSpan atMost)
    {
        var until = Stopwatch.GetTimestamp() + (long)(atMost.TotalSeconds * Stopwatch.Frequency);
        lock (_gate)
        {
            while (_reading > 0 && until - Stopwatch.GetTimestamp() is > 0 and var left)
            {
                Monitor.Wait(_gate, TimeSpan.FromSeconds((double)left / Stopwatch.Frequency));
            }
        }
    }

    private static FileStamp? Stamp(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? new FileStamp(file.Length, file.LastWriteTimeUtc) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static TaskCompletionSource Completed()
    {
        var done = new TaskCompletionSource();
        done.SetResult();
        return done;
    }

    private readonly record struct FileStamp(long Length, DateTime Written);

    /// <summary>One run's hold. Each run ends only its own, so a run started as another ends keeps the readers held.</summary>
    public sealed class Lease(ReaderHold hold) : IDisposable
    {
        private bool _taken;

        /// <summary>Hold the readers back from here on. <paramref name="files"/> are the videos the run may replace. A second call does nothing.</summary>
        public void Take(IEnumerable<string> files)
        {
            if (!_taken)
            {
                _taken = true;
                hold.Take(files);
            }
        }

        /// <summary>
        /// Hold the readers, and wait until those that were reading have let go of their files: for a delete, which an open file refuses.
        /// Ending an ffmpeg process takes a moment; at most a second, after which the delete says who still holds the file.
        /// </summary>
        public void TakeAndLetGo()
        {
            Take(Array.Empty<string>());
            hold.WaitUntilQuiet(TimeSpan.FromSeconds(1));
        }

        public void Dispose()
        {
            if (_taken)
            {
                _taken = false;
                hold.End();
            }
        }
    }
}
