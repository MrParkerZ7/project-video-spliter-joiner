using System.Collections.Concurrent;
using FluentAssertions;
using VideoSplitJoiner.Core.Media;
using Xunit;
using Xunit.Abstractions;

namespace VideoSplitJoiner.Core.Tests;

/// <summary>
/// T-369 — the Matroska Cues reader against the real ffprobe: every list it accepts is <c>ffprobe -show_packets</c>'s, element by
/// element, and every damaged index ends in the packet scan with the right list. The ffmpeg-made shapes are built here; the
/// mkvmerge-made ones are small committed files (<c>Fixtures/Matroska</c>, made with mkvmerge 104.0 from synthetic
/// <c>testsrc</c> pictures), since mkvmerge is not part of the build.
/// </summary>
[Trait("serves-spec", "SPEC-004")]
public sealed class MatroskaKeyframeIndexParityTests : IClassFixture<MatroskaKeyframeIndexParityTests.Files>
{
    private readonly Files _files;
    private readonly ITestOutputHelper _output;

    public MatroskaKeyframeIndexParityTests(Files files, ITestOutputHelper output)
    {
        _files = files;
        _output = output;
    }

    /// <summary>The ffmpeg-made shapes, by name, made once for the class.</summary>
    public sealed class Files : IDisposable
    {
        private static readonly string[] Gop1 = { "-c:v", "libx264", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0", "-pix_fmt", "yuv420p" };

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-cues-parity-" + Guid.NewGuid().ToString("N"));
        private readonly ConcurrentDictionary<string, Lazy<string>> _made = new();

        public Files() => Directory.CreateDirectory(_dir);

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best-effort */ }
        }

        public string Get(string name) => _made.GetOrAdd(name, n => new Lazy<string>(() => Make(n))).Value;

