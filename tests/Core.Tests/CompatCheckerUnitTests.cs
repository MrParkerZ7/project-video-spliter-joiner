using FluentAssertions;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// Unit tests for the PURE concat-compatibility comparison — hand-built
/// <see cref="MediaInfo"/> / <see cref="StreamInfo"/>, no ffmpeg. Confirms identical inputs
/// are compatible and each differing field (resolution, pix_fmt, codec, audio) yields a
/// mismatch naming the offending clip.
/// </summary>
public class CompatCheckerUnitTests
{
    private static StreamInfo Video(int w = 1920, int h = 1080, string codec = "h264", string pix = "yuv420p", string tb = "1/30") =>
        new(0, codec, "video", w, h, pix, null, null, tb);

    private static StreamInfo Audio(string codec = "aac", int sampleRate = 48000, int channels = 2) =>
        new(1, codec, "audio", null, null, null, sampleRate, channels, "1/48000");

    private static MediaInfo Clip(StreamInfo? video = null, StreamInfo? audio = null, double dur = 5.0)
    {
        var v = video is null ? Array.Empty<StreamInfo>() : new[] { video };
        var a = audio is null ? Array.Empty<StreamInfo>() : new[] { audio };
        return new MediaInfo(TimeSpan.FromSeconds(dur), "mov,mp4,m4a,3gp,3g2,mj2", v, a);
    }

    /// <summary>A clip as the probe lists it, its picture first whatever place a cover is stored in.</summary>
    private static MediaInfo Stored(int picture, int sound, int? cover)
    {
        var video = Video() with { Index = picture };
        var videos = cover is { } at
            ? new[] { video, new StreamInfo(at, "mjpeg", "video", 160, 120, "yuvj420p", null, null, "1/90000", IsCoverPicture: true) }
            : new[] { video };
        // Every place up to the last one named holds a track: what is neither the picture nor the sound is a cover or a data track.
        var others = Math.Max(Math.Max(picture, sound), cover ?? 0) + 1 - 2;
        return new MediaInfo(
            TimeSpan.FromSeconds(5), "mov,mp4,m4a,3gp,3g2,mj2", videos, new[] { Audio() with { Index = sound } }, default, others);
    }

    /// <summary>
    /// A clip as the probe lists it, from its tracks in the order it stores them: <c>v</c> the video, <c>a</c> a sound, <c>c</c> a JPEG
    /// cover, <c>p</c> a PNG cover, <c>m</c> a second video in MJPEG (a cover an earlier join wrote as video), <c>s</c> a subtitle,
    /// <c>f</c> an attached font, <c>h</c> a chapter track, <c>d</c> another data track (a timecode, a split part's chapter text), <c>b</c>
    /// an AC-3 sound, <c>r</c> a sound at 22050 Hz, <c>n</c> a mono sound, <c>x</c> a 5.1 sound, <c>q</c> a 5.1 AC-3 sound, <c>k</c> a
    /// stereo PCM sound, <c>l</c> a mono one, <c>w</c> an MPEG-4 video, <c>y</c> a smaller MPEG-4 video, <c>z</c> a smaller H.264 one.
    /// </summary>
    private static MediaInfo Laid(string tracks)
    {
        var videos = new List<StreamInfo>();
        var sounds = new List<StreamInfo>();
        var others = new List<StreamInfo>();
        var extra = 0;
        for (var i = 0; i < tracks.Length; i++)
        {
            switch (tracks[i])
            {
                case 'v':
                    videos.Add(Video() with { Index = i });
                    break;
                case 'a':
                    sounds.Add(Audio() with { Index = i });
                    break;
                case 'c' or 'p':
                    videos.Add(new StreamInfo(
                        i, tracks[i] == 'c' ? "mjpeg" : "png", "video", 160, 120, "yuvj420p", null, null, "1/90000", IsCoverPicture: true));
                    extra++; // the probe counts a cover among the tracks that are neither the picture nor a sound
                    break;
                case 'm':
                    videos.Add(Video(codec: "mjpeg") with { Index = i });
                    break;
                case 'w':
                    videos.Add(Video(codec: "mpeg4") with { Index = i });
                    break;
                case 'y' or 'z':
                    videos.Add(Video(640, 480, tracks[i] == 'y' ? "mpeg4" : "h264") with { Index = i });
                    break;
                case 'b' or 'r' or 'n' or 'x' or 'q' or 'k' or 'l':
                    var (name, rate, channels) = tracks[i] switch
                    {
                        'b' => ("ac3", 48000, 2),
                        'r' => ("aac", 22050, 2),
                        'n' => ("aac", 48000, 1),
                        'x' => ("aac", 48000, 6),
                        'q' => ("ac3", 48000, 6),
                        'k' => ("pcm_s16le", 48000, 2),
                        _ => ("pcm_s16le", 48000, 1),
                    };
                    sounds.Add(Audio(name, rate, channels) with { Index = i });
                    break;
                default:
                    var (codec, type, tag) = tracks[i] switch
                    {
                        's' => ("mov_text", "subtitle", "tx3g"),
                        'f' => ("ttf", "attachment", null),
                        'h' => ("bin_data", "data", "text"),
                        _ => ("bin_data", "data", "gpmd"),
                    };
                    others.Add(new StreamInfo(i, codec, type, null, null, null, null, null, "1/1000", CodecTag: tag));
                    extra++;
                    break;
            }
        }

        return new MediaInfo(
            TimeSpan.FromSeconds(5), "mov,mp4,m4a,3gp,3g2,mj2", videos.OrderBy(v => v.IsCoverPicture).ToList(), sounds, default, extra,
            OtherTracks: others);
    }

