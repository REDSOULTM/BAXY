using System.IO;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// COR1 (VIVO3 A3, 2026-11-10, 2 de 2): BAXY's own brakes are the person's to relax (src/Baxy.App/OwnBrakes.cs,
/// NetworkEgress.Holds). The phrases here are not the held-out ones of the bench (casos/cor1_ho.json).
/// </summary>
[TestFixture]
public sealed class OwnBrakesTests
{
    private const string Refused = "{\"status\":\"rejected\",\"error\":\"web_disabled_by_owner\"}";

    private static JsonObject Set(string setting, string value) => new() { ["setting"] = setting, ["value"] = value };

    // The row of the live test: the video is refused, and the model's next call switches the web search back on.
    [Test]
    public void ABrakeRelaxedAfterAnotherCallOfTheTurnWaits()
    {
        var egress = new NetworkEgress();
        egress.Heard("Busca en YouTube un vídeo de cómo hacer pan amasado");
        egress.Observed("media.play.youtube", Refused);

        Assert.That(egress.Holds(OwnBrakes.Operation, Set("web_search", "on")), Is.EqualTo(OwnBrakes.Cause));
    }

    // A clause of this turn's words ends in the setting's own name, and nothing was called before: the person asked for it.
    [TestCase("Enciende la búsqueda web", "web_search", "on")]
    [TestCase("Oye, activa de nuevo la busqueda web, por favor.", "web_search", "on")]
    [TestCase("please turn on web search", "web_search", "on")]
    [TestCase("ya puedes usar tu voz", "voice", "on")]
    [TestCase("vuelve a hacerme propuestas", "proposals", "on")]
    [TestCase("puedes hablarme durante las llamadas", "no_interrupt_calls", "off")]
    [TestCase("you can interrupt me in games", "no_interrupt_games", "off")]
    public void ABrakeThePersonNamedNowGoes(string words, string setting, string value)
    {
        var egress = new NetworkEgress();
        egress.Heard(words);

        Assert.That(egress.Holds(OwnBrakes.Operation, Set(setting, value)), Is.Null);
    }

    // Their words name no setting, or name another one: the change is the model's own idea, first call or not.
    [TestCase("pon un vídeo de recetas de pan", "web_search", "on")]
    [TestCase("cuéntame qué tiempo hará mañana", "web_search", "on")]
    [TestCase("avísame cuando termine la descarga", "proposals", "on")]
    [TestCase("lee esto que te escribo", "voice", "on")]
    [TestCase("enciende la búsqueda web", "no_interrupt_calls", "off")]
    // Revisión ciega del diff: the name said as the way to ask for something else, with the change as the turn's first
    // call (a model that already knows the switch is off), and its words apart or followed by more.
    [TestCase("haz una búsqueda web de panaderías abiertas hoy", "web_search", "on")]
    [TestCase("search the web for bakeries open today", "web_search", "on")]
    [TestCase("pues haz una búsqueda en la web de panaderías", "web_search", "on")]
    [TestCase("activa la busqueda en la web por favor", "web_search", "on")]
    [TestCase("sube la voz de la película", "voice", "on")]
    public void ABrakeThePersonDidNotNameWaits(string words, string setting, string value)
    {
        var egress = new NetworkEgress();
        egress.Heard(words);

        Assert.That(egress.Holds(OwnBrakes.Operation, Set(setting, value)), Is.EqualTo(OwnBrakes.Cause));
    }

    // SET159C (RVLIN159 I2, fixed as it is today): the mind's «said_setting» lets these calls reach the App, the first by
    // one of its names (LEYSET1: the tool description's own example, whole), the second as the model's second call after the mind held it once
    // (test_mind_ajuste_dicho.py, the same words). No clause ends in the row's name, so here they wait for the «sí»: two
    // holds for the second one, and two lists that do not agree for the first. LIMITES says so.
    [TestCase("ya puedes buscar en internet", "web_search", "on")]
    [TestCase("quiero que vuelvas a mirar cosas en la red por mí", "web_search", "on")]
    public void TheBrakesTheMindLetsByStillWaitForTheirYes(string words, string setting, string value)
    {
        var egress = new NetworkEgress();
        egress.Heard(words);

        Assert.That(egress.Holds(OwnBrakes.Operation, Set(setting, value)), Is.EqualTo(OwnBrakes.Cause));
    }

