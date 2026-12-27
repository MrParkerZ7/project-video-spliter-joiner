namespace VideoSplitJoiner.Core.Media;

/// <summary>Where a stream copy of a clip's picture ends, and where it has to be cut off (T-394).</summary>
/// <param name="PicturesEnd">When the last picture the copy keeps ends, a source time.</param>
/// <param name="CutAt">
/// The decoding time a copy stops reading the file at, so that what its edit list hides at the end is not copied. Null for a file
/// that hides no picture at its end, and for one that cannot be ended.
/// </param>
/// <param name="Dropped">
/// Hidden pictures read before <paramref name="CutAt"/>, each to be left out: the file keeps shown sound behind them, so the copy
/// cannot stop ahead of them.
/// </param>
public sealed record ClipEnd(TimeSpan PicturesEnd, TimeSpan? CutAt, IReadOnlyList<HiddenPicture> Dropped);

/// <summary>One packet of a picture that is not shown: its byte position in the file and its source time.</summary>
public readonly record struct HiddenPicture(long Position, TimeSpan Time);

/// <summary>
/// The question a Join asks of a clip's end (T-394), kept apart from <see cref="IMediaProbe"/> like the other packet questions:
/// <see cref="MediaProbe"/> implements it, and a probe that does not leaves the join list as it was.
/// </summary>
public interface IClipEndProbe
{
    /// <summary>
    /// Where the copy of <paramref name="path"/> ends, the picture being its stream <paramref name="videoStreamIndex"/> and
    /// <paramref name="end"/> the source time the file says it ends at (format start plus duration). Null when it cannot be said (no
    /// file, ffprobe failed, no picture); never an error but the caller's own cancellation. Reads the end of the file only, or all of
    /// it where the picture ends well before the file does.
    /// </summary>
    Task<ClipEnd?> GetClipEndAsync(string path, int videoStreamIndex, TimeSpan end, CancellationToken ct = default);
}
