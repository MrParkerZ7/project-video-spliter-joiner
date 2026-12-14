using System;
using System.Threading.Tasks;

namespace VideoSplitJoiner.App.Media;

/// <summary>
/// T-299/T-300 — the order the preview's transport commands reach FFME, kept WPF-free so it can be tested headlessly.
///
/// <para>FFME 7.0.361-beta.1 runs commands on its own thread and does not queue one behind another. While a play, a pause
/// or a stop is pending it refuses a seek, a frame step and another of those three: the call returns <c>false</c> and nothing
/// happens. One of the three that arrives while a seek is still queued runs first and throws the seek away (read in its
/// <c>CommandManager</c>). So each command waits for those asked before it that it must not overtake: a seek or a step for
/// a pause or a stop, and a play, a pause or a stop for both kinds. With nothing pending a command is sent at once, on the
/// caller's call.</para>
///
/// <para>Not thread-safe: the player calls it from the UI thread, where the awaits resume too.</para>
/// </summary>
public sealed class TransportOrder
{
    private Task _halt = Task.CompletedTask;
    private Task _seek = Task.CompletedTask;

    /// <summary>True while a command asked for has not run: what the element says about itself is then out of date.</summary>
    public bool IsPending => !_halt.IsCompleted || !_seek.IsCompleted;

    /// <summary>Send a pause or a stop.</summary>
    public Task<bool> Halt(Func<Task<bool>> send)
    {
        // Each waits only for tasks made before it, so no two can wait on each other.
        var halt = After(Task.WhenAll(_halt, _seek), send);
        _halt = halt;
        return halt;
    }

    /// <summary>Send a seek or a frame step.</summary>
    public Task<bool> Seek(Func<Task<bool>> send)
    {
        var seek = After(_halt, send);
        _seek = seek;
        return seek;
    }

    /// <summary>Send a play. Nothing waits for it, so it cannot hold a later command back.</summary>
    public async Task<bool> Play(Func<Task<bool>> send)
    {
        // Looped: a seek asked for while this play waited must run first too.
        while (IsPending)
        {
            await Task.WhenAny(Task.WhenAll(_halt, _seek)).ConfigureAwait(true);
        }

        return await send().ConfigureAwait(true);
    }

    /// <summary>Drop what is pending: it belonged to a file that has been replaced or unloaded.</summary>
    public void Forget()
    {
        _halt = Task.CompletedTask;
        _seek = Task.CompletedTask;
    }

    private static async Task<bool> After(Task before, Func<Task<bool>> send)
    {
        // WhenAny never throws: a command that failed is reported by its own caller and holds nothing back.
        await Task.WhenAny(before).ConfigureAwait(true);
        return await send().ConfigureAwait(true);
    }
}
