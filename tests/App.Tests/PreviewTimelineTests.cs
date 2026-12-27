using System;
using System.Collections.Generic;
using FluentAssertions;
using VideoSplitJoiner.App.Media;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-284 — how long the preview's timeline is, and what a playhead past the picture does. The figures are the ones
/// measured in FFME 7.0.361-beta.1 on the bundled ffmpeg: it reports a file's picture length as its natural duration,
/// and it can neither seek nor play past the last picture frame.
/// </summary>
public class PreviewTimelineTests
{
    private const int AttachedPicture = 0x400;

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    // What FFmpeg reports for a stream that carries no duration of its own (Matroska): AV_NOPTS_VALUE, a huge negative.
    private static readonly TimeSpan NoValue = TimeSpan.MinValue;

    private static PreviewStream Video(double start, double length, int disposition = 0, string? tag = null) =>
        Stream("video", start, length, disposition, tag);

    private static PreviewStream Audio(double start, double length, string? tag = null) =>
        Stream("audio", start, length, 0, tag);

    private static PreviewStream Stream(string kind, double start, double length, int disposition, string? tag) =>
        new(kind, double.IsNaN(start) ? NoValue : S(start), double.IsNaN(length) ? NoValue : S(length), disposition,
            30, tag is null ? null : new Dictionary<string, string> { ["DURATION"] = tag });

    private static PreviewTimeline Open(double natural, double container, params PreviewStream[] streams) =>
        OpenAt(0, natural, container, streams);

    private static PreviewTimeline OpenAt(double containerStart, double natural, double container, params PreviewStream[] streams)
    {
        var timeline = new PreviewTimeline();
        timeline.Open(S(natural), S(containerStart), S(container), streams);
        return timeline;
    }

    [Theory]
    [InlineData(1.000, 1.500, 0.000, 1.500)]   // the plain control: picture 1.0 s, sound 1.5 s
    [InlineData(1.000, 1.516, 0.007, 1.509)]   // T-280's burst part: sound 0.007 - 1.516 s
    public void Sound_outlasting_the_picture_makes_the_timeline_the_container_length(
        double picture, double container, double audioStart, double audioLength)
    {
        var timeline = Open(picture, container, Video(0, picture), Audio(audioStart, audioLength));

        timeline.Duration.Should().Be(S(container));
        timeline.PictureEnd.Should().Be(S(picture));
    }

    [Fact]
    public void Matroska_reads_each_stream_length_from_its_DURATION_tag()
    {
        var timeline = Open(8.023, 8.023,
            Video(0.023, double.NaN, tag: "00:00:02.023000000"),
            Audio(0, double.NaN, tag: "00:00:08.000000000"));

        timeline.Duration.Should().Be(S(8.023));
        timeline.PictureEnd.Should().Be(S(2.023));
    }

    [Theory]
    [InlineData("00:00:02", 2.0)]              // no fraction
    [InlineData("00:00:02.5", 2.5)]            // a short one
    [InlineData(" 00:00:02.023000000 ", 2.023)]
    [InlineData("00:00:00.000000000", null)]   // says nothing
    [InlineData("two seconds", null)]
    [InlineData("10675199.02:48:05", null)]    // beyond any file: adding a start to it would overflow
    [InlineData("", null)]
    public void A_DURATION_tag_is_read_as_the_streams_end(string tag, double? end)
    {
        var timeline = Open(8, 8, Video(0, double.NaN, tag: tag), Audio(0, 8));

        timeline.PictureEnd.Should().Be(end is { } e ? S(e) : null);
    }

    [Theory]
    [InlineData(3.000, 3.000)]   // end together
    [InlineData(3.000, 3.040)]   // an AAC frame or two of overhang is not a tail
    [InlineData(3.000, 3.100)]   // the threshold itself
    [InlineData(3.000, 1.000)]   // sound shorter than the picture
    public void A_file_whose_sound_does_not_outlast_the_picture_previews_as_before(double picture, double sound)
    {
        var timeline = Open(picture, Math.Max(picture, sound), Video(0, picture), Audio(0, sound));

        timeline.Duration.Should().Be(S(picture));
        timeline.PictureEnd.Should().BeNull();
    }