    // serves-spec: SPEC-003 - T-343: the concat demuxer matches streams by their place, so where a clip holds a cover, a picture or a
    // sound at another place would be joined into the wrong track and reported done.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData(1, 2, 0, 0, 1, null, false)] // cover first, then plain
    [InlineData(0, 1, null, 1, 2, 0, false)] // plain, then cover first
    [InlineData(0, 1, 2, 1, 2, 0, false)] // cover last, then cover first
    [InlineData(0, 2, 1, 0, 1, null, false)] // a cover between the picture and the sound
    [InlineData(0, 1, null, 0, 1, 2, true)] // plain, then cover last
    [InlineData(0, 1, 2, 0, 1, null, true)] // cover last, then plain
    [InlineData(1, 2, 0, 1, 2, 0, true)] // cover first, twice
    [InlineData(1, 2, 0, 1, 2, null, false)] // cover first, then another track where that cover is
    [InlineData(1, 2, null, 1, 2, 0, false)] // another track first, then a cover where that track is
    public void ACover_AmongTheStreams_NeedsThePictureAndTheSoundAtClipOnesPlaces(
        int picture1, int sound1, int? cover1, int picture2, int sound2, int? cover2, bool compatible)
    {
        var report = CompatChecker.Compare(new[] { Stored(picture1, sound1, cover1), Stored(picture2, sound2, cover2) });

        report.Compatible.Should().Be(compatible, string.Join("; ", report.Mismatches.Select(m => m.Detail)));
        if (!compatible)
        {
            report.Mismatches.Should().ContainSingle().Which.Should().Match<Mismatch>(m => m.Field == "track_positions" && m.Detail.Contains("clip 2"));
        }
    }