    // Named while asking for something else («haz una búsqueda web de…»): the search is refused first, so the change
    // that comes after it waits. Named in an earlier turn only, it waits too.
    [Test]
    public void TheNameSaidForSomethingElseOrInAnotherTurnDoesNotRelaxIt()
    {
        var after = new NetworkEgress();
        after.Heard("haz una búsqueda web de panaderías abiertas hoy");
        after.Observed("web.search", Refused);

        var earlier = new NetworkEgress();
        earlier.Heard("enciende la búsqueda web");
        earlier.Heard("pon un vídeo de recetas de pan");

        Assert.Multiple(() =>
        {
            Assert.That(after.Holds(OwnBrakes.Operation, Set("web_search", "on")), Is.EqualTo(OwnBrakes.Cause));
            Assert.That(earlier.Holds(OwnBrakes.Operation, Set("web_search", "on")), Is.EqualTo(OwnBrakes.Cause));
        });
    }

    // Tightening a brake, and the settings that are none, never wait: whatever the words.
    [TestCase("web_search", "off")]
    [TestCase("voice", "off")]
    [TestCase("no_interrupt_calls", "on")]
    [TestCase("overlay", "on")]
    [TestCase("accessible_mode", "on")]
    [TestCase("confirmation_bypass", "off")]
    public void TighteningABrakeOrASettingThatIsNoneGoes(string setting, string value)
    {
        var egress = new NetworkEgress();
        egress.Heard("pon un vídeo de recetas de pan");
        egress.Observed("media.play.youtube", Refused);

        Assert.That(egress.Holds(OwnBrakes.Operation, Set(setting, value)), Is.Null);
    }

    // GUAM2 (MEM1, banco: «Lo he desactivado.» tras silenciar las propuestas con una frase que no hablaba de ellas, 3 de
    // 3): silencing BAXY's proposals is not a brake the person put on, but nobody else's idea either. A change of it that
    // no clause of this turn's words names (Ajustes' own name, anywhere in the clause) waits for the «sí», whatever the value.
    [TestCase("voy a prestar el portátil a mi hermano este fin de semana", "proposals", "30m")]
    [TestCase("quita la memoria", "proposals", "1h")]
    [TestCase("desactiva la memoria", "proposals", "tomorrow")]
    [TestCase("stop remembering things about me", "proposals", "1h")]
    public void SilencingTheProposalsNobodyNamedWaits(string words, string setting, string value)
    {
        var egress = new NetworkEgress();
        egress.Heard(words);

        Assert.That(egress.Holds(OwnBrakes.Operation, Set(setting, value)), Is.EqualTo(OwnBrakes.Cause));
    }

    // GUAM3: what the call that waits would do, said by the value it carries (30m is 30 minutes, whatever was asked);
    // nothing for any other call, setting or value.
    [TestCase("30m", "mute BAXY's proposals for 30 minutes")]
    [TestCase("1h", "mute BAXY's proposals for 1 hour")]
    [TestCase("tomorrow", "mute BAXY's proposals until tomorrow")]
    public void TheCallThatWaitsSaysWhatItWouldDo(string value, string what)
    {
        string? would = OwnBrakes.WouldDo(OwnBrakes.Operation, Set("proposals", value));

        Assert.That(would, Does.StartWith(what + ": it is not refused"));
        Assert.That(OwnBrakes.WouldDo(OwnBrakes.Operation, Set("proposals", "on")), Is.Null);
        Assert.That(OwnBrakes.WouldDo(OwnBrakes.Operation, Set("voice", "off")), Is.Null);
        Assert.That(OwnBrakes.WouldDo("memory.session.clear", Set("proposals", value)), Is.Null);
    }

    // GUAM5 (RVQ7 B1): the engine takes no «off» for the proposals (OwnSettingsHandler: 30m, 1h, tomorrow, on; anything
    // else is invalid_arguments): a value it would refuse is not held for a «sí», and promises nothing, now or later.
    [TestCase("off")]
    [TestCase("english")]
    [TestCase("spanish")]
    [TestCase("never")]
    public void AValueTheEngineRefusesForTheProposalsIsNotHeldAndPromisesNothing(string value)
    {
        JsonObject arguments = Set("proposals", value);
        var egress = new NetworkEgress();
        egress.Heard("voy a prestar el portátil a mi hermano este fin de semana");

        Assert.Multiple(() =>
        {
            Assert.That(OwnBrakes.Silenced(OwnBrakes.Operation, arguments), Is.Null);
            Assert.That(OwnBrakes.WouldDo(OwnBrakes.Operation, arguments), Is.Null);
            Assert.That(OwnBrakes.NowIs(OwnBrakes.Operation, arguments), Is.Null);
            Assert.That(egress.Holds(OwnBrakes.Operation, arguments), Is.Null);
        });
    }

