namespace Baxy.Providers.Windows.Windows;

public static class WindowControlErrorCodes
{
    public const string InvalidSelector = "invalid_selector";
    public const string WindowNotFound = "window_not_found";
    // APPC4 (RVA1 N1): the close was taken and the window stayed, showing a modal dialog it draws inside itself that was not
    // the answer to that close (it already showed it before, or that could not be read): nothing more was sent.
    public const string WindowDialogOpen = "window_dialog_open";
    // REM5 (VIVO15): window.active with no window of the person's in front (the screen off, only BAXY's own in front):
    // «window_not_found» read as «no hay ninguna ventana abierta» with BAXY's and others open. The result says how many
    // are open (WindowResolveResult.OpenWindows).
    public const string NoWindowInFront = "no_window_in_front";
    public const string InvalidOrExpiredWindowId = "invalid_or_expired_window_id";
    public const string WindowIdentityChanged = "window_identity_changed";
    public const string ActionFailed = "action_failed";
    public const string VerificationFailed = "verification_failed";
    public const string InventoryFailed = "inventory_failed";
    // v3 r22 uso real: the close was asked politely and the application answered with a dialog of its own (it asks
    // whether to save); the window stays, and BAXY never answers that dialog.
    public const string ClosePrompted = "close_prompted";
    // BAXY Renew cu (C13 en el PC): the window takes no size nor place it is given (a browser in full screen kept the
    // whole screen); it was put back as it was, maximized.
    public const string WindowSizeNotTaken = "window_size_not_taken";
    // uso-108 A9: the window's thread does not answer messages (VisibleControlSurface.NotResponding): nothing was sent.
    public const string WindowNotResponding = External.VisibleControlSurface.WindowNotResponding;
    // Uso-108: the same code as the keys and the click (WindowsVisibleControlAdapter.WindowElevated), for a placement of a
    // window Windows refused from a lower process.
    public const string WindowElevated = "window_elevated";
}

public enum WindowControlAction
{
    Focus,
    Minimize,
    Maximize,
    Restore,
}

public sealed record WindowCandidate(
    string WindowId,
    int ProcessId,
    string ProcessName,
    string State,
    bool Foreground,
    int X,
    int Y,
    int Width,
    int Height,
    string? Title = null,
    // A dialog or tool window an application window owns («Guardar como»): never the frame a person arranges.
    bool Owned = false,
    // Ronda 22 (revisión 1): where the window stands on the desktop when it was read. ZOrder counts the top-level
    // windows above it (0 = the top; the smallest is the one used last), Topmost is WS_EX_TOPMOST, and the work area
    // is that of the monitor that shows it. Null or false when the platform cannot tell.
    int? ZOrder = null,
    bool Topmost = false,
    int? WorkAreaWidth = null,
    int? WorkAreaHeight = null,
    // BAXY Renew al máximo, F002: whether a verified opening of BAXY launched it in this run (LaunchProvenance), on
    // the reads that tell which windows are open; null when that cannot be told or the result does not say it.
    bool? OpenedByBaxy = null);

public sealed record WindowResolveResult(
    bool Succeeded,
    bool Verified,
    IReadOnlyList<WindowCandidate> Windows,
    string? ErrorCode,
    WindowInventoryPage? Page = null,
    int? OpenWindows = null);

// Each request enumerates again. Offset does not bind later pages to a snapshot.
public sealed record WindowInventoryPage(
    int Limit,
    int Offset,
    int ObservedCount,
    bool Complete,
    int? NextOffset);

public sealed record WindowActionResult(
    bool Succeeded,
    bool Verified,
    WindowCandidate? Window,
    string? ErrorCode,
    WindowRequestedSize? LargerThanRequested = null,
    // Round A: the failure came after the command reached the window (a state, a placement or a restore that was
    // sent and not read back as asked), so the window may have changed.
    bool EffectMayHaveOccurred = false,
    // Ronda final: the window already was as asked, read before anything was sent; nothing was sent.
    bool AlreadyReached = false,
    // Renew al máximo (8.3): with EffectMayHaveOccurred, the window as one read found it after the failure.
    WindowStateAfter? StateAfter = null);

