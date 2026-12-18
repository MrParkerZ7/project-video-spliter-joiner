using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.App.Views;
using VideoSplitJoiner.Core.Ffmpeg;
using VideoSplitJoiner.Core.Join;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-317 — a clip row's drag through WPF's own OLE drop target, over the real Join view in a real (off-screen) window, so
/// the event routing is WPF's and not a test's: the clip list takes it, the rest of the screen refuses it, and a file drag
/// keeps its old answer. The view model tests call <c>Move</c> directly, which is why a drop that never arrived passed.
///
/// <para>One collection with <see cref="DroppedFileFeedbackTests"/>: a file drag writes to <see cref="DropDiagnostics"/>,
/// whose folder is process-wide.</para>
/// </summary>
[Collection("DropDiagnostics")]
public sealed class JoinClipDragOleTests : IDisposable
{
    private const int None = 0;
    private const int Copy = 1;
    private const int Move = 2;

    private readonly string _logs = Path.Combine(Path.GetTempPath(), "vsj-t317-ole-" + Guid.NewGuid().ToString("N"));

    public JoinClipDragOleTests() => DropDiagnostics.LogDirectory = _logs;

    public void Dispose()
    {
        DropDiagnostics.ResetLogDirectory();
        try { Directory.Delete(_logs, recursive: true); } catch { /* best-effort */ }
    }

    [Trait("serves-spec", "SPEC-012")]
    [Theory]
    [InlineData(0, 2, "b,c,a")] // onto the last row
    [InlineData(2, 0, "c,a,b")] // onto the first row
    [InlineData(0, 1, "b,a,c")]
    public void ADraggedClip_ShowsMoveOverARow_AndLandsThere(int from, int onto, string expected)
    {
        StaViewHarness.OnSta(() => InWindow("abc", (view, vm, engine) =>
        {
            var checks = engine.Checks;
            var drag = ClipDrag(view, vm, from);
            var row = Row(view, onto);

            drag.Over(row, Spot(row)).Should().Be(Move, "the first call over the row");
            drag.Over(row, Spot(row)).Should().Be(Move, "and while it rests there");
            drag.Drop(row, Spot(row));

            Order(vm).Should().Be(expected);
            engine.Checks.Should().Be(checks + 1, "one reorder, one compatibility re-check");
        }));
    }

    [Trait("serves-spec", "SPEC-012")]
    [Fact]
    public void AClipDroppedOnEmptyListSpace_GoesToTheEnd()
    {
        StaViewHarness.OnSta(() => InWindow("abc", (view, vm, _) =>
        {
            var list = List(view);
            var below = new Point(20, list.ActualHeight - 6);
            var drag = ClipDrag(view, vm, 0);

            drag.Over(list, below).Should().Be(Move);
            drag.Over(list, below).Should().Be(Move);
            drag.Drop(list, below);

            Order(vm).Should().Be("b,c,a");
        }));
    }

    [Trait("serves-spec", "SPEC-012")]
    [Fact]
    public void AClipDraggedOutsideTheList_IsRefused_AndTheScrimStaysOff()
    {
        StaViewHarness.OnSta(() => InWindow("abc", (view, vm, _) =>
        {
            var header = StaViewHarness.Descendants<TextBlock>(view).First(t => t.Text == "Clips");
            var panel = StaViewHarness.Descendants<TextBlock>(view).First(t => t.Text == "Estimated result");
            var row = Row(view, 1);
            var drag = ClipDrag(view, vm, 0);

            drag.Over(row, Spot(row)).Should().Be(Move, "precondition: the list takes it");
            drag.Over(header, Spot(header)).Should().Be(None, "the first answer on a new element outside the list");
            drag.Over(header, Spot(header)).Should().Be(None, "and while it rests there");
            drag.Over(panel, Spot(panel)).Should().Be(None, "the tool panel");
            drag.Over(panel, Spot(panel)).Should().Be(None);

            StaViewHarness.Find<FrameworkElement>(view, "DropHighlight")!.Visibility.Should().Be(Visibility.Collapsed);
            Order(vm).Should().Be("a,b,c");
        }));
    }

    [Trait("serves-spec", "SPEC-012")]
    [Fact]
    public void AClipDroppedOnItself_ChangesNothing_AndRechecksNothing()
    {
        StaViewHarness.OnSta(() => InWindow("abc", (view, vm, engine) =>
        {
            var checks = engine.Checks;
            var row = Row(view, 1);
            var drag = ClipDrag(view, vm, 1);

            drag.Over(row, Spot(row));
            drag.Drop(row, Spot(row));

            Order(vm).Should().Be("a,b,c");
            engine.Checks.Should().Be(checks);
        }));
    }

