namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-352: rewrites the order of the blocks inside each cluster of a Matroska file in place, so that sound is stored ahead of
/// the picture of the same time: each picture block is written after every sound block timed up to <c>leadMs</c> past it.
/// The picture's own order (decoding order) and every block's bytes are kept. With a lead of 0 it is the order MKVToolNix
/// writes; ffmpeg's muxer writes by decoding time instead, so its files do not show what a reader that stops on sound loses.
/// Only what the fixtures need: known sizes, and clusters that hold SimpleBlocks or BlockGroups after their timecode.
/// </summary>
internal static class MatroskaInterleave
{
    private const long SegmentId = 0x18538067;
    private const long ClusterId = 0x1F43B675;
    private const long SimpleBlockId = 0xA3;
    private const long BlockGroupId = 0xA0;
    private const long BlockId = 0xA1;
    private const long TimecodeId = 0xE7;
    private const long ReferenceBlockId = 0xFB;
    private const long CuesId = 0x1C53BB6B;
    private const long SeekHeadId = 0x114D9B74;

    private readonly record struct Element(long Id, int Start, int Data, int End);

    /// <summary>Reorder <paramref name="file"/> (track <paramref name="videoTrack"/> is the picture); returns how many clusters changed.</summary>
    public static int SoundAhead(byte[] file, int leadMs, int videoTrack = 1)
    {
        var segment = Elements(file, 0, file.Length).First(e => e.Id == SegmentId);
        var changed = 0;
        foreach (var cluster in Elements(file, segment.Data, segment.End).Where(e => e.Id == ClusterId).ToList())
        {
            var blocks = Elements(file, cluster.Data, cluster.End).SkipWhile(e => e.Id is not (SimpleBlockId or BlockGroupId)).ToList();
            if (blocks.Count == 0 || blocks.Any(e => e.Id is not (SimpleBlockId or BlockGroupId)))
            {
                continue;
            }

            var pictures = new List<(int Time, Element Block)>();
            var sounds = new List<(int Time, Element Block)>();
            foreach (var block in blocks)
            {
                var (track, time) = Header(file, block);
                (track == videoTrack ? pictures : sounds).Add((time, block));
            }

            var order = new List<Element>();
            var waiting = sounds.OrderBy(s => s.Time).ToList();
            var next = 0;
            foreach (var (time, block) in pictures)
            {
                while (next < waiting.Count && waiting[next].Time <= time + leadMs)
                {
                    order.Add(waiting[next++].Block);
                }

                order.Add(block);
            }

            order.AddRange(waiting.Skip(next).Select(s => s.Block));

            var bytes = order.SelectMany(e => file[e.Start..e.End]).ToArray();
            var from = blocks[0].Start;
            if (!bytes.AsSpan().SequenceEqual(file.AsSpan(from, bytes.Length)))
            {
                changed++;
                bytes.CopyTo(file, from);
            }
        }

        return changed;
    }

