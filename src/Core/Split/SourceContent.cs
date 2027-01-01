using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;

namespace VideoSplitJoiner.Core.Split;

/// <summary>
/// How much of a file is there, held against what it states (T-415, T-425). A file cut off part way (a partial download, a
/// recording that stopped) still states its whole length, and where it stops between two packets ffmpeg reads what there is and
/// exits 0 without a word. A Join asks this of each clip (SPEC-003 I45), a cut of the source it cuts (SPEC-001 I90).
/// </summary>
internal static class SourceContent
{
    /// <summary>How long after zero a file's times may start with its header still taken for what it holds.</summary>
    private static readonly TimeSpan LateStart = TimeSpan.FromSeconds(1);

    /// <summary>What a file's packets reach, against what it states.</summary>
    /// <param name="CutByHeader">True when the file is shorter than its own header says (an AVI: its length is then what is there).</param>
    /// <param name="Stated">The source time the file says its picture and sound end at.</param>
    /// <param name="Reached">The source time its packets end at; null where it cannot be said.</param>
    /// <param name="Lost">How much less it holds than it states; null where it holds what it states.</param>
    public readonly record struct Held(bool CutByHeader, TimeSpan Stated, TimeSpan? Reached, TimeSpan? Lost);

    /// <summary>One range a cut was asked to write, in source times.</summary>
    /// <param name="Number">The part's number; null for the one kept part of a Bulk Cut row, which has none on screen.</param>
    /// <param name="From">Where it was asked to start.</param>
    /// <param name="To">Where it was asked to end; null runs to the file's end.</param>
    /// <param name="WritesTo">Where a lossless cut ends it, a keyframe; null for an Exact cut, which writes all there is.</param>
    public readonly record struct CutRange(int? Number, TimeSpan From, TimeSpan? To, TimeSpan? WritesTo = null);

    /// <summary>
    /// True for a container whose stated length can be more than it holds. A transport or program stream states none (the
    /// probe's is read from its own packets), and MXF's is what is there.
    /// </summary>
    public static bool StatesItsLength(string container) =>
        SplitArgsBuilder.IsMatroskaContainer(container) || SplitArgsBuilder.IsMovContainer(container)
        || container is "flv" or "avi" or "asf";

    /// <summary>
    /// How far short of a stated end a file's packets may stop with no word: a header's rounding, and the last picture of a
    /// file that states no length for it.
    /// </summary>
    public static TimeSpan ShortSlack(MediaInfo info)
    {
        var frames = JoinEngine.MainPicture(info)?.FrameRate is > 0 and var fps ? TimeSpan.FromSeconds(1.5 / fps) : TimeSpan.Zero;
        return frames > MediaProbe.ContentNear ? frames : MediaProbe.ContentNear;
    }

    /// <summary>Asks <paramref name="contents"/> where the packets of the file end, and holds that against what it states.</summary>
    public static async Task<Held> ReadAsync(IClipContentProbe contents, string path, MediaInfo info, CancellationToken ct)
    {
        var shorter = IsShorter(contents, path, info);
        var stated = StatedEnd(info);
        var reached = await contents.GetContentEndAsync(path, stated, ct).ConfigureAwait(false);
        TimeSpan? lost = null;
        if (reached is { } end && HeaderTells(contents, path, info, shorter))
        {
            lost = stated - end > ShortSlack(info) ? stated - end : null;
        }

        return new Held(shorter && !SplitArgsBuilder.IsMatroskaContainer(info.Container), stated, reached, lost);
    }

    private static bool IsShorter(IClipContentProbe contents, string path, MediaInfo info) =>
        (SplitArgsBuilder.IsMatroskaContainer(info.Container) || info.Container == "avi") && contents.IsShorterThanItsHeader(path);

    /// <summary>
    /// True where the file's stated end says what should be there. Where a file's times start late, its header may count from
    /// before them (the tail of a fragmented stream does), so it is not taken to say that anything is gone. A Matroska header's
    /// length also counts a subtitle that runs on: it tells where the file is shorter than it says it is, or where it was closed
    /// at this size (a download filled out with zeros) and has no subtitle to explain it.
    /// </summary>
    private static bool HeaderTells(IClipContentProbe contents, string path, MediaInfo info, bool shorter) =>
        SplitArgsBuilder.IsMatroskaContainer(info.Container)
            ? shorter || (info.StartTime <= LateStart && !HasSubtitle(info) && contents.StatesItsSize(path))
            : info.StartTime <= LateStart;

