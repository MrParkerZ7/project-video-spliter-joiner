using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-378 (SPEC-001 I86): which split is asked about which keyframe, and what it says, with a fake probe and runner. The real files are in
/// <see cref="LostPictureIntegrationTests"/>.
/// </summary>
public sealed class LostPictureWarningTests : IDisposable
{
    private static readonly TimeSpan[] Grid = Enumerable.Range(0, 10).Select(i => TimeSpan.FromSeconds(i)).ToArray();

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-lost-" + Guid.NewGuid().ToString("N"));

    public LostPictureWarningTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private sealed class Probe : IMediaProbe, ICutKeyframeProbe
    {
        private readonly FixedInfoProbe _inner;

        public Probe(MediaInfo info) => _inner = new FixedInfoProbe(info, Grid);

        public CutKeyframe? Answer { get; init; } = CutKeyframe.Clean;

        public List<TimeSpan> Asked { get; } = new();

        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) => _inner.ProbeAsync(path, ct);

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) => _inner.GetKeyframesAsync(path, ct);

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) => _inner.SnapToNearestKeyframe(keyframes, requested);

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => _inner.AverageGop(keyframes);

        public Task<CutKeyframe?> GetCutKeyframeAsync(string path, string codec, TimeSpan keyframe, CancellationToken ct = default)
        {
            Asked.Add(keyframe);
            return Task.FromResult(Answer);
        }
    }

    private static StreamInfo Video(int index, string codec, int delay) =>
        new(index, codec, "video", 320, 240, "yuv420p", null, null, "1/1000", 30, null, TimeSpan.Zero, delay);

    private static MediaInfo Info(string container, string codec, int delay, int videos = 1) => new(
        TimeSpan.FromSeconds(10),
        container,
        Enumerable.Range(0, videos).Select(i => Video(i, codec, delay)).ToList(),
        Array.Empty<StreamInfo>(),
        TimeSpan.Zero);

    private async Task<IReadOnlyList<string>> WarningsAsync(Probe probe, string extension)
    {
        var input = Path.Combine(_dir, "src" + extension);
        File.WriteAllText(input, "placeholder");
        var result = await new SplitEngine(new RecordingTimingRunner(), probe, new ErrorLogWriter(Path.Combine(_dir, "logs"))).SplitAsync(
            new SplitRequest(input, new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(6) }, Path.Combine(_dir, "out-" + Guid.NewGuid().ToString("N"))));
        return result.Warnings;
    }

    // serves-spec: SPEC-001#I86 - an AVI or ASF holds no shown time: an H.264 cut is read from the keyframe's bytes.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(CutKeyframe.Open, "need pictures")]
    [InlineData(CutKeyframe.Recovery, "need pictures")]
    public async Task ACutThatLosesPictures_IsSaid(CutKeyframe answer, string said)
    {
        var warnings = await WarningsAsync(new Probe(Info("asf", "h264", 2)) { Answer = answer }, ".wmv");

        warnings.Should().ContainSingle().Which.Should().Contain("may be missing").And.Contain(said);
    }

    // serves-spec: SPEC-001#I86
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task ACleanCut_SaysNothing_AndAnUnreadOneSaysItWasNotChecked()
    {
        (await WarningsAsync(new Probe(Info("asf", "h264", 2)), ".wmv")).Should().BeEmpty();

        (await WarningsAsync(new Probe(Info("asf", "h264", 2)) { Answer = null }, ".wmv"))
            .Should().ContainSingle().Which.Should().Contain("could not be checked");
    }

    // serves-spec: SPEC-001#I86 - T-378 review: a Windows-made .wmv is VC-1 with a delay and no group header in its packets, so it is not
    // asked, and no split of one says it could not be checked.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("vc1")]
    [InlineData("wmv3")]
    [InlineData("av1")]
    public async Task ACodecWhoseKeyframeIsNotRead_IsNotAsked(string codec)
    {
        var probe = new Probe(Info("asf", codec, 1)) { Answer = null };

        (await WarningsAsync(probe, ".wmv")).Should().BeEmpty();
        probe.Asked.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I86 - two videos are said for any cut, without reading one.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task TwoVideos_AreSaid_WithoutAskingAKeyframe()
    {
        var probe = new Probe(Info("mov,mp4,m4a,3gp,3g2,mj2", "h264", 2, videos: 2));

        (await WarningsAsync(probe, ".mp4")).Should().ContainSingle().Which.Should().Contain("more than one video");
        probe.Asked.Should().BeEmpty();
    }
}
