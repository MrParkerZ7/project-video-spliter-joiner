using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FluentAssertions;
using VideoSplitJoiner.App.Settings;
using VideoSplitJoiner.Core.Profiles;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-147 (SPEC-007) — profiles you can actually keep: export to one file, import anywhere.
///
/// <para><b>Why one file with images inline.</b> A profile lives across two roots — the profile in Roaming
/// <c>%APPDATA%</c>, its picture in Local <c>%LOCALAPPDATA%</c>. Back up "your settings" and the profiles
/// survive with a <c>ThumbnailPath</c> pointing at a folder that does not exist on the new machine, so
/// every picture is silently gone. The backup carries the images inline so one file is the whole story
/// (ADR-0021).</para>
///
/// <para>The load-bearing tests here are the destructive ones: a corrupt file must change NOTHING, and an
/// import must never be able to cost someone the profiles they already had. "Restore" being the most
/// dangerous button in the app would be an unusually cruel bug.</para>
/// </summary>
public sealed class ProfileBackupTests : IDisposable
{
    private readonly string _dir;

    public ProfileBackupTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsj-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    private string Path_(string name) => Path.Combine(_dir, name);

    private string MakeImage(string name, string content = "picture-bytes")
    {
        var p = Path_(name);
        File.WriteAllText(p, content);
        return p;
    }

    private ProfileThumbnailStore NewStore() =>
        new(Path.Combine(_dir, "store-" + Guid.NewGuid().ToString("N")));

    private static CutProfile Profile(string name, double intro = 5, double? outro = null, string? thumb = null) =>
        new(name, TimeSpan.FromSeconds(intro), outro is { } o ? TimeSpan.FromSeconds(o) : null, thumb);

    // ---- Export -----------------------------------------------------------------------------------

    // ---- T-316: the user's order travels with a backup ---------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ABackupMadeAfterAMove_RestoresTheSameOrder_IntoAnEmptyInstall()
    {
        var from = new AppSettings(Path_("from.json"));
        foreach (var name in new[] { "A", "B", "C" })
        {
            from.SaveProfile(Profile(name));
        }

        from.MoveProfile("C", 0);
        var dest = Path_("order.json");
        ProfileBackup.Export(from.CutProfiles, dest);

        var into = new AppSettings(Path_("into.json"));
        ProfileBackup.Apply(ProfileBackup.Plan(dest, into.CutProfiles), into, NewStore(), includeColliding: false);

        new AppSettings(Path_("into.json")).CutProfiles.Select(p => p.Name).Should().Equal("C", "A", "B");
    }