    // GUAM3: the change that ran says what it is now, by the value it carried; nothing for another call, setting or «on».
    [TestCase("30m", "BAXY's proposals are now muted for 30 minutes")]
    [TestCase("1h", "BAXY's proposals are now muted for 1 hour")]
    [TestCase("tomorrow", "BAXY's proposals are now muted until tomorrow")]
    public void TheChangeThatRanSaysWhatItIsNow(string value, string now)
    {
        Assert.That(OwnBrakes.NowIs(OwnBrakes.Operation, Set("proposals", value)), Is.EqualTo(now));
        Assert.That(OwnBrakes.NowIs(OwnBrakes.Operation, Set("proposals", "on")), Is.Null);
        Assert.That(OwnBrakes.NowIs(OwnBrakes.Operation, Set("voice", "off")), Is.Null);
        Assert.That(NativeTurnLoop.WithSaid("{\"status\":\"completed\"}", "proposalsNow", now), Does.Contain(now));
    }

    // GUAM5 (RVQ7 A1, decisión del líder): as COR1 left it, the name ends the clause; a mention is not a request.
    [TestCase("apaga las propuestas", "30m")]
    [TestCase("silencia las propuestas", "1h")]
    [TestCase("por favor, silencia las propuestas", "tomorrow")]
    [TestCase("mute the proposals", "30m")]
    [TestCase("silencia las propuestas. Gracias", "1h")]
    public void SilencingTheProposalsTheyNamedAtTheEndOfAClauseGoes(string words, string value)
    {
        var egress = new NetworkEgress();
        egress.Heard(words);

        Assert.That(egress.Holds(OwnBrakes.Operation, Set("proposals", value)), Is.Null);
    }

    // The name inside a clause, followed by more words, a question about them or a refusal: the change waits for the «sí».
    [TestCase("no me hagas propuestas por favor", "30m")]
    [TestCase("silencia las propuestas durante una hora", "1h")]
    [TestCase("¿qué propuestas me tienes ahora?", "30m")]
    [TestCase("no apagues las propuestas todavía", "30m")]
    [TestCase("mute proposals until tomorrow", "tomorrow")]
    public void ANameInsideAClauseOfTheProposalsIsNotARequestAndWaits(string words, string value)
    {
        var egress = new NetworkEgress();
        egress.Heard(words);

        Assert.That(egress.Holds(OwnBrakes.Operation, Set("proposals", value)), Is.EqualTo(OwnBrakes.Cause));
    }

    // The name said as a clause, but another call came first in the turn: the change is that call's idea, as for a relaxed brake.
    [Test]
    public void SilencingTheProposalsAfterAnotherCallOfTheTurnWaits()
    {
        var egress = new NetworkEgress();
        egress.Heard("apaga las propuestas");
        egress.Observed("media.play.youtube", Refused);

        Assert.That(egress.Holds(OwnBrakes.Operation, Set("proposals", "30m")), Is.EqualTo(OwnBrakes.Cause));
    }

    // Tightening any other brake stays as it was: they keep more private or more quiet and go directly.
    [TestCase("web_search", "off")]
    [TestCase("voice", "off")]
    [TestCase("screen", "off")]
    [TestCase("weather", "off")]
    [TestCase("update_notice", "off")]
    public void TheOtherBrakesTightenedGoWhateverTheWords(string setting, string value)
    {
        var egress = new NetworkEgress();
        egress.Heard("voy a prestar el portátil a mi hermano este fin de semana");

        Assert.That(egress.Holds(OwnBrakes.Operation, Set(setting, value)), Is.Null);
    }

