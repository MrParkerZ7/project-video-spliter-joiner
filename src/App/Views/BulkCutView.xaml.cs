using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using Microsoft.Win32;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.Core.Bulk;
using VideoSplitJoiner.Core.Profiles;

namespace VideoSplitJoiner.App.Views;

/// <summary>
/// Code-behind for the Bulk Cut screen (D-004 / T-097). Keeps only the GUI plumbing here — the
/// file-dialog + drag-drop (mirroring <see cref="JoinView"/>), the per-row outro / time-edit gestures
/// that route to the WPF-free <see cref="BulkItemViewModel"/>, the aggregate + per-row error/folder OS
/// glue (via <see cref="ErrorActions"/>), and the failed-row jump. All batch logic lives in
/// <see cref="BulkCutViewModel"/>; the dual-handle scrub bar is the separate view-only
/// <see cref="BulkRowScrubView"/>.
/// </summary>
public partial class BulkCutView : UserControl
{
    public BulkCutView()
    {
        InitializeComponent();

        // T-123: supply the real confirmation for the destructive replace-originals run. The VM defaults
        // to REFUSING, so forgetting this wiring can never silently destroy a user's masters.
        DataContextChanged += (_, e) =>
        {
            if (e.NewValue is BulkCutViewModel vm)
            {
                // T-253: a run pressed while rows still scan says "up to N" - a row its scan shows cannot be cut is left out.
                vm.ConfirmReplaceOriginals = count => ConfirmReplaceOriginals(count, vm.RunWaitsForScans);
                vm.ConfirmDeleteOriginals = ConfirmDeleteOriginals;

                // T-147: the profile backup/restore file pickers and the overwrite gate. The VM defaults
                // to KEEPING existing profiles on a collision, so a missing wiring can never silently
                // overwrite someone's profiles.
                vm.ConfirmPermanentDeletion = ConfirmPermanentDeletion;
                vm.EmptyRecycleBinAction = () => VideoSplitJoiner.App.Io.ShellRecycleBin.EmptyBin();
                vm.ChooseProfileExportPath = ChooseProfileExportPath;
                vm.ChooseProfileImportPath = ChooseProfileImportPath;
                vm.ConfirmProfileOverwrite = ConfirmProfileOverwrite;
            }
        };
    }

