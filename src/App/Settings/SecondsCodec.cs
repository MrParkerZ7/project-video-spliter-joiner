using System;

namespace VideoSplitJoiner.App.Settings;

/// <summary>
/// Reads a cut profile's offset, persisted as seconds (a <see cref="double"/>), back into a <see cref="TimeSpan"/>
/// rounded to the nearest tick (T-271; SPEC-007 I12 and I81, SPEC-009 I18).
///
/// <para>Both files that hold profiles, the settings file and a profile backup, write
/// <see cref="TimeSpan.TotalSeconds"/>. <see cref="TimeSpan.FromSeconds(double)"/> multiplies by 1e7 and truncates,
/// and for about 6% of whole-millisecond offsets the product lands just below the integer (0.043 s gives
/// 429,999.99999999994), so the profile came back one tick short. Rounding gives back the written tick count
/// exactly for any offset below 2^51 ticks (about 7 years), so files written by every earlier version read back to
/// the tick too, and the file format does not change.</para>
///
/// <para>Above 2^51 ticks neither reader is exact: rounding and truncating can each come back a tick off there, and no
/// cut profile offset is that long.</para>
///
/// <para>The top of the range keeps what the truncating reader did, value for value: a product with 1e7 of exactly 2^63
/// (<c>TimeSpan.MaxValue.TotalSeconds</c>, and the next double above it) was returned as <see cref="TimeSpan.MaxValue"/>,
/// and anything above it threw, which both readers turned into a skipped row.</para>
/// </summary>
internal static class SecondsCodec
{
    /// <summary>2^63 as a double (it is also <c>(double)long.MaxValue</c>): the one product a <c>long</c> cannot hold.</summary>
    private const double TwoToThe63 = 9.223372036854775807E18;

    /// <summary>
    /// Convert persisted seconds to a <see cref="TimeSpan"/>, rounded to the nearest tick (half a tick away from zero).
    /// Returns false, with <paramref name="result"/> zero, for NaN, an infinity, a negative value, or a value whose tick
    /// count is above 2^63: a value no <see cref="TimeSpan"/> offset can be. A tick count of exactly 2^63 is
    /// <see cref="TimeSpan.MaxValue"/>, as it was for <see cref="TimeSpan.FromSeconds(double)"/>.
    /// </summary>
    public static bool TryToTimeSpan(double seconds, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0)
        {
            return false;
        }

        var ticks = Math.Round(seconds * TimeSpan.TicksPerSecond, MidpointRounding.AwayFromZero);
        if (ticks > TwoToThe63)
        {
            return false; // more ticks than any TimeSpan holds (FromSeconds threw here)
        }

        result = ticks >= TwoToThe63 ? TimeSpan.MaxValue : TimeSpan.FromTicks((long)ticks);
        return true;
    }
}
