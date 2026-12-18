using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VideoSplitJoiner.App.Media;

/// <summary>
/// T-290 — sends the element's <c>Close</c> for an <c>Unload</c> and sees to its result, kept WPF-free so its decisions can be pinned
/// headlessly (the player wires it to the real <c>MediaElement.Close</c>, which is verified live). The sibling of
/// <see cref="MediaOpenSender"/>.
///
/// <para>FFME's <c>Close</c> returns <c>false</c>, with no event, in two cases (measured on the real element): nothing is open, and it
/// <i>refuses</i> the command because an <c>Open</c> over a loaded file, or another <c>Close</c>, is still running. The player used to
/// ignore the result, so a Clear pressed while the next file was replacing the shown one left that file loaded on the cleared screen.
/// A refused Close is therefore sent again, up to <see cref="MediaOpenGate.MaxOpenAttempts"/> sends: after the open in flight has ended
/// (<see cref="TrackOpen"/>: between closing the old file and opening the new one the element's flags read "open and settled"), or,
/// with no open running, after <see cref="MediaOpenGate.RetryDelayAfter"/>; then after a wait for the element to settle. A newer open
/// ends the retry: that open closes what the element holds, and a Close sent now would close the newer file.</para>
///
/// <para>A stream the element may still be reading (T-132) is handed to <see cref="Retire"/> and disposed only when the element has
/// let go of it: a Close sent after it was retired is accepted or finds nothing held, or an open sent after it succeeds.</para>
///
/// <para>Used from the UI thread only, like the element.</para>
/// </summary>
public sealed class MediaCloseSender
{
    /// <summary>What the player says when the element would not close.</summary>
    public const string ExhaustedMessage = "The preview could not be closed — please load a video again.";

    private readonly MediaReopenGuard _guard;
    private readonly Func<TimeSpan, Task> _delay;
    private readonly Func<bool> _holdsMedia;
    private readonly Action<string> _fail;
    private readonly List<IDisposable> _retired = new();

    // Completes when every Open given to the element so far has ended, however it ended.
    private Task _opening = Task.CompletedTask;

    /// <summary>
    /// Create a sender. <paramref name="delay"/> is the wait between attempts (injected so tests need no clock),
    /// <paramref name="holdsMedia"/> whether the element has a file open or is opening or closing one, and
    /// <paramref name="fail"/> how a failure is reported (<c>IMediaPlayer.Failed</c>).
    /// </summary>
    public MediaCloseSender(MediaReopenGuard guard, Func<TimeSpan, Task> delay, Func<bool> holdsMedia, Action<string> fail)
    {
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _delay = delay ?? throw new ArgumentNullException(nameof(delay));
        _holdsMedia = holdsMedia ?? throw new ArgumentNullException(nameof(holdsMedia));
        _fail = fail ?? throw new ArgumentNullException(nameof(fail));
    }

    /// <summary>
    /// Note an <c>Open</c> just given to the element: a refused Close waits for it, and if it succeeds what was retired before it
    /// is disposed. Returns a task with the open's own result, for the caller to await.
    /// </summary>
    public Task<bool> TrackOpen(Task<bool> open)
    {
        var tracked = ReleaseAfterAsync(open, _retired.ToArray());
        var ended = tracked.ContinueWith(
            static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        _opening = _opening.IsCompleted ? ended : Task.WhenAll(_opening, ended);
        return tracked;
    }

    /// <summary>Take over <paramref name="resource"/>, which the element may still be reading; <c>null</c> is ignored.</summary>
    public void Retire(IDisposable? resource)
    {
        if (resource is not null)
        {
            _retired.Add(resource);
        }
    }

    /// <summary>
    /// Send the Close for <paramref name="generation"/> now (the first <paramref name="close"/> runs before this method first
    /// yields) and see to its result. <paramref name="closed"/> runs once, when the element has let go of its media; it does not
    /// run when a newer open replaced this Close, or when the failure was reported. Never throws.
    /// </summary>
    public async Task SendAsync(long generation, Func<Task<bool>> close, Action closed)
    {
        try
        {
            var releasable = _retired.ToArray();
            for (var attempt = 1; ; attempt++)
            {
                if (await close().ConfigureAwait(true))
                {
                    break;
                }

                // False is a refusal, or FFME's answer when nothing is open: with no open running and nothing held, the latter.
                if (_opening.IsCompleted && !_holdsMedia())
                {
                    break;
                }

                if (attempt >= MediaOpenGate.MaxOpenAttempts)
                {
                    _fail(ExhaustedMessage);
                    return;
                }

                // With an open running, its end is what to wait for: the Close then follows at once, so the file it brought in
                // does not stay on the cleared screen. With none, another command is finishing: pause.
                var waited = _opening.IsCompleted ? _delay(MediaOpenGate.RetryDelayAfter(attempt)) : _opening;
                await waited.ConfigureAwait(true);

                var decision = await _guard.WaitUntilReopenableAsync(generation).ConfigureAwait(true);
                if (decision == ReopenDecision.Superseded)
                {
                    return;
                }

                if (decision == ReopenDecision.Timeout)
                {
                    _fail(ExhaustedMessage);
                    return;
                }

                if (!_holdsMedia())
                {
                    break;
                }
            }

            Release(releasable);
            closed();
        }
        catch (Exception ex)
        {
            _fail(ex.Message);
        }
    }

    private async Task<bool> ReleaseAfterAsync(Task<bool> open, IDisposable[] retiredBefore)
    {
        var opened = await open.ConfigureAwait(true);
        if (opened)
        {
            Release(retiredBefore);
        }

        return opened;
    }

    private void Release(IDisposable[] resources)
    {
        foreach (var resource in resources)
        {
            if (_retired.Remove(resource))
            {
                resource.Dispose();
            }
        }
    }
}
