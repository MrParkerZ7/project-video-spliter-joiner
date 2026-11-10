using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests.Scenario;

/// <summary>
/// T-256 (G-060, SPEC-004): the 37 scenario cases of the media probe. The existing suites prove most of SPEC-004 (the metadata
/// mapping, the keyframe scan paths, the caches, the sample-table path and the pure helpers); what nothing proved is the rest of
/// the partitions, boundaries, flips and dependency failures at the public API, above all the H.264 IDR question
/// (<see cref="MediaProbe.IsIdrKeyframeAsync"/>) on canned ffprobe output, which until now was proven only against real files.
///
/// <para>Every case drives a real <see cref="MediaProbe"/> through its public API (<c>ProbeAsync</c>, <c>GetKeyframesAsync</c>,
/// <c>IsIdrKeyframeAsync</c>) with its real parsing, caches and scan paths; only the ffprobe child process is faked, by one of the
/// existing <c>internal</c> runners of this assembly (<see cref="FakeFfprobeRunner"/>, <see cref="QueryAwareFfprobeRunner"/>,
/// <see cref="ProbeCountingFfprobeRunner"/>, <see cref="AnchorFakeFfprobeRunner"/>). A placeholder file is plain text, so the MP4
/// sample-table reader declines at its first box and the keyframe cases fall to the packet or the frame scan, exactly as the existing
/// <c>MediaProbeSpecGapTests</c> do.</para>
///
/// <para>Each test carries <c>[Trait("case", id)]</c> and <c>[Trait("serves-spec", "SPEC-004")]</c>, and its name starts with the
/// case id. Nothing depends on the clock: file times are set to fixed instants and the concurrency case holds ffprobe on a
/// <see cref="TaskCompletionSource{TResult}"/> gate. The one property case draws from <c>new Random(20261110)</c>.</para>
/// </summary>
public sealed class MediaProbeScenarioTests : IDisposable
{
    /// <summary>One keyframe packet of an H.264 stream in the 4-byte length-prefixed (avcC) framing: a 5-byte IDR slice (NAL header 0x65).</summary>
    private const string IdrLen4 = "00000000: 0000 0005 6588 8400 21";

    /// <summary>The same packet with a non-IDR slice (NAL header 0x41).</summary>
    private const string NonIdrLen4 = "00000000: 0000 0005 4188 8400 21";

    /// <summary>The same IDR slice behind an Annex B start code (<c>00 00 00 01</c>).</summary>
    private const string IdrAnnexB = "00000000: 0000 0001 6588 8400 21";

    /// <summary>The same IDR slice behind a 1-byte length (6 bytes in all).</summary>
    private const string IdrLen1 = "00000000: 0565 8884 0021";

    /// <summary>The stream entry that says "length-prefixed, 4-byte lengths".</summary>
    private const string Avc4 = "{'is_avc':'true','nal_length_size':'4'}";

    private static readonly TimeSpan At2 = TimeSpan.FromSeconds(2);

    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _dir;

    public MediaProbeScenarioTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsj-sc-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    // ---- The fixtures the case lines name ----------------------------------------------------------------------------------

    /// <summary>A file in the test's folder that the <c>File.Exists</c> guards find: plain text, so the MP4 reader declines it.</summary>
    private string Clip(string name = "clip.mp4", string text = "placeholder")
    {
        var path = Path.Combine(_dir, name);
        if (!File.Exists(path))
        {
            File.WriteAllText(path, text);
        }

        return path;
    }

    /// <summary>A JSON literal written with single quotes, as the double-quoted text ffprobe prints.</summary>
    private static string J(string singleQuoted) => singleQuoted.Replace('\'', '"');

    /// <summary>One <c>-show_packets</c> keyframe entry of the IDR query: a null time is left out of the JSON.</summary>
    private static string Pkt(string? pts, string? dts, string flags, string size, string data)
    {
        var fields = new List<string>();
        if (pts is not null)
        {
            fields.Add($"'pts_time':'{pts}'");
        }

        if (dts is not null)
        {
            fields.Add($"'dts_time':'{dts}'");
        }

        fields.Add($"'flags':'{flags}'");
        fields.Add($"'size':'{size}'");
        fields.Add($"'data':'{data}'");
        return "{" + string.Join(",", fields) + "}";
    }

