namespace VideoSplitJoiner.Core.Media;

/// <summary>Where a file's first packets are (T-347), each a source timestamp.</summary>
/// <param name="EarliestPacket">
/// The earliest packet of the picture, or of a sound stream still playing when the picture starts that leads it by up to a
/// second. A subtitle, chapter, data or second
/// picture track, and a sound track that ended before the cut, are left out: in a trimmed file their hidden packets can sit
/// minutes before the picture's.
/// </param>
/// <param name="FirstPicture">The earliest packet of the picture.</param>
/// <param name="OpeningPicture">
/// The picture's first packet in the file's own order, the keyframe the file opens on. It differs from
/// <paramref name="FirstPicture"/> where an open GOP has pictures shown before their keyframe.
/// </param>
/// <param name="LeavesAGap">
/// True when one of the sound tracks asked about does not play from <paramref name="EarliestPacket"/>: it begins more than a
/// tenth of a second after it, or has ended.
/// </param>
/// <param name="SoundEnded">True when one of those tracks has no packet at or after the picture's start.</param>
/// <param name="BetweenKeyframes">
/// True when <paramref name="OpeningPicture"/>, or the first packet of another picture track, is no keyframe (T-412): the file
/// starts between keyframes, so it may hold none that a seek to <paramref name="EarliestPacket"/> could land on.
/// </param>
public readonly record struct ClipHead(
    TimeSpan EarliestPacket, TimeSpan FirstPicture, TimeSpan OpeningPicture, bool LeavesAGap = false, bool SoundEnded = false,
    bool BetweenKeyframes = false);

/// <summary>
/// The one question a Join asks of a clip's start (T-347), kept apart from <see cref="IMediaProbe"/> like the other packet questions
/// (<see cref="IVideoFrameProbe"/>): <see cref="MediaProbe"/> implements it, and a probe that does not leaves the join list as it was.
/// </summary>
public interface IClipHeadProbe
{
    /// <summary>
    /// The packet times at the start of <paramref name="path"/>, the picture being its stream <paramref name="videoStreamIndex"/>, after
    /// the edit list, so a hidden packet's time is below zero. <paramref name="soundTracks"/> are the streams
    /// <see cref="ClipHead.LeavesAGap"/> is answered for. Null when it cannot be said (no file, ffprobe failed, no packet of the
    /// picture among the first); never an error but the caller's own cancellation. Reads the start of the file only.
    /// </summary>
    Task<ClipHead?> GetClipHeadAsync(
        string path, int videoStreamIndex, IReadOnlyCollection<int> soundTracks, CancellationToken ct = default);
}
