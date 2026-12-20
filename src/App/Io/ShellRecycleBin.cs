using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace VideoSplitJoiner.App.Io;

/// <summary>
/// Sends a file to the Windows Recycle Bin <b>without ever showing a dialog</b> (T-155), and <b>never deletes it
/// for good</b> (T-292): where Windows could not keep the file, it stays where it is.
///
/// <para><b>Why not the framework helper.</b> <c>Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile</c>
/// takes a <c>UIOption</c> with exactly two values — <c>AllDialogs</c> and <c>OnlyErrorDialogs</c>. There
/// is no "no dialogs". The quieter one still puts a shell error dialog on screen whenever a file is
/// locked, which is what made "Delete originals" interrupt the user on <i>every</i> run. It cannot be
/// configured away, so the API had to go.</para>
///
/// <para><b>Why not <c>SHFileOperation</c>.</b> It replaced the helper, and silently destroys what it cannot
/// recycle: a file on a network share was gone for good while the screen said it was in the bin. The delete now
/// goes through <see cref="ShellFileOperation"/>, which lets the shell say first, after
/// <see cref="RecycleBinLimits"/> has weighed the file against the drive's bin.</para>
/// </summary>
internal static class ShellRecycleBin
{
    private const uint FOF_SILENT = 0x0004;            // no progress UI
    private const uint FOF_NOCONFIRMATION = 0x0010;    // no "are you sure"
    private const uint FOF_ALLOWUNDO = 0x0040;         // THIS is what makes it recycle rather than delete
    private const uint FOF_NOERRORUI = 0x0400;         // no error dialog — the point of the exercise
    private const uint FOF_NOCONFIRMMKDIR = 0x0200;
    private const uint FOFX_RECYCLEONDELETE = 0x00080000;
    private const uint FOFX_EARLYFAILURE = 0x00100000;

    private const uint RecycleFlags =
        FOF_ALLOWUNDO | FOF_SILENT | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_NOCONFIRMMKDIR
        | FOFX_RECYCLEONDELETE | FOFX_EARLYFAILURE;

    /// <summary>
    /// Try to bin <paramref name="path"/>. Returns true when the file is genuinely gone afterwards, and false,
    /// with the file untouched, when the bin cannot take it (<see cref="WhyNotRecyclable"/>).
    ///
    /// <para>Verified rather than assumed: the shell can report success in cases where the
    /// file survives, and the caller's summary claims a count to the user — so the check is "is it
    /// actually gone", the same discipline the delete-originals sweep already applies.</para>
    ///
    /// <para><paramref name="attempts"/> covers the common case of a handle that is about to close: a
    /// frame grab or probe finishing a moment after the batch did. Bounded and short — a long wait would
    /// turn a responsive app into a hung one, and a file held for a full second is held by something that
    /// is not about to let go.</para>
    /// </summary>
    public static bool TryRecycle(string path, int attempts = 3, int delayMs = 120) =>
        TryRecycle(path, out _, attempts, delayMs);

    /// <summary>
    /// <see cref="TryRecycle(string, int, int)"/>, saying whether this call put the file into the bin (T-293). The
    /// two differ for a file that is gone some other way: already missing, or moved away while the delete ran.
    /// </summary>
    /// <param name="limits">Why a file must be left where it is, or null; <see cref="RecycleBinLimits.WhyNot(string)"/>
    /// when not given.</param>
    /// <param name="recycledAs">Told where in the bin the file now is (<see cref="ShellFileOperation.Delete"/>).</param>
    public static bool TryRecycle(
        string path, out bool binned, int attempts = 3, int delayMs = 120, Func<string, string?>? limits = null,
        Action<string?>? recycledAs = null)
    {
        binned = false;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        for (var attempt = 0; attempt < Math.Max(1, attempts); attempt++)
        {
            if (!File.Exists(path))
            {
                // Already gone (possibly by our own earlier attempt) — that is the desired end state.
                return true;
            }

            if (LimitOn(path, limits) is not null)
            {
                return false;   // Windows would destroy it, or an earlier original, and no retry changes that
            }

            var answer = RecycleOnce(path, recycledAs);
            binned = answer == ShellDeleteAnswer.Recycled;
            if (!File.Exists(path))
            {
                return true;
            }

            if (answer == ShellDeleteAnswer.WouldDestroy)
            {
                return false;
            }

            if (attempt < attempts - 1)
            {
                Thread.Sleep(delayMs);
            }
        }

        return !File.Exists(path);
    }

    /// <summary>
    /// Why this file would be left where it is rather than binned, in words for the user, or null when the bin can
    /// take it (T-292). Deletes nothing.
    /// </summary>
    public static string? WhyNotRecyclable(string path, Func<string, string?>? limits = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            if (LimitOn(path, limits) is { } limit)
            {
                return limit;
            }

            var answer = ShellFileOperation.Delete(Path.GetFullPath(path), RecycleFlags, askOnly: true);
            return answer == ShellDeleteAnswer.WouldDestroy ? RecycleBinLimits.NoBinThere : null;
        }
        catch (Exception)
        {
            return null;   // a diagnostic must never break the message it feeds
        }
    }

    private static string? LimitOn(string path, Func<string, string?>? limits) =>
        limits is null ? RecycleBinLimits.WhyNot(path) : limits(path);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    private const uint SHERB_NOCONFIRMATION = 0x0001;
    private const uint SHERB_NOPROGRESSUI = 0x0002;
    private const uint SHERB_NOSOUND = 0x0004;

    /// <summary>
    /// Empty the Recycle Bin, silently (T-156).
    ///
    /// <para><b>This is not scoped to our files.</b> <c>SHEmptyRecycleBin</c> empties the bin for every
    /// drive, including things this app never touched — a document the user binned yesterday goes with
    /// it. That is stated in the confirmation the caller shows, because someone reaching for "free up
    /// space" is not necessarily expecting to lose unrelated files. It runs only when the user has ticked
    /// a box that says so and answered a dialog that says so again.</para>
    ///
    /// <para>Best-effort: the originals are already binned and the batch already succeeded, so failing to
    /// free the space must never turn a successful run into a failed one.</para>
    /// </summary>
    public static bool EmptyBin()
    {
        try
        {
            var flags = SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND;
            return SHEmptyRecycleBinW(IntPtr.Zero, null, flags) == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static ShellDeleteAnswer RecycleOnce(string path, Action<string?>? recycledAs)
    {
        try
        {
            return ShellFileOperation.Delete(Path.GetFullPath(path), RecycleFlags, askOnly: false, recycledAs);
        }
        catch (Exception)
        {
            // A shell failure must not fail the run — the caller reports the file as still in use.
            return ShellDeleteAnswer.NotAsked;
        }
    }
}
