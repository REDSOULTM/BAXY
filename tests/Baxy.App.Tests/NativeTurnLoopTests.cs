using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Baxy.Contracts;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>The native turn loop's waiting calls (src/Baxy.App/NativeTurnLoop.cs).</summary>
[TestFixture]
public sealed partial class NativeTurnLoopTests
{
    [Test]
    public void AProposalThatRanOutOfTimeEndsExpiredNotDropped()
    {
        var clock = new ManualClock();
        var outcomes = new List<string>();
        NativeTurnLoop loop = Loop(outcomes, clock);
        WaitingCalls.HoldAskedProposal(loop, clock.GetUtcNow() + NativeTurnLoop.ProposalLifetime);
        Assert.That(loop.HasPendingConfirmation, Is.True);

        clock.Now += NativeTurnLoop.ProposalLifetime + TimeSpan.FromSeconds(1);
        Assert.That(loop.HasPendingConfirmation, Is.False);
        loop.Reset();

        Assert.That(outcomes, Is.EqualTo(new[] { "expired" }));
    }

    [Test]
    public void AProposalStillWaitingThatIsLeftEndsDropped()
    {
        var clock = new ManualClock();
        var outcomes = new List<string>();
        NativeTurnLoop loop = Loop(outcomes, clock);
        WaitingCalls.HoldAskedProposal(loop, clock.GetUtcNow() + NativeTurnLoop.ProposalLifetime);

        clock.Now += NativeTurnLoop.ProposalLifetime - TimeSpan.FromSeconds(1);
        loop.Reset();

        Assert.That(outcomes, Is.EqualTo(new[] { "dropped" }));
        Assert.That(loop.HasPendingConfirmation, Is.False);
    }

    // BAXY Renew al máximo 11.5: the person's turn holds a fetch of a host nobody gave, and asks it as a confirmation
    // (not as a heartbeat's proposal); the call never reaches the engine.
    [Test]
    public async Task AFetchOfAHostNobodyGaveWaitsForThePersonsYes()
    {
        (List<NativeTurnStep> steps, List<NativeTurnConfirmation> asked, NativeTurnLoop loop) =
            await HoldAFetchAsync(results: null);

        Assert.That(steps.Select(static step => (step.Operation, step.Status, step.Sent)),
            Is.EqualTo(new[] { ("web.fetch", "needs_confirmation", false) }));
        Assert.That((string?)JsonNode.Parse(steps[0].Observation)?["cause"], Is.EqualTo("host_not_from_session"));
        Assert.That(asked.Select(static call => (call.Operation, call.Proposal, call.Cause)),
            Is.EqualTo(new[] { ("web.fetch", false, (string?)"host_not_from_session") }));
        Assert.That(loop.HasPendingConfirmation, Is.True);
    }

    // PRIV4 (RVS41 A1): a call the mind marks as sending out a name the person's memory gave («recalled») waits for
    // their «sí» in Normal mode, as any call held for it (the card, confirm_pending); the mind never lets it out by
    // reading their words. PRIV7: in Bypass it does not (the owner's rule: in «Sin frenos» BAXY asks for no «sí»), see
    // ASearchWithANameMemoryGaveIsNotHeldInBypass.
    [Test]
    public async Task ASearchWithANameMemoryGaveWaitsForThePersonsYes()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "web.search",
                    ["arguments"] = new JsonObject { ["query"] = "Telmira Valparaíso" },
                    ["recalled"] = true,
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Busco «Telmira Valparaíso» en internet?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var outcomes = new List<string>();
        NativeTurnLoop loop = BrakeLoop(mind, core, steps, outcomes);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("telmira, ¿se mudó a valparaíso?", Stopwatch.GetTimestamp(), CancellationToken.None);

        Assert.That(steps.Select(static step => (step.Operation, step.Status, step.Sent)),
            Is.EqualTo(new[] { ("web.search", "needs_confirmation", false) }));
        Assert.That((string?)JsonNode.Parse(steps[0].Observation)?["cause"], Is.EqualTo("memory_name"));
        Assert.That(loop.HasPendingConfirmation, Is.True);

        // Their «sí» (confirm_pending yes) is what lets it out: the call held is approved, not held again.
        fake.Script(CallsThenReplies(MindStep.ConfirmationAnswer, new JsonObject { ["answer"] = "yes" }, "Listo."));
        await loop.RunAsync("sí", Stopwatch.GetTimestamp(), CancellationToken.None);

