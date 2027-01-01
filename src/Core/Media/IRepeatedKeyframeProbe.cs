namespace VideoSplitJoiner.Core.Media;

/// <summary>The keyframe a clip opens on where the clip before it ends with that same picture (T-393).</summary>
/// <param name="Position">The byte position of the packet in the clip that opens on it.</param>
/// <param name="TimeBefore">The source timestamp of the picture in the clip before.</param>
/// <param name="Time">The source timestamp of the picture in the clip that opens on it.</param>
public sealed record RepeatedKeyframe(long Position, TimeSpan TimeBefore, TimeSpan Time);

/// <summary>
/// The question a Join asks of each joint (T-393, SPEC-003 I41): does the next clip open with the picture the one before ends with?
/// An open-GOP video split into parts keeps the keyframe at a cut in both: at the end of one, ahead of the pictures shown before it
/// that need it, and at the start of the next. <see cref="MediaProbe"/> implements it, and a probe that does not leaves the join as
/// it was.
/// </summary>
public interface IRepeatedKeyframeProbe
{
    /// <summary>
    /// The keyframe <paramref name="path"/> opens on, when the last keyframe of <paramref name="before"/> holds the same bytes, only
    /// pictures shown before it are stored after it there, and <paramref name="path"/> holds none shown before its own. Null in every
    /// other case and when it cannot be said; never an error but the caller's own cancellation. <paramref name="beforeStream"/> and
    /// <paramref name="stream"/> are the picture's stream index in each file, <paramref name="beforeEnd"/> the source timestamp
    /// <paramref name="before"/> ends at. Reads the start of one file and the last group of the other.
    /// </summary>
    Task<RepeatedKeyframe?> FindRepeatedKeyframeAsync(
        string before, int beforeStream, TimeSpan beforeEnd, string path, int stream, CancellationToken ct = default);

    /// <summary>
    /// The source timestamp of the first keyframe of the picture at <paramref name="stream"/>: where a join of <paramref name="path"/>
    /// first counts its picture's times from, since a copy leaves out the pictures ahead of it (where the join has them copied,
    /// T-414, it counts from the first picture and does not ask). Null when it cannot be said; never an error but the caller's own
    /// cancellation.
    /// </summary>
    Task<TimeSpan?> FirstKeyframeTimeAsync(string path, int stream, CancellationToken ct = default);
}
