namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// What a Join asks of how much of a clip is there (T-415), and a cut of the file it cuts (T-425), kept apart from
/// <see cref="IMediaProbe"/> like the other packet questions: <see cref="MediaProbe"/> implements it, and a probe that does not
/// leaves both with no word about it.
/// </summary>
public interface IClipContentProbe
{
    /// <summary>
    /// The last moment a picture or sound packet of <paramref name="path"/> reaches, a source time, or a subtitle that starts
    /// no earlier than that. <paramref name="stated"/> is the source time the file says it ends at. Reads the end of the file,
    /// and all of it where the end holds no picture or sound near <paramref name="stated"/>. Null when it cannot be said; never an error but the caller's own
    /// cancellation.
    /// </summary>
    Task<TimeSpan?> GetContentEndAsync(string path, TimeSpan stated, CancellationToken ct = default);

    /// <summary>
    /// True when the file is shorter than its own container says it is: an AVI or a Matroska file cut off after it was closed.
    /// </summary>
    bool IsShorterThanItsHeader(string path);

    /// <summary>True when the file is a Matroska file that states its size: one its writer closed.</summary>
    bool StatesItsSize(string path);
}
