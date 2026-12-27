using System.Buffers.Binary;
using System.Text;
using FluentAssertions;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-380, binary-free: which files are an AVI never finished (<see cref="AviHeader"/>), how their length is read from the packets
/// (SPEC-004 I69), and the concat list that states it (SPEC-003 I40). The real-ffmpeg proof is
/// <see cref="AviNeverFinishedIntegrationTests"/>.
/// </summary>
public sealed class AviNeverFinishedTests : IDisposable
{
    private const uint Unfilled = uint.MaxValue;

    private readonly string _dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "vsj-t380u-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    // ---- AviHeader --------------------------------------------------------------------------

    // serves-spec: SPEC-004#I69 - a size never filled, all ones or zero, in the first chunk or a later AVIX one.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(Unfilled)]
    [InlineData(0u)]
    public void AFirstChunkWithAnUnfilledSize_IsNeverFinished(uint size) =>
        AviHeader.NeverFinished(Write("a.avi", Chunk("RIFF", size, "AVI ", 32))).Should().BeTrue();

    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(Unfilled)]
    [InlineData(0u)]
    public void ALaterChunkWithAnUnfilledSize_IsNeverFinished(uint size) =>
        AviHeader.NeverFinished(Write("odml.avi", Chunk("RIFF", 36, "AVI ", 32), Chunk("RIFF", size, "AVIX", 32))).Should().BeTrue();

    // serves-spec: SPEC-004#I69 - a closed file states every size, odd ones padded to an even place.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void AClosedFile_OfOneChunkOrMore_IsNotNeverFinished()
    {
        AviHeader.NeverFinished(Write("one.avi", Chunk("RIFF", 36, "AVI ", 32))).Should().BeFalse();
        AviHeader.NeverFinished(Write("two.avi", Chunk("RIFF", 35, "AVI ", 32), Chunk("RIFF", 36, "AVIX", 32))).Should().BeFalse();
    }

    // serves-spec: SPEC-004#I69 - a file cut short states its sizes; bytes after the last chunk are not one.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void AFileCutShort_OrWithSomethingElseAfterItsChunks_IsNotNeverFinished()
    {
        AviHeader.NeverFinished(Write("short.avi", Chunk("RIFF", 5_000_000, "AVI ", 32))).Should().BeFalse();
        AviHeader.NeverFinished(Write("junk.avi", Chunk("RIFF", 36, "AVI ", 32), new byte[32])).Should().BeFalse();
        AviHeader.NeverFinished(Write("tail.avi", Chunk("RIFF", 36, "AVI ", 32), Encoding.ASCII.GetBytes("RIF"))).Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public void AnythingElse_OrAFileThatCannotBeRead_IsNotNeverFinished()
    {
        AviHeader.NeverFinished(Write("w.wav", Chunk("RIFF", Unfilled, "WAVE", 32))).Should().BeFalse("a WAV is a RIFF file too");
        AviHeader.NeverFinished(Write("m.mp4", Chunk("ftyp", Unfilled, "isom", 32))).Should().BeFalse();
        AviHeader.NeverFinished(Write("tiny.avi", Encoding.ASCII.GetBytes("RIFF"))).Should().BeFalse();
        AviHeader.NeverFinished(Path.Combine(_dir, "no-such.avi")).Should().BeFalse();
        AviHeader.NeverFinished(string.Empty).Should().BeFalse();
        AviHeader.NeverFinished(_dir).Should().BeFalse();
    }

    // ---- MediaProbe -------------------------------------------------------------------------

    // serves-spec: SPEC-004#I69 - the last moment any packet reaches, by pts else dts, plus its length, from the file's start.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task ProbeAsync_OfAnAviNeverFinished_TakesTheEndOfItsPackets()
    {
        var runner = new PacketRunner("avi", formatDuration: "4791.56", startTime: "0.500000", packets:
            """{"pts_time":"0.500000","dts_time":"0.500000","duration_time":"0.040000"},"""
            + """{"dts_time":"9.400000","duration_time":"0.040000"},"""
            + """{"pts_time":"9.410000","dts_time":"9.410000","duration_time":"0.023000"},"""
            + """{"duration_time":"5.000000"},"""
            + """{"pts_time":"3.000000","dts_time":"3.000000"}""");

        var info = (await new MediaProbe(runner).ProbeAsync(Unfinished())).Should().BeOfType<ProbeResult.ProbeSucceeded>().Which.Info;

        info.LengthFromPackets.Should().BeTrue();
        info.Duration.Should().BeCloseTo(TimeSpan.FromSeconds(9.44 - 0.5), TimeSpan.FromMilliseconds(1));
        runner.PacketReads.Should().Be(1);
    }

    // serves-spec: SPEC-004#I69 - a closed AVI, and an unfinished file of another container, keep the header's length.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task ProbeAsync_OfAClosedAvi_OrAnotherContainer_ReadsNoPackets()
    {
        var closed = new PacketRunner("avi", "12.0", "0", "");
        var other = new PacketRunner("wav", "12.0", "0", "");

        var avi = (await new MediaProbe(closed).ProbeAsync(Write("c.avi", Chunk("RIFF", 36, "AVI ", 32))))
            .Should().BeOfType<ProbeResult.ProbeSucceeded>().Which.Info;
        var wav = (await new MediaProbe(other).ProbeAsync(Unfinished()))
            .Should().BeOfType<ProbeResult.ProbeSucceeded>().Which.Info;

        avi.LengthFromPackets.Should().BeFalse();
        wav.LengthFromPackets.Should().BeFalse();
        avi.Duration.Should().Be(TimeSpan.FromSeconds(12));
        (closed.PacketReads + other.PacketReads).Should().Be(0);
    }

    // serves-spec: SPEC-004#I69 - no length to be had: the load says why, it does not show the header's.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("""{"duration_time":"1.000000"}""")]
    [InlineData("not json")]
    public async Task ProbeAsync_OfAnAviNeverFinished_WhoseLengthCannotBeRead_Fails(string? packets)
    {
        var runner = new PacketRunner("avi", "4791.56", "0", packets);

        var result = await new MediaProbe(runner).ProbeAsync(Unfinished());

        result.Should().BeOfType<ProbeResult.ProbeFailed>().Which.Reason
            .Should().Contain("never finished").And.Contain("length could not be read");
    }

    // serves-spec: SPEC-004#I69 - an AVI that states no length at all is read the same way, whatever its sizes say.
    [Trait("serves-spec", "SPEC-004")]
    [Theory]
    [InlineData(null)]
    [InlineData("0.000000")]
    public async Task ProbeAsync_OfAnAviThatStatesNoLength_ReadsItsPackets(string? stated)
    {
        var runner = new PacketRunner("avi", stated, "0", """{"pts_time":"4.000000","duration_time":"0.040000"}""");

        var info = (await new MediaProbe(runner).ProbeAsync(Write("z.avi", Chunk("RIFF", 36, "AVI ", 32))))
            .Should().BeOfType<ProbeResult.ProbeSucceeded>().Which.Info;

        info.LengthFromPackets.Should().BeTrue();
        info.Duration.Should().Be(TimeSpan.FromSeconds(4.04));
    }

    // serves-spec: SPEC-004#I69 - the player's question: the length read, else null, with no ffprobe for a file that is no AVI.
    [Trait("serves-spec", "SPEC-004")]
    [Fact]
    public async Task GetReadLengthAsync_AnswersOnlyForAFileNeverFinished()
    {
        var runner = new PacketRunner("avi", "12.0", "0", """{"pts_time":"7.000000","duration_time":"0.500000"}""");
        var probe = new MediaProbe(runner);

        (await probe.GetReadLengthAsync(Write("w.wav", Chunk("RIFF", Unfilled, "WAVE", 32)))).Should().BeNull();
        (await probe.GetReadLengthAsync(Path.Combine(_dir, "no-such.avi"))).Should().BeNull();
        runner.Calls.Should().Be(0);
        (await probe.GetReadLengthAsync(Write("c.avi", Chunk("RIFF", 36, "AVI ", 32)))).Should().BeNull();
        runner.PacketReads.Should().Be(0);
        (await probe.GetReadLengthAsync(Unfinished())).Should().Be(TimeSpan.FromSeconds(7.5));

        var failing = new MediaProbe(new PacketRunner("avi", null, "0", null));
        (await failing.GetReadLengthAsync(Unfinished())).Should().BeNull();
    }

    // ---- The concat list --------------------------------------------------------------------

    // serves-spec: SPEC-003#I40 - the length goes under its own clip, after the inpoint; a clip without one gets no line.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public void RenderConcatList_StatesTheLengthUnderItsClip()
    {
        var body = JoinArgsBuilder.RenderConcatList(
            new[] { @"C:\a.avi", @"C:\b.avi" },
            new TimeSpan?[] { null, TimeSpan.FromSeconds(0.5) },
            new TimeSpan?[] { TimeSpan.FromSeconds(12.04), null });

        body.Should().Be("file 'C:\\a.avi'\nduration 12.04\nfile 'C:\\b.avi'\ninpoint 0.5\n");
    }

    private string Unfinished() => Write("u.avi", Chunk("RIFF", Unfilled, "AVI ", 32));

    private string Write(string name, params byte[][] parts)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, parts.SelectMany(p => p).ToArray());
        return path;
    }

    // A chunk as stated: its id, the size it claims, its form type, and as many bytes of body as given.
    private static byte[] Chunk(string id, uint stated, string form, int body)
    {
        var bytes = new byte[12 + body];
        Encoding.ASCII.GetBytes(id).CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), stated);
        Encoding.ASCII.GetBytes(form).CopyTo(bytes, 8);
        return bytes;
    }

    /// <summary>Answers the metadata query with one video stream, and the packet read with <c>packets</c> (null: ffprobe fails).</summary>
    private sealed class PacketRunner(string format, string? formatDuration, string startTime, string? packets) : IFfprobeRunner
    {
        public int Calls { get; private set; }

        public int PacketReads { get; private set; }

        public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
        {
            Calls++;
            if (args.ToList().Contains("-show_streams"))
            {
                var duration = formatDuration is null ? string.Empty : $"\"duration\":\"{formatDuration}\",";
                return Task.FromResult(
                    "{\"streams\":[{\"index\":0,\"codec_type\":\"video\",\"codec_name\":\"mpeg4\"}],"
                    + $"\"format\":{{\"format_name\":\"{format}\",{duration}\"start_time\":\"{startTime}\"}}}}");
            }

            PacketReads++;
            return packets switch
            {
                null => throw new FfprobeException(1, new[] { "unreadable" }),
                "not json" => Task.FromResult("not json"),
                _ => Task.FromResult("{\"packets\":[" + packets + "]}"),
            };
        }
    }
}
