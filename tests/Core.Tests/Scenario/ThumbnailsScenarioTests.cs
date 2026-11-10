using FluentAssertions;
using VideoSplitJoiner.Core.Thumbnails;
using Xunit;

namespace VideoSplitJoiner.Core.Tests.Scenario;

/// <summary>
/// T-257 (G-060, SPEC-005): the 8 scenario cases of the thumbnail service. Nine existing test classes already prove most of
/// SPEC-005 (the args, the seek, the cache, the failure contract, the exact request, the partial files, the cache version, the
/// transport-stream seek); what nothing proved is a non-default bucket granularity driving the seek, the name and the cache
/// together, the input as a key component, the LRU exactly at its cap and at a cap of 1, a prior process's file being re-tracked so a
/// later eviction deletes it, <c>Clear</c> leaving another input's file and its next request run-free, a request after <c>ClearAll</c> running ffmpeg again,
/// and the one shared LRU evicting a bucketed entry through exact inserts (the existing test proves the other direction).
///
/// <para>Every case builds a real <see cref="FfmpegThumbnailService"/> through its explicit-root constructor (no start-time source, so
/// plain tokens on every input; an explicit root is never versioned or swept, I36) and fakes only ffmpeg, with the existing
/// <c>internal</c> <c>WritingFakeRunner</c> of this assembly (it writes the work file the service publishes by rename, and records
/// every command). The inputs are placeholder <c>.mkv</c> files; the cache root and the inputs live under one fresh folder, deleted in
/// <c>Dispose</c>. Nothing reads a clock or a random source.</para>
///
/// <para>Each test carries <c>[Trait("case", id)]</c> and <c>[Trait("serves-spec", "SPEC-005")]</c>, and its name starts with the
/// case id.</para>
/// </summary>
public sealed class ThumbnailsScenarioTests : IDisposable
{
    private const int Width = 160;
    private const int WideWidth = 640;

    private readonly string _dir;
    private readonly string _inputs;
    private readonly string _cacheRoot;

    public ThumbnailsScenarioTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsj-sc-thumb-" + Guid.NewGuid().ToString("N"));
        _inputs = Path.Combine(_dir, "in");
        _cacheRoot = Path.Combine(_dir, "cache");
        Directory.CreateDirectory(_inputs);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    // ---- The fixtures the case lines name ----------------------------------------------------------------------------------

    /// <summary>A placeholder input file under the test folder (the service only reads its path).</summary>
    private string Clip(string name)
    {
        var path = Path.Combine(_inputs, name);
        File.WriteAllText(path, "placeholder");
        return path;
    }

    private FfmpegThumbnailService NewService(WritingFakeRunner runner, TimeSpan granularity, int maxEntries) =>
        new(runner, _cacheRoot, granularity, maxEntries);

    /// <summary>The element after the (one) <c>-ss</c> of a plain command.</summary>
    private static string SeekOf(List<string> tokens)
    {
        var at = tokens.IndexOf("-ss");
        at.Should().BeGreaterThanOrEqualTo(0, "a plain grab carries one -ss");
        return tokens[at + 1];
    }

    private static TimeSpan Ms(int milliseconds) => TimeSpan.FromMilliseconds(milliseconds);

    // ---- R3: the bucket drives the seek, the name and the cache together -----------------------------------------------------

    [Fact]
    [Trait("case", "SC-thumbnails-R3-S1")]
    [Trait("serves-spec", "SPEC-005")]
    public async Task SC_thumbnails_R3_S1_AHalfSecondGranularity_DrivesTheSeek_TheName_AndTheCacheTogether()
    {
        var input = Clip("clip.mkv");
        var runner = new WritingFakeRunner();
        var svc = NewService(runner, Ms(500), maxEntries: 128);

        var first = await svc.GetThumbnailAsync(input, Ms(7200), Width, CancellationToken.None);

        first.Should().NotBeNull();
        Path.GetFileName(first).Should().Be("7000_w160.jpg");
        SeekOf(runner.Commands[0]).Should().Be("7");
        runner.CallCount.Should().Be(1);

        // 7.4 s floors to the same 7.0 s bucket: the same file, no second run.
        var second = await svc.GetThumbnailAsync(input, Ms(7400), Width, CancellationToken.None);

        second.Should().Be(first);
        runner.CallCount.Should().Be(1);

        // 7.6 s floors to 7.5 s: another file, another run, and its seek is the bucket, not the requested time.
        var third = await svc.GetThumbnailAsync(input, Ms(7600), Width, CancellationToken.None);

        third.Should().NotBeNull();
        Path.GetFileName(third).Should().Be("7500_w160.jpg");
        SeekOf(runner.Commands[1]).Should().Be("7.5");
        runner.CallCount.Should().Be(2);
    }

