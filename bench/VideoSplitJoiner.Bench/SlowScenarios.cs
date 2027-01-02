using System.Diagnostics;
using System.Globalization;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Media;
using VideoSplitJoiner.Core.Split;
using VideoSplitJoiner.Core.Thumbnails;
using VideoSplitJoiner.Core.Waveform;

namespace VideoSplitJoiner.Bench;

/// <summary>
/// T-205: what the app's background readers cost an export, and each other, on a slow disk (<see cref="SlowDisk"/>). The real Core
/// services read the fixture through it; the parts are written to the bench's own drive, so a write never competes here.
/// </summary>
internal static class SlowScenarios
{
    private static TimeSpan S(double s) => TimeSpan.FromSeconds(s);

    public static async Task Run(BenchContext c, Fixture fx)
    {
        using var self = Process.GetCurrentProcess();
        using var disk = new SlowDisk();
        c.Results.Note($"slow disk model: {SlowDisk.MbPerSecond:0} MB/s, {SlowDisk.SeekMs:0} ms a seek, {SlowDisk.BlockBytes >> 10} KB a turn; reads only");
        var ts = Path.Combine(c.Work, $"slow-{fx.Key}.ts");
        try
        {
            Io.EnsureFreeSpace(c, new FileInfo(fx.Path).Length * 3, "the slow scenario");
            Directory.CreateDirectory(c.Work);
            var (_, remux) = await c.RunFfmpeg("-y", "-i", fx.Path, "-map", "0:v:0", "-map", "0:a:0", "-c", "copy", ts);
            if (!remux.Success)
            {
                throw new InvalidOperationException($"the remux to MPEG-TS exited {remux.ExitCode}");
            }

            c.Root.Resolve(ts);

            // The disk is what is measured: on a machine busy with other work every process here goes first, or the readers would be
            // too starved of processor time to get in each other's way. The priority rows below run as the app does.
            self.PriorityClass = ProcessPriorityClass.High;
            c.Ffmpeg.Started = c.Ffprobe.Started = First;
            await Export(c, fx, disk);
            await Load(c, fx, disk, fx.Path, string.Empty);
            await Load(c, fx, disk, ts, " of its .ts remux");
            await Scans(c, fx, disk, ts);
            AsTheAppRuns();
            await Priority(c, fx);
        }
        finally
        {
            AsTheAppRuns();
            Io.TryDelete(ts);
            Io.TryDelete(Path.Combine(c.Work, "split-slow"));
        }

        void AsTheAppRuns()
        {
            self.PriorityClass = ProcessPriorityClass.Normal;
            c.Ffmpeg.Started = c.Ffprobe.Started = null;
        }
    }

    private static void First(Process child)
    {
        try
        {
            child.PriorityClass = ProcessPriorityClass.High;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // It has ended already.
        }
    }

    /// <summary>The full split alone, then beside each reader for as long as it runs.</summary>
    private static async Task Export(BenchContext c, Fixture fx, SlowDisk disk)
    {
        var probe = c.NewProbe();
        await probe.ProbeAsync(fx.Path);
        await probe.GetKeyframesAsync(fx.Path);
        var source = disk.Serve("source", fx.Path);
        var other = disk.Serve("other", fx.Path);
        var onSource = new SwappedRunner(c, fx.Path, source);
        var onOther = new SwappedRunner(c, fx.Path, other);

        // The same file, and for the row pictures another one on the same disk: a Bulk row that is not the one being cut.
        var cases = new (string Name, Func<CancellationToken, Task>? Reader)[]
        {
            ("alone", null),
            ("+ waveform", ct => new FfmpegWaveformService(onSource, c.NewTempDir("wf")).GetPeaksAsync(fx.Path, 1800, ct)),
            ("+ hover pictures, one after another", ct => Grabs(c, fx, onSource, 160, 1, ct)),
            ("+ row pictures, 3 at a time", ct => Grabs(c, fx, onOther, 64, 3, ct)),
            ("+ preview playing", ct => onSource.RunAsync(
                FfmpegArgs.ForFfmpeg().Raw("-re").Input(fx.Path).Raw("-c", "copy", "-f", "null").Output("-"), ct: ct)),
        };

        for (var run = 1; run <= c.Runs; run++)
        {
            foreach (var (name, reader) in cases)
            {
                var dir = Path.Combine(c.Work, "split-slow");
                Io.TryDelete(dir);
                Directory.CreateDirectory(dir);
                disk.TakeCounts();
                using var stop = new CancellationTokenSource();
                var mark = JobAccounting.Mark();
                var sw = Stopwatch.StartNew();
                double? readerDone = null;
                var background = reader is null ? Task.CompletedTask : Task.Run(async () =>
                {
                    await Quietly(reader(stop.Token));
                    readerDone = stop.IsCancellationRequested ? null : sw.Elapsed.TotalSeconds;
                });
                var engine = new SplitEngine(onSource, probe, c.Log);
                await engine.SplitAsync(
                    new SplitRequest(fx.Path, fx.Cuts.Select(S).ToList(), dir, SplitRequest.DefaultNamingPattern, Overwrite: true, null),
                    null, CancellationToken.None, null, null);
                var took = sw.Elapsed.TotalSeconds;
                await stop.CancelAsync();
                await background;
                c.Results.Add("split", $"SLOW export {name}", fx.Key, "slow", run, took, JobAccounting.Since(mark),
                    Counts(disk) + (reader is null ? string.Empty : readerDone is { } d ? $"; the reader ended at {Sec(d)}s" : "; the reader ran throughout"));
            }
        }
    }

