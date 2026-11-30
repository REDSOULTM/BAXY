namespace Baxy.Providers.Windows.External;

/// <summary>
/// WIN4 (VIVO31 §6.1 and k4b): the window the conversation is working with: the last one a look showed, an act named
/// (its <c>window</c>), app.open opened or window.focus brought up. A text or a key with no window goes to the window in
/// front (or, with BAXY's own there, to the person's below it); measured live, «ahora escribe hola ahí» after a look at a
/// console went with Enter into another program's terminal, and after a <c>protected_window</c> refusal the same text
/// with no window was sent to whatever held the front and its Enter came back verified. Such an act goes only when the
/// window it would reach is this one; otherwise nothing is sent and the result says which window has the front and which
/// one the conversation was working with (<see cref="WindowsExternalCapabilityProvider"/>). Told by window handles and
/// their top-level owners, never by words. Kept for as long as a window id is (five minutes since it was last noted) and
/// while the window is still there; with none, the act goes to the front as before.
/// WIN5 (A3 of RVQ22): «the same window» is that very window, its top-level owner, or another the conversation came to
/// know (one a text or a key already went to). Another window under the same top-level owner (an application's dialog,
/// or any window of a program whose windows all hang from a hidden one) counts only when it came up after an act BAXY
/// sent into the conversation's window, within <see cref="ActBrings"/> (Ctrl+S → Save as): one that was already shown
/// at that act, or that came up while the person was only looking, is not where they were working. Told by the window's
/// identity and the moment it came up, never by words.
/// </summary>
internal sealed class ConversationWindow
{
    /// <summary>How long a noted window stays the conversation's without being noted again: as long as a windowId.</summary>
    internal static readonly TimeSpan Kept = TimeSpan.FromMinutes(5);

    /// <summary>WIN5: how long after an act into the conversation's window a window of the same owner that comes up is
    /// that act's (as long as an opening is fresh for its first keys, OpeningFreshness).</summary>
    internal static readonly TimeSpan ActBrings = TimeSpan.FromMinutes(2);

    private readonly TimeProvider _time;
    private readonly Func<nint, nint> _rootOf;
    private readonly Func<nint, bool> _alive;
    private readonly Func<nint, IReadOnlyCollection<nint>> _shownUnder;
    private readonly object _gate = new();
    // The root (top-level owner) of the window noted, the window itself (a dialog's owner may be a hidden window), the
    // windows the conversation came to know since (the noted one included), when BAXY last acted into one of them and
    // the windows of that root already shown at that act.
    private nint _window;
    private nint _noted;
    private DateTimeOffset _notedAt;
    private readonly HashSet<nint> _known = [];
    private DateTimeOffset? _actedAt;
    private HashSet<nint> _shownAtAct = [];

    /// <param name="time">The clock the window is kept by.</param>
    /// <param name="rootOf">A window's top-level owner (0 when it has none): an application's own dialog counts as the
    /// window it belongs to when an act of BAXY's brought it (the review of WIN4: Save as, opened by the conversation's
    /// window, took no text).</param>
    /// <param name="alive">Whether a window is still there (and shown).</param>
    /// <param name="shownUnder">The top-level windows shown now whose top-level owner is the given one (WIN5 A3: those
    /// already there at an act are not what the act brought).</param>
    internal ConversationWindow(
        TimeProvider time, Func<nint, nint> rootOf, Func<nint, bool> alive, Func<nint, IReadOnlyCollection<nint>> shownUnder)
    {
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _rootOf = rootOf ?? throw new ArgumentNullException(nameof(rootOf));
        _alive = alive ?? throw new ArgumentNullException(nameof(alive));
        _shownUnder = shownUnder ?? throw new ArgumentNullException(nameof(shownUnder));
    }

    /// <summary>The product's, shared by the look, the acts, app.open and window.focus of this BAXY.</summary>
    internal static ConversationWindow Shared { get; } =
        new(TimeProvider.System, VisibleControlSurface.RootOwnerOf, VisibleControlSurface.IsAlive,
            VisibleControlSurface.ShownUnderOwner);

