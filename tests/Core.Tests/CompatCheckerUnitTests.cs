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
        return new MediaInfo(TimeSpan.FromSeconds(5), "mov,mp4,m4a,3gp,3g2,mj2", videos, new[] { Audio() with { Index = sound } });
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
