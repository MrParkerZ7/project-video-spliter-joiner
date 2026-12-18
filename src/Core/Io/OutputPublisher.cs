using System;
using System.IO;
using System.Threading.Tasks;

namespace VideoSplitJoiner.Core.Io;

/// <summary>
/// Puts a whole output, written under a working name, under its own name: Bulk Cut's new outputs (T-298) and a joined
/// file (T-304).
/// </summary>
internal static class OutputPublisher
{
    /// <summary>
    /// A working name in <paramref name="target"/>'s folder: <c>.vsj-new-&lt;8 hex&gt;&lt;ext&gt;</c>, so taking the name is
    /// one rename and the container stays the extension's. It does not grow with the target's name, so a name near the
    /// file system's limit still works.
    /// </summary>
    internal static string StagePathFor(string target) =>
        Path.Combine(
            Path.GetDirectoryName(target) ?? string.Empty,
            ".vsj-new-" + Guid.NewGuid().ToString("N")[..8] + Path.GetExtension(target));

    /// <summary>
    /// Move the whole file at <paramref name="staged"/> to the name <paramref name="choose"/> gives, and return that name.
    /// <para>An output it replaces steps aside under a working name and is deleted only once the new one is in place, so a
    /// refused rename loses neither. A rename onto the old file is not used: Windows refuses it while another program has
    /// that file open, even one that lets the file be deleted. A refusal is waited out; one that lasts removes the staged
    /// file and throws an <see cref="IOException"/> that names anything left behind. <c>Warning</c> names an earlier
    /// output that could not be deleted.</para>
    /// </summary>
    /// <param name="staged">The whole new file, under its working name.</param>
    /// <param name="asked">The name asked for: the one an error speaks of, and the one a stepped-aside file returns to.</param>
    /// <param name="what">How an error calls the staged file, such as "The cut".</param>
    /// <param name="choose">
    /// The name to take now, and whether a file there is replaced. Asked on every try, since the answer can change while a
    /// refusal is waited out.
    /// </param>
    /// <param name="rename">A plain move that never writes over a file; a test refuses one here.</param>
    /// <param name="delay">How to wait between tries; a test replaces it to release its hold with no clock involved.</param>
    internal static async Task<(string Name, string? Warning)> PublishAsync(
        string staged,
        string asked,
        string what,
        Func<(string Target, bool Replace)> choose,
        Action<string, string> rename,
        Func<TimeSpan, Task> delay)
    {
        // The earlier output while it is stepped aside; null once it is back under its name, or deleted.
        string? aside = null;

        // Back where it was, unless that is refused too: then it stays aside and the next try begins here.
        void PutBack()
        {
            try
            {
                rename(aside!, asked);
                aside = null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Tried again before the next try, and named in the error when none succeeds.
            }
        }

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (aside is not null)
                {
                    rename(aside, asked);
                    aside = null;
                }

                var (target, replace) = choose();
                if (replace && File.Exists(target))
                {
                    // A read-only output is left as it is, as a delete would leave it; a rename would not.
                    if (File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly))
                    {
                        throw new UnauthorizedAccessException($"Access to the path '{target}' is denied.");
                    }

                    var moved = StagePathFor(target);
                    rename(target, moved);
                    aside = moved;
                }

                rename(staged, target);

                var warning = aside is not null && !await TryDeleteSoonAsync(aside, delay).ConfigureAwait(false)
                    ? $"The earlier output could not be deleted and is at '{aside}'."
                    : null;

                return (target, warning);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (aside is not null)
                {
                    PutBack();
                }

                if (attempt < TempSweep.Backoff.Count)
                {
                    await delay(TempSweep.Backoff[attempt]).ConfigureAwait(false);
                    continue;
                }

                TryDelete(staged);
                var left = File.Exists(staged) ? $" {what} could not be removed and is at '{staged}'." : string.Empty;
                var old = aside is null ? string.Empty : $" The earlier output is at '{aside}'.";
                throw new IOException($"Could not write '{asked}': {ex.Message}{old}{left}", ex);
            }
        }
    }

    /// <summary>
    /// Delete <paramref name="path"/>, waiting out a program that holds it for a moment. False when it is still there. The
    /// name is looked for after each try: on a network share or a FAT drive a delete that succeeds leaves the name until
    /// the last handle closes.
    /// </summary>
    private static async Task<bool> TryDeleteSoonAsync(string path, Func<TimeSpan, Task> delay)
    {
        for (var attempt = 0; ; attempt++)
        {
            TryDelete(path);
            if (!File.Exists(path))
            {
                return true;
            }

            if (attempt == TempSweep.Backoff.Count)
            {
                return false;
            }

            await delay(TempSweep.Backoff[attempt]).ConfigureAwait(false);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // A file that stays is named: in the error, or in the warning.
        }
    }
}
