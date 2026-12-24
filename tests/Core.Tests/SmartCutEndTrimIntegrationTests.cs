using System.Globalization;
using FluentAssertions;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-224 (G-059, SPEC-001 I40 / I71) - an Exact cut that trims only the end keeps the end you set.
///
/// <para><b>The defect.</b> <c>SmartCutPlanner.Plan</c> returns <c>PureCopy</c> whenever the START is on a keyframe (or at 0) and
/// ignores the END; the engine then handed the row to the lossless cut, which snaps a mid-GOP outro to a keyframe, with no
/// warning - while the Bulk Cut row showed and judged the outro as requested. Measured on a <c>g=50</c>, 25 fps source: an
/// outro-only cut (intro 0, outro 7.1 s) came out 8.10 s long, the lossless cut's length.</para>
///
/// <para><b>The fix under test.</b> A <c>PureCopy</c> plan with a mid-GOP end is the Exact joint without its head: one concat of
/// the source itself, <c>inpoint</c> the keyframe the cut starts on, <c>outpoint</c> the requested end - a stream copy, no
/// encoder. The first two tests use only what the shipped code already has (the Bulk engine with the real Exact engine and the
/// joint check), so this file runs against the code before the fix, where the repro fails with the snapped length.</para>
/// </summary>
public sealed class SmartCutEndTrimIntegrationTests : IClassFixture<LosslessBoundaryFixtures>, IDisposable
{
    private readonly LosslessBoundaryFixtures _fx;
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public SmartCutEndTrimIntegrationTests(LosslessBoundaryFixtures fx, ITestOutputHelper output)
    {
        _fx = fx;
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t224-" + Guid.NewGuid().ToString("N"));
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

    private static MediaProbe Probe() => new(new FfprobeRunner(Locator()));

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    /// <summary>The ticket's source: 12 s, 25 fps, a closed GOP of 50 frames (a keyframe every 2 s), with B-frames (has_b_frames 2).</summary>
    private Task<string> MakeSourceAsync(string name = "g50.mp4") =>
        SmartCutJointIntegrityTests.MakeFixtureAsync(
            _dir, name, 12, 25, "-c:v", "libx264", "-g", "50", "-keyint_min", "50", "-sc_threshold", "0", "-bf", "2");

    /// <summary>One Exact row through the Bulk engine, with the real Exact engine and the real lossless engine behind it.</summary>
    private async Task<(BulkTrimItemResult Row, string Dest)> RunExactRowAsync(string src, double intro, double? outro, string? destName = null)
    {
        var dest = Path.Combine(_dir, "trimmed", destName ?? "g50_trimmed" + Path.GetExtension(src));
        var runner = new FfmpegRunner(Locator());
        var probe = Probe();
        var logs = new ErrorLogWriter(Path.Combine(_dir, "logs")); // never %LOCALAPPDATA%
        var split = new SplitEngine(runner, probe, logs, new FakeDiskSpaceProbe(long.MaxValue));
        var batch = new BulkTrimEngine(
            split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue), new SmartCutEngine(runner, probe), null);

        var result = await batch.RunAsync(
            new[] { new BulkTrimItem(src, S(intro), outro is { } o ? S(o) : null, dest) },
            new BulkTrimOptions(Precision: CutPrecision.Exact));
        return (result.Items.Single(), dest);
    }

    // serves-spec: SPEC-001#I71 / SPEC-011#I158 - the repro, written first. An Exact row that trims only the end (intro 0), or an
    // intro on a keyframe and a mid-GOP outro, ends where the outro says: the video is End - Start long (within a frame short, and
    // the source's has_b_frames long: the concat's outpoint is a decoding time, T-220), decodes with no error, and is the source's own
    // frames in order from the keyframe. On the code before the fix the row fell back to the lossless cut and came out 8.10 s long for
    // an outro of 7.1 s, with only an unrelated bounds note.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(0.0, 7.1)]
    [InlineData(4.0, 9.1)]
    [InlineData(2.0, 11.3)]
    public async Task AnExactRow_ThatTrimsTheEnd_KeepsTheEndYouSet(double intro, double outro)
    {
        RequireBinaries();
        var src = await MakeSourceAsync();

        var (row, dest) = await RunExactRowAsync(src, intro, outro);

        row.Outcome.Should().Be(ItemOutcome.Done, row.Error?.Message);
        row.Warnings.Should().BeEmpty("the cut is exact, so there is nothing to warn about");
        File.Exists(dest).Should().BeTrue();

        var interval = await SmartCutJointTiming.FrameIntervalAsync(dest);
        var hasB = await SmartCutJointTiming.HasBFramesAsync(src);
        var frames = await SmartCutJointTiming.FrameCountAsync(dest);
        var span = frames * interval;
        var want = outro - intro;
        _output.WriteLine($"intro {intro} s, outro {outro} s: {frames} frames = {span:0.000} s (wanted {want:0.000} s, has_b_frames {hasB})");
        span.Should().BeInRange(
            want - interval - 1e-4, want + ((hasB + 1) * interval) + 1e-4,
            "End - Start, within a frame short and the end overrun of up to has_b_frames frames long (T-220); the lossless cut it replaces was 1-2 s too long");

        // The oracle counts the source's frames before End minus half a frame, so a request that falls between two frames (7.1 s, the
        // frames at 7.08 and 7.12 s) leaves the frame it falls in out of the source's tail: the allowance is has_b_frames + 1 here.
        // Sound and picture stay together. T-280: on an MP4 the end trim is the input seek (SmartCutArgsBuilder.EndTrimSeek), so both
        // start at 0 within one audio frame (the sound at the source's first audio packet at or after the keyframe: 0.017-0.020 s here),
        // and the sound ends at the end asked, within one audio frame. Before T-280 the concat began the sound at the packet the demuxer's
        // seek landed on, up to the reorder delay BEFORE the picture (the picture at 0.075-0.099 s), and ran it to where the picture ended.
        var videoStart = await SmartCutJointTiming.StreamStartAsync(dest, "v:0");
        var audioStart = await SmartCutJointTiming.StreamStartAsync(dest, "a:0");
        var audioDuration = await SmartCutJointTiming.StreamDurationAsync(dest, "a:0");
        _output.WriteLine($"video starts {videoStart:0.000000} s, audio starts {audioStart:0.000000} s, audio lasts {audioDuration:0.000} s");
        var audioFrame = 1024d / 44100;
        videoStart.Should().BeApproximately(0, audioFrame, "the picture starts at 0");
        audioStart.Should().BeApproximately(0, audioFrame, "the sound starts with the picture, within one audio frame");
        (audioStart + audioDuration).Should().BeApproximately(want, audioFrame, "the sound ends at the end asked, within one audio frame");

        var report = await SmartCutJointIntegrity.CheckAsync(dest, src, S(intro), S(intro), _dir, default, S(outro), hasB + 1);
        _output.WriteLine(report.Describe());
        report.ErrorLines.ToList().ForEach(_output.WriteLine);
        report.Passes.Should().BeTrue("0 decode errors, and the source's own frames from the keyframe on, in order: " + report.Describe());
    }

