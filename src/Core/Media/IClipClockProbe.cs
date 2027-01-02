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

/// <summary>What a split of a file does at a place where its clock is broken (T-448).</summary>
public enum ClockStepKind
{
    /// <summary>The clock starts again, so that one time can name two places; what follows is moved to run on.</summary>
    Restart,

    /// <summary>
    /// A <see cref="Restart"/> within the limit that ffmpeg mends twice over, the sound of one stretch being stored after the
    /// picture of the next or the other way round: one picture then stands still for as long as the clock went back.
    /// </summary>
    RestartMovedTwice,

    /// <summary>A step ahead over the limit: what follows is moved back, and its times are no longer the file's.</summary>
    Jump,

    /// <summary>A jump, the sound with it, that the limit keeps: one picture stays, with no sound, for its length.</summary>
    KeptJump,

    /// <summary>
    /// One picture's time is damaged, by no more than the limit (T-449): ffmpeg, reading the file, takes it for a clock that moved
    /// and never takes that back, so one picture stays there and everything after it is moved that much later.
    /// </summary>
    Damaged,

    /// <summary>A <see cref="Damaged"/> time of a sound packet (T-449): ffmpeg does the same at it.</summary>
    DamagedSound,

    /// <summary>
    /// A long step the limit keeps with no sound at it (T-451): a picture that stands still and a clock that jumped look the
    /// same there. One picture stays for its length.
    /// </summary>
    UntoldStep,

    /// <summary>
    /// A sound track ffmpeg moves against the picture from here, at the limit the split passes (T-451): no limit it may pass
    /// keeps the two together.
    /// </summary>
    SoundMoved,

    /// <summary>
    /// ffmpeg lays a later recording's sound among this one's pictures from here (T-451), past a restart or a jump: a part of
    /// this stretch that ends past here can end with it.
    /// </summary>
    SoundTaken,

    /// <summary>
    /// A sound track stops here, before its picture does, and what it holds next is a later recording's or goes back
    /// (T-451): a part ended after it by its time alone would be handed the later sound.
    /// </summary>
    SoundStops,

    /// <summary>
    /// A sound track pauses here for over the limit, the picture running on (T-451): a part ended inside the pause by its time
    /// alone would be handed the sound after it.
    /// </summary>
    SoundPauses,
}

/// <summary>A place where a file's clock is broken, and what a split does there (T-448).</summary>
/// <param name="From">The decoding time of the last picture before it, in the file's own times.</param>
/// <param name="Length">
/// How far the next picture's decoding time is from it: negative where the clock goes back. Of a <see cref="ClockStepKind.Damaged"/>
/// time, how far it is from where the clock puts it; of <see cref="ClockStepKind.SoundMoved"/> sound, how far it is moved,
/// below zero when it comes early; of <see cref="ClockStepKind.SoundStops"/> and <see cref="ClockStepKind.SoundPauses"/>,
/// how far the track's next time is from its last.
/// </param>
/// <param name="Kind">What the split does there.</param>
/// <param name="Stretch">
/// Of any place but a restart itself, in a file whose clock starts again (T-449): how often it has started again before it, in
/// the order the file holds it, so that one time two stretches hold is not taken for the wrong one's. Null elsewhere.
/// </param>
/// <param name="Since">
/// Of <see cref="ClockStepKind.SoundMoved"/> sound, the track's last time before the move, where that is in the same stretch:
/// a part sought from past it does not meet the move. Of <see cref="ClockStepKind.SoundStops"/> and
/// <see cref="ClockStepKind.SoundPauses"/>, the time of the last picture stored before the track's last packet: a part sought
/// from past it does not meet that packet. Of <see cref="ClockStepKind.SoundTaken"/>, the time of the last of the earlier
/// pictures: a part that starts past it never meets that sound. Null elsewhere.
/// </param>
public sealed record ClockStep(TimeSpan From, TimeSpan Length, ClockStepKind Kind, int? Stretch = null, TimeSpan? Since = null);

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

    /// <summary>
    /// T-448: the places of the picture's clock that a split which allows a step of <paramref name="limit"/> does something
    /// at: each clock that starts again (any step back among them), each step ahead over the limit, and each jump the limit
    /// keeps. A step ahead the sound runs through, at or under the limit, is a still picture and is none. Each single damaged
    /// picture or sound time at most the limit out is one too (T-449), each kept step with no sound at it, each place from
    /// which a sound track is moved against the picture and each where one stops early (T-451). Empty where there is none and
    /// where the packets cannot be read.
    /// Only a caller's cancellation throws.
    /// </summary>
    Task<IReadOnlyList<ClockStep>> GetClockStepsAsync(string path, TimeSpan limit, CancellationToken ct = default);
}
