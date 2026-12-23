using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using VideoSplitJoiner.Core.Profiles;

namespace VideoSplitJoiner.App.Settings;

/// <summary>
/// File-backed <see cref="IAppSettings"/> (T-038). Persists the two "remember where I was" folders to
/// <c>%APPDATA%/VideoSplitJoiner/settings.json</c> via <see cref="System.Text.Json"/>, mirroring the
/// per-user app-data convention T-037 established for the error logs (under LocalApplicationData).
/// <para>
/// Robust by design — a settings problem must never crash the app:
/// <list type="bullet">
///   <item>missing file → defaults (nulls);</item>
///   <item>corrupt / unreadable JSON → defaults, swallowed, no throw;</item>
///   <item>unwritable dir / locked file → the value stays in memory only, no throw.</item>
/// </list>
/// Writes are best-effort temp-then-rename so a crash mid-write can never leave a half-written file
/// in place of a good one. The settings file PATH is injectable so unit tests target a temp dir
/// instead of the real APPDATA.
/// </para>
/// </summary>
public sealed class AppSettings : IAppSettings
{
    /// <summary>The folder name created under the app-data root (matches <c>ErrorLogWriter.AppFolderName</c>).</summary>
    public const string AppFolderName = "VideoSplitJoiner";

    /// <summary>The settings file name under the app-data folder.</summary>
    public const string FileName = "settings.json";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _filePath;
    private readonly ProfileThumbnailStore? _thumbnailStore;

    private string? _lastInputDir;
    private string? _lastOutputDir;
    private LayoutMode _layoutMode = LayoutMode.Horizontal;
    private double? _horizontalSplitRatio;
    private double? _verticalSplitRatio;
    private bool? _bulkAutoDeleteOriginals;
    private bool? _bulkAutoEmptyRecycleBin;
    private bool? _bulkAutoClearAfterRun;
    private bool? _bulkProfilesExpanded;
    private bool? _bulkOverwrite;
    private bool? _bulkExactCut;
    private bool? _bulkReplaceOriginals;
    private bool? _splitAutoDeleteSource;
    private bool? _splitAutoEmptyRecycleBin;
    private AppTab? _lastTab;
    private double? _bulkHorizontalSplitRatio;
    private double? _bulkVerticalSplitRatio;
    private List<CutProfile> _cutProfiles = new();

    // T-333: each profile's earlier cuts, newest first, keyed like the profiles themselves (the name, any case). A
    // profile with none has no entry. Written inside its profile's own entry, so one atomic write holds both.
    private readonly Dictionary<string, IReadOnlyList<CutProfileVersion>> _histories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<DateTimeOffset> _now;

    /// <summary>
    /// Create a settings store over the default per-user file, loading any existing state. Wires the
    /// default <see cref="ProfileThumbnailStore"/> (T-106) so <see cref="DeleteProfile"/> cascades to the
    /// deleted profile's thumbnail file. (Constructing the store is side-effect-free — it only resolves a
    /// root string; no directory is created until a thumbnail is actually saved.)
    /// </summary>
    public AppSettings()
        : this(DefaultFilePath(), new ProfileThumbnailStore())
    {
    }

    /// <summary>
    /// Create a settings store over an explicit file path (used by tests). Loads the file immediately
    /// if it exists; a missing or corrupt file leaves the store at defaults (nulls). The optional
    /// <paramref name="thumbnailStore"/> (T-106) receives the delete-cascade — when <c>null</c>, deleting
    /// a profile simply skips the thumbnail-file cleanup (the profile persistence is unaffected).
    /// </summary>
    public AppSettings(string filePath, ProfileThumbnailStore? thumbnailStore = null, Func<DateTimeOffset>? now = null)
    {
        _filePath = filePath ?? throw new ArgumentNullException(nameof(filePath));
        _thumbnailStore = thumbnailStore;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        Load();
    }

    /// <summary>The resolved settings file path this store reads/writes.</summary>
    public string FilePath => _filePath;

