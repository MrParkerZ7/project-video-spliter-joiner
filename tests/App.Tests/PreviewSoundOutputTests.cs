using System;
using System.Reflection;
using FluentAssertions;
using Unosquare.FFME;
using Unosquare.FFME.Common;
using VideoSplitJoiner.App.Media;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-291 — the preview's sound never goes through FFME's DirectSound output while there is a device: FFME leaves its DirectSound
/// objects to the garbage collector, which ended the process now and then after a file was closed.
/// </summary>
public class PreviewSoundOutputTests
{
    [Theory]
    [InlineData(1u)]
    [InlineData(6u)]
    public void With_a_sound_device_the_preview_plays_through_WinMM(uint devices)
    {
        var options = new RendererOptions();

        PreviewSoundOutput.Choose(options, devices);

        options.UseLegacyAudioOut.Should().BeTrue();
    }

    [Fact]
    public void Without_a_sound_device_WinMM_is_not_asked_since_FFME_would_fail_the_open()
    {
        var options = new RendererOptions { UseLegacyAudioOut = true };   // the last file had a device

        PreviewSoundOutput.Choose(options, 0);

        options.UseLegacyAudioOut.Should().BeFalse();
    }

    [Fact]
    public void The_player_chooses_before_FFME_makes_the_sound_output_of_each_file() => StaViewHarness.OnSta(() =>
    {
        const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var chosen = new RendererOptions();
        PreviewSoundOutput.Choose(chosen);
        var element = new MediaElement();
        var player = new FfmeMediaPlayer(element);
        element.RendererOptions.UseLegacyAudioOut = !chosen.UseLegacyAudioOut;

        // FFME raises MediaOpening just before it makes the renderers, and gives no public way to raise it.
        var media = Activator.CreateInstance(typeof(MediaOptions), nonPublic: true);
        var opening = Activator.CreateInstance(typeof(MediaOpeningEventArgs), Any, null, new[] { media, null }, null);
        typeof(FfmeMediaPlayer).GetMethod("OnMediaOpening", Any)!.Invoke(player, new[] { element, opening });

        element.RendererOptions.UseLegacyAudioOut.Should().Be(chosen.UseLegacyAudioOut);
    });
}