    /// <summary>
    /// What a cut says where the source holds less than the ranges it was asked for (T-425, SPEC-001 I90), or null. Nothing is
    /// said of a file that holds what it states, whose stated length is not asked about or cannot tell what is gone, or whose
    /// video is put together from pieces (T-349), where packet times run over one another. Nor of an ASF file: its header counts
    /// a late start on top of its end, so a whole one states more than its packets reach. It is a note and never fails a cut:
    /// only the caller's own cancellation gets out.
    /// </summary>
    public static async Task<string?> ShortCutNoteAsync(
        IClipContentProbe? contents, string path, MediaInfo info, IReadOnlyList<CutRange> parts, CancellationToken ct)
    {
        if (contents is null || info.Duration <= TimeSpan.Zero || !StatesItsLength(info.Container) || info.Container == "asf")
        {
            return null;
        }

        Held held;
        try
        {
            if (contents is IEditPiecesProbe pieces && SplitArgsBuilder.IsMovContainer(info.Container) && pieces.HasSeveralPieces(path))
            {
                return null;
            }

            // Asked first: where the header tells nothing, the file is not read for it.
            if (!HeaderTells(contents, path, info, IsShorter(contents, path, info)))
            {
                return null;
            }

            held = await ReadAsync(contents, path, info, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }

        if (held.Lost is null || held.Reached is not { } reached)
        {
            return null;
        }

        var slack = ShortSlack(info);
        var missing = new List<(int? Number, TimeSpan Amount)>();
        foreach (var part in parts)
        {
            var end = part.To is { } to && to < held.Stated ? to : held.Stated;
            if (end - reached <= slack || end <= part.From)
            {
                continue; // the file holds the range
            }

            var written = part.WritesTo is { } keyframe && keyframe < reached ? keyframe : reached;
            missing.Add((part.Number, end - (written > part.From ? written : part.From)));
        }

        if (missing.Count == 0)
        {
            return null;
        }

        var said = missing.Count == 1
            ? $"{(missing[0].Number is { } one ? $"part {one}" : "the kept part")} is about {MediaFormat.FormatAmount(missing[0].Amount)} shorter than asked."
            : $"parts {string.Join(", ", missing.SkipLast(1).Select(m => m.Number))} and {missing[^1].Number} are shorter than asked.";
        return $"The video holds footage only up to {MediaFormat.FormatAmount(reached - info.TimelineStart)} of the "
            + $"{MediaFormat.FormatAmount(held.Stated - info.TimelineStart)} it states, so it may be cut off or damaged: {said}";
    }

    /// <summary>
    /// The source time the file itself says its picture and sound end at. Not always where a join places the next clip, the
    /// format start plus the format duration. A Matroska or FLV header's figure is that end time where the file starts a little
    /// after zero (T-302). An MP4's counts its subtitle, data and chapter tracks too, so there it is the longest of the picture
    /// and sound tracks.
    /// </summary>
    private static TimeSpan StatedEnd(MediaInfo info)
    {
        var placed = info.StartTime + info.Duration;
        if (SplitArgsBuilder.IsMovContainer(info.Container))
        {
            var tracks = info.VideoStreams.Where(v => !v.IsCoverPicture)
                .Concat(info.AudioStreams)
                .Where(s => s.Duration is not null)
                .Select(s => (s.StartTime ?? info.StartTime) + s.Duration!.Value)
                .ToList();
            return tracks.Count > 0 && tracks.Max() < placed ? tracks.Max() : placed;
        }

        var statesItsEnd = SplitArgsBuilder.IsMatroskaContainer(info.Container) || info.Container == "flv";
        return statesItsEnd && info.StartTime > TimeSpan.Zero && info.StartTime < info.Duration ? info.Duration : placed;
    }

    private static bool HasSubtitle(MediaInfo info) =>
        info.OtherTracks?.Any(track => string.Equals(track.Type, "subtitle", StringComparison.OrdinalIgnoreCase)) == true;
}