    // ---- R8: the input is part of the cache key ------------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-thumbnails-R8-F1")]
    [Trait("serves-spec", "SPEC-005")]
    public async Task SC_thumbnails_R8_F1_TwoInputs_AtOneBucketAndWidth_RunTwice_InTwoFolders()
    {
        var a = Clip("a.mkv");
        var b = Clip("b.mkv");
        var runner = new WritingFakeRunner();
        var svc = NewService(runner, TimeSpan.FromSeconds(1), maxEntries: 128);

        var pa = await svc.GetThumbnailAsync(a, TimeSpan.FromSeconds(5), Width, CancellationToken.None);
        var pb = await svc.GetThumbnailAsync(b, TimeSpan.FromSeconds(5), Width, CancellationToken.None);

        runner.CallCount.Should().Be(2);
        pa.Should().NotBeNull();
        pb.Should().NotBeNull();
        Path.GetFileName(pa).Should().Be("5000_w160.jpg");
        Path.GetFileName(pb).Should().Be("5000_w160.jpg");
        Path.GetDirectoryName(pa).Should().NotBe(Path.GetDirectoryName(pb));
        File.Exists(pa).Should().BeTrue();
        File.Exists(pb).Should().BeTrue();
    }

    // ---- R9: the LRU at its cap and at a cap of 1 -----------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-thumbnails-R9-B1")]
    [Trait("serves-spec", "SPEC-005")]
    public async Task SC_thumbnails_R9_B1_ExactlyAtTheCap_NothingIsEvicted()
    {
        var input = Clip("clip.mkv");
        var runner = new WritingFakeRunner();
        var svc = NewService(runner, TimeSpan.FromSeconds(1), maxEntries: 2);

        var p0 = await svc.GetThumbnailAsync(input, TimeSpan.Zero, Width, CancellationToken.None);
        var p1 = await svc.GetThumbnailAsync(input, TimeSpan.FromSeconds(1), Width, CancellationToken.None);

        p0.Should().NotBeNull();
        p1.Should().NotBeNull();
        File.Exists(p0).Should().BeTrue();
        File.Exists(p1).Should().BeTrue();

        // At the cap, not past it: the same two requests are both hits.
        var again0 = await svc.GetThumbnailAsync(input, TimeSpan.Zero, Width, CancellationToken.None);
        var again1 = await svc.GetThumbnailAsync(input, TimeSpan.FromSeconds(1), Width, CancellationToken.None);

        runner.CallCount.Should().Be(2);
        again0.Should().Be(p0);
        again1.Should().Be(p1);
        File.Exists(p0).Should().BeTrue();
        File.Exists(p1).Should().BeTrue();
    }

    [Fact]
    [Trait("case", "SC-thumbnails-R9-B2")]
    [Trait("serves-spec", "SPEC-005")]
    public async Task SC_thumbnails_R9_B2_ACapOfOne_TheSecondBucketEvictsTheFirst_AndDeletesItsFile()
    {
        var input = Clip("clip.mkv");
        var runner = new WritingFakeRunner();
        var svc = NewService(runner, TimeSpan.FromSeconds(1), maxEntries: 1);

        var p0 = await svc.GetThumbnailAsync(input, TimeSpan.Zero, Width, CancellationToken.None);
        var p1 = await svc.GetThumbnailAsync(input, TimeSpan.FromSeconds(1), Width, CancellationToken.None);

        p0.Should().NotBeNull();
        p1.Should().NotBeNull();
        File.Exists(p0).Should().BeFalse("the cap is 1, so the second bucket evicted the first and deleted its file");
        File.Exists(p1).Should().BeTrue();

        // The evicted bucket is no hit: it runs ffmpeg again.
        await svc.GetThumbnailAsync(input, TimeSpan.Zero, Width, CancellationToken.None);

        runner.CallCount.Should().Be(3);
    }

    // ---- R12: a prior process's file is re-tracked -----------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-thumbnails-R12-T1")]
    [Trait("serves-spec", "SPEC-005")]
    public async Task SC_thumbnails_R12_T1_AReusedPriorFile_IsReTracked_SoALaterEvictionDeletesIt()
    {
        var input = Clip("clip.mkv");
        var runner = new WritingFakeRunner();
        var svc = NewService(runner, TimeSpan.FromSeconds(1), maxEntries: 1);

        // A file a prior process left at the 5 s bucket, with bytes (an empty file is not a picture, I12 / I35).
        var seeded = svc.ResolveTempPath(input, TimeSpan.FromSeconds(5), Width);
        Directory.CreateDirectory(Path.GetDirectoryName(seeded)!);
        File.WriteAllText(seeded, "left-by-prior-process");

        // 5.3 s floors to the 5 s bucket: the seeded file is handed back as it is, with no run.
        var reused = await svc.GetThumbnailAsync(input, Ms(5300), Width, CancellationToken.None);

        reused.Should().Be(seeded);
        runner.CallCount.Should().Be(0);
        File.ReadAllText(seeded).Should().Be("left-by-prior-process");

        // The reused file counts against the cap of 1: the next bucket evicts it and deletes it from disk.
        var next = await svc.GetThumbnailAsync(input, TimeSpan.FromSeconds(6), Width, CancellationToken.None);

        next.Should().NotBeNull();
        runner.CallCount.Should().Be(1);
        File.Exists(seeded).Should().BeFalse("the reused file was re-tracked, so its eviction deleted it");
        File.Exists(next).Should().BeTrue();
    }

