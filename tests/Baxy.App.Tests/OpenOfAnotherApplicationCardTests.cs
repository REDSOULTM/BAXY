using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// APPB12 (VIVO43 A2a): in a PC with no Notepad, «abre el bloc de notas» opened «Notas rápidas» with no card. Held for their
/// «sí» (cause app_name_not_said), its card says which application opens and the name the person said.
/// </summary>
[TestFixture]
public sealed class OpenOfAnotherApplicationCardTests
{
    [Test]
    public void TheCardSaysWhatOpensAndWhatThePersonSaid()
    {
        var arguments = new JsonObject { ["appId"] = "Notas rápidas" };

        JsonObject card = FieldStepProjection.Card("k1", "confirm", "app.open", arguments, "read_only",
            DateTimeOffset.UnixEpoch, context: null, english: false, cause: "app_name_not_said", said: "bloc de notas");
        JsonObject english = FieldStepProjection.Card("k2", "confirm", "app.open", arguments, "read_only",
            DateTimeOffset.UnixEpoch, context: null, english: true, cause: "app_name_not_said", said: "bloc de notas");
        JsonObject unsaid = FieldStepProjection.Card("k3", "confirm", "app.open", arguments, "read_only",
            DateTimeOffset.UnixEpoch, context: null, english: false, cause: "app_name_not_said");

        Assert.Multiple(() =>
        {
            Assert.That((string?)card["risk"], Is.EqualTo("abrir «Notas rápidas»; dijiste «bloc de notas»"));
            Assert.That((string?)card["target"], Is.EqualTo("Notas rápidas"));
            Assert.That((string?)english["risk"], Is.EqualTo("opening «Notas rápidas»; you said «bloc de notas»"));
            Assert.That((string?)unsaid["risk"], Is.EqualTo("una app que no nombraste"));
        });
    }
}
