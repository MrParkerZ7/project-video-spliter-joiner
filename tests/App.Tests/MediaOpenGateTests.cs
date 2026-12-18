using System;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Media;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-288 (SPEC-013) — <see cref="MediaOpenGate"/>, the WPF-free half of the player's two new rules: report a
/// <c>MediaOpened</c> only for the newest open, and hold a seek between a reported open and FFME's <c>MediaReady</c>.
/// Driven over a real <see cref="MediaReopenGuard"/> (the generation source) and plain <see cref="Uri"/>s, as the player
/// drives it; <see cref="FfmeMediaPlayer"/>'s own wiring has no unit test (it is verified on the running app).
/// The <c>OnReady</c> cases that pass a source pin the gate's API: <c>FfmeMediaPlayer.OnMediaReady</c> passes <c>null</c> (FFME's
/// <c>MediaReady</c> carries no source), so in the player a ready is told from a superseded open's by the order of FFME's events,
/// which the live probe exercises. Two opens of the SAME file are told apart by the open's own token (T-289: the <c>MediaInfo</c>
/// instance FFME passes to one open's <c>MediaOpening</c> and <c>MediaOpened</c>), modelled here by plain objects; the player's wiring of
/// <c>e.Info</c> into the gate has no unit test either (it is verified on the running app, with a forced A, B, A).
/// </summary>
public sealed class MediaOpenGateTests
{
    private static readonly Uri A = new(@"file:///C:/videos/a.mp4");
    private static readonly Uri B = new(@"file:///C:/videos/b.mp4");

    private sealed class Settled : IReopenTarget
    {
        public bool IsReopenable => true;

        public bool IsDetached => false;
    }

    private static (MediaReopenGuard Guard, MediaOpenGate Gate) Build()
    {
        var guard = new MediaReopenGuard(new Settled());
        return (guard, new MediaOpenGate(guard));
    }

    /// <summary>The player's order: register the open with the guard, then tell the gate what was sent.</summary>
    private static long Send(MediaReopenGuard guard, MediaOpenGate gate, Uri source)
    {
        var gen = guard.RequestOpen();
        gate.Sent(gen, source);
        return gen;
    }

