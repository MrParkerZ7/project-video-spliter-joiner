using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using FluentAssertions;
using VideoSplitJoiner.App.Settings;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.App.Views;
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

    private static TimeSpan Sec(double seconds) => TimeSpan.FromSeconds(seconds);

    private static CutProfile Profile(string name, double intro, double? outro, string? thumbnail = null) =>
        new(name, Sec(intro), outro is { } o ? Sec(o) : null, thumbnail);

    private static Task NeverSettles(TimeSpan _, CancellationToken ct) => ParkedForever.Task.WaitAsync(ct);

    private Rig Build(params CutProfile[] profiles)
    {
        var probe = new BulkFakeProbe();
        var settings = new FakeSettings();
        foreach (var profile in profiles)
        {
            settings.SaveProfile(profile);
        }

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
