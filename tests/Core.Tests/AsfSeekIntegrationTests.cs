using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>The synthetic <c>.wmv</c> sources of <see cref="AsfSeekIntegrationTests"/>: 14 s of testsrc at 30 fps with a sine, made once per run.</summary>
public sealed class AsfFixtures : IDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<Task<string>>> _made = new();

    public string Dir { get; } = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "vsj-asf-" + Guid.NewGuid().ToString("N"))).FullName;

    public Task<string> GetAsync(string shape) => _made.GetOrAdd(shape, key => new Lazy<Task<string>>(() => MakeAsync(key))).Value;

    private Task<string> MakeAsync(string shape) => shape switch
    {
        // The two files of the ticket. H.264 in ASF gives its packets no presentation time and has a video delay of 2.
        "wmv2" => EncodeAsync(shape, "-c:v", "wmv2", "-g", "30"),
        "h264" => EncodeAsync(shape, "-c:v", "libx264", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0"),

        // Keyframes closer together than the index's one entry a second: no aim of a seek lands on some of them.
        "wmv2g15" => EncodeAsync(shape, "-c:v", "wmv2", "-g", "15"),
        "h264g3" => EncodeAsync(shape, "-c:v", "libx264", "-g", "3", "-keyint_min", "3", "-sc_threshold", "0"),

        // B-frames whose keyframe alone has no presentation time (closed groups, so packets and pictures count alike).
        "mpeg4" => EncodeAsync(shape, "-c:v", "mpeg4", "-bf", "2", "-g", "30", "-flags", "+cgop", "-sc_threshold", "1000000000"),

        // A file whose first picture is at 2.5 s.
        "startslate" => EncodeAsync(shape, "-c:v", "wmv2", "-g", "20", "-output_ts_offset", "2.5"),

        // Chapters from 0, 3 and 4.5 s.
        "chapters" => WithChaptersAsync(),

        "noindex" => EditAsync("wmv2", shape, AsfFile.Remove),
        "noindexh264" => EditAsync("h264", shape, AsfFile.Remove),
        "lateindex" => EditAsync("wmv2g15", shape, bytes =>
        {
            AsfFile.PointLater(bytes, 3).Should().BeGreaterThan(14, "precondition: an entry a second");
            return bytes;
        }),

        // The sound stored 2.9 s ahead of the picture (ffmpeg's preroll is 3.1 s), as Windows' own encoder leaves it after a quiet stretch.
        "soundahead" => EditAsync("latepicture", shape, bytes =>
        {
            AsfFile.DelaySound(bytes, 2, 2900).Should().BeGreaterThan(200, "precondition: the sound is stream 2");
            return bytes;
        }),
        "latepicture" => LatePictureAsync(),

        // Sound only: no keyframes to cut at.
        "soundonly" => EncodeAsync(shape, "-vn"),

        // H.264 without B-frames or sound: the one .wmv Exact used to take.
        "silent" => EncodeAsync(shape, "-an", "-c:v", "libx264", "-bf", "0", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0"),
        "cover" => WithCoverAsync("h264", shape),
        // T-343: the cover ahead of the video, so the file's first video stream is the cover.
        "coverfirst" => WithCoverAsync("h264", shape, first: true),
        "coverfirstwmv2" => WithCoverAsync("wmv2", shape, first: true),
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "unknown fixture shape"),
    };

    private async Task<string> EncodeAsync(string name, params string[] options)
    {
        var path = Path.Combine(Dir, name + ".wmv");
        await RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=size=320x240:rate=30:duration=14")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:duration=14")
            .Raw(options).Raw("-pix_fmt", "yuv420p", "-c:a", "wmav2").Output(path));
        return path;
    }

    /// <summary>The picture 2.9 s after the sound: moving the sound's times on by as much makes it stored that much ahead.</summary>
    private async Task<string> LatePictureAsync()
    {
        var path = Path.Combine(Dir, "latepicture.wmv");
        await RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error")
            .Raw("-itsoffset", "2.9", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=30:duration=14")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:duration=14")
            .Raw("-map", "0:v", "-map", "1:a", "-c:v", "wmv2", "-g", "15", "-pix_fmt", "yuv420p", "-c:a", "wmav2").Output(path));
        return path;
    }

    private async Task<string> WithChaptersAsync()
    {
        var meta = Path.Combine(Dir, "chapters.txt");
        await File.WriteAllTextAsync(meta, ";FFMETADATA1\n" + string.Concat(new[] { (0, 3000), (3000, 4500), (4500, 14000) }
            .Select(c => $"[CHAPTER]\nTIMEBASE=1/1000\nSTART={c.Item1}\nEND={c.Item2}\ntitle=c{c.Item1}\n")));
        var path = Path.Combine(Dir, "chapters.wmv");
        await RunAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(await GetAsync("wmv2")).Input(meta)
            .Raw("-map", "0", "-map_chapters", "1", "-c", "copy").Output(path));
        return path;
    }

    private async Task<string> WithCoverAsync(string source, string name, bool first = false)
    {
        var jpeg = Path.Combine(Dir, name + ".jpg");
        await RunAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=64x64", "-frames:v", "1").Output(jpeg));
        var bytes = await File.ReadAllBytesAsync(jpeg);
        return await EditAsync(source, name, file => AsfFile.WithCover(file, bytes, first));
    }

    private async Task<string> EditAsync(string source, string name, Func<byte[], byte[]> edit)
    {
        var path = Path.Combine(Dir, name + ".wmv");
        await File.WriteAllBytesAsync(path, edit(await File.ReadAllBytesAsync(await GetAsync(source))));
        return path;
    }

    private static async Task RunAsync(FfmpegArgs args)
    {
        var run = await LosslessBoundaryFixtures.Runner().RunAsync(args);
        run.ExitCode.Should().Be(0, run.StdErrText);
    }

    public void Dispose()
    {
        try { Directory.Delete(Dir, recursive: true); } catch { /* best-effort */ }
    }
}

