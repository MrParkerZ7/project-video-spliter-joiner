using System.Globalization;
using System.Text.RegularExpressions;

namespace VideoSplitJoiner.Core.Ffmpeg;

/// <summary>
/// Outcome of an ffmpeg run. Returned for ANY exit code — a non-zero exit is a
/// normal, expected result for ffmpeg (bad input, unsupported codec, etc.), not an
/// exception. Carries the tail of stderr for diagnostics.
/// </summary>
public sealed record FfmpegResult(int ExitCode, IReadOnlyList<string> StdErrTail)
{
    // T-412: the line of ffmpeg's demuxer thread, behind its log context ("[in#0/concat @ 0x1f] "). Only a line so opened counts:
    // the same words in a file's metadata are printed indented, with no context.
    private static readonly Regex DemuxError = new(@"^\[[^\]]*\]\s*Error during demuxing:", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // T-415: what the demuxers say of a file that stops short without a failed read: inside a packet ("partial file" from MP4,
    // a packet marked corrupt) or, for Matroska, anywhere ("File ended prematurely"). Behind a log context, as above.
    private static readonly Regex StoppedShort = new(
        @"^\[[^\]]*\]\s*(?:stream \d+, offset 0x[0-9a-fA-F]+: partial file|corrupt input packet in stream \d+|Packet corrupt \(stream = \d+|File ended prematurely)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex StatusTime = new(
        @"\btime=\s*(?<h>\d+):(?<m>\d{1,2}):(?<s>\d{1,2}(?:\.\d+)?)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // The last status line ("frame=    0 fps=0.0 q=-1.0 Lsize=...") and the closing summary ("video:0KiB audio:16KiB ...").
    private static readonly Regex FrameCount = new(@"^\s*frame=\s*(?<n>\d+)\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex VideoSize = new(@"\bvideo:\s*(?<n>\d+)\s*[kK]i?B\b", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>True when ffmpeg exited 0.</summary>
    public bool Success => ExitCode == 0;

    /// <summary>
    /// T-412: true when ffmpeg says reading an input failed. It takes that input as ended, writes what it has and still exits 0.
    /// </summary>
    public bool InputFailed => StdErrTail.Any(line => DemuxError.IsMatch(line));

    /// <summary>
    /// T-415: true when ffmpeg says it may not have read an input to its end: a failed read, or a file that stops inside a
    /// packet or before its container does. It can still have written all that was asked, so it is a reason to look.
    /// </summary>
    public bool InputMayBeShort => InputFailed || StdErrTail.Any(line => StoppedShort.IsMatch(line));

    /// <summary>T-412: how far the output got, by the last <c>time=</c> of the run's status lines; null where there is none.</summary>
    public TimeSpan? ReachedTime
    {
        get
        {
            for (var i = StdErrTail.Count - 1; i >= 0; i--)
            {
                var match = StatusTime.Match(StdErrTail[i]);
                if (match.Success)
                {
                    return new TimeSpan(int.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture), 0)
                        + TimeSpan.FromSeconds(double.Parse(match.Groups["s"].Value, CultureInfo.InvariantCulture));
                }
            }

            return null;
        }
    }

    /// <summary>The captured stderr tail joined into a single newline-delimited string.</summary>
    public string StdErrText => string.Join(Environment.NewLine, StdErrTail);

    /// <summary>
    /// T-245: true when ffmpeg says the finished run wrote no picture: its last <c>frame=</c> count, the packets of the output's first
    /// video stream, is 0. ffmpeg exits 0 for such a run and leaves a file of about 1 kB. When that first stream is a cover picture
    /// (<paramref name="firstVideoIsCover"/>) the count is the cover's, so the closing summary must put the size of all video at 0 too.
    /// False when the line it needs is missing: only what ffmpeg said counts.
    /// </summary>
    public bool WroteNoVideo(bool firstVideoIsCover = false) =>
        LastNumber(FrameCount) == 0 && (!firstVideoIsCover || LastNumber(VideoSize) == 0);

    private long? LastNumber(Regex pattern)
    {
        for (var i = StdErrTail.Count - 1; i >= 0; i--)
        {
            var match = pattern.Match(StdErrTail[i]);
            if (match.Success && long.TryParse(match.Groups["n"].Value, out var number))
            {
                return number;
            }
        }

        return null;
    }
}
