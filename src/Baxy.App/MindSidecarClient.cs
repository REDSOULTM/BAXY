using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Baxy.Contracts;
using Baxy.Kernel.Operations;
using Baxy.Kernel.Policy;

namespace Baxy.App;

/// <summary>
/// r22 (2026-10-09): why the mind's model did not start, from the catalog
/// reply's <c>startup</c> object. Only stable causes cross; the server's own
/// startup lines stay in the mind's report (paths scrubbed there).
/// </summary>
internal sealed record MindStartupFailure(
    string Cause,
    long? ExitCode,
    long? NeedMb = null,
    long? FreeMb = null,
    long? TokensPerS = null,
    long? NeedMinutes = null,
    LocalContext.CardFound? CardShort = null,
    MindCardFull? CardFull = null)
{
    /// <summary>N9 (L5): this machine reads the model's prefix too slowly for the mind's limit; reading it again takes as long.</summary>
    internal const string ReadTooSlow = "lectura_lenta";

    /// <summary>FIXW12 (RVW12 I-2): the model was still loading at the mind's ceiling on a card that does not hold the
    /// profile whole (llm_server.LOAD_STILL_WORKING): it did not stop advancing, as «tiempo» says.</summary>
    internal const string LoadStillWorking = "carga_lenta";

    internal static readonly IReadOnlySet<string> Causes = new HashSet<string>(StringComparer.Ordinal)
    {
        ReadTooSlow,
        LoadStillWorking,
        "vram_insuficiente",
        "ram_insuficiente",
        // Uso 95: the server's log says it could not reserve a buffer without saying on which memory.
        "memoria_insuficiente",
        // Uso 112: the server's log says it could not open the model's file, or that what it read is no model.
        "modelo_ausente",
        "modelo_danado",
        "proceso_salio",
        "tiempo",
    };

    /// <summary>The stable trace label: the cause, with the exit code when the server exited.</summary>
    internal string TraceLabel => ExitCode is { } code && Cause == "proceso_salio"
        ? Cause + "." + code.ToString(CultureInfo.InvariantCulture)
        : Cause;

    internal static MindStartupFailure? FromReply(JsonObject? reply)
    {
        if (reply is null
            || (string?)reply["type"] != "error"
            || reply["startup"] is not JsonObject startup
            || startup["cause"] is not JsonValue causeValue
            || !causeValue.TryGetValue(out string? cause)
            || !Causes.Contains(cause))
        {
            return null;
        }

        // uso-116: a lack of memory says how much (the buffer that did not fit, the PC's RAM free), when the mind knows.
        return new MindStartupFailure(
            cause,
            Number(startup["exitCode"]),
            Number(startup["needMb"]),
            Number(startup["freeMb"]),
            Number(startup["tokensPerS"]),
            Number(startup["needMinutes"]),
            // VRAM4: the start was on a card whose free video memory did not hold the profile's cells whole.
            LocalContext.CardFound.From(startup["cardShort"]),
            // VRAM5 (AUD1 F9): the read was too slow on a card left without free memory (llm_server._card_full).
            startup["cardFull"] is JsonObject full && Number(full["freeMb"]) is { } cardFree
                ? new MindCardFull(cardFree, Number(full["sharedMb"]))
                : null);
    }

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out long number) ? number : null;
}

/// <summary>VRAM5 (AUD1 F9): a read too slow on a card with less free memory than the mind's margin, measured again when it
/// gave up: what the card had free, MiB, and the PC's RAM Windows gave the server as video memory («Shared Usage»), when read.</summary>
internal sealed record MindCardFull(long FreeMb, long? SharedMb);

/// <summary>N9 (L5): how far the mind's model has read its prompt prefix, the seconds left at its pace when known, and
/// whether the processor computes it.</summary>
internal sealed record MindModelReading(long Done, long Total, long? SecondsLeft, bool OnProcessor);

/// <summary>
/// Feria 2026-10-27: why the mind stopped being ready, or started anew. <see cref="Cause"/>: <see cref="ProcessEnded"/>
/// (its output ended; <see cref="ExitCode"/> once its process exited), a failed request's name
/// (<see cref="MindSidecarClient.ClassifyRequestFailure"/>) with its <see cref="Request"/> type, <c>startup.</c> and the
/// label of a start that failed (<see cref="MindStartupFailure.TraceLabel"/>), or the App's own start
/// (<see cref="AppStart"/>) and exit (<see cref="AppExit"/>, who asked for it, and the App's exit code). Never a request's
/// arguments.
/// </summary>
internal sealed record MindLoss(string Cause, string? Request = null, int? ExitCode = null)
{
    internal const string ProcessEnded = "process_ended";
    internal const string AppStart = "app_start";
    internal const string AppExit = "app_exit";
}

/// <summary>
/// The model's move in the native loop. <see cref="Kind"/>: <c>action</c> (one tool call: <see cref="Operation"/> with
/// its <see cref="Arguments"/>, which the kernel authorizes and the provider executes and verifies), <c>reply</c> (its
/// answer to the person), <c>question</c> (one question it asks the person), <c>silence</c> (a heartbeat that found
/// nothing needing attention), <see cref="Error"/> (the mind answered the request with an error: <see cref="Text"/> is its
/// code, or <c>invalid</c> when it is no stable label). The App runs what the model chose and publishes what it wrote; it
/// never rewrites either. <see cref="Unsure"/> (P2.43): System One doubted the action, so the App only weighs it
/// (NativeTurnLoop.UnsureHeld) and never runs it.
/// </summary>
/// <param name="TheirYes">SIS3: the mind read the person's words as their yes to this step (Mind._their_answer).</param>
/// <param name="Recalled">PRIV4 (RVS41 A1): the call sends out of the PC a name the person's memory gave (Mind._recalled_sent):
/// it waits for their «sí» (NativeTurnLoop.HeldForTheYes).</param>
/// <param name="Unnamed">CONS1 (VIVO33 caso 31): the app_open that the mind held because its appId was nobody's word, called
/// again unchanged (Mind._app_unnamed_again): it waits for their «sí» (NativeTurnLoop.HeldForTheYes). CONS6: also an app_close
/// by an application name their words do not name (Mind._close_unnamed).</param>
internal sealed record MindStep(string Kind, string? Operation, JsonObject? Arguments, string Text, bool Unsure = false,
    bool TheirYes = false, bool Recalled = false, bool Unnamed = false)
{
    internal const string Error = "error";

    /// <summary>The operation the mind uses for the person's answer to a pending confirmation.</summary>
    internal const string ConfirmationAnswer = "confirmation.answer";
}

internal sealed record MindVoiceStatus(
    bool Available,
    bool InputAvailable,
    bool SttAvailable,
    bool Pending,
    bool? WakeAvailable = null,
    bool? SpeechAvailable = null,
    MindVoiceMemory? WaitingMemory = null)
{
    /// <summary>Whether the microphone can be offered. Uso 112: the input being there is not enough while the ear waits
    /// for memory: seen live, the view offered it and never said why it did not work. uso-116: nor with no recogniser
    /// once the voice settled: a microphone with nothing to hear it with, which the view called «no hay micrófono».</summary>
    internal bool MicUsable => (Available || InputAvailable) && WaitingMemory is null && (Pending || SttAvailable);
}

/// <summary>Uso 95: the ear waits for memory to load (voice.py, NotEnoughMemory): what it needs and found left to commit,
/// in MB. It tries again on its own and says voice_ready once it loaded.</summary>
internal sealed record MindVoiceMemory(int NeedMb, int LeftMb);

/// <summary>
/// Reads the voice state again while the sidecar still reports it as
/// <c>pending</c> (its voice runtime is importing) or its answer did not come
/// (a slow read under load), until it is known. 2026-10-25 (spoken A/B
/// c11b-on1): it gave up after 60 reads, and an ear that loaded later under
/// load was never started and nothing said so. The mind always ends its load
/// (voice.py Voice._load); the read ends this by throwing once its mind is
/// gone. The delay is injected so the schedule is testable without a real clock.
/// </summary>
internal static class VoiceStatusSettling
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    internal static async Task<MindVoiceStatus> UntilSettledAsync(
        Func<CancellationToken, Task<MindVoiceStatus?>> read,
        Func<TimeSpan, CancellationToken, Task> delay,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(delay);
        while (true)
        {
            await delay(Interval, cancellationToken).ConfigureAwait(false);
            if (await read(cancellationToken).ConfigureAwait(false) is { Pending: false } status)
            {
                return status;
            }
        }
    }
}

