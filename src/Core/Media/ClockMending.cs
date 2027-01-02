namespace VideoSplitJoiner.Core.Media;

/// <summary>One picture or sound packet of a transport or program stream, in the order ffmpeg hands them out.</summary>
/// <param name="Sound">True for a sound packet, false for a picture's.</param>
/// <param name="Track">The stream's index.</param>
/// <param name="Time">Its decoding time.</param>
/// <param name="Duration">How long it lasts; zero where the file does not say.</param>
/// <param name="Position">Where in the file it starts; below zero where the file does not say.</param>
internal readonly record struct StoredPacket(bool Sound, int Track, TimeSpan Time, TimeSpan Duration, long Position = -1);

/// <summary>A place from which a sound track comes out beside the picture it is stored with (T-451).</summary>
/// <param name="From">The decoding time of that picture, in the file's own times.</param>
/// <param name="By">How far the sound is moved against it: below zero when the sound comes early.</param>
/// <param name="Stretch">How often the picture's clock has started again before that picture.</param>
/// <param name="Length">How much sound comes out so.</param>
/// <param name="Since">
/// The track's last time before the move, where that is in the same stretch; null where the track held none of that stretch
/// before it.
/// </param>
internal readonly record struct SoundShift(TimeSpan From, TimeSpan By, int Stretch, TimeSpan Length, TimeSpan? Since = null);

/// <summary>A place from which ffmpeg lays later sound among the pictures before a restart or a jump (T-451).</summary>
/// <param name="From">Where that sound begins to lie, in the earlier pictures' own times.</param>
/// <param name="Stretch">The stretch of those pictures.</param>
/// <param name="Length">How much of the later sound lies ahead of where they end.</param>
/// <param name="Before">The time of the last of those pictures: what starts past it never meets that sound.</param>
internal readonly record struct SoundLaid(TimeSpan From, int Stretch, TimeSpan Length, TimeSpan Before);

/// <summary>
/// ffmpeg's rule for a broken clock, followed over a file's packets (T-448, T-451): one offset for the whole file, changed
/// where a track's decoding time, from where its last packet ended, steps by more than the limit or goes back behind that
/// packet. A track with no packet yet is held against the last time of any track.
/// </summary>
internal static class ClockMending
{
    /// <summary>A decoding time that goes back by more than this is mended, whatever the limit.</summary>
    private static readonly TimeSpan Back = TimeSpan.FromMilliseconds(100);

    /// <summary>A step ahead longer than this is a clock that started again below where it was, read as wrapped round.</summary>
    private static readonly TimeSpan Wrapped = TimeSpan.FromHours(1);

    /// <summary>Sound moved by no more than this against its picture is in step.</summary>
    private static readonly TimeSpan InStep = TimeSpan.FromSeconds(0.5);

    /// <summary>
    /// Less sound than this out of step is no moved track: it is a damaged time, or the packets of one recording stored after
    /// the first of the next.
    /// </summary>
    private static readonly TimeSpan ShortestShift = TimeSpan.FromSeconds(1.5);

    /// <summary>What a packet that states no duration counts for, among the sound out of step.</summary>
    private static readonly TimeSpan SomeSound = TimeSpan.FromMilliseconds(20);

    /// <summary>A picture this near a sound packet's time is the one it is stored with.</summary>
    private static readonly TimeSpan SameTime = TimeSpan.FromMilliseconds(250);

    /// <summary>Sound with no picture within this of its time, as inside a still picture, is held against none.</summary>
    private static readonly TimeSpan Nearby = TimeSpan.FromSeconds(2);

    /// <summary>A picture that stands this much longer than the file has it is a still stretch mending made.</summary>
    private static readonly TimeSpan Still = TimeSpan.FromSeconds(0.5);

    /// <summary>How many pictures before and after a sound packet's place in the file are looked at.</summary>
    private const int Reach = 150;

    /// <summary>
    /// What ffmpeg adds to each packet's time when it reads the file itself with <paramref name="limit"/> as its clock limit,
    /// and each step it takes out to do so.
    /// </summary>
    public static (TimeSpan[] Offsets, IReadOnlyList<TimeSpan> Steps) Follow(IReadOnlyList<StoredPacket> packets, TimeSpan limit)
    {
        var offsets = new TimeSpan[packets.Count];
        var steps = new List<TimeSpan>();
        var tracks = new Dictionary<int, (TimeSpan Played, TimeSpan Ends)>();
        var offset = TimeSpan.Zero;
        TimeSpan? lastOfAny = null;
        for (var i = 0; i < packets.Count; i++)
        {
            var packet = packets[i];
            var played = packet.Time + offset;
            var seen = tracks.TryGetValue(packet.Track, out var last);
            if (seen || lastOfAny is not null)
            {
                var step = played - (seen ? last.Ends : lastOfAny!.Value);
                if (step.Duration() > limit || (seen && played + Back < last.Played))
                {
                    offset -= step;
                    played -= step;
                    steps.Add(step);
                }
            }

            offsets[i] = offset;
            tracks[packet.Track] = (played, played + packet.Duration);
            lastOfAny = played;
        }

        return (offsets, steps);
    }

