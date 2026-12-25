using System.Globalization;
using System.Text.Json;
using VideoSplitJoiner.Core.Ffmpeg;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-371 (SPEC-001 I82): what a lossless part from the keyframe K to the keyframe E holds. Picture: the source's frames shown in
/// [K, E), by md5 (an open GOP also E). Sound, every track: the source's own packets from 2 ms before K to 2 ms before E, in order,
/// none hidden. Subtitles: each one that starts in [K, E). All at their own time from W = K − 2 ms (the file's start for a first
/// part), and the file is as long as the later of the picture's and the sound's end.
/// </summary>
internal static class LosslessPartOracle
{
    internal sealed record Packet(string Kind, int Stream, double? Pts, double Duration, bool Discard, string Hash);

    internal sealed record Media(double Start, double Duration, IReadOnlyList<Packet> Packets, IReadOnlyList<LosslessBoundary.Frame> Frames)
    {
        public IEnumerable<IGrouping<int, Packet>> Tracks(string kind) => Packets.Where(p => p.Kind == kind).GroupBy(p => p.Stream).OrderBy(g => g.Key);
    }

    private static FfmpegBinaryLocator Locator() => new(
        ffmpegOverride: FfmpegTestBinaries.FfmpegRequired, ffprobeOverride: FfmpegTestBinaries.FfprobeRequired);

    public static async Task<Media> ReadAsync(string path, string workDir)
    {
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(
            FfmpegArgs.ForFfprobe()
                .Raw("-v", "error", "-show_data_hash", "md5", "-show_packets", "-show_format")
                .Raw("-show_entries", "packet=codec_type,stream_index,pts_time,duration_time,flags,data_hash:format=start_time,duration")
                .Raw("-print_format", "json")
                .Input(path));
        using var doc = JsonDocument.Parse(json);
        var format = doc.RootElement.GetProperty("format");
        var packets = doc.RootElement.GetProperty("packets").EnumerateArray().Select(p => new Packet(
            p.GetProperty("codec_type").GetString()!,
            p.GetProperty("stream_index").GetInt32(),
            Number(p, "pts_time"),
            Number(p, "duration_time") ?? 0,
            p.TryGetProperty("flags", out var f) && f.GetString()!.Contains('D'),
            p.TryGetProperty("data_hash", out var h) ? h.GetString()! : string.Empty)).ToList();
        var frames = await LosslessBoundary.FramesAsync(path, workDir);
        return new Media(Number(format, "start_time") ?? 0, Number(format, "duration") ?? 0, packets, frames);
    }

