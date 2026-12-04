using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Baxy.Core.Operations;
using Baxy.Kernel.Operations;
using Baxy.Kernel.Policy;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// Dueño, 03-12: «activar o desactivar el sonido del beep y de todo, para que sea totalmente personalizable». Each sound
/// BAXY makes has its own switch in Ajustes, apart from its voice. A switch nobody touched keeps what its sound did
/// before: the ear's and the notices' chimes followed the voice; the ring's tone and Windows' notifications sounded
/// with the voice silenced too.
/// </summary>
[TestFixture]
public sealed class SoundSwitchesTests
{
    private string _root = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "baxy-sound-switches-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [TestCase(false, true, true, true, true)]
    [TestCase(true, false, false, true, true)]
    public void UntouchedEachSoundDoesWhatItDidBefore(bool voiceMuted, bool wake, bool notices, bool ring, bool toasts)
    {
        var settings = new FieldSettings(_root);
        settings.ApplyGeneral(new JsonObject { ["voiceMuted"] = voiceMuted });

        JsonObject general = settings.GeneralJson((true, null));
        Assert.Multiple(() =>
        {
            Assert.That((bool)general["wakeSound"]!, Is.EqualTo(wake));
            Assert.That((bool)general["noticeSounds"]!, Is.EqualTo(notices));
            Assert.That((bool)general["ringSound"]!, Is.EqualTo(ring));
            Assert.That((bool)general["toastSound"]!, Is.EqualTo(toasts));
        });
    }

    [Test]
    public void EachSwitchIsThePersonsOnceTheyTouchItWhateverTheVoice()
    {
        var settings = new FieldSettings(_root);
        settings.ApplyGeneral(new JsonObject
        {
            ["voiceMuted"] = false, ["wakeSound"] = false, ["noticeSounds"] = false, ["ringSound"] = false,
            ["toastSound"] = false,
        });
        bool[] offWithTheVoiceOn = [settings.WakeSound, settings.NoticeSounds, settings.RingSound, settings.ToastSound];
        settings.ApplyGeneral(new JsonObject
        {
            ["voiceMuted"] = true, ["wakeSound"] = true, ["noticeSounds"] = true, ["ringSound"] = true, ["toastSound"] = true,
        });
        bool[] onWithTheVoiceSilenced = [settings.WakeSound, settings.NoticeSounds, settings.RingSound, settings.ToastSound];

        Assert.Multiple(() =>
        {
            Assert.That(offWithTheVoiceOn, Is.All.False);
            Assert.That(onWithTheVoiceSilenced, Is.All.True);
        });
    }

    // Reparo 7 (revisión de cand-1511c): a «wakeSound» the earlier view saved, with the voice silenced, never sounded then.
    // Once, the first time this version reads the profile, it is taken as untouched (it follows the voice); with the voice
    // on it stays theirs. What they choose from then on stays theirs at every later start.
    [TestCase(true, true, false)]
    [TestCase(true, false, false)]
    [TestCase(false, true, true)]
    [TestCase(false, false, true)]
    public void AWakeSoundSavedBeforeTheSwitchesFollowsTheSilencedVoiceOnce(bool voiceMuted, bool saved, bool sounds)
    {
        var before = new JsonObject { ["voiceMuted"] = voiceMuted };
        if (saved)
        {
            before["wakeSound"] = true;
        }

        string file = before.ToJsonString();  // as the earlier version left it, without the mark
        File.WriteAllText(SettingsFile, file);

        bool updated = new FieldSettings(_root).WakeSound;
        string afterTheStart = File.ReadAllText(SettingsFile);  // segunda ronda, F: the start writes nothing
        new FieldSettings(_root).ApplyGeneral(new JsonObject { ["wakeSound"] = true });
        bool chosen = new FieldSettings(_root).WakeSound;

        Assert.Multiple(() =>
        {
            Assert.That(updated, Is.EqualTo(sounds));
            Assert.That(afterTheStart, Is.EqualTo(file));
            Assert.That(chosen, Is.True, "the person's own choice was taken as untouched again");
        });
    }