    /// <inheritdoc />
    public string? LastInputDir
    {
        get => _lastInputDir;
        set
        {
            if (!string.Equals(_lastInputDir, value, StringComparison.Ordinal))
            {
                _lastInputDir = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public string? LastOutputDir
    {
        get => _lastOutputDir;
        set
        {
            if (!string.Equals(_lastOutputDir, value, StringComparison.Ordinal))
            {
                _lastOutputDir = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public LayoutMode LayoutMode
    {
        get => _layoutMode;
        set
        {
            if (_layoutMode != value)
            {
                _layoutMode = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public double? HorizontalSplitRatio
    {
        get => _horizontalSplitRatio;
        set
        {
            if (!Nullable.Equals(_horizontalSplitRatio, value))
            {
                _horizontalSplitRatio = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public double? VerticalSplitRatio
    {
        get => _verticalSplitRatio;
        set
        {
            if (!Nullable.Equals(_verticalSplitRatio, value))
            {
                _verticalSplitRatio = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public AppTab? LastTab
    {
        get => _lastTab;
        set
        {
            if (!Nullable.Equals(_lastTab, value))
            {
                _lastTab = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public bool? BulkAutoDeleteOriginals
    {
        get => _bulkAutoDeleteOriginals;
        set
        {
            if (!Nullable.Equals(_bulkAutoDeleteOriginals, value))
            {
                _bulkAutoDeleteOriginals = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public bool? BulkAutoEmptyRecycleBin
    {
        get => _bulkAutoEmptyRecycleBin;
        set
        {
            if (!Nullable.Equals(_bulkAutoEmptyRecycleBin, value))
            {
                _bulkAutoEmptyRecycleBin = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public bool? BulkAutoClearAfterRun
    {
        get => _bulkAutoClearAfterRun;
        set
        {
            if (!Nullable.Equals(_bulkAutoClearAfterRun, value))
            {
                _bulkAutoClearAfterRun = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public bool? BulkProfilesExpanded
    {
        get => _bulkProfilesExpanded;
        set
        {
            if (!Nullable.Equals(_bulkProfilesExpanded, value))
            {
                _bulkProfilesExpanded = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public bool? BulkOverwrite
    {
        get => _bulkOverwrite;
        set
        {
            if (!Nullable.Equals(_bulkOverwrite, value))
            {
                _bulkOverwrite = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public bool? BulkExactCut
    {
        get => _bulkExactCut;
        set
        {
            if (!Nullable.Equals(_bulkExactCut, value))
            {
                _bulkExactCut = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public bool? BulkReplaceOriginals
    {
        get => _bulkReplaceOriginals;
        set
        {
            if (!Nullable.Equals(_bulkReplaceOriginals, value))
            {
                _bulkReplaceOriginals = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public bool? SplitAutoDeleteSource
    {
        get => _splitAutoDeleteSource;
        set
        {
            if (!Nullable.Equals(_splitAutoDeleteSource, value))
            {
                _splitAutoDeleteSource = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public bool? SplitAutoEmptyRecycleBin
    {
        get => _splitAutoEmptyRecycleBin;
        set
        {
            if (!Nullable.Equals(_splitAutoEmptyRecycleBin, value))
            {
                _splitAutoEmptyRecycleBin = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public double? BulkHorizontalSplitRatio
    {
        get => _bulkHorizontalSplitRatio;
        set
        {
            if (!Nullable.Equals(_bulkHorizontalSplitRatio, value))
            {
                _bulkHorizontalSplitRatio = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public double? BulkVerticalSplitRatio
    {
        get => _bulkVerticalSplitRatio;
        set
        {
            if (!Nullable.Equals(_bulkVerticalSplitRatio, value))
            {
                _bulkVerticalSplitRatio = value;
                Save();
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<CutProfile> CutProfiles => _cutProfiles;

    /// <inheritdoc />
    public void SaveProfile(CutProfile profile) => SaveProfile(profile, sameEdit: false);

    /// <inheritdoc />
    public void SaveProfile(CutProfile profile, bool sameEdit)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var index = _cutProfiles.FindIndex(
            p => string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            if (!sameEdit)
            {
                Keep(_cutProfiles[index], profile);
            }

            _cutProfiles[index] = profile; // upsert-in-place (position preserved)
        }
        else
        {
            _cutProfiles.Add(profile);
        }

        Save();
    }

    /// <inheritdoc />
    public IReadOnlyList<CutProfileVersion> ProfileHistory(string name) =>
        !string.IsNullOrWhiteSpace(name) && _histories.TryGetValue(name, out var history)
            ? history
            : Array.Empty<CutProfileVersion>();

    /// <summary>T-333 — the cut <paramref name="replaced"/> gives way to <paramref name="next"/>: keep it, by the one rule.</summary>
    private void Keep(CutProfile replaced, CutProfile next)
    {
        var history = CutProfileHistory.Keep(ProfileHistory(replaced.Name), replaced, next, _now());
        if (history.Count > 0)
        {
            _histories[replaced.Name] = history;
        }
    }

    /// <inheritdoc />
    public bool LastWriteSucceeded { get; private set; } = true;

    /// <inheritdoc />
    public bool RenameProfile(string currentName, CutProfile renamed)
    {
        ArgumentNullException.ThrowIfNull(renamed);

        if (string.IsNullOrWhiteSpace(currentName))
        {
            return false;
        }

        var index = _cutProfiles.FindIndex(
            p => string.Equals(p.Name, currentName, StringComparison.OrdinalIgnoreCase));
        var taken = _cutProfiles.FindIndex(
            p => string.Equals(p.Name, renamed.Name, StringComparison.OrdinalIgnoreCase));
        if (index < 0 || (taken >= 0 && taken != index))
        {
            return false;
        }

        // T-333: the history follows the profile to its new name, keeping a cut this rename replaced.
        var current = _cutProfiles[index];
        Keep(current, renamed);
        if (_histories.Remove(current.Name, out var history))
        {
            _histories[renamed.Name] = history;
        }

        _cutProfiles[index] = renamed;
        Save();
        return true;
    }

    /// <inheritdoc />
    public bool MoveProfile(string name, int toIndex)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var from = _cutProfiles.FindIndex(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (from < 0)
        {
            return false;
        }

        var to = Math.Clamp(toIndex, 0, _cutProfiles.Count - 1);
        if (to == from)
        {
            return false;
        }

        var profile = _cutProfiles[from];
        _cutProfiles.RemoveAt(from);
        _cutProfiles.Insert(to, profile);
        Save();
        return true;
    }

    /// <inheritdoc />
    public void DeleteProfile(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        // Capture the matching profile BEFORE removing, so the cascade can also clean up a thumbnail
        // whose stored path diverges from the recomputed safe-name path (e.g. a directly-set path).
        var removedProfile = _cutProfiles.FirstOrDefault(
            p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

        var removed = _cutProfiles.RemoveAll(
            p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (removed > 0)
        {
            _histories.Remove(name); // T-333: a later profile of this name starts with none

            // T-106 cascade: best-effort delete the profile's thumbnail file(s). Both calls never throw
            // (missing/locked file is swallowed) so a thumbnail problem can never break the profile delete.
            _thumbnailStore?.Delete(name);
            if (removedProfile?.ThumbnailPath is { } thumbnailPath)
            {
                _thumbnailStore?.DeleteByPath(thumbnailPath);
            }

            Save();
        }
    }

    /// <summary>
    /// The default per-user settings file: <c>%APPDATA%/VideoSplitJoiner/settings.json</c>. Falls back
    /// to the OS temp folder when the app-data path cannot be resolved (rare — headless / restricted).
    /// </summary>
    /// <summary>
    /// Redirects <see cref="DefaultFilePath"/> away from the user's real profile (T-140).
    ///
    /// <para><b>Why this exists.</b> <c>SplitViewModel</c> and <c>JoinViewModel</c> default their settings
    /// dependency to <c>new AppSettings()</c>, which resolves here. Around fifteen tests construct those
    /// view models without injecting a settings store and then load a fixture path, whose setter calls
    /// <c>Save()</c> - so running the suite OVERWROTE the real
    /// <c>%APPDATA%/VideoSplitJoiner/settings.json</c>, wiping the user's last-used folders and layout.
    /// It was found by reading a real machine's settings file and seeing test fixture paths in it.</para>
    ///
    /// <para>Fixing only the call sites would leave the trap armed for the next test that forgets. The
    /// test assembly sets this once, so a missed injection is inert rather than destructive.</para>
    /// </summary>
    public static string? DefaultFilePathOverride { get; set; }

    public static string DefaultFilePath()
    {
        if (DefaultFilePathOverride is { Length: > 0 } redirected)
        {
            return redirected;
        }

        var root = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrEmpty(root))
        {
            root = Path.GetTempPath();
        }

        return Path.Combine(root, AppFolderName, FileName);
    }

    /// <summary>
    /// Read the settings file into memory. Missing file → defaults; corrupt / unreadable JSON →
    /// defaults, swallowed. Never throws.
    /// </summary>
    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath))
            {
                return;
            }

            var json = File.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(json))
            {
                return;
            }

            var dto = JsonSerializer.Deserialize<SettingsDto>(json, SerializerOptions);
            if (dto is not null)
            {
                _lastInputDir = NullIfBlank(dto.LastInputDir);
                _lastOutputDir = NullIfBlank(dto.LastOutputDir);
                _layoutMode = ParseLayoutMode(dto.LayoutMode);
                _horizontalSplitRatio = ClampRatio(dto.HorizontalSplitRatio);
                _verticalSplitRatio = ClampRatio(dto.VerticalSplitRatio);
                // T-143: an unrecognised stored value (a hand-edited file, a build with fewer tabs)
                // falls back to Split rather than throwing or opening on nothing.
                _lastTab = Enum.IsDefined(typeof(AppTab), dto.LastTab ?? -1) ? (AppTab)dto.LastTab!.Value : null;
                _bulkAutoDeleteOriginals = dto.BulkAutoDeleteOriginals;   // absent -> null -> OFF
                _bulkAutoEmptyRecycleBin = dto.BulkAutoEmptyRecycleBin;
                _bulkAutoClearAfterRun = dto.BulkAutoClearAfterRun;       // absent -> null -> OFF
                _bulkProfilesExpanded = dto.BulkProfilesExpanded;         // absent -> null -> OPEN (T-252)
                _bulkOverwrite = dto.BulkOverwrite;                       // absent -> null -> OFF (T-186)
                _bulkExactCut = dto.BulkExactCut;                         // absent -> null -> OFF (T-186)
                _bulkReplaceOriginals = dto.BulkReplaceOriginals;         // absent -> null -> OFF (T-186)
                _splitAutoDeleteSource = dto.SplitAutoDeleteSource;     // absent -> null -> OFF
                _splitAutoEmptyRecycleBin = dto.SplitAutoEmptyRecycleBin; // absent -> null -> OFF
                _bulkHorizontalSplitRatio = ClampRatio(dto.BulkHorizontalSplitRatio); // absent (older file) → null → default
                _bulkVerticalSplitRatio = ClampRatio(dto.BulkVerticalSplitRatio);
                _cutProfiles = MapProfiles(dto.CutProfiles, _histories); // missing/empty field → empty list (older files safe)
            }
        }
        catch
        {
            // Corrupt / unreadable settings must never crash the app — fall back to defaults.
            _lastInputDir = null;
            _lastOutputDir = null;
            _layoutMode = LayoutMode.Horizontal;
            _horizontalSplitRatio = null;
            _verticalSplitRatio = null;
            _bulkHorizontalSplitRatio = null;
            _bulkVerticalSplitRatio = null;
            _cutProfiles = new List<CutProfile>();
            _histories.Clear();
        }
    }

    /// <summary>
    /// Map the persisted cut-profile DTOs to validated <see cref="CutProfile"/> records. Robust by
    /// design — a null field (older file that predates the feature) yields an empty list, and any single
    /// malformed entry (blank name, NaN/negative offset, a value the record's own validation rejects) is
    /// SKIPPED rather than crashing the load, so one bad row never loses the good ones. Deduped by name
    /// (case-insensitive, first occurrence wins) to match the upsert contract.
    /// </summary>
    private static List<CutProfile> MapProfiles(
        List<CutProfileDto>? dtos, Dictionary<string, IReadOnlyList<CutProfileVersion>> histories)
    {
        var result = new List<CutProfile>();
        if (dtos is null)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dto in dtos)
        {
            var name = NullIfBlank(dto?.Name);
            if (name is null || !TryToSeconds(dto!.IntroSeconds, out var intro))
            {
                continue;
            }

            TimeSpan? outro = null;
            if (dto.OutroSeconds is double outroSeconds)
            {
                // A finite, non-negative value can STILL be outside TimeSpan's range (e.g. 1e300), and
                // TimeSpan.FromSeconds would throw. That throw used to escape this loop and abort the whole
                // load, so ONE corrupt row silently wiped every saved profile. Range is validated up front.
                if (!TryToSeconds(outroSeconds, out var parsedOutro))
                {
                    continue;
                }

                outro = parsedOutro;
            }

            CutProfile profile;
            try
            {
                // T-106: an absent thumbnailPath (older file) → null; the record normalizes blank → null.
                profile = new CutProfile(name, intro, outro, NullIfBlank(dto.ThumbnailPath));
            }
            catch
            {
                continue; // the record's own validation rejected it — skip, don't crash the load
            }

            if (seen.Add(profile.Name))
            {
                result.Add(profile);

                // T-333: a skipped or duplicate row takes its history with it.
                var history = MapHistory(dto.History);
                if (history.Count > 0)
                {
                    histories[profile.Name] = history;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// T-333 (D6) — a profile's earlier cuts, from the raw <c>history</c> value. Only an array is read; each entry stands
    /// alone, so a damaged one costs only itself. The file's order is kept (never sorted by date: a clock may have been
    /// set back), a cut listed twice keeps its first entry, and only the first
    /// <see cref="CutProfileHistory.MaxVersions"/> readable ones are kept.
    /// </summary>
    private static IReadOnlyList<CutProfileVersion> MapHistory(JsonElement? history)
    {
        var kept = new List<CutProfileVersion>();
        if (history is not { ValueKind: JsonValueKind.Array } entries)
        {
            return kept;
        }

        foreach (var entry in entries.EnumerateArray())
        {
            if (kept.Count == CutProfileHistory.MaxVersions)
            {
                break;
            }

            try
            {
                if (TryReadVersion(entry, out var version)
                    && !kept.Any(v => v.IntroFromStart == version.IntroFromStart && v.OutroFromEnd == version.OutroFromEnd))
                {
                    kept.Add(version);
                }
            }
            catch
            {
                // GetString throws on a lone surrogate, and a throw that left MapProfiles would empty the whole profile
                // list, which the next save then writes. One unreadable entry costs only itself.
            }
        }

        return kept;
    }

    private static bool TryReadVersion(JsonElement entry, out CutProfileVersion version)
    {
        version = null!;
        if (entry.ValueKind != JsonValueKind.Object
            || !entry.TryGetProperty("introSeconds", out var introValue)
            || !TryReadSeconds(introValue, out var intro))
        {
            return false;
        }

        TimeSpan? outro = null;
        if (entry.TryGetProperty("outroSeconds", out var outroValue) && outroValue.ValueKind != JsonValueKind.Null)
        {
            if (!TryReadSeconds(outroValue, out var parsed))
            {
                return false;
            }

            outro = parsed;
        }

        if (!entry.TryGetProperty("replacedUtc", out var dateValue)
            || dateValue.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(
                dateValue.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var replacedAt))
        {
            return false;
        }

        version = new CutProfileVersion(intro, outro, replacedAt);
        return true;
    }

    private static bool TryReadSeconds(JsonElement value, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        return value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out var seconds)
            && TryToSeconds(seconds, out result);
    }

    /// <summary>T-333 — the <c>history</c> value of one profile's entry, or null (the key is omitted) when it has none.</summary>
    private JsonElement? HistoryOnDisk(string name) =>
        !_histories.TryGetValue(name, out var history)
            ? null
            : JsonSerializer.SerializeToElement(
                history.Select(v => new CutVersionDto
                {
                    IntroSeconds = v.IntroFromStart.TotalSeconds,
                    OutroSeconds = v.OutroFromEnd?.TotalSeconds,
                    ReplacedUtc = v.ReplacedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                }).ToList(),
                SerializerOptions);

    private static bool IsFiniteNonNegative(double value) =>
        !double.IsNaN(value) && !double.IsInfinity(value) && value >= 0;

    /// <summary>
    /// Convert a persisted seconds value to a <see cref="TimeSpan"/>, rejecting anything
    /// <see cref="TimeSpan.FromSeconds(double)"/> could not represent — NaN, infinity, negative, OR a
    /// finite-but-out-of-range magnitude such as <c>1e300</c>. The last case is the one that mattered:
    /// it passes a naive finite/non-negative check yet throws on conversion, and that throw used to
    /// escape the profile-mapping loop and take every VALID sibling profile down with it. The value is read back to the
    /// nearest tick (<see cref="SecondsCodec"/>, T-271), not truncated as <see cref="TimeSpan.FromSeconds(double)"/> does.
    /// </summary>
    private static bool TryToSeconds(double value, out TimeSpan result)
    {
        result = TimeSpan.Zero;
        if (!IsFiniteNonNegative(value) || value > TimeSpan.MaxValue.TotalSeconds)
        {
            return false;
        }

        try
        {
            return SecondsCodec.TryToTimeSpan(value, out result);
        }
        catch (OverflowException)
        {
            return false; // belt-and-braces: never let a corrupt row abort the load
        }
    }

    /// <summary>
    /// Parse the persisted layout string case-insensitively; anything missing/unknown → the
    /// <see cref="LayoutMode.Horizontal"/> default (first launch / legacy file / typo never crashes).
    /// </summary>
    private static LayoutMode ParseLayoutMode(string? value) =>
        string.Equals(value, nameof(LayoutMode.Vertical), StringComparison.OrdinalIgnoreCase)
            ? LayoutMode.Vertical
            : LayoutMode.Horizontal;

    /// <summary>
    /// Keep a persisted split-ratio inside a sane band (0.05..0.95) so a corrupt/out-of-range value can
    /// never wedge a pane to zero. Null / NaN / infinity → null (use the default).
    /// </summary>
    private static double? ClampRatio(double? value)
    {
        if (value is not double v || double.IsNaN(v) || double.IsInfinity(v))
        {
            return null;
        }

        return Math.Clamp(v, 0.05, 0.95);
    }

    /// <summary>
    /// Persist the current state best-effort via temp-then-rename. An unwritable dir / locked file is
    /// swallowed — the value stays in memory for the session. Never throws.
    /// </summary>
    private void Save()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var dto = new SettingsDto
            {
                LastInputDir = _lastInputDir,
                LastOutputDir = _lastOutputDir,
                LayoutMode = _layoutMode.ToString(),
                HorizontalSplitRatio = _horizontalSplitRatio,
                VerticalSplitRatio = _verticalSplitRatio,
                LastTab = (int?)_lastTab,
                BulkAutoDeleteOriginals = _bulkAutoDeleteOriginals,
                SplitAutoDeleteSource = _splitAutoDeleteSource,
                SplitAutoEmptyRecycleBin = _splitAutoEmptyRecycleBin,
                BulkAutoEmptyRecycleBin = _bulkAutoEmptyRecycleBin,
                BulkAutoClearAfterRun = _bulkAutoClearAfterRun,
                BulkProfilesExpanded = _bulkProfilesExpanded,
                BulkOverwrite = _bulkOverwrite,
                BulkExactCut = _bulkExactCut,
                BulkReplaceOriginals = _bulkReplaceOriginals,
                BulkHorizontalSplitRatio = _bulkHorizontalSplitRatio,
                BulkVerticalSplitRatio = _bulkVerticalSplitRatio,
                // Null (not an empty array) when there are none, so the key is omitted entirely
                // (JsonIgnoreCondition.WhenWritingNull) — an older/empty file stays byte-clean.
                CutProfiles = _cutProfiles.Count == 0
                    ? null
                    : _cutProfiles.Select(p => new CutProfileDto
                    {
                        Name = p.Name,
                        IntroSeconds = p.IntroFromStart.TotalSeconds,
                        OutroSeconds = p.OutroFromEnd?.TotalSeconds,
                        // T-106: persist the PATH only (never image bytes); null → key omitted (byte-clean).
                        ThumbnailPath = p.ThumbnailPath,
                        History = HistoryOnDisk(p.Name),
                    }).ToList(),
            };

            var json = JsonSerializer.Serialize(dto, SerializerOptions);

            // Temp-then-rename so a crash mid-write can't replace a good file with a half-written one.
            var tempPath = _filePath + ".tmp";
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            if (File.Exists(_filePath))
            {
                File.Replace(tempPath, _filePath, destinationBackupFileName: null);
            }
            else
            {
                File.Move(tempPath, _filePath);
            }

            LastWriteSucceeded = true;
        }
        catch
        {
            // Best-effort: an unwritable dir / locked file leaves the value in memory only.
            LastWriteSucceeded = false;
            TryDeleteTemp();
        }
    }

    private void TryDeleteTemp()
    {
        try
        {
            var tempPath = _filePath + ".tmp";
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
        catch
        {
            // Nothing more we can do; ignore.
        }
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    /// On-disk shape: <c>{ "lastInputDir": "...", "lastOutputDir": "...", "layoutMode": "Horizontal",
    /// "horizontalSplitRatio": 0.7, "verticalSplitRatio": 0.62 }</c>. Every field is nullable so an
    /// older file (missing the newer keys) round-trips to the documented defaults.
    /// </summary>
    private sealed class SettingsDto
    {
        [JsonPropertyName("lastInputDir")]
        public string? LastInputDir { get; set; }

        [JsonPropertyName("lastOutputDir")]
        public string? LastOutputDir { get; set; }

        [JsonPropertyName("layoutMode")]
        public string? LayoutMode { get; set; }

        [JsonPropertyName("horizontalSplitRatio")]
        public double? HorizontalSplitRatio { get; set; }

        [JsonPropertyName("verticalSplitRatio")]
        public double? VerticalSplitRatio { get; set; }

        /// <summary>
        /// The Bulk Cut tab's per-axis split ratios (G-039 / T-112) — separate keys from the Split-tab
        /// ratios above so the two tabs never share a persisted split. Absent in older files → <c>null</c>
        /// → the Bulk default (backward-compatible additive fields; null is omitted on write).
        /// </summary>
        [JsonPropertyName("bulkHorizontalSplitRatio")]
        public double? BulkHorizontalSplitRatio { get; set; }

        /// <summary>T-143 - the last-used screen. Absent in older files => null => Split.</summary>
        [JsonPropertyName("lastTab")]
        public int? LastTab { get; set; }

        public bool? BulkAutoDeleteOriginals { get; set; }

        public bool? SplitAutoDeleteSource { get; set; }

        public bool? SplitAutoEmptyRecycleBin { get; set; }

        public bool? BulkAutoEmptyRecycleBin { get; set; }

        public bool? BulkAutoClearAfterRun { get; set; }

        public bool? BulkProfilesExpanded { get; set; }

        public bool? BulkOverwrite { get; set; }

        public bool? BulkExactCut { get; set; }

        public bool? BulkReplaceOriginals { get; set; }

        [JsonPropertyName("bulkVerticalSplitRatio")]
        public double? BulkVerticalSplitRatio { get; set; }

        /// <summary>
        /// The saved cut profiles (T-102). Absent in older files → <c>null</c> → an empty list on load
        /// (never a crash, no loss of the sibling folder/layout/ratio fields).
        /// </summary>
        [JsonPropertyName("cutProfiles")]
        public List<CutProfileDto>? CutProfiles { get; set; }
    }

    /// <summary>
    /// On-disk shape of one cut profile (T-102): the name plus the two offsets as SECONDS (double) — a
    /// stable, human-readable JSON form (never TimeSpan ticks). <c>outroSeconds</c> is nullable
    /// (<c>null</c> ⇒ keep runs to EOF, no tail trim). <c>thumbnailPath</c> (T-106) is an optional PATH
    /// string to the profile's thumbnail image — never image bytes; absent in older files → <c>null</c>
    /// (backward-compatible additive field), and null is omitted on write (WhenWritingNull) so a
    /// no-thumbnail profile stays byte-clean.
    /// </summary>
    private sealed class CutProfileDto
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("introSeconds")]
        public double IntroSeconds { get; set; }

        [JsonPropertyName("outroSeconds")]
        public double? OutroSeconds { get; set; }

        [JsonPropertyName("thumbnailPath")]
        public string? ThumbnailPath { get; set; }

        /// <summary>
        /// T-333 — the profile's earlier cuts, read RAW and picked apart by <c>MapHistory</c>: a value of the wrong kind
        /// in a typed property makes the whole file fail to load, saved profiles included. Null (never an undefined
        /// element, which would throw inside <c>Save</c>'s catch and stop every setting being written) omits the key.
        /// </summary>
        [JsonPropertyName("history")]
        public JsonElement? History { get; set; }
    }

    /// <summary>On-disk shape of one earlier cut (T-333): the offsets as seconds, the date as an ISO 8601 UTC string.</summary>
    private sealed class CutVersionDto
    {
        [JsonPropertyName("introSeconds")]
        public double IntroSeconds { get; set; }

        [JsonPropertyName("outroSeconds")]
        public double? OutroSeconds { get; set; }

        [JsonPropertyName("replacedUtc")]
        public string? ReplacedUtc { get; set; }
    }
}
