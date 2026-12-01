using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>The conversation the host keeps for the view (FieldTranscript): what a kept session shows again.</summary>
[TestFixture]
public sealed class FieldTranscriptTests
{
    [Test]
    public void ACardKeptPendingIsNoLongerPendingWhenItsSessionIsOpened()
    {
        var transcript = new FieldTranscript();
        transcript.Replace(new JsonArray(
            new JsonObject { ["who"] = "card", ["id"] = "k1", ["status"] = "pending", ["expires"] = long.MaxValue },
            new JsonObject { ["who"] = "card", ["id"] = "k2", ["status"] = "yes" }));

        Assert.Multiple(() =>
        {
            Assert.That((string?)transcript.Items[0]["status"], Is.EqualTo("dropped"));
            Assert.That((string?)transcript.Items[1]["status"], Is.EqualTo("yes"));
            Assert.That(transcript.Resolve("approved", null), Is.Null, "nothing kept is left to answer");
        });
    }

    // FIXW13 (RVW13 1.1): the card of a message carries its whole text (up to 16,384 bytes) and its subject, for the
    // person's Sí. A message that never left (the person said no, the card expired, or it was dropped) leaves no copy of
    // them in the conversation that is kept on disk; one that went (yes) stays as it was.
    private static JsonObject SendCard(string id) => new()
    {
        ["who"] = "card", ["id"] = id, ["status"] = "pending", ["target"] = "Para Lucía · por correo",
        ["subject"] = "Asunto: «Retraso»", ["text"] = "Llego tarde, no me esperen para cenar.",
    };

    [TestCase("no", false)]
    [TestCase("expired", false)]
    [TestCase("dropped", false)]
    [TestCase("yes", true)]
    public void TheTextOfAMessageThatNeverWentIsNotKeptWhenItsCardIsResolved(string status, bool kept)
    {
        var transcript = new FieldTranscript();
        transcript.Card(SendCard("k1"));

        JsonObject? resolved = transcript.Resolve(status, null);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Is.Not.Null);
            foreach (JsonObject card in new[] { resolved!, transcript.Items[0], transcript.Snapshot()[0]!.AsObject() })
            {
                Assert.That((string?)card["status"], Is.EqualTo(status));
                Assert.That(card.ContainsKey("text"), Is.EqualTo(kept));
                Assert.That(card.ContainsKey("subject"), Is.EqualTo(kept));
                Assert.That((string?)card["target"], Is.EqualTo("Para Lucía · por correo"), "who it was for stays");
            }
        });
    }

    // Blind review B1: what is written to disk leaves the words of a card that still waits out; what the view is shown
    // (Snapshot) keeps them for the person's Sí.
    [Test]
    public void TheTextOfAMessageStillWaitingIsLeftOutOfWhatIsKeptButNotOfWhatTheViewShows()
    {
        var transcript = new FieldTranscript();
        transcript.Card(SendCard("k1"));

        JsonObject kept = transcript.KeptSnapshot()[0]!.AsObject();
        JsonObject shown = transcript.Snapshot()[0]!.AsObject();

        Assert.Multiple(() =>
        {
            Assert.That(kept.ContainsKey("text"), Is.False);
            Assert.That(kept.ContainsKey("subject"), Is.False);
            Assert.That((string?)kept["status"], Is.EqualTo("pending"));
            Assert.That((string?)shown["text"], Is.EqualTo("Llego tarde, no me esperen para cenar."));
            Assert.That(shown.ContainsKey("subject"), Is.True);
            Assert.That(transcript.Items[0].ContainsKey("text"), Is.True, "the transcript itself is not changed");
        });
    }

    // A card kept pending (the session was saved while it waited) is dropped when its session is opened: it never went.
    [Test]
    public void TheTextOfAMessageKeptPendingIsNotKeptWhenItsSessionIsOpened()
    {
        var transcript = new FieldTranscript();
        transcript.Replace(new JsonArray(SendCard("k1")));

        Assert.Multiple(() =>
        {
            Assert.That((string?)transcript.Items[0]["status"], Is.EqualTo("dropped"));
            Assert.That(transcript.Items[0].ContainsKey("text"), Is.False);
            Assert.That(transcript.Items[0].ContainsKey("subject"), Is.False);
        });
    }

    // INT16, second blind review: a session saved while an alarm rang (BAXY closed, or another conversation opened) kept
    // its card «ringing»: opened again it showed a live Parar and, in the view, held Enter and Esc for every card after.
    // A kept ring rings no more; the App gives back the ones that still ring (FieldProductChannel.StartSession).
    [Test]
    public void ARingKeptRingingRingsNoMoreWhenItsSessionIsOpenedUnlessItStillRings()
    {
        static JsonObject Ring(string id, string status) => new()
        {
            ["who"] = "ring", ["id"] = "ring-" + id,
            ["ring"] = new JsonObject { ["id"] = id[^8..], ["kind"] = "alarm", ["clock"] = "07:00", ["words"] = "Alarma", ["status"] = status },
        };
        var transcript = new FieldTranscript();
        transcript.Replace(new JsonArray(Ring(new string('a', 32), "ringing"), Ring(new string('b', 32), "ringing"),
            Ring(new string('c', 32), "stopped")));

        Assert.That(transcript.Items.Select(static item => (string?)item["ring"]!["status"]), Is.EqualTo(new[] { "ended", "ended", "stopped" }));

        transcript.Ring(Ring(new string('b', 32), "ringing"));

        Assert.That(transcript.Items.Select(static item => (string?)item["ring"]!["status"]), Is.EqualTo(new[] { "ended", "ringing", "stopped" }));
    }
}
