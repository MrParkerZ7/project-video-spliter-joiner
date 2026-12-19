using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-321 (SPEC-004 I52, SPEC-001 I76) — an MPEG program stream gives some keyframe packets no presentation time. A keyframe
/// is listed at the time its picture is shown all the same, and both lossless routes start the next part on that picture.
/// The oracle is the decoder's: pictures are counted and typed by decoding, and compared by their own bytes.
/// </summary>
public sealed class ProgramStreamKeyframeIntegrationTests : IDisposable
{
    private const double Fps = 30;

    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-ps-" + Guid.NewGuid().ToString("N"));

    public ProgramStreamKeyframeIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // best-effort
        }
    }

    public static TheoryData<string, string, string[]> Sources => new()
    {
        // Small pictures: several share a pack, so most keyframe packets carry no presentation time.
        { "small.mpg", "160x120", new[] { "-c:v", "mpeg2video", "-bf", "2" } },
        { "small.vob", "160x120", new[] { "-c:v", "mpeg2video", "-bf", "2" } },
        { "mpeg1.mpg", "160x120", new[] { "-c:v", "mpeg1video", "-bf", "2" } },
        // Some keyframe packets carry a time and some do not.
        { "mixed.mpg", "320x240", new[] { "-c:v", "mpeg2video", "-bf", "2", "-b:v", "2M" } },
        { "closed.mpg", "160x120", new[] { "-c:v", "mpeg2video", "-bf", "2", "-flags", "+cgop", "-sc_threshold", "1000000000" } },
        { "no-b.mpg", "160x120", new[] { "-c:v", "mpeg2video", "-bf", "0" } },
    };

    [Trait("serves-spec", "SPEC-004")]
    [SkippableTheory]
    [MemberData(nameof(Sources))]
    public async Task EveryKeyframeIsListedAtTheTimeItsPictureIsShown(string name, string size, string[] video)
    {
        SkipWithoutFfmpeg();
        var source = Generate(name, size, video);

        var listed = await MakeProbe().GetKeyframesAsync(source);

        var first = listed[0].TotalSeconds;
        var expected = KeyframePictures(source).Select(i => first + (i / Fps)).ToList();
        _output.WriteLine("listed   " + string.Join(" ", listed.Select(k => k.TotalSeconds.ToString("0.######", CultureInfo.InvariantCulture))));
        _output.WriteLine("expected " + string.Join(" ", expected.Select(k => k.ToString("0.######", CultureInfo.InvariantCulture))));
        listed.Should().HaveSameCount(expected);
        for (var i = 0; i < expected.Count; i++)
        {
            listed[i].TotalSeconds.Should().BeApproximately(expected[i], 0.002, $"keyframe {i} is shown then");
        }

        // The preview's two other questions are answered on the same clock.
        var probe = MakeProbe();
        (await probe.GetSecondKeyframeAsync(source)).Should().Be(listed[1], "the first interval ends where the list says");
        var points = await probe.GetKeyframeSeekPointsAsync(source);
        points!.Select(point => point.Presentation).Should().Equal(listed, "every keyframe now gives both of its times");
    }

    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(new byte[] { 0, 0, 1, 0xBA, 0x44 }, true)]
    [InlineData(new byte[] { 0, 0, 1, 0xB3, 0x44 }, false)]   // a bare video stream
    [InlineData(new byte[] { 0x47, 0x40, 0x00, 0x10 }, false)] // a transport stream
    [InlineData(new byte[] { 0, 0, 1 }, false)]
    [InlineData(new byte[0], false)]
    public void OnlyAFileThatStartsWithAPackHeaderIsGivenTimes(byte[] head, bool programStream)
    {
        var path = Path.Combine(_dir, "head.bin");
        File.WriteAllBytes(path, head);

        ProgramStream.Is(path).Should().Be(programStream);

        var args = SplitArgsBuilder.SegmentMuxer(path, new[] { TimeSpan.FromSeconds(1) }, "part%03d.mpg", TimeSpan.Zero).ToList().ToList();
        args.Contains("+genpts").Should().Be(programStream);
        if (programStream)
        {
            args.IndexOf("+genpts").Should().BeLessThan(args.IndexOf("-i"), "it is an option of the input");
        }
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void AFileThatCannotBeReadIsNoProgramStream()
    {
        ProgramStream.Is(Path.Combine(_dir, "missing.mpg")).Should().BeFalse();
        ProgramStream.Is(_dir).Should().BeFalse();
        ProgramStream.Is(string.Empty).Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-001")]
    [SkippableTheory]
    [MemberData(nameof(Sources))]
    public async Task ACutAtEachListedKeyframeStartsOnThatKeyframesPicture(string name, string size, string[] video)
    {
        SkipWithoutFfmpeg();
        var source = Generate(name, size, video);
        var listed = await MakeProbe().GetKeyframesAsync(source);
        var pictures = FrameHashes(source);
        var keyframes = KeyframePictures(source);
        listed.Should().HaveSameCount(keyframes);

        for (var k = 1; k < keyframes.Count; k++)
        {
            var locator = MakeLocator();
            var engine = new SplitEngine(new FfmpegRunner(locator), MakeProbe());

            var whole = await engine.SplitAsync(new SplitRequest(source, new[] { listed[k] }, Path.Combine(_dir, $"all{k}")));
            var alone = await engine.SplitAsync(new SplitRequest(
                source, new[] { listed[k] }, Path.Combine(_dir, $"one{k}"), SelectedSegmentIndices: new[] { 2 }));

            whole.Segments.Should().HaveCount(2);
            var head = FrameHashes(whole.Segments[0].Path);
            FrameHashes(whole.Segments[1].Path)[0].Should().Be(pictures[keyframes[k]], $"the second part of a split at keyframe {k}");
            FrameHashes(alone.Segments.Single().Path)[0].Should().Be(pictures[keyframes[k]], $"the second part alone, keyframe {k}");
            head.Should().NotContain(pictures[keyframes[k]], "the first part ends before the cut's picture");

            var first = await engine.SplitAsync(new SplitRequest(
                source, new[] { listed[k] }, Path.Combine(_dir, $"first{k}"), SelectedSegmentIndices: new[] { 1 }));
            FrameHashes(first.Segments.Single().Path).Take(keyframes[k]).Should().Equal(
                pictures.Take(keyframes[k]), "a part exported alone loses no picture before the cut (SPEC-001 I66 lets it keep a few after)");
        }
    }

    private static FfmpegBinaryLocator MakeLocator() => new(
        ffmpegOverride: FfmpegTestBinaries.Ffmpeg,
        ffprobeOverride: FfmpegTestBinaries.Ffprobe);

    private static MediaProbe MakeProbe() => new(new FfprobeRunner(MakeLocator()));

    private void SkipWithoutFfmpeg()
    {
        FfmpegTestBinaries.SkipIfMissing(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        FfmpegTestBinaries.SkipIfMissing(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    private string Generate(string name, string size, string[] video)
    {
        var path = Path.Combine(_dir, name);
        var args = new List<string>
        {
            "-v", "error", "-y",
            "-f", "lavfi", "-i", $"testsrc=duration=4:size={size}:rate=30",
            "-f", "lavfi", "-i", "sine=duration=4",
            "-g", "30",
        };
        args.AddRange(video);
        args.AddRange(new[] { "-c:a", "mp2", path });
        Run(FfmpegTestBinaries.FfmpegRequired, args.ToArray());
        return path;
    }

    /// <summary>One MD5 per decoded picture, in shown order.</summary>
    private static List<string> FrameHashes(string path) =>
        Run(FfmpegTestBinaries.FfmpegRequired, "-v", "error", "-i", path, "-map", "0:v:0", "-fps_mode", "passthrough", "-f", "framemd5", "-")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => !line.StartsWith('#'))
            .Select(line => line.Split(',')[^1].Trim())
            .ToList();

    /// <summary>The indexes, in shown order, of the pictures the decoder calls keyframes.</summary>
    private static List<int> KeyframePictures(string path) =>
        Run(FfmpegTestBinaries.FfprobeRequired, "-v", "error", "-select_streams", "v:0", "-show_entries", "frame=key_frame", "-of", "csv=p=0", path)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Split(',')[0].Trim())
            .Where(flag => flag is "0" or "1")
            .Select((flag, index) => (flag, index))
            .Where(frame => frame.flag == "1")
            .Select(frame => frame.index)
            .ToList();

    private static string Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{Path.GetFileName(exe)} failed ({process.ExitCode}): {error.Result}");
        }

        return output;
    }
}
