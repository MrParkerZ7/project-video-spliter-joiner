namespace VideoSplitJoiner.Core.Io;

/// <summary>
/// Decides what happens to the BACKUP of an original file after it has been successfully replaced
/// (T-122, epic G-041). Abstracted — like <see cref="IDiskSpaceProbe"/> — so the destructive step is
/// deterministically unit-testable, and so the platform-specific "send to Recycle Bin" implementation
/// can live in the Windows app layer while Core stays UI- and OS-free.
///
/// <para>The engine only ever calls this AFTER a verified-complete output has atomically taken the
/// original's place, so a failed or cancelled run never reaches it.</para>
/// </summary>
public interface IOriginalDisposer
{
    /// <summary>
    /// Dispose of <paramref name="backupPath"/> — the pre-replacement copy of the user's original file.
    /// Implementations should be best-effort: a failure here means a stray backup file, which must never
    /// fail the run (the user's trimmed output is already safely in place).
    /// </summary>
    void DisposeOriginalBackup(string backupPath);

    /// <summary>
    /// Why this disposer leaves the file at <paramref name="path"/> where it is, in a few words for the user
    /// (T-292: "larger than the drive's Recycle Bin"). Null when it has no reason of its own: a file still there is
    /// then taken to be in use. Asking changes nothing.
    /// </summary>
    string? WhyItStays(string path) => null;

    /// <summary>
    /// Set while the caller will empty the Recycle Bin right after these disposals, on the owner's tick (T-297): a
    /// disposer that leaves a file only for lack of room there need not. A disposer with no bin ignores it.
    /// </summary>
    bool BinIsEmptiedNext { set { } }

    /// <summary>
    /// <see cref="DisposeOriginalBackup"/>, saying whether THIS call put the file into the Recycle Bin (T-293): the
    /// proof a caller needs before it empties the bin, which is not this app's own. A file that is merely gone may
    /// have been moved away by someone else, so the default, which has no proof, answers false: only a disposer
    /// that can show the file went into the bin says true.
    /// </summary>
    bool DisposeAndConfirmBinned(string path)
    {
        DisposeOriginalBackup(path);
        return false;
    }
}

/// <summary>
/// Keeps the backup on disk. The safest possible behaviour and the default for Core-only/headless use —
/// nothing is ever destroyed, at the cost of leaving a <c>.vsj-original</c> file beside the output.
/// </summary>
public sealed class KeepOriginalBackupDisposer : IOriginalDisposer
{
    public void DisposeOriginalBackup(string backupPath)
    {
        // Intentionally nothing — the backup is retained for the user.
    }
}

/// <summary>
/// Permanently deletes the backup. Use only where an undo path is genuinely unwanted; the app wires the
/// Recycle-Bin implementation instead so a replaced original stays recoverable.
/// </summary>
public sealed class DeleteOriginalBackupDisposer : IOriginalDisposer
{
    public void DisposeOriginalBackup(string backupPath)
    {
        try
        {
            if (File.Exists(backupPath))
            {
                File.Delete(backupPath);
            }
        }
        catch
        {
            // Best-effort: a stray backup must never fail an otherwise-successful run.
        }
    }
}
