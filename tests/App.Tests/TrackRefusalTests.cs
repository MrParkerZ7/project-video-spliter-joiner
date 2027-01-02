using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using VideoSplitJoiner.App.ViewModels;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-346 (SPEC-001 I95): a video no output of its name can hold is refused as it is loaded, with the track named, before a cut
/// is placed or Run.
/// </summary>
public sealed class TrackRefusalTests
{
    private const string Refused = @"C:\videos\renamed.mp4";

    private static BulkFakeProbe Probe()
    {
        var probe = new BulkFakeProbe();
        probe.SetCodecs(Refused, "vp8");
        probe.SetContainer(Refused, "matroska,webm");
        return probe;
    }

    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task TheSplitScreen_RefusesTheFileAsItIsLoaded()
    {
        var vm = new SplitViewModel(Probe(), new SplitViewModelTests.FakeSplitEngine());

        await vm.LoadAsync(Refused);

        vm.InputPath.Should().BeNull("a refused file is not loaded");
        vm.CanRunSplit.Should().BeFalse();
        vm.Operation.State.Should().Be(OperationState.Failed);
        vm.Operation.Error!.Message.Should().Contain("VP8 picture (track 1)").And.Contain(".mp4").And.Contain("name it .mkv");
        vm.StatusText.Should().Be(vm.Operation.Error.Message);
    }

    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task TheSplitScreen_LoadsAFileAnotherMuxerTakes()
    {
        var probe = new BulkFakeProbe();
        const string path = @"C:\videos\film.m4v";
        probe.SetCodecs(path, "h264", "eac3");
        var vm = new SplitViewModel(probe, new SplitViewModelTests.FakeSplitEngine());

        await vm.LoadAsync(path);

        vm.InputPath.Should().Be(path);
        vm.Operation.Error.Should().BeNull();
    }

    [Trait("serves-spec", "SPEC-001")]
    [Fact]
    public async Task ABulkRow_SaysWhyItIsRefused_AndIsNotRun()
    {
        var probe = Probe();
        var vm = new BulkCutViewModel(
            probe, new ThrowingFakeSplitEngine(), new FakeThumbnailService(), new FakeSettings(), new FakeBulkTrimEngine(),
            thumbnailDebounce: TimeSpan.FromMilliseconds(1));

        await vm.AddFilesAsync(new[] { Refused });

        var row = vm.Items.Single();
        row.RowState.Should().Be(RowState.LoadFailed);
        row.IsEnabled.Should().BeFalse();
        row.ExclusionReason.Should().Contain("VP8 picture (track 1)").And.Contain("name it .mkv");
    }
}
