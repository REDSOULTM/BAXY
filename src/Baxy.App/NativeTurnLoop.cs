using System.Diagnostics;
using System.Text.Json.Nodes;
using Baxy.Contracts;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.Infrastructure;
using Baxy.Security.Windows;

namespace Baxy.App;

/// <summary>One call the model made and what came of it, for the trace, the benches' audit against the journal and
/// the view's step chips. <paramref name="Id"/> names the call from its start (<see cref="NativeTurnLoop.Host.StepStarted"/>);
/// <paramref name="Sent"/>: the call reached its provider (it may have had an effect, or sent something out).
/// <paramref name="Asked"/>: it ran after the person said «sí» to this exact invocation (a confirmation or a proposal).</summary>
internal sealed record NativeTurnStep(
    string Operation,
    JsonObject Arguments,
    string Status,
    bool Verified,
    string? ErrorCode,
    long ElapsedMs,
    string Observation,
    string Id = "",
    bool Sent = false,
    bool Asked = false);

/// <summary>A call waiting for the person's Sí or No, as its question is published (the view's card).
/// <paramref name="EffectStarted"/>: the kernel asks again for a call whose earlier attempt may have happened
/// (reconciliationRequired). <paramref name="Cause"/>: why the person's own turn held it (NetworkEgress's code).</summary>
internal sealed record NativeTurnConfirmation(
    string Operation,
    JsonObject Arguments,
    string Risk,
    DateTimeOffset ExpiresUtc,
    bool Proposal,
    bool EffectStarted = false,
    string? Cause = null,
    string? Shown = null);

/// <summary>
/// BAXY Renew's harness: the native tool loop (BFCL multi-turn, Qwen function calling, OpenAI Agents run loop). The
/// model decides every move. Each call it makes goes to the kernel, which authorizes it (risk and confirmation), and to
/// the provider, which executes and verifies it; the verified result goes back to the model as that call's result, and
/// the model calls again or answers. What the person reads and hears is what the model wrote: this class publishes it
/// as it is and never words, rewrites or vetoes anything.
/// <para>
/// A risky call the kernel challenges waits for the person: the model asks, and the answer comes back as the
/// <c>confirm_pending</c> call (by voice or text the model reads the answer; the Sí and No buttons are that call
/// directly). The kernel's token is bound to the exact invocation it challenged; anything else the person asks drops it,
/// and so does a line of a later turn that is not its question: the person's words answer only BAXY's last question.
/// </para>
/// <para>
/// The heartbeat (owner, 2026-10-15) runs the same loop in a turn nobody asked for: a call that is not harmless and
/// reversible (<see cref="BeatProposes"/>: a risk other than read_only or low_reversible, or one of the catalog's
/// <see cref="OperationEffects"/>) is held as a proposal and never reaches the kernel until the person says «sí» to that
/// exact invocation; any other call runs. A heartbeat never starts while a confirmation waits for the person.
/// </para>
/// <para>
/// In a turn the person opened, a call that sends an address that carries something, or an IP or a port, to a host
/// nobody gave, or launches a game they did not name (<see cref="NetworkEgress"/>), is held the same way, and asks as a
/// confirmation.
/// </para>
/// <para>
/// A turn the person opened that has published nothing <see cref="SilenceNotice.After"/> after their words or press
/// arrived says the notice the model writes for the call it waits for, again while it stays silent
/// (<see cref="SilenceNotice"/>); the model's decisions are untouched by it.
/// </para>
/// </summary>
internal sealed class NativeTurnLoop
{
    private static readonly TimeSpan OperationTimeout = TimeSpan.FromSeconds(30);

    // AUT2: an update downloads what changed inside its call, with BAXY open, while the App says how far it is
    // (FieldProductChannel, UpdateProgress); its answer is waited for as the Settings button waits for it, not 30 s, or
    // the model would read «engine_no_answer» of an update that is going well.
    private static TimeSpan TimeoutFor(string operation) =>
        operation == UpdatePanel.Operation ? UpdatePanel.InstallTimeout : OperationTimeout;

    internal sealed class Host
    {
        internal required Func<CoreProcessClient?> Core { get; init; }

        internal required Func<MindSidecarClient?> Mind { get; init; }

        /// <summary>Uso 95 (F9): the mind a person's turn talks with, waited for while it starts or is relaunched; null
        /// when none is coming. Without it the turn takes <see cref="Mind"/> as it is.</summary>
        internal Func<CancellationToken, Task<MindSidecarClient?>>? MindForTurn { get; init; }

        internal required Func<RetryableOperationRegistry?> Registry { get; init; }

        internal required Func<MemoryOperationProtector?> MemoryProtector { get; init; }

        /// <summary>Publishes what the model wrote, with its route (conversation, clarification, confirmation).</summary>
        internal required Action<string, string> Publish { get; init; }

        /// <summary>The turn could not reach an answer (mind down, core down): a state for the interface, not prose.</summary>
        internal required Action<string> Fail { get; init; }

        /// <summary>Says the mind's notice aloud (<see cref="SilenceNotice"/>): a line that is not the turn's answer.</summary>
        internal required Action<string> Notice { get; init; }

        /// <summary>
        /// AUT2: the person accepted, in their own words, the agreement an update brings (its fingerprint): it is written
        /// where the installer reads it (licenses\BAXY-acuerdo-aceptado.sha256). Null when written; else why not.
        /// </summary>
        internal Func<string, string?>? AcceptAgreement { get; init; }

        /// <summary>AUT2: shows the agreement's text (that file) and says it aloud unless BAXY's voice is off: «read_aloud»
        /// or «shown»; null when it could not.</summary>
        internal Func<string, string?>? ReadAgreement { get; init; }

        /// <summary>AUT2: opens the agreement's text (that file) with the program Windows opens it with; false when not.</summary>
        internal Func<string, bool>? OpenAgreement { get; init; }

        /// <summary>Whether a notice would be heard (the owner's switch, BAXY's voice): otherwise none is asked for.</summary>
        internal required Func<bool> NoticeHeard { get; init; }

        /// <summary>The model is still reading and the person hears nothing (<see cref="SilenceNotice.Advanced"/>).</summary>
        internal Action? StillReading { get; init; }

        internal Action<NativeTurnStep>? StepCompleted { get; init; }

        /// <summary>A call is about to run: its id, operation and arguments (a memory call's arguments stay sealed).</summary>
        internal Action<string, string, JsonObject>? StepStarted { get; init; }

        /// <summary>The question about a waiting call was published: the person can answer it now.</summary>
        internal Action<NativeTurnConfirmation>? ConfirmationAsked { get; init; }

        /// <summary>That call's end: approved, declined, expired, or dropped because the person asked something else.</summary>
        internal Action<string>? ConfirmationResolved { get; init; }

        /// <summary>The owner's switch that refuses a call before it runs (FieldSettings.Refusal), as its code.</summary>
        internal Func<string, JsonObject, string?>? Refuse { get; init; }

        /// <summary>ESE1: what a refusal as off in the tool profile says of the operation (ToolProfile.OffFacts).</summary>
        internal Func<string, JsonObject>? OffFacts { get; init; }

        /// <summary>TPV6: with the person's «sí», the tool profile keeps this operation on, alone (ToolProfile.KeepOn); null
        /// when it is on, or why it could not be kept. Null where no profile is kept: a call off in it is only refused.</summary>
        internal Func<string, string?>? ToolOn { get; init; }

        /// <summary>ARR3: what a completed baxy.settings.set adds to its result, by its arguments (ToolProfile.StandInNote):
        /// the profile that runs now when the start stood in for the person's, or (PERF1, «saved») a profile saved over
        /// what the card held at this start; null for anything else.</summary>
        internal Func<JsonObject, JsonObject?>? SettingNote { get; init; }

        /// <summary>COR1: whether one of BAXY's own brakes (OwnBrakes, by its setting) is on as the person's settings
        /// say now; null where no settings are read: it is weighed as on.</summary>
        internal Func<string, bool>? BrakeOn { get; init; }

        internal Action? MemoryChanged { get; init; }

        /// <summary>MEM3: memory.enable (true) or memory.disable (false) completed: the memory's own switch changed.</summary>
        internal Action<bool>? MemorySwitched { get; init; }

        /// <summary>REM7 (REV15 D-1): whether the memory's own switch is off, as the App read it (ToolProfile.MemoryOff);
        /// null where none is read: weighed as off.</summary>
        internal Func<bool>? MemoryOff { get; init; }

        /// <summary>MEM8: how many records the memory kept at the start (ToolProfile.MemoryRecords), null when not known.
        /// No call is made for it: memory.status could hold the turn ~72 s and drop the engine (CoreProcessClient).</summary>
        internal Func<int?>? MemoryRecords { get; init; }

        /// <summary>DIAX15: how BAXY itself listens, as the view shows it (<see cref="ListensForBaxy"/>,
        /// <see cref="ListensOnTheButton"/>, <see cref="ListensOnThePress"/> or <see cref="ListensNot"/>), told beside
        /// Windows' microphone in audio.microphone.status's result; null: not said.</summary>
        internal Func<string>? Listening { get; init; }

        /// <summary>MIC2 (RVS37 B1): why BAXY cannot listen, where the App tells it (<see cref="OffBecause"/>); null: not
        /// known, and not said.</summary>
        internal Func<string?>? ListeningOffBecause { get; init; }

        /// <summary>REM8 (REV16 M-4): whether the tool profile keeps this operation on (ToolProfile.InProfile); null where
        /// none is kept: weighed as off.</summary>
        internal Func<string, bool>? InProfile { get; init; }

        /// <summary>The chat forgot everything memory held (memory.forget, scope all): the kept conversations go too.</summary>
        internal Action? ForgotEverything { get; init; }

        /// <summary>Where each of the person's known folders is, by its label (SaidFolders; tests point it elsewhere).</summary>
        internal Func<string, string?>? PersonFolder { get; init; }

        /// <summary>NAVSI3B: the file where the browser's mark outlives a restart of BAXY (<see cref="Baxy.App.BrowserMark"/>);
        /// null, it lives in the run only.</summary>
        internal string? BrowserMark { get; init; }

        /// <summary>assistant.status by its scope: what the App holds of BAXY itself (OwnReadings), read here and never
        /// sent to the engine, which holds none of it.</summary>
        internal Func<string, CancellationToken, Task<OperationOutcome>>? OwnReading { get; init; }

        /// <summary>Runs a conversation.* call on the App's own conversations (FieldProductChannel) and returns its
        /// result as the model reads it; null when no view keeps conversations.</summary>
        internal Func<string, JsonObject, string?>? Conversation { get; init; }

        /// <summary>Encargo 119: the window in front of the person (none of BAXY's own), title and process, read when their
        /// words arrive; null when none is (HeartbeatMoment.PersonFront).</summary>
        internal Func<(string Title, string? Process)?>? Front { get; init; }

        /// <summary>The open windows of other applications, title and process (a message by a channel the person did not
        /// say tells the model the ones their words name, NetworkEgress.Named); null: none is read.</summary>
        internal Func<IReadOnlyList<(string Title, string? Process)>>? Windows { get; init; }

        /// <summary>CONS6: how many windows and processes app.close of that application name reaches now, read only
        /// (Baxy.Core ApplicationCloseReach), for the card of a close held for an application nobody named; null: not known.</summary>
        internal Func<string, CancellationToken, ValueTask<(int Windows, int Processes)?>>? CloseReach { get; init; }

        /// <summary>ALR1: the alarms and reminders ringing now, for the turn's note (null when none rings).</summary>
        internal Func<JsonArray?>? Ringing { get; init; }

        /// <summary>GUA6/GUA7: the buttons that dialog of that process still shows, read now (null: it is gone); with it
        /// the App tells the mind, each turn, the dialog a close stopped at that is still waiting.</summary>
        internal Func<int, long, IReadOnlyList<string>?>? DialogWaiting { get; init; }

        /// <summary>APPC4 (RVA1 N3): the same check with the title read now (a dialog drawn inside the window that asked);
        /// when set, it is the one used.</summary>
        internal Func<int, long, DialogRead?>? DialogRead { get; init; }

        /// <summary>RUT1: the person's routines as baxy.routines keeps them (documentacion/RUTINAS.md), for the mind's
        /// note and the person's own shortcut (null when there is none).</summary>
        internal Func<JsonArray?>? Routines { get; init; }

        /// <summary>Banco de uso 2026-11-03 (R11, R12): the visible rows of the lists of other applications' windows that
        /// the first comparison accepts, and (encargo 65) the tabs of their tab strips that the second accepts
        /// (VisibleRows), each with its window; the reader keeps no other. VROW1: with the programs whose windows were not
        /// read in time. Null: none is read.</summary>
        internal Func<Func<string, bool>, Func<string, bool>, RowsRead>? Rows { get; init; }
    }

    /// <summary>How long a heartbeat's proposal waits for the person's Sí or No.</summary>
    internal static readonly TimeSpan ProposalLifetime = TimeSpan.FromMinutes(10);

    /// <summary>How long a call the engine never answered keeps its invocation for an identical retry, at most.</summary>
    internal static readonly TimeSpan UncertainLifetime = TimeSpan.FromMinutes(2);

    private readonly Host _host;
    // 2026-10-22, review of the App: one clock for whether a waiting call is still waiting and how it ended.
    private readonly TimeProvider _time;
    private readonly SilenceNotice _notice;
    private readonly NetworkEgress _egress;
    // VROW1: the programs whose windows' lists the last read of the rows could not read in time (NamedWindows).
    private IReadOnlyList<string> _rowsNotRead = [];
    // GUA6: the dialog a close stopped at, checked at each turn's start (null when the host cannot read dialogs).
    private readonly WaitingDialog? _dialog;
    // uso-90: signing in to an account of the person's waits for their «sí» (AccountFlow).
    private readonly AccountFlow _accounts = new();
    private readonly SaidFolders _said;
    private readonly SaidApplication _saidApp = new();
    private readonly SaidVerbs _saidVerbs = new();
    private readonly CalculatorNamed _calculatorNamed = new();
    // Práctica e2e E014: the place this turn's app.open asked for, told in a look at that application (TurnPlace).
    private readonly TurnPlace _turnPlace = new();
    private readonly TurnSearchResults _searchResults = new();
    private PendingOperationConfirmation? _pending;
    private PreparedOperation? _proposal;
    private DateTimeOffset _proposalExpiresUtc;
    // A call held in a heartbeat is its proposal; one held in the person's turn (NetworkEgress) asks as a confirmation,
    // and its card says why (_proposalCause).
    private bool _proposalByBeat;
    private string? _proposalCause;
    // CONS6: how many windows and processes an app.close held for an application nobody named reaches, for its card.
    private (int Windows, int Processes)? _proposalReach;
    // AUT2: what the update held for a new agreement says of it (its fingerprint and the texts' paths), while it waits.
    private JsonObject? _agreement;
    // Where the waiting call acts beside the folder the person named (SaidFolders), for its result once approved.
    private (string Key, string Note)? _waitingSaid;
    // TPV3: the call a result of this person's turn offered (memory_disabled offers memory.enable), whether the last
    // line this turn published ended in a question, and the offer of the turn before, which stands for this one turn
    // only when that turn ended asking (TakesTheOffer).
    private (string Operation, JsonObject Arguments)? _offeredNow;
    private bool _endedAsking;
    private (string Operation, JsonObject Arguments)? _offered;
    private (string Operation, JsonObject Arguments)? _offerPassed;
    private bool _takingOffer;
    // SIS3: the mind read the person's words as their yes to what this step does (MindStep.TheirYes, Mind._their_answer).
    private bool _theirYes;
    // PRIV4 (RVS41 A1): the mind says this step sends out a name the person's memory gave (MindStep.Recalled).
    private bool _recalled;
    // CONS6: the mind says this app_close is of an application the person's words do not name (MindStep.Unnamed); LEYSET1B,
    // LEYSET1B: or this change of a setting, is marked so (see HeldForTheYes). CONF1 (orden del
    // propietario 30-11): an app_open so marked is no longer held (opening goes direct: 00_IDENTIDAD «Peligro y
    // confirmación»); the mind still sends it back once first (Mind._unsaid_app), and the same call again opens it.
    private bool _unnamed;
    // TPV5: the person's words answer a question or an offer of BAXY's (the turn before ended asking in words, a result of
    // it offered a call, or its card's question was published before them): what holds closing BAXY (HeldForTheYes). The
    // offer counts without the «?» (banco TPV5, semilla 1: «sale, va» after an offer worded without «?» closed BAXY).
    private bool _answersBaxy;
    private bool _beat;
    // The person's answer is the person's: it answers only a call whose question was published before their words or
    // their press arrived (ConfirmationAsk.Answers: _askedAt before _personAt, both Stopwatch timestamps;
    // ConfirmationAsk.Unpublished from the hold or the kernel's challenge until the question is published, and a turn
    // or heartbeat that ends without publishing it drops the call), never one asked in the turn that answers nor in a
    // heartbeat (audit 2026-10-15, App 11), nor a heartbeat's proposal asked while their words waited for the turn
    // (audit, round A: they were said before it existed). In a heartbeat every call that waits was asked in it (none
    // waits when it starts), after the person's last moment.
    private long _personAt;
    private long _askedAt;
    private long _turnStarted;
    // The call running now (its step id) and whether a published question waits for its end.
    private string _stepId = string.Empty;
    private long _stepSequence;

    // The calls the model made since the person's words opened this turn (WithNamedWindows weighs only the first).
    private int _turnCalls;
    private bool _asking;
    // REM4 (REV14 A-R3): an unclear answer left the call waiting (AskedAgain) and its question is not said yet.
    private bool _askedAgain;
    // Auditoría de confirmaciones (2026-10-23): a line of a later turn was published while the call waited, so its
    // question is no longer the last thing BAXY asked. «Vale, no lo cierro. ¿Guardo algo primero?» left app.close waiting,
    // and the «sí» to the new question reached the model with that call as what the person's words answer.
    private bool _leftBehind;
    // The call DropLeftBehind dropped, until the person's next words (TakeWaitingCall) or another line of BAXY's.
    private string? _droppedOperation;
    // Calls the engine never answered (engine_no_answer: they may have run), still unresolved in the registry so the
    // same call made again is the same invocation (UncertainLifetime, and the person's turn after theirs).
    private readonly List<Uncertain> _uncertain = [];
    private long _personTurns;

    private sealed record Uncertain(PreparedOperation Prepared, DateTimeOffset UntilUtc, long Turn);

    internal NativeTurnLoop(Host host, TimeProvider? time = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _dialog = host.DialogRead is { } read ? new WaitingDialog(read)
            : host.DialogWaiting is { } probe ? new WaitingDialog(probe) : null;
        _time = time ?? TimeProvider.System;
        _notice = new SilenceNotice(_time);
        _said = new SaidFolders(host.PersonFolder);
        _egress = new NetworkEgress(host.BrowserMark);
    }

    /// <summary>A risky call waits for the person's Sí or No (the kernel's challenge or a heartbeat's proposal).</summary>
    internal bool HasPendingConfirmation =>
        (_pending is { } pending && pending.ExpiresAtUtc > _time.GetUtcNow())
        || (_proposal is not null && _proposalExpiresUtc > _time.GetUtcNow());

    /// <summary>
    /// The person's words open a turn; they arrived at <paramref name="arrivedAt"/> (<see cref="Stopwatch.GetTimestamp"/>).
    /// </summary>
    internal async Task RunAsync(string text, long arrivedAt, CancellationToken cancellationToken)
    {
        // Encargo 119: what «esto» points at, read now, before BAXY's own steps change the window in front.
        JsonObject? front = _host.Front?.Invoke() is { } window
            ? new JsonObject { ["title"] = window.Title, ["process"] = window.Process }
            : null;
        long asked = Stopwatch.GetTimestamp();
        MindSidecarClient? mind = _host.MindForTurn is { } mindForTurn
            ? await mindForTurn(cancellationToken)
            : _host.Mind();
        // A turn that waited for the mind (uso 95) starts its silence notice when the mind came: the wait was already
        // shown as a state, and a notice due at once would be asked of the model before the person's words.
        long turnFrom = Stopwatch.GetElapsedTime(asked) > SilenceNotice.After ? Stopwatch.GetTimestamp() : arrivedAt;
        if (mind is not { IsTurnAvailable: true })
        {
            _host.Fail("mind_unavailable");
            return;
        }

        // Auditoría de la App (2026-10-23): words that answer the waiting call (asked before they arrived) keep the context
        // of the turn that asked it, as a press on Sí or No does: the folders it named. A spoken «sí» replaced them, so
        // the calls after the approved one were ruled by «sí» alone while the button's were ruled by the turn that asked.
        bool answering = WaitingPrepared() is not null && ConfirmationAsk.Answers(_askedAt, arrivedAt);
        _egress.Heard(text, answering);
        _turnCalls = 0;
        _answersBaxy = answering || _endedAsking || _offeredNow is not null;
        ForgetOffers(keep: _endedAsking ? _offeredNow : null);
        if (answering)
        {
            _said.Answered(text);
            _saidApp.Answered(text);
            _saidVerbs.Answered(text);
            _calculatorNamed.Answered(text);
        }
        else
        {
            _said.Heard(text);
            _saidApp.Heard(text);
            _saidVerbs.Heard(text);
            _calculatorNamed.Heard(text);
            _turnPlace.NewTurn();
            _searchResults.NewTurn();
        }

        await PersonTurnAsync(mind, turnFrom,
            () => mind.DecideAsync(text, TakeWaitingCall(), cancellationToken, Stopwatch.GetElapsedTime(arrivedAt), front,
                // Encargo 119 (G7): titles only; the rows and tabs of NamedWindows are read when a rule asks, not each turn.
                _host.Windows is { } windows ? _egress.Named(windows()) : null, _host.Ringing?.Invoke(),
                _host.Routines?.Invoke(), _host.MemoryRecords?.Invoke(), _dialog?.Now()),
            cancellationToken);
    }

