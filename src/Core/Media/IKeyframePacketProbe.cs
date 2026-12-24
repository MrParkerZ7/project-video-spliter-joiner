namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// Which video packet each keyframe of a file is (T-330): what ffmpeg's segment muxer can cut by when the packets have no presentation time.
/// </summary>
public interface IKeyframePacketProbe
{
    /// <summary>
    /// The number of the first video stream's packet at each of <paramref name="keyframes"/> (the times of the keyframe list), counted
    /// from the first keyframe packet, which is where a stream copy starts. Null when the file cannot be read or a time has no keyframe.
    /// </summary>
    Task<IReadOnlyList<int>?> GetKeyframePacketNumbersAsync(string path, IReadOnlyList<TimeSpan> keyframes, CancellationToken ct = default);
}
