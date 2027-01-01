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
    /// checks simply no-op when neither side has audio. The tracks at each position both fill must
    /// also be ones that can follow one another (T-343, T-388). Every picture, sound and subtitle must
    /// count its time in the steps of clip 1's track (T-413).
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
            var refVideo = ComparedVideo(reference);
            var video = ComparedVideo(info);
            var audio = info.AudioStreams.Count > 0 ? info.AudioStreams[0] : null;

            var found = mismatches.Count;
            CompareVideo(refVideo, video, clip, mismatches);
            CompareAudio(refAudio, audio, clip, mismatches);

            // A clip without the picture or the sound is told so above, and its places would only say it again.
            if (besideACover || !mismatches.Skip(found).Any(m => m.Field is "video_presence" or "audio_presence"))
            {
                ComparePlaces(reference, info, clip, mismatches);
            }
        }

        // T-413: saving again is a way round a time base, so it is named only where nothing else differs.
        if (mismatches.Count > 0 && mismatches.All(m => IsTimeBase(m.Field)))
        {
            mismatches[^1] = mismatches[^1] with { Detail = $"{mismatches[^1].Detail}. {SaveAsMkv}." };
        }

        return mismatches.Count == 0 ? CompatReport.Ok() : CompatReport.Incompatible(mismatches);
    }

    /// <summary>
    /// True for the fields that say two clips count a track's time in different steps (T-413), which saving both again as .mkv
    /// gets round.
    /// </summary>
    public static bool IsTimeBase(string field) => field is "time_base" or "audio_time_base" or "track_time_base";

    /// <summary>The way round a time base that differs: a Matroska file counts every track in milliseconds.</summary>
    private const string SaveAsMkv = "To join: save every clip again as .mkv, without re-encoding, and join those files";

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

    /// <summary>
    /// The video two clips are compared by: the picture, else the first video the probe lists. A join writes a cover as a video,
    /// first where its source stored it first (T-389), so the first video is not always the picture, with no flagged cover (T-388).
    /// </summary>
    private static StreamInfo? ComparedVideo(MediaInfo info) =>
        Picture(info) ?? (info.VideoStreams.Count > 0 ? info.VideoStreams[0] : null);

    /// <summary>
    /// T-343, T-388: the concat demuxer takes its tracks from the first clip and puts each track of a later clip into the one at the
    /// same position. A clip can store its sound ahead of its video, or a cover ahead of its video or between its sounds, and the
    /// probe lists pictures and sounds apart, so the fields above say nothing of places. No position may put one track where it
    /// spoils the other (<see cref="Spoils"/>), and two covers at one position must be of one codec: else the broken file is
    /// reported done.
    /// </summary>
    private static void ComparePlaces(MediaInfo reference, MediaInfo info, int clip, List<Mismatch> mismatches)
    {
        var covers = HoldsACover(reference) || HoldsACover(info);
        var first = Tracks(reference);
        var later = Tracks(info);
        var unheard = reference.UnreadSoundsBesideReadable;
        for (var at = 0; at < Math.Min(first.Length, later.Length); at++)
        {
            // T-406: clip 1's sound of no known codec is not copied, so nothing is written into its track.
            if (unheard.Contains(at))
            {
                continue;
            }

            // T-353: a data track of no known codec is left out of the join, and the join itself refuses what that would misplace
            // (SPEC-003 I35). A font's track takes no packet at all, whatever comes.
            if (!covers && first[at].Kind != TrackKind.Font && (HasNoKnownCodec(reference, at) || HasNoKnownCodec(info, at)))
            {
                continue;
            }

            if (Spoils(first, later, at))
            {
                mismatches.Add(new Mismatch(
                    "track_positions",
                    covers
                        ? $"clip {clip} has other tracks than clip 1 at the same positions, and a cover picture is among them. Save the "
                          + "clips again with the same tracks in the same order, without the cover pictures."
                        : $"clip {clip} has other tracks than clip 1 at the same positions, or the same tracks in another order, so "
                          + "joining without re-encoding would write one into the other's track. Save the clips again with the same "
                          + "tracks in the same order."));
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

            // T-388: the fields above compare the first picture and the first sound only. A further one must fit the track it is
            // written into.
            var kind = first[at].Kind;
            var further = kind is TrackKind.Picture or TrackKind.Sound && later[at].Kind == kind
                && at != Array.FindIndex(first, t => t.Kind == kind);
            if (further && !FitsOneTrack(first[at], later[at]))
            {
                mismatches.Add(FurtherTrackMismatch(clip, first[at], later[at]));
                return;
            }

            // T-413: and it must count in that track's steps. So must a subtitle where clip 1 holds a subtitle there (a subtitle at
            // its data track is not written into it: that track is not copied, T-440), and a second video in MJPEG or PNG that runs
            // as a video.
            var timed = further
                || (later[at].Kind == TrackKind.Subtitle && kind == TrackKind.Subtitle)
                || (kind == TrackKind.Cover && later[at].Kind == kind && first[at].TimeBase is not null && later[at].TimeBase is not null);
            if (timed && !SameTimeBase(first[at].TimeBase, later[at].TimeBase))
            {
                mismatches.Add(TrackTimeBaseMismatch(clip, first[at], later[at]));
                return;
            }
        }
    }

    /// <summary>
    /// T-413: the concat demuxer takes each track's time base from clip 1 and never rescales a later clip's packets into it, so
    /// the packets of a track counted in other steps are written at the wrong times: sound minutes past the picture, or piled up
    /// at its start, and the join reported done.
    /// </summary>
    private static bool SameTimeBase(string? first, string? later) => string.Equals(first, later, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// T-413: a second video in MJPEG or PNG is a cover an earlier join wrote as video, or a video of its own. A cover's one or two
    /// packets give no frame rate, or thousands a second; only a video runs at a video's rate.
    /// </summary>
    private static bool RunsAsAVideo(StreamInfo video) => !video.IsCoverPicture && video.AvgFrameRate is >= 1 and <= 240;

    private static Mismatch TrackTimeBaseMismatch(int clip, Track first, Track later)
    {
        var named = later.Kind switch
        {
            TrackKind.Sound => "a further sound track",
            TrackKind.Subtitle => "a subtitle",
            _ => "a further video track",
        };
        return new Mismatch(
            "track_time_base",
            $"clip {clip} has {named} whose time base is '{later.TimeBase ?? "unknown"}' where clip 1's track at its place counts "
            + $"in '{first.TimeBase ?? "unknown"}', so joining without re-encoding would put it at the wrong times");
    }

    /// <summary>
    /// T-388: whether a later clip's sound or picture, written into a further track of clip 1's, still decodes: the same codec and
    /// sample rate; the same channel count, but for AC-3, E-AC-3, MP2, MP3, FLAC and AAC mono beside stereo; the same picture size,
    /// but for H.264 and H.265, which carry their sizes in the stream.
    /// </summary>
    private static bool FitsOneTrack(Track first, Track later)
    {
        var codec = first.Codec?.ToLowerInvariant();
        return string.Equals(first.Codec, later.Codec, StringComparison.OrdinalIgnoreCase)
            && first.SampleRate == later.SampleRate
            && (first.Channels == later.Channels || codec is "ac3" or "eac3" or "mp2" or "mp3" or "flac"
                || (codec == "aac" && first.Channels <= 2 && later.Channels <= 2))
            && ((first.Width == later.Width && first.Height == later.Height) || codec is "h264" or "hevc");
    }

    private static Mismatch FurtherTrackMismatch(int clip, Track first, Track later)
    {
        static string Sound(Track t) => t.Codec == UnknownCodec
            ? $"{Hz(t.SampleRate)} {ChannelText(t.Channels)} sound of no known codec"
            : $"{t.Codec} {Hz(t.SampleRate)} {ChannelText(t.Channels)} sound";
        static string Video(Track t) => string.Create(CultureInfo.InvariantCulture, $"{t.Codec} {t.Width}x{t.Height} video");

        var sound = later.Kind == TrackKind.Sound;
        var (mine, theirs) = sound ? (Sound(first), Sound(later)) : (Video(first), Video(later));
        var tracks = sound ? "sound tracks" : "video tracks";
        return new Mismatch(
            sound ? "audio_track" : "video_track",
            $"clip {clip} has a {theirs} where clip 1 has a {mine} in a further track, so joining without re-encoding would break "
            + $"that track. Save the clips again without the extra {tracks}.");
    }

    private static bool HasNoKnownCodec(MediaInfo info, int at) => info.UnreadableExtras?.Any(t => t.Index == at) == true;

    /// <summary>What the probe calls the codec of a track it knows none for.</summary>
    private const string UnknownCodec = "unknown";

    /// <summary>
    /// T-353: the kind of the first clip's track that a later clip's track of no known codec at position <paramref name="at"/>
    /// would be written into, or null for none: past its last track, a track of its own that the join leaves out, or a font,
    /// which <see cref="Spoils"/> refuses.
    /// </summary>
    internal static TrackKind? TargetOfAStrayTrack(MediaInfo first, int at) =>
        !HasNoKnownCodec(first, at) && !first.UnreadSoundsBesideReadable.Contains(at) && Tracks(first) is var tracks && at < tracks.Length
            && tracks[at].Kind != TrackKind.Font
            ? tracks[at].Kind
            : null;

    /// <summary>
    /// T-405, T-440: where something of a later clip's would be written into a track of the first clip's that it does not belong
    /// in, and <see cref="Compare"/> lets it through. Each such position, with what the first clip holds there and what of the
    /// later clip's sits at it: its data track that ffmpeg knows (a GoPro's <c>gpmd</c>) at a subtitle, a cover, a data track
    /// of another codec or tag, or one of no known codec; that data track at one of its own kind that counts its time in other
    /// steps, which would put its packets at the wrong times; and its subtitle, cover or further video at a data track that
    /// ffmpeg knows. A picture or a sound in such a place is refused by <see cref="Compare"/>, a chapter track is never mapped,
    /// and a font sends no packet.
    /// </summary>
    internal static IEnumerable<(int At, TrackKind Into, Intruder By)> TracksOutOfPlace(MediaInfo first, MediaInfo later)
    {
        var own = Tracks(first);
        var theirs = Tracks(later);
        for (var at = 0; at < Math.Min(own.Length, theirs.Length); at++)
        {
            var into = own[at].Kind;
            if (into is not (TrackKind.Subtitle or TrackKind.Cover or TrackKind.Data) || HasNoKnownCodec(later, at))
            {
                continue; // a later clip's track of no known codec is judged by TargetOfAStrayTrack
            }

            var mine = first.OtherTracks?.FirstOrDefault(t => t.Index == at && t.Type == "data");
            if (theirs[at].Kind == TrackKind.Data
                && later.OtherTracks?.FirstOrDefault(t => t.Index == at && t.Type == "data") is { } data)
            {
                if (mine is null || mine.CodecName != data.CodecName || mine.CodecTag != data.CodecTag)
                {
                    yield return (at, into, Intruder.DataTrack);
                }
                else if (!SameTimeBase(mine.TimeBase, data.TimeBase))
                {
                    yield return (at, into, Intruder.OtherSteps);
                }
            }
            else if (theirs[at].Kind is TrackKind.Subtitle or TrackKind.Cover && mine is not null && !HasNoKnownCodec(first, at))
            {
                // A second video in MJPEG or PNG counts as a cover; only one that runs as a video is given a time base (Tracks).
                var by = theirs[at].Kind == TrackKind.Subtitle ? Intruder.Subtitle
                    : theirs[at].TimeBase is null ? Intruder.Cover
                    : Intruder.Video;
                yield return (at, into, by);
            }
        }
    }

    /// <summary>What of a later clip's would be written into a track of the first clip's where it does not belong.</summary>
    internal enum Intruder
    {
        DataTrack,
        Subtitle,
        Cover,
        Video,

        /// <summary>A data track of the same codec and tag that counts its time in other steps (T-440).</summary>
        OtherSteps,
    }

    /// <summary>
    /// T-353: true where a later clip holds, past the first clip's last track, a data track ffmpeg knows: it stops the whole
    /// join if ffmpeg takes it into the output while it reads ahead.
    /// </summary>
    internal static bool HasSpareDataTrack(MediaInfo first, MediaInfo later)
    {
        var tracks = Tracks(later);
        return Enumerable.Range(0, tracks.Length).Skip(Tracks(first).Length)
            .Any(at => tracks[at].Kind == TrackKind.Data && !HasNoKnownCodec(later, at));
    }

    /// <summary>
    /// T-406: true where a later clip holds a picture, a subtitle, a cover or a font with no place in a join that maps the first
    /// clip's tracks: past the first clip's last track, or at one of <paramref name="unheard"/>, the positions of its sounds
    /// that are not copied. Sounds and data tracks are named apart.
    /// </summary>
    internal static bool HasOtherTrackWithNoPlace(MediaInfo first, MediaInfo later, IReadOnlyCollection<int> unheard)
    {
        var end = Tracks(first).Length;
        var tracks = Tracks(later);
        return Enumerable.Range(0, tracks.Length).Any(at =>
            (at >= end || unheard.Contains(at))
            && tracks[at].Kind is not (TrackKind.Sound or TrackKind.Data or TrackKind.Chapters)
            && !HasNoKnownCodec(later, at));
    }

    /// <summary>
    /// T-404: true where a later clip holds an MP4's subtitle past the first clip's last track: a Matroska join fails if ffmpeg
    /// takes it into the output while it reads ahead.
    /// </summary>
    internal static bool HasSpareMp4Subtitle(MediaInfo first, MediaInfo later) =>
        Tracks(later).Skip(Tracks(first).Length).Any(IsMp4Subtitle);

    /// <summary>T-404: true for a clip that holds an MP4's subtitle (<c>mov_text</c>), which Matroska does not take.</summary>
    internal static bool HasMp4Subtitle(MediaInfo info) => Tracks(info).Any(IsMp4Subtitle);

    private static bool IsMp4Subtitle(Track track) => track.Kind == TrackKind.Subtitle && track.Codec == "mov_text";

    /// <summary>
    /// A chapter track of an MP4 or QuickTime file: a data track tagged <c>text</c> (T-343) or <c>tx3g</c> (T-404), the text
    /// formats ffmpeg reads as data where the file names them as its chapters.
    /// </summary>
    internal static bool IsChapterTrack(StreamInfo track) => track.Type == "data" && track.CodecTag is "text" or "tx3g";

    /// <summary>
    /// T-404: the positions of a clip's chapter tracks. The concat demuxer carries no chapters, such a track sends no packet, and
    /// ffmpeg's QuickTime and Matroska writers refuse it, so a join never maps one.
    /// </summary>
    internal static IReadOnlyList<int> ChapterTracks(MediaInfo info) =>
        Tracks(info).Select((track, at) => (track.Kind, At: at)).Where(t => t.Kind == TrackKind.Chapters).Select(t => t.At).ToList();

    /// <summary>
    /// T-404: true where a later clip holds a track with no place in a join that maps the first clip's tracks but its chapter
    /// ones: past the first clip's last track, or where the first clip has a chapter track. Its own chapter tracks do not count,
    /// nor do tracks of no known codec, which the join names apart. T-405: a picture, sound, subtitle or cover at one of
    /// <paramref name="leftOut"/>, the positions of the first clip's tracks that are not mapped, has none either; a data track
    /// there is named with the data tracks not copied.
    /// </summary>
    internal static bool HasTrackWithNoPlace(MediaInfo first, MediaInfo later, IReadOnlyCollection<int> leftOut)
    {
        var own = Tracks(first);
        var tracks = Tracks(later);
        return Enumerable.Range(0, tracks.Length).Any(at =>
            (at >= own.Length || own[at].Kind == TrackKind.Chapters || (leftOut.Contains(at) && tracks[at].Kind != TrackKind.Data))
            && tracks[at].Kind != TrackKind.Chapters
            && !HasNoKnownCodec(later, at));
    }

    /// <summary>How many tracks a clip holds: the join copies these of clip 1 where the later clips disagree beyond them.</summary>
    internal static int TrackCount(MediaInfo info) => Tracks(info).Length;

    /// <summary>
    /// T-388: true where the join is to copy clip 1's tracks only, because ffmpeg can take a later clip's track into the output
    /// while it reads ahead (seen with short clips) and then writes what follows into it. That is where two later clips hold
    /// different tracks at one position beyond clip 1's last, and where a later clip holds a picture, sound, subtitle or cover at
    /// the position of clip 1's data track of no known codec, which the join leaves out.
    /// </summary>
    internal static bool SpareTracksCollide(IReadOnlyList<MediaInfo> infos)
    {
        var own = Tracks(infos[0]).Length;
        var spare = new Dictionary<int, Track>();
        foreach (var info in infos.Skip(1))
        {
            var tracks = Tracks(info);
            for (var at = 0; at < tracks.Length; at++)
            {
                if (tracks[at].Kind == TrackKind.Chapters)
                {
                    continue; // never mapped (T-404), so nothing is written into one
                }

                var leftOut = at < own && HasNoKnownCodec(infos[0], at);
                if (at < own && !leftOut)
                {
                    continue; // clip 1's own place: ComparePlaces judges it
                }

                if (leftOut && tracks[at].Kind is TrackKind.Picture or TrackKind.Sound or TrackKind.Subtitle or TrackKind.Cover)
                {
                    return true;
                }

                if (!spare.TryAdd(at, tracks[at]) && spare[at] != tracks[at])
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// True where writing the later clip's track into the first clip's at position <paramref name="at"/> harms the joined file, or
    /// stops the join. A font or a chapter track sends nothing, so it spoils no track; it only tells that a picture, sound or
    /// subtitle has moved past it. A picture or a sound on either side of two different kinds is refused; so are a cover and a subtitle (a cover's
    /// track then claims a wrong length, a subtitle's gets the cover as a cue), anything else into an attached font's track (ffmpeg
    /// cannot write it), and a cover stored ahead of a picture or sound against anything else. A data track where a cover stored last
    /// is does no harm, and such files join.
    /// </summary>
    private static bool Spoils(Track[] first, Track[] later, int at)
    {
        static bool Played(TrackKind kind) => kind is TrackKind.Picture or TrackKind.Sound;
        static bool BeforeThePictureOrASound(Track[] tracks, int at) =>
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

        if (a == TrackKind.Font)
        {
            return true; // what is left sends packets: a subtitle, data or a cover
        }

        // Without a cover on either side, this check has nothing to say of a subtitle, data or chapter track against another.
        return b == TrackKind.Cover && (a == TrackKind.Subtitle || BeforeThePictureOrASound(later, at));
    }

    /// <summary>What a track position holds.</summary>
    internal enum TrackKind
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
    /// A track by what it holds: its kind, its codec, for a sound its rate and channels, for a picture its size, and its time
    /// base, but for an attached font and for a cover that does not run as a video.
    /// </summary>
    private readonly record struct Track(
        TrackKind Kind, string? Codec, int? SampleRate = null, int? Channels = null, int? Width = null, int? Height = null,
        string? TimeBase = null);

    /// <summary>
    /// The tracks of a clip by their position, as the file stores them. A second video in MJPEG or PNG counts as a cover
    /// (<see cref="Picture"/>).
    /// </summary>
    private static Track[] Tracks(MediaInfo info)
    {
        static TrackKind Kind(StreamInfo other) => other.Type switch
        {
            "subtitle" => TrackKind.Subtitle,
            "attachment" => TrackKind.Font,
            _ => IsChapterTrack(other) ? TrackKind.Chapters : TrackKind.Data,
        };

        var picture = Picture(info)?.Index;
        var listed = info.VideoStreams
            .Select(v => (
                v.Index,
                Track: v.IsCoverPicture || (v.Index != picture && IsStill(v))
                    ? new Track(TrackKind.Cover, v.CodecName, TimeBase: RunsAsAVideo(v) ? v.TimeBase : null)
                    : new Track(TrackKind.Picture, v.CodecName, Width: v.Width, Height: v.Height, TimeBase: v.TimeBase)))
            .Concat(info.AudioStreams.Select(a => (
                a.Index, Track: new Track(TrackKind.Sound, a.CodecName, a.SampleRate, a.Channels, TimeBase: a.TimeBase))))
            // A font sends no packet, so which font format it is does not matter.
            .Concat((info.OtherTracks ?? Array.Empty<StreamInfo>()).Select(t => (
                t.Index,
                Track: new Track(
                    Kind(t),
                    Kind(t) == TrackKind.Font ? null : t.CodecName,
                    TimeBase: Kind(t) == TrackKind.Font ? null : t.TimeBase))))
            .ToList();

        // ExtraStreams counts every track that is neither a picture nor a sound, the covers among them.
        var count = Math.Max(
            info.VideoStreams.Count(v => !v.IsCoverPicture) + info.AudioStreams.Count + info.ExtraStreams,
            listed.Count == 0 ? 0 : listed.Max(s => s.Index) + 1);
        var tracks = new Track[count];
        foreach (var (index, track) in listed)
        {
            tracks[index] = track;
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

        // T-413. Where the codec, the rate or the channels differ, that is what stops the join, and an MP4 counts its sound in its
        // rate: saving again would not help.
        var sameSound = string.Equals(refAudio.CodecName, audio.CodecName, StringComparison.OrdinalIgnoreCase)
            && refAudio.SampleRate == audio.SampleRate && refAudio.Channels == audio.Channels;
        if (sameSound && !SameTimeBase(refAudio.TimeBase, audio.TimeBase))
        {
            mismatches.Add(new Mismatch(
                "audio_time_base",
                $"clip {clip} sound time base is '{audio.TimeBase ?? "unknown"}', reference (clip 1) is "
                + $"'{refAudio.TimeBase ?? "unknown"}', so joining without re-encoding would put that sound at the wrong times"));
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
