using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-234 and T-245, binary-free: a per-segment (selected parts) copy of a Matroska source whose video has a delay makes up for the
/// 3/23 s ffmpeg takes off its seek target (SPEC-001 I74), every other source keeps the plain seek to the keyframe, and a part that
/// comes out with no picture is cut again or fails. The real-ffmpeg proof is <see cref="LosslessBoundaryIntegrationTests"/> (the <c>mkv*</c> shapes).
/// </summary>
public sealed class MatroskaSeekTests
{
    private const string Mkv = @"C:\in.mkv";
    private const string Out = @"C:\out\seg.mkv";
    private const string Mp4 = @"C:\in.mp4";
    private const string OutMp4 = @"C:\out\seg.mp4";

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static string ValueAfter(IReadOnlyList<string> tokens, string flag)
    {
        var i = tokens.ToList().IndexOf(flag);
        i.Should().BeGreaterThanOrEqualTo(0, $"the command must carry {flag}");
        return tokens[i + 1];
    }

    // The bench's mkv shape: video keyframes every second from 0.023 s (the video starts after the audio).
    private static readonly IReadOnlyList<TimeSpan> Keyframes = Enumerable.Range(0, 10).Select(i => S(0.023 + i)).ToList();

    // ---- IsMatroskaContainer ----------------------------------------------------------------------------------------

