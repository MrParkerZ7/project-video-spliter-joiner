using System.Text.Json;
using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-391: a split of an MP4 with a data track no codec is known for (a camera's timecode, an iPhone's metadata) failed
/// before anything was written: ffmpeg's MP4 writer cannot hold such a track ("Could not find tag for codec none").
/// </summary>
public sealed class SplitDataTrackIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public SplitDataTrackIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t391-" + Guid.NewGuid().ToString("N"));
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

    private string In(string name) => Path.Combine(_dir, name);

    private static async Task MakeAsync(FfmpegArgs args)
    {
        var run = await new FfmpegRunner(Locator()).RunAsync(args);
        run.ExitCode.Should().Be(0, run.StdErrText);
    }

    /// <summary>
    /// 12 s of picture (a keyframe every 2 s) and sound, with a <c>tmcd</c> track unless <paramref name="timecode"/> is false,
    /// written by the MP4 or QuickTime writer and then given <paramref name="extension"/>: ffmpeg reads it by its contents.
    /// </summary>
    private async Task<string> SourceAsync(string extension, bool metadata = false, bool timecode = true)
    {
        var made = In(extension == ".mov" ? "made.mov" : "made.mp4");
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc2=duration=12:size=320x240:rate=30")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=12")
            .Raw("-c:v", "libx264", "-g", "60", "-keyint_min", "60", "-sc_threshold", "0", "-pix_fmt", "yuv420p", "-c:a", "aac");
        if (timecode)
        {
            args.Raw("-timecode", "01:00:00:00");
        }

        await MakeAsync(args.Output(made));
        if (metadata)
        {
            JoinDataTrackIntegrationTests.TurnIntoMetadataTrack(made);
        }

        var path = In("source" + extension);
        File.Move(made, path);
        return path;
    }

    private static readonly TimeSpan[] Cuts = { TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8) };

    private SplitEngine Engine(IFfmpegRunner? runner = null) => new(
        runner ?? new FfmpegRunner(Locator()), new MediaProbe(new FfprobeRunner(Locator())), new ErrorLogWriter(In("logs")));

    private static async Task<IReadOnlyList<string>> HashesAsync(string path, string stream)
    {
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(FfmpegArgs.ForFfprobe()
            .Raw("-v", "error", "-select_streams", stream, "-show_data_hash", "md5")
            .Raw("-show_entries", "packet=data_hash", "-print_format", "json").Input(path));
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("packets").EnumerateArray().Select(p => p.GetProperty("data_hash").GetString()!).ToList();
    }

    private static async Task<IReadOnlyList<string>> KindsAsync(string path)
    {
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(FfmpegArgs.ForFfprobe()
            .Raw("-v", "error", "-show_entries", "stream=codec_type", "-print_format", "json").Input(path));
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("streams").EnumerateArray().Select(s => s.GetProperty("codec_type").GetString()!).ToList();
    }

    /// <summary>The tags of the file's data tracks.</summary>
    private static async Task<IReadOnlyList<string>> DataTagsAsync(string path)
    {
        var json = await new FfprobeRunner(Locator()).RunJsonAsync(FfmpegArgs.ForFfprobe()
            .Raw("-v", "error", "-show_entries", "stream=codec_type,codec_tag_string", "-print_format", "json").Input(path));
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("streams").EnumerateArray()
            .Where(s => s.GetProperty("codec_type").GetString() == "data")
            .Select(s => s.GetProperty("codec_tag_string").GetString()!)
            .ToList();
    }

    /// <summary>The parts, one after another, hold every picture and sound packet of the source, once each and in order.</summary>
    private static async Task AssertEveryPacketAsync(string source, IReadOnlyList<string> parts)
    {
        foreach (var stream in new[] { "V:0", "a:0" })
        {
            var written = new List<string>();
            foreach (var part in parts)
            {
                written.AddRange(await HashesAsync(part, stream));
            }

            written.Should().Equal(await HashesAsync(source, stream), stream);
        }
    }

    // serves-spec: SPEC-001#I88 - the repro, written first: a split into all parts of such a file failed (ffmpeg exit -22).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".mp4", false)]
    [InlineData(".mp4", true)]
    [InlineData(".m4v", false)]
    [InlineData(".3gp", false)]
    [InlineData(".3g2", false)]
    [InlineData(".f4v", false)]
    [InlineData(".mkv", false)] // a QuickTime file under the wrong name: Matroska holds no data track at all
    public async Task AFileWithADataTrackOfNoKnownCodec_IsSplitIntoAllItsParts(string extension, bool metadata)
    {
        RequireBinaries();
        var source = await SourceAsync(extension, metadata);

        var result = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out")));

        result.Segments.Should().HaveCount(3);
        foreach (var part in result.Segments)
        {
            (await KindsAsync(part.Path)).Should().BeEquivalentTo(new[] { "video", "audio" }, part.Path);
        }

        await AssertEveryPacketAsync(source, result.Segments.Select(s => s.Path).ToList());
        result.Warnings.Should().ContainSingle().Which.Should().Contain("data tracks");
    }

    // serves-spec: SPEC-001#I88 - one part at a time, as the Split screen's selection and a Bulk Cut row ask: each run had the same
    // failure.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".mp4", false)]
    [InlineData(".mp4", true)]
    [InlineData(".m4v", false)]
    public async Task EachSelectedPartOfSuchAFile_IsWritten(string extension, bool metadata)
    {
        RequireBinaries();
        var source = await SourceAsync(extension, metadata);
        var parts = new List<string>();

        for (var part = 1; part <= 3; part++)
        {
            var result = await Engine().SplitAsync(new SplitRequest(
                source, Cuts, In("out" + part), SelectedSegmentIndices: new[] { part }));

            var written = result.Segments.Single().Path;
            (await KindsAsync(written)).Should().BeEquivalentTo(new[] { "video", "audio" }, written);
            result.Warnings.Should().ContainSingle().Which.Should().Contain("data tracks");
            parts.Add(written);
        }

        await AssertEveryPacketAsync(source, parts);
    }

    // serves-spec: SPEC-001#I88 / SPEC-001#I82 - two or more parts that end before the file's end take the subtitle and the cover from a
    // side file (T-377), which the data track may not stop from being written.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task TheSubtitleAndCoverBesideSuchATrack_StillComeFromTheSideFile()
    {
        RequireBinaries();
        var plain = await SourceAsync(".mp4");
        await File.WriteAllTextAsync(In("words.srt"), "1\n00:00:01,000 --> 00:00:02,000\none\n\n2\n00:00:05,000 --> 00:00:06,000\ntwo\n");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=160x120:rate=1:duration=1")
            .Raw("-frames:v", "1").Output(In("cover.jpg")));
        var source = In("extras.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(plain).Input(In("words.srt")).Input(In("cover.jpg"))
            .Raw("-map", "0:v", "-map", "0:a", "-map", "1", "-map", "2", "-c", "copy", "-c:s", "mov_text", "-disposition:v:1", "attached_pic")
            .Output(source));
        (await KindsAsync(source)).Should().Contain("data").And.Contain("subtitle", "precondition");
        var runner = new RecordingRunner(new FfmpegRunner(Locator()));

        var result = await Engine(runner).SplitAsync(new SplitRequest(
            source, Cuts, In("out"), SelectedSegmentIndices: new[] { 1, 2 }));

        runner.Runs.Should().HaveCount(3, "one side file and two parts");
        runner.ExitCodes.Should().OnlyContain(code => code == 0);
        runner.Runs.Skip(1).Should().OnlyContain(run => run.Contains("1"), "each part takes the side file's tracks");
        runner.Runs.Skip(1).Should().OnlyContain(run => run.Count(token => token == "-i") == 2);
        foreach (var part in result.Segments)
        {
            var kinds = await KindsAsync(part.Path);
            kinds.Should().BeEquivalentTo(new[] { "video", "audio", "subtitle", "video" }, part.Path); // the second video is the cover
        }

        result.Warnings.Should().ContainSingle().Which.Should().Contain("data tracks");
    }

    // serves-spec: SPEC-001#I36 / SPEC-001#I88 - QuickTime holds a timecode track: it is kept as before. The segment muxer gives it
    // to the first part alone, which is said.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AMovKeepsItsTimecodeTrack()
    {
        RequireBinaries();
        var source = await SourceAsync(".mov");

        var all = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out")));
        var second = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out2"), SelectedSegmentIndices: new[] { 2 }));

        await AssertEveryPacketAsync(source, all.Segments.Select(s => s.Path).ToList());
        (await DataTagsAsync(all.Segments[0].Path)).Should().Equal("tmcd");
        (await DataTagsAsync(all.Segments[1].Path)).Should().BeEmpty();
        (await DataTagsAsync(all.Segments[2].Path)).Should().BeEmpty();
        (await DataTagsAsync(second.Segments.Single().Path)).Should().Equal("tmcd");
        all.Warnings.Should().ContainSingle().Which.Should().Contain("Only part 1");
        second.Warnings.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I88 - T-391 review: QuickTime's writer gives an iPhone's metadata track no sample description, so the
    // part's track could be read by nothing, and the split said nothing. It is left out and said.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AMovWithAMetadataTrack_IsSplitWithoutIt()
    {
        RequireBinaries();
        var source = await SourceAsync(".mov", metadata: true);
        (await DataTagsAsync(source)).Should().Equal(new[] { "mebx" }, "precondition");

        var all = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out")));
        var second = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out2"), SelectedSegmentIndices: new[] { 2 }));

        await AssertEveryPacketAsync(source, all.Segments.Select(s => s.Path).ToList());
        foreach (var part in all.Segments.Concat(second.Segments))
        {
            (await KindsAsync(part.Path)).Should().BeEquivalentTo(new[] { "video", "audio" }, part.Path);
        }

        all.Warnings.Should().ContainSingle().Which.Should().Contain("metadata tracks were not copied");
        second.Warnings.Should().ContainSingle().Which.Should().Contain("metadata tracks were not copied");
    }

    // serves-spec: SPEC-001#I88 - a file without such a track gets the commands it got, and nothing is said.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFileWithoutSuchATrack_IsSplitAsBefore(bool oneSelected)
    {
        RequireBinaries();
        var source = await SourceAsync(".mp4", timecode: false);
        var runner = new RecordingRunner(new FfmpegRunner(Locator()));

        var result = await Engine(runner).SplitAsync(new SplitRequest(
            source, Cuts, In("out"), SelectedSegmentIndices: oneSelected ? new[] { 2 } : null));

        result.Warnings.Should().BeEmpty();
        runner.Runs.Should().ContainSingle();
        runner.Runs[0].Should().ContainInConsecutiveOrder("-map", "0");
        runner.Runs[0].Should().NotContain(token => token.StartsWith("-0:", StringComparison.Ordinal) || token.Contains("tmcd"));
    }

    private sealed class RecordingRunner : IFfmpegRunner
    {
        private readonly IFfmpegRunner _inner;

        public RecordingRunner(IFfmpegRunner inner) => _inner = inner;

        public List<List<string>> Runs { get; } = new();

        public List<int> ExitCodes { get; } = new();

        public async Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            Runs.Add(args.ToList().ToList());
            var result = await _inner.RunAsync(args, totalDuration, progress, ct);
            ExitCodes.Add(result.ExitCode);
            return result;
        }
    }
}