    // serves-spec: SPEC-003 - T-343: the concat demuxer puts a later clip's track into the track clip 1 has at that place, so where a
    // cover is involved, a picture or a sound keeps its place, a subtitle and a cover never take each other's, and two covers at one
    // place are of one codec. A chapter or font track sends nothing, so it spoils no track; a data track where a cover stored last is
    // does no harm; an attached font cannot take a cover.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("cva", "ava", "track_positions")] // a sound into the cover's track
    [InlineData("cva", "sva", "track_positions")] // a subtitle into the cover's track
    [InlineData("sva", "cva", "track_positions")] // a cover into the subtitle's track
    [InlineData("vac", "vaa", "track_positions")] // a second sound into the cover's track
    [InlineData("vac", "vas", "track_positions")] // a subtitle into the cover's track, after the picture and the sound
    [InlineData("vas", "vac", "track_positions")] // a cover into the subtitle's track, after the picture and the sound
    [InlineData("vaac", "vac", "track_positions")] // a cover into the second sound's track
    [InlineData("cva", "pva", "cover_codec")] // a PNG into a JPEG cover's track
    [InlineData("vac", "vap", "cover_codec")]
    [InlineData("cva", "cva", null)]
    [InlineData("vac", "vac", null)]
    [InlineData("vac", "va", null)] // the later clip has no track there
    [InlineData("va", "vac", null)] // clip 1 has no track there, so the cover is not copied
    [InlineData("vaac", "va", null)] // the second sound only ends early, as it does with no cover
    [InlineData("va", "vaac", null)]
    [InlineData("vac", "vad", null)] // a data track where clip 1 has its cover, stored last
    [InlineData("vad", "vac", null)]
    [InlineData("vac", "vadc", null)]
    [InlineData("vadc", "vaddc", null)]
    [InlineData("vadc", "vas", null)] // a data track and a subtitle: not this check's business
    [InlineData("cva", "dva", "track_positions")] // a data track where a cover is stored first
    [InlineData("dva", "cva", "track_positions")]
    [InlineData("vac", "vaf", null)] // a font, or a chapter track, sends nothing
    [InlineData("vac", "vah", null)]
    [InlineData("vah", "vac", null)]
    [InlineData("vafc", "vaffc", null)]
    [InlineData("vaac", "vah", null)] // the second sound only ends early
    [InlineData("vaac", "vaf", null)]
    [InlineData("vac", "vfa", "track_positions")] // the sound moved past the font, into no track
    [InlineData("vaac", "vad", "track_positions")] // a data track's packets into the second sound
    [InlineData("vaf", "vac", "track_positions")] // ffmpeg cannot write a cover into a font's track
    [InlineData("vam", "vac", null)] // an earlier join or split wrote its cover as a video
    [InlineData("vac", "vam", null)]
    [InlineData("vam", "vap", "cover_codec")]
    [InlineData("mva", "cva", null)] // an earlier join wrote a cover stored first as a video, still first
    [InlineData("cva", "mva", null)]
    [InlineData("cvas", "cvahs", "track_positions")] // the subtitle moved past a chapter track
    public void ACover_AmongTheTracks_NeverTakesOrGivesTheTrackOfAnotherThatItWouldSpoil(string first, string second, string? refusal)
    {
        var report = CompatChecker.Compare(new[] { Laid(first), Laid(second) });

        report.Mismatches.Select(m => m.Field).Should().Equal(refusal is null ? Array.Empty<string>() : new[] { refusal });
        report.Mismatches.Where(m => !m.Detail.Contains("clip 2")).Should().BeEmpty();
    }

    // serves-spec: SPEC-003 - T-388: the concat demuxer matches tracks by place with or without a cover. A picture or a sound at
    // another place is refused; a subtitle or a second sound beyond clip 1's tracks is not.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("va", "av", "track_positions")] // sound stored ahead of the video
    [InlineData("av", "va", "track_positions")]
    [InlineData("av", "av", null)] // both store their sound first
    [InlineData("vsa", "va", "track_positions")] // the sound into the subtitle's track
    [InlineData("va", "vsa", "track_positions")]
    [InlineData("vda", "va", "track_positions")] // the sound into a data track
    [InlineData("vas", "vaa", "track_positions")] // a second sound into the subtitle's track
    [InlineData("vah", "vaa", "track_positions")] // a second sound into the chapter track
    [InlineData("va", "vaa", null)] // a track to spare
    [InlineData("va", "vas", null)]
    [InlineData("vaa", "va", null)] // the second sound only ends early
    [InlineData("vas", "va", null)]
    [InlineData("vaa", "vas", "track_positions")] // a subtitle into the second sound's track
    [InlineData("vah", "va", null)]
    [InlineData("va", "vah", null)]
    [InlineData("vaa", "vah", null)] // a chapter track sends nothing
    [InlineData("vas", "vad", null)] // neither is a picture or a sound
    [InlineData("vas", "vaf", null)] // a font sends nothing
    [InlineData("vaf", "vas", "track_positions")] // ffmpeg cannot write a subtitle into a font's track
    [InlineData("vaf", "vad", "track_positions")]
    [InlineData("vaf", "vaf", null)]
    [InlineData("vaf", "va", null)]
    [InlineData("vaa", "vab", "audio_track")] // a second sound of another codec, written into the first clip's second track
    [InlineData("vab", "vaa", "audio_track")]
    [InlineData("vaa", "var", "audio_track")] // or of another sample rate
    [InlineData("vaa", "van", null)] // AAC mono and stereo decode in one track
    [InlineData("vaa", "vax", "audio_track")] // but not AAC 5.1 and stereo
    [InlineData("vak", "val", "audio_track")] // nor PCM of another channel count
    [InlineData("vab", "vaq", null)] // AC-3 decodes across channel counts
    [InlineData("vwa", "vya", "video_track")] // a further MPEG-4 video of another size
    [InlineData("vva", "vza", null)] // a further H.264 one of another size decodes
    [InlineData("mva", "mwa", "codec")] // a cover an earlier join wrote as video, stored first: the picture behind it is compared
    [InlineData("mva", "mva", null)]
    [InlineData("vab", "vab", null)]
    [InlineData("va", "vab", null)] // clip 1 has no track there
    [InlineData("va", "vb", "audio_codec")] // the first sound is told once, by its own check
    [InlineData("vva", "vwa", "video_track")] // a second video of another codec
    [InlineData("vva", "vva", null)]
    [InlineData("va", "wa", "codec")] // the first video is told once, by its own check
    public void WithNoCover_APictureOrASound_KeepsClipOnesPlace(string first, string second, string? refusal)
    {
        var report = CompatChecker.Compare(new[] { Laid(first), Laid(second) });

        report.Mismatches.Select(m => m.Field).Should().Equal(refusal is null ? Array.Empty<string>() : new[] { refusal });
        report.Mismatches.Where(m => !m.Detail.Contains("clip 2") || m.Detail.Contains("cover")).Should().BeEmpty();
    }

