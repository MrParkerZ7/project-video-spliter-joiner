namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// T-337 (SPEC-001 I78) — the one number of an ASF file's header (<c>.wmv</c>) ffprobe does not print: its preroll, how long a player
/// buffers before it starts. A writer that keeps to it stores a stream ahead of its time by that much at most, so it is also how far the
/// sound can be ahead of the picture in the file (measured: up to 2.94 s against a preroll of 3.0 s, in a file Windows' own encoder wrote).
/// </summary>
internal static class AsfHeader
{
    private static readonly Guid HeaderObject = new("75B22630-668E-11CF-A6D9-00AA0062CE6C");
    private static readonly Guid FilePropertiesObject = new("8CABDCA1-A947-11CF-8EE4-00C00C205365");

    // An object: id 16, size 8. In File Properties: file id 16, file size, created, packets, play and send duration 8 each, preroll.
    private const int ObjectHeader = 24;
    private const int PrerollOffset = ObjectHeader + 16 + (5 * 8);

    /// <summary>The preroll of the file at <paramref name="path"/>, or null when it is no ASF file or cannot be read.</summary>
    public static TimeSpan? Preroll(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new BinaryReader(file);
            if (new Guid(reader.ReadBytes(16)) != HeaderObject)
            {
                return null;
            }

            var end = reader.ReadInt64(); // the header's size: it starts the file
            var objects = reader.ReadUInt32();
            reader.ReadUInt16(); // reserved
            for (; objects > 0 && file.Position < end; objects--)
            {
                var at = file.Position;
                var id = new Guid(reader.ReadBytes(16));
                var size = reader.ReadInt64();
                if (id == FilePropertiesObject)
                {
                    file.Position = at + PrerollOffset;
                    var milliseconds = reader.ReadUInt64();
                    return milliseconds <= int.MaxValue ? TimeSpan.FromMilliseconds(milliseconds) : null;
                }

                if (size < ObjectHeader)
                {
                    return null;
                }

                file.Position = at + size;
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null; // a file that ends inside its header reads short, which Guid and BinaryReader refuse
        }
    }
}
