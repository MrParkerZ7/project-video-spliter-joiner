using System;
using System.Threading.Tasks;

namespace VideoSplitJoiner.App.Media;

/// <summary>
/// T-289 — sends one open to the element and sees to its result, kept WPF-free so its decisions can be pinned headlessly (the player
/// wires it to the real <c>MediaElement.Open</c>, which is verified live).
///
/// <para>FFME runs one direct command (Open, Close, Change) at a time and <i>refuses</i> an <c>Open</c> issued while the previous
/// open's command is still finishing: the task returns <c>false</c>, no event follows and nothing is raised. The element's flags
/// (<c>IsOpening</c> and the rest) already read settled in that window, so <see cref="MediaReopenGuard"/> lets the next open through.
/// The player used to ignore the result, so the open was lost; in the A, B, A case only the previous open's late <c>MediaOpened</c>
/// (the same file) ever made the preview ready, which <see cref="MediaOpenGate"/> now drops. A refused open is therefore sent again,
/// up to <see cref="MediaOpenGate.MaxOpenAttempts"/> sends, each after <see cref="MediaOpenGate.RetryDelayAfter"/> and a fresh wait
/// for the element to settle. A <c>false</c> that comes with a reported failure (an unreadable file: <c>MediaFailed</c>) is that
/// failure, not a refusal, and is never sent again. When the attempts are spent the failure is reported, never left silent. Every send is
/// noted on the guard (T-328), so the next open waits for this one's command to end.</para>
///
/// <para>Whether a refused open is still wanted is the gate's call (<see cref="MediaOpenGate.JudgeRefusedOpen"/>): the same
/// generation, nothing of it begun (<c>MediaOpening</c>) or reported.</para>
/// </summary>
public sealed class MediaOpenSender
{
    /// <summary>What the player says when every attempt was refused.</summary>
    public const string ExhaustedMessage = "The video could not be opened — please try loading again.";

    /// <summary>What the player says when the element never settled to take the open (T-080).</summary>
    public const string StillClosingMessage = "The previous video is still closing — please try loading again.";

    private readonly MediaOpenGate _gate;
    private readonly MediaReopenGuard _guard;
    private readonly Func<TimeSpan, Task> _delay;
    private readonly Func<int> _failureCount;
    private readonly Action<string> _fail;

    /// <summary>
    /// Create a sender. <paramref name="delay"/> is the wait between attempts (injected so tests need no clock),
    /// <paramref name="failureCount"/> how many <c>MediaFailed</c> events the element has raised so far, and
    /// <paramref name="fail"/> how a failure is reported (<c>IMediaPlayer.Failed</c>).
    /// </summary>
    public MediaOpenSender(
        MediaOpenGate gate,
        MediaReopenGuard guard,
        Func<TimeSpan, Task> delay,
        Func<int> failureCount,
        Action<string> fail)
    {
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _delay = delay ?? throw new ArgumentNullException(nameof(delay));
        _failureCount = failureCount ?? throw new ArgumentNullException(nameof(failureCount));
        _fail = fail ?? throw new ArgumentNullException(nameof(fail));
    }

    /// <summary>
    /// Send the open for <paramref name="generation"/> now (the first <paramref name="open"/> runs before this method first
    /// yields, so the caller's <c>Sent</c> and the element's <c>Open</c> stay one step) and see to its result; completes when the
    /// open is begun, dropped or failed. Never throws. <paramref name="elementPresent"/> says whether there is still an element to
    /// open on (a detach in between ends the retry).
    /// </summary>
    public async Task SendAsync(long generation, Func<Task<bool>> open, Func<bool> elementPresent)
    {
        try
        {
            var failuresAtFirstSend = _failureCount();
            for (var attempt = 1; ; attempt++)
            {
                var command = open();
                _guard.NoteOpenSent(command);
                if (await command.ConfigureAwait(true))
                {
                    return;
                }

                // Refused, or failed: a failure's MediaFailed is posted, so give it the pause before judging which.
                await _delay(MediaOpenGate.RetryDelayAfter(attempt)).ConfigureAwait(true);
                if (_failureCount() != failuresAtFirstSend)
                {
                    return;
                }

                switch (_gate.JudgeRefusedOpen(generation, attempt))
                {
                    case RefusedOpenVerdict.Drop:
                        return;
                    case RefusedOpenVerdict.Fail:
                        _fail(ExhaustedMessage);
                        return;
                }

                var decision = await _guard.WaitUntilReopenableAsync(generation).ConfigureAwait(true);
                if (decision == ReopenDecision.Timeout)
                {
                    _fail(StillClosingMessage);
                    return;
                }

                if (decision != ReopenDecision.Open
                    || !elementPresent()
                    || _gate.JudgeRefusedOpen(generation, attempt) != RefusedOpenVerdict.Retry)
                {
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _fail(ex.Message);
        }
    }
}
