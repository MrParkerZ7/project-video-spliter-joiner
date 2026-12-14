using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// Pure-unit tests for the split engine that need no real binary: filename-pattern rendering,
/// and the cancel-safety guarantee (a cancelled split leaves no half-written FINAL output).
/// The runner and probe are faked; the fake runner honors the cancellation token.
/// </summary>
public class SplitEngineUnitTests
{
    [Theory]
    [InlineData("{name}_part{index:00}{ext}", "clip", ".mp4", 1, "clip_part01.mp4")]
    [InlineData("{name}_part{index:00}{ext}", "clip", ".mp4", 12, "clip_part12.mp4")]
    [InlineData("{name}-{index:000}{ext}", "movie", ".mkv", 3, "movie-003.mkv")]
    [InlineData("{name}_{index}{ext}", "v", ".mp4", 7, "v_7.mp4")]
    [InlineData("seg{index:00}{ext}", "ignored", ".mov", 5, "seg05.mov")]
    public void ApplyNamingPattern_RendersTokens(string pattern, string name, string ext, int index, string expected)
    {
        SplitEngine.ApplyNamingPattern(pattern, name, ext, index).Should().Be(expected);
    }

    [Fact]
    public void ApplyNamingPattern_EmptyPattern_FallsBackToDefault()
    {
        SplitEngine.ApplyNamingPattern(string.Empty, "clip", ".mp4", 2).Should().Be("clip_part02.mp4");
    }

