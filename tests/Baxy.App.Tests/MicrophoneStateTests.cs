using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// The microphone the App believes closed is closed: a voice.start that did not succeed in time is stopped
/// (MindSidecarClient), and words heard while the App is not listening start nothing (MainWindowViewModel).
/// </summary>
[TestFixture]
public sealed class MicrophoneStateTests
{
    [Test]
    public async Task AVoiceStartAnsweredTooLateIsStopped()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject { ["delay"] = new JsonObject { ["voice.start"] = 1.5 } });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();

        bool started = await mind.VoiceStartAsync("wake", TimeSpan.FromMilliseconds(300), CancellationToken.None);

        Assert.That(started, Is.False);
        Assert.That(await fake.WaitSeenAsync("voice.stop"), Is.True, "the microphone the late start opened stays open");
        Assert.That(mind.IsReady, Is.True);
    }

    [Test]
    public async Task AVoiceStartCancelledBeforeItsAnswerIsStopped()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject { ["delay"] = new JsonObject { ["voice.start"] = 1.5 } });
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        Assert.That(async () => await mind.VoiceStartAsync("direct", TimeSpan.FromSeconds(10), cancel.Token),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.That(await fake.WaitSeenAsync("voice.stop"), Is.True, "the microphone the late start opened stays open");
    }

    [Test]
    public async Task AVoiceStartThatStartedIsNotStopped()
    {
        using var fake = new FakeMind();
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();

        Assert.That(await mind.VoiceStartAsync("wake", TimeSpan.FromSeconds(5), CancellationToken.None), Is.True);
        Assert.That(fake.Seen, Does.Not.Contain("voice.stop"));
    }

    [Test]
    public async Task AVoiceStartCarriesTheOwnersBargeInSwitch()
    {
        using var fake = new FakeMind();
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();

        Assert.That(await mind.VoiceStartAsync("wake", TimeSpan.FromSeconds(5), CancellationToken.None), Is.True);
        Assert.That(await mind.VoiceStartAsync("wake", TimeSpan.FromSeconds(5), CancellationToken.None, bargeIn: false),
            Is.True);

        IReadOnlyList<JsonObject> starts = fake.Requests("voice.start");
        Assert.That(starts.Select(static start => (bool?)start["bargeIn"]), Is.EqualTo(new bool?[] { true, false }));
    }

    [Test]
    public async Task OnlyALineThatAsksCarriesFollow()
    {
        using var fake = new FakeMind();
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();

        Assert.That(await mind.VoiceSpeakAsync("Listo.", TimeSpan.FromSeconds(5), CancellationToken.None), Is.True);
        Assert.That(await mind.VoiceSpeakAsync("¿Cuál de los dos?", TimeSpan.FromSeconds(5), CancellationToken.None,
            follow: true), Is.True);

        IReadOnlyList<JsonObject> speaks = fake.Requests("voice.speak");
        Assert.That(speaks.Select(static speak => (bool?)speak["follow"]), Is.EqualTo(new bool?[] { null, true }));
    }

    [TestCase(true, PublicResponseRoute.Clarification, true)]
    [TestCase(true, PublicResponseRoute.Confirmation, false)]
    [TestCase(true, PublicResponseRoute.Conversation, false)]
    [TestCase(true, null, false)]
    [TestCase(false, PublicResponseRoute.Clarification, false)]
    [TestCase(false, PublicResponseRoute.Confirmation, false)]
    public void TheWindowOpensOnlyAfterAQuestionAndWithTheSwitch(bool followUp, string? route, bool opens) =>
        Assert.That(MainWindowViewModel.OpensFollowWindow(followUp, route), Is.EqualTo(opens));

    // Conversación continua (1.5.11, fase A): with the owner's switch, after any answer of the model (its words or its
    // question) the ear stays open the seconds they chose; never after a call waiting for Sí or No, never while another
    // program holds the microphone (a call: what is said there is for other people), never with the switch off.
    [TestCase(true, PublicResponseRoute.Conversation, false, 15)]
    [TestCase(true, PublicResponseRoute.Clarification, false, 15)]
    [TestCase(true, PublicResponseRoute.Confirmation, false, 0)]
    [TestCase(true, null, false, 0)]
    [TestCase(true, PublicResponseRoute.Conversation, true, 0)]
    [TestCase(false, PublicResponseRoute.Conversation, false, 0)]
    [TestCase(false, PublicResponseRoute.Clarification, false, 0)]
    public void KeepListeningOpensTheOwnersSecondsAfterAnyAnswerButAConfirmationOrACall(
        bool keepListening, string? route, bool inCall, int seconds)
    {
        int asked = 0;
        int listen = MainWindowViewModel.ListenAfter(keepListening, 15, route, () => { asked++; return inCall; },
            beat: false);

        Assert.Multiple(() =>
        {
            Assert.That(listen, Is.EqualTo(seconds));
            Assert.That(asked, Is.EqualTo(keepListening && route is PublicResponseRoute.Conversation
                or PublicResponseRoute.Clarification ? 1 : 0)); // the microphone is read only when it decides
        });
    }

    // Reparo 2 (revisión de cand-1511c): only the answer to the person's request opens the window; what BAXY says on its
    // own (a heartbeat's words) does not, and the microphone is not read for it.
    [TestCase(PublicResponseRoute.Conversation)]
    [TestCase(PublicResponseRoute.Clarification)]
    public void WhatBaxySaysOnItsOwnOpensNoWindow(string route)
    {
        int asked = 0;
        int listen = MainWindowViewModel.ListenAfter(true, 15, route, () => { asked++; return false; }, beat: true);

        Assert.That((listen, asked), Is.EqualTo((0, 0)));
    }

    [Test]
    public async Task OnlyALineAfterWhichTheEarStaysOpenCarriesItsSeconds()
    {
        using var fake = new FakeMind();
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();

        Assert.That(await mind.VoiceSpeakAsync("Listo.", TimeSpan.FromSeconds(5), CancellationToken.None), Is.True);
        Assert.That(await mind.VoiceSpeakAsync("Son las cinco.", TimeSpan.FromSeconds(5), CancellationToken.None,
            listen: 20), Is.True);

        IReadOnlyList<JsonObject> speaks = fake.Requests("voice.speak");
        Assert.That(speaks.Select(static speak => (int?)speak["listen"]), Is.EqualTo(new int?[] { null, 20 }));
    }

    [Test]
    public async Task AVoiceStartCarriesTheOwnersEchoCancelSwitch()
    {
        using var fake = new FakeMind();
        await using MindSidecarClient mind = await FakeMind.StartClientAsync();

        Assert.That(await mind.VoiceStartAsync("wake", TimeSpan.FromSeconds(5), CancellationToken.None), Is.True);
        Assert.That(await mind.VoiceStartAsync("wake", TimeSpan.FromSeconds(5), CancellationToken.None, echoCancel: false),
            Is.True);

        IReadOnlyList<JsonObject> starts = fake.Requests("voice.start");
        Assert.That(starts.Select(static start => (bool?)start["echoCancel"]), Is.EqualTo(new bool?[] { true, false }));
    }

    [Test]
    public async Task WordsHeardWhileTheAppIsNotListeningStartNoTurn()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["emit"] = new JsonObject
            {
                ["voice.release"] = new JsonArray(new JsonObject { ["type"] = "voice.transcript", ["text"] = "abre la calculadora" }),
            },
        });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        {
            ViewModelHarness.AcceptTurns(viewModel);
            Assert.That(viewModel.IsListening || viewModel.IsWakeListening, Is.False);

            Assert.That(await viewModel.ReleaseDirectVoiceAsync(CancellationToken.None), Is.True);

            Assert.That(await ViewModelHarness.UntilAsync(() => fake.Seen.Contains("turn.decide"), seconds: 1.5), Is.False,
                "a transcript from a microphone the App believes closed started a turn");
            Assert.That(viewModel.Messages, Is.Empty);
        }
    }

    [Test]
    public async Task WordsHeardWhileListeningStartATurn()
    {
        using var fake = new FakeMind();
        fake.Script(new JsonObject
        {
            ["emit"] = new JsonObject
            {
                ["voice.release"] = new JsonArray(new JsonObject { ["type"] = "voice.transcript", ["text"] = "abre la calculadora" }),
            },
        });
        MainWindowViewModel viewModel = await ViewModelHarness.WithMindAsync();
        await using (viewModel)
        {
            ViewModelHarness.AcceptTurns(viewModel);
            Assert.That(await viewModel.SetWakeVoiceAsync(true, CancellationToken.None), Is.True);

            Assert.That(await viewModel.ReleaseDirectVoiceAsync(CancellationToken.None), Is.True);

            Assert.That(await fake.WaitSeenAsync("turn.decide"), Is.True);
            Assert.That(await ViewModelHarness.UntilAsync(() => viewModel.Messages.Count == 2), Is.True);
            Assert.That(viewModel.Messages[0].Body, Is.EqualTo("abre la calculadora"));
        }
    }
}
