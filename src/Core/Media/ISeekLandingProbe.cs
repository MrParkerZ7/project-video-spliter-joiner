namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// Where an input seek aimed at a time really lands (T-237, SPEC-001 I75). ffmpeg's <c>-ss</c> before <c>-i</c> and the concat
/// demuxer's <c>inpoint</c> both seek with <c>avformat_seek_file(…, aim, aim)</c>, which lands on the last keyframe whose INDEX time
/// is not after the aim. The index time is the file's own decoding time, not the presentation time the keyframe list holds, and in
/// an MP4 or QuickTime file with B-frames and irregular frame times the two can differ by anything from nothing to the whole of a
/// quiet stretch, so an aim at a keyframe's presentation time can land on the keyframe before it, and no rule on times alone says
/// when. ffprobe's <c>-read_intervals</c> makes the same call, so asking it is asking the demuxer (the two agreed on 72 of 72 aims
/// across a variable-frame-rate file with idle stretches).
/// </summary>
public interface ISeekLandingProbe
{
    /// <summary>
    /// The presentation time of the keyframe a seek aimed at <paramref name="aim"/> (a source timestamp, as the keyframe list's) lands
    /// on: the first video packet read after the seek. Null when it cannot be said (no file, ffprobe failed, no packet, a packet that is
    /// not a keyframe); never an error.
    /// </summary>
    Task<TimeSpan?> GetSeekLandingAsync(string path, TimeSpan aim, CancellationToken ct = default);

    /// <summary>
    /// The decoding-time bound of an end-only Exact cut from <paramref name="keyframe"/> to <paramref name="end"/> (T-280, SPEC-001 I71 /
    /// I75): the video packets are kept, in decoding order from the keyframe, up to the STOP, the first packet whose decoding time is at
    /// or past <paramref name="end"/> or that is a keyframe shown at or after it, and every packet from the stop on is dropped.
    /// <paramref name="lastKeyframe"/> is the last keyframe of the list shown before <paramref name="end"/>: no stop comes before it (every
    /// packet before it decodes before it, and it is shown before the end), and the keyframe after it is shown at or after the end, so the
    /// stop is found by reading one GOP from it, whatever the cut's length.
    /// <para>The answer's <see cref="EndTrimBound.DropFrom"/> is the decoding time, counted from the keyframe's, from which the video is
    /// dropped: midway between the last kept packet's decoding time and the stop's. Null DropFrom: the file ends before any stop, and
    /// nothing is dropped.</para>
    /// <para>Null when it cannot be said: no file, ffprobe failed, no packet, a first packet of the seek to <paramref name="keyframe"/>
    /// that is not a keyframe at that time, a first packet of the read from <paramref name="lastKeyframe"/> that is not a keyframe between
    /// <paramref name="keyframe"/> and <paramref name="lastKeyframe"/>, a packet with no time, decoding times that do not rise by more
    /// than 2 µs at the stop, or more than 16,384 packets read without reaching it; never an error. Times are source timestamps, as the
    /// keyframe list's.</para>
    /// </summary>
    Task<EndTrimBound?> GetEndTrimBoundAsync(
        string path, TimeSpan keyframe, TimeSpan lastKeyframe, TimeSpan end, CancellationToken ct = default);

    /// <summary>
    /// What a lossless part needs to know about the keyframe it starts or ends on (T-371, SPEC-001 I82): its <b>lag</b>, the time it is
    /// shown less the time it is decoded, and whether it has <b>leading pictures</b>, packets stored after it and shown before it (an open
    /// GOP). Read from where a seek to the keyframe lands (from earlier when that is later than the keyframe) to the packet that is the
    /// keyframe, then on to the first packet shown after it. A read that ends at the end of the file is an answer. Null when it cannot be
    /// said: no file, ffprobe failed, a packet with no time, the keyframe not met within 16,384 packets; never an error. A Matroska file's
    /// <c>Lag</c> is not to be used: ffprobe gives no decoding time after a seek there.
    /// </summary>
    Task<KeyframeEdge?> GetKeyframeEdgeAsync(string path, TimeSpan keyframe, CancellationToken ct = default);

    /// <summary>
    /// The <b>lag</b> of the keyframe at <paramref name="keyframe"/> (the time it is shown less the time it is decoded) in a file that
    /// stores no decoding time, a Matroska or WebM file, whose keyframe list was read from its Cues (T-369): read from an earlier
    /// keyframe, far enough back that ffmpeg has worked the decoding time out as a read from the file's start does. Null when it cannot
    /// be said: no file, ffprobe failed, not a keyframe of the list, or no decoding time there; never an error.
    /// </summary>
    Task<TimeSpan?> GetKeyframeLagAsync(string path, TimeSpan keyframe, CancellationToken ct = default) => Task.FromResult<TimeSpan?>(null);

    /// <summary>
    /// Whether the first packet read after a seek aimed at <paramref name="aim"/>, of EVERY sound track (T-377), is shown at or before
    /// <paramref name="time"/> (T-371): a Matroska file can store its sound far from its picture, one track further than another. True also
    /// for a track that starts later (that packet is its first in the file) or that has none within 3,000 packets; null when it cannot be
    /// said; never an error.
    /// </summary>
    Task<bool?> SoundReachesBackAsync(string path, TimeSpan aim, TimeSpan time, CancellationToken ct = default);
}

/// <summary>The answer of <see cref="ISeekLandingProbe.GetKeyframeEdgeAsync"/> (T-371).</summary>
public sealed record KeyframeEdge(TimeSpan Lag, bool HasLeadingPictures);

/// <summary>
/// The answer of <see cref="ISeekLandingProbe.GetEndTrimBoundAsync"/> (T-280): the decoding time, counted from the cut's keyframe, from
/// which the video of an end-only Exact cut is dropped; null when the file ends before any packet that must be dropped.
/// </summary>
/// <param name="DropFrom">The latch of <c>noise=drop=gte((dts-startdts)*tb\,X)</c>, or null for no bound at all.</param>
public sealed record EndTrimBound(TimeSpan? DropFrom);
