using System;
using System.Threading.Tasks;

namespace VideoSplitJoiner.App.Media;

/// <summary>What <see cref="PreviewHeadSeek"/> needs of the element; every time is the element's own timestamp.</summary>
public interface IHeadSeekElement
{
    /// <summary>Where the element is.</summary>
    TimeSpan Landed { get; }

    /// <summary>True while play is on: FFME then plays on from where a seek landed, before that is read.</summary>
    bool IsPlaying { get; }

    /// <summary>FFME's seek. False when it was refused.</summary>
    Task<bool> Seek(TimeSpan target);

    /// <summary>FFME's frame step.</summary>
    Task<bool> Step(int direction);

    /// <summary>
    /// A seek with FFME's picture start <paramref name="back"/> earlier. To the first frame it leaves the element there
    /// with its cache filled from that frame; further in, a seek the cache does not hold is not FFME's seek to the start,
    /// which shows a broken picture in HEVC (T-311).
    /// </summary>
    Task<bool> Rewind(TimeSpan target, TimeSpan back);

    /// <summary>A short wait, longer on each attempt, while FFME decodes into the cache a rewind left part filled.</summary>
    Task Settle(int attempt);
}

/// <summary>
/// T-305 — the start of a transport or program stream, which FFME 7.0.361-beta.1 cannot seek into by itself. Kept WPF-free so
/// <see cref="FfmeMediaPlayer"/>'s decisions can be pinned headlessly.
///
/// <para>FFME seeks with a presentation time, and these demuxers search by decode time, which runs earlier. A seek into the
/// first keyframe interval then lands past the first keyframe: FFME drops it, lands on the second keyframe, or shows a picture
/// decoded from the middle of the interval while reporting the time asked for. Where it landed therefore says nothing, and
/// every seek and step back up to the end of that interval is made another way: with a seek index that makes FFME decode from
/// the start of the file (<see cref="HeadSeekIndex"/>). Nearer the start than FFME's own early seek, which the index has no
/// part in, the seek is made with the picture start moved back (<see cref="FfmePictureStart"/>), and the frame asked for then
/// comes from the cache it fills.</para>
///
/// <para>T-311: where FFME's seek to the start lands past the first keyframe, H.264 drops what it cannot decode and HEVC
/// shows it. So for a decoder that needs a keyframe to start from, no seek or step near the start is left to that seek.</para>
///
/// <para>T-322: the keyframes a HEVC index needs come from a scan of the whole file. A seek or step left to FFME before they are
/// in can show a broken picture, which FFME then keeps cached: <see cref="KeyframesAreIn"/> says so, and
/// <see cref="LeaveCacheAsync"/> goes far enough from it that the seek back decodes it anew.</para>
///
/// <para>The caller sends one seek or step through this class at a time: the index is switched on around that one seek.</para>
/// </summary>
public sealed class PreviewHeadSeek
{
    /// <summary>
    /// The longest first keyframe interval handled. Reading from the start decodes everything up to the target, so it is
    /// bounded; further on FFME seeks by itself, as before.
    /// </summary>
    public static readonly TimeSpan Reach = TimeSpan.FromSeconds(30);

    /// <summary>
    /// This much of the start is always read from the start of the file: before the second keyframe is known, and where it
    /// comes so early that the first second runs past it.
    /// </summary>
    public static readonly TimeSpan Always = TimeSpan.FromSeconds(1.5);

    // A seek that landed reports the time it was asked for.
    private static readonly TimeSpan Tolerance = TimeSpan.FromMilliseconds(1);

    // A first frame's own time can be a tick off the stream's, which would put it just outside the cache.
    private static readonly TimeSpan Inside = TimeSpan.FromMilliseconds(1);

    // How far playback can run on between a seek being done and its landing being read.
    private static readonly TimeSpan PlayDrift = TimeSpan.FromMilliseconds(500);

    // FFME takes a seek half its cache of 8 frames early, so a target under 5 frames in is sent to before the first frame,
    // where no index helps.
    private const int NearStart = 5;
    private const int HalfCache = 4;

    // For the same reason a target this few frames past the second keyframe is still sought from inside the first interval.
    private const int PastSecondKeyframe = 8;

