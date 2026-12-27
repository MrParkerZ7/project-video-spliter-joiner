using System.Diagnostics;
using System.Globalization;
using System.Text;
using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using VideoSplitJoiner.Core.Thumbnails;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-380, real ffmpeg: an AVI whose header was never finished, as a killed recorder or one that wrote to a pipe leaves it. Its header
/// states no length or a wrong one, so the length is read from its packets (SPEC-004 I69), and it is split and joined by that length
/// (SPEC-001 I83, SPEC-003 I40). Every source is synthetic: 12 s of testsrc 320x240 at 30 fps, a keyframe every 2 s, and a 440 Hz MP3.
/// </summary>
public sealed class AviNeverFinishedIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "vsj-t380-" + Guid.NewGuid().ToString("N"))).FullName;

    public AviNeverFinishedIntegrationTests(ITestOutputHelper output) => _output = output;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    // serves-spec: SPEC-004#I69 - the repro: a killed recording probed 0 s and was refused, a piped one probed 4725 s for 12.
    [Trait("serves-spec", "SPEC-004")]
    [SkippableTheory]
    [InlineData("killed-mpeg4")]
    [InlineData("killed-h264")]
    [InlineData("piped")]
    public async Task ProbeAsync_OfAnAviNeverFinished_ReadsItsTrueLength(string shape)
    {
        RequireBinaries();
        var src = await MakeAsync(shape);

        var result = await Probe().ProbeAsync(src);

        var info = result.Should().BeOfType<ProbeResult.ProbeSucceeded>().Which.Info;
        info.Duration.Should().BeCloseTo(S(12), TimeSpan.FromMilliseconds(100));
    }

    // serves-spec: SPEC-001#I83 - T-380: every part of such a file starts on its own keyframe, whole or one picked.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("killed-mpeg4")]
    [InlineData("killed-h264")]
    [InlineData("piped")]
    public async Task Split_OfAnAviNeverFinished_StartsEachPartOnItsKeyframe(string shape)
    {
        RequireBinaries();
        var src = await MakeAsync(shape);
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        var engine = new SplitEngine(new FfmpegRunner(Locator()), Probe(), new ErrorLogWriter(Path.Combine(_dir, "logs")));

        var all = await engine.SplitAsync(new SplitRequest(src, new[] { S(4), S(8) }, Path.Combine(_dir, "all")));
        var one = await engine.SplitAsync(new SplitRequest(
            src, new[] { S(4), S(8) }, Path.Combine(_dir, "one"), SelectedSegmentIndices: new[] { 3 }));

        all.Segments.Should().HaveCount(3);
        for (var i = 0; i < 3; i++)
        {
            await ShouldStartOnAsync(sourceFrames, all.Segments[i].Path, 120 * i);
        }

        await ShouldStartOnAsync(sourceFrames, one.Segments.Single().Path, 240);
    }

    // serves-spec: SPEC-001#I83 - T-380: one part from the second keyframe, which such a file cannot be sought before.
    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [InlineData("killed-mpeg4")]
    [InlineData("killed-h264")]
    [InlineData("piped")]
    public async Task Split_OfAnAviNeverFinished_FromTheSecondKeyframe_StartsThere(string shape)
    {
        RequireBinaries();
        var src = await MakeAsync(shape);
        var sourceFrames = await LosslessBoundary.FramesAsync(src, _dir);
        var engine = new SplitEngine(new FfmpegRunner(Locator()), Probe(), new ErrorLogWriter(Path.Combine(_dir, "logs")));

        var one = await engine.SplitAsync(new SplitRequest(
            src, new[] { S(2), S(8) }, Path.Combine(_dir, "second"), SelectedSegmentIndices: new[] { 2 }));

        await ShouldStartOnAsync(sourceFrames, one.Segments.Single().Path, 60);
    }

    // serves-spec: SPEC-005#I40 - T-380: an input seek before the second keyframe of such a file landed on that keyframe, so a hover
    // under 2 s showed the picture at 2 s.
    [Trait("serves-spec", "SPEC-005")]
    [SkippableTheory]
    [InlineData("killed-h264")]
    [InlineData("killed-mpeg4")]
    public async Task Thumbnail_BeforeTheSecondKeyframe_ShowsThePictureAtTheTime(string shape)
    {
        RequireBinaries();
        var src = await MakeAsync(shape);
        var closed = await MakeAsync("finished-" + shape.Split('-')[1]);
        var probe = Probe();
        var runner = new FfmpegRunner(Locator());
        var service = new FfmpegThumbnailService(
            runner,
            Path.Combine(_dir, "thumbs"),
            readFromStartUnder: async (path, ct) => await probe.GetReadLengthAsync(path, ct) is null
                ? null
                : await probe.GetSecondKeyframeAsync(path, ct));
        var control = new FfmpegThumbnailService(runner, Path.Combine(_dir, "control"));

        var shown = await service.GetExactThumbnailAsync(src, S(1), 160, CancellationToken.None);
        var expected = await control.GetExactThumbnailAsync(closed, S(1), 160, CancellationToken.None);

        shown.Should().NotBeNull();
        expected.Should().NotBeNull();
        (await LosslessBoundary.FramesAsync(shown!, _dir)).Single().Hash
            .Should().Be((await LosslessBoundary.FramesAsync(expected!, _dir)).Single().Hash);
    }

    // serves-spec: SPEC-003#I40 - T-380: the concat demuxer placed the next clip by the header's length, so a piped recording put it
    // more than an hour later.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("killed-mpeg4")]
    [InlineData("piped")]
    public async Task Join_AnAviNeverFinished_ThenAFinishedOne_IsAsLongAsBoth(string shape)
    {
        RequireBinaries();
        var first = await MakeAsync(shape);
        var second = await MakeAsync("finished-mpeg4");
        var probe = Probe();
        var output = Path.Combine(_dir, "joined.avi");

        var result = await new JoinEngine(new FfmpegRunner(Locator()), probe).JoinAsync(new JoinRequest(new[] { first, second }, output));

        result.Success.Should().BeTrue(result.FullStdErr ?? string.Join("; ", result.Refusal?.Mismatches.Select(m => m.ToString()) ?? Array.Empty<string>()));
        var joined = (await probe.ProbeAsync(output)).Should().BeOfType<ProbeResult.ProbeSucceeded>().Which.Info;
        joined.Duration.Should().BeCloseTo(S(24), TimeSpan.FromMilliseconds(200));
        (await LosslessBoundary.CountFramesAsync(output)).Should().Be(720);
    }

    private async Task ShouldStartOnAsync(IReadOnlyList<LosslessBoundary.Frame> sourceFrames, string part, int frame)
    {
        var frames = await LosslessBoundary.FramesAsync(part, _dir);
        _output.WriteLine($"{Path.GetFileName(part)}: {frames.Count} frames, first = {LosslessBoundary.Describe(sourceFrames, frames[0].Hash)}");
        frames[0].Hash.Should().Be(sourceFrames[frame].Hash, $"{Path.GetFileName(part)} starts on source frame {frame}");
    }

    /// <summary>
    /// The shapes: <c>finished-*</c> is a closed AVI; <c>killed-*</c> is that file as a killed writer leaves it (no <c>idx1</c>, the
    /// <c>RIFF</c> and <c>movi</c> sizes all ones, every length in the header zero); <c>piped</c> is ffmpeg's own output to a pipe.
    /// </summary>
    private async Task<string> MakeAsync(string shape)
    {
        var path = Path.Combine(_dir, shape + ".avi");
        var codec = shape.EndsWith("h264", StringComparison.Ordinal)
            ? new[] { "-c:v", "libx264", "-bf", "0", "-keyint_min", "60", "-sc_threshold", "0" }
            : new[] { "-c:v", "mpeg4", "-bf", "0", "-b:v", "1M" };
        var args = FfmpegArgs.ForFfmpeg()
            .Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=size=320x240:rate=30:duration=12")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:duration=12")
            .Raw(codec)
            .Raw("-g", "60", "-pix_fmt", "yuv420p", "-c:a", "libmp3lame", "-shortest");

        if (shape == "piped")
        {
            await RunToStdoutAsync(args.Raw("-f", "avi", "pipe:1"), path);
            return path;
        }

        var run = await new FfmpegRunner(Locator()).RunAsync(args.Output(path));
        run.ExitCode.Should().Be(0, run.StdErrText);
        if (shape.StartsWith("killed", StringComparison.Ordinal))
        {
            await File.WriteAllBytesAsync(path, NeverClosed(await File.ReadAllBytesAsync(path)));
        }

        return path;
    }

    private static byte[] NeverClosed(byte[] avi)
    {
        var at = 12;
        var movi = 0;
        while (Encoding.ASCII.GetString(avi, at, 4) != "idx1")
        {
            if (Encoding.ASCII.GetString(avi, at, 4) == "LIST" && Encoding.ASCII.GetString(avi, at + 8, 4) == "movi")
            {
                movi = at;
            }

            var size = BitConverter.ToInt32(avi, at + 4);
            at += 8 + size + (size & 1);
        }

        var bytes = avi[..at];
        var unfilled = BitConverter.GetBytes(uint.MaxValue);
        unfilled.CopyTo(bytes, 4);
        unfilled.CopyTo(bytes, movi + 4);
        for (var i = 12; i < movi; i++)
        {
            var id = Encoding.ASCII.GetString(bytes, i, 4);
            if (id == "avih")
            {
                Array.Clear(bytes, i + 8 + 16, 4); // dwTotalFrames
            }
            else if (id == "strh")
            {
                Array.Clear(bytes, i + 8 + 32, 4); // dwLength
            }
        }

        return bytes;
    }

    private static async Task RunToStdoutAsync(FfmpegArgs args, string path)
    {
        var psi = new ProcessStartInfo
        {
            FileName = FfmpegTestBinaries.FfmpegRequired,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args.ToList())
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi)!;
        var errors = process.StandardError.ReadToEndAsync();
        await using (var file = File.Create(path))
        {
            await process.StandardOutput.BaseStream.CopyToAsync(file);
        }

        await process.WaitForExitAsync();
        process.ExitCode.Should().Be(0, (await errors).ToString(CultureInfo.InvariantCulture));
    }

    private void RequireBinaries()
    {
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    private static FfmpegBinaryLocator Locator() => new(
        ffmpegOverride: FfmpegTestBinaries.Ffmpeg, ffprobeOverride: FfmpegTestBinaries.Ffprobe);

    private static MediaProbe Probe() => new(new FfprobeRunner(Locator()));

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);
}
