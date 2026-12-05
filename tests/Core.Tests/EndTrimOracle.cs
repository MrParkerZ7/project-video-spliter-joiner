using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-280 (SPEC-001 I71 / I75): the result an end-only Exact cut of an MP4 or QuickTime source from the keyframe K to the end E must
/// give, measured on the file itself and never on the code under test. The rules are the ticket's oracle:
/// <list type="number">
/// <item><b>Picture:</b> every source frame shown in [K, E), equal by <c>framemd5</c>, in order from K, across every GOP the cut spans;
/// besides them only frames shown at or after E that decode before E, at most <c>has_b_frames</c> of them (T-220's overrun); never a
/// frame of a GOP that starts at or after E (in an open GOP, not that GOP's leading pictures either: they need its keyframe). A
/// frame's GOP is the last keyframe before it in DECODING order.</item>
/// <item><b>Sound:</b> from K to E, as shown (ffprobe's defaults) and as stored (<c>-ignore_editlist 1</c>), within one audio frame
/// (1024 / sample rate) at each end; the packets are the source's own (per-packet MD5), consecutive from the first at or after K. The seek
/// starts 2 ms before K (T-280 review rounds 1 and 2), so the file's origin is K less 2 ms and the keyframe sits up to 2 ms in: every
/// check that measures from that origin (the first packet, the sound's end, the picture's end, the container) allows the lead plus one
/// tick of the source's video time base (<see cref="LeadAllowance"/>). That cannot hide an extra frame or packet: 2 ms and a tick (at
/// most 1.7 ms, at a 600 timescale) is under any frame interval up to 240 fps (4.2 ms) and under any audio packet (an AAC frame is 21 ms
/// or more).</item>
/// <item><b>Start:</b> the picture's and the sound's <c>start_time</c> within one audio frame of 0 (ffprobe's defaults).</item>
/// <item><b>Length:</b> the container's duration is the later of the sound's end and the picture's end within 1 ms; with no sound, the
/// container ends at the picture's end within one frame interval. The picture ends no later than the end (presentation time plus its
/// packet's duration) of the last frame rule 1 allows: a frame shown before E, or one past E decoded before E, of a GOP that starts
/// before E. (The ticket's bound, E - K plus <c>has_b_frames</c> + 1 frame intervals, does not hold for an end in the first frames
/// after an anchor of an x264 <c>-bf 3</c> source: the next P-frame, decoded before E, is shown up to 5 intervals after the keyframe.
/// T-280's Build log, contract-change.)</item>
/// </list>
/// Every read goes through the app's own runners with typed <see cref="FfmpegArgs"/>; the media is synthetic.
/// </summary>
internal static class EndTrimOracle
{
    /// <summary>A source video packet, in decoding order: presentation and decoding time, and whether it is a keyframe.</summary>
    internal readonly record struct Packet(double Pts, double Dts, double Duration, bool Key);

    /// <summary>A stream's <c>start_time</c> and <c>duration</c>, in seconds.</summary>
    internal sealed record Span(double Start, double Duration)
    {
        public double End => Start + Duration;
    }

