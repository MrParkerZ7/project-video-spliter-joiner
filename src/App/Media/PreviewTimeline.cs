using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using VideoSplitJoiner.Core.Media;

namespace VideoSplitJoiner.App.Media;

/// <summary>One stream of an opened file, as far as <see cref="PreviewTimeline"/> needs it (no FFME types).</summary>
/// <param name="Kind">The codec type name: <c>video</c>, <c>audio</c>, <c>subtitle</c>, <c>data</c>.</param>
/// <param name="Start">The stream's first timestamp, negative when the file gives none.</param>
/// <param name="Duration">The stream's length, negative when the file gives none (Matroska).</param>
/// <param name="Disposition">FFmpeg's disposition flags.</param>
/// <param name="Fps">Frames a second of a picture stream, 0 when the file gives none.</param>
/// <param name="Tags">The stream's metadata.</param>
public sealed record PreviewStream(
    string Kind,
    TimeSpan Start,
    TimeSpan Duration,
    int Disposition,
    double Fps,
    IReadOnlyDictionary<string, string>? Tags);

/// <summary>
/// T-284 — the preview's time axis, kept WPF-free so <see cref="FfmeMediaPlayer"/>'s decisions can be pinned headlessly.
///
/// <para>FFME 7.0.361-beta.1 gives a file's <b>picture</b> length as its natural duration, and it can neither seek nor
/// play past the last picture frame (it takes the picture as its main stream whenever there is one). A screen recording
/// or a camera clip can carry sound well past that frame. For such a file the timeline is the container's length, and a
/// seek past the picture parks the element on the picture's end (the last frame stays on screen) while the position
/// reported is the one asked for.</para>
///
/// <para>T-302: FFME's positions are source timestamps, which on a transport or program stream start late (about 1.4 s) while
/// its length does not. Every time this class gives or takes is counted from the start of the file
/// (<see cref="MediaInfo.TimelineStartOf"/>); only <see cref="Seek"/>'s result and <see cref="Position"/>'s argument are the
/// element's own timestamps. Every other file is left exactly as FFME reads it.</para>
/// </summary>
public sealed class PreviewTimeline
{
    // Sound that ends this little after the picture is encoder padding, not a tail anyone can hear or aim at.
    private static readonly TimeSpan TailThreshold = TimeSpan.FromMilliseconds(100);

    // On a late-starting file that stays on its own timestamps (an MP4 or MKV with an offset), a container length is on another axis.
    private static readonly TimeSpan LatestContainerStart = TimeSpan.FromMilliseconds(100);

    // A still grab asked for too close to the picture's end finds no frame: this far back, and a frame and a half of it.
    private static readonly TimeSpan GrabGuard = TimeSpan.FromMilliseconds(100);

    // A tag past this is damage, and adding a stream's start to it could overflow.
    private static readonly TimeSpan LongestTag = TimeSpan.FromDays(365);

    // The dispositions FFME reads as a still picture (cover art), where it already takes the sound as its main stream.
    private const int StillPictureDispositions = 0x400 | 0x800 | 0x100000;

    // T-325: how far a frame's end may be from the picture's and still be it: Matroska counts in whole milliseconds.
    private static readonly TimeSpan SameEnd = TimeSpan.FromMilliseconds(2);

    // T-325: a frame ends where the next one starts, give or take a millisecond.
    private static readonly TimeSpan FrameEdge = TimeSpan.FromMilliseconds(1);

    private TimeSpan? _held;

    // T-310: one picture frame.
    private TimeSpan _frame;

    // T-312: where the picture ends, for the second ask for its last frame and T-325's step. Null with no picture.
    private TimeSpan? _endOfPicture;

    // T-302: what is taken off the element's timestamps (zero for every file but a transport or program stream).
    private TimeSpan _start;

    /// <summary>The timeline's length, or null while unknown.</summary>
    public TimeSpan? Duration { get; private set; }

    /// <summary>Where the picture ends, only for a file whose sound runs past it; null for every other file.</summary>
    public TimeSpan? PictureEnd { get; private set; }

    /// <summary>A time at which a still grab finds the picture's last frame; null whenever <see cref="PictureEnd"/> is.</summary>
    public TimeSpan? LastFrameAt { get; private set; }

    /// <summary>True while the playhead is held past the picture.</summary>
    public bool IsPastPicture => _held is not null;

    /// <summary>
    /// T-310/T-312 — after a <see cref="Seek"/> into the picture's last frame or past it, a time half a frame before the
    /// picture's end, in the element's own timestamps: where to ask a second time, since FFME ends a seek before the decoder has
    /// given up that frame. Null after every other seek and with no picture.
    /// </summary>
    public TimeSpan? LastFrameSeek { get; private set; }

