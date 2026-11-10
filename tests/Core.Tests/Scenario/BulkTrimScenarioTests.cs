using FluentAssertions;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests.Scenario;

/// <summary>
/// T-255 (G-060, SPEC-002): the 13 scenario cases of the bulk trim engine. The unit tests prove each piece alone (the runner over a
/// fake split engine and a fake request builder, the builder, the replacer, the split engine's safety); what none of them proves is
/// the <b>chain</b>: a row going through the real <see cref="BulkTrimEngine"/> into the real <see cref="KeptMiddleRequestBuilder"/>
/// (with <c>KeptSegmentSelector</c> and <c>SplitPlanner</c>), the real <see cref="SplitEngine"/> or <see cref="SmartCutEngine"/>, and the
/// real <see cref="OriginalReplacer"/>, with fakes only at the ffmpeg, ffprobe and disk-space boundary.
///
/// <para>Every case drives <see cref="IBulkTrimEngine.RunAsync"/> and reads only the public <see cref="BatchResult"/>, the files on disk
/// and what the runner double recorded: the planner's no-op rule reaching a Skipped row (R7), the collision-resolved path and the
/// overwrite flag reaching the real split engine (R11), a probe failure and a failed ffmpeg run reaching the ledger with their mapped
/// error (R13, R30), a cancel sweeping the real engine's temp (R17, R60), and the replace-the-original route, lossless and frame-exact,
/// landing on the user's master or never touching it (R39, R41, R53).</para>
///
/// <para>Each test carries <c>[Trait("case", id)]</c> and <c>[Trait("serves-spec", "SPEC-002")]</c>, and its name starts with the case id.
/// Nothing depends on the clock or on randomness: the temp-folder names come from <see cref="Guid"/> and are matched by pattern only.</para>
/// </summary>
public sealed class BulkTrimScenarioTests : IDisposable
{
    /// <summary>Grid10: a keyframe every second, 0 to 10 s.</summary>
    private static readonly IReadOnlyList<TimeSpan> Grid10 = Enumerable.Range(0, 11).Select(i => S(i)).ToList();

    /// <summary>TsGrid: a TS whose first keyframe is not at 0 (1.466667 s), then one a second, nine in all.</summary>
    private static readonly IReadOnlyList<TimeSpan> TsGrid = Enumerable.Range(0, 9).Select(i => S(1.466667 + i)).ToList();

    /// <summary>Grid4s: a keyframe every 4 s, 0 to 60 s.</summary>
    private static readonly IReadOnlyList<TimeSpan> Grid4s = Enumerable.Range(0, 16).Select(i => S(i * 4)).ToList();

    /// <summary>H264Aac: a 60 s 1080p H.264 and AAC MP4, the shape of <c>SmartCutTests.H264Aac()</c>, which the exact route can reproduce.</summary>
    private static readonly MediaInfo H264Aac = new(
        S(60),
        "mov,mp4,m4a,3gp,3g2,mj2",
        new[] { new StreamInfo(0, "h264", "video", 1920, 1080, "yuv420p", null, null, "1/12800") },
        new[] { new StreamInfo(1, "aac", "audio", null, null, null, 48000, 2, "1/48000") });

    private readonly string _dir;

    public BulkTrimScenarioTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsj-sc-bulk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    // ---- The fixtures the case lines name ----------------------------------------------------------------------------------

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private string P(string name) => Path.Combine(_dir, name);

