using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// VIS3 (real session, 17-11-2026, group 3 of FALLOS_SESIONES): after the person changed the tool profile, the view showed
/// «Conversación nueva». Changing the profile relaunches the mind (MainWindowViewModel.ToolsChanged → SwitchMindAsync):
/// the conversation on screen stays the same one, in the view and in the history, and the new mind gets it back.
/// </summary>
[TestFixture]
public sealed class ProfileKeepsTheConversationTests
{
    [Test]
    public async Task ChangingTheProfileKeepsTheConversationOnScreenAndGivesItToTheNewMind()
    {
        using var fake = new FakeMind();
        fake.Script(Exporting());
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            Assert.That((await view.SendAsync("POST", "/turn", new JsonObject { ["text"] = "hola" })).Status, Is.EqualTo(200));
            Assert.That(await fake.WaitSeenAsync("session.export"), Is.True);
            Assert.That(await ViewModelHarness.UntilAsync(() => viewModel.KeptConversation?.Invoke() is { Count: > 0 }), Is.True);
            (_, JsonObject before) = await view.SendAsync("GET", "/sessions");
            string? shown = (string?)before["sessions"]?[0]?["id"];
            int transcriptsBefore = view.Sink.Events.Count(static e => (string?)e["type"] == "transcript");

            Assert.That((await view.SendAsync("PUT", "/settings/tools", new JsonObject { ["profile"] = "esencial" })).Status,
                Is.EqualTo(200));
            // The switch ends the mind that served; the engine (not started here) is what brings the next one up.
            Assert.That(await ViewModelHarness.UntilAsync(() => !viewModel.IsMindReady), Is.True);
            await ViewModelHarness.StartMindAsync(viewModel);
            Assert.That(viewModel.IsMindReady, Is.True);

            (_, JsonObject after) = await view.SendAsync("GET", "/sessions");
            Assert.Multiple(() =>
            {
                Assert.That(fake.Seen, Does.Not.Contain("session.new"), "the mind was not asked for a new conversation");
                Assert.That(fake.Seen.Count(static s => s == "session.load"), Is.EqualTo(1),
                    "the relaunched mind does not know the conversation the view shows");
                Assert.That((string?)after["sessions"]?[0]?["id"], Is.EqualTo(shown), "the conversation on screen is the same one");
                Assert.That(view.Sink.Events.Count(static e => (string?)e["type"] == "transcript"), Is.EqualTo(transcriptsBefore),
                    "the view was not handed another transcript");
            });
        }
    }

    private static JsonObject Exporting() => new()
    {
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
    };
}