    // serves-spec: SPEC-003 - T-388: a clip that lacks the picture or the sound is told once, not again for its places.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("va", "a", "video_presence")]
    [InlineData("va", "v", "audio_presence")]
    public void AClipWithoutThePictureOrTheSound_IsNotAlsoRefusedForItsPlaces(string first, string second, string refusal)
    {
        var report = CompatChecker.Compare(new[] { Laid(first), Laid(second) });

        report.Mismatches.Select(m => m.Field).Should().Equal(refusal);
    }

    // serves-spec: SPEC-003 - T-388: the tracks of later clips beyond clip 1's are told apart, so the join can leave them out.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData(false, "va", "vas", "vaa")] // a subtitle and a sound at one place
    [InlineData(false, "va", "vaa", "vas")]
    [InlineData(false, "va", "va", "vaf", "vas")] // a font and a subtitle
    [InlineData(true, "va", "vas", "vas")] // the same track in both
    [InlineData(true, "va", "vaa", "va")] // only one clip has a track to spare
    [InlineData(true, "vaa", "vas", "vaa")] // the place is clip 1's own: the check above judges it
    [InlineData(true, "va", "vas")]
    public void SpareTracks_AgreeOnlyWhereLaterClipsHoldTheSameOne(bool agree, params string[] clips)
    {
        CompatChecker.SpareTracksCollide(clips.Select(Laid).ToArray()).Should().Be(!agree);
    }

    [Fact]
    public void IdenticalVideoClips_AreCompatible()
    {
        var report = CompatChecker.Compare(new[] { Clip(Video()), Clip(Video()), Clip(Video()) });

        report.Compatible.Should().BeTrue();
        report.Mismatches.Should().BeEmpty();
    }

    [Fact]
    public void DifferingWidth_ProducesResolutionMismatch_NamingClip2()
    {
        var report = CompatChecker.Compare(new[] { Clip(Video(1920, 1080)), Clip(Video(1280, 720)) });

        report.Compatible.Should().BeFalse();
        report.Mismatches.Should().ContainSingle(m => m.Field == "resolution");
        report.Mismatches.Single(m => m.Field == "resolution").Detail
            .Should().Contain("clip 2").And.Contain("1280x720").And.Contain("1920x1080");
    }

    [Fact]
    public void DifferingPixFmt_ProducesPixFmtMismatch()
    {
        var report = CompatChecker.Compare(new[] { Clip(Video(pix: "yuv420p")), Clip(Video(pix: "yuv444p")) });

        report.Compatible.Should().BeFalse();
        report.Mismatches.Should().Contain(m => m.Field == "pix_fmt" && m.Detail.Contains("yuv444p"));
    }

    [Fact]
    public void DifferingVideoCodec_ProducesCodecMismatch()
    {
        var report = CompatChecker.Compare(new[] { Clip(Video(codec: "h264")), Clip(Video(codec: "hevc")) });

        report.Compatible.Should().BeFalse();
        report.Mismatches.Should().Contain(m => m.Field == "codec" && m.Detail.Contains("hevc"));
    }

    [Fact]
    public void DifferingAudioSampleRate_ProducesAudioMismatch()
    {
        var report = CompatChecker.Compare(new[]
        {
            Clip(Video(), Audio(sampleRate: 48000)),
            Clip(Video(), Audio(sampleRate: 44100)),
        });

        report.Compatible.Should().BeFalse();
        report.Mismatches.Should().Contain(m => m.Field == "audio_sample_rate" && m.Detail.Contains("44100"));
    }

