using System.Collections.Concurrent;

namespace Baxy.Providers.Windows.External;

/// <summary>
/// GUA7 (RVT1 G2, G6): the dialogs an application answered BAXY's own close with (the window provider saw each appear
/// right after the close: AskedOnClose), while each still shows as that process's window. A typed fact, never read from
/// words: in normal mode any button pressed in one of them waits for the person's yes in the kernel
/// (WindowsVisibleControlAdapter, invariant 4; without confirmations nothing waits), its Cancel too (GUAR4: as in GUA8;
/// GUAR1-GUAR3 let it go and the 4B pressed it unasked), and a click that answers one reads
/// what became of it (VisibleControlSurface.DialogFate). Any other dialog is as before. SEG3 (VIVS1): also a dialog that
/// waits for a decision and came over a window right after BAXY's click in it (its own «Cerrar» and its «¿Guardar?»;
/// WindowsVisibleControlAdapter.WithProvokedDialogAsync), which decides the work as a close's does.
/// </summary>
internal static class AskedOnCloseDialogs
{
    private static readonly ConcurrentDictionary<nint, (int ProcessId, nint Owner)> Asked = new();

    // APPC2: of those, the windows whose dialog the application drew inside them (no window of its own), with the dialog's
    // UI Automation runtime id: the window stands for the dialog while it is kept.
    private static readonly ConcurrentDictionary<nint, string> Inside = new();

    // FIX167B (RVQ1 R1): of those, the ones kept for a dialog read only after the close, never told as the close's question.
    private static readonly ConcurrentDictionary<nint, byte> Unproven = new();

    // SEG6 (RVS4 N-10): Asked and Inside change together; a Forget crossing an AddInside left the window in Asked without
    // its drawn dialog, kept as if it were the dialog itself.
    private static readonly Lock Gate = new();

    /// <summary>The dialog <paramref name="dialog"/> of process <paramref name="processId"/> answered BAXY's close.</summary>
    internal static void Add(nint dialog, int processId)
    {
        if (dialog != 0 && processId > 0)
        {
            (int, nint) asked = (processId, OwnerOf(dialog));
            lock (Gate)
            {
                Asked[dialog] = asked;
                Inside.TryRemove(dialog, out _);
                Unproven.TryRemove(dialog, out _);
            }
        }
    }

    /// <summary>
    /// APPC2: the dialog <paramref name="dialogId"/> that window <paramref name="window"/> of process
    /// <paramref name="processId"/> drew inside itself, with no window of its own, answered BAXY's close. The window is
    /// kept for it: while kept, a click into it waits for the yes as a click into a dialog that is a window does.
    /// </summary>
    internal static void AddInside(nint window, int processId, string dialogId) =>
        KeepInside(window, processId, dialogId, proven: true);

    /// <summary>
    /// SEG16 (RVS8 A-1): as <see cref="AddInside"/>, for a dialog read drawn inside the window at a reread or after an
    /// act (one the application built anew, by another id; the next tab's): a read proves nothing of a close, so a window
    /// kept for a dialog nobody knows the close provoked (<see cref="AddInsideUnproven"/>) stays so. Before, the read
    /// cleared the mark, and the next close showing that dialog told it as the close's question (close_prompted).
    /// </summary>
    internal static void AddInsideRead(nint window, int processId, string dialogId) =>
        KeepInside(window, processId, dialogId, proven: null);

    // Proven (true), the mark Unproven is cleared; unproven (false), set; only read (null), left as it was. SEG16 (RVS8
    // A-5): set under the lock too, with the dialog: set after it, an AddInside crossing in between was left marked.
    private static void KeepInside(nint window, int processId, string dialogId, bool? proven)
    {
        if (window == 0 || processId <= 0 || string.IsNullOrWhiteSpace(dialogId))
            return;
        (int, nint) asked = (processId, OwnerOf(window));
        lock (Gate)
        {
            Asked[window] = asked;
            Inside[window] = dialogId;
            if (proven == true)
                Unproven.TryRemove(window, out _);
            else if (proven == false)
                Unproven[window] = 0;
        }
    }

    /// <summary>
    /// FIX167B (RVQ1 R1): as <see cref="AddInside"/>, for a dialog drawn inside the window that was read only after BAXY's
    /// close (what was there before could not be read): nobody knows whether the close provoked it, so it is never told as
    /// the close's question, but it may be the application's own question to save: the window is kept all the same, and a
    /// click or a key into it waits for the person's yes.
    /// </summary>
    internal static void AddInsideUnproven(nint window, int processId, string dialogId) =>
        KeepInside(window, processId, dialogId, proven: false);

    /// <summary>FIX167B: whether the dialog kept inside <paramref name="window"/> is one nobody knows the close provoked.</summary>
    internal static bool InsideIsUnproven(nint window) => Unproven.ContainsKey(window);

    /// <summary>APPC2: the runtime id of the dialog drawn inside <paramref name="window"/> it is kept for, or null when it
    /// is kept for no such dialog.</summary>
    internal static string? InsideDialog(nint window) => Inside.TryGetValue(window, out string? id) ? id : null;

    /// <summary>
    /// Whether <paramref name="window"/> is one of them now: shown, still a window of the process that asked and owned by
    /// the same window (a handle Windows gave to another window since is not). One gone is forgotten. SEG6 (RVS4 B-2):
    /// one only hidden is not (Windows hides a dialog with its owner when the owner is minimized and shows the same handle
    /// again when it is restored); while hidden it does not count.
    /// </summary>
    internal static bool Holds(nint window) =>
        Holds(window, VisibleControlSurface.Shows, BrowserWitness.ProcessOf, OwnerOf, VisibleControlSurface.Exists);

    internal static bool Holds(nint window, Func<nint, bool> shows, Func<nint, int> processOf, Func<nint, nint>? ownerOf = null,
        Func<nint, bool>? exists = null)
    {
        if (window == 0 || !Asked.TryGetValue(window, out (int ProcessId, nint Owner) asked))
            return false;
        if ((exists ?? shows)(window) && processOf(window) == asked.ProcessId
            && (ownerOf is null || ownerOf(window) == asked.Owner))
            return shows(window);
        Forget(window);
        return false;
    }

    /// <summary>One that is no longer (its window destroyed).</summary>
    internal static void Forget(nint dialog)
    {
        lock (Gate)
        {
            Asked.TryRemove(dialog, out _);
            Inside.TryRemove(dialog, out _);
            Unproven.TryRemove(dialog, out _);
        }
    }

    private static nint OwnerOf(nint dialog) => VisibleControlSurface.DialogOf(dialog)?.Owner ?? 0;

    /// <summary>
    /// Whether any is kept now: a click's cheap preflight test. SEG4 (RVS3 A-8): each kept one is checked as
    /// <see cref="Holds(nint)"/> does (a few Win32 reads each, no UI Automation) and one gone is forgotten; before, one was
    /// forgotten only when its own handle was asked about again, and once its dialog went nobody asked (its owner's modal
    /// surface is the owner again), so this stayed true for as long as the Core lived. SEG6 (RVS4 B-2, N-6): one only
    /// hidden is kept for when it shows again; a window kept for a dialog drawn inside it counts while the window shows,
    /// whether or not the dialog is still drawn (only a read of it says: StillAskingAsync, when an input lands there).
    /// </summary>
    internal static bool Any
    {
        get
        {
            bool any = false;
            foreach (nint window in Asked.Keys)
                any |= Holds(window);
            return any;
        }
    }
}
