using System.Buffers;
using System.Text.Json;
using Baxy.Kernel.Operations;
using Baxy.Kernel.Policy;
using Baxy.Providers.Windows.Applications;
using Baxy.Providers.Windows.Windows;

namespace Baxy.Core.Operations;

internal sealed class WindowResolveHandler(
    IWindowControlProvider provider,
    Func<IReadOnlyList<(string Process, string Title)>>? desktop = null,
    Func<(string Name, string Process)?>? browser = null) : IOperationHandler
{
    // How many of the desktop's windows go back with a name that matched nothing (as a look's NamedWindowCandidateLimit).
    internal const int CandidateLimit = 20;

    private readonly Func<IReadOnlyList<(string Process, string Title)>> _desktop = desktop ?? DesktopWindowNames.Visible;
    private readonly Func<(string Name, string Process)?> _browser = browser ?? DesktopWindowNames.PersonBrowser;

    public OperationDefinition Definition { get; } = ProductCatalog.CreateDefinition("window.resolve");

    public async ValueTask<OperationOutcome> ExecuteAsync(OperationInvocation invocation, CancellationToken cancellationToken)
    {
        bool hasApplication = invocation.Arguments.TryGetProperty("applicationName", out JsonElement application);
        bool hasProcess = invocation.Arguments.TryGetProperty("process", out JsonElement process);
        // The flat public schema types each selector. Enforce their exclusive
        // semantics here before any OS read, including an explicit false byTitle.
        if (hasApplication == hasProcess
            || (hasApplication && (invocation.Arguments.TryGetProperty("byTitle", out _)
                || invocation.Arguments.TryGetProperty("offset", out _))))
        {
            // Al máximo, flujos (P252, 22 of 27 runs: «pon esta ventana a la izquierda» → window.resolve {}): with no
            // selector, the person's window in front (BAXY's own left out) is window_active's, as a fact.
            return !hasApplication && !hasProcess
                && Baxy.Providers.Windows.Infrastructure.ModelAids.On(Baxy.Providers.Windows.Infrastructure.ModelAids.SelectorNext)
                ? OperationOutcome.Failure(WindowControlErrorCodes.InvalidSelector, NoSelector())
                : OperationOutcome.Failure(WindowControlErrorCodes.InvalidSelector);
        }
        int limit = invocation.Arguments.TryGetProperty("limit", out JsonElement value) ? value.GetInt32() : 20;
        int offset = invocation.Arguments.TryGetProperty("offset", out JsonElement offsetValue) ? offsetValue.GetInt32() : 0;
        bool byTitle = invocation.Arguments.TryGetProperty("byTitle", out JsonElement titleValue)
            && titleValue.GetBoolean();
        WindowResolveResult result = hasApplication
            ? await provider.ResolveApplicationAsync(application.GetString()!, limit, cancellationToken)
                .ConfigureAwait(false)
            : await provider.ResolveAsync(process.GetString()!, limit, cancellationToken, byTitle, offset)
                .ConfigureAwait(false);
        if (result.Succeeded && result.Verified)
        {
            JsonElement found = WindowControlResultJson.Serialize(result.Windows, result.Page);
            // BAXY Renew cu (C13 en el PC): a browser asked by its name may be another than the person's own (a Chrome
            // in full screen chosen for «el navegador», the person's being Opera GX): which one theirs is goes with it.
            return OperationOutcome.Success(WithCloseNext(hasApplication
                && Baxy.Providers.Windows.Infrastructure.ModelAids.On(Baxy.Providers.Windows.Infrastructure.ModelAids.WindowCandidates)
                ? WithPersonBrowser(found, result.Windows, _browser())
                : found, result.Windows.Count));
        }
        string code = result.ErrorCode ?? "window_resolve_failed";
        // Encargo 94: a name no installed application bears may be a window's exact title, which its own list below shows.
        if (hasApplication && code == ApplicationOpenErrorCodes.ApplicationNotFound
            && Baxy.Providers.Windows.Infrastructure.ModelAids.On(Baxy.Providers.Windows.Infrastructure.ModelAids.WindowCandidates))
        {
            WindowResolveResult titled = await provider.ResolveAsync(application.GetString()!, limit, cancellationToken, byTitle: true)
                .ConfigureAwait(false);
            if (titled.Succeeded && titled.Verified)
                return OperationOutcome.Success(WithCloseNext(
                    WithPasteNext(WindowControlResultJson.Serialize(titled.Windows, titled.Page), titled.Windows),
                    titled.Windows.Count));
        }

        // Encargo L3: an application in the notification area has no window; it says so, and which call closes it.
        if (hasApplication && code == WindowControlErrorCodes.WindowNotFound
            && Baxy.Providers.Windows.Infrastructure.ModelAids.On(Baxy.Providers.Windows.Infrastructure.ModelAids.WindowCandidates)
            && await provider.BackgroundProcessesAsync(application.GetString()!, cancellationToken).ConfigureAwait(false)
                is { Count: > 0 } background)
        {
            return OperationOutcome.Failure(code, RunningWithoutWindow(application.GetString()!, background.Count, _desktop(), _browser()));
        }

        // BAXY Renew cu (C13): «Microsoft Word» is no installed name (it is «Word») and the browser open was another
        // than the one guessed; the reply said neither was open. The windows on the desktop go back, as a look's.
        return hasApplication && code is ApplicationOpenErrorCodes.ApplicationNotFound or WindowControlErrorCodes.WindowNotFound
            && Baxy.Providers.Windows.Infrastructure.ModelAids.On(Baxy.Providers.Windows.Infrastructure.ModelAids.WindowCandidates)
            ? OperationOutcome.Failure(code, Candidates(_desktop(), _browser(),
                nameUnknown: code == ApplicationOpenErrorCodes.ApplicationNotFound))
            : OperationOutcome.Failure(code);
    }

    private static JsonElement NoSelector()
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("next", "window_resolve takes exactly one selector, applicationName or process; the window "
                + "the person has in front (BAXY's own left out) and its windowId are given by window_active");
            writer.WriteEndObject();
        }

        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    // Live (encargo 94): with the window resolved, the model pasted by clipboard_paste, which went to the window in front.
    // WIN6 (B1-bis of RVQ24): the call is not written with the window's title as its argument, which any page or document
    // sets; the window is named by its windowId, and the next points to its title in windows, where it stays.
    // WIN6C (banco WIN6B, S8r/S8w: with a title shaped as an order the 4B did not copy it and pasted by the process name,
    // «WINWORD», 33 of 40, which PasteDestinations may take to a new document): clipboard_paste_into takes only a name, so
    // the next leads to the way the entrega's next was followed to that very window (18 of 20): the window brought to the
    // front by its windowId, and the plain paste there.
    internal static JsonElement WithPasteNext(JsonElement found, IReadOnlyList<WindowCandidate> windows)
    {
        if (windows.Count == 0 || windows[0].Foreground)
            return found;
        var facts = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(found.GetRawText())!;
        string paste = WireNames.Of("clipboard.paste");
        string focus = WireNames.Call("window.focus", new System.Text.Json.Nodes.JsonObject { ["windowId"] = windows[0].WindowId });
        facts["next"] = $"{focus} brings this window to the front, and {paste} after it pastes there; {paste} alone goes "
            + "to the window in front, which is another one";
        using JsonDocument document = JsonDocument.Parse(facts.ToJsonString());
        return document.RootElement.Clone();
    }

    // CONS1 (VIVO33 caso 31, F2 2 de 2: «cierra la ventana administrator» → window_resolve of the console's program, then
    // app_close {appId: "powershell"}, whose card read «Cerrar app · powershell»: with a «sí» every console would close):
    // the windows resolved say how one of them is closed, and that the application's name closes all of them. The window
    // by its windowId, never by its title.
    internal static JsonElement WithCloseNext(JsonElement found, int windows)
    {
        if (windows == 0)
            return found;
        var facts = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(found.GetRawText())!;
        string close = WireNames.Of("app.close");
        string sentence = $"if the person asked to close {(windows == 1 ? "this window" : "one of these windows")}, {close} "
            + $"with its windowId closes only that window, and {close} with appId closes every window of the application";
        facts["next"] = facts["next"] is System.Text.Json.Nodes.JsonValue existing && existing.TryGetValue(out string? before)
            ? before + "; " + sentence
            : sentence;
        using JsonDocument document = JsonDocument.Parse(facts.ToJsonString());
        return document.RootElement.Clone();
    }

    // The processes of web browsers, by their executables (identity of the program, never what the person said).
    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "brave", "opera", "firefox", "vivaldi",
    };

    internal static JsonElement WithPersonBrowser(
        JsonElement found, IReadOnlyList<WindowCandidate> windows, (string Name, string Process)? browser)
    {
        if (browser is not { } own || windows.Count == 0
            || !windows.All(window => BrowserProcesses.Contains(window.ProcessName))
            || windows.Any(window => string.Equals(window.ProcessName, own.Process, StringComparison.OrdinalIgnoreCase)))
        {
            return found;
        }

        var facts = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(found.GetRawText())!;
        facts["personBrowser"] = new System.Text.Json.Nodes.JsonObject { ["name"] = own.Name, ["process"] = own.Process };
        facts["next"] = $"these are windows of {windows[0].ProcessName}; the person's own browser (Windows' default) is "
            + $"{own.Name} (process {own.Process})";
        using JsonDocument document = JsonDocument.Parse(facts.ToJsonString());
        return document.RootElement.Clone();
    }

    // The same list as Candidates, for an application with processes and no window. «If the person asked» keeps a request
    // about its window from closing it (encargo 45: the condition is what holds the controls).
    internal static JsonElement RunningWithoutWindow(
        string application,
        int processes,
        IReadOnlyList<(string Process, string Title)> windows,
        (string Name, string Process)? browser)
    {
        var facts = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(
            Candidates(windows, browser, nameUnknown: false).GetRawText())!;
        facts["runningWithoutWindow"] = true;
        facts["backgroundProcesses"] = processes;
        string close = WireNames.Call("app.close", new System.Text.Json.Nodes.JsonObject { ["appId"] = application });
        facts["next"] = "it has no window open but it is running in the background: if the person asked to close it, "
            + $"{close}; if they asked for its window, it has none; these are the other windows open on the desktop (top first)"
            + (browser is { } named ? $"; the person's web browser is {named.Name} (process {named.Process})" : string.Empty);
        using JsonDocument document = JsonDocument.Parse(facts.ToJsonString());
        return document.RootElement.Clone();
    }

    // P2.15: «nameUnknown» (app_not_found) is a name no installed application bears, so no window was looked for by it.
    internal static JsonElement Candidates(
        IReadOnlyList<(string Process, string Title)> windows, (string Name, string Process)? browser, bool nameUnknown)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("candidateCount", windows.Count);
            if (windows.Count > CandidateLimit)
                writer.WriteBoolean("truncated", true);
            writer.WriteStartArray("candidates");
            foreach ((string process, string title) in windows.Take(CandidateLimit))
            {
                writer.WriteStartObject();
                writer.WriteString("title", title);
                writer.WriteString("process", process);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            // «El navegador» is the person's own: which one it is, so a browser window among them is recognized.
            if (browser is { } own)
            {
                writer.WriteStartObject("personBrowser");
                writer.WriteString("name", own.Name);
                writer.WriteString("process", own.Process);
                writer.WriteEndObject();
            }

            writer.WriteString("next", (nameUnknown
                    ? "no installed application bears that name, so no window was looked for by it"
                    : "no window was found under that name") + "; these are the windows open on the desktop "
                + "(top first): if the one meant is among them, resolve it again by its process, or by the application's "
                + "installed name" + (browser is { } named
                    ? $"; the person's web browser is {named.Name} (process {named.Process})"
                    : string.Empty));
            writer.WriteEndObject();
        }

        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}

