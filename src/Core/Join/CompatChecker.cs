using System.Globalization;
using VideoSplitJoiner.Core.Media;

namespace VideoSplitJoiner.Core.Join;

/// <summary>
/// The PURE concat-compatibility comparison: given the probed <see cref="MediaInfo"/> of every
/// input (in order), decide whether they can be losslessly stream-copied into one file. Takes
/// the FIRST input as the reference and reports one <see cref="Mismatch"/> per differing field,
/// naming the offending clip (1-based). No I/O, no ffmpeg — testable directly with hand-built
/// <see cref="MediaInfo"/> / <see cref="StreamInfo"/> instances.
/// </summary>
public static class CompatChecker
{
    /// <summary>
    /// Compare <paramref name="infos"/> for concat safety. The first entry is the reference;
    /// each subsequent clip's first video stream (codec, width, height, pix_fmt, time_base) and
    /// first audio stream (codec, sample_rate, channels) must match it. A clip that lacks a
    /// video/audio stream the reference has (or vice versa) is itself a mismatch. Fewer than one
    /// input → a single mismatch (nothing to join). Video-only vs video-only is fine; the audio
    /// checks simply no-op when neither side has audio. Where either clip holds a cover picture,
    /// the tracks at each position both fill must also be ones that can follow one another (T-343).
    /// </summary>
    public static CompatReport Compare(IReadOnlyList<MediaInfo> infos)
    {
        ArgumentNullException.ThrowIfNull(infos);

        if (infos.Count == 0)
        {
            return CompatReport.Incompatible(new[]
            {
                new Mismatch("input_count", "No inputs supplied — nothing to join."),
            });
        }

        if (infos.Count == 1)
        {
            // A single input is trivially self-compatible; the engine decides whether to
            // passthrough-copy it. Report compatible here.
            return CompatReport.Ok();
        }

        var reference = infos[0];
        var refAudio = reference.AudioStreams.Count > 0 ? reference.AudioStreams[0] : null;

        var mismatches = new List<Mismatch>();

        for (var i = 1; i < infos.Count; i++)
        {
            var clip = i + 1; // 1-based clip number for human messages.
            var info = infos[i];
            var besideACover = HoldsACover(reference) || HoldsACover(info);
            var refVideo = ComparedVideo(reference, besideACover);
            var video = ComparedVideo(info, besideACover);
            var audio = info.AudioStreams.Count > 0 ? info.AudioStreams[0] : null;

            CompareVideo(refVideo, video, clip, mismatches);
            CompareAudio(refAudio, audio, clip, mismatches);
            ComparePlaces(reference, info, clip, mismatches);
        }

        return mismatches.Count == 0 ? CompatReport.Ok() : CompatReport.Incompatible(mismatches);
    }

    private static bool HoldsACover(MediaInfo info) => info.VideoStreams.Any(v => v.IsCoverPicture);

