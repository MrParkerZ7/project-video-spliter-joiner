using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// What one keyframe scan read: the keyframes and, when it read packets, their two times (T-311), the time a stream copy starts at
/// (T-340) and the long steps of the picture's decoding time (T-376). Held as one, never apart.
/// </summary>
internal sealed record KeyframeScan(
    IReadOnlyList<TimeSpan> Keyframes, IReadOnlyList<KeyframeSeekPoint> SeekPoints, TimeSpan? CopyStart,
    IReadOnlyList<DecodingStep>? LongSteps = null, ScanClock? Clock = null);

/// <summary>
/// What the packets told of the picture's clock (T-445, T-447): the first decoding time, each place it stops running on (the
/// time before it and how far it moves, below zero when back), whether some picture has no presentation time, and each single
/// damaged decoding time (T-449): the time before it and how far it is from where the clock puts it.
/// </summary>
internal sealed record ScanClock(
    TimeSpan First, IReadOnlyList<DecodingStep> Breaks, bool UntimedPictures, IReadOnlyList<DecodingStep>? Damaged = null);

/// <summary>
/// A long step of the picture's decoding time (T-376): the time it starts from and how long it is. With it the stretch it is
/// stored in (T-449): how often the clock has started again before it.
/// </summary>
internal readonly record struct DecodingStep(TimeSpan From, TimeSpan Length, int Stretch = 0);

/// <summary>
/// The keyframe scans kept on disk between runs (T-200, ADR 0028), so reopening a large MKV or TS does not read the whole
/// file again. One file per file version, named by the SHA-256 of the format, the Core build and the probe's cache key
/// (full path, write time, length): no video's path is written in plain text, a changed file has another name, and a
/// build from changed Core sources or another commit leaves the older entries unread (the build is deterministic), so a
/// changed scan rule never serves an old list.
/// <para>It is a cache and nothing more: every failure to read or write is a miss, never an error, and an entry that does
/// not parse is deleted. It holds at most <see cref="MaxEntries"/> entries and <see cref="MaxBytes"/> bytes, the least
/// recently used going first, and deletes only files it named itself.</para>
/// </summary>
public sealed class KeyframeDiskStore
{
    internal const int MaxEntries = 2048; // above an ordinary batch: re-read in order, a smaller set would never hit
    internal const long MaxBytes = 32L * 1024 * 1024;

    private const int FormatVersion = 1;
    private const string Extension = ".json";
    private const string TempExtension = ".tmp";
    private const int NameLength = 64; // a SHA-256 in hex

    private static readonly TimeSpan AbandonedTempAge = TimeSpan.FromHours(1);

    private readonly string _folder;
    private readonly string _build;
    private readonly int _maxEntries;
    private readonly long _maxBytes;

    internal KeyframeDiskStore(string folder, string build, int maxEntries, long maxBytes)
    {
        _folder = folder;
        _build = build;
        _maxEntries = maxEntries;
        _maxBytes = maxBytes;
    }

    /// <summary>Test seam: called on the thread that is about to read or write the store.</summary>
    internal Action? BeforeIoForTest { get; set; }

    /// <summary>Redirects <see cref="DefaultFolder"/> away from the user's real app data: for tests (the T-140 lesson).</summary>
    public static string? DefaultFolderOverride { get; set; }

