using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests.Scenario;

/// <summary>
/// T-267 (G-060, SPEC-017): the 13 scenario cases of the ffmpeg process layer. <see cref="FfmpegRunner"/> and <see cref="FfprobeRunner"/>
/// are the app's only process boundary, so their rules can only be proved by starting the real child process: the integration tests
/// that already exist touch them with a <c>-version</c> run, a bad flag, a cancel by timer and a Unicode stderr, and what the spec
/// promises beyond that was unproved. Here: arguments survive without a shell (R7), stdin is closed so a reading ffmpeg cannot hang
/// (R21), every stderr line feeds both the tail and the progress parser (R22), stdout is drained and dropped so a big payload cannot
/// deadlock (R23), the tail is complete (R28, R40), progress is reported on the drain thread and a null sink is fine (R33), a
/// pre-cancelled run never returns a result (R29, R41), and ffprobe's stdout and diagnostics are verbatim UTF-8 (R36, R37). The ordering of R28 and
/// R40 is a race the child's exit almost always loses, so their five-run equality can show that no race was observed, never that none exists.
///
/// <para>Every case starts a real ffmpeg or ffprobe child process (the binaries <see cref="FfmpegTestBinaries"/> resolves), as the existing
/// <c>*IntegrationTests</c> do, on media ffmpeg's own <c>lavfi</c> <c>testsrc</c> generates, on a file that does not exist, or on ffprobe's
/// <c>-version</c>: no network, no checked-in media. Each case is a <see cref="SkippableFactAttribute"/> that first calls
/// <see cref="FfmpegTestBinaries.Require"/>: a machine without the binaries reports Skipped (or Failed under <c>VSJ_REQUIRE_FFMPEG=1</c>), never a silent pass. The two 60 s
/// guards (R21, R23) are hang detectors, never oracles; no case reads a clock or a random value, and <see cref="Guid"/> only names the
/// temp folder.</para>
///
/// <para>Each test carries <c>[Trait("case", id)]</c> and <c>[Trait("serves-spec", "SPEC-017")]</c>, and its name starts with the case id.</para>
/// </summary>
public sealed class FfmpegProcessScenarioTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tmp;

    public FfmpegProcessScenarioTests(ITestOutputHelper output)
    {
        _output = output;
        _tmp = Path.Combine(Path.GetTempPath(), "vsj-sc-ffproc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmp);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); } catch { /* best-effort */ }
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------

    private static FfmpegRunner MakeFfmpegRunner() => new(new FfmpegBinaryLocator(ffmpegOverride: FfmpegTestBinaries.Ffmpeg));

    private static FfprobeRunner MakeFfprobeRunner() => new(new FfmpegBinaryLocator(ffprobeOverride: FfmpegTestBinaries.Ffprobe));

    private void RequireFfmpeg() => FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");

    private void RequireFfprobe() => FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");

    private const char ReplacementChar = '�';

    /// <summary>
    /// A progress sink that records, for each report, the value, whether the reporting thread is a thread-pool thread and whether it has
    /// no synchronization context (R33).
    /// </summary>
    private sealed class ThreadRecordingProgress : IProgress<double>
    {
        private readonly object _gate = new();
        private readonly List<(double Value, bool OnPoolThread, bool NoContext)> _reports = new();

        public IReadOnlyList<(double Value, bool OnPoolThread, bool NoContext)> Reports
        {
            get
            {
                lock (_gate)
                {
                    return _reports.ToList();
                }
            }
        }

        public void Report(double value)
        {
            lock (_gate)
            {
                _reports.Add((value, Thread.CurrentThread.IsThreadPoolThread, SynchronizationContext.Current is null));
            }
        }
    }

    // ---- R7: the tokens reach the child through ArgumentList, with no shell re-parse ---------------------------------------------

    [Trait("case", "SC-ffmpeg-process-R7-S1")]
    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task SC_ffmpeg_process_R7_S1_AHostileFileName_SurvivesAsOneToken_ForTheOutputAndTheInput()
    {
        RequireFfmpeg();
        const string name = "a b & c %PATH% ^ 'd' ๑.mkv";
        var path = Path.Combine(_tmp, name);
        var runner = MakeFfmpegRunner();

        var made = await runner.RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-f", "lavfi", "-i", "testsrc=duration=1:size=64x64:rate=10", "-c:v", "mpeg4")
            .Output(path));

        made.ExitCode.Should().Be(0, "the output path is one token: nothing re-parses its spaces, ampersand, percent signs or quotes");
        var files = Directory.GetFiles(_tmp);
        files.Should().HaveCount(1);
        Path.GetFileName(files[0]).Should().Be(name, "the file name arrived at the child exactly as given");

        var read = await runner.RunAsync(FfmpegArgs.ForFfmpeg().Input(path).Raw("-f", "null", "-"));

        read.ExitCode.Should().Be(0, "the same name is read back as one input token");
    }

    // ---- R21: stdin is closed, so a reading ffmpeg gets EOF and cannot hang -------------------------------------------------------

    [Trait("case", "SC-ffmpeg-process-R21-S1")]
    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task SC_ffmpeg_process_R21_S1_AReadingFfmpeg_GetsEofOnStdin_AndReturns()
    {
        RequireFfmpeg();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        FfmpegResult? result = null;

        Func<Task> act = async () => result = await MakeFfmpegRunner().RunAsync(
            FfmpegArgs.ForFfmpeg().Raw("-f", "s16le", "-ar", "8000", "-ac", "1").Input("pipe:0").Raw("-f", "null", "-"),
            ct: guard.Token);

        await act.Should().NotThrowAsync("an ffmpeg reading stdin gets EOF at once, because the runner closed it");
        result.Should().NotBeNull();
        guard.IsCancellationRequested.Should().BeFalse("the call returned before the hang guard fired");
    }

    // ---- R22: every stderr line feeds both the tail and the progress parser -----------------------------------------------------

    [Trait("case", "SC-ffmpeg-process-R22-S1")]
    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task SC_ffmpeg_process_R22_S1_TheReportedProgress_EqualsTheTailReplayedThroughTheParser()
    {
        RequireFfmpeg();
        var progress = new RecordingProgress<double>();

        var result = await MakeFfmpegRunner().RunAsync(
            FfmpegArgs.ForFfmpeg().Raw("-f", "lavfi", "-i", "testsrc=duration=5:size=64x64:rate=25", "-f", "null", "-"),
            TimeSpan.FromSeconds(5),
            progress);

        result.ExitCode.Should().Be(0);
        var replay = new FfmpegProgress(TimeSpan.FromSeconds(5));
        var expected = result.StdErrTail.Select(l => replay.Feed(l)).Where(f => f is not null).Select(f => f!.Value).ToList();
        _output.WriteLine($"R22-S1: the tail holds {result.StdErrTail.Count} lines, {expected.Count} of them yield a progress fraction");
        expected.Should().NotBeEmpty("the tail carries stats lines that yield a fraction; an empty replay would make this case vacuous");
        progress.Reports.Should().Equal(expected, "every stderr line went both into the tail and through the parser, in order");
    }

    // ---- R23: stdout is drained concurrently and dropped --------------------------------------------------------------------------

    [Trait("case", "SC-ffmpeg-process-R23-S1")]
    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task SC_ffmpeg_process_R23_S1_ALargeStdoutPayload_IsDrained_AndNotCarriedInTheResult()
    {
        RequireFfmpeg();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var result = await MakeFfmpegRunner().RunAsync(
            FfmpegArgs.ForFfmpeg()
                .Raw("-f", "lavfi", "-i", "testsrc=duration=5:size=320x240:rate=25", "-f", "rawvideo", "-pix_fmt", "rgb24")
                .Output("pipe:1"),
            ct: guard.Token);

        result.ExitCode.Should().Be(0, "about 28.8 MB on stdout did not fill the pipe and block the child");
        guard.IsCancellationRequested.Should().BeFalse("the call returned before the hang guard fired");
        typeof(FfmpegResult).GetProperties().Select(p => p.Name)
            .Should().NotContain(n => n.Contains("StdOut", StringComparison.OrdinalIgnoreCase), "the drained stdout is discarded: the result has no stdout");
    }

    // ---- R28: both reader tasks are awaited before the result is built, so the tail is complete -----------------------------------

    [Trait("case", "SC-ffmpeg-process-R28-S1")]
    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task SC_ffmpeg_process_R28_S1_TheTail_IsCompleteAndIdentical_AcrossFiveRuns()
    {
        RequireFfmpeg();
        var missing = Path.Combine(_tmp, "missing-input.mp4");
        var runner = MakeFfmpegRunner();
        var tails = new List<List<string>>();

        for (var i = 0; i < 5; i++)
        {
            var result = await runner.RunAsync(FfmpegArgs.ForFfmpeg().Input(missing).Raw("-f", "null", "-"));

            result.ExitCode.Should().NotBe(0, $"run {i}: the input does not exist");
            result.StdErrTail.Should().NotBeEmpty($"run {i}: the diagnostics were read to the end before the result was built");
            // ffmpeg prints a per-run pointer in "[in#0 @ <pointer>]"; it is the one thing that differs between runs.
            tails.Add(result.StdErrTail.Select(l => Regex.Replace(l, @"@ [0-9A-Fa-f]+\]", "@ PTR]")).ToList());
        }

        foreach (var tail in tails.Skip(1))
        {
            tail.Should().Equal(tails[0], "no run's tail came back cut short of the first one's: the readers were drained before the result was built");
        }

        tails[0].Should().Contain(l => l.Contains("missing-input.mp4", StringComparison.Ordinal), "the diagnostic names the missing file");
    }

    // ---- R29: a pre-cancelled run never returns a result -------------------------------------------------------------------------

    [Trait("case", "SC-ffmpeg-process-R29-B1")]
    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task SC_ffmpeg_process_R29_B1_APreCancelledRun_Throws_AndReturnsNoResult()
    {
        RequireFfmpeg();
        // A long job (-re, 30 s), so the child cannot have exited before the wait for exit runs: a fast command such as -version would not
        // prove that a cancelled run is abandoned. The test never waits for it; the child is killed.
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Func<Task<FfmpegResult>> act = () => MakeFfmpegRunner().RunAsync(
            FfmpegArgs.ForFfmpeg().Raw("-re", "-f", "lavfi", "-i", "testsrc=duration=30:size=64x64:rate=10", "-f", "null", "-"),
            ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("cancellation is observed on the wait for exit, and the run is abandoned");
    }

    // ---- R33: progress is reported on the drain thread; a null sink is fine -------------------------------------------------------

    [Trait("case", "SC-ffmpeg-process-R33-S1")]
    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task SC_ffmpeg_process_R33_S1_ProgressIsReported_OnAThreadPoolThread_WithNoContext_AndOnlyOnAnAdvance()
    {
        RequireFfmpeg();
        var progress = new ThreadRecordingProgress();

        var result = await MakeFfmpegRunner().RunAsync(
            FfmpegArgs.ForFfmpeg().Raw("-f", "lavfi", "-i", "testsrc=duration=5:size=64x64:rate=25", "-f", "null", "-"),
            TimeSpan.FromSeconds(5),
            progress);

        result.ExitCode.Should().Be(0);
        var reports = progress.Reports;
        reports.Should().NotBeEmpty("a run with a known duration reports its progress");
        reports.Should().OnlyContain(r => r.OnPoolThread, "the reports come from the thread that drains stderr, a thread-pool thread");
        reports.Should().OnlyContain(r => r.NoContext, "nothing is marshalled to a synchronization context");
        var values = reports.Select(r => r.Value).ToList();
        values.Should().BeInAscendingOrder().And.OnlyHaveUniqueItems("a report is made only on an advance");
        values.Should().OnlyContain(v => v > 0 && v <= 1);
    }

    [Trait("case", "SC-ffmpeg-process-R33-OS1")]
    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task SC_ffmpeg_process_R33_OS1_ANullProgressSink_IsSimplyNotCalled()
    {
        RequireFfmpeg();

        FfmpegResult? result = null;
        Func<Task> act = async () => result = await MakeFfmpegRunner().RunAsync(
            FfmpegArgs.ForFfmpeg().Raw("-f", "lavfi", "-i", "testsrc=duration=5:size=64x64:rate=25", "-f", "null", "-"),
            TimeSpan.FromSeconds(5),
            progress: null);

        await act.Should().NotThrowAsync("a null sink is not called, so it cannot fail");
        result!.ExitCode.Should().Be(0);
        result.StdErrTail.Should().Contain(l => l.Contains("time=", StringComparison.Ordinal), "the stats lines were still read");
    }

    // ---- R36: ffprobe's streams are decoded as UTF-8 ------------------------------------------------------------------------------

    [Trait("case", "SC-ffmpeg-process-R36-S1")]
    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task SC_ffmpeg_process_R36_S1_ANonAsciiPath_SurvivesIntoTheJson_Verbatim()
    {
        RequireFfmpeg();
        RequireFfprobe();
        const string name = "映像 ๑.mp4";
        var clip = Path.Combine(_tmp, name);
        var made = await MakeFfmpegRunner().RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-f", "lavfi", "-i", "testsrc=duration=1:size=64x64:rate=10", "-c:v", "mpeg4")
            .Output(clip));
        made.ExitCode.Should().Be(0, "precondition: the clip was generated");

        var json = await MakeFfprobeRunner().RunJsonAsync(FfmpegArgs.ForFfprobe().Raw("-print_format", "json", "-show_format").Input(clip));

        json.Should().Contain(name);
        json.Should().NotContain(ReplacementChar.ToString(), "the bytes were decoded as UTF-8, not as a console code page");
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.GetProperty("format").GetProperty("filename").GetString().Should().EndWith(name);
    }

    [Trait("case", "SC-ffmpeg-process-R36-F1")]
    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task SC_ffmpeg_process_R36_F1_ANonAsciiPath_SurvivesIntoTheDiagnostics_Verbatim()
    {
        RequireFfprobe();
        const string name = "存在しない ๑.mp4";
        var missing = Path.Combine(_tmp, name);

        Func<Task<string>> act = () => MakeFfprobeRunner().RunJsonAsync(FfmpegArgs.ForFfprobe().Raw("-print_format", "json", "-show_format").Input(missing));

        var ex = (await act.Should().ThrowAsync<FfprobeException>()).Which;
        ex.ExitCode.Should().NotBe(0);
        var tail = string.Join(Environment.NewLine, ex.StdErrTail);
        tail.Should().Contain(name);
        tail.Should().NotContain(ReplacementChar.ToString(), "the diagnostics were decoded as UTF-8 too");
    }

    // ---- R37: the stdout of a successful run is returned verbatim ----------------------------------------------------------------

    [Trait("case", "SC-ffmpeg-process-R37-S1")]
    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task SC_ffmpeg_process_R37_S1_ANonJsonPayload_IsReturnedVerbatim_Unvalidated()
    {
        RequireFfprobe();

        var text = await MakeFfprobeRunner().RunJsonAsync(FfmpegArgs.ForFfprobe().Raw("-version"));

        text.Should().StartWith("ffprobe version");
        text.Should().NotStartWith("{", "the payload is not JSON, and nothing parsed or validated it");
    }

    // ---- R40: both ffprobe reader tasks are awaited before the exit-code check ------------------------------------------------------

    [Trait("case", "SC-ffmpeg-process-R40-S1")]
    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task SC_ffmpeg_process_R40_S1_TheTailOfAFailedProbe_IsCompleteAndIdentical_AcrossFiveRuns()
    {
        RequireFfprobe();
        var missing = Path.Combine(_tmp, "missing.mp4");
        var runner = MakeFfprobeRunner();
        var tails = new List<IReadOnlyList<string>>();

        for (var i = 0; i < 5; i++)
        {
            Func<Task<string>> act = () => runner.RunJsonAsync(FfmpegArgs.ForFfprobe().Raw("-show_format").Input(missing));

            var ex = (await act.Should().ThrowAsync<FfprobeException>($"run {i}: the input does not exist")).Which;

            ex.StdErrTail.Should().NotBeEmpty($"run {i}: the diagnostics were read to the end before the exit code was checked");
            tails.Add(ex.StdErrTail);
        }

        foreach (var tail in tails.Skip(1))
        {
            tail.Should().Equal(tails[0], "no run's tail came back cut short of the first one's: the readers were drained before the exit code was checked");
        }

        tails[0].Should().Contain(l => l.Contains("missing.mp4", StringComparison.Ordinal), "the diagnostic names the missing file");
    }

    // ---- R41: ffprobe cancellation behaves as ffmpeg's ------------------------------------------------------------------------------

    [Trait("case", "SC-ffmpeg-process-R41-B1")]
    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task SC_ffmpeg_process_R41_B1_APreCancelledProbe_Throws_AndReturnsNoString()
    {
        RequireFfprobe();
        // A long job (a 600 s source), so the child cannot have exited before the wait for exit runs; the test never waits for it.
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Func<Task<string>> act = () => MakeFfprobeRunner().RunJsonAsync(
            FfmpegArgs.ForFfprobe().Raw("-f", "lavfi", "-i", "testsrc=duration=600:size=64x64:rate=25", "-show_frames", "-print_format", "json"),
            cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("cancellation is observed on the wait for exit; it is never reported as an ffprobe failure");
    }
}
