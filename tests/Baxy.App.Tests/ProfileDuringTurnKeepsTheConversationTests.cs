using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// NTN2 (fila 23 de la aplicación lista; revisión RVT12 B1 de vis3): the tool profile changed while a turn runs (by voice,
/// or in Settings while BAXY answers). The switch waits for the turn; the turn's end asks the mind for its conversation
/// to keep it (IsBusy false → SaveCurrentAsync → session.export) and lets the gate go, and the switch ended that mind
/// before it answered: the export came back empty, what was kept before the turn (nothing, in a first turn) was written
/// again, and the relaunched mind began with no conversation while the view still showed it.
/// </summary>
[TestFixture]
public sealed class ProfileDuringTurnKeepsTheConversationTests
{
    [Test]
    public async Task ChangingTheProfileDuringATurnGivesTheNewMindTheConversationWithThatTurn()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["hold"] = new JsonObject { ["turn.decide"] = "go" },
            // The mind answers its export after a round trip, not at once: the switch must not end it before.
            ["delay"] = new JsonObject { ["session.export"] = 0.4 },
            ["reply"] = new JsonObject
            {
                ["session.export"] = new JsonObject
                {
                    ["type"] = "session.exported",
                    ["conversation"] = new JsonArray(
                        new JsonObject { ["role"] = "user", ["content"] = "hola" },
                        new JsonObject { ["role"] = "assistant", ["content"] = "hola" }),
                },
            },
        });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            Task<(int Status, JsonObject Body)> turn = view.SendAsync("POST", "/turn", new JsonObject { ["text"] = "hola" });
            Assert.That(await fake.WaitSeenAsync("turn.decide"), Is.True);
            Assert.That(viewModel.IsBusy, Is.True, "the turn is still running");

            Assert.That((await view.SendAsync("PUT", "/settings/tools", new JsonObject { ["profile"] = "esencial" })).Status,
                Is.EqualTo(200));
            fake.Open("go");
            Assert.That((await turn).Status, Is.EqualTo(200));
            // The switch ends the mind that served once the turn is over; the engine (not started here) brings the next.
            Assert.That(await ViewModelHarness.UntilAsync(() => !viewModel.IsMindReady && !viewModel.IsBusy), Is.True);
            await ViewModelHarness.StartMindAsync(viewModel);
            Assert.That(viewModel.IsMindReady, Is.True);

            IReadOnlyList<JsonObject> loads = fake.Requests("session.load");
            Assert.Multiple(() =>
            {
                Assert.That(fake.Seen, Does.Not.Contain("session.new"), "the mind was not asked for a new conversation");
                Assert.That(loads, Has.Count.EqualTo(1), "the relaunched mind got the conversation the view shows");
                Assert.That(loads.Count == 1 ? loads[0].ToJsonString() : "", Does.Contain("\"content\":\"hola\""),
                    "with the turn that was running when the profile changed");
            });
        }
    }

    // I163 (RVT16 N1): a mind that does not answer its export held the relaunch up to its request timeout (30 s) on top of
    // the turn's own export: the profile came into effect a minute later. The keep has a short limit of its own; what was
    // kept before stays.
    [Test]
    public async Task AMindThatDoesNotAnswerItsExportDoesNotHoldTheProfileUp()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["hold"] = new JsonObject { ["turn.decide"] = "go" },
            ["delay"] = new JsonObject { ["session.export"] = 25.0 },
        });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            Task<(int Status, JsonObject Body)> turn = view.SendAsync("POST", "/turn", new JsonObject { ["text"] = "hola" });
            Assert.That(await fake.WaitSeenAsync("turn.decide"), Is.True);
            Assert.That((await view.SendAsync("PUT", "/settings/tools", new JsonObject { ["profile"] = "esencial" })).Status,
                Is.EqualTo(200));
            fake.Open("go");
            Assert.That((await turn).Status, Is.EqualTo(200));

            Assert.That(await ViewModelHarness.UntilAsync(() => !viewModel.IsMindReady && !viewModel.IsBusy, seconds: 15),
                Is.True, "the mind that served ends within the keep's limit, not after its export's timeout");
        }
    }

    // I163 (RVT16 N2): the keep failing otherwise (the mind lost right then) read as «BAXY is closing»: the profile was
    // not applied and nothing tried again. It is applied, with what was kept before.
    [Test]
    public async Task AKeepThatFailsStillAppliesTheProfile()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            viewModel.KeepConversation = static _ => throw new ObjectDisposedException("mind");
            Assert.That((await view.SendAsync("PUT", "/settings/tools", new JsonObject { ["profile"] = "esencial" })).Status,
                Is.EqualTo(200));

            Assert.That(await ViewModelHarness.UntilAsync(() => !viewModel.IsMindReady), Is.True,
                "the mind that served still ends for the new profile");
        }
    }
}