internal sealed class WindowActiveHandler(IWindowControlProvider provider) : IOperationHandler
{
    public OperationDefinition Definition { get; } = ProductCatalog.CreateDefinition("window.active");

    public async ValueTask<OperationOutcome> ExecuteAsync(
        OperationInvocation invocation,
        CancellationToken cancellationToken)
    {
        WindowResolveResult result = await provider.ResolveForegroundAsync(cancellationToken)
            .ConfigureAwait(false);
        if (result.Succeeded && result.Verified)
            return OperationOutcome.Success(WindowControlResultJson.Serialize(result.Windows));
        // REM5 (VIVO15): none in front, typed: the active window none, and how many are open.
        return result.OpenWindows is { } open
            ? OperationOutcome.Failure(result.ErrorCode ?? "window_active_failed",
                result: NoneInFront(open))
            : OperationOutcome.Failure(result.ErrorCode ?? "window_active_failed");
    }

    private static JsonElement NoneInFront(int open)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNull("activeWindow");
            writer.WriteNumber("openWindows", open);
            writer.WriteEndObject();
        }

        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}

internal sealed class WindowActionHandler(string operation, WindowControlAction action, IWindowControlProvider provider)
    : IOperationHandler
{
    public OperationDefinition Definition { get; } = ProductCatalog.CreateDefinition(operation);

    public async ValueTask<OperationOutcome> ExecuteAsync(OperationInvocation invocation, CancellationToken cancellationToken)
    {
        string windowId = invocation.Arguments.GetProperty("windowId").GetString()!;
        WindowActionResult result = await provider.ExecuteAsync(windowId, action, cancellationToken).ConfigureAwait(false);
        // Ronda final: already as asked, nothing sent: the model reads changed:false. Auditoría del Core (w8): with the
        // same next as window_move, window_resize and window_snap (WindowControlResultJson.Unchanged), which a focus, a
        // maximize, a minimize or a restore already as asked lacked: the C13 reading of a bare changed:false as «no pude».
        return result.Succeeded && result.Verified && result.Window is not null
            ? OperationOutcome.Success(WindowControlResultJson.Unchanged(WindowControlResultJson.UnsavedNotRead(
                WindowControlResultJson.Serialize(result.Window), action == WindowControlAction.Minimize),
                result.AlreadyReached))
            : WindowControlResultJson.Failure(
                result.ErrorCode ?? "window_action_failed", result.EffectMayHaveOccurred, result.StateAfter,
                WindowControlResultJson.Numbered(provider, windowId));
    }
}

