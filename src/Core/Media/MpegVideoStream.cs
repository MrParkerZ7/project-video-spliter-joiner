namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// T-358 (SPEC-005 I39) — an MPEG-1 or MPEG-2 video elementary stream (<c>.m2v</c>, <c>.m1v</c>): the picture alone, with no
/// container and no timestamps. An input seek on it lands on a keyframe and shows that picture, not the one at the time, so a
/// caller that wants a frame reads the file from its start.
/// </summary>
internal static class MpegVideoStream
{
    // The sequence header's start code: the first four bytes of an MPEG video elementary stream.
    private static readonly byte[] SequenceHeader = { 0x00, 0x00, 0x01, 0xB3 };

    /// <summary>True when the file at <paramref name="path"/> starts with a sequence header. False for any file that cannot be read.</summary>
    public static bool Is(string path) => IsHead(ProgramStream.Head(path));

    /// <summary>True when <paramref name="head"/>, a file's first four bytes, is a sequence header.</summary>
    internal static bool IsHead(byte[] head) => head.AsSpan().SequenceEqual(SequenceHeader);
}
