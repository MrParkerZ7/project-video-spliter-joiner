using System.Buffers.Binary;

namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// T-380 (SPEC-004 I69) — whether an AVI was never finished. A writer fills the sizes of its <c>RIFF</c> chunks and the lengths in its
/// header when it closes the file. One that was killed, or wrote to a pipe, leaves a size unfilled (all ones, or zero), and then the
/// header's length says nothing: ffprobe reports none, the pipe's placeholder, or only the closed first chunk of a file over 1 GB.
/// </summary>
internal static class AviHeader
{
    // A chunk's id and size; the file's first chunk has its form type after them.
    private const int ChunkHeader = 8;
    private const int FileHeader = 12;

    // What a stated size may run past the end of the file and mean nothing: a writer that counted the chunk's own 8 bytes.
    private const int SizeSlack = 16;

    /// <summary>True when the file at <paramref name="path"/> starts as an AVI does; false for a file that cannot be read.</summary>
    public static bool Is(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[FileHeader];
            return file.ReadAtLeast(head, FileHeader, throwOnEndOfStream: false) == FileHeader
                && head[..4].SequenceEqual("RIFF"u8)
                && head[8..].SequenceEqual("AVI "u8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// T-415 (SPEC-003 I45): true when the file at <paramref name="path"/> is an AVI that ends before a top-level <c>RIFF</c>
    /// chunk of it does: one cut off after it was closed, whose sizes still state what it held. False for a whole AVI, for one
    /// that was never finished (<see cref="NeverFinished"/>), any other file, and one that cannot be read.
    /// </summary>
    public static bool CutShort(string path)
    {
        if (!Is(path))
        {
            return false;
        }

        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[ChunkHeader];
            for (var at = 0L; ;)
            {
                file.Position = at;
                if (file.ReadAtLeast(head, ChunkHeader, throwOnEndOfStream: false) < ChunkHeader
                    || !head[..4].SequenceEqual("RIFF"u8))
                {
                    return false;
                }

                var size = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
                if (size is 0 or uint.MaxValue)
                {
                    return false;
                }

                at += ChunkHeader + (long)size;
                if (at > file.Length + SizeSlack)
                {
                    return true;
                }

                at += size & 1;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when the file at <paramref name="path"/> is an AVI with a top-level <c>RIFF</c> chunk whose size was never filled: the first,
    /// or a later <c>AVIX</c> one of a file over 1 GB. False for a closed AVI, any other file, and one that cannot be read. A file cut
    /// short after it was closed states its sizes and is not one of these.
    /// </summary>
    public static bool NeverFinished(string path)
    {
        if (!Is(path))
        {
            return false;
        }

        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[ChunkHeader];

            // Every round moves on by a chunk of at least one byte, so the walk ends at the file's end.
            for (var at = 0L; ;)
            {
                file.Position = at;
                if (file.ReadAtLeast(head, ChunkHeader, throwOnEndOfStream: false) < ChunkHeader
                    || !head[..4].SequenceEqual("RIFF"u8))
                {
                    return false;
                }

                var size = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
                if (size is 0 or uint.MaxValue)
                {
                    return true;
                }

                at += ChunkHeader + (long)size + (size & 1);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
