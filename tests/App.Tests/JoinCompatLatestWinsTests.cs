using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-215 — Join's live compatibility check is latest-wins. Every add, remove and move asks the engine again, and the
/// answers can come back in any order: only the answer for the list as it now is may set the banner,
/// <see cref="JoinViewModel.IsCompatible"/> and <see cref="JoinViewModel.Compat"/>.
///
/// <para>The engine here answers when the test says so and <b>ignores its token</b>, so what is tested is that a stale
/// answer is not applied, not that the engine stopped in time. The token is asserted on its own.</para>
/// </summary>
public sealed class JoinCompatLatestWinsTests
{
    private const string ClipA = @"C:\videos\a.mp4";
    private const string ClipB = @"C:\videos\b.mp4";
    private const string ClipC = @"C:\videos\c.mp4";

    private const string Baseline = "Add at least 2 files to join.";

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(10);

    // SPEC-012#I44 — the dangerous order: the earlier list was fine, the list as it now is is not. The late "fine" must
    // not turn the banner green or open Run.
    [Fact]
    public async Task ALateAnswerForAnEarlierList_ArrivingAfterTheNewerOne_ChangesNothing()
    {
        var (vm, engine, _) = Build();
        var add = vm.AddFilesAsync(new[] { ClipA, ClipB, ClipC });
        vm.RemoveCommand.Execute(vm.Items[2]);
        engine.Checks.Should().HaveCount(2, "the add and the remove each asked");
        var newer = Refused("clips differ");

        engine.Checks[1].Answer.SetResult(newer);
        await WaitUntil(() => ReferenceEquals(vm.Compat, newer));

        engine.Checks[0].Answer.SetResult(CompatReport.Ok());
        await add.WaitAsync(Deadline);

        vm.Compat.Should().BeSameAs(newer);
        vm.IsCompatible.Should().BeFalse();
        vm.CompatSummary.Should().Be("Cannot join — clips differ");
    }

    // SPEC-012#I44 — the other order: the earlier answer comes first, while the newer question is still open.
    [Fact]
    public async Task ALateAnswerForAnEarlierList_ArrivingBeforeTheNewerOne_IsNotShownEither()
    {
        var (vm, engine, _) = Build();
        var add = vm.AddFilesAsync(new[] { ClipA, ClipB, ClipC });
        vm.RemoveCommand.Execute(vm.Items[2]);

        engine.Checks[0].Answer.SetResult(Refused("the clip that was removed differs"));
        await add.WaitAsync(Deadline);

        vm.Compat.Should().BeNull();
        vm.CompatSummary.Should().Be(Baseline, "no answer for the list as it now is has come yet");

        engine.Checks[1].Answer.SetResult(CompatReport.Ok());
        await WaitUntil(() => vm.IsCompatible);

        vm.CompatSummary.Should().Be("2 clips ready to join.");
    }

    // SPEC-012#I44 — a reorder supersedes the same way a remove does.
    [Fact]
    public async Task ALateAnswerForAnEarlierOrder_ChangesNothing()
    {
        var (vm, engine, _) = Build();
        var add = vm.AddFilesAsync(new[] { ClipA, ClipB });
        var move = vm.MoveAsync(0, 1);
        engine.Checks[1].Paths.Should().Equal(ClipB, ClipA);

        engine.Checks[1].Answer.SetResult(CompatReport.Ok());
        await move.WaitAsync(Deadline);
        engine.Checks[0].Answer.SetResult(Refused("the old order"));
        await add.WaitAsync(Deadline);

        vm.IsCompatible.Should().BeTrue();
        vm.CompatSummary.Should().Be("2 clips ready to join.");
    }

    // SPEC-012#I44 — two passes over one unchanged list: the later one is the newest.
    [Fact]
    public async Task TwoPassesOverTheSameList_OnlyTheLaterOneSetsTheVerdict()
    {
        var (vm, engine, _) = Build();
        var add = vm.AddFilesAsync(new[] { ClipA, ClipB });
        var again = vm.RefreshCompatAsync();

        engine.Checks[1].Answer.SetResult(CompatReport.Ok());
        await again.WaitAsync(Deadline);
        engine.Checks[0].Answer.SetResult(Refused("asked first"));
        await add.WaitAsync(Deadline);

        vm.IsCompatible.Should().BeTrue();
        vm.CompatSummary.Should().Be("2 clips ready to join.");
    }