    /// <summary>
    /// Block for an explicit, COUNTED confirmation before a batch replaces originals (T-123). Defaults
    /// to No, so an accidental Enter/Escape does not destroy anything.
    /// </summary>
    /// <summary>
    /// T-144 - the delete-originals gate. Names the count AND the space reclaimed (that is the point of
    /// the feature), says plainly that the files go to the Recycle Bin, and defaults to No.
    /// </summary>
    private static bool ConfirmDeleteOriginals(int count, long bytes)
    {
        var noun = count == 1 ? "original" : "originals";
        var size = bytes >= 1024L * 1024 * 1024
            ? string.Format(CultureInfo.InvariantCulture, "{0:0.#} GB", bytes / 1024d / 1024d / 1024d)
            : string.Format(CultureInfo.InvariantCulture, "{0} MB", Math.Max(1, bytes / 1024 / 1024));

        var result = MessageBox.Show(
            $"Send {count} {noun} to the Recycle Bin, freeing about {size}?" + Environment.NewLine + Environment.NewLine +
            "Only videos that were trimmed successfully and whose trimmed file is still on disk are " +
            "included. Nothing is deleted permanently - you can restore them from the Recycle Bin.",
            "Delete originals?",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        return result == MessageBoxResult.Yes;
    }

    /// <summary>T-147 - where to write the profile backup. Null cancels.</summary>
    private static string? ChooseProfileExportPath()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Back up cut profiles",
            Filter = "Profile backup|*.json|All files|*.*",
            DefaultExt = ".json",
            FileName = "cut-profiles-" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".json",
            OverwritePrompt = true,
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    /// <summary>T-147 - which backup to restore. Null cancels.</summary>
    private static string? ChooseProfileImportPath()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Restore cut profiles",
            Filter = "Profile backup|*.json|All files|*.*",
            CheckFileExists = true,
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    /// <summary>
    /// T-147 - a restore must never quietly cost someone the profiles they already had. Names the count,
    /// spells out both outcomes, and defaults to KEEPING what is already there.
    /// </summary>
    private static bool ConfirmProfileOverwrite(int count)
    {
        var noun = count == 1 ? "profile" : "profiles";
        var result = MessageBox.Show(
            $"This backup contains {count} {noun} with the same name as one you already have." +
            Environment.NewLine + Environment.NewLine +
            "Yes - overwrite them with the backup's version." + Environment.NewLine +
            "No - keep yours, and import only the profiles that are new.",
            "Overwrite existing profiles?",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        return result == MessageBoxResult.Yes;
    }

    /// <summary>
    /// T-156 — asked ONCE, before permanent deletion is armed. The VM defaults to refusing, so a missing
    /// wiring can never turn this on by itself.
    /// </summary>
    private static bool ConfirmPermanentDeletion()
    {
        var result = MessageBox.Show(
            "Originals will be deleted PERMANENTLY after each successful batch." + Environment.NewLine +
            "They cannot be restored." + Environment.NewLine + Environment.NewLine +
            "This also empties the whole Recycle Bin, including files deleted by other programs." +
            Environment.NewLine + Environment.NewLine +
            "Turn this on?",
            "Delete originals permanently?",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        return result == MessageBoxResult.Yes;
    }

    /// <summary>
    /// The Replace-originals question (T-123). <paramref name="upTo"/> (T-253) says "up to" when the run will wait for scans
    /// that may leave rows out, so the count stays true.
    /// </summary>
    internal static string ReplaceConfirmationText(int count, bool upTo)
    {
        var noun = count == 1 ? "file" : "files";
        var amount = upTo ? "up to " + count.ToString(System.Globalization.CultureInfo.InvariantCulture) : count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"This will REPLACE {amount} original {noun} with the trimmed result." + Environment.NewLine + Environment.NewLine +
            "Each replaced original is sent to the Recycle Bin, so you can restore it if something " +
            "looks wrong. Continue?";
    }

    private static bool ConfirmReplaceOriginals(int count, bool upTo)
    {
        var result = MessageBox.Show(
            ReplaceConfirmationText(count, upTo),
            "Replace originals?",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        return result == MessageBoxResult.Yes;
    }

    // ---- Add-files picker (mirror JoinView.ShowAddFilesPicker) -------------------------------

    /// <summary>
    /// Open the Bulk multiselect file picker and add the chosen videos. Public so the shared tab-strip
    /// Load button on the MainWindow can drive this screen's picker (T-088 placement).
    /// </summary>
    public void ShowAddFilesPicker()
    {
        if (DataContext is not BulkCutViewModel vm)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Select videos to bulk-trim",
            // T-158: derived from VideoFileFilter, never hand-typed - the two doors into this screen
            // must offer and accept the same set.
            Filter = VideoFileFilter.DialogFilter,
            CheckFileExists = true,
            Multiselect = true,
        };

        var lastInputDir = vm.Settings.LastInputDir;
        if (!string.IsNullOrWhiteSpace(lastInputDir) && Directory.Exists(lastInputDir))
        {
            dialog.InitialDirectory = lastInputDir;
        }

        if (dialog.ShowDialog() == true)
        {
            // T-158: same counting entry point as the drop path — see SplitView for why.
            _ = vm.AddDroppedFilesAsync(dialog.FileNames);
        }
    }

    // ---- Drag-drop (mirror JoinView) --------------------------------------------------------

    private void OnDragOver(object sender, DragEventArgs e)
    {
        // T-316 (D3): a chip being dragged is answered by where the pointer is, and leaves the file-drop scrim and its trace alone.
        if (IsProfileDrag(e.Data))
        {
            AnswerProfileDragAtRoot(e);
            return;
        }

        if (e.Data.GetDataPresent(DataFormats.FileDrop)
            && e.Data.GetData(DataFormats.FileDrop) is string[] paths
            && VideoFileFilter.HasAnyVideo(paths))
        {
            e.Effects = DragDropEffects.Copy;
            DropHighlight.Visibility = Visibility.Visible;
        }
        else
        {
            e.Effects = DragDropEffects.None;
            DropHighlight.Visibility = Visibility.Collapsed;
        }

        DropDiagnostics.Record("over", "BulkCut", TryPaths(e), e.Effects != DragDropEffects.None);
        e.Handled = true;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        DropHighlight.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    /// <summary>T-154 — the dropped paths, or null. Never throws; a diagnostic must not break the drop.</summary>
    private static string[]? TryPaths(DragEventArgs e)
    {
        try
        {
            return e.Data.GetDataPresent(DataFormats.FileDrop)
                ? e.Data.GetData(DataFormats.FileDrop) as string[]
                : null;
        }
        catch
        {
            return null;
        }
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        DropHighlight.Visibility = Visibility.Collapsed;

        if (DataContext is not BulkCutViewModel vm)
        {
            return;
        }

        if (!e.Data.GetDataPresent(DataFormats.FileDrop)
            || e.Data.GetData(DataFormats.FileDrop) is not string[] paths)
        {
            return;
        }

        e.Handled = true;
        var videos = HandleDroppedFiles(paths, vm);

        // T-154 — `accepted` used to be hard-coded `true` on every drop, including one where the filter
        // refused everything. That is a lie in the one artifact the reporter is asked to paste into a
        // bug report, and it defeats the log's whole purpose (telling "we never saw the drag" apart from
        // "we saw it and refused it"). The note carries the same sentence the screen is showing.
        DropDiagnostics.Record("drop", "BulkCut", paths, accepted: videos.Count > 0, note: vm.DropSummary);
    }

    /// <summary>
    /// Drop routing extracted for testability: filters the paths to videos (order preserved) and, if
    /// any, adds ALL of them via <see cref="BulkCutViewModel.AddFilesCommand"/>. Returns the filtered
    /// video paths; empty-after-filter is a no-op.
    /// </summary>
    internal static IReadOnlyList<string> HandleDroppedFiles(string[] paths, BulkCutViewModel vm)
    {
        // T-154: routes through the VM so a file that is NOT added is accounted for. The old version
        // filtered silently here and told the VM only about the survivors, so the VM had no idea anything
        // had been refused and nothing could report it.
        var videos = VideoFileFilter.AcceptVideoFiles(paths);
        _ = vm.AddDroppedFilesAsync(paths);
        return videos;
    }

    // ---- Cut-profile chips: drag to reorder (T-316) -----------------------------------------
    //
    // The payload is the profile itself (typeof(CutProfile)), so an internal reorder and a file drag are told apart by type.
    // Routing and hit-testing only: the move is BulkCutViewModel.MoveProfile, the arithmetic ProfileDragMath.

    /// <summary>Which edge of a chip shows the insertion mark while a profile is dragged over the bar.</summary>
    public static readonly DependencyProperty ProfileDropMarkerProperty = DependencyProperty.RegisterAttached(
        "ProfileDropMarker", typeof(MarkSide), typeof(BulkCutView), new PropertyMetadata(MarkSide.None));

    public static MarkSide GetProfileDropMarker(DependencyObject chip) => (MarkSide)chip.GetValue(ProfileDropMarkerProperty);

    public static void SetProfileDropMarker(DependencyObject chip, MarkSide side) => chip.SetValue(ProfileDropMarkerProperty, side);

    private CutProfile? _pressedProfile;
    private Point _pressedAt;
    private ListBoxItem? _markedChip;
    private long? _scrolledAt;

    /// <summary>The clock the drag's edge scroll is paced by, in milliseconds. A test moves it by hand.</summary>
    internal Func<long> DragClock { get; set; } = () => Environment.TickCount64;

    private void OnProfileBarPressed(object sender, MouseButtonEventArgs e)
    {
        _pressedProfile = ProfileUnder(e.OriginalSource as DependencyObject);
        _pressedAt = e.GetPosition(null);
    }

    private void OnProfileBarReleased(object sender, MouseButtonEventArgs e) => _pressedProfile = null;

    private void OnProfileBarLostCapture(object sender, MouseEventArgs e)
    {
        // The list's own capture ending (the release, or another window taking the mouse); not something inside it.
        if (ReferenceEquals(e.OriginalSource, sender))
        {
            _pressedProfile = null;
        }
    }

    private void OnProfileBarMouseMove(object sender, MouseEventArgs e)
        => TryStartDrag(
            e.GetPosition(null), e.LeftButton == MouseButtonState.Pressed,
            data => DragDrop.DoDragDrop(ProfileBar, data, DragDropEffects.Move));

    /// <summary>
    /// Start the pressed chip's drag once the pointer at <paramref name="now"/> has travelled far enough.
    /// <paramref name="drag"/> is <c>DoDragDrop</c>, which returns when the drag is over; a test records it instead.
    /// </summary>
    internal bool TryStartDrag(Point now, bool leftDown, Action<DataObject> drag)
    {
        if (_pressedProfile is not { } profile
            || DataContext is not BulkCutViewModel vm
            || !ProfileDragMath.ShouldStartDrag(
                _pressedAt, now, vm.Profiles.Count, leftDown,
                SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance))
        {
            return false;
        }

        _pressedProfile = null;

        // The dragged chip is the selected one: a fast move can let the list's own drag-select reach the next chip first.
        vm.SelectedProfile = vm.Profiles.FirstOrDefault(
            p => string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase)) ?? vm.SelectedProfile;
        Mouse.Capture(null); // the list captured the mouse on the press, for that drag-select

        drag(new DataObject(typeof(CutProfile), profile));
        ClearProfileDropMarker(); // Esc, or a drop elsewhere
        return true;
    }

    /// <summary>
    /// The window's root also hears a drag ENTER: on the first call over a new element WPF raises only DragEnter, and left
    /// unanswered outside the bar it says Move. Profile drags only; a file drag keeps the answer it had.
    /// </summary>
    private void OnProfileDragEnter(object sender, DragEventArgs e)
    {
        if (IsProfileDrag(e.Data))
        {
            AnswerProfileDragAtRoot(e);
        }
    }

    private void AnswerProfileDragAtRoot(DragEventArgs e)
    {
        var (effects, handled) = ProfileDragMath.RootAnswer(IsWithin(e.OriginalSource as DependencyObject, ProfileBar));
        if (effects is { } answer)
        {
            e.Effects = answer;
        }

        e.Handled = handled;
    }

    /// <summary>DragEnter and DragOver on the bar: answer Move, scroll at an edge, show where the drop would land.</summary>
    private void OnProfileBarDragOver(object sender, DragEventArgs e)
    {
        if (!IsProfileDrag(e.Data) || DataContext is not BulkCutViewModel vm)
        {
            return; // a file drag is the screen's: leave it unhandled
        }

        e.Effects = DragDropEffects.Move;
        e.Handled = true;

        ScrollProfileBar(e.GetPosition(ProfileBar).Y);
        MarkDropPlace(vm, e.Data.GetData(typeof(CutProfile)) as CutProfile, e.GetPosition(ProfileBar));
    }

    private void OnProfileBarDragLeave(object sender, DragEventArgs e)
    {
        if (IsProfileDrag(e.Data))
        {
            ClearProfileDropMarker(); // unconditionally: entering the next chip sets it again in the same OLE call
        }
    }

    private void OnProfileBarDrop(object sender, DragEventArgs e)
    {
        if (!IsProfileDrag(e.Data) || DataContext is not BulkCutViewModel vm)
        {
            return;
        }

        e.Effects = DragDropEffects.Move;
        e.Handled = true;
        ClearProfileDropMarker();

        if (e.Data.GetData(typeof(CutProfile)) is CutProfile dragged)
        {
            var hadFocus = ProfileBar.IsKeyboardFocusWithin;
            ProfileBar.UpdateLayout();
            if (HandleProfileDrop(vm, dragged, ChipBounds(ProfileBar), e.GetPosition(ProfileBar)) && hadFocus)
            {
                // Moving an entry takes its chip out of the tree, and the keyboard falls back to the list, where the
                // arrow keys do nothing. Put it back on the selected chip.
                ProfileBar.UpdateLayout();
                (ProfileBar.ItemContainerGenerator.ContainerFromItem(ProfileBar.SelectedItem) as ListBoxItem)?.Focus();
            }
        }
    }

    /// <summary>
    /// The bar is two rows tall and WPF scrolls nothing during a drag, so a drag at an edge scrolls it. The edges are those
    /// of the part on screen: where the card's header cuts the bar off (T-318), the header moves first.
    /// </summary>
    private void ScrollProfileBar(double pointerY)
    {
        if (ScrollViewerOf(ProfileBar) is not { } viewer)
        {
            return;
        }

        var barTop = ProfileBar.TranslatePoint(new Point(), HeaderScroller).Y;
        var (top, height) = ProfileDragMath.VisibleSpan(barTop, ProfileBar.ActualHeight, HeaderScroller.ViewportHeight);
        var reveal = ProfileDragMath.RevealDelta(pointerY, top, height, ProfileBar.ActualHeight);
        var delta = reveal != 0
            ? 0
            : ProfileDragMath.AutoScrollDelta(pointerY - top, height, viewer.VerticalOffset, viewer.ScrollableHeight);
        var now = DragClock();
        if ((reveal == 0 && delta == 0) || !ProfileDragMath.ScrollStepDue(now, _scrolledAt))
        {
            return;
        }

        _scrolledAt = now;
        if (reveal != 0)
        {
            HeaderScroller.ScrollToVerticalOffset(HeaderScroller.VerticalOffset + reveal);
            HeaderScroller.UpdateLayout();
        }
        else
        {
            viewer.ScrollToVerticalOffset(viewer.VerticalOffset + delta);
            viewer.UpdateLayout(); // the chips are measured right after
        }
    }

    private void MarkDropPlace(BulkCutViewModel vm, CutProfile? dragged, Point at)
    {
        var bounds = ChipBounds(ProfileBar);
        var from = dragged is null ? -1 : IndexOfName(vm, dragged.Name);
        if (from < 0 || bounds.Count != vm.Profiles.Count)
        {
            ClearProfileDropMarker();
            return;
        }

        var (chip, side) = ProfileDragMath.MarkAt(bounds, at, from);
        var container = chip < 0 ? null : ProfileBar.ItemContainerGenerator.ContainerFromIndex(chip) as ListBoxItem;
        if (!ReferenceEquals(container, _markedChip))
        {
            ClearProfileDropMarker();
        }

        if (container is not null)
        {
            SetProfileDropMarker(container, side);
            _markedChip = container;
        }
    }

    private void ClearProfileDropMarker()
    {
        _markedChip?.ClearValue(ProfileDropMarkerProperty);
        _markedChip = null;
    }

    private static int IndexOfName(BulkCutViewModel vm, string name)
    {
        for (var i = 0; i < vm.Profiles.Count; i++)
        {
            if (string.Equals(vm.Profiles[i].Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static ScrollViewer? ScrollViewerOf(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child as ScrollViewer is { } found)
            {
                return found;
            }

            if (ScrollViewerOf(child) is { } deeper)
            {
                return deeper;
            }
        }

        return null;
    }

    internal static bool IsProfileDrag(IDataObject data) => data.GetDataPresent(typeof(CutProfile));

    /// <summary>Whether <paramref name="source"/> is <paramref name="scope"/> or inside it.</summary>
    internal static bool IsWithin(DependencyObject? source, FrameworkElement scope)
    {
        for (var node = source; node is not null; node = ParentOf(node))
        {
            if (ReferenceEquals(node, scope))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A visual's visual parent, anything else's (a Run) logical one: VisualTreeHelper throws on a non-visual.</summary>
    private static DependencyObject? ParentOf(DependencyObject node)
        => node is Visual or Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);

    /// <summary>The profile of the chip the source is in; null on the scrollbar, the empty space or between chips.</summary>
    internal static CutProfile? ProfileUnder(DependencyObject? source)
    {
        while (source is Visual or Visual3D && source is not ListBoxItem)
        {
            source = VisualTreeHelper.GetParent(source);
        }

        return (source as ListBoxItem)?.DataContext as CutProfile;
    }

    /// <summary>The chips' rectangles relative to the bar, in list order (the scroll offset is already in them).</summary>
    internal static IReadOnlyList<Rect> ChipBounds(ListBox bar)
    {
        var bounds = new List<Rect>(bar.Items.Count);
        for (var i = 0; i < bar.Items.Count; i++)
        {
            if (bar.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement chip)
            {
                break; // not realised: the caller sees the short count and does nothing
            }

            bounds.Add(new Rect(chip.TranslatePoint(new Point(0, 0), bar), new Size(chip.ActualWidth, chip.ActualHeight)));
        }

        return bounds;
    }

    /// <summary>
    /// Drop <paramref name="dragged"/> at <paramref name="at"/>. The profile is found by NAME: a picture landing during the
    /// drag replaces the record with a same-named one. <c>true</c> when the order changed.
    /// </summary>
    internal static bool HandleProfileDrop(BulkCutViewModel vm, CutProfile dragged, IReadOnlyList<Rect> chipBounds, Point at)
    {
        var from = IndexOfName(vm, dragged.Name);
        if (from < 0 || chipBounds.Count != vm.Profiles.Count)
        {
            return false;
        }

        return vm.MoveProfile(dragged.Name, ProfileDragMath.ToIndex(ProfileDragMath.SlotAt(chipBounds, at), from));
    }

    // ---- Outro add / clear (row methods) ----------------------------------------------------

    private void OnAddOutroClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not BulkItemViewModel row)
        {
            return;
        }

        // Place the outro-start optimistically near the tail (last ~10%, capped 60s) so the user can
        // then drag it; if the duration isn't known yet, drop it at zero and let the drag reposition it.
        var at = row.Duration is { } d && d.TotalSeconds > 0
            ? TimeSpan.FromSeconds(Math.Max(0, d.TotalSeconds - Math.Min(60, d.TotalSeconds * 0.1)))
            : TimeSpan.Zero;

        row.AddOutro(at);
    }

    private void OnClearOutroClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BulkItemViewModel row)
        {
            row.ClearOutro();
        }
    }

    // ---- Editable IN/OUT time commit (parse mm:ss.f → set Requested → snap) ------------------

    private void OnCutTimeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is TextBox box)
        {
            CommitCutTime(box);
            e.Handled = true;
        }
    }

