using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Baxy.Kernel.Operations;

namespace Baxy.Providers.Windows.External;

/// <summary>
/// The Windows adapters of the external tools (apps, media, web, files, devices, accounts): each call goes to the
/// adapters that claim its operation, in order, until one verifies it or crosses its effect; a failure before any
/// effect lets the next one try, and the last failure that read something is the answer.
/// </summary>
public sealed class WindowsExternalCapabilityProvider : IExternalCapabilityProvider, IDisposable
{
    private readonly IExternalOperationAdapter[] _adapters;
    private readonly IForegroundLease? _missionFront;
    private readonly Func<string, JsonElement, bool>? _actRefused;
    // FT/proveedores goal (live W1, 2026-10-19): the program of the window an act was refused for; the refusal named
    // none, and the model told «la ventana de Word está protegida» when a terminal was in front. Null in the test seams.
    private Func<string, JsonElement, string?>? _refusedProcess;
    private Func<string, JsonElement, string?>? _elevatedAct;
    // Holdout v6 V6E016: the desktop's windows an act may reach, as a refusal lists them. Null in the test seams.
    private Func<IReadOnlyList<OpenWindow>>? _openWindows;
    private readonly IOpenedApplicationKeyboard? _openedKeyboard;
    private readonly Func<OpenedKeyboardWindow?>? _surfaceBelowProduct;
    // Encargo A9: the person's window a copy, a select-all or (A11) a paste with no window goes to
    // (SurfaceForFrontKeys). Null in the test seams that give none.
    private readonly Func<OpenedKeyboardWindow?>? _surfaceForFrontKeys;
    // Feria (writing with no window): the program of the window in front, named apart from the refused one. Null in the
    // test seams.
    private Func<string?>? _frontProcess;
    // WIN4: the window the conversation works with and the windows a text or a key with no window may reach. Null in
    // the test seams that give none (the act goes to the front, as before).
    private KeyboardWindowFacts? _keyboardWindows;
    private int _disposed;

    /// <summary>
    /// How media.status names the YouTube tab of BAXY's browser, and so the one sourceApp with which media.control
    /// reaches that tab (<see cref="WebBrowserAdapter"/> drives it through CDP, by a script in the page); with any other
    /// session named, the tab's adapter refuses it before any effect.
    /// </summary>
    public const string YouTubeTabMediaSource = "BAXY YouTube (Edge)";