// Renew al máximo (8.3): the window as one read found it after an ambiguous failure (the command reached it and its
// verification did not hold): there, gone or hidden, its state and bounds when there, and whether that read alone shows
// what was asked. Evidence beside the failure, never a success; none when that read failed.
public sealed record WindowStateAfter(
    bool Present,
    bool Hidden,
    string? State,
    bool? Foreground,
    int? X,
    int? Y,
    int? Width,
    int? Height,
    bool RequestedStateReached)
{
    public string Authority { get; init; } = "windows_window_identity_postread";
}

// M159 (DEV-I v4w I-s048 «pasame la ventana de spotify a la derecha»): a placed
// window whose own minimum size is larger than the half it was asked to take.
// This is the size it was asked for; Window keeps its larger, observed one.
public sealed record WindowRequestedSize(int Width, int Height);

public sealed record WindowCloseResult(
    bool Succeeded,
    bool Verified,
    int? ProcessId,
    string? ErrorCode,
    // v3 r22 uso real: the window survived the polite close with a new dialog of its own application (closePrompted).
    bool ClosePrompted = false,
    // Encargo H1 (tandas fin1/fin2 t2-c03 t2: «He cerrado la ventana de Configuración de Valorant»): the title the
    // closed window had, as Windows wrote it, read right before the close; the receipt names what it closed.
    string? Title = null,
    // Auditoría D7: what was observed of the window (WindowCloseOutcomes), never «closed» for what BAXY did not close.
    string Outcome = WindowCloseOutcomes.Closed,
    // Round A: Windows took the close request and the window was still there when the reads ended.
    bool EffectMayHaveOccurred = false,
    // Renew al máximo (8.3): with EffectMayHaveOccurred, the window as one read found it after the failure.
    WindowStateAfter? StateAfter = null,
    // GUA6/GUA7 (the «¿Guardar?» dialog across turns): with ClosePrompted, the dialog the application answered with, as
    // read right after the close: its title, its buttons in their order (empty when they could not be read) and its
    // window; Title is then the title of the window that asked.
    IReadOnlyList<string>? DialogButtons = null,
    string? DialogTitle = null,
    nint Dialog = 0,
    // GUAR2: of DialogButtons, the one that is the dialog's Cancel by Windows' own contract (its control id is IDCANCEL),
    // read where the buttons are windows of their own; null when no button is, or the dialog tells no id.
    string? DialogCancel = null,
    // APPC4 (RVA1 N1): with window_dialog_open, whether that dialog was read already open before the close (true), or what
    // was there before could not be read (false).
    bool DialogOpenBefore = false,
    // SEG11 (b') (VIVS3, Paint: to «sí» the 4B proposed «No guardar»): of DialogButtons, the one Enter presses now: in a
    // dialog whose buttons are windows, the push button with the default style (Windows moves it with the focus); in a
    // dialog the application draws, the one that has the keyboard focus (in a ContentDialog, its DefaultButton only when
    // the focus is still where it put it); null when none is read.
    string? DialogDefault = null);

// Auditoría D7: closed (it went away after BAXY's close), alreadyGone (it was gone before BAXY's close reached it) or
// hidden (it still exists, invisible: an application that hides in the notification area instead of closing).
public static class WindowCloseOutcomes
{
    public const string Closed = "closed";
    public const string AlreadyGone = "alreadyGone";
    public const string Hidden = "hidden";
}

// MINALL1687 «minimizá todas las ventanas»: the desktop windows found before,
// how many were minimized and verified iconic, how many stayed visible.
public sealed record WindowMinimizeAllResult(
    bool Succeeded,
    bool Verified,
    int Found,
    int Minimized,
    int Remaining,
    string? ErrorCode,
    // Round A: the minimize was sent and some windows were not read back minimized.
    bool EffectMayHaveOccurred = false,
    // Ronda final: windows that were gone when sent to or read back (closed meanwhile): never counted as minimized.
    int Gone = 0,
    // Auditoría final: desktop windows there and not read, so not among «all».
    int Unread = 0,
    // Ronda final 11: titled windows DWM cloaks (another virtual desktop, a suspended app), not touched.
    int Cloaked = 0);