    /// <summary>A restore onto profiles already there keeps their places: the new ones go after them.</summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ARestoreOntoAUsersOrder_AppendsTheNewOnes_AndOverwritesACollisionInPlace()
    {
        var dest = Path_("mix.json");
        ProfileBackup.Export(new[] { Profile("New", 1), Profile("A", 99) }, dest);

        var into = new AppSettings(Path_("into.json"));
        foreach (var name in new[] { "A", "B", "C" })
        {
            into.SaveProfile(Profile(name));
        }

        into.MoveProfile("A", 1); // B, A, C
        ProfileBackup.Apply(ProfileBackup.Plan(dest, into.CutProfiles), into, NewStore(), includeColliding: true);

        into.CutProfiles.Select(p => p.Name).Should().Equal("B", "A", "C", "New");
        into.CutProfiles[1].IntroFromStart.Should().Be(TimeSpan.FromSeconds(99), "the collision was overwritten where it stood");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ExportWritesEveryProfile_WithItsImageInline()
    {
        var img = MakeImage("a.png", "AAA");
        var dest = Path_("backup.json");

        var (profiles, images) = ProfileBackup.Export(
            new[] { Profile("Anime OP", 90, 30, img), Profile("No picture", 12) }, dest);

        profiles.Should().Be(2);
        images.Should().Be(1);

        var json = File.ReadAllText(dest);
        json.Should().Contain("Anime OP").And.Contain("No picture");
        json.Should().Contain(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("AAA")),
            "the picture travels IN the file — a path would not survive the trip to another machine");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AProfileWhoseImageIsMissing_IsStillExported_JustWithoutIt()
    {
        var dest = Path_("backup.json");

        var (profiles, images) = ProfileBackup.Export(
            new[] { Profile("Ghost", 5, null, Path_("does-not-exist.png")) }, dest);

        profiles.Should().Be(1, "losing a profile because its picture went missing would be a poor trade");
        images.Should().Be(0);
    }

    // ---- Round trip -------------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AProfileSurvivesAFullRoundTrip_PictureIncluded()
    {
        var dest = Path_("backup.json");
        ProfileBackup.Export(new[] { Profile("Anime OP", 90, 30, MakeImage("a.png", "PIC")) }, dest);

        // A machine where neither the profile nor its picture exists.
        var settings = new FakeSettings();
        var store = NewStore();

        var plan = ProfileBackup.Plan(dest, settings.CutProfiles);
        plan.Failed.Should().BeFalse();
        plan.New.Should().ContainSingle().Which.Name.Should().Be("Anime OP");

        var (written, restored) = ProfileBackup.Apply(plan, settings, store, includeColliding: false);

        written.Should().Be(1);
        restored.Should().Be(1);

        var landed = settings.CutProfiles.Single();
        landed.IntroFromStart.Should().Be(TimeSpan.FromSeconds(90));
        landed.OutroFromEnd.Should().Be(TimeSpan.FromSeconds(30));
        landed.ThumbnailPath.Should().NotBeNullOrWhiteSpace("the picture is restored, not just remembered");
        File.Exists(landed.ThumbnailPath!).Should().BeTrue();
        File.ReadAllText(landed.ThumbnailPath!).Should().Be("PIC", "and it is the SAME picture, byte for byte");
    }

    /// <summary>
    /// T-172 — pictures are now stored 640px wide, and a backup inlines each one as base64 (I81). The round trip
    /// must still be byte-exact at that size, and the size of the backup is NAMED here, so a regression in bulk —
    /// an uncapped 1920px store, say — shows up as a number rather than as a slow export nobody measures.
    /// </summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void APictureAtTheStoredWidth_SurvivesARoundTrip_AndTheBackupSizeIsNamed()
    {
        // The picture a 1080p upload becomes in the store: shrunk to the app's stored width by the real normalizer,
        // so if that width ever grows, this backup grows with it and the bound below says so.
        var source = Path_("frame-1080p.png");
        WritePicture(source, 1920, 1080);
        var picture = VideoSplitJoiner.App.Io.ImageNormalizer.ShrinkToWidth(
            source, VideoSplitJoiner.App.ViewModels.BulkCutViewModel.ProfileThumbnailWidth)!;
        picture.Should().NotBeNull("precondition: a 1920px upload is shrunk to the stored width");
        var original = File.ReadAllBytes(picture);
        var dest = Path_("backup.json");

        ProfileBackup.Export(new[] { Profile("Anime OP", 90, 30, picture) }, dest);

        var settings = new FakeSettings();
        var plan = ProfileBackup.Plan(dest, settings.CutProfiles);
        ProfileBackup.Apply(plan, settings, NewStore(), includeColliding: false);

        var landed = settings.CutProfiles.Single().ThumbnailPath!;
        File.ReadAllBytes(landed).Should().Equal(original, "a 640px picture comes back byte for byte");

        // base64 is 4/3 of the picture, each character written as itself (T-178). Anything past that plus a little
        // JSON is not the picture.
        var backupBytes = new FileInfo(dest).Length;
        var budget = (original.Length + 2) / 3 * 4 + 4_096;
        File.ReadAllText(dest).Should().Contain(Convert.ToBase64String(original), "the picture is written unescaped");
        backupBytes.Should().BeLessThan(
            budget,
            $"a {original.Length:N0}-byte 640px picture made a {backupBytes:N0}-byte backup; " +
            "the backup must carry the picture and little else");
        backupBytes.Should().BeLessThan(
            120_000,
            $"one profile with a 640px picture backs up in {backupBytes:N0} bytes. T-172 measured an 11-profile " +
            "backup at ~0.23-1.1MB for 640px pictures; a stored width raised again (1920px is ~9x the bytes) " +
            "lands far past this bound");
    }

    /// <summary>
    /// T-178 — the backup's encoder escapes only what JSON requires. These are the characters where a looser encoder
    /// would show: what it must still escape, a line separator, and a character outside the BMP.
    /// </summary>
    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData("say \"cheese\"")]
    [InlineData("back\\slash \\u002B")]
    [InlineData("tab\there\nnew line")]
    [InlineData("line\u2028separator")]
    [InlineData("film 🎬 ตอน 1")]
    public void ANameJsonMustTreatWithCare_ComesBackUnchanged(string name)
    {
        var dest = Path_("backup.json");

        ProfileBackup.Export(new[] { Profile(name) }, dest);

        ProfileBackup.Plan(dest, Array.Empty<CutProfile>()).New.Should().ContainSingle()
            .Which.Name.Should().Be(name);
    }

