using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.App.Views;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-298 and T-303 — a video added to the list while a batch or a join is running is never written over. These drive the
/// real view models and the real engines on real scratch files; only ffmpeg is faked.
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

    // ---- Join (T-303) -----------------------------------------------------------------------

    private async Task<(JoinViewModel Vm, BulkFakeProbe Probe, HookedRunner Runner)> BuildJoinAsync(string output)
    {
        var probe = new BulkFakeProbe();
        var runner = new HookedRunner();
        var vm = new JoinViewModel(new JoinEngine(runner, probe), probe, new FakeSettings());
        await vm.AddFilesAsync(new[] { Write("a.mp4", "FIRST"), Write("b.mp4", "SECOND") });
        vm.OutputPath = output;
        return (vm, probe, runner);
    }

    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Join_NeverWritesOverAVideoAddedWhileItRuns()
    {
        var theirs = Write("joined.mp4", "THEIR-VIDEO"); // the output name, not in the list yet
        var (vm, _, runner) = await BuildJoinAsync(theirs);
        vm.Overwrite = true;
        runner.DuringCut = async _ => await vm.AddFilesAsync(new[] { theirs });

        await vm.RunJoinAsync();

        var numbered = Path.Combine(_dir, "joined_2.mp4");
        File.ReadAllText(theirs).Should().Be("THEIR-VIDEO", "a listed video is never written over");
        File.ReadAllText(numbered).Should().Be("cut", "the joined file takes a numbered name");
        vm.LastResult!.OutputPath.Should().Be(numbered);
        vm.Operation.ResultSummary.Should().Be("Joined 2 clips → joined_2.mp4 (joined.mp4 was not written over)");
        Directory.GetFiles(_dir).Select(Path.GetFileName).Should().BeEquivalentTo(
            new[] { "a.mp4", "b.mp4", "joined.mp4", "joined_2.mp4" },
            "no working file is left beside the videos");
    }

    // The line that says which file was left alone is long: it has to wrap inside the completed surface, with Open
    // folder still inside it.
    [Trait("serves-spec", "SPEC-012")]
    [Fact]
    public void Join_ALongResultLine_Wraps_AndKeepsOpenFolderInside()
    {
        var failures = new List<string>();

        StaViewHarness.OnSta(() =>
        {
            var probe = new BulkFakeProbe();
            var view = new JoinView
            {
                DataContext = new JoinViewModel(new JoinEngine(new HookedRunner(), probe), probe, new FakeSettings()),
            };

            foreach (var (w, h) in StaViewHarness.Sizes)
            {
                StaViewHarness.LayOut(view, w, h);
                var summary = StaViewHarness.Find<TextBlock>(view, "CompletedSummary")!;
                var button = StaViewHarness.Find<Button>(view, "OpenOutputFolderButton")!;

                DependencyObject node = summary;
                Border? surface = null;
                while (surface is null && (node = VisualTreeHelper.GetParent(node)) is not null)
                {
                    surface = node as Border;
                }

                surface!.Visibility = Visibility.Visible; // bound to IsCompleted; forced for the measure
                summary.Text = "Joined 2 clips → Family trip 2026 day two_2.mp4 (Family trip 2026 day two.mp4 was not written over)";
                StaViewHarness.LayOut(view, w, h);

                Rect Bounds(FrameworkElement e) => e.TransformToAncestor(view).TransformBounds(new Rect(e.RenderSize));
                var edge = Bounds(surface).Right;
                if (Bounds(summary).Right > edge + 0.5 || Bounds(button).Right > edge + 0.5)
                {
                    failures.Add($"at {w}px the line ends at {Bounds(summary).Right:0} and Open folder at "
                        + $"{Bounds(button).Right:0}, past the surface's {edge:0}");
                }
            }
        });

        failures.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Join_StillReplacesAnEarlierOutputWhenTheAddedVideoIsAnother()
    {
        var earlier = Write("joined.mp4", "AN-EARLIER-OUTPUT");
        var other = Write("other.mp4", "ANOTHER");
        var (vm, _, runner) = await BuildJoinAsync(earlier);
        vm.Overwrite = true;
        runner.DuringCut = async _ => await vm.AddFilesAsync(new[] { other });

        await vm.RunJoinAsync();

        File.ReadAllText(earlier).Should().Be("cut");
        File.ReadAllText(other).Should().Be("ANOTHER");
        vm.Operation.ResultSummary.Should().Be("Joined 2 clips → joined.mp4");
    }

    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Join_WithoutOverwrite_NeverWritesOverAFileThatAppearedWhileItRan()
    {
        var output = Path.Combine(_dir, "joined.mp4");
        var (vm, _, runner) = await BuildJoinAsync(output);
        runner.DuringCut = _ =>
        {
            Write("joined.mp4", "APPEARED");
            return Task.CompletedTask;
        };

        await vm.RunJoinAsync();

        File.ReadAllText(output).Should().Be("APPEARED", "Overwrite is off");
        File.ReadAllText(Path.Combine(_dir, "joined_2.mp4")).Should().Be("cut");
    }
}