    /// <summary>The answer of the IDR query: its packets, and the stream entry that names the framing (none when <paramref name="stream"/> is null).</summary>
    private static string Tail(string packets, string? stream = Avc4)
        => J("{'packets':[" + packets + "]" + (stream is null ? string.Empty : ",'streams':[" + stream + "]") + "}");

    private static string Idr(string time = "2.000000", string flags = "K__", string size = "9", string data = IdrLen4)
        => Pkt(time, time, flags, size, data);

    private static AnchorFakeFfprobeRunner Anchor(string? tail = null, Exception? tailThrows = null)
        => new() { TailJson = tail, TailThrows = tailThrows };

    /// <summary>A keyframe packet of the whole-file scan: a time and the <c>K</c> flag.</summary>
    private static string KPacket(string seconds) => $"{{'pts_time':'{seconds}','dts_time':'{seconds}','flags':'K__'}}";

    private static string TwoKeyframes()
        => J("{'packets':[" + KPacket("0.000000") + "," + KPacket("1.000000") + "]}");

    /// <summary>Probes <paramref name="payload"/> through a real <see cref="MediaProbe"/> over a placeholder file and returns the info of the success.</summary>
    private async Task<MediaInfo> ProbedInfo(string payload)
    {
        var probe = new MediaProbe(new FakeFfprobeRunner(payload));
        var result = await probe.ProbeAsync(Clip());
        return result.Should().BeOfType<ProbeResult.ProbeSucceeded>().Subject.Info;
    }

    /// <summary>Streams of two kinds, 5 s of video and 8 s of audio, with the format block this case names.</summary>
    private static string VideoAudioWithFormat(string format)
        => J("{'streams':[{'index':0,'codec_type':'video','codec_name':'h264','duration':'5.000000'},"
            + "{'index':1,'codec_type':'audio','codec_name':'aac','duration':'8.000000'}]"
            + ",'format':" + format + "}");

    // ---- R1 / R5: the probe's guards ---------------------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-probe-R1-F1")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R1_F1_ANullPath_IsAFailureWithItsReason_NoException_AndFfprobeIsNeverRun()
    {
        var runner = new FakeFfprobeRunner(ProbeCountingFfprobeRunner.MetadataJson(10));
        var probe = new MediaProbe(runner);

        var result = await probe.ProbeAsync(null!);

        result.Should().BeOfType<ProbeResult.ProbeFailed>().Which.Reason.Should().Be("Path is empty.");
        runner.CallCount.Should().Be(0, "the guard answers before ffprobe is asked anything");
    }

