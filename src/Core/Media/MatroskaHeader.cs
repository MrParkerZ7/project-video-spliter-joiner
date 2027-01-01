namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// T-415 (SPEC-003 I45) — whether a Matroska or WebM file is shorter than it says. A writer states the size of the
/// <c>Segment</c>, which holds all but the opening header, when it closes the file: a copy or a download that stopped part
/// way has fewer bytes than that. One written to a pipe states no size; it can still state a length, copied from its source.
/// </summary>
internal static class MatroskaHeader
{
    private const long EbmlId = 0x1A45DFA3;
    private const long SegmentId = 0x18538067;

    // The elements looked through for the segment: the opening header, and a filler or two after it.
    private const int MostElements = 8;

    // What a stated size may run past the end of the file and mean nothing.
    private const int SizeSlack = 16;

    /// <summary>
    /// True when the file at <paramref name="path"/> is a Matroska file that ends before its <c>Segment</c> does. False for a
    /// whole one, one whose segment states no size, any other file, and one that cannot be read.
    /// </summary>
    public static bool CutShort(string path) => SegmentOverrun(path) > SizeSlack;

    /// <summary>
    /// True when the file at <paramref name="path"/> is a Matroska file that states the size of its <c>Segment</c>: one its
    /// writer closed.
    /// </summary>
    public static bool StatesItsSize(string path) => SegmentOverrun(path) is not null;

    /// <summary>How far the stated end of the segment lies past the end of the file, or null where none is stated or read.</summary>
    private static long? SegmentOverrun(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            for (var i = 0; i < MostElements; i++)
            {
                if (ReadNumber(file, longest: 4, keepMarker: true) is not { } id
                    || (i == 0 && id != EbmlId)
                    || ReadNumber(file, longest: 8, keepMarker: false) is not { } size
                    || size < 0)
                {
                    return null;
                }

                if (id == SegmentId)
                {
                    return size - (file.Length - file.Position);
                }

                if (size > file.Length - file.Position)
                {
                    return null;
                }

                file.Position += size;
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// An EBML variable-length number: the leading zeros of its first byte say how many bytes it takes. An id keeps the marker
    /// bit, a size drops it. Null at the end of the file or for a number longer than <paramref name="longest"/>; -1 for a size
    /// left unknown (all ones).
    /// </summary>
    private static long? ReadNumber(Stream file, int longest, bool keepMarker)
    {
        var first = file.ReadByte();
        if (first <= 0)
        {
            return null;
        }

        var length = 1;
        var marker = 0x80;
        while ((first & marker) == 0)
        {
            marker >>= 1;
            length++;
        }

        if (length > longest)
        {
            return null;
        }

        long value = keepMarker ? first : first & (marker - 1);
        var allOnes = (first & (marker - 1)) == marker - 1;
        for (var i = 1; i < length; i++)
        {
            var next = file.ReadByte();
            if (next < 0)
            {
                return null;
            }

            value = (value << 8) | (uint)next;
            allOnes &= next == 0xFF;
        }

        return !keepMarker && allOnes ? -1 : value;
    }
}
