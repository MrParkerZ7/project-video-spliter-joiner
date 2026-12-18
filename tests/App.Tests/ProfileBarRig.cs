using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Controls;
using VideoSplitJoiner.App.ViewModels;
using VideoSplitJoiner.App.Views;
using VideoSplitJoiner.Core.Profiles;

namespace VideoSplitJoiner.App.Tests;

/// <summary>A real <see cref="BulkCutView"/> over a view model that already holds saved profiles (in-memory settings).</summary>
internal static class ProfileBarRig
{
    /// <summary>Builds a real BulkCutView whose view-model already holds <paramref name="count"/> profiles.</summary>
    internal static BulkCutView BuildViewWithProfiles(int count)
        => BuildViewWithProfiles(Enumerable.Range(1, count).Select(i => $"Season {i} opener")).View;

    /// <summary>The same, with the names given, handing back the view model and its settings. Build it on the STA worker.</summary>
    internal static (BulkCutView View, BulkCutViewModel Vm, FakeSettings Settings) BuildViewWithProfiles(IEnumerable<string> names)
    {
        var settings = new FakeSettings();
        foreach (var name in names)
        {
            settings.SaveProfile(new CutProfile(name, TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(30)));
        }

        var vm = new BulkCutViewModel(
            new BulkFakeProbe(), new ThrowingFakeSplitEngine(), new FakeThumbnailService(), settings, new FakeBulkTrimEngine());
        return (new BulkCutView { DataContext = vm }, vm, settings);
    }

    /// <summary>The profile bar of a laid-out view.</summary>
    internal static ListBox BarOf(BulkCutView view) => StaViewHarness.Find<ListBox>(view, "ProfileBar")!;
}
