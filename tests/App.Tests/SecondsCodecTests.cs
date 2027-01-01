using System;
using FluentAssertions;
using VideoSplitJoiner.App.Settings;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-271 (SPEC-007 I12 and I81, SPEC-009 I18) — <see cref="SecondsCodec"/> reads a cut profile's offset, persisted as
/// seconds, back to the nearest tick. <see cref="TimeSpan.FromSeconds(double)"/> truncated, so 444,169 of the
/// 7,200,001 whole-millisecond offsets from 0 to 2 hours came back one tick short; the sweep below proves the
/// helper misses none of them and that the same sweep does catch the truncating reader.
/// </summary>
public sealed class SecondsCodecTests
{
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-1.0)]
    [InlineData(1e300)]
    [Trait("serves-spec", "SPEC-009")]
    [Trait("serves-spec", "SPEC-007")]
    public void AValueNoOffsetCanBe_IsRefused(double seconds)
    {
        SecondsCodec.TryToTimeSpan(seconds, out var result).Should().BeFalse();
        result.Should().Be(TimeSpan.Zero, "a refused value leaves the result at zero");
    }

    [Fact]
    [Trait("serves-spec", "SPEC-009")]
    [Trait("serves-spec", "SPEC-007")]
    public void AValueWithMoreTicksThanTheLargestTimeSpan_IsRefused_WhereTheOldReaderThrew()
    {
        var seconds = Math.BitIncrement(Math.BitIncrement(TimeSpan.MaxValue.TotalSeconds));
        (seconds * TimeSpan.TicksPerSecond).Should().BeGreaterThan(9.223372036854775807E18, "precondition: above 2^63 ticks");
        ((Action)(() => TimeSpan.FromSeconds(seconds))).Should().Throw<OverflowException>("the old reader threw here");

        SecondsCodec.TryToTimeSpan(seconds, out var result).Should().BeFalse();
        result.Should().Be(TimeSpan.Zero);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-009")]
    [Trait("serves-spec", "SPEC-007")]
    public void TheValueJustAboveTheLargestTimeSpansSeconds_ReadsAsTheLargest_AsTheOldReaderDid()
    {
        // One double above MaxValue.TotalSeconds still multiplies to exactly 2^63: the old reader returned MaxValue for it,
        // so the helper does too (a backup row holding it loaded before T-271 and still loads).
        var seconds = Math.BitIncrement(TimeSpan.MaxValue.TotalSeconds);
        TimeSpan.FromSeconds(seconds).Should().Be(TimeSpan.MaxValue, "precondition: what the old reader returned");

        SecondsCodec.TryToTimeSpan(seconds, out var result).Should().BeTrue();
        result.Should().Be(TimeSpan.MaxValue);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-009")]
    [Trait("serves-spec", "SPEC-007")]
    public void TheLargestTimeSpan_ReadsBackAsItself()
    {
        // MaxValue.TotalSeconds * 1e7 is exactly 2^63, where a long cast overflows; the truncating reader returned
        // TimeSpan.MaxValue there, and so does the helper.
        SecondsCodec.TryToTimeSpan(TimeSpan.MaxValue.TotalSeconds, out var result).Should().BeTrue();
        result.Should().Be(TimeSpan.MaxValue);
    }

    [Theory]
    [InlineData(0.0, 0L)]
    [InlineData(1e-7, 1L)]
    [InlineData(5e-8, 1L)] // half a tick (5e-8 * 1e7 is exactly 0.5): away from zero; round-to-even would give 0
    [InlineData(1.5, 15_000_000L)]
    [InlineData(0.043, 430_000L)] // 0.043 * 1e7 is 429,999.99999999994: truncating gives 429,999
    [InlineData(0.051, 510_000L)]
    [Trait("serves-spec", "SPEC-009")]
    [Trait("serves-spec", "SPEC-007")]
    public void AValueIsReadToTheNearestTick(double seconds, long ticks)
    {
        SecondsCodec.TryToTimeSpan(seconds, out var result).Should().BeTrue();
        result.Ticks.Should().Be(ticks);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-009")]
    [Trait("serves-spec", "SPEC-007")]
    public void EveryWholeMillisecondUpToTwoHours_ComesBackExactly()
    {
        long codecMisses = 0;
        long truncatingMisses = 0;
        for (long ms = 0; ms <= 7_200_000; ms++)
        {
            var written = TimeSpan.FromTicks(ms * TimeSpan.TicksPerMillisecond);
            var seconds = written.TotalSeconds; // what both files write

            if (!SecondsCodec.TryToTimeSpan(seconds, out var read) || read != written)
            {
                codecMisses++;
            }

            if (TimeSpan.FromSeconds(seconds) != written)
            {
                truncatingMisses++;
            }
        }

        truncatingMisses.Should().BeGreaterThan(0,
            "the sweep must be able to see the bug: the truncating reader misses some (444,169 measured on .NET 8 and .NET 10)");
        codecMisses.Should().Be(0, "every whole millisecond from 0 to 2 hours reads back to the tick");
    }
}
