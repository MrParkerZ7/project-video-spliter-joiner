using FluentAssertions;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests.Scenario;

/// <summary>
/// T-266 (G-060, SPEC-016): the 8 scenario cases of error reporting. The classifier (<see cref="FfmpegErrorMapper"/>), the record
/// (<see cref="UserFacingError"/>) and the log writer (<see cref="ErrorLogWriter"/>) are each pure or one-unit code with their own unit
/// tests; what none of them proves is how they behave <b>together with the engines that call them</b>. Three rules only hold across
/// units: an exit code of -28 with a benign tail reaches the user as <see cref="ErrorCategory.DiskFull"/> through the real
/// <see cref="SplitEngine"/>'s message and the real <see cref="BulkTrimEngine"/>'s exit-code parse (R12, the T-035 / G-010 regression);
/// a failed log write is a normal outcome on the split and join paths (R44); and exactly one log is written per failed ffmpeg run,
/// labelled <c>split-</c> or <c>join-</c>, and none on the frame-exact path (R45).
///
/// <para>Every case drives <see cref="IBulkTrimEngine.RunAsync"/>, <see cref="SplitEngine.SplitAsync"/> or
/// <see cref="JoinEngine.JoinAsync"/> over the real collaborators, with fakes only at the ffmpeg, ffprobe and disk-space boundary
/// (the doubles the existing tests use: <see cref="FailingFakeRunner"/>, <see cref="RecordingFakeRunner"/>, <see cref="FakeProbe"/>,
/// <see cref="FixedInfoProbe"/> and <see cref="FakeDiskSpaceProbe"/>), and reads the public <see cref="UserFacingError"/>,
/// <see cref="SplitException"/>, <see cref="JoinResult"/> and the files in the test's own log folder. The log writer always points
/// into this test's folder, never into <c>%LOCALAPPDATA%</c>.</para>
///
/// <para>Each test carries <c>[Trait("case", id)]</c> and <c>[Trait("serves-spec", "SPEC-016")]</c>, and its name starts with the case
/// id. No assertion depends on the clock or on randomness: <see cref="Guid"/> names the temp folder, and a log's name is matched by pattern,
/// never by its stamp (the engine stamps it from the clock).</para>
/// </summary>
public sealed class ErrorReportingScenarioTests : IDisposable
{
    /// <summary>Grid10: a keyframe every second, 0 to 10 s.</summary>
    private static readonly IReadOnlyList<TimeSpan> Grid10 = Enumerable.Range(0, 11).Select(i => S(i)).ToList();

    /// <summary>Grid4s: a keyframe every 4 s, 0 to 60 s.</summary>
    private static readonly IReadOnlyList<TimeSpan> Grid4s = Enumerable.Range(0, 16).Select(i => S(i * 4)).ToList();

    /// <summary>H264Aac: a 60 s 1080p H.264 and AAC MP4, the shape the frame-exact route can reproduce (as in the SPEC-002 scenario class).</summary>
    private static readonly MediaInfo H264Aac = new(
        S(60),
        "mov,mp4,m4a,3gp,3g2,mj2",
        new[] { new StreamInfo(0, "h264", "video", 1920, 1080, "yuv420p", null, null, "1/12800") },
        new[] { new StreamInfo(1, "aac", "audio", null, null, null, 48000, 2, "1/48000") });

    /// <summary>Clip5s: a 5 s H.264 and AAC clip, the same as <c>JoinEngineUnitTests.CompatibleClip()</c>.</summary>
    private static readonly MediaInfo Clip5s = new(
        S(5),
        "mp4",
        new[] { new StreamInfo(0, "h264", "video", 1920, 1080, "yuv420p", null, null, "1/30") },
        new[] { new StreamInfo(1, "aac", "audio", null, null, null, 48000, 2, "1/48000") });

    /// <summary>A stderr tail that matches no classifier signature: only the exit code can classify it.</summary>
    private const string BenignTail = "[mpegts @ 0000020c] start time for stream 1 is not set in estimate_timings_from_pts";

    private const string Banner = "---- ffmpeg stderr (full) ----";
    private const string CommandLine = "Command   : ffmpeg -hide_banner -nostdin ";

    private readonly string _dir;

    public ErrorReportingScenarioTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsj-sc-err-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    // ---- The fixtures the case lines name ----------------------------------------------------------------------------------

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private string P(string name) => Path.Combine(_dir, name);

