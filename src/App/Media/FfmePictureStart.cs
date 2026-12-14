using System;
using System.Reflection;
using System.Threading.Tasks;
using Unosquare.FFME;

namespace VideoSplitJoiner.App.Media;

/// <summary>
/// T-305 — FFME's picture start time moved back for the length of one command, so that its own seek to the start reaches the
/// first frame of a transport or program stream.
///
/// <para>FFME 7.0.361-beta.1 seeks to the start (its Stop, and any seek to within half its frame cache of it) with the picture
/// stream's first presentation time. These demuxers search by decode time, which runs earlier, so that lands past the first
/// keyframe. FFME reads the time from its picture component and gives no public way to it: a test pins the members, so
/// another version of the library fails there, and the command then runs as it is.</para>
/// </summary>
public static class FfmePictureStart
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly PropertyInfo? Core = typeof(MediaElement).GetProperty("MediaCore", Any);
    private static readonly PropertyInfo? Container = Core?.PropertyType.GetProperty("Container", Any);
    private static readonly PropertyInfo? Components = Container?.PropertyType.GetProperty("Components", Any);
    private static readonly PropertyInfo? Seekable = Components?.PropertyType.GetProperty("Seekable", Any);
    private static readonly PropertyInfo? Start = Seekable?.PropertyType.GetProperty("StartTime", Any);
    private static readonly PropertyInfo? Length = Seekable?.PropertyType.GetProperty("Duration", Any);

    /// <summary>True when the FFME this app was built with has the members the move needs.</summary>
    public static bool IsSupported => Start?.CanWrite == true && Length?.CanWrite == true;

    /// <summary>Run <paramref name="command"/> on <paramref name="element"/> with its picture start <paramref name="by"/> earlier.</summary>
    public static async Task<bool> MovedBackAsync(MediaElement element, TimeSpan by, Func<Task<bool>> command)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(command);

        var component = IsSupported ? Picture(element) : null;
        return component is null
            ? await command().ConfigureAwait(true)
            : await AroundAsync(component, Start!, Length!, by, command).ConfigureAwait(true);
    }

    /// <summary>The move itself, on any object with the two properties, so that the putting back can be tested.</summary>
    internal static async Task<bool> AroundAsync(
        object component, PropertyInfo start, PropertyInfo length, TimeSpan by, Func<Task<bool>> command)
    {
        var startWas = (TimeSpan)start.GetValue(component)!;
        var lengthWas = (TimeSpan)length.GetValue(component)!;
        start.SetValue(component, startWas - by);
        try
        {
            return await command().ConfigureAwait(true);
        }
        finally
        {
            // The length too: FFME lengthens it from a frame past the end it counts from the start.
            start.SetValue(component, startWas);
            length.SetValue(component, lengthWas);
        }
    }

    private static object? Picture(MediaElement element)
    {
        var core = Core!.GetValue(element);
        var container = core is null ? null : Container!.GetValue(core);
        var components = container is null ? null : Components!.GetValue(container);
        return components is null ? null : Seekable!.GetValue(components);
    }
}