    // SPEC-012#I44 — a superseded pass that throws says nothing.
    [Fact]
    public async Task ASupersededPassThatThrows_SaysNothing()
    {
        var (vm, engine, _) = Build();
        var add = vm.AddFilesAsync(new[] { ClipA, ClipB });
        var move = vm.MoveAsync(0, 1);

        engine.Checks[1].Answer.SetResult(CompatReport.Ok());
        await move.WaitAsync(Deadline);
        engine.Checks[0].Answer.SetException(new InvalidOperationException("boom"));
        await add.WaitAsync(Deadline);

        vm.IsCompatible.Should().BeTrue();
        vm.CompatSummary.Should().Be("2 clips ready to join.");
        vm.Compat.Should().NotBeNull();
    }

    // SPEC-012#I44 — down to one clip there is nothing to ask, and the pass still in flight must not answer for it.
    [Fact]
    public async Task RemovingDownToOneClip_KeepsTheBaselineWhenThePassInFlightEnds()
    {
        var (vm, engine, _) = Build();
        var add = vm.AddFilesAsync(new[] { ClipA, ClipB });
        vm.RemoveCommand.Execute(vm.Items[1]);

        engine.Checks[0].Answer.SetResult(CompatReport.Ok());
        await add.WaitAsync(Deadline);

        vm.Compat.Should().BeNull();
        vm.IsCompatible.Should().BeFalse();
        vm.CompatSummary.Should().Be(Baseline);
    }

    // SPEC-012#I44 — Clear resets the verdict without asking, so it supersedes too.
    [Fact]
    public async Task Clear_KeepsTheBaselineWhenThePassInFlightEnds()
    {
        var (vm, engine, _) = Build();
        var add = vm.AddFilesAsync(new[] { ClipA, ClipB });
        vm.Clear();

        engine.Checks[0].Answer.SetResult(CompatReport.Ok());
        await add.WaitAsync(Deadline);

        vm.Compat.Should().BeNull();
        vm.IsCompatible.Should().BeFalse();
        vm.CompatSummary.Should().Be(Baseline);
        engine.Checks[0].Token.IsCancellationRequested.Should().BeTrue();
    }

    // SPEC-012#I44 — an add probes each new clip before it asks; the pass in flight must not answer for the longer list.
    [Fact]
    public async Task APassEndingWhileANewClipIsStillProbed_SetsNoVerdictForTheLongerList()
    {
        var (vm, engine, probe) = Build();
        var first = vm.AddFilesAsync(new[] { ClipA, ClipB });
        probe.Held = ClipC;
        var second = vm.AddFilesAsync(new[] { ClipC });
        engine.Checks.Should().HaveCount(1, "the second add is still probing its clip");

        engine.Checks[0].Answer.SetResult(CompatReport.Ok());
        await first.WaitAsync(Deadline);

        vm.IsCompatible.Should().BeFalse("the third clip has not been checked");
        vm.CompatSummary.Should().Be(Baseline);

        probe.Release();
        await WaitUntil(() => engine.Checks.Count == 2);
        engine.Checks[1].Answer.SetResult(CompatReport.Ok());
        await second.WaitAsync(Deadline);

        vm.CompatSummary.Should().Be("3 clips ready to join.");
        vm.IsCompatible.Should().BeTrue();
    }

    // SPEC-012#I44 — the pass that is superseded is told to stop; the newest is not.
    [Fact]
    public async Task ASupersededPass_HasItsTokenCancelled()
    {
        var (vm, engine, _) = Build();
        var add = vm.AddFilesAsync(new[] { ClipA, ClipB });
        engine.Checks[0].Token.IsCancellationRequested.Should().BeFalse();

        var move = vm.MoveAsync(0, 1);

        engine.Checks[0].Token.IsCancellationRequested.Should().BeTrue();
        engine.Checks[1].Token.IsCancellationRequested.Should().BeFalse();

        engine.Checks[1].Answer.SetResult(CompatReport.Ok());
        engine.Checks[0].Answer.SetCanceled();
        await Task.WhenAll(add, move).WaitAsync(Deadline);
        vm.CompatSummary.Should().Be("2 clips ready to join.");
    }

