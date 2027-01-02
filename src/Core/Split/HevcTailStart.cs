using System.Buffers.Binary;

namespace VideoSplitJoiner.Core.Split;

/// <summary>
/// Makes the copied part of an HEVC joint (T-201) start on a picture that stands on its own.
///
/// <para>An open GOP, x265's default and some phones', starts on a clean random access picture (CRA). It needs no other picture, but
/// inside a stream it goes on with the picture order and the parameter sets of what came before, and here that is the re-encoded
/// head. HEVC's own word for a CRA at a splice is a broken link picture (BLA): the same picture, whose unit type tells the
/// decoder to start afresh. The two differ in the type alone, so the type is rewritten in place, in the engine's own
/// temporary file. Its leading pictures are already gone (<see cref="SmartCutArgsBuilder.HevcTailCopy"/>), which is what
/// <c>BLA_N_LP</c> states.</para>
/// </summary>
internal static class HevcTailStart
{
    private const int FirstIrap = 16;
    private const int BlaWithoutLeading = 18;
    private const int IdrAlone = 20;
    private const int Cra = 21;
    private const int FirstNonPicture = 32;

    /// <summary>
    /// Rewrites the first picture of <paramref name="path"/>, an MP4 file whose only track is HEVC in units behind 4-byte lengths, when
    /// it is a CRA. True when the file then starts on a picture that stands on its own; false when it does not or cannot be read.
    /// </summary>
    internal static bool MakeClean(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (!SeekToMedia(file))
        {
            return false;
        }

        // The first picture is one or more slices, the first of which says so in its first bit.
        var slices = 0;
        Span<byte> unit = stackalloc byte[7]; // the length, the two header bytes, the slice's first byte
        while (file.ReadAtLeast(unit, unit.Length, throwOnEndOfStream: false) == unit.Length)
        {
            var start = file.Position - unit.Length;
            var length = BinaryPrimitives.ReadUInt32BigEndian(unit);
            var type = (unit[4] >> 1) & 0x3F;
            if (type < FirstNonPicture)
            {
                if (slices > 0 && (unit[6] & 0x80) != 0)
                {
                    return true; // the next picture
                }

                if (type is < FirstIrap or > Cra)
                {
                    return false;
                }

                if (type is >= FirstIrap and <= IdrAlone)
                {
                    return true;
                }

                file.Position = start + 4;
                file.WriteByte((byte)((unit[4] & 0x81) | (BlaWithoutLeading << 1)));
                slices++;
            }

            file.Position = start + 4 + length;
        }

        return slices > 0;
    }

    /// <summary>Moves to the first byte of the file's media data, which is its first packet.</summary>
    private static bool SeekToMedia(FileStream file)
    {
        Span<byte> box = stackalloc byte[16];
        for (long at = 0; ;)
        {
            file.Position = at;
            if (file.ReadAtLeast(box, 16, throwOnEndOfStream: false) < 16)
            {
                return false;
            }

            long size = BinaryPrimitives.ReadUInt32BigEndian(box);
            var header = 8;
            if (size == 1)
            {
                size = BinaryPrimitives.ReadInt64BigEndian(box[8..]);
                header = 16;
            }

            if (box.Slice(4, 4).SequenceEqual("mdat"u8))
            {
                file.Position = at + header;
                return true;
            }

            if (size < header)
            {
                return false;
            }

            at += size;
        }
    }
}
