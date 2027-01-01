using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-417 - the FFmpeg the app ships is one named build, checked by its SHA-256 before it is unpacked, and every package
/// says which build it carries.
///
/// <para>The real scripts run here, copied into a throwaway repository beside a pin of their own, against a small archive
/// served from this machine. Nothing is downloaded from the internet and nothing is built: <c>package.ps1</c> is given a
/// stand-in for <c>dotnet</c> that only writes the exe it looks for.</para>
/// </summary>
public sealed class FfmpegPinTests : IDisposable
{
    private const string Record = "ffmpeg-build.txt";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "vsj-t417-" + Guid.NewGuid().ToString("N"));

    private string Packaging => Path.Combine(_root, "packaging");

    private string Shared => Path.Combine(_root, "ffmpeg-shared");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    // ---- the repository's own pin -------------------------------------------------------------------------------

    [Fact]
    public void The_pin_names_one_dated_build_and_its_hash()
    {
        var (url, sha) = ReadPin(RepoPaths.Source("packaging", "ffmpeg-pin.txt"));

        url.Should().MatchRegex(
            @"^https://github\.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/autobuild-\d{4}-\d\d-\d\d-\d\d-\d\d/ffmpeg-n7\.1[^/]*-win64-gpl-shared-7\.1\.zip$",
            "a moving 'latest' address gives another file tomorrow, and the preview binds to ffmpeg 7.x");
        sha.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public void The_notices_shipped_with_the_app_name_the_pinned_build()
    {
        var (url, sha) = ReadPin(RepoPaths.Source("packaging", "ffmpeg-pin.txt"));
        var notices = File.ReadAllText(RepoPaths.Source("THIRD-PARTY-NOTICES.md"));

        notices.Should().Contain(url.Split('/').Last()).And.Contain(url.Split('/')[^2]).And.Contain(sha);
    }

    // ---- the fetch scripts --------------------------------------------------------------------------------------

    [SkippableTheory]
    [InlineData("ps1")]
    [InlineData("sh")]
    public void A_fetch_unpacks_the_build_whose_hash_matches_and_records_it(string shell)
    {
        using var server = new OneFileServer(Archive("avcodec-61.dll", "avutil-59.dll", "ffmpeg.exe", "ffprobe.exe"));
        Stage(server.Url, server.Sha256);

        var run = Fetch(shell);

        run.Exit.Should().Be(0, run.Output);
        Names(Shared).Should().BeEquivalentTo("avcodec-61.dll", "avutil-59.dll", "ffmpeg.exe", "ffprobe.exe", Record);
        var record = File.ReadAllLines(Path.Combine(Shared, Record));
        record.Should().Contain("url=" + server.Url).And.Contain("sha256=" + server.Sha256);
        record.Should().Contain($"file={Hash(File.ReadAllBytes(Path.Combine(Shared, "ffmpeg.exe")))}  ffmpeg.exe");
    }

    [SkippableTheory]
    [InlineData("ps1")]
    [InlineData("sh")]
    public void A_fetch_refuses_a_file_whose_hash_differs_and_changes_nothing(string shell)
    {
        using var server = new OneFileServer(Archive("avcodec-61.dll", "ffmpeg.exe", "ffprobe.exe"));
        Stage(server.Url, new string('0', 64));
        Directory.CreateDirectory(Shared);
        File.WriteAllText(Path.Combine(Shared, "avcodec-61.dll"), "the one before");

        var run = Fetch(shell);

        run.Exit.Should().NotBe(0, run.Output);
        run.Output.Should().Contain("SHA-256 mismatch");
        Names(Shared).Should().BeEquivalentTo("avcodec-61.dll");
        File.ReadAllText(Path.Combine(Shared, "avcodec-61.dll")).Should().Be("the one before");
    }

    [SkippableTheory]
    [InlineData("ps1")]
    [InlineData("sh")]
    public void A_build_named_by_address_alone_is_refused(string shell)
    {
        using var server = new OneFileServer(Archive("avcodec-61.dll", "ffmpeg.exe", "ffprobe.exe"));
        Stage(server.Url, server.Sha256);

        var run = shell == "ps1"
            ? Run("powershell", Script("fetch-ffmpeg-shared.ps1", "-Url", server.Url))
            : Run(Bash(), Slashes(Path.Combine(Packaging, "fetch-ffmpeg-shared.sh")), server.Url);

        run.Exit.Should().NotBe(0, run.Output);
        run.Output.Should().Contain("SHA-256");
        Directory.Exists(Shared).Should().BeFalse();
        server.Requests.Should().Be(0, "nothing is downloaded that could not be checked");
    }

    [SkippableTheory]
    [InlineData("ps1")]
    [InlineData("sh")]
    public void A_later_fetch_leaves_no_file_of_the_build_before(string shell)
    {
        using var first = new OneFileServer(Archive("avcodec-61.dll", "postproc-58.dll", "ffmpeg.exe", "ffprobe.exe"));
        Stage(first.Url, first.Sha256);
        Fetch(shell).Exit.Should().Be(0);
        File.WriteAllText(Path.Combine(Shared, "README.md"), "kept");
        File.WriteAllText(Path.Combine(Shared, "avdevice-99.dll"), "left by hand, listed by no record");

        using var second = new OneFileServer(Archive("avcodec-61.dll", "ffmpeg.exe", "ffprobe.exe"));
        Stage(second.Url, second.Sha256);
        var run = Fetch(shell);

        run.Exit.Should().Be(0, run.Output);
        Names(Shared).Should().BeEquivalentTo("avcodec-61.dll", "ffmpeg.exe", "ffprobe.exe", "README.md", Record);
    }

    [SkippableTheory]
    [InlineData("ps1")]
    [InlineData("sh")]
    public void A_fetch_over_a_file_in_use_changes_nothing(string shell)
    {
        using var server = new OneFileServer(Archive("avcodec-61.dll", "avutil-59.dll", "ffmpeg.exe", "ffprobe.exe"));
        Stage(server.Url, server.Sha256);
        Fetch(shell).Exit.Should().Be(0);
        var before = Names(Shared).OrderBy(name => name).ToDictionary(name => name, name => File.ReadAllText(Path.Combine(Shared, name)));
        (int Exit, string Output) run;

        // Held as a loaded library is: others may read it, nobody may write it.
        using (new FileStream(Path.Combine(Shared, "avutil-59.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            run = Fetch(shell);
        }

        run.Exit.Should().NotBe(0, run.Output);
        run.Output.Should().Contain("in use");
        Names(Shared).OrderBy(name => name).ToDictionary(name => name, name => File.ReadAllText(Path.Combine(Shared, name)))
            .Should().Equal(before);
    }

    // ---- package.ps1 --------------------------------------------------------------------------------------------

    [Fact]
    public void A_package_carries_the_record_of_its_ffmpeg()
    {
        using var server = new OneFileServer(Archive("avcodec-61.dll", "ffmpeg.exe", "ffprobe.exe"));
        Stage(server.Url, server.Sha256);
        Fetch("ps1").Exit.Should().Be(0);

        var run = Package();

        run.Exit.Should().Be(0, run.Output);
        var carried = File.ReadAllLines(Path.Combine(_root, "dist", "publish", "ffmpeg", Record));
        carried.Should().Equal(File.ReadAllLines(Path.Combine(Shared, Record)));
        using var zip = ZipFile.OpenRead(Path.Combine(_root, "dist", "VideoSplitJoiner-v9.9.9-win-x64.zip"));
        zip.Entries.Select(e => e.FullName.Replace('\\', '/')).Should().Contain("ffmpeg/" + Record);
    }

    [Theory]
    [InlineData("no record")]
    [InlineData("a file changed")]
    [InlineData("a file added")]
    [InlineData("a file gone")]
    [InlineData("another build")]
    [InlineData("the folder named by FfmpegSource")]
    public void Packaging_refuses_a_default_folder_that_is_not_the_pinned_build(string wrong)
    {
        using var server = new OneFileServer(Archive("avcodec-61.dll", "avutil-59.dll", "ffmpeg.exe", "ffprobe.exe"));
        Stage(server.Url, server.Sha256);
        Fetch("ps1").Exit.Should().Be(0);
        switch (wrong)
        {
            case "no record": File.Delete(Path.Combine(Shared, Record)); break;
            case "a file changed": File.WriteAllText(Path.Combine(Shared, "avutil-59.dll"), "swapped"); break;
            case "a file added": File.WriteAllText(Path.Combine(Shared, "extra.dll"), "dropped in"); break;
            case "a file gone": File.Delete(Path.Combine(Shared, "avutil-59.dll")); break;
            case "another build": Stage(server.Url, new string('1', 64)); break;
            case "the folder named by FfmpegSource": File.Delete(Path.Combine(Shared, Record)); break;
        }

        // Naming the repository's own folder is not a way round the pin.
        var run = wrong == "the folder named by FfmpegSource" ? Package("-FfmpegSource", Shared + "\\") : Package();

        run.Exit.Should().NotBe(0, run.Output);
        run.Output.Should().Contain("not the pinned build");
        Directory.Exists(Path.Combine(_root, "dist")).Should().BeFalse("it stops before anything is built or deleted");
    }

    [Fact]
    public void A_folder_named_with_FfmpegSource_is_packaged_and_says_it_is_not_recorded()
    {
        Stage("http://localhost:9/unused.zip", new string('0', 64));
        var own = Directory.CreateDirectory(Path.Combine(_root, "own-build")).FullName;
        foreach (var name in new[] { "avcodec-61.dll", "ffmpeg.exe", "ffprobe.exe" })
        {
            File.WriteAllText(Path.Combine(own, name), name);
        }

        var run = Package("-FfmpegSource", own);

        run.Exit.Should().Be(0, run.Output);
        File.ReadAllText(Path.Combine(_root, "dist", "publish", "ffmpeg", Record))
            .Should().Contain("not recorded").And.NotContain(_root, "a package says nothing about the machine that made it");
    }

    [Theory]
    [InlineData("file:///C:/Users/somebody/build.zip")]
    [InlineData("https://example.invalid/build.zip?token=secret")]
    [InlineData("https://somebody:secret@example.invalid/build.zip")]
    public void A_package_carries_no_local_or_signed_address(string address)
    {
        using var server = new OneFileServer(Archive("avcodec-61.dll", "ffmpeg.exe", "ffprobe.exe"));
        Stage(server.Url, server.Sha256);
        Fetch("ps1").Exit.Should().Be(0);
        var own = Path.Combine(_root, "own-build");
        Directory.Move(Shared, own);
        var record = Path.Combine(own, Record);
        File.WriteAllLines(record, File.ReadAllLines(record).Select(l => l.StartsWith("url=", StringComparison.Ordinal) ? "url=" + address : l));

        var run = Package("-FfmpegSource", own);

        run.Exit.Should().Be(0, run.Output);
        File.ReadAllLines(Path.Combine(_root, "dist", "publish", "ffmpeg", Record))
            .Should().Contain("url=not recorded (a local or signed address)").And.Contain("sha256=" + server.Sha256)
            .And.NotContain(line => line.Contains(address));
    }

    // ---- the throwaway repository -------------------------------------------------------------------------------

    /// <summary>Copy the real scripts into the throwaway repository and give them a pin of their own.</summary>
    private void Stage(string url, string sha)
    {
        Directory.CreateDirectory(Packaging);
        foreach (var name in new[] { "fetch-ffmpeg-shared.ps1", "fetch-ffmpeg-shared.sh", "ffmpeg-record.ps1", "package.ps1", "bundled-runtime.ps1" })
        {
            var from = RepoPaths.Source("packaging", name);
            if (File.Exists(from))
            {
                File.Copy(from, Path.Combine(Packaging, name), overwrite: true);
            }
        }

        // CRLF, as git checks a text file out on Windows: both scripts have to read it so.
        File.WriteAllText(Path.Combine(Packaging, "ffmpeg-pin.txt"), $"# a pin\r\nurl={url}\r\nsha256={sha}\r\n");
        File.WriteAllText(
            Path.Combine(_root, "Directory.Build.props"),
            "<Project><PropertyGroup><Version>9.9.9</Version></PropertyGroup></Project>");
        File.WriteAllText(Path.Combine(_root, "THIRD-PARTY-NOTICES.md"), "notices");
        File.WriteAllText(
            Path.Combine(_root, "runtimeconfig.json"),
            """{"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"}]}}""");

        // A stand-in for the two things package.ps1 asks of dotnet: publish (write the exe) and msbuild (name that file).
        File.WriteAllText(
            Path.Combine(_root, "dotnet.cmd"),
            "@echo off\r\nif \"%~1\"==\"msbuild\" goto ask\r\n:next\r\nif \"%~1\"==\"\" exit /b 1\r\nif \"%~1\"==\"-o\" goto out\r\nshift\r\ngoto next\r\n"
            + ":out\r\necho stub> \"%~2\\VideoSplitJoiner.App.exe\"\r\nexit /b 0\r\n:ask\r\necho %~dp0runtimeconfig.json\r\nexit /b 0\r\n");
    }

    private (int Exit, string Output) Fetch(string shell) => shell == "ps1"
        ? Run("powershell", Script("fetch-ffmpeg-shared.ps1"))
        : Run(Bash(), Slashes(Path.Combine(Packaging, "fetch-ffmpeg-shared.sh")));

    private (int Exit, string Output) Package(params string[] more) =>
        Run("powershell", Script("package.ps1", new[] { "-Dotnet", Path.Combine(_root, "dotnet.cmd") }.Concat(more).ToArray()));

    private string[] Script(string name, params string[] arguments) =>
        new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(Packaging, name) }.Concat(arguments).ToArray();

    /// <summary>Git's own bash, found beside git.exe. The system folder's bash.exe starts Linux, which is not meant.</summary>
    private static string Bash()
    {
        var bash = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(folder => File.Exists(Path.Combine(folder, "git.exe")))
            .Select(folder => Path.GetFullPath(Path.Combine(folder, "..", "bin", "bash.exe")))
            .FirstOrDefault(File.Exists);
        Skip.If(bash is null, "Git for Windows' bash was not found beside git.exe on PATH.");
        return bash!;
    }

    private static string Slashes(string path) => path.Replace('\\', '/');

    private static (int Exit, string Output) Run(string file, params string[] arguments)
    {
        var start = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        // A run started from PowerShell 7 (a CI step) hands its module path down, and 5.1 then fails to load its own.
        start.Environment.Remove("PSModulePath");

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(120_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{file} did not end in two minutes.");
        }

        // PowerShell wraps a thrown message at its window's width: read it as one line of single spaces.
        var text = output.GetAwaiter().GetResult() + error.GetAwaiter().GetResult();
        return (process.ExitCode, Regex.Replace(text.Replace("\r", string.Empty).Replace("\n", string.Empty), " {2,}", " "));
    }

    private static (string Url, string Sha256) ReadPin(string path)
    {
        var lines = File.ReadAllLines(path);
        return (
            lines.Single(line => line.StartsWith("url=", StringComparison.Ordinal))[4..].Trim(),
            lines.Single(line => line.StartsWith("sha256=", StringComparison.Ordinal))[7..].Trim());
    }

    private static IEnumerable<string> Names(string folder) =>
        Directory.EnumerateFiles(folder).Select(path => Path.GetFileName(path)!);

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    /// <summary>A zip laid out as the real one is: a folder holding bin/ with the libraries and the two tools.</summary>
    private static byte[] Archive(params string[] names)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in names)
            {
                using var entry = zip.CreateEntry("ffmpeg-build/bin/" + name).Open();
                entry.Write(Encoding.ASCII.GetBytes("stand-in for " + name));
            }
        }

        return memory.ToArray();
    }

    private sealed class OneFileServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private int _requests;

        public OneFileServer(byte[] body)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            Url = $"http://localhost:{port}/build.zip";
            Sha256 = Hash(body);
            _listener.Prefixes.Add($"http://localhost:{port}/");
            _listener.Start();
            _ = Serve(body);
        }

        public string Url { get; }

        public string Sha256 { get; }

        public int Requests => _requests;

        public void Dispose() => _listener.Close();

        private async Task Serve(byte[] body)
        {
            try
            {
                while (_listener.IsListening)
                {
                    var context = await _listener.GetContextAsync().ConfigureAwait(false);
                    System.Threading.Interlocked.Increment(ref _requests);
                    context.Response.ContentLength64 = body.Length;
                    await context.Response.OutputStream.WriteAsync(body).ConfigureAwait(false);
                    context.Response.Close();
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                // the test is over
            }
        }
    }
}
