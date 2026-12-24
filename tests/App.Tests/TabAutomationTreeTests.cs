using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FluentAssertions;
using VideoSplitJoiner.App.Views;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-359 (SPEC-015 I29) - a screen reader and UI Automation see the controls of the selected tab, in the app's real window with its
/// real theme. WPF's tab peer finds the selected tab's content by the template part named <c>PART_SelectedContentHost</c>; the themed
/// <c>TabControl</c> showed it through an unnamed presenter, so the tree stopped at the tab headers.
/// </summary>
public class TabAutomationTreeTests
{
    [Trait("serves-spec", "SPEC-015")]
    [Theory]
    [InlineData(0, "SplitScreen")]
    [InlineData(1, "JoinScreen")]
    [InlineData(2, "BulkScreen")]
    public void TheControlsOfTheSelectedTab_AreInTheWindowsAutomationTree(int tab, string screen) => InTheWindow((window, tabs) =>
    {
        tabs.SelectedIndex = tab;
        Pump(window); // the first layout pass of the tab

        var view = (FrameworkElement)window.FindName(screen);
        var inTheTab = Walk(UIElementAutomationPeer.CreatePeerForElement(window))
            .OfType<UIElementAutomationPeer>()
            .Where(peer => view.IsAncestorOf(peer.Owner))
            .ToList();

        inTheTab.Should().Contain(peer => peer is ButtonAutomationPeer, $"a button of {screen} is what a screen reader has to reach");
    });

    // serves-spec: SPEC-015#I29 - a click on a tab header keeps the focus on the header. Naming the content host also arms WPF's
    // "move into the content" on such a click: the first control there is a splitter, where the arrow keys would then resize a panel.
    [Trait("serves-spec", "SPEC-015")]
    [Theory]
    [InlineData(1, "JoinScreen")]
    [InlineData(2, "BulkScreen")]
    public void AClickOnATabHeader_LeavesTheFocusOutOfTheTab(int tab, string screen) => InTheWindow((window, tabs) =>
    {
        var header = (TabItem)tabs.Items[tab];

        header.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
        Pump(window);

        var view = (FrameworkElement)window.FindName(screen);
        header.IsSelected.Should().BeTrue("the click selects the tab");
        FocusManager.GetFocusedElement(window).Should().BeSameAs(header);
        view.IsKeyboardFocusWithin.Should().BeFalse();
    });

    private static void Pump(Window window)
    {
        window.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);
    }

    /// <summary>
    /// The app's real window, off screen and never activated (the test must not take the keyboard from whoever is at the machine).
    /// The settings its real view model writes are the run's temp copy (TestSettingsIsolation), and the tab is put back.
    /// </summary>
    private static void InTheWindow(Action<MainWindow, TabControl> body) => StaViewHarness.OnSta(() =>
    {
        var window = new MainWindow
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -3000,
            Top = -3000,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        var tabs = (TabControl)window.FindName("ScreenTabs");
        try
        {
            window.Show();
            Pump(window);
            body(window, tabs);
        }
        finally
        {
            tabs.SelectedIndex = 0;
            window.Close();
        }
    });

    private static IEnumerable<AutomationPeer> Walk(AutomationPeer peer)
    {
        peer.ResetChildrenCache();
        yield return peer;
        foreach (var child in peer.GetChildren() ?? new List<AutomationPeer>())
        {
            foreach (var deeper in Walk(child))
            {
                yield return deeper;
            }
        }
    }
}
