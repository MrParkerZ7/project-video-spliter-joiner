using System;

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
/// <para><b>Known limit (T-288 review, not reproduced live).</b> Two opens of the <i>same</i> file cannot be told apart by their
/// source: when open A1 is still opening, B is chosen and then A again (a third open, A3), and the guard's continuation sends A3
/// before A1's late <c>MediaOpened</c> is delivered, A1's event carries A3's source and generation and is reported as A3's; the
/// held-seek rule then releases a seek at A1's <c>MediaReady</c> while A3 is still opening. It needs a quick A, B, A switch inside
/// one open, which FFME's <c>MediaOpening</c> (raised once per real open) could close; that was left out because an open path that
/// never raised it would leave the preview unready for good.</para>
///
/// <para>Not thread-safe: every member is called on the UI thread, as the element's events are.</para>
/// </summary>
public sealed class MediaOpenGate
{
    private readonly MediaReopenGuard _guard;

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
        _generation = generation;
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _opened = false;
        _ready = false;
        _held = null;
    }

    /// <summary>
    /// The element raised <c>MediaOpened</c> for <paramref name="openedSource"/>: true when the player should report it
    /// (record the duration, raise <c>DurationAvailable</c>), false when it belongs to a superseded open and must be
    /// ignored. A <c>null</c> source (the element named none) cannot be told apart from the sent one, so the open is
    /// reported on its generation alone: dropping a real open would leave the preview unready for good, which is worse
    /// than the race this guards.
    /// </summary>
    public bool ShouldReportOpened(Uri? openedSource)
    {
        if (!IsTheOpenSent(openedSource))
        {
            return false;
        }

        _opened = true;
        return true;
    }

    /// <summary>
    /// A seek to <paramref name="t"/> was asked for. True = held (the player does not send it now; the latest held seek
    /// wins and <see cref="OnReady"/> returns it). False = send it now: no open has been reported yet (a seek then is
    /// today's behaviour), or the open is already ready.
    /// </summary>
    public bool TryHoldSeek(TimeSpan t)
    {
        if (!_opened || _ready || !_guard.IsCurrent(_generation))
        {
            return false;
        }

        _held = t;
        return true;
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
        if (!_opened || !IsTheOpenSent(readySource))
        {
            return null;
        }

        _ready = true;
        var held = _held;
        _held = null;
        return held;
    }

    /// <summary>An unload or a detach: forget the open and drop any held seek (nothing is left to seek).</summary>
    public void Reset()
    {
        _generation = 0;
        _source = null;
        _opened = false;
        _ready = false;
        _held = null;
    }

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
