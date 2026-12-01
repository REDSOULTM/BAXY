using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using Baxy.Kernel.Policy;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// APPB9C (RVAPPB9 C1 and C2): what the view shows of a call held for the person's «sí», held by the App (its own rule,
/// before the call runs: CONS6's application nobody named) or by the kernel (its challenge, once the call went to run:
/// encargo 96's setting of Windows). While the card waits, no step is running nor done; after their «no», nothing is in
/// «Qué hice» (the card says nothing was done); after their «sí», the call that runs starts its step and ends it with its
/// result. The turn goes through the real loop, the view model's channel (what store.ts and the overlay read) and the
/// small engine of <see cref="SystemChangeYesTests"/>, which challenges a call without a token and runs one with it.
/// </summary>
[TestFixture]
public sealed class HeldCallStepTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task WhileTheCardWaitsNoStepIsRunningNorDone(bool byKernel)
    {
        await using var held = await Held.StartAsync(byKernel);

        await held.AskAsync();

        Assert.Multiple(() =>
        {
            Assert.That(held.Loop.HasPendingConfirmation, Is.True);
            Assert.That(held.Requests, Has.Length.EqualTo(byKernel ? 1 : 0), "only the kernel's hold went to run");
            Assert.That(Unended(held.StepEvents(0)), Is.Empty, "a step the view started (caption, walk) is ended");
            Assert.That(held.Steps(), Is.Empty, "no step of «Qué hice»");
            Assert.That(held.OverlaySteps(), Is.Empty, "no step on the overlay");
        });
    }

    [TestCase(false, true)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(true, false)]
    public async Task AfterTheYesTheCallThatRunsIsAStepEndedWithItsResult(bool byKernel, bool button)
    {
        await using var held = await Held.StartAsync(byKernel);
        await held.AskAsync();
        int before = held.Events.Count;

        await held.AnswerAsync(yes: true, button);

        IReadOnlyList<JsonObject> events = held.StepEvents(before);
        JsonObject[] steps = held.Steps();
        Assert.Multiple(() =>
        {
            Assert.That(held.Loop.HasPendingConfirmation, Is.False);
            Assert.That(held.Requests[^1], Does.Contain("confirmationToken"), "it ran, with the kernel's token");
            Assert.That(steps, Has.Length.EqualTo(1), "the call that ran is the one step of «Qué hice»");
            Assert.That(steps.Select(static s => (string?)s["status"]), Has.None.EqualTo("run"), "ended with its result");
            Assert.That(events.Where(static e => (string?)e["phase"] == "start").Select(static e => (string?)e["id"]),
                Does.Contain((string?)steps[0]["id"]), "its step started when it went to run");
            Assert.That(Unended(events), Is.Empty);
            Assert.That(held.OverlaySteps().Select(static s => s.Status).ToArray(),
                Has.Length.EqualTo(1).And.None.EqualTo("run"), "the overlay shows it ended");
        });
    }

    [TestCase(false, true)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    public async Task AfterTheNoNothingIsInWhatIDid(bool byKernel, bool button)
    {
        await using var held = await Held.StartAsync(byKernel);
        await held.AskAsync();
        int sent = held.Requests.Length;

        await held.AnswerAsync(yes: false, button);

        Assert.Multiple(() =>
        {
            Assert.That(held.Loop.HasPendingConfirmation, Is.False);
            Assert.That(held.Requests, Has.Length.EqualTo(sent), "nothing more went to the engine");
            Assert.That(held.Steps(), Is.Empty, "no step of «Qué hice»: the card says nothing was done");
            Assert.That(Unended(held.StepEvents(0)), Is.Empty);
            Assert.That(held.OverlaySteps(), Is.Empty);
        });
    }

    // APPB9D (VIVO41: on a slow PC the kernel's challenge took 1.6-3.5 s to come back, and all that while the view showed
    // the step under «Qué hice»): with an engine that answers 3 s late, what the view gets while the call goes and comes
    // back is one step that is running, and nothing done; only after the answer does the step leave (the kernel held it)
    // or end with its result (it ran). A call the App holds sends nothing and starts no step. Chat.tsx titles a reply whose
    // steps are all running «Trabajando», not «Qué hice» (view.spec: «el título del detalle dice el tiempo que es»).
    [TestCase(Slow.KernelHolds)]
    [TestCase(Slow.Runs)]
    [TestCase(Slow.AppHolds)]
    public async Task OnASlowPcTheViewGetsOnlyARunningStepWhileTheCallGoesAndComesBack(Slow slow)
    {
        const int Late = 3000;
        await using var held = await Held.StartAsync(slow != Slow.AppHolds, Late, holds: slow != Slow.Runs);
        var clock = Stopwatch.StartNew();

        Task asked = held.AskAsync();
        while (!asked.IsCompleted && held.StepEvents(0).Count == 0)
        {
            await Task.Delay(20);
        }

        TimeSpan started = clock.Elapsed;
        await Task.Delay(Late / 2);
        bool waiting = !asked.IsCompleted;
        JsonObject[] during = held.Steps();
        IReadOnlyList<JsonObject> begun = held.StepEvents(0);
        await asked;
        TimeSpan answered = clock.Elapsed;
        JsonObject[] after = held.Steps();
        TestContext.Out.WriteLine($"{slow}: start at {started.TotalMilliseconds:0} ms, answer at {answered.TotalMilliseconds:0} ms");
        TestContext.Out.WriteLine("during: " + new JsonArray([.. during.Select(static s => s.DeepClone())]).ToJsonString());
        TestContext.Out.WriteLine("after: " + new JsonArray([.. after.Select(static s => s.DeepClone())]).ToJsonString());

        Assert.Multiple(() =>
        {
            if (slow == Slow.AppHolds)
            {
                Assert.That(held.Requests, Is.Empty, "nothing went to run");
                Assert.That(begun, Is.Empty, "no step started");
                Assert.That(during.Concat(after), Is.Empty, "nothing in the reply's steps");
                Assert.That(held.Loop.HasPendingConfirmation, Is.True);
                return;
            }

            Assert.That(waiting, Is.True, "half way through the engine's 3 s the call had not come back");
            Assert.That(answered - started, Is.GreaterThan(TimeSpan.FromMilliseconds(Late * 0.8)), "the window lasted the engine's delay");
            Assert.That(begun.Select(static e => (string?)e["phase"]), Is.EqualTo(new[] { "start" }), "only its start, no end yet");
            Assert.That(during.Select(static s => (string?)s["status"]), Is.EqualTo(new[] { "run" }), "one step, running: nothing done");
            Assert.That(during.Select(static s => (string?)s["label"]), Is.EqualTo(new[] { (string?)begun[0]["label"] }),
                "the step's label is the call's, as its start said it");
            Assert.That(Unended(held.StepEvents(0)), Is.Empty, "its end came with the answer");
            if (slow == Slow.KernelHolds)
            {
                Assert.That(held.Loop.HasPendingConfirmation, Is.True);
                Assert.That(after, Is.Empty, "the challenge took the step off: only the card is left");
            }
            else
            {
                Assert.That(held.Loop.HasPendingConfirmation, Is.False);
                Assert.That(after.Select(static s => (string?)s["status"]).ToArray(), Has.Length.EqualTo(1).And.None.EqualTo("run"),
                    "it ran: its step ended with its result");
            }
        });
    }

    public enum Slow
    {
        /// <summary>The kernel challenges the call, 3 s late (VIVO41's slow PC).</summary>
        KernelHolds,

        /// <summary>The engine runs the call and takes 3 s.</summary>
        Runs,

        /// <summary>The App holds it before it goes (an application nobody named): the engine is never asked.</summary>
        AppHolds,
    }

    // The steps whose start the view got with no end after it (store.ts keeps their «label…» caption until one comes).
    private static string?[] Unended(IReadOnlyList<JsonObject> events)
    {
        var open = new List<string?>();
        foreach (JsonObject step in events)
        {
            string? id = (string?)step["id"];
            open.Remove(id);
            if ((string?)step["phase"] == "start")
            {
                open.Add(id);
            }
        }

        return [.. open];
    }

    private sealed class Held : IAsyncDisposable
    {
        private readonly FakeMind _fake;
        private readonly MindSidecarClient _mind;
        private readonly CoreProcessClient _core;
        private readonly MainWindowViewModel _viewModel;
        private readonly ChannelHarness _view;
        private readonly string _requests;
        private readonly bool _byKernel;

        private Held(FakeMind fake, MindSidecarClient mind, CoreProcessClient core, MainWindowViewModel viewModel,
            ChannelHarness view, string requests, bool byKernel)
        {
            _fake = fake;
            _mind = mind;
            _core = core;
            _viewModel = viewModel;
            _view = view;
            _requests = requests;
            _byKernel = byKernel;
            // The view model's own host hands each step to its channel (MainWindowViewModel: StepStarted, StepCompleted).
            const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
            object shown = typeof(MainWindowViewModel).GetField("_loop", Private)!.GetValue(viewModel)!;
            var host = (NativeTurnLoop.Host)typeof(NativeTurnLoop).GetField("_host", Private)!.GetValue(shown)!;
            var registry = new RetryableOperationRegistry();
            Loop = new NativeTurnLoop(new NativeTurnLoop.Host
            {
                Core = () => _core,
                Mind = () => _mind,
                Registry = () => registry,
                MemoryProtector = static () => null,
                Publish = static (_, _) => { },
                Fail = static _ => { },
                Notice = static _ => { },
                NoticeHeard = static () => false,
                StepStarted = host.StepStarted,
                StepCompleted = host.StepCompleted,
            });
        }

        internal NativeTurnLoop Loop { get; }

        internal IReadOnlyList<JsonObject> Events => _view.Sink.Events;

        internal string[] Requests => File.Exists(_requests) ? File.ReadAllLines(_requests) : [];

        internal static async Task<Held> StartAsync(bool byKernel, int delayMilliseconds = 0, bool holds = true)
        {
            var fake = new FakeMind();
            ConfirmationModeStore.Write(MemoryOperationProtector.ResolveDataRoot(), ConfirmationMode.Normal);
            string requests = Path.Combine(fake.Folder, "engine-requests.jsonl");
            MindSidecarClient mind = await FakeMind.StartClientAsync();
            CoreProcessClient core = await SystemChangeYesTests.StartEngineAsync(fake.Folder, requests, delayMilliseconds, holds);
            var viewModel = new MainWindowViewModel();
            return new Held(fake, mind, core, viewModel, new ChannelHarness(viewModel), requests, byKernel);
        }

        internal async Task AskAsync()
        {
            _fake.Script(Reply("turn.decide", _byKernel
                ? Call("input.visible.click", new JsonObject { ["label"] = "Encender ahora" })
                // CONF1 1: an app.open marked «unnamed» is no longer held; an app.close so marked still is (CONS6).
                : Call("app.close", new JsonObject { ["appId"] = "Símbolo del sistema" }, unnamed: true),
                new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = "¿Sigo?" }));
            await Loop.RunAsync(_byKernel ? "pulsa encender ahora" : "cierra la aplicación administrator",
                Stopwatch.GetTimestamp(), CancellationToken.None);
        }

        internal async Task AnswerAsync(bool yes, bool button)
        {
            _fake.Script(Reply(button ? "turn.confirm" : "turn.decide",
                Call("confirmation.answer", new JsonObject { ["answer"] = yes ? "yes" : "no" }),
                new JsonObject { ["type"] = "turn.result", ["kind"] = "conversation", ["reply"] = yes ? "Hecho." : "Vale." }));
            if (button)
            {
                await Loop.AnswerConfirmationAsync(yes, yes ? "Sí" : "No", Stopwatch.GetTimestamp(), CancellationToken.None);
            }
            else
            {
                await Loop.RunAsync(yes ? "sí" : "no", Stopwatch.GetTimestamp(), CancellationToken.None);
            }
        }

        internal IReadOnlyList<JsonObject> StepEvents(int from) =>
            [.. Events.Skip(from).Where(static e => (string?)e["type"] == "step")];

        // The steps of BAXY's replies in the conversation, as their last version was published.
        internal JsonObject[] Steps() =>
        [
            .. _view.Sink.Items.Where(static i => (string?)i["who"] == "baxy")
                .SelectMany(static i => (i["steps"] as JsonArray ?? []).OfType<JsonObject>()),
        ];

        internal IReadOnlyList<OverlayStep> OverlaySteps()
        {
            var overlay = new OverlayModel();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            foreach (JsonObject e in Events)
            {
                overlay.Apply(e, now);
            }

            return overlay.Snapshot(now, 0, english: false)?.Steps ?? [];
        }

        public async ValueTask DisposeAsync()
        {
            await _view.DisposeAsync();
            await _viewModel.DisposeAsync();
            await _core.DisposeAsync();
            await _mind.DisposeAsync();
            _fake.Dispose();
        }

        private static JsonObject Call(string operation, JsonObject arguments, bool unnamed = false)
        {
            var call = new JsonObject
            {
                ["type"] = "turn.result",
                ["kind"] = "action",
                ["operation"] = operation,
                ["arguments"] = arguments,
            };
            if (unnamed)
            {
                call["unnamed"] = true;
            }

            return call;
        }

        private static JsonObject Reply(string first, JsonObject call, JsonObject then) => new()
        {
            ["reply"] = new JsonObject { [first] = call, ["turn.continue"] = then },
        };
    }
}
