using System;
using System.Collections.Generic;

namespace VideoSplitJoiner.App.Media;

/// <summary>
/// T-288 — the two decisions <see cref="FfmeMediaPlayer"/> takes around an open, kept WPF-free so they can be pinned
/// headlessly (the player itself is verified live, as its remarks say).
///
/// <para><b>1. Only the newest open is reported.</b> <see cref="MediaReopenGuard"/> only queues an open behind a still
/// opening one (T-080); it never cancels the element's own pending <c>MediaOpened</c>. So when row A is opening and the
/// user selects row B, A's late <c>MediaOpened</c> used to make the player ready with A's duration after B's open was
/// sent: a seek on that ready put B's intro-end on A's file, and a "set intro-end here" in that window wrote A's playhead
/// into B's row. The gate says report only when the open's guard generation is still the current one <b>and</b> the
/// source the element reports is the one that was sent (FFME posts its events on the UI thread, so a late event of A can
/// arrive after B's open was sent — the generation alone cannot tell them apart; the source can).</para>
///
/// <para><b>2. A seek waits until FFME can take one.</b> FFME raises <c>MediaReady</c> after <c>MediaOpened</c> —
/// <i>"Raised after the media is opened and ready to receive commands such as Seek"</i> — and a seek sent from inside
/// <c>MediaOpened</c> can be refused, while <c>Run</c> ignores the refusal and still raises <c>Seeked</c>, which snaps the
/// preview back to 0:00 with no error. Between a reported open and its ready the gate holds a seek (the latest wins) and
/// hands it back on ready; after ready a seek goes straight through, as it always did.</para>
///
/// <para><b>3. Two opens of the same file are told apart by the open's own token (T-289).</b> The source cannot do it: when open A1
/// is still opening, B is chosen and then A again (a third open, A3), and the guard's continuation sends A3 before A1's late
/// <c>MediaOpened</c> is delivered (measured live: with the UI thread busy, the continuation's Normal priority beats the event's
/// DataBind), A1's event carries A3's source and generation and used to be reported as A3's; the held-seek rule then released a seek
/// at A1's <c>MediaReady</c> while A3 had not even begun to open, and <c>Seeked</c> was raised for it. FFME raises <c>MediaOpening</c>
/// once per real open, from its worker thread, <i>before</i> any <c>MediaOpened</c> of that open, and the <c>MediaInfo</c> it passes
/// is the very instance the same open's <c>MediaOpened</c> passes. The player hands that instance to <see cref="OnOpening"/> and to
/// <see cref="ShouldReportOpened"/> as an opaque token: the token seen for an open that a newer <see cref="Sent"/> then replaced is
/// remembered as superseded, and a <c>MediaOpened</c> carrying it is dropped whatever its generation and source say. An open
/// that never raised <c>MediaOpening</c> (or a <c>MediaOpened</c> that names no token) has nothing superseded to match, so it is
/// judged as before, on its generation and source (a <c>MediaOpening</c> that belongs to an earlier open, one raised after an unload or
/// naming another file than the one last sent, is marked superseded at once and never credited to the newer open): dropping a real open would leave the preview unready for good, which is worse
/// than the race this guards, so no open waits for an event that might never come.</para>
///
/// <para>Thread-safe by one lock: <see cref="OnOpening"/> is raised on FFME's worker thread (measured, T-289), the rest on the UI
/// thread. Each member is a short in-memory step; none calls out while holding the lock.</para>
/// </summary>
public sealed class MediaOpenGate
{
    /// <summary>
    /// How many superseded open tokens are remembered at once, the oldest going first. A token is never consumed (FFME raises one
    /// <c>MediaOpened</c> per open, but a repeat must not be mistaken for a newer open's), so this is the bound on what a long
    /// session holds; a chain of more unanswered opens than this inside one open cannot be reached by a person.
    /// </summary>
    private const int MaxSupersededTokens = 8;

    /// <summary>How many earlier opens' addresses are remembered, to tell their <c>MediaFailed</c> from the newest open's (T-290).</summary>
    private const int MaxEarlierSources = 8;

