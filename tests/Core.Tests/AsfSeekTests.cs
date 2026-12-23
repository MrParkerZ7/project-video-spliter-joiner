using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-337, binary-free: the parts of an ASF source (<c>.wmv</c>) are read from before their keyframe and dropped up to it, one ffmpeg run a
/// part whichever parts are written, and from the file's start when a seek is not known to be right (SPEC-001 I78). The
/// real-ffmpeg proof is <see cref="AsfSeekIntegrationTests"/>.
/// </summary>
public sealed class AsfSeekTests : IDisposable
{
    private const string In = @"C:\in.wmv";
    private const string Out = @"C:\out\seg.wmv";

    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "vsj-t337-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    // serves-spec: SPEC-001#I78 - ffprobe names a .wmv and an .asf "asf"; nothing else is ASF.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("asf", true)]
    [InlineData("ASF", true)]
    [InlineData("asf_o", true)]
    [InlineData("avi", false)]
    [InlineData("matroska,webm", false)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", false)]
    [InlineData("", false)]
    [InlineData(" ", false)]
    [InlineData(null, false)]
    public void IsAsfContainer_RecognisesFfprobesName(string? container, bool expected) =>
        SplitArgsBuilder.IsAsfContainer(container).Should().Be(expected);

    // serves-spec: SPEC-001#I78 - the seek goes to the earlier time, the offset puts the keyframe at zero, and the part's end is its length.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void FromBefore_SeeksEarly_AndDropsUpToTheKeyframe() =>
        SplitArgsBuilder.PerSegmentFromBefore(In, S(4.046), S(6.046), TimeSpan.Zero, Out, S(3.046)).ToList().Should().Equal(
            "-hide_banner", "-nostdin", "-y", "-itsoffset", "-0.9995", "-ss", "3.046", "-i", In, "-ss", "0", "-to", "2",
            "-map", "0", "-c", "copy", "-avoid_negative_ts", "make_zero", Out);

    // serves-spec: SPEC-001#I78 - ffmpeg's input -ss is an offset from the format's start (I16); the drop is not. A last part has no end.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void FromBefore_OnAFileThatStartsLater_CountsTheSeekFromItsStart_AndALastPartRunsToTheEnd() =>
        SplitArgsBuilder.PerSegmentFromBefore(In, S(5.8), null, S(2.454), Out, S(4.8)).ToList().Should().Equal(
            "-hide_banner", "-nostdin", "-y", "-itsoffset", "-0.9995", "-ss", "2.346", "-i", In, "-ss", "0",
            "-map", "0", "-c", "copy", "-avoid_negative_ts", "make_zero", Out);

    // serves-spec: SPEC-001#I78 - read from the file's start, the offset counts from there. A keyframe before the format's start (0.017 s
    // against 0.021 s: the format starts at the first presentation time, the list holds decoding times) is moved forward instead.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(4.046, 6.046, 0.0, "-4.0455", "2")]
    [InlineData(0.017, 0.034, 0.021, "0.0045", "0.017")]
    public void FromBefore_WithNoSeek_ReadsFromTheFilesStart(double start, double end, double formatStart, string offset, string to) =>
        SplitArgsBuilder.PerSegmentFromBefore(In, S(start), S(end), S(formatStart), Out, seekFrom: null).ToList().Should().Equal(
            "-hide_banner", "-nostdin", "-y", "-itsoffset", offset, "-i", In, "-ss", "0", "-to", to,
            "-map", "0", "-c", "copy", "-avoid_negative_ts", "make_zero", Out);

    // serves-spec: SPEC-001#I78 (error) - no path is a programming error, as for the other commands.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("", Out)]
    [InlineData(In, " ")]
    public void FromBefore_ABlankPath_Throws(string input, string output) =>
        FluentActions.Invoking(() => SplitArgsBuilder.PerSegmentFromBefore(input, S(4), null, TimeSpan.Zero, output, null))
            .Should().Throw<ArgumentException>();

    // ---- The preroll in the header ----------------------------------------------------------------------------------

    private string FileOf(byte[] bytes)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".wmv");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    // serves-spec: SPEC-001#I78 - the preroll is read from the File Properties object, wherever it is in the header.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(3000UL, 30UL)]
    [InlineData(0UL, 24UL)]
    [InlineData(60_000UL, 900UL)]
    public void Preroll_IsReadFromTheHeader(ulong milliseconds, ulong otherObject) =>
        AsfHeader.Preroll(FileOf(AsfFile.Header(milliseconds, otherObject))).Should().Be(TimeSpan.FromMilliseconds(milliseconds));

