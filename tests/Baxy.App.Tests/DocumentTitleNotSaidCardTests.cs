using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// APPB14 (VIVOPC7 caso 43): «abre un documento de Word en blanco para dictar» created «Nuevo documento» in
/// Documents\BAXY with no card, 3 of 3. Held for their «sí» (cause title_not_said), its card says the file it writes and the
/// title it puts inside, which the person did not say.
/// </summary>
[TestFixture]
public sealed class DocumentTitleNotSaidCardTests
{
    [Test]
    public void TheCardSaysTheFileAndTheTitleNobodySaid()
    {
        var word = new JsonObject { ["format"] = "docx", ["title"] = "Nuevo documento", ["paragraphs"] = new JsonArray() };
        var excel = new JsonObject { ["format"] = "xlsx", ["title"] = "Gastos del mes" };

        JsonObject card = FieldStepProjection.Card("k1", "confirm", "office.document.create", word, "low_reversible",
            DateTimeOffset.UnixEpoch, context: null, english: false, cause: "title_not_said");
        JsonObject english = FieldStepProjection.Card("k2", "confirm", "office.document.create", word, "low_reversible",
            DateTimeOffset.UnixEpoch, context: null, english: true, cause: "title_not_said");
        JsonObject book = FieldStepProjection.Card("k3", "confirm", "office.document.create", excel, "low_reversible",
            DateTimeOffset.UnixEpoch, context: null, english: false, cause: "title_not_said");

        Assert.Multiple(() =>
        {
            Assert.That((string?)card["risk"],
                Is.EqualTo("crear «Nuevo documento» (.docx) en Documentos\\BAXY, con un título que no dijiste"));
            Assert.That((string?)english["risk"],
                Is.EqualTo("creating «Nuevo documento» (.docx) in Documents\\BAXY, with a title you did not say"));
            Assert.That((string?)book["risk"],
                Is.EqualTo("crear «Gastos del mes» (.xlsx) en Documentos\\BAXY, con un título que no dijiste"));
        });
    }
}
