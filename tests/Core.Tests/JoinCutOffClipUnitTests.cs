using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>T-415 (SPEC-003 I45) - which of the sentences a clip gets, on a scripted probe.</summary>
public sealed class JoinCutOffClipUnitTests : IDisposable
{
    private readonly string _dir;

    public JoinCutOffClipUnitTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t415u-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private sealed class WritingRunner : IFfmpegRunner
    {
        public async Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            await File.WriteAllTextAsync(args.ToList()[^1], "written", ct);
            return new FfmpegResult(0, Array.Empty<string>());
        }
    }

    private sealed class ScriptedProbe : IMediaProbe, IClipContentProbe
    {
        private readonly MediaInfo _info;

        public ScriptedProbe(MediaInfo info) => _info = info;

        public TimeSpan? Reaches { get; init; }

        public bool Shorter { get; init; }

        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) =>
            Task.FromResult<ProbeResult>(new ProbeResult.ProbeSucceeded(_info));

        public Task<TimeSpan?> GetContentEndAsync(string path, TimeSpan stated, CancellationToken ct = default) =>
            Task.FromResult(Reaches);

        public bool IsShorterThanItsHeader(string path) => Shorter;

        public bool StatesItsSize(string path) => false;

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) =>
            throw new NotSupportedException();

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => throw new NotSupportedException();
    }

    private static MediaInfo Info(string container, double seconds, double start = 0) => new(
        TimeSpan.FromSeconds(seconds),
        container,
        new[] { new StreamInfo(0, "h264", "video", 320, 240, "yuv420p", null, null, "1/1000", 30, 30) },
        Array.Empty<StreamInfo>(),
        TimeSpan.FromSeconds(start));

    private async Task<string?> WarningAsync(ScriptedProbe probe, string extension)
    {
        var clips = new[] { Path.Combine(_dir, "a." + extension), Path.Combine(_dir, "b." + extension) };
        foreach (var clip in clips)
        {
            await File.WriteAllTextAsync(clip, "clip");
        }

        var engine = new JoinEngine(new WritingRunner(), probe, new Errors.ErrorLogWriter(Path.Combine(_dir, "logs")));
        var result = await engine.JoinAsync(new JoinRequest(clips, Path.Combine(_dir, "joined." + extension)));
        result.Success.Should().BeTrue();
        return result.Warning;
    }

    // serves-spec: SPEC-003#I45 - an AVI's header says it was cut off, whatever little its estimated length leaves over.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task An_avi_whose_header_says_more_is_called_cut_off_and_its_gap_is_said()
    {
        var warning = await WarningAsync(
            new ScriptedProbe(Info("avi", 36)) { Reaches = TimeSpan.FromSeconds(33), Shorter = true }, "avi");

        warning.Should().StartWith(
            "Clip 1's file is shorter than its header says, so it is cut off: what came after the cut is not in the joined video. "
            + "The joined video has a gap of about 3.0 s at 0:33. Clip 2's file is shorter");
    }

    // serves-spec: SPEC-003#I45 - a program stream states no length: its packets are not asked about.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("mpegts")]
    [InlineData("mpeg")]
    [InlineData("mxf")]
    public async Task A_container_whose_stated_length_places_nothing_is_not_asked(string container)
    {
        var warning = await WarningAsync(new ScriptedProbe(Info(container, 10)) { Reaches = TimeSpan.FromSeconds(2) }, "mkv");

        warning.Should().BeNull();
    }

    // The opening header's id and size (3 bytes of it), then the segment's id and size, then its bytes.
    private static byte[] Matroska(byte[] segmentSize, int held) =>
        new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 0x83, 1, 2, 3, 0x18, 0x53, 0x80, 0x67 }
            .Concat(segmentSize).Concat(new byte[held]).ToArray();

    // serves-spec: SPEC-003#I45 - the size a Matroska segment states, against the bytes the file has.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData(new byte[] { 0x40, 0x64 }, 100, false)] // 100 bytes stated, all there
    [InlineData(new byte[] { 0x40, 0x64 }, 200, false)] // more than stated
    [InlineData(new byte[] { 0x40, 0x64 }, 40, true)] // cut off
    [InlineData(new byte[] { 0x01, 0, 0, 0, 0, 0x10, 0, 0 }, 100, true)] // an 8-byte size, as ffmpeg writes
    [InlineData(new byte[] { 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF }, 100, false)] // unknown: written to a pipe
    [InlineData(new byte[] { 0xFF }, 100, false)] // unknown, in one byte
    [InlineData(new byte[] { 0x00 }, 100, false)] // no number at all
    public async Task A_matroska_file_is_cut_short_when_its_segment_states_more_than_it_has(byte[] size, int held, bool cut)
    {
        var path = Path.Combine(_dir, "a.mkv");
        await File.WriteAllBytesAsync(path, Matroska(size, held));

        var probe = new MediaProbe(new FfprobeRunner(new FfmpegBinaryLocator()));
        probe.IsShorterThanItsHeader(path).Should().Be(cut);
        probe.StatesItsSize(path).Should().Be(size.Length > 1 && size[1] != 0xFF);
    }

    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0x1A, 0x45, 0xDF })] // ends inside the first id
    [InlineData(new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 0x9F })] // ends inside the opening header
    [InlineData(new byte[] { 0x18, 0x53, 0x80, 0x67, 0x40, 0x64 })] // no opening header
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0 })] // another container
    public async Task A_file_that_is_no_matroska_file_is_not_called_cut_short(byte[] bytes)
    {
        var path = Path.Combine(_dir, "a.mkv");
        await File.WriteAllBytesAsync(path, bytes);

        new MediaProbe(new FfprobeRunner(new FfmpegBinaryLocator())).IsShorterThanItsHeader(path).Should().BeFalse();
    }

    // serves-spec: SPEC-003#I45 - a loss of a minute or more is said in minutes.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task A_long_loss_is_said_in_minutes()
    {
        var warning = await WarningAsync(
            new ScriptedProbe(Info("matroska,webm", 600)) { Reaches = TimeSpan.FromSeconds(300), Shorter = true }, "mkv");

        warning.Should().StartWith("Clip 1 holds 5:00 less than the 10:00 it states")
            .And.Contain("a gap of about 5:00 at 5:00.");
    }
}
