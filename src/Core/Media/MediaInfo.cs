namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// The probed shape of a media file: its overall duration, container format, and the
/// video/audio streams it holds.
/// </summary>
/// <param name="Duration">Total media duration.</param>
/// <param name="Container">ffprobe <c>format_name</c> (e.g. <c>mov,mp4,m4a,3gp,3g2,mj2</c>).</param>
/// <param name="VideoStreams">All video streams: the pictures first, then the cover pictures, each in container order (T-343).</param>
/// <param name="AudioStreams">All audio streams, in container order.</param>
/// <param name="StartTime">
/// ffprobe <c>format.start_time</c>: the earliest stream's first timestamp, zero when absent or unparsable (T-219).
/// Keyframe times are source timestamps, but ffmpeg's input <c>-ss</c> is an offset from this value, so a lossless
/// cut seeks to <c>max(0, keyframe − StartTime)</c>. About 1.4 s on an MPEG-TS; 0 on an ordinary MP4. It may be
/// negative (an MP4 whose edit list starts before 0).
/// </param>
/// <param name="ExtraStreams">
/// T-224: how many streams the file holds besides real video and audio: subtitle, data (timecode, camera telemetry) and
/// attachment streams, and a video stream that is a cover picture (<c>disposition.attached_pic</c>). They are still listed in
/// <see cref="VideoStreams"/> when they are a cover picture. Zero for a file of picture and sound only, and for a
/// <see cref="MediaInfo"/> built without the count.
/// </param>
/// <param name="UnreadableExtras">
/// T-353: those of the <see cref="ExtraStreams"/> ffprobe knows no codec for (a camera's <c>tmcd</c> timecode, an iPhone's
/// <c>mebx</c> metadata). The concat demuxer calls such a track unknown, and ffmpeg will not map it. Null or empty for none.
/// </param>
/// <param name="OtherTracks">
/// T-343: those of the <see cref="ExtraStreams"/> that are not cover pictures (subtitle, data and attachment streams), in container
/// order. A join reads their places (SPEC-003 I35, I36, I37). Null or empty for none.
/// </param>
/// <param name="LengthFromPackets">
/// T-380: the file is an AVI that was never finished, so <see cref="Duration"/> was read from its packets and what its header states
/// is not to be used (SPEC-004 I69).
/// </param>
public sealed record MediaInfo(
    TimeSpan Duration,
    string Container,
    IReadOnlyList<StreamInfo> VideoStreams,
    IReadOnlyList<StreamInfo> AudioStreams,
    TimeSpan StartTime = default,
    int ExtraStreams = 0,
    IReadOnlyList<StreamInfo>? UnreadableExtras = null,
    IReadOnlyList<StreamInfo>? OtherTracks = null,
    bool LengthFromPackets = false)
{
    /// <summary>True when the file has at least one video stream.</summary>
    public bool HasVideo => VideoStreams.Count > 0;

    /// <summary>True when the file has at least one audio stream.</summary>
    public bool HasAudio => AudioStreams.Count > 0;

    /// <summary>A sound ffmpeg knows no codec for, such as an iPhone's Spatial Audio, <c>apac</c> (T-406).</summary>
    internal static bool IsUnreadSound(StreamInfo sound) => sound.CodecName == "unknown";

    /// <summary>
    /// T-406, T-441: the positions of the sounds of no known codec, where the file also has a sound ffmpeg can read: a join (of
    /// clip 1) leaves them out, and so does a split into a part that cannot take them. None for a file with no other sound, which
    /// is not written without its sound.
    /// </summary>
    internal IReadOnlyList<int> UnreadSoundsBesideReadable =>
        AudioStreams.All(IsUnreadSound) ? Array.Empty<int>() : AudioStreams.Where(IsUnreadSound).Select(a => a.Index).ToList();

    /// <summary>
    /// Where the picture (the first of <see cref="VideoStreams"/>) stands among the video streams as the file stores them: the N of
    /// ffmpeg's <c>v:N</c>, which counts the cover pictures. 0 unless a cover is stored ahead of the picture (T-343).
    /// </summary>
    public int PictureOrdinal => VideoStreams.Count == 0 ? 0 : VideoStreams.Count(v => v.Index < VideoStreams[0].Index);

    /// <summary>True when the first video stream the file stores is a cover picture: ffmpeg's <c>frame=</c> count of a copy is its own.</summary>
    public bool FirstStoredVideoIsCover => VideoStreams.Count > 0 && VideoStreams.MinBy(v => v.Index)!.IsCoverPicture;

    /// <summary>
    /// The source timestamp this file's time is counted from (T-302): the <see cref="StartTime"/> of an MPEG transport or program
    /// stream, zero for every other file. See <see cref="TimelineStartOf"/>.
    /// </summary>
    public TimeSpan TimelineStart => TimelineStartOf(Container, StartTime);

    /// <summary>
    /// T-302: the source timestamp a file's time is counted from, the one definition the preview, the screens and the split plan
    /// share. A transport or program stream (<c>mpegts</c>: .ts, .m2ts, .mts; <c>mpeg</c>: .mpg, .vob) starts late, about 1.4 s,
    /// while its <see cref="Duration"/> is a length, so its source timestamps run from <c>start_time</c> to
    /// <c>start_time + Duration</c> and the screens count from <c>start_time</c>. Every other container is left on its own
    /// timestamps: Matroska's header duration is already the END time, and an MP4 starts at zero. Never negative.
    /// </summary>
    public static TimeSpan TimelineStartOf(string? container, TimeSpan startTime) =>
        container is "mpegts" or "mpeg" && startTime > TimeSpan.Zero ? startTime : TimeSpan.Zero;

    /// <summary>
    /// A source time (a keyframe's pts, the base of the probe's keyframe list) as an ffmpeg input <c>-ss</c> offset (T-196, SPEC-004
    /// I47): <c>max(0, sourceTime - StartTime)</c>. ffmpeg counts <c>-ss</c> from the format <c>start_time</c>, so on an MPEG-TS
    /// (about 1.4 s) a grab at the keyframe's own time lands that much late. The same conversion the lossless per-segment cut makes
    /// (T-219). Zero for a time below the start.
    /// </summary>
    public TimeSpan ToSeekOffset(TimeSpan sourceTime)
    {
        var offset = sourceTime - StartTime;
        return offset > TimeSpan.Zero ? offset : TimeSpan.Zero;
    }
}
