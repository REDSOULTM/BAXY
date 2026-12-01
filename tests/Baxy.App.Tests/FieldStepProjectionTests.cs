using System.Text.Json.Nodes;
using Baxy.Contracts;
using Baxy.Kernel.Operations;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// The step chip the view shows for a call (FieldStepProjection.Finished): its status and first words follow the typed
/// facts of the call's result, never more than they say. «Verificado» is only for an effect read back.
/// </summary>
[TestFixture]
public sealed class FieldStepProjectionTests
{
    private const string Operation = "app.open";

    [TestCase(OperationVisibleFacts.VerificationReadback, "ok", "Verificado")]
    [TestCase(OperationVisibleFacts.VerificationUnchanged, "same", "Ya estaba así")]
    [TestCase(OperationVisibleFacts.VerificationDeliveredOnly, "sent", "Enviado, sin comprobar")]
    [TestCase(OperationVisibleFacts.VerificationOutputOnly, "read", "Leído")]
    public void ACompletedCallIsShownAsItWasVerified(string verification, string status, string said)
    {
        JsonObject view = Finished(OperationStatuses.Completed, verified: true,
            new JsonObject { ["status"] = "completed", ["verification"] = verification });

        Assert.Multiple(() =>
        {
            Assert.That((string?)view["status"], Is.EqualTo(status));
            Assert.That((string?)view["obs"], Is.EqualTo(said));
        });
    }

    // SPOT3: a search whose now-playing holds none of its words is no «Verificado»: the doubtful chip, saying that.
    [Test]
    public void ASearchWhoseNowPlayingHoldsNoWordOfItIsTheDoubtfulChip()
    {
        JsonObject view = Finished(OperationStatuses.Completed, verified: true, new JsonObject
        {
            ["status"] = "completed",
            ["verification"] = OperationVisibleFacts.VerificationQueryWordsNone,
            ["observed"] = new JsonObject { ["queryWordsInNowPlaying"] = "none", ["observedNowPlaying"] = "a" },
        });

        Assert.Multiple(() =>
        {
            Assert.That((string?)view["status"], Is.EqualTo("doubt"));
            Assert.That((string?)view["reason"], Is.EqualTo("Lo que suena no lleva las palabras de lo buscado"));
            Assert.That((string?)view["obs"], Does.StartWith("Lo que suena no lleva las palabras de lo buscado"));
            Assert.That((string?)view["obs"], Does.Not.Contain("Verificado"));
        });
    }

    // SPOT4: the mind reads this call as «completado y verificado» (today's line, so the model sees what it sees today);
    // the card is where the data is said, in both languages: never «Verificado» / «Verified» for it, and no field of the
    // chip (status, first words, reason, observations) carries the word.
    [TestCase(false, "Lo que suena no lleva las palabras de lo buscado")]
    [TestCase(true, "What is playing holds none of the words asked for")]
    public void ASearchWhoseNowPlayingHoldsNoWordOfItIsNeverVerifiedOnTheCard(bool english, string said)
    {
        JsonObject view = Finished(OperationStatuses.Completed, verified: true, new JsonObject
        {
            ["status"] = "completed",
            ["verification"] = OperationVisibleFacts.VerificationQueryWordsNone,
            ["observed"] = new JsonObject
            {
                ["query"] = "q", ["beforeNowPlaying"] = "b", ["observedNowPlaying"] = "a", ["queryWordsInNowPlaying"] = "none",
                ["playbackStatus"] = "playing",
            },
        }, english: english, operation: "media.play.query");

        string shown = view.ToJsonString();
        Assert.Multiple(() =>
        {
            Assert.That((string?)view["status"], Is.EqualTo("doubt"), "the playback was seen: «may have run» would be less than is known");
            Assert.That((string?)view["reason"], Is.EqualTo(said));
            Assert.That((string?)view["obs"], Does.StartWith(said));
            Assert.That(shown, Does.Not.Contain("Verificado").And.Not.Contain("Verified"));
        });
    }

    [Test]
    public void TheObservedFactsFollowTheVerificationAndNeverRepeatIt()
    {
        JsonObject view = Finished(OperationStatuses.Completed, verified: true, new JsonObject
        {
            ["status"] = "completed",
            ["verification"] = OperationVisibleFacts.VerificationUnchanged,
            ["level"] = 40,
        });

        Assert.That((string?)view["obs"], Is.EqualTo("Ya estaba así · level: 40"));
    }

