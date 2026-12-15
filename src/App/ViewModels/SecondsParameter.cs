using System.Globalization;

namespace VideoSplitJoiner.App.ViewModels;

/// <summary>
/// T-313 — the one reading of a "signed whole seconds" command parameter, shared by the player's skip buttons
/// (<see cref="PlayerViewModel.SkipCommand"/>) and the Profiles card's nudge buttons
/// (<see cref="BulkCutViewModel.NudgeIntroCommand"/>, <see cref="BulkCutViewModel.NudgeOutroCommand"/>).
///
/// <para>It lived, private, in <see cref="PlayerViewModel"/> and moved here with its behaviour unchanged. It reads
/// <see cref="NumberStyles.Float"/>, so it also yields NaN, infinity and fractions: a caller that wants only a few
/// amounts (the nudge takes ±1, ±5 and ±10) checks the value it gets back.</para>
/// </summary>
internal static class SecondsParameter
{
    /// <summary>
    /// Parse a command parameter (a <see cref="double"/>, an <see cref="int"/>, or a string such as <c>"10"</c> /
    /// <c>"-5"</c> / <c>"+5"</c>, read with the invariant culture) into a seconds value. Anything else, or text that
    /// does not parse, is 0 (no-op).
    /// </summary>
    internal static double Parse(object? parameter) => parameter switch
    {
        double d => d,
        int i => i,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) => v,
        _ => 0d,
    };
}
