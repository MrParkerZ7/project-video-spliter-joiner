using System;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Interop;

namespace VideoSplitJoiner.App.Tests;

/// <summary>The calls OLE would make on the window's drop target during one drag.</summary>
internal sealed class OleDrag
{
    private const int LeftButton = 1;

    private readonly object _target;
    private readonly MethodInfo _enter;
    private readonly MethodInfo _over;
    private readonly MethodInfo _drop;
    private readonly DataObject _data;
    private readonly int _allowed;
    private bool _entered;

    public OleDrag(FrameworkElement inWindow, DataObject data, int allowed)
    {
        var type = typeof(UIElement).Assembly.GetType("System.Windows.OleDropTarget", throwOnError: true)!;
        var handle = new WindowInteropHelper(Window.GetWindow(inWindow)).Handle;
        _target = Activator.CreateInstance(
            type, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[] { handle }, null)!;
        var contract = type.GetInterfaces().Single(i => i.Name == "IOleDropTarget");
        _enter = contract.GetMethod("OleDragEnter")!;
        _over = contract.GetMethod("OleDragOver")!;
        _drop = contract.GetMethod("OleDrop")!;
        _data = data;
        _allowed = allowed;
    }

    /// <summary>The pointer at <paramref name="at"/> of <paramref name="element"/>; returns the drop effects answered.</summary>
    public int Over(FrameworkElement element, Point at)
    {
        var args = _entered
            ? new object[] { LeftButton, Screen(element, at), _allowed }
            : new object[] { _data, LeftButton, Screen(element, at), _allowed };
        (_entered ? _over : _enter).Invoke(_target, args);
        _entered = true;
        return (int)args[^1];
    }

    public int Drop(FrameworkElement element, Point at)
    {
        var args = new object[] { _data, LeftButton, Screen(element, at), _allowed };
        _drop.Invoke(_target, args);
        return (int)args[^1];
    }

    private static long Screen(FrameworkElement element, Point at)
    {
        var point = element.PointToScreen(at);
        return ((long)(int)point.Y << 32) | (uint)(int)point.X;
    }
}
