namespace VideoSplitJoiner.Core.Media;

/// <summary>What the first picture of an H.264 packet is (<see cref="H264Packet.FirstPictureKind"/>).</summary>
internal enum H264PictureKind
{
    /// <summary>The packet could not be read as H.264 NAL units in the framing it was given, or holds no picture in what was read.</summary>
    Unknown,

    /// <summary>An IDR picture (NAL unit type 5): every later picture decodes without anything before it.</summary>
    Idr,

    /// <summary>A non-IDR picture (type 1 or 2): an I-frame flagged as a keyframe here is an OPEN-GOP keyframe.</summary>
    NonIdr,
}

/// <summary>How a picture is coded, as far as a Join asks of it (T-354): from itself, from earlier pictures, or from both sides.</summary>
internal enum PictureCoding
{
    /// <summary>An I picture: it needs no other.</summary>
    Intra,

    /// <summary>A P picture, or one of its kind.</summary>
    Predicted,

    /// <summary>A B picture: a leading one, shown before its keyframe, is one.</summary>
    Bidirectional,
}

/// <summary>
/// Reads the kind of the first picture of one H.264 packet from its bytes (T-223, SPEC-001 I70). A keyframe flag is not enough
/// to cut at: ffmpeg's parser also flags a non-IDR I-frame with a recovery-point SEI (what x264 <c>open-gop=1</c> writes for every
/// keyframe but the first), and the pictures after it may refer to the ones before it, so a part that starts there is not
/// self-contained. Only an IDR is.
///
/// <para><b>The framing is told, never guessed.</b> A packet is either ISO length-prefixed NAL units (MP4/MOV/MKV, a length of
/// 1 to 4 bytes) or Annex B (start codes, TS). ffprobe says which for the stream it is reading (<c>is_avc</c>,
/// <c>nal_length_size</c>) and the caller passes that: a length-prefixed packet is read ONLY with its length size, an Annex B
/// packet ONLY by its start codes. An earlier version tried both and let the one that parsed win, and the review found packets
/// that read as an IDR in the framing they are not in (a 2-byte length followed by a slice whose 5th byte looks like an IDR
/// header; a 4-byte length of <c>00 00 01 65</c> that looks like a start code and an IDR header). Every length is also checked
/// against the packet's declared size, so a length that does not fit the packet is not a length.</para>
///
/// <para>Anything not provable is <see cref="H264PictureKind.Unknown"/>, which the caller treats as "not an IDR".</para>
/// </summary>
internal static class H264Packet
{
    private const int IdrSlice = 5;
    private const int Slice = 1;
    private const int SlicePartitionA = 2;

    /// <summary>
    /// The bytes of an ffprobe <c>-show_data</c> dump: lines of <c>00000010: 85ff d457 6d62 78ad 3e89 b4b5 2ade ca87  ascii</c>,
    /// 16 bytes each, the hex area 39 characters wide (a short last line is padded). At most <paramref name="maxBytes"/> are
    /// read: the leading NAL units are all a picture kind needs. Null when a line is not in that shape.
    /// </summary>
    internal static byte[]? BytesFromHexDump(string? dump, int maxBytes)
    {
        if (string.IsNullOrEmpty(dump))
        {
            return null;
        }

        const int hexStart = 10;
        const int hexWidth = 39;
        var bytes = new List<byte>(Math.Min(maxBytes, 1024));
        foreach (var raw in dump.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            if (line.Length < hexStart || line[8] != ':' || line[9] != ' ')
            {
                return null;
            }

            var high = -1;
            var end = Math.Min(line.Length, hexStart + hexWidth);
            for (var i = hexStart; i < end; i++)
            {
                var c = line[i];
                if (c == ' ')
                {
                    continue;
                }

                var nibble = HexValue(c);
                if (nibble < 0)
                {
                    return null;
                }

                if (high < 0)
                {
                    high = nibble;
                    continue;
                }

                bytes.Add((byte)((high << 4) | nibble));
                high = -1;
                if (bytes.Count >= maxBytes)
                {
                    return bytes.ToArray();
                }
            }

            if (high >= 0)
            {
                return null; // an odd number of hex digits
            }
        }

        return bytes.Count == 0 ? null : bytes.ToArray();
    }

