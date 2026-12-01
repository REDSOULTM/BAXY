using System.Collections.Concurrent;
using System.IO;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>Opening a kept conversation and starting a new one (MainWindowViewModel) against the fake mind.</summary>
[TestFixture]
public sealed class SessionTests
{
    [Test]
    public async Task ATurnSentWhileASessionOpensRunsInThatSessionWhole()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject { ["hold"] = new JsonObject { ["session.load"] = "go" } });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        {
            ViewModelHarness.AcceptTurns(viewModel);
            var kept = new ConversationMessage("BAXY", "lo de ayer", false, DateTimeOffset.Now);
            Task<MainWindowViewModel.SessionOpening> opening = viewModel.OpenKeptSessionAsync(
                new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "ayer" }), [kept], static () => true,
                null, CancellationToken.None);
            Assert.That(await fake.WaitSeenAsync("session.load"), Is.True);

            Task turn = viewModel.SubmitAsync(new MissionInput("hola", MissionInputSource.Text),
                System.Diagnostics.Stopwatch.GetTimestamp(), CancellationToken.None);
            await Task.Delay(300);
            fake.Open("go");
            Assert.That(await opening, Is.EqualTo(MainWindowViewModel.SessionOpening.Opened));
            await turn;

            Assert.That(viewModel.Messages.Select(static m => (m.IsUser, m.Body)), Is.EqualTo(new[]
            {
                (false, "lo de ayer"),
                (true, "hola"),
                (false, "hola"),
            }), "the turn ran across the opening and lost the person's words");
        }
    }

    [Test]
    public async Task ANewConversationTheMindCouldNotStartLeavesTheCurrentOne()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject { ["fail"] = new JsonArray("session.new") });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        {
            viewModel.Messages.Add(new ConversationMessage("Tú", "hola", true, DateTimeOffset.Now));

            bool started = await viewModel.StartNewUiSessionAsync(CancellationToken.None);

            Assert.That(await fake.WaitSeenAsync("session.new"), Is.True);
            Assert.That(started, Is.False, "the view started over while the model kept the old conversation");
            Assert.That(viewModel.Messages.Select(static m => m.Body), Is.EqualTo(new[] { "hola" }));
        }
    }

    [Test]
    public async Task ANewConversationStartsOnceTheMindStartedIt()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        {
            viewModel.Messages.Add(new ConversationMessage("Tú", "hola", true, DateTimeOffset.Now));

            Assert.That(await viewModel.StartNewUiSessionAsync(CancellationToken.None), Is.True);

            Assert.That(fake.Seen, Does.Contain("session.new"));
            Assert.That(viewModel.Messages, Is.Empty);
        }
    }

    // BAXY Renew al máximo 11.4: the view's «borrar todo» deletes every kept conversation, only by its own request.
    [Test]
    public async Task DeletingAllConversationsLeavesNoneKept()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
            Assert.That(store.Save(Kept("old1")) && store.Save(Kept("old2")), Is.True);
            string log = WriteLog();

            Assert.That((await view.SendAsync("DELETE", "/sessions")).Status, Is.EqualTo(400));
            Assert.That(store.List(), Has.Count.EqualTo(2));

            (int status, JsonObject body) = await view.SendAsync("DELETE", "/sessions", new JsonObject { ["scope"] = "all" });

            Assert.That(status, Is.EqualTo(200));
            Assert.That((int?)body["deleted"], Is.EqualTo(2));
            Assert.That(store.List(), Is.Empty);
            Assert.That(File.Exists(log), Is.False, "the conversation log stayed in clear text");
            Assert.That(fake.Seen, Does.Contain("session.new"));
        }
    }

    // LIN159F (RVLIN159 I4, B3): a turn's background save takes its picture of the conversation only when the store's gate
    // lets it (FLAKY1). «Borrar todas las conversaciones» asked while that save waits for the mind's export must leave none
    // kept: the deleted conversation never comes back (identity, «se puede borrar entero»).
    [Test]
    public async Task AConversationDeletedWhileItsTurnIsBeingKeptDoesNotComeBack()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["hold"] = new JsonObject { ["session.export"] = "go" },
            ["reply"] = new JsonObject { ["session.export"] = Exported("lo que se borra") },
        });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
            Assert.That((await view.SendAsync("POST", "/turn", new JsonObject { ["text"] = "hola" })).Status, Is.EqualTo(200));
            Assert.That(await ViewModelHarness.UntilAsync(() => !viewModel.IsBusy && viewModel.Messages.Count >= 2), Is.True);
            Assert.That(await fake.WaitSeenAsync("session.export"), Is.True, "the turn's save never asked the mind");

            Task<(int Status, JsonObject Body)> deleting =
                view.SendAsync("DELETE", "/sessions", new JsonObject { ["scope"] = "all" });
            // The deletion holds the turn (StartNewUiSessionAsync) and then waits for the mind behind the held export: the
            // export is let go only once it does, never on a guess of time (RVLIN159F m-2).
            const System.Reflection.BindingFlags Private =
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var turnGate = (SemaphoreSlim)typeof(MainWindowViewModel).GetField("_turnGate", Private)!.GetValue(viewModel)!;
            Assert.That(await ViewModelHarness.UntilAsync(() => turnGate.CurrentCount == 0), Is.True,
                "the deletion never started");
            Assert.That(deleting.IsCompleted, Is.False, "the deletion did not wait for the mind");
            fake.Open("go");
            (int status, _) = await deleting;

            Assert.That(status, Is.EqualTo(200));
            Assert.That(await fake.WaitSeenAsync("trace.forget"), Is.True);
            for (int look = 0; look < LateSaveLooks; look++)
            {
                Assert.That(store.List(), Is.Empty, "the deleted conversation was kept again after «borrar todo»");
                await Task.Delay(50);
            }
        }
    }

    // LIN159F (RVLIN159 I4, B3): the same with «nueva conversación»: what is kept never puts the mind of one conversation
    // under the id or the words of the other.
    [Test]
    public async Task ANewConversationAskedWhileTheLastTurnIsBeingKeptMixesNeither()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["hold"] = new JsonObject { ["session.export"] = "go" },
            ["replies"] = new JsonObject { ["session.export"] = new JsonArray(Exported("de la primera"), Exported("de la primera"), Exported("de la segunda")) },
        });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
            Assert.That((await view.SendAsync("POST", "/turn", new JsonObject { ["text"] = "hola" })).Status, Is.EqualTo(200));
            Assert.That(await ViewModelHarness.UntilAsync(() => !viewModel.IsBusy && viewModel.Messages.Count >= 2), Is.True);
            Assert.That(await fake.WaitSeenAsync("session.export"), Is.True, "the turn's save never asked the mind");
            JsonArray sessions = (JsonArray)(await view.SendAsync("GET", "/sessions")).Body["sessions"]!;
            string first = (string)sessions.OfType<JsonObject>().Single(static s => (bool?)s["current"] == true)["id"]!;

            Task<(int Status, JsonObject Body)> starting = view.SendAsync("POST", "/sessions/new");
            // Its own save waits behind the held export (MindSidecarClient's request lock), which the fake cannot see: a
            // fixed wait, and the request must still be waiting when the export is let go.
            await Task.Delay(300);
            Assert.That(starting.IsCompleted, Is.False, "the new conversation did not wait for the mind");
            fake.Open("go");
            Assert.That((await starting).Status, Is.EqualTo(200));
            Assert.That(await fake.WaitSeenAsync("session.new"), Is.True);

            for (int look = 0; look < LateSaveLooks; look++)
            {
                Assert.That(store.List().Select(static s => s.Id), Is.EqualTo(new[] { first }),
                    "the new conversation, with nothing said in it, was kept with the last one's mind");
                FieldSessionStore.Session kept = store.Load(first)!;
                Assert.That(kept.Mind?.ToJsonString(), Does.Contain("de la primera"));
                Assert.That(kept.Items.OfType<JsonObject>().Select(static i => (string?)i["text"]), Does.Contain("hola"),
                    "the first conversation was kept with the new one's words");
                await Task.Delay(50);
            }

            // and a turn in the new one keeps its own mind under its own id
            Assert.That((await view.SendAsync("POST", "/turn", new JsonObject { ["text"] = "otra" })).Status, Is.EqualTo(200));
            Assert.That(await ViewModelHarness.UntilAsync(() => !viewModel.IsBusy && viewModel.Messages.Count >= 2), Is.True);
            string second = (string)((JsonArray)(await view.SendAsync("GET", "/sessions")).Body["sessions"]!)
                .OfType<JsonObject>().Single(static s => (bool?)s["current"] == true)["id"]!;
            Assert.That(await ViewModelHarness.UntilAsync(() => store.Load(second)?.Mind?.ToJsonString().Contains(
                "de la segunda", StringComparison.Ordinal) == true), Is.True);
            Assert.That(store.Load(first)!.Mind!.ToJsonString(), Does.Not.Contain("de la segunda"));
        }
    }

    // SAVE159 (m-1 of the review of LIN159F): the export leaves MindSidecarClient's request lock before its return reaches
    // the view's thread, so the mind may start over (session.new) and the view run that first: «borrar todas» deletes every
    // conversation and starts a new one, and only then does the late save go on. It never keeps the mind of the conversation
    // that went under the new one's id: after «borrar todas» none is kept (identity, «se puede borrar entero»).
    [Test]
    public Task AConversationDeletedBeforeItsSaveReturnedDoesNotComeBackUnderTheNewId() =>
        TheLastSaveReturnsAfterTheMindStartedOverAsync(deleteAll: true);

    // The same with «nueva conversación»: the first one stays kept with its own words and mind, and the new one, with nothing
    // said in it, is not kept with the mind of the first.
    [Test]
    public Task ANewConversationOpenedBeforeTheLastSaveReturnedIsNotKeptWithTheLastOnesMind() =>
        TheLastSaveReturnsAfterTheMindStartedOverAsync(deleteAll: false);

    private static async Task TheLastSaveReturnsAfterTheMindStartedOverAsync(bool deleteAll)
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["hold"] = new JsonObject { ["session.export"] = "go" },
            ["replies"] = new JsonObject
            {
                ["session.export"] = new JsonArray(Exported("de la primera"), Exported("de la primera"), Exported("de la segunda")),
            },
        });
        using var thread = new ViewThread();
        await thread.RunAsync(async () =>
        {
            MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
            await using (viewModel)
            await using (var view = new ChannelHarness(viewModel))
            {
                ViewModelHarness.AcceptTurns(viewModel);
                var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
                string first = await TalkAsync(view, viewModel, "hola");
                Assert.That(await fake.WaitSeenAsync("session.export"), Is.True, "the turn's save never asked the mind");

                // From here the return of the turn's export reaches the view only after that of session.new ran there.
                thread.HoldTheNextExportBehindTheNewSession();
                Task<(int Status, JsonObject Body)> asking = deleteAll
                    ? view.SendAsync("DELETE", "/sessions", new JsonObject { ["scope"] = "all" })
                    : view.SendAsync("POST", "/sessions/new");
                fake.Open("go");
                Assert.That(await Task.WhenAny(asking, Task.Delay(TimeSpan.FromSeconds(30))), Is.SameAs(asking),
                    "the request never ended (the held return was not the turn's export)");
                Assert.That((await asking).Status, Is.EqualTo(200));
                Assert.That(await Task.WhenAny(thread.HeldRan, Task.Delay(TimeSpan.FromSeconds(10))), Is.SameAs(thread.HeldRan),
                    "the export's return never came after session.new: the order this test is about did not happen");
                for (int turn = 0; turn < 3; turn++)
                {
                    await Task.Yield(); // whatever the late save posted to the view runs before the store is read
                }

                if (deleteAll)
                {
                    Assert.That(store.List().Select(s => (s.Id, s.Items.Count, store.Load(s.Id)?.Mind?.ToJsonString())),
                        Is.Empty, "the deleted conversation's mind was kept again under the new conversation's id");
                    return;
                }

                Assert.That(store.List().Where(s => s.Id != first).Select(s => (s.Id, s.Items.Count,
                    store.Load(s.Id)?.Mind?.ToJsonString())), Is.Empty,
                    "the new conversation, with nothing said in it, was kept with the last one's mind");
                Assert.That(store.List().Select(static s => s.Id), Is.EqualTo(new[] { first }));
                FieldSessionStore.Session kept = store.Load(first)!;
                Assert.That(kept.Mind?.ToJsonString(), Does.Contain("de la primera"));
                Assert.That(kept.Items.OfType<JsonObject>().Select(static i => (string?)i["text"]), Does.Contain("hola"));

                // and a turn in the new one keeps its own mind under its own id, the first one untouched
                string second = await TalkAsync(view, viewModel, "otra");
                Assert.That(second, Is.Not.EqualTo(first));
                Assert.That(await ViewModelHarness.UntilAsync(() => store.Load(second)?.Mind?.ToJsonString().Contains(
                    "de la segunda", StringComparison.Ordinal) == true), Is.True);
                Assert.That(store.Load(first)!.Mind!.ToJsonString(), Does.Not.Contain("de la segunda"));
            }
        });
    }

    // SAVE159 (blind review, point 1): opening a kept conversation waits twice (the one on screen is kept first, then the
    // mind loads the other); «olvidar todo» takes the kept conversations meanwhile without waiting for the turn. The one
    // being opened went with them: it is not opened, shown or kept again (identity, «se puede borrar entero»).
    [Test]
    public Task AConversationForgottenWhileTheOneOnScreenIsKeptIsNotOpened() =>
        AConversationForgottenOnItsWayToTheViewAsync(whileTheMindLoadsIt: false);

    // The same while the mind loads it: the mind starts over, and the view with it, in a new conversation.
    [Test]
    public Task AConversationForgottenWhileTheMindLoadsItIsNotOpened() =>
        AConversationForgottenOnItsWayToTheViewAsync(whileTheMindLoadsIt: true);

    private static async Task AConversationForgottenOnItsWayToTheViewAsync(bool whileTheMindLoadsIt)
    {
        string waits = whileTheMindLoadsIt ? "session.load" : "session.export";
        using var fake = new FakeMind();
        using var thread = new ViewThread();
        await thread.RunAsync(async () =>
        {
            MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
            await using (viewModel)
            await using (var view = new ChannelHarness(viewModel))
            {
                ViewModelHarness.AcceptTurns(viewModel);
                var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
                Assert.That(store.Save(new FieldSessionStore.Session("forgotten", "Ayer", DateTimeOffset.UtcNow.AddDays(-1),
                    DateTimeOffset.UtcNow.AddDays(-1), new JsonArray(new JsonObject { ["who"] = "you", ["text"] = "ayer" }),
                    new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "de la olvidada" }))), Is.True);
                string shown = await TalkAsync(view, viewModel, "hola");
                Assert.That(await ViewModelHarness.UntilAsync(() => store.Load(shown) is not null), Is.True);

                fake.Script(new JsonObject { ["hold"] = new JsonObject { [waits] = "go" } });
                Task<(int Status, JsonObject Body)> opening =
                    view.SendAsync("POST", "/sessions/load", new JsonObject { ["id"] = "forgotten" });
                Assert.That(await fake.WaitSeenAsync(waits), Is.True, "the opening never asked the mind");
                Assert.That(opening.IsCompleted, Is.False);
                ForgetEverything(viewModel);
                Assert.That(store.Load("forgotten"), Is.Null);
                fake.Open("go");
                (int status, _) = await opening;

                string now = (string)(await CurrentAsync(view))["id"]!;
                Assert.That(status, Is.EqualTo(404), "a conversation forgotten on its way was opened");
                Assert.That(now, Is.Not.EqualTo("forgotten"));
                Assert.That(viewModel.Messages.Select(static m => m.Body), Has.None.EqualTo("ayer"),
                    "the forgotten conversation's words are on screen");
                if (whileTheMindLoadsIt)
                {
                    Assert.That(now, Is.Not.EqualTo(shown), "the view stayed on a conversation the mind had left");
                    Assert.That(viewModel.Messages, Is.Empty, "the forgotten conversation's words stayed on screen");
                }
                else
                {
                    Assert.That(now, Is.EqualTo(shown), "the conversation on screen was left for nothing");
                }

                // and what is kept next is never the forgotten one, nor its words or its mind
                await TalkAsync(view, viewModel, "otra");
                Assert.That(await ViewModelHarness.UntilAsync(() => store.Load(now)?.Items.Count >= 2), Is.True);
                Assert.That(store.Load("forgotten"), Is.Null, "the forgotten conversation was kept again");
                foreach (FieldSessionStore.Session kept in store.List())
                {
                    FieldSessionStore.Session whole = store.Load(kept.Id)!;
                    Assert.That(whole.Mind?.ToJsonString() ?? string.Empty, Does.Not.Contain("de la olvidada"), kept.Id);
                    Assert.That(whole.Items.OfType<JsonObject>().Select(static i => (string?)i["text"]), Has.None.EqualTo("ayer"),
                        kept.Id);
                }
            }
        });
    }

    // FIXW11 (RVW11 I3): the same while the mind loads it, and the mind then cannot start over (session.new fails, or the
    // mind is lost right then): the view stays on the conversation on screen while the mind holds the forgotten one, as
    // loaded. What it exports is not kept (under the id on screen it came back to the disk), the heartbeat does not read
    // the forgotten words, and the model does not read them in the next turn: the mind gets the one on screen back first
    // (identity, «se puede borrar entero»).
    [Test]
    public async Task AConversationForgottenWhileTheMindLoadsItDoesNotComeBackWhenTheMindCannotStartOver()
    {
        using var fake = new FakeMind();
        using var thread = new ViewThread();
        await thread.RunAsync(async () =>
        {
            MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
            await using (viewModel)
            await using (var view = new ChannelHarness(viewModel))
            {
                ViewModelHarness.AcceptTurns(viewModel);
                var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
                Assert.That(store.Save(new FieldSessionStore.Session("forgotten", "Ayer", DateTimeOffset.UtcNow.AddDays(-1),
                    DateTimeOffset.UtcNow.AddDays(-1), new JsonArray(new JsonObject { ["who"] = "you", ["text"] = "ayer" }),
                    new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "de la olvidada" }))), Is.True);
                fake.Script(new JsonObject { ["reply"] = new JsonObject { ["session.export"] = Exported("de la de pantalla") } });
                string shown = await TalkAsync(view, viewModel, "hola");
                Assert.That(await ViewModelHarness.UntilAsync(() => store.Load(shown)?.Mind?.ToJsonString().Contains(
                    "de la de pantalla", StringComparison.Ordinal) == true), Is.True);

                fake.Script(new JsonObject
                {
                    ["hold"] = new JsonObject { ["session.load"] = "go" },
                    ["reply"] = new JsonObject { ["session.export"] = Exported("de la de pantalla") },
                });
                Task<(int Status, JsonObject Body)> opening =
                    view.SendAsync("POST", "/sessions/load", new JsonObject { ["id"] = "forgotten" });
                Assert.That(await fake.WaitSeenAsync("session.load"), Is.True, "the opening never asked the mind");
                // From the load on, the mind holds the forgotten conversation (what it exports says so), and cannot start
                // over.
                fake.Script(new JsonObject
                {
                    ["hold"] = new JsonObject { ["session.load"] = "go" },
                    ["fail"] = new JsonArray("session.new"),
                    ["reply"] = new JsonObject { ["session.export"] = Exported("de la olvidada") },
                });
                ForgetEverything(viewModel);
                Assert.That(store.Load("forgotten"), Is.Null);
                fake.Open("go");
                (int status, _) = await opening;

                Assert.That(status, Is.EqualTo(404), "a conversation forgotten on its way was opened");
                Assert.That((string)(await CurrentAsync(view))["id"]!, Is.EqualTo(shown));
                Assert.That(viewModel.Messages.Select(static m => m.Body), Has.None.EqualTo("ayer"),
                    "the heartbeat reads the forgotten conversation's words");

                // A save while the mind still cannot start over (a new conversation asked: the one on screen is kept
                // first) keeps the one on screen as it was, never the mind that holds the forgotten one.
                Assert.That((await view.SendAsync("POST", "/sessions/new")).Status, Is.EqualTo(409));
                Assert.That(fake.Seen.Count(static s => s == "session.new"), Is.GreaterThanOrEqualTo(2));
                AssertNothingForgottenKept(store);
                Assert.That(store.Load(shown)?.Mind?.ToJsonString(), Does.Contain("de la de pantalla"));

                // The mind answers again: the next turn runs once the mind holds the one on screen, and what is kept then
                // is the one on screen.
                fake.Script(new JsonObject { ["reply"] = new JsonObject { ["session.export"] = Exported("de la de pantalla") } });
                int answering = fake.AllRequests().Count;
                await TalkAsync(view, viewModel, "otra");
                List<JsonObject> all = [.. fake.AllRequests()];
                int forgottenLoad = all.FindLastIndex(static r => (string?)r["type"] == "session.load"
                    && r.ToJsonString().Contains("de la olvidada", StringComparison.Ordinal));
                int turn = all.FindLastIndex(static r => (string?)r["type"] == "turn.decide"
                    && r.ToJsonString().Contains("otra", StringComparison.Ordinal));
                Assert.That(forgottenLoad, Is.GreaterThanOrEqualTo(0));
                Assert.That(turn, Is.GreaterThan(answering));
                // the session.new that failed do not count: only what the mind took once it answered again
                JsonObject? before = all.Take(turn).Skip(answering).LastOrDefault(static r =>
                    (string?)r["type"] is "session.load" or "session.new");
                Assert.That(before, Is.Not.Null, "the model read the forgotten conversation in the next turn");
                Assert.That(before!.ToJsonString(), Does.Not.Contain("de la olvidada"));
                Assert.That(await ViewModelHarness.UntilAsync(() => store.Load(shown)?.Items.Count >= 4), Is.True);
                AssertNothingForgottenKept(store);
            }
        });
    }

    // FIXW12 (RVW12 I-1): a turn sent while a kept conversation opens waits for the turn the opening holds, and takes it
    // the moment the opening lets it go. In the App each operation of the view's thread runs with its own synchronization
    // context, so the opening's own end (the channel's, once the view model let the turn go) comes back by a post, behind
    // that turn; «olvidar todo» may land in between. The opened conversation is the one on screen from the moment the
    // turn is let go: the turn runs in it, «olvidar todo» keeps it as the one on screen, and nothing is cleared under the
    // turn as if the mind had failed to start over.
    [Test]
    public async Task ATurnThatWaitedForAnOpeningRunsInTheOpenedConversationWhateverIsForgottenThen()
    {
        using var fake = new FakeMind();
        using var thread = new ViewThread(eachPostItsOwnContext: true);
        await thread.RunAsync(async () =>
        {
            MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
            await using (viewModel)
            await using (var view = new ChannelHarness(viewModel))
            {
                ViewModelHarness.AcceptTurns(viewModel);
                var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
                Assert.That(store.Save(new FieldSessionStore.Session("opened", "Ayer", DateTimeOffset.UtcNow.AddDays(-1),
                    DateTimeOffset.UtcNow.AddDays(-1), new JsonArray(new JsonObject { ["who"] = "you", ["text"] = "ayer" }),
                    new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "de la abierta" }))), Is.True);
                fake.Script(new JsonObject { ["reply"] = new JsonObject { ["session.export"] = Exported("de la de pantalla") } });
                string shown = await TalkAsync(view, viewModel, "hola");

                fake.Script(new JsonObject
                {
                    ["hold"] = new JsonObject { ["session.load"] = "go", ["turn.decide"] = "decide" },
                    ["reply"] = new JsonObject { ["session.export"] = Exported("de la abierta") },
                });
                Task<(int Status, JsonObject Body)> opening =
                    view.SendAsync("POST", "/sessions/load", new JsonObject { ["id"] = "opened" });
                Assert.That(await fake.WaitSeenAsync("session.load"), Is.True, "the opening never asked the mind");
                Task<(int Status, JsonObject Body)> turn =
                    view.SendAsync("POST", "/turn", new JsonObject { ["text"] = "y hoy" });
                Assert.That(await ViewModelHarness.UntilAsync(() => viewModel.IsBusy), Is.True, "the turn never waited");
                thread.HoldTheNext("LoadSessionAsync", until: null, orFor: null);
                fake.Open("go");
                Assert.That(await fake.WaitSeenAsync("turn.decide", count: 2), Is.True, "the turn never ran");
                ForgetEverything(viewModel);
                thread.LetTheHeldGo();
                Assert.That(await Task.WhenAny(thread.HeldRan, Task.Delay(TimeSpan.FromSeconds(10))), Is.SameAs(thread.HeldRan),
                    "the opening's end did not come back behind the turn");
                (int status, _) = await opening;
                fake.Open("decide");
                Assert.That((await turn).Status, Is.EqualTo(200));

                Assert.That(status, Is.EqualTo(200), "an opening the turn ran in was said not opened");
                Assert.That((string)(await CurrentAsync(view))["id"]!, Is.EqualTo("opened"));
                Assert.That(viewModel.Messages.Select(static m => m.Body), Is.SupersetOf(new[] { "ayer", "y hoy" }),
                    "the turn's conversation was cleared under it");
                Assert.That(await ViewModelHarness.UntilAsync(() => store.Load("opened")?.Items.OfType<JsonObject>()
                    .Any(static i => (string?)i["text"] == "y hoy") == true), Is.True,
                    "the conversation the turn ran in was not kept with it");
                Assert.That(store.Load(shown), Is.Null, "«olvidar todo» kept the one that was no longer on screen");
            }
        });
    }

    // FIXW11 (blind review of fixw11, C1): a new conversation asked while another opens keeps the one on screen first; its
    // export waits behind the mind's session.load and comes back with the conversation being opened, which «olvidar todo»
    // then takes. That mind is never kept under the id on screen, nor read to name the one that closes.
    [Test]
    public async Task AnExportAskedWhileAForgottenConversationOpensDoesNotKeepIt()
    {
        using var fake = new FakeMind();
        using var thread = new ViewThread();
        await thread.RunAsync(async () =>
        {
            MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
            await using (viewModel)
            await using (var view = new ChannelHarness(viewModel))
            {
                ViewModelHarness.AcceptTurns(viewModel);
                var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
                Assert.That(store.Save(new FieldSessionStore.Session("forgotten", "Ayer", DateTimeOffset.UtcNow.AddDays(-1),
                    DateTimeOffset.UtcNow.AddDays(-1), new JsonArray(new JsonObject { ["who"] = "you", ["text"] = "ayer" }),
                    new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "de la olvidada" }))), Is.True);
                fake.Script(new JsonObject { ["reply"] = new JsonObject { ["session.export"] = Exported("de la de pantalla") } });
                string shown = await TalkAsync(view, viewModel, "hola");
                Assert.That(await ViewModelHarness.UntilAsync(() => store.Load(shown)?.Mind?.ToJsonString().Contains(
                    "de la de pantalla", StringComparison.Ordinal) == true), Is.True);

                fake.Script(new JsonObject
                {
                    ["hold"] = new JsonObject { ["session.load"] = "go" },
                    ["reply"] = new JsonObject { ["session.export"] = Exported("de la de pantalla") },
                });
                Task<(int Status, JsonObject Body)> opening =
                    view.SendAsync("POST", "/sessions/load", new JsonObject { ["id"] = "forgotten" });
                Assert.That(await fake.WaitSeenAsync("session.load"), Is.True, "the opening never asked the mind");
                // From the load on, the mind holds the conversation being opened: what it exports says so. The return of
                // the load reaches the view only after that of an export asked meanwhile (the order the pool may give).
                fake.Script(new JsonObject { ["reply"] = new JsonObject { ["session.export"] = Exported("de la olvidada") } });
                thread.HoldTheNext("OpenKeptSessionAsync", "ExportMindSessionAsync", TimeSpan.FromSeconds(3));
                Task<(int Status, JsonObject Body)> asking = view.SendAsync("POST", "/sessions/new");
                ForgetEverything(viewModel);
                Assert.That(store.Load("forgotten"), Is.Null);
                fake.Open("go");
                await opening;
                await asking;
                await Task.Delay(500);
                for (int turn = 0; turn < 3; turn++)
                {
                    await Task.Yield();
                }

                AssertNothingForgottenKept(store);
                Assert.That(fake.Requests("session.title").Select(static r => r.ToJsonString()),
                    Has.None.Contains("de la olvidada"), "the model read the forgotten conversation to name the one that closed");
            }
        });
    }

    private static void AssertNothingForgottenKept(FieldSessionStore store)
    {
        Assert.That(store.Load("forgotten"), Is.Null, "the forgotten conversation was kept again");
        foreach (FieldSessionStore.Session kept in store.List())
        {
            FieldSessionStore.Session whole = store.Load(kept.Id)!;
            Assert.That(whole.Mind?.ToJsonString() ?? string.Empty, Does.Not.Contain("de la olvidada"),
                "the forgotten conversation's mind came back to the disk under " + kept.Id);
            Assert.That(whole.Items.OfType<JsonObject>().Select(static i => (string?)i["text"]), Has.None.EqualTo("ayer"),
                kept.Id);
        }
    }

    // The chat's memory.forget of everything, as the loop tells it (NativeTurnLoop.Host.ForgotEverything): what the panel's
    // «olvidar todo» does with the kept conversations too (OnEverythingForgotten).
    private static void ForgetEverything(MainWindowViewModel viewModel)
    {
        const System.Reflection.BindingFlags Private =
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var loop = (NativeTurnLoop)typeof(MainWindowViewModel).GetField("_loop", Private)!.GetValue(viewModel)!;
        ((NativeTurnLoop.Host)typeof(NativeTurnLoop).GetField("_host", Private)!.GetValue(loop)!).ForgotEverything!();
    }

    // How long a late save is looked for after the request that should have stopped it: 3 s, longer than the whole save
    // (a mutant that writes 1.5 s late is caught).
    private const int LateSaveLooks = 60;

    private static JsonObject Exported(string words) => new()
    {
        ["type"] = "session.exported",
        ["conversation"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = words }),
    };

    // BAXY Renew al máximo 11.4: memory forgot everything (the chat's «olvida todo»): the kept conversations go with it.
    [Test]
    public async Task ForgettingEverythingDeletesTheKeptConversations()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
            Assert.That(store.Save(Kept("old1")), Is.True);
            string log = WriteLog();

            // The chat's memory.forget of everything, as the loop tells it (NativeTurnLoop.Host.ForgotEverything).
            const System.Reflection.BindingFlags Private =
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var loop = (NativeTurnLoop)typeof(MainWindowViewModel).GetField("_loop", Private)!.GetValue(viewModel)!;
            ((NativeTurnLoop.Host)typeof(NativeTurnLoop).GetField("_host", Private)!.GetValue(loop)!).ForgotEverything!();

            Assert.That(store.List(), Is.Empty);
            Assert.That(File.Exists(log), Is.False, "the conversation log stayed in clear text");
        }
    }

    // Owner, 2026-11-08: «al momento de yo darle a nueva conversación … que el LLM reciba la instrucción de darle un
    // nombre a la conversación … para después yo poder ubicarla». The new one opens first; the name comes after it.
    [Test]
    public async Task TheConversationThatClosesIsNamedByTheModelOnceTheNewOneOpened()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject { ["session.title"] = new JsonObject { ["type"] = "session.titled", ["title"] = "Saludo inicial" } },
        });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
            string closing = await TalkAsync(view, viewModel, "hola");
            int revision = SessionsRevision(view);

            Assert.That((await view.SendAsync("POST", "/sessions/new")).Status, Is.EqualTo(200));

            Assert.That(await ViewModelHarness.UntilAsync(() => store.Load(closing)?.Label == "Saludo inicial"), Is.True,
                "the model's name never reached the kept conversation");
            // the name is kept first and told to the view right after (FieldProductChannel): under load the disk could be
            // read between the two (APP1, full suite 10-11: 1 of 1185)
            bool told = await ViewModelHarness.UntilAsync(() => SessionsRevision(view) > revision);
            // the open name of the turn gives the same label: wait for the ask that closes (the second) before reading
            Assert.That(await fake.WaitSeenAsync("session.title", count: 2), Is.True);
            Assert.Multiple(() =>
            {
                // VISTA1: the model is also asked, while the conversation is open, the name it has so far (open: true); that
                // ask goes before session.new, so it is the one that closes (open is not true) that must come after it (A4).
                Assert.That(ClosingAskComesAfterNewSession(fake), Is.True,
                    "the person waited for the name before the new conversation opened");
                Assert.That(Requests(fake, "session.title").Single(static r => (bool?)r["open"] != true)["conversation"],
                    Is.InstanceOf<JsonArray>());
                Assert.That(told, Is.True, "the view was never told the name changed");
            });
        }
    }

    [Test]
    public async Task AConversationThePersonNamedKeepsTheirName()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["reply"] = new JsonObject { ["session.title"] = new JsonObject { ["type"] = "session.titled", ["title"] = "Saludo inicial" } },
        });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
            string closing = await TalkAsync(view, viewModel, "hola");
            Assert.That((await view.SendAsync("POST", "/sessions/rename", new JsonObject { ["id"] = closing, ["title"] = "Mi saludo" })).Status,
                Is.EqualTo(200));

            Assert.That((await view.SendAsync("POST", "/sessions/new")).Status, Is.EqualTo(200));
            await Task.Delay(800);

            Assert.That(fake.Seen, Does.Not.Contain("session.title"));
            Assert.That(store.Load(closing)?.Label, Is.EqualTo("Mi saludo"));
        }
    }

    // REV_APP HIS-1 (2026-11-09): the name the person gave the open conversation lived in memory until its next save, so
    // a BAXY that ended any other way than by its own close lost it after the panel had shown it done.
    [Test]
    public async Task TheNameThePersonGivesTheOpenConversationIsKeptAtOnce()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
            string open = await TalkAsync(view, viewModel, "hola");
            Assert.That(await ViewModelHarness.UntilAsync(() => store.Load(open) is not null), Is.True);

            Assert.That((await view.SendAsync("POST", "/sessions/rename", new JsonObject { ["id"] = open, ["title"] = "Mi saludo" })).Status,
                Is.EqualTo(200));

            Assert.That(store.Load(open)?.Label, Is.EqualTo("Mi saludo"), "the name was only in memory");
            Assert.That(store.Load(open)?.LabelBy, Is.EqualTo(FieldSessionStore.LabelByPerson));
        }
    }

    // REV_APP HIS-1: a name that could not be written is not said done, and the conversation keeps the one it had.
    [Test]
    public async Task ANameThatCouldNotBeKeptIsNotSaidDone()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
            string open = await TalkAsync(view, viewModel, "hola");
            Assert.That(await ViewModelHarness.UntilAsync(() => store.Load(open) is not null), Is.True);

            using (NoWriting(open))
            {
                Assert.That((await view.SendAsync("POST", "/sessions/rename", new JsonObject { ["id"] = open, ["title"] = "Mi saludo" })).Status,
                    Is.Not.EqualTo(200), "a name that was not written was said done");
            }

            JsonObject current = await CurrentAsync(view);
            Assert.That((string?)current["label"], Is.EqualTo("hola"));
            Assert.That(store.Load(open)?.Label, Is.EqualTo("hola"));
        }
    }

    // REV_APP ASY-b and HIS-1: the save after each turn threw its result away, so a conversation the disk did not take
    // looked kept until BAXY closed. The history says it while it is so, and no more once a save went through.
    [Test]
    public async Task AConversationTheDiskDidNotTakeSaysSoUntilItIsKept()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
            string open = (string)(await CurrentAsync(view))["id"]!;
            Assert.That((bool?)(await view.SendAsync("GET", "/sessions")).Body["unsaved"], Is.False);
            int revision = SessionsRevision(view);

            using (NoWriting(open))
            {
                await TalkAsync(view, viewModel, "hola");
                Assert.That(await UnsavedBecomesAsync(view, true), Is.True, "nothing said the conversation was not kept");
                Assert.That(store.Load(open), Is.Null);
                Assert.That(SessionsRevision(view), Is.GreaterThan(revision), "the view was never told to read the history again");
            }

            Assert.That((await view.SendAsync("POST", "/turn", new JsonObject { ["text"] = "sigo" })).Status, Is.EqualTo(200));
            Assert.That(await UnsavedBecomesAsync(view, false), Is.True, "it still said not kept after a save went through");
            Assert.That(store.Load(open), Is.Not.Null);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task WithoutTheModelsNameTheConversationKeepsItsFirstWords(bool fails)
    {
        using var fake = new FakeMind();
        fake.Script(fails
            ? new JsonObject { ["fail"] = new JsonArray("session.title") }
            : new JsonObject { ["reply"] = new JsonObject { ["session.title"] = new JsonObject { ["type"] = "session.titled", ["title"] = "" } } });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
            string closing = await TalkAsync(view, viewModel, "qué hora es en Tokio");

            Assert.That((await view.SendAsync("POST", "/sessions/new")).Status, Is.EqualTo(200));
            Assert.That(await fake.WaitSeenAsync("session.title"), Is.True);
            await Task.Delay(500);

            Assert.That(store.Load(closing)?.Label, Is.EqualTo("qué hora es en Tokio"));
        }
    }

    // MEN1-M5 (AMD2 §7, RX 7600 on Vulkan): the person writes in the new conversation while the model names the one that
    // closed. Their turn goes to the mind at once and the name gives way to it (the fake's «yield», as Mind.title_of);
    // behind the name the turn stayed in the App until it answered, which here it never does by itself.
    [Test]
    public async Task ATurnWrittenWhileTheClosedConversationIsNamedDoesNotWaitForTheName()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
            string closing = await TalkAsync(view, viewModel, "hola");
            fake.Script(new JsonObject
            {
                ["hold"] = new JsonObject { ["session.title"] = "never" },
                ["yield"] = new JsonArray("session.title"),
                ["reply"] = new JsonObject { ["session.title"] = new JsonObject { ["type"] = "session.titled", ["title"] = "" } },
            });
            Assert.That((await view.SendAsync("POST", "/sessions/new")).Status, Is.EqualTo(200));
            Assert.That(await fake.WaitSeenAsync("session.title"), Is.True);

            Assert.That((await view.SendAsync("POST", "/turn", new JsonObject { ["text"] = "sigo" })).Status, Is.EqualTo(200));
            bool written = await fake.WaitSeenAsync("turn.decide", count: 2, seconds: 3);
            bool answered = await ViewModelHarness.UntilAsync(() => !viewModel.IsBusy && viewModel.Messages.Count >= 2, seconds: 5);

            List<string> seen = [.. fake.Seen];
            Assert.Multiple(() =>
            {
                Assert.That(written, Is.True, "the turn waited in the App behind the conversation's name");
                Assert.That(answered, Is.True, "the turn was not answered while the name was still asked");
                Assert.That(ClosingAskComesAfterNewSession(fake), Is.True);
                Assert.That(seen.LastIndexOf("turn.decide"), Is.GreaterThan(seen.LastIndexOf("session.title")));
                Assert.That(viewModel.Messages.Select(static message => message.Body), Is.EqualTo(new[] { "sigo", "hola" }),
                    "the new conversation is not the turn and its answer");
                Assert.That(store.Load(closing)?.Label, Is.EqualTo("hola"), "the conversation that closed lost its first words");
            });
        }
    }

    // INT17, revisión ciega: the conversation that closes went whole to the company to be named while BAXY thought by API,
    // even one the person had only with the model on this PC (opened from the history, or before switching). Only a model
    // on this PC names it; by API it keeps its first words. Ollama runs on this PC: it names it as BAXY's own does.
    [TestCase(false)]
    [TestCase(true)]
    public async Task AConversationIsNamedOnlyByAModelOnThisPc(bool ollama)
    {
        using var fake = new FakeMind();
        // A4 (RVL29): the turn's own open ask is answered «Nombre abierto» and the one that closes «Nombre de cierre», so the
        // test tells them apart and no longer depends on the open ask not having gone out yet.
        fake.Script(new JsonObject
        {
            ["replies"] = new JsonObject
            {
                ["session.title"] = new JsonArray(
                    new JsonObject { ["type"] = "session.titled", ["title"] = "Nombre abierto" },
                    new JsonObject { ["type"] = "session.titled", ["title"] = "Nombre de cierre" }),
            },
        });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            var store = new FieldSessionStore(MemoryOperationProtector.ResolveDataRoot());
            string closing = await TalkAsync(view, viewModel, "hola");
            // the turn on this PC is named while open; only then is the model switched, so what follows is the close alone
            Assert.That(await ViewModelHarness.UntilAsync(() => store.Load(closing)?.Label == "Nombre abierto"), Is.True);
            int asked = fake.Seen.Count(static s => s == "session.title");
            ThinksElsewhere(viewModel.ExternalModelState, local: ollama);
            try
            {
                Assert.That((await view.SendAsync("POST", "/sessions/new")).Status, Is.EqualTo(200));
                if (ollama)
                {
                    Assert.That(await ViewModelHarness.UntilAsync(() => store.Load(closing)?.Label == "Nombre de cierre"), Is.True);
                }
                else
                {
                    await Task.Delay(800);
                    Assert.That(fake.Seen.Count(static s => s == "session.title"), Is.EqualTo(asked),
                        "the conversation went to the company to be named");
                    Assert.That(store.Load(closing)?.Label, Is.EqualTo("Nombre abierto"));
                }
            }
            finally
            {
                ThinksElsewhere(viewModel.ExternalModelState, local: null);
            }
        }
    }

    // FLAKY1 (FLAKYL test 2): the fake's process appends each request to its log (open(..., "a") shares reading and
    // writing) while the App sends more; the readers here opened it sharing only reading and failed with an IOException
    // when they met a write. The log is held open for writing here as the fake holds it, so the meeting is certain.
    [Test]
    public void TheFakesRequestsAreReadWhileItWritesOne()
    {
        using var fake = new FakeMind();
        string log = Path.Combine(fake.Folder, "requests.jsonl");
        File.WriteAllText(log, "{\"type\":\"session.new\"}\n{\"type\":\"session.title\",\"open\":false}\n");
        using var writing = new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);

        Assert.Multiple(() =>
        {
            Assert.That(ClosingAskComesAfterNewSession(fake), Is.True);
            Assert.That(Requests(fake, "session.title"), Has.Count.EqualTo(1));
        });
    }

    // REV_VISTA V-03 (P1, 2026-11-09): the header said «N pedidos · todo local» and the rail «Todo local» of a conversation
    // that had gone to a company's API, once the API was off. Each turn by API is marked where the conversation is kept (the
    // transcript, saved with the session), so the view can say it of this conversation, also when it is opened again later.
    // Ollama runs on this PC: its turns are not marked.
    [Test]
    public async Task ATurnByApiIsMarkedInTheConversationAndTheMarkStaysWithIt()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            string conversation = await TalkAsync(view, viewModel, "uno en este PC");
            try
            {
                ThinksElsewhere(viewModel.ExternalModelState, local: true);
                _ = await TalkAsync(view, viewModel, "dos con Ollama");
                ThinksElsewhere(viewModel.ExternalModelState, local: false);
                _ = await TalkAsync(view, viewModel, "tres por API");
            }
            finally
            {
                ThinksElsewhere(viewModel.ExternalModelState, local: null);
            }

            _ = await TalkAsync(view, viewModel, "cuatro en este PC");
            string[] ByApi(IEnumerable<JsonObject> items) => [.. items
                .Where(static i => (string?)i["who"] is "you" or "baxy" && (bool?)i["api"] == true)
                .Select(static i => (string?)i["who"] + ":" + ((string?)i["text"] ?? string.Empty))];
            JsonObject[] replies = [.. view.Sink.Items.Where(static i => (string?)i["who"] == "baxy")];
            Assert.That(replies, Has.Length.EqualTo(4));
            string[] expected = ["you:tres por API", "baxy:" + (string?)replies[2]["text"]];
            Assert.That(ByApi(view.Sink.Items), Is.EqualTo(expected));

            // kept with the conversation: opened again, it still says which turns went out
            Assert.That((await view.SendAsync("POST", "/sessions/new")).Status, Is.EqualTo(200));
            Assert.That((await view.SendAsync("POST", "/sessions/load", new JsonObject { ["id"] = conversation })).Status, Is.EqualTo(200));
            JsonArray reopened = (JsonArray)view.Sink.Events.Last(static e => (string?)e["type"] == "transcript")["items"]!;
            Assert.That(ByApi(reopened.OfType<JsonObject>()), Is.EqualTo(expected));
        }
    }

    // PRV1 D7 (INFORME_PRV1 §9, 2026-11-10): «Olvidar todo» takes the kept conversations and the conversation's log too
    // (OnEverythingForgotten), and the memory panel offered it only with memories: with none, nothing in the interface could
    // delete them. The host says what else it keeps, for the panel to offer the button whenever there is any of it.
    [Test]
    public async Task WhatForgettingEverythingTakesBesidesTheMemoriesIsSaid()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            ViewModelHarness.AcceptTurns(viewModel);
            JsonObject kept = (await view.SendAsync("GET", "/kept")).Body;
            Assert.That(((int?)kept["conversations"], (bool?)kept["log"]), Is.EqualTo((0, false)));

            _ = await TalkAsync(view, viewModel, "hola");
            Assert.That((bool?)(await view.SendAsync("GET", "/kept")).Body["log"], Is.True, "the conversation's log holds its words");
            Assert.That((await view.SendAsync("POST", "/sessions/new")).Status, Is.EqualTo(200));
            int? conversations = null;
            for (int tries = 0; tries < 50 && conversations != 1; tries++)
            {
                conversations = (int?)(await view.SendAsync("GET", "/kept")).Body["conversations"];
                if (conversations != 1)
                {
                    await Task.Delay(100);
                }
            }

            Assert.That(conversations, Is.EqualTo(1), "the closed conversation is kept; the one on screen is not counted, it stays");
        }
    }

    // VIS2 blind review (P1, 2026-11-10): a long conversation drops its oldest items (FieldTranscript.MaximumItems), and with
    // them the turns by API: the header said «todo local» again. The first item kept carries «apiBefore» instead.
    [Test]
    public void ATurnByApiThatFallsOffALongConversationLeavesItsMarkOnTheFirstKept()
    {
        var transcript = new FieldTranscript();
        transcript.You("por API", byApi: true);
        transcript.Words("Respondido por la API.", null, byApi: true);
        for (int turn = 0; turn < FieldTranscript.MaximumItems / 2; turn++)
        {
            transcript.You("local " + turn);
            transcript.Words("Listo.", null);
        }

        JsonArray kept = transcript.Snapshot();
        Assert.Multiple(() =>
        {
            Assert.That(kept, Has.Count.EqualTo(FieldTranscript.MaximumItems));
            Assert.That(kept.OfType<JsonObject>().Count(static i => (bool?)i["api"] == true), Is.Zero);
            Assert.That((bool?)kept[0]!["apiBefore"], Is.True, "what went out before the kept items is still said");
            Assert.That(kept.OfType<JsonObject>().Count(static i => i["apiBefore"] is not null), Is.EqualTo(1));
        });
    }

    // As ExternalModel is once its translator answers (StartAsync): connected to a company's API, or to Ollama on this PC;
    // null, back to BAXY's own model. Only the state: no translator runs here.
    private static void ThinksElsewhere(ExternalModel model, bool? local)
    {
        const System.Reflection.BindingFlags Private = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        typeof(ExternalModel).GetProperty(nameof(ExternalModel.Active), Private)!.SetValue(model, local is not null);
        typeof(ExternalModel).GetField("_activeLocal", Private)!.SetValue(model, local == true);
    }

    // A turn of the person's in the conversation on screen, answered; the conversation's id.
    private static async Task<string> TalkAsync(ChannelHarness view, MainWindowViewModel viewModel, string text)
    {
        Assert.That((await view.SendAsync("POST", "/turn", new JsonObject { ["text"] = text })).Status, Is.EqualTo(200));
        Assert.That(await ViewModelHarness.UntilAsync(() => !viewModel.IsBusy && viewModel.Messages.Count >= 2), Is.True);
        JsonArray sessions = (JsonArray)(await view.SendAsync("GET", "/sessions")).Body["sessions"]!;
        return (string)sessions.OfType<JsonObject>().Single(static s => (bool?)s["current"] == true)["id"]!;
    }

    private static async Task<JsonObject> CurrentAsync(ChannelHarness view) =>
        ((JsonArray)(await view.SendAsync("GET", "/sessions")).Body["sessions"]!).OfType<JsonObject>()
            .Single(static s => (bool?)s["current"] == true);

    private static async Task<bool> UnsavedBecomesAsync(ChannelHarness view, bool unsaved)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(10))
        {
            if ((bool?)(await view.SendAsync("GET", "/sessions")).Body["unsaved"] == unsaved)
            {
                return true;
            }

            await Task.Delay(20);
        }

        return false;
    }

    // While it lives, the conversation's file cannot be written: a folder sits where the store writes its copy first.
    private static NoWrite NoWriting(string id) =>
        new(Path.Combine(MemoryOperationProtector.ResolveDataRoot(), "sessions", id + ".json.tmp"));

    private sealed class NoWrite : IDisposable
    {
        private readonly string _folder;

        internal NoWrite(string folder)
        {
            _folder = folder;
            Directory.CreateDirectory(folder);
        }

        public void Dispose() => Directory.Delete(_folder);
    }

    private static int SessionsRevision(ChannelHarness view) => view.Sink.Events
        .Where(static e => (string?)e["type"] == "surfaces")
        .Select(static e => (int?)e["sessions_revision"] ?? 0)
        .DefaultIfEmpty(0)
        .Last();

    // A4 (RVL29): the first session.title that is not the open one (the conversation's name at its close) was read after the
    // session.new that opened the next conversation, whatever open asks went before it.
    private static bool ClosingAskComesAfterNewSession(FakeMind fake)
    {
        List<JsonObject> all = [.. fake.AllRequests()];
        int opened = all.FindIndex(static r => (string?)r["type"] == "session.new");
        int closing = all.FindIndex(static r => (string?)r["type"] == "session.title" && (bool?)r["open"] != true);
        return opened >= 0 && closing > opened;
    }

    private static List<JsonObject> Requests(FakeMind fake, string type) => [.. fake.Requests(type)];

    // A line of the private conversation log where the view model keeps it (ConversationLog.CreateDefault).
    private static string WriteLog()
    {
        string folder = Path.Combine(MemoryOperationProtector.ResolveDataRoot(), "conversation");
        new ConversationLog(folder).Append(new ConversationMessage("BAXY", "Tu ciudad es Viña del Mar.", false,
            DateTimeOffset.Now));
        string log = Path.Combine(folder, "conversation.v1.jsonl");
        Assert.That(File.Exists(log), Is.True);
        return log;
    }

    private static FieldSessionStore.Session Kept(string id) => new(id, "Ayer", DateTimeOffset.UtcNow.AddDays(-1),
        DateTimeOffset.UtcNow.AddDays(-1), new JsonArray(new JsonObject { ["who"] = "you", ["text"] = "hola" }), null);

    /// <summary>
    /// SAVE159: the view's thread as in the App (FieldUiBridge runs the channel on the window's thread; RVFLAKY1), one
    /// callback at a time. Asked to, it holds the next return of the mind's export (MainWindowViewModel.ExportMindSessionAsync
    /// resuming there) until the return of session.new (StartNewUiSessionAsync resuming there) ran: the order the threads
    /// may give when the export's thread is still on its way to the view once it left the mind's request lock. It knows them
    /// by the names of those two methods: renamed, or no longer resuming here, nothing is held and the test says so (HeldRan).
    /// </summary>
    private sealed class ViewThread : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        private readonly Thread _thread;
        private readonly TaskCompletionSource _heldRan = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _holding = new();
        private string? _holds;
        private string? _until;
        private TimeSpan? _orFor;
        private bool _closed;
        private (SendOrPostCallback Callback, object? State)? _held;
        private readonly bool _eachPostItsOwnContext;

        /// <param name="eachPostItsOwnContext">FIXW12: each callback runs with a synchronization context of its own, as each
        /// operation of the App's Dispatcher does (a DispatcherSynchronizationContext per operation): an await that ends in
        /// another callback comes back by a post, never inline.</param>
        internal ViewThread(bool eachPostItsOwnContext = false)
        {
            _eachPostItsOwnContext = eachPostItsOwnContext;
            _thread = new Thread(Loop) { IsBackground = true, Name = "SessionTests view" };
            _thread.Start();
        }

        /// <summary>Done once the held return ran on this thread after that of session.new.</summary>
        internal Task HeldRan => _heldRan.Task;

        internal async Task RunAsync(Func<Task> body)
        {
            var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            Post(_ => started.SetResult(body()), null);
            await await started.Task;
        }

        internal void HoldTheNextExportBehindTheNewSession() =>
            HoldTheNext("ExportMindSessionAsync", "StartNewUiSessionAsync", null);

        /// <summary>FIXW11: holds the next return of <paramref name="method"/> until one of <paramref name="until"/> ran
        /// (then <see cref="HeldRan"/>), or, given <paramref name="orFor"/>, that long when none comes (an export that is not
        /// asked).</summary>
        internal void HoldTheNext(string method, string? until, TimeSpan? orFor)
        {
            lock (_holding)
            {
                _holds = method;
                _until = until;
                _orFor = orFor;
            }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_holding)
            {
                if (_holds is { } method && Resumes(state, method))
                {
                    _holds = null;
                    _held = (d, state);
                    if (_orFor is { } limit)
                    {
                        _ = Task.Delay(limit).ContinueWith(_ => LetTheHeldOneGo(ran: false), TaskScheduler.Default);
                    }
                    return;
                }

                Enqueue(d, state);
            }
        }

        /// <summary>FIXW12: lets the held return go now (then <see cref="HeldRan"/>); with nothing held, nothing.</summary>
        internal void LetTheHeldGo() => LetTheHeldOneGo(ran: true);

        public override SynchronizationContext CreateCopy() => this;

        public void Dispose()
        {
            lock (_holding)
            {
                _closed = true;
                _queue.CompleteAdding();
            }

            _thread.Join();
            _queue.Dispose();
        }

        private void Loop()
        {
            SetSynchronizationContext(this);
            foreach ((SendOrPostCallback callback, object? state) in _queue.GetConsumingEnumerable())
            {
                if (_eachPostItsOwnContext)
                {
                    SetSynchronizationContext(new Operation(this));
                }

                callback(state);
                if (_until is { } until && Resumes(state, until))
                {
                    LetTheHeldOneGo(ran: true);
                }
            }
        }

        private void LetTheHeldOneGo(bool ran)
        {
            (SendOrPostCallback Callback, object? State)? held;
            lock (_holding)
            {
                held = _held;
                _held = null;
                if (held is { } late)
                {
                    Enqueue(_ =>
                    {
                        late.Callback(late.State);
                        if (ran)
                        {
                            _heldRan.TrySetResult();
                        }
                    }, null);
                }
            }
        }

        // What still comes once the test ended (the view model's own work winding down) runs on the pool, as with no view.
        private void Enqueue(SendOrPostCallback d, object? state)
        {
            if (_closed)
            {
                ThreadPool.QueueUserWorkItem(_ => d(state));
            }
            else
            {
                _queue.Add((d, state));
            }
        }

        // FIXW12: one callback's own context: what is posted to it goes to the view's thread.
        private sealed class Operation(ViewThread thread) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state) => thread.Post(d, state);

            public override SynchronizationContext CreateCopy() => new Operation(thread);
        }

        // An await that goes back to this thread posts its state machine's MoveNext; its box's type names the method.
        private static bool Resumes(object? state, string method) =>
            state is Action { Target: { } box } && box.GetType().ToString().Contains($"<{method}>", StringComparison.Ordinal);
    }
}
