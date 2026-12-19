using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-311 — every keyframe by both of its times, for the preview's seek index on a transport or program stream. It comes from
/// the one keyframe scan: asking for it never reads the file a second time.
/// </summary>
public sealed class MediaProbeSeekPointTests : IClassFixture<MediaFixtures>, IDisposable
{
    private const string Packets = """
        {"packets":[
          {"pts_time":"3.466667","dts_time":"3.366667","flags":"K__"},
          {"pts_time":"1.466667","dts_time":"1.400000","flags":"K__"},
          {"pts_time":"1.600000","dts_time":"1.433333","flags":"___"},
          {"pts_time":"5.466667","flags":"K__"},
          {"dts_time":"7.366667","flags":"K__"}
        ]}
        """;

    private const string Frames = """{"frames":[{"pts_time":"0.000000","best_effort_timestamp_time":"0.000000"}]}""";

    private readonly MediaFixtures _fixtures;
    private readonly ITestOutputHelper _output;
    private readonly string _file = Path.GetTempFileName();

    public MediaProbeSeekPointTests(MediaFixtures fixtures, ITestOutputHelper output)
    {
        _fixtures = fixtures;
        _output = output;
    }

    public void Dispose() => File.Delete(_file);

    private static TimeSpan Seconds(double s) => TimeSpan.FromSeconds(s);

    // serves-spec: SPEC-004
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task The_points_are_the_keyframes_with_both_times_in_presentation_order()
    {
        var probe = new MediaProbe(new QueryAwareFfprobeRunner(Packets, Frames));

        var points = await probe.GetKeyframeSeekPointsAsync(_file);

        points.Should().Equal(
            new KeyframeSeekPoint(Seconds(1.466667), Seconds(1.4)),
            new KeyframeSeekPoint(Seconds(3.466667), Seconds(3.366667)));
        (await probe.GetKeyframesAsync(_file)).Should().HaveCount(4, "a keyframe with one of the two times is still a keyframe");
    }

    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_points_and_the_keyframes_come_from_one_scan(bool pointsFirst)
    {
        var runner = new QueryAwareFfprobeRunner(Packets, Frames);
        var probe = new MediaProbe(runner);

        if (pointsFirst)
        {
            await probe.GetKeyframeSeekPointsAsync(_file);
        }

        await probe.GetKeyframesAsync(_file);
        var points = await probe.GetKeyframeSeekPointsAsync(_file);

        points.Should().HaveCount(2);
        runner.PacketCallCount.Should().Be(1);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_scan_that_read_no_packets_gives_no_points()
    {
        var probe = new MediaProbe(new QueryAwareFfprobeRunner(null, Frames));

        (await probe.GetKeyframeSeekPointsAsync(_file)).Should().BeNull();
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_file_that_is_not_there_gives_no_points()
    {
        var probe = new MediaProbe(new QueryAwareFfprobeRunner(Packets, Frames));

        (await probe.GetKeyframeSeekPointsAsync(_file + ".gone")).Should().BeNull();
    }

    [Trait("serves-spec", "SPEC-004")]
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task On_a_real_transport_or_program_stream_each_keyframe_has_a_decoding_time(bool program)
    {
        if (FfmpegTestBinaries.SkipIfMissing(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe")
            || FfmpegTestBinaries.SkipIfMissing(_output, MediaFixtures.FfmpegAvailable, "ffmpeg"))
        {
            return;
        }

        var probe = new MediaProbe(new FfprobeRunner(new FfmpegBinaryLocator(ffprobeOverride: FfmpegTestBinaries.Ffprobe)));
        var path = program ? _fixtures.ProgramStreamPath : _fixtures.TransportStreamPath;

        var points = await probe.GetKeyframeSeekPointsAsync(path);

        var keyframes = await probe.GetKeyframesAsync(path);
        points.Should().NotBeNull();
        points!.Should().HaveCountGreaterThan(1).And.OnlyContain(p => p.Decoding <= p.Presentation);
        if (program)
        {
            // A program stream gives some keyframes no presentation time: those give no point.
            points!.Select(p => p.Presentation).Should().BeSubsetOf(keyframes);
        }
        else
        {
            points!.Select(p => p.Presentation).Should().Equal(keyframes);
        }
    }
}