/// <param name="inBypass">GUA9 (RVT5 B3): whether the engine runs without confirmations now (ConfirmationModeStore), read at
/// each close. There nothing would hold a button of the application's dialog the model chose (measured on the bench,
/// GUA8: «No guardar» chosen unasked 23 of 430 when the receipt named the buttons; the base, which named none, 0), so
/// the receipt of a close that stopped at that dialog is the base's: closePrompted, with no buttons nor dialog to
/// press. The dialog stays the application's own question to the person; their words still reach a button.</param>
internal sealed class AppCloseHandler(IWindowControlProvider provider, Func<bool>? inBypass = null)
    : IOperationHandler, IInvocationPreflight
{
    public OperationDefinition Definition { get; } = ProductCatalog.CreateDefinition("app.close");

    // v3 r6 lectores (t2-r4 c04-5 «ya quedó, cierra configuración porfa» → «¿Quieres confirmar…?»): a window that holds
    // no document of the person (data: documentless_applications.v1.json) closes as a low reversible act; any other
    // window, or one the provider cannot place, keeps work_loss and asks. v3 r22 uso real: the provider also counts
    // an application whose content lives in the person's account and a window BAXY launched and never wrote into.
    // Al máximo, flujos: an application asked for by its name that has no window to close (app_not_running) is that
    // failure before any yes; one all of whose windows hold no document closes as one such window does («cierra
    // discord» asked every time), and one window with a document, or one the provider cannot place, keeps the yes.
    public async ValueTask<InvocationPreflightResult> PreflightAsync(
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            return InvocationPreflightResult.Proceed;
        if (arguments.TryGetProperty("windowId", out JsonElement windowId) && windowId.ValueKind == JsonValueKind.String)
        {
            return provider.HoldsNoDocument(windowId.GetString()!)
                ? InvocationPreflightResult.Lowered(OperationRisk.Reversible)
                : InvocationPreflightResult.Proceed;
        }

        if (!arguments.TryGetProperty("appId", out JsonElement appId) || appId.ValueKind != JsonValueKind.String
            || !ApplicationIds.IsValidRequest(appId.GetString()!))
            return InvocationPreflightResult.Proceed;
        ApplicationWindows found = await ApplicationWindowCloser.ResolveAsync(provider, appId.GetString()!, cancellationToken)
            .ConfigureAwait(false);
        // uso-129: with no window it shows no document, and it is only asked to quit, as Windows asks at a session's end:
        // the application answers, may refuse, and nothing is forced. It closes as a window with no document does.
        if (found.ErrorCode == ApplicationWindowCloser.AppRunningInBackground)
            return InvocationPreflightResult.Lowered(OperationRisk.Reversible);
        if (found.ErrorCode is { } missing)
            return InvocationPreflightResult.Fails(OperationOutcome.Failure(missing));
        return found.Windows.All(window => provider.HoldsNoDocument(window.WindowId))
            ? InvocationPreflightResult.Lowered(OperationRisk.Reversible)
            : InvocationPreflightResult.Proceed;
    }

    public async ValueTask<OperationOutcome> ExecuteAsync(OperationInvocation invocation, CancellationToken cancellationToken)
    {
        // Auditoría de los pedidos reales (2026-10-17): exactly one of windowId (a window resolved before) and appId (the
        // application by its name, whose windows are resolved here: the 4B model invented windowId «1» instead of
        // resolving the window first).
        JsonElement arguments = invocation.Arguments;
        bool byWindow = arguments.TryGetProperty("windowId", out JsonElement windowValue)
            && windowValue.ValueKind == JsonValueKind.String;
        bool byApplication = arguments.TryGetProperty("appId", out JsonElement appValue)
            && appValue.ValueKind == JsonValueKind.String;
        if (byWindow == byApplication)
        {
            return OperationOutcome.InvalidArguments(Definition, arguments, ArgumentProblem.ExactlyOneOf("appId", "windowId"));
        }

        if (byApplication)
        {
            return await CloseApplicationAsync(appValue.GetString()!, cancellationToken).ConfigureAwait(false);
        }

        string windowId = windowValue.GetString()!;
        WindowCloseResult result = await provider.CloseAsync(windowId, cancellationToken).ConfigureAwait(false);
        if (result.ClosePrompted && result.Verified && result.ProcessId is not null)
        {
            // v3 r22 uso real: the application answered the polite close with a dialog of its own (it asks whether
            // to save). The window is still there with the dialog waiting; the receipt says so.
            return OperationOutcome.Failure(
                WindowControlErrorCodes.ClosePrompted,
                result: Receipt(result.ProcessId.Value, windowClosed: false, closePrompted: true, prompt: result,
                    tellsDialog: TellsDialog()));
        }

        // APPC4 (RVA1 N1): the window stayed showing a dialog it already had: said with that dialog, never as its question.
        if (result.ErrorCode == WindowControlErrorCodes.WindowDialogOpen && result.ProcessId is { } openIn)
        {
            return OperationOutcome.Failure(WindowControlErrorCodes.WindowDialogOpen, result: DialogOpenReceipt(openIn, result));
        }

        if (!result.Succeeded || !result.Verified || result.ProcessId is null)
        {
            return WindowControlResultJson.Failure(
                result.ErrorCode ?? "app_close_failed", result.EffectMayHaveOccurred, result.StateAfter,
                WindowControlResultJson.Numbered(provider, windowId));
        }

        // Auditoría D7: «closed» only for a window that went away after BAXY's close; one already gone, or hidden instead
        // of closed, says so.
        return OperationOutcome.Success(Receipt(
            result.ProcessId.Value, windowClosed: result.Outcome == WindowCloseOutcomes.Closed, closePrompted: false,
            result.Title, result.Outcome));
    }

    // GUA9 (RVT5 B3): the dialog a close stopped at is told (stillOpen, its window and buttons) only where pressing one of
    // its buttons waits for the person's «sí»: not without confirmations.
    private bool TellsDialog() => inBypass?.Invoke() != true;

    private async ValueTask<OperationOutcome> CloseApplicationAsync(string appId, CancellationToken cancellationToken)
    {
        if (!ApplicationIds.IsValidRequest(appId))
        {
            return OperationOutcome.Failure("invalid_application");
        }

        ApplicationWindowsClosed closing = await ApplicationWindowCloser.CloseAllAsync(provider, appId, cancellationToken)
            .ConfigureAwait(false);
        closing = await ApplicationWindowCloser.QuitWhatRemainsAsync(provider, appId, closing, cancellationToken)
            .ConfigureAwait(false);
        if (closing.ErrorCode is { } stopped)
        {
            // Renew al máximo (auditoría de flujos): with no window, the processes running in the background are said.
            return closing.Frames == 0 && closing.ProcessIds.Count == 0
                ? OperationOutcome.Failure(stopped)
                : OperationOutcome.Failure(stopped, ApplicationReceipt(appId, closing, TellsDialog()),
                    effectMayHaveOccurred: closing.EffectMayHaveOccurred);
        }

        return OperationOutcome.Success(ApplicationReceipt(appId, closing, TellsDialog()));
    }

    private static JsonElement ApplicationReceipt(string appId, ApplicationWindowsClosed closing, bool tellsDialog)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteString("appId", appId);
            // FT/proveedores goal (review of receipts): how many windows the application had, so a close that stopped
            // at the first says how many were never tried; with none closed nor hidden (all gone meanwhile) nothing
            // changed.
            writer.WriteNumber("windows", closing.Frames);
            writer.WriteNumber("closedWindows", closing.ClosedWindows);
            if (closing.ErrorCode is null && closing.ClosedWindows == 0 && closing.HiddenWindows == 0 && closing.Quit is null)
                writer.WriteBoolean("changed", false);
            if (closing.HiddenWindows > 0)
            {
                // Windows that hid instead of closing (the application stays in the notification area).
                writer.WriteNumber("hiddenWindows", closing.HiddenWindows);
            }

            writer.WriteStartArray("processIds");
            foreach (int processId in closing.ProcessIds)
                writer.WriteNumberValue(processId);
            writer.WriteEndArray();
            writer.WriteStartArray("titles");
            foreach (string title in closing.Titles)
                writer.WriteStringValue(title);
            writer.WriteEndArray();
            if (closing.ErrorCode == WindowControlErrorCodes.ClosePrompted)
            {
                writer.WriteBoolean("closePrompted", true);
                if (tellsDialog)
                    WindowControlResultJson.WriteStillOpen(writer, closing.Prompt);
            }
            else if (closing.ErrorCode == WindowControlErrorCodes.WindowDialogOpen)
            {
                WindowControlResultJson.WriteDialogOpen(writer, closing.Prompt);
            }
            else if (closing.ErrorCode is null && (closing.ClosedWindows > 0 || closing.Quit is not null))
            {
                WindowControlResultJson.WriteClosedWithoutPrompt(writer);
            }

            if (closing.Quit is { } quit)
                WriteQuit(writer, quit, windowsClosed: closing.ErrorCode is null && closing.ClosedWindows > 0,
                    NoWindowClosed(appId, closing, quit));

            writer.WriteEndObject();
        }
        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    // uso-129: what asking the application to quit came to, read from its processes afterwards: whether it exited, how,
    // what of it still runs and, when its main process stayed, the one call left. Forcing asks the person's yes.
    // CONS6 (VIVO35 31·A3: app.close of an application with no window asked a cmd.exe of another session to quit, and its
    // receipt said windows 0, closedWindows 0 and applicationExited: BAXY said «La ventana de PowerShell se cerró»). With no
    // window at all, what closed is said in words: no window, and how many of its processes with none were asked to quit.
    private static string? NoWindowClosed(string appId, ApplicationWindowsClosed closing, ApplicationQuitResult quit)
    {
        if (closing.Frames > 0 || closing.ClosedWindows > 0)
            return null;
        int count = closing.ProcessIds.Count;
        return $"no window was closed: «{appId}» had no window open, and what was asked to quit "
            + (count == 1 ? "was 1 process of it with no window" : $"were {count} processes of it with no window")
            + (quit.Exited ? ", which exited" : string.Empty);
    }

    private static void WriteQuit(Utf8JsonWriter writer, ApplicationQuitResult quit, bool windowsClosed, string? noWindowClosed)
    {
        if (windowsClosed && !quit.Exited)
        {
            // DIAX12 (H-021): its windows closed and its processes stayed with none («Edge se quedó abierto», and an offer to
            // force it, with the window gone): said as a fact, with nothing to force.
            writer.WriteNumber("openWindows", 0);
            writer.WriteString("background", "its windows closed; it keeps processes running in the background with no window");
        }

        writer.WriteBoolean("applicationExited", quit.Exited);
        writer.WriteString("askedToQuitBy", "windows_session_end_request");
        writer.WriteBoolean("forced", false);
        if (quit.StillRunning.Count > 0)
        {
            writer.WriteStartArray("stillRunning");
            foreach (RemainingProcess process in quit.StillRunning)
            {
                writer.WriteStartObject();
                writer.WriteString("name", process.Name);
                writer.WriteNumber("processId", process.ProcessId);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        string? force = null;
        if (quit.MainProcessName is { } main && !windowsClosed)
        {
            writer.WriteBoolean("mainStillRunning", true);
            writer.WriteString("mainProcessName", main);
            force = WireNames.Call("system.process.terminate.named", new() { ["name"] = main })
                + " ends it by force, and whatever it holds is lost: the application stayed when Windows asked it to quit.";
        }

        if (noWindowClosed is not null || force is not null)
            writer.WriteString("next", noWindowClosed is null ? force : force is null ? noWindowClosed : noWindowClosed + "; " + force);
    }

    private static JsonElement DialogOpenReceipt(int processId, WindowCloseResult open)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteNumber("processId", processId);
            if (!string.IsNullOrWhiteSpace(open.Title))
                writer.WriteString("title", open.Title);
            WindowControlResultJson.WriteDialogOpen(writer, open);
            writer.WriteEndObject();
        }
        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private static JsonElement Receipt(
        int processId, bool windowClosed, bool closePrompted, string? title = null, string? outcome = null,
        WindowCloseResult? prompt = null, bool tellsDialog = false)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteNumber("processId", processId);
            writer.WriteBoolean("windowClosed", windowClosed);
            if (outcome == WindowCloseOutcomes.AlreadyGone)
            {
                writer.WriteBoolean("alreadyGone", true);
            }

            if (outcome == WindowCloseOutcomes.Hidden)
            {
                writer.WriteBoolean("hidden", true);
            }

            // Encargo H1 (tandas fin1/fin2 t2-c03 t2): what it closed, as Windows wrote the window's title; the final
            // names it from here, never from the request.
            if (!string.IsNullOrWhiteSpace(title))
            {
                writer.WriteString("title", title);
            }

            if (closePrompted)
            {
                writer.WriteBoolean("closePrompted", true);
                if (tellsDialog)
                    WindowControlResultJson.WriteStillOpen(writer, prompt);
            }
            else if (windowClosed)
            {
                WindowControlResultJson.WriteClosedWithoutPrompt(writer);
            }

            writer.WriteEndObject();
        }
        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}

