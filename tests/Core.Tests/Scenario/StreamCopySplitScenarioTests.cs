using System.Text;
using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests.Scenario;

/// <summary>
/// T-254 (G-060, SPEC-001): scenario cases for the stream-copy Split engine, 43 of the ticket's 50. Every case drives
/// <see cref="SplitEngine.SplitAsync"/> through its public API with the real planner, argument builder and temp-dir move, and
/// fakes only at the process boundary: ffmpeg (a runner), ffprobe (a probe) and the disk-space probe. Two cases run the bundled
/// ffmpeg, because their rule is about what ffmpeg writes (R36, R73).
///
/// <para>The cases are the gaps a whole-engine run shows that no existing test proves: the selection's boundaries and the routing
/// between the segment muxer and the per-segment path (R23-R28), the overwrite and cancel-safety states (R29, R30, R35, R76), the
/// disk pre-flight's three-value boundary (R31), the request shape (R32, R77), a failed ffmpeg run (R34), the per-part progress
/// channel (R58-R64) and the result's fields and warnings (R37, R75). Each test carries <c>[Trait("case", id)]</c> and
/// <c>[Trait("serves-spec", "SPEC-001")]</c>, and its name starts with the case id.</para>
///
/// <para>Nothing here depends on the clock or on randomness: the temp-dir names come from <see cref="Guid"/> and are matched by
/// pattern only, and no case sleeps.</para>
/// </summary>
[Collection(MediaFixturesCollection.Name)]
public sealed class StreamCopySplitScenarioTests : IDisposable
{
    private static readonly IReadOnlyList<TimeSpan> P10Keyframes = Enumerable.Range(0, 11).Select(i => S(i)).ToList();
    private static readonly IReadOnlyList<TimeSpan> P30Keyframes = Enumerable.Range(0, 31).Select(i => S(i)).ToList();

    private readonly MediaFixtures _fixtures;
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public StreamCopySplitScenarioTests(MediaFixtures fixtures, ITestOutputHelper output)
    {
        _fixtures = fixtures;
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t254-split-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        Directory.CreateDirectory(Out);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    // ---- The fixtures the case lines name ----------------------------------------------------------------------------------

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static IReadOnlyList<TimeSpan> Cuts(params double[] seconds) => seconds.Select(S).ToList();

    /// <summary>W's output folder.</summary>
    private string Out => Path.Combine(_dir, "out");

    /// <summary>P10: a 10 s file with a keyframe every second.</summary>
    private static FakeProbe P10() => new(S(10), P10Keyframes);

    /// <summary>P30: a 30 s file with a keyframe every second.</summary>
    private static FakeProbe P30() => new(S(30), P30Keyframes);

    /// <summary>W's input: <c>&lt;dir&gt;/clip.mp4</c> holding the text <c>placeholder</c>, unless a case names another name or size.</summary>
    private string Input(string name = "clip.mp4", string content = "placeholder")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private ErrorLogWriter Logs() => new(Path.Combine(_dir, "logs"));

    /// <summary>The engine over the doubles; the disk probe answers "plenty free" unless a case says otherwise.</summary>
    private SplitEngine Engine(IFfmpegRunner runner, IMediaProbe probe, IDiskSpaceProbe? disk = null) =>
        new(runner, probe, Logs(), disk ?? new FakeDiskSpaceProbe(long.MaxValue));

    private SplitRequest Request(
        string input, IReadOnlyList<TimeSpan> cuts, int[]? sel = null, string? outDir = null, bool overwrite = false, string? pattern = null) =>
        new(input, cuts, outDir ?? Out, pattern ?? SplitRequest.DefaultNamingPattern, overwrite, sel);

    private static byte[] Seg => Encoding.UTF8.GetBytes("seg");

    // ---- Assertion helpers ---------------------------------------------------------------------------------------------------

    private static string[] Mp4s(string dir) =>
        Directory.GetFiles(dir, "*.mp4").Select(p => Path.GetFileName(p)).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    private static void NoTempDir(string dir) =>
        Directory.GetDirectories(dir, ".vsj-split-*").Should().BeEmpty("the temp dir is swept in a finally, after a failed run too");

    private static bool HasPair(IReadOnlyList<string> tokens, string flag, string value)
    {
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            if (tokens[i] == flag && tokens[i + 1] == value)
            {
                return true;
            }
        }

        return false;
    }

    private static string Arg(IReadOnlyList<string> tokens, string flag)
    {
        var i = tokens.ToList().IndexOf(flag);
        i.Should().BeGreaterThanOrEqualTo(0, $"the command must carry {flag}");
        return tokens[i + 1];
    }

    // T-371: a second real video stream keeps a part on the -to command, whose anchor and warning some cases below pin.
    private static MediaInfo TwoVideoMp4Info()
    {
        var info = Mp4Info();
        return info with { VideoStreams = info.VideoStreams.Append(info.VideoStreams[0] with { Index = 2 }).ToList() };
    }

    private static MediaInfo Mp4Info(TimeSpan? formatStart = null) =>
        new(
            S(10),
            "mov,mp4,m4a,3gp,3g2,mj2",
            new[] { new StreamInfo(0, "h264", "video", 320, 240, "yuv420p", null, null, "1/1000", 30, null, TimeSpan.Zero) },
            new[] { new StreamInfo(1, "aac", "audio", null, null, null, 44100, 2, "1/1000", null, null, TimeSpan.Zero) },
            formatStart ?? TimeSpan.Zero);

    private static IReadOnlyList<TimeSpan> K10Mp4 { get; } = Enumerable.Range(0, 10).Select(i => S(i)).ToList();

