using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-198: a shared keyframe scan nobody waits for any more is stopped. It used to run on no token at all, so Clear, a new load or
/// a removed Bulk row left ffprobe reading the old file to its end. T-093's guarantee is unchanged and pinned by
/// <see cref="MediaProbeInFlightDedupTests"/>: one caller's cancel never touches the scan another still waits for.
/// </summary>
public sealed class MediaProbeAbandonedScanTests : IDisposable
{
    private const string Packets = """
        {"packets":[
          {"pts_time":"0.000000","dts_time":"0.000000","flags":"K__"},
          {"pts_time":"1.000000","dts_time":"1.000000","flags":"K__"}
        ]}
        """;

    private const string OtherPackets = """
        {"packets":[
          {"pts_time":"0.000000","dts_time":"0.000000","flags":"K__"},
          {"pts_time":"7.000000","dts_time":"7.000000","flags":"K__"}
        ]}
        """;

    private static readonly TimeSpan[] Keyframes = { TimeSpan.Zero, TimeSpan.FromSeconds(1) };

    private static readonly TimeSpan Deadline = ParkedFfprobeRunner.Deadline;

    private readonly string _file = Path.Combine(Path.GetTempPath(), "vsj-t198-" + Guid.NewGuid().ToString("N") + ".mkv");

    public MediaProbeAbandonedScanTests() => File.WriteAllText(_file, "not an MP4, so the sample-table reader declines it");

    public void Dispose() => File.Delete(_file);

