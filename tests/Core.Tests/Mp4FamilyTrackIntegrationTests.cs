using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-346: ffmpeg picks a muxer by the output's name, and the MP4 family's hold different codecs. A file holding a track the
/// muxer of its own name cannot (an <c>.m4v</c> with E-AC-3, a <c>.3gp</c> with Opus, an <c>.mp4</c> with TrueHD, a <c>.mov</c>
/// with a chapter track) was not cut at all: "Could not write header".
/// </summary>
public sealed class Mp4FamilyTrackIntegrationTests : IDisposable
{
    private const double Seconds = 12;

    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public Mp4FamilyTrackIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t346-" + Guid.NewGuid().ToString("N"));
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

    private static readonly TimeSpan[] Cuts = { TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8) };

    private SplitEngine Engine() => new(
        new FfmpegRunner(Locator()), new MediaProbe(new FfprobeRunner(Locator())), new ErrorLogWriter(In("logs")));

    private static async Task MakeAsync(FfmpegArgs args)
    {
        var run = await new FfmpegRunner(Locator()).RunAsync(args);
        run.ExitCode.Should().Be(0, "the fixture must be produced before anything is asserted: " + run.StdErrText);
    }

    /// <summary>
    /// 12 s of H.264 (a keyframe every 2 s) with one sound track per <paramref name="sounds"/> encoder, written by the MP4
    /// writer under <paramref name="name"/>: what a tool that forces that writer leaves behind.
    /// </summary>
    private async Task<string> SourceAsync(string name, params string[] sounds)
    {
        var path = In(name);
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", $"testsrc2=size=320x240:rate=30:duration={Seconds}");
        for (var i = 0; i < sounds.Length; i++)
        {
            var tone = (440 * (i + 1)).ToString(CultureInfo.InvariantCulture);
            args.Raw("-f", "lavfi", "-i", $"sine=frequency={tone}:sample_rate=48000:duration={Seconds}");
        }

        args.Raw("-map", "0:v:0");
        for (var i = 0; i < sounds.Length; i++)
        {
            args.Raw("-map", $"{i + 1}:a:0");
        }

        args.Raw("-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-g", "60", "-keyint_min", "60", "-sc_threshold", "0");
        for (var i = 0; i < sounds.Length; i++)
        {
            args.Raw($"-c:a:{i}", sounds[i], $"-ac:a:{i}", "2");
        }

        await MakeAsync(args.Raw("-strict", "-2", "-t", "12", "-f", "mp4").Output(path));
        return path;
    }

    private static async Task<JsonDocument> ProbeJsonAsync(string path, params string[] entries) =>
        JsonDocument.Parse(await new FfprobeRunner(Locator()).RunJsonAsync(
            FfmpegArgs.ForFfprobe().Raw("-v", "error").Raw(entries).Raw("-print_format", "json").Input(path)));

    private static async Task<IReadOnlyList<string>> CodecsAsync(string path)
    {
        using var doc = await ProbeJsonAsync(path, "-show_entries", "stream=codec_name,codec_type");
        return doc.RootElement.GetProperty("streams").EnumerateArray()
            .Where(s => s.GetProperty("codec_type").GetString() is "video" or "audio")
            .Select(s => s.GetProperty("codec_name").GetString()!)
            .ToList();
    }

    private static async Task<IReadOnlyList<string>> ChapterTitlesAsync(string path)
    {
        using var doc = await ProbeJsonAsync(path, "-show_chapters");
        return doc.RootElement.GetProperty("chapters").EnumerateArray()
            .Select(c => c.GetProperty("tags").GetProperty("title").GetString()!)
            .ToList();
    }

    private static async Task<IReadOnlyList<string>> HashesAsync(string path, string stream)
    {
        using var doc = await ProbeJsonAsync(
            path, "-select_streams", stream, "-show_data_hash", "md5", "-show_entries", "packet=data_hash");
        return doc.RootElement.GetProperty("packets").EnumerateArray().Select(p => p.GetProperty("data_hash").GetString()!).ToList();
    }

    /// <summary>The parts, one after another, hold every packet of the picture and of each sound track, once each and in order.</summary>
    private static async Task AssertEveryPacketAsync(string source, IReadOnlyList<string> parts, int soundTracks)
    {
        var streams = new[] { "V:0" }.Concat(Enumerable.Range(0, soundTracks).Select(i => "a:" + i.ToString(CultureInfo.InvariantCulture)));
        foreach (var stream in streams)
        {
            var written = new List<string>();
            foreach (var part in parts)
            {
                written.AddRange(await HashesAsync(part, stream));
            }

            written.Should().Equal(await HashesAsync(source, stream), stream);
        }
    }

    // serves-spec: SPEC-001#I95 - the repro, written first: each split stopped with "Could not write header".
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".m4v", "aac", "eac3")]
    [InlineData(".m4v", "aac", "libmp3lame")]
    [InlineData(".m4v", "libopus", "aac")]
    [InlineData(".3gp", "aac", "libopus")]
    [InlineData(".3gp", "aac", "ac3")]
    [InlineData(".3g2", "aac", "eac3")]
    [InlineData(".f4v", "aac", "ac3")]
    [InlineData(".mp4", "aac", "truehd")]
    [InlineData(".mov", "aac", "libopus")]
    public async Task ASplit_OfATrackTheNamesOwnWriterCannotHold_KeepsEveryTrack(string extension, string first, string second)
    {
        RequireBinaries();
        var source = await SourceAsync("source" + extension, first, second);

        var result = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out")));

        result.Segments.Should().HaveCount(3);
        foreach (var part in result.Segments)
        {
            Path.GetExtension(part.Path).Should().Be(extension);
            (await CodecsAsync(part.Path)).Should().Equal(await CodecsAsync(source), part.Path);
        }

        await AssertEveryPacketAsync(source, result.Segments.Select(s => s.Path).ToList(), 2);
    }

    // serves-spec: SPEC-001#I95 - one part at a time, as the Split screen's selection and a Bulk Cut row ask.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".m4v", "eac3")]
    [InlineData(".3gp", "libopus")]
    [InlineData(".mp4", "truehd")]
    public async Task EachSelectedPart_OfSuchAFile_KeepsEveryTrack(string extension, string second)
    {
        RequireBinaries();
        var source = await SourceAsync("source" + extension, "aac", second);
        var parts = new List<string>();

        for (var part = 1; part <= 3; part++)
        {
            var result = await Engine().SplitAsync(new SplitRequest(
                source, Cuts, In("out" + part), SelectedSegmentIndices: new[] { part }));

            var written = result.Segments.Single().Path;
            (await CodecsAsync(written)).Should().Equal(await CodecsAsync(source), written);
            parts.Add(written);
        }

        // TrueHD's packets are 0.8 ms, and a sought part drops the few ahead of its keyframe, in a .mkv too: its track is
        // held to be there, and the others packet by packet.
        await AssertEveryPacketAsync(source, parts, second == "truehd" ? 1 : 2);
    }

    // serves-spec: SPEC-001#I95 / SPEC-001#I82 - two or more parts that end before the file's end take the subtitle from a side
    // file, which is written by the same writer as the parts.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task TheSideFileOfASubtitle_IsWrittenByAWriterThatTakesIt()
    {
        RequireBinaries();
        var plain = await SourceAsync("plain.mp4", "aac", "eac3");
        await File.WriteAllTextAsync(In("words.srt"), "1\n00:00:01,000 --> 00:00:02,000\none\n\n2\n00:00:05,000 --> 00:00:06,000\ntwo\n");
        var source = In("source.m4v");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(plain).Input(In("words.srt"))
            .Raw("-map", "0", "-map", "1", "-c", "copy", "-c:s", "mov_text", "-f", "mp4").Output(source));

        var result = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out"), SelectedSegmentIndices: new[] { 1, 2 }));

        result.Segments.Should().HaveCount(2);
        foreach (var part in result.Segments)
        {
            using var doc = await ProbeJsonAsync(part.Path, "-show_entries", "stream=codec_name");
            doc.RootElement.GetProperty("streams").EnumerateArray().Select(s => s.GetProperty("codec_name").GetString())
                .Should().Equal("h264", "aac", "eac3", "mov_text");
        }
    }

    // serves-spec: SPEC-001#I95 / SPEC-001#I88 - a .mov written by the MP4 muxer leaves its timecode track out, and that muxer
    // makes none of its own from the picture's tag: every part would state the source's start time.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMovWrittenByTheMp4Muxer_GetsNoTimecodeTrack(bool oneAtATime)
    {
        RequireBinaries();
        var made = await SourceAsync("made.mp4", "aac", "libopus");
        var source = In("source.mov");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(made)
            .Raw("-map", "0", "-c", "copy", "-timecode", "01:00:00:00", "-f", "mp4").Output(source));
        using (var probed = await ProbeJsonAsync(source, "-show_entries", "stream=codec_type"))
        {
            probed.RootElement.GetProperty("streams").EnumerateArray().Select(s => s.GetProperty("codec_type").GetString())
                .Should().Contain("data", "precondition: the source has a timecode track");
        }

        var result = await Engine().SplitAsync(new SplitRequest(
            source, Cuts, In("out"), SelectedSegmentIndices: oneAtATime ? new[] { 2 } : null));

        foreach (var part in result.Segments)
        {
            using var doc = await ProbeJsonAsync(part.Path, "-show_entries", "stream=codec_type");
            doc.RootElement.GetProperty("streams").EnumerateArray().Select(s => s.GetProperty("codec_type").GetString())
                .Should().Equal(new[] { "video", "audio", "audio" }, part.Path);
        }

        result.Warnings.Should().ContainSingle().Which.Should().Contain("data tracks");
    }

    // serves-spec: SPEC-001#I95 - AMR in an .mp4, a phone's recording under that name: the QuickTime muxer writes it.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnMp4WithAmrSound_IsSplit_ByTheQuickTimeMuxer()
    {
        RequireBinaries();
        var source = In("phone.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc2=size=320x240:rate=30:duration=12")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=8000:duration=12")
            .Raw("-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-g", "60", "-keyint_min", "60", "-sc_threshold", "0")
            .Raw("-c:a", "libopencore_amrnb", "-ac", "1", "-b:a", "12.2k", "-t", "12", "-f", "3gp").Output(source));

        var result = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out")));

        result.Segments.Should().HaveCount(3);
        foreach (var part in result.Segments)
        {
            (await CodecsAsync(part.Path)).Should().Equal("h264", "amr_nb");
        }

        await AssertEveryPacketAsync(source, result.Segments.Select(s => s.Path).ToList(), 1);
    }

    /// <summary>A 12 s source with three chapters, written by the writer its own name picks, which keeps them in a track too.</summary>
    private async Task<string> ChapterSourceAsync(string extension)
    {
        var chapters = In("chapters.txt");
        await File.WriteAllTextAsync(chapters, ";FFMETADATA1\n" + string.Concat(Enumerable.Range(0, 3).Select(i =>
            $"[CHAPTER]\nTIMEBASE=1/1\nSTART={i * 4}\nEND={(i + 1) * 4}\ntitle=c{i}\n")));
        var source = In("source" + extension);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc2=size=320x240:rate=30:duration=12")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=12")
            .Input(chapters)
            .Raw("-map", "0:v:0", "-map", "1:a:0", "-map_chapters", "2")
            .Raw("-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-g", "60", "-keyint_min", "60", "-sc_threshold", "0", "-c:a", "aac")
            .Output(source));
        using var doc = await ProbeJsonAsync(source, "-show_entries", "stream=codec_type");
        doc.RootElement.GetProperty("streams").EnumerateArray().Select(s => s.GetProperty("codec_type").GetString())
            .Should().Contain("data", "precondition: the chapters are a track too");
        return source;
    }

    // serves-spec: SPEC-001#I95 - the chapter track of an .m4v or .mov, which its writer refuses when it is copied as a track,
    // while it writes one of its own from the file's chapters: in a part written on its own, so a split into all parts of such a
    // file is written one run a part.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".m4v", false)]
    [InlineData(".mov", false)]
    [InlineData(".m4v", true)]
    [InlineData(".mov", true)]
    public async Task AFileWithAChapterTrack_IsSplit_AndItsPartsKeepTheirChapters(string extension, bool oneAtATime)
    {
        RequireBinaries();
        var source = await ChapterSourceAsync(extension);
        var parts = new List<string>();

        if (oneAtATime)
        {
            for (var part = 1; part <= 3; part++)
            {
                var result = await Engine().SplitAsync(new SplitRequest(
                    source, Cuts, In("out" + part), SelectedSegmentIndices: new[] { part }));
                parts.Add(result.Segments.Single().Path);
                result.Warnings.Should().BeEmpty();
            }
        }
        else
        {
            var result = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out")));
            parts.AddRange(result.Segments.Select(s => s.Path));
            result.Warnings.Should().BeEmpty();
        }

        parts.Should().HaveCount(3);
        for (var i = 0; i < parts.Count; i++)
        {
            (await ChapterTitlesAsync(parts[i])).Should().Contain("c" + i.ToString(CultureInfo.InvariantCulture), parts[i]);
        }

        await AssertEveryPacketAsync(source, parts, 1);
    }

    // serves-spec: SPEC-001#I95 - what a store's or HandBrake's .m4v holds at once: chapters, a subtitle and a cover picture.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableFact]
    public async Task AnM4vWithChaptersSubtitleAndCover_IsSplit_AndEveryPartKeepsAllThree()
    {
        RequireBinaries();
        var chaptered = await ChapterSourceAsync(".mp4");
        await File.WriteAllTextAsync(In("words.srt"), "1\n00:00:01,000 --> 00:00:02,000\none\n\n2\n00:00:05,000 --> 00:00:06,000\ntwo\n\n"
            + "3\n00:00:09,000 --> 00:00:10,000\nthree\n");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=160x120:rate=1:duration=1")
            .Raw("-frames:v", "1").Output(In("cover.jpg")));
        var source = In("film.m4v");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(chaptered).Input(In("words.srt")).Input(In("cover.jpg"))
            .Raw("-map", "0:v", "-map", "0:a", "-map", "1", "-map", "2", "-map_chapters", "0", "-c", "copy", "-c:s", "mov_text")
            .Raw("-disposition:v:1", "attached_pic").Output(source));

        var result = await Engine().SplitAsync(new SplitRequest(source, Cuts, In("out")));

        result.Segments.Should().HaveCount(3);
        result.Warnings.Should().BeEmpty();
        for (var i = 0; i < result.Segments.Count; i++)
        {
            var part = result.Segments[i].Path;
            (await CodecsAsync(part)).Should().BeEquivalentTo(new[] { "h264", "aac", "mjpeg" }, part);
            (await ChapterTitlesAsync(part)).Should().Contain("c" + i.ToString(CultureInfo.InvariantCulture), part);
            (await HashesAsync(part, "s")).Should().NotBeEmpty(part);
        }

        await AssertEveryPacketAsync(source, result.Segments.Select(s => s.Path).ToList(), 1);
    }

    // serves-spec: SPEC-001#I95 - a file no writer of the MP4 family can hold is refused, with the track named, before anything
    // is written: a Matroska video under an .mp4 name.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("-c:v libvpx -c:a aac", "VP8 picture (track 1)")]
    [InlineData("-c:v libx264 -c:a aac -c:s srt", "SubRip subtitle (track 3)")]
    public async Task AFileNoWriterOfItsNameCanHold_IsRefusedWithTheTrackNamed(string codecs, string named)
    {
        RequireBinaries();
        await File.WriteAllTextAsync(In("words.srt"), "1\n00:00:01,000 --> 00:00:02,000\none\n");
        var source = In("source.mp4");
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc2=size=320x240:rate=30:duration=12")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=12");
        if (codecs.Contains("srt", StringComparison.Ordinal))
        {
            args.Input(In("words.srt")).Raw("-map", "0", "-map", "1", "-map", "2");
        }

        await MakeAsync(args.Raw(codecs.Split(' ')).Raw("-g", "60", "-f", "matroska").Output(source));

        var split = () => Engine().SplitAsync(new SplitRequest(source, Cuts, In("out")));

        var thrown = (await split.Should().ThrowAsync<SplitException>()).Which;
        thrown.Message.Should().Contain(named).And.Contain(".mp4").And.Contain(".mkv");
        Directory.Exists(In("out")).Should().BeTrue();
        Directory.EnumerateFileSystemEntries(In("out")).Should().BeEmpty("nothing is written for a refused split");
    }

    // serves-spec: SPEC-001#I95 - the frame-exact cut of such a file keeps every track too, on every shape it has.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData(".m4v", "eac3", 3.3, null)]
    [InlineData(".m4v", "eac3", 3.3, 9.3)]
    [InlineData(".m4v", "eac3", 3.3, 3.9)]
    [InlineData(".m4v", "eac3", 4.0, 9.3)]
    [InlineData(".3gp", "libopus", 3.3, null)]
    public async Task AnExactCut_OfSuchAFile_KeepsEveryTrack(string extension, string second, double start, double? end)
    {
        RequireBinaries();
        var source = await SourceAsync("source" + extension, "aac", second);
        var dest = In("exact" + extension);
        var probe = new MediaProbe(new FfprobeRunner(Locator()));

        var result = await new SmartCutEngine(new FfmpegRunner(Locator()), probe).CutAsync(
            source, TimeSpan.FromSeconds(start), end is { } e ? TimeSpan.FromSeconds(e) : null, dest);

        result.FellBack.Should().BeFalse($"the source is exact-cuttable (reason: {result.FallbackReason})");
        using var scope = new AssertionScope();
        (await CodecsAsync(dest)).Should().Equal(await CodecsAsync(source));
        var (_, lines) = await SmartCutJointIntegrity.DecodeAsync(dest);
        lines.Should().BeEmpty("a decode of every stream of the result prints no line");
        foreach (var track in new[] { 0, 1 })
        {
            var want = await SmartCutJointTiming.SourceAudioHashesAsync(source, track, start, end);
            var got = (await SmartCutJointTiming.AudioPacketHashesAsync(dest, track)).Select(p => p.Hash).ToList();
            got.Should().Equal(want, $"sound track {track} is the source's own packets of the range");
        }
    }
}