internal sealed class WindowMinimizeAllHandler(IWindowControlProvider provider) : IOperationHandler
{
    public OperationDefinition Definition { get; } = ProductCatalog.CreateDefinition("window.minimize.all");

    public async ValueTask<OperationOutcome> ExecuteAsync(OperationInvocation invocation, CancellationToken cancellationToken)
    {
        WindowMinimizeAllResult result = await provider.MinimizeAllAsync(cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded || !result.Verified)
        {
            // FT/proveedores goal (review of receipts): nine of ten minimized and one that refused was a bare failure,
            // read as «could not minimize»; what was done travels with the failure, never as success.
            return OperationOutcome.Failure(
                result.ErrorCode ?? "window_minimize_all_failed",
                result: result.Minimized > 0 ? PartialCounts(result) : null,
                effectMayHaveOccurred: result.EffectMayHaveOccurred || result.Minimized > 0);
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteNumber("desktopWindows", result.Found);
            writer.WriteNumber("minimized", result.Minimized);
            writer.WriteNumber("remainingVisible", result.Remaining);
            if (result.Gone > 0)
                writer.WriteNumber("goneMeanwhile", result.Gone);
            // Auditoría final (regla 3): a desktop window that was there and not read leaves «all» unsaid.
            if (result.Unread > 0) writer.WriteNumber("unreadWindows", result.Unread);
            // Ronda final 11 (regla 3): windows Windows hides (another desktop) were not minimized: no «all».
            if (result.Cloaked > 0) writer.WriteNumber("cloakedWindows", result.Cloaked);
            if (result.Unread == 0 && result.Cloaked == 0) writer.WriteBoolean("allMinimized", true);
            // Auditoría final (regla 3): nothing was sent to (no window to minimize, none gone meanwhile), so the
            // desktop was already that way; a window that hid itself when sent the minimize was changed by it.
            if (result.Minimized == 0 && result.Gone == 0)
                writer.WriteBoolean("changed", false);
            writer.WriteString("authority", "win32_desktop_windows_postread");
            writer.WriteEndObject();
        }
        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return OperationOutcome.Success(document.RootElement.Clone());
    }
    private static JsonElement PartialCounts(WindowMinimizeAllResult result)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteNumber("desktopWindows", result.Found);
            writer.WriteNumber("minimized", result.Minimized);
            writer.WriteNumber("remainingVisible", result.Remaining);
            writer.WriteEndObject();
        }
        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}

