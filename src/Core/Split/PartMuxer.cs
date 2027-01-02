using System.Globalization;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;

namespace VideoSplitJoiner.Core.Split;

/// <summary>
/// T-346 (SPEC-001 I95): which ffmpeg muxer writes the parts of a source, when the one ffmpeg picks by the part's name cannot
/// hold its tracks. A part keeps its source's name, and the MP4 family's muxers hold different codecs: an <c>.m4v</c>'s
/// (<c>ipod</c>) no E-AC-3, MP3, Opus or HEVC, a <c>.3gp</c>'s no AC-3, an <c>.mp4</c>'s TrueHD only as an experiment. Such a
/// file was not cut at all ("Could not write header"). The name's own muxer is kept where it takes every track; else MP4's, or
/// failing that QuickTime's, writes the part under the same name; and where neither does, the cut is refused with the track
/// named, before anything is written. A name outside the MP4 family is left to ffmpeg.
///
/// <para>What each muxer holds was measured with the bundled build (ffmpeg n7.1.5), one stream copy a codec and muxer. A codec
/// that was not measured is taken for one the muxer holds, so nothing changes for it.</para>
/// </summary>
internal sealed class PartMuxer
{
    [Flags]
    private enum Writer
    {
        None = 0,
        Mp4 = 1,
        Ipod = 2,
        Mov = 4,
        Gpp = 8,
        F4v = 16,
    }

    private const Writer Every = Writer.Mp4 | Writer.Ipod | Writer.Mov | Writer.Gpp | Writer.F4v;
    private const Writer Mp4Mov = Writer.Mp4 | Writer.Mov;

    private static readonly IReadOnlyDictionary<string, Writer> Holders = new Dictionary<string, Writer>(StringComparer.OrdinalIgnoreCase)
    {
        // Picture.
        ["h264"] = Every,
        ["mpeg4"] = Writer.Mp4 | Writer.Ipod | Writer.Mov | Writer.Gpp,
        ["hevc"] = Mp4Mov,
        ["mpeg1video"] = Mp4Mov,
        ["mpeg2video"] = Mp4Mov,
        ["mjpeg"] = Mp4Mov,
        ["png"] = Mp4Mov,
        ["jpeg2000"] = Mp4Mov,
        ["vp9"] = Writer.Mp4,
        ["av1"] = Writer.Mp4,
        ["h263"] = Writer.Mov | Writer.Gpp,
        ["prores"] = Writer.Mov,
        ["dnxhd"] = Writer.Mov,
        ["theora"] = Writer.Mov,
        ["wmv2"] = Writer.Mov,
        ["msmpeg4v3"] = Writer.Mov,
        ["flv1"] = Writer.Mov,
        ["gif"] = Writer.Mov,
        ["qtrle"] = Writer.Mov,
        ["cinepak"] = Writer.Mov,
        ["svq1"] = Writer.Mov,
        ["rawvideo"] = Writer.Mov,
        ["ffv1"] = Writer.Mov,
        ["huffyuv"] = Writer.Mov,
        ["utvideo"] = Writer.Mov,
        ["dirac"] = Mp4Mov,
        ["dvvideo"] = Writer.Mov,
        ["cfhd"] = Writer.Mov,
        ["wmv1"] = Writer.Mov,
        ["msmpeg4v2"] = Writer.Mov,
        ["h261"] = Writer.Mov,
        ["vp8"] = Writer.None,

        // Sound.
        ["aac"] = Every,
        ["alac"] = Writer.Mp4 | Writer.Ipod | Writer.Mov,
        ["ac3"] = Writer.Mp4 | Writer.Ipod | Writer.Mov,
        ["eac3"] = Mp4Mov,
        ["mp2"] = Mp4Mov,
        ["mp3"] = Writer.Mp4 | Writer.Mov | Writer.F4v,
        ["dts"] = Mp4Mov,
        ["vorbis"] = Mp4Mov,
        ["opus"] = Writer.Mp4,
        ["flac"] = Writer.Mp4,
        ["truehd"] = Writer.Mp4,
        ["pcm_s16le"] = Mp4Mov,
        ["pcm_s16be"] = Mp4Mov,
        ["pcm_s24le"] = Mp4Mov,
        ["pcm_s24be"] = Mp4Mov,
        ["pcm_s32le"] = Mp4Mov,
        ["pcm_s32be"] = Mp4Mov,
        ["pcm_f32le"] = Mp4Mov,
        ["pcm_f32be"] = Mp4Mov,
        ["pcm_f64le"] = Mp4Mov,
        ["pcm_f64be"] = Mp4Mov,
        ["pcm_s8"] = Writer.Mov,
        ["adpcm_ima_qt"] = Writer.Mov,
        ["pcm_mulaw"] = Writer.Mov,
        ["pcm_alaw"] = Writer.Mov,
        ["pcm_u8"] = Writer.Mov,
        ["wmav1"] = Writer.Mov,
        ["wmav2"] = Writer.Mov,
        ["mlp"] = Writer.None,
        ["amr_nb"] = Writer.Mov | Writer.Gpp,
        ["amr_wb"] = Writer.Mov | Writer.Gpp,
        ["adpcm_ms"] = Writer.None,
        ["adpcm_ima_wav"] = Writer.None,
        ["wavpack"] = Writer.None,
        ["tta"] = Writer.None,

        // Subtitles and data. A chapter track is not asked here (ChapterTracks).
        ["mov_text"] = Writer.Mp4 | Writer.Ipod | Writer.Mov | Writer.Gpp,
        ["dvd_subtitle"] = Mp4Mov,
        ["eia_608"] = Writer.Mov,
        ["subrip"] = Writer.None,
        ["ass"] = Writer.None,
        ["webvtt"] = Writer.None,
        ["hdmv_pgs_subtitle"] = Writer.None,
        ["dvb_subtitle"] = Writer.None,
        ["bin_data"] = Mp4Mov,
    };

