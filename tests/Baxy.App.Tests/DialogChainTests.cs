using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Baxy.Contracts;
using Baxy.Core.Operations;
using Baxy.Kernel.Journal;
using Baxy.Kernel.Mission;
using Baxy.Kernel.Operations;
using Baxy.Kernel.Policy;
using Baxy.Providers.Windows.External;
using Baxy.Providers.Windows.Windows;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// GUA9 (RVT5 B1, B2, B3): the «¿Guardar?» dialog a close stops at, along the product's whole path, with nothing in
/// between made up by the test: a provider double (windows whose close is answered by the application's own dialog, and
/// a click that answers it) under the Core's own handlers (AppCloseHandler, ExternalCapabilityHandler), the kernel's own
/// MissionEngine (risk, preflight, confirmation token, the facts it lets the model read), the protocol line both ways,
/// and the App's NativeTurnLoop (WaitingDialog, the confirmation's answer), up to what the App sends the mind at each
/// turn. A field one layer drops never reaches the end, and the test sees it. What the App sent is kept in
/// tests/data/dialog_chain.v1.json, which the mind's tests (tests/test_mind_gua9_cadena.py) and the bench's world
/// (scripts/renew/decisiones/mundos.py, tests/test_decisiones_banco.py) read as it is.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class DialogChainTests
{
    private const long DialogHandle = 263380;
    private const int WordProcess = 5120;
    private static readonly string[] Buttons = ["Guardar", "No guardar", "Cancelar"];
    private static readonly JsonObject Told = new()
    {
        ["window"] = "Carta - Word", ["appId"] = "Word", ["title"] = "Microsoft Word",
        ["buttons"] = new JsonArray("Guardar", "No guardar", "Cancelar"),
    };

    // Normal (the factory mode): Word holds a document, so its close waits for the person's «sí» (work_loss); after it
    // the close stops at Word's dialog, and a click on the dialog BAXY's close provoked waits for their «sí» too.
    [Test]
    public async Task NormalTheConfirmedCloseAndTheConfirmedClickReachTheMindAsTheDirectOnesDo()
    {
        List<JsonObject> sent = await RunAsync(ConfirmationMode.Normal, documentless: false,
        [
            ("cierra Word", Action("app.close", new JsonObject { ["appId"] = "Word" }), "¿Cierro Word?"),
            ("sí", Yes(), "Word pregunta si guardar."),
            ("no lo guardes", Action("input.visible.click", new JsonObject { ["label"] = "No guardar", ["consequence"] = null }),
                "¿Pulso «No guardar»?"),
            // GUA10C (RVT18 B1): by voice, what cannot be undone is confirmed by saying its label.
            ("No guardar", Yes(), "Listo."),
            ("gracias", null, "De nada."),
        ]);

        JsonObject[] decides = Of(sent, "turn.decide");
        JsonObject[] continues = Of(sent, "turn.continue");
        JsonNode? closed = JsonNode.Parse((string)continues[1]["observation"]!);
        Assert.Multiple(() =>
        {
            Assert.That((string?)decides[1]["pendingConfirmation"]?["operation"], Is.EqualTo("app.close"));
            Assert.That((bool?)closed?["observed"]?["stillOpen"], Is.True, "the confirmed close's receipt");
            Assert.That(closed?["observed"]?["dialog"]?["buttons"]?.ToJsonString(), Is.EqualTo(Told["buttons"]!.ToJsonString()));
            // B2 (and B1): the close that ran after the «sí» leaves its dialog waiting for the next turn.
            Assert.That(decides[2]["dialog"]?.ToJsonString(), Is.EqualTo(Told.ToJsonString()), "B1/B2: the next turn");
            Assert.That((string?)decides[3]["pendingConfirmation"]?["operation"], Is.EqualTo("input.visible.click"));
            // GUA10 (RVT10 B1): «No guardar» cannot be undone (RiskPolicy.CannotBeUndone of this very click): by voice the
            // mind takes only their saying «No guardar» as their yes to it (GUA10C); the close's own yes is not such a press.
            Assert.That((bool?)decides[3]["pendingConfirmation"]?["cannotBeUndone"], Is.True, "GUA10");
            Assert.That(decides[1]["pendingConfirmation"]?["cannotBeUndone"], Is.Null, "GUA10: the close");
            // GUAR6: the held press says so with its result, as facts only: which button, that it was not pressed, that
            // the dialog waits; never what to ask or what the person must say.
            JsonNode? held = JsonNode.Parse((string)continues[2]["observation"]!);
            Assert.That((bool?)held?["cannotBeUndone"], Is.True, "GUA10");
            Assert.That((string?)held?["next"], Does.Contain("«No guardar» was not pressed: the application's own dialog is still open, waiting"), "GUAR6");
            Assert.That((string?)held?["next"], Does.Not.Contain("say").IgnoreCase.And.Not.Contain("confirms"), "GUAR6: no instruction");
            Assert.That((bool?)JsonNode.Parse((string)continues[3]["observation"]!)?["observed"]?["dialogClosed"], Is.True);
            // Answered, it waits no more.
            Assert.That(decides[4]["dialog"], Is.Null);
        });
        Golden("normal", sent);
    }

    // B1: a close that runs with no «sí» (Normal, a window the provider places as holding no document that still asks):
    // the dialog the receipt brings reaches the next turn, though the kernel keeps processId and handle from the model.
    [Test]
    public async Task NormalADirectCloseLeavesItsDialogForTheNextTurn()
    {
        List<JsonObject> sent = await RunAsync(ConfirmationMode.Normal, documentless: true,
        [
            ("cierra Word", Action("app.close", new JsonObject { ["appId"] = "Word" }), "Word pregunta si guardar."),
            ("no, cancela", Action("input.visible.click", new JsonObject { ["label"] = "Cancelar", ["consequence"] = null }), "¿Pulso «Cancelar»?"),
            ("sí", Yes(), "Listo, Word sigue abierto."),
            ("gracias", null, "De nada."),
        ]);

        JsonObject[] decides = Of(sent, "turn.decide");
        JsonNode? closed = JsonNode.Parse((string)Of(sent, "turn.continue")[0]["observation"]!);
        Assert.Multiple(() =>
        {
            Assert.That(closed?.ToJsonString(), Does.Not.Contain("\"handle\"").And.Not.Contain("\"processId\""),
                "the kernel keeps them from the model");
            Assert.That(decides[1]["dialog"]?.ToJsonString(), Is.EqualTo(Told.ToJsonString()), "B1: the next turn");
            // GUA10: «Cancelar» waits for the yes too (the dialog BAXY's close provoked), but loses nothing.
            Assert.That(decides[2]["pendingConfirmation"]?["cannotBeUndone"], Is.Null, "GUA10: Cancelar");
            // GUAR6: its held result says only facts: not pressed, the dialog still open and waiting.
            Assert.That((string?)JsonNode.Parse((string)Of(sent, "turn.continue")[1]["observation"]!)?["next"],
                Does.Contain("«Cancelar» was not pressed: the application's own dialog is still open, waiting"), "GUAR6");
            Assert.That(decides[3]["dialog"], Is.Null);
        });
        Golden("normal_direct", sent);
    }

    // GUA10C, measured (HF, 4B): after a bare «sí» set aside (unclear), the model asked for the label in the imperative
    // («Dime «No guardar» para cerrar sin guardar.»), with no «?», and REM4 dropped the press: the «No guardar» said next had
    // nothing to confirm (discards wanted 3 of 12). For a press that cannot be undone, a line that names its label as
    // written is its question too; only their saying that label confirms it (Mind._label_said), so keeping it opens nothing.
    [TestCase("Dime «No guardar» para cerrar sin guardar.", true)]
    [TestCase("¿Quieres cerrar sin guardar?", true)]
    [TestCase("Vale, lo dejamos.", false)]
    public async Task AfterAnUnclearAnswerALineNamingTheLabelOfWhatCannotBeUndoneKeepsItWaiting(string line, bool kept)
    {
        List<JsonObject> sent = await RunAsync(ConfirmationMode.Normal, documentless: false,
        [
            ("cierra Word", Action("app.close", new JsonObject { ["appId"] = "Word" }), "¿Cierro Word?"),
            ("sí", Yes(), "Word pregunta si guardar."),
            ("no lo guardes", Action("input.visible.click", new JsonObject { ["label"] = "No guardar", ["consequence"] = null }),
                "¿Dices «No guardar» para cerrar sin guardar?"),
            ("sí", Action(MindStep.ConfirmationAnswer, new JsonObject { ["answer"] = "unclear" }), line),
            ("gracias", null, "De nada."),
        ]);

        JsonObject[] decides = Of(sent, "turn.decide");
        Assert.That(decides[4]["pendingConfirmation"] is not null, Is.EqualTo(kept), line);
    }

    // B3: without confirmations (Bypass, the person's own setting) nothing would hold a button the model chose, so the
    // close's receipt is the base's: it stopped at the application's own question (closePrompted), with no buttons nor
    // dialog the model could press unasked; nothing waits across turns. The person's words still reach a button (the
    // click runs, as in the base).
    [Test]
    public async Task BypassTheCloseTellsNoButtonsAndKeepsNoDialog()
    {
        List<JsonObject> sent = await RunAsync(ConfirmationMode.Bypass, documentless: false,
        [
            ("cierra Word", Action("app.close", new JsonObject { ["appId"] = "Word" }), "Word pregunta si guardar."),
            ("no lo guardes", Action("input.visible.click", new JsonObject { ["label"] = "No guardar", ["consequence"] = null }), "Listo."),
            ("gracias", null, "De nada."),
        ]);

        JsonObject[] decides = Of(sent, "turn.decide");
        JsonNode? closed = JsonNode.Parse((string)Of(sent, "turn.continue")[0]["observation"]!);
        Assert.Multiple(() =>
        {
            Assert.That((bool?)closed?["observed"]?["closePrompted"], Is.True);
            Assert.That(closed?["observed"]?["dialog"], Is.Null, "B3: no dialog to press unasked");
            Assert.That(closed?.ToJsonString(), Does.Not.Contain("No guardar"), "B3: no button named");
            Assert.That(decides.Select(static decide => decide["dialog"]), Has.All.Null);
        });
        Golden("bypass", sent);
    }

    private static JsonObject[] Of(List<JsonObject> sent, string type) =>
        sent.Where(request => (string?)request["type"] == type).ToArray();

    private static JsonObject Action(string operation, JsonObject arguments) =>
        new() { ["type"] = "turn.result", ["kind"] = "action", ["operation"] = operation, ["arguments"] = arguments };

    private static JsonObject Yes()
    {
        JsonObject yes = Action(MindStep.ConfirmationAnswer, new JsonObject { ["answer"] = "yes" });
        yes["theirYes"] = true;
        return yes;
    }

    /// <summary>
    /// Each turn: the person's words, what the mind decides first (null: it answers in words) and what it says after the
    /// call's result. Returns what the App sent the mind (turn.decide and turn.continue), in order, as the mind read it.
    /// </summary>
    private static async Task<List<JsonObject>> RunAsync(
        ConfirmationMode mode, bool documentless, (string Words, JsonObject? Decides, string Says)[] turns)
    {
        using var fake = new FakeMind();
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var word = new WordDouble(documentless);
        string journalDirectory = Path.Combine(fake.Folder, "journal");
        Directory.CreateDirectory(journalDirectory);
        await using FileInvocationJournal journal = await FileInvocationJournal.OpenAsync(
            Path.Combine(journalDirectory, "invocations.jsonl"), new JournalHmacAuthenticator(new byte[32]));
        // The Core's handlers as its Program makes them, over the same data root the App writes the mode to.
        string dataRoot = MemoryOperationProtector.ResolveDataRoot();
        using var engine = new MissionEngine(
            new OperationRegistry([.. WindowControlHandlers.Create(word, dataRoot), .. ExternalCapabilityHandlers.Create(word, dataRoot)]),
            journal,
            new MissionEngineOptions { ConfirmationMode = () => ConfirmationModeStore.Read(dataRoot) });
        // The Core's loop: the request as the App wrote it, the engine's response as the Core writes it on its line.
        CoreProcessClient core = ReadyCore();
        core.AnswersForTests = (prepared, token) =>
        {
            OperationRequest request = ProtocolJson.DeserializeRequest(
                ProtocolJson.SerializeToUtf8Bytes(prepared.CreateRequest(token)));
            OperationResponse response = engine.ExecuteAsync(request, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            return ProtocolJson.DeserializeResponse(Baxy.Core.CoreRequest.ToLine(request, response, 1_048_576, TextWriter.Null));
        };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            DialogWaiting = word.WaitingDialogButtons,
        });
        ConfirmationModeStore.Write(dataRoot, mode);
        foreach ((string words, JsonObject? decides, string says) in turns)
        {
            JsonObject answer = new() { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = says };
            fake.Script(new JsonObject
            {
                ["reply"] = new JsonObject
                {
                    ["turn.decide"] = decides?.DeepClone() ?? answer.DeepClone(),
                    ["turn.continue"] = answer,
                },
            });
            await loop.RunAsync(words, Stopwatch.GetTimestamp(), CancellationToken.None);
        }

        return InOrder(fake);
    }

    // The requests as the fake read them, in its order, each with only what this chain is about.
    private static List<JsonObject> InOrder(FakeMind fake)
    {
        var kept = new List<JsonObject>();
        foreach (string line in File.ReadAllLines(Path.Combine(fake.Folder, "requests.jsonl")))
        {
            if (JsonNode.Parse(line) is not JsonObject request
                || (string?)request["type"] is not ("turn.decide" or "turn.continue"))
                continue;
            var shown = new JsonObject { ["type"] = request["type"]!.DeepClone() };
            foreach (string key in (string[])["text", "pendingConfirmation", "dialog", "observation", "final"])
            {
                if (request[key] is { } value)
                    shown[key] = key == "pendingConfirmation" ? Pending(value) : value.DeepClone();
            }

            kept.Add(shown);
        }

        return kept;
    }

    // The waiting call as the App told it, without its clock.
    private static JsonObject Pending(JsonNode pending)
    {
        var shown = new JsonObject();
        foreach ((string key, JsonNode? value) in pending.AsObject())
        {
            if (key is not ("expiresAtUtc" or "askedAtUtc" or "waitedSeconds"))
                shown[key] = value?.DeepClone();
        }

        return shown;
    }

    /// <summary>
    /// What the App sent, against tests/data/dialog_chain.v1.json. BAXY_GOLDEN_WRITE=1 writes it (once the chain is what
    /// the product should send); otherwise any byte that differs fails, so the mind's tests and the bench read this.
    /// </summary>
    private static void Golden(string scenario, List<JsonObject> sent)
    {
        string path = Path.Combine(RepositoryRoot(), "tests", "data", "dialog_chain.v1.json");
        JsonObject golden = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path))!.AsObject() : [];
        var now = new JsonArray([.. sent.Select(static request => (JsonNode?)request.DeepClone())]);
        if (Environment.GetEnvironmentVariable("BAXY_GOLDEN_WRITE") == "1")
        {
            golden[scenario] = now;
            File.WriteAllText(path, golden.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }) + "\n");
            return;
        }

        Assert.That(now.ToJsonString(), Is.EqualTo(golden[scenario]?.ToJsonString()), "tests/data/dialog_chain.v1.json");
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Baxy.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Baxy.slnx was not found.");
    }

    private static CoreProcessClient ReadyCore()
    {
        var core = new CoreProcessClient();
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(CoreProcessClient).GetField("_ready", Private)!.SetValue(core, true);
        typeof(CoreProcessClient).GetField("_process", Private)!.SetValue(core, Process.GetCurrentProcess());
        return core;
    }

    /// <summary>
    /// The provider double: Word with one window («Carta - Word»), whose close is answered by Word's own dialog (as
    /// WindowsWindowControlProvider reads it: the window that asked, the dialog's window, title and buttons), and a click
    /// on that dialog's buttons, which the provider holds for the person's «sí» as it holds one on the dialog BAXY's close
    /// provoked (AskedOnCloseDialogs), and whose receipt says what became of the dialog (VisibleControlSurface).
    /// </summary>
    private sealed class WordDouble(bool documentless) : IWindowControlProvider, IExternalCapabilityProvider
    {
        private static readonly WindowCandidate Window =
            new("win_b", WordProcess, "WINWORD", "normal", false, 0, 0, 800, 600, "Carta - Word", false);

        private bool _asking;

        public bool HoldsNoDocument(string windowId) => documentless;

        public ValueTask<WindowResolveResult> ResolveApplicationAsync(
            string applicationName, int limit, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new WindowResolveResult(true, true, [Window], null));

        public ValueTask<WindowCloseResult> CloseAsync(string windowId, CancellationToken cancellationToken)
        {
            _asking = true;
            return ValueTask.FromResult(new WindowCloseResult(true, true, WordProcess, null, ClosePrompted: true,
                Title: Window.Title, DialogButtons: Buttons, DialogTitle: "Microsoft Word", Dialog: (nint)DialogHandle));
        }

        /// <summary>WindowsWindowControlProvider.WaitingDialogButtons: that dialog of that process, read now.</summary>
        internal string[]? WaitingDialogButtons(int processId, long handle) =>
            _asking && processId == WordProcess && handle == DialogHandle ? Buttons : null;

        public bool PreflightMayRaise(string operation, JsonElement arguments) => _asking;

        public ValueTask<ExternalCapabilityReceipt?> PreflightAsync(
            string operation, JsonElement arguments, CancellationToken cancellationToken) =>
            ValueTask.FromResult<ExternalCapabilityReceipt?>(_asking
                ? new ExternalCapabilityReceipt(operation, false, false, null, null) { NeedsConfirmation = true }
                : null);

        public ValueTask<ExternalCapabilityReceipt> InvokeAsync(
            string operation, JsonElement arguments, CancellationToken cancellationToken)
        {
            string label = arguments.GetProperty("label").GetString()!;
            _asking = false;
            ExternalCapabilityReceipt pressed = ExternalJson.Success(operation, JsonDocument.Parse(
                new JsonObject { ["version"] = 1, ["label"] = label, ["surfaceChanged"] = true }.ToJsonString())
                .RootElement.Clone(), true);
            return ValueTask.FromResult(VisibleControlSurface.WithDialogFate(pressed,
                new VisibleControlSurface.OwnedDialog((nint)DialogHandle, 1, "Carta - Word"), ownerOpen: label == "Cancelar"));
        }

        public ValueTask<WindowResolveResult> ResolveForegroundAsync(CancellationToken cancellationToken) =>
            throw new AssertionException("not used");

        public ValueTask<WindowResolveResult> ResolveAsync(
            string processName, int limit, CancellationToken cancellationToken, bool byTitle = false, int offset = 0) =>
            throw new AssertionException("not used");

        public ValueTask<WindowActionResult> ExecuteAsync(
            string windowId, WindowControlAction action, CancellationToken cancellationToken) =>
            throw new AssertionException("not used");

        public ValueTask<WindowActionResult> SetBoundsAsync(
            string windowId, int? x, int? y, int? width, int? height, CancellationToken cancellationToken) =>
            throw new AssertionException("not used");
    }
}
