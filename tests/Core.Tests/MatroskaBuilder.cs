using System.Buffers.Binary;
using System.Text;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-369: builds a small Matroska file in memory for the Cues reader's binary-free tests: an EBML header and one segment holding a
/// SeekHead, Info, Tracks, a Cluster of filler and the Cues. Every part can be changed or left out.
/// </summary>
internal sealed class MatroskaBuilder
{
    public const uint Ebml = 0x1A45DFA3, Segment = 0x18538067, SeekHead = 0x114D9B74, Seek = 0x4DBB, SeekIdElement = 0x53AB,
        SeekPosition = 0x53AC, Info = 0x1549A966, Tracks = 0x1654AE6B, TrackEntry = 0xAE, Cluster = 0x1F43B675, Cues = 0x1C53BB6B,
        CuePoint = 0xBB, CueTime = 0xB3, CueTrackPositions = 0xB7, CueTrack = 0xF7, CueClusterPosition = 0xF1, Void = 0xEC;

    public string DocType { get; set; } = "matroska";

    public ulong MaxSizeLength { get; set; } = 8;

    public string? MuxingApp { get; set; } = "Lavf61.7.100";

    /// <summary>The segment's time scale in nanoseconds; null leaves the element out (ffmpeg's default is 1 ms).</summary>
    public ulong? TimestampScale { get; set; } = 1_000_000;

    /// <summary>The track entries, each its own elements; the default is one H.264 video track, number 1.</summary>
    public List<byte[]> TrackEntries { get; set; } = new() { Video(1, "V_MPEG4/ISO/AVC") };

    /// <summary>The cue points: time in scale units, track, and whether the cluster position is the cluster's or the one given.</summary>
    public List<(ulong Time, ulong Track, ulong? Position)> CuePoints { get; set; } = new() { (0, 1, null), (1000, 1, null), (2000, 1, null) };

    /// <summary>Elements put into the Cues as they are, after the cue points.</summary>
    public List<byte[]> ExtraCues { get; set; } = new();

    public bool WithSeekHead { get; set; } = true;

    /// <summary>The SeekHead names a second SeekHead, after the cluster, which names the Cues.</summary>
    public bool NestedSeekHead { get; set; }

    public bool CuesBeforeTheCluster { get; set; }

    public bool WithCues { get; set; } = true;

    public int ClusterBytes { get; set; } = 64;

    /// <summary>The Cluster's size written as unknown (all ones).</summary>
    public bool UnknownSegmentSize { get; set; }

    /// <summary>Bytes after the segment.</summary>
    public int TrailingBytes { get; set; }

    /// <summary>Added to the segment's written size, past what is there.</summary>
    public int SegmentSizeExcess { get; set; }

    /// <summary>Elements put before the Info element, as they are.</summary>
    public List<byte[]> ExtraTopLevel { get; set; } = new();

    public static byte[] El(uint id, params byte[][] children)
    {
        var body = Concat(children);
        return Concat(Id(id), Size((ulong)body.Length), body);
    }

    public static byte[] U(uint id, ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        var first = 0;
        while (first < 7 && bytes[first] == 0)
        {
            first++;
        }

        return El(id, bytes[first..]);
    }

    public static byte[] S(uint id, string value) => El(id, Encoding.UTF8.GetBytes(value));

    public static byte[] F(uint id, double value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(bytes, value);
        return El(id, bytes);
    }

    /// <summary>A video track; an H.264 one carries the header a writer stores, with four reference pictures.</summary>
    public static byte[] Video(ulong number, string codec, params byte[][] extra) =>
        Track(number, 1, codec, codec == "V_MPEG4/ISO/AVC" ? extra.Prepend(Private(AvcC(4))).ToArray() : extra);

    public static byte[] Private(byte[] record) => El(0x63A2, record);

    /// <summary>
    /// A baseline <c>avcC</c> record with one sequence parameter set for each of <paramref name="references"/>, keeping that many
    /// reference pictures (0-6): ids and frame numbering zero, picture order count type 2, then <c>max_num_ref_frames</c> as
    /// Exp-Golomb bits.
    /// </summary>
    public static byte[] AvcC(params int[] references)
    {
        var record = new List<byte> { 1, 0x42, 0, 0x1E, 0xFF, (byte)(0xE0 | references.Length) };
        foreach (var count in references)
        {
            var code = Convert.ToString(count + 1, 2);
            var bits = "11" + "011" + new string('0', code.Length - 1) + code;
            bits = bits.PadRight(16, '0');
            record.AddRange([0, 6, 0x67, 0x42, 0, 0x1E, Convert.ToByte(bits[..8], 2), Convert.ToByte(bits[8..16], 2)]);
        }

        return record.ToArray();
    }