    /// <summary>
    /// How much longer than the file has them pictures stand with those <paramref name="offsets"/>: each picture's step from
    /// the last is held against the file's own, or that picture's length where the file's step is less, as at a break.
    /// </summary>
    public static TimeSpan Standing(IReadOnlyList<StoredPacket> packets, IReadOnlyList<TimeSpan> offsets)
    {
        var tracks = new Dictionary<int, (TimeSpan Stored, TimeSpan Played, TimeSpan Length)>();
        var standing = TimeSpan.Zero;
        for (var i = 0; i < packets.Count; i++)
        {
            var packet = packets[i];
            if (packet.Sound)
            {
                continue;
            }

            var played = packet.Time + offsets[i];
            if (tracks.TryGetValue(packet.Track, out var last))
            {
                var held = packet.Time - last.Stored > last.Length ? packet.Time - last.Stored : last.Length;
                if (played - last.Played > held + Still)
                {
                    standing += played - last.Played - held;
                }
            }

            tracks[packet.Track] = (packet.Time, played, packet.Duration);
        }

        return standing;
    }

    /// <summary>
    /// The stretch each packet is stored in: how often the picture's clock has started again before its place in the file.
    /// <paramref name="pictures"/> names the stretch of each packet of the first picture track, in order. By the place in the
    /// file, not the order handed out: ffmpeg hands on the last packet of a recording after the first of the next. A sound
    /// track's own stretch starts where its clock starts again, where that is ahead of the stretch's first picture: a
    /// recording's sound can be stored before its picture.
    /// </summary>
    public static int[] Stretches(IReadOnlyList<StoredPacket> packets, IReadOnlyList<int> pictures)
    {
        var places = Places(packets);
        var starts = new List<(long Place, long Before, int Stretch)>(); // each later stretch's first picture, and the one ahead
        var ordinal = 0;
        var stretch = 0;
        long last = -1;
        var video = FirstPictureTrack(packets);
        for (var i = 0; i < packets.Count && ordinal < pictures.Count; i++)
        {
            if (!packets[i].Sound && packets[i].Track == video)
            {
                if (pictures[ordinal] > stretch)
                {
                    stretch = pictures[ordinal];
                    starts.Add((places[i], last, stretch));
                }

                last = places[i];
                ordinal++;
            }
        }

        var restarts = new Dictionary<(int Track, int Stretch), long>(); // where a sound track's own clock starts again
        var times = new Dictionary<int, TimeSpan>();
        for (var i = 0; i < packets.Count; i++)
        {
            var packet = packets[i];
            if (!packet.Sound)
            {
                continue;
            }

            if (times.TryGetValue(packet.Track, out var time) && (time - packet.Time > Back || packet.Time - time > Wrapped))
            {
                foreach (var start in starts)
                {
                    if (places[i] > start.Before && places[i] < start.Place)
                    {
                        restarts.TryAdd((packet.Track, start.Stretch), places[i]);
                    }
                }
            }

            times[packet.Track] = packet.Time;
        }

        var stretches = new int[packets.Count];
        for (var i = 0; i < packets.Count; i++)
        {
            foreach (var start in starts)
            {
                if (places[i] >= (restarts.TryGetValue((packets[i].Track, start.Stretch), out var own) ? own : start.Place))
                {
                    stretches[i] = start.Stretch;
                }
            }
        }

        return stretches;
    }

    /// <summary>
    /// Each packet's place in the file: a sound frame that states none starts where the last of its track did. Its number in
    /// the order handed out where no packet states one.
    /// </summary>
    public static long[] Places(IReadOnlyList<StoredPacket> packets)
    {
        var places = new long[packets.Count];
        var lasts = new Dictionary<int, long>();
        var stated = packets.Any(p => p.Position >= 0);
        for (var i = 0; i < packets.Count; i++)
        {
            var packet = packets[i];
            places[i] = !stated ? i : packet.Position >= 0 ? packet.Position : lasts.GetValueOrDefault(packet.Track, i);
            lasts[packet.Track] = places[i];
        }

        return places;
    }

