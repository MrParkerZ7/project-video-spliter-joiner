using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// One keyframe of the picture by both of its times, each a source timestamp (T-311): when it is shown, and when it is
/// decoded. A transport or program stream is searched by the decoding time.
/// </summary>
public readonly record struct KeyframeSeekPoint(TimeSpan Presentation, TimeSpan Decoding);

/// <summary>
/// Where a file's keyframes are, for a transport or program stream, which the preview's player cannot seek by itself: where
/// the first interval ends (T-305), and for a decoder that needs a keyframe to start from, every one of them (T-311).
/// </summary>
public interface IHeadKeyframeProbe
{
    /// <summary>
    /// The presentation time (a source timestamp) of the picture's second keyframe, <see cref="TimeSpan.MaxValue"/> when the
    /// first 30 seconds hold only one, and null when it cannot be said (no file, ffprobe failed, no keyframe); never an error.
    /// Reads the start of the file only.
    /// </summary>
    Task<TimeSpan?> GetSecondKeyframeAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Every keyframe of the picture in presentation order, from the one whole-file scan of
    /// <see cref="IMediaProbe.GetKeyframesAsync"/> (joined or already done, never a second one). Null when it cannot be
    /// said: no file, ffprobe failed, or the scan did not read the packets; never an error but the caller's own cancellation.
    /// </summary>
    Task<IReadOnlyList<KeyframeSeekPoint>?> GetKeyframeSeekPointsAsync(string path, CancellationToken ct = default);
}
