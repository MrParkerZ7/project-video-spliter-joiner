using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Settings;
using VideoSplitJoiner.App.ViewModels;
using Xunit;

namespace VideoSplitJoiner.App.Tests.Scenario;

/// <summary>
/// G-060 / T-265 — the app shell's logic (SPEC-015): which screen the shell routes to, what survives a restart, and what happens
/// with a screen or the settings store missing. The window chrome and the theme styles are view-only and are left to visual QA.
/// Every case drives the real <see cref="MainViewModel"/>. The routing, title and restart cases (R1, R10, R11, R15-S1) build it over real
/// <see cref="SplitViewModel"/>, <see cref="JoinViewModel"/> and <see cref="BulkCutViewModel"/> instances (the in-process collaborators); the
/// cases about an absent screen or an absent settings store (R5-F1, R12-F1, R15-F1) build it over a Split screen alone. The probe, the
/// engines and the thumbnails are faked at the ffmpeg boundary by the doubles the existing tests already use (<see cref="BulkFakeProbe"/>,
/// <see cref="ThrowingFakeSplitEngine"/>, <see cref="FakeThumbnailService"/>, <see cref="FakeBulkTrimEngine"/>,
/// <see cref="FakeSettings"/> and <see cref="MainViewModelBulkTabRoutingTests.NoOpJoinEngine"/>). The two restart cases replace the
/// fake settings with the real <see cref="AppSettings"/> on a file the test owns and read it back through a second instance.
///
/// <para>One test per case line of the ticket; each carries <c>[Trait("case", id)]</c> and <c>[Trait("serves-spec", "SPEC-015")]</c>,
/// and its method name starts with the case id (<c>-</c> as <c>_</c>). Nothing sleeps and no assertion depends on a clock or a random value:
/// R10-S1's run completes synchronously (<see cref="Task.CompletedTask"/>) and its assertions rest on the synchronous
/// <c>State</c> / <c>IsRunning</c> / <c>StatusText</c> notifications, never on the posted progress report. The temp folder is
/// this instance's own, deleted in <see cref="Dispose"/>.</para>
/// </summary>
public sealed class ShellScenarioTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "vsj-sc-shell-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of this test's own folder; a leftover temp folder is never a test failure.
        }
    }

    // ---- helpers ----------------------------------------------------------------------------------

    private sealed record Shell(MainViewModel Vm, SplitViewModel Split, JoinViewModel Join, BulkCutViewModel Bulk);

    /// <summary>
    /// The full build <see cref="MainViewModelBulkTabRoutingTests"/> uses: the real Split, Join and Bulk Cut screens over the faked ffmpeg
    /// boundary and the given settings store, composed by the test constructor of <see cref="MainViewModel"/>.
    /// </summary>
    private static Shell Build(IAppSettings settings)
    {
        var probe = new BulkFakeProbe();
        var split = new SplitViewModel(probe, new ThrowingFakeSplitEngine(), player: null, settings);
        var join = new JoinViewModel(new MainViewModelBulkTabRoutingTests.NoOpJoinEngine(), probe, settings);
        var bulk = new BulkCutViewModel(probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), settings, new FakeBulkTrimEngine());
        return new Shell(new MainViewModel(split, join, settings, bulk), split, join, bulk);
    }

    /// <summary>A Split screen alone (its own fake settings): the shell built over it has no Join, no Bulk Cut and no settings store.</summary>
    private static SplitViewModel BuildSplitOnly()
        => new(new BulkFakeProbe(), new ThrowingFakeSplitEngine(), player: null, new FakeSettings());

    /// <summary>The settings file of one restart case: a path under this test's own folder, absent until the first write.</summary>
    private string SettingsPath() => Path.Combine(_tempDir, "settings.json");

    /// <summary>
    /// Precondition of the out-of-range cases: move the shell onto the Bulk Cut tab first, so "routes to Split" is not already true before the
    /// index under test is set (a setter that ignored the value would otherwise pass).
    /// </summary>
    private static void LeaveSplit(Shell s)
    {
        s.Vm.SelectedTabIndex = 2;
        s.Vm.CurrentOperation.Should().BeSameAs(s.Bulk.Operation, "precondition: the shell is on the Bulk Cut tab, not on Split");
    }

    private static void AssertRoutedToSplit(Shell s)
    {
        s.Vm.CurrentOperation.Should().BeSameAs(s.Split.Operation, "any index outside 0..2 falls to the else branch, Split's operation");
        s.Vm.CurrentClearCommand.Should().BeSameAs(s.Split.ClearCommand, "the shared Clear button drives Split's ClearCommand");
        s.Vm.CurrentLoadLabel.Should().Be("Load…");
        s.Vm.CurrentClearLabel.Should().Be("Clear");
    }

    // ---- R1: the tab index routes the shared surface; an index outside the range falls to Split --------------------------------

    [Fact]
    [Trait("case", "SC-shell-R1-B1")]
    [Trait("serves-spec", "SPEC-015")]
    public void SC_shell_R1_B1_TabMinusOne_RoutesToSplit()
    {
        var s = Build(new FakeSettings());
        LeaveSplit(s);

        s.Vm.SelectedTabIndex = -1;

        AssertRoutedToSplit(s);
    }

    [Fact]
    [Trait("case", "SC-shell-R1-B2")]
    [Trait("serves-spec", "SPEC-015")]
    public void SC_shell_R1_B2_Tab3_RoutesToSplit()
    {
        var s = Build(new FakeSettings());
        LeaveSplit(s);

        s.Vm.SelectedTabIndex = 3;

        AssertRoutedToSplit(s);
    }

    // ---- R5: a missing screen never throws and falls back to Split ---------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-shell-R5-F1")]
    [Trait("serves-spec", "SPEC-015")]
    public void SC_shell_R5_F1_NoJoinScreen_Tab1_RoutesToSplitWithoutThrowing()
    {
        var split = BuildSplitOnly();
        var vm = new MainViewModel(split); // Join, settings and BulkCut absent

        Action act = () => vm.SelectedTabIndex = 1;

        act.Should().NotThrow("tab routing is null-safe for an absent Join screen");
        vm.SelectedTabIndex.Should().Be(1, "the selection took effect; only the routing falls back");
        vm.CurrentOperation.Should().BeSameAs(split.Operation, "tab 1 with no Join falls back to Split");
        vm.CurrentClearCommand.Should().BeSameAs(split.ClearCommand);
        vm.CurrentLoadLabel.Should().Be("Load…", "the Join labels only apply when a Join screen exists");
    }

    // ---- R10: every present screen's operation is hooked, so an inactive screen's change re-raises the title -------------------------------------------

    [Fact]
    [Trait("case", "SC-shell-R10-S1")]
    [Trait("serves-spec", "SPEC-015")]
    public async Task SC_shell_R10_S1_InactiveJoinOperation_ReRaisesWindowTitle_AndTheTitleStaysBase()
    {
        var s = Build(new FakeSettings());
        s.Vm.SelectedTabIndex = 0; // Split active, idle
        s.Vm.WindowTitle.Should().Be(MainViewModel.BaseTitle, "precondition: nothing runs");

        var titleRaises = 0;
        s.Vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.WindowTitle))
            {
                Interlocked.Increment(ref titleRaises);
            }
        };

        var raisesMidRun = -1;
        var titleMidRun = string.Empty;
        await s.Join.Operation.RunAsync(
            (progress, _) =>
            {
                // The state change that started the run was synchronous, so the count is already there, before the progress report
                // (which Progress<T> posts back to the captured context) has had any chance to run.
                raisesMidRun = Volatile.Read(ref titleRaises);
                titleMidRun = s.Vm.WindowTitle;
                progress.Report(0.3);
                return Task.CompletedTask;
            },
            "Joining…");

        s.Join.Operation.IsCompleted.Should().BeTrue("the Join operation ran to its end");
        titleMidRun.Should().Be(MainViewModel.BaseTitle, "while the inactive Join operation runs, the title is still composed from the active (idle) Split screen");
        raisesMidRun.Should().BeGreaterThan(0, "the inactive Join operation's State / IsRunning / StatusText changes re-raise WindowTitle at once");
        Volatile.Read(ref titleRaises).Should().BeGreaterThanOrEqualTo(1);
        s.Vm.WindowTitle.Should().Be(MainViewModel.BaseTitle, "the active screen (Split) is idle, so the title stays the plain base title");
    }

    // ---- R11: the layout axis survives a restart through the real settings file --------------------------------------------------------

    [Fact]
    [Trait("case", "SC-shell-R11-S1")]
    [Trait("serves-spec", "SPEC-015")]
    public void SC_shell_R11_S1_RestartRestoresTheAxis_ThroughTheRealSettingsFile()
    {
        var path = SettingsPath();
        File.Exists(path).Should().BeFalse("precondition: the settings file is absent");

        var first = Build(new AppSettings(path));
        first.Vm.IsVertical.Should().BeFalse("precondition: with no file the app starts horizontal");
        first.Vm.ToggleLayoutCommand.Execute(null);
        first.Vm.IsVertical.Should().BeTrue("precondition: the toggle flipped the axis");
        File.Exists(path).Should().BeTrue("the toggle wrote the axis through to the real settings file");

        // The restart: a fresh store reads the same file, and a fresh shell is built over it.
        var second = Build(new AppSettings(path));

        second.Vm.IsVertical.Should().BeTrue("the app reopens in the last-used axis");
        second.Vm.LayoutToggleTooltip.Should().Be("Switch to horizontal layout");
    }

    // ---- R12: with no settings store the write-through is a best-effort no-op ----------------------------------------------------

    [Fact]
    [Trait("case", "SC-shell-R12-F1")]
    [Trait("serves-spec", "SPEC-015")]
    public void SC_shell_R12_F1_NoSettingsStore_SettingIsVertical_DoesNotThrow_AndStillNotifies()
    {
        var vm = new MainViewModel(BuildSplitOnly()); // settings argument null
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        Action act = () => vm.IsVertical = true;

        act.Should().NotThrow("the write-through is best-effort: with no store it is skipped");
        vm.IsVertical.Should().BeTrue();
        vm.LayoutToggleTooltip.Should().Be("Switch to horizontal layout");
        raised.Should().Contain(nameof(MainViewModel.IsVertical));
        raised.Should().Contain(nameof(MainViewModel.LayoutToggleTooltip));

        vm.ToggleLayoutCommand.Execute(null);

        vm.IsVertical.Should().BeFalse("the toggle still flips the axis in memory");
    }

    // ---- R15: the split ratios -----------------------------------------------------------------------------------------------------

    [Fact]
    [Trait("case", "SC-shell-R15-F1")]
    [Trait("serves-spec", "SPEC-015")]
    public void SC_shell_R15_F1_NoSettingsStore_RatiosDefault_SetsStayInMemory_AndStillClamp()
    {
        var vm = new MainViewModel(BuildSplitOnly()); // settings argument null

        vm.HorizontalSplitRatio.Should().Be(0.7);
        vm.VerticalSplitRatio.Should().Be(0.62);

        Action setHorizontal = () => vm.HorizontalSplitRatio = 0.5;
        setHorizontal.Should().NotThrow("with no store the write-through is skipped");
        vm.HorizontalSplitRatio.Should().Be(0.5, "the set stays in memory");

        vm.VerticalSplitRatio = 2.0;
        vm.VerticalSplitRatio.Should().Be(0.95, "the clamp holds with no store too");
    }

    [Fact]
    [Trait("case", "SC-shell-R15-S1")]
    [Trait("serves-spec", "SPEC-015")]
    public void SC_shell_R15_S1_RestartRestoresBothRatios_EachAxisKeepingItsOwnKey()
    {
        var path = SettingsPath();
        File.Exists(path).Should().BeFalse("precondition: the settings file is absent");

        var first = Build(new AppSettings(path));
        first.Vm.HorizontalSplitRatio.Should().Be(0.7, "precondition: the fallback with no file");
        first.Vm.VerticalSplitRatio.Should().Be(0.62, "precondition: the fallback with no file");
        first.Vm.HorizontalSplitRatio = 0.8;
        first.Vm.VerticalSplitRatio = 0.3;
        File.Exists(path).Should().BeTrue("the ratios were written through to the real settings file");

        // The restart: a fresh store reads the same file, and a fresh shell is built over it.
        var second = Build(new AppSettings(path));

        second.Vm.HorizontalSplitRatio.Should().Be(0.8, "the horizontal ratio came back from its own key");
        second.Vm.VerticalSplitRatio.Should().Be(0.3, "the vertical ratio came back from its own key");
    }
}
