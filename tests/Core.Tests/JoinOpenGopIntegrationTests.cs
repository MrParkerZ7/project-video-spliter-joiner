using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-354 (SPEC-003 I39) - a Join of a part whose first pictures need the group before them (an open GOP: x265's default, x264
/// open-gop, MPEG-2 with B-frames) after a clip it was not cut from. Real ffmpeg, synthetic media.
///
/// <para><b>The defect.</b> The copy keeps those pictures, and the decoder reads them against whatever the clip before left: error
/// lines and frames that are in neither source, with nothing said.</para>
///
/// <para><b>The fix under test.</b> A stream copy cannot drop them without losing them from a join of the parts in order, so the
/// result says the joint may show some.</para>
/// </summary>
public sealed class JoinOpenGopIntegrationTests : IDisposable
{
    private const string Note = "need what came before";

    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public JoinOpenGopIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t354-" + Guid.NewGuid().ToString("N"));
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

    /// <summary>The encoder of a shape; a keyframe every 2 s at 30 fps.</summary>
    private static string[] Encoder(string shape) => shape switch
    {
        "x265" => new[] { "-c:v", "libx265", "-x265-params", "keyint=60:min-keyint=60:scenecut=0:open-gop=1:log-level=error" },
        "x265closed" => new[] { "-c:v", "libx265", "-x265-params", "keyint=60:min-keyint=60:scenecut=0:open-gop=0:log-level=error" },
        "x264open" => new[] { "-c:v", "libx264", "-x264-params", "open-gop=1:keyint=60:min-keyint=60:scenecut=0:bframes=3" },
        "x264closed" => new[] { "-c:v", "libx264", "-x264-params", "keyint=60:min-keyint=60:scenecut=0:bframes=3" },
        "mpeg2" => new[] { "-c:v", "mpeg2video", "-g", "60", "-bf", "2", "-sc_threshold", "1000000000" },
        "mpeg4" => new[] { "-c:v", "mpeg4", "-g", "60", "-bf", "2", "-sc_threshold", "1000000000" },
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, null),
    };

    private async Task<string> ClipAsync(string name, string shape, string extension, string source, int seconds)
    {
        var path = In(name + extension);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", $"{source}=duration={seconds}:size=320x240:rate=30")
            .Raw(Encoder(shape)).Raw("-pix_fmt", "yuv420p")
            .Output(path));
        return path;
    }

    /// <summary>A 12 s clip and its two parts cut at 6 s by the app's own split.</summary>
    private async Task<(string Whole, string[] Parts)> SplitAsync(string shape, string extension)
    {
        var whole = await ClipAsync("whole", shape, extension, "testsrc", 12);
        var split = await new SplitEngine(Runner(), Probe()).SplitAsync(new SplitRequest(
            whole, new[] { TimeSpan.FromSeconds(6) }, In("parts")));
        var parts = split.Segments.Select(s => s.Path).ToArray();
        parts.Should().HaveCount(2);
        return (whole, parts);
    }

    /// <summary>The md5 of every frame the first video stream decodes to, in output order.</summary>
    private async Task<IReadOnlyList<string>> FramesAsync(string path)
    {
        var list = In("frames-" + Guid.NewGuid().ToString("N") + ".md5");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-v", "quiet").Input(path)
            .Raw("-map", "0:v:0", "-fps_mode", "passthrough", "-f", "framemd5").Output(list));
        return File.ReadAllLines(list).Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Split(',')[^1].Trim()).ToList();
    }

    private async Task<JoinResult> JoinAsync(string[] clips, string extension)
    {
        var engine = new JoinEngine(Runner(), Probe(), new ErrorLogWriter(In("logs")));
        var result = await engine.JoinAsync(new JoinRequest(clips, In("joined-" + Guid.NewGuid().ToString("N") + extension)));
        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        return result;
    }

    /// <summary>The second part of the same clip as a plain stream copy from 6 s writes it: its leading pictures stay in the file.</summary>
    private async Task<(string Whole, string Part)> TrimAsync(string shape, string extension)
    {
        var whole = await ClipAsync("whole", shape, extension, "testsrc", 12);
        var part = In("part" + extension);
        var trim = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-ss", "6").Input(whole).Raw("-c", "copy");
        if (extension == ".mkv")
        {
            // Without it a Matroska copy writes the leading pictures with no time, and no muxer takes such a file again.
            trim.Raw("-avoid_negative_ts", "make_zero");
        }

        await MakeAsync(trim.Output(part));
        return (whole, part);
    }

    /// <summary>
    /// The second part, by the app's own split ("split"), by a plain stream copy ("trim"), or by a stream copy of an AVI copied
    /// into <paramref name="extension"/> first ("remux", through an MP4 for a Matroska file), whose times are then the decoding
    /// times or hold none.
    /// </summary>
    private async Task<(string Whole, string Part)> SecondPartAsync(string maker, string shape, string extension)
    {
        if (maker == "trim")
        {
            return await TrimAsync(shape, extension);
        }

        if (maker == "remux")
        {
            var avi = await ClipAsync("avi", shape, ".avi", "testsrc", 12);
            if (extension == ".mkv")
            {
                var between = In("between.mp4");
                await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(avi).Raw("-c", "copy").Output(between));
                avi = between;
            }

            var copied = In("whole" + extension);
            await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(avi).Raw("-c", "copy").Output(copied));
            var part = In("part" + extension);
            var cut = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-ss", "6.5").Input(copied).Raw("-c", "copy");
            if (extension == ".mkv")
            {
                cut.Raw("-avoid_negative_ts", "make_zero");
            }

            await MakeAsync(cut.Output(part));
            return (copied, part);
        }

        var (whole, parts) = await SplitAsync(shape, extension);
        return (whole, parts[1]);
    }

    /// <summary>Frames of the join that are in neither source, and the decode's error lines.</summary>
    private async Task<(int Unknown, int Errors)> BrokenAsync(string output, string other, string whole)
    {
        var known = (await FramesAsync(other)).Concat(await FramesAsync(whole)).ToHashSet();
        var unknown = (await FramesAsync(output)).Count(f => !known.Contains(f));
        return (unknown, (await SmartCutJointIntegrity.DecodeAsync(output)).DecoderErrorLines);
    }

    // serves-spec: SPEC-003#I39 - the repro, written first (T-354): an unrelated clip, then the second part of a split whose first
    // pictures need the group before. "breaks" is where this ffmpeg shows the defect in the joined file.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("trim", "x265", ".mp4", true)]
    [InlineData("trim", "x265", ".mkv", true)]
    [InlineData("split", "x265", ".ts", true)]
    [InlineData("trim", "x264open", ".mp4", true)]
    [InlineData("trim", "x264open", ".ts", true)]
    [InlineData("trim", "mpeg2", ".mp4", true)]
    [InlineData("trim", "mpeg2", ".mkv", true)]
    [InlineData("trim", "mpeg2", ".avi", true)]
    [InlineData("trim", "mpeg4", ".mp4", true)]
    [InlineData("remux", "mpeg2", ".mp4", true)]
    [InlineData("remux", "mpeg4", ".mp4", true)]
    [InlineData("remux", "x264open", ".mp4", true)]
    [InlineData("remux", "x264open", ".mkv", true)]
    public async Task Join_OfAnOpenGopPart_AfterAnUnrelatedClip_SaysTheJointMayShowBrokenPictures(
        string maker, string shape, string extension, bool breaks)
    {
        RequireBinaries();
        var (whole, part) = await SecondPartAsync(maker, shape, extension);
        var other = await ClipAsync("other", shape, extension, "testsrc2", 4);

        var result = await JoinAsync(new[] { other, part }, extension);

        var (unknown, errors) = await BrokenAsync(result.OutputPath!, other, whole);
        _output.WriteLine($"{maker} {shape}{extension}: frames in neither source {unknown}, decode errors {errors}, warning: {result.Warning}");
        if (breaks)
        {
            (unknown + errors).Should().BePositive("the joint of this shape is broken, which is what the result has to say");
        }

        result.Warning.Should().NotBeNull().And.Contain("Clip 2 ").And.Contain(Note);
    }

    // serves-spec: SPEC-003#I39 - the app's own MP4 and Matroska parts of an open-GOP video hold no picture from before their
    // keyframe (T-372): their joint after an unrelated clip is whole, and nothing is said.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("x265", ".mp4")]
    [InlineData("x265", ".mkv")]
    [InlineData("x264open", ".mp4")]
    [InlineData("x264open", ".mkv")]
    public async Task Join_OfTheAppsOwnOpenGopPart_AfterAnUnrelatedClip_IsWhole_AndSaysNothing(string shape, string extension)
    {
        RequireBinaries();
        var (whole, parts) = await SplitAsync(shape, extension);
        var other = await ClipAsync("other", shape, extension, "testsrc2", 4);

        var result = await JoinAsync(new[] { other, parts[1] }, extension);

        (await BrokenAsync(result.OutputPath!, other, whole)).Should().Be((0, 0));
        result.Warning.Should().BeNull();
    }

    // serves-spec: SPEC-003#I39 - the parts joined back in order still give the source's frames.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("x265", ".mp4")]
    [InlineData("x265", ".mkv")]
    public async Task Join_OfTheOpenGopPartsInOrder_GivesTheSourcesFrames(string shape, string extension)
    {
        RequireBinaries();
        var (whole, parts) = await SplitAsync(shape, extension);

        var result = await JoinAsync(parts, extension);

        (await FramesAsync(result.OutputPath!)).Should().Equal(await FramesAsync(whole));
    }

    // serves-spec: SPEC-003#I41 - the repro, written first (T-393): the app's own parts of an open-GOP video, joined back in order.
    // The split keeps the keyframe at a cut in both parts; with the second copy in the file an H.264 decoder read the whole group
    // after it wrong (58 pictures in neither source, nothing said), and MPEG-2 and MPEG-4 showed one picture twice.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    // "repeats" counts the cuts whose keyframe is in both parts. At a cut where it is not (the encoder put no picture before that
    // keyframe, or a transport stream's split, which keeps it once) the next part is placed after the longer of picture and sound,
    // as before, so the times are compared only where every joint repeats.
    [InlineData("x264open", ".mp4", new[] { 6.0 }, 1)]
    [InlineData("x264open", ".mkv", new[] { 6.0 }, 1)]
    [InlineData("x264open", ".mov", new[] { 6.0 }, 1)]
    [InlineData("x264open", ".ts", new[] { 6.0 }, 0)]
    [InlineData("x265", ".mp4", new[] { 6.0 }, 1)]
    [InlineData("x265", ".mkv", new[] { 6.0 }, 1)]
    [InlineData("mpeg2", ".mp4", new[] { 6.0 }, 1)]
    [InlineData("mpeg2", ".mkv", new[] { 6.0 }, 1)]
    [InlineData("mpeg4", ".mp4", new[] { 6.0 }, 1)]
    [InlineData("x264open", ".mp4", new[] { 2.0, 6.0, 8.0 }, 3)] // three joints
    [InlineData("x264open", ".mkv", new[] { 2.0, 6.0, 8.0 }, 3)]
    [InlineData("x264open", ".mp4", new[] { 4.0, 8.0 }, 1)] // a joint that repeats behind one that does not
    [InlineData("x264open", ".mkv", new[] { 2.0, 4.0, 6.0, 8.0, 10.0 }, 3)] // parts of one group each
    public async Task Join_OfAllTheAppsPartsInOrder_IsTheSource_PictureAndSound(
        string shape, string extension, double[] cuts, int repeats)
    {
        RequireBinaries();
        var (whole, parts) = await SplitWithSoundAsync(shape, extension, cuts);
        var held = 0;
        foreach (var part in parts)
        {
            held += (await PacketTimesAsync(part, "v:0")).Count;
        }

        (held - (await PacketTimesAsync(whole, "v:0")).Count).Should().Be(repeats, "precondition");

        var result = await JoinAsync(parts, extension);

        var source = await FramesAsync(whole);
        var joined = await FramesAsync(result.OutputPath!);
        _output.WriteLine($"{shape}{extension}: source {source.Count}, joined {joined.Count}, in neither {joined.Except(source).Count()}");
        joined.Should().Equal(source);
        (await SmartCutJointIntegrity.DecodeAsync(result.OutputPath!)).DecoderErrorLines.Should().Be(0);
        if (repeats == cuts.Length)
        {
            await ShouldHoldTheSourcesTimesAsync(result.OutputPath!, whole, "v:0");
            await ShouldHoldTheSourcesTimesAsync(result.OutputPath!, whole, "a:0");
        }
    }

    // serves-spec: SPEC-003#I41 - only a joint where the next clip repeats the keyframe the one before ends with loses a packet:
    // parts out of order, a part twice and parts with one between them left out hold every picture each of them holds alone.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mp4", new[] { 1, 0 })]
    [InlineData(".mp4", new[] { 0, 0 })]
    [InlineData(".mp4", new[] { 1, 1 })]
    [InlineData(".mkv", new[] { 0, 2 })]
    public async Task Join_OfPartsThatDoNotFollowEachOther_KeepsEveryPacket(string extension, int[] order)
    {
        RequireBinaries();
        var (_, parts) = await SplitWithSoundAsync("x264open", extension, new[] { 4.0, 8.0 });
        var clips = order.Select(i => parts[i]).ToArray();

        var result = await JoinAsync(clips, extension);

        var held = 0;
        foreach (var clip in clips)
        {
            held += (await PacketTimesAsync(clip, "v:0")).Count;
        }

        (await PacketTimesAsync(result.OutputPath!, "v:0")).Should().HaveCount(held);
    }

    // serves-spec: SPEC-003#I41 - ffmpeg moves every time of a join up by what clip 1 holds before zero (hidden footage here,
    // the sound's priming below) before the filter sees it, so the copy is looked for from the picture's first packet.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_OfThePartsOfATrimmedVideo_WhoseFirstHidesItsStart_IsWholeInMatroska()
    {
        RequireBinaries();
        var whole = await SourceWithSoundAsync("x264open", ".mp4", 12);
        var trimmed = In("trimmed.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-ss", "1").Input(whole).Raw("-c", "copy")
            .Output(trimmed));
        var parts = await SplitAsync(trimmed, new[] { 5.0 });

        var result = await JoinAsync(parts, ".mkv");

        (await FramesAsync(result.OutputPath!)).Should().Equal(await FramesAsync(whole), "a Matroska file shows what the trim hid");
        (await SmartCutJointIntegrity.DecodeAsync(result.OutputPath!)).DecoderErrorLines.Should().Be(0);
    }

    // serves-spec: SPEC-003#I41 - the last part is one picture, the keyframe itself: the window round it is narrower than the
    // sound's priming.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mp4", 48000)]
    [InlineData(".mkv", 8000)]
    public async Task Join_WhereTheLastPartIsOnlyTheRepeatedPicture_HoldsItOnce(string extension, int sampleRate)
    {
        RequireBinaries();
        var whole = await SourceWithSoundAsync("x264open", extension, 241.0 / 30, sampleRate);
        var parts = await SplitAsync(whole, new[] { 8.0 });
        var source = await PacketTimesAsync(whole, "v:0");
        ((await PacketTimesAsync(parts[0], "v:0")).Count + (await PacketTimesAsync(parts[1], "v:0")).Count)
            .Should().Be(source.Count + 1, "precondition: the keyframe is in both parts");

        var result = await JoinAsync(parts, extension);

        (await PacketTimesAsync(result.OutputPath!, "v:0")).Should().HaveCount(source.Count);
        (await FramesAsync(result.OutputPath!)).Should().Equal(await FramesAsync(whole));
    }

    /// <summary>A clip of the given length with sound.</summary>
    private async Task<string> SourceWithSoundAsync(string shape, string extension, double seconds, int sampleRate = 48000)
    {
        var whole = In("whole" + extension);
        var length = seconds.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", $"testsrc=duration={length}:size=320x240:rate=30")
            .Raw("-f", "lavfi", "-i", $"sine=duration={length}:sample_rate={sampleRate}")
            .Raw(Encoder(shape)).Raw("-pix_fmt", "yuv420p", "-c:a", "aac")
            .Output(whole));
        return whole;
    }

    /// <summary>Every part of the app's own split of a file.</summary>
    private async Task<string[]> SplitAsync(string path, double[] cuts)
    {
        var split = await new SplitEngine(Runner(), Probe()).SplitAsync(new SplitRequest(
            path, cuts.Select(c => TimeSpan.FromSeconds(c)).ToArray(), In("parts")));
        var parts = split.Segments.Select(s => s.Path).ToArray();
        parts.Should().HaveCount(cuts.Length + 1);
        return parts;
    }

    /// <summary>A 12 s clip with sound and every part of the app's own split of it.</summary>
    private async Task<(string Whole, string[] Parts)> SplitWithSoundAsync(string shape, string extension, double[] cuts)
    {
        var whole = await SourceWithSoundAsync(shape, extension, 12);
        return (whole, await SplitAsync(whole, cuts));
    }

    /// <summary>The presentation times of a stream's packets, in seconds, in order of time.</summary>
    private static async Task<IReadOnlyList<double>> PacketTimesAsync(string path, string stream)
    {
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(FfmpegArgs.ForFfprobe()
            .Raw("-v", "error", "-select_streams", stream, "-show_entries", "packet=pts_time", "-print_format", "json")
            .Input(path));
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("packets").EnumerateArray()
            .Select(p => double.Parse(p.GetProperty("pts_time").GetString()!, System.Globalization.CultureInfo.InvariantCulture))
            .OrderBy(t => t)
            .ToList();
    }

    /// <summary>The joined stream holds a packet at each of the source's times, all moved by one same offset at most.</summary>
    private static async Task ShouldHoldTheSourcesTimesAsync(string joined, string whole, string stream)
    {
        var source = await PacketTimesAsync(whole, stream);
        var times = await PacketTimesAsync(joined, stream);
        times.Should().HaveCount(source.Count, stream);
        var offset = times[0] - source[0];
        times.Zip(source, (t, s) => Math.Abs(t - s - offset)).Max()
            .Should().BeLessThan(0.003, "{0}: a packet after a joint keeps its time (Matroska rounds to 1 ms)", stream);
    }

    // serves-spec: SPEC-003#I39 - the same for parts that keep their leading pictures, as a plain stream copy writes them: they
    // decode against the part before them, and the result's note says only that they may not.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("x265", ".mp4")]
    [InlineData("mpeg2", ".mp4")]
    public async Task Join_OfTrimmedOpenGopPartsInOrder_GivesNoFrameThatIsNotTheSources(string shape, string extension)
    {
        RequireBinaries();
        var (whole, part) = await TrimAsync(shape, extension);
        var first = In("first" + extension);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(whole).Raw("-t", "5.9", "-c", "copy").Output(first));

        var result = await JoinAsync(new[] { first, part }, extension);

        var known = (await FramesAsync(whole)).ToHashSet();
        var frames = await FramesAsync(result.OutputPath!);
        frames.Should().OnlyContain(f => known.Contains(f));
        frames.Distinct().Should().HaveCount(known.Count, "every picture of the source is there");
    }

    // serves-spec: SPEC-003#I39 - a clip that opens on nothing from before it, and an open-GOP part in first place, say nothing.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("trim", "x265closed", ".mp4")]
    [InlineData("split", "x265closed", ".mkv")]
    [InlineData("trim", "x264closed", ".mp4")]
    [InlineData("split", "x264closed", ".ts")]
    [InlineData("trim", "x264open", ".avi")] // the cut leaves no leading picture, and an AVI has no shown times to say so
    public async Task Join_OfAClosedGopPart_AfterAnUnrelatedClip_SaysNothing(string maker, string shape, string extension)
    {
        RequireBinaries();
        var (_, part) = await SecondPartAsync(maker, shape, extension);
        var other = await ClipAsync("other", shape, extension, "testsrc2", 4);

        var result = await JoinAsync(new[] { other, part }, extension);

        result.Warning.Should().BeNull();
    }

    // serves-spec: SPEC-003#I39 - a file that starts between keyframes, as the tail of a capture does: a transport stream cut on
    // a packet boundary 45% in. Its first pictures are coded from ones it does not hold.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("x264closed")]
    [InlineData("x264open")]
    [InlineData("x265")]
    [InlineData("mpeg2")]
    public async Task Join_OfATransportStreamThatStartsBetweenKeyframes_SaysTheJointMayShowBrokenPictures(string shape)
    {
        RequireBinaries();
        const int packet = 188;
        var whole = await ClipAsync("whole", shape, ".ts", "testsrc", 12);
        var bytes = await File.ReadAllBytesAsync(whole);
        var tail = In("tail.ts");
        await File.WriteAllBytesAsync(tail, bytes[(bytes.Length / packet * 45 / 100 * packet)..]);
        var other = await ClipAsync("other", shape, ".ts", "testsrc2", 4);

        var result = await JoinAsync(new[] { other, tail }, ".ts");

        var (unknown, errors) = await BrokenAsync(result.OutputPath!, other, whole);
        _output.WriteLine($"mid-group {shape}: frames in neither source {unknown}, decode errors {errors}, warning: {result.Warning}");
        (unknown + errors).Should().BePositive("the joint of this shape is broken, which is what the result has to say");
        result.Warning.Should().NotBeNull().And.Contain("Clip 2 ").And.Contain(Note);
    }

    // serves-spec: SPEC-003#I39 - MPEG-2's group header is optional: with every one blanked, the B picture stored behind the
    // part's first I picture is still read.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_OfAnMpeg2PartWithNoGroupHeader_SaysTheJointMayShowBrokenPictures()
    {
        RequireBinaries();
        var (whole, part) = await TrimAsync("mpeg2", ".ts");
        var other = await ClipAsync("other", "mpeg2", ".ts", "testsrc2", 4);
        foreach (var path in new[] { whole, part, other })
        {
            var bytes = await File.ReadAllBytesAsync(path);
            for (var i = 0; i + 8 <= bytes.Length; i++)
            {
                if (bytes[i] == 0 && bytes[i + 1] == 0 && bytes[i + 2] == 1 && bytes[i + 3] == 0xB8)
                {
                    Array.Clear(bytes, i, 8); // zero stuffing is allowed between start codes
                }
            }

            await File.WriteAllBytesAsync(path, bytes);
        }

        var result = await JoinAsync(new[] { other, part }, ".ts");

        var (unknown, errors) = await BrokenAsync(result.OutputPath!, other, whole);
        _output.WriteLine($"mpeg2 with no GOP header: frames in neither source {unknown}, decode errors {errors}, warning: {result.Warning}");
        (unknown + errors).Should().BePositive("the joint is broken, which is what the result has to say");
        result.Warning.Should().NotBeNull().And.Contain("Clip 2 ").And.Contain(Note);
    }

    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Join_WithTheOpenGopPartFirst_SaysNothing()
    {
        RequireBinaries();
        var (_, part) = await TrimAsync("x265", ".mp4");
        var other = await ClipAsync("other", "x265", ".mp4", "testsrc2", 4);

        var result = await JoinAsync(new[] { part, other }, ".mp4");

        (result.Warning ?? string.Empty).Should().NotContain(Note);
    }
}