    /// <summary>
    /// How many times in all one open is sent to FFME when it keeps refusing it (T-289). FFME runs one direct command at a time and
    /// refuses an <c>Open</c> issued while the previous open's command is still finishing (<c>Open</c> returns <c>false</c> with no
    /// event); the element's own flags already read settled then, so <see cref="MediaReopenGuard"/> lets the next open through. The
    /// sends are spaced by <see cref="RetryDelayAfter"/>, which doubles, so the last one is about three seconds after the first:
    /// a command on a large 4K file was measured at over 200 ms, and a file on a network share can take longer.
    /// </summary>
    public const int MaxOpenAttempts = 7;

    /// <summary>The pause before the open after attempt <paramref name="attempt"/> (1-based) is sent again: 60 ms, doubling, at most one second (T-289).</summary>
    public static TimeSpan RetryDelayAfter(int attempt) =>
        TimeSpan.FromMilliseconds(Math.Min(1000, 60 * (1L << Math.Clamp(attempt - 1, 0, 8))));

    private readonly MediaReopenGuard _guard;
    private readonly object _lock = new();
    private readonly List<object> _superseded = new();
    private readonly List<Uri> _earlierSources = new();
    private int _failureCount;

    private object? _openingToken;
    private bool _openingRaised;
    private long _generation;
    private Uri? _source;
    private bool _opened;
    private bool _ready;
    private TimeSpan? _held;

    /// <summary>Create a gate that asks <paramref name="guard"/> whether an open's generation is still the newest.</summary>
    public MediaOpenGate(MediaReopenGuard guard)
    {
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
    }

    /// <summary>
    /// An open is about to be sent to the element: <paramref name="generation"/> is the guard generation it was queued
    /// under and <paramref name="source"/> the address sent (the file's <see cref="Uri"/>, or the stream's own
    /// <c>StreamUri</c> on a T-132 open). Starts a fresh open: nothing reported, not ready, no held seek.
    /// </summary>
    public void Sent(long generation, Uri source)
    {
        if (source is null)
        {
            throw new ArgumentNullException(nameof(source));
        }

        lock (_lock)
        {
            RememberSource();

            // The open that was in flight is replaced: its MediaOpened, if it is still to be delivered, is not this one's.
            if (_openingToken is not null)
            {
                AddSuperseded(_openingToken);
            }

            _openingToken = null;
            _openingRaised = false;
            _generation = generation;
            _source = source;
            _opened = false;
            _ready = false;
            _held = null;
        }
    }

    /// <summary>
    /// The element raised <c>MediaOpening</c> (T-289), from FFME's worker thread: <paramref name="openingToken"/> is the <c>MediaInfo</c>
    /// instance it passed, which the same open's <c>MediaOpened</c> passes again, and <paramref name="openingSource"/> the address
    /// that instance names (<c>null</c> when it names none). It is the open last sent's, remembered so that a newer <see cref="Sent"/>
    /// can mark it superseded, whether or not the guard has since moved on to a newer request: the element opens one file at a time.
    /// It is <i>not</i> the open last sent's, and is marked superseded at once, when no open is sent (the event of an open that an
    /// <see cref="Reset"/> unloaded) or when its source is another file than the one last sent: that open began after a newer one
    /// was sent, which FFME then refused, and crediting it to the newer one would cancel that one's retry
    /// (<see cref="JudgeRefusedOpen"/>). Ignored when the element named no token.
    /// </summary>
    public void OnOpening(object? openingToken, Uri? openingSource = null)
    {
        if (openingToken is null)
        {
            return;
        }

        lock (_lock)
        {
            if (_source is null || (openingSource is not null && !SameSource(_source, openingSource)))
            {
                AddSuperseded(openingToken);
                return;
            }

            _openingToken = openingToken;
            _openingRaised = true;
        }
    }