    // A pass that ended keeps no token source behind: cancelling a disposed one would throw on the next change.
    [Fact]
    public async Task AFinishedPass_LeavesNothingForTheNextChangeToCancel()
    {
        var (vm, engine, _) = Build();
        var add = vm.AddFilesAsync(new[] { ClipA, ClipB });
        engine.Checks[0].Answer.SetResult(CompatReport.Ok());
        await add.WaitAsync(Deadline);

        var move = vm.MoveAsync(0, 1);
        engine.Checks[1].Answer.SetResult(Refused("new order"));
        await move.WaitAsync(Deadline);

        vm.CompatSummary.Should().Be("Cannot join — new order");
    }

    // SPEC-012#I10 — the newest pass cancelled by its own caller is not superseded, so it still says it could not verify.
    [Fact]
    public async Task TheNewestPass_CancelledByItsCaller_StillSaysItCouldNotVerify()
    {
        var (vm, engine, _) = Build();
        var add = vm.AddFilesAsync(new[] { ClipA, ClipB });
        engine.Checks[0].Answer.SetResult(CompatReport.Ok());
        await add.WaitAsync(Deadline);

        using var caller = new CancellationTokenSource();
        var again = vm.RefreshCompatAsync(caller.Token);
        caller.Cancel();
        engine.Checks[1].Token.IsCancellationRequested.Should().BeTrue("the caller's token reaches the engine");
        engine.Checks[1].Answer.SetCanceled();
        await again.WaitAsync(Deadline);

        vm.IsCompatible.Should().BeFalse();
        vm.CompatSummary.Should().StartWith("Could not verify compatibility:");
    }

    // ---- Helpers ----------------------------------------------------------------------------

    private static (JoinViewModel Vm, GatedCompatEngine Engine, HoldingProbe Probe) Build()
    {
        var engine = new GatedCompatEngine();
        var probe = new HoldingProbe();
        return (new JoinViewModel(engine, probe, new FakeSettings()), engine, probe);
    }

    private static CompatReport Refused(string detail)
        => CompatReport.Incompatible(new[] { new Mismatch("codec", detail) });

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var limit = new CancellationTokenSource(Deadline);
        while (!condition())
        {
            await Task.Delay(5, limit.Token);
        }
    }

    private sealed record Check(IReadOnlyList<string> Paths, CancellationToken Token)
    {
        public TaskCompletionSource<CompatReport> Answer { get; } = new();
    }

    /// <summary>Answers each compatibility check when the test does.</summary>
    private sealed class GatedCompatEngine : IJoinEngine
    {
        public List<Check> Checks { get; } = new();

        public Task<CompatReport> CheckCompatibilityAsync(
            IReadOnlyList<string> inputPaths, CancellationToken ct = default)
        {
            var check = new Check(inputPaths.ToList(), ct);
            Checks.Add(check);
            return check.Answer.Task;
        }

        public Task<JoinResult> JoinAsync(
            JoinRequest req,
            IProgress<double>? progress = null,
            CancellationToken ct = default,
            IProgress<VideoSplitJoiner.Core.Ffmpeg.OperationStatus>? status = null)
            => Task.FromResult(JoinResult.Ok(req.OutputPath));
    }

    /// <summary>Probes at once, but for the one path the test holds until <see cref="Release"/>.</summary>
    private sealed class HoldingProbe : IMediaProbe
    {
        private readonly TaskCompletionSource _released = new();
        private readonly BulkFakeProbe _inner = new();

        public string? Held { get; set; }

        public void Release() => _released.TrySetResult();

        public async Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default)
        {
            if (string.Equals(path, Held, StringComparison.Ordinal))
            {
                await _released.Task.ConfigureAwait(true);
            }

            return await _inner.ProbeAsync(path, ct).ConfigureAwait(true);
        }

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default)
            => _inner.GetKeyframesAsync(path, ct);

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested)
            => _inner.SnapToNearestKeyframe(keyframes, requested);

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => _inner.AverageGop(keyframes);
    }
}
