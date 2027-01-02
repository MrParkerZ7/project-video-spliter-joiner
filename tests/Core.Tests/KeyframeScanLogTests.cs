using System.Globalization;
using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-367 — an MP4 or MOV whose keyframe scan did not end on its sample table leaves one line saying why
/// (<see cref="KeyframeScanLog"/>), and the line never names the file. Driven by fake runners on a crafted MP4 whose table says
/// keyframes at 0, 1 and 2 seconds (<see cref="Mp4Builder"/>), so no ffmpeg is needed, and every log is in a temp folder.
/// </summary>
public sealed class KeyframeScanLogTests : IDisposable
{
    // Words no line may hold: the folder and the file are named with them.
    private const string SecretFolderWord = "Holiday";
    private const string SecretFileWord = "Grandma";

    private const string HeadAgrees = """{"packets":[{"pts_time":"0.000000","flags":"K__"},{"pts_time":"1.000000","flags":"K__"}]}""";
    private const string TailAgrees = """{"packets":[{"pts_time":"2.000000","flags":"K__"}]}""";
    private const string FullScan = """{"packets":[{"pts_time":"0.000000","flags":"K__"},{"pts_time":"1.000000","flags":"K__"},{"pts_time":"2.000000","flags":"K__"}]}""";
    private const string Frames = """{"frames":[{"key_frame":1,"pts_time":"0.000000"},{"key_frame":1,"pts_time":"2.000000"}]}""";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vsj-scanlog-" + Guid.NewGuid().ToString("N"));
    private readonly string _logs;
    private readonly string _videos;