/// <summary>The core's authenticated catalog the mind is configured with once the core said hello.</summary>
internal sealed record MindStartupCatalog(
    IReadOnlyList<OperationDescriptor> Capabilities,
    ApplicationCatalogSnapshot? ApplicationCatalog,
    GameCatalogSnapshot? GameCatalog);

/// <summary>
/// Client of the mind sidecar (baxy.mind.v1): a second local process on the same JSONL + Job Object boundary as the
/// core. It keeps the session's conversation with the model; this side sends the person's words, each verified result
/// and the person's answer to a confirmation, and reads back the model's next move. Optional and fail-closed: when it
/// is not configured, does not start or dies, every request returns null and nothing runs by another route.
/// </summary>
internal sealed class MindSidecarClient : IAsyncDisposable
{
    internal const string DisabledEnvironmentVariable = "BAXY_MIND_DISABLED";
    internal const string PythonEnvironmentVariable = "BAXY_MIND_PYTHON";
    internal const string PythonPathEnvironmentVariable = "BAXY_MIND_PYTHONPATH";
    // Where the mind writes its trace (src/baxy_mind/__main__.py, trace_dir): the App keeps the mind's stderr beside it.
    internal const string TraceDirectoryEnvironmentVariable = "BAXY_RENEW_TRACE_DIR";
    internal const string StandardErrorLogName = "mind-stderr.log";
    // One model decision (prefix cached) takes about a second; the budget covers a cold cache after a restart. Uso-124
    // (RX 7600 on Vulkan, ~100 tokens/s): a web.fetch's 8 kB take ~29 s to read. A turn's request is waited for while the
    // mind says its model advances (each «progress» line gives it this window again), and this stays what a mind that
    // says nothing may take; the ceiling is the mind's own for a request with the same margin this window has over its
    // 24 s: the mind always gives up first. Revisión PCR1 (A2, A3): the mind's ceiling is what its server may have to read
    // (LlmServer.ceiling_s, 468 s on the RX 7600) and comes with its catalog.ready; until then, its 120 s.
    // A model behind an API takes longer (ExternalModel); read at each request, since that starts after this class loads.
    // Its window is never past the ceiling, as the mind's is not (LlmServer.REQUEST_CEILING_S, int-staging-1).
    internal const string TurnSecondsVariable = "BAXY_MIND_TURN_SECONDS";
    internal static TimeSpan TurnRequestTimeout => TimeSpan.FromSeconds(
        double.TryParse(Environment.GetEnvironmentVariable(TurnSecondsVariable), out double seconds) ? seconds : 30);
    internal static readonly TimeSpan TurnCeilingMargin = TimeSpan.FromSeconds(6);
    internal static TimeSpan TurnRequestCeiling =>
        TimeSpan.FromSeconds(Math.Max(120, (TurnRequestTimeout - TurnCeilingMargin).TotalSeconds)) + TurnCeilingMargin;
    // The mind waits up to 60 s for its ear to load before it answers a voice.start (voice.py Voice.start). With the
    // same 60 s here, a start it made at the end of that wait came after the App gave up, and the App stopped the
    // microphone the start had just opened (2026-10-25, c11b-on1): the App waits longer than the mind.
    internal static readonly TimeSpan VoiceStartTimeout = TimeSpan.FromSeconds(75);
    // Uso 84 (AMD RX 7600, 2026-11-04): a cold start read its prompt prefix in 167.5 s. A start is waited for while
    // the mind says its model advances (each «progress» line gives the request its whole window again); this is the
    // safety ceiling of a whole start: the model's load (up to 900 s, __main__.py: LOAD_CEILING_S, 780 s from its
    // server's launch, and one window more) and the prefix's read (PREFIX_CEILING_S, 1,800 s in llm_server.py), with a margin.
    internal static readonly TimeSpan StartupCeiling = TimeSpan.FromMinutes(45);

    /// <summary>
    /// The window of a start (<see cref="TryStartAsync"/>'s handshake, and catalog.configure again from each progress).
    /// FIXW12 (RVW12 I-3): the mind cuts a model load that never worked 600 s after its server's launch
    /// (llm_server.LOAD_STALL_FROM_S), which came before the catalog.configure, and says why («tiempo»); with a window of
    /// 600 s from the request the two fell together, and when the App's came first the person read no cause and a
    /// retry instead. A minute more than the mind's cut lets its reply come first (tests/test_carga_fria_arr7.py).
    /// </summary>
    internal static readonly TimeSpan StartWindow = TimeSpan.FromSeconds(660);
    private const int MaximumLineBytes = 1024 * 1024;

    // A turn's window and ceiling (tests scale them down).
    internal TimeSpan TurnWindow { get; init; } = TurnRequestTimeout;

    internal TimeSpan TurnCeiling { get => _turnCeiling; init => _turnCeiling = value; }

    private TimeSpan _turnCeiling = TurnRequestCeiling;

    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _pending = new();
    // Each pending request's deadline and its window, which a «progress» line of the same id starts again.
    private readonly ConcurrentDictionary<string, (CancellationTokenSource Deadline, TimeSpan Window)> _windows = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    // Model work is serial in Python. Its execution deadline starts only after
    // the previous request completes, not while waiting behind that request.
    private readonly SemaphoreSlim _requestLock = new(1, 1);
    private LocalJsonlSidecarProcess? _sidecar;
    private Task? _pump;
    private CancellationTokenSource? _pumpCancellation;
    private long _requestSequence;
    private volatile bool _ready;
    private volatile bool _turnAvailable;
    private volatile bool _voiceAvailable;
    private bool _echoOff;
    private bool _disposed;

    public bool IsReady => _ready && _sidecar?.Process is { HasExited: false };

    /// <summary>The last notice said a notice takes longer here than the usual (Mind.notices_are_slow).</summary>
    internal bool NoticesAreSlow { get; private set; }

    /// <summary>A «progress» line came: the model advanced. Raised on the client's reader.</summary>
    internal event Action? ModelAdvanced;

    // The catalog the mind took last (catalog.ready), and one update of its installed list at a time.
    private MindStartupCatalog? _configured;
    private readonly SemaphoreSlim _catalogUpdate = new(1, 1);

    /// <summary>The mind's process while it runs (the rail reads the memory the model takes).</summary>
    public int? ProcessId => _sidecar?.Process is { HasExited: false } process ? process.Id : null;

    /// <summary>Why the last catalog handshake found the model down, or null.</summary>
    internal MindStartupFailure? LastStartupFailure { get; private set; }

    /// <summary>Settings → Behavior: the person's own texts this mind is configured with (PersonBehavior.ForMind), null
    /// with none.</summary>
    internal JsonObject? Behavior { get; init; }

    /// <summary>Settings → Tools: the operations the person's profile keeps off (ToolProfile.Withheld), left out of the
    /// tools the mind offers; none with Completo.</summary>
    internal IReadOnlySet<string>? Withheld { get; init; }

    /// <summary>REM7: the profile's withheld operations read when the catalog is configured, after the core's hello and
    /// memory.status (MEM3's ToolProfile.MemoryOff), instead of <see cref="Withheld"/>, read when this client was made.</summary>
    internal Func<IReadOnlySet<string>>? WithheldNow { get; init; }

    /// <summary>REM7 (REV15 D-1): the memory's own switch as the App read it, told beside a held memory call.</summary>
    internal Func<bool>? MemoryOffNow { get; init; }

    /// <summary>The withheld operations the catalog was configured with.</summary>
    internal IReadOnlySet<string>? ConfiguredWithheld { get; private set; }

    /// <summary>ING5: the language the catalog was configured with («es» or «en»), read once, at its first configuring:
    /// the installed list arriving later (UpdateApplicationCatalogAsync) is sent in the same one, so this mind's
    /// conversation is never begun anew half-way through a turn. Another language is another mind
    /// (MainWindowViewModel.LanguageChanged). Null until then.</summary>
    internal string? ConfiguredLanguage { get; private set; }

    /// <summary>What the mind's hello tells of its behavior texts (src/baxy_mind/behavior.py): its fixed identity and the
    /// factory texts the person may replace; null when it does not.</summary>
    internal JsonObject? FactoryBehavior { get; private set; }

    /// <summary>The mind runs the native loop (turn.decide, turn.continue, turn.confirm).</summary>
    public bool IsTurnAvailable => IsReady && _turnAvailable;

    /// <summary>Whether the mind speaks (its hello offers voice.speak, and no voice.speak.result said it no longer
    /// speaks): no speech request is sent otherwise.</summary>
    public bool IsVoiceAvailable => IsReady && _voiceAvailable;