    /// <summary>
    /// Take the newly opened file's figures. <paramref name="writer"/> is the container's <c>encoder</c> tag,
    /// <paramref name="container"/> its format name (<c>mpegts</c>). <paramref name="readLength"/> (T-380) is the length read from the
    /// packets of a file whose header cannot state it: it is the timeline's, and none of the header's lengths is used.
    /// </summary>
    public void Open(
        TimeSpan? naturalDuration,
        TimeSpan containerStart,
        TimeSpan containerDuration,
        IEnumerable<PreviewStream> streams,
        string? writer = null,
        string? container = null,
        TimeSpan? readLength = null)
    {
        var byFfmpeg = writer?.StartsWith("Lavf", StringComparison.OrdinalIgnoreCase) == true;
        Reset();
        if (readLength is { } read)
        {
            Duration = read;
            if (streams.FirstOrDefault(IsPicture) is { } moving)
            {
                _frame = FrameOf(moving);
                _endOfPicture = read;
            }

            return;
        }

        Duration = naturalDuration;
        _start = MediaInfo.TimelineStartOf(container, containerStart);

        if (naturalDuration is not { } natural || containerStart - _start > LatestContainerStart)
        {
            return;
        }

        // T-302: a stream counted from the file's start is as long as the file. FFME's natural duration is the picture's, which
        // starts later than the file does when the sound comes first.
        if (_start > TimeSpan.Zero && containerDuration > natural)
        {
            Duration = containerDuration;
        }

        var all = streams.ToList();
        var picture = all.FirstOrDefault(IsPicture);
        if (picture is null)
        {
            return;
        }

        _frame = FrameOf(picture);
        var pictureStreamEnd = EndOf(picture, byFfmpeg);

        // T-312: FFME seeks an MP4 or MKV by itself and stops short of the last frame there too, as it does on a transport
        // stream, with or without a sound tail (T-323). A picture that gives no length ends where the timeline does.
        _endOfPicture = pictureStreamEnd - _start ?? Duration;

        var sounds = all.Where(s => IsKind(s, "audio")).ToList();
        if (sounds.Count == 0 || pictureStreamEnd is not { } streamEnd)
        {
            return;
        }

        var pictureEnd = streamEnd - _start;

        // A sound stream that gives no length of its own is taken to reach the container's end.
        var soundEnd = sounds.Max(s => EndOf(s, byFfmpeg) is { } end ? end - _start : containerDuration);
        if (soundEnd - pictureEnd <= TailThreshold)
        {
            return;
        }

        Duration = containerDuration > natural ? containerDuration : natural;
        PictureEnd = pictureEnd;
        _endOfPicture = pictureEnd;

        var back = picture.Fps > 0 ? TimeSpan.FromSeconds(1.5 / picture.Fps) : TimeSpan.Zero;
        var at = pictureEnd - (back > GrabGuard ? back : GrabGuard);
        LastFrameAt = at > TimeSpan.Zero ? at : TimeSpan.Zero;
    }

    /// <summary>Forget the file.</summary>
    public void Reset()
    {
        Duration = null;
        PictureEnd = null;
        LastFrameAt = null;
        LastFrameSeek = null;
        _held = null;
        _frame = TimeSpan.Zero;
        _endOfPicture = null;
        _start = TimeSpan.Zero;
    }

