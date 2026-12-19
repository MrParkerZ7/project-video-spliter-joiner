using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Unosquare.FFME.Common;
using VideoSplitJoiner.Core.Media;

namespace VideoSplitJoiner.App.Media;

/// <summary>
/// T-305 — the FFME seek index of a transport or program stream. Switched on by <see cref="PreviewHeadSeek"/>, it is one
/// entry that sends the seek to the file's first byte, from where FFME decodes forward to the target. Switched off it is
/// empty, so FFME seeks as it always does, or (T-311) it names every keyframe, so a seek starts decoding on one.
/// </summary>
public sealed class HeadSeekIndex
{
    // Before any timestamp a file can hold, so the demuxer's search ends at the first byte.
    private const long BeforeTheFile = long.MinValue / 4;

    private readonly int _streamIndex;
    private readonly VideoSeekIndexEntry _entry;

    // T-311: what the index holds while it is off.
    private List<VideoSeekIndexEntry> _keyframes = new();
    private bool _fromStart;

    /// <summary>Make the index of <paramref name="streamIndex"/>, the picture stream FFME plays; it starts empty.</summary>
    public HeadSeekIndex(int streamIndex)
    {
        _streamIndex = streamIndex;
        Index = Load(new[] { (TimeSpan.Zero, BeforeTheFile) });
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
        _fromStart = on;
        Fill();
    }

    /// <summary>
    /// T-311 — name every keyframe, in presentation order. FFME takes the last one at or before its target and seeks to the
    /// entry's presentation time, and these demuxers search by decoding time, so that is what each entry carries there.
    /// Not while a seek is running.
    /// </summary>
    public void UseKeyframes(IReadOnlyList<KeyframeSeekPoint> keyframes)
    {
        ArgumentNullException.ThrowIfNull(keyframes);
        _keyframes = Load(keyframes.Select(k => (k.Presentation, Stamp(k.Decoding)))).Entries.ToList();
        Fill();
    }

    // The demuxer's own clock, 90 kHz for both kinds of stream.
    private static long Stamp(TimeSpan time) => (long)Math.Round(time.TotalSeconds * 90000);

    private void Fill()
    {
        Index.Entries.Clear();
        if (_fromStart)
        {
            Index.Entries.Add(_entry);
        }
        else
        {
            Index.Entries.AddRange(_keyframes);
        }
    }

    // FFME gives no way to make an entry but to load one from its own text form, numbers in the current culture.
    private VideoSeekIndex Load(IEnumerable<(TimeSpan Start, long Stamp)> entries)
    {
        var text = new StringBuilder()
            .AppendLine("FILE-SECTION-V01:VideoSeekIndex.Entries")
            .AppendLine("StreamIndex,MediaSource")
            .AppendLine($"{_streamIndex},\"\"")
            .AppendLine("FILE-SECTION-V01:VideoSeekIndex.Entries")
            .AppendLine("StreamIndex,StreamTimeBaseNum,StreamTimeBaseDen,StartTime,PresentationTime,DecodingTime");
        foreach (var (start, stamp) in entries)
        {
            text.AppendLine($"{_streamIndex},1,90000,{start.Ticks},{stamp},{stamp}");
        }

        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(text.ToString()));
        return VideoSeekIndex.Load(bytes);
    }
}