    /// <summary>The load's two readers at once (before T-205), then the waveform after the keyframes.</summary>
    private static async Task Load(BenchContext c, Fixture fx, SlowDisk disk, string path, string what)
    {
        var url = disk.Serve("load", path);
        for (var run = 1; run <= c.Runs; run++)
        {
            foreach (var inTurn in new[] { false, true })
            {
                var runner = new SwappedRunner(c, path, url);
                var probe = new MediaProbe(runner);
                var waveforms = new FfmpegWaveformService(runner, c.NewTempDir("wf"));
                await probe.ProbeAsync(path);
                disk.TakeCounts();
                var mark = JobAccounting.Mark();
                var sw = Stopwatch.StartNew();
                var scan = Timed(probe.GetKeyframesAsync(path), sw);
                if (inTurn)
                {
                    await scan;
                }

                var wave = Timed(waveforms.GetPeaksAsync(path, 1800, CancellationToken.None), sw);
                var (scanned, drawn) = (await scan, await wave);
                c.Results.Add("split", $"SLOW load{what}: keyframes ready, waveform {(inTurn ? "after them" : "beside them")}", fx.Key, "slow", run, scanned,
                    JobAccounting.Since(mark), $"via {probe.LastScanPath}; waveform drawn at {Sec(drawn)}s; {Counts(disk)}");
            }
        }
    }

    /// <summary>Three whole-file keyframe scans (the packet scan a .ts or a declined file takes) on one disk: at once, then in turn.</summary>
    private static async Task Scans(BenchContext c, Fixture fx, SlowDisk disk, string ts)
    {
        var urls = Enumerable.Range(1, 3).Select(i => disk.Serve("scan" + i, ts)).ToList();
        Task Scan(string url) => c.RunFfprobe("-select_streams", "v:0", "-show_packets", "-show_entries", "packet=pts_time,dts_time,flags",
            "-print_format", "json", "-i", url);

        for (var run = 1; run <= c.Runs; run++)
        {
            foreach (var inTurn in new[] { false, true })
            {
                disk.TakeCounts();
                var done = new List<double>();
                var mark = JobAccounting.Mark();
                var sw = Stopwatch.StartNew();
                if (inTurn)
                {
                    foreach (var url in urls)
                    {
                        done.Add(await Timed(Scan(url), sw));
                    }
                }
                else
                {
                    done.AddRange(await Task.WhenAll(urls.Select(u => Timed(Scan(u), sw))));
                }

                c.Results.Add("bulk", $"SLOW 3 whole-file scans {(inTurn ? "in turn" : "at once")}", fx.Key, "slow", run, done.Max(),
                    JobAccounting.Since(mark), $"ready at {string.Join(" / ", done.Order().Select(Sec))}s; {Counts(disk)}");
            }
        }
    }

    /// <summary>
    /// Processor time alone, on the real drive: the Exact head's encode beside pictures taken 3 at a time, at normal and then at
    /// below-normal priority.
    /// </summary>
    private static async Task Priority(BenchContext c, Fixture fx)
    {
        var probe = c.NewProbe();
        if (await probe.ProbeAsync(fx.Path) is not ProbeResult.ProbeSucceeded { Info: var info }
            || !SmartCutArgsBuilder.TryResolveEncoders(info, out var encoder, out _, out _))
        {
            c.Results.Note($"slow {fx.Key}: no Exact head to time");
            return;
        }

        var start = fx.SmartAt[0];
        var end = S(fx.Keyframes.First(k => k > start));
        for (var run = 1; run <= c.Runs; run++)
        {
            foreach (var (name, normal) in new (string, bool?)[] { ("alone", null), ("+ pictures at normal priority", true), ("+ pictures below normal", false) })
            {
                var dir = c.NewTempDir("head");
                using var stop = new CancellationTokenSource();
                var background = normal is { } n
                    ? Quietly(Grabs(c, fx, new SwappedRunner(c, fx.Path, fx.Path, n), 64, 3, stop.Token))
                    : Task.CompletedTask;
                var (took, usage) = await Meter.Run(() => c.Ffmpeg.RunAsync(
                    SmartCutArgsBuilder.HeadReencode(fx.Path, S(start), end, info, encoder!, Path.Combine(dir, "head" + Path.GetExtension(fx.Path)))));
                await stop.CancelAsync();
                await background;
                c.Results.Add("bulk", $"Exact head {name}", fx.Key, "warm", run, took, usage);
            }
        }
    }

    /// <summary>New pictures, <paramref name="atOnce"/> at a time, until cancelled: every one its own ffmpeg run.</summary>
    private static async Task Grabs(BenchContext c, Fixture fx, IFfmpegRunner runner, int width, int atOnce, CancellationToken ct)
    {
        var service = new FfmpegThumbnailService(runner, c.NewTempDir("th"));
        var next = -1;
        await Task.WhenAll(Enumerable.Range(0, atOnce).Select(async _ =>
        {
            while (!ct.IsCancellationRequested)
            {
                // 37 steps a time around the file: neighbours are far apart, and no time comes twice within a run.
                var k = Interlocked.Increment(ref next);
                await service.GetExactThumbnailAsync(fx.Path, S((k * 37.013) % (fx.Duration - 1)), width, ct);
            }
        }));
    }

    private static async Task<double> Timed(Task work, Stopwatch sw)
    {
        await work.ConfigureAwait(false);
        return sw.Elapsed.TotalSeconds;
    }

    private static async Task Quietly(Task work)
    {
        try
        {
            await work.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static string Counts(SlowDisk disk)
    {
        var (bytes, seeks) = disk.TakeCounts();
        return $"{Io.Mb(bytes)} off the disk in {seeks} seeks";
    }

    private static string Sec(double s) => s.ToString("0.00", CultureInfo.InvariantCulture);
}
