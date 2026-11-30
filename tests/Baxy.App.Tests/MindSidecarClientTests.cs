using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Baxy.Kernel.Operations;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>The App's client of the mind (src/Baxy.App/MindSidecarClient.cs) against the fake mind.</summary>
[TestFixture]
public sealed class MindSidecarClientTests
{
    [Test]
    public async Task ReleasingTheMicrophoneAndReadingTheVoiceDoNotWaitForATurn()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject { ["hold"] = new JsonObject { ["turn.decide"] = "go" } });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        Task<MindStep?> turn = mind.DecideAsync("hola", null, CancellationToken.None);
        Assert.That(await fake.WaitSeenAsync("turn.decide"), Is.True);

        // The mind answers both on its reader, as it reads them; behind the turn they waited for the model.
        using var meanwhile = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        bool released = await Within(() => mind.VoiceReleaseAsync(TimeSpan.FromSeconds(3), meanwhile.Token));
        bool status = await Within(async () =>
            await mind.VoiceStatusAsync(TimeSpan.FromSeconds(3), meanwhile.Token) is not null);

        fake.Open("go");
        Assert.That(await turn, Is.Not.Null);
        Assert.That(released, Is.True, "voice.release waited behind the turn");
        Assert.That(status, Is.True, "voice.status waited behind the turn");
    }

    // MEN1-M5 (AMD2 §7, RX 7600 on Vulkan: 6 s for a name): the mind leaves the name of the conversation that closed as
    // soon as another request waits (Mind.title_of, gives_way), but a typed turn never reached it: session.title held
    // the App's request lock until it answered, so the turn was not written and the name ran to its end.
    [Test]
    public async Task ATurnIsWrittenToTheMindWhileItNamesAConversation()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject { ["hold"] = new JsonObject { ["session.title"] = "named" } });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        Task<string?> name = mind.SessionTitleAsync([], CancellationToken.None);
        Assert.That(await fake.WaitSeenAsync("session.title"), Is.True);

        Task<MindStep?> turn = mind.DecideAsync("hola", null, CancellationToken.None);
        bool written = await fake.WaitSeenAsync("turn.decide", seconds: 3);

        fake.Open("named");
        string? named = await name;
        MindStep? step = await turn;
        Assert.Multiple(() =>
        {
            Assert.That(named, Is.Null);
            Assert.That(step, Is.Not.Null);
            Assert.That(written, Is.True, "the turn waited in the App behind the conversation's name");
            Assert.That(fake.Seen, Is.EqualTo(new[] { "catalog.configure", "session.title", "turn.decide" }));
        });
    }

    // Outside the lock, a name asked while the mind works on something else counts its seconds from when it was sent,
    // behind that work: one that comes late is a conversation that keeps its first words, not a dead mind (the mind
    // was relaunched under the turn it was busy with).
    [Test]
    public async Task ANameThatComesLateBehindATurnIsNotADeadMind()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject { ["hold"] = new JsonObject { ["turn.decide"] = "go" } });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        Task<MindStep?> turn = mind.DecideAsync("hola", null, CancellationToken.None);
        Assert.That(await fake.WaitSeenAsync("turn.decide"), Is.True);
        string? seconds = Environment.GetEnvironmentVariable(MindSidecarClient.TurnSecondsVariable);
        string? name;
        try
        {
            Environment.SetEnvironmentVariable(MindSidecarClient.TurnSecondsVariable, "1");
            using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            name = await mind.SessionTitleAsync([], patience.Token);
        }
        finally
        {
            Environment.SetEnvironmentVariable(MindSidecarClient.TurnSecondsVariable, seconds);
        }

        bool ready = mind.IsReady;
        fake.Open("go");
        MindStep? step = await turn;
        Assert.Multiple(() =>
        {
            Assert.That(name, Is.Null);
            Assert.That(ready, Is.True, "a late name was taken for a dead mind");
            Assert.That(step, Is.Not.Null, "the turn the mind was busy with was lost");
            Assert.That(MindSidecarClient.InvalidatesMind("request_timeout", "session.title"), Is.False);
            Assert.That(MindSidecarClient.InvalidatesMind("request_io", "session.title"), Is.True);
        });
    }

    // PEQ1 (grupo 24: a real session's mind was relaunched, 15 s with none, because the conversation's export after a
    // turn came late behind the mind's own voice work): an export is a read of what the mind holds; one that comes late
    // is a conversation kept as it last was, not a dead mind, and the turn after it still goes.
    [Test]
    public async Task AnExportThatComesLateIsNotADeadMind()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject { ["hold"] = new JsonObject { ["session.export"] = "go" } });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        string? seconds = Environment.GetEnvironmentVariable(MindSidecarClient.TurnSecondsVariable);
        JsonArray? exported;
        try
        {
            Environment.SetEnvironmentVariable(MindSidecarClient.TurnSecondsVariable, "1");
            exported = await mind.SessionExportAsync(CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable(MindSidecarClient.TurnSecondsVariable, seconds);
        }

        bool ready = mind.IsReady;
        fake.Open("go");
        MindStep? step = await mind.DecideAsync("hola", null, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(exported, Is.Null);
            Assert.That(ready, Is.True, "a late export was taken for a dead mind");
            Assert.That(step, Is.Not.Null, "the turn after the late export was lost");
            Assert.That(MindSidecarClient.InvalidatesMind("request_io", "session.export"), Is.True);
        });
    }

    [Test]
    public void ATurnsRequestSaysHowLongTheWordsWereInTheApp()
    {
        JsonObject request = MindSidecarClient.DecideRequest("hola", null, TimeSpan.FromMilliseconds(8123.9));

        Assert.That(request["waitedMs"]!.GetValue<long>(), Is.EqualTo(8123));
        Assert.That(request.ContainsKey("pendingConfirmation"), Is.False);
    }

    // uso-82 (AMD e2e 2026-11-04): the App asks the mind to speak, and waits for each answer to sound
    // (MainWindowViewModel.CanSpeak, ProductConductorHost), only while the mind offers voice.speak. A mind with no voice
    // does not offer it; one whose voice failed after the hello says so in its voice.speak.result, and from then on the
    // App neither asks it nor waits for it (each turn on the AMD PC ended 10 s after its answer).
    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task TheVoiceIsAvailableOnlyWhileTheMindOffersIt(bool withoutVoice, bool available)
    {
        using var fake = new FakeMind();
        if (withoutVoice)
        {
            fake.Script(new JsonObject { ["unoffered"] = new JsonArray("voice.speak") });
        }

        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        Assert.That(mind.IsVoiceAvailable, Is.EqualTo(available));
    }

    [Test]
    public async Task AVoiceThatFailedAfterTheHelloIsNoLongerAvailable()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["voice.speak"] = new JsonObject
                {
                    ["type"] = "voice.speak.result", ["accepted"] = false, ["speaks"] = false,
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        bool before = mind.IsVoiceAvailable;

        bool accepted = await mind.VoiceSpeakAsync("Son las tres.", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.True);
            Assert.That(accepted, Is.False);
            Assert.That(mind.IsVoiceAvailable, Is.False);
            Assert.That(mind.IsReady, Is.True);
        });
    }

    // Ajuste c3 (humos del 31-10): the mind configured without the installed applications (the core's hello had none)
    // gets them when the core says them, once; the same list again sends nothing.
    [Test]
    public async Task AMindConfiguredWithoutTheInstalledListGetsItWhenItArrivesOnce()
    {
        using var fake = new FakeMind();
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var arrived = new Baxy.Contracts.ApplicationCatalogSnapshot(
            Baxy.Contracts.ApplicationCatalogContract.CurrentVersion, true, true, ["Bloc de notas", "Configuración"]);

        bool first = await mind.UpdateApplicationCatalogAsync(arrived, TimeSpan.FromSeconds(10), CancellationToken.None);
        bool again = await mind.UpdateApplicationCatalogAsync(arrived, TimeSpan.FromSeconds(10), CancellationToken.None);

        IReadOnlyList<JsonObject> configured = fake.Requests("catalog.configure");
        Assert.Multiple(() =>
        {
            Assert.That(first, Is.True);
            Assert.That(again, Is.True);
            Assert.That(configured, Has.Count.EqualTo(2));
            Assert.That(configured[^1]["applicationCatalog"]?["names"]?.AsArray().Select(static n => (string?)n),
                Is.EqualTo(new[] { "Bloc de notas", "Configuración" }));
        });
    }

    [Test]
    public void ALateNoticeIsNotADeadMind()
    {
        // Feria 2026-10-27: the turn's notice waits behind its own decision, which may write a long document.
        Assert.Multiple(() =>
        {
            Assert.That(MindSidecarClient.InvalidatesMind("request_timeout", "turn.notice"), Is.False);
            Assert.That(MindSidecarClient.InvalidatesMind("request_timeout", "turn.continue"), Is.True);
            Assert.That(MindSidecarClient.InvalidatesMind("request_io", "turn.notice"), Is.True);
        });
    }

    [Test]
    public void TheCatalogTheMindReadsCarriesEachToolsEffects()
    {
        // Al máximo 5.1: «corrige» reads them; a tool without one carries no field, as the saved catalogs.
        JsonObject request = MindSidecarClient.CreateCatalogConfigureRequest(
            [.. ProductCatalog.ToolDescriptors.Select(static descriptor =>
                ProductCatalog.CreateToolDescriptor(new OperationDefinition(descriptor)))],
            applicationCatalog: null);
        JsonObject Tool(string name) => request["capabilities"]!.AsArray().OfType<JsonObject>()
            .Single(tool => (string?)tool["name"] == name);

        Assert.Multiple(() =>
        {
            Assert.That(Tool("input.key.press")["effects"]!.ToJsonString(), Is.EqualTo("[\"window_input\"]"));
            Assert.That(Tool("web.search")["effects"]!.ToJsonString(), Is.EqualTo("[\"network\"]"));
            Assert.That(Tool("note.create").ContainsKey("effects"), Is.False);
        });
    }

    [Test]
    public void TheCatalogTheMindReadsCarriesTheModesInWhichTheKernelConfirmsEachTool()
    {
        // P2.41: the mind's doubt asks in words only about a call the kernel would run unasked (mind.py, _unasked), by
        // RiskPolicy.Evaluate itself: a song or a page go direct in both modes, and an email or a message to a person
        // ask in normal mode only (decisión del dueño 2026-11-02: Bypass asks nothing).
        JsonObject request = MindSidecarClient.CreateCatalogConfigureRequest(
            [.. ProductCatalog.ToolDescriptors.Select(static descriptor =>
                ProductCatalog.CreateToolDescriptor(new OperationDefinition(descriptor)))],
            applicationCatalog: null);
        string Confirms(string name) => request["capabilities"]!.AsArray().OfType<JsonObject>()
            .Single(tool => (string?)tool["name"] == name)["confirms"]!.ToJsonString();

        Assert.Multiple(() =>
        {
            Assert.That(Confirms("media.play.query"), Is.EqualTo("[]"));
            Assert.That(Confirms("browser.navigate"), Is.EqualTo("[]"));
            Assert.That(Confirms("email.send"), Is.EqualTo("[\"normal\"]"));
            Assert.That(Confirms("message.send"), Is.EqualTo("[\"normal\"]"));
            Assert.That(Confirms("system.power"), Is.EqualTo("[]"));
            Assert.That(Confirms("system.process.terminate.named"), Is.EqualTo("[\"normal\"]"));
        });
    }

    [Test]
    public void TheCatalogTheMindReadsCarriesTheInstalledVersionOnlyWhenTheAppHasOne()
    {
        // VER2 (10-11, 1.3.3 just installed: asked which version it is, it said it had no information on it):
        // the App's stamp reaches the mind; a development copy has none and sends no field. VER3: the mind no longer says
        // it in its prefix (test_mind_version.py); the model reads it from assistant.status (OwnReadingsTests).
        JsonObject stamped = MindSidecarClient.CreateCatalogConfigureRequest([], applicationCatalog: null, version: "1.3.3");
        JsonObject development = MindSidecarClient.CreateCatalogConfigureRequest([], applicationCatalog: null, version: null);

        Assert.Multiple(() =>
        {
            Assert.That((string?)stamped["baxyVersion"], Is.EqualTo("1.3.3"));
            Assert.That(development.ContainsKey("baxyVersion"), Is.False);
            Assert.That(UpdatePanel.Version("1.3.3+c2a4c76ac"), Is.EqualTo("1.3.3"));
        });
    }

    [Test]
    public void TheCatalogTheMindReadsCarriesTheLanguageChosen()
    {
        // ING5 (owner's decision of 2026-11-13: the language is a setting, and choosing it puts all the model reads in
        // it): «lang» is the language chosen (these tests run in Spanish, UiLanguageSetUp), or the one the mind was
        // first configured with (UiLanguageTests): a datum of the configuration, never read from the person's words.
        JsonObject chosen = MindSidecarClient.CreateCatalogConfigureRequest([], applicationCatalog: null);
        JsonObject started = MindSidecarClient.CreateCatalogConfigureRequest([], applicationCatalog: null, language: "en");

        Assert.Multiple(() =>
        {
            Assert.That(UiLanguage.Current, Is.EqualTo("es"));
            Assert.That((string?)chosen["lang"], Is.EqualTo("es"));
            Assert.That((string?)started["lang"], Is.EqualTo("en"));
        });
    }

    [Test]
    public void CatalogConfigureSaysWhetherTheSameCallAgainAddsAnEffect()
    {
        // REPE1 (VIVO9 R6, fifteen reminders in one turn): the mind holds the same call again only for an operation the
        // catalog says does the same thing once more (false); a step that adds says so, by its arguments where they decide,
        // and a read or one with no effect to observe says nothing. The rest of each capability is as before.
        Baxy.Contracts.OperationDescriptor[] capabilities = [.. ProductCatalog.ToolDescriptors.Select(static descriptor =>
            ProductCatalog.CreateToolDescriptor(new OperationDefinition(descriptor)))];
        JsonObject request = MindSidecarClient.CreateCatalogConfigureRequest(capabilities, null);
        JsonObject Tool(string name) => request["capabilities"]!.AsArray().OfType<JsonObject>()
            .Single(entry => (string?)entry["name"] == name);

        Assert.Multiple(() =>
        {
            Assert.That(Tool("schedule.alarms")["addsOnRepeat"]!.ToJsonString(), Is.EqualTo("false"));
            Assert.That(Tool("input.scroll")["addsOnRepeat"]!.ToJsonString(), Is.EqualTo("true"));
            Assert.That(Tool("app.open")["addsOnRepeat"]!.ToJsonString(),
                Is.EqualTo("[{\"argument\":\"newDocument\",\"isTrue\":true}]"));
            Assert.That(Tool("media.control")["addsOnRepeat"]!.ToJsonString(), Is.EqualTo(
                "[{\"argument\":\"action\",\"is\":\"next\"},{\"argument\":\"action\",\"is\":\"previous\"}]"));
            Assert.That(Tool("input.key.press")["addsOnRepeat"]!.ToJsonString(),
                Is.EqualTo("[{\"argument\":\"consequence\",\"unnamed\":true}]"));
            Assert.That(Tool("window.active").ContainsKey("addsOnRepeat"), Is.False);
            Assert.That(Tool("ocr.read").ContainsKey("addsOnRepeat"), Is.False);
            Assert.That(Tool("shell.command.run").ContainsKey("addsOnRepeat"), Is.False);
            Assert.That(Tool("schedule.alarms").Select(static pair => pair.Key), Is.EqualTo(new[]
            {
                "name", "description", "argumentsSchema", "risk", "group", "confirms", "addsOnRepeat",
            }));
        });
    }

    [Test]
    public void ReadingAndForgettingHaveAStubOnlyWhileTheMemoryIsOn()
    {
        // MEM8 (MEM7 trazas: «¿Qué recuerdas de mí?» wanted memory_recall, not shown, and an empty memory_save was held):
        // in Esencial with the switch on, reading and forgetting go with their title (a stub); off, or not said, the
        // request is the one sent before, byte for byte.
        Baxy.Contracts.OperationDescriptor[] capabilities = [.. ProductCatalog.ToolDescriptors.Select(static descriptor =>
            ProductCatalog.CreateToolDescriptor(new OperationDefinition(descriptor)))];
        var withheld = new HashSet<string>(StringComparer.Ordinal)
        {
            "memory.recall", "memory.forget", "memory.disable", "memory.list", "memory.save", "memory.enable",
            "note.create",
        };
        JsonObject on = MindSidecarClient.CreateCatalogConfigureRequest(capabilities, null, withheld: withheld, memoryOff: false);
        JsonObject off = MindSidecarClient.CreateCatalogConfigureRequest(capabilities, null, withheld: withheld, memoryOff: true);
        JsonObject unsaid = MindSidecarClient.CreateCatalogConfigureRequest(capabilities, null, withheld: withheld);
        JsonObject Entry(JsonObject request, string name) => request["withheld"]!.AsArray().OfType<JsonObject>()
            .Single(entry => (string?)entry["name"] == name);
        string? Title(JsonObject request, string name) => (string?)Entry(request, name)["title"];
        var reading = new HashSet<string>(StringComparer.Ordinal) { "memory.recall", "note.create" };
        JsonObject alone = MindSidecarClient.CreateCatalogConfigureRequest(capabilities, null, withheld: reading, memoryOff: false);
        JsonObject aloneOff = MindSidecarClient.CreateCatalogConfigureRequest(capabilities, null, withheld: reading, memoryOff: true);

        Assert.Multiple(() =>
        {
            Assert.That(Title(on, "memory.recall"), Is.EqualTo("Recall something"));
            Assert.That(Title(on, "memory.forget"), Is.EqualTo("Forget"));
            Assert.That(Title(on, "memory.disable"), Is.EqualTo("Turn memory off"));
            Assert.That(Title(off, "memory.disable"), Is.Null);
            Assert.That(Entry(on, "memory.disable")["whole"], Is.Not.Null, "the way off goes with its arguments");
            Assert.That(Entry(off, "memory.disable").ContainsKey("whole"), Is.False);
            Assert.That(Entry(on, "memory.recall").ContainsKey("whole"), Is.False);
            // Personalizado with save and enable kept on: the stubs alone carry the switch (revisión ciega #3).
            Assert.That((bool?)alone["memoryOff"], Is.False);
            Assert.That(aloneOff.ContainsKey("memoryOff"), Is.False, "switched off, the request is the one before");
            Assert.That(Title(on, "memory.list"), Is.Null, "only reading and forgetting");
            Assert.That(Title(off, "memory.recall"), Is.Null);
            Assert.That(Title(off, "memory.forget"), Is.Null);
            Assert.That(off["withheld"]!.ToJsonString(), Is.EqualTo(unsaid["withheld"]!.ToJsonString()));
            Assert.That(Title(on, "note.create"), Is.EqualTo(Title(off, "note.create")));
        });
    }

    [Test]
    public void TheCountOfWhatTheMemoryKeptGoesOnlyBesideItsSwitchOn()
    {
        // MEM8 D4b (MEM7, Esencial with the switch on and 4 records: «No tengo nada guardado de ti» 19 of 80, unflagged):
        // the records the memory keeps go to the mind's check. MEM8C (REV20 M-1): with each turn, as the App knows them
        // then (sent once in catalog.configure, «Olvidar todo» in the panel left the note saying «tiene 4 datos» until the
        // App restarted); none known, none sent: the request is the one sent before.
        JsonObject counted = MindSidecarClient.DecideRequest("¿Qué recuerdas de mí?", null, TimeSpan.Zero, memoryRecords: 4);
        JsonObject none = MindSidecarClient.DecideRequest("¿Qué recuerdas de mí?", null, TimeSpan.Zero, memoryRecords: null);
        JsonObject before = MindSidecarClient.DecideRequest("¿Qué recuerdas de mí?", null, TimeSpan.Zero);

        Assert.Multiple(() =>
        {
            Assert.That((int?)counted["memoryRecords"], Is.EqualTo(4));
            Assert.That(none.ToJsonString(), Is.EqualTo(before.ToJsonString()));
        });
    }

    [Test]
    public void TheCatalogTheMindReadsCarriesEachToolsGroupOfWhatItCanDo()
    {
        // Feria 2026-10-27: asked what it can do, the model named things no tool does; it reads the groups of the panel
        // «Qué puedo hacer» (operation-labels.v1.json), the same words the person sees there.
        JsonObject request = MindSidecarClient.CreateCatalogConfigureRequest(
            [.. ProductCatalog.ToolDescriptors.Select(static descriptor =>
                ProductCatalog.CreateToolDescriptor(new OperationDefinition(descriptor)))],
            applicationCatalog: null);
        JsonObject Tool(string name) => request["capabilities"]!.AsArray().OfType<JsonObject>()
            .Single(tool => (string?)tool["name"] == name);

        Assert.Multiple(() =>
        {
            Assert.That((string?)Tool("web.search")["group"], Is.EqualTo("Web y navegador"));
            Assert.That((string?)Tool("backup.create")["group"], Is.EqualTo("Copias de seguridad"));
        });
    }

    [Test]
    public async Task AFieldOfAnotherTypeFromTheMindEndsNeitherItsReaderNorTheRequest()
    {
        // Revisión de calidad (2026-10-25): a line whose type, text or id was not a string ended the reader with the mind
        // still running (ReadyLost, the mind relaunched), and a reply with such a field threw out of the request instead
        // of being null or false.
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["emit"] = new JsonObject
            {
                ["session.new"] = new JsonArray(
                    new JsonObject { ["type"] = "voice.transcript", ["text"] = 7 },
                    new JsonObject { ["type"] = 5 },
                    new JsonObject { ["type"] = "x", ["id"] = 3 }),
            },
            ["reply"] = new JsonObject
            {
                ["voice.status"] = new JsonObject
                {
                    ["type"] = "voice.status.result",
                    ["status"] = new JsonObject { ["available"] = "yes", ["input"] = true },
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        Assert.That(await mind.NewSessionAsync(CancellationToken.None), Is.True);

        MindVoiceStatus? status = await mind.VoiceStatusAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(status, Is.Not.Null, "the reader ended on the lines after session.ready");
            Assert.That(status?.Available, Is.False);
            Assert.That(status?.InputAvailable, Is.True);
            Assert.That(mind.IsReady, Is.True);
        });
    }

    [Test]
    public void AStepWithAFieldOfAnotherTypeIsNoStep()
    {
        Assert.Multiple(() =>
        {
            Assert.That(MindSidecarClient.ParseStep(new JsonObject { ["type"] = "turn.result", ["kind"] = 3 }), Is.Null);
            Assert.That(MindSidecarClient.ParseStep(new JsonObject
            {
                ["type"] = "turn.result", ["kind"] = "action", ["operation"] = 5,
            }), Is.Null);
            Assert.That(MindSidecarClient.ParseStep(new JsonObject { ["type"] = true }), Is.Null);
            Assert.That(MindSidecarClient.ParseStep(new JsonObject
            {
                ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "hola",
            })?.Text, Is.EqualTo("hola"));
        });
    }

    // P0.12 (noche 2026-10-27): a turn request the mind answered with an error came back as null, the same as one it
    // never answered; its code reaches the turn's close now.
    [Test]
    public async Task ATurnRequestTheMindAnswersWithAnErrorComesBackWithItsCode()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject { ["fail"] = new JsonArray("turn.decide") });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();

        MindStep? step = await mind.DecideAsync("hola", null, CancellationToken.None);

        Assert.That((step?.Kind, step?.Text), Is.EqualTo(((string?)MindStep.Error, (string?)"request_failed")));
        Assert.That(mind.IsReady, Is.True, "an answered error is no dead mind");
    }

    [TestCase("Request Failed")]
    [TestCase("código")]
    [TestCase(null)]
    public void AnErrorCodeThatIsNoStableLabelIsNotCopied(string? code)
    {
        var reply = new JsonObject { ["type"] = "error" };
        if (code is not null)
        {
            reply["code"] = code;
        }

        Assert.That(MindSidecarClient.ParseStep(reply)?.Text, Is.EqualTo("invalid"));
        Assert.That(MindSidecarClient.ParseStep(new JsonObject { ["type"] = "error", ["code"] = new string('a', 65) })?.Text,
            Is.EqualTo("invalid"));
    }

    // P0.12: the mind's stderr (baxy_mind_renew_failure:<request>:<error>) was read and dropped; the App keeps it beside
    // the mind's trace, the previous run's once, and forgets both with the trace.
    [Test]
    public async Task TheMindsStderrIsKeptBesideItsTraceAndForgottenWithIt()
    {
        using var fake = new FakeMind();
        File.WriteAllText(fake.StandardErrorLog, "previous run\n");
        fake.Script(new JsonObject
        {
            ["stderr"] = new JsonObject { ["turn.decide"] = new JsonArray("baxy_mind_renew_failure:turn.decide:x") },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        Assert.That(File.ReadAllText(fake.StandardErrorLog + ".1"), Is.EqualTo("previous run\n"));

        _ = await mind.DecideAsync("hola", null, CancellationToken.None);
        Assert.That(await Eventually(() => Shared(fake.StandardErrorLog).Contains(
            "baxy_mind_renew_failure:turn.decide:x", StringComparison.Ordinal)), Is.True);

        Assert.That(await mind.TraceForgetAsync(CancellationToken.None), Is.True);
        Assert.That(Shared(fake.StandardErrorLog), Is.Empty);
        Assert.That(File.Exists(fake.StandardErrorLog + ".1"), Is.False);
    }

    // P2.34: a log this run could not open still held the previous runs' stderr; forgetting said it was gone.
    [Test]
    public async Task TheStderrLogThisRunCouldNotOpenIsForgottenToo()
    {
        using var fake = new FakeMind();
        File.WriteAllText(fake.StandardErrorLog, "previous run\n");
        File.WriteAllText(fake.StandardErrorLog + ".1", "the run before\n");
        MindSidecarClient mind;
        using (new FileStream(fake.StandardErrorLog, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            mind = await FakeMind.StartClientAsync();
        }

        await using (mind)
        {
            Assert.That(await mind.TraceForgetAsync(CancellationToken.None), Is.True);
            Assert.That((File.Exists(fake.StandardErrorLog), File.Exists(fake.StandardErrorLog + ".1")),
                Is.EqualTo((false, false)));
        }
    }

    [Test]
    public void TheStderrLogStopsAtItsCapWithoutCuttingACharacter()
    {
        string folder = Path.Combine(Path.GetTempPath(), "baxy-app-tests", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(folder, "stderr.log");
        try
        {
            using (BoundedStandardErrorLog log = BoundedStandardErrorLog.Open(path, capBytes: 8)!)
            {
                log.Write("abcdef"u8);
                log.Write("ñññ"u8); // 2 bytes each: one fits whole, the next would cross the cap
                log.Write("z"u8);
            }

            Assert.That(File.ReadAllText(path, new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true)),
                Is.EqualTo("abcdefñ"));

            // A character split across two writes, the cap inside it: its first byte, written before, goes too.
            using (BoundedStandardErrorLog log = BoundedStandardErrorLog.Open(path, capBytes: 3)!)
            {
                byte[] euro = "a€"u8.ToArray(); // 1 + 3 bytes
                log.Write(euro.AsSpan(0, 2));
                log.Write(euro.AsSpan(2));
            }

            Assert.That(File.ReadAllText(path), Is.EqualTo("a"));

            // Forgotten, the log starts again from its first byte.
            using (BoundedStandardErrorLog log = BoundedStandardErrorLog.Open(path, capBytes: 8)!)
            {
                log.Write("abc"u8);
                Assert.That(log.Forget(), Is.True);
                log.Write("q"u8);
            }

            Assert.That((File.ReadAllText(path), File.Exists(path + ".1")), Is.EqualTo(("q", false)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Test]
    [NonParallelizable]
    public void AStderrLogThatCannotOpenOrStopsWritingSaysSoOnce()
    {
        string folder = Path.Combine(Path.GetTempPath(), "baxy-app-tests", Guid.NewGuid().ToString("N"));
        string path = Path.Combine(folder, "stderr.log");
        var warnings = new WarningListener();
        System.Diagnostics.Trace.Listeners.Add(warnings);
        try
        {
            // A file where its folder should be: the log cannot open.
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "taken"), "");
            Assert.That(BoundedStandardErrorLog.Open(Path.Combine(folder, "taken", "stderr.log")), Is.Null);
            Assert.That(warnings.Lines, Has.Count.EqualTo(1).And.Some.StartsWith("mind_stderr_log_unavailable"));

            // Another handle locks the file: the write fails and the log ends, said once however many writes follow.
            warnings.Lines.Clear();
            using (BoundedStandardErrorLog log = BoundedStandardErrorLog.Open(path)!)
            using (var other = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            {
                other.Lock(0, 1024);
                log.Write("abc"u8);
                log.Write("def"u8);
                other.Unlock(0, 1024);
            }

            Assert.That(warnings.Lines, Has.Count.EqualTo(1).And.Some.StartsWith("mind_stderr_log_stopped"));
            Assert.That(new FileInfo(path).Length, Is.Zero);

            // Nothing on the disk to forget, not even its folder: none is kept.
            Assert.That(BoundedStandardErrorLog.ForgetFiles(Path.Combine(folder, "missing", "stderr.log")), Is.True);
        }
        finally
        {
            System.Diagnostics.Trace.Listeners.Remove(warnings);
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class WarningListener : System.Diagnostics.TraceListener
    {
        internal List<string> Lines { get; } = [];

        public override void Write(string? message)
        {
        }

        public override void WriteLine(string? message)
        {
        }

        public override void TraceEvent(System.Diagnostics.TraceEventCache? eventCache, string source,
            System.Diagnostics.TraceEventType eventType, int id, string? format, params object?[]? args)
        {
            if (eventType == System.Diagnostics.TraceEventType.Warning)
            {
                Lines.Add(args is null ? format ?? "" : string.Format(System.Globalization.CultureInfo.InvariantCulture, format ?? "", args));
            }
        }

        public override void TraceEvent(System.Diagnostics.TraceEventCache? eventCache, string source,
            System.Diagnostics.TraceEventType eventType, int id, string? message)
        {
            if (eventType == System.Diagnostics.TraceEventType.Warning)
            {
                Lines.Add(message ?? "");
            }
        }
    }

    // The App holds the log open while the mind runs.
    private static string Shared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static async Task<bool> Eventually(Func<bool> condition)
    {
        for (int attempt = 0; attempt < 250; attempt++)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(20);
        }

        return false;
    }

    // Uso 84 (AMD RX 7600, 2026-11-04): a cold start read its prompt prefix in 167.5 s, against the App's fixed budget.
    // Scaled down: a window of 1 s stands for the start's 600 s, and the mind reads its prefix for 3 s, telling each
    // advance. It is waited for, on the one process it started (no retry, nothing killed).
    [Test]
    public async Task AStartWhoseModelKeepsAdvancingIsWaitedForPastItsWindow()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["progress"] = new JsonObject
            {
                ["catalog.configure"] = new JsonObject { ["every"] = 0.25, ["count"] = 12 },
            },
        });
        await using var mind = new MindSidecarClient();
        var clock = System.Diagnostics.Stopwatch.StartNew();

        bool started = await mind.TryStartAsync(
            Task.FromResult(FakeMind.EmptyCatalog), TimeSpan.FromSeconds(1), CancellationToken.None);

        Assert.That(started, Is.True, "a model still advancing was taken for a failed start");
        Assert.That(clock.Elapsed, Is.GreaterThan(TimeSpan.FromSeconds(2.5)));
        Assert.That(mind.IsReady, Is.True);
        Assert.That(fake.Seen.Count(static seen => seen == "catalog.configure"), Is.EqualTo(1));
        Assert.That(fake.LiveProcesses, Has.Count.EqualTo(1));
    }

    // A model that stops advancing still fails at its window, as before. TIEMP1: the start is timed from the moment
    // the mind reads its catalog (the window's start), not from the call: before it come the python's start and the
    // hello, which a loaded machine stretches past the window (3 s since TIEMP1B: with 1 s, 2 of 10 loaded runs never
    // reached the catalog in 8 starts; the window is also the handshake's) (a start that fails at its hello never asks the mind
    // anything, and is tried again: that is not what is under test). After the window the App stops the mind (its stdin
    // is closed and it is given 2 s to leave, LocalJsonlSidecarProcess.StopAsync) before the call returns: window + 2 s,
    // measured 3.0-3.4 s with a 1 s window (0 of 10 loaded runs outside it). The model is held far longer than all that (HeldFor): a
    // start that no longer gives up at its window returns only when the mind answers, HeldFor after the request.
    // TIEMP1B: the test also has a floor. A start that ends at once (the mind dies, answers an error or refuses the
    // catalog right after reading it) is also «started == false» and short, and would pass the ceiling without having
    // kept any window: it must have taken at least the window less floorMargin. The only progress line the mind tells
    // (every 0, count 1) is written by FakeMind after its hold (HeldFor), so none reaches the client before the close:
    // the window is never given again (it would push the close later, never earlier) and the floor counts from the
    // read; the test checks that no progress came (ModelAdvanced). The margin is the clock's start (the 10 ms poll of
    // the mind's log, late under load). Its own ceiling (ownCeiling) and a cap on the loop make a hung product red in
    // seconds instead of at the 45 min StartupCeiling.
    [Test]
    public async Task AStartWhoseModelStopsAdvancingFailsAtItsWindow()
    {
        const int HeldFor = 20;
        const int Attempts = 8;
        var window = TimeSpan.FromSeconds(3);
        var stopGrace = TimeSpan.FromSeconds(2);
        var slack = TimeSpan.FromSeconds(2);
        var floorMargin = TimeSpan.FromMilliseconds(200);
        var ownCeiling = TimeSpan.FromSeconds(30);
        var cap = ownCeiling + TimeSpan.FromSeconds(15);
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["catalog.configure"] = HeldFor },
            ["progress"] = new JsonObject
            {
                ["catalog.configure"] = new JsonObject { ["every"] = 0, ["count"] = 1 },
            },
        });

        TimeSpan? took = null;
        bool started = true;
        int advanced = 0;
        for (int attempt = 1; attempt <= Attempts && took is null; attempt++)
        {
            int before = fake.Seen.Count(static seen => seen == "catalog.configure");
            await using var mind = new MindSidecarClient();
            advanced = 0;
            mind.ModelAdvanced += () => Interlocked.Increment(ref advanced);
            var hang = System.Diagnostics.Stopwatch.StartNew();
            Task<bool> start = mind.TryStartAsync(
                Task.FromResult(FakeMind.EmptyCatalog), window, CancellationToken.None, ownCeiling);
            System.Diagnostics.Stopwatch? sinceRequest = null;
            while (!start.IsCompleted)
            {
                if (hang.Elapsed > cap)
                {
                    Assert.Fail($"the start did not end in {cap.TotalSeconds:F0} s (its own ceiling is {ownCeiling.TotalSeconds:F0} s): the product hangs");
                }

                if (sinceRequest is null && fake.Seen.Count(static seen => seen == "catalog.configure") > before)
                {
                    sinceRequest = System.Diagnostics.Stopwatch.StartNew();
                }

                await Task.WhenAny(start, Task.Delay(10));
            }

            started = await start;
            if (sinceRequest is not null)
            {
                took = sinceRequest.Elapsed;
            }

            TestContext.Out.WriteLine(
                $"TIEMP1: attempt {attempt}: " + (sinceRequest is null
                    ? "the start ended before the mind read its catalog (hello past the window): tried again"
                    : $"the start ended {sinceRequest.Elapsed.TotalMilliseconds:F0} ms after the mind read its catalog, "
                        + $"{Volatile.Read(ref advanced)} progress told"));
        }

        Assert.Multiple(() =>
        {
            Assert.That(took, Is.Not.Null, $"the mind did not read its catalog within its window in {Attempts} starts");
            Assert.That(started, Is.False);
            Assert.That(Volatile.Read(ref advanced), Is.Zero,
                "a progress line reached the client before the close: the window was given again and the floor is not from the read");
            Assert.That(took ?? TimeSpan.MaxValue, Is.GreaterThanOrEqualTo(window - floorMargin),
                "the start ended before its window passed since the mind read its catalog (the mind failed at once?)");
            Assert.That(took ?? TimeSpan.MaxValue, Is.LessThan(window + stopGrace + slack),
                $"a start whose model says nothing outlived its window (held {HeldFor} s)");
        });
    }

    // However long it keeps advancing, a start ends at its safety ceiling.
    [Test]
    public async Task AStartPastItsCeilingFailsEvenWhileItsModelAdvances()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["progress"] = new JsonObject
            {
                ["catalog.configure"] = new JsonObject { ["every"] = 0.2, ["count"] = 100 },
            },
        });
        await using var mind = new MindSidecarClient();
        var clock = System.Diagnostics.Stopwatch.StartNew();

        bool started = await mind.TryStartAsync(
            Task.FromResult(FakeMind.EmptyCatalog), TimeSpan.FromSeconds(1), CancellationToken.None,
            ceiling: TimeSpan.FromSeconds(2.5));

        Assert.That(started, Is.False);
        Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
    }

    // Uso-124 (RX 7600 on Vulkan): a turn's request whose model is still reading a long result ended at its fixed 30 s.
    // Scaled down: a window of 1 s stands for the 30 s, and the mind reads for 3 s, telling each advance.
    [Test]
    public async Task ATurnWhoseModelKeepsAdvancingIsWaitedForPastItsWindow()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["progress"] = new JsonObject { ["turn.decide"] = new JsonObject { ["every"] = 0.25, ["count"] = 12 } },
        });
        await using MindSidecarClient mind = await ScaledAsync(TimeSpan.FromSeconds(30));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        MindStep? step = await mind.DecideAsync("hola", null, CancellationToken.None);

        Assert.That(step?.Kind, Is.EqualTo("reply"), "a model still advancing was taken for a dead mind");
        Assert.That(clock.Elapsed, Is.GreaterThan(TimeSpan.FromSeconds(2.5)));
        Assert.That(mind.IsReady, Is.True);
    }

    // A mind that says nothing, or stops saying it advances, is given up on at its window, as before.
    [Test]
    public async Task ATurnWhoseModelStopsAdvancingFailsAtItsWindow()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["progress"] = new JsonObject { ["turn.decide"] = new JsonObject { ["every"] = 0.5, ["count"] = 1 } },
            ["delay"] = new JsonObject { ["turn.decide"] = 0 },
            ["hold"] = new JsonObject { ["turn.continue"] = "nunca" },
        });
        await using MindSidecarClient mind = await ScaledAsync(TimeSpan.FromSeconds(30));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        MindStep? step = await mind.ContinueAsync("{}", false, false, CancellationToken.None);

        Assert.That(step, Is.Null);
        Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(3)));
        Assert.That(mind.IsReady, Is.False, "a turn past its window takes the mind for lost, as before");
    }

    // However long the model advances, a turn's request ends at its ceiling, past the mind's own (REQUEST_CEILING_S).
    [Test]
    public async Task ATurnPastItsCeilingFailsEvenWhileItsModelAdvances()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["progress"] = new JsonObject { ["turn.decide"] = new JsonObject { ["every"] = 0.2, ["count"] = 100 } },
        });
        await using MindSidecarClient mind = await ScaledAsync(TimeSpan.FromSeconds(2.5));
        var clock = System.Diagnostics.Stopwatch.StartNew();

        MindStep? step = await mind.DecideAsync("hola", null, CancellationToken.None);

        Assert.That(step, Is.Null);
        Assert.That(clock.Elapsed, Is.GreaterThan(TimeSpan.FromSeconds(2)));
        Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
    }

    [Test]
    public void TheTurnsCeilingLeavesTheMindItsOwnFirst()
    {
        // The mind ends a request at 24 s without an advance and, until its catalog.ready says its own ceiling, 120 s in
        // all (LlmServer): the App, always after it.
        Assert.That(MindSidecarClient.TurnRequestTimeout, Is.EqualTo(TimeSpan.FromSeconds(30)));
        Assert.That(MindSidecarClient.TurnRequestCeiling, Is.GreaterThan(TimeSpan.FromSeconds(120)));
    }

    // Revisión PCR1 (A2, A3): the mind's ceiling for a turn's request is what its server may have to read (468 s on the
    // RX 7600, LlmServer.ceiling_s), past the App's fixed 126 s: the App gave up on a request the mind still served. It
    // comes with catalog.ready, and the App's ceiling is that with the margin its window has over the mind's 24 s; a mind
    // that does not say it leaves the App's own.
    [TestCase(468.0, 474.0)]
    // int-staging-1: the longest the mind says (LlmServer.REQUEST_MOST_S), and one past what a start may take.
    [TestCase(2694.0, 2700.0)]
    [TestCase(7536.0, 126.0)]
    [TestCase(null, 126.0)]
    public async Task TheTurnsCeilingFollowsTheMindsOwn(double? mindSays, double appWaits)
    {
        using var fake = new FakeMind();
        var ready = new JsonObject { ["type"] = "catalog.ready", ["count"] = 0 };
        if (mindSays is { } seconds)
        {
            ready["ceiling_s"] = seconds;
        }

        fake.Script(new JsonObject { ["reply"] = new JsonObject { ["catalog.configure"] = ready } });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();

        Assert.That(mind.TurnCeiling, Is.EqualTo(TimeSpan.FromSeconds(appWaits)));
    }

    // Settings → Model → Context: the mind says the backend its server computes on and the tokens of the prompt prefix it
    // read, for the presets' memory and room (LocalContext); a mind that does not say them leaves both unknown.
    [TestCase(true)]
    [TestCase(false)]
    public async Task TheClientKeepsTheServersBackendAndThePrefixItRead(bool said)
    {
        using var fake = new FakeMind();
        var ready = new JsonObject { ["type"] = "catalog.ready", ["count"] = 0 };
        if (said)
        {
            ready["backend"] = "vulkan";
            ready["prefixTokens"] = 49086;
        }

        fake.Script(new JsonObject { ["reply"] = new JsonObject { ["catalog.configure"] = ready } });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();

        Assert.That((mind.Backend, mind.PrefixTokens), Is.EqualTo(said ? ("vulkan", 49086) : ((string?)null, (int?)null)));
    }

    // Uso-124: the mind says whether its notices are slow with each one (Mind.notices_are_slow).
    [TestCase(true)]
    [TestCase(false)]
    public async Task TheClientKeepsWhetherNoticesAreSlow(bool slow)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Busco.", ["slow"] = slow },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();

        Assert.That(await mind.NoticeAsync(CancellationToken.None), Is.EqualTo("Busco."));
        Assert.That(mind.NoticesAreSlow, Is.EqualTo(slow));
    }

    private static async Task<MindSidecarClient> ScaledAsync(TimeSpan ceiling)
    {
        var mind = new MindSidecarClient { TurnWindow = TimeSpan.FromSeconds(1), TurnCeiling = ceiling };
        Assert.That(await mind.TryStartAsync(
            Task.FromResult(FakeMind.EmptyCatalog), TimeSpan.FromSeconds(30), CancellationToken.None), Is.True);
        return mind;
    }

    [Test]
    public async Task AStartAbandonedBeforeTheHelloLeavesNoUnobservedFailure()
    {
        // Arreglos de uso real (2026-10-26): a core start that failed gave up on the mind still loading; the hello the
        // pump faulted afterwards was seen by nobody and reached TaskScheduler.UnobservedTaskException on every retry.
        using var fake = new FakeMind();
        fake.Script(new JsonObject { ["delay"] = new JsonObject { ["hello"] = 30 } });
        var unobserved = new List<Exception>();
        void Record(object? sender, UnobservedTaskExceptionEventArgs eventArgs)
        {
            lock (unobserved)
            {
                unobserved.AddRange(eventArgs.Exception.InnerExceptions.Where(static inner => inner is IOException));
            }
        }

        TaskScheduler.UnobservedTaskException += Record;
        try
        {
            await AbandonStartAsync();
            for (int pass = 0; pass < 3; pass++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }

            Assert.That(unobserved, Is.Empty);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Record;
        }
    }

    // Its own frame, so nothing of the abandoned start stays reachable from the test's.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task AbandonStartAsync()
    {
        var mind = new MindSidecarClient();
        using var abandon = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        Assert.That(
            async () => await mind.TryStartAsync(Task.FromResult(FakeMind.EmptyCatalog), TimeSpan.FromSeconds(60),
                abandon.Token),
            Throws.InstanceOf<OperationCanceledException>());
        await mind.DisposeAsync();
    }

    // A request that is still waiting when its caller gives up is a false, not an exception.
    private static async Task<bool> Within(Func<Task<bool>> request)
    {
        try
        {
            return await request();
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
