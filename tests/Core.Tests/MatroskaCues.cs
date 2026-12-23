namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-245: rewrites the cue times of a Matroska file in place, for a file whose index is off its keyframes. Only what the
/// fixtures need: one Cues element with a known size, each CuePoint holding its CueTime first (what ffmpeg's muxer writes).
/// </summary>
internal static class MatroskaCues
{
    private static readonly byte[] CuesId = { 0x1C, 0x53, 0xBB, 0x6B };
    private const byte CuePointId = 0xBB;
    private const byte CueTimeId = 0xB3;

    /// <summary>Move every cue time but the first keyframe's by <paramref name="ms"/> (earlier when negative); returns how many were moved.</summary>
    public static int Shift(byte[] file, int ms)
    {
        var at = file.AsSpan().LastIndexOf(CuesId);
        if (at < 0)
        {
            throw new InvalidOperationException("the file has no Cues element");
        }

        var pos = at + CuesId.Length;
        var end = ReadSize(file, ref pos);
        end += pos;
        var moved = 0;
        while (pos < end)
        {
            var id = file[pos++];
            var size = ReadSize(file, ref pos);
            var next = pos + size;
            if (id == CuePointId)
            {
                if (file[pos++] != CueTimeId)
                {
                    throw new InvalidOperationException("a CuePoint does not start with its CueTime");
                }

                var length = ReadSize(file, ref pos);
                long time = 0;
                for (var i = 0; i < length; i++)
                {
                    time = (time << 8) | file[pos + i];
                }

                if (time > Math.Abs(ms))
                {
                    time += ms;
                    if (time >> (8 * length) != 0)
                    {
                        throw new InvalidOperationException("the moved cue time does not fit in its bytes");
                    }

                    for (var i = length - 1; i >= 0; i--)
                    {
                        file[pos + i] = (byte)time;
                        time >>= 8;
                    }

                    moved++;
                }
            }

            pos = next;
        }

        return moved;
    }

    /// <summary>An EBML size: the leading zero bits of the first byte say how many bytes follow it.</summary>
    private static int ReadSize(byte[] file, ref int pos)
    {
        var first = file[pos];
        var length = 1;
        var mask = 0x80;
        while ((first & mask) == 0)
        {
            mask >>= 1;
            length++;
        }

        long value = first & (mask - 1);
        for (var i = 1; i < length; i++)
        {
            value = (value << 8) | file[pos + i];
        }

        pos += length;
        return checked((int)value);
    }
}
