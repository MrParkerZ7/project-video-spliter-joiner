namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// What a cut has to know of an MP4 or QuickTime video whose edit list plays several pieces of its media one after the other (T-349).
/// The demuxer hands out each piece from the keyframe before it to the keyframe after it, the hidden pictures flagged, all on the file's
/// one timeline. So beside a joint one time can name two places, and a stream copy over the joint brings the hidden pictures along.
/// </summary>
/// <param name="CleanKeyframes">
/// The shown keyframes a cut can be made at, ascending: everything stored before one is shown before it, and everything stored from the
/// next keyframe on is shown after it.
/// </param>
/// <param name="HiddenBetween">The times of the hidden pictures between the first and the last shown one, ascending.</param>
public sealed record EditPieces(IReadOnlyList<TimeSpan> CleanKeyframes, IReadOnlyList<TimeSpan> HiddenBetween)
{
    /// <summary>Two times nearer than this are one time.</summary>
    private static readonly TimeSpan Same = TimeSpan.FromMilliseconds(1);

    /// <summary>Read the pieces out of the video's packets, in the order they are stored.</summary>
    internal static EditPieces From(IReadOnlyList<(TimeSpan Time, bool Hidden, bool Keyframe)> packets)
    {
        // The earliest time from each packet on.
        var earliest = new TimeSpan[packets.Count + 1];
        earliest[^1] = TimeSpan.MaxValue;
        for (var i = packets.Count - 1; i >= 0; i--)
        {
            earliest[i] = packets[i].Time < earliest[i + 1] ? packets[i].Time : earliest[i + 1];
        }

        var clean = new List<TimeSpan>();
        var latest = TimeSpan.MinValue; // of the packets before the one looked at
        TimeSpan? candidate = null;     // the last keyframe, until the next one says that nothing after it is shown before it
        for (var i = 0; i <= packets.Count; i++)
        {
            if (i < packets.Count && !packets[i].Keyframe)
            {
                latest = packets[i].Time > latest ? packets[i].Time : latest;
                continue;
            }

            if (candidate is { } keyframe && earliest[i] > keyframe + Same)
            {
                clean.Add(keyframe);
            }

            if (i < packets.Count)
            {
                var (time, hidden, _) = packets[i];
                candidate = !hidden && (latest == TimeSpan.MinValue || latest < time - Same) ? time : null;
                latest = time > latest ? time : latest;
            }
        }

        var shown = packets.Where(p => !p.Hidden).Select(p => p.Time).ToList();
        var between = shown.Count == 0
            ? new List<TimeSpan>()
            : packets.Where(p => p.Hidden && p.Time > shown.Min() && p.Time < shown.Max()).Select(p => p.Time).Order().ToList();
        return new EditPieces(clean.AsReadOnly(), between.AsReadOnly());
    }
}

/// <summary>Asks a file whether its video is put together from several pieces (T-349). <see cref="MediaProbe"/> is one.</summary>
public interface IEditPiecesProbe
{
    /// <summary>True when the video's edit list plays two or more pieces of its media. Reads the file's header only.</summary>
    bool HasSeveralPieces(string path);

    /// <summary>The pieces, from a read of every video packet; null when they cannot be read (no file, ffprobe failed).</summary>
    Task<EditPieces?> GetEditPiecesAsync(string path, CancellationToken ct = default);
}