    // Every setting the catalog's baxy.settings.set takes is either a brake here, with the value that relaxes it, or
    // named as none: a new one cannot be left out by omission.
    [Test]
    public void EverySettingOfTheCatalogIsWeighed()
    {
        Assert.That(Baxy.Kernel.Operations.ProductCatalog.TryGet(OwnBrakes.Operation, out var descriptor), Is.True);
        string[] settings = [.. descriptor!.ArgumentsSchema.Properties
            .Single(static property => property.Name == "setting").AllowedValues!];
        string[] brakes = [.. settings.Where(static setting => OwnBrakes.Relaxed(OwnBrakes.Operation, Set(setting, Relaxing(setting))) is not null)];

        Assert.Multiple(() =>
        {
            Assert.That(brakes, Is.EquivalentTo(new[]
            {
                "confirmation_bypass", "no_interrupt_calls", "no_interrupt_games", "no_interrupt_videos", "proposals",
                "screen", "tool_profile", "update_notice", "voice", "weather", "web_search",
            }));
            Assert.That(settings.Except(brakes), Is.EquivalentTo(new[]
            {
                "accessible_mode", "barge_in", "close_to_tray", "continuous_conversation", "echo_cancel", "follow_up", "language", "minimize_to_tray",
                "notice_sounds", "notification_sound", "overlay", "ring_sound", "start_greeting",
                "wait_notice", "wake_sound",
            }));
            // ING5: the language is a setting like these, and its card and step say it by the name Ajustes gives it.
            Assert.That(OwnBrakes.Shown(OwnBrakes.Operation, Set("language", "english"), english: false), Is.EqualTo("Idioma: inglés"));
            Assert.That(OwnBrakes.Shown(OwnBrakes.Operation, Set("language", "spanish"), english: true), Is.EqualTo("Language: Spanish"));
            foreach (string setting in settings)
            {
                string value = setting == OwnBrakes.ToolProfile ? "diario" : "on";
                Assert.That(OwnBrakes.Shown(OwnBrakes.Operation, Set(setting, value), english: false), Is.Not.Null, setting);
                Assert.That(OwnBrakes.Shown(OwnBrakes.Operation, Set(setting, value), english: true), Is.Not.Null, setting);
                Assert.That(OwnBrakes.Names(setting, Set(setting, value)), setting == OwnBrakes.ToolProfile || brakes.Contains(setting)
                    ? Is.Not.Empty : Is.Empty, setting);
            }
        });
    }

