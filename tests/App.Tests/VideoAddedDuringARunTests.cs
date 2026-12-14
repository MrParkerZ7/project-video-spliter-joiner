using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-298 — Overwrite never writes over a video added to the list while a batch is running. These drive the real view
/// model and the real engines on real scratch files; only ffmpeg is faked.
/// </summary>
public sealed class VideoAddedDuringARunTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-t298-" + Guid.NewGuid().ToString("N"));

    public VideoAddedDuringARunTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private string Write(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>Writes "cut" where ffmpeg would write, after running <see cref="DuringCut"/> with the run's number.</summary>
    private sealed class HookedRunner : IFfmpegRunner
    {
        private int _runs;

        public Func<int, Task>? DuringCut { get; set; }

        public async Task<FfmpegResult> RunAsync(
            FfmpegArgs args,
            TimeSpan? totalDuration = null,
            IProgress<double>? progress = null,
            CancellationToken ct = default)
        {
            var tokens = args.ToList().ToList();
            if (DuringCut is { } hook)
            {
                await hook(++_runs);
            }

            var output = tokens[^1];
            if (output.Contains("%03d", StringComparison.Ordinal))
            {
                var at = tokens.IndexOf("-segment_times");
                var parts = at < 0 ? 1 : tokens[at + 1].Split(',').Length + 1;
                for (var i = 0; i < parts; i++)
                {
                    File.WriteAllText(output.Replace("%03d", i.ToString("000")), "cut");
                }
            }
            else
            {
                File.WriteAllText(output, "cut");
            }

            return new FfmpegResult(0, new List<string>().AsReadOnly());
        }
    }

    private static (BulkCutViewModel Vm, BulkFakeProbe Probe, HookedRunner Runner) Build()
    {
        var probe = new BulkFakeProbe();
        var runner = new HookedRunner();
        var split = new SplitEngine(runner, probe);
        var engine = new BulkTrimEngine(split, new KeptMiddleRequestBuilder(probe));
        var vm = new BulkCutViewModel(probe, split, new FakeThumbnailService(), new FakeSettings(), engine);
        return (vm, probe, runner);
    }

    private static async Task AddRowAsync(BulkCutViewModel vm, BulkFakeProbe probe, string path)
    {
        probe.SetUniform(path, TimeSpan.FromSeconds(10), 1);
        await vm.AddFilesAsync(new[] { path });
        vm.Items.Single(i => i.Path == path).IntroEnd.Requested = TimeSpan.FromSeconds(3);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task Overwrite_NeverWritesOverAVideoAddedWhileTheRunIsGoing()
    {
        var (vm, probe, runner) = Build();
        var a = Write("a.mp4", "FIRST");
        var b = Write("b.mp4", "SECOND");
        var theirs = Write("b_trimmed.mp4", "THEIR-VIDEO"); // b.mp4's default output name, not in the list yet
        await AddRowAsync(vm, probe, a);
        await AddRowAsync(vm, probe, b);
        vm.Overwrite = true;

        runner.DuringCut = async run =>
        {
            if (run == 1)
            {
                probe.SetUniform(theirs, TimeSpan.FromSeconds(10), 1);
                await vm.AddFilesAsync(new[] { theirs }); // while a is being cut
            }
        };
        await vm.RunBatchAsync();

        File.ReadAllText(theirs).Should().Be("THEIR-VIDEO", "a listed video is never written over");
        File.ReadAllText(Path.Combine(_dir, "b_trimmed_2.mp4")).Should().Be("cut", "b's output takes a numbered name");
        File.ReadAllText(Path.Combine(_dir, "a_trimmed.mp4")).Should().Be("cut");
        Directory.GetFiles(_dir).Select(Path.GetFileName).Should().BeEquivalentTo(
            new[] { "a.mp4", "a_trimmed.mp4", "b.mp4", "b_trimmed.mp4", "b_trimmed_2.mp4" },
            "no working file is left beside the videos");
    }

    // The same, added while the very row that would replace it is being written.
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task Overwrite_NeverWritesOverAVideoAddedWhileItsOwnRowIsBeingCut()
    {
        var (vm, probe, runner) = Build();
        var a = Write("a.mp4", "FIRST");
        var theirs = Write("a_trimmed.mp4", "THEIR-VIDEO");
        await AddRowAsync(vm, probe, a);
        vm.Overwrite = true;

        runner.DuringCut = async _ =>
        {
            probe.SetUniform(theirs, TimeSpan.FromSeconds(10), 1);
            await vm.AddFilesAsync(new[] { theirs });
        };
        await vm.RunBatchAsync();

        File.ReadAllText(theirs).Should().Be("THEIR-VIDEO");
        File.ReadAllText(Path.Combine(_dir, "a_trimmed_2.mp4")).Should().Be("cut");
        vm.LastRunOutputPath.Should().Be(Path.Combine(_dir, "a_trimmed_2.mp4"), "the run reports the name it used");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task Overwrite_StillReplacesAnEarlierOutputWhenTheAddedVideoIsAnother()
    {
        var (vm, probe, runner) = Build();
        var a = Write("a.mp4", "FIRST");
        var earlier = Write("a_trimmed.mp4", "AN-EARLIER-OUTPUT");
        var other = Write("other.mp4", "ANOTHER");
        await AddRowAsync(vm, probe, a);
        vm.Overwrite = true;

        runner.DuringCut = async _ =>
        {
            probe.SetUniform(other, TimeSpan.FromSeconds(10), 1);
            await vm.AddFilesAsync(new[] { other });
        };
        await vm.RunBatchAsync();

        File.ReadAllText(earlier).Should().Be("cut");
        File.ReadAllText(other).Should().Be("ANOTHER");
    }
}
