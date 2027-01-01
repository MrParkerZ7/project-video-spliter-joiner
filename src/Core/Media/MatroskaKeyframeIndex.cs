using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// A reader of the video keyframes of a Matroska or WebM file from its own index, the <c>Cues</c>, so a large file is ready to cut
/// without reading its media data (T-369). It reads the EBML header, the segment's top-level element headers up to the first
/// <c>Cluster</c>, and the <c>SeekHead</c>, <c>Info</c>, <c>Tracks</c> and <c>Cues</c> elements; it never reads inside a cluster.
///
/// <para><b>It is a proof, not a guess</b>, like <see cref="IsoBmffKeyframeIndex"/>: anything it was not checked against is a
/// <i>decline</i> (null) and the caller runs the whole-file packet scan. Nothing in the format makes the <c>Cues</c> name every
/// keyframe, and the two ffprobe windows that check the list see only its ends, so the reader takes the list only from a writer
/// measured to index what it marks as a keyframe: ffmpeg's muxer and mkvmerge (<see cref="MeasuredWriters"/>). ffmpeg's H.264
/// parser can call more pictures keyframes than the writer marked, so H.264 that keeps one reference picture is declined too.
/// What it takes, and why, is in SPEC-004 (I72) and ADR 0025.</para>
///
/// <para><b>What it computes.</b> For the FIRST video track (ffprobe's <c>V:0</c>: an attachment's cover comes after the tracks),
/// each of its cue times, in units of the segment's <c>TimestampScale</c>, printed as ffprobe prints a packet time (a double, six
/// decimals) and parsed by the same function as the packet scan's.</para>
/// </summary>
internal static class MatroskaKeyframeIndex
{
    /// <summary>A <c>Cues</c> element bigger than this declines (it is read whole, into memory).</summary>
    internal const long MaxCuesBytes = 64L * 1024 * 1024;

    /// <summary>A <c>Tracks</c> element bigger than this declines (a track's codec data is inside it).</summary>
    internal const long MaxTracksBytes = 16L * 1024 * 1024;

    /// <summary>The EBML header, a <c>SeekHead</c> and the <c>Info</c> element are each small; a bigger one declines.</summary>
    internal const long MaxSmallElementBytes = 1024 * 1024;

    /// <summary>
    /// The most top-level elements walked before the first cluster. An ordinary file has three to eight there; each is a seek and a
    /// small read.
    /// </summary>
    internal const int MaxTopLevelElements = 256;

    /// <summary>The most <c>SeekHead</c> elements followed (a writer that ran out of room keeps a second one).</summary>
    internal const int MaxSeekHeads = 4;

    /// <summary>
    /// How the <c>MuxingApp</c> of a measured writer starts: ffmpeg's muxer (<c>Lavf61.7.100</c>, <c>Lavf</c> with
    /// <c>-flags +bitexact</c>) and mkvmerge (<c>libebml v1.4.5 + libmatroska v1.7.1</c>).
    /// </summary>
    internal static readonly string[] MeasuredWriters = ["Lavf", "libebml"];

    // The most characters of a writer's name put into a reason.
    private const int MaxWriterShown = 40;

    // An element header: an id of at most 4 bytes and a size of at most 8.
    private const int MaxHeaderBytes = 12;

    private const uint EbmlId = 0x1A45DFA3;
    private const uint DocTypeId = 0x4282;
    private const uint EbmlReadVersionId = 0x42F7;
    private const uint MaxIdLengthId = 0x42F2;
    private const uint MaxSizeLengthId = 0x42F3;
    private const uint SegmentId = 0x18538067;
    private const uint SeekHeadId = 0x114D9B74;
    private const uint SeekId = 0x4DBB;
    private const uint SeekTargetId = 0x53AB;
    private const uint SeekPositionId = 0x53AC;
    private const uint InfoId = 0x1549A966;
    private const uint TimestampScaleId = 0x2AD7B1;
    private const uint MuxingAppId = 0x4D80;
    private const uint TracksId = 0x1654AE6B;
    private const uint TrackEntryId = 0xAE;
    private const uint TrackNumberId = 0xD7;
    private const uint TrackTypeId = 0x83;
    private const uint CodecIdId = 0x86;
    private const uint CodecPrivateId = 0x63A2;
    private const uint CodecDelayId = 0x56AA;
    private const uint TrackTimestampScaleId = 0x23314F;
    private const uint ContentEncodingsId = 0x6D80;
    private const uint ContentEncodingId = 0x6240;
    private const uint ContentEncodingTypeId = 0x5033;
    private const uint ContentEncryptionId = 0x5035;
    private const uint ClusterId = 0x1F43B675;
    private const uint CuesId = 0x1C53BB6B;
    private const uint CuePointId = 0xBB;
    private const uint CueTimeId = 0xB3;
    private const uint CueTrackPositionsId = 0xB7;
    private const uint CueTrackId = 0xF7;
    private const uint CueClusterPositionId = 0xF1;
    private const uint VoidId = 0xEC;
    private const uint Crc32Id = 0xBF;