// CLOSEALL1733 «cerrame todo»: the desktop windows found before, how many were
// verified closed, how many stayed visible, how many were kept on purpose
// (BAXY's own windows, WindowsWindowControlProvider.OwnProcessNames, and the protected ones).
public sealed record WindowCloseAllResult(
    bool Succeeded,
    bool Verified,
    int Found,
    int Closed,
    int Remaining,
    int Kept,
    IReadOnlyList<string> KeptProcesses,
    IReadOnlyList<string> RemainingProcesses,
    string? ErrorCode,
    // Auditoría D7: windows that went invisible instead of closing, and windows gone before the close reached them;
    // neither is counted in Closed.
    int Hidden = 0,
    int AlreadyGone = 0,
    // Auditoría final: desktop windows there and not read, so not among «all».
    int Unread = 0,
    // Ronda final 11: titled windows DWM cloaks (another virtual desktop, a suspended app), not touched.
    int Cloaked = 0,
    // Renew al máximo (lote 4, d): of the kept, the windows no act reaches (a terminal, a console, an editor, a system
    // configuration tool: VisibleControlSurface.ProtectedFrom), never asked to close, and their processes.
    int ProtectedKept = 0,
    IReadOnlyList<string>? ProtectedProcesses = null);

/// <summary>A process of an application that is still running after it was asked to quit.</summary>
public sealed record RemainingProcess(int ProcessId, string Name);

/// <summary>What asking an application to quit came to, read from the running processes afterwards.</summary>
/// <param name="Asked">Whether it was asked: not when BAXY could not tell its processes, or they are Windows' own or BAXY's.</param>
/// <param name="MainProcessName">Its main process (the top of its family) when that one is still running, or null.</param>
/// <param name="StillRunning">Every process of the application still running, its main process among them.</param>
public sealed record ApplicationQuitResult(
    bool Asked,
    string? MainProcessName,
    IReadOnlyList<RemainingProcess> StillRunning)
{
    public static ApplicationQuitResult NotTried { get; } = new(false, null, []);

    /// <summary>It was asked and its main process is gone.</summary>
    public bool Exited => Asked && MainProcessName is null;
}

public interface IWindowControlProvider
{
    ValueTask<WindowCloseAllResult> CloseAllAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(new WindowCloseAllResult(
            false, false, 0, 0, 0, 0, [], [], WindowControlErrorCodes.ActionFailed));

    ValueTask<WindowMinimizeAllResult> MinimizeAllAsync(CancellationToken cancellationToken) =>
        ValueTask.FromResult(new WindowMinimizeAllResult(
            false, false, 0, 0, 0, WindowControlErrorCodes.ActionFailed));

    ValueTask<WindowResolveResult> ResolveForegroundAsync(
        CancellationToken cancellationToken);

    ValueTask<WindowResolveResult> ResolveAsync(
        string processName,
        int limit,
        CancellationToken cancellationToken,
        bool byTitle = false,
        int offset = 0);

