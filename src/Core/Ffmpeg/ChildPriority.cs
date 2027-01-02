using System.ComponentModel;
using System.Diagnostics;

namespace VideoSplitJoiner.Core.Ffmpeg;

/// <summary>
/// T-205: the processor priority of an ffmpeg/ffprobe child. A best-effort run (<see cref="FfmpegArgs.IsBestEffort"/>) is put
/// below normal, so the export and the app's own window come first. This is processor time only: Windows gives a below-normal
/// process the same disk priority, so a run that must leave the disk alone is held back, not merely lowered.
/// </summary>
internal static class ChildPriority
{
    /// <summary>Lower <paramref name="process"/> when <paramref name="args"/> ask for it. Never throws: the process may already have ended.</summary>
    public static void Apply(Process process, FfmpegArgs args)
    {
        if (!args.IsBestEffort)
        {
            return;
        }

        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Ended already, or not ours to change: it runs as it was started.
        }
    }
}
