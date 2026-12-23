namespace VideoSplitJoiner.Core.Profiles;

/// <summary>
/// One earlier cut of a saved profile (T-333): the intro and outro it had, and the time it stopped being used. Only the
/// cut is kept - never the name or the picture. The offsets are validated as <see cref="CutProfile"/>'s are.
/// </summary>
/// <param name="IntroFromStart">The intro offset from the start of the file. Non-negative.</param>
/// <param name="OutroFromEnd">The outro offset from the end of the file, or <c>null</c> for none. Non-negative when present.</param>
/// <param name="ReplacedAt">When another cut took this one's place.</param>
public sealed record CutProfileVersion(TimeSpan IntroFromStart, TimeSpan? OutroFromEnd, DateTimeOffset ReplacedAt)
{
    /// <summary>The intro offset from the start of the file (non-negative).</summary>
    public TimeSpan IntroFromStart { get; init; } = IntroFromStart < TimeSpan.Zero
        ? throw new ArgumentOutOfRangeException(nameof(IntroFromStart), IntroFromStart, "A cut offset must be non-negative.")
        : IntroFromStart;

    /// <summary>The outro offset from the end of the file (non-negative when present); <c>null</c> for none.</summary>
    public TimeSpan? OutroFromEnd { get; init; } = OutroFromEnd < TimeSpan.Zero
        ? throw new ArgumentOutOfRangeException(nameof(OutroFromEnd), OutroFromEnd, "A cut offset must be non-negative.")
        : OutroFromEnd;

    /// <summary>Whether <paramref name="profile"/> cuts exactly where this version did (both offsets equal).</summary>
    /// <exception cref="ArgumentNullException"><paramref name="profile"/> is null.</exception>
    public bool HasCutsOf(CutProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return IntroFromStart == profile.IntroFromStart && OutroFromEnd == profile.OutroFromEnd;
    }
}
