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
    /// sound, <c>v</c> a second picture, <c>s</c> a subtitle, <c>t</c> a subtitle with a timecode track after it.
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
            args.Raw("-map", "0:v", "-map", "0:a", "-map", spare == 'v' ? "0:v" : "0:a", "-c", "copy");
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
    private async Task<string> ChapteredAsync(string extension = ".mp4")
    {
        var path = In("chaptered" + extension);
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

    /// <summary>3 s of picture and sound with a GoPro's data track (<c>gpmd</c>), which ffmpeg knows.</summary>
    private async Task<string> GoProAsync()
    {
        var path = await TimecodedAsync(2, ".mp4");
        RenameTimecodeTrack(path, "gpmd");
        return path;
    }

    // serves-spec: SPEC-003#I49 - T-405, the repro, written first: a later clip's gpmd was written into clip 1's subtitle
    // track, which then did not decode (invalid UTF-8), and the join reported it done.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mp4")]
    [InlineData(".mov")]
    public async Task A_later_clips_known_data_track_at_the_place_of_clip_ones_subtitle_is_refused(string output)
    {
        RequireBinaries();
        var clips = new[] { await WithASpareTrackAsync('s', ".mp4"), await GoProAsync() };

        var result = await JoinAsync(clips, "joined" + output);

        result.Success.Should().BeFalse("the GoPro's data would be written into the subtitle track");
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("track_layout");
        mismatch.Detail.Should().StartWith("Clip 2 has a data track").And.Contain("its subtitle track");
        Directory.GetFiles(_dir, "joined*").Should().BeEmpty("nothing is written");
    }

    // serves-spec: SPEC-003#I49 - T-405: the same gpmd was written into clip 1's cover picture (a frame that did not
    // decode) or, as the ticket found before T-404, into its chapter track. Neither takes a packet now.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("cover", "Clip 1's cover picture was not copied")]
    [InlineData("chapters", "Only clip 1's tracks were kept")]
    public async Task A_later_clips_known_data_track_is_not_written_into_clip_ones_cover_or_chapter_track(string kind, string said)
    {
        RequireBinaries();
        var first = kind == "cover" ? await CoveredAsync() : await ChapteredAsync();
        var second = await GoProAsync();

        var result = await JoinAsync(new[] { first, second }, "joined.mp4");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        foreach (var selector in new[] { "v:0", "a:0" })
        {
            var each = await PacketCountAsync(first, selector) + await PacketCountAsync(second, selector);
            (await PacketCountAsync(result.OutputPath!, selector)).Should().Be(each, selector);
        }

        (await DataPacketCountAsync(result.OutputPath!)).Should().Be(0);
        (await PacketCountAsync(result.OutputPath!, "v:1")).Should().Be(0);
        HeaderSeconds(result.OutputPath!).Should().BeApproximately(6, 0.3);
        result.Warning.Should().Contain(said);
        if (kind == "cover")
        {
            result.Warning.Should().Contain("data tracks of clip 2 (");
        }
    }

    // serves-spec: SPEC-003#I49 - two data tracks of one kind are joined as before.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Two_GoPro_data_tracks_are_joined_with_every_packet()
    {
        RequireBinaries();
        var clip = await GoProAsync();

        var result = await JoinAsync(new[] { clip, clip }, "joined.mp4");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        (await DataPacketCountAsync(result.OutputPath!)).Should().Be(2 * await DataPacketCountAsync(clip));
        HeaderSeconds(result.OutputPath!).Should().BeApproximately(6, 0.3);
        result.Warning.Should().BeNull();
    }

    /// <summary>
    /// The GoPro clip again with its data track counting in <paramref name="steps"/> a second, still 3 s long: the track's scale,
    /// length and one sample's length are restated.
    /// </summary>
    private async Task<string> GoProCountingInAsync(uint steps)
    {
        var bytes = File.ReadAllBytes(await GoProAsync());
        var header = bytes.AsSpan().LastIndexOf("mdhd"u8); // the data track is the last
        var samples = bytes.AsSpan().LastIndexOf("stts"u8);
        bytes[header + 4].Should().Be(0, "32-bit times");
        BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(samples + 8)).Should().Be(1, "one run of samples");
        BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(samples + 12)).Should().Be(1, "of one sample");
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(header + 16), steps);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(header + 20), 3 * steps);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(samples + 16), 3 * steps);
        var path = In($"gopro-{steps}.mp4");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    // serves-spec: SPEC-003#I49 - T-440, the repro, written first: a later clip's subtitle or cover picture was written into clip
    // 1's GoPro data track, or its own gpmd at the times of other steps, and the file's header could state many times its length.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("subtitle", "a later clip's subtitle would have been written into it", "Only clip 1's tracks were kept")]
    [InlineData("subtitle in the same steps", "a later clip's subtitle would have been written into it", "Only clip 1's tracks were kept")]
    [InlineData("cover", "a later clip's cover picture would have been written into it", "Only clip 1's tracks were kept")]
    [InlineData("later counts in 1000", "a later clip's data track counts its time in other steps", "data tracks of clip 2 (")]
    [InlineData("first counts in 1000", "a later clip's data track counts its time in other steps", "data tracks of clip 2 (")]
    public async Task Nothing_but_its_own_is_written_into_clip_ones_GoPro_data_track(string kind, string said, string alsoSaid)
    {
        RequireBinaries();
        var (first, second) = kind switch
        {
            "subtitle" => (await GoProAsync(), await WithASpareTrackAsync('s', ".mp4")),
            "subtitle in the same steps" => (await GoProCountingInAsync(1_000_000), await WithASpareTrackAsync('s', ".mp4")),
            "cover" => (await GoProAsync(), await CoveredAsync()),
            "later counts in 1000" => (await GoProAsync(), await GoProCountingInAsync(1000)),
            _ => (await GoProCountingInAsync(1000), await GoProAsync()),
        };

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
        (await PacketCountAsync(result.OutputPath!, "s")).Should().Be(0);
        result.Warning.Should().Contain("The data track that clip 1 has was not copied from any clip: " + said + ".")
            .And.Contain(alsoSaid);
    }

    // serves-spec: SPEC-003#I49 - T-440: two gpmd tracks that count in the same steps join, whatever those steps are.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task Two_GoPro_data_tracks_that_count_in_1000_are_joined_with_every_packet()
    {
        RequireBinaries();
        var clip = await GoProCountingInAsync(1000);

        var result = await JoinAsync(new[] { clip, clip }, "joined.mp4");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        (await DataPacketCountAsync(result.OutputPath!)).Should().Be(2 * await DataPacketCountAsync(clip));
        HeaderSeconds(result.OutputPath!).Should().BeApproximately(6, 0.3);
        result.Warning.Should().BeNull();
    }

    // serves-spec: SPEC-003#I52 - T-443, the repro, written first: two GoPro clips into .mkv stopped with ffmpeg's "Only audio,
    // video, and subtitles are supported for Matroska", and into .m4v and the others here with its error for that muxer. The
    // join is refused before ffmpeg, and each output name the refusal gives keeps every packet of the camera's data.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mkv")]
    [InlineData(".mka")]
    [InlineData(".m4v")]
    [InlineData(".m4a")]
    [InlineData(".m4b")]
    [InlineData(".3gp")]
    [InlineData(".3g2")]
    [InlineData(".f4v")]
    [InlineData(".flv")]
    [InlineData(".m2ts")]
    public async Task GoPro_clips_are_refused_into_a_file_that_takes_no_data_and_the_named_outputs_keep_it(string output)
    {
        RequireBinaries();
        var clip = await GoProAsync();
        var clips = new[] { clip, clip };

        var refused = await JoinAsync(clips, "joined" + output);

        refused.Success.Should().BeFalse();
        var mismatch = refused.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("data_track", mismatch.Detail);
        mismatch.Detail.Should().Contain($"ending in {output} cannot").And.Contain("ending in .mp4 or .mov");
        refused.LogFilePath.Should().BeNull("ffmpeg was not run");
        Directory.GetFiles(_dir, "joined*").Should().BeEmpty("nothing is written");

        foreach (var named in new[] { ".mp4", ".mov" })
        {
            var result = await JoinAsync(clips, "joined" + named);

            result.Success.Should().BeTrue(
                string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
            (await DataPacketCountAsync(result.OutputPath!)).Should().Be(2 * await DataPacketCountAsync(clip), named);
        }
    }

    // serves-spec: SPEC-003#I52 - a camera writes a timecode track beside its data: that one is left out (I35), and the data
    // still refuses .mkv and still goes whole into the .mp4 named.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_GoPro_clip_with_its_timecode_too_is_refused_into_matroska_and_the_named_mp4_keeps_its_data()
    {
        RequireBinaries();
        var clip = In("gopro-timecode.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(await GoProAsync())
            .Raw("-map", "0", "-c", "copy", "-timecode", "01:00:00:00").Output(clip));
        var probed = ((ProbeResult.ProbeSucceeded)await new MediaProbe(new FfprobeRunner(Locator())).ProbeAsync(clip)).Info;
        probed.OtherTracks!.Select(t => t.CodecName).Should().Equal(new[] { "bin_data", "unknown" }, "precondition");
        var clips = new[] { clip, clip };

        var refused = await JoinAsync(clips, "joined.mkv");

        refused.Success.Should().BeFalse();
        refused.Refusal!.Mismatches.Should().ContainSingle().Which.Field.Should().Be("data_track");

        var result = await JoinAsync(clips, "joined.mp4");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        // The MP4's own timecode track is a data track too, so the camera's is counted by its place.
        (await PacketCountAsync(result.OutputPath!, "2")).Should().Be(2 * await PacketCountAsync(clip, "2"));
    }

    /// <summary>
    /// ffmpeg writes a disc's navigation packs with empty fields, so its reader gives no packet of the track. Each pack's two
    /// halves are given the sector they sit in and times half a second apart, as a disc states them.
    /// </summary>
    internal static void FillNavigationPacks(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var (packs, sector) = (0, 0u);
        for (var i = 0; i + 6 <= bytes.Length;)
        {
            if (BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(i)) != 0x000001BF)
            {
                i++;
                continue;
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(i + 4));
            var at = i + 6;
            if (length == 980) // the presentation half
            {
                sector = (uint)(i / 2048);
                var start = 48_600u + (43_200u * (uint)packs++);
                bytes[at] = 0;
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(at + 1), sector);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(at + 0x0d), start);
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(at + 0x11), start + 43_200);
                bytes.AsSpan(at + 0x19, 4).Clear();
            }
            else if (length == 1018) // the search half
            {
                bytes[at] = 1;
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(at + 5), sector);
                bytes.AsSpan(at + 0x1d, 4).Clear();
            }

            i = at + length;
        }

        packs.Should().BePositive("the file has navigation packs");
        File.WriteAllBytes(path, bytes);
    }

    /// <summary>
    /// 3 s of picture and sound as an MPEG program stream, its pictures in the B-picture order a disc has, so some have no
    /// presentation time of their own: <c>dvd</c> writes a <c>.vob</c> with the navigation track ahead of them, <c>mpeg</c> a
    /// <c>.mpg</c> without one.
    /// </summary>
    private async Task<string> ProgramStreamAsync(string format = "dvd", string sound = "ac3")
    {
        var path = In(format == "dvd" ? "dvd.vob" : "plain.mpg");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=3:size=320x240:rate=25")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=3")
            .Raw("-c:v", "mpeg2video", "-bf", "2", "-g", "15", "-c:a", sound, "-f", format).Output(path));
        if (format == "dvd")
        {
            FillNavigationPacks(path);
            (await DataPacketCountAsync(path)).Should().BePositive("precondition: the navigation track holds packets");
            var probed = ((ProbeResult.ProbeSucceeded)await new MediaProbe(new FfprobeRunner(Locator())).ProbeAsync(path)).Info;
            probed.OtherTracks!.Select(t => (t.Type, t.CodecName)).Should().Contain(("data", "dvd_nav_packet"), "precondition");
        }

        return path;
    }

    /// <summary>Every picture of the file is shown at a time of its own.</summary>
    private static async Task NoTwoPicturesShareATimeAsync(string path)
    {
        // A program stream states a time only for some of its pictures, so its reader works the others out.
        var args = FfmpegArgs.ForFfprobe().Raw("-v", "error", "-fflags", "+genpts", "-select_streams", "v:0")
            .Raw("-show_entries", "packet=pts_time", "-print_format", "json").Input(path);
        using var json = System.Text.Json.JsonDocument.Parse(await new FfprobeRunner(Locator()).RunJsonAsync(args));
        var times = json.RootElement.GetProperty("packets").EnumerateArray()
            .Select(p => p.GetProperty("pts_time").GetString()!).ToList();
        times.Should().OnlyHaveUniqueItems();
    }

    // serves-spec: SPEC-003#I53 - T-444, the repro, written first: two .vob clips stopped with ffmpeg's "Could not find tag for
    // codec dvd_nav_packet" (.mp4, .mov) or "Invalid media type data for output stream #0" (.vob, .mpg), and .mkv and .m2ts
    // were refused though only the navigation track stood in the way.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mp4")]
    [InlineData(".mov")]
    [InlineData(".vob")]
    [InlineData(".mpg")]
    [InlineData(".mpeg")]
    [InlineData(".mkv")]
    [InlineData(".m2ts")]
    [InlineData(".avi")]
    public async Task A_dvds_clips_join_without_the_discs_navigation_track(string output)
    {
        RequireBinaries();
        var clip = await ProgramStreamAsync();
        var clips = new[] { clip, clip };

        var result = await JoinAsync(clips, "joined" + output);

        await EveryPictureAndSoundPacketAsync(result, clips);
        (await DataPacketCountAsync(result.OutputPath!)).Should().Be(0);
        result.Warning.Should().Be("The disc's navigation data (its menu and chapter points) was not copied.");
        await NoTwoPicturesShareATimeAsync(result.OutputPath!);
    }

    // serves-spec: SPEC-003#I53 - where the output takes the navigation track, it is copied as before and nothing is said.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".ts")]
    [InlineData(".mts")]
    public async Task A_dvds_clips_keep_their_navigation_track_where_the_output_takes_it(string output)
    {
        RequireBinaries();
        var clip = await ProgramStreamAsync();

        var result = await JoinAsync(new[] { clip, clip }, "joined" + output);

        await EveryPictureAndSoundPacketAsync(result, new[] { clip, clip });
        (await DataPacketCountAsync(result.OutputPath!)).Should().Be(2 * await DataPacketCountAsync(clip));
        result.Warning.Should().BeNull();
    }

    // serves-spec: SPEC-003#I55 - T-444: a DVD's LPCM sound was written into a .ts or .m2ts as data nothing reads, and the join
    // reported done; into .mp4 or .mkv ffmpeg stopped. Refused before ffmpeg, and the named output keeps every packet.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".ts")]
    [InlineData(".m2ts")]
    [InlineData(".mp4")]
    [InlineData(".mkv")]
    public async Task A_dvds_lpcm_sound_is_refused_and_the_named_output_keeps_it(string output)
    {
        RequireBinaries();
        var clip = await ProgramStreamAsync(sound: "pcm_dvd");
        var clips = new[] { clip, clip };

        var refused = await JoinAsync(clips, "joined" + output);

        refused.Success.Should().BeFalse();
        var mismatch = refused.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("dvd_track", mismatch.Detail);
        mismatch.Detail.Should().Be($"Clip 1 has DVD LPCM sound, which a file ending in {output} cannot hold. To join: give "
            + "the output a name ending in .vob or .mpg.");
        Directory.GetFiles(_dir, "joined*").Should().BeEmpty("nothing is written");

        var result = await JoinAsync(clips, "joined.vob");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        var sound = ((ProbeResult.ProbeSucceeded)await new MediaProbe(new FfprobeRunner(Locator())).ProbeAsync(result.OutputPath!)).Info
            .AudioStreams;
        sound.Select(a => a.CodecName).Should().Equal("pcm_dvd");
        (await PacketCountAsync(result.OutputPath!, "v:0")).Should().Be(2 * await PacketCountAsync(clip, "v:0"));
    }

    // serves-spec: SPEC-003#I55 - the maps and refusals for a DVD's LPCM sound (l) and subtitles (b).
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("n v a b", "joined.mov", "DVD subtitles", ".mp4, .mkv or .vob.")]
    [InlineData("n v a b", "joined.ts", "DVD subtitles", ".mp4, .mkv or .vob.")]
    [InlineData("n v a b", "joined.M2TS", "DVD subtitles", ".mp4, .mkv or .vob.")]
    [InlineData("n v a b", "joined.avi", "DVD subtitles", ".mp4, .mkv or .vob.")]
    [InlineData("n v a b", "joined.m4v", "DVD subtitles", ".mp4, .mkv or .vob.")]
    [InlineData("n v l", "joined.mov", "DVD LPCM sound", ".vob or .mpg.")]
    [InlineData("n v l", "joined.m4v", "DVD LPCM sound", ".vob or .mpg.")]
    [InlineData("n v l b", "joined.mp4", "DVD LPCM sound", ".vob or .mpg.")]
    [InlineData("n v l b", "joined.ts", "DVD LPCM sound and DVD subtitles", ".vob or .mpg.")]
    public async Task A_dvd_track_the_output_cannot_hold_is_refused_before_ffmpeg(
        string layout, string output, string held, string keeps)
    {
        var (result, run) = await JoinLayoutsAsync(output, layout, layout);

        result.Success.Should().BeFalse();
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("dvd_track", mismatch.Detail);
        mismatch.Detail.Should().StartWith($"Clip 1 has {held}, which").And.EndWith("ending in " + keeps);
        run.Args.Should().BeEmpty("nothing is launched");
    }

    // serves-spec: SPEC-003#I55 - not refused into a file that holds them.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("n v a b", "joined.mp4", "0:1 0:2 0:3")]
    [InlineData("n v a b", "joined.mkv", "0:1 0:2 0:3")]
    [InlineData("n v a b", "joined.vob", "0:1 0:2 0:3")]
    [InlineData("n v a b", "joined.MPG", "0:1 0:2 0:3")]
    [InlineData("n v l b", "joined.vob", "0:1 0:2 0:3")]
    [InlineData("n v l", "joined.mpeg", "0:1 0:2")]
    public async Task A_dvd_track_goes_into_a_file_that_holds_it(string layout, string output, string maps)
    {
        var (result, run) = await JoinLayoutsAsync(output, layout, layout);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        run.Args.Where((_, i) => i > 0 && run.Args[i - 1] == "-map").Should().Equal(maps.Split(' '));
    }

    /// <summary>Two short lines of a PGS subtitle stream, 320x240, as a <c>.sup</c> file: ffmpeg turns it into the bitmap kinds.</summary>
    private string PgsFile()
    {
        static byte[] Segment(uint time, byte kind, params byte[] data)
        {
            var segment = new byte[13 + data.Length];
            "PG"u8.CopyTo(segment);
            BinaryPrimitives.WriteUInt32BigEndian(segment.AsSpan(2), time);
            segment[10] = kind;
            BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(11), (ushort)data.Length);
            data.CopyTo(segment, 13);
            return segment;
        }

        // 320x240; one window of 64x16 at 100,180, drawn in one white colour.
        byte[] window = { 1, 0, 0, 100, 0, 180, 0, 64, 0, 16 };
        var line = new byte[] { 0, 0xC0, 64, 1, 0, 0 };
        var pixels = Enumerable.Range(0, 16).SelectMany(_ => line).ToArray();
        var picture = new byte[] { 0, 0, 0, 0xC0, 0, 0, (byte)(pixels.Length + 4), 0, 64, 0, 16 }.Concat(pixels).ToArray();

        var bytes = new List<byte>();
        var number = 0;
        foreach (var (from, to) in new[] { (45000u, 135000u), (180000u, 225000u) })
        {
            bytes.AddRange(Segment(from, 0x16, 1, 64, 0, 240, 0x10, 0, (byte)number++, 0x80, 0, 0, 1, 0, 0, 0, 0, 0, 100, 0, 180));
            bytes.AddRange(Segment(from, 0x17, window));
            bytes.AddRange(Segment(from, 0x14, 0, 0, 1, 235, 128, 128, 255));
            bytes.AddRange(Segment(from, 0x15, picture));
            bytes.AddRange(Segment(from, 0x80));
            bytes.AddRange(Segment(to, 0x16, 1, 64, 0, 240, 0x10, 0, (byte)number++, 0, 0, 0, 0));
            bytes.AddRange(Segment(to, 0x17, window));
            bytes.AddRange(Segment(to, 0x80));
        }

        var path = In("lines.sup");
        File.WriteAllBytes(path, bytes.ToArray());
        return path;
    }

    /// <summary>
    /// 3 s of picture and sound with one subtitle track of <paramref name="codec"/> (ffmpeg's encoder name; <c>copy</c> keeps the
    /// PGS); <paramref name="broadcast"/> gives the picture and sound a DVD or a broadcast has, which a program stream takes.
    /// </summary>
    private async Task<string> SubtitledAsync(
        string codec, string extension = ".mkv", bool broadcast = false, string? sound = null)
    {
        var path = In($"subtitled-{codec}{extension}");
        var bitmap = codec is "dvdsub" or "dvbsub" or "copy";
        var subtitles = bitmap ? PgsFile() : In("lines.srt");
        if (!bitmap)
        {
            File.WriteAllText(subtitles, "1\n00:00:00,500 --> 00:00:01,500\nfirst\n\n2\n00:00:02,000 --> 00:00:02,500\nsecond\n");
        }

        var args = FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=3:size=320x240:rate=25")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=3");
        if (bitmap)
        {
            args.Raw("-fix_sub_duration"); // a PGS line has no length until the next one clears it
        }

        args.Raw("-i", subtitles).Raw("-map", "0:v", "-map", "1:a", "-map", "2:s");
        args = broadcast
            ? args.Raw("-c:v", "mpeg2video", "-bf", "2", "-g", "15", "-c:a", "ac3")
            : args.Raw("-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", sound ?? "aac");
        if (sound == "pcm_bluray")
        {
            args.Raw("-ac", "2");
        }

        await MakeAsync(args.Raw("-c:s", codec).Output(path));
        (await PacketCountAsync(path, "s:0")).Should().BePositive("precondition: the clip has subtitles");
        return path;
    }

    /// <summary>The join is refused for <paramref name="output"/> with nothing written, and <paramref name="named"/> holds them.</summary>
    private async Task RefusedAndTheNamedOutputKeepsAsync(string clip, string output, string detail, string named)
    {
        var clips = new[] { clip, clip };

        var refused = await JoinAsync(clips, "joined" + output);

        refused.Success.Should().BeFalse("the subtitle would be lost in " + output);
        var mismatch = refused.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("subtitle_track", mismatch.Detail);
        mismatch.Detail.Should().Be(detail);
        Directory.GetFiles(_dir, "joined*").Should().BeEmpty("nothing is written");

        var result = await JoinAsync(clips, "joined" + named);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        (await SubtitleLineCountAsync(result.OutputPath!)).Should().Be(2 * await SubtitleLineCountAsync(clip));
    }

    /// <summary>The subtitle packets that hold something: an MP4's text track fills each pause with an empty one of 2 bytes.</summary>
    private static async Task<int> SubtitleLineCountAsync(string path)
    {
        var args = FfmpegArgs.ForFfprobe().Raw("-v", "error", "-select_streams", "s:0")
            .Raw("-show_entries", "packet=size", "-print_format", "json").Input(path);
        using var json = System.Text.Json.JsonDocument.Parse(await new FfprobeRunner(Locator()).RunJsonAsync(args));
        return json.RootElement.GetProperty("packets").EnumerateArray()
            .Count(p => int.Parse(p.GetProperty("size").GetString()!, System.Globalization.CultureInfo.InvariantCulture) > 2);
    }

    // serves-spec: SPEC-003#I59 - T-446, the repro, written first: two .mkv clips with a VobSub track joined into a .ts, .mts or
    // .m2t were reported done with the subtitle written as data nothing reads, and into .m2ts ffmpeg stopped.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".ts")]
    [InlineData(".mts")]
    [InlineData(".m2t")]
    [InlineData(".M2TS")]
    public async Task A_vobsub_subtitle_of_an_mkv_is_not_lost_in_a_transport_stream(string output)
    {
        RequireBinaries();
        var clip = await SubtitledAsync("dvdsub");

        await RefusedAndTheNamedOutputKeepsAsync(clip, output,
            $"Clip 1 has a VobSub subtitle, which a file ending in {output.ToLowerInvariant()} cannot hold. To join: give the "
            + "output a name ending in .mkv, which keeps it.", ".mkv");
    }

    // serves-spec: SPEC-003#I59 - T-446: a transport stream's writer takes a text or PGS subtitle as data too.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("srt", "a SubRip subtitle", ".mkv")]
    [InlineData("ass", "an ASS subtitle", ".mkv")]
    [InlineData("webvtt", "a WebVTT subtitle", ".mkv")]
    [InlineData("copy", "a PGS subtitle", ".mkv")]
    public async Task A_subtitle_a_transport_stream_takes_as_data_is_refused(string codec, string held, string names)
    {
        RequireBinaries();
        var clip = await SubtitledAsync(codec);

        await RefusedAndTheNamedOutputKeepsAsync(clip, ".ts",
            $"Clip 1 has {held}, which a file ending in .ts cannot hold. To join: give the output a name ending in {names}, "
            + "which keeps it.", names);
    }

    // serves-spec: SPEC-003#I59 - T-446, from the review: the name offered keeps the sound too. A transport stream takes FLAC
    // sound as data, so an .mkv is never sent to one; a Blu-ray's LPCM goes into no Matroska file, so its clip goes to .m2ts.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mkv", "flac", ".ts", ".mkv")]
    [InlineData(".mkv", "flac", ".mpg", ".mkv")]
    [InlineData(".m2ts", "pcm_bluray", ".ts", ".m2ts")]
    public async Task The_name_offered_keeps_the_sound_as_well(string source, string sound, string output, string named)
    {
        RequireBinaries();
        var clip = await SubtitledAsync("copy", source, sound: sound);
        var clips = new[] { clip, clip };

        var refused = await JoinAsync(clips, "joined" + output);

        refused.Refusal!.Mismatches.Should().ContainSingle().Which.Detail.Should()
            .Contain($"ending in {named}, which keeps it.");
        var result = await JoinAsync(clips, "joined" + named);
        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        var info = ((ProbeResult.ProbeSucceeded)await new MediaProbe(new FfprobeRunner(Locator())).ProbeAsync(result.OutputPath!)).Info;
        info.AudioStreams.Select(a => a.CodecName).Should().Equal(sound);
        (await SubtitleLineCountAsync(result.OutputPath!)).Should().Be(2 * await SubtitleLineCountAsync(clip));
    }

    // serves-spec: SPEC-003#I59 - T-446: an .mp4's VobSub track was written as data the same way, and .mp4 is what keeps it.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_vobsub_subtitle_of_an_mp4_is_not_lost_in_a_transport_stream()
    {
        RequireBinaries();
        var clip = await SubtitledAsync("dvdsub", ".mp4");

        await RefusedAndTheNamedOutputKeepsAsync(clip, ".ts",
            "Clip 1 has a VobSub subtitle, which a file ending in .ts cannot hold. To join: give the output a name ending in "
            + ".mp4, which keeps it.", ".mp4");
    }

    // serves-spec: SPEC-003#I59 - T-446: an MP4's text subtitle was left out of a .wmv with no word, and written as data in .ts.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mp4", ".ts")]
    [InlineData(".mp4", ".wmv")]
    [InlineData(".mp4", ".vob")]
    [InlineData(".mov", ".ts")]
    [InlineData(".3gp", ".ts")]
    [InlineData(".mp4", ".wma")]
    public async Task An_mp4_text_subtitle_is_not_lost_in_a_transport_stream_or_wmv(string source, string output)
    {
        RequireBinaries();
        var clip = await SubtitledAsync("mov_text", source, broadcast: output == ".vob");

        await RefusedAndTheNamedOutputKeepsAsync(clip, output,
            $"Clip 1 has an MP4 text subtitle, which a file ending in {output} cannot hold. To join: give the output a name "
            + $"ending in {source}, which keeps it.", source);
    }

    // serves-spec: SPEC-003#I59 - T-446, from the review: an .mp4's TTML subtitle was lost the same way.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".ts")]
    [InlineData(".wmv")]
    public async Task A_ttml_subtitle_is_not_lost_in_a_transport_stream_or_wmv(string output)
    {
        RequireBinaries();
        var clip = await SubtitledAsync("ttml", ".mp4");

        await RefusedAndTheNamedOutputKeepsAsync(clip, output,
            $"Clip 1 has a TTML subtitle, which a file ending in {output} cannot hold. To join: give the output a name ending "
            + "in .mp4, which keeps it.", ".mp4");
    }

    // serves-spec: SPEC-003#I59 - T-446: a program stream takes only a DVD's kind of subtitle: a broadcast's DVB subtitle joined
    // into .mpg was reported done with none in it.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mpg")]
    [InlineData(".vob")]
    public async Task A_dvb_subtitle_is_not_lost_in_a_program_stream(string output)
    {
        RequireBinaries();
        var clip = await SubtitledAsync("dvbsub", ".ts", broadcast: true);

        await RefusedAndTheNamedOutputKeepsAsync(clip, output,
            $"Clip 1 has a DVB subtitle, which a file ending in {output} cannot hold. To join: give the output a name ending in "
            + ".ts, which keeps it.", ".ts");
    }

    // serves-spec: SPEC-003#I59 - T-446: not refused where the output holds the subtitle.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("dvdsub", ".mp4", false, ".mov")]
    [InlineData("dvdsub", ".mkv", false, ".mp4")]
    [InlineData("dvdsub", ".mkv", true, ".vob")]
    [InlineData("dvbsub", ".ts", true, ".ts")]
    [InlineData("copy", ".mkv", false, ".m2ts")]
    public async Task A_subtitle_the_output_holds_is_joined(string codec, string source, bool broadcast, string output)
    {
        RequireBinaries();
        var clip = await SubtitledAsync(codec, source, broadcast);

        var result = await JoinAsync(new[] { clip, clip }, "joined" + output);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        (await PacketCountAsync(result.OutputPath!, "s:0")).Should().Be(2 * await PacketCountAsync(clip, "s:0"));
    }

    // serves-spec: SPEC-003#I54 - T-444: a program stream without a navigation track gave its pictures the same trouble: into
    // .mp4 some were written at another picture's time, and into .mkv ffmpeg stopped with "Can't write packet with unknown
    // timestamp".
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mp4")]
    [InlineData(".mkv")]
    public async Task Program_stream_clips_give_every_picture_a_time_of_its_own(string output)
    {
        RequireBinaries();
        var clip = await ProgramStreamAsync("mpeg");

        var result = await JoinAsync(new[] { clip, clip }, "joined" + output);

        await EveryPictureAndSoundPacketAsync(result, new[] { clip, clip });
        await NoTwoPicturesShareATimeAsync(result.OutputPath!);
        result.Warning.Should().BeNull();
    }

    // serves-spec: SPEC-003#I52 - a DVD's pictures cannot go into an .m4v whatever is left out, so that join is still refused,
    // and the name given is .ts, which takes every track.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableFact]
    public async Task A_dvds_clips_are_refused_into_m4v_and_the_named_ts_joins_them()
    {
        RequireBinaries();
        var clip = await ProgramStreamAsync();
        var clips = new[] { clip, clip };

        var refused = await JoinAsync(clips, "joined.m4v");

        refused.Success.Should().BeFalse();
        var mismatch = refused.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("data_track", mismatch.Detail);
        mismatch.Detail.Should().Contain("ending in .ts").And.NotContain(".mp4");

        var result = await JoinAsync(clips, "joined.ts");

        await EveryPictureAndSoundPacketAsync(result, clips);
    }

    // serves-spec: SPEC-003#I52 - refused wherever a data track ffmpeg knows would be mapped, before I48's MP4 subtitle (.mp4
    // keeps both); the file's extension in any case.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a g", "v a g", "joined.mkv", "a data track")]
    [InlineData("v a g", "v a", "joined.MKV", "a data track")]
    [InlineData("v a k", "v a k", "joined.mka", "a data track")]
    [InlineData("v a g g", "v a g g", "joined.mkv", "data tracks")]
    [InlineData("v a g m", "v a g m", "joined.mkv", "a data track")]
    [InlineData("v a d g", "v a d g", "joined.mkv", "a data track")]
    // clip 1's tracks mapped one by one, since a later clip holds a further sound
    [InlineData("v a g", "v a g a", "joined.mkv", "a data track")]
    public async Task A_data_track_that_would_be_mapped_into_such_a_file_is_not_launched(
        string first, string second, string output, string named)
    {
        var (result, run) = await JoinLayoutsAsync(output, first, second);

        result.Success.Should().BeFalse();
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("data_track", mismatch.Detail);
        mismatch.Detail.Should().StartWith($"Clip 1 has {named}").And.Contain("ending in .mp4 or .mov");
        run.Args.Should().BeEmpty("nothing is launched");
    }

    // serves-spec: SPEC-003#I52 - not refused where none is mapped (left out under I35, I47, I49 or I51), nor into a file that
    // takes one.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a g", "v a t", "joined.mkv", "0:0 0:1")]
    [InlineData("v a g", "v a h", "joined.mkv", "0:0 0:1")]
    [InlineData("v a", "v a g", "joined.mkv", "0:0 0:1")]
    [InlineData("v a c", "v a c", "joined.mkv", "0:0 0:1")]
    [InlineData("v a d", "v a d", "joined.mkv", "0")]
    [InlineData("v a g", "v a g", "joined.mp4", "0")]
    [InlineData("v a g", "v a g", "joined.ts", "0")]
    public async Task A_join_that_maps_no_such_data_track_is_launched(string first, string second, string output, string maps)
    {
        var (result, run) = await JoinLayoutsAsync(output, first, second);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        run.Args.Where((_, i) => i > 0 && run.Args[i - 1] == "-map").Should().Equal(maps.Split(' '));
    }

    // serves-spec: SPEC-003#I53 - the maps for a DVD's navigation track (n): left out but where the output takes it.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("n v a", "joined.mp4", "0:1 0:2")]
    [InlineData("n v a", "joined.MKV", "0:1 0:2")]
    [InlineData("n v a", "joined.wmv", "0:1 0:2")]
    [InlineData("v n a", "joined.vob", "0:0 0:2")]
    [InlineData("n v a", "joined.ts", "0")]
    [InlineData("n v a", "joined.M2T", "0")]
    [InlineData("n v a", "joined.mts", "0")]
    [InlineData("n v a", "joined.avi", "0:1 0:2")]
    public async Task A_dvds_navigation_track_is_mapped_only_into_a_file_that_takes_it(string layout, string output, string maps)
    {
        var (result, run) = await JoinLayoutsAsync(output, layout, layout);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        run.Args.Where((_, i) => i > 0 && run.Args[i - 1] == "-map").Should().Equal(maps.Split(' '));
        if (maps == "0")
        {
            result.Warning.Should().BeNull();
        }
        else
        {
            result.Warning.Should().Be("The disc's navigation data (its menu and chapter points) was not copied.");
        }
    }

    // serves-spec: SPEC-003#I52 - into a file that takes no DVD picture either, the navigation track is still a reason to refuse.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("joined.m4v")]
    [InlineData("joined.m4a")]
    [InlineData("joined.m4b")]
    [InlineData("joined.3gp")]
    [InlineData("joined.3g2")]
    [InlineData("joined.f4v")]
    [InlineData("joined.FLV")]
    public async Task A_dvds_navigation_track_is_refused_where_its_pictures_cannot_go(string output)
    {
        var (result, run) = await JoinLayoutsAsync(output, "n v a", "n v a");

        result.Success.Should().BeFalse();
        result.Refusal!.Mismatches.Should().ContainSingle().Which.Field.Should().Be("data_track");
        run.Args.Should().BeEmpty("nothing is launched");
    }

    // serves-spec: SPEC-003#I49 - T-405, the maps and what is said (g a GoPro's data track, k a KLV one, both known).
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a p", "v a g", "0:0 0:1", "Clip 1's cover picture was not copied", "data tracks of clip 2 (")]
    [InlineData("v a k", "v a g", "0:0 0:1", "The data track that clip 1 has was not copied from any clip", "data tracks of clip 2 (")]
    [InlineData("v a g", "v a k", "0:0 0:1", "The data track that clip 1 has was not copied from any clip", "data tracks of clip 2 (")]
    [InlineData("v a d", "v a g", "0", "data tracks of clips 1 and 2 (", null)]
    [InlineData("v a c", "v a g", "0:0 0:1", "Only clip 1's tracks were kept", null)]
    [InlineData("v a g", "v a g", "0", null, null)]
    [InlineData("v a g", "v a", "0", null, null)]
    // T-442: past clip 1's last track it has no place, and the clip is named
    [InlineData("v a", "v a g", "0:0 0:1", "data tracks of clip 2 (", null)]
    // review: with clip 1's track left out, clip 1's alone are mapped, so a later clip's further track is said to be left out
    [InlineData("v a p", "v a g a", "0:0 0:1", "Only clip 1's tracks were kept", "Clip 1's cover picture was not copied")]
    [InlineData("v a p", "v a g t", "0:0 0:1", "Only clip 1's tracks were kept", "Clip 1's cover picture was not copied")]
    [InlineData("v a p", "v a d a", "0:0 0:1", "Only clip 1's tracks were kept", "Clip 1's cover picture was not copied")]
    [InlineData("v a g", "v a d a", "0:0 0:1", "Only clip 1's tracks were kept", "The data track that clip 1 has")]
    // T-440: a subtitle or cover at clip 1's data track, and a data track of the same kind in other steps (h)
    [InlineData("v a g", "v a t", "0:0 0:1", "Only clip 1's tracks were kept", "a later clip's subtitle would have been")]
    [InlineData("v a g", "v a m", "0:0 0:1", "Only clip 1's tracks were kept", "a later clip's subtitle would have been")]
    [InlineData("v a g", "v a p", "0:0 0:1", "Only clip 1's tracks were kept", "a later clip's cover picture would have been")]
    [InlineData("v a k", "v a t", "0:0 0:1", "Only clip 1's tracks were kept", "a later clip's subtitle would have been")]
    [InlineData("v a g", "v a h", "0:0 0:1", "a later clip's data track counts its time in other steps.", "data tracks of clip 2 (")]
    [InlineData("v a h", "v a h", "0", null, null)]
    public async Task A_later_clips_known_data_track_is_never_mapped_into_a_track_of_another_kind(
        string first, string second, string maps, string? said, string? alsoSaid)
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", first, second);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        run.Args.Where((_, i) => i > 0 && run.Args[i - 1] == "-map").Should().Equal(maps.Split(' '));
        if (said is null)
        {
            result.Warning.Should().BeNull();
            return;
        }

        result.Warning.Should().Contain(said);
        if (alsoSaid is not null)
        {
            result.Warning.Should().Contain(alsoSaid);
        }

        result.Warning!.Contains("Only clip 1's tracks were kept").Should()
            .Be(said.StartsWith("Only clip 1's", StringComparison.Ordinal));
    }

    // serves-spec: SPEC-003#I49 - T-440 review: where clip 1 keeps another data track, the note does not say it had one only.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a g g", "v a m g", "0:0 0:1 0:3", "A data track of clip 1 was not copied from any clip: ")]
    [InlineData("v a g g", "v a g h", "0:0 0:1 0:2", "A data track of clip 1 was not copied from any clip: ")]
    [InlineData("v a g d", "v a m d", "0:0 0:1", "A data track of clip 1 was not copied from any clip: ")]
    [InlineData("v a g g", "v a m m", "0:0 0:1", "Data tracks of clip 1 were not copied from any clip: ")]
    public async Task One_of_several_data_tracks_of_clip_ones_is_said_as_one(string first, string second, string maps, string said)
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", first, second);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        run.Args.Where((_, i) => i > 0 && run.Args[i - 1] == "-map").Should().Equal(maps.Split(' '));
        result.Warning.Should().Contain(said).And.NotContain("The data track that clip 1 has");
    }

    // serves-spec: SPEC-003#I49 - T-440 review: a second video in MJPEG that runs as a video is not called a cover picture.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task A_later_clips_running_second_video_at_clip_ones_data_track_is_not_called_a_cover()
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", "v a g", "v a j");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        run.Args.Where((_, i) => i > 0 && run.Args[i - 1] == "-map").Should().Equal("0:0", "0:1");
        result.Warning.Should().Contain("a later clip's further video would have been written into it")
            .And.NotContain("cover picture");
    }

    // serves-spec: SPEC-003#I49 - T-440 review: with every track of clip 1's left out, ffmpeg had nothing to write and failed.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("g", "h")]
    [InlineData("g", "k")]
    [InlineData("n", "n")]
    public async Task Clips_with_nothing_left_to_copy_are_refused_before_ffmpeg(string first, string second)
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", first, second);

        result.Success.Should().BeFalse();
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("track_layout");
        mismatch.Detail.Should().StartWith("There is nothing to join");
        run.Args.Should().BeEmpty("nothing is launched");
    }

    // serves-spec: SPEC-003#I49 - T-440: every later clip's reason is said once, in one sentence.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task What_would_have_been_written_into_clip_ones_data_track_is_said_once()
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", "v a g", "v a t", "v a k", "v a p", "v a h");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        run.Args.Where((_, i) => i > 0 && run.Args[i - 1] == "-map").Should().Equal("0:0", "0:1");
        result.Warning.Should().Contain("The data track that clip 1 has was not copied from any clip: a later clip's data track, "
            + "subtitle and cover picture would have been written into it.");
        result.Warning!.Split("The data track that clip 1 has").Should().HaveCount(2);
    }

    // serves-spec: SPEC-003#I49 - a later clip's subtitle at the place of clip 1's left-out data track is said too.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task A_subtitle_at_the_place_of_clip_ones_left_out_data_track_is_said_to_be_left_out()
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", "v a g", "v a k", "v a t");

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        run.Args.Should().ContainInConsecutiveOrder("-map", "0:0", "-map", "0:1").And.NotContain("0:2");
        result.Warning.Should().Contain("Only clip 1's tracks were kept");
    }

    // serves-spec: SPEC-003#I49 - refused where clip 1 has a subtitle at its place.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a t", "v a g")]
    [InlineData("v a m", "v a g")]
    [InlineData("v a g t", "v a g k")]
    public async Task A_later_clips_known_data_track_where_clip_one_has_a_subtitle_is_not_launched(string first, string second)
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", first, second);

        result.Success.Should().BeFalse();
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("track_layout");
        mismatch.Detail.Should().StartWith("Clip 2 has a data track").And.Contain("its subtitle track");
        run.Args.Should().BeEmpty("nothing is launched");
    }

    // serves-spec: SPEC-003#I47 - T-404, the repro, written first: -map 0 carried the chapter track, which stopped the join into
    // .mov ("Tag text incompatible with output codec id") and into .mkv ("Only audio, video, and subtitles are supported").
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mp4", ".mov", 1)]
    [InlineData(".mp4", ".mov", 2)]
    [InlineData(".mov", ".mov", 2)]
    [InlineData(".mp4", ".mkv", 1)]
    [InlineData(".mov", ".mkv", 2)]
    [InlineData(".mp4", ".mp4", 2)]
    public async Task Clips_with_chapters_join_with_every_picture_and_sound_packet(string source, string output, int count)
    {
        RequireBinaries();
        var clip = await ChapteredAsync(source);

        var result = await JoinAsync(Enumerable.Repeat(clip, count).ToArray(), "joined" + output);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        foreach (var selector in new[] { "v:0", "a:0" })
        {
            (await PacketCountAsync(result.OutputPath!, selector)).Should().Be(count * await PacketCountAsync(clip, selector), selector);
        }

        (await DataPacketCountAsync(result.OutputPath!)).Should().Be(0);
        result.Warning.Should().Contain("Chapters were not copied");
    }

    // serves-spec: SPEC-003#I47 - a chapter track another tool wrote as tx3g is read as data all the same, and stopped the join.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mkv")]
    [InlineData(".mov")]
    public async Task A_chapter_track_tagged_tx3g_is_left_out_too(string output)
    {
        RequireBinaries();
        var clip = await ChapteredAsync();
        RenameSampleEntry(clip, "text", "tx3g");

        var result = await JoinAsync(new[] { clip, clip }, "joined" + output);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        (await PacketCountAsync(result.OutputPath!, "v:0")).Should().Be(2 * await PacketCountAsync(clip, "v:0"));
        result.Warning.Should().Contain("Chapters were not copied");
    }

    // serves-spec: SPEC-003#I47 - T-404: a later clip's subtitle where clip 1 has its chapter track was refused over the time base
    // of a track that is no longer written; it is left out, and said.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mp4")]
    [InlineData(".mkv")]
    public async Task A_later_clips_subtitle_where_clip_one_has_chapters_is_left_out(string output)
    {
        RequireBinaries();
        var first = await ChapteredAsync();
        var second = await WithASpareTrackAsync('s', ".mp4");

        var result = await JoinAsync(new[] { first, second }, "joined" + output);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        foreach (var selector in new[] { "v:0", "a:0" })
        {
            var each = await PacketCountAsync(first, selector) + await PacketCountAsync(second, selector);
            (await PacketCountAsync(result.OutputPath!, selector)).Should().Be(each, selector);
        }

        result.Warning.Should().Contain("Only clip 1's tracks were kept").And.Contain("Chapters were not copied");
    }

    /// <summary>A track's sample entry renamed in the file's own index.</summary>
    private static void RenameSampleEntry(string path, string from, string to)
    {
        var bytes = File.ReadAllBytes(path);
        var renamed = 0;
        for (var i = 0; i + 20 <= bytes.Length; i++)
        {
            if (Encoding.ASCII.GetString(bytes, i, 4) == "stsd" && Encoding.ASCII.GetString(bytes, i + 16, 4) == from)
            {
                Encoding.ASCII.GetBytes(to).CopyTo(bytes, i + 16);
                renamed++;
            }
        }

        renamed.Should().Be(1, "the chapter track's entry");
        File.WriteAllBytes(path, bytes);
    }

    // serves-spec: SPEC-003#I47 - T-404: with clip 1's metadata track ffmpeg reads ahead, takes a later clip's chapter track into
    // the output as one more, and the whole join failed.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mkv")]
    [InlineData(".mov")]
    public async Task A_later_clips_chapter_track_read_ahead_does_not_stop_the_join(string output)
    {
        RequireBinaries();
        var first = await TimecodedAsync(1, ".mp4");
        TurnIntoMetadataTrack(first);
        var second = await ChapteredBehindMetadataAsync();

        var result = await JoinAsync(new[] { first, second }, "joined" + output);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        foreach (var selector in new[] { "v:0", "a:0" })
        {
            var each = await PacketCountAsync(first, selector) + await PacketCountAsync(second, selector);
            (await PacketCountAsync(result.OutputPath!, selector)).Should().Be(each, selector);
        }

        result.Warning.Should().Contain("Chapters were not copied").And.NotContain("Only clip 1's");
    }

    // serves-spec: SPEC-003#I48 - T-404: Matroska takes no MP4 subtitle, so the join failed with ffmpeg's "Subtitle codec 94213 is
    // not supported". It is refused before ffmpeg, and the output name the refusal gives keeps every cue.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mp4")]
    [InlineData(".mov")]
    public async Task An_mp4_subtitle_is_refused_into_matroska_and_the_named_output_keeps_it(string source)
    {
        RequireBinaries();
        var clip = await WithASpareTrackAsync('s', source);
        var clips = new[] { clip, clip };

        var refused = await JoinAsync(clips, "joined.mkv");

        refused.Success.Should().BeFalse();
        var mismatch = refused.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("mp4_subtitle");
        mismatch.Detail.Should().Contain($"ending in {source}");
        refused.LogFilePath.Should().BeNull("ffmpeg was not run");
        Directory.GetFiles(_dir, "joined*").Should().BeEmpty("nothing is written");

        var result = await JoinAsync(clips, "joined" + source);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        foreach (var selector in new[] { "v:0", "a:0" })
        {
            (await PacketCountAsync(result.OutputPath!, selector)).Should().Be(2 * await PacketCountAsync(clip, selector), selector);
        }

        // Counted as cues: the writer fills the time between cues with empty packets of its own.
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(result.OutputPath!)
            .Raw("-map", "0:s:0").Output(In("cues.srt")));
        (await File.ReadAllLinesAsync(In("cues.srt"))).Count(line => line == "hello").Should().Be(2);
    }

    // serves-spec: SPEC-003#I47 - a chapter track is never mapped, clip 1's or a later clip's past clip 1's last track; another
    // track that then has no place is said to be left out, as is a later clip's MP4 subtitle for a Matroska output (I48).
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a c", "v a c", "joined.mp4", "0:0 0:1", false)]
    [InlineData("v a c", "v a c", "joined.mkv", "0:0 0:1", false)]
    [InlineData("v a c a", "v a c a", "joined.mov", "0:0 0:1 0:3", false)]
    [InlineData("v a c", "v a", "joined.mkv", "0:0 0:1", false)]
    [InlineData("v a", "v a c", "joined.mov", "0:0 0:1", false)]
    [InlineData("v a d", "v a d c", "joined.mkv", "0:0 0:1", false)]
    [InlineData("v a", "v a c a", "joined.mp4", "0:0 0:1", true)]
    [InlineData("v a c", "v a m", "joined.mkv", "0:0 0:1", true)]
    [InlineData("v a", "v a m", "joined.mkv", "0:0 0:1", true)]
    [InlineData("v a", "v a m", "joined.mka", "0:0 0:1", true)]
    // a later clip's subtitle past clip 1's last track is left out and said, whatever the output (T-442)
    [InlineData("v a", "v a m", "joined.mp4", "0:0 0:1", true)]
    // nothing of this touches clips whose tracks agree, into an output that takes their subtitle
    [InlineData("v a m", "v a m", "joined.mp4", "0", false)]
    [InlineData("v a t", "v a t", "joined.mkv", "0", false)]
    public async Task A_chapter_track_is_never_mapped(string first, string second, string output, string maps, bool onlyFirst)
    {
        var (result, run) = await JoinLayoutsAsync(output, first, second);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        run.Args.Where((_, i) => i > 0 && run.Args[i - 1] == "-map").Should().Equal(maps.Split(' '));
        (result.Warning?.Contains("Chapters were not copied", StringComparison.Ordinal) ?? false)
            .Should().Be((first + second).Contains('c'));
        (result.Warning?.Contains("Only clip 1's tracks were kept", StringComparison.Ordinal) ?? false).Should().Be(onlyFirst);
    }

    // serves-spec: SPEC-003#I48 - clip 1's MP4 subtitle is refused for a Matroska output before ffmpeg, however it is spelled.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a m", "joined.mkv", "an .mkv")]
    [InlineData("v a m", "joined.MKV", "an .mkv")]
    [InlineData("v a c m", "joined.mka", "an .mka")]
    public async Task An_mp4_subtitle_of_clip_ones_is_refused_for_matroska(string tracks, string output, string named)
    {
        var (result, run) = await JoinLayoutsAsync(output, tracks);

        result.Success.Should().BeFalse();
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("mp4_subtitle");
        mismatch.Detail.Should().Contain(named).And.Contain("ending in .mp4").And.Contain("without its subtitle");
        run.Args.Should().BeEmpty("nothing is launched");
    }

    // serves-spec: SPEC-003#I59 - T-446, what is said and what is named, on scripted tracks: b VobSub, t SubRip, x ASS, w WebVTT,
    // q PGS, e DVB, z teletext, m MP4 text; T first says the clips are transport streams.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a b b", "joined.ts", "VobSub subtitles", ".mkv, which keeps them.")]
    [InlineData("v a t q", "joined.ts", "SubRip and PGS subtitles", ".mkv, which keeps them.")]
    [InlineData("v a t x w", "joined.mpg", "SubRip, ASS and WebVTT subtitles", ".mkv, which keeps them.")]
    [InlineData("v a e t", "joined.ts", "a SubRip subtitle", ".mkv, which keeps them.")]
    [InlineData("v a q q", "joined.mpeg", "PGS subtitles", ".mkv, which keeps them.")]
    [InlineData("v a e", "joined.m2ts", "a DVB subtitle", ".mkv, which keeps it.")]
    [InlineData("T v a q q", "joined.ts", "PGS subtitles", ".m2ts, which keeps them.")]
    [InlineData("T v a e", "joined.asf", "a DVB subtitle", ".ts, which keeps it.")]
    [InlineData("T v a z", "joined.vob", "a teletext subtitle", ".ts, which keeps it.")]
    [InlineData("T v a e z", "joined.mpg", "DVB and teletext subtitles", ".ts, which keeps them.")]
    [InlineData("T v a z", "joined.wma", "a teletext subtitle", ".ts, which keeps it.")]
    [InlineData("T v a e q", "joined.mpg", "DVB and PGS subtitles", ".mkv, which keeps them.")]
    [InlineData("v a t", "joined.dvd", "a SubRip subtitle", ".mkv, which keeps it.")]
    [InlineData("v a m", "joined.vob", "an MP4 text subtitle", ".mp4, which keeps it.")]
    public async Task A_lost_subtitle_is_named_with_an_output_that_keeps_every_one(
        string tracks, string output, string held, string names)
    {
        var (result, run) = await JoinLayoutsAsync(output, tracks, tracks);

        result.Success.Should().BeFalse();
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("subtitle_track", mismatch.Detail);
        mismatch.Detail.Should().Be($"Clip 1 has {held}, which a file ending in {Path.GetExtension(output)} cannot hold. "
            + $"To join: give the output a name ending in {names}");
        run.Args.Should().BeEmpty("nothing is launched");
    }

    // serves-spec: SPEC-003#I59 - not asked: an output that holds the subtitle, one ffmpeg answers for itself, a codec that was
    // not measured, and a subtitle only a later clip has, which is left out and said (I51).
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a e", "v a e", "joined.TS")]
    [InlineData("T v a e z", "T v a e z", "joined.ts")]
    [InlineData("v a q", "v a q", "joined.m2ts")]
    [InlineData("v a b", "v a b", "joined.vob")]
    [InlineData("v a t", "v a t", "joined.mkv")]
    [InlineData("v a t", "v a t", "joined.mp4")]
    [InlineData("v a b", "v a b", "joined.mov")]
    [InlineData("v a s", "v a s", "joined.ts")]
    [InlineData("v a", "v a t", "joined.ts")]
    public async Task A_subtitle_that_is_held_or_not_asked_about_is_launched(string first, string second, string output)
    {
        var (result, run) = await JoinLayoutsAsync(output, first, second);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        run.Args.Should().NotBeEmpty();
    }

    private async Task<(JoinResult Result, ArgsRecorder Run)> JoinLayoutsAsync(string output, params string[] layouts)
    {
        var clips = layouts.Select((_, i) => In($"{(char)('a' + i)}.mp4")).ToArray();
        Array.ForEach(clips, clip => File.WriteAllText(clip, "clip"));
        var run = new ArgsRecorder();
        var probe = new LayoutProbe(path => Layout(layouts[Path.GetFileName(path)[0] - 'a']));

        var result = await new JoinEngine(run, probe, new ErrorLogWriter(In("logs")))
            .JoinAsync(new JoinRequest(clips, In(output)));
        return (result, run);
    }

    /// <summary>
    /// 3 s of picture and sound, then an iPhone's kind of metadata track, then two chapters: ffmpeg writes a chapter track ahead of
    /// the timecode track it is made from, so the two are swapped in the file's own index.
    /// </summary>
    private async Task<string> ChapteredBehindMetadataAsync()
    {
        var chaptered = await ChapteredAsync();
        var path = In("behind-metadata.mp4");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(chaptered)
            .Raw("-map", "0:v", "-map", "0:a", "-map_chapters", "0", "-c", "copy", "-timecode", "01:00:00:00").Output(path));
        TurnIntoMetadataTrack(path);
        SwapThirdAndFourthTrack(path);
        var info = ((ProbeResult.ProbeSucceeded)await new MediaProbe(new FfprobeRunner(Locator())).ProbeAsync(path)).Info;
        info.OtherTracks!.Select(t => (t.Index, t.CodecName)).Should().Equal(new[] { (2, "unknown"), (3, "bin_data") }, "precondition");
        return path;
    }

    private static void SwapThirdAndFourthTrack(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var movie = Boxes(bytes, 0, bytes.Length).Single(b => b.Type == "moov");
        var tracks = Boxes(bytes, movie.At + 8, movie.At + movie.Size).Where(b => b.Type == "trak").ToList();
        var (third, fourth) = (tracks[2], tracks[3]);
        (third.At + third.Size).Should().Be(fourth.At, "the two stand side by side");
        var swapped = bytes.AsSpan(fourth.At, fourth.Size).ToArray().Concat(bytes.AsSpan(third.At, third.Size).ToArray()).ToArray();
        swapped.CopyTo(bytes, third.At);
        File.WriteAllBytes(path, bytes);
    }

    private static IEnumerable<(string Type, int At, int Size)> Boxes(byte[] bytes, int from, int to)
    {
        for (var at = from; at + 8 <= to;)
        {
            var size = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(at));
            yield return (Encoding.ASCII.GetString(bytes, at + 4, 4), at, size);
            size.Should().BeGreaterThanOrEqualTo(8);
            at += size;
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
    [InlineData("v a d", "v a d g", "joined.mp4", "0:0 0:1", "data tracks of clips 1 and 2 (")]
    // a subtitle past clip 1's last track is in no output (T-442): ffmpeg took it into an MP4 only where clip 1 was short
    [InlineData("v a d", "v a d m", "joined.mkv", "0:0 0:1", "Only clip 1's tracks were kept")]
    [InlineData("v a d", "v a d m", "joined.mp4", "0:0 0:1", "Only clip 1's tracks were kept")]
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
    // a subtitle of no known codec, or a sound of none with no other sound, is never left out quietly; with a readable sound
    // beside it, T-406 leaves such a sound out and names it
    [InlineData("v u d", "v u d", false, null, null)]
    [InlineData("v a d u", "v a d u", true, null, "clips 1 and 2")]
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

    /// <summary>3 s of picture and one sound, and nothing else.</summary>
    private async Task<string> PlainAsync(string name = "plain.mov")
    {
        var path = In(name);
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error")
            .Raw("-f", "lavfi", "-i", "testsrc=duration=3:size=320x240:rate=30")
            .Raw("-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000:duration=3")
            .Raw("-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac")
            .Output(path));
        return path;
    }

    /// <summary>
    /// T-406: an iPhone's layout with Spatial Audio, as near as ffmpeg can make it: picture, sound, a second sound renamed to
    /// <c>apac</c>, which this ffmpeg knows no codec for, and a timecode track renamed to <c>mebx</c>.
    /// </summary>
    private async Task<string> SpatialAsync(int hour)
    {
        var plain = await PlainAsync($"plain-spatial{hour}.mov");
        var path = In($"spatial{hour}.mov");
        await MakeAsync(FfmpegArgs.ForFfmpeg().Raw("-y", "-loglevel", "error").Input(plain)
            .Raw("-map", "0:v", "-map", "0:a", "-map", "0:a", "-c", "copy", "-timecode", $"0{hour}:00:00:00")
            .Output(path));
        TurnIntoMetadataTrack(path);
        TurnSoundIntoSpatial(path);

        var info = (await new MediaProbe(new FfprobeRunner(Locator())).ProbeAsync(path))
            .Should().BeOfType<ProbeResult.ProbeSucceeded>().Subject.Info;
        info.AudioStreams.Select(a => a.CodecName).Should().Equal(new[] { "aac", "unknown" }, "precondition");
        return path;
    }

    /// <summary>
    /// One sound's sample entry renamed (the second's, unless <paramref name="sound"/> says another), and its decoder setup with it:
    /// ffmpeg reads AAC from the setup whatever the name.
    /// </summary>
    internal static void TurnSoundIntoSpatial(string path, int sound = 1)
    {
        var bytes = File.ReadAllBytes(path);
        var entries = Enumerable.Range(0, bytes.Length - 20)
            .Where(i => Encoding.ASCII.GetString(bytes, i, 4) == "stsd" && Encoding.ASCII.GetString(bytes, i + 16, 4) == "mp4a")
            .ToList();
        entries.Count.Should().BeGreaterThan(sound, "the file has that many sounds");
        var at = entries[sound];
        Encoding.ASCII.GetBytes("apac").CopyTo(bytes, at + 16);
        var setup = bytes.AsSpan(at).IndexOf("esds"u8);
        setup.Should().BeInRange(0, 120, "the entry's own decoder setup");
        "dapa"u8.CopyTo(bytes.AsSpan(at + setup));
        File.WriteAllBytes(path, bytes);
    }

    private async Task EveryPictureAndSoundPacketAsync(JoinResult result, IEnumerable<string> clips)
    {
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

        (await PacketCountAsync(result.OutputPath!, "a:1")).Should().Be(0, "no second sound is written");
    }

    // serves-spec: SPEC-003#I50 - T-406, the repro, written first: a second sound of no known codec stopped the join with
    // "Cannot map stream #0:2 - unsupported type".
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(".mov")]
    [InlineData(".mp4")]
    [InlineData(".mkv")]
    public async Task Clips_with_a_sound_track_of_no_known_codec_join(string output)
    {
        RequireBinaries();
        var clips = new[] { await SpatialAsync(1), await SpatialAsync(2) };

        var result = await JoinAsync(clips, "joined" + output);

        await EveryPictureAndSoundPacketAsync(result, clips);
        result.Warning.Should().Contain("cannot be read (such as an iPhone's Spatial Audio) was not copied from clips 1 and 2.")
            .And.Contain("data tracks of clips 1 and 2");
    }

    // serves-spec: SPEC-003#I50 - such a clip with one that has no such sound was refused as out of place, its sound in place.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_clip_with_such_a_sound_joins_a_clip_without_one(bool otherFirst, bool otherHasMetadata)
    {
        RequireBinaries();
        var other = otherHasMetadata ? await TimecodedAsync(2, ".mov") : await PlainAsync();
        if (otherHasMetadata)
        {
            TurnIntoMetadataTrack(other);
        }

        var spatial = await SpatialAsync(1);
        var clips = otherFirst ? new[] { other, spatial } : new[] { spatial, other };

        var result = await JoinAsync(clips, "joined.mov");

        await EveryPictureAndSoundPacketAsync(result, clips);
        result.Warning.Should().Contain($"was not copied from clip {(otherFirst ? 2 : 1)}.");
    }

    // serves-spec: SPEC-003#I50 - a later clip's sound past clip 1's last track was left out with no word.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData(false, "A further sound track of clip 2 was not copied")]
    [InlineData(true, "cannot be read (such as an iPhone's Spatial Audio) was not copied from clip 2.")]
    public async Task A_later_clips_sound_that_is_not_copied_is_named(bool spatial, string said)
    {
        RequireBinaries();
        var second = spatial ? await SpatialAsync(2) : await WithASpareTrackAsync('a', ".mov");
        var clips = new[] { await PlainAsync(), second };

        var result = await JoinAsync(clips, "joined.mov");

        await EveryPictureAndSoundPacketAsync(result, clips);
        result.Warning.Should().Contain(said);
    }

    // serves-spec: SPEC-003#I51 - T-442, the repro, written first: what a later clip holds past clip 1's last track, other than
    // a sound, was left out with no word.
    [Trait("serves-spec", "SPEC-003")]
    [SkippableTheory]
    [InlineData("subtitle", "Only clip 1's tracks were kept")]
    [InlineData("second picture", "Only clip 1's tracks were kept")]
    [InlineData("cover", "Only clip 1's tracks were kept")]
    [InlineData("gopro data", "data tracks of clip 2 (")]
    public async Task What_a_later_clip_holds_past_clip_ones_last_track_is_named(string kind, string said)
    {
        RequireBinaries();
        var second = kind switch
        {
            "subtitle" => await WithASpareTrackAsync('s', ".mp4"),
            "second picture" => await WithASpareTrackAsync('v', ".mp4"),
            "cover" => await CoveredAsync(),
            _ => await GoProAsync(),
        };
        var clips = new[] { await PlainAsync("plain.mp4"), second };

        var result = await JoinAsync(clips, "joined.mp4");

        await EveryPictureAndSoundPacketAsync(result, clips);
        foreach (var selector in new[] { "v:1", "s", "d" })
        {
            (await PacketCountAsync(result.OutputPath!, selector)).Should().Be(0, selector);
        }

        result.Warning.Should().Contain(said);
    }

    // serves-spec: SPEC-003#I51 - T-442: clip 1's tracks alone are mapped where a later clip holds more, and it is said
    // (t, m a subtitle, v a picture, p a cover, f a font, g, k data ffmpeg knows).
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a", "v a t", true, null)]
    [InlineData("v a", "v a m", true, null)]
    [InlineData("v a", "v a v", true, null)]
    [InlineData("v a", "v a j", true, null)]
    [InlineData("v a", "v a p", true, null)]
    [InlineData("v a", "v a f", true, null)]
    [InlineData("v a", "v a g", false, "clip 2")]
    [InlineData("v a", "v a k", false, "clip 2")]
    [InlineData("v a", "v a t g", true, "clip 2")]
    // a data track is named once, also beside a track of no known codec, clip 1's chapters or a later clip's own such track
    [InlineData("v a", "v a g d", false, "clip 2")]
    [InlineData("v a c", "v a c g", false, "clip 2")]
    public async Task A_track_past_clip_ones_last_one_is_left_out_of_the_maps_and_named(
        string first, string second, bool extra, string? data)
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", first, second);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        run.Args.Where((_, i) => i > 0 && run.Args[i - 1] == "-map").Should().Equal("0:0", "0:1");
        (result.Warning?.Contains("Only clip 1's tracks were kept", StringComparison.Ordinal) ?? false).Should().Be(extra);
        if (data is null)
        {
            result.Warning.Should().NotContain("data track");
        }
        else
        {
            result.Warning.Should().Contain($"data tracks of {data} (");
        }
    }

    // serves-spec: SPEC-003#I51 - T-442: the clip named is the one that holds it, wherever it stands in the list.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task A_data_track_of_the_third_clip_alone_names_that_clip()
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", "v a", "v a", "v a g");

        result.Success.Should().BeTrue();
        run.Args.Should().ContainInConsecutiveOrder("-map", "0:0", "-map", "0:1");
        result.Warning.Should().Contain("data tracks of clip 3 (").And.NotContain("Only clip 1's");
    }

    // serves-spec: SPEC-003#I51 - T-442: a later clip with no more than clip 1 holds gets the command it got, with no word.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a t", "v a t")]
    [InlineData("v a g", "v a g")]
    [InlineData("v a t", "v a")]
    [InlineData("v a f", "v a f")]
    public async Task Clips_with_nothing_past_clip_ones_last_track_are_mapped_whole(string first, string second)
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", first, second);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        run.Args.Where((_, i) => i > 0 && run.Args[i - 1] == "-map").Should().Equal("0");
        result.Warning.Should().BeNull();
    }

    // serves-spec: SPEC-003#I50 - T-406, the maps and what is said (u a sound of no known codec, d such data).
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a u d d", "v a u d d", "0:0 0:1", "clips 1 and 2", null)]
    [InlineData("v a u d d", "v a", "0:0 0:1", "clip 1", null)]
    [InlineData("v a", "v a u d d", "0:0 0:1", "clip 2", null)]
    [InlineData("v a u", "v a", "0:0 0:1", "clip 1", null)]
    [InlineData("v a u d", "v a d", "0:0 0:1", "clip 1", null)]
    [InlineData("v a d", "v a u d", "0:0 0:1", "clip 2", null)]
    [InlineData("v u a", "v u a", "0:0 0:2", "clips 1 and 2", null)]
    [InlineData("v a u t", "v a u t", "0:0 0:1 0:3", "clips 1 and 2", null)]
    [InlineData("v a", "v a a", "0:0 0:1", null, "A further sound track of clip 2 was not copied")]
    [InlineData("v a u", "v a a", "0:0 0:1", "clip 1", "A further sound track of clip 2 was not copied")]
    [InlineData("v a d", "v a a", "0:0 0:1", null, "A further sound track of clip 2 was not copied")]
    public async Task A_sound_that_is_not_copied_is_left_out_of_the_maps_and_named(
        string first, string second, string maps, string? unread, string? further)
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", first, second);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        run.Args.Where((_, i) => i > 0 && run.Args[i - 1] == "-map").Should().Equal(maps.Split(' '));
        if (unread is null)
        {
            result.Warning.Should().NotContain("cannot be read");
        }
        else
        {
            result.Warning.Should().Contain($"cannot be read (such as an iPhone's Spatial Audio) was not copied from {unread}.");
        }

        if (further is null)
        {
            result.Warning.Should().NotContain("further sound");
        }
        else
        {
            result.Warning.Should().Contain(further);
        }
    }

    // serves-spec: SPEC-003#I50 - a later clip's other track with no place is said, also where it sits at the place of clip 1's
    // left-out sound; two clips with that sound alike are not said to have tracks to spare.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a u", "v a t", true)]
    [InlineData("v a u", "v a p", true)]
    [InlineData("v a u", "v a v", true)]
    [InlineData("v a u d d", "v a t", true)]
    [InlineData("v a u", "v a a t", true)]
    [InlineData("v a u d d", "v a u d d", false)]
    [InlineData("v a u", "v a u", false)]
    [InlineData("v a u", "v a u a", false)]
    [InlineData("v a u", "v a a", false)]
    public async Task A_track_at_the_place_of_a_left_out_sound_is_said_to_be_left_out(string first, string second, bool said)
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", first, second);

        result.Success.Should().BeTrue(string.Join("; ", result.Refusal?.Mismatches.Select(m => m.Detail) ?? Array.Empty<string>()));
        run.Args.Should().ContainInConsecutiveOrder("-map", "0:0", "-map", "0:1").And.NotContain("0:2");
        result.Warning!.Contains("Only clip 1's tracks were kept").Should().Be(said);
    }

    // serves-spec: SPEC-003#I50 - a refusal over sound in other places names the track that is there, data or sound.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a u a", "v a a", "there is a sound track that cannot be read among these clips")]
    [InlineData("v d a", "v a", "there is a data track among these clips")]
    [InlineData("v a u a d", "v a a", "there is a data track and a sound track that cannot be read among these clips")]
    public async Task A_layout_refusal_names_what_is_among_the_clips(string first, string second, string said)
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", first, second);

        result.Success.Should().BeFalse();
        var mismatch = result.Refusal!.Mismatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("track_layout");
        mismatch.Detail.Should().Contain(said);
        run.Args.Should().BeEmpty("nothing is launched");
    }

    // serves-spec: SPEC-003#I50 - two further sounds of one clip are not said as one.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Two_further_sounds_of_one_clip_are_said_as_two()
    {
        var (result, _) = await JoinLayoutsAsync("joined.mp4", "v a", "v a a a");

        result.Warning.Should().Contain("Further sound tracks of clip 2 were not copied");
    }

    // serves-spec: SPEC-003#I50 - several later clips' further sounds are named together, and their other tracks still are.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task Further_sounds_of_several_clips_are_named_together()
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", "v a", "v a a t", "v a a t");

        result.Success.Should().BeTrue();
        run.Args.Should().ContainInConsecutiveOrder("-map", "0:0", "-map", "0:1").And.NotContain("0:2");
        result.Warning.Should().Contain("Further sound tracks of clips 2 and 3 were not copied")
            .And.Contain("Only clip 1's tracks were kept");
    }

    // serves-spec: SPEC-003#I50 - the ordinary sound must still sit where clip 1's does, and a sound of no known codec is never
    // written into a track that is copied.
    [Trait("serves-spec", "SPEC-003")]
    [Theory]
    [InlineData("v a a", "v a u", "audio_track")]
    [InlineData("v a u", "v u a", "audio_codec")]
    [InlineData("v u a", "v a", "audio_codec")]
    [InlineData("v a t", "v a u", "track_positions")]
    public async Task A_sound_in_another_place_is_still_refused(string first, string second, string field)
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", first, second);

        result.Success.Should().BeFalse();
        result.Refusal!.Mismatches.Select(m => m.Field).Should().Contain(field);
        run.Args.Should().BeEmpty("nothing is launched");
    }

    // serves-spec: SPEC-003#I50 - a later clip's data track at the place of clip 1's left-out sound is not copied, and is said.
    [Trait("serves-spec", "SPEC-003")]
    [Fact]
    public async Task A_data_track_at_the_place_of_a_left_out_sound_is_named()
    {
        var (result, run) = await JoinLayoutsAsync("joined.mp4", "v a u", "v a g");

        result.Success.Should().BeTrue();
        run.Args.Should().ContainInConsecutiveOrder("-map", "0:0", "-map", "0:1").And.NotContain("0:2");
        result.Warning.Should().Contain("data tracks of clip 2 (").And.Contain("was not copied from clip 1.");
    }

    /// <summary>
    /// One letter a track: v picture, a sound, p a cover picture, d data of no known codec, s such a subtitle, u such a sound;
    /// t a subtitle, m an MP4's subtitle, g and k data tracks of two kinds and c a chapter track that ffmpeg knows; h is g counting
    /// its time in other steps, j a second video in MJPEG that runs as a video, f an attached font; n a DVD's navigation track,
    /// l its LPCM sound, b its subtitle (VobSub); x an ASS, w a WebVTT, q a PGS, e a DVB and z a teletext subtitle. A first
    /// letter T makes the clip a transport stream.
    /// </summary>
    private static MediaInfo Layout(string tracks)
    {
        var video = new List<StreamInfo>();
        var audio = new List<StreamInfo>();
        var unreadable = new List<StreamInfo>();
        var others = new List<StreamInfo>();
        var kinds = tracks.Split(' ');
        var transport = kinds[0] == "T";
        kinds = transport ? kinds[1..] : kinds;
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
                case "j":
                    video.Add(new StreamInfo(i, "mjpeg", "video", 320, 240, "yuvj420p", null, null, "1/15360", AvgFrameRate: 30));
                    break;
                case "f":
                    others.Add(new StreamInfo(i, "ttf", "attachment", null, null, null, null, null, null));
                    break;
                case "x":
                    others.Add(new StreamInfo(i, "ass", "subtitle", null, null, null, null, null, null));
                    break;
                case "w":
                    others.Add(new StreamInfo(i, "webvtt", "subtitle", null, null, null, null, null, null));
                    break;
                case "q":
                    others.Add(new StreamInfo(i, "hdmv_pgs_subtitle", "subtitle", null, null, null, null, null, null));
                    break;
                case "e":
                    others.Add(new StreamInfo(i, "dvb_subtitle", "subtitle", null, null, null, null, null, null));
                    break;
                case "z":
                    others.Add(new StreamInfo(i, "dvb_teletext", "subtitle", null, null, null, null, null, null));
                    break;
                case "h":
                    others.Add(new StreamInfo(i, "bin_data", "data", null, null, null, null, null, "1/1000", CodecTag: "gpmd"));
                    break;
                case "n":
                    others.Add(new StreamInfo(i, "dvd_nav_packet", "data", null, null, null, null, null, "1/90000"));
                    break;
                case "l":
                    audio.Add(new StreamInfo(i, "pcm_dvd", "audio", null, null, null, 48000, 2, "1/90000"));
                    break;
                case "b":
                    others.Add(new StreamInfo(i, "dvd_subtitle", "subtitle", null, null, null, null, null, "1/90000"));
                    break;
                case "k":
                    others.Add(new StreamInfo(i, "klv", "data", null, null, null, null, null, null, CodecTag: "KLVA"));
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
        // a navigation track is a DVD's program stream
        var container = transport ? "mpegts" : kinds.Contains("n") ? "mpeg" : "matroska,webm";
        return new MediaInfo(TimeSpan.FromSeconds(3), container, video, audio, default, extras, unreadable, others);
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
