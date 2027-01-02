using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using VideoSplitJoiner.Core.Thumbnails;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-358 (SPEC-005 I39) - which command a grab runs for MPEG video, told from the file's first bytes. Against a fake runner and a fake
/// start-time source (no ffmpeg): a program stream's hover seeks early, an elementary stream is read from its start, a program stream
/// under ffmpeg's seek offset too, and a file that is neither keeps today's command. The real-media half is
/// <see cref="ThumbnailMpegStreamIntegrationTests"/>.
/// </summary>
public sealed class ThumbnailMpegStreamTests : IDisposable
{
    private const double Start = 0.522422;

    private static readonly byte[] PackHeader = { 0x00, 0x00, 0x01, 0xBA, 0x44, 0x00 };
    private static readonly byte[] SequenceHeader = { 0x00, 0x00, 0x01, 0xB3, 0x14, 0x00 };
    private static readonly byte[] Other = { 0x47, 0x40, 0x00, 0x10, 0x00, 0x00 };

    private readonly string _cacheRoot = Path.Combine(Path.GetTempPath(), "vsj-t358u-" + Guid.NewGuid().ToString("N"));
    private readonly string _inputDir = Path.Combine(Path.GetTempPath(), "vsj-t358in-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        foreach (var dir in new[] { _cacheRoot, _inputDir })
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best-effort */ }
        }
    }

    private string MakeInput(string name, byte[] head)
    {
        Directory.CreateDirectory(_inputDir);
        var input = Path.Combine(_inputDir, name);
        File.WriteAllBytes(input, head);
        return input;
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    /// <summary>Records every command; writes a picture where the command says, except on the calls named in <paramref name="failing"/>.</summary>
    private sealed class RecordingRunner(params int[] failing) : IFfmpegRunner
    {
        public List<List<string>> Commands { get; } = new();

        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            var tokens = args.ToList().ToList();
            Commands.Add(tokens);
            if (failing.Contains(Commands.Count))
            {
                return Task.FromResult(new FfmpegResult(1, new List<string>().AsReadOnly()));
            }

            Directory.CreateDirectory(Path.GetDirectoryName(tokens[^1])!);
            File.WriteAllText(tokens[^1], "jpg-bytes");
            return Task.FromResult(new FfmpegResult(0, new List<string>().AsReadOnly()));
        }
    }

    private FfmpegThumbnailService NewService(IFfmpegRunner runner, double? start = Start) => new(
        runner, _cacheRoot, TimeSpan.FromSeconds(1), 128, (_, _) => Task.FromResult(start is { } s ? S(s) : (TimeSpan?)null));

    /// <summary>The command without the root tokens and the output path: from <c>-copyts</c>, else from the first <c>-ss</c> or <c>-i</c>.</summary>
    private static List<string> FromSeek(List<string> tokens)
    {
        var first = tokens.FindIndex(t => t is "-copyts" or "-ss" or "-i");
        return tokens.Skip(first).SkipLast(1).ToList();
    }

    // serves-spec: SPEC-005#I39 - the content decides, not the name: a program stream's hover seeks early and trims by absolute time.
    [Trait("serves-spec", "SPEC-005")]
    [Theory]
    [InlineData("clip.mpg")]
    [InlineData("clip.vob")]
    [InlineData("clip.mpeg")]
    [InlineData("clip.dat")]
    public async Task AProgramStreamHover_SeeksEarlyAndTrimsByAbsoluteTime(string name)
    {
        var input = MakeInput(name, PackHeader);
        var runner = new RecordingRunner();

        (await NewService(runner).GetThumbnailAsync(input, S(5), 160, CancellationToken.None)).Should().NotBeNull();

        FromSeek(runner.Commands.Should().ContainSingle().Which).Should().Equal(
            "-copyts", "-ss", "2", "-i", input, "-ss", "5.522422", "-frames:v", "1", "-update", "1", "-vf", "scale=160:-1", "-y");
    }

    // serves-spec: SPEC-005#I39 - with no start to trim by, today's command.
    [Trait("serves-spec", "SPEC-005")]
    [Fact]
    public async Task AProgramStreamHover_WithNoKnownStart_KeepsTheInputSeek()
    {
        var input = MakeInput("clip.mpg", PackHeader);
        var runner = new RecordingRunner();

        await NewService(runner, start: null).GetThumbnailAsync(input, S(5), 160, CancellationToken.None);

        FromSeek(runner.Commands.Should().ContainSingle().Which).Should().Equal(
            "-ss", "5", "-i", input, "-frames:v", "1", "-update", "1", "-vf", "scale=160:-1", "-y");
    }

    // serves-spec: SPEC-005#I39 - an early-seek run that yields nothing is run once more with today's command (I34's rule).
    [Trait("serves-spec", "SPEC-005")]
    [Fact]
    public async Task AProgramStreamEarlySeekThatFails_IsRunAgainWithTheInputSeek()
    {
        var input = MakeInput("clip.mpg", PackHeader);
        var runner = new RecordingRunner(failing: 1);

        (await NewService(runner).GetThumbnailAsync(input, S(5), 160, CancellationToken.None)).Should().NotBeNull();

        runner.Commands.Should().HaveCount(2);
        FromSeek(runner.Commands[1]).Should().Equal("-ss", "5", "-i", input, "-frames:v", "1", "-update", "1", "-vf", "scale=160:-1", "-y");
    }

    // serves-spec: SPEC-005#I39 - under ffmpeg's seek offset a program stream is read from the start; from the offset on, an exact request
    // seeks early and trims as a hover does (T-361: its time is often no keyframe).
    [Trait("serves-spec", "SPEC-005")]
    [Fact]
    public async Task AProgramStreamExactRequest_IsReadFromTheStartOnlyUnderTheOffset()
    {
        var input = MakeInput("clip.vob", PackHeader);
        var runner = new RecordingRunner();
        var service = NewService(runner);

        await service.GetExactThumbnailAsync(input, S(0.05), 160, CancellationToken.None);
        await service.GetExactThumbnailAsync(input, SplitArgsBuilder.FfmpegSeekOffset, 160, CancellationToken.None);

        FromSeek(runner.Commands[0]).Should().Equal("-i", input, "-ss", "0.05", "-frames:v", "1", "-update", "1", "-vf", "scale=160:-1", "-y");
        runner.Commands[1].Should().ContainInConsecutiveOrder("-copyts", "-ss", "0", "-i", input, "-ss", "0.652856");
    }

    // serves-spec: SPEC-005#I39 - an elementary stream has no timestamps: every request is read from the start, with no seek at zero.
    [Trait("serves-spec", "SPEC-005")]
    [Theory]
    [InlineData("clip.m2v")]
    [InlineData("clip.m1v")]
    [InlineData("clip.mpg")]
    public async Task AnElementaryStream_IsAlwaysReadFromTheStart(string name)
    {
        var input = MakeInput(name, SequenceHeader);
        var runner = new RecordingRunner();
        var service = NewService(runner);

        await service.GetThumbnailAsync(input, S(90.4), 160, CancellationToken.None);
        await service.GetThumbnailAsync(input, TimeSpan.Zero, 160, CancellationToken.None);
        await service.GetExactThumbnailAsync(input, S(7.25), 160, CancellationToken.None);

        runner.Commands.Should().HaveCount(3);
        FromSeek(runner.Commands[0]).Should().Equal("-i", input, "-ss", "90", "-frames:v", "1", "-update", "1", "-vf", "scale=160:-1", "-y");
        FromSeek(runner.Commands[1]).Should().Equal("-i", input, "-frames:v", "1", "-update", "1", "-vf", "scale=160:-1", "-y");
        FromSeek(runner.Commands[2]).Should().Equal("-i", input, "-ss", "7.25", "-frames:v", "1", "-update", "1", "-vf", "scale=160:-1", "-y");
    }

    // serves-spec: SPEC-005#I39 - a file named like MPEG video that does not start like it keeps today's command.
    [Trait("serves-spec", "SPEC-005")]
    [Theory]
    [InlineData("clip.mpg")]
    [InlineData("clip.vob")]
    [InlineData("clip.m2v")]
    public async Task AFileThatIsNeither_KeepsTheInputSeek(string name)
    {
        var input = MakeInput(name, Other);
        var runner = new RecordingRunner();

        await NewService(runner).GetThumbnailAsync(input, S(5), 160, CancellationToken.None);

        FromSeek(runner.Commands.Should().ContainSingle().Which).Should().Equal(
            "-ss", "5", "-i", input, "-frames:v", "1", "-update", "1", "-vf", "scale=160:-1", "-y");
    }

    // serves-spec: SPEC-005#I39 - the sniff: the four bytes, and nothing for a file that is shorter, missing or a folder.
    [Trait("serves-spec", "SPEC-005")]
    [Fact]
    public void TheElementaryStreamSniff_ReadsTheSequenceHeader()
    {
        MpegVideoStream.Is(MakeInput("a.m2v", SequenceHeader)).Should().BeTrue();
        MpegVideoStream.Is(MakeInput("b.mpg", PackHeader)).Should().BeFalse();
        MpegVideoStream.Is(MakeInput("c.m2v", new byte[] { 0x00, 0x00, 0x01 })).Should().BeFalse();
        MpegVideoStream.Is(Path.Combine(_inputDir, "missing.m2v")).Should().BeFalse();
        MpegVideoStream.Is(_inputDir).Should().BeFalse();
        MpegVideoStream.Is(string.Empty).Should().BeFalse();
        ProgramStream.Is(MakeInput("d.mpg", PackHeader)).Should().BeTrue();
    }
}
