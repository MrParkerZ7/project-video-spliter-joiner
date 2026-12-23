using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.App.Views;
using VideoSplitJoiner.Core.Errors;
using Xunit;

using static VideoSplitJoiner.App.Tests.ProfileBarRig;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-138 (SPEC-011) — the reported bug was a LAYOUT failure, so it is asserted by laying the real view out.
///
/// <para>T-168 renamed this from ...AGrowingProfileBar...: it builds the view with NO DataContext and
/// grows the header synthetically, so it never lays out a populated profile card. It tests a growing
/// HEADER. The growing profile bar is covered by
/// <c>TheChipListIsCappedAtTwoRows_AndScrollsPastIt_SoTheHeaderCannotGrowWithTheProfileCount</c>.</para>
///
/// <para>User: <i>"when I click save new profile the profiles bar move to middle of page and all content
/// gone"</i>. Saving the first profile flips <c>HasProfiles</c> false→true, revealing the picker, the
/// Delete button and the apply controls at once. The header grows; if the window's middle row does not
/// defend its space, the header takes it and the screen goes blank until something forces a re-layout.</para>
///
/// <para><b>Why this test exists at all.</b> Two fixes for this were shipped on hypotheses — dangling mouse
/// capture, then a layered popup — and both were wrong, because "I could not reproduce it locally" was
/// accepted as a reason to guess. It is reproducible without a popup, a file dialog, a video or a click:
/// build the real <see cref="BulkCutView"/>, lay it out at real window sizes, grow the header, and look at
/// what happens to the content. That is what should have been written first.</para>
///
/// <para>What holds the line today is <c>RootGrid</c>'s middle row: <c>Height="*" MinHeight="220"</c>. This
/// pins that, so a future edit that drops the <c>MinHeight</c>, or makes the middle row <c>Auto</c>, fails
/// here instead of on the user's screen.</para>
///
/// <para>Everything runs on ONE STA thread: WPF needs STA, and the app's theme resources contain unfrozen
/// Freezables (a <c>DropShadowEffect</c>) that cannot be touched from a second thread — so a per-test
/// thread would fail for reasons that have nothing to do with layout.</para>
/// </summary>
public sealed class BulkCutViewLayoutTests
{
    /// <summary>The window sizes checked — shared with every other layout suite (T-162).</summary>
    private static (double W, double H)[] Sizes => StaViewHarness.Sizes;

    /// <summary>The floor the middle row promises (<c>RootGrid</c> row 1 <c>MinHeight</c>).</summary>
    private const double ContentFloor = 220;

    /// <summary>
    /// The size the view gets inside a window of this size (T-318): the title bar, the app header and the tab strip take
    /// 122 px of its height and the tab's inset 18 px of its width, measured in the real window. Laying the view out at the
    /// window's own size hid a footer that sat off-screen at the shipped minimum.
    /// </summary>
    private static (double W, double H) ViewIn((double W, double H) window) => (window.W - 18, window.H - 122);

    /// <summary>The view inside the shared window sizes and the shipped minimum window, 960 x 600.</summary>
    private static (double W, double H)[] ViewSizes => Sizes.Append((960d, 600d)).Select(ViewIn).ToArray();

