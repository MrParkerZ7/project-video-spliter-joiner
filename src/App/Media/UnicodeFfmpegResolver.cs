using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using FFmpeg.AutoGen.Native;

namespace VideoSplitJoiner.App.Media;

/// <summary>
/// Loads the preview's ffmpeg libraries by a Unicode path (T-329, SPEC-013 I125). The binding FFME uses (FFmpeg.AutoGen) declares
/// <c>LoadLibrary</c> with no character set, which in .NET is the ANSI one, so a folder name with a character outside the system's code page
/// reached Windows as another path and nothing loaded. Everything else is the binding's own resolver: only the load is replaced.
/// </summary>
internal sealed class UnicodeFfmpegResolver : WindowsFunctionResolver
{
    /// <summary>Make the binding load through this resolver. Call before the first ffmpeg function is used.</summary>
    public static void Use() => DynamicallyLoadedBindings.FunctionResolver = new UnicodeFfmpegResolver();

    protected override IntPtr LoadNativeLibrary(string libraryName) =>
        NativeLibrary.TryLoad(libraryName, out var handle) ? handle : IntPtr.Zero;
}