    /// <summary>Keep <paramref name="t"/> inside the timeline.</summary>
    public TimeSpan Clamp(TimeSpan t)
    {
        if (t < TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return Duration is { } d && t > d ? d : t;
    }

    /// <summary>Note a seek to <paramref name="target"/> and return where the element is to go for it, in its own timestamps.</summary>
    public TimeSpan Seek(TimeSpan target)
    {
        // A picture that starts a little late ends past the timeline's own end, which is then inside the last frame.
        LastFrameSeek = _endOfPicture is { } last && target >= Clamp(last) - _frame ? last + _start - (_frame / 2) : null;

        if (PictureEnd is { } end && target > end)
        {
            _held = target;
            return end + _start;
        }

        _held = null;
        return target + _start;
    }

    /// <summary>
    /// T-326 — where to ask once more after <see cref="LastFrameSeek"/>, or null. That place is half an average frame inside the
    /// picture's end, which on a variable frame rate can be in a frame before the last. The frame drawn there, from
    /// <paramref name="frameStart"/> to <paramref name="frameEnd"/>, says so: the picture runs on past it, the time asked
    /// (<paramref name="target"/>) is past it too, and its length is not the average one. A frame of the average length is left
    /// alone: there the picture's figure may run past the last frame, and a seek past that lands short. Every time is the
    /// element's own.
    /// </summary>
    public TimeSpan? SeekPastFrame(TimeSpan target, TimeSpan frameStart, TimeSpan frameEnd)
    {
        if (_endOfPicture is not { } counted)
        {
            return null;
        }

        var end = counted + _start;
        var length = frameEnd - frameStart;
        var left = end - frameEnd;

        // More than a frame left is not the frame that was asked for.
        if (left <= SameEnd || left > _frame || (length - _frame).Duration() <= SameEnd || target < frameEnd - FrameEdge)
        {
            return null;
        }

        // Inside what is left, near the picture's end: half of the drawn frame's length, or of what is left where that is less.
        var near = end - ((length < left ? length : left) / 2);
        var asked = target < near ? target : near;
        return asked > frameEnd + FrameEdge ? asked : frameEnd + FrameEdge;
    }

    /// <summary>T-325 — true where the file says where its picture ends; one with no length says nothing.</summary>
    public bool HasPictureEnd => _endOfPicture > TimeSpan.Zero;

    /// <summary>
    /// T-325 — true where a frame that ends at <paramref name="frameEnd"/>, in the element's own timestamps, is the picture's
    /// last. There is none to step on to: FFME's step from it seeks past the picture and lands on the frame before it. The
    /// frame's own end is asked, since a frame rate is only an average on a variable one. A frame that ends well past the
    /// picture's figure shows that figure is short, so it is not taken for the last.
    /// </summary>
    public bool IsLastFrame(TimeSpan frameEnd) =>
        _endOfPicture is { } end && (frameEnd - _start - end).Duration() <= SameEnd;

    /// <summary>
    /// T-325 — true where <paramref name="position"/> is inside the frame that runs from <paramref name="start"/> to
    /// <paramref name="end"/>; its end belongs to the next frame.
    /// </summary>
    public static bool IsFrameAt(TimeSpan position, TimeSpan start, TimeSpan end) =>
        position >= start - FrameEdge && position < end - FrameEdge;

    /// <summary>Hand the position back to the element (play, stop, a frame step).</summary>
    public void Release() => _held = null;

    /// <summary>The position to report, given the element's own.</summary>
    public TimeSpan Position(TimeSpan elementPosition)
    {
        if (_held is { } held)
        {
            return held;
        }

        var position = elementPosition - _start;
        return position > TimeSpan.Zero ? position : TimeSpan.Zero;
    }

    private static bool IsPicture(PreviewStream stream) =>
        IsKind(stream, "video") && (stream.Disposition & StillPictureDispositions) == 0;

    private static TimeSpan FrameOf(PreviewStream picture) => TimeSpan.FromSeconds(1 / (picture.Fps > 0 ? picture.Fps : 30));

    private static bool IsKind(PreviewStream stream, string kind) =>
        string.Equals(stream.Kind, kind, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Where a stream ends: its own start and length, else its Matroska tags. FFmpeg writes <c>DURATION</c>, an end time.
    /// mkvmerge writes a length, as <c>DURATION</c> or <c>DURATION-eng</c>, and marks it with <c>_STATISTICS_TAGS</c>. A
    /// stream copy of a mkvmerge file keeps the old tags beside FFmpeg's own, so the plain tag wins, and in a file FFmpeg
    /// wrote it is an end time whatever marker it kept.
    /// </summary>
    private static TimeSpan? EndOf(PreviewStream stream, bool byFfmpeg)
    {
        var start = stream.Start > TimeSpan.Zero ? stream.Start : TimeSpan.Zero;
        if (stream.Duration > TimeSpan.Zero)
        {
            return start + stream.Duration;
        }

        var plain = stream.Tags?
            .FirstOrDefault(t => t.Key.Equals("DURATION", StringComparison.OrdinalIgnoreCase)).Value;
        if (ParseTag(plain) is { } value)
        {
            var isLength = !byFfmpeg
                && stream.Tags!.Keys.Any(k => k.StartsWith("_STATISTICS_TAGS", StringComparison.OrdinalIgnoreCase));
            return isLength ? start + value : value;
        }

        var length = stream.Tags?
            .FirstOrDefault(t => t.Key.StartsWith("DURATION-", StringComparison.OrdinalIgnoreCase)).Value;
        return ParseTag(length) is { } mkvmerges ? start + mkvmerges : null;
    }

    // "00:00:02.023000000": nine fraction digits, two more than TimeSpan reads.
    private static TimeSpan? ParseTag(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();
        var dot = text.LastIndexOf('.');
        if (dot >= 0 && text.Length - dot - 1 > 7)
        {
            text = text[..(dot + 8)];
        }

        return TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var parsed)
            && parsed > TimeSpan.Zero
            && parsed < LongestTag
                ? parsed
                : null;
    }
}
