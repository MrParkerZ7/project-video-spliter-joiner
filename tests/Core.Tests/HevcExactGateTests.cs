using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-201 (SPEC-001 I96) - which HEVC sources Exact cuts, and the commands of the HEVC joint. The cuts themselves, on real
/// media, are in <see cref="SmartCutJointTimingIntegrationTests"/>.
/// </summary>
public sealed class HevcExactGateTests
{
    private const string Mp4 = "mov,mp4,m4a,3gp,3g2,mj2";

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static MediaInfo Info(string codec = "hevc", string container = Mp4, bool dolbyVision = false, string timeBase = "1/90000", int pictureAt = 0) => new(
        S(60), container,
        new[] { new StreamInfo(pictureAt, codec, "video", 1920, 1080, "yuv420p10le", null, null, timeBase, HasDolbyVision: dolbyVision) },
        new[] { new StreamInfo(1 - pictureAt, "aac", "audio", null, null, null, 48000, 2, "1/48000") });

    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("hevc", Mp4, "1/90000")]
    [InlineData("h265", Mp4, "1/90000")]
    [InlineData("HEVC", "matroska,webm", "1/1000")]
    public void Hevc_ResolvesToLibx265(string codec, string container, string timeBase)
    {
        SmartCutArgsBuilder.TryResolveEncoders(Info(codec, container, timeBase: timeBase), out var video, out var audio, out var why)
            .Should().BeTrue(why);

        video.Should().Be("libx265");
        audio.Should().Be("aac");
    }

    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(Mp4, true, "frame-exact cutting is not supported yet for Dolby Vision video")]
    [InlineData("flv", false, "frame-exact cutting is not supported yet for HEVC/H.265 video in this kind of file")]
    public void HevcTheJointWasNotProvenOn_IsRefused_WithAReasonAUserCanRead(string container, bool dolbyVision, string reason)
    {
        SmartCutArgsBuilder.TryResolveEncoders(Info(container: container, dolbyVision: dolbyVision), out var video, out _, out var why)
            .Should().BeFalse();

        video.Should().BeNull();
        why.Should().Be(reason);
        why.Should().NotContainAny("(", ")");
    }

    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("\"side_data_list\":[{\"side_data_type\":\"DOVI configuration record\",\"dv_profile\":8}],", true)]
    [InlineData("\"side_data_list\":[{\"side_data_type\":\"Display Matrix\",\"rotation\":-90}],", false)]
    [InlineData("", false)]
    public async Task TheProbe_ReadsADolbyVisionStream(string sideData, bool expected)
    {
        var path = Path.GetTempFileName();
        try
        {
            var json = "{\"streams\":[{\"index\":0,\"codec_name\":\"hevc\"," + sideData + "\"codec_type\":\"video\"}],"
                + "\"format\":{\"format_name\":\"mov,mp4\",\"duration\":\"10\"}}";
            var probed = await new MediaProbe(new FixedJson(json)).ProbeAsync(path);

            probed.Should().BeOfType<ProbeResult.ProbeSucceeded>()
                .Which.Info.VideoStreams[0].HasDolbyVision.Should().Be(expected);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class FixedJson : IFfprobeRunner
    {
        private readonly string _json;

        public FixedJson(string json) => _json = json;

        public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default) => Task.FromResult(_json);
    }

    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void TheHead_HoldsThePictureAlone_WithItsParameterSetsInItsPackets()
    {
        var tokens = SmartCutArgsBuilder.HevcHead("in.mp4", S(5), S(8), Info(pictureAt: 1), "head.mp4").ToList();

        tokens.Should().Equal(
            "-hide_banner", "-nostdin", "-y", "-noautorotate", "-ss", "5", "-i", "in.mp4", "-t", "3", "-map", "0:1",
            "-c:v", "libx265", "-preset", "superfast", "-crf", "18", "-x265-params", "repeat-headers=1", "-tag:v", "hev1",
            "-pix_fmt", "yuv420p10le", "-s", "1920x1080", "-video_track_timescale", "90000", "head.mp4");
    }

    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(Mp4, "1/90000", "90000")]
    [InlineData("matroska,webm", "1/1000", "1000")]
    public void TheCopiedPart_IsACopy_OnTheSourcesClock(string container, string timeBase, string timescale)
    {
        var args = SmartCutArgsBuilder.HevcTailCopy("tail.txt", S(4), Info(container: container, timeBase: timeBase), "tail.mp4");

        args.ToList().Should().Equal(
            "-hide_banner", "-nostdin", "-y", "-copyts", "-f", "concat", "-safe", "0", "-i", "tail.txt", "-map", "0:0", "-c", "copy", "-t", "5",
            "-bsf:v", @"setts=pts=PTS-STARTPTS:dts=DTS-STARTPTS,noise=drop=lt(pts*tb\,-0.0005),hevc_mp4toannexb", "-video_track_timescale", timescale, "-tag:v", "hev1", "tail.mp4");
        Join.JoinArgsBuilder.SatisfiesCopyInvariant(args.ToList()).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void TheJointList_OpensOnNothingOfTheCopiedPart()
    {
        var lines = SmartCutArgsBuilder.RenderHevcJointList("head.mp4", S(1.5), "tail.mp4").Split('\n', StringSplitOptions.RemoveEmptyEntries);

        lines.Where(l => !l.StartsWith("file ", StringComparison.Ordinal))
            .Should().Equal("outpoint -100", "duration 0", "inpoint 0", "duration 1.5", "inpoint 0");
        lines.Where(l => l.StartsWith("file ", StringComparison.Ordinal)).Select(l => l.Contains("tail.mp4", StringComparison.Ordinal))
            .Should().Equal(true, false, true);
    }

    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void TheJoin_TakesThePictureFromTheFirstPlace_AndTheSoundFromTheSource()
    {
        var mp4 = SmartCutArgsBuilder.HevcJointCopy("l.txt", "in.mp4", S(5), S(7), Info(pictureAt: 1), "out.mp4").ToList();
        mp4.Should().ContainInOrder("-map", "1:0", "-map", "0:0");
        mp4.Should().ContainInOrder("-tag:v", "hev1");

        var mkv = SmartCutArgsBuilder.HevcJointCopy("l.txt", "in.mkv", S(5), null, Info(container: "matroska,webm", timeBase: "1/1000"), "out.mkv").ToList();
        mkv.Should().ContainInOrder("-map", "0:0", "-map", "1:1").And.NotContain("-tag:v");
    }

    // The NAL unit type of each packet's first picture, in length-prefixed units: 19 and 20 are IDRs, 21 a clean random access picture,
    // 6 to 9 leading pictures.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(20, 1, true)]
    [InlineData(19, 1, true)]
    [InlineData(19, 7, false)]
    [InlineData(21, 1, false)]
    [InlineData(21, 9, false)]
    [InlineData(1, 1, false)]
    [InlineData(20, -1, true)] // the last picture of the file
    [InlineData(-1, 1, null)]
    public void StartsClean_IsAnIdrWithNothingShownBeforeIt(int keyframe, int next, bool? expected)
    {
        static byte[] Unit(int type) => type < 0 ? Array.Empty<byte>() : new byte[] { 0, 0, 0, 3, (byte)(type << 1), 1, 0x80 };

        HevcPacket.StartsClean(Unit(keyframe), Unit(next), 4).Should().Be(expected);
    }

    // The copied part's first picture: a CRA becomes a BLA_N_LP in every slice, one that stands on its own stays as it is, and the next
    // picture is never touched. Each unit is "type", or "type+" for a picture's further slice.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("32 33 34 21 1", true, "32 33 34 18 1")]
    [InlineData("32 33 34 39 21 21+ 21+ 1 1+", true, "32 33 34 39 18 18+ 18+ 1 1+")]
    [InlineData("21 21 1", true, "18 21 1")]
    [InlineData("21", true, "18")]
    [InlineData("32 33 34 20 1", true, "32 33 34 20 1")]
    [InlineData("19 1 21", true, "19 1 21")]
    [InlineData("1 21", false, "1 21")]
    [InlineData("33 34", false, "33 34")]
    public void TheCopiedPart_IsMadeToStartOnItsOwn(string units, bool clean, string expected)
    {
        static byte[] Units(string types) => types.Split(' ').SelectMany(t => new byte[]
        {
            0, 0, 0, 5, (byte)(int.Parse(t.TrimEnd('+'), System.Globalization.CultureInfo.InvariantCulture) << 1), 1, (byte)(t.EndsWith('+') ? 0x40 : 0xC0), 0, 0,
        }).ToArray();
        static byte[] File(string types)
        {
            var media = Units(types);
            return new byte[] { 0, 0, 0, 8 }.Concat("free"u8.ToArray())
                .Concat(new byte[] { 0, 0, 0, (byte)(8 + media.Length) }).Concat("mdat"u8.ToArray()).Concat(media).ToArray();
        }

        var path = Path.GetTempFileName();
        try
        {
            System.IO.File.WriteAllBytes(path, File(units));

            HevcTailStart.MakeClean(path).Should().Be(clean);

            System.IO.File.ReadAllBytes(path).Should().Equal(File(expected));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void AFileWithNoMediaData_IsNoStart()
    {
        var path = Path.GetTempFileName();
        try
        {
            HevcTailStart.MakeClean(path).Should().BeFalse();
            File.WriteAllBytes(path, new byte[] { 0, 0, 0, 24 }.Concat("free"u8.ToArray()).Concat(new byte[16]).ToArray());
            HevcTailStart.MakeClean(path).Should().BeFalse();
        }
        finally
        {
            File.Delete(path);
        }
    }
}
