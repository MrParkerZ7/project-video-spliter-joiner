using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Media;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-290 (SPEC-013) — <see cref="MediaCloseSender"/>, the WPF-free half of the player's <c>Unload</c>: FFME's <c>Close</c> returns
/// <c>false</c> both when it refuses (an open over a loaded file, or another close, is still running) and when nothing is open.
/// Driven over a real <see cref="MediaReopenGuard"/>, with the element modelled by two flags and the pause recorded instead of
/// waited for. <see cref="FfmeMediaPlayer"/>'s own wiring has no unit test (it is verified on the running app).
/// </summary>
public sealed class MediaCloseSenderTests
{
    private sealed class Element : IReopenTarget
    {
        public bool IsReopenable { get; set; } = true;

        public bool IsDetached { get; set; }

        /// <summary>A file is open, or one is being opened or closed.</summary>
        public bool HoldsMedia { get; set; } = true;
    }

    private sealed class Handle : IDisposable
    {
        public int Disposed { get; private set; }

        public void Dispose() => Disposed++;
    }

    private sealed class Rig
    {
        public Rig(MediaReopenGuard? guard = null, Element? element = null)
        {
            Element = element ?? new Element();
            Guard = guard ?? new MediaReopenGuard(Element);
            Sender = new MediaCloseSender(
                Guard,
                delay: d =>
                {
                    Delays.Add(d);
                    OnDelay?.Invoke(Delays.Count);
                    return Task.CompletedTask;
                },
                holdsMedia: () => Element.HoldsMedia,
                fail: m => Reported.Add(m));
            Guard.NotifySuperseded();   // the player's Unload, before it sends the Close
            Generation = Guard.Generation;
        }

        public Element Element { get; }

        public MediaReopenGuard Guard { get; }

        public MediaCloseSender Sender { get; }

        public long Generation { get; }

        public List<TimeSpan> Delays { get; } = new();

        public List<string> Reported { get; } = new();

        public Action<int>? OnDelay { get; set; }

        public int Calls { get; private set; }

        public int Closed { get; private set; }

