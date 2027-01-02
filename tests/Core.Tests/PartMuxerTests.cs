using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>T-346 (SPEC-001 I95): which muxer writes a part of a source whose tracks the name's own cannot hold. No binary.</summary>
public sealed class PartMuxerTests
{
    private static MediaInfo Info(params string[] codecs) => InContainer("mov,mp4,m4a,3gp,3g2,mj2", codecs);

    /// <summary>A stream per word, <c>type:codec</c> or <c>type:codec:tag</c>; <c>cover</c> is a cover picture.</summary>
    private static MediaInfo InContainer(string container, params string[] codecs)
    {
        var video = new List<StreamInfo>();
        var audio = new List<StreamInfo>();
        var others = new List<StreamInfo>();
        var unreadable = new List<StreamInfo>();
        var covers = 0;
        for (var i = 0; i < codecs.Length; i++)
        {
            var words = codecs[i].Split(':');
            var type = words[0] == "cover" ? "video" : words[0];
            var stream = new StreamInfo(
                i, words[1], type, null, null, null, null, null, null,
                CodecTag: words.Length > 2 ? words[2] : null, IsCoverPicture: words[0] == "cover");
            if (type == "video")
            {
                video.Add(stream);
                covers += words[0] == "cover" ? 1 : 0;
            }
            else if (type == "audio")
            {
                audio.Add(stream);
            }
            else
            {
                others.Add(stream);
                if (words[1] == "unknown")
                {
                    unreadable.Add(stream);
                }
            }
        }

        return new MediaInfo(
            TimeSpan.FromSeconds(12), container, video, audio, ExtraStreams: others.Count + covers,
            UnreadableExtras: unreadable, OtherTracks: others);
    }

    [Theory]
    [InlineData(".mp4", "video:h264 audio:aac audio:eac3", null)]
    [InlineData(".m4v", "video:h264 audio:aac audio:ac3 subtitle:mov_text:tx3g", null)]
    [InlineData(".3gp", "video:h263 audio:amr_nb", null)]
    [InlineData(".mov", "video:prores audio:pcm_s16le", null)]
    [InlineData(".m4v", "video:h264 audio:aac audio:eac3", "mp4")]
    [InlineData(".M4V", "video:h264 audio:mp3", "mp4")]
    [InlineData(".m4v", "video:hevc audio:aac", "mp4")]
    [InlineData(".3gp", "video:h264 audio:opus", "mp4")]
    [InlineData(".3gp", "video:h264 audio:ac3", "mp4")]
    [InlineData(".f4v", "video:h264 audio:ac3", "mp4")]
    [InlineData(".mov", "video:h264 audio:opus", "mp4")]
    [InlineData(".mp4", "video:h264 audio:amr_nb", "mov")] // MP4's muxer holds no AMR
    [InlineData(".m4v", "video:h264 audio:aac video:mjpeg audio:wmav1", "mov")]
    [InlineData(".mp4", "video:prores audio:pcm_s16le", "mov")]
    [InlineData(".m4v", "video:h264 audio:aac subtitle:eia_608", "mov")]
    [InlineData(".mkv", "video:vp8 audio:opus", null)] // outside the MP4 family: ffmpeg's own
    [InlineData(".avi", "video:h264 audio:truehd", null)]
    [InlineData(".m4v", "video:h264 audio:somethingnew", null)] // not measured: nothing changes for it
    public void TheNamesOwnMuxerIsKept_UnlessItCannotHoldATrack(string extension, string tracks, string? forced)
    {
        var muxer = PartMuxer.For(Info(tracks.Split(' ')), extension);

        muxer.Refusal.Should().BeNull();
        muxer.Forced.Should().Be(forced);
        muxer.WrittenAs.Should().Be(forced is null ? extension : "." + forced);
    }

    [Theory]
    [InlineData(".mp4", "video:h264 audio:truehd", true)]
    [InlineData(".m4v", "video:h264 audio:truehd", true)]
    [InlineData(".mkv", "video:h264 audio:truehd", false)]
    [InlineData(".mp4", "video:h264 audio:aac", false)]
    public void TrueHd_IsWrittenByMp4_WithStrictness(string extension, string tracks, bool experimental) =>
        PartMuxer.For(Info(tracks.Split(' ')), extension).Experimental.Should().Be(experimental);