    [Fact]
    public async Task SplitAsync_Cancelled_LeavesNoFinalOutputFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vsj-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        // A real (empty) input file so the shape validation passes.
        var input = Path.Combine(dir, "in.mp4");
        await File.WriteAllTextAsync(input, "placeholder");

        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);

        try
        {
            var cts = new CancellationTokenSource();

            // Runner that cancels partway (as ffmpeg-with-ct would) and never writes finals.
            var runner = new CancellingFakeRunner(cts);
            var probe = new FakeProbe(
                duration: TimeSpan.FromSeconds(10),
                keyframes: Enumerable.Range(0, 11).Select(i => TimeSpan.FromSeconds(i)).ToList());

            var engine = new SplitEngine(runner, probe);
            var req = new SplitRequest(
                input,
                new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6) },
                outDir);

            Func<Task> act = () => engine.SplitAsync(req, progress: null, ct: cts.Token);
            await act.Should().ThrowAsync<OperationCanceledException>();

            // No FINAL named segment should exist, and no leftover temp dir.
            Directory.GetFiles(outDir, "*.mp4").Should().BeEmpty("a cancelled split must leave no final output");
            Directory.GetDirectories(outDir, ".vsj-split-*").Should().BeEmpty("the temp dir must be cleaned up");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task SplitAsync_FfmpegFailure_WritesFullLog_AndThreadsPathAndFullText_ToException()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vsj-splitfail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var input = Path.Combine(dir, "clip.mp4");
        await File.WriteAllTextAsync(input, "placeholder");
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);
        var logDir = Path.Combine(dir, "logs");

        try
        {
            var fullStdErr = string.Join(Environment.NewLine,
                Enumerable.Range(0, 500).Select(i => $"stderr line {i}"))
                + Environment.NewLine + "Conversion failed! disk error";

            var runner = new FailingFakeRunner(exitCode: -22, stderr: fullStdErr);
            var probe = new FakeProbe(
                TimeSpan.FromSeconds(10),
                Enumerable.Range(0, 11).Select(i => TimeSpan.FromSeconds(i)).ToList());

            var engine = new SplitEngine(runner, probe, new ErrorLogWriter(logDir));
            var req = new SplitRequest(input, new[] { TimeSpan.FromSeconds(5) }, outDir);

            var ex = await Assert.ThrowsAsync<SplitException>(() => engine.SplitAsync(req));

            // Full text is threaded through (not a truncated tail) + a log file was written.
            ex.FullStdErr.Should().NotBeNullOrEmpty();
            ex.FullStdErr!.Should().Contain("stderr line 0").And.Contain("stderr line 499")
                .And.Contain("Conversion failed! disk error");
            ex.LogFilePath.Should().NotBeNull();
            File.Exists(ex.LogFilePath!).Should().BeTrue();

            var logContent = await File.ReadAllTextAsync(ex.LogFilePath!);
            logContent.Should().Contain("stderr line 499", "the FULL stderr is persisted, not just the tail");
            logContent.Should().Contain("-22", "the exit code is persisted");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task SplitAsync_Subset_UsesPerSegmentCopyPath_NoEncoderTokens_WritesOnlySelected()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vsj-subset-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var input = Path.Combine(dir, "clip.mp4");
        await File.WriteAllTextAsync(input, "placeholder");
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);

        try
        {
            // 10s file, 1s GOP. Cuts at 3 & 6 → 3 parts. Select only the middle part (index 2).
            var runner = new RecordingFakeRunner();
            var probe = new FakeProbe(
                TimeSpan.FromSeconds(10),
                Enumerable.Range(0, 11).Select(i => TimeSpan.FromSeconds(i)).ToList());
            var engine = new SplitEngine(runner, probe);

            var req = new SplitRequest(
                input,
                new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6) },
                outDir,
                SelectedSegmentIndices: new[] { 2 });

            var result = await engine.SplitAsync(req);

            // ONE ffmpeg run (one selected part), and it is the PER-SEGMENT path (-ss/-to), not the muxer.
            runner.Commands.Should().ContainSingle();
            var tokens = runner.Commands[0];
            tokens.Should().Contain("-ss").And.Contain("-to");
            tokens.Should().NotContain("segment", "the subset path must NOT use the segment muxer");

            // The copy invariant holds and NO encoder token leaks in.
            SplitArgsBuilder.SatisfiesCopyInvariant(tokens).Should().BeTrue();
            foreach (var forbidden in SplitArgsBuilder.ForbiddenEncoderTokens)
            {
                tokens.Should().NotContain(forbidden);
            }

            // Only the selected part is produced, and it keeps its ORIGINAL index (_part02).
            result.Segments.Should().ContainSingle();
            Path.GetFileName(result.Segments[0].Path).Should().Be("clip_part02.mp4");
            Directory.GetFiles(outDir, "*.mp4").Select(Path.GetFileName)
                .Should().BeEquivalentTo(new[] { "clip_part02.mp4" });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task SplitAsync_FullSelection_UsesSegmentMuxerPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vsj-fullsel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var input = Path.Combine(dir, "clip.mp4");
        await File.WriteAllTextAsync(input, "placeholder");
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);

        try
        {
            var runner = new RecordingFakeRunner();
            var probe = new FakeProbe(
                TimeSpan.FromSeconds(10),
                Enumerable.Range(0, 11).Select(i => TimeSpan.FromSeconds(i)).ToList());
            var engine = new SplitEngine(runner, probe);

            // Selecting all 3 parts explicitly == the full contiguous set → single muxer pass.
            var req = new SplitRequest(
                input,
                new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6) },
                outDir,
                SelectedSegmentIndices: new[] { 1, 2, 3 });

            await engine.SplitAsync(req);

            runner.Commands.Should().ContainSingle("the muxer path is a single ffmpeg pass");
            runner.Commands[0].Should().Contain("segment").And.Contain("-segment_times");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task SplitAsync_EmptySelection_Rejected()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vsj-emptysel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var input = Path.Combine(dir, "clip.mp4");
        await File.WriteAllTextAsync(input, "placeholder");
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);

        try
        {
            var runner = new RecordingFakeRunner();
            var probe = new FakeProbe(
                TimeSpan.FromSeconds(10),
                Enumerable.Range(0, 11).Select(i => TimeSpan.FromSeconds(i)).ToList());
            var engine = new SplitEngine(runner, probe);

            var req = new SplitRequest(
                input,
                new[] { TimeSpan.FromSeconds(5) },
                outDir,
                SelectedSegmentIndices: Array.Empty<int>());

            Func<Task> act = () => engine.SplitAsync(req);
            await act.Should().ThrowAsync<SplitException>().WithMessage("*No segments selected*");
            runner.Commands.Should().BeEmpty("no ffmpeg should run for an empty selection");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public async Task SplitAsync_RefusesToOverwrite_WhenOverwriteFalse()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vsj-clobber-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var input = Path.Combine(dir, "clip.mp4");
        await File.WriteAllTextAsync(input, "placeholder");
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);

        // Pre-create the file the first segment would write to.
        await File.WriteAllTextAsync(Path.Combine(outDir, "clip_part01.mp4"), "existing");

        try
        {
            var runner = new NoopFakeRunner();
            var probe = new FakeProbe(
                TimeSpan.FromSeconds(10),
                Enumerable.Range(0, 11).Select(i => TimeSpan.FromSeconds(i)).ToList());
            var engine = new SplitEngine(runner, probe);

            var req = new SplitRequest(input, new[] { TimeSpan.FromSeconds(5) }, outDir, Overwrite: false);

            Func<Task> act = () => engine.SplitAsync(req);
            await act.Should().ThrowAsync<SplitException>().WithMessage("*already exists*");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    // SPEC-001#I25 — a non-null selection is de-duped (HashSet) + clamped to the planned range:
    // three copies of the SAME in-range index must coalesce to ONE run producing ONE part file
    // (NOT three runs / a double-write / an overwrite throw).
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SplitAsync_DuplicateSelectedIndices_CoalesceToOneRun_WritesOneFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vsj-dupsel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var input = Path.Combine(dir, "clip.mp4");
        await File.WriteAllTextAsync(input, "placeholder");
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);

        try
        {
            // 10s file, 1s GOP. Cuts at 3 & 6 → 3 planned parts. Select the SAME part (index 2) three times.
            var runner = new RecordingFakeRunner();
            var probe = new FakeProbe(
                TimeSpan.FromSeconds(10),
                Enumerable.Range(0, 11).Select(i => TimeSpan.FromSeconds(i)).ToList());
            var engine = new SplitEngine(runner, probe);

            var req = new SplitRequest(
                input,
                new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6) },
                outDir,
                SelectedSegmentIndices: new[] { 2, 2, 2 });

            var result = await engine.SplitAsync(req);

            // PERF (dedup-coalesce): the duplicate selection collapses to a SINGLE ffmpeg run —
            // the recording runner's command log has exactly one entry, not three.
            runner.Commands.Should().ContainSingle("three copies of one in-range index must de-dupe to one run");

            // CORRECTNESS: the single produced part is the correct one, keeping its ORIGINAL index (_part02).
            result.Segments.Should().ContainSingle();
            Path.GetFileName(result.Segments[0].Path).Should().Be("clip_part02.mp4");

            // Exactly ONE output file on disk for part 02 — no double-write, no extra/overwritten siblings.
            Directory.GetFiles(outDir, "*.mp4").Select(Path.GetFileName)
                .Should().BeEquivalentTo(new[] { "clip_part02.mp4" });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    // SPEC-001#I28 — the plan's FINAL selected part omits `-to` and extracts to END OF FILE
    // (SelectedSegment.IsFinalPart); interior parts pass an explicit end. Selecting ONLY the last part
    // is the case that proves the EOF branch — a stray `-to` here would silently truncate the tail.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SplitAsync_SelectingTheFinalPart_OmitsTo_ExtractsToEof()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vsj-finalpart-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var input = Path.Combine(dir, "clip.mp4");
        await File.WriteAllTextAsync(input, "placeholder");
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);

        try
        {
            // 10s file, 1s GOP. Cuts at 3 & 6 → 3 parts. Select ONLY the last one (index 3).
            var runner = new RecordingFakeRunner();
            var probe = new FakeProbe(
                TimeSpan.FromSeconds(10),
                Enumerable.Range(0, 11).Select(i => TimeSpan.FromSeconds(i)).ToList());
            var engine = new SplitEngine(runner, probe);

            var req = new SplitRequest(
                input,
                new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6) },
                outDir,
                SelectedSegmentIndices: new[] { 3 });

            var result = await engine.SplitAsync(req);

            runner.Commands.Should().ContainSingle("only the one selected part is written");
            var tokens = runner.Commands[0].ToList();

            // THE INVARIANT: no -to at all — the final part runs to EOF.
            tokens.Should().NotContain("-to");

            var ss = tokens.IndexOf("-ss");
            ss.Should().BeGreaterThanOrEqualTo(0);
            tokens[ss + 1].Should().Be("6", "the final part starts at the LAST snapped cut");

            SplitArgsBuilder.SatisfiesCopyInvariant(tokens).Should().BeTrue();

            // The produced part keeps its ORIGINAL 1-based index and carries the requested boundaries.
            result.Segments.Should().ContainSingle();
            Path.GetFileName(result.Segments[0].Path).Should().Be("clip_part03.mp4");
            result.Segments[0].Start.Should().Be(TimeSpan.FromSeconds(6), "the requested start is the previous cut");
            result.Segments[0].End.Should().Be(TimeSpan.FromSeconds(10), "the final part's end IS the file duration");
            Directory.GetFiles(outDir, "*.mp4").Select(Path.GetFileName)
                .Should().BeEquivalentTo(new[] { "clip_part03.mp4" });
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    // SPEC-001#I37 — each written SplitSegment records the REQUESTED Start/End alongside the snapped
    // ActualStart and the signed Delta, and the planner's non-fatal warnings survive onto the result
    // (an out-of-bounds cut is DROPPED with a warning, not raised as an exception). The produced
    // segments tile the whole file — their durations sum to the duration, with no gap or overlap.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SplitAsync_SurfacesPlannerWarnings_AndRecordsRequestedBoundaries()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vsj-warnrec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var input = Path.Combine(dir, "clip.mp4");
        await File.WriteAllTextAsync(input, "placeholder");
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);

        try
        {
            // 10s file, 1s GOP. The 10.5s cut is beyond the file bounds and is dropped (with a
            // warning); only the 3s cut survives → 2 contiguous parts, [0..3] and [3..10].
            var runner = new RecordingFakeRunner();
            var probe = new FakeProbe(
                TimeSpan.FromSeconds(10),
                Enumerable.Range(0, 11).Select(i => TimeSpan.FromSeconds(i)).ToList());
            var engine = new SplitEngine(runner, probe);

            var req = new SplitRequest(
                input,
                new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10.5) },
                outDir);

            var result = await engine.SplitAsync(req);

            result.Warnings.Should().Contain(
                w => w.Contains("outside the file bounds"),
                "an out-of-range cut is a non-fatal ADJUSTMENT the user is told about, not a hard failure");

            result.Segments.Should().HaveCount(2, "only the in-bounds cut survives, giving [0..3] and [3..10]");

            result.Segments[0].Start.Should().Be(TimeSpan.Zero);
            result.Segments[0].End.Should().Be(TimeSpan.FromSeconds(3), "End is the REQUESTED boundary, pre-snap");
            result.Segments[0].ActualStart.Should().Be(TimeSpan.Zero, "the first part always starts at zero");
            result.Segments[0].Delta.Should().Be(TimeSpan.Zero, "no boundary moved, so the signed offset is zero");

            result.Segments[1].Start.Should().Be(TimeSpan.FromSeconds(3), "the requested start is the previous cut");
            result.Segments[1].End.Should().Be(TimeSpan.FromSeconds(10), "the last part's requested end is the duration");
            result.Segments[1].ActualStart.Should().Be(TimeSpan.FromSeconds(3), "3s already sits on the 1s keyframe grid");
            result.Segments[1].Delta.Should().Be(TimeSpan.Zero, "a cut landing ON a keyframe has a zero snap offset");

            // The parts tile the file: no gap, no overlap.
            result.Segments.Sum(s => (s.End - s.Start).TotalSeconds)
                .Should().BeApproximately(10d, 0.001, "the segment durations sum to the WHOLE file");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    // SPEC-001#I29 — the SCOPING half of the overwrite refusal: with Overwrite=false ONLY the
    // SELECTED outputs are collision-checked. A pre-existing file belonging to an UNSELECTED part
    // must neither block the run nor be touched. (The refusal half itself is pinned by
    // SplitAsync_RefusesToOverwrite_WhenOverwriteFalse two methods above.)
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SplitAsync_UnselectedOutputAlreadyExists_DoesNotBlockTheSelectedPart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vsj-clobberscope-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var input = Path.Combine(dir, "clip.mp4");
        await File.WriteAllTextAsync(input, "placeholder");
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);

        // Part 01 is deliberately NOT selected below, so its pre-existing file sits OUTSIDE the
        // collision check's scope — it must survive the run byte-for-byte.
        var unselected = Path.Combine(outDir, "clip_part01.mp4");
        await File.WriteAllTextAsync(unselected, "existing");

        try
        {
            // 10s file, 1s GOP. Cuts at 3 & 6 -> 3 planned parts. Select ONLY the middle one.
            var runner = new RecordingFakeRunner();
            var probe = new FakeProbe(
                TimeSpan.FromSeconds(10),
                Enumerable.Range(0, 11).Select(i => TimeSpan.FromSeconds(i)).ToList());
            var engine = new SplitEngine(runner, probe);

            var req = new SplitRequest(
                input,
                new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6) },
                outDir,
                Overwrite: false,
                SelectedSegmentIndices: new[] { 2 });

            // THE INVARIANT: no refusal — the unselected part's file is out of scope for the check.
            var result = await engine.SplitAsync(req);

            runner.Commands.Should().ContainSingle("the selected part still runs — the check never fired");
            result.Segments.Should().ContainSingle()
                .Which.Path.Should().EndWith("clip_part02.mp4");

            File.ReadAllText(unselected).Should().Be(
                "existing",
                "an unselected pre-existing output is neither collision-checked nor overwritten");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    // SPEC-001#I34 — the MAPPING half of the ffmpeg-failure contract: the mapped CAUSE is the
    // headline. A real out-of-space write dies with exit -28 (AVERROR(ENOSPC)) while its stderr tail
    // often carries only a benign mpegts warning, so surfacing that tail would mis-report the
    // failure. The carrier half (FullStdErr + LogFilePath + full-stderr persistence) is pinned by
    // SplitAsync_FfmpegFailure_WritesFullLog_AndThreadsPathAndFullText_ToException above.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SplitAsync_DiskFullExit_HeadlinesTheMappedCause_NotTheBenignStderrTail()
    {
        var dir = Path.Combine(Path.GetTempPath(), "vsj-splitdiskfull-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var input = Path.Combine(dir, "clip.mp4");
        await File.WriteAllTextAsync(input, "placeholder");
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(outDir);
        var logDir = Path.Combine(dir, "logs");

        try
        {
            // The T-035 shape: the ENOSPC exit code is the only real signal — the tail is noise.
            const string benignTail =
                "[mpegts @ 000001] start time for stream 2 is not set in estimate_timings_from_pts";

            var runner = new FailingFakeRunner(exitCode: -28, stderr: benignTail);
            var probe = new FakeProbe(
                TimeSpan.FromSeconds(10),
                Enumerable.Range(0, 11).Select(i => TimeSpan.FromSeconds(i)).ToList());

            var engine = new SplitEngine(runner, probe, new ErrorLogWriter(logDir));
            var req = new SplitRequest(input, new[] { TimeSpan.FromSeconds(5) }, outDir);

            var ex = await Assert.ThrowsAsync<SplitException>(() => engine.SplitAsync(req));

            // THE INVARIANT: the mapped disk-full cause leads; the benign warning is demoted to detail.
            ex.Message.Should().StartWith(
                    "Not enough space to write the output",
                    "the mapped CAUSE is the headline, not whatever ffmpeg happened to print last")
                .And.Contain("(ffmpeg exit -28)", "the exit code stays on the headline for support")
                .And.NotStartWith("[mpegts", "the benign tail belongs in the detail, never the headline");

            ex.Message.Should().Contain(benignTail, "the raw tail is still carried as the detail");

            // The per-run log carries the exact command too, not just the stderr + exit code.
            ex.LogFilePath.Should().NotBeNull();
            var logContent = await File.ReadAllTextAsync(ex.LogFilePath!);
            logContent.Should().Contain("Command   : ffmpeg", "the exact ffmpeg command line is persisted");
            logContent.Should().Contain(input, "the persisted command names the input it ran on");
            logContent.Should().Contain("-c copy", "the persisted command shows the stream-copy invariant held");
            logContent.Should().Contain("-28", "the exit code is persisted");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }
}

/// <summary>Fake probe returning a fixed duration + keyframe list, no binary.</summary>
internal sealed class FakeProbe : IMediaProbe
{
    private readonly TimeSpan _duration;
    private readonly IReadOnlyList<TimeSpan> _keyframes;
    private readonly MediaProbe _real = new(new FakeFfprobeRunner("{}"));

    private readonly string _container;
    private readonly TimeSpan _startTime;

    public FakeProbe(TimeSpan duration, IReadOnlyList<TimeSpan> keyframes, string container = "mp4", TimeSpan startTime = default)
    {
        _container = container;
        _startTime = startTime;
        _duration = duration;
        _keyframes = keyframes;
    }

    public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) =>
        Task.FromResult(ProbeResult.Success(new MediaInfo(
            _duration,
            _container,
            new List<StreamInfo>().AsReadOnly(),
            new List<StreamInfo>().AsReadOnly(),
            _startTime)));

    public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) =>
        Task.FromResult(_keyframes);

    // Delegate snapping/GOP to the real (binary-free) implementation.
    public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) =>
        _real.SnapToNearestKeyframe(keyframes, requested);

    public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => _real.AverageGop(keyframes);
}

