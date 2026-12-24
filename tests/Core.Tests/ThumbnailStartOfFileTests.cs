using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Split;
using VideoSplitJoiner.Core.Thumbnails;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-338 (SPEC-005 I38) - which grabs are read from the file's start, and what they run. Against a fake runner (no ffmpeg): an FLV, AVI,
/// DivX, WMV or ASF request under ffmpeg's seek offset has no input <c>-ss</c>; from the offset on, and on every other container, the
/// input seek is kept. The real-media half is <see cref="ThumbnailStartOfFileIntegrationTests"/>.
/// </summary>
public sealed class ThumbnailStartOfFileTests : IDisposable
{
    private readonly string _cacheRoot = Path.Combine(Path.GetTempPath(), "vsj-t338u-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_cacheRoot, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>Records every command and writes a picture where the command says.</summary>
    private sealed class RecordingRunner : IFfmpegRunner
    {
        public List<List<string>> Commands { get; } = new();

        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            var tokens = args.ToList().ToList();
            Commands.Add(tokens);
            Directory.CreateDirectory(Path.GetDirectoryName(tokens[^1])!);
            File.WriteAllText(tokens[^1], "jpg-bytes");
            return Task.FromResult(new FfmpegResult(0, new List<string>().AsReadOnly()));
        }
    }

    private async Task<List<string>> ExactAsync(string input, TimeSpan time)
    {
        var runner = new RecordingRunner();
        var picture = await new FfmpegThumbnailService(runner, _cacheRoot).GetExactThumbnailAsync(input, time, 160, CancellationToken.None);
        picture.Should().NotBeNull();
        return runner.Commands.Should().ContainSingle().Which;
    }

    // serves-spec: SPEC-005#I38 - at zero there is no seek at all.
    [Trait("serves-spec", "SPEC-005")]
    [Theory]
    [InlineData("clip.flv")]
    [InlineData("clip.avi")]
    [InlineData("clip.divx")]
    [InlineData("clip.wmv")]
    [InlineData("clip.asf")]
    [InlineData("CLIP.FLV")]
    [InlineData("clip.mp4.avi")]
    public async Task AtZero_ThereIsNoSeek(string input)
    {
        var tokens = await ExactAsync(input, TimeSpan.Zero);

        tokens.Should().ContainInConsecutiveOrder("-i", input, "-frames:v", "1");
        tokens.Should().NotContain("-ss");
    }

    // serves-spec: SPEC-005#I38 - under the offset the seek is an OUTPUT seek, after -i, with the time as asked.
    [Trait("serves-spec", "SPEC-005")]
    [Theory]
    [InlineData(500_000L, "0.05")]
    [InlineData(1_304_330L, "0.130433")]
    public async Task UnderTheOffset_TheSeekFollowsTheInput(long ticks, string written)
    {
        var tokens = await ExactAsync("clip.flv", TimeSpan.FromTicks(ticks));

        tokens.Should().ContainInConsecutiveOrder("-i", "clip.flv", "-ss", written, "-frames:v", "1");
        tokens.Where(t => t == "-ss").Should().ContainSingle();
    }

    // serves-spec: SPEC-005#I38 - from the offset on, the input seek is what it was: the target is no longer before the file.
    [Trait("serves-spec", "SPEC-005")]
    [Fact]
    public async Task FromTheOffsetOn_TheSeekPrecedesTheInput()
    {
        var tokens = await ExactAsync("clip.avi", SplitArgsBuilder.FfmpegSeekOffset);

        tokens.Should().ContainInConsecutiveOrder("-ss", "0.130434", "-i", "clip.avi");
        tokens.Where(t => t == "-ss").Should().ContainSingle();
    }

    // serves-spec: SPEC-005#I2 / SPEC-005#I38 - MP4, MOV, MKV, WebM, a transport stream and a name with no extension keep the command they
    // ran before. A program stream is told from its content (I39), so a name alone, with no file behind it, keeps it too.
    [Trait("serves-spec", "SPEC-005")]
    [Theory]
    [InlineData("clip.mp4")]
    [InlineData("clip.m4v")]
    [InlineData("clip.mov")]
    [InlineData("clip.mkv")]
    [InlineData("clip.webm")]
    [InlineData("clip.ts")]
    [InlineData("clip.mpg")]
    [InlineData("clip.flv.mkv")]
    [InlineData("clip")]
    public async Task EveryOtherContainer_KeepsTheInputSeek_AtZero(string input)
    {
        var tokens = await ExactAsync(input, TimeSpan.Zero);

        tokens.Should().ContainInConsecutiveOrder("-ss", "0", "-i", input);
        tokens.Where(t => t == "-ss").Should().ContainSingle();
    }

    // serves-spec: SPEC-005#I38 - the hover floors to whole seconds: anywhere in the first second is time 0, the second second is not.
    [Trait("serves-spec", "SPEC-005")]
    [Fact]
    public async Task AHover_IsReadFromTheStartOnlyInTheFirstSecond()
    {
        var runner = new RecordingRunner();
        var service = new FfmpegThumbnailService(runner, _cacheRoot);

        await service.GetThumbnailAsync("clip.flv", TimeSpan.FromSeconds(0.9), 160, CancellationToken.None);
        await service.GetThumbnailAsync("clip.flv", TimeSpan.FromSeconds(1.2), 160, CancellationToken.None);

        runner.Commands.Should().HaveCount(2);
        runner.Commands[0].Should().NotContain("-ss");
        runner.Commands[1].Should().ContainInConsecutiveOrder("-ss", "1", "-i", "clip.flv");
    }

    // serves-spec: SPEC-005#I36 - a grab returns another picture than before, so the cache version moved.
    [Trait("serves-spec", "SPEC-005")]
    [Fact]
    public void ThePicturesOfOlderBuilds_AreInAnotherVersionFolder()
    {
        FfmpegThumbnailService.CacheVersionFolderName.Should().Be("v5");
    }
}
