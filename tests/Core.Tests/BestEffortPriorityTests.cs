using System.Diagnostics;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Thumbnails;
using VideoSplitJoiner.Core.Waveform;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>T-205 (SPEC-017 I55): a picture or waveform run is started below normal priority, every other run as it always was.</summary>
public sealed class BestEffortPriorityTests(ITestOutputHelper output)
{
    [Trait("serves-spec", "SPEC-017")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ffmpeg_RunsBelowNormal_OnlyWhenTheRunIsBestEffort(bool bestEffort)
    {
        if (FfmpegTestBinaries.SkipIfMissing(output, FfmpegTestBinaries.FfmpegExists, "ffmpeg"))
        {
            return;
        }

        ProcessPriorityClass? seen = null;
        var runner = new FfmpegRunner(new FfmpegBinaryLocator(ffmpegOverride: FfmpegTestBinaries.Ffmpeg)) { Started = p => seen = p.PriorityClass };
        var args = FfmpegArgs.ForFfmpeg().Raw("-re", "-f", "lavfi").Input("anullsrc=d=1").Raw("-f", "null").Output("-");

        var result = await runner.RunAsync(bestEffort ? args.BestEffort() : args);

        result.Success.Should().BeTrue();
        seen.Should().Be(bestEffort ? ProcessPriorityClass.BelowNormal : Ours());
    }

    [Trait("serves-spec", "SPEC-017")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ffprobe_RunsBelowNormal_OnlyWhenTheRunIsBestEffort(bool bestEffort)
    {
        if (FfmpegTestBinaries.SkipIfMissing(output, FfmpegTestBinaries.FfprobeExists, "ffprobe"))
        {
            return;
        }

        ProcessPriorityClass? seen = null;
        var runner = new FfprobeRunner(new FfmpegBinaryLocator(ffprobeOverride: FfmpegTestBinaries.Ffprobe)) { Started = p => seen = p.PriorityClass };
        var args = FfmpegArgs.ForFfprobe().Raw("-print_format", "json", "-show_packets", "-f", "lavfi").Input("anullsrc=d=60");

        await runner.RunJsonAsync(bestEffort ? args.BestEffort() : args);

        seen.Should().Be(bestEffort ? ProcessPriorityClass.BelowNormal : Ours());
    }

    [Trait("serves-spec", "SPEC-017")]
    [Fact]
    public void EveryPictureAndWaveformCommand_IsBestEffort()
    {
        var at = TimeSpan.FromSeconds(5);
        FfmpegThumbnailService.BuildArgs("in.mp4", at, 160, "out.jpg", skipStreamInfo: true).IsBestEffort.Should().BeTrue();
        FfmpegThumbnailService.BuildArgs("in.ts", at, 160, "out.jpg", earlySeekStart: TimeSpan.Zero).IsBestEffort.Should().BeTrue();
        FfmpegThumbnailService.BuildArgs("in.avi", at, 160, "out.jpg", readFromStart: true).IsBestEffort.Should().BeTrue();
        FfmpegWaveformService.BuildArgs("in.mp4", 4000, "out.pcm").IsBestEffort.Should().BeTrue();
        FfmpegWaveformService.BuildArgs("in.mkv", 4000, "out.pcm", skipStreamInfo: false).IsBestEffort.Should().BeTrue();
        FfmpegArgs.ForFfmpeg().Input("in.mp4").IsBestEffort.Should().BeFalse("nothing yields unless it says so");
    }

    /// <summary>A child takes the priority of the process that starts it, here the test host's.</summary>
    private static ProcessPriorityClass Ours()
    {
        using var self = Process.GetCurrentProcess();
        return self.PriorityClass is ProcessPriorityClass.Idle or ProcessPriorityClass.BelowNormal ? self.PriorityClass : ProcessPriorityClass.Normal;
    }
}
