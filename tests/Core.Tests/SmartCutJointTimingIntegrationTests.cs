using System.Globalization;
using FluentAssertions;
using FluentAssertions.Execution;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;
using static VideoSplitJoiner.Core.Tests.SmartCutJointTiming;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-190 (G-059, SPEC-001 I68) — an H.264 Exact cut keeps its joint in time, on real media through the real ffmpeg.
///
/// <para><b>The defect.</b> The shipped engine copied the kept part into a tail file with <c>-ss HeadEnd</c> before
/// <c>-i</c> and <c>-avoid_negative_ts make_zero</c>; with B-frames that gave the tail a video <c>start_time</c> of about
/// 0.075-0.080 s against audio at 0, and the concat demuxer kept that internal offset, so the first kept frame sat two to
/// three frames after the head ended. The same shape wrote the kept bytes twice, and a source whose timestamps do not
/// start at zero (MPEG-TS) made the head and the kept part overlap by <c>start_time</c>.</para>
///
/// <para><b>The fix under test.</b> Two ffmpeg runs for a head re-encode — the head, then a concat of
/// <c>[head, the source itself from the boundary keyframe]</c> — and a stated fall back for a source whose format
/// <c>start_time</c> is not zero. Every case below fails on the shipped engine (the repro) and passes on the fixed one.</para>
///
/// <para><b>The effective start.</b> An Exact cut starts at the first source video frame at or after the requested Start
/// (SPEC-001 I43): the engine moves its Start up to that frame before it plans and builds the head, so the head's frame grid
/// and the copied part's grid coincide. Before that (T-190's second pass) only a Start ON the 30 fps frame grid joined
/// exactly; a Start between two frames left the head's frames on the encoder's grid counted from Start, up to one frame off
/// the copied part's: the joint 33 ms early with a null-muxer line, or one repeated frame. "Presented at
/// <c>HeadEnd − Start</c>" below means the EFFECTIVE start, which these tests find from the source's own packets, not from
/// the engine.</para>
/// </summary>
public sealed class SmartCutJointTimingIntegrationTests : IDisposable
{
    private const string StartTimeReason =
        "frame-exact cutting is not supported yet for .ts, .m2ts and .mts files or other files whose timestamps do not start at zero";

    private const string NameMismatchReason = "frame-exact cutting is not supported for a file whose name and contents are different types";

    private const string SeekIndexReason = "frame-exact cutting is not supported for a file whose seek index does not match its video";

    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public SmartCutJointTimingIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t190-" + Guid.NewGuid().ToString("N"));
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

    /// <summary>One Exact cut through the real engine, with the real runner recorded.</summary>
    private sealed record CutRun(
        SmartCutResult Result, SmartCutPlan Plan, string Source, string Dest, RecordingRealRunner Runner, double Start, double? End,
        double EffectiveStart);

    private async Task<CutRun> CutAsync(string source, double start, double? end, string destName)
    {
        var runner = new RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept-" + Guid.NewGuid().ToString("N")));
        var probe = Probe();
        var keyframes = await probe.GetKeyframesAsync(source);

        // The effective start, from the source's own packets: the first video frame at or after the requested Start.
        var effective = await FirstFrameAtOrAfterAsync(source, start);
        var plan = SmartCutPlanner.Plan(S(effective), end is { } e ? S(e) : null, keyframes);
        var dest = Path.Combine(_dir, destName);
        var result = await new SmartCutEngine(runner, probe).CutAsync(source, S(start), end is { } e2 ? S(e2) : null, dest);
        return new CutRun(result, plan, source, dest, runner, start, end, effective);
    }

    /// <summary>Every joint criterion of T-190 on one Exact result, reported together so a failure shows all of them.</summary>
    private async Task AssertJointAsync(CutRun cut, string label)
    {
        cut.Result.FellBack.Should().BeFalse($"the source is exact-cuttable (reason: {cut.Result.FallbackReason})");
        cut.Plan.Strategy.Should().Be(SmartCutStrategy.HeadReencode, "precondition: the start is mid-GOP with a keyframe before the end");
        File.Exists(cut.Dest).Should().BeTrue();
        cut.Runner.HeadCopy.Should().NotBeNull("the recording wrapper copies the head out before the engine's sweep");

        var headEnd = cut.Plan.HeadEnd!.Value;
        var headFrames = await FrameCountAsync(cut.Runner.HeadCopy!);
        var m = await MeasureAsync(cut.Dest, cut.Source, S(cut.EffectiveStart), cut.End is { } e ? S(e) : null, headEnd, headFrames);
        var report = await SmartCutJointIntegrity.CheckAsync(
            cut.Dest, cut.Source, S(cut.EffectiveStart), headEnd, _dir, default, cut.End is { } e2 ? S(e2) : null,
            cut.End is null ? 0 : m.HasBFrames, headFrames);

        _output.WriteLine($"{label}: Start {cut.Start} s (effective {cut.EffectiveStart:0.######} s), HeadEnd {headEnd.TotalSeconds:0.######} s, End {(cut.End?.ToString(CultureInfo.InvariantCulture) ?? "end of file")}, head {headFrames} frames");
        _output.WriteLine("  timing: " + m.Describe());
        _output.WriteLine("  integrity: " + report.Describe());
        report.ErrorLines.ToList().ForEach(l => _output.WriteLine("    " + l));
        _output.WriteLine("  runs: " + cut.Runner.Commands.Count + "; temp dir after each: " + string.Join(" | ", cut.Runner.TempDirListings.Select(l => string.Join(",", l))));

        // The tolerances (T-190, third pass). The joint, the audio gap and a start-only video span are measured to the microsecond
        // (ffprobe prints six decimals) and every case below lands on 0.00 ms, so they are held to 1 ms, not to half a frame or an
        // AAC frame: a joint that is a fraction of a frame off, or an audio overlap of a few milliseconds, is a defect this test
        // must catch. What stays at the documented allowance is only what genuinely needs it: the audio-minus-video duration
        // (the output's audio is counted from its first packet at or after the final's first video frame, which drops the head's
        // AAC priming; what is left is the gap between the Start and the source's first audio packet after it, under one AAC frame
        // and measured up to 17 ms here), and the end overrun of a kept middle (has_b_frames frames, T-220).
        const double ExactTolerance = 0.001;
        var tol = 1e-4;
        using var scope = new AssertionScope(label);

        // The joint: the first frame from the joint on is presented HeadEnd − Start after the final's first video frame.
        m.JointRel.Should().BeApproximately(m.ExpectedJointRel, ExactTolerance,
            "the first kept frame is presented HeadEnd − Start after the final's first video frame, within 1 ms");

        // The head holds exactly the source's frames of [Start, HeadEnd): an extra (repeated) or a missing frame at the joint
        // moves every frame after it by one INDEX, which the by-index md5 check below cannot see.
        m.HeadFrames.Should().Be(m.ExpectedHeadFrames,
            "the head holds one frame per source frame of [effective Start, HeadEnd), neither a repeated nor a lost one");

        // Audio runs on across the joint.
        m.AudioNotIncreasing.Should().Be(0, "audio timestamps increase strictly across the joint");
        // Matroska counts time in whole milliseconds, so two packets that run on read as up to 1 ms apart or over (T-352).
        var gapTolerance = Path.GetExtension(cut.Dest) is ".mkv" or ".webm" ? ExactTolerance + 1e-6 : ExactTolerance;
        Math.Abs(m.AudioWorstGap).Should().BeLessThanOrEqualTo(gapTolerance, "no audio gap or overlap across the joint longer than 1 ms");

        // A full -v error decode prints no line, the null muxer's own included.
        m.DecodeLines.Should().Be(0, "a full decode of the final prints no line (the shipped engine printed non monotonically increasing dts lines)");
        report.AllErrorLines.Should().Be(0);
        report.Passes.Should().BeTrue("frames from the joint on are the source's own, in order: " + report.Describe());

        // The sound is the source's own packets of [Start, End), each once (T-331).
        await AssertSoundIsTheSourcesAsync(cut, track: 0);

        // Durations, against the source's own packets.
        var overrunAllowed = cut.End is null ? 0 : m.HasBFrames;
        m.OverrunFrames.Should().BeInRange(0, overrunAllowed, "the end overrun is the source's has_b_frames at most (T-220)");
        if (cut.End is null)
        {
            m.OutVideoSpan.Should().BeApproximately(m.RefVideoSpan, ExactTolerance, "the video is the source's [Start, End) long, within 1 ms");
            m.OutAv.Should().BeApproximately(m.RefAv, m.AacFrame + tol, "audio-minus-video equals the source's over [Start, End], within one AAC frame");
        }
        else
        {
            var want = m.TargetVideoSpan;
            m.OutVideoSpan.Should().BeInRange(want - m.FrameInterval - tol, want + (m.HasBFrames + 1) * m.FrameInterval + tol,
                "End − Start, plus the end overrun of up to has_b_frames frames");
            m.OutAv.Should().BeInRange(m.RefAv - m.HasBFrames * m.FrameInterval - m.AacFrame - tol, m.RefAv + m.AacFrame + tol,
                "audio-minus-video equals the source's within one AAC frame, lower by the overrun at most");
        }

        // Run shape: head, then one concat that reads the source itself; no tail file is ever written. A Matroska joint is then
        // checked (T-352): two short decodes, of the source and of the written file.
        if (cut.Runner.Commands.Any(c => c.Contains("libx265")))
        {
            // T-201: what the source's layers are, the head, the copied part, the join, and the check's three reads.
            cut.Runner.Commands.Should().HaveCount(7);
            cut.Runner.ConcatLists.Should().HaveCount(2, "the copied part's run and the join");
            return;
        }

        var matroska = Path.GetExtension(cut.Dest) is ".mkv" or ".webm";
        cut.Runner.Commands.Should().HaveCount(matroska ? 4 : 2, "a head re-encode is the head encode and one concat");
        cut.Runner.TempDirListings.SelectMany(l => l).Should().NotContain(n => n.StartsWith("tail.", StringComparison.Ordinal),
            "the kept part is read from the source by the concat, never copied into a tail first");
        cut.Runner.ConcatLists.Should().ContainSingle();
        var listLines = cut.Runner.ConcatLists[0].Split('\n', StringSplitOptions.RemoveEmptyEntries);
        listLines.Where(l => l.StartsWith("file ", StringComparison.Ordinal)).Skip(1).Should().ContainSingle()
            .Which.Should().Be("file " + JoinArgsBuilder.QuoteConcatPath(Path.GetFullPath(cut.Source)), "the second entry is the source");
    }

