using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Waveform;
using Xunit;

namespace VideoSplitJoiner.Core.Tests.Scenario;

/// <summary>
/// T-258 (G-060, SPEC-006): the 19 scenario cases of the waveform service. The existing suites (<c>FfmpegWaveformServiceTests</c>,
/// <c>StreamInfoSkipTests</c>) already prove the extraction, the peak arithmetic, the cache and the I24 retry in their main shapes; what
/// nothing proved is the 1, 2 and 3 byte boundaries of the PCM through the service and its cache, the single-fault flips of the cache
/// key (the path, the modification time alone, the length alone), the LRU at its cap and at a cap of 1, the scope and cardinality of
/// <c>Clear</c> and <c>ClearAll</c>, the missing-temp and cancelled outcomes caching nothing, an unusable cache root, and the open
/// columns of the I24 retry decision table (a throw on a flagged and on an unflagged input, an unflagged run with no file, a retry that
/// throws).
///
/// <para>Every case builds a real <see cref="FfmpegWaveformService"/> (4000 Hz) and fakes only ffmpeg, with the existing <c>internal</c>
/// doubles of this assembly: <c>WritingPcmRunner</c> (writes a fixed PCM blob, counts calls) and <c>ScriptedRunner</c> with
/// <c>RunStep</c> (plays one step per call, then writes). The inputs are placeholder files, so the extension alone picks the flagged
/// (<c>.mp4</c>) or the unflagged (<c>.mkv</c>, <c>.ts</c>) path; the cache root and the inputs live under one fresh folder (named
/// by a Guid), deleted in <c>Dispose</c>. The service reads no clock and no random source: the file times are set to the fixed
/// instants the cases name, never by waiting.</para>
///
/// <para>Each test carries <c>[Trait("case", id)]</c> and <c>[Trait("serves-spec", "SPEC-006")]</c>, and its name starts with the
/// case id.</para>
/// </summary>
public sealed class WaveformScenarioTests : IDisposable
{
    /// <summary>The ffmpeg flag the MP4/MOV first attempt carries and the retry leaves out.</summary>
    private const string Flag = "-nofind_stream_info";

    /// <summary>Four whole samples: 8192, 16384, 24576 and 32767 (little-endian Int16).</summary>
    private static readonly byte[] FourSamples = { 0x00, 0x20, 0x00, 0x40, 0x00, 0x60, 0xFF, 0x7F };

    /// <summary>The one-bucket peak of <see cref="FourSamples"/>: its largest sample, 32767, over 32768.</summary>
    private const float FourSamplesPeak = 32767f / 32768f;

    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly DateTime T1 = new(2026, 1, 1, 0, 1, 0, DateTimeKind.Utc);

    private readonly string _dir;
    private readonly string _inputs;
    private readonly string _cacheRoot;

    public WaveformScenarioTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsj-sc-wave-" + Guid.NewGuid().ToString("N"));
        _inputs = Path.Combine(_dir, "in");
        _cacheRoot = Path.Combine(_dir, "cache");
        Directory.CreateDirectory(_inputs);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    // ---- The fixtures the case lines name ----------------------------------------------------------------------------------

    /// <summary>A placeholder input under the test folder; its name (the extension) picks the flagged or the unflagged path.</summary>
    private string Clip(string name)
    {
        var path = Path.Combine(_inputs, name);
        File.WriteAllText(path, "placeholder");
        return path;
    }

    private FfmpegWaveformService NewService(IFfmpegRunner runner, int maxEntries = 16) =>
        new(runner, _cacheRoot, 4000, maxEntries);

    /// <summary>Little-endian byte blob for a sequence of Int16 samples, as the one in <c>FfmpegWaveformServiceTests</c>.</summary>
    private static byte[] Pcm(params short[] samples)
    {
        var bytes = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            var u = unchecked((ushort)samples[i]);
            bytes[i * 2] = (byte)(u & 0xFF);
            bytes[(i * 2) + 1] = (byte)((u >> 8) & 0xFF);
        }