    private static void WritePicture(string path, int width, int height)
    {
        // Smooth gradients with a little texture — closer to a video frame than flat colour or pure noise.
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                pixels[i] = (byte)(x * 255 / width);
                pixels[i + 1] = (byte)(y * 255 / height);
                pixels[i + 2] = (byte)(((x / 8) ^ (y / 8)) % 64 + 96);
                pixels[i + 3] = 255;
            }
        }

        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(
            width, height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, stride);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    // ---- The destructive cases --------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Theory]
    [InlineData("")]
    [InlineData("not json at all")]
    [InlineData("{ \"version\": 1, \"profiles\":")]           // truncated
    [InlineData("{ \"version\": 1 }")]                        // no profiles key
    public void ACorruptOrTruncatedFile_ChangesNothing(string content)
    {
        var path = Path_("bad.json");
        File.WriteAllText(path, content);

        var settings = new FakeSettings();
        settings.SaveProfile(Profile("Keep me", 7));

        var plan = ProfileBackup.Plan(path, settings.CutProfiles);

        plan.Failed.Should().BeTrue("a half-applied restore is worse than a refused one");
        plan.Error.Should().NotBeNullOrWhiteSpace("and the user is told why, not left guessing");

        // The invariant the safety actually rests on. Apply() also refuses a failed plan outright, but
        // that guard is defence in depth - it is THIS that makes a failed import a no-op, and if Plan
        // ever started returning partially-filled lists beside an Error, the guard would silently become
        // the only thing standing between a corrupt file and someone's profiles.
        plan.New.Should().BeEmpty("a failed plan proposes nothing");
        plan.Colliding.Should().BeEmpty();
        plan.Images.Should().BeEmpty();

        ProfileBackup.Apply(plan, settings, NewStore(), includeColliding: true);

        settings.CutProfiles.Should().ContainSingle().Which.Name.Should().Be(
            "Keep me", "the profiles already there are untouched by a failed import");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ABackupFromANewerVersion_IsRefused_NotGuessedAt()
    {
        var path = Path_("future.json");
        File.WriteAllText(path, "{ \"version\": 999, \"profiles\": [] }");

        var plan = ProfileBackup.Plan(path, Array.Empty<CutProfile>());

        plan.Failed.Should().BeTrue();
        plan.Error.Should().Contain("newer", "guessing at a future format is how data gets mangled");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ACorruptImage_CostsThePicture_NeverTheProfile()
    {
        var path = Path_("badimg.json");
        File.WriteAllText(path,
            "{ \"version\": 1, \"profiles\": [ { \"name\": \"A\", \"introSeconds\": 5, " +
            "\"imageBase64\": \"!!!not-base64!!!\", \"imageExtension\": \".png\" } ] }");

        var plan = ProfileBackup.Plan(path, Array.Empty<CutProfile>());

        plan.Failed.Should().BeFalse();
        plan.New.Should().ContainSingle().Which.Name.Should().Be("A");
        plan.Images.Should().NotContainKey("A", "the picture is dropped; the profile is not");
    }

    // ---- Collisions are the user's call ------------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ANameCollision_IsReportedSeparately_NotAppliedSilently()
    {
        var dest = Path_("backup.json");
        ProfileBackup.Export(new[] { Profile("Anime OP", 99), Profile("Brand new", 12) }, dest);

        var settings = new FakeSettings();
        settings.SaveProfile(Profile("Anime OP", 5));   // theirs, different value

        var plan = ProfileBackup.Plan(dest, settings.CutProfiles);

        plan.New.Should().ContainSingle().Which.Name.Should().Be("Brand new");
        plan.Colliding.Should().ContainSingle().Which.Name.Should().Be("Anime OP");

        // Declining collisions leaves the existing one exactly as it was.
        ProfileBackup.Apply(plan, settings, NewStore(), includeColliding: false);

        settings.CutProfiles.Single(p => p.Name == "Anime OP").IntroFromStart.Should().Be(
            TimeSpan.FromSeconds(5), "an import must never overwrite without being told to");
        settings.CutProfiles.Should().HaveCount(2, "the non-colliding one still arrives");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AcceptingCollisions_Overwrites_BecauseTheUserSaidSo()
    {
        var dest = Path_("backup.json");
        ProfileBackup.Export(new[] { Profile("Anime OP", 99) }, dest);

        var settings = new FakeSettings();
        settings.SaveProfile(Profile("Anime OP", 5));

        var plan = ProfileBackup.Plan(dest, settings.CutProfiles);
        ProfileBackup.Apply(plan, settings, NewStore(), includeColliding: true);

        settings.CutProfiles.Single().IntroFromStart.Should().Be(TimeSpan.FromSeconds(99));
    }

    // ---- T-333: a restore keeps the cut it replaces; a backup holds no history ----------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AnAcceptedOverwrite_KeepsTheReplacedCut_AndADeclinedOneKeepsNothing()
    {
        var dest = Path_("history-backup.json");
        ProfileBackup.Export(new[] { Profile("Anime OP", 99, 12) }, dest);
        var settings = new AppSettings(Path_("history.json"));
        settings.SaveProfile(Profile("anime op", 5));

        ProfileBackup.Apply(ProfileBackup.Plan(dest, settings.CutProfiles), settings, NewStore(), includeColliding: false);
        settings.ProfileHistory("Anime OP").Should().BeEmpty("a declined overwrite replaces nothing");

        ProfileBackup.Apply(ProfileBackup.Plan(dest, settings.CutProfiles), settings, NewStore(), includeColliding: true);

        var reloaded = new AppSettings(Path_("history.json"));
        reloaded.CutProfiles.Single().Name.Should().Be("Anime OP", "the restore re-cased it");
        var version = reloaded.ProfileHistory("Anime OP").Single();
        version.IntroFromStart.Should().Be(TimeSpan.FromSeconds(5));
        version.OutroFromEnd.Should().BeNull();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AnExport_HoldsNoHistory()
    {
        var settings = new AppSettings(Path_("source.json"));
        settings.SaveProfile(Profile("Series", 5));
        settings.SaveProfile(Profile("Series", 9));
        settings.ProfileHistory("Series").Should().ContainSingle("precondition: there is a history to leave out");
        var dest = Path_("no-history.json");

        ProfileBackup.Export(settings.CutProfiles, dest);

        File.ReadAllText(dest).Should().NotContain("history").And.Contain("\"version\": 1");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ANamelessOrInvalidRow_IsSkipped_NotForcedIn()
    {
        var path = Path_("odd.json");
        File.WriteAllText(path,
            "{ \"version\": 1, \"profiles\": [ { \"name\": \"  \", \"introSeconds\": 5 }, " +
            "{ \"name\": \"Fine\", \"introSeconds\": 5 } ] }");

        var plan = ProfileBackup.Plan(path, Array.Empty<CutProfile>());

        plan.Failed.Should().BeFalse("one bad row does not condemn the file");
        plan.New.Should().ContainSingle().Which.Name.Should().Be("Fine");
    }

    // ---- Performance --------------------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void PlanningReadsTheFileOnce_AndChangesNothingOnDisk()
    {
        var dest = Path_("backup.json");
        ProfileBackup.Export(new[] { Profile("A", 5, null, MakeImage("a.png")) }, dest);
        var stamp = File.GetLastWriteTimeUtc(dest);
        var settings = new FakeSettings();

        for (var i = 0; i < 5; i++)
        {
            ProfileBackup.Plan(dest, settings.CutProfiles).Failed.Should().BeFalse();
        }

        File.GetLastWriteTimeUtc(dest).Should().Be(stamp, "planning is a read — it must not touch the file");
        settings.CutProfiles.Should().BeEmpty("and it must not apply anything either");
    }

    /// <summary>
    /// SPEC-007 I12, I81 (T-271) — a restore reproduces the profile to the tick. A backup stores offsets as seconds
    /// (a double); 0.043 s comes back as 429,999 ticks from a reader that truncates instead of rounding.
    /// </summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ARestoreReproducesTheOffsetsToTheTick_AndANoOutroProfileStaysNoOutro()
    {
        var dest = Path_("backup.json");
        var both = new CutProfile("Ms", TimeSpan.FromTicks(430_000), TimeSpan.FromTicks(510_000)); // 0.043 s and 0.051 s
        var introOnly = new CutProfile("Intro only", TimeSpan.FromTicks(430_000), null);
        ProfileBackup.Export(new[] { both, introOnly }, dest);

        var settingsFile = Path_("settings.json");
        var settings = new AppSettings(settingsFile);
        var plan = ProfileBackup.Plan(dest, settings.CutProfiles);
        plan.Failed.Should().BeFalse();
        ProfileBackup.Apply(plan, settings, NewStore(), includeColliding: false);

        var restored = new AppSettings(settingsFile).CutProfiles;
        restored.Should().Equal(new[] { both, introOnly }, "a restore reproduces each profile, to the tick, in order");
        restored[0].IntroFromStart.Ticks.Should().Be(430_000);
        restored[0].OutroFromEnd!.Value.Ticks.Should().Be(510_000);
        restored[1].OutroFromEnd.Should().BeNull("a no-outro profile stays no-outro through a backup");
    }

    /// <summary>
    /// T-271 — the top of <see cref="TimeSpan"/>'s range through a backup. Written against the truncating reader,
    /// before T-271, to pin what the plan did with <c>TimeSpan.MaxValue</c>, so rounding cannot change it.
    /// </summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AProfileAtTheTopOfTheTimeSpanRange_IsPlannedAsItAlwaysWas()
    {
        var dest = Path_("backup.json");
        ProfileBackup.Export(new[] { new CutProfile("Max", TimeSpan.MaxValue, TimeSpan.MaxValue) }, dest);

        var plan = ProfileBackup.Plan(dest, Array.Empty<CutProfile>());

        plan.Failed.Should().BeFalse();
        plan.New.Should().ContainSingle("the row is planned, as it was before T-271");
        plan.New[0].IntroFromStart.Should().Be(TimeSpan.MaxValue);
        plan.New[0].OutroFromEnd.Should().Be(TimeSpan.MaxValue);
    }

    /// <summary>
    /// SPEC-007 I86 (T-271) — an OUTRO too large for any <see cref="TimeSpan"/> skips its row, as an oversized intro does
    /// (<c>SC-cut-profiles-R86-F1</c>), and never imports as a profile with no outro or a zero one. The reader used to
    /// throw on it and skip the row; the rounding reader refuses it and skips the row the same way.
    /// </summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ARowWhoseOutroOverflows_IsSkipped_AndItsSiblingIsPlanned()
    {
        var backup = Path_("backup.json");
        File.WriteAllText(backup, """{"version":1,"profiles":[{"name":"Huge","introSeconds":5,"outroSeconds":1e300},{"name":"Fine","introSeconds":5}]}""");

        var plan = ProfileBackup.Plan(backup, Array.Empty<CutProfile>());

        plan.Failed.Should().BeFalse("one bad row does not condemn the file");
        plan.New.Select(p => p.Name).Should().Equal(new[] { "Fine" }, "the row whose outro overflows is skipped, not imported without it");
    }

    /// <summary>
    /// T-271 — a backup offset one double above <c>TimeSpan.MaxValue.TotalSeconds</c> still multiplies to exactly 2^63
    /// ticks. The old reader planned it as <see cref="TimeSpan.MaxValue"/>, and so does the rounding one: the row is not
    /// skipped (one step further up, the old reader threw and the row was skipped, as it still is).
    /// </summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ABackupOffsetJustAboveTheLargestTimeSpansSeconds_IsStillPlannedAsTheLargest()
    {
        var seconds = Math.BitIncrement(TimeSpan.MaxValue.TotalSeconds).ToString("R", CultureInfo.InvariantCulture);
        var backup = Path_("backup.json");
        File.WriteAllText(backup, "{\"version\":1,\"profiles\":[{\"name\":\"Top\",\"introSeconds\":" + seconds + "}]}");

        var plan = ProfileBackup.Plan(backup, Array.Empty<CutProfile>());

        plan.New.Should().ContainSingle("the row is planned, as it was before T-271")
            .Which.IntroFromStart.Should().Be(TimeSpan.MaxValue);
    }

    // ---- T-274 (SPEC-007 I86): a negative offset skips the row, it is never clamped to 0 ----------

    private ProfileBackup.ImportPlan PlanOf(string json)
    {
        var backup = Path_("backup-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(backup, json);
        return ProfileBackup.Plan(backup, Array.Empty<CutProfile>());
    }

    /// <summary>T-274 (owner 2026-12-04, SPEC-007 fork 2, reading a): a row with a negative intro and outro is skipped, its sibling is planned.</summary>
    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ARowWithANegativeIntroAndOutro_IsSkipped_AndItsSiblingIsPlanned()
    {
        var plan = PlanOf("""{"version":1,"profiles":[{"name":"Neg","introSeconds":-5,"outroSeconds":-2},{"name":"Fine","introSeconds":5}]}""");

        plan.Failed.Should().BeFalse("one bad row does not condemn the file");
        plan.New.Select(p => p.Name).Should().Equal(new[] { "Fine" });
        plan.Colliding.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ARowWithAValidIntroAndANegativeOutro_IsSkipped()
    {
        var plan = PlanOf("""{"version":1,"profiles":[{"name":"NegOutro","introSeconds":5,"outroSeconds":-2},{"name":"Fine","introSeconds":5}]}""");

        plan.New.Select(p => p.Name).Should().Equal(new[] { "Fine" }, "a negative outro is not clamped to 0 (it would keep nothing)");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ARowWithANegativeIntroAndNoOutro_IsSkipped()
    {
        var plan = PlanOf("""{"version":1,"profiles":[{"name":"NegIntro","introSeconds":-5},{"name":"Fine","introSeconds":5}]}""");

        plan.New.Select(p => p.Name).Should().Equal(new[] { "Fine" }, "a negative intro is not clamped to 0");
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void ZeroOffsets_AreNotNegative_AndAreStillPlanned()
    {
        var plan = PlanOf("""{"version":1,"profiles":[{"name":"Zero","introSeconds":0,"outroSeconds":0}]}""");

        var profile = plan.New.Should().ContainSingle().Which;
        profile.IntroFromStart.Should().Be(TimeSpan.Zero);
        profile.OutroFromEnd.Should().Be(TimeSpan.Zero);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AnAbsentOutro_IsNull_NotNegative()
    {
        var plan = PlanOf("""{"version":1,"profiles":[{"name":"NoOutro","introSeconds":5}]}""");

        plan.New.Should().ContainSingle().Which.OutroFromEnd.Should().BeNull();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void NegativeZero_IsZero_NotNegative_ForBothOffsets()
    {
        var plan = PlanOf("""{"version":1,"profiles":[{"name":"NegZero","introSeconds":-0.0,"outroSeconds":-0.0}]}""");

        var profile = plan.New.Should().ContainSingle("-0.0 is not < 0").Which;
        profile.IntroFromStart.Should().Be(TimeSpan.Zero);
        profile.OutroFromEnd.Should().Be(TimeSpan.Zero);
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void AFileOfOnlyNegativeRows_PlansNothing_AndApplyingItWritesNothing()
    {
        var plan = PlanOf("""{"version":1,"profiles":[{"name":"A","introSeconds":-1},{"name":"B","introSeconds":5,"outroSeconds":-1}]}""");

        plan.Failed.Should().BeFalse();
        plan.New.Should().BeEmpty();
        plan.Colliding.Should().BeEmpty();
        plan.Total.Should().Be(0);

        var settings = new AppSettings(Path_("settings.json"));
        var (written, restored) = ProfileBackup.Apply(plan, settings, NewStore(), includeColliding: true);

        written.Should().Be(0);
        restored.Should().Be(0);
        settings.CutProfiles.Should().BeEmpty();
    }

    [Trait("serves-spec", "SPEC-007")]
    [Fact]
    public void PlanningANegativeRowFile_WritesNothingOnDisk()
    {
        var backup = Path_("neg.json");
        File.WriteAllText(backup, """{"version":1,"profiles":[{"name":"Neg","introSeconds":-5}]}""");
        var before = File.ReadAllBytes(backup);
        var filesBefore = Directory.GetFileSystemEntries(_dir).Length;

        ProfileBackup.Plan(backup, Array.Empty<CutProfile>());

        File.ReadAllBytes(backup).Should().Equal(before);
        Directory.GetFileSystemEntries(_dir).Length.Should().Be(filesBefore);
    }
}
