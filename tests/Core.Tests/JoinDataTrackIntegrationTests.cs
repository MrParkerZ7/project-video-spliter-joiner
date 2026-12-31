using System.Buffers.Binary;
using System.Text;
using FluentAssertions;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using VideoSplitJoiner.Core.Media;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-353: a MOV or MP4 with a data track no codec is known for (a camera's timecode, an iPhone's metadata) could not be
/// joined at all: the concat demuxer calls the track unknown and ffmpeg stops with "Cannot map stream".
/// </summary>
public sealed class JoinDataTrackIntegrationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _dir;

    public JoinDataTrackIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
        _dir = Path.Combine(Path.GetTempPath(), "vsj-t353-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private void RequireBinaries()
    {
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
    }

    private static FfmpegBinaryLocator Locator() => new(
        ffmpegOverride: FfmpegTestBinaries.Ffmpeg, ffprobeOverride: FfmpegTestBinaries.Ffprobe);

    private string In(string name) => Path.Combine(_dir, name);

    private static async Task MakeAsync(FfmpegArgs args)
    {
        var run = await new FfmpegRunner(Locator()).RunAsync(args);
        run.ExitCode.Should().Be(0, run.StdErrText);
    }

    /// <summary>3 s of picture and sound, with a <c>tmcd</c> track that starts at <paramref name="hour"/> o'clock.</summary>
    private async Task<string> TimecodedAsync(int hour, string extension)
    {
        var path = In($"clip{hour}{extension}");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=3:size=320x240:rate=30")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=3")
            .Raw("-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-timecode", $"0{hour}:00:00:00")
            .Output(path));
        return path;
    }

    /// <summary>The timecode track renamed to an iPhone's kind of metadata track, which ffmpeg cannot write itself.</summary>
    internal static void TurnIntoMetadataTrack(string path) => RenameTimecodeTrack(path, "mebx");

    /// <summary>The timecode track renamed: <c>mebx</c> ffmpeg knows no codec for, <c>gpmd</c> (a GoPro's) it does.</summary>
    private static void RenameTimecodeTrack(string path, string entry)
    {
        var bytes = File.ReadAllBytes(path);
        var renamed = 0;
        for (var i = 0; i + 20 <= bytes.Length; i++)
        {
            var box = Encoding.ASCII.GetString(bytes, i, 4);
            var at = box == "stsd" ? i + 16 : box == "hdlr" ? i + 12 : -1;
            if (at >= 0 && Encoding.ASCII.GetString(bytes, at, 4) == "tmcd")
            {
                Encoding.ASCII.GetBytes(box == "stsd" ? entry : "meta").CopyTo(bytes, at);
                renamed++;
            }
        }

        renamed.Should().Be(2, "the sample entry and the handler");
        File.WriteAllBytes(path, bytes);
    }

    private static async Task<int> PacketCountAsync(string path, string selector) =>
        (await SmartCutJointTiming.PacketsAsync(path, selector)).Count;

    private async Task<JoinResult> JoinAsync(string[] clips, string output) =>
        await new JoinEngine(
            new FfmpegRunner(Locator()), new MediaProbe(new FfprobeRunner(Locator())), new ErrorLogWriter(In("logs")))
            .JoinAsync(new JoinRequest(clips, In(output)));

    // serves-spec: SPEC-003#I35 - the repro, written first: every picture and sound packet of both clips is in the result, and
    // the result names the clips whose data track was not copied.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mov", ".mov", false)]
    [InlineData(".mp4", ".mp4", false)]
    [InlineData(".mov", ".mkv", false)]
    [InlineData(".mov", ".mov", true)]
    public async Task Clips_with_a_data_track_of_no_known_codec_join(string source, string output, bool metadata)
    {
        RequireBinaries();
        var clips = new[] { await TimecodedAsync(1, source), await TimecodedAsync(2, source) };
        if (metadata)
        {
            Array.ForEach(clips, TurnIntoMetadataTrack);
        }

        var result = await JoinAsync(clips, "joined" + output);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        foreach (var selector in new[] { "v:0", "a:0" })
        {
            var each = await PacketCountAsync(clips[0], selector) + await PacketCountAsync(clips[1], selector);
            (await PacketCountAsync(result.OutputPath!, selector)).Should().Be(each, selector);
        }

        result.Warning.Should().Contain("data tracks of clips 1 and 2");
    }

    /// <summary>
    /// 3 s of picture and sound as <see cref="TimecodedAsync"/> makes them, with no timecode, and one track more: <c>a</c> a second
    /// sound, <c>s</c> a subtitle, <c>t</c> a subtitle with a timecode track after it.
    /// </summary>
    private async Task<string> WithASpareTrackAsync(char spare, string extension)
    {
        var plain = In($"plain-{spare}{extension}");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=3:size=320x240:rate=30")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=3")
            .Raw("-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac")
            .Output(plain));
        var path = In($"spare-{spare}{extension}");
        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(plain);
        if (spare is 's' or 't')
        {
            await File.WriteAllTextAsync(In("words.srt"), "1\n00:00:00,100 --> 00:00:01,500\nhello\n");
            args.Input(In("words.srt")).Raw("-map", "0", "-map", "1", "-c:v", "copy", "-c:a", "copy", "-c:s", "mov_text");
            if (spare == 't')
            {
                args.Raw("-timecode", "02:00:00:00");
            }
        }
        else
        {
            args.Raw("-map", "0:v", "-map", "0:a", "-map", "0:a", "-c", "copy");
        }

        await MakeAsync(args.Output(path));
        return path;
    }

    // serves-spec: SPEC-003 - T-388 review: clip 1's data track is left out, but ffmpeg took a later clip's track into its place while
    // it read ahead: the join failed with ffmpeg's error, or wrote a second sound into a subtitle track and reported it done.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("a")]
    [InlineData("s")]
    [InlineData("sa")]
    [InlineData("t")]
    public async Task A_later_clips_track_at_the_place_of_clip_ones_data_track_is_left_out(string spares)
    {
        RequireBinaries();
        var clips = new List<string> { await TimecodedAsync(1, ".mov") };
        foreach (var spare in spares)
        {
            clips.Add(await WithASpareTrackAsync(spare, ".mov"));
        }

        var result = await JoinAsync(clips.ToArray(), "joined.mov");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        foreach (var selector in new[] { "v:0", "a:0" })
        {
            var each = 0;
            foreach (var clip in clips)
            {
                each += await PacketCountAsync(clip, selector);
            }

            (await PacketCountAsync(result.OutputPath!, selector)).Should().Be(each, selector);
        }

        (await PacketCountAsync(result.OutputPath!, "a:1")).Should().Be(0);
        (await PacketCountAsync(result.OutputPath!, "s")).Should().Be(0);
        result.Warning.Should().Contain("Only clip 1's tracks were kept");
    }

    // serves-spec: SPEC-003#I35 - a later clip's timecode at the place of clip 1's subtitle was written into the subtitle
    // track, which then did not decode, and the join reported it done. Refused, with or without a timecode in clip 1.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData('t')]
    [InlineData('s')]
    public async Task A_later_clips_data_track_at_the_place_of_clip_ones_subtitle_is_refused(char first)
    {
        RequireBinaries();
        var clips = new[] { await WithASpareTrackAsync(first, ".mov"), await TimecodedAsync(1, ".mov") };

        var result = await JoinAsync(clips, "joined.mov");

        result.Success.Should().BeFalse("the timecode would be written into the subtitle track");
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("track_layout");
        mismatch.Detail.Should().StartWith("Clip 2 has a data track");
        Directory.GetFiles(_dir, "joined*").Should().BeEmpty("nothing is written");
    }

    // serves-spec: SPEC-003#I35 - clips that hold their subtitle and timecode in the same places join, every cue readable.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Clips_with_a_subtitle_and_a_timecode_join_with_every_cue()
    {
        RequireBinaries();
        var clip = await WithASpareTrackAsync('t', ".mov");

        var result = await JoinAsync(new[] { clip, clip }, "joined.mov");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(result.OutputPath!)
            .Raw("-map", "0:s:0").Output(In("cues.srt")));
        (await File.ReadAllLinesAsync(In("cues.srt"))).Count(line => line == "hello").Should().Be(2);
        result.Warning.Should().Contain("data tracks of clips 1 and 2");
    }

    /// <summary>The length the file's own header states (<c>mvhd</c>), which players show; ffprobe's is taken from the tracks.</summary>
    private static double HeaderSeconds(string path)
    {
        var bytes = File.ReadAllBytes(path).AsSpan();
        var box = bytes[(bytes.LastIndexOf("mvhd"u8) + 4)..];
        var wide = box[0] == 1;
        var scale = BinaryPrimitives.ReadUInt32BigEndian(box[(wide ? 20 : 12)..]);
        var duration = wide ? BinaryPrimitives.ReadUInt64BigEndian(box[24..]) : BinaryPrimitives.ReadUInt32BigEndian(box[16..]);
        return (double)duration / scale;
    }

    private static async Task<int> DataPacketCountAsync(string path) => await PacketCountAsync(path, "d");

    /// <summary>3 s of picture and sound with two chapters, which an MP4 keeps in a text track of its own.</summary>
    private async Task<string> ChapteredAsync()
    {
        var path = In("chaptered.mp4");
        await File.WriteAllTextAsync(In("chapters.txt"), ";FFMETADATA1\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=1500\ntitle=one\n"
            + "[CHAPTER]\nTIMEBASE=1/1000\nSTART=1500\nEND=3000\ntitle=two\n");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=3:size=320x240:rate=30")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=3")
            .Input(In("chapters.txt"))
            .Raw("-map", "0", "-map", "1", "-map_chapters", "2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac")
            .Output(path));
        return path;
    }

    /// <summary>3 s of picture and sound with a cover picture stored after them.</summary>
    private async Task<string> CoveredAsync()
    {
        var path = In("covered.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=size=160x120").Raw("-frames:v", "1").Output(In("cover.jpg")));
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=3:size=320x240:rate=30")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=3")
            .Input(In("cover.jpg"))
            .Raw("-map", "0", "-map", "1", "-map", "2", "-c:v:0", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac")
            .Raw("-c:v:1", "copy", "-disposition:v:1", "attached_pic")
            .Output(path));
        return path;
    }

    // serves-spec: SPEC-003#I35 - a later clip's timecode written into clip 1's chapter track, cover picture or GoPro data track
    // kept its own clock there, and the joined file's header stated many times its length. Clip 1's track is not copied.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("chapters", null)]
    [InlineData("cover", "Clip 1's cover picture was not copied")]
    [InlineData("gpmd", "The data track that clip 1 has was not copied from any clip")]
    public async Task A_track_of_clip_ones_that_a_later_clips_data_track_would_be_written_into_is_left_out(string kind, string? said)
    {
        RequireBinaries();
        string first;
        if (kind == "gpmd")
        {
            first = await TimecodedAsync(1, ".mp4");
            RenameTimecodeTrack(first, "gpmd");
        }
        else
        {
            first = kind == "chapters" ? await ChapteredAsync() : await CoveredAsync();
        }

        var second = await TimecodedAsync(2, ".mp4");

        var result = await JoinAsync(new[] { first, second }, "joined.mp4");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        HeaderSeconds(result.OutputPath!).Should().BeApproximately(6, 0.3);
        foreach (var selector in new[] { "v:0", "a:0" })
        {
            var each = await PacketCountAsync(first, selector) + await PacketCountAsync(second, selector);
            (await PacketCountAsync(result.OutputPath!, selector)).Should().Be(each, selector);
        }

        (await DataPacketCountAsync(result.OutputPath!)).Should().Be(0);
        (await PacketCountAsync(result.OutputPath!, "v:1")).Should().Be(0);
        result.Warning.Should().Contain("data tracks of clip");
        if (said is null)
        {
            result.Warning.Should().NotContain("Clip 1's").And.NotContain("clip 1 has was not copied");
        }
        else
        {
            result.Warning.Should().Contain(said);
        }
    }

    // serves-spec: SPEC-003#I35 - a later clip with a sound track fewer is not out of place: the timecode in clip 1 changes nothing.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_later_clip_with_fewer_sound_tracks_joins_a_timecoded_first_clip()
    {
        RequireBinaries();
        var twoSounds = await WithASpareTrackAsync('a', ".mov"); // made from plain-a.mov, which has the one sound
        var first = In("two-sounds-timecode.mov");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(twoSounds)
            .Raw("-map", "0", "-c", "copy", "-timecode", "01:00:00:00").Output(first));
        var second = In("plain-a.mov");

        var result = await JoinAsync(new[] { first, second }, "joined.mov");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        (await PacketCountAsync(result.OutputPath!, "v:0")).Should()
            .Be(await PacketCountAsync(first, "v:0") + await PacketCountAsync(second, "v:0"));
        (await PacketCountAsync(result.OutputPath!, "a:0")).Should()
            .Be(await PacketCountAsync(first, "a:0") + await PacketCountAsync(second, "a:0"));
        (await PacketCountAsync(result.OutputPath!, "a:1")).Should().Be(await PacketCountAsync(first, "a:1"));
    }

    // serves-spec: SPEC-003#I35 - which of clip 1's tracks are copied where a later clip's data track would be written into one,
    // or could be taken into the output past them.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a c", "v a d", "joined.mp4", "0:0 0:1", null)]
    [InlineData("v a g", "v a d", "joined.mp4", "0:0 0:1", "The data track that clip 1 has was not copied from any clip")]
    [InlineData("v a p", "v a d", "joined.mp4", "0:0 0:1", "Clip 1's cover picture was not copied")]
    [InlineData("v a p g", "v a d d", "joined.mp4", "0:0 0:1", "Clip 1's cover picture was not copied: ")]
    [InlineData("v a p g", "v a d d", "joined.mp4", "0:0 0:1", "it. The data track that clip 1 has")]
    [InlineData("v a d", "v a d g", "joined.mp4", "0:0 0:1", "Only clip 1's tracks were kept")]
    // an MP4's subtitle past clip 1's last track stops a Matroska join, and is kept by an MP4 one
    [InlineData("v a d", "v a d m", "joined.mkv", "0:0 0:1", "Only clip 1's tracks were kept")]
    [InlineData("v a d", "v a d m", "joined.mp4", "0", null)]
    public async Task Only_the_tracks_of_clip_one_that_can_be_copied_cleanly_are(
        string first, string second, string output, string maps, string? said)
    {
        var clips = new[] { In("a.mp4"), In("b.mp4") };
        Array.ForEach(clips, clip => File.WriteAllText(clip, "clip"));
        var run = new ArgsRecorder();
        var probe = new LayoutProbe(path => Layout(path.EndsWith("a.mp4", StringComparison.Ordinal) ? first : second));

        var result = await new JoinEngine(run, probe, new ErrorLogWriter(In("logs")))
            .JoinAsync(new JoinRequest(clips, In(output)));

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        run.Args.Where((_, i) => i > 0 && run.Args[i - 1] == "-map").Should().Equal(maps.Split(' '));
        if (said is null)
        {
            result.Warning.Should().NotContain("Clip 1's").And.NotContain("Only clip 1's").And.NotContain("clip 1 has");
        }
        else
        {
            result.Warning.Should().Contain(said);
        }
    }

    // serves-spec: SPEC-003#I35 - clips with no such track get the command they got.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public void The_command_without_a_data_track_is_unchanged()
    {
        JoinArgsBuilder.ConcatCopy("list.txt", "out.mp4").ToList().Should().Equal(
            "-hide_banner", "-nostdin", "-y", "-f", "concat", "-safe", "0", "-i", "list.txt", "-map", "0", "-c", "copy", "out.mp4");
        JoinArgsBuilder.ConcatCopy("list.txt", "out.mp4", ignoreUnknown: true).ToList().Should().Equal(
            "-hide_banner", "-nostdin", "-y", "-f", "concat", "-safe", "0", "-i", "list.txt", "-map", "0", "-ignore_unknown", "-c", "copy", "out.mp4");
    }

    // serves-spec: SPEC-003#I35 - the positions of picture and sound, which are all the concat demuxer matches clips by.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    // first clip v,a,data: ignored, and a second clip without the data track is in step
    [InlineData("v a d", "v a", true, null, "clip 1")]
    [InlineData("v a d", "v a d", true, null, "clips 1 and 2")]
    // only a later clip has one: the first clip's tracks have no unknown one, so the command stays
    [InlineData("v a", "v a d", false, null, "clip 2")]
    // T-388: a second sound where the first clip has its data track is to spare, and is not refused
    [InlineData("v a d", "v a a", true, null, "clip 1")]
    // a sound track of no known codec, or a subtitle, is never left out quietly
    [InlineData("v a d u", "v a d u", false, null, null)]
    [InlineData("v a d s", "v a d s", false, null, null)]
    // sound in another position is refused, in either order
    [InlineData("v d a", "v a", null, "Clip 2", null)]
    [InlineData("v a", "v d a", null, "Clip 2", null)]
    // a later clip's data track where the first clip has a subtitle, or a data track ffmpeg knows, would be written into it
    [InlineData("v a t d", "v a d", null, "Clip 2 has a data track (a timecode or a camera's metadata) where clip 1 has its subtitle", null)]
    [InlineData("v a t", "v a d", null, "Clip 2", null)]
    [InlineData("v a a d", "v a d", null, "Clip 2 has a data track (a timecode or a camera's metadata) where clip 1 has its sound", null)]
    [InlineData("v a v", "v a d", null, "Clip 2 has a data track (a timecode or a camera's metadata) where clip 1 has its video", null)]
    [InlineData("v a a t", "v a d d", null, "Clip 2 has a data track (a timecode or a camera's metadata) where clip 1 has its sound or subtitle", null)]
    // the same places, a data track past the first clip's last one, or a sound track fewer, join
    [InlineData("v a t d", "v a t d", true, null, "clips 1 and 2")]
    [InlineData("v a t", "v a t d", false, null, "clip 2")]
    [InlineData("v a a d", "v a", true, null, "clip 1")]
    public async Task Tracks_of_no_known_codec_are_left_out_only_where_nothing_else_goes(
        string first, string second, bool? ignores, string? refused, string? named)
    {
        var clips = new[] { In("a.mp4"), In("b.mp4") };
        Array.ForEach(clips, clip => File.WriteAllText(clip, "clip"));
        var run = new ArgsRecorder();
        var probe = new LayoutProbe(path => Layout(path.EndsWith("a.mp4", StringComparison.Ordinal) ? first : second));

        var result = await new JoinEngine(run, probe, new ErrorLogWriter(In("logs")))
            .JoinAsync(new JoinRequest(clips, In("joined.mp4")));

        if (refused is not null)
        {
            result.Success.Should().BeFalse();
            var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Subject;
            mismatch.Field.Should().Be("track_layout");
            mismatch.Detail.Should().StartWith(refused);
            run.Args.Should().BeEmpty("nothing is launched");
            return;
        }

        result.Success.Should().BeTrue();
        run.Args.Contains("-ignore_unknown").Should().Be(ignores!.Value);
        if (named is not null)
        {
            result.Warning.Should().Contain($"data tracks of {named} (");
        }
    }

    // serves-spec: SPEC-003 - T-388: where later clips disagree beyond clip 1's tracks, clip 1's are copied by their places, without
    // its data track of no known codec.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Where_later_clips_disagree_beyond_clip_ones_tracks_only_clip_ones_are_copied()
    {
        var clips = new[] { In("a.mp4"), In("b.mp4"), In("c.mp4") };
        Array.ForEach(clips, clip => File.WriteAllText(clip, "clip"));
        var run = new ArgsRecorder();
        var probe = new LayoutProbe(path => Layout(Path.GetFileName(path) switch { "a.mp4" => "v a d", "b.mp4" => "v a d a", _ => "v a d d" }));

        var result = await new JoinEngine(run, probe, new ErrorLogWriter(In("logs")))
            .JoinAsync(new JoinRequest(clips, In("joined.mp4")));

        result.Success.Should().BeTrue();
        run.Args.Should().ContainInConsecutiveOrder("-map", "0:0", "-map", "0:1", "-ignore_unknown");
        run.Args.Should().NotContain("0:2");
        string.Join(" ", run.Args).Should().NotContain("-map 0 ");
        result.Warning.Should().Contain("Only clip 1's tracks were kept");
    }

    /// <summary>
    /// One letter a track: v picture, a sound, p a cover picture, d data of no known codec, s such a subtitle, u such a sound;
    /// t a subtitle, m an MP4's subtitle, g a data track and c a chapter track that ffmpeg knows.
    /// </summary>
    private static MediaInfo Layout(string tracks)
    {
        var video = new List<StreamInfo>();
        var audio = new List<StreamInfo>();
        var unreadable = new List<StreamInfo>();
        var others = new List<StreamInfo>();
        var kinds = tracks.Split(' ');
        for (var i = 0; i < kinds.Length; i++)
        {
            switch (kinds[i])
            {
                case "v":
                    video.Add(new StreamInfo(i, "h264", "video", 320, 240, "yuv420p", null, null, "1/15360"));
                    break;
                case "a":
                    audio.Add(new StreamInfo(i, "aac", "audio", null, null, null, 48000, 1, "1/48000"));
                    break;
                case "u":
                    audio.Add(new StreamInfo(i, "unknown", "audio", null, null, null, 48000, 1, "1/48000"));
                    break;
                case "p":
                    video.Add(new StreamInfo(i, "mjpeg", "video", 160, 120, "yuvj420p", null, null, "1/90000", IsCoverPicture: true));
                    break;
                case "t":
                    others.Add(new StreamInfo(i, "subrip", "subtitle", null, null, null, null, null, null));
                    break;
                case "m":
                    others.Add(new StreamInfo(i, "mov_text", "subtitle", null, null, null, null, null, null, CodecTag: "text"));
                    break;
                case "g" or "c":
                    others.Add(new StreamInfo(i, "bin_data", "data", null, null, null, null, null, null, CodecTag: kinds[i] == "g" ? "gpmd" : "text"));
                    break;
                default:
                    unreadable.Add(new StreamInfo(i, "unknown", kinds[i] == "d" ? "data" : "subtitle", null, null, null, null, null, null));
                    others.Add(unreadable[^1]);
                    break;
            }
        }

        var extras = others.Count + video.Count(v => v.IsCoverPicture);
        return new MediaInfo(TimeSpan.FromSeconds(3), "matroska,webm", video, audio, default, extras, unreadable, others);
    }

    private sealed class LayoutProbe(Func<string, MediaInfo> info) : IMediaProbe
    {
        public Task<ProbeResult> ProbeAsync(string path, CancellationToken ct = default) =>
            Task.FromResult(ProbeResult.Success(info(path)));

        public Task<IReadOnlyList<TimeSpan>> GetKeyframesAsync(string path, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public KeyframeSnap SnapToNearestKeyframe(IReadOnlyList<TimeSpan> keyframes, TimeSpan requested) =>
            throw new NotSupportedException();

        public TimeSpan AverageGop(IReadOnlyList<TimeSpan> keyframes) => throw new NotSupportedException();
    }

    private sealed class ArgsRecorder : IFfmpegRunner
    {
        public List<string> Args { get; } = new();

        public Task<FfmpegResult> RunAsync(
            FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            Args.AddRange(args.ToList());
            File.WriteAllText(Args[^1], "joined");
            return Task.FromResult(new FfmpegResult(0, Array.Empty<string>()));
        }
    }
}
