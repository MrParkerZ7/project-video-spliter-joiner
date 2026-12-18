using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Profiles;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-316 (SPEC-007) — <see cref="BulkCutViewModel.MoveProfile"/>: the order of the saved profiles is the user's, and a move
/// changes that order and nothing else.
/// </summary>
public sealed class ProfileReorderTests
{
    private static (BulkCutViewModel Vm, FakeSettings Settings) Build(params string[] names)
    {
        var settings = new FakeSettings();
        for (var i = 0; i < names.Length; i++)
        {
            settings.SaveProfile(new CutProfile(names[i], TimeSpan.FromSeconds(i + 1), null));
        }

        var vm = new BulkCutViewModel(
            new BulkFakeProbe(), new ThrowingFakeSplitEngine(), new FakeThumbnailService(), settings, new FakeBulkTrimEngine());
        return (vm, settings);
    }

    private static IEnumerable<string> Bar(BulkCutViewModel vm) => vm.Profiles.Select(p => p.Name);

    private static void Select(BulkCutViewModel vm, string name) => vm.SelectedProfile = vm.Profiles.Single(p => p.Name == name);

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData("C", 0, "C,A,B,D,E")]
    [InlineData("A", 2, "B,C,A,D,E")]
    [InlineData("A", 4, "B,C,D,E,A")]
    [InlineData("B", 99, "A,C,D,E,B")]
    [InlineData("B", -5, "B,A,C,D,E")]
    public void MoveProfile_MovesTheBarAndTheSettings_Alike_AndSavesOnce(string name, int to, string order)
    {
        var (vm, settings) = Build("A", "B", "C", "D", "E");

        vm.MoveProfile(name, to).Should().BeTrue();

        Bar(vm).Should().Equal(order.Split(','));
        settings.CutProfiles.Select(p => p.Name).Should().Equal(order.Split(','));
        settings.ProfileMoves.Should().Be(1);
    }

    /// <summary>The name is matched as the settings match it, or the bar move would throw after the settings had been written.</summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void MoveProfile_FindsTheNameInAnyLetterCase()
    {
        var (vm, _) = Build("A", "B", "C");

        vm.MoveProfile("c", 0).Should().BeTrue();

        Bar(vm).Should().Equal("C", "A", "B");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData("A", -5)]     // already first
    [InlineData("E", 99)]     // already last
    [InlineData("C", 2)]      // where it is
    [InlineData("Nobody", 0)]
    [InlineData("", 0)]
    [InlineData("   ", 0)]
    [InlineData(null, 0)]
    public void MoveProfile_ThatChangesNothing_ReturnsFalse_AndTouchesNothing(string? name, int to)
    {
        var (vm, settings) = Build("A", "B", "C", "D", "E");
        Select(vm, "B");
        var events = new List<NotifyCollectionChangedEventArgs>();
        vm.Profiles.CollectionChanged += (_, e) => events.Add(e);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.MoveProfile(name!, to).Should().BeFalse();

        settings.ProfileMoves.Should().Be(0);
        events.Should().BeEmpty();
        raised.Should().NotContain(nameof(BulkCutViewModel.SelectedProfile));
        Bar(vm).Should().Equal("A", "B", "C", "D", "E");
        vm.SelectedProfile!.Name.Should().Be("B");
    }

    /// <summary>A move, never a re-projection: a cleared list would reset the bar's scroll and rebuild every chip.</summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void MoveProfile_MovesTheOneEntry_AndKeepsTheSelection()
    {
        var (vm, _) = Build("A", "B", "C", "D", "E");
        Select(vm, "A");
        var selected = vm.SelectedProfile;
        var events = new List<NotifyCollectionChangedEventArgs>();
        vm.Profiles.CollectionChanged += (_, e) => events.Add(e);

        vm.MoveProfile("B", 3).Should().BeTrue();

        events.Should().ContainSingle().Which.Action.Should().Be(NotifyCollectionChangedAction.Move);
        vm.SelectedProfile.Should().BeSameAs(selected, "moving another profile leaves the selected one selected");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void MoveProfile_WithNothingSelected_SelectsNothing()
    {
        var (vm, _) = Build("A", "B");

        vm.MoveProfile("B", 0).Should().BeTrue();

        vm.SelectedProfile.Should().BeNull();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AfterAMove_ASaveOverANameKeepsItsPlace_AndANewNameGoesToTheEnd()
    {
        var (vm, settings) = Build("A", "B", "C");
        vm.MoveProfile("C", 0);

        settings.SaveProfile(new CutProfile("C", TimeSpan.FromSeconds(9), null));
        settings.SaveProfile(new CutProfile("New", TimeSpan.FromSeconds(4), null));

        settings.CutProfiles.Select(p => p.Name).Should().Equal("C", "A", "B", "New");
    }

    /// <summary>A move changes the list and only the list: rows keep their cuts and ticks, and nothing is applied.</summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public async System.Threading.Tasks.Task MoveProfile_AppliesNothing_AndLeavesEveryRowAlone()
    {
        var (vm, settings) = Build("A", "B", "C");
        await vm.AddFilesAsync(new[] { @"C:\v\one.mp4", @"C:\v\two.mp4" });
        Select(vm, "A");
        var before = vm.Items.Select(i => (i.IntroEnd.Requested, i.OutroStart?.Requested, i.IsCheckedByUser)).ToArray();
        var writes = settings.ProfileWrites;

        vm.MoveProfile("A", 2);

        vm.Items.Select(i => (i.IntroEnd.Requested, i.OutroStart?.Requested, i.IsCheckedByUser)).Should().Equal(before);
        settings.ProfileWrites.Should().Be(writes, "a move saves no profile and deletes none");
        vm.ApplyToAllReport.Should().BeNull();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public async System.Threading.Tasks.Task ApplyAfterAMove_UsesTheMovedProfilesOwnOffsets()
    {
        var (vm, _) = Build("A", "B", "C");
        await vm.AddFilesAsync(new[] { @"C:\v\one.mp4" });
        var row = vm.Items.Single();
        await row.CurrentScanTask;
        vm.SelectedItem = row;
        Select(vm, "C"); // saved with an intro of 3 seconds

        vm.MoveProfile("C", 0).Should().BeTrue("precondition: the profile moved");
        vm.ApplyProfileToSelected();

        row.IntroEnd.Requested.Should().Be(TimeSpan.FromSeconds(3));
    }

    /// <summary>A profile's place feeds no running batch, so a move is allowed during one.</summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public async System.Threading.Tasks.Task MoveProfile_WorksWhileABatchRuns()
    {
        var settings = new FakeSettings();
        settings.SaveProfile(new CutProfile("A", TimeSpan.FromSeconds(1), null));
        settings.SaveProfile(new CutProfile("B", TimeSpan.FromSeconds(2), null));
        var probe = new BulkFakeProbe();
        probe.SetUniform(@"C:\v\one.mp4", TimeSpan.FromSeconds(100), 2);
        var engine = new FakeBulkTrimEngine
        {
            RunGate = new System.Threading.Tasks.TaskCompletionSource(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var vm = new BulkCutViewModel(probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), settings, engine);
        await vm.AddFilesAsync(new[] { @"C:\v\one.mp4" });
        var row = vm.Items.Single();
        await row.CurrentScanTask;
        row.IntroEnd.Requested = TimeSpan.FromSeconds(10);
        var run = vm.RunBatchAsync();
        System.Threading.SpinWait.SpinUntil(() => engine.CallCount == 1, TimeSpan.FromSeconds(10)).Should().BeTrue("precondition: the batch is running");

        vm.MoveProfile("B", 0).Should().BeTrue();

        engine.RunGate.SetResult();
        await run;
        vm.Profiles.Select(p => p.Name).Should().Equal("B", "A");
        engine.CallCount.Should().Be(1);
    }

    /// <summary>Delete selects the first of the bar, which is now the first of the user's order.</summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AfterAMove_DeletingSelectsTheFirstOfTheUsersOrder()
    {
        var (vm, _) = Build("A", "B", "C");
        vm.MoveProfile("C", 0);
        Select(vm, "B");

        vm.DeleteSelectedProfile();

        vm.SelectedProfile!.Name.Should().Be("C");
    }
}