    /// <summary>Sound track <paramref name="track"/> of the final holds the source's own packets of the range, in order, once each.</summary>
    private static async Task AssertSoundIsTheSourcesAsync(CutRun cut, int track)
    {
        var want = await SourceAudioHashesAsync(cut.Source, track, cut.EffectiveStart, cut.End);
        var got = (await AudioPacketHashesAsync(cut.Dest, track)).Select(p => p.Hash).ToList();
        got.Count.Should().Be(want.Count, $"sound track {track} holds the source's packets of [Start, End), none twice and none lost");
        got.Should().Equal(want, $"sound track {track} is the source's own packets, not a re-encode");
    }

    // ---- T-331: sound tracks that differ, and AC-3 / E-AC-3 ---------------------------------------------------

    // serves-spec: SPEC-001#I68 — AC-3 and E-AC-3 (1536-sample frames, 32 ms) meet every joint criterion AAC meets. The re-encoded
    // head's sound plus the concat's pre-inpoint packets overlapped by a frame.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("ac3", null)]
    [InlineData("ac3", 9.3)]
    [InlineData("eac3", null)]
    [InlineData("eac3", 9.3)]
    public async Task AnExactCut_OfAc3OrEac3Sound_PassesEveryJointCriterion(string audio, double? end)
    {
        RequireBinaries();
        var src = await MakeCodecSourceAsync(_dir, audio + ".mp4", "-c:v libx264 -preset veryfast -bf 2", "yuv420p", audio);

        var cut = await CutAsync(src, 3.3, end, "exact.mp4");

        await AssertJointAsync(cut, audio);
    }

    // serves-spec: SPEC-001#I45 — sound tracks that differ in codec or layout keep their own, track by track. The head re-encoded
    // every track with the first track's settings and the final took the head's stream settings: AC-3 5.1 beside AAC stereo gave
    // hundreds of decoder errors on a result reported Done.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("ac3", 6, false, null)]
    [InlineData("ac3", 6, true, 9.3)]
    [InlineData("aac", 6, false, null)]
    [InlineData("libopus", 2, false, null)]
    [InlineData("ac3", 6, false, 3.9)]    // inside one GOP: a full re-encode, the head is the whole output
    public async Task AnExactCut_OfSoundTracksThatDiffer_KeepsEachTrackItsOwn(string second, int channels, bool audioFirst, double? end)
    {
        RequireBinaries();
        var tracks = new[] { new Track("aac", 2, 48000), new Track(second, channels, 48000) };
        var src = await MakeTracksSourceAsync(_dir, "tracks.mp4", tracks, audioFirst);

        var cut = await CutAsync(src, 3.3, end, "exact.mp4");

        cut.Result.FellBack.Should().BeFalse($"the source is exact-cuttable (reason: {cut.Result.FallbackReason})");
        using var scope = new AssertionScope($"aac + {second} {channels} ch, end {end}");
        var (_, lines) = await SmartCutJointIntegrity.DecodeAsync(cut.Dest);
        lines.Should().BeEmpty("a decode of every stream of the final prints no line");
        (await AudioShapesAsync(cut.Dest)).Should().Equal(await AudioShapesAsync(src), "each track keeps its codec, channels and rate");
        await AssertSoundIsTheSourcesAsync(cut, track: 0);
        await AssertSoundIsTheSourcesAsync(cut, track: 1);
    }

    // serves-spec: SPEC-001#I46 — the concat matches the head's streams to the source's by position, and the MP4 muxer leaves out
    // a sound track with no packet in the head's window. Ahead of the picture, that put the source's sound where the head's
    // picture was: a result reported Done with no video. Such a head (the track not begun, already ended, or a head shorter than
    // one sound frame) is a fall back, never that.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("aac", 6, 6, 3.3)]        // the first track begins at 6 s
    [InlineData("aac", 1.5, 0, 3.3)]      // the first track ended before the cut
    [InlineData("flac", 12, 0, 5.967)]    // a 33 ms head between two FLAC frames (96 ms each: 5.952 and 6.048 s)
    public async Task AnExactCut_WhoseHeadWouldLoseASoundTrackAheadOfThePicture_FallsBack(string first, double seconds, double delay, double start)
    {
        RequireBinaries();
        var tracks = new[] { new Track(first, 2, 48000, seconds, delay), new Track("aac", 2, 48000) };
        var src = await MakeTracksSourceAsync(_dir, "lost.mp4", tracks, audioFirst: true);

        var cut = await CutAsync(src, start, null, "exact.mp4");

        cut.Result.FellBack.Should().BeTrue("the head has no packet of the first sound track, which stands before the picture");
        cut.Result.FallbackReason.Should().Be(SmartCutEngine.SoundLayoutReason);
        File.Exists(cut.Dest).Should().BeFalse("nothing is written for a cut handed back to the lossless path");
    }

    // serves-spec: SPEC-001#I95 — a file type whose own muxer cannot hold one of the source's sound tracks (E-AC-3 in an .m4v)
    // is cut with one that can (T-346). It was handed back with a reason (T-331), and the lossless cut of it failed.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactCut_IntoAFileTypeWhoseOwnMuxerCannotHoldASoundTrack_KeepsBothTracks()
    {
        RequireBinaries();
        var tracks = new[] { new Track("aac", 2, 48000), new Track("eac3", 2, 48000) };
        var mp4 = await MakeTracksSourceAsync(_dir, "two.mp4", tracks);
        var src = Path.Combine(_dir, "two.m4v");
        var remux = await new FfmpegRunner(Locator()).RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error").Input(mp4).Raw("-map", "0", "-c", "copy", "-f", "mp4").Output(src));
        remux.ExitCode.Should().Be(0, "the fixture must be produced first: " + remux.StdErrText);

        var cut = await CutAsync(src, 3.3, null, "exact.m4v");

        cut.Result.FellBack.Should().BeFalse($"the .m4v is written by the MP4 muxer (reason: {cut.Result.FallbackReason})");
        (await AudioShapesAsync(cut.Dest)).Should().Equal(await AudioShapesAsync(src), "each track keeps its codec, channels and rate");
        await AssertSoundIsTheSourcesAsync(cut, track: 0);
        await AssertSoundIsTheSourcesAsync(cut, track: 1);
    }

    // ---- T-344: every sound codec whose copy is proven -------------------------------------------------------

    // serves-spec: SPEC-001#I45 / SPEC-001#I68 — no sound is encoded (T-331), so a source is not refused for a codec with no
    // encoder. Each codec is cut on every shape Exact has: a head joint, a kept middle, a range inside one GOP (the head is the
    // whole output) and an end trim from a keyframe. The sound is always the source's own packets of the range.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("aac", "mp4")]
    [InlineData("libmp3lame", "mp4")]
    [InlineData("libopus", "mp4")]
    [InlineData("libvorbis", "mp4")]
    [InlineData("ac3", "mp4")]
    [InlineData("eac3", "mp4")]
    [InlineData("flac", "mp4")]
    [InlineData("pcm_s16le", "mov")]
    [InlineData("alac", "mp4")]
    [InlineData("mp2", "mov")]
    [InlineData("dca", "mp4")]
    [InlineData("pcm_s16be", "mov")]
    [InlineData("pcm_s24le", "mov")]
    [InlineData("pcm_s24le", "mp4")]
    [InlineData("pcm_s24be", "mov")]
    [InlineData("pcm_s32le", "mov")]
    [InlineData("pcm_f32le", "mov")]
    [InlineData("pcm_u8", "mov")]
    [InlineData("pcm_mulaw", "mov")]
    [InlineData("pcm_alaw", "mov")]
    [InlineData("adpcm_ima_qt", "mov")]
    public async Task AnExactCut_OfAProvenSoundCodec_PassesOnEveryCutShape(string encoder, string ext)
    {
        RequireBinaries();
        var src = await MakeSoundSourceAsync(_dir, "s." + ext, encoder);

        await AssertJointAsync(await CutAsync(src, 3.3, null, "head." + ext), encoder);
        await AssertJointAsync(await CutAsync(src, 3.3, 9.3, "middle." + ext), encoder + " kept middle");
        await AssertNoJointCutAsync(await CutAsync(src, 3.3, 3.9, "gop." + ext), SmartCutStrategy.FullReencode, encoder + " inside one GOP");
        await AssertNoJointCutAsync(await CutAsync(src, 4, 7.3, "trim." + ext), SmartCutStrategy.PureCopy, encoder + " end trim");
    }

    /// <summary>
    /// A cut with no joint (a range inside one GOP, or an end trim): a silent full decode, the source's own sound packets of the
    /// range, and its frames. An end trim may hold up to the two B-frames past its end (T-220), and the sound packet that starts
    /// in the <see cref="SmartCutArgsBuilder.EndTrimSeekLead"/> before its keyframe (T-280).
    /// </summary>
    private async Task AssertNoJointCutAsync(CutRun cut, SmartCutStrategy strategy, string label)
    {
        cut.Result.FellBack.Should().BeFalse($"{label} is exact-cuttable (reason: {cut.Result.FallbackReason})");
        cut.Plan.Strategy.Should().Be(strategy, "precondition of " + label);
        using var scope = new AssertionScope(label);

        var (_, lines) = await SmartCutJointIntegrity.DecodeAsync(cut.Dest);
        lines.Should().BeEmpty("a full decode prints no line");
        var want = await SourceAudioHashesAsync(cut.Source, 0, cut.EffectiveStart, cut.End);
        var sound = (await AudioPacketHashesAsync(cut.Dest, 0)).Select(p => p.Hash).ToList();
        if (strategy == SmartCutStrategy.PureCopy && sound.Count != want.Count)
        {
            want = await SourceAudioHashesAsync(
                cut.Source, 0, cut.EffectiveStart - SmartCutArgsBuilder.EndTrimSeekLead.TotalSeconds, cut.End);
        }

        sound.Should().Equal(want, "the sound is the source's own packets of the range, each once");

        var probe = Probe();
        var end = cut.End!.Value;
        var frames = (await probe.GetVideoFrameTimesAsync(cut.Source, S(cut.EffectiveStart), S(end)))!.Count;
        var got = (await probe.GetVideoFrameTimesAsync(cut.Dest, TimeSpan.Zero, S(end - cut.EffectiveStart + 3)))!.Count;
        got.Should().BeInRange(frames, frames + (strategy == SmartCutStrategy.PureCopy ? 2 : 0), "the picture is the source's frames of the range");
    }

    // ---- The repro: B-frame H.264 + AAC, 2 s GOP and 10 s GOP, a start-only cut and a kept middle ------------------

