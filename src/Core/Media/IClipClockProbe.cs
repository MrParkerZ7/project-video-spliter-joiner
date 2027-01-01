using System;
using System.Threading;
using System.Threading.Tasks;

namespace VideoSplitJoiner.Core.Media;

/// <summary>What the picture packets of a whole file say of its clock (T-445).</summary>
/// <param name="BreaksAfter">
/// How far into its pictures the decoding time first stops running on: it goes back, or jumps more than an hour ahead, which is
/// how a clock that starts again far below the file's start reads. A step ahead the sound runs through is a picture that stands
/// still, and is none (T-447). Null where it runs to the end.
/// </param>
/// <param name="UntimedPictures">
/// True when some picture packet has no presentation time, even with a program stream's missing times worked out
/// (<see cref="ProgramStream"/>).
/// </param>
/// <param name="ShortestStepBack">
/// The least the decoding time goes back where it breaks, over every break of the file (T-447); null where it never goes back.
/// </param>
public sealed record ClipClock(TimeSpan? BreaksAfter, bool UntimedPictures, TimeSpan? ShortestStepBack = null);

/// <summary>A step ahead of the clock that took the sound with it (T-447), as two recordings put end to end can leave.</summary>
/// <param name="From">The decoding time of the last picture before it, in the file's own times.</param>
/// <param name="Length">How far the next picture's decoding time is from it.</param>
/// <param name="Shortest">The shortest such step of the file: a split that allows a longer step mends none that short.</param>
public sealed record ClockJump(TimeSpan From, TimeSpan Length, TimeSpan Shortest);

/// <summary>Reads a file's clock from all its picture packets (T-445).</summary>
public interface IClipClockProbe
{
    /// <summary>
    /// The clock of <paramref name="path"/>'s pictures, from the same scan as its keyframes; null where that scan did not read
    /// the packets. The sound is read only where the picture steps over an hour ahead. Only a caller's cancellation and a scan
    /// that fails altogether throw.
    /// </summary>
    Task<ClipClock?> GetClipClockAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// The first place where the picture's decoding time jumps ahead by over 10 s, and up to an hour, and the sound jumps with
    /// it: from one sound packet to the next there is a gap of over 10.5 s that leaves at most 9.5 s of the step with sound,
    /// which ffmpeg mends where it reads the file itself (T-447). A step the sound runs through is a picture that stands
    /// still. Null where there is none, where nothing tells (a file with no sound), or where the packets
    /// cannot be read. Only a caller's cancellation throws.
    /// </summary>
    Task<ClockJump?> GetClockJumpAsync(string path, CancellationToken ct = default);
}