    // LIC2 (2026-11-08): the services whose results BAXY shows ask to be credited there: DuckDuckGo's partnerships page
    // («Please give us attribution where it makes sense», duckduckgo.com/duckduckgo-help-pages/company/partnerships),
    // OpenStreetMap («credit OpenStreetMap and its contributors», openstreetmap.org/copyright) and Wikipedia's CC BY-SA.
    // The source that answered is said first on the chip, before the facts that would push it out of the four shown.
    [TestCase(false, "Leído · Fuente: DuckDuckGo · source: web · query: clima · region: CL")]
    [TestCase(true, "Read · Source: DuckDuckGo · source: web · query: clima · region: CL")]
    public void TheSourceThatAnsweredIsCreditedFirst(bool english, string obs)
    {
        JsonObject view = Finished(OperationStatuses.Completed, verified: true, new JsonObject
        {
            ["status"] = "completed",
            ["verification"] = OperationVisibleFacts.VerificationOutputOnly,
            ["source"] = "web",
            ["query"] = "clima",
            ["region"] = "CL",
            ["resultCount"] = 5,
            ["answeredBy"] = "DuckDuckGo",
        }, english: english);

        Assert.That((string?)view["obs"], Is.EqualTo(obs));
    }

    // SaidFolders' note is for the model, in its words: the chip says what was observed only.
    [Test]
    public void TheNoteForTheModelOfAFolderThePersonNamedIsNotAFactOfTheChip()
    {
        JsonObject view = Finished(OperationStatuses.Completed, verified: true, new JsonObject
        {
            ["status"] = "completed",
            ["verification"] = OperationVisibleFacts.VerificationOutputOnly,
            ["saidFolder"] = "the person named «proyecto» (C:\\x\\proyecto): this call looked in C:\\x\\proyecto",
            ["count"] = 2,
        });

        Assert.That((string?)view["obs"], Is.EqualTo("Leído · count: 2"));
    }

    // VIVO6 T13: the chip said «Verificado» of a reminder set for 19:55 every day and the person had asked for 10:00 on
    // Mondays; when it rings and how often are in what the task read back («observed»), and the chip says them.
    [Test]
    public void AReminderStepShowsWhenItRingsAndHowOften()
    {
        JsonObject view = Finished(OperationStatuses.Completed, verified: true, new JsonObject
        {
            ["status"] = "completed",
            ["verification"] = OperationVisibleFacts.VerificationReadback,
            ["observed"] = new JsonObject
            {
                ["kind"] = "reminder",
                ["title"] = "Revisar facturas",
                ["dueLocal"] = "2026-11-20 19:55",
                ["scheduledFor"] = "today",
                ["recurrence"] = "daily",
            },
        }, operation: "schedule.alarms");

        Assert.Multiple(() =>
        {
            Assert.That((string?)view["status"], Is.EqualTo("ok"));
            Assert.That((string?)view["obs"], Is.EqualTo("Verificado · dueLocal: 2026-11-20 19:55 · recurrence: daily"));
        });
    }

    [Test]
    public void AReminderWithoutRepetitionShowsOnlyWhenItRings()
    {
        JsonObject view = Finished(OperationStatuses.Completed, verified: true, new JsonObject
        {
            ["status"] = "completed",
            ["verification"] = OperationVisibleFacts.VerificationReadback,
            ["observed"] = new JsonObject { ["dueLocal"] = "2026-11-20 20:30" },
        }, operation: "schedule.alarms");

        Assert.That((string?)view["obs"], Is.EqualTo("Verificado · dueLocal: 2026-11-20 20:30"));
    }

    [Test]
    public void TheTimeOfAnotherOperationsObservationIsNotLiftedToTheChip()
    {
        JsonObject view = Finished(OperationStatuses.Completed, verified: true, new JsonObject
        {
            ["status"] = "completed",
            ["verification"] = OperationVisibleFacts.VerificationReadback,
            ["observed"] = new JsonObject { ["dueLocal"] = "2026-11-20 20:30", ["recurrence"] = "daily" },
        });

        Assert.That((string?)view["obs"], Is.EqualTo("Verificado"));
    }

