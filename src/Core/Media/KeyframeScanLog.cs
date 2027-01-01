using System.Globalization;
using VideoSplitJoiner.Core.Errors;

namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// One line for every keyframe scan of an MP4 or MOV file that did not end on the file's sample table, saying why (T-367). The
/// reader of the table declines a file it cannot prove, and the whole-file scan that follows looks the same from outside
/// whatever the reason was.
///
/// <para>A line holds the time (UTC), the extension, the size, the path that answered (<c>packets</c> or <c>frames</c>;
/// <c>failed</c> when none did; <c>stopped</c> when nobody waited for the scan any more), the seconds the scan took and the
/// reason. It never names the file: no path, no folder, no file name and no hash of one. The extension is one of a fixed few,
/// and a reason holds no message of an error.</para>
///
/// <para>Writes to <c>%LOCALAPPDATA%/VideoSplitJoiner/logs/keyframe-scan.log</c>, capped, append-only and entirely
/// best-effort: a diagnostic must never be the reason a scan fails.</para>
/// </summary>
public sealed class KeyframeScanLog
{
    private const long DefaultMaxBytes = 256 * 1024;

    // The names of the ISO base media family, which the sample-table reader is for.
    private static readonly string[] Extensions = { ".mp4", ".m4v", ".mov", ".3gp", ".3g2" };

    // One lock for all: the scans of a whole drop end at the same time, on their own threads.
    private static readonly object Gate = new();

    private readonly string _directory;
    private readonly long _maxBytes;

    /// <summary>A log in <paramref name="directory"/>. Nothing is created on disk until a line is written.</summary>
    public KeyframeScanLog(string directory)
        : this(directory, DefaultMaxBytes)
    {
    }

    internal KeyframeScanLog(string directory, long maxBytes)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _maxBytes = maxBytes;
    }

    /// <summary>Redirects <see cref="Default"/> away from the user's real app data: for tests (the T-140 lesson).</summary>
    public static string? DefaultDirectoryOverride { get; set; }

    /// <summary>The full path of the log.</summary>
    public string LogPath => Path.Combine(_directory, "keyframe-scan.log");

    /// <summary>The log the app uses, beside its other logs.</summary>
    public static KeyframeScanLog Default() =>
        new(DefaultDirectoryOverride is { Length: > 0 } redirected ? redirected : ErrorLogWriter.DefaultLogDirectory());

    /// <summary>Whether the scans of this file are recorded: an MP4 or MOV by its name.</summary>
    internal static bool Covers(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Write the line of one scan of <paramref name="path"/>; nothing for a file <see cref="Covers"/> refuses. Never throws.
    /// <paramref name="reason"/> is written as it is, so it must not name the file.
    /// </summary>
    internal void Record(string path, string used, string reason, TimeSpan took)
    {
        try
        {
            if (!Covers(path))
            {
                return;
            }

            var line = string.Create(
                CultureInfo.InvariantCulture,
                $"{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss'Z'} ext={Path.GetExtension(path).ToLowerInvariant()} size={SizeInMegabytes(path)}MB path={used} seconds={took.TotalSeconds:0.0} reason={reason}");

            lock (Gate)
            {
                Directory.CreateDirectory(_directory);
                var log = LogPath;
                if (File.Exists(log) && new FileInfo(log).Length > _maxBytes)
                {
                    // Keep the recent half: the interesting scan is the one that just happened.
                    var kept = File.ReadAllLines(log);
                    File.WriteAllLines(log, kept.Skip(kept.Length / 2));
                }

                File.AppendAllText(log, line + Environment.NewLine);
            }
        }
        catch
        {
            // A diagnostic must never be the reason something fails.
        }
    }

    /// <summary>The file's size in megabytes, or <c>?</c> when it can no longer be read (moved or deleted since).</summary>
    private static string SizeInMegabytes(string path)
    {
        try
        {
            return (new FileInfo(path).Length / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "?";
        }
    }
}
