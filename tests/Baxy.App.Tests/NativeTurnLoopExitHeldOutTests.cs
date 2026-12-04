using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using Baxy.Contracts;
using Baxy.Kernel.Policy;
using NUnit.Framework;

namespace Baxy.App.Tests;

// DEF2 held-out (v1511d2_docs\heldout_escenarios.md, written by an agent that did not see the change): closing BAXY
// (baxy.exit) after something BAXY left open. One test per scenario, numbered as there.
public sealed partial class NativeTurnLoopTests
{
    // 1, 2, 3: the last line of BAXY's ended in «¿La activo?» and the model calls only baxy.exit. In Sin frenos it goes at
    // once; in normal mode, and with a mode file that cannot be read (here it says «bypass» but is locked), it is held
    // with cause exit_answering_baxy.
    [TestCase(ConfirmationMode.Bypass, false, false)]
    [TestCase(ConfirmationMode.Normal, false, true)]
    [TestCase(ConfirmationMode.Bypass, true, true)]
    public async Task ClosingBaxyHeldOutAfterAQuestion(ConfirmationMode mode, bool unreadable, bool held)
    {
        using var fake = new FakeMind();
        fake.Script(Says("Tu memoria está apagada. ¿La activo?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        (List<string> sent, List<NativeTurnStep> steps, NativeTurnLoop loop) = ExitLoop(mind);
        string root = MemoryOperationProtector.ResolveDataRoot();
        ConfirmationModeStore.Write(root, mode);

        await loop.RunAsync("¿qué recuerdas de mí?", Stopwatch.GetTimestamp(), CancellationToken.None);
        fake.Script(CallsThenReplies("baxy.exit", [], "Hasta luego."));
        int before = fake.Requests("turn.continue").Count;
        using (unreadable
            ? new FileStream(Path.Combine(root, ConfirmationModeStore.FileName), FileMode.Open, FileAccess.Read,
                FileShare.None)
            : null)
        {
            await loop.RunAsync("ciérrate", Stopwatch.GetTimestamp(), CancellationToken.None);
        }

        AssertExit(fake, before, sent, steps, loop, held);
    }

    // 4, 5: a confirmation of BAXY's waits (the memory its own result offered, held in every mode) and the person answers
    // in this turn; the model calls only baxy.exit. In Sin frenos it goes at once and nothing new waits with
    // exit_answering_baxy; in normal mode it is held with that cause.
    [TestCase(true)]
    [TestCase(false)]
    public async Task ClosingBaxyHeldOutWhileAConfirmationWaits(bool bypass)
    {
        using var fake = new FakeMind();
        JsonObject first = CallsThenSays("memory.list", new JsonObject { ["limit"] = 20, ["offset"] = 0, ["version"] = 1 });
        first["replies"] = new JsonObject
        {
            ["turn.continue"] = new JsonArray(
                new JsonObject
                {
                    ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "memory.enable",
                    ["arguments"] = new JsonObject { ["enabled"] = true, ["version"] = 1 },
                },
                new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = "¿Activo la memoria?" }),
        };
        ((JsonObject)first["reply"]!).Remove("turn.continue");
        fake.Script(first);
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        (List<string> sent, List<NativeTurnStep> steps, NativeTurnLoop loop) =
            ExitLoop(mind, memoryOff: true);
        ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            bypass ? ConfirmationMode.Bypass : ConfirmationMode.Normal);

        await loop.RunAsync("¿qué te conté del jardín del vecino?", Stopwatch.GetTimestamp(), CancellationToken.None);
        Assert.That(loop.HasPendingConfirmation, Is.True, "the memory BAXY offered waits");
        fake.Script(CallsThenReplies("baxy.exit", [], "Hasta luego."));
        int before = fake.Requests("turn.continue").Count;
        await loop.RunAsync("no, déjalo y ciérrate", Stopwatch.GetTimestamp(), CancellationToken.None);

        AssertExit(fake, before, sent, steps, loop, held: !bypass);
    }

    // 6, 7: the turn before, a result of BAXY's offered something (the memory) and this turn the person answers; the model
    // calls the alarm and then baxy.exit. In Sin frenos both go, in that order, and nothing waits; in normal mode the
    // alarm goes and baxy.exit is held with exit_answering_baxy.
    [TestCase(true)]
    [TestCase(false)]
    public async Task ClosingBaxyHeldOutAfterAnOfferWithTheAlarmBeforeIt(bool bypass)
    {
        using var fake = new FakeMind();
        fake.Script(CallsThenReplies("memory.list", new JsonObject { ["limit"] = 20, ["offset"] = 0, ["version"] = 1 },
            "Tu memoria está apagada. Puedo encenderla si quieres."));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        (List<string> sent, _, NativeTurnLoop loop) =
            ExitLoop(mind, memoryOff: true);
        ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(),
            bypass ? ConfirmationMode.Bypass : ConfirmationMode.Normal);

