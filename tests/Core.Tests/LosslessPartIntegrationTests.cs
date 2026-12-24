using System.Globalization;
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

/// <summary>
/// T-371 (SPEC-001 I82): a lossless part of an MP4, QuickTime or Matroska file holds the pictures and the sound of its own stretch,
/// measured against <see cref="LosslessPartOracle"/>. Every source is synthetic, made in the fixture's temp folder.
/// </summary>
public sealed class LosslessPartIntegrationTests : IClassFixture<LosslessBoundaryFixtures>, IDisposable
{
    private readonly LosslessBoundaryFixtures _fx;
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public LosslessPartIntegrationTests(LosslessBoundaryFixtures fx, ITestOutputHelper output)
    {
        _fx = fx;
        _output = output;
        _dir = Path.Combine(fx.Dir, "part-" + Guid.NewGuid().ToString("N"));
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

    private static MediaProbe Probe() => new(new FfprobeRunner(Locator()));

    private SplitEngine Engine(MediaProbe probe, IFfmpegRunner? runner = null) =>
        new(runner ?? new FfmpegRunner(Locator()), probe, new ErrorLogWriter(Path.Combine(_dir, "logs")));

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private async Task<string> MakeAsync(string name, params string[] tokens)
    {
        var path = Path.Combine(_dir, name);
        var run = await LosslessBoundaryFixtures.Runner().RunAsync(
            FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Raw(tokens).Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return path;
    }

    private static readonly string[] Gop1 = { "-c:v", "libx264", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0", "-pix_fmt", "yuv420p" };

    private static string[] Picture(int seconds, int rate = 30) =>
        new[] { "-f", "lavfi", "-i", $"testsrc=size=320x240:rate={rate}:duration={seconds}" };

    private static string[] Tone(double seconds, int frequency = 440) =>
        new[] { "-f", "lavfi", "-i", string.Create(CultureInfo.InvariantCulture, $"sine=frequency={frequency}:duration={seconds}") };

    private static string[] Join(params string[][] parts) => parts.SelectMany(p => p).ToArray();

    private async Task<string> SubtitlesAsync()
    {
        var path = Path.Combine(_dir, "subs.srt");
        await File.WriteAllTextAsync(path,
            "1\n00:00:00,500 --> 00:00:01,500\none\n\n2\n00:00:02,800 --> 00:00:03,400\nshowing at the cut\n\n" +
            "3\n00:00:04,000 --> 00:00:05,000\nthree\n\n4\n00:00:07,200 --> 00:00:08,000\nfour\n");
        return path;
    }

    /// <summary>The source of a shape: this class's own recipes, else the boundary fixtures'.</summary>
    private async Task<string> SourceAsync(string shape)
    {
        var open264 = new[] { "-c:v", "libx264", "-x264-params", "open-gop=1:keyint=50:min-keyint=50:scenecut=0", "-pix_fmt", "yuv420p" };
        var open265 = new[] { "-c:v", "libx265", "-x265-params", "keyint=50:min-keyint=50:scenecut=0:open-gop=1:log-level=error", "-pix_fmt", "yuv420p" };
        switch (shape)
        {
            case "opengopmkv":
                return await MakeAsync("opengop.mkv", Join(Picture(12, 25), Tone(12), open264, new[] { "-c:a", "aac" }));
            case "opengopsound":
                return await MakeAsync("opengopsound.mp4", Join(Picture(12, 25), Tone(12), open264, new[] { "-c:a", "aac" }));
            case "open265":
                return await MakeAsync("open265.mp4", Join(Picture(12, 25), Tone(12), open265, new[] { "-tag:v", "hvc1", "-c:a", "aac" }));
            case "open265mkv":
                return await MakeAsync("open265.mkv", Join(Picture(12, 25), Tone(12), open265, new[] { "-c:a", "aac" }));
            case "twotracks":
                return await MakeAsync("twotracks.mp4", Join(Picture(10), Tone(10), Tone(4.5, 880), Gop1, new[] { "-map", "0", "-map", "1", "-map", "2", "-c:a", "aac" }));
            case "rate24":
            case "rate30":
                return await MakeAsync(shape + ".mp4", Join(Picture(10, int.Parse(shape.Substring(4), CultureInfo.InvariantCulture)), Tone(10), Gop1,
                    new[] { "-c:a", "aac", "-video_track_timescale", shape.Substring(4) }));
            case "subsmp4":
                return await MakeAsync("subs.mp4", Join(Picture(10), Tone(10), new[] { "-i", await SubtitlesAsync() }, Gop1,
                    new[] { "-c:a", "aac", "-c:s", "mov_text" }));
            case "subsmkv":
                return await MakeAsync("subs.mkv", Join(Picture(10), Tone(10), new[] { "-i", await SubtitlesAsync() }, Gop1,
                    new[] { "-c:a", "aac", "-c:s", "srt" }));
            case "covermkv":
            case "covermp4":
            case "coversubsmkv":
                {
                    var cover = await MakeAsync("cover.jpg", "-f", "lavfi", "-i", "testsrc=size=160x120:rate=1:duration=1", "-frames:v", "1");
                    var source = await SourceAsync(shape == "covermp4" ? "bframes" : shape == "covermkv" ? "mkv" : "subsmkv");
                    return shape == "covermp4"
                        ? await MakeAsync("cover.mp4", "-i", source, "-i", cover, "-map", "0", "-map", "1", "-c", "copy", "-disposition:v:1", "attached_pic")
                        : await MakeAsync(shape + ".mkv", "-i", source, "-map", "0", "-c", "copy",
                            "-attach", cover, "-metadata:s:t", "mimetype=image/jpeg", "-metadata:s:t", "filename=cover.jpg");
                }

            // T-366's file: one cluster per picture keyframe and the sound stored half a second ahead of the picture.
            case "clusterahead":
                {
                    var bytes = MatroskaInterleave.ClusterPerKeyframe(await File.ReadAllBytesAsync(await SourceAsync("mkv")), 500);
                    var path = Path.Combine(_dir, "clusterahead.mkv");
                    await File.WriteAllBytesAsync(path, bytes);
                    return path;
                }

            case "fragmentedlate":
                return await MakeAsync("fraglate.mp4", "-i", await SourceAsync("bframes"), "-map", "0", "-c", "copy",
                    "-output_ts_offset", "1.5", "-movflags", "frag_keyframe+empty_moov");
            case "mkv60":
                return await MakeAsync("native60.mkv", Join(Picture(10, 60), Tone(10),
                    new[] { "-c:v", "libx264", "-g", "60", "-keyint_min", "60", "-sc_threshold", "0", "-pix_fmt", "yuv420p", "-c:a", "aac" }));
            case "burst1hidden":
                return await MakeAsync("burst1hidden.mp4", "-ss", "5", "-i", await SourceAsync("burst1"), "-map", "0", "-c", "copy",
                    "-avoid_negative_ts", "disabled");
            case "timecode":
                return await MakeAsync("timecode.mov", Join(Picture(10), Tone(10), Gop1, new[] { "-c:a", "aac", "-timecode", "01:00:00:00" }));
            case "f4v":
                return await MakeAsync("clip.f4v", "-i", await SourceAsync("bframes"), "-map", "0", "-c", "copy");
            case "webm":
                return await MakeAsync("clip.webm", Join(Picture(10), Tone(10), new[] { "-c:v", "libvpx-vp9", "-g", "30", "-keyint_min", "30", "-c:a", "libopus" }));
            case "deck":
                // One picture every 3 s, each a keyframe every other one, its sound stored far ahead of it.
                return await MakeAsync("deck.mkv", Join(Picture(60), Tone(60),
                    new[] { "-vf", "select='not(mod(n,90))'", "-fps_mode", "vfr", "-c:v", "libx264", "-g", "3", "-keyint_min", "3", "-sc_threshold", "0", "-bf", "1", "-pix_fmt", "yuv420p", "-c:a", "aac" }));
            default:
                return await _fx.GetAsync(shape);
        }
    }

    private sealed record Planned(string Source, IReadOnlyList<TimeSpan> Cuts, LosslessPartOracle.Media Media, IReadOnlyList<bool> OpenAtEnd);

    /// <summary>The source, its cuts snapped to keyframes as the engine snaps them, and which of them have leading pictures.</summary>
    private async Task<Planned> PlanAsync(MediaProbe probe, string source, params double[] wanted)
    {
        var keyframes = await probe.GetKeyframesAsync(source);
        var cuts = wanted.Select(c => probe.SnapToNearestKeyframe(keyframes, S(c)).Snapped)
            .Where(c => c > keyframes[0]).Distinct().Order().ToList();
        var open = new List<bool>();
        foreach (var cut in cuts)
        {
            open.Add((await probe.GetKeyframeEdgeAsync(source, cut))!.HasLeadingPictures);
        }

        return new Planned(source, cuts, await LosslessPartOracle.ReadAsync(source, _dir), open);
    }

    private async Task<IReadOnlyList<string>> CheckAsync(Planned plan, int part, string path)
    {
        var wrong = LosslessPartOracle.Check(
            plan.Media,
            await LosslessPartOracle.ReadAsync(path, _dir),
            part == 1 ? null : plan.Cuts[part - 2],
            part > plan.Cuts.Count ? null : plan.Cuts[part - 1],
            part <= plan.Cuts.Count && plan.OpenAtEnd[part - 1]);
        var found = wrong.Select(w => $"part {part}: {w}").ToList();
        found.ForEach(_output.WriteLine);
        return found;
    }

    private async Task<(IReadOnlyList<string> Wrong, IReadOnlyList<string> Warnings)> SelectedAsync(MediaProbe probe, Planned plan, int part)
    {
        var result = await Engine(probe).SplitAsync(new SplitRequest(
            plan.Source, plan.Cuts, Path.Combine(_dir, "one" + part + "-" + Guid.NewGuid().ToString("N")), SelectedSegmentIndices: new[] { part }));
        return (await CheckAsync(plan, part, result.Segments.Single().Path), result.Warnings);
    }

    // serves-spec: SPEC-001#I82 - T-371 repro: a burst-style video (a screen recording with idle stretches). Shipped code wrote part 2
    // as a 19.1 s file that opened with 9.07 s of part 1's sound, and gave parts 1 and 2 two frames of the next burst.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("burst300", 1)]
    [InlineData("burst300", 2)]
    [InlineData("burst300", 3)]
    [InlineData("burst300mov", 1)]
    [InlineData("burst300mov", 2)]
    [InlineData("burst300mov", 3)]
    [InlineData("burst300mkv", 1)]
    [InlineData("burst300mkv", 2)]
    [InlineData("burst300mkv", 3)]
    public async Task OnePartOfABurstFile_HoldsItsOwnStretch(string shape, int part)
    {
        RequireBinaries();
        var probe = Probe();
        var plan = await PlanAsync(probe, await SourceAsync(shape), 10, 20);

        var (wrong, warnings) = await SelectedAsync(probe, plan, part);

        wrong.Should().BeEmpty();
        warnings.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I82 - T-371 repro: all three parts. Shipped code (the segment muxer) wrote 0.98 / 0.94 / 0.99 s of sound
    // that could be heard out of 21 s (MP4, QuickTime), and put each part's last 9 s at the start of the next one (Matroska).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("burst300")]
    [InlineData("burst300mov")]
    [InlineData("burst300mkv")]
    public async Task EveryPartOfABurstFile_HoldsItsOwnStretch(string shape)
    {
        RequireBinaries();
        var probe = Probe();
        var plan = await PlanAsync(probe, await SourceAsync(shape), 10, 20);

        var result = await Engine(probe).SplitAsync(new SplitRequest(plan.Source, plan.Cuts, Path.Combine(_dir, "all")));

        var wrong = new List<string>();
        for (var part = 1; part <= 3; part++)
        {
            (await LosslessBoundary.CountFramesAsync(result.Segments[part - 1].Path)).Should().Be(30);
            wrong.AddRange(await CheckAsync(plan, part, result.Segments[part - 1].Path));
        }

        wrong.Should().BeEmpty();
        result.Warnings.Should().BeEmpty();
    }

    // serves-spec: SPEC-002#I1 / SPEC-001#I82 - T-371 repro: the Bulk Cut lossless row 10 to 20 s of the same files.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("burst300", ".mp4")]
    [InlineData("burst300mov", ".mov")]
    [InlineData("burst300mkv", ".mkv")]
    public async Task ABulkLosslessRowOfABurstFile_HoldsItsOwnStretch_WithNoWarning(string shape, string extension)
    {
        RequireBinaries();
        var probe = Probe();
        var plan = await PlanAsync(probe, await SourceAsync(shape), 10, 20);
        var batch = Batch(probe);

        var result = await batch.RunAsync(
            new[] { new BulkTrimItem(plan.Source, S(10), S(20), Path.Combine(_dir, "row" + extension)) },
            new BulkTrimOptions(Precision: CutPrecision.Lossless));

        var row = result.Items.Single();
        row.Outcome.Should().Be(ItemOutcome.Done);
        row.Warnings.Should().BeEmpty();
        (await CheckAsync(plan, 2, row.OutputPath!)).Should().BeEmpty();
    }

    private BulkTrimEngine Batch(MediaProbe probe)
    {
        var runner = new FfmpegRunner(Locator());
        var disposer = new KeepOriginalBackupDisposer();
        var split = new SplitEngine(runner, probe, new ErrorLogWriter(Path.Combine(_dir, "logs")), new FakeDiskSpaceProbe(long.MaxValue), disposer);
        return new BulkTrimEngine(
            split, new KeptMiddleRequestBuilder(probe), new FakeDiskSpaceProbe(long.MaxValue), new SmartCutEngine(runner, probe), disposer);
    }

    // serves-spec: SPEC-001#I82 - the regression sweep: every MP4, QuickTime and Matroska shape, each part on its own, and the whole
    // set (which keeps the segment muxer where no cut lags: there only its pictures are exact, so only a re-routed set is checked).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("bframes", 3.0, 6.0)]
    [InlineData("bframes", 1.0, 9.0)]
    [InlineData("bf0", 3.0, 6.0)]
    [InlineData("tiny", 1.0, 2.0)]
    [InlineData("longgop", 10.0, 20.0)]
    [InlineData("hevc", 4.0, 8.0)]
    [InlineData("tsremux", 2.0, 4.0)]
    [InlineData("mov", 3.0, 6.0)]
    [InlineData("mkv", 3.0, 6.0)]
    [InlineData("mkvnative", 3.0, 6.0)]
    [InlineData("mkvbf0", 3.0, 6.0)]
    [InlineData("mkvlate", 3.5, 5.5)]
    [InlineData("mkvshortgap", 3.0, 3.1)]
    [InlineData("mkvgop3", 1.0, 1.1)]
    [InlineData("mkvearly200", 3.0, 4.0)]
    [InlineData("mkvlate1", 3.0, 4.0)]
    [InlineData("earlyaudio", 3.0, 6.0)]
    [InlineData("negkf", 1.7, 4.2)]
    [InlineData("negkfmov", 1.7, 4.2)]
    [InlineData("negkflong", 3.6, 5.6)]
    [InlineData("vfr", 6.0, 13.0)]
    [InlineData("vfrrandom", 6.0, 13.0)]
    [InlineData("vfrrandommov", 6.0, 13.0)]
    [InlineData("vfrrandommkv", 6.0, 13.0)]
    [InlineData("vfr2x", 6.0, 15.0)]
    [InlineData("vfrtail", 6.0, 18.0)]
    [InlineData("vfrlowfps", 6.0, 13.0)]
    [InlineData("vfrburst", 8.0, 20.0)]
    [InlineData("burst300vo", 10.0, 20.0)]
    [InlineData("burst1", 10.0, 20.0)]
    [InlineData("cfr25", 5.0, 10.0)]
    [InlineData("g50", 4.0, 8.0)]
    [InlineData("opengop", 4.0, 8.0)]
    [InlineData("opengopsound", 4.0, 8.0)]
    [InlineData("opengopmkv", 4.0, 8.0)]
    [InlineData("open265", 4.0, 8.0)]
    [InlineData("open265mkv", 4.0, 8.0)]
    [InlineData("ts1e7", 2.0, 5.2)]
    [InlineData("ts1e7vo", 2.0, 5.2)]
    [InlineData("ts600", 2.0, 5.2)]
    [InlineData("ts90k", 2.0, 5.2)]
    [InlineData("rate24", 3.0, 6.0)]
    [InlineData("rate30", 1.0, 6.0)]
    [InlineData("twotracks", 3.0, 6.0)]
    [InlineData("subsmp4", 3.0, 6.0)]
    [InlineData("subsmkv", 3.0, 6.0)]
    [InlineData("covermkv", 3.0, 6.0)]
    [InlineData("covermp4", 3.0, 6.0)]
    [InlineData("coversubsmkv", 3.0, 6.0)]
    [InlineData("mkvchapters", 2.0, 4.0)]
    [InlineData("timecode", 3.0, 6.0)]
    [InlineData("f4v", 3.0, 6.0)]
    [InlineData("webm", 3.0, 6.0)]
    [InlineData("deck", 18.0, 36.0)]
    [InlineData("clusterahead", 3.0, 6.0)]
    [InlineData("fragmentedlate", 4.5, 7.5)]
    [InlineData("mkv60", 3.0, 6.0)]
    [InlineData("burst1hidden", 10.0, 10.0)]
    public async Task EveryShape_EachSelectedPart_HoldsItsOwnStretch(string shape, double cut1, double cut2)
    {
        RequireBinaries();
        var probe = Probe();
        var plan = await PlanAsync(probe, await SourceAsync(shape), cut1, cut2);
        plan.Cuts.Should().NotBeEmpty("precondition");
        if (shape.StartsWith("open", StringComparison.Ordinal))
        {
            plan.OpenAtEnd.Should().OnlyContain(o => o, "precondition: the cuts are on open-GOP keyframes");
        }

        var wrong = new List<string>();
        for (var part = 1; part <= plan.Cuts.Count + 1; part++)
        {
            var (found, warnings) = await SelectedAsync(probe, plan, part);
            wrong.AddRange(found);
            wrong.AddRange(warnings.Where(w => w.StartsWith("Part ", StringComparison.Ordinal)));
        }

        var runner = new CountingRunner(new FfmpegRunner(Locator()));
        var all = await Engine(probe, runner).SplitAsync(new SplitRequest(plan.Source, plan.Cuts, Path.Combine(_dir, "all")));
        _output.WriteLine($"all parts: {runner.Runs.Count} run(s); {string.Join(" | ", all.Warnings)}");
        if (runner.Runs.Count > 1)
        {
            for (var part = 1; part <= plan.Cuts.Count + 1; part++)
            {
                wrong.AddRange(await CheckAsync(plan, part, all.Segments[part - 1].Path));
            }
        }

        wrong.Should().BeEmpty();
    }

    private sealed class CountingRunner : IFfmpegRunner
    {
        private readonly IFfmpegRunner _inner;

        public CountingRunner(IFfmpegRunner inner) => _inner = inner;

        public List<IReadOnlyList<string>> Runs { get; } = new();

        public Action<int>? Before { get; set; }

        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            Runs.Add(args.ToList().ToList());
            Before?.Invoke(Runs.Count);
            ct.ThrowIfCancellationRequested();
            return _inner.RunAsync(args, totalDuration, progress, ct);
        }
    }

    // serves-spec: SPEC-001#I82 - T-372 repro: a split into all parts of an open-GOP video. The segment muxer put the pictures stored after
    // a cut's keyframe and shown before it into the next part, which cannot decode them: 57 of 60, reported done with no warning.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("x264", ".mp4", true)]
    [InlineData("x264", ".mkv", true)]
    [InlineData("x265", ".mp4", true)]
    [InlineData("x265", ".mkv", true)]
    [InlineData("x264", ".mp4", false)]
    [InlineData("x264", ".mkv", false)]
    public async Task AllPartsOfAnOpenGopFile_HoldEveryPicture_AndEachSoundPacketOnce(string codec, string extension, bool sound)
    {
        RequireBinaries();
        var video = codec == "x264"
            ? new[] { "-c:v", "libx264", "-x264-params", "open-gop=1:keyint=60:min-keyint=60:scenecut=0", "-pix_fmt", "yuv420p" }
            : new[] { "-c:v", "libx265", "-x265-params", "keyint=60:min-keyint=60:scenecut=0:log-level=error", "-pix_fmt", "yuv420p", "-tag:v", "hvc1" };
        var source = await MakeAsync("allopen" + extension, sound
            ? Join(Picture(12), Tone(12), video, new[] { "-c:a", "aac" })
            : Join(Picture(12), video));
        var probe = Probe();
        var plan = await PlanAsync(probe, source, 2, 4, 6);
        plan.OpenAtEnd.Should().Contain(true, "precondition: a cut has leading pictures");

        var result = await Engine(probe).SplitAsync(new SplitRequest(source, plan.Cuts, Path.Combine(_dir, "allopen")));

        var wrong = new List<string>(result.Warnings);
        for (var part = 1; part <= plan.Cuts.Count + 1; part++)
        {
            wrong.AddRange(await CheckAsync(plan, part, result.Segments[part - 1].Path));
        }

        wrong.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I82 - a row on the route that replaces its original leaves the part in its place.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task ABulkRowOnTheRoute_ReplacesItsOriginalWithThePart()
    {
        RequireBinaries();
        var file = Path.Combine(_dir, "replace.mp4");
        File.Copy(await SourceAsync("burst300"), file);
        var probe = Probe();
        var plan = await PlanAsync(probe, await SourceAsync("burst300"), 10, 20);

        var result = await Batch(probe).RunAsync(
            new[] { new BulkTrimItem(file, S(10), S(20), file) },
            new BulkTrimOptions(Precision: CutPrecision.Lossless, Output: OutputMode.ReplaceOriginal));

        result.Items.Single().Outcome.Should().Be(ItemOutcome.Done);
        (await CheckAsync(plan, 2, file)).Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I82 - T-371 review: an MP4 under a .flv name, replaced by a Bulk Cut row, keeps readable times.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task ABulkRowOfAnMp4NamedFlv_ReplacesItWithReadableTimes()
    {
        RequireBinaries();
        var flv = Path.Combine(_dir, "clip.flv");
        File.Copy(await SourceAsync("bframes"), flv);
        var probe = Probe();

        var result = await Batch(probe).RunAsync(
            new[] { new BulkTrimItem(flv, S(3), S(6), flv) },
            new BulkTrimOptions(Precision: CutPrecision.Lossless, Output: OutputMode.ReplaceOriginal));

        result.Items.Single().Outcome.Should().Be(ItemOutcome.Done);
        var written = await LosslessPartOracle.ReadAsync(flv, _dir);
        written.Packets.Should().OnlyContain(p => p.Pts < 10);
    }

    // serves-spec: SPEC-001#I82 - T-371 review: at a timescale equal to a high frame rate the 2 ms of W round to a whole tick, and a
    // middle part lost its last picture.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(240)]
    [InlineData(300)]
    [InlineData(400)]
    [InlineData(480)]
    public async Task AMiddlePart_AtATimescaleOfItsFrameRate_HoldsEveryPicture(int fps)
    {
        RequireBinaries();
        var rate = fps.ToString(CultureInfo.InvariantCulture);
        var source = await MakeAsync("fast.mp4", Join(Picture(4, fps), Tone(4),
            new[] { "-c:v", "libx264", "-g", rate, "-keyint_min", rate, "-sc_threshold", "0", "-bf", "3", "-pix_fmt", "yuv420p", "-c:a", "aac", "-video_track_timescale", rate }));
        var probe = Probe();
        var plan = await PlanAsync(probe, source, 1, 2);

        for (var part = 1; part <= 3; part++)
        {
            var result = await Engine(probe).SplitAsync(new SplitRequest(
                source, plan.Cuts, Path.Combine(_dir, "fast" + part), SelectedSegmentIndices: new[] { part }));
            var frames = await LosslessBoundary.FramesAsync(result.Segments.Single().Path, _dir);
            var from = part == 1 ? 0 : (part - 1) * fps;
            var count = part == 3 ? 2 * fps : fps;
            frames.Select(f => f.Hash).Should().Equal(plan.Media.Frames.Skip(from).Take(count).Select(f => f.Hash), $"part {part}");
        }
    }

    // serves-spec: SPEC-001#I82 - an ordinary 30 fps B-frame MP4 keeps its one-pass all-parts split, token for token.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnOrdinaryFile_SplitIntoAllParts_RunsTheSegmentMuxerOnce()
    {
        RequireBinaries();
        var probe = Probe();
        var src = await SourceAsync("bframes");
        var runner = new CountingRunner(new FfmpegRunner(Locator()));
        var outDir = Path.Combine(_dir, "mux");

        var result = await Engine(probe, runner).SplitAsync(new SplitRequest(src, new[] { S(3), S(6) }, outDir));

        var tokens = runner.Runs.Should().ContainSingle().Subject;
        var pinned = SplitArgsBuilder.SegmentMuxer(
            Path.GetFullPath(src), new[] { S(3), S(6) }, tokens[^1], SplitEngine.HalfFrameDelta(30)).ToList();
        tokens.Should().Equal(pinned);
        result.Warnings.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I82 - a sound packet in the 2 ms before a cut (30 fps, the cut at 1.0 s) is in one part only: the parts
    // laid end to end hold every sound packet once, in order.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("rate30", 1.0, 6.0)]
    [InlineData("bframes", 1.0, 2.0)]
    [InlineData("burst300", 10.0, 20.0)]
    public async Task TheParts_LaidEndToEnd_HoldEverySoundPacketOnce(string shape, double cut1, double cut2)
    {
        RequireBinaries();
        var probe = Probe();
        var plan = await PlanAsync(probe, await SourceAsync(shape), cut1, cut2);
        var sound = new List<string>();
        for (var part = 1; part <= 3; part++)
        {
            var result = await Engine(probe).SplitAsync(new SplitRequest(
                plan.Source, plan.Cuts, Path.Combine(_dir, "lay" + part), SelectedSegmentIndices: new[] { part }));
            var media = await LosslessPartOracle.ReadAsync(result.Segments.Single().Path, _dir);
            sound.AddRange(media.Packets.Where(p => p.Kind == "audio").Select(p => p.Hash));
        }

        sound.Should().Equal(plan.Media.Packets.Where(p => p.Kind == "audio").Select(p => p.Hash));
    }

    // serves-spec: SPEC-001#I82 - a part the route wrote is an ordinary input: cut again, its parts are exact by the same oracle.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("burst300", 10.0, 20.0)]
    [InlineData("burst300mkv", 10.0, 20.0)]
    [InlineData("bframes", 3.0, 6.0)]
    [InlineData("opengopmkv", 4.0, 8.0)]
    public async Task APartTheRouteWrote_CanBeCutAgain(string shape, double from, double cut)
    {
        RequireBinaries();
        var probe = Probe();
        var source = await SourceAsync(shape);
        var first = await Engine(probe).SplitAsync(new SplitRequest(
            source, new[] { S(from) }, Path.Combine(_dir, "first"), SelectedSegmentIndices: new[] { 2 }));
        var part = first.Segments.Single().Path;
        var plan = await PlanAsync(probe, part, cut - from);
        plan.Cuts.Should().ContainSingle("precondition");
        if (shape.StartsWith("open", StringComparison.Ordinal))
        {
            plan.OpenAtEnd.Should().OnlyContain(o => o, "precondition: the cut is on an open-GOP keyframe");
        }

        var wrong = new List<string>();
        for (var index = 1; index <= 2; index++)
        {
            wrong.AddRange((await SelectedAsync(probe, plan, index)).Wrong);
        }

        wrong.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I82 - two adjacent parts joined again: every frame of both, picture and sound in step.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("burst300", 10.0, 20.0)]
    [InlineData("opengopmkv", 4.0, 8.0)]
    public async Task TwoAdjacentParts_Joined_HoldEveryFrameOfBoth_InStep(string shape, double cut1, double cut2)
    {
        RequireBinaries();
        var probe = Probe();
        var source = await SourceAsync(shape);
        if (shape.StartsWith("open", StringComparison.Ordinal))
        {
            (await PlanAsync(probe, source, cut1, cut2)).OpenAtEnd.Should().OnlyContain(o => o, "precondition: open-GOP keyframes");
        }

        var paths = new List<string>();
        var frames = new List<string>();
        var sound = 0;
        for (var part = 1; part <= 2; part++)
        {
            var result = await Engine(probe).SplitAsync(new SplitRequest(
                source, new[] { S(cut1), S(cut2) }, Path.Combine(_dir, "j" + part), SelectedSegmentIndices: new[] { part }));
            paths.Add(result.Segments.Single().Path);
            var media = await LosslessPartOracle.ReadAsync(paths[^1], _dir);
            media.Packets.Where(p => p.Kind == "video" && p.Stream == 0).Should().OnlyContain(p => p.Pts != null);
            frames.AddRange(media.Frames.Select(f => f.Hash));
            sound += media.Packets.Count(p => p.Kind == "audio");
        }

        var joined = Path.Combine(_dir, "joined" + Path.GetExtension(source));
        await new Join.JoinEngine(new FfmpegRunner(Locator()), probe, new ErrorLogWriter(Path.Combine(_dir, "logs")))
            .JoinAsync(new Join.JoinRequest(paths, joined));

        var whole = await LosslessPartOracle.ReadAsync(joined, _dir);
        whole.Frames.Select(f => f.Hash).Should().Equal(frames);
        whole.Packets.Count(p => p.Kind == "audio").Should().BeInRange(sound - 2, sound);
        var again = await Engine(probe).SplitAsync(new SplitRequest(joined, new[] { S(cut1) }, Path.Combine(_dir, "resplit")));
        again.Segments.Should().HaveCount(2);
    }

    // serves-spec: SPEC-001#I82 - an old .mkv in AVI-compatibility mode, whose pictures have no time, is refused as before; a Bulk
    // Cut row set to replace it leaves the original as it was.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AMatroskaFileWhosePicturesHaveNoTime_IsRefused_AndTheOriginalIsUntouched()
    {
        RequireBinaries();
        var avi = await MakeAsync("notime.avi", Join(Picture(8), new[] { "-c:v", "mpeg4", "-vtag", "XVID", "-bf", "2", "-g", "30", "-b:v", "1M" }));
        var mkv = Path.Combine(_dir, "notime.mkv");
        await NoTimeMatroska.WriteAsync(avi, mkv, fps: 30, width: 320, height: 240);
        (await LosslessPartOracle.ReadAsync(mkv, _dir)).Packets.Should().Contain(p => p.Kind == "video" && p.Pts == null, "precondition");
        var before = await File.ReadAllBytesAsync(mkv);
        var probe = Probe();

        var split = () => Engine(probe).SplitAsync(new SplitRequest(
            mkv, new[] { S(3), S(6) }, Path.Combine(_dir, "no"), SelectedSegmentIndices: new[] { 2 }));
        (await split.Should().ThrowAsync<SplitException>()).Which.FullStdErr.Should().NotBeNullOrEmpty("ffmpeg's muxer refuses the file");
        Directory.GetFiles(Path.Combine(_dir, "no")).Should().BeEmpty();

        var result = await Batch(probe).RunAsync(
            new[] { new BulkTrimItem(mkv, S(3), S(6), mkv) },
            new BulkTrimOptions(Precision: CutPrecision.Lossless, Output: OutputMode.ReplaceOriginal));

        result.Items.Single().Outcome.Should().Be(ItemOutcome.Failed);
        (await File.ReadAllBytesAsync(mkv)).Should().Equal(before);
    }

    // serves-spec: SPEC-001#I27 / I82 - a cancel in a re-routed full set sweeps the temp folder and leaves every destination alone.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task CancellingAReRoutedFullSet_LeavesNothingBehind()
    {
        RequireBinaries();
        var probe = Probe();
        using var cancel = new CancellationTokenSource();
        var runner = new CountingRunner(new FfmpegRunner(Locator())) { Before = n => { if (n == 2) { cancel.Cancel(); } } };
        var outDir = Path.Combine(_dir, "cancel");

        var source = await SourceAsync("burst300");

        var split = () => Engine(probe, runner).SplitAsync(
            new SplitRequest(source, new[] { S(10), S(20) }, outDir), null, cancel.Token);

        await split.Should().ThrowAsync<OperationCanceledException>();
        runner.Runs.Should().HaveCount(2);
        Directory.GetFileSystemEntries(outDir).Should().BeEmpty();
    }
}
