using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-295 — Split and Join sweep their temp files past a short hold, as the Exact cut does (T-285). A file can still be
/// held for a moment after a cancel: by a killed ffmpeg that has not finished exiting, or a scanner reading it.
/// </summary>
public sealed class HeldTempSweepTests : IDisposable
{
    private readonly string _dir;

    public HeldTempSweepTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t295-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private string Input(string name)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "placeholder");
        return path;
    }

    private static FakeProbe SplitProbe() => new(
        TimeSpan.FromSeconds(10),
        Enumerable.Range(0, 11).Select(i => TimeSpan.FromSeconds(i)).ToList());

    private static MediaInfo Clip() =>
        new(TimeSpan.FromSeconds(5), "mp4",
            new[] { new StreamInfo(0, "h264", "video", 1920, 1080, "yuv420p", null, null, "1/30") },
            new[] { new StreamInfo(1, "aac", "audio", null, null, null, 48000, 2, "1/48000") });

    private sealed class ClipProbe : IMediaProbe
    {
        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) =>
            Task.FromResult(ProbeResult.Success(Clip()));

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) =>
            throw new NotSupportedException();

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => throw new NotSupportedException();
    }

    /// <summary>
    /// Writes what ffmpeg would, keeps a handle on it, then cancels (or succeeds). <see cref="Holds"/> says which
    /// file is held: it gets the run's arguments.
    /// </summary>
    private sealed class HoldingRunner : IFfmpegRunner, IDisposable
    {
        private readonly Func<IReadOnlyList<string>, string> _holds;
        private readonly CancellationTokenSource? _cancel;
        private volatile FileStream? _held;

        public HoldingRunner(Func<IReadOnlyList<string>, string> holds, CancellationTokenSource? cancel)
        {
            _holds = holds;
            _cancel = cancel;
        }

        public FileStream? Held => _held;

        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args,
            TimeSpan? totalDuration = null,
            IProgress<double>? progress = null,
            CancellationToken ct = default)
        {
            var path = _holds(args.ToList());
            if (!File.Exists(path))
            {
                File.WriteAllText(path, "partial");
            }

            // FileShare.Read: ffmpeg's readers may look, nobody may delete.
            _held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (_cancel is not null)
            {
                _cancel.Cancel();
                throw new OperationCanceledException(ct);
            }

            var output = args.ToList()[^1];
            if (!File.Exists(output))
            {
                File.WriteAllText(output, "output");
            }

            return Task.FromResult(new FfmpegResult(0, Array.Empty<string>()));
        }

        public void Dispose() => _held?.Dispose();
    }

    private static Thread ReleaseAfter(HoldingRunner runner, int milliseconds)
    {
        var release = new Thread(() =>
        {
            SpinWait.SpinUntil(() => runner.Held is not null, TimeSpan.FromSeconds(30));
            Thread.Sleep(milliseconds);
            runner.Held?.Dispose();
        });
        release.Start();
        return release;
    }

    // ---- Split -------------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Split_CancelledWhileAPartIsHeldFor150Ms_LeavesNoTempFolder()
    {
        var input = Input("clip.mp4");
        var outDir = Path.Combine(_dir, "out");
        using var cts = new CancellationTokenSource();
        using var runner = new HoldingRunner(
            args => Path.Combine(Path.GetDirectoryName(args[^1])!, "held.bin"), cts);
        var engine = new SplitEngine(runner, SplitProbe());
        var release = ReleaseAfter(runner, 150);

        Func<Task> act = () => engine.SplitAsync(
            new SplitRequest(input, new[] { TimeSpan.FromSeconds(5) }, outDir), ct: cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        release.Join();

        Directory.GetDirectories(outDir, ".vsj-split-*").Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task Split_AHoldThatOutlastsTheWaits_NeverFailsASplitThatSucceeded()
    {
        var input = Input("clip.mp4");
        var outDir = Path.Combine(_dir, "out");
        using var runner = new HoldingRunner(
            args => Path.Combine(Path.GetDirectoryName(args[^1])!, "held.bin"), cancel: null);
        var waits = new List<TimeSpan>();
        var engine = new SplitEngine(runner, SplitProbe())
        {
            SweepDelay = wait => { waits.Add(wait); return Task.CompletedTask; },
        };

        var result = await engine.SplitAsync(new SplitRequest(
            input, new[] { TimeSpan.FromSeconds(5) }, outDir, SelectedSegmentIndices: new[] { 1 }));

        result.Segments.Should().ContainSingle().Which.Path.Should().Match(p => File.Exists(p));
        waits.Should().Equal(TempSweep.Backoff);
        Directory.GetDirectories(outDir, ".vsj-split-*").Should().HaveCount(1, "precondition: the delete really was refused");
    }

    // ---- Join --------------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Join_CancelledWhileItsOutputIsHeldFor150Ms_LeavesNoTempFile()
    {
        var a = Input("a.mp4");
        var b = Input("b.mp4");
        var outDir = Path.Combine(_dir, "out");
        using var cts = new CancellationTokenSource();
        using var runner = new HoldingRunner(args => args[^1], cts);
        var engine = new JoinEngine(runner, new ClipProbe());
        var release = ReleaseAfter(runner, 150);

        Func<Task> act = () => engine.JoinAsync(
            new JoinRequest(new[] { a, b }, Path.Combine(outDir, "joined.mp4")), ct: cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        release.Join();

        Directory.GetFiles(outDir).Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Join_CancelledWhileItsListFileIsHeldFor150Ms_LeavesNoListFile()
    {
        var a = Input("a.mp4");
        var b = Input("b.mp4");
        string? list = null;
        using var cts = new CancellationTokenSource();
        using var runner = new HoldingRunner(
            args => list = args[args.ToList().IndexOf("-i") + 1], cts);
        var engine = new JoinEngine(runner, new ClipProbe());
        var release = ReleaseAfter(runner, 150);

        Func<Task> act = () => engine.JoinAsync(
            new JoinRequest(new[] { a, b }, Path.Combine(_dir, "out", "joined.mp4")), ct: cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
        release.Join();

        list.Should().NotBeNull();
        File.Exists(list!).Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Join_AHoldThatOutlastsTheWaits_NeverFailsAJoinThatSucceeded()
    {
        var a = Input("a.mp4");
        var b = Input("b.mp4");
        var output = Path.Combine(_dir, "out", "joined.mp4");
        string? list = null;
        using var runner = new HoldingRunner(
            args => list = args[args.ToList().IndexOf("-i") + 1], cancel: null);
        var waits = new List<TimeSpan>();
        var engine = new JoinEngine(runner, new ClipProbe())
        {
            SweepDelay = wait => { waits.Add(wait); return Task.CompletedTask; },
        };

        var result = await engine.JoinAsync(new JoinRequest(new[] { a, b }, output));

        result.Success.Should().BeTrue();
        File.Exists(output).Should().BeTrue();
        waits.Should().Equal(TempSweep.Backoff);
        File.Exists(list!).Should().BeTrue("precondition: the delete really was refused");
        runner.Dispose();
        File.Delete(list!);
    }
}
