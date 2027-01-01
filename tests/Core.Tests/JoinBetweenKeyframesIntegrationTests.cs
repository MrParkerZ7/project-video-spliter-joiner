using System.Globalization;
using System.Text.RegularExpressions;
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
    /// is no keyframe.
    /// </summary>
    private async Task<string> TailAsync(bool silent, string from)
    {
        var cut = In($"between-{from}.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(await WholeAsync(silent))
            .Raw("-ss", from, "-map", "0", "-c", "copy", "-copyinkf").Output(cut));
        return cut;
    }

    /// <summary><see cref="TailAsync"/> with its edit list patched to hide the first <paramref name="hideMs"/>.</summary>
    private async Task<string> BetweenKeyframesAsync(bool silent, string from = "3.333", int hideMs = 500)
    {
        var path = EditListPatch.Write(In($"between-{from}-{hideMs}.mp4"), await TailAsync(silent, from), startMs: hideMs);

        var head = await Probe().GetClipHeadAsync(path, 0, Array.Empty<int>());
        head.Should().NotBeNull();
        head!.Value.OpeningPicture.Should().BeLessThan(TimeSpan.Zero, "precondition: the clip hides its start");
        return path;
    }

    /// <summary>The clips ahead of the one under test.</summary>
    private async Task<string[]> BeforeAsync(string before, bool silent) => before switch
    {
        // Two such clips in a row, behind a whole one. Such a clip as the first is the T-414 test below.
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

    // serves-spec: SPEC-003#I34 - T-414, the repro written first: as the first clip, such a file lost every picture ahead of its
    // first keyframe, so the joined file showed nothing where the clip does, with no word.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(500, false, ".mp4", 2)]
    [InlineData(500, false, ".mov", 2)]
    [InlineData(500, false, ".mkv", 2)]
    [InlineData(500, false, ".mp4", 1)]
    [InlineData(500, true, ".mp4", 2)]
    [InlineData(0, false, ".mp4", 2)]
    [InlineData(0, true, ".mov", 2)]
    public async Task Join_OfAFirstClipThatStartsBetweenKeyframes_HoldsThePicturesAheadOfItsFirstKeyframe(
        int hideMs, bool silent, string extension, int count)
    {
        RequireBinaries();
        var first = hideMs > 0 ? await BetweenKeyframesAsync(silent, hideMs: hideMs) : await TailAsync(silent, "3.333");
        var clips = count == 1 ? new[] { first } : new[] { first, await WholeAsync(silent) };
        var run = new JoinHiddenStartIntegrationTests.JoinRunRecorder();
        var engine = new JoinEngine(run, Probe(), new ErrorLogWriter(In("logs")));

        var result = await engine.JoinAsync(new JoinRequest(clips, In("joined" + extension)));

        _output.WriteLine(result.Warning ?? "(no warning)");
        result.Success.Should().BeTrue(result.Refusal?.Mismatches[0].Detail);
        // The pictures' lines only: the sound of such a cut can overlap at a joint by a few samples, copied first or not.
        run.StdErr.Split('\n').Where(l => l.Contains("[vost", StringComparison.Ordinal) && l.Contains("onoton", StringComparison.Ordinal))
            .Should().BeEmpty();

        var pictures = await PicturesAsync(result.OutputPath!);
        var each = new List<int>();
        foreach (var clip in clips)
        {
            each.Add((await PicturesAsync(clip)).Count);
        }

        pictures.Should().HaveCount(each.Sum(), "every picture of every clip is in the file");
        var steps = pictures.Zip(pictures.Skip(1), (a, b) => b - a).ToList();
        steps.Count(step => step < 0.0005).Should().Be(0, "no picture is squeezed onto another");
        steps.Max().Should().BeLessThan(0.3, "no picture is held at a joint");

        if (!silent)
        {
            // The first clip's pictures stay where they were against its sound.
            var apart = (await PicturesAsync(first))[0] - await SoundFromAsync(first);
            (pictures[0] - await SoundFromAsync(result.OutputPath!)).Should().BeApproximately(apart, 0.02);
        }
    }

    // serves-spec: SPEC-003#I34 - T-414 review: a transport stream states a decoder's setup only at a keyframe, so a long run of
    // pictures ahead of the first one left the result with no picture size a reader could find. Such an output leaves them out,
    // and the result says so.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".ts")]
    [InlineData(".m2ts")]
    public async Task Join_OfAFirstClipBetweenKeyframesIntoATransportStream_LeavesItsStartOut_AndSaysSo(string extension)
    {
        RequireBinaries();
        var longGop = In("long.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=20:size=320x240:rate=30")
            .Raw("-c:v", "libx264", "-g", "250", "-keyint_min", "250", "-sc_threshold", "0", "-pix_fmt", "yuv420p")
            .Output(longGop));
        var tail = In("long-tail.mp4"); // more than 7 s ahead of its first keyframe
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(longGop)
            .Raw("-ss", "1.0", "-map", "0", "-c", "copy", "-copyinkf").Output(tail));
        var engine = new JoinEngine(Runner(), Probe(), new ErrorLogWriter(In("logs")));

        var result = await engine.JoinAsync(
            new JoinRequest(new[] { tail, await WholeAsync(silent: true) }, In("joined" + extension)));

        result.Success.Should().BeTrue(result.Refusal?.Mismatches[0].Detail);
        var joined = (await Probe().ProbeAsync(result.OutputPath!)).Should().BeOfType<ProbeResult.ProbeSucceeded>().Subject;
        joined.Info.VideoStreams[0].Width.Should().Be(320, "a reader finds the picture's size");
        result.Warning.Should().StartWith("Clip 1 starts between keyframes.");
    }

    // serves-spec: SPEC-003#I42 - T-414: the pictures the command leaves out are counted from the first one it writes, which for
    // such a first clip is no longer its first keyframe. One that also hides its end still has those left out.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mp4")]
    [InlineData(".mkv")]
    public async Task Join_OfAFirstClipBetweenKeyframesThatAlsoHidesItsEnd_LeavesOutThoseAndKeepsItsStart(string extension)
    {
        RequireBinaries();
        // Its sound runs on past its last shown picture, so hidden pictures are read before the cut and left out one by one.
        var first = EditListPatch.Write(
            In("between-both.mp4"), await TailAsync(silent: false, "3.333"), endMs: 3000, soundEndMs: 5500, startMs: 500);
        var whole = await WholeAsync(silent: false);
        var run = new JoinHiddenStartIntegrationTests.JoinRunRecorder();
        var engine = new JoinEngine(run, Probe(), new ErrorLogWriter(In("logs")));

        var result = await engine.JoinAsync(new JoinRequest(new[] { first, whole }, In("joined" + extension)));

        _output.WriteLine(run.List);
        _output.WriteLine(run.Filter ?? "(no filter)");
        result.Success.Should().BeTrue(result.Refusal?.Mismatches[0].Detail);
        run.Filter.Should().NotBeNull("precondition: the clip has hidden pictures that are read before its cut");
        run.StdErr.Should().NotContain("onoton");

        // Every picture stored ahead of the cut is written, less the ones the command names.
        var cut = double.Parse(
            run.List.Split('\n').Single(l => l.StartsWith("outpoint ", StringComparison.Ordinal))[9..], CultureInfo.InvariantCulture);
        var read = (await SmartCutJointTiming.PacketsAsync(first, "v:0")).Count(p => p.Dts < cut);
        var named = Regex.Matches(run.Filter!, @"eq\(pos").Count;
        var pictures = await PicturesAsync(result.OutputPath!);
        var ofFirst = pictures.Count - (await PicturesAsync(whole)).Count;
        _output.WriteLine($"of the first clip {read} read, {named} named, {ofFirst} written");
        named.Should().BeGreaterThan(0, "precondition");
        ofFirst.Should().Be(read - named, "each named picture is found and left out, and no other");
    }

    private static async Task<double> SoundFromAsync(string path) =>
        (await SmartCutJointTiming.PacketsAsync(path, "a:0")).Min(p => p.Pts);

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
