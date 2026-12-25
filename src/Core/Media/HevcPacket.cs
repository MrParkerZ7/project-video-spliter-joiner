namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// Whether pictures stored after an HEVC keyframe are shown before it and need the group before, from the packets' bytes (T-378,
/// SPEC-001 I86). Annex B only, as an AVI or ASF holds it.
/// </summary>
internal static class HevcPacket
{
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
    /// null when the keyframe holds no keyframe picture that can be read.
    /// </summary>
    internal static bool? IsOpen(ReadOnlySpan<byte> keyframe, ReadOnlySpan<byte> next)
    {
        var type = FirstPictureType(keyframe);
        if (type is not (>= FirstIrap and <= LastIrap))
        {
            return null;
        }

        if (type is IdrWithLeading or IdrAlone)
        {
            return false;
        }

        return FirstPictureType(next) is >= FirstRasl and <= LastRasl;
    }

    /// <summary>The NAL unit type of the first picture unit after a start code, or -1.</summary>
    private static int FirstPictureType(ReadOnlySpan<byte> data)
    {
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