    [Fact]
    [Trait("case", "SC-probe-R5-F1")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R5_F1_APayloadWithNoStreamsKey_IsAFailure_NamingTheMissingStreams()
    {
        var probe = new MediaProbe(new FakeFfprobeRunner(
            J("{'format':{'format_name':'mov,mp4,m4a,3gp,3g2,mj2','duration':'10.000000'}}")));

        var result = await probe.ProbeAsync(Clip());

        result.Should().BeOfType<ProbeResult.ProbeFailed>().Which.Reason.Should().Contain("No media streams found");
    }

    // ---- R6: the streams are split by kind, in container order -------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-probe-R6-S1")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R6_S1_AnAudioOnlyFile_HasNoVideoStreams_AndOneAudioStream()
    {
        var info = await ProbedInfo(J(
            "{'streams':[{'index':0,'codec_type':'audio','codec_name':'aac','sample_rate':'48000','channels':2,'duration':'5.000000'}],"
            + "'format':{'format_name':'mp3','duration':'5.000000'}}"));

        info.VideoStreams.Should().BeEmpty();
        info.AudioStreams.Should().ContainSingle().Which.CodecName.Should().Be("aac");
        info.HasVideo.Should().BeFalse();
        info.HasAudio.Should().BeTrue();
        info.Container.Should().Be("mp3");
        info.ExtraStreams.Should().Be(0);
    }

    [Fact]
    [Trait("case", "SC-probe-R6-S2")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R6_S2_AVideoOnlyFile_HasNoAudioStreams_AndOneVideoStream()
    {
        var info = await ProbedInfo(J(
            "{'streams':[{'index':0,'codec_type':'video','codec_name':'h264','width':320,'height':240}],"
            + "'format':{'format_name':'matroska,webm','duration':'5.000000'}}"));

        info.AudioStreams.Should().BeEmpty();
        info.VideoStreams.Should().ContainSingle().Which.CodecName.Should().Be("h264");
        info.HasVideo.Should().BeTrue();
        info.HasAudio.Should().BeFalse();
        info.Container.Should().Be("matroska,webm");
    }

    [Fact]
    [Trait("case", "SC-probe-R6-S3")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R6_S3_Streams_AreSplitByCodecType_EachListInContainerOrder()
    {
        var info = await ProbedInfo(J(
            "{'streams':[{'index':0,'codec_type':'video','codec_name':'h264'},{'index':1,'codec_type':'audio','codec_name':'aac'},"
            + "{'index':2,'codec_type':'audio','codec_name':'ac3'},{'index':3,'codec_type':'video','codec_name':'hevc'}],"
            + "'format':{'format_name':'mpegts','duration':'5.000000'}}"));

        info.VideoStreams.Select(s => s.CodecName).Should().Equal("h264", "hevc");
        info.AudioStreams.Select(s => s.CodecName).Should().Equal("aac", "ac3");
        info.ExtraStreams.Should().Be(0);
    }

    // ---- R7: the duration's decision table ---------------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-probe-R7-D1")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R7_D1_AFormatDurationOfNA_FallsBackToTheLongestStreamDuration()
    {
        var info = await ProbedInfo(VideoAudioWithFormat("{'format_name':'mpegts','duration':'N/A'}"));

        info.Duration.Should().Be(TimeSpan.FromSeconds(8));
    }

    [Fact]
    [Trait("case", "SC-probe-R7-D2")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R7_D2_AFormatDurationThatDoesNotParse_FallsBackToTheLongestStreamDuration()
    {
        var info = await ProbedInfo(VideoAudioWithFormat("{'format_name':'mpegts','duration':'abc'}"));

        info.Duration.Should().Be(TimeSpan.FromSeconds(8));
    }

    [Fact]
    [Trait("case", "SC-probe-R7-D3")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R7_D3_AFormatDurationShorterThanAStream_StillWins()
    {
        var info = await ProbedInfo(VideoAudioWithFormat("{'format_name':'mpegts','duration':'4.000000'}"));

        info.Duration.Should().Be(TimeSpan.FromSeconds(4), "format.duration is taken whenever it parses, even when a stream is longer");
    }

    [Fact]
    [Trait("case", "SC-probe-R7-D4")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R7_D4_NoFormatBlockAndNoStreamDuration_IsZero_AndTheContainerIsUnknown()
    {
        var info = await ProbedInfo(J("{'streams':[{'index':0,'codec_type':'video','codec_name':'h264'}]}"));

        info.Duration.Should().Be(TimeSpan.Zero);
        info.Container.Should().Be("unknown");
    }

    // ---- R35 / R39: no in-flight dedup for the metadata probe, and the per-stream start time -------------------------------

    [Fact]
    [Trait("case", "SC-probe-R35-S1")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R35_S1_TwoSimultaneousProbesOfOneUncachedFile_EachRunFfprobe_AndStoreEqualResults()
    {
        var runner = new ProbeCountingFfprobeRunner();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.ThenMetadata(_ => gate.Task);
        runner.ThenMetadata(_ => gate.Task);
        var probe = new MediaProbe(runner);
        var file = Clip();

        var a = probe.ProbeAsync(file);
        var b = probe.ProbeAsync(file);
        runner.MetadataCallCount.Should().Be(2, "both calls reached ffprobe before the gate opened: the metadata probe has no in-flight dedup");

        gate.SetResult(ProbeCountingFfprobeRunner.MetadataJson(10));
        var results = await Task.WhenAll(a, b);

        foreach (var result in results)
        {
            result.Should().BeOfType<ProbeResult.ProbeSucceeded>().Which.Info.Duration.Should().Be(TimeSpan.FromSeconds(10));
        }

        var third = await probe.ProbeAsync(file);
        third.Should().BeOfType<ProbeResult.ProbeSucceeded>().Which.Info.Duration.Should().Be(TimeSpan.FromSeconds(10));
        runner.MetadataCallCount.Should().Be(2, "the result both calls stored now serves the third from the cache");
    }

    [Fact]
    [Trait("case", "SC-probe-R39-F1")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R39_F1_AStreamStartTimeThatDoesNotParse_IsNull_WhileItsNeighbourKeepsItsOwn()
    {
        var info = await ProbedInfo(J(
            "{'streams':[{'index':0,'codec_type':'video','codec_name':'h264','start_time':'abc'},"
            + "{'index':1,'codec_type':'audio','codec_name':'aac','start_time':'1.443444'}],"
            + "'format':{'format_name':'mpegts','duration':'5.000000','start_time':'1.443444'}}"));

        info.VideoStreams[0].StartTime.Should().BeNull();
        info.AudioStreams[0].StartTime.Should().NotBeNull();
        info.AudioStreams[0].StartTime!.Value.TotalSeconds.Should().BeApproximately(1.443444, 1e-6);
    }

    // ---- R40: is this keyframe an IDR? --------------------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-probe-R40-S1")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_S1_AnIdrSliceInLengthPrefixedFraming_IsTrue_AfterOneQueryThatNamesTheKeyframe()
    {
        var runner = Anchor(Tail(Idr()));
        var probe = new MediaProbe(runner);
        var file = Clip();

        var answer = await probe.IsIdrKeyframeAsync(file, At2);

        answer.Should().BeTrue();
        var run = runner.Runs.Should().ContainSingle("one ffprobe query reads the one packet").Subject;
        AssertPair(run, "-select_streams", "v:0");
        AssertPair(run, "-read_intervals", "2.001%+#1");
        AssertPair(run, "-show_entries", "packet=pts_time,dts_time,flags,size,data:stream=is_avc,nal_length_size");
        run.Should().Contain("-show_data");
        AssertPair(run, "-print_format", "json");
        AssertPair(run, "-i", file);
    }

    [Fact]
    [Trait("case", "SC-probe-R40-S2")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_S2_AFirstNalHeaderOf0x41_ANonIdrSlice_IsFalse()
    {
        var probe = new MediaProbe(Anchor(Tail(Idr(data: NonIdrLen4))));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-probe-R40-S3")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_S3_AnIdrSliceBehindAnAnnexBStartCode_IsTrue()
    {
        var probe = new MediaProbe(Anchor(Tail(Idr(data: IdrAnnexB), "{'is_avc':'false'}")));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeTrue();
    }

    [Fact]
    [Trait("case", "SC-probe-R40-S4")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_S4_APacketWithNoPts_IsTimedByItsDts()
    {
        var probe = new MediaProbe(Anchor(Tail(Pkt(null, "2.000000", "K__", "9", IdrLen4))));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeTrue("the time falls back to dts_time when there is no pts_time");
    }

    [Fact]
    [Trait("case", "SC-probe-R40-S5")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_S5_OneByteNalLengths_TheLowestAcceptedSize_ReadAsIdr()
    {
        var probe = new MediaProbe(Anchor(Tail(Idr(size: "6", data: IdrLen1), "{'is_avc':'true','nal_length_size':'1'}")));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeTrue();
    }

    [Fact]
    [Trait("case", "SC-probe-R40-F1")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_F1_ABlankPath_IsNull_NoException_AndNoQueryRuns()
    {
        var runner = Anchor(Tail(Idr()));
        var probe = new MediaProbe(runner);

        var answer = await probe.IsIdrKeyframeAsync("   ", At2);

        answer.Should().BeNull();
        runner.Runs.Should().BeEmpty("a blank path is answered before ffprobe is asked");
    }

    [Fact]
    [Trait("case", "SC-probe-R40-F2")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_F2_AnFfprobeExceptionFromTheQuery_IsNull_NotAThrow()
    {
        var probe = new MediaProbe(Anchor(tailThrows: new FfprobeException(1, new[] { "boom" })));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-probe-R40-F3")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_F3_OutputThatIsNotJson_IsNull_NotAThrow()
    {
        var probe = new MediaProbe(Anchor("not json"));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-probe-R40-F4")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_F4_NoPacketAtAll_IsNull()
    {
        var probe = new MediaProbe(Anchor(J("{'packets':[]}")));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-probe-R40-F5")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_F5_AFirstPacketThatIsNotFlaggedK_IsNull_EvenWhenTheSecondIs()
    {
        var probe = new MediaProbe(Anchor(Tail(Idr(flags: "__") + "," + Idr(flags: "K__"))));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeNull("only the first packet is read");
    }

    [Fact]
    [Trait("case", "SC-probe-R40-F6")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_F6_NoStreamsKey_SoNoFraming_IsNull()
    {
        var probe = new MediaProbe(Anchor(Tail(Idr(), stream: null)));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeNull("with no framing the bytes cannot be read");
    }

    [Fact]
    [Trait("case", "SC-probe-R40-F7")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_F7_ALengthSizeAbove4_IsNull()
    {
        // Defence in depth: H264Packet.FirstPictureKind also answers Unknown for a length size above 4, so no input isolates the
        // probe's own upper bound; the case proves the answer, not which of the two layers gives it.
        var probe = new MediaProbe(Anchor(Tail(Idr(), "{'is_avc':'true','nal_length_size':'5'}")));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-probe-R40-F8")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_F8_ALengthSizeBelow1_IsNull()
    {
        // The bytes are an Annex B IDR (the framing FirstPictureKind reads for a length size of 0), so a probe that let a 0 through
        // would answer true: only the bound itself makes this null.
        var probe = new MediaProbe(Anchor(Tail(Idr(data: IdrAnnexB), "{'is_avc':'true','nal_length_size':'0'}")));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-probe-R40-F9")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_F9_APacketSizeThatDoesNotParse_IsNull()
    {
        var probe = new MediaProbe(Anchor(Tail(Idr(size: "abc"))));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-probe-R40-F10")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_F10_BytesThatAreNotAHexDump_AreNull()
    {
        var probe = new MediaProbe(Anchor(Tail(Idr(data: "hello world, not a dump"))));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-probe-R40-F11")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_F11_ACancellationFromTheQuery_PropagatesAndIsNotSwallowedAsNull()
    {
        var probe = new MediaProbe(Anchor(tailThrows: new OperationCanceledException()));
        var file = Clip();

        Func<Task> act = () => probe.IsIdrKeyframeAsync(file, At2);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    [Trait("case", "SC-probe-R40-B1")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_B1_APacket2MsAfterTheKeyframe_IsInsideTheTolerance_AndAnswered()
    {
        var probe = new MediaProbe(Anchor(Tail(Idr("2.002000"))));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeTrue("0.002 s after: inside the 2 ms tolerance");
    }

    [Fact]
    [Trait("case", "SC-probe-R40-B2")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_B2_APacket3MsAfterTheKeyframe_IsBeyondTheTolerance_AndIsNull()
    {
        var probe = new MediaProbe(Anchor(Tail(Idr("2.003000"))));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeNull("3 ms after: beyond the tolerance");
    }

    [Fact]
    [Trait("case", "SC-probe-R40-B3")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_B3_APacketExactly2MsBeforeTheKeyframe_IsInsideTheTolerance_AndAnswered()
    {
        var probe = new MediaProbe(Anchor(Tail(Idr("1.998000"))));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeTrue("exactly 2 ms before: only MORE than 2 ms is refused");
    }

    [Fact]
    [Trait("case", "SC-probe-R40-B4")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R40_B4_APacket3MsBeforeTheKeyframe_IsBeyondTheTolerance_AndIsNull()
    {
        var probe = new MediaProbe(Anchor(Tail(Idr("1.997000"))));

        (await probe.IsIdrKeyframeAsync(Clip(), At2)).Should().BeNull("3 ms before: beyond the tolerance");
    }

    // ---- R9 / R11 / R17: the keyframe list ----------------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-probe-R9-F1")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R9_F1_ABlankPath_ThrowsArgumentException_AndNoQueryRuns()
    {
        var runner = new QueryAwareFfprobeRunner(J("{'packets':[]}"), "{}");
        var probe = new MediaProbe(runner);

        Func<Task> act = () => probe.GetKeyframesAsync("   ");

        await act.Should().ThrowAsync<ArgumentException>();
        runner.PacketCallCount.Should().Be(0);
        runner.FrameCallCount.Should().Be(0);
    }

    [Fact]
    [Trait("case", "SC-probe-R9-F2")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R9_F2_ANullPath_ThrowsArgumentException_AndNoQueryRuns()
    {
        var runner = new QueryAwareFfprobeRunner(J("{'packets':[]}"), "{}");
        var probe = new MediaProbe(runner);

        Func<Task> act = () => probe.GetKeyframesAsync(null!);

        await act.Should().ThrowAsync<ArgumentException>("an ArgumentNullException is a subtype and would do too");
        runner.PacketCallCount.Should().Be(0);
        runner.FrameCallCount.Should().Be(0);
    }

    [Fact]
    [Trait("case", "SC-probe-R11-S1")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R11_S1_TheFrameScan_ReturnsItsKeyframesSortedAndDistinct()
    {
        var frames = J(
            "{'frames':[{'media_type':'video','key_frame':1,'pts_time':'2.000000'},"
            + "{'media_type':'video','key_frame':1,'pts_time':'0.000000'},"
            + "{'media_type':'video','key_frame':1,'pts_time':'2.000000'}]}");
        var probe = new MediaProbe(new QueryAwareFfprobeRunner(J("{'packets':[]}"), frames));

        var keyframes = await probe.GetKeyframesAsync(Clip("frames.txt", "not an mp4"));

        keyframes.Should().Equal(TimeSpan.Zero, At2);
        probe.LastScanPath.Should().Be(KeyframeScanPath.Frames, "the packet list was empty, so the frame scan answered");
    }

    [Fact]
    [Trait("case", "SC-probe-R11-S2")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R11_S2_AnyOrderOfTheSamePacketTimes_GivesTheSameSortedDistinctList_Seed20261110()
    {
        var file = Clip("packets.txt", "not an mp4");
        var times = new[] { 0, 1, 1, 2, 3, 3, 4 };
        var expected = Enumerable.Range(0, 5).Select(s => TimeSpan.FromSeconds(s)).ToArray();
        var rng = new Random(20261110);

        for (var draw = 0; draw < 50; draw++)
        {
            var shuffled = times.ToArray();
            for (var i = shuffled.Length - 1; i > 0; i--)
            {
                var j = rng.Next(i + 1);
                (shuffled[i], shuffled[j]) = (shuffled[j], shuffled[i]);
            }

            var packets = string.Join(",", shuffled.Select(t => KPacket($"{t}.000000")));
            var probe = new MediaProbe(new QueryAwareFfprobeRunner(J("{'packets':[" + packets + "]}"), "{}"));

            var keyframes = await probe.GetKeyframesAsync(file);

            keyframes.Should().Equal(expected, $"draw {draw} listed the packets in the order {string.Join(" ", shuffled)}");
        }
    }

    [Fact]
    [Trait("case", "SC-probe-R17-S1")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R17_S1_AFileWhoseLengthChangedButNotItsMtime_IsScannedAgain()
    {
        var file = Clip("grow.txt", "short");
        File.SetLastWriteTimeUtc(file, T0);
        var runner = new QueryAwareFfprobeRunner(TwoKeyframes(), "{}");
        var probe = new MediaProbe(runner);

        await probe.GetKeyframesAsync(file);
        runner.PacketCallCount.Should().Be(1);

        File.WriteAllText(file, "a-much-longer-body");
        File.SetLastWriteTimeUtc(file, T0);
        File.GetLastWriteTimeUtc(file).Should().Be(T0, "the case changes the length alone");
        await probe.GetKeyframesAsync(file);
        runner.PacketCallCount.Should().Be(2, "a different length is a different cache key");

        await probe.GetKeyframesAsync(file);
        runner.PacketCallCount.Should().Be(2, "the second scan is cached under the new key");
    }

    [Fact]
    [Trait("case", "SC-probe-R17-S2")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task SC_probe_R17_S2_AFileWhoseMtimeChangedButNotItsLength_IsScannedAgain()
    {
        var file = Clip("touch.txt", "short");
        File.SetLastWriteTimeUtc(file, T0);
        var length = new FileInfo(file).Length;
        var runner = new QueryAwareFfprobeRunner(TwoKeyframes(), "{}");
        var probe = new MediaProbe(runner);

        await probe.GetKeyframesAsync(file);
        runner.PacketCallCount.Should().Be(1);

        File.SetLastWriteTimeUtc(file, T0.AddMinutes(1));
        new FileInfo(file).Length.Should().Be(length, "the case changes the mtime alone");
        await probe.GetKeyframesAsync(file);
        runner.PacketCallCount.Should().Be(2, "a different mtime is a different cache key");

        await probe.GetKeyframesAsync(file);
        runner.PacketCallCount.Should().Be(2, "the second scan is cached under the new key");
    }

    // ---- Assertion helpers --------------------------------------------------------------------------------------------------

    /// <summary>The run holds <paramref name="flag"/> immediately followed by <paramref name="value"/>.</summary>
    private static void AssertPair(string[] run, string flag, string value)
    {
        var at = Array.IndexOf(run, flag);
        at.Should().BeGreaterThanOrEqualTo(0, $"the query passes {flag}");
        run[at + 1].Should().Be(value, $"the value of {flag}");
    }
}