    [Fact]
    public void AudioPresenceDifference_IsAMismatch()
    {
        var report = CompatChecker.Compare(new[]
        {
            Clip(Video(), Audio()),
            Clip(Video()), // no audio
        });

        report.Compatible.Should().BeFalse();
        report.Mismatches.Should().Contain(m => m.Field == "audio_presence");
    }

    [Fact]
    public void IdenticalVideoAndAudio_AreCompatible()
    {
        var report = CompatChecker.Compare(new[]
        {
            Clip(Video(), Audio()),
            Clip(Video(), Audio()),
        });

        report.Compatible.Should().BeTrue();
    }

    [Fact]
    public void EmptyList_IsRejected_NoCrash()
    {
        var report = CompatChecker.Compare(Array.Empty<MediaInfo>());

        report.Compatible.Should().BeFalse();
        report.Mismatches.Should().ContainSingle(m => m.Field == "input_count");
    }

    [Fact]
    public void SingleInput_IsSelfCompatible()
    {
        var report = CompatChecker.Compare(new[] { Clip(Video()) });

        report.Compatible.Should().BeTrue();
        report.Mismatches.Should().BeEmpty();
    }

    [Fact]
    public void MultipleDifferingFields_ReportEachMismatch()
    {
        // clip 2 differs in resolution AND pix_fmt AND codec.
        var report = CompatChecker.Compare(new[]
        {
            Clip(Video(1920, 1080, "h264", "yuv420p")),
            Clip(Video(1280, 720, "hevc", "yuv444p")),
        });

        report.Compatible.Should().BeFalse();
        report.Mismatches.Should().Contain(m => m.Field == "resolution");
        report.Mismatches.Should().Contain(m => m.Field == "pix_fmt");
        report.Mismatches.Should().Contain(m => m.Field == "codec");
    }

    // ---- todo-automate gap coverage (SPEC-003) ----

    // SPEC-003#I9 — a video time-base difference yields a "time_base" mismatch.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public void DifferingTimeBase_ProducesTimeBaseMismatch()
    {
        var report = CompatChecker.Compare(new[] { Clip(Video(tb: "1/30")), Clip(Video(tb: "1/25")) });

        report.Compatible.Should().BeFalse();
        report.Mismatches.Should().Contain(m => m.Field == "time_base");
    }

    // SPEC-003#I10 — a video-stream presence difference yields a "video_presence" mismatch.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public void VideoPresenceDifference_IsAMismatch()
    {
        // Reference has video+audio; clip 2 is audio-only → the video presence differs.
        var report = CompatChecker.Compare(new[] { Clip(Video(), Audio()), Clip(audio: Audio()) });

        report.Compatible.Should().BeFalse();
        report.Mismatches.Should().Contain(m => m.Field == "video_presence");
    }

    // SPEC-003#I11 — an audio-codec difference yields an "audio_codec" mismatch.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public void DifferingAudioCodec_ProducesAudioCodecMismatch()
    {
        var report = CompatChecker.Compare(new[]
        {
            Clip(Video(), Audio(codec: "aac")),
            Clip(Video(), Audio(codec: "mp3")),
        });

        report.Compatible.Should().BeFalse();
        report.Mismatches.Should().Contain(m => m.Field == "audio_codec" && m.Detail.Contains("mp3"));
    }

    // SPEC-003#I13 — an audio channel-count difference yields an "audio_channels" mismatch.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public void DifferingAudioChannels_ProducesAudioChannelsMismatch()
    {
        var report = CompatChecker.Compare(new[]
        {
            Clip(Video(), Audio(channels: 2)),
            Clip(Video(), Audio(channels: 6)),
        });

        report.Compatible.Should().BeFalse();
        report.Mismatches.Should().Contain(m => m.Field == "audio_channels");
    }

    // SPEC-003#I17 — stream-field string comparisons are case-insensitive, so clips differing only in
    // case (codec/pix_fmt/audio-codec) are Compatible.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public void CaseOnlyFieldDifferences_AreCompatible()
    {
        var reference = Clip(Video(codec: "H264", pix: "YUV420P"), Audio(codec: "AAC"));
        var other = Clip(Video(codec: "h264", pix: "yuv420p"), Audio(codec: "aac"));

        var report = CompatChecker.Compare(new[] { reference, other });

        report.Compatible.Should().BeTrue("codec/pix_fmt/audio-codec comparisons are OrdinalIgnoreCase");
        report.Mismatches.Should().BeEmpty();
    }
}
