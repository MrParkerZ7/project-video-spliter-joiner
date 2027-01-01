using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-426 — the release is two jobs. <c>build</c> runs tools it downloads, so it is never given
/// <c>RELEASE_PAT</c>; <c>publish</c> alone is, and it publishes only files that match the checksums
/// <c>build</c> handed over, under a version it works out itself.
///
/// <para>T-428: <c>build</c> is given no token for the private docs repository either, so it has no docs and its test
/// step leaves out the one class that reads them.</para>
///
/// <para>The workflow cannot be run here (it needs the secrets, and a run publishes), so the two checksum
/// scripts are read out of it and run by Windows PowerShell on stand-in files. The runner uses PowerShell 7.</para>
/// </summary>
public sealed class ReleaseWorkflowTests : IDisposable
{
    private const string Setup = "dist/VideoSplitJoiner-v9.8.7-setup.exe";
    private const string Zip = "dist/VideoSplitJoiner-v9.8.7-win-x64.zip";
    private const string Sums = "dist/SHA256SUMS.txt";

    /// <summary>
    /// The whole publish job but for its check script and its actions' commits. Anything added or changed in it is a
    /// change to what runs beside the token, so it is made here too.
    /// </summary>
    private const string PublishJob = """
        needs: build
        runs-on: ubuntu-latest
        timeout-minutes: 15
        permissions: {}
        steps:
          - uses: actions/download-artifact
            with: { name: release, path: dist }
          - id: check
            shell: pwsh
            env:
              INPUT_VERSION: '${{ github.event.inputs.version }}'
              EXPECTED_SUMS: '${{ needs.build.outputs.sums }}'
            run: <script>
          - if: env.RELEASE_PAT != ''
            env:
              RELEASE_PAT: '${{ secrets.RELEASE_PAT }}'
            uses: softprops/action-gh-release
            with:
              repository: MrParkerZ7/installer-video-spliter-joiner
              token: '${{ secrets.RELEASE_PAT }}'
              tag_name: 'v${{ steps.check.outputs.version }}'
              name: 'v${{ steps.check.outputs.version }}'
              generate_release_notes: true
              files: |
                dist/VideoSplitJoiner-v${{ steps.check.outputs.version }}-setup.exe
                dist/VideoSplitJoiner-v${{ steps.check.outputs.version }}-win-x64.zip
                dist/SHA256SUMS.txt
          - if: env.RELEASE_PAT == ''
            env:
              RELEASE_PAT: '${{ secrets.RELEASE_PAT }}'
            run: <script>
        """;

    /// <summary>A second net under the fixed list of steps: nothing the check script holds starts or fetches a program.</summary>
    private static readonly Regex StartsOrFetchesSomething = new(
        @"(?<![\w-])(apt|apt-get|bash|choco|chmod|curl|docker|dotnet|gh|git|iex|irm|iwr|node|npm|pip|powershell|pwsh|python|python3|sh|sudo|wget|winget|GITHUB_ENV|GITHUB_PATH|Invoke-WebRequest|Invoke-RestMethod|Invoke-Expression|Start-Process)(?![\w-])|&|(^|\s)\.{1,2}[\\/]|^\s*[""']?dist[\\/]",
        RegexOptions.IgnoreCase | RegexOptions.Multiline);

    private static readonly Regex OneWarning = new(@"^echo ""::warning::[^""`$]*""\s*$");

