using System.Text.Json.Nodes;
using Baxy.Contracts;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// Reparos 1 y 8 de la revisión de cand-1511c (Conversación continua): the window after BAXY's answer in which nobody has
/// started to speak is no request. A line of the App's own (and a ring, through the same wait) does not wait the
/// window's seconds for it: the App asks the mind to close it and goes on once it has. The person already speaking in it
/// is waited for, as after «Baxy». Turning «Conversación continua» off closes the window open now. Segunda ronda: the
/// close is asked once per window, never without «Conversación continua» (followUp's window is waited for as always),
/// and turning the switch off tells the mind even before a window opens.
/// </summary>
[TestFixture]
public sealed class ContinuousConversationTests
{
    private static JsonObject State(bool window) => new()
    {
        ["type"] = "voice.event", ["event"] = "state", ["mode"] = "wake", ["speaking"] = false, ["window"] = window,
    };

    // The mind opens a window as the wake word starts (an answer said with «listen» just fell silent).
    private static async Task<MainWindowViewModel> WithAWindowOpenAsync(FakeMind fake, bool closes)
    {
        var emit = new JsonObject { ["voice.start"] = new JsonArray(State(window: true)) };
        if (closes)
        {
            emit["voice.cancel_listen"] = new JsonArray(State(window: false)); // nobody spoke in it: the mind closes it
        }

        fake.Script(new JsonObject { ["emit"] = emit });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        Assert.That(await viewModel.SetWakeVoiceAsync(true, CancellationToken.None), Is.True);
        System.Reflection.FieldInfo window = typeof(MainWindowViewModel).GetField("_followWindow",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Assert.That(await ViewModelHarness.UntilAsync(() => (bool)window.GetValue(viewModel)!), Is.True,
            "the App did not see the window open");
        return viewModel;
    }

    [Test]
    public async Task ALineOfTheAppsOwnClosesAWindowNobodySpokeInInsteadOfWaitingItsSeconds()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await WithAWindowOpenAsync(fake, closes: true);
        await using (viewModel)
        {
            viewModel.Settings.ApplyGeneral(new JsonObject { ["keepListening"] = true });
            var clock = System.Diagnostics.Stopwatch.StartNew();
            bool said = await viewModel.SayWhenFreeAsync("Listo, ya me actualicé.", TimeSpan.FromSeconds(8),
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(said, Is.True, "the line waited the whole window");
                Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
                Assert.That(fake.Seen, Does.Contain("voice.cancel_listen"));
                Assert.That(fake.Requests("voice.speak").Select(static speak => (string?)speak["text"]),
                    Does.Contain("Listo, ya me actualicé."));
            });
        }
    }

    [Test]
    public async Task ALineOfTheAppsOwnWaitsForThePersonSpeakingInTheWindow()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await WithAWindowOpenAsync(fake, closes: false); // they speak: the mind keeps it
        await using (viewModel)
        {
            bool said = await viewModel.SayWhenFreeAsync("Listo, ya me actualicé.", TimeSpan.FromSeconds(2),
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(said, Is.False);
                Assert.That(fake.Requests("voice.speak"), Is.Empty);
            });
        }
    }

    // Segunda ronda, B: followUp does not change. Without «Conversación continua» the window after BAXY's question is
    // waited for as before, and the App asks the mind to close nothing.
    [Test]
    public async Task AQuestionsWindowWithoutContinuousConversationIsWaitedForAndNotClosed()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await WithAWindowOpenAsync(fake, closes: true);
        await using (viewModel)
        {
            viewModel.Settings.ApplyGeneral(new JsonObject { ["followUp"] = true, ["keepListening"] = false });
            bool said = await viewModel.SayWhenFreeAsync("Listo, ya me actualicé.", TimeSpan.FromSeconds(2),
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(said, Is.False);
                Assert.That(fake.Seen, Does.Not.Contain("voice.cancel_listen"));
            });
        }
    }

    // Segunda ronda, D: the wait reads; the close is asked once for the window, not at each of its ticks.
    [Test]
    public async Task TheCloseIsAskedOncePerWindow()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await WithAWindowOpenAsync(fake, closes: false); // they speak: the mind keeps it
        await using (viewModel)
        {
            viewModel.Settings.ApplyGeneral(new JsonObject { ["keepListening"] = true });
            bool said = await viewModel.SayWhenFreeAsync("Listo, ya me actualicé.", TimeSpan.FromSeconds(2),
                CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(said, Is.False);
                Assert.That(fake.Requests("voice.cancel_listen"), Has.Count.EqualTo(1));
            });
        }
    }

    // Reparo 4: end to end through what the turn publishes (AddMessageCore), with «Conversación continua» on: a call
    // waiting for its Sí or No is said without «listen», and with the voice silenced nothing is said at all (the line
    // said after it, with the voice on again, is the mark that everything before it reached the mind).
    [Test]
    public async Task NeitherACallWaitingForItsYesNorASilencedVoiceOpensTheWindow()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await WithNoCallAsync();
        await using (viewModel)
        {
            NativeTurnLoop.Host host = HostOf(viewModel);
            viewModel.Settings.ApplyGeneral(new JsonObject { ["keepListening"] = true, ["keepListeningSeconds"] = 8 });

            host.Publish("¿Borro los tres archivos?", PublicResponseRoute.Confirmation);
            viewModel.Settings.ApplyGeneral(new JsonObject { ["voiceMuted"] = true });
            host.Publish("Son las cinco.", PublicResponseRoute.Conversation);
            viewModel.Settings.ApplyGeneral(new JsonObject { ["voiceMuted"] = false });
            host.Publish("Y hace frío.", PublicResponseRoute.Conversation);

            Assert.That(await fake.WaitSeenAsync("voice.speak", count: 2), Is.True);
            IReadOnlyList<JsonObject> speaks = fake.Requests("voice.speak");
            Assert.That(speaks.Select(static speak => ((string?)speak["text"], (int?)speak["listen"])),
                Is.EqualTo(new (string?, int?)[] { ("¿Borro los tres archivos?", null), ("Y hace frío.", 8) }));
        }
    }

    // Reparo 2 through the turn's publish (segunda ronda, G): what the heartbeat says opens no window; the answer to the
    // person's request after it does.
    [Test]
    public async Task WhatTheHeartbeatSaysOpensNoWindowAndTheAnswerToARequestDoes()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await WithNoCallAsync();
        await using (viewModel)
        {
            NativeTurnLoop.Host host = HostOf(viewModel);
            viewModel.Settings.ApplyGeneral(new JsonObject { ["keepListening"] = true, ["keepListeningSeconds"] = 8 });
            SetPrivate(viewModel, "_beatActive", true);
            SetPrivate(viewModel, "_beatSpeaks", true);
            host.Publish("Mañana llueve, por si sales.", PublicResponseRoute.Conversation);
            SetPrivate(viewModel, "_beatActive", false);
            SetPrivate(viewModel, "_beatSpeaks", false);
            host.Publish("Son las cinco.", PublicResponseRoute.Conversation);

            Assert.That(await fake.WaitSeenAsync("voice.speak", count: 2), Is.True);
            Assert.That(fake.Requests("voice.speak").Select(static speak => ((string?)speak["text"], (int?)speak["listen"])),
                Is.EqualTo(new (string?, int?)[] { ("Mañana llueve, por si sales.", null), ("Son las cinco.", 8) }));
        }
    }

    // Segunda ronda, A: «Conversación continua» turned off while BAXY still reads or says its answer (no window open yet)
    // tells the mind too, so no window opens when it falls silent.
    [Test]
    public async Task TurningContinuousConversationOffBeforeTheWindowOpensTellsTheMind()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            viewModel.Settings.ApplyGeneral(new JsonObject { ["keepListening"] = true });
            (int status, JsonObject _) = await view.SendAsync("PUT", "/settings/general",
                new JsonObject { ["keepListening"] = false });

            Assert.That(status, Is.EqualTo(200));
            Assert.That(await fake.WaitSeenAsync("voice.cancel_listen"), Is.True);
        }
    }

    // Segunda ronda, I: the same turned off by the chat (baxy.settings.set wrote the file; the App reads it again).
    [Test]
    public async Task TurningContinuousConversationOffByTheChatTellsTheMindToo()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        await using (new ChannelHarness(viewModel))
        {
            viewModel.Settings.ApplyGeneral(new JsonObject { ["keepListening"] = true });
            Baxy.Kernel.Policy.FieldSettingsStore.Write(fake.DataRoot, new JsonObject { ["keepListening"] = false });
            HostOf(viewModel).StepCompleted!(new NativeTurnStep("baxy.settings.set",
                new JsonObject { ["setting"] = "keep_listening", ["value"] = "off" }, OperationStatuses.Completed, true,
                null, 12, "{\"status\":\"completed\",\"verification\":\"readback\"}", "c1", Sent: true));

            Assert.That(await fake.WaitSeenAsync("voice.cancel_listen"), Is.True);
        }
    }

    private const System.Reflection.BindingFlags Private =
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

    // No other program holds the microphone here, whatever runs on the machine the tests run on.
    private static async Task<MainWindowViewModel> WithNoCallAsync()
    {
        var viewModel = new MainWindowViewModel { Sound = static _ => { }, MicrophoneInCall = static () => false };
        await ViewModelHarness.StartMindAsync(viewModel);
        Assert.That(viewModel.IsMindReady, Is.True);
        return viewModel;
    }

    private static NativeTurnLoop.Host HostOf(MainWindowViewModel viewModel)
    {
        var loop = (NativeTurnLoop)typeof(MainWindowViewModel).GetField("_loop", Private)!.GetValue(viewModel)!;
        return (NativeTurnLoop.Host)typeof(NativeTurnLoop).GetField("_host", Private)!.GetValue(loop)!;
    }

    private static void SetPrivate(MainWindowViewModel viewModel, string field, bool value) =>
        typeof(MainWindowViewModel).GetField(field, Private)!.SetValue(viewModel, value);

    [Test]
    public async Task TurningContinuousConversationOffClosesTheWindowOpenNow()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await WithAWindowOpenAsync(fake, closes: true);
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            viewModel.Settings.ApplyGeneral(new JsonObject { ["keepListening"] = true });
            (int status, JsonObject _) = await view.SendAsync("PUT", "/settings/general",
                new JsonObject { ["keepListening"] = false });

            Assert.That(status, Is.EqualTo(200));
            Assert.That(await fake.WaitSeenAsync("voice.cancel_listen"), Is.True);
        }
    }

    // Tope de cadena (live 03-12: a sound of the room heard in the continuous window, BAXY asking «¿Me lo repites?», whose
    // window heard the next): by form only, never by words. The second question in a row answering requests heard in
    // the continuous window opens no continuous window; an answer in words to a request heard in a window counts from
    // zero again, and a request said after «Baxy» or typed rearms it. followUp's window does not change, and a question
    // answering what was heard in it neither counts nor rearms.
    private static async Task<IReadOnlyList<(int? Listen, bool? Follow)>> SaidAfterAsync(bool keepListening,
        bool followUp, params (HeardWindow Heard, string Route)[] answers)
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await WithNoCallAsync();
        await using (viewModel)
        {
            NativeTurnLoop.Host host = HostOf(viewModel);
            viewModel.Settings.ApplyGeneral(new JsonObject
            {
                ["keepListening"] = keepListening, ["keepListeningSeconds"] = 8, ["followUp"] = followUp,
            });
            int said = 0;
            foreach ((HeardWindow heard, string route) in answers)
            {
                typeof(MainWindowViewModel).GetField("_requestWindow", Private)!.SetValue(viewModel, heard); // its request
                host.Publish("Respuesta " + said++, route);
            }

            Assert.That(await fake.WaitSeenAsync("voice.speak", count: answers.Length), Is.True);
            return fake.Requests("voice.speak").Select(static speak => ((int?)speak["listen"], (bool?)speak["follow"]))
                .ToList();
        }
    }

    private const string Asks = PublicResponseRoute.Clarification;
    private const string Tells = PublicResponseRoute.Conversation;
    private const HeardWindow Open = HeardWindow.Continuous;
    private const HeardWindow Called = HeardWindow.None;   // after «Baxy», or typed

    [Test]
    public async Task TheSecondQuestionInARowToTheContinuousWindowOpensItNoMore() =>
        Assert.That(await SaidAfterAsync(true, false, (Open, Asks), (Open, Asks), (Open, Asks)),
            Is.EqualTo(new (int?, bool?)[] { (8, null), (null, null), (null, null) }));

    [Test]
    public async Task AnAnswerInWordsBetweenTwoQuestionsKeepsTheChainOpen() =>
        Assert.That(await SaidAfterAsync(true, false, (Open, Asks), (Open, Tells), (Open, Asks), (Open, Tells)),
            Is.EqualTo(new (int?, bool?)[] { (8, null), (8, null), (8, null), (8, null) }));

    [Test]
    public async Task ARequestAfterTheWakeWordOrTypedRearmsTheContinuousWindow() =>
        Assert.That(await SaidAfterAsync(true, false, (Open, Asks), (Open, Asks), (Called, Asks), (Open, Asks)),
            Is.EqualTo(new (int?, bool?)[] { (8, null), (null, null), (8, null), (8, null) }));

    [Test]
    public async Task FollowUpsWindowOpensAsTodayWithTheChainStoppedOrWithoutContinuousConversation()
    {
        Assert.That(await SaidAfterAsync(false, true, (HeardWindow.FollowUp, Asks), (HeardWindow.FollowUp, Asks),
                (HeardWindow.FollowUp, Asks)),
            Is.EqualTo(new (int?, bool?)[] { (null, true), (null, true), (null, true) }));
        Assert.That(await SaidAfterAsync(true, true, (Open, Asks), (Open, Asks), (HeardWindow.FollowUp, Asks),
                (HeardWindow.FollowUp, Tells)),
            Is.EqualTo(new (int?, bool?)[] { (8, true), (null, true), (null, true), (8, null) }));
    }

    [Test]
    public async Task WithoutContinuousConversationNothingChanges() =>
        Assert.That(await SaidAfterAsync(false, false, (Open, Asks), (Open, Asks), (Called, Tells)),
            Is.EqualTo(new (int?, bool?)[] { (null, null), (null, null), (null, null) }));

    // The marks are the App's alone: a request heard in a window reaches the model as one after «Baxy» (followUp's note
    // is the mind's own, Voice.followed).
    [Test]
    public async Task TheMarksTellTheAppTheWindowAndTheModelGetsTheSameRequest()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        {
            ViewModelHarness.AcceptTurns(viewModel);
            Assert.That(await viewModel.SetWakeVoiceAsync(true, CancellationToken.None), Is.True);
            var heldAs = new List<HeardWindow>();
            for (int turn = 1; turn <= 4; turn++)
            {
                var transcript = new JsonObject { ["type"] = "voice.transcript", ["text"] = "y mañana", ["unsure"] = false };
                if (turn is 2 or 4)
                {
                    transcript["continuous"] = true;
                }

                if (turn is 3 or 4)
                {
                    transcript["follow"] = true; // 4: both switches on and a question: the continuous window counts
                }

                fake.Script(new JsonObject { ["emit"] = new JsonObject { ["voice.release"] = new JsonArray(transcript) } });
                Assert.That(await viewModel.ReleaseDirectVoiceAsync(CancellationToken.None), Is.True);
                Assert.That(await fake.WaitSeenAsync("turn.decide", count: turn), Is.True);
                Assert.That(await ViewModelHarness.UntilAsync(() => viewModel.Messages.Count(m => m.IsUser) == turn
                    && !viewModel.IsBusy), Is.True);
                heldAs.Add((HeardWindow)typeof(MainWindowViewModel).GetField("_requestWindow", Private)!.GetValue(viewModel)!);
            }

            IReadOnlyList<JsonObject> decided = fake.Requests("turn.decide");
            Assert.Multiple(() =>
            {
                Assert.That(heldAs, Is.EqualTo(new[] { HeardWindow.None, HeardWindow.Continuous, HeardWindow.FollowUp, HeardWindow.Continuous }));
                Assert.That(decided.Select(static d => (string?)d["text"]), Is.EqualTo(Enumerable.Repeat("y mañana", 4)));
                Assert.That(decided.Select(static d => string.Join(",", d.Select(static p => p.Key).Order())).Distinct().Count(),
                    Is.EqualTo(1), "the model's request has the same fields whatever the window");
            });
        }
    }

    // Revisión de 85b30a535, R5: the cap through the real path (voice.transcript → SubmitAsync → the model's question →
    // AddMessageCore): the first question to a request heard in the continuous window opens it, the second does not, and
    // a request after «Baxy» opens it again.
    [Test]
    public async Task TheCapHoldsThroughTheRequestsTheEarTellsAndAWakeWordRearmsIt()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await WithNoCallAsync();
        await using (viewModel)
        {
            ViewModelHarness.AcceptTurns(viewModel);
            viewModel.Settings.ApplyGeneral(new JsonObject { ["keepListening"] = true, ["keepListeningSeconds"] = 8 });
            Assert.That(await viewModel.SetWakeVoiceAsync(true, CancellationToken.None), Is.True);
            string[] asked = ["¿Cuál?", "¿Me lo repites?", "¿Qué hora?"];
            for (int turn = 0; turn < asked.Length; turn++)
            {
                var transcript = new JsonObject { ["type"] = "voice.transcript", ["text"] = "eh " + turn, ["unsure"] = false };
                if (turn < 2)
                {
                    transcript["continuous"] = true;
                }

                fake.Script(new JsonObject
                {
                    ["emit"] = new JsonObject { ["voice.release"] = new JsonArray(transcript) },
                    ["reply"] = new JsonObject
                    {
                        ["turn.decide"] = new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = asked[turn] },
                    },
                });
                Assert.That(await viewModel.ReleaseDirectVoiceAsync(CancellationToken.None), Is.True);
                Assert.That(await ViewModelHarness.UntilAsync(() =>
                    fake.Requests("voice.speak").Any(s => (string?)s["text"] == asked[turn]) && !viewModel.IsBusy), Is.True);
            }

            Assert.That(asked.Select(text => (int?)fake.Requests("voice.speak").Single(s => (string?)s["text"] == text)["listen"]),
                Is.EqualTo(new int?[] { 8, null, 8 }));
        }
    }

    // Revisión de 85b30a535, R2: pressing Sí or No is a deliberate act, as a typed request: what the model asks after it
    // does not count with the window the voice request before it was heard in.
    [Test]
    public async Task APressOfYesOrNoRearmsTheContinuousWindowAsATypedRequest()
    {
        using var fake = new FakeMind();
        MainWindowViewModel viewModel = await WithNoCallAsync();
        await using (viewModel)
        {
            ViewModelHarness.AcceptTurns(viewModel);
            NativeTurnLoop.Host host = HostOf(viewModel);
            viewModel.Settings.ApplyGeneral(new JsonObject { ["keepListening"] = true, ["keepListeningSeconds"] = 8 });
            typeof(MainWindowViewModel).GetField("_requestWindow", Private)!.SetValue(viewModel, HeardWindow.Continuous);
            host.Publish("¿Cuál de los dos?", Asks);          // a question to a request heard in the window: one
            WaitingCalls.Ask(viewModel);
            fake.Script(new JsonObject
            {
                ["reply"] = new JsonObject
                {
                    ["turn.confirm"] = new JsonObject { ["type"] = "turn.result", ["kind"] = "clarify", ["question"] = "¿Para hoy?" },
                },
            });
            Assert.That(await viewModel.AnswerConfirmationAsync(true, System.Diagnostics.Stopwatch.GetTimestamp(),
                CancellationToken.None), Is.True);
            Assert.That(await ViewModelHarness.UntilAsync(() =>
                fake.Requests("voice.speak").Any(static s => (string?)s["text"] == "¿Para hoy?")), Is.True);

            Assert.That(new[] { "¿Cuál de los dos?", "¿Para hoy?" }.Select(text =>
                    (int?)fake.Requests("voice.speak").Single(s => (string?)s["text"] == text)["listen"]),
                Is.EqualTo(new int?[] { 8, 8 }));
        }
    }
}