    public WindowsExternalCapabilityProvider()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BAXY",
            "1"))
    {
    }

    public WindowsExternalCapabilityProvider(string dataRoot)
        : this(CreateDefaultAdapters(dataRoot), ForegroundLease.Shared, ActOnProtectedWindow,
            OpenedApplicationKeyboard.Product, SurfaceBelowProduct, SurfaceForFrontKeys)
    {
        _refusedProcess = RefusedProcess;
        _frontProcess = static () => ProgramOf(VisibleControlSurface.FrontWindow());
        _openWindows = OpenWindows;
        _keyboardWindows = ProductKeyboardWindows;
        _elevatedAct = static (operation, arguments) => ElevatedActCode(operation, ActTarget(operation, arguments),
            static window => unchecked((int)VisibleControlSurface.ProcessOf(window)), VisibleControlSurface.RunsAboveUs,
            VisibleControlSurface.Elevated, VisibleControlSurface.FrontWindow());
    }

    private static IExternalOperationAdapter[] CreateDefaultAdapters(string dataRoot)
    {
        string root = Path.GetFullPath(dataRoot);
        var browserSessionContext = new CdpBrowserSessionContext();
        // input.scroll by «index» scrolls a control of the last computer-use view; input.text.type by «index» writes
        // into a field of it.
        // TZ-DC2 (z3 t1-c09 «mandale a Nube77 por discord…»): one UI Automation worker for the Core, started by its
        // prewarm. The messaging clients' probe had its own, started by each Core's first search, which read nothing
        // until it was up: that search clicked its first row after fixed waits and the recipient's chat never opened.
        var uia = new UiaWorkerHost();
        var visibleControls = new WindowsVisibleControlAdapter(uia)
        {
            RefusesSettingsSwitches = WindowsVisibleControlAdapter.InBypass(root),
        };
        // Ronda 20 P2 (t-drag-2): the pause detector starts with the provider, off the caller's thread and without
        // waiting for it (its own wait for Raw Input happens there), so the first look of a mission already knows the
        // window the person works in. Started lazily at that look, it knew nothing that came before.
        _ = Task.Run(() => WindowsUserInputPause.Shared);
        // Renew al máximo (rendimiento): filesystem.folder.open's and the Calculator's scripts run in this worker, already
        // started by the prewarm, instead of a PowerShell started cold for each call.
        var desktopInteraction = new WindowsDesktopInteractionAdapter(visibleControls) { Scripts = uia };
        // A search burst (goal v3 point 0, fix 3) types its destination as input.text.type does, bound to the window.
        visibleControls.TypeInWindow = (window, text, token) => desktopInteraction.InvokeAsync(
            "input.text.type",
            ExternalJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteString("text", text);
                writer.WriteNumber("window", (long)window);
                writer.WriteEndObject();
            }),
            token);
        return [
            new DesktopMessagingAdapter(new UiaClientInteractionProbe(uia)),
            new WindowsMicrophoneAdapter(),
            new WindowsAudioAdjustmentAdapter(),
            new WindowsAppVolumeAdapter(),
            new WindowsAppVolumeSetAdapter(),
            new WindowsAppMuteAdapter(),
            new WindowsMediaSessionAdapter(),
            // 2026-09-22 (owner's turn 148): the YouTube tab this session plays answers
            // media.control/media.status after SMTC, so a request to stop the song stops what was
            // just played. The Spotify client is controlled through its SMTC session.
            new WebBrowserAdapter(root, browserSessionContext),
            new SpotifyDesktopAdapter(),
            new SteamLocalAdapter(visibleControls),
            new WindowsGameInstallationAdapter(),
            new WindowsDeviceControlAdapter(
                root,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments, Environment.SpecialFolderOption.DoNotVerify), "BAXY"))
            {
                Scripts = uia,
            },
            new WindowsDisplayModeAdapter(),
            new WindowsMonitorAdapter(root),
            new WindowsAudioDeviceAdapter(),
            new WingetPackageAdapter(),
            new ShellCommandAdapter(),
            new WindowsFileToolsAdapter(),
            new PresentationDocumentAdapter(),
            new ExplorerFolderAdapter(),
            desktopInteraction,
            visibleControls,
            new WindowsScrollAdapter(visibleControls) { ActRefused = VisibleControlSurface.ActRefused },
            new WindowsKnownFileAdapter(),
            new WindowsSandboxNamedFileAdapter(root),
            new WindowsKnownBackupAdapter(root),
            new WindowsScheduledNotificationAdapter(root),
            new WindowsApplicationCrashDiagnosticAdapter(),
            new WindowsPowerTransitionAdapter(),
            new WindowsProcessTerminationAdapter(),
            new WindowsRecycleBinAdapter(),
            new CaptureVisionAdapter(Path.Combine(root, "captures")) { ShownText = visibleControls.ShownTextBoxesAsync },
            new NamedBrowserAdapter(root, browserSessionContext),
            new MetNorwayWeatherAdapter(root),
            new MicrosoftAccountAdapter(),
            new OfficeFormatAdapter(),
        ];
    }

    /// <param name="missionFront">The lease that brings a mission's window to the front before its act
    /// (<see cref="IForegroundLease.TakeForMissionAsync"/>); null (the test seams that name none) brings nothing.</param>
    /// <param name="actRefused">Whether an act would reach a window it never may (<see cref="ActOnProtectedWindow"/>);
    /// null (the test seams, whose adapters reach no window) refuses nothing.</param>
    /// <param name="openedKeyboard">The window of the application app.open just opened that a keyboard act with no
    /// window goes to (<see cref="OpenedApplicationKeyboard"/>); null (the test seams) sends it to the front, as before.</param>
    /// <param name="surfaceBelowProduct">The person's window a text with no window goes to when BAXY's own is in
    /// front (<see cref="SurfaceBelowProduct"/>); null (the test seams) sends it to the front, as before.</param>
    /// <param name="surfaceForFrontKeys">The person's window a copy, a select-all or a paste with no window goes to
    /// when the desktop or BAXY's own window is in front (<see cref="SurfaceForFrontKeys"/>); null (the test seams)
    /// acts on the front, as before.</param>
    internal WindowsExternalCapabilityProvider(
        IExternalOperationAdapter[] adapters,
        IForegroundLease? missionFront = null,
        Func<string, JsonElement, bool>? actRefused = null,
        IOpenedApplicationKeyboard? openedKeyboard = null,
        Func<OpenedKeyboardWindow?>? surfaceBelowProduct = null,
        Func<OpenedKeyboardWindow?>? surfaceForFrontKeys = null)
    {
        _adapters = adapters ?? throw new ArgumentNullException(nameof(adapters));
        _missionFront = missionFront;
        _actRefused = actRefused;
        _openedKeyboard = openedKeyboard;
        _surfaceBelowProduct = surfaceBelowProduct;
        _surfaceForFrontKeys = surfaceForFrontKeys;
    }

    /// <summary>
    /// FT/proveedores goal (E6): the keyboard acts that, with no window named, go to the window in front (a key, a text,
    /// a select-all, a copy, a paste).
    /// </summary>
    internal static bool IsKeyboardAct(string operation, JsonElement arguments) => operation switch
    {
        // Review of E6: a select-all, a copy or a paste takes no window, and its helper acts on whatever is in front
        // when it runs: sent «to» the opened application it could land on another window with that one's name in the
        // receipt, so those three keep acting on the front, as before.
        "input.text.type" => true,
        // A key of the system's rather than of a window's (switching windows, the Start menu, the Task Manager) is
        // what it is from whatever window is in front: bringing the opened application up first would change it.
        "input.key.press" => !(arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("key", out JsonElement key) && key.ValueKind == JsonValueKind.String
            && key.GetString() is "alt_tab" or "win" or "ctrl_shift_escape"),
        _ => false,
    };

    /// <summary>
    /// FT/proveedores goal (E6): the act names no window (none, or null). A window named but invalid is left to the
    /// adapter, which refuses it; it is never replaced.
    /// </summary>
    internal static bool NamesNoWindow(JsonElement arguments) =>
        arguments.ValueKind != JsonValueKind.Object
        || !arguments.TryGetProperty("window", out JsonElement window)
        || window.ValueKind == JsonValueKind.Null;

    /// <summary>
    /// FT/proveedores goal (E6): the arguments with <c>window</c> set to <paramref name="window"/> (every other
    /// property kept as it came).
    /// </summary>
    internal static JsonElement WithWindow(JsonElement arguments, nint window) => ExternalJson.Create(writer =>
    {
        writer.WriteStartObject();
        if (arguments.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in arguments.EnumerateObject())
            {
                if (property.NameEquals("window"))
                    continue;
                property.WriteTo(writer);
            }
        }

        writer.WriteNumber("window", (long)window);
        // Review of E6: a text sent to the opened application is read back as one with no window (F004), never told
        // verified on the keys Windows accepted alone.
        writer.WriteBoolean(OpenedApplicationArgument, true);
        writer.WriteEndObject();
    });

    /// <summary>The argument the provider adds to an act it sent to the opened application (never the model's).</summary>
    internal const string OpenedApplicationArgument = "openedApplication";

    /// <summary>
    /// FT/proveedores goal (E6): the receipt of a keyboard act sent to the opened application's window says so: the
    /// window it was sent to (<c>openedWindow</c>, its title) and why (<c>windowFrom</c>: <c>opened_application</c>),
    /// whatever came of it (a refusal before any key included).
    /// </summary>
    private static ExternalCapabilityReceipt FromOpened(ExternalCapabilityReceipt receipt, OpenedKeyboardWindow opened) =>
        receipt with
        {
            Result = ExternalJson.Extended(receipt.Result, writer =>
            {
                writer.WriteString("windowFrom", "opened_application");
                writer.WriteNumber("openedWindow", (long)opened.Window);
                writer.WriteString("openedWindowTitle", opened.Title);
            }),
        };

    /// <summary>
    /// Feria (writing with no window): the receipt of a text sent to the person's window below BAXY's own says
    /// so: the window it was sent to (<c>surfaceWindow</c>, its title) and why (<c>windowFrom</c>: <c>persons_surface</c>),
    /// whatever came of it (a refusal before any key included).
    /// </summary>
    private static ExternalCapabilityReceipt FromSurface(ExternalCapabilityReceipt receipt, OpenedKeyboardWindow surface) =>
        receipt with
        {
            Result = ExternalJson.Extended(receipt.Result, writer =>
            {
                writer.WriteString("windowFrom", "persons_surface");
                writer.WriteNumber("surfaceWindow", (long)surface.Window);
                writer.WriteString("surfaceWindowTitle", surface.Title);
            }),
        };

    // The product's window below BAXY's own (VisibleControlSurface.SurfaceBelowProduct), with its title.
    private static OpenedKeyboardWindow? SurfaceBelowProduct() =>
        VisibleControlSurface.SurfaceBelowProduct(VisibleControlSurface.FrontWindow()) is var window and not 0
            ? new OpenedKeyboardWindow(window, VisibleControlSurface.WindowTitle(window))
            : null;

    // Encargo A9: the person's window a copy or a select-all goes to with the desktop or BAXY's own in front
    // (VisibleControlSurface.SurfaceForFrontKeys), with its title.
    private static OpenedKeyboardWindow? SurfaceForFrontKeys() =>
        VisibleControlSurface.SurfaceForFrontKeys(VisibleControlSurface.FrontWindow()) is var window and not 0
            ? new OpenedKeyboardWindow(window, VisibleControlSurface.WindowTitle(window))
            : null;

    /// <summary>
    /// The mission's window an act names (its «window» argument: the catalog gives it only to the acts of a computer-use
    /// mission, the hwnd of the view the act was decided on), or 0.
    /// </summary>
    internal static nint MissionWindow(JsonElement arguments) =>
        arguments.ValueKind == JsonValueKind.Object
        && arguments.TryGetProperty("window", out JsonElement window)
        && window.ValueKind == JsonValueKind.Number
        && window.TryGetInt64(out long hwnd) && hwnd > 0
            ? checked((nint)hwnd)
            : 0;

    /// <summary>
    /// CU4 (auditoría final 2): a click, a key, a text, a wheel turn or a clipboard keystroke would reach a developer's
    /// or BAXY's own window that no look named (<see cref="VisibleControlSurface.ActRefused"/>).
    /// </summary>
    private static string? RefusedProcess(string operation, JsonElement arguments) =>
        ProgramOf(ActTarget(operation, arguments));

    // The program (process name) of a window; null when it is none or its process is gone.
    private static string? ProgramOf(nint window)
    {
        uint processId = window == 0 ? 0 : VisibleControlSurface.ProcessOf(window);
        if (processId == 0)
            return null;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(unchecked((int)processId));
            return process.ProcessName;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    // A test seam's way to name the refused window's program (the product's reads the window's process).
    internal Func<string, JsonElement, string?>? RefusedProcessOf
    {
        set => _refusedProcess = value;
    }

    // A test seam's way to name the program in front (the product's reads the front window's process).
    internal Func<string?>? FrontProcessOf
    {
        set => _frontProcess = value;
    }

    // A test seam's way to list the desktop's windows an act may reach (the product's reads them, OpenWindows).
    internal Func<IReadOnlyList<OpenWindow>>? OpenWindowsOf
    {
        set => _openWindows = value;
    }

    /// <summary>
    /// Holdout v6 V6E016 («en el bloc de notas que está abierto escribe: …», both seeds): the text went with no window to
    /// the developer's editor in front, was refused, and the reply ended there although the refusal named the look that
    /// gives the Notepad's number. The desktop's root windows an act may reach, top of the Z order first, each as a look
    /// names it («title» (process, window N)), N being what the act takes as window.
    /// </summary>
    private static IReadOnlyList<OpenWindow> OpenWindows() =>
        [.. VisibleControlSurface.RootWindowsNow(0).Windows
            .Where(window => !VisibleControlSurface.ActRefused(window.Window))
            .Select(window => new OpenWindow(VisibleControlSurface.WindowTitle(window.Window),
                VisibleControlSurface.ViewProcess(window.Window).ProcessName, (long)window.Window))];

    /// <summary>
    /// WIN4: what the provider reads of the windows a text or a key with no window may reach: the window the conversation
    /// works with, the one in front, whether an act on a window is refused (<see cref="VisibleControlSurface.ActRefused"/>),
    /// whether it is a console a name opened to acts (<see cref="VisibleControlSurface.NamedConsole"/>), how a result
    /// names a window, and whether any console was named yet (pure).
    /// </summary>
    internal sealed record KeyboardWindowFacts(
        ConversationWindow Conversation,
        Func<nint> Front,
        Func<nint, bool> Refused,
        Func<nint, bool> NamedConsole,
        Func<nint, string> Shown,
        Func<bool> AnyNamedConsole);

    // The product's: the shared conversation window and the desktop as VisibleControlSurface reads it.
    private static KeyboardWindowFacts ProductKeyboardWindows { get; } = new(
        ConversationWindow.Shared,
        VisibleControlSurface.FrontWindow,
        VisibleControlSurface.ActRefused,
        VisibleControlSurface.NamedConsole,
        static window => new OpenWindow(VisibleControlSurface.WindowTitle(window),
            VisibleControlSurface.ViewProcess(window).ProcessName, (long)window).Shown,
        static () => VisibleControlSurface.AnyNamedProtected);

    // A test seam's way to give the windows a text or a key with no window may reach (the product's reads the desktop).
    internal KeyboardWindowFacts? KeyboardWindows
    {
        set => _keyboardWindows = value;
    }

    /// <summary>A desktop window an act may reach: its title, its program and its number (what the act takes as window).</summary>
    internal readonly record struct OpenWindow(string Title, string Process, long Number)
    {
        /// <summary>As a look names it: «title» (process, window N).</summary>
        public string Shown => $"«{Title}» ({Process}, window {Number})";
    }

    // A test seam's way to say a keyboard act's window runs above BAXY (the product's reads its process token).
    internal Func<string, JsonElement, string?>? ElevatedActOf
    {
        set => _elevatedAct = value;
    }

    /// <summary>
    /// Renew al máximo (w8): Windows drops the keys, the wheel and the messages BAXY sends to a window of a process that
    /// runs as administrator (UIPI) while SendInput still counts every event as taken, so a key or a text into it came
    /// back verified with nothing done. Only the click refused it (WindowsVisibleControlAdapter, «window_elevated»); every
    /// keyboard, wheel and clipboard act is refused the same way, before anything is sent: «window_elevated», or
    /// «window_elevation_unread» when the process's token could not be read. The click keeps its own refusal.
    /// </summary>
    internal static string? ElevatedActCode(
        string operation, nint target, Func<nint, int> processOf, Func<int, bool> runsAboveUs, Func<int, bool?> elevated,
        nint front = 0)
    {
        if (target == 0 || operation is not ("input.key.press" or "input.text.type" or "input.scroll"
            or "input.select.all" or "clipboard.copy" or "clipboard.paste" or "input.keyboard.layout"
            or "input.pointer.control"))
            return null;
        // The pointer's click lands under the cursor, and was told sent by the count of its events: with the window under
        // it or the one in front above BAXY that count proves nothing (MS docs of SendInput). Only the pointer has two.
        foreach (nint window in operation == "input.pointer.control" && front != 0 ? [target, front] : new[] { target })
        {
            int processId = processOf(window);
            if (processId > 0 && runsAboveUs(processId))
            {
                return elevated(processId) is null
                    ? WindowsVisibleControlAdapter.WindowElevationUnread
                    : WindowsVisibleControlAdapter.WindowElevated;
            }
        }

        return null;
    }

    internal static bool ActOnProtectedWindow(string operation, JsonElement arguments) =>
        ActTarget(operation, arguments) is var target and not 0 && VisibleControlSurface.ActRefused(target);

    /// <summary>
    /// The window an input act reaches: the window it names, else the one in front (the pointer's click and wheel, the
    /// window under the pointer); 0 for an operation that is no input act.
    /// </summary>
    private static nint ActTarget(string operation, JsonElement arguments) => operation switch
    {
        "input.visible.click" or "input.key.press" or "input.text.type" or "input.scroll" or "input.select.all"
            or "clipboard.copy" or "clipboard.paste" or "input.keyboard.layout" =>
            MissionWindow(arguments) is var window and not 0 ? window : VisibleControlSurface.FrontWindow(),
        "input.pointer.control" when arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("action", out JsonElement action)
            && action.GetString() is "click" or "scroll_down" => VisibleControlSurface.PointerWindow(),
        _ => 0,
    };

    // The acts of ActTarget that take a window (the catalog's «window»).
    private static bool TakesAWindow(string operation) =>
        operation is "input.visible.click" or "input.key.press" or "input.text.type" or "input.scroll";

    // Holdout v5 (V5E066): an input_text_type with no window refused at a protected window in front was told app_open
    // (another Notepad) or window_focus (an id no call had given), never the look by name that gives the open window's
    // number. The acts of ActTarget that take a window (the catalog's «window») name that look first; the others (a
    // paste, Ctrl+A, a copy) take none, and keep the opening or the front.
    // Holdout v6 V6E016: with the windows an act may reach listed beside it, the step is done again with the number of
    // the one meant, and only a window not listed is looked at by its name first.
    // Práctica V5E066 (junto s0 and s1): with the windows listed and the step to do again only described, the reply
    // ended at the refusal both times, once asking the person for the window's number. The call is written out: the
    // same arguments and the window set to the number of the one meant.
    // Revisión w11-rev4: the first listed is the top one, not the one meant when another application is above it (the
    // text went to a chat); a number is written only when one window is listed, and never a title, which any page or
    // document sets: titles stay in windows.
    private static string ProtectedNext(
        string operation, string program, bool named, bool listed, long? only, JsonElement arguments)
    {
        string refused = $"nothing was sent: the window it would go to belongs to {program}, where BAXY does not act";
        if (!TakesAWindow(operation))
            return refused + "; BAXY itself can open the application it meant (app_open) or bring its window to the front "
                + "(window_focus) and then do this step again there";
        string step = WireNames.Of(operation);
        return refused + (named ? "" : $"; {step} with no window named acts on the window in front")
            + (listed
                ? $"; the windows open that BAXY may act in are in windows (top first), each with its number: to do this "
                    + $"step in one of them, call {step} again with {CallArguments(arguments)} and window set to the number "
                    + $"of the one meant{(only is { } number ? $" (window {number}, the only one listed)" : "")}; the numbers "
                    + "are in windows: the person is "
                    + "not asked for one; a window not listed"
                : "; the window of another application that is open")
            + " is reached by looking at it by its name "
            + "(input_visible_controls with application), whose result gives that window's number, and doing this step "
            + $"again as {step} with window set to that number; an application that is not open is opened first (app_open)";
    }

    // The longest the arguments of a refused call are written again in its next; longer, «the same arguments».
    private const int CallArgumentsMaxChars = 240;

    private static readonly JsonWriterOptions AsWritten = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // A refused call's own arguments as a next writes them («text "comprar velas"»), without its window (the next sets
    // it), the index of a control or field (a look at another window gave it) nor the provider's own mark of the
    // opened application.
    private static string CallArguments(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            return "the same arguments";
        var written = new List<string>();
        foreach (JsonProperty argument in arguments.EnumerateObject())
        {
            if (argument.NameEquals("window") || argument.NameEquals("index") || argument.NameEquals(OpenedApplicationArgument)
                || argument.Value.ValueKind == JsonValueKind.Null)
                continue;
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer, AsWritten))
            {
                if (argument.Value.ValueKind == JsonValueKind.String)
                    writer.WriteStringValue(argument.Value.GetString());
                else
                    argument.Value.WriteTo(writer);
            }

            written.Add($"{argument.Name} {System.Text.Encoding.UTF8.GetString(buffer.ToArray())}");
        }

        string call = string.Join(" and ", written);
        return call.Length is 0 or > CallArgumentsMaxChars ? "the same arguments" : call;
    }

    public InstalledGameCatalogSnapshot GetInstalledGameCatalogSnapshot()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        try
        {
            SteamLocalAdapter? steam = _adapters.OfType<SteamLocalAdapter>().SingleOrDefault();
            return steam?.GetCatalogSnapshot()
                ?? new InstalledGameCatalogSnapshot(
                    Verified: false,
                    Complete: false,
                    Array.Empty<InstalledGameCatalogEntry>());
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException or InvalidOperationException)
        {
            return new InstalledGameCatalogSnapshot(
                Verified: false,
                Complete: false,
                Array.Empty<InstalledGameCatalogEntry>());
        }
    }

    /// <summary>
    /// GUA6: the buttons a dialog shows, read by UI Automation (the look's worker); empty when no look adapter is here or
    /// it could not read them. The window provider asks it for a dialog whose buttons are no windows of their own.
    /// </summary>
    public async ValueTask<IReadOnlyList<string>> DialogButtonsAsync(nint dialog, CancellationToken cancellationToken)
    {
        foreach (WindowsVisibleControlAdapter adapter in _adapters.OfType<WindowsVisibleControlAdapter>())
            return await adapter.DialogButtonsAsync(dialog, cancellationToken).ConfigureAwait(false);
        return [];
    }

    /// <summary>
    /// APPC2: the modal dialogs a window draws inside itself, with no window of their own, read by UI Automation (the
    /// look's worker); null when no look adapter is here or it could not read the window.
    /// </summary>
    public async ValueTask<IReadOnlyList<Windows.InnerDialog>?> InnerDialogsAsync(nint window, CancellationToken cancellationToken)
    {
        foreach (WindowsVisibleControlAdapter adapter in _adapters.OfType<WindowsVisibleControlAdapter>())
        {
            try
            {
                return await adapter.InnerDialogsAsync(window, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or JsonException or IOException
                                                  or TimeoutException)
            {
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Starts in the background what the first computer-use view would otherwise wait for: the UI Automation worker
    /// (a PowerShell with its UI Automation assemblies, about a second) and its first look
    /// (<see cref="WindowsVisibleControlAdapter.PrewarmAsync"/>). Never blocks the caller; a start that fails
    /// leaves the first view to start it, as before.
    /// </summary>
    /// <summary>
    /// Ajuste c3 (smoke of 31-10): a look by an application's name that no window's own facts give asks the installed
    /// applications, with the same catalog app.open and window.resolve use (<paramref name="applications"/>, the Core's
    /// one, so the catalog is read once).
    /// </summary>
    public void ResolveApplicationsWith(Applications.WindowsInstalledApplicationOpenProvider applications)
    {
        ArgumentNullException.ThrowIfNull(applications);
        foreach (WindowsVisibleControlAdapter adapter in _adapters.OfType<WindowsVisibleControlAdapter>())
        {
            adapter.InstalledExecutables = applications.RunningExecutablesAsync;
            adapter.InstalledName = applications.NamesInstalledApplicationAsync;
        }
    }

    /// <summary>
    /// DIAX11 (privacidad), at the core's start: the own Edge profile a 1.5.x BAXY left signed in with the person's
    /// account is closed and discarded, once (<see cref="OwnBrowserProfile.DiscardSignedInProfiles"/>); how many. Null
    /// when the shared profiles are not this data root's to check (<see cref="OwnBrowserProfile.SharedRootOwnedBy"/>:
    /// they are the installed BAXY's). Nothing here may stop the start: a profile that could not be discarded is tried
    /// again at the next one.
    /// </summary>
    public static int? DiscardOwnBrowserProfilesWithAnAccount(string dataRoot) =>
        DiscardOwnBrowserProfilesWithAnAccount(dataRoot, OwnBrowserProfile.SharedRoot(dataRoot),
            OwnBrowserProfile.InstalledDataRoot(), closeBrowsers: null);

    internal static int? DiscardOwnBrowserProfilesWithAnAccount(string dataRoot, string? sharedRoot,
        string? installedDataRoot, Func<string, int>? closeBrowsers)
    {
        if (sharedRoot is null)
            return 0;
        try
        {
            return OwnBrowserProfile.SharedRootOwnedBy(dataRoot, sharedRoot, installedDataRoot) is { } root
                ? OwnBrowserProfile.DiscardSignedInProfiles(root, closeBrowsers).Count
                : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or NotSupportedException
            or System.ComponentModel.Win32Exception)
        {
            return 0;
        }
    }

    /// <summary>DIAX11: the own browsers whose profile was discarded (<see cref="DiscardOwnBrowserProfilesWithAnAccount(string)"/>)
    /// and not yet told to the person; the App says it once, then <see cref="ForgetOwnBrowserAccountNotice(string)"/>.</summary>
    public static IReadOnlyList<string> OwnBrowserAccountNotice(string dataRoot) =>
        OwnBrowserAccountNotice(dataRoot, OwnBrowserProfile.SharedRoot(dataRoot), OwnBrowserProfile.InstalledDataRoot());

    internal static IReadOnlyList<string> OwnBrowserAccountNotice(string dataRoot, string? sharedRoot,
        string? installedDataRoot) =>
        OwnBrowserProfile.SharedRootOwnedBy(dataRoot, sharedRoot, installedDataRoot) is { } root
            ? OwnBrowserProfile.ReadNotice(root)
            : [];

    /// <summary>DIAX11: the notice was told.</summary>
    public static void ForgetOwnBrowserAccountNotice(string dataRoot) =>
        ForgetOwnBrowserAccountNotice(dataRoot, OwnBrowserProfile.SharedRoot(dataRoot), OwnBrowserProfile.InstalledDataRoot());

    internal static void ForgetOwnBrowserAccountNotice(string dataRoot, string? sharedRoot, string? installedDataRoot)
    {
        if (OwnBrowserProfile.SharedRootOwnedBy(dataRoot, sharedRoot, installedDataRoot) is { } root)
            OwnBrowserProfile.ForgetNotice(root);
    }

    public void Prewarm()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        foreach (WindowsVisibleControlAdapter adapter in _adapters.OfType<WindowsVisibleControlAdapter>())
            _ = Task.Run(() => adapter.PrewarmAsync().AsTask(), CancellationToken.None);
    }

    /// <summary>
    /// Releases every adapter exactly once. A failing adapter must not strand the
    /// remaining ones: each of them can own a child process, a native handle or a
    /// socket, so the loop keeps going and reports the failures together.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<Exception>? failures = null;
        foreach (IDisposable adapter in _adapters.OfType<IDisposable>())
        {
            try
            {
                adapter.Dispose();
            }
            catch (Exception exception)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (failures is not null)
        {
            throw new AggregateException(
                "One or more external adapters could not be released.",
                failures);
        }
    }

    /// <summary>
    /// M105 (DEV-D v4a D-s047 «cuál es el nombre de la música que se está reproduciendo»): the system media session
    /// read nothing playing (<c>media_session_not_found</c>), then the YouTube tab adapter found no tab of its own and
    /// its <c>youtube_tab_not_found</c> replaced the system read, so the reply spoke only of a YouTube video. Ronda final
    /// 23 (regla 3): a system read that failed (<c>smtc_session_access_failed</c>) is kept too, never replaced by «no tab».
    /// Banco ciego c3 (C3-078): with <c>sourceApp</c> naming a desktop player, the tab's
    /// <c>media_source_app_not_youtube_tab</c> (that source is not its own) replaced the system session's answer, and the
    /// reply said the player was no YouTube player: an earlier answer is never replaced by «not mine».
    /// </summary>
    private static bool OnlyNarrowsAnEarlierRead(ExternalCapabilityReceipt? earlier, ExternalCapabilityReceipt later) =>
        (earlier is not null && later.ErrorCode == "media_source_app_not_youtube_tab")
        || (earlier?.ErrorCode is "media_session_not_found" or "smtc_session_access_failed"
            && later.ErrorCode == "youtube_tab_not_found");

    public async ValueTask<ExternalCapabilityReceipt> InvokeAsync(
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        KeyboardWindowFacts? windows = _keyboardWindows;
        // WIN4: the window an act names is the one the conversation works with from then on (refused or not: after a
        // protected_window refusal, a text or a key with no window does not fall to whatever holds the front).
        nint named = windows is not null && TakesAWindow(operation) ? MissionWindow(arguments) : 0;
        if (named != 0)
            windows?.Conversation.Note(named);
        // FT/proveedores goal (E6): a keyboard act with no window, while the application app.open just opened is not in
        // front, goes to that application's window as if it named it: the protected-window refusal judges that window,
        // the mission lease below brings it up after the person's pause or refuses (input_user_not_paused,
        // input_window_not_in_front) with nothing sent, and the adapter's named-window path sends it there or nowhere.
        // A window the act names always wins; with no fresh opening, or one of its windows in front, nothing changes.
        // WIN5 (A1 of RVQ22): only while the opening is the window the conversation works with; a window looked at,
        // named or refused (protected_window) after it is judged by the gate below, as for any other window.
        if (_openedKeyboard is not null && IsKeyboardAct(operation, arguments) && NamesNoWindow(arguments)
            && OpeningIsTheConversations(windows)
            && await _openedKeyboard.WindowAsync(cancellationToken).ConfigureAwait(false) is { } opened)
        {
            windows?.Conversation.Note(opened.Window);
            IReadOnlyCollection<nint> shownBefore = ShownBefore(windows, opened.Window);
            return FromOpened(
                Acted(windows, opened.Window, shownBefore,
                    await InvokeBoundAsync(operation, WithWindow(arguments, opened.Window), cancellationToken)
                        .ConfigureAwait(false)),
                opened);
        }

        // Feria (writing with no window): with BAXY's own window in front (the request was just written there) a text went
        // there and was refused, while a look and a click land on the person's window below it. It goes to that window as
        // if it named it, by the same lease and refusal as the opened application's. A key keeps the front: whether its
        // Enter or space needs the person's yes (a declared text field, a dialog's answer) is read before, on the front.
        bool clipboardKeys = operation is "clipboard.copy" or "input.select.all" or "clipboard.paste";
        OpenedKeyboardWindow? surface = _surfaceBelowProduct is not null && operation == "input.text.type"
            && NamesNoWindow(arguments)
                ? _surfaceBelowProduct()
                : null;
        // Encargo A9 (U27): see below; read here so that the gate judges the window the keys would reach.
        OpenedKeyboardWindow? keysSurface = _surfaceForFrontKeys is not null && clipboardKeys && NamesNoWindow(arguments)
            ? _surfaceForFrontKeys()
            : null;

        // WIN4 (VIVO31 §6.1, k4b): a text or a key with no window goes only to the window the conversation is working
        // with; any other window that would take it (the front, or the person's below BAXY's own) gets nothing.
        // WIN5 (A2 of RVQ22): a paste, a select-all or a copy with no window acts on the window in front as a text does
        // (a paste writes there, a copy reads it): the same gate.
        nint reached = 0;
        if (windows is not null && (IsKeyboardAct(operation, arguments) || clipboardKeys) && NamesNoWindow(arguments))
        {
            reached = surface?.Window ?? keysSurface?.Window ?? windows.Front();
            string? belowField = surface is not null ? "windowBelowBaxy" : keysSurface is not null ? "windowBelowFront" : null;
            if (NotTheConversationsWindow(operation, arguments, reached, belowField, windows) is { } elsewhere)
                return elsewhere;
        }

        if (surface is { } below)
        {
            IReadOnlyCollection<nint> shownBefore = ShownBefore(windows, below.Window);
            return FromSurface(
                Acted(windows, below.Window, shownBefore,
                    await InvokeBoundAsync(operation, WithWindow(arguments, below.Window), cancellationToken)
                        .ConfigureAwait(false)),
                below);
        }

        // Encargo A9 (U27): a copy or a select-all with no window acts on the window in front; with the desktop or BAXY's
        // own there, it goes to the person's window (VisibleControlSurface.SurfaceForFrontKeys), brought up by the mission
        // lease below (InvokeBoundAsync: after the person's pause, or refused with nothing sent) before its helper runs.
        // The review of E6 kept these on the front because their helper acts on whatever is in front when it runs: here
        // the lease has just put that window there. The receipt is the adapter's, which names the window the keys reached
        // as the helper read it (sentTo when nothing was copied, foregroundTitleBefore when it was). Measured (banco de
        // decisiones, A9): with windowFrom and surfaceWindowTitle added as for a text, the controls that asked for the
        // selection only selected all and copied in 5 of 30; without them, in none of 30, and U27 copied in 10 of 10.
        // Encargo A11: a paste is the same keys' helper (Ctrl+V to the focus of the window in front): with the desktop,
        // the taskbar or BAXY's own in front it pasted there (or was refused at BAXY's as protected_window, its next
        // pointing to app_open); it goes to the person's window by the same rule and lease. Its receipt stays the
        // adapter's (sentTo, readBack), which names the window the text reached.
        if (keysSurface is { } person)
        {
            IReadOnlyCollection<nint> shownBefore = ShownBefore(windows, person.Window);
            return Acted(windows, person.Window, shownBefore,
                await InvokeBoundAsync(operation, WithWindow(arguments, person.Window), cancellationToken)
                    .ConfigureAwait(false));
        }

        // WIN5 (A3): a click or a wheel turn with no window counts as an act into the conversation's window only when that
        // window holds the front before it (Acted judges it); the pointer's own click (input.pointer.control) is never
        // counted. The window and the windows of its owner already shown are read before the act (the review of WIN5).
        nint into = named != 0 ? named
            : reached != 0 ? reached
            : windows is not null && operation is "input.visible.click" or "input.scroll" && NamesNoWindow(arguments)
                ? windows.Front()
                : 0;
        IReadOnlyCollection<nint> shownAtAct = ShownBefore(windows, into);
        ExternalCapabilityReceipt receipt = await InvokeBoundAsync(operation, arguments, cancellationToken)
            .ConfigureAwait(false);
        // WIN4: the window a look showed (by its application, its title or the front) is the one the conversation works
        // with, protected or not.
        if (windows is not null && operation == "input.visible.controls" && LookedWindow(receipt) is var looked and not 0)
            windows.Conversation.Note(looked);
        return Acted(windows, into, shownAtAct, receipt);
    }

    // WIN5 (A3): the windows of the owner of window shown before an act into it (empty when it is not the conversation's).
    private static IReadOnlyCollection<nint> ShownBefore(KeyboardWindowFacts? windows, nint window) =>
        windows is null || window == 0 ? [] : windows.Conversation.ShownBefore(window);

    /// <summary>WIN5 (A3 of RVQ22): an act that may have reached <paramref name="window"/>, the conversation's, is noted
    /// (a window of the same owner that comes up just after it, and was not among <paramref name="shownBefore"/>, is that
    /// act's: Ctrl+S → Save as).</summary>
    private static ExternalCapabilityReceipt Acted(
        KeyboardWindowFacts? windows, nint window, IReadOnlyCollection<nint> shownBefore, ExternalCapabilityReceipt receipt)
    {
        if (windows is not null && window != 0
            && (receipt.EffectObserved || receipt.Verified || receipt.EffectMayHaveOccurred))
            windows.Conversation.Acted(window, shownBefore);
        return receipt;
    }

    /// <summary>WIN5 (A1 of RVQ22): the application app.open opened moments ago is the window the conversation works with
    /// (none is noted, or the one noted is the opening's): only then does a keyboard act with no window go to it.</summary>
    private bool OpeningIsTheConversations(KeyboardWindowFacts? windows) =>
        windows is null || windows.Conversation.Current() is var current && (current == 0
            || _openedKeyboard?.Holds(current) == true);

    // WIN4: the window a look's result names (window.hwnd); 0 when it names none.
    private static nint LookedWindow(ExternalCapabilityReceipt receipt) =>
        receipt.Result is { ValueKind: JsonValueKind.Object } result
        && result.TryGetProperty("window", out JsonElement window) && window.ValueKind == JsonValueKind.Object
        && window.TryGetProperty("hwnd", out JsonElement hwnd) && hwnd.ValueKind == JsonValueKind.Number
        && hwnd.TryGetInt64(out long number) && number > 0
            ? checked((nint)number)
            : 0;

    /// <summary>
    /// WIN4 (VIVO31 §6.1: «ahora escribe hola ahí» went, with Enter, into another program's terminal; k4b: after a
    /// protected_window refusal the text was sent again with no window and its Enter came back verified): a text or a
    /// key with no window would reach <paramref name="target"/> (the window in front, or the person's below BAXY's own)
    /// while the conversation is working with another window (<see cref="ConversationWindow"/>), and is not the
    /// application app.open just opened. Nothing is sent; the result says which window holds the front, which one the
    /// conversation was working with and, when that one is refused (protected), that nothing was written anywhere. Null
    /// when the act may go (no window noted, or it is that one).
    /// WIN5 (B1 of RVQ22): the next is an instruction to the model, and a window's title is set by whatever page or
    /// document it shows: the next names the windows by their numbers and by the fields that hold them, and the titles
    /// stay in those fields (as ProtectedNext does, w11-rev4).
    /// </summary>
    private ExternalCapabilityReceipt? NotTheConversationsWindow(
        string operation, JsonElement arguments, nint target, string? belowField, KeyboardWindowFacts windows)
    {
        nint working = windows.Conversation.Current();
        if (working == 0 || target == 0)
            return null;
        if (windows.Conversation.Is(target))
        {
            // Writing on in the same window keeps it the conversation's (a long dictation does not run out).
            windows.Conversation.WentOn(target);
            return null;
        }

        // A window of the application app.open just opened, while that opening is the conversation's window (WIN5 A1).
        if (_openedKeyboard is { } openedKeyboard && openedKeyboard.Holds(target) && openedKeyboard.Holds(working))
            return null;

        bool refused = windows.Refused(working);
        bool targetRefused = windows.Refused(target);
        string step = WireNames.Of(operation);
        string field = belowField ?? "frontWindow";
        string where = belowField switch
        {
            "windowBelowBaxy" => $"BAXY's own window is in front, and the window it would go to (the one below it, "
                + $"window {(long)target}, in windowBelowBaxy)",
            "windowBelowFront" => $"the desktop or BAXY's own window is in front, and the window it would go to "
                + $"(window {(long)target}, in windowBelowFront)",
            _ => $"the window in front (window {(long)target}, in frontWindow)",
        };
        string other = targetRefused
            ? $"; window {(long)target} belongs to a program where BAXY does not act"
            : "";
        // A paste, a select-all or a copy takes no window (WIN5 A2): it is done again once that window is in front.
        string again = TakesAWindow(operation)
            ? $"call {step} again with {CallArguments(arguments)} and window set to {(long)working}"
            : $"window {(long)working} is brought to the front first: window_resolve finds it by the title and program "
                + "in conversationWindow (each candidate gives a windowId) and window_focus brings it up; with more than one "
                + $"candidate of that title the person is asked which; then {step} is done again there";
        return new ExternalCapabilityReceipt(operation, false, false, ExternalJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteString(field, windows.Shown(target));
            writer.WriteString("conversationWindow", windows.Shown(working));
            writer.WriteNumber("conversationWindowNumber", (long)working);
            if (refused)
                writer.WriteBoolean("conversationWindowProtected", true);
            writer.WriteString("next", $"nothing was sent: {step} with no window goes to the window in front; {where} "
                + $"is not window {(long)working}, the window this conversation was working with (in conversationWindow)"
                + other
                + (refused
                    ? $"; nothing can be sent to window {(long)working} either: it belongs to a program where BAXY does not "
                        + "act (protected_window), so nothing was written or pressed anywhere, and the person is told so"
                    : targetRefused
                        ? $"; to do it in window {(long)working}, {again}, or the person is asked where"
                        : $"; the person is asked in which of the two to do it; for window {(long)working}, {again}"));
            writer.WriteEndObject();
        }), FrontNotTheConversationsWindow);
    }

    /// <summary>WIN4: the error code of a text or a key with no window refused because the window in front is not the
    /// one the conversation was working with.</summary>
    internal const string FrontNotTheConversationsWindow = "front_window_not_the_conversations";

    // Al máximo, flujos: the read of the one adapter that claims the operation (with several, the dispatch decides
    // among them, so nothing is read before).
    public ValueTask<ExternalCapabilityReceipt?> PreflightAsync(
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (ReachesANamedConsole(operation, arguments) && _keyboardWindows is { } windows && windows.AnyNamedConsole())
            return NamedConsolePreflightAsync(operation, arguments, windows, cancellationToken);
        return ClaimedPreflightAsync(operation, arguments, cancellationToken);
    }

    /// <summary>
    /// WIN4 (A4 of RVQ16, VIVO31 §2: «mira PowerShell» then «escribe hola en la consola …» typed into the console with
    /// no question, 2 of 2 in each arm). A console, a terminal or an editor that hosts one is acted on only when a look or
    /// an opening named it («named ⇒ actuable», Seguridad v2); what is typed there may run (an Enter in the text, or the
    /// next key), as an Enter there already asks (K-2 refinada). A text that would reach such a window asks the person,
    /// bound to this call (the engine raises it as what cannot be undone); with their yes it is typed as before. Bypass
    /// asks nothing (the owner's decision of 2026-11-02). The window is told by its process, never by words.
    /// </summary>
    private async ValueTask<ExternalCapabilityReceipt?> NamedConsolePreflightAsync(
        string operation, JsonElement arguments, KeyboardWindowFacts windows, CancellationToken cancellationToken)
    {
        nint target = MissionWindow(arguments);
        // PEGAR2 (RVQ34 A1): only what InvokeAsync sends to a fresh opening (a keyboard act, never a paste) is judged there.
        if (target == 0 && IsKeyboardAct(operation, arguments) && _openedKeyboard is not null
            && OpeningIsTheConversations(windows)
            && await _openedKeyboard.WindowAsync(cancellationToken).ConfigureAwait(false) is { } opened)
            target = opened.Window;
        if (target == 0)
        {
            // The review of WIN4: a text with no window that the conversation's window refuses (InvokeAsync) is refused
            // with nothing sent; the person is not asked a yes for it first. PEGAR1: a paste reaches the window its own
            // surface gives (the person's below BAXY's own, encargo A11), as InvokeAsync sends it.
            // A key keeps the front (InvokeAsync): no surface below.
            Func<OpenedKeyboardWindow?>? below = operation switch
            {
                "clipboard.paste" => _surfaceForFrontKeys,
                "input.text.type" => _surfaceBelowProduct,
                _ => null,
            };
            target = below?.Invoke() is { } surface ? surface.Window : windows.Front();
            nint working = windows.Conversation.Current();
            if (working != 0 && target != 0 && !windows.Conversation.Is(target)
                && !(_openedKeyboard is { } openedKeyboard && openedKeyboard.Holds(target)
                    && openedKeyboard.Holds(working)))
                target = 0;
        }

        if (target != 0 && windows.NamedConsole(target))
        {
            string shown = windows.Shown(target);
            return new ExternalCapabilityReceipt(operation, false, false, ExternalJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", 1);
                writer.WriteString("window", shown);
                writer.WriteBoolean("runsWhatIsTyped", true);
                writer.WriteEndObject();
            }), null) { NeedsConfirmation = true };
        }

        return await ClaimedPreflightAsync(operation, arguments, cancellationToken).ConfigureAwait(false);
    }

    // WIN4 (A4): what writes into a window and may run there. PEGAR1 (RVQ33 A5): a paste writes too, and in a console a
    // clipboard of several lines runs each one. PEGAR2 (RVQ34 A3): and Ctrl+V, the catalog's paste key (the key, never
    // words).
    private static bool ReachesANamedConsole(string operation, JsonElement arguments) =>
        operation is "input.text.type" or "clipboard.paste"
        || operation == "input.key.press" && arguments.ValueKind == JsonValueKind.Object
            && arguments.TryGetProperty("key", out JsonElement key) && key.ValueKind == JsonValueKind.String
            && key.GetString() == "ctrl_v";

    private ValueTask<ExternalCapabilityReceipt?> ClaimedPreflightAsync(
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        IExternalOperationAdapter[] claiming = _adapters.Where(candidate => candidate.CanHandle(operation)).ToArray();
        return claiming.Length == 1
            ? claiming[0].PreflightAsync(operation, arguments, cancellationToken)
            : ValueTask.FromResult<ExternalCapabilityReceipt?>(null);
    }

    // Renew al máximo (guarda diálogo destructivo): as the read, the one adapter that claims the operation says.
    public bool PreflightMayRaise(string operation, JsonElement arguments)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        // WIN4 (A4): a text may reach a console a name opened to acts (NamedConsolePreflightAsync) once any was named.
        if (ReachesANamedConsole(operation, arguments) && _keyboardWindows?.AnyNamedConsole() == true)
            return true;
        IExternalOperationAdapter[] claiming = _adapters.Where(candidate => candidate.CanHandle(operation)).ToArray();
        return claiming.Length == 1 && claiming[0].PreflightMayRaise(operation, arguments);
    }

    // Revisión R2 (H4): as the read, the one adapter that claims the operation notes it.
    public ValueTask NoteAskedAsync(string operation, JsonElement arguments, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        IExternalOperationAdapter[] claiming = _adapters.Where(candidate => candidate.CanHandle(operation)).ToArray();
        return claiming.Length == 1
            ? claiming[0].NoteAskedAsync(operation, arguments, cancellationToken)
            : ValueTask.CompletedTask;
    }

    public void ForgetAsked(string operation, JsonElement arguments)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        IExternalOperationAdapter[] claiming = _adapters.Where(candidate => candidate.CanHandle(operation)).ToArray();
        if (claiming.Length == 1)
            claiming[0].ForgetAsked(operation, arguments);
    }

    /// <summary>
    /// C2040: a click by a label the last look showed is a click that names that look's window
    /// (<see cref="WindowsVisibleControlAdapter.LabelReachAsync"/>): it is judged, brought up and pressed there, as a
    /// click that gives the window's number is, whatever window is in front.
    /// </summary>
    private async ValueTask<(JsonElement Arguments, ExternalCapabilityReceipt? Refused)> BoundToLastLookAsync(
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        foreach (WindowsVisibleControlAdapter adapter in _adapters.OfType<WindowsVisibleControlAdapter>())
        {
            (nint looked, ExternalCapabilityReceipt? refused) = await adapter.LabelReachAsync(operation, arguments, cancellationToken)
                .ConfigureAwait(false);
            if (refused is not null)
                return (arguments, refused);
            if (looked == 0)
                continue;
            JsonObject bound = JsonNode.Parse(arguments.GetRawText())!.AsObject();
            bound["window"] = (long)looked;
            using JsonDocument document = JsonDocument.Parse(bound.ToJsonString());
            return (document.RootElement.Clone(), null);
        }

        return (arguments, null);
    }

    /// <summary>
    /// Cosecha 05-11 (uso real): with BAXY's own window in front, a click with the index of the look at the browser and no
    /// window came back protected_window, and the model told «la ventana de Opera está protegida por BAXY». The catalog
    /// says a click with index acts in the window of the last look, and the adapter presses there, whatever is in front:
    /// the arguments as the gate must judge them, with that window named. Nothing else reads them: the act still names
    /// no window, so it does not take the front.
    /// </summary>
    private JsonElement WithTheLookedWindow(string operation, JsonElement arguments)
    {
        if (operation != "input.visible.click" || MissionWindow(arguments) != 0 || arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty("index", out JsonElement index) || index.ValueKind != JsonValueKind.Number
            || !index.TryGetInt32(out int position))
            return arguments;
        if (_adapters.OfType<IViewedFields>().FirstOrDefault()?.ViewedAt(position) is not { Window: not 0 } seen
            || !VisibleControlSurface.IsAlive(seen.Window))
            return arguments;
        JsonObject named = JsonObject.Create(arguments)!;
        named["window"] = (long)seen.Window;
        using JsonDocument written = JsonDocument.Parse(named.ToJsonString());
        return written.RootElement.Clone();
    }

    private async ValueTask<ExternalCapabilityReceipt> InvokeBoundAsync(
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        (arguments, ExternalCapabilityReceipt? notReached) = await BoundToLastLookAsync(operation, arguments, cancellationToken)
            .ConfigureAwait(false);
        if (notReached is not null)
            return notReached;
        JsonElement reaching = WithTheLookedWindow(operation, arguments);
        if (_actRefused?.Invoke(operation, reaching) == true)
        {
            string? program = _refusedProcess?.Invoke(operation, reaching);
            return program is null
                ? ExternalJson.FailureBeforeEffect(operation, "protected_window")
                : new ExternalCapabilityReceipt(operation, false, false, ExternalJson.Create(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("version", 1);
                    writer.WriteString("refusedProcess", program);
                    if (_frontProcess?.Invoke() is { } front)
                        writer.WriteString("frontProcess", front);
                    // BAXY Renew cu (C18): a paste with no app opened went to the window in front (a developer's) and
                    // the reply blamed the app it meant; the fact of where it went, and how another window is reached.
                    if (Infrastructure.ModelAids.On(Infrastructure.ModelAids.ProtectedFrontNext))
                    {
                        IReadOnlyList<OpenWindow> open = TakesAWindow(operation) && _openWindows is { } windows
                            ? windows()
                            : [];
                        if (open.Count > 0)
                        {
                            writer.WriteStartArray("windows");
                            foreach (OpenWindow window in open.Take(WindowsVisibleControlAdapter.NamedWindowCandidateLimit))
                                writer.WriteStringValue(window.Shown);
                            writer.WriteEndArray();
                        }

                        writer.WriteString("next", ProtectedNext(
                            operation, program, MissionWindow(reaching) != 0, open.Count > 0,
                            open.Count == 1 ? open[0].Number : null, arguments));
                    }

                    writer.WriteEndObject();
                }), "protected_window");
        }

        if (_elevatedAct?.Invoke(operation, arguments) is { } elevatedCode)
        {
            return new ExternalCapabilityReceipt(operation, false, false, ExternalJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", 1);
                if (Infrastructure.ModelAids.On(Infrastructure.ModelAids.ElevatedNext))
                {
                    writer.WriteString("next", elevatedCode == WindowsVisibleControlAdapter.WindowElevated
                        ? "nothing was sent: the window it would go to runs as administrator, and Windows blocks the "
                            + "keys BAXY sends there; the person can do it in that window, or open that application "
                            + "again without administrator rights"
                        : "nothing was sent: whether the window it would go to runs as administrator could not be read, "
                            + "and Windows may block the keys BAXY sends there; the person can do it in that window");
                }

                writer.WriteEndObject();
            }), elevatedCode);
        }
        // The owner's decision of 2026-10-10 («no molestar», simple form): an act of a mission is done with the mission's
        // window in front, brought after the person's pause; the lease gives the front back at the person's first input
        // and after a text. Nothing is sent when the person does not pause or Windows does not give the front: never
        // behind their window.
        nint missionWindow = MissionWindow(arguments);
        if (_missionFront is not null && missionWindow != 0)
        {
            if (await _missionFront.TakeForMissionAsync(missionWindow, cancellationToken).ConfigureAwait(false) is { } refusal)
                return ExternalJson.FailureBeforeEffect(operation, refusal);
            try
            {
                return await InvokeOnceAsync(operation, arguments, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _missionFront.MissionActEnded(operation);
            }
        }

        return await InvokeOnceAsync(operation, arguments, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// One operation, watched: a failure in which a media session went unanswered says so (MS: the reads of Windows'
    /// media sessions are bounded, an unanswered one is left out and the operation goes on).
    /// </summary>
    private async ValueTask<ExternalCapabilityReceipt> InvokeOnceAsync(
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        StrongBox<bool> unanswered = MediaSessionCalls.Watch();
        return Interrupted(MediaSessionCalls.Diagnosed(
            await InvokeWatchedAsync(operation, arguments, cancellationToken).ConfigureAwait(false), unanswered));
    }

    /// <summary>
    /// Renew al máximo (w5): an act stopped by the person's input reached the model as the bare code and the reply
    /// told «la ventana se cerró»; the facts of the stop beside the code, which stays: why BAXY stopped, whether
    /// anything was sent as the receipt says, and that whether the act landed was not looked at.
    /// </summary>
    internal static ExternalCapabilityReceipt Interrupted(ExternalCapabilityReceipt receipt) =>
        receipt.ErrorCode != LeasedInput.Interrupted || !Infrastructure.ModelAids.On(Infrastructure.ModelAids.InterruptedNext)
            ? receipt
            : receipt with
            {
                Result = ExternalJson.Extended(receipt.Result, writer =>
                {
                    writer.WriteString("reason", "BAXY stopped because input that was not its own (the person's mouse "
                        + "or keys) came during the act");
                    writer.WriteString("next", ChatFlowNext(receipt.Operation)
                        ?? (receipt.EffectObserved || receipt.EffectMayHaveOccurred
                            ? "part of the act may have been sent before the stop; whether it landed was not looked at: "
                                + "looking at the window again (input_visible_controls) tells"
                            : "nothing of the act was sent; the window was not looked at after the stop: looking at it "
                                + "again (input_visible_controls) tells how it is"));
                }),
            };

    // Uso real 2026-11-05 (hallazgo de uso-112): client.channel.open stopped by input, and «looking at the window» took the
    // model to a click on the row (a selection, no chat opened) and to «Listo, entré al canal»; message.send, to a click on
    // the message box. These flows read their chat back and a click does not: the next says where the act is.
    private static string? ChatFlowNext(string operation) => operation switch
    {
        "client.channel.open" => "the chat was not read back as open and nothing else says it is: client_channel_open "
            + "again is what opens it and reads it back; a click on a row of the window does not, and tells nothing",
        "message.send" => "what is known of the message is what this receipt says, no more: message_send_set again asks "
            + "the person's yes and reads the chat back; a click or a key in the window does not send it",
        "message.draft" => "what is known of the message is what this receipt says, no more: message_draft again writes "
            + "it and reads it back; a click or a key in the window does not",
        _ => null,
    };

    private async ValueTask<ExternalCapabilityReceipt> InvokeWatchedAsync(
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<(string Source, string Title, bool Playing)>? sessionsBefore = null;
        var paused = new List<PausedPlayback>();
        if (IsPlayback(operation)
            && _adapters.OfType<WindowsMediaSessionAdapter>().FirstOrDefault() is { } sessions)
        {
            foreach (WindowsMediaSessionAdapter media in _adapters.OfType<WindowsMediaSessionAdapter>())
            {
                if (await media.PauseAssistantPlaybackBeforeAsync(operation).ConfigureAwait(false) is { } session)
                {
                    paused.Add(new(() => media.ResumeAssistantPlaybackAsync(session), session.Source, session.Title));
                }
            }

            // Ronda final 11 (regla 3): a «before» read in part would take a session of the person's for BAXY's.
            sessionsBefore = await sessions.CompleteSessionsAsync().ConfigureAwait(false);
        }

        if (paused.Count == 0)
        {
            return await DispatchAsync(operation, arguments, sessionsBefore, cancellationToken).ConfigureAwait(false);
        }

        ExternalCapabilityReceipt dispatched;
        try
        {
            dispatched = await DispatchAsync(operation, arguments, sessionsBefore, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The new playback never answered: what BAXY paused for it plays again, best effort.
            foreach (PausedPlayback pause in paused)
            {
                _ = await pause.Resume().ConfigureAwait(false);
            }

            throw;
        }

        return await SettlePausedPlaybackAsync(dispatched, paused).ConfigureAwait(false);
    }

    /// <summary>
    /// Revisión 2 de la ronda 19: the session BAXY paused before a new playback stays paused only when that playback
    /// crossed its effect. When it failed before any effect (no search result, the person using the PC, no browser)
    /// the session is resumed, so a failure never silences the music. Either way the receipt carries the pause; a
    /// pause that could not be undone is an effect of the turn, never «nothing happened».
    /// </summary>
    private static async ValueTask<ExternalCapabilityReceipt> SettlePausedPlaybackAsync(
        ExternalCapabilityReceipt receipt,
        IReadOnlyList<PausedPlayback> paused)
    {
        bool effectCrossed = receipt.Verified || receipt.EffectObserved || receipt.EffectMayHaveOccurred;
        var pauses = new List<AssistantPlaybackPause>();
        foreach (PausedPlayback pause in paused)
        {
            bool resumed = !effectCrossed && await pause.Resume().ConfigureAwait(false);
            pauses.Add(new AssistantPlaybackPause(pause.Source, pause.Title, resumed));
        }

        if (effectCrossed || pauses.All(pause => pause.Resumed))
        {
            return receipt with { AssistantPlaybackPauses = pauses };
        }

        JsonElement result = ExternalJson.Extended(receipt.Result, writer =>
        {
            writer.WriteStartArray("pausedAssistantPlayback");
            foreach (AssistantPlaybackPause pause in pauses.Where(pause => !pause.Resumed))
            {
                writer.WriteStartObject();
                writer.WriteString("sourceAppUserModelId", pause.SourceAppUserModelId);
                writer.WriteString("title", pause.Title);
                writer.WriteBoolean("resumed", false);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        });
        return receipt with { EffectObserved = true, Result = result, AssistantPlaybackPauses = pauses };
    }

    // What BAXY paused before a new playback: how to play it again and what it was (its source and title).
    private sealed record PausedPlayback(Func<ValueTask<bool>> Resume, string Source, string Title);

    private async ValueTask<ExternalCapabilityReceipt> DispatchAsync(
        string operation,
        JsonElement arguments,
        IReadOnlyList<(string Source, string Title, bool Playing)>? sessionsBefore,
        CancellationToken cancellationToken)
    {
        ExternalCapabilityReceipt? lastFailure = null;
        bool noPlayerAnywhere = operation == "media.control";
        foreach (IExternalOperationAdapter adapter in _adapters.Where(
            candidate => candidate.CanHandle(operation)))
        {
            ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(
                operation, arguments, cancellationToken)
                .ConfigureAwait(false);
            if (receipt.Verified
                || receipt.EffectObserved
                || receipt.EffectMayHaveOccurred)
            {
                await RememberAssistantPlaybackAsync(operation, receipt, sessionsBefore).ConfigureAwait(false);
                return receipt;
            }

            noPlayerAnywhere &= IsNoPlayer(receipt);
            // Tanda 5: a failure that read its player's state (Result: the YouTube tab's video was not playing) is
            // the answer when no later adapter finds a player; a later «no client running here» never hides it.
            // M105 (DEV-D v4a D-s047): nor does the assistant's own YouTube tab being absent hide what the PC's
            // media session read (nothing plays at all), which answers more than that one tab.
            // MSES1: the system media session's «none» that says what sounds in the mixer (WindowsMediaSessionAdapter.
            // NoSession) is still that «none»: a later failure that read its own player answers more, as before it.
            if ((lastFailure?.Result is null || lastFailure.ErrorCode == "media_session_not_found")
                && !OnlyNarrowsAnEarlierRead(lastFailure, receipt))
            {
                lastFailure = receipt;
            }
        }
        // TEC3 (RVT1 T1): the media key is the last resort. Only when every adapter of media.control found no player
        // (no media session to act on, no tab of BAXY's) does the media session adapter try it, and it still reads the
        // sessions whole before sending anything (TryMediaKeyNoSessionAsync); null keeps the chain's failure.
        // PINT2 (RVL14 A-1): the key's receipt (done, or media_key_not_delivered) REPLACES the failure, which may carry MSES1's
        // «pressed: false» / «nothing was pressed»: that was true only while no key was sent. With null the failure stays, true.
        if (noPlayerAnywhere
            && lastFailure is not null
            && _adapters.OfType<WindowsMediaSessionAdapter>().FirstOrDefault() is { } media
            && await media.TryMediaKeyNoSessionAsync(operation, arguments, cancellationToken).ConfigureAwait(false)
                is { } viaMediaKey)
        {
            return viaMediaKey;
        }

        if (lastFailure is not null)
        {
            return lastFailure;
        }

        // Every operation of the catalog has an adapter that claims it; one none claims is not supported here.
        return ExternalJson.FailureBeforeEffect(operation, "external_operation_not_supported");
    }

    /// <summary>
    /// TEC3: an adapter's «no player here» for media.control: Windows had no media session to act on, or BAXY's browser
    /// has no tab of its own. A read that failed, a tab that read its state, a refusal: not one. PINT2 (RVL14 A-1): the
    /// code decides, not the absence of a Result — MSES1's «no session» that says what sounds in the mixer
    /// (<c>soundWithoutMediaControls</c>) is still that «no player here» (it read no player: it read the mixer), so the
    /// key stays the last resort for «toggle»; a media_session_not_found with any other Result, or a tab's «none» with a
    /// Result, read something else and is not one.
    /// </summary>
    private static bool IsNoPlayer(ExternalCapabilityReceipt receipt) =>
        receipt.ErrorCode switch
        {
            "youtube_tab_not_found" => receipt.Result is null,
            "media_session_not_found" => receipt.Result is null
                || (receipt.Result is { ValueKind: JsonValueKind.Object } read
                    && read.TryGetProperty("soundWithoutMediaControls", out JsonElement sounding)
                    && sounding.ValueKind == JsonValueKind.Array),
            _ => false,
        };

    /// <summary>A verified playback BAXY started tells the media session adapter which session is its own.</summary>
    private static bool IsPlayback(string operation) => operation is "media.play.youtube" or "media.play.exact"
        or "media.play.query" or "streaming.play.named";

    /// <summary>
    /// A playback BAXY started tells the media session adapter which session is its own: the one a verified receipt
    /// names, or (ronda 19: the desktop client's receipt names none) the one that started playing during it. Ronda 19
    /// (t2-c01 T1 then T2): a press that failed after its effect was observed (the client resumed what it had loaded,
    /// not confirmed as the search) still left that music playing by BAXY's hand, so the session that started playing
    /// during it is BAXY's too, and «no, mejor en youtube» pauses it. A session already playing before the operation
    /// (the person's) never is.
    /// </summary>
    private async ValueTask RememberAssistantPlaybackAsync(
        string operation,
        ExternalCapabilityReceipt receipt,
        IReadOnlyList<(string Source, string Title, bool Playing)>? sessionsBefore)
    {
        if (!(receipt.Verified || receipt.EffectObserved) || !IsPlayback(operation))
        {
            return;
        }
        string? named = receipt.Verified && receipt.Result is { ValueKind: JsonValueKind.Object } result
            && result.TryGetProperty("sourceAppUserModelId", out JsonElement source)
            && source.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(source.GetString())
                ? source.GetString()
                : null;
        // Revisión 2: what BAXY left playing is a source and the title it started there, so a later session of the
        // person's in the same app (another title) is never taken for BAXY's.
        string? title = null;
        if (sessionsBefore is not null
            && _adapters.OfType<WindowsMediaSessionAdapter>().FirstOrDefault() is { } sessions)
        {
            IReadOnlyList<(string Source, string Title, bool Playing)> after =
                await sessions.SessionsAsync().ConfigureAwait(false);
            named ??= WindowsMediaSessionAdapter.NewlyPlayingSource(sessionsBefore, after);
            title = named is null ? null : WindowsMediaSessionAdapter.NewlyPlayingTitle(sessionsBefore, after, named);
        }
        if (named is null)
        {
            return;
        }
        foreach (WindowsMediaSessionAdapter media in _adapters.OfType<WindowsMediaSessionAdapter>())
        {
            media.RememberAssistantPlayback(named, title, operation);
        }
    }
}