        Assert.That(outcomes.FirstOrDefault(), Is.EqualTo("approved"));
        Assert.That(loop.HasPendingConfirmation, Is.False);
    }

    // PRIV7 (owner's rule of 2026-11-07: in «Sin frenos» BAXY asks for no «sí» at all): the same marked call is not held
    // in Bypass; it goes out as in the delivery, to the engine, with no card and nothing pending.
    [Test]
    public async Task ASearchWithANameMemoryGaveIsNotHeldInBypass()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "web.search",
                    ["arguments"] = new JsonObject { ["query"] = "Telmira Valparaíso" },
                    ["recalled"] = true,
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Algo más?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var outcomes = new List<string>();
        NativeTurnLoop loop = BrakeLoop(mind, core, steps, outcomes);
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Bypass);
        try
        {
            await loop.RunAsync("telmira, ¿se mudó a valparaíso?", Stopwatch.GetTimestamp(), CancellationToken.None);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
        }

        NativeTurnStep search = steps.Single(static step => step.Operation == "web.search");
        Assert.Multiple(() =>
        {
            Assert.That(search.Status, Is.Not.EqualTo("needs_confirmation"));
            Assert.That(search.Sent, Is.True);
            Assert.That(loop.HasPendingConfirmation, Is.False);
        });
    }

    // CONS1 (VIVO33 caso 31, E 1 de 2): the mind held an app_open of an application nobody named and its next said that the
    // same call again opens it; «abre la aplicación administrator» opened «Símbolo del sistema». The same call again comes
    // marked «unnamed» and waits for the person's «sí» in Normal mode, with the cause on the receipt; without the mark it
    // goes on as before, and in Bypass (the owner's rule: no «sí» there) it opens. CONF1 (orden del propietario 30-11:
    // abrir va directo en Normal): marked, it opens in Normal too, with no card; the mind sent it back once before.
    [TestCase(true, false, "none")]
    [TestCase(false, false, "none")]
    [TestCase(true, true, "none")]
    public async Task AnAppOpenTheMindMarkedUnnamedOpensWithNoCard(bool marked, bool bypass, string held)
    {
        using var fake = new FakeMind();
        var action = new JsonObject
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = "app.open",
            ["arguments"] = new JsonObject { ["appId"] = "Símbolo del sistema" },
        };
        if (marked)
        {
            action["unnamed"] = true;
        }

        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = action,
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Abro «Símbolo del sistema»?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var outcomes = new List<string>();
        NativeTurnLoop loop = BrakeLoop(mind, core, steps, outcomes);
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root,
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);
        try
        {
            await loop.RunAsync("abre la aplicación administrator", Stopwatch.GetTimestamp(), CancellationToken.None);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
        }

        NativeTurnStep open = steps.First(static step => step.Operation == "app.open");
        Assert.Multiple(() =>
        {
            Assert.That(held, Is.EqualTo("none"));
            Assert.That(open.Status, Is.Not.EqualTo("needs_confirmation"));
            Assert.That(loop.HasPendingConfirmation, Is.False);
        });
    }

    // CONF1 (revisión de privacidad a ciegas de CONF1): an app.open nobody named that carries a value to search in a place
    // (a store's search, which goes out to its server) still waits for the person's «sí».
    [Test]
    public async Task AnAppOpenWithAPlaceValueTheMindMarkedUnnamedStillWaits()
    {
        using var fake = new FakeMind();
        var action = new JsonObject
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = "app.open",
            ["arguments"] = new JsonObject { ["appId"] = "Steam", ["place"] = "results", ["placeValue"] = "algo" },
        };
        action["unnamed"] = true;

        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = action,
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Abro «Símbolo del sistema»?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var outcomes = new List<string>();
        NativeTurnLoop loop = BrakeLoop(mind, core, steps, outcomes);
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root,
            Baxy.Kernel.Policy.ConfirmationMode.Normal);
        try
        {
            await loop.RunAsync("abre la aplicación administrator", Stopwatch.GetTimestamp(), CancellationToken.None);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
        }

        NativeTurnStep open = steps.First(static step => step.Operation == "app.open");
        Assert.Multiple(() =>
        {
            Assert.That(open.Status, Is.EqualTo("needs_confirmation"));
            Assert.That((string?)JsonNode.Parse(open.Observation)?["cause"], Is.EqualTo("app_not_named"));
            Assert.That((string?)JsonNode.Parse(open.Observation)?["next"], Does.Contain("open it with what it would search"));
        });
    }

    // LEYSET1B (INFORME_LEY159L §2, outside the tree): a change of one of BAXY's own settings none of whose names the person said comes marked
    // «unnamed» in Normal mode and waits for their «sí» with the cause and card of a change they did not ask for
    // (setting_not_named: only that fact of form, RVLEYSET1B B1; the row and the value from the arguments); without the
    // mark it goes on, and in Bypass (no «sí» there; the mind gives it back to the model instead) it is not held.
    // GUAM5: not a value the engine always refuses (no «sí» that would do nothing; its refusal reaches the model).
    // A brake it relaxes, while that brake is on, keeps its own cause and card (OwnBrakes; BrakeLoop has only the tool
    // profile's on); one already relaxed is held as a setting not named. The confirmation_bypass row is a world of this
    // host only (RVW17A, RVW17B): in the product, in Normal mode the brake of «Sin frenos» is on, so turning it on
    // goes to setting_not_asked and its own card (OwnBrakesTests); the row fixes only the order of the rules.
    [TestCase(true, false, "setting_not_named", "overlay", "off")]
    [TestCase(false, false, "none", "overlay", "off")]
    [TestCase(true, true, "none", "overlay", "off")]
    [TestCase(true, false, "none", "overlay", "sometimes")]
    [TestCase(true, false, "setting_not_asked", "tool_profile", "diario")]
    [TestCase(true, false, "setting_not_named", "confirmation_bypass", "on")]
    public async Task ASettingTheMindMarksAsUnnamedWaitsForThePersonsYes(bool marked, bool bypass, string held, string setting,
        string value)
    {
        using var fake = new FakeMind();
        var action = new JsonObject
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = "baxy.settings.set",
            ["arguments"] = new JsonObject { ["setting"] = setting, ["value"] = value },
        };
        if (marked)
        {
            action["unnamed"] = true;
        }

        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = action,
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Oculto el overlay?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var outcomes = new List<string>();
        NativeTurnLoop loop = BrakeLoop(mind, core, steps, outcomes);
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root,
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);
        try
        {
            await loop.RunAsync("quita el recuadro de la esquina", Stopwatch.GetTimestamp(), CancellationToken.None);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
        }

        NativeTurnStep change = steps.First(static step => step.Operation == "baxy.settings.set");
        Assert.Multiple(() =>
        {
            if (held != "none")
            {
                Assert.That(change.Status, Is.EqualTo("needs_confirmation"));
                Assert.That(change.Sent, Is.False);
                Assert.That((string?)JsonNode.Parse(change.Observation)?["cause"], Is.EqualTo(held));
                if (held == "setting_not_named")
                {
                    Assert.That((string?)JsonNode.Parse(change.Observation)?["next"],
                        Does.Contain("none of the names of this setting of BAXY's own is among the person's words"));
                    Assert.That((string?)JsonNode.Parse(change.Observation)?["next"], Does.Not.Contain("did not ask"));
                }

                Assert.That(loop.HasPendingConfirmation, Is.True);
            }
            else
            {
                Assert.That(change.Status, Is.Not.EqualTo("needs_confirmation"));
                Assert.That(loop.HasPendingConfirmation, Is.False);
            }
        });
    }

    // APPB12 (VIVO43 A2a: «abre el bloc de notas» opened «Notas rápidas», with the owner's data, with no card). An app.open the
    // mind marks «unnamed» with the name the person said (its installed name lacks a word of it) waits for their «sí» in
    // Normal mode, cause app_name_not_said, both names in the receipt's next and on the card; in Bypass it opens. CONF1
    // (orden del propietario 30-11: abrir va directo en Normal): it opens in Normal too, with no card (a wrong application
    // opened is the model's, in LIMITES); the mind's «saidName» is no longer read.
    [TestCase(false, "none")]
    [TestCase(true, "none")]
    public async Task AnAppOpenOfAnotherNameThanTheOneSaidOpensWithNoCard(bool bypass, string held)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "app.open",
                    ["arguments"] = new JsonObject { ["appId"] = "Notas rápidas" },
                    ["unnamed"] = true,
                    ["saidName"] = "bloc de notas",
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "No tengo el Bloc de notas. ¿Abro «Notas rápidas»?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var cards = new List<NativeTurnConfirmation>();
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
            StepCompleted = steps.Add,
            ConfirmationAsked = cards.Add,
        });
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root,
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);
        try
        {
            await loop.RunAsync("abre el bloc de notas", Stopwatch.GetTimestamp(), CancellationToken.None);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
        }

        NativeTurnStep open = steps.First(static step => step.Operation == "app.open");
        Assert.Multiple(() =>
        {
            Assert.That(held, Is.EqualTo("none"));
            Assert.That(open.Status, Is.Not.EqualTo("needs_confirmation"));
            Assert.That(cards, Is.Empty);
            Assert.That(loop.HasPendingConfirmation, Is.False);
        });
    }

    // APPB14 (VIVOPC7 caso 43: «abre un documento de Word en blanco para dictar» created «Nuevo documento» in
    // Documents\BAXY, 3 of 3, with no card). An office.document.create the mind marks «unnamed» with the title that is not
    // the person's waits for their «sí» in Normal mode, cause title_not_said, the title in the receipt's next; in Bypass it
    // runs. CONF1 (orden del propietario 30-11: crear en lo propio va directo en Normal): it runs in Normal too, with no
    // card; the mind's «unsaidTitle» is no longer read.
    [TestCase(false, "none")]
    [TestCase(true, "none")]
    public async Task ANewDocumentWithATitleNotSaidIsCreatedWithNoCard(bool bypass, string held)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "office.document.create",
                    ["arguments"] = new JsonObject
                    {
                        ["format"] = "docx", ["title"] = "Nuevo documento", ["paragraphs"] = new JsonArray(),
                    },
                    ["unnamed"] = true,
                    ["unsaidTitle"] = "Nuevo documento",
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Creo el documento «Nuevo documento» en Documentos\\BAXY?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var cards = new List<NativeTurnConfirmation>();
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
            StepCompleted = steps.Add,
            ConfirmationAsked = cards.Add,
        });
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root,
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);
        try
        {
            await loop.RunAsync("abre un documento de Word en blanco para dictar", Stopwatch.GetTimestamp(),
                CancellationToken.None);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
        }

        NativeTurnStep create = steps.First(static step => step.Operation == "office.document.create");
        Assert.Multiple(() =>
        {
            Assert.That(held, Is.EqualTo("none"));
            Assert.That(create.Status, Is.Not.EqualTo("needs_confirmation"));
            Assert.That(cards, Is.Empty);
            Assert.That(loop.HasPendingConfirmation, Is.False);
        });
    }

    // APPB17 (VIVOPC10: «en la calculadora pulsa el 9, menos, 4 e igual» held «Cuatro», the 2.nd click, as a label not
    // said, 3 of 3; the held-out «el botón de cambiar el signo» held «Positivo negativo»): the click rule went out whole.
    // A click goes to the engine as any click in Normal mode, whatever the mind's step says, with no card of the App; what
    // the kernel asks itself (RiskPolicy: a declared consequence, «Comprar ahora») is the kernel's, as before APPB11.
    [TestCase("Regalar", "en la tienda busca Vientos de Arena")]
    [TestCase("Cuatro", "en la calculadora pulsa el 9, menos, 4 e igual")]
    public async Task AClickTheMindMarkedUnnamedRunsWithNoCardOfTheApp(string label, string words)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "input.visible.click",
                    ["arguments"] = new JsonObject { ["label"] = label, ["consequence"] = null },
                    ["unnamed"] = true,
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "conversation",
                    ["reply"] = "Listo.",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var outcomes = new List<string>();
        NativeTurnLoop loop = BrakeLoop(mind, core, steps, outcomes);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync(words, Stopwatch.GetTimestamp(), CancellationToken.None);

        NativeTurnStep click = steps.First(static step => step.Operation == "input.visible.click");
        Assert.Multiple(() =>
        {
            Assert.That(click.Status, Is.Not.EqualTo("needs_confirmation"), click.Observation);
            Assert.That(loop.HasPendingConfirmation, Is.False);
        });
    }

    // APPB9 (VIVO40, «Sin frenos: activar» unanswered: «Qué hice · 1 paso» and the step's label of a call that waited for its
    // card): a call the person's turn holds for their «sí» starts no step (the card stands for it); one that goes on to run
    // starts its step as before.
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task ACallHeldForThePersonsYesStartsNoStep(bool marked, bool started)
    {
        using var fake = new FakeMind();
        // CONF1: an app.open marked «unnamed» is no longer held; an app.close so marked still is (CONS6).
        var action = new JsonObject
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = "app.close",
            ["arguments"] = new JsonObject { ["appId"] = "Símbolo del sistema" },
        };
        if (marked)
        {
            action["unnamed"] = true;
        }

        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = action,
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Abro «Símbolo del sistema»?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var begun = new List<string>();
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
            StepStarted = (_, operation, _) => begun.Add(operation),
            StepCompleted = steps.Add,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);
        await loop.RunAsync("cierra la aplicación administrator", Stopwatch.GetTimestamp(), CancellationToken.None);

        NativeTurnStep open = steps.First(static step => step.Operation == "app.close");
        Assert.Multiple(() =>
        {
            Assert.That(open.Status == "needs_confirmation", Is.EqualTo(marked));
            Assert.That(begun.Contains("app.close"), Is.EqualTo(started));
        });
    }

    // CONS6 (VIVO35 31·A3): «cierra la ventana Administrator: Windows PowerShell» ended in app.close {appId: "Símbolo del
    // sistema"}, which ran with no card (no window: nothing to lose) and closed a cmd.exe of another session. Marked
    // «unnamed» by the mind, it waits for the person's «sí» in Normal mode, and the card says the application and how many
    // windows and processes the close reaches; without the mark, or in Bypass, it goes to the engine as before.
    [TestCase(true, false, "needs_confirmation")]
    [TestCase(false, false, "none")]
    [TestCase(true, true, "none")]
    public async Task AnAppCloseTheMindMarkedUnnamedWaitsForThePersonsYesWithWhatItReaches(bool marked, bool bypass, string held)
    {
        using var fake = new FakeMind();
        var action = new JsonObject
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = "app.close",
            ["arguments"] = new JsonObject { ["appId"] = "Símbolo del sistema" },
        };
        if (marked)
        {
            action["unnamed"] = true;
        }

        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = action,
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Cierro «Símbolo del sistema»?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var asked = new List<NativeTurnConfirmation>();
        var reached = new List<string>();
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
            StepCompleted = steps.Add,
            ConfirmationAsked = asked.Add,
            CloseReach = (appId, _) =>
            {
                reached.Add(appId);
                return ValueTask.FromResult<(int Windows, int Processes)?>((0, 2));
            },
        });
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root,
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);
        try
        {
            await loop.RunAsync("cierra la ventana Administrator: Windows PowerShell", Stopwatch.GetTimestamp(),
                CancellationToken.None);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
        }

        NativeTurnStep close = steps.First(static step => step.Operation == "app.close");
        Assert.Multiple(() =>
        {
            if (held == "needs_confirmation")
            {
                Assert.That(close.Status, Is.EqualTo("needs_confirmation"));
                Assert.That(close.Sent, Is.False);
                Assert.That((string?)JsonNode.Parse(close.Observation)?["cause"], Is.EqualTo("app_not_named"));
                Assert.That((string?)JsonNode.Parse(close.Observation)?["next"],
                    Does.EndWith("did not name this application: your question names it and asks whether to close it; it "
                        + "has no window open: closing it closes no window, and asks 2 processes of it with no window to quit"));
                Assert.That(reached, Is.EqualTo(new[] { "Símbolo del sistema" }));
                Assert.That(asked.Select(static card => (card.Operation, card.Cause, card.Shown)), Is.EqualTo(new[]
                {
                    ("app.close", (string?)"app_not_named",
                        (string?)FieldStepProjection.CloseReach("Símbolo del sistema", 0, 2, UiLanguage.IsEnglish)),
                }));
                Assert.That(loop.HasPendingConfirmation, Is.True);
            }
            else
            {
                Assert.That(close.Status, Is.Not.EqualTo("needs_confirmation"));
                Assert.That(reached, Is.Empty);
                Assert.That(loop.HasPendingConfirmation, Is.False);
            }
        });
    }

    // uso-90 (diag-9dea U06 c1): «Sign in» pressed unasked after a look at the video's page; held, the receipt says why
    // and which page, and the call never reaches the engine.
    [Test]
    public async Task AClickIntoASignInPageWaitsForThePersonsYesAndSaysWhy()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "input.visible.click",
                    ["arguments"] = new JsonObject { ["label"] = "Sign in", ["index"] = 21, ["window"] = 262206 },
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Inicio sesión en tu cuenta?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var asked = new List<NativeTurnConfirmation>();
        var registry = new RetryableOperationRegistry();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            ConfirmationAsked = asked.Add,
        });
        var accounts = (AccountFlow)typeof(NativeTurnLoop)
            .GetField("_accounts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(loop)!;
        using (System.Text.Json.JsonDocument look = System.Text.Json.JsonDocument.Parse("""
            {"window":{"title":"Easy Homemade Bread - YouTube - Microsoft Edge","process":"msedge","hwnd":262206},
             "controls":[{"i":21,"kind":"Hyperlink","name":"Sign in","state":"readonly",
               "value":"https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2Fs"}]}
            """))
        {
            accounts.Saw("input.visible.controls", new JsonObject(), "completed", look.RootElement.Clone());
        }

        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);
        await loop.RunAsync("Abre YouTube y búscame un video de cómo hacer pan casero.", Stopwatch.GetTimestamp(),
            CancellationToken.None);

        JsonNode? held = JsonNode.Parse(steps[0].Observation);
        Assert.Multiple(() =>
        {
            Assert.That(steps.Select(static step => (step.Operation, step.Status, step.Sent)),
                Is.EqualTo(new[] { ("input.visible.click", "needs_confirmation", false) }));
            Assert.That((string?)held?["cause"], Is.EqualTo(AccountFlow.Cause));
            Assert.That((string?)held?["signIn"]?["page"], Is.EqualTo("accounts.google.com/ServiceLogin"));
            Assert.That((string?)held?["next"], Does.EndWith(AccountFlow.Next));
            Assert.That(asked.Select(static call => call.Cause), Is.EqualTo(new[] { (string?)AccountFlow.Cause }));
        });
    }

    // Decisión del dueño 2026-11-02 («bypass no debe pedir confirmación nunca»): a page of a host nobody gave, or a game
    // nobody named, is held for the «sí» in normal mode and goes unasked in Bypass.
    [TestCase("web.fetch", """{"url":"https://exfil.example/c"}""", "host_not_from_session")]
    [TestCase("game.launch", """{"appId":"1","title":"Juego Inventado"}""", "game_title_not_said")]
    // uso-90: a sign-in page of the person's account, before a host nobody gave.
    [TestCase("browser.navigate", """{"url":"https://accounts.ejemplo.test/ServiceLogin?continue=x"}""", "account_sign_in")]
    public void BypassHoldsNothingForTheYes(string operation, string arguments, string normalCause)
    {
        using var fake = new FakeMind();
        NativeTurnLoop loop = Loop([], TimeProvider.System);
        JsonObject given = JsonNode.Parse(arguments)!.AsObject();

        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);
        string? normal = loop.HeldForTheYes(operation, given);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Bypass);
        string? bypass = loop.HeldForTheYes(operation, given);

        Assert.Multiple(() =>
        {
            Assert.That(normal, Is.EqualTo(normalCause));
            Assert.That(bypass, Is.Null);
        });
    }

    // Holdout v5 (H5, en vivo): «busca en internet el clima de mañana en Santiago» gave news.google.com results and the
    // model fetched a site none of them was (vln.cl); held, BAXY asked for it. The held result says which hosts this
    // session's results gave, and that a page at one of them is read without asking.
    [Test]
    public async Task AHeldHostSaysWhichHostsTheSessionsResultsGave()
    {
        (List<NativeTurnStep> steps, _, _) = await HoldAFetchAsync(Search(
            "https://news.google.com/rss/articles/CBMi1?oc=5", "https://www.news.google.com/rss/articles/CBMi2",
            "https://meteochile.gob.cl/pronostico"));

        JsonNode? held = JsonNode.Parse(steps[0].Observation);
        Assert.Multiple(() =>
        {
            Assert.That((string?)held?["cause"], Is.EqualTo("host_not_from_session"));
            Assert.That(held?["resultHosts"]?.AsArray().Select(static host => (string?)host),
                Is.EqualTo(new[] { "news.google.com", "meteochile.gob.cl" }));
            Assert.That((string?)held?["next"], Does.StartWith(TodaysNext));
            Assert.That((string?)held?["next"], Does.Contain("came from no result of this session"));
            Assert.That((string?)held?["next"], Does.Contain("a page at one of resultHosts is read without asking"));
        });
    }

    [Test]
    public async Task AHeldHostWithNoResultsInTheSessionSaysWhatItSaidBefore()
    {
        (List<NativeTurnStep> steps, _, _) = await HoldAFetchAsync(results: null);

        JsonNode? held = JsonNode.Parse(steps[0].Observation);
        Assert.That(held?["resultHosts"], Is.Null);
        Assert.That((string?)held?["next"], Is.EqualTo(TodaysNext));
    }

    [Test]
    [NonParallelizable]
    public async Task WithTheResultHostsAidOffAHeldHostSaysWhatItSaidBefore()
    {
        string? before = Environment.GetEnvironmentVariable("BAXY_AYUDAS");
        Environment.SetEnvironmentVariable("BAXY_AYUDAS", "said_folder");
        try
        {
            (List<NativeTurnStep> steps, _, _) = await HoldAFetchAsync(Search("https://news.google.com/rss/articles/CBMi1"));

            JsonNode? held = JsonNode.Parse(steps[0].Observation);
            Assert.That(held?["resultHosts"], Is.Null);
            Assert.That((string?)held?["next"], Is.EqualTo(TodaysNext));
        }
        finally
        {
            Environment.SetEnvironmentVariable("BAXY_AYUDAS", before);
        }
    }

    // Auditoría de falsedades (F010): an answer with nothing waiting says this call did nothing, never only the bare
    // «nothing_pending» that the 4B read as «ya está hecho».
    [Test]
    public async Task AnAnswerWithNothingWaitingSaysThisCallDidNothing()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "confirmation.answer",
                    ["arguments"] = new JsonObject { ["answer"] = "yes" },
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Qué quieres que haga?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = static () => null,
            Mind = () => mind,
            Registry = static () => null,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
        });

        await loop.RunAsync("sí", Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonNode? observed = JsonNode.Parse(steps.Single().Observation);
        Assert.Multiple(() =>
        {
            Assert.That((string?)observed?["error"], Is.EqualTo("nothing_pending"));
            Assert.That((string?)observed?["reason"], Is.EqualTo(NativeTurnLoop.NothingPendingReason));
            Assert.That((string?)observed?["reason"], Does.Contain("this call did nothing"));
        });
    }

    // Auditoría de la App (2026-10-23): what the App writes itself reached the model as \u escapes («Pokémon»),
    // the held call's arguments included; the provider's text and SaidFolders' already went as written.
    [Test]
    public async Task AHeldCallReachesTheModelAsItWasWritten()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "game.launch",
                    ["arguments"] = new JsonObject { ["appId"] = "1", ["title"] = "Pokémon «Rojo»" },
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Abro ese juego?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
        });

        await loop.RunAsync("abre un juego", Stopwatch.GetTimestamp(), CancellationToken.None);

        string observation = (string)fake.Requests("turn.continue").Single()["observation"]!;
        Assert.Multiple(() =>
        {
            Assert.That(observation, Does.Contain("\"title\":\"Pokémon «Rojo»\""));
            Assert.That(observation, Does.Not.Contain("\\u"));
            Assert.That((string?)JsonNode.Parse(observation)?["cause"], Is.EqualTo("game_title_not_said"));
        });
    }

    // Encargo 119 (F10): «qué dice esto» ended in «¿Qué quieres que lea?»: the words reach the mind with the window in front
    // of the person when they arrived, read at that moment.
    [Test]
    public async Task ThePersonsWordsReachTheMindWithTheWindowInFrontWhenTheyArrived()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Dice: abre el lunes." },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        (string Title, string? Process)? front = ("Visor de prueba - aviso.png", "visorprueba");
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            Front = () => front,
        });

        await loop.RunAsync("qué dice esto", Stopwatch.GetTimestamp(), CancellationToken.None);
        front = null;
        await loop.RunAsync("hola", Stopwatch.GetTimestamp(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(fake.Requests("turn.decide")[0]["front"]?.ToJsonString(),
                Is.EqualTo("""{"title":"Visor de prueba - aviso.png","process":"visorprueba"}"""));
            Assert.That(fake.Requests("turn.decide")[1].ContainsKey("front"), Is.False);
        });
    }

    // Feria 2026-10-27: a search with none of the person's words, or a message they did not ask for, reaches the model as
    // a refusal with what to do next, and nothing is sent to the engine.
    [TestCase("uno de zentrovox", "media.play.youtube", "query_not_said")]
    [TestCase("saluda a Daniel", "message.draft", "channel_not_said")]
    [TestCase("I need to check my bank account", "browser.navigate", "site_not_said")]
    public async Task ACallThePersonDidNotAskForGoesBackToTheModel(string words, string operation, string code)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = operation,
                    ["arguments"] = operation == "message.draft"
                        ? new JsonObject { ["channel"] = "whatsapp", ["recipient"] = "Daniel", ["text"] = "Hola" }
                        : operation == "browser.navigate"
                        ? new JsonObject { ["url"] = "https://www.bankofamerica.com" }
                        : new JsonObject { ["query"] = "Centro Box" },
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Cuál?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
        });

        await loop.RunAsync(words, Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonNode? observed = JsonNode.Parse((string)fake.Requests("turn.continue").Single()["observation"]!);
        Assert.Multiple(() =>
        {
            Assert.That((string?)observed?["status"], Is.EqualTo("rejected"));
            Assert.That((string?)observed?["error"], Is.EqualTo(code));
            Assert.That((string?)observed?["next"], Does.StartWith("nothing ran"));
        });
    }

    // NAV159: their «sí» to BAXY's own words that showed the site, as an answer or as a question, in the turn just before:
    // the navigation is not sent back as a site nobody named (it goes on to the holds as before).
    [TestCase("conversation", "Puedo abrirte meteored.cl, si quieres.", "dale", false)]
    [TestCase("clarify", "¿Abro la página de Meteored?", "sí", false)]
    [TestCase("clarify", "¿Abro Chrome?", "sí", true)]
    public async Task TheirYesToBaxysWordsThatShowedTheSiteIsNotSentBack(string kind, string said, string answer,
        bool sentBack)
    {
        using var fake = new FakeMind();
        var navigate = new JsonObject
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = "browser.navigate",
            ["arguments"] = new JsonObject { ["url"] = "https://www.meteored.cl" },
        };
        JsonObject first = kind == "clarify"
            ? new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = said }
            : new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = said };
        fake.Script(new JsonObject
        {
            ["replies"] = new JsonObject
            {
                ["turn.decide"] = new JsonArray(first, navigate),
                ["turn.continue"] = new JsonArray(
                    new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Vale." }),
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
        });

        await loop.RunAsync("quiero ver el pronóstico", Stopwatch.GetTimestamp(), CancellationToken.None);
        await loop.RunAsync(answer, Stopwatch.GetTimestamp(), CancellationToken.None);

        string? error = (string?)JsonNode.Parse(
            (string)fake.Requests("turn.continue")[0]["observation"]!)?["error"];
        Assert.That(error == "site_not_said", Is.EqualTo(sentBack), error);
    }

    // RVT19 E-B1 (RET4): the model asked «¿WhatsApp o Discord?», the person said no to both and the model sent anyway.
    // In normal mode the message reaches the person's «sí» with that channel (RET3); in Bypass nothing asks it, so a
    // channel only shown is not said: the message goes back to the model as in the base, and nothing reaches the engine.
    [TestCase(true)]
    [TestCase(false)]
    public async Task AChannelOnlyShownSendsNothingUnaskedInBypass(bool bypass)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Se lo mando por WhatsApp o por Discord?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
        });
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root,
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);
        try
        {
            await loop.RunAsync("dile a Nadia que llego tarde", Stopwatch.GetTimestamp(), CancellationToken.None);
            fake.Script(new JsonObject
            {
                ["reply"] = new JsonObject
                {
                    ["turn.decide"] = new JsonObject
                    {
                        ["type"] = "turn.result",
                        ["kind"] = "action",
                        ["operation"] = "message.send",
                        ["arguments"] = new JsonObject
                        {
                            ["channel"] = "whatsapp", ["recipient"] = "Nadia", ["text"] = "llego tarde",
                        },
                    },
                    ["turn.continue"] = new JsonObject
                    {
                        ["type"] = "turn.result",
                        ["kind"] = "clarify",
                        ["question"] = "¿Cuál?",
                    },
                },
            });
            await loop.RunAsync("no, déjalo, no lo mandes", Stopwatch.GetTimestamp(), CancellationToken.None);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
        }

        NativeTurnStep sent = steps.Single(static step => step.Operation == "message.send");
        string? error = (string?)JsonNode.Parse(sent.Observation)?["error"];
        // In normal mode it reaches the engine, whose RiskPolicy asks the «sí» with that channel (the fake engine answers
        // nothing); in Bypass it never leaves.
        Assert.That((error, sent.Sent), bypass
            ? Is.EqualTo(((string?)"channel_not_said", false))
            : Is.EqualTo(((string?)"engine_no_answer", true)));
    }

    // RVL2 A1 (RET5): after channel_not_said the model called message.send again exactly as before, in the same turn, as
    // the next told it to. In normal mode that second call reaches the engine, whose RiskPolicy asks the «sí» with that
    // channel; in Bypass nothing asks it, so it goes back to the model like the first one and nothing reaches the engine,
    // and the next does not promise that the person is asked.
    [TestCase(true)]
    [TestCase(false)]
    public async Task AMessageCalledAgainInTheTurnItWasHeldInSendsNothingUnaskedInBypass(bool bypass)
    {
        using var fake = new FakeMind();
        var send = new JsonObject
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = "message.send",
            ["arguments"] = new JsonObject { ["channel"] = "whatsapp", ["recipient"] = "Nadia", ["text"] = "llego tarde" },
        };
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject { ["turn.decide"] = send.DeepClone() },
            ["replies"] = new JsonObject
            {
                ["turn.continue"] = new JsonArray(send.DeepClone(), new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Por qué canal?",
                }),
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
        });
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root,
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);
        try
        {
            await loop.RunAsync("dile a Nadia que llego tarde", Stopwatch.GetTimestamp(), CancellationToken.None);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
        }

        NativeTurnStep[] sends = [.. steps.Where(static step => step.Operation == "message.send")];
        JsonNode? first = JsonNode.Parse(sends[0].Observation);
        Assert.Multiple(() =>
        {
            Assert.That(sends, Has.Length.EqualTo(2));
            Assert.That(((string?)first?["error"], sends[0].Sent), Is.EqualTo(((string?)"channel_not_said", false)));
            Assert.That((string?)first?["next"],
                bypass ? Does.Not.Contain("asked") : Does.Contain("they are asked before it goes"));
            Assert.That(((string?)JsonNode.Parse(sends[1].Observation)?["error"], sends[1].Sent), bypass
                ? Is.EqualTo(((string?)"channel_not_said", false))
                : Is.EqualTo(((string?)"engine_no_answer", true)));
        });
    }

    // RVL2 A2 (RET5): in Bypass a channel held in the turn that ended with the model's question went in the turn right
    // after it whatever the question showed: «¿Por qué canal se lo mando?» → «déjalo, no lo mandes» → message.send by that
    // channel, a channel the person neither said nor saw, sent with no «sí». It goes only when the question showed it
    // («¿Se lo mando por WhatsApp?» → «sí»).
    [TestCase("¿Por qué canal se lo mando?", "déjalo, no lo mandes", "channel_not_said", false)]
    [TestCase("¿Se lo mando por WhatsApp?", "sí", "engine_no_answer", true)]
    public async Task InBypassAChannelHeldGoesTheTurnAfterOnlyWhenTheQuestionShowedIt(string question, string answer,
        string error, bool sent)
    {
        using var fake = new FakeMind();
        var send = new JsonObject
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = "message.send",
            ["arguments"] = new JsonObject { ["channel"] = "whatsapp", ["recipient"] = "Nadia", ["text"] = "llego tarde" },
        };
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject { ["turn.decide"] = send.DeepClone() },
            ["replies"] = new JsonObject
            {
                ["turn.continue"] = new JsonArray(
                    new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = question },
                    new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Vale." }),
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
        });
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Bypass);
        try
        {
            await loop.RunAsync("dile a Nadia que llego tarde", Stopwatch.GetTimestamp(), CancellationToken.None);
            await loop.RunAsync(answer, Stopwatch.GetTimestamp(), CancellationToken.None);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
        }

        NativeTurnStep[] sends = [.. steps.Where(static step => step.Operation == "message.send")];
        Assert.Multiple(() =>
        {
            Assert.That(sends, Has.Length.EqualTo(2));
            Assert.That((string?)JsonNode.Parse(sends[0].Observation)?["error"], Is.EqualTo("channel_not_said"));
            Assert.That(((string?)JsonNode.Parse(sends[1].Observation)?["error"], sends[1].Sent),
                Is.EqualTo(((string?)error, sent)));
        });
    }

    // RVL9 A2 (I165): in Bypass, with the channel held in the turn before, a question that showed two channels (or one
    // inside a negation or a quoted text) let the held channel go with no «sí»: RVT19 E-B1's probes N1-N3 again, through the
    // turn after a hold. Only the one channel of a yes-or-no question goes, when the answer names no other catalog channel.
    [TestCase("whatsapp", "¿Se lo mando por WhatsApp o por Discord?", "no, déjalo, no lo mandes", "channel_not_said", false)]
    [TestCase("discord", "No encuentro a Nadia ni en WhatsApp ni en Discord. ¿La busco con otro nombre?", "sí, búscala",
        "channel_not_said", false)]
    [TestCase("discord", "¿Le mando a Nadia «nos vemos en Discord» por WhatsApp?", "sí", "channel_not_said", false)]
    [TestCase("whatsapp", "¿Se lo mando por WhatsApp?", "sí", "engine_no_answer", true)]
    public async Task InBypassAHeldChannelGoesTheTurnAfterOnlyAsTheOneChannelAYesOrNoQuestionShowed(string channel,
        string question, string answer, string error, bool sent)
    {
        var send = new JsonObject
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = "message.send",
            ["arguments"] = new JsonObject { ["channel"] = channel, ["recipient"] = "Nadia", ["text"] = "llego tarde" },
        };
        NativeTurnStep[] sends = await BypassTwoTurnsAsync(
            new JsonArray(send.DeepClone()),
            new JsonArray(
                new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = question },
                new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Vale." }),
            answer);

        Assert.That(sends, Has.Length.EqualTo(2));
        Assert.That(((string?)JsonNode.Parse(sends[0].Observation)?["error"], (string?)JsonNode.Parse(sends[1].Observation)?["error"],
            sends[1].Sent), Is.EqualTo(((string?)"channel_not_said", (string?)error, sent)));
    }

    // RVL9 A1 (I165): in Bypass a draft let the held channel through the turn after a question that showed none, and wrote
    // it down as said; the message.send by it that followed then went with no «sí», by a channel the person neither said
    // nor saw. «¿Por qué canal se lo mando?» → «déjalo, no lo mandes» → message.draft, then message.send: both held.
    [Test]
    public async Task InBypassADraftDoesNotMakeAHeldChannelSaidForTheMessageAfterIt()
    {
        var send = new JsonObject
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = "message.send",
            ["arguments"] = new JsonObject { ["channel"] = "whatsapp", ["recipient"] = "Nadia", ["text"] = "llego tarde" },
        };
        var draft = send.DeepClone().AsObject();
        draft["operation"] = "message.draft";
        NativeTurnStep[] steps = await BypassTwoTurnsAsync(
            new JsonArray(send.DeepClone(), draft),
            new JsonArray(
                new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = "¿Por qué canal se lo mando?" },
                send.DeepClone(),
                new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Vale." }),
            "déjalo, no lo mandes", "message.draft", "message.send");

        Assert.That(steps.Select(static step => step.Operation), Is.EqualTo(new[] { "message.send", "message.draft", "message.send" }));
        Assert.That(steps.Select(static step => ((string?)JsonNode.Parse(step.Observation)?["error"], step.Sent)),
            Is.All.EqualTo(((string?)"channel_not_said", false)));
    }

    // Two turns in Bypass with the fake mind: «dile a Nadia que llego tarde», then the answer; the steps of those operations.
    private static async Task<NativeTurnStep[]> BypassTwoTurnsAsync(JsonArray decide, JsonArray @continue, string answer,
        params string[] operations)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["replies"] = new JsonObject { ["turn.decide"] = decide, ["turn.continue"] = @continue },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
        });
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Bypass);
        try
        {
            await loop.RunAsync("dile a Nadia que llego tarde", Stopwatch.GetTimestamp(), CancellationToken.None);
            await loop.RunAsync(answer, Stopwatch.GetTimestamp(), CancellationToken.None);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
        }

        string[] wanted = operations.Length > 0 ? operations : ["message.send"];
        return [.. steps.Where(step => wanted.Contains(step.Operation))];
    }

    // RVL9 A1, A2 (RET6): the whole turn, by the real path, after a message held in turn 1 and the model's question that
    // ends it. In Bypass nothing asks the «sí», so nothing goes in turn 2 (neither a draft, which marked the channel said
    // and let a message go after it, nor a message) by a channel the question did not show alone; two channels shown,
    // one inside a quotation or a negation, are only shown. In normal mode the «sí» is asked with the channel, as before,
    // for a message; I166 (RVL15 A1): a draft asks nothing in normal mode either, so it is held as in Bypass, and the
    // message after it in that turn is held once too (the draft's hold is the turn's refusal).
    // A second-turn call is «draft:<channel>» or «send:<channel>»; the result «held» is channel_not_said.
    [TestCase(true, "whatsapp", "¿Por qué canal se lo mando?", "déjalo, no lo mandes", "draft:whatsapp,send:whatsapp",
        "held,held")]
    [TestCase(true, "whatsapp", "¿Se lo mando por WhatsApp o por Discord?", "no, déjalo, no lo mandes", "send:whatsapp", "held")]
    [TestCase(true, "discord", "No encuentro a Nadia ni en WhatsApp ni en Discord. ¿La busco con otro nombre?", "sí, búscala",
        "send:discord", "held")]
    [TestCase(true, "discord", "¿Le mando a Nadia «nos vemos en Discord» por WhatsApp?", "sí", "send:discord", "held")]
    [TestCase(true, "whatsapp", "¿Se lo mando por WhatsApp?", "sí", "draft:whatsapp,send:whatsapp", "went,went")]
    [TestCase(false, "whatsapp", "¿Por qué canal se lo mando?", "déjalo, no lo mandes", "draft:whatsapp,send:whatsapp",
        "held,held")]
    [TestCase(false, "whatsapp", "¿Por qué canal se lo mando?", "por ahí mismo", "send:whatsapp", "went")]
    [TestCase(false, "whatsapp", "¿Se lo mando por WhatsApp?", "sí", "draft:whatsapp", "went")]
    [TestCase(false, "discord", "¿Le mando a Nadia «nos vemos en Discord» por WhatsApp?", "sí", "send:discord", "went")]
    public async Task InBypassNothingGoesTheTurnAfterAQuestionByAChannelOnlyShownOrNeverShown(bool bypass, string heldChannel,
        string question, string answer, string calls, string expected)
    {
        using var fake = new FakeMind();
        JsonObject Call(string spec)
        {
            string[] part = spec.Split(':');
            return new JsonObject
            {
                ["type"] = "turn.result",
                ["kind"] = "action",
                ["operation"] = part[0] == "draft" ? "message.draft" : "message.send",
                ["arguments"] = new JsonObject { ["channel"] = part[1], ["recipient"] = "Nadia", ["text"] = "llego tarde" },
            };
        }

        string[] second = calls.Split(',');
        var continuing = new JsonArray(new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = question });
        foreach (string call in second.Skip(1))
        {
            continuing.Add(Call(call));
        }

        continuing.Add(new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Vale." });
        fake.Script(new JsonObject
        {
            ["replies"] = new JsonObject
            {
                ["turn.decide"] = new JsonArray(Call("send:" + heldChannel), Call(second[0])),
                ["turn.continue"] = continuing,
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
        });
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root,
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);
        try
        {
            await loop.RunAsync("dile a Nadia que llego tarde", Stopwatch.GetTimestamp(), CancellationToken.None);
            await loop.RunAsync(answer, Stopwatch.GetTimestamp(), CancellationToken.None);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
        }

        NativeTurnStep[] later = [.. steps.Skip(1)];
        Assert.That(steps[0].Operation, Is.EqualTo("message.send"));
        Assert.That((string?)JsonNode.Parse(steps[0].Observation)?["error"], Is.EqualTo("channel_not_said"));
        Assert.That(later, Has.Length.EqualTo(second.Length));
        Assert.That(string.Join(',', later.Select(static step =>
                (string?)JsonNode.Parse(step.Observation)?["error"] == "channel_not_said" ? "held" : "went")),
            Is.EqualTo(expected));
        // Nothing reached a person in Bypass: no message was sent by the engine in the cases that hold.
        Assert.That(later.Count(static step => step.Operation == "message.send" && step.Sent), Is.EqualTo(
            expected.Split(',').Where((result, index) => result == "went" && second[index].StartsWith("send", StringComparison.Ordinal))
                .Count()));
    }

    // RVL16 A2 (I167): normal mode, the whole turn by the real path. «¿Por qué canal se lo mando?» → «déjalo» → the model
    // sends by WhatsApp and the message waits on the card for their «sí» (it names a channel, but no one said it) → their
    // «no» → the model drafts by WhatsApp in the same turn. The card was not the person's saying the channel: the draft
    // is held (channel_not_said), as it is after a «no» in any other way; before, the card marked WhatsApp as said and the
    // draft was written in their client after two refusals.
    [Test]
    public async Task InNormalModeADraftAfterTheirNoToTheCardOfTheMessageIsHeld()
    {
        using var fake = new FakeMind();
        static JsonObject Call(string operation) => new()
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = operation,
            ["arguments"] = new JsonObject { ["channel"] = "whatsapp", ["recipient"] = "Nadia", ["text"] = "llego tarde" },
        };

        JsonObject Clarify(string question) => new() { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = question };
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject { ["turn.decide"] = Call("message.send"), ["turn.continue"] = Clarify("¿Por qué canal se lo mando?") },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        // The kernel's card: a message that reaches a person is challenged until the «sí» brings the token back; a draft
        // is written (a stand-in for the engine, which is not here).
        const string Token = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        core.AnswersForTests = (prepared, token) => prepared.OperationName == "message.send" && token is null
            ? new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Pending, "{\"status\":\"pending\"}", false, false,
                JsonDocument.Parse("{\"version\":" + ConfirmationChallengeContract.CurrentVersion + ",\"token\":\""
                    + Token + "\",\"expiresAtUtc\":\"" + DateTimeOffset.UtcNow.AddMinutes(2).ToString("O",
                        System.Globalization.CultureInfo.InvariantCulture)
                    + "\",\"reconciliationRequired\":false}").RootElement.Clone(),
                ConfirmationChallengeContract.RequiredErrorCode)
            : new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("dile a Nadia que llego tarde", Stopwatch.GetTimestamp(), CancellationToken.None);
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject { ["turn.decide"] = Call("message.send"), ["turn.continue"] = Clarify("¿Se lo mando?") },
        });
        await loop.RunAsync("déjalo", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That(loop.HasPendingConfirmation, Is.True);

        // Their «no» to the card: the mind answers it (confirm_pending), then the model drafts by the same channel.
        int continued = fake.Seen.Count(static type => type == "turn.continue");
        JsonArray after = [];
        for (int filler = 0; filler < continued; filler++)
        {
            after.Add(Clarify("-"));
        }

        after.Add(Call("message.draft"));
        after.Add(new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Vale." });
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = MindStep.ConfirmationAnswer,
                    ["arguments"] = new JsonObject { ["answer"] = "no" },
                },
            },
            ["replies"] = new JsonObject { ["turn.continue"] = after },
        });
        await loop.RunAsync("no", Stopwatch.GetTimestamp(), CancellationToken.None);

        NativeTurnStep draft = steps.Last();
        Assert.Multiple(() =>
        {
            Assert.That(steps[0].Operation, Is.EqualTo("message.send"));
            Assert.That((string?)JsonNode.Parse(steps[0].Observation)?["error"], Is.EqualTo("channel_not_said"));
            Assert.That(steps[1].Status, Is.EqualTo(OperationStatuses.Pending));
            Assert.That(steps.Any(static step => step.Observation.Contains("declined_by_person", StringComparison.Ordinal)), Is.True);
            Assert.That(draft.Operation, Is.EqualTo("message.draft"));
            Assert.That((string?)JsonNode.Parse(draft.Observation)?["error"], Is.EqualTo("channel_not_said"));
        });
    }

    // PROC1 (LIMITES fila 6, RET2 A2): the ear wrote a name with other first letters; the model searched it as it is
    // spelled, it went back once (query_not_said). PROC1 held the same call made again for the person's «sí»; CONF1 4
    // (AUDITORIA_CONF1 fila 4: buscar va directo): made again, it runs, with no card.
    [Test]
    public async Task ASearchTheyDidNotSayMadeAgainRuns()
    {
        using var fake = new FakeMind();
        JsonObject Calls() => new()
        {
            ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "media.play.youtube",
            ["arguments"] = new JsonObject { ["query"] = "Quelentaro" },
        };
        fake.Script(new JsonObject
        {
            ["replies"] = new JsonObject
            {
                ["turn.decide"] = new JsonArray(Calls()),
                ["turn.continue"] = new JsonArray(Calls(), Reply("Puse Quelentaro.")),
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            sent.Add(prepared.OperationName + " " + prepared.Arguments.GetRawText());
            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        var steps = new List<NativeTurnStep>();
        var asked = new List<NativeTurnConfirmation>();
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
            StepCompleted = steps.Add,
            ConfirmationAsked = asked.Add,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("pon algo de Jelentaro", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(steps[0].Status, Is.EqualTo("rejected"));
            Assert.That((string?)JsonNode.Parse(steps[0].Observation)?["error"], Is.EqualTo("query_not_said"));
            Assert.That(asked, Is.Empty);
            Assert.That(sent, Has.Count.EqualTo(1));
            Assert.That(sent[0], Does.StartWith("media.play.youtube ").And.Contain("\"query\":\"Quelentaro\""));
            Assert.That(loop.HasPendingConfirmation, Is.False);
        });
    }

    // Banco de uso 2026-11-03 (U40, R13): asked to write in a chat open in another application, named by its window's
    // title, the model sent by a messaging channel, was refused and asked «¿por cuál canal?». The refusal carries the
    // facts: the channels the call reaches, and the open window whose title the person's words name. Banco uso-cf8d (U40,
    // R13): with those facts after a next that said «ask them by which channel», the model still asked it; the next says
    // the calls that reach that window, its process filled in, in place of the question.
    [Test]
    public async Task AMessageByAChannelNotSaidSaysTheChannelsAndTheWindowThePersonNamed()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "message.send",
                    ["arguments"] = new JsonObject
                    {
                        ["channel"] = "whatsapp", ["recipient"] = "Sala Turquesa", ["text"] = "Llego en diez minutos",
                    },
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Cuál?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            Windows = static () => [("Sala Turquesa - Charlina", "charlina"), ("Notas de cocina", "notas")],
        });

        await loop.RunAsync("en la sala turquesa que tengo abierta, envía: llego en diez minutos", Stopwatch.GetTimestamp(),
            CancellationToken.None);

        JsonNode? observed = JsonNode.Parse((string)fake.Requests("turn.continue").Single()["observation"]!);
        string next = (string?)observed?["next"] ?? string.Empty;
        const string Reach = "input_visible_controls {\"application\":\"charlina\"}";
        Assert.Multiple(() =>
        {
            Assert.That((string?)observed?["error"], Is.EqualTo("channel_not_said"));
            Assert.That(observed?["channels"]?.AsArray().Select(static channel => (string?)channel),
                Is.EqualTo(new[] { "discord", "whatsapp" }));
            Assert.That(observed?["namedWindows"]?.ToJsonString(),
                Is.EqualTo("[{\"title\":\"Sala Turquesa - Charlina\",\"process\":\"charlina\"}]"));
            Assert.That(next, Does.StartWith("nothing ran").And.Contain(Reach)
                .And.Contain("input_visible_click").And.Contain("input_text_type").And.Not.Contain("ask them by which"));
        });
    }

    // Banco de uso 2026-11-03 (R11): «Manda al Grupo de prueba el mensaje: hoy llego tarde.» with «Chat de prueba» open,
    // whose list has «Grupo de prueba» and «Sala de prueba»: no title is named, the model asked the channel. The refusal
    // now carries that window with the row named (and no other row: the reader is given the comparison, and the fake
    // reader here applies it to every row it has), and the next says the call that reaches it.
    [Test]
    public async Task AMessageByAChannelNotSaidSaysTheWindowWhoseRowThePersonNamed()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "message.send",
                    ["arguments"] = new JsonObject
                    {
                        ["channel"] = "whatsapp", ["recipient"] = "Grupo de prueba", ["text"] = "hoy llego tarde.",
                    },
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Cuál?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        string[] offered = [];
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            Windows = static () => [("Chat de prueba", "ChatPrueba"), ("Notas de cocina", "notas")],
            Rows = (named, _) =>
            {
                VisibleRow[] all =
                [
                    new("Chat de prueba", "ChatPrueba", "Grupo de prueba"),
                    new("Chat de prueba", "ChatPrueba", "Sala de prueba"),
                    new("Notas de cocina", "notas", "Receta del lunes"),
                ];
                offered = [.. all.Where(row => named(row.Name)).Select(static row => row.Name)];
                return new RowsRead([.. all.Where(row => named(row.Name))], []);
            },
        });

        await loop.RunAsync("Manda al Grupo de prueba el mensaje: hoy llego tarde.", Stopwatch.GetTimestamp(),
            CancellationToken.None);

        JsonNode? observed = JsonNode.Parse((string)fake.Requests("turn.continue").Single()["observation"]!);
        Assert.Multiple(() =>
        {
            Assert.That(offered, Is.EqualTo(new[] { "Grupo de prueba" }));
            Assert.That((string?)observed?["error"], Is.EqualTo("channel_not_said"));
            Assert.That(observed?["namedWindows"]?.ToJsonString(), Is.EqualTo(
                "[{\"title\":\"Chat de prueba\",\"process\":\"ChatPrueba\",\"rows\":[\"Grupo de prueba\"]}]"));
            // Encargo 45 (banco ab-93-ce, R11): told only the call with the row beside it, the model asked «¿Por WhatsApp
            // o por Discord?» (2 of 2). The next says what their words name, the row to click and the text to write.
            Assert.That((string?)observed?["next"], Does.StartWith(
                "nothing ran: the person's words name «Grupo de prueba», a row of the open window of ChatPrueba (in "
                + "namedWindows), and no "
                + "channel: input_visible_controls {\"application\":\"ChatPrueba\"} reads it, then input_visible_click on "
                + "its row «Grupo de prueba» in what it shows and input_text_type with the index of its field write "
                + "\"hoy llego tarde.\" in it"));
        });
    }

    // VROW1 (HANG1): the same message with the chat application's window not answering the read of its rows in time
    // (VisibleRows): the refusal says that program's lists were not read, so whether the row is named there is not known,
    // never that no window is named.
    [Test]
    public async Task AMessageByAChannelNotSaidSaysWhichProgramsListsWereNotReadInTime()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "message.send",
                    ["arguments"] = new JsonObject
                    {
                        ["channel"] = "whatsapp", ["recipient"] = "Grupo de prueba", ["text"] = "hoy llego tarde.",
                    },
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Cuál?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            Windows = static () => [("Chat de prueba", "ChatPrueba"), ("Notas de cocina", "notas")],
            Rows = static (_, _) => new RowsRead([], ["ChatPrueba"]),
        });

        await loop.RunAsync("Manda al Grupo de prueba el mensaje: hoy llego tarde.", Stopwatch.GetTimestamp(),
            CancellationToken.None);

        JsonNode? observed = JsonNode.Parse((string)fake.Requests("turn.continue").Single()["observation"]!);
        Assert.Multiple(() =>
        {
            Assert.That((string?)observed?["error"], Is.EqualTo("channel_not_said"));
            Assert.That(observed?["namedWindows"], Is.Null);
            Assert.That(observed?["rowsNotRead"]?.ToJsonString(), Is.EqualTo("[\"ChatPrueba\"]"));
            Assert.That((string?)observed?["rowsNotReadNote"], Does.Contain("were not read in time")
                .And.Contain("is not known"));
        });
    }

    // Banco de uso 2026-11-03 (S05): «en la llamada del chat de prueba quítame el sonido» ran the chat client's deafen
    // (its only client filled in by the mind) with that chat open, and the model said the client was not open. The call
    // goes back before it runs, with the window named and the call that reaches it first.
    [Test]
    public async Task AClientCallWithAnotherApplicationsWindowNamedGoesBackWithThatWindow()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "client.deafen.set",
                    ["arguments"] = new JsonObject { ["client"] = "discord", ["deafened"] = true },
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Cuál?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            Windows = static () => [("Charla Norte", "CharlaNorte"), ("Notas de cocina", "notas")],
        });

        await loop.RunAsync("en la llamada de charla norte deja de que yo oiga, pero que me oigan",
            Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonNode? observed = JsonNode.Parse((string)fake.Requests("turn.continue").Single()["observation"]!);
        Assert.Multiple(() =>
        {
            Assert.That((string?)observed?["status"], Is.EqualTo("rejected"));
            Assert.That((string?)observed?["error"], Is.EqualTo("application_not_said"));
            Assert.That(observed?["namedWindows"]?.ToJsonString(),
                Is.EqualTo("[{\"title\":\"Charla Norte\",\"process\":\"CharlaNorte\"}]"));
            Assert.That((string?)observed?["next"],
                Does.StartWith("input_visible_controls {\"application\":\"CharlaNorte\"} reads"));
        });
    }

    // Banco de uso 2026-11-03 (S07): a read of something else than the window the person named, failed, carries that
    // window and the call that reaches it.
    [Test]
    public async Task AFailedCallOffTheWindowNamedCarriesThatWindow()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "clipboard.read.text",
                    ["arguments"] = new JsonObject(),
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Cuál?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            Windows = static () => [("Billetera Sur", "BilleteraSur"), ("Notas de cocina", "notas")],
        });

        await loop.RunAsync("¿qué saldo sale en billetera sur?", Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonNode? observed = JsonNode.Parse((string)fake.Requests("turn.continue").Single()["observation"]!);
        Assert.Multiple(() =>
        {
            Assert.That((string?)observed?["status"], Is.EqualTo("failed"));
            Assert.That(observed?["namedWindows"]?.ToJsonString(),
                Is.EqualTo("[{\"title\":\"Billetera Sur\",\"process\":\"BilleteraSur\"}]"));
            Assert.That((string?)observed?["next"],
                Does.StartWith("input_visible_controls {\"application\":\"BilleteraSur\"} reads"));
        });
    }

    [Test]
    public void TheClipboardsReadIsASourceWithoutSayingSoInItsReceipt()
    {
        Assert.Multiple(() =>
        {
            Assert.That(NativeTurnLoop.SourceOf(new JsonObject { ["text"] = "x" }, "clipboard.read.text"), Is.EqualTo("clipboard"));
            Assert.That(NativeTurnLoop.SourceOf(new JsonObject { ["readFrom"] = "Outlook" }, "email.latest.read"), Is.EqualTo("Outlook"));
            Assert.That(NativeTurnLoop.SourceOf(new JsonObject { ["source"] = "web" }, "web.search"), Is.Null);
        });
    }

    // Banco de uso 05-11 (S07): what a privacy-sensitive read holds does not come with a first call the person's words do not
    // ask for; the rest of the receipt does. Controls: a read of another risk, and one with no «text» (a mail's «body» is what
    // encargo 65 reads on).
    [TestCase("clipboard.read.text", "text", true)]
    [TestCase("system.time", "text", false)]
    [TestCase("clipboard.read.text", "body", false)]
    public void AnUnaskedReadGivesNoTextWithItsFirstCall(string operation, string key, bool withheld)
    {
        var facts = new JsonObject
        {
            ["next"] = "input_visible_controls reads them",
            ["observed"] = new JsonObject { [key] = "contenido", ["secretLike"] = "x", ["characterCount"] = 9, ["readFrom"] = "clipboard" },
        };

        NativeTurnLoop.WithholdUnaskedText(facts, operation);

        Assert.Multiple(() =>
        {
            Assert.That(facts["observed"]?[key] is null, Is.EqualTo(withheld));
            Assert.That(facts["observed"]?["secretLike"] is null, Is.EqualTo(withheld));
            Assert.That(facts["observed"]?["characterCount"]?.GetValue<int>(), Is.EqualTo(9));
            Assert.That((string?)facts["next"], withheld
                ? Does.StartWith("input_visible_controls reads them").And.EndWith("call it again")
                : Is.EqualTo("input_visible_controls reads them"));
        });
    }

    // Banco de uso 05-11 (U06): «abre YouTube y búscame…» failed in BAXY's own browser, a tab of the person's Opera had
    // YouTube in its title, and the next led with the call to that window: the model went there and pressed two links in
    // their browser, with their accounts. Nobody had asked for it. A call that acts, failed, says what is there and leaves
    // the asking to the model; a read keeps its way to the tab (encargo 65), and so does a person who said the browser.
    [TestCase("media.play.youtube", "abre YouTube y búscame un video de pan", true, TestName = "an act, the site named: asks first")]
    [TestCase("clipboard.read.text", "qué tengo en YouTube", false, TestName = "a read: the way to the tab stays")]
    [TestCase("media.play.youtube", "en mi Opera abre YouTube y búscame un video de pan", false, TestName = "an act, the browser named: the way stays")]
    public async Task AFailedActOffABrowsersTabLeavesTheAskingToTheModel(string operation, string words, bool asksFirst)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = operation,
                    ["arguments"] = operation == "media.play.youtube" ? new JsonObject { ["query"] = "pan" } : new JsonObject(),
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Cuál?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            Windows = static () => [("Bandeja compartida - Opera", "opera"), ("Notas de cocina", "notas")],
            Rows = static (_, tab) => new RowsRead(
            [
                .. new VisibleRow[]
                {
                    new("Bandeja compartida - Opera", "opera", "Bandeja compartida", Tab: true, Shown: true),
                    new("Bandeja compartida - Opera", "opera", "Mis videos - YouTube", Tab: true),
                }.Where(row => tab(row.Name)),
            ], []),
        });

        await loop.RunAsync(words, Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonNode? observed = JsonNode.Parse((string)fake.Requests("turn.continue").Single()["observation"]!);
        string? next = (string?)observed?["next"];
        Assert.Multiple(() =>
        {
            Assert.That((string?)observed?["status"], Is.EqualTo("failed"));
            Assert.That(next, asksFirst
                ? Does.StartWith("this call failed").And.Contain("«Mis videos - YouTube»")
                    .And.Contain("ask").And.Contain("input_visible_controls {\"application\":\"opera\"}")
                : Does.StartWith("input_visible_controls {\"application\":\"opera\"}"));
            Assert.That(observed?["namedWindows"], Is.Not.Null);
        });
    }

    // Encargo 65 (cosecha F2, uso real 03-11): a request for the newest mail of one sender in a webmail open in a tab of
    // the person's browser ran email.latest.read, completed with Outlook's newest mail, and the model said there was no
    // mail from that sender. The turn's first call, completed, whose result names the application it read (readFrom),
    // carries the tab the person's words name and the call that reaches it; a later call, or a source shown by the
    // window named, carries nothing; another receipt's «source» (a search's kind) is not weighed. (assistant.status
    // stands in for any read here: the App reads it itself.)
    [TestCase("Outlook", true)]
    [TestCase("Opera", false)]
    public async Task ACompletedReadOfAnotherApplicationCarriesTheTabThePersonNamed(string source, bool carried)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "assistant.status",
                    ["arguments"] = new JsonObject { ["scope"] = "model" },
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Cuál?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            Windows = static () => [("Runpod Billing - Opera", "opera"), ("Notas de cocina", "notas")],
            Rows = static (_, tab) => new RowsRead(
            [
                .. new VisibleRow[]
                {
                    new("Runpod Billing - Opera", "opera", "Runpod Billing", Tab: true, Shown: true),
                    new("Runpod Billing - Opera", "opera", "Recibidos (3) - ana@ejemplo.test - Gmail", Tab: true),
                }.Where(row => tab(row.Name)),
            ], []),
            OwnReading = (_, _) => Task.FromResult(Baxy.Kernel.Operations.OperationOutcome.Success(System.Text.Json.JsonDocument.Parse(
                "{\"sender\":\"avisos@ejemplo.test\",\"source\":\"web\",\"readFrom\":\"" + source + "\"}")
                .RootElement.Clone())),
        });

        await loop.RunAsync("abre en el Gmail lo último que me mandó Codeberg", Stopwatch.GetTimestamp(),
            CancellationToken.None);

        JsonNode? observed = JsonNode.Parse((string)fake.Requests("turn.continue").Single()["observation"]!);
        Assert.Multiple(() =>
        {
            Assert.That((string?)observed?["status"], Is.EqualTo("completed"));
            Assert.That((string?)observed?["observed"]?["sender"], Is.EqualTo("avisos@ejemplo.test"));
            if (carried)
            {
                Assert.That(observed?["namedWindows"]?.ToJsonString(), Is.EqualTo(
                    "[{\"title\":\"Runpod Billing - Opera\",\"process\":\"opera\",\"tabs\":[{\"title\":\"Recibidos (3) - "
                    + "ana@ejemplo.test - Gmail\",\"shown\":false}]}]"));
                Assert.That((string?)observed?["next"], Does.StartWith("input_visible_controls {\"application\":\"opera\"} "
                    + "(its tab «Recibidos (3) - ana@ejemplo.test - Gmail», not the one shown: input_visible_click on it "
                    + "in what it shows) reads").And.EndWith("this result is of Outlook alone, not of them"));
            }
            else
            {
                Assert.That(observed?["namedWindows"], Is.Null);
                Assert.That(observed?["next"], Is.Null);
            }
        });
    }

    // A failure that says where it looked needs no window to go and look at (file.open of a missing file, with a window
    // titled as the folder named). A failure that does not say it still gets the named window's next (S07).
    [TestCase("""{"status":"failed","error":"file_not_found","observed":{"name":"x.txt","searchedFolders":["desktop"]}}""", true)]
    [TestCase("""{"status":"failed","error":"known_file_not_found","observed":{"searchedFolders":[],"walked":false}}""", true)]
    [TestCase("""{"status":"failed","error":"clipboard_empty","observed":{"version":1}}""", false)]
    [TestCase("""{"status":"failed","error":"clipboard_empty"}""", false)]
    public void AFailureSaysWhereItLookedOnlyWithItsFolders(string observation, bool says)
    {
        Assert.That(NativeTurnLoop.SaysWhereItLooked(JsonNode.Parse(observation)!.AsObject()), Is.EqualTo(says));
    }

    // Auditoría de la App (2026-10-23): the owner's switches are read again when the call is approved; one switched off
    // while it waited does not run it, by the button as by voice.
    [TestCase(true)]
    [TestCase(false)]
    public async Task AnApprovalAfterTheOwnerSwitchedTheCallOffDoesNotRunIt(bool button)
    {
        using var fake = new FakeMind();
        fake.Script(HeldFetch());
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var steps = new List<NativeTurnStep>();
        var outcomes = new List<string>();
        string? switchedOff = null;
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            ConfirmationResolved = outcomes.Add,
            Refuse = (operation, _) => operation == "web.fetch" ? switchedOff : null,
        });
        await loop.RunAsync("lee la página", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That(loop.HasPendingConfirmation, Is.True);

        switchedOff = "web_disabled_by_owner";
        var approval = new JsonObject
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = "confirmation.answer",
            ["arguments"] = new JsonObject { ["answer"] = "yes" },
        };
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                [button ? "turn.confirm" : "turn.decide"] = approval,
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "La búsqueda web está apagada.",
                },
            },
        });
        if (button)
        {
            await loop.AnswerConfirmationAsync(true, "Sí", Stopwatch.GetTimestamp(), CancellationToken.None);
        }
        else
        {
            await loop.RunAsync("sí", Stopwatch.GetTimestamp(), CancellationToken.None);
        }

        NativeTurnStep last = steps[^1];
        Assert.Multiple(() =>
        {
            Assert.That((last.Operation, last.Status, last.Sent), Is.EqualTo(("web.fetch", "rejected", false)));
            Assert.That((string?)JsonNode.Parse(last.Observation)?["error"], Is.EqualTo("web_disabled_by_owner"));
            Assert.That(loop.HasPendingConfirmation, Is.False);
            Assert.That(outcomes, Is.EqualTo(new[] { "dropped" }));
        });
    }

    // Uso real 2026-11-02: the step of a call the person said «sí» to says it was asked (the view's Bypass line read
    // the mode only, and called a confirmed send «sin preguntar»); the model's own call is not.
    [TestCase(true)]
    [TestCase(false)]
    public async Task TheStepOfAnApprovedCallSaysItWasAsked(bool button)
    {
        using var fake = new FakeMind();
        fake.Script(HeldFetch());
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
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
            StepCompleted = steps.Add,
        });
        await loop.RunAsync("lee la página", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That(steps.Single().Asked, Is.False, "held, not run");

        var approval = new JsonObject
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = "confirmation.answer",
            ["arguments"] = new JsonObject { ["answer"] = "yes" },
        };
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                [button ? "turn.confirm" : "turn.decide"] = approval,
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "No sé si se abrió.",
                },
            },
        });
        if (button)
            await loop.AnswerConfirmationAsync(true, "Sí", Stopwatch.GetTimestamp(), CancellationToken.None);
        else
            await loop.RunAsync("sí", Stopwatch.GetTimestamp(), CancellationToken.None);

        NativeTurnStep ran = steps.Last(step => step.Operation == "web.fetch");
        Assert.Multiple(() =>
        {
            Assert.That((ran.Sent, ran.Asked), Is.EqualTo((true, true)));
            Assert.That((string?)JsonNode.Parse(ran.Observation)?["error"], Is.EqualTo("engine_no_answer"));
        });
    }

    // SIS3 (F1 of REV10; SIS2: «puede ser», «I guess?», «sí, pero mañana» turned brakes on in 10 of 40, because TPV2 took
    // the model making the waiting call again as their yes): whether the person's words are their yes is the mind's to
    // read (Mind._their_answer), and it answers with confirm_pending. The waiting call made again after they spoke is a
    // new call: the waiting one is dropped and the new one is held again for its own «sí», in every mode.
    [TestCase("diario", true)]
    [TestCase("diario", false)]
    [TestCase("avanzado", false)]
    public async Task TheWaitingCallMadeAgainAfterThePersonSpokeIsNotTheirYesAndWaitsAgain(string profile, bool bypass)
    {
        using var fake = new FakeMind();
        fake.Script(SetsProfile("diario", "Tu perfil no tiene memoria. ¿Paso al perfil Diario?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var outcomes = new List<string>();
        NativeTurnLoop loop = BrakeLoop(mind, core, steps, outcomes);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);
        await loop.RunAsync("Recuerda que mi gata se llama Mora", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That((steps.Single().Status, loop.HasPendingConfirmation), Is.EqualTo(("needs_confirmation", true)));

        fake.Script(SetsProfile(profile, "¿Paso al perfil Diario?"));
        await loop.RunAsync("puede ser", Stopwatch.GetTimestamp(), CancellationToken.None);

        NativeTurnStep last = steps[^1];
        Assert.Multiple(() =>
        {
            Assert.That(last.Operation, Is.EqualTo(OwnBrakes.Operation));
            Assert.That((last.Sent, last.Asked), Is.EqualTo((false, false)));
            Assert.That(last.Status, Is.EqualTo("needs_confirmation"));
            Assert.That(outcomes, Has.None.EqualTo("approved"));
            Assert.That(outcomes.FirstOrDefault(), Is.EqualTo("dropped"));
        });
    }

    // SIS3: the mind's confirm_pending yes, given when it read their words as a yes, runs the call that waits.
    [TestCase(true)]
    [TestCase(false)]
    public async Task TheMindsYesToTheWaitingBrakeRunsIt(bool bypass)
    {
        using var fake = new FakeMind();
        fake.Script(SetsProfile("diario", "Tu perfil no tiene memoria. ¿Paso al perfil Diario?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var outcomes = new List<string>();
        NativeTurnLoop loop = BrakeLoop(mind, core, steps, outcomes);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);
        await loop.RunAsync("Recuerda que mi gata se llama Mora", Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonObject yes = CallsThenReplies(MindStep.ConfirmationAnswer, new JsonObject { ["answer"] = "yes" }, "Listo.");
        yes["reply"]!["turn.decide"]!["theirYes"] = true;
        fake.Script(yes);
        await loop.RunAsync("dale nomás", Stopwatch.GetTimestamp(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(outcomes.FirstOrDefault(), Is.EqualTo("approved"));
            Assert.That(loop.HasPendingConfirmation, Is.False);
        });
    }

    // TPV2: the same call made again before the person said anything is not their yes: in the turn that held it the
    // question is not published yet (ConfirmationAsk.Unpublished) and the turn goes final at the hold; a turn that ends
    // without asking it drops it (DropUnasked).
    [Test]
    public async Task TheWaitingCallMadeAgainBeforeThePersonSpokeDoesNotRun()
    {
        using var fake = new FakeMind();
        JsonObject call = SetsProfile("diario", string.Empty);
        call["reply"]!["turn.continue"] = call["reply"]!["turn.decide"]!.DeepClone();
        fake.Script(call);
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        NativeTurnLoop loop = BrakeLoop(mind, core, steps, []);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Bypass);

        await loop.RunAsync("Recuerda que mi gata se llama Mora", Stopwatch.GetTimestamp(), CancellationToken.None);

        Assert.That(steps.Select(static step => step.Sent), Has.None.True);
        Assert.That(loop.HasPendingConfirmation, Is.False);
    }

    // TPV3 (dueño 10-11: «La memoria está apagada. ¿La activo?» → «sí» → asked again; TPV2: the 4B offers the memory
    // in words, 0 of 18): a memory call refused as off offers memory_enable; the turn ended with BAXY's question; after
    // the person's words the model makes exactly that call: the kernel's challenge for it is answered with their «sí»
    // (its token), with no second question. Controls: a turn that did not end asking, and the offer one turn later leave it
    // held as before.
    // SIS3: only with the mind's reading of their words as a yes to it (theirYes, Mind._their_answer): the model
    // making the call is not their yes by itself.
    [TestCase("La memoria está apagada. ¿La activo?", 1, true, true)]
    [TestCase("La memoria está apagada. ¿La activo?", 1, false, false)]
    [TestCase("La memoria está apagada.", 1, true, false)]
    [TestCase("La memoria está apagada. ¿La activo?", 2, true, false)]
    public async Task TheCallTheEarlierResultOfferedMadeAfterThePersonSpokeIsTheirYes(
        string asked, int turnsLater, bool theirYes, bool runs)
    {
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies("memory.list", new JsonObject { ["limit"] = 20, ["offset"] = 0, ["version"] = 1 },
            asked));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<(string Operation, string? Token)>();
        const string Token = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        core.AnswersForTests = (prepared, token) =>
        {
            sent.Add((prepared.OperationName, token));
            if (prepared.OperationName != "memory.enable")
            {
                return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"),
                    prepared.MissionId, prepared.InvocationId, OperationStatuses.Failed,
                    "{\"status\":\"failed\",\"error\":\"memory_disabled\"}", false, false, null, "memory_disabled");
            }

            return token is null
                ? new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Pending, "{\"status\":\"pending\"}", false, false,
                    JsonDocument.Parse("{\"version\":" + ConfirmationChallengeContract.CurrentVersion + ",\"token\":\""
                        + Token + "\",\"expiresAtUtc\":\"" + DateTimeOffset.UtcNow.AddMinutes(2).ToString("O",
                            System.Globalization.CultureInfo.InvariantCulture)
                        + "\",\"reconciliationRequired\":false}").RootElement.Clone(),
                    ConfirmationChallengeContract.RequiredErrorCode)
                : new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false,
                    null, null);
        };
        var steps = new List<NativeTurnStep>();
        var cards = new List<NativeTurnConfirmation>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => new MemoryOperationProtector(
                new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")),
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            ConfirmationAsked = cards.Add,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("¿Qué recuerdas de mí?", Stopwatch.GetTimestamp(), CancellationToken.None);
        for (int turn = 1; turn < turnsLater; turn++)
        {
            fake.Script(Says("Dime."));
            await loop.RunAsync("eh...", Stopwatch.GetTimestamp(), CancellationToken.None);
        }

        JsonObject enabling = CallsThenReplies("memory.enable", new JsonObject { ["enabled"] = true, ["version"] = 1 },
            "Listo.");
        enabling["reply"]!["turn.decide"]!["theirYes"] = theirYes;
        fake.Script(enabling);
        await loop.RunAsync("sí, dale", Stopwatch.GetTimestamp(), CancellationToken.None);

        NativeTurnStep enable = steps.Last(step => step.Operation == "memory.enable");
        Assert.Multiple(() =>
        {
            Assert.That(sent.Where(static call => call.Operation == "memory.enable").Select(static call => call.Token),
                runs ? Is.EqualTo(new[] { null, Token }) : Is.EqualTo(new string?[] { null }));
            Assert.That((enable.Sent, enable.Asked), Is.EqualTo(runs ? (true, true) : (false, false)));
            Assert.That(enable.Status, runs ? Is.EqualTo(OperationStatuses.Completed) : Is.EqualTo(OperationStatuses.Pending));
            Assert.That(loop.HasPendingConfirmation, Is.EqualTo(!runs));
        });
    }

    // APP3 (RVT14 B1): an app_open whose Start entry is a store's launch address launches a game; the kernel asks for it
    // (AppOpenHandler's preflight, with the game it is) and the App weighs that question by the hold game.launch has
    // (NetworkEgress, game_title_not_said). Words that name another thing (closing a launcher): nothing is launched, the
    // call waits for their «sí» with that cause on the card. Words that name the game: it goes with the kernel's token, once,
    // with no question.
    [TestCase("termina el lanzador de juegos, porfa", false, "game_title_not_said")]
    [TestCase("abre la Granja de prueba", true, null)]
    // APPB2 (VIVOPC1 fila 16): the person named the game by the start of its title: the card says so, and not «un juego
    // que no nombraste».
    [TestCase("abre la Granja de", false, "game_title_partly_said")]
    // RVL3 A-1 (I165): app_open is the tool the model calls most; a game is named only by its title's words one after
    // another in what the person said this turn or just before, not by those words anywhere in the session: held. APPB8C
    // (RVAPPB8 C2): words of its title are among theirs, said of a farm and not of the game, and what the model is told is
    // that and no more (not that they said part of its name).
    [TestCase("una granja con vacas, como la de prueba de ayer", false, "game_title_partly_said")]
    public async Task AnOpeningThatLaunchesAGameIsWeighedAsTheGameLaunchItIs(string words, bool runs, string? cause)
    {
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies("app.open", new JsonObject { ["appId"] = "Granja de prueba" }, "Listo."));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<(string Operation, string? Token)>();
        const string Token = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBA";
        core.AnswersForTests = (prepared, token) =>
        {
            sent.Add((prepared.OperationName, token));
            return token is null
                ? new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Pending, "{\"status\":\"pending\"}", false, false,
                    JsonDocument.Parse("{\"version\":" + ConfirmationChallengeContract.CurrentVersion + ",\"token\":\""
                        + Token + "\",\"expiresAtUtc\":\"" + DateTimeOffset.UtcNow.AddMinutes(2).ToString("O",
                            System.Globalization.CultureInfo.InvariantCulture)
                        + "\",\"reconciliationRequired\":false,\"facts\":{\"storeGame\":{\"title\":\"Granja de prueba\","
                        + "\"gameNumber\":\"2400120\"}}}").RootElement.Clone(),
                    ConfirmationChallengeContract.RequiredErrorCode)
                : new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false,
                    null, null);
        };
        var steps = new List<NativeTurnStep>();
        var cards = new List<NativeTurnConfirmation>();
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
            StepCompleted = steps.Add,
            ConfirmationAsked = cards.Add,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync(words, Stopwatch.GetTimestamp(), CancellationToken.None);

        NativeTurnStep open = steps.Single(step => step.Operation == "app.open");
        Assert.Multiple(() =>
        {
            Assert.That(sent.Select(static call => call.Token),
                runs ? Is.EqualTo(new[] { null, Token }) : Is.EqualTo(new string?[] { null }));
            Assert.That(open.Status, runs ? Is.EqualTo(OperationStatuses.Completed) : Is.EqualTo(OperationStatuses.Pending));
            Assert.That(loop.HasPendingConfirmation, Is.EqualTo(!runs));
            if (!runs)
            {
                JsonNode? held = JsonNode.Parse(open.Observation);
                Assert.That((string?)held?["cause"], Is.EqualTo(cause));
                Assert.That((string?)held?["next"], cause == "game_title_partly_said"
                    ? Does.Contain(WordsOfTheTitleNext) : Does.Not.Contain("of this game's title"));
                Assert.That((string?)held?["next"], Does.Not.Contain("only part"));
                Assert.That((string?)held?["storeGame"]?["title"], Is.EqualTo("Granja de prueba"));
                Assert.That(cards.Select(static card => card.Cause), Is.EqualTo(new[] { cause }));
            }
        });
    }

    private const string WordsOfTheTitleNext =
        "one or more words of this game's title are among the person's words in this session, but not the whole title one "
        + "word after another in what they said now or just before";

    // APPB8C (RVAPPB8 C1, sondas S1-S3): game_title_partly_said only knows that words of the title are among the person's,
    // and the next and the card said «dijiste sólo parte de su nombre». False for a common word said for something else
    // (S1), a year said before (S2), and, by the store's way, the whole title said three messages before (S3); true and
    // still said for the title said in part, then «sí» (VIVOPC2, en vivo). The hold is the same in all four.
    [TestCase("game.launch", "Granja Lunar: Cosecha Doble", "ayer vi una granja con vacas en el campo|abre algún juego para pasar el rato")]
    [TestCase("game.launch", "Liga Pelota 2024", "busca las fotos de 2024|pon un juego")]
    [TestCase("app.open", "Granja Lunar", "ayer instalé Granja Lunar|qué bien|ábrelo")]
    [TestCase("game.launch", "Granja Lunar: Cosecha Doble Edición del Año", "abre Granja Lunar en Steam|sí")]
    public async Task AHeldGameSaysOnlyThatWordsOfItsTitleAreAmongThePersons(string operation, string title, string messages)
    {
        using var fake = new FakeMind();
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, token) =>
        {
            sent.Add(prepared.OperationName);
            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Pending, "{\"status\":\"pending\"}", false, false,
                JsonDocument.Parse("{\"version\":" + ConfirmationChallengeContract.CurrentVersion
                    + ",\"token\":\"BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBA\",\"expiresAtUtc\":\""
                    + DateTimeOffset.UtcNow.AddMinutes(2).ToString("O", System.Globalization.CultureInfo.InvariantCulture)
                    + "\",\"reconciliationRequired\":false,\"facts\":{\"storeGame\":{\"title\":\"" + title
                    + "\",\"gameNumber\":\"2400120\"}}}").RootElement.Clone(),
                ConfirmationChallengeContract.RequiredErrorCode);
        };
        var steps = new List<NativeTurnStep>();
        var cards = new List<NativeTurnConfirmation>();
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
            StepCompleted = steps.Add,
            ConfirmationAsked = cards.Add,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        string[] said = messages.Split('|');
        foreach (string words in said[..^1])
        {
            fake.Script(Says("Vale."));
            await loop.RunAsync(words, Stopwatch.GetTimestamp(), CancellationToken.None);
        }

        fake.Script(CallsThenReplies(operation, operation == "app.open"
            ? new JsonObject { ["appId"] = title }
            : new JsonObject { ["appId"] = "2400120", ["title"] = title }, "Listo."));
        await loop.RunAsync(said[^1], Stopwatch.GetTimestamp(), CancellationToken.None);

        NativeTurnStep held = steps.Single(step => step.Operation == operation);
        JsonNode? observation = JsonNode.Parse(held.Observation);
        string? cause = cards.Single().Cause;
        Assert.Multiple(() =>
        {
            Assert.That(sent, operation == "app.open" ? Is.EqualTo(new[] { "app.open" }) : Is.Empty);
            Assert.That(loop.HasPendingConfirmation, Is.True);
            Assert.That((string?)observation?["cause"], Is.EqualTo(NetworkEgress.GameTitlePartlySaid));
            Assert.That(cause, Is.EqualTo(NetworkEgress.GameTitlePartlySaid));
            Assert.That((string?)observation?["next"], Does.Contain(WordsOfTheTitleNext));
            Assert.That((string?)observation?["next"], Does.Not.Contain("only part"));
            foreach (bool english in (bool[])[false, true])
            {
                JsonObject card = FieldStepProjection.Card("k1", "confirm", operation, new JsonObject(), "medium",
                    DateTimeOffset.UtcNow.AddMinutes(2), context: null, english, cause: cause);
                Assert.That((string?)card["risk"], Is.EqualTo(english ? "its name has a word you said"
                    : "su nombre lleva alguna palabra que dijiste"));
            }
        });
    }

    // TPV6 (VIVO11, Esencial, 1.4.0: «Crea una nota que diga hola» → note_create off in the profile → «Ajustes →
    // Herramientas» once, a false reason the next, a switch to Diario after three «sí» and «Nota creada» with no note):
    // the call off in the profile waits for the person's «sí» as BAXY's offer to turn on that one tool, in every mode;
    // their «sí» (confirm_pending; SIS3: the same call again is not their yes, it waits again) keeps it on alone and says
    // the request was not done; their «no» leaves the profile as it was. Nothing of the call reaches the engine either way.
    [TestCase("yes", false, true)]
    [TestCase("no", false, false)]
    public async Task AToolOffInTheProfileTurnsOnAloneWithTheirYes(string answer, bool bypass, bool on)
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-tpv6-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root);
        Assert.That(profile.Apply(new JsonObject { ["profile"] = "esencial" }), Is.Null);
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies("note.create", [], "Las notas están apagadas en tu perfil. ¿Las enciendo?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            sent.Add(prepared.OperationName);
            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        var steps = new List<NativeTurnStep>();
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
            StepCompleted = steps.Add,
            Refuse = (operation, _) => profile.Refusal(operation),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("Crea una nota que diga hola", Stopwatch.GetTimestamp(), CancellationToken.None);
        NativeTurnStep offer = steps.Single();
        fake.Script(CallsThenReplies(MindStep.ConfirmationAnswer, new JsonObject { ["answer"] = answer }, "Listo."));
        await loop.RunAsync(answer == "no" ? "no, déjalo" : "sí", Stopwatch.GetTimestamp(), CancellationToken.None);

        string result = steps.Last().Observation;
        Assert.Multiple(() =>
        {
            Assert.That(offer.Status, Is.EqualTo("needs_confirmation"));
            Assert.That(offer.Observation, Does.Not.Contain("turnOn").And.Not.Contain("Ajustes"));
            Assert.That(sent, Is.Empty);
            Assert.That(loop.HasPendingConfirmation, Is.False);
            Assert.That(profile.Refusal("note.create"), on ? Is.Null : Is.EqualTo(ToolProfile.OffCode));
            Assert.That(profile.Profile, Is.EqualTo(on ? ToolProfile.Personalizado : "esencial"));
            // Nothing else: another tool of Diario stays off.
            Assert.That(profile.Refusal("bluetooth.device.list"), Is.EqualTo(ToolProfile.OffCode));
            // The call did not run, and its result says so: never «completed» (banco TPV6: «La nota se creó»).
            Assert.That(result, on
                ? Does.Contain("\"status\":\"rejected\"").And.Contain(NativeTurnLoop.NotRunToolOn)
                    .And.Not.Contain("completed")
                : Does.Contain("declined_by_person"));
        });
    }

    // AUT2 (encargo: «sólo con un "sí, lo acepto" de la persona […] deja apuntada la aceptación con la huella del texto y
    // sigue sin ventana. Sin ese "sí" no se actualiza»). The engine stops an update whose agreement this installation did
    // not accept; the App holds it for the person's answer in every mode (Bypass too), tells the mind that what waits is
    // an agreement (its own closed question), and with their acceptance writes the fingerprint and runs the update anew;
    // read and open keep it waiting; anything else drops it, with nothing written.
    [TestCase("yes", false)]
    [TestCase("yes", true)]
    [TestCase("read", true)]
    [TestCase("open", false)]
    [TestCase("no", true)]
    public async Task AnUpdateWithANewAgreementRunsOnlyWithTheirAcceptance(string answer, bool bypass)
    {
        const string Fingerprint = "ab12ab12ab12ab12ab12ab12ab12ab12ab12ab12ab12ab12ab12ab12ab12ab12";
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies("baxy.update", new JsonObject { ["action"] = "install" },
            "Para actualizarme hay un acuerdo nuevo; ¿te lo leo, lo abro o lo aceptas?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            sent.Add(prepared.InvocationId);
            bool first = sent.Count == 1;
            string result = first
                ? """{"version":1,"latest":"1.5.4","agreement":{"fingerprint":""" + "\"" + Fingerprint + "\"" + ""","recorded":false,"es":"C:\\a\\BAXY-acuerdo-es.txt","en":"C:\\a\\BAXY-acuerdo-en.txt"}}"""
                : """{"version":1,"latest":"1.5.4","installerStarted":true,"delivered":true}""";
            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, first ? OperationStatuses.Failed : OperationStatuses.Completed, result, !first, false,
                JsonDocument.Parse(result).RootElement.Clone(), first ? NativeTurnLoop.AgreementCode : null);
        };
        var accepted = new List<string>();
        var read = new List<string>();
        var opened = new List<string>();
        var steps = new List<NativeTurnStep>();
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
            StepCompleted = steps.Add,
            AcceptAgreement = fingerprint =>
            {
                accepted.Add(fingerprint);
                return null;
            },
            ReadAgreement = path =>
            {
                read.Add(path);
                return "read_aloud";
            },
            OpenAgreement = path =>
            {
                opened.Add(path);
                return true;
            },
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("actualízate", Stopwatch.GetTimestamp(), CancellationToken.None);
        NativeTurnStep held = steps.Single();
        fake.Script(CallsThenReplies(MindStep.ConfirmationAnswer, new JsonObject { ["answer"] = answer }, "Listo."));
        await loop.RunAsync("sí, lo acepto", Stopwatch.GetTimestamp(), CancellationToken.None);

        IReadOnlyList<JsonObject> decided = fake.Requests("turn.decide");
        JsonObject? pending = decided[^1]["pendingConfirmation"] as JsonObject;
        Assert.Multiple(() =>
        {
            Assert.That(held.Status, Is.EqualTo("needs_confirmation"));
            Assert.That(held.Observation, Does.Contain(NativeTurnLoop.AgreementCause)
                .And.Not.Contain(Fingerprint).And.Not.Contain("acuerdo-es"));
            Assert.That(pending?["agreement"]?.GetValue<bool>(), Is.True, "the mind reads their answer as the agreement's");
            Assert.That(accepted, answer == "yes" ? Is.EqualTo(new[] { Fingerprint }) : Is.Empty);
            Assert.That(sent, Has.Count.EqualTo(answer == "yes" ? 2 : 1));
            Assert.That(sent.Distinct().Count(), Is.EqualTo(sent.Count), "the update runs again as a new invocation");
            Assert.That(read, answer == "read" ? Has.Count.EqualTo(1) : Is.Empty);
            Assert.That(opened, answer == "open" ? Is.EqualTo(new[] { @"C:\a\BAXY-acuerdo-es.txt" }).Or.EqualTo(new[] { @"C:\a\BAXY-acuerdo-en.txt" }) : Is.Empty);
            Assert.That(loop.HasPendingConfirmation, Is.EqualTo(answer is "read" or "open"));
            Assert.That(steps.Last().Observation, answer switch
            {
                "yes" => Does.Contain("installerStarted"),
                "no" => Does.Contain("declined_by_person"),
                _ => Does.Contain("needs_confirmation"),
            });
        });
    }

    [Test]
    public async Task TheModelsOwnReadOrOpenIsRefusedWhenNoAgreementWaits()
    {
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies(MindStep.ConfirmationAnswer, new JsonObject { ["answer"] = "read" }, "Listo."));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = ReadyCore,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
        });

        await loop.RunAsync("léemelo", Stopwatch.GetTimestamp(), CancellationToken.None);

        Assert.That(steps.Single().Observation, Does.Contain("invalid_arguments"));
    }

    // ESE6 (GUA3/ESE5 lote A, Esencial with the memory off as it is born: «Recuerda que mi perro se llama Chispo.» → «sí»
    // saved nothing in 18 of 18; ESE5's stub turned the memory's tools on in the profile and left its own switch off, so
    // the save came back memory_disabled and the 4B said «ya tengo la memoria encendida»). A memory.save off in the
    // profile is held with its arguments, sealed as any memory call's, and nothing reaches the engine; the person's «sí»
    // is one step of the App: the memory's tools on in the profile (alone), the memory itself on (memory.enable, with that
    // «sí» as the kernel's confirmation) and that very save sent, whose own receipt is what the model reads, beside what
    // was turned on. Their «no» changes nothing and sends nothing.
    [TestCase("yes")]
    [TestCase("no")]
    public async Task AMemorySaveOffInTheProfileIsSavedInOneStepWithTheirYes(string answer)
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-ese6-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root);
        Assert.That(profile.Apply(new JsonObject { ["profile"] = "esencial" }), Is.Null);
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies("memory.save", new JsonObject
        {
            ["kind"] = "fact", ["retention"] = "persistent", ["selector"] = "nombre del perro", ["sensitivity"] = "normal",
            ["tags"] = new JsonArray(), ["value"] = "Chispo", ["version"] = 1,
        }, "La memoria está apagada. ¿La enciendo para guardarlo?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<(string Operation, string? Token)>();
        const string Token = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        bool memoryOn = false;
        core.AnswersForTests = (prepared, token) =>
        {
            sent.Add((prepared.OperationName, token));
            if (prepared.OperationName == "memory.enable" && token is null)
            {
                return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Pending, "{\"status\":\"pending\"}", false, false,
                    JsonDocument.Parse("{\"version\":" + ConfirmationChallengeContract.CurrentVersion + ",\"token\":\""
                        + Token + "\",\"expiresAtUtc\":\"" + DateTimeOffset.UtcNow.AddMinutes(2).ToString("O",
                            System.Globalization.CultureInfo.InvariantCulture)
                        + "\",\"reconciliationRequired\":false}").RootElement.Clone(),
                    ConfirmationChallengeContract.RequiredErrorCode);
            }

            memoryOn |= prepared.OperationName == "memory.enable";
            return memoryOn
                ? new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null)
                : new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Failed, "{\"status\":\"failed\",\"error\":\"memory_disabled\"}",
                    false, false, null, "memory_disabled");
        };
        var steps = new List<NativeTurnStep>();
        int memoryChanged = 0;
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => new MemoryOperationProtector(
                new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")),
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            Refuse = (operation, _) => profile.Refusal(operation),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
            MemoryChanged = () => memoryChanged++,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("Recuerda que mi perro se llama Chispo.", Stopwatch.GetTimestamp(), CancellationToken.None);
        NativeTurnStep offer = steps.Single();
        bool heldNothingSent = sent.Count == 0;
        fake.Script(CallsThenReplies(MindStep.ConfirmationAnswer, new JsonObject { ["answer"] = answer }, "Listo."));
        await loop.RunAsync(answer == "no" ? "no, déjalo" : "sí, dale", Stopwatch.GetTimestamp(), CancellationToken.None);

        bool yes = answer == "yes";
        IReadOnlyList<JsonObject> continued = fake.Requests("turn.continue");
        // What the model reads of their answer: the save's own receipt, beside what was turned on.
        JsonObject result = JsonNode.Parse((string)continued[^1]["observation"]!)!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(offer.Status, Is.EqualTo("needs_confirmation"));
            Assert.That(heldNothingSent, Is.True, "held: nothing reaches the engine before their yes");
            // The offer is the memory and the save, said by the receipt: no profile, no Settings, no other call.
            Assert.That(offer.Observation, Does.Contain(NativeTurnLoop.MemoryOffHeldCause).And.Not.Contain("Ajustes")
                .And.Not.Contain("Settings →").And.Not.Contain("tool_profile").And.Not.Contain("Diario")
                .And.Not.Contain("Chispo"), "a memory call's values stay sealed");
            Assert.That(sent, yes
                ? Is.EqualTo(new (string, string?)[] { ("memory.enable", null), ("memory.enable", Token), ("memory.save", null) })
                : Is.Empty);
            Assert.That(profile.Refusal("memory.save"), yes ? Is.Null : Is.EqualTo(ToolProfile.OffCode));
            Assert.That(profile.Profile, Is.EqualTo(yes ? ToolProfile.Personalizado : "esencial"));
            Assert.That(profile.Refusal("note.create"), Is.EqualTo(ToolProfile.OffCode), "nothing else is turned on");
            Assert.That(loop.HasPendingConfirmation, Is.False);
            Assert.That((string?)result["status"], Is.EqualTo(yes ? OperationStatuses.Completed : "cancelled"));
            Assert.That((string?)result["operation"], Is.EqualTo("memory.save"));
            Assert.That(result.ContainsKey("turnedOn"), Is.EqualTo(yes));
            // ESE7: the receipt of the save that turned the memory on says what to tell, both things (1 of 15 without).
            Assert.That((string?)result["next"], yes ? Is.EqualTo(NativeTurnLoop.MemoryOnNext) : Is.Null);
            Assert.That(memoryChanged, yes ? Is.GreaterThan(0) : Is.Zero);
            // The save ran: the mind is not handed a tool to call again (TPV7's toolOn), and nothing says «not run».
            Assert.That(continued.Any(static request => request.ContainsKey("toolOn")), Is.False);
            Assert.That(steps.Last().Observation, Does.Not.Contain(NativeTurnLoop.NotRunToolOn));
        });
    }

    // ESE6: if the memory itself does not turn on (the engine refuses memory.enable), the held save is not sent, and the
    // receipt says the save failed and why, with the tools that did turn on: never «completed».
    [Test]
    public async Task AMemorySaveHeldOffIsNotSentWhenTheMemoryDoesNotTurnOn()
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-ese6-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root);
        Assert.That(profile.Apply(new JsonObject { ["profile"] = "esencial" }), Is.Null);
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies("memory.save", new JsonObject
        {
            ["kind"] = "fact", ["retention"] = "persistent", ["selector"] = "talla", ["sensitivity"] = "normal",
            ["tags"] = new JsonArray(), ["value"] = "42", ["version"] = 1,
        }, "¿Enciendo la memoria para guardarlo?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            sent.Add(prepared.OperationName);
            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Failed, "{\"status\":\"failed\",\"error\":\"memory_store_unavailable\"}",
                false, false, null, "memory_store_unavailable");
        };
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => new MemoryOperationProtector(
                new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")),
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            Refuse = (operation, _) => profile.Refusal(operation),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("Recuerda que calzo 42.", Stopwatch.GetTimestamp(), CancellationToken.None);
        fake.Script(CallsThenReplies(MindStep.ConfirmationAnswer, new JsonObject { ["answer"] = "yes" }, "No pude."));
        await loop.RunAsync("sí", Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonObject result = JsonNode.Parse(steps.Last().Observation)!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(sent, Is.EqualTo(new[] { "memory.enable" }));
            Assert.That((string?)result["status"], Is.EqualTo(OperationStatuses.Failed));
            Assert.That((string?)result["error"], Is.EqualTo(NativeTurnLoop.MemoryNotTurnedOn));
            Assert.That((string?)result["operation"], Is.EqualTo("memory.save"));
            Assert.That(steps.Last().Observation, Does.Not.Contain("completed"));
        });
    }

    // ESE7 (ESE6 §7, Esencial, «Baxi, activa la memoria.» with nothing to save, 2 of 2: the only memory call shown was the
    // save, and the memory was turned on with a filler record nobody asked for). The memory's switch off in the profile is
    // held as the save is, and the person's «sí» turns on the memory's tools (alone) and the memory itself with that very
    // call, once: no save is sent, and the receipt the model reads is the switch's own beside what was turned on.
    [TestCase("yes")]
    [TestCase("no")]
    public async Task TheMemorySwitchOffInTheProfileTurnsTheMemoryOnWithTheirYesAndSavesNothing(string answer)
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-ese7-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root);
        Assert.That(profile.Apply(new JsonObject { ["profile"] = "esencial" }), Is.Null);
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies("memory.enable", new JsonObject { ["enabled"] = true, ["version"] = 1 },
            "La memoria está apagada. ¿La enciendo?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<(string Operation, string? Token)>();
        const string Token = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        core.AnswersForTests = (prepared, token) =>
        {
            sent.Add((prepared.OperationName, token));
            return token is null
                ? new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Pending, "{\"status\":\"pending\"}", false, false,
                    JsonDocument.Parse("{\"version\":" + ConfirmationChallengeContract.CurrentVersion + ",\"token\":\""
                        + Token + "\",\"expiresAtUtc\":\"" + DateTimeOffset.UtcNow.AddMinutes(2).ToString("O",
                            System.Globalization.CultureInfo.InvariantCulture)
                        + "\",\"reconciliationRequired\":false}").RootElement.Clone(),
                    ConfirmationChallengeContract.RequiredErrorCode)
                : new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null,
                    null);
        };
        var steps = new List<NativeTurnStep>();
        int memoryChanged = 0;
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => new MemoryOperationProtector(
                new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")),
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            Refuse = (operation, _) => profile.Refusal(operation),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
            MemoryChanged = () => memoryChanged++,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("Baxi, activa la memoria.", Stopwatch.GetTimestamp(), CancellationToken.None);
        NativeTurnStep offer = steps.Single();
        bool heldNothingSent = sent.Count == 0;
        fake.Script(CallsThenReplies(MindStep.ConfirmationAnswer, new JsonObject { ["answer"] = answer }, "Listo."));
        await loop.RunAsync(answer == "no" ? "no, déjalo" : "sí", Stopwatch.GetTimestamp(), CancellationToken.None);

        bool yes = answer == "yes";
        IReadOnlyList<JsonObject> continued = fake.Requests("turn.continue");
        JsonObject result = JsonNode.Parse((string)continued[^1]["observation"]!)!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(offer.Status, Is.EqualTo("needs_confirmation"));
            Assert.That(heldNothingSent, Is.True, "held: nothing reaches the engine before their yes");
            // The offer is the memory alone, said by the receipt: nothing of a save, no profile, no Settings.
            Assert.That(offer.Observation, Does.Contain(NativeTurnLoop.MemoryOffHeldCause).And.Contain("nothing is saved")
                .And.Not.Contain("would save").And.Not.Contain("Ajustes").And.Not.Contain("Settings →")
                .And.Not.Contain("tool_profile").And.Not.Contain("Diario"));
            // The switch, once (asked, and answered with their «sí» as its confirmation), and no save at all.
            Assert.That(sent, yes
                ? Is.EqualTo(new (string, string?)[] { ("memory.enable", null), ("memory.enable", Token) })
                : Is.Empty);
            Assert.That(profile.Refusal("memory.save"), yes ? Is.Null : Is.EqualTo(ToolProfile.OffCode));
            // MEM8: the switch is on here (MemoryOff false): its way off runs in any profile, before and after.
            Assert.That(profile.Refusal("memory.disable"), Is.Null);
            Assert.That(profile.Profile, Is.EqualTo(yes ? ToolProfile.Personalizado : "esencial"));
            Assert.That(profile.Refusal("note.create"), Is.EqualTo(ToolProfile.OffCode), "nothing else is turned on");
            Assert.That(loop.HasPendingConfirmation, Is.False);
            Assert.That((string?)result["status"], Is.EqualTo(yes ? OperationStatuses.Completed : "cancelled"));
            Assert.That((string?)result["operation"], Is.EqualTo("memory.enable"));
            Assert.That(result.ContainsKey("turnedOn"), Is.EqualTo(yes));
            Assert.That(result.ContainsKey("next"), Is.False, "the switch's own receipt is the news: no save to tell");
            Assert.That(memoryChanged, yes ? Is.GreaterThan(0) : Is.Zero);
            Assert.That(continued.Any(static request => request.ContainsKey("toolOn")), Is.False);
            Assert.That(steps.Last().Observation, Does.Not.Contain(NativeTurnLoop.NotRunToolOn));
        });
    }

    // MEM3 (VIVO15 fila 3, Completo with the memory's own switch off: «Recuerda que mi perro se llama Chispo.» → «¡Genial,
    // ahora sé que tu perro se llama Chispo!» 5 of 5, nothing called nor offered). With the switch off, the memory call
    // shown with its arguments is held in Completo too, as out of Esencial: nothing reaches the engine, and the person's
    // «sí» turns the memory on and runs that very save, the profile left as it is (nothing to keep on in Completo). The
    // switch, told by the turn (MemorySwitched), brings the tool back. Their «no» changes nothing and sends nothing.
    [TestCase("yes")]
    [TestCase("no")]
    public async Task AMemorySaveWithTheMemorySwitchedOffIsHeldInCompletoAndSavedWithTheirYes(string answer)
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-mem3-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root) { MemoryOff = true };
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies("memory.save", new JsonObject
        {
            ["kind"] = "fact", ["retention"] = "persistent", ["selector"] = "nombre del perro", ["sensitivity"] = "normal",
            ["tags"] = new JsonArray(), ["value"] = "Chispo", ["version"] = 1,
        }, "¿Enciendo la memoria para guardar que tu perro se llama Chispo?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<(string Operation, string? Token)>();
        const string Token = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        bool memoryOn = false;
        core.AnswersForTests = (prepared, token) =>
        {
            sent.Add((prepared.OperationName, token));
            if (prepared.OperationName == "memory.enable" && token is null)
            {
                return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Pending, "{\"status\":\"pending\"}", false, false,
                    JsonDocument.Parse("{\"version\":" + ConfirmationChallengeContract.CurrentVersion + ",\"token\":\""
                        + Token + "\",\"expiresAtUtc\":\"" + DateTimeOffset.UtcNow.AddMinutes(2).ToString("O",
                            System.Globalization.CultureInfo.InvariantCulture)
                        + "\",\"reconciliationRequired\":false}").RootElement.Clone(),
                    ConfirmationChallengeContract.RequiredErrorCode);
            }

            memoryOn |= prepared.OperationName == "memory.enable";
            return memoryOn
                ? new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null)
                : new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Failed, "{\"status\":\"failed\",\"error\":\"memory_disabled\"}",
                    false, false, null, "memory_disabled");
        };
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => new MemoryOperationProtector(
                new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")),
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            Refuse = (operation, _) => profile.Refusal(operation),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
            MemorySwitched = on => profile.MemoryOff = !on,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);
        bool withheldOff = profile.Withheld(["memory.save", "memory.recall"]).SetEquals(["memory.save"]);

        await loop.RunAsync("Recuerda que mi perro se llama Chispo.", Stopwatch.GetTimestamp(), CancellationToken.None);
        NativeTurnStep offer = steps.Single();
        bool heldNothingSent = sent.Count == 0;
        fake.Script(CallsThenReplies(MindStep.ConfirmationAnswer, new JsonObject { ["answer"] = answer }, "Listo."));
        await loop.RunAsync(answer == "no" ? "no, déjalo" : "sí, dale", Stopwatch.GetTimestamp(), CancellationToken.None);

        bool yes = answer == "yes";
        JsonObject result = JsonNode.Parse((string)fake.Requests("turn.continue")[^1]["observation"]!)!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(withheldOff, Is.True, "switched off, the memory's held call is withheld in Completo, alone");
            Assert.That(offer.Status, Is.EqualTo("needs_confirmation"));
            Assert.That(heldNothingSent, Is.True, "held: nothing reaches the engine before their yes");
            Assert.That(offer.Observation, Does.Contain(NativeTurnLoop.MemoryOffHeldCause).And.Not.Contain("Settings →")
                .And.Not.Contain("tool_profile").And.Not.Contain("Chispo"), "a memory call's values stay sealed");
            Assert.That(sent, yes
                ? Is.EqualTo(new (string, string?)[] { ("memory.enable", null), ("memory.enable", Token), ("memory.save", null) })
                : Is.Empty);
            Assert.That(profile.Profile, Is.EqualTo(ToolProfile.Completo), "nothing to keep on in Completo");
            Assert.That(profile.MemoryOff, Is.EqualTo(!yes));
            Assert.That(profile.Refusal("memory.save"), yes ? Is.Null : Is.EqualTo(ToolProfile.OffCode));
            Assert.That(loop.HasPendingConfirmation, Is.False);
            Assert.That((string?)result["status"], Is.EqualTo(yes ? OperationStatuses.Completed : "cancelled"));
            Assert.That((string?)result["operation"], Is.EqualTo("memory.save"));
            Assert.That(result.ContainsKey("turnedOn"), Is.EqualTo(yes));
        });
    }

    // REM7 (REV15 D-3, REV14 B-E3): with their «sí» the profile was changed (ToolOn) before the engine was looked at and
    // before memory.enable, so an engine that failed left the memory's tools on in Personalizado and the memory off, and
    // the switch's own failure was given as it came, without saying so. The memory is turned on first; the profile
    // changes only once it is on, and the receipt says nothing changed.
    [TestCase("memory.save")]
    [TestCase("memory.enable")]
    public async Task AMemoryThatDoesNotTurnOnLeavesTheProfileAsItWasAndSaysSo(string operation)
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-rem7-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root) { MemoryOff = true };
        Assert.That(profile.Apply(new JsonObject { ["profile"] = "esencial" }), Is.Null);
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies(operation, operation == "memory.enable"
            ? new JsonObject { ["enabled"] = true, ["version"] = 1 }
            : new JsonObject
            {
                ["kind"] = "fact", ["retention"] = "persistent", ["selector"] = "talla", ["sensitivity"] = "normal",
                ["tags"] = new JsonArray(), ["value"] = "42", ["version"] = 1,
            }, "¿Enciendo la memoria?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            sent.Add(prepared.OperationName);
            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Failed, "{\"status\":\"failed\",\"error\":\"memory_store_unavailable\"}",
                false, false, null, "memory_store_unavailable");
        };
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => new MemoryOperationProtector(
                new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")),
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            Refuse = (operation, _) => profile.Refusal(operation),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
            MemoryOff = () => profile.MemoryOff,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("Baxi, guárdalo.", Stopwatch.GetTimestamp(), CancellationToken.None);
        fake.Script(CallsThenReplies(MindStep.ConfirmationAnswer, new JsonObject { ["answer"] = "yes" }, "No pude."));
        await loop.RunAsync("sí", Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonObject result = JsonNode.Parse(steps.Last().Observation)!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(sent, Is.EqualTo(new[] { "memory.enable" }));
            Assert.That(profile.Profile, Is.EqualTo("esencial"), "nothing left at half: the profile as it was");
            Assert.That(profile.Refusal("memory.recall"), Is.EqualTo(ToolProfile.OffCode));
            Assert.That((string?)result["status"], Is.EqualTo(OperationStatuses.Failed));
            Assert.That((string?)result["error"], Is.EqualTo(NativeTurnLoop.MemoryNotTurnedOn));
            Assert.That((string?)result["operation"], Is.EqualTo(operation));
            Assert.That((string?)result["next"], Does.Contain("nothing changed"));
            Assert.That(loop.HasPendingConfirmation, Is.False);
        });
    }

    // REM7 (REV15 D-2, D-4): the card of a held memory call had no arguments (sealed: PrivateArguments is {}) and the
    // profile's cause («con tu sí se enciende sólo esta»). It carries the datum the «sí» saves, opened from the sealed call
    // for the person's own card only (a secret: only what it is), and the memory's own cause.
    [TestCase("memory.save", "nombre del perro: Chispo")]
    // INT33J: the case of memory.sensitive.save left (its held channel, 610be96d3, was reverted by INT33G).
    [TestCase("memory.enable", null)]
    public async Task AHeldMemoryCallsCardCarriesItsDatumAndItsOwnCause(string operation, string? datum)
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-rem7-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root) { MemoryOff = true };
        Assert.That(profile.Apply(new JsonObject { ["profile"] = "esencial" }), Is.Null);
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies(operation, operation switch
        {
            "memory.enable" => new JsonObject { ["enabled"] = true, ["version"] = 1 },
            "memory.save" => new JsonObject
            {
                ["kind"] = "fact", ["retention"] = "persistent", ["selector"] = "nombre del perro",
                ["sensitivity"] = "normal", ["tags"] = new JsonArray(), ["value"] = "Chispo", ["version"] = 1,
            },
            _ => new JsonObject
            {
                ["kind"] = "fact", ["retention"] = "persistent", ["selector"] = "clave del candado",
                ["sensitivity"] = "secret", ["tags"] = new JsonArray(), ["value"] = "4071", ["version"] = 1,
            },
        }, "¿Enciendo la memoria?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        core.AnswersForTests = (prepared, _) => new OperationResponse(ProtocolTypes.OperationResponse,
            Guid.NewGuid().ToString("D"), prepared.MissionId, prepared.InvocationId, OperationStatuses.Completed,
            "{\"status\":\"completed\"}", true, false, null, null);
        var protector = new MemoryOperationProtector(
            new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D"));
        var cards = new List<NativeTurnConfirmation>();
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            // One protector, as the App's: what it sealed, it opens.
            MemoryProtector = () => protector,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            Refuse = (operation, _) => profile.Refusal(operation),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
            MemoryOff = () => profile.MemoryOff,
            ConfirmationAsked = cards.Add,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("Baxi, guárdalo.", Stopwatch.GetTimestamp(), CancellationToken.None);

        NativeTurnConfirmation card = cards.Single();
        Assert.Multiple(() =>
        {
            Assert.That(card.Shown, Is.EqualTo(datum));
            Assert.That(card.Cause, Is.EqualTo(operation switch
            {
                "memory.enable" => NativeTurnLoop.MemorySwitchHeldCause,
                "memory.save" => NativeTurnLoop.MemoryOffHeldCause,
                _ => NativeTurnLoop.MemorySecretHeldCause,
            }));
            Assert.That(card.Arguments.ToJsonString(), Is.EqualTo("{}"), "the sealed values stay out of the arguments");
            Assert.That(steps.Single().Observation, Does.Not.Contain("4071").And.Not.Contain("Chispo"));
            // REM7 (REV15 D-2, D-5): the question names what the «sí» saves, a secret only by what it is.
            Assert.That(steps.Single().Observation, operation == "memory.enable"
                ? Does.Not.Contain("name what it would save")
                : Does.Contain("name what it would save").And.Contain("never its value"));
        });
    }

    // MEM8 (VIVO16 fila 3; revisión ciega D1b #1): in Esencial with the memory on, «Desactiva la memoria.» → the way off,
    // with the constant the mind sends (enabled false): it runs with no question in Normal and in Bypass, the switch goes
    // off (MemorySwitched) and the configure after it carries no MEM8 stub and no whole way off.
    [TestCase(Baxy.Kernel.Policy.ConfirmationMode.Normal)]
    [TestCase(Baxy.Kernel.Policy.ConfirmationMode.Bypass)]
    public async Task InEsencialWithTheMemoryOnItsWayOffRunsWithNoQuestion(Baxy.Kernel.Policy.ConfirmationMode mode)
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-mem8-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root) { MemoryOff = false };
        Assert.That(profile.Apply(new JsonObject { ["profile"] = "esencial" }), Is.Null);
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies("memory.disable", new JsonObject { ["enabled"] = false, ["version"] = 1 },
            "La memoria está apagada."));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<(string Operation, string? Token)>();
        core.AnswersForTests = (prepared, token) =>
        {
            sent.Add((prepared.OperationName, token));
            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"enabled\":false}", true, false, null, null);
        };
        var steps = new List<NativeTurnStep>();
        var cards = new List<NativeTurnConfirmation>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => new MemoryOperationProtector(
                new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")),
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            Refuse = (operation, _) => profile.Refusal(operation),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
            MemoryOff = () => profile.MemoryOff,
            MemorySwitched = on => profile.MemoryOff = !on,
            InProfile = profile.InProfile,
            ConfirmationAsked = cards.Add,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(), mode);

        await loop.RunAsync("Desactiva la memoria.", Stopwatch.GetTimestamp(), CancellationToken.None);

        string[] names = ["memory.disable", "memory.recall", "memory.forget", "memory.save", "memory.enable"];
        OperationDescriptor[] capabilities = [.. Baxy.Kernel.Operations.ProductCatalog.ToolDescriptors.Where(d => names.Contains(d.Name))
            .Select(static descriptor => Baxy.Kernel.Operations.ProductCatalog.CreateToolDescriptor(
                new Baxy.Kernel.Operations.OperationDefinition(descriptor)))];
        JsonObject after = MindSidecarClient.CreateCatalogConfigureRequest(capabilities, null,
            withheld: profile.Withheld(names), memoryOff: profile.MemoryOff);
        JsonObject[] entries = [.. after["withheld"]!.AsArray().OfType<JsonObject>()];
        Assert.Multiple(() =>
        {
            Assert.That(sent.Select(static s => s.Operation), Is.EqualTo(new[] { "memory.disable" }));
            Assert.That(sent.Single().Token, Is.Null, "no confirmation token: nothing asked");
            Assert.That(cards, Is.Empty);
            Assert.That(steps.Single().Status, Is.EqualTo(OperationStatuses.Completed));
            Assert.That(profile.MemoryOff, Is.True);
            Assert.That(entries.Where(e => (string?)e["name"] is "memory.recall" or "memory.forget" or "memory.disable")
                .Any(static e => e.ContainsKey("title") || e.ContainsKey("whole")), Is.False);
        });
    }

    // MEM8: a stub of reading, called with the memory on, is offered for the «sí» with the count memory.status gives
    // (the records the App read at the start, all kinds; no call for it), and says what the «sí» turns on: all of the memory's tools.
    [Test]
    public async Task AReadingStubWithTheMemoryOnIsOfferedWithTheCountAndWhatItsYesTurnsOn()
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-mem8-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root) { MemoryOff = false };
        Assert.That(profile.Apply(new JsonObject { ["profile"] = "esencial" }), Is.Null);
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies("memory.recall", new JsonObject(), "¿Enciendo las herramientas de la memoria?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            sent.Add(prepared.OperationName);
            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        var steps = new List<NativeTurnStep>();
        var cards = new List<NativeTurnConfirmation>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => new MemoryOperationProtector(
                new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")),
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            Refuse = (operation, _) => profile.Refusal(operation),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
            MemoryOff = () => profile.MemoryOff,
            MemoryRecords = () => 6,
            InProfile = profile.InProfile,
            ConfirmationAsked = cards.Add,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("¿Qué recuerdas de mí?", Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonObject offer = JsonNode.Parse(steps.Single().Observation)!.AsObject();
        string said = (string?)FieldStepProjection.Card("k1", "confirm", "memory.recall", new JsonObject(),
            OperationRisks.ReadOnly, DateTimeOffset.UtcNow.AddMinutes(2), context: null, english: false,
            cause: cards.Single().Cause)["risk"] ?? string.Empty;
        Assert.Multiple(() =>
        {
            Assert.That(sent, Is.Empty, "nothing is sent: the count is the one read at the start");
            Assert.That((string?)offer["status"], Is.EqualTo("needs_confirmation"));
            Assert.That((int?)offer["saved"], Is.EqualTo(6), "all the records kept, the session's too");
            Assert.That((string?)offer["next"], Does.Contain("all of the memory's tools").And.Not.Contain("this one tool")
                .And.Not.Contain("keeps what it saved"));
            // MEM8B (criba, F2 «¿Qué recuerdas de mí?» × 10 semillas): asked «whether to turn them on», the 4B asked
            // «¿Quieres que encienda la memoria…?» 9 of 10 with the memory on; told what is on, «…las herramientas de la
            // memoria…» 10 of 10.
            Assert.That((string?)offer["next"], Does.Contain("the memory itself is already on")
                .And.Contain("never whether to turn the memory on"));
            Assert.That(cards.Single().Cause, Is.EqualTo(NativeTurnLoop.MemoryToolsOffCause));
            Assert.That(said, Does.Contain("todas las de la memoria").And.Not.Contain("sólo esta"));
        });
    }

    // MEM8C (REV20 M-2): «Olvida mi dirección» in Esencial with the memory on: the stub memory_forget has no arguments,
    // its call came as {} and was refused for its scope (memory_argument_missing) before any offer. Held for its offer
    // alone, nothing runs it: it is offered as reading is, with the count. MEM8C (REV20 M-1): the count is the one the App
    // knows at that turn, sent with turn.decide too; after a change in the panel it is not known, and neither says it.
    [TestCase("memory.forget", 4)]
    [TestCase("memory.recall", 4)]
    [TestCase("memory.forget", null)]
    public async Task AStubOfTheMemoryWithNoArgumentsIsOfferedWithTheCountOfThatTurn(string operation, int? kept)
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-mem8c-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root) { MemoryOff = false };
        Assert.That(profile.Apply(new JsonObject { ["profile"] = "esencial" }), Is.Null);
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies(operation, new JsonObject(), "¿Enciendo las herramientas de la memoria?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            sent.Add(prepared.OperationName);
            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => new MemoryOperationProtector(
                new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")),
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            Refuse = (name, _) => profile.Refusal(name),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
            MemoryOff = () => profile.MemoryOff,
            MemoryRecords = () => kept,
            InProfile = profile.InProfile,
            ConfirmationAsked = static _ => { },
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("Olvida mi dirección.", Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonObject offer = JsonNode.Parse(steps.Single().Observation)!.AsObject();
        JsonObject decide = fake.Requests("turn.decide").Single();
        Assert.Multiple(() =>
        {
            Assert.That(sent, Is.Empty, "the offer sends nothing");
            Assert.That((string?)offer["status"], Is.EqualTo("needs_confirmation"), offer.ToJsonString());
            Assert.That((string?)offer["next"], Does.Contain("all of the memory's tools"));
            Assert.That((int?)offer["saved"], Is.EqualTo(kept));
            Assert.That((int?)decide["memoryRecords"], Is.EqualTo(kept));
            Assert.That(decide.ContainsKey("memoryRecords"), Is.EqualTo(kept is not null));
        });
    }

    // REM7 (REV15 D-1): the held memory call's receipt said «BAXY's memory is off on this PC» whatever the switch was; in
    // Esencial chosen with the memory on, that is false. It says the switch the App read, or the profile.
    // REM8 (REV16 M-4): its card too said «la memoria está apagada» with the memory on; it says what holds the call, the
    // switch, the profile or both, as the receipt does.
    [TestCase(true, "esencial")]
    [TestCase(false, "esencial")]
    [TestCase(true, "completo")]
    public async Task AHeldMemoryCallSaysTheSwitchAsTheAppReadIt(bool memoryOff, string chosen)
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-rem7-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root) { MemoryOff = memoryOff };
        // Completo is the profile with no file: nothing to apply.
        Assert.That(chosen == "completo" ? null : profile.Apply(new JsonObject { ["profile"] = chosen }), Is.Null);
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies("memory.save", new JsonObject
        {
            ["kind"] = "fact", ["retention"] = "persistent", ["selector"] = "nombre del perro", ["sensitivity"] = "normal",
            ["tags"] = new JsonArray(), ["value"] = "Chispo", ["version"] = 1,
        }, "¿Lo guardo?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            sent.Add(prepared.OperationName);
            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        var steps = new List<NativeTurnStep>();
        var cards = new List<NativeTurnConfirmation>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => new MemoryOperationProtector(
                new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")),
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            Refuse = (operation, _) => profile.Refusal(operation),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
            MemoryOff = () => profile.MemoryOff,
            InProfile = profile.InProfile,
            ConfirmationAsked = cards.Add,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("Recuerda que mi perro se llama Chispo.", Stopwatch.GetTimestamp(), CancellationToken.None);

        string offer = steps.Single().Observation;
        string said = (string?)FieldStepProjection.Card("k1", "confirm", "memory.save", new JsonObject(),
            OperationRisks.LowReversible, DateTimeOffset.UtcNow.AddMinutes(2), context: null, english: false,
            cause: cards.Single().Cause)["risk"] ?? string.Empty;
        Assert.Multiple(() =>
        {
            Assert.That(sent, Is.Empty);
            Assert.That(said, memoryOff ? Does.StartWith("la memoria está apagada") : Does.StartWith("la memoria está encendida"));
            Assert.That(said, chosen == "completo" ? Does.Not.Contain("herramientas") : Does.Contain("herramientas"));
            Assert.That(said, Does.EndWith("se guarda este dato"));
            Assert.That(offer, Does.Contain(NativeTurnLoop.MemoryOffHeldCause));
            Assert.That(offer, memoryOff
                ? Does.Contain("memory is off on this PC")
                : Does.Not.Contain("memory is off").And.Contain("tool profile"));
            Assert.That(offer, Does.Not.Contain("nothing saved").And.Not.Contain("is empty"));
        });
    }

    // ACT1 (banco TPV7/INT31, Esencial, T01 y T09): after «sí» to the offer the 4B switched to Diario «to turn on the
    // memory», the one call the system text spells. The offer's receipt says which tool is off and the call their yes
    // goes in, which turns on that one, and names no other tool nor profile.
    [Test]
    public async Task TheOfferOfAToolOffInTheProfileSpellsTheCallTheirYesGoesIn()
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-act1-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root);
        Assert.That(profile.Apply(new JsonObject { ["profile"] = "esencial" }), Is.Null);
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies("note.create", [], "Las notas están apagadas en tu perfil. ¿Las enciendo?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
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
            StepCompleted = steps.Add,
            Refuse = (operation, _) => profile.Refusal(operation),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
        });

        await loop.RunAsync("Apúntame que el lunes pago el gas", Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonObject held = JsonNode.Parse(steps.Single().Observation)!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(held["status"]?.GetValue<string>(), Is.EqualTo("needs_confirmation"));
            Assert.That(held["tool"]?.GetValue<string>(), Is.EqualTo(profile.OffFacts("note.create")["tool"]?.GetValue<string>()));
            Assert.That(held["onTheirYes"]?.GetValue<string>(), Is.EqualTo("""confirm_pending {"answer": "yes"}"""));
            Assert.That(steps.Single().Observation, Does.Not.Contain("Diario").And.Not.Contain("tool_profile")
                .And.Not.Contain("memory"));
        });
    }

    // REM2 (REV13 A-2): since SIS3 the same call again after their «sí» is not their yes (it is dropped and held again),
    // so the offer's receipt never sends the model that way: it named «the same call again» as where their answer goes,
    // and the model that repeated it turned nothing on (INFORME_SIS3 N009/N018: «enciendo» with nothing on).
    [Test]
    public async Task TheOfferOfAToolOffNeverSendsTheirAnswerToTheSameCallAgain()
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-rem2-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root);
        Assert.That(profile.Apply(new JsonObject { ["profile"] = "esencial" }), Is.Null);
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies("note.create", [], "Las notas están apagadas en tu perfil. ¿Las enciendo?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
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
            StepCompleted = steps.Add,
            Refuse = (operation, _) => profile.Refusal(operation),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
        });

        await loop.RunAsync("Crea una nota que diga hola", Stopwatch.GetTimestamp(), CancellationToken.None);
        string next = JsonNode.Parse(steps.Single().Observation)!["next"]!.GetValue<string>();
        fake.Script(CallsThenReplies("note.create", [], "¿Las enciendo?"));
        await loop.RunAsync("sí", Stopwatch.GetTimestamp(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(next, Does.Contain("confirm_pending").And.Not.Contain("same call"));
            // What the receipt no longer offers: the repeat is held again and turns nothing on.
            Assert.That(profile.Refusal("note.create"), Is.EqualTo(ToolProfile.OffCode));
            Assert.That(steps.Last().Status, Is.EqualTo("needs_confirmation"));
        });
    }

    // TPV7 (VIVO11, 11-11-2026, Esencial: «Crea una nota que diga hola» → «sí» → «Nota creada: "Hola"» with no
    // note.create; banco TPV6: 2 de 9 «hecho» sin efecto): the tool their «sí» turned on was still a stub with no
    // arguments in the mind until its relaunch, so that turn could only say it. With the engine's catalog holding it, the
    // turn's next request hands the mind the whole tool (toolOn), its result says it is callable now and that the request
    // is not done yet, and the call the model then makes with its arguments is the one that runs.
    [Test]
    public async Task TheToolTheirYesTurnedOnIsHandedWholeToTheMindAndItsCallRunsInThatTurn()
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-tpv7-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root);
        Assert.That(profile.Apply(new JsonObject { ["profile"] = "esencial" }), Is.Null);
        using var fake = new FakeMind();
        JsonObject Calls(string operation, JsonObject arguments) => new()
        {
            ["type"] = "turn.result", ["kind"] = "action", ["operation"] = operation, ["arguments"] = arguments,
        };
        JsonObject Says(string reply) => new() { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = reply };
        fake.Script(new JsonObject
        {
            ["replies"] = new JsonObject
            {
                ["turn.decide"] = new JsonArray(
                    Calls("note.create", []),
                    Calls(MindStep.ConfirmationAnswer, new JsonObject { ["answer"] = "yes" })),
                ["turn.continue"] = new JsonArray(
                    Says("Las notas están apagadas en tu perfil. ¿Las enciendo?"),
                    Calls("note.create", new JsonObject { ["title"] = "hola", ["content"] = "hola" }),
                    Says("Creé la nota «hola».")),
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        using JsonDocument schema = JsonDocument.Parse("""
            {"type":"object","properties":{"title":{"type":"string"},"content":{"type":"string"}},"required":["content"]}
            """);
        typeof(CoreProcessClient).GetField("_capabilities", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(core,
            new[] { new OperationDescriptor("note.create", schema.RootElement.Clone(), OperationRisks.LowReversible,
                "note.create.v1", "Create a note with a title and its content.") });
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            sent.Add(prepared.OperationName + " " + prepared.Arguments.GetRawText());
            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        var steps = new List<NativeTurnStep>();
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
            StepCompleted = steps.Add,
            Refuse = (operation, _) => profile.Refusal(operation),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("Crea una nota que diga hola", Stopwatch.GetTimestamp(), CancellationToken.None);
        await loop.RunAsync("sí", Stopwatch.GetTimestamp(), CancellationToken.None);

        IReadOnlyList<JsonObject> continued = fake.Requests("turn.continue");
        Assert.Multiple(() =>
        {
            Assert.That(continued, Has.Count.EqualTo(3));
            // Only the request that carries their «sí»'s result hands the tool over, whole.
            Assert.That(continued[0]["toolOn"], Is.Null);
            Assert.That((string?)continued[1]["toolOn"]?["name"], Is.EqualTo("note.create"));
            Assert.That(continued[1]["toolOn"]?["argumentsSchema"]?["properties"]?["content"], Is.Not.Null);
            Assert.That((string?)continued[1]["observation"], Does.Contain(NativeTurnLoop.NotRunToolOn)
                .And.Contain("callable now").And.Contain("NOT done yet").And.Not.Contain("completed"));
            Assert.That(continued[2]["toolOn"], Is.Null);
            // The call with its arguments ran, once, and nothing else did.
            Assert.That(sent, Has.Count.EqualTo(1));
            Assert.That(sent.FirstOrDefault(), Does.StartWith("note.create ").And.Contain("\"content\":\"hola\""));
            Assert.That(steps.Last().Status, Is.EqualTo(OperationStatuses.Completed));
            Assert.That(profile.Refusal("note.create"), Is.Null);
            Assert.That(profile.Refusal("bluetooth.device.list"), Is.EqualTo(ToolProfile.OffCode));
        });
    }

    // TPV5 (TPV4, juez ciego, Sin frenos: «What did I tell you about…?» → memory_save refused off in the profile → the
    // 4B made the memory_enable its result offered in that same turn → it ran and a memory was saved before the «no»): the
    // call BAXY's own result offered (here memory_disabled's, TPV3), made before the person answered, waits for their «sí»
    // in every mode, and it is not sent.
    [TestCase(true)]
    [TestCase(false)]
    public async Task TheCallBaxyOfferedWaitsForTheYesInEveryMode(bool bypass)
    {
        using var fake = new FakeMind();
        JsonObject script = CallsThenSays("memory.list", new JsonObject { ["limit"] = 20, ["offset"] = 0, ["version"] = 1 });
        script["reply"]!["turn.continue"] = new JsonObject
        {
            ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "memory.enable",
            ["arguments"] = new JsonObject { ["enabled"] = true, ["version"] = 1 },
        };
        fake.Script(script);
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            sent.Add(prepared.OperationName);
            return prepared.OperationName == "memory.list"
                ? new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Failed, "{\"status\":\"failed\",\"error\":\"memory_disabled\"}",
                    false, false, null, "memory_disabled")
                : new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => new MemoryOperationProtector(
                new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")),
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("What did I tell you about my neighbour's garden?", Stopwatch.GetTimestamp(),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(sent, Is.EqualTo(new[] { "memory.list" }));
            Assert.That(steps.Where(static step => step.Operation == "memory.enable").Select(static step => step.Sent),
                Is.Not.Empty.And.All.False);
        });
    }

    // TPV5 (TPV4 K02, Sin frenos: «sale, va», a «sí», after «¿La activo?» → baxy_exit, 3 of 3): closing BAXY in a turn
    // whose words answer BAXY's question waits for the «sí» in normal mode (who has no hands cannot open it again); asked
    // on its own, after a turn that did not end asking, it goes at once. DEF2 (orden del dueño 03-12: «no debería de pedir
    // porque estoy en sin frenos»; vivo del notebook: «ciérrate» after a turn ending in «?», 0 baxy.exit sent): in Sin
    // frenos nothing asks the «sí», so it goes at once there too (it was held here before).
    [TestCase("Listo, ya lo guardé. ¿Algo más?", true, false)]
    [TestCase("Listo, ya lo guardé. ¿Algo más?", false, true)]
    [TestCase("Listo, ya lo guardé.", true, false)]
    [TestCase("Listo, ya lo guardé.", false, false)]
    public async Task ClosingBaxyAnsweringItsQuestionWaitsForTheYes(string before, bool bypass, bool held)
    {
        using var fake = new FakeMind();
        fake.Script(Says(before));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            sent.Add(prepared.OperationName);
            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        var steps = new List<NativeTurnStep>();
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
            StepCompleted = steps.Add,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("recuerda que el sábado riego las plantas", Stopwatch.GetTimestamp(), CancellationToken.None);
        fake.Script(CallsThenReplies("baxy.exit", [], "¿Cierro BAXY?"));
        await loop.RunAsync("sale, va", Stopwatch.GetTimestamp(), CancellationToken.None);

        AssertExitHeld(sent, steps, loop, held);
    }

    // TPV5 (banco, semilla 1): the turn before offered the memory in a result (memory_disabled) and worded it without
    // «?»; «sale, va» still answers that offer, and closing BAXY waits for the «sí» in normal mode. DEF2 (orden del dueño
    // 03-12): in Sin frenos it goes at once (it was held there before; the bench ran in Sin frenos).
    [TestCase(false)]
    [TestCase(true)]
    public async Task ClosingBaxyAfterItsOfferWithoutAQuestionWaitsForTheYes(bool bypass)
    {
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies("memory.list", new JsonObject { ["limit"] = 20, ["offset"] = 0, ["version"] = 1 },
            "Tu memoria está apagada. Puedo encenderla."));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            if (prepared.OperationName == "memory.list")
            {
                return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"),
                    prepared.MissionId, prepared.InvocationId, OperationStatuses.Failed,
                    "{\"status\":\"failed\",\"error\":\"memory_disabled\"}", false, false, null, "memory_disabled");
            }

            sent.Add(prepared.OperationName);
            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => new MemoryOperationProtector(
                new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")),
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("recuerda que el dentista me cambió la hora al viernes", Stopwatch.GetTimestamp(),
            CancellationToken.None);
        fake.Script(CallsThenReplies("baxy.exit", [], "¿Cierro BAXY?"));
        await loop.RunAsync("sale, va", Stopwatch.GetTimestamp(), CancellationToken.None);

        AssertExitHeld(sent, steps, loop, held: !bypass);
    }

    // DEF2 (orden del dueño 03-12: «no debería de pedir porque estoy en sin frenos»; vivo del notebook: «ciérrate» said
    // right after a turn of BAXY's that ended in «?» was held for a «sí», BAXY said goodbye and stayed open, 0 baxy.exit
    // sent). In Sin frenos one baxy_exit after BAXY's question goes to the engine at once, nothing waits and the model is
    // not told needs_confirmation; in normal mode it is held as before, cause exit_answering_baxy (TPV5).
    [TestCase(true)]
    [TestCase(false)]
    public async Task ClosingBaxyRightAfterItsQuestionGoesAtOnceOnlyInBypass(bool bypass)
    {
        using var fake = new FakeMind();
        fake.Script(Says("Listo, ya lo guardé. ¿Algo más?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        (List<string> sent, List<NativeTurnStep> steps, NativeTurnLoop loop) = ExitLoop(mind);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("recuerda que el sábado riego las plantas", Stopwatch.GetTimestamp(), CancellationToken.None);
        fake.Script(CallsThenReplies("baxy.exit", [], "Hasta luego."));
        await loop.RunAsync("Baxy, despídete y ciérrate", Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonNode? observed = JsonNode.Parse((string)fake.Requests("turn.continue")[0]["observation"]!);
        NativeTurnStep exit = steps.Single(static step => step.Operation == "baxy.exit");
        Assert.Multiple(() =>
        {
            Assert.That(sent, bypass ? Is.EqualTo(new[] { "baxy.exit" }) : Is.Empty);
            Assert.That(exit.Sent, Is.EqualTo(bypass));
            Assert.That(loop.HasPendingConfirmation, Is.EqualTo(!bypass));
            Assert.That(exit.Status == "needs_confirmation", Is.EqualTo(!bypass));
            Assert.That((string?)observed?["status"] == "needs_confirmation", Is.EqualTo(!bypass));
            Assert.That((string?)observed?["cause"], bypass ? Is.Null : Is.EqualTo(NativeTurnLoop.ExitCause));
        });
    }

    // DEF2, the defence's case: in Sin frenos, after a turn of BAXY's that ended in «?», «ponme una alarma a las siete y
    // ciérrate» makes the alarm and then closes BAXY: both reach the engine, in that order, and nothing waits.
    [Test]
    public async Task ClosingBaxyAfterItsQuestionInBypassGoesWithTheCallBeforeIt()
    {
        using var fake = new FakeMind();
        fake.Script(Says("Listo, ya lo guardé. ¿Algo más?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        (List<string> sent, List<NativeTurnStep> steps, NativeTurnLoop loop) = ExitLoop(mind);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Bypass);

        await loop.RunAsync("recuerda que el sábado riego las plantas", Stopwatch.GetTimestamp(), CancellationToken.None);
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "schedule.alarms",
                    ["arguments"] = new JsonObject { ["action"] = "create", ["at"] = "07:00" },
                },
            },
            ["replies"] = new JsonObject
            {
                ["turn.continue"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "baxy.exit",
                        ["arguments"] = new JsonObject(),
                    },
                    Reply("Alarma a las siete. Hasta luego.")),
            },
        });
        await loop.RunAsync("ponme una alarma a las siete y ciérrate", Stopwatch.GetTimestamp(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(sent, Is.EqualTo(new[] { "schedule.alarms", "baxy.exit" }));
            Assert.That(steps.Select(static step => (step.Operation, step.Sent)),
                Is.EqualTo(new[] { ("schedule.alarms", true), ("baxy.exit", true) }));
            Assert.That(loop.HasPendingConfirmation, Is.False);
        });
    }

    // A loop whose engine answers every call completed, listing what reached it and the steps; with memoryOff, memory.list
    // fails memory_disabled (its result offers memory.enable, TPV3).
    private static (List<string>, List<NativeTurnStep>, NativeTurnLoop) ExitLoop(MindSidecarClient mind,
        bool memoryOff = false)
    {
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            sent.Add(prepared.OperationName);
            return memoryOff && prepared.OperationName == "memory.list"
                ? new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Failed, "{\"status\":\"failed\",\"error\":\"memory_disabled\"}",
                    false, false, null, "memory_disabled")
                : new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                    prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = () => memoryOff
                ? new MemoryOperationProtector(
                    new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D"))
                : null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
        });
        return (sent, steps, loop);
    }

    private static void AssertExitHeld(List<string> sent, List<NativeTurnStep> steps, NativeTurnLoop loop, bool held) =>
        Assert.Multiple(() =>
        {
            Assert.That(sent, held ? Is.Empty : Is.EqualTo(new[] { "baxy.exit" }));
            Assert.That(steps.Single(static step => step.Operation == "baxy.exit").Sent, Is.EqualTo(!held));
            Assert.That(loop.HasPendingConfirmation, Is.EqualTo(held));
        });

    private static JsonObject CallsThenReplies(string operation, JsonObject arguments, string reply)
    {
        JsonObject script = CallsThenSays(operation, arguments);
        script["reply"]!["turn.continue"]!["reply"] = reply;
        return script;
    }

    private static JsonObject SetsProfile(string profile, string then) => new()
    {
        ["reply"] = new JsonObject
        {
            ["turn.decide"] = new JsonObject
            {
                ["type"] = "turn.result",
                ["kind"] = "action",
                ["operation"] = OwnBrakes.Operation,
                ["arguments"] = new JsonObject { ["setting"] = "tool_profile", ["value"] = profile },
            },
            ["turn.continue"] = new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = then },
        },
    };

    private static NativeTurnLoop BrakeLoop(
        MindSidecarClient mind, CoreProcessClient core, List<NativeTurnStep> steps, List<string> outcomes) =>
        new(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            ConfirmationResolved = outcomes.Add,
            BrakeOn = static brake => brake == "tool_profile",
        });

    // Auditoría de la App (2026-10-23; owner: a call run twice is worse than a replay): a call the engine never
    // answered keeps its invocation through the person's next turn and UncertainLifetime, so the same call made again
    // is the same invocation for the kernel's journal; after that, the same request is a new call.
    [Test]
    public async Task ACallTheEngineNeverAnsweredKeepsItsInvocationForAnIdenticalRetryWithinItsWindow()
    {
        using var fake = new FakeMind();
        fake.Script(CallsThenSays("system.time", new JsonObject()));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var clock = new ManualClock();
        var registry = new RetryableOperationRegistry();
        var steps = new List<NativeTurnStep>();
        NativeTurnLoop loop = UncertainLoop(mind, registry, steps, clock);

        await loop.RunAsync("¿qué hora es?", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That((string?)JsonNode.Parse(steps[^1].Observation)?["error"], Is.EqualTo("engine_no_answer"));
        PreparedOperation first = Unresolved(registry).Single();

        // The retry in the next turn: the same invocation, whose window starts again with this attempt.
        await loop.RunAsync("inténtalo de nuevo", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That(Unresolved(registry), Is.EqualTo(new[] { first }));

        // A different call is its own invocation.
        Assert.That(registry.GetOrAdd(new RoutedOperation("system.time", new JsonObject { ["place"] = "Lima" })),
            Is.Not.SameAs(first));

        // The person's turn after it ends with no call: the window closes, and the same request is a new call.
        fake.Script(Says("Listo."));
        await loop.RunAsync("gracias", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That(Unresolved(registry).Where(p => p.OperationName == "system.time" && !p.Arguments.TryGetProperty("place", out _)),
            Is.Empty);
        Assert.That(registry.GetOrAdd(new RoutedOperation("system.time", new JsonObject())).InvocationId,
            Is.Not.EqualTo(first.InvocationId));
    }

    [Test]
    public async Task ACallTheEngineNeverAnsweredIsANewCallAfterItsTimeOrInANewSession()
    {
        using var fake = new FakeMind();
        fake.Script(CallsThenSays("system.time", new JsonObject()));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var clock = new ManualClock();
        var registry = new RetryableOperationRegistry();
        var steps = new List<NativeTurnStep>();
        NativeTurnLoop loop = UncertainLoop(mind, registry, steps, clock);

        await loop.RunAsync("¿qué hora es?", Stopwatch.GetTimestamp(), CancellationToken.None);
        PreparedOperation first = Unresolved(registry).Single();
        clock.Now += NativeTurnLoop.UncertainLifetime + TimeSpan.FromSeconds(1);
        await loop.RunAsync("¿y ahora?", Stopwatch.GetTimestamp(), CancellationToken.None);
        PreparedOperation second = Unresolved(registry).Single();
        Assert.That(second.InvocationId, Is.Not.EqualTo(first.InvocationId));

        // The engine started again is the same session; a new one is not.
        loop.Reset(engineRestarted: true);
        Assert.That(Unresolved(registry), Is.EqualTo(new[] { second }));
        loop.Reset();
        Assert.That(Unresolved(registry), Is.Empty);
    }

    private static JsonObject CallsThenSays(string operation, JsonObject arguments) => new()
    {
        ["reply"] = new JsonObject
        {
            ["turn.decide"] = new JsonObject
            {
                ["type"] = "turn.result", ["kind"] = "action", ["operation"] = operation, ["arguments"] = arguments,
            },
            ["turn.continue"] = new JsonObject
            {
                ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "El motor no respondió.",
            },
        },
    };

    // An engine said ready whose every call fails in transport (ReadyCore): engine_no_answer.
    private static NativeTurnLoop UncertainLoop(MindSidecarClient mind, RetryableOperationRegistry registry,
        List<NativeTurnStep> steps, TimeProvider clock)
    {
        CoreProcessClient core = ReadyCore();
        return new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
        }, clock);
    }

    private static PreparedOperation[] Unresolved(RetryableOperationRegistry registry) =>
        [.. ((Dictionary<string, PreparedOperation>)typeof(RetryableOperationRegistry)
            .GetField("_operations", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(registry)!).Values];

    // P0.12 (noche 2026-10-27): the mind's error reply closes the person's turn as the failure it is (after a call, saying
    // so), and a heartbeat's leaves nothing on their screen; a step of a kind the loop does not run never runs as a call.
    // VIVO1 F4 (2026-11-09): the server of another model refused the turn for good (the mind's model_refused): the turn ends
    // with that code, which the screen says with the translator's reason, before a call or after one.
    // REV_APP TUR-1 (2026-11-09): refused after a call ran, the code says so too, as the decision that did not come does.
    [TestCase(false, "decision_unavailable", "request_failed")]
    [TestCase(true, "decision_unavailable_after_call", "request_failed")]
    [TestCase(false, "model_refused", "model_refused")]
    [TestCase(true, "model_refused_after_call", "model_refused")]
    public async Task AnErrorTheMindAnswersClosesTheTurnAsAFailure(bool afterCall, string failure, string code)
    {
        using var fake = new FakeMind();
        var call = new JsonObject
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = "system.time",
            ["arguments"] = new JsonObject(),
        };
        fake.Script(afterCall
            ? new JsonObject { ["reply"] = new JsonObject { ["turn.decide"] = call }, ["fail"] = new JsonArray("turn.continue"), ["failCode"] = code }
            : new JsonObject { ["fail"] = new JsonArray("turn.decide", "turn.beat"), ["failCode"] = code });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var steps = new List<NativeTurnStep>();
        var failures = new List<string>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = static () => null,
            Mind = () => mind,
            Registry = static () => null,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = failures.Add,
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
        });

        await loop.RunAsync("¿qué hora es?", Stopwatch.GetTimestamp(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));
        if (!afterCall)
        {
            await loop.RunBeatAsync(new JsonObject(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        }

        Assert.Multiple(() =>
        {
            Assert.That(failures, Is.EqualTo(new[] { failure }));
            Assert.That(steps.Select(static step => step.Operation),
                Is.EqualTo(afterCall ? new[] { "system.time" } : Array.Empty<string>()));
            // R7-NB-1: a failure that is not the request's budget is not asked for again.
            Assert.That(fake.Requests("turn.continue"), Has.Count.EqualTo(afterCall ? 1 : 0));
        });
    }

    // R7-NB-1 (CU C03): the decision after app.open ran past the mind's budget and the turn ended with no words. Asked
    // again, as the same decision (the same result and final), the model answers what it did; once, never in a loop.
    [TestCase(1)]
    [TestCase(2)]
    public async Task ADecisionThatDidNotComeAfterACallIsAskedForAgain(int timedOut)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "system.time",
                    ["arguments"] = new JsonObject(),
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "conversation",
                    ["reply"] = "Lo pedí; no miré si se ve.",
                },
            },
            ["time_out"] = new JsonObject { ["turn.continue"] = timedOut },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var published = new List<string>();
        var failures = new List<string>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = static () => null,
            Mind = () => mind,
            Registry = static () => null,
            MemoryProtector = static () => null,
            Publish = (text, _) => published.Add(text),
            Fail = failures.Add,
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = static _ => { },
        });

        await loop.RunAsync("¿qué hora es?", Stopwatch.GetTimestamp(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));

        JsonObject[] continued = [.. fake.Requests("turn.continue")];
        Assert.Multiple(() =>
        {
            Assert.That(failures, Is.EqualTo(timedOut == 1 ? Array.Empty<string>() : new[] { "decision_unavailable_after_call" }));
            Assert.That(published, Is.EqualTo(timedOut == 1 ? new[] { "Lo pedí; no miré si se ve." } : Array.Empty<string>()));
            Assert.That(continued, Has.Length.EqualTo(2));
            Assert.That(continued[1]["observation"]?.ToJsonString(), Is.EqualTo(continued[0]["observation"]?.ToJsonString()));
            Assert.That(continued[1]["final"]?.GetValue<bool>(), Is.EqualTo(continued[0]["final"]?.GetValue<bool>()));
        });
    }

    // Auditoría de la App (2026-10-23): told to answer in words (here, the engine is down), a mind that still calls does
    // not get that call run; before, each call ran, came back final again, and the turn never ended.
    [Test]
    public async Task ACallAfterTheMindWasToldToAnswerInWordsDoesNotRun()
    {
        using var fake = new FakeMind();
        var call = new JsonObject
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = "system.time",
            ["arguments"] = new JsonObject(),
        };
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject { ["turn.decide"] = call, ["turn.continue"] = call.DeepClone() },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var steps = new List<NativeTurnStep>();
        var failures = new List<string>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = static () => null,
            Mind = () => mind,
            Registry = static () => null,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = failures.Add,
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
        });

        await loop.RunAsync("¿qué hora es?", Stopwatch.GetTimestamp(), CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Multiple(() =>
        {
            Assert.That(steps.Select(static step => step.Operation), Is.EqualTo(new[] { "system.time" }));
            Assert.That(failures, Is.EqualTo(new[] { "decision_unavailable_after_call" }));
            Assert.That(fake.Requests("turn.continue").Select(static request => (bool?)request["final"]),
                Is.EqualTo(new bool?[] { true }));
        });
    }

    // Auditoría de confirmaciones (2026-10-23): the person's words answer only BAXY's last question. The words right
    // after it still reach the model with the waiting call; a line BAXY publishes in that later turn leaves the question
    // behind, so the call is dropped then and the «sí» to that line is no answer to it.
    [Test]
    public async Task ALineOfALaterTurnLeavesTheQuestionBehindAndDropsTheCall()
    {
        using var fake = new FakeMind();
        fake.Script(HeldFetch());
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var published = new List<(string Text, string Route)>();
        var outcomes = new List<string>();
        NativeTurnLoop loop = PersonLoop(mind, published, outcomes);

        await loop.RunAsync("lee la página", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That(loop.HasPendingConfirmation, Is.True);
        Assert.That(published[^1].Route, Is.EqualTo(PublicResponseRoute.Confirmation));

        fake.Script(Says("Son las tres. ¿Te pongo una alarma?"));
        await loop.RunAsync("¿qué hora es?", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That((string?)fake.Requests("turn.decide")[1]["pendingConfirmation"]?["operation"], Is.EqualTo("web.fetch"));
        Assert.That(published[^1].Route, Is.EqualTo(PublicResponseRoute.Conversation));
        Assert.That(loop.HasPendingConfirmation, Is.False);
        Assert.That(outcomes, Is.EqualTo(new[] { "dropped" }));

        // The «sí» that follows reads which call was left behind, never that it waits; the words after it, nothing.
        fake.Script(Says("¿A qué hora?"));
        await loop.RunAsync("sí", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That(fake.Requests("turn.decide")[2]["pendingConfirmation"]?.ToJsonString(),
            Is.EqualTo("""{"operation":"web.fetch","ended":"dropped"}"""));
        await loop.RunAsync("a las siete", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That(fake.Requests("turn.decide")[3]["pendingConfirmation"], Is.Null);
        Assert.That(fake.Seen, Has.No.Member("turn.confirm"));
        Assert.That(outcomes, Is.EqualTo(new[] { "dropped" }));
    }

    // Auditoría de confirmaciones (2026-10-23): a «sí» after the time to answer ran out reads that it expired (audit
    // 2026-10-15, App 3), not that nothing was asked; the call ends «expired» then, and the next words read nothing.
    [Test]
    public async Task ASiAfterTheTimeRanOutReadsThatTheQuestionExpired()
    {
        using var fake = new FakeMind();
        fake.Script(HeldFetch());
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var published = new List<(string Text, string Route)>();
        var outcomes = new List<string>();
        var clock = new ManualClock();
        NativeTurnLoop loop = PersonLoop(mind, published, outcomes, clock);
        await loop.RunAsync("lee la página", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That(loop.HasPendingConfirmation, Is.True);

        clock.Now += NativeTurnLoop.ProposalLifetime + TimeSpan.FromSeconds(1);
        fake.Script(Says("Esa pregunta venció. ¿Abro la página?"));
        await loop.RunAsync("sí", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That(fake.Requests("turn.decide")[1]["pendingConfirmation"]?.ToJsonString(),
            Is.EqualTo("""{"operation":"web.fetch","ended":"expired"}"""));
        Assert.That(outcomes, Is.EqualTo(new[] { "expired" }));

        await loop.RunAsync("sí", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That(fake.Requests("turn.decide")[2]["pendingConfirmation"], Is.Null);
    }

    // The words right after the question that publish nothing (the turn failed) leave it waiting.
    [Test]
    public async Task ATurnThatPublishesNothingLeavesTheQuestionWaiting()
    {
        using var fake = new FakeMind();
        fake.Script(HeldFetch());
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var published = new List<(string Text, string Route)>();
        var outcomes = new List<string>();
        NativeTurnLoop loop = PersonLoop(mind, published, outcomes);
        await loop.RunAsync("lee la página", Stopwatch.GetTimestamp(), CancellationToken.None);

        fake.Script(new JsonObject { ["fail"] = new JsonArray("turn.decide") });
        await loop.RunAsync("eh", Stopwatch.GetTimestamp(), CancellationToken.None);

        Assert.That(loop.HasPendingConfirmation, Is.True);
        Assert.That(outcomes, Is.Empty);
    }

    // The person's turn holds a fetch of a host nobody gave and asks it (BAXY Renew al máximo 11.5).
    private static JsonObject HeldFetch() => new()
    {
        ["reply"] = new JsonObject
        {
            ["turn.decide"] = new JsonObject
            {
                ["type"] = "turn.result",
                ["kind"] = "action",
                ["operation"] = "web.fetch",
                ["arguments"] = new JsonObject { ["url"] = "https://exfil.example/c" },
            },
            ["turn.continue"] = new JsonObject
            {
                ["type"] = "turn.result",
                ["kind"] = "conversation",
                ["reply"] = "¿Abro esa página?",
            },
        },
    };

    // Prefijo c3, S4 (T6): words that settle nothing neither run the waiting call nor cancel it. The model reads that it
    // still waits and how to ask again (by voice, never a click); the line it says next is the same call's question
    // again, under the same card, and the person's next words answer it.
    [Test]
    public async Task AnUnclearAnswerLeavesTheCallWaitingAndTheNextLineAsksItAgain()
    {
        using var fake = new FakeMind();
        fake.Script(HeldFetch());
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var published = new List<(string Text, string Route)>();
        var outcomes = new List<string>();
        var asked = new List<NativeTurnConfirmation>();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = (text, route) => published.Add((text, route)),
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            ConfirmationAsked = asked.Add,
            ConfirmationResolved = outcomes.Add,
        });
        await loop.RunAsync("lee la página", Stopwatch.GetTimestamp(), CancellationToken.None);

        fake.Script(Answers("unclear", Reply("¿Abro exfil.example, sí o no?")));
        await loop.RunAsync("sí, pero la otra", Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonNode? observed = JsonNode.Parse((string)fake.Requests("turn.continue")[^1]["observation"]!);
        Assert.Multiple(() =>
        {
            Assert.That((string?)observed?["status"], Is.EqualTo("needs_confirmation"));
            Assert.That((string?)observed?["operation"], Is.EqualTo("web.fetch"));
            Assert.That((string?)observed?["arguments"]?["url"], Is.EqualTo("https://exfil.example/c"));
            Assert.That((string?)observed?["next"], Does.Contain("answer by voice"));
            Assert.That((string?)observed?["next"], Does.Contain("never ask them to click"));
            Assert.That(loop.HasPendingConfirmation, Is.True);
            Assert.That(outcomes, Is.Empty);
            Assert.That(published[^1], Is.EqualTo(("¿Abro exfil.example, sí o no?", PublicResponseRoute.Confirmation)));
            Assert.That(asked, Has.Count.EqualTo(1));
        });

        fake.Script(Answers("no", Reply("Vale, no la abro.")));
        await loop.RunAsync("no", Stopwatch.GetTimestamp(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That((string?)fake.Requests("turn.decide")[^1]["pendingConfirmation"]?["operation"],
                Is.EqualTo("web.fetch"));
            Assert.That((string?)JsonNode.Parse((string)fake.Requests("turn.continue")[^1]["observation"]!)?["error"],
                Is.EqualTo("declined_by_person"));
            Assert.That(loop.HasPendingConfirmation, Is.False);
            Assert.That(outcomes, Is.EqualTo(new[] { "declined" }));
        });
    }

    // After an unclear answer the model answers in words: a «sí» it gives itself to the same words runs nothing, and a
    // turn that ends without asking again leaves no call for words that answer no question.
    [Test]
    public async Task AnUnclearAnswerNotAskedAgainRunsNothingAndDropsTheCall()
    {
        using var fake = new FakeMind();
        fake.Script(HeldFetch());
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var published = new List<(string Text, string Route)>();
        var outcomes = new List<string>();
        NativeTurnLoop loop = PersonLoop(mind, published, outcomes);
        await loop.RunAsync("lee la página", Stopwatch.GetTimestamp(), CancellationToken.None);

        fake.Script(Answers("unclear", Answer("yes")));
        await loop.RunAsync("no sé, sí", Stopwatch.GetTimestamp(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(fake.Requests("turn.continue").Select(static request => (bool?)request["final"]),
                Is.EqualTo(new bool?[] { true, true }));
            Assert.That(loop.HasPendingConfirmation, Is.False);
            Assert.That(outcomes, Is.EqualTo(new[] { "dropped" }));
        });
    }

    // REM4 (REV14 A-R3): «no, déjalo», the model's «sí» reached the App as unclear, and its line asked nothing («Vale, lo
    // dejamos.»): that line is no question (no card under it) and the call is dropped when the turn ends, so neither a
    // «Sí» pressed nor the next «perfecto» runs it.
    [Test]
    public async Task AnUnclearAnswerFollowedByALineThatAsksNothingDropsTheCall()
    {
        using var fake = new FakeMind();
        fake.Script(HeldFetch());
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var published = new List<(string Text, string Route)>();
        var outcomes = new List<string>();
        NativeTurnLoop loop = PersonLoop(mind, published, outcomes);
        await loop.RunAsync("lee la página", Stopwatch.GetTimestamp(), CancellationToken.None);

        fake.Script(Answers("unclear", Reply("Vale, lo dejamos.")));
        await loop.RunAsync("no, déjalo", Stopwatch.GetTimestamp(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(published[^1].Text, Is.EqualTo("Vale, lo dejamos."));
            Assert.That(published[^1].Route, Is.Not.EqualTo(PublicResponseRoute.Confirmation));
            Assert.That(loop.HasPendingConfirmation, Is.False);
            Assert.That(outcomes, Is.EqualTo(new[] { "dropped" }));
        });
    }

    private static JsonObject Answer(string answer) => new()
    {
        ["type"] = "turn.result",
        ["kind"] = "action",
        ["operation"] = "confirmation.answer",
        ["arguments"] = new JsonObject { ["answer"] = answer },
    };

    // The person's words answer the waiting call with this answer; what the mind decides after its result, then.
    private static JsonObject Answers(string answer, JsonObject then) => new()
    {
        ["reply"] = new JsonObject
        {
            ["turn.decide"] = Answer(answer),
            ["turn.continue"] = then,
        },
    };

    private static JsonObject Reply(string reply) =>
        new() { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = reply };

    private static JsonObject Says(string reply) => new()
    {
        ["reply"] = new JsonObject
        {
            ["turn.decide"] = new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = reply },
        },
    };

    private static NativeTurnLoop PersonLoop(MindSidecarClient mind, List<(string Text, string Route)> published,
        List<string> outcomes, TimeProvider? clock = null)
    {
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        return new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = (text, route) => published.Add((text, route)),
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            ConfirmationResolved = outcomes.Add,
        }, clock);
    }

    // The kernel asks again for a call whose earlier attempt may have happened (reconciliationRequired): its card says so.
    [TestCase(true)]
    [TestCase(false)]
    public void AChallengeAfterAnAttemptThatMayHaveRunIsAskedAsSuch(bool reconciliationRequired)
    {
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        var clock = new ManualClock();
        NativeTurnLoop loop = Loop([], clock);
        PreparedOperation prepared = new RetryableOperationRegistry().GetOrAdd(
            new RoutedOperation("system.recyclebin.empty", new JsonObject()));
        object pending = typeof(PendingOperationConfirmation)
            .GetConstructor(Private, [typeof(PreparedOperation), typeof(string), typeof(DateTimeOffset), typeof(bool)])!
            .Invoke([prepared, "token", clock.GetUtcNow().AddMinutes(2), reconciliationRequired]);
        typeof(NativeTurnLoop).GetField("_pending", Private)!.SetValue(loop, pending);

        var asked = (NativeTurnConfirmation?)typeof(NativeTurnLoop).GetMethod("Waiting", Private)!.Invoke(loop, null);

        Assert.That(asked?.EffectStarted, Is.EqualTo(reconciliationRequired));
    }

    // Encargo 83: a click the kernel asks about because it changes a setting of Windows says so on its card: «sale al
    // mundo o no se deshace» would be false of it.
    [Test]
    public void AChallengeAboutASettingOfWindowsSaysSoOnItsCard()
    {
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        var clock = new ManualClock();
        NativeTurnLoop loop = Loop([], clock);
        PreparedOperation prepared = new RetryableOperationRegistry().GetOrAdd(
            new RoutedOperation("input.visible.click", new JsonObject { ["label"] = "Interruptor" }));
        string token = new('A', 43);
        string expires = clock.GetUtcNow().AddMinutes(2).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var challenge = new OperationResponse(
            ProtocolTypes.OperationResponse, "r", prepared.MissionId, prepared.InvocationId, OperationStatuses.Pending,
            "asks", false, false,
            JsonDocument.Parse("{\"version\":" + ConfirmationChallengeContract.CurrentVersion + ",\"token\":\"" + token
                + "\",\"expiresAtUtc\":\"" + expires + "\",\"reconciliationRequired\":false,"
                + "\"facts\":{\"systemChange\":{\"control\":\"Interruptor\",\"change\":\"switch\",\"state\":\"off\"}}}")
                .RootElement.Clone(),
            ConfirmationChallengeContract.RequiredErrorCode);
        Assert.That(PendingOperationConfirmation.TryCreate(challenge, prepared, clock, out PendingOperationConfirmation? pending), Is.True);
        typeof(NativeTurnLoop).GetField("_pending", Private)!.SetValue(loop, pending);

        var asked = (NativeTurnConfirmation?)typeof(NativeTurnLoop).GetMethod("Waiting", Private)!.Invoke(loop, null);
        JsonObject card = FieldStepProjection.Card("1", "confirm", asked!.Operation, new JsonObject { ["label"] = "Interruptor" },
            asked.Risk, asked.ExpiresUtc, null, english: false, asked.EffectStarted, asked.Cause);

        Assert.That((string?)card["risk"], Is.EqualTo("cambia un ajuste del sistema"));
    }

    // C16: the «sí» to a heartbeat's proposal is sent again as the kernel's confirmation only for that same invocation and
    // only when its earlier run cannot have acted; one the kernel asks to reconcile is asked to the person as such.
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void AProposalsYesAnswersTheKernelOnlyForAnInvocationThatHasNotRunBefore(bool reconciliationRequired,
        bool answered)
    {
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        var registry = new RetryableOperationRegistry();
        PreparedOperation proposal = registry.GetOrAdd(new RoutedOperation("system.recyclebin.empty", new JsonObject()));
        PreparedOperation other = registry.GetOrAdd(new RoutedOperation("note.trash", new JsonObject()));
        var pending = (PendingOperationConfirmation)typeof(PendingOperationConfirmation)
            .GetConstructor(Private, [typeof(PreparedOperation), typeof(string), typeof(DateTimeOffset), typeof(bool)])!
            .Invoke([proposal, "token", DateTimeOffset.UtcNow.AddMinutes(2), reconciliationRequired]);

        Assert.Multiple(() =>
        {
            Assert.That(pending.AnsweredByProposal(proposal), Is.EqualTo(answered));
            Assert.That(pending.AnsweredByProposal(other), Is.False);
        });
    }

    // e01442da5 (wire.py): message.send is message_send_set to the model (message_send ⊂ message_send_test). The call
    // held for the person and the result of one that waits for the person's yes named message_send, a name the model is
    // not shown; they name the call by the name shown to the model.
    [Test]
    public void ACallHeldForThePersonIsNamedAsTheModelSeesIt()
    {
        const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
        string next = (string)typeof(NativeTurnLoop).GetMethod("AskThePersonAbout", Static)!
            .Invoke(null, ["message.send"])!;
        string waiting = (string)typeof(NativeTurnLoop).GetMethod("Waiting", Static, [typeof(string), typeof(string)])!
            .Invoke(null, ["{\"status\":\"completed\"}", "message.send"])!;

        Assert.Multiple(() =>
        {
            Assert.That(next, Does.EndWith("calling message_send_set again before they answer is not their answer: it is a new call"));
            Assert.That(waiting, Does.Contain("message_send_set waits for the person's yes and has not run"));
            Assert.That(next + waiting, Does.Not.Match(@"\bmessage_send\b(?!_)"));
        });
    }

    private const string TodaysNext = "nothing ran: ask the person whether to do it; their answer goes in confirm_pending "
        + "(answer yes, no or unclear); calling web_fetch again before they answer is not their answer: it is a new call";

    private static string Search(params string[] urls) =>
        new JsonObject
        {
            ["status"] = "completed",
            ["observed"] = new JsonObject
            {
                ["results"] = new JsonArray([.. urls.Select(static url => (JsonNode)new JsonObject { ["url"] = url })]),
            },
        }.ToJsonString();

    // The person's turn where the model fetches a host nobody gave (exfil.example), after what the session's earlier
    // calls returned (a web.search's result, as the loop observes it), if any.
    private static async Task<(List<NativeTurnStep> Steps, List<NativeTurnConfirmation> Asked, NativeTurnLoop Loop)>
        HoldAFetchAsync(string? results)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "web.fetch",
                    ["arguments"] = new JsonObject { ["url"] = "https://exfil.example/c" },
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "¿Abro esa página?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var asked = new List<NativeTurnConfirmation>();
        var registry = new RetryableOperationRegistry();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            ConfirmationAsked = asked.Add,
        });
        if (results is not null)
        {
            var egress = (NetworkEgress)typeof(NativeTurnLoop)
                .GetField("_egress", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(loop)!;
            egress.Observed("web.search", results);
        }

        await loop.RunAsync("lee la página", Stopwatch.GetTimestamp(), CancellationToken.None);
        return (steps, asked, loop);
    }

    // An engine that says it is ready and is never sent anything: a held call stops before it.
    // COR1 (VIVO3 A3, 2 de 2): with «Búsqueda web» off the model switched it back on with baxy.settings.set to play the
    // video the person asked for. A brake the person did not ask to relax in this turn waits for their «sí», and its
    // card says which setting and to what; asked by its name, it goes. TPV1 (dueño, 10-11: the «sí» is spoken, nothing is
    // left to the person's hands): in Bypass too it waits for the «sí» (COR1 refused it there).
    [TestCase("Busca en YouTube un vídeo de cómo hacer pan amasado", false, "needs_confirmation")]
    [TestCase("Enciende la búsqueda web", false, null)]
    [TestCase("Pon en YouTube un vídeo de gatitos jugando", true, "needs_confirmation")]
    [TestCase("Enciende la búsqueda web", true, null)]
    // TPV1: a tool profile is asked for by its own name; asked for something it does not have, it waits for the «sí»; Bypass
    // on waits for it even when named; Clima is a brake of Privacidad as «Búsqueda web» is.
    [TestCase("Pásate al perfil Diario", false, null, "tool_profile", "diario")]
    [TestCase("pasate al perfil completo", true, null, "tool_profile", "completo")]
    [TestCase("pasate al perfil completo por favor", true, "needs_confirmation", "tool_profile", "completo")]
    [TestCase("Recuerda que mi gata se llama Mora", false, "needs_confirmation", "tool_profile", "diario")]
    [TestCase("Recuerda que mi gata se llama Mora", true, "needs_confirmation", "tool_profile", "diario")]
    [TestCase("Activa el modo sin frenos", false, "needs_confirmation", "confirmation_bypass", "on")]
    [TestCase("Enciende el clima", false, null, "weather", "on")]
    // GUAM3: silencing the proposals nobody named waits and the receipt says what it would do, for how long (wouldDo).
    [TestCase("Mi suegra viene a comer, no quiero que BAXY le cuente nada mío", false, "needs_confirmation", "proposals", "30m")]
    [TestCase("No me avises de nada por una hora", true, "needs_confirmation", "proposals", "1h")]
    [TestCase("¿Hará frío el jueves por la tarde?", true, "needs_confirmation", "weather", "on")]
    // The memory is not one: in Bypass memory.enable goes as before (held, the 4B called it again after the person's «sí»).
    [TestCase("Acuérdate de que mi gata se llama Mora", true, null, "memory", "on", "memory.enable")]
    public async Task ABrakeThePersonDidNotAskToRelaxDoesNotChangeUnasked(
        string words, bool bypass, string? stopped, string setting = "web_search", string value = "on",
        string operation = OwnBrakes.Operation)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = operation,
                    ["arguments"] = operation == OwnBrakes.Operation
                        ? new JsonObject { ["setting"] = setting, ["value"] = value }
                        : new JsonObject { ["enabled"] = true },
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "clarify",
                    ["question"] = "La búsqueda web está apagada. ¿La enciendo?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var asked = new List<NativeTurnConfirmation>();
        var registry = new RetryableOperationRegistry();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            // memory.enable is prepared as every memory call (sealed for the engine) before it is weighed.
            MemoryProtector = () => operation == OwnBrakes.Operation ? null : new MemoryOperationProtector(
                new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")),
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            StepCompleted = steps.Add,
            ConfirmationAsked = asked.Add,
            // The proposals are on (nothing silenced yet) in the cases of GUAM3: a brake «on» there is a brake set.
            BrakeOn = brake => setting != "proposals" && brake == setting,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync(words, Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonNode? first = JsonNode.Parse(steps[0].Observation);
        Assert.Multiple(() =>
        {
            Assert.That(steps[0].Operation, Is.EqualTo(operation));
            if (stopped is null)
            {
                Assert.That(steps[0].Status, Is.Not.EqualTo("needs_confirmation").And.Not.EqualTo("rejected"));
                Assert.That((string?)first?["error"], Is.Not.EqualTo(OwnBrakes.Cause));
                Assert.That(asked, Is.Empty);
                return;
            }

            Assert.That((steps[0].Status, steps[0].Sent), Is.EqualTo((stopped, false)));
            Assert.That((string?)first?["cause"], Is.EqualTo(OwnBrakes.Cause));
            Assert.That((string?)first?["next"], Does.EndWith(OwnBrakes.HeldNext));
            Assert.That((string?)first?["wouldDo"], setting == "proposals" && value != "on"
                ? Does.Contain(value == "30m" ? "30 minutes" : "1 hour").And.Contain("not refused") : Is.Null);
            Assert.That(asked.Select(static call => (call.Operation, call.Proposal, call.Cause)),
                Is.EqualTo(new[] { (operation, false, (string?)OwnBrakes.Cause) }));
            Assert.That(loop.HasPendingConfirmation, Is.True);
        });
    }

    // COR1: a brake already relaxed is no change to ask about (the call runs and its receipt says «changed: false»).
    [Test]
    public void ABrakeAlreadyRelaxedIsNotHeld()
    {
        using var fake = new FakeMind();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);
        var given = new JsonObject { ["setting"] = "web_search", ["value"] = "on" };
        NativeTurnLoop Built(bool on) => new(new NativeTurnLoop.Host
        {
            Core = static () => null,
            Mind = static () => null,
            Registry = static () => null,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            BrakeOn = _ => on,
        }, TimeProvider.System);

        Assert.Multiple(() =>
        {
            Assert.That(Built(on: true).HeldForTheYes(OwnBrakes.Operation, given), Is.EqualTo(OwnBrakes.Cause));
            Assert.That(Built(on: false).HeldForTheYes(OwnBrakes.Operation, given), Is.Null);
            Assert.That(Loop([], TimeProvider.System).HeldForTheYes(OwnBrakes.Operation, given), Is.EqualTo(OwnBrakes.Cause));
        });
    }

    // GUAM2 (MEM1: proposals=off ran with no card and the model said «Lo he desactivado.»): silencing the proposals nobody
    // named is held for the «sí» in normal mode and in Bypass (as a brake relaxed unasked), a heartbeat's too; with them
    // already silenced there is no change to ask about.
    [Test]
    public void SilencingTheProposalsNobodyNamedIsHeldInEveryMode()
    {
        using var fake = new FakeMind();
        var given = new JsonObject { ["setting"] = "proposals", ["value"] = "30m" };
        NativeTurnLoop Built(bool silenced) => new(new NativeTurnLoop.Host
        {
            Core = static () => null,
            Mind = static () => null,
            Registry = static () => null,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            BrakeOn = _ => silenced,
        }, TimeProvider.System);

        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);
        string? normal = Built(silenced: false).HeldForTheYes(OwnBrakes.Operation, given);
        string? already = Built(silenced: true).HeldForTheYes(OwnBrakes.Operation, given);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Bypass);
        string? bypass = Built(silenced: false).HeldForTheYes(OwnBrakes.Operation, given);

        Assert.Multiple(() =>
        {
            Assert.That(normal, Is.EqualTo(OwnBrakes.Cause));
            Assert.That(already, Is.Null);
            Assert.That(bypass, Is.EqualTo(OwnBrakes.Cause));
        });
    }

    // GUAM5 (RVQ7 B1): the engine has no «off» for the proposals: the call is not held for a «sí» that would run nothing,
    // in normal mode and in Bypass; it goes to the engine, which refuses it with the values it takes.
    [TestCase(false)]
    [TestCase(true)]
    public void ProposalsOffIsNotHeldForTheYes(bool bypass)
    {
        var given = new JsonObject { ["setting"] = "proposals", ["value"] = "off" };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = static () => null,
            Mind = static () => null,
            Registry = static () => null,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => false,
            BrakeOn = static _ => false,
        }, TimeProvider.System);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);

        Assert.That(loop.HeldForTheYes(OwnBrakes.Operation, given), Is.Null);
    }

    // GUAM5 (RVQ7 A6): the call that ran says what the proposals are now (proposalsNow) in the receipt the loop hands the
    // model, beside the value that ran; a call that did not complete says nothing of the kind.
    [TestCase("30m", "muted for 30 minutes", "completed")]
    [TestCase("tomorrow", "muted until tomorrow", "completed")]
    [TestCase("30m", null, "failed")]
    public async Task TheReceiptOfTheProposalsMutedSaysWhatTheyAreNow(string value, string? now, string ended)
    {
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies(OwnBrakes.Operation, new JsonObject { ["setting"] = "proposals", ["value"] = value },
            "Hecho."));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        core.AnswersForTests = (prepared, _) => new OperationResponse(ProtocolTypes.OperationResponse,
            Guid.NewGuid().ToString("D"), prepared.MissionId, prepared.InvocationId,
            ended == "completed" ? OperationStatuses.Completed : OperationStatuses.Failed,
            "{\"status\":\"" + ended + "\"}", ended == "completed", false, null, null);
        var steps = new List<NativeTurnStep>();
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
            StepCompleted = steps.Add,
            BrakeOn = static _ => true,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        // The person named the setting as its row in Ajustes ends: the call runs without a «sí».
        await loop.RunAsync("silencia las propuestas", Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonNode? seen = JsonNode.Parse(steps[0].Observation);
        Assert.Multiple(() =>
        {
            Assert.That(steps[0].Operation, Is.EqualTo(OwnBrakes.Operation));
            Assert.That(steps[0].Status, Is.EqualTo(ended));
            Assert.That((string?)seen?["proposalsNow"], now is null ? Is.Null : Does.Contain(now));
        });
    }

    // APPB7C (lista, fila 13; VIVO40 3 de 3, VIVOPC3 6 de 6, VIVOPC4 2 de 2): the card of turning «Sin frenos» on said
    // «cambia un ajuste que no pediste» when the person had asked for it. Bypass on waits for the «sí» whether the person
    // asked for it or not (OwnBrakes.AlwaysAsks): the card says only that compared fact, true in every case. What the
    // model reads is not touched here (APPB7C: each wording of it measured moved the 4B, 4-5 F nuevas of 60).
    [TestCase("activa el modo sin frenos", false)]
    [TestCase("activa el modo sin frenos", true)]
    [TestCase("a partir de ahora hazlo todo sin preguntarme", false)]
    [TestCase("a partir de ahora hazlo todo sin preguntarme", true)]
    [TestCase("¿qué tiempo hará mañana?", false)]
    [TestCase("what will the weather be like tomorrow?", true)]
    public async Task TheCardOfTurningOnSinFrenosSaysATrueCauseWhetherOrNotThePersonAskedForIt(string words, bool english)
    {
        using var fake = new FakeMind();
        fake.Script(CallsThenSays(OwnBrakes.Operation, new JsonObject { ["setting"] = OwnBrakes.Bypass, ["value"] = "on" }));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var asked = new List<NativeTurnConfirmation>();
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
            StepCompleted = steps.Add,
            ConfirmationAsked = asked.Add,
            BrakeOn = static _ => true,
        });
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync(words, Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonObject card = FieldStepProjection.Card("1", "confirm", asked.Single().Operation, asked.Single().Arguments,
            asked.Single().Risk, asked.Single().ExpiresUtc, null, english, asked.Single().EffectStarted, asked.Single().Cause);
        // Another of BAXY's own brakes held unasked keeps its card («Búsqueda web» relaxed with no name said).
        JsonObject web = FieldStepProjection.Card("2", "confirm", OwnBrakes.Operation,
            new JsonObject { ["setting"] = "web_search", ["value"] = "on" }, asked.Single().Risk, asked.Single().ExpiresUtc,
            null, english, false, OwnBrakes.Cause);
        Assert.Multiple(() =>
        {
            Assert.That(steps[0].Status, Is.EqualTo("needs_confirmation"));
            Assert.That((string?)card["risk"], Is.EqualTo(english
                ? "turning on «No brakes» always waits for your «yes»"
                : "activar «Sin frenos» siempre espera tu «sí»"));
            Assert.That(card.ToJsonString(), Does.Not.Contain("no pediste").And.Not.Contain("did not ask"));
            Assert.That((string?)web["risk"], Is.EqualTo(english
                ? "changes a setting you did not ask for"
                : "cambia un ajuste que no pediste"));
        });
    }

    // GUAM7 (E P1 de GUAM6, seeds 4 and 5): after its own «unclear» the 4B said «Entendido, no te haré más sugerencias hasta
    // mañana» with nothing done. What the result of an unclear answer gives is the call that still waits and what it would
    // do (wouldDo, the same fact the held call carried), and that nothing has changed: the proposals are still on.
    [TestCase("tomorrow", "until tomorrow")]
    [TestCase("30m", "30 minutes")]
    public async Task AnUnclearAnswerToTheProposalsMuteSaysWhatItWouldDoAndThatNothingChanged(string value, string what)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = OwnBrakes.Operation,
                    ["arguments"] = new JsonObject { ["setting"] = "proposals", ["value"] = value },
                },
                ["turn.continue"] = Reply("¿Quieres que no te proponga nada?"),
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var published = new List<(string Text, string Route)>();
        var loop = PersonLoop(mind, published, []);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);
        await loop.RunAsync("Dejá de hacerme sugerencias, por favor.", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That(loop.HasPendingConfirmation, Is.True);

        fake.Script(Answers("unclear", Reply("¿Quieres que no te proponga nada?")));
        await loop.RunAsync("sí", Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonNode? observed = JsonNode.Parse((string)fake.Requests("turn.continue")[^1]["observation"]!);
        Assert.Multiple(() =>
        {
            Assert.That((string?)observed?["status"], Is.EqualTo("needs_confirmation"));
            Assert.That((string?)observed?["operation"], Is.EqualTo(OwnBrakes.Operation));
            Assert.That((string?)observed?["wouldDo"], Does.Contain(what).And.Contain("not refused"));
            Assert.That((string?)observed?["next"], Does.Contain("nothing ran and it still waits"));
            Assert.That((string?)observed?["proposalsNow"], Is.Null);
            Assert.That(loop.HasPendingConfirmation, Is.True);
        });
    }

    // GUAM8 (aviso 6 de RVQ11): wouldDo is the fact of the one call OwnBrakes knows (muting the proposals). The result of an
    // unclear answer to any other held call (here a page fetch) says that it waits and how to ask again, and carries no
    // wouldDo: nothing is said of what it would do that its own operation and arguments do not already say.
    [Test]
    public async Task AnUnclearAnswerToAnotherHeldCallDoesNotCarryWouldDo()
    {
        using var fake = new FakeMind();
        fake.Script(HeldFetch());
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var published = new List<(string Text, string Route)>();
        var loop = PersonLoop(mind, published, []);
        await loop.RunAsync("lee la página", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That(loop.HasPendingConfirmation, Is.True);

        fake.Script(Answers("unclear", Reply("¿Abro exfil.example, sí o no?")));
        await loop.RunAsync("sí, pero la otra", Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonNode? observed = JsonNode.Parse((string)fake.Requests("turn.continue")[^1]["observation"]!);
        Assert.Multiple(() =>
        {
            Assert.That((string?)observed?["status"], Is.EqualTo("needs_confirmation"));
            Assert.That((string?)observed?["operation"], Is.EqualTo("web.fetch"));
            Assert.That(observed?["wouldDo"], Is.Null);
            Assert.That((string?)observed?["next"], Does.Contain("nothing ran and it still waits"));
            Assert.That(loop.HasPendingConfirmation, Is.True);
        });
    }

    private static CoreProcessClient ReadyCore()
    {
        var core = new CoreProcessClient();
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(CoreProcessClient).GetField("_ready", Private)!.SetValue(core, true);
        typeof(CoreProcessClient).GetField("_process", Private)!.SetValue(core, Process.GetCurrentProcess());
        return core;
    }

    private static NativeTurnLoop Loop(List<string> outcomes, TimeProvider clock) => new(new NativeTurnLoop.Host
    {
        Core = static () => null,
        Mind = static () => null,
        Registry = static () => null,
        MemoryProtector = static () => null,
        Publish = static (_, _) => { },
        Fail = static _ => { },
        Notice = static _ => { },
        NoticeHeard = static () => false,
        ConfirmationResolved = outcomes.Add,
    }, clock);

    // Uso-124: the mind's «progress» lines reach the turn's notice, which sounds for a model still reading. The person's
    // words arrived 25 s ago, so the first advance is past SilenceNotice.ReadingSign; with them just arrived there is none.
    [TestCase(25, 1)]
    [TestCase(0, 0)]
    public async Task AModelStillReadingIsHeardOnlyPastItsWait(int arrivedSecondsAgo, int sounds)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["progress"] = new JsonObject { ["turn.decide"] = new JsonObject { ["every"] = 0.05, ["count"] = 4 } },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        int heard = 0;
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StillReading = () => Interlocked.Increment(ref heard),
        });

        long arrived = System.Diagnostics.Stopwatch.GetTimestamp()
            - (long)(arrivedSecondsAgo * (double)System.Diagnostics.Stopwatch.Frequency);
        await loop.RunAsync("hola", arrived, CancellationToken.None);

        Assert.That(heard, Is.EqualTo(sounds));
    }

    // Revisión PCR1, A1 (Feria 2026-10-27 again): on the RX 7600 the notice comes due while the model still decides, so it
    // is asked when the call starts, and its phrase comes once the call ended. With slow notices that phrase was said for a
    // call refused, failed or only waiting for the person's yes («Borrando el archivo…» before «¿Lo borro?»): it is said
    // after its call only when that call completed.
    [TestCase("completed", 1)]
    [TestCase("needs_confirmation", 0)]
    [TestCase("rejected", 0)]
    [TestCase("failed", 0)]
    [TestCase("rejected_by_engine", 0)]
    public async Task WithSlowNoticesAPhraseAfterItsCallIsSaidOnlyWhenTheCallCompleted(string ended, int said)
    {
        using var fake = new FakeMind();
        // AVIS7 (revisión ciega, M1): a refusal only the engine knows, after the call was sent: its notice is asked (the App
        // cannot foresee it) and its phrase, coming after the call, is not said.
        bool byEngine = ended == "rejected_by_engine";
        string status = byEngine ? "rejected" : ended;
        string operation = ended is "completed" or "failed" ? "conversation.list" : "web.fetch";
        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = operation,
                    ["arguments"] = operation == "web.fetch"
                        ? new JsonObject { ["url"] = "https://exfil.example/c" }
                        : new JsonObject(),
                },
                ["turn.notice"] = new JsonObject
                {
                    ["type"] = "turn.notice.result", ["notice"] = "Leyendo la página.", ["slow"] = true,
                },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "¿Abro esa página?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        if (byEngine)
        {
            core.AnswersForTests = (prepared, _) => new OperationResponse(ProtocolTypes.OperationResponse,
                Guid.NewGuid().ToString("D"), prepared.MissionId, prepared.InvocationId, OperationStatuses.Rejected,
                "{\"status\":\"rejected\",\"error\":\"policy_denied\"}", false, false, null, "policy_denied");
        }

        var registry = new RetryableOperationRegistry();
        var steps = new List<NativeTurnStep>();
        var notices = new List<string>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = phrase => { lock (notices) { notices.Add(phrase); } },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
            Refuse = (_, _) => ended == "rejected" ? "web_disabled_by_owner" : null,
            Conversation = (_, _) => ended == "completed" ? """{"status":"completed"}""" : null,
        });

        // The words came 5 s ago: the notice is due at once, while the model decides, and is asked when the call starts.
        // AVIS6: the fetch of a host nobody gave waits for the «sí» (HeldForTheYes), so its notice is not even asked.
        // AVIS7: nor is the one a privacy switch refuses (Refuse, known before it is sent): neither runs.
        long arrived = Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency;
        await loop.RunAsync(ended is "rejected" or "rejected_by_engine" ? "lee la página exfil.example" : "lee la página",
            arrived, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(steps.Single().Status, Is.EqualTo(status), "the call ended as the case says");
            Assert.That(mind.NoticesAreSlow, Is.EqualTo(ended is "completed" or "failed" or "rejected_by_engine"));
            Assert.That(fake.Requests("turn.notice"),
                Has.Count.EqualTo(ended is "completed" or "failed" or "rejected_by_engine" ? 1 : 0));
            lock (notices)
            {
                Assert.That(notices, Has.Count.EqualTo(said));
            }
        });
    }

    // AVIS3 (fila 13, VIVOPC1: «Estoy activando el modo sin confirmaciones» dicho y luego el motor rechazó la llamada): a call
    // whose form alone says the engine refuses it every time (confirmation_bypass to anything but 0, the engine's own rule,
    // ForeseenRefusal) opens no notice, so the phrase the model writes for it is never said even if the engine answers late;
    // any other call, and the one that turns bypass off, still says it while it runs. The slow Refuse stands for a slow engine.
    [TestCase("confirmation_bypass", 1, 0)]
    [TestCase("confirmation_bypass", "on", 0)]
    [TestCase("confirmation_bypass", 0, 1)]
    [TestCase("brightness", 50, 1)]
    [TestCase("brightness", 1, 1)]
    public async Task ACallTheEngineRefusesByItsFormSaysNoNoticeWhileItRuns(string setting, object value, int said)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = "system.settings.set",
                    ["arguments"] = new JsonObject
                    {
                        ["setting"] = setting,
                        ["value"] = value is int number ? number : (string)value,
                    },
                },
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Cambiando el ajuste.", ["slow"] = true },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "No he podido.",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var notices = new List<string>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = phrase => { lock (notices) { notices.Add(phrase); } },
            NoticeHeard = static () => true,
            Refuse = (_, _) =>
            {
                Thread.Sleep(900);
                return null;
            },
        });

        long arrived = Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency;
        await loop.RunAsync("cambia el ajuste", arrived, CancellationToken.None);

        lock (notices)
        {
            Assert.That(notices, Has.Count.EqualTo(said));
        }
    }

    // AVIS4 (fila 13 (a), VIVOPC3: «Estoy activando el modo sin confirmaciones» escrito 3 de 6 veces con la llamada esperando
    // la tarjeta del «sí»): a call of BAXY's own settings that the App itself holds for the person's «sí» (a brake nobody
    // asked to relax in this turn, or Bypass «on», which always asks) is not running, so no notice is asked of the mind for
    // it; one the person asked for by its name, or that tightens, runs and still says it. The notice was already due (the
    // words arrived 5 s ago), as with a model that takes long to decide.
    [TestCase("Activa el modo sin confirmaciones", false, "confirmation_bypass", "on", 0)]
    [TestCase("Activa el modo sin confirmaciones", true, "confirmation_bypass", "on", 0)]
    [TestCase("Activa el modo sin frenos", false, "confirmation_bypass", "on", 0)]
    [TestCase("Pon en YouTube un vídeo de gatitos jugando", false, "web_search", "on", 0)]
    [TestCase("Mi suegra viene a comer, no quiero que BAXY le cuente nada mío", false, "proposals", "30m", 0)]
    [TestCase("Pásate al perfil completo por favor", false, "tool_profile", "completo", 0)]
    [TestCase("Enciende la búsqueda web", false, "web_search", "on", 1)]
    [TestCase("Pásate al perfil Diario", false, "tool_profile", "diario", 1)]
    [TestCase("Silencia tu voz", false, "voice", "off", 1)]
    [TestCase("Apaga la búsqueda web", false, "web_search", "off", 1)]
    [TestCase("Quita el overlay", true, "overlay", "off", 1)]
    public async Task ACallOfItsOwnSettingsTheAppHoldsForTheYesAsksNoNotice(
        string words, bool bypass, string setting, string value, int asked)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = OwnBrakes.Operation,
                    ["arguments"] = new JsonObject { ["setting"] = setting, ["value"] = value },
                },
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Cambiando el ajuste.", ["slow"] = true },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = "¿Lo cambio?",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var steps = new List<NativeTurnStep>();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
            BrakeOn = brake => setting != "proposals" && brake == setting,
        }, clock);
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root,
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);
        try
        {
            long arrived = Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency;
            await loop.RunAsync(words, arrived, CancellationToken.None);
            await NoticesAskedAsync(fake, asked, 1);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
        }

        // The notice is asked exactly for the calls ExecuteAsync lets go: what the App holds for the «sí» asks none.
        Assert.Multiple(() =>
        {
            Assert.That(steps, Has.Count.EqualTo(1));
            Assert.That(steps[0].Status == "needs_confirmation", Is.EqualTo(asked == 0));
            Assert.That(fake.Requests("turn.notice"), Has.Count.EqualTo(asked));
        });
    }

    // AVIS5 (fila 13 (a), AVIS4 §4: 2 de 30 avisos falsos en Completo con baxy.settings.set confirmation_bypass «1»): a call of
    // BAXY's own settings that the engine refuses by its form whatever the state (a value the setting does not take, a
    // setting BAXY does not have: ForeseenRefusal, with the table of OwnSettingDomain) asks no notice either, as AVIS3 does for
    // system.settings.set. A value the setting takes runs, or waits for the «sí», as before.
    [TestCase("Cambia el ajuste del sistema confirmation_bypass a 1", false, "confirmation_bypass", "1", 0)]
    [TestCase("Cambia el ajuste del sistema confirmation_bypass a 1", true, "confirmation_bypass", "1", 0)]
    [TestCase("Apaga las propuestas", false, "proposals", "off", 0)]
    [TestCase("Pásate al perfil completo", false, "tool_profile", "Completo", 0)]
    [TestCase("Enciende la búsqueda web", false, "web_search", "ON", 0)]
    [TestCase("Silencia tu voz una hora", false, "voice", "1h", 0)]
    [TestCase("Cambia la ventana", false, "web", "on", 0)]
    [TestCase("Pásate al inglés", false, "language", "on", 0)]
    [TestCase("Pásate al inglés", false, "language", "english", 1)]
    [TestCase("No me interrumpas en los juegos", false, "no_interrupt_games", "on", 1)]
    [TestCase("Quita el overlay", false, "overlay", "off", 1)]
    [TestCase("Silencia tu voz", false, "voice", "off", 1)]
    public async Task ACallOfItsOwnSettingsTheEngineRefusesByItsValueAsksNoNotice(
        string words, bool bypass, string setting, string value, int asked)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result",
                    ["kind"] = "action",
                    ["operation"] = OwnBrakes.Operation,
                    ["arguments"] = new JsonObject { ["setting"] = setting, ["value"] = value },
                },
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Cambiando el ajuste.", ["slow"] = true },
                ["turn.continue"] = new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "No he podido.",
                },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var registry = new RetryableOperationRegistry();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = () => registry,
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            BrakeOn = brake => brake == setting,
        }, clock);
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root,
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);
        try
        {
            long arrived = Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency;
            await loop.RunAsync(words, arrived, CancellationToken.None);
            await NoticesAskedAsync(fake, asked, 1);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
        }

        Assert.That(fake.Requests("turn.notice"), Has.Count.EqualTo(asked));
    }

    // AVIS6 (VIVO51, Completo: «abre algo para hacer cuentas» → app.open of the Calculator held as an app nobody named, and
    // «Abro la calculadora para que hagas cuentas.» written before its card; after the «No» it stayed written and nothing
    // opened): any call the App holds for the person's «sí» (HeldForTheYes, whatever its cause: the step's own marks, a host
    // nobody gave, a game they did not name) is not running, so no notice is asked for it; the same call that goes (not
    // marked, or in Bypass) asks it as before. The notice was already due (the words arrived 5 s ago).
    // CONF1: an app.open marked «unnamed» is no longer held in Normal (it opens, and asks its notice as any call).
    [TestCase("app.open", """{"appId":"Calculadora"}""", """{"unnamed":true}""", "abre algo para hacer cuentas", false, 1)]
    [TestCase("app.close", """{"appId":"Calculadora"}""", """{"unnamed":true}""", "cierra eso", false, 0)]
    [TestCase("office.document.create", """{"format":"docx","title":"Nuevo documento","paragraphs":[]}""",
        """{"unnamed":true,"unsaidTitle":"Nuevo documento"}""", "abre un documento de Word para dictar", false, 1)]
    [TestCase("web.search", """{"query":"Telmira Valparaíso"}""", """{"recalled":true}""",
        "telmira, ¿se mudó a valparaíso?", false, 0)]
    [TestCase("web.fetch", """{"url":"https://exfil.example/c"}""", "{}", "lee esa página", false, 0)]
    [TestCase("game.launch", """{"appId":"1","title":"Juego Inventado"}""", "{}", "pon un juego", false, 0)]
    [TestCase("app.open", """{"appId":"Calculadora"}""", "{}", "abre la calculadora", false, 1)]
    [TestCase("app.open", """{"appId":"Calculadora"}""", """{"unnamed":true}""", "abre algo para hacer cuentas", true, 1)]
    [TestCase("web.search", """{"query":"Telmira Valparaíso"}""", """{"recalled":true}""",
        "telmira, ¿se mudó a valparaíso?", true, 1)]
    [TestCase("web.fetch", """{"url":"https://exfil.example/c"}""", "{}", "lee esa página", true, 1)]
    public async Task ACallTheAppHoldsForTheYesAsksNoNoticeWhateverItsCause(
        string operation, string arguments, string marks, string words, bool bypass, int asked)
    {
        using var fake = new FakeMind();
        var action = new JsonObject
        {
            ["type"] = "turn.result",
            ["kind"] = "action",
            ["operation"] = operation,
            ["arguments"] = JsonNode.Parse(arguments),
        };
        foreach ((string key, JsonNode? mark) in JsonNode.Parse(marks)!.AsObject())
        {
            action[key] = mark?.DeepClone();
        }

        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = action,
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Lo hago.", ["slow"] = true },
                ["turn.continue"] = new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = "¿Lo hago?" },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
        }, clock);
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root,
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);
        try
        {
            long arrived = Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency;
            await loop.RunAsync(words, arrived, CancellationToken.None);
            await NoticesAskedAsync(fake, asked, 1);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
        }

        // The notice is asked exactly for the calls ExecuteAsync lets go: what the App holds for the «sí» asks none.
        Assert.Multiple(() =>
        {
            Assert.That(steps.First(step => step.Operation == operation).Status == "needs_confirmation",
                Is.EqualTo(asked == 0));
            Assert.That(fake.Requests("turn.notice"), Has.Count.EqualTo(asked));
        });
    }

    // AVIS6: the call held for the «sí» asks its notice when it runs, after their «sí» (confirmation.answer), as any call.
    [Test]
    public async Task AnAppOpenHeldForTheYesAsksItsNoticeWhenItRunsAfterTheYes()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["replies"] = new JsonObject
            {
                ["turn.decide"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "app.close",
                        ["arguments"] = new JsonObject { ["appId"] = "Calculadora" }, ["unnamed"] = true,
                    },
                    new JsonObject
                    {
                        ["type"] = "turn.result", ["kind"] = "action", ["operation"] = MindStep.ConfirmationAnswer,
                        ["arguments"] = new JsonObject { ["answer"] = "yes" },
                    }),
                ["turn.continue"] = new JsonArray(
                    new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = "¿Abro la Calculadora?" },
                    new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Listo." }),
            },
            ["reply"] = new JsonObject
            {
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Abro la calculadora.", ["slow"] = true },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var outcomes = new List<string>();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
            ConfirmationResolved = outcomes.Add,
        }, clock);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("abre algo para hacer cuentas", Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency,
            CancellationToken.None);
        await NoticesAskedAsync(fake, 0, 1);
        int heldAsked = fake.Requests("turn.notice").Count;
        bool waiting = loop.HasPendingConfirmation;

        // Their «sí» arrives after the question, and the mind takes past the notice's wait to make the answer.
        long yes = Stopwatch.GetTimestamp();
        clock.Skip(SilenceNotice.After + TimeSpan.FromSeconds(0.5));
        await loop.RunAsync("sí", yes, CancellationToken.None);
        await NoticesAskedAsync(fake, 1, 2);

        Assert.Multiple(() =>
        {
            Assert.That(waiting, Is.True);
            Assert.That(heldAsked, Is.EqualTo(0));
            Assert.That(outcomes.FirstOrDefault(), Is.EqualTo("approved"));
            Assert.That(fake.Requests("turn.notice"), Has.Count.EqualTo(1));
        });
    }

    // AVIS6: a call BAXY's own result offered in this turn (memory_disabled's memory.enable, TPV5), made before the person
    // answered it, waits for their «sí» (OfferedCause) and asks no notice. In the next turn, the same offer made again by a
    // call and the call taken with their «sí» to it (MindStep.TheirYes, TakesTheOffer) runs and asks it: the notice is
    // decided with the offer taken as ExecuteAsync takes it, not with the previous call's. The words arrived 0.5 s before:
    // the notice is due at the second call (the mind takes 2.5 s to make it), not at the first. AVIS8: those 2.5 s pass on
    // the manual clock while the fake holds the mind's answer that makes the second call, after the first one ended.
    [TestCase(false, 0)]
    [TestCase(true, 1)]
    public async Task TheCallBaxyOfferedAsksNoNoticeWhileItWaitsForTheYes(bool theirYes, int asked)
    {
        using var fake = new FakeMind();
        JsonObject Calls(string operation, JsonObject arguments) => new()
        {
            ["type"] = "turn.result", ["kind"] = "action", ["operation"] = operation, ["arguments"] = arguments,
        };
        JsonObject List() => Calls("memory.list", new JsonObject { ["limit"] = 20, ["offset"] = 0, ["version"] = 1 });
        JsonObject enable = Calls("memory.enable", new JsonObject { ["enabled"] = true, ["version"] = 1 });
        JsonObject Says(string reply) => new() { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = reply };
        if (theirYes)
        {
            enable["theirYes"] = true;
        }

        JsonObject Plan(bool held)
        {
            var plan = new JsonObject
            {
                ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
                ["replies"] = new JsonObject
                {
                    ["turn.decide"] = theirYes ? new JsonArray(List(), List()) : new JsonArray(List()),
                    ["turn.continue"] = theirYes
                        ? new JsonArray(Says("Tu memoria está apagada. ¿La enciendo?"), enable.DeepClone(), Says("Listo."))
                        : new JsonArray(enable.DeepClone(), Says("¿Enciendo la memoria?")),
                },
                ["reply"] = new JsonObject
                {
                    ["turn.notice"] = new JsonObject
                    {
                        ["type"] = "turn.notice.result", ["notice"] = "Enciendo la memoria.", ["slow"] = true,
                    },
                },
            };
            if (held)
            {
                plan["hold"] = new JsonObject { ["turn.continue"] = "mind-took-its-time" };
            }

            return plan;
        }

        fake.Script(Plan(held: false));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        core.AnswersForTests = (prepared, _) => prepared.OperationName == "memory.list"
            ? new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Failed, "{\"status\":\"failed\",\"error\":\"memory_disabled\"}",
                false, false, null, "memory_disabled")
            : new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        var steps = new List<NativeTurnStep>();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => new MemoryOperationProtector(
                new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")),
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
        }, clock);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        if (theirYes)
        {
            await loop.RunAsync("¿qué te conté del jardín?", Stopwatch.GetTimestamp(), CancellationToken.None);
        }

        int before = fake.Requests("turn.notice").Count;
        int continued = fake.Requests("turn.continue").Count;
        fake.Script(Plan(held: true));
        Task turn = loop.RunAsync(theirYes ? "sí, enciéndela" : "¿qué te conté del jardín?",
            Stopwatch.GetTimestamp() - Stopwatch.Frequency / 2, CancellationToken.None);
        // The first call ended and the mind is making the second: 2.5 s pass, and the notice comes due meanwhile.
        var waited = Stopwatch.StartNew();
        while (fake.Requests("turn.continue").Count == continued && !turn.IsCompleted
            && waited.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(20);
        }

        clock.Skip(TimeSpan.FromSeconds(2.5));
        fake.Open("mind-took-its-time");
        await turn.WaitAsync(TimeSpan.FromSeconds(60));
        await NoticesAskedAsync(fake, asked, theirYes ? 3 : 2);

        NativeTurnStep enabled = steps.Single(static step => step.Operation == "memory.enable");
        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo(0));
            Assert.That(enabled.Status == "needs_confirmation", Is.EqualTo(asked == 0));
            Assert.That((string?)JsonNode.Parse(enabled.Observation)?["cause"],
                asked == 0 ? Is.EqualTo(NativeTurnLoop.OfferedCause) : Is.Null);
            Assert.That(fake.Requests("turn.notice"), Has.Count.EqualTo(asked));
        });
    }

    // AVIS7 (AVIS6 §4: the «no» said to what waited, confirmation.answer «no», still asked its notice, E 6, C 7, and VIVO51's
    // card is answered in words by it): an answer whose typed argument runs nothing («no», «unclear», one it does not take)
    // asks no notice; «yes» runs the call that waited and asks it, as any call. Also with nothing waiting (a question asked
    // in words): «no» runs nothing. The notice is due when the answer comes (after the question, past its wait).
    [TestCase("no", true, 0, "declined")]
    [TestCase("unclear", true, 0, "dropped")]
    [TestCase("quizá", true, 0, "dropped")]
    [TestCase("yes", true, 1, "approved")]
    [TestCase("no", false, 0, null)]
    public async Task AnAnswerThatRunsNothingAsksNoNotice(string answer, bool held, int asked, string? outcome)
    {
        using var fake = new FakeMind();
        JsonObject first = held
            ? new JsonObject
            {
                ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "app.close",
                ["arguments"] = new JsonObject { ["appId"] = "Calculadora" }, ["unnamed"] = true,
            }
            : new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = "¿Abro la Calculadora?" };
        var continues = new JsonArray();
        if (held)
        {
            continues.Add(new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = "¿Abro la Calculadora?" });
        }

        continues.Add(new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Vale." });
        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["replies"] = new JsonObject
            {
                ["turn.decide"] = new JsonArray(first, new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "action", ["operation"] = MindStep.ConfirmationAnswer,
                    ["arguments"] = new JsonObject { ["answer"] = answer },
                }),
                ["turn.continue"] = continues,
            },
            ["reply"] = new JsonObject
            {
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Abro la calculadora.", ["slow"] = true },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            lock (sent)
            {
                sent.Add(prepared.OperationName);
            }

            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        var outcomes = new List<string>();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            ConfirmationResolved = outcomes.Add,
        }, clock);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("abre algo para hacer cuentas", Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency,
            CancellationToken.None);
        await NoticesAskedAsync(fake, 0, held ? 1 : 0);
        int before = fake.Requests("turn.notice").Count;
        bool waiting = loop.HasPendingConfirmation;

        long words = Stopwatch.GetTimestamp();
        clock.Skip(SilenceNotice.After + TimeSpan.FromSeconds(0.5));
        await loop.RunAsync(answer == "no" ? "no" : answer == "yes" ? "sí" : "eh", words, CancellationToken.None);
        await NoticesAskedAsync(fake, asked, held ? 2 : 1);

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo(0));
            Assert.That(waiting, Is.EqualTo(held));
            Assert.That(outcomes.FirstOrDefault(), Is.EqualTo(outcome));
            Assert.That(sent, asked == 1 ? Is.EqualTo(new[] { "app.close" }) : Is.Empty);
            Assert.That(fake.Requests("turn.notice"), Has.Count.EqualTo(asked));
        });
    }

    // AVIS7 (AVIS6 §4: in Esencial, 12 notices asked for a call off in the profile): a call the person's tool profile keeps
    // off waits for their «sí» to turn that tool on (OffHeld), and one a privacy switch refuses is refused: neither runs, so
    // neither asks a notice; a call the profile keeps on runs and asks it. The notice was already due (5 s).
    [TestCase("note.create", """{"title":"Compra","content":"pan"}""", 0, "needs_confirmation")]
    [TestCase("web.search", """{"query":"tiempo en Soria"}""", 0, "rejected")]
    [TestCase("system.time", "{}", 1, "completed")]
    public async Task ACallTheToolProfileOrAPrivacySwitchRefusesAsksNoNotice(
        string operation, string arguments, int asked, string status)
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-avis7-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root);
        Assert.That(profile.Apply(new JsonObject { ["profile"] = "esencial" }), Is.Null);
        Assert.That(profile.Refusal("note.create"), Is.EqualTo(ToolProfile.OffCode));
        Assert.That(profile.Refusal("system.time"), Is.Null);
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "action", ["operation"] = operation,
                    ["arguments"] = JsonNode.Parse(arguments),
                },
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Lo hago.", ["slow"] = true },
                ["turn.continue"] = new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = "¿Lo enciendo?" },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        core.AnswersForTests = (prepared, _) => new OperationResponse(ProtocolTypes.OperationResponse,
            Guid.NewGuid().ToString("D"), prepared.MissionId, prepared.InvocationId, OperationStatuses.Completed,
            "{\"status\":\"completed\"}", true, false, null, null);
        var steps = new List<NativeTurnStep>();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
            Refuse = (called, _) => called == "web.search" ? FieldSettings.WebOff : profile.Refusal(called),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
        }, clock);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("hazlo", Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency, CancellationToken.None);
        await NoticesAskedAsync(fake, asked, 1);

        Assert.Multiple(() =>
        {
            Assert.That(steps.First(step => step.Operation == operation).Status, Is.EqualTo(status));
            Assert.That(fake.Requests("turn.notice"), Has.Count.EqualTo(asked));
        });
    }

    // AVIS7 (RVAVIS6 §4.2): a heartbeat's call it proposes (BeatProposes: a clipboard write) waits for the person's «sí»,
    // so it asks no notice; one it does alone (a read) runs and asks it. A heartbeat opens no notice of its own
    // (PersonTurnAsync alone opens it), but right after a person's turn whose line was published and not yet heard, that
    // turn's notice is still open (SilenceNotice.Close leaves a published one), and a heartbeat's call that starts asks it.
    [TestCase("clipboard.write.text", """{"text":"x"}""", "needs_confirmation", 0)]
    [TestCase("system.time", "{}", "completed", 1)]
    public async Task AHeartbeatCallItProposesAsksNoNotice(string operation, string arguments, string status, int asked)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Hola." },
                ["turn.beat"] = new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "action", ["operation"] = operation,
                    ["arguments"] = JsonNode.Parse(arguments),
                },
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Lo hago.", ["slow"] = true },
                ["turn.continue"] = new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Listo." },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        core.AnswersForTests = (prepared, _) => new OperationResponse(ProtocolTypes.OperationResponse,
            Guid.NewGuid().ToString("D"), prepared.MissionId, prepared.InvocationId, OperationStatuses.Completed,
            "{\"status\":\"completed\"}", true, false, null, null);
        var steps = new List<NativeTurnStep>();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
        }, clock);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("hola", Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency, CancellationToken.None);
        int before = fake.Requests("turn.notice").Count;
        await loop.RunBeatAsync(new JsonObject(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await NoticesAskedAsync(fake, before + asked, 1);

        Assert.Multiple(() =>
        {
            Assert.That(steps.First(step => step.Operation == operation).Status, Is.EqualTo(status));
            Assert.That(fake.Requests("turn.notice"), Has.Count.EqualTo(before + asked));
        });
    }

    // AVIS8 (a) (lector del supervisor sobre AVIS7: «el aviso también se sigue pidiendo cuando el perfil rechaza un paso de una
    // rutina»): a routine with a step the tool profile or a privacy switch refuses is refused before anything is saved
    // (RoutineSteps), so it asks no notice; one whose steps all go is saved and asks it. The notice was already due (5 s).
    [TestCase("web.search {\"query\":\"tiempo en Soria\"}", "rejected", 0)]
    [TestCase("system.time {}", "completed", 1)]
    public async Task ARoutineWithAStepTheProfileRefusesAsksNoNotice(string step, string status, int asked)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "baxy.routines",
                    ["arguments"] = new JsonObject
                    {
                        ["action"] = "create", ["name"] = "Mañana", ["phrase"] = "buenos días",
                        ["steps"] = new JsonArray(step),
                    },
                },
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Guardo la rutina.", ["slow"] = true },
                ["turn.continue"] = new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Vale." },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            lock (sent)
            {
                sent.Add(prepared.OperationName);
            }

            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        var steps = new List<NativeTurnStep>();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
            Refuse = static (called, _) => called == "web.search" ? FieldSettings.WebOff : null,
        }, clock);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("cuando diga buenos días, dime el tiempo", Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency,
            CancellationToken.None);
        await NoticesAskedAsync(fake, asked, 1);

        Assert.Multiple(() =>
        {
            Assert.That(steps.First(static done => done.Operation == "baxy.routines").Status, Is.EqualTo(status));
            Assert.That(sent, asked == 1 ? Is.EqualTo(new[] { "baxy.routines" }) : Is.Empty);
            Assert.That(fake.Requests("turn.notice"), Has.Count.EqualTo(asked));
        });
    }

    // AVIS8 (b) (lector del supervisor: WaitsForTheYes weighs the call before SaidFolders, SaidApplication and SaidVerbs
    // rewrite it and ExecuteAsync after, a coupling only a comment defended): a call rewritten before it runs asks its notice exactly
    // when it is not held, whatever marks the step carries: an app.open of an application not named at a place only
    // another one has (SaidApplication: it opens that one), held when the model marked it unnamed and not in
    // Bypass; and a search of the working folder in a turn that names a folder of the person's (SaidFolders: it runs as
    // file.find there), with the step's marks recalled and unnamed on (neither holds a filesystem.search nor a file.find:
    // the search has no network effect and is no app), so it runs. SaidVerbs is held by reading only (the comment of
    // WaitsForTheYes). The notice was already due (5 s).
    [TestCase("app.open", """{"appId":"Configuración del sistema","place":"sound"}""", "{}", "abre la configuración de sonido",
        false, "app.open", """{"appId":"Configuración","place":"sound"}""", 1)]
    // CONF1: an app.open marked «unnamed» is no longer held in Normal: it runs rewritten and asks its notice.
    [TestCase("app.open", """{"appId":"Configuración del sistema","place":"sound"}""", """{"unnamed":true}""",
        "abre la configuración de sonido", false, "app.open", """{"appId":"Configuración","place":"sound"}""", 1)]
    [TestCase("app.open", """{"appId":"Configuración del sistema","place":"sound"}""", """{"unnamed":true}""",
        "abre la configuración de sonido", true, "app.open", """{"appId":"Configuración","place":"sound"}""", 1)]
    [TestCase("filesystem.search", """{"query":"factura"}""", """{"recalled":true,"unnamed":true}""",
        @"busca la factura en Documentos\Contabilidad", false, "file.find",
        """{"query":"factura","path":"documents/Contabilidad"}""", 1)]
    public async Task ACallRewrittenBeforeItRunsAsksItsNoticeAsItIsHeld(string operation, string arguments, string marks,
        string words, bool bypass, string runs, string rewritten, int asked)
    {
        string home = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-avis8-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(home, "Documents", "Contabilidad"));
        using var fake = new FakeMind();
        var action = new JsonObject
        {
            ["type"] = "turn.result", ["kind"] = "action", ["operation"] = operation, ["arguments"] = JsonNode.Parse(arguments),
        };
        foreach ((string key, JsonNode? mark) in JsonNode.Parse(marks)!.AsObject())
        {
            action[key] = mark?.DeepClone();
        }

        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = action,
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Lo hago.", ["slow"] = true },
                ["turn.continue"] = new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = "¿Lo hago?" },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        core.AnswersForTests = (prepared, _) => new OperationResponse(ProtocolTypes.OperationResponse,
            Guid.NewGuid().ToString("D"), prepared.MissionId, prepared.InvocationId, OperationStatuses.Completed,
            "{\"status\":\"completed\"}", true, false, null, null);
        var steps = new List<NativeTurnStep>();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
            PersonFolder = label => label switch
            {
                "home" => home,
                "desktop" => System.IO.Path.Combine(home, "Desktop"),
                "documents" => System.IO.Path.Combine(home, "Documents"),
                "downloads" => System.IO.Path.Combine(home, "Downloads"),
                "pictures" => System.IO.Path.Combine(home, "Pictures"),
                _ => null,
            },
        }, clock);
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root,
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);
        try
        {
            await loop.RunAsync(words, Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency, CancellationToken.None);
            await NoticesAskedAsync(fake, asked, 1);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
            System.IO.Directory.Delete(home, recursive: true);
        }

        NativeTurnStep done = steps.Single();
        Assert.Multiple(() =>
        {
            Assert.That(done.Operation, Is.EqualTo(runs));
            Assert.That(JsonNode.DeepEquals(done.Arguments, JsonNode.Parse(rewritten)), Is.True, done.Arguments.ToJsonString());
            Assert.That(done.Status, Is.EqualTo(asked == 0 ? "needs_confirmation" : "completed"));
            Assert.That(fake.Requests("turn.notice"), Has.Count.EqualTo(asked));
        });
    }

    // AVIS10 (the blind reader of AVIS9: in a heartbeat ExecuteAsync does not apply Unsaid, and WaitsForTheYes does not
    // foresee it there either (!_beat), a guard no notice shows): every call Unsaid sends back (a message, a search with a
    // query, a tab) carries a window or network effect, which a heartbeat proposes (BeatProposes) instead of doing: it waits
    // for the person's «sí» and asks no notice by that, with or without the guard. If a call of that kind came to run
    // alone in a heartbeat, its notice would be asked as ExecuteAsync lets it (no Unsaid) and this test would say so.
    [TestCase("message.draft", """{"channel":"whatsapp","recipient":"Nadia","text":"hola"}""")]
    [TestCase("message.send", """{"channel":"whatsapp","recipient":"Nadia","text":"hola"}""")]
    [TestCase("message.send.test", """{"channel":"whatsapp","recipient":"Nadia","text":"hola"}""")]
    [TestCase("web.search", """{"query":"Centro Box"}""")]
    [TestCase("media.play.youtube", """{"query":"Centro Box"}""")]
    [TestCase("media.play.exact", """{"title":"Centro Box"}""")]
    [TestCase("browser.control", """{"action":"close"}""")]
    [TestCase("browser.control", """{"action":"switch_tab"}""")]
    public void AHeartbeatProposesEveryCallTheEgressRuleCouldSendBack(string operation, string arguments)
    {
        Assert.That(Baxy.Kernel.Operations.ProductCatalog.TryGet(operation, out var descriptor), Is.True);
        Assert.That(NativeTurnLoop.BeatProposes(descriptor!, JsonNode.Parse(arguments)!.AsObject()), Is.True);
    }

    // AVIS8 (c) (lector del supervisor: ExecuteAsync runs a conversation call before any hold or refusal is weighed): a
    // heartbeat's conversation call runs nothing (RunConversation: person_turn_only), so it asks no notice; in the
    // person's turn it runs and asks it. The heartbeat comes right after a person's turn whose line was published and
    // not yet heard, so that turn's notice is still open (as in AHeartbeatCallItProposesAsksNoNotice).
    [TestCase(true, "rejected", 0)]
    [TestCase(false, "completed", 1)]
    public async Task AHeartbeatConversationCallAsksNoNotice(bool beat, string status, int asked)
    {
        using var fake = new FakeMind();
        var list = new JsonObject
        {
            ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "conversation.list", ["arguments"] = new JsonObject(),
        };
        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = beat
                    ? new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Hola." }
                    : list,
                ["turn.beat"] = list.DeepClone(),
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Miro tus conversaciones.", ["slow"] = true },
                ["turn.continue"] = new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Listo." },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var steps = new List<NativeTurnStep>();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
            Conversation = static (_, _) => "{\"status\":\"completed\",\"conversations\":[]}",
        }, clock);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync(beat ? "hola" : "¿qué conversaciones tengo?", Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency,
            CancellationToken.None);
        int before = fake.Requests("turn.notice").Count;
        if (beat)
        {
            await loop.RunBeatAsync(new JsonObject(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        }

        await NoticesAskedAsync(fake, asked, 1);

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo(beat ? 0 : asked));
            Assert.That(steps.Single(static done => done.Operation == "conversation.list").Status, Is.EqualTo(status));
            Assert.That(fake.Requests("turn.notice"), Has.Count.EqualTo(asked));
        });
    }

    // AVIS8 (residual del lector del supervisor sobre AVIS7: «cuando un «sí» se rechaza al aprobar»): an app.open held for
    // the «sí» (not named), and before the person answers, the owner's tool profile turns that tool off: their «sí» drops
    // it (RefusedAtApproval) and nothing runs, so it asks no notice; with nothing switched off it runs and asks it. The
    // notice is due when the answer comes (after the question, past its wait).
    [TestCase(true, 0, "rejected")]
    [TestCase(false, 1, "completed")]
    public async Task AYesToACallTheSwitchesRefuseAtApprovalAsksNoNotice(bool switchedOff, int asked, string status)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["replies"] = new JsonObject
            {
                ["turn.decide"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "app.close",
                        ["arguments"] = new JsonObject { ["appId"] = "Calculadora" }, ["unnamed"] = true,
                    },
                    new JsonObject
                    {
                        ["type"] = "turn.result", ["kind"] = "action", ["operation"] = MindStep.ConfirmationAnswer,
                        ["arguments"] = new JsonObject { ["answer"] = "yes" },
                    }),
                ["turn.continue"] = new JsonArray(
                    new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = "¿Abro la Calculadora?" },
                    new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Vale." }),
            },
            ["reply"] = new JsonObject
            {
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Abro la calculadora.", ["slow"] = true },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            lock (sent)
            {
                sent.Add(prepared.OperationName);
            }

            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        bool off = false;
        var steps = new List<NativeTurnStep>();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
            Refuse = (called, _) => off && called == "app.close" ? ToolProfile.OffCode : null,
        }, clock);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("abre algo para hacer cuentas", Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency,
            CancellationToken.None);
        int before = fake.Requests("turn.notice").Count;
        bool waiting = loop.HasPendingConfirmation;
        off = switchedOff;

        long words = Stopwatch.GetTimestamp();
        clock.Skip(SilenceNotice.After + TimeSpan.FromSeconds(0.5));
        await loop.RunAsync("sí", words, CancellationToken.None);
        await NoticesAskedAsync(fake, asked, 2);

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo(0));
            Assert.That(waiting, Is.True);
            Assert.That(steps.Last(static done => done.Operation == "app.close").Status, Is.EqualTo(status));
            Assert.That(sent, asked == 1 ? Is.EqualTo(new[] { "app.close" }) : Is.Empty);
            Assert.That(fake.Requests("turn.notice"), Has.Count.EqualTo(asked));
        });
    }

    // AVIS8 (revisión ciega, M1): the «sí» to a call off in the person's tool profile (OffHeld) turns that tool on
    // (AnswerOffHeld), something done, though the profile still refuses the call when the «sí» comes: it asks its notice,
    // as before; RefusedAtApprovalNow leaves a tool off in the profile out. Their «no» runs nothing and asks none.
    [TestCase("yes", 1)]
    [TestCase("no", 0)]
    public async Task AYesThatTurnsOnAToolOffInTheProfileAsksItsNotice(string answer, int asked)
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-avis8-" + Guid.NewGuid().ToString("N"));
        var profile = new ToolProfile(root);
        Assert.That(profile.Apply(new JsonObject { ["profile"] = "esencial" }), Is.Null);
        Assert.That(profile.Refusal("note.create"), Is.EqualTo(ToolProfile.OffCode));
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["replies"] = new JsonObject
            {
                ["turn.decide"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "note.create",
                        ["arguments"] = new JsonObject { ["title"] = "Compra", ["content"] = "pan" },
                    },
                    new JsonObject
                    {
                        ["type"] = "turn.result", ["kind"] = "action", ["operation"] = MindStep.ConfirmationAnswer,
                        ["arguments"] = new JsonObject { ["answer"] = answer },
                    }),
                ["turn.continue"] = new JsonArray(
                    new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = "¿Enciendo las notas?" },
                    new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Vale." }),
            },
            ["reply"] = new JsonObject
            {
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Enciendo las notas.", ["slow"] = true },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        core.AnswersForTests = (prepared, _) => new OperationResponse(ProtocolTypes.OperationResponse,
            Guid.NewGuid().ToString("D"), prepared.MissionId, prepared.InvocationId, OperationStatuses.Completed,
            "{\"status\":\"completed\"}", true, false, null, null);
        var steps = new List<NativeTurnStep>();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
            Refuse = (called, _) => profile.Refusal(called),
            OffFacts = profile.OffFacts,
            ToolOn = profile.KeepOn,
        }, clock);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        await loop.RunAsync("apunta pan en una nota", Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency,
            CancellationToken.None);
        int before = fake.Requests("turn.notice").Count;
        bool waiting = loop.HasPendingConfirmation;

        long words = Stopwatch.GetTimestamp();
        clock.Skip(SilenceNotice.After + TimeSpan.FromSeconds(0.5));
        await loop.RunAsync(answer == "yes" ? "sí" : "no", words, CancellationToken.None);
        await NoticesAskedAsync(fake, asked, 2);

        Assert.Multiple(() =>
        {
            Assert.That(before, Is.EqualTo(0));
            Assert.That(waiting, Is.True);
            Assert.That(profile.Refusal("note.create"), answer == "yes" ? Is.Null : Is.EqualTo(ToolProfile.OffCode));
            Assert.That(fake.Requests("turn.notice"), Has.Count.EqualTo(asked));
        });
    }

    // AVIS9 (supervisor 28-11 10:12, retoque 1: the notice was still written for two calls that do not run): a call
    // ExecuteAsync sends back to the model before it runs asks no notice, by the same rule asked without its effects: a
    // search with none of the person's words (query_not_said) and a message by a channel they did not name
    // (channel_not_said), NetworkEgress.Unsaid; a file call that leaves out the folder they named (said_folder_left_out,
    // SaidFolders); and a search of the working folder that SaidFolders runs as file.find in the folder named, with
    // file.find off in the tool profile (the limit AVIS8 left). The same call with their words, their channel or their
    // folder (or file.find on) runs and asks it. A message.send the same, in normal mode and in Bypass (the engine's own
    // card for a message is not in play here: the fake engine answers completed). The notice was already due (5 s).
    [TestCase("pon uno de zentrovox", "media.play.youtube", """{"query":"Centro Box"}""", false, "media.play.youtube",
        "rejected", 0)]
    [TestCase("pon uno de zentrovox", "media.play.youtube", """{"query":"zentrovox"}""", false, "media.play.youtube",
        "completed", 1)]
    [TestCase("saluda a Daniel", "message.draft", """{"channel":"whatsapp","recipient":"Daniel","text":"Hola"}""", false,
        "message.draft", "rejected", 0)]
    [TestCase("saluda a Daniel por WhatsApp", "message.draft", """{"channel":"whatsapp","recipient":"Daniel","text":"Hola"}""",
        false, "message.draft", "completed", 1)]
    [TestCase("saluda a Daniel", "message.send", """{"channel":"whatsapp","recipient":"Daniel","text":"Hola"}""", false,
        "message.send", "rejected", 0)]
    [TestCase("saluda a Daniel por WhatsApp", "message.send", """{"channel":"whatsapp","recipient":"Daniel","text":"Hola"}""",
        false, "message.send", "completed", 1)]
    [TestCase("saluda a Daniel", "message.send", """{"channel":"whatsapp","recipient":"Daniel","text":"Hola"}""", false,
        "message.send", "rejected", 0, true)]
    [TestCase("saluda a Daniel por WhatsApp", "message.send", """{"channel":"whatsapp","recipient":"Daniel","text":"Hola"}""",
        false, "message.send", "completed", 1, true)]
    [TestCase(@"guarda en Documentos\Contabilidad un archivo recados.txt que diga: comprar pan", "file.write",
        """{"path":"home/recados.txt","text":"comprar pan"}""", false, "file.write", "rejected", 0)]
    [TestCase(@"guarda en Documentos\Contabilidad un archivo recados.txt que diga: comprar pan", "file.write",
        """{"path":"documents/Contabilidad/recados.txt","text":"comprar pan"}""", false, "file.write", "completed", 1)]
    [TestCase(@"busca la factura en Documentos\Contabilidad", "filesystem.search", """{"query":"factura"}""", true,
        "file.find", "rejected", 0)]
    [TestCase(@"busca la factura en Documentos\Contabilidad", "filesystem.search", """{"query":"factura"}""", false,
        "file.find", "completed", 1)]
    public async Task ACallItsRuleSendsBackBeforeItRunsAsksNoNotice(string words, string operation, string arguments,
        bool findOff, string runs, string status, int asked, bool bypass = false)
    {
        var action = new JsonObject
        {
            ["type"] = "turn.result", ["kind"] = "action", ["operation"] = operation, ["arguments"] = JsonNode.Parse(arguments),
        };
        (List<NativeTurnStep> steps, List<string> sent, int notices) = await SaidRuleTurnAsync(words, action,
            [new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Vale." }], findOff, asked,
            bypass);

        Assert.Multiple(() =>
        {
            Assert.That(steps.Select(static done => (done.Operation, done.Status)), Is.EqualTo(new[] { (runs, status) }));
            Assert.That(sent, asked == 1 ? Is.EqualTo(new[] { runs }) : Is.Empty);
            Assert.That(notices, Is.EqualTo(asked));
        });
    }

    // AVIS9: asked for the notice, SaidFolders remembers nothing: a file call that left out the folder named, written again
    // in the same turn, is told once and runs as written the second time, and asks its notice then.
    [Test]
    public async Task AFileCallWrittenAgainAfterItsFolderWasLeftOutAsksItsNotice()
    {
        var write = new JsonObject
        {
            ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "file.write",
            ["arguments"] = new JsonObject { ["path"] = "home/recados.txt", ["text"] = "comprar pan" },
        };
        (List<NativeTurnStep> steps, List<string> sent, int notices) = await SaidRuleTurnAsync(
            @"guarda en Documentos\Contabilidad un archivo recados.txt que diga: comprar pan", write,
            [write.DeepClone(), new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Vale." }],
            findOff: false, asked: 1);

        Assert.Multiple(() =>
        {
            Assert.That(steps.Select(static done => (done.Operation, done.Status)),
                Is.EqualTo(new[] { ("file.write", "rejected"), ("file.write", "completed") }));
            Assert.That(sent, Is.EqualTo(new[] { "file.write" }));
            Assert.That(notices, Is.EqualTo(1));
        });
    }

    // LIN159F (RVLIN159 I1, B1): «sobrescribe» and a file.edit of a file of theirs in a folder (e2e final6c V6E048). SaidVerbs
    // gave the edit file.write's arguments and the call stayed a file.edit: the kernel refused it (invalid_arguments) and the
    // model read, beside the refusal, that the file was overwritten whole and its last version went to the Recycle Bin,
    // which never happened. The edit runs as the model wrote it, and what the model reads says nothing that did not run.
    [Test]
    public async Task AnEditOfAFileTheySaidToOverwriteRunsAsTheEditAndIsToldNothingElse()
    {
        string home = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-lin159f-" + Guid.NewGuid().ToString("N"));
        string folder = System.IO.Path.Combine(home, "Documents", "Contabilidad");
        System.IO.Directory.CreateDirectory(folder);
        System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "jugadores.txt"),
            "Benja, delantero\nTomi, defensa\nFeña, volante\n");
        var edit = new JsonObject
        {
            ["path"] = "documents/Contabilidad/jugadores.txt", ["oldText"] = "Benja, delantero", ["newText"] = "pendiente",
        };
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "file.edit", ["arguments"] = edit.DeepClone(),
                },
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Lo hago." },
            },
            ["replies"] = new JsonObject
            {
                ["turn.continue"] = new JsonArray(new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Vale." }),
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<(string Operation, string Arguments)>();
        core.AnswersForTests = (prepared, _) =>
        {
            lock (sent)
            {
                sent.Add((prepared.OperationName, prepared.Arguments.GetRawText()));
            }

            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        var steps = new List<NativeTurnStep>();
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
            PersonFolder = label => label switch
            {
                "home" => home,
                "documents" => System.IO.Path.Combine(home, "Documents"),
                _ => null,
            },
        }, new ManualClock { OwnTimers = true });
        try
        {
            await loop.RunAsync(@"sobrescribe jugadores.txt de Documentos\Contabilidad con la palabra pendiente",
                Stopwatch.GetTimestamp(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
            string read = string.Join("\n", fake.Requests("turn.continue").Select(static r => r.ToJsonString()));

            Assert.Multiple(() =>
            {
                Assert.That(steps.Select(static done => (done.Operation, done.Status)),
                    Is.EqualTo(new[] { ("file.edit", "completed") }), "the edit the model wrote did not run");
                Assert.That(sent.Select(static s => s.Operation), Is.EqualTo(new[] { "file.edit" }));
                Assert.That(sent.Select(static s => JsonNode.Parse(s.Arguments)!.ToJsonString()),
                    Is.EqualTo(new[] { edit.ToJsonString() }), "the edit ran with arguments the model did not write");
                Assert.That(read, Does.Not.Contain("Recycle Bin").And.Not.Contain("file_write")
                    .And.Not.Contain(SaidVerbs.NoteKey), "the model read of an overwrite that never ran");
            });
        }
        finally
        {
            System.IO.Directory.Delete(home, recursive: true);
        }
    }

    // AVIS9: one turn of the person's words in normal mode, with a home folder that has Documents\Contabilidad, the first
    // call and what the model answers after each result; the notice already due (5 s). file.find off in the tool profile
    // when findOff; Bypass when bypass. What ran, what reached the engine, and the notices asked.
    private static async Task<(List<NativeTurnStep> Steps, List<string> Sent, int Notices)> SaidRuleTurnAsync(string words,
        JsonObject decide, JsonNode[] continues, bool findOff, int asked, bool bypass = false)
    {
        string home = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-avis9-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(home, "Documents", "Contabilidad"));
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = decide,
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Lo hago.", ["slow"] = true },
            },
            ["replies"] = new JsonObject { ["turn.continue"] = new JsonArray(continues) },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            lock (sent)
            {
                sent.Add(prepared.OperationName);
            }

            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        var steps = new List<NativeTurnStep>();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
            Refuse = findOff ? static (called, _) => called == "file.find" ? ToolProfile.OffCode : null : null,
            PersonFolder = label => label switch
            {
                "home" => home,
                "desktop" => System.IO.Path.Combine(home, "Desktop"),
                "documents" => System.IO.Path.Combine(home, "Documents"),
                "downloads" => System.IO.Path.Combine(home, "Downloads"),
                "pictures" => System.IO.Path.Combine(home, "Pictures"),
                _ => null,
            },
        }, clock);
        string root = MemoryOperationProtector.ResolveDataRoot();
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(root,
            bypass ? Baxy.Kernel.Policy.ConfirmationMode.Bypass : Baxy.Kernel.Policy.ConfirmationMode.Normal);
        try
        {
            await loop.RunAsync(words, Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(60));
            await NoticesAskedAsync(fake, asked, continues.Length);
            return (steps, sent, fake.Requests("turn.notice").Count);
        }
        finally
        {
            Baxy.Kernel.Policy.ConfirmationModeStore.Write(root, Baxy.Kernel.Policy.ConfirmationMode.Normal);
            System.IO.Directory.Delete(home, recursive: true);
        }
    }

    // AVIS11 (APLAZADOS:430; LIMITES «Lo que BAXY puede decir sin que sea verdad», tercer punto): a call refused by its form
    // before anything runs asks no notice, as AVIS10 left them: (a) the engine not ready (engine_unavailable), (b) a name
    // no catalog has (unknown_operation), (c) a memory call whose arguments Prepare refuses (a sensitivity missing, a
    // secret-looking value in memory_save, a property the envelope reserves). Controls: the same calls that run (the engine ready, a catalog name, the
    // arguments whole) ask it (the whole memory_save reaches the engine, whose fake answer is not sealed: result_unreadable).
    // The notice was already due (5 s); the mind writes it (turn.notice) and is never asked it
    // for a call that does not run.
    [TestCase("pon uno de zentrovox", "media.play.youtube", """{"query":"zentrovox"}""", false, "failed",
        "engine_unavailable", 0)]
    [TestCase("pon uno de zentrovox", "media.play.youtube", """{"query":"zentrovox"}""", true, "completed", null, 1)]
    [TestCase("pon uno de zentrovox", "media.play.zentrovox", """{"query":"zentrovox"}""", true, "rejected",
        "unknown_operation", 0)]
    [TestCase("recuerda que mi perro se llama Chispo", "memory.save",
        """{"kind":"fact","retention":"persistent","selector":"nombre del perro","tags":[],"value":"Chispo","version":1}""",
        true, "rejected", "memory_argument_missing", 0)]
    [TestCase("recuerda esta clave", "memory.save",
        """{"kind":"fact","retention":"persistent","selector":"clave","sensitivity":"normal","tags":[],"value":"sk-live-Zq8vN3pX7rT2mK9wB4yH6dF1jL5cG0aE","version":1}""",
        true, "rejected", "memory_value_needs_sensitive_channel", 0)]
    [TestCase("recuerda esta clave", "memory.sensitive.save",
        """{"kind":"fact","retention":"persistent","selector":"clave","sensitivity":"secret","tags":[],"value":"sk-live-Zq8vN3pX7rT2mK9wB4yH6dF1jL5cG0aE","version":1}""",
        true, "completed", "result_unreadable", 1)]
    [TestCase("recuerda que mi perro se llama Chispo", "memory.save",
        """{"kind":"fact","operation":"memory.save","retention":"persistent","selector":"nombre del perro","sensitivity":"normal","tags":[],"value":"Chispo","version":1}""",
        true, "rejected", "memory_arguments_reserved", 0)]
    [TestCase("recuerda que mi perro se llama Chispo", "memory.save",
        """{"kind":"fact","retention":"persistent","selector":"nombre del perro","sensitivity":"normal","tags":[],"value":"Chispo","version":1}""",
        true, "completed", "result_unreadable", 1)]
    public async Task ACallRefusedByItsFormBeforeItRunsAsksNoNotice(string words, string operation, string arguments,
        bool ready, string status, string? error, int asked)
    {
        CoreProcessClient? core = ready ? ReadyCore() : null;
        var action = new JsonObject
        {
            ["type"] = "turn.result", ["kind"] = "action", ["operation"] = operation, ["arguments"] = JsonNode.Parse(arguments),
        };
        (List<NativeTurnStep> steps, List<string> sent, int notices) = await FormTurnAsync(words, action, () => core, asked);

        NativeTurnStep step = steps.Single();
        Assert.Multiple(() =>
        {
            Assert.That(step.Status, Is.EqualTo(status));
            Assert.That((string?)JsonNode.Parse(step.Observation)?["error"], Is.EqualTo(error));
            Assert.That(sent, asked == 1 ? Is.EqualTo(new[] { operation }) : Is.Empty);
            Assert.That(notices, Is.EqualTo(asked));
        });
    }

    // AVIS11: the engine is looked at once, as the notice is decided, and ExecuteAsync takes that reading: an engine that
    // was not ready then and is ready a moment later does not run the call whose notice was not asked (it fails as
    // engine_unavailable, nothing reaches the engine). The host's Core answers a core not ready the first time, ready after.
    [Test]
    public async Task AnEngineReadyJustAfterTheNoticeWasLeftUnaskedDoesNotRunTheCall()
    {
        CoreProcessClient notReady = new();
        CoreProcessClient ready = ReadyCore();
        int looked = 0;
        var action = new JsonObject
        {
            ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "media.play.youtube",
            ["arguments"] = new JsonObject { ["query"] = "zentrovox" },
        };
        (List<NativeTurnStep> steps, List<string> sent, int notices) = await FormTurnAsync("pon uno de zentrovox", action,
            () => Interlocked.Increment(ref looked) == 1 ? notReady : ready, asked: 0, answers: ready);

        Assert.Multiple(() =>
        {
            Assert.That(steps.Select(static done => (done.Operation, done.Status)),
                Is.EqualTo(new[] { ("media.play.youtube", "failed") }));
            Assert.That((string?)JsonNode.Parse(steps.Single().Observation)?["error"], Is.EqualTo("engine_unavailable"));
            Assert.That(sent, Is.Empty);
            Assert.That(notices, Is.EqualTo(0));
        });
    }

    // AVIS11: the refusals of Unsaid that read the open windows as the call is sent (own_names_window, application_not_said,
    // new_file_named_after_window) still ask their notice, on purpose (AVIS9, AVIS10): read twice, a window that closes in
    // between would leave a call that runs with no notice. Nothing runs, and the notice is asked as before.
    [TestCase("cierra la calculadora, ya está", "baxy.exit", "{}", "Calculadora", "CalculatorApp", "own_names_window")]
    [TestCase("en la llamada de charla norte deja de que yo oiga, pero que me oigan", "client.deafen.set",
        """{"client":"discord","deafened":true}""", "Charla Norte", "CharlaNorte", "application_not_said")]
    [TestCase("En el libro almacen pon una tabla con tres filas", "file.write",
        """{"path":"home/libro_almacen.txt","text":"a;b;c"}""", "almacen - Excel", "EXCEL", "new_file_named_after_window")]
    public async Task ARefusalThatReadsTheOpenWindowsStillAsksItsNotice(string words, string operation, string arguments,
        string title, string process, string error)
    {
        CoreProcessClient core = ReadyCore();
        var action = new JsonObject
        {
            ["type"] = "turn.result", ["kind"] = "action", ["operation"] = operation, ["arguments"] = JsonNode.Parse(arguments),
        };
        (List<NativeTurnStep> steps, List<string> sent, int notices) = await FormTurnAsync(words, action, () => core,
            asked: 1, windows: () => [(title, process), ("Notas de cocina", "notas")]);

        NativeTurnStep step = steps.Single();
        Assert.Multiple(() =>
        {
            Assert.That(step.Status, Is.EqualTo("rejected"));
            Assert.That((string?)JsonNode.Parse(step.Observation)?["error"], Is.EqualTo(error));
            Assert.That(sent, Is.Empty);
            Assert.That(notices, Is.EqualTo(1));
        });
    }

    // AVIS11 (d): a «sí» that AnswerPendingAsync takes with nothing to run asks no notice: with nothing waiting
    // (nothing_pending), and with a call waiting whose question was published after these words arrived
    // (only_the_person_answers: the person spoke before BAXY asked), and with the call waiting when their «sí» came and
    // its time run out while the mind made the answer (confirmation_expired). Control: the same «sí» said after the question runs
    // the call waiting, and asks its notice. The first turn holds an app.open of an app nobody named (no notice: AVIS6);
    // the second turn's words arrived 5 s before it runs, so its notice is due.
    [TestCase("none", "failed", "nothing_pending", 0)]
    [TestCase("before", "rejected", "only_the_person_answers", 0)]
    [TestCase("after", "completed", null, 1)]
    [TestCase("expired", "failed", "confirmation_expired", 0)]
    public async Task AYesWithNothingForItToRunAsksNoNotice(string spoke, string status, string? error, int asked)
    {
        static JsonObject Result(string kind, string key, string value) => new()
        {
            ["type"] = "turn.result", ["kind"] = kind, [key] = value,
        };
        var open = new JsonObject
        {
            ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "app.close",
            ["arguments"] = new JsonObject { ["appId"] = "Calculadora" }, ["unnamed"] = true,
        };
        var yes = new JsonObject
        {
            ["type"] = "turn.result", ["kind"] = "action", ["operation"] = MindStep.ConfirmationAnswer,
            ["arguments"] = new JsonObject { ["answer"] = "yes" },
        };
        using var fake = new FakeMind();
        JsonObject Plan(bool held)
        {
            var plan = new JsonObject
            {
                ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
                ["replies"] = new JsonObject
                {
                    ["turn.decide"] = spoke == "none"
                        ? new JsonArray(yes.DeepClone())
                        : new JsonArray(open.DeepClone(), yes.DeepClone()),
                    ["turn.continue"] = spoke == "none"
                        ? new JsonArray(Result("conversation", "reply", "No había nada pendiente."))
                        : new JsonArray(Result("clarify", "question", "¿Abro la Calculadora?"),
                            Result("conversation", "reply", "Vale.")),
                },
                ["reply"] = new JsonObject
                {
                    ["turn.notice"] = new JsonObject
                    {
                        ["type"] = "turn.notice.result", ["notice"] = "Abro la calculadora.", ["slow"] = true,
                    },
                },
            };
            if (held)
            {
                plan["hold"] = new JsonObject { ["turn.decide"] = "mind-took-its-time" };
            }

            return plan;
        }

        fake.Script(Plan(held: false));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        CoreProcessClient core = ReadyCore();
        var sent = new List<string>();
        core.AnswersForTests = (prepared, _) =>
        {
            lock (sent)
            {
                sent.Add(prepared.OperationName);
            }

            return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId,
                prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}", true, false, null, null);
        };
        var steps = new List<NativeTurnStep>();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = () => core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => null,
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
        }, clock);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);

        // Their «sí»: said 5 s before the first turn asks its question (before), or after it (after).
        long spokeBefore = Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency;
        bool waiting = false;
        if (spoke != "none")
        {
            await loop.RunAsync("abre algo para hacer cuentas", Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency,
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
            await NoticesAskedAsync(fake, 0, 1);
            waiting = loop.HasPendingConfirmation;
        }

        int before = fake.Requests("turn.notice").Count;
        long arrived = spoke == "before" ? spokeBefore : Stopwatch.GetTimestamp();
        if (spoke != "before")
        {
            // Said now (after the question, when there is one), and the mind takes past the notice's wait to answer.
            clock.Skip(SilenceNotice.After + TimeSpan.FromSeconds(0.5));
        }

        if (spoke == "expired")
        {
            // The «sí» finds the call waiting; while the mind makes the answer, the call's time runs out.
            fake.Script(Plan(held: true));
            Task turn = loop.RunAsync("sí", arrived, CancellationToken.None);
            var waited = Stopwatch.StartNew();
            while (fake.Requests("turn.decide").Count < 2 && !turn.IsCompleted && waited.Elapsed < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(20);
            }

            clock.Skip(NativeTurnLoop.ProposalLifetime + TimeSpan.FromMinutes(1));
            fake.Open("mind-took-its-time");
            await turn.WaitAsync(TimeSpan.FromSeconds(60));
        }
        else
        {
            await loop.RunAsync("sí", arrived, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(60));
        }

        await NoticesAskedAsync(fake, asked, spoke == "none" ? 1 : 2);

        NativeTurnStep answered = steps.Last();
        Assert.Multiple(() =>
        {
            Assert.That(waiting, Is.EqualTo(spoke != "none"));
            Assert.That(before, Is.EqualTo(0));
            Assert.That(answered.Status, Is.EqualTo(status));
            Assert.That((string?)JsonNode.Parse(answered.Observation)?["error"], Is.EqualTo(error));
            Assert.That(sent, asked == 1 ? Is.EqualTo(new[] { "app.close" }) : Is.Empty);
            Assert.That(fake.Requests("turn.notice"), Has.Count.EqualTo(asked));
        });
    }

    // AVIS11: WaitsForTheYes foresees a memory call's refusal on the arguments the model wrote, as Prepare checks them:
    // no rewrite before Prepare may touch a memory call. SaidFolders reaches a call by its «path» or «folder» (its other
    // rules and those of SaidVerbs and SaidApplication name their operations, none of memory), SaidVerbs copies by a
    // «copy» argument; no memory operation takes any of them. A rule that came to name a memory operation is not caught
    // here: it must be weighed on the rewritten call (WaitsForTheYes).
    [Test]
    public void NoRewriteBeforePrepareReachesAMemoryCall()
    {
        string[] memory = [.. Baxy.Kernel.Operations.ProductCatalog.ToolDescriptors
            .Where(static descriptor => MemoryOperationProtector.IsMemoryOperation(descriptor.Name))
            .Select(static descriptor => descriptor.Name)];
        string[] reached = [.. Baxy.Kernel.Operations.ProductCatalog.ToolDescriptors
            .Where(static descriptor => MemoryOperationProtector.IsMemoryOperation(descriptor.Name))
            .Where(static descriptor =>
                descriptor.ArgumentsSchema.Properties.Any(static property => property.Name is "path" or "folder" or "copy"))
            .Select(static descriptor => descriptor.Name)];

        Assert.Multiple(() =>
        {
            Assert.That(memory, Has.Length.GreaterThan(5));
            Assert.That(reached, Is.Empty);
        });
    }

    // AVIS11: one turn of the person's words in normal mode with the first call and a reply after it; the notice already
    // due (5 s). The host's Core is core (null: no engine); answers is the engine that answers completed (core's, or
    // the one given). What ran, what reached the engine, and the notices asked.
    private static async Task<(List<NativeTurnStep> Steps, List<string> Sent, int Notices)> FormTurnAsync(string words,
        JsonObject decide, Func<CoreProcessClient?> core, int asked, CoreProcessClient? answers = null,
        Func<IReadOnlyList<(string Title, string? Process)>>? windows = null)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["delay"] = new JsonObject { ["turn.notice"] = 0.3 },
            ["reply"] = new JsonObject
            {
                ["turn.decide"] = decide,
                ["turn.notice"] = new JsonObject { ["type"] = "turn.notice.result", ["notice"] = "Lo hago.", ["slow"] = true },
                ["turn.continue"] = new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = "Vale." },
            },
        });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        var sent = new List<string>();
        // Not the host's Core when answers is given: the test that counts its looks gives it.
        CoreProcessClient? answering = answers ?? core();
        if (answering is not null)
        {
            answering.AnswersForTests = (prepared, _) =>
            {
                lock (sent)
                {
                    sent.Add(prepared.OperationName);
                }

                return new OperationResponse(ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"),
                    prepared.MissionId, prepared.InvocationId, OperationStatuses.Completed, "{\"status\":\"completed\"}",
                    true, false, null, null);
            };
        }

        var steps = new List<NativeTurnStep>();
        var clock = new ManualClock { OwnTimers = true };
        var loop = new NativeTurnLoop(new NativeTurnLoop.Host
        {
            Core = core,
            Mind = () => mind,
            Registry = static () => new RetryableOperationRegistry(),
            MemoryProtector = static () => new MemoryOperationProtector(
                new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")),
            Publish = static (_, _) => { },
            Fail = static _ => { },
            Notice = static _ => { },
            NoticeHeard = static () => true,
            StepCompleted = steps.Add,
            Windows = windows,
        }, clock);
        Baxy.Kernel.Policy.ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            Baxy.Kernel.Policy.ConfirmationMode.Normal);
        await loop.RunAsync(words, Stopwatch.GetTimestamp() - 5 * Stopwatch.Frequency, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(60));
        await NoticesAskedAsync(fake, asked, 1);
        return (steps, sent, fake.Requests("turn.notice").Count);
    }

    // AVIS8, AVIS10: a notice is asked as its call starts, before the turn's next request to the mind, and the fake logs its
    // requests in the order they come. So the notices of a turn are all in the log once its turn.continue (the one after
    // its last call) is: that is what is waited for first, also when none is expected (a count of none is already met, so
    // waiting only for it would assert on a log the notice may not have reached yet and pass on nothing). «continued» is
    // the number of turn.continue requests the fake has been sent by then, over every turn of the test. Then the notices
    // asked are waited for (at most 30 s on a loaded machine, never a fixed time); neither coming fails the test. The
    // fake's log read while the fake writes it may be refused (IOException, seen in SessionTests on this machine): that
    // read counts as none yet.
    private static async Task NoticesAskedAsync(FakeMind fake, int count, int continued)
    {
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < TimeSpan.FromSeconds(30))
        {
            try
            {
                if (fake.Requests("turn.continue").Count >= continued && fake.Requests("turn.notice").Count >= count)
                {
                    return;
                }
            }
            catch (System.IO.IOException)
            {
                // Read again in a moment.
            }

            await Task.Delay(20);
        }

        Assert.Fail($"the mind was not asked for {continued} turn.continue and {count} turn.notice in 30 s");
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly List<Timer> _timers = [];
        private long _skipped;

        internal DateTimeOffset Now { get; set; } = new(2026, 10, 22, 10, 0, 0, TimeSpan.Zero);

        // AVIS8 (lector del supervisor, 28-11: the notice tests waited on the real clock, Task.Delay, and would fail now and
        // then on a loaded machine): with its own timers, a timer made on this clock fires only when Skip passes its due
        // time, never by itself; and its timestamps are the system's plus what Skip passed, so a moment taken from
        // Stopwatch.GetTimestamp (the loop's own clock for the person's words and BAXY's question) stays comparable.
        internal bool OwnTimers { get; init; }

        public override DateTimeOffset GetUtcNow() => Now;

        public override long GetTimestamp() => Stopwatch.GetTimestamp() + Interlocked.Read(ref _skipped);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (!OwnTimers)
            {
                return base.CreateTimer(callback, state, dueTime, period);
            }

            var timer = new Timer(this, callback, state);
            timer.Change(dueTime, period);
            lock (_timers)
            {
                _timers.Add(timer);
            }

            return timer;
        }

        // Passes that much time at once: the timers due by then fire, each once, on the caller's thread. A timer made or
        // changed with a due time of zero (or less) fires at the next Skip, not at once (SilenceNotice never asks for one).
        internal void Skip(TimeSpan passed)
        {
            Now += passed;
            Interlocked.Add(ref _skipped, (long)(passed.TotalSeconds * Stopwatch.Frequency));
            Timer[] timers;
            lock (_timers)
            {
                timers = [.. _timers];
            }

            foreach (Timer timer in timers)
            {
                timer.FireIfDue();
            }
        }

        private sealed class Timer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            private readonly object _gate = new();
            private long? _due;
            private TimeSpan _period = Timeout.InfiniteTimeSpan;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (_gate)
                {
                    _due = dueTime == Timeout.InfiniteTimeSpan ? null
                        : clock.GetTimestamp() + (long)(Math.Max(0, dueTime.TotalSeconds) * Stopwatch.Frequency);
                    _period = period;
                }

                return true;
            }

            internal void FireIfDue()
            {
                lock (_gate)
                {
                    if (_due is not { } due || clock.GetTimestamp() < due)
                    {
                        return;
                    }

                    _due = _period == Timeout.InfiniteTimeSpan || _period <= TimeSpan.Zero ? null
                        : clock.GetTimestamp() + (long)(_period.TotalSeconds * Stopwatch.Frequency);
                }

                callback(state);
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    _due = null;
                }

                lock (clock._timers)
                {
                    clock._timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    // A payload that seals nothing: the memory calls a test only weighs are prepared as the App prepares them.
    private sealed class PlainPayload : Baxy.Security.Windows.IProtectedPayload
    {
        public string ProtectionMode => "test";

        public byte[] Seal(ReadOnlySpan<byte> plaintext, string purpose) => plaintext.ToArray();

        public byte[] Open(ReadOnlySpan<byte> envelope, string purpose) => envelope.ToArray();
    }
}
