using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using FluentAssertions;
using VideoSplitJoiner.App.Settings;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.App.Views;
using VideoSplitJoiner.Core.Errors;
using VideoSplitJoiner.Core.Profiles;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-313 (SPEC-007, SPEC-011) — the Edit popup of the Profiles card: the intro and the outro of a SAVED profile move
/// by -10, -5, -1, +1, +5 or +10 seconds, each move saved at once.
///
/// <para><b>Harness.</b> The view model is built over <see cref="FakeSettings"/>, whose <c>ProfileWrites</c> counter makes
/// "writes nothing" observable (records compare by value, so an identical re-save would otherwise be invisible), and
/// over a throwaway <see cref="ProfileThumbnailStore"/> under the temp folder, so nothing here can touch the user's
/// pictures. The windowless harness cannot open a <c>Popup</c> (SPEC-011 I169), so what opens it is proved by
/// <c>PropertyChanged</c> of <c>IsEditingProfile</c>, and the popup's structure by laying out its <c>Child</c>.</para>
/// </summary>
public sealed class BulkCutProfileEditTests : IDisposable
{
    private const string Series = "Series";
    private const string Other = "Other";

    private static readonly TaskCompletionSource ParkedForever = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-t313-" + Guid.NewGuid().ToString("N"));

    public BulkCutProfileEditTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch
        {
            // best-effort
        }
    }

    // ---- The gate -----------------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void TheUnavailableReason_SaysWhy_InItsThreeStates()
    {
        Build().Vm.EditProfileUnavailableReason.Should().Be("Save a cut profile first");

        var rig = Build(Profile(Series, 32, 20));
        rig.Vm.EditProfileUnavailableReason.Should().Be("Pick a cut profile first");

        Select(rig, Series);
        rig.Vm.EditProfileUnavailableReason.Should().BeNull("nothing blocks it, so there is nothing to explain");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void TheUnavailableReason_RaisesPropertyChanged_WhenTheSelectionMoves()
    {
        var rig = Build(Profile(Series, 32, 20));
        var raised = Watch(rig.Vm);

        Select(rig, Series);

        raised.Should().Contain(nameof(BulkCutViewModel.EditProfileUnavailableReason));
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void EditWithNothingSelected_IsDisabled_AndBeginsNothingWhenExecutedAnyway()
    {
        var rig = Build(Profile(Series, 32, 20));

        rig.Vm.EditProfileCommand.CanExecute(null).Should().BeFalse();
        rig.Vm.EditProfileCommand.Execute(null);

        rig.Vm.IsEditingProfile.Should().BeFalse();
        rig.Vm.EditedProfile.Should().BeNull();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void EditOnTheSelectedProfile_BeginsTheEdit_AndAnEditAlreadyOpenCannotBeBeganAgain()
    {
        var rig = Build(Profile(Series, 32, 20));
        Select(rig, Series);
        var raised = Watch(rig.Vm);

        rig.Vm.EditProfileCommand.CanExecute(null).Should().BeTrue();
        rig.Vm.EditProfileCommand.Execute(null);

        rig.Vm.IsEditingProfile.Should().BeTrue();
        rig.Vm.EditedProfile.Should().Be(Profile(Series, 32, 20));
        raised.Should().Contain(nameof(BulkCutViewModel.IsEditingProfile), "the popup's IsOpen binds to it: the only automated proof the popup opens");
        raised.Should().Contain(nameof(BulkCutViewModel.EditedProfile));
        rig.Vm.EditProfileCommand.CanExecute(null).Should().BeFalse("a second click would reset the snapshot Revert uses");
        rig.Settings.ProfileWrites.Should().Be(1, "only the fixture's own save: opening writes nothing");
    }

    // ---- The twelve buttons ------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData("-10", 22)]
    [InlineData("-5", 27)]
    [InlineData("-1", 31)]
    [InlineData("1", 33)]
    [InlineData("+1", 33)]
    [InlineData("5", 37)]
    [InlineData("10", 42)]
    public void EveryAcceptedIntroAmount_MovesTheIntro_AndKeepsTheRest(string amount, double expectedIntro)
    {
        var rig = Build(Profile(Series, 32, 20, thumbnail: @"C:\pics\series.png"));
        Begin(rig, Series);
        var writes = rig.Settings.ProfileWrites;

        rig.Vm.NudgeIntroCommand.CanExecute(amount).Should().BeTrue();
        rig.Vm.NudgeIntroCommand.Execute(amount);

        Persisted(rig).Should().Be(Profile(Series, expectedIntro, 20, thumbnail: @"C:\pics\series.png"), "only the intro moved");
        rig.Settings.ProfileWrites.Should().Be(writes + 1);
        rig.Vm.EditedProfile.Should().Be(Persisted(rig), "the popup's readout follows the save");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData("-10", 10)]
    [InlineData("-5", 15)]
    [InlineData("-1", 19)]
    [InlineData("1", 21)]
    [InlineData("5", 25)]
    [InlineData("10", 30)]
    public void EveryAcceptedOutroAmount_MovesTheOutro_AndKeepsTheRest(string amount, double expectedOutro)
    {
        var rig = Build(Profile(Series, 32, 20, thumbnail: @"C:\pics\series.png"));
        Begin(rig, Series);

        rig.Vm.NudgeOutroCommand.CanExecute(amount).Should().BeTrue();
        rig.Vm.NudgeOutroCommand.Execute(amount);

        Persisted(rig).Should().Be(Profile(Series, 32, expectedOutro, thumbnail: @"C:\pics\series.png"), "only the outro moved");
        rig.Vm.EditedProfile.Should().Be(Persisted(rig));
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AMove_KeepsTheProfilesPlaceInTheList_AndReselectsIt()
    {
        var rig = Build(Profile("First", 1, null), Profile(Series, 32, 20), Profile("Last", 2, null));
        Begin(rig, Series);

        rig.Vm.NudgeIntroCommand.Execute("5");

        rig.Settings.CutProfiles.Select(p => p.Name).Should().Equal("First", Series, "Last");
        rig.Vm.Profiles.Select(p => p.Name).Should().Equal("First", Series, "Last");
        rig.Vm.SelectedProfile.Should().NotBeNull();
        rig.Vm.SelectedProfile!.Name.Should().Be(Series, "without the re-select the refresh leaves the bar on null and Apply goes dead");
        rig.Vm.SelectedProfile.IntroFromStart.Should().Be(Sec(37));
        rig.Vm.IsEditingProfile.Should().BeTrue("the popup stays on the profile across its own save");
        rig.Vm.ApplyProfileToSelectedCommand.CanExecute(null).Should().BeFalse("no row is selected, so Apply is gated by that, not by the lost selection");
        rig.Vm.HasSelectedProfile.Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void TwoMovesInARow_TheSecondReadsTheFirstsSave()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);

        rig.Vm.NudgeIntroCommand.Execute("5");
        rig.Vm.NudgeIntroCommand.Execute("5");

        Persisted(rig).IntroFromStart.Should().Be(Sec(42));
        rig.Vm.IsEditingProfile.Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AMoveBumpsThePictureGeneration_SoARetakeInFlightIsDiscarded()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);
        var before = rig.Vm.PictureGeneration(Series);

        rig.Vm.NudgeOutroCommand.Execute("1");

        rig.Vm.PictureGeneration(Series).Should().BeGreaterThan(before);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AnIntAndADoubleParameter_AreAcceptedLikeTheirStrings()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);

        rig.Vm.NudgeIntroCommand.Execute(5);
        rig.Vm.NudgeIntroCommand.Execute(-1.0);

        Persisted(rig).IntroFromStart.Should().Be(Sec(36));
    }

    // ---- The refused amounts ----------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData("0")]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData(null)]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1e400")]
    [InlineData("0.5")]
    [InlineData("2")]
    [InlineData("-20")]
    public void ARefusedAmount_IsNoAmount_NothingIsSavedAndNoGenerationBumped(string? parameter)
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);
        var writes = rig.Settings.ProfileWrites;
        var generation = rig.Vm.PictureGeneration(Series);

        rig.Vm.NudgeIntroCommand.CanExecute(parameter).Should().BeFalse();
        rig.Vm.NudgeOutroCommand.CanExecute(parameter).Should().BeFalse();
        rig.Vm.NudgeIntroCommand.Execute(parameter);
        rig.Vm.NudgeOutroCommand.Execute(parameter);

        rig.Settings.ProfileWrites.Should().Be(writes);
        rig.Vm.PictureGeneration(Series).Should().Be(generation);
        Persisted(rig).Should().Be(Profile(Series, 32, 20));
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void NotEditing_EveryNudgeIsDisabled_AndADirectExecuteWritesNothing()
    {
        var rig = Build(Profile(Series, 32, 20));
        Select(rig, Series);
        var writes = rig.Settings.ProfileWrites;
        var generation = rig.Vm.PictureGeneration(Series);

        foreach (var amount in new[] { "-10", "-5", "-1", "1", "5", "10" })
        {
            rig.Vm.NudgeIntroCommand.CanExecute(amount).Should().BeFalse(amount);
            rig.Vm.NudgeOutroCommand.CanExecute(amount).Should().BeFalse(amount);
            rig.Vm.NudgeIntroCommand.Execute(amount);
            rig.Vm.NudgeOutroCommand.Execute(amount);
        }

        rig.Settings.ProfileWrites.Should().Be(writes);
        rig.Vm.PictureGeneration(Series).Should().Be(generation);
        Persisted(rig).Should().Be(Profile(Series, 32, 20));
    }

    // ---- The arithmetic at its edges ----------------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AnIntroOfZero_HasNoMinusEnabled_AndPlusOneGivesOneSecond()
    {
        var rig = Build(Profile(Series, 0, null));
        Begin(rig, Series);

        foreach (var minus in new[] { "-10", "-5", "-1" })
        {
            rig.Vm.NudgeIntroCommand.CanExecute(minus).Should().BeFalse(minus);
        }

        var writes = rig.Settings.ProfileWrites;
        rig.Vm.NudgeIntroCommand.Execute("-1");
        rig.Settings.ProfileWrites.Should().Be(writes, "a refused minus writes nothing");

        rig.Vm.NudgeIntroCommand.Execute("1");
        Persisted(rig).IntroFromStart.Should().Be(Sec(1));
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AnIntroSmallerThanTheStep_IsFlooredAtZero_AndRevertBringsTheExactValueBack()
    {
        var rig = Build(Profile(Series, 3.5, null));
        Begin(rig, Series);

        rig.Vm.NudgeIntroCommand.Execute("-10");
        Persisted(rig).IntroFromStart.Should().Be(TimeSpan.Zero, "floored, never negative");
        rig.Vm.NudgeIntroCommand.CanExecute("-1").Should().BeFalse("the minus buttons grey out the moment the intro reaches 0");

        rig.Vm.NudgeIntroCommand.Execute("10");
        Persisted(rig).IntroFromStart.Should().Be(Sec(10), "the exact 3.5 s is gone by the buttons alone");

        rig.Vm.RevertProfileEditCommand.CanExecute(null).Should().BeTrue();
        rig.Vm.RevertProfileEditCommand.Execute(null);
        Persisted(rig).IntroFromStart.Should().Be(Sec(3.5));
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AVeryLargeIntro_PlusTen_StillSaves_ApplyClampsItLater()
    {
        var rig = Build(Profile(Series, 86400, null));
        Begin(rig, Series);

        rig.Vm.NudgeIntroCommand.Execute("10");

        Persisted(rig).IntroFromStart.Should().Be(Sec(86410));
    }

    /// <summary>
    /// A restored profile may hold <see cref="TimeSpan.MaxValue"/> (SPEC-007 I12), and "the model has no upper bound" must
    /// not end in the crash dialog: a plus on it holds at the top (T-313 review).
    /// </summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AProfileAtTheTopOfTheTimeSpanRange_PlusSaturates_InsteadOfThrowing()
    {
        var rig = Build(new CutProfile(Series, TimeSpan.MaxValue, TimeSpan.MaxValue));
        Begin(rig, Series);

        rig.Vm.NudgeIntroCommand.Execute("1");
        rig.Vm.NudgeOutroCommand.Execute("10");

        Persisted(rig).IntroFromStart.Should().Be(TimeSpan.MaxValue);
        Persisted(rig).OutroFromEnd.Should().Be(TimeSpan.MaxValue);

        rig.Vm.NudgeIntroCommand.Execute("-1");
        Persisted(rig).IntroFromStart.Should().Be(TimeSpan.MaxValue - Sec(1), "a minus from the top still lowers it");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void WithoutAnOutro_PlusCreatesOne_AndNoMinusIsEnabled()
    {
        var rig = Build(Profile(Series, 32, null));
        Begin(rig, Series);

        foreach (var minus in new[] { "-10", "-5", "-1" })
        {
            rig.Vm.NudgeOutroCommand.CanExecute(minus).Should().BeFalse(minus);
        }

        var writes = rig.Settings.ProfileWrites;
        rig.Vm.NudgeOutroCommand.Execute("-5");
        rig.Settings.ProfileWrites.Should().Be(writes);

        rig.Vm.NudgeOutroCommand.Execute("5");
        Persisted(rig).Should().Be(Profile(Series, 32, 5), "the intro is unchanged");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData(3, "-5")]
    [InlineData(10, "-10")]
    [InlineData(0.04, "-1")]
    [InlineData(0, "-1")]
    public void AnOutroThatReachesZeroOrLess_BecomesNone(double outro, string amount)
    {
        var rig = Build(Profile(Series, 32, outro));
        Begin(rig, Series);

        rig.Vm.NudgeOutroCommand.CanExecute(amount).Should().BeTrue("an outro that is stored, even as 0, counts as present");
        rig.Vm.NudgeOutroCommand.Execute(amount);

        Persisted(rig).OutroFromEnd.Should().BeNull("a result of 0 or less is the profile's own no-trim shape");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AStoredZeroOutro_PlusFive_IsFive()
    {
        var rig = Build(Profile(Series, 32, 0));
        Begin(rig, Series);

        rig.Vm.NudgeOutroCommand.Execute("5");

        Persisted(rig).OutroFromEnd.Should().Be(Sec(5));
    }

    // ---- Revert -------------------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Revert_RestoresTheOffsetsThePopupOpenedWith()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);
        rig.Vm.RevertProfileEditCommand.CanExecute(null).Should().BeFalse("nothing changed yet");

        rig.Vm.NudgeIntroCommand.Execute("5");
        rig.Vm.NudgeIntroCommand.Execute("1");
        rig.Vm.NudgeOutroCommand.Execute("-10");
        rig.Vm.RevertProfileEditCommand.CanExecute(null).Should().BeTrue();
        rig.Vm.RevertProfileEditCommand.Execute(null);

        Persisted(rig).Should().Be(Profile(Series, 32, 20));
        rig.Vm.IsEditingProfile.Should().BeTrue("Revert keeps the popup open");
        rig.Vm.SelectedProfile!.Name.Should().Be(Series);
        rig.Vm.RevertProfileEditCommand.CanExecute(null).Should().BeFalse("back where it opened");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Revert_ReturnsAnOutroThatWasRemoved()
    {
        var rig = Build(Profile(Series, 32, 3));
        Begin(rig, Series);
        rig.Vm.NudgeOutroCommand.Execute("-5");
        Persisted(rig).OutroFromEnd.Should().BeNull("precondition");

        rig.Vm.RevertProfileEditCommand.Execute(null);

        Persisted(rig).OutroFromEnd.Should().Be(Sec(3));
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Revert_NeverTouchesAPictureChangedWhileThePopupWasOpen()
    {
        var rig = Build(Profile(Series, 32, 20, thumbnail: @"C:\pics\old.png"));
        Begin(rig, Series);
        rig.Vm.NudgeIntroCommand.Execute("5");

        rig.Vm.ClearThumbnail(rig.Vm.SelectedProfile); // ✕ Picture while the popup is open
        rig.Vm.IsEditingProfile.Should().BeTrue("a picture change keeps the same name, so the edit stays");
        Persisted(rig).ThumbnailPath.Should().BeNull("precondition");

        rig.Vm.RevertProfileEditCommand.Execute(null);

        Persisted(rig).Should().Be(Profile(Series, 32, 20), "the offsets are back, the picture the user removed stays removed");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AMoveAfterAPictureChange_KeepsTheNewPicture()
    {
        var rig = Build(Profile(Series, 32, 20, thumbnail: @"C:\pics\old.png"));
        Begin(rig, Series);
        rig.Vm.ClearThumbnail(rig.Vm.SelectedProfile);

        rig.Vm.NudgeIntroCommand.Execute("1");

        Persisted(rig).Should().Be(Profile(Series, 33, 20), "built from the CURRENT persisted profile, not the one the popup opened on");
    }

    // ---- Done, Escape, and what ends the edit --------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Done_EndsTheEdit_AndWritesNothing_AndReopeningTakesANewSnapshot()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);
        var writes = rig.Settings.ProfileWrites;
        var raised = Watch(rig.Vm);

        rig.Vm.EndProfileEditCommand.Execute(null);

        rig.Vm.IsEditingProfile.Should().BeFalse();
        rig.Vm.EditedProfile.Should().BeNull();
        raised.Should().Contain(nameof(BulkCutViewModel.IsEditingProfile));
        rig.Settings.ProfileWrites.Should().Be(writes);

        rig.Vm.EditProfileCommand.Execute(null);
        rig.Vm.NudgeIntroCommand.Execute("5");
        rig.Vm.EndProfileEditCommand.Execute(null);
        rig.Vm.EditProfileCommand.Execute(null);
        rig.Vm.RevertProfileEditCommand.CanExecute(null).Should().BeFalse("reopening snapshots the values as they are now");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ANullSelectionPushedMidRefresh_NeverEndsTheEdit()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);

        rig.Vm.SelectedProfile = null;

        rig.Vm.IsEditingProfile.Should().BeTrue("the bar's two-way binding pushes null while it is re-projected");
        rig.Vm.EditedProfile!.Name.Should().Be(Series);

        rig.Vm.NudgeIntroCommand.Execute("1");
        Persisted(rig).IntroFromStart.Should().Be(Sec(33), "a move after the null still works and re-selects");
        rig.Vm.SelectedProfile!.Name.Should().Be(Series);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AnotherChipClicked_EndsTheEdit()
    {
        var rig = Build(Profile(Series, 32, 20), Profile(Other, 5, null));
        Begin(rig, Series);

        Select(rig, Other);

        rig.Vm.IsEditingProfile.Should().BeFalse();
        rig.Vm.EditedProfile.Should().BeNull();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ThePickedChipClickedAgain_KeepsTheEdit()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);

        rig.Vm.SelectedProfile = rig.Vm.Profiles.Single();

        rig.Vm.IsEditingProfile.Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Delete_EndsTheEdit()
    {
        var rig = Build(Profile(Series, 32, 20), Profile(Other, 5, null));
        Begin(rig, Series);

        rig.Vm.DeleteSelectedProfile();

        rig.Vm.IsEditingProfile.Should().BeFalse("the persisted profile is gone, so the re-point finds none");
        rig.Settings.CutProfiles.Select(p => p.Name).Should().Equal(Other);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public async Task SavingANewProfile_EndsTheEdit()
    {
        var rig = Build(Profile(Series, 32, 20));
        var row = await AddRowAsync(rig, @"C:\v\ep01.mp4");
        rig.Vm.SelectedItem = row;
        Begin(rig, Series);

        rig.Vm.SaveProfile("Brand new");

        rig.Vm.SelectedProfile!.Name.Should().Be("Brand new", "precondition: a save selects what it saved");
        rig.Vm.IsEditingProfile.Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public async Task APictureLandingForAnotherProfile_SelectsItAndEndsTheEdit()
    {
        var rig = Build(Profile(Series, 32, 20), Profile(Other, 5, null));
        var row = await AddRowAsync(rig, @"C:\v\ep01.mp4");
        rig.Vm.SelectedItem = row;
        Begin(rig, Series);
        var picture = Png("landing.png", 64, 36);

        rig.Vm.UploadThumbnail(rig.Vm.Profiles.Single(p => p.Name == Other), picture)
            .Should().BeTrue("precondition: an upload for ANOTHER profile");

        rig.Vm.SelectedProfile!.Name.Should().Be(Other);
        rig.Vm.IsEditingProfile.Should().BeFalse("D2: the selection became a profile with another name");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void FoldingTheCard_EndsTheEdit_InTheViewModel()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);

        rig.Vm.ProfilesExpanded = false;

        rig.Vm.IsEditingProfile.Should().BeFalse();
        rig.Vm.ProfilesExpanded.Should().BeFalse("precondition: the fold itself stands");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void FoldingTheCard_WritesTheFoldBeforeTheEditEnds_SoTheViewKnowsWhereFocusGoes()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);
        var foldedWhenTheEditEnded = new List<bool>();
        rig.Vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(BulkCutViewModel.IsEditingProfile) && !rig.Vm.IsEditingProfile)
            {
                foldedWhenTheEditEnded.Add(!rig.Vm.ProfilesExpanded);
            }
        };

        rig.Vm.ProfilesExpanded = true; // already open: no change, nothing ends
        rig.Vm.IsEditingProfile.Should().BeTrue();

        rig.Vm.ProfilesExpanded = false;

        foldedWhenTheEditEnded.Should().Equal(new[] { true }, "the view returns focus to the caption toggle, not the collapsed Edit button, by reading this");
    }

    // ---- A restore while the popup is open ------------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ARestoreWhoseOverwriteIsAccepted_RepointsTheEditToTheBackupsValuesAndLetterCase()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);
        var backup = Path.Combine(_dir, "backup.vsjprofiles");
        ProfileBackup.Export(new[] { Profile("SERIES", 99, 7) }, backup);
        rig.Vm.ChooseProfileImportPath = () => backup;
        rig.Vm.ConfirmProfileOverwrite = _ => true;

        rig.Vm.ImportProfiles();

        rig.Vm.IsEditingProfile.Should().BeTrue();
        rig.Vm.EditedProfile.Should().Be(Profile("SERIES", 99, 7));
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ARestoreWhoseOverwriteIsDeclined_ChangesNothing_AndTheEditStays()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);
        var backup = Path.Combine(_dir, "backup.vsjprofiles");
        ProfileBackup.Export(new[] { Profile("SERIES", 99, 7) }, backup);
        rig.Vm.ChooseProfileImportPath = () => backup;
        rig.Vm.ConfirmProfileOverwrite = _ => false;

        rig.Vm.ImportProfiles();

        rig.Vm.IsEditingProfile.Should().BeTrue();
        rig.Vm.EditedProfile.Should().Be(Profile(Series, 32, 20));
    }

    // ---- The commands tell their buttons --------------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void EveryNewCommand_RaisesCanExecuteChanged_WhenTheEditBeginsMovesAndEnds()
    {
        var rig = Build(Profile(Series, 32, 20));
        Select(rig, Series);
        var commands = new Dictionary<string, RelayCommand>
        {
            [nameof(BulkCutViewModel.EditProfileCommand)] = rig.Vm.EditProfileCommand,
            [nameof(BulkCutViewModel.EndProfileEditCommand)] = rig.Vm.EndProfileEditCommand,
            [nameof(BulkCutViewModel.NudgeIntroCommand)] = rig.Vm.NudgeIntroCommand,
            [nameof(BulkCutViewModel.NudgeOutroCommand)] = rig.Vm.NudgeOutroCommand,
            [nameof(BulkCutViewModel.RevertProfileEditCommand)] = rig.Vm.RevertProfileEditCommand,
        };
        var raises = commands.Keys.ToDictionary(k => k, _ => 0);
        foreach (var (name, command) in commands)
        {
            command.CanExecuteChanged += (_, _) => raises[name]++;
        }

        void Expect(string step, params string[] mustRaise)
        {
            foreach (var name in mustRaise)
            {
                raises[name].Should().BeGreaterThan(0, $"{name} must tell its button after: {step}");
            }

            foreach (var name in raises.Keys.ToList())
            {
                raises[name] = 0;
            }
        }

        rig.Vm.EditProfileCommand.Execute(null);
        Expect("the edit began", commands.Keys.ToArray());

        rig.Vm.NudgeIntroCommand.Execute("5");
        Expect("a move", nameof(BulkCutViewModel.NudgeIntroCommand), nameof(BulkCutViewModel.NudgeOutroCommand), nameof(BulkCutViewModel.RevertProfileEditCommand));

        rig.Vm.RevertProfileEditCommand.Execute(null);
        Expect("a revert", nameof(BulkCutViewModel.NudgeIntroCommand), nameof(BulkCutViewModel.NudgeOutroCommand), nameof(BulkCutViewModel.RevertProfileEditCommand));

        rig.Vm.EndProfileEditCommand.Execute(null);
        Expect("the edit ended", commands.Keys.ToArray());
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void EditedProfile_RaisesPropertyChanged_OnEachSave()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);
        var raised = Watch(rig.Vm);

        rig.Vm.NudgeIntroCommand.Execute("5");
        raised.Count(n => n == nameof(BulkCutViewModel.EditedProfile)).Should().BeGreaterThan(0);

        raised.Clear();
        rig.Vm.NudgeOutroCommand.Execute("-1");
        raised.Should().Contain(nameof(BulkCutViewModel.EditedProfile));
    }

    // ---- What an apply sees ----------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public async Task AnApplyRightAfterAMove_UsesTheMovedValues()
    {
        var rig = Build(Profile(Series, 32, 20));
        var row = await AddRowAsync(rig, @"C:\v\ep01.mp4");
        rig.Vm.SelectedItem = row;
        Begin(rig, Series);

        rig.Vm.NudgeIntroCommand.Execute("5");
        rig.Vm.ApplyProfileToSelected();

        row.IntroEnd.Requested.Should().Be(Sec(37), "the apply reads the re-selected, moved profile");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public async Task AMoveChangesTheSavedProfileOnly_RowsThatTookItEarlierKeepTheirCuts()
    {
        var rig = Build(Profile(Series, 32, 20));
        var row = await AddRowAsync(rig, @"C:\v\ep01.mp4");
        rig.Vm.SelectedItem = row;
        Select(rig, Series);
        rig.Vm.ApplyProfileToSelected();
        row.IntroEnd.Requested.Should().Be(Sec(32), "precondition: the row took the profile");
        rig.Vm.EditProfileCommand.Execute(null);

        rig.Vm.NudgeIntroCommand.Execute("5");

        row.IntroEnd.Requested.Should().Be(Sec(32), "a row records no link to the profile it took, so a move cannot reach it");
    }

    // ---- The real view ---------------------------------------------------------------------------------

    /// <summary>
    /// The popup stays on its profile across its own saves with the REAL bar: the ListBox binds SelectedItem two-way
    /// and re-projecting the bar clears it, so a move that did not re-select would leave the bar on null.
    /// Modelled on <c>ProfilePictureRefreshTests.MovingTheSelectionWhileTheGrabIsInFlight_WithTheRealProfileBar</c>.
    /// </summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void TwoMoves_WithTheRealProfileBar_KeepTheEditAndTheBarsSelection()
    {
        StaViewHarness.OnSta(() =>
        {
            var rig = Build(Profile(Series, 32, 20), Profile(Other, 5, null));
            var view = new BulkCutView { DataContext = rig.Vm };
            StaViewHarness.LayOut(view, 1280, 800);

            var bar = StaViewHarness.Find<ListBox>(view, "ProfileBar")!;
            bar.SelectedItem = rig.Vm.Profiles.Single(p => p.Name == Series);
            rig.Vm.SelectedProfile!.Name.Should().Be(Series, "precondition: the bar drives the selection");

            rig.Vm.EditProfileCommand.Execute(null);
            rig.Vm.NudgeIntroCommand.Execute("5");
            rig.Vm.NudgeIntroCommand.Execute("5");
            StaViewHarness.LayOut(view, 1280, 800);

            rig.Vm.IsEditingProfile.Should().BeTrue();
            Persisted(rig).IntroFromStart.Should().Be(Sec(42));
            rig.Vm.SelectedProfile!.Name.Should().Be(Series);
            bar.SelectedItem.Should().NotBeNull();
            bar.SelectedItem.Should().BeSameAs(rig.Vm.SelectedProfile, "the bar shows the same selection");
        });
    }

    // ---- The view's structure ---------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheEditPopup_IsBuiltLikeTheSavePopup_AndHoldsTwelveNudgeButtons()
    {
        StaViewHarness.OnSta(() =>
        {
            var rig = Build(Profile(Series, 32, 20));
            var view = new BulkCutView { DataContext = rig.Vm };
            StaViewHarness.LayOut(view, 1280, 800);

            var popup = StaViewHarness.Find<System.Windows.Controls.Primitives.Popup>(view, "EditProfilePopup");
            popup.Should().NotBeNull("the view must declare the Edit popup");
            popup!.StaysOpen.Should().BeTrue("T-138: the dismissal is ours, never a mouse capture");
            popup.AllowsTransparency.Should().BeFalse("T-138: a layered window can sit invisibly over the app");
            popup.PopupAnimation.Should().Be(System.Windows.Controls.Primitives.PopupAnimation.None);

            var child = (System.Windows.FrameworkElement)popup.Child;
            child.Measure(new System.Windows.Size(1280, 800));
            child.Arrange(new System.Windows.Rect(0, 0, 1280, 800));
            child.UpdateLayout();

            var nudges = StaViewHarness.Descendants<Button>(child)
                .Where(b => b.Command == rig.Vm.NudgeIntroCommand || b.Command == rig.Vm.NudgeOutroCommand)
                .ToList();
            nudges.Should().HaveCount(12, "six amounts for the intro and six for the outro");

            foreach (var (command, name) in new[] { (rig.Vm.NudgeIntroCommand, "intro"), (rig.Vm.NudgeOutroCommand, "outro") })
            {
                var row = nudges.Where(b => b.Command == command).ToList();
                row.Select(b => (string)b.Content).Should().Equal(new[] { "-10", "-5", "-1", "+1", "+5", "+10" }, $"the {name} row, in this order");
                foreach (var button in row)
                {
                    button.CommandParameter.Should().Be((string)button.Content, "the label is the amount");
                }
            }
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheEditButton_SitsAfterApplyAndBeforeTheCamera_AlwaysShown_WithATooltipOnDisabled()
    {
        StaViewHarness.OnSta(() =>
        {
            var rig = Build();
            var view = new BulkCutView { DataContext = rig.Vm };
            StaViewHarness.LayOut(view, 1280, 800);

            var actions = StaViewHarness.Find<System.Windows.Controls.Panel>(view, "ProfileActions")!;
            var edit = StaViewHarness.Find<Button>(view, "EditProfileButton");
            edit.Should().NotBeNull();

            var children = actions.Children.Cast<System.Windows.UIElement>().ToList();
            var applyIndex = children.FindIndex(c => c is Border b && b.Child is StackPanel s && s.Children.OfType<Button>().Any(x => x.Command == rig.Vm.ApplyProfileToAllCommand));
            var editIndex = children.IndexOf(edit!);
            var cameraIndex = children.FindIndex(c => c is Button b && b.Command == rig.Vm.SnapshotProfileThumbnailCommand);

            applyIndex.Should().BeGreaterThanOrEqualTo(0, "precondition: the Apply pair is a Border in the row");
            editIndex.Should().Be(applyIndex + 1, "right after the Apply split-control (SPEC-011 I154)");
            cameraIndex.Should().Be(editIndex + 1, "and right before 📷 Use current frame");

            edit!.Visibility.Should().Be(System.Windows.Visibility.Visible, "shown with no profiles at all (I110)");
            edit.IsEnabled.Should().BeFalse("nothing to edit");
            System.Windows.Controls.ToolTipService.GetShowOnDisabled(edit).Should().BeTrue("WPF shows no tooltip on a disabled control otherwise");
            edit.Command.Should().BeSameAs(rig.Vm.EditProfileCommand);

            var camera = (Button)children[cameraIndex];
            System.Windows.Controls.ToolTipService.GetShowOnDisabled(camera).Should().BeTrue("the same promise for 📷, whose tooltip carries its reason");
        });
    }

    // ---- The view's glue (code-behind handlers, called directly: the windowless harness opens no Popup) ------------

    private static void CallHandler(BulkCutView view, string name, params object?[] args)
    {
        var method = typeof(BulkCutView).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
        method.Should().NotBeNull($"the view must declare {name}");
        method!.Invoke(view, args);
    }

    /// <summary>
    /// WPF closes a Popup by itself when its tab is switched away. <c>IsOpen</c> is bound one way, so without this the edit
    /// stayed open with its button disabled and no popup to end it (T-313 review, found with the real window).
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void APopupWpfClosesByItself_EndsTheEdit_SoTheViewModelAndThePopupNeverDisagree()
    {
        StaViewHarness.OnSta(() =>
        {
            var rig = Build(Profile(Series, 32, 20));
            var view = new BulkCutView { DataContext = rig.Vm };
            StaViewHarness.LayOut(view, 1280, 800);
            Begin(rig, Series);
            rig.Vm.EditProfileCommand.CanExecute(null).Should().BeFalse("precondition: an edit is open, so Edit is disabled");

            CallHandler(view, "OnEditProfilePopupClosed", null, EventArgs.Empty);

            rig.Vm.IsEditingProfile.Should().BeFalse();
            rig.Vm.EditProfileCommand.CanExecute(null).Should().BeTrue("the button is usable again");
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void ThePopupClosedHandler_IsANoOp_WhenTheViewModelAlreadyEndedTheEdit()
    {
        StaViewHarness.OnSta(() =>
        {
            var rig = Build(Profile(Series, 32, 20));
            var view = new BulkCutView { DataContext = rig.Vm };
            StaViewHarness.LayOut(view, 1280, 800);
            Begin(rig, Series);
            rig.Vm.EndProfileEditCommand.Execute(null);
            var writes = rig.Settings.ProfileWrites;

            CallHandler(view, "OnEditProfilePopupClosed", null, EventArgs.Empty);

            rig.Vm.IsEditingProfile.Should().BeFalse();
            rig.Settings.ProfileWrites.Should().Be(writes);
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void EscapeInThePopup_EndsTheEdit_AndAnotherKeyDoesNot()
    {
        StaViewHarness.OnSta(() =>
        {
            var rig = Build(Profile(Series, 32, 20));
            var view = new BulkCutView { DataContext = rig.Vm };
            StaViewHarness.LayOut(view, 1280, 800);
            Begin(rig, Series);
            var popup = StaViewHarness.Find<System.Windows.Controls.Primitives.Popup>(view, "EditProfilePopup")!;
            using var source = new HwndSource(new HwndSourceParameters("t313-escape") { Width = 1, Height = 1 });

            KeyEventArgs Key(Key key) => new(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.KeyDownEvent };

            var enter = Key(System.Windows.Input.Key.Enter);
            CallHandler(view, "OnEditProfileKeyDown", popup.Child, enter);
            rig.Vm.IsEditingProfile.Should().BeTrue("only Escape ends it");
            enter.Handled.Should().BeFalse();

            var escape = Key(System.Windows.Input.Key.Escape);
            CallHandler(view, "OnEditProfileKeyDown", popup.Child, escape);
            rig.Vm.IsEditingProfile.Should().BeFalse();
            escape.Handled.Should().BeTrue();
            rig.Settings.ProfileWrites.Should().Be(1, "Escape writes nothing: only the fixture's own save");
        });
    }

    // ---- plumbing ---------------------------------------------------------------------------------------

    private sealed record Rig(BulkCutViewModel Vm, FakeSettings Settings, BulkFakeProbe Probe);

    // ---- T-314: rename ------------------------------------------------------------------------------

    private const string NewName = "S1 intro";

    private string StoreRoot => Path.Combine(_dir, "store");

    private ProfileThumbnailStore Store => new(StoreRoot);

    /// <summary>A picture stored the way the app stores one for <paramref name="profile"/>: under its safe name in the root.</summary>
    private string StoredPicture(string profile) => Store.Save(profile, Png($"src-{Guid.NewGuid():N}.png", 16, 9));

    private string PathInStore(string profile) => Path.Combine(StoreRoot, ProfileThumbnailStore.SafeFileName(profile) + ".png");

    private string[] StoreFiles() =>
        Directory.Exists(StoreRoot)
            ? Directory.GetFiles(StoreRoot, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal).ToArray()
            : Array.Empty<string>();

    private static void Rename(Rig rig, string name)
    {
        rig.Vm.EditedProfileName = name;
        rig.Vm.RenameProfileCommand.Execute(null);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Rename_KeepsThePlaceAndTheValues_CarriesThePicture_AndStaysOnTheProfile()
    {
        var picture = StoredPicture("Season 1");
        var bytes = File.ReadAllBytes(picture);
        var rig = Build(Profile("First", 1, null), Profile("Season 1", 32, 20, picture), Profile("Last", 2, null));
        Begin(rig, "Season 1");
        rig.Vm.EditedProfileName.Should().Be("Season 1", "an edit begins with the profile's own name in the box");
        var writes = rig.Settings.ProfileWrites;

        Rename(rig, NewName);

        rig.Settings.CutProfiles.Select(p => p.Name).Should().Equal("First", NewName, "Last");
        rig.Settings.CutProfiles[1].Should().Be(Profile(NewName, 32, 20, PathInStore(NewName)), "only the name and the picture's file moved");
        File.ReadAllBytes(PathInStore(NewName)).Should().Equal(bytes);
        File.Exists(picture).Should().BeFalse("the old file would be overwritten by a later profile of the old name");
        StoreFiles().Should().Equal(PathInStore(NewName));
        rig.Settings.ProfileWrites.Should().Be(writes + 1);
        rig.Vm.IsEditingProfile.Should().BeTrue("the popup stays open");
        rig.Vm.EditedProfile.Should().Be(rig.Settings.CutProfiles[1]);
        rig.Vm.EditedProfileName.Should().Be(NewName);
        rig.Vm.SelectedProfile.Should().BeSameAs(rig.Vm.Profiles[1], "the bar selects the renamed profile");
        rig.Vm.RenameProfileCommand.CanExecute(null).Should().BeFalse("the box now holds the current name");
        rig.Vm.Operation.Error.Should().BeNull();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void RenameThenRevert_PutsTheOpenedOffsetsBack_UnderTheNewName()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);
        rig.Vm.NudgeIntroCommand.Execute("5");

        Rename(rig, NewName);
        rig.Vm.RevertProfileEditCommand.Execute(null);

        rig.Settings.CutProfiles.Should().Equal(Profile(NewName, 32, 20));
        rig.Vm.IsEditingProfile.Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void WhenNotEditing_RenameIsDisabled_AndAnExecuteWritesNothing()
    {
        var rig = Build(Profile(Series, 32, 20));
        Select(rig, Series);
        var writes = rig.Settings.ProfileWrites;
        rig.Vm.EditedProfileName = NewName;

        rig.Vm.RenameProfileCommand.CanExecute(null).Should().BeFalse();
        rig.Vm.RenameProfileCommand.Execute(null);

        rig.Vm.RenameRefusal.Should().BeNull("there is no box to explain");
        rig.Settings.ProfileWrites.Should().Be(writes);
        rig.Settings.CutProfiles.Should().Equal(Profile(Series, 32, 20));
    }

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void ABlankName_IsRefusedWithItsReason_AndWritesNothing(string? typed)
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);
        var writes = rig.Settings.ProfileWrites;

        Rename(rig, typed!);

        rig.Vm.RenameRefusal.Should().Be("Type a name for the profile.");
        rig.Vm.RenameProfileCommand.CanExecute(null).Should().BeFalse();
        rig.Settings.ProfileWrites.Should().Be(writes);
        rig.Settings.CutProfiles.Should().Equal(Profile(Series, 32, 20));
    }

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData("Other")]
    [InlineData("OTHER")]
    [InlineData("  other  ")]
    public void AnotherProfilesName_InAnyLetterCase_IsRefused_AndBothProfilesAndPicturesStay(string typed)
    {
        var mine = StoredPicture(Series);
        var theirs = StoredPicture(Other);
        var (mineBytes, theirBytes) = (File.ReadAllBytes(mine), File.ReadAllBytes(theirs));
        var rig = Build(Profile(Series, 32, 20, mine), Profile(Other, 5, null, theirs));
        Begin(rig, Series);
        var writes = rig.Settings.ProfileWrites;
        var files = StoreFiles();

        Rename(rig, typed);

        rig.Vm.RenameRefusal.Should().Be("Another profile is already called \"Other\".");
        rig.Vm.RenameProfileCommand.CanExecute(null).Should().BeFalse();
        rig.Settings.ProfileWrites.Should().Be(writes);
        rig.Settings.CutProfiles.Should().Equal(Profile(Series, 32, 20, mine), Profile(Other, 5, null, theirs));
        StoreFiles().Should().Equal(files);
        File.ReadAllBytes(mine).Should().Equal(mineBytes);
        File.ReadAllBytes(theirs).Should().Equal(theirBytes);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void APictureLockedDuringTheCarry_ReportsIt_AndRenamesNothing()
    {
        var picture = StoredPicture(Series);
        var rig = Build(Profile(Series, 32, 20, picture));
        Begin(rig, Series);
        var writes = rig.Settings.ProfileWrites;

        using (new FileStream(picture, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Rename(rig, NewName);
        }

        rig.Settings.ProfileWrites.Should().Be(writes);
        rig.Settings.CutProfiles.Should().Equal(Profile(Series, 32, 20, picture));
        StoreFiles().Should().Equal(new[] { picture }, "no .incoming and no file under the new stem");
        rig.Vm.Operation.Error.Should().NotBeNull();
        rig.Vm.Operation.Error!.Message.Should().Be("The profile's picture could not be moved, so the profile was not renamed.");
        rig.Vm.Operation.Error.Category.Should().Be(ErrorCategory.PermissionDenied);
        rig.Vm.Operation.Error.Hint.Should().Be("The picture may be open in another program. Close it and try again.");
        rig.Vm.Operation.Error.RawTail.Should().NotBeNullOrWhiteSpace("the store's message is the copyable detail");
        rig.Vm.IsEditingProfile.Should().BeTrue();
        rig.Vm.EditedProfileName.Should().Be(NewName, "the typed name stays, to try again");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ALaterSuccessfulRename_RetractsTheFailureItReported()
    {
        var picture = StoredPicture(Series);
        var rig = Build(Profile(Series, 32, 20, picture));
        Begin(rig, Series);
        using (new FileStream(picture, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Rename(rig, NewName);
        }

        rig.Vm.Operation.Error.Should().NotBeNull("precondition");

        rig.Vm.RenameProfileCommand.Execute(null);

        rig.Vm.Operation.Error.Should().BeNull();
        rig.Settings.CutProfiles.Single().Name.Should().Be(NewName);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ASuccessfulRename_NeverErasesAnErrorItDidNotReport()
    {
        var picture = StoredPicture(Series);
        var rig = Build(Profile(Series, 32, 20, picture));
        Begin(rig, Series);
        using (new FileStream(picture, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Rename(rig, NewName);
        }

        var unrelated = new UserFacingError(ErrorCategory.InvalidArgument, "Something else failed.", "detail", "hint");
        rig.Vm.Operation.ReportFailure(unrelated);

        rig.Vm.RenameProfileCommand.Execute(null);

        rig.Vm.Operation.Error.Should().BeSameAs(unrelated);
        rig.Settings.CutProfiles.Single().Name.Should().Be(NewName);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ACaseOnlyRename_TouchesNoFile_AndKeepsThePath()
    {
        var picture = StoredPicture("ep intro");
        File.SetCreationTimeUtc(picture, new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc));
        var rig = Build(Profile("ep intro", 32, 20, picture));
        Begin(rig, "ep intro");

        // Held exclusively: a carry would have to read it, and would fail.
        using (new FileStream(picture, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Rename(rig, "Ep Intro");
        }

        rig.Vm.Operation.Error.Should().BeNull();
        rig.Settings.CutProfiles.Should().Equal(Profile("Ep Intro", 32, 20, picture));
        File.GetCreationTimeUtc(picture).Should().Be(new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc), "nothing was copied");
        StoreFiles().Should().Equal(picture);
        rig.Vm.EditedProfileName.Should().Be("Ep Intro");
        rig.Vm.SelectedProfile!.Name.Should().Be("Ep Intro");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData(Series)]
    [InlineData("  Series  ")]
    public void TheCurrentName_IsANoOp(string typed)
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);
        var writes = rig.Settings.ProfileWrites;

        Rename(rig, typed);

        rig.Vm.RenameRefusal.Should().BeNull();
        rig.Vm.RenameProfileCommand.CanExecute(null).Should().BeFalse();
        rig.Settings.ProfileWrites.Should().Be(writes);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void TheNameIsTrimmed_AndAProfileWithNoPicture_RenamesWithNone()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);

        Rename(rig, "  S1  ");

        rig.Settings.CutProfiles.Should().Equal(Profile("S1", 32, 20));
        rig.Vm.EditedProfileName.Should().Be("S1");
        StoreFiles().Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void EachNameTyped_AsksTheButtonAndTheRefusalLineAgain_AndANewEditStartsFromTheProfilesName()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);
        var raised = Watch(rig.Vm);
        var asked = 0;
        rig.Vm.RenameProfileCommand.CanExecuteChanged += (_, _) => asked++;

        rig.Vm.EditedProfileName = "A";
        rig.Vm.EditedProfileName = "AB";

        asked.Should().Be(2);
        raised.Count(n => n == nameof(BulkCutViewModel.RenameRefusal)).Should().Be(2);

        rig.Vm.EndProfileEditCommand.Execute(null);
        rig.Vm.EditProfileCommand.Execute(null);
        rig.Vm.EditedProfileName.Should().Be(Series, "the name typed in the earlier edit is gone");
    }

    /// <summary>The list can change under an open popup: a restore that brings the typed name must refuse it on screen.</summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ARestoreThatBringsTheTypedName_WhileEditing_AsksTheButtonAndTheRefusalLineAgain()
    {
        var rig = Build(Profile(Series, 32, 20));
        Begin(rig, Series);
        rig.Vm.EditedProfileName = "Fresh";
        var backup = Path.Combine(_dir, "restore.vsjprofiles");
        ProfileBackup.Export(new[] { Profile("Fresh", 1, null) }, backup);
        rig.Vm.ChooseProfileImportPath = () => backup;
        var raised = Watch(rig.Vm);
        var asked = 0;
        rig.Vm.RenameProfileCommand.CanExecuteChanged += (_, _) => asked++;

        rig.Vm.ImportProfiles();

        rig.Vm.IsEditingProfile.Should().BeTrue("precondition: a restore leaves the edit on its profile");
        raised.Should().Contain(nameof(BulkCutViewModel.RenameRefusal));
        asked.Should().BeGreaterThan(0);
        rig.Vm.RenameRefusal.Should().Be("Another profile is already called \"Fresh\".");
        rig.Vm.RenameProfileCommand.CanExecute(null).Should().BeFalse();
    }

    /// <summary>A missing file is what an apply re-takes, so the renamed profile still points at one: its own, never the old name's.</summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AMissingStorePicture_PointsAtTheNewNamesSlot_NeverTheOldNames()
    {
        var rig = Build(Profile(Series, 32, 20, PathInStore(Series)));
        Begin(rig, Series);

        Rename(rig, NewName);

        rig.Settings.CutProfiles.Should().Equal(Profile(NewName, 32, 20, PathInStore(NewName)));
        StoreFiles().Should().BeEmpty("nothing is created");
        rig.Vm.Operation.Error.Should().BeNull();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData("outside")]
    [InlineData("another-stem")]
    public void AMissingPictureTheStoreNeverOwned_IsDropped(string where)
    {
        var path = where == "outside" ? Path.Combine(_dir, "gone.png") : PathInStore("somebody else");
        var rig = Build(Profile(Series, 32, 20, path));
        Begin(rig, Series);

        Rename(rig, NewName);

        rig.Settings.CutProfiles.Should().Equal(Profile(NewName, 32, 20));
    }

    /// <summary>A file left over under the new name belongs to an earlier picture: pointing at it would show that one.</summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AMissingPicture_WhoseNewSlotHoldsALeftover_IsDropped()
    {
        var leftover = StoredPicture(NewName);
        var rig = Build(Profile(Series, 32, 20, PathInStore(Series)));
        Begin(rig, Series);

        Rename(rig, NewName);

        rig.Settings.CutProfiles.Should().Equal(Profile(NewName, 32, 20));
        File.Exists(leftover).Should().BeTrue("untouched");
    }

    /// <summary>
    /// The carry displaces whatever sits under the new name. A settings file that never took an earlier write can still
    /// name such a leftover, so a copy of it is kept.
    /// </summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ALeftoverUnderTheNewName_IsCopiedAside_BeforeTheCarryReplacesIt()
    {
        var leftover = StoredPicture(NewName);
        var leftoverBytes = File.ReadAllBytes(leftover);
        var rig = Build(Profile(Series, 32, 20, StoredPicture(Series)));
        Begin(rig, Series);

        Rename(rig, NewName);

        rig.Settings.CutProfiles.Should().Equal(Profile(NewName, 32, 20, PathInStore(NewName)));
        var kept = Directory.GetFiles(Path.Combine(StoreRoot, ProfileThumbnailStore.ReplacedFolderName));
        kept.Should().ContainSingle();
        File.ReadAllBytes(kept[0]).Should().Equal(leftoverBytes);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ALeftoverThatCannotBeCopied_FailsTheRename_AndReplacesNothing()
    {
        var leftover = StoredPicture(NewName);
        var picture = StoredPicture(Series);
        var rig = Build(Profile(Series, 32, 20, picture));
        Begin(rig, Series);

        using (new FileStream(leftover, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Rename(rig, NewName);
        }

        rig.Settings.CutProfiles.Should().Equal(Profile(Series, 32, 20, picture));
        rig.Vm.Operation.Error.Should().NotBeNull();
        File.Exists(leftover).Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AHandEditedPathHoldingANul_IsDroppedByARename_WithoutAThrow()
    {
        var rig = Build(Profile(Series, 32, 20, "C:\\pics\\a\0b.png"));
        Begin(rig, Series);

        Rename(rig, NewName);

        rig.Settings.CutProfiles.Should().Equal(Profile(NewName, 32, 20));
    }

    /// <summary>
    /// The settings write is best-effort. If it never reached the file, the file still names the old picture, so
    /// deleting that picture would leave the profile with nothing after a restart.
    /// </summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void WhenTheSettingsWriteFails_TheOldPictureIsKept()
    {
        var settingsPath = Path.Combine(_dir, "settings.json");
        var picture = StoredPicture(Series);
        var settings = new AppSettings(settingsPath);
        settings.SaveProfile(Profile(Series, 32, 20, picture));
        var vm = new BulkCutViewModel(
            new BulkFakeProbe(), new ThrowingFakeSplitEngine(), new FakeThumbnailService(), settings, new FakeBulkTrimEngine(),
            thumbnailStore: Store, thumbnailDelay: NeverSettles, selectionOpenDelay: (_, _) => Task.CompletedTask);
        vm.SelectedProfile = vm.Profiles.Single();
        vm.EditProfileCommand.Execute(null);
        File.SetAttributes(settingsPath, FileAttributes.ReadOnly);
        try
        {
            vm.EditedProfileName = NewName;
            vm.RenameProfileCommand.Execute(null);
        }
        finally
        {
            File.SetAttributes(settingsPath, FileAttributes.Normal);
        }

        settings.LastWriteSucceeded.Should().BeFalse("precondition: the write did not reach the file");
        new AppSettings(settingsPath).CutProfiles.Should().Equal(new[] { Profile(Series, 32, 20, picture) }, "the file is as it was");
        File.Exists(picture).Should().BeTrue("and it still has its picture");
        vm.Profiles.Single().Name.Should().Be(NewName, "for this session the rename stands, like every unsaved setting");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData("series", "series")]
    [InlineData("My own words", "My own words")]
    public void ARestoreThatReCasesTheName_IsFollowedByAnUntypedBox_AndLeavesATypedOne(string typed, string expectedOrTyped)
    {
        var rig = Build(Profile("series", 32, 20));
        Begin(rig, "series");
        rig.Vm.EditedProfileName = typed;
        var backup = Path.Combine(_dir, "recase.vsjprofiles");
        ProfileBackup.Export(new[] { Profile("SERIES", 32, 20) }, backup);
        rig.Vm.ChooseProfileImportPath = () => backup;
        rig.Vm.ConfirmProfileOverwrite = _ => true;

        rig.Vm.ImportProfiles();

        rig.Vm.EditedProfile!.Name.Should().Be("SERIES", "precondition: the restore re-cased the profile under the edit");
        rig.Vm.EditedProfileName.Should().Be(typed == "series" ? "SERIES" : expectedOrTyped);
        rig.Vm.RenameProfileCommand.CanExecute(null).Should().Be(typed != "series", "an untyped box must not rename it back");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData("outside")]
    [InlineData("replaced")]
    [InlineData("another-stem")]
    public void APictureTheStoreDoesNotOwnUnderThisName_IsKeptAsItIs(string where)
    {
        var source = Png("hand.png", 16, 9);
        var path = where switch
        {
            "outside" => Path.Combine(_dir, ProfileThumbnailStore.SafeFileName(Series) + ".png"),
            "replaced" => Path.Combine(StoreRoot, ProfileThumbnailStore.ReplacedFolderName, ProfileThumbnailStore.SafeFileName(Series) + ".png"),
            _ => PathInStore("somebody else"),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.Copy(source, path);
        var rig = Build(Profile(Series, 32, 20, path));
        Begin(rig, Series);
        var files = StoreFiles();

        Rename(rig, NewName);

        rig.Settings.CutProfiles.Should().Equal(Profile(NewName, 32, 20, path));
        File.Exists(path).Should().BeTrue("never deleted");
        StoreFiles().Should().Equal(files, "never copied");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void WhenSettingsRefuseAfterTheCarry_TheCopyIsDeleted_AndTheLineSaysWhy()
    {
        var picture = StoredPicture(Series);
        var rig = Build(Profile(Series, 32, 20, picture));
        Begin(rig, Series);
        rig.Settings.RenameOverride = (_, _) =>
        {
            rig.Settings.SaveProfile(Profile(NewName, 1, null)); // the name was taken while the picture was carried
            return false;
        };

        Rename(rig, NewName);

        rig.Settings.CutProfiles.First().Should().Be(Profile(Series, 32, 20, picture), "nothing renamed");
        StoreFiles().Should().Equal(new[] { picture }, "the copy is gone");
        rig.Vm.Operation.Error.Should().BeNull();
        rig.Vm.RenameRefusal.Should().Be($"Another profile is already called \"{NewName}\".");
        rig.Vm.RenameProfileCommand.CanExecute(null).Should().BeFalse();
        rig.Vm.IsEditingProfile.Should().BeTrue();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AnOldFileThatCannotBeDeleted_IsLeftBehind_AndTheRenameStands()
    {
        var picture = StoredPicture(Series);
        var rig = Build(Profile(Series, 32, 20, picture));
        Begin(rig, Series);

        // Readable (the copy succeeds), not deletable.
        using (new FileStream(picture, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Rename(rig, NewName);
        }

        rig.Settings.CutProfiles.Should().Equal(Profile(NewName, 32, 20, PathInStore(NewName)));
        File.Exists(picture).Should().BeTrue("an orphan");
        File.Exists(PathInStore(NewName)).Should().BeTrue();
        rig.Vm.Operation.Error.Should().BeNull();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData("abcdefghijabcdefghijabcdefghijabcdefghijabcdefghijabcdefghij")]
    [InlineData("S1: \"intro\" <v2>?")]
    public void ALongName_AndANameNoFileCanCarry_AreAccepted_WithThePictureUnderTheSafeStem(string name)
    {
        var rig = Build(Profile(Series, 32, 20, StoredPicture(Series)));
        Begin(rig, Series);

        Rename(rig, name);

        rig.Settings.CutProfiles.Should().Equal(Profile(name, 32, 20, PathInStore(name)));
        File.Exists(PathInStore(name)).Should().BeTrue();
        StoreFiles().Should().Equal(PathInStore(name));
    }

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARootWrittenWithATrailingSeparatorOrInAnotherCase_IsStillTheRoot(bool trailing)
    {
        var picture = StoredPicture(Series);
        var rig = Build(Profile(Series, 32, 20, picture));
        var root = trailing ? StoreRoot + Path.DirectorySeparatorChar : StoreRoot.ToUpperInvariant();
        var vm = new BulkCutViewModel(
            rig.Probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), rig.Settings, new FakeBulkTrimEngine(),
            thumbnailStore: new ProfileThumbnailStore(root), thumbnailDelay: NeverSettles,
            selectionOpenDelay: (_, _) => Task.CompletedTask);
        var other = rig with { Vm = vm };
        Begin(other, Series);

        Rename(other, NewName);

        File.Exists(picture).Should().BeFalse("carried");
        File.Exists(PathInStore(NewName)).Should().BeTrue();
        rig.Settings.CutProfiles.Single().ThumbnailPath.Should().NotBe(picture);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ARename_WithTheRealProfileBar_ThenAMove_StaysOnTheRenamedProfile()
    {
        StaViewHarness.OnSta(() =>
        {
            var rig = Build(Profile(Series, 32, 20));
            var view = new BulkCutView { DataContext = rig.Vm };
            StaViewHarness.LayOut(view, 1280, 800);
            var bar = StaViewHarness.Find<ListBox>(view, "ProfileBar")!;
            bar.SelectedItem = rig.Vm.Profiles.Single();
            rig.Vm.EditProfileCommand.Execute(null);

            Rename(rig, NewName);
            StaViewHarness.LayOut(view, 1280, 800);

            rig.Vm.SelectedProfile!.Name.Should().Be(NewName);
            bar.SelectedItem.Should().NotBeNull();
            bar.SelectedItem.Should().BeSameAs(rig.Vm.SelectedProfile);

            rig.Vm.NudgeIntroCommand.Execute("5");
            StaViewHarness.LayOut(view, 1280, 800);

            rig.Settings.CutProfiles.Should().Equal(Profile(NewName, 37, 20));
            rig.Vm.IsEditingProfile.Should().BeTrue();
            rig.Vm.SelectedProfile!.Name.Should().Be(NewName);
            bar.SelectedItem.Should().NotBeNull();
            bar.SelectedItem.Should().BeSameAs(rig.Vm.SelectedProfile);
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheEditPopup_HasTheNameRow_ARenameButton_AndARefusalLineThatShowsOnlyWithAReason()
    {
        StaViewHarness.OnSta(() =>
        {
            var rig = Build(Profile(Series, 32, 20), Profile(Other, 5, null));
            var view = new BulkCutView { DataContext = rig.Vm };
            StaViewHarness.LayOut(view, 1280, 800);
            var popup = StaViewHarness.Find<System.Windows.Controls.Primitives.Popup>(view, "EditProfilePopup")!;
            var child = (System.Windows.FrameworkElement)popup.Child;
            Begin(rig, Series);
            void LayOutPopup()
            {
                StaViewHarness.LayOut(view, 1280, 800);
                child.Measure(new System.Windows.Size(1280, 800));
                child.Arrange(new System.Windows.Rect(0, 0, 1280, 800));
                child.UpdateLayout();
            }

            LayOutPopup();
            var box = StaViewHarness.Descendants<TextBox>(child).Single();
            box.MaxLength.Should().Be(60, "the Save popup's cap");
            box.Text.Should().Be(Series);
            var binding = System.Windows.Data.BindingOperations.GetBinding(box, TextBox.TextProperty)!;
            binding.Path.Path.Should().Be(nameof(BulkCutViewModel.EditedProfileName));
            binding.Mode.Should().Be(System.Windows.Data.BindingMode.TwoWay);
            binding.UpdateSourceTrigger.Should().Be(System.Windows.Data.UpdateSourceTrigger.PropertyChanged);

            var rename = StaViewHarness.Descendants<Button>(child).Single(b => b.Command == rig.Vm.RenameProfileCommand);
            rename.Content.Should().Be("Rename");

            var refusal = StaViewHarness.Find<TextBlock>(child, "EditProfileRenameRefusal")!;
            refusal.Visibility.Should().Be(System.Windows.Visibility.Collapsed, "no reason, no line");

            box.Text = Other;
            LayOutPopup();
            refusal.Visibility.Should().Be(System.Windows.Visibility.Visible);
            refusal.Text.Should().Be("Another profile is already called \"Other\".");
            rename.IsEnabled.Should().BeFalse();
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void EnterInTheNameBox_Renames_AndOtherKeysAreLeftAlone()
    {
        StaViewHarness.OnSta(() =>
        {
            var rig = Build(Profile(Series, 32, 20));
            var view = new BulkCutView { DataContext = rig.Vm };
            StaViewHarness.LayOut(view, 1280, 800);
            Begin(rig, Series);
            var popup = StaViewHarness.Find<System.Windows.Controls.Primitives.Popup>(view, "EditProfilePopup")!;
            using var source = new HwndSource(new HwndSourceParameters("t314-enter") { Width = 1, Height = 1 });
            KeyEventArgs Key(Key key) => new(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.KeyDownEvent };

            var enterOnSameName = Key(System.Windows.Input.Key.Enter);
            CallHandler(view, "OnEditProfileNameKeyDown", popup.Child, enterOnSameName);
            rig.Settings.ProfileWrites.Should().Be(1, "nothing to rename");

            rig.Vm.EditedProfileName = NewName;
            var escape = Key(System.Windows.Input.Key.Escape);
            CallHandler(view, "OnEditProfileNameKeyDown", popup.Child, escape);
            escape.Handled.Should().BeFalse("Escape goes on to the panel, which ends the edit");

            var enter = Key(System.Windows.Input.Key.Enter);
            CallHandler(view, "OnEditProfileNameKeyDown", popup.Child, enter);
            enter.Handled.Should().BeTrue();
            rig.Settings.CutProfiles.Single().Name.Should().Be(NewName);
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheEditButtonsTooltip_SaysItRenamesToo()
    {
        StaViewHarness.OnSta(() =>
        {
            var rig = Build(Profile(Series, 32, 20));
            var view = new BulkCutView { DataContext = rig.Vm };
            Select(rig, Series);
            StaViewHarness.LayOut(view, 1280, 800);

            var edit = StaViewHarness.Find<Button>(view, "EditProfileButton")!;

            edit.ToolTip.Should().Be("Rename this profile, or move its intro and outro by a few seconds");
        });
    }

    // ---- T-333: the earlier cuts of a profile (SPEC-007, SPEC-011) -------------------------------------

    private static readonly DateTimeOffset Stamp = new(2026, 12, 23, 10, 40, 0, TimeSpan.Zero);

    private static double[] Stored(Rig rig, string name = Series) =>
        rig.Settings.ProfileHistory(name).Select(v => v.IntroFromStart.TotalSeconds).ToArray();

    private static double[] Listed(Rig rig) =>
        rig.Vm.EditedProfileVersions.Select(v => v.IntroFromStart.TotalSeconds).ToArray();

    private static void Done(Rig rig) => rig.Vm.EndProfileEditCommand.Execute(null);

    private static void Intro(Rig rig, params string[] amounts)
    {
        foreach (var amount in amounts)
        {
            rig.Vm.NudgeIntroCommand.Execute(amount);
        }
    }

    private static void Outro(Rig rig, params string[] amounts)
    {
        foreach (var amount in amounts)
        {
            rig.Vm.NudgeOutroCommand.Execute(amount);
        }
    }

    private static CutProfileVersion ListedAt(Rig rig, double intro) =>
        rig.Vm.EditedProfileVersions.Single(v => v.IntroFromStart == Sec(intro));

    private static void Restore(Rig rig, double intro)
    {
        var version = ListedAt(rig, intro);
        rig.Vm.RestoreProfileVersionCommand.CanExecute(version).Should().BeTrue();
        rig.Vm.RestoreProfileVersionCommand.Execute(version);
    }

    /// <summary>A profile whose history holds <paramref name="versions"/> (newest first) over the cut <paramref name="intro"/>.</summary>
    private Rig BuildWithHistory(double intro, params double[] versions)
    {
        var settings = new FakeSettings();
        foreach (var older in versions.AsEnumerable().Reverse())
        {
            settings.SaveProfile(Profile(Series, older, null));
        }

        settings.SaveProfile(Profile(Series, intro, null));
        var rig = Build(settings);
        Stored(rig).Should().Equal(versions, "precondition: the history was built newest first");
        return rig;
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void WithNoEarlierCut_TheToggleSaysWhy_AndNothingIsListed()
    {
        var rig = Build(Profile(Series, 32, 90));
        Begin(rig, Series);

        rig.Vm.EditedProfileVersions.Should().BeEmpty();
        rig.Vm.ProfileHistoryLabel.Should().Be("History");
        rig.Vm.HasProfileVersions.Should().BeFalse();
        rig.Vm.ProfileHistoryUnavailableReason.Should()
            .Be("No earlier cuts yet. One is kept here when you change the intro or the outro.");
        rig.Vm.IsProfileHistoryShown.Should().BeFalse();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ARunOfMoves_KeepsOneVersion_TheCutItStartedFrom_AndTheLabelCountsIt()
    {
        var rig = Build(Profile(Series, 32, 90));
        Begin(rig, Series);
        var raised = Watch(rig.Vm);

        Intro(rig, "5", "5", "1");

        Persisted(rig).Should().Be(Profile(Series, 43, 90));
        Stored(rig).Should().Equal(32);
        rig.Settings.ProfileHistory(Series).Single().ReplacedAt.Should().Be(Stamp);
        Listed(rig).Should().Equal(32);
        rig.Vm.ProfileHistoryLabel.Should().Be("History (1)");
        rig.Vm.HasProfileVersions.Should().BeTrue();
        rig.Vm.ProfileHistoryUnavailableReason.Should().BeNull();
        raised.Should().Contain(new[]
        {
            nameof(BulkCutViewModel.EditedProfileVersions), nameof(BulkCutViewModel.ProfileHistoryLabel),
            nameof(BulkCutViewModel.HasProfileVersions), nameof(BulkCutViewModel.ProfileHistoryUnavailableReason),
        });
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ANewEdit_StartsANewRun_SoTheNextMoveKeepsTheCutItFinds()
    {
        var rig = Build(Profile(Series, 32, 90));
        Begin(rig, Series);
        Intro(rig, "5");
        Done(rig);

        Begin(rig, Series);
        Intro(rig, "5");

        Persisted(rig).IntroFromStart.Should().Be(Sec(42));
        Stored(rig).Should().Equal(37, 32);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void MovesOfTheOutro_AndOfBothRows_AreTheSameRun()
    {
        var outro = Build(Profile(Series, 32, 90));
        Begin(outro, Series);
        Outro(outro, "5", "1");

        Persisted(outro).Should().Be(Profile(Series, 32, 96));
        outro.Vm.EditedProfileVersions.Single().OutroFromEnd.Should().Be(Sec(90));
        Restore(outro, 32);
        Persisted(outro).Should().Be(Profile(Series, 32, 90));
        outro.Settings.ProfileHistory(Series).Select(v => v.OutroFromEnd).Should().Equal(Sec(96), Sec(90));

        var both = Build(Profile(Series, 32, 90));
        Begin(both, Series);
        Intro(both, "5");
        Outro(both, "5");

        both.Settings.ProfileHistory(Series).Should().ContainSingle().Which.OutroFromEnd.Should().Be(Sec(90));
        Stored(both).Should().Equal(32);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AMoveBackToTheStart_ListsNothing_AndTheRunGoesOn()
    {
        var rig = Build(Profile(Series, 32, null));
        Begin(rig, Series);

        Intro(rig, "5", "-5");

        Stored(rig).Should().Equal(32);
        Listed(rig).Should().BeEmpty("the cut the profile has now is not listed");
        rig.Vm.HasProfileVersions.Should().BeFalse();

        Intro(rig, "1");

        Persisted(rig).IntroFromStart.Should().Be(Sec(33));
        Stored(rig).Should().Equal(32);
        Listed(rig).Should().Equal(32);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Revert_EndsTheRun_SoTheNextMoveKeepsTheCutAgain_WithItsNewDate()
    {
        var rig = Build(Profile(Series, 32, null));
        var now = Stamp;
        rig.Settings.Now = () => now;
        Begin(rig, Series);
        Intro(rig, "5");
        rig.Vm.RevertProfileEditCommand.Execute(null);

        Stored(rig).Should().Equal(32);
        Listed(rig).Should().BeEmpty();

        now = Stamp.AddHours(1);
        Intro(rig, "1");

        Stored(rig).Should().Equal(32);
        rig.Settings.ProfileHistory(Series).Single().ReplacedAt.Should().Be(Stamp.AddHours(1));
    }

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData(false, 51, new double[] { 50, 37, 32 }, new double[] { 50, 37, 32 })]
    [InlineData(true, 32, new double[] { 50, 37, 32 }, new double[] { 50, 37 })]
    public async Task ASaveOverTheNameWithThePopupOpen_EndsTheRun_SoItsCutIsKeptByTheNextMove(
        bool revert, double expectedIntro, double[] stored, double[] listed)
    {
        var rig = Build(Profile(Series, 32, null));
        var row = await AddRowAsync(rig, Path.Combine(_dir, "row.mp4"));
        Begin(rig, Series);
        Intro(rig, "5");

        row.IntroEnd.Requested = Sec(50);
        rig.Vm.SaveProfile(Series); // "Save current as…" over the name, the popup still open
        rig.Vm.IsEditingProfile.Should().BeTrue("precondition: the save keeps the edit (I119)");

        if (revert)
        {
            rig.Vm.RevertProfileEditCommand.Execute(null);
        }
        else
        {
            Intro(rig, "1");
        }

        Persisted(rig).IntroFromStart.Should().Be(Sec(expectedIntro));
        Stored(rig).Should().Equal(stored);
        Listed(rig).Should().Equal(listed);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Restore_PutsTheCutBack_KeepsNamePlaceAndPicture_AndTheReplacedCutIsFirst()
    {
        var rig = Build(Profile(Other, 1, null), Profile(Series, 32, 90, @"C:\pics\series.png"));
        Begin(rig, Series);
        Intro(rig, "5", "5", "1");

        Restore(rig, 32);

        Persisted(rig).Should().Be(Profile(Series, 32, 90, @"C:\pics\series.png"));
        rig.Settings.CutProfiles.Select(p => p.Name).Should().Equal(Other, Series);
        rig.Vm.IsEditingProfile.Should().BeTrue();
        rig.Vm.EditedProfile.Should().Be(Persisted(rig));
        rig.Vm.SelectedProfile!.Name.Should().Be(Series);
        Stored(rig).Should().Equal(43, 32);
        Listed(rig).Should().Equal(43);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void Restore_OfACutWithNoOutro_RemovesTheOutroTheProfileHasNow()
    {
        var rig = Build(Profile(Series, 32, null));
        Begin(rig, Series);
        Outro(rig, "5");

        Restore(rig, 32);

        Persisted(rig).Should().Be(Profile(Series, 32, null));
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AMoveAfterARestore_IsANewRun()
    {
        var rig = BuildWithHistory(32, 20);
        Begin(rig, Series);

        Restore(rig, 20);
        Intro(rig, "1");

        Persisted(rig).IntroFromStart.Should().Be(Sec(21));
        Stored(rig).Should().Equal(20, 32);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void RestoringAndRestoringBack_KeepsEachCutOnce()
    {
        var rig = BuildWithHistory(32, 20);
        Begin(rig, Series);

        Restore(rig, 20);
        Restore(rig, 32);

        Persisted(rig).IntroFromStart.Should().Be(Sec(32));
        Stored(rig).Should().Equal(20, 32);
        Listed(rig).Should().Equal(20);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ARestoreAfterAMove_ListsBothOlderCuts_NewestFirst()
    {
        var rig = BuildWithHistory(32, 20);
        Begin(rig, Series);
        Intro(rig, "5");

        Restore(rig, 20);

        Persisted(rig).IntroFromStart.Should().Be(Sec(20));
        Stored(rig).Should().Equal(37, 32, 20);
        Listed(rig).Should().Equal(37, 32);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AMoveThroughAnOldCut_DoesNotLoseIt()
    {
        var rig = BuildWithHistory(32, 33);
        Begin(rig, Series);

        Intro(rig, "1", "1");

        Persisted(rig).IntroFromStart.Should().Be(Sec(34));
        Stored(rig).Should().Equal(32, 33);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ARenameDoesNotEndTheRun_AndTheHistoryFollowsIt()
    {
        var rig = Build(Profile(Series, 32, null));
        Begin(rig, Series);
        Intro(rig, "5");

        Rename(rig, NewName);
        Intro(rig, "1");

        Stored(rig, NewName).Should().Equal(32);
        rig.Settings.ProfileHistory(Series).Should().BeEmpty();
        Listed(rig).Should().Equal(32);
    }

    /// <summary>A nudge that changes nothing is not the run's own move: it must not make the next one look like one.</summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AMoveThatChangesNothing_DoesNotStartTheRun_SoTheNextOneKeepsTheCut()
    {
        var rig = Build(new CutProfile(Series, TimeSpan.MaxValue, null));
        Begin(rig, Series);

        Intro(rig, "1"); // held at the top of the range (I121)
        rig.Settings.ProfileHistory(Series).Should().BeEmpty("nothing changed, nothing is kept");
        Intro(rig, "-1");

        rig.Settings.ProfileHistory(Series).Should().ContainSingle()
            .Which.IntroFromStart.Should().Be(TimeSpan.MaxValue);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AtTheCap_AMoveThereAndBack_DropsTheOldest_AndListsNineteen()
    {
        var versions = Enumerable.Range(1, 20).Select(i => (double)i).ToArray();
        var rig = BuildWithHistory(100, versions);
        Begin(rig, Series);

        Intro(rig, "5", "-5");

        Stored(rig).Should().Equal(new[] { 100d }.Concat(versions.Take(19)));
        Listed(rig).Should().HaveCount(19);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void RestoreRefusals_NotEditing_OrNotOneOfTheListedVersions_AreDisabled_AndWriteNothing()
    {
        var rig = BuildWithHistory(32, 20);
        var listed = rig.Settings.ProfileHistory(Series).Single();
        var writes = rig.Settings.ProfileWrites;

        rig.Vm.RestoreProfileVersionCommand.CanExecute(listed).Should().BeFalse("not editing");
        rig.Vm.RestoreProfileVersionCommand.Execute(listed);
        rig.Settings.ProfileWrites.Should().Be(writes);

        Begin(rig, Series);
        object?[] refused =
        {
            null,
            "20",
            new CutProfileVersion(Sec(99), null, Stamp),                       // a version this profile does not have
            new CutProfileVersion(Sec(20), Sec(1), Stamp),                     // another cut with the same intro
            new CutProfileVersion(Sec(32), null, Stamp),                       // the cut the profile has now
        };
        foreach (var parameter in refused)
        {
            rig.Vm.RestoreProfileVersionCommand.CanExecute(parameter).Should().BeFalse($"{parameter ?? "null"} is not a listed version");
            rig.Vm.RestoreProfileVersionCommand.Execute(parameter);
        }

        rig.Settings.ProfileWrites.Should().Be(writes, "a refused restore writes nothing");
        rig.Vm.RestoreProfileVersionCommand.CanExecute(listed).Should().BeTrue("precondition: the listed one can");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void TheRestoreCommand_AsksAgain_WhenTheEditChanges()
    {
        var rig = BuildWithHistory(32, 20);
        var asked = 0;
        rig.Vm.RestoreProfileVersionCommand.CanExecuteChanged += (_, _) => asked++;

        Begin(rig, Series);
        asked.Should().BeGreaterThan(0);

        var after = asked;
        Intro(rig, "1");
        asked.Should().BeGreaterThan(after);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void ANewEdit_OpensWithTheHistoryClosed_WhateverItWas()
    {
        var rig = BuildWithHistory(32, 20);
        Begin(rig, Series);
        rig.Vm.ShowProfileHistory.Should().BeFalse();
        rig.Vm.ShowProfileHistory = true;
        rig.Vm.IsProfileHistoryShown.Should().BeTrue();
        Done(rig);

        Begin(rig, Series);

        rig.Vm.ShowProfileHistory.Should().BeFalse();
        rig.Vm.IsProfileHistoryShown.Should().BeFalse();
    }

    /// <summary>A picture landing while the list is open must not rebuild its rows and take the focus from one.</summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void APictureChange_KeepsTheSameList_AndRaisesNothingForIt()
    {
        var settings = new FakeSettings();
        settings.SaveProfile(Profile(Series, 20, null));
        settings.SaveProfile(Profile(Series, 32, null, Path.Combine(_dir, "a.png")));
        var rig = Build(settings);
        Begin(rig, Series);
        var held = rig.Vm.EditedProfileVersions;
        var raised = Watch(rig.Vm);

        rig.Vm.ClearThumbnail(rig.Vm.Profiles.Single()); // a picture change re-projects the bar

        Persisted(rig).ThumbnailPath.Should().BeNull("precondition: the picture changed");
        rig.Vm.EditedProfileVersions.Should().BeSameAs(held);
        raised.Should().NotContain(nameof(BulkCutViewModel.EditedProfileVersions));
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AfterARestart_TheEarlierCutIsThere_AndRestorePutsItBackAtOnce()
    {
        var file = Path.Combine(_dir, "restart-settings.json");
        var first = new AppSettings(file, now: () => Stamp);
        first.SaveProfile(Profile(Series, 32, 90));
        var editing = RealRig(first);
        Begin(editing.Vm, Series);
        editing.Vm.NudgeIntroCommand.Execute("5");
        editing.Vm.EndProfileEditCommand.Execute(null); // Done, and the app closes

        var second = new AppSettings(file, now: () => Stamp.AddDays(1));
        var reopened = RealRig(second);
        Begin(reopened.Vm, Series);

        reopened.Vm.ProfileHistoryLabel.Should().Be("History (1)");
        var version = reopened.Vm.EditedProfileVersions.Single();
        version.IntroFromStart.Should().Be(Sec(32));
        version.OutroFromEnd.Should().Be(Sec(90));
        version.ReplacedAt.Should().Be(Stamp);

        reopened.Vm.RestoreProfileVersionCommand.Execute(version);

        new AppSettings(file).CutProfiles.Single().Should().Be(Profile(Series, 32, 90), "saved at once");
    }

    // ---- T-333: the popup's history rows -----------------------------------------------------------------

    private static void LayOutEditPopup(BulkCutView view, System.Windows.FrameworkElement child)
    {
        StaViewHarness.LayOut(view, 1280, 800);
        child.Measure(new System.Windows.Size(1280, 800));
        child.Arrange(new System.Windows.Rect(0, 0, 1280, 800));
        child.UpdateLayout();
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheHistoryToggle_IsShownDisabledWithItsReason_WhenThereIsNoEarlierCut()
    {
        StaViewHarness.OnSta(() =>
        {
            var rig = Build(Profile(Series, 32, 20));
            var view = new BulkCutView { DataContext = rig.Vm };
            StaViewHarness.LayOut(view, 1280, 800);
            var popup = StaViewHarness.Find<System.Windows.Controls.Primitives.Popup>(view, "EditProfilePopup")!;
            var child = (System.Windows.FrameworkElement)popup.Child;
            Begin(rig, Series);
            LayOutEditPopup(view, child);

            var toggle = StaViewHarness.Find<System.Windows.Controls.Primitives.ToggleButton>(child, "EditProfileHistoryToggle")!;
            toggle.Visibility.Should().Be(System.Windows.Visibility.Visible, "shown, never hidden (SPEC-011 I110)");
            toggle.IsEnabled.Should().BeFalse();
            toggle.Content.Should().Be("History");
            toggle.ToolTip.Should().Be("No earlier cuts yet. One is kept here when you change the intro or the outro.");
            System.Windows.Controls.ToolTipService.GetShowOnDisabled(toggle).Should().BeTrue();

            var scroller = StaViewHarness.Find<ScrollViewer>(child, "EditProfileHistoryScroller")!;
            scroller.Visibility.Should().Be(System.Windows.Visibility.Collapsed);
            // A collapsed ScrollViewer applies no template, so the list is its content, not yet in the visual tree.
            ((ItemsControl)scroller.Content).Name.Should().Be("EditProfileHistoryList");
        });
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheHistoryList_ShowsOneRowPerVersion_WithItsRestoreAsItsParameter()
    {
        StaViewHarness.OnSta(() =>
        {
            var rig = BuildWithHistory(32, 20, 5);
            var view = new BulkCutView { DataContext = rig.Vm };
            StaViewHarness.LayOut(view, 1280, 800);
            var popup = StaViewHarness.Find<System.Windows.Controls.Primitives.Popup>(view, "EditProfilePopup")!;
            var child = (System.Windows.FrameworkElement)popup.Child;
            Begin(rig, Series);
            LayOutEditPopup(view, child);
            var toggle = StaViewHarness.Find<System.Windows.Controls.Primitives.ToggleButton>(child, "EditProfileHistoryToggle")!;
            toggle.IsEnabled.Should().BeTrue();
            toggle.Content.Should().Be("History (2)");

            toggle.IsChecked = true;
            LayOutEditPopup(view, child);

            rig.Vm.ShowProfileHistory.Should().BeTrue("the toggle is two-way");
            var scroller = StaViewHarness.Find<ScrollViewer>(child, "EditProfileHistoryScroller")!;
            scroller.Visibility.Should().Be(System.Windows.Visibility.Visible);
            scroller.MaxHeight.Should().Be(140);

            var rows = StaViewHarness.Descendants<Button>(scroller).Where(b => (string)b.Content == "Restore").ToList();
            rows.Should().HaveCount(2);
            rows.Select(b => b.CommandParameter).Should().Equal(rig.Vm.EditedProfileVersions.Cast<object>());
            rows.Should().OnlyContain(b => b.Command == rig.Vm.RestoreProfileVersionCommand && b.IsEnabled);
            rows.Should().OnlyContain(b => (string)b.ToolTip == "Put these cuts back. The cuts it has now are added to this list.");
            var until = ProfileVersionReadout.Until(rig.Vm.EditedProfileVersions[0].ReplacedAt, TimeZoneInfo.Local);
            System.Windows.Automation.AutomationProperties.GetName(rows[0]).Should().Be($"Restore the cuts used until {until["until ".Length..]}");

            var texts = StaViewHarness.Descendants<TextBlock>(scroller).Select(t => t.Text).ToList();
            texts.Should().Contain("Intro 00:20.0 · Outro none");
            texts.Should().Contain("Intro 00:05.0 · Outro none");
            texts.Should().Contain(until);

            rows[1].RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            rows[1].Command.Execute(rows[1].CommandParameter);
            Persisted(rig).IntroFromStart.Should().Be(Sec(5));
        });
    }

    /// <summary>The disabled toggle's reason is longer than the app's tooltip is wide: it must wrap, not be cut off.</summary>
    [Trait("serves-spec", "SPEC-015")]
    [Fact]
    public void ALongTooltip_Wraps_InsteadOfBeingCutOff()
    {
        StaViewHarness.OnSta(() =>
        {
            var tip = new ToolTip { Content = "No earlier cuts yet. One is kept here when you change the intro or the outro." };
            tip.Measure(new System.Windows.Size(1280, 800));
            tip.Arrange(new System.Windows.Rect(tip.DesiredSize));
            tip.UpdateLayout();

            var text = StaViewHarness.Descendants<TextBlock>(tip).Single();
            tip.DesiredSize.Width.Should().BeLessThanOrEqualTo(360, "precondition: the app's tooltip style applies");
            text.TextWrapping.Should().Be(System.Windows.TextWrapping.Wrap);
            text.ActualHeight.Should().BeGreaterThan(2 * text.FontSize, "the sentence takes a second line");
        });
    }

    /// <summary>The four set-at-playhead tooltips bring their own TextBlock, which the app's wrap style never reaches.</summary>
    [Trait("serves-spec", "SPEC-015")]
    [Fact]
    public void TheSetAtPlayheadTooltips_Wrap_Too()
    {
        StaViewHarness.OnSta(() =>
        {
            var view = new BulkCutView { DataContext = Build().Vm };
            StaViewHarness.LayOut(view, 1280, 800);

            var long_ = new[] { "SetIntroThisButton", "SetIntroAllButton", "SetOutroThisButton", "SetOutroAllButton" }
                .Select(name => (TextBlock)StaViewHarness.Find<Button>(view, name)!.ToolTip);

            long_.Should().OnlyContain(text => text.TextWrapping == System.Windows.TextWrapping.Wrap);
        });
    }

    /// <summary>The list is rebuilt under the pointer by a Restore, so a double-click's second press must not reach it.</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void TheSecondPressOfADoubleClick_OnTheHistoryList_IsSwallowed(int clicks, bool swallowed)
    {
        StaViewHarness.OnSta(() =>
        {
            var rig = BuildWithHistory(32, 20);
            var view = new BulkCutView { DataContext = rig.Vm };
            StaViewHarness.LayOut(view, 1280, 800);
            var popup = StaViewHarness.Find<System.Windows.Controls.Primitives.Popup>(view, "EditProfilePopup")!;
            var child = (System.Windows.FrameworkElement)popup.Child;
            Begin(rig, Series);
            rig.Vm.ShowProfileHistory = true;
            LayOutEditPopup(view, child);
            var scroller = StaViewHarness.Find<ScrollViewer>(child, "EditProfileHistoryScroller")!;
            var restore = StaViewHarness.Descendants<Button>(scroller).Single(b => (string)b.Content == "Restore");

            var press = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Mouse.PreviewMouseDownEvent };
            typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!
                .GetSetMethod(nonPublic: true)!.Invoke(press, new object[] { clicks });
            restore.RaiseEvent(press);

            press.Handled.Should().Be(swallowed);
        });
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AtTheCap_SwitchingBetweenTwoCuts_DropsNothingMore()
    {
        var versions = Enumerable.Range(1, 20).Select(i => (double)i).ToArray();
        var rig = BuildWithHistory(100, versions);
        Begin(rig, Series);

        Restore(rig, 20);
        Stored(rig).Should().Equal(new[] { 100d }.Concat(versions.Take(19)));

        Restore(rig, 100);
        var twenty = new[] { 20d, 100 }.Concat(versions.Take(18)).ToArray();
        Stored(rig).Should().Equal(twenty);
        Persisted(rig).IntroFromStart.Should().Be(Sec(100));

        for (var i = 0; i < 25; i++)
        {
            Restore(rig, i % 2 == 0 ? 20 : 100);
        }

        Stored(rig).Should().BeEquivalentTo(twenty, "the same twenty cuts, whichever two lead");
    }

    /// <summary>An outro of 0 trims nothing, so it reads and cuts as no outro does: its Restore would do nothing.</summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AVersionWithNoOutro_IsNotListed_WhenTheProfileHasAnOutroOfZero()
    {
        var rig = Build(Profile(Series, 32, null));
        rig.Settings.SaveProfile(Profile(Series, 32, 0));
        rig.Vm.Profiles[0] = rig.Settings.CutProfiles[0];

        Begin(rig, Series);

        rig.Settings.ProfileHistory(Series).Should().ContainSingle("precondition: the history holds the no-outro cut");
        rig.Vm.EditedProfileVersions.Should().BeEmpty();
    }

    private (BulkCutViewModel Vm, AppSettings Settings) RealRig(AppSettings settings) =>
        (new BulkCutViewModel(
            new BulkFakeProbe(), new ThrowingFakeSplitEngine(), new FakeThumbnailService(), settings, new FakeBulkTrimEngine(),
            thumbnailStore: new ProfileThumbnailStore(Path.Combine(_dir, "store")),
            thumbnailDelay: NeverSettles,
            selectionOpenDelay: (_, _) => Task.CompletedTask), settings);

    private static void Begin(BulkCutViewModel vm, string name)
    {
        vm.SelectedProfile = vm.Profiles.Single(p => p.Name == name);
        vm.EditProfileCommand.Execute(null);
        vm.IsEditingProfile.Should().BeTrue("precondition: the edit began");
    }

    // ---- T-333: the two texts of a row -------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(32, 90.0, "Intro 00:32.0 · Outro 01:30.0")]
    [InlineData(0, null, "Intro none · Outro none")]
    [InlineData(5.5, 0.0, "Intro 00:05.5 · Outro none")]
    public void ProfileVersionReadout_Cuts_WordsAnEndAsTheHoverCardDoes(double intro, double? outro, string expected)
    {
        var version = new CutProfileVersion(Sec(intro), outro is { } o ? Sec(o) : null, Stamp);

        ProfileVersionReadout.Cuts(version).Should().Be(expected);
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void ProfileVersionReadout_Until_IsTheLocalDate_InTheInvariantFormat()
    {
        var plusSeven = TimeZoneInfo.CreateCustomTimeZone("t333-plus7", TimeSpan.FromHours(7), "+7", "+7");
        var lateUtc = new DateTimeOffset(2026, 12, 23, 23, 30, 0, TimeSpan.Zero);
        var before = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("th-TH");
        try
        {
            ProfileVersionReadout.Until(lateUtc, plusSeven).Should().Be("until 2026-12-24 06:30", "the local day, not the UTC one, and no Buddhist year");
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = before;
        }
    }

    private static TimeSpan Sec(double seconds) => TimeSpan.FromSeconds(seconds);

    private static CutProfile Profile(string name, double intro, double? outro, string? thumbnail = null) =>
        new(name, Sec(intro), outro is { } o ? Sec(o) : null, thumbnail);

    private static Task NeverSettles(TimeSpan _, CancellationToken ct) => ParkedForever.Task.WaitAsync(ct);

    private Rig Build(params CutProfile[] profiles)
    {
        var settings = new FakeSettings();
        foreach (var profile in profiles)
        {
            settings.SaveProfile(profile);
        }

        return Build(settings);
    }

    private Rig Build(FakeSettings settings)
    {
        var probe = new BulkFakeProbe();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), settings, new FakeBulkTrimEngine(),
            thumbnailStore: new ProfileThumbnailStore(Path.Combine(_dir, "store")),
            thumbnailDelay: NeverSettles,
            selectionOpenDelay: (_, _) => Task.CompletedTask);
        return new Rig(vm, settings, probe);
    }

    private static async Task<BulkItemViewModel> AddRowAsync(Rig rig, string path)
    {
        rig.Probe.SetUniform(path, Sec(100), 2);
        await rig.Vm.AddFilesAsync(new[] { path });
        var row = rig.Vm.Items.Single(i => i.Path == path);
        row.IntroEnd.Requested = Sec(30);
        return row;
    }

    private string Png(string name, int width, int height)
    {
        var path = Path.Combine(_dir, name);
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (byte)(i % 251);
        }

        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(
            width, height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, stride);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
        return path;
    }

    private static void Select(Rig rig, string name) =>
        rig.Vm.SelectedProfile = rig.Vm.Profiles.Single(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    private static void Begin(Rig rig, string name)
    {
        Select(rig, name);
        rig.Vm.EditProfileCommand.Execute(null);
        rig.Vm.IsEditingProfile.Should().BeTrue("precondition: the edit began");
    }

    private static CutProfile Persisted(Rig rig, string name = Series) =>
        rig.Settings.CutProfiles.Single(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    private static List<string> Watch(BulkCutViewModel vm)
    {
        var raised = new List<string>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName ?? string.Empty);
        return raised;
    }
}