    private void OnCutTimeLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox box)
        {
            CommitCutTime(box);
        }
    }

    private static void CommitCutTime(TextBox box)
    {
        if (box.DataContext is not BulkItemViewModel row)
        {
            return;
        }

        var isIntro = (box.Tag as string) == "intro";
        var marker = isIntro ? row.IntroEnd : row.OutroStart;
        if (marker is null)
        {
            return;
        }

        // T-118: the field renders a VM-produced time (the keyframe-SNAPPED value, truncated to 0.1s).
        // Committing that back on an untouched focus pass would overwrite the user's real Requested with
        // the snapped value - destroying the request, zeroing the snap delta, and sending the truncated
        // time to the engine. Only a genuine, parseable user edit is committed.
        if (CutTimeCommit.TryResolveEdit(box.Text, marker.Requested, out var t))
        {
            marker.Requested = t;
        }

        // Normalize the field back to the VM truth (also reverts an unparseable entry).
        BindingOperations.GetBindingExpression(box, TextBox.TextProperty)?.UpdateTarget();
    }

    /// <summary>Parse <c>mm:ss.f</c> / <c>h:mm:ss.f</c> / plain seconds into a non-negative TimeSpan.</summary>
    /// <remarks>T-118: the real implementation lives in the WPF-free <see cref="CutTimeCommit"/> so it is unit-testable.</remarks>
    internal static bool TryParseClock(string? text, out TimeSpan value)
        => CutTimeCommit.TryParseClock(text, out value);

    // ---- Cut-profile save: themed inline name popup (T-103) ---------------------------------

    /// <summary>
    /// Open the themed inline name input under the Save button (not a raw WPF dialog). Pre-fills with the
    /// currently-selected profile's name (handy for a "save over" upsert) and focuses/selects the field.
    /// </summary>
    /// <summary>
    /// Close the save popup, releasing anything it is holding on to (T-138).
    ///
    /// <para><b>Why this is not just <c>IsOpen = false</c>.</b> A <c>Popup</c> with
    /// <c>StaysOpen="False"</c> takes MOUSE CAPTURE so it can notice a click outside itself and dismiss.
    /// When such a popup is closed PROGRAMMATICALLY — which is what pressing Save does — while keyboard
    /// focus sits in a control inside it (<c>ProfileNameBox</c>), that capture can be left dangling: the
    /// popup is gone, but the window keeps routing mouse input to a target that no longer exists, so the
    /// app appears frozen until some other interaction forces the capture loose. That is the reported
    /// "UI gone broke until I click X".</para>
    ///
    /// <para>Releasing capture and moving focus back to the button that opened it is correct on every
    /// close path regardless — a closed popup should hold neither.</para>
    /// </summary>
    /// <summary>
    /// T-318: the header scrolls in a short window, and an open <c>Popup</c> does not follow its button by itself - it places
    /// itself again only when a placement property changes. Both of the card's popups stay open over a scroll, so each is
    /// nudged there and back.
    /// </summary>
    private void OnHeaderScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange == 0)
        {
            return;
        }

        foreach (var popup in new[] { SaveProfilePopup, EditProfilePopup })
        {
            if (popup.IsOpen)
            {
                var offset = popup.HorizontalOffset;
                popup.HorizontalOffset = offset + 1;
                popup.HorizontalOffset = offset;
            }
        }
    }

    private void CloseSaveProfilePopup()
    {
        SaveProfilePopup.IsOpen = false;

        // Order matters: drop capture first, then give focus somewhere real in the main window.
        if (Mouse.Captured is not null)
        {
            Mouse.Capture(null);
        }

        SaveProfileButton.Focus();
    }

    private void OnSaveProfileClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is not BulkCutViewModel vm || vm.SelectedItem is null)
        {
            return;
        }

        ProfileNameBox.Text = vm.SelectedProfile?.Name ?? string.Empty;
        SaveProfilePopup.IsOpen = true;
        ProfileNameBox.Focus();
        ProfileNameBox.SelectAll();
    }

    private void OnProfileNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitSaveProfile();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CloseSaveProfilePopup();
            e.Handled = true;
        }
    }

    private void OnConfirmSaveProfileClicked(object sender, RoutedEventArgs e) => CommitSaveProfile();

    private void OnCancelSaveProfileClicked(object sender, RoutedEventArgs e) => CloseSaveProfilePopup();

    /// <summary>
    /// T-252 — the Profiles card was folded. The Save popup is <c>StaysOpen="True"</c> and anchored on a button
    /// inside the body that just collapsed, so a popup left open would float with its anchor gone: close it
    /// first, with Cancel semantics (nothing is saved, the typed name is discarded - the same result as the
    /// Cancel button and Escape).
    ///
    /// <para>Acts only while the popup is open. A fold the binding applies at launch (settings already hold
    /// false) therefore never moves focus. <see cref="CloseSaveProfilePopup"/> focuses the Save button, which
    /// cannot take focus once collapsed, so focus goes to the caption toggle instead.</para>
    /// </summary>
    private void OnProfilesFolded(object sender, RoutedEventArgs e)
    {
        if (!SaveProfilePopup.IsOpen)
        {
            return;
        }

        CloseSaveProfilePopup();
        ProfilesToggle.Focus();
    }

    // ---- Edit a saved profile (T-313): glue only, every rule is in the view-model -------------------

    /// <summary>
    /// T-313 — the Edit popup opened. It is a window of its own, so keyboard focus stays where it was until something
    /// inside it takes it. T-314: the name box takes it, with its text selected, so typing replaces the name; Escape
    /// from there still reaches <see cref="OnEditProfileKeyDown"/> on the panel around it.
    /// </summary>
    private void OnEditProfilePopupOpened(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(
            new Action(() =>
            {
                EditProfileNameBox.Focus();
                EditProfileNameBox.SelectAll();
            }),
            System.Windows.Threading.DispatcherPriority.Input);

    /// <summary>T-314 — Enter in the name box renames, when the name can be taken.</summary>
    private void OnEditProfileNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is BulkCutViewModel vm)
        {
            if (vm.RenameProfileCommand.CanExecute(null))
            {
                vm.RenameProfileCommand.Execute(null);
            }

            e.Handled = true;
        }
    }

    /// <summary>
    /// T-333 — a Restore re-projects the list, so the clicked button is gone: keyboard focus goes to the History toggle
    /// first (it can take it, since the cut just replaced is always listed), or Escape would no longer reach the panel.
    /// </summary>
    private void OnRestoreProfileVersionClicked(object sender, RoutedEventArgs e) => EditProfileHistoryToggle.Focus();

    /// <summary>
    /// T-333 — a Restore rebuilds the list under the pointer, so the second press of a double-click would restore whatever
    /// row moved there, a cut the user did not pick. Only the first press of a click run reaches the list.
    /// </summary>
    private void OnProfileHistoryPreviewMouseDown(object sender, MouseButtonEventArgs e) => e.Handled = e.ClickCount > 1;

    /// <summary>T-313 — Escape in the popup ends the edit, as Done does. Every move was already saved.</summary>
    private void OnEditProfileKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is BulkCutViewModel vm)
        {
            vm.EndProfileEditCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>
    /// T-313 — the edit ended (Done, Escape, another chip, a delete, a new profile, the fold), so the popup closed.
    /// Focus goes back to the Edit button that opened it, or to the caption toggle when the card was folded (the Edit
    /// button is then collapsed and cannot take it; the view-model writes the fold before it ends the edit). Only when
    /// focus was inside the popup, or nowhere: a user who clicked another chip keeps the focus that click gave it.
    /// A popup WPF closed by itself (a tab switch) ends the edit here, so the view-model and the popup never disagree.
    /// </summary>
    private void OnEditProfilePopupClosed(object? sender, EventArgs e)
    {
        // WPF can close the popup on its own (the tab is switched away, the control is unloaded) without the view-model
        // having ended the edit: IsOpen is bound one way, so the edit would stay open with its button disabled and no
        // popup to end it. Closed means ended; when the view-model closed it, this is a no-op (T-313 review).
        if (DataContext is BulkCutViewModel { IsEditingProfile: true } editing)
        {
            editing.EndProfileEditCommand.Execute(null);
        }

        if (Keyboard.FocusedElement is DependencyObject focused
            && !ReferenceEquals(focused, EditProfilePanel)
            && !EditProfilePanel.IsAncestorOf(focused))
        {
            return;
        }

        if (DataContext is BulkCutViewModel { ProfilesExpanded: false })
        {
            ProfilesToggle.Focus();
        }
        else
        {
            EditProfileButton.Focus();
        }
    }

    // ---- Profile thumbnail: upload / clear (T-107) ------------------------------------------

    /// <summary>
    /// Pick an image and hand it to the VM to store as the SELECTED profile's thumbnail (T-107). The VM
    /// copies it into the T-106 <c>ProfileThumbnailStore</c>, folds the stored path onto the profile, and
    /// re-persists. The OpenFileDialog lives here (View), keeping the VM WPF-free.
    /// <para>T-129: a CANCELLED picker is still a no-op — the user changed their mind, that is not a
    /// failure — but a chosen file that cannot be stored is no longer swallowed:
    /// <see cref="BulkCutViewModel.UploadThumbnail"/> returns false and reports the reason on the screen's
    /// existing error surface (<c>Operation.Error</c> — headline + hint + Copy details), which this
    /// screen already renders. No MessageBox: the failure belongs on the same surface as every other Bulk
    /// Cut failure. The early return below is the no-selected-profile case, which the button's
    /// <c>IsEnabled="{Binding HasSelectedProfile}"</c> already prevents.</para>
    /// </summary>
    private void OnUploadThumbnailClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is not BulkCutViewModel vm || vm.SelectedProfile is not { } profile)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Choose a thumbnail image",
            Filter = "Image files|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.tif;*.tiff|All files|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() == true)
        {
            vm.UploadThumbnail(profile, dialog.FileName);
        }
    }

    /// <summary>Clear the selected profile's thumbnail via the VM (best-effort store delete + null the path).</summary>
    private void OnClearThumbnailClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is BulkCutViewModel vm && vm.SelectedProfile is { } profile)
        {
            vm.ClearThumbnail(profile);
        }
    }

    /// <summary>Validate non-blank, hand the trimmed name to the VM's save command, then close the popup.</summary>
    private void CommitSaveProfile()
    {
        if (DataContext is not BulkCutViewModel vm)
        {
            return;
        }

        var name = ProfileNameBox.Text?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            ProfileNameBox.Focus(); // keep the popup open until a non-empty name is entered
            return;
        }

        vm.SaveProfileCommand.Execute(name);
        CloseSaveProfilePopup();
    }

    // ---- Completed surface: reveal the output folder ----------------------------------------

    /// <summary>T-181 — reveal the picture a re-take on apply kept aside in <c>profile-thumbs\replaced</c>.</summary>
    private void OnShowOldPictureClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is not BulkCutViewModel { ProfilePictureRefreshKeptPath: { Length: > 0 } kept } || !File.Exists(kept))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{kept}\"") { UseShellExecute = true });
        }
        catch
        {
            // Best-effort, like Open folder: a shell that refuses leaves the app as it was.
        }
    }

    private void OnOpenFolderClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is not BulkCutViewModel vm)
        {
            return;
        }

        // Reveal the first successfully-trimmed output (outputs land beside their sources). T-171: read from the run's
        // own record, not from the rows - the automatic clear after a clean batch removes them while this report stays.
        var path = vm.LastRunOutputPath;
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
                return;
            }

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
            }
        }
        catch
        {
            // Opening Explorer is non-critical; never crash the app.
        }
    }

    // ---- Aggregate error surface (Blocked / disk pre-flight) --------------------------------

    private void OnCopyErrorClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is BulkCutViewModel vm)
        {
            ErrorActions.CopyError(vm.Operation.Error);
        }
    }

    private void OnOpenLogClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is BulkCutViewModel vm)
        {
            ErrorActions.OpenLog(vm.Operation.Error);
        }
    }

    // ---- Failed-row list: jump + per-row copy/log -------------------------------------------

    private void OnJumpToFailedClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not BulkTrimItemResult result
            || result.Item.Tag is not BulkItemViewModel row)
        {
            return;
        }

        var container = RowsList.ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement;
        container?.BringIntoView();
    }

    private void OnCopyFailedErrorClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BulkTrimItemResult result)
        {
            ErrorActions.CopyError(result.Error);
        }
    }

    private void OnOpenFailedLogClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BulkTrimItemResult result)
        {
            ErrorActions.OpenLog(result.Error);
        }
    }
}

