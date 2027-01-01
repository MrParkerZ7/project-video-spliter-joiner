using System.Globalization;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Split;

namespace VideoSplitJoiner.Core.Join;

/// <summary>
/// The second copy of a picture at a joint, which the join leaves out (T-393): the keyframe packet <paramref name="Position"/> bytes
/// into its own clip that lands within <paramref name="Within"/> of <paramref name="At"/>. <paramref name="At"/> is counted from the
/// first packet of the picture in the result: ffmpeg moves every time of a join up by whatever the first clip holds before zero
/// (hidden footage, the sound's priming), and that packet moves with them.
/// </summary>
public sealed record RepeatedPicture(long Position, TimeSpan At, TimeSpan Within);

/// <summary>
/// A picture a clip hides at its end that the join still reads, and leaves out (T-394): the packet <paramref name="Position"/> bytes
/// into that clip that lands within <paramref name="Within"/> of <paramref name="At"/>, counted as <see cref="RepeatedPicture.At"/>
/// is. The join names these in the order the pictures are read, and each is left out once: a later clip can hold shown pictures
/// at the same position and even the same time, as the second half of one video does that only edit lists cut.
/// </summary>
public sealed record LeftOutPicture(long Position, TimeSpan At, TimeSpan Within);

/// <summary>
/// The SINGLE choke-point that builds the ffmpeg command the join engine runs, plus the
/// concat-list-file rendering it depends on. The INVARIANT is that join is pure stream-copy
/// (<c>-c copy</c>) via the concat demuxer, never a re-encode — factored out so a unit test
/// can inspect the produced token list and assert <c>copy</c> is present and no encoder token
/// leaks in.
/// </summary>
public static class JoinArgsBuilder
{
    /// <summary>
    /// Encoder-ish tokens that must NEVER appear in a join invocation. Mirrors the split-side
    /// forbidden set: used both to assert the invariant on any produced token list and to catch
    /// an accidental re-encode leak.
    /// </summary>
    public static readonly IReadOnlyList<string> ForbiddenEncoderTokens = new[]
    {
        "-c:v", "-c:a", "-vcodec", "-acodec", "-codec:v", "-codec:a",
        "-crf", "-preset", "-b:v", "-b:a", "-qp", "-x264-params", "-x265-params",
        "libx264", "libx265", "h264", "hevc", "aac", "libmp3lame", "mpeg4", "vp9", "libvpx",
        "-filter:v", "-filter:a", "-vf", "-af", "-filter_complex",
    };

