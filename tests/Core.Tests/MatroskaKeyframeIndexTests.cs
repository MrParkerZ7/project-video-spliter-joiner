using FluentAssertions;
using VideoSplitJoiner.Core.Media;
using Xunit;
using B = VideoSplitJoiner.Core.Tests.MatroskaBuilder;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-369 — the Matroska Cues reader on built files, with no ffmpeg: the times it computes, where it finds the Cues, and every shape
/// it declines. The real files are in <see cref="MatroskaKeyframeIndexParityTests"/>.
/// </summary>
[Trait("serves-spec", "SPEC-004")]
public sealed class MatroskaKeyframeIndexTests
{
    private static SampleTableKeyframes? Read(byte[] file, out string? reason) =>
        MatroskaKeyframeIndex.TryRead(() => new MemoryStream(file, writable: false), out reason);

    private static SampleTableKeyframes Read(B builder)
    {
        var read = Read(builder.Build(), out var reason);
        read.Should().NotBeNull("the file is one the reader reads, but it declined: {0}", reason);
        return read!;
    }

    private static TimeSpan[] Seconds(params double[] seconds) => seconds.Select(TimeSpan.FromSeconds).ToArray();

    [Fact]
    public void TheCueTimes_AreTheKeyframes_AndNoClusterIsRead()
    {
        var file = new B { ClusterBytes = 1_000_000 }.Build();

        var read = Read(file, out var reason);

        read.Should().NotBeNull(reason);
        read!.Keyframes.Should().Equal(Seconds(0, 1, 2));
        read.FromCues.Should().BeTrue();
        read.JudgeLastInSequence.Should().BeFalse("only an AV1 tail window starts a keyframe earlier");
        read.BytesRead.Should().BeLessThan(1_000, "the cluster is skipped, not read");
    }

    [Theory]
    [InlineData(100_000ul, 12_345ul, 1.2345)]
    [InlineData(1ul, 1_500_000_123ul, 1.5)]
    [InlineData(22_675ul, 44_101ul, 0.999990)] // 0.999990175 s: a scale that does not divide a second
    public void ATime_IsTheCueTimeInTheSegmentsScale_ToTheMicrosecond(ulong scale, ulong time, double seconds)
    {
        var read = Read(new B { TimestampScale = scale, CuePoints = new() { (0, 1, null), (time, 1, null) } });

        read.Keyframes.Should().Equal(Seconds(0, seconds));
    }

    [Fact]
    public void WithNoTimestampScale_AUnitIsAMillisecond() =>
        Read(new B { TimestampScale = null }).Keyframes.Should().Equal(Seconds(0, 1, 2));

    [Theory]
    [InlineData("V_MPEG4/ISO/AVC", false)]
    [InlineData("V_MPEGH/ISO/HEVC", false)]
    [InlineData("V_VP9", false)]
    [InlineData("V_AV1", true)]
    public void AMeasuredCodec_IsRead_AndAv1sTailIsJudgedInSequence(string codec, bool judged) =>
        Read(new B { TrackEntries = new() { B.Video(1, codec) } }).JudgeLastInSequence.Should().Be(judged);

    [Theory]
    [InlineData("Lavf")]
    [InlineData("Lavf58.76.100")]
    [InlineData("libebml v1.4.5 + libmatroska v1.7.1")]
    public void AMeasuredWriter_IsTrusted(string writer) =>
        Read(new B { MuxingApp = writer }).Keyframes.Should().HaveCount(3);

    [Fact]
    public void WebM_IsReadToo() => Read(new B { DocType = "webm", TrackEntries = new() { B.Video(1, "V_VP9") } }).Keyframes.Should().HaveCount(3);

    [Fact]
    public void CuesBeforeTheCluster_AreFoundByTheWalk_WithNoSeekHead() =>
        Read(new B { CuesBeforeTheCluster = true, WithSeekHead = false }).Keyframes.Should().Equal(Seconds(0, 1, 2));

    [Fact]
    public void ASecondSeekHead_IsFollowedToTheCues() =>
        Read(new B { NestedSeekHead = true }).Keyframes.Should().Equal(Seconds(0, 1, 2));

    [Fact]
    public void OnlyTheFirstVideoTracksCues_Count()
    {
        var read = Read(new B
        {
            TrackEntries = new() { B.Audio(1), B.Video(2, "V_MPEG4/ISO/AVC"), B.Video(3, "V_VP9") },
            CuePoints = new() { (0, 1, null), (10, 2, null), (500, 3, null), (700, 1, null), (1000, 2, null) },
            ExtraCues = new() { B.El(B.Void, new byte[5]) },
        });

        read.Keyframes.Should().Equal(Seconds(0.01, 1));
    }

    [Fact]
    public void TwoCuePointsOfOneTime_AreOneKeyframe() =>
        Read(new B { CuePoints = new() { (0, 1, null), (1000, 1, null), (1000, 1, null) } }).Keyframes.Should().Equal(Seconds(0, 1));

