using System.Collections.Generic;
using VideoSplitJoiner.Core.Profiles;

namespace VideoSplitJoiner.App.Settings;

/// <summary>
/// The app-wide layout axis (D-001 / T-081). <see cref="Horizontal"/> is the original landscape
/// two-column layout (video/timeline left, tools right); <see cref="Vertical"/> is the portrait
/// stacked layout (video/timeline top, tools below). Persisted in settings and restored on startup.
/// </summary>
/// <summary>
/// Which screen the app reopens on (T-143). A NAMED value rather than the raw tab index: an int silently
/// points at the wrong screen the moment tabs are reordered, and a stored int from a future build with
/// fewer tabs has no safe meaning.
/// </summary>
public enum AppTab
{
    /// <summary>The Split screen - the default, and the fallback for anything unrecognised.</summary>
    Split = 0,

    /// <summary>The Join screen.</summary>
    Join = 1,

    /// <summary>The Bulk Cut screen.</summary>
    BulkCut = 2,
}

public enum LayoutMode
{
    /// <summary>Landscape two-column layout — the default (today's behavior / missing setting).</summary>
    Horizontal = 0,

    /// <summary>Portrait stacked layout — video/timeline on top, tool panel below.</summary>
    Vertical = 1,
}

/// <summary>
/// Persistent, cross-session app preferences (T-038). Deliberately tiny — the two "remember
/// where I was" folders plus the D-001 vertical-monitor layout state — but shaped so more keys can
/// be added later without a contract change.
/// <para>
/// The folder accessors are paths (nullable = "never set / unknown"). Setting any value persists it
/// best-effort immediately; a persistence failure is swallowed and the value stays in memory for the
/// session (never crashes the caller). Reads never throw.
/// </para>
/// </summary>
public interface IAppSettings
{
    /// <summary>The folder the last input file was chosen from, or <c>null</c> if never set.</summary>
    string? LastInputDir { get; set; }

    /// <summary>The folder the last output was written to, or <c>null</c> if never set.</summary>
    string? LastOutputDir { get; set; }

    /// <summary>
    /// The persisted layout axis (D-001 / T-081) — <see cref="LayoutMode.Horizontal"/> by default
    /// (first launch / missing setting). Setting it persists immediately, like the folder accessors.
    /// </summary>
    LayoutMode LayoutMode { get; set; }

    /// <summary>
    /// The remembered split-ratio for the HORIZONTAL layout — the video-column fraction of the total
    /// width (0..1), so a flip back to horizontal restores the user's last drag. <c>null</c> = use the
    /// default. Kept independent from <see cref="VerticalSplitRatio"/> so flipping never distorts the
    /// other axis (D6). Setting it persists immediately.
    /// </summary>
    double? HorizontalSplitRatio { get; set; }

    /// <summary>
    /// The remembered split-ratio for the VERTICAL layout — the video-block fraction of the total
    /// height (0..1). <c>null</c> = use the default (≈0.62). Independent of
    /// <see cref="HorizontalSplitRatio"/> (D6). Setting it persists immediately.
    /// </summary>
    double? VerticalSplitRatio { get; set; }

    /// <summary>
    /// The remembered split-ratio for the Bulk Cut tab's HORIZONTAL (side-by-side) layout — the
    /// preview-pane fraction of the total width (0..1) when the pane sits BESIDE the row-list
    /// (G-039 / T-112). Kept SEPARATE from <see cref="HorizontalSplitRatio"/> (Split's video↔tools
    /// ratio) so dragging the Bulk split never distorts the Split tab's split, and vice-versa.
    /// <c>null</c> = use the Bulk default. Independent of <see cref="BulkVerticalSplitRatio"/> (D6).
    /// Setting it persists immediately.
    /// </summary>
    /// <summary>
    /// T-156 — delete each original automatically once a batch finishes with no failed rows.
    ///
    /// <para>Reclaiming space is otherwise two manual steps after every batch, which matters when the
    /// disk fills mid-session. Null/absent = OFF: a destructive default is not a default.</para>
    /// </summary>
    bool? BulkAutoDeleteOriginals { get; set; }