        /// <summary>The element's Close: each call returns the next scripted result (<c>false</c> = refused), then <c>true</c>.</summary>
        public Task CloseWith(params bool[] results)
        {
            var script = new Queue<bool>(results);
            return Sender.SendAsync(
                Generation,
                () =>
                {
                    Calls++;
                    var accepted = script.Count == 0 || script.Dequeue();
                    if (accepted)
                    {
                        Element.HoldsMedia = false;
                    }

                    return Task.FromResult(accepted);
                },
                () => Closed++);
        }
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task AnAcceptedClose_IsSentOnce_WithNoPause_AndClosedRunsOnce()
    {
        var rig = new Rig();

        await rig.CloseWith(true);

        rig.Calls.Should().Be(1);
        rig.Delays.Should().BeEmpty();
        rig.Closed.Should().Be(1);
        rig.Reported.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task TheFirstClose_IsSentBeforeSendAsyncFirstYields()
    {
        var rig = new Rig();
        var sent = false;

        var task = rig.Sender.SendAsync(rig.Generation, () => { sent = true; return Task.FromResult(true); }, () => { });

        sent.Should().BeTrue("Unload must reach the element before anything sent after it");
        await task;
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARefusedClose_IsSentAgain_AndClosedRunsOnce_AfterTheElementClosed()
    {
        var rig = new Rig();
        var heldWhenClosedRan = true;
        var closed = 0;
        var calls = 0;

        await rig.Sender.SendAsync(
            rig.Generation,
            () =>
            {
                var accepted = ++calls > 1;
                if (accepted)
                {
                    rig.Element.HoldsMedia = false;
                }

                return Task.FromResult(accepted);
            },
            () =>
            {
                closed++;
                heldWhenClosedRan = rig.Element.HoldsMedia;
            });

        calls.Should().Be(2);
        rig.Delays.Should().Equal(TimeSpan.FromMilliseconds(60));
        closed.Should().Be(1);
        heldWhenClosedRan.Should().BeFalse("the stream is released only once the element has let go");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARefusedClose_WaitsForTheOpenInFlight_BeforeItIsSentAgain()
    {
        // FFME's Open over a loaded file reads "open and settled" between closing the old file and opening the new one.
        var rig = new Rig();
        var opening = new TaskCompletionSource<bool>();
        _ = rig.Sender.TrackOpen(opening.Task);

        var close = rig.CloseWith(false, true);

        rig.Calls.Should().Be(1, "the second Close waits for the open the first one was refused for");
        rig.Closed.Should().Be(0);

        opening.SetResult(true);
        await close;

        rig.Calls.Should().Be(2);
        rig.Closed.Should().Be(1);
        rig.Delays.Should().BeEmpty("the open's end is the signal: no pause lets its file sit on the cleared screen");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARefusedClose_WhoseOpenInFlightFails_IsStillSentAgain()
    {
        var rig = new Rig();
        var opening = new TaskCompletionSource<bool>();
        _ = rig.Sender.TrackOpen(opening.Task);
        var close = rig.CloseWith(false, true);

        opening.SetException(new InvalidOperationException("the open faulted"));
        await close;

        rig.Calls.Should().Be(2);
        rig.Closed.Should().Be(1);
        rig.Reported.Should().BeEmpty("the open's own failure is the open sender's to report");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task TwoOpensInFlight_AreBothWaitedFor()
    {
        var rig = new Rig();
        var first = new TaskCompletionSource<bool>();
        _ = rig.Sender.TrackOpen(first.Task);
        _ = rig.Sender.TrackOpen(Task.FromResult(false));   // refused at once, while the first still runs
        var close = rig.CloseWith(false, true);

        rig.Calls.Should().Be(1);
        first.SetResult(true);
        await close;

        rig.Calls.Should().Be(2);
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ACloseOfAnElementThatHoldsNothing_RunsClosedAtOnce_AndIsNotSentAgain()
    {
        var rig = new Rig();
        rig.Element.HoldsMedia = false;

        await rig.CloseWith(false);

        rig.Calls.Should().Be(1);
        rig.Delays.Should().BeEmpty("FFME answers false when nothing is open: that is not a refusal");
        rig.Closed.Should().Be(1);
        rig.Reported.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARefusedClose_TheElementThenLetGo_RunsClosed_WithoutSendingAgain()
    {
        var rig = new Rig();
        rig.OnDelay = _ => rig.Element.HoldsMedia = false;   // the close that was already running finished

        await rig.CloseWith(false);

        rig.Calls.Should().Be(1);
        rig.Closed.Should().Be(1);
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARefusedClose_ANewerOpenReplaced_IsNotSentAgain_NorReported()
    {
        var rig = new Rig();
        rig.OnDelay = _ => rig.Guard.RequestOpen();

        await rig.CloseWith(false, true);

        rig.Calls.Should().Be(1, "closing now would close the newer file");
        rig.Closed.Should().Be(0);
        rig.Reported.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ACloseRefusedEveryTime_IsSentTheBoundedNumberOfTimes_ThenReportedOnce()
    {
        var rig = new Rig();

        await rig.CloseWith(false, false, false, false, false, false, false, false, false);

        rig.Calls.Should().Be(MediaOpenGate.MaxOpenAttempts);
        rig.Delays.Should().HaveCount(MediaOpenGate.MaxOpenAttempts - 1);
        rig.Delays[0].Should().Be(TimeSpan.FromMilliseconds(60));
        rig.Delays[1].Should().Be(TimeSpan.FromMilliseconds(120));
        rig.Closed.Should().Be(0, "the element still holds the media");
        rig.Reported.Should().Equal(MediaCloseSender.ExhaustedMessage);
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARefusedClose_OfAnElementThatNeverSettles_IsReportedOnce()
    {
        var element = new Element();
        var clock = DateTime.UtcNow;
        var guard = new MediaReopenGuard(
            element,
            settleTimeout: TimeSpan.FromSeconds(1),
            poll: TimeSpan.FromMilliseconds(10),
            delay: (_, _) => { clock += TimeSpan.FromSeconds(2); return Task.CompletedTask; },
            now: () => clock);
        var rig = new Rig(guard, element);
        rig.OnDelay = _ => element.IsReopenable = false;

        await rig.CloseWith(false, true);

        rig.Calls.Should().Be(1);
        rig.Closed.Should().Be(0);
        rig.Reported.Should().Equal(MediaCloseSender.ExhaustedMessage);
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ACloseThatThrows_IsReportedOnce()
    {
        var rig = new Rig();

        await rig.Sender.SendAsync(rig.Generation, () => Task.FromException<bool>(new InvalidOperationException("boom")), () => { });

        rig.Reported.Should().Equal("boom");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARetiredStream_IsReleasedOnceTheElementClosed_NotBefore()
    {
        var rig = new Rig();
        var stream = new Handle();
        var releasedDuringTheRefusal = -1;
        rig.OnDelay = _ => releasedDuringTheRefusal = stream.Disposed;
        rig.Sender.Retire(stream);

        await rig.CloseWith(false, true);

        releasedDuringTheRefusal.Should().Be(0, "a refused Close leaves the element reading the stream");
        stream.Disposed.Should().Be(1);
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARetiredStream_OfACloseANewerOpenReplaced_IsReleasedWhenThatOpenSucceeds()
    {
        var rig = new Rig();
        var stream = new Handle();
        var newer = new TaskCompletionSource<bool>();
        rig.Sender.Retire(stream);
        rig.OnDelay = _ => rig.Guard.RequestOpen();
        await rig.CloseWith(false);

        var tracked = rig.Sender.TrackOpen(newer.Task);
        stream.Disposed.Should().Be(0);
        newer.SetResult(true);
        await tracked;

        stream.Disposed.Should().Be(1, "an open that succeeded has closed what the element held before it");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARefusedOpen_ReleasesNothing()
    {
        var rig = new Rig();
        var stream = new Handle();
        rig.Sender.Retire(stream);

        await rig.Sender.TrackOpen(Task.FromResult(false));

        stream.Disposed.Should().Be(0);
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task AStreamRetiredAfterAnOpenWasSent_IsNotReleasedByThatOpen()
    {
        var rig = new Rig();
        var stream = new Handle();
        var opening = new TaskCompletionSource<bool>();
        var tracked = rig.Sender.TrackOpen(opening.Task);

        rig.Sender.Retire(stream);   // the stream of the open that is still running
        opening.SetResult(true);
        await tracked;

        stream.Disposed.Should().Be(0);
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task ARetiredStream_IsReleasedOnce_HoweverManyClosesFollow()
    {
        var rig = new Rig();
        var stream = new Handle();
        rig.Sender.Retire(stream);
        rig.Sender.Retire(null);

        await rig.CloseWith(true);
        await rig.CloseWith(true);

        stream.Disposed.Should().Be(1);
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ANullDependency_IsRefused()
    {
        var guard = new MediaReopenGuard(new Element());

        Action[] bad =
        {
            () => new MediaCloseSender(null!, _ => Task.CompletedTask, () => false, _ => { }),
            () => new MediaCloseSender(guard, null!, () => false, _ => { }),
            () => new MediaCloseSender(guard, _ => Task.CompletedTask, null!, _ => { }),
            () => new MediaCloseSender(guard, _ => Task.CompletedTask, () => false, null!),
        };

        foreach (var make in bad)
        {
            make.Should().Throw<ArgumentNullException>();
        }
    }
}
