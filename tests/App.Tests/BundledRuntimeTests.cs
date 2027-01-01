using System;
using System.Diagnostics;
using System.IO;
using FluentAssertions;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-419 — a package says which .NET runtime it carries. A self-contained publish ships the runtime patch of the
/// SDK that built it, so a PC with an older SDK releases an older runtime, and the dependency audit does not see it.
/// <c>packaging/package.ps1</c> prints what <c>packaging/bundled-runtime.ps1</c> reads from the publish's
/// runtimeconfig.json. These run that script for real, under the Windows PowerShell the packaging script needs.
/// </summary>
public sealed class BundledRuntimeTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("vsj-runtime-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void ASelfContainedPublishNamesEachRuntimeItCarries()
    {
        var config = Config("""
            {"runtimeOptions":{"tfm":"net10.0","includedFrameworks":[
              {"name":"Microsoft.NETCore.App","version":"10.0.16"},
              {"name":"Microsoft.WindowsDesktop.App","version":"10.0.16"}]}}
            """);

        var run = Ask(config);

        run.Error.Should().BeEmpty();
        run.Exit.Should().Be(0);
        run.Output.Trim().Should().Be("Microsoft.NETCore.App 10.0.16, Microsoft.WindowsDesktop.App 10.0.16");
    }

    [Theory]
    [InlineData("""{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}""")]
    [InlineData("""{"runtimeOptions":{"tfm":"net10.0","includedFrameworks":[]}}""")]
    [InlineData("""{}""")]
    [InlineData("")]
    public void ABuildThatCarriesNoRuntimeIsRefused(string json)
    {
        var run = Ask(Config(json));

        run.Exit.Should().NotBe(0);
        run.Output.Trim().Should().BeEmpty("a package must not claim a runtime it does not carry");
        Unwrapped(run.Error).Should().Contain("names no included runtime");
    }

    [Fact]
    public void AMissingRuntimeConfigIsRefused()
    {
        var run = Ask(Path.Combine(_folder, "absent.runtimeconfig.json"));

        run.Exit.Should().NotBe(0);
        run.Output.Trim().Should().BeEmpty();
        Unwrapped(run.Error).Should().Contain("not found");
    }

    [Fact]
    public void ThePackageScriptAsksAfterItPublishesAndPrintsTheAnswer()
    {
        var script = File.ReadAllText(RepoPaths.Source("packaging", "package.ps1"));

        var publish = script.IndexOf("& $Dotnet publish", StringComparison.Ordinal);
        var asked = script.IndexOf("'bundled-runtime.ps1'", StringComparison.Ordinal);

        publish.Should().BeGreaterThan(0);
        asked.Should().BeGreaterThan(publish, "the runtime is the one this publish bundled");
        script.Should().Contain("Write-Step \"Bundled .NET runtime: $BundledRuntime\"");
    }

    private string Config(string json)
    {
        var path = Path.Combine(_folder, "App.runtimeconfig.json");
        File.WriteAllText(path, json);
        return path;
    }

    /// <summary>Windows PowerShell wraps an error at the console width, inside words too.</summary>
    private static string Unwrapped(string error) => error.Replace("\r", string.Empty).Replace("\n", string.Empty);

    private static (int Exit, string Output, string Error) Ask(string runtimeConfig)
    {
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[]
                 {
                     "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                     "-File", RepoPaths.Source("packaging", "bundled-runtime.ps1"),
                     "-RuntimeConfig", runtimeConfig,
                 })
        {
            start.ArgumentList.Add(argument);
        }

        // A run started from PowerShell 7 (a CI step) hands its module path down, and 5.1 then fails to load its own.
        start.Environment.Remove("PSModulePath");

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("bundled-runtime.ps1 did not end in 60 s");
        }

        return (process.ExitCode, output.Result, error.Result);
    }
}
