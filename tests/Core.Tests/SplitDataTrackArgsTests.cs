using FluentAssertions;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>T-391 (SPEC-001 I88): which tracks a part leaves out, and how each split command says so to ffmpeg.</summary>
public sealed class SplitDataTrackArgsTests
{
    private static MediaInfo Info(params (int Index, string Type, string Tag)[] unreadable) => new(
        TimeSpan.FromSeconds(12),
        "mov,mp4,m4a,3gp,3g2,mj2",
        Array.Empty<StreamInfo>(),
        Array.Empty<StreamInfo>(),
        UnreadableExtras: unreadable
            .Select(t => new StreamInfo(t.Index, "unknown", t.Type, null, null, null, null, null, null, CodecTag: t.Tag))
            .ToList());

    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(".mp4", true)]
    [InlineData(".MP4", true)]
    [InlineData(".m4v", true)]
    [InlineData(".3gp", true)]
    [InlineData(".3g2", true)]
    [InlineData(".f4v", true)]
    [InlineData(".mkv", true)]
    [InlineData(".webm", true)]
    [InlineData(".m2ts", true)]
    [InlineData(".mpg", true)]
    [InlineData(".mpeg", true)]
    [InlineData(".vob", true)]
    [InlineData(".ts", false)]
    [InlineData(".mts", false)]
    [InlineData(".avi", false)]
    [InlineData(".flv", false)]
    public void Only_an_output_whose_writer_refuses_a_data_track_leaves_it_out(string extension, bool leftOut)
    {
        SplitArgsBuilder.LeftOutTracks(Info((2, "data", "tmcd"), (3, "data", "mebx")), extension)
            .Should().Equal(leftOut ? new[] { 2, 3 } : Array.Empty<int>());
    }

    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(".mov")]
    [InlineData(".MOV")]
    public void QuickTime_keeps_the_timecode_track_and_leaves_out_the_others(string extension)
    {
        SplitArgsBuilder.LeftOutTracks(Info((2, "data", "tmcd"), (3, "data", "mebx")), extension).Should().Equal(3);
    }

    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void Only_data_tracks_of_no_known_codec_are_left_out()
    {
        SplitArgsBuilder.LeftOutTracks(Info((2, "subtitle", "xxxx"), (3, "data", "tmcd")), ".mp4").Should().Equal(3);
        SplitArgsBuilder.LeftOutTracks(Info(), ".mp4").Should().BeEmpty();
        SplitArgsBuilder.LeftOutTracks(Info() with { UnreadableExtras = null }, ".mp4").Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I92 - a DVD's navigation track, which ffmpeg knows, is left out but where the part's writer takes it.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(".vob", true)]
    [InlineData(".VOB", true)]
    [InlineData(".mpg", true)]
    [InlineData(".mpeg", true)]
    [InlineData(".mp4", true)]
    [InlineData(".mov", true)]
    [InlineData(".mkv", true)]
    [InlineData(".m2ts", true)]
    [InlineData(".ts", false)]
    [InlineData(".TS", false)]
    [InlineData(".mts", false)]
    [InlineData(".m2t", false)]
    [InlineData(".avi", true)]
    public void A_dvds_navigation_track_stays_only_where_the_writer_takes_it(string extension, bool leftOut)
    {
        var nav = new StreamInfo(0, "dvd_nav_packet", "data", null, null, null, null, null, null);
        var info = Info() with { OtherTracks = new[] { nav } };

        SplitArgsBuilder.LeftOutTracks(info, extension).Should().Equal(leftOut ? new[] { 0 } : Array.Empty<int>());
    }

    private static readonly int[] Two = { 2 };

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void The_muxer_command_leaves_the_track_out_and_asks_for_no_timecode_track()
    {
        var args = SplitArgsBuilder.SegmentMuxer("in.mp4", new[] { S(4) }, "part%03d.mp4", TimeSpan.Zero, leftOut: Two).ToList();

        args.Should().ContainInConsecutiveOrder("-map", "0", "-map", "-0:2", "-c", "copy");
        args.Should().ContainInConsecutiveOrder("-segment_format_options", "write_tmcd=0");
        args.Should().NotContain("-write_tmcd");
    }

    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void The_part_commands_leave_the_track_out_and_ask_for_no_timecode_track()
    {
        var plain = SplitArgsBuilder.PerSegment("in.mp4", S(4), S(8), TimeSpan.Zero, "out.mp4", leftOut: Two).ToList();
        var seek = SplitArgsBuilder.PerSegmentSeek("in.mp4", S(4), S(3.9), S(8), false, TimeSpan.Zero, "out.mp4", leftOut: Two).ToList();

        foreach (var args in new[] { plain, seek })
        {
            args.Should().ContainInConsecutiveOrder("-map", "0", "-map", "-0:2", "-c", "copy");
            args.Should().ContainInConsecutiveOrder("-write_tmcd", "0");
        }
    }

    // A part that takes its other tracks from a side file maps only picture and sound from the source, so there is nothing to
    // take back; the side file is where the track is left out.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void With_a_side_file_the_track_is_left_out_of_the_side_file()
    {
        var side = new SideStreams("side.mp4", TimeSpan.Zero, new[] { 0, 1 }, Matroska: false);

        var part = SplitArgsBuilder.PerSegmentSeek(
            "in.mp4", S(4), S(3.9), S(8), false, TimeSpan.Zero, "out.mp4", side: side, leftOut: Two).ToList();
        var file = SplitArgsBuilder.SideStreamsFile("in.mp4", "side.mp4", matroska: false, Two).ToList();

        part.Should().ContainInConsecutiveOrder("-map", "0:0", "-map", "0:1", "-map", "1", "-c", "copy");
        part.Should().NotContain("-0:2");
        part.Should().ContainInConsecutiveOrder("-write_tmcd", "0");
        file.Should().ContainInConsecutiveOrder("-map", "-0:a", "-map", "-0:2");
    }

    // Another writer knows no such option, and the segment muxer refuses one its muxer does not know; QuickTime keeps the source's
    // own timecode track.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(".mkv")]
    [InlineData(".m2ts")]
    [InlineData(".mov")]
    public void Only_an_mp4_writer_is_told_about_timecode_tracks(string extension)
    {
        var muxer = SplitArgsBuilder.SegmentMuxer("in" + extension, new[] { S(4) }, "part%03d" + extension, TimeSpan.Zero, leftOut: Two)
            .ToList();
        var part = SplitArgsBuilder.PerSegment("in" + extension, S(4), null, TimeSpan.Zero, "out" + extension, leftOut: Two).ToList();

        muxer.Should().ContainInConsecutiveOrder("-map", "-0:2").And.NotContain("write_tmcd=0");
        part.Should().ContainInConsecutiveOrder("-map", "-0:2").And.NotContain("-write_tmcd");
    }

    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void With_nothing_to_leave_out_the_commands_are_the_ones_of_before()
    {
        var none = Array.Empty<int>();

        SplitArgsBuilder.SegmentMuxer("in.mp4", new[] { S(4) }, "part%03d.mp4", TimeSpan.Zero, leftOut: none).ToList()
            .Should().Equal(SplitArgsBuilder.SegmentMuxer("in.mp4", new[] { S(4) }, "part%03d.mp4", TimeSpan.Zero).ToList());
        SplitArgsBuilder.PerSegment("in.mp4", S(4), S(8), TimeSpan.Zero, "out.mp4", leftOut: none).ToList()
            .Should().Equal(SplitArgsBuilder.PerSegment("in.mp4", S(4), S(8), TimeSpan.Zero, "out.mp4").ToList());
        SplitArgsBuilder.SideStreamsFile("in.mp4", "side.mp4", matroska: false, none).ToList()
            .Should().Equal(SplitArgsBuilder.SideStreamsFile("in.mp4", "side.mp4", matroska: false).ToList());
    }

    private static readonly int[] Unheard = { 1 };

    // serves-spec: SPEC-001#I91 - T-441: every part command takes the unread sound out of its -map 0. It is no data track, so an
    // MP4 writer is told nothing about timecode tracks, whatever the file's name.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void Every_part_command_leaves_an_unread_sound_out()
    {
        var muxer = SplitArgsBuilder.SegmentMuxer("in.mp4", new[] { S(4) }, "part%03d.mp4", TimeSpan.Zero, unheard: Unheard).ToList();
        var plain = SplitArgsBuilder.PerSegment("in.mp4", S(4), S(8), TimeSpan.Zero, "out.mp4", unheard: Unheard).ToList();
        var seek = SplitArgsBuilder.PerSegmentSeek("in.mp4", S(4), S(3.9), S(8), false, TimeSpan.Zero, "out.mp4", unheard: Unheard)
            .ToList();
        var asf = SplitArgsBuilder.PerSegmentFromBefore("in.wmv", S(4), S(8), TimeSpan.Zero, "out.wmv", S(2), Unheard).ToList();

        foreach (var args in new[] { muxer, plain, seek, asf })
        {
            args.Should().ContainInConsecutiveOrder("-map", "0", "-map", "-0:1", "-c", "copy");
            args.Should().NotContain("-write_tmcd").And.NotContain("write_tmcd=0");
        }
    }

    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void A_data_track_and_an_unread_sound_are_both_left_out()
    {
        var args = SplitArgsBuilder.PerSegment("in.mp4", S(4), S(8), TimeSpan.Zero, "out.mp4", leftOut: Two, unheard: Unheard).ToList();

        args.Should().ContainInConsecutiveOrder("-map", "0", "-map", "-0:2", "-map", "-0:1", "-c", "copy");
        args.Should().ContainInConsecutiveOrder("-write_tmcd", "0");
    }

    private static MediaInfo Sounds(params string[] codecs) => new(
        TimeSpan.FromSeconds(12),
        "mov,mp4,m4a,3gp,3g2,mj2",
        Array.Empty<StreamInfo>(),
        codecs.Select((codec, i) => new StreamInfo(i + 1, codec, "audio", null, null, null, 48000, 1, null)).ToList());

    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void Only_beside_a_readable_sound_is_an_unread_one_left_out()
    {
        Sounds("aac", "unknown").UnreadSoundsBesideReadable.Should().Equal(2);
        Sounds("unknown", "aac", "unknown").UnreadSoundsBesideReadable.Should().Equal(1, 3);
        Sounds("unknown").UnreadSoundsBesideReadable.Should().BeEmpty();
        Sounds("unknown", "unknown").UnreadSoundsBesideReadable.Should().BeEmpty();
        Sounds("aac").UnreadSoundsBesideReadable.Should().BeEmpty();
        Sounds().UnreadSoundsBesideReadable.Should().BeEmpty();
    }

    private const string Mov = "mov,mp4,m4a,3gp,3g2,mj2";

    // serves-spec: SPEC-001#I91 - T-441 review: a sound ffmpeg copies whole into a file of its own kind, without knowing it, is
    // kept there. Only where the writer refuses it or loses what it needs is it left out.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(Mov, ".mp4", "apac", true)]
    [InlineData(Mov, ".mkv", "apac", true)]
    [InlineData(Mov, ".ts", "apac", true)]
    [InlineData(Mov, ".mov", "apac", true)]
    [InlineData(Mov, ".MOV", "APAC", true)]
    [InlineData(Mov, ".mov", "zzzz", false)]
    [InlineData(Mov, ".mp4", "zzzz", true)]
    [InlineData(Mov, ".avi", "apac", true)] // a QuickTime file named .avi: the AVI writer refuses it
    [InlineData("avi", ".avi", "[18][77][0][0]", false)]
    [InlineData("avi", ".AVI", "[18][77][0][0]", false)]
    [InlineData("avi", ".mp4", "[18][77][0][0]", true)]
    [InlineData("avi", ".mov", "[18][77][0][0]", true)]
    [InlineData("asf", ".wmv", "[18][77][0][0]", false)]
    [InlineData("asf", ".asf", "[18][77][0][0]", false)]
    [InlineData("avi", ".wmv", "[18][77][0][0]", false)] // a file named for the other of the two
    [InlineData("asf", ".avi", "[18][77][0][0]", false)]
    [InlineData("asf", ".mp4", "[18][77][0][0]", true)]
    [InlineData("matroska,webm", ".mkv", "[0][0][0][0]", true)]
    public void A_sound_is_left_out_only_where_the_part_cannot_take_it(string container, string extension, string tag, bool leftOut)
    {
        var info = new MediaInfo(
            TimeSpan.FromSeconds(12),
            container,
            Array.Empty<StreamInfo>(),
            new[]
            {
                new StreamInfo(1, "aac", "audio", null, null, null, 48000, 1, null),
                new StreamInfo(2, "unknown", "audio", null, null, null, 48000, 1, null, CodecTag: tag),
            });

        SplitArgsBuilder.LeftOutSounds(info, extension).Should().Equal(leftOut ? new[] { 2 } : Array.Empty<int>());
    }
}
