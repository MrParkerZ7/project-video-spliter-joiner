using System;
using System.Threading;
using System.Threading.Tasks;

namespace VideoSplitJoiner.Core.Media;

/// <summary>What the picture packets of a whole file say of its clock (T-445).</summary>
/// <param name="BreaksAfter">
/// How far into its pictures the decoding time stops running on: it goes back, or jumps more than an hour ahead, which is how
/// a clock that starts again far below the file's start reads. Null where it runs to the end.
/// </param>
/// <param name="UntimedPictures">
/// True when some picture packet has no presentation time, even with a program stream's missing times worked out
/// (<see cref="ProgramStream"/>).
/// </param>
public sealed record ClipClock(TimeSpan? BreaksAfter, bool UntimedPictures);

/// <summary>Reads a file's clock from all its picture packets (T-445).</summary>
public interface IClipClockProbe
{
    /// <summary>
    /// The clock of <paramref name="path"/>'s pictures, from the same scan as its keyframes; null where that scan did not read
    /// the packets. Only a caller's cancellation and a scan that fails altogether throw.
    /// </summary>
    Task<ClipClock?> GetClipClockAsync(string path, CancellationToken ct = default);
}
