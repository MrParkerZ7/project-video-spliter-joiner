namespace VideoSplitJoiner.Core.Io;

/// <summary>
/// T-205: one whole-file read at a time on each spinning disk. Three at once take turns at one head and all end far later than three in
/// turn; files on an SSD, or on a drive <paramref name="spinningDiskOf"/> (the app's is <see cref="SpinningDisk.NumberOf"/>) does not
/// name, never wait here.
/// </summary>
public sealed class DiskTurns(Func<string, int?> spinningDiskOf)
{
    private readonly object _gate = new();
    private readonly Dictionary<int, SemaphoreSlim> _disks = new();
    private readonly Dictionary<string, Task> _lastAsked = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Wait for the turn at the disk <paramref name="path"/> is on. The caller releases what it gets once the file is no longer read; null
    /// when there is nothing to take turns at. The drive is asked off the caller's thread, since it can be slow to answer, and the files of
    /// one drive are asked about one after another, so that they queue in the order they came and wait for no other drive's answer.
    /// </summary>
    public async Task<SemaphoreSlim?> EnterAsync(string path, CancellationToken ct)
    {
        Task<(SemaphoreSlim? Turn, Task Mine)> asked;
        lock (_gate)
        {
            var drive = Path.GetPathRoot(path) ?? string.Empty;
            asked = _lastAsked.GetValueOrDefault(drive, Task.CompletedTask)
                .ContinueWith(_ => Queue(path, ct), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            _lastAsked[drive] = asked;
        }

        // Not left early when cancelled: a turn already taken would be lost. The wait itself ends on the token.
        var (turn, mine) = await asked.ConfigureAwait(false);
        await mine.ConfigureAwait(false);
        return turn;
    }

    private (SemaphoreSlim?, Task) Queue(string path, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || spinningDiskOf(path) is not { } disk)
        {
            return (null, ct.IsCancellationRequested ? Task.FromCanceled(ct) : Task.CompletedTask);
        }

        lock (_gate)
        {
            if (!_disks.TryGetValue(disk, out var turn))
            {
                _disks[disk] = turn = new SemaphoreSlim(1, 1);
            }

            return (turn, turn.WaitAsync(ct));
        }
    }
}
