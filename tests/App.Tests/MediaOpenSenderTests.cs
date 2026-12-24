using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Media;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-289 (SPEC-013 I104) — <see cref="MediaOpenSender"/>, the WPF-free half of the player's refused-open retry: FFME's <c>Open</c>
/// returns <c>false</c>, with no event, when the previous open's command is still finishing. Driven over a real
/// <see cref="MediaOpenGate"/> and <see cref="MediaReopenGuard"/>, with the element's <c>Open</c> as a scripted function and the
/// pause between attempts recorded instead of waited for. <see cref="FfmeMediaPlayer"/>'s own wiring has no unit test (it is verified
/// on the running app, with fresh-process loops of a forced A, B, A).
/// </summary>
public sealed class MediaOpenSenderTests
{
    private static readonly Uri A = new(@"file:///C:/videos/a.mp4");

    private sealed class Settled : IReopenTarget
    {
        public bool IsReopenable { get; set; } = true;

        public bool IsDetached => false;
    }

    private sealed class Rig
    {
        public Rig(Settled? target = null, MediaReopenGuard? guard = null)
        {
            Target = target ?? new Settled();
            Guard = guard ?? new MediaReopenGuard(Target);
            Gate = new MediaOpenGate(Guard);
            Sender = new MediaOpenSender(
                Gate,
                Guard,
                delay: d =>
                {
                    Delays.Add(d);
                    OnDelay?.Invoke(Delays.Count);
                    return Task.CompletedTask;
                },
                failureCount: () => Failures + Gate.FailureCount,
                fail: m => Reported.Add(m));
            Generation = Guard.RequestOpen();
            Gate.Sent(Generation, A);
        }

        public Settled Target { get; }

        public MediaReopenGuard Guard { get; }

        public MediaOpenGate Gate { get; }

        public MediaOpenSender Sender { get; }

        public long Generation { get; set; }

        public int Failures { get; set; }

        public List<TimeSpan> Delays { get; } = new();

        public List<string> Reported { get; } = new();

        public Action<int>? OnDelay { get; set; }

        public bool ElementPresent { get; set; } = true;

        public int Calls { get; private set; }