    // FFME ends a seek as soon as its own target is decoded and fills the rest of the cache afterwards.
    private const int NearTries = 4;

    // T-322: how far from a picture a seek goes to leave FFME's cache round it: a second, and well past the frames cached.
    private static readonly TimeSpan CacheGap = TimeSpan.FromSeconds(1);
    private const int CacheGapFrames = 16;

    // T-310: how often the last frame is asked for. Asked with no wait in between, FFME leaves the frame before it on screen.
    private const int EndTries = 3;

    // FFME's step jumps only where its early seek goes before the first frame: from the first 5 frames, this many frames or
    // more, to the second keyframe. A long frame of a variable frame rate is a step like any other.
    private const int JumpFrames = 3;

    // How long a seek past the start waits for the second keyframe's time, asked for when the file was opened.
    private static readonly TimeSpan AnswerWait = TimeSpan.FromSeconds(3);

    // The open file, or null. A seek or a step keeps the one it began with, so a file unloaded or replaced under it is left
    // alone: nothing more is sent for it.
    private OpenFile? _file;

    /// <summary>True for an open file of a format FFME cannot seek from its start.</summary>
    public bool Applies => _file is not null;

    /// <summary>
    /// Take a newly opened file: its first frame's time, its frame rate and the index's switch. Returns where to say when the
    /// second keyframe is, to be called once, with null where it cannot be said; a seek past the start waits a little for it.
    /// Returns null for a file that gives no start, which is left to FFME.
    /// </summary>
    /// <param name="needsKeyframe">T-311: the decoder shows a broken picture when it starts anywhere else.</param>
    public Action<TimeSpan?>? Open(TimeSpan firstPicture, double fps, Action<bool> readFromStart, bool needsKeyframe = false)
    {
        ArgumentNullException.ThrowIfNull(readFromStart);
        if (firstPicture == TimeSpan.MinValue)
        {
            _file = null;
            return null;
        }

        var file = new OpenFile(firstPicture, TimeSpan.FromSeconds(1 / (fps > 0 ? fps : 30)), readFromStart)
        {
            NeedsKeyframe = needsKeyframe,
        };
        _file = file;
        return file.SecondKeyframeIs;
    }

    /// <summary>Forget the file.</summary>
    public void Reset() => _file = null;

    /// <summary>Seek to <paramref name="target"/>.</summary>
    public async Task<bool> SeekAsync(TimeSpan target, IHeadSeekElement element)
    {
        ArgumentNullException.ThrowIfNull(element);

        if (_file is not { } file)
        {
            return await element.Seek(target).ConfigureAwait(true);
        }

        // A time before the picture has no frame of its own.
        if (target < file.First + Inside)
        {
            target = file.First + Inside;
        }

        // Past what is known to be in the first interval: where its end is not known yet, wait for the answer.
        if (target >= file.ReadUpTo && !file.Answered.IsCompleted && target - file.First < Reach)
        {
            await Task.WhenAny(file.Answered, Task.Delay(AnswerWait)).ConfigureAwait(true);
            if (file != _file)
            {
                return false;
            }
        }

        if (target >= file.ReadUpTo)
        {
            file.LeftToFfme();
            return await element.Seek(target).ConfigureAwait(true);
        }

        if (target - file.First < NearStart * file.Frame)
        {
            return await RewindToAsync(file, target, element).ConfigureAwait(true);
        }

        file.ReadFromStart(true);
        try
        {
            return await element.Seek(target).ConfigureAwait(true);
        }
        finally
        {
            file.ReadFromStart(false);
        }
    }