    [TestCase(OperationVisibleFacts.VerificationNone)]
    [TestCase(null)]
    public void ACompletionWithoutAVerificationIsNotSaidVerified(string? verification)
    {
        var facts = new JsonObject { ["status"] = "completed", ["error"] = "result_unreadable" };
        if (verification is not null)
        {
            facts["verification"] = verification;
        }

        JsonObject view = Finished(OperationStatuses.Completed, verified: true, facts);

        Assert.Multiple(() =>
        {
            Assert.That((string?)view["status"], Is.EqualTo("maybe"));
            Assert.That((string?)view["reason"], Is.EqualTo("Terminó, pero no se pudo verificar"));
            Assert.That(view["obs"], Is.Null);
        });
    }

    [Test]
    public void AVerifiedCompletionWhoseEffectIsUncertainMayHaveRun()
    {
        JsonObject view = Finished(OperationStatuses.Completed, verified: true, new JsonObject
        {
            ["status"] = "completed",
            ["verification"] = OperationVisibleFacts.VerificationReadback,
            ["effectUncertain"] = true,
        });

        Assert.That((string?)view["status"], Is.EqualTo("maybe"));
    }

    // H9: a provider that threw is answered by the core with operation_unexpected_failure (CoreRequest), said as such.
    [TestCase("engine_no_answer", "El motor no respondió a tiempo: puede haber corrido")]
    [TestCase("operation_unexpected_failure", "Falló de forma inesperada: puede haber corrido")]
    public void AFailureWhoseEffectMayHaveHappenedIsNotAFailureNorDone(string code, string reason)
    {
        JsonObject view = Finished(OperationStatuses.Failed, verified: false, new JsonObject
        {
            ["status"] = "failed",
            ["error"] = code,
            ["effectUncertain"] = true,
        });

        Assert.Multiple(() =>
        {
            Assert.That((string?)view["status"], Is.EqualTo("maybe"));
            Assert.That((string?)view["reason"], Is.EqualTo(reason));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AResultReplayedFromTheJournalIsNotSaidDoneNow(bool memory)
    {
        var facts = new JsonObject
        {
            ["status"] = "completed",
            ["verification"] = OperationVisibleFacts.VerificationReadback,
        };
        if (memory)
        {
            facts["observed"] = new JsonObject { ["saved"] = true, ["replayed"] = true };
        }
        else
        {
            facts["replayed"] = "this is the recorded result of the same call made earlier; it did not run again now";
        }

        JsonObject view = Finished(OperationStatuses.Completed, verified: true, facts);

        Assert.Multiple(() =>
        {
            Assert.That((string?)view["status"], Is.EqualTo("skip"));
            Assert.That((string?)view["reason"], Is.EqualTo("No se repitió: ya había corrido antes"));
        });
    }

    [Test]
    public void ARetryableCallWhoseEffectDidNotHappenDidNotComplete()
    {
        JsonObject view = Finished(OperationStatuses.Pending, verified: false,
            new JsonObject { ["status"] = "pending", ["error"] = "provider_busy" });

        Assert.Multiple(() =>
        {
            Assert.That((string?)view["status"], Is.EqualTo("fail"));
            Assert.That((string?)view["reason"], Is.EqualTo("No se completó, se puede reintentar · provider_busy"));
        });
    }

    [Test]
    public void ARetryableCallWhoseEffectMayHaveHappenedMayHaveRun()
    {
        JsonObject view = Finished(OperationStatuses.Pending, verified: false,
            new JsonObject { ["status"] = "pending", ["error"] = "provider_busy", ["effectUncertain"] = true });

        Assert.That((string?)view["status"], Is.EqualTo("maybe"));
    }

    [TestCase(OperationStatuses.Rejected, "unknown_operation", "skip", "No se ejecutó: esa acción no existe")]
    // RVW16 B1 (same mould): the channel and the application are compared by their form too (an alias the alias data do
    // not know, a name the ear wrote otherwise), and only with what was said now and just before: neither says more.
    [TestCase(OperationStatuses.Rejected, "channel_not_said", "skip", "No se ejecutó: no encontré ese canal en lo que dijiste ahora ni justo antes")]
    [TestCase(OperationStatuses.Rejected, "application_not_said", "skip", "No se ejecutó: no encontré esa aplicación en lo que dijiste ahora ni justo antes")]
    // RVW15 (6): NAV159's refusal says in words that the site was not found in what the person said, never its code.
    // RVW16 B1: only the form of the site's name is compared, so it never says they did not name it («güiquipedia»).
    [TestCase(OperationStatuses.Rejected, "site_not_said", "skip", "No se ejecutó: no encontré ese sitio en lo que dijiste")]
    [TestCase(OperationStatuses.Failed, "provider_failed", "fail", "Falló · provider_failed")]
    public void ACallThatDidNotCompleteSaysHowItEnded(string status, string error, string shown, string reason)
    {
        JsonObject view = Finished(status, verified: false, new JsonObject { ["status"] = status, ["error"] = error });

        Assert.Multiple(() =>
        {
            Assert.That((string?)view["status"], Is.EqualTo(shown));
            Assert.That((string?)view["reason"], Is.EqualTo(reason));
        });
    }

    [TestCase("channel_not_said", "Not run: I didn't find that channel in what you said now or just before")]
    [TestCase("application_not_said", "Not run: I didn't find that app in what you said now or just before")]
    public void AChannelOrAnApplicationNotFoundInTheirWordsSaysSoInEnglish(string error, string reason)
    {
        JsonObject view = Finished(OperationStatuses.Rejected, verified: false,
            new JsonObject { ["status"] = OperationStatuses.Rejected, ["error"] = error }, english: true);

        Assert.That((string?)view["reason"], Is.EqualTo(reason));
    }

    [Test]
    public void ANavigationToASiteNobodyNamedSaysSoInEnglishToo()
    {
        JsonObject view = Finished(OperationStatuses.Rejected, verified: false,
            new JsonObject { ["status"] = OperationStatuses.Rejected, ["error"] = "site_not_said" }, english: true);

        Assert.That((string?)view["reason"], Is.EqualTo("Not run: I didn't find that site in what you said"));
    }

    // VIS3 (VIVO6 fila 4): «Actualízate» on the latest version was «✕ No pude · Falló · baxy_update_already_latest». A call
    // that found nothing to do is said in plain words, never as a failure nor with its code.
    [TestCase("baxy_update_already_latest", false, "same", "obs", "Ya tienes la última versión (1.3.2)")]
    [TestCase("baxy_update_already_latest", true, "same", "obs", "You have the latest version (1.3.2)")]
    [TestCase("volume_already_at_maximum", false, "same", "obs", "Ya estaba al máximo")]
    [TestCase("visible_control_already_open", true, "same", "obs", "It was already expanded")]
    [TestCase("volume_already_at_maximum_muted", false, "skip", "reason", "No se subió: ya estaba al máximo, pero silenciado")]
    [TestCase("process_not_running", false, "skip", "reason", "No se cerró nada: no había ningún proceso llamado así")]
    public void ACallThatFoundNothingToDoIsNotAFailure(string error, bool english, string shown, string field, string said)
    {
        JsonObject view = Finished(OperationStatuses.Failed, verified: false, new JsonObject
        {
            ["status"] = "failed",
            ["error"] = error,
            ["observed"] = new JsonObject { ["installed"] = "1.3.2", ["latest"] = "1.3.2", ["newer"] = false },
        }, english: english);

        Assert.Multiple(() =>
        {
            Assert.That((string?)view["status"], Is.EqualTo(shown));
            Assert.That((string?)view[field], Is.EqualTo(said));
            Assert.That(view.ToJsonString(), Does.Not.Contain(error));
        });
    }

    [Test]
    public void TheLatestVersionWithNoVersionReadSaysNoNumber() =>
        Assert.That((string?)Finished(OperationStatuses.Failed, verified: false,
            new JsonObject { ["status"] = "failed", ["error"] = "baxy_update_already_latest" })["obs"],
            Is.EqualTo("Ya tienes la última versión"));

    // APPB9C: a call the person said «no» to on its card is no step either (the card says nothing was done).
    [TestCase(OperationStatuses.Completed, "{\"status\":\"needs_confirmation\"}")]
    [TestCase("cancelled", "{\"status\":\"cancelled\",\"error\":\"declined_by_person\"}")]
    public void ACallWaitingForThePersonIsNotAStep(string status, string observation)
    {
        var step = new NativeTurnStep(Operation, new JsonObject(), status, false, null, 5, observation, "c1");

        Assert.That(FieldStepProjection.Finished("c1", step, net: null, english: false), Is.Null);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void TheCardSaysWhetherAnEarlierAttemptMayHaveRun(bool effectStarted)
    {
        JsonObject card = FieldStepProjection.Card("k1", "confirm", "system.recyclebin.empty", new JsonObject(),
            "recoverable_delete", DateTimeOffset.UtcNow.AddMinutes(2), context: null, english: false, effectStarted);

        Assert.That((bool?)card["effectStarted"], Is.EqualTo(effectStarted));
    }

    // REM7 (REV15 D-4, REV14 B-E4): a memory call held off said «con tu sí se enciende sólo esta» while the «sí» turns on
    // the memory with its tools and saves; and (D-2) the card showed «Guardar en memoria» and nothing of what. It says what
    // the «sí» does, and the datum it saves: a private one only by what it is.
    [TestCase(NativeTurnLoop.MemoryOffHeldCause, "nombre del perro: Chispo", "se guarda este dato")]
    [TestCase(NativeTurnLoop.MemorySecretHeldCause, "clave del candado", "dato privado")]
    [TestCase(NativeTurnLoop.MemorySwitchHeldCause, null, "no se guarda nada")]
    public void AHeldMemoryCardSaysWhatTheYesDoesAndTheDatum(string cause, string? datum, string says)
    {
        JsonObject card = FieldStepProjection.Card("k1", "confirm", "memory.save", new JsonObject(),
            OperationRisks.LowReversible, DateTimeOffset.UtcNow.AddMinutes(2), context: null, english: false, cause: cause,
            shown: datum);
        JsonObject english = FieldStepProjection.Card("k1", "confirm", "memory.save", new JsonObject(),
            OperationRisks.LowReversible, DateTimeOffset.UtcNow.AddMinutes(2), context: null, english: true, cause: cause,
            shown: datum);

        Assert.Multiple(() =>
        {
            Assert.That((string?)card["risk"], Does.Contain(says).And.Not.Contain("sólo esta"));
            Assert.That((string?)card["risk"], Does.Contain("memoria"));
            Assert.That((string?)english["risk"], Does.Not.Contain("just this one").And.Contain("memory"));
            Assert.That((string?)card["target"], Is.EqualTo(datum ?? string.Empty));
        });
    }

    // REM8 (REV16 M-4): with the memory on and only the profile holding the call, the card said «la memoria está apagada».
    // It says what holds it: the switch and the profile, the profile alone, or the switch alone.
    [TestCase(NativeTurnLoop.MemoryOffHeldCause, "la memoria está apagada; con tu sí se enciende la memoria, con sus herramientas, y se guarda este dato")]
    [TestCase(NativeTurnLoop.MemoryOffHeldCause + NativeTurnLoop.MemoryOnHeld, "la memoria está encendida, pero sus herramientas están apagadas en tu perfil; con tu sí se encienden y se guarda este dato")]
    [TestCase(NativeTurnLoop.MemorySwitchHeldCause + NativeTurnLoop.MemoryOnHeld, "la memoria está encendida, pero sus herramientas están apagadas en tu perfil; con tu sí se encienden y no se guarda nada")]
    [TestCase(NativeTurnLoop.MemoryOffHeldCause + NativeTurnLoop.MemoryInProfileHeld, "la memoria está apagada; con tu sí se enciende la memoria y se guarda este dato")]
    public void AHeldMemoryCardSaysWhatHoldsIt(string cause, string says)
    {
        JsonObject card = FieldStepProjection.Card("k1", "confirm", "memory.save", new JsonObject(),
            OperationRisks.LowReversible, DateTimeOffset.UtcNow.AddMinutes(2), context: null, english: false, cause: cause);
        JsonObject english = FieldStepProjection.Card("k1", "confirm", "memory.save", new JsonObject(),
            OperationRisks.LowReversible, DateTimeOffset.UtcNow.AddMinutes(2), context: null, english: true, cause: cause);

        Assert.Multiple(() =>
        {
            Assert.That((string?)card["risk"], Is.EqualTo(says));
            Assert.That((string?)english["risk"], cause.EndsWith(NativeTurnLoop.MemoryOnHeld, StringComparison.Ordinal)
                ? Does.StartWith("memory is on") : Does.StartWith("memory is off"));
        });
    }

    // A game the person did not name waits for their «sí» (NetworkEgress, game_title_not_said): its card names the game.
    [Test]
    public void TheCardOfAGameNamesTheGameNotItsStoreId()
    {
        var arguments = new JsonObject { ["appId"] = "252950", ["title"] = "Rocket League" };
        JsonObject card = FieldStepProjection.Card("k1", "confirm", "game.launch", arguments, OperationRisks.LowReversible,
            DateTimeOffset.UtcNow.AddMinutes(2), context: null, english: false);

        Assert.Multiple(() =>
        {
            Assert.That((string?)card["target"], Is.EqualTo("Rocket League"));
            Assert.That(FieldStepProjection.Label("game.launch", arguments), Does.EndWith("· Rocket League"));
            Assert.That(FieldStepProjection.Target(new JsonObject { ["appId"] = "Calculadora" }), Is.EqualTo("Calculadora"));
            // RUT4: the sound device a call names is what it is about.
            Assert.That(FieldStepProjection.Target(new JsonObject { ["device"] = "Nimbo", ["kind"] = "output" }), Is.EqualTo("Nimbo"));
        });
    }

    // MSGV2 (MSG159L V2, HELD7 D01): the card of a message showed its text cut at 47 characters and «…», and neither who
    // it goes to nor by which app: the person said «sí» to a text they had not seen (invariant 4: the confirmation is
    // bound to the exact invocation). The card of every call that sends words to someone shows those words whole, as
    // they go, and where they go.
    private const string LongText = "Llego a las ocho y cuarto, el metro va lentísimo hoy y no hay manera de que avance; "
        + "guárdame sitio, que voy corriendo ya";

    [TestCase("message.send", """{"channel":"whatsapp","recipient":"Lucía Prado"}""", false, "Para Lucía Prado · por WhatsApp")]
    [TestCase("message.send", """{"channel":"discord","recipient":"Lucía Prado"}""", true, "To Lucía Prado · on Discord")]
    // message.send.test goes to the owner's test destination, never to the one named (ProductCatalog): the card says so.
    [TestCase("message.send.test", """{"channel":"whatsapp","requestedRecipient":"Lucía Prado"}""", false,
        "A tu destino de prueba de WhatsApp, no a «Lucía Prado»")]
    [TestCase("message.send.test", """{"channel":"email","requestedRecipient":"Lucía Prado"}""", true,
        "To your test mailbox, not to «Lucía Prado»")]
    [TestCase("email.send", """{"to":"lucia@example.com","subject":"Retraso"}""", false, "Para lucia@example.com · por correo")]
    // RVMSGV2 / FIXW13 (RVW13 §3): Outlook's reply is bound to the mail it answers (MicrosoftAccountAdapter); whether that
    // mail goes quoted below is Outlook's setting, which the code does not know: the card does not say it.
    [TestCase("email.latest.reply", """{"expectedMessageId":"m-1"}""", false,
        "A quien envió el último correo, como respuesta a ese correo")]
    [TestCase("email.latest.reply", """{"expectedMessageId":"m-1"}""", true,
        "To whoever sent the latest email, as a reply to that email")]
    public void TheCardOfAMessageShowsItsWholeTextAndWhereItGoes(string operation, string given, bool english, string target)
    {
        Assert.That(LongText, Has.Length.EqualTo(120));
        JsonObject arguments = JsonNode.Parse(given)!.AsObject();
        arguments["text"] = LongText;
        Assert.That(ProductCatalog.TryGet(operation, out ProductOperationDescriptor? descriptor), Is.True);

        JsonObject card = FieldStepProjection.Card("k1", "confirm", operation, arguments, descriptor!.Risk,
            DateTimeOffset.UtcNow.AddMinutes(2), context: null, english);

        Assert.Multiple(() =>
        {
            Assert.That((string?)card["text"], Is.EqualTo(LongText), "the words that go, whole");
            Assert.That((string?)card["target"], Is.EqualTo(target), "who and by which app, never the text cut");
        });
    }

    // RVMSGV2: an email's card says the subject that goes, as the provider makes it (MailSubject): the one given, or its
    // text's first line, cut to 75 characters and «…» past 78. The test mail's, from the start of its text.
    private const string Subject75 = "Llego a las ocho y cuarto, el metro va lentísimo hoy y no hay manera de que";

    [TestCase("email.send", """{"subject":" Retraso "}""", LongText, false, "Asunto: «Retraso»")]
    [TestCase("email.send", "{}", LongText, false, "Asunto (su primera línea): «" + Subject75 + "…»")]
    [TestCase("email.send", """{"subject":null}""", "Hola Lucía\nllego tarde", true, "Subject (its first line): «Hola Lucía»")]
    [TestCase("message.send.test", """{"channel":"email","requestedRecipient":"Lucía"}""", LongText, false,
        "Asunto (el comienzo del texto): «" + Subject75 + "…»")]
    public void TheCardOfAnEmailSaysTheSubjectThatGoes(string operation, string given, string text, bool english, string subject)
    {
        JsonObject arguments = JsonNode.Parse(given)!.AsObject();
        arguments["to"] = "lucia@example.com";
        arguments["text"] = text;

        JsonObject card = FieldStepProjection.Card("k1", "confirm", operation, arguments, OperationRisks.ExternalCommunication,
            DateTimeOffset.UtcNow.AddMinutes(2), context: null, english);

        Assert.That((string?)card["subject"], Is.EqualTo(subject));
    }

    // Text is the words as they go: never trimmed, its lines kept. A card of another call has no text of its own.
    [Test]
    public void TheCardsTextIsTheWordsAsTheyGoAndOnlyForWhatSendsThem()
    {
        const string Lines = "  Hola:\n\nllego tarde.\n";
        JsonObject message = FieldStepProjection.Card("k1", "confirm", "message.send",
            new JsonObject { ["channel"] = "whatsapp", ["recipient"] = "Lucía", ["text"] = Lines },
            OperationRisks.ExternalCommunication, DateTimeOffset.UtcNow.AddMinutes(2), context: null, english: false);
        JsonObject other = FieldStepProjection.Card("k1", "confirm", "input.text.type",
            new JsonObject { ["text"] = LongText }, OperationRisks.LowReversible, DateTimeOffset.UtcNow.AddMinutes(2),
            context: null, english: false);

        Assert.Multiple(() =>
        {
            Assert.That((string?)message["text"], Is.EqualTo(Lines));
            Assert.That(message.ContainsKey("subject"), Is.False);
            Assert.That(other.ContainsKey("text"), Is.False);
            Assert.That((string?)other["target"], Does.EndWith("…").And.Length.EqualTo(48), "as before");
        });
    }

    // What the overlay and the Windows notification say of it: as much of the text as fits, and, when it is cut, that it
    // is and where it is whole, said first (RVMSGV2: Windows shows a notification's first lines only).
    [TestCase(false, 400, false)]
    [TestCase(false, 60, true)]
    [TestCase(true, 60, true)]
    public void TheShortFormOfAMessageSaysFirstWhenItsTextIsCut(bool english, int maximum, bool cut)
    {
        var arguments = new JsonObject { ["channel"] = "whatsapp", ["recipient"] = "Lucía", ["text"] = LongText };

        string said = FieldStepProjection.Outgoing("message.send", arguments, english, maximum)!;

        string to = english ? "To Lucía · on WhatsApp: «" : "Para Lucía · por WhatsApp: «";
        Assert.Multiple(() =>
        {
            Assert.That(said, cut
                ? Does.StartWith((english ? "Text cut (whole in BAXY's window) · " : "Texto recortado (entero en la ventana de BAXY) · ") + to)
                : Is.EqualTo(to + LongText + "»"));
            Assert.That(said, cut ? Does.Not.Contain(LongText).And.EndWith("…»") : Does.Not.Contain("recortado"));
            Assert.That(FieldStepProjection.Outgoing("app.open", new JsonObject { ["appId"] = "Calculadora" }, english, maximum),
                Is.Null);
        });
    }

    // FIXW13 (RVW13 §1): the cut of a short text never leaves half of an emoji (MailSubject.FromText does the same check).
    [TestCase(58)]
    [TestCase(59)]
    public void TheShortFormOfAMessageNeverCutsAnEmojiInHalf(int emojiAt)
    {
        string text = new string('a', emojiAt) + "😀" + new string('b', 40);

        string said = FieldStepProjection.Short("Para Lucía", null, text, english: false, maximum: 60);

        Assert.Multiple(() =>
        {
            Assert.That(said, Does.StartWith("Texto recortado"));
            for (int i = 0; i < said.Length; i++)
            {
                if (char.IsHighSurrogate(said[i]))
                {
                    Assert.That(i + 1 < said.Length && char.IsLowSurrogate(said[i + 1]), Is.True, "a high half at " + i + " has its low half");
                    i++;
                }
                else
                {
                    Assert.That(char.IsLowSurrogate(said[i]), Is.False, "a low half at " + i + " has its high half");
                }
            }
        });
    }

    // RVMSGV2: a short text of many lines is as tall as its lines: past eight it is cut, and says so, as a long one.
    [Test]
    public void TheShortFormOfAMessageOfManyLinesSaysItIsCut()
    {
        string text = string.Join('\n', Enumerable.Range(1, 12).Select(static n => "línea " + n));

        string said = FieldStepProjection.Short("Para Lucía", null, text, english: false, maximum: 400);

        Assert.Multiple(() =>
        {
            Assert.That(said, Does.StartWith("Texto recortado (entero en la ventana de BAXY) · Para Lucía: «línea 1\n"));
            Assert.That(said, Does.EndWith("línea 8…»").And.Not.Contain("línea 9"));
        });
    }

    // Auditoría de la App: a read of a page held by the person's own turn has no risk label; its card says why it asks.
    // Uso real 02-11: a page opened in the browser, held the same way, said «llega a otra persona» too, which it does not.
    [TestCase("host_not_from_session", "web.fetch", "va a un sitio que nadie dio")]
    [TestCase("host_not_from_session", "browser.navigate", "va a un sitio que nadie dio")]
    [TestCase("game_title_not_said", "game.launch", "un juego que no nombraste")]
    // APPB8C (RVAPPB8 C1): the comparison knows that a word of the title is among the person's, not that they said part of it.
    [TestCase("game_title_partly_said", "game.launch", "su nombre lleva alguna palabra que dijiste")]
    // PROC1: a search with none of their words, made again, waits for their «sí»: its card says why.
    [TestCase("query_not_said", "media.play.youtube", "busca algo que no dijiste")]
    [TestCase("query_not_said", "web.search", "busca algo que no dijiste")]
    // FIXW17 (RVW17B B4): a setting none of whose names the mind found among the person's words (setting_not_named, by
    // form alone): the card says what it did not find there, never that they did not name it (same mold as site_not_said).
    [TestCase("setting_not_named", "baxy.settings.set", "no encontré el nombre de ese ajuste en lo que dijiste")]
    [TestCase(null, "web.fetch", null)]
    public void TheCardOfACallThePersonsTurnHeldSaysWhy(string? cause, string operation, string? said)
    {
        Assert.That(ProductCatalog.TryGet(operation, out ProductOperationDescriptor? descriptor), Is.True);
        JsonObject card = FieldStepProjection.Card("k1", "confirm", operation, new JsonObject(), descriptor!.Risk,
            DateTimeOffset.UtcNow.AddMinutes(2), context: null, english: false, cause: cause);

        Assert.That((string?)card["risk"], Is.EqualTo(said));
    }

    // FIXW17 (RVW17B B4): the same in English.
    [Test]
    public void TheCardOfASettingNotFoundAmongTheirWordsSaysSoInEnglish()
    {
        Assert.That(ProductCatalog.TryGet("baxy.settings.set", out ProductOperationDescriptor? descriptor), Is.True);
        JsonObject card = FieldStepProjection.Card("k1", "confirm", "baxy.settings.set", new JsonObject(), descriptor!.Risk,
            DateTimeOffset.UtcNow.AddMinutes(2), context: null, english: true, cause: "setting_not_named");

        Assert.That((string?)card["risk"], Is.EqualTo("I didn't find that setting's name in what you said"));
    }

    // Revisión 2026-10-25: «Qué puedo hacer» said input.pointer.control never asks, but its click asks in normal mode
    // (RiskPolicy, K-1): an operation that asks with some arguments is «sometimes», never «never».
    [TestCase("input.pointer.control", """{"action":"click","x":10,"y":10}""")]
    [TestCase("input.visible.click", """{"label":"Enviar"}""")]
    [TestCase("input.key.press", """{"key":"enter","target":"message_composer"}""")]
    [TestCase("browser.control", """{"action":"close_all"}""")]
    [TestCase("shell.command.run", """{"command":"Remove-Item notas.txt"}""")]
    [TestCase("system.power", """{"action":"shutdown"}""")]
    public void TheCatalogSaysSometimesOfAnOperationThatAsksWithSomeArguments(string operation, string arguments)
    {
        JsonObject? item = FieldStepProjection.Catalog()["groups"]!.AsArray()
            .SelectMany(static group => group!["items"]!.AsArray())
            .OfType<JsonObject>()
            .SingleOrDefault(entry => (string?)entry["name"] == operation);

        Assert.Multiple(() =>
        {
            Assert.That(FieldStepProjection.NormalModeAsks(operation, JsonNode.Parse(arguments)!.AsObject()), Is.True);
            Assert.That((string?)item?["confirm"], Is.EqualTo("sometimes"));
        });
    }

    internal static JsonObject Finished(string status, bool verified, JsonObject facts, string? errorCode = null,
        bool english = false, string operation = Operation)
    {
        var step = new NativeTurnStep(operation, new JsonObject(), status, verified, errorCode, 5, facts.ToJsonString(), "c1",
            Sent: true);
        return FieldStepProjection.Finished("c1", step, net: null, english)!;
    }
}