    private PartMuxer(
        string extension, string? forced, bool experimental = false, IReadOnlyList<int>? chapterTracks = null, string? refusal = null,
        bool losesCover = false, bool noTimecodeTrack = false)
    {
        Forced = forced;
        WrittenAs = forced is null ? extension : "." + forced;
        Experimental = experimental;
        ChapterTracks = chapterTracks ?? Array.Empty<int>();
        Refusal = refusal;
        LosesCover = losesCover;
        NoTimecodeTrack = noTimecodeTrack;
    }

    /// <summary>The muxer to write with (<c>mp4</c> or <c>mov</c>), or null: the one ffmpeg picks by the part's name.</summary>
    internal string? Forced { get; }

    /// <summary>The extension whose muxer writes the part: what decides which tracks it takes, and what a warning calls it.</summary>
    internal string WrittenAs { get; }

    /// <summary>The muxer takes a track only with <c>-strict -2</c>: TrueHD in MP4, and MP3 under 16 kHz in MP4 and F4V.</summary>
    internal bool Experimental { get; }

    /// <summary>
    /// The places of the chapter tracks left out: every writer but an <c>.mp4</c>'s own, which copies one as before. The others
    /// write a chapter track of their own from the file's chapters and refuse this one - in a part written on its own, not by the
    /// segment muxer, so such a split writes one run a part.
    /// </summary>
    internal IReadOnlyList<int> ChapterTracks { get; }

    /// <summary>Why no part of this name can hold the source's tracks, or null.</summary>
    internal string? Refusal { get; }

    /// <summary>The muxer chosen writes no cover picture, where the name's own would have.</summary>
    internal bool LosesCover { get; }

    /// <summary>
    /// The forced MP4 muxer is to make no timecode track of its own from the picture's tag, a data track being left out (I88).
    /// The builders say it by the part's name, which is not the muxer's here.
    /// </summary>
    internal bool NoTimecodeTrack { get; }

    /// <summary>The muxer for parts of <paramref name="info"/> named <paramref name="extension"/> (with its dot).</summary>
    internal static PartMuxer For(MediaInfo info, string extension)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(extension);

        var own = WriterOf(extension);
        if (own == Writer.None)
        {
            return new PartMuxer(extension, null);
        }

        // MP4 first, which keeps a cover picture; QuickTime takes all that 3GP does, and keeps the title where ffmpeg reads it.
        var candidates = new List<(Writer Writer, string? Forced)> { (own, null) };
        if (own != Writer.Mp4)
        {
            candidates.Add((Writer.Mp4, "mp4"));
        }

        if (own != Writer.Mov)
        {
            candidates.Add((Writer.Mov, "mov"));
        }

        foreach (var (writer, forced) in candidates)
        {
            var writtenAs = forced is null ? extension : "." + forced;
            var tracks = TracksFor(info, writtenAs);
            if (!tracks.All(t => Holds(writer, t)))
            {
                continue;
            }

            var chapters = forced is null && own == Writer.Mp4
                ? Array.Empty<int>()
                : info.OtherTracks?.Where(Join.CompatChecker.IsChapterTrack).Select(t => t.Index).ToArray() ?? Array.Empty<int>();
            return new PartMuxer(
                extension,
                forced,
                experimental: tracks.Any(t => NeedsStrictness(writer, t)),
                chapterTracks: chapters,
                losesCover: forced == "mov" && own is Writer.Mp4 or Writer.Ipod or Writer.F4v && info.VideoStreams.Any(v => v.IsCoverPicture),
                noTimecodeTrack: forced == "mp4" && SplitArgsBuilder.LeftOutTracks(info, writtenAs).Count > 0);
        }

        // The tracks no writer tried holds are the ones in the way; where each is held by one and not all by any, the name's own's.
        var refused = TracksFor(info, extension).Where(t => !candidates.Any(c => Holds(c.Writer, t))).ToList();
        if (refused.Count == 0)
        {
            refused = TracksFor(info, extension).Where(t => !Holds(own, t)).ToList();
        }