    private readonly string _folder = Directory.CreateTempSubdirectory("vsj-release-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    /// <summary>
    /// No job but <c>publish</c> reads a secret, and that one reads <c>RELEASE_PAT</c> alone: named, by index, all at
    /// once, or handed to a called workflow.
    /// </summary>
    [Fact]
    public void OnlyThePublishJobReadsASecret()
    {
        var others = new List<string>();
        foreach (var file in Directory.EnumerateFiles(RepoPaths.Source(".github", "workflows"), "*.y*ml"))
        {
            var workflow = Load(file);
            var name = Path.GetFileName(file);
            others.AddRange(Map(workflow, "jobs").Children
                .SelectMany(job => SecretsRead(job.Value).Select(read => $"{name}:{Text(job.Key)} {read}")));
            others.AddRange(workflow.Children.Where(top => Text(top.Key) != "jobs")
                .SelectMany(top => SecretsRead(top.Value).Select(read => $"{name}:{Text(top.Key)} {read}")));
        }

        others.Where(o => o != "release.yml:publish secrets.RELEASE_PAT").Should().BeEmpty();
        others.Should().Contain("release.yml:publish secrets.RELEASE_PAT");
    }

    [Fact]
    public void ThePublishJobRunsNoDownloadedToolAndNoTest()
    {
        Workflow().Children.Keys.Select(Text).Should().BeEquivalentTo(
            new[] { "name", "on", "concurrency", "permissions", "jobs" },
            "a workflow-level env: or defaults: would reach the job");

        var yaml = new YamlStream();
        yaml.Load(new StringReader(PublishJob));
        var job = Job("publish");
        foreach (var step in ((YamlSequenceNode)job.Children[new YamlScalarNode("steps")]).Children.Cast<YamlMappingNode>())
        {
            step.Children.Remove(new YamlScalarNode("name")); // what a step is called decides nothing
        }

        Shape(job).Should().Be(Shape(yaml.Documents[0].RootNode));

        var steps = Steps("publish");
        StartsOrFetchesSomething.IsMatch(Value(steps[1], "run")).Should().BeFalse();
        OneWarning.IsMatch(Value(steps[3], "run")).Should().BeTrue("the last step only prints a warning");
    }

    /// <summary>
    /// T-428 — the release runs every test but the class that checks the docs, which the build job does not have.
    /// A local test run of a checkout with the docs still runs it.
    /// </summary>
    [Fact]
    public void TheReleasesTestStepLeavesOutOnlyTheDocsChecks()
    {
        var tests = Steps("build").Single(s => Value(s, "run").StartsWith("dotnet test "));

        Value(tests, "run").TrimEnd().Should().Be(
            "dotnet test VideoSplitJoiner.sln -c Debug --nologo " +
            $"--filter \"FullyQualifiedName!~{typeof(SpecIndexFreshnessTests).FullName}.\"");
    }

    [Fact]
    public void WhatIsPublishedIsWhatTheBuildJobHandedOver()
    {
        var upload = Steps("build").Single(s => Value(s, "uses").StartsWith("actions/upload-artifact@"));

        Value(Map(Steps("publish")[0], "with"), "name").Should().Be(Value(Map(upload, "with"), "name"));
        FileNames(Steps("publish")[2], "files").Should().BeEquivalentTo(FileNames(upload, "path"));
    }

    [Theory]
    [InlineData("refs/tags/v9.8.7", "")]
    [InlineData("refs/heads/main", "9.8.7")]
    public void ThePackagesTheBuildJobMadePassTheCheck(string reference, string typed)
    {
        var sums = BuildJobsChecksums();

        var (exit, output) = Check(sums, reference, typed);

        exit.Should().Be(0, output);
        sums.Split('\n').Should().HaveCount(2);
        File.ReadAllLines(Local("check-output.txt")).Should().Equal("version=9.8.7");
    }

    [Theory]
    [InlineData("refs/tags/v9.8.8", "")]
    [InlineData("refs/heads/main", "9.8.8")]
    public void PackagesOfAnotherVersionThanTheRunsAreRefused(string reference, string typed)
    {
        var sums = BuildJobsChecksums();

        var (exit, output) = Check(sums, reference, typed);

        exit.Should().NotBe(0, output);
    }

    [Theory]
    [InlineData("refs/tags/v9.8.7,dist", "")]
    [InlineData("refs/heads/main", "9,dist/evil.exe,")]
    [InlineData("refs/heads/main", "9.8.7\n/etc/passwd")]
    [InlineData("refs/heads/main", "9.8.7\n")]
    [InlineData("refs/heads/main", "")]
    public void WhatIsNotAVersionIsRefused(string reference, string typed)
    {
        var sums = BuildJobsChecksums();

        var (exit, output) = Check(sums, reference, typed);

        exit.Should().NotBe(0, output);
        output.Should().Contain("is not a version");
    }

    /// <summary>The build job refuses it before it downloads anything, not after the whole build.</summary>
    [Theory]
    [InlineData("refs/tags/v1.3.0.1", "")]
    [InlineData("refs/tags/v1.3.0+b1", "")]
    [InlineData("refs/heads/main", "9.8.7\nsums=x")]
    [InlineData("refs/heads/main", "9.8.7\n")]
    public void TheBuildJobStopsAtWhatIsNotAVersion(string reference, string typed)
    {
        var (exit, output) = RunStep("build", "ver", new()
        {
            ["GITHUB_REF"] = reference,
            ["INPUT_VERSION"] = typed,
            ["GITHUB_OUTPUT"] = Local("ver-output.txt"),
        });

        exit.Should().NotBe(0, output);
        output.Should().Contain("is not a version");
        File.Exists(Local("ver-output.txt")).Should().BeFalse();
    }

    [Theory]
    [InlineData("a package changed on the way")]
    [InlineData("a package and SHA256SUMS.txt rewritten together")]
    [InlineData("a package that never arrived")]
    [InlineData("a SHA256SUMS.txt that is not the build job's")]
    public void AnythingElseIsRefused(string what)
    {
        var sums = BuildJobsChecksums();
        switch (what)
        {
            case "a package changed on the way":
                File.AppendAllText(Local(Zip), "x");
                break;
            case "a package and SHA256SUMS.txt rewritten together":
                File.AppendAllText(Local(Setup), "x");
                RunStep("build", "sums", new()
                {
                    ["RELEASE_VERSION"] = "9.8.7",
                    ["GITHUB_OUTPUT"] = Local("rewritten.txt"),
                });
                break;
            case "a package that never arrived":
                File.Delete(Local(Setup));
                break;
            default:
                File.AppendAllText(Local(Sums), "0000  extra.exe\n");
                break;
        }

        var (exit, output) = Check(sums);

        exit.Should().NotBe(0, $"{what} must stop the publish: {output}");
    }

    [Fact]
    public void NothingIsPublishedWithoutTheBuildJobsChecksums()
    {
        BuildJobsChecksums();

        var (exit, output) = Check(string.Empty);

        exit.Should().NotBe(0, output);
    }

    /// <summary>Two stand-in packages, and what the build job's step hands over for them.</summary>
    private string BuildJobsChecksums()
    {
        Directory.CreateDirectory(Local("dist"));
        File.WriteAllText(Local(Setup), "the installer");
        File.WriteAllText(Local(Zip), "the portable zip");

        var handedOver = Local("github-output.txt");
        var (exit, output) = RunStep("build", "sums", new()
        {
            ["RELEASE_VERSION"] = "9.8.7",
            ["GITHUB_OUTPUT"] = handedOver,
        });
        exit.Should().Be(0, output);

        var lines = File.ReadAllLines(handedOver);
        lines[0].Should().Be("sums<<END_OF_SUMS");
        lines[^1].Should().Be("END_OF_SUMS");
        return string.Join('\n', lines[1..^1]);
    }

    private (int Exit, string Output) Check(string sums, string reference = "refs/tags/v9.8.7", string typed = "") =>
        RunStep("publish", "check", new()
        {
            // Both are set always: a run of these tests inside a workflow has its own GITHUB_REF.
            ["GITHUB_REF"] = reference,
            ["INPUT_VERSION"] = typed,
            ["EXPECTED_SUMS"] = sums,
            ["GITHUB_OUTPUT"] = Local("check-output.txt"),
        });

    private string Local(string relative) => Path.Combine(_folder, relative);

    private (int Exit, string Output) RunStep(string job, string id, Dictionary<string, string> environment)
    {
        var script = Local($"{job}-{id}.ps1");
        // The first line is what the runner puts before a pwsh script.
        File.WriteAllText(script, "$ErrorActionPreference = 'stop'\n" + Value(Step(job, id), "run"));

        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = _folder,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment)
        {
            start.Environment[name] = value;
        }

        // A run started from PowerShell 7 (a CI step) hands its module path down, and 5.1 then fails to load its own.
        start.Environment.Remove("PSModulePath");

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"the {id} step of the {job} job did not end in 60 s");
        }

        return (process.ExitCode, output.Result + error.Result);
    }

    private static YamlMappingNode Load(string file)
    {
        var yaml = new YamlStream();
        using var reader = File.OpenText(file);
        yaml.Load(reader);
        return (YamlMappingNode)yaml.Documents[0].RootNode;
    }

    private static YamlMappingNode Workflow() => Load(RepoPaths.Source(".github", "workflows", "release.yml"));

    private static YamlMappingNode Job(string name) => Map(Map(Workflow(), "jobs"), name);

    private static IReadOnlyList<YamlMappingNode> Steps(string job) =>
        ((YamlSequenceNode)Job(job).Children[new YamlScalarNode("steps")]).Children.Cast<YamlMappingNode>().ToList();

    private static YamlMappingNode Step(string job, string id)
    {
        var steps = Steps(job).Where(s => Value(s, "id") == id).ToList();
        steps.Should().ContainSingle($"the {job} job has one step with id {id}");
        return steps[0];
    }

    private static YamlMappingNode Map(YamlMappingNode map, string key) =>
        (YamlMappingNode)map.Children[new YamlScalarNode(key)];

    private static string Value(YamlMappingNode map, string key) =>
        map.Children.TryGetValue(new YamlScalarNode(key), out var node) ? Text(node) : string.Empty;

    private static string Text(YamlNode node) => (node as YamlScalarNode)?.Value ?? string.Empty;

    /// <summary>Each secret an expression under the node reads, and a <c>secrets:</c> that hands them on.</summary>
    private static IEnumerable<string> SecretsRead(YamlNode node) =>
        node.AllNodes.OfType<YamlScalarNode>()
            .SelectMany(s => Regex.Matches(s.Value ?? string.Empty, @"\$\{\{(.*?)\}\}", RegexOptions.Singleline))
            .SelectMany(e => Regex.Matches(e.Groups[1].Value, @"\bsecrets\b(\s*\.\s*[\w*-]+)?", RegexOptions.IgnoreCase))
            .Select(read => Regex.Replace(read.Value, @"\s", string.Empty))
            .Concat(node.AllNodes.OfType<YamlMappingNode>()
                .Where(m => m.Children.ContainsKey(new YamlScalarNode("secrets")))
                .Select(_ => "secrets:"));

    /// <summary>A node as one text: keys in order, actions without their commit, scripts left out.</summary>
    private static string Shape(YamlNode node) => node switch
    {
        YamlMappingNode map => "{" + string.Join(", ", map.Children
            .Select(child => (Key: Text(child.Key), child.Value))
            .OrderBy(child => child.Key, StringComparer.Ordinal)
            .Select(child => child.Key + ": " + child.Key switch
            {
                "run" => "<script>",
                "uses" => Text(child.Value).Split('@')[0],
                _ => Shape(child.Value),
            })) + "}",
        YamlSequenceNode list => "[" + string.Join(", ", list.Children.Select(Shape)) + "]",
        _ => "'" + Text(node).TrimEnd() + "'",
    };

    /// <summary>The file names a step's multi-line input lists, without the expression that holds the version.</summary>
    private static IEnumerable<string> FileNames(YamlMappingNode step, string input) =>
        Value(Map(step, "with"), input)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => Regex.Replace(line, @"\$\{\{[^}]*\}\}", "<version>"));
}