// =============================================================================================
// Converters used only by the Bulk Cut view (kept here so the T-097 slice is self-contained).
// =============================================================================================

/// <summary>Formats a <see cref="TimeSpan"/> (or nullable) as <c>mm:ss.f</c> / <c>h:mm:ss.f</c>.</summary>
public sealed class ClockConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var t = value switch
        {
            TimeSpan ts => ts,
            _ => (TimeSpan?)null,
        };
        return t is { } v ? CutMarkerViewModel.FormatClock(v) : string.Empty;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Reduces a full path to its file name (e.g. <c>ep01_trimmed.mp4</c>).</summary>
public sealed class FileNameConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is string p && !string.IsNullOrEmpty(p) ? Path.GetFileName(p) : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Visible when the bound count is zero (drives the empty-state overlay); Collapsed otherwise.</summary>
public sealed class EmptyCountToVisibleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is int n && n == 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Visible when the bound count is &gt; 0 (drives the failed-some surface); Collapsed otherwise.</summary>
public sealed class PositiveCountToVisibleConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is int n && n > 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// Maps a <see cref="RowState"/> to a chip <c>label</c> or role <c>brush</c> (parameter selects which),
/// resolving the theme brush from the app resources with a frozen fallback so it renders design-time too.
/// </summary>
public sealed class RowStateConverter : IValueConverter
{
    private static readonly Brush Ok = Frozen("#FF5FCF8E");
    private static readonly Brush Info = Frozen("#FF5B9CF0");
    private static readonly Brush Accent = Frozen("#FFE0A83A");
    private static readonly Brush Danger = Frozen("#FFE5646B");
    private static readonly Brush Muted = Frozen("#FF767C88");

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var state = value is RowState s ? s : RowState.Loading;
        var role = (parameter as string)?.ToLowerInvariant() ?? "label";

