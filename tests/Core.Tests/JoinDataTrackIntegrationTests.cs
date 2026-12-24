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
    private static void TurnIntoMetadataTrack(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var renamed = 0;
        for (var i = 0; i + 20 <= bytes.Length; i++)
        {
            var box = Encoding.ASCII.GetString(bytes, i, 4);
            var at = box == "stsd" ? i + 16 : box == "hdlr" ? i + 12 : -1;
            if (at >= 0 && Encoding.ASCII.GetString(bytes, at, 4) == "tmcd")
            {
                Encoding.ASCII.GetBytes(box == "stsd" ? "mebx" : "meta").CopyTo(bytes, at);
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
    // a sound track of no known codec, or a subtitle, is never left out quietly
    [InlineData("v a d u", "v a d u", false, null, null)]
    [InlineData("v a d s", "v a d s", false, null, null)]
    // sound in another position is refused, in either order
    [InlineData("v d a", "v a", null, "Clip 2", null)]
    [InlineData("v a", "v d a", null, "Clip 2", null)]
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

    /// <summary>One letter a track: v picture, a sound, d data of no known codec, s such a subtitle, u such a sound.</summary>
    private static MediaInfo Layout(string tracks)
    {
        var video = new List<StreamInfo>();
        var audio = new List<StreamInfo>();
        var unreadable = new List<StreamInfo>();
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
                default:
                    unreadable.Add(new StreamInfo(i, "unknown", kinds[i] == "d" ? "data" : "subtitle", null, null, null, null, null, null));
                    break;
            }
        }

        return new MediaInfo(TimeSpan.FromSeconds(3), "matroska,webm", video, audio, default, unreadable.Count, unreadable);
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
