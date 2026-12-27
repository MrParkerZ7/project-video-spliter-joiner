using FluentAssertions;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>T-349: which keyframes of a video put together from several pieces a cut can be made at, from its packets as stored.</summary>
[Trait("serves-spec", "SPEC-001")]
public sealed class EditPiecesTests
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    // "K4" a keyframe at 4 s, "4.5" another picture, "d" in front: hidden.
    private static EditPieces Read(string packets) => EditPieces.From(packets.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select(p => (S(double.Parse(p.Trim('d', 'K'), System.Globalization.CultureInfo.InvariantCulture)), p.Contains('d'), p.Contains('K')))
        .ToList());

    [Theory]
    [InlineData("K0 0.5 K1 1.5 K2 2.5", "0 1 2", "")] // one piece
    [InlineData("K0 0.5 K1 1.5 dK2 K2 2.5 K3 3.5", "0 1 3", "2")] // 2 s is stored twice
    [InlineData("K0 0.5 K1 d1.5 dK2 K1.2 1.7 K2.2 2.7", "0 1 2.2", "1.5 2")] // the first piece's hidden tail runs over the second piece's first keyframe
    [InlineData("K0 0.5 K1 1.5 dK0.7 d1.2 1.6 K1.8 2", "0 1.8", "0.7 1.2")] // the hidden lead-in of the second piece starts before 1 s
    [InlineData("K0 0.5 K4 3.8 4.5 K5 4.9 5.5", "0 4 5", "")] // open groups: the pictures shown before their own keyframe belong to it
    [InlineData("dK-1 d-0.5 0 0.5 K1 1.5 d2 dK3", "1", "")] // hidden before the start and after the end is no joint
    [InlineData("dK0 d1", "", "")]
    public void TheKeyframesACutCanBeMadeAt(string packets, string clean, string between)
    {
        var pieces = Read(packets);

        pieces.CleanKeyframes.Select(k => k.TotalSeconds).Should().Equal(Numbers(clean));
        pieces.HiddenBetween.Select(k => k.TotalSeconds).Should().Equal(Numbers(between));
    }

    [Fact]
    public void NoPackets_NoKeyframes() => EditPieces.From([]).CleanKeyframes.Should().BeEmpty();

    private static IEnumerable<double> Numbers(string text) =>
        text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => double.Parse(t, System.Globalization.CultureInfo.InvariantCulture));
}