    /// <summary>A placeholder media file in the test's folder, holding <c>src</c>.</summary>
    private string Src(string name)
    {
        var path = P(name);
        File.WriteAllText(path, "src");
        return path;
    }

    /// <summary>A row: the kept middle runs from <paramref name="intro"/> to <paramref name="outro"/> seconds; <c>clip_trimmed.mp4</c> beside it is the desired output.</summary>
    private BulkTrimItem Row(string input, double intro, double? outro)
        => new(input, S(intro), outro is { } o ? S(o) : null, P(Path.GetFileNameWithoutExtension(input) + "_trimmed" + Path.GetExtension(input)));

    /// <summary>
    /// The bulk stack of the ticket's Design: the real split engine (its log writer pointing at <paramref name="logDir"/>, a disk that
    /// always has room), the real request builder over the same probe, and the real bulk runner; <paramref name="smartCut"/> only for the
    /// frame-exact route.
    /// </summary>
    private static BulkTrimEngine Bulk(IFfmpegRunner runner, IMediaProbe probe, string logDir, ISmartCutEngine? smartCut = null)
    {
        var split = new SplitEngine(runner, probe, new ErrorLogWriter(logDir), new FakeDiskSpaceProbe(long.MaxValue));
        return new BulkTrimEngine(split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue), smartCut);
    }

    /// <summary>A blocked log folder: a regular file holds the path, so <c>Directory.CreateDirectory</c> fails and the writer returns null.</summary>
    private string BlockedLogs()
    {
        var path = P("logs-blocked");
        File.WriteAllText(path, "x");
        return path;
    }

    /// <summary>The files in a log folder; an absent folder counts as holding none (the engines call the writer only after a failed run, and the writer then creates the folder).</summary>
    private static string[] LogFiles(string logDir) => Directory.Exists(logDir) ? Directory.GetFiles(logDir) : Array.Empty<string>();

    // ---- R12: exit code -28 alone is DiskFull, through the real engines -------------------------------------------------------------

    [Trait("case", "SC-errors-R12-S1")]
    [Trait("serves-spec", "SPEC-016")]
    [Fact]
    public async Task SC_errors_R12_S1_Exit28_WithABenignTail_IsDiskFull_ThroughTheBulkPath()
    {
        var engine = Bulk(new FailingFakeRunner(-28, BenignTail), new FakeProbe(S(10), Grid10), P("logs"));

        var batch = await engine.RunAsync(new[] { Row(Src("clip.mp4"), 2, 8) }, new BulkTrimOptions());

        var row = batch.Items[0];
        row.Outcome.Should().Be(ItemOutcome.Failed);
        row.Error.Should().NotBeNull();
        row.Error!.Category.Should().Be(ErrorCategory.DiskFull, "exit code -28 (ENOSPC) classifies on its own, even when the tail names no space problem");
        row.Error.Message.Should().Be("Not enough space to write the output — free up space or choose another output folder.");
        row.Error.Hint.Should().Be("Free up space on the output drive, or choose a different output folder.");
        row.Error.Message.Should().NotContain("start time for stream", "the benign tail is not surfaced as the failure text");
        row.Error.FullText.Should().Be(BenignTail);
    }

    [Trait("case", "SC-errors-R12-F1")]
    [Trait("serves-spec", "SPEC-016")]
    [Fact]
    public async Task SC_errors_R12_F1_Exit1_WithTheSameBenignTail_IsUnknown_ThroughTheBulkPath()
    {
        var engine = Bulk(new FailingFakeRunner(1, BenignTail), new FakeProbe(S(10), Grid10), P("logs"));

        var batch = await engine.RunAsync(new[] { Row(Src("clip.mp4"), 2, 8) }, new BulkTrimOptions());

        var row = batch.Items[0];
        row.Outcome.Should().Be(ItemOutcome.Failed);
        row.Error.Should().NotBeNull();
        row.Error!.Category.Should().Be(ErrorCategory.Unknown, "the same tail with another exit code matches no signature");
        row.Error.Message.Should().Be("The operation failed (exit code 1).");
        row.Error.Hint.Should().Be("See the details for the raw output from ffmpeg.");
        row.Error.FullText.Should().Be(BenignTail);
    }

    [Trait("case", "SC-errors-R12-S2")]
    [Trait("serves-spec", "SPEC-016")]
    [Fact]
    public async Task SC_errors_R12_S2_Exit28_WithABenignTail_IsShortOfSpace_ThroughTheJoinPath()
    {
        var engine = new JoinEngine(
            new FailingFakeRunner(-28, BenignTail), new FixedInfoProbe(Clip5s, Array.Empty<TimeSpan>()), new ErrorLogWriter(P("logs")),
            new FakeDiskSpaceProbe(long.MaxValue));

        var result = await engine.JoinAsync(new JoinRequest(new[] { Src("a.mp4"), Src("b.mp4") }, P("joined.mp4")));

        result.Success.Should().BeFalse();
        result.Refusal!.Mismatches.Should().ContainSingle().Which.Field.Should().Be("disk_space", "exit code -28 classifies on its own");
        result.FullStdErr.Should().Be(BenignTail);
        LogFiles(P("logs")).Should().ContainSingle();
        File.Exists(P("joined.mp4")).Should().BeFalse();
    }

    // ---- R44: a failed log write is a normal outcome ----------------------------------------------------------------------------------

    [Trait("case", "SC-errors-R44-F1")]
    [Trait("serves-spec", "SPEC-016")]
    [Fact]
    public async Task SC_errors_R44_F1_ABlockedLogFolder_StillSurfacesTheFailure_WithNoLogPath_OnTheSplitPath()
    {
        const string tail = "[out#0/mp4 @ 000001] Error writing trailer: No space left on device";
        var blocked = BlockedLogs();
        var engine = Bulk(new FailingFakeRunner(1, tail), new FakeProbe(S(10), Grid10), blocked);

        var batch = await engine.RunAsync(new[] { Row(Src("clip.mp4"), 2, 8) }, new BulkTrimOptions());

        var row = batch.Items[0];
        row.Outcome.Should().Be(ItemOutcome.Failed);
        row.Error.Should().NotBeNull();
        row.Error!.Category.Should().Be(ErrorCategory.DiskFull, "the failure is still classified and reported");
        row.Error.LogFilePath.Should().BeNull("the log could not be written");
        row.Error.HasLogFile.Should().BeFalse();
        row.Error.CopyText.Should().NotContain("Full log:");
        row.Error.FullText.Should().Be(tail);
        File.Exists(blocked).Should().BeTrue("the blocking file is untouched");
        File.ReadAllText(blocked).Should().Be("x");
    }

    [Trait("case", "SC-errors-R44-F2")]
    [Trait("serves-spec", "SPEC-016")]
    [Fact]
    public async Task SC_errors_R44_F2_ABlockedLogFolder_StillSurfacesTheFailure_WithNoLogPath_OnTheJoinPath()
    {
        const string tail = "[concat @ 000001] Impossible to open 'b.mp4'";
        var engine = new JoinEngine(new FailingFakeRunner(1, tail), new FixedInfoProbe(Clip5s, Array.Empty<TimeSpan>()), new ErrorLogWriter(BlockedLogs()));

        var result = await engine.JoinAsync(new JoinRequest(new[] { Src("a.mp4"), Src("b.mp4") }, P("joined.mp4")));

        result.Success.Should().BeFalse();
        result.LogFilePath.Should().BeNull("the log could not be written, and that never aborts the failing run");
        result.FullStdErr.Should().Be(tail);
        File.Exists(P("joined.mp4")).Should().BeFalse("no output is left behind by a failed join");
    }

    // ---- R45: exactly one log per failed ffmpeg run on the two logged paths, none on the frame-exact path -----------------------------

    [Trait("case", "SC-errors-R45-S1")]
    [Trait("serves-spec", "SPEC-016")]
    [Fact]
    public async Task SC_errors_R45_S1_AFailedSplit_WritesExactlyOneSplitLog_WithTheCommandAndTheFullStderr()
    {
        const string tail = "boom: Invalid data found when processing input";
        var engine = new SplitEngine(new FailingFakeRunner(1, tail), new FakeProbe(S(10), Grid10), new ErrorLogWriter(P("logs")), new FakeDiskSpaceProbe(long.MaxValue));

        var act = async () => await engine.SplitAsync(new SplitRequest(Src("clip.mp4"), new[] { S(5) }, P("out")));

        var ex = (await act.Should().ThrowAsync<SplitException>()).Which;
        var logs = LogFiles(P("logs"));
        logs.Should().HaveCount(1, "exactly one log per failed ffmpeg run");
        Path.GetFileName(logs[0]).Should().MatchRegex("^split-[0-9]{8}-[0-9]{6}[.]log$", "the split path labels its log 'split-'");
        ex.LogFilePath.Should().Be(logs[0]);
        var text = File.ReadAllText(logs[0]);
        text.Should().Contain(CommandLine, "the log records the reconstructed ffmpeg command");
        var bannerAt = text.IndexOf(Banner, StringComparison.Ordinal);
        bannerAt.Should().BeGreaterThanOrEqualTo(0, "the log carries the full-stderr banner");
        text.IndexOf(tail, bannerAt, StringComparison.Ordinal).Should().BeGreaterThan(bannerAt, "the full stderr follows the banner");
    }

    [Trait("case", "SC-errors-R45-F1")]
    [Trait("serves-spec", "SPEC-016")]
    [Fact]
    public async Task SC_errors_R45_F1_ASuccessfulSplit_WritesNoLog()
    {
        var engine = new SplitEngine(new RecordingFakeRunner(), new FakeProbe(S(10), Grid10), new ErrorLogWriter(P("logs")), new FakeDiskSpaceProbe(long.MaxValue));

        var result = await engine.SplitAsync(new SplitRequest(Src("clip.mp4"), new[] { S(5) }, P("out")));

        result.Segments.Should().HaveCount(2, "precondition: the split ran to its end");
        LogFiles(P("logs")).Should().BeEmpty("a log is written only for a failed run");
    }

    [Trait("case", "SC-errors-R45-S2")]
    [Trait("serves-spec", "SPEC-016")]
    [Fact]
    public async Task SC_errors_R45_S2_AFailedJoin_WritesExactlyOneJoinLog_WithTheCommand()
    {
        var engine = new JoinEngine(
            new FailingFakeRunner(1, "[concat @ 000001] Impossible to open 'b.mp4'"),
            new FixedInfoProbe(Clip5s, Array.Empty<TimeSpan>()),
            new ErrorLogWriter(P("logs")));

        var result = await engine.JoinAsync(new JoinRequest(new[] { Src("a.mp4"), Src("b.mp4") }, P("joined.mp4")));

        result.Success.Should().BeFalse();
        var logs = LogFiles(P("logs"));
        logs.Should().HaveCount(1, "exactly one log per failed ffmpeg run");
        Path.GetFileName(logs[0]).Should().MatchRegex("^join-[0-9]{8}-[0-9]{6}[.]log$", "the join path labels its log 'join-'");
        result.LogFilePath.Should().Be(logs[0]);
        File.ReadAllText(logs[0]).Should().Contain(CommandLine, "the log records the reconstructed ffmpeg command");
    }

    [Trait("case", "SC-errors-R45-S3")]
    [Trait("serves-spec", "SPEC-016")]
    [Fact]
    public async Task SC_errors_R45_S3_AFailedFrameExactRun_WritesNoLog_AndGivesNoLogPath()
    {
        var runner = new FailingFakeRunner(1, "Unknown encoder 'libx264'");
        var probe = new FixedInfoProbe(H264Aac, Grid4s);
        var engine = Bulk(runner, probe, P("logs"), new SmartCutEngine(runner, probe));

        var batch = await engine.RunAsync(new[] { Row(Src("clip.mp4"), 5, null) }, new BulkTrimOptions(Precision: CutPrecision.Exact));

        var row = batch.Items[0];
        row.Outcome.Should().Be(ItemOutcome.Failed);
        row.Error.Should().NotBeNull();
        row.Error!.Category.Should().Be(ErrorCategory.Unknown);
        row.Error.Message.Should().Be("Exact cut failed while re-encoding the leading fragment of 'clip.mp4'.");
        row.Error.RawTail.Should().BeEmpty();
        row.Error.LogFilePath.Should().BeNull("the frame-exact engine has no log writer");
        row.Error.HasLogFile.Should().BeFalse();
        // The frame-exact engine has no log writer to spy on, so this guards one regression only: a silent fall back to the lossless
        // path, which would write a 'split-' log (and would already have failed the classification and message assertions above).
        LogFiles(P("logs")).Should().BeEmpty("no log is written on the frame-exact path");
        File.Exists(P("clip_trimmed.mp4")).Should().BeFalse("a failed frame-exact run leaves no output");
        Directory.GetDirectories(_dir, ".vsj-smartcut-*").Should().BeEmpty("the engine sweeps its temp folder");
    }
}
