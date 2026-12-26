using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-354 (SPEC-003 I39) - which clips a Join names as opening in the middle of a group, what it asks of them, and the HEVC packet
/// read in an MP4's or Matroska file's own framing. No ffmpeg.
/// </summary>
public sealed class JoinOpenGopTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-t354u-" + Guid.NewGuid().ToString("N"));

    public JoinOpenGopTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static StreamInfo Picture(int index, int width, int height, bool cover = false) =>
        new(index, cover ? "mjpeg" : "hevc", "video", width, height, "yuv420p", null, null, "1/15360", StartTime: S(0), IsCoverPicture: cover);

    private sealed class OpeningProbe : IMediaProbe, IOpeningKeyframeProbe
    {
        private readonly Func<string, bool?> _opens;
        private readonly StreamInfo[] _video;

        public OpeningProbe(Func<string, bool?> opens, params StreamInfo[] video)
        {
            _opens = opens;
            _video = video.Length == 0 ? new[] { Picture(0, 320, 240) } : video;
        }

        public List<(string Name, int Stream, string Codec)> Asked { get; } = new();

        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) =>
            Task.FromResult(ProbeResult.Success(new MediaInfo(S(5), "matroska,webm", _video, Array.Empty<StreamInfo>())));

        public Task<bool?> OpensMidGroupAsync(string path, int videoStreamIndex, string codec, CancellationToken ct = default)
        {
            Asked.Add((Path.GetFileName(path), videoStreamIndex, codec));
            return Task.FromResult(_opens(Path.GetFileName(path)));
        }

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) =>
            throw new NotSupportedException();

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => throw new NotSupportedException();
    }

    private sealed class Writes : IFfmpegRunner
    {
        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            File.WriteAllText(args.ToList()[^1], "joined");
            return Task.FromResult(new FfmpegResult(0, Array.Empty<string>()));
        }
    }

    private async Task<JoinResult> JoinAsync(IMediaProbe probe, int count)
    {
        var clips = Enumerable.Range(1, count).Select(i => Path.Combine(_dir, $"clip{i}.mkv")).ToArray();
        foreach (var clip in clips)
        {
            File.WriteAllText(clip, "clip");
        }

        var result = await new JoinEngine(new Writes(), probe, new ErrorLogWriter(Path.Combine(_dir, "logs")))
            .JoinAsync(new JoinRequest(clips, Path.Combine(_dir, "joined.mkv")));
        result.Success.Should().BeTrue();
        return result;
    }

    // serves-spec: SPEC-003#I39 - every clip after the first is asked, the first one never, and the one that opens mid group is named.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task ALaterClipThatOpensMidGroup_IsNamed_AndTheFirstIsNotAsked()
    {
        var probe = new OpeningProbe(name => name == "clip2.mkv");

        var result = await JoinAsync(probe, 3);

        probe.Asked.Select(a => a.Name).Should().Equal("clip2.mkv", "clip3.mkv");
        result.Warning.Should().Be(
            "Clip 2 opens on pictures that need what came before them in the video it was cut from. "
            + "Unless the clip ahead of it here is that part, the joint may show a few broken pictures.");
    }

    // serves-spec: SPEC-003#I39 - several such clips are named together.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task SeveralClipsThatOpenMidGroup_AreNamedTogether()
    {
        var result = await JoinAsync(new OpeningProbe(_ => true), 4);

        result.Warning.Should().StartWith("Clips 2, 3 and 4 open on pictures that need what came before them");
    }

    // serves-spec: SPEC-003#I39 - a clip that does not, one that cannot be told, and a join of one clip say nothing.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData(false, 2)]
    [InlineData(null, 2)]
    [InlineData(true, 1)]
    public async Task NothingIsSaid_WhereNoLaterClipIsKnownToOpenMidGroup(bool? opens, int count) =>
        (await JoinAsync(new OpeningProbe(_ => opens), count)).Warning.Should().BeNull();

    // serves-spec: SPEC-003#I39 - the picture asked about is the largest that is not a cover.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task TheMainPictureIsAsked_NotACoverOrAThumbnail()
    {
        var probe = new OpeningProbe(
            _ => false, Picture(0, 4000, 4000, cover: true), Picture(1, 160, 90), Picture(2, 1920, 1080));

        await JoinAsync(probe, 2);

        probe.Asked.Should().Equal(("clip2.mkv", 2, "hevc"));
    }

    private static byte[] Bytes(string hex) => Convert.FromHexString(hex.Replace(" ", string.Empty, StringComparison.Ordinal));

    // serves-spec: SPEC-003#I39 - HEVC units behind their lengths, as an MP4 or Matroska file holds them: CRA (21) then RASL (9) is
    // open, a trailing picture or an IDR is not.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData(4, "00000003 2A01AF", "00000003 1201AF", true)]
    [InlineData(4, "00000003 4001AF 00000003 2A01AF", "00000003 1201AF", true)] // behind a parameter set
    [InlineData(2, "0003 2A01AF", "0003 1201AF", true)]
    [InlineData(1, "03 2A01AF", "03 1201AF", true)]
    [InlineData(4, "00000003 2A01AF", "00000003 0201AF", false)]
    [InlineData(4, "00000003 2601AF", "00000003 1201AF", false)] // IDR
    [InlineData(4, "00000003 2A01AF", "", false)]
    public void Hevc_IsOpen_WithLengths(int size, string keyframe, string next, bool open) =>
        HevcPacket.IsOpen(Bytes(keyframe), Bytes(next), size).Should().Be(open);

    // serves-spec: SPEC-003#I39 - how a first picture is coded, by each codec's own header: from itself, from earlier ones, or
    // from both sides (a leading picture).
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("h264", "00000001 41 9A", "Predicted")] // slice_type 5: P
    [InlineData("h264", "00000001 01 9E", "Bidirectional")] // slice_type 6: B
    [InlineData("h264", "00000001 01 A8", "Bidirectional")] // first_mb 0, slice_type 1: B
    [InlineData("h264", "00000001 41 88", "Intra")] // slice_type 7: I
    [InlineData("h264", "00000001 65 88", "Intra")] // IDR
    [InlineData("mpeg2video", "00000100 000FFFF8", "Intra")]
    [InlineData("mpeg2video", "00000100 0017FFF8", "Predicted")]
    [InlineData("mpeg1video", "00000100 001FFFF8", "Bidirectional")]
    [InlineData("mpeg4", "000001B6 10", "Intra")]
    [InlineData("mpeg4", "000001B6 50", "Predicted")]
    [InlineData("mpeg4", "000001B6 90", "Bidirectional")]
    [InlineData("hevc", "00000001 2A01", "Intra")] // CRA
    [InlineData("hevc", "00000001 0201", "Predicted")] // a trailing picture
    public void ThePictureCoding_IsReadFromTheHeader(string codec, string packet, string coding) =>
        CodingOf(codec, Bytes(packet)).Should().Be(Enum.Parse<PictureCoding>(coding));

    // serves-spec: SPEC-003#I39 - no picture header, or one cut short, is no answer.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("h264", "00000001 67 42")] // a parameter set alone
    [InlineData("h264", "00000001 41")] // no slice header
    [InlineData("mpeg2video", "00000100 00")]
    [InlineData("mpeg4", "000001B3 00")]
    [InlineData("vp9", "00000100 000FFFF8")]
    [InlineData("hevc", "00000001 4001")]
    public void ThePictureCoding_IsNull_WhereNoneIsReached(string codec, string packet) =>
        CodingOf(codec, Bytes(packet)).Should().BeNull();

    private static PictureCoding? CodingOf(string codec, byte[] data) => codec switch
    {
        "h264" => H264Packet.FirstSliceCoding(data, 0, data.Length),
        "hevc" => HevcPacket.Coding(data, 0),
        _ => MpegGroupHeader.Coding(data, codec),
    };

    // serves-spec: SPEC-003#I39 - a unit that runs past what was read, or a length of nothing, ends the walk with no answer.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("FFFFFFFF 4001AF")]
    [InlineData("00000003 4001AF 00000000")]
    [InlineData("0000")]
    public void Hevc_IsNull_WhereNoPictureUnitIsReached(string keyframe) =>
        HevcPacket.IsOpen(Bytes(keyframe), Array.Empty<byte>(), 4).Should().BeNull();
}