    ValueTask<WindowResolveResult> ResolveApplicationAsync(
        string applicationName,
        int limit,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(new WindowResolveResult(
            false, false, [], WindowControlErrorCodes.InvalidSelector));

    // Renew al máximo (auditoría de flujos): the processes of the application (by the executable its windows are told
    // by) that run with no visible window, as in the notification area; empty when none, or when the provider cannot
    // tell (a packaged application, the shell's own entry).
    ValueTask<IReadOnlyList<int>> BackgroundProcessesAsync(
        string applicationName,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult<IReadOnlyList<int>>([]);

    // uso-129: asks the application these processes belong to to quit, as Windows asks at the end of a session; never
    // ends a process. What it came to is read back from the running processes, whatever the application answered.
    ValueTask<ApplicationQuitResult> QuitApplicationAsync(
        IReadOnlyCollection<int> processIds,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(ApplicationQuitResult.NotTried);

    // Banco de entorno del NB (U43, R01): a windowId that is only digits is a window's number from a look, never an id
    // this provider issued; the process of that window when it is a visible top-level window now, otherwise null.
    string? NumberedWindowProcess(string windowId) => null;

    ValueTask<WindowActionResult> ExecuteAsync(
        string windowId,
        WindowControlAction action,
        CancellationToken cancellationToken);

    ValueTask<WindowActionResult> SetBoundsAsync(
        string windowId,
        int? x,
        int? y,
        int? width,
        int? height,
        CancellationToken cancellationToken);

    // ARRANGE1781: the window takes the left or right half of its monitor's
    // work area («poné chrome a la izquierda»); exact bounds verified.
    // M159: a window whose own minimum is larger than that half ends flush
    // against the asked edge at its minimum, inside the work area, and the
    // result says so (LargerThanRequested).
    ValueTask<WindowActionResult> SnapAsync(
        string windowId,
        string side,
        CancellationToken cancellationToken) =>
        ValueTask.FromResult(new WindowActionResult(
            false, false, null, WindowControlErrorCodes.InvalidSelector));

    ValueTask<WindowCloseResult> CloseAsync(
        string windowId,
        CancellationToken cancellationToken);

    // v3 r6 lectores: whether the issued window holds no document of the person (closing it loses nothing), read
    // without consuming the id. Fail-closed: a provider that cannot tell says it may hold one.
    bool HoldsNoDocument(string windowId) => false;
}

/// <summary>
/// APPC2 (fila 12 en vivo, Paint de la Tienda): a modal dialog a window draws inside itself, with no window of its own (a
/// UI Automation Window with no handle and WindowPattern.IsModal), as the look's worker reads it: its UI Automation
/// runtime id (the same dialog while it shows), its title, its enabled invokable buttons in their order and, of them, the
/// one whose AutomationId is «CloseButton» (a ContentDialog's close, the one Escape presses), or null. SEG5 (RVS3 A-1): the
/// control kinds inside it, each once (as a look names them: «Edit», «ProgressBar»), or null when the worker did not say;
/// and its texts, in their order (what it asks, in its own words), or null. SEG11 (b') (VIVS3, Paint): the button of
/// <see cref="Buttons"/> that has the keyboard focus (the one Enter presses; not always the dialog's DefaultButton), or null.
/// </summary>
public sealed record InnerDialog(
    string Id, string Title, IReadOnlyList<string> Buttons, string? Cancel, IReadOnlyList<string>? Kinds = null,
    string? Texts = null, string? Focused = null)
{
    /// <summary>The worker's «dialogs» array; an entry with no id or no button is no dialog to answer.</summary>
    public static IReadOnlyList<InnerDialog> Parse(System.Text.Json.JsonElement dialogs)
    {
        if (dialogs.ValueKind != System.Text.Json.JsonValueKind.Array)
            return [];
        var read = new List<InnerDialog>();
        foreach (System.Text.Json.JsonElement dialog in dialogs.EnumerateArray())
        {
            if (dialog.ValueKind != System.Text.Json.JsonValueKind.Object)
                continue;
            string? id = Text(dialog, "id");
            string[] buttons = dialog.TryGetProperty("buttons", out System.Text.Json.JsonElement names)
                && names.ValueKind == System.Text.Json.JsonValueKind.Array
                    ? [.. names.EnumerateArray()
                        .Where(static name => name.ValueKind == System.Text.Json.JsonValueKind.String)
                        .Select(static name => name.GetString()!.Trim())
                        .Where(static name => name.Length > 0)]
                    : [];
            if (id is null || buttons.Length == 0)
                continue;
            string? cancel = Text(dialog, "cancel");
            string[]? kinds = dialog.TryGetProperty("kinds", out System.Text.Json.JsonElement shown)
                && shown.ValueKind == System.Text.Json.JsonValueKind.Array
                    ? [.. shown.EnumerateArray()
                        .Where(static kind => kind.ValueKind == System.Text.Json.JsonValueKind.String)
                        .Select(static kind => kind.GetString()!)]
                    : null;
            string? focused = Text(dialog, "focused");
            read.Add(new InnerDialog(id, Text(dialog, "title") ?? string.Empty, buttons,
                cancel is not null && buttons.Contains(cancel) ? cancel : null, kinds, Text(dialog, "text"),
                focused is not null && buttons.Contains(focused) ? focused : null));
        }

        return read;
    }

    private static string? Text(System.Text.Json.JsonElement dialog, string name) =>
        dialog.TryGetProperty(name, out System.Text.Json.JsonElement value)
        && value.ValueKind == System.Text.Json.JsonValueKind.String
        && value.GetString()!.Trim() is { Length: > 0 } text
            ? text
            : null;
}