    public static TheoryData<string, string> Declines => new()
    {
        { "doctype", "the EBML document is not matroska or webm" },
        { "size length", "an EBML version or length the reader does not read" },
        { "writer", "written by 'Chrome', which is not measured to index every keyframe" },
        { "no writer", "written by 'nobody', which is not measured to index every keyframe" },
        { "scale zero", "a time scale of 0" },
        { "codec", "video codec 'V_MPEG2' is not H.264, HEVC, AV1 or VP9" },
        { "one reference", "H.264 with one reference picture, or with no sequence header the reader can read" },
        { "no header", "H.264 with one reference picture, or with no sequence header the reader can read" },
        { "first track codec", "video codec 'V_MPEG4/ISO/ASP' is not H.264, HEVC, AV1 or VP9" },
        { "no codec", "video codec 'nobody' is not H.264, HEVC, AV1 or VP9" },
        { "codec delay", "a video track with a codec delay, its own time scale, encryption or no number" },
        { "track scale", "a video track with a codec delay, its own time scale, encryption or no number" },
        { "encrypted", "a video track with a codec delay, its own time scale, encryption or no number" },
        { "no video", "no video track" },
        { "unknown size", "a segment of unknown size (a live or unfinished recording)" },
        { "truncated", "the segment runs past the end of the file (truncated)" },
        { "trailing", "bytes after the segment" },
        { "no cues", "no Cues element" },
        { "cue outside", "a cue points outside the file" },
        { "times back", "cue times or clusters that go back" },
        { "clusters back", "cue times or clusters that go back" },
        { "one keyframe", "fewer than two keyframes in the Cues" },
        { "audio cues only", "fewer than two keyframes in the Cues" },
        { "no time", "a cue point with no time" },
        { "no position", "a cue point without a track and a cluster" },
        { "stray element", "an unexpected element in the Cues" },
        { "two infos", "two Info, Tracks or Cues elements" },
        { "many elements", "more than 256 top-level elements before the first cluster" },
    };

    private static B Shape(string name) => name switch
    {
        "doctype" => new B { DocType = "other" },
        "size length" => new B { MaxSizeLength = 9 },
        "writer" => new B { MuxingApp = "Chrome" },
        "no writer" => new B { MuxingApp = null },
        "scale zero" => new B { TimestampScale = 0 },
        "codec" => new B { TrackEntries = new() { B.Video(1, "V_MPEG2") } },
        "one reference" => new B { TrackEntries = new() { B.Track(1, 1, "V_MPEG4/ISO/AVC", B.Private(B.AvcC(1))) } },
        "no header" => new B { TrackEntries = new() { B.Track(1, 1, "V_MPEG4/ISO/AVC") } },
        "first track codec" => new B { TrackEntries = new() { B.Video(1, "V_MPEG4/ISO/ASP"), B.Video(2, "V_MPEG4/ISO/AVC") } },
        "no codec" => new B { TrackEntries = new() { B.Track(1, 1, null) } },
        "codec delay" => new B { TrackEntries = new() { B.Video(1, "V_VP9", B.U(0x56AA, 5)) } },
        "track scale" => new B { TrackEntries = new() { B.Video(1, "V_VP9", B.F(0x23314F, 0.5)) } },
        "encrypted" => new B { TrackEntries = new() { B.Video(1, "V_VP9", B.El(0x6D80, B.El(0x6240, B.U(0x5033, 1)))) } },
        "no video" => new B { TrackEntries = new() { B.Audio(1) } },
        "unknown size" => new B { UnknownSegmentSize = true },
        "truncated" => new B { SegmentSizeExcess = 10 },
        "trailing" => new B { TrailingBytes = 10 },
        "no cues" => new B { WithCues = false },
        "cue outside" => new B { CuePoints = new() { (0, 1, null), (1000, 1, 1_000_000_000) } },
        "times back" => new B { CuePoints = new() { (0, 1, null), (1000, 1, null), (500, 1, null) } },
        "clusters back" => new B { CuePoints = new() { (0, 1, 20), (1000, 1, 10) } },
        "one keyframe" => new B { CuePoints = new() { (0, 1, null) } },
        "audio cues only" => new B { TrackEntries = new() { B.Audio(1), B.Video(2, "V_VP9") } },
        "no time" => new B { ExtraCues = new() { B.El(B.CuePoint, B.El(B.CueTrackPositions, B.U(B.CueTrack, 1), B.U(B.CueClusterPosition, 1))) } },
        "no position" => new B { ExtraCues = new() { B.El(B.CuePoint, B.U(B.CueTime, 3000), B.El(B.CueTrackPositions, B.U(B.CueTrack, 1))) } },
        "stray element" => new B { ExtraCues = new() { B.U(B.CueTime, 3000) } },
        "two infos" => new B { ExtraTopLevel = new() { B.El(B.Info, B.S(0x4D80, "Lavf")) } },
        "many elements" => new B { ExtraTopLevel = Enumerable.Range(0, 260).Select(_ => B.El(B.Void)).ToList() },
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };

    [Theory]
    [MemberData(nameof(Declines))]
    public void AShapeItWasNotCheckedAgainst_IsDeclined_AndSaysWhy(string shape, string why)
    {
        Read(Shape(shape).Build(), out var reason).Should().BeNull();

        reason.Should().Be(why);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(6)]
    public void TheReferencePictures_AreReadFromTheSequenceHeader(int references) =>
        H264Packet.MaxReferenceFrames(B.AvcC(references)).Should().Be(references);

    // T-431: a picture uses whichever parameter set its picture parameter set names, so the fewest of them is what counts.
    [Theory]
    [InlineData(1, 4, 1)]
    [InlineData(4, 1, 1)]
    [InlineData(2, 4, 2)]
    public void WithTwoSequenceHeaders_TheFewestReferencePicturesAreSaid(int first, int second, int fewest) =>
        H264Packet.MaxReferenceFrames(B.AvcC(first, second)).Should().Be(fewest);

    [Fact]
    public void ASecondSequenceHeaderThatCannotBeRead_LeavesTheRecordSayingNothing()
    {
        var record = B.AvcC(4, 4);
        var second = B.AvcC(4).Length;
        for (var length = second; length < record.Length - 1; length++)
        {
            H264Packet.MaxReferenceFrames(record.AsSpan(0, length)).Should().BeNull($"cut to {length} bytes");
        }

        var otherUnit = (byte[])record.Clone();
        otherUnit[second + 2] = 0x68;
        H264Packet.MaxReferenceFrames(otherUnit).Should().BeNull();
    }

    [Fact]
    public void AnAvcRecordCutShort_OrWithNoSequenceHeader_SaysNothing_AndNeverThrows()
    {
        var record = B.AvcC(4);
        for (var length = 0; length < record.Length - 1; length++)
        {
            H264Packet.MaxReferenceFrames(record.AsSpan(0, length)).Should().BeNull($"cut to {length} bytes");
        }

        var noSps = (byte[])record.Clone();
        noSps[5] = 0xE0;
        H264Packet.MaxReferenceFrames(noSps).Should().BeNull();
        var otherUnit = (byte[])record.Clone();
        otherUnit[8] = 0x68;
        H264Packet.MaxReferenceFrames(otherUnit).Should().BeNull();
    }

    [Fact]
    public void AFileThatIsNoMatroskaFile_IsDeclined()
    {
        Read(new byte[] { 0x1A, 0x45, 0xDF, 0xA3 }, out var broken).Should().BeNull();
        broken.Should().Be("an element header is broken or runs past its parent");

        Read(B.El(B.Void, new byte[8]), out var other).Should().BeNull();
        other.Should().Be("no EBML header first (not a Matroska file)");

        MatroskaKeyframeIndex.Starts(new MemoryStream(new byte[] { 0, 0, 0, 24 })).Should().BeFalse();
        MatroskaKeyframeIndex.Starts(new MemoryStream(new byte[] { 0x1A, 0x45 })).Should().BeFalse();
        MatroskaKeyframeIndex.Starts(new MemoryStream(new B().Build())).Should().BeTrue();
    }

    [Fact]
    public void AFileCutAtAnyByte_IsDeclined_AndNeverThrows()
    {
        var file = new B().Build();

        for (var length = 0; length < file.Length; length++)
        {
            Read(file[..length], out var reason).Should().BeNull($"cut to {length} bytes");
            reason.Should().NotBeNullOrEmpty();
        }
    }

    [Fact]
    public void AnyByteChanged_NeverThrows()
    {
        var file = new B().Build();

        for (var at = 0; at < file.Length; at++)
        {
            foreach (var value in new byte[] { 0x00, 0x01, 0x7F, 0x80, 0xFF })
            {
                var damaged = (byte[])file.Clone();
                damaged[at] = value;

                var act = () => Read(damaged, out _);

                act.Should().NotThrow($"byte {at} set to {value}");
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnOpenThatThrows_IsADecline_NamingOnlyTheKindOfError(bool io)
    {
        MatroskaKeyframeIndex.TryRead(
            () => throw (io ? new IOException(@"C:\secret\name.mkv is locked") : new UnauthorizedAccessException(@"C:\secret\name.mkv")),
            out var reason).Should().BeNull();

        reason.Should().Be(io ? "IOException" : "UnauthorizedAccessException");
    }

    [Fact]
    public void ACancelledRead_Throws_AndIsNoDecline()
    {
        var cancelled = new CancellationToken(canceled: true);

        var act = () => MatroskaKeyframeIndex.TryRead(() => new MemoryStream(new B().Build()), out _, cancelled);

        act.Should().Throw<OperationCanceledException>();
    }
}
