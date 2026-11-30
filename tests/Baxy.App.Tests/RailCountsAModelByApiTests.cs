using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using Baxy.Kernel.Operations;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// RAIL5 (RVS12 A1, A2): the rail's count when the next mind is one on a model by API. Its start runs the real translator
/// (baxy_mind.external_model, beside the fake mind as OtherModelWhileOwnLoadsTests puts it) for «Otra» at an address of this
/// PC where nobody answers, without asking it (NoCheckVariable): nothing leaves this PC. The person chose Completo (195) and
/// the 4 GB card's hello stands in Esencial for it (50); the mind by API takes the file's Completo at its own hello. What is
/// checked is the sequence the rail is told, not how long each number stays.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class RailCountsAModelByApiTests
{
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
    /// RAIL4 (RVL37 R3-A1), redone for RVS12 A2: a mind on BAXY's own model stopped to switch to a model by API kept its count
    /// on the rail until the other model's hello (StartAgain is the own model's only). Here the switch really starts the
    /// model by API: the rail goes from the own start's 50 to «—» when that mind stops, and to the API mind's 195 at its
    /// hello; never straight from 50 to 195.
    /// </summary>
    [Test]
    public async Task AMindStoppedForAModelByApiLeavesNoCountOnTheRail()
    {
        using FakeMind fake = OtherModelWhileOwnLoadsTests.WithTranslator(new FakeMind());
        Baxy.Kernel.Policy.ToolProfileStore.WritePreset(fake.DataRoot, ToolProfile.Completo);
        fake.Script(RailCountsTheProfileTests.FourGigabyteCard());
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            int catalog = ProductCatalog.ToolDescriptors.Count;
            (_, JsonObject running) = await view.SendAsync("GET", "/surfaces");
            _engine = OtherModelWhileOwnLoadsTests.EngineUp(viewModel);
            ExternalModel model = viewModel.ExternalModelState;
            fake.Script(new JsonObject());

            Assert.That(model.Apply(OtherModelWhileOwnLoadsTests.Other()), Is.Null);
            Assert.That(model.Apply(new JsonObject { ["enabled"] = true }), Is.Null);
            viewModel.ExternalModelChanged();

            Assert.That(await ViewModelHarness.UntilAsync(() => !model.Switching && viewModel.IsMindReady, 30), Is.True,
                () => "no mind by API: " + model.Json()["problem"]);
            Assert.That(await ViewModelHarness.UntilAsync(() => Told(view) is [.., var last] && last == catalog), Is.True,
                () => "the API mind's hello is not told: " + Said(view));
            List<int?> told = Told(view);
            TestContext.Out.WriteLine("RAIL5 A2: the rail was told " + Said(view));
            Assert.Multiple(() =>
            {
                Assert.That((int?)running["tools"], Is.LessThan(catalog), "the own model's start stood in Esencial");
                Assert.That(model.Active, Is.True, "the mind that came up is the one on the model by API");
                Assert.That(told.Count(t => t == catalog), Is.EqualTo(1));
                Assert.That(told.TakeWhile(t => t != catalog).DefaultIfEmpty(-1).Last(), Is.Null,
                    "between the stopped mind's 50 and the API mind's 195 the rail says «—»");
            });
            OtherModelWhileOwnLoadsTests.CoreDown(viewModel);
        }
    }

    /// <summary>
    /// RVS12 A1 (R3-A1, the start that is cut): a start on BAXY's own model that said hello (its card stood in Esencial, 50)
    /// and was cut, still loading, by turning on a model by API, was never the running mind (_mindClient), so the switch did
    /// not take its count back, and the API start does not call StartAgain: the rail said that start's 50 until the API
    /// mind's hello, a start that no longer exists. From the cut until that hello it says «—».
    /// </summary>
    [Test]
    public async Task AStartCutAfterItsHelloForAModelByApiLeavesNoCountOnTheRail()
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
            int catalog = ProductCatalog.ToolDescriptors.Count;
            _engine = OtherModelWhileOwnLoadsTests.EngineUp(viewModel);
            ExternalModel model = viewModel.ExternalModelState;
            Task start = ViewModelHarness.StartMindAsync(viewModel);
            Assert.That(await fake.WaitSeenAsync("catalog.configure"), Is.True, "the own model's start said hello and loads");
            Assert.That(await ViewModelHarness.UntilAsync(() => Told(view) is [.., not null]), Is.True,
                "its hello's count is told");
            int? own = Told(view)[^1];
            fake.Script(new JsonObject());

            Assert.That(model.Apply(OtherModelWhileOwnLoadsTests.Other()), Is.Null);
            Assert.That(model.Apply(new JsonObject { ["enabled"] = true }), Is.Null);
            viewModel.ExternalModelChanged();

            Assert.That(await ViewModelHarness.UntilAsync(() => !model.Switching && viewModel.IsMindReady, 30), Is.True,
                () => "no mind by API: " + model.Json()["problem"]);
            Assert.That(await ViewModelHarness.UntilAsync(() => Told(view) is [.., var last] && last == catalog), Is.True,
                () => "the API mind's hello is not told: " + Said(view));
            List<int?> told = Told(view);
            TestContext.Out.WriteLine("RAIL5 A1: the rail was told " + Said(view));
            Assert.Multiple(() =>
            {
                Assert.That(own, Is.LessThan(catalog), "the cut start's hello stood in Esencial");
                Assert.That(start.IsCompleted, Is.True, "the own model's start was cut");
                Assert.That(model.Active, Is.True, "the mind that came up is the one on the model by API");
                Assert.That(told.Count(t => t == catalog), Is.EqualTo(1));
                Assert.That(told.TakeWhile(t => t != catalog).DefaultIfEmpty(-1).Last(), Is.Null,
                    "between the cut start's 50 and the API mind's 195 the rail says «—»");
            });
            OtherModelWhileOwnLoadsTests.CoreDown(viewModel);
        }
    }

    // The counts the rail was told, in order, each change once.
    private static List<int?> Told(ChannelHarness view)
    {
        var told = new List<int?>();
        foreach (int? tools in view.Sink.Events.Where(static e => (string?)e["type"] == "surfaces").Select(static e => (int?)e["tools"]))
        {
            if (told.Count == 0 || told[^1] != tools)
            {
                told.Add(tools);
            }
        }

        return told;
    }

    private static string Said(ChannelHarness view) =>
        string.Join(" → ", Told(view).Select(static t => t?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "—"));
}