    // Segunda ronda, F: a damaged file is not overwritten at the start; nothing is written until the person changes
    // something.
    [Test]
    public void ADamagedFileIsLeftAsItIsAtTheStart()
    {
        File.WriteAllText(SettingsFile, "{\"voiceMuted\": tr");

        var settings = new FieldSettings(_root);

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(SettingsFile), Is.EqualTo("{\"voiceMuted\": tr"));
            Assert.That(settings.Unsaved, Is.False);
        });
    }

    // Segunda ronda, E: on a profile that cannot be written the update is held in memory: no «not saved» in the view and no
    // line of failure at each start; the sound still follows the silenced voice.
    [Test]
    public void AProfileThatCannotBeWrittenIsNotUnsavedAtTheStart()
    {
        File.WriteAllText(SettingsFile, """{"voiceMuted":true,"wakeSound":true}""");
        File.SetAttributes(SettingsFile, FileAttributes.ReadOnly);
        try
        {
            var settings = new FieldSettings(_root);

            Assert.Multiple(() =>
            {
                Assert.That(settings.WakeSound, Is.False);
                Assert.That(settings.Unsaved, Is.False);
                Assert.That(Directory.Exists(Path.Combine(_root, "diagnostics")), Is.False);
            });
        }
        finally
        {
            File.SetAttributes(SettingsFile, FileAttributes.Normal);
        }
    }

    // Tercera ronda: a change made by the chat (baxy.settings.set, OwnSettingsHandler) is a real change as one from the
    // view: the file keeps the mark, so reading the profile again does not take as untouched what the person just chose.
    [TestCase("on", true)]
    [TestCase("off", false)]
    public async Task AWakeSoundChosenByTheChatStaysTheirsWhenTheProfileIsReadAgain(string value, bool sounds)
    {
        File.WriteAllText(SettingsFile, """{"voiceMuted":true,"wakeSound":true}""");
        var settings = new FieldSettings(_root);  // the start writes nothing

        await new OwnSettingsHandler(_root).ExecuteAsync(new OperationInvocation("request", "mission", "invocation",
            JsonDocument.Parse($$"""{"setting":"wake_sound","value":"{{value}}"}""").RootElement.Clone()),
            CancellationToken.None);
        settings.Reload();

        Assert.Multiple(() =>
        {
            Assert.That(settings.WakeSound, Is.EqualTo(sounds));
            Assert.That(JsonNode.Parse(File.ReadAllText(SettingsFile))!["soundSwitches"]?.GetValue<bool>(), Is.True);
        });
    }

    private string SettingsFile => Path.Combine(_root, FieldSettingsStore.FileName);

    // «Sonido de alarmas y recordatorios» off: the ring goes on (its card, its words when the voice is on) with no tone,
    // and the ringer is told the tone is on, so it does not hand the ring to Windows' sounding notification instead.
    [TestCase(true, 1)]
    [TestCase(false, 0)]
    public void TheRingsToneSoundsOnlyWithItsSwitchOn(bool on, int played)
    {
        int calls = 0;
        Func<string, bool, bool> tone = RingTone.Under(() => on, (_, _) => { calls++; return true; });

        bool sounding = tone("alarm", true);

        Assert.Multiple(() =>
        {
            Assert.That(sounding, Is.True);
            Assert.That(calls, Is.EqualTo(played));
        });
    }

    // «Sonido de los avisos de Windows» off: a proposal's notification is silent (toast schema, audio silent="true").
    [TestCase(true)]
    [TestCase(false)]
    public void TheProposalsNotificationIsSilentWithItsSwitchOff(bool silent)
    {
        XElement toast = XElement.Parse(ProposalToast.Xml(silent));

        Assert.Multiple(() =>
        {
            Assert.That(toast.Element("audio")?.Attribute("silent")?.Value, Is.EqualTo(silent ? "true" : null));
            Assert.That(toast.Descendants("action").Count(), Is.EqualTo(2));
        });
    }

    // And the tray's balloon: NIIF_NOSOUND (0x10) beside NIIF_INFO (0x1) (Shell_NotifyIcon, NOTIFYICONDATA.dwInfoFlags).
    [TestCase(true, 0x11u)]
    [TestCase(false, 0x1u)]
    public void TheTraysNotificationIsSilentWithItsSwitchOff(bool silent, uint flags) =>
        Assert.That(PresenceTrayIcon.InfoFlags(silent), Is.EqualTo(flags));
}