    // ---- R16: the first part of a file whose format starts before 0 (T-339) ------------------------------------------------------

    [Trait("case", "SC-split-R16-B1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R16_B1_Part1OfAMatroskaFileThatStartsBeforeZero_IsReadFromTheStart_ToItsCut()
    {
        var info = new MediaInfo(
            S(10),
            "matroska,webm",
            new[] { new StreamInfo(0, "h264", "video", 320, 240, "yuv420p", null, null, "1/1000", 30, null, TimeSpan.Zero, VideoDelay: 2) },
            new[] { new StreamInfo(1, "aac", "audio", null, null, null, 44100, 2, "1/1000", null, null, TimeSpan.Zero) },
            S(-1.5));
        var probe = new LandingInfoProbe(info, K10Mp4, _ => throw new InvalidOperationException("a Matroska part asks no demuxer"));
        var runner = new RecordingTimingRunner();

        await Engine(runner, probe).SplitAsync(Request(Input("src.mkv"), Cuts(3, 6), sel: new[] { 1 }));

        var run = runner.Runs.Should().ContainSingle().Subject;
        run.Tokens.Should().NotContain("-ss").And.NotContain("-itsoffset");
        Arg(run.Tokens, "-t").Should().Be("4.497998", "the part ends 2 ms before the keyframe at 3 s, counted from the format start (T-371)");
        run.Tokens.Should().NotContain("-to");
        run.TotalDuration.Should().Be(S(4.5), "the progress counts what is read: from the format start to the cut");
    }

    [Trait("case", "SC-split-R16-B2")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R16_B2_Part1OfAnMp4ThatStartsBeforeZero_AsksNoDemuxer_AndPart2StillSeeks()
    {
        var keyframes = new[] { -1.5, 0.0, 1, 2, 3, 4, 5, 6, 7, 8 }.Select(S).ToList();
        var probe = new LandingInfoProbe(Mp4Info(S(-1.5)), keyframes, aim => S(Math.Floor(aim.TotalSeconds)));
        var runner = new RecordingTimingRunner();

        await Engine(runner, probe).SplitAsync(Request(Input("src.mp4"), Cuts(3, 6), sel: new[] { 1, 2 }));

        runner.Runs.Should().HaveCount(2);
        runner.Runs[0].Tokens.Should().NotContain("-ss");
        Arg(runner.Runs[0].Tokens, "-t").Should().Be("4.497998");
        Arg(runner.Runs[1].Tokens, "-ss").Should().Be("4.498", "a later part still seeks: 2 ms before its keyframe, minus the format start");
        probe.Asked.Should().NotContain(TimeSpan.Zero, "the first part is not seeked, so nothing is asked about it");
    }

    // ---- R23, R25, R27, R28: which parts, and by which path --------------------------------------------------------------------

    [Trait("case", "SC-split-R23-D1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R23_D1_ASelectionThatDedupesAndClampsToTheFullSet_RunsTheSingleMuxerPass()
    {
        var runner = new RecordingFakeRunner();
        var result = await Engine(runner, P10()).SplitAsync(Request(Input(), Cuts(3, 6), sel: new[] { 3, 1, 2, 2, 99 }));

        runner.Commands.Should().ContainSingle();
        HasPair(runner.Commands[0], "-f", "segment").Should().BeTrue();
        Arg(runner.Commands[0], "-segment_times").Should().Be("3,6");
        result.Segments.Should().HaveCount(3);
        Mp4s(Out).Should().Equal("clip_part01.mp4", "clip_part02.mp4", "clip_part03.mp4");
    }

    [Trait("case", "SC-split-R25-B1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R25_B1_ASelectionOneBelowTheRange_IsClampedAway_AndPart2IsWrittenByItself()
    {
        var runner = new RecordingFakeRunner();
        var result = await Engine(runner, P10()).SplitAsync(Request(Input(), Cuts(3, 6), sel: new[] { 0, 2 }));

        runner.Commands.Should().ContainSingle();
        HasPair(runner.Commands[0], "-ss", "3").Should().BeTrue();
        HasPair(runner.Commands[0], "-to", "3").Should().BeTrue();
        runner.Commands[0].Should().NotContain("segment");
        result.Segments.Should().ContainSingle().Which.Path.Should().EndWith("clip_part02.mp4");
        Mp4s(Out).Should().Equal("clip_part02.mp4");
    }

    [Trait("case", "SC-split-R25-B2")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R25_B2_ASelectionOneAboveTheRange_IsClampedAway_AndPart2IsWrittenByItself()
    {
        var runner = new RecordingFakeRunner();
        var result = await Engine(runner, P10()).SplitAsync(Request(Input(), Cuts(3, 6), sel: new[] { 2, 4 }));

        runner.Commands.Should().ContainSingle();
        HasPair(runner.Commands[0], "-ss", "3").Should().BeTrue();
        HasPair(runner.Commands[0], "-to", "3").Should().BeTrue();
        result.Segments.Should().ContainSingle().Which.Path.Should().EndWith("clip_part02.mp4");
        Mp4s(Out).Should().Equal("clip_part02.mp4");
    }

    [Trait("case", "SC-split-R25-OS1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R25_OS1_ASelectionWithTheExtremeIntegers_KeepsOnlyTheIndexInTheRange()
    {
        var runner = new RecordingFakeRunner();
        var result = await Engine(runner, P10()).SplitAsync(
            Request(Input(), Cuts(3, 6), sel: new[] { int.MinValue, -1, 2, int.MaxValue }));

        runner.Commands.Should().ContainSingle();
        HasPair(runner.Commands[0], "-ss", "3").Should().BeTrue();
        HasPair(runner.Commands[0], "-to", "3").Should().BeTrue();
        result.Segments.Should().ContainSingle().Which.Path.Should().EndWith("clip_part02.mp4");
        Mp4s(Out).Should().Equal("clip_part02.mp4");
    }

    [Trait("case", "SC-split-R27-B1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R27_B1_ASelectionOfZeroAlone_IsRefused_BeforeAnyFfmpegRun()
    {
        var runner = new RecordingFakeRunner();
        var act = () => Engine(runner, P10()).SplitAsync(Request(Input(), Cuts(3, 6), sel: new[] { 0 }));

        await act.Should().ThrowAsync<SplitException>().WithMessage("*None of the selected segment indices*");
        runner.Commands.Should().BeEmpty();
        Mp4s(Out).Should().BeEmpty();
        NoTempDir(Out);
    }

    [Trait("case", "SC-split-R27-B2")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R27_B2_ASelectionOneAboveTheLastPartAlone_IsRefused_BeforeAnyFfmpegRun()
    {
        var runner = new RecordingFakeRunner();
        var act = () => Engine(runner, P10()).SplitAsync(Request(Input(), Cuts(3, 6), sel: new[] { 4 }));

        await act.Should().ThrowAsync<SplitException>().WithMessage("*None of the selected segment indices*");
        runner.Commands.Should().BeEmpty();
        Mp4s(Out).Should().BeEmpty();
    }

    [Trait("case", "SC-split-R28-F1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R28_F1_TheLastSelectedPartIsNotTheLastPlannedPart_SoItStillCarriesAnExplicitEnd()
    {
        var runner = new RecordingFakeRunner();
        await Engine(runner, P10()).SplitAsync(Request(Input(), Cuts(3, 6), sel: new[] { 1, 2 }));

        runner.Commands.Should().HaveCount(2);
        runner.Commands.Should().OnlyContain(c => c.Contains("-to"));
        Arg(runner.Commands[0], "-to").Should().Be("3");
        HasPair(runner.Commands[1], "-ss", "3").Should().BeTrue();
        Arg(runner.Commands[1], "-to").Should().Be("3");
        Mp4s(Out).Should().Equal("clip_part01.mp4", "clip_part02.mp4");
    }

    // ---- R29: the overwrite states -----------------------------------------------------------------------------------------------

    [Trait("case", "SC-split-R29-F1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R29_F1_TheLastOutputAlreadyExists_RefusesTheWholeSplit_AndWritesNothing()
    {
        var existing = Path.Combine(Out, "clip_part03.mp4");
        File.WriteAllText(existing, "existing");
        var runner = new RecordingFakeRunner();
        var act = () => Engine(runner, P10()).SplitAsync(Request(Input(), Cuts(3, 6)));

        await act.Should().ThrowAsync<SplitException>().WithMessage("*already exists*");
        runner.Commands.Should().BeEmpty();
        File.ReadAllText(existing).Should().Be("existing");
        Mp4s(Out).Should().Equal("clip_part03.mp4");
        NoTempDir(Out);
    }

    [Trait("case", "SC-split-R29-F2")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R29_F2_TheSelectedOutputAlreadyExists_RefusesBeforeFfmpeg_AndKeepsTheFile()
    {
        var existing = Path.Combine(Out, "clip_part02.mp4");
        File.WriteAllText(existing, "existing");
        var runner = new RecordingFakeRunner();
        var act = () => Engine(runner, P10()).SplitAsync(Request(Input(), Cuts(3, 6), sel: new[] { 2 }));

        await act.Should().ThrowAsync<SplitException>().WithMessage("*already exists*");
        runner.Commands.Should().BeEmpty();
        File.ReadAllText(existing).Should().Be("existing");
    }

    [Trait("case", "SC-split-R29-OS1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R29_OS1_WithOverwriteOn_AnExistingOutputIsReplaced()
    {
        var existing = Path.Combine(Out, "clip_part01.mp4");
        File.WriteAllText(existing, "existing");
        var result = await Engine(new RecordingFakeRunner(), P10()).SplitAsync(Request(Input(), Cuts(5), overwrite: true));

        result.Segments.Should().HaveCount(2);
        File.ReadAllText(existing).Should().Be("seg");
        File.Exists(Path.Combine(Out, "clip_part02.mp4")).Should().BeTrue();
    }

    // ---- R30: cancel safety ------------------------------------------------------------------------------------------------------

    [Trait("case", "SC-split-R30-F1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R30_F1_ACancelAfterPart1IsDone_LeavesNoFinalFile_AndNoTempDir()
    {
        var cts = new CancellationTokenSource();
        var runner = new ProgressEmittingRunner(new[] { 0.5 });
        var partProgress = new CollectingProgress<PartProgress>(p =>
        {
            if (p.PartIndex == 1 && p.PartCount == 3 && p.PartFraction >= 1.0)
            {
                cts.Cancel();
            }
        });

        var act = () => Engine(runner, P30()).SplitAsync(
            Request(Input(), Cuts(10, 20), sel: new[] { 1, 3 }), ct: cts.Token, partProgress: partProgress);

        await act.Should().ThrowAsync<OperationCanceledException>();
        runner.RunCount.Should().Be(1);
        Mp4s(Out).Should().BeEmpty();
        NoTempDir(Out);
    }

    [Trait("case", "SC-split-R30-F2")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R30_F2_ACancelAfterFfmpegIsDone_ButBeforeTheFirstMove_LeavesNoFinalFile()
    {
        var cts = new CancellationTokenSource();
        var runner = new RecordingFakeRunner();
        var status = new CollectingProgress<OperationStatus>(s =>
        {
            if (s.Stage == "Finalizing")
            {
                cts.Cancel();
            }
        });

        var act = () => Engine(runner, P10()).SplitAsync(Request(Input(), Cuts(3, 6)), ct: cts.Token, status: status);

        await act.Should().ThrowAsync<OperationCanceledException>();
        runner.Commands.Should().ContainSingle();
        Mp4s(Out).Should().BeEmpty();
        NoTempDir(Out);
    }

    [Trait("case", "SC-split-R30-F3")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R30_F3_AFailedFfmpegRun_LeavesNoFinalFile_AndNoTempDir()
    {
        var act = () => Engine(new FailingFakeRunner(-22, "boom"), P10()).SplitAsync(Request(Input(), Cuts(5)));

        await act.Should().ThrowAsync<SplitException>().WithMessage("*ffmpeg exit -22*");
        Mp4s(Out).Should().BeEmpty();
        NoTempDir(Out);
    }

    [Trait("case", "SC-split-R30-F4")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R30_F4_APartThatRanFine_IsNotMoved_WhenALaterPartFails()
    {
        var runner = new ScriptedRunner(Seg, RunStep.Write, RunStep.Fail);
        var act = () => Engine(runner, P10()).SplitAsync(Request(Input(), Cuts(3, 6), sel: new[] { 1, 3 }));

        await act.Should().ThrowAsync<SplitException>();
        runner.CallCount.Should().Be(2);
        File.Exists(Path.Combine(Out, "clip_part01.mp4")).Should().BeFalse("a part moves only after every run succeeded");
        Mp4s(Out).Should().BeEmpty();
        NoTempDir(Out);
    }

    [Trait("case", "SC-split-R30-F5")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R30_F5_ARunnerThatThrowsAnIoError_LeavesNoFinalFile_AndNoTempDir()
    {
        // The type that comes out is decision D-4 (SC-split-R30-F6); this case pins what it leaves behind.
        var runner = new ScriptedRunner(Seg, RunStep.Throw);
        var act = () => Engine(runner, P10()).SplitAsync(Request(Input(), Cuts(3, 6), sel: new[] { 2 }));

        await act.Should().ThrowAsync<Exception>();
        runner.CallCount.Should().Be(1, "the runner was reached and threw");
        Mp4s(Out).Should().BeEmpty();
        NoTempDir(Out);
    }

    // ---- R31: the disk pre-flight, either side of its threshold ---------------------------------------------------------------

    /// <summary>R31's required space for a 1,000-byte input: 1,000 + 16 x 1,048,576 = 16,778,216 bytes.</summary>
    private const long RequiredFor1000Bytes = 1_000L + (16L * 1_048_576);

    private string ThousandByteInput() => Input(content: new string('x', 1000));

    [Trait("case", "SC-split-R31-B1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R31_B1_FreeSpaceOneByteShort_RefusesBeforeFfmpeg()
    {
        var runner = new RecordingFakeRunner();
        var act = () => Engine(runner, P10(), new FakeDiskSpaceProbe(RequiredFor1000Bytes - 1)).SplitAsync(Request(ThousandByteInput(), Cuts(5)));

        await act.Should().ThrowAsync<SplitException>().WithMessage("*Not enough space*");
        runner.Commands.Should().BeEmpty();
    }

    [Trait("case", "SC-split-R31-B2")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R31_B2_FreeSpaceExactlyTheRequirement_Splits()
    {
        var runner = new RecordingFakeRunner();
        var result = await Engine(runner, P10(), new FakeDiskSpaceProbe(RequiredFor1000Bytes)).SplitAsync(Request(ThousandByteInput(), Cuts(5)));

        runner.Commands.Should().ContainSingle();
        result.Segments.Should().HaveCount(2);
    }

    [Trait("case", "SC-split-R31-B3")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R31_B3_FreeSpaceOneByteOverTheRequirement_Splits()
    {
        var runner = new RecordingFakeRunner();
        var result = await Engine(runner, P10(), new FakeDiskSpaceProbe(RequiredFor1000Bytes + 1)).SplitAsync(Request(ThousandByteInput(), Cuts(5)));

        runner.Commands.Should().ContainSingle();
        result.Segments.Should().HaveCount(2);
    }

    [Trait("case", "SC-split-R31-S1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R31_S1_ADriveThatCannotBeMeasured_SkipsThePreflight_AndSplits()
    {
        var runner = new RecordingFakeRunner();
        var result = await Engine(runner, P10(), new ThrowingDiskSpaceProbe()).SplitAsync(Request(Input(), Cuts(5)));

        runner.Commands.Should().ContainSingle();
        result.Segments.Should().HaveCount(2);
    }

    /// <summary>The one new double: a disk-space probe that throws, the shape of <c>OutputModeTests.CountingDiskProbe</c>.</summary>
    private sealed class ThrowingDiskSpaceProbe : IDiskSpaceProbe
    {
        public long? GetAvailableFreeBytes(string driveRoot) => throw new IOException("drive not ready");
    }

    // ---- R32: the shape of the request, refused before anything is probed ---------------------------------------------------------

    [Trait("case", "SC-split-R32-F1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R32_F1_ANullInputPath_IsRefusedBeforeProbing()
    {
        var runner = new RecordingFakeRunner();
        var act = () => Engine(runner, new RejectingMediaProbe()).SplitAsync(new SplitRequest(null!, Cuts(5), Out));

        await act.Should().ThrowAsync<SplitException>().WithMessage("*Input path is empty*");
        runner.Commands.Should().BeEmpty();
    }

    [Trait("case", "SC-split-R32-F2")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R32_F2_ABlankInputPath_IsRefusedBeforeProbing()
    {
        var runner = new RecordingFakeRunner();
        var act = () => Engine(runner, new RejectingMediaProbe()).SplitAsync(new SplitRequest("   ", Cuts(5), Out));

        await act.Should().ThrowAsync<SplitException>().WithMessage("*Input path is empty*");
        runner.Commands.Should().BeEmpty();
    }

    [Trait("case", "SC-split-R32-F3")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R32_F3_AnInputPathThatIsADirectory_IsRefusedAsMissing()
    {
        var runner = new RecordingFakeRunner();
        var act = () => Engine(runner, new RejectingMediaProbe()).SplitAsync(new SplitRequest(_dir, Cuts(5), Out));

        await act.Should().ThrowAsync<SplitException>().WithMessage("*does not exist*");
        runner.Commands.Should().BeEmpty();
    }

    [Trait("case", "SC-split-R32-F4")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R32_F4_ANullOutputDir_IsRefusedBeforeProbing()
    {
        var runner = new RecordingFakeRunner();
        var act = () => Engine(runner, new RejectingMediaProbe()).SplitAsync(new SplitRequest(Input(), Cuts(5), null!));

        await act.Should().ThrowAsync<SplitException>();
        runner.Commands.Should().BeEmpty();
    }

    [Trait("case", "SC-split-R32-F5")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R32_F5_ANullCutList_IsRefusedBeforeProbing()
    {
        var runner = new RecordingFakeRunner();
        var act = () => Engine(runner, new RejectingMediaProbe()).SplitAsync(new SplitRequest(Input(), null!, Out));

        await act.Should().ThrowAsync<SplitException>().WithMessage("*No cut points*");
        runner.Commands.Should().BeEmpty();
    }

    // ---- R34, R35, R76: a run that fails, or does not produce what it should ---------------------------------------------------------

    [Trait("case", "SC-split-R34-F1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R34_F1_AFailedPerSegmentRun_CarriesTheFullStderr_AndALogWithTheCommandAndTheExitCode()
    {
        var stderr = string.Join("\n", Enumerable.Range(0, 500).Select(i => $"stderr line {i}").Append("Conversion failed!"));
        var act = () => Engine(new FailingFakeRunner(-22, stderr), P10()).SplitAsync(Request(Input(), Cuts(3, 6), sel: new[] { 2 }));

        var ex = (await act.Should().ThrowAsync<SplitException>()).Which;

        ex.FullStdErr.Should().Contain("stderr line 0").And.Contain("stderr line 499");
        ex.LogFilePath.Should().NotBeNullOrEmpty();
        File.Exists(ex.LogFilePath).Should().BeTrue();
        var log = File.ReadAllText(ex.LogFilePath!);
        log.Should().Contain("-ss").And.Contain("-22");
    }

    [Trait("case", "SC-split-R35-F1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R35_F1_AnExpectedPartThatFfmpegDidNotWrite_IsNamedInTheError()
    {
        var runner = new ScriptedRunner(Seg, RunStep.Write, RunStep.NoFile);
        var act = () => Engine(runner, P10()).SplitAsync(Request(Input(), Cuts(3, 6), sel: new[] { 1, 3 }));

        await act.Should().ThrowAsync<SplitException>().WithMessage("*was not produced by ffmpeg*");
    }

    [Trait("case", "SC-split-R76-F1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R76_F1_AMissingPart_IsFoundBeforeAnyDestinationIsTouched()
    {
        var runner = new ScriptedRunner(Seg, RunStep.Write, RunStep.NoFile);
        var act = () => Engine(runner, P10()).SplitAsync(Request(Input(), Cuts(3, 6), sel: new[] { 1, 3 }));

        await act.Should().ThrowAsync<SplitException>().WithMessage("*was not produced by ffmpeg*");
        File.Exists(Path.Combine(Out, "clip_part01.mp4")).Should().BeFalse("every produced part is verified before any destination is touched");
        File.Exists(Path.Combine(Out, "clip_part03.mp4")).Should().BeFalse();
        NoTempDir(Out);
    }

    // ---- R36: every stream is kept (real ffmpeg) ---------------------------------------------------------------------------------

    private static FfmpegBinaryLocator Locator() =>
        new(ffmpegOverride: FfmpegTestBinaries.Ffmpeg, ffprobeOverride: FfmpegTestBinaries.Ffprobe);

    private void RequireBinaries()
    {
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    /// <summary>A real engine over the bundled ffmpeg, its logs and its disk probe kept inside the test's temp dir.</summary>
    private SplitEngine RealEngine() =>
        new(new FfmpegRunner(Locator()), new MediaProbe(new FfprobeRunner(Locator())), Logs(), new FakeDiskSpaceProbe(long.MaxValue));

    private static async Task<MediaInfo> InfoOfAsync(string path)
    {
        var probed = await new MediaProbe(new FfprobeRunner(Locator())).ProbeAsync(path);
        probed.Should().BeOfType<ProbeResult.ProbeSucceeded>();
        return ((ProbeResult.ProbeSucceeded)probed).Info;
    }

    [Trait("case", "SC-split-R36-OS1")]
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task SC_split_R36_OS1_AFullSplitOfAFileWithASubtitle_KeepsTheSubtitleInEveryPart()
    {
        RequireBinaries();

        // The recipe of SmartCutExtraStreamsHeadIntegrationTests.MakeSourceAsync("subtitle"): 12 s of H.264 + AAC with a keyframe every
        // 2 s, plus one mov_text track made from a two-cue SRT.
        var plain = await SmartCutJointIntegrityTests.MakeFixtureAsync(
            _dir, "plain-subtitle.mp4", 12, 25, "-c:v", "libx264", "-g", "50", "-keyint_min", "50", "-sc_threshold", "0", "-bf", "2");
        var srt = Path.Combine(_dir, "text.srt");
        File.WriteAllText(srt, "1\n00:00:01,000 --> 00:00:03,000\nfirst line\n\n2\n00:00:05,000 --> 00:00:08,000\nsecond line\n");
        var source = Path.Combine(_dir, "subtitle.mp4");
        var made = await new FfmpegRunner(Locator()).RunAsync(
            FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(plain).Input(srt)
                .Raw("-map", "0", "-map", "1", "-c", "copy", "-c:s", "mov_text").Output(source));
        made.ExitCode.Should().Be(0, made.StdErrText);

        var result = await RealEngine().SplitAsync(Request(source, Cuts(4)));

        result.Segments.Should().HaveCount(2);
        foreach (var segment in result.Segments)
        {
            var info = await InfoOfAsync(segment.Path);
            info.HasVideo.Should().BeTrue();
            info.HasAudio.Should().BeTrue();
            info.ExtraStreams.Should().Be(1, $"the segment muxer must keep the subtitle track in {Path.GetFileName(segment.Path)}");
        }
    }

    // ---- R37: what each written part records ---------------------------------------------------------------------------------------

    [Trait("case", "SC-split-R37-OS1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R37_OS1_ACutThatSnapsLater_IsRecordedAsRequested_ActualAndSignedDelta()
    {
        var runner = new RecordingFakeRunner();
        var result = await Engine(runner, P10()).SplitAsync(Request(Input(), Cuts(3.6)));

        Arg(runner.Commands[0], "-segment_times").Should().Be("4");
        var first = result.Segments[0];
        first.Start.Should().Be(S(0));
        first.End.Should().Be(S(3.6));
        first.ActualStart.Should().Be(S(0));
        first.Delta.Should().Be(TimeSpan.Zero);
        var second = result.Segments[1];
        second.Start.Should().Be(S(3.6));
        second.End.Should().Be(S(10));
        second.ActualStart.Should().Be(S(4));
        second.Delta.Should().Be(S(0.4));
    }

    [Trait("case", "SC-split-R37-OS2")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R37_OS2_ThePlannersWarningAndTheEnginesWarning_BothSurfaceInTheResult()
    {
        var probe = new LandingInfoProbe(TwoVideoMp4Info(), K10Mp4, aim => S(Math.Floor(aim.TotalSeconds) - 1));
        var runner = new RecordingTimingRunner();

        var result = await Engine(runner, probe).SplitAsync(Request(Input("src.mp4"), Cuts(3, 6, 12), sel: new[] { 2 }));

        runner.Runs.Should().ContainSingle();
        result.Warnings.Should().HaveCount(3);
        result.Warnings.Should().ContainSingle(w => w.Contains("more than one video"));
        result.Warnings.Should().ContainSingle(w => w.Contains("outside the file bounds"));
        result.Warnings.Should().ContainSingle(w => w.Contains("Part 2 may not start on its keyframe at 3 s"));
    }

    // ---- R38: the naming pattern ---------------------------------------------------------------------------------------------------

    [Trait("case", "SC-split-R38-S1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R38_S1_AThreeDigitIndexPattern_NamesEveryPartZeroPaddedToThree()
    {
        var result = await Engine(new RecordingFakeRunner(), P10()).SplitAsync(
            Request(Input(), Cuts(3, 6), pattern: "{name}-{index:000}{ext}"));

        Mp4s(Out).Should().Equal("clip-001.mp4", "clip-002.mp4", "clip-003.mp4");
        result.Segments.Select(s => Path.GetFileName(s.Path)).Should().Equal("clip-001.mp4", "clip-002.mp4", "clip-003.mp4");
    }

    // ---- R77: the output folder is created ---------------------------------------------------------------------------------------------

    [Trait("case", "SC-split-R77-S1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R77_S1_AnOutputFolderThatDoesNotExist_IsCreatedWithItsParents()
    {
        var outDir = Path.Combine(_dir, "new", "deeper");
        await Engine(new RecordingFakeRunner(), P10()).SplitAsync(Request(Input(), Cuts(5), outDir: outDir));

        Directory.Exists(outDir).Should().BeTrue();
        Mp4s(outDir).Should().Equal("clip_part01.mp4", "clip_part02.mp4");
    }

    // ---- R58-R64: the per-part progress channel ----------------------------------------------------------------------------------------

    [Trait("case", "SC-split-R58-S1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R58_S1_PerPartProgress_AddsNoProbeAndNoFfmpegPass()
    {
        var input = Input("src.ts");

        async Task<(ProbeCountingFfprobeRunner Counts, RecordingFakeRunner Runner)> RunAsync(string outDir, IProgress<PartProgress>? partProgress)
        {
            var counts = new ProbeCountingFfprobeRunner();
            counts.ThenMetadata(ProbeCountingFfprobeRunner.MetadataJson(10));
            var runner = new RecordingFakeRunner();
            await Engine(runner, new MediaProbe(counts)).SplitAsync(Request(input, Cuts(0.9), outDir: outDir), partProgress: partProgress);
            return (counts, runner);
        }

        var withReports = await RunAsync(Path.Combine(_dir, "outA"), new CollectingProgress<PartProgress>(_ => { }));
        var without = await RunAsync(Path.Combine(_dir, "outB"), null);

        withReports.Counts.MetadataCallCount.Should().BeGreaterThan(0, "the probe did run, so equality below is not 0 == 0");
        withReports.Counts.KeyframeCallCount.Should().BeGreaterThan(0);
        withReports.Counts.MetadataCallCount.Should().Be(without.Counts.MetadataCallCount);
        withReports.Counts.KeyframeCallCount.Should().Be(without.Counts.KeyframeCallCount);
        withReports.Runner.Commands.Should().ContainSingle();
        without.Runner.Commands.Should().ContainSingle();
    }

    [Trait("case", "SC-split-R59-S1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R59_S1_TheOverallBarReadsTheSame_WithPerPartReportingOnOrOff()
    {
        var input = Input();
        var fractions = new[] { 0.25, 0.5, 0.9 };

        var overallA = new List<double>();
        await Engine(new ProgressEmittingRunner(fractions), P30()).SplitAsync(
            Request(input, Cuts(10, 20), outDir: Path.Combine(_dir, "outA")),
            progress: new CollectingProgress<double>(overallA.Add),
            partProgress: new CollectingProgress<PartProgress>(_ => { }));

        var overallB = new List<double>();
        await Engine(new ProgressEmittingRunner(fractions), P30()).SplitAsync(
            Request(input, Cuts(10, 20), outDir: Path.Combine(_dir, "outB")),
            progress: new CollectingProgress<double>(overallB.Add));

        overallA.Should().Equal(0.25, 0.5, 0.9, 1.0);
        overallB.Should().Equal(0.25, 0.5, 0.9, 1.0);
    }

    [Trait("case", "SC-split-R60-S1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R60_S1_AMuxerRunThatReportsNothing_StillMarksTheLastPartDone()
    {
        var samples = new List<PartProgress>();
        await Engine(new RecordingFakeRunner(), P30()).SplitAsync(
            Request(Input(), Cuts(10, 20)), partProgress: new CollectingProgress<PartProgress>(samples.Add));

        samples.Should().Equal(new PartProgress(3, 3, 1.0));
    }

    [Trait("case", "SC-split-R60-F1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R60_F1_AFailedMuxerRun_MarksNoPartDone()
    {
        var samples = new List<PartProgress>();
        var act = () => Engine(new FailingFakeRunner(-22, "boom"), P30()).SplitAsync(
            Request(Input(), Cuts(10, 20)), partProgress: new CollectingProgress<PartProgress>(samples.Add));

        await act.Should().ThrowAsync<SplitException>().WithMessage("*ffmpeg exit -22*");
        samples.Should().BeEmpty();
    }

    [Trait("case", "SC-split-R62-F1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R62_F1_APartThatFails_IsNeverMarkedDone_WhileTheOneBeforeItIs()
    {
        var samples = new List<PartProgress>();
        var runner = new ScriptedRunner(Seg, RunStep.Write, RunStep.Fail);
        var act = () => Engine(runner, P30()).SplitAsync(
            Request(Input(), Cuts(10, 20), sel: new[] { 1, 3 }), partProgress: new CollectingProgress<PartProgress>(samples.Add));

        await act.Should().ThrowAsync<SplitException>();
        samples.Should().Equal(new PartProgress(1, 3, 1.0));
    }

    [Trait("case", "SC-split-R63-S1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R63_S1_OnTheMuxerPath_TheRunnerGetsAReporterOnlyWhenSomeoneListens()
    {
        var input = Input();

        var silent = new RecordingTimingRunner();
        await Engine(silent, P30()).SplitAsync(Request(input, Cuts(10, 20), outDir: Path.Combine(_dir, "outA")));

        var listened = new RecordingTimingRunner();
        await Engine(listened, P30()).SplitAsync(
            Request(input, Cuts(10, 20), outDir: Path.Combine(_dir, "outB")), progress: new CollectingProgress<double>(_ => { }));

        silent.HandedProgress.Should().Equal(false);
        listened.HandedProgress.Should().Equal(true);
    }

    [Trait("case", "SC-split-R63-S2")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R63_S2_OnThePerSegmentPath_TheRunnerGetsAReporterOnlyWhenSomeoneListens()
    {
        var input = Input();

        var silent = new RecordingTimingRunner();
        await Engine(silent, P30()).SplitAsync(Request(input, Cuts(10, 20), sel: new[] { 1, 3 }, outDir: Path.Combine(_dir, "outA")));

        var listened = new RecordingTimingRunner();
        await Engine(listened, P30()).SplitAsync(
            Request(input, Cuts(10, 20), sel: new[] { 1, 3 }, outDir: Path.Combine(_dir, "outB")),
            partProgress: new CollectingProgress<PartProgress>(_ => { }));

        silent.HandedProgress.Should().Equal(false, false);
        listened.HandedProgress.Should().Equal(true, true);
    }

    [Trait("case", "SC-split-R64-S1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R64_S1_PerPartSamples_AreAllThereAndInOrder_WhenSplitAsyncReturns()
    {
        var samples = new List<PartProgress>();
        var runner = new ProgressEmittingRunner(new[] { 0.1, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 0.9 });

        await Engine(runner, P30()).SplitAsync(
            Request(Input(), Cuts(10, 20)), partProgress: new CollectingProgress<PartProgress>(samples.Add));

        // Read right after the call returns: nothing is posted to a thread that may not have run yet (SyncProgress, not Progress<T>).
        var expected = new[] { (1, 0.3), (1, 0.6), (1, 0.9), (2, 0.2), (2, 0.5), (2, 0.8), (3, 0.1), (3, 0.4), (3, 0.7), (3, 1.0) };
        samples.Should().HaveCount(expected.Length);
        for (var i = 0; i < expected.Length; i++)
        {
            samples[i].PartIndex.Should().Be(expected[i].Item1, $"sample {i}");
            samples[i].PartCount.Should().Be(3, $"sample {i}");
            samples[i].PartFraction.Should().BeApproximately(expected[i].Item2, 1e-6, $"sample {i}");
        }
    }

    // ---- R73: a folder with percent signs (real ffmpeg) ---------------------------------------------------------------------------------

    [Trait("case", "SC-split-R73-OS1")]
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task SC_split_R73_OS1_AnOutputFolderWithAPercentSign_ReceivesAPartOfASelection()
    {
        // As the ticket's case line is written: a selection of part 2 is a strict subset, so this runs the per-segment path, which takes no
        // pattern and was never affected by a percent sign. It pins that path in such a folder; the segment muxer's escape (I73) is proven
        // by LosslessBoundaryIntegrationTests (a full Split into `out 100% done`).
        RequireBinaries();
        var outDir = Path.Combine(_dir, "out 100% done");

        var result = await RealEngine().SplitAsync(Request(_fixtures.VideoOnlyPath, Cuts(3, 6), sel: new[] { 2 }, outDir: outDir));

        var segment = result.Segments.Should().ContainSingle().Subject;
        segment.Path.Should().Be(Path.Combine(outDir, "video_only_part02.mp4"));
        File.Exists(segment.Path).Should().BeTrue();
        (await InfoOfAsync(segment.Path)).HasVideo.Should().BeTrue();
        NoTempDir(outDir);
    }

    // ---- R75: where an MP4 part's seek lands -----------------------------------------------------------------------------------------------

    [Trait("case", "SC-split-R75-OS1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R75_OS1_OnlyThePartWhoseKeyframeCannotBeLandedOn_CarriesTheWarning()
    {
        // A seek aimed at 6 s lands on 5 s whatever the aim; every other aim lands on its own second.
        var probe = new LandingInfoProbe(TwoVideoMp4Info(), K10Mp4, aim => aim >= S(5) ? S(5) : S(Math.Floor(aim.TotalSeconds)));
        var runner = new RecordingTimingRunner();

        var result = await Engine(runner, probe).SplitAsync(Request(Input("src.mp4"), Cuts(3, 6), sel: new[] { 2, 3 }));

        runner.Runs.Should().HaveCount(2);
        HasPair(runner.Runs[0].Tokens, "-ss", "3").Should().BeTrue();
        HasPair(runner.Runs[0].Tokens, "-to", "3").Should().BeTrue();
        HasPair(runner.Runs[1].Tokens, "-ss", "6").Should().BeTrue();
        runner.Runs[1].Tokens.Should().NotContain("-to");
        result.Warnings.Should().HaveCount(2, "the second video is said too (I86)");
        result.Warnings.Should().ContainSingle(w => w.Contains("Part 3") && w.Contains("6 s"));
        Mp4s(Out).Should().Equal("src_part02.mp4", "src_part03.mp4");
    }

    [Trait("case", "SC-split-R75-P1")]
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SC_split_R75_P1_AnMp4WhoseStartIsNotZero_SeeksTheAnchorMinusTheFormatStart()
    {
        var keyframes = Enumerable.Range(0, 9).Select(i => S(1.5 + i)).ToList(); // 1.5, 2.5, ... 9.5
        var probe = new LandingInfoProbe(Mp4Info(formatStart: S(1.5)), keyframes, aim => aim);
        var runner = new RecordingTimingRunner();

        var result = await Engine(runner, probe).SplitAsync(Request(Input("src.mp4"), Cuts(3.5, 6.5), sel: new[] { 2 }));

        runner.Runs.Should().ContainSingle();
        HasPair(runner.Runs[0].Tokens, "-ss", "1.998").Should().BeTrue("2 ms before 3.5 s, minus the format start of 1.5 s");
        HasPair(runner.Runs[0].Tokens, "-t", "2.999998").Should().BeTrue("to 2 ms before 6.5 s");
        runner.Runs[0].TotalDuration.Should().Be(S(3));
        result.Warnings.Should().BeEmpty();
    }

    // T-280: the END of an end-only Exact cut of a burst-style MP4 (a screen recording: bursts of 30 frames at 0, 10 and 20 s, nothing in
    // between), the end in the idle stretch after the burst at 10 s. Before T-280 the concat wrote 32 frames (2 of the next burst), the
    // picture 9.07 s after the sound, 10.6 s of sound and a 19.1 s file. Now: the burst's 30 frames, picture and sound from 0, the sound
    // 1.5 s shown and stored, the file 1.516 s; the same on the .mov remux.
    [Trait("case", "SC-split-R75-B1")]
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".mp4")]
    [InlineData(".mov")]
    public async Task SC_split_R75_B1_AnEndOnlyExactCutOfABurstStyleFile_KeepsExactlyItsFramesAndItsSound(string extension)
    {
        RequireBinaries();
        var mp4 = await LosslessBoundaryFixtures.MakeBurstAsync(_dir, "burst300.mp4");
        var src = mp4;
        if (extension == ".mov")
        {
            src = Path.Combine(_dir, "burst300.mov");
            var remux = await new FfmpegRunner(Locator()).RunAsync(
                FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(mp4).Raw("-map", "0", "-c", "copy").Output(src));
            remux.ExitCode.Should().Be(0, remux.StdErrText);
        }

        var source = await EndTrimOracle.ReadSourceAsync(src, _dir);
        var dest = Path.Combine(Out, "burst_cut" + extension);

        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), new MediaProbe(new FfprobeRunner(Locator())))
            .CutAsync(src, S(10), S(11.5), dest);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        result.EffectiveStart.Should().Be(S(10));
        var verdict = await EndTrimOracle.CheckAsync(source, dest, 10, 11.5, _dir, _output.WriteLine);
        verdict.Passes.Should().BeTrue(verdict.Describe());
        verdict.Frames.Should().Be(30);
        NoTempDir(Out);
    }
}