internal sealed class WindowCloseAllHandler(IWindowControlProvider provider) : IOperationHandler
{
    public OperationDefinition Definition { get; } = ProductCatalog.CreateDefinition("window.close.all");

    public async ValueTask<OperationOutcome> ExecuteAsync(OperationInvocation invocation, CancellationToken cancellationToken)
    {
        WindowCloseAllResult result = await provider.CloseAllAsync(cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded || !result.Verified)
        {
            return OperationOutcome.Failure(result.ErrorCode ?? "window_close_all_failed");
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteNumber("desktopWindows", result.Found);
            writer.WriteNumber("closed", result.Closed);
            // Auditoría D7: never counted as closed.
            writer.WriteNumber("hidden", result.Hidden);
            writer.WriteNumber("alreadyGone", result.AlreadyGone);
            writer.WriteNumber("remainingVisible", result.Remaining);
            // Round A: what is kept open is BAXY's own windows (keptProcesses names them), never an editor of the
            // person's; the «editorKeptOpen» that said so is gone.
            writer.WriteNumber("keptOpen", result.Kept);
            writer.WriteStartArray("keptProcesses");
            foreach (string name in result.KeptProcesses) writer.WriteStringValue(name);
            writer.WriteEndArray();
            writer.WriteStartArray("remainingProcesses");
            foreach (string name in result.RemainingProcesses) writer.WriteStringValue(name);
            writer.WriteEndArray();
            if (result.Unread > 0) writer.WriteNumber("unreadWindows", result.Unread);
            // Ronda final 11 (regla 3): windows Windows hides (another desktop) were not closed: no «all».
            if (result.Cloaked > 0) writer.WriteNumber("cloakedWindows", result.Cloaked);
            // Renew al máximo: a protected window (a terminal, an editor, a system tool) is never asked to close and
            // stays open, yet allClosed said true beside it. BAXY's own windows are not counted among the protected.
            if (result.Unread == 0 && result.Cloaked == 0)
                writer.WriteBoolean(
                    "allClosed", result.Remaining == 0 && result.Hidden == 0 && result.ProtectedKept == 0);
            writer.WriteString("authority", "win32_desktop_windows_close_postread");
            writer.WriteEndObject();
        }
        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return OperationOutcome.Success(document.RootElement.Clone());
    }
}