    // serves-spec: SPEC-001#I68 / SPEC-001#I48 / SPEC-001#I44 — the joint lands on time, audio runs on, the decode is
    // silent, the kept part is the source's own packets, and the run is two ffmpeg invocations.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(60, 10.5, null)]   // 2 s GOP, start-only: HeadEnd 12 s (the shipped final prints decode lines here)
    [InlineData(60, 10.5, 20.0)]   // 2 s GOP, kept middle [10.5, 20)
    [InlineData(300, 12.5, null)]  // 10 s GOP, start-only: HeadEnd 20 s
    [InlineData(300, 12.5, 27.0)]  // 10 s GOP, kept middle [12.5, 27)
    public async Task AnH264ExactCut_KeepsItsJointInTime_AndReadsTheKeptPartFromTheSource(int gopFrames, double start, double? end)
    {
        RequireBinaries();
        var src = await MakeSourceAsync(_dir, $"g{gopFrames}.mp4", 30, gopFrames);

        var cut = await CutAsync(src, start, end, "exact.mp4");

        await AssertJointAsync(cut, $"GOP {gopFrames / 30} s, {(end is null ? "start-only" : "kept middle")}");
    }

    // ---- A Start BETWEEN two frames (the normal case in use) ---------------------------------------------------------

    // serves-spec: SPEC-001#I43 / SPEC-001#I68 — a Start that is not on the source's frame grid. The shipped engine placed the
    // head's frames on the encoder's 1/fps grid counted from Start: about half of these Starts showed the first kept frame
    // 33 ms early with one `non monotonically increasing dts` line, the other half ONE REPEATED FRAME (7.018: the head ended
    // with a re-encoded frame 240 and the copied keyframe 240 followed). The engine now starts at the first frame at or after
    // Start, so the grids coincide.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(7.0035)]
    [InlineData(7.0100)]
    [InlineData(7.0180)]
    [InlineData(7.0250)]
    [InlineData(7.0310)]
    public async Task AnExactCut_AtAStartBetweenTwoFrames_KeepsItsJointInTime(double start)
    {
        RequireBinaries();
        var src = await MakeSourceAsync(_dir, "g60.mp4", 30, 60);

        var cut = await CutAsync(src, start, null, "exact.mp4");

        await AssertJointAsync(cut, $"off-grid Start {start}");
    }

    // serves-spec: SPEC-001#I43 / SPEC-001#I68 — the same with an end (a kept middle), the repeated-frame Start included.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(7.0180, 15.5)]
    [InlineData(7.0310, 15.5)]
    public async Task AnExactCut_AtAStartBetweenTwoFrames_WithAnEnd_KeepsItsJointInTime(double start, double end)
    {
        RequireBinaries();
        var src = await MakeSourceAsync(_dir, "g60.mp4", 30, 60);

        var cut = await CutAsync(src, start, end, "exact.mp4");

        await AssertJointAsync(cut, $"off-grid Start {start}, End {end}");
    }

    // serves-spec: SPEC-001#I43 / SPEC-001#I68 — the app's own Join output (video starts 21 ms after its audio, frames at
    // 0.021029 + k/30) cut at the round Starts a user types: 3.3, 10.5, 25.5 and 33.3 s are all OFF that file's grid. The
    // shipped engine gave -33 ms and a decode line at each.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(3.3)]
    [InlineData(10.5)]
    [InlineData(25.5)]
    [InlineData(33.3)]
    public async Task AnExactCut_OnTheAppsOwnJoinOutput_AtARoundStart_KeepsItsJointInTime(double start)
    {
        RequireBinaries();
        var baseSrc = await MakeSourceAsync(_dir, "base.mp4", 30, 60);
        var late = await MakeLateVideoSourceAsync(_dir, "late.mp4", baseSrc);
        (await StreamStartAsync(late, "v:0")).Should().BeGreaterThan(0.015, "precondition: the video starts after the audio");

        var cut = await CutAsync(late, start, null, "exact.mp4");

        await AssertJointAsync(cut, $"Join output, Start {start}");
    }

    // ---- A picture that stops while the sound goes on -----------------------------------------------------------------