        public string Write(string name, byte[] bytes)
        {
            var path = Path.Combine(_dir, name);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        private static string[] Picture(string seconds = "6") => new[] { "-f", "lavfi", "-i", "testsrc=size=320x240:rate=30:duration=" + seconds };

        private static string[] Tone(string seconds = "6") => new[] { "-f", "lavfi", "-i", "sine=frequency=440:duration=" + seconds };

        // Short shots cut one into the next: a scene cut soon after a keyframe.
        private static readonly string[] Cuts =
        {
            "-f", "lavfi", "-i",
            "testsrc=s=320x240:r=30:d=3.3[a];mandelbrot=s=320x240:r=30,trim=duration=0.6,format=yuv420p[b];smptebars=s=320x240:r=30:d=4[c];"
            + "testsrc2=s=320x240:r=30:d=0.5[d];rgbtestsrc=s=320x240:r=30:d=5,format=yuv420p[e];[a][b][c][d][e]concat=n=5",
        };

        private string Make(string name)
        {
            var path = Path.Combine(_dir, name);
            void Encode(params string[][] parts)
            {
                var args = new List<string> { "-y" };
                args.AddRange(parts.SelectMany(p => p));
                args.Add(path);
                SampleTableFixtures.Run(args.ToArray());
            }

            switch (name)
            {
                case "h264.mkv":
                    Encode(Picture(), Tone(), Gop1, new[] { "-bf", "2", "-c:a", "aac" });
                    break;
                case "nobframes.mkv":
                    Encode(Picture(), Gop1, new[] { "-bf", "0" });
                    break;
                case "bitexact.mkv":
                    Encode(Picture(), Gop1, new[] { "-flags", "+bitexact", "-fflags", "+bitexact" });
                    break;
                case "opengop.mkv":
                    Encode(Picture("12"), new[] { "-c:v", "libx264", "-x264-params", "open-gop=1:keyint=50:min-keyint=50:scenecut=0", "-pix_fmt", "yuv420p" });
                    break;
                case "hevc.mkv":
                    Encode(Picture(), new[] { "-c:v", "libx265", "-x265-params", "keyint=30:min-keyint=30:scenecut=0:log-level=error", "-pix_fmt", "yuv420p" });
                    break;
                case "av1.mkv":
                    Encode(Picture(), new[] { "-c:v", "libsvtav1", "-preset", "10", "-g", "30", "-pix_fmt", "yuv420p" });
                    break;
                case "aom.webm":
                    Encode(Picture("3"), new[] { "-c:v", "libaom-av1", "-cpu-used", "8", "-g", "30", "-keyint_min", "30", "-pix_fmt", "yuv420p" });
                    break;
                case "vp9.webm":
                    Encode(Picture(), Tone(), new[] { "-c:v", "libvpx-vp9", "-g", "30", "-keyint_min", "30", "-deadline", "realtime", "-c:a", "libopus" });
                    break;
                case "late.mkv": // the sound at 0, the picture half a second later
                    Encode(Tone(), new[] { "-itsoffset", "0.5" }, Picture(), new[] { "-map", "1:v", "-map", "0:a" }, Gop1, new[] { "-c:a", "aac" });
                    break;
                case "uneven.mkv": // keyframes down to 0.1 s apart inside one cluster
                    Encode(Picture(), new[] { "-c:v", "libx264", "-g", "300", "-keyint_min", "1", "-sc_threshold", "0", "-force_key_frames", "0,0.1,0.2,0.3,1.3,1.4,3,5", "-pix_fmt", "yuv420p" });
                    break;
                case "cuesfront.mkv":
                    Encode(Picture(), Gop1, new[] { "-cues_to_front", "1" });
                    break;
                case "longclusters.mkv":
                    Encode(Picture("12"), Gop1, new[] { "-cluster_time_limit", "60000", "-cluster_size_limit", "50000000" });
                    break;
                case "twovideos.mkv":
                    Encode(Picture(), new[] { "-f", "lavfi", "-i", "testsrc2=size=160x120:rate=30:duration=6" }, new[] { "-map", "0", "-map", "1" }, Gop1, new[] { "-g:v:1", "45", "-keyint_min:v:1", "45" });
                    break;
                case "audiofirst.mkv":
                    Encode(Picture(), Tone(), new[] { "-map", "1:a", "-map", "0:v" }, Gop1, new[] { "-c:a", "aac" });
                    break;
                case "named.mp4":
                    File.Copy(Get("h264.mkv"), path, overwrite: true);
                    break;
                case "everyhalfsecond.mkv":
                    Encode(Picture(), new[] { "-c:v", "libx264", "-g", "15", "-keyint_min", "15", "-sc_threshold", "0", "-bf", "0", "-pix_fmt", "yuv420p" });
                    break;
                case "shortgop.mkv":
                    Encode(Picture(), Tone(), new[] { "-c:v", "libx264", "-g", "5", "-keyint_min", "5", "-sc_threshold", "0", "-bf", "2", "-pix_fmt", "yuv420p", "-c:a", "aac" });
                    break;
                case "quiet.mkv": // one picture every 3 s, a keyframe every third: each is decoded long before it is shown
                    Encode(Picture("60"), Tone("60"), new[] { "-vf", "select='not(mod(n,90))'", "-fps_mode", "vfr", "-c:v", "libx264", "-g", "3", "-keyint_min", "3", "-sc_threshold", "0", "-bf", "1", "-pix_fmt", "yuv420p", "-c:a", "aac" });
                    break;
                case "onereference.mkv": // x264 with one reference picture: its scene-cut I pictures are not marked keyframes
                    Encode(Cuts, new[] { "-c:v", "libx264", "-preset", "veryfast", "-tune", "zerolatency", "-pix_fmt", "yuv420p" });
                    break;
                case "scalingmatrices.mkv": // a High profile header with its own scaling lists, and three reference pictures
                    Encode(Picture(), new[] { "-c:v", "libx264", "-x264-params", "cqm=jvt:ref=3:bframes=0:keyint=30:min-keyint=30:scenecut=0", "-pix_fmt", "yuv420p" });
                    break;
                case "high444.mkv": // a High 4:4:4 header: its chroma format field and the extra flag
                    Encode(Picture(), new[] { "-c:v", "libx264", "-x264-params", "ref=2:bframes=0:keyint=30:min-keyint=30:scenecut=0", "-pix_fmt", "yuv444p" });
                    break;
                case "live.mkv":
                    Encode(Picture(), Gop1, new[] { "-live", "1" });
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(name), name, null);
            }

            return path;
        }
    }

    private bool Require()
    {
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfprobeExists, "ffprobe");
        FfmpegTestBinaries.Require(_output, FfmpegTestBinaries.FfmpegExists, "ffmpeg");
        return true;
    }

    private static string Committed(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Matroska", name);

    private async Task AssertReadAsync(string path)
    {
        var probe = SampleTableTestSupport.NewProbe();
        var scanned = await probe.ScanKeyframesFromPacketsForTestAsync(path);
        scanned.Count.Should().BeGreaterThan(1, "the fixture must have keyframes to compare");

        var read = MatroskaKeyframeIndex.TryRead(() => File.OpenRead(path), out var reason);
        read.Should().NotBeNull($"{Path.GetFileName(path)} is a shape the reader reads (declined: {reason})");
        read!.Keyframes.Should().Equal(scanned, "the Cues give ffprobe's keyframe times");

        var viaProbe = await probe.GetKeyframesAsync(path);
        probe.LastScanPath.Should().Be(KeyframeScanPath.Cues, $"{Path.GetFileName(path)}: both anchor windows agree with the Cues");
        viaProbe.Should().Equal(scanned);
    }

    private async Task AssertScannedAsync(string path)
    {
        var probe = SampleTableTestSupport.NewProbe();
        var scanned = await probe.ScanKeyframesFromPacketsForTestAsync(path);
        scanned.Should().NotBeEmpty();

        var viaProbe = await probe.GetKeyframesAsync(path);

        probe.LastScanPath.Should().Be(KeyframeScanPath.Packets);
        viaProbe.Should().Equal(scanned);
    }

    [SkippableTheory]
    [InlineData("h264.mkv")]
    [InlineData("nobframes.mkv")]
    [InlineData("bitexact.mkv")]
    [InlineData("opengop.mkv")]
    [InlineData("hevc.mkv")]
    [InlineData("av1.mkv")]
    [InlineData("aom.webm")]
    [InlineData("vp9.webm")]
    [InlineData("late.mkv")]
    [InlineData("uneven.mkv")]
    [InlineData("cuesfront.mkv")]
    [InlineData("longclusters.mkv")]
    [InlineData("twovideos.mkv")]
    [InlineData("audiofirst.mkv")]
    [InlineData("named.mp4")] // SPEC-004 I41: a Matroska file under an .mp4 name is read by its bytes
    [InlineData("scalingmatrices.mkv")]
    [InlineData("high444.mkv")]
    public async Task AnFfmpegMadeFile_IsReadFromItsCues_AsThePacketScanListsIt(string name)
    {
        Require();
        await AssertReadAsync(_files.Get(name));
    }

    [SkippableTheory]
    [InlineData("mkvmerge_h264.mkv")]
    [InlineData("mkvmerge_hevc.mkv")]
    [InlineData("mkvmerge_av1.mkv")]
    [InlineData("mkvmerge_vp9.webm")]
    [InlineData("mkvmerge_uneven.mkv")]
    [InlineData("mkvmerge_late.mkv")]
    [InlineData("mkvmerge_longclusters.mkv")]
    public async Task AnMkvmergeMadeFile_IsReadFromItsCues_AsThePacketScanListsIt(string name)
    {
        Require();
        await AssertReadAsync(Committed(name));
    }

    [SkippableFact]
    public async Task AnMkvmergeFileWithNoCues_IsDeclined_AndScanned()
    {
        Require();
        var path = Committed("mkvmerge_nocues.mkv");
        MatroskaKeyframeIndex.TryRead(() => File.OpenRead(path), out var reason).Should().BeNull();
        reason.Should().Be("no Cues element");

        await AssertScannedAsync(path);
    }

    [SkippableFact]
    public async Task CuesThatNameEveryFrame_AreRefusedByTheEndWindows()
    {
        // mkvmerge --cues 0:all: the reader cannot tell a cue for a plain frame from one for a keyframe, the head window can.
        Require();
        var path = Committed("mkvmerge_allcues.mkv");
        var read = MatroskaKeyframeIndex.TryRead(() => File.OpenRead(path), out var reason);
        read.Should().NotBeNull(reason);
        read!.Keyframes.Count.Should().BeGreaterThan(100, "precondition: a cue for every frame");

        await AssertScannedAsync(path);
    }

    [SkippableFact]
    public async Task ALiveRecording_WithNoCuesAndNoSizes_IsDeclined_AndScanned()
    {
        Require();
        var path = _files.Get("live.mkv");
        MatroskaKeyframeIndex.TryRead(() => File.OpenRead(path), out var reason).Should().BeNull();
        reason.Should().Be("a segment of unknown size (a live or unfinished recording)");

        await AssertScannedAsync(path);
    }

    [SkippableFact]
    public async Task H264WithOneReferencePicture_IsDeclined_SinceItsCuesMissKeyframesTheScanLists()
    {
        // The repro of the review: ffmpeg's H.264 parser marks a scene-cut I picture K by itself here; the muxer had no such mark.
        Require();
        var path = _files.Get("onereference.mkv");
        var probe = SampleTableTestSupport.NewProbe();
        var scanned = await probe.ScanKeyframesFromPacketsForTestAsync(path);
        scanned.Count.Should().BeGreaterThan(CuePoints(await File.ReadAllBytesAsync(path)).Count, "precondition: the Cues hold fewer");
        MatroskaKeyframeIndex.TryRead(() => File.OpenRead(path), out var reason).Should().BeNull();
        reason.Should().StartWith("H.264 with one reference picture");

        await AssertScannedAsync(path);
    }

    // ---- Damaged indexes: every one ends in the packet scan, with the file's right list ---------------------------------------

    [SkippableFact]
    public async Task ACueIndexThatIsLate_IsRefusedByTheEndWindows()
    {
        Require();
        var bytes = await File.ReadAllBytesAsync(_files.Get("h264.mkv"));
        MatroskaCues.Shift(bytes, 300).Should().BeGreaterThan(2);
        var path = _files.Write("late-index.mkv", bytes);
        MatroskaKeyframeIndex.TryRead(() => File.OpenRead(path), out var reason).Should().NotBeNull(reason);

        await AssertScannedAsync(path);
    }

    [SkippableFact]
    public async Task ACueIndexThinnedToOneEntryASecond_IsRefusedByTheEndWindows()
    {
        Require();
        var bytes = await File.ReadAllBytesAsync(_files.Get("everyhalfsecond.mkv"));
        var cuePoints = CuePoints(bytes);
        cuePoints.Should().HaveCountGreaterThan(8, "precondition");
        for (var i = 1; i < cuePoints.Count; i += 2)
        {
            bytes[cuePoints[i]] = 0xEC; // the cue point's one-byte id becomes a Void's, of the same size
        }

        var path = _files.Write("thinned.mkv", bytes);
        var read = MatroskaKeyframeIndex.TryRead(() => File.OpenRead(path), out var reason);
        read.Should().NotBeNull(reason);
        read!.Keyframes.Should().HaveCount((cuePoints.Count + 1) / 2);

        await AssertScannedAsync(path);
    }

    [SkippableFact]
    public async Task ATruncatedFile_IsDeclined_AndScanned()
    {
        Require();
        var bytes = await File.ReadAllBytesAsync(_files.Get("h264.mkv"));
        var path = _files.Write("truncated.mkv", bytes[..(bytes.Length * 2 / 3)]);
        MatroskaKeyframeIndex.TryRead(() => File.OpenRead(path), out var reason).Should().BeNull();
        reason.Should().Be("the segment runs past the end of the file (truncated)");

        await AssertScannedAsync(path);
    }

    [SkippableFact]
    public async Task ACueThatPointsOutsideTheFile_IsDeclined_AndScanned()
    {
        Require();
        var bytes = await File.ReadAllBytesAsync(_files.Get("h264.mkv"));
        var last = CuePoints(bytes)[^1];
        var position = Array.IndexOf(bytes, (byte)0xF1, last); // CueClusterPosition: id, size, value
        var width = bytes[position + 1] & 0x7F;
        width.Should().BeGreaterThanOrEqualTo(3, "precondition: all ones lies past the end of this small file");
        Array.Fill(bytes, (byte)0xFF, position + 2, width);
        var path = _files.Write("outside.mkv", bytes);
        MatroskaKeyframeIndex.TryRead(() => File.OpenRead(path), out var reason).Should().BeNull();
        reason.Should().Be("a cue points outside the file");

        await AssertScannedAsync(path);
    }

    [SkippableFact]
    public async Task ASegmentOfUnknownSize_IsDeclined_AndScanned()
    {
        Require();
        var bytes = await File.ReadAllBytesAsync(_files.Get("h264.mkv"));
        var segment = bytes.AsSpan().IndexOf(new byte[] { 0x18, 0x53, 0x80, 0x67 });
        bytes[segment + 4].Should().Be(0x01, "precondition: ffmpeg writes the size in eight bytes");
        Array.Fill(bytes, (byte)0xFF, segment + 5, 7);
        var path = _files.Write("unknown-size.mkv", bytes);
        MatroskaKeyframeIndex.TryRead(() => File.OpenRead(path), out var reason).Should().BeNull();
        reason.Should().Be("a segment of unknown size (a live or unfinished recording)");

        await AssertScannedAsync(path);
    }

    [SkippableFact]
    public async Task AFileFromAnUnmeasuredWriter_IsDeclined_AndScanned()
    {
        Require();
        var bytes = await File.ReadAllBytesAsync(_files.Get("h264.mkv"));
        var renamed = 0;
        for (var at = bytes.AsSpan().IndexOf("Lavf"u8); at >= 0; at = bytes.AsSpan().IndexOf("Lavf"u8))
        {
            bytes[at] = (byte)'X';
            renamed++;
        }

        renamed.Should().BeGreaterThan(0);
        var path = _files.Write("other-writer.mkv", bytes);
        MatroskaKeyframeIndex.TryRead(() => File.OpenRead(path), out var reason).Should().BeNull();
        reason.Should().StartWith("written by 'Xavf");

        await AssertScannedAsync(path);
    }

    /// <summary>Where each CuePoint element of an ffmpeg-made file starts.</summary>
    private static List<int> CuePoints(byte[] file)
    {
        var at = file.AsSpan().LastIndexOf(new byte[] { 0x1C, 0x53, 0xBB, 0x6B }) + 4;
        var size = Size(file, ref at);
        var end = at + size;
        var points = new List<int>();
        while (at < end)
        {
            var start = at;
            var id = file[at++];
            var body = Size(file, ref at);
            if (id == 0xBB)
            {
                points.Add(start);
            }

            at += body;
        }

        return points;
    }

    private static int Size(byte[] file, ref int at)
    {
        var length = 1;
        while ((file[at] & (0x80 >> (length - 1))) == 0)
        {
            length++;
        }

        long value = file[at] & (0xFF >> length);
        for (var i = 1; i < length; i++)
        {
            value = (value << 8) | file[at + i];
        }

        at += length;
        return checked((int)value);
    }

    // ---- The lag a Matroska keyframe is read with, against the whole-file scan's ------------------------------------------------

    [SkippableTheory]
    [InlineData("h264.mkv")]
    [InlineData("shortgop.mkv")]
    [InlineData("quiet.mkv")]
    [InlineData("uneven.mkv")]
    [InlineData("opengop.mkv")]
    [InlineData("hevc.mkv")]
    public async Task AKeyframesLag_IsTheWholeFileScans(string name)
    {
        Require();
        var path = _files.Get(name);
        var scanned = SampleTableTestSupport.NewProbe();
        scanned.KeyframeIndexReader = (_, _) => default; // the packet scan, which has every decoding time
        var keyframes = await scanned.GetKeyframesAsync(path);
        var points = await scanned.GetKeyframeSeekPointsAsync(path);
        points.Should().NotBeNull();
        var probe = SampleTableTestSupport.NewProbe();
        var lags = new List<TimeSpan?>();

        foreach (var keyframe in keyframes.Skip(1))
        {
            var lag = await probe.GetKeyframeLagAsync(path, keyframe);
            var point = points!.Where(p => p.Presentation == keyframe).Select(p => (TimeSpan?)(p.Presentation - p.Decoding)).FirstOrDefault();
            lag.Should().Be(point, $"{name} at {keyframe}");
            lags.Add(lag);
        }

        probe.LastScanPath.Should().Be(KeyframeScanPath.Cues, "precondition: the list came with no decoding times");
        lags.Should().Contain(l => l != null);
        if (name == "quiet.mkv")
        {
            lags.Should().Contain(l => l > TimeSpan.FromSeconds(1), "precondition: the shape the lag matters for");
        }
    }
}
