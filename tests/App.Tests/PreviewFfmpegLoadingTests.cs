using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using FFmpeg.AutoGen.Native;
using FluentAssertions;
using Xunit;

namespace VideoSplitJoiner.App.Tests;

/// <summary>
/// T-329 (SPEC-013 I125) - the preview loads its ffmpeg libraries from a folder whose name the system's code page cannot write. The
/// binding the preview uses (FFmpeg.AutoGen) declares <c>LoadLibrary</c> with no character set, the ANSI one, so such a path reached
/// Windows as another path and nothing loaded. The app now installs a loader that takes the path as Unicode.
/// </summary>
public sealed class PreviewFfmpegLoadingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "vsj-t329-" + Guid.NewGuid().ToString("N"));

    [DllImport("kernel32")]
    private static extern uint GetACP();

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    private static string? FindAvutil()
    {
        for (var at = new DirectoryInfo(AppContext.BaseDirectory); at is not null; at = at.Parent)
        {
            var dir = Path.Combine(at.FullName, "ffmpeg-shared");
            if (Directory.Exists(dir) && Directory.EnumerateFiles(dir, "avutil-*.dll").FirstOrDefault() is { } found)
            {
                return found;
            }
        }

        return null;
    }

    // serves-spec: SPEC-013#I125 - the loader the app's startup leaves in place loads a library from a Thai and emoji folder name. Before
    // the fix startup left the binding's own loader, which answers 0 for this path on every code page but UTF-8.
    [Trait("serves-spec", "SPEC-013")]
    [SkippableFact]
    public void After_startup_a_library_loads_from_a_folder_the_code_page_cannot_write()
    {
        var avutil = FindAvutil();
        Skip.If(avutil is null, "ffmpeg-shared/ not present. Run packaging/fetch-ffmpeg-shared.ps1.");
        Skip.If(GetACP() == 65001, "the system code page is UTF-8, which can write any folder name");
        var folder = Directory.CreateDirectory(Path.Combine(_root, "โฟลเดอร์ 🎬")).FullName;
        var copy = Path.Combine(folder, Path.GetFileName(avutil!));
        File.Copy(avutil!, copy);
        WindowsFunctionResolver.LoadLibrary(copy).Should().Be(IntPtr.Zero, "premise: the ANSI call cannot name this folder");

        typeof(App).GetMethod("InitializeFfmpegForPreview", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);

        var loader = DynamicallyLoadedBindings.FunctionResolver ?? FunctionResolverFactory.Create();
        var load = loader.GetType().GetMethod("LoadNativeLibrary", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var handle = (IntPtr)load.Invoke(loader, new object[] { copy })!;
        try
        {
            handle.Should().NotBe(IntPtr.Zero, "the preview's libraries must load from any folder name");
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                NativeLibrary.Free(handle);
            }
        }
    }
}
