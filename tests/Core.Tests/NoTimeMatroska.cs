using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using VideoSplitJoiner.Core.Ffmpeg;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-371: writes an XVID AVI's video as a Matroska track in AVI-compatibility mode (<c>V_MS/VFW/FOURCC</c>, the AVI's
/// BITMAPINFOHEADER as CodecPrivate), its packets in stored order at order / fps, as old tools did. ffmpeg reads such a track's
/// times as decoding times, so with B-frames some packets have no presentation time.
/// </summary>
internal static class NoTimeMatroska
{
    public static async Task WriteAsync(string avi, string mkv, int fps, int width, int height)
    {
        var json = await new FfprobeRunner(new FfmpegBinaryLocator(
                ffmpegOverride: FfmpegTestBinaries.FfmpegRequired, ffprobeOverride: FfmpegTestBinaries.FfprobeRequired))
            .RunJsonAsync(FfmpegArgs.ForFfprobe()
                .Raw("-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pos,size,flags", "-print_format", "json")
                .Input(avi));
        using var doc = JsonDocument.Parse(json);
        var file = await File.ReadAllBytesAsync(avi);

        var header = new byte[40];
        BinaryPrimitives.WriteInt32LittleEndian(header, 40);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), height);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(12), 1);
        BinaryPrimitives.WriteInt16LittleEndian(header.AsSpan(14), 24);
        Encoding.ASCII.GetBytes("XVID").CopyTo(header, 16);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(20), width * height * 3);

        var clusters = new List<byte>();
        var cluster = new List<byte>();
        var order = 0;
        var origin = 0;
        foreach (var packet in doc.RootElement.GetProperty("packets").EnumerateArray())
        {
            // An AVI's pos is its chunk's: the data follows the 8-byte chunk header.
            var at = int.Parse(packet.GetProperty("pos").GetString()!, CultureInfo.InvariantCulture) + 8;
            var size = int.Parse(packet.GetProperty("size").GetString()!, CultureInfo.InvariantCulture);
            var key = packet.GetProperty("flags").GetString()!.Contains('K');
            var time = (int)Math.Round(order++ * 1000.0 / fps);
            if (key && cluster.Count > 0)
            {
                clusters.AddRange(Element(0x1F43B675, cluster.ToArray()));
                cluster.Clear();
            }

            if (cluster.Count == 0)
            {
                origin = time;
                cluster.AddRange(Unsigned(0xE7, time));
            }

            var block = new byte[4 + size];
            block[0] = 0x81;
            BinaryPrimitives.WriteInt16BigEndian(block.AsSpan(1), (short)(time - origin));
            block[3] = key ? (byte)0x80 : (byte)0;
            Array.Copy(file, at, block, 4, size);
            cluster.AddRange(Element(0xA3, block));
        }

        clusters.AddRange(Element(0x1F43B675, cluster.ToArray()));

        var ebml = Element(0x1A45DFA3, Bytes(
            Unsigned(0x4286, 1), Unsigned(0x42F7, 1), Unsigned(0x42F2, 4), Unsigned(0x42F3, 8),
            Element(0x4282, Encoding.ASCII.GetBytes("matroska")), Unsigned(0x4287, 4), Unsigned(0x4285, 2)));
        var length = new byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(length, order * 1000.0 / fps);
        var info = Element(0x1549A966, Bytes(Unsigned(0x2AD7B1, 1_000_000), Element(0x4489, length)));
        var tracks = Element(0x1654AE6B, Element(0xAE, Bytes(
            Unsigned(0xD7, 1), Unsigned(0x73C5, 1), Unsigned(0x83, 1),
            Element(0x86, Encoding.ASCII.GetBytes("V_MS/VFW/FOURCC")), Element(0x63A2, header),
            Element(0xE0, Bytes(Unsigned(0xB0, width), Unsigned(0xBA, height))))));
        var segment = Element(0x18538067, Bytes(info, tracks, clusters.ToArray()));
        await File.WriteAllBytesAsync(mkv, Bytes(ebml, segment));
    }

    private static byte[] Bytes(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static byte[] Unsigned(long id, long value)
    {
        var data = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(data, value);
        var skip = 0;
        while (skip < 7 && data[skip] == 0)
        {
            skip++;
        }

        return Element(id, data[skip..]);
    }

    private static byte[] Element(long id, byte[] data)
    {
        var bytes = new List<byte>();
        for (var shift = 24; shift >= 0; shift -= 8)
        {
            if ((id >> shift) != 0)
            {
                bytes.Add((byte)(id >> shift));
            }
        }

        // An 8-byte size, so no length needs choosing.
        var size = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(size, data.Length);
        size[0] = 0x01;
        bytes.AddRange(size);
        bytes.AddRange(data);
        return bytes.ToArray();
    }
}
