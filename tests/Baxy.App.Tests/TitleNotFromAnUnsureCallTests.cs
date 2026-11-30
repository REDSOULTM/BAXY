using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// VIS3 (real session, 17-11-2026, group 3 of FALLOS_SESIONES): a conversation is named by its first words until the model
/// names it, and with a model by API it is never named (MainWindowViewModel.TitleMindSessionAsync). Its first words were a
/// call to BAXY misheard, which the ear had said it was unsure of (voice.transcript «unsure»): the title was that. The
/// first words a conversation is named by are the first ones typed or heard surely; until then, the first ones heard.
/// </summary>
[TestFixture]
public sealed class TitleNotFromAnUnsureCallTests
{
    [Test]
    public async Task TheTitleIsTheFirstRequestHeardSurelyNotAnUnsureOneBeforeIt()
    {
        string title = await TitleAfterAsync(("Plaxi", true), ("abre la calculadora", false), ("y la nota", false));
        Assert.That(title, Is.EqualTo("abre la calculadora"));
    }

    [Test]
    public async Task ARequestHeardSurelyFirstStaysTheTitle()
    {
        string title = await TitleAfterAsync(("abre la calculadora", false), ("Plaxi", true), ("y la nota", false));
        Assert.That(title, Is.EqualTo("abre la calculadora"));
    }

    [Test]
    public async Task WithEveryRequestUnsureTheTitleIsTheFirstAsBefore()
    {
        string title = await TitleAfterAsync(("Plaxi", true), ("Daxo", true));
        Assert.That(title, Is.EqualTo("Plaxi"));
    }

    [Test]
    public async Task AnAnswerToASiAwaitedNeverNamesTheConversation()
    {
        // Blind review of VIS3: the Sí or No pressed, or words heard surely while the «sí» is awaited, answer it.
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            Assert.That(await viewModel.SetWakeVoiceAsync(true, CancellationToken.None), Is.True);
            await HearAsync(fake, viewModel, "borra el informe", unsure: true, turns: 1);

            WaitingCalls.Ask(viewModel);
            string card = (string)view.Sink.Items.Last(static i => (string?)i["who"] == "card")["id"]!;
            Assert.That((await view.SendAsync("POST", "/confirmation/answer",
                new JsonObject { ["approve"] = true, ["card"] = card })).Status, Is.EqualTo(200));
            Assert.That(await ViewModelHarness.UntilAsync(() => viewModel.Messages.Any(static m => m.Body == "Sí") && !viewModel.IsBusy),
                Is.True);
            Assert.That(await LabelAsync(view), Is.EqualTo("borra el informe"), "the Sí pressed named it");

            WaitingCalls.Ask(viewModel);
            int asked = fake.Seen.Count(static s => s == "turn.decide");
            await HearAsync(fake, viewModel, "que sí", unsure: false, turns: asked + 1);
            Assert.That(await LabelAsync(view), Is.EqualTo("borra el informe"), "words said while the «sí» waited named it");
        }
    }

    private static async Task HearAsync(FakeMind fake, MainWindowViewModel viewModel, string text, bool unsure, int turns)
    {
        fake.Script(new JsonObject
        {
            ["emit"] = new JsonObject
            {
                ["voice.release"] = new JsonArray(
                    new JsonObject { ["type"] = "voice.transcript", ["text"] = text, ["unsure"] = unsure }),
            },
        });
        int said = viewModel.Messages.Count(m => m.IsUser && m.Body == text);
        Assert.That(await viewModel.ReleaseDirectVoiceAsync(CancellationToken.None), Is.True);
        Assert.That(await fake.WaitSeenAsync("turn.decide", count: turns), Is.True);
        Assert.That(await ViewModelHarness.UntilAsync(() =>
            viewModel.Messages.Count(m => m.IsUser && m.Body == text) == said + 1 && !viewModel.IsBusy), Is.True);
    }

    private static async Task<string> LabelAsync(ChannelHarness view)
    {
        (_, JsonObject sessions) = await view.SendAsync("GET", "/sessions");
        return (string?)sessions["sessions"]?[0]?["label"] ?? string.Empty;
    }

    // Each request heard in turn (its words, whether the ear was unsure of them); the title of the conversation on screen.
    private static async Task<string> TitleAfterAsync(params (string Text, bool Unsure)[] heard)
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            Assert.That(await viewModel.SetWakeVoiceAsync(true, CancellationToken.None), Is.True);
            int turns = 0;
            foreach ((string text, bool unsure) in heard)
            {
                fake.Script(new JsonObject
                {
                    ["emit"] = new JsonObject
                    {
                        ["voice.release"] = new JsonArray(
                            new JsonObject { ["type"] = "voice.transcript", ["text"] = text, ["unsure"] = unsure }),
                    },
                });
                Assert.That(await viewModel.ReleaseDirectVoiceAsync(CancellationToken.None), Is.True);
                turns++;
                Assert.That(await fake.WaitSeenAsync("turn.decide", count: turns), Is.True);
                Assert.That(await ViewModelHarness.UntilAsync(() => viewModel.Messages.Count == 2 * turns && !viewModel.IsBusy),
                    Is.True);
            }

            (_, JsonObject sessions) = await view.SendAsync("GET", "/sessions");
            return (string?)sessions["sessions"]?[0]?["label"] ?? string.Empty;
        }
    }
}
