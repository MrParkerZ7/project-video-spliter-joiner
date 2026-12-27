using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>What a join's sound is checked by (T-347, T-394).</summary>
internal static class SoundClock
{
    /// <summary>
    /// How much longer the first sound track of <paramref name="path"/> plays, decoded packet after packet, than the span of its own
    /// timestamps: packets squeezed onto one another play one after the other. The decoded sound is written into <paramref name="dir"/>.
    /// </summary>
    public static async Task<double> PastAsync(string path, string dir)
    {
        var locator = new FfmpegBinaryLocator(
            ffmpegOverride: FfmpegTestBinaries.FfmpegRequired, ffprobeOverride: FfmpegTestBinaries.FfprobeRequired);
        var pcm = Path.Combine(dir, "sound-" + Guid.NewGuid().ToString("N") + ".raw");
        var run = await new FfmpegRunner(locator).RunAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(path)
            .Raw("-map", "0:a:0", "-f", "s16le", "-ac", "1", "-ar", "48000").Output(pcm));
        run.ExitCode.Should().Be(0, run.StdErrText);
        var packets = await SmartCutJointTiming.PacketsAsync(path, "a:0");
        // What is hidden before zero is not played, so the clock starts where the file does.
        var clock = packets.Max(p => p.Pts + p.Duration) - Math.Max(0, packets.Min(p => p.Pts));
        return (new FileInfo(pcm).Length / 2 / 48000.0) - clock;
    }
}