    // serves-spec: SPEC-001#I71 / I75 - the same cut through the engine itself, on the MP4 (T-280, renamed from
    // TheEndTrim_IsOneStreamCopyConcat_OfTheSourceItself): ONE ffmpeg run, an input seek on the SOURCE ITSELF with no encoder, no head, no
    // tail file and no concat list (SmartCutArgsBuilder.EndTrimSeek: -ss the keyframe, -t the end minus it, the sound before the keyframe
    // dropped, the video bounded by the decoding-time latch the probe read from the last GOP before the end: the keyframe at 8 s; the seek
    // starts 2 ms before the keyframe and -t runs 2 ms longer, T-280 review rounds 1 and 2); nothing
    // is left in the output folder. X is worked out here from the source's own packets, not by the code under test.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task TheEndTrimOfAnMp4_IsOneStreamCopySeek_OfTheSourceItself()
    {
        RequireBinaries();
        var src = await MakeSourceAsync();
        var dest = Path.Combine(_dir, "out", "cut.mp4");
        var runner = new SmartCutJointTiming.RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));

        var result = await new SmartCutEngine(runner, Probe()).CutAsync(src, S(4), S(9.1), dest);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        result.OutputPath.Should().Be(dest);
        result.Strategy.Should().Be(SmartCutStrategy.PureCopy, "the start is on a keyframe: nothing is re-encoded");
        result.ReencodedDuration.Should().Be(TimeSpan.Zero);
        result.EffectiveStart.Should().Be(S(4));
        runner.Commands.Should().ContainSingle("one stream-copy run, no head encode");
        runner.ConcatLists.Should().BeEmpty("no concat list on this route");
        var tokens = runner.Commands.Single().ToList();
        SplitArgsBuilder.SatisfiesCopyInvariant(tokens).Should().BeTrue("a stream copy: no encoder token");
        tokens.IndexOf("-ss").Should().BeLessThan(tokens.IndexOf("-i"), "an input seek");
        tokens[tokens.IndexOf("-ss") + 1].Should().Be("3.998", "2 ms before the keyframe (T-280 review rounds 1 and 2: the seek's lead)");
        tokens[tokens.IndexOf("-i") + 1].Should().Be(src);
        tokens[tokens.IndexOf("-t") + 1].Should().Be("5.102", "the end minus the seek point: the cut still ends at 9.1 s");
        tokens[tokens.IndexOf("-copypriorss") + 1].Should().Be("0");
        tokens.Should().NotContain("-avoid_negative_ts");

        // The stop: from the keyframe at 8 s (the last before 9.1 s), in decoding order, the first packet decoded at or after 9.1 s or
        // a keyframe shown at or after it; X is midway between the last kept packet's decoding time and the stop's, counted from 4 s's.
        var packets = (await EndTrimOracle.ReadSourceAsync(src, _dir)).VideoPackets;
        var keyDts = packets.Single(p => p.Key && Math.Abs(p.Pts - 4.0) < 0.001).Dts;
        var from = packets.ToList().FindIndex(p => p.Key && Math.Abs(p.Pts - 8.0) < 0.001);
        var stop = packets.Select((p, i) => (p, i)).First(x => x.i > from && (x.p.Dts >= 9.1 || (x.p.Key && x.p.Pts >= 9.1))).i;
        var expected = ((packets[stop - 1].Dts + packets[stop].Dts) / 2) - keyDts;
        var filter = tokens[tokens.IndexOf("-bsf:v") + 1];
        filter.Should().MatchRegex(@"^noise=drop=gte\(\(dts-startdts\)\*tb\\,\d+\.\d{6}\)$", "one token, the comma escaped, X to six decimals");
        double.Parse(filter[(filter.IndexOf("\\,", StringComparison.Ordinal) + 2)..^1], CultureInfo.InvariantCulture)
            .Should().BeApproximately(expected, 2e-6, "X from the source's own packets");
        _output.WriteLine($"-bsf:v {filter} (X worked out here: {expected:0.000000})");
        File.Exists(dest).Should().BeTrue();
        Directory.GetDirectories(Path.GetDirectoryName(dest)!, ".vsj-smartcut-*").Should().BeEmpty("the temp dir is swept");
    }

    // serves-spec: SPEC-001#I71 - an FLV remux keeps the concat (T-280: the new route is for MP4 and QuickTime only): one run, a
    // concat of the SOURCE ITSELF, inpoint the keyframe and outpoint the end, no encoder; nothing left in the output folder.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task TheEndTrimOfAnFlv_IsStillOneStreamCopyConcat_OfTheSourceItself()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("g50flv");
        var dest = Path.Combine(_dir, "out", "cut.flv");
        var runner = new SmartCutJointTiming.RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));

        var keyframe = (await Probe().GetKeyframesAsync(src))[2]; // 4.023 s: an FLV's times start a few ms in

        var result = await new SmartCutEngine(runner, Probe()).CutAsync(src, keyframe, S(9.1), dest);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        result.EffectiveStart.Should().Be(keyframe);
        runner.Commands.Should().ContainSingle("one concat, no head encode");
        JoinArgsBuilder.SatisfiesCopyInvariant(runner.Commands.Single()).Should().BeTrue("a stream copy: no encoder token");
        runner.ConcatLists.Should().ContainSingle().Which.Should().Be(
            "file '" + Path.GetFullPath(src) + "'\ninpoint " + SplitPlanner.ToFfmpegSeconds(keyframe) + "\n",
            "the source itself, from its keyframe to the requested end");
        File.Exists(dest).Should().BeTrue();
        Directory.GetDirectories(Path.GetDirectoryName(dest)!, ".vsj-smartcut-*").Should().BeEmpty("the temp dir is swept");
    }

    // serves-spec: SPEC-001#I46 / SPEC-001#I71 - an AVI is refused whatever the cut (T-202), so its end trim falls back with the
    // reason and the lossless cut's snapped end is announced: the gate is the one the Bulk Cut row asks before Run.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task TheEndTrimOfAnAvi_FallsBack_WithTheReason_AndRunsNoFfmpeg()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("g50avi");
        var dest = Path.Combine(_dir, "out", "cut.avi");
        var runner = new SmartCutJointTiming.RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));

        var result = await new SmartCutEngine(runner, Probe()).CutAsync(src, S(4), S(9.1), dest);

        result.FellBack.Should().BeTrue();
        result.FallbackReason.Should().Be("frame-exact cutting is not supported yet for .avi files");
        result.EndSnapped.Should().BeTrue("the lossless cut it falls back to ends on a keyframe, which the row says");
        runner.Commands.Should().BeEmpty();
        File.Exists(dest).Should().BeFalse();
    }

    // serves-spec: SPEC-001#I71 - without B-frames the outpoint is the end: the file holds exactly the source's frames of [4 s, 9.1 s)
    // (128 at 25 fps: 4.00 .. 9.08 s), none past the end. Pins the exactness the has_b_frames allowance of the first test hides.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnEndTrimOnASourceWithoutBFrames_HoldsExactlyTheFramesOfTheRange()
    {
        RequireBinaries();
        var src = await SmartCutJointIntegrityTests.MakeFixtureAsync(
            _dir, "bf0.mp4", 12, 25, "-c:v", "libx264", "-g", "50", "-keyint_min", "50", "-sc_threshold", "0", "-bf", "0");
        (await SmartCutJointTiming.HasBFramesAsync(src)).Should().Be(0, "precondition: the fixture has no B-frames");

        var (row, dest) = await RunExactRowAsync(src, 4.0, 9.1);

        row.Outcome.Should().Be(ItemOutcome.Done, row.Error?.Message);
        row.Warnings.Should().BeEmpty();
        (await SmartCutJointTiming.FrameCountAsync(dest)).Should().Be(128, "the frames at 4.00 .. 9.08 s, and not the one at 9.12 s");
        var report = await SmartCutJointIntegrity.CheckAsync(dest, src, S(4), S(4), _dir, default, S(9.1), allowedOverrunFrames: 1);
        _output.WriteLine(report.Describe());
        report.Passes.Should().BeTrue(report.Describe());
    }

    /// <summary>The ticket's source with one more stream: a cover picture (an MP4), or a timecode data track (a MOV).</summary>
    private async Task<string> MakeSourceWithExtraStreamAsync(string kind)
    {
        var mp4 = await MakeSourceAsync("plain-" + kind + ".mp4");
        var runner = new FfmpegRunner(Locator());
        string path;
        FfmpegArgs args;
        if (kind == "cover")
        {
            var jpg = Path.Combine(_dir, "cover.jpg");
            var made = await runner.RunAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
                .Raw("-f", "lavfi", "-i", "testsrc=size=160x120:rate=1:duration=1").Raw("-frames:v", "1").Output(jpg));
            made.ExitCode.Should().Be(0, made.StdErrText);
            path = Path.Combine(_dir, "cover.mp4");
            args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(mp4).Input(jpg)
                .Raw("-map", "0", "-map", "1", "-c", "copy", "-disposition:v:1", "attached_pic").Output(path);
        }
        else
        {
            path = Path.Combine(_dir, "timecode.mov");
            args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(mp4)
                .Raw("-map", "0", "-c", "copy", "-timecode", "01:00:00:00").Output(path);
        }

        var run = await runner.RunAsync(args);
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    // serves-spec: SPEC-001#I71 / SPEC-002#I51 - a source with a cover picture (the concat demuxer gave the file a 4 s empty start:
    // video at 4.0 s, format duration 9.2 s for 5.1 s of content) or a timecode data track (the concat fails: "Cannot map stream
    // #0:2 - unsupported type") keeps the lossless cut, which carries every stream, and the row says the end snaps. Both are found
    // by the review of the first version, which mapped every stream through the concat.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("cover")]
    [InlineData("timecode")]
    public async Task AnEndTrimOnASourceWithACoverPictureOrADataTrack_KeepsTheLosslessCut_AndTheRowSaysSo(string kind)
    {
        RequireBinaries();
        var src = await MakeSourceWithExtraStreamAsync(kind);
        (await Probe().ProbeAsync(src) is ProbeResult.ProbeSucceeded ok).Should().BeTrue();
        ((ProbeResult.ProbeSucceeded)await Probe().ProbeAsync(src)).Info.ExtraStreams.Should().BeGreaterThan(0, "precondition: the probe sees the extra stream");

        var runner = new SmartCutJointTiming.RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));
        var result = await new SmartCutEngine(runner, Probe()).CutAsync(src, S(4), S(9.1), Path.Combine(_dir, "out", "cut" + Path.GetExtension(src)));
        result.FellBack.Should().BeTrue();
        result.FallbackReason.Should().Be(SmartCutArgsBuilder.ExtraStreamsReason);
        result.EndSnapped.Should().BeTrue();
        runner.Commands.Should().BeEmpty();

        var (row, dest) = await RunExactRowAsync(src, 4.0, 9.1, "extra_trimmed" + Path.GetExtension(src));
        row.Outcome.Should().Be(ItemOutcome.Done, row.Error?.Message);
        row.Warnings.Should().Contain(w =>
            w.StartsWith(BulkTrimEngine.ExactFallbackPrefix) && w.Contains(SmartCutArgsBuilder.ExtraStreamsReason));
        File.Exists(dest).Should().BeTrue("the lossless cut produced the file");
    }

    // serves-spec: SPEC-001#I71 - the boundary: an end that is itself on a keyframe is where the lossless cut ends, exactly, so the
    // engine hands it back with no run (the same answer as before the fix); and so is a cut with no end at all.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(0.0, 8.0)]
    [InlineData(4.0, 10.0)]
    [InlineData(4.0, double.NaN)]
    public async Task AnEndOnAKeyframe_OrNoEnd_IsStillTheLosslessCut(double intro, double outro)
    {
        RequireBinaries();
        var src = await MakeSourceAsync();
        var dest = Path.Combine(_dir, "out", "cut.mp4");
        var runner = new SmartCutJointTiming.RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));

        var result = await new SmartCutEngine(runner, Probe()).CutAsync(src, S(intro), double.IsNaN(outro) ? null : S(outro), dest);

        result.FellBack.Should().BeTrue();
        result.FallbackReason.Should().Contain("already on a keyframe");
        result.Strategy.Should().Be(SmartCutStrategy.PureCopy);
        result.EndSnapped.Should().BeFalse("the lossless cut is exact here, so there is nothing to tell the user");
        runner.Commands.Should().BeEmpty();
        File.Exists(dest).Should().BeFalse();
    }

    // serves-spec: SPEC-001#I71 / SPEC-002#I50 - a source Exact does not cut (an MPEG-TS file: its timestamps do not start at zero)
    // keeps the lossless cut with a mid-GOP end too, and now SAYS the end snaps: the result carries it and the row's warning names
    // the reason. (Before the fix the engine handed a start on a keyframe back before it asked, so this was silent.)
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnEndTrimOnASourceExactDoesNotCut_FallsBack_AndTheRowSaysSo()
    {
        RequireBinaries();
        var mp4 = await MakeSourceAsync();
        var ts = Path.Combine(_dir, "g50.ts");
        var copy = await new FfmpegRunner(Locator()).RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error").Input(mp4).Raw("-map", "0", "-c", "copy").Output(ts));
        copy.ExitCode.Should().Be(0, copy.StdErrText);
        var keyframes = await Probe().GetKeyframesAsync(ts);
        keyframes.Count.Should().BeGreaterThan(4);
        var start = keyframes[2];
        var end = keyframes[4] + S(1.1);

        var runner = new SmartCutJointTiming.RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));
        var result = await new SmartCutEngine(runner, Probe()).CutAsync(ts, start, end, Path.Combine(_dir, "out", "cut.ts"));
        result.FellBack.Should().BeTrue();
        result.FallbackReason.Should().Be(SmartCutArgsBuilder.NonZeroStartTimeReason);
        result.EndSnapped.Should().BeTrue("the lossless cut ends at a keyframe, not 1.1 s into the next GOP");
        runner.Commands.Should().BeEmpty();

        var (row, dest) = await RunExactRowAsync(ts, start.TotalSeconds, end.TotalSeconds);
        row.Outcome.Should().Be(ItemOutcome.Done, row.Error?.Message);
        row.Warnings.Should().Contain(w =>
            w.StartsWith(BulkTrimEngine.ExactFallbackPrefix) && w.Contains(SmartCutArgsBuilder.NonZeroStartTimeReason));
        File.Exists(dest).Should().BeTrue();
    }

    // ---- T-280: an end-only Exact cut of a burst-style MP4 keeps exactly its frames and its sound ------------------------------------
    //
    // The repro, written first and run on the shipped code (VSJ_REQUIRE_FFMPEG=1): on the burst file (bursts of 30 frames at 0, 10 and
    // 20 s, -g 30, three B-frames) the concat end trim from the keyframe at 10.0 s to 11.5 s wrote 32 frames (2 of the next burst), the
    // picture 9.07 s after the sound, 10.6 s of sound (456 AAC packets) and a 19.1 s container; to 10.5 s it wrote 2 of the 15 frames.
    // The oracle is EndTrimOracle (the ticket's Design, rules 1 to 4).

    private async Task<(SmartCutResult Result, string Dest)> CutAsync(string src, double k, double e, MediaProbe? probe = null, string? name = null)
    {
        var dest = Path.Combine(_dir, "t280", name ?? string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileNameWithoutExtension(src)}-{k}-{e}{Path.GetExtension(src)}"));
        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), probe ?? Probe()).CutAsync(src, S(k), S(e), dest);
        return (result, dest);
    }

    // serves-spec: SPEC-001#I71 / I75 - the oracle on the burst file and its .mov remux, an end in the idle stretch after a burst (11.5 s),
    // inside the burst (10.5 s: the 15 frames before E and the 2 references past it), one frame interval after the burst (11.0 s), late
    // in the idle stretch (11.9 s, 19.9 s), across two GOPs (0 -> 11.5 s: both bursts, nothing of the third; g50 4.0 -> 9.1 s), and on
    // constant-frame-rate B-frame files (the 1 s GOP file 4.0 -> 4.1167 / 4.3 / 4.5 s, whose frames the concat already had right but
    // whose sound it began 2 frames before the picture; its last GOP, 9.0 -> 9.95 s, where the file ends before any stop).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("burst300", 10.0, 11.5, 30)]
    [InlineData("burst300mov", 10.0, 11.5, 30)]
    [InlineData("burst300", 10.0, 10.5, 17)]
    [InlineData("burst300", 10.0, 11.0, 30)]
    [InlineData("burst300", 10.0, 11.9, 30)]
    [InlineData("burst300", 10.0, 19.9, 30)]
    [InlineData("burst300mov", 10.0, 10.5, 17)]
    [InlineData("burst300mov", 10.0, 11.0, 30)]
    [InlineData("burst300mov", 10.0, 11.9, 30)]
    [InlineData("burst300mov", 10.0, 19.9, 30)]
    [InlineData("burst300", 0.0, 11.5, 60)]
    [InlineData("g50", 4.0, 9.1, 130)]
    [InlineData("bframes", 4.0, 4.1167, 6)]
    [InlineData("bframes", 4.0, 4.3, 11)]
    [InlineData("bframes", 4.0, 4.5, 17)]
    [InlineData("bframes", 9.0, 9.95, 30)]
    [InlineData("burst300vo", 10.0, 11.5, 30)]
    [InlineData("burst1", 10.0, 10.5, 1)]
    // T-280 review round 1: a 100 ns video timescale (Windows Media Foundation's), at the keyframes whose microsecond times round up.
    [InlineData("ts1e7", 2.066667, 2.497, 15)]
    [InlineData("ts1e7", 5.166667, 5.597, 15)]
    [InlineData("ts1e7vo", 2.066667, 2.497, 15)]
    [InlineData("ts1e7vo", 5.166667, 5.597, 15)]
    // T-280 review round 2: a 90 kHz cut whose sound ends 23.3 ms past E - K counted from the seek point, inside the lead's allowance.
    [InlineData("ts90k", 1.033333, 1.463, 15)]
    public async Task AnEndTrim_OfAnMp4OrQuickTimeSource_MeetsTheOracle(string shape, double k, double e, int frames)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var source = await EndTrimOracle.ReadSourceAsync(src, _dir);

        var (result, dest) = await CutAsync(src, k, e);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        result.Strategy.Should().Be(SmartCutStrategy.PureCopy);
        result.EffectiveStart.Should().Be(S(k));
        var verdict = await EndTrimOracle.CheckAsync(source, dest, k, e, _dir, _output.WriteLine);
        verdict.Passes.Should().BeTrue(verdict.Describe());
        verdict.Frames.Should().Be(frames);
        if (shape == "bframes" && k == 4.0)
        {
            // The ticket's table for the constant-frame-rate rows: the length at most E - K plus 3 frame intervals (0.567 s for 0.5 s).
            (await EndTrimOracle.ReadOutputAsync(dest, _dir)).FormatDuration.Should().BeLessThanOrEqualTo(e - k + (3 * source.FrameInterval) + 0.001);
        }
    }

    // serves-spec: SPEC-001#I71 / I75 - the same cut as the Bulk Cut row runs it (BulkTrimEngine with the real engines): Done, no
    // warning, and the oracle.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task ABurstEndTrim_ThroughTheBulkRow_IsDone_WithNoWarning_AndMeetsTheOracle()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("burst300");
        var source = await EndTrimOracle.ReadSourceAsync(src, _dir);

        var (row, dest) = await RunExactRowAsync(src, 10.0, 11.5, "burst_trimmed.mp4");

        row.Outcome.Should().Be(ItemOutcome.Done, row.Error?.Message);
        row.Warnings.Should().BeEmpty("the cut is exact, so there is nothing to warn about");
        var verdict = await EndTrimOracle.CheckAsync(source, dest, 10.0, 11.5, _dir, _output.WriteLine);
        verdict.Passes.Should().BeTrue(verdict.Describe());
        verdict.Frames.Should().Be(30);
    }

    /// <summary>
    /// Detail 1's sweep of the end over the burst file's GOP at 10.0 s and its idle stretch: every video packet's decoding time in
    /// (10.0, 20.0) s, 1 ms either side of it, and every 0.1 s from 10.1 to 19.9 s; an end within 10 ms of a keyframe is not an end
    /// trim (I71) and is left out.
    /// </summary>
    private static IReadOnlyList<double> SweepEnds(EndTrimOracle.Source source)
    {
        var ends = new SortedSet<double>();
        foreach (var p in source.VideoPackets.Where(p => p.Dts > 10.0 && p.Dts < 20.0))
        {
            ends.Add(Math.Round(p.Dts - 0.001, 6));
            ends.Add(Math.Round(p.Dts + 0.001, 6));
        }

        for (var i = 1; i <= 99; i++)
        {
            ends.Add(Math.Round(10.0 + (i / 10d), 6));
        }

        return ends.Where(e => e > 10.011 && e < 19.989).ToList();
    }

    // serves-spec: SPEC-001#I71 / I75 - Detail 1's sweep: the end trim from the keyframe at 10.0 s meets the oracle at every swept end.
    // The shipped code's frame counts at each end are written to the output (the Build log quotes them).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task TheBurstSweep_EveryEndInTheBurstAndItsIdleStretch_MeetsTheOracle()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("burst300");
        var source = await EndTrimOracle.ReadSourceAsync(src, _dir);
        var ends = SweepEnds(source);
        ends.Count.Should().BeGreaterThan(140, "precondition: the sweep's ends");
        var probe = Probe();
        var gate = new SemaphoreSlim(4);

        var verdicts = await Task.WhenAll(ends.Select(async e =>
        {
            await gate.WaitAsync();
            try
            {
                var (result, dest) = await CutAsync(src, 10.0, e, probe, string.Create(CultureInfo.InvariantCulture, $"sweep-{e:0.000}.mp4"));
                if (result.FellBack)
                {
                    return (e, (EndTrimOracle.Verdict?)null, result.FallbackReason);
                }

                return (e, await EndTrimOracle.CheckAsync(source, dest, 10.0, e, _dir), (string?)null);
            }
            finally
            {
                gate.Release();
            }
        }));

        var failing = new List<string>();
        foreach (var (e, verdict, fellBack) in verdicts)
        {
            var line = verdict is null ? $"E {e:0.000}: fell back ({fellBack})" : $"E {e:0.000}: {verdict.Frames} frames, {(verdict.Passes ? "meets" : "FAILS")} - {verdict.Describe()}";
            _output.WriteLine(line);
            if (verdict is null || !verdict.Passes)
            {
                failing.Add(line);
            }
        }

        var histogram = verdicts.Where(v => v.Item2 is not null).GroupBy(v => v.Item2!.Frames).OrderBy(g => g.Key)
            .Select(g => $"{g.Key} frames x{g.Count()}");
        _output.WriteLine($"{ends.Count} ends: {failing.Count} fail the oracle; frame counts: {string.Join(", ", histogram)}");
        failing.Should().BeEmpty($"every one of the {ends.Count} swept ends meets the oracle");
    }

    // serves-spec: SPEC-001#I75 / SPEC-002 - two such parts joined by the app's Join start picture and sound together and last the sum.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task TwoBurstEndTrims_JoinedByTheApp_StartTogether_AndLastTheSum()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("burst300");
        var source = await EndTrimOracle.ReadSourceAsync(src, _dir);
        var (first, a) = await CutAsync(src, 10.0, 11.5, name: "part-a.mp4");
        var (second, b) = await CutAsync(src, 10.0, 11.5, name: "part-b.mp4");
        first.FellBack.Should().BeFalse(first.FallbackReason);
        second.FellBack.Should().BeFalse(second.FallbackReason);
        var joined = Path.Combine(_dir, "t280", "joined.mp4");

        var join = await new JoinEngine(new FfmpegRunner(Locator()), Probe(), new ErrorLogWriter(Path.Combine(_dir, "logs")))
            .JoinAsync(new JoinRequest(new[] { a, b }, joined));

        join.Success.Should().BeTrue(join.FullStdErr);
        var parts = (await EndTrimOracle.ReadOutputAsync(a, _dir)).FormatDuration + (await EndTrimOracle.ReadOutputAsync(b, _dir)).FormatDuration;
        var o = await EndTrimOracle.ReadOutputAsync(joined, _dir);
        _output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"joined: {o.Frames.Count} frames, picture from {o.Video?.Start:0.000} s, sound from {o.Audio?.Start:0.000} s, {o.FormatDuration:0.000} s for parts of {parts:0.000} s"));
        o.Frames.Should().HaveCount(60);
        o.Video!.Start.Should().BeApproximately(0, source.AudioFrame, "the picture starts at 0");
        o.Audio!.Start.Should().BeApproximately(0, source.AudioFrame, "the sound starts with it");
        o.FormatDuration.Should().BeApproximately(parts, 2 * source.AudioFrame, "the join lasts the sum of its parts, within an audio frame each");
    }

    // serves-spec: SPEC-001#I71 / I75 - a cut of more than 16,384 video packets: the probe reads K's first packet and one GOP from the last
    // keyframe before E, whatever the cut's length, and the cut meets the oracle with the frames of today's concat less the GOP at E.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task ALongEndTrim_ReadsOneGop_AndMeetsTheOracle_WithTheReferencesFrames()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("long600");
        var source = await EndTrimOracle.ReadSourceAsync(src, _dir);
        source.VideoPackets.Count.Should().BeGreaterThan(16_384, "precondition: more video packets than the probe's cap");
        var ffprobe = new ArgsRecordingFfprobeRunner(new FfprobeRunner(Locator()));
        var probe = new MediaProbe(ffprobe);
        var dest = Path.Combine(_dir, "t280", "long.mp4");
        var runner = new SmartCutJointTiming.RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));

        var result = await new SmartCutEngine(runner, probe).CutAsync(src, S(1.0), S(590.5), dest);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        runner.ConcatLists.Should().BeEmpty("the seek, not the concat: the probe answered");
        var reads = ffprobe.Runs.Where(r => r.Contains("-read_intervals")).Select(r => r[r.ToList().IndexOf("-read_intervals") + 1]).ToList();
        reads.ForEach(read => _output.WriteLine("ffprobe read: -read_intervals " + read));
        reads.Should().Contain("1%+#1", "where a seek to the keyframe lands, and its decoding time");
        var gopRead = reads.Should().ContainSingle(read => read.StartsWith("590%+#", StringComparison.Ordinal),
            "one GOP from the last keyframe before the end (590 s), not 17,700 packets from 1 s").Subject;
        int.Parse(gopRead[(gopRead.IndexOf('#') + 1)..], CultureInfo.InvariantCulture).Should().BeLessThan(100, "about one GOP of packets");
        reads.Should().NotContain(read => read.StartsWith("1%+#", StringComparison.Ordinal) && read != "1%+#1", "no read from the cut's keyframe");

        var verdict = await EndTrimOracle.CheckAsync(source, dest, 1.0, 590.5, _dir, _output.WriteLine);
        verdict.Passes.Should().BeTrue(verdict.Describe());

        var reference = Path.Combine(_dir, "t280", "long-reference.mp4");
        await ConcatReferenceAsync(src, S(1.0), S(590.5), reference);
        var referenceFrames = await LosslessBoundary.FramesAsync(reference, _dir);
        (await LosslessBoundary.FramesAsync(dest, _dir)).Select(f => f.Hash).Should().Equal(
            EndTrimOracle.LessGopsAtOrAfter(source, referenceFrames, 590.5), "the frames of today's concat, less any GOP that starts at or after E");
    }

    // serves-spec: SPEC-004 / SPEC-001#I75 - the bound on the real files: the burst cut's latch is 9.983 s (midway between the burst's last
    // packet decoded at 10.900 s and the next burst's keyframe decoded at 10.933 s, counted from the keyframe's 0.933 s); the last GOP of the
    // 10 s file, 9.0 -> 9.95 s, has no stop before the file ends.
    [Trait("serves-spec", "SPEC-004")]
    [SkippableFact]
    public async Task TheBound_OnTheRealFiles_IsTheLatchOfTheBurstCut_AndNoneForTheLastGop()
    {
        RequireBinaries();
        var probe = Probe();

        var burst = await probe.GetEndTrimBoundAsync(await _fx.GetAsync("burst300"), S(10), S(10), S(11.5));
        var lastGop = await probe.GetEndTrimBoundAsync(await _fx.GetAsync("bframes"), S(9), S(9), S(9.95));

        _output.WriteLine($"burst DropFrom {burst?.DropFrom?.TotalSeconds:0.000000} s; last GOP {(lastGop is null ? "no answer" : lastGop.DropFrom?.ToString() ?? "no DropFrom")}");
        burst.Should().NotBeNull();
        burst!.DropFrom!.Value.TotalSeconds.Should().BeApproximately(9.983, 0.001);
        lastGop.Should().Be(new EndTrimBound(null));
    }

    // serves-spec: SPEC-001#I75 - an open-GOP MP4 (x264 open-gop=1), the end in the last frames of the GOP from 4 s: the GOP that starts at
    // 6 s is never held, not even its leading pictures shown before the end (they need its keyframe), so the cut ends at the frames of
    // [4, E) in the GOPs before it; the keyframe at 4 s's own leading pictures (shown before 4 s, decoded after it) stay stored behind the
    // edit list (read with -ignore_editlist 1), as many as in today's concat.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnOpenGopEndTrim_HoldsNothingOfTheNextGop_AndKeepsItsKeyframesLeadingPicturesStoredAsToday()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("opengop");
        var source = await EndTrimOracle.ReadSourceAsync(src, _dir);
        var leading = source.Frames.Count(f => f.Seconds < 6.0 && source.GopOf(f.Seconds) >= 6.0 - 1e-6);
        leading.Should().BeGreaterThan(0, "precondition: the keyframe at 6 s has leading pictures shown before it");

        var (result, dest) = await CutAsync(src, 4.0, 5.95);
        var reference = Path.Combine(_dir, "t280", "opengop-reference.mp4");
        await ConcatReferenceAsync(src, S(4.0), S(5.95), reference);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        var verdict = await EndTrimOracle.CheckAsync(source, dest, 4.0, 5.95, _dir, _output.WriteLine);
        verdict.Passes.Should().BeTrue(verdict.Describe());
        var referenceFrames = await LosslessBoundary.FramesAsync(reference, _dir);
        (await LosslessBoundary.FramesAsync(dest, _dir)).Select(f => f.Hash).Should().Equal(
            EndTrimOracle.LessGopsAtOrAfter(source, referenceFrames, 5.95), "today's frames less the GOP at 6 s, its leading pictures included");

        async Task<int> StoredLeadingAsync(string path)
        {
            var packets = await SmartCutJointTiming.PacketsAsync(path, "v:0");
            return packets.Skip(1).TakeWhile(p => p.Pts < packets[0].Pts).Count();
        }

        var mine = await StoredLeadingAsync(dest);
        _output.WriteLine($"open GOP: {leading} leading pictures of the 6 s keyframe shown before it; the 4 s keyframe's own stored behind the edit list: {mine} (today {await StoredLeadingAsync(reference)})");
        mine.Should().BeGreaterThan(0, "the keyframe's own leading pictures stay stored");
        mine.Should().Be(await StoredLeadingAsync(reference), "as many as today's concat stores");
    }

    /// <summary>
    /// The media time of the first edit of <paramref name="track"/>'s edit list that is not an empty edit, as ffmpeg's MP4 demuxer reads it
    /// (<c>-v trace</c>: <c>track[N].edit_count = C</c>, then C lines <c>duration=… time=… rate=…</c>, an empty edit being <c>time=-1</c>);
    /// null when the track has no edit list.
    /// </summary>
    private static long? FirstMediaTime(IReadOnlyList<string> trace, int track)
    {
        var marker = $"track[{track}].edit_count = ";
        for (var i = 0; i < trace.Count; i++)
        {
            var at = trace[i].IndexOf(marker, StringComparison.Ordinal);
            if (at < 0)
            {
                continue;
            }

            var count = int.Parse(trace[i][(at + marker.Length)..].Trim(), CultureInfo.InvariantCulture);
            foreach (var line in trace.Skip(i + 1).Where(l => l.Contains(" time=", StringComparison.Ordinal)).Take(count))
            {
                var m = System.Text.RegularExpressions.Regex.Match(line, @" time=(-?\d+) ");
                if (m.Success && long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) is var time && time >= 0)
                {
                    return time;
                }
            }

            return null;
        }

        return null;
    }

    // serves-spec: SPEC-001#I75 - T-280 review round 2 (L1): the seek's lead leaves a part whose edit list names its keyframe on each common
    // video timescale - 600, 15360 (ffmpeg's x264 default at 30 fps), 90 kHz and 10 MHz: the video track's first non-empty edit starts at
    // the keyframe's composition time (the first sample's, read with -ignore_editlist 1), and ffmpeg opens and decodes the part with no
    // "Missing key frame" / "Cannot find an index entry" line. A 1 ms lead (review round 1) is 15.36 ticks at 15360, which the muxer
    // rounded to no empty edit and a media time 15 ticks before the keyframe, so every later open of the part (the app's own Join and
    // Split included) warned; the 2 ms lead leaves the muxer a whole millisecond to write as an empty edit.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("ts600")]
    [InlineData("ts15360")]
    [InlineData("ts90k")]
    [InlineData("ts1e7")]
    public async Task AnEndTrimPart_OnEachCommonTimescale_HasAnEditListThatNamesItsKeyframe_AndOpensWithoutAWarning(string shape)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var source = await EndTrimOracle.ReadSourceAsync(src, _dir);
        var runner = new SmartCutJointTiming.RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));
        var dest = Path.Combine(_dir, "t280", shape + "-edit.mp4");

        var result = await new SmartCutEngine(runner, Probe()).CutAsync(src, S(2.066667), S(2.497), dest);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        runner.ConcatLists.Should().BeEmpty("the seek route");
        var ffmpeg = new FfmpegRunner(Locator());
        var decode = await ffmpeg.RunAsync(FfmpegArgs.ForFfmpeg().Raw("-v", "warning").Input(dest).Raw("-f", "null").Output("-"));
        decode.ExitCode.Should().Be(0, decode.StdErrText);
        var warnings = decode.StdErrTail
            .Where(l => l.Contains("Missing key frame", StringComparison.Ordinal) || l.Contains("Cannot find an index entry", StringComparison.Ordinal))
            .ToList();
        var trace = await ffmpeg.RunAsync(FfmpegArgs.ForFfmpeg().Raw("-v", "trace").Input(dest)
            .Raw("-map", "0:v:0", "-frames:v", "1", "-f", "null").Output("-"));
        var mediaTime = FirstMediaTime(trace.StdErrTail, track: 0);
        using var stored = System.Text.Json.JsonDocument.Parse(await new FfprobeRunner(Locator()).RunJsonAsync(FfmpegArgs.ForFfprobe()
            .Raw("-v", "error", "-ignore_editlist", "1", "-select_streams", "v:0", "-show_entries", "packet=pts:stream=index,time_base",
                "-print_format", "json").Input(dest)));
        stored.RootElement.GetProperty("streams")[0].GetProperty("index").GetInt32().Should().Be(0, "precondition: the video is track 0");
        var keyframeCts = stored.RootElement.GetProperty("packets")[0].GetProperty("pts").GetInt64();
        var timeBase = stored.RootElement.GetProperty("streams")[0].GetProperty("time_base").GetString();
        _output.WriteLine($"{shape} (time base {timeBase}): -ss {runner.Commands.Single()[runner.Commands.Single().ToList().IndexOf("-ss") + 1]}, " +
            $"first edit media time {mediaTime}, keyframe composition time {keyframeCts}; warnings: {(warnings.Count == 0 ? "none" : string.Join(" | ", warnings))}");

        warnings.Should().BeEmpty("ffmpeg opens the part with no edit-list warning");
        mediaTime.Should().Be(keyframeCts, "the part's first edit starts at its keyframe");
        var verdict = await EndTrimOracle.CheckAsync(source, dest, 2.066667, 2.497, _dir, _output.WriteLine);
        verdict.Passes.Should().BeTrue(verdict.Describe());
    }

    /// <summary>Today's end trim, built from the unchanged code: the list of <see cref="SmartCutArgsBuilder.RenderEndTrimList"/> read by <see cref="SmartCutArgsBuilder.EndTrimConcat"/>.</summary>
    private async Task ConcatReferenceAsync(string src, TimeSpan inpoint, TimeSpan end, string dest)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        var list = dest + ".txt";
        await File.WriteAllTextAsync(list, SmartCutArgsBuilder.RenderEndTrimList(src, inpoint, null));
        var run = await new FfmpegRunner(Locator()).RunAsync(SmartCutArgsBuilder.EndTrimConcat(list, end - inpoint, dest));
        run.ExitCode.Should().Be(0, run.StdErrText);
    }

    // serves-spec: SPEC-001#I71 / I75 - T-352: the Matroska burst source. Its end trim holds the burst's own frames and nothing of
    // the next one, whose first packets passed -t by the decoding times ffmpeg invents for Matroska (a 1 s cut read 10 s long).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(10.5, 15)]
    [InlineData(11.5, 30)]
    [InlineData(19.9, 30)]
    public async Task AnEndTrim_OfAMatroskaBurstSource_HoldsNothingOfTheNextBurst(double end, int inRange)
    {
        RequireBinaries();
        var src = await _fx.GetAsync("burst300mkv");
        var probe = Probe();
        var k = (await probe.GetKeyframesAsync(src)).First(t => t > S(9.9));
        var dest = Path.Combine(_dir, "t352", $"burst-{end}.mkv");

        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), probe).CutAsync(src, k, S(end), dest);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        var frames = (await probe.GetVideoFrameTimesAsync(dest, TimeSpan.Zero, S(30)))!;
        frames.Count.Should().BeInRange(inRange, inRange + 2, "the burst's frames of the range, and at most has_b_frames past it (T-220)");
        frames[^1].Should().BeLessThan(S(2), "nothing of the burst at 20 s");
        var wanted = await SmartCutJointTiming.SourceAudioHashesAsync(src, 0, k.TotalSeconds, end);
        (await SmartCutJointTiming.AudioPacketHashesAsync(dest, 0)).Select(p => p.Hash).Should().Equal(wanted, "the sound is the source's own packets of the range");
        (await SmartCutJointIntegrity.DecodeAsync(dest)).Lines.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I68 - T-352: the same for a Matroska burst source's kept middle, whose joint is a concat: its end is
    // in the idle stretch, so nothing of the next burst is there.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AKeptMiddle_OfAMatroskaBurstSource_HoldsNothingOfTheNextBurst()
    {
        RequireBinaries();
        var src = await _fx.GetAsync("burst300mkv");
        var probe = Probe();
        var dest = Path.Combine(_dir, "t352", "middle.mkv");

        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), probe).CutAsync(src, S(0.3), S(19.9), dest);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        var frames = (await probe.GetVideoFrameTimesAsync(dest, TimeSpan.Zero, S(30)))!;
        frames[^1].Should().BeLessThan(S(12), "the last picture is the second burst's, about 10.6 s into the cut");
        (await SmartCutJointIntegrity.DecodeAsync(dest)).Lines.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I68 - T-357: the kept middle of an MP4 or QuickTime burst source. The joint's end is the output's -t, a
    // decoding time, and the next burst's keyframe decodes before the end, so its first packets were copied. Start 0.3, End 19.9 holds
    // the 51 source frames of the range (21 of the first burst, 30 of the second) and nothing of the third.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("burst300", 19.9)]
    [InlineData("burst300mov", 19.9)]
    [InlineData("burst300vo", 19.9)]
    [InlineData("burst300", 20.0)]
    public async Task AKeptMiddle_OfAnMp4OrQuickTimeBurstSource_HoldsNothingOfTheNextBurst(string shape, double end)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var probe = Probe();
        var dest = Path.Combine(_dir, "t357", $"middle-{end}{Path.GetExtension(src)}");

        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), probe).CutAsync(src, S(0.3), S(end), dest);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        var frames = (await probe.GetVideoFrameTimesAsync(dest, TimeSpan.Zero, S(30)))!;
        frames.Should().HaveCount(51, "the source's frames of [0.3, End) and no frame of the burst at 20 s");
        frames[^1].Should().BeLessThan(S(12), "the last picture is the second burst's, about 10.6 s into the cut");
        if (shape != "burst300vo")
        {
            var wanted = await SmartCutJointTiming.SourceAudioHashesAsync(src, 0, 0.3, end);
            (await SmartCutJointTiming.AudioPacketHashesAsync(dest, 0)).Select(p => p.Hash).Should().Equal(wanted, "the sound is the source's own packets of the range");
        }

        (await SmartCutJointIntegrity.DecodeAsync(dest)).Lines.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I68 - T-357: on a constant-frame-rate B-frame file an end on a keyframe, or a frame before one, holds no
    // picture of the GOP that starts there; one kept picture for each source frame of the range.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("bframes", 4.9667, 141)]
    [InlineData("bframes", 5.0, 141)]
    [InlineData("g50", 6.0, 140)]
    public async Task AKeptMiddle_EndingAtAKeyframe_HoldsNothingOfTheGopThatStartsThere(string shape, double end, int expected)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var probe = Probe();
        var start = shape == "g50" ? 0.4 : 0.3;
        var dest = Path.Combine(_dir, "t357", $"cfr-{shape}-{end}.mp4");

        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), probe).CutAsync(src, S(start), S(end), dest);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        var frames = (await probe.GetVideoFrameTimesAsync(dest, TimeSpan.Zero, S(30)))!;
        frames.Should().HaveCount(expected);
        (await SmartCutJointIntegrity.DecodeAsync(dest)).Lines.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I68 - T-357, its review: a variable-frame-rate file with a picture 1 ms before the keyframe the cut ends
    // on. That picture is inside the range, and others refer to it, so the joint's drop must not take it.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AKeptMiddle_KeepsThePictureShownOneMillisecondBeforeTheNextKeyframe()
    {
        RequireBinaries();
        var src = Path.Combine(_dir, "near-idr.mp4");
        var made = await new FfmpegRunner(Locator()).RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc2=size=320x240:rate=30:duration=8")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:duration=8")
            .Raw("-vf", "settb=1/90000,setpts='if(eq(N,119),3.999/TB,N/30/TB)'", "-fps_mode", "passthrough", "-enc_time_base", "1/90000")
            .Raw("-c:v", "libx264", "-pix_fmt", "yuv420p", "-force_key_frames", "expr:eq(mod(n,60),0)", "-g", "60", "-keyint_min", "60")
            .Raw("-sc_threshold", "0", "-bf", "3", "-x264-params", "b-adapt=0", "-video_track_timescale", "90000", "-c:a", "aac")
            .Output(src));
        made.ExitCode.Should().Be(0, made.StdErrText);
        var probe = Probe();
        var dest = Path.Combine(_dir, "t357", "near-idr.mp4");

        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), probe).CutAsync(src, S(0.3), S(4.0), dest);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        var frames = (await probe.GetVideoFrameTimesAsync(dest, TimeSpan.Zero, S(30)))!;
        frames.Should().HaveCount(111, "the source's pictures 9 to 119, the last of them 1 ms before the keyframe at 4 s");
        frames[^1].TotalSeconds.Should().BeApproximately(3.699, 0.0005);
        (await SmartCutJointIntegrity.DecodeAsync(dest)).Lines.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I71 - a burst source the encoder gate refuses (MPEG-TS) never reaches the end trim: FellBack with
    // the gate's reason, the end snapped, zero runs (unchanged by T-280). The Matroska one is cut since T-352.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("burst300ts")]
    public async Task ABurstSourceTheGateRefuses_FallsBack_WithNoRun(string shape)
    {
        RequireBinaries();
        var src = await _fx.GetAsync(shape);
        var keyframes = await Probe().GetKeyframesAsync(src);
        var k = keyframes.First(t => t > S(9.9));
        var runner = new SmartCutJointTiming.RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));

        var result = await new SmartCutEngine(runner, Probe()).CutAsync(src, k, k + S(1.5), Path.Combine(_dir, "t280", "refused" + Path.GetExtension(src)));

        result.FellBack.Should().BeTrue();
        result.FallbackReason.Should().Be(SmartCutArgsBuilder.NonZeroStartTimeReason);
        result.EndSnapped.Should().BeTrue();
        runner.Commands.Should().BeEmpty();
    }
}
