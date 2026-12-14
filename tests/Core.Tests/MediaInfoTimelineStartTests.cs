using FluentAssertions;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-302 — which timestamp a file's time is counted from. A transport or program stream starts late while its duration is
/// a length; every other container is left on its own timestamps (Matroska's header duration is the end time).
/// </summary>
public class MediaInfoTimelineStartTests
{
    [Theory]
    [InlineData("mpegts", 1.443, 1.443)]
    [InlineData("mpeg", 0.5, 0.5)]
    [InlineData("mpegts", 0.0, 0.0)]
    [InlineData("mpegts", -0.02, 0.0)]
    [InlineData("matroska,webm", 4.977, 0.0)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", 4.976, 0.0)]
    [InlineData(null, 1.4, 0.0)]
    public void TimelineStart_IsTheStartTimeOfAStreamFormatOnly(string? container, double startTime, double expected) =>
        MediaInfo.TimelineStartOf(container, TimeSpan.FromSeconds(startTime)).Should().Be(TimeSpan.FromSeconds(expected));

    [Fact]
    public void TimelineStart_ReadsTheProbedContainerAndStartTime() =>
        new MediaInfo(TimeSpan.FromSeconds(10), "mpegts", Array.Empty<StreamInfo>(), Array.Empty<StreamInfo>(), TimeSpan.FromSeconds(1.443))
            .TimelineStart.Should().Be(TimeSpan.FromSeconds(1.443));
}
