namespace VideoSplitJoiner.Core.Media;

/// <summary>What an MP4 or QuickTime file's edit list hides that a stream copy would bring back (T-348).</summary>
/// <param name="SoundBeforeStart">True when sound beyond an encoder's priming is stored before the file's start and not played.</param>
/// <param name="HiddenFrom">
/// The first video packet time the edit hides at the END of the file. Null when it hides nothing there, and when a shown picture is
/// decoded at or after it (an edit list of several pieces), where the file cannot be ended by decoding time without losing that picture.
/// </param>
public sealed record HiddenEdges(bool SoundBeforeStart, TimeSpan? HiddenFrom);

/// <summary>Asks a file what it hides at its ends (T-348). <see cref="MediaProbe"/> is one.</summary>
public interface IHiddenEdgesProbe
{
    /// <summary>
    /// What <paramref name="path"/> hides, or null when it cannot be said (no file, ffprobe failed); never an error.
    /// <paramref name="end"/> is the source time the file ends at (format start plus duration).
    /// </summary>
    Task<HiddenEdges?> GetHiddenEdgesAsync(string path, TimeSpan end, CancellationToken ct = default);
}
