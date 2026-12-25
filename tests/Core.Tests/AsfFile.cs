using System.Buffers.Binary;
using System.Text;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-337: edits the bytes of an ASF file (<c>.wmv</c>) ffmpeg wrote into the shapes it cannot write itself: its simple index (one entry per
/// second, of the packet a seek to that second starts from) removed or wrong, a cover picture in its header, and its sound stored ahead of
/// its picture, as Windows' own encoder does.
/// </summary>
internal static class AsfFile
{
    // ASF_Simple_Index_Object, 33000890-E5B1-11CF-89F4-00A0C90349CB as it is stored.
    private static readonly byte[] Id =
        { 0x90, 0x08, 0x00, 0x33, 0xB1, 0xE5, 0xCF, 0x11, 0x89, 0xF4, 0x00, 0xA0, 0xC9, 0x03, 0x49, 0xCB };

    private const int CountOffset = 52;   // object id 16, size 8, file id 16, interval 8, largest packet count 4
    private const int EntriesOffset = 56;
    private const int EntrySize = 6;      // packet number 4, packet count 2

    /// <summary>The file without its index, as a recording that was interrupted leaves it.</summary>
    public static byte[] Remove(byte[] file) => file[..Find(file)];

    /// <summary>Make each entry name the packet of the one <paramref name="entries"/> later, so a seek lands that many seconds late.</summary>
    public static int PointLater(byte[] file, int entries)
    {
        var at = Find(file);
        var count = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(at + CountOffset));
        var table = file.AsSpan(at + EntriesOffset, count * EntrySize);
        var before = table.ToArray();
        for (var i = 0; i < count; i++)
        {
            before.AsSpan(Math.Min(count - 1, i + entries) * EntrySize, EntrySize).CopyTo(table[(i * EntrySize)..]);
        }

        return count;
    }

    /// <summary>
    /// The file with <paramref name="jpeg"/> as its cover, a <c>WM/Picture</c> in an Extended Content Description object at the header's end, or,
    /// with <paramref name="first"/>, ahead of every other object, so the cover is stream 0 and the video comes after it (T-343).
    /// </summary>
    public static byte[] WithCover(byte[] file, byte[] jpeg, bool first = false)
    {
        static byte[] Text(string s) => Encoding.Unicode.GetBytes(s + "\0");
        static byte[] Bytes(Action<BinaryWriter> write)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream))
            {
                write(writer);
            }

            return stream.ToArray();
        }

        var picture = Bytes(w =>
        {
            w.Write((byte)3); // the front cover
            w.Write(jpeg.Length);
            w.Write(Text("image/jpeg"));
            w.Write(Text("cover"));
            w.Write(jpeg);
        });
        var name = Text("WM/Picture");
        var descriptors = Bytes(w =>
        {
            w.Write((ushort)1); // one descriptor
            w.Write((ushort)name.Length);
            w.Write(name);
            w.Write((ushort)1); // a byte array
            w.Write((ushort)picture.Length);
            w.Write(picture);
        });
        var added = Bytes(w =>
        {
            w.Write(new Guid("D2D0A440-E307-11D2-97F0-00A0C95EA850").ToByteArray());
            w.Write(24L + descriptors.Length);
            w.Write(descriptors);
        });

        // The header object: id 16, size 8, number of objects 4.
        var headerSize = (int)BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(16));
        var at = first ? 30 : headerSize; // the header object's own fields come before its first object
        var result = file[..at].Concat(added).Concat(file[at..]).ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(result.AsSpan(16), headerSize + added.Length);
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(24), BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(24)) + 1);
        return result;
    }

    /// <summary>The first bytes of an ASF file that says its preroll is <paramref name="milliseconds"/>, after an object to step over.</summary>
    public static byte[] Header(ulong milliseconds, ulong otherObjectSize = 30)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(new Guid("75B22630-668E-11CF-A6D9-00AA0062CE6C").ToByteArray());
            writer.Write(30UL + otherObjectSize + 104);
            writer.Write(2);
            writer.Write((ushort)0x0201);
            writer.Write(Guid.Empty.ToByteArray());
            writer.Write(otherObjectSize);
            writer.Write(new byte[otherObjectSize < 24 ? 0 : (int)Math.Min(otherObjectSize - 24, 1000)]);
            writer.Write(new Guid("8CABDCA1-A947-11CF-8EE4-00C00C205365").ToByteArray());
            writer.Write(104UL);
            writer.Write(new byte[56]);
            writer.Write(milliseconds);
            writer.Write(new byte[16]);
        }

        return stream.ToArray();
    }

    /// <summary>A copy of <paramref name="header"/> that says it is <paramref name="size"/> bytes long.</summary>
    public static byte[] WithHeaderSize(byte[] header, long size)
    {
        var copy = header.ToArray();
        BinaryPrimitives.WriteInt64LittleEndian(copy.AsSpan(16), size);
        return copy;
    }

    /// <summary>
    /// Make the sound of stream <paramref name="number"/> (ASF counts from 1) play <paramref name="milliseconds"/> later without moving its
    /// bytes, so that it is stored that much ahead of the picture. Returns how many payload times were moved. For the packets ffmpeg writes.
    /// </summary>
    public static int DelaySound(byte[] file, int number, uint milliseconds)
    {
        var properties = file.AsSpan().IndexOf(new Guid("8CABDCA1-A947-11CF-8EE4-00C00C205365").ToByteArray());
        var packetSize = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(properties + 92));
        var data = file.AsSpan().IndexOf(new Guid("75B22636-668E-11CF-A6D9-00AA0062CE6C").ToByteArray());
        var packets = BinaryPrimitives.ReadInt64LittleEndian(file.AsSpan(data + 40));
        var moved = 0;
        for (var i = 0; i < packets; i++)
        {
            var start = data + 50 + (i * packetSize);
            var at = start;
            if ((file[at] & 0x80) != 0)
            {
                at += 1 + (file[at] & 0x0F); // error correction data
            }

            // The payload parsing information: two flag bytes, then three lengths of 0, 1, 2 or 4 bytes, the send time and the duration.
            int lengths = file[at], property = file[at + 1];
            at += 2;
            var length = Field(file, ref at, lengths >> 5);
            Field(file, ref at, lengths >> 1);
            var padding = Field(file, ref at, lengths >> 3);
            at += 6;
            var end = start + (length > 0 ? length : packetSize) - padding;
            var several = (lengths & 1) != 0;
            var (count, lengthKind) = several ? (file[at] & 0x3F, file[at++] >> 6) : (1, 0);
            for (; count > 0; count--)
            {
                var stream = file[at++] & 0x7F;
                Field(file, ref at, property >> 4);
                Field(file, ref at, property >> 2);
                var replicated = Field(file, ref at, property);
                if (stream == number && replicated >= 8)
                {
                    var time = file.AsSpan(at + 4); // the object's size, then its time
                    BinaryPrimitives.WriteUInt32LittleEndian(time, BinaryPrimitives.ReadUInt32LittleEndian(time) + milliseconds);
                    moved++;
                }

                at += replicated;
                var size = several ? Field(file, ref at, lengthKind) : end - at;
                at += size;
            }
        }

        return moved;
    }

    /// <summary>A length whose size is in the low two bits of <paramref name="kind"/>: none, 1, 2 or 4 bytes.</summary>
    private static int Field(byte[] file, ref int at, int kind)
    {
        var from = file.AsSpan(at);
        switch (kind & 3)
        {
            case 0:
                return 0;
            case 1:
                at += 1;
                return from[0];
            case 2:
                at += 2;
                return BinaryPrimitives.ReadUInt16LittleEndian(from);
            default:
                at += 4;
                return BinaryPrimitives.ReadInt32LittleEndian(from);
        }
    }

    private static int Find(byte[] file)
    {
        var at = file.AsSpan().LastIndexOf(Id);
        return at >= 0 ? at : throw new InvalidOperationException("the file has no simple index");
    }
}
