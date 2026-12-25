using FluentAssertions;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-378 (SPEC-001 I86): whether pictures cross an MPEG-1, MPEG-2, MPEG-4 or HEVC keyframe, from bytes in the shape ffmpeg's encoders and
/// ffprobe give. Pure bytes in, no ffmpeg.
/// </summary>
public sealed class MpegGroupHeaderTests
{
    private static byte[] Bytes(string hex) => Convert.FromHexString(hex.Replace(" ", string.Empty));

    // serves-spec: SPEC-001#I86 - MPEG-2: an I picture that is not its group's first to be shown (temporal_reference 2) crosses the cut,
    // unless the GOP is closed; ffmpeg writes "open" with no B pictures, and there the reference is 0.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("mpeg2video", "000001B8 00082E00 00000100 008FFFF8", true)]
    [InlineData("mpeg1video", "000001B3 1400F025 000001B8 00082E00 00000100 008FFFF8", true)]
    [InlineData("mpeg2video", "000001B8 00080040 00000100 008FFFF8", false)] // closed_gop
    [InlineData("mpeg2video", "000001B8 00082E00 00000100 000FFFF8", false)] // the I picture is shown first
    [InlineData("MPEG2VIDEO", "000001B8 00082E00 00000100 008FFFF8", true)]
    public void Mpeg12_IsOpen(string codec, string keyframe, bool open) =>
        MpegGroupHeader.IsOpen(Bytes(keyframe), Array.Empty<byte>(), codec).Should().Be(open);

    // serves-spec: SPEC-001#I86 - MPEG-4: open when the group is not marked closed and a B picture is stored next.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("000001B3 00104700 000001B6 10", "000001B6 90", true)] // open GOV, a B next
    [InlineData("000001B3 00104700 000001B6 10", "000001B6 50", false)] // open GOV, a P next
    [InlineData("000001B3 00106700 000001B6 10", "000001B6 90", false)] // closed GOV
    [InlineData("000001B6 10", "000001B6 90", true)] // no group header, a B next
    [InlineData("000001B6 10", "000001B6 50", false)] // no group header, a P next
    [InlineData("000001B6 10", "", false)] // the last packet
    public void Mpeg4_IsOpen(string keyframe, string next, bool open) =>
        MpegGroupHeader.IsOpen(Bytes(keyframe), Bytes(next), "mpeg4").Should().Be(open);

    // serves-spec: SPEC-001#I86
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("mpeg2video", "00000100 008FFFF8")] // no GOP header
    [InlineData("mpeg2video", "000001B8 0008")] // cut short
    [InlineData("mpeg2video", "000001B8 00082E00")] // no picture after the header
    [InlineData("mpeg4", "")]
    [InlineData("h264", "000001B8 00080040")]
    public void IsOpen_IsNull_WhenItCannotBeSaid(string codec, string keyframe) =>
        MpegGroupHeader.IsOpen(Bytes(keyframe), Array.Empty<byte>(), codec).Should().BeNull();

    // serves-spec: SPEC-001#I86 - HEVC (Annex B): a CRA picture (type 21) with a RASL picture (8, 9) stored next is open; an IDR is not.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("00000001 4001 00000001 2A01", "00000001 1201", true)] // CRA behind a VPS, RASL next
    [InlineData("00000001 2A01", "00000001 0001", false)] // CRA, a trailing picture next
    [InlineData("00000001 2A01", "00000001 0C01", false)] // CRA, a RADL next: it can be decoded
    [InlineData("00000001 2601", "00000001 1201", false)] // IDR
    [InlineData("00000001 2A01", "", false)]
    public void Hevc_IsOpen(string keyframe, string next, bool open) =>
        HevcPacket.IsOpen(Bytes(keyframe), Bytes(next)).Should().Be(open);

    // serves-spec: SPEC-001#I86
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("00000001 0201")] // no keyframe picture
    [InlineData("00000001 4001")] // parameter sets alone
    [InlineData("0000001C2601")] // a length, not a start code
    public void Hevc_IsNull_WhenItCannotBeSaid(string keyframe) =>
        HevcPacket.IsOpen(Bytes(keyframe), Array.Empty<byte>()).Should().BeNull();
}
