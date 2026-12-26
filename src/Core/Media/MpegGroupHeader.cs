namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// Whether pictures stored after an MPEG keyframe are shown before it, from the packets' bytes (T-378, SPEC-001 I86): the MPEG-1 and
/// MPEG-2 GOP header (<c>00 00 01 B8</c>) and the I picture's place in its group; the MPEG-4 part 2 group header (<c>00 00 01 B3</c>) and
/// the type of the picture stored next.
/// </summary>
internal static class MpegGroupHeader
{
    private const byte MpegGroup = 0xB8;
    private const byte MpegPicture = 0x00;
    private const byte Mpeg4Group = 0xB3;
    private const byte Mpeg4Picture = 0xB6;
    private const int BPicture = 2; // vop_coding_type

    /// <summary>
    /// True when the keyframe <paramref name="keyframe"/> starts an open group whose pictures can be shown before it, false when nothing
    /// crosses it, null when it cannot be said. <paramref name="next"/> is the video packet stored after it, empty when there is none.
    /// <para>MPEG-1 and MPEG-2: the group is open unless its header says closed, and it matters only when the I picture is not the group's
    /// first to be shown (<c>temporal_reference</c> above 0): ffmpeg writes "open" with no B pictures at all. No GOP header is null.
    /// MPEG-4: open unless the group header says closed or the next picture is not a B picture; many files write no group header.</para>
    /// </summary>
    internal static bool? IsOpen(ReadOnlySpan<byte> keyframe, ReadOnlySpan<byte> next, string codec)
    {
        if (string.Equals(codec, "mpeg4", StringComparison.OrdinalIgnoreCase))
        {
            var group = StartCode(keyframe, Mpeg4Group, Mpeg4Picture);
            // 18 bits of time code, then closed_gov.
            if (group >= 0 && group + 6 < keyframe.Length && ((keyframe[group + 6] >> 5) & 1) == 1)
            {
                return false;
            }

            if (StartCode(keyframe, Mpeg4Picture, null) < 0)
            {
                return null;
            }

            var following = StartCode(next, Mpeg4Picture, null);
            return following >= 0 && following + 4 < next.Length && next[following + 4] >> 6 == BPicture;
        }

        if (!string.Equals(codec, "mpeg1video", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(codec, "mpeg2video", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var header = StartCode(keyframe, MpegGroup, MpegPicture);
        if (header < 0 || header + 7 >= keyframe.Length)
        {
            return null;
        }

        // 25 bits of time code, then closed_gop.
        if (((keyframe[header + 7] >> 6) & 1) == 1)
        {
            return false;
        }

        var picture = StartCode(keyframe, MpegPicture, null);
        if (picture < 0 || picture + 5 >= keyframe.Length)
        {
            return null;
        }

        return ((keyframe[picture + 4] << 2) | (keyframe[picture + 5] >> 6)) > 0;
    }

    /// <summary>
    /// How the first picture of a packet is coded (T-354): MPEG-1 and MPEG-2 by <c>picture_coding_type</c>, MPEG-4 part 2 by
    /// <c>vop_coding_type</c>; null for another codec or when no picture header is reached.
    /// </summary>
    internal static PictureCoding? Coding(ReadOnlySpan<byte> data, string codec)
    {
        if (string.Equals(codec, "mpeg4", StringComparison.OrdinalIgnoreCase))
        {
            var vop = StartCode(data, Mpeg4Picture, null);
            if (vop < 0 || vop + 4 >= data.Length)
            {
                return null;
            }

            return (data[vop + 4] >> 6) switch
            {
                0 => PictureCoding.Intra,
                BPicture => PictureCoding.Bidirectional,
                _ => PictureCoding.Predicted,
            };
        }

        if (!string.Equals(codec, "mpeg1video", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(codec, "mpeg2video", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var picture = StartCode(data, MpegPicture, null);
        if (picture < 0 || picture + 5 >= data.Length)
        {
            return null;
        }

        // temporal_reference is 10 bits, then picture_coding_type: 1 I, 2 P, 3 B.
        return ((data[picture + 5] >> 3) & 7) switch
        {
            1 => PictureCoding.Intra,
            2 => PictureCoding.Predicted,
            3 => PictureCoding.Bidirectional,
            _ => null,
        };
    }

    /// <summary>Where the first start code of <paramref name="code"/> begins, or -1: none, or a <paramref name="stopAt"/> code comes first.</summary>
    private static int StartCode(ReadOnlySpan<byte> data, byte code, byte? stopAt)
    {
        for (var i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1)
            {
                continue;
            }

            if (data[i + 3] == code)
            {
                return i;
            }

            if (data[i + 3] == stopAt)
            {
                return -1;
            }
        }

        return -1;
    }
}