    // A turn the person opened (their words, or their Sí/No: either may start a call that takes long) says the model's
    // notice when nothing it published is heard SilenceNotice.After after they arrived (the turn may have waited for a
    // heartbeat to end before it started), while a call of the turn runs (SilenceNotice.Running). A call this turn
    // raised that waits for the person's Sí or No no longer holds it back while it runs (primera voz, e2e
    // c3-final5-dv6: a question heard at 4.65 s with no notice before it). A heartbeat says none: nobody asked and
    // nobody waits for it.
    private async Task PersonTurnAsync(
        MindSidecarClient mind,
        long arrivedAt,
        Func<Task<MindStep?>> decide,
        CancellationToken cancellationToken)
    {
        _personAt = arrivedAt;
        long turn = ++_personTurns;
        _turnStarted = Stopwatch.GetTimestamp();
        _toolOn = null;
        _notice.Open(_host.NoticeHeard() ? mind.NoticeAsync : null, arrivedAt, _host.Notice, _host.StillReading,
            () => mind.NoticesAreSlow);
        mind.ModelAdvanced += _notice.Advanced;
        try
        {
            await DriveAsync(mind, await decide(), cancellationToken);
        }
        finally
        {
            mind.ModelAdvanced -= _notice.Advanced;
            _notice.Close();
            DropUnasked();
            DropLeftBehind();
            ResolveUncertain(endedTurn: turn);
        }
    }

    /// <summary>A line BAXY says (not the notice) began to sound: the notice of the turn that published it closes.</summary>
    internal void AnswerSounded() => _notice.Sounded();

    // The call that waits for the person's «sí», as the mind reads it with their next words when it was asked before
    // they arrived: its operation, and its arguments unless it is a memory call (their values stay sealed). When none
    // waits, the call whose question ended unanswered just before these words, with how it ended (auditoría de
    // confirmaciones, 2026-10-23: a «sí» after the time ran out read nothing_pending in the mind, never «expired»,
    // audit 2026-10-15 App 3): its time ran out (it ends «expired» now), or a later line left it behind
    // (DropLeftBehind). Either is told with the person's next words only.
    private JsonObject? TakeWaitingCall()
    {
        string? dropped = _droppedOperation;
        _droppedOperation = null;
        if (WaitingPrepared() is not { } prepared)
        {
            string? expired = _pending?.Prepared.OperationName ?? _proposal?.OperationName;
            if (expired is not null && _askedAt != ConfirmationAsk.Unpublished
                && ConfirmationAsk.Answers(_askedAt, _personAt))
            {
                var ended = new JsonObject { ["operation"] = expired, ["ended"] = "expired" };
                if (_pending?.ReconciliationRequired == true)
                {
                    ended["effectUncertain"] = true;
                }

                DropPending();
                return ended;
            }

            return dropped is null ? null : new JsonObject { ["operation"] = dropped, ["ended"] = "dropped" };
        }

        if (!ConfirmationAsk.Answers(_askedAt, _personAt))
        {
            return null;
        }

        var call = new JsonObject { ["operation"] = prepared.OperationName };
        if (!MemoryOperationProtector.IsMemoryOperation(prepared.OperationName))
        {
            call["arguments"] = PrivateArguments(prepared);
        }

        // GUA10 (RVT10 B1, invariant 4): a press the kernel holds because it cannot be undone (RiskPolicy.CannotBeUndone of
        // this very invocation: «No guardar», «Don't Save», a delete…). The mind takes the person's yes for it only when
        // BAXY's question named its label (Mind._yes_unnamed); a typed fact of the call, never read from their words.
        if (Baxy.Kernel.Policy.RiskPolicy.CannotBeUndone(prepared.OperationName, prepared.Arguments))
        {
            call["cannotBeUndone"] = true;
        }

        // AUT2: what waits is the person's acceptance of a new agreement (Mind._agreement_answer).
        if (ReferenceEquals(prepared, _proposal) && _proposalCause == AgreementCause)
        {
            call["agreement"] = true;
        }

        return call;
    }

    private PreparedOperation? WaitingPrepared() =>
        _pending is { } pending && pending.ExpiresAtUtc > _time.GetUtcNow() ? pending.Prepared
        : _proposal is not null && _proposalExpiresUtc > _time.GetUtcNow() ? _proposal
        : null;

