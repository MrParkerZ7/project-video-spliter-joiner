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
    /// The longest gap ffmpeg must allow in a transport or program stream (T-376, T-448): over 10 s, and up to an hour, by the
    /// picture's long steps of the same scan, each from one picture packet's decoding time to the next one's.
    /// <paramref name="withSound"/> for a file with an audio track: then a step counts where the sound does not jump with it
    /// (a picture that stands still, kept with whatever gap the sound has across it), and a jump only where ffmpeg would not
    /// mend the picture's and the sound's gap alike at its own limit: the difference, or both. Where the picture's clock starts
    /// again or jumps over an hour, or a sound track's does or pauses for over an hour, ffmpeg's rule is also followed over
    /// every packet, and a longer step that keeps each track with its picture is taken (T-451). That reads the sound's times
    /// once, and only when there is such a step. Without sound it is the longest step. Zero where ffmpeg's own limit serves,
    /// null when it cannot be said.
    /// </summary>
    Task<TimeSpan?> GetLongestStillAsync(string path, bool withSound, CancellationToken ct = default) => Task.FromResult<TimeSpan?>(null);
}