    // serves-spec: SPEC-001#I74 - ffprobe names both .mkv and .webm "matroska,webm"; nothing else is Matroska.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("matroska,webm", true)]
    [InlineData("Matroska,WebM", true)]
    [InlineData("matroska", true)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", false)]
    [InlineData("mpegts", false)]
    [InlineData("avi", false)]
    [InlineData("", false)]
    [InlineData("  ", false)]
    [InlineData(null, false)]
    public void IsMatroskaContainer_RecognisesFfprobesMatroskaFormatName(string? container, bool expected) =>
        SplitArgsBuilder.IsMatroskaContainer(container).Should().Be(expected);

    // ---- SeekLead ---------------------------------------------------------------------------------------------------

    // serves-spec: SPEC-001#I74 - T-245: ffmpeg takes 3 * AV_TIME_BASE / 23 microseconds off the target, in whole microseconds. A microsecond
    // more covers the probe's rounding; half a millisecond more would round up to the next one in a Matroska file.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void TheLead_IsWhatFfmpegTakesOff_AndAMicrosecond()
    {
        SplitArgsBuilder.FfmpegSeekOffset.Should().Be(TimeSpan.FromMicroseconds(3 * 1_000_000 / 23));
        SplitArgsBuilder.SeekRounding.Should().Be(TimeSpan.FromMicroseconds(1));
    }

    // serves-spec: SPEC-001#I74 - T-245: the lead goes by ffmpeg's own condition: Matroska, and a video delay in any stream.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("matroska,webm", 1, 130_435)]
    [InlineData("matroska,webm", 2, 130_435)]
    [InlineData("matroska,webm", 0, 1)]
    [InlineData("matroska,webm", null, 1)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", 2, 0)]
    [InlineData("mpegts", 2, 0)]
    [InlineData("avi", 1, 130_435)]
    [InlineData("avi", 2, 130_435)]
    [InlineData("avi", 0, 0)]
    [InlineData("avi", null, 0)]
    [InlineData("flv", 2, 130_435)]
    [InlineData("flv", 0, 0)]
    [InlineData("asf", 1, 0)]
    [InlineData("", 2, 0)]
    public void SeekLead_IsForAMatroskaSource_AndLongerWithAVideoDelay(string container, int? delay, int expectedMicroseconds) =>
        SplitArgsBuilder.SeekLead(Info(container, TimeSpan.Zero, S(10), delay)).Should().Be(TimeSpan.FromMicroseconds(expectedMicroseconds));

    // serves-spec: SPEC-001#I74 (boundary) - ffmpeg asks every stream, so a second video stream with a delay counts too.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void SeekLead_CountsADelayInAnyVideoStream()
    {
        var info = Info("matroska,webm", TimeSpan.Zero, S(10), 0);
        info = info with { VideoStreams = new[] { info.VideoStreams[0], info.VideoStreams[0] with { Index = 2, VideoDelay = 2 } } };

        SplitArgsBuilder.SeekLead(info).Should().Be(Lead);
        SplitArgsBuilder.SeekLead(info with { VideoStreams = Array.Empty<StreamInfo>() }).Should().Be(SplitArgsBuilder.SeekRounding);
    }

    // serves-spec: SPEC-001#I74 - no info is a programming error.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void SeekLead_NullInfo_Throws() =>
        FluentActions.Invoking(() => SplitArgsBuilder.SeekLead(null!)).Should().Throw<ArgumentNullException>();

    // ---- PerSegment with a lead -------------------------------------------------------------------------------------

    private static readonly TimeSpan Lead = SplitArgsBuilder.FfmpegSeekOffset + SplitArgsBuilder.SeekRounding;

    // serves-spec: SPEC-001#I74 - T-245: -ss is moved by the lead and -itsoffset moves the timestamps back, so -to stays end - start.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void PerSegment_WithALead_SeeksLater_AndKeepsTheTimesOfTheKeyframe()
    {
        var tokens = SplitArgsBuilder.PerSegment(Mkv, S(3.023), S(6.023), TimeSpan.Zero, Out, seekLead: Lead).ToList();

        tokens.Should().Equal(
            "-hide_banner", "-nostdin", "-y", "-itsoffset", "0.130435", "-ss", "3.153435", "-i", Mkv, "-to", "3",
            "-map", "0", "-c", "copy", "-avoid_negative_ts", "make_zero", Out);
        SplitArgsBuilder.SatisfiesCopyInvariant(tokens).Should().BeTrue();
    }

    // serves-spec: SPEC-001#I74 (boundary) - T-245: a part shorter than the lead keeps its own length. Moving -ss alone gave -to 0, which
    // ffmpeg refuses ("-to value smaller than -ss").
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void PerSegment_WithALead_APartShorterThanIt_KeepsItsLength() =>
        ValueAfter(SplitArgsBuilder.PerSegment(Mkv, S(3), S(3.1), TimeSpan.Zero, Out, seekLead: Lead).ToList(), "-to").Should().Be("0.1");

    // serves-spec: SPEC-001#I74 - the final part keeps omitting -to, and a format start is subtracted from the seek as from any other.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void PerSegment_WithALead_FinalPart_OmitsTo_AndConvertsTheSeekByTheFormatStart()
    {
        var tokens = SplitArgsBuilder.PerSegment(Mkv, S(3), null, S(-0.023), Out, seekLead: Lead).ToList();

        ValueAfter(tokens, "-ss").Should().Be("3.153435", "3 - (-0.023) + 0.130435");
        ValueAfter(tokens, "-itsoffset").Should().Be("0.130435");
        tokens.Should().NotContain("-to");
    }

    // serves-spec: SPEC-001#I16 / I74 (boundary) - at the file's start there is no seek at all, and no lead: nothing is before it to land on.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(0.0, 0.0)]
    [InlineData(1.0, 1.477)]
    public void PerSegment_WithALead_AtTheFilesStart_HasNoSeek(double start, double formatStart)
    {
        var tokens = SplitArgsBuilder.PerSegment(Mkv, S(start), S(6), S(formatStart), Out, seekLead: Lead).ToList();

        tokens.Should().NotContain("-ss");
        tokens.Should().NotContain("-itsoffset");
    }

    // ---- PerSegment with an anchor (MP4 and QuickTime, I75) ------------------------------------------------------------

    // serves-spec: SPEC-001#I75 - the seek is the anchor and -to is measured from it, so the part still ends at its end.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void PerSegment_WithAnAnchor_SeeksToTheAnchor_AndMeasuresToFromIt()
    {
        var tokens = SplitArgsBuilder.PerSegment(Mp4, S(3.023), S(6.023), TimeSpan.Zero, OutMp4, S(4.022)).ToList();

        ValueAfter(tokens, "-ss").Should().Be("4.022");
        ValueAfter(tokens, "-to").Should().Be("2.001", "6.023 - 4.022: ffmpeg counts -to from the seek target");
        SplitArgsBuilder.SatisfiesCopyInvariant(tokens).Should().BeTrue();
    }

    // serves-spec: SPEC-001#I75 - the final part keeps omitting -to.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void PerSegment_FinalPartWithAnAnchor_OmitsTo()
    {
        var tokens = SplitArgsBuilder.PerSegment(Mp4, S(6.023), null, TimeSpan.Zero, OutMp4, S(7.022)).ToList();

        ValueAfter(tokens, "-ss").Should().Be("7.022");
        tokens.Should().NotContain("-to");
    }

    // serves-spec: SPEC-001#I75 - the anchor is converted by the format start like any seek: with a format start of
    // -0.023 s, ffmpeg adds that back and aims at the anchor.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void PerSegment_WithAnAnchor_ConvertsItByTheFormatStart()
    {
        var tokens = SplitArgsBuilder.PerSegment(Mp4, S(3), S(6), S(-0.023), OutMp4, S(3.999)).ToList();

        ValueAfter(tokens, "-ss").Should().Be("4.022");
        ValueAfter(tokens, "-to").Should().Be("2.001", "6 - (-0.023 + 4.022)");
    }

    // serves-spec: SPEC-001#I75 (boundary) - an anchor that is not after the start changes nothing: the plain command.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(null)]
    [InlineData(3.0)]
    [InlineData(2.5)]
    public void PerSegment_NoAnchor_OrOneNotAfterTheStart_EmitsTodaysTokens(double? anchor)
    {
        var tokens = SplitArgsBuilder.PerSegment(
            @"C:\in.mp4", S(3), S(6), TimeSpan.Zero, @"C:\out\seg.mp4", anchor is { } a ? S(a) : null).ToList();

        tokens.Should().Equal(
            "-hide_banner", "-nostdin", "-y", "-ss", "3", "-i", @"C:\in.mp4", "-to", "3",
            "-map", "0", "-c", "copy", "-avoid_negative_ts", "make_zero", @"C:\out\seg.mp4");
    }

    // ---- The engine: which sources get the lead (fake runner and probe) --------------------------------------------

    private sealed class Workspace : IDisposable
    {
        public Workspace(string extension)
        {
            Dir = Path.Combine(Path.GetTempPath(), "vsj-t234-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            Input = Path.Combine(Dir, "src" + extension);
            File.WriteAllText(Input, "placeholder");
            OutDir = Path.Combine(Dir, "out");
            Directory.CreateDirectory(OutDir);
        }

        public string Input { get; }

        public string OutDir { get; }

        private string Dir { get; }

        public void Dispose()
        {
            try { Directory.Delete(Dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    private static MediaInfo Info(string container, TimeSpan startTime, TimeSpan duration, int? delay = 2) =>
        new(
            duration,
            container,
            new[] { new StreamInfo(0, "h264", "video", 320, 240, "yuv420p", null, null, "1/1000", 30, null, S(0.023), delay) },
            new[] { new StreamInfo(1, "aac", "audio", null, null, null, 44100, 2, "1/1000", null, null, startTime) },
            startTime);

    private static async Task<RecordingTimingRunner> SubsetAsync(
        string container, string extension, TimeSpan startTime, int? delay, int[] parts, params double[] cuts)
    {
        using var ws = new Workspace(extension);
        var runner = new RecordingTimingRunner();
        var info = Info(container, startTime, S(10.023), delay);

        await new SplitEngine(runner, new FixedInfoProbe(info, Keyframes)).SplitAsync(
            new SplitRequest(ws.Input, cuts.Select(S).ToList(), ws.OutDir, SelectedSegmentIndices: parts));
        return runner;
    }

    // serves-spec: SPEC-001#I74 - on a Matroska source with a delay an interior part and the final part carry the lead; the
    // progress length is the part's own.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_OnMatroska_WithAVideoDelay_LeadsEachSeek_AndReportsTheRunLengthOfThePart()
    {
        var runner = await SubsetAsync("matroska,webm", ".mkv", TimeSpan.Zero, 2, new[] { 2, 3 }, 3, 6);

        runner.Runs.Should().HaveCount(2);
        ValueAfter(runner.Runs[0].Tokens, "-ss").Should().Be("3.153435", "part 2 starts at the keyframe 3.023");
        ValueAfter(runner.Runs[0].Tokens, "-itsoffset").Should().Be("0.130435");
        ValueAfter(runner.Runs[0].Tokens, "-to").Should().Be("3", "the part ends at the keyframe 6.023");
        runner.Runs[0].TotalDuration!.Value.TotalSeconds.Should().BeApproximately(3, 1e-6);
        ValueAfter(runner.Runs[1].Tokens, "-ss").Should().Be("6.153435", "part 3 starts at the keyframe 6.023");
        ValueAfter(runner.Runs[1].Tokens, "-itsoffset").Should().Be("0.130435");
        runner.Runs[1].Tokens.Should().NotContain("-to");
        runner.Runs[1].TotalDuration!.Value.TotalSeconds.Should().BeApproximately(4.0, 1e-6, "the final part runs from the keyframe 6.023 to the file's end 10.023");
        runner.Runs.Should().AllSatisfy(r => SplitArgsBuilder.SatisfiesCopyInvariant(r.Tokens).Should().BeTrue());
    }

    // serves-spec: SPEC-001#I74 - T-245: without a delay (or when ffprobe gave none) ffmpeg takes nothing off, so only the probe's rounding is
    // covered: a keyframe at a time finer than a microsecond must not be aimed at from before it.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(0)]
    [InlineData(null)]
    public async Task Subset_OnMatroska_WithoutAVideoDelay_SeeksToTheKeyframe(int? delay)
    {
        var runner = await SubsetAsync("matroska,webm", ".mkv", TimeSpan.Zero, delay, new[] { 2, 3 }, 3, 6);

        ValueAfter(runner.Runs[0].Tokens, "-ss").Should().Be("3.023001");
        ValueAfter(runner.Runs[0].Tokens, "-to").Should().Be("3");
        ValueAfter(runner.Runs[1].Tokens, "-ss").Should().Be("6.023001");
        runner.Runs.Should().AllSatisfy(r => ValueAfter(r.Tokens, "-itsoffset").Should().Be("0.000001"));
    }

    // serves-spec: SPEC-001#I74 (boundary) - the part planned from 0 has no lead, also when the format starts before 0 (its sound does): a
    // lead would skip what comes before the first keyframe. It has no seek either, whatever the format start is (I16, T-339).
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(0.0)]
    [InlineData(-0.023)]
    public async Task Subset_OnMatroska_TheFirstPart_IsReadFromTheFilesStart(double formatStart)
    {
        var runner = await SubsetAsync("matroska,webm", ".mkv", S(formatStart), 2, new[] { 1 }, 3, 6);

        var tokens = runner.Runs.Single().Tokens;
        tokens.Should().NotContain("-itsoffset");
        tokens.Should().NotContain("-ss");
    }

    // serves-spec: SPEC-001#I74 - the last keyframe is like any other: the end of the file has no part in the aim.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(0.0, "9.153435")]
    [InlineData(-0.023, "9.176435")]
    public async Task Subset_OnMatroska_AFinalPartThatStartsOnTheLastKeyframe_AimsAtThatKeyframe(double formatStart, string expectedSeek)
    {
        var runner = await SubsetAsync("matroska,webm", ".mkv", S(formatStart), 2, new[] { 2 }, 8.8);

        ValueAfter(runner.Runs.Single().Tokens, "-ss").Should().Be(expectedSeek);
        runner.Runs.Single().Tokens.Should().NotContain("-to");
    }

    // serves-spec: SPEC-001#I84 - T-336: an MPEG-TS is sought by decoding time. A keyframe decoded too early for the plain seek is aimed
    // at by its own decoding time, and -itsoffset gives the difference back.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(2, "2.823", "-0.2", "5.823")]
    [InlineData(0, "2.692566", "-0.330434", "5.692566")]
    public async Task Subset_OnATransportStream_WithAnEarlyDecodedKeyframe_SeeksByTheDecodingTime(int delay, string seek2, string offset, string seek3)
    {
        var runner = await TransportSubsetAsync(delay, lag: _ => S(0.2));

        ValueAfter(runner.Runs[0].Tokens, "-ss").Should().Be(seek2);
        ValueAfter(runner.Runs[0].Tokens, "-itsoffset").Should().Be(offset);
        ValueAfter(runner.Runs[0].Tokens, "-to").Should().Be("3", "the part still counts from its keyframe");
        ValueAfter(runner.Runs[1].Tokens, "-ss").Should().Be(seek3);
        runner.Runs.Should().AllSatisfy(r => SplitArgsBuilder.SatisfiesCopyInvariant(r.Tokens).Should().BeTrue());
    }

    // serves-spec: SPEC-001#I84 - T-336: a keyframe with no known decoding time keeps the plain seek, and so does one decoded so early
    // that the aim would be before the file. A keyframe the plain seek already reads first keeps it too, with what is stored before it.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(null)]
    [InlineData(4.0)]
    [InlineData(0.067)]
    public async Task Subset_OnATransportStream_WithoutAUsableDecodingTime_KeepsThePlainSeek(double? lag)
    {
        var runner = await TransportSubsetAsync(2, k => k < S(4) && lag is { } l ? S(l) : null);

        ValueAfter(runner.Runs[0].Tokens, "-ss").Should().Be("3.023");
        runner.Runs[0].Tokens.Should().NotContain("-itsoffset");
    }

    // serves-spec: SPEC-001#I84 - T-336: the lead by the keyframe's two times and its neighbours' decoding times. K is shown at 10 s.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(9.933, 8.0, true, 0)] // decoded 67 ms early: the plain seek reads it first
    [InlineData(10.0, 8.0, false, 0)]
    [InlineData(9.8, 7.8, true, -200_000)] // decoded too early: aimed by its decoding time
    [InlineData(9.8, 9.7, true, -69_565)] // and another keyframe decoded just before it: at the decoding time itself
    [InlineData(9.933, 9.9, true, 63_435)] // a short group inside what ffmpeg takes off the plain seek
    [InlineData(-9.0, -11.0, true, -19_000_000)] // a long still stretch, a lag over 10 s: aimed by its decoding time like any other (T-376)
    public void TransportStreamLead_GoesByTheDecodingTimes(double decoded, double before, bool delay, int microseconds)
    {
        var keyframe = new KeyframeSeekPoint(S(10), S(decoded));
        var all = new[] { new KeyframeSeekPoint(S(before + 0.1), S(before)), keyframe };

        SplitArgsBuilder.TransportStreamLead(keyframe, all, delay).Should().Be(TimeSpan.FromMicroseconds(microseconds));
    }

    // serves-spec: SPEC-001#I84 - T-376: ffmpeg's own limit stands unless the picture stands still for longer, and then it is raised to
    // that still and a second, no further: ffmpeg needs it to undo the 33-bit clock's 95,444 s.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(null, null)]
    [InlineData(0.04, null)]
    [InlineData(10.0, null)]
    [InlineData(10.5, 11.5)]
    [InlineData(19.033333, 20.033333)]
    public void ClockStepToAllow_IsTheLongestStillAndASecond_OnlyPastFfmpegsOwnLimit(double? longest, double? allowed)
    {
        SplitArgsBuilder.ClockStepToAllow(longest is { } l ? S(l) : null).Should().Be(allowed is { } a ? S(a) : null);
    }

    // serves-spec: SPEC-001#I84 - T-376: every command on a .ts takes the limit sized to its longest still, and a .ts that never
    // stands still keeps ffmpeg's own.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(0.04, 0.08, null)]
    [InlineData(19.0, 0.08, "20")]
    [InlineData(0.0, 19.0, "20")] // no still vouched for, but keyframes stored 19 s before they are shown are one
    public async Task ATransportStream_IsAllowedItsLongestStill_AndNoMore(double longestStill, double lag, string? limit)
    {
        var runner = await TransportSubsetAsync(2, _ => S(lag), S(longestStill));

        runner.Runs.Should().NotBeEmpty().And.AllSatisfy(r =>
        {
            if (limit is null)
            {
                r.Tokens.Should().NotContain("-dts_delta_threshold");
            }
            else
            {
                ValueAfter(r.Tokens, "-dts_delta_threshold").Should().Be(limit);
            }
        });
    }

    private static async Task<RecordingTimingRunner> TransportSubsetAsync(int delay, Func<TimeSpan, TimeSpan?> lag, TimeSpan? longestStill = null)
    {
        using var ws = new Workspace(".ts");
        var runner = new RecordingTimingRunner();
        var points = Keyframes.Where(k => lag(k) is not null).Select(k => new KeyframeSeekPoint(k, k - lag(k)!.Value)).ToList();
        var probe = new SeekPointProbe(Info("mpegts", TimeSpan.Zero, S(10.023), delay), Keyframes, points, longestStill);

        await new SplitEngine(runner, probe).SplitAsync(
            new SplitRequest(ws.Input, new[] { S(3), S(6) }, ws.OutDir, SelectedSegmentIndices: new[] { 2, 3 }));
        return runner;
    }

    private sealed class SeekPointProbe : IMediaProbe, IHeadKeyframeProbe
    {
        private readonly FixedInfoProbe _inner;
        private readonly IReadOnlyList<KeyframeSeekPoint> _points;
        private readonly TimeSpan? _longestStill;

        public SeekPointProbe(
            MediaInfo info, IReadOnlyList<TimeSpan> keyframes, IReadOnlyList<KeyframeSeekPoint> points, TimeSpan? longestStill = null)
        {
            _inner = new FixedInfoProbe(info, keyframes);
            _points = points;
            _longestStill = longestStill;
        }

        public Task<TimeSpan?> GetLongestStillAsync(string path, bool withSound, CancellationToken ct = default) =>
            Task.FromResult(_longestStill);

        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) => _inner.ProbeAsync(path, ct);

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) => _inner.GetKeyframesAsync(path, ct);

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) =>
            _inner.SnapToNearestKeyframe(keyframes, requested);

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => _inner.AverageGop(keyframes);

        public Task<TimeSpan?> GetSecondKeyframeAsync(string path, CancellationToken ct = default) => Task.FromResult<TimeSpan?>(null);

        public Task<IReadOnlyList<KeyframeSeekPoint>?> GetKeyframeSeekPointsAsync(string path, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<KeyframeSeekPoint>?>(_points);
    }

    // serves-spec: SPEC-001#I74 - the controls: MP4/MOV, an MPEG-TS with no decoding times and an unnamed container keep the plain seek to the keyframe, delay or not.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", ".mp4")]
    [InlineData("mpegts", ".ts")]
    [InlineData("", ".bin")]
    public async Task Subset_OnOtherContainers_SeeksToTheKeyframe(string container, string extension)
    {
        var runner = await SubsetAsync(container, extension, TimeSpan.Zero, 2, new[] { 2, 3 }, 3, 6);

        ValueAfter(runner.Runs[0].Tokens, "-ss").Should().Be("3.023");
        ValueAfter(runner.Runs[0].Tokens, "-to").Should().Be("3");
        ValueAfter(runner.Runs[1].Tokens, "-ss").Should().Be("6.023");
        runner.Runs.Should().AllSatisfy(r => r.Tokens.Should().NotContain("-itsoffset"));
    }

    // serves-spec: SPEC-001#I83 - T-330: the selected parts of an AVI or FLV with a video delay get the lead too.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("avi", ".avi")]
    [InlineData("flv", ".flv")]
    public async Task Subset_OnAviAndFlvWithADelay_SeeksWithTheLead(string container, string extension)
    {
        var runner = await SubsetAsync(container, extension, TimeSpan.Zero, 2, new[] { 2, 3 }, 3, 6);

        ValueAfter(runner.Runs[0].Tokens, "-ss").Should().Be("3.153435");
        ValueAfter(runner.Runs[0].Tokens, "-itsoffset").Should().Be("0.130435");
        ValueAfter(runner.Runs[0].Tokens, "-to").Should().Be("3");
        ValueAfter(runner.Runs[1].Tokens, "-ss").Should().Be("6.153435");
    }

    // ---- A part with no picture (T-245) ---------------------------------------------------------------------------------

    private static readonly string[] NoVideo =
    {
        "[out#0/matroska @ 000002a203c63a00] video:0KiB audio:0KiB subtitle:0KiB other streams:0KiB global headers:0KiB muxing overhead: 385.221675%",
        "frame=    0 fps=0.0 q=-1.0 Lsize=       1KiB time=00:00:00.03 bitrate= 231.8kbits/s speed=7.13x    ",
    };

    private static readonly string[] SomeVideo =
    {
        "[out#0/matroska @ 000001e3a0a34e00] video:11KiB audio:8KiB subtitle:0KiB other streams:0KiB global headers:0KiB muxing overhead: 6.817116%",
        "frame=   30 fps=0.0 q=-1.0 Lsize=      20KiB time=00:00:00.08 bitrate=1863.2kbits/s speed=0.794x",
    };

    /// <summary>Writes each run's output and says of the first <c>emptyRuns</c> what ffmpeg says of a run that wrote no video.</summary>
    private sealed class EmptyRunsRunner : IFfmpegRunner
    {
        private readonly int _emptyRuns;
        private readonly double[] _fractions;

        public EmptyRunsRunner(int emptyRuns, params double[] fractions)
        {
            _emptyRuns = emptyRuns;
            _fractions = fractions;
        }

        public List<IReadOnlyList<string>> Runs { get; } = new();

        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            var tokens = args.ToList().ToList();
            Runs.Add(tokens);
            File.WriteAllText(tokens[^1], "run " + Runs.Count);
            OnRun?.Invoke(Runs.Count, ct);
            foreach (var fraction in _fractions)
            {
                progress?.Report(fraction / Runs.Count);
            }

            return AfterRun?.Invoke(Runs.Count) ?? Task.FromResult(new FfmpegResult(0, Runs.Count <= _emptyRuns ? NoVideo : SomeVideo));
        }

        /// <summary>Told of each run, by its number, with the token it was given.</summary>
        public Action<int, CancellationToken>? OnRun { get; init; }

        /// <summary>Asked after each run, by its number: another answer than the empty or written one, or null.</summary>
        public Func<int, Task<FfmpegResult>?>? AfterRun { get; init; }
    }

    private sealed class DirectProgress<T> : IProgress<T>
    {
        public List<T> Reports { get; } = new();

        public void Report(T value) => Reports.Add(value);
    }

    private static SplitEngine EngineWith(IFfmpegRunner runner, Workspace ws, string container, int? delay) =>
        new(runner, new FixedInfoProbe(Info(container, TimeSpan.Zero, S(10.023), delay), Keyframes), new ErrorLogWriter(Path.Combine(ws.OutDir, "..", "logs")));

    private static SplitRequest Part2(Workspace ws) => new(ws.Input, new[] { S(3), S(6) }, ws.OutDir, SelectedSegmentIndices: new[] { 2 });

    // serves-spec: SPEC-001#I77 - T-245: an aimed part with no picture is cut once more with the plain seek to its keyframe, that
    // file is the one kept, and the result says the part may start elsewhere.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_AnAimedPartWithNoPicture_IsCutAgainWithThePlainSeek_AndSaysSo()
    {
        using var ws = new Workspace(".mkv");
        var runner = new EmptyRunsRunner(emptyRuns: 1);

        var result = await EngineWith(runner, ws, "matroska,webm", delay: 2).SplitAsync(Part2(ws));

        runner.Runs.Should().HaveCount(2);
        runner.Runs[0].Should().Contain("-itsoffset", "the first cut is the aimed one");
        runner.Runs[1].Should().NotContain("-itsoffset");
        ValueAfter(runner.Runs[1], "-ss").Should().Be("3.023");
        ValueAfter(runner.Runs[1], "-to").Should().Be("3");
        runner.Runs[1][^1].Should().Be(runner.Runs[0][^1], "it replaces the empty file");
        SplitArgsBuilder.SatisfiesCopyInvariant(runner.Runs[1]).Should().BeTrue();
        File.ReadAllText(result.Segments.Single().Path).Should().Be("run 2");
        result.Warnings.Should().ContainSingle(w => w.StartsWith("Part 2 may not start on its keyframe at 3.023 s", StringComparison.Ordinal));
    }

    // serves-spec: SPEC-001#I77 - T-245: still no picture after the second cut: the run fails with a plain sentence and saves nothing.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_StillNoPictureAfterThePlainSeek_FailsAndSavesNothing()
    {
        using var ws = new Workspace(".mkv");
        var runner = new EmptyRunsRunner(emptyRuns: 2);

        var act = () => EngineWith(runner, ws, "matroska,webm", delay: 2).SplitAsync(Part2(ws));

        var error = (await act.Should().ThrowAsync<SplitException>()).Which;
        error.Message.Should().Be("Part 2 came out with no picture, so nothing was saved: ffmpeg could not find where it starts.");
        error.FullStdErr.Should().BeNull("ffmpeg reported no error; the screens would show its text instead of this sentence");
        error.LogFilePath.Should().NotBeNull("the full output is in the log");
        runner.Runs.Should().HaveCount(2, "one more try, not more");
        Directory.EnumerateFileSystemEntries(ws.OutDir).Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I77 - T-245: a plain seek has nothing else to try, so an empty part fails at once, on every container.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("matroska,webm", ".mkv", 0)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", ".mp4", 2)]
    [InlineData("mpegts", ".ts", 2)]
    public async Task Subset_APlainSeekWithNoPicture_FailsAfterOneRun(string container, string extension, int delay)
    {
        using var ws = new Workspace(extension);
        var runner = new EmptyRunsRunner(emptyRuns: 1);

        var act = () => EngineWith(runner, ws, container, delay).SplitAsync(Part2(ws));

        await act.Should().ThrowAsync<SplitException>().WithMessage("Part 2 came out with no picture*");
        runner.Runs.Should().ContainSingle();
        Directory.EnumerateFileSystemEntries(ws.OutDir).Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I77 - T-245: an MP4 part whose aim the demuxer moved (I75) is an aimed part too.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_AnAnchoredMp4PartWithNoPicture_IsCutAgainWithThePlainSeek()
    {
        using var ws = new Workspace(".mp4");
        var runner = new EmptyRunsRunner(emptyRuns: 1);
        var info = Info("mov,mp4,m4a,3gp,3g2,mj2", TimeSpan.Zero, S(10.023));
        // T-371: two real video streams, so the part keeps the anchored -to command this pins.
        info = info with { VideoStreams = info.VideoStreams.Append(new StreamInfo(2, "h264", "video", 160, 120, "yuv420p", null, null, "1/1000", 30, null, TimeSpan.Zero)).ToList() };
        var landsLate = new LandingInfoProbe(info, Keyframes, aim => aim <= S(3.03) ? S(2.023) : S(3.023));

        var result = await new SplitEngine(runner, landsLate, new ErrorLogWriter(Path.Combine(ws.OutDir, "..", "logs"))).SplitAsync(Part2(ws));

        runner.Runs.Should().HaveCount(2);
        ValueAfter(runner.Runs[0], "-ss").Should().Be("3.063", "precondition: the first aim that lands is 40 ms after the keyframe");
        ValueAfter(runner.Runs[1], "-ss").Should().Be("3.023");
        ValueAfter(runner.Runs[1], "-to").Should().Be("3");
        result.Warnings.Should().ContainSingle(w => w.StartsWith("Part 2 may not start on its keyframe", StringComparison.Ordinal));
    }

    // serves-spec: SPEC-001#I77 - T-245: the second cut fails like any other run: a full disk is a full disk, not a written part.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_TheSecondCutFails_FailsTheRunWithFfmpegsReason()
    {
        using var ws = new Workspace(".mkv");
        var runner = new EmptyRunsRunner(emptyRuns: 1)
        {
            AfterRun = run => run == 2 ? Task.FromResult(new FfmpegResult(-28, new[] { "No space left on device" })) : null,
        };

        var act = () => EngineWith(runner, ws, "matroska,webm", delay: 2).SplitAsync(Part2(ws));

        (await act.Should().ThrowAsync<SplitException>()).Which.FullStdErr.Should().Contain("No space left on device");
        runner.Runs.Should().HaveCount(2);
        Directory.EnumerateFileSystemEntries(ws.OutDir).Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I77 - T-245: a cancel during the second cut reaches ffmpeg and ends the run with nothing saved.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_CancelledDuringTheSecondCut_StopsIt()
    {
        using var ws = new Workspace(".mkv");
        using var cts = new CancellationTokenSource();
        var tokens = new List<CancellationToken>();
        var runner = new EmptyRunsRunner(emptyRuns: 1)
        {
            OnRun = (run, ct) =>
            {
                tokens.Add(ct);
                if (run == 2)
                {
                    cts.Cancel();
                    ct.ThrowIfCancellationRequested();
                }
            },
        };

        var act = () => EngineWith(runner, ws, "matroska,webm", delay: 2).SplitAsync(Part2(ws), ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        tokens.Should().HaveCount(2).And.AllSatisfy(t => t.Should().Be(cts.Token));
        Directory.EnumerateFileSystemEntries(ws.OutDir).Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I77 (control) - a part with a picture is cut once, with no note.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_APartWithAPicture_IsCutOnce_WithNoNote()
    {
        using var ws = new Workspace(".mkv");
        var runner = new EmptyRunsRunner(emptyRuns: 0);

        var result = await EngineWith(runner, ws, "matroska,webm", delay: 2).SplitAsync(Part2(ws));

        runner.Runs.Should().ContainSingle();
        result.Warnings.Should().NotContain(w => w.StartsWith("Part ", StringComparison.Ordinal));
    }

    // serves-spec: SPEC-001#I77 - T-245: the second cut counts from its own start; neither bar goes back while it catches up.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Subset_CutAgain_NeverMovesProgressBack()
    {
        using var ws = new Workspace(".mkv");
        var overall = new DirectProgress<double>();
        var perPart = new DirectProgress<PartProgress>();

        await EngineWith(new EmptyRunsRunner(emptyRuns: 1, 0.2, 0.6, 1.0), ws, "matroska,webm", delay: 2)
            .SplitAsync(Part2(ws), overall, partProgress: perPart);

        overall.Reports.Should().BeInAscendingOrder().And.HaveCountGreaterThan(3);
        perPart.Reports.Select(p => p.PartFraction).Should().BeInAscendingOrder();
    }

    // ---- What ffmpeg says it wrote (T-245) -------------------------------------------------------------------------------

    // serves-spec: SPEC-001#I77 - T-245: the packet count of the first video stream says it. A cover picture beside the video has a size of its
    // own in the summary, so the size only counts when the first stream IS the cover, whose count says nothing of the video.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("frame=    0 fps=0.0 q=-1.0 Lsize=       1KiB time=00:00:00.03", "video:0KiB audio:16KiB subtitle:0KiB", true, true)]
    [InlineData("frame=0 fps=0.0", "video:0kB audio:16kB", true, true)]
    [InlineData("frame=    1 fps=0.0 q=-1.0 Lsize=       1KiB time=00:00:00.03", "video:0KiB audio:16KiB", false, false)]
    [InlineData("frame=    0 fps=0.0 q=-1.0 Lsize=      12KiB time=00:00:00.03", "video:10KiB audio:16KiB", true, false)]
    [InlineData("frame=   10 fps=0.0", "video:11KiB audio:16KiB", false, false)]
    [InlineData("frame=    0 fps=0.0", "", true, false)]
    [InlineData("", "video:0KiB audio:16KiB", false, false)]
    [InlineData("", "", false, false)]
    public void WroteNoVideo_GoesByThePacketCount_AndByTheSizeTooWhenTheFirstStreamIsACover(
        string status, string summary, bool expected, bool expectedWhenTheFirstIsACover)
    {
        var result = new FfmpegResult(0, new[] { "Stream #0:0 -> #0:0 (copy)", summary, status });

        result.WroteNoVideo().Should().Be(expected);
        result.WroteNoVideo(firstVideoIsCover: true).Should().Be(expectedWhenTheFirstIsACover);
    }

    // serves-spec: SPEC-001#I77 (boundary) - a source whose first video stream is its cover: a count of 0 with a real size is a written part.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Subset_ACountOfZeroWithASize_IsAWrittenPartOnlyWhenTheFirstVideoStreamIsACover(bool coverFirst, bool fails)
    {
        using var ws = new Workspace(".mkv");
        var info = Info("matroska,webm", TimeSpan.Zero, S(10.023), 0);
        info = info with { VideoStreams = info.VideoStreams.Select(v => v with { IsCoverPicture = coverFirst }).ToList() };
        var runner = new EmptyRunsRunner(emptyRuns: 0)
        {
            AfterRun = _ => Task.FromResult(new FfmpegResult(0, new[] { "video:900KiB audio:16KiB", "frame=    0 fps=0.0 Lsize=     916KiB" })),
        };
        var engine = new SplitEngine(runner, new FixedInfoProbe(info, Keyframes), new ErrorLogWriter(Path.Combine(ws.OutDir, "..", "logs")));

        var act = () => engine.SplitAsync(Part2(ws));

        if (fails)
        {
            await act.Should().ThrowAsync<SplitException>();
        }
        else
        {
            (await act.Should().NotThrowAsync()).Which.Segments.Should().ContainSingle();
        }
    }

    // serves-spec: SPEC-001#I77 (boundary) - the last status line is the one that counts: a run starts at frame 0.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void WroteNoVideo_ReadsTheLastStatusLine()
    {
        new FfmpegResult(0, new[] { "frame=    0 fps=0.0", "video:0KiB audio:0KiB", "frame=   30 fps=0.0" }).WroteNoVideo().Should().BeFalse();
        new FfmpegResult(0, Array.Empty<string>()).WroteNoVideo().Should().BeFalse();
    }
}