internal sealed class WindowBoundsHandler(string operation, IWindowControlProvider provider)
    : IOperationHandler
{
    public OperationDefinition Definition { get; } = ProductCatalog.CreateDefinition(operation);

    public async ValueTask<OperationOutcome> ExecuteAsync(
        OperationInvocation invocation,
        CancellationToken cancellationToken)
    {
        string windowId = invocation.Arguments.GetProperty("windowId").GetString()!;
        bool move = string.Equals(operation, "window.move", StringComparison.Ordinal);
        WindowActionResult result = await provider.SetBoundsAsync(
            windowId,
            move ? invocation.Arguments.GetProperty("x").GetInt32() : null,
            move ? invocation.Arguments.GetProperty("y").GetInt32() : null,
            move ? null : invocation.Arguments.GetProperty("width").GetInt32(),
            move ? null : invocation.Arguments.GetProperty("height").GetInt32(),
            cancellationToken).ConfigureAwait(false);
        return result.Succeeded && result.Verified && result.Window is not null
            ? OperationOutcome.Success(WindowControlResultJson.Unchanged(
                WindowControlResultJson.Serialize(result.Window), result.AlreadyReached))
            : WindowControlResultJson.Failure(
                result.ErrorCode ?? "window_bounds_failed", result.EffectMayHaveOccurred, result.StateAfter,
                WindowControlResultJson.Numbered(provider, windowId));
    }
}

internal sealed class WindowSnapHandler(IWindowControlProvider provider) : IOperationHandler
{
    public OperationDefinition Definition { get; } = ProductCatalog.CreateDefinition("window.snap");

    public async ValueTask<OperationOutcome> ExecuteAsync(
        OperationInvocation invocation,
        CancellationToken cancellationToken)
    {
        string windowId = invocation.Arguments.GetProperty("windowId").GetString()!;
        string side = invocation.Arguments.GetProperty("side").GetString()!;
        WindowActionResult result = await provider.SnapAsync(
            windowId, side, cancellationToken).ConfigureAwait(false);
        return result.Succeeded && result.Verified && result.Window is not null
            ? OperationOutcome.Success(WindowControlResultJson.Unchanged(WindowControlResultJson.Serialize(
                result.Window, side, result.LargerThanRequested), result.AlreadyReached))
            // Auditoría del Core (w8): with the window as read after an ambiguous placement, as the other actions.
            : WindowControlResultJson.Failure(
                result.ErrorCode ?? "window_bounds_failed", result.EffectMayHaveOccurred, result.StateAfter,
                WindowControlResultJson.Numbered(provider, windowId));
    }
}

internal static class WindowControlHandlers
{
    /// <param name="dataRoot">Where the engine's confirmation mode is kept (AppCloseHandler reads it at each close); null
    /// (the test seams) is normal mode.</param>
    public static IOperationHandler[] Create(IWindowControlProvider provider, string? dataRoot = null) =>
    [
        new AppCloseHandler(provider, dataRoot is null ? null
            : () => ConfirmationModeStore.Read(dataRoot) == ConfirmationMode.Bypass),
        new WindowActiveHandler(provider),
        new WindowActionHandler("window.focus", WindowControlAction.Focus, provider),
        new WindowActionHandler("window.maximize", WindowControlAction.Maximize, provider),
        new WindowActionHandler("window.minimize", WindowControlAction.Minimize, provider),
        new WindowMinimizeAllHandler(provider),
        new WindowCloseAllHandler(provider),
        new WindowBoundsHandler("window.move", provider),
        new WindowBoundsHandler("window.resize", provider),
        new WindowSnapHandler(provider),
        new WindowResolveHandler(provider),
        new WindowActionHandler("window.restore", WindowControlAction.Restore, provider),
    ];
}