    /// <summary>What the oracle needs of the source: its frames, its video packets, its sound packets and its rates.</summary>
    internal sealed record Source(
        string Path,
        IReadOnlyList<LosslessBoundary.Frame> Frames,
        IReadOnlyList<Packet> VideoPackets,
        IReadOnlyList<(double Pts, string Hash)> AudioPackets,
        int HasBFrames,
        double FrameInterval,
        double AudioFrame,
        double VideoTick)
    {
        public bool HasAudio => !double.IsNaN(AudioFrame);

        /// <summary>The packet shown at <paramref name="pts"/> (within half a millisecond), by its index in decoding order; -1 when none.</summary>
        public int PacketAt(double pts)
        {
            for (var i = 0; i < VideoPackets.Count; i++)
            {
                if (Math.Abs(VideoPackets[i].Pts - pts) < 0.0005)
                {
                    return i;
                }
            }

            return -1;
        }

        /// <summary>The presentation time of the keyframe that starts the GOP of the frame shown at <paramref name="pts"/> (decoding order).</summary>
        public double GopOf(double pts)
        {
            var at = PacketAt(pts);
            for (var i = at; i >= 0; i--)
            {
                if (VideoPackets[i].Key)
                {
                    return VideoPackets[i].Pts;
                }
            }

            return double.NegativeInfinity;
        }

        /// <summary>The decoding time of the frame shown at <paramref name="pts"/>; +infinity when no packet shows it.</summary>
        public double DtsOf(double pts)
        {
            var at = PacketAt(pts);
            return at < 0 ? double.PositiveInfinity : VideoPackets[at].Dts;
        }

        /// <summary>
        /// The end, counted from <paramref name="k"/>, of the last frame rule 1 allows a cut to <paramref name="e"/> to hold: a frame shown in
        /// [K, E), or one shown at or after E that decodes before E, in a GOP that starts before E; its presentation time plus its packet's
        /// duration (the stored duration a stream copy keeps).
        /// </summary>
        public double AllowedPictureEnd(double k, double e)
        {
            var end = 0d;
            foreach (var p in VideoPackets)
            {
                var allowed = p.Pts >= k - 0.0005 && GopOf(p.Pts) < e - Eps && (p.Pts < e - Eps || p.Dts < e - Eps);
                if (allowed)
                {
                    end = Math.Max(end, p.Pts + (double.IsNaN(p.Duration) ? FrameInterval : p.Duration) - k);
                }
            }

            return end;
        }

        /// <summary>"10.000 s" for a source frame's hash, or "no source frame".</summary>
        public string Name(string hash)
        {
            var frame = Frames.FirstOrDefault(f => f.Hash == hash);
            return frame.Hash is null ? "no source frame" : frame.Seconds.ToString("0.000", CultureInfo.InvariantCulture) + " s";
        }
    }

    /// <summary>What the oracle measures of a cut.</summary>
    internal sealed record Output(
        string Path,
        IReadOnlyList<LosslessBoundary.Frame> Frames,
        Span? Video,
        Span? VideoStored,
        Span? Audio,
        Span? AudioStored,
        double FormatDuration,
        IReadOnlyList<string> AudioHashes,
        long Bytes);

    /// <summary>The oracle's answer for one cut: the planned and extra frame counts, every rule broken, and the figures.</summary>
    internal sealed record Verdict(int Frames, int Planned, int Extra, IReadOnlyList<string> Violations, string Figures)
    {
        public bool Passes => Violations.Count == 0;

        public string Describe() => Figures + (Passes ? " - meets the oracle" : " - FAILS: " + string.Join("; ", Violations));
    }

    private static readonly double Eps = 1e-6;

    /// <summary>The end trim's seek starts this far before K (SmartCutArgsBuilder.EndTrimSeekLead, T-280 review rounds 1 and 2), in seconds.</summary>
    private const double SeekLead = 0.002;

    /// <summary>
    /// What a check measured from the file's origin (K less the lead) allows: the lead, and one tick of the source's video time base, by
    /// which the muxer may round the keyframe's offset (2.018 ms at 1/15360).
    /// </summary>
    public static double LeadAllowance(Source s) => SeekLead + s.VideoTick;

    private static FfprobeRunner Prober() => new(new FfmpegBinaryLocator(
        ffmpegOverride: FfmpegTestBinaries.FfmpegRequired, ffprobeOverride: FfmpegTestBinaries.FfprobeRequired));

