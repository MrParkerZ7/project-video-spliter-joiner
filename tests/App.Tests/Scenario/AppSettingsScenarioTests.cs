using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using FluentAssertions;
using VideoSplitJoiner.App.Settings;
using VideoSplitJoiner.Core.Profiles;
using Xunit;

namespace VideoSplitJoiner.App.Tests.Scenario;

/// <summary>
/// G-060 / T-260 — the settings store's remaining rule cases (SPEC-009) at the scenario layer: the real
/// <see cref="AppSettings"/> driven through its public constructor and setters over a real temp file, each value
/// written by one instance and read back by a NEW one (a reload is always a fresh <see cref="AppSettings"/> over the
/// same path). A hand-written file is written with <see cref="File.WriteAllText(string, string)"/> before the instance
/// is built. Nothing is faked: no process boundary is crossed.
///
/// <para>One test per case line of the ticket; each carries <c>[Trait("case", id)]</c> and
/// <c>[Trait("serves-spec", "SPEC-009")]</c>, and its method name starts with the case id (<c>-</c> as <c>_</c>).
/// Nothing reads a clock: a write is detected by deleting the settings file and checking whether it comes back (the
/// technique of <c>AppSettingsTests.Setter_ReassigningSameValue_DoesNotRewriteTheFile</c>), never by a timestamp or a
/// sleep. The property cases draw from one <c>new Random(20261110)</c>, in the order the case states. Doubles are
/// compared with <c>==</c> on purpose: the store must hand back the exact value it was given, or the exact clamp bound.</para>
///
/// <para>Every instance is built over an explicit path under one fresh <c>vsj-sc-settings-&lt;guid&gt;</c> folder,
/// deleted in <see cref="Dispose"/>: the user's real settings file is never touched. Key names are the file's own:
/// camelCase for the older keys, PascalCase for the preference flags.</para>
/// </summary>
public sealed class AppSettingsScenarioTests : IDisposable
{
    private const string NotJson = "{ not json at all";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "vsj-sc-settings-" + Guid.NewGuid().ToString("N"));

    public AppSettingsScenarioTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    // ---- helpers ----------------------------------------------------------------------------------

    private string PathOf(string name = "settings.json") => Path.Combine(_dir, name);

    /// <summary>Writes a hand-made settings file and returns its path.</summary>
    private string Written(string content, string name = "settings.json")
    {
        var path = PathOf(name);
        File.WriteAllText(path, content);
        return path;
    }

    private static TimeSpan Sec(double seconds) => TimeSpan.FromSeconds(seconds);

    private static void SetFlag(AppSettings settings, string key, bool? value) =>
        typeof(AppSettings).GetProperty(key)!.SetValue(settings, value);

    private static bool? GetFlag(AppSettings settings, string key) =>
        (bool?)typeof(AppSettings).GetProperty(key)!.GetValue(settings);

    /// <summary>The six destructive keys, in the order SPEC-009 I27 lists them.</summary>
    private static readonly string[] SixKeys =
    {
        "BulkAutoDeleteOriginals", "BulkAutoEmptyRecycleBin", "BulkOverwrite", "BulkReplaceOriginals",
        "SplitAutoDeleteSource", "SplitAutoEmptyRecycleBin",
    };

    // ---- SPEC-009 I2 .. I7: the file, its path, its shape and its failure modes -------------------

    [Fact]
    [Trait("case", "SC-settings-R2-S1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R2_S1_ThePathIsUsedVerbatim_AndTheFileAtItIsLoadedDuringConstruction()
    {
        // Beyond the case line (which fixes only FilePath): R2's other half, "loads it". The file below is the one the un-normalized path reaches
        // (Windows collapses Sub\.. lexically, though Sub does not exist).
        File.WriteAllText(PathOf(), """{"lastInputDir":"D:\\in"}""");
        var path = Path.Combine(_dir, "Sub", "..", "settings.json");  // not normalized

        var settings = new AppSettings(path);

        settings.FilePath.Should().Be(path, "the same string, ordinal: not normalized, not resolved");
        settings.LastInputDir.Should().Be(@"D:\in", "construction loads the file at that path");
    }

    [Fact]
    [Trait("case", "SC-settings-R4-S1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R4_S1_TheFileIsIndented_AndEveryNullKeyIsOmitted()
    {
        var path = PathOf();

        new AppSettings(path).LayoutMode = LayoutMode.Vertical;

        File.ReadAllLines(path).Should().Equal(
            "{", "  \"layoutMode\": \"Vertical\"", "}");
    }

    [Fact]
    [Trait("case", "SC-settings-R5-S1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R5_S1_AMissingFile_LeavesEveryValueAtItsDefault_AndThrowsNothing()
    {
        var path = PathOf();
        File.Exists(path).Should().BeFalse("precondition: there is no file");

        AppSettings? settings = null;
        Action act = () => settings = new AppSettings(path);

        act.Should().NotThrow();
        settings!.LastInputDir.Should().BeNull();
        settings.LastOutputDir.Should().BeNull();
        settings.LayoutMode.Should().Be(LayoutMode.Horizontal);
        settings.HorizontalSplitRatio.Should().BeNull();
        settings.VerticalSplitRatio.Should().BeNull();
        settings.BulkHorizontalSplitRatio.Should().BeNull();
        settings.BulkVerticalSplitRatio.Should().BeNull();
        settings.CutProfiles.Should().BeEmpty();
        settings.LastTab.Should().BeNull();
        settings.BulkAutoDeleteOriginals.Should().BeNull();
        settings.BulkAutoEmptyRecycleBin.Should().BeNull();
        settings.BulkAutoClearAfterRun.Should().BeNull();
        settings.BulkOverwrite.Should().BeNull();
        settings.BulkExactCut.Should().BeNull();
        settings.BulkReplaceOriginals.Should().BeNull();
        settings.SplitAutoDeleteSource.Should().BeNull();
        settings.SplitAutoEmptyRecycleBin.Should().BeNull();
        settings.BulkProfilesExpanded.Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-settings-R6-F1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R6_F1_AWhitespaceOnlyFile_LeavesTheDefaults_AndThrowsNothing()
    {
        var path = Written("  \r\n\t  ");

        AppSettings? settings = null;
        Action act = () => settings = new AppSettings(path);

        act.Should().NotThrow();
        settings!.LastInputDir.Should().BeNull();
        settings.LayoutMode.Should().Be(LayoutMode.Horizontal);
        settings.CutProfiles.Should().BeEmpty();
    }

    [Fact]
    [Trait("case", "SC-settings-R7-F1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R7_F1_OneValueOfTheWrongType_ResetsTheWholeStore_NotOnlyItsKey()
    {
        var path = Written("""{"lastInputDir":"D:\\in","layoutMode":"Vertical","horizontalSplitRatio":"abc"}""");

        AppSettings? settings = null;
        Action act = () => settings = new AppSettings(path);

        act.Should().NotThrow();
        settings!.LastInputDir.Should().BeNull("the valid sibling is lost too: the whole store is reset");
        settings.LayoutMode.Should().Be(LayoutMode.Horizontal);
        settings.HorizontalSplitRatio.Should().BeNull();
    }

    // ---- SPEC-009 I9 .. I15: folders, the two Split-screen ratios, the layout mode, no-rewrite ----

    [Fact]
    [Trait("case", "SC-settings-R9-F1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R9_F1_AWhitespaceOutputFolder_ReloadsAsNull()
    {
        var path = PathOf();

        new AppSettings(path).LastOutputDir = "   ";
        File.ReadAllText(path).Should().Contain("\"lastOutputDir\": \"   \"", "precondition: the whitespace really was written, so only the load can turn it into null");

        new AppSettings(path).LastOutputDir.Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-settings-R10-S1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R10_S1_TheTwoSplitRatios_RoundTripIndependently_OnFiftyDraws()
    {
        var rng = new Random(20261110);

        for (var i = 0; i < 50; i++)
        {
            var h = 0.05 + (rng.NextDouble() * 0.9);
            var v = 0.05 + (rng.NextDouble() * 0.9);
            var path = PathOf("draw" + i + ".json");

            var writer = new AppSettings(path);
            writer.HorizontalSplitRatio = h;
            writer.VerticalSplitRatio = v;

            var reloaded = new AppSettings(path);
            reloaded.HorizontalSplitRatio.Should().Be(h, "draw {0}: the horizontal ratio must come back exactly", i);
            reloaded.VerticalSplitRatio.Should().Be(v, "draw {0}: the vertical ratio must come back exactly", i);
        }
    }

    [Theory]
    [InlineData("0.04", 0.05)]
    [InlineData("0.05", 0.05)]
    [InlineData("0.06", 0.06)]
    [Trait("case", "SC-settings-R12-B1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R12_B1_TheHorizontalRatio_IsClampedToTheLowerBound_AtTheEdge(string stored, double expected)
    {
        var path = Written("{\"horizontalSplitRatio\": " + stored + "}");

        new AppSettings(path).HorizontalSplitRatio.Should().Be(expected);
    }

    [Theory]
    [InlineData("0.94", 0.94)]
    [InlineData("0.95", 0.95)]
    [InlineData("0.96", 0.95)]
    [Trait("case", "SC-settings-R12-B2")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R12_B2_TheVerticalRatio_IsClampedToTheUpperBound_AtTheEdge(string stored, double expected)
    {
        var path = Written("{\"verticalSplitRatio\": " + stored + "}");

        new AppSettings(path).VerticalSplitRatio.Should().Be(expected);
    }

    [Fact]
    [Trait("case", "SC-settings-R13-S1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R13_S1_AnExplicitNullRatio_IsNotCorruption_ItsSiblingsSurvive()
    {
        var path = Written("""{"horizontalSplitRatio": null, "lastInputDir": "D:\\in"}""");

        var settings = new AppSettings(path);

        settings.HorizontalSplitRatio.Should().BeNull();
        settings.LastInputDir.Should().Be(@"D:\in");
    }

    [Theory]
    [InlineData("vertical")]
    [InlineData("VERTICAL")]
    [Trait("case", "SC-settings-R14-S1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R14_S1_TheLayoutModeParsesCaseInsensitively(string stored)
    {
        var path = Written("{\"layoutMode\": \"" + stored + "\"}");

        new AppSettings(path).LayoutMode.Should().Be(LayoutMode.Vertical);
    }

    [Fact]
    [Trait("case", "SC-settings-R14-S2")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R14_S2_TheLayoutModeIsStoredAsItsStableName_AndHorizontalRoundTrips()
    {
        var path = PathOf();
        var settings = new AppSettings(path);
        settings.LayoutMode = LayoutMode.Vertical;
        File.ReadAllText(path).Should().Contain("\"layoutMode\": \"Vertical\"", "precondition: the Vertical write happened");
        settings.LayoutMode = LayoutMode.Horizontal;

        File.ReadAllText(path).Should().Contain("\"layoutMode\": \"Horizontal\"");
        new AppSettings(path).LayoutMode.Should().Be(LayoutMode.Horizontal);
    }

    [Fact]
    [Trait("case", "SC-settings-R15-F1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R15_F1_AssigningTheCurrentLayoutMode_WritesNothing_ButAChangeDoes()
    {
        var path = PathOf();
        var settings = new AppSettings(path);
        settings.LayoutMode = LayoutMode.Vertical;
        File.Exists(path).Should().BeTrue("precondition: the first assignment wrote the file");
        File.Delete(path);

        settings.LayoutMode = LayoutMode.Vertical;
        File.Exists(path).Should().BeFalse("the same value again must not rewrite the file");

        settings.LayoutMode = LayoutMode.Horizontal;
        File.Exists(path).Should().BeTrue("a different value does");
    }

    [Fact]
    [Trait("case", "SC-settings-R15-S1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R15_S1_AFolderThatDiffersOnlyInCase_IsAChange_AndIsWritten()
    {
        var path = PathOf();
        var settings = new AppSettings(path);
        settings.LastInputDir = @"D:\videos\in";
        File.Exists(path).Should().BeTrue("precondition: the first assignment wrote the file");
        File.Delete(path);

        settings.LastInputDir = @"D:\Videos\in"; // only the case differs: the compare is ordinal

        File.Exists(path).Should().BeTrue("an ordinal compare sees a different string, so it is persisted");
        new AppSettings(path).LastInputDir.Should().Be(@"D:\Videos\in");
    }

    // ---- SPEC-009 I18 / I21: saved profiles on disk -----------------------------------------------

    // T-270 / T-271: the reader rounds a persisted seconds value to the nearest tick, so the comparison is exact, to the tick.
    [Fact]
    [Trait("case", "SC-settings-R18-S1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R18_S1_OffsetsThatAreNotExactSeconds_ComeBackToTheTick()
    {
        var path = PathOf();
        var saved = new CutProfile("Ms", TimeSpan.FromTicks(430_000), TimeSpan.FromTicks(510_000)); // 0.043 s and 0.051 s
        new AppSettings(path).SaveProfile(saved);

        var reloaded = new AppSettings(path).CutProfiles.Single();

        reloaded.IntroFromStart.Ticks.Should().Be(430_000);
        reloaded.OutroFromEnd!.Value.Ticks.Should().Be(510_000);
        reloaded.Should().Be(saved, "the reload is the identical record");
    }

    // T-270 / T-271: the reader rounds a persisted seconds value to the nearest tick, so the comparison is exact, to the tick.
    [Fact]
    [Trait("case", "SC-settings-R18-S2")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R18_S2_TwoHundredWholeMillisecondProfiles_ReloadToTheTick_InSaveOrder()
    {
        var path = PathOf();
        var rng = new Random(20261110);
        var saved = new List<CutProfile>();
        var writer = new AppSettings(path);

        for (var i = 0; i < 200; i++)
        {
            var intro = TimeSpan.FromMilliseconds(rng.Next(0, 7_200_000));
            TimeSpan? outro = i % 2 == 1 ? TimeSpan.FromMilliseconds(rng.Next(0, 600_000)) : null;
            var profile = new CutProfile("P" + i.ToString("D3", CultureInfo.InvariantCulture), intro, outro);
            saved.Add(profile);
            writer.SaveProfile(profile);
        }

        new AppSettings(path).CutProfiles.Should().Equal(saved, "the reload is the identical list, in save order, to the tick");
    }

    [Fact]
    [Trait("case", "SC-settings-R21-F1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R21_F1_AnInfiniteIntro_SkipsThatRow_AndKeepsItsSibling()
    {
        var path = Written("""{"cutProfiles":[{"name":"Inf","introSeconds":1e400},{"name":"Good","introSeconds":10}]}""");

        AppSettings? settings = null;
        Action act = () => settings = new AppSettings(path);

        act.Should().NotThrow();
        settings!.CutProfiles.Select(p => p.Name).Should().Equal("Good");
        settings.CutProfiles.Single().IntroFromStart.Should().Be(Sec(10), "the surviving row is read whole");
    }

    [Fact]
    [Trait("case", "SC-settings-R21-F2")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R21_F2_ANegativeOutro_SkipsThatRow_AndKeepsItsSibling()
    {
        var path = Written("""{"cutProfiles":[{"name":"NegOutro","introSeconds":5,"outroSeconds":-1},{"name":"Good","introSeconds":10}]}""");

        var profiles = new AppSettings(path).CutProfiles;

        profiles.Select(p => p.Name).Should().Equal("Good");
        profiles.Single().IntroFromStart.Should().Be(Sec(10), "the surviving row is read whole");
    }

    // ---- SPEC-009 I23 .. I25: the Bulk Cut screen's own split ratios -------------------------------

    [Fact]
    [Trait("case", "SC-settings-R23-S1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R23_S1_TheBulkHorizontalRatio_LivesUnderItsOwnKey_AndTouchesNoOtherRatio()
    {
        var path = PathOf();

        new AppSettings(path).BulkHorizontalSplitRatio = 0.3;

        var reloaded = new AppSettings(path);
        reloaded.BulkHorizontalSplitRatio.Should().Be(0.3);
        reloaded.BulkVerticalSplitRatio.Should().BeNull();
        reloaded.HorizontalSplitRatio.Should().BeNull();
        reloaded.VerticalSplitRatio.Should().BeNull();
    }

    [Fact]
    [Trait("case", "SC-settings-R23-F1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R23_F1_AssigningTheCurrentBulkVerticalRatio_WritesNothing_ButAChangeDoes()
    {
        var path = PathOf();
        var settings = new AppSettings(path);
        settings.BulkVerticalSplitRatio = 0.4;
        File.Exists(path).Should().BeTrue("precondition: the first assignment wrote the file");
        File.Delete(path);

        settings.BulkVerticalSplitRatio = 0.4;
        File.Exists(path).Should().BeFalse("the same value again must not rewrite the file");

        settings.BulkVerticalSplitRatio = 0.41;
        File.Exists(path).Should().BeTrue("a different value does");
    }

    [Fact]
    [Trait("case", "SC-settings-R24-S1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R24_S1_ANullBulkRatio_IsOmittedFromTheFile_AndTheSetOneIsWritten()
    {
        var path = PathOf();

        new AppSettings(path).BulkHorizontalSplitRatio = 0.3;

        var text = File.ReadAllText(path);
        text.Should().Contain("\"bulkHorizontalSplitRatio\": 0.3");
        text.Should().NotContain("\"bulkVerticalSplitRatio\"");
        text.Should().NotContain("\"horizontalSplitRatio\"");
    }

    [Fact]
    [Trait("case", "SC-settings-R25-F1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R25_F1_InfiniteBulkRatios_MapToNull_NotToTheClampBounds_AndTheSiblingSurvives()
    {
        var path = Written("""{"bulkHorizontalSplitRatio": 1e400, "bulkVerticalSplitRatio": -1e400, "lastInputDir": "D:\\in"}""");

        var settings = new AppSettings(path);

        settings.BulkHorizontalSplitRatio.Should().BeNull();
        settings.BulkVerticalSplitRatio.Should().BeNull();
        settings.LastInputDir.Should().Be(@"D:\in");
    }

    [Theory]
    [InlineData("0.04", 0.05)]
    [InlineData("0.05", 0.05)]
    [InlineData("0.95", 0.95)]
    [InlineData("0.96", 0.95)]
    [Trait("case", "SC-settings-R25-B1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R25_B1_TheBulkRatio_IsClampedIntoItsBand_AtBothEdges(string stored, double expected)
    {
        var path = Written("{\"bulkHorizontalSplitRatio\": " + stored + "}");

        new AppSettings(path).BulkHorizontalSplitRatio.Should().Be(expected);
    }

    // ---- SPEC-009 I27 .. I30: the preference flags -------------------------------------------------

    [Fact]
    [Trait("case", "SC-settings-R27-S1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R27_S1_TheTwoSplitDestructiveFlags_RoundTripUnderTheirOwnKeys()
    {
        var path = PathOf();
        var settings = new AppSettings(path);
        settings.SplitAutoDeleteSource = true;
        settings.SplitAutoEmptyRecycleBin = true;

        var text = File.ReadAllText(path);
        text.Should().Contain("\"SplitAutoDeleteSource\": true");
        text.Should().Contain("\"SplitAutoEmptyRecycleBin\": true");
        var armed = new AppSettings(path);
        armed.SplitAutoDeleteSource.Should().BeTrue();
        armed.SplitAutoEmptyRecycleBin.Should().BeTrue();

        settings.SplitAutoDeleteSource = false;
        settings.SplitAutoEmptyRecycleBin = false;

        var disarmed = new AppSettings(path);
        disarmed.SplitAutoDeleteSource.Should().BeFalse();
        disarmed.SplitAutoEmptyRecycleBin.Should().BeFalse();
    }

    [Fact]
    [Trait("case", "SC-settings-R27-F1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R27_F1_AFileFromBeforeTheSplitFlags_LeavesThemOff()
    {
        var path = Written("""{"lastInputDir": "D:\\videos"}""");

        var settings = new AppSettings(path);

        settings.LastInputDir.Should().Be(@"D:\videos", "precondition: the file was read, so the flags are absent, not lost to a parse failure");
        settings.SplitAutoDeleteSource.Should().NotBe(true);
        settings.SplitAutoEmptyRecycleBin.Should().NotBe(true);
    }

    [Theory]
    [InlineData("BulkAutoDeleteOriginals")]
    [InlineData("BulkAutoEmptyRecycleBin")]
    [InlineData("BulkOverwrite")]
    [InlineData("BulkReplaceOriginals")]
    [InlineData("SplitAutoDeleteSource")]
    [InlineData("SplitAutoEmptyRecycleBin")]
    [Trait("case", "SC-settings-R27-S2")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R27_S2_ArmingOneDestructiveKey_ArmsNoneOfTheOtherFive(string key)
    {
        var path = PathOf();

        SetFlag(new AppSettings(path), key, true);

        var reloaded = new AppSettings(path);
        GetFlag(reloaded, key).Should().BeTrue("{0} reads back armed", key);
        foreach (var other in SixKeys.Where(k => k != key))
        {
            GetFlag(reloaded, other).Should().NotBe(true, "arming {0} must never arm {1}", key, other);
        }
    }

    [Fact]
    [Trait("case", "SC-settings-R27-F2")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R27_F2_ACorruptFile_ArmsNoDestructiveKey()
    {
        var path = Written(NotJson);

        var settings = new AppSettings(path);

        settings.BulkOverwrite.Should().NotBe(true);
        settings.BulkReplaceOriginals.Should().NotBe(true);
        settings.SplitAutoDeleteSource.Should().NotBe(true);
        settings.SplitAutoEmptyRecycleBin.Should().NotBe(true);
    }

    [Theory]
    [InlineData(false, false, false, false, false, false)]
    [InlineData(true, true, true, false, false, false)]
    [InlineData(true, false, false, true, true, false)]
    [InlineData(true, true, false, true, false, true)]
    [InlineData(false, true, true, true, true, true)]
    [InlineData(false, false, true, false, true, true)]
    [Trait("case", "SC-settings-R27-P1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R27_P1_AnyPairOfTheSixDestructiveKeys_ReadsBackExactlyAsSet(
        bool bulkAutoDelete, bool bulkAutoEmpty, bool bulkOverwrite, bool bulkReplace, bool splitAutoDelete, bool splitAutoEmpty)
    {
        var path = PathOf(); // a fresh file per row: a theory row is its own test instance
        var values = new[] { bulkAutoDelete, bulkAutoEmpty, bulkOverwrite, bulkReplace, splitAutoDelete, splitAutoEmpty };

        var writer = new AppSettings(path);
        for (var i = 0; i < SixKeys.Length; i++)
        {
            SetFlag(writer, SixKeys[i], values[i]);
        }

        var reloaded = new AppSettings(path);
        for (var i = 0; i < SixKeys.Length; i++)
        {
            GetFlag(reloaded, SixKeys[i]).Should().Be(values[i], "{0} must read back exactly as set", SixKeys[i]);
        }
    }

    [Theory]
    [InlineData("LastTab")]
    [InlineData("BulkAutoEmptyRecycleBin")]
    [InlineData("BulkAutoClearAfterRun")]
    [InlineData("BulkOverwrite")]
    [InlineData("BulkExactCut")]
    [InlineData("BulkReplaceOriginals")]
    [InlineData("SplitAutoDeleteSource")]
    [InlineData("SplitAutoEmptyRecycleBin")]
    [Trait("case", "SC-settings-R28-F1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R28_F1_AssigningAPreferenceItAlreadyHolds_WritesNothing(string key)
    {
        var path = PathOf();
        var settings = new AppSettings(path);
        var property = typeof(AppSettings).GetProperty(key)!;
        object value = key == "LastTab" ? AppTab.Join : true; // Join, as the ticket asks; the File.Exists check below is what proves the first assignment wrote

        property.SetValue(settings, value);
        File.Exists(path).Should().BeTrue("precondition: the first assignment of {0} wrote the file", key);
        File.Delete(path);

        property.SetValue(settings, value);

        File.Exists(path).Should().BeFalse("assigning {0} the value it already holds must not rewrite the file", key);
    }

    [Fact]
    [Trait("case", "SC-settings-R29-F1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R29_F1_ACorruptFile_DoesNotTurnAutoClearOn()
    {
        var path = Written(NotJson);

        new AppSettings(path).BulkAutoClearAfterRun.Should().NotBe(true);
    }

    [Fact]
    [Trait("case", "SC-settings-R30-F1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R30_F1_ACorruptFile_DoesNotTurnExactCutOn()
    {
        var path = Written(NotJson);

        new AppSettings(path).BulkExactCut.Should().NotBe(true);
    }

    // ---- SPEC-009 I33 (T-314): a renamed profile through a reload ---------------------------------------------------

    private static CutProfile Named(string name, double intro, string? picture = null) =>
        new(name, Sec(intro), null, picture);

    [Fact]
    [Trait("case", "SC-settings-R33-S1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R33_S1_ARenamedProfile_ReloadsInItsPlace_WithItsValuesAndItsStoredPicture()
    {
        var path = PathOf();
        var store = new ProfileThumbnailStore(Path.Combine(_dir, "store"));
        var settings = new AppSettings(path, store);
        var picture = store.Save("Renamed", Written("png", "picture.png"));
        settings.SaveProfile(Named("First", 1));
        settings.SaveProfile(Named("Series", 32));
        settings.SaveProfile(Named("Last", 2));

        settings.RenameProfile("Series", Named("Renamed", 32, picture)).Should().BeTrue();

        new AppSettings(path, store).CutProfiles.Should().Equal(Named("First", 1), Named("Renamed", 32, picture), Named("Last", 2));
        File.Exists(picture).Should().BeTrue("a rename never cascades to the picture, unlike a delete");
    }

    [Fact]
    [Trait("case", "SC-settings-R33-F1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R33_F1_ARefusedRename_LeavesTheFileAsItWas()
    {
        var path = PathOf();
        var settings = new AppSettings(path);
        settings.SaveProfile(Named("Series", 32));
        settings.SaveProfile(Named("Other", 5));
        var before = File.ReadAllText(path);

        settings.RenameProfile("Series", Named("other", 32)).Should().BeFalse();

        File.ReadAllText(path).Should().Be(before);
    }

    // ---- SPEC-009 I34 (T-316): the user's order through a reload -----------------------------------------------------

    [Fact]
    [Trait("case", "SC-settings-R34-S1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R34_S1_AMovedProfile_ReloadsInItsNewPlace()
    {
        var path = PathOf();
        var settings = new AppSettings(path);
        settings.SaveProfile(Named("First", 1));
        settings.SaveProfile(Named("Series", 32));
        settings.SaveProfile(Named("Last", 2));

        settings.MoveProfile("Last", 0).Should().BeTrue();

        new AppSettings(path).CutProfiles.Should().Equal(Named("Last", 2), Named("First", 1), Named("Series", 32));
    }

    [Fact]
    [Trait("case", "SC-settings-R34-F1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R34_F1_AMoveThatChangesNothing_LeavesTheFileAsItWas()
    {
        var path = PathOf();
        var settings = new AppSettings(path);
        settings.SaveProfile(Named("First", 1));
        settings.SaveProfile(Named("Series", 32));
        var before = File.ReadAllText(path);

        settings.MoveProfile("Series", 9).Should().BeFalse("it is already last");
        settings.MoveProfile("Nobody", 0).Should().BeFalse();

        File.ReadAllText(path).Should().Be(before);
    }

    // ---- T-333: a profile's earlier cuts in the file (SPEC-009 I35, I36) --------------------------


    [Fact]
    [Trait("case", "SC-settings-R35-S1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R35_S1_AProfilesHistory_IsAnOptionalListInItsOwnEntry()
    {
        var path = PathOf();
        var settings = new AppSettings(path, now: () => new DateTimeOffset(2026, 12, 23, 10, 40, 0, TimeSpan.Zero));
        settings.SaveProfile(new CutProfile("Series", Sec(32), Sec(90)));
        settings.SaveProfile(new CutProfile("Series", Sec(47), null));

        var json = File.ReadAllText(path);

        json.Should().Contain("\"history\"").And.Contain("\"introSeconds\": 32").And.Contain("\"outroSeconds\": 90")
            .And.Contain("\"replacedUtc\": \"2026-12-23T10:40:00.0000000Z\"");
        new AppSettings(path).ProfileHistory("Series").Should().ContainSingle();
    }

    [Fact]
    [Trait("case", "SC-settings-R35-F1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R35_F1_AProfileWithNone_WritesNoKey_AndAnOlderFileLoads()
    {
        var path = Written("{ \"cutProfiles\": [ { \"name\": \"Series\", \"introSeconds\": 32 } ] }");

        var settings = new AppSettings(path);
        settings.LastInputDir = @"D:\in";

        settings.CutProfiles.Should().ContainSingle();
        File.ReadAllText(path).Should().NotContain("history");
    }

    [Fact]
    [Trait("case", "SC-settings-R36-S1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R36_S1_ADamagedHistory_CostsOnlyTheHistory()
    {
        var path = Written("{ \"lastInputDir\": \"D:\\\\in\", \"cutProfiles\": [ { \"name\": \"Series\", \"introSeconds\": 32, \"history\": \"x\" }, { \"name\": \"Other\", \"introSeconds\": 1 } ] }");

        var settings = new AppSettings(path);

        settings.CutProfiles.Select(p => p.Name).Should().Equal("Series", "Other");
        settings.LastInputDir.Should().Be(@"D:\in");
        settings.ProfileHistory("Series").Should().BeEmpty();
    }

    [Fact]
    [Trait("case", "SC-settings-R36-B1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R36_B1_OnlyTheFirstTwentyReadableVersions_AreKept()
    {
        var versions = string.Join(",", Enumerable.Range(1, 25).Select(i =>
            "{ \"introSeconds\": " + i.ToString(CultureInfo.InvariantCulture) + ", \"replacedUtc\": \"2026-01-02T03:04:05Z\" }"));
        var path = Written("{ \"cutProfiles\": [ { \"name\": \"Series\", \"introSeconds\": 99, \"history\": [ 7, " + versions + " ] } ] }");

        var settings = new AppSettings(path);

        settings.ProfileHistory("Series").Select(v => v.IntroFromStart.TotalSeconds)
            .Should().Equal(Enumerable.Range(1, 20).Select(i => (double)i), "the unreadable entry takes no place");
    }

    [Fact]
    [Trait("case", "SC-settings-R36-F1")]
    [Trait("serves-spec", "SPEC-009")]
    public void SC_settings_R36_F1_AnUnreadableVersion_IsSkipped_AndTheNextSaveStillWritesTheRest()
    {
        var path = Written("{ \"cutProfiles\": [ { \"name\": \"Series\", \"introSeconds\": 32, \"history\": [" +
            " { \"introSeconds\": 1, \"replacedUtc\": \"\\ud800\" }, { \"introSeconds\": 20, \"replacedUtc\": \"2026-01-02T03:04:05Z\" } ] } ] }");
        var settings = new AppSettings(path);

        settings.SaveProfile(new CutProfile("Added", Sec(3), null));

        settings.LastWriteSucceeded.Should().BeTrue();
        new AppSettings(path).ProfileHistory("Series").Should().ContainSingle().Which.IntroFromStart.Should().Be(Sec(20));
    }
}
