using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.Io;
using VideoSplitJoiner.App.Settings;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.App.Views;
using VideoSplitJoiner.Core.Profiles;
using Xunit;

namespace VideoSplitJoiner.App.Tests.Scenario;

/// <summary>
/// G-060 / T-259 — the cut-profile rules (SPEC-007) that nothing proved at the scenario layer, through the real
/// <see cref="CutProfileApplier"/> over real <see cref="BulkItemViewModel"/> rows, a real <see cref="AppSettings"/> over
/// a real temp file, real <see cref="ProfileThumbnailStore"/> roots, <see cref="ProfileBackup"/> and the real
/// <see cref="BulkCutViewModel"/> profile gestures. Only the media probe, the frame grab and the engines are faked,
/// with the doubles the existing tests already use (<see cref="BulkFakeProbe"/>, <see cref="FakeThumbnailService"/>,
/// <see cref="FakeBulkTrimEngine"/>, <see cref="ThrowingFakeSplitEngine"/>).
///
/// <para>One test per case line of the ticket; each carries <c>[Trait("case", id)]</c> and
/// <c>[Trait("serves-spec", "SPEC-007")]</c>, and its method name starts with the case id (<c>-</c> as <c>_</c>).
/// Nothing reads a clock: a write is detected by deleting the settings file and checking it is not recreated, never by
/// a timestamp or a sleep. The one property case draws from <c>new Random(20261110)</c>.</para>
///
/// <para>Every <see cref="AppSettings"/> and every <see cref="ProfileThumbnailStore"/> gets an explicit path under one
/// fresh <c>vsj-sc-profiles-&lt;guid&gt;</c> folder, deleted in <see cref="Dispose"/>: the user's settings file and
/// picture folder are never touched. A store root that can never be created is an existing FILE at the root path.</para>
/// </summary>
public sealed class CutProfilesScenarioTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-sc-profiles-" + Guid.NewGuid().ToString("N"));
    private readonly BulkFakeProbe _probe = new();
    private readonly SemaphoreSlim _gate = new(3, 3);

    // Park the per-row thumbnail grab in its debounce window forever, so a background row grab can never reach the
    // fake thumbnail service (the profile cases are about the PROFILE picture and the cut times, never a row's frame).
    private static readonly TaskCompletionSource ParkedForever = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public CutProfilesScenarioTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    // ---- helpers ----------------------------------------------------------------------------------

    private static TimeSpan Sec(double seconds) => TimeSpan.FromSeconds(seconds);

    private static Task NeverSettles(TimeSpan delay, CancellationToken ct) => ParkedForever.Task.WaitAsync(ct);

    private string SettingsFile(string name = "settings.json") => Path.Combine(_dir, name);

    private string Source(string name, byte[] bytes)
    {
        var folder = Path.Combine(_dir, "src");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    /// <summary>Waits (bounded) for any picture re-take the gesture started, so no background work outlives or races the assertions.</summary>
    private static Task SettledAsync(BulkCutViewModel vm) => vm.PendingPictureRefresh.WaitAsync(TimeSpan.FromSeconds(10));

    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    /// <summary>A probed row whose keyframe scan has landed (keyframes every 2 s), as <c>CutProfileApplierTests.MakeRowAsync</c> builds one.</summary>
    private async Task<BulkItemViewModel> ReadyRowAsync(string path, double durationSeconds)
    {
        _probe.SetUniform(path, Sec(durationSeconds), 2);
        var row = new BulkItemViewModel(path, _probe, _gate) { Duration = Sec(durationSeconds) };
        await row.StartKeyframeScanAsync();
        row.KeyframesReady.Should().BeTrue("precondition: the row's keyframe scan has landed");
        return row;
    }

    /// <summary>The Bulk Cut view model the profile-thumbnail tests build (<c>BulkCutProfileThumbnailTests.BuildWith</c>), over the given real settings.</summary>
    private BulkCutViewModel NewVm(AppSettings settings, string? storeRoot = null) =>
        new(
            _probe,
            new ThrowingFakeSplitEngine(),
            new FakeThumbnailService(),
            settings,
            new FakeBulkTrimEngine(),
            thumbnailStore: new ProfileThumbnailStore(storeRoot ?? Path.Combine(_dir, "store")),
            thumbnailDelay: NeverSettles);

    private async Task<BulkItemViewModel> AddRowAsync(
        BulkCutViewModel vm, string path, double durationSeconds, double stepSeconds,
        double? introSeconds = null, double? outroSeconds = null)
    {
        _probe.SetUniform(path, Sec(durationSeconds), stepSeconds);
        await vm.AddFilesAsync(new[] { path });
        var row = vm.Items.Single(i => i.Path == path);
        await row.CurrentScanTask;
        if (introSeconds is double intro)
        {
            row.IntroEnd.Requested = Sec(intro);
        }

        if (outroSeconds is double outro)
        {
            row.AddOutro(Sec(outro));
        }

        return row;
    }

    // ---- SPEC-007 I15: deleting what is not there changes nothing ---------------------------------

    [Fact]
    [Trait("case", "SC-cut-profiles-R15-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R15_F1_DeleteOfAnUnknownName_ThrowsNothing_AndWritesNothing()
    {
        var path = SettingsFile();
        var settings = new AppSettings(path);
        settings.SaveProfile(new CutProfile("Keep", Sec(5), null));
        File.Exists(path).Should().BeTrue("precondition: the save wrote the file, so its absence below can only mean no rewrite happened");
        File.Delete(path); // a rewrite would bring it back

        Action act = () => settings.DeleteProfile("does-not-exist");

        act.Should().NotThrow();
        File.Exists(path).Should().BeFalse("deleting a name nobody holds must not rewrite the file");
        settings.CutProfiles.Select(p => p.Name).Should().Equal("Keep");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R15-F2")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R15_F2_DeleteOfABlankName_ThrowsNothing_AndWritesNothing()
    {
        var path = SettingsFile();
        var settings = new AppSettings(path);
        settings.SaveProfile(new CutProfile("Keep", Sec(5), null));
        File.Exists(path).Should().BeTrue("precondition: the save wrote the file, so its absence below can only mean no rewrite happened");
        File.Delete(path);

        Action act = () =>
        {
            settings.DeleteProfile("   ");
            settings.DeleteProfile(string.Empty);
        };

        act.Should().NotThrow();
        File.Exists(path).Should().BeFalse("a blank name is a no-op: nothing is rewritten");
        settings.CutProfiles.Select(p => p.Name).Should().Equal("Keep");
    }

    // ---- SPEC-007 I20 / I21: the intro and the outro are clamped into the file ---------------------

    [Theory]
    [InlineData(59, 59)]
    [InlineData(60, 60)]
    [InlineData(61, 60)]
    [Trait("case", "SC-cut-profiles-R20-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R20_B1_TheIntroIsClampedToTheDuration_AtOneSecondEitherSide(double introSeconds, double expectedSeconds)
    {
        var row = await ReadyRowAsync("C:/v/row.mp4", 60);
        row.IntroEnd.Requested = Sec(4);

        var report = CutProfileApplier.ApplyProfile(new CutProfile("P", Sec(introSeconds), null), new[] { row });

        row.IntroEnd.Requested.Should().Be(Sec(expectedSeconds), "the intro is the profile's time from the start, never past the duration");
        report.AppliedCount.Should().Be(1);
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R20-B2")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R20_B2_AnIntroOfZero_IsAppliedAsZero()
    {
        var row = await ReadyRowAsync("C:/v/row.mp4", 60);
        row.IntroEnd.Requested = Sec(4);
        row.IntroEnd.Requested.Should().Be(Sec(4), "precondition: the row starts away from zero, so the apply has to move it");

        var report = CutProfileApplier.ApplyProfile(new CutProfile("P", TimeSpan.Zero, null), new[] { row });

        row.IntroEnd.Requested.Should().Be(TimeSpan.Zero);
        report.AppliedCount.Should().Be(1);
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R21-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R21_S1_ATailMovesARowsExistingOutro_ToTheDurationMinusTheTail()
    {
        var row = await ReadyRowAsync("C:/v/row.mp4", 100);
        row.IntroEnd.Requested = Sec(4);
        row.AddOutro(Sec(80));
        row.HasOutro.Should().BeTrue("precondition: the row already has an outro, which the apply must bring to the profile's");

        var report = CutProfileApplier.ApplyProfile(new CutProfile("P", Sec(10), Sec(10)), new[] { row });

        row.HasOutro.Should().BeTrue();
        row.OutroStart!.Requested.Should().Be(Sec(90), "the outro is measured from the END: 100 s - a 10 s tail");
        report.AppliedCount.Should().Be(1);
        report.InvalidatedRows.Should().BeEmpty();
    }

    [Theory]
    [InlineData(59, 1)]
    [InlineData(60, 0)]
    [InlineData(61, 0)]
    [Trait("case", "SC-cut-profiles-R21-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R21_B1_ATailAsLongAsTheFile_ClampsTheOutroAtZero(double tailSeconds, double expectedSeconds)
    {
        var row = await ReadyRowAsync("C:/v/row.mp4", 60);
        row.HasOutro.Should().BeFalse("precondition: the row has no outro");

        var report = CutProfileApplier.ApplyProfile(new CutProfile("P", TimeSpan.Zero, Sec(tailSeconds)), new[] { row });

        row.HasOutro.Should().BeTrue("a profile with a tail gives the row an outro");
        row.OutroStart!.Requested.Should().Be(Sec(expectedSeconds), "60 s - the tail, never below zero");
        report.AppliedCount.Should().Be(1);
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R21-B2")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R21_B2_AZeroTail_PutsTheOutroAtTheDuration()
    {
        var row = await ReadyRowAsync("C:/v/row.mp4", 60);
        row.HasOutro.Should().BeFalse("precondition: the row has no outro");

        CutProfileApplier.ApplyProfile(new CutProfile("P", TimeSpan.Zero, TimeSpan.Zero), new[] { row });

        row.HasOutro.Should().BeTrue("a tail of zero is still a tail: the profile has an outro");
        row.OutroStart!.Requested.Should().Be(Sec(60), "Duration - 0");
    }

    // ---- SPEC-007 I27: the report counts exactly what happened ------------------------------------

    [Fact]
    [Trait("case", "SC-cut-profiles-R27-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R27_S1_NoTargets_GiveAnAllZeroReport()
    {
        var report = CutProfileApplier.ApplyProfile(new CutProfile("P", Sec(10), null), Array.Empty<BulkItemViewModel>());

        report.AppliedCount.Should().Be(0);
        report.InvalidatedRows.Should().BeEmpty();
        report.InvalidStillScanningCount.Should().Be(0);
        report.PendingSnapRows.Should().BeEmpty();
        report.SkippedNotLoadedCount.Should().Be(0);
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R27-D1")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R27_D1_EachTargetIsCountedUnderItsOwnHeading_InOneReport()
    {
        var ready100 = await ReadyRowAsync("C:/v/a.mp4", 100);
        var ready40 = await ReadyRowAsync("C:/v/b.mp4", 40);
        var notLoaded = new BulkItemViewModel("C:/v/n.mp4", _probe, _gate);

        const string scanningPath = "C:/v/s.mp4";
        _probe.SetUniform(scanningPath, Sec(100), 2);
        _probe.GatedPaths.Add(scanningPath);
        var scanning100 = new BulkItemViewModel(scanningPath, _probe, _gate) { Duration = Sec(100) };
        var scan = scanning100.StartKeyframeScanAsync();

        try
        {
            scanning100.KeyframesReady.Should().BeFalse("precondition: the row is probed but its keyframe scan is held open");

            var report = CutProfileApplier.ApplyProfile(
                new CutProfile("P", Sec(50), null), new[] { ready100, ready40, notLoaded, scanning100 });

            report.AppliedCount.Should().Be(3, "the two ready rows and the scanning one were written to; the not-loaded one was not");
            report.InvalidatedRows.Should().Equal(new[] { ready40 }, "50 s overshoots the 40 s file: it is invalid, and reported rather than dropped");
            report.InvalidStillScanningCount.Should().Be(0, "the scanning row is only waiting: no snap-proof reason makes it invalid");
            report.PendingSnapRows.Should().Equal(new[] { scanning100 }, "its scan decides what the cut becomes");
            report.SkippedNotLoadedCount.Should().Be(1);
            notLoaded.IntroEnd.Requested.Should().Be(TimeSpan.Zero, "a row with no duration is untouched");
        }
        finally
        {
            _probe.ReleaseScans();
            await scan;
        }
    }

    // ---- SPEC-007 I28: BuildProfileFromRow is the inverse of apply --------------------------------

    [Fact]
    [Trait("case", "SC-cut-profiles-R28-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R28_S1_TheProfileCapturesTheRequestedIntro_NotTheSnappedOne()
    {
        var row = await ReadyRowAsync("C:/v/row.mp4", 100);
        row.IntroEnd.Requested = Sec(11);
        row.IntroEnd.Snapped.Should().NotBe(Sec(11), "precondition: 11 s is between keyframes, so the snapped time differs from the requested one");

        var profile = CutProfileApplier.BuildProfileFromRow("Cap", row);

        profile.IntroFromStart.Should().Be(Sec(11), "the profile keeps what the user asked for, not where it snapped");
        profile.OutroFromEnd.Should().BeNull("a row with no outro captures no tail");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R28-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R28_B1_AnOutroAtTheVeryEnd_CapturesAZeroTail()
    {
        var row = await ReadyRowAsync("C:/v/row.mp4", 100);
        row.IntroEnd.Requested = Sec(10);
        row.AddOutro(Sec(100));

        var profile = CutProfileApplier.BuildProfileFromRow("Cap", row);

        profile.OutroFromEnd.Should().Be(TimeSpan.Zero, "100 s - 100 s: a tail of zero, which is not the same as no tail");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R28-S2")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R28_S2_ApplyThenBuild_GivesBackTheSameProfile_OnFiftyDrawnCuts()
    {
        var rng = new Random(20261110);

        for (var i = 0; i < 50; i++)
        {
            var duration = rng.Next(10, 3601);
            var intro = rng.Next(0, duration + 1);
            TimeSpan? tail = i % 2 == 0 ? Sec(rng.Next(0, duration - intro + 1)) : null;

            var row = await ReadyRowAsync("C:/v/p" + i + ".mp4", duration);
            var profile = new CutProfile("Prop", Sec(intro), tail);

            CutProfileApplier.ApplyProfile(profile, new[] { row });

            CutProfileApplier.BuildProfileFromRow("Prop", row).Should().Be(
                profile, "draw {0}: duration {1} s, intro {2} s", i, duration, intro);
        }
    }

    // ---- SPEC-007 I43 / I44 / I45: what the store keeps of a picture ------------------------------

    [Theory]
    [InlineData("f.JPEG", ".jpeg")]
    [InlineData("f.BMP", ".bmp")]
    [InlineData("f.GIF", ".gif")]
    [InlineData("f.WEBP", ".webp")]
    [InlineData("f.TIF", ".tif")]
    [InlineData("f.TIFF", ".tiff")]
    [Trait("case", "SC-cut-profiles-R43-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R43_S1_ARecognizedExtension_IsKeptLowercased_AndTheBytesAreUntouched(string fileName, string expectedExtension)
    {
        var store = new ProfileThumbnailStore(Path.Combine(_dir, "root"));

        var stored = store.Save("Ext", Source(fileName, Ascii("pic")));

        Path.GetExtension(stored).Should().Be(expectedExtension);
        File.ReadAllBytes(stored).Should().Equal(Ascii("pic"));
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R44-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R44_S1_ASourceWithNoExtension_IsStoredAsPng()
    {
        var store = new ProfileThumbnailStore(Path.Combine(_dir, "root"));

        var stored = store.Save("NoExt", Source("capture", Ascii("pic")));

        stored.Should().EndWith(".png");
        File.ReadAllBytes(stored).Should().Equal(Ascii("pic"));
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R45-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R45_S1_ASaveUnderAnotherExtension_LeavesExactlyOneFileForTheProfile()
    {
        var store = new ProfileThumbnailStore(Path.Combine(_dir, "root"));
        var first = store.Save("Series", Source("a.jpg", Ascii("first")));

        var second = store.Save("series", Source("b.png", Ascii("second"))); // the same name in another casing

        Directory.GetFiles(store.Root).Should().Equal(new[] { second }, "one thumbnail per profile survives a save, and it is the new one");
        second.Should().EndWith(".png");
        File.ReadAllBytes(second).Should().Equal(Ascii("second"));
        File.Exists(first).Should().BeFalse("the prior picture under the other extension is displaced");
    }

    // ---- SPEC-007 I69: an upload that fails says so, with the copyable detail exactly as stated ----

    [Fact]
    [Trait("case", "SC-cut-profiles-R69-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R69_F1_NoProfile_ReportsThePathAlone()
    {
        var vm = NewVm(new AppSettings(SettingsFile()));
        var image = Source("cover.png", PngSignature.Concat(Ascii("img")).ToArray());

        vm.UploadThumbnail(null, image).Should().BeFalse("there is no profile to hang the picture off");

        var error = vm.Operation.Error;
        error.Should().NotBeNull();
        error!.Message.Should().Contain("No cut profile is selected");
        error.Hint.Should().NotBeNullOrWhiteSpace();
        error.RawTail.Should().Be(image, "the copyable detail is the chosen path and nothing else: no second line");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R69-F2")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R69_F2_NoImageChosen_ReportsAnEmptyDetail()
    {
        var vm = NewVm(new AppSettings(SettingsFile()));
        vm.SelectedItem = await AddRowAsync(vm, "C:/v/ep01.mp4", 100, 2);
        vm.SaveProfile("Series");
        vm.SelectedProfile.Should().NotBeNull("precondition: the profile is saved and selected");

        vm.UploadThumbnail(vm.SelectedProfile, "   ").Should().BeFalse("a blank pick is no image");

        var error = vm.Operation.Error;
        error.Should().NotBeNull();
        error!.Message.Should().Contain("No image was chosen");
        error.Hint.Should().NotBeNullOrWhiteSpace();
        error.RawTail.Should().Be(string.Empty, "there is neither a path nor an exception message to copy");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R69-F3")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R69_F3_AProfileThatWasNeverSaved_ReportsThePathAlone()
    {
        var vm = NewVm(new AppSettings(SettingsFile()));
        var image = Source("cover.png", PngSignature.Concat(Ascii("img")).ToArray());

        vm.UploadThumbnail(new CutProfile("never-saved", Sec(1), null, null), image).Should().BeFalse();

        var error = vm.Operation.Error;
        error.Should().NotBeNull();
        error!.Message.Should().Contain("never-saved").And.Contain("not a saved profile");
        error.Hint.Should().NotBeNullOrWhiteSpace();
        error.RawTail.Should().Be(image, "the copyable detail is the chosen path and nothing else: no second line");
    }

    // ---- SPEC-007 I81 / I86 / I87 / I91: the backup file ------------------------------------------

    [Fact]
    [Trait("case", "SC-cut-profiles-R81-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R81_S1_ExportIsOneFile_WithThePictureInlineAndAVersion()
    {
        var picture = Source("p.jpg", Ascii("JPG"));
        var backup = Path.Combine(_dir, "backup.json");

        var counts = ProfileBackup.Export(
            new[] { new CutProfile("WithPic", Sec(10), Sec(5), picture), new CutProfile("NoPic", Sec(3), null) }, backup);

        counts.Should().Be((2, 1), "two profiles written, one of them carrying a picture");
        Directory.GetFiles(_dir).Should().Equal(new[] { backup }, "the export is ONE self-contained file: the picture travels inside it");

        using var doc = JsonDocument.Parse(File.ReadAllText(backup));
        var root = doc.RootElement;
        root.GetProperty("version").GetInt32().Should().Be(1);
        var profiles = root.GetProperty("profiles");
        profiles.GetArrayLength().Should().Be(2);
        profiles[0].GetProperty("name").GetString().Should().Be("WithPic");
        profiles[0].GetProperty("imageExtension").GetString().Should().Be(".jpg");
        profiles[0].GetProperty("imageBase64").GetString().Should().Be(Convert.ToBase64String(Ascii("JPG")));
        profiles[1].TryGetProperty("imageBase64", out _).Should().BeFalse("a profile with no picture carries no picture field");
    }

    /// <summary>Three bytes whose base64 is "++++", then a few that add a '/' and letters.</summary>
    private static readonly byte[] PlusHeavyPicture = { 0xFB, 0xEF, 0xBE, 0xFF, 0x00, (byte)'P', (byte)'N', (byte)'G' };

    private const string AwkwardName = "อนิเมะ OP + <ตอน 1> & 'x'";

    [Fact]
    [Trait("case", "SC-cut-profiles-R81-S2")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R81_S2_ThePictureAndTheName_AreWrittenAsThemselves()
    {
        var backup = Path.Combine(_dir, "backup.json");

        ProfileBackup.Export(
            new[] { new CutProfile(AwkwardName, Sec(90), Sec(30), Source("p.png", PlusHeavyPicture)) }, backup);

        var text = File.ReadAllText(backup);
        text.Should().Contain($"\"name\": \"{AwkwardName}\"", "a reader of the file sees the profile's name");
        text.Should().Contain("\"imageBase64\": \"++++/wBQTkc=\"", "a '+' costs one byte, not six");
        text.Should().NotContain("\\u", "nothing in this file needs an escape");
    }

    /// <summary>
    /// What the app wrote up to 1.3.0, taken from that code's own output (T-178): the default JSON encoder, with '+',
    /// '&lt;', '&amp;', the apostrophe and every non-ASCII letter written as a six-character escape.
    /// </summary>
    private const string EscapedBackup = """
        {
          "version": 1,
          "exportedUtc": "2026-12-23T07:31:18.2552930Z",
          "profiles": [
            {
              "name": "\u0E2D\u0E19\u0E34\u0E40\u0E21\u0E30 OP \u002B \u003C\u0E15\u0E2D\u0E19 1\u003E \u0026 \u0027x\u0027",
              "introSeconds": 90,
              "outroSeconds": 30,
              "imageBase64": "\u002B\u002B\u002B\u002B/wBQTkc=",
              "imageExtension": ".png"
            }
          ]
        }
        """;

    [Fact]
    [Trait("case", "SC-cut-profiles-R91-S2")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R91_S2_ABackupWrittenWithEscapes_StillRestoresByteForByte()
    {
        var backup = Path.Combine(_dir, "old.json");
        File.WriteAllText(backup, EscapedBackup);
        var settings = new AppSettings(SettingsFile());

        var plan = ProfileBackup.Plan(backup, Array.Empty<CutProfile>());
        var result = ProfileBackup.Apply(
            plan, settings, new ProfileThumbnailStore(Path.Combine(_dir, "root")), includeColliding: false);

        result.Should().Be((1, 1));
        var restored = settings.CutProfiles.Should().ContainSingle().Which;
        restored.Name.Should().Be(AwkwardName);
        restored.IntroFromStart.Should().Be(Sec(90));
        restored.OutroFromEnd.Should().Be(Sec(30));
        File.ReadAllBytes(restored.ThumbnailPath!).Should().Equal(PlusHeavyPicture);
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R86-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R86_F1_ARowWhoseOffsetOverflows_IsSkipped_NotTheWholeFile()
    {
        var backup = Path.Combine(_dir, "backup.json");
        File.WriteAllText(backup, """{"version":1,"profiles":[{"name":"Huge","introSeconds":1e300},{"name":"Fine","introSeconds":5}]}""");

        var plan = ProfileBackup.Plan(backup, Array.Empty<CutProfile>());

        plan.Failed.Should().BeFalse("one bad row does not condemn the file");
        plan.New.Select(p => p.Name).Should().Equal("Fine");
        plan.Colliding.Should().BeEmpty();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R87-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R87_F1_APictureThatCannotBeStored_LeavesTheProfileInPlaceWithNone()
    {
        var picture = Convert.ToBase64String(Ascii("PNG-BYTES"));
        var backup = Path.Combine(_dir, "backup.json");
        File.WriteAllText(backup, $$"""{"version":1,"profiles":[{"name":"Pic","introSeconds":10,"imageBase64":"{{picture}}","imageExtension":".png"}]}""");
        var plan = ProfileBackup.Plan(backup, Array.Empty<CutProfile>());
        plan.Images.Should().ContainKey("Pic", "precondition: the picture decoded at plan time, so only the store can fail it");

        var blockedRoot = Path.Combine(_dir, "blocked-root");
        File.WriteAllText(blockedRoot, "occupied"); // a file where the root folder must go: the store can never create it
        var settings = new AppSettings(SettingsFile());

        Func<(int Profiles, int Images)> apply = () =>
            ProfileBackup.Apply(plan, settings, new ProfileThumbnailStore(blockedRoot), includeColliding: false);

        var result = apply.Should().NotThrow().Which;

        result.Should().Be((1, 0), "the profile was written; its picture was not");
        var saved = settings.CutProfiles.Should().ContainSingle().Which;
        saved.Name.Should().Be("Pic");
        saved.ThumbnailPath.Should().BeNull("the profile stays, with no picture");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R91-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R91_S1_ARestoredPicture_LandsInTheReceivingStore_ByteForByte()
    {
        var rootA = Path.Combine(_dir, "rootA");
        var rootB = Path.Combine(_dir, "rootB");
        var original = new ProfileThumbnailStore(rootA).Save("Anime OP", Source("op.png", Ascii("PIC")));
        var backup = Path.Combine(_dir, "b.json");
        ProfileBackup.Export(new[] { new CutProfile("Anime OP", Sec(90), Sec(30), original) }, backup);
        var settingsB = new AppSettings(SettingsFile("settingsB.json"));

        var result = ProfileBackup.Apply(
            ProfileBackup.Plan(backup, Array.Empty<CutProfile>()), settingsB, new ProfileThumbnailStore(rootB), includeColliding: false);

        result.Should().Be((1, 1));
        var restored = settingsB.CutProfiles.Single();
        restored.ThumbnailPath.Should().StartWith(rootB + Path.DirectorySeparatorChar, "the picture lives in the receiving machine's own store");
        restored.ThumbnailPath.Should().NotBe(original, "ThumbnailPath is rewritten, not carried over");
        File.ReadAllBytes(restored.ThumbnailPath!).Should().Equal(Ascii("PIC"), "byte-identical to what was exported");
    }

    // ---- SPEC-007 I97: a click selects, it never applies ------------------------------------------

    /// <summary>Two saved profiles before the view model exists, two rows with their own cuts, the first row selected.</summary>
    private async Task<(BulkCutViewModel Vm, BulkItemViewModel R1, BulkItemViewModel R2)> SelectionScenarioAsync()
    {
        var settings = new AppSettings(SettingsFile());
        settings.SaveProfile(new CutProfile("A", Sec(10), Sec(10)));
        settings.SaveProfile(new CutProfile("B", Sec(30), null));
        var vm = NewVm(settings);

        var r1 = await AddRowAsync(vm, "C:/v/r1.mp4", 100, 2, introSeconds: 4, outroSeconds: 80);
        var r2 = await AddRowAsync(vm, "C:/v/r2.mp4", 100, 2, introSeconds: 6);
        vm.SelectedItem = r1;
        vm.Profiles.Select(p => p.Name).Should().Equal("A", "B");

        vm.SelectedProfile = vm.Profiles.Single(p => p.Name == "A");
        vm.SelectedProfile = vm.Profiles.Single(p => p.Name == "B");
        return (vm, r1, r2);
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R97-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R97_F1_SelectingAProfile_ChangesNoRowsCut()
    {
        var (vm, r1, r2) = await SelectionScenarioAsync();
        await SettledAsync(vm);

        vm.SelectedProfile!.Name.Should().Be("B", "precondition: the selection moved from A to B");
        r1.IntroEnd.Requested.Should().Be(Sec(4), "selecting is not applying");
        r1.OutroStart!.Requested.Should().Be(Sec(80));
        r2.IntroEnd.Requested.Should().Be(Sec(6));
        r2.HasOutro.Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R97-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R97_S1_TheApplyCommand_StillAppliesTheSelectedProfile_ToTheSelectedRowOnly()
    {
        var (vm, r1, r2) = await SelectionScenarioAsync();

        var report = vm.ApplyProfileToSelected();
        await SettledAsync(vm);

        report.Should().NotBeNull();
        report!.AppliedCount.Should().Be(1);
        r1.IntroEnd.Requested.Should().Be(Sec(30), "B's intro, applied to the selected row");
        r1.HasOutro.Should().BeFalse("B has no outro, so the row's outro is cleared");
        r2.IntroEnd.Requested.Should().Be(Sec(6), "the other row is untouched");
    }

    // ---- SPEC-007 I107: normalization is best-effort ----------------------------------------------

    [Fact]
    [Trait("case", "SC-cut-profiles-R107-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R107_S1_APictureThatCannotBeReEncoded_IsStoredAsItWas()
    {
        var settings = new AppSettings(SettingsFile());
        var vm = NewVm(settings);
        vm.SelectedItem = await AddRowAsync(vm, "C:/v/ep01.mp4", 100, 2);
        vm.SaveProfile("Series");

        var bytes = PngSignature.Concat(Ascii("png-bytes")).ToArray();
        var source = Source("cover.png", bytes); // passes the signature check, cannot be decoded
        ImageSignature.IsImage(source).Should().BeTrue("precondition: the upload gate lets it through");
        ImageNormalizer.ShrinkToWidth(source, BulkCutViewModel.ProfileThumbnailWidth).Should().BeNull(
            "precondition: it cannot be re-encoded, so the normalizer has nothing to hand over");

        vm.UploadThumbnail(vm.SelectedProfile, source).Should().BeTrue("a picture that cannot be re-encoded is still a picture");

        var stored = settings.CutProfiles.Single().ThumbnailPath;
        stored.Should().NotBeNullOrEmpty();
        File.ReadAllBytes(stored!).Should().Equal(bytes, "the original is stored byte for byte, not only under the same extension");
        vm.Operation.Error.Should().BeNull("a best-effort step that fails is not a failure the user is told about");
    }
    // ---- SPEC-007 I119-I128 (T-313): moving a saved profile's intro and outro from the Edit popup -----------------

    /// <summary>A real settings file holding <paramref name="profiles"/>, and a view model over it with its Edit popup begun on <paramref name="edit"/>.</summary>
    private (AppSettings Settings, BulkCutViewModel Vm, string Path) EditScenario(string edit, params CutProfile[] profiles)
    {
        var path = SettingsFile();
        var settings = new AppSettings(path);
        foreach (var profile in profiles)
        {
            settings.SaveProfile(profile);
        }

        var vm = NewVm(settings);
        vm.SelectedProfile = vm.Profiles.Single(p => p.Name == edit);
        vm.EditProfileCommand.Execute(null);
        vm.IsEditingProfile.Should().BeTrue("precondition: the edit began");
        return (settings, vm, path);
    }

    private static CutProfile Saved(string path, string name) =>
        new AppSettings(path).CutProfiles.Single(p => p.Name == name);

    /// <summary>Removes the settings file so that any write brings it back: its absence afterwards proves nothing was written.</summary>
    private static void NothingMayBeWritten(string path)
    {
        File.Exists(path).Should().BeTrue("precondition: an earlier save wrote the file, so its absence below can only mean no rewrite happened");
        File.Delete(path);
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R119-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R119_S1_TheEditStaysOnItsProfile_AcrossItsOwnSaves_AndANullSelection()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("First", Sec(1), null), new CutProfile("Series", Sec(32), Sec(20)));

        vm.NudgeIntroCommand.Execute("5");
        vm.SelectedProfile = null; // what the bar's two-way binding pushes while it is re-projected
        vm.NudgeIntroCommand.Execute("5");

        vm.IsEditingProfile.Should().BeTrue();
        vm.SelectedProfile!.Name.Should().Be("Series", "a move re-selects the profile it saved");
        Saved(path, "Series").IntroFromStart.Should().Be(Sec(42));
        new AppSettings(path).CutProfiles.Select(p => p.Name).Should().Equal("First", "Series");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R119-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R119_F1_OpeningAndClosingTheEdit_WritesNothing_AndEditWithNothingSelectedBeginsNothing()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)));
        NothingMayBeWritten(path);

        vm.EndProfileEditCommand.Execute(null);
        vm.SelectedProfile = null;
        vm.EditProfileCommand.Execute(null);

        File.Exists(path).Should().BeFalse("opening and closing the popup is not a write");
        vm.IsEditingProfile.Should().BeFalse("with nothing selected the Edit command begins nothing");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R119-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R119_B1_AnotherChip_AndADelete_EndTheEdit()
    {
        var (_, vm, _) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)), new CutProfile("Other", Sec(5), null));

        vm.SelectedProfile = vm.Profiles.Single(p => p.Name == "Other");
        vm.IsEditingProfile.Should().BeFalse("another chip was clicked");

        vm.SelectedProfile = vm.Profiles.Single(p => p.Name == "Series");
        vm.EditProfileCommand.Execute(null);
        vm.DeleteSelectedProfile();
        vm.IsEditingProfile.Should().BeFalse("the profile is gone");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R120-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R120_S1_AMoveIsOnDiskAtOnce_InTheSameListPosition_WithTheNameAndThePictureKept()
    {
        var (_, vm, path) = EditScenario(
            "Series",
            new CutProfile("First", Sec(1), null),
            new CutProfile("Series", Sec(32), Sec(20), @"C:\pics\series.png"),
            new CutProfile("Last", Sec(2), null));

        vm.NudgeOutroCommand.Execute("-10");

        var reloaded = new AppSettings(path).CutProfiles;
        reloaded.Select(p => p.Name).Should().Equal("First", "Series", "Last");
        reloaded[1].Should().Be(new CutProfile("Series", Sec(32), Sec(10), @"C:\pics\series.png"), "only the outro moved");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R120-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R120_F1_ARefusedAmount_WritesNothing_NotEvenAnIdenticalResave()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)));
        NothingMayBeWritten(path);

        foreach (var refused in new[] { "2", "0.5", "NaN", "1e400", "-20", "abc", "" })
        {
            vm.NudgeIntroCommand.Execute(refused);
            vm.NudgeOutroCommand.Execute(refused);
        }

        File.Exists(path).Should().BeFalse("an amount that is none of the six buttons is no amount");
        vm.EditedProfile.Should().Be(new CutProfile("Series", Sec(32), Sec(20)));
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R121-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R121_S1_TheIntroMovesBySeconds_AndNeverBelowZero()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(3.5), null));

        vm.NudgeIntroCommand.Execute("1");
        Saved(path, "Series").IntroFromStart.Should().Be(Sec(4.5));

        vm.NudgeIntroCommand.Execute("-10");
        Saved(path, "Series").IntroFromStart.Should().Be(TimeSpan.Zero, "floored: 0 means keeps from the start");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R121-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R121_B1_AnIntroOfZero_HasNoMinus_AndPlusOneGivesOneSecond()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", TimeSpan.Zero, null));
        NothingMayBeWritten(path);

        vm.NudgeIntroCommand.CanExecute("-1").Should().BeFalse();
        vm.NudgeIntroCommand.Execute("-1");
        File.Exists(path).Should().BeFalse("a minus at 0 is disabled, and a direct execute writes nothing");

        vm.NudgeIntroCommand.Execute("1");
        Saved(path, "Series").IntroFromStart.Should().Be(Sec(1));
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R122-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R122_S1_AnOutroIsCreatedByAPlus_AndRemovedWhenItReachesZero()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), null));

        vm.NudgeOutroCommand.Execute("5");
        Saved(path, "Series").OutroFromEnd.Should().Be(Sec(5), "a plus creates an outro of that many seconds");

        vm.NudgeOutroCommand.Execute("-5");
        Saved(path, "Series").OutroFromEnd.Should().BeNull("an outro that reaches 0 is the profile's own no-trim shape");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R122-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R122_F1_WithNoOutro_AMinusIsDisabled_AndWritesNothing()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), null));
        NothingMayBeWritten(path);

        foreach (var minus in new[] { "-10", "-5", "-1" })
        {
            vm.NudgeOutroCommand.CanExecute(minus).Should().BeFalse(minus);
            vm.NudgeOutroCommand.Execute(minus);
        }

        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R122-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R122_B1_AnOutroOfFortyMilliseconds_BecomesNoneAtMinusOne_AndAStoredZeroCountsAsPresent()
    {
        var (_, vm, path) = EditScenario("Short", new CutProfile("Short", Sec(32), Sec(0.04)), new CutProfile("Zero", Sec(32), TimeSpan.Zero));
        vm.NudgeOutroCommand.Execute("-1");
        Saved(path, "Short").OutroFromEnd.Should().BeNull();

        vm.EndProfileEditCommand.Execute(null);
        vm.SelectedProfile = vm.Profiles.Single(p => p.Name == "Zero");
        vm.EditProfileCommand.Execute(null);
        vm.NudgeOutroCommand.CanExecute("-1").Should().BeTrue("a stored 0 is an outro, so its minus is enabled");
        vm.NudgeOutroCommand.Execute("-1");
        Saved(path, "Zero").OutroFromEnd.Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R123-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R123_S1_APlusCutsMoreOnBothRows_SoTheNumberTheUserReadsGoesUp()
    {
        var (_, vm, _) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)));
        var before = (ProfileCutReadout.Intro(vm.EditedProfile!.IntroFromStart).ToString(), ProfileCutReadout.Outro(vm.EditedProfile.OutroFromEnd).ToString());

        vm.NudgeIntroCommand.Execute("5");
        vm.NudgeOutroCommand.Execute("5");

        before.Should().Be(("cuts at 00:32.0", "cuts 00:20.0 before the end"));
        ProfileCutReadout.Intro(vm.EditedProfile!.IntroFromStart).ToString().Should().Be("cuts at 00:37.0", "+ moves the intro cut later");
        ProfileCutReadout.Outro(vm.EditedProfile.OutroFromEnd).ToString().Should().Be("cuts 00:25.0 before the end", "+ makes the outro longer, on the same terms");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R124-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R124_S1_RevertRestoresTheOffsetsThePopupOpenedWith_AndKeepsThePicture()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(3), @"C:\pics\a.png"));
        vm.NudgeIntroCommand.Execute("10");
        vm.NudgeOutroCommand.Execute("-5"); // the outro is removed

        vm.RevertProfileEditCommand.Execute(null);

        Saved(path, "Series").Should().Be(new CutProfile("Series", Sec(32), Sec(3), @"C:\pics\a.png"));
        vm.IsEditingProfile.Should().BeTrue("Revert keeps the popup open");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R124-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R124_F1_RevertWithNothingChanged_IsDisabled_AndWritesNothing()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)));
        NothingMayBeWritten(path);

        vm.RevertProfileEditCommand.CanExecute(null).Should().BeFalse();
        vm.RevertProfileEditCommand.Execute(null);

        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R125-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R125_S1_AMoveChangesTheSavedProfileOnly_ARowThatTookItKeepsItsCut_UntilApplyIsPressedAgain()
    {
        var (_, vm, _) = EditScenario("Series", new CutProfile("Series", Sec(32), null));
        var row = await AddRowAsync(vm, "C:/v/ep01.mp4", 100, 2);
        vm.SelectedItem = row;
        vm.ApplyProfileToSelected();
        await SettledAsync(vm);
        row.IntroEnd.Requested.Should().Be(Sec(32), "precondition: the row took the profile");

        vm.NudgeIntroCommand.Execute("5");
        row.IntroEnd.Requested.Should().Be(Sec(32), "a row records no link to the profile it took");

        vm.ApplyProfileToSelected();
        await SettledAsync(vm);
        row.IntroEnd.Requested.Should().Be(Sec(37), "the next apply uses the moved values");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R126-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R126_S1_AMoveBumpsThePictureGeneration_AndARefusedAmountDoesNot()
    {
        var (_, vm, _) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)));
        var before = vm.PictureGeneration("Series");

        vm.NudgeIntroCommand.Execute("2");
        vm.PictureGeneration("Series").Should().Be(before, "a refused amount is not a change");

        vm.NudgeIntroCommand.Execute("1");
        vm.PictureGeneration("Series").Should().BeGreaterThan(before, "a re-take grabbed at the old intro is discarded when it lands");
    }

    /// <summary>
    /// The profile's picture is a MISSING file, which is exactly what an apply re-takes (I110), and a loaded row longer than
    /// the intro is selected: so a move that started a re-take on that row would reach the thumbnail service. T-313's review
    /// found the first version of this case (no row at all) could not fail.
    /// </summary>
    private async Task<(BulkCutViewModel Vm, FakeThumbnailService Thumbs, AppSettings Settings)> RetakeScenarioAsync()
    {
        var settings = new AppSettings(SettingsFile());
        settings.SaveProfile(new CutProfile("Series", Sec(32), Sec(20), Path.Combine(_dir, "no-such-picture.png")));
        var thumbs = new FakeThumbnailService();
        var vm = new BulkCutViewModel(
            _probe, new ThrowingFakeSplitEngine(), thumbs, settings, new FakeBulkTrimEngine(),
            thumbnailStore: new ProfileThumbnailStore(Path.Combine(_dir, "store")), thumbnailDelay: NeverSettles);
        vm.SelectedItem = await AddRowAsync(vm, "C:/v/ep01.mp4", 100, 2);
        vm.SelectedProfile = vm.Profiles.Single();
        PictureNeedsReTakeOnApply(vm).Should().BeTrue("precondition: an APPLY of this profile would re-take its picture");
        vm.EditProfileCommand.Execute(null);
        return (vm, thumbs, settings);
    }

    private static bool PictureNeedsReTakeOnApply(BulkCutViewModel vm) =>
        vm.SelectedProfile is { ThumbnailPath: { } path } && !File.Exists(path);

    [Fact]
    [Trait("case", "SC-cut-profiles-R127-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R127_S1_MovingTheIntro_NeverGrabsANewPicture_ThePictureKeepsTheOldFrame()
    {
        var (vm, thumbs, settings) = await RetakeScenarioAsync();

        vm.NudgeIntroCommand.Execute("10");
        vm.NudgeIntroCommand.Execute("5");
        vm.NudgeOutroCommand.Execute("1");
        await SettledAsync(vm);

        thumbs.GetThumbnailCallCount.Should().Be(0, "a profile records no source video, so nothing can be grabbed at rest, even with a row loaded");
        settings.CutProfiles.Single().ThumbnailPath.Should().Be(Path.Combine(_dir, "no-such-picture.png"));
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R127-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public async Task SC_cut_profiles_R127_F1_Revert_NeverGrabsAPictureEither_AndAnApplyStillDoes()
    {
        var (vm, thumbs, _) = await RetakeScenarioAsync();
        vm.NudgeIntroCommand.Execute("5");

        vm.RevertProfileEditCommand.Execute(null);
        await SettledAsync(vm);
        thumbs.GetThumbnailCallCount.Should().Be(0, "Revert saves like a move and grabs nothing");

        vm.EndProfileEditCommand.Execute(null);
        vm.ApplyProfileToSelected();
        await SettledAsync(vm);
        thumbs.GetThumbnailCallCount.Should().Be(1, "the same row and profile DO re-take on an apply: the test above is not vacuous");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R121-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R121_F1_AnIntroNudgeWithAnAmountNoButtonCarries_WritesNothing()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)));
        NothingMayBeWritten(path);

        vm.NudgeIntroCommand.Execute("-20");
        vm.NudgeIntroCommand.Execute("0.5");
        vm.NudgeIntroCommand.Execute(null);

        File.Exists(path).Should().BeFalse();
        vm.EditedProfile!.IntroFromStart.Should().Be(Sec(32));
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R123-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R123_F1_AMinusCutsLess_SoTheNumberTheUserReadsGoesDown_ToNoneAtTheEnd()
    {
        var (_, vm, _) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)));

        vm.NudgeIntroCommand.Execute("-5");
        vm.NudgeOutroCommand.Execute("-10");
        ProfileCutReadout.Intro(vm.EditedProfile!.IntroFromStart).ToString().Should().Be("cuts at 00:27.0");
        ProfileCutReadout.Outro(vm.EditedProfile.OutroFromEnd).ToString().Should().Be("cuts 00:10.0 before the end");

        vm.NudgeOutroCommand.Execute("-10");
        ProfileCutReadout.Outro(vm.EditedProfile.OutroFromEnd).ToString().Should().Be("none — keeps to the end", "cutting nothing off the end reads as none");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R125-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R125_F1_AMoveWritesOnlyTheEditedProfile_TheOthersAreByteForByteTheSame()
    {
        var other = new CutProfile("Other", Sec(5), null, @"C:\pics\other.png");
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)), other, new CutProfile("Third", Sec(1), Sec(2)));

        vm.NudgeIntroCommand.Execute("5");
        vm.NudgeOutroCommand.Execute("-1");
        vm.RevertProfileEditCommand.Execute(null);

        var reloaded = new AppSettings(path).CutProfiles;
        reloaded.Select(p => p.Name).Should().Equal("Series", "Other", "Third");
        reloaded[1].Should().Be(other);
        reloaded[2].Should().Be(new CutProfile("Third", Sec(1), Sec(2)));
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R126-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R126_F1_RevertWithNothingChanged_AndANudgeWhenNotEditing_BumpNothing()
    {
        var (_, vm, _) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)));
        var before = vm.PictureGeneration("Series");

        vm.RevertProfileEditCommand.Execute(null);
        vm.EndProfileEditCommand.Execute(null);
        vm.NudgeIntroCommand.Execute("5");
        vm.NudgeOutroCommand.Execute("5");

        vm.PictureGeneration("Series").Should().Be(before);
    }

    [Theory]
    [InlineData("-10", 22)]
    [InlineData("-5", 27)]
    [InlineData("-1", 31)]
    [InlineData("1", 33)]
    [InlineData("5", 37)]
    [InlineData("10", 42)]
    [Trait("case", "SC-cut-profiles-R128-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R128_S1_EachOfTheSixAmounts_MovesTheSavedIntro_OnARealSettingsFile(string amount, double expectedIntro)
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)));

        vm.NudgeIntroCommand.Execute(amount);

        Saved(path, "Series").IntroFromStart.Should().Be(Sec(expectedIntro));
        Saved(path, "Series").OutroFromEnd.Should().Be(Sec(20), "the other end is untouched");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R128-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R128_F1_NotEditing_EveryNudgeAndRevertIsDisabled_AndAnExecuteWritesNothing()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)));
        vm.EndProfileEditCommand.Execute(null);
        NothingMayBeWritten(path);

        foreach (var amount in new[] { "-10", "-5", "-1", "1", "5", "10" })
        {
            vm.NudgeIntroCommand.CanExecute(amount).Should().BeFalse(amount);
            vm.NudgeOutroCommand.CanExecute(amount).Should().BeFalse(amount);
            vm.NudgeIntroCommand.Execute(amount);
            vm.NudgeOutroCommand.Execute(amount);
        }

        vm.RevertProfileEditCommand.Execute(null);

        File.Exists(path).Should().BeFalse("with no edit open there is nothing a button may write");
    }

    // ---- SPEC-007 I129-I134 (T-314): renaming a saved profile from the Edit popup -----------------------------------

    private string StoreDir => Path.Combine(_dir, "store");

    private string Kept(string profile) => Path.Combine(StoreDir, ProfileThumbnailStore.SafeFileName(profile) + ".png");

    /// <summary>A picture stored under <paramref name="profile"/>'s own name, as the app stores one.</summary>
    private string StoredFor(string profile) =>
        new ProfileThumbnailStore(StoreDir).Save(profile, Source($"{Guid.NewGuid():N}.png", PngSignature.Concat(Ascii(profile)).ToArray()));

    private static void RenameTo(BulkCutViewModel vm, string name)
    {
        vm.EditedProfileName = name;
        vm.RenameProfileCommand.Execute(null);
    }

    private static string[] Names(string path) => new AppSettings(path).CutProfiles.Select(p => p.Name).ToArray();

    [Fact]
    [Trait("case", "SC-cut-profiles-R129-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R129_S1_ARename_KeepsThePlaceAndTheValuesOnDisk()
    {
        var (_, vm, path) = EditScenario(
            "Season 1", new CutProfile("First", Sec(1), null), new CutProfile("Season 1", Sec(32), Sec(20)), new CutProfile("Last", Sec(2), null));

        RenameTo(vm, "S1 intro");

        Names(path).Should().Equal("First", "S1 intro", "Last");
        Saved(path, "S1 intro").Should().Be(new CutProfile("S1 intro", Sec(32), Sec(20)));
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R129-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R129_F1_WithNoEditOpen_RenameIsDisabled_AndAnExecuteWritesNothing()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)));
        vm.EndProfileEditCommand.Execute(null);
        NothingMayBeWritten(path);

        vm.EditedProfileName = "Other name";
        vm.RenameProfileCommand.CanExecute(null).Should().BeFalse();
        vm.RenameProfileCommand.Execute(null);

        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R129-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R129_B1_SettingsRefuseAnUnknownOrBlankCurrentName_AndWriteNothing()
    {
        var (settings, _, path) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)));
        NothingMayBeWritten(path);
        var renamed = new CutProfile("New", Sec(32), Sec(20));

        settings.RenameProfile("Nobody", renamed).Should().BeFalse();
        settings.RenameProfile("  ", renamed).Should().BeFalse();
        settings.RenameProfile(null!, renamed).Should().BeFalse();

        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R130-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R130_S1_AChangeOfLetterCaseOnly_IsSaved()
    {
        var (_, vm, path) = EditScenario("ep intro", new CutProfile("ep intro", Sec(32), null));

        RenameTo(vm, "Ep Intro");

        Names(path).Should().Equal("Ep Intro");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R130-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R130_F1_AnotherProfilesNameInAnyCase_IsRefused_AndNothingIsWritten()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), null), new CutProfile("Other", Sec(5), null));
        NothingMayBeWritten(path);

        RenameTo(vm, "oTHEr");

        vm.RenameRefusal.Should().Be("Another profile is already called \"Other\".");
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R130-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R130_B1_BlankIsRefused_AndTheCurrentNameWithSpacesAroundIsANoOp()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), null));
        NothingMayBeWritten(path);

        RenameTo(vm, "   ");
        vm.RenameRefusal.Should().Be("Type a name for the profile.");
        RenameTo(vm, "  Series ");
        vm.RenameRefusal.Should().BeNull();

        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R131-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R131_S1_ThePictureMovesToTheNewNamesFile_AndSurvivesAReload()
    {
        var picture = StoredFor("Season 1");
        var bytes = File.ReadAllBytes(picture);
        var (_, vm, path) = EditScenario("Season 1", new CutProfile("Season 1", Sec(32), null, picture));

        RenameTo(vm, "S1 intro");

        Saved(path, "S1 intro").ThumbnailPath.Should().Be(Kept("S1 intro"));
        File.ReadAllBytes(Kept("S1 intro")).Should().Equal(bytes);
        File.Exists(picture).Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R131-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R131_F1_APictureWhoseFileIsGone_NeverKeepsTheOldNamesPath()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), null, Kept("Series")));

        RenameTo(vm, "S1");

        Saved(path, "S1").ThumbnailPath.Should().Be(Kept("S1"), "its own slot, so an apply re-takes it");
        File.Exists(Kept("S1")).Should().BeFalse("nothing is created");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R131-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R131_B1_APictureOutsideTheStore_IsNeitherCopiedNorDeleted()
    {
        var mine = Source("holiday.png", PngSignature.Concat(Ascii("mine")).ToArray());
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), null, mine));

        RenameTo(vm, "S1");

        Saved(path, "S1").ThumbnailPath.Should().Be(mine);
        File.Exists(mine).Should().BeTrue();
        File.Exists(Kept("S1")).Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R132-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R132_S1_ALockedPicture_IsReported_AndTheProfileKeepsItsName()
    {
        var picture = StoredFor("Series");
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), null, picture));
        NothingMayBeWritten(path);

        using (new FileStream(picture, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            RenameTo(vm, "S1");
        }

        vm.Operation.Error!.Message.Should().Be("The profile's picture could not be moved, so the profile was not renamed.");
        vm.EditedProfile!.Name.Should().Be("Series");
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R132-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R132_F1_TheNextSuccessfulRename_TakesTheReportDown()
    {
        var picture = StoredFor("Series");
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), null, picture));
        using (new FileStream(picture, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            RenameTo(vm, "S1");
        }

        vm.RenameProfileCommand.Execute(null);

        vm.Operation.Error.Should().BeNull();
        Names(path).Should().Equal("S1");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R132-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R132_B1_AFailedCarry_LeavesNoHalfWrittenFileBehind()
    {
        var picture = StoredFor("Series");
        var (_, vm, _) = EditScenario("Series", new CutProfile("Series", Sec(32), null, picture));

        using (new FileStream(picture, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            RenameTo(vm, "S1");
        }

        Directory.GetFiles(StoreDir).Should().Equal(picture);
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R133-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R133_S1_TheEditStaysOnTheRenamedProfile_AndTheNextMoveSavesUnderTheNewName()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)));

        RenameTo(vm, "S1");
        vm.NudgeIntroCommand.Execute("5");

        vm.IsEditingProfile.Should().BeTrue();
        vm.SelectedProfile!.Name.Should().Be("S1");
        Names(path).Should().Equal("S1");
        Saved(path, "S1").IntroFromStart.Should().Be(Sec(37));
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R133-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R133_F1_ARefusedRename_LeavesTheEditOnTheProfileItOpenedOn()
    {
        var (_, vm, _) = EditScenario("Series", new CutProfile("Series", Sec(32), null), new CutProfile("Other", Sec(5), null));

        RenameTo(vm, "Other");

        vm.IsEditingProfile.Should().BeTrue();
        vm.EditedProfile!.Name.Should().Be("Series");
        vm.SelectedProfile!.Name.Should().Be("Series");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R133-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R133_B1_RevertAfterARename_RestoresTheOpenedOffsetsUnderTheNewName()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(20)));
        vm.NudgeIntroCommand.Execute("5");
        vm.NudgeOutroCommand.Execute("1");

        RenameTo(vm, "S1");
        vm.RevertProfileEditCommand.Execute(null);

        Saved(path, "S1").Should().Be(new CutProfile("S1", Sec(32), Sec(20)));
        Names(path).Should().Equal("S1");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R134-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R134_S1_ARename_BumpsTheGenerationOfBothNames()
    {
        var (_, vm, _) = EditScenario("Series", new CutProfile("Series", Sec(32), null));
        var (old, renamed) = (vm.PictureGeneration("Series"), vm.PictureGeneration("S1"));

        RenameTo(vm, "S1");

        vm.PictureGeneration("Series").Should().BeGreaterThan(old);
        vm.PictureGeneration("S1").Should().BeGreaterThan(renamed);
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R134-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R134_F1_ARefusedRename_BumpsNothing()
    {
        var (_, vm, _) = EditScenario("Series", new CutProfile("Series", Sec(32), null), new CutProfile("Other", Sec(5), null));
        var (mine, theirs) = (vm.PictureGeneration("Series"), vm.PictureGeneration("Other"));

        RenameTo(vm, "Other");

        vm.PictureGeneration("Series").Should().Be(mine);
        vm.PictureGeneration("Other").Should().Be(theirs);
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R134-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R134_B1_ACaseOnlyRename_StillBumpsTheName()
    {
        var (_, vm, _) = EditScenario("ep intro", new CutProfile("ep intro", Sec(32), null));
        var before = vm.PictureGeneration("ep intro");

        RenameTo(vm, "Ep Intro");

        vm.PictureGeneration("EP INTRO").Should().BeGreaterThan(before);
    }

    // ---- SPEC-007 I135-I137 (T-316): the order of the profiles is the user's ----------------------

    private (AppSettings Settings, BulkCutViewModel Vm, string Path) ThreeInOrder()
    {
        var path = SettingsFile();
        var settings = new AppSettings(path);
        settings.SaveProfile(new CutProfile("First", Sec(1), null));
        settings.SaveProfile(new CutProfile("Series", Sec(32), Sec(20)));
        settings.SaveProfile(new CutProfile("Last", Sec(5), null));
        return (settings, NewVm(settings), path);
    }

    private static string[] Names(AppSettings settings) => settings.CutProfiles.Select(p => p.Name).ToArray();

    [Fact]
    [Trait("case", "SC-cut-profiles-R135-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R135_S1_AMoveChangesTheSavedOrder_AndItIsThereAfterARestart()
    {
        var (_, vm, path) = ThreeInOrder();

        vm.MoveProfile("Last", 0).Should().BeTrue();

        Names(new AppSettings(path)).Should().Equal("Last", "First", "Series");
        NewVm(new AppSettings(path)).Profiles.Select(p => p.Name).Should().Equal("Last", "First", "Series");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R135-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R135_F1_AMoveThatChangesNothing_DoesNotRecreateTheFile()
    {
        var (_, vm, path) = ThreeInOrder();
        File.Delete(path); // a rewrite would bring it back

        vm.MoveProfile("First", 0).Should().BeFalse();
        vm.MoveProfile("Nobody", 0).Should().BeFalse();

        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R135-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R135_B1_APositionPastEitherEnd_IsClamped()
    {
        var (settings, vm, _) = ThreeInOrder();

        vm.MoveProfile("Series", 99).Should().BeTrue();
        Names(settings).Should().Equal("First", "Last", "Series");
        vm.MoveProfile("Series", -99).Should().BeTrue();
        Names(settings).Should().Equal("Series", "First", "Last");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R136-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R136_S1_TheBarShowsTheSavedOrder_AndKeepsTheSelection()
    {
        var (settings, vm, _) = ThreeInOrder();
        vm.SelectedProfile = vm.Profiles.Single(p => p.Name == "Series");

        vm.MoveProfile("series", 2).Should().BeTrue();

        vm.Profiles.Select(p => p.Name).Should().Equal(Names(settings));
        vm.SelectedProfile!.Name.Should().Be("Series");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R136-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R136_F1_ARefusedMove_LeavesTheBarAsItWas()
    {
        var (_, vm, _) = ThreeInOrder();

        vm.MoveProfile("Nobody", 0).Should().BeFalse();

        vm.Profiles.Select(p => p.Name).Should().Equal("First", "Series", "Last");
        vm.SelectedProfile.Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R136-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R136_B1_TwoProfiles_SwapPlaces()
    {
        var path = SettingsFile();
        var settings = new AppSettings(path);
        settings.SaveProfile(new CutProfile("A", Sec(1), null));
        settings.SaveProfile(new CutProfile("B", Sec(2), null));
        var vm = NewVm(settings);

        vm.MoveProfile("B", 0).Should().BeTrue();

        vm.Profiles.Select(p => p.Name).Should().Equal("B", "A");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R137-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R137_S1_AMoveChangesOnlyTheOrder()
    {
        var (settings, vm, _) = ThreeInOrder();
        var before = settings.CutProfiles.OrderBy(p => p.Name).ToArray();

        vm.MoveProfile("Last", 0);

        settings.CutProfiles.OrderBy(p => p.Name).Should().Equal(before, "no profile's values changed");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R137-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R137_F1_ASaveOverAMovedName_KeepsItsPlace()
    {
        var (settings, vm, _) = ThreeInOrder();
        vm.MoveProfile("Last", 0);

        settings.SaveProfile(new CutProfile("Last", Sec(9), null));

        Names(settings).Should().Equal("Last", "First", "Series");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R137-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R137_B1_ASaveOfANewName_GoesAfterTheUsersOrder()
    {
        var (settings, vm, _) = ThreeInOrder();
        vm.MoveProfile("Last", 0);

        settings.SaveProfile(new CutProfile("New", Sec(9), null));

        Names(settings).Should().Equal("Last", "First", "Series", "New");
    }

    // ---- T-333: the earlier cuts of a profile (SPEC-007 I139-I145) ------------------------------------

    private static double[] Intros(string path, string name = "Series") =>
        new AppSettings(path).ProfileHistory(name).Select(v => v.IntroFromStart.TotalSeconds).ToArray();

    private static void Restore(BulkCutViewModel vm, double intro) =>
        vm.RestoreProfileVersionCommand.Execute(vm.EditedProfileVersions.Single(v => v.IntroFromStart == Sec(intro)));

    [Fact]
    [Trait("case", "SC-cut-profiles-R139-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R139_S1_ARestore_BringsBackTheCutAlone()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("First", Sec(1), null), new CutProfile("Series", Sec(32), Sec(90), @"C:\pics\s.png"));
        vm.NudgeIntroCommand.Execute("5");

        Restore(vm, 32);

        Saved(path, "Series").Should().Be(new CutProfile("Series", Sec(32), Sec(90), @"C:\pics\s.png"));
        Names(path).Should().Equal("First", "Series");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R139-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R139_F1_AnOldNameIsNeverBroughtBack()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), null));
        vm.NudgeIntroCommand.Execute("5");
        RenameTo(vm, "Movies");

        Restore(vm, 32);

        Names(path).Should().Equal("Movies");
        Saved(path, "Movies").IntroFromStart.Should().Be(Sec(32));
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R140-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R140_S1_ARunOfMoves_KeepsOneVersion_TheCutItStartedFrom()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), Sec(90)));

        vm.NudgeIntroCommand.Execute("5");
        vm.NudgeIntroCommand.Execute("5");
        vm.NudgeIntroCommand.Execute("1");

        Saved(path, "Series").IntroFromStart.Should().Be(Sec(43));
        Intros(path).Should().Equal(32);
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R140-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R140_F1_TwoEdits_AreTwoRuns()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), null));
        vm.NudgeIntroCommand.Execute("5");
        vm.EndProfileEditCommand.Execute(null);
        vm.EditProfileCommand.Execute(null);

        vm.NudgeIntroCommand.Execute("5");

        Intros(path).Should().Equal(37, 32);
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R141-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R141_S1_ASaveOverTheName_AndARenameWithAnotherCut_KeepTheOldCut()
    {
        var path = SettingsFile();
        var settings = new AppSettings(path);
        settings.SaveProfile(new CutProfile("Series", Sec(32), null));

        settings.SaveProfile(new CutProfile("series", Sec(37), null));
        settings.RenameProfile("series", new CutProfile("Movies", Sec(40), null));

        Intros(path, "Movies").Should().Equal(37, 32);
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R141-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R141_F1_ASaveThatLeavesTheCut_KeepsNothing()
    {
        var path = SettingsFile();
        var settings = new AppSettings(path);
        settings.SaveProfile(new CutProfile("Series", Sec(32), Sec(90)));

        settings.SaveProfile(new CutProfile("Series", Sec(32), Sec(90), @"C:\pics\new.png"));
        settings.RenameProfile("Series", new CutProfile("Movies", Sec(32), Sec(90)));
        settings.MoveProfile("Movies", 0);

        Intros(path, "Movies").Should().BeEmpty();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R142-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R142_S1_ACutReplacedAgain_IsHeldOnce_AtTheFront()
    {
        var path = SettingsFile();
        var settings = new AppSettings(path);
        foreach (var intro in new[] { 32, 40, 32, 40 })
        {
            settings.SaveProfile(new CutProfile("Series", Sec(intro), null));
        }

        Intros(path).Should().Equal(32, 40);
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R142-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R142_F1_ADeletedProfilesHistory_IsGone()
    {
        var path = SettingsFile();
        var settings = new AppSettings(path);
        settings.SaveProfile(new CutProfile("Series", Sec(32), null));
        settings.SaveProfile(new CutProfile("Series", Sec(37), null));

        settings.DeleteProfile("Series");
        settings.SaveProfile(new CutProfile("Series", Sec(50), null));

        Intros(path).Should().BeEmpty();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R142-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R142_B1_TheTwentyFirstDifferentCut_DropsTheOldest()
    {
        var path = SettingsFile();
        var settings = new AppSettings(path);
        for (var intro = 1; intro <= 22; intro++)
        {
            settings.SaveProfile(new CutProfile("Series", Sec(intro), null));
        }

        Intros(path).Should().Equal(Enumerable.Range(2, 20).Reverse().Select(i => (double)i), "1 was the oldest and 22 is the cut now");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R143-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R143_S1_TheHistoryGoesWithItsProfile_ThroughARenameAndAReorder()
    {
        var path = SettingsFile();
        var settings = new AppSettings(path);
        settings.SaveProfile(new CutProfile("First", Sec(1), null));
        settings.SaveProfile(new CutProfile("Series", Sec(32), null));
        settings.SaveProfile(new CutProfile("Series", Sec(37), null));

        settings.RenameProfile("Series", new CutProfile("Movies", Sec(37), null));
        settings.MoveProfile("Movies", 0);

        Intros(path, "Movies").Should().Equal(32);
        Intros(path, "First").Should().BeEmpty();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R143-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R143_F1_ABackupCarriesNoHistory()
    {
        var settings = new AppSettings(SettingsFile());
        settings.SaveProfile(new CutProfile("Series", Sec(32), null));
        settings.SaveProfile(new CutProfile("Series", Sec(37), null));
        var dest = Path.Combine(_dir, "backup.json");

        ProfileBackup.Export(settings.CutProfiles, dest);
        var into = new AppSettings(SettingsFile("into.json"));
        ProfileBackup.Apply(
            ProfileBackup.Plan(dest, into.CutProfiles), into, new ProfileThumbnailStore(Path.Combine(_dir, "into-store")), includeColliding: true);

        into.CutProfiles.Should().ContainSingle("precondition: the profile arrived");
        into.ProfileHistory("Series").Should().BeEmpty();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R144-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R144_S1_TheListLeavesOutTheCutTheProfileHasNow()
    {
        var (settings, vm, _) = EditScenario("Series", new CutProfile("Series", Sec(32), null));

        vm.NudgeIntroCommand.Execute("5");
        vm.NudgeIntroCommand.Execute("-5");

        settings.ProfileHistory("Series").Should().ContainSingle("the start is kept");
        vm.EditedProfileVersions.Should().BeEmpty();
        vm.ProfileHistoryLabel.Should().Be("History");
        vm.HasProfileVersions.Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R144-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R144_F1_ACutTheProfileHas_CannotBeRestored()
    {
        var (settings, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), null));
        vm.NudgeIntroCommand.Execute("5");
        vm.NudgeIntroCommand.Execute("-5");
        var same = settings.ProfileHistory("Series").Single();
        NothingMayBeWritten(path);

        vm.RestoreProfileVersionCommand.CanExecute(same).Should().BeFalse();
        vm.RestoreProfileVersionCommand.Execute(same);

        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R144-B1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R144_B1_AFullHistoryThatHoldsTheCurrentCut_ListsNineteen()
    {
        var path = SettingsFile();
        var seed = new AppSettings(path);
        for (var intro = 1; intro <= 21; intro++)
        {
            seed.SaveProfile(new CutProfile("Series", Sec(intro), null));
        }

        var vm = NewVm(new AppSettings(path));
        vm.SelectedProfile = vm.Profiles.Single();
        vm.EditProfileCommand.Execute(null);

        vm.NudgeIntroCommand.Execute("5");
        vm.NudgeIntroCommand.Execute("-5");

        Intros(path).Should().HaveCount(20, "the cut the edit started from is held");
        vm.EditedProfileVersions.Should().HaveCount(19, "and left out of the list, being the cut the profile has");
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R145-S1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R145_S1_ARestore_CanBeUndoneByRestoringTheCutItReplaced()
    {
        var (_, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), null));
        vm.NudgeIntroCommand.Execute("5");

        Restore(vm, 32);
        Restore(vm, 37);

        Saved(path, "Series").IntroFromStart.Should().Be(Sec(37));
        Intros(path).Should().Equal(32, 37);
    }

    [Fact]
    [Trait("case", "SC-cut-profiles-R145-F1")]
    [Trait("serves-spec", "SPEC-007")]
    public void SC_cut_profiles_R145_F1_WithNoEditOpen_ARestoreIsDisabled_AndAnExecuteWritesNothing()
    {
        var (settings, vm, path) = EditScenario("Series", new CutProfile("Series", Sec(32), null));
        vm.NudgeIntroCommand.Execute("5");
        var version = settings.ProfileHistory("Series").Single();
        vm.EndProfileEditCommand.Execute(null);
        NothingMayBeWritten(path);

        vm.RestoreProfileVersionCommand.CanExecute(version).Should().BeFalse();
        vm.RestoreProfileVersionCommand.Execute(version);

        File.Exists(path).Should().BeFalse();
    }
}