    /// <summary>
    /// FFME refused the open sent under <paramref name="generation"/> (T-289: <c>Open</c> returned <c>false</c> and the element reported no
    /// failure). <see cref="RefusedOpenVerdict.Retry"/>: send it again, after <see cref="RetryDelayAfter"/> and once the element has
    /// settled. <see cref="RefusedOpenVerdict.Fail"/>: it is still wanted and nothing of it has begun or been reported, but the
    /// <see cref="MaxOpenAttempts"/> attempts (<paramref name="attemptsMade"/>, counting the refused one) are spent, so the player
    /// reports the failure instead of leaving the preview unready with nothing said. <see cref="RefusedOpenVerdict.Drop"/>: it is no
    /// longer wanted (a newer open or an unload replaced it), or the element has since begun it (<c>MediaOpening</c>) or reported it.
    /// </summary>
    public RefusedOpenVerdict JudgeRefusedOpen(long generation, int attemptsMade)
    {
        lock (_lock)
        {
            var wanted = _source is not null
                && _generation == generation
                && _guard.IsCurrent(generation)
                && !_openingRaised
                && !_opened;
            if (!wanted)
            {
                return RefusedOpenVerdict.Drop;
            }

            return attemptsMade < MaxOpenAttempts ? RefusedOpenVerdict.Retry : RefusedOpenVerdict.Fail;
        }
    }

    /// <summary>
    /// The element raised <c>MediaOpened</c> for <paramref name="openedSource"/>: true when the player should report it
    /// (record the duration, raise <c>DurationAvailable</c>), false when it belongs to a superseded open and must be
    /// ignored. A <c>null</c> source (the element named none) cannot be told apart from the sent one, so the open is
    /// reported on its generation alone: dropping a real open would leave the preview unready for good, which is worse
    /// than the race this guards. <paramref name="openedToken"/> is the <c>MediaInfo</c> the element passed (T-289): one an earlier
    /// <see cref="OnOpening"/> recorded for an open since replaced is dropped; <c>null</c>, or one never seen, is judged as above.
    /// </summary>
    public bool ShouldReportOpened(Uri? openedSource, object? openedToken = null)
    {
        lock (_lock)
        {
            // T-289: the MediaOpened of an open a newer Sent replaced, however current its generation and source look (the same file).
            if (openedToken is not null && IsSuperseded(openedToken))
            {
                return false;
            }

            if (!IsTheOpenSent(openedSource))
            {
                return false;
            }

            _opened = true;
            return true;
        }
    }

    /// <summary>
    /// A seek to <paramref name="t"/> was asked for. True = held (the player does not send it now; the latest held seek
    /// wins and <see cref="OnReady"/> returns it). False = send it now: no open has been reported yet (a seek then is
    /// today's behaviour), or the open is already ready.
    /// </summary>
    public bool TryHoldSeek(TimeSpan t)
    {
        lock (_lock)
        {
            if (!_opened || _ready || !_guard.IsCurrent(_generation))
            {
                return false;
            }

            _held = t;
            return true;
        }
    }

    /// <summary>
    /// The element raised <c>MediaReady</c> for <paramref name="readySource"/> (<c>null</c> when the event names none, which is what
    /// <c>FfmeMediaPlayer</c> passes: FFME's <c>MediaReady</c> carries no source, and a ready that follows its own open is told from
    /// a superseded open's by its place in the event order). Returns the held seek to send now (the
    /// open is current, its <c>MediaOpened</c> was reported and this is its ready), or <c>null</c>: nothing held, or a
    /// ready of a superseded open, which is ignored and leaves a newer open's seek held.
    /// </summary>
    public TimeSpan? OnReady(Uri? readySource)
    {
        lock (_lock)
        {
            if (!_opened || !IsTheOpenSent(readySource))
            {
                return null;
            }

            _ready = true;
            var held = _held;
            _held = null;
            return held;
        }
    }

    /// <summary>An unload or a detach: forget the open and drop any held seek (nothing is left to seek).</summary>
    public void Reset()
    {
        lock (_lock)
        {
            RememberSource();
            _generation = 0;
            _source = null;
            _opened = false;
            _ready = false;
            _held = null;

            // The open that was in flight is unloaded, but its MediaOpened may still be queued: it must not pass for the next open's
            // (Clear, then load the same file again). So its token is kept, not forgotten.
            if (_openingToken is not null)
            {
                AddSuperseded(_openingToken);
            }

            _openingToken = null;
            _openingRaised = false;
        }
    }

