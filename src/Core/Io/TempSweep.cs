using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace VideoSplitJoiner.Core.Io;

/// <summary>
/// Removes a run's temp file or folder, waiting out a program that holds it for a moment (T-285, T-295): a killed
/// ffmpeg that has not finished exiting, or a scanner reading what was just written. Best-effort: it never throws.
/// </summary>
internal static class TempSweep
{
    /// <summary>The waits between the tries, about 1.3 s in all.</summary>
    internal static readonly IReadOnlyList<TimeSpan> Backoff =
        new[] { 20, 40, 80, 160, 320, 640 }.Select(ms => TimeSpan.FromMilliseconds(ms)).ToArray();

    /// <summary>
    /// Delete <paramref name="path"/>, a file or a folder with its content; a path that is not there is done. It is left
    /// where it is when it is still held after the last wait.
    /// </summary>
    /// <param name="path">The temp file or folder of this run.</param>
    /// <param name="delay">How to wait between tries; a test replaces it to release its hold with no clock involved.</param>
    internal static async Task DeleteAsync(string path, Func<TimeSpan, Task> delay)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
                else if (File.Exists(path))
                {
                    File.Delete(path);
                }

                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < Backoff.Count)
            {
                await delay(Backoff[attempt]).ConfigureAwait(false);
            }
            catch
            {
                // A stray temp file must never fail a run that succeeded, nor hide why one failed.
                return;
            }
        }
    }
}