    [Theory]
    [InlineData(".mp4", 11025, null, true)]
    [InlineData(".mp4", 16000, null, false)]
    [InlineData(".m4v", 11025, "mp4", true)]
    [InlineData(".f4v", 8000, null, true)]
    [InlineData(".mov", 11025, null, false)]
    public void Mp3Under16Kilohertz_IsWrittenByMp4_WithStrictness(string extension, int rate, string? forced, bool strict)
    {
        var info = Info("video:h264", "audio:mp3");
        var muxer = PartMuxer.For(info with { AudioStreams = new[] { info.AudioStreams[0] with { SampleRate = rate } } }, extension);

        muxer.Forced.Should().Be(forced);
        muxer.Experimental.Should().Be(strict);
    }

    [Fact]
    public void VorbisOutOfAnMp4_IsTakenByMp4Only()
    {
        var info = Info("video:h264", "audio:vorbis:mp4a");

        PartMuxer.For(info, ".mov").Forced.Should().Be("mp4");
        PartMuxer.For(Info("video:h264", "audio:vorbis"), ".mov").Forced.Should().BeNull();
    }

    [Theory]
    [InlineData(".mov", "video:h264 audio:opus data:unknown:tmcd", true)] // the MP4 muxer would make one from the picture's tag
    [InlineData(".mov", "video:h264 audio:opus", false)]
    [InlineData(".mov", "video:h264 audio:aac data:unknown:tmcd", false)] // QuickTime's own keeps it
    public void AForcedMp4_MakesNoTimecodeTrack_WhereADataTrackIsLeftOut(string extension, string tracks, bool said)
    {
        var args = PartMuxer.For(Info(tracks.Split(' ')), extension)
            .Apply(FfmpegArgs.ForFfmpeg().Input("in").Raw("-c", "copy").Output("out" + extension));

        string.Join(" ", args.ToList()).Contains("-write_tmcd 0", StringComparison.Ordinal).Should().Be(said);
    }

    [Theory]
    [InlineData(".mp4", "", null)]
    [InlineData(".m4v", "2", null)]
    [InlineData(".mov", "2", null)]
    [InlineData(".3gp", "2", null)]
    [InlineData(".mkv", "", null)]
    public void AChapterTrack_IsLeftToTheMuxersOwn_ExceptMp4s(string extension, string leftOut, string? forced)
    {
        var muxer = PartMuxer.For(Info("video:h264", "audio:aac", "data:bin_data:text"), extension);

        string.Join(",", muxer.ChapterTracks).Should().Be(leftOut);
        muxer.Forced.Should().Be(forced);
    }

    [Fact]
    public void AChapterTrack_BesideAForcedMp4_IsLeftOutToo()
    {
        var muxer = PartMuxer.For(Info("video:h264", "audio:eac3", "data:bin_data:text"), ".m4v");

        muxer.Forced.Should().Be("mp4");
        muxer.ChapterTracks.Should().Equal(2);
    }

    [Theory]
    [InlineData(".m4v", "video:h264 audio:eac3 data:unknown:tmcd", "mp4")] // the timecode is left out (I88), not held against MP4
    [InlineData(".mov", "video:h264 audio:aac data:unknown:tmcd", null)] // QuickTime keeps it
    [InlineData(".m4v", "video:h264 audio:aac data:bin_data:gpmd", "mp4")] // a GoPro's data track
    [InlineData(".mp4", "video:h264 audio:aac data:dvd_nav_packet", null)] // left out (I92)
    public void ATrackThePartIsWrittenWithout_IsNotHeldAgainstTheMuxer(string extension, string tracks, string? forced) =>
        PartMuxer.For(Info(tracks.Split(' ')), extension).Forced.Should().Be(forced);

    [Theory]
    [InlineData(".m4v", "video:h264 audio:aac audio:eac3 cover:mjpeg", false)] // MP4's muxer keeps a cover
    [InlineData(".m4v", "video:h264 audio:aac subtitle:eia_608 cover:mjpeg", true)] // only QuickTime's holds the captions
    [InlineData(".mov", "video:h264 audio:aac cover:mjpeg", false)] // QuickTime's own name: as before
    public void ACoverPicture_IsSaidWhereTheMuxerChosenDropsIt(string extension, string tracks, bool lost) =>
        PartMuxer.For(Info(tracks.Split(' ')), extension).LosesCover.Should().Be(lost);

