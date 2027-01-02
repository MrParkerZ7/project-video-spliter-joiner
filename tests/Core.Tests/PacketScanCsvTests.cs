using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-212 (SPEC-004 I12, SPEC-017) — the whole-file packet scan reads ffprobe's CSV a line at a time, and skips the stream
/// probing only on a file that begins with an <c>ftyp</c> box. The oracle is the JSON query with the probing, which the
/// scan ran before.
/// </summary>
public sealed class PacketScanCsvTests : IDisposable
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(60);

    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-csv-" + Guid.NewGuid().ToString("N"));

    public PacketScanCsvTests(ITestOutputHelper output)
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

    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("packet,0.000000,-0.066667,K__", "0.000000", "-0.066667", "K__")]
    [InlineData("packet,N/A,0.033333,___", null, "0.033333", "___")]
    [InlineData("packet,N/A,N/A,K__", null, null, "K__")]
    [InlineData("packet,-0.500000,N/A,KD_", "-0.500000", null, "KD_")]
    // A transport stream's packet states its side data after the flags.
    [InlineData("packet,1.466667,1.400000,K__,MPEGTS Stream ID,224", "1.466667", "1.400000", "K__")]
    public void APacketLine_GivesItsTimesAndFlags(string line, string? pts, string? dts, string flags)
    {
        var packet = FfprobePacketCsv.Parse(line)!;

        packet.PtsTime.Should().Be(pts);
        packet.DtsTime.Should().Be(dts);
        packet.Flags.Should().Be(flags);
    }

    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData("")]
    [InlineData("packet")]
    [InlineData("side_data,MPEGTS Stream ID,224")]
    [InlineData("{\"packets\":[]}")]
    public void AnyOtherLine_IsNoPacket(string line) => FfprobePacketCsv.Parse(line).Should().BeNull();

    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    // By its bytes, not by its name.
    [InlineData("clip.ts", "\0\0\0\u0018ftypisom", true)]
    [InlineData("clip.mp4", "\u001aE\u00df\u00a3 a Matroska file", false)]
    [InlineData("clip.mov", "FLV\u0001 not a box", false)]
    [InlineData("short.mp4", "\0\0\0", false)]
    public async Task TheWholeFileScan_AsksForCsv_AndSkipsTheStreamProbingOnlyOnAnFtypFile(string name, string head, bool skips)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, head.Select(c => (byte)c).ToArray());
        var runner = new LinesRunner("packet,0.000000,0.000000,K__", "packet,2.000000,2.000000,K__");

        var keyframes = await new MediaProbe(runner).ScanKeyframesFromPacketsForTestAsync(path);

        keyframes.Should().Equal(TimeSpan.Zero, TimeSpan.FromSeconds(2));
        var args = runner.Args.Single();
        args[args.IndexOf("-print_format") + 1].Should().Be("csv");
        args.Contains(StreamInfoSkip.Flag).Should().Be(skips);
        if (skips)
        {
            args.IndexOf(StreamInfoSkip.Flag).Should().BeLessThan(args.IndexOf("-i"), "it is an option of the input");
        }
    }

    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(true, 2)]
    [InlineData(false, 1)]
    public async Task AScanThatSkippedTheProbingAndListedNothing_RunsOnceMoreWithIt(bool ftyp, int runs)
    {
        var path = Path.Combine(_dir, "nothing-listed");
        File.WriteAllBytes(path, ftyp ? Box("ftyp", Array.Empty<byte>()) : new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        var runner = new LinesRunner();

        var keyframes = await new MediaProbe(runner).ScanKeyframesFromPacketsForTestAsync(path);

        keyframes.Should().BeEmpty();
        runner.Args.Should().HaveCount(runs);
        runner.Args.Last().Should().NotContain(StreamInfoSkip.Flag);
    }

    // ffmpeg hands an MP4/MOV whose moov names its media handler mhlr/MPEG to its program-stream demuxer.
    [Trait("serves-spec", "SPEC-004")]
    [SkippableFact]
    public async Task AnFtypFileReadAsAProgramStream_StillListsItsKeyframes()
    {
        SkipWithoutFfmpeg();
        var stream = Generate("inner.mpg", new[] { "-c:v", "mpeg2video", "-bf", "2" });
        var handler = Box("hdlr", new byte[4], "mhlr"u8.ToArray(), "MPEG"u8.ToArray(), "appl"u8.ToArray(), new byte[9]);
        var path = Path.Combine(_dir, "program-stream-in.mov");
        File.WriteAllBytes(path, Box("ftyp", "qt  "u8.ToArray(), new byte[4], "qt  "u8.ToArray())
            .Concat(Box("moov", Box("trak", Box("mdia", handler))))
            .Concat(Box("mdat", File.ReadAllBytes(stream)))
            .ToArray());
        var recorder = new LineRecorder(Runner());

        var keyframes = await new MediaProbe(recorder).ScanKeyframesFromPacketsForTestAsync(path);

        recorder.Runs.Should().HaveCount(2, "the run that skipped the probing listed nothing");
        recorder.Runs[0].Should().Contain(StreamInfoSkip.Flag);
        recorder.Runs[1].Should().NotContain(StreamInfoSkip.Flag);
        keyframes.Should().HaveCountGreaterThan(1);
        ListOf(recorder.Lines).Should().NotBeEmpty().And.Equal(await JsonListAsync(recorder.Runs[1]));
    }

    [Trait("serves-spec", "SPEC-017")]
    [Fact]
    public async Task ARunnerThatOnlyGivesTheWholeOutput_StillHandsItOverByLines()
    {
        // LinesRunner has only RunJsonAsync, so the interface's own method is what runs.
        IFfprobeRunner runner = new LinesRunner("first\r", "second", string.Empty, "fourth\n");
        var lines = new List<string>();

        await runner.RunLinesAsync(FfmpegArgs.ForFfprobe(), lines.Add);

        lines.Should().Equal("first", "second", string.Empty, "fourth");
    }

    public static TheoryData<string, string[]> Files => new()
    {
        { "b-frames.mp4", new[] { "-c:v", "libx264", "-bf", "2" } },
        { "b-frames.mov", new[] { "-c:v", "libx264", "-bf", "2" } },
        { "fragmented.mp4", new[] { "-c:v", "libx264", "-bf", "2", "-movflags", "frag_keyframe+empty_moov" } },
        { "b-frames.mkv", new[] { "-c:v", "libx264", "-bf", "2" } },
        { "b-frames.ts", new[] { "-c:v", "libx264", "-bf", "2" } },
        { "b-frames.flv", new[] { "-c:v", "libx264", "-bf", "2", "-c:a", "aac" } },
        { "b-frames.avi", new[] { "-c:v", "libx264", "-bf", "2" } }, // packets with no presentation time
        { "program.mpg", new[] { "-c:v", "mpeg2video", "-bf", "2" } },
        { "program-named.mp4", new[] { "-c:v", "mpeg2video", "-bf", "2", "-f", "vob" } },
    };

    [Trait("serves-spec", "SPEC-004")]
    [SkippableTheory]
    [MemberData(nameof(Files))]
    public async Task TheCsvList_IsTheListTheJsonQueryGave(string name, string[] video)
    {
        SkipWithoutFfmpeg();
        var source = Generate(name, video);
        var recorder = new LineRecorder(Runner());

        var keyframes = await new MediaProbe(recorder).ScanKeyframesFromPacketsForTestAsync(source);

        var read = ListOf(recorder.Lines);
        var expected = await JsonListAsync(recorder.Runs.Single());

        _output.WriteLine($"{name}: {read.Count} packets, {keyframes.Count} keyframes");
        expected.Should().NotBeEmpty();
        keyframes.Should().HaveCountGreaterThan(1);
        read.Should().Equal(expected);
    }

    private static List<(string?, string?, string?)> ListOf(IEnumerable<string> lines) =>
        lines.Select(FfprobePacketCsv.Parse).Where(p => p is not null).Select(p => (p!.PtsTime, p.DtsTime, p.Flags)).ToList();

    /// <summary>The list of the query the scan ran before: the same arguments, as JSON and with the stream probing.</summary>
    private static async Task<List<(string?, string?, string?)>> JsonListAsync(IReadOnlyList<string> scan)
    {
        var asked = scan.Where(a => a != StreamInfoSkip.Flag).ToList();
        asked[asked.IndexOf("-print_format") + 1] = "json";
        var args = FfmpegArgs.ForFfprobe().Raw(asked.Skip(asked.IndexOf("-select_streams")).ToArray());
        using var document = JsonDocument.Parse(await Runner().RunJsonAsync(args));
        return document.RootElement.GetProperty("packets").EnumerateArray()
            .Select(p => (Text(p, "pts_time"), Text(p, "dts_time"), Text(p, "flags"))).ToList();

        static string? Text(JsonElement packet, string field) => packet.TryGetProperty(field, out var value) ? value.GetString() : null;
    }

    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task ARunThatExitsNonZero_ThrowsAsTheWholeOutputRunDoes()
    {
        SkipWithoutFfmpeg();
        var args = FfmpegArgs.ForFfprobe().Raw("-show_packets", "-print_format", "csv").Input(Path.Combine(_dir, "no-such.mp4"));

        var run = () => Runner().RunLinesAsync(args, _ => { });

        await run.Should().ThrowAsync<FfprobeException>();
    }

    // Every field of every packet: far more than the pipe holds, so ffprobe is still writing when the reader stops.
    private FfmpegArgs LargeOutput() =>
        FfmpegArgs.ForFfprobe().Raw("-show_packets", "-print_format", "csv")
            .Input(Generate("large.mp4", new[] { "-c:v", "libx264", "-t", "20" }, seconds: 20));

    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task ACallbackThatThrows_EndsTheRunWithItsException()
    {
        SkipWithoutFfmpeg();
        var args = LargeOutput();

        var run = () => Runner().RunLinesAsync(args, _ => throw new InvalidOperationException("the reader's own")).WaitAsync(Deadline);

        (await run.Should().ThrowAsync<InvalidOperationException>()).WithMessage("the reader's own");
    }

    [Trait("serves-spec", "SPEC-017")]
    [SkippableFact]
    public async Task ACancelWhileLinesAreRead_ThrowsAsCancelled_AndNoLineFollows()
    {
        SkipWithoutFfmpeg();
        var args = LargeOutput();
        using var cts = new CancellationTokenSource();
        var lines = 0;

        var run = () => Runner().RunLinesAsync(
            args,
            _ =>
            {
                if (Interlocked.Increment(ref lines) == 1)
                {
                    cts.Cancel();
                }
            },
            cts.Token).WaitAsync(Deadline);

        await run.Should().ThrowAsync<OperationCanceledException>();
        var atTheCancel = Volatile.Read(ref lines);
        await Task.Delay(200);
        Volatile.Read(ref lines).Should().Be(atTheCancel);
    }

    private static byte[] Box(string type, params byte[][] content)
    {
        var size = 8 + content.Sum(c => c.Length);
        var head = new[] { (byte)(size >> 24), (byte)(size >> 16), (byte)(size >> 8), (byte)size };
        return head.Concat(type.Select(c => (byte)c)).Concat(content.SelectMany(c => c)).ToArray();
    }

    private static FfprobeRunner Runner() => new(new FfmpegBinaryLocator(
        ffmpegOverride: FfmpegTestBinaries.Ffmpeg, ffprobeOverride: FfmpegTestBinaries.Ffprobe));

    private void SkipWithoutFfmpeg()
    {
        FfmpegTestBinaries.SkipIfMissing(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        FfmpegTestBinaries.SkipIfMissing(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    private string Generate(string name, string[] video, int seconds = 4)
    {
        var path = Path.Combine(_dir, name);
        var psi = new ProcessStartInfo
        {
            FileName = FfmpegTestBinaries.FfmpegRequired,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        var args = new List<string>
        {
            "-v", "error", "-y",
            "-f", "lavfi", "-i", $"testsrc=duration={seconds}:size=320x240:rate=30",
            "-f", "lavfi", "-i", $"sine=duration={seconds}",
            "-g", "30", "-c:a", "mp2", "-shortest",
        };
        args.AddRange(video);
        args.Add(path);
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var process = Process.Start(psi)!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode == 0 ? path : throw new InvalidOperationException($"ffmpeg failed ({process.ExitCode}): {error}");
    }

    /// <summary>Answers a scan with the lines it was given, and keeps what it was asked.</summary>
    private sealed class LinesRunner(params string[] lines) : IFfprobeRunner
    {
        public List<List<string>> Args { get; } = new();

        public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
        {
            Args.Add(args.ToList().ToList());
            return Task.FromResult(string.Join('\n', lines));
        }
    }

    /// <summary>The real runner, keeping each scan's arguments and every line it handed over.</summary>
    private sealed class LineRecorder(IFfprobeRunner inner) : IFfprobeRunner
    {
        public List<string> Lines { get; } = new();

        public List<List<string>> Runs { get; } = new();

        public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default) => inner.RunJsonAsync(args, ct);

        public Task RunLinesAsync(FfmpegArgs args, Action<string> onLine, CancellationToken ct = default)
        {
            Runs.Add(args.ToList().ToList());
            return inner.RunLinesAsync(
                args,
                line =>
                {
                    Lines.Add(line);
                    onLine(line);
                },
                ct);
        }
    }
}