    private static bool IsStill(StreamInfo video) =>
        video.CodecName.Equals("mjpeg", StringComparison.OrdinalIgnoreCase) || video.CodecName.Equals("png", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The video of a clip that is not a cover, or null. A video in MJPEG or PNG beside another video is a cover too: ffmpeg's join
    /// and split write a cover as such a video, first where the source stored it first (T-389).
    /// </summary>
    private static StreamInfo? Picture(MediaInfo info) =>
        info.VideoStreams.FirstOrDefault(v => !v.IsCoverPicture && !IsStill(v))
        ?? info.VideoStreams.FirstOrDefault(v => !v.IsCoverPicture);

    /// <summary>The video two clips are compared by: where a cover is involved the picture, else the first the probe lists.</summary>
    private static StreamInfo? ComparedVideo(MediaInfo info, bool besideACover) =>
        (besideACover ? Picture(info) : null) ?? (info.VideoStreams.Count > 0 ? info.VideoStreams[0] : null);

    /// <summary>
    /// T-343: the concat demuxer takes its tracks from the first clip and puts each track of a later clip into the one at the same
    /// position. A clip can store a cover ahead of its video or between its sounds, and the probe lists the picture first wherever
    /// it is, so the fields above say nothing of places. Where either clip holds a cover, no position may put one track where it
    /// spoils the other (<see cref="Spoils"/>), and two covers at one position must be of one codec: else the broken file is
    /// reported done.
    /// </summary>
    private static void ComparePlaces(MediaInfo reference, MediaInfo info, int clip, List<Mismatch> mismatches)
    {
        if (!HoldsACover(reference) && !HoldsACover(info))
        {
            return;
        }

        var first = Tracks(reference);
        var later = Tracks(info);
        for (var at = 0; at < Math.Min(first.Length, later.Length); at++)
        {
            if (Spoils(first, later, at))
            {
                mismatches.Add(new Mismatch(
                    "track_positions",
                    $"clip {clip} has other tracks than clip 1 at the same positions, and a cover picture is among them. Save the "
                    + "clips again with the same tracks in the same order, without the cover pictures."));
                return;
            }

            if (first[at].Kind == TrackKind.Cover && later[at].Kind == TrackKind.Cover
                && !string.Equals(first[at].Codec, later[at].Codec, StringComparison.OrdinalIgnoreCase))
            {
                mismatches.Add(new Mismatch(
                    "cover_codec",
                    $"clip {clip} has a {later[at].Codec} cover picture where clip 1 has a {first[at].Codec} one. Save the clips "
                    + "again without the cover pictures."));
                return;
            }
        }
    }

    /// <summary>
    /// True where writing the later clip's track into the first clip's at position <paramref name="at"/> harms the joined file, or
    /// stops the join. A font or a chapter track sends nothing, so it spoils no track; it only tells that a picture, sound or
    /// subtitle has moved past it. A picture or a sound on either side of two different kinds is refused; so are a cover and a subtitle (a cover's
    /// track then claims a wrong length, a subtitle's gets the cover as a cue), a cover into an attached font's track (ffmpeg cannot
    /// write it), and a cover stored ahead of a picture or sound against anything else. A data track where a cover stored last is
    /// does no harm, and such files join.
    /// </summary>
    private static bool Spoils((TrackKind Kind, string? Codec)[] first, (TrackKind Kind, string? Codec)[] later, int at)
    {
        static bool Played(TrackKind kind) => kind is TrackKind.Picture or TrackKind.Sound;
        static bool BeforeThePictureOrASound((TrackKind Kind, string? Codec)[] tracks, int at) =>
            at < Array.FindLastIndex(tracks, t => Played(t.Kind));

        var (a, b) = (first[at].Kind, later[at].Kind);
        if (a == b)
        {
            return false;
        }

        if (b is TrackKind.Font or TrackKind.Chapters)
        {
            return (Played(a) || a == TrackKind.Subtitle) && later.Skip(at + 1).Any(t => t.Kind == a);
        }

        if (Played(a) || Played(b))
        {
            return true;
        }

        if (a == TrackKind.Cover)
        {
            return b == TrackKind.Subtitle || BeforeThePictureOrASound(first, at);
        }

        // Without a cover on either side, this check has nothing to say of a subtitle, data, font or chapter track against another.
        return b == TrackKind.Cover && (a is TrackKind.Subtitle or TrackKind.Font || BeforeThePictureOrASound(later, at));
    }

    /// <summary>What a track position holds.</summary>
    private enum TrackKind
    {
        Data,
        Picture,
        Sound,
        Cover,
        Subtitle,
        Font,
        Chapters,
    }

    /// <summary>
    /// The tracks of a clip by their position, as the file stores them. A second video in MJPEG or PNG counts as a cover
    /// (<see cref="Picture"/>).
    /// </summary>
    private static (TrackKind Kind, string? Codec)[] Tracks(MediaInfo info)
    {
        static TrackKind Kind(StreamInfo other) => other.Type switch
        {
            "subtitle" => TrackKind.Subtitle,
            "attachment" => TrackKind.Font,
            "data" when other.CodecTag == "text" => TrackKind.Chapters,
            _ => TrackKind.Data,
        };

        var picture = Picture(info)?.Index;
        var listed = info.VideoStreams
            .Select(v => (
                v.Index,
                Kind: v.IsCoverPicture || (v.Index != picture && IsStill(v)) ? TrackKind.Cover : TrackKind.Picture,
                v.CodecName))
            .Concat(info.AudioStreams.Select(a => (a.Index, Kind: TrackKind.Sound, a.CodecName)))
            .Concat((info.OtherTracks ?? Array.Empty<StreamInfo>()).Select(t => (t.Index, Kind: Kind(t), t.CodecName)))
            .ToList();

        // ExtraStreams counts every track that is neither a picture nor a sound, the covers among them.
        var count = Math.Max(
            info.VideoStreams.Count(v => !v.IsCoverPicture) + info.AudioStreams.Count + info.ExtraStreams,
            listed.Count == 0 ? 0 : listed.Max(s => s.Index) + 1);
        var tracks = new (TrackKind Kind, string? Codec)[count];
        foreach (var (index, kind, codec) in listed)
        {
            tracks[index] = (kind, codec);
        }

        return tracks;
    }

    private static void CompareVideo(StreamInfo? refVideo, StreamInfo? video, int clip, List<Mismatch> mismatches)
    {
        if (refVideo is null && video is null)
        {
            return;
        }

        if (refVideo is null || video is null)
        {
            mismatches.Add(new Mismatch(
                "video_presence",
                refVideo is null
                    ? $"clip {clip} has a video stream but the reference (clip 1) has none"
                    : $"clip {clip} has no video stream but the reference (clip 1) has one"));
            return;
        }

        if (!string.Equals(refVideo.CodecName, video.CodecName, StringComparison.OrdinalIgnoreCase))
        {
            mismatches.Add(new Mismatch(
                "codec",
                $"clip {clip} video codec is '{video.CodecName}', reference (clip 1) is '{refVideo.CodecName}'"));
        }

        if (refVideo.Width != video.Width || refVideo.Height != video.Height)
        {
            mismatches.Add(new Mismatch(
                "resolution",
                $"clip {clip} is {Res(video)}, reference (clip 1) is {Res(refVideo)}"));
        }

        if (!string.Equals(refVideo.PixFmt, video.PixFmt, StringComparison.OrdinalIgnoreCase))
        {
            mismatches.Add(new Mismatch(
                "pix_fmt",
                $"clip {clip} pixel format is '{video.PixFmt ?? "unknown"}', reference (clip 1) is '{refVideo.PixFmt ?? "unknown"}'"));
        }

        if (!string.Equals(refVideo.TimeBase, video.TimeBase, StringComparison.OrdinalIgnoreCase))
        {
            mismatches.Add(new Mismatch(
                "time_base",
                $"clip {clip} time base is '{video.TimeBase ?? "unknown"}', reference (clip 1) is '{refVideo.TimeBase ?? "unknown"}'"));
        }
    }

    private static void CompareAudio(StreamInfo? refAudio, StreamInfo? audio, int clip, List<Mismatch> mismatches)
    {
        if (refAudio is null && audio is null)
        {
            return;
        }

        if (refAudio is null || audio is null)
        {
            mismatches.Add(new Mismatch(
                "audio_presence",
                refAudio is null
                    ? $"clip {clip} has an audio stream but the reference (clip 1) has none"
                    : $"clip {clip} has no audio stream but the reference (clip 1) has one"));
            return;
        }

        if (!string.Equals(refAudio.CodecName, audio.CodecName, StringComparison.OrdinalIgnoreCase))
        {
            mismatches.Add(new Mismatch(
                "audio_codec",
                $"clip {clip} audio codec is '{audio.CodecName}', reference (clip 1) is '{refAudio.CodecName}'"));
        }

        if (refAudio.SampleRate != audio.SampleRate)
        {
            mismatches.Add(new Mismatch(
                "audio_sample_rate",
                $"clip {clip} audio sample rate is {Hz(audio.SampleRate)}, reference (clip 1) is {Hz(refAudio.SampleRate)}"));
        }

        if (refAudio.Channels != audio.Channels)
        {
            mismatches.Add(new Mismatch(
                "audio_channels",
                $"clip {clip} has {ChannelText(audio.Channels)}, reference (clip 1) has {ChannelText(refAudio.Channels)}"));
        }
    }

    private static string Res(StreamInfo v) =>
        v.Width is { } w && v.Height is { } h
            ? string.Create(CultureInfo.InvariantCulture, $"{w}x{h}")
            : "unknown resolution";

    private static string Hz(int? sampleRate) =>
        sampleRate is { } s ? string.Create(CultureInfo.InvariantCulture, $"{s}Hz") : "unknown";

    private static string ChannelText(int? channels) =>
        channels is { } c ? string.Create(CultureInfo.InvariantCulture, $"{c} channel(s)") : "unknown channels";
}
