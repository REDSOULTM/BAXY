using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// A failed turn is heard (final 6, accesibilidad): it sounds <see cref="Chime.TurnFailed"/> once, through
/// <see cref="MainWindowViewModel.LastTurnFailure"/>, whether the model did not answer (NativeTurnLoop's Fail) or the
/// turn threw; a turn that answers or that was cancelled sounds nothing, and so does any turn while the owner silenced
/// BAXY's voice.
/// </summary>
[TestFixture]
public sealed class FailedTurnSoundTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Test]
    public async Task AFailedTurnSoundsOnceAndATurnThatAnswersOrIsCancelledSoundsNothing()
    {
        using var fake = new FakeMind();
        int sounded = 0;
        var viewModel = new MainWindowViewModel { Sound = chime => sounded += chime == Chime.TurnFailed ? 1 : 0 };
        await using (viewModel)
        {
            var loop = (NativeTurnLoop)typeof(MainWindowViewModel).GetField("_loop", Private)!.GetValue(viewModel)!;

            // No mind: the loop says mind_unavailable (NativeTurnLoop's Fail).
            await RunTurnAsync(viewModel, () => loop.RunAsync("abre la calculadora", Stopwatch.GetTimestamp(),
                CancellationToken.None));
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.LastTurnFailure, Is.EqualTo("mind_unavailable"));
                Assert.That(sounded, Is.EqualTo(1));
            });

            await RunTurnAsync(viewModel, static () => Task.CompletedTask);
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.LastTurnFailure, Is.Null);
                Assert.That(sounded, Is.EqualTo(1), "a turn that answered sounded");
            });

            // The person's cancellation arrives while the turn runs.
            using var cancelled = new CancellationTokenSource();
            await RunTurnAsync(viewModel, async () =>
            {
                await cancelled.CancelAsync();
                cancelled.Token.ThrowIfCancellationRequested();
            }, cancelled.Token);
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.LastTurnFailure, Is.Null);
                Assert.That(sounded, Is.EqualTo(1), "a cancelled turn sounded");
            });

            // The loop fails and then the turn throws as well (turn_failed): one turn, one sound.
            await RunTurnAsync(viewModel, async () =>
            {
                await loop.RunAsync("abre la calculadora", Stopwatch.GetTimestamp(), CancellationToken.None);
                throw new KeyNotFoundException();
            });
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.LastTurnFailure, Is.EqualTo("turn_failed"));
                Assert.That(sounded, Is.EqualTo(2), "the next failed turn sounds once");
            });
        }
    }

    [Test]
    public async Task AFailedTurnSoundsNothingWhileTheVoiceIsSilenced()
    {
        using var fake = new FakeMind();
        int sounded = 0;
        var viewModel = new MainWindowViewModel { Sound = _ => sounded++ };
        await using (viewModel)
        {
            viewModel.Settings.ApplyGeneral(new JsonObject { ["voiceMuted"] = true });
            var loop = (NativeTurnLoop)typeof(MainWindowViewModel).GetField("_loop", Private)!.GetValue(viewModel)!;

            await RunTurnAsync(viewModel, () => loop.RunAsync("abre la calculadora", Stopwatch.GetTimestamp(),
                CancellationToken.None));
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.LastTurnFailure, Is.EqualTo("mind_unavailable"));
                Assert.That(sounded, Is.Zero, "a failed turn sounded with the voice silenced");
            });
        }
    }

    // Dueño, 03-12: «activar o desactivar el sonido del beep y de todo». «Sonidos de aviso» governs this sound on its own:
    // off, a failed turn is silent with the voice on; switched on by hand, it sounds with the voice silenced.
    [TestCase(false, false, 0)]
    [TestCase(true, true, 1)]
    public async Task TheNoticeSoundsSwitchGovernsTheFailedTurnSound(bool noticeSounds, bool voiceMuted, int expected)
    {
        using var fake = new FakeMind();
        int sounded = 0;
        var viewModel = new MainWindowViewModel { Sound = chime => sounded += chime == Chime.TurnFailed ? 1 : 0 };
        await using (viewModel)
        {
            viewModel.Settings.ApplyGeneral(new JsonObject { ["voiceMuted"] = voiceMuted, ["noticeSounds"] = noticeSounds });
            var loop = (NativeTurnLoop)typeof(MainWindowViewModel).GetField("_loop", Private)!.GetValue(viewModel)!;

            await RunTurnAsync(viewModel, () => loop.RunAsync("abre la calculadora", Stopwatch.GetTimestamp(),
                CancellationToken.None));
            Assert.Multiple(() =>
            {
                Assert.That(viewModel.LastTurnFailure, Is.EqualTo("mind_unavailable"));
                Assert.That(sounded, Is.EqualTo(expected));
            });
        }
    }

    // Reparo 6 (revisión de cand-1511c): the sound of a model still reading is a notice: «Sonidos de aviso» governs it,
    // not the voice, so with every sound off nothing sounds, and switched on by hand it sounds with the voice silenced.
    [TestCase(false, false, 0)]
    [TestCase(true, true, 1)]
    public async Task TheNoticeSoundsSwitchGovernsTheStillReadingSound(bool noticeSounds, bool voiceMuted, int expected)
    {
        using var fake = new FakeMind(); // its own data root: the settings written here are this test's
        int sounded = 0;
        var viewModel = new MainWindowViewModel { Sound = chime => sounded += chime == Chime.StillReading ? 1 : 0 };
        await using (viewModel)
        {
            viewModel.Settings.ApplyGeneral(new JsonObject { ["voiceMuted"] = voiceMuted, ["noticeSounds"] = noticeSounds });
            var loop = (NativeTurnLoop)typeof(MainWindowViewModel).GetField("_loop", Private)!.GetValue(viewModel)!;
            var host = (NativeTurnLoop.Host)typeof(NativeTurnLoop).GetField("_host", Private)!.GetValue(loop)!;

            host.StillReading!();

            Assert.That(sounded, Is.EqualTo(expected));
        }
    }

    [Test]
    public void TheFailedTurnToneIsShortAndNotTheWakeTone()
    {
        byte[] wave = Chime.TurnFailed.Wave;
        int dataBytes = BitConverter.ToInt32(wave, 40);
        int rate = BitConverter.ToInt32(wave, 24);
        double milliseconds = dataBytes / 2.0 / rate * 1000;
        Assert.Multiple(() =>
        {
            Assert.That(wave.Length, Is.EqualTo(44 + dataBytes));
            Assert.That(milliseconds, Is.InRange(100, 300));
            Assert.That(wave, Is.Not.EqualTo(Chime.Wake.Wave));
        });
    }

    // A turn as the App runs it: RunTurnAsync starts it empty and ends it (answered, cancelled or failed).
    private static Task RunTurnAsync(MainWindowViewModel viewModel, Func<Task> turn,
        CancellationToken cancellationToken = default) =>
        (Task)typeof(MainWindowViewModel).GetMethod("RunTurnAsync", Private)!.Invoke(viewModel,
            ["hola", turn, cancellationToken, null, false, false])!;
}
