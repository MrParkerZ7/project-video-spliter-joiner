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

    /// <summary>
    /// How long a transport stream's picture stands still at most (T-376): the longest step over 10 s, and up to an hour, between two
    /// picture packets' decoding times, from the same scan. <paramref name="withSound"/> for a file with an audio track: a step counts
    /// only when sound runs through it, since a clock that jumps takes the sound with it; that reads the sound's times once, and only
    /// when there is such a step. Zero when the picture never stands still that long, null when it cannot be said.
    /// </summary>
    Task<TimeSpan?> GetLongestStillAsync(string path, bool withSound, CancellationToken ct = default) => Task.FromResult<TimeSpan?>(null);
}