    // ---- R20: Clear is per input -------------------------------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-thumbnails-R20-S1")]
    [Trait("serves-spec", "SPEC-005")]
    public async Task SC_thumbnails_R20_S1_ClearOfOneInput_LeavesTheOthersFile_AndItsNextRequestRunsNoFfmpeg()
    {
        var a = Clip("a.mkv");
        var b = Clip("b.mkv");
        var runner = new WritingFakeRunner();
        var svc = NewService(runner, TimeSpan.FromSeconds(1), maxEntries: 128);

        var pa = await svc.GetThumbnailAsync(a, TimeSpan.FromSeconds(2), Width, CancellationToken.None);
        var pb = await svc.GetThumbnailAsync(b, TimeSpan.FromSeconds(2), Width, CancellationToken.None);

        pa.Should().NotBeNull();
        pb.Should().NotBeNull();
        runner.CallCount.Should().Be(2);

        svc.Clear(a);

        File.Exists(pa).Should().BeFalse();
        Directory.Exists(Path.GetDirectoryName(pa)).Should().BeFalse("Clear deletes the input's cache folder");
        File.Exists(pb).Should().BeTrue();

        // b is served with no second run. Its in-memory entry and its file on disk (reused by I12) both give that result, so this step
        // cannot tell them apart; the entry's own survival is not observable here.
        var served = await svc.GetThumbnailAsync(b, TimeSpan.FromSeconds(2), Width, CancellationToken.None);

        served.Should().Be(pb);
        runner.CallCount.Should().Be(2);
    }

    // ---- R22: after ClearAll the same request runs again ---------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-thumbnails-R22-T1")]
    [Trait("serves-spec", "SPEC-005")]
    public async Task SC_thumbnails_R22_T1_AfterClearAll_TheSameRequest_RunsFfmpegAgain_AndGetsAFile()
    {
        var input = Clip("clip.mkv");
        var runner = new WritingFakeRunner();
        var svc = NewService(runner, TimeSpan.FromSeconds(1), maxEntries: 128);

        var before = await svc.GetThumbnailAsync(input, TimeSpan.FromSeconds(2), Width, CancellationToken.None);

        before.Should().NotBeNull();
        runner.CallCount.Should().Be(1);

        svc.ClearAll();

        Directory.Exists(_cacheRoot).Should().BeFalse("ClearAll deletes the whole cache root");

        var after = await svc.GetThumbnailAsync(input, TimeSpan.FromSeconds(2), Width, CancellationToken.None);

        after.Should().NotBeNull();
        File.Exists(after).Should().BeTrue();
        runner.CallCount.Should().Be(2);
    }

    // ---- R30: the exact request and the bucketed hover share one LRU --------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-thumbnails-R30-T1")]
    [Trait("serves-spec", "SPEC-005")]
    public async Task SC_thumbnails_R30_T1_ExactInserts_EvictTheBucketedHover_FromTheSharedLru()
    {
        var input = Clip("clip.mkv");
        var runner = new WritingFakeRunner();
        var svc = NewService(runner, TimeSpan.FromSeconds(1), maxEntries: 2);

        var pb = await svc.GetThumbnailAsync(input, TimeSpan.FromSeconds(1), WideWidth, CancellationToken.None);
        var e1 = await svc.GetExactThumbnailAsync(input, Ms(2250), WideWidth, CancellationToken.None);
        var e2 = await svc.GetExactThumbnailAsync(input, Ms(3250), WideWidth, CancellationToken.None);

        pb.Should().NotBeNull();
        e1.Should().NotBeNull();
        e2.Should().NotBeNull();
        Path.GetFileName(e1).Should().Be("x2250000_w640.jpg");
        Path.GetFileName(e2).Should().Be("x3250000_w640.jpg");
        Path.GetDirectoryName(e1).Should().Be(Path.GetDirectoryName(pb), "the exact file lives in the same per-input folder as the bucketed one");
        runner.CallCount.Should().Be(3);

        // Two exact inserts at a cap of 2 pushed the older bucketed hover out of the one shared LRU.
        File.Exists(pb).Should().BeFalse();
        File.Exists(e1).Should().BeTrue();
        File.Exists(e2).Should().BeTrue();

        // The bucketed hover is no hit now: it runs ffmpeg again.
        await svc.GetThumbnailAsync(input, TimeSpan.FromSeconds(1), WideWidth, CancellationToken.None);

        runner.CallCount.Should().Be(4);
    }
}
