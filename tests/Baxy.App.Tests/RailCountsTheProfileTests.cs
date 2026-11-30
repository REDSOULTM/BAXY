using System.Linq;
using System.Text.Json.Nodes;
using Baxy.Kernel.Operations;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// EXT1 (real session, 17-11-2026): the rail's «Capacidades» said 195 with Esencial chosen (50): it counted the whole catalog,
/// not what the model is given. It counts the tools of the profile, and says so again when the profile changes.
/// </summary>
[TestFixture]
public sealed class RailCountsTheProfileTests
{
    [Test]
    public async Task TheRailCountsTheToolsOfTheProfileNotTheWholeCatalog()
    {
        using var fake = new FakeMind();
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            int catalog = ProductCatalog.ToolDescriptors.Count;
            (_, JsonObject before) = await view.SendAsync("GET", "/surfaces");

            // RAILU1: the profile is chosen before the mind's hello, which takes it (a profile chosen after the hello is the next
            // mind's: the rail says what runs).
            (int status, _) = await view.SendAsync("PUT", "/settings/tools", new JsonObject { ["profile"] = "esencial" });
            viewModel.ToolProfileState.FitCard(null);
            (_, JsonObject after) = await view.SendAsync("GET", "/surfaces");

            int esencial = catalog - viewModel.ToolProfileState.Withheld(ProductCatalog.ToolDescriptors.Select(static d => d.Name)).Count;
            Assert.Multiple(() =>
            {
                Assert.That(status, Is.EqualTo(200));
                Assert.That(before["tools"], Is.Null, "no profile is decided yet: the rail says no number");
                Assert.That(esencial, Is.LessThan(catalog));
                Assert.That((int?)after["tools"], Is.EqualTo(esencial));
                Assert.That((int?)after["tools_total"], Is.EqualTo(catalog));
                Assert.That(view.Sink.Events.Any(e => (string?)e["type"] == "surfaces" && (int?)e["tools"] == esencial), Is.True,
                    "the rail is told, not only a later read");
            });
        }
    }

    /// <summary>
    /// RAIL1 (VIVO7 W2, cand-159, 20-11-2026): the rail said 194 (Completo) and 130 (Diario) where Settings → Tools said 195 and
    /// 131. The rail counted what the mind withholds, which with the memory's own switch off also holds memory.save for the
    /// person's «sí» (ToolProfile.HeldWhileMemoryOff): the memory switch moved a number that is the profile's. Both numbers are
    /// the profile's: the tools it keeps, the data Settings → Tools reads (GET /settings/tools «on», GET /catalog levels), in
    /// every profile and with the memory switch either way.
    /// </summary>
    [TestCase("completo", true)]
    [TestCase("completo", false)]
    [TestCase("diario", true)]
    [TestCase("diario", false)]
    [TestCase("esencial", true)]
    [TestCase("esencial", false)]
    public async Task TheRailAndSettingsToolsCountTheSameToolsWhateverTheMemorySwitch(string profile, bool memoryOff)
    {
        using var fake = new FakeMind();
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            viewModel.ToolProfileState.MemoryOff = memoryOff;
            (int status, _) = await view.SendAsync("PUT", "/settings/tools", new JsonObject { ["profile"] = profile });
            viewModel.ToolProfileState.FitCard(null);
            (_, JsonObject surfaces) = await view.SendAsync("GET", "/surfaces");
            (_, JsonObject tools) = await view.SendAsync("GET", "/settings/tools");
            (_, JsonObject catalog) = await view.SendAsync("GET", "/catalog");

            int level = profile switch { "esencial" => 1, "diario" => 2, _ => 4 };
            int panel = catalog["groups"]!.AsArray().SelectMany(static g => g!["items"]!.AsArray())
                .Count(i => (int)i!["level"]! <= level);
            Assert.Multiple(() =>
            {
                Assert.That(status, Is.EqualTo(200));
                Assert.That((int?)surfaces["tools"], Is.EqualTo(tools["on"]!.AsArray().Count), "the rail counts what Settings → Tools keeps on");
                Assert.That((int?)surfaces["tools"], Is.EqualTo(panel), "and what its profile card says (the catalog's levels)");
                Assert.That((int?)surfaces["tools_total"], Is.EqualTo((int?)catalog["total"]));
            });
        }
    }

    /// <summary>
    /// ARR2 (P7; VIVR1, cand-166 on the GTX 1650, 21-11-2026): the start chose Esencial for the card (50 tools) at ~171 s, and the
    /// rail said «Capacidades 195» until «Listo» at 614 s: it was told again only when the mind became ready. The profile the
    /// card's start takes (ToolProfileState.FitCard, from the mind's hello) is told to the rail when it is taken, the mind still
    /// reading its prefix.
    /// </summary>
    [Test]
    public async Task TheProfileTheCardsStartTakesIsCountedOnTheRailBeforeTheMindIsReady()
    {
        using var fake = new FakeMind();
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            int catalog = ProductCatalog.ToolDescriptors.Count;
            (_, JsonObject before) = await view.SendAsync("GET", "/surfaces");

            viewModel.ToolProfileState.FitCard(new ToolProfile.CardFitted("esencial", 3292, 3880), shortCard: true);

            int esencial = catalog - viewModel.ToolProfileState.Withheld(ProductCatalog.ToolDescriptors.Select(static d => d.Name)).Count;
            bool told = await ViewModelHarness.UntilAsync(() => view.Sink.Events
                .Any(e => (string?)e["type"] == "surfaces" && (int?)e["tools"] == esencial));
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.IsMindReady, Is.False, "the mind is still starting");
                Assert.That(before["tools"], Is.Null, "before the card's start decides, the rail says no number");
                Assert.That(esencial, Is.LessThan(catalog));
                Assert.That(told, Is.True, "the rail is told the card's profile when it is taken, not at «Listo»");
                Assert.That(view.Sink.Events.Where(static e => (string?)e["type"] == "surfaces").Select(static e => (int?)e["tools"]),
                    Has.None.EqualTo(catalog), "and never the whole catalog's count in between");
            });
        }
    }

    /// <summary>ARR2 (P7) and RAIL2: a start that finds the card holds the factory's profile tells the rail Completo's count once
    /// the start has decided it, not before.</summary>
    [Test]
    public async Task ACardThatHoldsTheFactorysProfileTellsTheRailTheCatalogOnceTheStartDecidedIt()
    {
        using var fake = new FakeMind();
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            int catalog = ProductCatalog.ToolDescriptors.Count;
            (_, JsonObject before) = await view.SendAsync("GET", "/surfaces");

            viewModel.ToolProfileState.FitCard(null);

            bool told = await ViewModelHarness.UntilAsync(() => view.Sink.Events
                .Any(e => (string?)e["type"] == "surfaces" && (int?)e["tools"] == catalog));
            (_, JsonObject after) = await view.SendAsync("GET", "/surfaces");
            Assert.Multiple(() =>
            {
                Assert.That(before["tools"], Is.Null);
                Assert.That((int?)after["tools"], Is.EqualTo(catalog));
                Assert.That(told, Is.True, "the rail is told the factory's count when the start decides it");
            });
        }
    }

    /// <summary>
    /// RAIL2 (VIVO12 fila 6, three cold starts: «Capacidades» said 195 at 2-4 s and 50 at 5-8 s, before «Listo»): with no profile
    /// chosen, Completo is only the factory's until the card's start decides (ToolProfileState.FitCard, at the mind's hello); the
    /// rail counted it as if it ran. Until the profile is decided it says no number (null: the view's «—»), whatever the surfaces
    /// are asked or told in between, and a profile the person chose is not counted before the hello either
    /// (APersonsChoiceIsNotCountedBeforeTheStartsHello).
    /// </summary>
    [Test]
    public async Task TheRailSaysNoNumberWhileTheProfileIsNotDecidedAndThenOnlyTheDecidedOne()
    {
        using var fake = new FakeMind();
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            (_, JsonObject first) = await view.SendAsync("GET", "/surfaces");
            (_, JsonObject second) = await view.SendAsync("GET", "/surfaces");
            Assert.Multiple(() =>
            {
                Assert.That(first["tools"], Is.Null, "nothing chosen and the card's start not yet at its hello");
                Assert.That(second["tools"], Is.Null);
                Assert.That((int?)second["tools_total"], Is.EqualTo(ProductCatalog.ToolDescriptors.Count), "the total is the catalog's, not a count");
                Assert.That(view.Sink.Events.Where(static e => (string?)e["type"] == "surfaces").Select(static e => (int?)e["tools"]),
                    Is.All.Null, "no number is told either");
            });
        }
    }

    /// <summary>
    /// RAIL3 (RVL36 R-A1): a new start of the mind (a fall, «pon el perfil Completo» by voice with a card that needs a switch, the
    /// person's own retried) has not said yet what profile it takes: between it and its hello the rail counted the file's profile
    /// (195 with Completo chosen on a 4 GB card) where the hello then takes Esencial's 50. Back to no number at each start, and told.
    /// </summary>
    [Test]
    public async Task ANewStartOfTheMindUnsaysTheCountUntilItsHello()
    {
        using var fake = new FakeMind();
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            int catalog = ProductCatalog.ToolDescriptors.Count;
            viewModel.ToolProfileState.FitCard(new ToolProfile.CardFitted("esencial", 3292, 3880), shortCard: true);
            int esencial = catalog - viewModel.ToolProfileState.Withheld(ProductCatalog.ToolDescriptors.Select(static d => d.Name)).Count;
            (_, JsonObject decided) = await view.SendAsync("GET", "/surfaces");
            bool toldDecided = await ViewModelHarness.UntilAsync(() => view.Sink.Events
                .Any(e => (string?)e["type"] == "surfaces" && (int?)e["tools"] == esencial));

            viewModel.ToolProfileState.StartAgain();

            bool toldNone = await ViewModelHarness.UntilAsync(() => view.Sink.Events
                .Where(static e => (string?)e["type"] == "surfaces").Select(static e => (int?)e["tools"]).LastOrDefault() is null
                && view.Sink.Events.Count(static e => (string?)e["type"] == "surfaces") >= 2);
            (_, JsonObject restarted) = await view.SendAsync("GET", "/surfaces");
            viewModel.ToolProfileState.FitCard(new ToolProfile.CardFitted("esencial", 3292, 3880), shortCard: true);
            bool toldAgain = await ViewModelHarness.UntilAsync(() => view.Sink.Events
                .Where(static e => (string?)e["type"] == "surfaces").Select(static e => (int?)e["tools"]).LastOrDefault() == esencial);
            (_, JsonObject again) = await view.SendAsync("GET", "/surfaces");
            Assert.Multiple(() =>
            {
                Assert.That(esencial, Is.LessThan(catalog));
                Assert.That((int?)decided["tools"], Is.EqualTo(esencial));
                Assert.That(toldDecided, Is.True);
                Assert.That(restarted["tools"], Is.Null, "a new start has not said yet what it takes: no number, not the file's 195");
                Assert.That(toldNone, Is.True, "the view is told, so that it goes to «—»");
                Assert.That(toldAgain, Is.True, "and told the number again at the new hello");
                Assert.That((int?)again["tools"], Is.EqualTo(esencial));
            });
        }
    }

    /// <summary>
    /// RAIL3 (RVL36 R-A1, second path): a start that said hello and then failed runs no profile (MainWindowViewModel
    /// RecordMindStartupFailure, StartAgain): the rail keeps no number from a mind that is not running, and says «—» until the
    /// retry's hello.
    /// </summary>
    [Test]
    public async Task AStartThatSaidHelloAndThenFailedLeavesNoCountOnTheRail()
    {
        using var fake = new FakeMind();
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            viewModel.ToolProfileState.FitCard(null);
            (_, JsonObject running) = await view.SendAsync("GET", "/surfaces");

            viewModel.ToolProfileState.StartAgain();

            (_, JsonObject failed) = await view.SendAsync("GET", "/surfaces");
            Assert.Multiple(() =>
            {
                Assert.That((int?)running["tools"], Is.EqualTo(ProductCatalog.ToolDescriptors.Count));
                Assert.That(failed["tools"], Is.Null);
                Assert.That(viewModel.ToolProfileState.RailCount, Is.Null);
            });
        }
    }

    /// <summary>
    /// RAIL4 (INFORME_LIM9 fila 6, VIVO14: «pon el perfil Completo» by voice with Esencial on a 4 GB card, the rail went 50 →
    /// 195 for ~3-5 s → «—» → 50): baxy.settings.set wrote Completo in the person's file while the mind that ran had Esencial's
    /// tools, and the rail counted the file from then until the next start took the count back (StartAgain, after the turn
    /// ended, the mind stopped and the runtime was checked). 195 never ran: the card's hello stands in Esencial again. The
    /// rail says the figure of the mind that runs (RAILU1: what runs, not what comes) until it stops, then no number until the
    /// new hello, and never the one that does not run.
    /// </summary>
    [Test]
    public async Task AProfileChosenBySpeakingIsNotCountedBeforeTheNextStartsHello()
    {
        using var fake = new FakeMind();
        fake.Script(FourGigabyteCard());
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            int catalog = ProductCatalog.ToolDescriptors.Count;
            (_, JsonObject running) = await view.SendAsync("GET", "/surfaces");

            // The engine's baxy.settings.set «tool_profile» completo, then what the App does with its step (OnStepSent).
            Baxy.Kernel.Policy.ToolProfileStore.WritePreset(fake.DataRoot, ToolProfile.Completo);
            (_, JsonObject written) = await view.SendAsync("GET", "/surfaces");
            viewModel.ToolProfileState.TryTheirsAgain();
            viewModel.ToolsChangedBySpeaking();
            Assert.That(await ViewModelHarness.UntilAsync(() => !viewModel.IsMindReady), Is.True);
            (_, JsonObject stopped) = await view.SendAsync("GET", "/surfaces");

            // The engine brings the next mind up; on this card its hello stands in Esencial for the person's Completo.
            await ViewModelHarness.StartMindAsync(viewModel);
            (_, JsonObject again) = await view.SendAsync("GET", "/surfaces");
            Assert.Multiple(() =>
            {
                Assert.That((int?)running["tools"], Is.LessThan(catalog), "Esencial runs");
                // RAILU1: the rail says what runs, not what the file says the next start takes (195 does not run, and «—» would
                // say nothing of the mind that does answer this turn).
                Assert.That((int?)written["tools"], Is.EqualTo((int?)running["tools"]),
                    "Completo is written, and the mind that runs has Esencial's tools: the rail keeps saying them");
                Assert.That(stopped["tools"], Is.Null, "no mind runs");
                Assert.That(viewModel.ToolProfileState.Profile, Is.EqualTo("esencial"), "the new start stood in for Completo");
                Assert.That((int?)again["tools"], Is.EqualTo((int?)running["tools"]));
                Assert.That(view.Sink.Events.Where(static e => (string?)e["type"] == "surfaces").Select(static e => (int?)e["tools"]),
                    Has.None.EqualTo(catalog), "the view is never told 195");
            });
        }
    }

    /// <summary>
    /// RVS12 A3 (RAIL1: the memory's own switch moves no number of the profile's): with rail4, the rail compared the key of
    /// what the mind withholds, which holds memory.save while the switch is off, so turning it off or on (by voice or the
    /// panel's switch, MemorySwitched) put the rail on «—» from then until the next start's hello, the rest of the turn
    /// included, while the profile it counts had not changed. The count stays until the mind stops for the relaunch.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task TheMemorysSwitchDoesNotTakeTheCountOffTheRail(bool turnOn)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject { ["hold"] = new JsonObject { ["turn.decide"] = "go" } });
        var viewModel = new MainWindowViewModel();
        viewModel.ToolProfileState.MemoryOff = turnOn;
        await ViewModelHarness.StartMindAsync(viewModel);
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            (_, JsonObject before) = await view.SendAsync("GET", "/surfaces");
            Task<(int Status, JsonObject Body)> turn = view.SendAsync("POST", "/turn", new JsonObject { ["text"] = "hola" });
            Assert.That(await fake.WaitSeenAsync("turn.decide"), Is.True);

            // memory.enable / memory.disable completed: the relaunch waits for the turn, which holds the gate.
            viewModel.MemorySwitched(turnOn);
            (_, JsonObject switched) = await view.SendAsync("GET", "/surfaces");
            bool counted = viewModel.ToolProfileState.RailCount is not null;
            bool relaunch = viewModel.ToolProfileState.NeedsSwitch;
            fake.Open("go");
            Assert.That((await turn).Status, Is.EqualTo(200));
            Assert.That(await ViewModelHarness.UntilAsync(() => !viewModel.IsMindReady && !viewModel.IsBusy), Is.True,
                "the mind is relaunched with the switch once the turn ends");
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.IsMindReady, Is.False);
                Assert.That((int?)before["tools"], Is.EqualTo(ProductCatalog.ToolDescriptors.Count));
                Assert.That(relaunch, Is.True, "the mind is another one with the switch the other way (REM7)");
                Assert.That(counted, Is.True);
                Assert.That((int?)switched["tools"], Is.EqualTo((int?)before["tools"]),
                    "the profile counted did not change: no «—» while the turn ends");
            });
        }
    }

    /// <summary>
    /// RVS12 A4 (RAIL3: a mind that fails after its hello runs no profile): a mind lost while ready (its process ended,
    /// OnMindReadyLost) kept its count on the rail through the wait for the retry, which grows, and with no engine to retry
    /// on, for good. It goes with the mind.
    /// </summary>
    [Test]
    public async Task AMindLostLeavesNoCountOnTheRail()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            (_, JsonObject running) = await view.SendAsync("GET", "/surfaces");

            foreach (int pid in fake.LiveProcesses)
            {
                using System.Diagnostics.Process process = System.Diagnostics.Process.GetProcessById(pid);
                process.Kill();
            }

            // The loss is taken on the UI context (OnMindReadyLost), which records it last (MindRestarts).
            string restarts = System.IO.Path.Combine(fake.DataRoot, "diagnostics", MindRestarts.FileName);
            Assert.That(await ViewModelHarness.UntilAsync(() => !viewModel.IsMindReady && System.IO.File.Exists(restarts)), Is.True);
            (_, JsonObject lost) = await view.SendAsync("GET", "/surfaces");
            Assert.Multiple(() =>
            {
                Assert.That((int?)running["tools"], Is.EqualTo(ProductCatalog.ToolDescriptors.Count));
                Assert.That(lost["tools"], Is.Null, "no mind runs, and none is relaunched here (no engine)");
                Assert.That(view.Sink.Events.Where(static e => (string?)e["type"] == "surfaces").Select(static e => (int?)e["tools"])
                    .LastOrDefault(-1), Is.Null, "and the view is told, so that it goes to «—»");
            });
        }
    }

    // VIVO14's simulated card: 4 GB, short, and room for the smallest profile only.
    internal static JsonObject FourGigabyteCard() => new()
    {
        ["hello_card"] = new JsonObject { ["freeMb"] = 3400, ["needMb"] = 5200, ["needs"] = "last", ["context"] = 32768 },
        ["hello_card_memory"] = new JsonObject { ["totalMb"] = 4096, ["short"] = true },
    };

    /// <summary>
    /// RAIL3 (RVL36 R-A2): a profile the person chose with PUT /settings/tools before the start's hello is not counted by the
    /// rail until the hello (the card may stand in for it, ARR3): null, and then the profile's count.
    /// </summary>
    [Test]
    public async Task APersonsChoiceIsNotCountedBeforeTheStartsHello()
    {
        using var fake = new FakeMind();
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            (int status, _) = await view.SendAsync("PUT", "/settings/tools", new JsonObject { ["profile"] = "esencial" });
            (_, JsonObject beforeHello) = await view.SendAsync("GET", "/surfaces");

            viewModel.ToolProfileState.FitCard(null);

            int esencial = ProductCatalog.ToolDescriptors.Count
                - viewModel.ToolProfileState.Withheld(ProductCatalog.ToolDescriptors.Select(static d => d.Name)).Count;
            bool told = await ViewModelHarness.UntilAsync(() => view.Sink.Events
                .Any(e => (string?)e["type"] == "surfaces" && (int?)e["tools"] == esencial));
            (_, JsonObject afterHello) = await view.SendAsync("GET", "/surfaces");
            Assert.Multiple(() =>
            {
                Assert.That(status, Is.EqualTo(200));
                Assert.That(viewModel.ToolProfileState.Profile, Is.EqualTo("esencial"));
                Assert.That(beforeHello["tools"], Is.Null, "the person's choice is not counted before the hello");
                Assert.That(told, Is.True);
                Assert.That((int?)afterHello["tools"], Is.EqualTo(esencial));
            });
        }
    }
}
