using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace Baxy.App;

/// <summary>
/// APPC2 (fila 12 en vivo, Paint de la Tienda): the dialog an application answered BAXY's close with may be drawn inside
/// its own window, with no window of its own (a UI Automation Window with no handle and WindowPattern.IsModal); the close's
/// receipt then names the window that asked as the dialog's handle. At the start of each turn the App checks a kept dialog
/// still waits (WaitingDialog): a dialog that is a window by its own windows (the window provider's WaitingDialogButtons),
/// and only where that handle is the top-level window of the process that asked (a dialog that is a window always has an
/// owner) by a modal drawn dialog with buttons it shows. By form only: no name decides.
/// APPC3 (RVA1 A2-3, C2): the same rule as the window provider's (WindowsVisibleControlAdapter.StillAskingAsync): it waits
/// while any modal drawn dialog with buttons shows there, and its buttons are those read now; it is gone only when read with
/// none; not read (UI Automation failed, timed out, or is still busy with the last read) is never gone, and the dialog is
/// kept as it was. The read runs off the caller's thread and is waited for at most <see cref="ReadBudget"/>. SEG8 (RVS5
/// A-1): the dialog found is read straight at the next turn; once it went from the window, a walk cut short
/// (<see cref="WalkBudget"/>) that reaches none says it is gone.
/// </summary>
internal static class DrawnDialog
{
    /// <summary>How long a turn waits for the read before it takes it as not read.</summary>
    internal static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(1);

    /// <summary>APPC4 (RVA1 N3): how many levels under the window are looked at, the window provider's own
    /// (DesktopUiaWorker.ps1, InnerDialogDepth: Paint's dialog is at the third, one more of margin).</summary>
    internal const int Depth = 4;

    private static readonly DialogRead NotRead = new(null, []);
    private static Task<DialogRead?>? _inFlight;
    private static readonly object Gate = new();

    /// <summary>What the kept dialog shows now: as a window first (its buttons), else as a dialog drawn in that window (its
    /// title and buttons, read now); null when it is gone (the App forgets it then); no buttons when it could not be read
    /// (the App keeps it as it was).</summary>
    internal static DialogRead? WaitingRead(int processId, long handle) =>
        Baxy.Providers.Windows.Windows.WindowsWindowControlProvider.WaitingDialogButtons(processId, handle) is { } buttons
            ? new DialogRead(null, buttons)
            : Drawn(processId, handle);

    /// <summary>The title and buttons of the first modal dialog drawn inside <paramref name="handle"/>, a shown top-level
    /// window (no owner) of <paramref name="processId"/>; null when it is no such window or shows no such dialog; no buttons
    /// when it could not be read within <see cref="ReadBudget"/>.</summary>
    internal static DialogRead? Drawn(int processId, long handle)
    {
        nint window = (nint)handle;
        if (window == 0 || processId <= 0 || !IsWindow(window) || !IsWindowVisible(window) || GetWindow(window, 4) != 0)
            return null;
        _ = GetWindowThreadProcessId(window, out uint owner);
        if (owner != unchecked((uint)processId))
            return null;
        return Bounded(() => Read(window), ReadBudget);
    }

    /// <summary>
    /// <paramref name="read"/> run on the thread pool and waited for at most <paramref name="budget"/>: its answer; not read
    /// (no buttons) when it throws, outlasts the budget, or an earlier read is still running (UI Automation against a hung
    /// window is never stacked up, one per turn).
    /// </summary>
    internal static DialogRead? Bounded(Func<DialogRead?> read, TimeSpan budget)
    {
        Task<DialogRead?> task;
        lock (Gate)
        {
            if (_inFlight is { IsCompleted: false })
                return NotRead;
            task = _inFlight = Task.Run(read);
        }

        try
        {
            return task.Wait(budget) ? task.Result : NotRead;
        }
        catch (AggregateException)
        {
            return NotRead;
        }
    }

    /// <summary>SEG8 (RVS5 A-1): how long a read walks the window when the dialog it found there before went, or none was
    /// found yet: the whole walk of a big window outlasted <see cref="ReadBudget"/> at every turn (measured on a window of
    /// its own with 6000 controls), and the dialog was told as waiting, answered or not.</summary>
    internal static readonly TimeSpan WalkBudget = TimeSpan.FromMilliseconds(300);

    // SEG8 (RVS5 A-1): the dialog found drawn in each window, read straight at the next turn (a few calls, whatever the
    // window), as the worker reads the one it knows.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<nint, AutomationElement> Seen = new();

