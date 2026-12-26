namespace VideoSplitJoiner.Core.Media;

/// <summary>What a cut on a keyframe leaves behind, read from the keyframe's own bytes (<see cref="ICutKeyframeProbe"/>).</summary>
public enum CutKeyframe
{
    /// <summary>Nothing crosses it: an H.264 or HEVC IDR picture, or a group no picture of which is shown before it without the one before.</summary>
    Clean,

    /// <summary>An open group: pictures stored after it can be shown before it and need the group before.</summary>
    Open,

    /// <summary>Only a recovery point (H.264 intra refresh): the pictures after it are not whole until some more have passed.</summary>
    Recovery,
}

/// <summary>The codecs whose keyframes <see cref="ICutKeyframeProbe"/> reads.</summary>
public static class CutKeyframes
{
    private static readonly string[] Read = { "h264", "hevc", "mpeg1video", "mpeg2video", "mpeg4" };

    /// <summary>True for a codec whose keyframe can be read (ffprobe's <c>codec_name</c>).</summary>
    public static bool Reads(string codec) => Read.Contains(codec, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Says from a keyframe's bytes what a cut there costs (T-378, SPEC-001 I86), for what packet times cannot tell: intra refresh, and the
/// containers that hold no time a picture is shown (AVI, ASF, H.264 in MXF). Separate from <see cref="ISeekLandingProbe"/>, so a probe that
/// does not answer leaves the split as it was.
/// </summary>
public interface ICutKeyframeProbe
{
    /// <summary>
    /// What the keyframe of the first video stream at <paramref name="keyframe"/> (a source timestamp, as the keyframe list's) is, for
    /// <paramref name="codec"/> <c>h264</c>, <c>hevc</c>, <c>mpeg1video</c>, <c>mpeg2video</c> or <c>mpeg4</c>; null for another codec or
    /// when it cannot be said; never an error.
    /// </summary>
    Task<CutKeyframe?> GetCutKeyframeAsync(string path, string codec, TimeSpan keyframe, CancellationToken ct = default);
}

/// <summary>
/// The question a Join asks of each clip it puts after another (T-354, SPEC-003 I39): do its first pictures need pictures from before
/// it? <see cref="MediaProbe"/> implements it, and a probe that does not leaves the join saying nothing of it.
/// </summary>
public interface IOpeningKeyframeProbe
{
    /// <summary>
    /// True when the file opens in the middle of a group by the first two packets of its video stream
    /// <paramref name="videoStreamIndex"/>: an open group whose pictures shown before the opening keyframe are stored after it, a
    /// keyframe that is only a recovery point, or a first picture that is no keyframe and is coded from others. False when nothing
    /// of it needs what came before. Null for a codec not in <see cref="CutKeyframes"/>, or when it cannot be said; never an error
    /// but the caller's own cancellation. Reads the start of the file only.
    /// </summary>
    Task<bool?> OpensMidGroupAsync(string path, int videoStreamIndex, string codec, CancellationToken ct = default);
}