    public KeyframeScanLogTests()
    {
        _logs = Path.Combine(_root, "logs");
        _videos = Path.Combine(_root, SecretFolderWord + " videos");
        Directory.CreateDirectory(_videos);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private KeyframeScanLog Log() => new(_logs);

    private string[] Lines() => File.Exists(Log().LogPath) ? File.ReadAllLines(Log().LogPath) : Array.Empty<string>();

    private string NewVideo(string extension = ".mp4", string entry = "avc1")
    {
        var builder = new Mp4Builder();
        builder.Tracks[0].Entry = entry;
        var path = Path.Combine(_videos, SecretFileWord + "-" + Guid.NewGuid().ToString("N") + extension);
        File.WriteAllBytes(path, builder.Build());
        return path;
    }

    private static AnchorFakeFfprobeRunner Fake(string? head = HeadAgrees, string? full = FullScan, string? frames = Frames) =>
        new() { HeadJson = head, TailJson = TailAgrees, FullScanJson = full, FramesJson = frames };

    private static void ShouldNameNoFile(string line, string path)
    {
        line.Should().NotContain(SecretFileWord).And.NotContain(SecretFolderWord);
        line.Should().NotContain(Path.GetFileNameWithoutExtension(path)).And.NotContain(Path.GetTempPath().TrimEnd('\\', '/'));
        line.Should().NotContain("\\").And.NotContain("/");
    }

    // ---- The line a scan leaves ---------------------------------------------------------------------------------------

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task ADeclinedFile_LeavesOneLine_WithTimeExtensionSizePathReasonAndSeconds_AndNoName()
    {
        var path = NewVideo(".MP4", entry: "mp4v");
        var probe = new MediaProbe(Fake(), scanLog: Log());

        await probe.GetKeyframesAsync(path);

        var line = Lines().Should().ContainSingle().Which;
        var size = (new FileInfo(path).Length / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture);
        line.Should().MatchRegex(
            @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}Z ext=\.mp4 size=" + size.Replace(".", @"\.") + @"MB path=packets seconds=\d+\.\d reason=.+$");
        line.Should().EndWith("reason=sample entry 'mp4v' is not avc1, avc3, hvc1, hev1, av01 or vp09");
        ShouldNameNoFile(line, path);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task TheSecondsAreTheWholeScans()
    {
        var fake = Fake(head: "not json");
        fake.Latency = TimeSpan.FromMilliseconds(400); // each end window takes it, and then the packet scan answers
        var probe = new MediaProbe(fake, scanLog: Log());

        await probe.GetKeyframesAsync(NewVideo());

        var seconds = Lines().Should().ContainSingle().Which.Split(" seconds=")[1].Split(' ')[0];
        double.Parse(seconds, CultureInfo.InvariantCulture).Should().BeGreaterThanOrEqualTo(0.3);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task AScanNobodyWaitsForThatStillAnswers_IsRecordedAsStopped_AndKeepsNoList()
    {
        using var cts = new CancellationTokenSource();
        var runner = new AnswersAfterItsCallerLeft(cts);
        var probe = new MediaProbe(runner, scanLog: Log());

        runner.Path = NewVideo(entry: "mp4v");
        var call = probe.StartKeyframeScan(runner.Path, cts.Token);
        await call.Invoking(c => c.Keyframes).Should().ThrowAsync<OperationCanceledException>();
        await call.Invoking(c => c.Ended.WaitAsync(TimeSpan.FromSeconds(30))).Should().ThrowAsync<OperationCanceledException>();

        Lines().Should().ContainSingle().Which.Should().Contain(" path=stopped ");
        probe.LastScanPath.Should().Be(KeyframeScanPath.Packets, "ffprobe answered, and the list is still not kept");
        runner.Runs.Should().Be(1);
        await probe.GetKeyframesAsync(runner.Path!);
        runner.Runs.Should().Be(2, "an abandoned scan leaves no list in memory");
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task ASecondLoadOfTheSameFile_ScansNothing_AndAddsNoLine()
    {
        var path = NewVideo(entry: "mp4v");
        var probe = new MediaProbe(Fake(), scanLog: Log());

        await probe.GetKeyframesAsync(path);
        await probe.GetKeyframesAsync(path);

        Lines().Should().ContainSingle();
    }

    [Theory]
    [InlineData(".mp4")]
    [InlineData(".mov")]
    [InlineData(".m4v")]
    [InlineData(".3gp")]
    [InlineData(".3g2")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task EveryExtensionOfTheFamily_IsRecorded(string extension)
    {
        var path = NewVideo(extension, entry: "mp4v");
        var probe = new MediaProbe(Fake(), scanLog: Log());

        await probe.GetKeyframesAsync(path);

        Lines().Should().ContainSingle().Which.Should().Contain(" ext=" + extension + " ");
    }

    [Theory]
    [InlineData(".mkv")]
    [InlineData(".ts")]
    [InlineData(".avi")]
    [InlineData("")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task AFileThatIsNoMp4OrMovByItsName_LeavesNoLine(string extension)
    {
        var path = NewVideo(extension, entry: "mp4v");
        var probe = new MediaProbe(Fake(), scanLog: Log());

        await probe.GetKeyframesAsync(path);

        probe.LastScanPath.Should().Be(KeyframeScanPath.Packets);
        Lines().Should().BeEmpty();
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task AScanThatEndsOnTheSampleTable_LeavesNoLine()
    {
        var probe = new MediaProbe(Fake(), scanLog: Log());

        await probe.GetKeyframesAsync(NewVideo());

        probe.LastScanPath.Should().Be(KeyframeScanPath.Index);
        Lines().Should().BeEmpty();
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task AKeptScanThatAnswersFromTheStore_LeavesNoLine()
    {
        var path = NewVideo(entry: "mp4v");
        var store = new KeyframeDiskStore(Path.Combine(_root, "keyframes"), "build", maxEntries: 8, maxBytes: 1_000_000);
        MediaProbe.TryBuildCacheKey(path, out var key).Should().BeTrue();
        store.Save(key, new KeyframeScan(new[] { TimeSpan.Zero, TimeSpan.FromSeconds(2) }, Array.Empty<KeyframeSeekPoint>(), null, null));
        var fake = Fake();
        var probe = new MediaProbe(fake, store, Log());

        await probe.GetKeyframesAsync(path);

        probe.LastScanPath.Should().Be(KeyframeScanPath.Stored);
        fake.Runs.Should().BeEmpty();
        Lines().Should().BeEmpty();
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task WindowsThatDisagreeWithTheTable_AreTheReason()
    {
        var probe = new MediaProbe(Fake(head: """{"packets":[{"pts_time":"1.000000","flags":"K__"}]}"""), scanLog: Log());

        await probe.GetKeyframesAsync(NewVideo());

        Lines().Should().ContainSingle().Which.Should().Contain(" path=packets ").And.EndWith("reason=the end windows disagree");
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task AWindowThatFails_IsADisagreement()
    {
        var fake = Fake();
        fake.HeadThrows = new FfprobeException(1, new[] { "invalid data in " + SecretFileWord });
        var probe = new MediaProbe(fake, scanLog: Log());

        await probe.GetKeyframesAsync(NewVideo());

        var line = Lines().Should().ContainSingle().Which;
        line.Should().EndWith("reason=the end windows disagree").And.NotContain(SecretFileWord);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task APacketScanThatListsNothing_SaysTheFrameScanAnswered()
    {
        var probe = new MediaProbe(Fake(full: """{"packets":[]}"""), scanLog: Log());

        await probe.GetKeyframesAsync(NewVideo(entry: "mp4v"));

        Lines().Should().ContainSingle().Which.Should().Contain(" path=frames ");
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task AScanThatFailsAltogether_IsRecordedAsFailed_AndStillThrows()
    {
        var path = NewVideo(entry: "mp4v");
        var probe = new MediaProbe(Fake(full: null, frames: null), scanLog: Log());

        await probe.Invoking(p => p.GetKeyframesAsync(path)).Should().ThrowAsync<FfprobeException>();

        var line = Lines().Should().ContainSingle().Which;
        line.Should().Contain(" path=failed ").And.Contain("reason=sample entry 'mp4v'");
        ShouldNameNoFile(line, path);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task AScanNobodyWaitsFor_IsRecordedAsStopped()
    {
        var runner = new HangingPacketScan();
        var probe = new MediaProbe(runner, scanLog: Log());
        using var cts = new CancellationTokenSource();

        var call = probe.StartKeyframeScan(NewVideo(entry: "mp4v"), cts.Token);
        await runner.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cts.CancelAsync();

        await call.Invoking(c => c.Keyframes).Should().ThrowAsync<OperationCanceledException>();
        await call.Invoking(c => c.Ended.WaitAsync(TimeSpan.FromSeconds(30))).Should().ThrowAsync<OperationCanceledException>();
        Lines().Should().ContainSingle().Which.Should().Contain(" path=stopped ");
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task AFileThatCannotBeOpened_IsRecordedByTheKindOfErrorOnly()
    {
        // .NET puts the whole path into these messages.
        var probe = new MediaProbe(Fake(), scanLog: Log())
        {
            OpenKeyframeSource = p => throw new UnauthorizedAccessException($"Access to the path '{p}' is denied."),
        };
        var path = NewVideo();

        await probe.GetKeyframesAsync(path);

        var line = Lines().Should().ContainSingle().Which;
        line.Should().EndWith("reason=UnauthorizedAccessException");
        ShouldNameNoFile(line, path);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-004")]
    public async Task ALogThatCannotBeWritten_NeverFailsTheScan()
    {
        var blocked = Path.Combine(_root, "a file where the log folder should be");
        File.WriteAllText(blocked, "x");
        var probe = new MediaProbe(Fake(), scanLog: new KeyframeScanLog(blocked));

        var keyframes = await probe.GetKeyframesAsync(NewVideo(entry: "mp4v"));

        keyframes.Should().HaveCount(3);
    }

    // ---- The file -------------------------------------------------------------------------------------------------------

    [Fact]
    public void TheLogIsCapped_AndKeepsTheRecentHalf()
    {
        var log = new KeyframeScanLog(_logs, maxBytes: 600);
        var path = NewVideo();

        for (var i = 0; i < 40; i++)
        {
            log.Record(path, "packets", "reason number " + i.ToString(CultureInfo.InvariantCulture), TimeSpan.FromSeconds(1));
        }

        new FileInfo(log.LogPath).Length.Should().BeLessThan(600 + 200, "the cap is checked before a line is added");
        var lines = File.ReadAllLines(log.LogPath);
        lines[^1].Should().EndWith("reason=reason number 39");
        lines.Should().NotContain(l => l.EndsWith("reason=reason number 0", StringComparison.Ordinal));
    }

    [Fact]
    public void AFileThatIsGoneByTheEndOfItsScan_HasAnUnknownSize()
    {
        var log = Log();

        log.Record(Path.Combine(_videos, SecretFileWord + ".mp4"), "failed", "no moov box", TimeSpan.FromSeconds(1.25));

        Lines().Should().ContainSingle().Which.Should().Contain(" ext=.mp4 size=?MB path=failed seconds=1.").And.NotContain(SecretFileWord);
    }

    [Fact]
    public void TheDefaultLogIsBesideTheOtherLogs()
    {
        // Read only: nothing is written there (T-140). Nothing in this assembly redirects the default.
        KeyframeScanLog.Default().LogPath
            .Should().Be(Path.Combine(ErrorLogWriter.DefaultLogDirectory(), "keyframe-scan.log"));
    }

    [Fact]
    public void TheSizeIsInMegabytes()
    {
        var path = Path.Combine(_videos, SecretFileWord + ".mp4");
        using (var file = File.Create(path))
        {
            file.SetLength(3_670_016); // 3.5 MB
        }

        Log().Record(path, "packets", "no moov box", TimeSpan.FromSeconds(12.34));

        Lines().Should().ContainSingle().Which.Should().Contain(" size=3.5MB path=packets seconds=12.3 ");
    }

    /// <summary>A packet scan whose caller leaves while it runs, and which answers all the same (ffprobe had already printed).</summary>
    private sealed class AnswersAfterItsCallerLeft(CancellationTokenSource caller) : IFfprobeRunner
    {
        private int _runs;

        public int Runs => Volatile.Read(ref _runs);

        /// <summary>The file under test, kept here for the second load.</summary>
        public string? Path { get; set; }

        public Task RunLinesAsync(FfmpegArgs args, Action<string> onLine, CancellationToken ct = default) =>
            FfprobeCsv.LinesAsync(this, args, onLine, ct);

        public async Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
        {
            if (Interlocked.Increment(ref _runs) == 1)
            {
                await caller.CancelAsync().ConfigureAwait(false);
                await Task.Run(() => ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(30)), CancellationToken.None).ConfigureAwait(false);
            }

            return FullScan;
        }
    }

    /// <summary>A packet scan that ends only when it is cancelled.</summary>
    private sealed class HangingPacketScan : IFfprobeRunner
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return FullScan;
        }
    }
}

/// <summary>
/// T-367 — the line on files the real ffmpeg made, read by the real ffprobe: the two shapes the reader declines that a camera or
/// an editor is most likely to hand the app (a fragmented MP4, an MPEG-4 Part 2 one).
/// </summary>
[Collection(MediaFixturesCollection.Name)]
public sealed class KeyframeScanLogRealFileTests : IDisposable
{
    private readonly SampleTableFixtures _samples;
    private readonly ITestOutputHelper _output;
    private readonly string _logs = Path.Combine(Path.GetTempPath(), "vsj-scanlog-real-" + Guid.NewGuid().ToString("N"));

    public KeyframeScanLogRealFileTests(SampleTableFixtures samples, ITestOutputHelper output)
    {
        _samples = samples;
        _output = output;
    }

    public void Dispose()
    {
        if (Directory.Exists(_logs))
        {
            Directory.Delete(_logs, recursive: true);
        }
    }

    [SkippableTheory]
    [InlineData(nameof(SampleTableFixtures.Fragmented), "reason=fragmented file (moof)")]
    [InlineData(nameof(SampleTableFixtures.FirstTrackMpeg4), "reason=sample entry 'mp4v' is not avc1, avc3, hvc1, hev1, av01 or vp09")]
    [Trait("serves-spec", "SPEC-004")]
    public async Task ADeclinedRealFile_SaysWhy(string shape, string reason)
    {
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        var path = (string)typeof(SampleTableFixtures).GetProperty(shape)!.GetValue(_samples)!;
        var log = new KeyframeScanLog(_logs);
        var probe = new MediaProbe(
            new FfprobeRunner(new FfmpegBinaryLocator(ffprobeOverride: FfmpegTestBinaries.Ffprobe)), scanLog: log);

        var keyframes = await probe.GetKeyframesAsync(path);

        keyframes.Should().NotBeEmpty();
        var line = File.ReadAllLines(log.LogPath).Should().ContainSingle().Which;
        _output.WriteLine(line);
        line.Should().Contain(" path=packets ").And.EndWith(reason);
    }
}
