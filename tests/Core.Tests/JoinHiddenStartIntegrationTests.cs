using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-347 (SPEC-003 I34) - a Join where a clip after the first hides pictures before its start: an MP4 or QuickTime file trimmed
/// without re-encoding keeps them behind an edit list, at times below zero. Real ffmpeg, synthetic media.
///
/// <para><b>The defect.</b> The concat demuxer places a clip by its start time, so those packets fell before the joint and
/// ffmpeg squeezed them: exit 0, reported as joined, with "Non-monotonic DTS" lines, picture steps of under half a
/// millisecond and the sound running past its own clock.</para>
///
/// <para><b>The fix under test.</b> Such a clip gets an <c>inpoint</c> at its earliest packet, so all of it lands after the
/// clip before, and the result says it shows what its file hides.</para>
/// </summary>
public sealed class JoinHiddenStartIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public JoinHiddenStartIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t347-" + Guid.NewGuid().ToString("N"));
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

    /// <summary>20 s of H.264 at 30 fps with a keyframe every 2.5 s, with AAC sound unless <paramref name="silent"/>.</summary>
    private async Task<string> WholeAsync(bool silent = false)
    {
        var path = In(silent ? "whole-silent.mp4" : "whole.mp4");
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=20:size=320x240:rate=30");
        if (!silent)
        {
            args.Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=20").Raw("-c:a", "aac");
        }

        await MakeAsync(args
            .Raw("-c:v", "libx264", "-g", "75", "-keyint_min", "75", "-sc_threshold", "0", "-pix_fmt", "yuv420p")
            .Output(path));
        return path;
    }

    /// <summary>
    /// <see cref="WholeAsync"/> trimmed 3.3 s in without re-encoding: its first keyframe is at -0.8 s, hidden by the edit list.
    /// </summary>
    private async Task<string> TrimmedAsync(string extension = ".mp4", bool silent = false)
    {
        var path = In((silent ? "trimmed-silent" : "trimmed") + extension);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-ss", "3.3")
            .Input(await WholeAsync(silent))
            .Raw("-map", "0", "-c", "copy", "-avoid_negative_ts", "disabled").Output(path));
        return path;
    }

    /// <summary>
    /// <see cref="WholeAsync"/> with a track that is neither picture nor sound, two chapters or a subtitle cue every 5 s,
    /// trimmed as <see cref="TrimmedAsync"/> trims: that track's hidden packet sits far before the picture's.
    /// </summary>
    private async Task<string> TrimmedWithAsync(string track)
    {
        var whole = await WholeAsync();
        var extra = In(track == "chapters" ? "chapters.txt" : "cues.srt");
        await File.WriteAllTextAsync(extra, track == "chapters"
            ? ";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=10000\ntitle=one\n"
                + "[CHAPTER]\nTIMEBASE=1/1000\nSTART=10000\nEND=20000\ntitle=two\n"
            : "1\n00:00:00,000 --> 00:00:15,000\none long cue\n\n2\n00:00:16,000 --> 00:00:18,000\ntwo\n");

        var with = In($"with-{track}.mp4");
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(whole).Input(extra).Raw("-map", "0");
        if (track == "chapters")
        {
            args.Raw("-map_metadata", "1", "-map_chapters", "1", "-c", "copy");
        }
        else
        {
            args.Raw("-map", "1", "-c", "copy", "-c:s", "mov_text");
        }

        await MakeAsync(args.Output(with));
        var path = In($"trimmed-{track}.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-ss", "3.3").Input(with)
            .Raw("-map", "0", "-c", "copy", "-avoid_negative_ts", "disabled").Output(path));
        return path;
    }

    // serves-spec: SPEC-003#I34 - T-347 review: a chapter or subtitle packet hidden far before the picture must not become the
    // clip's inpoint. It froze the picture for seconds, and on a long film minutes, in a join reported as done.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("chapters")]
    [InlineData("subtitles")]
    public async Task Join_OfATrimmedClipWithATrackThatStartsFarEarlier_AddsNoDeadTime(string track)
    {
        RequireBinaries();
        var clips = new[] { await WholeAsync(), await TrimmedWithAsync(track) };

        var (result, run) = await JoinAsync(clips);

        _output.WriteLine(run.List);
        var frames = (await SmartCutJointTiming.PacketsAsync(result.OutputPath!, "v:0")).Select(p => p.Pts).OrderBy(t => t).ToList();
        frames.Zip(frames.Skip(1), (a, b) => b - a).Max().Should().BeLessThan(0.2, "no picture is held at the joint");
        frames.Zip(frames.Skip(1), (a, b) => b - a).Count(step => step < 0.0005).Should().Be(0, "nor squeezed");
        var sourceFrames = await PacketCountAsync(clips[0], "v:0") + await PacketCountAsync(clips[1], "v:0");
        frames.Should().HaveCount(sourceFrames);
        (frames[^1] - frames[0]).Should().BeLessThan((sourceFrames / 30.0) + 0.5, "the joined file is as long as its pictures");
    }

    /// <summary>
    /// A 20 s file whose sound track (or second sound track) stops after <paramref name="seconds"/>, and the same file trimmed
    /// 3.3 s in: the copy keeps that track's last packet before the cut, before the picture's first at 2.5 s.
    /// </summary>
    private async Task<(string Whole, string Trimmed)> EndedSoundAsync(bool secondTrack, string seconds)
    {
        var whole = In($"ended-{secondTrack}-{seconds}.mp4");
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=20:size=320x240:rate=30");
        if (secondTrack)
        {
            args.Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=20");
        }

        args.Raw("-f", "lavfi", "-i", "sine=frequency=880:sample_rate=48000:duration=" + seconds).Raw("-map", "0", "-map", "1");
        if (secondTrack)
        {
            args.Raw("-map", "2");
        }

        await MakeAsync(args
            .Raw("-c:v", "libx264", "-g", "75", "-keyint_min", "75", "-sc_threshold", "0", "-pix_fmt", "yuv420p", "-c:a", "aac")
            .Output(whole));
        var trimmed = In($"ended-{secondTrack}-{seconds}-trimmed.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-ss", "3.3").Input(whole)
            .Raw("-map", "0", "-c", "copy", "-avoid_negative_ts", "disabled").Output(trimmed));
        return (whole, trimmed);
    }

    // serves-spec: SPEC-003#I34 - T-347 review, round 2: a sound track that ended before the cut leaves its last packet far
    // before the picture; taken as the inpoint it froze the picture for as long.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(false, "0.5")]
    [InlineData(true, "0.5")]
    [InlineData(false, "2.0")]
    [InlineData(true, "2.0")]
    public async Task Join_OfATrimmedClipWhoseSoundEndedBeforeTheCut_AddsNoDeadTime(bool secondTrack, string seconds)
    {
        RequireBinaries();
        var (whole, trimmed) = await EndedSoundAsync(secondTrack, seconds);

        var (result, run) = await JoinAsync(new[] { whole, trimmed });

        _output.WriteLine(run.List);
        var frames = (await SmartCutJointTiming.PacketsAsync(result.OutputPath!, "v:0")).Select(p => p.Pts).OrderBy(t => t).ToList();
        frames.Zip(frames.Skip(1), (a, b) => b - a).Max().Should().BeLessThan(0.2, "no picture is held at the joint");
        frames.Zip(frames.Skip(1), (a, b) => b - a).Count(step => step < 0.0005).Should().Be(0, "nor squeezed");
        frames.Should().HaveCount(await PacketCountAsync(whole, "v:0") + await PacketCountAsync(trimmed, "v:0"));
    }

    /// <summary>A 20 s file with uncompressed sound and a keyframe every 5 s, and the same trimmed <paramref name="seconds"/> in.</summary>
    private async Task<(string Whole, string Trimmed)> UncompressedAsync(string seconds, string extension = ".mov")
    {
        var whole = In($"pcm-{seconds}{extension}");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=20:size=320x240:rate=30")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=20")
            .Raw("-c:v", "libx264", "-g", "150", "-keyint_min", "150", "-sc_threshold", "0", "-pix_fmt", "yuv420p")
            .Raw("-c:a", "pcm_s16le")
            .Output(whole));
        var trimmed = In($"pcm-{seconds}-trimmed{extension}");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-ss", seconds).Input(whole)
            .Raw("-map", "0", "-c", "copy", "-avoid_negative_ts", "disabled").Output(trimmed));
        return (whole, trimmed);
    }

    // serves-spec: SPEC-003#I34 - the repro of T-356, written first: uncompressed sound cannot hold a silent stretch in an MP4
    // or MOV. Where it begins later than the hidden pictures (a cut 4 s past a keyframe), a join into one either moved all later
    // sound seconds early (with an inpoint) or squeezed the pictures and ran the sound late (without). Such a join is refused.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mov")]
    [InlineData(".mp4")]
    public async Task Join_OfUncompressedSoundThatBeginsAfterTheHiddenPictures_IntoMovOrMp4_IsRefused(string extension)
    {
        RequireBinaries();
        var (whole, trimmed) = await UncompressedAsync("4", extension);
        var run = new JoinRunRecorder();
        var engine = new JoinEngine(run, Probe(), new ErrorLogWriter(In("logs")));
        var output = In("refused" + extension);

        var result = await engine.JoinAsync(new JoinRequest(new[] { whole, trimmed, whole }, output));

        result.Success.Should().BeFalse();
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("pcm_hidden_start");
        _output.WriteLine(mismatch.Detail);
        mismatch.Detail.Should().Contain("Clip 2 ").And.Contain(".mkv").And.Contain("first");
        run.List.Should().BeEmpty("ffmpeg is not run");
        Directory.GetFiles(_dir, "refused*").Should().BeEmpty();
    }

    // serves-spec: SPEC-003#I34 - Matroska holds the silent stretch, so the same clips join into it: no squeezed picture, every
    // packet kept, no sound over other sound, and the sound ends with the picture.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mov")]
    [InlineData(".mp4")]
    public async Task Join_OfUncompressedSoundThatBeginsAfterTheHiddenPictures_IntoMkv_IsInStep(string extension)
    {
        RequireBinaries();
        var (whole, trimmed) = await UncompressedAsync("4", extension);
        var clips = new[] { whole, trimmed, whole };

        var (result, run) = await JoinAsync(clips, ".mkv");

        run.List.Should().Contain("inpoint -");
        run.StdErr.Should().NotContain("onoton");
        result.Warning.Should().StartWith("Clip 2 shows footage").And.NotContain("cleanly");
        var frames = (await SmartCutJointTiming.PacketsAsync(result.OutputPath!, "v:0")).Select(p => p.Pts).OrderBy(t => t).ToList();
        frames.Should().HaveCount((2 * await PacketCountAsync(whole, "v:0")) + await PacketCountAsync(trimmed, "v:0"));
        frames.Zip(frames.Skip(1), (a, b) => b - a).Count(step => step < 0.0005).Should().Be(0);
        frames.Zip(frames.Skip(1), (a, b) => b - a).Max().Should().BeLessThan(0.1);
        var sound = await SmartCutJointTiming.PacketsAsync(result.OutputPath!, "a:0");
        sound.Zip(sound.Skip(1), (a, b) => b.Pts - (a.Pts + a.Duration)).Min().Should().BeGreaterThan(-0.005, "no sound lies over other sound");
        sound.Max(p => p.Pts + p.Duration).Should().BeApproximately(frames[^1] + (1 / 30.0), 0.1, "the sound ends with the picture");
    }

    // serves-spec: SPEC-003#I34 - the refusal's other way out: with that clip first the join is made and is in step.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_OfUncompressedSoundThatBeginsAfterTheHiddenPictures_WithThatClipFirst_IsInStep()
    {
        RequireBinaries();
        var (whole, trimmed) = await UncompressedAsync("4");

        var (result, run) = await JoinAsync(new[] { trimmed, whole }, ".mov");

        run.StdErr.Should().NotContain("onoton");
        var frames = (await SmartCutJointTiming.PacketsAsync(result.OutputPath!, "v:0")).Select(p => p.Pts).OrderBy(t => t).ToList();
        frames.Zip(frames.Skip(1), (a, b) => b - a).Count(step => step < 0.0005).Should().Be(0);
        var sound = await SmartCutJointTiming.PacketsAsync(result.OutputPath!, "a:0");
        sound.Max(p => p.Pts + p.Duration).Should().BeApproximately(frames[^1] + (1 / 30.0), 0.1);
        (await SoundPastItsClockAsync(result.OutputPath!)).Should().BeApproximately(0, 0.1);
    }

    // serves-spec: SPEC-003#I34 - where the uncompressed sound does begin with the hidden pictures (a cut 0.8 s past a
    // keyframe), the clip is joined like any other.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_OfUncompressedSoundThatBeginsWithTheHiddenPictures_SqueezesNothing()
    {
        RequireBinaries();
        var (whole, trimmed) = await UncompressedAsync("5.8");

        var (result, run) = await JoinAsync(new[] { whole, trimmed, whole }, ".mov");

        _output.WriteLine(run.List);
        run.List.Should().Contain("inpoint -");
        var frames = (await SmartCutJointTiming.PacketsAsync(result.OutputPath!, "v:0")).Select(p => p.Pts).OrderBy(t => t).ToList();
        frames.Zip(frames.Skip(1), (a, b) => b - a).Count(step => step < 0.0005).Should().Be(0);
        frames.Zip(frames.Skip(1), (a, b) => b - a).Max().Should().BeLessThan(0.3);
        (await SoundPastItsClockAsync(result.OutputPath!)).Should().BeApproximately(0, 0.1);
        var sound = await SmartCutJointTiming.PacketsAsync(result.OutputPath!, "a:0");
        var soundEnd = sound.Max(p => p.Pts + p.Duration);
        soundEnd.Should().BeApproximately(frames[^1] + (1 / 30.0), 0.3, "the sound ends with the picture");
    }

    private async Task<string[]> ClipsAsync(string join)
    {
        switch (join)
        {
            case "parts-swapped":
                {
                    var split = await new SplitEngine(Runner(), Probe()).SplitAsync(new SplitRequest(
                        await TrimmedAsync(), new[] { TimeSpan.FromSeconds(6.7) }, In("parts")));
                    var parts = split.Segments.Select(s => s.Path).ToArray();
                    parts.Should().HaveCount(2);
                    return new[] { parts[1], parts[0] };
                }

            case "trimmed-twice":
                {
                    var trimmed = await TrimmedAsync();
                    return new[] { trimmed, trimmed };
                }

            case "whole-trimmed":
                return new[] { await WholeAsync(), await TrimmedAsync() };
            case "whole-trimmed-whole":
                {
                    var whole = await WholeAsync();
                    return new[] { whole, await TrimmedAsync(), whole };
                }

            case "quicktime":
                {
                    var whole = In("whole.mov");
                    await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(await WholeAsync())
                        .Raw("-map", "0", "-c", "copy").Output(whole));
                    return new[] { whole, await TrimmedAsync(".mov") };
                }

            case "silent":
                return new[] { await WholeAsync(silent: true), await TrimmedAsync(silent: true) };
            default:
                throw new ArgumentOutOfRangeException(nameof(join), join, null);
        }
    }

    /// <summary>The real runner, keeping the last run's stderr and the concat list it read.</summary>
    private sealed class JoinRunRecorder : IFfmpegRunner
    {
        public string StdErr { get; private set; } = string.Empty;

        public string List { get; private set; } = string.Empty;

        public async Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            var tokens = args.ToList().ToList();
            List = await File.ReadAllTextAsync(tokens[tokens.IndexOf("-i") + 1], ct);
            var result = await Runner().RunAsync(args, totalDuration, progress, ct);
            StdErr = result.StdErrText;
            return result;
        }
    }

    private async Task<(JoinResult Result, JoinRunRecorder Run)> JoinAsync(string[] clips, string extension = ".mp4")
    {
        var run = new JoinRunRecorder();
        var engine = new JoinEngine(run, Probe(), new ErrorLogWriter(In("logs")));
        var result = await engine.JoinAsync(new JoinRequest(clips, In("joined" + extension)));
        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        return (result, run);
    }

    private static async Task<int> PacketCountAsync(string path, string selector) =>
        (await SmartCutJointTiming.PacketsAsync(path, selector)).Count;

    /// <summary>
    /// How much longer the first sound track plays, decoded packet after packet, than the span of its own timestamps: packets
    /// squeezed onto one another play one after the other.
    /// </summary>
    private async Task<double> SoundPastItsClockAsync(string path)
    {
        var pcm = In("sound-" + Guid.NewGuid().ToString("N") + ".raw");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(path)
            .Raw("-map", "0:a:0", "-f", "s16le", "-ac", "1", "-ar", "48000").Output(pcm));
        var packets = await SmartCutJointTiming.PacketsAsync(path, "a:0");
        // What is hidden before zero is not played, so the clock starts where the file does.
        var clock = packets.Max(p => p.Pts + p.Duration) - Math.Max(0, packets.Min(p => p.Pts));
        return (new FileInfo(pcm).Length / 2 / 48000.0) - clock;
    }

    // serves-spec: SPEC-003#I34 - the repro, written first (T-347): the ticket's three joins, the same with a third clip after
    // the trimmed one, in QuickTime, and with no sound. No "DTS" line from the join, no squeezed picture step, every packet
    // kept, the sound in step with its own clock, and the result names the clip.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("parts-swapped", ".mp4", "Clip 2 ")]
    [InlineData("trimmed-twice", ".mp4", "Clip 2 ")]
    [InlineData("whole-trimmed", ".mp4", "Clip 2 ")]
    [InlineData("whole-trimmed-whole", ".mp4", "Clip 2 ")]
    [InlineData("quicktime", ".mov", "Clip 2 ")]
    [InlineData("silent", ".mp4", "Clip 2 ")]
    public async Task Join_WithAClipThatHidesItsStartAfterTheFirst_SqueezesNothing(string join, string extension, string named)
    {
        RequireBinaries();
        var clips = await ClipsAsync(join);

        var (result, run) = await JoinAsync(clips, extension);

        run.StdErr.Split('\n').Where(l => l.Contains("DTS", StringComparison.Ordinal) && l.Contains("onoton", StringComparison.Ordinal))
            .Should().HaveCountLessThanOrEqualTo(join == "whole-trimmed-whole" ? 1 : 0, "one is the AAC priming of a clip that hides nothing");
        var frames = (await SmartCutJointTiming.PacketsAsync(result.OutputPath!, "v:0")).Select(p => p.Pts).OrderBy(t => t).ToList();
        frames.Zip(frames.Skip(1), (a, b) => b - a).Count(step => step < 0.0005).Should().Be(0, "no picture is squeezed onto another");

        var sourceFrames = 0;
        var sourceSound = 0;
        foreach (var clip in clips)
        {
            sourceFrames += await PacketCountAsync(clip, "v:0");
            sourceSound += await PacketCountAsync(clip, "a");
        }

        frames.Should().HaveCount(sourceFrames, "every picture is kept");
        (await PacketCountAsync(result.OutputPath!, "a")).Should().Be(sourceSound, "every sound packet is kept");
        (await SmartCutJointIntegrity.DecodeAsync(result.OutputPath!)).Lines.Should().BeEmpty();
        if (join != "silent")
        {
            (await SoundPastItsClockAsync(result.OutputPath!)).Should().BeApproximately(0, 0.1);
        }

        _output.WriteLine(result.Warning ?? "no warning");
        result.Warning.Should().StartWith(named).And.Contain("before").And.Contain("does not hide it");
    }

    // serves-spec: SPEC-003#I34 - clips that hide nothing get the list the join gave before, and no warning.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_OfClipsThatHideNothing_GivesTheListItGave()
    {
        RequireBinaries();
        var whole = await WholeAsync();
        var clips = new[] { whole, whole };

        var (result, run) = await JoinAsync(clips);

        run.List.Should().Be(JoinArgsBuilder.RenderConcatList(clips));
        result.Warning.Should().BeNull();
    }

    /// <summary>The clips of <see cref="Join_WithATrimmedClipFirst_KeepsWhatItHidesHidden"/>; the first one always hides its start.</summary>
    private async Task<string[]> TrimmedFirstAsync(string join)
    {
        switch (join)
        {
            case "alone":
                return new[] { await TrimmedAsync() };
            case "ahead-of-whole":
                return new[] { await TrimmedAsync(), await WholeAsync() };
            case "ahead-of-trimmed":
                {
                    var trimmed = await TrimmedAsync();
                    return new[] { trimmed, trimmed };
                }

            case "ahead-of-whole-and-trimmed":
                return new[] { await TrimmedAsync(), await WholeAsync(), await TrimmedAsync() };
            case "quicktime":
                {
                    var whole = In("whole.mov");
                    await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(await WholeAsync())
                        .Raw("-map", "0", "-c", "copy").Output(whole));
                    return new[] { await TrimmedAsync(".mov"), whole };
                }

            case "cut-on-a-keyframe":
                {
                    // Cut 5 s in, on a keyframe: no picture is hidden, only the sound ahead of the cut.
                    var onKey = In("on-key.mp4");
                    await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-ss", "5")
                        .Input(await WholeAsync()).Raw("-map", "0", "-c", "copy", "-avoid_negative_ts", "disabled").Output(onKey));
                    return new[] { onKey, await WholeAsync() };
                }

            case "uncompressed":
                {
                    var (whole, trimmed) = await UncompressedAsync("4");
                    return new[] { trimmed, whole };
                }

            case "open-gop":
                {
                    var whole = In("open-gop.mp4");
                    await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
                        .Raw("-f", "lavfi", "-i", "testsrc=duration=20:size=320x240:rate=30")
                        .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=20")
                        .Raw("-c:v", "libx265", "-x265-params", "open-gop=1:keyint=75:min-keyint=75:scenecut=0:log-level=error")
                        .Raw("-pix_fmt", "yuv420p", "-c:a", "aac").Output(whole));
                    var trimmed = In("open-gop-trimmed.mp4");
                    await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-ss", "3.3").Input(whole)
                        .Raw("-map", "0", "-c", "copy", "-avoid_negative_ts", "disabled").Output(trimmed));
                    return new[] { trimmed, whole };
                }

            default:
                throw new ArgumentOutOfRangeException(nameof(join), join, null);
        }
    }

    // serves-spec: SPEC-003#I34 - the repro of T-355, written first: a trimmed first clip, alone or ahead of another, keeps what
    // its file hides hidden in an MP4 or MOV. The joined file shows what the first clip's file shows and all of every later
    // clip, starting at the first picture, with nothing squeezed or held where the clips meet.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("alone", ".mp4")]
    [InlineData("alone", ".mov")]
    [InlineData("alone", ".m4v")]
    [InlineData("alone", ".3gp")]
    [InlineData("ahead-of-whole", ".mp4")]
    [InlineData("ahead-of-trimmed", ".mp4")]
    [InlineData("ahead-of-whole-and-trimmed", ".mp4")]
    [InlineData("quicktime", ".mov")]
    [InlineData("cut-on-a-keyframe", ".mp4")]
    [InlineData("uncompressed", ".mov")]
    [InlineData("open-gop", ".mp4")]
    public async Task Join_WithATrimmedClipFirst_KeepsWhatItHidesHidden(string join, string extension)
    {
        RequireBinaries();
        var clips = await TrimmedFirstAsync(join);

        var (result, run) = await JoinAsync(clips, extension);

        var first = await LosslessPartOracle.ReadAsync(clips[0], _dir);
        var joined = await LosslessPartOracle.ReadAsync(result.OutputPath!, _dir);
        var later = new List<LosslessPartOracle.Media>();
        foreach (var clip in clips.Skip(1))
        {
            later.Add(await LosslessPartOracle.ReadAsync(clip, _dir));
        }

        static int Packets(LosslessPartOracle.Media media, string kind) => media.Packets.Count(p => p.Kind == kind);
        static int Shown(LosslessPartOracle.Media media) => media.Packets.Count(p => p.Kind == "audio" && !p.Discard);

        // The first clip as its file shows it; a later one shows all it holds (I34).
        joined.Frames.Should().HaveCount(first.Frames.Count + later.Sum(m => Packets(m, "video")));
        Shown(joined).Should().Be(Shown(first) + later.Sum(m => Packets(m, "audio")));
        joined.Frames.Take(first.Frames.Count).Select(f => f.Hash).Should().Equal(first.Frames.Select(f => f.Hash));
        joined.Frames[0].Seconds.Should().BeApproximately(first.Frames[0].Seconds - first.Start, 0.002);

        var steps = joined.Frames.Zip(joined.Frames.Skip(1), (a, b) => b.Seconds - a.Seconds).ToList();
        steps.Count(step => step < 0.0005).Should().Be(0, "no picture is squeezed onto another");
        steps.Max().Should().BeLessThan(0.2, "none is held");
        (await SmartCutJointIntegrity.DecodeAsync(result.OutputPath!)).Lines.Should().BeEmpty();
        (await SoundPastItsClockAsync(result.OutputPath!)).Should().BeApproximately(0, 0.1);
        run.StdErr.Split('\n').Where(l => l.Contains("onoton", StringComparison.Ordinal))
            .Should().HaveCountLessThanOrEqualTo(join == "alone" ? 0 : 1, "one is the AAC priming of a clip that hides nothing");

        _output.WriteLine(result.Warning ?? "no warning");
        if (clips.Length == 1 || join is not ("ahead-of-trimmed" or "ahead-of-whole-and-trimmed"))
        {
            result.Warning.Should().BeNull("the first clip shows nothing it hid");
        }
        else
        {
            result.Warning.Should().StartWith(join == "ahead-of-trimmed" ? "Clip 2 " : "Clip 3 ");
        }
    }

    // serves-spec: SPEC-003#I34 - Matroska has no edit list: the first clip's hidden pictures show in it, and the result says so.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_WithATrimmedClipFirst_IntoMkv_ShowsWhatItHides_AndSaysSo()
    {
        RequireBinaries();
        var clips = new[] { await TrimmedAsync(), await WholeAsync() };

        var (result, _) = await JoinAsync(clips, ".mkv");

        result.Warning.Should().StartWith("Clip 1 ").And.Contain("does not hide it");
        (await LosslessBoundary.CountFramesAsync(result.OutputPath!))
            .Should().Be(await PacketCountAsync(clips[0], "v:0") + await PacketCountAsync(clips[1], "v:0"));
    }
}
