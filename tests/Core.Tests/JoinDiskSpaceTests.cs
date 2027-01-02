using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Io;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-209 (SPEC-003 I60): a join refuses before it writes when the output's drive knowably cannot hold the clips, and a run that fills
/// the drive is said to be short of space. Binary-free: ffmpeg, ffprobe and the free-space question are fakes.
/// </summary>
[Trait("serves-spec", "SPEC-003")]
public sealed class JoinDiskSpaceTests : IDisposable
{
    private const long Margin = 16L * 1024 * 1024;

    private static readonly MediaInfo Clip5s = new(
        TimeSpan.FromSeconds(5),
        "mp4",
        new[] { new StreamInfo(0, "h264", "video", 1920, 1080, "yuv420p", null, null, "1/30") },
        new[] { new StreamInfo(1, "aac", "audio", null, null, null, 48000, 2, "1/48000") });

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-joinspace-" + Guid.NewGuid().ToString("N"));

    public JoinDiskSpaceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private string P(string name) => Path.Combine(_dir, name);

    private string Clip(string name, int bytes)
    {
        var path = P(name);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    private JoinEngine Engine(IFfmpegRunner runner, IDiskSpaceProbe disk) =>
        new(runner, new FixedInfoProbe(Clip5s, Array.Empty<TimeSpan>()), new ErrorLogWriter(P("logs")), disk);

    [Fact]
    public async Task ADriveShortOfTheClipsAndTheMargin_RefusesBeforeFfmpeg_AndWritesNothing()
    {
        var runner = new WritingRunner();
        var clips = new[] { Clip("a.mp4", 3000), Clip("b.mp4", 5000) };
        var output = P(Path.Combine("out", "joined.mp4"));

        var result = await Engine(runner, new FakeDiskSpaceProbe(8000 + Margin - 1)).JoinAsync(new JoinRequest(clips, output));

        result.Success.Should().BeFalse();
        result.OutputPath.Should().BeNull();
        var refusal = result.Refusal!.Mismatches.Should().ContainSingle().Which;
        refusal.Field.Should().Be("disk_space");
        refusal.Detail.Should().Be(
            $"Not enough space on '{Path.GetPathRoot(output)}' for the joined file: it needs about 17 MB, and 16 MB is free.");
        runner.Runs.Should().Be(0, "the refusal comes before any ffmpeg run");
        Directory.Exists(P("out")).Should().BeFalse("nothing is written, not even the output's folder");
        result.LogFilePath.Should().BeNull();
    }

    [Fact]
    public async Task ADriveWithExactlyTheClipsAndTheMargin_Joins()
    {
        var runner = new WritingRunner();
        var clips = new[] { Clip("a.mp4", 3000), Clip("b.mp4", 5000) };

        var result = await Engine(runner, new FakeDiskSpaceProbe(8000 + Margin)).JoinAsync(new JoinRequest(clips, P("joined.mp4")));

        result.Success.Should().BeTrue();
        runner.Runs.Should().Be(1);
        File.Exists(P("joined.mp4")).Should().BeTrue();
    }

    [Theory]
    [InlineData(5000, false)]
    [InlineData(10000, true)]
    public async Task AClipListedTwice_IsCountedTwice(int clipBytesFree, bool joined)
    {
        var a = Clip("a.mp4", 5000);

        var result = await Engine(new WritingRunner(), new FakeDiskSpaceProbe(clipBytesFree + Margin))
            .JoinAsync(new JoinRequest(new[] { a, a }, P("joined.mp4")));

        result.Success.Should().Be(joined);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADriveThatCannotBeMeasured_BlocksNothing(bool throws)
    {
        var runner = new WritingRunner();
        var clips = new[] { Clip("a.mp4", 3000), Clip("b.mp4", 5000) };
        var disk = new AskedDisk(() => throws ? throw new IOException("no such drive") : null);

        var result = await Engine(runner, disk).JoinAsync(new JoinRequest(clips, P("joined.mp4")));

        result.Success.Should().BeTrue();
        runner.Runs.Should().Be(1);
    }

    [Fact]
    public async Task AClipWhoseSizeCannotBeRead_BlocksNothing()
    {
        var runner = new WritingRunner();

        var result = await Engine(runner, new FakeDiskSpaceProbe(0))
            .JoinAsync(new JoinRequest(new[] { Clip("a.mp4", 3000), P("gone.mp4") }, P("joined.mp4")));

        result.Success.Should().BeTrue();
        runner.Runs.Should().Be(1);
    }

    [Fact]
    public async Task TheOutputsDriveIsTheOneAsked()
    {
        var disk = new AskedDisk(() => long.MaxValue);
        var output = P("joined.mp4");

        await Engine(new WritingRunner(), disk).JoinAsync(new JoinRequest(new[] { Clip("a.mp4", 10) }, output));

        disk.Roots.Should().Equal(Path.GetPathRoot(output));
    }

    [Fact]
    public async Task AFileBeingOverwritten_GivesNoRoom_AndStaysAsItWas()
    {
        var output = Clip("joined.mp4", 100_000); // stays on the drive until the new result is whole
        var clips = new[] { Clip("a.mp4", 3000), Clip("b.mp4", 5000) };

        var result = await Engine(new WritingRunner(), new FakeDiskSpaceProbe(8000 + Margin - 1))
            .JoinAsync(new JoinRequest(clips, output, Overwrite: true));

        result.Refusal!.Mismatches.Should().ContainSingle().Which.Field.Should().Be("disk_space");
        new FileInfo(output).Length.Should().Be(100_000);
    }

    [Fact]
    public async Task AnOutputThatExists_IsSaidBeforeTheDrive()
    {
        var output = Clip("joined.mp4", 10);

        var result = await Engine(new WritingRunner(), new FakeDiskSpaceProbe(0))
            .JoinAsync(new JoinRequest(new[] { Clip("a.mp4", 10) }, output));

        result.Refusal!.Mismatches.Should().ContainSingle().Which.Field.Should().Be("output_exists");
    }

    [Theory]
    [InlineData(-28, "[mpegts @ 0000020c] start time for stream 1 is not set in estimate_timings_from_pts")]
    [InlineData(1, "[out#0/mp4 @ 000001] Error writing trailer: No space left on device")]
    public async Task ARunThatFillsTheDrive_IsRefusedAsShortOfSpace_WithItsLog(int exitCode, string tail)
    {
        var clips = new[] { Clip("a.mp4", 10), Clip("b.mp4", 10) };

        var result = await Engine(new FailingFakeRunner(exitCode, tail), new FakeDiskSpaceProbe(long.MaxValue))
            .JoinAsync(new JoinRequest(clips, P("joined.mp4")));

        result.Success.Should().BeFalse();
        var refusal = result.Refusal!.Mismatches.Should().ContainSingle().Which;
        refusal.Field.Should().Be("disk_space");
        refusal.Detail.Should().Contain($"exit {exitCode}").And.Contain(tail);
        result.FullStdErr.Should().Be(tail);
        File.Exists(result.LogFilePath!).Should().BeTrue();
        Directory.GetFiles(_dir, "joined*").Should().BeEmpty();
    }

    [Fact]
    public void AnEngineGivenNoDiskProbe_IsNotBuilt()
    {
        var build = () => Engine(new WritingRunner(), null!);

        build.Should().Throw<ArgumentNullException>().WithParameterName("diskProbe");
    }

    [Fact]
    public void TheAppsEngine_MeasuresTheRealDrive()
    {
        var engine = new JoinEngine(new WritingRunner(), new FixedInfoProbe(Clip5s, Array.Empty<TimeSpan>()));

        engine.DiskProbe.Should().BeOfType<DriveInfoDiskSpaceProbe>();
    }

    /// <summary>Writes the output (the command's last token) and succeeds, counting its runs.</summary>
    private sealed class WritingRunner : IFfmpegRunner
    {
        public int Runs { get; private set; }

        public async Task<FfmpegResult> RunAsync(
            FfmpegArgs args,
            TimeSpan? totalDuration = null,
            IProgress<double>? progress = null,
            CancellationToken ct = default)
        {
            Runs++;
            await File.WriteAllTextAsync(args.ToList()[^1], "joined", ct);
            return new FfmpegResult(0, Array.Empty<string>());
        }
    }

    private sealed class AskedDisk : IDiskSpaceProbe
    {
        private readonly Func<long?> _answer;

        public AskedDisk(Func<long?> answer) => _answer = answer;

        public List<string> Roots { get; } = new();

        public long? GetAvailableFreeBytes(string driveRoot)
        {
            Roots.Add(driveRoot);
            return _answer();
        }
    }
}
