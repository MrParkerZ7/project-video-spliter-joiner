using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using VideoSplitJoiner.App.Settings;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// Unit tests for <see cref="AppSettings"/> (T-038): the store round-trips the two remembered folders
/// to a JSON file, and every failure mode (missing file, corrupt JSON, unwritable path) degrades to
/// defaults / no-op WITHOUT throwing. All I/O is redirected to a temp directory so the tests never
/// touch the user's real APPDATA folder (the file path is injectable for exactly this reason).
/// </summary>
public sealed class AppSettingsTests : IDisposable
{
    private readonly string _dir;
    private readonly string _file;

    public AppSettingsTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "vsj-settings-" + Guid.NewGuid().ToString("N"));
        _file = Path.Combine(_dir, "settings.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>
    /// SPEC-009 I27 — the two destructive Bulk Cut preferences round-trip, and **absent means OFF**.
    ///
    /// <para>They are <c>bool?</c> precisely so a settings file written by an older build cannot silently
    /// arm a destructive option: the tolerant-load default has to be the safe answer rather than the
    /// convenient one. That is a property of the DEFAULT, so it is asserted against a file that predates
    /// the feature, not against a fresh object.</para>
    /// </summary>
    [Trait("serves-spec", "SPEC-009")]
    [Fact]
    public void TheDestructiveBulkFlagsRoundTrip()
    {
        var settings = new AppSettings(_file);
        settings.BulkAutoDeleteOriginals = true;
        settings.BulkAutoEmptyRecycleBin = true;

        var reloaded = new AppSettings(_file);
        reloaded.BulkAutoDeleteOriginals.Should().BeTrue();
        reloaded.BulkAutoEmptyRecycleBin.Should().BeTrue();
    }

    /// <summary>
    /// T-186 — Overwrite existing output, Exact cut and Replace originals are remembered: each is written as its own key,
    /// read back, turned off persists false, and a file from before T-186 leaves all three off.
    /// </summary>
    [Trait("serves-spec", "SPEC-009")]
    [Theory]
    [InlineData("BulkOverwrite")]
    [InlineData("BulkExactCut")]
    [InlineData("BulkReplaceOriginals")]
    public void TheFooterOptionsRoundTrip_EachUnderItsOwnKey_AndAnOlderFileLeavesThemOff(string key)
    {
        static bool? Get(AppSettings s, string k) => k switch
        {
            "BulkOverwrite" => s.BulkOverwrite,
            "BulkExactCut" => s.BulkExactCut,
            _ => s.BulkReplaceOriginals,
        };

        static void Set(AppSettings s, string k, bool v)
        {
            switch (k)
            {
                case "BulkOverwrite": s.BulkOverwrite = v; break;
                case "BulkExactCut": s.BulkExactCut = v; break;
                default: s.BulkReplaceOriginals = v; break;
            }
        }

        var settings = new AppSettings(_file);
        Set(settings, key, true);

        File.ReadAllText(_file).Should().Contain($"\"{key}\": true", "each option is its own key in the file");
        Get(new AppSettings(_file), key).Should().BeTrue();
        var reloaded = new AppSettings(_file);
        var others = new[] { "BulkOverwrite", "BulkExactCut", "BulkReplaceOriginals" }
            .Where(k => k != key).Select(k => Get(reloaded, k)).ToList();
        others.Should().NotContain(true, "setting one never sets another");

        Set(settings, key, false);
        Get(new AppSettings(_file), key).Should().BeFalse("turning it off is remembered too");

        File.WriteAllText(_file, "{ \"BulkAutoDeleteOriginals\": true }");
        Get(new AppSettings(_file), key).Should().NotBe(true, "a file written before T-186 keeps today's default, off");
    }

    /// <summary>
    /// T-171 — the auto-clear preference round-trips under its own key, and absent means OFF: a first run after
    /// an upgrade must not empty the list before the user knows the option exists.
    /// </summary>
    [Trait("serves-spec", "SPEC-009")]
    [Fact]
    public void TheAutoClearFlagRoundTrips_AndAFileFromBeforeItLeavesItOff()
    {
        var settings = new AppSettings(_file);
        settings.BulkAutoClearAfterRun = true;

        new AppSettings(_file).BulkAutoClearAfterRun.Should().BeTrue();

        File.WriteAllText(_file, "{ \"BulkAutoDeleteOriginals\": true }");
        var older = new AppSettings(_file);
        older.BulkAutoClearAfterRun.Should().NotBe(true, "a file written before the option existed never arms it");
        older.BulkAutoDeleteOriginals.Should().BeTrue("precondition: the file was read, only the new key is absent");
    }

    /// <summary>
    /// T-252 — whether the Bulk Cut Profiles card is folded round-trips under its own key, both ways, and
    /// absent means open (null): an upgrade must not hide a card the user knows is there.
    /// </summary>
    [Trait("serves-spec", "SPEC-009")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheProfilesCardFold_RoundTripsUnderItsOwnKey(bool expanded)
    {
        var settings = new AppSettings(_file);
        settings.BulkProfilesExpanded = expanded;

        // No JsonPropertyName, like its T-156/T-171/T-186 siblings: the key is the property's own name.
        File.ReadAllText(_file).Should().Contain($"\"BulkProfilesExpanded\": {(expanded ? "true" : "false")}", "it has a key of its own");
        new AppSettings(_file).BulkProfilesExpanded.Should().Be(expanded);
    }

    [Trait("serves-spec", "SPEC-009")]
    [Fact]
    public void AFileWithoutTheFoldKey_LoadsNull_AndKeepsEverySiblingKey()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_file, "{ \"BulkAutoClearAfterRun\": true, \"lastInputDir\": \"D:\\\\videos\" }");

        var settings = new AppSettings(_file);

        settings.BulkProfilesExpanded.Should().BeNull("absent means open - null, never an invented false");
        settings.BulkAutoClearAfterRun.Should().BeTrue("precondition: the file was read");
        settings.LastInputDir.Should().Be(@"D:\videos", "every sibling key survives");
    }

    [Trait("serves-spec", "SPEC-009")]
    [Fact]
    public void ACorruptFile_LoadsTheFoldAsNull_SoTheCardOpens()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_file, "{ not json at all");

        new AppSettings(_file).BulkProfilesExpanded.Should().BeNull("an unreadable file never hides the card");
    }

    [Trait("serves-spec", "SPEC-009")]
    [Fact]
    public void AssigningTheFoldItAlreadyHolds_WritesNothing()
    {
        var settings = new AppSettings(_file);

        settings.BulkProfilesExpanded = null;   // the value it already holds
        File.Exists(_file).Should().BeFalse("assigning the held value creates no file");

        settings.BulkProfilesExpanded = false;
        File.Exists(_file).Should().BeTrue("precondition: the first assignment was a change, so it wrote");

        // Not a timestamp compare (two writes inside one clock tick look the same): remove the file, and a
        // second assignment of the held value must not bring it back.
        File.Delete(_file);
        settings.BulkProfilesExpanded = false;
        File.Exists(_file).Should().BeFalse("assigning the value it already holds does not write");

        settings.BulkProfilesExpanded = true;
        File.Exists(_file).Should().BeTrue("a real change still writes");
    }

    [Trait("serves-spec", "SPEC-009")]
    [Fact]
    public void AFoldThatCannotBeWritten_DoesNotThrow_AndIsKeptForTheSession()
    {
        // The store's parent is a file, so the write fails internally (the pattern of UnwritablePath_DoesNotThrow_KeepsValueInMemory).
        var blocker = Path.Combine(Path.GetTempPath(), "vsj-settings-blocker-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(blocker, "I am a file, not a directory");

        try
        {
            var settings = new AppSettings(Path.Combine(blocker, "sub", "settings.json"));

            Action act = () => settings.BulkProfilesExpanded = false;

            act.Should().NotThrow("a failed write must never crash the click that folded the card");
            settings.BulkProfilesExpanded.Should().BeFalse("the fold is kept for the session");
        }
        finally
        {
            try { File.Delete(blocker); } catch { /* best-effort */ }
        }
    }

    [Trait("serves-spec", "SPEC-009")]
    [Fact]
    public void ASettingsFileFromBeforeTheFeature_LeavesBothOff()
    {
        // Exactly what an older build wrote: valid settings, no knowledge of these keys.
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_file, "{ \"lastInputDir\": \"D:\\\\videos\" }");

        var settings = new AppSettings(_file);

        settings.BulkAutoDeleteOriginals.Should().NotBe(
            true, "an upgrade must never silently arm automatic deletion");
        settings.BulkAutoEmptyRecycleBin.Should().NotBe(
            true, "still less permanent deletion, which is what these two together mean");
    }

    [Trait("serves-spec", "SPEC-009")]
    [Fact]
    public void ACorruptSettingsFileDoesNotArmThem()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_file, "{ not json at all");

        var settings = new AppSettings(_file);

        settings.BulkAutoDeleteOriginals.Should().NotBe(
            true, "a tolerant load must fail SAFE — an unreadable file is not consent");
        settings.BulkAutoEmptyRecycleBin.Should().NotBe(true);
    }

    /// <summary>
    /// SPEC-009 I28 — a preference persists only when it actually changes.
    /// </summary>
    [Trait("serves-spec", "SPEC-009")]
    [Fact]
    public void WritingTheSameValueDoesNotRewriteTheFile()
    {
        var settings = new AppSettings(_file);
        settings.BulkAutoDeleteOriginals = true;

        var afterFirst = File.ReadAllText(_file);
        var stamp = File.GetLastWriteTimeUtc(_file);

        settings.BulkAutoDeleteOriginals = true;   // same value — nothing changed

        File.GetLastWriteTimeUtc(_file).Should().Be(
            stamp, "restoring a value the user already had must not rewrite their settings file");
        File.ReadAllText(_file).Should().Be(afterFirst);
    }

    [Fact]
    public void RoundTrips_BothDirs_ToDiskAndReloads()
    {
        var settings = new AppSettings(_file);
        settings.LastInputDir = @"D:\videos\in";
        settings.LastOutputDir = @"D:\videos\out";

        // The setter persists immediately → the file exists and contains both keys.
        File.Exists(_file).Should().BeTrue("setting a value persists it immediately");
        var json = File.ReadAllText(_file);
        json.Should().Contain("lastInputDir").And.Contain("lastOutputDir");
        json.Should().Contain(@"D:\\videos\\in").And.Contain(@"D:\\videos\\out");

        // A fresh store over the same path reloads the persisted state.
        var reloaded = new AppSettings(_file);
        reloaded.LastInputDir.Should().Be(@"D:\videos\in");
        reloaded.LastOutputDir.Should().Be(@"D:\videos\out");
    }

    [Fact]
    public void MissingFile_YieldsDefaults_Nulls()
    {
        File.Exists(_file).Should().BeFalse("precondition: the file does not exist yet");

        var settings = new AppSettings(_file);

        settings.LastInputDir.Should().BeNull();
        settings.LastOutputDir.Should().BeNull();
    }

    [Fact]
    public void CorruptJson_YieldsDefaults_NoThrow()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_file, "{ this is not valid json ]]]");

        AppSettings? settings = null;
        Action act = () => settings = new AppSettings(_file);

        act.Should().NotThrow("corrupt settings must never crash the app");
        settings!.LastInputDir.Should().BeNull("corrupt JSON falls back to defaults");
        settings.LastOutputDir.Should().BeNull();
    }

    [Fact]
    public void EmptyFile_YieldsDefaults_NoThrow()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_file, string.Empty);

        AppSettings? settings = null;
        Action act = () => settings = new AppSettings(_file);

        act.Should().NotThrow();
        settings!.LastInputDir.Should().BeNull();
        settings.LastOutputDir.Should().BeNull();
    }

    [Fact]
    public void UnwritablePath_DoesNotThrow_KeepsValueInMemory()
    {
        // Point the store at a settings file whose PARENT is actually a file, so directory creation
        // (and hence the write) fails internally. The value must still stick in memory.
        var blocker = Path.Combine(Path.GetTempPath(), "vsj-settings-blocker-" + Guid.NewGuid().ToString("N"));
        File.WriteAllText(blocker, "I am a file, not a directory");

        try
        {
            var unwritable = Path.Combine(blocker, "sub", "settings.json");
            var settings = new AppSettings(unwritable);

            Action act = () => settings.LastInputDir = @"D:\videos\in";
            act.Should().NotThrow("an unwritable settings path must never crash the caller");

            settings.LastInputDir.Should().Be(@"D:\videos\in", "the value stays in memory for the session");
            File.Exists(unwritable).Should().BeFalse("nothing was written");
        }
        finally
        {
            try { File.Delete(blocker); } catch { /* best-effort */ }
        }
    }

    [Fact]
    public void BlankValue_IsNormalizedToNull_OnReload()
    {
        var settings = new AppSettings(_file);
        settings.LastInputDir = "   ";

        var reloaded = new AppSettings(_file);
        reloaded.LastInputDir.Should().BeNull("whitespace-only values normalize to null");
    }

    [Fact]
    public void DefaultFilePath_LandsUnderAppData_VideoSplitJoiner()
    {
        // T-140: the whole assembly redirects DefaultFilePath away from the user's real profile, so this
        // test — which is about the REAL resolution — has to lift the redirect for its duration. It is
        // restored in the finally so the guard is never left off for whatever runs next.
        var saved = AppSettings.DefaultFilePathOverride;
        try
        {
            AppSettings.DefaultFilePathOverride = null;

            var path = AppSettings.DefaultFilePath();

            Path.GetFileName(path).Should().Be("settings.json");
            path.Should().Contain("VideoSplitJoiner");
        }
        finally
        {
            AppSettings.DefaultFilePathOverride = saved;
        }
    }

    // ---- T-081 / D-001: LayoutMode + per-axis split ratios ----------------------------------

    [Fact]
    public void LayoutMode_DefaultsToHorizontal_WhenMissing()
    {
        // A brand-new store (no file) and a legacy file (only the folder keys) both default to Horizontal.
        var fresh = new AppSettings(_file);
        fresh.LayoutMode.Should().Be(LayoutMode.Horizontal, "first launch / missing setting → Horizontal (today's behavior)");

        Directory.CreateDirectory(_dir);
        File.WriteAllText(_file, "{ \"lastInputDir\": \"D:\\\\in\" }");
        var legacy = new AppSettings(_file);
        legacy.LayoutMode.Should().Be(LayoutMode.Horizontal, "a legacy file with no layoutMode key falls back to the default");
    }

    [Fact]
    public void LayoutMode_RoundTrips_ToDiskAndReloads()
    {
        var settings = new AppSettings(_file);
        settings.LayoutMode = LayoutMode.Vertical;

        File.Exists(_file).Should().BeTrue("setting the mode persists immediately");
        File.ReadAllText(_file).Should().Contain("\"layoutMode\": \"Vertical\"", "the mode is stored as a stable string");

        var reloaded = new AppSettings(_file);
        reloaded.LayoutMode.Should().Be(LayoutMode.Vertical, "the persisted mode is restored on the next launch");
    }

    [Fact]
    public void LayoutMode_UnknownStringInFile_FallsBackToHorizontal_NoThrow()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_file, "{ \"layoutMode\": \"Diagonal\" }");

        AppSettings? settings = null;
        Action act = () => settings = new AppSettings(_file);

        act.Should().NotThrow();
        settings!.LayoutMode.Should().Be(LayoutMode.Horizontal, "an unknown mode string degrades to the default");
    }

    [Fact]
    public void SplitRatios_RoundTrip_Independently_PerAxis()
    {
        var settings = new AppSettings(_file);
        settings.HorizontalSplitRatio = 0.68;
        settings.VerticalSplitRatio = 0.55;

        var reloaded = new AppSettings(_file);
        reloaded.HorizontalSplitRatio.Should().Be(0.68);
        reloaded.VerticalSplitRatio.Should().Be(0.55, "the two axes persist to separate keys (D6)");
    }

    [Fact]
    public void SplitRatios_DefaultToNull_WhenMissing()
    {
        var settings = new AppSettings(_file);

        settings.HorizontalSplitRatio.Should().BeNull("a never-set ratio means 'use the default'");
        settings.VerticalSplitRatio.Should().BeNull();
    }

    [Fact]
    public void SplitRatio_OutOfRangeInFile_IsClampedOnLoad()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_file, "{ \"horizontalSplitRatio\": 9.0, \"verticalSplitRatio\": -3.0 }");

        var settings = new AppSettings(_file);

        settings.HorizontalSplitRatio.Should().BeLessThanOrEqualTo(0.95, "a corrupt/out-of-range ratio is clamped so no pane wedges to zero");
        settings.VerticalSplitRatio.Should().BeGreaterThanOrEqualTo(0.05);
    }

    // ==== SPEC-009 app-settings gaps (todo-automate) =========================================

    // SPEC-009#I3 — new AppSettings((string)null!) throws ArgumentNullException (ctor null guard).
    // No existing test passes a null path (every test injects a real temp path).
    [Fact]
    [Trait("serves-spec", "SPEC-009")]
    public void Ctor_NullPath_ThrowsArgumentNullException()
    {
        ((Action)(() => new AppSettings((string)null!)))
            .Should().Throw<ArgumentNullException>()
            .Which.ParamName.Should().Be("filePath");
    }

    // SPEC-009#I13 — a persisted NON-FINITE ratio maps to null on load (NOT a clamped number), unlike
    // the finite out-of-range case (9.0 / -3.0) which clamps. ±Infinity parses to a double and is
    // routed through ClampRatio → null; a valid sibling field survives (proving it is the ratio branch,
    // not a whole-file reset).
    [Fact]
    [Trait("serves-spec", "SPEC-009")]
    public void Ratio_InfinityInFile_MapsToNull_NotClamped_SiblingSurvives()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_file,
            "{ \"lastInputDir\": \"D:\\\\keep\", \"horizontalSplitRatio\": 1e999, \"verticalSplitRatio\": -1e999 }");

        var settings = new AppSettings(_file);

        settings.HorizontalSplitRatio.Should().BeNull("a +Infinity ratio maps to null, never a clamped number");
        settings.VerticalSplitRatio.Should().BeNull("a -Infinity ratio maps to null, never a clamped number");
        settings.LastInputDir.Should().Be(@"D:\keep", "the non-finite ratio nulls only the ratio, not the sibling fields");
    }

    // SPEC-009#I13 — a NaN literal is invalid JSON; the defensive load falls back to defaults, so the
    // ratio loads as null (never a NaN or a clamped number). Complements the ±Infinity case above.
    [Fact]
    [Trait("serves-spec", "SPEC-009")]
    public void Ratio_NaNTokenInFile_LoadsSafelyToNull()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_file, "{ \"horizontalSplitRatio\": NaN }");

        AppSettings? settings = null;
        ((Action)(() => settings = new AppSettings(_file)))
            .Should().NotThrow("a NaN-bearing settings file must never crash the app");
        settings!.HorizontalSplitRatio.Should().BeNull("a NaN ratio maps to null on load, never a NaN/clamped number");
    }

    /// <summary>
    /// SPEC-009 I18, SPEC-007 I12 (T-271) — a profile offset in a file as every earlier version wrote it reads back to
    /// the tick. 0.043 s is 430,000 ticks, but 0.043 * 1e7 is 429,999.99999999994 in double arithmetic, so a reader that
    /// truncates to whole ticks (<see cref="TimeSpan.FromSeconds(double)"/> on .NET 10, as on 8) loses one.
    /// </summary>
    [Trait("serves-spec", "SPEC-009")]
    [Fact]
    public void AProfileOffsetWrittenAsSeconds_ReadsBackToTheTick()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_file, "{ \"cutProfiles\": [ { \"name\": \"Ms\", \"introSeconds\": 0.043, \"outroSeconds\": 0.051 } ] }");

        var profile = new AppSettings(_file).CutProfiles.Single();

        profile.IntroFromStart.Ticks.Should().Be(430_000, "0.043 s is 430,000 ticks, not 429,999");
        profile.OutroFromEnd!.Value.Ticks.Should().Be(510_000, "0.051 s is 510,000 ticks, not 509,999");
    }

    // SPEC-009#I15 — the dirty-check setters skip re-persisting when assigned the current value. Delete
    // the file after a write, re-assign the SAME value, and assert the file is NOT rewritten.
    [Fact]
    [Trait("serves-spec", "SPEC-009")]
    public void Setter_ReassigningSameValue_DoesNotRewriteTheFile()
    {
        var settings = new AppSettings(_file);
        settings.LastInputDir = @"D:\videos\in";      // persists → file exists
        File.Exists(_file).Should().BeTrue("precondition: the first set wrote the file");

        File.Delete(_file);                            // remove it so a re-write would be observable

        settings.LastInputDir = @"D:\videos\in";       // SAME value → dirty-check should skip Save
        File.Exists(_file).Should().BeFalse("re-assigning the current value must not re-persist (no rewrite)");

        // A DIFFERENT value still persists (proves the guard is value-based, not a blanket no-write).
        settings.LastInputDir = @"D:\videos\other";
        File.Exists(_file).Should().BeTrue("assigning a changed value re-persists");
    }

    // SPEC-009#I15 — the same no-rewrite guard holds for a ratio setter (Nullable.Equals path).
    [Fact]
    [Trait("serves-spec", "SPEC-009")]
    public void RatioSetter_ReassigningSameValue_DoesNotRewriteTheFile()
    {
        var settings = new AppSettings(_file);
        settings.HorizontalSplitRatio = 0.62;
        File.Exists(_file).Should().BeTrue();

        File.Delete(_file);

        settings.HorizontalSplitRatio = 0.62;          // same value → no rewrite
        File.Exists(_file).Should().BeFalse("re-assigning the current ratio must not re-persist");
    }

    // SPEC-009#I16 — atomic temp-then-rename write: no stray "<path>.tmp" lingers after a save, and a
    // pre-existing good file is replaced (via File.Replace) rather than left half-written.
    [Fact]
    [Trait("serves-spec", "SPEC-009")]
    public void Save_IsAtomicTempThenRename_NoStrayTmp_ReplacesExistingFile()
    {
        var tmp = _file + ".tmp";

        var settings = new AppSettings(_file);
        settings.LastInputDir = @"D:\in";              // first write (File.Move over a fresh path)

        File.Exists(_file).Should().BeTrue();
        File.Exists(tmp).Should().BeFalse("the temp file is renamed into place, never left behind");

        settings.LastOutputDir = @"D:\out";            // second write over an EXISTING file (File.Replace)

        File.Exists(tmp).Should().BeFalse("no stray .tmp after replacing an existing file either");
        Directory.GetFiles(_dir, "*.tmp").Should().BeEmpty("no temp artifacts linger in the settings folder");

        var reloaded = new AppSettings(_file);
        reloaded.LastInputDir.Should().Be(@"D:\in", "the replace preserved the earlier field");
        reloaded.LastOutputDir.Should().Be(@"D:\out", "the atomic replace committed the new field");
    }

    // SPEC-009#I16 (the FAILURE half) — the test above covers only the two SUCCESS paths (File.Move over
    // a fresh path, File.Replace over an existing one). The failure half of the same invariant — "a crash
    // mid-write can never replace a good file with a half-written one; a stray .tmp is cleaned up on
    // failure" — is induced here by holding an EXCLUSIVE handle on the target so the temp write succeeds
    // but File.Replace throws: the good file must survive byte-for-byte, TryDeleteTemp must sweep the
    // temp, and the value must still stick in memory. (UnwritablePath_DoesNotThrow_KeepsValueInMemory
    // fails EARLIER, inside Directory.CreateDirectory, so it never reaches the rename or TryDeleteTemp.)
    [Fact]
    [Trait("serves-spec", "SPEC-009")]
    public void Save_FailingReplace_LeavesGoodFileIntact_AndCleansStrayTmp()
    {
        var settings = new AppSettings(_file);
        settings.LastInputDir = @"D:\in";              // a known-good file is now on disk
        var good = File.ReadAllText(_file);

        using (new FileStream(_file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Action act = () => settings.LastOutputDir = @"D:\out";
            act.Should().NotThrow("a locked settings file must never crash the caller");
        }

        File.Exists(_file + ".tmp").Should().BeFalse("a failed write cleans up its stray .tmp (TryDeleteTemp)");
        Directory.GetFiles(_dir, "*.tmp").Should().BeEmpty("no half-written temp artifact survives a failed save");
        File.ReadAllText(_file).Should().Be(good, "a failed write never replaces the good file with a half-written one");
        settings.LastOutputDir.Should().Be(@"D:\out", "the value stays live in memory for the session");
    }

    // ---- G-039 / T-112: the Bulk Cut tab's OWN per-axis split ratios ------------------------
    // Same backward-compat round-trip contract as the Split-tab ratios above, but persisted to
    // SEPARATE keys (bulkHorizontalSplitRatio / bulkVerticalSplitRatio) so dragging the Bulk split
    // never disturbs the Split tab's split. The OrientedSplitPanel flip itself is covered by
    // T-081 / SPEC-015; these guard the settings round-trip the Bulk pair added.

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void BulkSplitRatios_RoundTrip_Independently_PerAxis()
    {
        var settings = new AppSettings(_file);
        settings.BulkHorizontalSplitRatio = 0.44;
        settings.BulkVerticalSplitRatio = 0.58;

        // Persisted to their own keys, distinct from the Split-tab ratio keys.
        var json = File.ReadAllText(_file);
        json.Should().Contain("bulkHorizontalSplitRatio").And.Contain("bulkVerticalSplitRatio");

        var reloaded = new AppSettings(_file);
        reloaded.BulkHorizontalSplitRatio.Should().Be(0.44);
        reloaded.BulkVerticalSplitRatio.Should().Be(0.58, "the two Bulk axes persist to separate keys (D6)");
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void BulkSplitRatios_DefaultToNull_WhenMissing()
    {
        var settings = new AppSettings(_file);

        settings.BulkHorizontalSplitRatio.Should().BeNull("a never-set Bulk ratio means 'use the Bulk default'");
        settings.BulkVerticalSplitRatio.Should().BeNull();
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void BulkSplitRatios_AbsentInLegacyFile_LoadAsNull_SplitRatiosSurvive()
    {
        // A file written before T-112 carries the Split-tab ratios but NO bulk keys. The Bulk pair
        // loads as null (→ default), and the older sibling fields are untouched (additive round-trip).
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_file, "{ \"horizontalSplitRatio\": 0.7, \"verticalSplitRatio\": 0.62 }");

        var settings = new AppSettings(_file);

        settings.BulkHorizontalSplitRatio.Should().BeNull("an older file with no bulk keys → null → the Bulk default");
        settings.BulkVerticalSplitRatio.Should().BeNull();
        settings.HorizontalSplitRatio.Should().Be(0.7, "the legacy Split-tab ratios survive the additive bulk fields");
        settings.VerticalSplitRatio.Should().Be(0.62);
    }

    [Fact]
    [Trait("serves-spec", "SPEC-011")]
    public void BulkSplitRatio_OutOfRangeInFile_IsClampedOnLoad()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_file, "{ \"bulkHorizontalSplitRatio\": 9.0, \"bulkVerticalSplitRatio\": -3.0 }");

        var settings = new AppSettings(_file);

        settings.BulkHorizontalSplitRatio.Should().BeLessThanOrEqualTo(0.95, "a corrupt/out-of-range Bulk ratio is clamped so no pane wedges to zero");
        settings.BulkVerticalSplitRatio.Should().BeGreaterThanOrEqualTo(0.05);
    }

    /// <summary>
    /// T-288 — the "Apply to all ticked videos" setting is retired (the scope is now the button). A settings file
    /// that still holds <c>bulkApplyCutToAllRows</c> (true, false, null) or not at all loads with no error and no other
    /// value lost, and the next save no longer writes the key.
    /// </summary>
    [Trait("serves-spec", "SPEC-009")]
    [Theory]
    [InlineData("\"bulkApplyCutToAllRows\": true,")]
    [InlineData("\"bulkApplyCutToAllRows\": false,")]
    [InlineData("\"bulkApplyCutToAllRows\": null,")]
    [InlineData("")]
    public void TheRetiredApplyToAllKey_IsIgnoredOnLoad_LosesNothing_AndIsNotWrittenBack(string retiredKey)
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(
            _file,
            "{ " + retiredKey + " \"bulkHorizontalSplitRatio\": 0.4, \"BulkAutoDeleteOriginals\": true }");

        var settings = new AppSettings(_file);

        settings.BulkHorizontalSplitRatio.Should().Be(0.4, "every other value survives the retired key");
        settings.BulkAutoDeleteOriginals.Should().BeTrue();

        settings.BulkAutoClearAfterRun = true;   // any change saves the file

        var written = File.ReadAllText(_file);
        written.Should().NotContain("bulkApplyCutToAllRows", "the next save no longer writes the retired key");
        var reloaded = new AppSettings(_file);
        reloaded.BulkHorizontalSplitRatio.Should().Be(0.4);
        reloaded.BulkAutoDeleteOriginals.Should().BeTrue();
        reloaded.BulkAutoClearAfterRun.Should().BeTrue();
    }
}
