using System.Runtime.InteropServices;
using Baxy.Providers.Windows.Infrastructure;

namespace Baxy.Providers.Windows.External;

internal static partial class VisibleControlSurface
{
    /// <summary>The code of an act refused, with nothing sent, because its window's thread does not pump messages.</summary>
    internal const string WindowNotResponding = "window_not_responding";

    /// <summary>The reason a look at such a window gives the model («uiaFailed»), in the language of the request (ING6).</summary>
    internal static string NotRespondingReason => ModelLanguage.Say("la ventana no responde", "the window is not responding");

    private const uint NullMessage = 0;
    private const uint Normal = 0;
    private const uint AbortIfHung = 2;
    private const uint ProbeTimeoutMs = 500;
    private const int GiveUpMs = 6_000;
    private const int ErrorTimeout = 1460;
    private const string GhostClass = "Ghost";

    /// <summary>
    /// uso-108 A9 (measured live on a window of a test whose thread stopped pumping): FromHandle on the managed client and
    /// BringWindowToTop, SetWindowPos, MoveWindow and ShowWindow block inside the call for as long as the window does (past
    /// 40 s; agent-desktop <c>automation.rs:215-252</c>, FINDINGS A14-11), and a key sent to it waits in its queue and arrives
    /// when it comes back. So before a window is touched: gone is not hung (<c>IsWindow</c> first, <c>automation.rs:261-264</c>);
    /// then WM_NULL with SMTO_ABORTIFHUNG (<c>window_enum.rs:216-237</c>), about 0 ms on a window that pumps. A busy window is
    /// not a frozen one, and a document opening or a sheet recalculating is busy for seconds: review of uso-108, two probes of
    /// 500 ms refused one busy for 1 s. So the probe keeps asking until the window answers (the act then goes on, late) or until
    /// Windows itself marks it hung (IsHungAppWindow, about 5 s without pumping, measured 5.0 s; agent-desktop
    /// <c>process_state_tests.rs:274</c>), bounded at 6 s; the wait is paid once: a window already marked is refused at once.
    /// After 5 s Windows may show a window of
    /// class Ghost in its place, of the desktop manager, with its title (measured: the front and the search by name find
    /// that one; it answers, and takes nothing): it stands for a window that does not respond. A window that may not be
    /// messaged (UIPI, ERROR_ACCESS_DENIED) says nothing about its thread. A window that answers here may still stop right
    /// after: the writes on a target window are the async forms too, and the worker's budget stays
    /// (<c>fixture_hung_after_probe.rs</c>).
    /// </summary>
    internal static bool NotResponding(nint window) => NotResponding(window, CancellationToken.None);

    /// <summary>The check above; the wait for a busy window ends with the request, within one probe.</summary>
    internal static bool NotResponding(nint window, CancellationToken cancellationToken) =>
        NotResponding(window, askMarked: false, cancellationToken);

    /// <summary>
    /// The clipboard's owner, whose mark is asked before it is believed. Windows marks a window whose thread has not called
    /// PeekMessage for 5 s (Microsoft Learn, «IsHungAppWindow function»), and an owner that serves sent messages from another
    /// wait answers them marked (live, 1.5.9: a clipboard owner marked hung answered WM_NULL in 1.45 s and took a write;
    /// refused at once, the copy failed; measured again, it served sent messages about every 5 s, a 5 s wait answered at
    /// 4,997 ms three times). So it is asked without SMTO_ABORTIFHUNG, which may give up at once on a thread that appears
    /// hung, and with SMTO_NORMAL (Microsoft Learn, «SendMessageTimeoutW function»), in slices of one probe until the 6 s run
    /// out. Only here: a window act checks its window at several steps, and a mark asked at each could add up to the
    /// worker's budget (blind review, 01-12); window acts keep refusing a marked window at once.
    /// </summary>
    internal static bool OwnerNotResponding(nint window, CancellationToken cancellationToken) =>
        NotResponding(window, askMarked: true, cancellationToken);

    private static bool NotResponding(nint window, bool askMarked, CancellationToken cancellationToken)
    {
        if (window == 0 || !IsWindow(window))
            return false;
        if (IsGhost(window))
            return true;
        return NotPumping(window, IsHungAppWindow, Ask, askMarked, cancellationToken);
    }

    /// <summary>What a WM_NULL sent with a time-out told: answered, no answer within it, or not asked (UIPI).</summary>
    internal enum Reply
    {
        Answered,
        NoAnswer,
        NotAsked,
    }

    /// <summary>A WM_NULL sent to the window, with SMTO_ABORTIFHUNG or without, waited for at most <paramref name="timeoutMs"/>.</summary>
    internal delegate Reply Probe(nint window, bool abortIfHung, uint timeoutMs);

    /// <summary>The wait of <see cref="NotResponding(nint, CancellationToken)"/> on a window that is there and no Ghost.</summary>
    internal static bool NotPumping(nint window, Func<nint, bool> markedHung, Probe ask, bool askMarked,
        CancellationToken cancellationToken)
    {
        long began = Environment.TickCount64;
        while (!markedHung(window))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ask(window, true, ProbeTimeoutMs) != Reply.NoAnswer)
                return false;
            if (Environment.TickCount64 - began >= GiveUpMs)
                return true;
            Thread.Sleep(10);
        }

        if (!askMarked)
            return true;

        // Marked, for the clipboard's owner: asked without SMTO_ABORTIFHUNG, in slices that end with the request.
        long until = began + GiveUpMs;
        for (long left = until - Environment.TickCount64; left > 0; left = until - Environment.TickCount64)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Reply reply = ask(window, false, (uint)Math.Min(left, ProbeTimeoutMs));
            if (reply != Reply.NoAnswer)
                return reply != Reply.Answered;
        }

        return true;
    }

    internal static bool IsGhost(nint window) => string.Equals(ClassName(window), GhostClass, StringComparison.Ordinal);

    private static Reply Ask(nint window, bool abortIfHung, uint timeoutMs)
    {
        if (SendMessageTimeoutW(window, NullMessage, 0, 0, abortIfHung ? AbortIfHung : Normal, timeoutMs, out _) != 0)
            return Reply.Answered;
        int error = Marshal.GetLastPInvokeError();
        return error is 0 or ErrorTimeout ? Reply.NoAnswer : Reply.NotAsked;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsHungAppWindow(nint window);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nint SendMessageTimeoutW(
        nint window, uint message, nint wParam, nint lParam, uint flags, uint timeoutMs, out nint result);
}
