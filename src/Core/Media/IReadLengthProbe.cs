namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// T-380 (SPEC-004 I69) — the length of a file whose header cannot state it, for a player that goes by the header.
/// <see cref="MediaProbe"/> is one.
/// </summary>
public interface IReadLengthProbe
{
    /// <summary>
    /// The length the probe read from the packets of the file at <paramref name="path"/> (an AVI that was never finished), or null for a
    /// file whose own header is to be trusted, or whose length cannot be read. A file that is no AVI costs a short read of its start and
    /// no ffprobe run; an AVI is probed, or answered from its probe.
    /// </summary>
    Task<TimeSpan?> GetReadLengthAsync(string path, CancellationToken ct = default);
}