    public static byte[] Audio(ulong number) => Track(number, 2, "A_AAC");

    public static byte[] Track(ulong number, ulong type, string? codec, params byte[][] extra)
    {
        var children = new List<byte[]> { U(0xD7, number), U(0x83, type) };
        if (codec is not null)
        {
            children.Add(S(0x86, codec));
        }

        children.AddRange(extra);
        return El(TrackEntry, children.ToArray());
    }

    public byte[] Build()
    {
        var header = El(Ebml, U(0x42F7, 1), U(0x42F2, 4), U(0x42F3, MaxSizeLength), S(0x4282, DocType));

        var infoChildren = new List<byte[]>();
        if (TimestampScale is { } scale)
        {
            infoChildren.Add(U(0x2AD7B1, scale));
        }

        if (MuxingApp is not null)
        {
            infoChildren.Add(S(0x4D80, MuxingApp));
        }

        var info = El(Info, infoChildren.ToArray());
        var tracks = El(Tracks, TrackEntries.ToArray());
        var cluster = El(Cluster, new byte[ClusterBytes]);
        var extra = Concat(ExtraTopLevel.ToArray());

        // The seek positions are fixed-width, so the head's length does not depend on them.
        byte[] Head(params (uint Id, long Position)[] seeks) =>
            El(SeekHead, seeks.Select(s => El(Seek, El(SeekIdElement, Id(s.Id)), El(SeekPosition, Fixed((ulong)s.Position)))).ToArray());

        var headLength = !WithSeekHead ? 0
            : NestedSeekHead ? Head((Info, 0), (Tracks, 0), (SeekHead, 0)).Length
            : WithCues ? Head((Info, 0), (Tracks, 0), (Cues, 0)).Length
            : Head((Info, 0), (Tracks, 0)).Length;

        long infoAt = headLength + extra.Length;
        var tracksAt = infoAt + info.Length;
        var afterTracks = tracksAt + tracks.Length;

        byte[] CuesElement(long clusterAt)
        {
            var points = CuePoints.Select(p => El(
                CuePoint,
                U(CueTime, p.Time),
                El(CueTrackPositions, U(CueTrack, p.Track), El(CueClusterPosition, Fixed(p.Position ?? (ulong)clusterAt)))));
            return El(Cues, points.Concat(ExtraCues).ToArray());
        }

        var cuesLength = WithCues ? CuesElement(0).Length : 0;
        var cuesFirst = CuesBeforeTheCluster ? cuesLength : 0;
        var clusterStart = afterTracks + cuesFirst;
        var cues = WithCues ? CuesElement(clusterStart) : Array.Empty<byte>();
        var cuesAt = CuesBeforeTheCluster ? afterTracks : clusterStart + cluster.Length;
        var secondHeadAt = clusterStart + cluster.Length + (CuesBeforeTheCluster ? 0 : cues.Length);
        var second = NestedSeekHead ? Head((Cues, cuesAt)) : Array.Empty<byte>();

        var head = !WithSeekHead ? Array.Empty<byte>()
            : NestedSeekHead ? Head((Info, infoAt), (Tracks, tracksAt), (SeekHead, secondHeadAt))
            : WithCues ? Head((Info, infoAt), (Tracks, tracksAt), (Cues, cuesAt))
            : Head((Info, infoAt), (Tracks, tracksAt));

        var body = CuesBeforeTheCluster
            ? Concat(head, extra, info, tracks, cues, cluster, second)
            : Concat(head, extra, info, tracks, cluster, cues, second);

        var size = UnknownSegmentSize ? new byte[] { 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF } : Size((ulong)(body.Length + SegmentSizeExcess));
        return Concat(header, Id(Segment), size, body, new byte[TrailingBytes]);
    }

    private static byte[] Id(uint id)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, id);
        var first = 0;
        while (bytes[first] == 0)
        {
            first++;
        }

        return bytes[first..];
    }

    // A size in eight bytes, as ffmpeg writes a segment's.
    private static byte[] Size(ulong size)
    {
        var bytes = Fixed(size);
        bytes[0] = 0x01;
        return bytes;
    }

    private static byte[] Fixed(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Concat(params byte[][] parts)
    {
        var whole = new byte[parts.Sum(p => p.Length)];
        var at = 0;
        foreach (var part in parts)
        {
            part.CopyTo(whole, at);
            at += part.Length;
        }

        return whole;
    }
}