        await loop.RunAsync("¿qué te conté del dentista?", Stopwatch.GetTimestamp(), CancellationToken.None);
        sent.Clear();
        fake.Script(AlarmThen(fake, Exit(), Reply("Hasta luego.")));
        int before = fake.Requests("turn.continue").Count;
        await loop.RunAsync("da igual; despiértame a las seis y apágate", Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonNode? exitSeen = JsonNode.Parse((string)fake.Requests("turn.continue")[before + 1]["observation"]!);
        Assert.Multiple(() =>
        {
            Assert.That(sent, Is.EqualTo(bypass ? new[] { "schedule.alarms", "baxy.exit" } : new[] { "schedule.alarms" }));
            Assert.That(loop.HasPendingConfirmation, Is.EqualTo(!bypass));
            Assert.That((string?)exitSeen?["cause"], bypass ? Is.Null : Is.EqualTo(NativeTurnLoop.ExitCause));
        });
    }

    // 8, 9: normal mode; the turn before did not end asking (9: the one before it did) and left nothing open: baxy.exit
    // goes at once (only the turn right before counts).
    [TestCase(false)]
    [TestCase(true)]
    public async Task ClosingBaxyHeldOutAfterAPlainLine(bool questionTwoTurnsBack)
    {
        using var fake = new FakeMind();
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        (List<string> sent, List<NativeTurnStep> steps, NativeTurnLoop loop) = ExitLoop(mind);
        ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(), ConfirmationMode.Normal);

        if (questionTwoTurnsBack)
        {
            fake.Script(Says("Tu memoria está apagada. ¿La activo?"));
            await loop.RunAsync("¿qué recuerdas de mí?", Stopwatch.GetTimestamp(), CancellationToken.None);
        }

        fake.Script(Says("Son las cinco y diez."));
        await loop.RunAsync("¿qué hora es?", Stopwatch.GetTimestamp(), CancellationToken.None);
        fake.Script(CallsThenReplies("baxy.exit", [], "Hasta luego."));
        int before = fake.Requests("turn.continue").Count;
        await loop.RunAsync("ciérrate", Stopwatch.GetTimestamp(), CancellationToken.None);