        var named = string.Join(" and ", refused.OrderBy(t => t.Index).Select((t, i) => Describe(t, i == 0)));
        var matroska = SplitArgsBuilder.IsMatroskaContainer(info.Container)
            ? " This file is a Matroska video under another name: name it .mkv to cut it."
            : string.Empty;
        return new PartMuxer(
            extension, null,
            refusal: $"{named} cannot be written into a file ending in {extension.ToLowerInvariant()}, so this video cannot be cut.{matroska}");
    }

    /// <summary>
    /// Puts this muxer's options ahead of <paramref name="args"/>'s output, its last token: the chapter tracks taken back out of
    /// the maps, the muxer, and what it needs. Nothing for a part ffmpeg writes by its name as it is.
    /// </summary>
    internal FfmpegArgs Apply(FfmpegArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);

        var options = new List<string>();
        foreach (var track in ChapterTracks)
        {
            options.Add("-map");
            options.Add("-0:" + track.ToString(CultureInfo.InvariantCulture));
        }

        if (Forced is { } muxer)
        {
            options.Add("-f");
            options.Add(muxer);
        }

        if (NoTimecodeTrack && !args.ToList().Contains("-write_tmcd"))
        {
            options.Add("-write_tmcd");
            options.Add("0");
        }

        if (Experimental)
        {
            options.Add("-strict");
            options.Add("-2");
        }

        return args.BeforeOutput(options);
    }

    private static Writer WriterOf(string extension) => extension.ToLowerInvariant() switch
    {
        ".mp4" => Writer.Mp4,
        ".m4v" => Writer.Ipod,
        ".mov" => Writer.Mov,
        ".3gp" or ".3g2" => Writer.Gpp,
        ".f4v" => Writer.F4v,
        _ => Writer.None,
    };

    /// <summary>The tracks a part written as <paramref name="writtenAs"/> would take, cover pictures aside: no muxer refuses one.</summary>
    private static IReadOnlyList<StreamInfo> TracksFor(MediaInfo info, string writtenAs)
    {
        var leftOut = new HashSet<int>(
            SplitArgsBuilder.LeftOutTracks(info, writtenAs).Concat(SplitArgsBuilder.LeftOutSounds(info, writtenAs)));

        return info.VideoStreams.Where(v => !v.IsCoverPicture)
            .Concat(info.AudioStreams)
            .Concat(info.OtherTracks ?? Array.Empty<StreamInfo>())
            .Where(t => !leftOut.Contains(t.Index))
            .ToList();
    }

    private static bool Holds(Writer writer, StreamInfo track)
    {
        if (Join.CompatChecker.IsChapterTrack(track))
        {
            return true; // copied by an .mp4's own writer, left out by every other
        }

        if (string.Equals(track.Type, "attachment", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Vorbis out of an MP4 keeps its tag, which only the MP4 muxer takes back.
        if (IsCodec(track, "vorbis") && string.Equals(track.CodecTag, "mp4a", StringComparison.OrdinalIgnoreCase))
        {
            return writer == Writer.Mp4;
        }

        return !Holders.TryGetValue(track.CodecName, out var holders) || (holders & writer) != 0;
    }

    private static bool NeedsStrictness(Writer writer, StreamInfo track) =>
        (writer == Writer.Mp4 && IsCodec(track, "truehd"))
        || (writer is Writer.Mp4 or Writer.F4v && IsCodec(track, "mp3") && track.SampleRate is < 16000);

    private static bool IsCodec(StreamInfo track, string codec) => string.Equals(track.CodecName, codec, StringComparison.OrdinalIgnoreCase);

    private static string Describe(StreamInfo track, bool first)
    {
        var codec = track.CodecName.ToLowerInvariant() switch
        {
            "h264" => "H.264",
            "hevc" => "HEVC",
            "vp8" => "VP8",
            "vp9" => "VP9",
            "av1" => "AV1",
            "ac3" => "AC-3",
            "eac3" => "E-AC-3",
            "mp3" => "MP3",
            "opus" => "Opus",
            "flac" => "FLAC",
            "truehd" => "TrueHD",
            "vorbis" => "Vorbis",
            "dts" => "DTS",
            "subrip" => "SubRip",
            "ass" => "ASS",
            "hdmv_pgs_subtitle" => "PGS",
            "eia_608" => "closed-caption",
            "pcm_mulaw" => "µ-law",
            "pcm_alaw" => "A-law",
            var pcm when pcm.StartsWith("pcm_", StringComparison.Ordinal) => "PCM",
            var adpcm when adpcm.StartsWith("adpcm_", StringComparison.Ordinal) => "ADPCM",
            "amr_nb" or "amr_wb" => "AMR",
            "wmav2" => "WMA",
            "bin_data" => "camera",
            var other => other.ToUpperInvariant(),
        };
        var kind = track.Type.ToLowerInvariant() switch
        {
            "video" => "picture",
            "audio" => "sound",
            "subtitle" => "subtitle",
            "attachment" => "attachment",
            _ => "data track",
        };

        return string.Create(
            CultureInfo.InvariantCulture, $"{(first ? "The" : "the")} {codec} {kind} (track {track.Index + 1})");
    }
}