    /// <summary>How many <c>MediaFailed</c> events <see cref="OnFailed"/> has taken as the newest open's (T-289, T-290).</summary>
    public int FailureCount
    {
        get
        {
            lock (_lock)
            {
                return _failureCount;
            }
        }
    }

    /// <summary>
    /// The element raised <c>MediaFailed</c> with <paramref name="message"/> (T-290). False when it is an earlier open's: it names a
    /// file sent before, not the newest open's (FFME's open error quotes the path: <c>Could not open '…'</c>). Such a failure can be
    /// delivered after the next open was sent; it is then neither counted (it would stop that open's retry) nor to be shown.
    /// A failure that names no known file is counted and shown.
    /// </summary>
    public bool OnFailed(string? message)
    {
        lock (_lock)
        {
            if (IsAnEarlierOpens(message))
            {
                return false;
            }

            _failureCount++;
            return true;
        }
    }

    /// <summary>Remember <paramref name="token"/> as a superseded open's, the oldest going first at the bound; called with the lock held.</summary>
    private void AddSuperseded(object token)
    {
        if (IsSuperseded(token))
        {
            return;
        }

        if (_superseded.Count >= MaxSupersededTokens)
        {
            _superseded.RemoveAt(0);
        }

        _superseded.Add(token);
    }

    /// <summary>Whether <paramref name="token"/> is a superseded open's (by reference: a token is an instance, never a value); called with the lock held.</summary>
    private bool IsSuperseded(object token)
    {
        foreach (var known in _superseded)
        {
            if (ReferenceEquals(known, token))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Keep the address of the open about to be replaced or unloaded; called with the lock held.</summary>
    private void RememberSource()
    {
        if (_source is null)
        {
            return;
        }

        if (_earlierSources.Count >= MaxEarlierSources)
        {
            _earlierSources.RemoveAt(0);
        }

        _earlierSources.Add(_source);
    }

    /// <summary>See <see cref="OnFailed"/>; called with the lock held.</summary>
    private bool IsAnEarlierOpens(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return false;
        }

        if (_source is not null && _guard.IsCurrent(_generation) && Names(message, _source))
        {
            return false;
        }

        // The last sent counts as earlier too once a newer request or an unload has moved the guard on.
        return (_source is not null && !_guard.IsCurrent(_generation) && Names(message, _source))
            || _earlierSources.Exists(source => Names(message, source));
    }

    private static bool Names(string message, Uri source) =>
        message.Contains("'" + (source.IsFile ? source.LocalPath : source.OriginalString) + "'", StringComparison.OrdinalIgnoreCase);

    /// <summary>Called with the lock held.</summary>
    private bool IsTheOpenSent(Uri? eventSource)
    {
        if (_source is null || !_guard.IsCurrent(_generation))
        {
            return false;
        }

        return eventSource is null || SameSource(_source, eventSource);
    }

    /// <summary>
    /// The same file or stream, however the element spelled it: an equal <see cref="Uri"/>, or two <c>file:</c> addresses
    /// naming one local path (FFME reports the input as the path string it opened, which parses to the same address, but a
    /// drive-letter case or a UNC form must not make a real open look superseded).
    /// </summary>
    private static bool SameSource(Uri sent, Uri opened)
    {
        if (sent.Equals(opened))
        {
            return true;
        }

        return sent.IsFile
            && opened.IsFile
            && string.Equals(sent.LocalPath, opened.LocalPath, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>What to do about an open FFME refused (T-289): see <see cref="MediaOpenGate.JudgeRefusedOpen"/>.</summary>
public enum RefusedOpenVerdict
{
    /// <summary>Not wanted any more, or already begun or reported: do nothing.</summary>
    Drop,

    /// <summary>Send it again.</summary>
    Retry,

    /// <summary>Still wanted, but the attempts are spent: report the failure.</summary>
    Fail,
}