/// <summary>Runner that cancels the token and throws — simulates a mid-run cancel.</summary>
internal sealed class CancellingFakeRunner : IFfmpegRunner
{
    private readonly CancellationTokenSource _cts;

    public CancellingFakeRunner(CancellationTokenSource cts) => _cts = cts;

    public Task<FfmpegResult> RunAsync(
        FfmpegArgs args,
        TimeSpan? totalDuration = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        // Assert the invariant even in the fake path — the engine must only hand us copy args.
        SplitArgsBuilder.SatisfiesCopyInvariant(args.ToList()).Should().BeTrue();

        _cts.Cancel();
        ct.ThrowIfCancellationRequested();
        throw new OperationCanceledException(ct);
    }
}

/// <summary>Runner that returns a non-zero exit + a supplied (large) stderr, simulating an ffmpeg failure.</summary>
internal sealed class FailingFakeRunner : IFfmpegRunner
{
    private readonly int _exitCode;
    private readonly IReadOnlyList<string> _stderr;

    public FailingFakeRunner(int exitCode, string stderr)
    {
        _exitCode = exitCode;
        _stderr = stderr.Split('\n').Select(s => s.TrimEnd('\r')).ToList().AsReadOnly();
    }

    public Task<FfmpegResult> RunAsync(
        FfmpegArgs args,
        TimeSpan? totalDuration = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default) =>
        Task.FromResult(new FfmpegResult(_exitCode, _stderr));
}