    /// <summary>EXT1 (1.5.6 installed, 2026-11-17): the last microphone the mind opened wanted the echo cancellation
    /// («Ignorar lo que suena en el PC») and it did not open (a module missing from its runtime, no output device). The
    /// mind said it only on stderr and the person heard music over their requests without a word.</summary>
    public bool EchoOff => Volatile.Read(ref _echoOff);

    /// <summary>Transcripción de voz emitida por el sidecar (hilo del pump).</summary>
    /// <summary>The person's words heard, and whether the ear was unsure of any of them (VIS3).</summary>
    public event Action<string, bool, HeardWindow>? TranscriptReceived;

    // Ronda final 18-19 (regla 3): the mind stopped being ready, so whoever shows it ready (or listening) is told why:
    // its process ended (its output pump returned, and its voice with it), or a failed request invalidated it with the
    // process still alive.
    public event Action<MindLoss>? ReadyLost;

    /// <summary>Estado no sensible de la tubería de voz (hilo del pump).</summary>
    public event Action<JsonObject>? VoiceEventReceived;

    /// <summary>N9 (L5): the model advanced through its prompt prefix (the progress lines of a start).</summary>
    public event Action<MindModelReading>? ModelReading;

    /// <summary>N9 (L5): whether the processor computes the model, with no GPU its server can use; null until the mind says.</summary>
    internal bool? ComputesOnProcessor { get; private set; }

    /// <summary>Settings → Model → Context (LocalContext): the backend the mind's server computes on (cuda, vulkan, cpu)
    /// and the tokens of the prompt prefix it read, as its catalog.ready said them; null when it did not.</summary>
    internal string? Backend { get; private set; }

    internal int? PrefixTokens { get; private set; }

    /// <summary>VRAM4: the cells the mind's server started with, and what it found on a card that does not hold it whole
    /// (LocalContext.CardFound), as its catalog.ready said them; null when it did not.</summary>
    internal int? Context { get; private set; }

    internal LocalContext.CardFound? CardShort { get; private set; }

    /// <summary>VRAM4B: told what the mind's hello said of the card (LocalContext.CardFit; null when it said nothing),
    /// before the catalog is configured: the profile's withheld operations (<see cref="WithheldNow"/>) are read after it.
    /// VRAM4D: and of its whole memory (LocalContext.CardMemory; null when it said nothing).</summary>
    internal Action<LocalContext.CardFit?, LocalContext.CardMemory?>? CardSaid { get; init; }

    /// <summary>VRAM4B: what catalog.configure says of a profile this run took for the card (mind.CARD_PROFILE_FACT):
    /// its name and the factory's as the view shows them, and the two figures in MiB. Null: nothing is sent.</summary>
    internal Func<JsonObject?>? CardProfileNow { get; init; }

    // PERF2 (RVS13 A4): the catalog was configured with a start that stands in for the person's profile («chosen»), which
    // each turn's clock line says (mind.card_profile_now) until another configure.
    private bool _standInTold;

    internal static bool IsDisabled =>
        string.Equals(
            Environment.GetEnvironmentVariable(DisabledEnvironmentVariable),
            "1",
            StringComparison.Ordinal);

    public static bool IsConfigured =>
        !IsDisabled
        && !string.IsNullOrWhiteSpace(
            Environment.GetEnvironmentVariable(PythonEnvironmentVariable));