    [Theory]
    [InlineData(".mp4", "video:vp8 audio:aac", "The VP8 picture (track 1) cannot be written into a file ending in .mp4")]
    [InlineData(".MP4", "video:h264 subtitle:subrip", "The SubRip subtitle (track 2) cannot be written into a file ending in .mp4")]
    [InlineData(".mp4", "video:h264 audio:opus audio:pcm_mulaw", "The µ-law sound (track 3) cannot be written")]
    [InlineData(".m4v", "video:vp8 attachment:ttf", "The VP8 picture (track 1) and the TTF attachment (track 2) cannot be written")]
    [InlineData(".m4v", "video:vp8 audio:eac3", "The VP8 picture (track 1) cannot be written")] // the MP4 muxer takes the E-AC-3
    public void WhereNoMuxerHoldsTheTracks_TheRefusalNamesThem(string extension, string tracks, string said)
    {
        var muxer = PartMuxer.For(Info(tracks.Split(' ')), extension);

        muxer.Refusal.Should().StartWith(said).And.EndWith("so this video cannot be cut.");
    }

    [Fact]
    public void AMatroskaUnderAnotherName_IsToldItsOwn() =>
        PartMuxer.For(InContainer("matroska,webm", "video:vp8"), ".mp4").Refusal
            .Should().EndWith("This file is a Matroska video under another name: name it .mkv to cut it.");

    [Fact]
    public void Apply_PutsTheOptionsAheadOfTheOutput()
    {
        var muxer = PartMuxer.For(Info("video:h264", "audio:truehd", "data:bin_data:text"), ".m4v");
        var args = FfmpegArgs.ForFfmpeg().Input("in").Raw("-map", "0", "-c", "copy").Output("out.m4v");

        muxer.Apply(args).ToList().Should().Equal(
            "-hide_banner", "-nostdin", "-i", "in", "-map", "0", "-c", "copy", "-map", "-0:2", "-f", "mp4", "-strict", "-2", "out.m4v");
    }

    [Fact]
    public void Apply_TakesTheChapterTrackBackOut_AndAddsNothingElse()
    {
        var muxer = PartMuxer.For(Info("video:h264", "audio:aac", "data:bin_data:text"), ".mov");
        var args = FfmpegArgs.ForFfmpeg().Input("in").Raw("-map", "0", "-c", "copy").Output("out.mov");

        muxer.Apply(args).ToList().Should().Equal(
            "-hide_banner", "-nostdin", "-i", "in", "-map", "0", "-c", "copy", "-map", "-0:2", "out.mov");
    }

    [Fact]
    public void TheSegmentMuxer_NamesTheMuxerOfEachPart_AndGivesItItsOptionsInOne()
    {
        var args = SplitArgsBuilder.SegmentMuxer(
            "in.m4v", new[] { TimeSpan.FromSeconds(4) }, "part%03d.m4v", TimeSpan.Zero, leftOut: new[] { 3 },
            segmentFormat: "mp4", experimental: true).ToList();

        var tokens = string.Join(" ", args);
        tokens.Should().Contain("-map 0 -map -0:3 -c copy -f segment -segment_format mp4 -segment_format_options write_tmcd=0:strict=-2");
        SplitArgsBuilder.SatisfiesCopyInvariant(args).Should().BeTrue();
    }

    // The safety net of the frame-exact cut: no file made by ffmpeg reaches it, so the probe is scripted.
    [Fact]
    public async Task AnExactCut_OfTracksNoMuxerCanHold_FallsBackWithTheReason_AndRunsNothing()
    {
        var input = Path.Combine(Path.GetTempPath(), "vsj-t346-" + Guid.NewGuid().ToString("N") + ".mp4");
        await File.WriteAllTextAsync(input, "x");
        try
        {
            var video = new StreamInfo(0, "h264", "video", 320, 240, "yuv420p", null, null, "1/15360", AvgFrameRate: 30, Profile: "High");
            var info = new MediaInfo(
                TimeSpan.FromSeconds(12), "mov,mp4,m4a,3gp,3g2,mj2", new[] { video },
                new[]
                {
                    new StreamInfo(1, "opus", "audio", null, null, null, 48000, 2, "1/48000"),
                    new StreamInfo(2, "pcm_mulaw", "audio", null, null, null, 48000, 2, "1/48000"),
                });
            var runner = new RecordingTimingRunner();
            var probe = new FixedInfoProbe(info, new[] { TimeSpan.Zero, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8) });

            var result = await new SmartCutEngine(runner, probe).CutAsync(
                input, TimeSpan.FromSeconds(3.3), null, input + ".out.mp4");

            result.FellBack.Should().BeTrue();
            result.FallbackReason.Should().Be(SmartCutEngine.TrackNotHeldReason);
            runner.Runs.Should().BeEmpty();
        }
        finally
        {
            File.Delete(input);
        }
    }
}
