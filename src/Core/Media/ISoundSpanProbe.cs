using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// Where the sound tracks of a file start and end (T-411): what a Join asks to say how far uncompressed sound gets out of step
/// with its pictures. Kept apart from <see cref="IMediaProbe"/> like the other packet questions: <see cref="MediaProbe"/>
/// implements it, and a probe that does not leaves the join with no word about it. Both answers are keyed by stream index, as
/// source times, leave out a stream with no such packet, and are null when it cannot be said; never an error but the caller's
/// own cancellation.
/// </summary>
public interface ISoundSpanProbe
{
    /// <summary>
    /// For each sound stream of <paramref name="path"/>, when its sound starts for a copy that reads the file from
    /// <paramref name="from"/> (null: from its start, what an edit list hides included): the time of its first packet there,
    /// moved back by as much as its first packets overlap one another, since a copy writes all their samples. Only the start of
    /// the file is read, so a stream that starts far into it is not named.
    /// </summary>
    Task<IReadOnlyDictionary<int, TimeSpan>?> GetSoundStartsAsync(
        string path, TimeSpan? from, CancellationToken ct = default);

    /// <summary>
    /// For each sound stream of <paramref name="path"/> named in <paramref name="streams"/>, when its last packet ends, of
    /// those that start before <paramref name="until"/> (null: all of them). <paramref name="stated"/> is the source time the
    /// file says it ends at: the end of the file is read, and all of it where one of those streams has no packet there.
    /// </summary>
    Task<IReadOnlyDictionary<int, TimeSpan>?> GetSoundEndsAsync(
        string path, IReadOnlyCollection<int> streams, TimeSpan stated, TimeSpan? until, CancellationToken ct = default);
}
