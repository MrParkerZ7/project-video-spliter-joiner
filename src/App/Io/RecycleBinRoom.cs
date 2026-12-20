using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace VideoSplitJoiner.App.Io;

/// <summary>
/// What this app has put into each volume's Recycle Bin since it started (T-297), and what must not be pushed out to
/// save it. Windows makes room by dropping the entries deleted longest ago, so the oldest of the app's originals goes
/// only after everything older than it, and is safe while everything deleted <b>at or after</b> it still fits, the
/// files other programs put there since included. <see cref="RecycleBinLimits"/> weighs the next file against that.
///
/// <para>An original that has left the bin (emptied, restored) no longer counts.</para>
/// </summary>
internal sealed class RecycleBinRoom
{
    private readonly object _gate = new();
    private readonly Dictionary<string, List<Original>> _sent = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _kept = new(StringComparer.OrdinalIgnoreCase);

    // A bin record never changes once written, so a sweep opens each one once however often it weighs.
    private readonly Dictionary<(string Record, DateTime Written), (long Bytes, DateTime DeletedUtc)> _records = new();

    /// <summary>One record for the app: both screens and the runs fill the same bins.</summary>
    public static RecycleBinRoom Shared { get; } = new();

    /// <summary>A disposer weighs a file and sends it under this, so two at once cannot both take the last room.</summary>
    public object Sending { get; } = new();

    /// <summary>
    /// A file of <paramref name="bytes"/> went into that volume's bin. <paramref name="inBin"/> is where it is there
    /// (<c>...\$Recycle.Bin\{user}\$Rxxxxxx.mp4</c>), or null when the shell did not say.
    /// </summary>
    public void Sent(string volume, string? inBin, long bytes)
    {
        lock (_gate)
        {
            if (!_sent.TryGetValue(volume, out var originals))
            {
                _sent[volume] = originals = new List<Original>();
            }

            originals.Add(new Original(inBin, bytes));
        }
    }

    /// <summary>The bytes of that volume's bin that Windows would drop after the app's oldest original still in it.</summary>
    public long HeldIn(string volume)
    {
        lock (_gate)
        {
            if (!_sent.TryGetValue(volume, out var originals))
            {
                return 0;
            }

            originals.RemoveAll(o => o.InBin is not null && HasLeft(o.InBin));
            if (originals.Count == 0)
            {
                return 0;
            }

            var own = originals.Sum(o => o.Bytes);
            var oldest = originals.Find(o => o.InBin is not null)?.InBin;
            if (oldest is null || BytesSince(oldest) is not { } since)
            {
                return own;
            }

            // An original the shell gave no path for cannot be dated, so its bytes are added, at worst twice over.
            return Math.Max(own, since + originals.Where(o => o.InBin is null).Sum(o => o.Bytes));
        }
    }

    /// <summary>Remembers a file that was left on disk for lack of room.</summary>
    public void Keep(string path)
    {
        lock (_gate)
        {
            _kept.Add(path);
        }
    }

    public void ForgetKept(string path)
    {
        lock (_gate)
        {
            _kept.Remove(path);
        }
    }

    public bool WasKept(string path)
    {
        lock (_gate)
        {
            return _kept.Contains(path);
        }
    }

    /// <summary>Gone from a bin folder that can be seen; an unreachable drive says nothing, and the record stands.</summary>
    private static bool HasLeft(string inBin) =>
        !File.Exists(inBin) && !Directory.Exists(inBin) && Directory.Exists(Path.GetDirectoryName(inBin));

    /// <summary>
    /// The size of everything in that bin deleted at or after the item, read from the bin's own records (one <c>$I</c>
    /// file per entry: a version, the size, the time of deletion). Null when they cannot be read.
    /// </summary>
    private long? BytesSince(string inBin)
    {
        try
        {
            var folder = Path.GetDirectoryName(inBin)!;
            var own = Path.Combine(folder, "$I" + Path.GetFileName(inBin)[2..]);
            if (EntryIn(own, File.GetLastWriteTimeUtc(own)) is not { } oldest)
            {
                return null;
            }

            var bin = new DirectoryInfo(folder);
            var present = new HashSet<string>(
                bin.EnumerateFileSystemInfos("$R*").Select(item => item.Name[2..]), StringComparer.OrdinalIgnoreCase);
            var total = 0L;
            foreach (var record in bin.EnumerateFiles("$I*"))
            {
                // The listing's own time first: a bin of thousands is not opened file by file. A record whose item
                // is gone takes no room.
                if (record.LastWriteTimeUtc >= oldest.DeletedUtc.AddMinutes(-1)
                    && present.Contains(record.Name[2..])
                    && EntryIn(record.FullName, record.LastWriteTimeUtc) is { } entry
                    && entry.DeletedUtc >= oldest.DeletedUtc)
                {
                    total += entry.Bytes;
                }
            }

            return total;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private (long Bytes, DateTime DeletedUtc)? EntryIn(string record, DateTime written)
    {
        if (_records.TryGetValue((record, written), out var known))
        {
            return known;
        }

        try
        {
            using var reader = new BinaryReader(
                new FileStream(record, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            if (reader.ReadInt64() is not (1 or 2))   // Windows Vista to 8.1, and 10 on
            {
                return null;
            }

            var bytes = reader.ReadInt64();
            var entry = (bytes, DateTime.FromFileTimeUtc(reader.ReadInt64()));
            _records[(record, written)] = entry;
            return entry;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private sealed record Original(string? InBin, long Bytes);
}
