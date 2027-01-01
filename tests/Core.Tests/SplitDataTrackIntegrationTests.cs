using System.Buffers.Binary;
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

    /// <summary>
    /// T-441: <see cref="SourceAsync"/>'s picture and sound as an iPhone records them with Spatial Audio, as near as ffmpeg can
    /// make it: two sounds, the one at <paramref name="unread"/> renamed to <c>apac</c>, which this ffmpeg knows no codec for,
    /// and a timecode track renamed to <c>mebx</c>. The file is QuickTime's, given <paramref name="extension"/>: ffmpeg reads it
    /// by its contents, and writes a part by its name.
    /// </summary>
    private async Task<string> SpatialAsync(string extension, int unread = 1, bool subtitle = false, int sounds = 2)
    {
        var plain = await SourceAsync(".mp4", timecode: false);
        var made = In("spatial.mov");
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(plain);
        if (subtitle)
        {
            await File.WriteAllTextAsync(In("words.srt"), "1\n00:00:01,000 --> 00:00:02,000\none\n\n2\n00:00:05,000 --> 00:00:06,000\ntwo\n");
            args.Input(In("words.srt"));
        }

        args.Raw("-map", "0:v");
        for (var i = 0; i < sounds; i++)
        {
            args.Raw("-map", "0:a");
        }

        if (subtitle)
        {
            args.Raw("-map", "1");
        }

        args.Raw("-c", "copy");
        if (subtitle)
        {
            args.Raw("-c:s", "mov_text");
        }

        await MakeAsync(args.Raw("-timecode", "01:00:00:00").Output(made));
        JoinDataTrackIntegrationTests.TurnIntoMetadataTrack(made);
        JoinDataTrackIntegrationTests.TurnSoundIntoSpatial(made, unread);
        var path = In("spatial-source" + extension);
        File.Move(made, path);

        var info = (await new MediaProbe(new FfprobeRunner(Locator())).ProbeAsync(path))
            .Should().BeOfType<ProbeResult.ProbeSucceeded>().Subject.Info;
        info.AudioStreams.Select(a => a.CodecName).Should()
            .Equal(Enumerable.Range(0, sounds).Select(i => i == unread ? "unknown" : "aac"), "precondition");
        return path;
    }

    private const string UnreadSoundSaid = "cannot be read (such as an iPhone's Spatial Audio) was not copied";

    /// <summary>The parts hold the picture and the one readable sound, and together every packet of both.</summary>
    private static async Task AssertPictureAndReadableSoundAsync(string source, IReadOnlyList<string> parts, string sound = "a:0")
    {
        foreach (var part in parts)
        {
            (await KindsAsync(part)).Count(k => k == "audio").Should().Be(1, part);
        }

        foreach (var (from, to) in new[] { ("V:0", "V:0"), (sound, "a:0") })
        {
            var written = new List<string>();
            foreach (var part in parts)
            {
                written.AddRange(await HashesAsync(part, to));
            }

            written.Should().Equal(await HashesAsync(source, from), from);
        }
    }

    // serves-spec: SPEC-001#I91 - T-441, the repro, written first: a split of such a video into .mp4 and .mkv failed, and into
    // .mov it wrote a sound track without its decoder setup, which nothing can read.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".mp4")]
    [InlineData(".mkv")]
    [InlineData(".mov")]
    public async Task AVideoWithASoundOfNoKnownCodec_IsSplitWithoutThatSound(string extension)
    {
        RequireBinaries();
        var source = await SpatialAsync(extension);

        var result = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out")));

        result.Segments.Should().HaveCount(3);
        foreach (var part in result.Segments)
        {
            (await KindsAsync(part.Path)).Should().BeEquivalentTo(new[] { "video", "audio" }, part.Path);
        }

        await AssertPictureAndReadableSoundAsync(source, result.Segments.Select(s => s.Path).ToList());
        result.Warnings.Should().HaveCount(2);
        result.Warnings.Should().ContainSingle(w => w.Contains(UnreadSoundSaid));
    }

    // serves-spec: SPEC-001#I91 - one part at a time, as the Split screen's selection and a Bulk Cut row ask.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".mp4")]
    [InlineData(".mkv")]
    [InlineData(".mov")]
    public async Task EachSelectedPartOfSuchAVideo_IsWrittenWithoutThatSound(string extension)
    {
        RequireBinaries();
        var source = await SpatialAsync(extension);
        var parts = new List<string>();

        for (var part = 1; part <= 3; part++)
        {
            var result = await Engine().SplitAsync(new SplitRequest(
                source, Cuts, In("out" + part), SelectedSegmentIndices: new[] { part }));

            result.Warnings.Should().ContainSingle(w => w.Contains(UnreadSoundSaid));
            parts.Add(result.Segments.Single().Path);
        }

        await AssertPictureAndReadableSoundAsync(source, parts);
    }

    // serves-spec: SPEC-001#I91 - the sound left out is the unread one, wherever it stands.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnUnreadSoundStoredAheadOfTheReadableOne_IsTheOneLeftOut()
    {
        RequireBinaries();
        var source = await SpatialAsync(".mp4", unread: 0);

        var result = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out")));

        await AssertPictureAndReadableSoundAsync(source, result.Segments.Select(s => s.Path).ToList(), sound: "a:1");
        result.Warnings.Should().ContainSingle(w => w.Contains(UnreadSoundSaid));
    }

    // serves-spec: SPEC-001#I91 / SPEC-001#I82 - a part that takes its subtitle from the side file maps picture and sound by their
    // own places, among which the unread sound is not.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task APartThatTakesItsSubtitleFromTheSideFile_LeavesTheSoundOutToo(int unread)
    {
        RequireBinaries();
        var source = await SpatialAsync(".mp4", unread, subtitle: true);
        var runner = new RecordingRunner(new FfmpegRunner(Locator()));

        var result = await Engine(runner).SplitAsync(new SplitRequest(
            source, Cuts, In("out"), SelectedSegmentIndices: new[] { 1, 2 }));

        runner.Runs.Should().HaveCount(3, "one side file and two parts");
        runner.ExitCodes.Should().OnlyContain(code => code == 0);
        runner.Runs.Skip(1).Should().OnlyContain(run => run.Count(token => token == "-i") == 2);
        foreach (var part in result.Segments)
        {
            (await KindsAsync(part.Path)).Should().BeEquivalentTo(new[] { "video", "audio", "subtitle" }, part.Path);
        }

        // The two parts end before the file does: together they hold its first pictures and readable sound, packet for packet.
        foreach (var (from, to) in new[] { ("V:0", "V:0"), (unread == 0 ? "a:1" : "a:0", "a:0") })
        {
            var written = new List<string>();
            foreach (var part in result.Segments)
            {
                written.AddRange(await HashesAsync(part.Path, to));
            }

            var wanted = await HashesAsync(source, from);
            written.Should().HaveCountGreaterThan(wanted.Count / 2, from);
            written.Should().Equal(wanted.Take(written.Count), from);
        }

        result.Warnings.Should().ContainSingle(w => w.Contains(UnreadSoundSaid));
    }

    // serves-spec: SPEC-001#I91 / SPEC-002 - a Bulk Cut row, Lossless and Exact. Exact cut refuses the sound's unknown codec, so
    // the row is cut lossless and says both.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(CutPrecision.Lossless)]
    [InlineData(CutPrecision.Exact)]
    public async Task ABulkCutRowOfSuchAVideo_IsDoneWithoutThatSound(CutPrecision precision)
    {
        RequireBinaries();
        var source = await SpatialAsync(".mp4");
        var probe = new MediaProbe(new FfprobeRunner(Locator()));
        var batch = new BulkTrimEngine(
            Engine(), new KeptMiddleRequestBuilder(probe), new DriveInfoDiskSpaceProbe(),
            new SmartCutEngine(new FfmpegRunner(Locator()), probe), new KeepOriginalBackupDisposer());

        var outcome = await batch.RunAsync(
            new[] { new BulkTrimItem(source, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(9), In("kept.mp4")) },
            new BulkTrimOptions(Precision: precision));

        var row = outcome.Items.Single();
        row.Outcome.Should().Be(ItemOutcome.Done, row.Error?.FullText);
        (await KindsAsync(row.OutputPath!)).Should().BeEquivalentTo(new[] { "video", "audio" }, row.OutputPath);
        row.Warnings.Should().ContainSingle(w => w.Contains(UnreadSoundSaid));
        row.Warnings.Any(w => w.Contains("this kind of sound")).Should().Be(precision == CutPrecision.Exact);
    }

    // serves-spec: SPEC-001#I91 - a video with no other sound keeps it, and is not split without its sound: QuickTime writes it as
    // before, and nothing is said of it.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AVideoWhoseOnlySoundIsOfNoKnownCodec_KeepsIt()
    {
        RequireBinaries();
        var source = await SpatialAsync(".mov", unread: 0, sounds: 1);

        var result = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out")));

        foreach (var part in result.Segments)
        {
            (await KindsAsync(part.Path)).Should().BeEquivalentTo(new[] { "video", "audio" }, part.Path);
        }

        result.Warnings.Should().NotContain(w => w.Contains(UnreadSoundSaid));
    }

    // serves-spec: SPEC-001#I91 - into .mp4 or .mkv such a video still fails: leaving its only sound out would lose all of it.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".mp4")]
    [InlineData(".mkv")]
    public async Task AVideoWhoseOnlySoundIsOfNoKnownCodec_IsNotSplitWithoutItsSound(string extension)
    {
        RequireBinaries();
        var source = await SpatialAsync(extension, unread: 0, sounds: 1);

        var split = () => Engine().SplitAsync(new SplitRequest(source, Cuts, In("out")));

        await split.Should().ThrowAsync<SplitException>();
        Directory.EnumerateFiles(In("out")).Should().BeEmpty();
    }

    /// <summary>
    /// 12 s of picture and two sounds written by <paramref name="sound"/>, whose WAVE format tag is <paramref name="tag"/>; the
    /// second's is then changed to one no codec has (an AVI's or an ASF file's header).
    /// </summary>
    private async Task<string> WaveSoundUnknownAsync(string extension, string video, string sound, ushort tag)
    {
        var path = In("wave-source" + extension);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc2=duration=12:size=320x240:rate=30")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=12")
            .Raw("-map", "0:v", "-map", "1:a", "-map", "1:a", "-c:v", video, "-g", "60", "-c:a", sound)
            .Output(path));

        var bytes = await File.ReadAllBytesAsync(path);
        var format = new byte[8]; // the tag, one channel, 48000 Hz
        BinaryPrimitives.WriteUInt16LittleEndian(format, tag);
        BinaryPrimitives.WriteUInt16LittleEndian(format.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(format.AsSpan(4), 48000);
        var found = Enumerable.Range(0, bytes.Length - format.Length)
            .Where(i => bytes.AsSpan(i, format.Length).SequenceEqual(format))
            .ToList();
        found.Should().HaveCount(2, "one format for each sound");
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(found[1]), 0x4d12);
        await File.WriteAllBytesAsync(path, bytes);

        var info = (await new MediaProbe(new FfprobeRunner(Locator())).ProbeAsync(path))
            .Should().BeOfType<ProbeResult.ProbeSucceeded>().Subject.Info;
        info.AudioStreams.Select(a => a.CodecName).Should().Equal(new[] { sound, "unknown" }, "precondition");
        return path;
    }

    private static async Task<string?> SecondSoundTagAsync(string path) =>
        (await new MediaProbe(new FfprobeRunner(Locator())).ProbeAsync(path))
            .Should().BeOfType<ProbeResult.ProbeSucceeded>().Subject.Info.AudioStreams[1].CodecTag;

    // serves-spec: SPEC-001#I91 - T-441 review: ffmpeg copies an AVI's or an ASF file's sound it has no codec for into a file of
    // the same kind, format and all, so it is kept there as before.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".avi", "mpeg4", "mp2", 0x0050)]
    [InlineData(".wmv", "wmv2", "wmav2", 0x0161)]
    public async Task ASoundOfNoKnownCodecThatFfmpegCopiesWhole_IsKept(string extension, string video, string sound, int tag)
    {
        RequireBinaries();
        var source = await WaveSoundUnknownAsync(extension, video, sound, (ushort)tag);

        var all = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out")));
        var second = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out2"), SelectedSegmentIndices: new[] { 2 }));

        var named = await SecondSoundTagAsync(source);
        foreach (var part in all.Segments.Concat(second.Segments))
        {
            (await KindsAsync(part.Path)).Should().BeEquivalentTo(new[] { "video", "audio", "audio" }, part.Path);
            (await HashesAsync(part.Path, "a:1")).Should().NotBeEmpty(part.Path);
            (await SecondSoundTagAsync(part.Path)).Should().Be(named, part.Path);
        }

        var written = new List<string>();
        foreach (var part in all.Segments)
        {
            written.AddRange(await HashesAsync(part.Path, "a:1"));
        }

        written.Should().Equal(await HashesAsync(source, "a:1"), "every packet of the sound no codec is known for");
        all.Warnings.Concat(second.Warnings).Should().NotContain(w => w.Contains(UnreadSoundSaid));
    }

    // serves-spec: SPEC-001#I91 - T-441 review: QuickTime keeps a sound of another unknown codec as before; only apac, whose
    // decoder setup its writer loses, is left out of a .mov.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AMovKeepsAnUnknownSoundThatIsNotSpatialAudio()
    {
        RequireBinaries();
        var path = In("ulaw-source.mov");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc2=duration=12:size=320x240:rate=30")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=12")
            .Raw("-map", "0:v", "-map", "1:a", "-map", "1:a", "-c:v", "libx264", "-g", "60", "-keyint_min", "60")
            .Raw("-sc_threshold", "0", "-pix_fmt", "yuv420p", "-c:a:0", "aac", "-c:a:1", "pcm_mulaw")
            .Output(path));
        var bytes = await File.ReadAllBytesAsync(path);
        var entry = Enumerable.Range(0, bytes.Length - 20)
            .Single(i => bytes.AsSpan(i, 4).SequenceEqual("stsd"u8) && bytes.AsSpan(i + 16, 4).SequenceEqual("ulaw"u8));
        "zzzz"u8.CopyTo(bytes.AsSpan(entry + 16));
        await File.WriteAllBytesAsync(path, bytes);

        var result = await Engine().SplitAsync(new SplitRequest(path, Cuts, In("out")));

        foreach (var part in result.Segments)
        {
            (await KindsAsync(part.Path)).Should().BeEquivalentTo(new[] { "video", "audio", "audio" }, part.Path);
        }

        result.Warnings.Should().NotContain(w => w.Contains(UnreadSoundSaid));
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

    /// <summary>12 s of a DVD's <c>.vob</c>: pictures in B-picture order, sound, and the navigation track ahead of them.</summary>
    private async Task<string> DvdAsync()
    {
        var path = In("source.vob");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc2=duration=12:size=320x240:rate=25")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=12")
            .Raw("-c:v", "mpeg2video", "-bf", "2", "-g", "25", "-sc_threshold", "1000000000", "-c:a", "ac3", "-f", "dvd").Output(path));
        JoinDataTrackIntegrationTests.FillNavigationPacks(path);
        (await KindsAsync(path)).Should().BeEquivalentTo(new[] { "data", "video", "audio" }, "precondition");
        (await HashesAsync(path, "d")).Should().NotBeEmpty("precondition: the navigation track holds packets");
        return path;
    }

    private const string NavigationNote = "The disc's navigation data (its menu and chapter points) was not copied.";

    // serves-spec: SPEC-001#I92 - T-444, the repro, written first: a split of a DVD's .vob failed before anything was written
    // (ffmpeg's "Invalid media type data for output stream #0").
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task ADvdsVob_SplitsIntoItsParts_WithoutTheNavigationTrack()
    {
        RequireBinaries();
        var source = await DvdAsync();

        var result = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out")));

        result.Segments.Should().HaveCount(3);
        foreach (var part in result.Segments)
        {
            (await KindsAsync(part.Path)).Should().BeEquivalentTo(new[] { "video", "audio" }, part.Path);
        }

        await AssertEveryPacketAsync(source, result.Segments.Select(s => s.Path).ToList());
        result.Warnings.Should().Contain(NavigationNote).And.NotContain(w => w.Contains("data tracks"));
    }

    // serves-spec: SPEC-001#I92 - one part at a time, and a Bulk Cut row in both precisions (Exact falls back to the lossless
    // cut on a program stream).
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(CutPrecision.Lossless)]
    [InlineData(CutPrecision.Exact)]
    public async Task ABulkCutRowOfADvdsVob_IsWritten(CutPrecision precision)
    {
        RequireBinaries();
        var source = await DvdAsync();
        var probe = new MediaProbe(new FfprobeRunner(Locator()));
        var bulk = new BulkTrimEngine(
            Engine(), new KeptMiddleRequestBuilder(probe), new SmartCutEngine(new FfmpegRunner(Locator()), probe));

        var batch = await bulk.RunAsync(
            new[] { new BulkTrimItem(source, Cuts[0], Cuts[1], In("kept.vob")) }, new BulkTrimOptions(Precision: precision));

        batch.DoneCount.Should().Be(1, string.Join("; ", batch.Items.Select(i => i.Error?.FullText)));
        (await KindsAsync(In("kept.vob"))).Should().BeEquivalentTo(new[] { "video", "audio" });
    }
}
