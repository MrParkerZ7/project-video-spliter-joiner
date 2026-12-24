using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;

namespace VideoSplitJoiner.Core.Split;

/// <summary>
/// Builds the ffmpeg commands for frame-exact ("smart") cutting (T-124, epic G-042).
///
/// <para>The head fragment's PICTURE is the ONLY thing re-encoded, and it must come out compatible enough with
/// the source's own packets that follow it for the concat demuxer to join them — same codec, pixel format and
/// resolution. Those parameters are read from the source's own probe result rather than assumed,
/// and a codec this builder cannot map to an encoder is reported so the caller can fall back to the
/// lossless cut instead of producing a file that fails (or silently corrupts) at concat time.</para>
///
/// <para>Sound is never re-encoded (T-331): every track of the result is the source's own packets of the kept range
/// (<see cref="JointCopy"/>), so each keeps its codec, channels and rate, and none is written twice at the joint.</para>
///
/// <para>The kept part is never written to a file of its own (T-190): the concat reads the source itself from the
/// boundary keyframe (<see cref="RenderJointList"/>), so the kept bytes are written once and the joint lands on time.</para>
/// </summary>
public static class SmartCutArgsBuilder
{
    /// <summary>
    /// ffprobe <c>codec_name</c> → the encoder that reproduces it. Every codec here has its joint proven (T-189, T-202):
    /// the head's parameter sets become the whole file's, so a codec is added only when
    /// <c>SmartCutJointIntegrity</c> and <c>SmartCutJointTiming</c> pass on it.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> VideoEncoders =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["h264"] = "libx264",
            ["avc1"] = "libx264",
            // hevc/h265, vp8, mpeg4 and mpeg2video are deliberately absent: see UnsupportedVideoCodecs.
            ["vp9"] = "libvpx-vp9",
            ["av1"] = "libsvtav1",
        };

    /// <summary>
    /// The sound codecs (ffprobe <c>codec_name</c>) whose COPY Exact has proven (T-344, SPEC-001 I45). No sound is encoded
    /// (T-331): the head copies every track so the concat matches stream to stream, and the result's sound is the source's own
    /// packets of the kept range. A codec is here only when that passed on every cut shape (a head joint, a kept middle, a
    /// range inside one GOP and an end trim from a keyframe): a silent full decode and the source's own packets of the range,
    /// an end trim also carrying one that starts in the <see cref="EndTrimSeekLead"/> before it, as with any codec
    /// (<c>SmartCutJointTimingIntegrationTests</c>, on MP4 and MOV). Measured and left out: <c>adpcm_ms</c> (the head failed
    /// to write) and <c>truehd</c> (MP4 cannot hold it). A codec that was not measured is refused by name too
    /// (<see cref="UnprovenSoundReason"/>).
    /// </summary>
    private static readonly IReadOnlySet<string> CopiedSoundCodecs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "aac", "mp3", "mp2", "opus", "vorbis", "ac3", "eac3", "dts", "flac", "alac",
        "pcm_s16le", "pcm_s16be", "pcm_s24le", "pcm_s24be", "pcm_s32le", "pcm_f32le", "pcm_u8", "pcm_mulaw", "pcm_alaw",
        "adpcm_ima_qt",
    };

    /// <summary>Why Exact refuses a source with a sound track of a codec not in <see cref="CopiedSoundCodecs"/>, in the words the row shows.</summary>
    private static string UnprovenSoundReason(string codec) =>
        $"frame-exact cutting is not supported yet for videos with {(codec == "unknown" ? "this kind of" : codec)} sound";

    /// <summary>
    /// Video codecs whose head/tail joint is known to break, each with the reason a user reads on the row (T-189, T-202).
    /// They are checked BEFORE the generic "no known encoder" branch so the row names a cause the user can act on.
    ///
    /// <para><b>HEVC.</b> The concat output takes its codec configuration from the first file, the re-encoded head (hev1
    /// extradata), while the copied tail's slices refer to parameter sets that exist only in the source's hvc1 extradata.
    /// The concat demuxer puts parameter sets in-band automatically for H.264 only (<c>h264_mp4toannexb</c>), so an HEVC
    /// final decodes with errors and wrong frames from the joint on. Measured by <c>SmartCutJointIntegrity</c>; the
    /// repair is T-201, and it must pass that check before HEVC goes back into <see cref="VideoEncoders"/>.</para>
    ///
    /// <para><b>MPEG-4 Part 2</b> (T-202), the same way: the head's VOL header becomes the file's, so every frame after the
    /// joint of a source with qpel, MPEG quantisation or Xvid's own settings decoded wrong, and a source with B-frames
    /// printed muxer timestamp lines besides. Only a source matching the head encoder's own settings passed, and the probe
    /// cannot tell one.</para>
    ///
    /// <para><b>MPEG-2</b> (T-202): an open GOP, which is what a source with B-frames has by default, and interlaced
    /// pictures decoded wrong after the joint. Progressive closed-GOP sources passed, and the probe cannot tell them
    /// apart.</para>
    ///
    /// <para><b>VP8</b> (T-202): an MP4 or MOV cannot hold it, and the files it comes in, Matroska, WebM and AVI, already fall
    /// back (<see cref="AviUnsupportedReason"/>). Refused by name, so an odd container (Ogg, ASF) is not cut unproven.</para>
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> UnsupportedVideoCodecs =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["hevc"] = HevcUnsupportedReason,
            ["h265"] = HevcUnsupportedReason,
            ["mpeg4"] = Mpeg4UnsupportedReason,
            ["mpeg2video"] = Mpeg2UnsupportedReason,
            ["vp8"] = Vp8UnsupportedReason,
        };

    private const string HevcUnsupportedReason = "frame-exact cutting is not supported for HEVC/H.265 video yet";

    private const string Mpeg4UnsupportedReason = "frame-exact cutting is not supported for MPEG-4 Part 2 video such as Xvid or DivX yet";

    private const string Mpeg2UnsupportedReason = "frame-exact cutting is not supported for MPEG-2 video yet";

    private const string Vp8UnsupportedReason = "frame-exact cutting is not supported for VP8 video yet";

    /// <summary>
    /// Why Exact refuses an AV1 source other than 8 or 10 bit 4:2:0 (T-202), in the words the row shows. The head encoder,
    /// SVT-AV1, writes only those, so a 4:4:4 source's head was 4:2:0 and every frame after the joint decoded wrong.
    /// </summary>
    internal const string Av1PixelFormatReason = "frame-exact cutting is not supported yet for this AV1 video's color format";

    /// <summary>The pixel formats the AV1 head encoder writes (<see cref="Av1PixelFormatReason"/>).</summary>
    private static readonly string[] Av1PixelFormats = { "yuv420p", "yuv420p10le" };

    /// <summary>
    /// Why Exact refuses an AVI source or output (T-202), by container and by file name like Matroska. Measured with the
    /// engine's own commands: with VP8, VP9 or MPEG-4 the joint came one frame late and the sound about 48 ms out of step;
    /// H.264 with B-frames decoded wrong after the joint; H.264 with AAC sound printed 265 lines of timestamp errors. AVI
    /// stores no presentation times, so the concat cannot time the head against the copied part.
    /// </summary>
    internal const string AviUnsupportedReason = "frame-exact cutting is not supported yet for .avi files";

    /// <summary>
    /// Why Exact refuses an ASF source or output (T-337), by container and by file name like AVI. A seek to a keyframe of a
    /// <c>.wmv</c> lands on an earlier one (SPEC-001 I78) and the concat's <c>inpoint</c> is such a seek: on an H.264 file with no
    /// sound, a cut that only trims the end began 30 pictures early and was reported done.
    /// </summary>
    internal const string WmvUnsupportedReason = "frame-exact cutting is not supported yet for .wmv files";

    /// <summary>
    /// The x264 preset of an H.264 head (T-192, SPEC-001 I72): <c>veryfast</c>, which keeps CABAC, B-frames and 8x8 transforms
    /// (so the head stays High profile over a High source, which the concat output's <c>avcC</c> needs) and encodes faster than the
    /// default <c>medium</c>. <c>ultrafast</c> is rejected: it declares
    /// Constrained Baseline over a High source. Hardware encoders are T-203.
    /// </summary>
    public const string X264HeadPreset = "veryfast";

    /// <summary>
    /// The x264 rate factor of an H.264 head (T-192, SPEC-001 I72; 20 until T-240). <c>veryfast</c> at the default 23 scores 1.2 to 4 dB
    /// PSNR below the default head of the same frames. 18 keeps the floor - no more than 0.5 dB below a default-settings head - on
    /// every source measured, and puts the head 0.51 to 1.61 dB ABOVE the default one on the six sources of the floor test:
    /// 320x240 with a 2 s and a 10 s GOP, 4:4:4, 10-bit, a texture and flat screen-like content at 720p. T-192 chose 20 on the first
    /// two and on the bench's <c>4k</c>, <c>1080</c> and <c>g10</c>; its review then found the floor missed on content nobody had
    /// measured, and T-240 reproduced it: at 20 the last four were 0.54 to 1.31 dB below. The cause is the baseline, not the head: a
    /// default head that re-encodes a source x264 wrote at medium crf 23 nearly reproduces its quantisation, so its PSNR is inflated
    /// and the floor is relative to it. 19 held on the same six but by 0.06 dB on the texture, which is no margin.
    ///
    /// <para>The floor is a property of that set, not of every source. On a source of two flat levels the default head scores 60 dB
    /// and the veryfast head swings between -5.7 and +2.4 dB across crf 14 to 21 with no trend (-2.3 dB at 18, 57.7 dB against the
    /// source), so no rate factor is chosen for it; the test pins the head above 50 dB there instead. The head's size grows by a
    /// quarter to two thirds on these sources and up to about twice on noisy content, which does not matter at one GOP (a
    /// <c>FullReencode</c> head is the whole output, bounded by the last GOP).</para>
    /// </summary>
    public const int X264HeadCrf = 18;

    /// <summary>
    /// The libvpx-vp9 speed of a VP9 head (T-332, SPEC-001 I80): good-quality mode, <c>cpu-used 4</c> with row multithreading,
    /// about 3 to 8 times faster than the encoder's default <c>cpu-used 1</c> (a 1.5 s head: 15.1 s to 5.2 s at 1080p, 74.5 s to
    /// 9.6 s on noisy 360p video), which took about ten times as long as an H.264 head. Realtime mode is faster still (3 s at 4K
    /// against 9 s) and is rejected: it scored 1 to 1.45 dB PSNR below the default head on noisy, dark and 10-bit gradient
    /// pictures, and at speeds 5 and 6 4.6 dB below on 10-bit video.
    /// </summary>
    public const int Vp9HeadCpuUsed = 4;

    /// <summary>
    /// The libvpx-vp9 constant quality of a VP9 head (T-332, SPEC-001 I80; the encoder's own default is 32). Faster settings lose
    /// quality at the same number: at 32, <c>cpu-used 4</c> scored 1 to 2.3 dB below the default head. At 24 the head scored above
    /// the default head on every one of the twelve pictures measured (+0.47 to +3.7 dB); its size grows by about half, which
    /// does not matter at one GOP.
    /// </summary>
    public const int Vp9HeadCrf = 24;

    /// <summary>
    /// Why Exact refuses a source whose format <c>start_time</c> is not zero (T-190), in the words the Bulk Cut row and the
    /// run's warning show. No parentheses: the row warning wraps the reason in its own (T-189's copy rule).
    /// </summary>
    internal const string NonZeroStartTimeReason =
        "frame-exact cutting is not supported yet for .ts, .m2ts and .mts files or other files whose timestamps do not start at zero";

    /// <summary>
    /// Why Exact refuses a Matroska or WebM source (T-190, second pass; measured again by T-344, after the sound stopped being
    /// re-encoded). T-190's cause is gone: it was the head's own AAC priming (-21 ms), and with the sound copied a Matroska or
    /// WebM file whose format starts at 0 joins on time. Three things still fail, each measured with the engine's own commands:
    /// (1) an ffmpeg-made file starts below zero (h264+aac .mkv -0.021 s, vp9+opus .webm -0.007 s) and the offsets of its
    /// seeks are then wrong: the H.264 + AAC head falls back, and an Opus result's sound is off by a packet; (2) an end trim of
    /// an H.264 .mkv held three sound packets from before the start and its picture started 53-75 ms late (a VP9 one was
    /// exact); (3) on a file whose seek index is later than its keyframes a VP9 cut was reported done with its head missing,
    /// or with 1.7 s of extra sound. So the file types are still named here instead of leaving the user a reason about
    /// timestamps. No parentheses (the row warning wraps the reason in its own).
    /// </summary>
    internal const string MatroskaUnsupportedReason = "frame-exact cutting is not supported yet for .mkv and .webm files";

    /// <summary>
    /// Why Exact refuses a source that holds a subtitle, a data stream (timecode, camera telemetry) or a cover picture
    /// (<see cref="MediaInfo.ExtraStreams"/>, T-238, SPEC-001 I71). Measured on a 12 s source with a stream of each kind and an intro
    /// inside a GOP, on the shipped code: a <c>mov_text</c> subtitle ends the row Failed ("Error selecting an encoder": the head maps
    /// every stream and names no subtitle codec), a cover picture ends it Failed in the head too, and a timecode track ends it
    /// Failed in the join ("Cannot map stream #0:2 - unsupported type"). Mapping only picture and sound in the head was tried with
    /// the ffmpeg CLI: the concat takes the head's stream layout, so the final has video and audio and the subtitle is gone, with
    /// exit code 0. Giving the head <c>-c:s mov_text</c> keeps a <c>mov_text</c> track for that one kind, but the cover picture and
    /// the timecode track fail in the head or the join whatever it is given, and T-224 measured that the concat demuxer times a
    /// copied subtitle by its own rules. The lossless cut carries every stream, so this file keeps it, and says why. No
    /// parentheses (the row warning wraps the reason in its own).
    /// </summary>
    internal const string ExtraStreamsReason = "frame-exact cutting is not supported yet for videos with subtitle, cover picture or data tracks";

    /// <summary>
    /// Why Exact does not RE-ENCODE a source with more than one video track (T-345), in the words the row and the run's warning
    /// show. The head command re-encodes every video track with the first one's encoder, pixel format and size, and the keyframes
    /// are the first track's: a full decode of the Done file printed "non monotonically increasing dts" for the second track, with
    /// its keyframes on the same instants as the first one's and off them. A cut that only trims the end re-encodes nothing and
    /// stays exact. No parentheses and no internal terms (the row warning wraps the reason in its own).
    /// </summary>
    public const string ManyVideoTracksReason = "frame-exact cutting is not supported yet for videos with more than one video track";

    /// <summary>True for a source with two or more video tracks, a cover picture not counted (<see cref="ManyVideoTracksReason"/>).</summary>
    public static bool HasManyVideoTracks(MediaInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        return info.VideoStreams.Count(v => !v.IsCoverPicture) > 1;
    }

    /// <summary>The Matroska/WebM file extensions (<c>.mka</c> is Matroska audio): ffmpeg picks the muxer from them.</summary>
    private static readonly string[] MatroskaExtensions = { ".mkv", ".webm", ".mka" };

    /// <summary>The transport-stream extensions the Exact note names (<c>VideoFileFilter</c> accepts all three).</summary>
    private static readonly string[] TransportStreamExtensions = { ".ts", ".m2ts", ".mts" };

    /// <summary>The AVI extension (<see cref="AviUnsupportedReason"/>).</summary>
    private const string AviExtension = ".avi";

    /// <summary>The ASF extensions (<see cref="WmvUnsupportedReason"/>).</summary>
    private static readonly string[] AsfExtensions = { ".wmv", ".asf" };

    /// <summary>
    /// Why Exact refuses a file by its NAME alone, or null when the name is fine (T-190, third pass). The engine writes its
    /// head and its final into the container the OUTPUT extension picks, so a source that ffprobe calls <c>mov,mp4</c> but
    /// is named <c>.mkv</c> (or any source cut into a <c>.mkv</c> / <c>.webm</c> / <c>.mka</c> output) gets a Matroska head
    /// and final that the container check never saw: measured on a 20 s source copied to <c>mislabeled.mkv</c>, Start 7.018,
    /// the final was 622.4 s long, its audio packets 1.024 s apart, and the cut was reported Done. The same MP4 content cut
    /// into a <c>.ts</c> or <c>.m2ts</c> output came out three frames early with 547 ms of audio overlap. So the names the
    /// Exact note lists count as well as the container: Matroska/WebM names get <see cref="MatroskaUnsupportedReason"/>,
    /// <c>.avi</c> gets <see cref="AviUnsupportedReason"/> (T-202), <c>.wmv</c> and <c>.asf</c> get
    /// <see cref="WmvUnsupportedReason"/> (T-337), and transport-stream names get
    /// <see cref="NonZeroStartTimeReason"/> (the sentence that names them). Case-insensitive; a null or extension-less path
    /// is fine.
    /// </summary>
    public static string? UnsupportedFileNameReason(string? path)
    {
        var ext = string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetExtension(path);
        if (ext.Length == 0)
        {
            return null;
        }

        if (MatroskaExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
        {
            return MatroskaUnsupportedReason;
        }

        if (string.Equals(ext, AviExtension, StringComparison.OrdinalIgnoreCase))
        {
            return AviUnsupportedReason;
        }

        if (AsfExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
        {
            return WmvUnsupportedReason;
        }

        return TransportStreamExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase) ? NonZeroStartTimeReason : null;
    }

    /// <summary>
    /// A format <c>start_time</c> within this of zero counts as zero (T-190). Exact assumes the probe's keyframe times and
    /// ffmpeg's <c>-ss</c> offsets coincide, which holds only when the format starts at 0; a millisecond is the mp4/mkv
    /// timestamp rounding, an MPEG-TS starts near 1.4 s and a negative composition offset about -21 ms.
    /// </summary>
    internal static readonly TimeSpan StartTimeTolerance = TimeSpan.FromMilliseconds(1);

    /// <summary>
    /// Resolve the encoder of <paramref name="info"/>'s picture and the codec of the sound the cut keeps, or explain why this
    /// source cannot be smart-cut. A null result means the caller MUST fall back to the lossless cut —
    /// never guess an encoder, because a mismatch surfaces as a corrupt or failed concat.
    ///
    /// <para>This is the ONE predicate that decides whether Exact really runs for a source (G-059): the engine falls back
    /// on it, and the Bulk Cut row evaluates it on its own probed <see cref="MediaInfo"/> to decide, before Run, whether
    /// it shows the snapped cut and the reason (T-189) — so the row and the run never disagree.</para>
    ///
    /// <para>A source with a subtitle, a data track or a cover picture (<see cref="MediaInfo.ExtraStreams"/>) is refused here too,
    /// LAST (T-238): the head leg and the end trim (T-224) both get <see cref="ExtraStreamsReason"/>, and every older reason is still
    /// reported as itself.</para>
    ///
    /// <para><paramref name="sourcePath"/> and <paramref name="outputPath"/> (T-190, third pass) are the names the cut will
    /// read and write: the container the head and the final get comes from the OUTPUT extension, which the probed
    /// <paramref name="info"/> cannot see (<see cref="UnsupportedFileNameReason"/>). The engine passes both; the Bulk row
    /// passes its source's name, because its output keeps the extension. Both are optional so a caller with only a probe
    /// result still gets the container-level answer.</para>
    /// </summary>
    public static bool TryResolveEncoders(
        MediaInfo info,
        out string? videoEncoder,
        out string? audioCodec,
        out string? reason,
        string? sourcePath = null,
        string? outputPath = null)
    {
        ArgumentNullException.ThrowIfNull(info);
        videoEncoder = null;
        audioCodec = null;
        reason = null;

        // ffprobe names both .mkv and .webm "matroska,webm". Such a file is refused at the end (MatroskaUnsupportedReason), after
        // the codecs: a codec Exact cannot reproduce is reported as itself.
        var matroska = info.Container.Contains("matroska", StringComparison.OrdinalIgnoreCase);

        // The time base (T-190). Keyframe times and the concat demuxer's inpoint are absolute source timestamps, but the
        // head's -ss is an offset from the format start_time: with a start_time that is not zero (MPEG-TS and AVCHD start
        // near 1.4 s, a negative one is real too) the head and the kept part would overlap by it. Checked on the absolute
        // value, first, because it holds for every codec. The video stream's own start is NOT read: a file whose video
        // starts one AAC frame after its audio (the app's own Join output) joins correctly (SPEC-001 I68). A Matroska/WebM
        // file is left to the container reason below, which names its file type: an ffmpeg-made one starts below zero
        // (-21 ms) and would otherwise be told about timestamps.
        if (!matroska && info.StartTime.Duration() > StartTimeTolerance)
        {
            reason = NonZeroStartTimeReason;
            return false;
        }

        if (info.HasVideo)
        {
            var codec = info.VideoStreams[0].CodecName;
            if (UnsupportedVideoCodecs.TryGetValue(codec, out var unsupported))
            {
                reason = unsupported;
                return false;
            }

            if (!VideoEncoders.TryGetValue(codec, out var enc))
            {
                reason = $"no known encoder for video codec '{codec}'";
                return false;
            }

            videoEncoder = enc;

            // T-202: the AV1 head is 8 or 10 bit 4:2:0 whatever the source is.
            if (string.Equals(codec, "av1", StringComparison.OrdinalIgnoreCase)
                && !Av1PixelFormats.Contains(info.VideoStreams[0].PixFmt, StringComparer.OrdinalIgnoreCase))
            {
                videoEncoder = null;
                reason = Av1PixelFormatReason;
                return false;
            }
        }

        if (info.HasAudio)
        {
            // T-344: every sound track is copied, so every one is asked, not only the first.
            if (info.AudioStreams.FirstOrDefault(a => !CopiedSoundCodecs.Contains(a.CodecName)) is { } unproven)
            {
                videoEncoder = null;
                reason = UnprovenSoundReason(unproven.CodecName);
                return false;
            }

            audioCodec = info.AudioStreams[0].CodecName;
        }

        if (!info.HasVideo && !info.HasAudio)
        {
            reason = "the source has no video or audio streams";
            return false;
        }

        // The container (T-190, second pass; AVI, T-202; ASF, T-337) and the file names (third pass). See MatroskaUnsupportedReason,
        // AviUnsupportedReason, WmvUnsupportedReason and UnsupportedFileNameReason.
        var containerReason = matroska
            ? MatroskaUnsupportedReason
            : string.Equals(info.Container, "avi", StringComparison.OrdinalIgnoreCase)
                ? AviUnsupportedReason
                : SplitArgsBuilder.IsAsfContainer(info.Container) ? WmvUnsupportedReason
                : UnsupportedFileNameReason(sourcePath) ?? UnsupportedFileNameReason(outputPath);
        if (containerReason is not null)
        {
            videoEncoder = null;
            audioCodec = null;
            reason = containerReason;
            return false;
        }

        // T-238: a stream that is neither picture nor sound (a subtitle, a data track, a cover picture) is not reproduced by the head
        // and not carried by the concat. Last, so every other reason (the time base, a codec, the file type) is still reported as
        // itself, and the head leg, the end trim and the Bulk Cut row all answer from this one predicate.
        if (info.ExtraStreams > 0)
        {
            videoEncoder = null;
            audioCodec = null;
            reason = ExtraStreamsReason;
            return false;
        }

        return true;
    }

    /// <summary>
    /// True for an H.264 head written into an MXF file from a source without B-frames (T-351, SPEC-001 I72). ffmpeg's MXF
    /// writer gets the times of B-frames wrong: <c>veryfast</c>'s own made a cut reported Done print "non monotonically
    /// increasing dts" lines on a full decode, over a source that prints none. A source that has B-frames keeps them in its
    /// head: it prints those lines before any cut, and a head without them over such a copied part printed twenty times as
    /// many. A source whose <see cref="StreamInfo.VideoDelay"/> is unknown keeps the head it had.
    /// </summary>
    private static bool NeedsHeadWithoutBFrames(MediaInfo info, string headPath) =>
        info.VideoStreams[0].VideoDelay == 0
        && string.Equals(Path.GetExtension(headPath), ".mxf", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The head fragment: <c>[start, end)</c> with its picture re-encoded to match the source so it can be concatenated
    /// with the source's own packets from the boundary keyframe. Its sound tracks are copied, each as the source has it
    /// (T-331): on a joint they only keep the head's stream layout the source's, so the concat matches stream to stream,
    /// and <see cref="JointCopy"/> takes the sound from the source; on a re-encode with no copied part the head IS the result.
    /// Either way they keep nothing from before the start: sound kept there shifts the joint by its length. Uses an INPUT seek (<c>-ss</c> BEFORE <c>-i</c>, T-191): with
    /// ffmpeg's default <c>accurate_seek</c> the demuxer jumps to the keyframe before <c>start</c>, the decoder drops the frames
    /// before it, and the fragment begins on the exact requested frame, so the decode is bounded by one GOP wherever in the file
    /// the cut is. For a CLOSED-GOP source those are the same frames an output seek gives (proven against the old output-seek
    /// args, frame by frame, at Starts from 3 frames before a key frame to 3 after and everywhere else tried; the audio has the
    /// same packets and first timestamp, its samples may differ by AAC quantisation). A source whose key frames have LEADING
    /// pictures - B-frames displayed before the key frame that need the GOP before it: an open GOP, MPEG-4 part 2 with B-frames -
    /// is not the same when the Start is a frame or two before a key frame: the seek lands on that key frame by its decoding time,
    /// cannot decode those B-frames, and the head holds fewer frames, starting late, or none, with exit code 0.
    /// <see cref="SmartCutEngine"/> compares the head with the source and falls back (SPEC-001 I46). The output seek this replaced (<c>-ss</c> AFTER <c>-i</c>) decoded every frame from the start of the file up to <c>start</c>
    /// and discarded it: measured by the bench <c>smart</c> scenario in one run, a 1.5 s head took 2.4 s (94 MB read) at an intro
    /// of 10.5 s, 14.5 s (769 MB, 89% of the file) at 104.5 s of the 2-minute 4K file and 66.5 s (3.9 GB, 91%) at 540.5 s of the
    /// 10-minute one, against 1.5 s, 1.5 s and 2.8 s (24 MB each) for the input seek. <c>-t</c> stays an output duration.
    /// </summary>
    public static FfmpegArgs HeadReencode(
        string inputPath,
        TimeSpan start,
        TimeSpan end,
        MediaInfo info,
        string videoEncoder,
        string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(info);

        var duration = end - start;
        if (duration < TimeSpan.Zero)
        {
            duration = TimeSpan.Zero;
        }

        var args = FfmpegArgs.ForFfmpeg().Raw("-y");

        // T-202: encode the pictures as they are coded and keep the source's display rotation. ffmpeg auto-rotates what it
        // decodes, so a phone's portrait video became upright pictures forced back into the coded size with no rotation, and
        // every copied frame after the joint showed sideways.
        if (info.HasVideo)
        {
            args.Raw("-noautorotate");
        }

        // INPUT seek (T-191): the demuxer jumps to the keyframe before `start`, the decoder drops frames until `start`
        // (accurate_seek is ffmpeg's default), and the output starts at EXACTLY `start` - decoding one GOP at most.
        args.Raw("-ss", SplitPlanner.ToFfmpegSeconds(start))
            .Input(inputPath)
            .Raw("-t", SplitPlanner.ToFfmpegSeconds(duration))
            .Raw("-map", "0");

        if (info.HasVideo)
        {
            args.Raw("-c:v", videoEncoder);

            // T-192 (libx264) and T-332 (libvpx-vp9): the head is at most one GOP, so its speed and its quality matter and its size
            // does not. Every other encoder keeps its defaults.
            if (string.Equals(videoEncoder, "libx264", StringComparison.Ordinal))
            {
                args.Raw("-preset", X264HeadPreset, "-crf", X264HeadCrf.ToString(System.Globalization.CultureInfo.InvariantCulture));
                if (NeedsHeadWithoutBFrames(info, outputPath))
                {
                    args.Raw("-bf", "0");
                }
            }
            else if (string.Equals(videoEncoder, "libvpx-vp9", StringComparison.Ordinal))
            {
                args.Raw("-deadline", "good", "-cpu-used", Vp9HeadCpuUsed.ToString(System.Globalization.CultureInfo.InvariantCulture), "-row-mt", "1");
                args.Raw("-crf", Vp9HeadCrf.ToString(System.Globalization.CultureInfo.InvariantCulture), "-b:v", "0");
            }

            // Reproduce the source's pixel format + resolution so the concat demuxer accepts the join.
            var v = info.VideoStreams[0];
            if (!string.IsNullOrWhiteSpace(v.PixFmt))
            {
                args.Raw("-pix_fmt", v.PixFmt!);
            }

            if (v.Width is { } w && v.Height is { } h && w > 0 && h > 0)
            {
                args.Raw("-s", $"{w}x{h}");
            }
        }

        // T-331: one codec, rate and channel count for every track turned a second track that differs into packets declared as
        // the first's. -copypriorss 0: the input seek reads from the keyframe before `start`, and none of that sound is kept.
        if (info.HasAudio)
        {
            args.Raw("-c:a", "copy", "-copypriorss", "0");
        }

        return args.Output(outputPath);
    }

    /// <summary>
    /// The joint of a head re-encode (T-331): the picture from the concat of <paramref name="listFilePath"/> (the head, then the
    /// source from the boundary keyframe), the sound from the source itself over the kept range, every stream copied.
    ///
    /// <code>
    /// -y -f concat -safe 0 -i &lt;list&gt; -ss &lt;start&gt; [-t &lt;length&gt;] -i &lt;source&gt; -map 0:0 -map 1:1 … -c copy -copypriorss 0 -map_chapters -1 &lt;output&gt;
    /// </code>
    ///
    /// <para><b>Why not the concat's own sound.</b> The concat demuxer hands over the second file's sound packets from before its
    /// <c>inpoint</c>, which repeat what the head's sound already covered: every codec had about 0.1 s of sound written twice right
    /// after the joint. The MP4 muxer squeezes those packets' durations to nothing for AAC, so only AC-3 and E-AC-3, whose packets
    /// state their own length, showed it as an overlap. One continuous read of the source has no joint to get wrong.</para>
    ///
    /// <para>The maps are by stream index, in the source's order: the head is written with the source's layout, so index
    /// <c>n</c> of the concat is stream <c>n</c> of the source. <c>-copypriorss 0</c> drops the packets the seek reads before
    /// <paramref name="start"/>, so the sound begins with the first packet at or after it, at most one audio frame late. No
    /// chapters are written, as the concat alone wrote none.</para>
    /// </summary>
    public static FfmpegArgs JointCopy(
        string listFilePath, string sourcePath, TimeSpan start, TimeSpan? length, MediaInfo info, string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(listFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(info);

        var args = FfmpegArgs.ForFfmpeg()
            .Raw("-y")
            .Raw("-f", "concat")
            .Raw("-safe", "0")
            .Input(listFilePath)
            .Raw("-ss", SplitPlanner.ToFfmpegSeconds(start));
        if (length is { } l)
        {
            args.Raw("-t", SplitPlanner.ToFfmpegSeconds(l));
        }

        args.Input(sourcePath);

        foreach (var stream in info.VideoStreams.Concat(info.AudioStreams).OrderBy(s => s.Index))
        {
            var input = stream.IsAudio ? 1 : 0;
            args.Raw("-map", string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{input}:{stream.Index}"));
        }

        return args
            .Raw("-c", "copy")
            .Raw("-copypriorss", "0")
            .Raw("-map_chapters", "-1")
            .Output(outputPath);
    }

    /// <summary>
    /// The concat list of the joint (T-190): the re-encoded head, then the SOURCE ITSELF from the boundary keyframe.
    ///
    /// <code>
    /// file '&lt;head&gt;'
    /// duration &lt;HeadEnd − Start&gt;
    /// file '&lt;source&gt;'
    /// inpoint &lt;HeadEnd&gt;
    /// outpoint &lt;End&gt;          (only when the kept range has an end)
    /// </code>
    ///
    /// <para><c>HeadEnd</c> is by construction a keyframe (SPEC-001 I41), so the demuxer's seek to <c>inpoint</c> lands on it
    /// and no frame before it is copied; <c>inpoint</c> and <c>outpoint</c> are absolute source timestamps, the time base of
    /// the probe's keyframe list. The head's <c>duration</c> is exactly <paramref name="headDuration"/>
    /// (<c>HeadEnd − Start</c>), whatever the head's container duration says, which fixes where
    /// the source leg starts. Seconds are formatted by <see cref="SplitPlanner.ToFfmpegSeconds"/> and paths are quoted by
    /// <see cref="JoinArgsBuilder.QuoteConcatPath"/>, the way Join's own list is; Join's <c>RenderConcatList</c> is
    /// untouched. The command that reads it is <see cref="JointCopy"/> (for a source with no sound, the unchanged
    /// <see cref="JoinArgsBuilder.ConcatCopy"/>), so it still satisfies <see cref="JoinArgsBuilder.SatisfiesCopyInvariant"/>.</para>
    /// </summary>
    public static string RenderJointList(
        string headPath, TimeSpan headDuration, string sourcePath, TimeSpan headEnd, TimeSpan? end)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(headPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        var lines = new List<string>(5)
        {
            $"file {JoinArgsBuilder.QuoteConcatPath(Path.GetFullPath(headPath))}",
            $"duration {SplitPlanner.ToFfmpegSeconds(headDuration)}",
            $"file {JoinArgsBuilder.QuoteConcatPath(Path.GetFullPath(sourcePath))}",
            $"inpoint {SplitPlanner.ToFfmpegSeconds(headEnd)}",
        };

        if (end is { } e)
        {
            lines.Add($"outpoint {SplitPlanner.ToFfmpegSeconds(e)}");
        }

        return string.Join("\n", lines) + "\n";
    }

    /// <summary>
    /// The concat list of a cut that only trims the end (T-224): the joint list without its head - the SOURCE ITSELF from the
    /// keyframe the cut starts on to the requested end.
    ///
    /// <code>
    /// file '&lt;source&gt;'
    /// inpoint &lt;keyframe&gt;
    /// outpoint &lt;End&gt;
    /// </code>
    ///
    /// <para>Seconds and quoting are the joint list's (<see cref="SplitPlanner.ToFfmpegSeconds"/>,
    /// <see cref="JoinArgsBuilder.QuoteConcatPath"/>), and the command that reads it is the same
    /// <see cref="JoinArgsBuilder.ConcatCopy"/>. <paramref name="inpoint"/> is a keyframe by construction (the planner found the
    /// start on one), so nothing before it is copied.</para>
    /// </summary>
    public static string RenderEndTrimList(string sourcePath, TimeSpan inpoint, TimeSpan outpoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);

        return string.Join(
            "\n",
            $"file {JoinArgsBuilder.QuoteConcatPath(Path.GetFullPath(sourcePath))}",
            $"inpoint {SplitPlanner.ToFfmpegSeconds(inpoint)}",
            $"outpoint {SplitPlanner.ToFfmpegSeconds(outpoint)}") + "\n";
    }

    /// <summary>
    /// The end trim of an MP4 or QuickTime source as one input seek with a video decoding-time bound (T-280, SPEC-001 I71 / I75), in
    /// place of <see cref="RenderEndTrimList"/>'s concat, a stream copy:
    ///
    /// <code>
    /// -y -ss &lt;seek&gt; -i &lt;source&gt; -map 0 -c copy -copypriorss 0 -t &lt;duration&gt; [-bsf:v noise=drop=gte((dts-startdts)*tb\,X)] &lt;output&gt;
    /// </code>
    ///
    /// <para>The concat decides on decoding times twice, and on a burst-style file (a screen recording: short bursts of frames, long idle
    /// stretches) both go wrong: it ends the whole file at the first packet of ANY stream whose decoding time reaches the end, so it copies
    /// the next burst's first packets (decoded before the end) or stops before the burst's last frames are read; and the MP4 demuxer starts
    /// the other streams at the keyframe's decoding time, 9 s early on the fixture. Here <c>-copypriorss 0</c> drops the sound shown before
    /// the keyframe, <c>-t</c> ends the sound, and the <c>noise</c> bitstream filter drops every video packet whose decoding time, counted
    /// from the first copied packet's (the keyframe's), is at or past X (<see cref="EndTrimBound.DropFrom"/>). No
    /// <c>-avoid_negative_ts</c>: <c>make_zero</c> moved the picture 9.07 s after the sound again.</para>
    ///
    /// <para><paramref name="seek"/> is the keyframe minus the format start (I16) and <paramref name="duration"/> the end minus the keyframe
    /// (I17); both are clamped at zero and written by <see cref="SplitPlanner.ToFfmpegSeconds"/>. X is in seconds, invariant culture, six
    /// decimals, and the filter is ONE token whose comma is escaped for the bitstream-filter parser. A null <paramref name="dropFrom"/> (the
    /// file ends before any packet that must be dropped) writes no <c>-bsf:v</c>. The tokens satisfy
    /// <see cref="SplitArgsBuilder.SatisfiesCopyInvariant"/>, which the engine asserts before the run.</para>
    ///
    /// <para><b>The seek starts <see cref="EndTrimSeekLead"/> before the keyframe (T-280 review rounds 1 and 2).</b> <c>-copypriorss 0</c> drops every
    /// packet shown before the seek point, and the video stream waits for a keyframe, so a keyframe that sits even one tick before
    /// <c>-ss</c> is dropped with its whole GOP and <c>-t</c> ends before the next one: the file had no picture and the cut was Done. That
    /// happens whenever the written <c>-ss</c> lands above the keyframe's real time, which six decimals do on a timescale finer than a
    /// microsecond: measured at 10 MHz (100 ns, Windows Media Foundation's unit, so a Windows screen recording's), the keyframe at
    /// 2.0666669 s was written 2.066667, and the cut held sound only (a video-only source: an empty file with no stream, exit code 0); 1 MHz
    /// and 90 kHz were right at every keyframe. So <c>-ss</c> is the seek floored to the microsecond less 2 ms, under one frame interval,
    /// never above the keyframe however its time was rounded, and never below 0. Why 2 ms and not 1: the MP4 muxer writes the keyframe's
    /// offset into the part as an empty edit in whole milliseconds, rounded down; at 1/15360 (ffmpeg's x264 default at 30 fps) 1 ms is
    /// 15.36 ticks, which rounds to no empty edit and a first edit whose media time is 15 ticks before the keyframe, so every later open of
    /// the part printed "Missing key frame"; 2 ms leaves a whole millisecond after that rounding on 600, 15360, 90 kHz and 10 MHz, and the
    /// first edit names the keyframe on all four (review round 2). It is also no shorter than the probe's 2 ms landing tolerance. Nothing earlier is copied: the video still starts at the
    /// keyframe, the first keyframe at or after the seek point (so <c>startdts</c>, and X, are unchanged), and the sound starts at most 2 ms
    /// before it. <c>-t</c> runs from the written seek point to the same end, so it is <paramref name="duration"/> plus what the seek point
    /// was moved back by.</para>
    /// </summary>
    public static FfmpegArgs EndTrimSeek(string sourcePath, TimeSpan seek, TimeSpan duration, TimeSpan? dropFrom, string outputPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var at = seek > TimeSpan.Zero ? seek : TimeSpan.Zero;
        var floored = TimeSpan.FromTicks(at.Ticks - (at.Ticks % TicksPerMicrosecond));
        var written = floored > EndTrimSeekLead ? floored - EndTrimSeekLead : TimeSpan.Zero;
        var length = (duration > TimeSpan.Zero ? duration : TimeSpan.Zero) + (at - written);

        var args = FfmpegArgs.ForFfmpeg()
            .Raw("-y")
            .Raw("-ss", SplitPlanner.ToFfmpegSeconds(written))
            .Input(sourcePath)
            .Raw("-map", "0")
            .Raw("-c", "copy")
            .Raw("-copypriorss", "0")
            .Raw("-t", SplitPlanner.ToFfmpegSeconds(length));

        if (dropFrom is { } x)
        {
            args.Raw("-bsf:v", EndTrimDropFilter(x));
        }

        return args.Output(outputPath);
    }

    /// <summary>
    /// How far before the keyframe <see cref="EndTrimSeek"/> starts its seek (T-280 review rounds 1 and 2): 2 ms, under one frame interval,
    /// and a whole millisecond after the MP4 muxer rounds the keyframe's offset down on the common video timescales.
    /// </summary>
    public static readonly TimeSpan EndTrimSeekLead = TimeSpan.FromMilliseconds(2);

    private const long TicksPerMicrosecond = TimeSpan.TicksPerMillisecond / 1000;

    /// <summary>The <c>noise</c> bitstream filter of <see cref="EndTrimSeek"/>: <c>noise=drop=gte((dts-startdts)*tb\,X)</c>, X to six decimals.</summary>
    internal static string EndTrimDropFilter(TimeSpan dropFrom) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"noise=drop=gte((dts-startdts)*tb\\,{dropFrom.TotalSeconds:0.000000})");
}