    /// <summary>
    /// Where sound comes out beside its picture: each sound packet's offset is held against that of the picture packet of its
    /// own stretch stored nearest it of the same time. <paramref name="pictures"/> names the stretch of each picture packet,
    /// in order; a picture's step over <paramref name="limit"/> opens a recording as a restart does.
    /// </summary>
    public static IReadOnlyList<SoundShift> Shifts(
        IReadOnlyList<StoredPacket> packets, IReadOnlyList<TimeSpan> offsets, IReadOnlyList<int> pictures, TimeSpan? limit = null)
    {
        var picture = new List<int>(); // where each picture packet of the first picture track is stored
        var video = FirstPictureTrack(packets);
        for (var i = 0; i < packets.Count; i++)
        {
            if (!packets[i].Sound && packets[i].Track == video)
            {
                picture.Add(i);
            }
        }

        var stretches = Stretches(packets, pictures);
        var found = new List<SoundShift>();
        var runs = new Dictionary<int, SoundShift>(); // each track's sound out of step so far
        var lasts = new Dictionary<int, (TimeSpan Time, int Stretch)>(); // each track's packet before the one at hand
        // The first picture past each restart or jump: the time sound leading it starts from, and a picture a little on, past
        // what mends to and fro there.
        var openings = new List<(int Stretch, TimeSpan From, TimeSpan To, int Settled)>();
        for (var p = 1; p < picture.Count; p++)
        {
            var (last, next) = (packets[picture[p - 1]], packets[picture[p]]);
            var restart = stretches[picture[p]] > stretches[picture[p - 1]];
            // A jump is over the limit from the picture before the last too: one damaged time leaves no jump behind it.
            if (!restart && (!(next.Time - last.Time > limit)
                || (p > 1 && stretches[picture[p - 2]] == stretches[picture[p]]
                    && !(next.Time - packets[picture[p - 2]].Time > limit))))
            {
                continue;
            }

            // Past a jump the sound of the recording ahead is earlier than this one's: halfway parts them.
            var from = restart ? TimeSpan.MinValue : last.Time + TimeSpan.FromTicks((next.Time - last.Time).Ticks / 2);
            var settled = p;
            while (settled + 1 < picture.Count && settled - p < SettledInto
                && stretches[picture[settled + 1]] == stretches[picture[p]] && packets[picture[settled + 1]].Time >= next.Time
                && !(packets[picture[settled + 1]].Time - packets[picture[settled]].Time > limit))
            {
                settled++;
            }

            openings.Add((stretches[picture[p]], from, next.Time, settled));
        }

        var before = 0; // how many picture packets are stored before the packet at hand
        for (var i = 0; i < packets.Count; i++)
        {
            var packet = packets[i];
            if (!packet.Sound)
            {
                before += before < picture.Count && picture[before] == i ? 1 : 0;
                continue;
            }

            TimeSpan? since = lasts.TryGetValue(packet.Track, out var prior) && prior.Stretch == stretches[i] ? prior.Time : null;

            lasts[packet.Track] = (packet.Time, stretches[i]);

            // Sound that leads the first picture past a restart or jump, however far from it in time, is held against a picture
            // a little on: where a recording opens, the pictures themselves are mended to and fro.
            int? matched = null;
            foreach (var opening in openings)
            {
                if (stretches[i] == opening.Stretch && packet.Time > opening.From && packet.Time < opening.To)
                {
                    matched = opening.Settled;
                }
            }

            matched ??= Beside(packet.Time, before, stretches[i]);

            if (matched is not { } ordinal)
            {
                continue;
            }

            var by = offsets[i] - offsets[picture[ordinal]];
            var open = runs.TryGetValue(packet.Track, out var run);
            if (open && (by - run.By).Duration() > InStep)
            {
                Close(run);
                runs.Remove(packet.Track);
                open = false;
            }

            if (by.Duration() <= InStep)
            {
                continue;
            }

            var length = packet.Duration > TimeSpan.Zero ? packet.Duration : SomeSound;
            runs[packet.Track] = open
                ? run with { Length = run.Length + length }
                : new SoundShift(packets[picture[ordinal]].Time, by, stretches[i], length, since);
        }

        foreach (var run in runs.Values)
        {
            Close(run);
        }

        return found;

        void Close(SoundShift run)
        {
            if (run.Length >= ShortestShift)
            {
                found.Add(run);
            }
        }

        // The picture packet of the sound's stretch and time stored nearest its place, by its number among the pictures; null
        // when none stored about there is near that time.
        int? Beside(TimeSpan time, int at, int stretch)
        {
            int? best = null;
            var apart = Nearby;
            for (var d = 0; d < Reach && apart > SameTime; d++)
            {
                Look(at - 1 - d);
                Look(at + d);
            }

            return best;

            void Look(int ordinal)
            {
                if (ordinal >= 0 && ordinal < picture.Count && stretches[picture[ordinal]] == stretch
                    && (packets[picture[ordinal]].Time - time).Duration() is var far && far < apart)
                {
                    (best, apart) = (ordinal, far);
                }
            }
        }
    }