    /// <summary>The list's handlers ignore everything but a clip, so a file dragged over the rows is answered as before.</summary>
    [Trait("serves-spec", "SPEC-012")]
    [Theory]
    [InlineData("no-such-video.mp4", Copy, Visibility.Visible)]
    [InlineData("notes.txt", None, Visibility.Collapsed)]
    public void AFileDragOverTheList_KeepsTheScreensAnswer(string name, int answer, Visibility scrim)
    {
        StaViewHarness.OnSta(() => InWindow("abc", (view, _, _) =>
        {
            var row = Row(view, 0);
            var data = new DataObject(DataFormats.FileDrop, new[] { Path.Combine(_logs, name) });
            var drag = new OleDrag(view, data, allowed: Copy | Move);

            drag.Over(row, Spot(row)); // the DragEnter call, which the screen never answered for files
            drag.Over(row, Spot(row)).Should().Be(answer);

            StaViewHarness.Find<FrameworkElement>(view, "DropHighlight")!.Visibility.Should().Be(scrim);
        }));
    }

    /// <summary>
    /// A press that ended without a drag is forgotten: a later move with the button held, pressed somewhere else, must not
    /// drag (and now drop) a row nobody pressed.
    /// </summary>
    [Trait("serves-spec", "SPEC-012")]
    [Fact]
    public void APressThatEndsWithoutADrag_IsForgotten()
    {
        StaViewHarness.OnSta(() => InWindow("abc", (view, _, _) =>
        {
            var text = StaViewHarness.Descendants<TextBlock>(Row(view, 1)).First();

            Press(text, Mouse.PreviewMouseDownEvent);
            view.HasPressedRow.Should().BeTrue("precondition: the press on a row was recorded");
            Press(text, Mouse.PreviewMouseUpEvent);
            view.HasPressedRow.Should().BeFalse("the release ended it");

            Press(text, Mouse.PreviewMouseDownEvent);
            text.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent });
            view.HasPressedRow.Should().BeTrue("something inside the list letting the mouse go is not the press ending");
            List(view).RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.LostMouseCaptureEvent });
            view.HasPressedRow.Should().BeFalse("the list lost the mouse");
        }));
    }

    [Trait("serves-spec", "SPEC-012")]
    [Fact]
    public void APressOnARowsButton_NeverBecomesADrag()
    {
        StaViewHarness.OnSta(() => InWindow("abc", (view, _, _) =>
        {
            var buttons = StaViewHarness.Descendants<Button>(Row(view, 1)).ToList();
            buttons.Should().HaveCount(3, "precondition: up, down and Remove");

            foreach (var button in buttons)
            {
                Press(button, Mouse.PreviewMouseDownEvent);
                view.HasPressedRow.Should().BeFalse($"the press on '{button.Content}' is the button's");
            }
        }));
    }

    // ---- plumbing -----------------------------------------------------------------------------------

    private static void Press(UIElement on, RoutedEvent routed)
        => on.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = routed });

    private static OleDrag ClipDrag(JoinView view, JoinViewModel vm, int from)
        => new(view, new DataObject(typeof(JoinItemViewModel), vm.Items[from]), allowed: Move);

    private static ListBox List(JoinView view) => StaViewHarness.Find<ListBox>(view, "ClipList")!;

    private static ListBoxItem Row(JoinView view, int index)
        => (ListBoxItem)List(view).ItemContainerGenerator.ContainerFromIndex(index);

    // Left of the element's middle: a row's ▲ ▼ Remove buttons sit on its right.
    private static Point Spot(FrameworkElement element) => new(element.ActualWidth / 4, element.ActualHeight / 2);

    private static string Order(JoinViewModel vm)
        => string.Join(",", vm.Items.Select(i => Path.GetFileNameWithoutExtension(i.Path)));

    private static void InWindow(string clips, Action<JoinView, JoinViewModel, CountingJoinEngine> body)
    {
        var engine = new CountingJoinEngine();
        var vm = new JoinViewModel(engine, new BulkFakeProbe(), new FakeSettings());
        vm.AddFilesAsync(clips.Select(c => $@"C:\videos\{c}.mp4").ToArray()).GetAwaiter().GetResult();
        var view = new JoinView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 1280,
            Height = 800,
            Left = -3000,
            Top = -3000,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
        };

        try
        {
            window.Show();
            window.UpdateLayout();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background); // the first layout pass
            vm.Items.Should().HaveCount(clips.Length, "precondition: every clip was added");
            body(view, vm, engine);
        }
        finally
        {
            window.Close();
        }
    }

    private sealed class CountingJoinEngine : IJoinEngine
    {
        public int Checks { get; private set; }

        public Task<CompatReport> CheckCompatibilityAsync(IReadOnlyList<string> inputPaths, CancellationToken ct = default)
        {
            Checks++;
            return Task.FromResult(CompatReport.Ok());
        }

        public Task<JoinResult> JoinAsync(JoinRequest req, IProgress<double>? progress = null, CancellationToken ct = default, IProgress<OperationStatus>? status = null)
            => Task.FromResult(JoinResult.Ok(req.OutputPath));
    }
}