    [Fact]
    public void The_longest_of_several_sound_tracks_decides()
    {
        var timeline = Open(3, 9, Video(0, 3), Audio(0, 3), Audio(0, 9));

        timeline.Duration.Should().Be(S(9));
        timeline.PictureEnd.Should().Be(S(3));
    }

    [Fact]
    public void Mkvmerge_writes_its_DURATION_tag_as_a_length_so_the_start_is_added()
    {
        var video = new PreviewStream("video", S(2), NoValue, 0, 30, new Dictionary<string, string>
        {
            ["DURATION-eng"] = "00:00:03.000000000",
            ["_STATISTICS_TAGS-eng"] = "BPS DURATION",
        });

        var timeline = Open(10, 10, video, Audio(0, 10));

        timeline.PictureEnd.Should().Be(S(5));
    }

    [Theory]
    [InlineData("libebml v1.4.4 + libmatroska v1.7.1", 61.0)]   // mkvmerge: a length, so a picture starting at 1 s ends at 61 s
    [InlineData(null, 61.0)]                                    // no writer named: the statistics marker decides
    [InlineData("Lavf61.7.103", 60.0)]                          // an FFmpeg copy keeps the marker and rewrites the tag as an end
    public void A_plain_DURATION_beside_the_statistics_marker_is_read_by_who_wrote_the_file(string? writer, double pictureEnd)
    {
        var video = new PreviewStream("video", S(1), NoValue, 0, 30, new Dictionary<string, string>
        {
            ["DURATION"] = "00:01:00.000000000",
            ["_STATISTICS_TAGS"] = "BPS DURATION",
        });
        var timeline = new PreviewTimeline();

        timeline.Open(S(90), TimeSpan.Zero, S(90), new[] { video, Audio(0, 90) }, writer);

        timeline.PictureEnd.Should().Be(S(pictureEnd));
    }

    [Fact]
    public void A_stream_copy_keeps_the_old_mkvmerge_tag_beside_the_new_one_which_wins()
    {
        // FFmpeg (this app's Split and Join) copies the source's DURATION-eng and writes its own DURATION after it.
        var video = new PreviewStream("video", TimeSpan.Zero, NoValue, 0, 30, new Dictionary<string, string>
        {
            ["DURATION-eng"] = "00:00:30.000000000",
            ["_STATISTICS_TAGS-eng"] = "BPS DURATION",
            ["DURATION"] = "00:01:00.000000000",
        });

        var timeline = Open(60.9, 60.9, video, Audio(0, 60.9));

        timeline.PictureEnd.Should().Be(S(60));
    }

    [Theory]
    [InlineData(30, 0.900)]   // the grab's usual 100 ms
    [InlineData(5, 0.700)]    // a frame lasts 200 ms: back off a frame and a half
    [InlineData(0, 0.900)]    // no rate given
    public void A_still_of_the_last_frame_is_asked_for_early_enough_to_find_one(double fps, double expected)
    {
        var video = new PreviewStream("video", TimeSpan.Zero, S(1), 0, fps, null);

        var timeline = Open(1, 1.5, video, Audio(0, 1.5));

        timeline.LastFrameAt.Should().Be(S(expected));
    }

    [Fact]
    public void An_ordinary_file_names_no_last_frame()
    {
        Open(3, 3, Video(0, 3), Audio(0, 3)).LastFrameAt.Should().BeNull();
    }

    [Fact]
    public void A_longer_subtitle_track_is_not_a_sound_tail()
    {
        var timeline = Open(3, 10, Video(0, 3), Audio(0, 3), Stream("subtitle", 0, 10, 0, null));

        timeline.Duration.Should().Be(S(3));
        timeline.PictureEnd.Should().BeNull();
    }

    [Fact]
    public void A_file_with_no_sound_previews_as_before()
    {
        var timeline = Open(3, 10, Video(0, 3), Stream("data", 0, 10, 0, null));

        timeline.Duration.Should().Be(S(3));
        timeline.PictureEnd.Should().BeNull();
    }