    /// <summary>
    /// Build the concat-demuxer stream-copy command:
    /// <c>-y -f concat -safe 0 -i &lt;listFile&gt; -map 0 -c copy &lt;out&gt;</c>.
    /// The list file is a temp file of <c>file '&lt;abs-path&gt;'</c> lines (see
    /// <see cref="RenderConcatList"/>); <c>-safe 0</c> allows the absolute paths it holds.
    /// <paramref name="ignoreUnknown"/> (T-353) adds <c>-ignore_unknown</c>: a track of no known codec is left out in place of
    /// stopping the join.
    /// <paramref name="tracks"/> (T-388), when given, are the tracks of the first clip to copy, each as <c>-map 0:N</c> in place of
    /// <c>-map 0</c>: a track that only a later clip has is then in no output.
    /// <paramref name="keepTimes"/> (T-355) adds <c>-copyts</c>: the list's times are written as they are, not moved to start at
    /// zero, so what the first clip hides before zero stays hidden behind the output's own edit list.
    /// <paramref name="repeated"/> (T-393), when it holds any, are packets of the picture to leave out, by ffmpeg's <c>noise</c>
    /// bitstream filter on the video stream <paramref name="pictureOrdinal"/> of the output; nothing else is filtered.
    /// <paramref name="hidden"/> (T-394), when it holds any, are pictures to leave out by the same filter.
    /// <paramref name="filterFile"/> (T-394), when given, is a file holding <see cref="DropFilter"/>'s text, which the command then
    /// reads in place of carrying it: one too long for a command line.
    /// <paramref name="keepLeading"/> (T-414) adds <c>-copyinkf:v</c>: the pictures ahead of the first keyframe are copied too.
    /// Without it ffmpeg leaves them out, and it only ever meets such pictures at the start of the first clip.
    /// <paramref name="workOutTimes"/> (T-444) adds <c>-fflags +genpts</c>: where a clip is an MPEG program stream
    /// (<see cref="Media.ProgramStream"/>), the packets that state no presentation time are given one.
    /// </summary>
    public static FfmpegArgs ConcatCopy(
        string listFilePath, string outputPath, bool ignoreUnknown = false, IReadOnlyList<int>? tracks = null,
        bool keepTimes = false, IReadOnlyList<RepeatedPicture>? repeated = null, int pictureOrdinal = 0,
        IReadOnlyList<LeftOutPicture>? hidden = null, string? filterFile = null, bool keepLeading = false, bool workOutTimes = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(listFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var args = FfmpegArgs.ForFfmpeg()
            .Raw("-y");
        if (workOutTimes)
        {
            args.Raw("-fflags", "+genpts");
        }

        args.Raw("-f", "concat")
            .Raw("-safe", "0")
            .Input(listFilePath);
        if (tracks is null)
        {
            args.Raw("-map", "0");
        }
        else
        {
            foreach (var track in tracks)
            {
                args.Raw("-map", "0:" + track.ToString(CultureInfo.InvariantCulture));
            }
        }

        if (ignoreUnknown)
        {
            args.Raw("-ignore_unknown");
        }

        if (keepTimes)
        {
            args.Raw("-copyts");
        }

        args.Raw("-c", "copy");
        if (keepLeading)
        {
            args.Raw("-copyinkf:v");
        }

        if (DropFilter(repeated, hidden) is { } filter)
        {
            var option = "bsf:v:" + pictureOrdinal.ToString(CultureInfo.InvariantCulture);
            if (filterFile is null)
            {
                args.Raw("-" + option, filter);
            }
            else
            {
                args.Raw("-/" + option, filterFile); // ffmpeg reads the option's value from the file
            }
        }

        return args.Output(outputPath);
    }

    /// <summary>
    /// The <c>noise</c> filter that drops the named packets and passes every other packet as it is; null when none is named.
    /// </summary>
    public static string? DropFilter(IReadOnlyList<RepeatedPicture>? repeated, IReadOnlyList<LeftOutPicture>? hidden)
    {
        static string Seconds(TimeSpan time) => time.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture);

        // Commas are escaped: an unescaped one ends the filter. startpts is the stream's first packet.
        static string Packet(long position, TimeSpan at, TimeSpan within) => string.Create(
            CultureInfo.InvariantCulture,
            $@"eq(pos\,{position})*between((pts-startpts)*tb\,{Seconds(at - within)}\,{Seconds(at + within)})");

        var drops = new List<string>();
        if (repeated is { Count: > 0 })
        {
            drops.Add("key*(" + AnyOf(repeated.Select(r => Packet(r.Position, r.At, r.Within)).ToList()) + ")");
        }

        if (hidden is { Count: > 0 })
        {
            // One picture is looked for at a time, the next once it has passed: register 0 counts those left out. Past the last
            // one nothing is looked for.
            var terms = hidden.Select(h => Packet(h.Position, h.At, h.Within)).Append("0").ToList();
            drops.Add($@"if({Numbered(terms, 0, terms.Count)}\,st(0\,ld(0)+1))");
        }

        return drops.Count == 0 ? null : "noise=drop=" + string.Join("+", drops);
    }

    /// <summary>
    /// The term register 0 counts to, among those from <paramref name="from"/> up to <paramref name="to"/>. ffmpeg evaluates only
    /// the branch an <c>if</c> takes, so a packet costs a few steps however many terms there are.
    /// </summary>
    private static string Numbered(IReadOnlyList<string> terms, int from, int to)
    {
        if (to - from == 1)
        {
            return terms[from];
        }

        var half = from + ((to - from) / 2);
        return $@"if(lt(ld(0)\,{half})\,{Numbered(terms, from, half)}\,{Numbered(terms, half, to)})";
    }

