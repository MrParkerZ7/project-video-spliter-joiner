using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-415 (SPEC-003 I45) - a Join with a clip cut off part way. Real ffmpeg, synthetic media.
///
/// <para><b>The defect.</b> Such a clip's header still states its whole length, and the concat demuxer places the next clip by
/// it: the joined file held a stretch of seconds with no picture or sound, and was reported done with no word. ffmpeg exits 0
/// and, where the file stops between two packets, prints no demuxing error either, so I43 does not see it.</para>
/// </summary>
public sealed class JoinCutOffClipIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public JoinCutOffClipIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t415-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private void RequireBinaries()
    {
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    private static FfmpegBinaryLocator Locator() => new(
        ffmpegOverride: FfmpegTestBinaries.Ffmpeg, ffprobeOverride: FfmpegTestBinaries.Ffprobe);

    private static FfmpegRunner Runner() => new(Locator());

    private static MediaProbe Probe() => new(new FfprobeRunner(Locator()));

    private string In(string name) => Path.Combine(_dir, name);

    private static async Task MakeAsync(FfmpegArgs args)
    {
        var run = await Runner().RunAsync(args);
        run.ExitCode.Should().Be(0, run.StdErrText);
    }

    private static FfmpegArgs Quiet() => FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error");

    private static FfmpegArgs Picture(string source = "testsrc2=duration=10:size=320x240:rate=30") =>
        Quiet().Raw("-f", "lavfi", "-i", source);

    private static FfmpegArgs WithSound(FfmpegArgs args, int seconds = 10) =>
        args.Raw("-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={seconds}");

    private static FfmpegArgs H264(FfmpegArgs args) =>
        args.Raw("-c:v", "libx264", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0", "-pix_fmt", "yuv420p");

    /// <summary>10 s of picture at 30 fps with a keyframe every second, and sound, as a file of <paramref name="kind"/>.</summary>
    private async Task<string> WholeAsync(string kind)
    {
        var path = In($"whole-{kind}.{Extension(kind)}");
        if (File.Exists(path))
        {
            return path;
        }

        var args = WithSound(Picture());
        if (kind == "webm")
        {
            args.Raw("-c:v", "libvpx", "-g", "30", "-c:a", "libopus");
        }
        else if (kind == "wmv")
        {
            args.Raw("-c:v", "wmv2", "-g", "30", "-c:a", "wmav2");
        }
        else
        {
            H264(args).Raw("-c:a", "aac");
        }

        if (kind is "mp4" or "mov")
        {
            args.Raw("-movflags", "+faststart"); // the index at the front: a cut-off file keeps it
        }
        else if (kind == "fmp4")
        {
            args.Raw("-movflags", "+empty_moov+default_base_moof", "-frag_duration", "5000000");
        }

        await MakeAsync(args.Output(path));
        return path;
    }

    private static string Extension(string kind) => kind == "fmp4" ? "mp4" : kind;

    /// <summary>
    /// <paramref name="whole"/> up to where a packet 40 % of the way through it starts: what a download or a copy that stopped
    /// there leaves. It ends between two packets, so ffmpeg reads it to the end without a demuxing error.
    /// </summary>
    private async Task<string> CutOffAsync(string whole)
    {
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(
            FfmpegArgs.ForFfprobe().Raw("-v", "error", "-show_entries", "packet=pos", "-of", "json").Input(whole));
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var positions = document.RootElement.GetProperty("packets").EnumerateArray()
            .Where(p => p.TryGetProperty("pos", out _))
            .Select(p => long.Parse(p.GetProperty("pos").GetString()!, System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
        var path = In("cut-" + Path.GetFileName(whole));
        var bytes = await File.ReadAllBytesAsync(whole);
        await File.WriteAllBytesAsync(path, bytes.AsSpan(0, (int)positions[(int)(positions.Count * 0.4)]).ToArray());
        return path;
    }

    private async Task<JoinResult> JoinAsync(string extension, params string[] clips)
    {
        var engine = new JoinEngine(Runner(), Probe(), new Errors.ErrorLogWriter(In("logs")));
        var result = await engine.JoinAsync(new JoinRequest(clips, In($"joined-{Guid.NewGuid():N}.{extension}")));
        result.Success.Should().BeTrue(string.Join(" ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        _output.WriteLine(result.Warning ?? "(no warning)");
        return result;
    }

    /// <summary>The longest step from one picture of <paramref name="file"/> to the next: a still stretch shows as a long one.</summary>
    private static async Task<TimeSpan> LongestPictureStepAsync(string file)
    {
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(FfmpegArgs.ForFfprobe()
            .Raw("-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,dts_time", "-of", "json").Input(file));
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var times = document.RootElement.GetProperty("packets").EnumerateArray()
            .Select(p => p.TryGetProperty("pts_time", out var pts) ? pts : p.GetProperty("dts_time"))
            .Select(t => double.Parse(t.GetString()!, System.Globalization.CultureInfo.InvariantCulture))
            .Order()
            .ToList();
        return TimeSpan.FromSeconds(times.Zip(times.Skip(1), (a, b) => b - a).Max());
    }

    /// <summary>
    /// What the cut-off clip states, and how much of it is there: the last moment one of its packets reaches, read here from
    /// every packet of the file, not by the code under test.
    /// </summary>
    private static async Task<(TimeSpan Stated, TimeSpan Held)> LengthsAsync(string cut, bool pictureAndSound = false)
    {
        var info = ((ProbeResult.ProbeSucceeded)await Probe().ProbeAsync(cut)).Info;
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(FfmpegArgs.ForFfprobe()
            .Raw("-v", "error", "-show_entries", "packet=codec_type,pts_time,duration_time", "-of", "json").Input(cut));
        using var document = System.Text.Json.JsonDocument.Parse(json);
        static double Seconds(System.Text.Json.JsonElement packet, string name) =>
            packet.TryGetProperty(name, out var value)
                ? double.Parse(value.GetString()!, System.Globalization.CultureInfo.InvariantCulture)
                : 0;
        var reached = document.RootElement.GetProperty("packets").EnumerateArray()
            .Where(p => !pictureAndSound || p.GetProperty("codec_type").GetString() is "video" or "audio")
            .Max(p => Seconds(p, "pts_time") + Seconds(p, "duration_time"));
        return (info.Duration, TimeSpan.FromSeconds(reached) - info.StartTime);
    }

    // serves-spec: SPEC-003#I45 - T-415, the repro written first: the join held seconds of nothing and gave no word.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("mkv")]
    [InlineData("webm")]
    [InlineData("flv")]
    [InlineData("mp4")]
    [InlineData("mov")]
    [InlineData("fmp4")]
    public async Task A_cut_off_clip_ahead_of_another_is_named_with_the_gap_it_leaves(string kind)
    {
        RequireBinaries();
        var whole = await WholeAsync(kind);
        var cut = await CutOffAsync(whole);

        var result = await JoinAsync(Extension(kind), cut, whole);

        (await LongestPictureStepAsync(result.OutputPath!)).Should().BeGreaterThan(TimeSpan.FromSeconds(3), "the gap is there");
        var (stated, held) = await LengthsAsync(cut);
        held.Should().BeLessThan(stated - TimeSpan.FromSeconds(3));
        var gap = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{(stated - held).TotalSeconds:0.0} s");
        result.Warning.Should().Be(
            $"Clip 1 holds {gap} less than the {MediaFormat.FormatDuration(stated)} it states, so it may be cut off or damaged. "
            + $"The joined video has a gap of about {gap} at {MediaFormat.FormatDuration(held)}.");
    }

    // serves-spec: SPEC-003#I45 - the last clip leaves no gap, and its missing end is still said.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("mkv")]
    [InlineData("flv")]
    [InlineData("mp4")]
    public async Task A_cut_off_last_clip_is_named_as_missing_its_end(string kind)
    {
        RequireBinaries();
        var whole = await WholeAsync(kind);
        var cut = await CutOffAsync(whole);

        var result = await JoinAsync(Extension(kind), whole, cut);

        result.Warning.Should().StartWith("Clip 2 holds ").And.EndWith("so it may be cut off or damaged: that part is not in the joined video.");
    }

    // serves-spec: SPEC-003#I45 - the place of a gap counts every clip ahead of it.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task The_gap_is_placed_after_every_clip_ahead_of_it()
    {
        RequireBinaries();
        var whole = await WholeAsync("mkv");
        var cut = await CutOffAsync(whole);

        var result = await JoinAsync("mkv", whole, cut, whole);

        var (_, held) = await LengthsAsync(cut);
        result.Warning.Should().Contain($" at {MediaFormat.FormatDuration(TimeSpan.FromSeconds(10) + held)}.").And.StartWith("Clip 2 ");
    }

    // serves-spec: SPEC-003#I45 - an AVI's length is found from what it holds, so no gap: its header still says it was longer.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_cut_off_avi_leaves_no_gap_and_is_named_by_its_header()
    {
        RequireBinaries();
        var whole = await WholeAsync("avi");
        var cut = await CutOffAsync(whole);

        var result = await JoinAsync("avi", cut, whole);

        result.Warning.Should().Be(
            "Clip 1's file is shorter than its header says, so it is cut off: what came after the cut is not in the joined video.");
    }

    // serves-spec: SPEC-003#I45 - a transport stream states no length: no gap is left, and there is nothing to tell it by.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_cut_off_transport_stream_leaves_no_gap_and_says_nothing()
    {
        RequireBinaries();
        var whole = await WholeAsync("ts");
        var cut = await CutOffAsync(whole);

        var result = await JoinAsync("ts", cut, whole);

        (await LongestPictureStepAsync(result.OutputPath!)).Should().BeLessThan(TimeSpan.FromSeconds(0.5));
        result.Warning.Should().BeNull();
    }

    // serves-spec: SPEC-003#I45 - a whole file is never named.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("mkv")]
    [InlineData("webm")]
    [InlineData("flv")]
    [InlineData("mp4")]
    [InlineData("mov")]
    [InlineData("fmp4")]
    [InlineData("avi")]
    [InlineData("wmv")]
    [InlineData("ts")]
    public async Task Whole_clips_are_joined_with_no_word(string kind)
    {
        RequireBinaries();
        var whole = await WholeAsync(kind);

        var result = await JoinAsync(Extension(kind), whole, whole);

        result.Warning.Should().BeNull();
    }

    // serves-spec: SPEC-003#I45 - a sound file may state more than its picture and sound hold, or look so.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("subtitle.mkv")] // a subtitle runs on past the picture, and the header counts it
    [InlineData("1fps.wmv")] // the last picture states no duration of its own
    [InlineData("1fps.mkv")]
    [InlineData("longsound.mp4")]
    [InlineData("soundonly.mkv")]
    public async Task A_sound_file_that_states_more_than_its_packets_show_is_joined_with_no_word(string name)
    {
        RequireBinaries();
        var path = In(name);
        const string OnePicture = "testsrc2=duration=10:size=320x240:rate=1";
        switch (name)
        {
            case "subtitle.mkv":
                var srt = In("late.srt");
                await File.WriteAllTextAsync(srt, "1\n00:00:12,000 --> 00:00:15,000\nlate\n");
                await MakeAsync(H264(WithSound(Picture()).Raw("-i", srt).Raw("-map", "0", "-map", "1", "-map", "2"))
                    .Raw("-c:a", "aac", "-c:s", "srt").Output(path));
                break;
            case "1fps.wmv":
                await MakeAsync(Picture(OnePicture).Raw("-c:v", "wmv2").Output(path));
                break;
            case "1fps.mkv":
                await MakeAsync(H264(Picture(OnePicture)).Output(path));
                break;
            case "longsound.mp4":
                await MakeAsync(H264(WithSound(Picture(), 14)).Raw("-c:a", "aac").Output(path));
                break;
            default:
                await MakeAsync(WithSound(Quiet()).Raw("-c:a", "aac").Output(path));
                break;
        }

        var result = await JoinAsync(Path.GetExtension(name).TrimStart('.'), path, path);

        result.Warning.Should().BeNull();
    }

    // serves-spec: SPEC-001#I89 - T-415: an Exact cut that ffmpeg could not read to its end was reported done, seconds short.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task An_exact_cut_that_runs_into_a_damaged_end_is_not_reported_done()
    {
        RequireBinaries();
        var damaged = await DamagedEndAsync();
        var output = In("exact-long.mp4");

        var cut = () => new SmartCutEngine(Runner(), Probe()).CutAsync(damaged, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(9), output);

        (await cut.Should().ThrowAsync<SplitException>()).Which.Message.Should().Contain("could not read").And.Contain("footage would be missing");
        File.Exists(output).Should().BeFalse();
    }

    // serves-spec: SPEC-001#I89 - damage past the end of the range takes nothing from the cut.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task An_exact_cut_that_ends_ahead_of_the_damage_is_made()
    {
        RequireBinaries();
        var damaged = await DamagedEndAsync();
        var output = In("exact-short.mp4");

        var result = await new SmartCutEngine(Runner(), Probe()).CutAsync(damaged, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(3.3), output);

        result.FellBack.Should().BeFalse(result.FallbackReason);
        File.Exists(output).Should().BeTrue();
    }

    // serves-spec: SPEC-001#I89 - the damage ffmpeg names without a failed read: a file that stops inside a sound packet, and a
    // Matroska one that stops between two packets. Both cuts were reported done, seconds short.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("mp4", "audio")]
    [InlineData("mkv", null)]
    public async Task An_exact_cut_of_a_source_that_ffmpeg_calls_damaged_is_not_reported_done(string kind, string? inside)
    {
        RequireBinaries();
        var whole = await WholeAsync(kind);
        var damaged = inside is null ? await CutOffAsync(whole) : await CutInsideAsync(whole, inside);
        var output = In($"exact-{kind}.{kind}");

        var cut = () => new SmartCutEngine(Runner(), Probe()).CutAsync(damaged, TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(9), output);

        (await cut.Should().ThrowAsync<SplitException>()).Which.Message.Should().Contain("footage would be missing");
        File.Exists(output).Should().BeFalse();
    }

    // serves-spec: SPEC-003#I45 - a chapter that ends past the footage is no missing footage.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_chapter_past_the_footage_is_not_called_cut_off()
    {
        RequireBinaries();
        var chapters = In("chapters.txt");
        await File.WriteAllTextAsync(chapters, ";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=10700\ntitle=all\n");
        var path = In("chapters.mp4");
        await MakeAsync(H264(WithSound(Picture()).Raw("-i", chapters).Raw("-map_chapters", "2")).Raw("-c:a", "aac").Output(path));

        var result = await JoinAsync("mp4", path, path);

        result.Warning.Should().Be(
            "Clip 1's header states 0.7 s more than its picture and sound last, so the joined video has a gap of about 0.7 s at 0:10.");
    }

    // serves-spec: SPEC-003#I45 - a subtitle on screen when the file stops states a time past it, and hides nothing.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_subtitle_on_screen_past_the_cut_does_not_hide_the_gap()
    {
        RequireBinaries();
        var srt = In("long.srt");
        await File.WriteAllTextAsync(srt, "1\n00:00:03,000 --> 00:00:09,900\nlong\n");
        var whole = In("subtitled.mkv");
        await MakeAsync(H264(WithSound(Picture()).Raw("-i", srt).Raw("-map", "0", "-map", "1", "-map", "2"))
            .Raw("-c:a", "aac", "-c:s", "srt").Output(whole));
        var cut = await CutOffAsync(whole);

        var result = await JoinAsync("mkv", cut, whole);

        var (stated, held) = await LengthsAsync(cut, pictureAndSound: true);
        held.Should().BeLessThan(TimeSpan.FromSeconds(6));
        var gap = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{(stated - held).TotalSeconds:0.0} s");
        result.Warning.Should().Contain($"gap of about {gap} at {MediaFormat.FormatDuration(held)}.");
    }

    // serves-spec: SPEC-003#I45 - an FLV of few frames a second states its end, not its length: the join leaves the gap that
    // its header makes, and the file is not called cut off.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_whole_flv_of_few_frames_a_second_is_not_called_cut_off()
    {
        RequireBinaries();
        var path = In("slow.flv");
        await MakeAsync(H264(Picture("testsrc2=duration=10:size=320x240:rate=5")).Output(path));

        var result = await JoinAsync("flv", path, path);

        result.Warning.Should().StartWith("Clip 1's header states 0.4 s more than its picture and sound last")
            .And.NotContain("Clip 2").And.NotContain("cut off");
    }

    // serves-spec: SPEC-003#I45 - the last segments of a fragmented stream count their times from the stream's start, and so
    // does the length they state: nothing of them is lost.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task The_tail_of_a_fragmented_stream_is_not_called_cut_off()
    {
        RequireBinaries();
        await MakeAsync(H264(WithSound(Picture("testsrc2=duration=12:size=320x240:rate=30"), 12)).Raw("-c:a", "aac")
            .Raw("-f", "hls", "-hls_time", "3", "-hls_list_size", "0", "-hls_segment_type", "fmp4")
            .Raw("-hls_fmp4_init_filename", "init.mp4", "-hls_segment_filename", In("seg%d.m4s").Replace('\\', '/'))
            .Output(In("list.m3u8").Replace('\\', '/'))); // the muxer writes the init file beside a path it can split
        var tail = In("tail.mp4");
        await using (var file = File.Create(tail))
        {
            foreach (var part in new[] { "init.mp4", "seg2.m4s", "seg3.m4s" })
            {
                await file.WriteAsync(await File.ReadAllBytesAsync(In(part)));
            }
        }

        var result = await JoinAsync("mp4", tail, tail);

        (result.Warning ?? string.Empty).Should().NotContain("cut off").And.NotContain("Clip 2");
    }

    // serves-spec: SPEC-003#I45 - a Matroska header counts a subtitle that runs past the picture: a whole file with one, as a
    // part split while a line is on screen is, has lost nothing.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_whole_mkv_whose_last_line_outlasts_the_picture_is_not_called_cut_off()
    {
        RequireBinaries();
        var srt = In("over.srt");
        await File.WriteAllTextAsync(srt, "1\n00:00:08,000 --> 00:00:12,000\nover\n");
        var path = In("overhang.mkv");
        await MakeAsync(H264(WithSound(Picture()).Raw("-i", srt).Raw("-map", "0", "-map", "1", "-map", "2"))
            .Raw("-c:a", "aac", "-c:s", "srt").Output(path));

        var result = await JoinAsync("mkv", path, path);

        result.Warning.Should().Be(
            "Clip 1's header states 2.0 s more than its picture and sound last, so the joined video has a gap of about 2.0 s at 0:10.");
    }

    // serves-spec: SPEC-003#I45 - a Matroska file shorter than its header says is cut off, wherever its times start.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_cut_off_mkv_whose_times_start_late_is_still_called_cut_off()
    {
        RequireBinaries();
        var whole = In("late.mkv");
        await MakeAsync(H264(WithSound(Picture())).Raw("-c:a", "aac", "-output_ts_offset", "2").Output(whole));
        var cut = await CutOffAsync(whole);

        var result = await JoinAsync("mkv", await WholeAsync("mkv"), cut);

        result.Warning.Should().StartWith("Clip 2 holds ").And.EndWith("so it may be cut off or damaged: that part is not in the joined video.");
    }

    // serves-spec: SPEC-003#I45 - a download that made the file at its full size first and stopped leaves zeros at the end:
    // its segment is all there in bytes, and its footage is not.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_partial_download_filled_out_with_zeros_is_called_cut_off()
    {
        RequireBinaries();
        var whole = await WholeAsync("mkv");
        var bytes = await File.ReadAllBytesAsync(await CutOffAsync(whole));
        var filled = In("filled.mkv");
        Array.Resize(ref bytes, (int)new FileInfo(whole).Length);
        await File.WriteAllBytesAsync(filled, bytes);

        var result = await JoinAsync("mkv", whole, filled);

        result.Warning.Should().StartWith("Clip 2 holds 6.0 s less than the 0:10 it states");
    }

    /// <summary><paramref name="whole"/> up to the middle of a packet of <paramref name="kind"/> halfway through it.</summary>
    private async Task<string> CutInsideAsync(string whole, string kind)
    {
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(
            FfmpegArgs.ForFfprobe().Raw("-v", "error", "-show_entries", "packet=codec_type,pos,size", "-of", "json").Input(whole));
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var packets = document.RootElement.GetProperty("packets").EnumerateArray()
            .Where(p => p.GetProperty("codec_type").GetString() == kind)
            .Select(p => (
                At: long.Parse(p.GetProperty("pos").GetString()!, System.Globalization.CultureInfo.InvariantCulture),
                Size: long.Parse(p.GetProperty("size").GetString()!, System.Globalization.CultureInfo.InvariantCulture)))
            .ToList();
        var packet = packets[packets.Count / 2];
        var path = In($"inside-{kind}-" + Path.GetFileName(whole));
        var bytes = await File.ReadAllBytesAsync(whole);
        await File.WriteAllBytesAsync(path, bytes.AsSpan(0, (int)(packet.At + (packet.Size / 2))).ToArray());
        return path;
    }

    /// <summary>An MP4 that stops inside a packet about 4 s into its 10: ffmpeg reports a demuxing error there and exits 0.</summary>
    private async Task<string> DamagedEndAsync()
    {
        var cut = await CutOffAsync(await WholeAsync("mp4"));
        await using var file = new FileStream(cut, FileMode.Append);
        await file.WriteAsync((await File.ReadAllBytesAsync(await WholeAsync("mp4"))).AsMemory((int)file.Length, 40));
        return cut;
    }
}