    private static double Num(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            ? d
            : double.NaN;

    private static async Task<JsonDocument> ProbeJsonAsync(params string[] argsThenPath)
    {
        var args = FfmpegArgs.ForFfprobe().Raw("-v", "error").Raw(argsThenPath[..^1]).Raw("-print_format", "json").Input(argsThenPath[^1]);
        return JsonDocument.Parse(await Prober().RunJsonAsync(args));
    }

    /// <summary>Read <paramref name="path"/> as the source of a cut.</summary>
    public static async Task<Source> ReadSourceAsync(string path, string workDir)
    {
        var frames = await LosslessBoundary.FramesAsync(path, workDir);

        var packets = new List<Packet>();
        using (var doc = await ProbeJsonAsync("-select_streams", "v:0", "-show_entries", "packet=pts_time,dts_time,duration_time,flags", path))
        {
            foreach (var p in doc.RootElement.GetProperty("packets").EnumerateArray())
            {
                var pts = Num(p, "pts_time");
                var dts = Num(p, "dts_time");
                var flags = p.TryGetProperty("flags", out var f) ? f.GetString() ?? string.Empty : string.Empty;
                packets.Add(new Packet(double.IsNaN(pts) ? dts : pts, double.IsNaN(dts) ? pts : dts, Num(p, "duration_time"), flags.Contains('K')));
            }
        }

        int hasB;
        double interval;
        double tick;
        using (var doc = await ProbeJsonAsync("-select_streams", "v:0", "-show_entries", "stream=has_b_frames,r_frame_rate,time_base", path))
        {
            var s = doc.RootElement.GetProperty("streams")[0];
            hasB = s.GetProperty("has_b_frames").GetInt32();
            var rate = s.GetProperty("r_frame_rate").GetString()!.Split('/');
            interval = double.Parse(rate[1], CultureInfo.InvariantCulture) / double.Parse(rate[0], CultureInfo.InvariantCulture);
            var tb = s.GetProperty("time_base").GetString()!.Split('/');
            tick = double.Parse(tb[0], CultureInfo.InvariantCulture) / double.Parse(tb[1], CultureInfo.InvariantCulture);
        }

        var audioFrame = double.NaN;
        using (var doc = await ProbeJsonAsync("-select_streams", "a:0", "-show_entries", "stream=sample_rate", path))
        {
            var streams = doc.RootElement.GetProperty("streams");
            if (streams.GetArrayLength() > 0)
            {
                audioFrame = 1024d / Num(streams[0], "sample_rate");
            }
        }

        var audio = double.IsNaN(audioFrame) ? new List<(double, string)>() : await AudioPacketsAsync(path);
        return new Source(path, frames, packets, audio, hasB, interval, audioFrame, tick);
    }

    private static async Task<List<(double Pts, string Hash)>> AudioPacketsAsync(string path)
    {
        using var doc = await ProbeJsonAsync(
            "-select_streams", "a:0", "-show_packets", "-show_data_hash", "MD5", "-show_entries", "packet=pts_time,data_hash", path);
        return doc.RootElement.GetProperty("packets").EnumerateArray()
            .Select(p => (Num(p, "pts_time"), p.GetProperty("data_hash").GetString()!))
            .ToList();
    }

    private static async Task<(Span? Video, Span? Audio)> SpansAsync(string path, bool ignoreEditList)
    {
        var args = new List<string>();
        if (ignoreEditList)
        {
            args.AddRange(new[] { "-ignore_editlist", "1" });
        }

        args.AddRange(new[] { "-show_entries", "stream=codec_type,start_time,duration", path });
        using var doc = await ProbeJsonAsync(args.ToArray());
        Span? video = null, audio = null;
        foreach (var s in doc.RootElement.GetProperty("streams").EnumerateArray())
        {
            var type = s.GetProperty("codec_type").GetString();
            var span = new Span(Num(s, "start_time"), Num(s, "duration"));
            if (type == "video" && video is null)
            {
                video = span;
            }
            else if (type == "audio" && audio is null)
            {
                audio = span;
            }
        }

        return (video, audio);
    }

    /// <summary>Measure a cut.</summary>
    public static async Task<Output> ReadOutputAsync(string path, string workDir)
    {
        // A cut with no video stream (T-280 review round 1: the seek dropped the keyframe) has no frames to decode: the rules say so.
        var (video, audio) = await SpansAsync(path, ignoreEditList: false);
        var frames = video is null ? Array.Empty<LosslessBoundary.Frame>() : await LosslessBoundary.FramesAsync(path, workDir);
        var (videoStored, audioStored) = await SpansAsync(path, ignoreEditList: true);
        double duration;
        using (var doc = await ProbeJsonAsync("-show_entries", "format=duration", path))
        {
            duration = Num(doc.RootElement.GetProperty("format"), "duration");
        }

        var hashes = audio is null ? new List<string>() : (await AudioPacketsAsync(path)).Select(p => p.Hash).ToList();
        return new Output(path, frames, video, videoStored, audio, audioStored, duration, hashes, new FileInfo(path).Length);
    }

    /// <summary>The source frames the cut must hold before any frame past E: shown in [K, E), of a GOP that starts before E.</summary>
    public static IReadOnlyList<LosslessBoundary.Frame> Planned(Source s, double k, double e) =>
        s.Frames.Where(f => f.Seconds >= k - 0.0005 && f.Seconds < e - Eps && s.GopOf(f.Seconds) < e - Eps).ToList();

    /// <summary><paramref name="frames"/> without the frames of a GOP that starts at or after <paramref name="e"/> (the regression matrix's reference).</summary>
    public static IReadOnlyList<string> LessGopsAtOrAfter(Source s, IReadOnlyList<LosslessBoundary.Frame> frames, double e)
    {
        var byHash = s.Frames.GroupBy(f => f.Hash).ToDictionary(g => g.Key, g => g.First().Seconds);
        return frames.Where(f => !byHash.TryGetValue(f.Hash, out var t) || s.GopOf(t) < e - Eps).Select(f => f.Hash).ToList();
    }

    /// <summary>How far the sound is outside the oracle's band (seconds, summed over its four ends; 0 inside it, and 0 with no sound).</summary>
    public static double SoundExcess(Source s, Output o, double k, double e)
    {
        if (!s.HasAudio)
        {
            return 0;
        }

        if (o.Audio is null || o.AudioStored is null)
        {
            return double.PositiveInfinity;
        }

        var want = e - k;
        double Over(double value, double target, double tolerance) => Math.Max(0, Math.Abs(value - target) - tolerance);
        var end = s.AudioFrame + LeadAllowance(s); // the sound's end is measured from K less the lead (T-280 review round 2)
        return Over(o.Audio.Start, 0, s.AudioFrame) + Over(o.Audio.End, want, end)
               + Over(o.AudioStored.Start, 0, s.AudioFrame) + Over(o.AudioStored.End, want, end);
    }

    /// <summary>How far the container's duration is outside the oracle's band (seconds; 0 inside it).</summary>
    public static double LengthExcess(Source s, Output o, double k, double e)
    {
        var want = e - k;
        var pictureLimit = s.AllowedPictureEnd(k, e);
        var tolerance = s.HasAudio ? s.AudioFrame : s.FrameInterval;
        var low = s.HasAudio ? want - tolerance : 0;
        var high = Math.Max(want + tolerance, pictureLimit) + 0.001 + LeadAllowance(s);
        return Math.Max(0, Math.Max(low - o.FormatDuration, o.FormatDuration - high));
    }

    /// <summary>The oracle, applied to the cut <paramref name="o"/> of <paramref name="s"/> from <paramref name="k"/> to <paramref name="e"/>.</summary>
    public static Verdict Check(Source s, Output o, double k, double e)
    {
        var violations = new List<string>();
        var want = e - k;
        var planned = Planned(s, k, e);
        var hashes = o.Frames.Select(f => f.Hash).ToList();

        // 1. Picture.
        var prefixRight = hashes.Count >= planned.Count && hashes.Take(planned.Count).SequenceEqual(planned.Select(f => f.Hash));
        if (!prefixRight)
        {
            var firstWrong = Enumerable.Range(0, Math.Min(hashes.Count, planned.Count)).FirstOrDefault(i => hashes[i] != planned[i].Hash, -1);
            violations.Add(string.Create(CultureInfo.InvariantCulture,
                $"picture: {hashes.Count} frames where the source's {planned.Count} of [{k:0.###}, {e:0.###}) come first in order (first wrong at {firstWrong})"));
        }

        var extras = prefixRight ? hashes.Skip(planned.Count).ToList() : new List<string>();
        foreach (var hash in extras)
        {
            var frame = s.Frames.FirstOrDefault(f => f.Hash == hash);
            if (frame.Hash is null)
            {
                violations.Add("picture: a frame past E that is no source frame");
                continue;
            }

            if (frame.Seconds < e - Eps)
            {
                violations.Add(string.Create(CultureInfo.InvariantCulture, $"picture: the frame at {frame.Seconds:0.000} s, before E, out of order"));
            }

            if (s.GopOf(frame.Seconds) >= e - Eps)
            {
                violations.Add(string.Create(CultureInfo.InvariantCulture,
                    $"picture: the frame at {frame.Seconds:0.000} s is of the GOP at {s.GopOf(frame.Seconds):0.000} s, which starts at or after E"));
            }
            else if (s.DtsOf(frame.Seconds) >= e - Eps)
            {
                violations.Add(string.Create(CultureInfo.InvariantCulture, $"picture: the frame at {frame.Seconds:0.000} s decodes at or after E"));
            }
        }

        if (extras.Count > s.HasBFrames)
        {
            violations.Add($"picture: {extras.Count} frames past E, more than has_b_frames ({s.HasBFrames})");
        }

        // 2. Sound, 3. start.
        var startTolerance = s.HasAudio ? s.AudioFrame : s.FrameInterval;
        if (o.Video is null)
        {
            violations.Add("no picture stream");
        }
        else if (Math.Abs(o.Video.Start) > startTolerance)
        {
            violations.Add(string.Create(CultureInfo.InvariantCulture, $"start: the picture starts at {o.Video.Start:0.000} s"));
        }

        if (s.HasAudio)
        {
            if (o.Audio is null || o.AudioStored is null)
            {
                violations.Add("no sound stream");
            }
            else
            {
                void Near(double value, double target, string what, double tolerance)
                {
                    if (Math.Abs(value - target) > tolerance)
                    {
                        violations.Add(string.Create(CultureInfo.InvariantCulture, $"{what} at {value:0.000} s, not {target:0.000} s"));
                    }
                }

                // The sound's end is measured from the file's origin, K less the lead (T-280 review round 2): one audio frame and the
                // lead's allowance; its start is the sound at K, within one audio frame.
                var endTolerance = s.AudioFrame + LeadAllowance(s);
                Near(o.Audio.Start, 0, "start: the sound starts (shown)", s.AudioFrame);
                Near(o.Audio.End, want, "sound: it ends (shown)", endTolerance);
                Near(o.AudioStored.Start, 0, "sound: it starts (stored)", s.AudioFrame);
                Near(o.AudioStored.End, want, "sound: it ends (stored)", endTolerance);

                // From the first packet at or after K less the lead's allowance (T-280 review rounds 1 and 2): a packet shown in those
                // last 2 ms before K is the sound at K, within the rule's one audio frame.
                var first = s.AudioPackets.Select((p, i) => (p, i)).FirstOrDefault(x => x.p.Pts >= k - LeadAllowance(s) - Eps, (default, -1)).Item2;
                var expected = first < 0 ? new List<string>() : s.AudioPackets.Skip(first).Take(o.AudioHashes.Count).Select(p => p.Hash).ToList();
                if (first < 0 || !o.AudioHashes.SequenceEqual(expected))
                {
                    violations.Add($"sound: its {o.AudioHashes.Count} packets are not the source's consecutive packets from the first at or after K");
                }
            }
        }

        // 4. Length.
        if (o.Video is not null)
        {
            var pictureLimit = s.AllowedPictureEnd(k, e);
            // The seek's lead places the keyframe up to 2 ms and a tick into the file (T-280 review rounds 1 and 2): the picture ends that
            // much later.
            if (o.Video.End > pictureLimit + 0.001 + LeadAllowance(s))
            {
                violations.Add(string.Create(CultureInfo.InvariantCulture, $"length: the picture ends at {o.Video.End:0.000} s, past {pictureLimit:0.000} s"));
            }

            if (s.HasAudio && o.Audio is not null)
            {
                var later = Math.Max(o.Audio.End, o.Video.End);
                if (Math.Abs(o.FormatDuration - later) > 0.001 + LeadAllowance(s))
                {
                    violations.Add(string.Create(CultureInfo.InvariantCulture, $"length: the container is {o.FormatDuration:0.000} s, not {later:0.000} s"));
                }
            }
            else if (!s.HasAudio && Math.Abs(o.FormatDuration - o.Video.End) > s.FrameInterval)
            {
                violations.Add(string.Create(CultureInfo.InvariantCulture,
                    $"length: the container is {o.FormatDuration:0.000} s, not the last frame's end {o.Video.End:0.000} s"));
            }
        }

        var figures = string.Create(CultureInfo.InvariantCulture,
            $"{Path.GetFileName(s.Path)} {k:0.###} -> {e:0.###} s: {hashes.Count} frames ({planned.Count} planned, {extras.Count} past E; first {(hashes.Count > 0 ? s.Name(hashes[0]) : "-")}, last {(hashes.Count > 0 ? s.Name(hashes[^1]) : "-")}); " +
            $"picture {Fmt(o.Video)} (stored {Fmt(o.VideoStored)}); sound {Fmt(o.Audio)} shown, {Fmt(o.AudioStored)} stored, {o.AudioHashes.Count} packets; " +
            $"container {o.FormatDuration:0.000} s; {o.Bytes} B");
        return new Verdict(hashes.Count, planned.Count, extras.Count, violations, figures);
    }

    private static string Fmt(Span? s) =>
        s is null ? "none" : string.Create(CultureInfo.InvariantCulture, $"{s.Start:0.000}-{s.End:0.000} s");

    /// <summary>Read and check in one step, and write the figures to <paramref name="log"/>.</summary>
    public static async Task<Verdict> CheckAsync(Source s, string output, double k, double e, string workDir, Action<string>? log = null)
    {
        File.Exists(output).Should().BeTrue($"the cut {k} -> {e} must have written {output}");
        var verdict = Check(s, await ReadOutputAsync(output, workDir), k, e);
        log?.Invoke(verdict.Describe());
        return verdict;
    }
}