    /// <summary>
    /// Ronda 22 (r18: «listo» 9-15 s before <c>startup.mind.ready</c>): the process and its model start while the
    /// core still says hello; <c>catalog.configure</c> goes once <paramref name="catalog"/> carries the core's
    /// authenticated catalog. A catalog that never comes (the core failed, cancelled) ends the start without a mind.
    /// The hello and the core's catalog come within <paramref name="handshakeTimeout"/>; the mind's answer to its
    /// catalog (its model loaded and its prompt prefix read) within that window again from each progress it tells
    /// (uso 84), all of it within <paramref name="ceiling"/> (<see cref="StartupCeiling"/> by default).
    /// Never throws to the caller: returns false and stays disabled on any failure.
    /// </summary>
    internal async Task<bool> TryStartAsync(
        Task<MindStartupCatalog> catalog,
        TimeSpan handshakeTimeout,
        CancellationToken cancellationToken,
        TimeSpan? ceiling = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(catalog);
        if (_ready)
        {
            return true;
        }

        string? python = Environment.GetEnvironmentVariable(PythonEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(python) || !File.Exists(python))
        {
            return false;
        }

        using var startupCeiling = new CancellationTokenSource(ceiling ?? StartupCeiling);
        using var startupCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            startupCeiling.Token);
        using var handshake = new CancellationTokenSource(handshakeTimeout);
        using var handshakeCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            startupCancellation.Token,
            handshake.Token);
        try
        {
            var environment = new Dictionary<string, string>(StringComparer.Ordinal);
            string? pythonPath =
                Environment.GetEnvironmentVariable(PythonPathEnvironmentVariable);
            if (!string.IsNullOrWhiteSpace(pythonPath))
            {
                environment["PYTHONPATH"] = pythonPath;
            }

            var sidecar = LocalJsonlSidecarProcess.Start(new LocalJsonlSidecarDefinition(
                "mind",
                python,
                Path.GetDirectoryName(python)!,
                arguments: ["-X", "utf8", "-m", "baxy_mind"],
                environment: environment,
                allowBreakaway: false,
                standardErrorLog: Path.Combine(TraceDirectory(), StandardErrorLogName)));
            _sidecar = sidecar;
            _pumpCancellation = new CancellationTokenSource();
            var helloCompletion = new TaskCompletionSource<JsonObject>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            // Arreglos de uso real (2026-10-26): a start abandoned before the hello (the core's start failed and the
            // retry gave up on this mind) stopped waiting, and the pump's end faulted the hello with nobody left to see
            // it: one unobserved IOException per retry, «site unknown», no stack. The fault is observed here.
            _ = helloCompletion.Task.ContinueWith(
                static abandoned => _ = abandoned.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            _pump = PumpAsync(sidecar.Process, helloCompletion, _pumpCancellation.Token);
            _ = ReportEndAsync(_pump, sidecar.Process, _pumpCancellation.Token);

            JsonObject hello = await helloCompletion.Task
                .WaitAsync(handshakeCancellation.Token)
                .ConfigureAwait(false);
            if (Str(hello["protocol"]) != "baxy.mind.v1")
            {
                throw new InvalidDataException("El sidecar de mente no habla baxy.mind.v1.");
            }

            _ready = true;
            bool hasLlm = hello["models"] is JsonObject models
                && models["llm"] is JsonValue;
            JsonArray? requests = hello["requests"] as JsonArray;
            _turnAvailable = hasLlm
                && requests?.Any(static request => (string?)request == "turn.confirm") == true;
            _voiceAvailable = requests?.Any(static request => (string?)request == "voice.speak") == true;
            FactoryBehavior = hello["behavior"] is JsonObject factory
                ? (JsonObject)factory.DeepClone()
                : null;
            CardSaid?.Invoke(LocalContext.CardFit.From(hello["card"]), LocalContext.CardMemory.From(hello["cardMemory"]));
            MindStartupCatalog inputs = await catalog
                .WaitAsync(handshakeCancellation.Token)
                .ConfigureAwait(false);
            if (!await ConfigureCatalogAsync(
                    inputs.Capabilities,
                    inputs.ApplicationCatalog,
                    inputs.GameCatalog,
                    handshakeTimeout,
                    startupCancellation.Token).ConfigureAwait(false))
            {
                throw new InvalidDataException(
                    "El sidecar de mente rechazó el catálogo autenticado del core.");
            }

            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException
            || !cancellationToken.IsCancellationRequested)
        {
            await ShutdownQuietlyAsync().ConfigureAwait(false);
            return false;
        }
    }

    private async Task<bool> ConfigureCatalogAsync(
        IReadOnlyList<OperationDescriptor> capabilities,
        ApplicationCatalogSnapshot? applicationCatalog,
        GameCatalogSnapshot? gameCatalog,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        IReadOnlySet<string>? withheld = WithheldNow?.Invoke() ?? Withheld;
        ConfiguredWithheld = withheld;
        ConfiguredLanguage ??= UiLanguage.Current;
        JsonObject? cardProfile = CardProfileNow?.Invoke();
        _standInTold = StandsIn(cardProfile);
        JsonObject request = CreateCatalogConfigureRequest(
            capabilities,
            applicationCatalog,
            gameCatalog,
            Behavior,
            withheld,
            UpdatePanel.Installed,
            MemoryOffNow?.Invoke(),
            cardProfile,
            ConfiguredLanguage);
        int offered = request["capabilities"]!.AsArray().Count;
        JsonObject? reply = await RequestAsync(
            request,
            timeout,
            cancellationToken,
            returnProtocolError: true).ConfigureAwait(false);
        LastStartupFailure = MindStartupFailure.FromReply(reply);
        ReadProcessor(reply);
        bool ready = reply is not null
            && Str(reply["type"]) == "catalog.ready"
            && Number(reply["count"]) == offered;
        if (ready)
        {
            _configured = new MindStartupCatalog(capabilities, applicationCatalog, gameCatalog);
            Backend = Str(reply!["backend"]);
            PrefixTokens = reply["prefixTokens"] is JsonValue prefix && prefix.TryGetValue(out int tokens) && tokens > 0 ? tokens : null;
            Context = reply["context"] is JsonValue cells && cells.TryGetValue(out int context) && context > 0 ? context : null;
            CardShort = LocalContext.CardFound.From(reply["cardShort"]);
            // The mind's own ceiling for a turn's request, never past what a whole start may take.
            if (reply?["ceiling_s"] is JsonValue said && said.TryGetValue(out double seconds) && double.IsFinite(seconds)
                && seconds > 0 && seconds <= StartupCeiling.TotalSeconds)
            {
                _turnCeiling = TimeSpan.FromSeconds(seconds) + TurnCeilingMargin;
            }
        }

        return ready;
    }

    /// <summary>
    /// Ajuste c3 (humos del 31-10): the installed applications the core read after its hello go to the mind, with the
    /// catalog it was configured with otherwise unchanged; a list it already has sends nothing. False when the mind is
    /// not configured yet or did not take it.
    /// </summary>
    public async Task<bool> UpdateApplicationCatalogAsync(
        ApplicationCatalogSnapshot applicationCatalog,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(applicationCatalog);
        await _catalogUpdate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_configured is not { } configured || !IsReady)
            {
                return false;
            }

            if (configured.ApplicationCatalog is { } had
                && had.Verified == applicationCatalog.Verified
                && had.Complete == applicationCatalog.Complete
                && had.Names.SequenceEqual(applicationCatalog.Names, StringComparer.Ordinal))
            {
                return true;
            }

            return await ConfigureCatalogAsync(
                configured.Capabilities,
                applicationCatalog,
                configured.GameCatalog,
                timeout,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _catalogUpdate.Release();
        }
    }

    internal static JsonObject CreateCatalogConfigureRequest(
        IReadOnlyList<OperationDescriptor> capabilities,
        ApplicationCatalogSnapshot? applicationCatalog,
        GameCatalogSnapshot? gameCatalog = null,
        JsonObject? behavior = null,
        IReadOnlySet<string>? withheld = null,
        string? version = null,
        bool? memoryOff = null,
        JsonObject? cardProfile = null,
        string? language = null)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var catalog = new JsonArray();
        IReadOnlySet<string>? shown = withheld is not null && capabilities.Any(c => withheld.Contains(c.Name))
            ? FieldStepProjection.ShownThemes(withheld)
            : null;
        foreach (OperationDescriptor capability in capabilities)
        {
            if (withheld?.Contains(capability.Name) == true)
            {
                continue;
            }

            catalog.Add(Capability(capability, shown));
        }

        // ING5 (owner's decision of 2026-11-13: the language is a setting, and choosing it puts all the model reads in
        // it): the language chosen, «es» or «en» (UiLanguage.Current, or the one this mind was first configured with),
        // as a datum of the configuration and never a reading of the person's words. The mind writes its own rules and
        // the tools' texts for the model in it (harness_language, mind.use_language). The groups below go in Spanish
        // whatever it is: the mind says each by its English name. In Spanish the mind reads what it read before.
        var request = new JsonObject
        {
            ["type"] = "catalog.configure",
            ["capabilities"] = catalog,
            ["lang"] = language ?? UiLanguage.Current,
        };
        if (applicationCatalog is not null)
        {
            ContractValidator.Validate(applicationCatalog);
            var names = new JsonArray();
            foreach (string name in applicationCatalog.Names)
            {
                names.Add(name);
            }

            request["applicationCatalog"] = new JsonObject
            {
                ["version"] = applicationCatalog.Version,
                ["verified"] = applicationCatalog.Verified,
                ["complete"] = applicationCatalog.Complete,
                ["names"] = names,
            };
        }
        if (gameCatalog is not null)
        {
            ContractValidator.Validate(gameCatalog);
            var entries = new JsonArray();
            foreach (GameCatalogEntry entry in gameCatalog.Entries)
            {
                entries.Add(new JsonObject
                {
                    ["provider"] = entry.Provider,
                    ["appId"] = entry.AppId,
                    ["name"] = entry.Name,
                });
            }

            request["gameCatalog"] = new JsonObject
            {
                ["version"] = gameCatalog.Version,
                ["verified"] = gameCatalog.Verified,
                ["complete"] = gameCatalog.Complete,
                ["entries"] = entries,
            };
        }

        // Settings → Behavior: only with texts of the person's own; with none the request is the one sent before.
        if (behavior is not null)
        {
            request["behavior"] = behavior.DeepClone();
        }

        // Settings → Tools: the tools kept off, each with its English title: the mind shows each as a stub with the wire
        // name it has with every tool, and a call to one reaches the App by its operation (refused there:
        // ToolProfile.Refusal). With Completo, nothing: the request is the one sent before.
        // ESE6: one whose call the App holds with its arguments (FieldStepProjection.HeldWhole) goes whole beside its
        // title, so the mind shows its stub with the arguments its call takes.
        OperationDescriptor[] off = [.. capabilities.Where(c => withheld?.Contains(c.Name) == true)];
        if (off.Length > 0)
        {
            request["withheld"] = new JsonArray([.. off.Select(c =>
            {
                var entry = new JsonObject { ["name"] = c.Name };
                // MEM8: reading and forgetting get their stub only while the memory's switch is on (memoryOff false):
                // switched off, or not said, the request is the one sent before, byte for byte.
                if (FieldStepProjection.HasStub(c.Name) || memoryOff == false && ToolProfile.StubbedWhileMemoryOn(c.Name))
                {
                    entry["title"] = FieldStepProjection.EnglishTitle(c.Name);
                }

                // MEM8: the way off goes with its arguments while the memory is on, so its call carries its constants
                // and its risk (it runs: ToolProfile.KeptWhileMemoryOn); HeldWhole, the calls held for a «sí», unchanged.
                if (FieldStepProjection.HeldWhole(c.Name) || memoryOff == false && c.Name == ToolProfile.WayOff)
                {
                    entry["whole"] = Capability(c, shown);
                }

                return (JsonNode?)entry;
            })]);
        }

        // VER2 (10-11, 1.3.3 just installed: asked which version it is, it said it had no information on it):
        // the version this App is, from its stamp (UpdatePanel.Installed, the one Settings → General shows), with no
        // request. A development copy has none: no field. VER3 (13-11): the mind no longer says it in the system text (each
        // new number moved its answers); the model reads it when asked (assistant.status scope version, OwnReadings).
        if (!string.IsNullOrWhiteSpace(version))
        {
            request["baxyVersion"] = version;
        }

        // REM7 (REV15 D-1): beside a memory call held whole, the switch as the App read it, so the mind's fact says that
        // and not more (mind.MEMORY_HELD_FACT); with none held, nothing: the request is the one sent before.
        // MEM8: and beside a memory stub shown only while the switch is on, so the mind says it on (revisión ciega #3).
        if (memoryOff is { } switchedOff && off.Any(c => FieldStepProjection.HeldWhole(c.Name)
            && MemoryOperationProtector.IsMemoryOperation(c.Name)
            || !switchedOff && ToolProfile.StubbedWhileMemoryOn(c.Name)))
        {
            request["memoryOff"] = switchedOff;
        }

        // VRAM4B: the profile is one this run's start took for the card, not the person's choice: the mind says it as a
        // fact of this PC (mind.CARD_PROFILE_FACT). With none, nothing: the request is the one sent before.
        if (cardProfile is not null)
        {
            request["cardProfile"] = cardProfile.DeepClone();
        }

        return request;
    }

    /// <summary>
    /// The person's words open a turn; the model answers with its first move. <paramref name="pendingConfirmation"/> is
    /// the call that waits for their «sí» when one does (its operation, and its arguments unless it is a memory call).
    /// </summary>
    public Task<MindStep?> DecideAsync(
        string text,
        JsonObject? pendingConfirmation,
        CancellationToken cancellationToken,
        TimeSpan waited = default,
        JsonObject? front = null,
        JsonArray? named = null,
        JsonArray? ringing = null,
        JsonArray? routines = null,
        int? memoryRecords = null,
        JsonObject? dialog = null) =>
        TurnRequestAsync(StandInOver(DecideRequest(text, pendingConfirmation, waited, front, named, ringing, routines,
            memoryRecords, dialog), _standInTold, CardProfileNow?.Invoke()), cancellationToken);

    /// <summary>PERF2 (RVS13 A4: the person chose in Settings → Tools the profile that runs, nothing is relaunched, and the
    /// clock line kept saying they chose another): the stand-in the catalog was configured with (<paramref name="told"/>)
    /// is over by the profile's fact now (<paramref name="cardProfile"/>), said in each turn until the next configure; with
    /// none told, the request is the one sent before.</summary>
    internal static JsonObject StandInOver(JsonObject request, bool told, JsonObject? cardProfile)
    {
        if (told && !StandsIn(cardProfile))
        {
            request["standInOver"] = true;
        }

        return request;
    }

    private static bool StandsIn(JsonObject? cardProfile) =>
        cardProfile?["chosen"] is JsonValue chosen && chosen.TryGetValue(out bool theirs) && theirs;

    /// <summary>
    /// Uso 104 (F41, a greeting at 9.2 s with 8 s nothing traced): <paramref name="waited"/> is how long the person's
    /// words had been in the App when it asked the mind; the mind's trace keeps it beside its own wait (app_ms, before_ms).
    /// Encargo 119: <paramref name="front"/> is the window in front of the person when the words arrived (title, process),
    /// and <paramref name="named"/> the open windows their words name. ALR1: <paramref name="ringing"/> the alarms and
    /// reminders ringing now in this App (id, kind, title, clock), the ones schedule.alarms stop and snooze answer.
    /// RUT1: <paramref name="routines"/> the person's routines (documentacion/RUTINAS.md §5); none sent is none kept.
    /// MEM8C (REV20 M-1): <paramref name="memoryRecords"/> how many records BAXY's memory keeps as the App knows it this
    /// turn (ToolProfile.MemoryRecords: none after a change), for the mind's check only (answer_check «memory_off_empty»),
    /// never its prompt; none sent is not known. GUA6: <paramref name="dialog"/> the dialog a close stopped at that
    /// the App checked is still waiting now (window, appId, title, buttons; WaitingDialog); none sent is none waiting.
    /// </summary>
    internal static JsonObject DecideRequest(
        string text, JsonObject? pendingConfirmation, TimeSpan waited, JsonObject? front = null, JsonArray? named = null,
        JsonArray? ringing = null, JsonArray? routines = null, int? memoryRecords = null, JsonObject? dialog = null)
    {
        // Steam (2026-11-04): the interface's language, so the mind's voice knows it before the reply comes; the mind
        // keeps this one out of the model's prompt (ING5: what the model reads follows the one its catalog was
        // configured with, CreateCatalogConfigureRequest).
        var request = new JsonObject
        {
            ["type"] = "turn.decide",
            ["text"] = text,
            ["lang"] = UiLanguage.Current,
            ["waitedMs"] = (long)waited.TotalMilliseconds,
        };
        if (pendingConfirmation is not null)
        {
            request["pendingConfirmation"] = pendingConfirmation;
        }

        if (front is not null)
        {
            request["front"] = front;
        }

        if (named is { Count: > 0 })
        {
            request["named"] = named;
        }

        if (ringing is { Count: > 0 })
        {
            request["ringing"] = ringing;
        }

        if (routines is { Count: > 0 })
        {
            request["routines"] = routines;
        }

        if (memoryRecords is { } kept)
        {
            request["memoryRecords"] = kept;
        }

        if (dialog is not null)
        {
            request["dialog"] = dialog;
        }

        return request;
    }

    /// <summary>One capability as catalog.configure tells it to the mind; <paramref name="shown"/> are the themes a tool
    /// profile keeps (FieldStepProjection.ShownThemes), null with none.</summary>
    internal static JsonObject Capability(OperationDescriptor capability, IReadOnlySet<string>? shown = null)
    {
        ArgumentNullException.ThrowIfNull(capability);
        var tool = new JsonObject
        {
            ["name"] = capability.Name,
            ["description"] = capability.Description,
            ["argumentsSchema"] = JsonNode.Parse(
                capability.ArgumentsSchema.GetRawText()),
            ["risk"] = capability.Risk,
            // Feria 2026-10-27: what the model may say it can do (mind.py, AREAS), as the panel «Qué puedo hacer»; with a
            // tool profile, only the themes it keeps (FieldStepProjection.ShownThemes).
            ["group"] = shown is null || shown.Contains(FieldStepProjection.Group(capability.Name))
                ? FieldStepProjection.Group(capability.Name) : null,
            // P2.41: the modes in which the kernel asks the person before it runs, whatever its arguments; the mind's
            // doubt asks in words only about a call the kernel would run unasked (mind.py, _unasked).
            ["confirms"] = new JsonArray([.. Enum.GetValues<ConfirmationMode>()
                .Where(mode => RiskPolicy.Evaluate(ProductCatalog.ToPolicyRisk(capability.Risk), mode, capability.Name)
                    == PolicyDecision.RequireConfirmation)
                .Select(static mode => (JsonNode?)mode.ToString().ToLowerInvariant())]),
        };
        if (capability.Effects is { } effects)
        {
            // Al máximo 5.1: «corrige» never fills a tool with one (mind.py, CORRECTABLE_RISKS).
            tool["effects"] = new JsonArray([.. effects.Select(static effect => (JsonNode?)effect)]);
        }

        if (RepeatFact(capability.Name) is { } adds)
        {
            // REPE1: whether the same call made again adds another effect (mind.py, _effect_done); never in the tools.
            tool["addsOnRepeat"] = adds;
        }

        return tool;
    }

    /// <summary>
    /// REPE1: what catalog.configure says of an operation with an effect to observe when its same call is made again:
    /// true (each adds another effect), false (it would do the same thing once more) or the conditions on its arguments
    /// of which one must hold (ProductOperationDescriptor.AddsOnRepeat); null for any other, which says nothing.
    /// </summary>
    internal static JsonNode? RepeatFact(string operation)
    {
        if (!ProductCatalog.TryGet(operation, out ProductOperationDescriptor? descriptor)
            || !descriptor.RequiresObservedEffect || descriptor.Risk == OperationRisks.ReadOnly)
        {
            return null;
        }

        if (descriptor.AddsOnRepeat is not { } repeat)
        {
            return JsonValue.Create(false);
        }

        if (repeat.When.Count == 0)
        {
            return JsonValue.Create(true);
        }

        return new JsonArray([.. repeat.When.Select(static condition => (JsonNode?)new JsonObject
        {
            ["argument"] = condition.Argument,
            [condition.Kind] = condition.Expected is { } expected ? JsonValue.Create(expected) : JsonValue.Create(true),
        })]);
    }

    /// <summary>
    /// The verified result of the model's last call goes back to it; it answers with its next move. With
    /// <paramref name="final"/> the step budget is spent and the model answers in words from what the results show.
    /// TPV7: <paramref name="toolOn"/> is the tool the person's «sí» just turned on in their profile (Capability): the
    /// mind puts it whole in its stub's place for this turn's next request (mind.py, Mind.tool_on).
    /// </summary>
    public Task<MindStep?> ContinueAsync(
        string observation,
        bool final,
        bool beat,
        CancellationToken cancellationToken,
        JsonObject? toolOn = null)
    {
        var request = new JsonObject
        {
            ["type"] = "turn.continue", ["observation"] = observation, ["final"] = final, ["beat"] = beat,
        };
        if (toolOn is not null)
        {
            request["toolOn"] = toolOn;
        }

        return TurnRequestAsync(request, cancellationToken);
    }

    /// <summary>The heartbeat: the moment as the App observed it; the model decides whether to intervene.</summary>
    public Task<MindStep?> BeatAsync(JsonObject context, CancellationToken cancellationToken) =>
        TurnRequestAsync(new JsonObject { ["type"] = "turn.beat", ["context"] = context }, cancellationToken);

    /// <summary>The heartbeat's turn ended: what it did joins the conversation unless it was silence.</summary>
    public async Task<bool> EndBeatAsync(CancellationToken cancellationToken)
    {
        JsonObject? reply = await RequestAsync(
            new JsonObject { ["type"] = "turn.beat.end" },
            TurnRequestTimeout,
            cancellationToken).ConfigureAwait(false);
        return reply is not null && Str(reply["type"]) == "turn.beat.ended";
    }

    /// <summary>
    /// The person's turn has been silent long enough for a notice (<see cref="SilenceNotice"/>): the phrase the model
    /// writes for the call the App is running, trimmed, or null when the mind has none now.
    /// </summary>
    internal async Task<string?> NoticeAsync(CancellationToken cancellationToken)
    {
        if (!IsTurnAvailable)
        {
            return null;
        }

        JsonObject? reply = await RequestAsync(
            new JsonObject { ["type"] = "turn.notice", ["lang"] = UiLanguage.Current },
            TurnRequestTimeout,
            cancellationToken).ConfigureAwait(false);
        NoticesAreSlow = reply is not null && Flag(reply["slow"]) == true;
        return reply is not null && Str(reply["type"]) == "turn.notice.result"
            && Str(reply["notice"]) is { } notice && !string.IsNullOrWhiteSpace(notice)
                ? notice.Trim()
                : null;
    }

    /// <summary>SAL1: the start's greeting the model writes from <paramref name="ask"/> (StartGreeting), or null when it
    /// wrote none within <paramref name="budget"/>. What it wrote is not checked (the owner's order).</summary>
    internal async Task<string?> GreetAsync(string ask, TimeSpan budget, CancellationToken cancellationToken)
    {
        if (!IsTurnAvailable)
        {
            return null;
        }

        JsonObject? reply = await RequestAsync(
            new JsonObject { ["type"] = "turn.greet", ["ask"] = ask, ["seconds"] = budget.TotalSeconds },
            budget + TimeSpan.FromSeconds(5),
            cancellationToken).ConfigureAwait(false);
        return reply is not null && Str(reply["type"]) == "turn.greeted"
            && Str(reply["greeting"]) is { } greeting && !string.IsNullOrWhiteSpace(greeting)
                ? greeting.Trim()
                : null;
    }

    /// <summary>The person pressed Sí or No: their answer enters the conversation as the confirmation call.</summary>
    public Task<MindStep?> ConfirmAsync(bool approve, string label, CancellationToken cancellationToken) =>
        TurnRequestAsync(
            new JsonObject { ["type"] = "turn.confirm", ["approve"] = approve, ["label"] = label },
            cancellationToken);

    /// <summary>The session's conversation as the mind holds it (calls and results included), or null.</summary>
    public async Task<JsonArray?> SessionExportAsync(CancellationToken cancellationToken)
    {
        JsonObject? reply = await RequestAsync(
            new JsonObject { ["type"] = "session.export" },
            TurnRequestTimeout,
            cancellationToken).ConfigureAwait(false);
        return reply is not null && Str(reply["type"]) == "session.exported" && reply["conversation"] is JsonArray conversation
            ? (JsonArray)conversation.DeepClone()
            : null;
    }

    /// <summary>The model's name for a conversation that closed, from its exported conversation (session.title,
    /// src/baxy_mind Mind.title_of), or null when the mind gave none (none usable, a request waited, or it failed).</summary>
    public async Task<string?> SessionTitleAsync(JsonArray conversation, CancellationToken cancellationToken, bool open = false) =>
        (await SessionTitleAnswerAsync(conversation, cancellationToken, open).ConfigureAwait(false)).Title;

    /// <summary>The same, and whether the model answered the ask (VISTA3, RVL29 A2): the name when it gave one, and
    /// <c>Answered</c> true when it answered at all, with a subject or with none yet. An ask that was too early, gave way to
    /// a request or failed is not an answer. A mind that says nothing of it is taken as answering when it named.</summary>
    public async Task<(string? Title, bool Answered)> SessionTitleAnswerAsync(JsonArray conversation,
        CancellationToken cancellationToken, bool open = false)
    {
        var request = new JsonObject { ["type"] = "session.title", ["conversation"] = conversation.DeepClone() };
        if (open)
        {
            // VISTA1: the conversation is still going on; the mind may leave it with no name yet.
            request["open"] = true;
        }

        JsonObject? reply = await RequestAsync(
            request,
            TurnRequestTimeout,
            cancellationToken).ConfigureAwait(false);
        if (reply is null || Str(reply["type"]) != "session.titled")
        {
            return (null, false);
        }

        string? name = Str(reply["title"]) is { } title && !string.IsNullOrWhiteSpace(title) ? title.Trim() : null;
        bool answered = name is not null
            || (reply["answered"] is JsonValue flag && flag.TryGetValue(out bool said) && said);
        return (name, answered);
    }

    /// <summary>Gives the mind a kept session's conversation back, exactly as it was exported.</summary>
    public async Task<bool> SessionLoadAsync(JsonArray conversation, CancellationToken cancellationToken)
    {
        JsonObject? reply = await RequestAsync(
            new JsonObject { ["type"] = "session.load", ["conversation"] = conversation.DeepClone() },
            TurnRequestTimeout,
            cancellationToken).ConfigureAwait(false);
        return reply is not null && Str(reply["type"]) == "session.ready";
    }

    /// <summary>The person had BAXY forget everything or deleted every conversation: the mind's trace, its archive and
    /// the slot states a vision question set aside go (trace.forget, src/baxy_mind). Whether the mind said none is left.
    /// </summary>
    public async Task<bool> TraceForgetAsync(CancellationToken cancellationToken)
    {
        JsonObject? reply = await RequestAsync(
            new JsonObject { ["type"] = "trace.forget" },
            TurnRequestTimeout,
            cancellationToken).ConfigureAwait(false);
        bool cleared = reply is not null && Str(reply["type"]) == "trace.forgotten" && Flag(reply["cleared"]) == true;
        // P0.12: the mind's stderr log names the request that failed and its error, as the trace does: it goes with it.
        return (_sidecar?.ForgetStandardError()
            ?? BoundedStandardErrorLog.ForgetFiles(Path.Combine(TraceDirectory(), StandardErrorLogName))) && cleared;
    }

    /// <summary>The mind's trace folder, as the mind resolves it (src/baxy_mind/__main__.py, trace_dir).</summary>
    internal static string TraceDirectory() =>
        Environment.GetEnvironmentVariable(TraceDirectoryEnvironmentVariable) is { } given
            && !string.IsNullOrWhiteSpace(given)
                ? given.Trim()
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BAXY", "renew");

    /// <summary>Push-to-talk let go: the direct request being heard ends now.</summary>
    public async Task<bool> VoiceReleaseAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        JsonObject? reply = await RequestAsync(
            new JsonObject { ["type"] = "voice.release" },
            timeout,
            cancellationToken).ConfigureAwait(false);
        return reply is not null && Str(reply["type"]) == "voice.released";
    }

    /// <summary>A new conversation: the model forgets the session's turns.</summary>
    public async Task<bool> NewSessionAsync(CancellationToken cancellationToken)
    {
        JsonObject? reply = await RequestAsync(
            new JsonObject { ["type"] = "session.new" },
            TurnRequestTimeout,
            cancellationToken).ConfigureAwait(false);
        return reply is not null && Str(reply["type"]) == "session.ready";
    }

    private async Task<MindStep?> TurnRequestAsync(JsonObject request, CancellationToken cancellationToken)
    {
        if (!IsTurnAvailable)
        {
            return null;
        }

        return ParseStep(await RequestAsync(request, TurnWindow, cancellationToken,
            returnProtocolError: true, ceiling: TurnCeiling).ConfigureAwait(false));
    }

    internal static MindStep? ParseStep(JsonObject? reply)
    {
        if (reply is not null && Str(reply["type"]) == "error")
        {
            return new MindStep(MindStep.Error, null, null, ShellTrace.SanitizeLabel(Str(reply["code"])));
        }

        if (reply is null || Str(reply["type"]) != "turn.result")
        {
            return null;
        }

        switch (Str(reply["kind"]))
        {
            // A name the model made up keeps the wire's «_» (the mind gives back the dotted name only of a catalog
            // tool): it goes on to the loop, which answers unknown_operation for the model to read, instead of the turn
            // failing with decision_unavailable.
            case "action" when Str(reply["operation"]) is { Length: > 0 and <= 256 } operation
                && operation.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'):
                return new MindStep(
                    "action",
                    operation,
                    reply["arguments"]?.DeepClone() as JsonObject ?? new JsonObject(),
                    string.Empty,
                    reply["unsure"] is JsonValue unsure && unsure.TryGetValue(out bool flagged) && flagged,
                    reply["theirYes"] is JsonValue theirs && theirs.TryGetValue(out bool yes) && yes,
                    reply["recalled"] is JsonValue recalled && recalled.TryGetValue(out bool fromMemory) && fromMemory,
                    reply["unnamed"] is JsonValue unnamed && unnamed.TryGetValue(out bool again) && again);
            case "clarify" when Str(reply["question"]) is { Length: > 0 } question:
                return new MindStep("question", null, null, question.Trim());
            case "conversation" when Str(reply["reply"]) is { Length: > 0 } text:
                return new MindStep("reply", null, null, text.Trim());
            case "silence":
                return new MindStep("silence", null, null, string.Empty);
            default:
                return null;
        }
    }

    /// <param name="echoCancel">The owner's «Quitar lo que suena en el PC» (<see cref="FieldSettings.EchoCancel"/>):
    /// whether the mind takes what the PC plays out of the microphone.</param>
    /// <param name="bargeIn">The owner's «Interrumpir diciendo "Baxy"» (<see cref="FieldSettings.BargeIn"/>): whether the
    /// mind listens for the wake word while BAXY speaks.</param>
    public async Task<bool> VoiceStartAsync(
        string mode,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        bool echoCancel = true,
        bool bargeIn = true)
    {
        if (mode is not ("direct" or "wake"))
        {
            return false;
        }

        // 2026-10-22, review of the App: a start whose answer did not come in time (or that its caller gave up on) still
        // opens the microphone in the mind once it runs, while the App takes it as failed; a stop queued right behind
        // it closes it. A start the mind answered, even refusing it, needs none.
        JsonObject? reply;
        try
        {
            reply = await RequestAsync(
                new JsonObject { ["type"] = "voice.start", ["mode"] = mode, ["echoCancel"] = echoCancel, ["bargeIn"] = bargeIn },
                timeout,
                cancellationToken,
                returnProtocolError: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ = await VoiceStopAsync(timeout, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (reply is null)
        {
            _ = await VoiceStopAsync(timeout, CancellationToken.None).ConfigureAwait(false);
            return false;
        }

        bool started = Str(reply["type"]) == "voice.started"
            && Str(reply["mode"]) == mode;
        if (started)
        {
            Volatile.Write(ref _echoOff, Flag(reply["echoOff"]) ?? false);
        }

        return started;
    }

    public async Task<bool> VoiceStopAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        JsonObject? reply = await RequestAsync(
            new JsonObject { ["type"] = "voice.stop" },
            timeout,
            cancellationToken).ConfigureAwait(false);
        return reply is not null && Str(reply["type"]) == "voice.stopped";
    }

    public async Task<MindVoiceStatus?> VoiceStatusAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        JsonObject? reply = await RequestAsync(
            new JsonObject { ["type"] = "voice.status" },
            timeout,
            cancellationToken).ConfigureAwait(false);
        if (reply is null
            || Str(reply["type"]) != "voice.status.result"
            || reply["status"] is not JsonObject status)
        {
            return null;
        }

        return new MindVoiceStatus(
            Flag(status["available"]) ?? false,
            Flag(status["input"]) ?? false,
            Flag(status["stt"]) ?? false,
            Flag(status["pending"]) ?? false,
            Flag(status["wake"]),
            Flag(status["tts"]),
            status["memory"] is JsonObject memory
                && memory["needMb"] is JsonValue need && need.TryGetValue(out int needMb)
                && memory["leftMb"] is JsonValue left && left.TryGetValue(out int leftMb)
                ? new MindVoiceMemory(needMb, leftMb)
                : null);
    }

    public async Task<bool> VoiceSpeakAsync(
        string text,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        bool notice = false,
        bool follow = false,
        int listen = 0)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 8_192)
        {
            return false;
        }

        // Steam (2026-11-04): the voice speaks the interface's language (UiLanguage); a mind that does not read «lang»
        // speaks Spanish, as before.
        var request = new JsonObject { ["type"] = "voice.speak", ["text"] = text, ["lang"] = UiLanguage.Current };
        if (notice)
        {
            // The voice tells the silence notice (SilenceNotice) by this mark, not by its words.
            request["notice"] = true;
        }

        if (follow)
        {
            // B: the words ask the person something; once BAXY falls silent the ear listens a few seconds without
            // «Baxy» (Voice.follow). The App marks it by the line's route, never by its words.
            request["follow"] = true;
        }

        if (listen > 0)
        {
            // Conversación continua: once BAXY falls silent the ear listens these seconds without «Baxy», and what is
            // said is a request as any other (the App sends it by the line's route, never by its words).
            request["listen"] = listen;
        }

        JsonObject? reply = await RequestAsync(
            request,
            timeout,
            cancellationToken).ConfigureAwait(false);
        if (reply is not null && Str(reply["type"]) == "voice.speak.result" && Flag(reply["speaks"]) == false)
        {
            // uso-82: the voice failed after the hello (its files were there, its load was not); nothing is asked of it
            // or waited for from now on, as with a mind whose hello did not offer it.
            _voiceAvailable = false;
        }

        return reply is not null
            && Str(reply["type"]) == "voice.speak.result"
            && Flag(reply["accepted"]) == true;
    }

    public async Task<bool> VoiceCancelAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        JsonObject? reply = await RequestAsync(
            new JsonObject { ["type"] = "voice.cancel" },
            timeout,
            cancellationToken).ConfigureAwait(false);
        return reply is not null && Str(reply["type"]) == "voice.cancelled";
    }

    /// <summary>Reparo 1 (revisión de cand-1511c): the window after BAXY's answer closes if nobody has started to speak
    /// in it (an alarm due, a line of the App's own, «Conversación continua» turned off); what BAXY says goes on.</summary>
    public Task VoiceCancelListenAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        RequestAsync(new JsonObject { ["type"] = "voice.cancel_listen" }, timeout, cancellationToken);

    private async Task<JsonObject?> RequestAsync(
        JsonObject request,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        bool returnProtocolError = false,
        TimeSpan? ceiling = null)
    {
        // Cancellation and speech are handled by the sidecar apart from model work and never wait for an inference.
        // 2026-10-22, review of the App: so are releasing push-to-talk and reading the voice's state (the mind answers
        // them on its reader, __main__.py), which here still queued behind a turn: a release let go of late.
        // MEN1-M5 (AMD2 §7, 2026-11-10): nor does the name of the conversation that closed hold the lock. The mind leaves
        // it within 50 ms of another request waiting (Mind.title_of, gives_way; measured 0.036 s against 5.6 s), but the
        // typed turn waited here and never reached the mind's queue, so the name ran to its end (6 s on an RX 7600). The
        // mind still works one request at a time, in the order they are written; the name carries its own conversation.
        if (Str(request["type"]) is "voice.cancel" or "voice.cancel_listen" or "voice.speak" or "voice.release"
            or "voice.status" or "session.title")
        {
            return await SendRequestAsync(request, timeout, returnProtocolError, ceiling,
                cancellationToken).ConfigureAwait(false);
        }

        await _requestLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SendRequestAsync(request, timeout, returnProtocolError, ceiling,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _requestLock.Release();
        }
    }

    private async Task<JsonObject?> SendRequestAsync(
        JsonObject request,
        TimeSpan timeout,
        bool returnProtocolError,
        TimeSpan? ceiling,
        CancellationToken cancellationToken)
    {
        if (!IsReady)
        {
            return null;
        }

        string requestId = Interlocked.Increment(ref _requestSequence)
            .ToString(CultureInfo.InvariantCulture);
        request["id"] = requestId;
        string requestType = Str(request["type"]) ?? "unknown";
        string traceId = ShellTraceSink.TurnId;
        ShellTraceSink.Record(ShellTraceScopes.Turn, traceId, "mind.request.start",
            $"{requestType}.id.{requestId}.budget_ms.{(long)timeout.TotalMilliseconds}");
        var completion = new TaskCompletionSource<JsonObject>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(requestId, completion))
        {
            return null;
        }

        CancellationTokenSource? timeoutSource = null;
        // However long its model advances, a request with a ceiling ends there, as past its window.
        using CancellationTokenSource? ceilingSource = ceiling is { } limit ? new CancellationTokenSource(limit) : null;
        bool timeoutExpired() => timeoutSource?.IsCancellationRequested == true
            || ceilingSource?.IsCancellationRequested == true;
        try
        {
            byte[] utf8Line = SerializeRequestToUtf8(request);
            if (utf8Line.Length > MaximumLineBytes)
            {
                return null;
            }

            LocalJsonlSidecarProcess? sidecar = _sidecar;
            Process? process = sidecar?.Process;
            if (sidecar is null || process is null || process.HasExited)
            {
                _ready = false;
                return null;
            }

            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await sidecar.WriteUtf8LineAsync(utf8Line, cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            timeoutSource = new CancellationTokenSource(timeout);
            _windows[requestId] = (timeoutSource, timeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, timeoutSource.Token, ceilingSource?.Token ?? CancellationToken.None);
            JsonObject reply = await completion.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            if (Str(reply["type"]) != "error")
            {
                return reply;
            }

            // P0.12: an error the mind answered left no trace; its code is a label (anything else reads «invalid»).
            ShellTraceSink.Record(ShellTraceScopes.Turn, traceId, "mind.request.error",
                $"{ShellTrace.SanitizeLabel(Str(reply["code"]))}.{requestType}.id.{requestId}");
            return returnProtocolError ? reply : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException
            || !cancellationToken.IsCancellationRequested)
        {
            string failure = ClassifyRequestFailure(exception, timeoutExpired);
            if (InvalidatesMind(failure, requestType) && _ready)
            {
                _ready = false;
                ReadyLost?.Invoke(new MindLoss(failure, requestType));
            }

            ShellTraceSink.Record(ShellTraceScopes.Turn, traceId,
                "mind.request.failed", $"{failure}.{requestType}.id.{requestId}");
            return null;
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
            _windows.TryRemove(requestId, out _);
            timeoutSource?.Dispose();
        }
    }

    /// <summary>
    /// The honest name of a failed request: its own deadline expired
    /// (<c>request_timeout</c>), the mind closed under it (<c>mind_closed</c>,
    /// the reader cancels every pending reply when the sidecar ends, as at app
    /// close), or the transport failed (<c>request_io</c>).
    /// </summary>
    internal static string ClassifyRequestFailure(Exception exception, Func<bool> timeoutExpired) =>
        exception is not OperationCanceledException ? "request_io"
            : timeoutExpired() ? "request_timeout"
            : "mind_closed";

    /// <summary>
    /// Whether a failed request means the model transport can no longer be
    /// trusted. A late voice reply (status, speech, start, stop, cancel) is
    /// not a dead mind: the late reply is discarded and the next turn goes
    /// through (2026-10-08, v2-s02: a slow voice.status relaunched the mind
    /// three times). A closed mind was already marked by its reader. Nor is a late turn.notice: it waits behind the
    /// turn's own decision, which may write a long document (feria 2026-10-27). Nor a late session.title (MEN1-M5):
    /// written outside the request lock, its seconds count while the mind is still on the request before it. Nor a late
    /// session.export (PEQ1, grupo 24: a real session's mind was relaunched, 15 s with none, by an export that waited
    /// behind the mind's own voice work): it only reads what the mind holds, the conversation stays as last kept
    /// (FieldProductChannel.SaveCurrentAsync), and the next turn still finds out whether the mind is alive.
    /// </summary>
    internal static bool InvalidatesMind(string failure, string requestType) =>
        failure switch
        {
            "request_io" => true,
            "request_timeout" => !requestType.StartsWith("voice.", StringComparison.Ordinal)
                && requestType is not ("turn.notice" or "session.title" or "session.export"),
            _ => false,
        };

    // Revisión de calidad (2026-10-25): a field of the mind's line that is not of its type is no value, never an
    // exception (a cast threw out of the reader, which ended with the mind still running, and out of the request).
    private void ReadProcessor(JsonObject? message)
    {
        if (message?["onProcessor"] is JsonValue value && value.TryGetValue(out bool onProcessor))
        {
            ComputesOnProcessor = onProcessor;
        }
    }

    private static string? Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static bool? Flag(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out bool flag) ? flag : null;

    private static int? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out int number) ? number : null;

    internal static byte[] SerializeRequestToUtf8(JsonObject request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return JsonSerializer.SerializeToUtf8Bytes(request);
    }

    private async Task PumpAsync(
        Process process,
        TaskCompletionSource<JsonObject> helloCompletion,
        CancellationToken cancellationToken)
    {
        try
        {
            var reader = new BoundedUtf8LineReader(
                process.StandardOutput.BaseStream,
                MaximumLineBytes);
            while (!cancellationToken.IsCancellationRequested)
            {
                BoundedUtf8Line? line = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (line.Value.TooLarge || line.Value.Utf8 is not { } utf8)
                {
                    continue;
                }

                JsonObject? message;
                try
                {
                    message = JsonNode.Parse(utf8) as JsonObject;
                }
                catch (JsonException)
                {
                    continue;
                }

                if (message is null)
                {
                    continue;
                }

                switch (Str(message["type"]))
                {
                    case "hello":
                        helloCompletion.TrySetResult(message);
                        continue;
                    case "voice.transcript":
                        if (Str(message["text"]) is { Length: > 0 } transcript)
                        {
                            TranscriptReceived?.Invoke(transcript,
                                message["unsure"] is JsonValue unsure && unsure.TryGetValue(out bool doubted) && doubted,
                                message["continuous"] is JsonValue continuous && continuous.TryGetValue(out bool inChain)
                                    && inChain ? HeardWindow.Continuous
                                    : message["follow"] is JsonValue follow && follow.TryGetValue(out bool answered)
                                        && answered ? HeardWindow.FollowUp : HeardWindow.None);
                        }

                        continue;
                    case "voice.event":
                        VoiceEventReceived?.Invoke(message);
                        continue;
                    case "progress":
                        // Uso 84: the mind's model advanced through its prompt prefix (the warm-up of a
                        // catalog.configure, llm_server.py read_prefix), or uso-124 through a turn's prompt or answer
                        // (LlmServer._advance): that request has its whole window again.
                        if (Str(message["id"]) is { Length: > 0 } advancing
                            && _windows.TryGetValue(advancing, out var window))
                        {
                            try
                            {
                                window.Deadline.CancelAfter(window.Window);
                            }
                            catch (ObjectDisposedException)
                            {
                                // The request ended meanwhile.
                            }

                            ModelAdvanced?.Invoke();
                        }

                        ReadProcessor(message);
                        if (Number(message["done"]) is { } done && Number(message["total"]) is { } total)
                        {
                            ModelReading?.Invoke(new MindModelReading(
                                done, total, Number(message["secondsLeft"]), ComputesOnProcessor == true));
                        }

                        continue;
                }

                if (Str(message["id"]) is { Length: > 0 } id
                    && _pending.TryRemove(id, out var completion))
                {
                    completion.TrySetResult(message);
                }
            }
        }
        catch (Exception)
        {
            // The pump never throws: the mind becomes unavailable and every request returns null.
        }
        finally
        {
            _ready = false;
            helloCompletion.TrySetException(
                new IOException("El sidecar de mente terminó antes del saludo."));
            foreach (var pending in _pending)
            {
                if (_pending.TryRemove(pending.Key, out var completion))
                {
                    completion.TrySetCanceled(CancellationToken.None);
                }
            }
        }
    }

    // Feria 2026-10-27: the output can end a moment before the process does; its exit code is waited for that moment,
    // never when this side ended it (its shutdown releases the process meanwhile). Whoever shows the mind is told either way.
    private async Task ReportEndAsync(Task pump, Process process, CancellationToken shutdown)
    {
        await pump.ConfigureAwait(false);
        int? exitCode = null;
        try
        {
            if (!shutdown.IsCancellationRequested)
            {
                using var exited = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await process.WaitForExitAsync(exited.Token).ConfigureAwait(false);
                exitCode = process.ExitCode;
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException
            or Win32Exception or NotSupportedException)
        {
            // Still running (its reader failed), or already released: no exit code to tell.
        }
        finally
        {
            ReadyLost?.Invoke(new MindLoss(MindLoss.ProcessEnded, ExitCode: exitCode));
        }
    }

    private async Task ShutdownQuietlyAsync()
    {
        _ready = false;
        Task? pump = _pump;
        _pump = null;
        CancellationTokenSource? pumpCancellation = _pumpCancellation;
        _pumpCancellation = null;
        LocalJsonlSidecarProcess? sidecar = _sidecar;
        _sidecar = null;
        pumpCancellation?.Cancel();
        try
        {
            if (sidecar is not null)
            {
                await sidecar.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            await ObservePumpAsync(pump).ConfigureAwait(false);
            pumpCancellation?.Dispose();
        }
    }

    private static async Task ObservePumpAsync(Task? pump)
    {
        if (pump is null)
        {
            return;
        }

        try
        {
            await pump.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Pump failures never prevent closing the owned sidecar.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await ShutdownQuietlyAsync().ConfigureAwait(false);
        _writeLock.Dispose();
    }
}
