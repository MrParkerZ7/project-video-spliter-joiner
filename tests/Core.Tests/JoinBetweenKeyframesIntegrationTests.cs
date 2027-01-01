using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-412 (SPEC-003 I34, I43) - a Join where a later clip starts between keyframes and also hides its start. Real ffmpeg,
/// synthetic media.
///
/// <para><b>The defect.</b> Such a clip got an <c>inpoint</c> with no keyframe before it. The concat demuxer's seek found
/// nothing, ffmpeg printed <c>Error during demuxing</c>, exited 0, and the join was reported done with that clip and every
/// one after it missing.</para>
/// </summary>
public sealed class JoinBetweenKeyframesIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public JoinBetweenKeyframesIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t412-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private void RequireBinaries()
    {
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    private static FfmpegBinaryLocator Locator() => new(
        ffmpegOverride: FfmpegTestBinaries.Ffmpeg, ffprobeOverride: FfmpegTestBinaries.Ffprobe);

    private static FfmpegRunner Runner() => new(Locator());

    private static MediaProbe Probe() => new(new FfprobeRunner(Locator()));

    private string In(string name) => Path.Combine(_dir, name);

    private static async Task MakeAsync(FfmpegArgs args)
    {
        var run = await Runner().RunAsync(args);
        run.ExitCode.Should().Be(0, run.StdErrText);
    }

    /// <summary>10 s of H.264 at 30 fps with B-frames and a keyframe every 2.5 s, with AAC sound unless <paramref name="silent"/>.</summary>
    private async Task<string> WholeAsync(bool silent)
    {
        var path = In("whole.mp4");
        if (File.Exists(path))
        {
            return path;
        }

        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=10:size=320x240:rate=30");
        if (!silent)
        {
            args.Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=10").Raw("-c:a", "aac");
        }

        await MakeAsync(args
            .Raw("-c:v", "libx264", "-g", "75", "-keyint_min", "75", "-sc_threshold", "0", "-pix_fmt", "yuv420p")
            .Output(path));
        return path;
    }

    /// <summary>
    /// <see cref="WholeAsync"/> copied from <paramref name="from"/> seconds with <c>-copyinkf</c>, so it opens on a picture that
    /// is no keyframe, and its edit list then patched to hide the first <paramref name="hideMs"/>.
    /// </summary>
    private async Task<string> BetweenKeyframesAsync(bool silent, string from = "3.333", int hideMs = 500)
    {
        var cut = In($"between-{from}.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(await WholeAsync(silent))
            .Raw("-ss", from, "-map", "0", "-c", "copy", "-copyinkf").Output(cut));
        var path = EditListPatch.Write(In($"between-{from}-{hideMs}.mp4"), cut, startMs: hideMs);

        var head = await Probe().GetClipHeadAsync(path, 0, Array.Empty<int>());
        head.Should().NotBeNull();
        head!.Value.OpeningPicture.Should().BeLessThan(TimeSpan.Zero, "precondition: the clip hides its start");
        return path;
    }

    /// <summary>The clips ahead of the one under test.</summary>
    private async Task<string[]> BeforeAsync(string before, bool silent) => before switch
    {
        // Two such clips in a row. Not first: of a first clip ffmpeg copies nothing ahead of its first keyframe.
        "between" => new[] { await WholeAsync(silent), await BetweenKeyframesAsync(silent, "3.6", 200) },
        _ => new[] { await OneBeforeAsync(before, silent) },
    };

    private async Task<string> OneBeforeAsync(string before, bool silent)
    {
        switch (before)
        {
            case "trimmed":
                {
                    // Opens on a keyframe that it hides: it takes an inpoint.
                    var path = In("trimmed.mp4");
                    await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-ss", "3.3")
                        .Input(await WholeAsync(silent))
                        .Raw("-map", "0", "-c", "copy", "-avoid_negative_ts", "disabled").Output(path));
                    return path;
                }

            case "hidden-end":
                return EditListPatch.Write(In("hidden-end.mp4"), await WholeAsync(silent), endMs: 6200);
            default:
                return await WholeAsync(silent);
        }
    }

    private static async Task<List<double>> PicturesAsync(string path) =>
        (await SmartCutJointTiming.PacketsAsync(path, "v:0")).Select(p => p.Pts).OrderBy(t => t).ToList();

    // serves-spec: SPEC-003#I34 - T-412, the repro written first: the join stopped at the second clip and was reported done.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("whole", true, ".mp4")]
    [InlineData("whole", true, ".mov")]
    [InlineData("whole", true, ".mkv")]
    [InlineData("whole", false, ".mp4")]
    [InlineData("whole", false, ".mkv")]
    [InlineData("between", true, ".mp4")]
    [InlineData("between", false, ".mp4")]
    [InlineData("trimmed", true, ".mp4")]
    [InlineData("hidden-end", true, ".mp4")]
    public async Task Join_OfAClipThatStartsBetweenKeyframesAndHidesItsStart_HoldsEveryClip(
        string before, bool silent, string extension)
    {
        RequireBinaries();
        var whole = await WholeAsync(silent);
        var ahead = await BeforeAsync(before, silent);
        var clips = ahead.Append(await BetweenKeyframesAsync(silent)).Append(whole).ToArray();
        var run = new JoinHiddenStartIntegrationTests.JoinRunRecorder();
        var engine = new JoinEngine(run, Probe(), new ErrorLogWriter(In("logs")));

        var result = await engine.JoinAsync(new JoinRequest(clips, In("joined" + extension)));

        _output.WriteLine(run.List);
        _output.WriteLine(result.Warning ?? "(no warning)");
        result.Success.Should().BeTrue(result.Refusal?.Mismatches[0].Detail);
        run.StdErr.Should().NotContain("demuxing").And.NotContain("onoton");
        result.Warning.Should().Contain(before == "between" ? "Clips 2 and 3 " : "Clip 2 ");

        var pictures = await PicturesAsync(result.OutputPath!);
        var each = new List<int>();
        foreach (var clip in clips)
        {
            each.Add((await PicturesAsync(clip)).Count);
        }

        if (before == "hidden-end")
        {
            // The first clip shows 6.2 s of its 10: its hidden end is left out but for the few pictures shown ones need.
            var expected = 186 + each.Skip(1).Sum();
            pictures.Count.Should().BeInRange(expected, expected + 8);
        }
        else
        {
            pictures.Should().HaveCount(each.Sum(), "every picture of every clip is in the file");
        }

        var steps = pictures.Zip(pictures.Skip(1), (a, b) => b - a).ToList();
        steps.Count(step => step < 0.0005).Should().Be(0, "no picture is squeezed onto another");
        steps.Max().Should().BeLessThan(0.3, "no picture is held at a joint");

        if (!silent)
        {
            var sound = await SmartCutJointTiming.PacketsAsync(result.OutputPath!, "a:0");
            sound.Zip(sound.Skip(1), (a, b) => b.Pts - (a.Pts + a.Duration)).Min()
                .Should().BeGreaterThan(-0.02, "no sound lies over other sound");
        }
    }

    // serves-spec: SPEC-003#I43 - T-412: whatever stops ffmpeg reading a clip, the join is not reported done. Here the second
    // clip is gone by the time ffmpeg reaches it; ffmpeg exits 0.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_WhereFfmpegStopsReadingPartway_IsRefusedAndLeavesNoFile()
    {
        RequireBinaries();
        var whole = await WholeAsync(silent: false);
        var second = In("second.mp4");
        File.Copy(whole, second);
        var run = new DeletingRunner(second);
        var engine = new JoinEngine(run, Probe(), new ErrorLogWriter(In("logs")));

        var result = await engine.JoinAsync(new JoinRequest(new[] { whole, second, whole }, In("partial.mp4")));

        run.ExitCode.Should().Be(0, "precondition: ffmpeg itself reports success");
        result.Success.Should().BeFalse();
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("ffmpeg");
        mismatch.Detail.Should().Contain("partway, about 0:").And.Contain("Error during demuxing");
        Directory.GetFiles(_dir, "partial*").Should().BeEmpty();
    }

    private sealed class DeletingRunner : IFfmpegRunner
    {
        private readonly string _victim;

        public DeletingRunner(string victim) => _victim = victim;

        public int? ExitCode { get; private set; }

        public async Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            File.Delete(_victim);
            var result = await Runner().RunAsync(args, totalDuration, progress, ct);
            ExitCode = result.ExitCode;
            return result;
        }
    }
}