/// <summary>
/// T-337 (SPEC-001 I78) with the real ffmpeg: every part of a <c>.wmv</c> starts on its planned keyframe and holds its planned pictures,
/// whichever parts are written. A part is compared with its source packet by packet (stream copy keeps their bytes), since most of these
/// files give their packets no presentation time; its first decoded picture must be the source's too.
/// </summary>
public sealed class AsfSeekIntegrationTests : IClassFixture<AsfFixtures>, IDisposable
{
    private readonly AsfFixtures _fx;
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public AsfSeekIntegrationTests(AsfFixtures fx, ITestOutputHelper output)
    {
        _fx = fx;
        _output = output;
        _dir = Directory.CreateDirectory(Path.Combine(fx.Dir, "run-" + Guid.NewGuid().ToString("N"))).FullName;
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private readonly record struct Packet(string Hash, double Seconds, bool Key);

    private void RequireBinaries()
    {
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    private static FfmpegBinaryLocator Locator() => new(ffmpegOverride: FfmpegTestBinaries.Ffmpeg, ffprobeOverride: FfmpegTestBinaries.Ffprobe);

    private static MediaProbe Probe() => new(new FfprobeRunner(Locator()));

    /// <summary>The commands the engine ran, in the order they were started.</summary>
    private readonly ConcurrentQueue<IReadOnlyList<string>> _runs = new();

    private sealed class ListeningRunner : IFfmpegRunner
    {
        private readonly FfmpegRunner _inner = new(Locator());
        private readonly ConcurrentQueue<IReadOnlyList<string>> _runs;

        public ListeningRunner(ConcurrentQueue<IReadOnlyList<string>> runs) => _runs = runs;

        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            _runs.Enqueue(args.ToList().ToList());
            return _inner.RunAsync(args, totalDuration, progress, ct);
        }
    }

    private SplitEngine Engine(MediaProbe probe) => new(
        new ListeningRunner(_runs), probe, new ErrorLogWriter(Path.Combine(_dir, "logs")), new FakeDiskSpaceProbe(long.MaxValue), new KeepOriginalBackupDisposer());

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private static async Task<IReadOnlyList<Packet>> PacketsAsync(string path, string stream = "V:0")
    {
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(FfmpegArgs.ForFfprobe()
            .Raw("-v", "error", "-select_streams", stream, "-show_data_hash", "md5")
            .Raw("-show_entries", "packet=pts_time,dts_time,flags,data_hash", "-print_format", "json").Input(path));
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("packets").EnumerateArray().Select(p => new Packet(
            p.GetProperty("data_hash").GetString()!,
            p.TryGetProperty("pts_time", out var t) || p.TryGetProperty("dts_time", out t) ? double.Parse(t.GetString()!, CultureInfo.InvariantCulture) : double.NaN,
            p.GetProperty("flags").GetString()!.Contains('K'))).ToList();
    }

    /// <summary>The planned parts as ranges of the source's video packets, from the engine's own snap of <paramref name="cuts"/>.</summary>
    private static async Task<IReadOnlyList<(int From, int To, double Start)>> PlanAsync(MediaProbe probe, string source, IReadOnlyList<Packet> packets, double[] cuts)
    {
        var keyframes = await probe.GetKeyframesAsync(source);
        var starts = new List<(int, double)> { (0, 0) };
        foreach (var snapped in cuts.Select(c => probe.SnapToNearestKeyframe(keyframes, S(c)).Snapped.TotalSeconds))
        {
            var at = packets.ToList().FindIndex(p => p.Key && Math.Abs(p.Seconds - snapped) < 0.0015);
            at.Should().BeGreaterThan(0, $"precondition: the cut at {snapped} s is a keyframe of the file");
            starts.Add((at, snapped));
        }

        return starts.Select((s, i) => (s.Item1, i + 1 < starts.Count ? starts[i + 1].Item1 : packets.Count, s.Item2)).ToList();
    }

    /// <summary>
    /// Where the picture of a part of <paramref name="source"/> is: the source's own place. A part keeps the source's order, and ffmpeg
    /// writes a cover into an ASF file as a plain video, so in a part of a file with its cover first <c>V:0</c> is the cover (T-343).
    /// </summary>
    private static async Task<string> PictureOfAPartAsync(string source) =>
        "v:" + ((ProbeResult.ProbeSucceeded)await Probe().ProbeAsync(source)).Info.PictureOrdinal.ToString(CultureInfo.InvariantCulture);

    private async Task AssertPartAsync(string source, IReadOnlyList<Packet> packets, (int From, int To, double Start) plan, string part, string name)
    {
        var picture = await PictureOfAPartAsync(source);
        var reading = (Got: PacketsAsync(part, picture), Source: LosslessBoundary.FramesAsync(source, _dir), Part: LosslessBoundary.FramesAsync(part, _dir, picture));
        var got = await reading.Got;
        var first = packets.ToList().FindIndex(p => p.Hash == (got.Count > 0 ? got[0].Hash : ""));
        var what = $"{name}: {got.Count} pictures from source picture {first}, planned {plan.To - plan.From} from {plan.From}";
        _output.WriteLine(what);

        first.Should().Be(plan.From, "the part starts on its planned keyframe; " + what);
        got.Select(p => p.Hash).Should().Equal(packets.Skip(plan.From).Take(plan.To - plan.From).Select(p => p.Hash), what);

        (await reading.Part)[0].Hash.Should().Be((await reading.Source)[plan.From].Hash, "its first picture is the source's at the keyframe; " + what);
    }

    private async Task<SplitResult> SplitAsync(MediaProbe probe, string source, double[] cuts, params int[] parts)
    {
        var result = await Engine(probe).SplitAsync(new SplitRequest(
            source, cuts.Select(S).ToList(), Path.Combine(_dir, "out" + string.Concat(parts)), SelectedSegmentIndices: parts.Length == 0 ? null : parts));
        result.Warnings.Should().NotContain(w => w.Contains("may not start on its keyframe", StringComparison.Ordinal));
        return result;
    }

    // serves-spec: SPEC-001#I78 - T-337 repro: the parts after the first began one or two keyframe groups early, since the file's index names
    // a packet per second and a seek to a keyframe finds the entry before it (the selected parts), or came out as a single file (all parts,
    // through the segment muxer, of a file whose packets have no presentation time).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("wmv2", 3.0, 9.0, true)]
    [InlineData("h264", 3.0, 9.0, true)]
    [InlineData("wmv2g15", 8.5, 9.0, true)]
    [InlineData("h264g3", 0.2, 8.1, true)]
    [InlineData("mpeg4", 3.0, 9.0, true)]
    [InlineData("startslate", 5.8, 11.9, true)]
    [InlineData("noindex", 3.0, 9.0, true)]
    [InlineData("noindexh264", 3.0, 9.0, false)]
    [InlineData("soundahead", 9.0, 12.0, true)]
    [InlineData("lateindex", 7.5, 9.5, false)]
    [InlineData("cover", 3.0, 9.0, false)]
    [InlineData("coverfirst", 3.0, 9.0, false)]
    [InlineData("coverfirstwmv2", 5.0, 12.9, false)]
    public async Task EveryPart_OfAWmv_StartsOnItsKeyframe_AndHoldsItsPictures(string shape, double cut1, double cut2, bool lastPartIsSought)
    {
        RequireBinaries();
        var source = await _fx.GetAsync(shape);
        var probe = Probe();
        (await probe.GetSeekLandingAsync(source, S(1))).Should().NotBeNull("precondition: the demuxer can say where a seek lands in this file");
        var packets = await PacketsAsync(source);
        var cuts = new[] { cut1, cut2 };
        var plan = await PlanAsync(probe, source, packets, cuts);

        var results = await Task.WhenAll(
            SplitAsync(probe, source, cuts), SplitAsync(probe, source, cuts, 2), SplitAsync(probe, source, cuts, 3));

        results[0].Segments.Should().HaveCount(3);
        _runs.Where(r => r[^1].EndsWith("part003.wmv", StringComparison.Ordinal)).Should().HaveCount(2)
            .And.OnlyContain(r => r.Count(t => t == "-ss") == (lastPartIsSought ? 2 : 1), "the route this shape is here to prove");
        await Task.WhenAll(results[0].Segments
            .Select((segment, i) => AssertPartAsync(source, packets, plan[i], segment.Path, $"{shape} all parts, part {i + 1}"))
            .Append(AssertPartAsync(source, packets, plan[1], results[1].Segments.Single().Path, $"{shape} part 2 alone"))
            .Append(AssertPartAsync(source, packets, plan[2], results[2].Segments.Single().Path, $"{shape} part 3 alone")));
    }

    // serves-spec: SPEC-001#I78 - the sound: every packet is in exactly one part, in its order, and keeps its distance to the picture. A file
    // whose sound is stored seconds ahead of its picture lost up to 1.5 s of it at the start of each part when the seek went only as far
    // back as the picture needs (found by the review, on a file Windows' own encoder wrote).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("wmv2", 3)]
    [InlineData("h264", 3)]
    [InlineData("soundahead", 3)]
    [InlineData("coverfirst", 0)] // a file with a cover is read from its start for each part
    public async Task TheSound_OfAWmv_IsSplitWithoutALossOrARepeat_AndStaysInStep(string shape, int sought)
    {
        RequireBinaries();
        var source = await _fx.GetAsync(shape);
        var probe = Probe();
        var sound = await PacketsAsync(source, "a:0");
        var cuts = new[] { 8.0, 10.0, 12.0 };
        var plan = await PlanAsync(probe, source, await PacketsAsync(source), cuts);

        var result = await SplitAsync(probe, source, cuts);

        _runs.Count(r => r.Count(t => t == "-ss") == 2).Should().Be(sought, "the parts after the first are sought, unless a cover forbids it");
        var picture = await PictureOfAPartAsync(source);
        var parts = await Task.WhenAll(result.Segments.Select(s => PacketsAsync(s.Path, "a:0")));
        parts.SelectMany(p => p.Select(x => x.Hash)).Should().Equal(sound.Select(x => x.Hash), "every sound packet is in one part");
        for (var i = 1; i < parts.Length; i++)
        {
            var at = parts.Take(i).Sum(p => p.Count);
            var firstPicture = (await PacketsAsync(result.Segments[i].Path, picture))[0].Seconds;
            (parts[i][0].Seconds - firstPicture).Should().BeApproximately(sound[at].Seconds - plan[i].Start, 0.0021, $"part {i + 1} keeps its sound in step");
        }
    }

    // serves-spec: SPEC-001#I78 (boundary) - a file with no picture is still split without losing or repeating any sound.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AllParts_OfAFileWithSoundOnly_HoldEverySoundPacketOnce()
    {
        RequireBinaries();
        var source = await _fx.GetAsync("soundonly");
        var probe = Probe();
        (await probe.GetKeyframesAsync(source)).Should().BeEmpty("precondition: nothing to snap to");

        var result = await SplitAsync(probe, source, new[] { 5.0, 9.0 });

        result.Segments.Should().HaveCount(3);
        var parts = await Task.WhenAll(result.Segments.Select(s => PacketsAsync(s.Path, "a:0")));
        parts.SelectMany(p => p.Select(x => x.Hash)).Should().Equal((await PacketsAsync(source, "a:0")).Select(x => x.Hash));
    }

    // serves-spec: SPEC-001#I78 - a chapter keeps its place in a selected part (the plain seek's was right only because -to was).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task ASelectedPart_OfAWmv_KeepsItsChaptersWhereTheyWere()
    {
        RequireBinaries();
        var result = await SplitAsync(Probe(), await _fx.GetAsync("chapters"), new[] { 4.0 }, 2);

        var starts = await LosslessBoundary.ChapterStartsAsync(result.Segments.Single().Path);
        starts.Should().HaveCount(2);
        starts[1].Should().BeApproximately(4.5 - 4.046, 0.002, "the chapter at 4.5 s, in a part that starts at 4.046 s");
    }

    // serves-spec: SPEC-001#I78 - a cover picture is still in every part (a seek with a drop after it lost it).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("cover", "v:1")]
    [InlineData("coverfirst", "v:0")]
    public async Task EveryPart_OfAWmvWithACover_HoldsTheCover(string shape, string coverStream)
    {
        RequireBinaries();
        var source = await _fx.GetAsync(shape);
        var info = (await Probe().ProbeAsync(source)).Should().BeOfType<ProbeResult.ProbeSucceeded>().Which.Info;
        info.VideoStreams.Select(v => v.IsCoverPicture).Should().Equal(new[] { false, true }, "precondition: the file has a cover, listed last");
        var cover = (await PacketsAsync(source, coverStream)).Single().Hash;

        var result = await SplitAsync(Probe(), source, new[] { 3.0, 5.0 });

        foreach (var segment in result.Segments)
        {
            (await PacketsAsync(segment.Path, coverStream)).Should().ContainSingle().Which.Hash.Should().Be(cover);
        }
    }

    // serves-spec: SPEC-004#I66 - T-343 repro: the keyframe scan read the first video stream, which was the cover: no keyframe list.
    [Trait("serves-spec", "SPEC-004")]
    [SkippableTheory]
    [InlineData("coverfirst")]
    [InlineData("coverfirstwmv2")]
    public async Task AWmv_WithItsCoverBeforeItsVideo_ListsTheVideosKeyframes(string shape)
    {
        RequireBinaries();
        var source = await _fx.GetAsync(shape);
        var first = (await PacketsAsync(source, "v:0")).Single();
        double.IsNaN(first.Seconds).Should().BeTrue("precondition: the first video stream is the cover, one packet with no time");
        var wanted = (await PacketsAsync(source)).Where(p => p.Key).Select(p => p.Seconds).ToList();
        wanted.Should().HaveCountGreaterThan(10, "precondition");

        var keyframes = await Probe().GetKeyframesAsync(source);

        keyframes.Select(k => k.TotalSeconds).Should().Equal(wanted, (got, want) => Math.Abs(got - want) < 0.0015);
    }

    // serves-spec: SPEC-001#I78 - the other screen: a Bulk Cut lossless row on both files of the ticket.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("wmv2")]
    [InlineData("h264")]
    [InlineData("coverfirst")]
    public async Task ABulkLosslessRow_OnAWmv_StartsAtTheSnappedIntro(string shape)
    {
        RequireBinaries();
        var source = await _fx.GetAsync(shape);
        var probe = Probe();
        var packets = await PacketsAsync(source);
        var plan = await PlanAsync(probe, source, packets, new[] { 3.0, 6.0 });
        var disposer = new KeepOriginalBackupDisposer();
        var disk = new FakeDiskSpaceProbe(long.MaxValue);
        var batch = new BulkTrimEngine(
            Engine(probe), new KeptMiddleRequestBuilder(probe), disk, new SmartCutEngine(new FfmpegRunner(Locator()), probe), disposer);

        var result = await batch.RunAsync(
            new[] { new BulkTrimItem(source, S(3.0), S(6.0), Path.Combine(_dir, "trimmed.wmv")) }, new BulkTrimOptions(Precision: CutPrecision.Lossless));

        result.Items.Single().Outcome.Should().Be(ItemOutcome.Done);
        await AssertPartAsync(source, packets, plan[1], result.Items.Single().OutputPath!, $"{shape} bulk row");
    }

    // serves-spec: SPEC-001#I46 - T-337: an Exact row on a .wmv that only trims the end took the concat's inpoint, a seek like the others: it
    // began a keyframe group early (104 pictures from picture 60, for 74 from 90) and was reported done. It takes the lossless cut and says so.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnExactRow_OnAWmv_ThatOnlyTrimsTheEnd_TakesTheLosslessCut_AndSaysWhy()
    {
        RequireBinaries();
        var source = await _fx.GetAsync("silent");
        var probe = Probe();
        var packets = await PacketsAsync(source);
        var start = packets.Where(p => p.Key).ElementAt(3).Seconds;
        var plan = await PlanAsync(probe, source, packets, new[] { start, 5.4 });
        var disk = new FakeDiskSpaceProbe(long.MaxValue);
        var batch = new BulkTrimEngine(
            Engine(probe), new KeptMiddleRequestBuilder(probe), disk, new SmartCutEngine(new FfmpegRunner(Locator()), probe), new KeepOriginalBackupDisposer());

        var result = await batch.RunAsync(
            new[] { new BulkTrimItem(source, S(start), S(5.4), Path.Combine(_dir, "exact.wmv")) }, new BulkTrimOptions(Precision: CutPrecision.Exact));

        var item = result.Items.Single();
        item.Outcome.Should().Be(ItemOutcome.Done);
        item.Warnings.Should().ContainSingle(w => w.Contains("not supported yet for .wmv files", StringComparison.Ordinal));
        await AssertPartAsync(source, packets, plan[1], item.OutputPath!, "exact row, end only");
    }
}