    /// <summary><c>%LOCALAPPDATA%/VideoSplitJoiner/keyframes</c>, the OS temp folder standing in where there is none.</summary>
    public static string DefaultFolder()
    {
        if (DefaultFolderOverride is { Length: > 0 } redirected)
        {
            return redirected;
        }

        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root))
        {
            root = Path.GetTempPath();
        }

        return Path.Combine(root, "VideoSplitJoiner", "keyframes");
    }

    /// <summary>The store the app uses. Nothing is created on disk until a scan is kept.</summary>
    public static KeyframeDiskStore Default() =>
        new(DefaultFolder(), typeof(KeyframeDiskStore).Module.ModuleVersionId.ToString("N"), MaxEntries, MaxBytes);

    /// <summary>The kept scan of <paramref name="cacheKey"/>, or null when there is none that can be read.</summary>
    internal KeyframeScan? TryLoad(string cacheKey)
    {
        BeforeIoForTest?.Invoke();
        var path = PathFor(cacheKey);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            KeyframeScan? scan;
            try
            {
                scan = Read(JsonSerializer.Deserialize<Entry>(File.ReadAllBytes(path)));
            }
            catch (JsonException)
            {
                scan = null;
            }

            if (scan is null)
            {
                TryDelete(path);
                return null;
            }

            Touch(path);
            return scan;
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            return null;
        }
    }

    /// <summary>Keep <paramref name="scan"/> under <paramref name="cacheKey"/>, then drop what is over the limits. Never throws.</summary>
    internal void Save(string cacheKey, KeyframeScan scan)
    {
        BeforeIoForTest?.Invoke();
        var path = PathFor(cacheKey);
        var temp = path + "." + Guid.NewGuid().ToString("N") + TempExtension;
        try
        {
            Directory.CreateDirectory(_folder);
            var entry = new Entry(
                FormatVersion,
                scan.Keyframes.Select(k => k.Ticks).ToArray(),
                scan.SeekPoints.SelectMany(p => new[] { p.Presentation.Ticks, p.Decoding.Ticks }).ToArray(),
                scan.CopyStart?.Ticks,
                scan.LongSteps?.SelectMany(d => new[] { d.From.Ticks, d.Length.Ticks }).ToArray(),
                scan.Clock?.First.Ticks,
                scan.Clock?.Breaks.SelectMany(d => new[] { d.From.Ticks, d.Length.Ticks }).ToArray(),
                scan.Clock?.UntimedPictures,
                scan.Clock?.Damaged?.SelectMany(d => new[] { d.From.Ticks, d.Length.Ticks }).ToArray(),
                scan.LongSteps?.Select(d => d.Stretch).ToArray(),
                scan.Clock?.Damaged?.Select(d => d.Stretch).ToArray());
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(entry));
            File.Move(temp, path, overwrite: true); // a reader never sees half an entry
            Trim();
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            TryDelete(temp);
        }
    }

    private string PathFor(string cacheKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{FormatVersion}|{_build}|{cacheKey}"));
        return Path.Combine(_folder, Convert.ToHexString(hash) + Extension);
    }

    private static KeyframeScan? Read(Entry? entry)
    {
        if (entry is not { Version: FormatVersion, Keyframes: { Length: > 0 } keyframes, SeekPoints: { } points }
            || points.Length % 2 != 0
            || (entry.LongSteps?.Length ?? 0) % 2 != 0
            || (entry.ClockBreaks?.Length ?? 0) % 2 != 0
            || (entry.Damaged?.Length ?? 0) % 2 != 0
            || !Ascends(keyframes, 1)
            || !Ascends(points, 2))
        {
            return null;
        }

        var seekPoints = new KeyframeSeekPoint[points.Length / 2];
        for (var i = 0; i < seekPoints.Length; i++)
        {
            seekPoints[i] = new KeyframeSeekPoint(TimeSpan.FromTicks(points[2 * i]), TimeSpan.FromTicks(points[(2 * i) + 1]));
        }

        return new KeyframeScan(
            Array.AsReadOnly(keyframes.Select(TimeSpan.FromTicks).ToArray()),
            Array.AsReadOnly(seekPoints),
            entry.CopyStart is { } start ? TimeSpan.FromTicks(start) : null,
            Steps(entry.LongSteps, entry.LongStretches),
            entry.UntimedPictures is { } untimed && entry.ClockFirst is { } first
                ? new ScanClock(
                    TimeSpan.FromTicks(first), Steps(entry.ClockBreaks), untimed, Steps(entry.Damaged, entry.DamagedStretches))
                : null);
    }

    private static IReadOnlyList<DecodingStep> Steps(long[]? values, int[]? stretches = null) =>
        (values ?? Array.Empty<long>()).Chunk(2)
            .Select((p, i) => new DecodingStep(
                TimeSpan.FromTicks(p[0]), TimeSpan.FromTicks(p[1]), stretches is not null && i < stretches.Length ? stretches[i] : 0))
            .ToList();

    private static bool Ascends(long[] values, int step)
    {
        for (var i = step; i < values.Length; i += step)
        {
            if (values[i] <= values[i - step])
            {
                return false;
            }
        }

        return true;
    }

    private void Trim()
    {
        var files = new DirectoryInfo(_folder).GetFiles();
        var kept = 0;
        var bytes = 0L;
        foreach (var file in files.Where(f => IsEntryName(f.Name)).OrderByDescending(f => f.LastWriteTimeUtc))
        {
            kept++;
            bytes += file.Length;
            if (kept > _maxEntries || bytes > _maxBytes)
            {
                TryDelete(file.FullName);
            }
        }

        // What a run that ended half way through a write left behind.
        foreach (var file in files.Where(f => IsTempName(f.Name) && DateTime.UtcNow - f.LastWriteTimeUtc > AbandonedTempAge))
        {
            TryDelete(file.FullName);
        }
    }

    private static bool IsEntryName(string name) =>
        name.Length == NameLength + Extension.Length
        && name.EndsWith(Extension, StringComparison.Ordinal)
        && name.AsSpan(0, NameLength).IndexOfAnyExcept("0123456789ABCDEF") < 0;

    private static bool IsTempName(string name)
    {
        var entryLength = NameLength + Extension.Length;
        return name.Length > entryLength
            && name.EndsWith(TempExtension, StringComparison.Ordinal)
            && IsEntryName(name[..entryLength]);
    }

    /// <summary>A read counts as a use: the file's write time is what <see cref="Trim"/> orders by.</summary>
    private static void Touch(string path)
    {
        try
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            // Only the order of eviction suffers.
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (IsStoreFailure(ex))
        {
            // Another program holds it: it goes another time.
        }
    }

    private static bool IsStoreFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or System.Security.SecurityException;

    private sealed record Entry(
        [property: JsonPropertyName("v")] int Version,
        [property: JsonPropertyName("k")] long[]? Keyframes,
        [property: JsonPropertyName("s")] long[]? SeekPoints,
        [property: JsonPropertyName("c")] long? CopyStart,
        [property: JsonPropertyName("d")] long[]? LongSteps,
        [property: JsonPropertyName("f")] long? ClockFirst = null,
        [property: JsonPropertyName("b")] long[]? ClockBreaks = null,
        [property: JsonPropertyName("u")] bool? UntimedPictures = null,
        [property: JsonPropertyName("x")] long[]? Damaged = null,
        [property: JsonPropertyName("ds")] int[]? LongStretches = null,
        [property: JsonPropertyName("xs")] int[]? DamagedStretches = null);
}
