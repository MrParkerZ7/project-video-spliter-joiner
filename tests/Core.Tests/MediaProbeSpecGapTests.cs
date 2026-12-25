using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// todo-automate gap coverage for <see cref="MediaProbe"/> (SPEC-004): ProbeAsync input/parse/
/// cancellation guards, GetKeyframesAsync path guards + cache invalidation, and the
/// SnapToNearestKeyframe null guard. All binary-free — a canned/counting/throwing
/// <see cref="IFfprobeRunner"/> (reused from the sibling probe tests) stands in for ffprobe.
/// </summary>
public class MediaProbeSpecGapTests
{
    private static MediaProbe MakeProbe(IFfprobeRunner? runner = null) =>
        new(runner ?? new FakeFfprobeRunner("{}"));

    private static string NewTempFile(string tag, string content = "placeholder")
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"vsj-{tag}-" + Guid.NewGuid().ToString("N") + ".mp4");
        File.WriteAllText(tmp, content);
        return tmp;
    }

    // SPEC-004#I1 — an empty/whitespace path returns ProbeFailed (no throw).
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ProbeAsync_EmptyPath_ReturnsFailure_NoThrow(string path)
    {
        var result = await MakeProbe().ProbeAsync(path);

        result.Should().BeOfType<ProbeResult.ProbeFailed>();
        ((ProbeResult.ProbeFailed)result).Reason.Should().NotBeNullOrEmpty();
    }

    // SPEC-004#I2 — a non-existent path returns ProbeFailed ("File does not exist").
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task ProbeAsync_NonExistentPath_ReturnsFailure_FileDoesNotExist()
    {
        var missing = Path.Combine(Path.GetTempPath(), "vsj-missing-" + Guid.NewGuid().ToString("N") + ".mp4");

        var result = await MakeProbe().ProbeAsync(missing);

        result.Should().BeOfType<ProbeResult.ProbeFailed>();
        ((ProbeResult.ProbeFailed)result).Reason.Should().Contain("File does not exist");
    }

    // SPEC-004#I4 — unparseable ffprobe JSON returns ProbeFailed (invalid JSON).
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task ProbeAsync_InvalidJson_ReturnsFailure()
    {
        var file = NewTempFile("badjson");
        try
        {
            var probe = MakeProbe(new FakeFfprobeRunner("this is not json"));

            var result = await probe.ProbeAsync(file);

            result.Should().BeOfType<ProbeResult.ProbeFailed>();
            ((ProbeResult.ProbeFailed)result).Reason.Should().Contain("valid JSON");
        }
        finally { File.Delete(file); }
    }

    // SPEC-004#I5 — a payload with zero streams returns ProbeFailed ("No media streams").
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task ProbeAsync_NoStreams_ReturnsFailure()
    {
        var file = NewTempFile("nostreams");
        try
        {
            var probe = MakeProbe(new FakeFfprobeRunner("""{"streams":[]}"""));

            var result = await probe.ProbeAsync(file);

            result.Should().BeOfType<ProbeResult.ProbeFailed>();
            ((ProbeResult.ProbeFailed)result).Reason.Should().Contain("No media streams");
        }
        finally { File.Delete(file); }
    }

    // SPEC-004#I6 / SPEC-001#I71 - T-224: ExtraStreams counts what is neither picture nor sound - a subtitle, a data stream, an
    // attachment and a cover picture (a video stream with disposition.attached_pic 1) - and nothing else. The cover picture is
    // still listed with the video streams, as before.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task ProbeAsync_CountsTheStreamsThatAreNeitherPictureNorSound()
    {
        const string json = """
            {"streams":[
              {"index":0,"codec_type":"video","codec_name":"h264","disposition":{"default":1,"attached_pic":0}},
              {"index":1,"codec_type":"audio","codec_name":"aac","disposition":{"default":1}},
              {"index":2,"codec_type":"video","codec_name":"mjpeg","disposition":{"default":0,"attached_pic":1}},
              {"index":3,"codec_type":"subtitle","codec_name":"mov_text"},
              {"index":4,"codec_type":"data","codec_name":"none"},
              {"index":5,"codec_type":"attachment","codec_name":"ttf"}
            ]}
            """;
        var file = NewTempFile("extrastreams");
        try
        {
            var result = await MakeProbe(new FakeFfprobeRunner(json)).ProbeAsync(file);

            var info = ((ProbeResult.ProbeSucceeded)result).Info;
            info.ExtraStreams.Should().Be(4, "the cover picture, the subtitle, the data stream and the attachment");
            info.VideoStreams.Should().HaveCount(2, "a cover picture is still a video stream in the list");
            info.AudioStreams.Should().HaveCount(1);
        }
        finally { File.Delete(file); }
    }

    // SPEC-004#I6 / #I66 - T-343: the pictures are listed first and the covers after them, so a cover stored ahead of the video is not "the
    // video"; the picture's place among the file's video streams is kept (ffmpeg's v:N).
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(1, 0, 1, true)]
    [InlineData(0, 1, 0, false)]
    public async Task ProbeAsync_ListsThePictureBeforeACover_WhereverTheCoverIsStored(
        int pictureIndex, int coverIndex, int ordinal, bool coverStoredFirst)
    {
        static string Stream(int index, string codec, int attached) =>
            "{\"index\":" + index + ",\"codec_type\":\"video\",\"codec_name\":\"" + codec + "\",\"disposition\":{\"attached_pic\":" + attached + "}}";
        var picture = Stream(pictureIndex, "h264", 0);
        var cover = Stream(coverIndex, "mjpeg", 1);
        var streams = pictureIndex < coverIndex ? picture + "," + cover : cover + "," + picture;
        var file = NewTempFile("coverorder");
        try
        {
            var result = await MakeProbe(new FakeFfprobeRunner("{\"streams\":[" + streams + "]}")).ProbeAsync(file);

            var info = ((ProbeResult.ProbeSucceeded)result).Info;
            info.VideoStreams.Select(v => v.Index).Should().Equal(pictureIndex, coverIndex);
            info.PictureOrdinal.Should().Be(ordinal);
            info.FirstStoredVideoIsCover.Should().Be(coverStoredFirst);
        }
        finally { File.Delete(file); }
    }

    // SPEC-004#I6 / SPEC-001#I71 - a file of one picture and one sound has no extra stream, with or without the disposition block.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("")]
    [InlineData(",\"disposition\":{\"default\":1,\"attached_pic\":0}")]
    public async Task ProbeAsync_AFileOfPictureAndSoundOnly_HasNoExtraStreams(string disposition)
    {
        var json = "{\"streams\":[{\"index\":0,\"codec_type\":\"video\",\"codec_name\":\"h264\"" + disposition + "},"
            + "{\"index\":1,\"codec_type\":\"audio\",\"codec_name\":\"aac\"}]}";
        var file = NewTempFile("noextrastreams");
        try
        {
            var result = await MakeProbe(new FakeFfprobeRunner(json)).ProbeAsync(file);

            ((ProbeResult.ProbeSucceeded)result).Info.ExtraStreams.Should().Be(0);
        }
        finally { File.Delete(file); }
    }

    // SPEC-004#I7 — Duration falls back to the LONGEST stream duration when format.duration is absent.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task ProbeAsync_NoFormatDuration_FallsBackToLongestStream()
    {
        // No "format" block; two streams of 5s and 8s → resolved duration = 8s (the longest).
        const string json = """
            {"streams":[
              {"index":0,"codec_type":"video","codec_name":"h264","duration":"5.000000"},
              {"index":1,"codec_type":"audio","codec_name":"aac","duration":"8.000000"}
            ]}
            """;
        var file = NewTempFile("fallbackdur");
        try
        {
            var probe = MakeProbe(new FakeFfprobeRunner(json));

            var result = await probe.ProbeAsync(file);

            result.Should().BeOfType<ProbeResult.ProbeSucceeded>();
            ((ProbeResult.ProbeSucceeded)result).Info.Duration.Should().Be(TimeSpan.FromSeconds(8));
        }
        finally { File.Delete(file); }
    }

    // SPEC-004#I7 - the LAST rung of the duration ladder: when NEITHER a format duration nor any stream
    // duration is available, ResolveDuration defaults to TimeSpan.Zero (a probe SUCCESS, never a throw).
    // Sibling of ProbeAsync_NoFormatDuration_FallsBackToLongestStream above: that pins the longest-stream
    // rung, this one pins the "neither is available" default - including the "N/A" branch of TryParseSeconds,
    // which is how ffprobe actually reports an unknown duration for a streaming container.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task ProbeAsync_NoDurationAnywhere_DurationIsZero()
    {
        // format.duration is the literal "N/A" and the single stream carries no duration field at all.
        const string json = """
            {"streams":[
              {"index":0,"codec_type":"video","codec_name":"h264"}
            ],"format":{"format_name":"mpegts","duration":"N/A"}}
            """;
        var file = NewTempFile("nodurationanywhere");
        try
        {
            var probe = MakeProbe(new FakeFfprobeRunner(json));

            var result = await probe.ProbeAsync(file);

            result.Should().BeOfType<ProbeResult.ProbeSucceeded>(
                "an undeterminable duration is a Zero duration, not a probe failure");
            var info = ((ProbeResult.ProbeSucceeded)result).Info;
            info.Duration.Should().Be(TimeSpan.Zero,
                "no format duration and no stream duration resolves to Zero, not a throw");
            info.Container.Should().Be("mpegts", "the format block is still read for the container name");
        }
        finally { File.Delete(file); }
    }

    // SPEC-004#I8 — cancellation surfaces as OperationCanceledException (not swallowed into a failure).
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task ProbeAsync_Cancellation_Propagates_NotSwallowed()
    {
        var file = NewTempFile("cancel");
        try
        {
            var probe = MakeProbe(new OperationCancelledFfprobeRunner());

            Func<Task> act = () => probe.ProbeAsync(file);

            await act.Should().ThrowAsync<OperationCanceledException>();
        }
        finally { File.Delete(file); }
    }

    // SPEC-004#I9 — GetKeyframesAsync on an empty path throws ArgumentException.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task GetKeyframesAsync_EmptyPath_ThrowsArgumentException()
    {
        Func<Task> act = () => MakeProbe().GetKeyframesAsync("");

        await act.Should().ThrowAsync<ArgumentException>();
    }

    // SPEC-004#I10 — GetKeyframesAsync on a non-existent path throws FileNotFoundException.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task GetKeyframesAsync_NonExistentPath_ThrowsFileNotFound()
    {
        var missing = Path.Combine(Path.GetTempPath(), "vsj-kf-missing-" + Guid.NewGuid().ToString("N") + ".mp4");

        Func<Task> act = () => MakeProbe().GetKeyframesAsync(missing);

        await act.Should().ThrowAsync<FileNotFoundException>();
    }

    // SPEC-004#I17 — a file whose mtime/length changes yields a new cache key → a fresh re-scan
    // (not a stale cache hit). A query-aware fake counts the underlying packet queries.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task GetKeyframesAsync_FileChanged_InvalidatesCache_ReScans()
    {
        const string packetsJson = """
            {"packets":[
              {"pts_time":"0.000000","dts_time":"0.000000","flags":"K__"},
              {"pts_time":"1.000000","dts_time":"1.000000","flags":"K__"}
            ]}
            """;
        var fake = new QueryAwareFfprobeRunner(packetsPayload: packetsJson, framesPayload: "{}");
        var probe = MakeProbe(fake);
        var file = NewTempFile("kfcache", "short");
        try
        {
            await probe.GetKeyframesAsync(file);
            fake.PacketCallCount.Should().Be(1, "the first call scans once");

            // Change length + last-write-time → a different (path, mtime, length) cache key.
            await File.WriteAllTextAsync(file, "a-much-longer-content-body-that-changes-length");
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(5));

            await probe.GetKeyframesAsync(file);
            fake.PacketCallCount.Should().Be(2, "a changed file forces a fresh scan rather than a stale cache hit");
        }
        finally { File.Delete(file); }
    }

    // SPEC-004#I23 — SnapToNearestKeyframe(null, …) throws ArgumentNullException.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void SnapToNearestKeyframe_NullKeyframes_ThrowsArgumentNullException()
    {
        var act = () => MakeProbe().SnapToNearestKeyframe(null!, TimeSpan.FromSeconds(1));

        act.Should().Throw<ArgumentNullException>();
    }

    // SPEC-004#I6 — on success every StreamInfo field is mapped from the ffprobe stream, streams
    // are partitioned by codec_type into VideoStreams/AudioStreams IN CONTAINER ORDER (anything
    // that is neither video nor audio lands in neither list), and a payload with no format block
    // resolves Container to the literal "unknown".
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task ProbeAsync_MapsEveryStreamField_AndPartitionsByCodecType()
    {
        // Deliberately NO "format" block → Container must fall back to "unknown".
        // Stream order is video(0) · audio(1) · video(2) · subtitle(3) so container order is visible.
        const string json = """
            {"streams":[
              {"index":0,"codec_type":"video","codec_name":"h264","width":1920,"height":1080,"pix_fmt":"yuv420p","time_base":"1/30"},
              {"index":1,"codec_type":"audio","codec_name":"aac","sample_rate":"48000","channels":2,"time_base":"1/48000"},
              {"index":2,"codec_type":"video","codec_name":"hevc","width":640,"height":360,"pix_fmt":"yuv420p10le","time_base":"1/25"},
              {"index":3,"codec_type":"subtitle","codec_name":"subrip"}
            ]}
            """;
        var file = NewTempFile("streammap");
        try
        {
            var probe = MakeProbe(new FakeFfprobeRunner(json));

            var result = await probe.ProbeAsync(file);

            result.Should().BeOfType<ProbeResult.ProbeSucceeded>();
            var info = ((ProbeResult.ProbeSucceeded)result).Info;

            info.Container.Should().Be("unknown", "an absent format block falls back to the literal unknown container");
            info.HasVideo.Should().BeTrue("HasVideo reflects the video stream count");
            info.HasAudio.Should().BeTrue("HasAudio reflects the audio stream count");

            // Partitioned by codec_type, in container order; the subtitle stream lands in neither list.
            info.VideoStreams.Select(s => s.Index).Should().Equal(new[] { 0, 2 }, "video streams keep container order");
            info.AudioStreams.Select(s => s.Index).Should().Equal(new[] { 1 }, "the single audio stream is partitioned out on its own");
            (info.VideoStreams.Count + info.AudioStreams.Count).Should().Be(3, "a subtitle stream is neither video nor audio");

            var video = info.VideoStreams[0];
            video.CodecName.Should().Be("h264");
            video.Type.Should().Be("video");
            video.IsVideo.Should().BeTrue();
            video.Width.Should().Be(1920);
            video.Height.Should().Be(1080);
            video.PixFmt.Should().Be("yuv420p");
            video.TimeBase.Should().Be("1/30");
            video.SampleRate.Should().BeNull("a video stream reports no sample rate");
            video.Channels.Should().BeNull("a video stream reports no channel count");

            var audio = info.AudioStreams[0];
            audio.CodecName.Should().Be("aac");
            audio.Type.Should().Be("audio");
            audio.IsAudio.Should().BeTrue();
            audio.SampleRate.Should().Be(48000, "ffprobe emits sample_rate as a string and it is parsed to an int");
            audio.Channels.Should().Be(2);
            audio.TimeBase.Should().Be("1/48000");
            audio.Width.Should().BeNull("an audio stream reports no dimensions");
            audio.Height.Should().BeNull("an audio stream reports no dimensions");
            audio.PixFmt.Should().BeNull("an audio stream reports no pixel format");
        }
        finally { File.Delete(file); }
    }
    // SPEC-004#I3/I7/I37/I39 (T-350) - an absurd time reads as unparsable, so a bad file never makes the probe throw. Seen on
    // an Ogg file ffmpeg wrote with -copyinkf. 9e11 fits a TimeSpan, but a start plus a duration of that size does not.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("1e30")]
    [InlineData("-1e30")]
    [InlineData("9e11")]
    [InlineData("-9e11")]
    public async Task ProbeAsync_AbsurdTimes_ReadAsUnparsable(string absurd)
    {
        var json = $$$"""
            {"streams":[
              {"index":0,"codec_type":"video","codec_name":"theora","start_time":"{{{absurd}}}","duration":"{{{absurd}}}"}
            ],"format":{"format_name":"ogg","start_time":"{{{absurd}}}","duration":"{{{absurd}}}"}}
            """;
        var file = NewTempFile("absurdtimes");
        try
        {
            var result = await MakeProbe(new FakeFfprobeRunner(json)).ProbeAsync(file);

            var info = result.Should().BeOfType<ProbeResult.ProbeSucceeded>().Subject.Info;
            info.Duration.Should().Be(TimeSpan.Zero);
            info.StartTime.Should().Be(TimeSpan.Zero);
            info.VideoStreams.Single().StartTime.Should().BeNull();
        }
        finally { File.Delete(file); }
    }

    // SPEC-004#I3 (T-350) - the packet scan skips such a packet time and keeps the rest.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task GetKeyframesAsync_PacketTimeBeyondTimeSpan_IsSkipped()
    {
        const string json = """
            {"packets":[
              {"pts_time":"0.000000","dts_time":"0.000000","flags":"K__"},
              {"pts_time":"1e30","dts_time":"1e30","flags":"K__"},
              {"pts_time":"2.000000","dts_time":"2.000000","flags":"K__"}
            ]}
            """;
        var file = NewTempFile("absurdpacket");
        try
        {
            var keyframes = await MakeProbe(new FakeFfprobeRunner(json)).GetKeyframesAsync(file);

            keyframes.Should().Equal(TimeSpan.Zero, TimeSpan.FromSeconds(2));
        }
        finally { File.Delete(file); }
    }

    // SPEC-004#I3 (T-350) - the edge: half of what a TimeSpan holds, about 461 billion seconds either side of zero, so that
    // any two accepted times still add.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("461168601842", true)]
    [InlineData("-461168601842", true)]
    [InlineData("461168601843", false)]
    [InlineData("-461168601843", false)]
    [InlineData("NaN", false)]
    [InlineData("Infinity", false)]
    public void TryParseSeconds_AcceptsOnlyTimesThatCanBeAdded(string raw, bool expected)
    {
        MediaProbe.TryParseSeconds(raw, out var time).Should().Be(expected);
        var sum = () => time + time;
        sum.Should().NotThrow();
    }
}

/// <summary>Ffprobe runner that throws <see cref="OperationCanceledException"/> — models a cancelled probe.</summary>
internal sealed class OperationCancelledFfprobeRunner : IFfprobeRunner
{
    public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default) =>
        throw new OperationCanceledException();
}