    [Fact]
    public void Cover_art_is_not_the_picture()
    {
        // FFME makes the sound the main stream for a still picture, so it already plays to the end.
        var timeline = Open(200, 200, Video(0, 0.04, AttachedPicture), Audio(0, 200));

        timeline.Duration.Should().Be(S(200));
        timeline.PictureEnd.Should().BeNull();
    }

    [Fact]
    public void Stream_lengths_that_cannot_be_read_leave_the_preview_as_before()
    {
        var timeline = Open(8.023, 8.023, Video(double.NaN, double.NaN), Audio(double.NaN, double.NaN));

        timeline.Duration.Should().Be(S(8.023));
        timeline.PictureEnd.Should().BeNull();
    }

    [Fact]
    public void A_file_whose_timestamps_do_not_start_at_zero_is_left_as_before()
    {
        // MPEG-TS: FFME's positions are absolute there, so a container length would be on the wrong axis.
        var timeline = OpenAt(1.443, 2.000, 7.732, Video(1.467, 2), Audio(1.443, 7.732));

        timeline.Duration.Should().Be(S(2));
        timeline.PictureEnd.Should().BeNull();
    }

    [Fact]
    public void No_natural_duration_stays_unknown()
    {
        var timeline = new PreviewTimeline();

        timeline.Open(null, TimeSpan.Zero, S(1.5), new[] { Video(0, 1), Audio(0, 1.5) });

        timeline.Duration.Should().BeNull();
        timeline.PictureEnd.Should().BeNull();
    }

    [Fact]
    public void A_seek_past_the_picture_parks_the_element_on_the_picture_end_and_reports_where_it_was_asked()
    {
        var timeline = Open(1, 1.5, Video(0, 1), Audio(0, 1.5));

        timeline.Seek(S(1.4)).Should().Be(S(1), "the element can only show the last frame");
        timeline.Position(S(0.933)).Should().Be(S(1.4));
        timeline.IsPastPicture.Should().BeTrue();
    }

    [Theory]
    [InlineData(0.5)]
    [InlineData(1.0)]   // the picture's end itself is the element's to reach
    public void A_seek_inside_the_picture_goes_to_the_element_unchanged(double target)
    {
        var timeline = Open(1, 1.5, Video(0, 1), Audio(0, 1.5));
        timeline.Seek(S(1.4));

        timeline.Seek(S(target)).Should().Be(S(target));
        timeline.Position(S(0.25)).Should().Be(S(0.25));
        timeline.IsPastPicture.Should().BeFalse();
    }

    [Fact]
    public void A_seek_on_an_ordinary_file_is_never_held()
    {
        var timeline = Open(3, 3, Video(0, 3), Audio(0, 3));

        timeline.Seek(S(3)).Should().Be(S(3));
        timeline.IsPastPicture.Should().BeFalse();
    }

    [Fact]
    public void Release_hands_the_position_back_to_the_element()
    {
        var timeline = Open(1, 1.5, Video(0, 1), Audio(0, 1.5));
        timeline.Seek(S(1.4));

        timeline.Release();

        timeline.Position(S(1)).Should().Be(S(1));
        timeline.IsPastPicture.Should().BeFalse();
    }

