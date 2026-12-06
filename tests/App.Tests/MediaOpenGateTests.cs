using System;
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
/// which the live probe exercises. The gate is blind to two opens of the SAME file (see its class remarks).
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