    /// <summary>
    /// T-310 — seek to <paramref name="target"/>, at the picture's end, then to <paramref name="inside"/> its last frame. FFME
    /// ends a seek before the decoder has given up that frame, and asking for the same place again does not reach it; after a
    /// short wait it is cached, and asked for until the position says it is shown. Playing, FFME runs on to it by itself.
    /// T-312: an MP4 or MKV, which no file is opened here for, is asked the same way, and the asking ends once
    /// <paramref name="isSuperseded"/> says a newer seek has been asked for.
    /// T-326: on a variable frame rate <paramref name="inside"/> can be in a frame before the last, so
    /// <paramref name="pastShown"/> is then asked once, from the frame on screen, where to go instead, null for nowhere.
    /// </summary>
    public async Task<bool> SeekToEndAsync(
        TimeSpan target,
        TimeSpan inside,
        IHeadSeekElement element,
        Func<bool>? isSuperseded = null,
        Func<Task<TimeSpan?>>? pastShown = null)
    {
        ArgumentNullException.ThrowIfNull(element);

        var file = _file;
        var sent = await SeekAsync(target, element).ConfigureAwait(true);
        for (var attempt = 1; attempt <= EndTries && sent && !IsOver(); attempt++)
        {
            await element.Settle(attempt).ConfigureAwait(true);
            if (IsOver())
            {
                break;
            }

            sent = await SeekAsync(inside, element).ConfigureAwait(true);
            if (element.Landed >= inside - Tolerance)
            {
                break;
            }
        }

        if (pastShown is not null && sent && !IsOver()
            && await pastShown().ConfigureAwait(true) is { } further && !IsOver())
        {
            sent = await SeekAsync(further, element).ConfigureAwait(true);
        }

        return sent;

        bool IsOver() => file != _file || element.IsPlaying || isSuperseded?.Invoke() == true;
    }

    /// <summary>
    /// One frame step. Up to the end of the first interval the index is on while FFME steps, so a step that has to seek
    /// decodes from the start; one that still jumps or stays put (at the very start, or before FFME has decoded the next
    /// frame) is made as a seek.
    /// </summary>
    public async Task<bool> StepAsync(int direction, IHeadSeekElement element)
    {
        ArgumentNullException.ThrowIfNull(element);

        var before = element.Landed;
        if (_file is not { } file || before + (direction * file.Frame) >= file.ReadUpTo)
        {
            _file?.LeftToFfme();
            return await element.Step(direction).ConfigureAwait(true);
        }

        // Nothing is before the first frame, and FFME's own step there shows the second keyframe for a moment.
        if (direction < 0 && before - file.First < file.Frame / 2)
        {
            return true;
        }

        // T-311: a step FFME's cache does not hold is a seek, and this near the start it is the seek to the start.
        if (file.NeedsKeyframe && before + (direction * file.Frame) - file.First < NearStart * file.Frame)
        {
            return await StepNearStartAsync(file, before + (direction * file.Frame), element).ConfigureAwait(true);
        }

        bool sent;
        file.ReadFromStart(true);
        try
        {
            sent = await element.Step(direction).ConfigureAwait(true);
        }
        finally
        {
            file.ReadFromStart(false);
        }

        var landed = element.Landed;
        var moved = (landed - before) * direction;
        var jumped = moved >= JumpFrames * file.Frame
            && before - file.First < NearStart * file.Frame
            && (file.SecondKeyframe is not { } second || landed >= second - Tolerance);
        if (!sent || file != _file || (moved > Tolerance && !jumped))
        {
            return sent;
        }

        return await SeekAsync(before + (direction * file.Frame), element).ConfigureAwait(true);
    }

    /// <summary>
    /// T-322 — the keyframes are in the index from now on. True where a seek or a step was left to FFME without them, so that
    /// the picture, and the frames cached round it, may be broken. Not while a seek is running.
    /// </summary>
    public bool KeyframesAreIn()
    {
        if (_file is not { } file)
        {
            return false;
        }

        file.HasKeyframes = true;
        var broken = file.MayBeBroken;
        file.MayBeBroken = false;
        return broken;
    }

    /// <summary>
    /// T-322 — seek a second or more from <paramref name="at"/>, an element timestamp: back where there is room, else on.
    /// FFME answers a seek it has cached from the cache, so a seek straight back would show the broken frame again.
    /// </summary>
    public async Task<bool> LeaveCacheAsync(TimeSpan at, IHeadSeekElement element)
    {
        ArgumentNullException.ThrowIfNull(element);

        if (_file is not { } file)
        {
            return false;
        }

        var gap = TimeSpan.FromTicks(Math.Max(CacheGap.Ticks, CacheGapFrames * file.Frame.Ticks));
        return await SeekAsync(at - gap > file.First ? at - gap : at + gap, element).ConfigureAwait(true);
    }