    /// <summary>
    /// Where sound from past a restart, or past a picture's step over <paramref name="limit"/>, is mended to before the
    /// pictures ahead of that place have ended: a recording's sound that leads its picture is mended onto the end of the
    /// sound before it, and the muxer writes what comes early into a part of the earlier recording. Half a second of it or
    /// more: an ordinary join leaves less.
    /// </summary>
    public static IReadOnlyList<SoundLaid> Laid(
        IReadOnlyList<StoredPacket> packets, IReadOnlyList<TimeSpan> offsets, IReadOnlyList<int> pictures, TimeSpan limit)
    {
        var video = FirstPictureTrack(packets);
        var picture = new List<int>();
        for (var i = 0; i < packets.Count; i++)
        {
            if (!packets[i].Sound && packets[i].Track == video)
            {
                picture.Add(i);
            }
        }

        var stretches = Stretches(packets, pictures);
        var laid = new List<SoundLaid>();
        for (var k = 1; k < picture.Count && k < pictures.Count; k++)
        {
            var (last, next) = (packets[picture[k - 1]], packets[picture[k]]);
            var restart = pictures[k] > pictures[k - 1];
            if (!restart && next.Time - last.Time <= limit)
            {
                continue;
            }

            // ffmpeg hands on the last picture before such a place after what follows it in the file, so the offset of the
            // earlier pictures is one of a few before it, and the later sound is looked for from further back still.
            var was = offsets[picture[Math.Max(0, k - SettledBack)]];
            var end = last.Time + was + last.Duration;
            var between = last.Time + TimeSpan.FromTicks((next.Time - last.Time).Ticks / 2); // of a jump: past here is later
            var tracks = new Dictionary<int, (TimeSpan Length, TimeSpan First)>();
            for (var i = picture[Math.Max(0, k - LooksBack)]; i < packets.Count; i++)
            {
                var packet = packets[i];
                if (!packet.Sound)
                {
                    continue;
                }

                var at = packet.Time + offsets[i];
                if (at > end + PastTheEnd)
                {
                    break;
                }

                if (at < end && (restart ? stretches[i] == pictures[k] : stretches[i] == pictures[k - 1] && packet.Time > between))
                {
                    var lasts = packet.Duration > TimeSpan.Zero ? packet.Duration : SomeSound;
                    tracks[packet.Track] = tracks.TryGetValue(packet.Track, out var sum)
                        ? (sum.Length + lasts, at < sum.First ? at : sum.First)
                        : (lasts, at);
                }
            }

            laid.AddRange(tracks.Values.Where(t => t.Length >= ShortestLaid)
                .Select(t => new SoundLaid(t.First - was, pictures[k - 1], t.Length, last.Time)));
        }

        return laid;
    }

    /// <summary>How far into a stretch, in pictures, its leading sound's picture is taken from.</summary>
    private const int SettledInto = 30;

    /// <summary>How many pictures before a restart or jump one's offset is taken from: the last is handed on late.</summary>
    private const int SettledBack = 3;

    /// <summary>How many pictures before a restart or jump the later sound is looked for from.</summary>
    private const int LooksBack = 50;

    /// <summary>Less later sound than this ahead of the pictures' end is what any join leaves.</summary>
    private static readonly TimeSpan ShortestLaid = TimeSpan.FromSeconds(0.5);

    /// <summary>Sound mended this far past where the earlier pictures end is followed no further.</summary>
    private static readonly TimeSpan PastTheEnd = TimeSpan.FromSeconds(15);

    /// <summary>The first picture track's stream index, or -1 where there is no picture.</summary>
    public static int FirstPictureTrack(IReadOnlyList<StoredPacket> packets)
    {
        foreach (var packet in packets)
        {
            if (!packet.Sound)
            {
                return packet.Track;
            }
        }

        return -1;
    }
}
