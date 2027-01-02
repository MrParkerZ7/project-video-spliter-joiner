using System.Diagnostics;

namespace VideoSplitJoiner.Core.Ffmpeg;

/// <summary>How a cancelled ffmpeg or ffprobe run ends its process: the whole tree is killed, and gone before the cancel is passed on.</summary>
internal static class KilledProcess
{
    /// <summary>How long a cancelled run waits for the killed process to be gone before the cancel is passed on anyway.</summary>
    private static readonly TimeSpan ExitLimit = TimeSpan.FromSeconds(5);

    /// <summary>Kills the process tree; one that has already gone is left as it is. It never throws.</summary>
    public static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Process already gone / access race; nothing to do.
        }
    }

    /// <summary>
    /// Kills the process tree and waits for the process to be gone. The kill returns before that, and until then the process holds its
    /// files open, so a caller that deletes its temp folder as the cancel reaches it would be refused (T-285), and a file whose scan was
    /// stopped would still be read (T-198). Bounded, and it never replaces the cancel with an error of its own.
    /// </summary>
    public static async Task KillAndWaitAsync(Process process)
    {
        Kill(process);

        try
        {
            using var limit = new CancellationTokenSource(ExitLimit);
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch
        {
            // Still running at the limit, or no longer readable: the caller's own cleanup has to cope.
        }
    }
}