    [Fact]
    public void Reset_forgets_the_file()
    {
        var timeline = Open(1, 1.5, Video(0, 1), Audio(0, 1.5));
        timeline.Seek(S(1.4));

        timeline.Reset();

        timeline.Duration.Should().BeNull();
        timeline.PictureEnd.Should().BeNull();
        timeline.IsPastPicture.Should().BeFalse();
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0.7, 0.7)]
    [InlineData(1.4, 1.4)]
    [InlineData(9, 1.5)]
    public void Clamp_keeps_a_target_inside_the_timeline(double asked, double expected)
    {
        var timeline = Open(1, 1.5, Video(0, 1), Audio(0, 1.5));

        timeline.Clamp(S(asked)).Should().Be(S(expected));
    }

    // ---- T-302: a transport stream is counted from the start of the file -------------------------------

    private static PreviewTimeline OpenStream(string container, double containerStart, double natural, double length, params PreviewStream[] streams)
    {
        var timeline = new PreviewTimeline();
        timeline.Open(S(natural), S(containerStart), S(length), streams, writer: null, container: container);
        return timeline;
    }

    // T-310: FFME ends a seek before the decoder has given up its last frame, so these name where to ask again.
    [Theory]
    [InlineData(2.0)]     // inside the last frame
    [InlineData(2.024)]   // the picture's end
    [InlineData(5.0)]     // past it
    public void A_seek_into_the_last_frame_or_past_it_names_a_time_inside_that_frame(double target)
    {
        var timeline = OpenStream("mpegts", 1.443, 2, 7.732, Video(1.467, 2), Audio(1.443, 7.732));

        timeline.Seek(S(target));

        // Half a frame before the picture's end, in the element's own timestamps (the picture ends at 3.467 s).
        timeline.LastFrameSeek.Should().NotBeNull();
        timeline.LastFrameSeek!.Value.Should().BeCloseTo(S(3.467 - (0.5 / 30)), TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public void A_seek_before_the_last_frame_names_no_second_place()
    {
        var timeline = OpenStream("mpegts", 1.443, 2, 7.732, Video(1.467, 2), Audio(1.443, 7.732));
        timeline.Seek(S(5));

        timeline.Seek(S(1.9));

        timeline.LastFrameSeek.Should().BeNull("the next seek clears it");
    }

    // T-323: FFME stops a frame short of a transport stream's end whether or not sound runs past it.
    [Theory]
    [InlineData(10.0)]      // inside the last frame
    [InlineData(10.023)]    // the length
    public void A_transport_stream_whose_sound_ends_with_its_picture_names_a_time_inside_its_last_frame(double target)
    {
        var timeline = OpenStream("mpegts", 1.443, 10, 10.023, Video(1.467, 10), Audio(1.443, 9.961));

        timeline.Seek(S(target));

        ShouldAskInsideTheLastFrame(timeline, pictureEnd: 11.467);
        timeline.PictureEnd.Should().BeNull("there is no sound tail");
    }

    [Theory]
    [InlineData("mpegts")]
    [InlineData("mpeg")]
    public void A_transport_or_program_stream_with_no_sound_names_one_too(string container)
    {
        var timeline = OpenStream(container, 1.467, 2, 2, Video(1.467, 2));

        timeline.Seek(S(2));

        ShouldAskInsideTheLastFrame(timeline, pictureEnd: 3.467);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5.0)]
    [InlineData(9.9)]       // three frames before the end
    public void A_seek_anywhere_else_on_a_transport_stream_is_one_seek(double target)
    {
        var timeline = OpenStream("mpegts", 1.443, 10, 10.023, Video(1.467, 10), Audio(1.443, 9.961));
        timeline.Seek(S(10.023));

        timeline.Seek(S(target));

        timeline.LastFrameSeek.Should().BeNull();
    }

    [Fact]
    public void A_transport_stream_reports_and_takes_times_from_the_start_of_the_file()
    {
        var timeline = OpenStream("mpegts", 1.443, 10, 10.023, Video(1.467, 10), Audio(1.443, 9.961));

        timeline.Duration.Should().Be(S(10.023), "the file's length, the one the parts list uses");
        timeline.Position(S(1.467)).Should().Be(S(0.024), "FFME's positions are source timestamps");
        timeline.Position(TimeSpan.Zero).Should().Be(TimeSpan.Zero, "a closed element reports 0");
        timeline.Seek(S(0.5)).Should().Be(S(1.943));
        timeline.Clamp(S(20)).Should().Be(S(10.023));
    }

    [Fact]
    public void A_transport_stream_whose_picture_starts_after_its_sound_keeps_the_whole_length()
    {
        // The picture starts 1.5 s into the file: FFME's natural duration (10 s) is the picture's, the file's is 11.523 s.
        var timeline = OpenStream("mpegts", 1.443, 10, 11.523, Video(2.943, 10), Audio(1.443, 11.52));

        timeline.Duration.Should().Be(S(11.523));
        timeline.Clamp(S(11.4)).Should().Be(S(11.4), "the last 1.5 s can be reached");
        timeline.PictureEnd.Should().BeNull();
    }

    [Fact]
    public void A_transport_stream_with_a_sound_tail_gets_the_same_timeline_as_other_files()
    {
        var timeline = OpenStream("mpegts", 1.443, 2, 7.732, Video(1.467, 2), Audio(1.443, 7.732));

        timeline.Duration.Should().Be(S(7.732));
        timeline.PictureEnd.Should().Be(S(2.024));
        timeline.LastFrameAt.Should().Be(S(1.924));
        timeline.Seek(S(5)).Should().Be(S(3.467), "the element parks on the picture's end, in its own timestamps");
        timeline.Position(S(3.433)).Should().Be(S(5));
    }

    [Theory]
    [InlineData("matroska,webm")]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2")]
    public void Another_container_that_starts_late_stays_on_its_own_timestamps(string container)
    {
        var timeline = OpenStream(container, 5, 15, 15, Video(5, 10), Audio(4.977, 10));

        timeline.Position(S(5)).Should().Be(S(5));
        timeline.Seek(S(6)).Should().Be(S(6));
    }

    // ---- T-312: an MP4 or MKV is asked twice for its last frame too, with or without a sound tail ------

    private const string Mp4 = "mov,mp4,m4a,3gp,3g2,mj2";
    private const string Mkv = "matroska,webm";

    // Half a frame inside a picture that ends at 2 s.
    private static void ShouldAskInsideTheLastFrame(PreviewTimeline timeline, double pictureEnd = 2) =>
        timeline.LastFrameSeek.Should().NotBeNull().And.Subject.As<TimeSpan?>()!.Value
            .Should().BeCloseTo(S(pictureEnd - (0.5 / 30)), TimeSpan.FromMilliseconds(1));

    [Theory]
    [InlineData(1.9667)]   // inside the last frame
    [InlineData(2.0)]      // the end
    public void An_mp4_with_no_sound_names_a_time_inside_its_last_frame(double target)
    {
        var timeline = OpenStream(Mp4, 0, 2, 2, Video(0, 2));

        timeline.Seek(S(target));

        ShouldAskInsideTheLastFrame(timeline);
        timeline.PictureEnd.Should().BeNull("there is no sound tail");
    }

    [Fact]
    public void An_mp4_whose_sound_ends_with_its_picture_names_a_time_inside_its_last_frame()
    {
        var timeline = OpenStream(Mp4, 0, 2, 2, Video(0, 2), Audio(0, 2));

        timeline.Seek(S(2));

        ShouldAskInsideTheLastFrame(timeline);
    }

    [Fact]
    public void An_mkv_whose_sound_runs_a_little_past_its_picture_asks_inside_the_picture_not_the_length()
    {
        // Matroska: the file is 2.023 s long (audio padding), the picture's DURATION tag says 2 s.
        var timeline = OpenStream(Mkv, -0.023, 2.023, 2.023,
            Video(0, double.NaN, tag: "00:00:02.000000000"),
            Audio(-0.023, double.NaN, tag: "00:00:02.023000000"));

        timeline.Seek(S(2.023));

        ShouldAskInsideTheLastFrame(timeline);
    }

    [Theory]
    [InlineData(2.0)]
    [InlineData(5.0)]
    public void An_mp4_with_a_sound_tail_names_a_time_inside_its_last_frame(double target)
    {
        var timeline = OpenStream(Mp4, 0, 2, 8, Video(0, 2), Audio(0, 8));

        timeline.Seek(S(target));

        ShouldAskInsideTheLastFrame(timeline);
    }

    [Fact]
    public void A_picture_that_gives_no_length_ends_where_the_file_does()
    {
        var timeline = OpenStream(Mkv, 0, 2, 2, Video(double.NaN, double.NaN));

        timeline.Seek(S(2));

        ShouldAskInsideTheLastFrame(timeline);
    }

    [Fact]
    public void A_picture_that_starts_a_little_late_is_asked_on_its_own_timestamps()
    {
        // The frames run from 0.066 s to 2.066 s while the length is 2 s: the end of the timeline is inside the picture.
        var timeline = OpenStream(Mp4, 0.066, 2, 2, Video(0.066, 2));

        timeline.Seek(S(2));

        ShouldAskInsideTheLastFrame(timeline, pictureEnd: 2.066);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1.0)]
    [InlineData(1.95)]     // the frame before the last
    public void A_seek_anywhere_else_on_an_mp4_is_one_seek(double target)
    {
        var timeline = OpenStream(Mp4, 0, 2, 2, Video(0, 2), Audio(0, 2));
        timeline.Seek(S(2));

        timeline.Seek(S(target));

        timeline.LastFrameSeek.Should().BeNull();
    }

    [Fact]
    public void A_file_with_no_picture_names_no_second_place()
    {
        var timeline = OpenStream(Mp4, 0, 200, 200, Video(0, 0.04, AttachedPicture), Audio(0, 200));

        timeline.Seek(S(200));

        timeline.LastFrameSeek.Should().BeNull();
    }

    // ---- T-326: a last frame shorter than half the average one (a variable frame rate) ---------------

    // 30 frames at 10 fps, then 30 at 30 fps: 4 s, 14.5 fps on average, so half an average frame is longer than the last one.
    private static PreviewTimeline OpenVariable(string container = Mp4, double start = 0, double length = 4, double fps = 450.0 / 31)
    {
        var timeline = new PreviewTimeline();
        var video = new PreviewStream("video", S(start), S(length), 0, fps, null);
        timeline.Open(S(length), S(start), S(length), new[] { video }, writer: null, container: container);
        return timeline;
    }

    private static void ShouldBeAt(TimeSpan? time, double seconds) =>
        time.Should().NotBeNull().And.Subject.As<TimeSpan?>()!.Value
            .Should().BeCloseTo(S(seconds), TimeSpan.FromMilliseconds(0.1));

    [Theory]
    [InlineData(4.0)]      // the end
    [InlineData(9.0)]      // past it: the timeline's own clamp comes first, so the element is not sent further
    public void A_frame_short_of_the_end_on_a_variable_rate_names_a_time_past_it(double target)
    {
        var timeline = OpenVariable();
        var sent = timeline.Seek(timeline.Clamp(S(target)));
        ShouldBeAt(timeline.LastFrameSeek, 4 - (31.0 / 900));      // in frame 58 of 0-59

        var further = timeline.SeekPastFrame(sent, S(118.0 / 30), S(119.0 / 30));

        ShouldBeAt(further, 4 - (0.5 / 30));                       // in frame 59
    }

    [Fact]
    public void A_time_asked_inside_the_drawn_frame_names_nothing()
    {
        var timeline = OpenVariable();

        timeline.SeekPastFrame(S(3.95), S(118.0 / 30), S(119.0 / 30)).Should().BeNull("frame 58 is the one asked for");
    }

    [Theory]
    [InlineData(3.99, 3.983333)]    // further in than the middle of what is left: the middle is near enough
    [InlineData(3.97, 3.97)]        // between the drawn frame and that: the time asked itself
    [InlineData(119.0 / 30, 3.967667)]   // where the drawn frame ends is the next one's: just inside it
    public void A_time_asked_past_the_drawn_frame_is_not_overshot(double target, double further)
    {
        var timeline = OpenVariable();

        ShouldBeAt(timeline.SeekPastFrame(S(target), S(118.0 / 30), S(119.0 / 30)), further);
    }

    [Fact]
    public void The_drawn_last_frame_names_nothing()
    {
        var timeline = OpenVariable();

        timeline.SeekPastFrame(S(4), S(119.0 / 30), S(4)).Should().BeNull("nothing follows it");
    }

    [Fact]
    public void One_short_last_frame_after_long_ones_is_named_too()
    {
        // 31 frames at 10 fps and one of 20 ms: half an average frame before the end is in frame 30.
        var timeline = OpenVariable(length: 3.12, fps: 32 / 3.12);

        ShouldBeAt(timeline.SeekPastFrame(S(3.12), S(3.0), S(3.1)), 3.11);
    }

    [Fact]
    public void A_frame_of_the_average_length_names_nothing_where_the_figure_runs_past_it()
    {
        // A constant 30 fps file whose picture figure is 10 ms long: a seek past its last frame would land short.
        var timeline = OpenVariable(Mkv, length: 2.01, fps: 30);

        timeline.SeekPastFrame(S(2.01), S(1.967), S(2.0)).Should().BeNull();
    }

    [Fact]
    public void A_frame_far_from_the_end_names_nothing()
    {
        var timeline = OpenVariable();

        timeline.SeekPastFrame(S(4), S(0.5), S(0.6)).Should().BeNull("it is not what the seek to the end drew");
    }

    [Fact]
    public void A_late_starting_stream_is_asked_on_its_own_timestamps()
    {
        var timeline = OpenVariable("mpegts", start: 1.467);

        ShouldBeAt(timeline.SeekPastFrame(S(5.467), S(1.467 + (118.0 / 30)), S(1.467 + (119.0 / 30))), 5.467 - (0.5 / 30));
    }

    [Fact]
    public void With_no_picture_nothing_is_named_past_a_frame()
    {
        new PreviewTimeline().SeekPastFrame(S(4), S(3.9), S(3.95)).Should().BeNull();
    }

    // ---- T-325: a step forward from the picture's last frame stays put ------------------------------

    [Theory]
    [InlineData(Mp4, 0, 2.0)]
    [InlineData(Mkv, -0.023, 2.0)]
    [InlineData(Mkv, 0, 1.999)]      // Matroska rounds a frame's time and length to the millisecond
    [InlineData("mpegts", 1.443, 3.467)]
    public void The_frame_that_ends_where_the_picture_does_is_the_last(string container, double containerStart, double frameEnd)
    {
        var start = container == "mpegts" ? 1.467 : 0;
        var timeline = OpenStream(container, containerStart, 2, 2.023, Video(start, 2), Audio(start, 2));

        timeline.IsLastFrame(S(frameEnd)).Should().BeTrue();
    }

    [Theory]
    [InlineData(Mp4, 0, 1.9667)]        // the frame before the last
    [InlineData(Mkv, -0.023, 1.966)]
    [InlineData("mpegts", 1.443, 3.433)]
    [InlineData(Mp4, 0, 2.5)]           // ends well past it: the figure is short, so the step is made
    public void No_other_frame_is_the_last(string container, double containerStart, double frameEnd)
    {
        var start = container == "mpegts" ? 1.467 : 0;
        var timeline = OpenStream(container, containerStart, 2, 2.023, Video(start, 2), Audio(start, 2));

        timeline.IsLastFrame(S(frameEnd)).Should().BeFalse();
    }

    [Fact]
    public void With_a_sound_tail_the_last_frame_is_at_the_picture_s_end()
    {
        var timeline = OpenStream(Mp4, 0, 2, 8, Video(0, 2), Audio(0, 8));

        timeline.IsLastFrame(S(2)).Should().BeTrue();
        timeline.IsLastFrame(S(8)).Should().BeFalse("the sound's end has no frame");
    }

    [Fact]
    public void With_no_picture_or_no_file_no_frame_is_the_last()
    {
        var soundOnly = OpenStream(Mp4, 0, 200, 200, Video(0, 0.04, AttachedPicture), Audio(0, 200));
        var closed = OpenStream(Mp4, 0, 2, 2, Video(0, 2));
        closed.Reset();

        soundOnly.IsLastFrame(S(200)).Should().BeFalse();
        closed.IsLastFrame(S(2)).Should().BeFalse();
    }

    [Fact]
    public void Only_a_file_that_gives_a_length_says_where_its_picture_ends()
    {
        var noLength = OpenStream(Mkv, 0, 0, 0, Video(0.023, double.NaN), Audio(0, double.NaN));

        noLength.HasPictureEnd.Should().BeFalse();
        OpenStream(Mp4, 0, 2, 2, Video(0, 2)).HasPictureEnd.Should().BeTrue();
    }

    [Theory]
    [InlineData(1.9667, true)]      // where a step lands: the frame's start
    [InlineData(1.983, true)]       // where a seek into it reports
    [InlineData(1.966, true)]       // Matroska's millisecond before it
    [InlineData(1.9333, false)]     // the frame before
    [InlineData(2.0, false)]        // its end is the next frame's
    public void A_position_is_inside_the_frame_drawn_for_it(double position, bool inside) =>
        PreviewTimeline.IsFrameAt(S(position), S(1.9667), S(2.0)).Should().Be(inside);

    // serves-spec: SPEC-013#I127 - T-380: an AVI never finished. The length read from its packets is the timeline's, whatever
    // the header states: none (a killed recording), or the pipe's placeholder, 4791 s for 12.
    [Trait("serves-spec", "SPEC-013")]
    [Theory]
    [InlineData(double.NaN, double.NaN)]
    [InlineData(4791.56, 3129.18)]
    public void The_length_read_from_the_packets_is_the_timeline_of_a_file_whose_header_cannot_state_it(double picture, double sound)
    {
        var timeline = new PreviewTimeline();

        timeline.Open(
            double.IsNaN(picture) ? null : S(picture), TimeSpan.Zero, double.IsNaN(picture) ? NoValue : S(picture),
            new[] { Video(0, picture), Audio(0, sound) }, container: "avi", readLength: S(12));

        timeline.Duration.Should().Be(S(12));
        timeline.PictureEnd.Should().BeNull();
        timeline.LastFrameAt.Should().BeNull();
        timeline.Clamp(S(99)).Should().Be(S(12));
        timeline.Seek(S(5)).Should().Be(S(5));
        timeline.LastFrameSeek.Should().BeNull();
        timeline.Seek(S(12));
        timeline.LastFrameSeek.Should().Be(S(12) - TimeSpan.FromSeconds(1d / 30 / 2));
    }

    // serves-spec: SPEC-013#I127 - with no picture there is no last frame to seek to.
    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void The_length_read_from_the_packets_of_a_file_with_no_picture_has_no_last_frame()
    {
        var timeline = new PreviewTimeline();

        timeline.Open(null, TimeSpan.Zero, TimeSpan.Zero, new[] { Audio(0, double.NaN) }, readLength: S(12));
        timeline.Seek(S(12));

        timeline.Duration.Should().Be(S(12));
        timeline.LastFrameSeek.Should().BeNull();
        timeline.HasPictureEnd.Should().BeFalse();
    }

    // serves-spec: SPEC-013#I127 - the composition root hands both players and the thumbnails the shared probe's read length; without
    // it every other test still passes and the shipped app has no timeline for such a file. Asserted on its SOURCE, as
    // TheCompositionRoot_BuildsTheExactEngineOverTheSharedMediaProbe is.
    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void The_composition_root_gives_both_players_and_the_thumbnails_the_read_length()
    {
        var text = System.IO.File.ReadAllText(RepoPaths.Source("src", "App", "ViewModels", "MainViewModel.cs"));

        System.Text.RegularExpressions.Regex.Matches(text, @"new\s+FfmeMediaPlayer\(\s*probe\s*,\s*probe\s*\)").Count.Should().Be(2);
        text.Should().MatchRegex(@"probe\.GetReadLengthAsync\(path, ct\)[\s\S]{0,200}probe\.GetSecondKeyframeAsync\(path, ct\)");
    }

    // serves-spec: SPEC-013#I127 - another FFME that loses a member the length is given by fails here.
    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void FFME_has_the_members_the_read_length_is_given_by() =>
        FfmeStreamLength.IsSupported.Should().BeTrue("another FFME needs the way an unfinished AVI is sought looked at again");
}