    /// <summary>How many terms of a sum stand side by side in the filter.</summary>
    private const int TermsAbreast = 32;

    /// <summary>
    /// The sum of the terms, in brackets of halves where there are many: ffmpeg's expression parser refuses a chain of about a
    /// hundred.
    /// </summary>
    private static string AnyOf(IReadOnlyList<string> terms)
    {
        if (terms.Count <= TermsAbreast)
        {
            return string.Join("+", terms);
        }

        var half = terms.Count / 2;
        return "(" + AnyOf(terms.Take(half).ToList()) + ")+(" + AnyOf(terms.Skip(half).ToList()) + ")";
    }

    /// <summary>
    /// Render the concat demuxer list-file body for the given inputs, one
    /// <c>file '&lt;absolute-path&gt;'</c> line per input, in order. Paths are made absolute; a
    /// single-quote inside a path is escaped the concat-demuxer way — close the quote, emit an
    /// escaped quote, reopen — e.g. <c>a'b</c> → <c>'a'\''b'</c>. Lines are joined with <c>\n</c>.
    /// <paramref name="inpoints"/> (T-347), one per input when given, adds an <c>inpoint</c> line under each input that has one:
    /// the time of a source that the concat demuxer starts that clip at. <paramref name="lengths"/> (T-380), likewise, adds a
    /// <c>duration</c> line: how long that clip is, for a file whose header states another length. The demuxer places the next clip by it.
    /// <paramref name="outpoints"/> (T-394), likewise, adds an <c>outpoint</c> line: the decoding time the demuxer stops reading that
    /// clip at.
    /// </summary>
    public static string RenderConcatList(
        IReadOnlyList<string> inputPaths, IReadOnlyList<TimeSpan?>? inpoints = null, IReadOnlyList<TimeSpan?>? lengths = null,
        IReadOnlyList<TimeSpan?>? outpoints = null)
    {
        ArgumentNullException.ThrowIfNull(inputPaths);

        var lines = new List<string>(inputPaths.Count);
        for (var i = 0; i < inputPaths.Count; i++)
        {
            var abs = Path.GetFullPath(inputPaths[i]);
            lines.Add($"file {QuoteConcatPath(abs)}");
            if (inpoints?[i] is { } inpoint)
            {
                lines.Add($"inpoint {SplitPlanner.ToFfmpegSeconds(inpoint)}");
            }

            if (outpoints?[i] is { } outpoint)
            {
                lines.Add($"outpoint {SplitPlanner.ToFfmpegSeconds(outpoint)}");
            }

            if (lengths?[i] is { } length)
            {
                lines.Add($"duration {SplitPlanner.ToFfmpegSeconds(length)}");
            }
        }

        return string.Join("\n", lines) + "\n";
    }

    /// <summary>
    /// Single-quote a path for a concat list line, escaping embedded single quotes as
    /// <c>'\''</c> (end quote, literal escaped quote, start quote — the standard shell-style
    /// escape the concat demuxer understands).
    /// </summary>
    internal static string QuoteConcatPath(string path)
    {
        var escaped = path.Replace("'", "'\\''", StringComparison.Ordinal);
        return "'" + escaped + "'";
    }

    /// <summary>
    /// True if the token list satisfies the join invariant: it contains a bare <c>copy</c>
    /// token AND none of <see cref="ForbiddenEncoderTokens"/>. The engine asserts this on the
    /// built command before launching; tests assert it on the built args directly.
    /// </summary>
    public static bool SatisfiesCopyInvariant(IReadOnlyList<string> tokens)
    {
        ArgumentNullException.ThrowIfNull(tokens);

        var hasCopy = tokens.Any(t => string.Equals(t, "copy", StringComparison.Ordinal));
        if (!hasCopy)
        {
            return false;
        }

        foreach (var token in tokens)
        {
            foreach (var forbidden in ForbiddenEncoderTokens)
            {
                if (string.Equals(token, forbidden, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }
}