    /// <summary>
    /// T-156 — empty the Recycle Bin after an automatic delete, because binning alone frees no space.
    ///
    /// <para><b>Combined with <see cref="BulkAutoDeleteOriginals"/> this is permanent deletion with no
    /// undo</b>, so it is meaningless (and refused) on its own, defaults OFF, and is gated behind an
    /// explicit confirmation. Everything that makes deleting originals safe rests on the file still
    /// being in the bin afterwards.</para>
    /// </summary>
    bool? BulkAutoEmptyRecycleBin { get; set; }

    /// <summary>
    /// T-171 (G-055) — clear the Bulk Cut row list automatically once a batch finishes cleanly, keeping the
    /// run's report on screen.
    ///
    /// <para>Not destructive — it discards screen state, never a file — but still null/absent = OFF: a first
    /// run must not make the list vanish before the user knows the option exists.</para>
    /// </summary>
    bool? BulkAutoClearAfterRun { get; set; }

    /// <summary>
    /// T-252 — whether the Bulk Cut <b>Profiles</b> card is open (<c>true</c>) or folded to its title line
    /// (<c>false</c>), remembered across launches.
    ///
    /// <para>null/absent = <b>open</b> (shown) — a first launch after an upgrade must not hide a card the user
    /// knows is there. Only the user's own toggle ever writes it; the app never folds or opens the card.</para>
    /// </summary>
    bool? BulkProfilesExpanded { get; set; }

    /// <summary>
    /// T-186 — Bulk Cut's <b>Overwrite existing output</b>, remembered. Destructive — it writes over an existing
    /// <c>_trimmed</c> file in place, with no confirmation and no Recycle Bin — so null/absent = OFF, and while it is
    /// on (and Replace originals is off) a red note in the footer names it before Run.
    /// </summary>
    bool? BulkOverwrite { get; set; }

    /// <summary>
    /// T-186 — Bulk Cut's <b>Exact cut</b>, remembered. Not destructive (a precision choice). Null/absent = OFF: the
    /// lossless keyframe cut stays the default an older settings file gets.
    /// </summary>
    bool? BulkExactCut { get; set; }

    /// <summary>
    /// T-186 — Bulk Cut's <b>Replace originals</b>, remembered. Destructive, so null/absent = OFF; remembering it
    /// removes no safeguard — every batch still asks before it replaces anything, and replaced originals go to the
    /// Recycle Bin.
    /// </summary>
    bool? BulkReplaceOriginals { get; set; }

    /// <summary>
    /// T-163 (G-052) — delete the SPLIT source automatically once a split finishes cleanly.
    ///
    /// <para>Deliberately separate from <see cref="BulkAutoDeleteOriginals"/>: arming one screen must
    /// not silently arm the other. Null/absent = OFF — a destructive default is not a default.</para>
    /// </summary>
    bool? SplitAutoDeleteSource { get; set; }

    /// <summary>
    /// T-163 (G-052) — empty the Recycle Bin after an automatic split-source delete.
    ///
    /// <para><b>Combined with <see cref="SplitAutoDeleteSource"/> this is permanent deletion with no
    /// undo</b>, so it is meaningless (and refused) on its own, defaults OFF, and is gated behind an
    /// explicit confirmation.</para>
    /// </summary>
    bool? SplitAutoEmptyRecycleBin { get; set; }

    /// <summary>
    /// The screen the app was last on (T-143), restored on startup beside <see cref="LayoutMode"/>.
    /// <c>null</c> = never recorded / an older settings file, which reads as <see cref="AppTab.Split"/>.
    /// </summary>
    AppTab? LastTab { get; set; }

    double? BulkHorizontalSplitRatio { get; set; }

    /// <summary>
    /// The remembered split-ratio for the Bulk Cut tab's VERTICAL (stacked) layout — the preview-pane
    /// fraction of the total height (0..1) when the pane stacks ABOVE the row-list (G-039 / T-112).
    /// Kept SEPARATE from <see cref="VerticalSplitRatio"/> (Split's ratio) to avoid cross-tab coupling.
    /// <c>null</c> = use the Bulk default. Independent of <see cref="BulkHorizontalSplitRatio"/> (D6).
    /// Setting it persists immediately.
    /// </summary>
    double? BulkVerticalSplitRatio { get; set; }

