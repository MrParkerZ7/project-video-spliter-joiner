using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Tests;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-200 — the app's own probe keeps its keyframe scans between runs, and in this suite the default store is in the
/// suite's temp folder, never in the user's app data.
/// </summary>
public sealed class KeyframeStoreWiringTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), "vsj-kfwiring-" + Guid.NewGuid().ToString("N") + ".mkv");

    public KeyframeStoreWiringTests() => File.WriteAllText(_file, "not really a video");

    public void Dispose() => File.Delete(_file);

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task A_probe_over_the_default_store_keeps_a_scan_for_the_next_run_in_the_redirected_folder()
    {
        KeyframeDiskStore.DefaultFolder().Should().Be(Path.Combine(TestSettingsIsolation.Root, "keyframes"));

        var first = new MediaProbe(new CannedFfprobe(), KeyframeDiskStore.Default());
        await first.ProbeAsync(_file);
        var keyframes = await first.GetKeyframesAsync(_file);

        var runner = new CannedFfprobe();
        (await new MediaProbe(runner, KeyframeDiskStore.Default()).GetKeyframesAsync(_file)).Should().Equal(keyframes);
        runner.Calls.Should().Be(0);
    }

    // Asserted on the composition root's SOURCE, as ExactFallbackRowTests does for the same root: constructing the real
    // MainViewModel builds the FFME player. Without the store argument every test here stays green and nothing is kept.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void The_composition_root_gives_the_shared_probe_the_default_store()
    {
        var text = File.ReadAllText(RepoPaths.Source("src", "App", "ViewModels", "MainViewModel.cs"));

        text.Should().MatchRegex(
            @"var\s+probe\s*=\s*new\s+MediaProbe\(\s*ffprobeRunner\s*,\s*KeyframeDiskStore\.Default\(\)\s*,\s*KeyframeScanLog\.Default\(\)\s*\)");
    }

    // T-367: the suite's default log is in its temp folder, never in the user's log folder (T-140).
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void The_default_scan_log_of_this_suite_is_in_the_redirected_folder()
    {
        KeyframeScanLog.Default().LogPath.Should().Be(Path.Combine(TestSettingsIsolation.Root, "logs", "keyframe-scan.log"));
    }

    private sealed class CannedFfprobe : IFfprobeRunner
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task RunLinesAsync(FfmpegArgs args, Action<string> onLine, CancellationToken ct = default) =>
            FfprobeCsv.LinesAsync(this, args, onLine, ct);

        public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(args.ToList().Contains("-show_format")
                ? """{"streams":[{"index":0,"codec_name":"h264","codec_type":"video"}],"format":{"format_name":"matroska,webm","duration":"4.0"}}"""
                : """{"packets":[{"pts_time":"0.000000","dts_time":"0.000000","flags":"K__"},{"pts_time":"2.000000","dts_time":"2.000000","flags":"K__"}]}""");
        }
    }
}
