using System.Buffers.Binary;
using System.Text;
using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-348: what an MP4 hides at its end, or in its sound alone, stays hidden in the parts. The sources are synthetic, their edit lists
/// patched in place (no muxer option writes these shapes).
/// </summary>
[Trait("serves-spec", "SPEC-001")]
public sealed class HiddenEdgesIntegrationTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "vsj-hidden-" + Guid.NewGuid().ToString("N"))).FullName;

    private readonly ITestOutputHelper _output;

    public HiddenEdgesIntegrationTests(ITestOutputHelper output) => _output = output;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    private void RequireBinaries()
    {
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    private static FfmpegBinaryLocator Locator() => new(
        ffmpegOverride: FfmpegTestBinaries.Ffmpeg, ffprobeOverride: FfmpegTestBinaries.Ffprobe);

    private Task<string> MakeAsync(string name = "full.mp4", int seconds = 6, int gop = 30) => SmartCutJointIntegrityTests.MakeFixtureAsync(
        _dir, name, seconds, 30, "-c:v", "libx264", "-g", $"{gop}", "-keyint_min", $"{gop}", "-sc_threshold", "0");

    private async Task<(SplitResult Result, string[] Parts)> SplitAsync(string source, int[]? selected, params double[] cuts)
    {
        var probe = new MediaProbe(new FfprobeRunner(Locator()));
        var engine = new SplitEngine(new FfmpegRunner(Locator()), probe, new ErrorLogWriter(Path.Combine(_dir, "logs")));
        var outDir = Path.Combine(_dir, "out-" + Guid.NewGuid().ToString("N"));
        var result = await engine.SplitAsync(new SplitRequest(source, cuts.Select(S).ToList(), outDir, SelectedSegmentIndices: selected));
        return (result, result.Segments.Select(s => s.Path).ToArray());
    }

    private static async Task<int> HiddenSoundAsync(string path) => (await LosslessBoundary.AudioPacketTimesAsync(path)).Count(t => t < -0.03);

    // Row 1: the edit ends at 3.0 s. Stream copy's usual overrun at an end (T-220) is at most 3 pictures.
    [SkippableTheory]
    [InlineData(new[] { 1.0, 2.0 }, null)]
    [InlineData(new[] { 1.0, 2.0 }, new[] { 3 })]
    [InlineData(new[] { 1.5 }, null)]
    [InlineData(new[] { 1.5 }, new[] { 2 })]
    public async Task LastPart_EndsWhereTheSourceEnds(double[] cuts, int[]? selected)
    {
        RequireBinaries();
        var src = Patch(await MakeAsync(), "end3.mp4", endMs: 3000);
        (await LosslessBoundary.CountFramesAsync(src)).Should().Be(90, "precondition: the source shows 3 s");

        var (result, parts) = await SplitAsync(src, selected, cuts);

        var lastStart = result.Segments[^1].ActualStart.TotalSeconds;
        var planned = (int)Math.Round((3.0 - lastStart) * 30);
        (await LosslessBoundary.CountFramesAsync(parts[^1])).Should().BeInRange(planned, planned + 3);
        (await LosslessBoundary.AudioPacketTimesAsync(parts[^1])).Count.Should().BeLessThan((int)((3.0 - lastStart) * 44100 / 1024) + 4);
    }

    [SkippableFact]
    public async Task AFileThatHidesNothing_KeepsItsLastPartWhole()
    {
        RequireBinaries();
        var src = await MakeAsync();

        var (result, parts) = await SplitAsync(src, null, 2.0, 4.0);

        (await LosslessBoundary.CountFramesAsync(parts[^1])).Should().Be(60);
        result.Warnings.Should().BeEmpty();
    }

    // The edit ends the picture on a keyframe while the sound runs on a little: that keyframe is no cut, and no shown sound is lost.
    [SkippableTheory]
    [InlineData(null)]
    [InlineData(new[] { 2 })]
    public async Task ACutBesideTheHiddenEnd_DoesNotStartAPartInWhatIsHidden(int[]? selected)
    {
        RequireBinaries();
        var src = Patch(await MakeAsync(), "kfend.mp4", endMs: 3000, soundEndMs: 3060);

        var (result, parts) = await SplitAsync(src, selected, 2.8);

        result.Segments[^1].ActualStart.Should().BeLessThan(S(3));
        var planned = (int)Math.Round((3.0 - result.Segments[^1].ActualStart.TotalSeconds) * 30);
        (await LosslessBoundary.CountFramesAsync(parts[^1])).Should().BeInRange(planned, planned + 3);
        var lastSound = (await LosslessBoundary.AudioPacketTimesAsync(src))[^1] - result.Segments[^1].ActualStart.TotalSeconds;
        (await LosslessBoundary.AudioPacketTimesAsync(parts[^1]))[^1].Should().BeApproximately(lastSound, 0.05);
        result.Warnings.Should().NotContain(w => w.Contains("hides", StringComparison.Ordinal));
    }

    // An edit list of two pieces: the shown pictures of the second are decoded after the first hidden one, so nothing is ended.
    [SkippableFact]
    public async Task AnEditListOfTwoPieces_LosesNoShownPicture()
    {
        RequireBinaries();
        var src = Patch(await MakeAsync("long.mp4", 11), "two.mp4", pieces: new[] { (0.0, 3.5), (6.5, 4.0) });
        var shown = await LosslessBoundary.CountFramesAsync(src);

        var (_, parts) = await SplitAsync(src, null, 3.0);

        var written = 0;
        foreach (var part in parts)
        {
            written += await LosslessBoundary.CountFramesAsync(part);
        }

        written.Should().BeGreaterThanOrEqualTo(shown);
    }

    // T-349: pieces of the source played one after the other. 10 s of 30 fps, a keyframe a second: 0-4 s, then 7-12 s shown from 4 s on.
    // Behind each piece the file goes on to its next keyframe, so 4 s and 5 s each name two places. A cut there cannot be made.
    [SkippableTheory]
    [InlineData(4.0, null)]
    [InlineData(4.0, new[] { 1 })]
    [InlineData(4.0, new[] { 2 })]
    [InlineData(5.0, null)]
    public async Task ACutWherePiecesOverlap_IsRefusedWithTheNearestPlaces(double cut, int[]? selected)
    {
        RequireBinaries();
        var src = await TwoPiecesAsync();

        var act = () => SplitAsync(src, selected, cut);

        (await act.Should().ThrowAsync<SplitException>()).Which.Message.Should()
            .Contain($"cut at {cut:0.###} s").And.EndWith("Move the cut to 3 s or to 6 s.");
        Directory.GetFiles(_dir, "*_part*", SearchOption.AllDirectories).Should().BeEmpty();
    }

    // Away from the joint every part is the source's own pictures, and only the part over the joint says what it shows.
    [SkippableTheory]
    [InlineData(null)]
    [InlineData(new[] { 1, 2, 3, 4 })]
    [InlineData(new[] { 1, 2, 4 })]
    public async Task CutsAwayFromTheJoint_LoseNoPicture_AndTheJointIsNamed(int[]? selected)
    {
        RequireBinaries();
        var src = await TwoPiecesAsync();
        var shown = await PicturesAsync(src);
        shown.Should().HaveCount(270, "precondition: 4 s and 5 s");

        var (result, parts) = await SplitAsync(src, selected, 2.0, 3.0, 6.0);

        var bounds = new[] { (0, 60), (60, 90), (90, 180), (180, 270) };
        var numbers = selected ?? new[] { 1, 2, 3, 4 };
        for (var i = 0; i < parts.Length; i++)
        {
            var (from, to) = bounds[numbers[i] - 1];
            var written = await PicturesAsync(parts[i]);
            written[0].Should().Be(shown[from], $"part {numbers[i]} starts on its keyframe");
            shown.Skip(from).Take(to - from).Except(written).Should().BeEmpty($"part {numbers[i]} holds its pictures");
            if (numbers[i] is 1 or 2)
            {
                written.Should().Equal(shown.Skip(from).Take(to - from));
            }
        }

        result.Warnings.Where(w => w.Contains("pieces", StringComparison.Ordinal)).Should().HaveCount(numbers.Contains(3) ? 1 : 0);
        if (numbers.Contains(3))
        {
            result.Warnings.Should().ContainSingle(w => w.StartsWith("Part 3 ", StringComparison.Ordinal));
        }
    }

    [SkippableFact]
    public async Task TheRefusal_NamesTheTimeAsked_AndTheOneSideThatWorks()
    {
        RequireBinaries();
        var src = Patch(await MakeAsync("long.mp4", 16), "near.mp4", pieces: new[] { (0.0, 1.0), (3.9, 8.0) });

        var act = () => SplitAsync(src, null, 1.1);

        (await act.Should().ThrowAsync<SplitException>()).Which.Message.Should()
            .StartWith("Cannot cut at 1.1 s (its nearest keyframe is at 1").And.Contain("Move the cut to 2.").And.NotContain(" or to ");
    }

    // Only the cuts of the parts written count: 4 s cannot be cut, and no written part touches it.
    [SkippableFact]
    public async Task ACutNoWrittenPartTouches_IsNotRefused()
    {
        RequireBinaries();
        var src = await TwoPiecesAsync();

        var (_, parts) = await SplitAsync(src, new[] { 1 }, 2.0, 4.0);

        (await PicturesAsync(parts[0])).Should().Equal((await PicturesAsync(src)).Take(60));
    }

    [SkippableFact]
    public async Task AKeptPartWithAFinishedName_IsNotNamedByNumber()
    {
        RequireBinaries();
        var engine = new SplitEngine(new FfmpegRunner(Locator()), new MediaProbe(new FfprobeRunner(Locator())), new ErrorLogWriter(Path.Combine(_dir, "logs")));

        var result = await engine.SplitAsync(new SplitRequest(
            await TwoPiecesAsync(), new[] { S(3), S(6) }, Path.Combine(_dir, "kept"), "kept.mp4", SelectedSegmentIndices: new[] { 2 })
        { NamingPatternIsLiteral = true });

        result.Warnings.Should().ContainSingle(w => w.StartsWith("The kept part may stutter", StringComparison.Ordinal));
    }

    // One group of pictures as long as the piece: there is no place left to cut.
    [SkippableFact]
    public async Task AFileWithNoPlaceToCut_SaysSo()
    {
        RequireBinaries();
        var src = Patch(await MakeAsync("sparse.mp4", 20, 150), "none.mp4", pieces: new[] { (0.0, 5.0), (10.0, 6.0) });

        var act = () => SplitAsync(src, null, 5.0);

        (await act.Should().ThrowAsync<SplitException>()).Which.Message.Should().Contain("cannot be split");
    }

    [SkippableFact]
    public async Task OnlyAnEditListOfSeveralPieces_IsAskedAboutThem()
    {
        RequireBinaries();
        var probe = new MediaProbe(new FfprobeRunner(Locator()));
        var plain = await MakeAsync();

        probe.HasSeveralPieces(plain).Should().BeFalse();
        probe.HasSeveralPieces(Patch(plain, "late.mp4", emptyVideoMs: 500)).Should().BeFalse("an empty edit is no piece");
        var two = await TwoPiecesAsync();
        probe.HasSeveralPieces(two).Should().BeTrue();

        // Shapes the keyframe reader declines and ffmpeg plays: no ftyp first (an old QuickTime file), and bytes after the last box.
        var bytes = await File.ReadAllBytesAsync(two);
        var trailing = Path.Combine(_dir, "trailing.mp4");
        await File.WriteAllBytesAsync(trailing, bytes.Concat(new byte[12]).ToArray());
        probe.HasSeveralPieces(trailing).Should().BeTrue();
        "wide"u8.CopyTo(bytes.AsSpan(4));
        var noType = Path.Combine(_dir, "notype.mov");
        await File.WriteAllBytesAsync(noType, bytes);
        probe.HasSeveralPieces(noType).Should().BeTrue();
        await FluentActions.Awaiting(() => SplitAsync(noType, null, 5.0)).Should().ThrowAsync<SplitException>();
        probe.HasSeveralPieces(Path.Combine(_dir, "none.mp4")).Should().BeFalse();
    }

    // ffprobe with an interval that has no end now and then prints nothing and exits 0: what is hidden was then missed.
    [SkippableFact]
    public async Task TheReadOfTheHiddenEnd_StatesItsEnd()
    {
        RequireBinaries();
        var ffprobe = new Recorder(new FfprobeRunner(Locator()));

        await new MediaProbe(ffprobe).GetHiddenEdgesAsync(await MakeAsync(), S(6));

        ffprobe.Intervals.Should().HaveCount(2).And.OnlyContain(i => !i.EndsWith('%'));
    }

    private sealed class Recorder(IFfprobeRunner inner) : IFfprobeRunner
    {
        public List<string> Intervals { get; } = new();

        public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
        {
            var tokens = args.ToList().ToList();
            Intervals.AddRange(tokens.Skip(tokens.IndexOf("-read_intervals") + 1).Take(tokens.Contains("-read_intervals") ? 1 : 0));
            return inner.RunJsonAsync(args, ct);
        }
    }

    // The read of the pieces fails: a file known to have them is not cut on a guess.
    [SkippableFact]
    public async Task PiecesThatCannotBeRead_AreNotCut()
    {
        RequireBinaries();
        var src = await TwoPiecesAsync();
        var engine = new SplitEngine(
            new FfmpegRunner(Locator()), new MediaProbe(new NoPieces(new FfprobeRunner(Locator()))), new ErrorLogWriter(Path.Combine(_dir, "logs")));

        var act = () => engine.SplitAsync(new SplitRequest(src, new[] { S(2) }, Path.Combine(_dir, "unread")));

        (await act.Should().ThrowAsync<SplitException>()).Which.Message.Should().Contain("could not be read");
    }

    private sealed class NoPieces(IFfprobeRunner inner) : IFfprobeRunner
    {
        public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
        {
            var tokens = args.ToList();
            return tokens.Contains("packet=pts_time,dts_time,flags") && !tokens.Contains("-read_intervals")
                ? throw new FfprobeException(1, new[] { "no" })
                : inner.RunJsonAsync(args, ct);
        }
    }

    private async Task<string> TwoPiecesAsync() =>
        Patch(await MakeAsync("long.mp4", 16), "pieces.mp4", pieces: new[] { (0.0, 4.0), (7.0, 5.0) });

    private static async Task<List<string>> PicturesAsync(string path)
    {
        var outFile = path + ".md5";
        var run = await new FfmpegRunner(Locator()).RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error").Input(path).Raw("-map", "0:v:0", "-fps_mode", "passthrough", "-f", "framemd5").Output(outFile));
        run.ExitCode.Should().Be(0, run.StdErrText);
        return File.ReadLines(outFile).Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Split(',')[^1].Trim()).ToList();
    }

    // Row 2: 1.0 s of sound hidden before the start, no picture.
    [SkippableTheory]
    [InlineData(null)]
    [InlineData(new[] { 1 })]
    public async Task FirstPart_KeepsHiddenSoundHidden(int[]? selected)
    {
        RequireBinaries();
        var src = Patch(await MakeAsync(), "snd.mp4", soundSkip: 1.0);
        var hidden = await HiddenSoundAsync(src);
        hidden.Should().BeGreaterThan(30, "precondition");

        var (_, parts) = await SplitAsync(src, selected, 3.0);

        (await HiddenSoundAsync(parts[0])).Should().Be(hidden);
    }

    // Row 2's common small case: trimmed exactly on a keyframe, a few sound packets before the first picture.
    [SkippableTheory]
    [InlineData(null)]
    [InlineData(new[] { 1 })]
    public async Task FirstPart_OfATrimOnAKeyframe_StartsOnItsFirstPicture(int[]? selected)
    {
        RequireBinaries();
        var full = await MakeAsync();
        var src = Path.Combine(_dir, "kf.mp4");
        var run = await new FfmpegRunner(Locator()).RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error", "-ss", "2.0").Input(full).Raw("-map", "0", "-c", "copy").Output(src));
        run.ExitCode.Should().Be(0, run.StdErrText);
        var hidden = await HiddenSoundAsync(src);
        hidden.Should().BeGreaterThan(1, "precondition");

        var (_, parts) = await SplitAsync(src, selected, 2.0);

        (await HiddenSoundAsync(parts[0])).Should().Be(hidden);
    }

    // Row 3: pictures hidden before the start AND the video delayed by an empty edit. ffmpeg's muxers cannot hide that: the result says so.
    [SkippableTheory]
    [InlineData(500, 0.5)]
    [InlineData(2000, 0.8)]
    public async Task FirstPart_OfADelayedVideoThatHidesPictures_SaysWhatItShows(int delayMs, double shown)
    {
        RequireBinaries();
        var whole = await MakeAsync("cfr25.mp4", 20, 75);
        var negkf = Path.Combine(_dir, "negkf.mp4");
        var run = await new FfmpegRunner(Locator()).RunAsync(FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error", "-ss", "3.3").Input(whole).Raw("-map", "0", "-c", "copy", "-avoid_negative_ts", "disabled").Output(negkf));
        run.ExitCode.Should().Be(0, run.StdErrText);
        var src = Patch(negkf, "delayed.mp4", emptyVideoMs: delayMs);

        var (result, _) = await SplitAsync(src, new[] { 1 }, delayMs / 1000.0 + 1.7);

        result.Warnings.Should().ContainSingle(w => w.Contains("hides before its start", StringComparison.Ordinal))
            .Which.Should().Contain(shown.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " s");
    }

    /// <summary>Patch the edit lists of a file whose <c>moov</c> is last (ffmpeg's default), so no chunk offset moves.</summary>
    private string Patch(
        string source,
        string name,
        int? endMs = null,
        double? soundSkip = null,
        int? emptyVideoMs = null,
        int? soundEndMs = null,
        (double From, double Length)[]? pieces = null)
    {
        var bytes = File.ReadAllBytes(source).ToList();
        var moov = Children(bytes, 0, bytes.Count).Single(b => b.Type == "moov");
        foreach (var trak in Children(bytes, moov.Start, moov.End).Where(b => b.Type == "trak").Reverse().ToList())
        {
            var mdia = Child(bytes, trak, "mdia");
            var kind = Encoding.ASCII.GetString(bytes.GetRange(Child(bytes, mdia, "hdlr").Start + 8, 4).ToArray());
            var edts = Child(bytes, trak, "edts");
            var elst = Child(bytes, edts, "elst");
            var entry = elst.Start + 8;
            if (endMs is { } end)
            {
                Write(bytes, entry, end);
                Write(bytes, Child(bytes, trak, "tkhd").Start + 20, end);
            }

            if (soundEndMs is { } soundEnd && kind == "soun")
            {
                Write(bytes, entry, soundEnd);
                Write(bytes, Child(bytes, trak, "tkhd").Start + 20, soundEnd);
            }

            if (pieces is not null)
            {
                var scale = Read(bytes, Child(bytes, mdia, "mdhd").Start + 12);
                var origin = Read(bytes, entry + 4);
                var table = new List<byte>();
                foreach (var (from, length) in pieces)
                {
                    var one = new byte[12];
                    BinaryPrimitives.WriteInt32BigEndian(one, (int)(length * 1000));
                    BinaryPrimitives.WriteInt32BigEndian(one.AsSpan(4), origin + (int)(from * scale));
                    BinaryPrimitives.WriteInt32BigEndian(one.AsSpan(8), 0x10000);
                    table.AddRange(one);
                }

                Write(bytes, elst.Start + 4, pieces.Length);
                bytes.RemoveRange(entry, 12);
                bytes.InsertRange(entry, table);
                foreach (var start in new[] { elst.Start, edts.Start, trak.Start, moov.Start })
                {
                    Write(bytes, start - 8, Read(bytes, start - 8) + table.Count - 12);
                }

                Write(bytes, Child(bytes, trak, "tkhd").Start + 20, (int)(pieces.Sum(p => p.Length) * 1000));
            }

            if (soundSkip is { } skip && kind == "soun")
            {
                var scale = Read(bytes, Child(bytes, mdia, "mdhd").Start + 12);
                Write(bytes, entry, Read(bytes, entry) - (int)(skip * 1000));
                Write(bytes, entry + 4, Read(bytes, entry + 4) + (int)(skip * scale));
            }

            if (emptyVideoMs is { } empty && kind == "vide")
            {
                Write(bytes, elst.Start + 4, 2);
                var added = new byte[12];
                BinaryPrimitives.WriteInt32BigEndian(added, empty);
                BinaryPrimitives.WriteInt32BigEndian(added.AsSpan(4), -1);
                BinaryPrimitives.WriteInt32BigEndian(added.AsSpan(8), 0x10000);
                bytes.InsertRange(entry, added);
                foreach (var start in new[] { elst.Start, edts.Start, trak.Start, moov.Start })
                {
                    Write(bytes, start - 8, Read(bytes, start - 8) + added.Length);
                }
            }
        }

        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes.ToArray());
        return path;
    }

    private static int Read(List<byte> b, int at) => BinaryPrimitives.ReadInt32BigEndian(b.GetRange(at, 4).ToArray());

    private static void Write(List<byte> b, int at, int value)
    {
        var four = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(four, value);
        for (var i = 0; i < 4; i++)
        {
            b[at + i] = four[i];
        }
    }

    private static (string Type, int Start, int End) Child(List<byte> b, (string Type, int Start, int End) box, string type) =>
        Children(b, box.Start, box.End).Single(c => c.Type == type);

    private static IEnumerable<(string Type, int Start, int End)> Children(List<byte> b, int from, int to)
    {
        var found = new List<(string, int, int)>();
        while (from + 8 <= to)
        {
            var size = Read(b, from);
            if (size < 8)
            {
                break; // the 64-bit mdat header of a large file; none here
            }

            found.Add((Encoding.ASCII.GetString(b.GetRange(from + 4, 4).ToArray()), from + 8, from + size));
            from += size;
        }

        return found;
    }
}