    /// <summary>The conversation is now working with <paramref name="window"/> (a window that is not there is not noted):
    /// the windows known before and the last act are forgotten.</summary>
    internal void Note(nint window)
    {
        if (window == 0 || !_alive(window))
            return;
        nint root = Root(window);
        lock (_gate)
        {
            _window = root;
            _noted = window;
            _notedAt = _time.GetUtcNow();
            _known.Clear();
            _known.Add(window);
            _actedAt = null;
            _shownAtAct = [];
        }
    }

    /// <summary>The window the conversation is working with (the one noted, never a hidden owner; when that one is gone, a
    /// window it came to know or its owner that is still there); 0 when there is none, they went away or it was last noted
    /// longer than <see cref="Kept"/> ago.</summary>
    internal nint Current()
    {
        lock (_gate)
            return CurrentLocked();
    }

    /// <summary>Whether <paramref name="window"/> is the window the conversation is working with: the one noted, its
    /// top-level owner, one it came to know since, or one under the same owner that came up after an act BAXY sent into
    /// it, within <see cref="ActBrings"/> (pure: nothing is noted).</summary>
    internal bool Is(nint window)
    {
        lock (_gate)
            return IsLocked(window);
    }

    /// <summary>A text or a key went on in <paramref name="window"/>, the conversation's (<see cref="Is"/>): it is known
    /// from now on, and the window stays the conversation's (a long dictation does not run out).</summary>
    internal void WentOn(nint window)
    {
        lock (_gate)
        {
            if (!IsLocked(window))
                return;
            _known.Add(window);
            _notedAt = _time.GetUtcNow();
        }
    }

    /// <summary>Read before an act into <paramref name="window"/>: the windows of its owner already shown (the review of
    /// WIN5: read after the act, they included the dialog the act itself brought up); empty when it is not the
    /// conversation's.</summary>
    internal IReadOnlyCollection<nint> ShownBefore(nint window)
    {
        lock (_gate)
            return IsLocked(window) ? [.. _shownUnder(_window)] : [];
    }

    /// <summary>BAXY sent an act into <paramref name="window"/>, the conversation's: a window of the same owner that comes
    /// up within <see cref="ActBrings"/> and was not among <paramref name="shownBefore"/> (read just before the act,
    /// <see cref="ShownBefore"/>) is that act's (a dialog its key or click opened).</summary>
    internal void Acted(nint window, IReadOnlyCollection<nint> shownBefore)
    {
        ArgumentNullException.ThrowIfNull(shownBefore);
        lock (_gate)
        {
            if (!IsLocked(window))
                return;
            _known.Add(window);
            _actedAt = _time.GetUtcNow();
            _notedAt = _actedAt.Value;
            _shownAtAct = [.. shownBefore];
        }
    }

    private nint CurrentLocked()
    {
        if (_window == 0)
            return 0;
        if (_time.GetUtcNow() - _notedAt <= Kept)
        {
            if (_alive(_noted))
                return _noted;
            // The window noted went away (a dialog answered): the conversation goes on in one it knew, or in its owner.
            foreach (nint known in _known)
            {
                if (_alive(known))
                    return known;
            }

            if (_alive(_window))
                return _window;
        }

        _window = 0;
        _noted = 0;
        _known.Clear();
        _actedAt = null;
        _shownAtAct = [];
        return 0;
    }

    private bool IsLocked(nint window)
    {
        if (window == 0 || CurrentLocked() == 0)
            return false;
        if (_known.Contains(window) || window == _window)
            return true;
        return Root(window) == _window && _actedAt is { } acted && _time.GetUtcNow() - acted <= ActBrings
            && !_shownAtAct.Contains(window);
    }

    private nint Root(nint window) => _rootOf(window) is var root and not 0 ? root : window;
}
