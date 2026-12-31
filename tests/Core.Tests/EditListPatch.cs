using System.Buffers.Binary;
using System.Text;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// Patches the edit lists of an MP4 whose <c>moov</c> is last (ffmpeg's default), so no chunk offset moves. No muxer option writes
/// the shapes made here (T-348, T-394): a shortened end, sound that starts hidden, a delayed picture, several pieces.
/// </summary>
internal static class EditListPatch
{
    /// <summary>Writes <paramref name="source"/> to <paramref name="path"/> with its edit lists patched; returns the path.</summary>
    public static string Write(
        string path,
        string source,
        int? endMs = null,
        double? soundSkip = null,
        int? emptyVideoMs = null,
        int? soundEndMs = null,
        (double From, double Length)[]? pieces = null,
        int? startMs = null)
    {
        var bytes = File.ReadAllBytes(source).ToList();
        var moov = Children(bytes, 0, bytes.Count).Single(b => b.Type == "moov");
        foreach (var trak in Children(bytes, moov.Start, moov.End).Where(b => b.Type == "trak").Reverse().ToList())
        {
            var mdia = Child(bytes, trak, "mdia");
            var kind = Encoding.ASCII.GetString(bytes.GetRange(Child(bytes, mdia, "hdlr").Start + 8, 4).ToArray());
            var edts = Child(bytes, trak, "edts");
            var elst = Child(bytes, edts, "elst");
            var entry = elst.Start + 8;
            // The entry that plays the media, past an empty edit that only delays the track: the one an end is written into.
            var media = Read(bytes, entry + 4) == -1 ? entry + 12 : entry;
            if (endMs is { } end)
            {
                Put(bytes, media, end);
                Put(bytes, Child(bytes, trak, "tkhd").Start + 20, end);
            }

            if (soundEndMs is { } soundEnd && kind == "soun")
            {
                Put(bytes, media, soundEnd);
                Put(bytes, Child(bytes, trak, "tkhd").Start + 20, soundEnd);
            }

            // The front cut off by the edit list alone: the same bytes, shown from there on.
            if (startMs is { } cutOff)
            {
                var scale = Read(bytes, Child(bytes, mdia, "mdhd").Start + 12);
                Put(bytes, media, Read(bytes, media) - cutOff);
                Put(bytes, media + 4, Read(bytes, media + 4) + (int)((long)cutOff * scale / 1000));
                Put(bytes, Child(bytes, trak, "tkhd").Start + 20, Read(bytes, media));
            }

            if (pieces is not null)
            {
                var scale = Read(bytes, Child(bytes, mdia, "mdhd").Start + 12);
                var origin = Read(bytes, entry + 4);
                var table = new List<byte>();
                foreach (var (from, length) in pieces)
                {
                    var one = new byte[12];
                    BinaryPrimitives.WriteInt32BigEndian(one, (int)(length * 1000));
                    BinaryPrimitives.WriteInt32BigEndian(one.AsSpan(4), origin + (int)(from * scale));
                    BinaryPrimitives.WriteInt32BigEndian(one.AsSpan(8), 0x10000);
                    table.AddRange(one);
                }

                Put(bytes, elst.Start + 4, pieces.Length);
                bytes.RemoveRange(entry, 12);
                bytes.InsertRange(entry, table);
                foreach (var start in new[] { elst.Start, edts.Start, trak.Start, moov.Start })
                {
                    Put(bytes, start - 8, Read(bytes, start - 8) + table.Count - 12);
                }

                Put(bytes, Child(bytes, trak, "tkhd").Start + 20, (int)(pieces.Sum(p => p.Length) * 1000));
            }

            if (soundSkip is { } skip && kind == "soun")
            {
                var scale = Read(bytes, Child(bytes, mdia, "mdhd").Start + 12);
                Put(bytes, entry, Read(bytes, entry) - (int)(skip * 1000));
                Put(bytes, entry + 4, Read(bytes, entry + 4) + (int)(skip * scale));
            }

            if (emptyVideoMs is { } empty && kind == "vide")
            {
                Put(bytes, elst.Start + 4, 2);
                var added = new byte[12];
                BinaryPrimitives.WriteInt32BigEndian(added, empty);
                BinaryPrimitives.WriteInt32BigEndian(added.AsSpan(4), -1);
                BinaryPrimitives.WriteInt32BigEndian(added.AsSpan(8), 0x10000);
                bytes.InsertRange(entry, added);
                foreach (var start in new[] { elst.Start, edts.Start, trak.Start, moov.Start })
                {
                    Put(bytes, start - 8, Read(bytes, start - 8) + added.Length);
                }
            }
        }

        File.WriteAllBytes(path, bytes.ToArray());
        return path;
    }

    private static int Read(List<byte> b, int at) => BinaryPrimitives.ReadInt32BigEndian(b.GetRange(at, 4).ToArray());

    private static void Put(List<byte> b, int at, int value)
    {
        var four = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(four, value);
        for (var i = 0; i < 4; i++)
        {
            b[at + i] = four[i];
        }
    }

    private static (string Type, int Start, int End) Child(List<byte> b, (string Type, int Start, int End) box, string type) =>
        Children(b, box.Start, box.End).Single(c => c.Type == type);

    private static IEnumerable<(string Type, int Start, int End)> Children(List<byte> b, int from, int to)
    {
        var found = new List<(string, int, int)>();
        while (from + 8 <= to)
        {
            var size = Read(b, from);
            if (size < 8)
            {
                break; // the 64-bit mdat header of a large file; none here
            }

            found.Add((Encoding.ASCII.GetString(b.GetRange(from + 4, 4).ToArray()), from + 8, from + size));
            from += size;
        }

        return found;
    }
}