    private static async Task ShouldBeCancelled(Task call)
    {
        var act = async () => await call.WaitAsync(Deadline);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ---- The last caller stops the scan, in whichever stage it is ---------------------------------------------------------

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task TheOnlyCallerCancels_ThePacketScanIsStopped_AndNothingIsCached()
    {
        var runner = new ParkedFfprobeRunner();
        var probe = new MediaProbe(runner);
        using var cts = new CancellationTokenSource();

        var call = probe.GetKeyframesAsync(_file, cts.Token);
        var run = await runner.NextRunAsync();
        run.Args.Should().Contain("-show_packets");
        cts.Cancel();

        await ShouldBeCancelled(call);
        await run.WasStoppedAsync();

        var again = probe.GetKeyframesAsync(_file);
        (await runner.NextRunAsync()).Answer(Packets);
        (await again).Should().Equal(Keyframes);
        runner.Count.Should().Be(2, "the stopped scan cached nothing, and left no frame scan behind it");
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task TheOnlyCallerCancels_TheFrameScanIsStopped()
    {
        var runner = new ParkedFfprobeRunner();
        var probe = new MediaProbe(runner);
        using var cts = new CancellationTokenSource();

        var call = probe.GetKeyframesAsync(_file, cts.Token);
        (await runner.NextRunAsync()).Answer("""{"packets":[]}""");
        var frames = await runner.NextRunAsync();
        frames.Args.Should().Contain("-skip_frame");
        cts.Cancel();

        await ShouldBeCancelled(call);
        await frames.WasStoppedAsync();
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task TheOnlyCallerCancels_BothAnchorWindowsAreStopped_AndNoWholeFileScanFollows()
    {
        var runner = new ParkedFfprobeRunner();
        var probe = new MediaProbe(runner) { KeyframeIndexReader = (_, _) => new SampleTableKeyframes(Keyframes, 0) };
        using var cts = new CancellationTokenSource();

        var call = probe.GetKeyframesAsync(_file, cts.Token);
        var first = await runner.NextRunAsync();
        var second = await runner.NextRunAsync();
        first.Args.Should().Contain("-read_intervals");
        cts.Cancel();

        await ShouldBeCancelled(call);
        await first.WasStoppedAsync();
        await second.WasStoppedAsync();

        var again = probe.GetKeyframesAsync(_file);
        (await runner.NextRunAsync()).Args.Should().Contain("-read_intervals", "a new scan, from its first step: no whole-file scan followed the stopped one");
        probe.LastScanPath.Should().NotBe(KeyframeScanPath.Index);
        again.IsCompleted.Should().BeFalse();
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task TheOnlyCallerCancels_TheSampleTableReaderIsStopped()
    {
        var runner = new ParkedFfprobeRunner();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new MediaProbe(runner)
        {
            KeyframeIndexReader = (_, ct) =>
            {
                entered.TrySetResult();
                if (ct.WaitHandle.WaitOne(Deadline))
                {
                    stopped.TrySetResult();
                }

                ct.ThrowIfCancellationRequested();
                return null;
            },
        };
        using var cts = new CancellationTokenSource();

        var call = probe.GetKeyframesAsync(_file, cts.Token);
        await entered.Task.WaitAsync(Deadline);
        cts.Cancel();

        await ShouldBeCancelled(call);
        await stopped.Task.WaitAsync(Deadline);
        runner.Count.Should().Be(0, "a cancelled read is no declined file: no ffprobe runs after it");
    }

    /// <summary>The caller that cancels is the UI thread, and stopping a scan kills a process tree.</summary>
    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task TheStop_NeverRunsOnTheThreadThatCancels()
    {
        var runner = new ParkedFfprobeRunner();
        var probe = new MediaProbe(runner);
        using var cts = new CancellationTokenSource();
        var call = probe.GetKeyframesAsync(_file, cts.Token);
        var run = await runner.NextRunAsync();
        var stoppedOn = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var told = run.Token.Register(() => stoppedOn.TrySetResult(Environment.CurrentManagedThreadId));

        var canceller = new Thread(cts.Cancel);
        canceller.Start();
        canceller.Join();

        (await stoppedOn.Task.WaitAsync(Deadline)).Should().NotBe(canceller.ManagedThreadId);
        await ShouldBeCancelled(call);
    }

    // ---- Several callers -------------------------------------------------------------------------------------------------

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task OfTwoCallers_TheFirstCancelLeavesTheScanAlone_TheLastOneStopsIt()
    {
        var runner = new ParkedFfprobeRunner();
        var probe = new MediaProbe(runner);
        using var ctsA = new CancellationTokenSource();
        using var ctsB = new CancellationTokenSource();

        var a = probe.GetKeyframesAsync(_file, ctsA.Token);
        var b = probe.GetKeyframesAsync(_file, ctsB.Token);
        var run = await runner.NextRunAsync();

        ctsA.Cancel();
        await ShouldBeCancelled(a);
        run.Token.IsCancellationRequested.Should().BeFalse("B still waits for it");
        b.IsCompleted.Should().BeFalse();

        ctsB.Cancel();
        await ShouldBeCancelled(b);
        await run.WasStoppedAsync();
        runner.Count.Should().Be(1);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task ACallerThatComesWhileTheStoppedScanIsStillEnding_GetsAFreshOne_ThatTheOldOneCannotTouch()
    {
        var runner = new ParkedFfprobeRunner { SlowToStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var probe = new MediaProbe(runner);
        using var cts = new CancellationTokenSource();

        var a = probe.GetKeyframesAsync(_file, cts.Token);
        var old = await runner.NextRunAsync();
        cts.Cancel();
        await ShouldBeCancelled(a); // at once: a caller never waits for the scan to be gone
        await old.WasStoppedAsync();
        runner.Reading.Should().Be(1, "precondition: the stopped run has not ended yet");

        var b = probe.GetKeyframesAsync(_file);
        var fresh = await runner.NextRunAsync();
        fresh.Token.IsCancellationRequested.Should().BeFalse();

        runner.SlowToStop.SetResult(); // the old scan ends now, and takes out its own entry only
        await WaitUntil(() => runner.Reading == 1);
        var c = probe.GetKeyframesAsync(_file);
        fresh.Answer(Packets);

        (await b.WaitAsync(Deadline)).Should().Equal(Keyframes);
        (await c.WaitAsync(Deadline)).Should().Equal(Keyframes);
        runner.Count.Should().Be(2, "C joined B's scan, which was still registered after the old one ended");
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task AnAbandonedScanThatStillAnswers_IsNotCached()
    {
        var runner = new ParkedFfprobeRunner { Deaf = true };
        var probe = new MediaProbe(runner);
        using var cts = new CancellationTokenSource();

        var a = probe.GetKeyframesAsync(_file, cts.Token);
        var old = await runner.NextRunAsync();
        cts.Cancel();
        await ShouldBeCancelled(a);
        await old.WasStoppedAsync();
        old.Answer(OtherPackets);
        await WaitUntil(() => runner.Reading == 0);

        var b = probe.GetKeyframesAsync(_file);
        (await runner.NextRunAsync()).Answer(Packets);
        (await b.WaitAsync(Deadline)).Should().Equal(Keyframes);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task ACallerAlreadyCancelled_StartsNoScan()
    {
        var runner = new ParkedFfprobeRunner();
        var started = 0;
        var probe = new MediaProbe(runner) { AfterScanStartedForTest = _ => started++ };

        await ShouldBeCancelled(probe.GetKeyframesAsync(_file, new CancellationToken(canceled: true)));

        started.Should().Be(0);
    }

    // ---- When the reading has ended --------------------------------------------------------------------------------------

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task Ended_ComesWhenTheStoppedScanIsGone_NotWhenItsCallerCancels()
    {
        var runner = new ParkedFfprobeRunner { SlowToStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        IMediaProbe probe = new MediaProbe(runner);
        using var cts = new CancellationTokenSource();

        var call = probe.StartKeyframeScan(_file, cts.Token);
        var run = await runner.NextRunAsync();
        cts.Cancel();
        await ShouldBeCancelled(call.Keyframes);
        await run.WasStoppedAsync();
        call.Ended.IsCompleted.Should().BeFalse("ffprobe still reads the file");

        runner.SlowToStop.SetResult();
        await Settled(call.Ended);
        runner.Reading.Should().Be(0);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task Ended_WaitsForTheScanItsCallerLeftToAnother()
    {
        var runner = new ParkedFfprobeRunner();
        IMediaProbe probe = new MediaProbe(runner);
        using var cts = new CancellationTokenSource();

        var a = probe.StartKeyframeScan(_file, cts.Token);
        var b = probe.StartKeyframeScan(_file);
        var run = await runner.NextRunAsync();
        cts.Cancel();
        await ShouldBeCancelled(a.Keyframes);
        a.Ended.IsCompleted.Should().BeFalse("the file is still read, for B");

        run.Answer(Packets);
        (await b.Keyframes.WaitAsync(Deadline)).Should().Equal(Keyframes);
        a.Ended.IsCompleted.Should().BeTrue();
        b.Ended.IsCompleted.Should().BeTrue("a caller that has its keyframes never finds the scan still running");

        var cached = probe.StartKeyframeScan(_file);
        cached.Ended.IsCompleted.Should().BeTrue("a cached list reads nothing");
        (await cached.Keyframes).Should().Equal(Keyframes);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task StartKeyframeScan_OfAMissingFile_FailsAsGetKeyframesDoes_WithNothingLeftToEnd()
    {
        IMediaProbe probe = new MediaProbe(new ParkedFfprobeRunner());

        var call = probe.StartKeyframeScan(_file + ".gone");

        call.Ended.IsCompleted.Should().BeTrue();
        var act = async () => await call.Keyframes;
        await act.Should().ThrowAsync<FileNotFoundException>();
    }

    /// <summary>
    /// The app writes every unobserved task failure to its crash log (<c>App.OnUnobservedTaskException</c>). Nobody is left to observe an
    /// abandoned scan, so however it ends it must not end as a failure.
    /// </summary>
    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task AnAbandonedScanThatFails_IsNoUnobservedError()
    {
        var marker = "t198-" + Guid.NewGuid().ToString("N");
        var seen = 0;
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs e)
        {
            if (e.Exception.ToString().Contains(marker))
            {
                Interlocked.Increment(ref seen);
            }
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await AbandonAFailingScanAsync(marker);
            for (var i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            seen.Should().Be(0);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private async Task AbandonAFailingScanAsync(string marker)
    {
        var runner = new ParkedFfprobeRunner { Deaf = true };
        IMediaProbe probe = new MediaProbe(runner);
        using var cts = new CancellationTokenSource();
        var call = probe.StartKeyframeScan(_file, cts.Token);
        var run = await runner.NextRunAsync();
        cts.Cancel();
        await ShouldBeCancelled(call.Keyframes);
        run.Fail(new InvalidOperationException(marker));
        await Settled(call.Ended);
    }

    /// <summary>The real thing: ffprobe is gone and has let go of the file once the scan nobody waits for has ended.</summary>
    [SkippableFact]
    [Trait("serves-spec", "SPEC-004")]
    [Trait("serves-spec", "SPEC-017")]
    public async Task ARealFfprobe_IsGone_AndTheFileIsFree_OnceTheOnlyCallerCancelled()
    {
        FfmpegTestBinaries.SkipIfMissing(null, FfmpegTestBinaries.FfmpegExists && FfmpegTestBinaries.FfprobeExists, "ffmpeg.exe and ffprobe.exe");
        var clip = Path.ChangeExtension(_file, ".clip.mkv");
        var video = Path.ChangeExtension(_file, ".long.mkv");
        var locator = new FfmpegBinaryLocator(FfmpegTestBinaries.FfmpegRequired, FfmpegTestBinaries.FfprobeRequired);
        try
        {
            // Half a million tiny packets: small on disk, and seconds to list. One short clip, repeated without re-encoding.
            var ffmpeg = new FfmpegRunner(locator);
            (await ffmpeg.RunAsync(FfmpegArgs.ForFfmpeg().Raw(
                "-y", "-f", "lavfi", "-i", "color=c=black:s=16x16:r=1000:d=5", "-c:v", "libx264", "-preset", "ultrafast", "-g", "1000", clip)))
                .ExitCode.Should().Be(0);
            (await ffmpeg.RunAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-stream_loop", "99", "-i", clip, "-c", "copy", video)))
                .ExitCode.Should().Be(0);
            IMediaProbe probe = new MediaProbe(new FfprobeRunner(locator));
            using var cts = new CancellationTokenSource();

            var call = probe.StartKeyframeScan(video, cts.Token);
            await WaitUntil(() => call.Ended.IsCompleted || !IsFree(video));
            call.Ended.IsCompleted.Should().BeFalse("precondition: ffprobe is reading the file");
            cts.Cancel();

            await ShouldBeCancelled(call.Keyframes);
            await Settled(call.Ended);
            call.Ended.IsCanceled.Should().BeTrue("it was stopped, it did not get to the end");

            // Listing this file takes ffprobe many seconds. An outside virus scan can hold it too, for a moment (SPEC-017 I29).
            var grace = System.Diagnostics.Stopwatch.StartNew();
            while (!IsFree(video) && grace.Elapsed < TimeSpan.FromSeconds(2))
            {
                await Task.Delay(20);
            }

            IsFree(video).Should().BeTrue("a stopped ffprobe no longer holds the file");
        }
        finally
        {
            File.Delete(clip);
            File.Delete(video);
        }
    }

    private static bool IsFree(string path)
    {
        try
        {
            using var alone = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task Settled(Task task)
    {
        using var limit = new CancellationTokenSource(Deadline);
        (await Task.WhenAny(task, Task.Delay(Timeout.Infinite, limit.Token))).Should().BeSameAs(task);
    }

    // ---- The race --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Callers join and cancel at random moments, round after round. What must hold whatever the order: every caller is answered,
    /// one that did not cancel gets the keyframes and never another caller's cancellation, and the file can still be scanned after.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [Trait("serves-spec", "SPEC-004")]
    public async Task CallersThatJoinAndCancelAtRandom_AreAllAnswered_AndOnlyTheCancellersAreCancelled(int seed)
    {
        for (var round = 0; round < 250; round++)
        {
            var random = new Random(seed * 1000 + round);
            var probe = new MediaProbe(new QuickRunner(random.Next(0, 4)));
            var callers = Enumerable.Range(0, 8)
                .Select(_ => (Cancels: random.Next(3) > 0, JoinSpin: random.Next(0, 2000), CancelSpin: random.Next(0, 4000)))
                .Select(plan => Task.Run(async () =>
                {
                    Thread.SpinWait(plan.JoinSpin);
                    using var cts = new CancellationTokenSource();
                    var call = probe.GetKeyframesAsync(_file, plan.Cancels ? cts.Token : CancellationToken.None);
                    if (plan.Cancels)
                    {
                        Thread.SpinWait(plan.CancelSpin);
                        cts.Cancel();
                    }

                    try
                    {
                        (await call).Should().Equal(Keyframes, "seed {0}, round {1}", seed, round);
                    }
                    catch (OperationCanceledException) when (plan.Cancels)
                    {
                    }
                }))
                .ToArray();

            await Task.WhenAll(callers).WaitAsync(Deadline);
            (await probe.GetKeyframesAsync(_file).WaitAsync(Deadline)).Should().Equal(Keyframes, "seed {0}, round {1}", seed, round);
        }
    }

    /// <summary>Answers after a few turns of the thread pool, and stops at any of them when its token says so.</summary>
    private sealed class QuickRunner(int turns) : IFfprobeRunner
    {
        public Task RunLinesAsync(FfmpegArgs args, Action<string> onLine, CancellationToken ct = default) =>
            FfprobeCsv.LinesAsync(this, args, onLine, ct);

        public async Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
        {
            for (var i = 0; i <= turns; i++)
            {
                await Task.Yield();
                ct.ThrowIfCancellationRequested();
            }

            return Packets;
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(Deadline);
        while (!condition())
        {
            await Task.Delay(5, limit.Token);
        }
    }
}