    private const ulong VideoTrackType = 1;
    private const ulong EncryptionEncodingType = 1;

    private const long NanosecondsPerSecond = 1_000_000_000;
    private const ulong DefaultTimestampScale = 1_000_000;

    private const string Avc = "V_MPEG4/ISO/AVC";
    private const string Av1 = "V_AV1";

    // The codecs the reader was checked against, by their Matroska codec ids: H.264, HEVC, AV1 and VP9.
    private static readonly string[] SupportedCodecs = [Avc, "V_MPEGH/ISO/HEVC", Av1, "V_VP9"];

    /// <summary>Whether the stream starts with an EBML header, as a Matroska or WebM file does whatever its name. Rewinds it.</summary>
    internal static bool Starts(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek)
        {
            return false;
        }

        Span<byte> magic = stackalloc byte[4];
        stream.Position = 0;
        var read = stream.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false);
        stream.Position = 0;
        return read == magic.Length && BinaryPrimitives.ReadUInt32BigEndian(magic) == EbmlId;
    }

    /// <summary>
    /// Read the keyframes of the file <paramref name="open"/> opens, or null when it cannot prove them (see the type's summary).
    /// <paramref name="open"/> is called once; the stream is disposed here. A cancellation of <paramref name="ct"/> throws
    /// <see cref="OperationCanceledException"/> (it is not a decline).
    /// </summary>
    /// <param name="open">Opens the file read-only.</param>
    /// <param name="declineReason">Why the reader declined, or null when it returned a list. It never names the file.</param>
    /// <param name="ct">Cancellation, checked between elements.</param>
    internal static SampleTableKeyframes? TryRead(Func<Stream> open, out string? declineReason, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(open);
        declineReason = null;
        long bytesRead = 0;
        try
        {
            using var stream = open();
            var (keyframes, codec) = ReadKeyframes(stream, ref bytesRead, ct);
            return new SampleTableKeyframes(keyframes, bytesRead, JudgeLastInSequence: codec == Av1, FromCues: true);
        }
        catch (DeclineException ex)
        {
            declineReason = ex.Message;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or ObjectDisposedException or OutOfMemoryException or OverflowException
                                       or ArgumentException or InvalidDataException or IndexOutOfRangeException)
        {
            // As in the sample-table reader: the kind of the error only, since .NET puts the file's path into its messages (T-367).
            declineReason = ex.GetType().Name;
            return null;
        }
    }

    // ---- The file: the EBML header, the segment and its top-level elements -----------------------------------------------

    private static (IReadOnlyList<TimeSpan> Keyframes, string Codec) ReadKeyframes(Stream stream, ref long bytesRead, CancellationToken ct)
    {
        if (!stream.CanSeek)
        {
            throw new DeclineException("stream is not seekable");
        }

        var length = stream.Length;
        var header = ReadElement(stream, 0, length, ref bytesRead);
        if (header.Id != EbmlId)
        {
            throw new DeclineException("no EBML header first (not a Matroska file)");
        }

        CheckEbmlHeader(ReadBody(stream, header, length, MaxSmallElementBytes, "EBML header", ref bytesRead));

        var segment = ReadElement(stream, header.End, length, ref bytesRead);
        if (segment.Id != SegmentId)
        {
            throw new DeclineException("no segment after the EBML header");
        }

        if (segment.Size < 0)
        {
            throw new DeclineException("a segment of unknown size (a live or unfinished recording)");
        }

        if (segment.Size > length - segment.Data)
        {
            throw new DeclineException("the segment runs past the end of the file (truncated)");
        }

        // Bytes after the segment can be another one joined on, whose keyframes this index does not name.
        if (segment.End < length)
        {
            throw new DeclineException("bytes after the segment");
        }

        var found = FindElements(stream, segment, ref bytesRead, ct);
        var scale = ReadInfo(Load(stream, segment, found, InfoId, MaxSmallElementBytes, "Info", ref bytesRead));
        var (track, codec) = ReadFirstVideoTrack(Load(stream, segment, found, TracksId, MaxTracksBytes, "Tracks", ref bytesRead));
        var cues = Load(stream, segment, found, CuesId, MaxCuesBytes, "Cues", ref bytesRead);
        return (ReadCues(cues, track, segment.Size, scale, ct), codec);
    }

    private static void CheckEbmlHeader(byte[] header)
    {
        string? docType = null;
        foreach (var (id, start, end) in Children(header, 0, header.Length))
        {
            if (id == DocTypeId)
            {
                docType = Text(header, start, end);
            }
            else if ((id == EbmlReadVersionId && Number(header, start, end) > 1)
                     || (id == MaxIdLengthId && Number(header, start, end) > 4)
                     || (id == MaxSizeLengthId && Number(header, start, end) > 8))
            {
                throw new DeclineException("an EBML version or length the reader does not read");
            }
        }

        if (docType is not ("matroska" or "webm"))
        {
            throw new DeclineException("the EBML document is not matroska or webm");
        }
    }

    /// <summary>
    /// Where the <c>Info</c>, <c>Tracks</c> and <c>Cues</c> elements start in the file: from a walk of the top-level elements up to
    /// the first cluster, and from the <c>SeekHead</c> found there (an index written after the media is named only by it).
    /// </summary>
    private static Dictionary<uint, long> FindElements(Stream stream, Element segment, ref long bytesRead, CancellationToken ct)
    {
        var found = new Dictionary<uint, long>();
        var seekHeads = new Queue<long>();
        var position = segment.Data;
        var count = 0;
        while (position < segment.End)
        {
            ct.ThrowIfCancellationRequested();
            if (++count > MaxTopLevelElements)
            {
                throw new DeclineException("more than " + MaxTopLevelElements + " top-level elements before the first cluster");
            }

            var element = ReadElement(stream, position, segment.End, ref bytesRead);
            if (element.Id == ClusterId)
            {
                break;
            }

            Fits(element, segment.End);
            if (element.Id == SeekHeadId)
            {
                seekHeads.Enqueue(position);
            }
            else if (element.Id is InfoId or TracksId or CuesId)
            {
                Remember(found, element.Id, position);
            }

            position = element.End;
        }

        var followed = new HashSet<long>();
        while (seekHeads.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var at = seekHeads.Dequeue();
            if (!followed.Add(at))
            {
                continue;
            }

            if (followed.Count > MaxSeekHeads)
            {
                throw new DeclineException("more than " + MaxSeekHeads + " seek heads");
            }

            var head = ReadElement(stream, at, segment.End, ref bytesRead);
            if (head.Id != SeekHeadId)
            {
                throw new DeclineException("a seek head entry that does not point at a seek head");
            }

            var body = ReadBody(stream, head, segment.End, MaxSmallElementBytes, "SeekHead", ref bytesRead);
            foreach (var (id, relative) in ReadSeeks(body))
            {
                if (relative >= (ulong)segment.Size)
                {
                    throw new DeclineException("the seek head points outside the file");
                }

                var target = segment.Data + (long)relative;
                if (id == SeekHeadId)
                {
                    seekHeads.Enqueue(target);
                }
                else if (id is InfoId or TracksId or CuesId)
                {
                    Remember(found, id, target);
                }
            }
        }

        return found;
    }

    private static void Remember(Dictionary<uint, long> found, uint id, long position)
    {
        if (found.TryGetValue(id, out var known) && known != position)
        {
            throw new DeclineException("two Info, Tracks or Cues elements");
        }

        found[id] = position;
    }

    private static List<(uint Id, ulong Position)> ReadSeeks(byte[] seekHead)
    {
        var seeks = new List<(uint, ulong)>();
        foreach (var (id, start, end) in Children(seekHead, 0, seekHead.Length))
        {
            if (id != SeekId)
            {
                continue;
            }

            ulong? target = null;
            ulong? position = null;
            foreach (var (child, from, to) in Children(seekHead, start, end))
            {
                if (child == SeekTargetId)
                {
                    target = Number(seekHead, from, to);
                }
                else if (child == SeekPositionId)
                {
                    position = Number(seekHead, from, to);
                }
            }

            if (target is null or > uint.MaxValue || position is null)
            {
                throw new DeclineException("a seek head entry without an id and a position");
            }

            seeks.Add(((uint)target.Value, position.Value));
        }

        return seeks;
    }

    /// <summary>The body of the element <paramref name="id"/>, which <paramref name="found"/> must name.</summary>
    private static byte[] Load(
        Stream stream, Element segment, Dictionary<uint, long> found, uint id, long cap, string name, ref long bytesRead)
    {
        if (!found.TryGetValue(id, out var position))
        {
            throw new DeclineException("no " + name + " element");
        }

        var element = ReadElement(stream, position, segment.End, ref bytesRead);
        if (element.Id != id)
        {
            throw new DeclineException("the seek head does not point at the " + name + " element");
        }

        return ReadBody(stream, element, segment.End, cap, name, ref bytesRead);
    }

    // ---- Info, Tracks and Cues --------------------------------------------------------------------------------------------

    /// <summary>The segment's time scale, in nanoseconds; declines a writer that was not measured.</summary>
    private static ulong ReadInfo(byte[] info)
    {
        var scale = DefaultTimestampScale;
        string? writer = null;
        foreach (var (id, start, end) in Children(info, 0, info.Length))
        {
            if (id == TimestampScaleId)
            {
                scale = Number(info, start, end);
            }
            else if (id == MuxingAppId)
            {
                writer = Text(info, start, end);
            }
        }

        if (writer is null || !MeasuredWriters.Any(w => writer.StartsWith(w, StringComparison.Ordinal)))
        {
            throw new DeclineException("written by '" + Shown(writer) + "', which is not measured to index every keyframe");
        }

        if (scale is 0 or > int.MaxValue)
        {
            throw new DeclineException("a time scale of " + scale.ToString(CultureInfo.InvariantCulture));
        }

        return scale;
    }

    /// <summary>
    /// The number and codec of the first video track, the one ffprobe's <c>V:0</c> selects. Declines when that track is outside
    /// the subset, and never skips ahead to a later one.
    /// </summary>
    private static (ulong Number, string Codec) ReadFirstVideoTrack(byte[] tracks)
    {
        foreach (var (id, start, end) in Children(tracks, 0, tracks.Length))
        {
            if (id != TrackEntryId)
            {
                continue;
            }

            ulong type = 0, number = 0, delay = 0;
            string? codec = null;
            var setup = (Start: 0, Length: 0); // the codec's own header, CodecPrivate
            var scaled = false;
            var encrypted = false;
            foreach (var (child, from, to) in Children(tracks, start, end))
            {
                switch (child)
                {
                    case TrackTypeId:
                        type = Number(tracks, from, to);
                        break;
                    case TrackNumberId:
                        number = Number(tracks, from, to);
                        break;
                    case CodecIdId:
                        codec = Text(tracks, from, to);
                        break;
                    case CodecPrivateId:
                        setup = (from, to - from);
                        break;
                    case CodecDelayId:
                        delay = Number(tracks, from, to);
                        break;
                    case TrackTimestampScaleId:
                        scaled = Float(tracks, from, to) != 1.0;
                        break;
                    case ContentEncodingsId:
                        encrypted = IsEncrypted(tracks, from, to);
                        break;
                }
            }

            if (type != VideoTrackType)
            {
                continue;
            }

            if (codec is null || Array.IndexOf(SupportedCodecs, codec) < 0)
            {
                throw new DeclineException("video codec '" + Shown(codec) + "' is not H.264, HEVC, AV1 or VP9");
            }

            // Both move a packet's time away from its cue's; an encrypted track was never measured.
            if (delay != 0 || scaled || encrypted || number == 0)
            {
                throw new DeclineException("a video track with a codec delay, its own time scale, encryption or no number");
            }

            // Where H.264 keeps one reference picture, ffmpeg's parser calls a non-IDR I picture a keyframe by itself, which
            // the writer did not: the Cues then miss keyframes the packet scan lists (x264 veryfast without B-frames).
            if (codec == Avc && H264Packet.MaxReferenceFrames(tracks.AsSpan(setup.Start, setup.Length)) is not > 1)
            {
                throw new DeclineException("H.264 with one reference picture, or with no sequence header the reader can read");
            }

            return (number, codec);
        }

        throw new DeclineException("no video track");
    }

    private static bool IsEncrypted(byte[] data, int start, int end)
    {
        foreach (var (id, from, to) in Children(data, start, end))
        {
            if (id != ContentEncodingId)
            {
                continue;
            }

            foreach (var (child, a, b) in Children(data, from, to))
            {
                if (child == ContentEncryptionId || (child == ContentEncodingTypeId && Number(data, a, b) == EncryptionEncodingType))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// The times of the cue points of <paramref name="track"/>, sorted and distinct. A writer stores them in the order of its
    /// clusters; times or cluster positions that go back, a position outside the segment, and fewer than two keyframes decline.
    /// </summary>
    private static IReadOnlyList<TimeSpan> ReadCues(byte[] cues, ulong track, long segmentSize, ulong scale, CancellationToken ct)
    {
        // ffmpeg's time base is the scale over a second, reduced; ffprobe multiplies a packet's time by that as a double.
        var divisor = (long)BigInteger.GreatestCommonDivisor(scale, NanosecondsPerSecond);
        var tick = ((long)scale / divisor) / (double)(NanosecondsPerSecond / divisor);

        var times = new SortedSet<TimeSpan>();
        ulong lastTime = 0;
        ulong lastCluster = 0;
        var points = 0;
        foreach (var (id, start, end) in Children(cues, 0, cues.Length))
        {
            if ((++points & 0xFFFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (id is VoidId or Crc32Id)
            {
                continue;
            }

            if (id != CuePointId)
            {
                throw new DeclineException("an unexpected element in the Cues");
            }

            var (time, cluster) = ReadCuePoint(cues, start, end, track);
            if (cluster is not { } at)
            {
                continue; // another track's cue point
            }

            if (at >= (ulong)segmentSize)
            {
                throw new DeclineException("a cue points outside the file");
            }

            if (times.Count > 0 && (time < lastTime || at < lastCluster))
            {
                throw new DeclineException("cue times or clusters that go back");
            }

            (lastTime, lastCluster) = (time, at);
            var text = (time * tick).ToString("F6", CultureInfo.InvariantCulture);
            if (!MediaProbe.TryParseSeconds(text, out var parsed))
            {
                throw new DeclineException("a keyframe time does not parse");
            }

            times.Add(parsed);
            if (times.Count > IsoBmffKeyframeIndex.MaxKeyframes)
            {
                throw new DeclineException("more than " + IsoBmffKeyframeIndex.MaxKeyframes + " keyframes");
            }
        }

        if (times.Count < 2)
        {
            throw new DeclineException("fewer than two keyframes in the Cues");
        }

        return times.ToList().AsReadOnly();
    }

    /// <summary>A cue point's time, and where its cluster is for <paramref name="track"/> (null when it names another track only).</summary>
    private static (ulong Time, ulong? Cluster) ReadCuePoint(byte[] cues, int start, int end, ulong track)
    {
        ulong? time = null;
        ulong? cluster = null;
        foreach (var (id, from, to) in Children(cues, start, end))
        {
            if (id == CueTimeId)
            {
                time = Number(cues, from, to);
            }
            else if (id == CueTrackPositionsId)
            {
                ulong? number = null;
                ulong? position = null;
                foreach (var (child, a, b) in Children(cues, from, to))
                {
                    if (child == CueTrackId)
                    {
                        number = Number(cues, a, b);
                    }
                    else if (child == CueClusterPositionId)
                    {
                        position = Number(cues, a, b);
                    }
                }

                if (number is null || position is null)
                {
                    throw new DeclineException("a cue point without a track and a cluster");
                }

                if (number == track)
                {
                    cluster = position;
                }
            }
        }

        return time is { } t ? (t, cluster) : throw new DeclineException("a cue point with no time");
    }

    // ---- EBML -------------------------------------------------------------------------------------------------------------

    /// <summary>An element in the file: its id, where its body starts and the body's size (-1: unknown).</summary>
    private readonly record struct Element(uint Id, long Data, long Size)
    {
        internal long End => Data + Size;
    }

    /// <summary>The header of the element at <paramref name="position"/>, read inside a parent that ends at <paramref name="limit"/>.</summary>
    private static Element ReadElement(Stream stream, long position, long limit, ref long bytesRead)
    {
        var take = (int)Math.Clamp(limit - position, 0, MaxHeaderBytes);
        var head = new byte[take];
        stream.Position = position;
        var total = 0;
        while (total < take)
        {
            var read = stream.Read(head, total, take - total);
            if (read <= 0)
            {
                throw new DeclineException("unexpected end of file");
            }

            total += read;
        }

        if (!TryHeader(head, out var id, out var size, out var length))
        {
            throw new DeclineException("an element header is broken or runs past its parent");
        }

        bytesRead += length;
        return new Element(id, position + length, size);
    }

    /// <summary>An element of a known size that ends inside its parent.</summary>
    private static void Fits(Element element, long limit)
    {
        if (element.Size < 0)
        {
            throw new DeclineException("an element of unknown size");
        }

        if (element.Size > limit - element.Data)
        {
            throw new DeclineException("an element runs past the end of the file");
        }
    }

    private static byte[] ReadBody(Stream stream, Element element, long limit, long cap, string name, ref long bytesRead)
    {
        Fits(element, limit);
        if (element.Size > cap)
        {
            throw new DeclineException(name + " larger than " + cap.ToString(CultureInfo.InvariantCulture) + " bytes");
        }

        var body = new byte[element.Size];
        stream.Position = element.Data;
        var total = 0;
        while (total < body.Length)
        {
            var read = stream.Read(body, total, body.Length - total);
            if (read <= 0)
            {
                throw new DeclineException("unexpected end of file");
            }

            total += read;
            bytesRead += read;
        }

        return body;
    }

    /// <summary>
    /// An element's id (its length marker kept, as the ids are written) and size (marker removed; -1 when every value bit is set,
    /// which means unknown), and the bytes the two take.
    /// </summary>
    private static bool TryHeader(ReadOnlySpan<byte> data, out uint id, out long size, out int length)
    {
        id = 0;
        size = 0;
        length = 0;
        if (data.IsEmpty)
        {
            return false;
        }

        var idLength = VintLength(data[0]);
        if (idLength > 4 || data.Length <= idLength)
        {
            return false;
        }

        for (var i = 0; i < idLength; i++)
        {
            id = (id << 8) | data[i];
        }

        var sizeLength = VintLength(data[idLength]);
        if (sizeLength > 8 || data.Length < idLength + sizeLength)
        {
            return false;
        }

        var mask = 0xFF >> sizeLength;
        long value = data[idLength] & mask;
        var unknown = value == mask;
        for (var i = 1; i < sizeLength; i++)
        {
            var next = data[idLength + i];
            value = (value << 8) | next;
            unknown &= next == 0xFF;
        }

        size = unknown ? -1 : value;
        length = idLength + sizeLength;
        return true;
    }

    // The number of bytes of a variable-length integer: one more than the zero bits in front of its first one bit (9: none).
    private static int VintLength(byte first) => BitOperations.LeadingZeroCount((uint)first) - 23;

    /// <summary>
    /// The elements tiled in <c>data[start..end]</c>, one at a time: a hostile file can tile millions. An unknown size, or one
    /// past the end, declines.
    /// </summary>
    private static IEnumerable<(uint Id, int Start, int End)> Children(byte[] data, int start, int end)
    {
        var position = start;
        while (position < end)
        {
            if (!TryHeader(data.AsSpan(position, end - position), out var id, out var size, out var length))
            {
                throw new DeclineException("an element header is broken or runs past its parent");
            }

            if (size < 0 || size > end - position - length)
            {
                throw new DeclineException("an element of unknown size, or one that runs past its parent");
            }

            yield return (id, position + length, position + length + (int)size);
            position += length + (int)size;
        }
    }

    private static ulong Number(byte[] data, int start, int end)
    {
        if (end - start > 8)
        {
            throw new DeclineException("a number longer than 8 bytes");
        }

        ulong value = 0;
        for (var i = start; i < end; i++)
        {
            value = (value << 8) | data[i];
        }

        return value;
    }

    private static double Float(byte[] data, int start, int end) => (end - start) switch
    {
        4 => BinaryPrimitives.ReadSingleBigEndian(data.AsSpan(start)),
        8 => BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(start)),
        _ => throw new DeclineException("a float of neither 4 nor 8 bytes"),
    };

    private static string Text(byte[] data, int start, int end) => Encoding.UTF8.GetString(data, start, end - start).TrimEnd('\0');

    // A name out of the file, safe for a log line: its printable ASCII, cut short.
    private static string Shown(string? text) =>
        text is null ? "nobody" : new string(text.Take(MaxWriterShown).Select(c => c is >= ' ' and < '\u007f' ? c : '?').ToArray());

    /// <summary>A shape the reader does not read: the caller falls back to the packet scan.</summary>
    private sealed class DeclineException : Exception
    {
        internal DeclineException(string reason)
            : base(reason)
        {
        }
    }
}
