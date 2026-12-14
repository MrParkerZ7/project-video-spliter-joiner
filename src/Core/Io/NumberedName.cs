namespace VideoSplitJoiner.Core.Io;

/// <summary>
/// The numbered names an output falls back to when its own is not to be had: <c>&lt;stem&gt;_2&lt;ext&gt;</c>,
/// <c>_3</c>, … beside it. Bulk Cut and Join share it (T-303); each says what "taken" means for it.
/// </summary>
internal static class NumberedName
{
    private const int LastSuffix = 10_000;

    /// <summary>
    /// The first free name at or after <paramref name="desiredPath"/>: the path itself, else its numbered forms, as
    /// full paths. A name <paramref name="isTaken"/> claims, or a folder has, is not free. Null when none up to
    /// <c>_10000</c> is.
    /// </summary>
    public static string? FirstFree(string desiredPath, Func<string, bool> isTaken)
    {
        bool Free(string path) => !isTaken(path) && !Directory.Exists(path);

        var full = Path.GetFullPath(desiredPath);
        if (Free(full))
        {
            return full;
        }

        var dir = Path.GetDirectoryName(full) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(full);
        var ext = Path.GetExtension(full);

        for (var suffix = 2; suffix <= LastSuffix; suffix++)
        {
            var candidate = Path.GetFullPath(Path.Combine(dir, $"{stem}_{suffix}{ext}"));
            if (Free(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