/// <summary>Runner that would succeed but is never expected to be reached in these tests.</summary>
internal sealed class NoopFakeRunner : IFfmpegRunner
{
    public Task<FfmpegResult> RunAsync(
        FfmpegArgs args,
        TimeSpan? totalDuration = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default) =>
        Task.FromResult(new FfmpegResult(0, new List<string>().AsReadOnly()));
}

/// <summary>
/// Records every command's token list AND materializes the temp files the engine expects to move
/// into place — so routing/invariant assertions run without a real binary while the split still
/// "succeeds". For the per-segment path the output token is a concrete file (created verbatim); for
/// the segment-muxer path the output token is a <c>part%03d.ext</c> pattern, expanded to
/// <c>part000…part00{N-1}</c> where N = (comma count in <c>-segment_times</c>) + 1.
/// </summary>
internal sealed class RecordingFakeRunner : IFfmpegRunner
{
    public List<IReadOnlyList<string>> Commands { get; } = new();

    public Task<FfmpegResult> RunAsync(
        FfmpegArgs args,
        TimeSpan? totalDuration = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var tokens = args.ToList().ToList();
        Commands.Add(tokens);

        var output = tokens[^1];
        if (output.Contains("%03d", StringComparison.Ordinal))
        {
            // Muxer pattern → expand from the -segment_times comma count.
            var idx = tokens.IndexOf("-segment_times");
            var count = 1;
            if (idx >= 0 && idx + 1 < tokens.Count)
            {
                count = tokens[idx + 1].Split(',').Length + 1;
            }

            for (var i = 0; i < count; i++)
            {
                File.WriteAllText(output.Replace("%03d", i.ToString("000")), "seg");
            }
        }
        else
        {
            File.WriteAllText(output, "seg");
        }

        return Task.FromResult(new FfmpegResult(0, new List<string>().AsReadOnly()));
    }
}
