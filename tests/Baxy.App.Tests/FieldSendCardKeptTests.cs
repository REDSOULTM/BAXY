using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// FIXW13 (RVW13 1.1, blind review B1): the card of a message carries its whole text and subject for the person's Sí; a
/// message that never went leaves no copy of them in the conversation kept on disk, also when the conversation is kept
/// while the card still waits (a new conversation, another opened, BAXY closed) and nobody answered it.
/// </summary>
[TestFixture]
public sealed class FieldSendCardKeptTests
{
    private const string Words = "Llego tarde, no me esperen para cenar (texto-de-prueba-FIXW13).";

    [Test]
    public async Task AConversationKeptWhileASendCardWaitsKeepsNoTextOfIt()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
            string before = CurrentId(view);
            WaitingCalls.Ask(viewModel, "message.send",
                new JsonObject { ["channel"] = "whatsapp", ["recipient"] = "Lucía", ["text"] = Words });

            JsonObject shown = view.Sink.Items.Single(static i => (string?)i["who"] == "card");
            Assert.That((string?)shown["text"], Is.EqualTo(Words), "the card the person answers shows the whole text");

            await view.SendAsync("POST", "/sessions/new");

            JsonObject kept = store.Load(before)!.Items.Single(static i => (string?)i?["who"] == "card")!.AsObject();
            Assert.Multiple(() =>
            {
                Assert.That(kept.ContainsKey("text"), Is.False, "the words of a message that never went are on disk");
                Assert.That(kept.ContainsKey("subject"), Is.False);
                Assert.That((string?)kept["target"], Does.Contain("Lucía"), "who it was for stays");
            });
        }
    }

    private static string CurrentId(ChannelHarness view)
    {
        FieldHttpResponse response = view.Channel.HandleHttpAsync("GET", "/sessions", null).GetAwaiter().GetResult();
        return (string)JsonNode.Parse(response.Body)!["sessions"]!.AsArray()
            .First(static s => (bool?)s?["current"] == true)!["id"]!;
    }
}
