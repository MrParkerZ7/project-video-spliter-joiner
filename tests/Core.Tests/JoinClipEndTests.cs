using System.Globalization;
using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using Xunit;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-394 (SPEC-003 I42) - where a Join takes a clip to end: how the probe reads the clip's last packets, and what the engine then
/// writes into the concat list and the command. No ffmpeg.
/// </summary>
[Trait("serves-spec", "SPEC-003")]
public sealed class JoinClipEndTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-t394u-" + Guid.NewGuid().ToString("N"));

    public JoinClipEndTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    // ---- where the copy ends ----------------------------------------------------------------------------------------

    /// <summary>A picture packet of stream 0 lasting 0.1 s, at byte <paramref name="pos"/>.</summary>
    private static MediaProbe.EndPacket Picture(double time, double decoded, bool hidden = false, long pos = 0) =>
        new(0, false, S(time), S(decoded), S(0.1), hidden, pos);

    private static MediaProbe.EndPacket Sound(double time, bool hidden = false) => new(1, true, S(time), S(time), S(0.1), hidden, 9);

    private static ClipEnd? EndOf(params MediaProbe.EndPacket[] packets) => MediaProbe.ClipEndOf(packets, 0);

    [Fact]
    public void HiddenPicturesStoredLast_AreCutOffBeforeTheFirstOfThem()
    {
        var end = EndOf(
            Picture(0, 0), Sound(0), Picture(0.1, 0.1), Picture(0.2, 0.2),
            Picture(0.3, 0.3, hidden: true, pos: 30), Picture(0.4, 0.4, hidden: true, pos: 40))!;

        end.PicturesEnd.Should().Be(S(0.3));
        end.CutAt.Should().Be(S(0.3) - TimeSpan.FromTicks(50));
        end.Dropped.Should().BeEmpty("none of them is read");
    }

    [Fact]
    public void ShownSoundStoredBehindThem_MovesTheCutPastThem_AndNamesEach()
    {
        var end = EndOf(
            Picture(0, 0), Picture(0.1, 0.1), Picture(0.2, 0.2),
            Picture(0.3, 0.3, hidden: true, pos: 30), Picture(0.4, 0.4, hidden: true, pos: 40), Sound(0.2))!;

        end.CutAt.Should().Be(S(0.401), "a concat stops at the first packet decoded at its cut or later");
        end.PicturesEnd.Should().Be(S(0.3));
        end.Dropped.Should().Equal(new HiddenPicture(30, S(0.3)), new HiddenPicture(40, S(0.4)));
    }

    [Fact]
    public void APictureDecodedOnTheCut_IsReadClearOfIt_AndNamed()
    {
        // The cut would fall on the second hidden picture's own printed time, which the demuxer holds a hair to one side of.
        var end = EndOf(
            Picture(0, 0), Picture(0.1, 0.1), Picture(0.2, 0.2, hidden: true, pos: 20), Sound(0.2),
            Picture(0.201, 0.201, hidden: true, pos: 21))!;

        end.CutAt.Should().Be(S(0.201) + TimeSpan.FromTicks(50));
        end.Dropped.Should().Equal(new HiddenPicture(20, S(0.2)), new HiddenPicture(21, S(0.201)));
    }

    [Fact]
    public void AHiddenPictureWithNoPosition_IsNotNamed()
    {
        var end = EndOf(Picture(0, 0), Picture(0.1, 0.1, hidden: true, pos: -1), Sound(0))!;

        end.Dropped.Should().BeEmpty();
    }

    [Fact]
    public void AHiddenPictureDecodedBeforeTheLastShownOne_Stays()
    {
        // I at 0, the hidden P at 0.3 the shown B at 0.2 is built from, then a hidden one nothing shown needs.
        var end = EndOf(
            Picture(0, 0), Picture(0.3, 0.1, hidden: true, pos: 30), Picture(0.2, 0.2), Picture(0.4, 0.3, hidden: true, pos: 40))!;

        end.PicturesEnd.Should().Be(S(0.4), "the kept hidden picture takes its time in the result");
        end.CutAt.Should().Be(S(0.3) - TimeSpan.FromTicks(50));
        end.Dropped.Should().BeEmpty();
    }

    public static TheoryData<string> Whole() => new()
    {
        "nothing hidden", "hidden only before the start", "hidden decoded before the last shown only", "every picture hidden",
    };

    [Theory]
    [MemberData(nameof(Whole))]
    public void AClipThatHidesNothingItCanLeaveOut_IsReadWhole(string what)
    {
        var packets = what switch
        {
            "nothing hidden" => new[] { Picture(0, 0), Picture(0.1, 0.1) },
            "hidden only before the start" => new[] { Picture(-0.1, -0.1, hidden: true), Picture(0, 0), Picture(0.1, 0.1) },
            "hidden decoded before the last shown only" => new[] { Picture(0, 0), Picture(0.3, 0.1, hidden: true), Picture(0.2, 0.2) },
            _ => new[] { Picture(0, 0, hidden: true), Picture(0.1, 0.1, hidden: true) },
        };

        var end = MediaProbe.ClipEndOf(packets, 0)!;

        end.CutAt.Should().BeNull();
        end.Dropped.Should().BeEmpty();
        end.PicturesEnd.Should().Be(packets.Max(p => p.Time + p.Duration));
    }

    [Fact]
    public void AFileWithNoPacketOfThePicture_SaysNothing() => EndOf(Sound(0)).Should().BeNull();

    // ---- reading the packets ----------------------------------------------------------------------------------------

    private sealed class Reads(string? tail, string? whole = null) : IFfprobeRunner
    {
        public List<IReadOnlyList<string>> Asked { get; } = new();

        public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default)
        {
            var tokens = args.ToList();
            Asked.Add(tokens);
            var answer = tokens.Contains("-read_intervals") ? tail : whole;
            return answer is { } json ? Task.FromResult(json) : throw new FfprobeException(1, new[] { "unreadable" });
        }
    }

    private static string Json(params string[] packets) => $$"""{"packets":[{{string.Join(",", packets)}}]}""";

    private static string Packet(string type, int stream, string pts, string dts, string flags, string pos) =>
        $$"""{"codec_type":"{{type}}","stream_index":{{stream}},"pts_time":"{{pts}}","dts_time":"{{dts}}","duration_time":"0.100000","flags":"{{flags}}","pos":"{{pos}}"}""";

    private string File_(string name = "clip.mp4")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "clip");
        return path;
    }

    [Fact]
    public async Task TheLastTwoSecondsAreRead_AndTheDiscardFlagSaysWhatIsHidden()
    {
        var runner = new Reads(Json(
            Packet("video", 0, "2.900000", "2.900000", "K__", "5"),
            Packet("video", 0, "4.800000", "4.800000", "___", "10"),
            Packet("video", 0, "4.900000", "4.900000", "___", "20"),
            Packet("video", 0, "5.000000", "5.000000", "_D_", "30"),
            Packet("audio", 1, "4.900000", "4.900000", "K__", "40")));

        var end = await new MediaProbe(runner).GetClipEndAsync(File_(), 0, S(5));

        end!.CutAt.Should().Be(S(5.001));
        end.Dropped.Should().Equal(new HiddenPicture(30, S(5)));
        runner.Asked.Should().ContainSingle();
        runner.Asked[0].Should().ContainInOrder("-read_intervals", "3%1000000000");
        runner.Asked[0].Should().ContainInOrder("-show_entries", "packet=codec_type,stream_index,pts_time,dts_time,duration_time,flags,pos");
    }

    // ffprobe, asked to start at zero, starts at the next keyframe.
    [Theory]
    [InlineData(2)]
    [InlineData(1.5)]
    public async Task AClipNoLongerThanTheWindow_IsReadWhole(double end)
    {
        var runner = new Reads(null, Json(Packet("video", 0, "1.000000", "1.000000", "K__", "10")));

        (await new MediaProbe(runner).GetClipEndAsync(File_(), 0, S(end)))!.PicturesEnd.Should().Be(S(1.1));

        runner.Asked.Should().ContainSingle().Which.Should().NotContain("-read_intervals");
    }

    [Fact]
    public async Task ASeekThatLandsPastTheWindow_IsNotTrusted()
    {
        var late = Packet("video", 0, "4.500000", "4.500000", "K__", "90");
        var runner = new Reads(Json(late), Json(Packet("video", 0, "0.000000", "0.000000", "K__", "10"), late));

        (await new MediaProbe(runner).GetClipEndAsync(File_(), 0, S(5))).Should().NotBeNull();

        runner.Asked.Should().HaveCount(2);
        runner.Asked[1].Should().NotContain("-read_intervals");
    }

    [Fact]
    public async Task APictureThatEndsBeforeTheWindow_IsReadFromTheWholeFile()
    {
        var sound = Packet("audio", 1, "8.000000", "8.000000", "K__", "90");
        var runner = new Reads(Json(sound), Json(Packet("video", 0, "1.000000", "1.000000", "K__", "10"), sound));

        var end = await new MediaProbe(runner).GetClipEndAsync(File_(), 0, S(8));

        end!.PicturesEnd.Should().Be(S(1.1));
        runner.Asked.Should().HaveCount(2);
        runner.Asked[1].Should().NotContain("-read_intervals");
    }

    [Fact]
    public async Task APacketWithNoPresentationTime_IsPlacedByItsDecodingTime_AndOneWithNeitherIsLeftOut()
    {
        var runner = new Reads(null, Json(
            Packet("video", 0, "0.000000", "0.000000", "K__", "10"),
            Packet("video", 0, "N/A", "0.200000", "___", "N/A"),
            Packet("video", 0, "N/A", "N/A", "___", "30")));

        var end = await new MediaProbe(runner).GetClipEndAsync(File_(), 0, S(1));

        end!.PicturesEnd.Should().Be(S(0.3));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    public async Task AFileThatCannotBeRead_SaysNothing(string? answer)
    {
        (await new MediaProbe(new Reads(answer, answer)).GetClipEndAsync(File_(), 0, S(5))).Should().BeNull();
    }

    [Fact]
    public async Task AMissingFile_IsNotRead()
    {
        var runner = new Reads(Json());

        (await new MediaProbe(runner).GetClipEndAsync(Path.Combine(_dir, "gone.mp4"), 0, S(5))).Should().BeNull();
        runner.Asked.Should().BeEmpty();
    }

    // ---- the list and the command -----------------------------------------------------------------------------------

    [Fact]
    public void TheList_StatesWhereAClipIsStoppedAndHowLongItIs()
    {
        var list = JoinArgsBuilder.RenderConcatList(
            new[] { File_("a.mp4"), File_("b.mp4") },
            new TimeSpan?[] { S(0.5), null },
            new TimeSpan?[] { S(4.5), null },
            new TimeSpan?[] { S(4.9995), null });

        list.Split('\n').Skip(1).Take(3).Should().Equal("inpoint 0.5", "outpoint 4.9995", "duration 4.5");
        list.Split('\n').Count(l => l.StartsWith("outpoint ", StringComparison.Ordinal)).Should().Be(1);
    }

    private sealed class EndProbe : IMediaProbe, IClipEndProbe, IRepeatedKeyframeProbe, IEditPiecesProbe
    {
        public string Container { get; init; } = "mov,mp4,m4a,3gp,3g2,mj2";

        public TimeSpan Start { get; init; } = TimeSpan.Zero;

        public TimeSpan Length { get; init; } = TimeSpan.FromSeconds(6);

        /// <summary>A clip's own length, by its file name; null for <see cref="Length"/>.</summary>
        public Func<string, TimeSpan?> LengthOf { get; init; } = _ => null;

        /// <summary>What the end of each clip is, by its file name.</summary>
        public Func<string, ClipEnd?> End { get; init; } = _ => null;

        public Func<string, bool> Pieced { get; init; } = _ => false;

        public List<(string Clip, TimeSpan End)> Asked { get; } = new();

        public List<string> Joints { get; } = new();

        public Task<ClipEnd?> GetClipEndAsync(string path, int videoStreamIndex, TimeSpan end, CancellationToken ct = default)
        {
            Asked.Add((Path.GetFileName(path), end));
            return Task.FromResult(End(Path.GetFileName(path)));
        }

        public bool HasSeveralPieces(string path) => Pieced(Path.GetFileName(path));

        public Task<EditPieces?> GetEditPiecesAsync(string path, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) =>
            Task.FromResult(ProbeResult.Success(new MediaInfo(
                LengthOf(Path.GetFileName(path)) ?? Length,
                Container,
                new[] { new StreamInfo(0, "h264", "video", 320, 240, "yuv420p", null, null, "1/15360", VideoDelay: 2) },
                Array.Empty<StreamInfo>(),
                StartTime: Start)));

        public Task<RepeatedKeyframe?> FindRepeatedKeyframeAsync(
            string before, int beforeStream, TimeSpan beforeEnd, string path, int stream, CancellationToken ct = default)
        {
            Joints.Add(Path.GetFileName(path));
            return Task.FromResult<RepeatedKeyframe?>(null);
        }

        public Task<TimeSpan?> FirstKeyframeTimeAsync(string path, int stream, CancellationToken ct = default) =>
            Task.FromResult<TimeSpan?>(Start);

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) =>
            throw new NotSupportedException();

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => throw new NotSupportedException();
    }

    private sealed class Writes : IFfmpegRunner
    {
        public List<string> Command { get; private set; } = new();

        public string[] List { get; private set; } = Array.Empty<string>();

        public string? FilterInFile { get; private set; }

        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            Command = args.ToList().ToList();
            List = File.ReadAllLines(Command[Command.IndexOf("-i") + 1]);
            var at = Command.IndexOf("-/bsf:v:0");
            FilterInFile = at < 0 ? null : File.ReadAllText(Command[at + 1]);
            File.WriteAllText(Command[^1], "joined");
            return Task.FromResult(new FfmpegResult(0, Array.Empty<string>()));
        }
    }

    private async Task<(Writes Run, string? Warning)> JoinAsync(IMediaProbe probe, int count)
    {
        var clips = Enumerable.Range(1, count).Select(i => File_($"clip{i}.mp4")).ToArray();
        var runner = new Writes();
        var result = await new JoinEngine(runner, probe, new ErrorLogWriter(Path.Combine(_dir, "logs")))
            .JoinAsync(new JoinRequest(clips, Path.Combine(_dir, "joined-" + Guid.NewGuid().ToString("N") + ".mp4")));
        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        return (runner, result.Warning);
    }

    /// <summary>The list's lines, each file line cut to the clip's name.</summary>
    private static string[] Lines(Writes run) =>
        run.List.Select(l => l.StartsWith("file ", StringComparison.Ordinal) ? Path.GetFileName(l.TrimEnd('\'')) : l).ToArray();

    private static string? Filter(Writes run)
    {
        var at = run.Command.IndexOf("-bsf:v:0");
        return at < 0 ? null : run.Command[at + 1];
    }

    private static ClipEnd Cut(double picturesEnd, double cutAt, params (long Position, double Time)[] dropped) =>
        new(S(picturesEnd), S(cutAt), dropped.Select(d => new HiddenPicture(d.Position, S(d.Time))).ToList());

    private static ClipEnd Uncut(double picturesEnd) => new(S(picturesEnd), null, Array.Empty<HiddenPicture>());

    [Fact]
    public async Task ACutClip_IsStoppedAtItsCut_AndTheNextOneStartsAfterItsStatedLength()
    {
        var probe = new EndProbe { End = _ => Cut(5.9, 5.95) };

        var (run, warning) = await JoinAsync(probe, 2);

        Lines(run).Should().Equal("clip1.mp4", "outpoint 5.95", "duration 6", "clip2.mp4", "outpoint 5.95");
        probe.Asked.Should().Equal(("clip1.mp4", S(6)), ("clip2.mp4", S(6)));
        probe.Joints.Should().BeEmpty("a clip with an outpoint does not end with the keyframe it would be found to");
        warning.Should().BeNull();
        Filter(run).Should().BeNull();
    }

    [Fact]
    public async Task PicturesThatRunPastTheStatedLength_AreGivenTheirOwn_CountedFromTheFilesStart()
    {
        // What an ordinary -t trim writes: the last picture ends after the length in the header.
        var probe = new EndProbe { Start = S(1.4), End = _ => Uncut(7.433) };

        var (run, _) = await JoinAsync(probe, 2);

        Lines(run).Should().Equal("clip1.mp4", "duration 6.033", "clip2.mp4");
        probe.Asked[0].End.Should().Be(S(7.4));
    }

    [Theory]
    [InlineData(6.001)] // within a rounding of the stated length
    [InlineData(5.5)] // a picture that ends before the sound
    public async Task AClipWhosePicturesEndInItsLength_IsAsItWas(double picturesEnd)
    {
        var (run, _) = await JoinAsync(new EndProbe { End = _ => Uncut(picturesEnd) }, 2);

        Lines(run).Should().Equal("clip1.mp4", "clip2.mp4");
    }

    [Fact]
    public async Task HiddenPicturesThatAreRead_AreLeftOutByTheirPositions_WhereTheyLandInTheResult()
    {
        var probe = new EndProbe { End = name => name == "clip2.mp4" ? Cut(3, 3.2, (100, 3.0), (200, 3.1)) : null };

        var (run, _) = await JoinAsync(probe, 2);

        // Clip 2 starts after clip 1's 6 s. The pictures are looked for one at a time, each at its own time.
        Filter(run).Should().Be(
            @"noise=drop=if(if(lt(ld(0)\,1)\,eq(pos\,100)*between((pts-startpts)*tb\,8.75\,9.25)"
            + @"\,if(lt(ld(0)\,2)\,eq(pos\,200)*between((pts-startpts)*tb\,8.85\,9.35)\,0))\,st(0\,ld(0)+1))");
        run.Command.Should().ContainInOrder("-c", "copy", "-bsf:v:0");
        JoinArgsBuilder.SatisfiesCopyInvariant(run.Command).Should().BeTrue();
    }

    [Fact]
    public async Task OneClip_IsStoppedAtItsCutToo_AndStatesNoLength()
    {
        var probe = new EndProbe { End = _ => Cut(5, 5.1, (100, 5.05)) };

        var (run, _) = await JoinAsync(probe, 1);

        Lines(run).Should().Equal("clip1.mp4", "outpoint 5.1");
        Filter(run).Should().Be(@"noise=drop=if(if(lt(ld(0)\,1)\,eq(pos\,100)*between((pts-startpts)*tb\,4.8\,5.3)\,0)\,st(0\,ld(0)+1))");
    }

    [Fact]
    public async Task AShortClip_IsLookedInMoreNarrowly_SinceACopyOfItHoldsTheSamePositionsOneLengthAway()
    {
        var probe = new EndProbe { Length = S(0.2), End = name => name == "clip1.mp4" ? Cut(0.2, 0.3, (100, 0.25)) : null };

        var (run, _) = await JoinAsync(probe, 2);

        Filter(run).Should().Contain(@"eq(pos\,100)*between((pts-startpts)*tb\,0.15\,0.35)");
    }

    [Fact]
    public async Task AClipBesideAShortOne_IsLookedInAsNarrowly_SinceTheShortOneCanHoldTheSamePositions()
    {
        var probe = new EndProbe
        {
            LengthOf = name => name == "clip1.mp4" ? S(0.2) : null,
            End = name => name == "clip2.mp4" ? Cut(3, 3.2, (100, 3.0)) : null,
        };

        var (run, _) = await JoinAsync(probe, 2);

        // Clip 2 starts 0.2 s in: the picture lands at 3.2 s, looked for 0.1 s to either side.
        Filter(run).Should().Contain(@"eq(pos\,100)*between((pts-startpts)*tb\,3.1\,3.3)");
    }

    /// <summary>The most terms one sum of the filter holds, and the deepest its brackets go.</summary>
    private static (int Abreast, int Deep) Shape(string filter)
    {
        var sums = new Stack<int>();
        sums.Push(1);
        var (abreast, deep) = (1, 0);
        foreach (var at in filter)
        {
            if (at == '(')
            {
                sums.Push(1);
                deep = Math.Max(deep, sums.Count);
            }
            else if (at == ')')
            {
                sums.Pop();
            }
            else if (at == '+')
            {
                var terms = sums.Pop() + 1;
                sums.Push(terms);
                abreast = Math.Max(abreast, terms);
            }
        }

        sums.Should().ContainSingle("every bracket is closed");
        return (abreast, deep);
    }

    [Fact]
    public void ManyHiddenPictures_AreLookedUpByNumber_SoNeitherTheParserNorAPacketPaysForTheirCount()
    {
        var many = Enumerable.Range(1, 5000).Select(i => new LeftOutPicture(i, S(i), S(0.25))).ToList();

        var filter = JoinArgsBuilder.DropFilter(null, many)!;

        System.Text.RegularExpressions.Regex.Matches(filter, @"eq\(pos").Count.Should().Be(5000);
        Shape(filter).Deep.Should().BeLessThan(40, "a search of halves, not a chain");
        filter.Should().EndWith(@"\,st(0\,ld(0)+1))");
    }

    [Fact]
    public void ManyRepeatedPictures_AreSummedInBrackets_SinceFfmpegRefusesALongChain()
    {
        var many = Enumerable.Range(1, 500).Select(i => new RepeatedPicture(i, S(i), S(0.25))).ToList();

        var filter = JoinArgsBuilder.DropFilter(many, null)!;

        System.Text.RegularExpressions.Regex.Matches(filter, @"eq\(pos").Count.Should().Be(500);
        Shape(filter).Abreast.Should().BeLessThanOrEqualTo(32);
    }

    private sealed class Fails : IFfmpegRunner
    {
        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default) =>
            Task.FromResult(new FfmpegResult(1, new[] { "failed" }));
    }

    [Fact]
    public async Task AFailedRunThatReadItsFilterFromAFile_LogsTheFilter()
    {
        var dropped = Enumerable.Range(1, 400).Select(i => ((long)i, 5 + (i / 1000.0))).ToArray();
        var clip = File_("clip1.mp4");

        var result = await new JoinEngine(new Fails(), new EndProbe { End = _ => Cut(5, 5.6, dropped) },
                new ErrorLogWriter(Path.Combine(_dir, "logs")))
            .JoinAsync(new JoinRequest(new[] { clip }, Path.Combine(_dir, "failed.mp4")));

        result.Success.Should().BeFalse();
        File.ReadAllText(result.LogFilePath!).Should().Contain("noise=drop=").And.Contain(@"eq(pos\,400)");
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(400, true)]
    public async Task AFilterTooLongForACommandLine_IsReadFromAFile_WhichGoesAfterwards(int pictures, bool fromFile)
    {
        var dropped = Enumerable.Range(1, pictures).Select(i => ((long)i, 5 + (i / 1000.0))).ToArray();
        var probe = new EndProbe { End = _ => Cut(5, 5.6, dropped) };

        var (run, _) = await JoinAsync(probe, 1);

        if (fromFile)
        {
            run.Command.Should().NotContain("-bsf:v:0").And.Contain("-/bsf:v:0");
            var file = run.Command[run.Command.IndexOf("-/bsf:v:0") + 1];
            run.FilterInFile.Should().StartWith("noise=drop=").And.Contain(@"eq(pos\,400)");
            File.Exists(file).Should().BeFalse("the join leaves no working file");
            JoinArgsBuilder.SatisfiesCopyInvariant(run.Command).Should().BeTrue();
        }
        else
        {
            Filter(run).Should().StartWith("noise=drop=if(");
            run.FilterInFile.Should().BeNull();
        }
    }

    [Theory]
    [InlineData(1, "Clip 1 is put together from pieces of its video. The joined file may show what the clip hides between and "
        + "after them, with broken pictures there.")]
    [InlineData(2, "Clips 1 and 2 are put together from pieces of their videos. The joined file may show what the clips hide "
        + "between and after them, with broken pictures there.")]
    public async Task AClipPutTogetherFromPieces_IsNotAskedWhereItEnds_AndIsNamed(int pieced, string note)
    {
        var probe = new EndProbe
        {
            Pieced = name => name == "clip1.mp4" || pieced == 2,
            End = _ => Uncut(5),
        };

        var (run, warning) = await JoinAsync(probe, 2);

        warning.Should().Be(note);
        probe.Asked.Select(a => a.Clip).Should().Equal(pieced == 2 ? Array.Empty<string>() : new[] { "clip2.mp4" });
        Lines(run).Should().Equal("clip1.mp4", "clip2.mp4");
    }

    [Theory]
    [InlineData("matroska,webm")]
    [InlineData("mpegts")]
    [InlineData("avi")]
    public async Task OtherContainers_HaveNoEditList_AndAreNotAsked(string container)
    {
        var probe = new EndProbe { Container = container, End = _ => Cut(5, 5) };

        var (run, _) = await JoinAsync(probe, 2);

        probe.Asked.Should().BeEmpty();
        Lines(run).Should().Equal("clip1.mp4", "clip2.mp4");
    }

    [Fact]
    public async Task AnEndThatCannotBeSaid_LeavesTheListAsItWas()
    {
        var probe = new EndProbe();

        var (run, _) = await JoinAsync(probe, 2);

        probe.Asked.Should().HaveCount(2);
        Lines(run).Should().Equal("clip1.mp4", "clip2.mp4");
        probe.Joints.Should().Equal(new[] { "clip2.mp4" }, "a clip with no outpoint is asked about its joint as before");
    }
}
