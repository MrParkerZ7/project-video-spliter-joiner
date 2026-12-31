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
/// T-394 (SPEC-003 I42) - a Join of a clip that hides its end: an MP4 or QuickTime file trimmed without re-encoding keeps what
/// comes after the cut behind its edit list. Real ffmpeg, synthetic media; the edit lists are patched in place.
///
/// <para><b>The defect.</b> The concat demuxer hands out the hidden pictures as far as the next keyframe and places the next clip
/// where the clip's shown length ends, so they showed (alone, or in the last clip) or fell on the next clip and were squeezed into
/// it (decode errors, "non monotonically increasing dts"). An ordinary <c>-t</c> trim hides nothing and still ends its picture a
/// frame after the length its header states, which squeezed one picture.</para>
/// </summary>
[Trait("serves-spec", "SPEC-003")]
public sealed class JoinHiddenEndIntegrationTests : IDisposable
{
    /// <summary>The pictures a stream copy may show past a hidden end: the ones shown pictures are built from, decoded before them.</summary>
    private const int Overrun = 3;

    private readonly ITestOutputHelper _output;
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "vsj-t394-" + Guid.NewGuid().ToString("N"))).FullName;

    public JoinHiddenEndIntegrationTests(ITestOutputHelper output) => _output = output;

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

    private string In(string name) => Path.Combine(_dir, name);

    private static async Task MakeAsync(FfmpegArgs args)
    {
        var run = await Runner().RunAsync(args);
        run.ExitCode.Should().Be(0, run.StdErrText);
    }

    /// <summary>8 s of H.264 at 30 fps with a keyframe every 2.5 s, with AAC sound unless <paramref name="sound"/> says otherwise.</summary>
    private async Task<string> WholeAsync(string? sound = "aac", string extension = ".mp4")
    {
        var path = In($"whole-{sound ?? "silent"}{extension}");
        if (File.Exists(path))
        {
            return path;
        }

        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=8:size=320x240:rate=30");
        if (sound is not null)
        {
            args.Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=8").Raw("-c:a", sound);
        }

        await MakeAsync(args
            .Raw("-c:v", "libx264", "-g", "75", "-keyint_min", "75", "-sc_threshold", "0", "-pix_fmt", "yuv420p")
            .Output(path));
        return path;
    }

    /// <summary><paramref name="source"/> with its edit lists ending <paramref name="endMs"/> in.</summary>
    private string HideEnd(string source, int endMs, string name) => EditListPatch.Write(In(name), source, endMs: endMs);

    private async Task<string> HiddenAsync(int endMs = 5000, string? sound = "aac", string extension = ".mp4") =>
        HideEnd(await WholeAsync(sound, extension), endMs, $"hidden-{endMs}-{sound ?? "silent"}{extension}");

    /// <summary>A file trimmed 3.3 s in without re-encoding (it hides its start), its end then hidden too.</summary>
    private async Task<string> HiddenAtBothEndsAsync()
    {
        var trimmed = In("trimmed.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-ss", "3.3").Input(await WholeAsync())
            .Raw("-map", "0", "-c", "copy", "-avoid_negative_ts", "disabled").Output(trimmed));
        return HideEnd(trimmed, 3000, "both.mp4");
    }

    /// <summary>What an ordinary end trim writes: no picture is hidden, and the last one ends after the length in the header.</summary>
    private async Task<string> CutWithTAsync()
    {
        var path = In("cut-with-t.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(await WholeAsync())
            .Raw("-t", "6.35", "-map", "0", "-c", "copy").Output(path));
        return path;
    }

    /// <summary>A file with its packets in one-second runs of a kind, as cameras and QuickTime write it.</summary>
    private async Task<string> CoarselyInterleavedAsync()
    {
        var path = In("coarse.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(await WholeAsync())
            .Raw("-map", "0", "-c", "copy", "-chunk_duration", "1000000").Output(path));
        return path;
    }

    private async Task<(JoinResult Result, JoinHiddenStartIntegrationTests.JoinRunRecorder Run)> JoinAsync(
        string[] clips, string extension = ".mp4", int? longestInlineFilter = null)
    {
        var run = new JoinHiddenStartIntegrationTests.JoinRunRecorder();
        var engine = new JoinEngine(run, new MediaProbe(new FfprobeRunner(Locator())), new ErrorLogWriter(In("logs")));
        engine.LongestInlineFilter = longestInlineFilter ?? engine.LongestInlineFilter;
        var result = await engine.JoinAsync(new JoinRequest(clips, In("joined-" + Guid.NewGuid().ToString("N") + extension)));
        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        _output.WriteLine(run.List);
        _output.WriteLine(result.Warning ?? "no warning");
        return (result, run);
    }

    /// <summary>The hash of every picture <paramref name="path"/> shows, in the order it shows them: what its edit list hides is not decoded.</summary>
    private async Task<List<string>> ShownFramesAsync(string path)
    {
        var hashes = In("frames-" + Guid.NewGuid().ToString("N") + ".md5");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(path)
            .Raw("-map", "0:v:0", "-fps_mode", "passthrough", "-f", "framemd5").Output(hashes));
        return File.ReadLines(hashes).Where(l => !l.StartsWith('#')).Select(l => l[(l.LastIndexOf(',') + 1)..].Trim()).ToList();
    }

    /// <summary>Every picture each clip shows is in the joined file, decoded as it was, in order.</summary>
    private async Task AssertLosesNoPictureAsync(string output, IEnumerable<string> clips)
    {
        var written = await ShownFramesAsync(output);
        var at = 0;
        var lost = 0;
        var shown = 0;
        foreach (var clip in clips)
        {
            foreach (var frame in await ShownFramesAsync(clip))
            {
                shown++;
                var found = written.IndexOf(frame, at);
                if (found < 0)
                {
                    lost++;
                }
                else
                {
                    at = found + 1;
                }
            }
        }

        shown.Should().BeGreaterThan(0);
        lost.Should().Be(0, $"of {shown} shown pictures none is lost or decoded wrong");
    }

    private static async Task AssertSqueezesNothingAsync(string output)
    {
        var frames = (await SmartCutJointTiming.PacketsAsync(output, "v:0")).Select(p => p.Pts).OrderBy(t => t).ToList();
        frames.Zip(frames.Skip(1), (a, b) => b - a).Count(step => step < 0.0005).Should().Be(0, "no picture is squeezed onto another");
        (await SmartCutJointIntegrity.DecodeAsync(output)).Lines.Should().BeEmpty();
    }

    /// <summary>
    /// The joined file holds what every clip shows and at most <see cref="Overrun"/> pictures past each hidden end, loses no sound,
    /// squeezes no picture and decodes without a line.
    /// </summary>
    private async Task AssertHoldsWhatIsShownAsync(string output, (string Path, bool HidesEnd)[] clips)
    {
        await AssertLosesNoPictureAsync(output, clips.Select(c => c.Path));
        var pictures = 0;
        var sound = 0;
        foreach (var (path, _) in clips)
        {
            // What the source shows ends at its stated length; an ordinary trim's last picture ends a frame after it.
            var probed = (ProbeResult.ProbeSucceeded)await new MediaProbe(new FfprobeRunner(Locator())).ProbeAsync(path);
            var end = path.EndsWith("cut-with-t.mp4", StringComparison.Ordinal)
                ? double.MaxValue
                : (probed.Info.StartTime + probed.Info.Duration).TotalSeconds - 0.001;
            pictures += (await SmartCutJointTiming.PacketsAsync(path, "v:0")).Count(p => p.Pts < end);
            if (probed.Info.AudioStreams.Count > 0)
            {
                sound += (await SmartCutJointTiming.PacketsAsync(path, "a:0")).Count(p => p.Pts < end);
            }
        }

        var written = await SmartCutJointTiming.PacketsAsync(output, "v:0");
        var frames = written.Select(p => p.Pts).OrderBy(t => t).ToList();
        _output.WriteLine($"pictures {written.Count} for {pictures} shown");
        written.Count.Should().BeInRange(pictures, pictures + (Overrun * clips.Count(c => c.HidesEnd)));
        frames.Zip(frames.Skip(1), (a, b) => b - a).Count(step => step < 0.0005).Should().Be(0, "no picture is squeezed onto another");
        frames.Zip(frames.Skip(1), (a, b) => b - a).Max().Should().BeLessThan(0.15, "no picture is held at a joint");
        // Matroska keeps a later clip's first sound packet (the AAC priming) beside the last one before it, so decoding a join of two
        // untrimmed clips into it prints this one line at the joint too; the MP4 and MOV muxers move that packet instead.
        var lines = (await SmartCutJointIntegrity.DecodeAsync(output)).Lines;
        var primings = output.EndsWith(".mkv", StringComparison.Ordinal)
            ? lines.Where(l => l.Contains("dts to muxer in stream 1", StringComparison.Ordinal)).Take(clips.Length - 1).ToList()
            : new List<string>();
        lines.Except(primings).Should().BeEmpty();
        if (sound > 0)
        {
            var heard = await SmartCutJointTiming.PacketsAsync(output, "a:0");
            _output.WriteLine($"sound {heard.Count} for {sound} shown");
            heard.Count.Should().BeInRange(sound, sound + clips.Length, "no shown sound is lost, and none past a hidden end is added");
        }
    }

    // The ticket's repro, written first: alone, ahead of another, after one, and both trimmed ends.
    [SkippableTheory]
    [InlineData("alone", ".mp4")]
    [InlineData("ahead", ".mp4")]
    [InlineData("after", ".mp4")]
    [InlineData("between", ".mp4")]
    [InlineData("twice", ".mp4")]
    [InlineData("mid-group", ".mp4")]
    [InlineData("both-ends-first", ".mp4")]
    [InlineData("both-ends-later", ".mp4")]
    [InlineData("cut-with-t", ".mp4")]
    [InlineData("silent", ".mp4")]
    [InlineData("quicktime", ".mov")]
    [InlineData("matroska", ".mkv")]
    public async Task Join_WithAClipThatHidesItsEnd_ShowsNoneOfItAndSqueezesNothing(string join, string extension)
    {
        RequireBinaries();
        var (whole, hidden) = (await WholeAsync(), await HiddenAsync());
        (string, bool) Whole(string path) => (path, false);
        (string, bool) Hides(string path) => (path, true);
        (string Path, bool HidesEnd)[] clips = join switch
        {
            "alone" => new[] { Hides(hidden) },
            "ahead" or "matroska" => new[] { Hides(hidden), Whole(whole) },
            "after" => new[] { Whole(whole), Hides(hidden) },
            "between" => new[] { Whole(whole), Hides(hidden), Whole(whole) },
            "twice" => new[] { Hides(hidden), Hides(hidden) },
            "mid-group" => new[] { Hides(await HiddenAsync(4300)), Whole(whole) },
            "both-ends-first" => new[] { Hides(await HiddenAtBothEndsAsync()), Whole(whole) },
            "both-ends-later" => new[] { Whole(whole), Hides(await HiddenAtBothEndsAsync()), Whole(whole) },
            "cut-with-t" => new[] { Whole(await CutWithTAsync()), Whole(whole) },
            "silent" => new[] { Hides(await HiddenAsync(sound: null)), Whole(await WholeAsync(sound: null)) },
            "quicktime" => new[] { Hides(await HiddenAsync(extension: ".mov")), Whole(await WholeAsync(extension: ".mov")) },
            _ => throw new ArgumentOutOfRangeException(nameof(join), join, null),
        };

        var (result, run) = await JoinAsync(clips.Select(c => c.Path).ToArray(), extension);

        run.StdErr.Split('\n').Where(l => l.Contains("onoton", StringComparison.Ordinal))
            .Should().HaveCountLessThanOrEqualTo(clips.Length - 1, "one a joint is the AAC priming of a clip that hides nothing");
        await AssertHoldsWhatIsShownAsync(result.OutputPath!, clips);
        if (join == "both-ends-later")
        {
            result.Warning.Should().StartWith("Clip 2 shows footage").And.Contain("before its start").And.NotContain("at its end");
        }
        else
        {
            result.Warning.Should().BeNull("what a clip hides at its end stays hidden");
        }

        if (clips.All(c => c.Path != In("cut-with-t.mp4")) && join != "silent" && join != "both-ends-first")
        {
            (await SoundClock.PastAsync(result.OutputPath!, _dir)).Should().BeApproximately(0, 0.1, "the sound stays in step");
        }
    }

    // A file whose packets come in one-second runs: cut where the first hidden picture is read, the sound stored behind it was lost.
    [SkippableTheory]
    [InlineData(4500, true)]
    [InlineData(4500, false)]
    [InlineData(3300, true)]
    [InlineData(2500, true)]
    public async Task Join_OfACoarselyInterleavedClipThatHidesItsEnd_LosesNoSound(int endMs, bool followed)
    {
        RequireBinaries();
        var hidden = HideEnd(await CoarselyInterleavedAsync(), endMs, "coarse-hidden.mp4");
        var clips = followed
            ? new[] { (hidden, true), (await WholeAsync(), false) }
            : new[] { (hidden, true) };

        var (result, run) = await JoinAsync(clips.Select(c => c.Item1).ToArray());

        run.StdErr.Split('\n').Where(l => l.Contains("onoton", StringComparison.Ordinal))
            .Should().HaveCountLessThanOrEqualTo(clips.Length - 1);
        await AssertHoldsWhatIsShownAsync(result.OutputPath!, clips);
        result.Warning.Should().BeNull();
    }

    // An end on a keyframe, or after a picture nothing later is built from, is cut exactly: not one hidden picture is written.
    [SkippableTheory]
    [InlineData(5000, 150)]
    [InlineData(2500, 75)]
    [InlineData(2000, 60)]
    public async Task Join_OfAClipHidingFromThereOn_WritesExactlyWhatItShows(int endMs, int shown)
    {
        RequireBinaries();
        var hidden = await HiddenAsync(endMs);
        (await LosslessBoundary.CountFramesAsync(hidden)).Should().Be(shown, "precondition");

        var (result, _) = await JoinAsync(new[] { hidden, await WholeAsync() });

        var written = await SmartCutJointTiming.PacketsAsync(result.OutputPath!, "v:0");
        written.Count.Should().BeInRange(shown + 240, shown + 240 + (endMs == 2000 ? Overrun : 0));
    }

    // Uncompressed sound, which an MP4 or MOV writes end to end: the joined sound runs no further from the picture than the
    // pictures past the hidden end last.
    [SkippableTheory]
    [InlineData(5000)]
    [InlineData(4300)]
    public async Task Join_OfAClipWithUncompressedSoundThatHidesItsEnd_KeepsTheSoundBesideThePicture(int endMs)
    {
        RequireBinaries();
        var hidden = await HiddenAsync(endMs, sound: "pcm_s16le", extension: ".mov");
        var whole = await WholeAsync(sound: "pcm_s16le", extension: ".mov");

        var (result, _) = await JoinAsync(new[] { hidden, whole }, ".mov");

        var frames = (await SmartCutJointTiming.PacketsAsync(result.OutputPath!, "v:0")).Select(p => p.Pts).OrderBy(t => t).ToList();
        frames.Zip(frames.Skip(1), (a, b) => b - a).Count(step => step < 0.0005).Should().Be(0);
        var sound = await SmartCutJointTiming.PacketsAsync(result.OutputPath!, "a:0");
        _output.WriteLine($"picture ends {frames[^1] + (1 / 30.0):0.###}, sound {sound.Max(p => p.Pts + p.Duration):0.###}");
        sound.Max(p => p.Pts + p.Duration).Should().BeApproximately(frames[^1] + (1 / 30.0), 0.15, "the sound ends beside the picture");
    }

    // Sound that plays on past the picture's hidden end (T-394 review): the join reads well over a hundred hidden pictures, and
    // ffmpeg takes no chain of that many terms.
    [SkippableFact]
    public async Task Join_OfAClipWhoseSoundRunsPastItsHiddenPictures_LeavesOutEveryOne()
    {
        RequireBinaries();
        var whole = await WholeAsync();
        var longer = EditListPatch.Write(In("sound-longer.mp4"), whole, endMs: 3000, soundEndMs: 7900);

        var (result, run) = await JoinAsync(new[] { longer, whole });

        Regex.Matches(run.Filter!, @"eq\(pos").Count.Should().BeGreaterThan(99, "precondition");
        await AssertLosesNoPictureAsync(result.OutputPath!, new[] { longer, whole });
        await AssertSqueezesNothingAsync(result.OutputPath!);
    }

    // A copy of a clip with its end hidden, beside the clip itself (T-394 review): the two hold their pictures at the same positions,
    // and one window for all the copy's hidden pictures took shown ones of the clip after it.
    [SkippableTheory]
    [InlineData(300, true)]
    [InlineData(1100, true)]
    [InlineData(100, false)]
    public async Task Join_OfACopyThatHidesItsEndBesideItsSource_LosesNoPictureOfTheSource(int endMs, bool coarse)
    {
        RequireBinaries();
        var source = coarse ? await CoarselyInterleavedAsync() : await WholeAsync();
        var copy = HideEnd(source, endMs, "copy.mp4");
        var clips = coarse
            ? new[] { (copy, true), (source, false) }
            : new[] { (copy, true), (source, false), (copy, true) };

        var (result, _) = await JoinAsync(clips.Select(c => c.Item1).ToArray());

        await AssertLosesNoPictureAsync(result.OutputPath!, clips.Select(c => c.Item1));
        await AssertSqueezesNothingAsync(result.OutputPath!);
    }

    // The two halves of one video that only edit lists cut, on a keyframe (T-394 review): the second holds the first's hidden
    // pictures at the same positions and the same times, and shows them.
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Join_OfTheTwoHalvesOfAVideoThatEditListsCut_LosesNoPicture(bool coarse)
    {
        RequireBinaries();
        var source = coarse ? await CoarselyInterleavedAsync() : await WholeAsync();
        var first = HideEnd(source, 2500, "first-half.mp4");
        var second = EditListPatch.Write(In("second-half.mp4"), source, startMs: 2500);

        var (result, run) = await JoinAsync(new[] { first, second });

        run.Filter.Should().NotBeNull("precondition");
        await AssertLosesNoPictureAsync(result.OutputPath!, new[] { first, second });
        await AssertSqueezesNothingAsync(result.OutputPath!);
    }

    // Short pieces of one video cut out by edit lists alone, inside their groups, after the whole of it (T-394 review).
    [SkippableFact]
    public async Task Join_OfShortPiecesThatEditListsCutFromOneVideo_LosesNoPicture()
    {
        RequireBinaries();
        var whole = await WholeAsync();
        var clips = new[]
        {
            whole,
            EditListPatch.Write(In("piece-1.mp4"), whole, endMs: 1992, startMs: 1729),
            EditListPatch.Write(In("piece-2.mp4"), whole, endMs: 4051, startMs: 3103),
        };

        var (result, _) = await JoinAsync(clips);

        await AssertLosesNoPictureAsync(result.OutputPath!, clips);
        await AssertSqueezesNothingAsync(result.OutputPath!);
    }

    // Two video tracks and a clip that ends within two seconds of its file's start (T-394 review): asked from time zero, ffprobe
    // began at the next keyframe, missed the second track's packets, and the cut stopped the join ahead of the last pictures.
    [SkippableFact]
    public async Task Join_OfAShortClipWithTwoVideoTracks_LosesNoPicture()
    {
        RequireBinaries();
        var two = In("two-videos.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc2=duration=8:size=320x240:rate=30")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=8:size=96x64:rate=25")
            .Raw("-f", "lavfi", "-i", "sine=duration=8:sample_rate=48000")
            .Raw("-map", "0:v", "-map", "1:v", "-map", "2:a", "-map", "2:a", "-c:v", "libx264", "-g", "50", "-pix_fmt", "yuv420p")
            .Raw("-c:a", "aac", "-chunk_duration", "300000")
            .Output(two));
        var clip = EditListPatch.Write(In("short.mp4"), two, endMs: 3578, startMs: 2067);

        var (result, _) = await JoinAsync(new[] { clip });

        await AssertLosesNoPictureAsync(result.OutputPath!, new[] { clip });
    }

    // A first clip that starts between keyframes: a copy leaves out what is ahead of the first one, and the drop times count from it.
    [SkippableFact]
    public async Task Join_OfAFirstClipThatStartsBetweenKeyframesAndHidesItsEnd_SqueezesNothing()
    {
        RequireBinaries();
        var mid = In("mid.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(await CoarselyInterleavedAsync())
            .Raw("-map", "0", "-c", "copy", "-copyinkf", "-bsf:v", @"noise=drop=eq(n\,0)").Output(mid));
        // Its sound plays on past the picture's end, so hidden pictures are read and have to be found by their times.
        var hidden = EditListPatch.Write(In("mid-hidden.mp4"), mid, endMs: 4300, soundEndMs: 5000);

        var (result, run) = await JoinAsync(new[] { hidden, await WholeAsync() });

        run.Filter.Should().NotBeNull("precondition");
        await AssertSqueezesNothingAsync(result.OutputPath!);
        (await SoundClock.PastAsync(result.OutputPath!, _dir)).Should().BeApproximately(0, 0.1, "the sound stays in step");
    }

    // A filter too long for a command line is handed to ffmpeg in a file.
    [SkippableFact]
    public async Task Join_WithAFilterTooLongForTheCommandLine_HasFfmpegReadItFromAFile()
    {
        RequireBinaries();
        var hidden = HideEnd(await CoarselyInterleavedAsync(), 4500, "coarse-hidden.mp4");
        var whole = await WholeAsync();

        var (result, run) = await JoinAsync(new[] { hidden, whole }, longestInlineFilter: 0);

        run.Command.Should().Contain("-/bsf:v:0").And.NotContain("-bsf:v:0");
        await AssertHoldsWhatIsShownAsync(result.OutputPath!, new[] { (hidden, true), (whole, false) });
    }

    // An edit list of two pieces: their times run over one another, so no one time ends the file. It is left as it was, and the
    // result says what it may show.
    [SkippableFact]
    public async Task Join_OfAClipPutTogetherFromPieces_IsLeftAsItWas_AndSaysSo()
    {
        RequireBinaries();
        var whole = await WholeAsync();
        var pieces = EditListPatch.Write(In("pieces.mp4"), whole, pieces: new[] { (0.0, 3.5), (5.0, 0.5) });
        var clips = new[] { pieces, whole };

        var (result, run) = await JoinAsync(clips);

        result.Warning.Should().Be("Clip 1 is put together from pieces of its video. The joined file may show what the clip hides "
            + "between and after them, with broken pictures there.");
        run.List.Should().Be(JoinArgsBuilder.RenderConcatList(clips));
    }

    // Clips that hide nothing and end where their headers say get the list the join gave before.
    [SkippableFact]
    public async Task Join_OfClipsThatHideNothing_GivesTheListItGave()
    {
        RequireBinaries();
        var whole = await WholeAsync();
        var mov = await WholeAsync(extension: ".mov");
        var clips = new[] { whole, mov, whole };

        var (result, run) = await JoinAsync(clips);

        run.List.Should().Be(JoinArgsBuilder.RenderConcatList(clips));
        result.Warning.Should().BeNull();
    }
}