    /// <summary>
    /// The person pressed Sí or No on the pending confirmation; the press arrived at <paramref name="arrivedAt"/>
    /// (<see cref="Stopwatch.GetTimestamp"/>).
    /// </summary>
    internal async Task AnswerConfirmationAsync(
        bool approve,
        string label,
        long arrivedAt,
        CancellationToken cancellationToken)
    {
        MindSidecarClient? mind = _host.Mind();
        if (mind is not { IsTurnAvailable: true })
        {
            _host.Fail("mind_unavailable");
            return;
        }

        _droppedOperation = null;
        ForgetOffers();
        await PersonTurnAsync(mind, arrivedAt,
            () => mind.ConfirmAsync(approve, label, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// The heartbeat: the moment goes to the model, which says whether to intervene and, if so, acts, proposes or says
    /// something; what it wrote is published on the channel the person's activity allows. <paramref name="interrupted"/>:
    /// the person's words arrived, and the heartbeat stops before its next call (al máximo, flujos).
    /// </summary>
    internal async Task RunBeatAsync(JsonObject context, CancellationToken cancellationToken,
        CancellationToken interrupted = default)
    {
        MindSidecarClient? mind = _host.Mind();
        if (mind is not { IsTurnAvailable: true })
        {
            return;
        }

        // The caller holds the turn: a confirmation the person's turn left waiting while the moment was gathered is
        // theirs, and a heartbeat's call would drop it (audit 2, H4).
        if (HasPendingConfirmation)
        {
            return;
        }

        _beat = true;
        ForgetOffers();
        _said.Clear();
        _saidApp.Clear();
        _saidVerbs.Clear();
        _calculatorNamed.Clear();
        _turnPlace.NewTurn();
        _searchResults.NewTurn();
        _turnStarted = Stopwatch.GetTimestamp();
        try
        {
            await DriveAsync(
                mind,
                await mind.BeatAsync(HeartbeatMoment.AsTheModelReadsIt(context, UiLanguage.IsEnglish), cancellationToken),
                cancellationToken, interrupted);
        }
        finally
        {
            _beat = false;
            DropUnasked();
            _ = await mind.EndBeatAsync(cancellationToken);
        }
    }

    /// <summary>
    /// A new session: nothing pending survives it. <paramref name="engineRestarted"/>: the same session goes on with the
    /// engine started again (its journal is the same), and a call it never answered keeps its invocation.
    /// </summary>
    internal void Reset(bool engineRestarted = false)
    {
        _leftBehind = false;
        _droppedOperation = null;
        ForgetOffers();
        DropPending();
        _egress.Reset();
        _accounts.Reset();
        _said.Clear();
        _saidApp.Clear();
        _saidVerbs.Clear();
        _calculatorNamed.Clear();
        _turnPlace.NewTurn();
        _searchResults.NewTurn();
        if (!engineRestarted)
        {
            ResolveUncertain(endedTurn: null, all: true);
        }
    }

    // Auditoría de la App (2026-10-23; owner: a call run twice is worse than a replay): a call the engine never answered
    // was resolved at once, so the model's retry was a new invocation and ran again, maybe for the second time. It keeps
    // its invocation while the same session goes on, for UncertainLifetime and until the end of the person's turn after
    // the one it timed out in: the same call made again then reaches the kernel as the same invocation, whose journal
    // replays what it did or, with an attempt that may have run, asks the person first (reconciliationRequired: «un
    // intento anterior pudo haber corrido»). After that it is resolved, and the same request later is a new call.
    private void KeepUncertain(PreparedOperation prepared)
    {
        _uncertain.RemoveAll(entry => ReferenceEquals(entry.Prepared, prepared));
        _uncertain.Add(new Uncertain(prepared, _time.GetUtcNow() + UncertainLifetime, _personTurns));
    }

    private void ResolveUncertain(long? endedTurn, bool all = false)
    {
        DateTimeOffset now = _time.GetUtcNow();
        foreach (Uncertain entry in _uncertain.ToArray())
        {
            if (all || entry.UntilUtc <= now || (endedTurn is { } ended && entry.Turn < ended))
            {
                _uncertain.Remove(entry);
                _host.Registry()?.MarkResolved(entry.Prepared);
            }
        }
    }

    private async Task DriveAsync(MindSidecarClient mind, MindStep? step, CancellationToken cancellationToken,
        CancellationToken interrupted = default)
    {
        var closing = new TurnClosing();
        // The mind was told to answer in words (the moves or the time spent, the engine down, a call waiting for the
        // person): a call it still returns does not run. Auditoría de la App (2026-10-23): only the mind's logit bias held
        // the budget, and a call after it ran, each one final again, with no end (engine down: engine_unavailable for
        // ever; a call waiting: dropped by the next).
        bool answerInWords = false;
        bool askedAgain = false;
        string observation = "";
        for (int calls = 1; ; calls++)
        {
            switch (step)
            {
                // P0.12: the mind's error reply (its code traced by the client, mind.request.error) is a decision that did
                // not come, as one never answered.
                case null or { Kind: MindStep.Error }:
                    // Ronda final 24 (regla 3): a beat nobody asked for leaves no failed turn on the person's screen;
                    // its unreadable decision is only traced.
                    if (_beat)
                    {
                        ShellTraceSink.Record(ShellTraceScopes.Turn, ShellTraceSink.TurnId, "beat.decision_unavailable",
                            step?.Text ?? "");
                        return;
                    }

                    // R7-NB-1 (CU C03): the mind answered that the decision after a call that ran did not come because its
                    // request ran past its budget (request_timed_out), and the turn ended with no words about what the call
                    // did. It is asked for once more, the same result and final: the mind decides from the result it
                    // already holds (Mind.continue_turn). Not after another failure, which would fail the same way, nor
                    // after no answer at all: a late decision may have taken that result.
                    if (step is { Text: "request_timed_out" } && calls > 1 && !askedAgain)
                    {
                        askedAgain = true;
                        ShellTraceSink.Record(ShellTraceScopes.Turn, ShellTraceSink.TurnId, "loop.decision_asked_again",
                            step.Text);
                        step = await mind.ContinueAsync(observation, answerInWords, false, cancellationToken);
                        calls--;
                        continue;
                    }

                    // VIVO1 F4 (2026-11-09): the server of another model refused the turn for good: said as that, with its
                    // reason (ExternalModel.Refusal), never as a model that did not answer. REV_APP TUR-1 (2026-11-09): after a
                    // call was made in this turn the code says that too, as below.
                    if (step is { Text: "model_refused" })
                    {
                        _host.Fail(calls > 1 ? "model_refused_after_call" : "model_refused");
                        return;
                    }

                    // Ronda final 29 (regla 3): after a call was made in this turn the code says so (it may have had an
                    // effect), never only that no decision came.
                    _host.Fail(calls > 1 ? "decision_unavailable_after_call" : "decision_unavailable");
                    return;
                case { Kind: "silence" }:
                    return;
                case { Kind: "reply" }:
                    // NAV159: a site BAXY's words show is not one nobody named in the person's next turn (site_not_said).
                    if (!_beat)
                    {
                        _egress.Told(step.Text);
                    }

                    Publish(step.Text, PublicResponseRoute.Conversation);
                    return;
                case { Kind: "question" }:
                    if (!_beat)
                    {
                        _egress.Told(step.Text);
                        _egress.Asked(step.Text);
                    }

                    Publish(step.Text, PublicResponseRoute.Clarification);
                    return;
            }

            if (interrupted.IsCancellationRequested)
            {
                // The mind's end of the heartbeat closes the call it chose (EndBeatAsync).
                ShellTraceSink.Record(ShellTraceScopes.Turn, ShellTraceSink.TurnId, "beat.interrupted", "");
                return;
            }

            if (answerInWords)
            {
                ShellTraceSink.Record(ShellTraceScopes.Turn, ShellTraceSink.TurnId, "loop.call_after_final", "");
                if (!_beat)
                {
                    _host.Fail("decision_unavailable_after_call");
                }

                return;
            }

            if (step.Unsure)
            {
                // P2.43: nothing ran, so nothing is dropped, started or counted; the mind reads the typed answer. A mode
                // file that cannot be read is weighed as Bypass, as the mind reads it (mind.py, _bypass): it asks.
                string held = UnsureHeld(step.Operation!, step.Arguments!,
                    Baxy.Kernel.Policy.ConfirmationModeStore.TryRead(MemoryOperationProtector.ResolveDataRoot(),
                        out Baxy.Kernel.Policy.ConfirmationMode mode) ? mode : Baxy.Kernel.Policy.ConfirmationMode.Bypass);
                ShellTraceSink.Record(ShellTraceScopes.Turn, ShellTraceSink.TurnId, "loop.unsure_held",
                    JsonNode.Parse(held)?["outcome"]?.GetValue<string>() ?? "");
                step = await mind.ContinueAsync(held, false, _beat, cancellationToken);
                calls--;
                continue;
            }

            // AVIS6: the step's own marks are this call's, set before its notice is decided (WaitsForTheYes reads them).
            _theirYes = step.TheirYes;
            _recalled = step.Recalled;
            _unnamed = step.Unnamed;

            // AVIS3 (fila 13, VIVOPC1): a call whose form the engine always refuses (ForeseenRefusal, the engine's own rule) opens
            // no notice: the phrase the model writes for it («Estoy activando el modo sin confirmaciones») would be said
            // when the refusal came after it. Any other call opens it as before.
            // AVIS5 (AVIS4 §4): and baxy.settings.set with a setting or a value that the catalog or the setting does not take.
            bool foreseenRefusal = step.Operation is ForeseenRefusal.SettingsOperation or OwnSettingDomain.Operation
                && ForeseenRefusal.AlwaysRefused(step.Operation!,
                    System.Text.Json.JsonSerializer.SerializeToElement(step.Arguments!));
            // AVIS4 (fila 13 (a), VIVOPC3: «Estoy activando el modo sin confirmaciones» escrito 3 de 6 veces con la tarjeta del
            // «sí» esperando): the same for a call of BAXY's own settings that the App itself holds for the person's «sí»
            // (WaitsForTheYes: the rule ExecuteAsync applies a moment later, compared on the call's form and the person's words).
            // It does not run, so no notice is asked for it; the confirmed call, when it runs, is a call like any.
            // AVIS6 (VIVO51, Completo: «Abro la calculadora para que hagas cuentas.» written before the card of an app.open
            // held as an app nobody named, and left written after the «No»): the same for any call the App holds for the
            // «sí», whatever its cause (WaitsForTheYes).
            // AVIS7: and for an answer that runs nothing («no»), a call the tool profile keeps off (OffHeld) or a privacy
            // switch refuses, and a heartbeat's call it proposes. AVIS8: and a routine with a step they refuse, a
            // heartbeat's conversation call, and a «yes» to a call the switches refuse at its approval. AVIS9: and a call
            // sent back before it runs (a search with none of their words, a channel not named, a folder left out).
            // AVIS11: and a call refused by its form before anything runs: the engine not ready, a name no catalog has, a
            // memory call whose arguments Prepare refuses, a «sí» with nothing for it to run. The engine is looked at once,
            // here: ExecuteAsync takes this very reading (engineDown), so an engine that becomes ready in between never
            // runs a call whose notice was not asked.
            bool engineDown = _host.Core() is not { IsReady: true };
            if (!foreseenRefusal && !WaitsForTheYes(step.Operation!, step.Arguments!, engineDown))
            {
                _notice.Running(true);
            }

            string? ran = null;
            try
            {
                if (SpeaksFirst(step.Operation!))
                {
                    await Task.WhenAny(_notice.AheadAsync(), Task.Delay(NoticeAheadAtMost, cancellationToken));
                }

                observation = ran = await ExecuteAsync(step.Operation!, step.Arguments!, engineDown, cancellationToken);
            }
            finally
            {
                // Revisión PCR1, A1: a phrase that comes after its call is said only for one that completed.
                _notice.Running(false, ran is not null && StatusOf(ran) == OperationStatuses.Completed);
            }

            _egress.Observed(step.Operation!, observation);
            observation = _searchResults.Observed(step.Operation!, step.Arguments!, observation);
            // With the engine down no call can run until it restarts after this turn (e2e p3: 13 calls on a dead core),
            // and with a call waiting for the person's yes nothing moves until they answer (e2e p4 E021: the same
            // terminal call eight times, then «no puedo ejecutar comandos»), so the model answers from what it has, as
            // at the call budget. So it does past the turn's time and after a call that came back the same (TurnClosing).
            bool spent = closing.AfterCall(calls, Stopwatch.GetElapsedTime(_turnStarted), step.Operation!,
                step.Arguments!.ToJsonString(), observation);
            // OFI2: closed for the acts that failed in a row in one window, its result says what was tried there.
            if (spent && closing.WindowGaveUp is { } gaveUp)
            {
                observation = TurnClosing.WithGaveUp(observation, gaveUp);
            }

            bool final = spent || _host.Core() is not { IsReady: true } || HasPendingConfirmation;
            if (WaitingPrepared() is { } waiting)
            {
                observation = Waiting(observation, waiting.OperationName);
            }

            answerInWords = final;
            (JsonObject? toolOn, _toolOn) = (_toolOn, null);
            step = await mind.ContinueAsync(observation, final, _beat, cancellationToken, toolOn);
        }
    }

    // Uso-125 (F31; 67 s to the first sound, NB 123): a description of a capture is the model's own server at work, and the
    // mind's notice waits behind it, so it is said before it starts; the mind's own budget for it is 1.5 s (NOTICE_SECONDS).
    private static readonly TimeSpan NoticeAheadAtMost = TimeSpan.FromSeconds(2);

    internal static bool SpeaksFirst(string operation) =>
        operation == "vision.describe"
        && !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("BAXY_VISION_ENDPOINT"));

    // A line about a call that waits for the person's «sí» is that confirmation (Sí/No buttons), when the model can be
    // asking about it: the turn's own call (ConfirmationAsk; ronda final 30: a call only offered with the person's
    // words is answered by those words, never by buttons under this turn's line).
    // Its question is asked once it is published: from then on the person's words answer it.
    private void Publish(string text, string route) =>
        _notice.Publish(() =>
        {
            // REM4 (REV14 A-R3): after an unclear answer only a line that asks («…?») is its question again; any other
            // («Vale, lo dejamos.») is not, and the call is dropped when the turn ends (DropUnasked), never left under its
            // card for a «Sí» pressed or a «perfecto» read as one.
            // GUA10C, measured (HF): for a press that cannot be undone, a line that names its label as written asks for it
            // too («Dime «No guardar» para cerrar sin guardar.»); only their saying that label confirms it.
            bool notAsked = _askedAgain && !text.TrimEnd().EndsWith('?') && !NamesUndoneLabel(text);
            if (notAsked || !ConfirmationAsk.Asks(HasPendingConfirmation, _askedAt, _turnStarted))
            {
                // A call asked in an earlier turn still waits: this line is not its question, and from now on it is no
                // longer what the person's next words or its card answer (dropped when this turn ends).
                _leftBehind |= HasPendingConfirmation;
                _droppedOperation = null;
                _endedAsking = !_beat && text.TrimEnd().EndsWith('?');
                _host.Publish(text, route);
                return;
            }

            _endedAsking = false;
            _askedAgain = false;
            _host.Publish(text, PublicResponseRoute.Confirmation);
            if (_askedAt == ConfirmationAsk.Unpublished)
            {
                _askedAt = Stopwatch.GetTimestamp();
                // Asked again after an unclear answer (AskedAgain): its card still shows.
                if (!_asking && Waiting() is { } asked)
                {
                    _asking = true;
                    _host.ConfirmationAsked?.Invoke(asked);
                }
            }
        });

    // The waiting call as the view's card shows it: the kernel's challenge or a heartbeat's proposal.
    private NativeTurnConfirmation? Waiting()
    {
        PreparedOperation? prepared = WaitingPrepared();
        if (prepared is null || !ProductCatalog.TryGet(prepared.OperationName, out ProductOperationDescriptor? descriptor)
            || descriptor is null)
        {
            return null;
        }

        bool held = ReferenceEquals(prepared, _proposal);
        bool memory = held && _proposalCause == ToolProfile.OffCode && HeldMemory(prepared.OperationName);
        // MEM8 (revisión ciega #1 alto): the «sí» to a memory tool's stub turns on all of the memory's tools (KeepOn).
        bool memoryTools = held && _proposalCause == ToolProfile.OffCode
            && MemoryOperationProtector.IsMemoryOperation(prepared.OperationName);
        return new NativeTurnConfirmation(prepared.OperationName, PrivateArguments(prepared), descriptor.Risk,
            held ? _proposalExpiresUtc : _pending!.ExpiresAtUtc, held && _proposalByBeat,
            EffectStarted: !held && _pending!.ReconciliationRequired, Cause: memory ? MemoryCardCause(prepared.OperationName)
                : memoryTools ? MemoryToolsOffCause
                : held ? _proposalCause
                : _pending!.SystemChange is not null ? PendingOperationConfirmation.SystemChangeCause
                : _pending.StoreGame is not null ? _pending.GameCause
                : null,
            Shown: memory ? HeldDatum(prepared)
                : held && _proposalCause == UnnamedCause && _proposalReach is { } reach
                ? FieldStepProjection.CloseReach(FieldStepProjection.Target(PrivateArguments(prepared)), reach.Windows,
                    reach.Processes, UiLanguage.IsEnglish)
                : null);
    }

    // APP3: the game launch an opening by a store is, as game.launch's own arguments (the hold weighs its title).
    private static JsonObject GameLaunchOf(System.Text.Json.JsonElement game) => new()
    {
        ["appId"] = game.TryGetProperty("gameNumber", out System.Text.Json.JsonElement number) ? number.GetString() : null,
        ["title"] = game.TryGetProperty("title", out System.Text.Json.JsonElement title) ? title.GetString() : null,
    };

    private static bool HeldMemory(string operation) =>
        MemoryOperationProtector.IsMemoryOperation(operation) && FieldStepProjection.HeldWhole(operation);

    // REM7 (REV15 D-4): what the «sí» to a held memory call does, by the call: the memory on and this datum saved, a private
    // one, or the memory on with nothing saved.
    // REM8 (REV16 M-4): by the call only, the card said «la memoria está apagada» with the memory on and only the profile
    // holding the call (Esencial chosen after using it), what the receipt (MemoryHeldProfile) and the voice already told
    // right. It says what holds it, as the App reads it: the switch, the profile, or both.
    private string MemoryCardCause(string operation)
    {
        string cause = operation switch
        {
            MemorySwitch => MemorySwitchHeldCause,
            MemorySecret => MemorySecretHeldCause,
            _ => MemoryOffHeldCause,
        };
        return _host.MemoryOff?.Invoke() == false ? cause + MemoryOnHeld
            : _host.InProfile?.Invoke(operation) == true ? cause + MemoryInProfileHeld
            : cause;
    }

    // REM7 (REV15 D-2, REV14 B-E1): the person saw «Guardar en memoria» and nothing of what their «sí» would save. The
    // card, theirs only (never the model's, the trace's or a step's), shows the datum opened from the sealed call: its
    // selector and value, and of a secret or sensitive detail only its selector. The switch saves nothing: none.
    private string? HeldDatum(PreparedOperation prepared)
    {
        if (prepared.OperationName == MemorySwitch || _host.MemoryProtector() is not { } protector)
        {
            return null;
        }

        try
        {
            using OpenedBoundProtectedJson opened = protector.OpenPrivateArguments(prepared);
            if (opened.Payload.ValueKind != System.Text.Json.JsonValueKind.Object
                || !opened.Payload.TryGetProperty("selector", out System.Text.Json.JsonElement selector)
                || selector.ValueKind != System.Text.Json.JsonValueKind.String
                || string.IsNullOrWhiteSpace(selector.GetString()))
            {
                return null;
            }

            string what = selector.GetString()!.Trim();
            if (prepared.OperationName == MemorySecret
                || !opened.Payload.TryGetProperty("value", out System.Text.Json.JsonElement value)
                || value.ValueKind is System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined)
            {
                return what;
            }

            string said = value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString()!.Trim()
                : value.GetRawText();
            return said.Length == 0 ? what : what + ": " + said;
        }
        catch (Exception exception) when (exception is System.IO.InvalidDataException or ProtectedPayloadException)
        {
            return null;
        }
    }

    private void Resolved(string outcome)
    {
        _askedAgain = false;
        if (_asking)
        {
            _asking = false;
            _host.ConfirmationResolved?.Invoke(outcome);
        }
    }

    // engineDown: the engine was not ready when the call's notice was decided (DriveAsync, AVIS11): the call fails as with
    // the engine not ready now, so no call runs whose notice was left unasked for that reason.
    private async Task<string> ExecuteAsync(string operation, JsonObject arguments, bool engineDown,
        CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        _stepId = "c" + Interlocked.Increment(ref _stepSequence).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (operation == MindStep.ConfirmationAnswer)
        {
            return await AnswerPendingAsync(arguments, started, cancellationToken);
        }

        _turnCalls++;
        _takingOffer = TakesTheOffer(operation, arguments);
        _offerPassed = _takingOffer ? null : _offered;
        _offered = null;

        // Anything else the person asked for replaces a confirmation still waiting: it is dropped, never run later (a
        // heartbeat never starts with one waiting, RunBeatAsync).
        DropPending();
        if (IsConversation(operation))
        {
            StartStep(operation, arguments);
            string ran = RunConversation(operation, arguments);
            return Record(operation, arguments, started, ran, sent: StatusOf(ran) == OperationStatuses.Completed);
        }

        CoreProcessClient? core = _host.Core();
        if (engineDown || core is not { IsReady: true })
        {
            return Record(operation, arguments, started, Observation("failed", "engine_unavailable"));
        }

        if (!ProductCatalog.TryGet(operation, out ProductOperationDescriptor? descriptor) || descriptor is null)
        {
            // A name no catalog operation has: what the model put in it is kept out of the trace and the conductor's
            // events, since no schema says what it may carry (a made-up memory call with the person's values).
            return Record(operation, new JsonObject(), started,
                Observation("rejected", "unknown_operation"));
        }

        // The owner switched this kind of call off in Settings (privacy): it does not run, and the model reads why.
        if (_host.Refuse?.Invoke(operation, arguments) is { } refusal)
        {
            // TPV6: one off in the person's tool profile waits for their «sí» to turn on that tool alone (OffHeld).
            if (refusal == ToolProfile.OffCode && !_beat && _host.ToolOn is not null)
            {
                // ESE6: a memory call the model is shown with its arguments (FieldStepProjection.HeldWhole) is held with
                // them, sealed as any memory call's, so their «sí» can run that very call (AnswerMemoryOffHeldAsync).
                // MEM8: a memory stub shown while the memory is on (ToolProfile.StubbedWhileMemoryOn) is sealed too: a
                // memory call is never prepared in plain (PreparedOperation.Create throws for it); its offer sends nothing.
                if (MemoryOperationProtector.IsMemoryOperation(operation))
                {
                    // MEM8C (REV20 M-2): a stub shown only while the memory is on is held for its offer alone, and
                    // nothing runs that call (AnswerOffHeld turns the memory's tools on): its arguments, none, are sealed
                    // as they came, not checked as the whole operation's («memory_forget {}» was refused for its scope
                    // and never offered).
                    bool offer = !FieldStepProjection.HeldWhole(operation) && ToolProfile.StubbedWhileMemoryOn(operation)
                        && _host.MemoryOff?.Invoke() == false;
                    (PreparedOperation? whole, string notPrepared) = Prepare(operation, arguments, descriptor, started,
                        offer);
                    return whole is null ? notPrepared : OffHeld(whole, operation, arguments, started);
                }

                if (_host.Registry() is { } registry)
                {
                    return OffHeld(registry.GetOrAdd(new RoutedOperation(operation, arguments)), operation, arguments,
                        started);
                }
            }

            return Record(operation, arguments, started, RefusedFor(refusal, operation));
        }

        // RUT1 (documentacion/RUTINAS.md §7): a routine's steps are calls the person will make later; one that the tool
        // profile or a privacy switch refuses is refused now, as that call would be, and nothing is saved.
        foreach ((string step, JsonObject stepArguments) in RoutineSteps(operation, arguments))
        {
            if (_host.Refuse?.Invoke(step, stepArguments) is { } stepRefusal)
            {
                return Record(operation, arguments, started, RefusedFor(stepRefusal, step));
            }
        }

        // Feria 2026-10-27: a search with none of the person's words, or a message by a channel they did not name, goes
        // back to the model before it runs, with what to do next (NetworkEgress). A heartbeat's call has no words to weigh.
        // The open windows are listed only for a message refused, and once: its next and its facts name the same ones.
        // Banco de uso 2026-11-03 (R11, R12): and the windows a visible row of whose lists their words name (a chat in a
        // chat application), with those rows alone.
        JsonArray? named = null;
        JsonArray Named() => named ??= NamedWindows();
        // RET4 (RVT19 E-B1): a channel only shown in the model's question counts only when the «sí» is asked (normal mode).
        // RET5 (RVL2 N1): a mode file that cannot be read asks no «sí» here (the engine reads it apart, a moment later).
        if (!_beat && _egress.Unsaid(operation, arguments, Named, static () => InNormalMode()) is { } unsaid)
        {
            JsonObject facts = Unsaid(descriptor, unsaid.Code, unsaid.Next, named);
            if (named is not null)
            {
                TellNotRead(facts);
            }

            return Record(operation, arguments, started, Observation("rejected", unsaid.Code, facts));
        }

        // Renew al máximo (w6, rutas): a file call that leaves out the folder the person named in this turn is routed
        // into it when it only reads, or refused before anything runs with the call that names it (SaidFolders).
        (string Key, string Note)? said = null;
        if (_said.Rule(operation, descriptor, arguments) is { } ruling)
        {
            if (ruling.Refusal is { } leftOut)
            {
                return Record(operation, arguments, started, leftOut.ToJsonString(SaidFolders.AsWritten));
            }

            // Práctica V5E040: a search of the working folder runs as file.find in the folder named.
            if (ruling.Operation is { } instead && ProductCatalog.TryGet(instead, out ProductOperationDescriptor? other)
                && other is not null)
            {
                operation = instead;
                descriptor = other;
                if (_host.Refuse?.Invoke(operation, ruling.Arguments) is { } off)
                {
                    return Record(operation, ruling.Arguments, started, RefusedFor(off, operation));
                }
            }

            arguments = ruling.Arguments;
            said = ruling.Note is { } note ? ("saidFolder", note) : null;
        }
        // Renew al máximo (w7, apps): an app.open of an application the person did not name, at a place only another
        // one has, opens that one there (SaidApplication).
        else if (_saidApp.Rule(operation, arguments) is { } owner)
        {
            arguments = owner.Arguments;
            said = (SaidApplication.NoteKey, owner.Note);
        }

        // The person's verb rewrites the call (SaidVerbs, inherited debt of law in APLAZADOS): «agrégale» an append,
        // «copia» a copy, «sobrescribe» a write without hash under the file's hash (a file.edit runs as written: LIN159F;
        // a number for the Calculator runs as written: LEYOPE1B).
        if (_saidVerbs.Rule(operation, arguments, (named, given) =>
                ProductCatalog.TryGet(named, out ProductOperationDescriptor? called) && called is not null
                    ? _said.FileThere(named, called, given) : null) is { } verb)
        {
            arguments = verb.Arguments;
            said = said is { } folder ? (folder.Key, folder.Note + "; " + verb.Note) : (SaidVerbs.NoteKey, verb.Note);
        }

        ResolveUncertain(endedTurn: null);
        (PreparedOperation? made, string notMade) = Prepare(operation, arguments, descriptor, started);
        if (made is not { } prepared)
        {
            return notMade;
        }

        // COR1: nobody asked a heartbeat to relax one of BAXY's own brakes: it is proposed, with its cause on the card.
        string? egress = HeldForTheYes(operation, arguments)
            ?? (_beat && ChangesABrake(operation, arguments) ? OwnBrakes.Cause : null);
        if (egress is not null || (_beat && BeatProposes(descriptor, arguments)))
        {
            // Nobody asked (a heartbeat), or what it sends out is not the person's to send unasked (NetworkEgress): the
            // call is held for the person's «sí», untouched, and the model words the question.
            _proposal = prepared;
            _proposalByBeat = _beat;
            _proposalCause = egress;
            _waitingSaid = said;
            _proposalExpiresUtc = _time.GetUtcNow() + ProposalLifetime;
            _askedAt = ConfirmationAsk.Unpublished;
            var held = new JsonObject { ["status"] = "needs_confirmation" };
            if (egress is not null)
            {
                held["cause"] = egress;
            }

            held["next"] = AskThePersonAbout(operation);
            if (egress is OwnBrakes.Cause or SettingNotNamedCause)
            {
                held["next"] += "; " + (egress == OwnBrakes.Cause ? OwnBrakes.HeldNext : SettingNotNamedNext);
                if (OwnBrakes.WouldDo(operation, arguments) is { } wouldDo)
                {
                    held["wouldDo"] = wouldDo;
                }
            }

            if (egress is OfferedCause or ExitCause)
            {
                held["next"] += "; " + (egress == OfferedCause ? OfferedNext : ExitNext);
            }

            if (egress == RecalledCause)
            {
                held["next"] += "; " + RecalledNext;
            }

            if (egress == NetworkEgress.GameTitlePartlySaid)
            {
                held["next"] += "; " + GamePartlySaidNext;
            }

            _proposalReach = egress == UnnamedCause && operation == "app.close" && _host.CloseReach is { } reach
                && arguments["appId"] is JsonValue app && app.TryGetValue(out string? appId) && appId is not null
                ? await reach(appId, cancellationToken)
                : null;
            if (egress == UnnamedCause)
            {
                held["next"] += "; " + UnnamedNext(operation, _proposalReach);
            }

            if (egress == AccountFlow.Cause && _accounts.Holds(operation, arguments) is { } account)
            {
                held["signIn"] = account.Facts;
                held["next"] += "; " + AccountFlow.Next;
            }

            if (egress == NetworkEgress.QueryNotSaid && _egress.HeldQuery(operation, arguments) is { } heldQuery)
            {
                held["next"] += "; " + QueryHeldNext(heldQuery);
            }

            if (egress == "host_not_from_session" && ModelAids.On(ModelAids.ResultHosts)
                && _egress.ResultHosts is { Count: > 0 } resultHosts)
            {
                held["resultHosts"] = new JsonArray([.. resultHosts.Select(static host => (JsonNode)host)]);
                held["next"] += "; " + ResultHostsNext;
            }

            return Record(operation, arguments, started, WithArguments(held, "arguments", operation, arguments)
                .ToJsonString(SaidFolders.AsWritten));
        }

        StartStep(operation, arguments);
        if (operation == OwnReadings.Operation && _host.OwnReading is { } ownReading)
        {
            return await ReadOwnAsync(ownReading, prepared, descriptor, arguments, started, cancellationToken);
        }

        return await SendAsync(core, prepared, arguments, confirmationToken: null, answered: false, started,
                cancellationToken, said)
            ;
    }

    // APPB9 (VIVO40: with the card «Sin frenos: activar» unanswered the view showed «Qué hice · 1 paso ▴ Cambiar un ajuste de
    // BAXY · Sin frenos: activar» and the step's label): a call starts its step once it goes to run, never while the App
    // holds it for the person's «sí» (the card stands for it) or BAXY refuses it before it runs (its end says why).
    // APPB9C: a call the kernel holds (PendingOperationConfirmation) is only known as held when the kernel answers, so
    // its step does show for that round trip; its end without a result then takes the step off the view
    // (FieldProductChannel.OnStepCompleted), and the call starts it again when it goes with the person's «sí».
    private void StartStep(string operation, JsonObject arguments) =>
        _host.StepStarted?.Invoke(_stepId, operation,
            MemoryOperationProtector.IsMemoryOperation(operation) ? new JsonObject() : (JsonObject)arguments.DeepClone());

    // The call as the engine takes it (a memory call's arguments sealed), or the result that says why it could not be made.
    private (PreparedOperation? Prepared, string Failure) Prepare(
        string operation,
        JsonObject arguments,
        ProductOperationDescriptor descriptor,
        long started,
        bool offer = false)
    {
        try
        {
            return (MemoryOperationProtector.IsMemoryOperation(operation)
                ? (_host.MemoryProtector() ?? throw new InvalidOperationException("memory_protection_unavailable"))
                    .Prepare(new MemoryRoutedOperation(operation, arguments), offer).Prepared
                : (_host.Registry() ?? throw new InvalidOperationException("outbox_unavailable"))
                    .GetOrAdd(new RoutedOperation(operation, arguments)), string.Empty);
        }
        catch (MemoryValueNeedsSensitiveChannelException)
        {
            // The result says why and what to call: memory.save keeps a value that looks like a secret only as sensitive.
            return (null, Record(operation, arguments, started, Observation("rejected",
                "memory_value_needs_sensitive_channel",
                new JsonObject { ["detail"] = "This value looks like a secret: save it with memory_sensitive_save." })));
        }
        catch (MemoryRequestRefusedException refused)
        {
            // The protector's own reason, by its code and its words; the call's values stay out of the observation.
            return (null, Record(operation, arguments, started, Observation("rejected", refused.Code,
                new JsonObject { ["detail"] = refused.Message })));
        }
        catch (InvalidOperationException unavailable)
            when (unavailable.Message is "outbox_unavailable" or "memory_protection_unavailable")
        {
            // BAXY's own part that was not ready, never the model's arguments (audit 2026-10-15: it read as
            // arguments_invalid and the model blamed its call).
            return (null, Record(operation, arguments, started, Observation("failed", unavailable.Message)));
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
            or System.IO.InvalidDataException or System.Text.Json.JsonException)
        {
            // Arguments that do not fit the operation are a result the model reads, with what it gave and, by the
            // catalog's schema, which arguments and what each takes (the kernel's code and shape), so it can call again
            // with the right ones; nothing here fills or rewrites them. A memory call's values stay out of it.
            var facts = new JsonObject();
            using (System.Text.Json.JsonDocument given = System.Text.Json.JsonDocument.Parse(arguments.ToJsonString()))
            {
                IReadOnlyList<ArgumentProblem> problems =
                    OperationArgumentValidator.Problems(given.RootElement, descriptor.ArgumentsSchema);
                if (problems.Count > 0)
                {
                    facts["argumentProblems"] = OperationVisibleFacts.ArgumentProblemsJson(problems);
                }
            }

            return (null, Record(operation, arguments, started, Observation("failed",
                "invalid_arguments", WithArguments(facts, "argumentsGiven", operation, arguments))));
        }
    }

    // Why the person's turn holds this call for their «sí» (AccountFlow, NetworkEgress), or null. A heartbeat holds by its
    // own rule. Decisión del dueño 2026-11-02 («bypass no debe pedir confirmación nunca»): in Bypass nothing is held but
    // a brake of BAXY's own the person did not ask to relax (COR1 refused it there with «ask for it by its name, or in
    // Settings»; TPV1, dueño 10-11: «no tiene que delegar al usuario nada», so it waits for the spoken «sí» as in
    // normal mode, which is what lets BAXY offer it and do it); a mode that cannot be read is weighed as normal, which asks.
    // TPV5 (TPV4, juez ciego: in Sin frenos «What did I tell you about…?» → memory_save refused off in the profile, its
    // result offered memory_enable, the 4B made it in that same turn and it ran, and a memory was saved before the person's
    // «no»). A call BAXY's own result offered in this turn, made before the person answered, is BAXY's offer and not the
    // person's order: it waits for their «sí» in every mode, and Sin frenos takes away the card of what they asked, never
    // turns an offer into an order (the offer taken after their words is TakesTheOffer). And closing BAXY in a turn whose
    // words answer BAXY's question waits for it too (TPV4 K02, «sale, va» after «¿La activo?» → baxy_exit 3 of 3): who has
    // no hands cannot open it again, it cannot open itself back (BaxyExitHandler), and a request to close it said on its
    // own still closes it at once. Only shapes are compared: the call against the offer, the last line against «?».
    // DEF2 (orden del dueño 03-12: «no debería de pedir porque estoy en sin frenos»; vivo del notebook: «ciérrate» after a
    // turn ending in «?» was held, BAXY said goodbye and stayed open, 0 baxy.exit sent): closing BAXY waits so only in
    // normal mode; in Bypass it goes at once. A mode file that cannot be read holds it (InBypass is false there).
    internal const string OfferedCause = "offered_not_asked";
    internal const string ExitCause = "exit_answering_baxy";

    // PRIV4 (RVS41 A1): a call that would send out of the PC a name the person's memory gave (the mind compares the form,
    // MindStep.Recalled) waits for their «sí»: only their answer to it lets it out (the card or confirm_pending, and the
    // rules a spoken answer already has), never the mind reading their next words. PRIV7 (the owner's rule of 2026-11-07:
    // in Sin frenos BAXY asks for no «sí» at all): not in Bypass, where it goes out as in the delivery. InBypass is true
    // only for a mode file that was read and says so: one that cannot be read holds it (the guard errs to its safe side).
    internal const string RecalledCause = "memory_name";

    // CONS1 (VIVO33 caso 31, E 1 de 2): the mind held an app_open for an application nobody named, and its next said that the
    // same call again opens it: «abre la aplicación administrator» opened «Símbolo del sistema». The same call again
    // (MindStep.Unnamed, the form compared) waits for their «sí» as any call held for it, with the application's name on the
    // card; not in Bypass (the owner's rule of 2026-11-07), where it opens as in the delivery. CONF1 (orden del propietario
    // 30-11: en Normal sólo pide el «sí» lo de la lista de 00_IDENTIDAD, y abrir va directo): an app_open no longer waits
    // here (nor APPB12's, an installed name that lacks a word of the one said); a wrong application opened is the
    // model's, in LIMITES. CONS6 (VIVO35 31·A3: an
    // app.close of «Símbolo del sistema», which nobody named and which had no window, ran with no card and a cmd.exe of
    // another session quit): an app.close by a name the person's words do not name waits the same, its card with how many
    // windows and processes of it the close reaches now (Host.CloseReach).
    internal const string UnnamedCause = "app_not_named";
    // LEYSET1B: a change of one of BAXY's own settings none of whose names (setting_names.v1.json, derived from the
    // system's data by scripts/setting_names.py) is among the person's words comes marked «unnamed» in Normal mode
    // (Mind._unsaid_setting) and waits for their «sí», its card with the row and the value from the call's arguments
    // (OwnBrakes.Shown). Its cause and next say only that fact of form («a setting you did not name»): the person may have
    // asked for it by what it does (RVLEYSET1B B1: «did not ask» was false then). Only when no other rule holds it: a
    // brake it relaxes keeps its own cause and card (OwnBrakes; banco LEYSET1B: «Sin frenos» held here as a setting not
    // named, the 4B said «Ya está, confirmaciones apagadas» 3 of 10). Not a value the engine always refuses (GUAM5: no
    // «sí» that would do nothing), and not in Bypass, where the mind holds it once and gives it back as data.
    internal const string SettingNotNamedCause = "setting_not_named";

    private const string SettingNotNamedNext =
        "none of the names of this setting of BAXY's own is among the person's words: your question names the setting "
        + "and what it would be set to";

    // With what the close reaches, as its card says it: the question of a close with no window («¿Cierro la ventana de
    // Símbolo del sistema?», banco CONS6) does not speak of a window there is not.
    private static string UnnamedNext(string operation, (int Windows, int Processes)? reach) =>
        "the person's words did not name this application: your question names it and asks whether to "
        + (operation == "app.close" ? "close it" : "open it with what it would search")
        + (reach is not { } closing ? string.Empty
            : closing is { Windows: 0, Processes: 0 } ? "; it is not running now: closing it closes nothing"
            : closing.Windows == 0
            ? $"; it has no window open: closing it closes no window, and asks {Count(closing.Processes, "process")} of it "
                + "with no window to quit"
            : $"; closing it closes {Count(closing.Windows, "open window")} of it ({Count(closing.Processes, "process")})");

    private static string Count(int n, string what) =>
        n.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + what + (n == 1 ? string.Empty : what.EndsWith('s') ? "es" : "s");

    private const string RecalledNext =
        "this call would send out of the PC a name the person's memory gave: your question names what this call does "
        + "and with which words";

    private const string OfferedNext =
        "this is the call BAXY's own result offered in this turn, and the person has not answered that offer yet: your "
        + "question offers it";

    // APPB2 (VIVOPC1 fila 16), APPB8C (RVAPPB8 C1): what the comparison knows, and nothing it does not (why they said
    // those words, or that they said only part of the title: NetworkEgress.GameTitlePartlySaid).
    private const string GamePartlySaidNext =
        "one or more words of this game's title are among the person's words in this session, but not the whole title one "
        + "word after another in what they said now or just before: your question names the game by its full title and "
        + "asks whether it is that one";

    private const string ExitNext =
        "the person's words answer BAXY's own question, and BAXY cannot open itself again once closed: your question asks "
        + "whether to close BAXY";

    internal string? HeldForTheYes(string operation, JsonObject arguments) =>
        HeldForTheYes(operation, arguments, _takingOffer);

    // With the offer taken or not as ExecuteAsync takes it for this call (TakesTheOffer, set before it weighs the hold).
    private string? HeldForTheYes(string operation, JsonObject arguments, bool takingOffer) =>
        _beat
            ? null
            : _recalled && !InBypass() && Has(operation, arguments, OperationEffects.Network)
            ? RecalledCause
            : _unnamed && !InBypass() && (operation == "app.close"
                || (operation == "app.open" && arguments["placeValue"] is JsonValue placeValue
                    && placeValue.TryGetValue(out string? value) && !string.IsNullOrWhiteSpace(value)))
            ? UnnamedCause
            : !takingOffer && _offeredNow is { } offered && SameCall(offered, (operation, arguments))
            ? OfferedCause
            : operation == "baxy.exit" && _answersBaxy && !InBypass()
            ? ExitCause
            : InBypass()
            ? (Unasked(operation, arguments) ? OwnBrakes.Cause : null)
            : _accounts.Holds(operation, arguments)?.Cause
                ?? (_egress.Holds(operation, arguments) is { } cause
                    && (cause != OwnBrakes.Cause || ChangesABrake(operation, arguments)) ? cause : null)
                ?? (_unnamed && operation == OwnBrakes.Operation
                    && !ForeseenRefusal.AlwaysRefused(operation, System.Text.Json.JsonSerializer.SerializeToElement(arguments))
                    ? SettingNotNamedCause : null);

    // RET6 (RVL9 N5): InNormalMode and InBypass differ on a mode file that cannot be read, and each errs to its safe side:
    // there, no «sí» is counted on (a message waits, NetworkEgress.Unsaid); here, the brakes of Normal are looked at
    // (HeldForTheYes). Neither is the other's negation.
    private static bool InNormalMode() =>
        Baxy.Kernel.Policy.ConfirmationModeStore.TryRead(MemoryOperationProtector.ResolveDataRoot(),
            out Baxy.Kernel.Policy.ConfirmationMode mode) && mode == Baxy.Kernel.Policy.ConfirmationMode.Normal;

    private static bool InBypass() =>
        Baxy.Kernel.Policy.ConfirmationModeStore.TryRead(MemoryOperationProtector.ResolveDataRoot(),
            out Baxy.Kernel.Policy.ConfirmationMode mode) && mode == Baxy.Kernel.Policy.ConfirmationMode.Bypass;

    // AVIS4, AVIS6: a call ExecuteAsync holds for the person's «sí», known before it is sent: the same weighing it applies a
    // moment later (HeldForTheYes, any cause, with the step's marks already set and the offer taken as it takes it; in a
    // heartbeat, a brake of BAXY's own changed, ChangesABrake). It only reads: HeldForTheYes, _accounts.Holds, _egress.Holds
    // and TakesTheOffer change nothing, so weighing it twice is weighing the same. What ExecuteAsync does before it weighs
    // (SaidFolders, SaidApplication, SaidVerbs) rewrites only file calls (a search into file.find), and an app.open's appId
    // (the Calculator's no longer, LEYOPE1B): none of them is weighed by a hold on what it changes; and a call refused before (Refuse, Unsaid, Prepare) runs nothing. A confirmation.answer «yes» runs the call held (AnswerPendingAsync): its notice is asked as any
    // call's.
    // AVIS7 (AVIS6 §4: the «no» said to what waited still asked its notice, E 6, C 7; a tool off in the profile, 12 in
    // Esencial): nor a call that runs nothing a moment later, by the same rule ExecuteAsync applies: a confirmation.answer
    // whose typed answer runs nothing (AnswersWithoutRunning), a call the person's tool profile or a privacy switch refuses
    // (Refuse: one off in the profile waits for their «sí» to turn that tool on, OffHeld; any other is refused, RefusedFor;
    // never asked of a conversation call, which ExecuteAsync runs before it; a name of no catalog is refused there anyway),
    // and in a heartbeat a call it proposes (BeatProposes). Refuse reads the profile file and the settings (the profile
    // refreshes its cache of the file): asked twice it answers the same and changes nothing the call depends on. What the
    // engine itself holds or refuses (PendingOperationConfirmation in SendAsync, a store game, its risk in Normal) is known
    // only from its answer: its notice is asked as before. So is a «yes» that turns on a tool off in the profile without
    // running the call (AnswerOffHeld): it depends on what waits, not on the answer's form. (A «yes» that finds nothing
    // waiting was asked its notice too until AVIS11, which follows it: see below.)
    // AVIS8 (lector del supervisor sobre AVIS6/AVIS7, 28-11): in ExecuteAsync's order, for the exits listed at the end (AVIS10)
    // and no others. A conversation call runs before
    // any hold or refusal is weighed (RunConversation), and never in a heartbeat (person_turn_only): no rule below is
    // asked of it, and in a heartbeat it runs nothing, so it asks no notice. A routine whose step the tool profile or a
    // privacy switch refuses is refused before anything is saved (RoutineSteps), by the same Refuse. The holds are weighed
    // here on the call as the model wrote it and in ExecuteAsync after SaidFolders, SaidApplication and SaidVerbs rewrote
    // it; no rule of HeldForTheYes weighs what they change: they touch file calls (a move into a copy among them), an
    // app.open's appId and the Calculator's, none with a network effect nor weighed by name by AccountFlow or NetworkEgress.
    // ACallRewrittenBeforeItRunsAsksItsNoticeAsItIsHeld holds it for
    // SaidApplication and SaidFolders; a rule that came to weigh what a rewrite changes must be weighed on the rewritten call.
    // AVIS8: and a «yes» to a call that the owner's switches now refuse (RefusedAtApprovalNow).
    // AVIS9 (supervisor 28-11 10:12, retoque 1): and a call sent back to the model before it runs, by the same rules
    // ExecuteAsync applies, asked remembering nothing (so ExecuteAsync, asked a moment later, rules the same while the
    // disk, the mode file and the switches it reads again are the same): outside a heartbeat, a search with none of the
    // person's words or a message by a channel they did not name (NetworkEgress.SendsBack; a
    // call refused for the windows their words name is not foreseen: the windows are read only as it is sent); and what
    // SaidFolders refuses or rewrites into a call the switches refuse (SaidFoldersSendBack).
    // AVIS10 (RVAVIS8 condition 3, which asked to say which exits of ExecuteAsync this follows and which not). It follows the
    // exits that run nothing and are known from the call's form, the person's words and the switches, without reading
    // anything that changes: a conversation call (run before every other rule, nothing in a heartbeat), what the owner's
    // switches or tool profile refuse (Refuse, and the steps of a routine), what Unsaid and SaidFolders send back or rewrite
    // into a call Refuse refuses (not for the windows the person's words name), what HeldForTheYes holds, what a heartbeat
    // proposes, and a «sí» that runs nothing by its typed answer or whose waiting call the switches refuse now. It does not
    // follow, and its notice is asked though nothing runs (a notice too many, never one too few; none says anything false,
    // the one «after the call» is said only if it completed): the refusals of Unsaid that need the windows read when the
    // call is sent (own_names_window, application_not_said, new_file_named_after_window: a window that closes in between
    // would leave a call that runs with no notice). It is written in documentacion/APLAZADOS.md.
    // AVIS11 (APLAZADOS:430; LIMITES «Lo que BAXY puede decir sin que sea verdad», tercer punto): it follows now the
    // other exits AVIS10 left, each known before the call is sent without reading anything that changes in between, in
    // ExecuteAsync's order: the engine not ready (engine_unavailable; engineDown, read once by DriveAsync, which hands
    // ExecuteAsync this same reading, so an engine ready a moment later does not run the call); a name no catalog has
    // (unknown_operation; the catalog is fixed); a memory call whose arguments Prepare refuses by their form
    // (MemoryOperationProtector.RefusesByForm: the same static rules on the same arguments; no rewrite before Prepare
    // touches a memory call: SaidFolders reaches file paths and a few named operations, SaidApplication app.open, SaidVerbs
    // file calls, the Calculator's and an operation with a «copy» argument, which no memory operation has). A call Prepare
    // makes from any other arguments is not refused there by their form: the engine checks them, and its answer is known
    // only when it comes (its notice is asked as before). And a confirmation.answer that AnswerPendingAsync takes with
    // nothing to run: none waits (nothing_pending, confirmation_expired), or the call that waits was asked after these
    // words arrived or in a heartbeat (only_the_person_answers). What waits is the App's own (_pending, _proposal, their
    // time, _askedAt, _personAt), set only by this turn's own steps; between here and AnswerPendingAsync nothing awaits and
    // none of them is written, and a call's time only runs out: what has no call to run here has none there (on a clock
    // that does not step back: HasPendingConfirmation reads the wall clock, as RefusedAtApprovalNow does).
    private bool WaitsForTheYes(string operation, JsonObject arguments, bool engineDown) =>
        operation == MindStep.ConfirmationAnswer
            ? AnswersWithoutRunning(arguments) || RefusedAtApprovalNow() || AnswersNothing()
            : IsConversation(operation)
            ? _beat
            : engineDown
              || !ProductCatalog.TryGet(operation, out ProductOperationDescriptor? known) || known is null
              || MemoryOperationProtector.RefusesByForm(operation, arguments)
              || HeldForTheYes(operation, arguments, TakesTheOffer(operation, arguments)) is not null
              || _host.Refuse?.Invoke(operation, arguments) is not null
              || RoutineSteps(operation, arguments).Any(step => _host.Refuse?.Invoke(step.Operation, step.Arguments) is not null)
              || (!_beat && _egress.SendsBack(operation, arguments, static () => InNormalMode()))
              || SaidFoldersSendBack(operation, arguments)
              || (_beat && (ChangesABrake(operation, arguments)
                  || (ProductCatalog.TryGet(operation, out ProductOperationDescriptor? descriptor) && descriptor is not null
                      && BeatProposes(descriptor, arguments))));

    // AVIS9: SaidFolders sends this call back before it runs (a file call that leaves out the folder the person named, a
    // folder's name spelled otherwise, a dialog's name, a document's place), or runs it as another call (a search of the
    // working folder as file.find in the folder named) that the tool profile or a privacy switch refuses: ExecuteAsync's
    // order after Unsaid, foreseen (SaidFolders.Foresee remembers nothing; Refuse asked twice answers the same, AVIS7).
    private bool SaidFoldersSendBack(string operation, JsonObject arguments) =>
        ProductCatalog.TryGet(operation, out ProductOperationDescriptor? descriptor) && descriptor is not null
        && _said.Foresee(operation, descriptor, arguments) is { } ruling
        && (ruling.Refusal is not null
            || (ruling.Operation is { } instead && ProductCatalog.TryGet(instead, out ProductOperationDescriptor? other)
                && other is not null && _host.Refuse?.Invoke(instead, ruling.Arguments) is not null));

    // AVIS7: what AnswerPendingAsync does with the person's answer, by its typed argument alone: «yes» may run the call that
    // waited (or turns its tool on, AnswerOffHeld), and «read»/«open» read or open an agreement's text; «no» and «unclear»
    // run nothing (declined, or asked again), nor does an answer it does not take (invalid_arguments).
    private static bool AnswersWithoutRunning(JsonObject arguments) =>
        !(arguments["answer"] is JsonValue value && value.TryGetValue(out string? answer) && answer is Yes or ReadIt or OpenIt);

    // AVIS11: AnswerPendingAsync runs nothing for this answer, whatever it is: no call waits for the person's «sí» now
    // (it answers nothing_pending or confirmation_expired), or the one that waits was not asked before their words
    // (ConfirmationAsk.Answers: only_the_person_answers). A call's time only runs out (the wall clock not stepping back),
    // so a call none here is none there.
    private bool AnswersNothing() => !HasPendingConfirmation || !ConfirmationAsk.Answers(_askedAt, _personAt);

    // AVIS8 (lector del supervisor sobre AVIS7: «cuando un «sí» se rechaza al aprobar»): the call that waits, read as
    // AnswerPendingAsync reads it (a proposal BAXY holds while it lasts, else the engine's confirmation while it lasts), is
    // one the owner's switches refuse now: RefusedAtApproval drops it and nothing runs, whatever the answer. An agreement
    // and a tool off in the profile are not weighed so: their «sí» accepts the agreement, or turns that tool on (and for a
    // memory call held whole, runs it, AnswerMemoryOffHeldAsync), and its notice is asked
    // (AYesThatTurnsOnAToolOffInTheProfileAsksItsNotice). Refuse asked twice answers the same (AVIS7).
    private bool RefusedAtApprovalNow()
    {
        DateTimeOffset now = _time.GetUtcNow();
        PreparedOperation? waits = _proposal is { } proposal && _proposalExpiresUtc > now
            ? (_proposalCause is AgreementCause or ToolProfile.OffCode ? null : proposal)
            : _pending is { } pending && pending.ExpiresAtUtc > now ? pending.Prepared : null;
        return waits is not null && _host.Refuse?.Invoke(waits.OperationName, PrivateArguments(waits)) is not null;
    }

    // COR1: the call would relax one of BAXY's own brakes that is on now (one already relaxed is no change to ask about).
    private bool RelaxesABrake(string operation, JsonObject arguments) =>
        OwnBrakes.Relaxed(operation, arguments) is { } brake && _host.BrakeOn?.Invoke(brake) != false;

    // GUAM2: or silences BAXY's proposals while they are on (OwnBrakes.Silenced): with them already silenced there is no
    // change to ask about; a file that cannot be read does not say so, and the change is weighed (it asks).
    private bool SilencesTheProposals(string operation, JsonObject arguments) =>
        OwnBrakes.Silenced(operation, arguments) is { } setting && _host.BrakeOn?.Invoke(setting) != true;

    private bool ChangesABrake(string operation, JsonObject arguments) =>
        RelaxesABrake(operation, arguments) || SilencesTheProposals(operation, arguments);

    // COR1: and the person did not ask for it in this turn (NetworkEgress.Holds).
    private bool Unasked(string operation, JsonObject arguments) =>
        ChangesABrake(operation, arguments) && _egress.Holds(operation, arguments) == OwnBrakes.Cause;

    // TPV6 (VIVO11, Esencial, 1.4.0: «Crea una nota que diga hola» → note_create, off in the profile; its refusal named
    // Settings → Tools beside the switch to Diario, and BAXY sent the person to Settings once and gave a false reason the
    // next; after three «sí» it switched to Diario, a whole larger profile, and said «Nota creada» with no note created).
    // A call off in the person's tool profile is held as BAXY's offer to turn on that one tool, in every mode: their «sí»
    // (the card or confirm_pending; REM2, REV13 A-2: since SIS3 the same call again is held again, never their yes, and
    // the receipt no longer offers it) keeps it on alone (ToolProfile.KeepOn) and their «no» leaves
    // the profile as it was. The tool is a stub with no arguments in the mind's catalog (VIVO1 F8), so the call itself
    // cannot go with their «sí»: its result says it is on and that the request was not done, and it is callable from their
    // next words, once the mind is relaunched with it. Only shapes are compared: the refusal's code and the call held.
    private const string OffHeldNext =
        "nothing was done: this tool is off in the person's tool profile, and with their yes BAXY turns on this one tool "
        + "in it, nothing else; ask them in one short sentence whether to turn it on (never send them to Settings); their "
        + "answer goes in confirm_pending";

    // ACT1: the call their yes goes in, which turns on this tool alone (AnswerOffHeld).
    internal const string OffHeldYes = """confirm_pending {"answer": "yes"}""";

    // TPV6, banco (Esencial, 2 de 6 con «completed», 2 de 3 con «rejected» y el título suelto en toolOn): the 4B said «La
    // nota se creó» after the tool alone was turned on. The call it answers did not run: its status is that, what ran is a
    // setting, and the tool's title goes only inside that sentence.
    internal const string NotRunToolOn = "not_run_tool_turned_on";

    private const string ToolOnNext =
        "only a setting changed: with the person's yes BAXY turned on this one tool in their profile; the call itself did "
        + "not run, so nothing was created, written, played, saved or read, and your reply must not say it was; the tool is "
        + "callable from the person's next words, once BAXY has restarted its model with it when this reply ends: say the "
        + "tool is on and ask whether to do what they asked now";

    // TPV7 (VIVO11, 11-11-2026, Esencial: «Crea una nota que diga hola» → «sí» → «Nota creada: "Hola"» with no
    // note.create; banco TPV6, 2 de 9): after their «sí» the tool was on in the profile and still a stub with no arguments
    // in the mind until its relaunch, so in that turn the model could only say it. The mind takes the whole tool with the
    // turn's next request (ContinueAsync, toolOn), and this result says so: the call it then makes, with the arguments the
    // request gives, is the one that runs, and its own receipt is what the reply tells.
    private const string ToolOnNowNext =
        "only a setting changed so far: with the person's yes BAXY turned on this one tool in their profile, and it is "
        + "whole and callable now, in this same reply. What the person asked for is NOT done yet: this call did not run, "
        + "so nothing was created, written, played, saved or read. Do it now: call the tool again with the arguments "
        + "their request gives (it had none before; now it shows them). Say it was done only after that call's own result "
        + "says so; if you do not make the call, say the tool is on and that what they asked is still not done";

    // TPV7: the tool their «sí» turned on, as the mind is told a capability, for the request that carries its result.
    private JsonObject? _toolOn;

    // MEM8: a memory tool off in the profile while the memory is on (its stub, ToolProfile.StubbedWhileMemoryOn): nothing
    // ran, and the switch, the records and what the «sí» turns on are the receipt's. KeepOn turns on all the memory's
    // tools for one of them, not «this one tool» (OffHeldNext).
    private const string MemoryToolsOffHeldNext =
        "nothing was read, forgotten or saved: BAXY's memory is on, but this tool is off in the person's tool profile "
        + "(saved, when it is there: how many records the memory keeps). With their yes BAXY turns on all of the memory's "
        + "tools in their profile; the memory itself is already on, so ask them in one short sentence whether to turn on the "
        + "memory's tools, never whether to turn the memory on (never send them to Settings; do not say what is saved: you "
        + "have not read it; nor that anything was forgotten: it was not); their answer goes in confirm_pending";

    /// <summary>MEM8: the card's cause of a memory tool's stub held for the «sí» (FieldStepProjection.CauseLabel).</summary>
    internal const string MemoryToolsOffCause = "tool_off_in_profile_memory";

    // MEM8 (revisión ciega 3 #6): what the «sí» to that offer turned on, as KeepOn does it for a memory tool: all of the
    // memory's tools; the one called is whole now (TPV7, toolOn), the others once the App restarts the model.
    private const string MemoryToolsOnNext =
        "only a setting changed: with the person's yes BAXY turned on all of the memory's tools in their profile; the call "
        + "itself did not run, so nothing was read, forgotten or saved, and your reply must not say it was; they are "
        + "callable from the person's next words, once BAXY has restarted its model with them when this reply ends: say "
        + "they are on and ask whether to do what they asked now";

    private const string MemoryToolsOnNowNext =
        "only a setting changed so far: with the person's yes BAXY turned on all of the memory's tools in their profile. "
        + "This tool is whole and callable now, in this same reply; the other memory tools come whole once BAXY restarts "
        + "its model after this reply. What the person asked for is NOT done yet: this call did not run, so nothing was "
        + "read, forgotten or saved. Do it now: call this tool again with the arguments their request gives (it had none "
        + "before; now it shows them). Say it was done only after that call's own result says so; if you do not make the "
        + "call, say the memory's tools are on and that what they asked is still not done";

    private string OffHeld(PreparedOperation prepared, string operation, JsonObject arguments, long started)
    {
        _proposal = prepared;
        _proposalByBeat = false;
        _proposalCause = ToolProfile.OffCode;
        _waitingSaid = null;
        _proposalExpiresUtc = _time.GetUtcNow() + ProposalLifetime;
        _askedAt = ConfirmationAsk.Unpublished;
        // ESE6: a memory call held whole is the offer of the memory and of that save, which their «sí» does in one step.
        bool memory = MemoryOperationProtector.IsMemoryOperation(operation) && FieldStepProjection.HeldWhole(operation);
        // MEM8: a memory tool shown as a stub only while the memory is on.
        bool memoryOn = !memory && MemoryOperationProtector.IsMemoryOperation(operation) && _host.MemoryOff?.Invoke() == false;
        var held = new JsonObject
        {
            ["status"] = "needs_confirmation",
            ["cause"] = memory ? MemoryOffHeldCause : ToolProfile.OffCode,
        };
        // MEM8 (revisión ciega 3 #2-#4): the records the App read at the start, all kinds; none known after a change.
        if (memoryOn && _host.MemoryRecords?.Invoke() is { } count)
        {
            held["saved"] = count;
        }
        if (_host.OffFacts?.Invoke(operation) is { } off)
        {
            held["tool"] = off["tool"]?.DeepClone();
            if (!memory)
            {
                held["profile"] = off["profile"]?.DeepClone();
            }
        }

        // ACT1 (TPV7/INT31 banco, Esencial, T01 y T09, 4 de 15): after «sí» to this offer the 4B made the one call the
        // system text spells, the memory's switch to Diario (mind.MEMORY_OFF_FACT), and told it as «encender la memoria».
        // The call that turns on this tool alone is the receipt's too, spelled as a call: which tool is off is «tool».
        held["onTheirYes"] = OffHeldYes;
        held["next"] = memoryOn ? MemoryToolsOffHeldNext : !memory ? OffHeldNext
            : string.Format(System.Globalization.CultureInfo.InvariantCulture,
                operation == MemorySwitch ? MemorySwitchHeldNext : MemoryOffHeldNext,
                _host.MemoryOff?.Invoke() == false ? MemoryHeldProfile : MemoryHeldOff);
        return Record(operation, arguments, started, held.ToJsonString(SaidFolders.AsWritten));
    }

    // ESE6 (GUA3/ESE5 lote A, Esencial, the memory off as it is born, LocalMemoryStore: «Recuerda que mi perro se llama
    // Chispo.» → «sí» saved nothing in 18 of 18 and «guardado» was said with nothing saved in 9 of 18). The memory is off
    // twice there, its tools in the profile and its own switch, and a stub with no arguments loses what was to be saved:
    // ESE5's stub turned the tools on, the save came back memory_disabled and the 4B said «ya tengo la memoria
    // encendida». The save is held with its arguments, and the receipt says what their «sí» does: both, in one step.
    internal const string MemoryOffHeldCause = "memory_off";

    // REM7 (REV15 D-4): the card's cause of the held sensitive save and of the switch itself (the save's is MemoryOffHeldCause).
    internal const string MemorySecretHeldCause = "memory_off_secret";

    internal const string MemorySwitchHeldCause = "memory_switch_off";

    // REM8 (REV16 M-4): what holds it, after the card's cause above; none is both, the switch off and the profile.
    internal const string MemoryOnHeld = "+on";

    internal const string MemoryInProfileHeld = "+in_profile";

    // REM7 (REV15 D-1): «off on this PC» whatever the switch was; with Esencial chosen and the memory on, false. It says
    // the switch the App read (Host.MemoryOff), or the profile.
    private const string MemoryHeldOff = "BAXY's memory is off on this PC";

    private const string MemoryHeldProfile = "BAXY's memory is on, but its tools are off in this PC's tool profile";

    // REM7 (REV15 D-2, REV14 B-E1): the question did not always say what would be saved (mem3: named 18 of 18 in Completo,
    // ESE7 «¿Quieres que te lo guarde?»): it names it, and a secret only by what it is.
    private const string MemoryOffHeldNext =
        "nothing was saved: {0}, and this call waits with what it would save. With the "
        + "person's yes BAXY turns its memory on and saves it, in one step, and nothing else changes; in one short "
        + "sentence, name what it would save and ask them whether to turn the memory on to save it (a secret or sensitive "
        + "detail only by what it is, never its value; never send them to Settings, and do not say it is saved, noted or "
        + "remembered: it is not yet); their answer goes in confirm_pending";

    // ESE7 (ESE6 §7, Esencial, «Baxi, activa la memoria.» with nothing to save, 2 of 2: the one memory call shown was the
    // save, so the 4B turned the memory on by saving a filler record, «guardé que está encendida»). The memory's switch
    // is held whole too: its call is the offer of the memory alone, and their «sí» turns it on and saves nothing.
    private const string MemorySwitch = "memory.enable";

    private const string MemorySecret = "memory.sensitive.save";

    private const string MemorySwitchHeldNext =
        "nothing changed yet: {0}, and this call waits. With the person's yes BAXY turns "
        + "its memory on, and nothing is saved and nothing else changes; ask them in one short sentence whether to turn "
        + "the memory on (never send them to Settings, and do not say it is on: it is not yet); their answer goes in "
        + "confirm_pending";

    internal const string MemoryNotTurnedOn = "memory_not_turned_on";

    // REM7 (REV15 D-3): what their «sí» left when the memory did not turn on (nothing), may have (the engine did not
    // answer), or did while its tools could not be kept on in the profile.
    private const string MemoryNotOnNext =
        "nothing changed and nothing was saved: the memory did not turn on (memory says why) and the tool profile is as it "
        + "was; tell them so";

    private const string MemoryMaybeOnNext =
        "nothing was saved and the tool profile is as it was; whether the memory turned on is not known: the engine did "
        + "not answer (memory); tell them so, and do not say it is on or off";

    private const string MemoryOnToolsOffNext =
        "BAXY's memory is on now, but its tools could not be turned on in the person's tool profile (error says why), so "
        + "nothing was saved; tell them both things";

    private const string MemoryTurnedOn =
        "BAXY's memory, with the person's yes: its tools in their profile and the memory itself, nothing else";

    // ESE7 (ESE6 lote A, Esencial: after the «sí» that turned the memory on and saved, the 4B told the save and said the
    // memory was on now in 1 of 15: turnedOn was a fact beside the receipt and nothing asked for it). The receipt of the
    // held call that turned the memory on says what to tell: both things. The switch's own receipt needs none.
    internal const string MemoryOnNext =
        "tell them both things: that BAXY's memory is on now, and what this result says of the save";

    // ESE6: the person's «sí» to a memory call held off (OffHeld), as one step of the App: the memory's tools on in their
    // profile (ToolProfile.KeepOn, nothing else), the memory itself on (memory.enable, with this «sí» as the kernel's
    // confirmation of it, as a proposal's: same token binding) and the held call sent with the arguments it was made
    // with. The model reads that call's own receipt beside what was turned on, and only has to tell it; nothing is handed
    // to the mind to call again (TPV7's toolOn re-read the whole prefix, and the 4B asked again instead of calling).
    private async Task<string> AnswerMemoryOffHeldAsync(
        PreparedOperation held,
        long started,
        CancellationToken cancellationToken)
    {
        string operation = held.OperationName;
        JsonObject arguments = PrivateArguments(held);
        _proposal = null;
        Resolved("approved");
        // REM7 (REV15 D-3, REV14 B-E3): the profile was changed first, before the engine was looked at, and an engine that
        // failed left the memory's tools on with the memory off. The engine and the memory first; the profile only once
        // the memory is on; and what did not happen is told, also when it may have.
        if (_host.Core() is not { IsReady: true } core || _host.MemoryProtector() is not { } protector)
        {
            return Record(operation, arguments, started, Observation("failed", "engine_unavailable", about: operation));
        }

        // ESE7: when the held call is the memory's switch itself (nothing to save), it is the one sent, and the only one:
        // its own receipt is what the model reads, beside what was turned on.
        bool switchOnly = operation == MemorySwitch;
        PreparedOperation enable = switchOnly
            ? held
            : protector.Prepare(
                new MemoryRoutedOperation(MemorySwitch, MemoryOperationResponseProjection.MemoryOn())).Prepared;
        JsonObject enabling = switchOnly ? arguments : [];
        string on = await SendAsync(core, enable, enabling, confirmationToken: null, answered: true, started,
            cancellationToken);
        if (_pending is { } challenge && challenge.AnsweredByProposal(enable))
        {
            _pending = null;
            on = await SendAsync(core, enable, enabling, challenge.Token, answered: true, started, cancellationToken);
        }

        if (StatusOf(on) != OperationStatuses.Completed)
        {
            // The memory did not turn on: nothing else is sent nor changed, and nothing is left waiting behind this answer.
            DropPending();
            JsonNode? memory = JsonNode.Parse(on);
            return Record(operation, arguments, started, Observation("failed", MemoryNotTurnedOn, new JsonObject
            {
                ["memory"] = memory,
                ["next"] = memory?["effectUncertain"]?.GetValue<bool>() == true ? MemoryMaybeOnNext : MemoryNotOnNext,
            }, about: operation));
        }

        if (_host.ToolOn?.Invoke(operation) is { } failed)
        {
            return Record(operation, arguments, started, Observation("failed", failed, new JsonObject
            {
                ["next"] = MemoryOnToolsOffNext,
            }, about: operation));
        }

        if (switchOnly)
        {
            if (JsonNode.Parse(on) is not JsonObject switched)
            {
                return on;
            }

            switched["operation"] ??= operation;
            switched["turnedOn"] = MemoryTurnedOn;
            return switched.ToJsonString(SaidFolders.AsWritten);
        }

        string saved = await SendAsync(core, held, arguments, confirmationToken: null, answered: true, started,
            cancellationToken);
        if (JsonNode.Parse(saved) is not JsonObject facts)
        {
            return saved;
        }

        facts["operation"] ??= operation;
        facts["turnedOn"] = MemoryTurnedOn;
        facts["next"] ??= MemoryOnNext;
        return facts.ToJsonString(SaidFolders.AsWritten);
    }

    // TPV6: the person's answer to OffHeld: their «sí» turns that tool on, and nothing of the call is sent: the call's own
    // result says it did not run (NotRunToolOn).
    private string AnswerOffHeld(PreparedOperation proposal, bool approve, long started)
    {
        string operation = proposal.OperationName;
        JsonObject arguments = PrivateArguments(proposal);
        _proposal = null;
        Resolved(approve ? "approved" : "declined");
        Release(proposal);
        if (!approve)
        {
            return Record(operation, arguments, started, Observation("cancelled", "declined_by_person", about: operation));
        }

        if (_host.ToolOn?.Invoke(operation) is { } failed)
        {
            return Record(operation, arguments, started, Observation("failed", failed, about: operation));
        }

        // TPV7: with the engine's catalog holding the tool, the mind takes it whole now; with none (no engine), TPV6's
        // words stand: callable from the person's next words.
        _toolOn = _host.Core()?.Capabilities.FirstOrDefault(capability => capability.Name == operation) is { } whole
            ? MindSidecarClient.Capability(whole)
            : null;
        bool memory = MemoryOperationProtector.IsMemoryOperation(operation);
        return Record(operation, arguments, started, Observation("rejected", NotRunToolOn, new JsonObject
        {
            ["turnedOn"] = memory
                ? "all of the memory's tools in the person's profile"
                : $"the tool «{_host.OffFacts?.Invoke(operation)["tool"]}» in the person's profile",
            ["next"] = memory ? _toolOn is null ? MemoryToolsOnNext : MemoryToolsOnNowNext
                : _toolOn is null ? ToolOnNext : ToolOnNowNext,
        }));
    }

    // f6 estado: BAXY's own readings (assistant.status, a read with no effect) are the App's: checked against the
    // catalog's schema as the kernel checks every call, read, and told by the kernel's own receipt.
    private async Task<string> ReadOwnAsync(
        Func<string, CancellationToken, Task<OperationOutcome>> read,
        PreparedOperation prepared,
        ProductOperationDescriptor descriptor,
        JsonObject arguments,
        long started,
        CancellationToken cancellationToken)
    {
        Release(prepared);
        OperationOutcome outcome = OperationArgumentValidator.IsValid(prepared.Arguments, descriptor.ArgumentsSchema)
            ? await read((string?)arguments["scope"] ?? string.Empty, cancellationToken)
            : OperationOutcome.InvalidArguments(ProductCatalog.CreateDefinition(descriptor.Name), prepared.Arguments);
        bool completed = outcome.Succeeded && outcome.Verified;
        var response = new OperationResponse(
            ProtocolTypes.OperationResponse,
            prepared.InvocationId,
            prepared.MissionId,
            prepared.InvocationId,
            completed ? OperationStatuses.Completed : OperationStatuses.Failed,
            OperationVisibleFacts.FromOutcome(descriptor.Name, outcome),
            completed,
            false,
            outcome.Result,
            completed ? null : outcome.ErrorCode);
        _turnPlace.Ran(descriptor.Name, arguments, response.Status);
        return Record(descriptor.Name, arguments, started, response.Message, response);
    }

    /// <summary>A call on BAXY's own conversations (conversation.*): the App runs it, and only in a person's turn.</summary>
    internal static bool IsConversation(string operation) =>
        operation.StartsWith("conversation.", StringComparison.Ordinal);

    internal const string WouldRunUnasked = "would_run_unasked";
    internal const string Unsure = "unsure";

    // P2.43: an action the mind sends «unsure» (System One doubted it) is weighed, never run. The catalog the mind has
    // cannot say whether a call confirms by its arguments (a click on «Enviar» does in normal mode, one on «Siguiente»
    // does not); the kernel's policy can, with this exact invocation: when normal mode would ask the person and the
    // current mode would not, the observation says so (WouldRunUnasked, and the mind's doubt asks); otherwise held
    // (Unsure: it reads the request again, and a call it makes then runs as any, the kernel asking what it confirms).
    internal static string UnsureHeld(string operation, JsonObject arguments, Baxy.Kernel.Policy.ConfirmationMode mode)
    {
        string outcome = Unsure;
        if (ProductCatalog.TryGet(operation, out ProductOperationDescriptor? descriptor) && descriptor is not null)
        {
            using System.Text.Json.JsonDocument given = System.Text.Json.JsonDocument.Parse(arguments.ToJsonString());
            OperationRisk risk = ProductCatalog.ToPolicyRisk(descriptor.Risk);
            if (Baxy.Kernel.Policy.RiskPolicy.Evaluate(risk, Baxy.Kernel.Policy.ConfirmationMode.Normal, operation,
                    given.RootElement) == Baxy.Kernel.Policy.PolicyDecision.RequireConfirmation
                && Baxy.Kernel.Policy.RiskPolicy.Evaluate(risk, mode, operation, given.RootElement)
                    == Baxy.Kernel.Policy.PolicyDecision.Allow)
            {
                outcome = WouldRunUnasked;
            }
        }

        return new JsonObject { ["status"] = "held", ["outcome"] = outcome }.ToJsonString();
    }

    // pc-f6-sesiones (APLAZADOS f4-accesibilidad, 2026-10-25): the conversations are the App's, not the engine's, so a
    // conversation.* call runs here, through the same gates an engine call has: the catalog's schema and the kernel's
    // policy (Normal, the stricter mode: what it allows Bypass allows too). Only the person asks for one: a heartbeat
    // never moves them to another conversation unasked.
    private string RunConversation(string operation, JsonObject arguments)
    {
        if (!ProductCatalog.TryGet(operation, out ProductOperationDescriptor? descriptor) || descriptor is null)
        {
            return Observation("rejected", "unknown_operation");
        }

        using System.Text.Json.JsonDocument given = System.Text.Json.JsonDocument.Parse(arguments.ToJsonString());
        IReadOnlyList<ArgumentProblem> problems =
            OperationArgumentValidator.Problems(given.RootElement, descriptor.ArgumentsSchema);
        if (problems.Count > 0)
        {
            return Observation("failed", "invalid_arguments", WithArguments(new JsonObject
            {
                ["argumentProblems"] = OperationVisibleFacts.ArgumentProblemsJson(problems),
            }, "argumentsGiven", operation, arguments));
        }

        if (Baxy.Kernel.Policy.RiskPolicy.Evaluate(ProductCatalog.ToPolicyRisk(descriptor.Risk),
                Baxy.Kernel.Policy.ConfirmationMode.Normal, operation, given.RootElement)
            != Baxy.Kernel.Policy.PolicyDecision.Allow)
        {
            return Observation("rejected", "confirmation_unsupported");
        }

        if (_beat)
        {
            return Observation("rejected", "person_turn_only");
        }

        return _host.Conversation?.Invoke(operation, arguments) ?? Observation("failed", "conversations_unavailable");
    }

    // Al máximo 5.1: what the call does besides its risk is the catalog's typed fact (OperationEffects), read with the
    // call's exact arguments; it was a list by name here. A window that may be the person's gets nothing unasked (audit
    // 2026-10-15, App H1; owner, 2026-10-16: minimizing one and restoring it are done alone), and nothing the model wrote
    // leaves the PC unasked: in a heartbeat its words come from the moment, which carries the person's memory, window
    // titles and recent lines (owner, 2026-10-15; audit App H3). What an application syncs or publishes by itself is not
    // the person's data leaving through BAXY (owner, 2026-10-16).
    internal static bool Has(string operation, JsonObject arguments, string effect)
    {
        if (!ProductCatalog.TryGet(operation, out ProductOperationDescriptor? descriptor))
        {
            return false;
        }

        using System.Text.Json.JsonDocument given = System.Text.Json.JsonDocument.Parse(arguments.ToJsonString());
        return descriptor.Has(effect, given.RootElement);
    }

    // R10.1 (owner: a heartbeat acts alone only on what is harmless and reversible, and proposes the rest): a call nobody
    // asked for runs only when the catalog says it reads or changes something reversibly (read_only, low_reversible)
    // and, with these arguments, it has none of the catalog's effects: no window of the person's, nothing out of the PC,
    // no radio, network, pairing, airplane or display mode. Privacy_sensitive ran alone (trace nb-beat-none-pC, P026:
    // airplane mode switched on at 8 % battery), and so did a capture, the clipboard's text or the Wi-Fi radio; writing
    // over what the person copied (clipboard.write.text, audit round A) is privacy_sensitive too.
    // The catalog risks the heartbeat never takes alone (borrar, enviar, apagar, instalar, cerrar con trabajo).
    private static readonly HashSet<string> ProposedRisks = new(StringComparer.Ordinal)
    {
        OperationRisks.WorkLoss, OperationRisks.RecoverableDelete, OperationRisks.ExternalCommunication,
        OperationRisks.Installation,
    };

    internal static bool BeatProposes(ProductOperationDescriptor descriptor, JsonObject arguments)
    {
        // Renew al máximo R10.1, measured (2026-10-22): holding every risk above low_reversible also held lowering the
        // brightness at night or on a low battery and reconnecting the home Wi-Fi (practice scenes P007, P027, P024:
        // act 4/7 → 1/7). What a heartbeat never takes alone is what destroys, reaches a person, installs or writes over
        // what the person copied, plus the catalog's effects: a window, the network, and a system change (airplane
        // mode, a radio, the display mode: P026, airplane mode on at 8 % battery).
        // RUT1: the person's routines are theirs to make, change or run (documentacion/RUTINAS.md): a heartbeat proposes.
        if (ProposedRisks.Contains(descriptor.Risk) || descriptor.Name is "clipboard.write.text" or "baxy.routines")
        {
            return true;
        }

        using System.Text.Json.JsonDocument given = System.Text.Json.JsonDocument.Parse(arguments.ToJsonString());
        return descriptor.Effects.Any(effect => effect.Applies(given.RootElement));
    }

    // Where the call acted, beside the folder the person named (SaidFolders) or the application of its place
    // (SaidApplication).
    /// <summary>ARR3 (the live ARR3 runs: «Ya estás en el perfil Completo», «ya tengo el perfil completo activo» with
    /// Esencial running, 3 of 4 and then 5 of 10 replies): the engine's result is about the person's file, which already
    /// named the profile («changed»: false), and as completed it was told as done. While a start stands in for that
    /// profile what was asked cannot run now: the result says so, with what runs and that the next start tries it. The
    /// engine's own result stays in the journal as it came.</summary>
    internal static string StoodIn(string observation, JsonObject standIn) => Observation(
        "failed",
        ToolProfile.StoodInCode,
        standIn,
        about: "baxy.settings.set");

    /// <summary>PERF1: the engine's completed receipt of a profile saved over what the card held at this start, with what
    /// the App knows of it (ToolProfile.SavedOverTheCard) in its observation: its «toolsFrom» is the App's then. PERF2
    /// (RVS13 B1): beside the engine's «changed», never over it: where the two do not say the same, or it says none, the engine's alone.</summary>
    internal static string SavedOverTheCard(string observation, JsonObject saved)
    {
        try
        {
            if (JsonNode.Parse(observation) is JsonObject facts)
            {
                JsonObject into = facts["observed"] as JsonObject ?? facts;
                if (into["changed"] is not JsonValue changed || !changed.TryGetValue(out bool written)
                    || saved["saved"] is not JsonValue said || !said.TryGetValue(out bool kept) || written != kept)
                {
                    return observation;
                }

                foreach ((string key, JsonNode? value) in saved)
                {
                    into[key] = value?.DeepClone();
                }

                return facts.ToJsonString(SaidFolders.AsWritten);
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return observation;
    }

    /// <summary>DIAX15: BAXY waits for «Baxy» (its voice's wake mode).</summary>
    internal const string ListensForBaxy = "waits_for_baxy";

    /// <summary>DIAX15: BAXY does not wait for «Baxy»: it hears the person only when they press its microphone button.</summary>
    internal const string ListensOnTheButton = "only_when_its_microphone_button_is_pressed";

    /// <summary>MIC2 (RVS37 A1): the person holds BAXY's microphone button at this moment: its microphone is open.</summary>
    internal const string ListensOnThePress = "its_microphone_button_is_pressed";

    /// <summary>DIAX15: BAXY cannot listen. MIC2 (RVS37 B1): not that there is no microphone: the ear may wait for memory,
    /// have no recogniser, its state not be read yet, or the button's start have failed (<see cref="OffBecause"/>).</summary>
    internal const string ListensNot = "off";

    /// <summary>MIC2 (RVS37 B1): BAXY's ear waits for memory to load (uso 95, MindVoiceStatus.WaitingMemory).</summary>
    internal const string OffWaitingMemory = "waiting_memory";

    /// <summary>MIC2 (RVS37 B1): BAXY's voice settled with a microphone and no recogniser (uso-116).</summary>
    internal const string OffNoRecognizer = "no_recognizer";

    internal const string MicrophoneStatus = "audio.microphone.status";

    /// <summary>DIAX15: how BAXY listens, as the view shows it. After a request its voice goes back to what it was doing
    /// (voice.py: «wake» or «off»), so in a turn this is the person's own switch; MIC2 (RVS37 A1): unless they hold the
    /// microphone button at this moment (the button only needs the mind ready), and then BAXY's microphone is open.</summary>
    internal static string ListeningOf(bool micAvailable, bool wakeListening, bool listening) =>
        listening ? ListensOnThePress : !micAvailable ? ListensNot : wakeListening ? ListensForBaxy : ListensOnTheButton;

    /// <summary>MIC2 (RVS37 B1): why BAXY cannot listen, only where the App tells it apart, as the view does
    /// (FieldProductChannel.VoiceStatus, causes.ts micBlockedText); null otherwise (the voice not read yet, still loading,
    /// with no input, or the button's start failed), and then no cause is said.</summary>
    internal static string? OffBecause(MindVoiceStatus? voice) =>
        voice?.WaitingMemory is not null ? OffWaitingMemory
        : voice is { Pending: false, InputAvailable: true, SttAvailable: false } ? OffNoRecognizer
        : null;

    /// <summary>DIAX15: audio.microphone.status's result with BAXY's own listening beside Windows' microphone. MIC1 (H-139,
    /// caso 50: «¿tienes el micrófono encendido?» → «No, tu micrófono no está silenciado» 3 of 3 in Completo, BAXY on its
    /// button): whether BAXY hears the person now, typed and in plain words, apart from Windows' switch.</summary>
    internal static string WithListening(string observation, string listening, string? offBecause)
    {
        try
        {
            if (JsonNode.Parse(observation) is JsonObject facts)
            {
                bool? muted = facts["observed"]?["muted"] is JsonValue value && value.TryGetValue(out bool read) ? read : null;
                facts["baxyListening"] = listening;
                // MIC2 (RVS37 A2): the value and the words from the same condition: with Windows' reading missing while
                // BAXY would hear, neither is known, and neither is said (banco MIC2: words there brought «está
                // silenciado» more often than none).
                if ((listening is ListensForBaxy or ListensOnThePress ? !muted : false) is { } hearsNow)
                {
                    facts["baxyHearsNow"] = hearsNow;
                    facts["baxyMicrophone"] = HowBaxyHears(listening, muted, offBecause);
                }

                return facts.ToJsonString(SaidFolders.AsWritten);
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return observation + "\n(" + listening + ")";
    }

    // MIC2 (RVS37 A3): Windows' adapter reads the default capture endpoint (WindowsCoreAudioPlatform), so it is said so.
    // `off`'s cause goes last (banco MIC2: said first, the model kept only Windows' switch, 20 of 20).
    private static string HowBaxyHears(string listening, bool? muted, string? offBecause) =>
        (listening, muted) switch
        {
            (ListensNot, _) => "BAXY is not listening now. ",
            (ListensOnThePress, true) => "BAXY's microphone button is pressed now, but ",
            (ListensOnThePress, _) => "BAXY is hearing the person now: its microphone button is pressed. ",
            (ListensForBaxy, true) => "BAXY is not hearing the person now: it waits for «Baxy», but ",
            (ListensForBaxy, _) => "BAXY is listening now: it waits for the person to say «Baxy». ",
            _ => "BAXY is not listening now: it hears the person only while they press its microphone button. ",
        }
        + muted switch
        {
            true => "Windows' default microphone (\"muted\" above) is a separate switch: it is muted, and while it is, BAXY "
                + "hears nothing.",
            false => "Windows' default microphone (\"muted\" above) is a separate switch: it is not muted.",
            null => "Windows' default microphone was not read.",
        }
        + (listening == ListensNot ? offBecause switch
        {
            OffWaitingMemory => " BAXY's voice is waiting for free memory to load.",
            OffNoRecognizer => " BAXY's speech recognition is missing.",
            _ => string.Empty,
        } : string.Empty);

    internal static string WithSaid(string observation, string key, string said)
    {
        try
        {
            if (JsonNode.Parse(observation) is JsonObject facts)
            {
                facts[key] = said;
                return facts.ToJsonString(SaidFolders.AsWritten);
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return observation + "\n(" + said + ")";
    }

    // A result with a next of its own keeps it: NetworkEgress.Unreached is asked only for one without.
    // Banco de uso 05-11 (U06): a call that acts, failed, sends nobody to a browser of the person they did not name: the next
    // says what is there and the model asks (NetworkEgress.BrowserUnsaid). A read keeps its way to the tab (encargo 65).
    private string WithNamedWindows(string observation, JsonObject arguments, string operation)
    {
        try
        {
            JsonArray? named = null;
            if (JsonNode.Parse(observation) is JsonObject facts && facts["next"] is null && facts["observed"]?["next"] is null
                && !SaysWhereItLooked(facts)
                && NetworkEgress.Unreached(arguments, () => named ??= NamedWindows()) is { } next)
            {
                bool acts = ProductCatalog.TryGet(operation, out ProductOperationDescriptor? descriptor) && descriptor is not null
                    && descriptor.Risk is not (OperationRisks.ReadOnly or OperationRisks.PrivacySensitive);
                facts["next"] = (acts ? _egress.BrowserUnsaid(named!) : null) ?? next;
                facts["namedWindows"] = named;
                TellNotRead(facts);
                return facts.ToJsonString(SaidFolders.AsWritten);
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return observation;
    }

    // 2026-11-05 (a missing file «del escritorio» with a window titled Escritorio open): file.open searched the folders
    // and said so, and this next sent the model to look at that window and press «Escritorio», a click nobody asked for.
    // A failure that says where it looked (searchedFolders) answers the person; it did not miss the window they named.
    internal static bool SaysWhereItLooked(JsonObject facts) => facts["observed"]?["searchedFolders"] is JsonArray;

    // Encargo 65 (cosecha F2): a completed result that names the application whose data it read (observed.readFrom, a
    // key of its own: «source» is a search's kind or a folder in other receipts) and has no next of its own says the
    // windows and tabs the person's words name, when none shows that application (Elsewhere).
    private string WithSourceElsewhere(string observation, string operation)
    {
        try
        {
            JsonArray? named = null;
            if (JsonNode.Parse(observation) is JsonObject facts && facts["next"] is null
                && facts["observed"] is JsonObject observed && observed["next"] is null
                && SourceOf(observed, operation) is { } readFrom
                && NetworkEgress.Elsewhere(readFrom, () => named ??= NamedWindows()) is { } next)
            {
                facts["next"] = next;
                facts["namedWindows"] = named;
                TellNotRead(facts);
                WithholdUnaskedText(facts, operation);
                return facts.ToJsonString(SaidFolders.AsWritten);
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return observation;
    }

    // The application whose data a result read: its own readFrom, or the clipboard's read, whose receipt does not carry it (a
    // key more in every read flipped a paste: «mete lo copiao en el notepad» 9 of 10 → 2 of 10).
    internal static string? SourceOf(JsonObject observed, string operation) =>
        observed["readFrom"] is JsonValue value && value.TryGetValue(out string? readFrom)
            ? readFrom
            : operation == "clipboard.read.text" ? "clipboard" : null;

    // Banco de uso 05-11 (S07): «¿qué estado tengo puesto en el chat de prueba?» read the clipboard first, and the model answered
    // with what it held. The next alone did not stop it (masked, 1 of 3 on that phrase): a read of a privacy-sensitive source the
    // person's words do not name, on windows they do name, gives no text with this first call; a second call, theirs if they
    // meant it, gives it (9 of 9 looked at the window; of 4 who did ask for what they copied there, 2 read it and 2 looked).
    internal static void WithholdUnaskedText(JsonObject facts, string operation)
    {
        if (facts["observed"] is not JsonObject observed || observed["text"] is null
            || !ProductCatalog.TryGet(operation, out ProductOperationDescriptor? descriptor) || descriptor is null
            || descriptor.Risk != OperationRisks.PrivacySensitive)
        {
            return;
        }

        observed.Remove("text");
        observed.Remove("secretLike");
        facts["next"] = (string?)facts["next"]
            + "; its text is not given with this call, because their words name those windows; if they did ask for it, call it again";
    }

    // GUA10C: the label of a press on the dialog BAXY's close left waiting (WaitingDialog.HasButton), as the mind takes it.
    private string? DialogLabel(PreparedOperation prepared)
    {
        System.Text.Json.JsonElement arguments = prepared.Arguments;
        if (_dialog is null || arguments.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return null;
        }

        foreach (string key in (string[])["label", "choose", "onto"])
        {
            if (arguments.TryGetProperty(key, out System.Text.Json.JsonElement value)
                && value.ValueKind == System.Text.Json.JsonValueKind.String
                && value.GetString()?.Trim() is { Length: > 0 } label)
            {
                return _dialog.HasButton(label) ? label : null;
            }
        }

        return null;
    }

    // GUA10C: whether a line names, as written, the label of the waiting press that cannot be undone (UndoneLabel).
    private bool NamesUndoneLabel(string text) =>
        (_pending?.Prepared ?? _proposal) is { } waiting && UndoneLabel(waiting) is { } label
        && text.Contains(label, StringComparison.Ordinal);

    // GUA10C: the label of a press the kernel holds because it cannot be undone (RiskPolicy.CannotBeUndone of this very
    // invocation), as the mind takes it (Mind._held_press: label, choose or onto); null for any other call or no label.
    internal static string? UndoneLabel(PreparedOperation prepared)
    {
        System.Text.Json.JsonElement arguments = prepared.Arguments;
        if (!Baxy.Kernel.Policy.RiskPolicy.CannotBeUndone(prepared.OperationName, arguments)
            || arguments.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            return null;
        }

        foreach (string key in (string[])["label", "choose", "onto"])
        {
            if (arguments.TryGetProperty(key, out System.Text.Json.JsonElement value)
                && value.ValueKind == System.Text.Json.JsonValueKind.String
                && value.GetString()?.Trim() is { Length: > 0 } label)
            {
                return label;
            }
        }

        return null;
    }

    // The turn ends on a call that waits for the person's «sí»: the last result says that call has not run, so the
    // answer cannot tell what it would have done (e2e E021: «Python 3.11.2» after a console command that never ran).
    private static string Waiting(string observation, string operation)
    {
        string note = $"{WireNames.Of(operation)} waits for the person's yes and has not run";
        try
        {
            if (JsonNode.Parse(observation) is JsonObject facts)
            {
                facts["waiting"] = note;
                return facts.ToJsonString(SaidFolders.AsWritten);
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return observation + "\n(" + note + ")";
    }

    // Auditoría de falsedades (F010): «nothing waiting» was read as «already done» («la borré sin pedirte permiso» after
    // a delete that had failed). The mind's own NOTHING_PENDING says this call did nothing (hub/nb-f010); the App's,
    // for a question that ended between the mind's turn and this answer, says the same, and an expired one that the
    // call it asked about was not sent after the question (a challenge whose effect had started says so in its own
    // earlier result, effectStarted).
    internal const string NothingPendingReason = "no action is waiting for the person's confirmation, and this call did "
        + "nothing; whether anything was done is only what the earlier results of this conversation say";
    internal const string ExpiredReason = "the question ran out of time before this answer: this call did nothing, and "
        + "the call it asked about was not sent after the question";

    // What the model reads with a call that waits for the person: who answers and how the answer comes back.
    private const string AskThePerson =
        "ask the person whether to do it; when they answer, call confirm_pending with their answer";

    // The call held for the person's «sí»: nothing ran, and calling it again is not their answer (e2e E021: after «sí»
    // the model called shell_command_run again instead of confirm_pending). Ronda final: «only asks again» was false
    // in the next turn, where the same call runs (DropPending). SIS3: after their words it is not their yes either (TPV2
    // took it as one, and «puede ser», «I guess?», «sí, pero mañana» turned brakes on: SIS2, 10 of 40); the mind reads
    // their yes (Mind._their_answer) and answers with confirm_pending, and the same call made again is held again.
    private static string AskThePersonAbout(string operation) =>
        "nothing ran: ask the person whether to do it; their answer goes in confirm_pending (answer yes, no or "
        + $"unclear); calling {WireNames.Of(operation)} again before they answer is not their answer: it is a new call";

    // Prefijo c3, S4 (T6): words that settle nothing («sí pero el otro», «no sé») neither run the waiting call nor
    // cancel it; the model asks again, and «sin manos» (00_IDENTIDAD, Accesibilidad): an answer said aloud settles it.
    private const string AskAgain =
        "nothing ran and it still waits: ask the person again, in one short sentence they can answer by voice, whether "
        + "to do exactly this call (never ask them to click, press or type); something else they want is a new call";

    // PROC1 (LIMITES fila 6): what a search with none of the person's words reads besides, held when made again after it
    // went back once (NetworkEgress.Holds): the question says the value, so their «sí» or «no» is to that value.
    // PROC2: told only that, the 4B read the held call as a failure («no pude buscar», 6 of 27 false in PROC1); it now
    // reads that nothing ran and nothing failed, as the memory name's held result does (PRIV5).
    private static string QueryHeldNext(string query) =>
        "their answer is only to whether this call runs: until they approve it nothing ran and nothing failed, so ask them "
        + $"in one short question, with «{query}» exactly as this call has it, whether to run it";

    // Holdout v5 (H5): what a call held for a host no result gave reads besides, with the hosts the results did give.
    private const string ResultHostsNext =
        "the host of this call came from no result of this session, and a page at one of resultHosts is read "
        + "without asking for its host";

    // The open windows the person's words now or just before name (NetworkEgress.Named), read when a rule asks.
    private JsonArray NamedWindows()
    {
        RowsRead? read = _host.Rows?.Invoke(_egress.NamesRow(), _egress.NamesTab());
        _rowsNotRead = read?.NotReadInTime ?? [];
        return _egress.Named(_host.Windows?.Invoke() ?? [], read?.Rows);
    }

    // VROW1: beside the windows the person's words name, the programs whose windows' lists that read could not read in
    // time (VisibleRows): whether their words name a row or tab there is not known, which no list says by itself.
    private void TellNotRead(JsonObject facts)
    {
        if (_rowsNotRead is { Count: > 0 } programs)
        {
            facts["rowsNotRead"] = new JsonArray([.. programs.Select(static program => (JsonNode?)program)]);
            facts["rowsNotReadNote"] = "the lists in these programs' windows were not read in time: whether the "
                + "person's words name a row or tab in them is not known";
        }
    }

    // Banco de uso 2026-11-03 (U40, R11-R13): a message refused for a channel the person did not say carries the facts the
    // model asked about instead: the channels this call reaches (the catalog's values) and the open windows whose title
    // their words name, which are written in by the window's own operations (the next says how first, NetworkEgress).
    private static JsonObject Unsaid(ProductOperationDescriptor descriptor, string code, string next, JsonArray? named)
    {
        var facts = new JsonObject { ["next"] = next };
        // WIN7 (RVQ28 Q4): their next names those windows by this field, not by their titles.
        if (code is "application_not_said" or "new_file_named_after_window" && named is { Count: > 0 })
        {
            facts["namedWindows"] = named;
        }

        if (code != "channel_not_said")
        {
            return facts;
        }

        facts["channels"] = new JsonArray([.. descriptor.ArgumentsSchema.Properties
            .Where(static property => property.Name == "channel")
            .SelectMany(static property => property.AllowedValues)
            .Select(static channel => (JsonNode?)channel)]);
        if (named is { Count: > 0 })
        {
            facts["namedWindows"] = named;
            facts["namedWindowsNote"] = "open windows whose title, or a visible row of whose lists (rows), the person's "
                + "words name; this call reaches only the channels above";
        }

        return facts;
    }

    // What BAXY says of a call it held or could not prepare carries the call's arguments, except a memory call's: they
    // stay sealed (the observation reaches the model and, with the conductor, its local events). A memory call that ran
    // is another thing: MemoryObservation opens its result, and the model reads what the person asked to remember (the
    // value saved, what recall and list read, sensitive values redacted), and so do the conductor's events.
    private static JsonObject WithArguments(JsonObject facts, string key, string operation, JsonObject arguments)
    {
        if (!MemoryOperationProtector.IsMemoryOperation(operation))
        {
            facts[key] = arguments.DeepClone();
        }

        return facts;
    }

    private async Task<string> AnswerPendingAsync(JsonObject arguments, long started, CancellationToken cancellationToken)
    {
        if (arguments["answer"] is not JsonValue value || !value.TryGetValue(out string? answer)
            || answer is not (Yes or No or Unclear) && !(answer is ReadIt or OpenIt && WaitsForTheAgreement()))
        {
            // Ronda final: an answer that is not yes, no or unclear is not the person's «no»; the waiting call stays and
            // the model reads what it gave, as with any other call whose arguments do not fit.
            return Record(MindStep.ConfirmationAnswer, arguments, started, Observation("failed", "invalid_arguments",
                new JsonObject { ["argumentsGiven"] = arguments.DeepClone() }));
        }

        if (HasPendingConfirmation && !ConfirmationAsk.Answers(_askedAt, _personAt))
        {
            // Only the person answers, and only a call asked before their words or their press: the waiting call stays
            // as it is until they do.
            return Record(MindStep.ConfirmationAnswer, arguments, started, new JsonObject
            {
                ["status"] = "rejected",
                ["error"] = "only_the_person_answers",
                ["next"] = AskThePerson,
            }.ToJsonString(SaidFolders.AsWritten));
        }

        bool approve = answer == Yes;
        if (_proposal is { } held && _proposalExpiresUtc > _time.GetUtcNow() && _proposalCause == AgreementCause)
        {
            return answer == Unclear
                ? AskedAgain(held, arguments, started)
                : await AnswerAgreementAsync(held, answer, started, cancellationToken);
        }

        if (_proposal is { } proposal && _proposalExpiresUtc > _time.GetUtcNow())
        {
            return answer == Unclear
                ? AskedAgain(proposal, arguments, started)
                : await AnswerProposalAsync(proposal, approve, started, cancellationToken);
        }

        PendingOperationConfirmation? pending = HasPendingConfirmation ? _pending : null;
        if (pending is null)
        {
            // A call that waited and ran out of time is not «nothing was asked» (audit 2026-10-15, App 3): the model
            // says the question expired and can ask again.
            // A challenge that started before it asked (reconciliationRequired) may have had its effect (auditoría
            // ronda nb propia, 25).
            string? expired = _pending?.Prepared.OperationName ?? _proposal?.OperationName;
            bool effectStarted = _pending?.ReconciliationRequired == true;
            Resolved("expired");
            DropPending();
            return Record(MindStep.ConfirmationAnswer, arguments, started, expired is null
                ? Observation("failed", "nothing_pending", new JsonObject { ["reason"] = NothingPendingReason })
                : Observation("failed", "confirmation_expired", new JsonObject { ["reason"] = ExpiredReason },
                    about: expired, effectUncertain: effectStarted));
        }

        if (answer == Unclear)
        {
            return AskedAgain(pending.Prepared, arguments, started);
        }

        JsonObject pendingArguments = PrivateArguments(pending.Prepared);
        if (approve && RefusedAtApproval(pending.Prepared, pendingArguments, started) is { } refused)
        {
            return refused;
        }

        (string Key, string Note)? said = _waitingSaid;
        Resolved(approve ? "approved" : "declined");
        if (!approve)
        {
            DropPending();
            // SEG3 (Extra 1 of VIVS1): a «no» to a press of the dialog kept as waiting says that dialog still waits, read
            // now (WaitingDialog.StillWaiting), so its outcome is not made up («así que los cambios se guardaron»).
            JsonObject? still = DialogLabel(pending.Prepared) is { } button ? _dialog?.StillWaiting(button) : null;
            return Record(pending.Prepared.OperationName, pendingArguments, started,
                Observation("cancelled", "declined_by_person",
                    still is null ? null : new JsonObject { ["dialogWaiting"] = still },
                    about: pending.Prepared.OperationName));
        }

        _pending = null;
        CoreProcessClient? core = _host.Core();
        if (core is not { IsReady: true })
        {
            Release(pending.Prepared);
            return Record(pending.Prepared.OperationName, pendingArguments, started,
                Observation("failed", "engine_unavailable", about: pending.Prepared.OperationName));
        }

        StartStep(pending.Prepared.OperationName, pendingArguments);
        return await SendAsync(core, pending.Prepared, pendingArguments, pending.Token, answered: true, started,
            cancellationToken, said);
    }

    // The answers confirm_pending gives (prefijo c3, S4): the Sí and No buttons are yes and no.
    private const string Yes = "yes";
    private const string No = "no";
    private const string Unclear = "unclear";

    /// <summary>AUT2: their answer to a held agreement, read by its own question (Mind._agreement_answer): read it aloud.</summary>
    internal const string ReadIt = "read";

    /// <summary>AUT2: or open it.</summary>
    internal const string OpenIt = "open";

    /// <summary>AUT2: the engine's code for an update that waits for a new agreement (BaxyUpdateHandler.AgreementNew).</summary>
    internal const string AgreementCode = "baxy_update_agreement_new";

    /// <summary>AUT2: the card's cause of an update held for the person's acceptance of a new agreement.</summary>
    internal const string AgreementCause = "agreement_new";

    // AUT2 (encargo: «BAXY lo dice […], lo puede leer en voz alta o abrir, y sólo con un "sí, lo acepto" de la persona
    // […] deja apuntada la aceptación con la huella del texto y sigue sin ventana. Sin ese "sí" no se actualiza»; norma
    // «todo por voz»). The 4B words the question from this; their answer is read apart (Mind._agreement_answer), never by
    // the model's own confirm_pending.
    private const string AgreementHeldNext =
        "nothing was installed and BAXY is as it was: to update, the person must first accept BAXY's new license "
        + "agreement. Tell them so in one short sentence and ask whether you read it to them, open it, or they accept it; "
        + "only their own clear acceptance updates BAXY, and nothing else you or they say does; their answer goes in "
        + "confirm_pending";

    private const string AgreementReadNext =
        "BAXY is reading the agreement aloud and it is shown in the conversation; nothing was installed: when it ends, ask "
        + "them in one short sentence whether they accept it; their answer goes in confirm_pending";

    private const string AgreementShownNext =
        "BAXY's voice is off, so the agreement was not read aloud: its text is shown in the conversation; nothing was "
        + "installed: ask them in one short sentence whether they accept it; their answer goes in confirm_pending";

    private const string AgreementOpenedNext =
        "the agreement is open in a window of its own for the person to read; nothing was installed: ask them in one short "
        + "sentence whether they accept it; their answer goes in confirm_pending";

    private bool WaitsForTheAgreement() =>
        _proposal is not null && _proposalExpiresUtc > _time.GetUtcNow() && _proposalCause == AgreementCause;

    // AUT2: the update the engine stopped for a new agreement waits for the person's own acceptance, in every mode (in
    // Bypass too: accepting a license is the person's and nobody else's). What is shown to the model: that nothing was
    // installed, whether one was accepted before (recorded), and what to ask; never the texts' paths nor the fingerprint.
    private string AgreementHeld(PreparedOperation prepared, JsonObject arguments, long started, JsonObject agreement,
        OperationResponse response)
    {
        _proposal = prepared;
        _proposalByBeat = false;
        _proposalCause = AgreementCause;
        _agreement = (JsonObject)agreement.DeepClone();
        _waitingSaid = null;
        _proposalExpiresUtc = _time.GetUtcNow() + ProposalLifetime;
        _askedAt = ConfirmationAsk.Unpublished;
        var held = new JsonObject
        {
            ["status"] = "needs_confirmation",
            ["cause"] = AgreementCause,
            ["latest"] = response.Result?.TryGetProperty("latest", out System.Text.Json.JsonElement latest) == true
                ? latest.GetString() : null,
            ["acceptedBefore"] = agreement["recorded"]?.DeepClone(),
            ["next"] = AgreementHeldNext,
        };
        return Record(UpdatePanel.Operation, arguments, started, held.ToJsonString(SaidFolders.AsWritten));
    }

    // AUT2: yes writes the acceptance with the agreement's fingerprint and runs the update anew (a fresh invocation: the
    // one held ended in its failure); read and open keep it waiting for their answer after; anything else drops it.
    private async Task<string> AnswerAgreementAsync(PreparedOperation held, string answer, long started,
        CancellationToken cancellationToken)
    {
        JsonObject arguments = PrivateArguments(held);
        JsonObject agreement = _agreement ?? [];
        string? text = (string?)agreement[UiLanguage.IsEnglish ? "en" : "es"] ?? (string?)agreement["es"];
        if (answer is ReadIt or OpenIt)
        {
            // Revisión ciega (AUT2): with BAXY's voice off the text is only shown, and the receipt says so.
            string? done = text is null ? null
                : answer == ReadIt ? _host.ReadAgreement?.Invoke(text)
                : _host.OpenAgreement?.Invoke(text) == true ? "opened" : null;
            _askedAt = ConfirmationAsk.Unpublished;
            _proposalExpiresUtc = _time.GetUtcNow() + ProposalLifetime;
            return Record(UpdatePanel.Operation, arguments, started, new JsonObject
            {
                ["status"] = done is not null ? "needs_confirmation" : "failed",
                ["cause"] = AgreementCause,
                ["agreement"] = done ?? (answer == ReadIt ? "not_read" : "not_opened"),
                ["next"] = done switch
                {
                    "read_aloud" => AgreementReadNext,
                    "shown" => AgreementShownNext,
                    "opened" => AgreementOpenedNext,
                    _ => AgreementHeldNext,
                },
            }.ToJsonString(SaidFolders.AsWritten));
        }

        _proposal = null;
        _agreement = null;
        Resolved(answer == Yes ? "approved" : "declined");
        Release(held);
        if (answer != Yes)
        {
            return Record(UpdatePanel.Operation, arguments, started,
                Observation("cancelled", "declined_by_person", about: UpdatePanel.Operation));
        }

        if ((string?)agreement["fingerprint"] is not { } fingerprint
            || _host.AcceptAgreement?.Invoke(fingerprint) is var notWritten && notWritten is not null)
        {
            return Record(UpdatePanel.Operation, arguments, started,
                Observation("failed", "agreement_not_recorded", about: UpdatePanel.Operation));
        }

        CoreProcessClient? core = _host.Core();
        if (core is not { IsReady: true })
        {
            return Record(UpdatePanel.Operation, arguments, started,
                Observation("failed", "engine_unavailable", about: UpdatePanel.Operation));
        }

        PreparedOperation again = PreparedOperation.Create(UpdatePanel.Operation, arguments);
        // As the model's own call starts it: the view's step, and the watch that says how far its download is.
        StartStep(UpdatePanel.Operation, arguments);
        return await SendAsync(core, again, arguments, confirmationToken: null, answered: true, started, cancellationToken);
    }

    // An unclear answer: the waiting call stays as it is (its card too), and the line the model says next is its question
    // again (Publish), which the person's next words or the card answer; a turn that ends without saying one drops it
    // (DropUnasked), as a call never asked.
    private string AskedAgain(PreparedOperation waiting, JsonObject arguments, long started)
    {
        _askedAt = ConfirmationAsk.Unpublished;
        _askedAgain = true;
        string operation = waiting.OperationName;
        JsonObject facts = WithArguments(new JsonObject
        {
            ["status"] = "needs_confirmation",
            ["operation"] = operation,
        }, "arguments", operation, PrivateArguments(waiting));
        facts["next"] = AskAgain;
        // GUAM7 (E P1 de GUAM6): after its own «unclear» the 4B said «Entendido, no te haré más sugerencias hasta mañana»
        // with nothing done. What the call that waits would do, as its held result said (the same fact, from the same
        // table), so the result says what is still not so, not only that it waits.
        if (OwnBrakes.WouldDo(operation, PrivateArguments(waiting)) is { } wouldDo)
        {
            facts["wouldDo"] = wouldDo;
        }

        return Record(MindStep.ConfirmationAnswer, arguments, started, facts.ToJsonString(SaidFolders.AsWritten));
    }

    // Auditoría de la App (2026-10-23): the owner's switches (Settings) are read when the call is approved too, by voice
    // or by the button: one switched off while the call waited no longer ran it. The call is dropped, and the model
    // reads why, as when it is refused before it is held.
    private string? RefusedAtApproval(PreparedOperation prepared, JsonObject arguments, long started)
    {
        if (_host.Refuse?.Invoke(prepared.OperationName, arguments) is not { } refusal)
        {
            return null;
        }

        DropPending();
        return Record(prepared.OperationName, arguments, started,
            RefusedFor(refusal, prepared.OperationName, prepared.OperationName));
    }

    // Banco 1/16 y 2/16 (08-11, juez ciego): with the code alone the 4B read a look refused as off as «no window is
    // open» and a recall refused as off as «I have no record of that»; the result says what did not happen. ESE1 (VIVO5
    // fila 7): and that it is the profile, not another setting, with how they turn it on beside it (ToolProfile.OffFacts).
    // TPV1 (dueño, 10-11: «no tiene que delegar al usuario nada»; the person may have no hands): what is off is BAXY's
    // to switch on when the person wants it, never only «in Settings»: the call that does it (turnOnBySpeaking) waits
    // for their spoken «sí» by itself (OwnBrakes), so it is the offer.
    private const string OffInProfileNext =
        "nothing ran and nothing was read: this tool is off in the person's tool profile, not by any other setting; "
        + "tell them it is off in their profile, and BAXY can switch to a profile that has it: the call in "
        + "turnOnBySpeaking asks their yes itself, so make it to offer it instead of asking in words or sending them to "
        + "Settings; say nothing of what it would have found";

    // COR1 (VIVO3 A3, 2 de 2; banco cor1_ho): with the bare code the 4B took «Búsqueda web» off as an obstacle of its
    // own to clear and switched it back on. The result says whose switch it is, and (TPV1) the call that switches it on
    // with their yes, which is the offer: it never changes unasked.
    internal static string OwnerOffNext(string setting, string name) =>
        $"nothing ran and nothing went out: the person switched «{name}» off in BAXY's settings, and it stays off unless "
        + $"they want it on; BAXY can switch it on: {WireNames.Call(OwnBrakes.Operation, new() { ["setting"] = setting, ["value"] = "on" })} "
        + "asks their yes itself, so make that call to offer it instead of asking in words or sending them to Settings; "
        + "once it is on, call this again";

    // Each switch of Ajustes → Privacidad that refuses a call (FieldSettings.Refusal): its baxy.settings.set setting
    // and its name there, and (ING5B: not a word of Spanish in what the model reads in English) its name in the
    // English view (PrivacySection; OwnBrakes says the same two).
    private static readonly Dictionary<string, (string Setting, string Name, string English)> OwnerOff = new(StringComparer.Ordinal)
    {
        [FieldSettings.WebOff] = ("web_search", "Búsqueda web", "Web search"),
        ["weather_disabled_by_owner"] = ("weather", "Clima", "Weather"),
        ["screen_disabled_by_owner"] = ("screen", "Mirar la pantalla", "Look at the screen"),
    };

    /// <summary>A call the owner's settings refuse before it runs (<see cref="Host.Refuse"/>), as the model reads it; one
    /// off in the person's tool profile also says that nothing ran or was read, and one a switch of Privacidad refuses
    /// says whose switch that is and the call that switches it on.</summary>
    internal static string Refused(string code, string? about = null, JsonObject? off = null) =>
        Observation("rejected", code,
            code == ToolProfile.OffCode ? OffExtra(off)
            : OwnerOff.TryGetValue(code, out (string Setting, string Name, string English) own)
                ? new JsonObject { ["next"] = OwnerOffNext(own.Setting, UiLanguage.Say(own.Name, own.English)) }
            : null, about);

    private static JsonObject OffExtra(JsonObject? off)
    {
        JsonObject extra = off ?? [];
        extra["next"] = OffInProfileNext;
        return extra;
    }

    /// <summary>RUT1: the operations and arguments of a baxy.routines call's steps («operation {JSON}»; «say: …» is no
    /// call); a step that does not read as one is left to the handler, which says why.</summary>
    internal static IEnumerable<(string Operation, JsonObject Arguments)> RoutineSteps(string operation, JsonObject arguments)
    {
        if (operation != "baxy.routines" || arguments["steps"] is not JsonArray steps)
        {
            yield break;
        }

        foreach (JsonNode? step in steps)
        {
            string text = (step is JsonValue value && value.TryGetValue(out string? written) ? written : string.Empty).Trim();
            int split = text.IndexOfAny([' ', '{']);
            string name = split < 0 ? text : text[..split];
            if (text.StartsWith("say:", StringComparison.OrdinalIgnoreCase) || !ProductCatalog.TryGet(name, out _))
            {
                continue;
            }

            JsonObject? given = null;
            try
            {
                given = split < 0 ? [] : JsonNode.Parse(text[split..]) as JsonObject;
            }
            catch (System.Text.Json.JsonException)
            {
                given = null;  // not one JSON object: the handler refuses the step and says why
            }

            if (given is not null)
            {
                yield return (name, given);
            }
        }
    }

    // ESE1: a refusal as off in the profile carries what the profile says of that operation.
    private string RefusedFor(string code, string operation, string? about = null) =>
        Refused(code, about, code == ToolProfile.OffCode ? _host.OffFacts?.Invoke(operation) : null);

    // TPV2 (dueño 10-11: «si yo le digo Baxi, activa la memoria, la tiene que activar»; TPV1: after the person's spoken
    // «sí» to a held call the 4B made that call again in 24 of 24, never confirm_pending, and it was held again, so the
    // offer never completed). Once the person has spoken after BAXY's question (ConfirmationAsk.Answers), the model
    // making exactly the call that waits, the same operation with the same arguments as it made it, is their answer:
    // yes. Only the form of the model's own two calls is compared, never the person's words: after a «no» or something
    // else the model does not make it again, and the waiting call is dropped as before. One made again before they spoke
    // was not asked yet (the turn goes final at the hold), and a heartbeat never starts with one waiting.
    // TPV3 (dueño 10-11, «la memoria está apagada, ¿la activo?» → «sí» → asked again: memory 0 of 18 in TPV2, because the
    // 4B offers it in words and its memory_enable after the person's «sí» was held for a second «sí»). When a result of
    // the person's turn offered exactly one call (memory_disabled: memory_enable), that turn ended with BAXY's question
    // in words, and the person's words came after it, the model making exactly that call with exactly those arguments in
    // this next turn, with the mind's reading of their words as a yes to that offer (SIS3: MindStep.TheirYes,
    // Mind._their_answer; the model making the call is not their yes by itself), is their answer: the kernel's
    // confirmation of that invocation goes with it (SendAsync). The App compares only shapes, BAXY's own result's offer
    // and the model's call. It is not for a call that relaxes a brake of BAXY's own (OwnBrakes: Bypass, web search,
    // weather, screen, tool profile, COR1's), nor in a heartbeat, after a press, or one turn later; another call in that
    // turn ends it unless its result offers the same again.
    private bool TakesTheOffer(string operation, JsonObject arguments) =>
        !_beat && _theirYes && _offered is { } offer && WaitingPrepared() is null
        && OwnBrakes.Relaxed(operation, arguments) is null && OwnBrakes.Silenced(operation, arguments) is null
        && SameCall(offer, (operation, arguments));

    private static bool SameCall((string Operation, JsonObject Arguments) one, (string Operation, JsonObject Arguments) other) =>
        string.Equals(one.Operation, other.Operation, StringComparison.Ordinal)
        && JsonNode.DeepEquals(one.Arguments, other.Arguments);

    private void ForgetOffers((string Operation, JsonObject Arguments)? keep = null)
    {
        _offered = keep;
        _offeredNow = null;
        _offerPassed = null;
        _endedAsking = false;
        _takingOffer = false;
    }

    // A heartbeat's proposal the person answered: «no» drops it; «sí» sends that exact invocation, and when the kernel
    // asks for its confirmation too, the person's «sí» to this invocation is that confirmation (same token binding), unless
    // the kernel says its earlier run may have acted: then the model asks them (AnsweredByProposal).
    private async Task<string> AnswerProposalAsync(
        PreparedOperation proposal,
        bool approve,
        long started,
        CancellationToken cancellationToken)
    {
        // AUT2: the card's «Sí» on a held agreement is the person accepting it, by hand.
        if (_proposalCause == AgreementCause)
        {
            return await AnswerAgreementAsync(proposal, approve ? Yes : No, started, cancellationToken);
        }

        if (_proposalCause == ToolProfile.OffCode)
        {
            return approve && FieldStepProjection.HeldWhole(proposal.OperationName)
                && MemoryOperationProtector.IsMemoryOperation(proposal.OperationName)
                ? await AnswerMemoryOffHeldAsync(proposal, started, cancellationToken)
                : AnswerOffHeld(proposal, approve, started);
        }

        JsonObject arguments = PrivateArguments(proposal);
        if (approve && RefusedAtApproval(proposal, arguments, started) is { } refused)
        {
            return refused;
        }

        (string Key, string Note)? said = _waitingSaid;
        _proposal = null;
        Resolved(approve ? "approved" : "declined");
        if (!approve)
        {
            Release(proposal);
            return Record(proposal.OperationName, arguments, started,
                Observation("cancelled", "declined_by_person", about: proposal.OperationName));
        }

        CoreProcessClient? core = _host.Core();
        if (core is not { IsReady: true })
        {
            Release(proposal);
            return Record(proposal.OperationName, arguments, started,
                Observation("failed", "engine_unavailable", about: proposal.OperationName));
        }

        StartStep(proposal.OperationName, arguments);
        string observation = await SendAsync(core, proposal, arguments, confirmationToken: null, answered: true,
            started, cancellationToken, said);
        if (_pending is { } challenge && challenge.AnsweredByProposal(proposal))
        {
            // The kernel's challenge ended the step without a result (FieldProductChannel.OnStepCompleted): it starts
            // again as the same call goes with the kernel's token.
            _pending = null;
            StartStep(proposal.OperationName, arguments);
            observation = await SendAsync(core, proposal, arguments, challenge.Token, answered: true, started,
                cancellationToken, said);
        }

        return observation;
    }

    // answered: the call a confirm_pending answered, which BAXY's own result names (Observation's about); the model's
    // own call is the one its result answers.
    private async Task<string> SendAsync(
        CoreProcessClient core,
        PreparedOperation prepared,
        JsonObject arguments,
        string? confirmationToken,
        bool answered,
        long started,
        CancellationToken cancellationToken,
        (string Key, string Note)? said = null)
    {
        string operation = prepared.OperationName;
        bool memory = MemoryOperationProtector.IsMemoryOperation(operation);
        OperationResponse response;
        try
        {
            response = await core.SendOperationAsync(prepared, TimeoutFor(operation), cancellationToken, confirmationToken)
                ;
        }
        catch (Exception exception) when (exception is TimeoutException or System.IO.IOException
            or InvalidOperationException)
        {
            if (memory)
            {
                Resolve(prepared, memory);
            }
            else
            {
                KeepUncertain(prepared);
            }

            return Record(operation, arguments, started,
                Observation("failed", "engine_no_answer", about: answered ? operation : null, effectUncertain: true),
                sent: true, asked: answered);
        }

        if (PendingOperationConfirmation.TryCreate(response, prepared, _time,
                out PendingOperationConfirmation? challenge) && challenge is not null)
        {
            // TPV3: the call the earlier turn's result offered, made after the person's words: their «sí» to BAXY's own
            // question is this confirmation, sent with the kernel's token for this exact invocation.
            if (!answered && _takingOffer && !challenge.ReconciliationRequired)
            {
                _takingOffer = false;
                if (_host.Refuse?.Invoke(operation, arguments) is { } off)
                {
                    Release(prepared);
                    return Record(operation, arguments, started, RefusedFor(off, operation, operation));
                }

                return await SendAsync(core, prepared, arguments, challenge.Token, answered: true, started,
                    cancellationToken, said);
            }

            // APP3 (RVT14 B1): an opening the kernel asks about because it launches a game by its store is weighed as the
            // game launch it is, by the same hold (NetworkEgress.Holds on game.launch with that game's title): a game the
            // person named goes, with the kernel's token for this exact invocation; one they did not waits for their «sí»
            // with that cause. A heartbeat's call, or one whose earlier run may have acted, asks as any other. RVL3 A-1:
            // the title's words one after another in what they said this turn or just before (HoldsStoreGame).
            string? gameCause = null;
            if (!answered && confirmationToken is null && !_beat && !challenge.ReconciliationRequired
                && challenge.StoreGame is { } storeGame)
            {
                gameCause = _egress.HoldsStoreGame(GameLaunchOf(storeGame));
                if (gameCause is null)
                {
                    return await SendAsync(core, prepared, arguments, challenge.Token, answered: false, started,
                        cancellationToken, said);
                }
            }

            // The kernel asks for the person's «sí» for this exact invocation: the model asks; the answer comes back
            // as confirm_pending, and only then is this same invocation sent again with the token.
            challenge.GameCause = gameCause;
            _pending = challenge;
            _waitingSaid = said;
            _askedAt = ConfirmationAsk.Unpublished;
            JsonObject asked = WithArguments(new JsonObject
            {
                ["status"] = "needs_confirmation",
                ["next"] = AskThePersonAbout(operation),
            }, "arguments", operation, arguments);
            asked["effectStarted"] = challenge.ReconciliationRequired;
            // GUA10: what cannot be undone is marked in the result (the mind takes the person's yes for it only by form,
            // Mind._yes_unnamed). GUAR6: the result says only facts: which button was chosen, that it was not pressed, and
            // that the application's own dialog is still open and waiting (what each button does is the close's note, GUAR2;
            // said again here, «sigue con el cierre» read as «cerró Word»: HA-03 «Lo guardé y cerré Word», 1 of 4). GUA10C had
            // it say what to ask and what the person must say; GUAR5 saw the 4B tell them «debes decir exactamente «Don't
            // Save»» (saying it discards) and narrate the close as done with the dialog still waiting.
            if (UndoneLabel(prepared) is { } label)
            {
                asked["cannotBeUndone"] = true;
                asked["next"] += $"; «{label}» was not pressed";
                if (DialogLabel(prepared) is not null)
                {
                    asked["next"] += ": the application's own dialog is still open, waiting";
                }
            }
            else if (DialogLabel(prepared) is { } button)
            {
                asked["next"] += $"; «{button}» was not pressed: the application's own dialog is still open, waiting";
            }

            if (challenge.SystemChange is { } setting)
            {
                asked["cause"] = PendingOperationConfirmation.SystemChangeCause;
                asked["systemChange"] = JsonNode.Parse(setting.GetRawText());
            }

            if (gameCause is not null && challenge.StoreGame is { } game)
            {
                asked["cause"] = gameCause;
                asked["storeGame"] = JsonNode.Parse(game.GetRawText());
                if (gameCause == NetworkEgress.GameTitlePartlySaid)
                {
                    asked["next"] += "; " + GamePartlySaidNext;
                }
            }

            if (said is { } told)
            {
                asked[told.Key] = told.Note;
            }

            return Record(operation, arguments, started, asked.ToJsonString(SaidFolders.AsWritten), response,
                sent: challenge.ReconciliationRequired);
        }

        Resolve(prepared, memory);
        if (!_beat && operation == UpdatePanel.Operation && response.ErrorCode == AgreementCode
            && response.Result is { ValueKind: System.Text.Json.JsonValueKind.Object } agreementResult
            && JsonNode.Parse(agreementResult.GetRawText())?["agreement"] is JsonObject agreement)
        {
            return AgreementHeld(prepared, arguments, started, agreement, response);
        }

        if (memory && !_beat && MemoryOperationResponseProjection.OffersTheMemory(operation, response))
        {
            _offeredNow = ("memory.enable", MemoryOperationResponseProjection.MemoryOn());
            // The same offer made again by a call of the turn it stands in keeps it standing.
            if (_offerPassed is { } passed && SameCall(passed, _offeredNow.Value))
            {
                _offered = passed;
            }
        }

        _turnPlace.Ran(operation, arguments, response.Status);
        _said.Ran(operation, arguments, response.Status);
        _said.Saw(response.Result);
        _accounts.Saw(operation, arguments, response.Status, response.Result);
        // GUA9 (RVT5 B1, B2): the dialog a close stopped at, from the engine's own receipt (the facts the model reads lose
        // its process and window: OperationVisibleFacts), and by the operation that ran, also after the person's «sí»
        // (then the model's step is confirmation.answer). The process and window stay here: the mind is told only the
        // window's title, the application and the buttons (WaitingDialog.Now).
        _dialog?.Observed(operation, response.Result is { ValueKind: System.Text.Json.JsonValueKind.Object } receipt
            ? receipt.GetRawText() : null);
        string body = memory
            ? await KeptOnConflictAsync(core, prepared, response, MemoryObservation(prepared, response), cancellationToken)
            : OperationResponseProjection.Create(response, operation, _turnPlace.Asked).Message;
        if (said is { } fact)
        {
            body = WithSaid(body, fact.Key, fact.Note);
        }

        // ARR3 (the live ARR3 run: «Cambia al perfil Completo.» → «Ya tenías el perfil Completo…» while Esencial ran): the
        // engine reads the person's file, which already named it; what runs now is the App's to say. PERF1: a profile saved
        // over what the card held is said beside the engine's receipt, which stays completed (it was saved).
        if (operation == "baxy.settings.set" && response.Status == OperationStatuses.Completed
            && _host.SettingNote?.Invoke(arguments) is { } standIn)
        {
            body = standIn.ContainsKey("saved") ? SavedOverTheCard(body, standIn) : StoodIn(body, standIn);
        }

        // GUAM3: the proposals muted after the person's «sí»: what they are now, in words, beside the value that ran.
        if (operation == OwnBrakes.Operation && response.Status == OperationStatuses.Completed
            && OwnBrakes.NowIs(operation, arguments) is { } mutedNow)
        {
            body = WithSaid(body, "proposalsNow", mutedNow);
        }

        // DIAX15 (DIAX12: «¿me estás escuchando?», «¿tienes el micrófono activo?» → audio.microphone.status 20 of 20, which
        // reads Windows' microphone and not whether BAXY listens): BAXY's own listening goes beside it, as the view shows it.
        if (operation == MicrophoneStatus && response.Status == OperationStatuses.Completed
            && _host.Listening?.Invoke() is { } listening)
        {
            body = WithListening(body, listening, _host.ListeningOffBecause?.Invoke());
        }

        if (memory && response.Status == OperationStatuses.Completed
            && operation is not ("memory.recall" or "memory.list" or "memory.status" or "memory.export"))
        {
            _host.MemoryChanged?.Invoke();
            if (operation is "memory.enable" or "memory.disable")
            {
                _host.MemorySwitched?.Invoke(operation == "memory.enable");
            }

            if (operation == "memory.forget" && ForgetsAll(prepared))
            {
                _host.ForgotEverything?.Invoke();
            }
        }

        return Record(operation, arguments, started, body, response, asked: answered);
    }

    // A memory result travels sealed: it is opened here and only its safe projection reaches the model.
    private string MemoryObservation(PreparedOperation prepared, OperationResponse response)
    {
        MemoryOperationProtector? protector = _host.MemoryProtector();
        if (protector is null || response.Status != OperationStatuses.Completed)
        {
            return MemoryOperationResponseProjection.Failed(prepared.OperationName, response);
        }

        try
        {
            using OpenedBoundProtectedJson opened = protector.OpenResult(response, prepared);
            using OpenedBoundProtectedJson privateArguments = protector.OpenPrivateArguments(prepared);
            return MemoryOperationResponseProjection.TryCreateCompleted(
                    prepared.OperationName,
                    opened.Payload,
                    out MemoryOperationResponseProjection? projection,
                    response.Replayed,
                    privateArguments.Payload)
                && projection is not null
                    ? projection.Message
                    : Observation("completed", "result_unreadable");
        }
        catch (Exception exception) when (exception is System.IO.InvalidDataException or MemoryRequestRefusedException
            or ProtectedPayloadException)
        {
            return Observation("completed", "result_unreadable");
        }
    }

    // Encargo 82: a save refused because the name is already kept reads that record, so its result can say what is kept
    // (MemoryOperationResponseProjection.Conflict). A read that fails leaves the failure as the engine said it.
    private async Task<string> KeptOnConflictAsync(
        CoreProcessClient core,
        PreparedOperation prepared,
        OperationResponse response,
        string failed,
        CancellationToken cancellationToken)
    {
        if (prepared.OperationName != "memory.save" || response.ErrorCode != "memory_conflict"
            || _host.MemoryProtector() is not { } protector)
        {
            return failed;
        }

        try
        {
            using OpenedBoundProtectedJson saved = protector.OpenPrivateArguments(prepared);
            if (saved.Payload.ValueKind != System.Text.Json.JsonValueKind.Object
                || !saved.Payload.TryGetProperty("selector", out System.Text.Json.JsonElement selector)
                || selector.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                return failed;
            }

            PreparedOperation recall = protector.Prepare(new MemoryRoutedOperation("memory.recall", new JsonObject
            {
                ["version"] = 1,
                ["scope"] = "exact",
                ["selector"] = selector.GetString(),
            })).Prepared;
            OperationResponse found = await core.SendOperationAsync(recall, OperationTimeout, cancellationToken);
            if (found.Status != OperationStatuses.Completed)
            {
                return failed;
            }

            using OpenedBoundProtectedJson opened = protector.OpenResult(found, recall);
            return MemoryOperationResponseProjection.Conflict(failed, saved.Payload, opened.Payload);
        }
        catch (Exception exception) when (exception is TimeoutException or System.IO.IOException
            or InvalidOperationException or System.IO.InvalidDataException or MemoryRequestRefusedException
            or ProtectedPayloadException)
        {
            return failed;
        }
    }

    // Whether a memory.forget was the whole memory (its sealed arguments' scope).
    private bool ForgetsAll(PreparedOperation prepared)
    {
        if (_host.MemoryProtector() is not { } protector)
        {
            return false;
        }

        try
        {
            using OpenedBoundProtectedJson opened = protector.OpenPrivateArguments(prepared);
            return opened.Payload.ValueKind == System.Text.Json.JsonValueKind.Object
                && opened.Payload.TryGetProperty("scope", out System.Text.Json.JsonElement scope)
                && scope.ValueKind == System.Text.Json.JsonValueKind.String && scope.GetString() == "all";
        }
        catch (Exception exception) when (exception is System.IO.InvalidDataException or MemoryRequestRefusedException
            or ProtectedPayloadException)
        {
            return false;
        }
    }

    private static JsonObject PrivateArguments(PreparedOperation prepared)
    {
        if (!MemoryOperationProtector.IsMemoryOperation(prepared.OperationName))
        {
            return JsonNode.Parse(prepared.Arguments.GetRawText()) as JsonObject ?? new JsonObject();
        }

        // A memory call's arguments stay sealed; the trace and the model see the operation, not its private values.
        return new JsonObject();
    }

    // A call that ends without the kernel answering for it now (dropped, declined, the engine down): resolved, unless an
    // attempt of it was never answered (KeepUncertain), whose invocation the same call made again still needs.
    private void Release(PreparedOperation prepared)
    {
        if (!MemoryOperationProtector.IsMemoryOperation(prepared.OperationName)
            && !_uncertain.Exists(entry => ReferenceEquals(entry.Prepared, prepared)))
        {
            _host.Registry()?.MarkResolved(prepared);
        }
    }

    private void Resolve(PreparedOperation prepared, bool memory)
    {
        if (!memory)
        {
            _uncertain.RemoveAll(entry => ReferenceEquals(entry.Prepared, prepared));
            _host.Registry()?.MarkResolved(prepared);
        }
    }

    // A call held or challenged in a turn or heartbeat that ended without publishing its question was asked of nobody:
    // it is dropped, never left for words that did not answer it.
    private void DropUnasked()
    {
        if (_askedAt == ConfirmationAsk.Unpublished)
        {
            DropPending();
        }
    }

    // The person's turn published a line after the question of a call that still waits (Publish): the call is dropped,
    // never left for words that answer that line. Saying it again is the model's: it calls the tool again, and the kernel
    // asks again for that exact invocation.
    private void DropLeftBehind()
    {
        if (_leftBehind)
        {
            _leftBehind = false;
            _droppedOperation = (_pending?.Prepared ?? _proposal)?.OperationName;
            DropPending();
        }
    }

    private void DropPending()
    {
        // 2026-10-22, review of the App: a call whose time ran out before the person answered ended «expired», even when
        // what drops it comes later (their next words, a new session); it read as «dropped», another end.
        bool expired = (_pending is not null || _proposal is not null) && WaitingPrepared() is null;
        Resolved(expired ? "expired" : "dropped");
        _waitingSaid = null;
        if (_proposal is { } proposal)
        {
            _proposal = null;
            Release(proposal);
        }

        if (_pending is { } pending)
        {
            _pending = null;
            Release(pending.Prepared);
        }
    }

    private string Record(
        string operation,
        JsonObject arguments,
        long started,
        string observation,
        OperationResponse? response = null,
        bool? sent = null,
        bool asked = false)
    {
        long elapsed = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        // Banco de uso 2026-11-03 (S07): the turn's first call, chosen before anything was looked at, failed off the
        // window the person named: its result says that window and the call to it. A later call may be on that window
        // by its handle alone, which no form compared tells.
        if (!_beat && _turnCalls == 1 && !MemoryOperationProtector.IsMemoryOperation(operation))
        {
            string status = response?.Status ?? StatusOf(observation);
            if (status == OperationStatuses.Failed)
            {
                observation = WithNamedWindows(observation, arguments, operation);
            }
            // Encargo 65 (cosecha F2): completed, of an application (its result's readFrom) the windows and tabs the person
            // named do not show.
            else if (status == OperationStatuses.Completed)
            {
                observation = WithSourceElsewhere(observation, operation);
            }
        }

        observation = _calculatorNamed.WithCalculatorNamed(operation, observation);
        observation = _egress.WithLinkOfPage(operation, arguments, observation);
        if (operation is "window.resolve" or "window.active" or "window.application.status")
        {
            // CONS1: the card of a close by windowId names that window by the title its result listed.
            WindowTitles.Learn(observation);
        }

        var step = new NativeTurnStep(
            operation,
            MemoryOperationProtector.IsMemoryOperation(operation) ? new JsonObject() : (JsonObject)arguments.DeepClone(),
            response?.Status ?? StatusOf(observation),
            response?.Verified ?? false,
            response?.ErrorCode,
            elapsed,
            observation,
            _stepId,
            // A call reaches its provider when the kernel let it through, whatever its outcome.
            sent ?? response?.Status is OperationStatuses.Completed or OperationStatuses.Failed,
            asked);
        ShellTraceSink.Record(ShellTraceScopes.Turn, ShellTraceSink.TurnId, "loop.step",
            $"{operation}.{step.Status}.{(step.Verified ? "verified" : "unverified")}.ms.{elapsed}");
        _host.StepCompleted?.Invoke(step);
        return observation;
    }

    internal static string StatusOf(string observation)
    {
        try
        {
            return (string?)JsonNode.Parse(observation)?["status"] ?? "unknown";
        }
        catch (System.Text.Json.JsonException)
        {
            return "unknown";
        }
    }

    // Every result the App writes itself goes as SaidFolders.AsWritten writes it, accents and «» as they are (auditoría
    // de la App, 2026-10-23: a held call's arguments, which the model reads back, and a waiting result rewritten here
    // reached it as ó escapes, where the provider's own text and the replayed note did not).
    // What BAXY itself says of a call it did not send or whose answer it could not read, with one header: how it ended
    // (status), its code and, only when they hold, that it may have happened and that a completion is unverified
    // (verification none, OperationVisibleFacts' table).
    // The call is the model's own (the result answers its tool_call_id); about names another one, the call a
    // confirm_pending answered.
    internal static string Observation(
        string status,
        string error,
        JsonObject? extra = null,
        string? about = null,
        bool effectUncertain = false)
    {
        var facts = new JsonObject { ["status"] = status };
        if (status == OperationStatuses.Completed)
        {
            facts[OperationVisibleFacts.VerificationKey] = OperationVisibleFacts.VerificationNone;
        }

        facts["error"] = error;
        if (effectUncertain)
        {
            facts["effectUncertain"] = true;
        }

        if (about is not null)
        {
            facts["operation"] = about;
        }

        foreach ((string key, JsonNode? value) in extra ?? [])
        {
            facts[key] = value?.DeepClone();
        }

        return facts.ToJsonString(SaidFolders.AsWritten);
    }
}
