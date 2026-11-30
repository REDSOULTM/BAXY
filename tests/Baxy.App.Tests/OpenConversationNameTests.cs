using System.IO;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// VISTA1 (VIVO7 T48, fila 23): a conversation that opened with «no» was named «no», its first words, and stayed so through
/// the turns that followed, because the model named a conversation only once it closed (Historial «no · Abierta»). The first
/// words are a name for now: after each turn, while that is all the conversation is called, the model is asked for its name
/// as it stands (session.title, open: true); with a subject it names it, with none yet it leaves it empty and is asked
/// again after the next turn. A name the model gave stays until it closes (then it names it again, with all of it), and one
/// the person gave is never asked.
/// </summary>
[TestFixture]
public sealed class OpenConversationNameTests
{
    private static JsonObject Titled(string title) => new() { ["type"] = "session.titled", ["title"] = title };

    private static List<JsonObject> OpenAsks(FakeMind fake) =>
        [.. Asks(fake).Where(static r => (bool?)r["open"] == true)];

    // Read without keeping the fake from appending to it (a read that denies writes killed its reader thread).
    private static List<JsonObject> Asks(FakeMind fake)
    {
        string file = Path.Combine(fake.Folder, "requests.jsonl");
        if (!File.Exists(file))
        {
            return [];
        }

        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return
        [
            .. reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static line => (JsonObject)JsonNode.Parse(line)!)
                .Where(static r => (string?)r["type"] == "session.title"),
        ];
    }

    // The model's word that it answered (VISTA3): with a subject or with none yet. A reply that does not say it is taken as
    // answering when it gave a name.
    private static JsonObject Answered(string title, bool answered = true) =>
        new() { ["type"] = "session.titled", ["title"] = title, ["answered"] = answered };

    [Test]
    public async Task AConversationIsAskedItsNameAfterEachTurnUntilTheModelNamesItAndThenNoMore()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["replies"] = new JsonObject
            {
                ["session.title"] = new JsonArray(Answered(""), Answered("Pregunta suelta"), Answered("Habitantes de Islandia")),
            },
        });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);

            await TurnAsync(view, viewModel, "no", messages: 2);
            Assert.That(await ViewModelHarness.UntilAsync(() => OpenAsks(fake).Count == 1), Is.True,
                "the model was never asked a name while the conversation was open");
            Assert.That(await LabelAsync(view), Is.EqualTo("no"), "no name given: the first words stay for now");

            await TurnAsync(view, viewModel, "cuántos habitantes tiene Islandia", messages: 4);
            Assert.That(await ViewModelHarness.UntilAsync(() => OpenAsks(fake).Count == 2), Is.True);
            Assert.That(await LabelBecomesAsync(view, "Pregunta suelta"), Is.True, "the conversation went on being called «no»");
            Assert.That(OpenAsks(fake)[0]["conversation"], Is.InstanceOf<JsonArray>());

            // VISTA3 (RVL29 A3): once the model named it, it is not asked again: a later ask could take a good name for a worse
            await TurnAsync(view, viewModel, "y de Noruega", messages: 6);
            await TurnAsync(view, viewModel, "y de Suecia", messages: 8);
            await Task.Delay(600);
            Assert.That(OpenAsks(fake), Has.Count.EqualTo(2));
            Assert.That(await LabelAsync(view), Is.EqualTo("Pregunta suelta"));
        }
    }

    // VISTA3 (RVL29 A2): the count of asks is only of those the model answered. Five asks that gave way (or failed, or had
    // no model on this PC) leave the count at 0: the person is still asked after the fifth turn.
    [Test]
    public async Task AnAskThatGaveWayIsNotCountedAmongTheFewTheConversationIsAsked()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["replies"] = new JsonObject
            {
                ["session.title"] = new JsonArray(Answered("", answered: false), Answered("", answered: false),
                    Answered("", answered: false), Answered("", answered: false), Answered("", answered: false),
                    Answered("Habitantes de Islandia")),
            },
        });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            string[] turns = ["uno", "dos", "tres", "cuatro", "cinco", "cuántos habitantes tiene Islandia"];
            for (int i = 0; i < turns.Length; i++)
            {
                await TurnAsync(view, viewModel, turns[i], messages: 2 * (i + 1));
                int asked = i + 1;
                Assert.That(await ViewModelHarness.UntilAsync(() => OpenAsks(fake).Count == asked), Is.True,
                    $"the ask after turn {asked} was not made: asks that gave way were counted");
            }

            Assert.That(await LabelBecomesAsync(view, "Habitantes de Islandia"), Is.True);
        }
    }

    // And the asks the model did answer, with no subject yet, are the few: they stop at four.
    [Test]
    public async Task AsksTheModelAnsweredWithNoSubjectYetStopAtFour()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject { ["reply"] = new JsonObject { ["session.title"] = Answered("") } });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            for (int i = 1; i <= 6; i++)
            {
                await TurnAsync(view, viewModel, "no " + i, messages: 2 * i);
                await Task.Delay(100);
            }

            await Task.Delay(600);
            Assert.That(OpenAsks(fake), Has.Count.EqualTo(4));
            Assert.That(await LabelAsync(view), Is.EqualTo("no 1"));
        }
    }

    // INT17 and RVL29 P0b: by API the conversation would go to the company to be named; no ask is made, open or closed, and
    // the conversation keeps its first words.
    [Test]
    public async Task AConversationThePersonHadByApiIsNeverAskedItsNameWhileOpen()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject { ["reply"] = new JsonObject { ["session.title"] = Titled("Saludo inicial") } });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            ThinksElsewhere(viewModel.ExternalModelState, local: false);
            try
            {
                await TurnAsync(view, viewModel, "hola", messages: 2);
                await TurnAsync(view, viewModel, "y qué tal", messages: 4);
                await Task.Delay(800);

                Assert.That(fake.Seen, Does.Not.Contain("session.title"), "the open conversation went to the company to be named");
                Assert.That(await LabelAsync(view), Is.EqualTo("hola"));
            }
            finally
            {
                ThinksElsewhere(viewModel.ExternalModelState, local: null);
            }
        }
    }

    private static void ThinksElsewhere(ExternalModel model, bool? local)
    {
        const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(ExternalModel).GetProperty(nameof(ExternalModel.Active), Private)!.SetValue(model, local is not null);
        typeof(ExternalModel).GetField("_activeLocal", Private)!.SetValue(model, local == true);
    }

    [Test]
    public async Task TheNameTheModelGaveTheOpenConversationIsKept()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject { ["reply"] = new JsonObject { ["session.title"] = Titled("Saludo inicial") } });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
            await TurnAsync(view, viewModel, "hola", messages: 2);
            string id = (string)(await CurrentAsync(view))["id"]!;

            Assert.That(await ViewModelHarness.UntilAsync(() => store.Load(id)?.Label == "Saludo inicial"), Is.True);
            // provisional: the conversation is named again, with all of it, when it closes
            Assert.That(store.Load(id)!.LabelBy, Is.EqualTo(FieldSessionStore.LabelByFirst));
        }
    }

    [Test]
    public async Task AConversationThePersonNamedIsNeverAskedItsName()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject { ["reply"] = new JsonObject { ["session.title"] = Titled("") } });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            await TurnAsync(view, viewModel, "hola", messages: 2);
            Assert.That(await ViewModelHarness.UntilAsync(() => OpenAsks(fake).Count == 1), Is.True);
            string id = (string)(await CurrentAsync(view))["id"]!;
            Assert.That((await view.SendAsync("POST", "/sessions/rename", new JsonObject { ["id"] = id, ["title"] = "Mi saludo" })).Status,
                Is.EqualTo(200));

            await TurnAsync(view, viewModel, "y qué tal", messages: 4);
            await Task.Delay(600);

            Assert.That(OpenAsks(fake), Has.Count.EqualTo(1));
            Assert.That(await LabelAsync(view), Is.EqualTo("Mi saludo"));
        }
    }

    private static async Task TurnAsync(ChannelHarness view, MainWindowViewModel viewModel, string text, int messages)
    {
        Assert.That((await view.SendAsync("POST", "/turn", new JsonObject { ["text"] = text })).Status, Is.EqualTo(200));
        Assert.That(await ViewModelHarness.UntilAsync(() => !viewModel.IsBusy && viewModel.Messages.Count >= messages), Is.True);
    }

    private static async Task<JsonObject> CurrentAsync(ChannelHarness view) =>
        ((JsonArray)(await view.SendAsync("GET", "/sessions")).Body["sessions"]!).OfType<JsonObject>()
            .Single(static s => (bool?)s["current"] == true);

    private static async Task<bool> LabelBecomesAsync(ChannelHarness view, string label)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (await LabelAsync(view) == label)
            {
                return true;
            }

            await Task.Delay(20);
        }

        return false;
    }

    private static async Task<string> LabelAsync(ChannelHarness view) => (string?)(await CurrentAsync(view))["label"] ?? string.Empty;
}