    // serves-spec: SPEC-001#I78 (error) - anything that is no readable ASF header has none: another file, an empty one, one cut short in the
    // header, one whose header ends before the object, an object that says it is smaller than its own header or longer than any file, a preroll no player could wait for, no file.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public void Preroll_OfAnythingElse_IsNull()
    {
        var header = AsfFile.Header(3000);
        foreach (var bytes in new[]
        {
            Array.Empty<byte>(), new byte[200], header[..10], header[..40], header[..^20],
            AsfFile.WithHeaderSize(header, 40), AsfFile.Header(3000, otherObjectSize: 0), AsfFile.Header(3000, otherObjectSize: long.MaxValue), AsfFile.Header(ulong.MaxValue),
        })
        {
            AsfHeader.Preroll(FileOf(bytes)).Should().BeNull();
        }

        AsfHeader.Preroll(Path.Combine(_dir, "none.wmv")).Should().BeNull();
    }

    // ---- The engine (fake runner and probe) -------------------------------------------------------------------------

    /// <summary>A file of 10 s with a keyframe a second from 0.046 s, whose format starts at <paramref name="Start"/>.</summary>
    private sealed record Source(string Container = "asf", bool Cover = false, double Start = 0, ulong? Preroll = 3000, int KeyframeCount = 10)
    {
        public IReadOnlyList<TimeSpan> Keyframes { get; } = Enumerable.Range(0, KeyframeCount).Select(i => S(Start + 0.046 + i)).ToList();

        public MediaInfo Info => new(
            S(10.046),
            Container,
            new[]
            {
                new StreamInfo(1, "vc1", "video", 640, 480, "yuv420p", null, null, "1/1000", 30, null, S(Start), 1),
                new StreamInfo(2, Cover ? "mjpeg" : "vc1", "video", 100, 100, "yuvj420p", null, null, "1/1000", IsCoverPicture: Cover),
            },
            new[] { new StreamInfo(0, "wmapro", "audio", null, null, null, 48000, 2, "1/1000") },
            S(Start));

        /// <summary>A right index: a seek lands on the last keyframe at or before its aim.</summary>
        public TimeSpan? Lands(TimeSpan aim) => Keyframes.LastOrDefault(k => k <= aim);
    }

    private async Task<(RecordingTimingRunner Runner, List<TimeSpan> Asked, SplitResult Result)> SplitAsync(
        Source source, int[]? parts, Func<TimeSpan, TimeSpan?>? landing, params double[] cuts)
    {
        var input = FileOf(source.Preroll is { } preroll ? AsfFile.Header(preroll) : new byte[200]);
        var runner = new RecordingTimingRunner();
        var asking = landing is null ? null : new LandingInfoProbe(source.Info, source.Keyframes, landing);
        IMediaProbe probe = asking is null ? new FixedInfoProbe(source.Info, source.Keyframes) : asking;

        var result = await new SplitEngine(runner, probe, new ErrorLogWriter(Path.Combine(_dir, "logs"))).SplitAsync(
            new SplitRequest(input, cuts.Select(S).ToList(), Path.Combine(_dir, "out-" + Guid.NewGuid().ToString("N")), SelectedSegmentIndices: parts));
        return (runner, asking?.Asked ?? new List<TimeSpan>(), result);
    }

    private static string After(IReadOnlyList<string> tokens, string flag, int nth = 0) =>
        tokens[tokens.Select((t, i) => (t, i)).Where(x => x.t == flag).ElementAt(nth).i + 1];

