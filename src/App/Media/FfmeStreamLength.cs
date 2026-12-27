using System;
using System.Reflection;
using Unosquare.FFME;

namespace VideoSplitJoiner.App.Media;

/// <summary>
/// T-380 (SPEC-013 I127) — gives FFME the length of a file whose header states none, or a wrong one (an AVI that was never finished).
///
/// <para>FFME 7.0.361-beta.1 takes a file's length from its header: with none it holds the file unseekable and refuses every seek.
/// With the length set on its main stream and its fixed properties read again, it seeks the file as any other. It gives no public
/// way to either: a test pins the members, so another version of the library fails there, and the preview then opens as before.</para>
/// </summary>
public static class FfmeStreamLength
{
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly PropertyInfo? Core = typeof(MediaElement).GetProperty("MediaCore", Any);
    private static readonly PropertyInfo? Container = Core?.PropertyType.GetProperty("Container", Any);
    private static readonly PropertyInfo? Components = Container?.PropertyType.GetProperty("Components", Any);
    private static readonly PropertyInfo? Seekable = Components?.PropertyType.GetProperty("Seekable", Any);
    private static readonly PropertyInfo? Length = Seekable?.PropertyType.GetProperty("Duration", Any);
    private static readonly PropertyInfo? State = Core?.PropertyType.GetProperty("State", Any);
    private static readonly MethodInfo? ReadAgain = State?.PropertyType.GetMethod("UpdateFixedContainerProperties", Any, Type.EmptyTypes);

    /// <summary>True when the FFME this app was built with has the members needed.</summary>
    public static bool IsSupported => Length?.CanWrite == true && ReadAgain is not null;

    /// <summary>
    /// Give the file open on <paramref name="element"/> the length <paramref name="length"/>. False when it cannot be done: another
    /// version of FFME, or nothing open. Called on the UI thread, as every command to the element is.
    /// </summary>
    public static bool Set(MediaElement element, TimeSpan length)
    {
        ArgumentNullException.ThrowIfNull(element);

        var core = IsSupported ? Core!.GetValue(element) : null;
        var container = core is null ? null : Container!.GetValue(core);
        var components = container is null ? null : Components!.GetValue(container);
        var stream = components is null ? null : Seekable!.GetValue(components);
        if (stream is null)
        {
            return false;
        }

        Length!.SetValue(stream, length);
        ReadAgain!.Invoke(State!.GetValue(core), null);
        return true;
    }
}