        return bytes;
    }

    /// <summary>One request that must complete without throwing; returns what it resolved to.</summary>
    private static async Task<float[]?> PeaksNoThrow(FfmpegWaveformService svc, string input, int buckets)
    {
        var act = async () => await svc.GetPeaksAsync(input, buckets, CancellationToken.None);
        var result = await act.Should().NotThrowAsync();
        return result.Which;
    }

    // ---- R9: the PCM length boundaries (1, 2 and 3 bytes) --------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-waveform-R9-B1")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R9_B1_OneBytePcm_IsNull_AndNotCached()
    {
        var input = Clip("clip.mkv");
        var runner = new WritingPcmRunner(new byte[] { 0x01 });
        var svc = NewService(runner);

        (await svc.GetPeaksAsync(input, 4, CancellationToken.None)).Should().BeNull("one byte is below one Int16 sample");
        (await svc.GetPeaksAsync(input, 4, CancellationToken.None)).Should().BeNull();

        runner.CallCount.Should().Be(2, "a null is never cached, so the second request ran ffmpeg again");
    }

    [Fact]
    [Trait("case", "SC-waveform-R9-B2")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R9_B2_TwoBytePcm_IsExactlyOneSample_AndCached()
    {
        var input = Clip("clip.mkv");
        var runner = new WritingPcmRunner(new byte[] { 0x00, 0x40 });
        var svc = NewService(runner);

        var first = await svc.GetPeaksAsync(input, 1, CancellationToken.None);

        first.Should().NotBeNull();
        first.Should().HaveCount(1);
        first![0].Should().BeApproximately(0.5f, 1e-4f);

        var second = await svc.GetPeaksAsync(input, 1, CancellationToken.None);

        second.Should().Equal(first);
        runner.CallCount.Should().Be(1);
    }

    [Fact]
    [Trait("case", "SC-waveform-R9-B3")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R9_B3_ThreeBytePcm_TheTrailingByteIsNotASample()
    {
        var input = Clip("clip.mkv");
        var runner = new WritingPcmRunner(new byte[] { 0x00, 0x40, 0x7F });
        var svc = NewService(runner);

        var peaks = await svc.GetPeaksAsync(input, 1, CancellationToken.None);

        peaks.Should().NotBeNull();
        peaks.Should().HaveCount(1);
        peaks![0].Should().BeApproximately(0.5f, 1e-4f, "the one whole sample is 16384; the trailing half-sample is not a sample");
    }

    // ---- R12: an I/O failure is a null, never a throw ----------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-waveform-R12-F1")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R12_F1_ACacheRootThatIsAFile_IsNull_NeverAThrow()
    {
        var root = Path.Combine(_dir, "root.txt");
        File.WriteAllText(root, "x");
        var input = Clip("clip.mkv");
        var svc = new FfmpegWaveformService(new WritingPcmRunner(Pcm(1000)), root, 4000, 16);

        // The per-input temp folder cannot be created under a file: an I/O failure the service swallows.
        var peaks = await PeaksNoThrow(svc, input, 1);

        peaks.Should().BeNull();
    }

    // ---- R13: a cancelled run caches nothing --------------------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-waveform-R13-T1")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R13_T1_ACancelledRun_CachesNothing_TheNextGoodResultIsTheCachedOne()
    {
        var input = Clip("clip.mkv");
        var runner = new ScriptedRunner(FourSamples, RunStep.Cancel);
        var svc = NewService(runner);

        (await PeaksNoThrow(svc, input, 1)).Should().BeNull("a cancelled run resolves to null");

        var good = await svc.GetPeaksAsync(input, 1, CancellationToken.None);

        good.Should().NotBeNull();
        good.Should().HaveCount(1);
        good![0].Should().BeApproximately(FourSamplesPeak, 1e-6f);

        var again = await svc.GetPeaksAsync(input, 1, CancellationToken.None);

        again.Should().Equal(good);
        runner.CallCount.Should().Be(2, "the cancelled run cached nothing; the next good result is the cached one");
    }

    // ---- R14 and R17: what the cache key is made of ---------------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-waveform-R14-F1")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R14_F1_TwoPaths_OfTheSameTimeAndLength_AreTwoKeys()
    {
        var a = Clip("a.mkv");
        var b = Clip("b.mkv");
        File.SetLastWriteTimeUtc(a, T0);
        File.SetLastWriteTimeUtc(b, T0);
        var runner = new WritingPcmRunner(Pcm(1000, 2000));
        var svc = NewService(runner);

        await svc.GetPeaksAsync(a, 2, CancellationToken.None);
        await svc.GetPeaksAsync(b, 2, CancellationToken.None);

        runner.CallCount.Should().Be(2, "the path is part of the key");
    }

    [Fact]
    [Trait("case", "SC-waveform-R17-F1")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R17_F1_AChangedModificationTimeAlone_ForcesAReExtraction()
    {
        var input = Clip("clip.mkv");
        File.SetLastWriteTimeUtc(input, T0);
        var lengthBefore = new FileInfo(input).Length;
        var runner = new WritingPcmRunner(Pcm(1000, 2000));
        var svc = NewService(runner);

        await svc.GetPeaksAsync(input, 2, CancellationToken.None);
        File.SetLastWriteTimeUtc(input, T1);
        new FileInfo(input).Length.Should().Be(lengthBefore, "only the modification time changed");
        await svc.GetPeaksAsync(input, 2, CancellationToken.None);

        runner.CallCount.Should().Be(2);
    }

    [Fact]
    [Trait("case", "SC-waveform-R17-F2")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R17_F2_AChangedLengthAlone_ForcesAReExtraction()
    {
        var input = Clip("clip.mkv");
        File.SetLastWriteTimeUtc(input, T0);
        var runner = new WritingPcmRunner(Pcm(1000, 2000));
        var svc = NewService(runner);

        await svc.GetPeaksAsync(input, 2, CancellationToken.None);
        File.WriteAllText(input, "placeholder-longer");
        File.SetLastWriteTimeUtc(input, T0);
        new FileInfo(input).LastWriteTimeUtc.Should().Be(T0, "only the length changed");
        await svc.GetPeaksAsync(input, 2, CancellationToken.None);

        runner.CallCount.Should().Be(2);
    }

    // ---- R18: the LRU at its cap and at a cap of 1 -----------------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-waveform-R18-B1")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R18_B1_ExactlyAtTheCap_NothingIsEvicted()
    {
        var input = Clip("clip.mkv");
        var runner = new WritingPcmRunner(Pcm(1000, 2000, 3000, 4000));
        var svc = NewService(runner, maxEntries: 2);

        foreach (var buckets in new[] { 2, 3, 2, 3 })
        {
            await svc.GetPeaksAsync(input, buckets, CancellationToken.None);
        }

        runner.CallCount.Should().Be(2, "at the cap nothing is evicted, so the repeats are both hits");
    }

    [Fact]
    [Trait("case", "SC-waveform-R18-B2")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R18_B2_ACapOfOne_TheSecondKeyEvictsTheFirst()
    {
        var input = Clip("clip.mkv");
        var runner = new WritingPcmRunner(Pcm(1000, 2000, 3000, 4000));
        var svc = NewService(runner, maxEntries: 1);

        foreach (var buckets in new[] { 2, 3, 2 })
        {
            await svc.GetPeaksAsync(input, buckets, CancellationToken.None);
        }

        runner.CallCount.Should().Be(3, "one key over a cap of 1 evicts the other");
    }

    // ---- R19: a null outcome is never cached --------------------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-waveform-R19-F1")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R19_F1_AMissingTempFile_IsNull_AndNotCached()
    {
        var input = Clip("clip.mkv");
        var runner = new ScriptedRunner(FourSamples, RunStep.NoFile);
        var svc = NewService(runner);

        (await svc.GetPeaksAsync(input, 1, CancellationToken.None)).Should().BeNull("ffmpeg exited 0 and wrote no file");

        var again = await svc.GetPeaksAsync(input, 1, CancellationToken.None);

        again.Should().NotBeNull();
        again.Should().HaveCount(1);
        again![0].Should().BeApproximately(FourSamplesPeak, 1e-6f);
        runner.CallCount.Should().Be(2, "the missing-temp null was not cached");
    }

    // ---- R20 and R21: the scope of Clear and ClearAll -----------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-waveform-R20-S1")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R20_S1_ClearOfOneInput_KeepsTheOthersFolderAndEntry()
    {
        var a = Clip("a.mkv");
        var b = Clip("b.mkv");
        var runner = new WritingPcmRunner(Pcm(1000, 2000));
        var svc = NewService(runner);

        await svc.GetPeaksAsync(a, 2, CancellationToken.None);
        await svc.GetPeaksAsync(b, 2, CancellationToken.None);
        runner.CallCount.Should().Be(2);

        svc.Clear(a);

        Directory.Exists(svc.InputCacheDir(b)).Should().BeTrue();
        Directory.Exists(svc.InputCacheDir(a)).Should().BeFalse();

        await svc.GetPeaksAsync(b, 2, CancellationToken.None);
        runner.CallCount.Should().Be(2, "b's entry is still tracked, so b is a hit");

        await svc.GetPeaksAsync(a, 2, CancellationToken.None);
        runner.CallCount.Should().Be(3, "a's entry was dropped");
    }

    [Fact]
    [Trait("case", "SC-waveform-R20-S2")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R20_S2_Clear_DropsEveryBucketKeyOfThatInput()
    {
        var input = Clip("clip.mkv");
        var runner = new WritingPcmRunner(Pcm(1000, 2000, 3000, 4000));
        var svc = NewService(runner);

        await svc.GetPeaksAsync(input, 2, CancellationToken.None);
        await svc.GetPeaksAsync(input, 4, CancellationToken.None);
        runner.CallCount.Should().Be(2);

        svc.Clear(input);

        await svc.GetPeaksAsync(input, 2, CancellationToken.None);
        await svc.GetPeaksAsync(input, 4, CancellationToken.None);

        runner.CallCount.Should().Be(4, "every bucket key of that input was dropped");
    }

    [Fact]
    [Trait("case", "SC-waveform-R21-S1")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R21_S1_ClearAll_DropsEveryKey_AndTheWholeRoot()
    {
        var a = Clip("a.mkv");
        var b = Clip("b.mkv");
        var runner = new WritingPcmRunner(Pcm(1000, 2000));
        var svc = NewService(runner);

        await svc.GetPeaksAsync(a, 2, CancellationToken.None);
        await svc.GetPeaksAsync(b, 2, CancellationToken.None);
        runner.CallCount.Should().Be(2);

        svc.ClearAll();

        Directory.Exists(_cacheRoot).Should().BeFalse("ClearAll deletes the whole cache root");

        await svc.GetPeaksAsync(a, 2, CancellationToken.None);
        await svc.GetPeaksAsync(b, 2, CancellationToken.None);

        runner.CallCount.Should().Be(4, "every key re-extracts");
    }

    // ---- R24: the retry decision table ----------------------------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-waveform-R24-D1")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R24_D1_AThrowOnAFlaggedRun_IsNull_AndNotRetried()
    {
        var input = Clip("clip.mp4");
        var runner = new ScriptedRunner(FourSamples, RunStep.Throw);
        var svc = NewService(runner);

        var peaks = await PeaksNoThrow(svc, input, 1);

        peaks.Should().BeNull();
        runner.CallCount.Should().Be(1, "a throw is not retried");
    }

    [Fact]
    [Trait("case", "SC-waveform-R24-D2")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R24_D2_AnUnflaggedRunWithNoFile_IsNull_AndNotRetried()
    {
        var input = Clip("clip.mkv");
        var runner = new ScriptedRunner(FourSamples, RunStep.NoFile);
        var svc = NewService(runner);

        (await svc.GetPeaksAsync(input, 1, CancellationToken.None)).Should().BeNull();

        runner.CallCount.Should().Be(1, "an input outside MP4/MOV is never retried");
        runner.Commands[0].Should().NotContain(Flag);
    }

    [Fact]
    [Trait("case", "SC-waveform-R24-D3")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R24_D3_AThrowOnAnUnflaggedRun_IsNull_AndNotRetried()
    {
        var input = Clip("clip.ts");
        var runner = new ScriptedRunner(FourSamples, RunStep.Throw);
        var svc = NewService(runner);

        var peaks = await PeaksNoThrow(svc, input, 1);

        peaks.Should().BeNull();
        runner.CallCount.Should().Be(1);
    }

    [Fact]
    [Trait("case", "SC-waveform-R24-D4")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R24_D4_ARetryThatThrows_IsNull_AndNothingIsCached()
    {
        var input = Clip("clip.mp4");
        var runner = new ScriptedRunner(FourSamples, RunStep.Fail, RunStep.Throw);
        var svc = NewService(runner);

        var first = await PeaksNoThrow(svc, input, 1);

        first.Should().BeNull();
        runner.CallCount.Should().Be(2, "one flagged run and its one retry");
        runner.Commands[0].Should().Contain(Flag);
        runner.Commands[1].Should().NotContain(Flag);

        // The script is spent: the third run writes the samples. It runs because nothing was cached.
        var second = await svc.GetPeaksAsync(input, 1, CancellationToken.None);

        second.Should().NotBeNull();
        second.Should().HaveCount(1);
        second![0].Should().BeApproximately(FourSamplesPeak, 1e-6f);
        runner.CallCount.Should().Be(3);
    }

    [Fact]
    [Trait("case", "SC-waveform-R24-B1")]
    [Trait("serves-spec", "SPEC-006")]
    public async Task SC_waveform_R24_B1_APcmUnderTwoBytes_TriggersTheOneRetry()
    {
        var input = Clip("clip.mp4");
        var runner = new ScriptedRunner(new byte[] { 0x01 });
        var svc = NewService(runner);

        (await svc.GetPeaksAsync(input, 4, CancellationToken.None)).Should().BeNull();

        runner.CallCount.Should().Be(2);
        runner.Commands[0].Should().Contain(Flag);
        runner.Commands[1].Should().NotContain(Flag, "the retry leaves the flag out");
    }
}
