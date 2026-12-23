using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using VideoSplitJoiner.Core.Profiles;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-333 (SPEC-007) — the earlier cuts of a saved profile: <see cref="CutProfileVersion"/> and the one rule that keeps
/// them, <see cref="CutProfileHistory.Keep"/>.
/// </summary>
public sealed class CutProfileHistoryTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 23, 10, 40, 0, TimeSpan.Zero);

    private static TimeSpan Sec(double seconds) => TimeSpan.FromSeconds(seconds);

    private static CutProfile Profile(double intro, double? outro = null) =>
        new("Series", Sec(intro), outro is { } o ? Sec(o) : null);

    private static CutProfileVersion Version(double intro, double? outro = null, DateTimeOffset? at = null) =>
        new(Sec(intro), outro is { } o ? Sec(o) : null, at ?? At);

    private static IReadOnlyList<CutProfileVersion> Empty => Array.Empty<CutProfileVersion>();

    // ---- the version ------------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AVersion_HoldsTheTwoOffsets_AndWhenTheyWereReplaced()
    {
        var version = Version(32, 90);

        version.IntroFromStart.Should().Be(Sec(32));
        version.OutroFromEnd.Should().Be(Sec(90));
        version.ReplacedAt.Should().Be(At);
        Version(32).OutroFromEnd.Should().BeNull("a cut with no outro stays one");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AVersion_RefusesANegativeOffset_AsAProfileDoes()
    {
        ((Action)(() => _ = new CutProfileVersion(Sec(-1), null, At)))
            .Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("IntroFromStart");
        ((Action)(() => _ = new CutProfileVersion(Sec(1), Sec(-1), At)))
            .Should().Throw<ArgumentOutOfRangeException>().Which.ParamName.Should().Be("OutroFromEnd");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData(32, 90.0, 32, 90.0, true)]
    [InlineData(32, null, 32, null, true)]
    [InlineData(32, 90.0, 33, 90.0, false)]
    [InlineData(32, 90.0, 32, 91.0, false)]
    [InlineData(32, null, 32, 0.0, false)] // no outro and an outro of 0 are stored as two different things (I5)
    public void HasCutsOf_ComparesBothOffsets_AndNothingElse(
        double intro, double? outro, double otherIntro, double? otherOutro, bool expected)
    {
        var profile = new CutProfile("Other name", Sec(otherIntro), otherOutro is { } o ? Sec(o) : null, @"C:\p.png");

        Version(intro, outro).HasCutsOf(profile).Should().Be(expected);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void HasCutsOf_Null_Throws()
    {
        ((Action)(() => Version(1).HasCutsOf(null!))).Should().Throw<ArgumentNullException>();
    }

    // ---- Keep: what is kept ------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Keep_PutsTheReplacedCutInFront_WithTheTimeItWasReplaced()
    {
        var history = new[] { Version(20) };

        var kept = CutProfileHistory.Keep(history, Profile(32, 90), Profile(47, 90), At.AddHours(1));

        kept.Should().Equal(new[] { Version(32, 90, At.AddHours(1)), Version(20) });
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Keep_CountsAChangeOfTheOutroAlone()
    {
        CutProfileHistory.Keep(Empty, Profile(32), Profile(32, 6), At).Should().Equal(Version(32));
        CutProfileHistory.Keep(Empty, Profile(32, 6), Profile(32), At).Should().Equal(Version(32, 6));
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Keep_WhenTheCutDidNotChange_LeavesTheHistoryAsItIs_WhateverElseDid()
    {
        var history = new[] { Version(20) };
        var replaced = new CutProfile("Series", Sec(32), Sec(90), @"C:\old.png");
        var next = new CutProfile("Renamed", Sec(32), Sec(90));

        CutProfileHistory.Keep(history, replaced, next, At).Should().BeSameAs(history);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Keep_HoldsEachCutOnce_ACutReplacedAgainMovesToTheFrontWithItsNewTime()
    {
        var history = new[] { Version(20), Version(32), Version(40) };

        var kept = CutProfileHistory.Keep(history, Profile(32), Profile(50), At.AddDays(1));

        kept.Should().Equal(new[] { Version(32, at: At.AddDays(1)), Version(20), Version(40) });
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Keep_LeavesAVersionThatHasTheNewCut_SoAMoveThroughAnOldCutLosesNothing()
    {
        var kept = CutProfileHistory.Keep(new[] { Version(33) }, Profile(32), Profile(33), At.AddHours(1));

        kept.Should().Equal(new[] { Version(32, at: At.AddHours(1)), Version(33) });
    }

    // ---- Keep: the cap -----------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Keep_HoldsTheNewestTwenty_TheTwentyFirstDifferentCutDropsTheOldest()
    {
        CutProfileHistory.MaxVersions.Should().Be(20);
        var history = Enumerable.Range(1, 20).Select(i => Version(i)).ToArray(); // newest first

        var kept = CutProfileHistory.Keep(history, Profile(100), Profile(101), At.AddHours(1));

        kept.Should().HaveCount(20);
        kept[0].IntroFromStart.Should().Be(Sec(100));
        kept.Skip(1).Select(v => v.IntroFromStart).Should().Equal(Enumerable.Range(1, 19).Select(i => Sec(i)));
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Keep_AtTheCap_ACutAlreadyHeldDropsNothing()
    {
        var history = Enumerable.Range(1, 20).Select(i => Version(i)).ToArray();

        var kept = CutProfileHistory.Keep(history, Profile(20), Profile(101), At);

        kept.Should().HaveCount(20);
        kept[0].IntroFromStart.Should().Be(Sec(20));
        kept.Skip(1).Select(v => v.IntroFromStart).Should().Equal(Enumerable.Range(1, 19).Select(i => Sec(i)));
    }

    // ---- Keep: it changes nothing it was given ------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Keep_NeverChangesItsArgument()
    {
        var history = new List<CutProfileVersion> { Version(20), Version(32) };
        var before = history.ToArray();

        var kept = CutProfileHistory.Keep(history, Profile(32), Profile(50), At.AddHours(1));

        history.Should().Equal(before);
        kept.Should().NotBeSameAs(history);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Keep_RefusesANullArgument()
    {
        ((Action)(() => CutProfileHistory.Keep(null!, Profile(1), Profile(2), At))).Should().Throw<ArgumentNullException>();
        ((Action)(() => CutProfileHistory.Keep(Empty, null!, Profile(2), At))).Should().Throw<ArgumentNullException>();
        ((Action)(() => CutProfileHistory.Keep(Empty, Profile(1), null!, At))).Should().Throw<ArgumentNullException>();
    }
}
