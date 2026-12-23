using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Media;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Tests;
using Xunit;
using MediaElement = Unosquare.FFME.MediaElement;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-198 at the screens: what the user takes off a screen is no longer read. Over the real <see cref="MediaProbe"/> and an
/// ffprobe that reads on until it is answered or stopped, so the scans counted here are the ones that would read a disk.
/// </summary>
public sealed class AbandonedScanTests : IDisposable
{
    private const string Metadata = """
        {"streams":[{"index":0,"codec_name":"h264","codec_type":"video","width":1920,"height":1080,"pix_fmt":"yuv420p"}],
         "format":{"format_name":"matroska,webm","duration":"60.000000","start_time":"0.000000"}}
        """;

    private const string Packets = """
        {"packets":[
          {"pts_time":"0.000000","dts_time":"0.000000","flags":"K__"},
          {"pts_time":"2.000000","dts_time":"2.000000","flags":"K__"}
        ]}
        """;

    private static readonly TimeSpan Deadline = ParkedFfprobeRunner.Deadline;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-t198-app-" + Guid.NewGuid().ToString("N"));

    public AbandonedScanTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Video(string name)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "not an MP4: " + name);
        return path;
    }

    // ---- Bulk Cut --------------------------------------------------------------------------------------------------------

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public async Task RemovedRows_KeepTheirPlaceUntilTheirScanHasEnded_SoNeverMoreThanThreeFilesAreRead()
    {
        var runner = new ParkedFfprobeRunner
        {
            Metadata = Metadata,
            SlowToStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var vm = new BulkCutViewModel(
            new MediaProbe(runner), new ThrowingFakeSplitEngine(), new FakeThumbnailService(), new FakeSettings(), new FakeBulkTrimEngine());
        await vm.AddFilesAsync(Enumerable.Range(0, 6).Select(i => Video($"{i}.mkv")).ToArray());
        var reading = new List<ParkedFfprobeRunner.Run>();
        for (var i = 0; i < 3; i++)
        {
            reading.Add(await runner.NextRunAsync());
        }

        var removed = vm.Items.Take(3).ToList();
        foreach (var row in removed)
        {
            vm.RemoveCommand.Execute(row);
        }

        await Task.WhenAll(removed.Select(r => r.CurrentScanTask)).WaitAsync(Deadline); // the rows are done with it at once
        await Task.WhenAll(reading.Select(r => r.WasStoppedAsync()));

        // Their ffprobes are told to stop and still there. A place given away now would put a fourth reader on the disk.
        var next = runner.NextRunAsync();
        (await Task.WhenAny(next, Task.Delay(300))).Should().NotBeSameAs(next, "no scan starts beside three that are still reading");
        runner.Reading.Should().Be(3);

        runner.SlowToStop.SetResult();
        (await next).Answer(Packets);
        (await runner.NextRunAsync()).Answer(Packets);
        (await runner.NextRunAsync()).Answer(Packets);
        await Task.WhenAll(vm.Items.Select(i => i.CurrentScanTask)).WaitAsync(Deadline);
        vm.Items.Should().HaveCount(3).And.OnlyContain(i => i.KeyframesReady);
        runner.Count.Should().Be(6);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public async Task ClearAll_StopsEveryScan_AndTheNextFilesAreScanned()
    {
        var runner = new ParkedFfprobeRunner { Metadata = Metadata };
        var vm = new BulkCutViewModel(
            new MediaProbe(runner), new ThrowingFakeSplitEngine(), new FakeThumbnailService(), new FakeSettings(), new FakeBulkTrimEngine());
        await vm.AddFilesAsync(Enumerable.Range(0, 5).Select(i => Video($"{i}.mkv")).ToArray());
        var reading = new[] { await runner.NextRunAsync(), await runner.NextRunAsync(), await runner.NextRunAsync() };

        vm.Clear();
        await Task.WhenAll(reading.Select(r => r.WasStoppedAsync()));

        // With no UI thread here, a place can go to a queued row a moment before Clear reaches it: its scan is stopped as well.
        var file = Video("next.mkv");
        await vm.AddFilesAsync(new[] { file });
        var run = await runner.NextRunAsync();
        while (!run.Args.Contains(file))
        {
            await run.WasStoppedAsync();
            run = await runner.NextRunAsync();
        }

        run.Answer(Packets);
        await vm.Items.Single().CurrentScanTask.WaitAsync(Deadline);
        vm.Items.Single().KeyframesReady.Should().BeTrue();
    }

    // ---- Split -----------------------------------------------------------------------------------------------------------

    private static SplitViewModel Split(ParkedFfprobeRunner runner) =>
        new(new MediaProbe(runner), new ThrowingFakeSplitEngine(), player: null, new FakeSettings());

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task Split_Clear_StopsTheScan()
    {
        var runner = new ParkedFfprobeRunner { Metadata = Metadata };
        var vm = Split(runner);
        await vm.LoadAsync(Video("a.mkv"));
        var run = await runner.NextRunAsync();

        vm.Clear();

        await run.WasStoppedAsync();
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task Split_LoadingAnotherFile_StopsTheFirstFilesScan()
    {
        var runner = new ParkedFfprobeRunner { Metadata = Metadata };
        var vm = Split(runner);
        await vm.LoadAsync(Video("a.mkv"));
        var first = await runner.NextRunAsync();

        await vm.LoadAsync(Video("b.mkv"));

        await first.WasStoppedAsync();
        var second = await runner.NextRunAsync();
        second.Token.IsCancellationRequested.Should().BeFalse();
        second.Answer(Packets);
        await WaitUntil(() => !vm.IsIndexingKeyframes);
        vm.Keyframes.Should().HaveCount(2);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task Split_LoadingTheSameFileAgain_KeepsItsRunningScan()
    {
        var runner = new ParkedFfprobeRunner { Metadata = Metadata };
        var vm = Split(runner);
        var file = Video("a.mkv");
        await vm.LoadAsync(file);
        var run = await runner.NextRunAsync();

        await vm.LoadAsync(file);

        run.Token.IsCancellationRequested.Should().BeFalse("the reload waits for the same scan");
        run.Answer(Packets);
        await WaitUntil(() => !vm.IsIndexingKeyframes);
        vm.Keyframes.Should().HaveCount(2);
        runner.Count.Should().Be(1, "a scan that is minutes into a large file is not started over");
    }

    // ---- The preview ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// For HEVC in a transport or program stream the preview waits for the same scan (T-311). It used to wait on no token, so for those
    /// files Clear never left the scan without a waiter and it ran on.
    /// </summary>
    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public void ThePreviewsWaitForTheKeyframes_EndsWhenItsFileIsUnloaded() => StaViewHarness.OnSta(() =>
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic;
        var probe = new WaitingHeadProbe();
        var player = new FfmeMediaPlayer(new MediaElement(), probe);
        typeof(FfmeMediaPlayer).GetField("_path", Any)!.SetValue(player, "a.ts");
        var source = typeof(FfmeMediaPlayer).GetField("_source", Any)!.GetValue(player);
        var learning = (Task)typeof(FfmeMediaPlayer).GetMethod("LearnKeyframesAsync", Any)!.Invoke(player, new[] { null, source })!;
        probe.Token.IsCancellationRequested.Should().BeFalse("the file is still in the preview");
        learning.IsCompleted.Should().BeFalse();

        player.Unload();

        probe.Token.IsCancellationRequested.Should().BeTrue("nobody is left to use the keyframes of an unloaded file");
    });

    private sealed class WaitingHeadProbe : IHeadKeyframeProbe
    {
        public CancellationToken Token { get; private set; }

        public Task<TimeSpan?> GetSecondKeyframeAsync(string path, CancellationToken ct = default) => Task.FromResult<TimeSpan?>(null);

        public Task<IReadOnlyList<KeyframeSeekPoint>?> GetKeyframeSeekPointsAsync(string path, CancellationToken ct = default)
        {
            Token = ct;
            return new TaskCompletionSource<IReadOnlyList<KeyframeSeekPoint>?>().Task.WaitAsync(ct);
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
