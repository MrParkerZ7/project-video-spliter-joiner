using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// When the sound packets of one stream are shown (T-352): what a check of a written Matroska file asks, since a seek into a
/// file that stores its sound ahead of the picture skips the sound stored before the cluster it lands on.
/// </summary>
public interface ISoundPacketProbe
{
    /// <summary>
    /// The presentation times (source timestamps, in order) of the packets of stream <paramref name="streamIndex"/> shown in
    /// <c>[from, to)</c>. The read starts from <paramref name="from"/> as a seek does, so ask from well before the time of
    /// interest. Null when it cannot be said (no file, ffprobe failed, a packet with no time); never an error.
    /// </summary>
    Task<IReadOnlyList<TimeSpan>?> GetSoundPacketTimesAsync(
        string path, int streamIndex, TimeSpan from, TimeSpan to, CancellationToken ct = default);
}
