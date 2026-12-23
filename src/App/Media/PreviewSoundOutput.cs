using System.Runtime.InteropServices;
using Unosquare.FFME.Common;

namespace VideoSplitJoiner.App.Media;

/// <summary>
/// T-291 — which of FFME's two sound outputs the preview uses: WinMM, never DirectSound while there is a device to play on.
///
/// <para>FFME 7.0.361-beta.1 makes a DirectSound device and two buffers for each file it opens and never releases them: they are left
/// to the garbage collector, which may release the device before its buffers. The device frees the buffers with it, so the
/// collector then reads freed memory and the process ends (0xC0000005, on the finalizer thread, with no managed exception).
/// FFME's WinMM output closes its handle itself when a file is closed.</para>
/// </summary>
public static class PreviewSoundOutput
{
    /// <summary>Choose for the file about to be opened. Call it before FFME makes its renderers (<c>MediaOpening</c>).</summary>
    public static void Choose(RendererOptions options) => Choose(options, waveOutGetNumDevs());

    /// <summary>
    /// With no sound device FFME's WinMM output throws, which fails the open; its DirectSound output then makes nothing at all, and
    /// the file plays silent.
    /// </summary>
    internal static void Choose(RendererOptions options, uint devices) => options.UseLegacyAudioOut = devices > 0;

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint waveOutGetNumDevs();
}