    // T-311: from the cache where it holds the frame, so that no other frame flashes by; else as a seek near the start.
    private async Task<bool> StepNearStartAsync(OpenFile file, TimeSpan target, IHeadSeekElement element)
    {
        if (target < file.First + Inside)
        {
            target = file.First + Inside;
        }

        var sent = await FromCacheAsync(file, target, BackFrom(file), element).ConfigureAwait(true);
        if (!sent || file != _file || (element.Landed - target).Duration() <= Tolerance)
        {
            return sent;
        }

        return await SeekAsync(target, element).ConfigureAwait(true);
    }

    // Just past where FFME's early seek for the first frame lands, which is before that frame's decode time too where
    // that runs up to about 4 frames ahead of its presentation time.
    private static TimeSpan BackFrom(OpenFile file) => (HalfCache * file.Frame) - (2 * Inside);

    // The rewind reaches the first frame; a frame after it comes from the cache once FFME has decoded that far.
    private async Task<bool> RewindToAsync(OpenFile file, TimeSpan target, IHeadSeekElement element)
    {
        var start = file.First + Inside;

        var back = BackFrom(file);
        for (var attempt = 0; ; attempt++)
        {
            if (!await element.Rewind(start, back).ConfigureAwait(true))
            {
                return false;
            }

            if (target == start)
            {
                return true;
            }

            await element.Settle(attempt).ConfigureAwait(true);
            if (file != _file)
            {
                return false;
            }

            var sent = file.NeedsKeyframe
                ? await FromCacheAsync(file, target, back, element).ConfigureAwait(true)
                : await element.Seek(target).ConfigureAwait(true);
            var past = element.Landed - target;
            var landed = past >= -Tolerance && past <= (element.IsPlaying ? PlayDrift : Tolerance);
            if (!sent || landed || file != _file)
            {
                return sent;
            }

            if (attempt == NearTries - 1)
            {
                // Out of tries: the first frame is nearer than the second keyframe FFME left on screen.
                return await element.Rewind(start, back).ConfigureAwait(true);
            }
        }
    }

    // T-311: the frame should be in the cache the rewind filled. Where it is not yet, a plain seek would be FFME's seek to
    // the start; with the start moved back it shows nothing new, or reads from the first byte, and it is asked again.
    private static async Task<bool> FromCacheAsync(OpenFile file, TimeSpan target, TimeSpan back, IHeadSeekElement element)
    {
        file.ReadFromStart(true);
        try
        {
            return await element.Rewind(target, back).ConfigureAwait(true);
        }
        finally
        {
            file.ReadFromStart(false);
        }
    }

    private sealed class OpenFile(TimeSpan first, TimeSpan frame, Action<bool> readFromStart)
    {
        public TimeSpan First { get; } = first;

        public TimeSpan Frame { get; } = frame;

        public Action<bool> ReadFromStart { get; } = readFromStart;

        /// <summary>T-311: the decoder shows a broken picture when it starts anywhere but a keyframe.</summary>
        public bool NeedsKeyframe { get; init; }

        /// <summary>T-322: the index names every keyframe.</summary>
        public bool HasKeyframes { get; set; }

        /// <summary>T-322: a seek or a step was left to FFME without the keyframes it needs.</summary>
        public bool MayBeBroken { get; set; }

        public void LeftToFfme() => MayBeBroken |= NeedsKeyframe && !HasKeyframes;

        /// <summary>Targets before this are read from the start of the file.</summary>
        public TimeSpan ReadUpTo { get; private set; } = first + Always;

        /// <summary>The second keyframe's time, once said.</summary>
        public TimeSpan? SecondKeyframe { get; private set; }

        /// <summary>Done once the second keyframe's time has been said, or could not be.</summary>
        public Task Answered => _answered.Task;

        private readonly TaskCompletionSource _answered = new();

        public void SecondKeyframeIs(TimeSpan? second)
        {
            if (second is { } at)
            {
                SecondKeyframe = at;

                // Compared, not subtracted: "none in reach" is the largest time there is.
                var upTo = at >= First + Reach ? First + Reach : at + (PastSecondKeyframe * Frame);
                if (upTo > ReadUpTo)
                {
                    ReadUpTo = upTo;
                }
            }

            _answered.TrySetResult();
        }
    }
}
