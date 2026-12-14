using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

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
/// reported is the one asked for. Every other file is left exactly as FFME reads it.</para>
/// </summary>
public sealed class PreviewTimeline
{
    // Sound that ends this little after the picture is encoder padding, not a tail anyone can hear or aim at.
    private static readonly TimeSpan TailThreshold = TimeSpan.FromMilliseconds(100);

    // FFME's positions are absolute on a file whose timestamps start later (MPEG-TS): a container length is then on another axis.
    private static readonly TimeSpan LatestContainerStart = TimeSpan.FromMilliseconds(100);

    // A still grab asked for too close to the picture's end finds no frame: this far back, and a frame and a half of it.
    private static readonly TimeSpan GrabGuard = TimeSpan.FromMilliseconds(100);

    // A tag past this is damage, and adding a stream's start to it could overflow.
    private static readonly TimeSpan LongestTag = TimeSpan.FromDays(365);

    // The dispositions FFME reads as a still picture (cover art), where it already takes the sound as its main stream.
    private const int StillPictureDispositions = 0x400 | 0x800 | 0x100000;

    private TimeSpan? _held;

    /// <summary>The timeline's length, or null while unknown.</summary>
    public TimeSpan? Duration { get; private set; }

    /// <summary>Where the picture ends, only for a file whose sound runs past it; null for every other file.</summary>
    public TimeSpan? PictureEnd { get; private set; }

    /// <summary>A time at which a still grab finds the picture's last frame; null whenever <see cref="PictureEnd"/> is.</summary>
    public TimeSpan? LastFrameAt { get; private set; }

    /// <summary>True while the playhead is held past the picture.</summary>
    public bool IsPastPicture => _held is not null;

    /// <summary>Take the newly opened file's figures. <paramref name="writer"/> is the container's <c>encoder</c> tag.</summary>
    public void Open(
        TimeSpan? naturalDuration,
        TimeSpan containerStart,
        TimeSpan containerDuration,
        IEnumerable<PreviewStream> streams,
        string? writer = null)
    {
        var byFfmpeg = writer?.StartsWith("Lavf", StringComparison.OrdinalIgnoreCase) == true;
        Reset();
        Duration = naturalDuration;

        if (naturalDuration is not { } natural || containerStart > LatestContainerStart)
        {
            return;
        }

        var all = streams.ToList();
        var picture = all.FirstOrDefault(s => IsKind(s, "video") && (s.Disposition & StillPictureDispositions) == 0);
        var sounds = all.Where(s => IsKind(s, "audio")).ToList();
        if (picture is null || sounds.Count == 0 || EndOf(picture, byFfmpeg) is not { } pictureEnd)
        {
            return;
        }

        // A sound stream that gives no length of its own is taken to reach the container's end.
        var soundEnd = sounds.Max(s => EndOf(s, byFfmpeg) ?? containerDuration);
        if (soundEnd - pictureEnd <= TailThreshold)
        {
            return;
        }

        Duration = containerDuration > natural ? containerDuration : natural;
        PictureEnd = pictureEnd;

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
        _held = null;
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

    /// <summary>Note a seek to <paramref name="target"/> and return where the element is to go for it.</summary>
    public TimeSpan Seek(TimeSpan target)
    {
        if (PictureEnd is { } end && target > end)
        {
            _held = target;
            return end;
        }

        _held = null;
        return target;
    }

    /// <summary>Hand the position back to the element (play, stop, a frame step).</summary>
    public void Release() => _held = null;

    /// <summary>The position to report, given the element's own.</summary>
    public TimeSpan Position(TimeSpan elementPosition) => _held ?? elementPosition;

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