    private static int HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1,
    };

    /// <summary>
    /// The kind of the first picture (the first slice NAL unit: type 1, 2 or 5) in <paramref name="data"/>, the leading bytes of a
    /// packet of <paramref name="packetSize"/> bytes. <paramref name="nalLengthSize"/> is the framing: 1 to 4 for length-prefixed
    /// units with a length of that many bytes, 0 for Annex B; any other value is Unknown. SPS, PPS, SEI and access-unit delimiters
    /// before the picture are skipped. A unit that is cut off before its first slice, a length that does not fit the packet, a
    /// reserved type or a forbidden bit is Unknown.
    /// </summary>
    internal static H264PictureKind FirstPictureKind(ReadOnlySpan<byte> data, int nalLengthSize, long packetSize)
    {
        var at = FirstPictureAt(data, nalLengthSize, packetSize);
        return at < 0 ? H264PictureKind.Unknown : PictureOf(data[at]) ?? H264PictureKind.Unknown;
    }

    /// <summary>
    /// How the first slice of a packet's first picture is coded, by the <c>slice_type</c> of its header (T-354); null where
    /// <see cref="FirstPictureKind"/> would say Unknown, or the header is cut short. The framing is told as there.
    /// </summary>
    internal static PictureCoding? FirstSliceCoding(ReadOnlySpan<byte> data, int nalLengthSize, long packetSize)
    {
        const int headerBytesRead = 16;
        var at = FirstPictureAt(data, nalLengthSize, packetSize);
        if (at < 0)
        {
            return null;
        }

        // slice_header: first_mb_in_slice ue(v), then slice_type ue(v), behind the unit's header byte.
        var bits = Unescape(data.Slice(at + 1, Math.Min(headerBytesRead, data.Length - at - 1)));
        var bit = 0;
        if (ExpGolomb(bits, ref bit) is null || ExpGolomb(bits, ref bit) is not { } type)
        {
            return null;
        }

        return (type % 5) switch
        {
            0 or 3 => PictureCoding.Predicted,
            1 => PictureCoding.Bidirectional,
            _ => PictureCoding.Intra,
        };
    }

    /// <summary>Where the header byte of the first slice unit is, or -1 where no picture can be read.</summary>
    private static int FirstPictureAt(ReadOnlySpan<byte> data, int nalLengthSize, long packetSize)
    {
        if (data.Length == 0 || packetSize < data.Length)
        {
            return -1; // the declared size cannot be smaller than what was read
        }

        return nalLengthSize switch
        {
            0 => WalkAnnexB(data),
            >= 1 and <= 4 => WalkLengthPrefixed(data, nalLengthSize, packetSize),
            _ => -1,
        };
    }

    private static int WalkLengthPrefixed(ReadOnlySpan<byte> data, int lengthSize, long packetSize)
    {
        long pos = 0;
        while (pos + lengthSize + 1 <= data.Length)
        {
            long length = 0;
            for (var i = 0; i < lengthSize; i++)
            {
                length = (length << 8) | data[(int)pos + i];
            }

            if (length < 2 || pos + lengthSize + length > packetSize)
            {
                return -1; // a unit has a header and a payload, and it lies inside the packet
            }

            var header = data[(int)pos + lengthSize];
            if (PictureOf(header) is not null)
            {
                return (int)pos + lengthSize;
            }

            if (!IsSkippable(header) || pos + lengthSize + length > data.Length)
            {
                return -1; // not a unit this walk steps over, or one that runs past what was read
            }

            pos += lengthSize + length;
        }

        return -1;
    }

    private static int WalkAnnexB(ReadOnlySpan<byte> data)
    {
        var pos = StartCodeEnd(data, 0, requireAtStart: true);
        while (pos >= 0 && pos < data.Length)
        {
            if (PictureOf(data[pos]) is not null)
            {
                return pos;
            }

            if (!IsSkippable(data[pos]))
            {
                return -1;
            }

            pos = StartCodeEnd(data, pos + 1, requireAtStart: false);
        }

        return -1;
    }

    private const int Sei = 6;
    private const int RecoveryPoint = 6; // the SEI payload type

    /// <summary>
    /// The <c>recovery_frame_cnt</c> of the recovery point SEI that stands before the first picture of a packet (T-378), or null when
    /// there is none or it cannot be read. x264 <c>open-gop=1</c> writes 0 (the picture itself is whole); intra refresh writes more: the
    /// pictures after a part that starts there are not whole until that many have passed. The framing is told as for
    /// <see cref="FirstPictureKind"/>.
    /// </summary>
    internal static int? RecoveryFrameCount(ReadOnlySpan<byte> data, int nalLengthSize, long packetSize)
    {
        if (data.Length == 0 || packetSize < data.Length || nalLengthSize is < 0 or > 4)
        {
            return null;
        }

        var pos = 0;
        if (nalLengthSize == 0)
        {
            pos = StartCodeEnd(data, 0, requireAtStart: true);
        }

        while (pos >= 0 && pos < data.Length)
        {
            int unit, next;
            if (nalLengthSize == 0)
            {
                next = StartCodeEnd(data, pos + 1, requireAtStart: false);
                unit = (next < 0 ? data.Length : next - 3) - pos;
            }
            else
            {
                if (pos + nalLengthSize >= data.Length)
                {
                    return null;
                }

                long length = 0;
                for (var i = 0; i < nalLengthSize; i++)
                {
                    length = (length << 8) | data[pos + i];
                }

                pos += nalLengthSize;
                if (length < 2 || pos + length > data.Length)
                {
                    return null;
                }

                unit = (int)length;
                next = pos + unit;
            }

            var header = data[pos];
            if (PictureOf(header) is not null || !IsSkippable(header))
            {
                return null;
            }

            if ((header & 0x1F) == Sei && RecoveryIn(Unescape(data.Slice(pos + 1, unit - 1))) is { } count)
            {
                return count;
            }

            pos = next;
        }

        return null;
    }

    // The profiles whose sequence parameter set carries the chroma format, bit depths and scaling matrices before the numbering.
    private static readonly int[] ProfilesWithChromaFormat = [100, 110, 122, 244, 44, 83, 86, 118, 128, 138, 139, 134, 135];

    /// <summary>
    /// The smallest <c>max_num_ref_frames</c> among the sequence parameter sets of an <c>avcC</c> record (T-369, T-431): the
    /// pictures use whichever their picture parameter set names. Null when the record holds none, or one cannot be read.
    /// </summary>
    internal static int? MaxReferenceFrames(ReadOnlySpan<byte> record)
    {
        // version, profile, compatibility, level, length size, SPS count, then each SPS behind its two-byte length.
        if (record.Length < 9 || record[0] != 1 || (record[5] & 0x1F) == 0)
        {
            return null;
        }

        int? fewest = null;
        var at = 6;
        for (var set = 0; set < (record[5] & 0x1F); set++)
        {
            if (record.Length - at < 3)
            {
                return null;
            }

            var length = (record[at] << 8) | record[at + 1];
            at += 2;
            if (length < 5 || length > record.Length - at || (record[at] & 0x1F) != 7
                || ReferenceFramesOf(record.Slice(at + 1, length - 1)) is not { } frames)
            {
                return null;
            }

            fewest = fewest is { } other ? Math.Min(other, frames) : frames;
            at += length;
        }

        return fewest;
    }

    /// <summary>The <c>max_num_ref_frames</c> of a sequence parameter set, from behind its NAL header; null when it cannot be read.</summary>
    private static int? ReferenceFramesOf(ReadOnlySpan<byte> payload)
    {
        // profile_idc, the constraint flags and level_idc, then Exp-Golomb fields.
        var bits = Unescape(payload);
        if (bits.Length < 4)
        {
            return null;
        }

        var bit = 24;
        if (ExpGolomb(bits, ref bit) is null || (ProfilesWithChromaFormat.Contains(bits[0]) && !SkipChromaAndScaling(bits, ref bit)))
        {
            return null;
        }

        if (ExpGolomb(bits, ref bit) is null || ExpGolomb(bits, ref bit) is not { } order)
        {
            return null; // log2_max_frame_num_minus4, pic_order_cnt_type
        }

        if (order == 0 && ExpGolomb(bits, ref bit) is null)
        {
            return null;
        }

        if (order == 1)
        {
            bit++; // delta_pic_order_always_zero_flag
            if (ExpGolomb(bits, ref bit) is null || ExpGolomb(bits, ref bit) is null || ExpGolomb(bits, ref bit) is not { } cycle
                || cycle > 255)
            {
                return null;
            }

            for (var i = 0; i < cycle; i++)
            {
                if (ExpGolomb(bits, ref bit) is null)
                {
                    return null;
                }
            }
        }

        return ExpGolomb(bits, ref bit);
    }

    /// <summary>Moves <paramref name="bit"/> past a high profile's chroma format, bit depths and scaling matrices; false past the end.</summary>
    private static bool SkipChromaAndScaling(ReadOnlySpan<byte> bits, ref int bit)
    {
        if (ExpGolomb(bits, ref bit) is not { } chroma)
        {
            return false;
        }

        if (chroma == 3)
        {
            bit++; // separate_colour_plane_flag
        }

        if (ExpGolomb(bits, ref bit) is null || ExpGolomb(bits, ref bit) is null)
        {
            return false; // the two bit depths
        }

        bit++; // qpprime_y_zero_transform_bypass_flag
        if (Flag(bits, ref bit) is not { } matrices)
        {
            return false;
        }

        for (var list = 0; matrices && list < (chroma == 3 ? 12 : 8); list++)
        {
            if (Flag(bits, ref bit) is not { } present)
            {
                return false;
            }

            // A list is deltas until the scale they make is zero.
            var scale = 8;
            for (var j = 0; present && scale != 0 && j < (list < 6 ? 16 : 64); j++)
            {
                if (ExpGolomb(bits, ref bit) is not { } code)
                {
                    return false;
                }

                var delta = (code & 1) == 1 ? (code + 1) / 2 : -(code / 2);
                scale = (scale + delta + 256) % 256;
            }
        }

        return true;
    }

    /// <summary>The one-bit flag at <paramref name="bit"/>, which is moved past it; null past the end.</summary>
    private static bool? Flag(ReadOnlySpan<byte> bits, ref int bit)
    {
        if (bit >= bits.Length * 8)
        {
            return null;
        }

        var set = ((bits[bit / 8] >> (7 - (bit % 8))) & 1) == 1;
        bit++;
        return set;
    }

    /// <summary>The bytes of a NAL unit's payload without its emulation prevention bytes (the 3 of <c>00 00 03</c>).</summary>
    private static byte[] Unescape(ReadOnlySpan<byte> payload)
    {
        var bytes = new List<byte>(payload.Length);
        var zeros = 0;
        foreach (var value in payload)
        {
            if (zeros >= 2 && value == 3)
            {
                zeros = 0;
                continue;
            }

            zeros = value == 0 ? zeros + 1 : 0;
            bytes.Add(value);
        }

        return bytes.ToArray();
    }

    /// <summary>The recovery_frame_cnt of the first recovery point message of an SEI unit, or null.</summary>
    private static int? RecoveryIn(byte[] sei)
    {
        var pos = 0;
        while (pos + 1 < sei.Length)
        {
            var type = SeiNumber(sei, ref pos);
            var size = SeiNumber(sei, ref pos);
            if (type < 0 || size < 0 || pos + size > sei.Length)
            {
                return null;
            }

            if (type == RecoveryPoint)
            {
                return ExpGolomb(sei.AsSpan(pos, size));
            }

            pos += size;
        }

        return null;
    }

    /// <summary>An SEI payload type or size: every <c>FF</c> adds 255, the first other byte ends it; -1 past the end.</summary>
    private static int SeiNumber(byte[] sei, ref int pos)
    {
        var number = 0;
        while (pos < sei.Length)
        {
            var value = sei[pos++];
            number += value;
            if (value != 0xFF)
            {
                return number;
            }
        }

        return -1;
    }

    /// <summary>The first unsigned Exp-Golomb number (<c>ue(v)</c>) of <paramref name="bits"/>, or null when it does not fit.</summary>
    private static int? ExpGolomb(ReadOnlySpan<byte> bits)
    {
        var bit = 0;
        return ExpGolomb(bits, ref bit);
    }

    /// <summary>The <c>ue(v)</c> number that starts at bit <paramref name="bit"/>, which is moved past it; null when it does not fit.</summary>
    private static int? ExpGolomb(ReadOnlySpan<byte> bits, ref int bit)
    {
        static int Bit(ReadOnlySpan<byte> from, int i) => (from[i / 8] >> (7 - (i % 8))) & 1;

        var total = bits.Length * 8;
        var from = bit;
        var zeros = 0;
        while (from + zeros < total && Bit(bits, from + zeros) == 0)
        {
            zeros++;
        }

        if (zeros > 24 || from + (2 * zeros) + 1 > total)
        {
            return null;
        }

        var value = 0;
        for (var i = 0; i < zeros; i++)
        {
            value = (value << 1) | Bit(bits, from + zeros + 1 + i);
        }

        bit = from + (2 * zeros) + 1;
        return (1 << zeros) - 1 + value;
    }

    /// <summary>The index just past the next <c>00 00 01</c> at or after <paramref name="from"/>, or -1. At the start, only zeros may come before it.</summary>
    private static int StartCodeEnd(ReadOnlySpan<byte> data, int from, bool requireAtStart)
    {
        for (var i = from; i + 2 < data.Length; i++)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                return i + 3;
            }

            if (requireAtStart && data[i] != 0)
            {
                return -1;
            }
        }

        return -1;
    }

    /// <summary>
    /// True for a NAL unit header of a unit that carries no first picture and can be stepped over: SEI, SPS, PPS, the access-unit
    /// delimiter, end of sequence or stream, filler, the SPS extension, a prefix unit, the subset SPS, an auxiliary or an extension
    /// slice. A reserved or unspecified type, or a header with the forbidden bit set, is not: the walk gives up (Unknown).
    /// </summary>
    private static bool IsSkippable(byte header) =>
        (header & 0x80) == 0 && (header & 0x1F) is 6 or 7 or 8 or 9 or 10 or 11 or 12 or 13 or 14 or 15 or 19 or 20;

    /// <summary>The picture kind of a NAL unit header byte, or null when the unit is not a slice (it is skipped).</summary>
    private static H264PictureKind? PictureOf(byte header)
    {
        if ((header & 0x80) != 0)
        {
            return null;
        }

        return (header & 0x1F) switch
        {
            IdrSlice => H264PictureKind.Idr,
            Slice or SlicePartitionA => H264PictureKind.NonIdr,
            _ => null,
        };
    }
}