        AssertExit(fake, before, sent, steps, loop, held: false);
    }

    // 10: Sin frenos, the last line ended asking, and the model calls baxy.exit twice in the same turn: both go, in their
    // order, and nothing waits.
    [Test]
    public async Task ClosingBaxyHeldOutCalledTwiceInBypass()
    {
        using var fake = new FakeMind();
        fake.Script(Says("Tu memoria está apagada. ¿La activo?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        (List<string> sent, _, NativeTurnLoop loop) = ExitLoop(mind);
        ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(), ConfirmationMode.Bypass);

        await loop.RunAsync("¿qué recuerdas de mí?", Stopwatch.GetTimestamp(), CancellationToken.None);
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject { ["turn.decide"] = Exit() },
            ["replies"] = new JsonObject { ["turn.continue"] = Later(fake, Exit(), Reply("Hasta luego.")) },
        });
        await loop.RunAsync("ciérrate", Stopwatch.GetTimestamp(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(sent, Is.EqualTo(new[] { "baxy.exit", "baxy.exit" }));
            Assert.That(loop.HasPendingConfirmation, Is.False);
        });
    }

    // 11: normal mode, the last line ended asking; the model calls baxy.exit, another call, and baxy.exit again: the first
    // is held with exit_answering_baxy (the other call: see below).
    [Test]
    public async Task ClosingBaxyHeldOutThenAnotherCallInNormalMode()
    {
        using var fake = new FakeMind();
        fake.Script(Says("Tu memoria está apagada. ¿La activo?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        (List<string> sent, List<NativeTurnStep> steps, NativeTurnLoop loop) = ExitLoop(mind);
        ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(), ConfirmationMode.Normal);

        await loop.RunAsync("¿qué recuerdas de mí?", Stopwatch.GetTimestamp(), CancellationToken.None);
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject { ["turn.decide"] = Exit() },
            ["replies"] = new JsonObject
            {
                ["turn.continue"] = Later(fake, Alarm(), Exit(), Reply("¿Cierro BAXY?")),
            },
        });
        int before = fake.Requests("turn.continue").Count;
        await loop.RunAsync("ciérrate", Stopwatch.GetTimestamp(), CancellationToken.None);

        JsonNode? firstExit = JsonNode.Parse((string)fake.Requests("turn.continue")[before]["observation"]!);
        Assert.Multiple(() =>
        {
            Assert.That((string?)firstExit?["status"], Is.EqualTo("needs_confirmation"));
            Assert.That((string?)firstExit?["cause"], Is.EqualTo(NativeTurnLoop.ExitCause));
            Assert.That(steps.First(static step => step.Operation == "baxy.exit").Sent, Is.False);
            Assert.That(sent, Has.No.Member("baxy.exit"));
        });

        // The scenario also expected the other call to go in its order. In normal mode, once a call is held the turn
        // runs no later call of the model's (the base, 8d140243a, does so; DEF2 does not touch normal mode): that part
        // is left out here and reported, not forced.
    }

    // 12: normal mode, the turn before ended asking, and this turn is a heartbeat: a heartbeat never holds with
    // exit_answering_baxy (whatever else it does with the call).
    [Test]
    public async Task ClosingBaxyHeldOutInAHeartbeat()
    {
        using var fake = new FakeMind();
        fake.Script(Says("Tu memoria está apagada. ¿La activo?"));
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        (_, List<NativeTurnStep> steps, NativeTurnLoop loop) = ExitLoop(mind);
        ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(), ConfirmationMode.Normal);

        await loop.RunAsync("¿qué recuerdas de mí?", Stopwatch.GetTimestamp(), CancellationToken.None);
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject { ["turn.beat"] = Exit(), ["turn.continue"] = Reply("Hasta luego.") },
        });
        int before = fake.Requests("turn.continue").Count;
        await loop.RunBeatAsync(new JsonObject(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        string?[] causes = [.. fake.Requests("turn.continue").Skip(before)
            .Select(static request => (string?)JsonNode.Parse((string)request["observation"]!)?["cause"])];
        Assert.Multiple(() =>
        {
            Assert.That(steps.Count(static step => step.Operation == "baxy.exit"), Is.EqualTo(1), "the beat made the call");
            Assert.That(causes, Has.No.Member(NativeTurnLoop.ExitCause));
        });
    }

    private static JsonObject Exit() => new()
    {
        ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "baxy.exit", ["arguments"] = new JsonObject(),
    };

    private static JsonObject Alarm() => new()
    {
        ["type"] = "turn.result", ["kind"] = "action", ["operation"] = "schedule.alarms",
        ["arguments"] = new JsonObject { ["action"] = "create", ["at"] = "06:00" },
    };

    private static JsonObject AlarmThen(FakeMind fake, params JsonNode[] then) => new()
    {
        ["reply"] = new JsonObject { ["turn.decide"] = Alarm() },
        ["replies"] = new JsonObject { ["turn.continue"] = Later(fake, then) },
    };

    // The fake mind answers the n-th turn.continue of its whole life with the n-th of «replies»: the ones earlier turns
    // already had are filled first, so the chain starts with this turn.
    private static JsonArray Later(FakeMind fake, params JsonNode[] chain)
    {
        var replies = new JsonArray();
        for (int earlier = fake.Requests("turn.continue").Count; earlier > 0; earlier--)
        {
            replies.Add(Reply("—"));
        }

        foreach (JsonNode reply in chain)
        {
            replies.Add(reply);
        }

        return replies;
    }

    // The model called only baxy.exit in the last turn (its observation is the turn's first turn.continue, index before).
    private static void AssertExit(FakeMind fake, int before, List<string> sent, List<NativeTurnStep> steps,
        NativeTurnLoop loop, bool held)
    {
        JsonNode? observed = JsonNode.Parse((string)fake.Requests("turn.continue")[before]["observation"]!);
        Assert.Multiple(() =>
        {
            Assert.That(sent.Where(static operation => operation == "baxy.exit"),
                held ? Is.Empty : Is.EqualTo(new[] { "baxy.exit" }));
            Assert.That(steps.Last(static step => step.Operation == "baxy.exit").Sent, Is.EqualTo(!held));
            Assert.That(loop.HasPendingConfirmation, Is.EqualTo(held));
            Assert.That((string?)observed?["cause"], held ? Is.EqualTo(NativeTurnLoop.ExitCause) : Is.Null);
        });
    }
}