    private static void ShouldReadFromTheStart(IReadOnlyList<string> tokens, string offset)
    {
        tokens.Count(t => t == "-ss").Should().Be(1, "only the drop");
        After(tokens, "-ss").Should().Be("0");
        After(tokens, "-itsoffset").Should().Be(offset, "all of the file before the keyframe");
    }

    // serves-spec: SPEC-001#I78 - the demuxer is asked once a part, the preroll and 2 s before its keyframe, and the seek goes there; the
    // progress length stays the part's own.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task SelectedParts_AreReadFromThePrerollAndAMarginEarlier()
    {
        var source = new Source();
        var (runner, asked, result) = await SplitAsync(source, new[] { 2, 3 }, source.Lands, 6, 8);

        asked.Should().Equal(S(1.046), S(3.046));
        runner.Runs.Should().HaveCount(2);
        After(runner.Runs[0].Tokens, "-itsoffset").Should().Be("-4.9995");
        After(runner.Runs[0].Tokens, "-ss").Should().Be("1.046");
        After(runner.Runs[0].Tokens, "-ss", 1).Should().Be("0");
        After(runner.Runs[0].Tokens, "-to").Should().Be("2");
        runner.Runs[0].TotalDuration!.Value.TotalSeconds.Should().BeApproximately(2, 1e-6);
        After(runner.Runs[1].Tokens, "-ss").Should().Be("3.046");
        runner.Runs[1].Tokens.Should().NotContain("-to");
        runner.Runs.Should().AllSatisfy(r => SplitArgsBuilder.SatisfiesCopyInvariant(r.Tokens).Should().BeTrue());
        result.Warnings.Should().NotContain(w => w.Contains("may not start", StringComparison.Ordinal));
    }

    // serves-spec: SPEC-001#I78 - the preroll is the file's own: a longer one is read from earlier, one of zero from the margin only.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(5000UL, 1.046)]
    [InlineData(0UL, 6.046)]
    public async Task TheRewind_FollowsTheFilesPreroll(ulong preroll, double expected)
    {
        var source = new Source(Preroll: preroll);
        var (_, asked, _) = await SplitAsync(source, new[] { 2 }, source.Lands, 8);

        asked.Should().Equal(S(expected));
    }

    // serves-spec: SPEC-001#I78 - on a file that starts at 2 s the demuxer is asked in the file's own times and ffmpeg's -ss counts from the start.
    // A keyframe the same distance from that start as one that is not sought in a file from zero is not sought either.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task OnAFileThatStartsLater_TheSeekCountsFromItsStart()
    {
        var source = new Source(Start: 2);
        var (runner, asked, _) = await SplitAsync(source, new[] { 2 }, source.Lands, 8);

        asked.Should().Equal(S(3.046));
        After(runner.Runs.Single().Tokens, "-ss").Should().Be("1.046");
        After(runner.Runs.Single().Tokens, "-itsoffset").Should().Be("-4.9995");

        var near = await SplitAsync(source, new[] { 2 }, source.Lands, 7);
        near.Asked.Should().BeEmpty();
        ShouldReadFromTheStart(near.Runner.Runs.Single().Tokens, "-5.0455");
    }

    // serves-spec: SPEC-001#I78 (boundary) - a landing on the aim itself is right; one after it means the index points later than it says, and
    // the sound before that point would be lost even where the picture is not.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(1.046, true)]
    [InlineData(1.047, false)]
    [InlineData(6.046, false)]
    public async Task ALandingAfterTheAim_IsNotUsed(double landing, bool sought)
    {
        var (runner, asked, _) = await SplitAsync(new Source(), new[] { 2 }, _ => S(landing), 6, 8);

        asked.Should().Equal(S(1.046));
        runner.Runs.Single().Tokens.Count(t => t == "-ss").Should().Be(sought ? 2 : 1);
    }

