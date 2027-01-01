using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-418 — what every step of every workflow under <c>.github/workflows/</c> holds: no <c>${{ }}</c> expression
/// inside a script, no checkout that leaves its token in git's config, no Chocolatey install without a
/// version, and no action named by anything but a commit (T-426).
///
/// <para>Actions pastes an expression into a script as text before the shell reads it, so a value someone
/// typed (a <c>workflow_dispatch</c> input, or a step output made from one) runs as code. It goes through
/// <c>env:</c> instead.</para>
///
/// <para>No push runs the tests (ADR 0014): this guards a local run and the release's own test step.</para>
/// </summary>
public sealed class WorkflowHardeningTests
{
    private static readonly Regex ChocolateyInstall =
        new(@"\b(choco|chocolatey)(\.exe)?(\s+-\S+)*\s+(install|upgrade)\b", RegexOptions.IgnoreCase);

    private static readonly Regex PinnedByCommit = new("@[0-9a-f]{40}$");

    /// <summary>A number, or a variable that holds one.</summary>
    private static readonly Regex NamedVersion = new(@"--version[=\s]\s*['""]?(\d+(\.\d+)+|\$)");

    [Fact]
    public void TheWorkflowsAreRead()
    {
        // If this fails the tests below would pass on nothing.
        var steps = Steps().ToList();

        steps.Select(s => s.Workflow).Should().Contain(new[] { "release.yml", "security.yml" });
        steps.Where(IsCheckout).Should().NotBeEmpty();
        steps.SelectMany(Commands).Should().NotBeEmpty();
    }

    [Fact]
    public void NoScriptHasAnExpressionPastedIntoIt()
    {
        var pasted = Steps().Where(s => Scripts(s).Any(t => t.Contains("${{"))).Select(s => s.Where);

        pasted.Should().BeEmpty("a value reaches a script through env:, never as ${{ }} text inside it");
    }

    [Fact]
    public void EveryCheckoutDropsItsCredentials()
    {
        var kept = Steps()
            .Where(IsCheckout)
            .Where(s => !"false".Equals(Text(Child(s.With, "persist-credentials")), StringComparison.OrdinalIgnoreCase))
            .Select(s => s.Where);

        kept.Should().BeEmpty("no step after a checkout needs git's token, and downloaded tools run in the same job");
    }

    [Fact]
    public void EveryActionIsPinnedByACommit()
    {
        // A step's action, and the workflow a job calls.
        var loose = Steps()
            .Select(s => (s.Where, Uses: Text(Child(s.Node, "uses"))))
            .Concat(Jobs().Select(j => (Where: $"{j.Workflow}:{j.Node.Start.Line}", Uses: Text(Child(j.Node, "uses")))))
            .Where(s => s.Uses.Length > 0 && !PinnedByCommit.IsMatch(s.Uses))
            .Select(s => $"{s.Where}: {s.Uses}");

        loose.Should().BeEmpty("a tag can be moved to other code, a commit cannot");
    }

    [Fact]
    public void EveryChocolateyInstallNamesItsVersion()
    {
        var unpinned = Steps()
            .SelectMany(Commands)
            .Where(c => ChocolateyInstall.IsMatch(c.Text) && !NamedVersion.IsMatch(c.Text))
            .Select(c => $"{c.Where}: {c.Text}");

        unpinned.Should().BeEmpty("a tool that builds what ships is the one that was chosen, not the newest one");
    }

    private static bool IsCheckout(Step step) =>
        Text(Child(step.Node, "uses")).StartsWith("actions/checkout@", StringComparison.OrdinalIgnoreCase);

    /// <summary>What a step hands to a shell or a script engine.</summary>
    private static IEnumerable<string> Scripts(Step step) =>
        new[] { Child(step.Node, "run"), Child(step.With, "script"), Child(step.With, "inlineScript") }
            .Select(Text)
            .Where(t => t.Length > 0);

    /// <summary>One command each: continued lines joined, comment lines left out.</summary>
    private static IEnumerable<(string Where, string Text)> Commands(Step step) =>
        Scripts(step)
            .SelectMany(t => Regex.Split(Regex.Replace(t, @"[`\\]\r?\n", " "), @"\r?\n|;|&&|\|\|"))
            .Select(c => c.Trim())
            .Where(c => c.Length > 0 && !c.StartsWith('#'))
            .Select(c => (step.Where, c));

    private static IEnumerable<Step> Steps()
    {
        foreach (var (workflow, job) in Jobs())
        {
            if (Child(job, "steps") is not YamlSequenceNode steps)
            {
                continue; // a job that calls a reusable workflow has none
            }

            foreach (var step in steps.OfType<YamlMappingNode>())
            {
                yield return new Step(workflow, step);
            }
        }
    }

    private static IEnumerable<(string Workflow, YamlMappingNode Node)> Jobs()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, ".github", "workflows")))
        {
            dir = dir.Parent;
        }

        if (dir is null)
        {
            yield break; // reported by TheWorkflowsAreRead
        }

        var files = Directory.EnumerateFiles(Path.Combine(dir.FullName, ".github", "workflows"))
            .Where(f => Path.GetExtension(f) is ".yml" or ".yaml");
        foreach (var file in files)
        {
            var yaml = new YamlStream();
            using (var reader = File.OpenText(file))
            {
                yaml.Load(reader);
            }

            var jobs = (YamlMappingNode)Child((YamlMappingNode)yaml.Documents[0].RootNode, "jobs")!;
            foreach (var job in jobs.Children.Values.OfType<YamlMappingNode>())
            {
                yield return (Path.GetFileName(file), job);
            }
        }
    }

    private static YamlNode? Child(YamlMappingNode? map, string key) =>
        map is not null && map.Children.TryGetValue(new YamlScalarNode(key), out var node) ? node : null;

    private static string Text(YamlNode? node) => (node as YamlScalarNode)?.Value ?? string.Empty;

    private sealed record Step(string Workflow, YamlMappingNode Node)
    {
        public YamlMappingNode? With => Child(Node, "with") as YamlMappingNode;

        public string Where => $"{Workflow}:{Node.Start.Line}";
    }
}
