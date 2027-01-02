namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// Whether pictures stored after an HEVC keyframe are shown before it and need the group before, from the packets' bytes (T-378,
/// SPEC-001 I86): Annex B, as an AVI, ASF or transport stream holds it, or length-prefixed units, as an MP4 or Matroska file does
/// (T-354).
/// </summary>
internal static class HevcPacket
{
    private const int FirstLeading = 6;
    private const int FirstRasl = 8;
    private const int LastRasl = 9;
    private const int FirstIrap = 16;
    private const int IdrWithLeading = 19;
    private const int IdrAlone = 20;
    private const int LastIrap = 23;
    private const int FirstNonPicture = 32;

    /// <summary>
    /// True when <paramref name="keyframe"/> is a clean random access or broken link picture and <paramref name="next"/>, the packet stored
    /// after it, is a leading picture that cannot be decoded without the group before (RASL); false for an IDR or any other next picture;
    /// null when the keyframe holds no keyframe picture that can be read. <paramref name="nalLengthSize"/> is how the units are laid
    /// out: the bytes of each unit's length, 1 to 4, or 0 for start codes.
    /// </summary>
    internal static bool? IsOpen(ReadOnlySpan<byte> keyframe, ReadOnlySpan<byte> next, int nalLengthSize = 0)
    {
        var type = FirstPictureType(keyframe, nalLengthSize);
        if (type is not (>= FirstIrap and <= LastIrap))
        {
            return null;
        }

        if (type is IdrWithLeading or IdrAlone)
        {
            return false;
        }

        return FirstPictureType(next, nalLengthSize) is >= FirstRasl and <= LastRasl;
    }

    /// <summary>
    /// True when an Exact cut may end ahead of <paramref name="keyframe"/> and leave out everything stored from it on (T-201): it is an
    /// IDR and <paramref name="next"/>, the packet stored after it, is no leading picture, so no picture shown before it is behind
    /// it. False for another picture, or a leading one behind it. Null when the keyframe holds no picture that can be read.
    /// </summary>
    internal static bool? StartsClean(ReadOnlySpan<byte> keyframe, ReadOnlySpan<byte> next, int nalLengthSize)
    {
        var type = FirstPictureType(keyframe, nalLengthSize);
        if (type < 0)
        {
            return null;
        }

        return type is IdrWithLeading or IdrAlone
            && FirstPictureType(next, nalLengthSize) is not (>= FirstLeading and <= LastRasl);
    }

    /// <summary>
    /// How a packet's first picture is coded as far as a Join asks (T-354): a random access picture needs no other, any other is
    /// said predicted; null when no picture unit is reached.
    /// </summary>
    internal static PictureCoding? Coding(ReadOnlySpan<byte> data, int nalLengthSize)
    {
        var type = FirstPictureType(data, nalLengthSize);
        if (type < 0)
        {
            return null;
        }

        return type is >= FirstIrap and <= LastIrap ? PictureCoding.Intra : PictureCoding.Predicted;
    }

    /// <summary>The NAL unit type of the first picture unit in either framing, or -1.</summary>
    private static int FirstPictureType(ReadOnlySpan<byte> data, int nalLengthSize)
    {
        if (nalLengthSize is >= 1 and <= 4)
        {
            // Each unit is its length, then its header. A unit that runs past what was read ends the walk.
            for (var at = 0L; at + nalLengthSize < data.Length;)
            {
                var length = 0L;
                for (var i = 0; i < nalLengthSize; i++)
                {
                    length = (length << 8) | data[(int)at + i];
                }

                var type = (data[(int)at + nalLengthSize] >> 1) & 0x3F;
                if (type < FirstNonPicture)
                {
                    return type;
                }

                at += nalLengthSize + length;
            }

            return -1;
        }

        for (var i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0 || data[i + 2] != 1)
            {
                continue;
            }

            var type = (data[i + 3] >> 1) & 0x3F;
            if (type < FirstNonPicture)
            {
                return type;
            }
        }

        return -1;
    }
}
