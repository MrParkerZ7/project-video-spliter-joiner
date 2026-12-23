namespace VideoSplitJoiner.Core.Profiles;

/// <summary>
/// The rule that keeps a saved profile's earlier cuts (T-333). Pure: it takes a list, returns a list, and reads no
/// clock. The list is newest first, holds each cut once, and holds at most <see cref="MaxVersions"/>.
/// </summary>
public static class CutProfileHistory
{
    /// <summary>How many earlier cuts a profile keeps; the next different one drops the oldest.</summary>
    public const int MaxVersions = 20;

    /// <summary>
    /// The history after <paramref name="replaced"/> gave way to <paramref name="next"/> at <paramref name="at"/>.
    /// <list type="number">
    ///   <item>The two cut at the same places (a picture change, a rename, a reorder): the history as it is.</item>
    ///   <item>Otherwise <paramref name="replaced"/>'s cut goes to the front with <paramref name="at"/>, any older entry of
    ///   the same cut is taken out, and the list is cut to <see cref="MaxVersions"/>. An entry holding
    ///   <paramref name="next"/>'s cut is NOT taken out: a nudge that only passes through an old cut would delete it.</item>
    /// </list>
    /// <paramref name="history"/> is never changed.
    /// </summary>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public static IReadOnlyList<CutProfileVersion> Keep(
        IReadOnlyList<CutProfileVersion> history, CutProfile replaced, CutProfile next, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentNullException.ThrowIfNull(replaced);
        ArgumentNullException.ThrowIfNull(next);

        if (replaced.IntroFromStart == next.IntroFromStart && replaced.OutroFromEnd == next.OutroFromEnd)
        {
            return history;
        }

        var kept = new List<CutProfileVersion> { new(replaced.IntroFromStart, replaced.OutroFromEnd, at) };
        foreach (var version in history)
        {
            if (kept.Count == MaxVersions)
            {
                break;
            }

            if (!version.HasCutsOf(replaced))
            {
                kept.Add(version);
            }
        }

        return kept;
    }
}
