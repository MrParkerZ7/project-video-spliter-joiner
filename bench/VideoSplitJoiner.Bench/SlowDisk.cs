using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using VideoSplitJoiner.Core.Ffmpeg;

namespace VideoSplitJoiner.Bench;

/// <summary>
/// T-205: a throttled read source, the bench's stand-in for a spinning disk. It serves files the guard let through over
/// loopback HTTP, every block passing one model of a disk with one head: a seek whenever the reader or the offset changes, plus
/// the block's bytes over the disk's rate. ffmpeg reads the URL as it would the file, so two readers on one source slow each other
/// down the way two readers on one spinning disk do. A model, not a disk: it holds no writes, no elevator and no file cache.
/// </summary>
internal sealed class SlowDisk : IDisposable
{
    /// <summary>A 7200 rpm desktop disk: about 150 MB/s in sequence, about 12 ms for a seek and the half turn after it.</summary>
    public const double MbPerSecond = 150;

    public const double SeekMs = 12;

    /// <summary>How much one reader gets before another is served: Windows' read-ahead on a file read in sequence.</summary>
    public const int BlockBytes = 512 << 10;

    private static readonly long Late = Stopwatch.Frequency / 10;

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
    private readonly object _head = new();
    private long _busyUntil = Stopwatch.GetTimestamp();
    private (string File, long Offset) _at = (string.Empty, 0);
    private long _bytes;
    private int _seeks;
    private volatile bool _stopped;

    public SlowDisk()
    {
        _ = timeBeginPeriod(1);
        _listener.Start();
        new Thread(Accept) { IsBackground = true, Name = "slow disk" }.Start();
    }

    /// <summary>What was read from the disk since the last call: bytes and seeks.</summary>
    public (long Bytes, int Seeks) TakeCounts()
    {
        lock (_head)
        {
            var taken = (_bytes, _seeks);
            (_bytes, _seeks) = (0, 0);
            return taken;
        }
    }

    /// <summary>
    /// The URL <paramref name="path"/> (already through the fixture root's guard) is served at. <paramref name="name"/> is its place on
    /// the disk: one file served under two names is two files, a seek apart.
    /// </summary>
    public string Serve(string name, string path)
    {
        var key = name + Path.GetExtension(path);
        lock (_files)
        {
            _files[key] = path;
        }

        return string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/{key}");
    }

    public void Dispose()
    {
        _stopped = true;
        _listener.Stop();
        _ = timeEndPeriod(1);
    }

    private void Accept()
    {
        while (!_stopped)
        {
            try
            {
                var client = _listener.AcceptTcpClient();
                new Thread(() => Answer(client)) { IsBackground = true, Name = "slow disk reader", Priority = ThreadPriority.Highest }.Start();
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
        }
    }

    private void Answer(TcpClient client)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                client.SendBufferSize = 64 << 10; // little beyond what the reader asked for is taken off the disk
                using var net = client.GetStream();
                var (key, from) = ReadRequest(net);
                string? path;
                lock (_files)
                {
                    _files.TryGetValue(key, out path);
                }

                if (path is null)
                {
                    net.Write(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                    return;
                }

                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
                var length = file.Length;
                if (from >= length)
                {
                    net.Write(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture,
                        $"HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */{length}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")));
                    return;
                }

                net.Write(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture,
                    $"HTTP/1.1 206 Partial Content\r\nAccept-Ranges: bytes\r\nContent-Type: application/octet-stream\r\nContent-Range: bytes {from}-{length - 1}/{length}\r\nContent-Length: {length - from}\r\nConnection: close\r\n\r\n")));

                file.Position = from;
                var buffer = new byte[BlockBytes];
                while (!_stopped)
                {
                    var at = file.Position;
                    var got = file.Read(buffer, 0, buffer.Length);
                    if (got <= 0)
                    {
                        return;
                    }

                    WaitForHead(key, at, got);
                    net.Write(buffer, 0, got);
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
            // The reader went away: it seeked, finished or was killed.
        }
    }

    /// <summary>The path and the range start of one GET.</summary>
    private static (string Key, long From) ReadRequest(Stream net)
    {
        var text = new StringBuilder();
        while (!text.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            var b = net.ReadByte();
            if (b < 0 || text.Length > 16384)
            {
                throw new IOException("no request");
            }

            text.Append((char)b);
        }

        var lines = text.ToString().Split("\r\n");
        var key = lines[0].Split(' ')[1].TrimStart('/');
        var range = lines.FirstOrDefault(l => l.StartsWith("Range: bytes=", StringComparison.OrdinalIgnoreCase));
        var from = range is null ? 0 : long.Parse(range["Range: bytes=".Length..].Split('-')[0], CultureInfo.InvariantCulture);
        return (key, from);
    }

    /// <summary>Take the head for one block, in the order asked, and return when the block would be off the disk.</summary>
    private void WaitForHead(string file, long offset, int bytes)
    {
        long until;
        lock (_head)
        {
            var seconds = bytes / (MbPerSecond * 1e6);
            if (_at != (file, offset))
            {
                seconds += SeekMs / 1000;
                _seeks++;
            }

            _at = (file, offset + bytes);
            _bytes += bytes;

            // A short gap since the last block is this process woken late, not an idle disk, so it is not lost: on a busy machine the
            // model keeps its rate. A longer one is a disk nobody asked anything of.
            var now = Stopwatch.GetTimestamp();
            var from = now - _busyUntil < Late ? _busyUntil : now;
            _busyUntil = from + (long)(seconds * Stopwatch.Frequency);
            until = _busyUntil;
        }

        while (true)
        {
            var left = (until - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency;
            if (left <= 0)
            {
                return;
            }

            if (left > 0.003)
            {
                Thread.Sleep((int)(left * 1000) - 2);
            }
            else
            {
                Thread.Yield();
            }
        }
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint ms);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint ms);
}

/// <summary>
/// The app's own runners with one path swapped for another just before the process starts (T-205), so a Core service reads a file through
/// <see cref="SlowDisk"/>. With <c>normalPriority</c> a best-effort run is started as any other: the "before" of its priority.
/// </summary>
internal sealed class SwappedRunner(BenchContext c, string path, string url, bool normalPriority = false) : IFfmpegRunner, IFfprobeRunner
{
    public Task<FfmpegResult> RunAsync(FfmpegArgs args, TimeSpan? totalDuration = null, IProgress<double>? progress = null, CancellationToken ct = default) =>
        c.Ffmpeg.RunAsync(Swap(args, FfmpegArgs.ForFfmpeg()), totalDuration, progress, ct);

    public Task<string> RunJsonAsync(FfmpegArgs args, CancellationToken ct = default) =>
        c.Ffprobe.RunJsonAsync(Swap(args, FfmpegArgs.ForFfprobe()), ct);

    private FfmpegArgs Swap(FfmpegArgs args, FfmpegArgs fresh)
    {
        var swapped = fresh.Raw(args.ToList().Skip(fresh.ToList().Count).Select(a => a == path ? url : a).ToArray());
        return args.IsBestEffort && !normalPriority ? swapped.BestEffort() : swapped;
    }
}
