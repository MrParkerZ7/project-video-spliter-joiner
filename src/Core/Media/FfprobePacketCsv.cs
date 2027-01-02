namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// T-212: one packet of the whole-file scan from one line of ffprobe's CSV, <c>packet,pts_time,dts_time,flags</c>, so that the
/// output is parsed as it arrives and never held whole. ffprobe writes a time it does not have as <c>N/A</c> (its JSON leaves
/// it out), and puts the side data of a transport stream's packet after the flags.
/// </summary>
internal static class FfprobePacketCsv
{
    private const string Section = "packet,";

    /// <summary>The packet <paramref name="line"/> states, or null when it is not a packet's line.</summary>
    public static FfprobePacket? Parse(string line)
    {
        if (!line.StartsWith(Section, StringComparison.Ordinal))
        {
            return null;
        }

        var rest = line.AsSpan(Section.Length);
        var pts = Time(Next(ref rest));
        var dts = Time(Next(ref rest));
        return new FfprobePacket { PtsTime = pts, DtsTime = dts, Flags = Flags(Next(ref rest)) };
    }

    private static ReadOnlySpan<char> Next(ref ReadOnlySpan<char> rest)
    {
        var comma = rest.IndexOf(',');
        var field = comma < 0 ? rest : rest[..comma];
        rest = comma < 0 ? default : rest[(comma + 1)..];
        return field;
    }

    private static string? Time(ReadOnlySpan<char> field) => field.IsEmpty || field is "N/A" ? null : field.ToString();

    // The two that nearly every packet has are shared, not made again for each.
    private static string Flags(ReadOnlySpan<char> field) => field switch
    {
        "K__" => "K__",
        "___" => "___",
        _ => field.ToString(),
    };
}
