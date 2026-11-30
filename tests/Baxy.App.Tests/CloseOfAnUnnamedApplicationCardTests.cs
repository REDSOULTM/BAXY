using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// CONS6 (VIVO35 31·A3): app.close {appId: "Símbolo del sistema"}, an application the person never named, closed a cmd.exe of
/// another session with no card. Held for their «sí» (cause app_not_named), its card says why it asks, which application and
/// how many windows and processes of it the close reaches: with no window, still the processes it would ask to quit.
/// </summary>
[TestFixture]
public sealed class CloseOfAnUnnamedApplicationCardTests
{
    [Test]
    public void TheCardOfACloseNobodyNamedSaysTheApplicationAndWhatItReaches()
    {
        var arguments = new JsonObject { ["appId"] = "Símbolo del sistema" };
        string es = FieldStepProjection.CloseReach("Símbolo del sistema", 0, 1, english: false);
        string en = FieldStepProjection.CloseReach("Símbolo del sistema", 0, 1, english: true);

        JsonObject card = FieldStepProjection.Card("k1", "confirm", "app.close", arguments, "reversible",
            DateTimeOffset.UnixEpoch, context: null, english: false, cause: NativeTurnLoop.UnnamedCause, shown: es);
        JsonObject english = FieldStepProjection.Card("k2", "confirm", "app.close", arguments, "reversible",
            DateTimeOffset.UnixEpoch, context: null, english: true, cause: NativeTurnLoop.UnnamedCause, shown: en);

        Assert.Multiple(() =>
        {
            Assert.That(es, Is.EqualTo("Símbolo del sistema: cierra 0 ventanas y 1 proceso"));
            Assert.That(en, Is.EqualTo("Símbolo del sistema: closes 0 windows and 1 process"));
            Assert.That(FieldStepProjection.CloseReach("Paint", 2, 3, english: false), Is.EqualTo("Paint: cierra 2 ventanas y 3 procesos"));
            Assert.That(FieldStepProjection.CloseReach("Paint", 1, 1, english: true), Is.EqualTo("Paint: closes 1 window and 1 process"));
            Assert.That((string?)card["title"], Is.EqualTo("Cerrar app"));
            Assert.That((string?)card["risk"], Is.EqualTo("una app que no nombraste"));
            Assert.That((string?)card["target"], Is.EqualTo(es));
            Assert.That((string?)english["risk"], Is.EqualTo("an app you did not name"));
            Assert.That((string?)english["target"], Is.EqualTo(en));
        });
    }
}