    // serves-spec: SPEC-001#I43 / SPEC-001#I46 - the snap moves the start up to the next frame, a frame or so, not across a gap in
    // the picture (T-190, third pass). A 20 s source with video only before 10.2 s and from 12.5 s and continuous audio: a Start
    // at 11.0 s used to become 12.5 s, the file started there and the 1.5 s of sound in between was silently dropped. Now the
    // engine falls back with a stated reason (zero ffmpeg runs, nothing written), and a Start inside the contiguous picture
    // still snaps to its frame.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactCut_WhoseNextVideoFrameIsAGapAway_FallsBack_InsteadOfDroppingTheAudioInBetween()
    {
        RequireBinaries();
        var src = await MakeGappedSourceAsync(_dir, "gap.mp4");
        var dest = Path.Combine(_dir, "exact.mp4");
        var runner = new RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));

        var result = await new SmartCutEngine(runner, Probe()).CutAsync(src, S(11.0), null, dest);

        _output.WriteLine($"fell back: {result.FellBack}; reason: {result.FallbackReason}; effective start: {result.EffectiveStart?.TotalSeconds:0.######}; runs: {runner.Commands.Count}");
        if (!result.FellBack)
        {
            var written = await Probe().ProbeAsync(dest);
            _output.WriteLine($"NOT refused: Done, output {((ProbeResult.ProbeSucceeded)written).Info.Duration.TotalSeconds:0.0} s for a request at 11.0 s of a 20 s source");
        }

        result.FellBack.Should().BeTrue("the next video frame is 1.5 s after the request");
        result.FallbackReason.Should().Be("the video has no frame within a few frames after the requested time");
        runner.Commands.Should().BeEmpty();
        File.Exists(dest).Should().BeFalse();

        var inside = await new SmartCutEngine(runner, Probe()).CutAsync(src, S(5.018), null, Path.Combine(_dir, "inside.mp4"));
        inside.FellBack.Should().BeFalse("a Start inside the contiguous picture still snaps, by a frame");
        inside.EffectiveStart!.Value.TotalSeconds.Should().BeApproximately(5.033333, 1e-6);
    }

    // ---- A container that lists no pts for some packets ----------------------------------------------------------------

    // serves-spec: SPEC-001#I43 / SPEC-004#I40 - an AVI with B-frames (about a third of its video packets report no pts, only a dts
    // on the 1/fps grid): the probe's frame question read pts alone and skipped the frame at 4.033333; it takes the frame's dts like
    // the keyframe scan. Exact itself refuses this MPEG-4 AVI (T-202, I46): neither its codec nor its container holds a joint.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task OnAnAviWhosePacketsHaveNoPts_TheFrameQuestionTakesTheDts_AndExactFallsBack()
    {
        RequireBinaries();
        var avi = await MakeAviWithoutPtsAsync(_dir, "bframes.avi");
        (await VideoPacketsWithoutPtsAsync(avi)).Should().BeGreaterThan(50, "precondition: the fixture shows the shape");

        var frame = await Probe().FirstVideoFrameAtOrAfterAsync(avi, S(4.018));

        frame!.Value.TotalSeconds.Should().BeApproximately(4.033333, 1e-6, "the frame at 4.033333 has no pts, only a dts");

        var runner = new RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));
        var dest = Path.Combine(_dir, "exact.avi");
        var result = await new SmartCutEngine(runner, Probe()).CutAsync(avi, S(4.018), null, dest);

        result.FellBack.Should().BeTrue();
        result.FallbackReason.Should().Be("frame-exact cutting is not supported for MPEG-4 Part 2 video such as Xvid or DivX yet");
        runner.Commands.Should().BeEmpty();
        File.Exists(dest).Should().BeFalse();
    }

    // ---- A Start that leaves no video frame in the head ---------------------------------------------------------------

    // serves-spec: SPEC-001#I46 / SPEC-001#I40 — a Start 25 ms before a keyframe (the planner's tolerance is 10 ms) used to
    // plan a head [11.975, 12) that holds NO video frame (the frames are at 11.9667 and 12.0): the head was audio only, the
    // concat took its streams from it, and the cut was reported Done with an audio-only file. The engine never reports an
    // Exact result that lost the source's video: it falls back (the start is within a frame of the keyframe, where the
    // lossless cut is exact), and if it ever writes a file, the file holds the video.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactCut_WhoseStartIsJustBeforeAKeyframe_NeverReportsDoneWithoutVideo()
    {
        RequireBinaries();
        var src = await MakeSourceAsync(_dir, "g60.mp4", 30, 60);
        var dest = Path.Combine(_dir, "exact.mp4");
        var runner = new RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));

        var result = await new SmartCutEngine(runner, Probe()).CutAsync(src, S(11.975), null, dest);

        _output.WriteLine($"fell back: {result.FellBack}; reason: {result.FallbackReason}; output exists: {File.Exists(dest)}");
        if (result.FellBack)
        {
            File.Exists(dest).Should().BeFalse("a fall-back writes nothing; the caller runs the lossless cut");
            result.FallbackReason.Should().NotBeNullOrWhiteSpace();
            return;
        }

        (await VideoPacketCountAsync(dest)).Should().BeGreaterThan(0, "an Exact result of a source with video holds its video");
    }

    /// <summary>The real probe with the frame snap switched off: the engine then plans from the request itself, as it did before the snap.</summary>
    private sealed class NoSnapProbe : IMediaProbe, IVideoFrameProbe
    {
        private readonly MediaProbe _inner = Probe();

        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) => _inner.ProbeAsync(path, ct);

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) => _inner.GetKeyframesAsync(path, ct);

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) => _inner.SnapToNearestKeyframe(keyframes, requested);

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => _inner.AverageGop(keyframes);

        public Task<TimeSpan?> FirstVideoFrameAtOrAfterAsync(string path, TimeSpan time, CancellationToken ct = default) => Task.FromResult<TimeSpan?>(null);

        public Task<IReadOnlyList<TimeSpan>?> GetVideoFrameTimesAsync(string path, TimeSpan from, TimeSpan to, CancellationToken ct = default) =>
            _inner.GetVideoFrameTimesAsync(path, from, to, ct);

        public Task<bool?> IsIdrKeyframeAsync(string path, TimeSpan keyframeTime, CancellationToken ct = default) =>
            _inner.IsIdrKeyframeAsync(path, keyframeTime, ct);
    }

    // serves-spec: SPEC-001#I46 - the head check on real media, independent of the snap: the planned head [11.975, 12) holds no
    // source frame (the frames are at 11.9667 and 12.0), so the real head file is audio only. The engine reads that off the file
    // it wrote and falls back with a reason; shipped, it reported Done with an audio-only file. Nothing is left behind.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactCut_WhoseHeadHoldsNoVideoFrame_FallsBack_InsteadOfWritingAnAudioOnlyFile()
    {
        RequireBinaries();
        var src = await MakeSourceAsync(_dir, "g60.mp4", 30, 60);
        var dest = Path.Combine(_dir, "exact.mp4");
        var runner = new RecordingRealRunner(new FfmpegRunner(Locator()), Path.Combine(_dir, "kept"));

        var result = await new SmartCutEngine(runner, new NoSnapProbe()).CutAsync(src, S(11.975), null, dest);

        _output.WriteLine($"fell back: {result.FellBack}; reason: {result.FallbackReason}; runs: {runner.Commands.Count}");
        result.FellBack.Should().BeTrue("the head the engine wrote has no picture");
        result.FallbackReason.Should().Contain("no video frame");
        runner.Commands.Should().ContainSingle("the head ran, the concat did not");
        File.Exists(dest).Should().BeFalse();
        Directory.GetDirectories(_dir, ".vsj-smartcut-*").Should().BeEmpty("the temp dir is swept in a finally");
        (await VideoPacketCountAsync(runner.HeadCopy!)).Should().Be(0, "precondition: the head file really holds no video frame");
    }

    // ---- The time base: a source whose timestamps do not start at zero ------------------------------------------

    // serves-spec: SPEC-001#I45 / SPEC-001#I46 / SPEC-001#I68 — an MPEG-TS source (format start_time near 1.4 s) either falls
    // back with the stated reason, or the output passes the integrity and the joint-timing checks. Shipped: the head and the
    // kept part overlapped by start_time.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactCut_OnAMpegTsSource_FallsBack_OrPassesTheJointChecks()
    {
        RequireBinaries();
        var src = await MakeSourceAsync(_dir, "src.ts", 12, 60);
        var formatStart = await FormatStartAsync(src);
        _output.WriteLine($"MPEG-TS source: format.start_time {formatStart:0.000000} s");
        formatStart.Should().BeGreaterThan(0.001, "precondition: the muxer starts a TS near 1.4 s, not at 0");

        // 3 s past the video's first frame: mid-GOP on the 2 s grid, and on the frame grid.
        var videoStart = await StreamStartAsync(src, "v:0");
        var cut = await CutAsync(src, videoStart + 3.0, null, "exact.ts");

        if (cut.Result.FellBack)
        {
            _output.WriteLine("fell back: " + cut.Result.FallbackReason);
            cut.Result.FallbackReason.Should().Be(StartTimeReason);
            cut.Runner.Commands.Should().BeEmpty("a source Exact cannot cut costs no ffmpeg run");
            File.Exists(cut.Dest).Should().BeFalse("a fall-back writes nothing; the caller runs the lossless cut");
            return;
        }

        await AssertJointAsync(cut, "MPEG-TS, ran");
    }

    // serves-spec: SPEC-002#I50 / SPEC-002#I51 / SPEC-001#I45 - the whole Bulk row on a real MPEG-TS: Exact falls back with the
    // stated reason, the lossless cut it runs is the keyframe-snapped cut T-219 made correct on a TS, and it decodes clean.
    [Trait("serves-spec", "SPEC-002")]
    [SkippableFact]
    public async Task AnExactBulkRow_OnAMpegTsSource_WritesTheLosslessCut_WithTheReason_ThatDecodesClean()
    {
        RequireBinaries();
        var src = await MakeSourceAsync(_dir, "camera.ts", 12, 60);
        var videoStart = await StreamStartAsync(src, "v:0");
        var runner = new FfmpegRunner(Locator());
        var probe = Probe();
        var split = new SplitEngine(runner, probe, new ErrorLogWriter(Path.Combine(_dir, "logs"))); // never %LOCALAPPDATA%
        var batch = new BulkTrimEngine(
            split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue), new SmartCutEngine(runner, probe), null);
        var dest = Path.Combine(_dir, "camera_trimmed.ts");
        var item = new BulkTrimItem(src, S(videoStart + 3.0), null, dest); // mid-GOP on the 2 s grid

        var result = await batch.RunAsync(new[] { item }, new BulkTrimOptions(Precision: CutPrecision.Exact));

        var row = result.Items.Single();
        row.Outcome.Should().Be(ItemOutcome.Done, row.Error?.Message);
        row.Warnings.Should().Contain(w => w.StartsWith(BulkTrimEngine.ExactFallbackPrefix, StringComparison.Ordinal) && w.Contains(StartTimeReason, StringComparison.Ordinal));
        File.Exists(row.OutputPath).Should().BeTrue();
        var (errors, lines) = await SmartCutJointIntegrity.DecodeAsync(row.OutputPath!);
        _output.WriteLine($"MPEG-TS Exact row, fell back: output decodes with {errors} decoder/demuxer error line(s), {lines.Count} line(s) in all");
        errors.Should().Be(0, "the lossless cut is the source's own packets from a keyframe on");
        var probed = await probe.ProbeAsync(row.OutputPath!);
        probed.Should().BeOfType<ProbeResult.ProbeSucceeded>();
        ((ProbeResult.ProbeSucceeded)probed).Info.Duration.TotalSeconds.Should().BeApproximately(
            12 - 2.0, 0.5, "3 s past the first frame snaps to the keyframe 2 s in (the lossless cut), not to 3 s (Exact would)");
    }

    // ---- T-201: HEVC -----------------------------------------------------------------------------------

    /// <summary>x265 settings of a closed 2 s GOP whose block size is not the head's (T-189's corrupt joint needed that).</summary>
    private const string X265 = "log-level=error:keyint=60:min-keyint=60:scenecut=0:open-gop=0:ctu=32";

    /// <summary>The same, with x265's default open GOP.</summary>
    private const string Open = "log-level=error:keyint=60:min-keyint=60:scenecut=0:ctu=32";

    private async Task<string> HevcSourceAsync(string name, string x265, string pixFmt = "yuv420p", string tag = "hvc1", string audio = "aac")
    {
        RequireBinaries();
        Skip.IfNot(await SmartCutJointIntegrityTests.HasEncoderAsync("libx265"), "the bundled ffmpeg has no libx265");
        var tagged = name.EndsWith(".mkv", StringComparison.Ordinal) ? string.Empty : " -tag:v " + tag;
        return await MakeCodecSourceAsync(_dir, name, "-c:v libx265 -preset veryfast" + tagged + " -x265-params " + x265, pixFmt, audio);
    }

    // serves-spec: SPEC-001#I96 / SPEC-001#I65 / SPEC-001#I68 — HEVC passes every joint criterion H.264 passes: hvc1, hev1 and
    // Main10, block sizes the head's and not, with B-frames and without, open-ended and with an end, in MP4, MOV and Matroska.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("main.mp4", X265, "yuv420p", "hvc1", null)]
    [InlineData("main-middle.mp4", X265, "yuv420p", "hvc1", 9.3)]
    [InlineData("nob.mp4", X265 + ":ref=1:bframes=0", "yuv420p", "hvc1", null)]
    [InlineData("nob-middle.mp4", X265 + ":ref=1:bframes=0", "yuv420p", "hvc1", 9.3)]
    [InlineData("ctu64.mp4", "log-level=error:keyint=60:min-keyint=60:scenecut=0:open-gop=0:ctu=64", "yuv420p", "hvc1", null)]
    [InlineData("hev1.mp4", X265 + ":repeat-headers=1", "yuv420p", "hev1", null)]
    [InlineData("hev1-middle.mp4", X265 + ":repeat-headers=1", "yuv420p", "hev1", 9.3)]
    [InlineData("main10.mp4", X265, "yuv420p10le", "hvc1", null)]
    [InlineData("main10-middle.mov", X265, "yuv420p10le", "hvc1", 9.3)]
    [InlineData("main.mkv", X265, "yuv420p", "", null)]
    [InlineData("main-middle.mkv", X265, "yuv420p", "", 9.325)]
    [InlineData("main10.mkv", X265 + ":bframes=0", "yuv420p10le", "", null)]
    public async Task AnExactCutOfHevc_PassesEveryJointCriterion(string name, string x265, string pixFmt, string tag, double? end)
    {
        var src = await HevcSourceAsync(name, x265, pixFmt, tag);

        var cut = await CutAsync(src, 3.3, end, "exact-" + name);

        await AssertJointAsync(cut, name);
    }

    // serves-spec: SPEC-001#I96 — every keyframe packet of the result carries its own parameter sets, the copied part's the
    // source's, and the file's own record is the source's: a player that seeks anywhere has the right ones.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactCutOfHevc_CarriesTheParameterSetsInEveryKeyframe()
    {
        var src = await HevcSourceAsync("sets.mp4", X265);

        var cut = await CutAsync(src, 3.3, null, "sets-cut.mp4");

        cut.Result.FellBack.Should().BeFalse(cut.Result.FallbackReason);
        var source = await SpsOfAsync(src);
        var final = await SpsOfAsync(cut.Dest);
        source.Keyframes.Should().OnlyContain(k => k.Length == 0, "precondition: an hvc1 source holds its sets in its record alone");
        final.Record.Should().Equal(source.Record, "the file's own sets are the source's");
        final.Keyframes.Should().HaveCount(5, "the head's keyframe and the source's at 4, 6, 8 and 10 s");
        final.Keyframes[0].Should().NotBeEmpty().And.NotEqual(source.Record, "the head's own sets, which differ from the source's here");
        final.Keyframes.Skip(1).Should().OnlyContain(k => k.SequenceEqual(source.Record));
        (await TagAsync(cut.Dest)).Should().Be("hev1", "hvc1 forbids sets in the packets");
    }

    // serves-spec: SPEC-001#I96 — a range inside one GOP has no joint: one plain HEVC file with its sound, tagged hvc1.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("inside.mp4")]
    [InlineData("inside.mkv")]
    public async Task AnExactCutOfHevc_InsideOneGop_IsOnePlainFile(string name)
    {
        var src = await HevcSourceAsync(name, X265);

        var cut = await CutAsync(src, 4.5, 5.5, "exact-" + name);

        cut.Result.FellBack.Should().BeFalse(cut.Result.FallbackReason);
        cut.Result.Strategy.Should().Be(SmartCutStrategy.FullReencode);
        (await SmartCutJointIntegrity.DecodeAsync(cut.Dest)).Lines.Should().BeEmpty();
        (await FrameCountAsync(cut.Dest)).Should().Be(30);
        (await AudioPacketHashesAsync(cut.Dest, 0)).Should().NotBeEmpty();
        if (name.EndsWith(".mp4", StringComparison.Ordinal))
        {
            (await TagAsync(cut.Dest)).Should().Be("hvc1");
        }
    }

    // serves-spec: SPEC-001#I71 — a cut that only trims the end of an HEVC file is a stream copy, and keeps the source's tag.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("trim.mp4")]
    [InlineData("trim.mkv")]
    public async Task AnEndTrimOfHevc_IsAStreamCopy(string name)
    {
        var src = await HevcSourceAsync(name, X265);
        var start = (await Probe().GetKeyframesAsync(src))[2];

        var cut = await CutAsync(src, start.TotalSeconds, start.TotalSeconds + 3.325, "exact-" + name);

        await AssertNoJointCutAsync(cut, SmartCutStrategy.PureCopy, name);
        cut.Runner.Commands.Should().NotContain(c => c.Contains("libx265"));
        (await TagAsync(cut.Dest)).Should().Be(await TagAsync(src));
    }

    // serves-spec: SPEC-001#I96 — an open GOP (x265's default: the keyframe is a CRA with leading pictures behind it) and an IDR with
    // leading pictures: the head holds the pictures shown before the keyframe, the copied part leaves them out and starts on
    // a picture that stands on its own. A CRA in the middle of the joined file would go on with the head's picture order.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("open.mp4", Open, null, 18)]
    [InlineData("open-middle.mp4", Open, 9.3, 18)]
    [InlineData("open-same-encoder.mp4", "log-level=error:keyint=60:min-keyint=60:scenecut=0", null, 18)]
    [InlineData("open-nob.mp4", Open + ":bframes=0", null, 18)]
    [InlineData("open.mkv", Open, null, 18)]
    [InlineData("radl.mp4", X265 + ":radl=2", null, 19)]
    public async Task AnExactCutOfHevc_BehindAKeyframeWithLeadingPictures_LosesNothing(string name, string x265, double? end, int expected)
    {
        var src = await HevcSourceAsync(name, x265);

        var cut = await CutAsync(src, 3.3, end, "exact-" + name);

        cut.Result.FellBack.Should().BeFalse(cut.Result.FallbackReason);
        var headEnd = cut.Plan.HeadEnd!.Value;
        var headFrames = await FrameCountAsync(cut.Runner.HeadCopy!);
        var m = await MeasureAsync(cut.Dest, cut.Source, S(cut.EffectiveStart), end is { } e ? S(e) : null, headEnd, headFrames);
        var report = await SmartCutJointIntegrity.CheckAsync(
            cut.Dest, cut.Source, S(cut.EffectiveStart), headEnd, _dir, default, end is { } e2 ? S(e2) : null, end is null ? 0 : m.HasBFrames, headFrames);
        _output.WriteLine(name + ": " + m.Describe() + "; " + report.Describe());
        report.ErrorLines.ToList().ForEach(_output.WriteLine);
        report.Passes.Should().BeTrue(report.Describe());
        m.JointRel.Should().BeApproximately(m.ExpectedJointRel, 0.001);
        m.AudioNotIncreasing.Should().Be(0);
        await AssertSoundIsTheSourcesAsync(cut, track: 0);
        if (name.EndsWith(".mp4", StringComparison.Ordinal))
        {
            (await KeyframePictureTypesAsync(cut.Dest))[1].Should().Be(expected, "the joint's keyframe");
        }
    }

    // serves-spec: SPEC-001#I71 — an end trim of an open-GOP HEVC file in Matroska falls back: pictures shown before the end are stored
    // behind the next keyframe, which the trim leaves out.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnEndTrimOfOpenGopHevc_InMatroska_FallsBack()
    {
        var src = await HevcSourceAsync("open-trim.mkv", Open);
        var start = (await Probe().GetKeyframesAsync(src))[2].TotalSeconds;

        var cut = await CutAsync(src, start, start + 3.325, "open-trim-cut.mkv");

        cut.Result.FellBack.Should().BeTrue();
        cut.Result.FallbackReason.Should().Be(SmartCutEngine.NotAnIdrKeyframeReason);
        File.Exists(cut.Dest).Should().BeFalse();
    }

    // serves-spec: SPEC-001#I96 — a stream that states a second layer (transparency, a phone's spatial video) falls back before
    // anything is written: the head would hold the base layer alone. The fixture is an ordinary one whose VPS says two.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(3.3, null)]
    [InlineData(4.5, 5.5)]
    public async Task AnExactCutOfHevc_WithASecondLayer_FallsBack(double start, double? end)
    {
        var src = await HevcSourceAsync("layers.mp4", X265);
        var bytes = await File.ReadAllBytesAsync(src);
        var vps = bytes.AsSpan().IndexOf(new byte[] { 0x40, 0x01, 0x0C, 0x01 }); // header, then id 0 and vps_max_layers_minus1 0
        vps.Should().BePositive("precondition: the record holds the VPS x265 writes");
        bytes[vps + 3] |= 0x10;
        await File.WriteAllBytesAsync(src, bytes);

        var cut = await CutAsync(src, start, end, "layers-cut.mp4");

        cut.Result.FellBack.Should().BeTrue();
        cut.Result.FallbackReason.Should().Be("frame-exact cutting is not supported yet for HEVC/H.265 video with transparency or a second view");
        cut.Runner.Commands.Should().ContainSingle("only the read of the layers").Which.Should().Contain("trace_headers");
        File.Exists(cut.Dest).Should().BeFalse();
    }

    /// <summary>The unit type of the first slice of each keyframe packet of an MP4 file.</summary>
    private static async Task<IReadOnlyList<int>> KeyframePictureTypesAsync(string path)
    {
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(FfmpegArgs.ForFfprobe()
            .Raw("-v", "error", "-select_streams", "v:0", "-show_entries", "packet=flags,pos", "-print_format", "json").Input(path));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var file = await File.ReadAllBytesAsync(path);
        var types = new List<int>();
        foreach (var packet in doc.RootElement.GetProperty("packets").EnumerateArray())
        {
            if (!packet.GetProperty("flags").GetString()!.Contains('K'))
            {
                continue;
            }

            var at = int.Parse(packet.GetProperty("pos").GetString()!, CultureInfo.InvariantCulture);
            while (((file[at + 4] >> 1) & 0x3F) >= 32)
            {
                at += 4 + System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(at));
            }

            types.Add((file[at + 4] >> 1) & 0x3F);
        }

        return types;
    }

    private static async Task<string?> TagAsync(string path) =>
        ((ProbeResult.ProbeSucceeded)await Probe().ProbeAsync(path)).Info.VideoStreams[0].CodecTag;

    /// <summary>The SPS of the file's own record, and of each keyframe packet (empty where a packet has none): length-prefixed units.</summary>
    private static async Task<(byte[] Record, IReadOnlyList<byte[]> Keyframes)> SpsOfAsync(string path)
    {
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(FfmpegArgs.ForFfprobe()
            .Raw("-v", "error", "-select_streams", "v:0", "-show_entries", "packet=flags,pos,size", "-print_format", "json").Input(path));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var file = await File.ReadAllBytesAsync(path);
        var keyframes = new List<byte[]>();
        foreach (var packet in doc.RootElement.GetProperty("packets").EnumerateArray())
        {
            if (!packet.GetProperty("flags").GetString()!.Contains('K'))
            {
                continue;
            }

            var at = int.Parse(packet.GetProperty("pos").GetString()!, CultureInfo.InvariantCulture);
            var end = at + int.Parse(packet.GetProperty("size").GetString()!, CultureInfo.InvariantCulture);
            var sps = Array.Empty<byte>();
            while (at < end)
            {
                var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(at));
                if (((file[at + 4] >> 1) & 0x3F) == 33)
                {
                    sps = file.AsSpan(at + 4, length).ToArray();
                }

                at += 4 + length;
            }

            keyframes.Add(sps);
        }

        // hvcC: 22 bytes, the number of arrays, then per array its type, a count, and each unit behind a 16-bit length.
        var record = file.AsSpan(file.AsSpan().IndexOf("hvcC"u8) + 4);
        var own = Array.Empty<byte>();
        for (int i = 0, p = 23; i < record[22]; i++)
        {
            var type = record[p] & 0x3F;
            var count = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(record[(p + 1)..]);
            p += 3;
            for (var n = 0; n < count; n++)
            {
                var length = System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(record[p..]);
                if (type == 33)
                {
                    own = record.Slice(p + 2, length).ToArray();
                }

                p += 2 + length;
            }
        }

        return (own, keyframes);
    }

    // ---- T-202: the other codecs the encoder map keeps ------------------------------------------------

    // serves-spec: SPEC-001#I65 / SPEC-001#I68 — VP9 and AV1 pass every joint criterion H.264 passes, on the engine's own
    // head (libvpx-vp9, libsvtav1). The AV1 source comes from libaom, so its sequence header differs from the head's.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("vp9.mp4", "-c:v libvpx-vp9 -b:v 1M -cpu-used 4", "libvpx-vp9", "aac", null)]
    [InlineData("vp9-kept-middle.mp4", "-c:v libvpx-vp9 -b:v 1M -cpu-used 4", "libvpx-vp9", "aac", 9.3)]
    [InlineData("vp9-opus.mp4", "-c:v libvpx-vp9 -b:v 1M -cpu-used 4", "libvpx-vp9", "libopus", null)]
    [InlineData("av1.mp4", "-c:v libaom-av1 -usage realtime -cpu-used 8 -crf 30 -b:v 0", "libsvtav1", "aac", null)]
    [InlineData("av1-kept-middle.mp4", "-c:v libaom-av1 -usage realtime -cpu-used 8 -crf 30 -b:v 0", "libsvtav1", "aac", 9.3)]
    public async Task AnExactCutOfVp9OrAv1_PassesEveryJointCriterion(
        string name, string video, string headEncoder, string audio, double? end)
    {
        RequireBinaries();
        Skip.IfNot(await SmartCutJointIntegrityTests.HasEncoderAsync(video.Split(' ')[1]), "the bundled ffmpeg cannot make the source");
        Skip.IfNot(await SmartCutJointIntegrityTests.HasEncoderAsync(headEncoder), "the bundled ffmpeg has no " + headEncoder);
        var src = await MakeCodecSourceAsync(_dir, name, video, "yuv420p", audio);

        var cut = await CutAsync(src, 3.3, end, "exact-" + name);

        await AssertJointAsync(cut, name);
    }

    // serves-spec: SPEC-001#I45 / SPEC-001#I65 — a rotated source (a phone's portrait video carries its rotation in the
    // container, not in the pictures): the final keeps the rotation and every joint criterion holds. ffmpeg auto-rotates what it
    // decodes, so a head encoded that way was upright pictures forced back into the coded size, with no rotation, and every
    // frame after the joint came out sideways (T-202's review).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("rot-h264.mp4", "-c:v libx264 -preset veryfast", "libx264", 90)]
    [InlineData("rot-hevc.mp4", "-c:v libx265 -tag:v hvc1 -x265-params " + X265, "libx265", 90)]
    [InlineData("rot-vp9.mp4", "-c:v libvpx-vp9 -b:v 1M -cpu-used 4", "libvpx-vp9", 270)]
    [InlineData("rot-av1.mp4", "-c:v libaom-av1 -usage realtime -cpu-used 8 -crf 30 -b:v 0", "libsvtav1", 180)]
    public async Task AnExactCutOfARotatedSource_KeepsTheRotation_AndPassesEveryJointCriterion(
        string name, string video, string headEncoder, int rotation)
    {
        RequireBinaries();
        Skip.IfNot(await SmartCutJointIntegrityTests.HasEncoderAsync(video.Split(' ')[1]), "the bundled ffmpeg cannot make the source");
        Skip.IfNot(await SmartCutJointIntegrityTests.HasEncoderAsync(headEncoder), "the bundled ffmpeg has no " + headEncoder);
        var upright = await MakeCodecSourceAsync(_dir, "upright-" + name, video, "yuv420p", "aac");
        var src = await RotateAsync(_dir, name, upright, rotation);
        (await RotationAsync(src)).Should().NotBe(0, "precondition: the source is rotated");

        var cut = await CutAsync(src, 3.3, null, "exact-" + name);

        await AssertJointAsync(cut, name);
        (await RotationAsync(cut.Dest)).Should().Be(await RotationAsync(src), "the final shows the same way up as its source");
    }

    // ---- The decision: a source whose VIDEO starts after its audio while its format starts at 0 -----------------------

    // serves-spec: SPEC-001#I68 / SPEC-001#I45 - a file the app's own Join writes (or the bench's 4k10m) has a format
    // start_time of 0 but a video that starts one AAC frame late. The Exact gate reads the FORMAT start only: the joint on
    // such a file is as correct as on any other (measured here), so it is cut, not refused. The Build log has the numbers.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactCut_OnASourceWhoseVideoStartsAfterItsAudio_LandsTheJointOnTime()
    {
        RequireBinaries();
        var baseSrc = await MakeSourceAsync(_dir, "base.mp4", 30, 60);
        var late = await MakeLateVideoSourceAsync(_dir, "late.mp4", baseSrc);

        var formatStart = await FormatStartAsync(late);
        var videoStart = await StreamStartAsync(late, "v:0");
        _output.WriteLine($"mp4 source: format.start_time {formatStart:0.000000} s, video start_time {videoStart:0.000000} s");
        Math.Abs(formatStart).Should().BeLessThanOrEqualTo(0.001, "precondition: the format starts at 0");
        videoStart.Should().BeGreaterThan(0.015, "precondition: the video starts one AAC frame after the audio");

        // 10.5 s past the video's first frame: on the frame grid, mid-GOP.
        var cut = await CutAsync(late, videoStart + 10.5, null, "exact.mp4");

        await AssertJointAsync(cut, "video-late mp4");
    }

    // ---- T-352: Matroska and WebM -------------------------------------------------------------------------------------

    // serves-spec: SPEC-001#I68 — a Matroska file whose sound is stored ahead of its picture (MKVToolNix's order, and further).
    // The concat's outpoint ended the source leg at the first SOUND packet past the end, before the pictures stored after it:
    // up to half a second was missing from a cut reported done, with a silent decode. Every picture of the range is there.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(0, 8.34)]
    [InlineData(0, 8.51)]
    [InlineData(500, 8.34)]
    [InlineData(500, 9.3)]
    public async Task AnExactCut_OfAMatroskaFileThatStoresItsSoundAhead_KeepsEveryPictureBeforeTheEnd(int leadMs, double end)
    {
        RequireBinaries();
        var plain = await MakeCodecSourceAsync(_dir, "plain.mkv", "-c:v libx264 -preset veryfast -bf 3 -sc_threshold 0", "yuv420p", "aac");
        var src = Path.Combine(_dir, "ahead.mkv");
        var bytes = File.ReadAllBytes(plain);
        MatroskaInterleave.SoundAhead(bytes, leadMs).Should().BeGreaterThan(0, "the fixture's blocks have to move for the case to be one");
        File.WriteAllBytes(src, bytes);

        var cut = await CutAsync(src, 3.3, end, "ahead-cut.mkv");

        cut.Result.FellBack.Should().BeFalse(cut.Result.FallbackReason);
        var probe = Probe();
        var wanted = (await probe.GetVideoFrameTimesAsync(src, S(cut.EffectiveStart), S(end)))!;
        var got = (await probe.GetVideoFrameTimesAsync(cut.Dest, TimeSpan.Zero, S(end + 3)))!;
        var missing = wanted.Where(w => !got.Any(g => Math.Abs((g - (w - S(cut.EffectiveStart))).TotalSeconds) < 0.005)).ToList();
        missing.Should().BeEmpty("every picture of [Start, End) is in the result");
        got.Count.Should().BeInRange(wanted.Count, wanted.Count + await HasBFramesAsync(src), "and at most has_b_frames past the end (T-220)");
        await AssertSoundIsTheSourcesAsync(cut, track: 0);
        (await SmartCutJointIntegrity.DecodeAsync(cut.Dest)).Lines.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I68 — a start one to three frames before a keyframe: the head holds so few pictures that its format
    // starts at its first SOUND packet, and the concat took that off the head, so the whole copied part came late against the
    // sound (68 ms with FLAC).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("flac", 7.9)]
    [InlineData("flac", 7.967)]
    [InlineData("aac", 7.933)]
    public async Task AnExactCut_OfAMatroskaFile_StartingJustBeforeAKeyframe_KeepsTheCopiedPartInTime(string audio, double start)
    {
        RequireBinaries();
        var src = await MakeCodecSourceAsync(_dir, "k.mkv", "-c:v libx264 -preset veryfast -bf 2 -sc_threshold 0", "yuv420p", audio);
        var end = await FirstFrameAtOrAfterAsync(src, 11.0) + 0.025;

        await AssertJointAsync(await CutAsync(src, start, end, "just-before.mkv"), $"{audio} from {start}");
    }

    // serves-spec: SPEC-001#I68 / SPEC-001#I71 — a Matroska cut keeps the source's title and the chapters of its range, moved to
    // its start, as the lossless cut does.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(3.3, null)]
    [InlineData(3.3, 9.3)]
    [InlineData(4.0, 7.3)]
    public async Task AnExactCut_OfAMatroskaFile_KeepsItsChaptersAndTitle(double start, double? end)
    {
        RequireBinaries();
        var plain = await MakeSourceAsync(_dir, "a.mkv", 12, 60);
        var metadata = Path.Combine(_dir, "meta.txt");
        await File.WriteAllTextAsync(
            metadata,
            ";FFMETADATA1\ntitle=Holiday\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=5000\ntitle=one\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=5000\nEND=12000\ntitle=two\n");
        var src = Path.Combine(_dir, "chapters.mkv");
        var run = await new FfmpegRunner(Locator()).RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error").Input(plain).Input(metadata)
            .Raw("-map", "0", "-map_metadata", "1", "-map_chapters", "1", "-c", "copy").Output(src));
        run.ExitCode.Should().Be(0, "the fixture with chapters must be produced first: " + run.StdErrText);

        var cut = await CutAsync(src, start, end, "chapters-cut.mkv");

        cut.Result.FellBack.Should().BeFalse(cut.Result.FallbackReason);
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(FfmpegArgs.ForFfprobe()
            .Raw("-v", "error", "-show_chapters", "-show_entries", "format_tags=title", "-print_format", "json").Input(cut.Dest));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var chapters = doc.RootElement.GetProperty("chapters").EnumerateArray().ToList();
        chapters.Select(c => c.GetProperty("tags").GetProperty("title").GetString()).Should().Equal("one", "two");
        double.Parse(chapters[1].GetProperty("start_time").GetString()!, CultureInfo.InvariantCulture)
            .Should().BeApproximately(5 - start, 0.05, "the second chapter starts where it did in the source, counted from the cut's start");
        doc.RootElement.GetProperty("format").GetProperty("tags").GetProperty("title").GetString().Should().Be("Holiday");
    }

    // serves-spec: SPEC-001#I46 — sound stored far ahead of its picture, with a cluster per keyframe: a seek to the keyframe
    // lands past the sound of the next moments, so a start shortly after it came out with up to 1.3 s of sound missing and was
    // reported done. Such a result falls back, on a joint, on a range inside one GOP and on an end trim.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(6.2, 11.3)]
    [InlineData(6.2, null)]
    [InlineData(6.2, 7.5)]
    public async Task AnExactCut_WhoseSoundIsStoredInAnEarlierCluster_IsNeverReportedDoneWithoutIt(double start, double? end)
    {
        RequireBinaries();
        var plain = await MakeSourceAsync(_dir, "plain.mkv", 20, 60);
        var src = Path.Combine(_dir, "ahead.mkv");
        File.WriteAllBytes(src, MatroskaInterleave.ClusterPerKeyframe(File.ReadAllBytes(plain), 500));
        (await SmartCutJointIntegrity.DecodeAsync(src)).Lines.Should().BeEmpty("the fixture itself is sound");

        var cut = await CutAsync(src, start, end, "ahead-cut.mkv");

        cut.Result.FellBack.Should().BeTrue("the sound from the start was stored before the cluster a seek lands on");
        cut.Result.FallbackReason.Should().Be("frame-exact cutting cannot keep the sound from the start for this file");
        File.Exists(cut.Dest).Should().BeFalse();
    }

    // serves-spec: SPEC-001#I46 / SPEC-001#I71 — an end trim of the same file keeps its sound: its one seek aims just before the
    // keyframe, so it reads from the cluster before.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnEndTrim_OfAFileWhoseSoundIsStoredInAnEarlierCluster_HoldsAllOfIt()
    {
        RequireBinaries();
        var plain = await MakeSourceAsync(_dir, "plain.mkv", 20, 60);
        var src = Path.Combine(_dir, "ahead.mkv");
        File.WriteAllBytes(src, MatroskaInterleave.ClusterPerKeyframe(File.ReadAllBytes(plain), 500));

        var cut = await CutAsync(src, 6.0, 7.5, "ahead-trim.mkv");

        await AssertNoJointCutAsync(cut, SmartCutStrategy.PureCopy, "end trim, sound ahead");
    }

    // serves-spec: SPEC-001#I46 — the same rebuilt file with its sound where its picture is: cut exactly, so the check above
    // is about where the sound is and not about the rebuild.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactCut_OfARebuiltFileWithItsSoundInPlace_IsExact()
    {
        RequireBinaries();
        var plain = await MakeSourceAsync(_dir, "plain.mkv", 20, 60);
        var src = Path.Combine(_dir, "level.mkv");
        File.WriteAllBytes(src, MatroskaInterleave.ClusterPerKeyframe(File.ReadAllBytes(plain), 0));

        // A start near its keyframe and an end 25 ms past a frame: the frame-hash check counts in the file's rounded milliseconds.
        await AssertJointAsync(await CutAsync(src, 7.0, 11.325, "level-cut.mkv"), "rebuilt, sound in place");
    }

    // serves-spec: SPEC-001#I45 — a lossless H.264 file (a screen recorder's): the copied pictures after a re-encoded head
    // decoded wrong, every one, while the cut was reported done. It falls back.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactCut_OfALosslessH264MatroskaFile_FallsBack_WithNoRun()
    {
        RequireBinaries();
        var src = await MakeCodecSourceAsync(_dir, "screen.mkv", "-c:v libx264 -preset ultrafast -qp 0 -sc_threshold 0", "yuv420p", "aac");

        var cut = await CutAsync(src, 3.0, null, "screen-cut.mkv");

        cut.Result.FellBack.Should().BeTrue();
        cut.Result.FallbackReason.Should().Be("frame-exact cutting is not supported yet for lossless or 4:4:4 H.264 video in .mkv files");
        cut.Runner.Commands.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I45 / SPEC-001#I46 — a cut to the end from inside the last GOP keeps every picture, on a file that
    // records no length (a live recording) and on one whose Duration is a length counted from a start above zero: a re-encode
    // that stopped at the Duration lost the tail and was reported done.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("no-length")]
    [InlineData("length-not-end")]
    public async Task AnExactCut_ToTheEnd_OfAMatroskaFile_KeepsTheTail(string shape)
    {
        RequireBinaries();
        var plain = await MakeSourceAsync(_dir, "a.mkv", 12, 60);
        string src;
        double start;
        if (shape == "no-length")
        {
            src = await RemuxWithAsync("live.mkv", plain, "-live", "1");
            start = 10.5;
        }
        else
        {
            src = await RemuxWithAsync("later.mkv", plain, "-output_ts_offset", "1.4");
            WriteDuration(src, -1.4); // the Duration as a writer that counts it from the first timestamp writes it
            start = 11.9;
        }

        var cut = await CutAsync(src, start, null, "tail.mkv");

        cut.Result.FellBack.Should().BeFalse(cut.Result.FallbackReason);
        var wanted = (await Probe().GetVideoFrameTimesAsync(src, S(cut.EffectiveStart), S(100)))!;
        var got = (await Probe().GetVideoFrameTimesAsync(cut.Dest, TimeSpan.Zero, S(100)))!;
        got.Count.Should().Be(wanted.Count, "every picture from the start to the end of the file is in the result");
    }

    /// <summary>Add <paramref name="seconds"/> to the Matroska Info's Duration (an 8-byte float in milliseconds), in place.</summary>
    private static void WriteDuration(string path, double seconds)
    {
        var bytes = File.ReadAllBytes(path);
        var at = bytes.AsSpan().IndexOf(new byte[] { 0x44, 0x89, 0x88 });
        at.Should().BeGreaterThan(0, "ffmpeg writes the Duration as an 8-byte float");
        var value = System.Buffers.Binary.BinaryPrimitives.ReadDoubleBigEndian(bytes.AsSpan(at + 3, 8));
        System.Buffers.Binary.BinaryPrimitives.WriteDoubleBigEndian(bytes.AsSpan(at + 3, 8), value + (seconds * 1000));
        File.WriteAllBytes(path, bytes);
    }

    // serves-spec: SPEC-001#I45 — a VP9 .webm with transparency: the re-encoded head has no alpha layer, so everything before
    // the joint came out opaque in a cut reported done. It falls back.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactCut_OfATransparentWebm_FallsBack_WithNoRun()
    {
        RequireBinaries();
        var src = await MakeCodecSourceAsync(_dir, "alpha.webm", "-c:v libvpx-vp9 -b:v 1M -cpu-used 4", "yuva420p", "libopus");

        var cut = await CutAsync(src, 3.3, null, "alpha-cut.webm");

        cut.Result.FellBack.Should().BeTrue();
        cut.Result.FallbackReason.Should().Be("frame-exact cutting is not supported yet for video with transparency");
        cut.Runner.Commands.Should().BeEmpty();
    }

    /// <summary>A Matroska or WebM source of the T-352 shapes, in <see cref="_dir"/>.</summary>
    private async Task<string> MakeMatroskaAsync(string shape)
    {
        switch (shape)
        {
            case "h264-aac":   // format.start_time -0.021: the AAC priming, as every ffmpeg-made file carries it
                return await MakeSourceAsync(_dir, "a.mkv", 12, 60);
            case "h264-opus":
                return await MakeCodecSourceAsync(_dir, "o.mkv", "-c:v libx264 -preset veryfast -bf 2 -sc_threshold 0", "yuv420p", "libopus");
            case "vp9-opus":
                return await MakeCodecSourceAsync(_dir, "v.webm", "-c:v libvpx-vp9 -b:v 1M -cpu-used 4", "yuv420p", "libopus");
            case "h264-pcm":   // format.start_time 0
                return await MakeSoundSourceAsync(_dir, "p.mkv", "pcm_s16le");
            case "late-video": // the picture starts 21 ms after the sound, as a joined file's does
            {
                var source = await MakeSourceAsync(_dir, "a.mkv", 12, 60);
                var late = Path.Combine(_dir, "late.mkv");
                var run = await new FfmpegRunner(Locator()).RunAsync(FfmpegArgs.ForFfmpeg()
                    .Raw("-y", "-loglevel", "error", "-itsoffset", "0.021").Input(source).Input(source)
                    .Raw("-map", "0:v:0", "-map", "1:a:0", "-c", "copy").Output(late));
                run.ExitCode.Should().Be(0, "the late-video fixture must be produced first: " + run.StdErrText);
                return late;
            }

            case "no-index":   // written as a live stream: no seek index, and no length recorded
                return await RemuxWithAsync("live.mkv", await MakeSourceAsync(_dir, "a.mkv", 12, 60), "-live", "1");
            case "early-index":
            {
                var source = await MakeSourceAsync(_dir, "a.mkv", 12, 60);
                return ShiftCues(source, "early.mkv", -300);
            }

            case "positive-start":
                return await RemuxWithAsync("later.mkv", await MakeSourceAsync(_dir, "a.mkv", 12, 60), "-output_ts_offset", "1.4");
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, "no such shape");
        }
    }

    private async Task<string> RemuxWithAsync(string name, string source, params string[] options)
    {
        var path = Path.Combine(_dir, name);
        var run = await new FfmpegRunner(Locator()).RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error").Input(source).Raw("-map", "0", "-c", "copy").Raw(options).Output(path));
        run.ExitCode.Should().Be(0, "the remuxed fixture must be produced first: " + run.StdErrText);
        return path;
    }

    private string ShiftCues(string source, string name, int ms)
    {
        var path = Path.Combine(_dir, name);
        var bytes = File.ReadAllBytes(source);
        MatroskaCues.Shift(bytes, ms).Should().BeGreaterThan(0, "the fixture has cues to move");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    // serves-spec: SPEC-001#I43 / SPEC-001#I45 / SPEC-001#I68 / SPEC-001#I71 — Matroska and WebM are cut exactly on every shape
    // Exact has, whatever the format start: below zero (every ffmpeg-made file), zero, or above. The times are source
    // timestamps: the positive-start file's run from 1.4 s.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("h264-aac", 0)]
    [InlineData("h264-opus", 0)]
    [InlineData("vp9-opus", 0)]
    [InlineData("h264-pcm", 0)]
    [InlineData("late-video", 0)]
    [InlineData("no-index", 0)]
    [InlineData("early-index", 0)]
    [InlineData("positive-start", 1.4)]
    public async Task AnExactCut_OfAMatroskaOrWebmFile_PassesOnEveryCutShape(string shape, double offset)
    {
        RequireBinaries();
        var src = await MakeMatroskaAsync(shape);
        var ext = Path.GetExtension(src);
        _output.WriteLine($"{shape}: format.start_time {await FormatStartAsync(src):0.000000} s");

        await AssertJointAsync(await CutAsync(src, offset + 3.3, null, "head" + ext), shape);
        // The end is placed 25 ms after a frame: the frame-hash check takes a frame within half a frame of the end as past it.
        var middleEnd = await FirstFrameAtOrAfterAsync(src, offset + 9.3) + 0.025;
        await AssertJointAsync(await CutAsync(src, offset + 3.3, middleEnd, "middle" + ext), shape + " kept middle");
        await AssertNoJointCutAsync(await CutAsync(src, offset + 3.3, offset + 3.9, "gop" + ext), SmartCutStrategy.FullReencode, shape + " inside one GOP");
        var keyframe = (await Probe().GetKeyframesAsync(src)).First(k => k >= S(offset + 3.5)).TotalSeconds;
        var trim = await CutAsync(src, keyframe, offset + 7.3, "trim" + ext);
        await AssertNoJointCutAsync(trim, SmartCutStrategy.PureCopy, shape + " end trim");
        (await StreamStartAsync(trim.Dest, "v:0")).Should().BeLessThan(0.005, "the picture starts with the file, not after the sound");
    }

    // serves-spec: SPEC-001#I46 — a seek index that points past its keyframes hands the demuxer pictures from before a keyframe:
    // a VP9 cut was reported done with its head missing, a range inside one GOP had no picture and an end trim carried 1.7 s of
    // extra sound. Each shape falls back with the index named, and nothing runs.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("h264-aac")]
    [InlineData("vp9-opus")]
    public async Task AnExactCut_OfAMatroskaFileWhoseSeekIndexIsLate_FallsBack_WithNoRun(string shape)
    {
        RequireBinaries();
        var good = await MakeMatroskaAsync(shape);
        var ext = Path.GetExtension(good);
        var src = ShiftCues(good, "late-index" + ext, 300);

        foreach (var (start, end) in new (double, double?)[] { (3.3, null), (3.3, 9.3), (3.3, 3.9), (4.03, 7.3) })
        {
            var cut = await CutAsync(src, start, end, $"late-{start}-{end}{ext}");

            cut.Result.FellBack.Should().BeTrue($"[{start}, {end}) on a late index");
            cut.Result.FallbackReason.Should().Be(SeekIndexReason);
            cut.Runner.Commands.Should().BeEmpty("nothing is read through an index that is wrong");
            File.Exists(cut.Dest).Should().BeFalse();
        }
    }

    // serves-spec: SPEC-001#I46 — an index that points BEFORE its keyframes is right for most seeks and wrong for one aimed just
    // short of a keyframe, which it takes to that keyframe: that cut falls back with the same reason.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactCut_OfAnEarlyIndexFile_StartingJustShortOfAKeyframe_FallsBack()
    {
        RequireBinaries();
        var src = await MakeMatroskaAsync("early-index");

        var cut = await CutAsync(src, 3.8, null, "short.mkv");

        cut.Result.FellBack.Should().BeTrue();
        cut.Result.FallbackReason.Should().Be(SeekIndexReason);
        cut.Runner.Commands.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I46 / SPEC-001#I71 — a second video track whose keyframes are elsewhere would start late in the end
    // trim's one seek, so a Matroska file with two video tracks is refused for every shape.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactCut_OfAMatroskaFileWithTwoVideoTracks_FallsBack_AlsoForAnEndTrim()
    {
        RequireBinaries();
        var one = await MakeSourceAsync(_dir, "a.mkv", 12, 60);
        var src = Path.Combine(_dir, "two.mkv");
        var run = await new FfmpegRunner(Locator()).RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error").Input(one).Input(one).Raw("-map", "0:v:0", "-map", "1:v:0", "-map", "0:a:0", "-c", "copy").Output(src));
        run.ExitCode.Should().Be(0, "the two-track fixture must be produced first: " + run.StdErrText);

        var cut = await CutAsync(src, 4.03, 7.3, "trim.mkv");

        cut.Result.FellBack.Should().BeTrue();
        cut.Result.FallbackReason.Should().Be(SmartCutArgsBuilder.ManyVideoTracksReason);
        cut.Result.EndSnapped.Should().BeTrue();
        cut.Runner.Commands.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I45 / SPEC-001#I46 - the gate is the FILE NAME as well as the container (T-190, third pass). The head
    // and the final take their container from the OUTPUT extension, so MP4 content (ffprobe: mov,mp4) named .mkv, or any source
    // cut into a .mkv/.webm/.mka output, got a Matroska head and final while the container gate saw an MP4 and let it through.
    // Measured at the second review on a 20 s source copied to mislabeled.mkv, Start 7.018: the final was 622.4 s long, its audio
    // packets 1.024 s apart, and the cut was reported Done. Now the source's name and the output's name both count (T-352: a
    // real Matroska file is cut; a name that disagrees with the contents is what is refused).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mislabeled.mkv", "exact.mkv")]
    [InlineData("plain.mp4", "exact.mkv")]
    [InlineData("plain.mp4", "exact.webm")]
    [InlineData("plain.mp4", "exact.mka")]
    [InlineData("mislabeled.mkv", "exact.mp4")]
    public async Task AnExactCut_WhoseSourceOrOutputIsNamedMatroska_FallsBack_WhateverTheContentIs(string sourceName, string outputName)
    {
        RequireBinaries();
        var plain = await MakeSourceAsync(_dir, "plain.mp4", 20, 60);
        var source = sourceName == "plain.mp4" ? plain : Path.Combine(_dir, sourceName);
        if (source != plain)
        {
            File.Copy(plain, source);
        }

        var probed = await Probe().ProbeAsync(source);
        _output.WriteLine($"{sourceName} -> {outputName}: container '{((ProbeResult.ProbeSucceeded)probed).Info.Container}'");

        var cut = await CutAsync(source, 7.018, null, outputName);

        if (!cut.Result.FellBack)
        {
            var written = await Probe().ProbeAsync(cut.Dest);
            var length = written is ProbeResult.ProbeSucceeded w ? w.Info.Duration.TotalSeconds : double.NaN;
            _output.WriteLine($"NOT refused: reported Done, output {length:0.0} s long for a 20 s source, {cut.Runner.Commands.Count} runs");
        }

        cut.Result.FellBack.Should().BeTrue("a Matroska/WebM name on MP4 content makes the head and the final Matroska, a shape no joint test was run on");
        cut.Result.FallbackReason.Should().Be(NameMismatchReason);
        cut.Runner.Commands.Should().BeEmpty("a source Exact cannot cut costs no ffmpeg run");
        File.Exists(cut.Dest).Should().BeFalse("a fall-back writes nothing; the caller runs the lossless cut");
    }

    // serves-spec: SPEC-001#I45 / SPEC-001#I46 - the same name rule for the transport-stream names the Exact note lists. MP4
    // content cut into a .ts / .m2ts / .mts output got a transport-stream head and final (measured: the first kept frame three
    // frames early, 547 ms of audio overlap, 2 non-increasing audio packets, reported Done), so the name falls back with the
    // sentence that names those extensions.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("exact.ts")]
    [InlineData("exact.m2ts")]
    [InlineData("exact.MTS")]
    public async Task AnExactCut_IntoATransportStreamName_FallsBack_WhateverTheContentIs(string outputName)
    {
        RequireBinaries();
        var plain = await MakeSourceAsync(_dir, "plain.mp4", 20, 60);

        var cut = await CutAsync(plain, 7.5, null, outputName);

        cut.Result.FellBack.Should().BeTrue();
        cut.Result.FallbackReason.Should().Be(StartTimeReason);
        cut.Runner.Commands.Should().BeEmpty("a name Exact cannot cut costs no ffmpeg run");
        File.Exists(cut.Dest).Should().BeFalse();
    }

    // serves-spec: SPEC-002#I50 / SPEC-002#I51 / SPEC-001#I45 - the whole Bulk row on MP4 content named .mkv (a mislabeled
    // file): the row's output keeps the .mkv name, so Exact falls back with the mismatch sentence and the lossless cut it
    // runs decodes clean. Shipped, this was the case that wrote a 622 s file for a 20 s source and reported Done.
    [Trait("serves-spec", "SPEC-002")]
    [SkippableFact]
    public async Task AnExactBulkRow_OnMp4ContentNamedMkv_WritesTheLosslessCut_WithTheReason_ThatDecodesClean()
    {
        RequireBinaries();
        var plain = await MakeSourceAsync(_dir, "plain.mp4", 20, 60);
        var src = Path.Combine(_dir, "mislabeled.mkv");
        File.Copy(plain, src);
        var runner = new FfmpegRunner(Locator());
        var probe = Probe();
        var split = new SplitEngine(runner, probe, new ErrorLogWriter(Path.Combine(_dir, "logs"))); // never %LOCALAPPDATA%
        var batch = new BulkTrimEngine(
            split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue), new SmartCutEngine(runner, probe), null);
        var dest = Path.Combine(_dir, "mislabeled_trimmed.mkv");

        var result = await batch.RunAsync(
            new[] { new BulkTrimItem(src, S(7.018), null, dest) }, new BulkTrimOptions(Precision: CutPrecision.Exact));

        var row = result.Items.Single();
        row.Outcome.Should().Be(ItemOutcome.Done, row.Error?.Message);
        row.Warnings.Should().Contain(w => w.StartsWith(BulkTrimEngine.ExactFallbackPrefix, StringComparison.Ordinal) && w.Contains(NameMismatchReason, StringComparison.Ordinal));
        var written = await probe.ProbeAsync(row.OutputPath!);
        var length = ((ProbeResult.ProbeSucceeded)written).Info.Duration.TotalSeconds;
        _output.WriteLine($"mislabeled .mkv Exact row, fell back: output {length:0.0} s for a 20 s source, 7.018 s start");
        length.Should().BeInRange(10, 14, "the lossless cut keeps about 20 − 7 s (snapped to a keyframe), not 622 s");
        var (errors, _) = await SmartCutJointIntegrity.DecodeAsync(row.OutputPath!);
        errors.Should().Be(0);
    }

    // serves-spec: SPEC-002#I50 / SPEC-002#I51 / SPEC-001#I45 - the whole Bulk row on a real .mkv: an Exact cut, with no fall
    // back, that decodes clean (T-352).
    [Trait("serves-spec", "SPEC-002")]
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnExactBulkRow_OnAMatroskaSource_IsCutExactly_UnlessItsSeekIndexIsLate(bool lateIndex)
    {
        RequireBinaries();
        var src = await MakeSourceAsync(_dir, "camera.mkv", 12, 60);
        if (lateIndex)
        {
            src = ShiftCues(src, "late.mkv", 300);
        }

        var runner = new FfmpegRunner(Locator());
        var probe = Probe();
        var split = new SplitEngine(runner, probe, new ErrorLogWriter(Path.Combine(_dir, "logs"))); // never %LOCALAPPDATA%
        var batch = new BulkTrimEngine(
            split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue), new SmartCutEngine(runner, probe), null);
        var dest = Path.Combine(_dir, "camera_trimmed.mkv");
        var item = new BulkTrimItem(src, S(3.0), null, dest); // mid-GOP on the 2 s grid

        var result = await batch.RunAsync(new[] { item }, new BulkTrimOptions(Precision: CutPrecision.Exact));

        var row = result.Items.Single();
        row.Outcome.Should().Be(ItemOutcome.Done, row.Error?.Message);
        var fellBack = row.Warnings.Where(w => w.StartsWith(BulkTrimEngine.ExactFallbackPrefix, StringComparison.Ordinal)).ToList();
        if (lateIndex)
        {
            fellBack.Should().ContainSingle().Which.Should().Contain(SeekIndexReason);
        }
        else
        {
            fellBack.Should().BeEmpty("a .mkv with a good index is cut exactly");
        }

        File.Exists(row.OutputPath).Should().BeTrue();
        var (errors, lines) = await SmartCutJointIntegrity.DecodeAsync(row.OutputPath!);
        _output.WriteLine($"Matroska Exact row, late index {lateIndex}: output decodes with {errors} decoder/demuxer error line(s), {lines.Count} line(s) in all");
        errors.Should().Be(0);
    }
}