    /// <summary>
    /// The same file rebuilt with one cluster per picture keyframe and its sound stored <paramref name="leadMs"/> ahead, so
    /// that sound of a keyframe's first moments sits in the cluster BEFORE it, the one a seek to the keyframe never reads.
    /// The cues are written before the clusters; the seek head is dropped.
    /// </summary>
    public static byte[] ClusterPerKeyframe(byte[] file, int leadMs, int videoTrack = 1, int? onlyTrack = null)
    {
        var top = Elements(file, 0, file.Length).ToList();
        var segment = top.First(e => e.Id == SegmentId);
        var kept = new List<byte>();
        var blocks = new List<(int Time, long Track, bool Key, byte[] Raw, int TimeAt)>();
        foreach (var element in Elements(file, segment.Data, segment.End))
        {
            if (element.Id != ClusterId)
            {
                if (element.Id is not (CuesId or SeekHeadId))
                {
                    kept.AddRange(file[element.Start..element.End]);
                }

                continue;
            }

            var clusterTime = 0;
            foreach (var child in Elements(file, element.Data, element.End))
            {
                if (child.Id == TimecodeId)
                {
                    clusterTime = (int)Unsigned(file, child);
                }
                else if (child.Id is SimpleBlockId or BlockGroupId)
                {
                    var inner = child.Id == SimpleBlockId ? child : Elements(file, child.Data, child.End).First(e => e.Id == BlockId);
                    var (track, length) = Number(file, inner.Data, keepMarker: false);
                    var at = inner.Data + length;
                    var time = clusterTime + (short)((file[at] << 8) | file[at + 1]);
                    var key = child.Id == SimpleBlockId
                        ? (file[at + 2] & 0x80) != 0
                        : Elements(file, child.Data, child.End).All(e => e.Id != ReferenceBlockId);
                    blocks.Add((time, track, key, file[child.Start..child.End], at - child.Start));
                }
            }
        }

        // With onlyTrack, that sound track alone is stored ahead and the others keep their place (T-377).
        int Lead(long track) => onlyTrack is null || track == onlyTrack ? leadMs : 0;
        var sounds = blocks.Where(b => b.Track != videoTrack).OrderBy(b => b.Time - Lead(b.Track)).ToList();
        var order = new List<(int Time, long Track, bool Key, byte[] Raw, int TimeAt)>();
        var next = 0;
        foreach (var picture in blocks.Where(b => b.Track == videoTrack))
        {
            while (next < sounds.Count && sounds[next].Time - Lead(sounds[next].Track) <= picture.Time)
            {
                order.Add(sounds[next++]);
            }

            order.Add(picture);
        }

        order.AddRange(sounds.Skip(next));

        var groups = new List<List<(int Time, long Track, bool Key, byte[] Raw, int TimeAt)>> { new() };
        foreach (var block in order)
        {
            if (block.Track == videoTrack && block.Key && groups[^1].Any(b => b.Track == videoTrack))
            {
                groups.Add(new());
            }

            groups[^1].Add(block);
        }

        var clusters = new List<byte[]>();
        var cues = new List<(int Time, int Cluster)>();
        foreach (var group in groups)
        {
            var origin = Math.Max(0, group.Min(b => b.Time));
            var body = new List<byte>(Unsigned(TimecodeId, origin));
            foreach (var block in group)
            {
                var raw = (byte[])block.Raw.Clone();
                var relative = block.Time - origin;
                raw[block.TimeAt] = (byte)(relative >> 8);
                raw[block.TimeAt + 1] = (byte)relative;
                body.AddRange(raw);
                if (block.Track == videoTrack && block.Key)
                {
                    cues.Add((block.Time, clusters.Count));
                }
            }

            clusters.Add(Write(ClusterId, body.ToArray()));
        }

        byte[] Cues(IReadOnlyList<long> positions) => Write(CuesId, cues.SelectMany(c => Write(
            0xBB,
            Unsigned(0xB3, c.Time).Concat(Write(0xB7, Unsigned(0xF7, videoTrack).Concat(Unsigned(0xF1, positions[c.Cluster])).ToArray())).ToArray())).ToArray());

        var at0 = (long)kept.Count + Cues(new long[clusters.Count]).Length;
        var places = new List<long>();
        foreach (var cluster in clusters)
        {
            places.Add(at0);
            at0 += cluster.Length;
        }

        var payload = kept.Concat(Cues(places)).Concat(clusters.SelectMany(c => c)).ToArray();
        return file[top[0].Start..top[0].End].Concat(Write(SegmentId, payload)).ToArray();
    }

    private static byte[] Write(long id, byte[] payload)
    {
        var bytes = new List<byte>();
        for (var shift = 24; shift >= 0; shift -= 8)
        {
            if (bytes.Count > 0 || (byte)(id >> shift) != 0)
            {
                bytes.Add((byte)(id >> shift));
            }
        }

        var size = (1L << 56) + payload.LongLength; // an 8-byte size
        for (var shift = 56; shift >= 0; shift -= 8)
        {
            bytes.Add((byte)(size >> shift));
        }

        bytes.AddRange(payload);
        return bytes.ToArray();
    }

    private static byte[] Unsigned(long id, long value)
    {
        var payload = new byte[8];
        for (var i = 0; i < 8; i++)
        {
            payload[i] = (byte)(value >> (8 * (7 - i)));
        }

        return Write(id, payload);
    }

    private static long Unsigned(byte[] file, Element element)
    {
        long value = 0;
        for (var i = element.Data; i < element.End; i++)
        {
            value = (value << 8) | file[i];
        }

        return value;
    }

    private static (long Track, int Time) Header(byte[] file, Element block)
    {
        var at = block.Id == SimpleBlockId ? block.Data : Elements(file, block.Data, block.End).First(e => e.Id == BlockId).Data;
        var (track, length) = Number(file, at, keepMarker: false);
        return (track, (short)((file[at + length] << 8) | file[at + length + 1]));
    }

    private static IEnumerable<Element> Elements(byte[] file, int from, int to)
    {
        var at = from;
        while (at < to)
        {
            var (id, idLength) = Number(file, at, keepMarker: true);
            var (size, sizeLength) = Number(file, at + idLength, keepMarker: false);
            var data = at + idLength + sizeLength;
            var end = size == (1L << (7 * sizeLength)) - 1 ? to : checked((int)(data + size));
            yield return new Element(id, at, data, end);
            at = end;
        }
    }

    /// <summary>An EBML number: the leading zero bits of the first byte say how many bytes follow it.</summary>
    private static (long Value, int Length) Number(byte[] file, int at, bool keepMarker)
    {
        var first = file[at];
        var length = 1;
        var mask = 0x80;
        while (length < 8 && (first & mask) == 0)
        {
            mask >>= 1;
            length++;
        }

        long value = keepMarker ? first : first & (mask - 1);
        for (var i = 1; i < length; i++)
        {
            value = (value << 8) | file[at + i];
        }

        return (value, length);
    }
}