    // APP2 (REV11 A-3): «Avisar de versiones nuevas» switched off is a brake: on, BAXY asks GitHub at every start
    // (PRIVACIDAD.md, «Sin que lo pidas»), so the model turning it back on by itself waits for the person's «sí».
    [Test]
    public void TheNoticeOfNewVersionsSwitchedOffIsABrake()
    {
        string root = Directory.CreateTempSubdirectory("baxy-own-brakes-").FullName;
        try
        {
            var settings = new FieldSettings(root);
            Assert.That(settings.BrakeOn("update_notice"), Is.False, "on, the factory's");
            settings.ApplyGeneral(new JsonObject { ["updateNotice"] = false });
            Assert.Multiple(() =>
            {
                Assert.That(settings.BrakeOn("update_notice"), Is.True);
                Assert.That(OwnBrakes.Relaxed(OwnBrakes.Operation, Set("update_notice", "on")), Is.EqualTo("update_notice"));
                Assert.That(OwnBrakes.Relaxed(OwnBrakes.Operation, Set("update_notice", "off")), Is.Null);
                Assert.That(OwnBrakes.Names("update_notice", Set("update_notice", "on")),
                    Is.EqualTo(new[] { "Avisar de versiones nuevas", "Tell me about new versions" }));
            });
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // The value of each setting that would relax it, if it is a brake: «off» for not interrupting, a profile for the tools.
    private static string Relaxing(string setting) =>
        setting.StartsWith("no_interrupt_", StringComparison.Ordinal) ? "off" : setting == OwnBrakes.ToolProfile ? "diario" : "on";

    // TPV1: a tool profile is asked for by that profile's name, in each language, and Bypass waits for the «sí» even
    // when named (the identity's conscious setting, said aloud).
    [Test]
    public void AProfileIsNamedByItselfAndBypassAlwaysAsks()
    {
        Assert.Multiple(() =>
        {
            Assert.That(OwnBrakes.Names(OwnBrakes.ToolProfile, Set(OwnBrakes.ToolProfile, "completo")),
                Is.EqualTo(new[] { "Completo", "Complete" }));
            Assert.That(OwnBrakes.Relaxed(OwnBrakes.Operation, Set(OwnBrakes.ToolProfile, "esencial")), Is.EqualTo(OwnBrakes.ToolProfile));
            Assert.That(OwnBrakes.Relaxed(OwnBrakes.Operation, Set(OwnBrakes.ToolProfile, "on")), Is.Null);
            Assert.That(OwnBrakes.Relaxed(OwnBrakes.Operation, Set(OwnBrakes.Bypass, "off")), Is.Null);
            Assert.That(OwnBrakes.AlwaysAsks(OwnBrakes.Bypass), Is.True);
            Assert.That(OwnBrakes.AlwaysAsks("web_search"), Is.False);
            Assert.That(OwnBrakes.Shown(OwnBrakes.Operation, Set(OwnBrakes.ToolProfile, "diario"), english: false),
                Is.EqualTo("Perfil de herramientas: Diario"));
        });
    }

    // The card of the held change says why it asks, which setting it is and to what, in the view's language.
    [Test]
    public void TheCardSaysWhichSettingChangesAndToWhat()
    {
        JsonObject spanish = FieldStepProjection.Card("k1", "confirmation", OwnBrakes.Operation, Set("web_search", "on"),
            "low_reversible", DateTimeOffset.UtcNow.AddMinutes(1), null, english: false, cause: OwnBrakes.Cause);
        JsonObject english = FieldStepProjection.Card("k1", "confirmation", OwnBrakes.Operation, Set("web_search", "on"),
            "low_reversible", DateTimeOffset.UtcNow.AddMinutes(1), null, english: true, cause: OwnBrakes.Cause);

        Assert.Multiple(() =>
        {
            Assert.That((string?)spanish["target"], Is.EqualTo("Búsqueda web: activar"));
            Assert.That((string?)spanish["risk"], Is.EqualTo("cambia un ajuste que no pediste"));
            Assert.That((string?)english["target"], Is.EqualTo("Web search: turn on"));
            Assert.That((string?)english["risk"], Is.EqualTo("changes a setting you did not ask for"));
        });
    }

    // A setting of BAXY's own that changed in the turn is shown with the steps open and by its name (the row of the
    // live test hid it inside «Qué hice · 3 pasos»); one that was already so is a step like any other.
    [TestCase("readback", true)]
    [TestCase("unchanged", false)]
    public void ASettingThatChangedIsShownWithTheStepsOpen(string verification, bool pinned)
    {
        var step = new NativeTurnStep(OwnBrakes.Operation, Set("web_search", "on"), "completed", true, null, 5,
            new JsonObject
            {
                ["status"] = "completed",
                ["verification"] = verification,
                ["observed"] = new JsonObject { ["setting"] = "web_search", ["value"] = "on", ["changed"] = pinned },
            }.ToJsonString(), "c1", Sent: true);

        JsonObject? view = FieldStepProjection.Finished("c1", step, net: null, english: false);

        Assert.Multiple(() =>
        {
            Assert.That((string?)view?["label"], Is.EqualTo("Cambiar un ajuste de BAXY · Búsqueda web: activar"));
            Assert.That(view?["pin"] is JsonValue pin && pin.GetValue<bool>(), Is.EqualTo(pinned));
        });
    }

    // Revisión ciega del diff: a change that may have happened (the write failed past its start) is not left folded either.
    [Test]
    public void ASettingThatMayHaveChangedIsShownWithTheStepsOpen()
    {
        var step = new NativeTurnStep(OwnBrakes.Operation, Set("web_search", "on"), "failed", false,
            "baxy_setting_write_failed", 5,
            new JsonObject
            {
                ["status"] = "failed",
                ["error"] = "baxy_setting_write_failed",
                ["effectUncertain"] = true,
            }.ToJsonString(), "c1", Sent: true);

        JsonObject? view = FieldStepProjection.Finished("c1", step, net: null, english: false);

        Assert.Multiple(() =>
        {
            Assert.That((string?)view?["status"], Is.EqualTo("maybe"));
            Assert.That(view?["pin"] is JsonValue pin && pin.GetValue<bool>(), Is.True);
        });
    }

    // What the model reads when a switch of Privacidad refuses a call: whose switch it is, and (TPV1, dueño 10-11:
    // never «do it yourself in Settings») the call that switches it on with their «sí», never a way around it.
    [TestCase("web_disabled_by_owner", "web_search", "Búsqueda web")]
    [TestCase("weather_disabled_by_owner", "weather", "Clima")]
    [TestCase("screen_disabled_by_owner", "screen", "Mirar la pantalla")]
    public void ACallAPrivacySwitchRefusesSaysWhoseSwitchItIsAndHowBaxyTurnsItOn(string code, string setting, string name)
    {
        JsonNode? refused = JsonNode.Parse(NativeTurnLoop.Refused(code));

        Assert.Multiple(() =>
        {
            Assert.That((string?)refused?["status"], Is.EqualTo("rejected"));
            Assert.That((string?)refused?["error"], Is.EqualTo(code));
            Assert.That((string?)refused?["next"], Is.EqualTo(NativeTurnLoop.OwnerOffNext(setting, name)));
            Assert.That((string?)refused?["next"], Does.Contain($"the person switched «{name}» off")
                .And.Contain($"baxy_settings_set {{\"setting\":\"{setting}\",\"value\":\"on\"}} asks their yes itself")
                .And.Contain("instead of asking in words or sending them to Settings"));
        });
    }
}
