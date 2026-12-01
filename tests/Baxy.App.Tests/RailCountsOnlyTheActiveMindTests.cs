using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Baxy.Kernel.Operations;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// RAILU1 (INFORME_PLAN158 fila 6; NOTAS_1.5.7 «Capacidades», defects 1-3): the rail's «Capacidades» paints a figure only if it
/// came with the identity of the mind that produced it and that mind is the active one; otherwise «—». The decision «what
/// runs or what comes» is «what runs» (00_IDENTIDAD: the program says what it does): the mind that answers has its figure
/// from its hello to the moment it stops, whatever the file says of the profile chosen meanwhile, and nothing is painted
/// from a mind that was cut, replaced or lost, however late its figure arrives. Simulated minds (FakeMind) and simulated
/// clocks: a turn is a held gate and a slow start is a held request, never a wait on a real model.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class RailCountsOnlyTheActiveMindTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private Process? _engine;

    [SetUp]
    public void SetUp() => Environment.SetEnvironmentVariable(ExternalModel.NoCheckVariable, "1");

    [TearDown]
    public void TearDown()
    {
        if (_engine is { } engine)
        {
            try
            {
                engine.Kill();
                engine.WaitForExit(5000);
            }
            catch (InvalidOperationException)
            {
                // already ended
            }

            engine.Dispose();
            _engine = null;
        }

        foreach (string name in OtherModelWhileOwnLoadsTests.StartVariables)
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    /// <summary>
    /// Defect 2 (r404): the person chooses a profile while a turn runs. The mind that runs has its figure and goes on answering
    /// that turn with those tools; the rail said «—» from the write until the next hello. It keeps saying the running mind's
    /// figure, never the chosen profile's (195 does not run), until that mind stops; then the new mind's, at its hello.
    /// </summary>
    [Test]
    public async Task AProfileChosenDuringATurnKeepsTheCountOfTheMindThatRuns()
    {
        using var fake = new FakeMind();
        Baxy.Kernel.Policy.ToolProfileStore.WritePreset(fake.DataRoot, "esencial");
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            // The engine counts as up (a process of this test's own stands for it), so a switch may start a mind.
            _engine = OtherModelWhileOwnLoadsTests.EngineUp(viewModel);
            int catalog = ProductCatalog.ToolDescriptors.Count;
            int esencial = await RailAsync(view);
            Assert.That(esencial, Is.LessThan(catalog), "Esencial runs");
            int before = Surfaces(view).Count;

            SemaphoreSlim turn = TurnGate(viewModel);
            Assert.That(turn.Wait(0), Is.True, "a turn is running");
            Baxy.Kernel.Policy.ToolProfileStore.WritePreset(fake.DataRoot, ToolProfile.Completo);
            viewModel.ToolsChangedBySpeaking();
            await Task.Delay(600);
            int? during = await RailNowAsync(view);
            List<int?> duringTold = [.. Surfaces(view).Skip(before)];

            turn.Release();
            Assert.That(await ViewModelHarness.UntilAsync(() => Surfaces(view).LastOrDefault() == catalog, 30), Is.True,
                () => "the new mind's hello is not told: " + Said(view));
            Assert.Multiple(() =>
            {
                Assert.That(during, Is.EqualTo(esencial), "the mind that runs has its figure while the turn lasts: " + Said(view));
                Assert.That(duringTold, Has.None.Null, "no «—» while that mind runs");
                Assert.That(duringTold, Has.None.EqualTo(catalog), "195 does not run: " + Said(view));
            });
            OtherModelWhileOwnLoadsTests.CoreDown(viewModel);
        }
    }

    /// <summary>
    /// Ten changes of profile in a row, the fifth in the middle of a turn: after each, once the mind that was started for it is
    /// up, the rail says that mind's figure; and in the middle of the turn, the figure of the one that runs. No count of a
    /// profile that has not started is ever told.
    /// </summary>
    [Test]
    public async Task TenChangesOfProfileInARowNeverCountAMindThatIsNotTheActiveOne()
    {
        using var fake = new FakeMind();
        Baxy.Kernel.Policy.ToolProfileStore.WritePreset(fake.DataRoot, "esencial");
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            _engine = OtherModelWhileOwnLoadsTests.EngineUp(viewModel);
            string[] profiles = ["diario", "avanzado", "completo", "esencial", "completo", "diario", "esencial", "avanzado", "completo", "esencial"];
            string running = "esencial";
            int configured = fake.Requests("catalog.configure").Count;
            int runningCount = await RailAsync(view);
            var started = new HashSet<int> { runningCount };
            int index = 0;
            foreach (string next in profiles)
            {
                index++;
                SemaphoreSlim? turn = null;
                if (index == 5)
                {
                    turn = TurnGate(viewModel);
                    Assert.That(turn.Wait(0), Is.True);
                }

                Baxy.Kernel.Policy.ToolProfileStore.WritePreset(fake.DataRoot, next);
                viewModel.ToolsChangedBySpeaking();
                if (turn is not null)
                {
                    await Task.Delay(500);
                    Assert.That(await RailNowAsync(view), Is.EqualTo(runningCount),
                        $"change {index} ({running} → {next}), in the middle of a turn, the mind that runs keeps its figure: " + Said(view));
                    turn.Release();
                }

                configured++;
                Assert.That(await ViewModelHarness.UntilAsync(() => fake.Requests("catalog.configure").Count >= configured
                        && viewModel.IsMindReady, 30), Is.True, $"change {index}: no mind for {next}");
                int expected = viewModel.ToolProfileState.Kept;
                Assert.That(await ViewModelHarness.UntilAsync(() => Surfaces(view).LastOrDefault() == expected, 15), Is.True,
                    $"change {index}: the new mind's figure for {next} ({expected}) is not told: " + Said(view));
                runningCount = expected;
                running = next;
                started.Add(expected);
                Assert.That(Surfaces(view).Where(static t => t is not null).Select(static t => t!.Value).Distinct(), Is.SubsetOf(started),
                    $"change {index}: the rail told a figure of a profile that never ran: " + Said(view));
            }

            OtherModelWhileOwnLoadsTests.CoreDown(viewModel);
        }
    }

    /// <summary>
    /// Defect 1 (r404): a model by API turned on while BAXY's own mind loads. That start said hello (its card stood in Esencial,
    /// 50) and is cut at once; it is no longer the active mind, so the rail says «—» when it is cut, not when the switch gets
    /// to stop it (after the turn that still runs and the unwinding of the cut start: 2 to 8-10 s in r404).
    /// </summary>
    [Test]
    public async Task AStartCutByAModelByApiTakesItsCountOffTheRailAtTheCut()
    {
        using FakeMind fake = OtherModelWhileOwnLoadsTests.WithTranslator(new FakeMind());
        Baxy.Kernel.Policy.ToolProfileStore.WritePreset(fake.DataRoot, ToolProfile.Completo);
        JsonObject loading = RailCountsTheProfileTests.FourGigabyteCard();
        loading["hold"] = OtherModelWhileOwnLoadsTests.Loading()["hold"]!.DeepClone();
        fake.Script(loading);
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            _engine = OtherModelWhileOwnLoadsTests.EngineUp(viewModel);
            ExternalModel model = viewModel.ExternalModelState;
            Task start = ViewModelHarness.StartMindAsync(viewModel);
            Assert.That(await fake.WaitSeenAsync("catalog.configure"), Is.True, "the own model's start said hello and loads");
            Assert.That(await ViewModelHarness.UntilAsync(() => Surfaces(view).LastOrDefault() is not null), Is.True,
                () => "its hello's count is not told: " + Said(view));
            int? own = Surfaces(view).Last();

            // A turn is running: the switch waits for it (the clock stands still), the cut does not.
            SemaphoreSlim turn = TurnGate(viewModel);
            Assert.That(turn.Wait(0), Is.True);
            fake.Script(new JsonObject());
            Assert.That(model.Apply(OtherModelWhileOwnLoadsTests.Other()), Is.Null);
            Assert.That(model.Apply(new JsonObject { ["enabled"] = true }), Is.Null);
            viewModel.ExternalModelChanged();

            Assert.That(await ViewModelHarness.UntilAsync(() => start.IsCompleted), Is.True, "the own model's start was cut");
            await Task.Delay(400);
            int? atTheCut = await RailNowAsync(view);
            turn.Release();
            Assert.That(await ViewModelHarness.UntilAsync(() => !model.Switching && viewModel.IsMindReady, 30), Is.True,
                () => "no mind by API: " + model.Json()["problem"]);
            OtherModelWhileOwnLoadsTests.CoreDown(viewModel);
            Assert.Multiple(() =>
            {
                Assert.That(own, Is.LessThan(ProductCatalog.ToolDescriptors.Count), "the cut start's hello stood in Esencial");
                Assert.That(atTheCut, Is.Null, "the cut start is not the active mind: «—» from the cut, with the turn still running: " + Said(view));
            });
        }
    }

    /// <summary>
    /// A start that said hello and is then abandoned (the engine never greeted: the start-up gives up on it) runs nothing: the
    /// rail says «—», not that start's 50, until the next start says its own (not through a change of the model: the start
    /// itself takes its figure back, with its identity).
    /// </summary>
    [Test]
    public async Task AStartAbandonedAfterItsHelloLeavesNoCountOnTheRail()
    {
        using var fake = new FakeMind();
        Baxy.Kernel.Policy.ToolProfileStore.WritePreset(fake.DataRoot, ToolProfile.Completo);
        JsonObject loading = RailCountsTheProfileTests.FourGigabyteCard();
        loading["hold"] = OtherModelWhileOwnLoadsTests.Loading()["hold"]!.DeepClone();
        fake.Script(loading);
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            using var abandoned = new CancellationTokenSource();
            Task start = (Task)typeof(MainWindowViewModel).GetMethod("InitializeMindAsync", Private)!.Invoke(viewModel,
                [Task.FromResult(FakeMind.EmptyCatalog), abandoned.Token, CancellationToken.None])!;
            Assert.That(await fake.WaitSeenAsync("catalog.configure"), Is.True, "the start said hello and loads");
            Assert.That(await ViewModelHarness.UntilAsync(() => Surfaces(view).LastOrDefault() is not null), Is.True,
                () => "its hello's count is not told: " + Said(view));

            abandoned.Cancel();
            await start;
            Assert.That(await ViewModelHarness.UntilAsync(() => Surfaces(view).LastOrDefault() is null), Is.True,
                () => "the abandoned start's figure stays on the rail: " + Said(view));
            Assert.That(await RailNowAsync(view), Is.Null);
        }
    }

    /// <summary>
    /// A start with a slow hello that is cut by turning on a model by API while a turn runs: whatever order the cut and the
    /// hello reach the App in, the rail has no figure from it (a guard: the late figure itself, by identity, is
    /// AFigureOfAMindThatIsNotTheActiveOneIsNotPainted).
    /// </summary>
    [Test]
    public async Task AStartWithASlowHelloThatIsCutLeavesNoCountOnTheRail()
    {
        using FakeMind fake = OtherModelWhileOwnLoadsTests.WithTranslator(new FakeMind());
        Baxy.Kernel.Policy.ToolProfileStore.WritePreset(fake.DataRoot, ToolProfile.Completo);
        JsonObject slow = RailCountsTheProfileTests.FourGigabyteCard();
        slow["delay"] = new JsonObject { ["hello"] = 1.5 };
        fake.Script(slow);
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            _engine = OtherModelWhileOwnLoadsTests.EngineUp(viewModel);
            ExternalModel model = viewModel.ExternalModelState;
            Task start = ViewModelHarness.StartMindAsync(viewModel);
            await Task.Delay(300);
            SemaphoreSlim turn = TurnGate(viewModel);
            Assert.That(turn.Wait(0), Is.True);
            Assert.That(model.Apply(OtherModelWhileOwnLoadsTests.Other()), Is.Null);
            Assert.That(model.Apply(new JsonObject { ["enabled"] = true }), Is.Null);
            int before = Surfaces(view).Count;
            viewModel.ExternalModelChanged();

            await Task.Delay(3000);
            List<int?> after = [.. Surfaces(view).Skip(before)];
            turn.Release();
            Assert.That(await ViewModelHarness.UntilAsync(() => start.IsCompleted), Is.True);
            Assert.That(await ViewModelHarness.UntilAsync(() => !model.Switching, 30), Is.True);
            OtherModelWhileOwnLoadsTests.CoreDown(viewModel);
            Assert.That(after, Has.None.Not.Null, "a cut start paints nothing: " + Said(view));
        }
    }

    /// <summary>
    /// A cold start on a 4 GB card whose hello is slow: «—» from the first sample until the hello has said what the card holds,
    /// then that start's figure (Esencial's, while it still loads) and never Completo's 195, which the person chose and the card
    /// does not hold.
    /// </summary>
    [Test]
    public async Task AColdStartSaysNoNumberUntilItsHelloAndThenOnlyTheOneItTook()
    {
        using var fake = new FakeMind();
        Baxy.Kernel.Policy.ToolProfileStore.WritePreset(fake.DataRoot, ToolProfile.Completo);
        JsonObject script = RailCountsTheProfileTests.FourGigabyteCard();
        script["delay"] = new JsonObject { ["hello"] = 1.0 };
        script["hold"] = new JsonObject { ["catalog.configure"] = "go" };
        fake.Script(script);
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            int catalog = ProductCatalog.ToolDescriptors.Count;
            Task start = ViewModelHarness.StartMindAsync(viewModel);
            var samples = new List<int?>();
            while (!fake.Seen.Contains("catalog.configure") && samples.Count < 200)
            {
                samples.Add(await RailNowAsync(view));
                await Task.Delay(50);
            }

            Assert.That(fake.Seen, Does.Contain("catalog.configure"), "the start's hello came and it asks for the catalog");
            Assert.That(await ViewModelHarness.UntilAsync(() => Surfaces(view).LastOrDefault() is not null), Is.True,
                () => "the hello's figure is not told: " + Said(view));
            int? atTheHello = await RailNowAsync(view);
            fake.Open("go");
            await start;
            int? ready = await RailNowAsync(view);
            Assert.Multiple(() =>
            {
                Assert.That(samples.Count, Is.GreaterThan(5), "the samples cover the wait for the hello");
                Assert.That(samples.Take(samples.Count - 4), Has.None.Not.Null, "no number before the hello: " + Said(view));
                Assert.That(samples.Concat(Surfaces(view)), Has.None.EqualTo(catalog), "the person's Completo does not fit the card: " + Said(view));
                Assert.That(atTheHello, Is.LessThan(catalog));
                Assert.That(ready, Is.EqualTo(atTheHello), "the mind that came up is the one that said hello");
            });
        }
    }

    /// <summary>
    /// The figure travels with the mind's identity: whatever a mind that is not the active one says (a start replaced by
    /// another, one stopped, one the rail never counted) paints nothing, early or late; the active one's is painted, and the
    /// memory's own switch moves none (the figure is what the mind was configured with, not what it withholds).
    /// </summary>
    [Test]
    public void AFigureOfAMindThatIsNotTheActiveOneIsNotPainted()
    {
        string root = Path.Combine(Path.GetTempPath(), "baxy-railu1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var profile = new ToolProfile(root);
            IReadOnlyList<string> catalog = [.. ProductCatalog.ToolDescriptors.Select(static d => d.Name)];
            Baxy.Kernel.Policy.ToolProfileStore.WritePreset(root, "esencial");
            (IReadOnlySet<string> withheld, int kept) = profile.Weigh(catalog);
            Assert.That(kept, Is.LessThan(catalog.Count));

            long first = profile.BeginMind();
            long second = profile.BeginMind();
            Assert.That(profile.RailCount, Is.Null, "a start that has said nothing has no figure");

            profile.FitCard(null, mind: first);
            profile.Started(withheld, first, kept);
            Assert.That(profile.RailCount, Is.Null, "the figure of the start that was replaced paints nothing, late as it is");

            profile.FitCard(null, mind: second);
            Assert.That(profile.RailCount, Is.EqualTo(kept), "the active one's hello is painted");

            // The person chooses Completo and turns the memory off while it runs: what runs is what it was configured with.
            Baxy.Kernel.Policy.ToolProfileStore.WritePreset(root, ToolProfile.Completo);
            profile.MemoryOff = true;
            Assert.That(profile.RailCount, Is.EqualTo(kept), "what the file says the next start takes is not what runs");
            profile.Started(withheld, second, kept);
            Assert.That(profile.RailCount, Is.EqualTo(kept));

            profile.Stopped();
            Assert.That(profile.RailCount, Is.Null, "no mind runs");
            profile.FitCard(null, mind: second);
            profile.Started(withheld, second, kept);
            Assert.That(profile.RailCount, Is.Null, "a mind that stopped says nothing afterwards");

            long third = profile.BeginMind();
            profile.FitCard(null, mind: third);
            (_, int completo) = profile.Weigh(catalog);
            Assert.That(profile.RailCount, Is.EqualTo(completo).And.EqualTo(catalog.Count), "the next mind says the profile it takes, with the memory off too (RAIL1)");

            profile.RetireCount();
            Assert.That(profile.RailCount, Is.Null, "a mind cut by a change of the model leaves no figure");
            profile.Started(withheld, third, kept);
            Assert.That(profile.RailCount, Is.Null, "nor one that arrives from it afterwards");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// FIL6 (FIL6L 4a): the profile is changed between the mind's hello and the moment its catalog is configured (the wait for
    /// the core's catalog in between). The mind takes the profile the file says as it is configured; the rail said the hello's
    /// figure (the old profile's) until «Listo», the whole reading of the prefix. It says what the mind took as soon as it is
    /// configured.
    /// </summary>
    [Test]
    public async Task TheRailSaysTheFigureTheMindIsConfiguredWithAsSoonAsItIsConfigured()
    {
        using var fake = new FakeMind();
        Baxy.Kernel.Policy.ToolProfileStore.WritePreset(fake.DataRoot, ToolProfile.Completo);
        fake.Script(new JsonObject { ["hold"] = new JsonObject { ["catalog.configure"] = "go" } });
        var catalog = new TaskCompletionSource<MindStartupCatalog>(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            int completo = ProductCatalog.ToolDescriptors.Count;
            Task start = (Task)typeof(MainWindowViewModel).GetMethod("InitializeMindAsync", Private)!.Invoke(viewModel,
                [catalog.Task, CancellationToken.None, CancellationToken.None])!;
            Assert.That(await ViewModelHarness.UntilAsync(() => Surfaces(view).LastOrDefault() == completo), Is.True,
                () => "the hello says Completo's figure: " + Said(view));

            // The person chooses Esencial after the hello and before the catalog arrives: the mind is configured with it.
            Baxy.Kernel.Policy.ToolProfileStore.WritePreset(fake.DataRoot, "esencial");
            int esencial = viewModel.ToolProfileState.Kept;
            Assert.That(esencial, Is.LessThan(completo));
            catalog.SetResult(FakeMind.EmptyCatalog);
            Assert.That(await fake.WaitSeenAsync("catalog.configure"), Is.True, "the mind is configured (and its reply held)");
            bool told = await ViewModelHarness.UntilAsync(() => Surfaces(view).LastOrDefault() == esencial, 5);
            string said = Said(view);
            fake.Open("go");
            await start;
            Assert.That(told, Is.True, "configured with Esencial's tools, the rail still says Completo's until «Listo»: " + said);
        }
    }

    /// <summary>
    /// FIL6 (FIL6L 4c): the memory's switch moves between the moment the mind is configured (it is told the switch then) and
    /// «Listo» (the whole reading of the prefix on a 4 GB card), in Esencial, where the set of tools withheld is the same either
    /// way. The mind that came up keeps the fact it was configured with: it is relaunched on the switch as it is now, as it is
    /// when the switch moves after «Listo»; before, it stayed with the old fact until another cause relaunched it.
    /// </summary>
    [Test]
    public async Task TheMemorysSwitchMovedWhileTheMindLoadsRelaunchesItInEsencial()
    {
        using var fake = new FakeMind();
        Baxy.Kernel.Policy.ToolProfileStore.WritePreset(fake.DataRoot, "esencial");
        fake.Script(new JsonObject { ["hold"] = new JsonObject { ["catalog.configure"] = "go" } });
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            _engine = OtherModelWhileOwnLoadsTests.EngineUp(viewModel);
            viewModel.ToolProfileState.MemoryOff = false;
            Task start = ViewModelHarness.StartMindAsync(viewModel);
            Assert.That(await fake.WaitSeenAsync("catalog.configure"), Is.True, "the mind is configured with the memory on");
            viewModel.ToolProfileState.MemoryOff = true;
            fake.Open("go");
            await start;
            bool relaunched = await ViewModelHarness.UntilAsync(() => fake.Requests("catalog.configure").Count >= 2
                && viewModel.IsMindReady, 30);
            OtherModelWhileOwnLoadsTests.CoreDown(viewModel);
            Assert.That(relaunched, Is.True, "the mind came up knowing the memory on; the switch is off now and nothing relaunched it");
        }
    }

    private static SemaphoreSlim TurnGate(MainWindowViewModel viewModel) =>
        (SemaphoreSlim)typeof(MainWindowViewModel).GetField("_turnGate", Private)!.GetValue(viewModel)!;

    private static async Task<int> RailAsync(ChannelHarness view)
    {
        (_, JsonObject body) = await view.SendAsync("GET", "/surfaces");
        return (int)body["tools"]!;
    }

    private static async Task<int?> RailNowAsync(ChannelHarness view)
    {
        (_, JsonObject body) = await view.SendAsync("GET", "/surfaces");
        return (int?)body["tools"];
    }

    // The counts the rail was told, each time it was told (the view's «—» is null).
    private static List<int?> Surfaces(ChannelHarness view) =>
        [.. view.Sink.Events.Where(static e => (string?)e["type"] == "surfaces").Select(static e => (int?)e["tools"])];

    private static string Said(ChannelHarness view) => string.Join(" → ",
        Surfaces(view).Select(static t => t?.ToString(CultureInfo.InvariantCulture) ?? "—"));
}
