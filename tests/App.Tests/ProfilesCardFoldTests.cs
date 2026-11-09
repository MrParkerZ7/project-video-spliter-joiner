using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Profiles;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-252 (SPEC-011) — the Bulk Cut Profiles card folds to its title line and remembers it. This is the
/// view-model half: the <c>ProfilesExpanded</c> setting round trip, the summary the folded line shows, and the
/// promise that folding is view state only. The layout half (what actually collapses and how much height comes
/// back) is in <c>BulkCutViewLayoutTests</c>; the real file round trip is in <c>AppSettingsTests</c>.
///
/// <para>Writes are counted on <see cref="FakeSettings.ProfilesExpandedWrites"/>, so a zero-writes assertion
/// is falsifiable: a constructor that turned the absent key into <c>true</c>, or a setter that wrote on an
/// unchanged value, would raise the counter.</para>
/// </summary>
public sealed class ProfilesCardFoldTests
{
    private static (BulkCutViewModel Vm, BulkFakeProbe Probe, FakeSettings Settings, FakeBulkTrimEngine Engine) Build(
        FakeSettings? settings = null)
    {
        var probe = new BulkFakeProbe();
        settings ??= new FakeSettings();
        var engine = new FakeBulkTrimEngine();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), settings, engine);
        return (vm, probe, settings, engine);
    }

    private static FakeSettings SettingsWithProfiles(int count)
    {
        var settings = new FakeSettings();
        for (var i = 0; i < count; i++)
        {
            settings.SaveProfile(new CutProfile($"Profile {i + 1}", TimeSpan.FromSeconds(10 + i), null));
        }

        return settings;
    }

    private static async Task<BulkItemViewModel> AddRowAsync(
        BulkCutViewModel vm, BulkFakeProbe probe, string path, double introSeconds)
    {
        probe.SetUniform(path, TimeSpan.FromSeconds(100), 2);
        await vm.AddFilesAsync(new[] { path });
        var row = vm.Items.Single(i => i.Path == path);
        row.IntroEnd.Requested = TimeSpan.FromSeconds(introSeconds);
        return row;
    }

    private static List<string?> Watch(BulkCutViewModel vm)
    {
        var names = new List<string?>();
        vm.PropertyChanged += (_, e) => names.Add(e.PropertyName);
        return names;
    }

    // ---- The remembered state ----------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void WithNoStoredKey_TheCardIsOpen_AndBuildingTheViewModelWritesNothing()
    {
        var (vm, _, settings, _) = Build();

        vm.ProfilesExpanded.Should().BeTrue("a settings file without the key opens the card");
        settings.ProfilesExpandedWrites.Should().Be(0, "reading is not writing");
        settings.BulkProfilesExpanded.Should().BeNull(
            "an absent key stays absent until the user folds - a constructor that turned null into true would fail here");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void SettingTheValueItAlreadyHolds_WritesNothing_AndRaisesNothing()
    {
        var (vm, _, settings, _) = Build();
        var raised = Watch(vm);

        vm.ProfilesExpanded = true;

        settings.ProfilesExpandedWrites.Should().Be(0, "open over an absent key is already open: the return-if-equal path");
        raised.Should().NotContain(nameof(BulkCutViewModel.ProfilesExpanded));
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void Folding_WritesFalseOnce_RaisesOnce_AndANewViewModelReadsFalse()
    {
        var (vm, _, settings, _) = Build();
        var raised = Watch(vm);

        vm.ProfilesExpanded = false;

        settings.ProfilesExpandedWrites.Should().Be(1);
        settings.BulkProfilesExpanded.Should().BeFalse("false is written as false, never as null");
        raised.Count(n => n == nameof(BulkCutViewModel.ProfilesExpanded)).Should().Be(1);

        Build(settings).Vm.ProfilesExpanded.Should().BeFalse("the fold is remembered: a later view-model over the same settings reads it");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void ABuiltViewModelOverAFoldedSetting_WritesNothing()
    {
        var settings = new FakeSettings { BulkProfilesExpanded = false };
        var before = settings.ProfilesExpandedWrites;

        var (vm, _, _, _) = Build(settings);

        vm.ProfilesExpanded.Should().BeFalse();
        settings.ProfilesExpandedWrites.Should().Be(before, "launching folded writes nothing back");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void OpeningAfterFolding_WritesTrue_NotNull()
    {
        var (vm, _, settings, _) = Build();

        vm.ProfilesExpanded = false;
        vm.ProfilesExpanded = true;

        settings.BulkProfilesExpanded.Should().BeTrue("the user's choice is stored explicitly once made");
        settings.ProfilesExpandedWrites.Should().Be(2);
    }

    // ---- Folding is view state only ----------------------------------------------------------------

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task FoldingAndOpening_ChangesNothingElse_NotTheProfiles_TheSelection_TheRowsOrTheReport()
    {
        var (vm, probe, _, _) = Build(SettingsWithProfiles(2));
        var row = await AddRowAsync(vm, probe, @"C:\v\a.mp4", introSeconds: 4);
        vm.SelectedItem = row;
        vm.SelectedProfile = vm.Profiles[1];
        var report = vm.ApplyProfileToSelected();
        report.Should().NotBeNull("precondition: a profile was applied, so a report is on screen");
        // After the apply, which rewrites the outro from the profile (it has none): an outro the fold could reset has to exist.
        row.AddOutro(TimeSpan.FromSeconds(90));

        var profilesBefore = vm.Profiles.ToList();
        var selectedBefore = vm.SelectedProfile;
        var introBefore = row.IntroEnd.Snapped;
        row.OutroStart.Should().NotBeNull("precondition: the row has an outro, so an outro reset by a fold would show");
        var outroBefore = row.OutroStart!.Snapped;
        var reportBefore = vm.ApplyToAllReport;
        var noteBefore = vm.ProfilePictureRefreshNote;

        vm.ProfilesExpanded = false;
        vm.ProfilesExpanded = true;
        vm.ProfilesExpanded = false;

        vm.Profiles.Should().Equal(profilesBefore, "the fold never reaches the list");
        vm.SelectedProfile.Should().BeSameAs(selectedBefore);
        row.IntroEnd.Snapped.Should().Be(introBefore);
        row.OutroStart.Should().NotBeNull();
        row.OutroStart!.Snapped.Should().Be(outroBefore);
        vm.ApplyToAllReport.Should().BeSameAs(reportBefore, "the report note lives outside the card, so a fold cannot touch it");
        vm.ProfilePictureRefreshNote.Should().Be(noteBefore);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheSelectedProfile_SurvivesAFoldInOneSession()
    {
        var (vm, _, _, _) = Build(SettingsWithProfiles(3));
        vm.SelectedProfile = vm.Profiles[1];
        var second = vm.Profiles[1];

        vm.ProfilesExpanded = false;
        vm.ProfilesExpanded = true;

        vm.SelectedProfile.Should().BeSameAs(second);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task AFoldDuringARun_ChangesNothingAboutTheRun_AndIsRemembered()
    {
        var (vm, probe, settings, engine) = Build();
        await AddRowAsync(vm, probe, @"C:\v\a.mp4", introSeconds: 10);
        engine.BeforeReturn = () => vm.ProfilesExpanded = false;   // the user folds the card while the batch runs

        await vm.RunBatchAsync();

        engine.CallCount.Should().Be(1, "folding is view state: it touches no command gate");
        vm.BatchState.Should().Be(BulkBatchState.Completed);
        vm.ProfilesExpanded.Should().BeFalse();
        settings.BulkProfilesExpanded.Should().BeFalse();
    }

    // ---- The folded line's summary -----------------------------------------------------------------

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(0, "none saved")]
    [InlineData(1, "1 saved")]
    [InlineData(3, "3 saved")]
    public void TheSummary_NamesHowManyProfilesAreSaved(int count, string expected)
    {
        var (vm, _, _, _) = Build(SettingsWithProfiles(count));

        vm.ProfilesSummary.Should().Be(expected, "a folded card never hides that profiles exist");
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public async Task TheSummary_FollowsASave_AndADelete_AndRaisesItsOwnChange()
    {
        var (vm, probe, _, _) = Build();
        vm.SelectedItem = await AddRowAsync(vm, probe, @"C:\v\a.mp4", introSeconds: 10);
        vm.ProfilesSummary.Should().Be("none saved");
        var raised = Watch(vm);

        vm.SaveProfile("Anime OP");

        vm.ProfilesSummary.Should().Be("1 saved");
        raised.Should().Contain(nameof(BulkCutViewModel.ProfilesSummary), "a save moves the summary");

        raised.Clear();
        vm.DeleteProfileCommand.Execute(null);

        vm.ProfilesSummary.Should().Be("none saved");
        raised.Should().Contain(nameof(BulkCutViewModel.ProfilesSummary), "a delete moves it back");
    }
}