        /// <summary>The element's Open: each call returns the next scripted result (<c>false</c> = refused), then <c>true</c>.</summary>
        public Task SendWith(params bool[] results)
        {
            var script = new Queue<bool>(results);
            return Sender.SendAsync(
                Generation,
                () =>
                {
                    Calls++;
                    return Task.FromResult(script.Count > 0 ? script.Dequeue() : true);
                },
                () => ElementPresent);
        }
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task AnAcceptedOpen_IsSentOnce_WithNoPauseAndNoReport()
    {
        var rig = new Rig();

        await rig.SendWith(true);

        rig.Calls.Should().Be(1);
        rig.Delays.Should().BeEmpty();
        rig.Reported.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task TheFirstSend_RunsBeforeSendAsyncFirstYields()
    {
        var rig = new Rig();
        var sentBeforeReturn = false;

        var task = rig.Sender.SendAsync(rig.Generation, () => { sentBeforeReturn = true; return Task.FromResult(true); }, () => true);

        sentBeforeReturn.Should().BeTrue("the caller's Sent and the element's Open stay one step");
        await task;
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARefusedOpen_IsSentAgain_AfterAPause_AndThenAccepted()
    {
        var rig = new Rig();

        await rig.SendWith(false, true);

        rig.Calls.Should().Be(2);
        rig.Delays.Should().Equal(TimeSpan.FromMilliseconds(60));
        rig.Reported.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task AnOpenRefusedEveryTime_IsSentTheBoundedNumberOfTimes_WithDoublingPauses_ThenReportedOnce()
    {
        var rig = new Rig();

        await rig.SendWith(false, false, false, false, false, false, false, false, false);

        rig.Calls.Should().Be(MediaOpenGate.MaxOpenAttempts);
        rig.Delays.Should().HaveCount(MediaOpenGate.MaxOpenAttempts);
        rig.Delays[0].Should().Be(TimeSpan.FromMilliseconds(60));
        rig.Delays[1].Should().Be(TimeSpan.FromMilliseconds(120));
        rig.Reported.Should().Equal(MediaOpenSender.ExhaustedMessage);
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARefusalThatComesWithAReportedFailure_IsThatFailure_AndIsNotSentAgain()
    {
        var rig = new Rig();
        rig.OnDelay = _ => { };   // the pause is where the posted MediaFailed lands
        var task = rig.Sender.SendAsync(
            rig.Generation,
            () =>
            {
                rig.Failures++;   // MediaFailed was raised for this open
                return Task.FromResult(false);
            },
            () => true);

        await task;

        rig.Delays.Should().HaveCount(1, "it waited for the failure to land, then saw it");
        rig.Reported.Should().BeEmpty("the failure was reported by the element's own MediaFailed, not repeated here");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task AFailureThatLandsDuringThePause_IsNotRetried()
    {
        var rig = new Rig();
        rig.OnDelay = _ => rig.Failures++;

        await rig.SendWith(false, true);

        rig.Calls.Should().Be(1);
        rig.Reported.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task AnEarlierOpensFailure_LandingDuringThePause_DoesNotStopTheRetry()
    {
        // T-290: file X failed, its event waits on a busy UI thread; the next open is refused and the event lands in its pause.
        var rig = new Rig();
        rig.Generation = rig.Guard.RequestOpen();
        rig.Gate.Sent(rig.Generation, new Uri(@"file:///C:/videos/b.mp4"));
        var shown = true;
        rig.OnDelay = _ => shown = rig.Gate.OnFailed($"Could not open '{A.LocalPath}'. Error -2: No such file or directory");

        await rig.SendWith(false, true);

        rig.Calls.Should().Be(2, "the failure was the earlier file's: this refused open is still sent again");
        shown.Should().BeFalse();
        rig.Reported.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARefusedOpen_ANewerOpenReplacedDuringThePause_IsNotSentAgain_NorReported()
    {
        var rig = new Rig();
        rig.OnDelay = _ => rig.Guard.RequestOpen();

        await rig.SendWith(false, true);

        rig.Calls.Should().Be(1);
        rig.Reported.Should().BeEmpty("nobody wants that open any more, and no failure is shown for it");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARefusedOpen_TheElementThenBegan_IsNotSentAgain_NorReported()
    {
        var rig = new Rig();
        rig.OnDelay = _ => rig.Gate.OnOpening(new object(), A);   // MediaOpening arrived during the pause: it was only slow, not refused

        await rig.SendWith(false, true);

        rig.Calls.Should().Be(1);
        rig.Reported.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARefusedOpen_TheOpenThenWasReported_IsNotSentAgain_NorReported()
    {
        var rig = new Rig();
        rig.OnDelay = _ => rig.Gate.ShouldReportOpened(A);

        await rig.SendWith(false, true);

        rig.Calls.Should().Be(1);
        rig.Reported.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARefusedOpen_TheElementWasDetachedDuringTheWait_IsNotSentAgain()
    {
        var rig = new Rig();
        rig.OnDelay = _ => rig.ElementPresent = false;

        await rig.SendWith(false, true);

        rig.Calls.Should().Be(1);
        rig.Reported.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARefusedOpen_WhileTheElementIsStillClosing_ReportsTheClosingMessage_OnceTheGuardGivesUp()
    {
        var target = new Settled();
        var clock = DateTime.UtcNow;
        var guard = new MediaReopenGuard(
            target,
            settleTimeout: TimeSpan.FromSeconds(1),
            poll: TimeSpan.FromMilliseconds(10),
            delay: (_, _) => { clock += TimeSpan.FromSeconds(2); return Task.CompletedTask; },
            now: () => clock);
        var rig = new Rig(target, guard);
        rig.OnDelay = _ => target.IsReopenable = false;   // the element is transitional again when the retry waits for it

        await rig.SendWith(false, true);

        rig.Calls.Should().Be(1);
        rig.Reported.Should().Equal(MediaOpenSender.StillClosingMessage);
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARefusedOpen_TheElementBeganWhileTheRetryWaitedToSettle_IsNotSentAgain()
    {
        // The pause judged it a refusal; then, while the guard waits for the element to settle, the slow open's MediaOpening arrives.
        var target = new Settled();
        Rig? rig = null;
        var guard = new MediaReopenGuard(
            target,
            settleTimeout: TimeSpan.FromSeconds(5),
            poll: TimeSpan.FromMilliseconds(10),
            delay: (_, _) =>
            {
                target.IsReopenable = true;
                rig!.Gate.OnOpening(new object(), A);
                return Task.CompletedTask;
            },
            now: () => DateTime.UtcNow);
        rig = new Rig(target, guard);
        rig.OnDelay = _ => target.IsReopenable = false;

        await rig.SendWith(false, true);

        rig.Calls.Should().Be(1, "the open began while the retry waited: sending it again would open the same file twice");
        rig.Reported.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task AnOpenThatThrows_IsReportedOnce_AndNotSentAgain()
    {
        var rig = new Rig();

        await rig.Sender.SendAsync(rig.Generation, () => throw new InvalidOperationException("boom"), () => true);

        rig.Reported.Should().Equal("boom");
        rig.Delays.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task AnOpenTaskThatFaults_IsReportedOnce_AndNotSentAgain()
    {
        var rig = new Rig();

        await rig.Sender.SendAsync(rig.Generation, () => Task.FromException<bool>(new InvalidOperationException("faulted")), () => true);

        rig.Reported.Should().Equal("faulted");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task TheRetriedOpen_IsTheSameDelegate_SoAStreamOpenReusesItsStream()
    {
        var rig = new Rig();
        var calls = 0;
        Func<Task<bool>> open = () => Task.FromResult(++calls >= 3);

        await rig.Sender.SendAsync(rig.Generation, open, () => true);

        calls.Should().Be(3);
        rig.Delays.Should().Equal(TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(120));
    }

    // T-328: two files asked for in one UI callback. FFME sets IsOpening only once an open's command runs, so the element still
    // reads settled when the second one asks; the guard has to wait for the first command all the same.
    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ASecondOpen_AskedBeforeTheFirstHasBegun_WaitsForIt()
    {
        var rig = new Rig();   // the element reads settled throughout: its flags are not yet set
        var first = new TaskCompletionSource<bool>();
        var sending = rig.Sender.SendAsync(rig.Generation, () => first.Task, () => true);

        var second = rig.Guard.RequestOpen();
        var waiting = rig.Guard.WaitUntilReopenableAsync(second);

        waiting.IsCompleted.Should().BeFalse("the first open's command has not ended: a second Open now can run before it");
        first.SetResult(true);
        (await waiting).Should().Be(ReopenDecision.Open);
        await sending;
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ANullDependency_IsRefused()
    {
        var target = new Settled();
        var guard = new MediaReopenGuard(target);
        var gate = new MediaOpenGate(guard);

        Action[] bad =
        {
            () => new MediaOpenSender(null!, guard, _ => Task.CompletedTask, () => 0, _ => { }),
            () => new MediaOpenSender(gate, null!, _ => Task.CompletedTask, () => 0, _ => { }),
            () => new MediaOpenSender(gate, guard, null!, () => 0, _ => { }),
            () => new MediaOpenSender(gate, guard, _ => Task.CompletedTask, null!, _ => { }),
            () => new MediaOpenSender(gate, guard, _ => Task.CompletedTask, () => 0, null!),
        };

        foreach (var make in bad)
        {
            make.Should().Throw<ArgumentNullException>();
        }
    }
}