    // serves-spec: SPEC-001#I78 - a demuxer that cannot say, one that fails, a probe that cannot be asked, a cover picture (which has no time
    // of its own and is dropped after a seek), a header with no preroll and a part near the file's start: all read from the file's start.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("cannot say")]
    [InlineData("throws")]
    [InlineData("cannot be asked")]
    [InlineData("cover")]
    [InlineData("no preroll")]
    public async Task WhenTheSeekIsNotKnownToBeRight_ThePartIsReadFromTheFilesStart(string why)
    {
        var source = new Source(Cover: why == "cover", Preroll: why == "no preroll" ? null : 3000);
        Func<TimeSpan, TimeSpan?>? landing = why switch
        {
            "cannot say" => _ => null,
            "throws" => _ => throw new IOException("gone"),
            "cannot be asked" => null,
            _ => source.Lands,
        };

        var (runner, _, _) = await SplitAsync(source, new[] { 2 }, landing, 6, 8);

        ShouldReadFromTheStart(runner.Runs.Single().Tokens, "-6.0455");
        After(runner.Runs.Single().Tokens, "-to").Should().Be("2");
    }

    // serves-spec: SPEC-001#I78 (boundary) - a part whose aim is within ffmpeg's 0.1304 s (I74) of the file's start is not sought: the seek
    // would go before it and fail. Nothing is asked.
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task APartNearTheFilesStart_IsReadFromThere_AndNothingIsAsked()
    {
        var source = new Source();
        var (runner, asked, _) = await SplitAsync(source, new[] { 2 }, source.Lands, 5, 8);

        asked.Should().BeEmpty();
        ShouldReadFromTheStart(runner.Runs.Single().Tokens, "-5.0455");
    }

    // serves-spec: SPEC-001#I78 - all the parts of an ASF file are cut one by one too: the segment muxer cuts on no packet without a
    // presentation time. The first part drops nothing, also when the file's first keyframe is before zero, where that part is planned from.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    public async Task AllParts_AreCutOneByOne_AndTheFirstDropsNothing(double start)
    {
        var source = new Source(Start: start);
        var (runner, _, result) = await SplitAsync(source, parts: null, source.Lands, 6, 8);

        result.Segments.Should().HaveCount(3);
        runner.Runs.Should().HaveCount(3);
        runner.Runs.Should().AllSatisfy(r => r.Tokens.Should().NotContain("segment"));
        runner.Runs[0].Tokens.Should().NotContain("-itsoffset");
        runner.Runs[1].Tokens.Should().Contain("-itsoffset");
        runner.Runs[2].Tokens.Should().Contain("-itsoffset");
    }

    // serves-spec: SPEC-001#I78 (boundary) - an ASF whose keyframes cannot be listed (sound only, or a cover stored before the video) keeps the
    // segment muxer for all its parts: one by one they took the plain seek, and repeated or lost sound and pictures (found by the review).
    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task AllParts_OfAnAsfWithoutAKeyframeList_KeepTheSegmentMuxer()
    {
        var source = new Source(KeyframeCount: 0);
        var (runner, asked, _) = await SplitAsync(source, parts: null, source.Lands, 6, 8);

        runner.Runs.Should().ContainSingle().Which.Tokens.Should().Contain("segment");
        asked.Should().BeEmpty();
    }

    // serves-spec: SPEC-001#I78 - the controls: every other container keeps the single pass, and its own seek for a selected part.
    [Trait("serves-spec", "SPEC-001")]
    [Theory]
    [InlineData("avi")]
    [InlineData("mpegts")]
    [InlineData("matroska,webm")]
    public async Task OtherContainers_KeepTheSegmentMuxer_AndTheirOwnSeek(string container)
    {
        var source = new Source(container);
        (await SplitAsync(source, parts: null, source.Lands, 6, 8)).Runner.Runs.Should().ContainSingle().Which.Tokens.Should().Contain("segment");

        var one = (await SplitAsync(source, new[] { 2 }, source.Lands, 6, 8)).Runner.Runs.Single().Tokens.ToList();
        one.Count(t => t == "-ss").Should().Be(1);
        one.IndexOf("-ss").Should().BeLessThan(one.IndexOf("-i"));
    }
}