    private static double? Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    /// <summary>Everything that is wrong with <paramref name="part"/> as the part [<paramref name="start"/>, <paramref name="end"/>) of <paramref name="source"/>.</summary>
    public static IReadOnlyList<string> Check(Media source, Media part, TimeSpan? start, TimeSpan? end, bool keepsEnd = false)
    {
        const double eps = 1e-6;
        var wrong = new List<string>();
        var k = start?.TotalSeconds ?? double.NegativeInfinity;
        var e = end?.TotalSeconds ?? double.PositiveInfinity;
        var zero = start is null ? source.Start : k - 0.002;
        var half = LosslessBoundary.HalfFrame(source.Frames);

        var expected = source.Frames.Where(f => f.Seconds >= k - half && (f.Seconds < e - half || (keepsEnd && f.Seconds < e + half))).ToList();
        if (!part.Frames.Select(f => f.Hash).SequenceEqual(expected.Select(f => f.Hash)))
        {
            var first = part.Frames.Count > 0 ? LosslessBoundary.Describe(source.Frames, part.Frames[0].Hash) : "none";
            var last = part.Frames.Count > 0 ? LosslessBoundary.Describe(source.Frames, part.Frames[^1].Hash) : "none";
            wrong.Add($"picture: {part.Frames.Count} frames for {expected.Count}, {first} .. {last}");
        }
        else if (expected.Count > 0 && Math.Abs(part.Frames[0].Seconds - (expected[0].Seconds - zero)) > 0.0025) // at a timescale of 24 or 30 the 2 ms of W round away
        {
            wrong.Add($"picture starts at {part.Frames[0].Seconds:0.######}, wanted {expected[0].Seconds - zero:0.######}");
        }

        // The picture only, the video stream with the most packets: a cover picture is a video stream whose one packet has no time.
        var picture = part.Packets.Where(p => p.Kind == "video").GroupBy(p => p.Stream)
            .OrderByDescending(g => g.Count()).Select(g => g.Key).DefaultIfEmpty(-1).First();
        if (part.Packets.Any(p => p.Kind == "video" && p.Stream == picture && p.Pts is null))
        {
            wrong.Add("a picture packet has no time");
        }

        var soundEnd = 0.0;
        var tracks = source.Tracks("audio")
            .Select(t => t.Where(p => p.Pts >= k - 0.002 - eps && p.Pts < e - 0.002 - eps).ToList())
            .Where(t => t.Count > 0).ToList();
        var written = part.Tracks("audio").Select(t => t.ToList()).ToList();
        if (tracks.Count != written.Count)
        {
            wrong.Add($"sound: {written.Count} tracks for {tracks.Count}");
        }

        for (var i = 0; i < Math.Min(tracks.Count, written.Count); i++)
        {
            var want = tracks[i];
            var got = written[i];
            soundEnd = Math.Max(soundEnd, want[^1].Pts!.Value + want[^1].Duration - zero);
            if (!got.Select(p => p.Hash).SequenceEqual(want.Select(p => p.Hash)))
            {
                wrong.Add($"sound {i}: {got.Count} packets for {want.Count} (first at {got[0].Pts - 0:0.###}, source index {IndexOf(source, got[0].Hash):0.###})");
                continue;
            }

            if (start is not null && got.Any(p => p.Discard || p.Pts < -0.003))
            {
                wrong.Add($"sound {i}: {got.Count(p => p.Discard || p.Pts < -0.003)} packets hidden");
            }

            var drift = got.Zip(want, (a, b) => Math.Abs(a.Pts!.Value - (b.Pts!.Value - zero))).Max();
            if (drift > 0.0025)
            {
                wrong.Add($"sound {i}: {drift:0.######} s out of its place (starts at {got[0].Pts:0.######}, wanted {want[0].Pts - zero:0.######})");
            }
        }

        var subtitles = source.Packets.Where(p => p.Kind == "subtitle" && p.Pts >= k - eps && p.Pts < e - eps && p.Duration > 0).ToList();
        var shown = part.Packets.Where(p => p.Kind == "subtitle" && p.Duration > 0).ToList();
        // An MP4 subtitle track fills its gaps with empty samples: only the source's own texts are compared.
        var texts = source.Packets.Where(p => p.Kind == "subtitle").Select(p => p.Hash).ToHashSet();
        var empty = source.Packets.Where(p => p.Kind == "subtitle").GroupBy(p => p.Hash).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        subtitles = subtitles.Where(p => !empty.Contains(p.Hash)).ToList();
        shown = shown.Where(p => texts.Contains(p.Hash) && !empty.Contains(p.Hash)).ToList();
        if (!shown.Select(p => p.Hash).SequenceEqual(subtitles.Select(p => p.Hash)))
        {
            wrong.Add($"subtitles: {shown.Count} for {subtitles.Count}");
        }
        else if (shown.Zip(subtitles, (a, b) => Math.Abs(a.Pts!.Value - (b.Pts!.Value - zero))).Any(d => d > 0.0025))
        {
            wrong.Add($"subtitles out of their place: first at {shown[0].Pts:0.###}, wanted {subtitles[0].Pts - zero:0.###}");
        }

        if (expected.Count > 0 && start is not null)
        {
            // A last picture is not shown past the end of the file, however far apart the pictures are.
            var videoEnd = Math.Min(expected[^1].Seconds + (2 * half), source.Start + source.Duration) - zero;
            var want = Math.Max(Math.Max(videoEnd, soundEnd), subtitles.Count > 0 ? subtitles.Max(p => p.Pts!.Value + p.Duration - zero) : 0);
            if (part.Duration > want + 0.1 || (tracks.Count > 0 && part.Duration < want - 0.1))
            {
                wrong.Add($"length {part.Duration:0.###} s for {want:0.###} s");
            }
        }

        return wrong;
    }

    private static double IndexOf(Media source, string hash) => source.Packets.FirstOrDefault(p => p.Hash == hash)?.Pts ?? double.NaN;
}