    /// <summary>The bottom edge of a named element of the view, in the view's coordinates.</summary>
    private static double BottomOf(FrameworkElement view, string name)
    {
        var element = Find<FrameworkElement>(view, name)!;
        return element.TranslatePoint(new Point(0, 0), view).Y + element.ActualHeight;
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheContentAreaSurvivesAGrowingHeader_AtEveryRealisticWindowSize()
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in ViewSizes)
            {
                var view = new BulkCutView();

                // Laying out at all is itself a real check: StaticResource resolves at RUNTIME, so a
                // missing brush builds green and only dies at first render. That shipped once already.
                LayOut(view, w, h);

                var content = Find<FrameworkElement>(view, "BulkContentArea");
                if (content is null)
                {
                    failures.Add($"{w}x{h}: BulkContentArea not found — the view's shape changed");
                    continue;
                }

                var before = content.ActualHeight;

                // The reported transition, forced directly: make the header taller, the way revealing the
                // populated profile bar does. Done as pure layout so the assertion is about layout, not
                // about the save pipeline.
                var header = VisualTreeHelper.GetChild(Find<Grid>(view, "RootGrid")!, 0) as FrameworkElement;
                if (header is null)
                {
                    failures.Add($"{w}x{h}: no header row to grow");
                    continue;
                }

                header.MinHeight = header.ActualHeight + 140;
                LayOut(view, w, h);

                var after = content.ActualHeight;

                if (after < ContentFloor)
                {
                    failures.Add(
                        $"{w}x{h}: content collapsed to {after:0} (floor {ContentFloor}) when the header " +
                        $"grew — this is the reported bug: 'the profiles bar move to middle of page and " +
                        $"all content gone'. Was {before:0} before.");
                }

                if (content.ActualWidth < 200)
                {
                    failures.Add($"{w}x{h}: content squeezed horizontally to {content.ActualWidth:0}");
                }
            }
        });

        failures.Should().BeEmpty(
            "the content area must keep its floor however tall the header gets:" +
            Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// The guard itself, asserted directly rather than only through its effect: deleting the middle row's
    /// <c>MinHeight</c>, or making it size to content, is what would let the header eat the screen.
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheWindowsMiddleRowStillDefendsItsSpace()
    {
        // Plain values only: a RowDefinition read on the xUnit thread throws, and the failure would look
        // like a WPF problem rather than the assertion it is.
        var rows = 0;
        var isStar = false;
        var minHeight = 0d;

        OnSta(() =>
        {
            var view = new BulkCutView();
            LayOut(view, 1280, 800);

            var root = Find<Grid>(view, "RootGrid");
            root.Should().NotBeNull("the view should still have a named RootGrid");

            rows = root!.RowDefinitions.Count;
            var middle = root.RowDefinitions.ElementAtOrDefault(1);
            if (middle is not null)
            {
                isStar = middle.Height.IsStar;
                minHeight = middle.MinHeight;
            }
        });

        rows.Should().BeGreaterThanOrEqualTo(3, "header, content, footer");
        isStar.Should().BeTrue(
            "the content row takes the LEFTOVER space; an Auto row would size to its content and let the " +
            "header push it off the screen");
        minHeight.Should().BeGreaterThanOrEqualTo(
            ContentFloor,
            "the floor is what stops a tall header from collapsing the content to nothing");
    }

    /// <summary>
    /// T-146 — the destructive button must not land on Run's pixels.
    ///
    /// <para>"Delete originals" is the only irreversible control on this screen, and it appears exactly
    /// when a batch finishes — under the cursor of someone who has just been pressing Run. The first
    /// attempt appended it AFTER Run inside Run's horizontal <c>StackPanel</c> with
    /// <c>HorizontalAlignment="Left"</c>, which a StackPanel ignores along its stacking axis. The XAML
    /// comment said "pushed to the far LEFT of the footer"; the layout put it immediately right of Run,
    /// and revealing it shoved Run sideways. The ticket's criterion was ticked from the comment rather
    /// than from the markup — which is precisely why this is now a test and not a comment.</para>
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheDestructiveButtonSitsAtTheOppositeEndFromRun_AndRevealingItDoesNotMoveRun()
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var view = new BulkCutView();
                LayOut(view, w, h);   // the visual tree does not exist until the first layout pass

                var del = Find<Button>(view, "DeleteOriginalsButton");
                var run = Find<Button>(view, "RunBatchButton");

                if (del is null || run is null)
                {
                    failures.Add($"{w}x{h}: footer buttons not found — the view's shape changed");
                    continue;
                }

                // Before the batch finishes the destructive button does not exist on screen.
                del.Visibility = Visibility.Collapsed;
                LayOut(view, w, h);
                var runBefore = run.TranslatePoint(new Point(0, 0), view).X;

                // The batch finishes: the button appears.
                del.Visibility = Visibility.Visible;
                LayOut(view, w, h);
                var runAfter = run.TranslatePoint(new Point(0, 0), view).X;
                var delLeft = del.TranslatePoint(new Point(0, 0), view).X;
                var delRight = delLeft + del.ActualWidth;

                if (Math.Abs(runAfter - runBefore) > 1)
                {
                    failures.Add(
                        $"{w}x{h}: revealing Delete moved Run by {runAfter - runBefore:0.#}px " +
                        $"({runBefore:0} → {runAfter:0}) — the button people press repeatedly must not " +
                        "shift when a destructive one appears");
                }

                if (delRight > runBefore)
                {
                    failures.Add(
                        $"{w}x{h}: Delete (ends at x={delRight:0}) overlaps the pixels Run occupied " +
                        $"before the batch finished (x={runBefore:0}) — that is the misclick this " +
                        "placement exists to prevent");
                }

                // Opposite ends, not merely "not touching".
                if (delLeft > w / 2)
                {
                    failures.Add($"{w}x{h}: Delete starts at x={delLeft:0}, past the midpoint — it is " +
                                 "supposed to be at the FAR left, away from Run");
                }
            }
        });

        failures.Should().BeEmpty(
            "the destructive footer button must sit at the opposite end from Run:" +
            Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// T-156 — the footer's option row must WRAP, not clip.
    ///
    /// <para>Adding two checkboxes pushed this row past the window width, and a horizontal
    /// <c>StackPanel</c> silently clips: "Replace originals" and both new options simply vanished off
    /// the right edge at 1280px, with nothing on screen to suggest anything was missing.</para>
    ///
    /// <para>This is the <b>third</b> time the same mistake has shipped here — T-136 in the profile bar,
    /// T-141 in the header, now the footer. A pattern that recurs three times is not a slip, so it gets a
    /// test rather than another careful comment.</para>
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheFooterOptionsWrapInsteadOfClipping()
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var view = new BulkCutView();
                LayOut(view, w, h);

                var options = Find<FrameworkElement>(view, "FooterOptions");
                if (options is null)
                {
                    failures.Add($"{w}x{h}: FooterOptions not found — the view's shape changed");
                    continue;
                }

                // Measure against the WINDOW, not the panel. A horizontal StackPanel that overflows
                // reports its own oversized width as ActualWidth, so its children never look out of
                // bounds relative to IT — the clip happens at the Grid column boundary. Comparing child
                // to panel therefore passes even when everything is off-screen, which is exactly how the
                // first version of this test passed against the clipping layout it was written to catch.
                foreach (var child in Descendants<CheckBox>(options))
                {
                    var right = child.TranslatePoint(new Point(0, 0), view).X + child.ActualWidth;

                    if (right > w + 1)
                    {
                        failures.Add(
                            $"{w}x{h}: an option ends at x={right:0}, past the {w:0}px window — it is " +
                            "off-screen, which is how three destructive checkboxes became invisible");
                    }
                }
            }
        });

        failures.Should().BeEmpty(
            "the footer options must wrap onto another line rather than disappear:" +
            Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// T-160 (SPEC-011) — the options and the actions occupy SEPARATE rows.
    ///
    /// <para>Eight controls and three conditional notes had accreted onto one footer line, one ticket at
    /// a time. T-156's <c>WrapPanel</c> stopped them clipping, but wrapping inside a <c>*</c> column
    /// squeezed between two <c>Auto</c> columns just reflows them into a narrow ragged block while
    /// <c>RunScopeSummary</c> wraps in its own column beside them.</para>
    ///
    /// <para>The cure is structural — the options get the full width on their own row — so the test is
    /// structural too: the options must end above where Run begins. A future edit that folds them back
    /// onto Run's line fails here rather than looking merely "a bit tight" on someone's screen.</para>
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheFooterOptionsSitOnTheirOwnRow_NotOnRunsLine()
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var view = new BulkCutView();
                LayOut(view, w, h);

                var options = Find<FrameworkElement>(view, "FooterOptions");
                var run = Find<FrameworkElement>(view, "RunBatchButton");

                if (options is null || run is null)
                {
                    failures.Add($"{w}x{h}: FooterOptions or RunBatchButton not found — the footer's shape changed");
                    continue;
                }

                var optionsBottom = options.TranslatePoint(new Point(0, 0), view).Y + options.ActualHeight;
                var runTop = run.TranslatePoint(new Point(0, 0), view).Y;

                if (optionsBottom > runTop + 1)
                {
                    failures.Add(
                        $"{w}x{h}: the options end at y={optionsBottom:0} but Run starts at y={runTop:0} — " +
                        "they are sharing a line again, which is the crowding this fixed");
                }
            }
        });

        failures.Should().BeEmpty(
            "the output options must own a full-width row above the action row:" +
            Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// T-168 (SPEC-011) — the profiles card takes the header row's FULL width.
    ///
    /// <para>It carried <c>HorizontalAlignment="Left"</c> and was therefore content-sized, so its right
    /// edge moved with whatever controls happened to be visible. Full width makes that edge stable and is
    /// the precondition for the chips wrapping across the row rather than inside a 420px column.</para>
    ///
    /// <para><b>Asserted with a SHORT profile list on purpose.</b> A full one fills the row by itself, so
    /// a <c>Left</c>-aligned card would pass and the test would prove nothing — the exact shape of vacuity
    /// this suite has already been caught by once (see the deleted T-161 scroll test).</para>
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheProfilesCardTakesTheFullWidthOfItsRow_EvenWithOneProfile()
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var view = BuildViewWithProfiles(1);
                LayOut(view, w, h);

                var card = CardBorderAround(Find<FrameworkElement>(view, "ProfileBar")) as Border;
                if (card is null || VisualTreeHelper.GetParent(card) is not FrameworkElement host)
                {
                    failures.Add($"{w}x{h}: the profiles card could not be located — its shape changed");
                    continue;
                }

                // The card's own parent decides the width available to it.
                var available = host.ActualWidth;
                if (available - card.ActualWidth > 2)
                {
                    failures.Add(
                        $"{w}x{h}: the card is {card.ActualWidth:0}px inside a {available:0}px row — " +
                        "it is still content-sized, so the chips cannot wrap across the full width");
                }

                // And the BAR must fill the card. Asserting only the card leaves the 420px cap free to
                // come back: with 14 profiles a capped bar still wraps inside its 420px and still keeps
                // every chip in bounds, so both other tests pass. That mutation survived until this
                // assertion existed — the card being wide is worth nothing if the list inside it is not.
                var bar = Find<FrameworkElement>(view, "ProfileBar");
                if (bar is null)
                {
                    failures.Add($"{w}x{h}: ProfileBar not found");
                    continue;
                }

                var cardInterior = card.ActualWidth - card.Padding.Left - card.Padding.Right;
                if (cardInterior - bar.ActualWidth > 2)
                {
                    failures.Add(
                        $"{w}x{h}: the chip list is {bar.ActualWidth:0}px inside a {cardInterior:0}px card — " +
                        "it is still width-capped, so most profiles stay out of sight");
                }
            }
        });

        failures.Should().BeEmpty(
            "the profiles card must span its row:" + Environment.NewLine +
            string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// T-168 (SPEC-011) — the chips WRAP onto new lines; they never scroll sideways.
    ///
    /// <para>Wrapping is asserted as <b>≥2 distinct chip Y bands</b> rather than "the bar is wide", because
    /// width alone is satisfied by a stretched bar that still clips. The three attributes that make this
    /// work are all load-bearing, and the most fragile is the least obvious: a <c>WrapPanel</c> inside a
    /// <c>ScrollViewer</c> whose horizontal scrolling is <c>Auto</c> or <c>Hidden</c> is measured at
    /// INFINITE width and never wraps. Only <c>Disabled</c> does. This test is what catches that.</para>
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheChipsWrapOntoNewLines_InsteadOfScrollingSideways()
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var view = BuildViewWithProfiles(14);
                LayOut(view, w, h);

                var bar = Find<FrameworkElement>(view, "ProfileBar");
                if (bar is null)
                {
                    failures.Add($"{w}x{h}: ProfileBar not found — the card's shape changed");
                    continue;
                }

                var chips = Descendants<ListBoxItem>(bar).ToList();
                if (chips.Count != 14)
                {
                    failures.Add($"{w}x{h}: expected 14 chips realised, found {chips.Count}");
                    continue;
                }

                var bands = chips
                    .Select(c => Math.Round(c.TranslatePoint(new Point(0, 0), bar).Y))
                    .Distinct()
                    .Count();

                if (bands < 2)
                {
                    failures.Add(
                        $"{w}x{h}: all 14 chips sit on ONE line — the bar is not wrapping. The usual cause " +
                        "is ScrollViewer.HorizontalScrollBarVisibility being anything but Disabled, which " +
                        "measures the WrapPanel at infinite width");
                }

                // Nothing may hang off the right edge: wrapping replaced scrolling, so a chip past the
                // edge is now a silent CLIP rather than something the user can scroll to.
                foreach (var chip in chips)
                {
                    var right = chip.TranslatePoint(new Point(0, 0), bar).X + chip.ActualWidth;
                    if (right > bar.ActualWidth + 2)
                    {
                        failures.Add(
                            $"{w}x{h}: a chip ends at x={right:0} inside a {bar.ActualWidth:0}px bar — clipped");
                        break;
                    }
                }
            }
        });

        failures.Should().BeEmpty(
            "the chip list must wrap:" + Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// T-168 (SPEC-011) — the actions occupy their own row BELOW the chips, and wrap rather than clip.
    ///
    /// <para>Structural, like T-160's footer test one region south: the chips must end above where the
    /// actions begin. An edit that folds them back onto one line fails here rather than reading as merely
    /// "a bit tight" on someone's screen.</para>
    ///
    /// <para>Controls are found by walking <c>ProfileActions</c>, with an explicit count guard. The test
    /// this replaces selected them with <c>b.Content as string</c> containing "Apply to" and had no such
    /// guard — the day either segment gains an icon that filter matches ZERO buttons and the loop passes
    /// green having checked nothing.</para>
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheActionsSitOnTheirOwnRowBelowTheChips_AndWrapInsteadOfClipping()
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var view = BuildViewWithProfiles(14);
                LayOut(view, w, h);

                var bar = Find<FrameworkElement>(view, "ProfileBar");
                var actions = Find<Panel>(view, "ProfileActions");
                if (bar is null || actions is null)
                {
                    failures.Add($"{w}x{h}: ProfileBar or ProfileActions not found — the card's shape changed");
                    continue;
                }

                // Visibility, NOT IsVisible: this harness measures and arranges without a window, so
                // there is no PresentationSource and IsVisible is false for EVERY element. Filtering
                // on it matched zero controls — caught only because the guard below demands 10 (it demanded 8 until T-313 added the Edit button).
                var controls = Descendants<ButtonBase>(actions)
                    .Where(b => b.Visibility == Visibility.Visible)
                    .ToList();
                if (controls.Count < 10)
                {
                    failures.Add(
                        $"{w}x{h}: only {controls.Count} action controls found under ProfileActions — the " +
                        "sweep below would prove nothing (there should be at least 10: with profiles the row holds " +
                        "Save, the Apply pair, Edit, the camera, Thumbnail, Picture, Back up, Restore and Delete)");
                    continue;
                }

                var chipsBottom = bar.TranslatePoint(new Point(0, 0), view).Y + bar.ActualHeight;

                foreach (var c in controls)
                {
                    var topLeft = c.TranslatePoint(new Point(0, 0), view);

                    if (topLeft.Y + 1 < chipsBottom)
                    {
                        failures.Add(
                            $"{w}x{h}: an action starts at y={topLeft.Y:0}, above where the chips end " +
                            $"(y={chipsBottom:0}) — the actions are back on the chip line");
                        break;
                    }

                    if (topLeft.X + c.ActualWidth > w + 1)
                    {
                        failures.Add(
                            $"{w}x{h}: an action ends at x={topLeft.X + c.ActualWidth:0}, past the {w:0}px " +
                            "window — the action row is clipping instead of wrapping");
                        break;
                    }
                }
            }
        });

        failures.Should().BeEmpty(
            "the actions must sit below the chips and wrap:" + Environment.NewLine +
            string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// T-168 (SPEC-011) — the chip list is capped on the VERTICAL axis and SCROLLS past the cap.
    ///
    /// <para>T-161's <c>MaxWidth</c> rotated onto the axis the new layout is free on. Measured, an uncapped
    /// wrap grows the header 154px at 760x620 and pushes Run 74px off-screen, against 72px of slack — so
    /// this is the invariant that keeps the reversal from re-creating T-141.</para>
    ///
    /// <para>Both halves matter. A cap alone would CLIP the profiles past row two, which is the same silent
    /// loss the wrap was introduced to remove, so <c>ScrollableHeight &gt; 0</c> is asserted too.</para>
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheChipListIsCappedAtTwoRows_AndScrollsPastIt_SoTheHeaderCannotGrowWithTheProfileCount()
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in ViewSizes)
            {
                var view = BuildViewWithProfiles(40);
                LayOut(view, w, h);

                var bar = Find<ListBox>(view, "ProfileBar");
                if (bar is null)
                {
                    failures.Add($"{w}x{h}: ProfileBar not found");
                    continue;
                }

                // Read the cap from the view's own resources — never a hand-copied duplicate of it.
                var cap = (double)view.FindResource("ProfileBarMaxHeight");

                if (bar.ActualHeight > cap + 1)
                {
                    failures.Add(
                        $"{w}x{h}: 40 profiles grew the bar to {bar.ActualHeight:0}px, past its {cap:0}px " +
                        "cap — the header now scales with the profile count (T-141)");
                }

                var scroller = Descendants<ScrollViewer>(bar).FirstOrDefault();
                if (scroller is null)
                {
                    failures.Add($"{w}x{h}: the bar has no ScrollViewer — capped content would be clipped");
                    continue;
                }

                if (scroller.ScrollableHeight <= 0)
                {
                    failures.Add(
                        $"{w}x{h}: 40 profiles are capped but ScrollableHeight is {scroller.ScrollableHeight:0} " +
                        "— the profiles past the cap are CLIPPED, not reachable");
                }
            }
        });

        failures.Should().BeEmpty(
            "the chip list must be capped AND scrollable:" + Environment.NewLine +
            string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// T-168 (SPEC-011) — Run stays on screen with a full profile list. The regression T-161 feared, and
    /// the reason the vertical cap exists rather than being taste.
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void RunStaysOnScreen_EvenWith40Profiles()
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in ViewSizes)
            {
                var view = BuildViewWithProfiles(40);
                LayOut(view, w, h);

                var run = Find<FrameworkElement>(view, "RunBatchButton");

                if (run is null)
                {
                    failures.Add($"{w}x{h}: the Run button was not found — this test cannot prove anything");
                    continue;
                }

                var bottom = run.TranslatePoint(new Point(0, 0), view).Y + run.ActualHeight;
                if (bottom > h + 1)
                {
                    failures.Add(
                        $"{w}x{h}: Run ends at y={bottom:0}, past the view's {h:0}px — a full profile list " +
                        "pushed it off-screen");
                }
            }
        });

        failures.Should().BeEmpty(
            "a full profile list must not push Run off-screen:" + Environment.NewLine +
            string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// T-318 (SPEC-011 I198) — the whole footer is on screen however much the header holds: the output options, the
    /// destructive button's row and Run. Shipped before: at the minimum window Run ended 63 px below the view with two
    /// profiles and 113 px with 40.
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(40)]
    public void TheFooterStaysOnScreen_WhateverTheHeaderHolds(int count)
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in ViewSizes)
            {
                var view = BuildViewWithProfiles(count);
                LayOut(view, w, h);

                var footerBottom = BottomOf(view, "BulkFooter");
                var runBottom = BottomOf(view, "RunBatchButton");
                var content = Find<FrameworkElement>(view, "BulkContentArea")!;

                if (footerBottom > h + 1) failures.Add($"{w}x{h}: the footer ends at y={footerBottom:0}, past the view's {h:0}px");
                if (runBottom > h + 1) failures.Add($"{w}x{h}: Run ends at y={runBottom:0}, past the view's {h:0}px");
                if (content.ActualHeight < ContentFloor - 0.5) failures.Add($"{w}x{h}: the content area is {content.ActualHeight:0}, under its {ContentFloor:0} floor");
            }
        });

        failures.Should().BeEmpty(
            $"the footer must be on screen with {count} profiles:" + Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// T-318 (SPEC-011 I198) — a failed batch's block sits under the footer, so it takes its room from the header too and
    /// stays on screen (seen off-screen at 960 x 700 by T-314's build).
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheErrorBlockUnderTheFooter_IsOnScreen_At960x700()
    {
        double footerBottom = 0, viewHeight = 0, headerHeight = 0;

        OnSta(() =>
        {
            var (view, vm, _) = BuildViewWithProfiles(new[] { "Season 1", "Season 2" });
            vm.Operation.ReportFailure(new UserFacingError(
                ErrorCategory.DiskFull, "Not enough disk space for this batch.", "tail", "Free some space, then press Run again."));
            var (w, h) = ViewIn((960, 700));
            viewHeight = h;
            LayOut(view, w, h);
            footerBottom = BottomOf(view, "BulkFooter");
            headerHeight = Find<FrameworkElement>(view, "HeaderScroller")!.ActualHeight;
        });

        footerBottom.Should().BeLessThanOrEqualTo(viewHeight + 1, "the error's hint and Copy button must be on screen");
        headerHeight.Should().BeGreaterThan(0, "the header still shows");
    }

    /// <summary>
    /// T-318 (SPEC-011 I198) — what the window cannot hold of the header scrolls, so nothing in the card is lost, and the
    /// caption that folds the card stays in sight. Where the header fits, there is nothing to scroll.
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheHeaderScrolls_OnlyWhereTheWindowIsTooShortForIt()
    {
        double squeezedScroll = 0, roomyScroll = -1, toggleBottom = 0, viewport = 0;

        OnSta(() =>
        {
            var view = BuildViewWithProfiles(40);
            var (w, h) = ViewIn((960, 600));
            LayOut(view, w, h);
            var header = Find<ScrollViewer>(view, "HeaderScroller")!;
            squeezedScroll = header.ScrollableHeight;
            viewport = header.ViewportHeight;
            var toggle = Find<FrameworkElement>(view, "ProfilesToggle")!;
            toggleBottom = toggle.TranslatePoint(new Point(0, 0), header).Y + toggle.ActualHeight;

            var roomy = BuildViewWithProfiles(40);
            var (rw, rh) = ViewIn((1280, 800));
            LayOut(roomy, rw, rh);
            roomyScroll = Find<ScrollViewer>(roomy, "HeaderScroller")!.ScrollableHeight;
        });

        squeezedScroll.Should().BeGreaterThan(0, "the part of the card that does not fit is reached by scrolling, not clipped");
        toggleBottom.Should().BeLessThanOrEqualTo(viewport + 1, "the caption that folds the card is in sight without scrolling");
        roomyScroll.Should().Be(0, "a header that fits has no scroll bar");
    }

    /// <summary>
    /// T-318 (SPEC-011 I198) — the header's cap follows the window both ways: it closes in when the window shrinks and lets
    /// go when it grows again. A cap worked out from the view's own height would stick at the larger one.
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheHeadersCapFollowsTheWindow_WhenItShrinksAndGrowsAgain()
    {
        var heights = new List<double>();
        var footers = new List<(double Bottom, double View)>();

        OnSta(() =>
        {
            var view = BuildViewWithProfiles(40);
            foreach (var window in new[] { (1280d, 800d), (960d, 600d), (1280d, 800d) })
            {
                var (w, h) = ViewIn(window);
                LayOut(view, w, h);
                heights.Add(Find<FrameworkElement>(view, "HeaderScroller")!.ActualHeight);
                footers.Add((BottomOf(view, "BulkFooter"), h));
            }
        });

        heights[1].Should().BeLessThan(heights[0], "the shorter window caps the header");
        heights[2].Should().BeApproximately(heights[0], 0.5, "the taller window gives the header its height back");
        footers.Should().OnlyContain(f => f.Bottom <= f.View + 1);
    }

    /// <summary>
    /// T-168 (SPEC-011) — one very long profile NAME cannot take the whole row.
    ///
    /// <para><b>This assertion was rewritten because its first version was unfalsifiable.</b> It asserted
    /// the chip does not extend past the bar — but a <c>WrapPanel</c> measures its children against the
    /// available width, so that is true whether or not the label is bounded. Deleting the
    /// <c>MaxWidth</c> the test exists to protect left it green.</para>
    ///
    /// <para>What <c>MaxWidth</c> actually buys is that a 300-character name does not swallow an entire
    /// row and push every other profile down — the chip is bounded, the name trims, and its neighbours
    /// still share the line. That is what is asserted now, and deleting the cap fails it.</para>
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void OneVeryLongProfileNameCannotSwallowTheWholeRow()
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var settings = new FakeSettings();
                settings.SaveProfile(new VideoSplitJoiner.Core.Profiles.CutProfile(
                    new string('W', 300), TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(30)));
                for (var i = 0; i < 3; i++)
                {
                    settings.SaveProfile(new VideoSplitJoiner.Core.Profiles.CutProfile(
                        $"Short {i}", TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(9)));
                }

                var view = new BulkCutView
                {
                    DataContext = new VideoSplitJoiner.App.ViewModels.BulkCutViewModel(
                        new BulkFakeProbe(), new ThrowingFakeSplitEngine(), new FakeThumbnailService(),
                        settings, new FakeBulkTrimEngine()),
                };

                LayOut(view, w, h);

                var bar = Find<FrameworkElement>(view, "ProfileBar");
                var chips = bar is null
                    ? new List<ListBoxItem>()
                    : Descendants<ListBoxItem>(bar).ToList();
                if (bar is null || chips.Count != 4)
                {
                    failures.Add($"{w}x{h}: expected 4 chips, found {chips.Count}");
                    continue;
                }

                var longChip = chips[0];

                // The bound label (220) plus the 28px thumb and the chip's own padding/margins.
                const double ChipCeiling = 300;
                if (longChip.ActualWidth > ChipCeiling)
                {
                    failures.Add(
                        $"{w}x{h}: a 300-character name made its chip {longChip.ActualWidth:0}px wide " +
                        $"(ceiling {ChipCeiling:0}) — the label is unbounded, so one profile swallows the row");
                }

                // …and the neighbours must still share its line.
                var longTop = Math.Round(longChip.TranslatePoint(new Point(0, 0), bar).Y);
                var sharing = chips.Skip(1)
                    .Count(c => Math.Round(c.TranslatePoint(new Point(0, 0), bar).Y) == longTop);
                if (sharing == 0)
                {
                    failures.Add(
                        $"{w}x{h}: the long-named chip is alone on its line — it pushed all 3 other " +
                        "profiles onto later rows");
                }
            }
        });

        failures.Should().BeEmpty(
            "a long name must trim, not widen the chip:" + Environment.NewLine +
            string.Join(Environment.NewLine, failures));
    }

    // ---- T-252: the Profiles card folds to its title line ------------------------------------------------
    //
    // The harness lays out with no window, so IsVisible is false for EVERY element: these tests assert Visibility,
    // never IsVisible. A fold goes through the real TwoWay binding (ProfilesToggle.IsChecked), then a fresh layout.
    // Every open-state height is recorded BEFORE folding, because the children of a collapsed panel keep a stale
    // ActualHeight.

    private static (BulkCutView View, BulkCutViewModel Vm, FakeSettings Settings) BuildFoldRig(int count, bool? storedFold = null)
    {
        var settings = new FakeSettings { BulkProfilesExpanded = storedFold };
        for (var i = 0; i < count; i++)
        {
            settings.SaveProfile(new VideoSplitJoiner.Core.Profiles.CutProfile(
                $"Season {i + 1} opener", TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(30)));
        }

        var vm = new BulkCutViewModel(
            new BulkFakeProbe(), new ThrowingFakeSplitEngine(), new FakeThumbnailService(),
            settings, new FakeBulkTrimEngine());
        return (new BulkCutView { DataContext = vm }, vm, settings);
    }

    private static void SetFolded(BulkCutView view, bool folded, double w, double h)
    {
        Find<ToggleButton>(view, "ProfilesToggle")!.IsChecked = !folded;
        LayOut(view, w, h);
    }

    private static double ChevronAngle(BulkCutView view)
        => ((RotateTransform)Find<FrameworkElement>(view, "Chevron")!.RenderTransform).Angle;

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheProfilesCardIsOpenByDefault_AndShowsTheOpenCaption()
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var (view, _, settings) = BuildFoldRig(3);
                var writesBefore = settings.ProfilesExpandedWrites;   // the fake's own setup writes none, but measure rather than assume
                LayOut(view, w, h);

                var toggle = Find<ToggleButton>(view, "ProfilesToggle");
                var body = Find<FrameworkElement>(view, "ProfilesBody");
                var summary = Find<FrameworkElement>(view, "ProfilesSummaryText");
                if (toggle is null || body is null || summary is null)
                {
                    failures.Add($"{w}x{h}: ProfilesToggle / ProfilesBody / ProfilesSummaryText not found - the card's shape changed");
                    continue;
                }

                // Launching writes nothing back: a binding or Loaded change that stored `true` at launch would fail here.
                if (settings.ProfilesExpandedWrites != writesBefore) failures.Add($"{w}x{h}: laying the view out wrote the fold setting {settings.ProfilesExpandedWrites - writesBefore} time(s)");
                if (settings.BulkProfilesExpanded is not null) failures.Add($"{w}x{h}: an absent key became {settings.BulkProfilesExpanded}");

                if (body.Visibility != Visibility.Visible) failures.Add($"{w}x{h}: open, but the body is {body.Visibility}");
                if (summary.Visibility != Visibility.Collapsed) failures.Add($"{w}x{h}: open, but the summary is {summary.Visibility}");
                if (ChevronAngle(view) != 0) failures.Add($"{w}x{h}: open, but the chevron is turned {ChevronAngle(view)}");
                if (!Equals(toggle.ToolTip, "Hide profiles")) failures.Add($"{w}x{h}: open, but the tooltip is '{toggle.ToolTip}'");
                if (toggle.IsChecked != true) failures.Add($"{w}x{h}: open, but the toggle is {toggle.IsChecked}");
            }
        });

        failures.Should().BeEmpty("a settings file without the key opens the card:" + Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void TheToggleDrivesTheViewModelAndTheSettings_BothWays(int count)
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var (view, vm, settings) = BuildFoldRig(count);
                LayOut(view, w, h);
                var body = Find<FrameworkElement>(view, "ProfilesBody")!;
                var summary = Find<TextBlock>(view, "ProfilesSummaryText")!;

                SetFolded(view, folded: true, w, h);
                if (vm.ProfilesExpanded) failures.Add($"{w}x{h}: folded, but the view-model still says open");
                if (settings.BulkProfilesExpanded != false) failures.Add($"{w}x{h}: folded, but the setting is {settings.BulkProfilesExpanded?.ToString() ?? "null"}");
                if (body.Visibility != Visibility.Collapsed) failures.Add($"{w}x{h}: folded, but the body is {body.Visibility}");
                if (summary.Text != $"{count} saved") failures.Add($"{w}x{h}: folded, the summary reads '{summary.Text}'");

                SetFolded(view, folded: false, w, h);
                if (!vm.ProfilesExpanded) failures.Add($"{w}x{h}: reopened, but the view-model still says folded");
                if (settings.BulkProfilesExpanded != true) failures.Add($"{w}x{h}: reopened, but the setting is {settings.BulkProfilesExpanded?.ToString() ?? "null"}");
                if (body.Visibility != Visibility.Visible) failures.Add($"{w}x{h}: reopened, but the body is {body.Visibility}");
                if (summary.Visibility != Visibility.Collapsed) failures.Add($"{w}x{h}: reopened, but the summary is {summary.Visibility}");
                if (ChevronAngle(view) != 0) failures.Add($"{w}x{h}: reopened, but the chevron is turned {ChevronAngle(view)}");
                if (!Equals(Find<ToggleButton>(view, "ProfilesToggle")!.ToolTip, "Hide profiles")) failures.Add($"{w}x{h}: reopened, but the tooltip is not 'Hide profiles'");
            }
        });

        failures.Should().BeEmpty("the toggle is bound TwoWay to the view-model, which writes the setting:" + Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    /// <summary>
    /// The "remembered" half, through the real view: a view built over a settings object that already holds <c>false</c> comes up
    /// FOLDED, and building and laying it out writes nothing back.
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public void ALaunchOverAFoldedSetting_ComesUpFolded_AndWritesNothing(int count)
    {
        var failures = new List<string>();
        var expected = count == 0 ? "none saved" : $"{count} saved";

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var (view, vm, settings) = BuildFoldRig(count, storedFold: false);
                var writesBefore = settings.ProfilesExpandedWrites;
                LayOut(view, w, h);

                var toggle = Find<ToggleButton>(view, "ProfilesToggle")!;
                var body = Find<FrameworkElement>(view, "ProfilesBody")!;
                var summary = Find<TextBlock>(view, "ProfilesSummaryText")!;

                if (body.Visibility != Visibility.Collapsed) failures.Add($"{w}x{h}: stored folded, but the card launched with its body {body.Visibility}");
                if (summary.Visibility != Visibility.Visible || summary.Text != expected) failures.Add($"{w}x{h}: stored folded, the summary is {summary.Visibility} and reads '{summary.Text}'");
                if (ChevronAngle(view) != -90) failures.Add($"{w}x{h}: stored folded, the chevron is turned {ChevronAngle(view)}");
                if (!Equals(toggle.ToolTip, "Show profiles")) failures.Add($"{w}x{h}: stored folded, the tooltip is '{toggle.ToolTip}'");
                if (vm.ProfilesExpanded) failures.Add($"{w}x{h}: stored folded, the view-model says open");
                if (settings.ProfilesExpandedWrites != writesBefore) failures.Add($"{w}x{h}: launching folded wrote the setting {settings.ProfilesExpandedWrites - writesBefore} time(s)");
                if (settings.BulkProfilesExpanded != false) failures.Add($"{w}x{h}: launching folded left the setting at {settings.BulkProfilesExpanded?.ToString() ?? "null"}");
            }
        });

        failures.Should().BeEmpty("a remembered fold is shown at launch, and showing it is not a write:" + Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheSelectedProfile_SurvivesAFoldInTheView()
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var (view, vm, _) = BuildFoldRig(3);
                LayOut(view, w, h);
                var bar = Find<ListBox>(view, "ProfileBar")!;
                bar.SelectedItem = vm.Profiles[1];
                var second = vm.Profiles[1];
                if (!ReferenceEquals(vm.SelectedProfile, second))
                {
                    failures.Add($"{w}x{h}: precondition - the bar did not drive the selection");
                    continue;
                }

                SetFolded(view, folded: true, w, h);
                SetFolded(view, folded: false, w, h);

                if (!ReferenceEquals(bar.SelectedItem, second)) failures.Add($"{w}x{h}: the bar lost its selection across a fold");
                if (!ReferenceEquals(vm.SelectedProfile, second)) failures.Add($"{w}x{h}: the view-model lost its selection across a fold");
            }
        });

        failures.Should().BeEmpty(
            "ProfileBar.SelectedItem is bound TwoWay, so hiding and re-showing the list is where a selection could be lost:"
            + Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void AFoldedCard_HidesTheBody_AndKeepsTheTitleLineWithItsCount(int count)
    {
        var failures = new List<string>();
        var expected = count == 0 ? "none saved" : $"{count} saved";

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var (view, _, _) = BuildFoldRig(count);
                LayOut(view, w, h);
                SetFolded(view, folded: true, w, h);

                var toggle = Find<ToggleButton>(view, "ProfilesToggle")!;
                var body = Find<FrameworkElement>(view, "ProfilesBody")!;
                var summary = Find<TextBlock>(view, "ProfilesSummaryText")!;

                if (body.Visibility != Visibility.Collapsed) failures.Add($"{w}x{h}: folded, but the body is {body.Visibility}");
                if (toggle.Visibility != Visibility.Visible || toggle.ActualHeight <= 0) failures.Add($"{w}x{h}: folded, the caption toggle is gone ({toggle.Visibility}, {toggle.ActualHeight:0} high)");
                if (summary.Visibility != Visibility.Visible || summary.ActualHeight <= 0) failures.Add($"{w}x{h}: folded, the summary is gone ({summary.Visibility}, {summary.ActualHeight:0} high)");
                if (summary.Text != expected) failures.Add($"{w}x{h}: folded, the summary reads '{summary.Text}', not '{expected}'");
                if (ChevronAngle(view) != -90) failures.Add($"{w}x{h}: folded, the chevron is turned {ChevronAngle(view)}, not -90");
                if (!Equals(toggle.ToolTip, "Show profiles")) failures.Add($"{w}x{h}: folded, the tooltip is '{toggle.ToolTip}'");
            }
        });

        failures.Should().BeEmpty("a folded card never hides that profiles exist:" + Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void AFoldedCard_IsOneLine_AndGivesItsHeightBackToTheContent()
    {
        var failures = new List<string>();
        var measured = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var (view, _, _) = BuildFoldRig(3);
                LayOut(view, w, h);

                var content = Find<FrameworkElement>(view, "BulkContentArea")!;
                var bar = Find<FrameworkElement>(view, "ProfileBar")!;
                var actions = Find<FrameworkElement>(view, "ProfileActions")!;
                var card = CardBorderAround(bar) as Border;
                if (card is null)
                {
                    failures.Add($"{w}x{h}: the card could not be located");
                    continue;
                }

                // Everything open is recorded before the fold.
                var contentOpen = content.ActualHeight;
                var barOpen = bar.ActualHeight;
                var actionsOpen = actions.ActualHeight;
                var cardOpen = card.ActualHeight;

                SetFolded(view, folded: true, w, h);

                var line = Find<FrameworkElement>(view, "ProfilesCaptionLine")!;
                var cardFolded = card.ActualHeight;
                var contentFolded = content.ActualHeight;
                measured.Add($"{w}x{h}: card {cardOpen:0.#} -> {cardFolded:0.#} (line {line.ActualHeight:0.#}); content {contentOpen:0.#} -> {contentFolded:0.#} (bar {barOpen:0.#}, actions {actionsOpen:0.#})");

                // One line: the caption line + the card's padding (7 + 7) and border (1 + 1), and a pixel of layout rounding.
                if (cardFolded > line.ActualHeight + 14 + 2 + 1)
                {
                    failures.Add($"{w}x{h}: the folded card is {cardFolded:0.#} high, more than its title line {line.ActualHeight:0.#} + 14 + 2 + 1");
                }

                // The card gave back at least what its body took (the body's 6 px gap and the action row's 8 px gap included).
                var gaveBack = cardOpen - cardFolded;
                if (gaveBack < barOpen + actionsOpen + 6 + 8 - 2)
                {
                    failures.Add($"{w}x{h}: the card shrank by only {gaveBack:0.#}, but its body was {barOpen + actionsOpen + 6 + 8:0.#} high");
                }

                // And the content area took it. The precondition is asserted, not skipped: the content row is '*' above its
                // MinHeight floor, so it takes everything the header gives back - but sat ON the floor, an overflow would
                // absorb the growth first and the arithmetic below would not hold.
                if (contentOpen <= ContentFloor + 0.5)
                {
                    failures.Add($"{w}x{h}: precondition - the content area is {contentOpen:0.#}, on its {ContentFloor:0} floor, so this test cannot prove the space comes back");
                }
                else if (contentFolded - contentOpen < gaveBack - 2)
                {
                    failures.Add($"{w}x{h}: the content grew by {contentFolded - contentOpen:0.#}, not the {gaveBack:0.#} the card gave back");
                }
            }
        });

        failures.Should().BeEmpty(
            "folding must hand its height to the preview and the list:" + Environment.NewLine +
            string.Join(Environment.NewLine, failures) + Environment.NewLine + string.Join(Environment.NewLine, measured));
        measured.Should().NotBeEmpty();
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void With40Profiles_FoldingGivesBackAtLeastTheChipListsCap()
    {
        var failures = new List<string>();
        var measured = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var (view, _, _) = BuildFoldRig(40);
                LayOut(view, w, h);

                var cap = (double)view.FindResource("ProfileBarMaxHeight");
                var content = Find<FrameworkElement>(view, "BulkContentArea")!;
                var card = (Border)CardBorderAround(Find<FrameworkElement>(view, "ProfileBar"))!;
                var contentOpen = content.ActualHeight;
                var cardOpen = card.ActualHeight;

                SetFolded(view, folded: true, w, h);

                var gaveBack = cardOpen - card.ActualHeight;
                measured.Add($"{w}x{h}: card {cardOpen:0.#} -> {card.ActualHeight:0.#}; content {contentOpen:0.#} -> {content.ActualHeight:0.#} (cap {cap:0})");
                if (gaveBack < cap - 2)
                {
                    failures.Add($"{w}x{h}: folding 40 profiles gave back {gaveBack:0.#}, less than the chip list's {cap:0} cap");
                }
            }
        });

        failures.Should().BeEmpty(
            "the card's height is what a full list costs the header:" + Environment.NewLine +
            string.Join(Environment.NewLine, failures) + Environment.NewLine + string.Join(Environment.NewLine, measured));
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheFoldWrapperIsAPanelNotABorder_SoTheCardLookupStillFindsTheCard()
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var (view, _, _) = BuildFoldRig(1);
                LayOut(view, w, h);

                var body = Find<FrameworkElement>(view, "ProfilesBody");
                if (body is not Panel)
                {
                    failures.Add($"{w}x{h}: ProfilesBody is a {body?.GetType().Name ?? "missing element"}, not a Panel - a Border would silently become 'the card'");
                }

                var card = CardBorderAround(Find<FrameworkElement>(view, "ProfileBar")) as Border;
                if (card is null || VisualTreeHelper.GetParent(card) is not FrameworkElement host)
                {
                    failures.Add($"{w}x{h}: the card could not be located");
                    continue;
                }

                if (ReferenceEquals(card, body))
                {
                    failures.Add($"{w}x{h}: the card lookup found the fold wrapper");
                }

                if (host.ActualWidth - card.ActualWidth > 2)
                {
                    failures.Add($"{w}x{h}: the card is {card.ActualWidth:0}px inside a {host.ActualWidth:0}px row");
                }
            }
        });

        failures.Should().BeEmpty("the T-168 width test measures the card, not a wrapper:" + Environment.NewLine + string.Join(Environment.NewLine, failures));
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheApplyNoteIsOutsideTheFold_SoAFoldCannotHideIt()
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var (view, _, _) = BuildFoldRig(1);
                LayOut(view, w, h);

                var note = Find<FrameworkElement>(view, "ApplyReportNote");
                var body = Find<FrameworkElement>(view, "ProfilesBody");
                if (note is null || body is null)
                {
                    failures.Add($"{w}x{h}: ApplyReportNote / ProfilesBody not found");
                    continue;
                }

                if (Descendants<FrameworkElement>(body).Contains(note))
                {
                    failures.Add($"{w}x{h}: the apply note sits inside the folding body - a fold would hide the report of what the user just did");
                }
            }
        });

        failures.Should().BeEmpty(string.Join(Environment.NewLine, failures));
    }

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheCaptionToggle_IsNamedForScreenReaders_AndKeepsItsKeyboardFocusVisual()
    {
        OnSta(() =>
        {
            var (view, _, _) = BuildFoldRig(1);
            LayOut(view, 1280, 800);

            var toggle = Find<ToggleButton>(view, "ProfilesToggle")!;
            System.Windows.Automation.AutomationProperties.GetName(toggle).Should().Be("Profiles");
            toggle.FocusVisualStyle.Should().NotBeNull("the default keyboard focus visual stays, so Tab + Space is visibly on the caption");
        });
    }

    /// <summary>
    /// Walks UP from the profile bar to the card <c>Border</c> that encloses it. The card has no
    /// <c>x:Name</c>, and giving it one purely for a test would be the test dictating the view's shape.
    /// </summary>
    private static DependencyObject? CardBorderAround(DependencyObject? from)
    {
        var node = from is null ? null : VisualTreeHelper.GetParent(from);
        while (node is not null and not Border)
        {
            node = VisualTreeHelper.GetParent(node);
        }

        return node;
    }

    // ---- T-316: dragging a chip -------------------------------------------------------------------

    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheProfileBar_TakesDrops_AndItsTooltipSaysChipsCanBeDragged()
    {
        OnSta(() =>
        {
            var view = BuildViewWithProfiles(3);
            LayOut(view, 1280, 800);
            var bar = Find<ListBox>(view, "ProfileBar")!;

            bar.AllowDrop.Should().BeTrue();
            ((string)bar.ToolTip).Should().Contain("Drag a chip to reorder");
        });
    }

    /// <summary>The mark is an overlay: showing either edge changes no size, so the header never grows (I153).</summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void AChipsInsertionMark_ShowsOneEdge_IsNotHitTestable_AndChangesNoSize()
    {
        OnSta(() =>
        {
            var view = BuildViewWithProfiles(3);
            LayOut(view, 1280, 800);
            var bar = Find<ListBox>(view, "ProfileBar")!;
            var chip = (ListBoxItem)bar.ItemContainerGenerator.ContainerFromIndex(1);
            var before = (Rectangle)chip.Template.FindName("DropBefore", chip);
            var after = (Rectangle)chip.Template.FindName("DropAfter", chip);
            var sizes = (chip.ActualWidth, chip.ActualHeight, bar.ActualWidth, bar.ActualHeight);

            before.IsHitTestVisible.Should().BeFalse();
            after.IsHitTestVisible.Should().BeFalse();
            (before.Visibility, after.Visibility).Should().Be((Visibility.Hidden, Visibility.Hidden));

            foreach (var (side, expected) in new[]
            {
                (MarkSide.Before, (Visibility.Visible, Visibility.Hidden)),
                (MarkSide.After, (Visibility.Hidden, Visibility.Visible)),
                (MarkSide.None, (Visibility.Hidden, Visibility.Hidden)),
            })
            {
                BulkCutView.SetProfileDropMarker(chip, side);
                LayOut(view, 1280, 800);

                (before.Visibility, after.Visibility).Should().Be(expected, side.ToString());
                (chip.ActualWidth, chip.ActualHeight, bar.ActualWidth, bar.ActualHeight).Should().Be(sizes, side.ToString());
            }
        });
    }

    // ---- plumbing ---------------------------------------------------------------------------------
    //
    // T-162: the STA worker, theme loading and visual-tree helpers moved to StaViewHarness so the Split
    // screen's layout suite could share them. They could NOT be copied - Application is a process-wide
    // singleton pinned to its creating thread and the themes hold unfrozen Freezables, so a second STA
    // worker fails with "cannot access Freezable across threads".

    /// <summary>
    /// T-190 review — the Exact note names every codec and file type that still snaps and is long (about 160 characters). It
    /// sits in the footer's WrapPanel;
    /// a WrapPanel moves a child to the next line when it does not fit but never shrinks it, so a TextBlock that does not
    /// wrap and is wider than the footer is CLIPPED. Laid out at every window size, in Exact, the note must end inside the
    /// window.
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheExactPrecisionNote_StaysInsideTheWindow_AtEveryRealisticWindowSize()
    {
        var failures = new List<string>();
        var measured = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var view = new BulkCutView { DataContext = new NoteHolder(BulkCutViewModel.ExactPrecisionNote) };
                LayOut(view, w, h);

                var note = Find<TextBlock>(view, "PrecisionNoteText");
                if (note is null)
                {
                    failures.Add($"{w}x{h}: PrecisionNoteText not found — the footer's shape changed");
                    continue;
                }

                var left = note.TranslatePoint(new Point(0, 0), view).X;
                var right = left + note.ActualWidth;
                measured.Add($"{w}x{h}: note x={left:0}..{right:0}, {note.ActualHeight:0} px high");
                if (note.Text != BulkCutViewModel.ExactPrecisionNote)
                {
                    failures.Add($"{w}x{h}: the note is not bound ('{note.Text}')");
                }

                if (right > w + 1)
                {
                    failures.Add($"{w}x{h}: the Exact note ends at x={right:0}, past the {w:0}px window — it is clipped");
                }
            }
        });

        failures.Should().BeEmpty(
            "the Exact note must wrap rather than run off the window:" + Environment.NewLine
            + string.Join(Environment.NewLine, failures) + Environment.NewLine + string.Join(Environment.NewLine, measured));
    }

    /// <summary>
    /// T-288 — the preview pane's four set-at-playhead buttons need a DataContext with a selection and four commands, and
    /// nothing else: a stub, as <see cref="NoteHolder"/> is for the footer note (an unbound property only fails a binding
    /// quietly, which is the same thing the app does while a row is being replaced).
    /// </summary>
    private sealed record FourButtonHolder(
        string PrecisionNote,
        bool HasSelection,
        RelayCommand SetIntroAtPlayheadCommand,
        RelayCommand SetIntroAtPlayheadForAllCommand,
        RelayCommand SetOutroAtPlayheadCommand,
        RelayCommand SetOutroAtPlayheadForAllCommand);

    private static FourButtonHolder FourButtons()
    {
        var command = new RelayCommand(_ => { }, _ => true);
        return new FourButtonHolder(
            BulkCutViewModel.ExactPrecisionNote, HasSelection: true, command, command, command, command);
    }

    private static readonly string[] FourButtonNames =
    {
        "SetIntroThisButton", "SetIntroAllButton", "SetOutroThisButton", "SetOutroAllButton",
    };

    /// <summary>
    /// T-288 (SPEC-011 I33/I34/I103) — four buttons in two lines, one line per cut part: intro-end (this video, all ticked) above
    /// outro-start (this video, all ticked); the two "all ticked" buttons are the pane's HeroButtons, the two "this video"
    /// ones the theme's default Button; each is named for a screen reader; and the checkbox that used to decide the scope
    /// is gone. A Grid, so a narrow pane cannot reflow the four into a misleading order — checked at every window size
    /// and in both layouts (the stacked layout is switched on the panel itself, as <c>OrientedSplitPanelTests</c> does,
    /// since the harness has no Window to bind <c>IsVertical</c> from).
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheFourSetAtPlayheadButtons_LieOutTwoByTwo_InBothLayouts_AndTheCheckboxIsGone(bool stacked)
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            foreach (var (w, h) in Sizes)
            {
                var view = new BulkCutView { DataContext = FourButtons() };
                LayOut(view, w, h);   // the visual tree exists only once the view has been measured
                if (stacked)
                {
                    Find<OrientedSplitPanel>(view, "BulkContentArea")!.IsVertical = true;
                    LayOut(view, w, h);
                }
                else
                {
                    // the Bulk default the app starts at (the harness has no Window to bind the ratio from): the preview pane gets 40 %
                    Find<OrientedSplitPanel>(view, "BulkContentArea")!.HorizontalRatio = 0.4;
                    LayOut(view, w, h);
                }

                var buttons = FourButtonNames.Select(n => Find<Button>(view, n)).ToArray();
                if (buttons.Any(b => b is null))
                {
                    failures.Add($"{w}x{h}{(stacked ? " stacked" : string.Empty)}: a set-at-playhead button is missing");
                    continue;
                }

                var at = buttons.Select(b => b!.TranslatePoint(new Point(0, 0), view)).ToArray();
                var tag = $"{w}x{h}{(stacked ? " stacked" : string.Empty)}";
                var (introThis, introAll, outroThis, outroAll) = (at[0], at[1], at[2], at[3]);

                if (Math.Abs(introThis.Y - introAll.Y) > 1) failures.Add($"{tag}: the intro-end pair is not on one line ({introThis.Y:0} vs {introAll.Y:0})");
                if (Math.Abs(outroThis.Y - outroAll.Y) > 1) failures.Add($"{tag}: the outro-start pair is not on one line ({outroThis.Y:0} vs {outroAll.Y:0})");
                if (outroThis.Y <= introThis.Y + 1) failures.Add($"{tag}: the outro-start line is not below the intro-end line");
                if (introAll.X <= introThis.X + 1) failures.Add($"{tag}: 'all ticked' is not to the right of 'this video' on the intro-end line");
                if (outroAll.X <= outroThis.X + 1) failures.Add($"{tag}: 'all ticked' is not to the right of 'this video' on the outro-start line");
                if (Math.Abs(introThis.X - outroThis.X) > 1 || Math.Abs(introAll.X - outroAll.X) > 1) failures.Add($"{tag}: the two columns do not line up");

                var hero = Application.Current.FindResource("HeroButton");
                if (!ReferenceEquals(buttons[1]!.Style, hero) || !ReferenceEquals(buttons[3]!.Style, hero)) failures.Add($"{tag}: an 'all ticked' button is not a HeroButton");
                if (ReferenceEquals(buttons[0]!.Style, hero) || ReferenceEquals(buttons[2]!.Style, hero)) failures.Add($"{tag}: a 'this video' button is a HeroButton");

                foreach (var b in buttons.Select(x => x!))
                {
                    var name = System.Windows.Automation.AutomationProperties.GetName(b);
                    if (name.Length == 0 || name != b.Content as string) failures.Add($"{tag}: {b.Name} has Automation name '{name}', content '{b.Content}'");
                    if (b.ActualWidth < 40 || b.ActualHeight < 16) failures.Add($"{tag}: {b.Name} laid out at {b.ActualWidth:0}x{b.ActualHeight:0}");

                    // The labels are long and the font is a wide mono face: a label must WRAP at a narrow column, never be clipped
                    // (the end of it says "this video" or "all ticked"). The text must lie wholly inside its button.
                    var label = Descendants<TextBlock>(b).FirstOrDefault();
                    if (label is null) { failures.Add($"{tag}: {b.Name} has no label text"); }
                    else
                    {
                        if (label.TextWrapping != TextWrapping.Wrap) failures.Add($"{tag}: {b.Name}'s label does not wrap");
                        var labelBox = label.TranslatePoint(new Point(0, 0), b);
                        if (labelBox.X < -0.5 || labelBox.X + label.ActualWidth > b.ActualWidth + 0.5) failures.Add($"{tag}: {b.Name}'s label ({label.ActualWidth:0} px) runs outside its {b.ActualWidth:0} px button");
                        if (labelBox.Y < -0.5 || labelBox.Y + label.ActualHeight > b.ActualHeight + 0.5) failures.Add($"{tag}: {b.Name}'s label ({label.ActualHeight:0} px high) is clipped by its {b.ActualHeight:0} px button");
                    }
                    if (b.TranslatePoint(new Point(0, 0), view).X + b.ActualWidth > w + 1) failures.Add($"{tag}: {b.Name} runs past the window");
                }

                if (Descendants<CheckBox>(view).Any(c => c.Content as string == "Apply to all ticked videos")) failures.Add($"{tag}: the scope checkbox is still there");
                if (Descendants<TextBlock>(view).Any(t => t.Text.Contains("applies to every ticked video", StringComparison.Ordinal) || t.Text.Contains("applies to the previewed video only", StringComparison.Ordinal))) failures.Add($"{tag}: the scope note is still there");
            }
        });

        failures.Should().BeEmpty(string.Join(Environment.NewLine, failures));
    }

    private sealed record NoteHolder(string PrecisionNote);

    private static void OnSta(Action body) => StaViewHarness.OnSta(body);

    private static void LayOut(FrameworkElement view, double width, double height)
        => StaViewHarness.LayOut(view, width, height);

    private static T? Find<T>(DependencyObject root, string name)
        where T : FrameworkElement
        => StaViewHarness.Find<T>(root, name);

    private static IEnumerable<T> Descendants<T>(DependencyObject root)
        where T : DependencyObject
        => StaViewHarness.Descendants<T>(root);

    // ---- T-253: the run options are greyed while a run waits or runs (SPEC-011) ------------------------

    /// <summary>
    /// A24 — the three footer options take their enabled state from the run lock, by binding (read off the binding itself,
    /// never off IsVisible or focus): Exact cut and Replace originals from CanChangeRunOptions, Overwrite from
    /// CanChangeOverwrite (which also folds in Replace making it inert).
    /// </summary>
    [Trait("serves-spec", "SPEC-011")]
    [Fact]
    public void TheRunOptions_AreBoundToTheRunLock()
    {
        var failures = new List<string>();

        OnSta(() =>
        {
            var view = BuildViewWithProfiles(0);
            var (w, h) = Sizes[0];
            LayOut(view, w, h);

            foreach (var (name, path) in new[]
            {
                ("ExactCutCheckBox", nameof(BulkCutViewModel.CanChangeRunOptions)),
                ("ReplaceOriginalCheckBox", nameof(BulkCutViewModel.CanChangeRunOptions)),
                ("OverwriteCheckBox", nameof(BulkCutViewModel.CanChangeOverwrite)),
            })
            {
                var box = Find<CheckBox>(view, name);
                if (box is null)
                {
                    failures.Add($"{name} is missing from the view");
                    continue;
                }

                var bound = System.Windows.Data.BindingOperations
                    .GetBindingExpression(box, UIElement.IsEnabledProperty)?.ParentBinding.Path.Path;
                if (bound != path)
                {
                    failures.Add($"{name}.IsEnabled is bound to '{bound ?? "nothing"}', not {path}");
                }
            }
        });

        failures.Should().BeEmpty();
    }
}
