using System;
using System.IO;
using System.Text;
using Unosquare.FFME.Common;

namespace VideoSplitJoiner.App.Media;

/// <summary>
/// T-305 — the FFME seek index <see cref="PreviewHeadSeek"/> switches on: empty, so FFME seeks as it always does, or one
/// entry that sends the seek to the file's first byte, from where FFME decodes forward to the target.
/// </summary>
public sealed class HeadSeekIndex
{
    // Before any timestamp a file can hold, so the demuxer's search ends at the first byte.
    private const long BeforeTheFile = long.MinValue / 4;

    private readonly VideoSeekIndexEntry _entry;

    /// <summary>Make the index of <paramref name="streamIndex"/>, the picture stream FFME plays; it starts empty.</summary>
    public HeadSeekIndex(int streamIndex)
    {
        // FFME gives no way to make an entry but to load one from its own text form, numbers in the current culture.
        var text = new StringBuilder()
            .AppendLine("FILE-SECTION-V01:VideoSeekIndex.Entries")
            .AppendLine("StreamIndex,MediaSource")
            .AppendLine($"{streamIndex},\"\"")
            .AppendLine("FILE-SECTION-V01:VideoSeekIndex.Entries")
            .AppendLine("StreamIndex,StreamTimeBaseNum,StreamTimeBaseDen,StartTime,PresentationTime,DecodingTime")
            .AppendLine($"{streamIndex},1,90000,0,{BeforeTheFile},{BeforeTheFile}");

        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(text.ToString()));
        Index = VideoSeekIndex.Load(bytes);
        _entry = Index.Entries[0];
        Index.Entries.Clear();
    }

    /// <summary>The index to hand FFME when it opens the file.</summary>
    public VideoSeekIndex Index { get; }

    /// <summary>
    /// True for the containers whose demuxer searches by decode time: transport and program streams, FFmpeg's
    /// <c>mpegts</c> and <c>mpeg</c>.
    /// </summary>
    public static bool IsNeeded(string? format) => format is "mpegts" or "mpeg";

    /// <summary>Switch the entry in or out. Not while a seek is running.</summary>
    public void ReadFromStart(bool on)
    {
        Index.Entries.Clear();
        if (on)
        {
            Index.Entries.Add(_entry);
        }
    }
}