    // Read on a thread-pool thread: whatever UI Automation throws (a timeout against a hung window, a COM failure, an
    // element gone meanwhile) is a read that did not happen. SEG8 (RVS5 A-1): the dialog found there before is read first;
    // gone from the window, the window is walked for at most WalkBudget, and a walk cut short with none found then says it
    // is gone (nothing it reaches stands for it); with none known, such a walk is not read.
    private static DialogRead? Read(nint window)
    {
        try
        {
            bool gone = false;
            if (Seen.TryGetValue(window, out AutomationElement? seen))
            {
                if (Under(seen, window) && Of(seen) is { } again)
                    return again;
                _ = Seen.TryRemove(window, out _);
                gone = true;
            }

            List<AutomationElement> drawn = InnerWindows(AutomationElement.FromHandle(window), Depth, WalkBudget, out bool cut);
            foreach (AutomationElement dialog in drawn)
            {
                if (Of(dialog) is { } read)
                {
                    if (Seen.Count >= 32)
                        Seen.Clear();
                    Seen[window] = dialog;
                    return read;
                }
            }

            return cut && !gone ? NotRead : null;
        }
        catch (Exception exception) when (exception is ElementNotAvailableException or InvalidOperationException
                                              or COMException or ArgumentException or TimeoutException)
        {
            return NotRead;
        }
    }

    private static DialogRead? Of(AutomationElement dialog) =>
        First([(() => Modal(dialog), () => Buttons(dialog), () => dialog.Current.Name)]);

    // Whether a dialog found before is still under the window (a dialog taken away has no parent there any more, or none).
    private static bool Under(AutomationElement dialog, nint window)
    {
        try
        {
            AutomationElement? node = dialog;
            for (int up = 0; up < 16 && node is not null; up++)
            {
                node = TreeWalker.ControlViewWalker.GetParent(node);
                if (node is not null && node.Current.NativeWindowHandle == (int)window)
                    return true;
            }
        }
        catch (ElementNotAvailableException)
        {
        }

        return false;
    }

    // APPC4 (RVA1 N3): the Window elements with no handle down to <paramref name="depth"/> levels under the window, level by
    // level through each one's children, as the worker's Get-InnerWindows walks them. SEG8 (RVS5 A-1, A-4): child by child,
    // with their kind and handle cached, looking at <paramref name="budget"/> at each step (as the worker does since SEG5;
    // the App went on asking each node for all its children at once): <paramref name="cut"/> when it ran out.
    private static List<AutomationElement> InnerWindows(AutomationElement root, int depth, TimeSpan budget, out bool cut)
    {
        var found = new List<AutomationElement>();
        var cache = new CacheRequest();
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.NativeWindowHandleProperty);
        TreeWalker walker = TreeWalker.ControlViewWalker;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        cut = false;
        List<AutomationElement> level = [root];
        for (int d = 1; d <= depth && level.Count > 0; d++)
        {
            var next = new List<AutomationElement>();
            foreach (AutomationElement node in level)
            {
                for (AutomationElement? child = walker.GetFirstChild(node, cache); child is not null;
                     child = walker.GetNextSibling(child, cache))
                {
                    if (clock.Elapsed >= budget)
                    {
                        cut = true;
                        return found;
                    }

                    next.Add(child);
                    if (child.Cached.ControlType == ControlType.Window && child.Cached.NativeWindowHandle == 0)
                        found.Add(child);
                }
            }

            level = next;
        }

        return found;
    }

    /// <summary>Of the dialogs drawn in a window, in order, the title and buttons of the first modal one with any (each
    /// one's buttons and title read only once it is known modal); null with none.</summary>
    internal static DialogRead? First(
        IEnumerable<(Func<bool> Modal, Func<IReadOnlyList<string>> Buttons, Func<string?> Title)> dialogs)
    {
        foreach ((Func<bool> modal, Func<IReadOnlyList<string>> buttons, Func<string?> title) in dialogs)
        {
            if (modal() && buttons() is { Count: > 0 } read)
                return new DialogRead(title()?.Trim() is { Length: > 0 } named ? named : null, read);
        }

        return null;
    }
    private static bool Modal(AutomationElement dialog) =>
        dialog.TryGetCurrentPattern(WindowPattern.Pattern, out object pattern) && ((WindowPattern)pattern).Current.IsModal;

    // Its enabled buttons that can be pressed (InvokePattern), in their order, named.
    private static List<string> Buttons(AutomationElement dialog)
    {
        var buttons = new List<string>();
        foreach (AutomationElement button in dialog.FindAll(TreeScope.Descendants,
                     new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)))
        {
            if (button.Current.IsEnabled && button.TryGetCurrentPattern(InvokePattern.Pattern, out _)
                && button.Current.Name?.Trim() is { Length: > 0 } name)
            {
                buttons.Add(name);
            }
        }

        return buttons;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
}