        var (label, key) = state switch
        {
            RowState.Loading => ("loading…", "TextMutedBrush"),
            RowState.Ready => ("ready", "OkBrush"),
            RowState.Invalid => ("invalid", "DangerBrush"),
            RowState.NoOpTrim => ("no-op", "TextMutedBrush"),
            RowState.LoadFailed => ("load failed", "DangerBrush"),
            RowState.Queued => ("queued", "InfoBrush"),
            RowState.Running => ("running", "AccentBrush"),
            RowState.Done => ("done ✓", "OkBrush"),
            RowState.Failed => ("failed ✕", "DangerBrush"),
            RowState.Skipped => ("skipped", "TextMutedBrush"),
            RowState.Cancelled => ("cancelled", "TextMutedBrush"),
            _ => (state.ToString().ToLowerInvariant(), "TextMutedBrush"),
        };

        if (role == "brush")
        {
            return ResolveBrush(key);
        }

        return label;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static Brush ResolveBrush(string key)
    {
        if (Application.Current?.TryFindResource(key) is Brush b)
        {
            return b;
        }

        return key switch
        {
            "OkBrush" => Ok,
            "InfoBrush" => Info,
            "AccentBrush" => Accent,
            "DangerBrush" => Danger,
            _ => Muted,
        };
    }

    private static Brush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}