    /// <summary>
    /// The saved reusable cut profiles (G-037 / T-102) — a named intro-from-start + optional
    /// outro-from-end that can be applied to any Bulk Cut row/batch. The list order is the user's: a new name is
    /// appended at the end and <see cref="MoveProfile"/> moves one (T-316). Deduped by
    /// <see cref="CutProfile.Name"/> (case-insensitive). Empty when none are saved / on a first launch or
    /// a legacy settings file that predates the feature. Read-only — mutate via <see cref="SaveProfile"/>
    /// / <see cref="RenameProfile"/> / <see cref="MoveProfile"/> / <see cref="DeleteProfile"/>.
    /// </summary>
    IReadOnlyList<CutProfile> CutProfiles { get; }

    /// <summary>
    /// Upsert a cut profile by <see cref="CutProfile.Name"/> (case-insensitive): an existing profile with
    /// the same name is replaced in place (position preserved), otherwise the profile is appended.
    /// Persists immediately, best-effort, like the other setters (a write failure keeps the change in
    /// memory for the session and never throws to the caller).
    /// <para>T-333 — a replaced entry's intro and outro are kept in its <see cref="ProfileHistory"/> by
    /// <see cref="CutProfileHistory.Keep"/>.</para>
    /// </summary>
    void SaveProfile(CutProfile profile);

    /// <summary>
    /// T-333 (D2) — <see cref="SaveProfile(CutProfile)"/>, with the history left as it is when
    /// <paramref name="sameEdit"/> is true: the later moves of one edit add no version. The default keeps no history at
    /// all, so it is an ordinary save.
    /// </summary>
    void SaveProfile(CutProfile profile, bool sameEdit) => SaveProfile(profile);

    /// <summary>
    /// T-333 — the earlier cuts of the profile named <paramref name="name"/> (case-insensitive), newest first: each
    /// the intro and outro it had before a save replaced them. Empty for a null, blank or unknown name.
    /// </summary>
    IReadOnlyList<CutProfileVersion> ProfileHistory(string name) => Array.Empty<CutProfileVersion>();

    /// <summary>
    /// T-314 — replace the cut profile named <paramref name="currentName"/> (case-insensitive) with
    /// <paramref name="renamed"/> <b>at its index</b>, so it keeps its place in the list, and persist once.
    /// <see cref="SaveProfile"/> cannot do this: a new name appends. Returns <c>false</c>, writing nothing, for a
    /// null or blank current name, a current name no profile has, or a new name a DIFFERENT profile already has
    /// (case-insensitive): a rename never merges into or overwrites another profile. No picture file is touched.
    /// </summary>
    /// <exception cref="System.ArgumentNullException"><paramref name="renamed"/> is null.</exception>
    bool RenameProfile(string currentName, CutProfile renamed);

    /// <summary>
    /// T-316 — move the cut profile named <paramref name="name"/> (case-insensitive) so that it ends at
    /// <paramref name="toIndex"/>, clamped to the list, and persist once. The profile itself is not rebuilt. Returns
    /// <c>false</c>, writing nothing, for a null or blank name, a name no profile has, or a position it already has.
    /// A failed write keeps the new order in memory and still returns <c>true</c>.
    /// </summary>
    bool MoveProfile(string name, int toIndex);

    /// <summary>
    /// T-314 — whether the last write reached the file. A write is best-effort (a failure keeps the change in memory
    /// only), so a caller about to delete a file the written settings no longer name asks this first.
    /// </summary>
    bool LastWriteSucceeded => true;

    /// <summary>
    /// Delete the cut profile whose <see cref="CutProfile.Name"/> matches <paramref name="name"/>
    /// (case-insensitive). A no-op (no persist) when nothing matches / the name is blank. Persists
    /// immediately, best-effort, like the other setters.
    /// </summary>
    void DeleteProfile(string name);
}