    // ---- MediaOpened: only the newest open is reported ----------------------------------------

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnOpenedEvent_OfTheCurrentGenerationAndTheSentSource_IsReported()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);

        gate.ShouldReportOpened(A).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnOpenedEvent_NamingNoSource_IsReportedOnItsGenerationAlone()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);

        gate.ShouldReportOpened(null).Should().BeTrue(
            "the element named no source, so it cannot be told apart from the sent one — dropping it would leave the preview unready for good");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void TheSameLocalFile_SpelledDifferently_IsStillTheSentSource()
    {
        var (guard, gate) = Build();
        Send(guard, gate, new Uri(@"C:\videos\Ep01.mp4"));

        gate.ShouldReportOpened(new Uri("file:///c:/VIDEOS/ep01.mp4")).Should().BeTrue("FFME reports the path it opened, in its own spelling");
    }

    // (b) A's open sent, then B's: A's late MediaOpened is not the open that is current.
    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnOpenedEvent_OfAnOpenARequestedOpenHasSuperseded_IsNotReported_BeforeTheNewerOpenIsSent()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);

        guard.RequestOpen();   // B is queued behind A's still-opening element, not yet sent

        gate.ShouldReportOpened(A).Should().BeFalse("its generation is no longer the newest");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnOpenedEvent_OfA_AfterBWasSent_IsNotReported_AndBsOwnIs()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        Send(guard, gate, B);

        gate.ShouldReportOpened(A).Should().BeFalse("FFME posts on the UI thread, so A's event can arrive after B's open was sent: the source tells them apart");
        gate.ShouldReportOpened(B).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnOpenedEvent_AfterAnUnload_IsNotReported()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);

        guard.NotifySuperseded();
        gate.Reset();

        gate.ShouldReportOpened(A).Should().BeFalse("the element is being torn down");
    }

    // ---- Seek: held between a reported open and its ready ---------------------------------------

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ASeek_AskedAfterAReportedOpen_AndBeforeReady_IsHeld_AndReturnedByOnReady_TheLatestOfTwoWinning()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        gate.ShouldReportOpened(A);

        gate.TryHoldSeek(TimeSpan.FromSeconds(10)).Should().BeTrue();
        gate.TryHoldSeek(TimeSpan.FromSeconds(20)).Should().BeTrue();

        gate.OnReady(A).Should().Be(TimeSpan.FromSeconds(20), "the latest asked-for seek is the one that is sent");
        gate.OnReady(A).Should().BeNull("a held seek is sent once");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ASeek_AfterReady_IsNotHeld()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        gate.ShouldReportOpened(A);
        gate.OnReady(A).Should().BeNull("nothing was held");

        gate.TryHoldSeek(TimeSpan.FromSeconds(10)).Should().BeFalse("the element can take it now");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ASeek_BeforeAnyOpenIsReported_IsNotHeld_AsToday()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);

        gate.TryHoldSeek(TimeSpan.FromSeconds(10)).Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AReadyWithNothingHeld_ReturnsNoSeek()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        gate.ShouldReportOpened(A);

        gate.OnReady(A).Should().BeNull();
    }

    // ---- Seek: dropped by an unload or a newer open ---------------------------------------------

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnUnload_DropsAHeldSeek()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        gate.ShouldReportOpened(A);
        gate.TryHoldSeek(TimeSpan.FromSeconds(10));

        guard.NotifySuperseded();
        gate.Reset();

        gate.OnReady(A).Should().BeNull();
        gate.TryHoldSeek(TimeSpan.FromSeconds(10)).Should().BeFalse("nothing is open to hold a seek for");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ANewerOpen_DropsAHeldSeek_AndTheOldReadyReturnsNone()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        gate.ShouldReportOpened(A);
        gate.TryHoldSeek(TimeSpan.FromSeconds(10));

        Send(guard, gate, B);

        gate.OnReady(A).Should().BeNull("A's open is superseded, and its held seek went with it");
        gate.OnReady(B).Should().BeNull("B has not reported its open yet");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AReady_OfASupersededOpen_IsIgnored_AndLeavesTheNewerOpensSeekHeld()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        Send(guard, gate, B);
        gate.ShouldReportOpened(B);
        gate.TryHoldSeek(TimeSpan.FromSeconds(30)).Should().BeTrue();

        gate.OnReady(A).Should().BeNull("a ready that names A is not B's");
        gate.OnReady(B).Should().Be(TimeSpan.FromSeconds(30));
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AReady_ThatArrivesBeforeItsOpenWasReported_IsIgnored()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);

        gate.OnReady(A).Should().BeNull();
        gate.ShouldReportOpened(A);

        gate.TryHoldSeek(TimeSpan.FromSeconds(5)).Should().BeTrue("the open is reported and its ready is still to come");
    }

    // ---- T-289: two opens of the SAME file (A, B, A) are told apart by the open's own token -------------

    private static readonly object Info1 = new();   // the MediaInfo of A1's open
    private static readonly object Info3 = new();   // the MediaInfo of A3's open

    /// <summary>A1 is opening, B is chosen and queued behind it, A is chosen again (A3) and sent before A1's late MediaOpened is delivered.</summary>
    private static (MediaReopenGuard Guard, MediaOpenGate Gate) AfterA1ThenB_ThenA3Sent()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);        // A1
        gate.OnOpening(Info1);       // FFME's MediaOpening for A1, raised on its worker before any MediaOpened
        guard.RequestOpen();         // B: queued behind A1's still-opening element, never sent
        Send(guard, gate, A);        // A3: the guard's continuation, run before A1's MediaOpened was delivered
        return (guard, gate);
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ABA_TheLateOpenedOfA1_AfterA3WasSent_IsNotReported_AndA3sOwnIs()
    {
        var (_, gate) = AfterA1ThenB_ThenA3Sent();

        gate.ShouldReportOpened(A, Info1).Should().BeFalse(
            "A1 and A3 name the same file and the current generation, so only the open's own token tells A1's event apart");
        gate.OnOpening(Info3);
        gate.ShouldReportOpened(A, Info3).Should().BeTrue("A3's own MediaOpened is the open that is current");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ABA_TheLateOpenedOfA1_AfterA3sOpeningWasRaised_IsStillNotReported()
    {
        var (_, gate) = AfterA1ThenB_ThenA3Sent();

        gate.OnOpening(Info3);   // the other order FFME can deliver: A3's MediaOpening first
        gate.ShouldReportOpened(A, Info1).Should().BeFalse();
        gate.ShouldReportOpened(A, Info3).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ABA_TheReadyOfA1_ReleasesNoSeek_AndA3sReadyReleasesTheHeldOne()
    {
        var (_, gate) = AfterA1ThenB_ThenA3Sent();

        gate.ShouldReportOpened(A, Info1).Should().BeFalse();
        gate.OnReady(null).Should().BeNull("A1's ready follows A1's dropped open: nothing is open yet, so the seek of the open that follows is not sent early");
        gate.OnOpening(Info3);
        gate.ShouldReportOpened(A, Info3).Should().BeTrue();
        gate.TryHoldSeek(TimeSpan.FromSeconds(20)).Should().BeTrue("A3 is reported open and not ready: a seek waits");

        gate.OnReady(null).Should().Be(TimeSpan.FromSeconds(20), "A3's own ready sends it, once");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ABA_ThroughThreeSupersededOpens_EachLateOpenedIsDropped()
    {
        var (guard, gate) = Build();
        var infos = new[] { new object(), new object(), new object() };
        foreach (var info in infos)
        {
            Send(guard, gate, A);
            gate.OnOpening(info);
        }

        Send(guard, gate, A);   // the fourth open of the same file
        var own = new object();
        gate.OnOpening(own);

        foreach (var info in infos)
        {
            gate.ShouldReportOpened(A, info).Should().BeFalse();
        }

        gate.ShouldReportOpened(A, own).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void TheTokenOfASupersededOpen_IsDropped_EvenWhenTheEventNamesNoSource_AndWhenItIsDeliveredTwice()
    {
        var (_, gate) = AfterA1ThenB_ThenA3Sent();

        gate.ShouldReportOpened(null, Info1).Should().BeFalse();
        gate.ShouldReportOpened(A, Info1).Should().BeFalse("a repeat of a superseded open's event is still not the newer open's");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnOpen_WhoseMediaOpeningNeverArrives_StillTurnsReady_WithNothingToWaitFor()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);   // no OnOpening: an open path that never raised MediaOpening

        gate.ShouldReportOpened(A, new object()).Should().BeTrue("nothing superseded matches it, so it is judged on generation and source as before");
        gate.TryHoldSeek(TimeSpan.FromSeconds(5)).Should().BeTrue();
        gate.OnReady(null).Should().Be(TimeSpan.FromSeconds(5), "no timer or second event is needed for the preview to turn ready");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnOpen_AfterASupersededOneThatHadAnOpening_ButNoOpeningOfItsOwn_StillTurnsReady()
    {
        var (_, gate) = AfterA1ThenB_ThenA3Sent();   // A3 never raises MediaOpening here

        gate.ShouldReportOpened(A, Info1).Should().BeFalse();
        gate.ShouldReportOpened(A, Info3).Should().BeTrue("A3's token was never recorded, and it is not a superseded one");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnOpenedEvent_WithNoToken_IsJudgedOnGenerationAndSourceAlone_EvenAfterASupersededOpening()
    {
        var (_, gate) = AfterA1ThenB_ThenA3Sent();

        gate.ShouldReportOpened(A, null).Should().BeTrue("an element that names no token cannot be told apart, and dropping a real open would leave the preview unready for good");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void OnlyTheMostRecentSupersededTokens_AreRemembered()
    {
        var (guard, gate) = Build();
        var infos = new object[10];
        for (var i = 0; i < infos.Length; i++)
        {
            infos[i] = new object();
            Send(guard, gate, A);
            gate.OnOpening(infos[i]);
        }

        Send(guard, gate, A);   // supersedes the tenth

        gate.ShouldReportOpened(A, infos[9]).Should().BeFalse("the newest superseded token is remembered");
        gate.ShouldReportOpened(A, infos[2]).Should().BeFalse("the eighth most recent is still remembered");
        gate.ShouldReportOpened(A, infos[1]).Should().BeTrue("the ninth most recent is forgotten: the bound is eight, not more");
        gate.ShouldReportOpened(A, infos[0]).Should().BeTrue("and so is the tenth");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public async Task AMediaOpening_FromFfmesWorkerThread_RacingTheUiThreadsMembers_NeverCorruptsTheGate()
    {
        // The worker thread supersedes tokens (an opening for another file than the one last sent) while the UI thread sends, reports and
        // resets: the list both touch must not be modified under an enumeration, and a token must stay a superseded token.
        var (guard, gate) = Build();
        var tokens = new object[2000];
        for (var i = 0; i < tokens.Length; i++)
        {
            tokens[i] = new object();
        }

        var uiThread = Task.Run(() =>
        {
            for (var i = 0; i < 20000; i++)
            {
                Send(guard, gate, A);
                gate.ShouldReportOpened(A, tokens[i % tokens.Length]);
                gate.TryHoldSeek(TimeSpan.FromSeconds(1));
                gate.OnReady(null);
                if (i % 7 == 0)
                {
                    gate.Reset();
                }
            }
        });
        var worker = Task.Run(() =>
        {
            for (var i = 0; i < 20000; i++)
            {
                gate.OnOpening(tokens[i % tokens.Length], i % 2 == 0 ? B : A);
            }
        });

        Func<Task> both = () => Task.WhenAll(uiThread, worker);
        await both.Should().NotThrowAsync("the gate is locked: OnOpening runs on FFME's worker thread and now changes the list the UI thread enumerates");
    }

    // ---- T-289: an open FFME refused (Open returned false, no event) is judged: sent again, a bounded number of times ------

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ARefusedOpen_OfTheCurrentGeneration_WithNothingRaisedYet_IsRetried_UntilTheAttemptsAreSpent_ThenFails()
    {
        var (guard, gate) = Build();
        var gen = Send(guard, gate, A);

        for (var attempt = 1; attempt < MediaOpenGate.MaxOpenAttempts; attempt++)
        {
            gate.JudgeRefusedOpen(gen, attempt).Should().Be(RefusedOpenVerdict.Retry, $"attempt {attempt} was refused and attempts are left");
        }

        gate.JudgeRefusedOpen(gen, MediaOpenGate.MaxOpenAttempts).Should().Be(RefusedOpenVerdict.Fail, "the attempts are spent: the player reports the failure");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ARefusedOpen_ANewerOpenHasReplaced_IsDropped_EvenWithTheAttemptsSpent()
    {
        var (guard, gate) = Build();
        var gen = Send(guard, gate, A);

        guard.RequestOpen();   // B queued: A's refused open is no longer wanted

        gate.JudgeRefusedOpen(gen, 1).Should().Be(RefusedOpenVerdict.Drop, "its generation is no longer the newest");
        gate.JudgeRefusedOpen(gen, MediaOpenGate.MaxOpenAttempts).Should().Be(RefusedOpenVerdict.Drop, "no failure is reported for an open nobody wants");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ARefusedOpen_WhoseGenerationAnotherSendHasReplaced_IsDropped()
    {
        var (guard, gate) = Build();
        var first = Send(guard, gate, A);
        Send(guard, gate, B);

        gate.JudgeRefusedOpen(first, 1).Should().Be(RefusedOpenVerdict.Drop, "the gate holds a newer send");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnOpen_TheElementHasBegun_OrReported_OrAnUnloadDropped_IsDropped_AndNeverFails()
    {
        var (guard, gate) = Build();
        var gen = Send(guard, gate, A);
        gate.OnOpening(Info1, A);
        gate.JudgeRefusedOpen(gen, 1).Should().Be(RefusedOpenVerdict.Drop, "MediaOpening was raised: the open started, it was not refused");
        gate.JudgeRefusedOpen(gen, MediaOpenGate.MaxOpenAttempts).Should().Be(RefusedOpenVerdict.Drop, "a started open is no failure, however many attempts were made");

        var (guard2, gate2) = Build();
        var gen2 = Send(guard2, gate2, A);
        gate2.ShouldReportOpened(A);
        gate2.JudgeRefusedOpen(gen2, MediaOpenGate.MaxOpenAttempts).Should().Be(RefusedOpenVerdict.Drop, "its open was reported");

        var (guard3, gate3) = Build();
        var gen3 = Send(guard3, gate3, A);
        guard3.NotifySuperseded();
        gate3.Reset();
        gate3.JudgeRefusedOpen(gen3, 1).Should().Be(RefusedOpenVerdict.Drop, "an unload dropped it");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ARefusedOpen_BeforeAnyOpenWasSent_IsDropped()
    {
        var (guard, gate) = Build();

        gate.JudgeRefusedOpen(guard.RequestOpen(), 1).Should().Be(RefusedOpenVerdict.Drop, "the gate holds no send to repeat");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ABA_WhenA3sOpenWasRefused_A1sLateOpenedIsStillDropped_AndTheRetriedOpensOwnEventsAreReported()
    {
        // The measured case: A3's Open is issued while A1's command is still finishing and FFME refuses it, so the only MediaOpened to
        // arrive first is A1's. It must not be taken for A3's; the retried open raises its own events and is.
        var (guard, gate) = AfterA1ThenB_ThenA3Sent();

        gate.JudgeRefusedOpen(guard.Generation, 1).Should().Be(RefusedOpenVerdict.Retry);
        gate.ShouldReportOpened(A, Info1).Should().BeFalse("A1's late MediaOpened is not A3's");
        gate.OnReady(null).Should().BeNull();
        gate.JudgeRefusedOpen(guard.Generation, 1).Should().Be(RefusedOpenVerdict.Retry, "nothing of A3's own has arrived: it is still to be sent again");

        gate.OnOpening(Info3, A);   // the retry was accepted
        gate.JudgeRefusedOpen(guard.Generation, 2).Should().Be(RefusedOpenVerdict.Drop);
        gate.ShouldReportOpened(A, Info3).Should().BeTrue();
    }

    // ---- T-289 review: a MediaOpening that belongs to an earlier open ----------------------------------

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnOpening_OfAnEarlierFile_ThatArrivesAfterANewerOpenWasSent_IsNotCreditedToTheNewerOne_WhoseRetryStays()
    {
        // A's command was running when C was sent (the element's flags read settled for a few ms) and FFME refused C; then A's
        // MediaOpening, raised late by the worker, arrives. Taken for C's it would cancel C's retry and drop A's MediaOpened: C never opens.
        var (guard, gate) = Build();
        Send(guard, gate, A);
        var c = Send(guard, gate, B);

        gate.OnOpening(Info1, A);

        gate.JudgeRefusedOpen(c, 1).Should().Be(RefusedOpenVerdict.Retry, "no MediaOpening of C's own was raised");
        gate.ShouldReportOpened(A, Info1).Should().BeFalse("A's event is not C's");
        gate.OnOpening(Info3, B);
        gate.ShouldReportOpened(B, Info3).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnOpening_NamingNoSource_IsCreditedToTheOpenLastSent()
    {
        var (guard, gate) = Build();
        var gen = Send(guard, gate, A);

        gate.OnOpening(Info1, null);

        gate.JudgeRefusedOpen(gen, 1).Should().Be(RefusedOpenVerdict.Drop, "an element that names no source cannot be told apart, so the open began");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnOpening_RaisedAfterTheGuardMovedOn_IsStillTheOpenLastSents_AndIsSupersededByTheNextSend()
    {
        // The real order of a quick switch: A1 is sent, B is chosen (queued, never sent), then A1's MediaOpening arrives.
        var (guard, gate) = Build();
        Send(guard, gate, A);
        guard.RequestOpen();

        gate.OnOpening(Info1, A);
        Send(guard, gate, A);   // A3

        gate.ShouldReportOpened(A, Info1).Should().BeFalse("the token was recorded although the guard had moved on");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnOpening_OfAnOpenAnUnloadDropped_ThatArrivesAfterTheUnload_IsSuperseded()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        guard.NotifySuperseded();
        gate.Reset();

        gate.OnOpening(Info1, A);   // the worker raises it after the unload
        Send(guard, gate, A);       // the same file again (Clear, then load)

        gate.ShouldReportOpened(A, Info1).Should().BeFalse("the unloaded open's late MediaOpened must not pass for the new one's");
        gate.ShouldReportOpened(A, Info3).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnUnload_KeepsTheTokenOfTheOpenItUnloaded_SoItsLateMediaOpenedIsStillDropped()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        gate.OnOpening(Info1, A);

        guard.NotifySuperseded();
        gate.Reset();
        Send(guard, gate, A);

        gate.ShouldReportOpened(A, Info1).Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AnOpening_WithNoToken_IsIgnored()
    {
        var (guard, gate) = Build();
        var gen = Send(guard, gate, A);

        gate.OnOpening(null, A);

        gate.JudgeRefusedOpen(gen, 1).Should().Be(RefusedOpenVerdict.Retry, "nothing was recorded, so nothing began");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Theory]
    [InlineData(1, 60)]
    [InlineData(2, 120)]
    [InlineData(3, 240)]
    [InlineData(4, 480)]
    [InlineData(5, 960)]
    [InlineData(6, 1000)]
    [InlineData(7, 1000)]
    [InlineData(0, 60)]
    [InlineData(-3, 60)]
    [InlineData(500, 1000)]
    public void TheRetryDelay_DoublesFromSixtyMilliseconds_ToAtMostOneSecond(int attempt, int expectedMs)
    {
        MediaOpenGate.RetryDelayAfter(attempt).Should().Be(TimeSpan.FromMilliseconds(expectedMs));
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void TheWholeRetryBudget_IsAboutThreeSeconds_LongerThanASlow4KOpenCommand()
    {
        var total = TimeSpan.Zero;
        for (var attempt = 1; attempt < MediaOpenGate.MaxOpenAttempts; attempt++)
        {
            total += MediaOpenGate.RetryDelayAfter(attempt);
        }

        total.Should().BeGreaterThan(TimeSpan.FromSeconds(2), "a command on a large 4K file was measured at over 200 ms and a share can take longer");
        total.Should().BeLessThan(TimeSpan.FromSeconds(5), "and a refusal that never ends is reported soon enough");
    }

    // ---- MediaFailed: an earlier open's failure is not the newest open's (T-290) ---------------

    private static string CouldNotOpen(Uri source) =>
        $"Could not open '{(source.IsFile ? source.LocalPath : source.OriginalString)}'. Error -1094995529: Invalid data found when processing input";

    [Trait("serves-spec", "SPEC-013")]
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Decoding failed.")]
    public void AFailureNamingNoFile_IsCounted(string? message)
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        Send(guard, gate, B);

        gate.OnFailed(message).Should().BeTrue("it cannot be told apart, so it is shown");
        gate.FailureCount.Should().Be(1);
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AFailureNamingTheNewestOpensFile_IsCounted()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        Send(guard, gate, B);

        gate.OnFailed(CouldNotOpen(B)).Should().BeTrue();
        gate.FailureCount.Should().Be(1);
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AFailureNamingAnEarlierOpensFile_IsNeitherCountedNorReported()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        Send(guard, gate, B);

        gate.OnFailed(CouldNotOpen(A)).Should().BeFalse();
        gate.FailureCount.Should().Be(0);
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AFailureOfTheLastSentFile_AfterANewerRequest_IsAnEarlierOpens()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        guard.RequestOpen();   // B is queued, not yet sent

        gate.OnFailed(CouldNotOpen(A)).Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AFailureOfAnUnloadedFile_IsNotReported()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        guard.NotifySuperseded();
        gate.Reset();

        gate.OnFailed(CouldNotOpen(A)).Should().BeFalse("the screen was cleared");
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AFailureNamingTheSameFileAsAnEarlierOpen_IsCounted()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        Send(guard, gate, B);
        Send(guard, gate, A);

        gate.OnFailed(CouldNotOpen(A)).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void AStreamOpensFailure_IsToldByItsStreamAddress()
    {
        var (guard, gate) = Build();
        var stream = new Uri("vsj-stream://local/0f8e");
        Send(guard, gate, stream);
        Send(guard, gate, B);

        gate.OnFailed(CouldNotOpen(stream)).Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void OnlyTheLatestEarlierOpensAreRemembered()
    {
        var (guard, gate) = Build();
        Send(guard, gate, A);
        for (var i = 0; i < 8; i++)
        {
            Send(guard, gate, new Uri($@"C:\videos\{i}.mp4"));
        }

        Send(guard, gate, B);

        gate.OnFailed(CouldNotOpen(A)).Should().BeTrue("too old to be told apart, so it is shown");
    }

    // ---- Guards -----------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-013")]
    [Fact]
    public void ANullGuardOrANullSource_IsRefused()
    {
        var (guard, gate) = Build();

        Action noGuard = () => new MediaOpenGate(null!);
        Action noSource = () => gate.Sent(guard.RequestOpen(), null!);

        noGuard.Should().Throw<ArgumentNullException>();
        noSource.Should().Throw<ArgumentNullException>();
    }
}