    /// <summary>A source file in the test's folder, holding <paramref name="text"/> (<c>src</c> unless a case names other text).</summary>
    private string Src(string name, string text = "src")
    {
        var path = P(name);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>A row: <c>&lt;stem&gt;_trimmed&lt;ext&gt;</c> beside its input is the desired output unless a case names another.</summary>
    private static BulkTrimItem Row(string input, double intro, double? outro)
        => new(
            input,
            S(intro),
            outro is { } o ? S(o) : null,
            Path.Combine(Path.GetDirectoryName(input)!, Path.GetFileNameWithoutExtension(input) + "_trimmed" + Path.GetExtension(input)));

    /// <summary>
    /// The stack of the ticket's Design: the real split engine (its log writer pointing into the test's own folder, a disk that always
    /// has room, the disposer when a case gives one), the real request builder over the same probe, and the real bulk runner.
    /// </summary>
    private BulkTrimEngine Stack(IFfmpegRunner runner, IMediaProbe probe, IOriginalDisposer? disposer = null, ISmartCutEngine? smartCut = null)
    {
        var logs = new ErrorLogWriter(Path.Combine(_dir, "logs"));
        var split = disposer is null
            ? new SplitEngine(runner, probe, logs, new FakeDiskSpaceProbe(long.MaxValue))
            : new SplitEngine(runner, probe, logs, new FakeDiskSpaceProbe(long.MaxValue), disposer);
        return new BulkTrimEngine(split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue), smartCut, disposer);
    }

