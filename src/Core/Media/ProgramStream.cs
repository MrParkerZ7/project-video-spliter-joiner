using System;
using System.IO;
using VideoSplitJoiner.Core.Ffmpeg;

namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// T-321 (SPEC-004 I52) — an MPEG program stream (<c>.mpg</c>, <c>.vob</c>) gives only some of its packets a presentation
/// time: one for the first picture that starts in each pack. A keyframe packet with none was listed at its decoding time,
/// which is earlier than the time the picture is shown (0.1 s with two B-frames at 30 fps), and ffmpeg's segment muxer
/// cuts on no packet without one, so a split into all its parts failed. <c>-fflags +genpts</c> has the demuxer work the
/// missing times out from the decoding times of the pictures that follow; a time the file does give is kept.
/// </summary>
internal static class ProgramStream
{
    // The pack header's start code: the first four bytes of a program stream.
    private static readonly byte[] PackStart = { 0x00, 0x00, 0x01, 0xBA };

    /// <summary>True when the file at <paramref name="path"/> starts with a pack header. False for any file that cannot be read.</summary>
    public static bool Is(string path) => IsHead(Head(path));

    /// <summary>
    /// A program stream by its pack header, or by ffprobe's name for it (<c>mpeg</c>), which a piece cut out of one keeps (T-445).
    /// </summary>
    public static bool Is(string path, string container) => container == "mpeg" || Is(path);

    /// <summary>True when <paramref name="head"/>, a file's first four bytes, is a pack header.</summary>
    internal static bool IsHead(byte[] head) => head.AsSpan().SequenceEqual(PackStart);

    /// <summary>The file's first four bytes, or none when it is shorter or cannot be read.</summary>
    internal static byte[] Head(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[4];
            return file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length ? head : Array.Empty<byte>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Array.Empty<byte>();
        }
    }

    /// <summary>
    /// Before the <c>-i</c> of <paramref name="path"/>: every packet of a program stream is given a presentation time.
    /// Every other file's arguments are left as they were.
    /// </summary>
    public static FfmpegArgs WithPresentationTimes(this FfmpegArgs args, string path) =>
        Is(path) ? args.Raw("-fflags", "+genpts") : args;
}
