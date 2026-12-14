using System;
using System.Threading;
using System.Threading.Tasks;

namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// Where a file's first keyframe interval ends (T-305). The preview needs it for a transport or program stream, whose first
/// interval its player cannot seek into by itself.
/// </summary>
public interface IHeadKeyframeProbe
{
    /// <summary>
    /// The presentation time (a source timestamp) of the picture's second keyframe, <see cref="TimeSpan.MaxValue"/> when the
    /// first 30 seconds hold only one, and null when it cannot be said (no file, ffprobe failed, no keyframe); never an error.
    /// Reads the start of the file only.
    /// </summary>
    Task<TimeSpan?> GetSecondKeyframeAsync(string path, CancellationToken ct = default);
}
