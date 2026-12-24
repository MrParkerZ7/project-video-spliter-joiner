using System.Windows.Controls;
using System.Windows.Input;

namespace VideoSplitJoiner.App.Views;

/// <summary>
/// The tab of one screen (T-359, SPEC-015 I52): selected by focus as any <see cref="TabItem"/> is, with the focus left on its header.
///
/// <para><b>Why:</b> the themed <c>TabControl</c> names its content host <c>PART_SelectedContentHost</c>, which is how a screen reader
/// and UI Automation find the controls of the selected tab. The same name makes WPF's <see cref="TabItem"/> move the focus into that
/// content on a header click or Ctrl+Tab, onto the screen's first control: a splitter, where the arrow keys then resize a panel
/// instead of changing tabs, or the Profiles toggle, where Space hides them.</para>
/// </summary>
public sealed class ScreenTabItem : TabItem
{
    /// <summary>
    /// <see cref="TabItem"/>'s own handler without its move into the content, so the base is not called: the tab is selected, and a
    /// focus the selection itself moved elsewhere is not pulled back to the header.
    /// </summary>
    protected override void OnPreviewGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        if (e.Handled || e.NewFocus != this || IsSelected)
        {
            return;
        }

        SetCurrentValue(IsSelectedProperty, true);
        e.Handled = e.OldFocus != Keyboard.FocusedElement;
    }
}