    /// <summary>The number of seconds that follows <paramref name="flag"/> (<c>-ss</c>, <c>-to</c>) in a command's tokens.</summary>
    private static double SecondsAfter(IReadOnlyList<string> tokens, string flag)
    {
        var list = tokens.ToList();
        return double.Parse(list[list.IndexOf(flag) + 1], System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>No engine temp folder (<c>.vsj-split-*</c>, <c>.vsj-smartcut-*</c>) is left in the test's folder.</summary>
    private void NoTempDir(string pattern) =>
        Directory.GetDirectories(_dir, pattern).Should().BeEmpty("the engine sweeps its temp folder in a finally, whatever the run ends as");

    // ---- R1: a bulk trim is one per-segment stream copy, never the muxer or an encoder ---------------------------------------------

    [Trait("case", "SC-bulk-trim-R1-S1")]
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task SC_bulk_trim_R1_S1_ThreeRows_EachRunAsOneStreamCopyCommand_WithNoMuxerAndNoEncoder()
    {
        var runner = new RecordingFakeRunner();
        var engine = Stack(runner, new FakeProbe(S(10), Grid10));
        var items = new[] { Row(Src("a.mp4"), 2, 8), Row(Src("b.mp4"), 2, 8), Row(Src("c.mp4"), 2, 8) };

        var batch = await engine.RunAsync(items, new BulkTrimOptions());

        batch.Outcome.Should().Be(BatchOutcome.Completed);
        batch.Items.Should().HaveCount(3).And.OnlyContain(r => r.Outcome == ItemOutcome.Done);
        runner.Commands.Should().HaveCount(3, "one ffmpeg command per row, never one for the whole batch");
        foreach (var tokens in runner.Commands)
        {
            SplitArgsBuilder.SatisfiesCopyInvariant(tokens).Should().BeTrue();
            tokens.Should().Contain("-ss").And.Contain("-to", "an interior kept segment is cut at both ends");
            SecondsAfter(tokens, "-ss").Should().BeApproximately(2, 0.001, "the kept middle starts at the intro's 2 s, not at the first part");
            SecondsAfter(tokens, "-to").Should().BeApproximately(6, 0.001, "and runs the 6 s on to the outro's 8 s");
            tokens.Should().NotContain("segment", "the segment muxer is for a whole Split, never a bulk row");
            tokens.Intersect(SplitArgsBuilder.ForbiddenEncoderTokens, StringComparer.OrdinalIgnoreCase).Should().BeEmpty();
        }

        foreach (var name in new[] { "a_trimmed.mp4", "b_trimmed.mp4", "c_trimmed.mp4" })
        {
            File.ReadAllText(P(name)).Should().Be("seg", name);
        }
    }

    // ---- R7: a trim that removes nothing is a Skipped row, not a Failed one --------------------------------------------------------

    [Trait("case", "SC-bulk-trim-R7-S1")]
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task SC_bulk_trim_R7_S1_AnIntroThatSnapsToZero_WithNoOutro_IsASkippedRow_AndNoFfmpegRuns()
    {
        var runner = new RecordingFakeRunner();
        var engine = Stack(runner, new FakeProbe(S(10), Grid10));

        var batch = await engine.RunAsync(new[] { Row(Src("clip.mp4"), 0.3, null) }, new BulkTrimOptions());

        var row = batch.Items.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(ItemOutcome.Skipped);
        row.Warnings.Should().BeEmpty();
        row.Error.Should().BeNull();
        row.OutputPath.Should().BeNull();
        runner.Commands.Should().BeEmpty();
        File.Exists(P("clip_trimmed.mp4")).Should().BeFalse();
        batch.Outcome.Should().Be(BatchOutcome.CompletedWithFailures);
    }

    [Trait("case", "SC-bulk-trim-R7-S2")]
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task SC_bulk_trim_R7_S2_ATsIntroSnappingOntoTheFirstKeyframe_WithNoOutro_IsASkippedRow()
    {
        var runner = new RecordingFakeRunner();
        var engine = Stack(runner, new FakeProbe(S(10), TsGrid));

        var batch = await engine.RunAsync(new[] { Row(Src("clip.mp4"), 1.8, null) }, new BulkTrimOptions());

        var row = batch.Items.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(ItemOutcome.Skipped, "1.8 s is nearest the first keyframe, 1.466667 s, which is the start of the file for a cut");
        row.Warnings.Should().BeEmpty();
        row.Error.Should().BeNull();
        runner.Commands.Should().BeEmpty();
        File.Exists(P("clip_trimmed.mp4")).Should().BeFalse();
        batch.Outcome.Should().Be(BatchOutcome.CompletedWithFailures);
    }

    [Trait("case", "SC-bulk-trim-R7-F1")]
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task SC_bulk_trim_R7_F1_ATsIntroPastTheFirstKeyframe_IsNotASkip_ItIsCutToTheEndOfTheFile()
    {
        var runner = new RecordingFakeRunner();
        var engine = Stack(runner, new FakeProbe(S(10), TsGrid));

        var batch = await engine.RunAsync(new[] { Row(Src("clip.mp4"), 3.5, null) }, new BulkTrimOptions());

        var row = batch.Items.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(ItemOutcome.Done, "3.5 s snaps to 3.466667 s, which is not the first keyframe");
        row.OutputPath.Should().Be(Path.GetFullPath(P("clip_trimmed.mp4")));
        var command = runner.Commands.Should().ContainSingle().Subject;
        command.Should().Contain("-ss");
        command.Should().NotContain("-to", "the kept segment runs to the end of the file");
        File.ReadAllText(P("clip_trimmed.mp4")).Should().Be("seg");
        batch.Outcome.Should().Be(BatchOutcome.Completed);
    }

    // ---- R11: the collision-resolved path and the overwrite flag reach the real split engine ---------------------------------------

    [Trait("case", "SC-bulk-trim-R11-S1")]
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task SC_bulk_trim_R11_S1_AnExistingOutput_UnderAutoSuffix_IsLeftAlone_AndTheRowLandsOnTheNextFreeName()
    {
        var runner = new RecordingFakeRunner();
        var engine = Stack(runner, new FakeProbe(S(10), Grid10));
        var clip = Src("clip.mp4");
        Src("clip_trimmed.mp4", "old");

        var batch = await engine.RunAsync(new[] { Row(clip, 2, 8) }, new BulkTrimOptions(CollisionPolicy.AutoSuffix));

        var row = batch.Items.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(ItemOutcome.Done);
        row.OutputPath.Should().Be(Path.GetFullPath(P("clip_trimmed_2.mp4")));
        File.ReadAllText(P("clip_trimmed_2.mp4")).Should().Be("seg");
        File.ReadAllText(P("clip_trimmed.mp4")).Should().Be("old", "the file that was already there is not touched");
        runner.Commands.Should().ContainSingle();
    }

    [Trait("case", "SC-bulk-trim-R11-S2")]
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task SC_bulk_trim_R11_S2_AnExistingOutput_UnderOverwrite_IsReplacedByTheRow()
    {
        var runner = new RecordingFakeRunner();
        var engine = Stack(runner, new FakeProbe(S(10), Grid10));
        var clip = Src("clip.mp4");
        Src("clip_trimmed.mp4", "old");

        var batch = await engine.RunAsync(new[] { Row(clip, 2, 8) }, new BulkTrimOptions(CollisionPolicy.Overwrite));

        var row = batch.Items.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(ItemOutcome.Done);
        row.Error.Should().BeNull();
        row.OutputPath.Should().Be(Path.GetFullPath(P("clip_trimmed.mp4")));
        File.ReadAllText(P("clip_trimmed.mp4")).Should().Be("seg", "the overwrite flag reached the split engine, which replaced the file");
        File.Exists(P("clip_trimmed_2.mp4")).Should().BeFalse();
    }

    // ---- R13: a probe failure is a Failed row with the builder's message ------------------------------------------------------------

    [Trait("case", "SC-bulk-trim-R13-F1")]
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task SC_bulk_trim_R13_F1_AProbeFailure_IsAFailedRow_WithTheCannotTrimMessage_AndNoFfmpegRun()
    {
        var runner = new RecordingFakeRunner();
        var engine = Stack(runner, new FailingMediaProbe("not a media file"));
        var item = Row(Src("clip.mp4"), 2, 8);

        var batch = await engine.RunAsync(new[] { item }, new BulkTrimOptions());

        var row = batch.Items.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(ItemOutcome.Failed);
        row.Error.Should().NotBeNull();
        row.Error!.Category.Should().Be(ErrorCategory.Unknown);
        row.Error.Message.Should().Be($"Cannot trim '{item.InputPath}': not a media file");
        row.Error.RawTail.Should().BeEmpty();
        row.Error.LogFilePath.Should().BeNull("no ffmpeg ran, so no log was written");
        runner.Commands.Should().BeEmpty();
        File.Exists(P("clip_trimmed.mp4")).Should().BeFalse();
        batch.Outcome.Should().Be(BatchOutcome.CompletedWithFailures);
    }

    // ---- R17: a cancel stops the batch, and the real engine sweeps its temp -------------------------------------------------------

    [Trait("case", "SC-bulk-trim-R17-T1")]
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task SC_bulk_trim_R17_T1_ACancelInsideTheFirstRow_MarksItCancelled_TheNextNotStarted_AndLeavesNothingBehind()
    {
        var cts = new CancellationTokenSource();
        var engine = Stack(new CancellingFakeRunner(cts), new FakeProbe(S(10), Grid10));
        var items = new[] { Row(Src("a.mp4"), 2, 8), Row(Src("b.mp4"), 2, 8) };

        var batch = await engine.RunAsync(items, new BulkTrimOptions(), null, cts.Token);

        batch.Outcome.Should().Be(BatchOutcome.Cancelled);
        batch.Items.Select(r => r.Outcome).Should().Equal(ItemOutcome.Cancelled, ItemOutcome.NotStarted);
        batch.Items.Should().OnlyContain(r => r.Error == null && r.OutputPath == null);
        File.Exists(P("a_trimmed.mp4")).Should().BeFalse();
        File.Exists(P("b_trimmed.mp4")).Should().BeFalse();
        NoTempDir(".vsj-split-*");
        var logs = P("logs");
        (Directory.Exists(logs) ? Directory.GetFiles(logs) : Array.Empty<string>()).Should().BeEmpty("a cancel is not a failure, so no log is written");
        File.ReadAllText(P("a.mp4")).Should().Be("src");
        File.ReadAllText(P("b.mp4")).Should().Be("src");
    }

    // ---- R30: a failed ffmpeg run reaches the ledger as a categorized error, with the log path and the full text ----------------

    [Trait("case", "SC-bulk-trim-R30-F1")]
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task SC_bulk_trim_R30_F1_AnFfmpegRunThatFillsTheDisk_IsAFailedRow_MappedToDiskFull_WithTheLogAndTheFullText()
    {
        const string stderr = "[out#0/mp4 @ 000001] Error writing trailer: No space left on device";
        var engine = Stack(new FailingFakeRunner(1, stderr), new FakeProbe(S(10), Grid10));

        var batch = await engine.RunAsync(new[] { Row(Src("clip.mp4"), 2, 8) }, new BulkTrimOptions());

        var row = batch.Items.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(ItemOutcome.Failed);
        row.Error.Should().NotBeNull();
        row.Error!.Category.Should().Be(ErrorCategory.DiskFull);
        row.Error.Message.Should().Be("Not enough space to write the output — free up space or choose another output folder.");
        row.Error.Hint.Should().Be("Free up space on the output drive, or choose a different output folder.");
        row.Error.FullText.Should().Be(stderr);
        var logFile = Directory.GetFiles(P("logs")).Should().ContainSingle().Subject;
        row.Error.LogFilePath.Should().Be(logFile);
        File.Exists(P("clip_trimmed.mp4")).Should().BeFalse();
        batch.Outcome.Should().Be(BatchOutcome.CompletedWithFailures);
    }

    // ---- R39, R41: the replace-the-original route lands on the master with a backup, and only for that destination -----------------

    [Trait("case", "SC-bulk-trim-R39-S1")]
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task SC_bulk_trim_R39_S1_ReplaceOriginal_LandsOnTheOriginal_WithABackup_AndFfmpegNeverWritesToIt()
    {
        var runner = new RecordingFakeRunner();
        var engine = Stack(runner, new FakeProbe(S(10), Grid10), new KeepOriginalBackupDisposer());
        var clip = Src("clip.mp4", "original-bytes");

        var batch = await engine.RunAsync(new[] { Row(clip, 2, 8) }, new BulkTrimOptions(Output: OutputMode.ReplaceOriginal));

        var row = batch.Items.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(ItemOutcome.Done);
        row.OutputPath.Should().Be(Path.GetFullPath(clip));
        File.ReadAllText(clip).Should().Be("seg", "the kept segment now sits where the original was");
        File.ReadAllText(clip + OriginalReplacer.BackupSuffix).Should().Be("original-bytes", "the replaced bytes are kept under the backup name");
        File.Exists(P("clip_trimmed.mp4")).Should().BeFalse("no second copy is written beside it");
        var command = runner.Commands.Should().ContainSingle().Subject;
        command[^1].Should().NotBe(Path.GetFullPath(clip), "ffmpeg writes a temp file, never the original");
        NoTempDir(".vsj-split-*");
    }

    [Trait("case", "SC-bulk-trim-R41-F1")]
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task SC_bulk_trim_R41_F1_AnyOtherDestination_KeepsTheOrdinaryMove_AndNeverTouchesTheOriginal()
    {
        var runner = new RecordingFakeRunner();
        var engine = Stack(runner, new FakeProbe(S(10), Grid10), new KeepOriginalBackupDisposer());
        var clip = Src("clip.mp4", "original-bytes");

        var batch = await engine.RunAsync(new[] { Row(clip, 2, 8) }, new BulkTrimOptions());

        var row = batch.Items.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(ItemOutcome.Done);
        row.OutputPath.Should().Be(Path.GetFullPath(P("clip_trimmed.mp4")));
        File.ReadAllText(P("clip_trimmed.mp4")).Should().Be("seg");
        File.ReadAllText(clip).Should().Be("original-bytes");
        File.Exists(clip + OriginalReplacer.BackupSuffix).Should().BeFalse("no replace happened, so there is nothing to back up");
    }

    // ---- R53, R60: the frame-exact route never hands the original to the smart cut --------------------------------------------------

    [Trait("case", "SC-bulk-trim-R53-S1")]
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task SC_bulk_trim_R53_S1_ExactReplaceOriginal_CutsToASiblingTemp_AndOnlyTheReplacerReachesTheOriginal()
    {
        var probe = new FixedInfoProbe(H264Aac, Grid4s);
        var runner = new RecordingFakeRunner();
        var engine = Stack(runner, probe, new KeepOriginalBackupDisposer(), new SmartCutEngine(runner, probe));
        var clip = Src("clip.mp4", "original-bytes");

        var batch = await engine.RunAsync(
            new[] { Row(clip, 5, null) },
            new BulkTrimOptions(Output: OutputMode.ReplaceOriginal, Precision: CutPrecision.Exact));

        var row = batch.Items.Should().ContainSingle().Subject;
        row.Outcome.Should().Be(ItemOutcome.Done);
        row.Warnings.Should().BeEmpty();
        row.OutputPath.Should().Be(Path.GetFullPath(clip));
        runner.Commands.Should().HaveCount(2, "the head re-encode and the concat: the exact cut ran, the lossless pass did not");
        runner.Commands.Select(c => c[^1]).Should().NotContain(Path.GetFullPath(clip), "no ffmpeg command is handed the original as its output");
        runner.Commands.Select(c => Path.GetFileName(Path.GetDirectoryName(c[^1]))!).Should().OnlyContain(
            d => d.StartsWith(".vsj-smartcut-", StringComparison.Ordinal),
            "the smart cut moves its final file into place itself, so every command writes inside its own temp folder");
        File.ReadAllText(clip).Should().Be("seg");
        File.ReadAllText(clip + OriginalReplacer.BackupSuffix).Should().Be("original-bytes");
        File.Exists(clip + ".vsj-exact.mp4").Should().BeFalse("the sibling temp is gone once it has been swapped in");
        NoTempDir(".vsj-smartcut-*");
    }

    [Trait("case", "SC-bulk-trim-R60-T1")]
    [Trait("serves-spec", "SPEC-002")]
    [Fact]
    public async Task SC_bulk_trim_R60_T1_ACancelInsideTheSmartCut_LeavesTheOriginalIntact_AndNoTempBehind()
    {
        var cts = new CancellationTokenSource();
        var probe = new FixedInfoProbe(H264Aac, Grid4s);
        var runner = new CancellingSmartCutRunner(cts);
        var engine = Stack(runner, probe, new KeepOriginalBackupDisposer(), new SmartCutEngine(runner, probe));
        var clip = Src("clip.mp4", "original-bytes");

        var batch = await engine.RunAsync(
            new[] { Row(clip, 5, null) },
            new BulkTrimOptions(Output: OutputMode.ReplaceOriginal, Precision: CutPrecision.Exact),
            null,
            cts.Token);

        batch.Outcome.Should().Be(BatchOutcome.Cancelled);
        batch.Items.Should().ContainSingle().Which.Outcome.Should().Be(ItemOutcome.Cancelled);
        runner.Calls.Should().Be(1);
        File.ReadAllText(clip).Should().Be("original-bytes", "no swap was attempted, so the original is untouched");
        File.Exists(clip + ".vsj-exact.mp4").Should().BeFalse("the sibling temp was never produced");
        File.Exists(clip + OriginalReplacer.BackupSuffix).Should().BeFalse("no swap means no backup");
        NoTempDir(".vsj-smartcut-*");
    }

    /// <summary>
    /// A private copy of <c>SmartCutTests.CancellingSmartCutRunner</c> (it is private there): cancels the token and throws on its FIRST
    /// call, counting the calls. The split-side <see cref="CancellingFakeRunner"/> cannot be used for the exact route, because it asserts
    /// the pure-copy invariant, which the head re-encode legitimately violates.
    /// </summary>
    private sealed class CancellingSmartCutRunner : IFfmpegRunner
    {
        private readonly CancellationTokenSource _cts;

        public CancellingSmartCutRunner(CancellationTokenSource cts) => _cts = cts;

        public int Calls { get; private set; }

        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args,
            TimeSpan? totalDuration = null,
            IProgress<double>? progress = null,
            CancellationToken ct = default)
        {
            Calls++;
            _cts.Cancel();
            ct.ThrowIfCancellationRequested();
            throw new OperationCanceledException(ct);
        }
    }
}