internal static class WindowControlResultJson
{
    public static JsonElement Serialize(IReadOnlyList<WindowCandidate> windows, WindowInventoryPage? page = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WritePropertyName("windows");
            writer.WriteStartArray();
            foreach (WindowCandidate window in windows) WriteCandidate(writer, window);
            writer.WriteEndArray();
            writer.WriteNumber("count", windows.Count);
            if (page is not null)
            {
                writer.WriteNumber("limit", page.Limit);
                writer.WriteNumber("offset", page.Offset);
                writer.WriteNumber("observedCount", page.ObservedCount);
                writer.WriteBoolean("complete", page.Complete);
                if (page.Complete) writer.WriteNumber("totalCount", page.ObservedCount);
                else writer.WriteNull("totalCount");
                writer.WriteBoolean("hasMore", page.NextOffset.HasValue);
                if (page.NextOffset is int nextOffset) writer.WriteNumber("nextOffset", nextOffset);
                else writer.WriteNull("nextOffset");
                writer.WriteString("observationScope", "visible_top_level_windows");
                writer.WriteString("pageConsistency", "fresh_enumeration_per_request");
            }
            writer.WriteEndObject();
        }
        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    public static JsonElement Serialize(
        WindowCandidate window,
        string side,
        WindowRequestedSize? largerThanRequested = null)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteString("side", side);
            writer.WritePropertyName("window");
            WriteCandidate(writer, window);
            if (largerThanRequested is not null)
            {
                // M159 (DEV-I v4w I-s048): the window is flush against the asked side but
                // its own minimum is larger than the half; the half it was asked to take
                // is said beside the size it keeps, never «the half» alone.
                writer.WriteBoolean("fitsInHalf", false);
                if (window.Width > largerThanRequested.Width)
                    writer.WriteNumber("halfWidth", largerThanRequested.Width);
                if (window.Height > largerThanRequested.Height)
                    writer.WriteNumber("halfHeight", largerThanRequested.Height);
            }
            writer.WriteEndObject();
        }
        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    // P1.1(b) F024 (falsedades v11, base y candidato): «¿había algo sin guardar?» after a close or a minimize got «no, no
    // había nada sin guardar» with no read. Windows tells whether the application answered the polite close with a
    // dialog of its own (closePrompted); whether a window held unsaved changes is not readable (an application may keep
    // them for its next start or drop them without asking), and the receipt says so instead of leaving it unsaid.
    internal const string UnsavedChangesNotReadable = "not_readable";

    /// <summary>
    /// GUA6/GUA7: a close the application answered with its own dialog left its window open and the dialog waiting
    /// (stillOpen). The dialog as read right after the close: the process and the window that asked (not the windows
    /// closed before it: RVT1 G3/G4), the dialog's own window, title and buttons; each only when read.
    /// </summary>
    /// <summary>
    /// APPC4 (RVA1 N1): the close was taken and the window stayed, showing a modal dialog it draws inside itself that was not
    /// its answer to that close (window_dialog_open): that dialog as read (title and buttons), and whether it was read open
    /// before the close. Never closePrompted nor stillOpen: it is not the close's question, and nothing waits for it.
    /// </summary>
    public static void WriteDialogOpen(Utf8JsonWriter writer, WindowCloseResult? open)
    {
        writer.WriteBoolean("windowClosed", false);
        writer.WriteStartObject("dialogOpen");
        if (!string.IsNullOrWhiteSpace(open?.DialogTitle))
            writer.WriteString("title", open.DialogTitle);
        // FIX167 (RVL34 A1, GUA9): its buttons only for a dialog read open before the close (the person's own). One read only
        // after it may be the application's question about saving, and pressing in it does not wait for the person's yes (it
        // is not kept as the close's): its buttons are not told, as those of a close's dialog are not where pressing does not wait.
        if (open?.DialogOpenBefore == true)
        {
            writer.WriteStartArray("buttons");
            foreach (string button in open.DialogButtons ?? [])
                writer.WriteStringValue(button);
            writer.WriteEndArray();
            writer.WriteBoolean("openBeforeClose", true);
        }
        writer.WriteEndObject();
    }

    public static void WriteStillOpen(Utf8JsonWriter writer, WindowCloseResult? prompt)
    {
        writer.WriteBoolean("stillOpen", true);
        if (prompt?.ProcessId is not { } processId)
            return;
        writer.WriteStartObject("dialog");
        writer.WriteNumber("processId", processId);
        if (!string.IsNullOrWhiteSpace(prompt.Title))
            writer.WriteString("window", prompt.Title);
        if (prompt.Dialog != 0)
            writer.WriteNumber("handle", (long)prompt.Dialog);
        if (!string.IsNullOrWhiteSpace(prompt.DialogTitle))
            writer.WriteString("title", prompt.DialogTitle);
        if (prompt.DialogButtons is { Count: > 0 } buttons)
        {
            writer.WriteStartArray("buttons");
            foreach (string button in buttons)
                writer.WriteStringValue(button);
            writer.WriteEndArray();
            // GUAR2: which of them is the dialog's Cancel by Windows' own contract (IDCANCEL), when the provider read it.
            string? cancel = !string.IsNullOrWhiteSpace(prompt.DialogCancel) && buttons.Contains(prompt.DialogCancel)
                ? prompt.DialogCancel
                : null;
            if (cancel is not null)
                writer.WriteString("cancel", cancel);
            // GUAR2: and which of them the kernel holds for the person's yes because pressing them cannot be undone: the
            // same policy that holds that very click (RiskPolicy.CannotBeUndone), never read here from words.
            string[] undone = [.. buttons.Where(button => button != cancel && RiskPolicy.CannotBeUndone(
                "input.visible.click", ClickOn(button)))];
            if (undone.Length > 0)
            {
                writer.WriteStartArray("cannotBeUndone");
                foreach (string button in undone)
                    writer.WriteStringValue(button);
                writer.WriteEndArray();
            }

            // SEG11 (b') (VIVS3, Paint: to «sí» the 4B proposed «No guardar»; banco SEG11, «cierra Paint → sí → sí» 0 → 10 of
            // 10 «Guardar»): the button Enter presses, as the provider read it (the default style, or the keyboard focus); only here, as data: not in the mind's note (SEG10:
            // read as what to do, and said done) nor in a click's dialogWaiting (SEG11: «ya no está esperando» to «no»).
            if (prompt.DialogDefault is { } byDefault && buttons.Contains(byDefault))
                writer.WriteString("default", byDefault);
        }

        writer.WriteEndObject();
    }

    // GUAR2: the arguments of a click on this label, as the policy reads a click.
    private static JsonElement ClickOn(string label)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("label", label);
            writer.WriteEndObject();
        }

        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    public static void WriteClosedWithoutPrompt(Utf8JsonWriter writer)
    {
        if (!Baxy.Providers.Windows.Infrastructure.ModelAids.On(Baxy.Providers.Windows.Infrastructure.ModelAids.UnsavedNotRead))
            return;
        writer.WriteBoolean("closePrompted", false);
        writer.WriteString("unsavedChanges", UnsavedChangesNotReadable);
    }

    // The same for a minimized window: it is still open as it was, and whether it holds unsaved changes is not read.
    public static JsonElement UnsavedNotRead(JsonElement result, bool minimized)
    {
        if (!minimized
            || !Baxy.Providers.Windows.Infrastructure.ModelAids.On(Baxy.Providers.Windows.Infrastructure.ModelAids.UnsavedNotRead))
            return result;
        var receipt = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(result.GetRawText())!;
        receipt["unsavedChanges"] = UnsavedChangesNotReadable;
        using JsonDocument document = JsonDocument.Parse(receipt.ToJsonString());
        return document.RootElement.Clone();
    }

    internal const string UnchangedNext = "it already was so before this call: it is as asked, and this call changed "
        + "nothing";

    // Ronda final: the window already was as asked and nothing was sent: the model reads changed:false.
    public static JsonElement Unchanged(JsonElement result, bool alreadyReached)
    {
        if (!alreadyReached)
            return result;
        var unchanged = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(result.GetRawText())!;
        unchanged["changed"] = false;
        // BAXY Renew cu (C13 en el PC): «changed false» was read as a failure («Word no se pudo poner a la derecha»).
        // Auditoría de falsedades: «done» is the answer to «¿ya lo hiciste?» as something this call did; it is the
        // window's state from before the call, already the one asked.
        unchanged["next"] = UnchangedNext;
        using JsonDocument document = JsonDocument.Parse(unchanged.ToJsonString());
        return document.RootElement.Clone();
    }

    // Auditoría de falsedades (F001, nb-t2-C s0): a windowId is used up by the window action it is given to (the action
    // gives back a new one) and ends after 5 minutes. A window.focus with the id of an earlier focus failed
    // invalid_or_expired_window_id with Steam still open, and BAXY told «la ventana se cerró». The failure says what
    // the code means and that the window itself was neither touched nor read; the code stays.
    internal const string SpentWindowIdNext = "nothing was done to the window: this windowId cannot be used again (each "
        + "window action uses up the windowId it is given and gives back a new one, and any windowId ends after 5 "
        + "minutes); the window itself was not looked at, so whether it is still open is not known: window_resolve "
        + "gives its windowId now if it is";

    /// <summary>
    /// Banco de entorno del NB (U43 3 of 3, R01, U44: window.focus {windowId: "264146"}, the number a look gives a window,
    /// failed invalid_or_expired_window_id every time, and the next said the id was «used up»). A windowId is the «win_…»
    /// text window_resolve, window_active and app_open give; a number is a window's number from a look. When that number
    /// is a window open now, its process is known (<see cref="IWindowControlProvider.NumberedWindowProcess"/>).
    /// </summary>
    internal sealed record NumberedWindow(string Number, string Process);

    internal static NumberedWindow? Numbered(IWindowControlProvider provider, string windowId) =>
        provider.NumberedWindowProcess(windowId) is { Length: > 0 } process ? new(windowId.Trim(), process) : null;

    // The next of a window number given as a windowId: the window_resolve call that gives that window's windowId first
    // (encargo 28: a next that leads with the call is followed).
    internal static string NumberedWindowNext(NumberedWindow numbered) =>
        $"{WireNames.Call("window.resolve", new() { ["process"] = numbered.Process })} gives the windowId of each "
        + $"window of {numbered.Process}; nothing was done to the window: «{numbered.Number}» is the number of a window "
        + "from a look (input_visible_controls), not a windowId, which is the «win_…» text window_resolve, window_active "
        + "or app_open give";

    public static OperationOutcome? SpentWindowId(string errorCode, NumberedWindow? numbered = null)
    {
        if (errorCode != WindowControlErrorCodes.InvalidOrExpiredWindowId)
            return null;
        string? next = numbered is not null
            && Baxy.Providers.Windows.Infrastructure.ModelAids.On(Baxy.Providers.Windows.Infrastructure.ModelAids.WindowNumberNext)
                ? NumberedWindowNext(numbered)
                : Baxy.Providers.Windows.Infrastructure.ModelAids.On(Baxy.Providers.Windows.Infrastructure.ModelAids.WindowIdSpent)
                    ? SpentWindowIdNext
                    : null;
        if (next is null)
            return null;
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("next", next);
            writer.WriteEndObject();
        }
        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return OperationOutcome.Failure(errorCode, document.RootElement.Clone());
    }

    // Renew al máximo (8.3): an ambiguous failure (the act reached the window and its verification did not hold)
    // carries the window as the provider's one read found it after, so the mind can say how it stayed instead of a
    // bare «could not». Still a failure with its code and uncertainty; without that read, the bare failure.
    public static OperationOutcome Failure(
        string errorCode, bool effectMayHaveOccurred, WindowStateAfter? stateAfter, NumberedWindow? numbered = null)
    {
        if (SpentWindowId(errorCode, numbered) is { } spent)
            return spent;
        if (!effectMayHaveOccurred || stateAfter is null)
            return OperationOutcome.Failure(errorCode, effectMayHaveOccurred: effectMayHaveOccurred);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("stateAfter");
            writer.WriteBoolean("present", stateAfter.Present);
            writer.WriteBoolean("hidden", stateAfter.Hidden);
            // A window gone, or hidden, has no state nor bounds read: only what the read gave is said.
            if (stateAfter.State is not null) writer.WriteString("state", stateAfter.State);
            if (stateAfter.Foreground is bool foreground) writer.WriteBoolean("foreground", foreground);
            if (stateAfter.X is int x) writer.WriteNumber("x", x);
            if (stateAfter.Y is int y) writer.WriteNumber("y", y);
            if (stateAfter.Width is int width) writer.WriteNumber("width", width);
            if (stateAfter.Height is int height) writer.WriteNumber("height", height);
            writer.WriteBoolean("requestedStateReached", stateAfter.RequestedStateReached);
            writer.WriteString("authority", stateAfter.Authority);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return OperationOutcome.Failure(errorCode, document.RootElement.Clone(), effectMayHaveOccurred: true);
    }

    public static JsonElement Serialize(WindowCandidate window)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WritePropertyName("window");
            WriteCandidate(writer, window);
            writer.WriteEndObject();
        }
        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    // CONS1: windows as a field of another result (the status of an application that names them), the same rows window.resolve gives.
    internal static void WriteCandidates(Utf8JsonWriter writer, string property, IReadOnlyList<WindowCandidate> windows)
    {
        writer.WritePropertyName(property);
        writer.WriteStartArray();
        foreach (WindowCandidate window in windows) WriteCandidate(writer, window);
        writer.WriteEndArray();
    }

    private static void WriteCandidate(Utf8JsonWriter writer, WindowCandidate window)
    {
        writer.WriteStartObject();
        writer.WriteString("windowId", window.WindowId);
        writer.WriteNumber("processId", window.ProcessId);
        writer.WriteString("processName", window.ProcessName);
        if (window.Title is not null)
            writer.WriteString("title", window.Title);
        writer.WriteString("state", window.State);
        writer.WriteBoolean("foreground", window.Foreground);
        writer.WriteNumber("x", window.X);
        writer.WriteNumber("y", window.Y);
        writer.WriteNumber("width", window.Width);
        writer.WriteNumber("height", window.Height);
        if (window.Owned)
            writer.WriteBoolean("owned", true);
        if (window.ZOrder is int zOrder)
            writer.WriteNumber("zOrder", zOrder);
        if (window.Topmost)
            writer.WriteBoolean("topmost", true);
        if (window.OpenedByBaxy is bool opened)
            writer.WriteBoolean("openedByBaxy", opened);
        if (window.WorkAreaWidth is int workWidth && window.WorkAreaHeight is int workHeight)
        {
            writer.WriteNumber("workAreaWidth", workWidth);
            writer.WriteNumber("workAreaHeight", workHeight);
        }
        writer.WriteEndObject();
    }
}
