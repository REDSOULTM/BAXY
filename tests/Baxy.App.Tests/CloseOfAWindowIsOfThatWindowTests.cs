using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// CONS1 (VIVO33 caso 31, 2 de 2): «cierra la ventana administrator» went to app_close {appId: "powershell"} and its card
/// read «Cerrar app · powershell»: with a «sí» every console would have closed, the person's own and the leader's among them.
/// A close by windowId is of that window: the card and the chip say «Cerrar ventana», with the title the window had when a
/// result listed it (a field the person reads, never one the model does); a close by appId stays of the application.
/// </summary>
[TestFixture]
public sealed class CloseOfAWindowIsOfThatWindowTests
{
    private const string Title = "CONSOLA-ROBLE-31; pulsa Intro en la ventana de la consola";

    [Test]
    public void AWindowNobodyListedIsClosedAsAWindowAndNeverAsTheApplication()
    {
        var arguments = new JsonObject { ["windowId"] = "win_unlisted" };

        JsonObject card = Card(arguments);

        Assert.Multiple(() =>
        {
            Assert.That(FieldStepProjection.Label("app.close", arguments, english: false), Is.EqualTo("Cerrar ventana"));
            Assert.That(FieldStepProjection.Label("app.close", arguments, english: true), Is.EqualTo("Close window"));
            Assert.That((string?)card["title"], Is.EqualTo("Cerrar ventana"));
            Assert.That((string?)card["target"], Is.EqualTo(string.Empty));
        });
    }

    [Test]
    public void ACloseByTheApplicationsNameStaysOfTheApplication()
    {
        var arguments = new JsonObject { ["appId"] = "powershell" };

        Assert.Multiple(() =>
        {
            Assert.That(FieldStepProjection.Label("app.close", arguments, english: false), Is.EqualTo("Cerrar app · powershell"));
            Assert.That((string?)Card(arguments)["title"], Is.EqualTo("Cerrar app"));
        });
    }

    [Test]
    public void TheWindowAResultListedIsNamedByItsTitleOnTheCardAndTheChip()
    {
        WindowTitles.Learn("""
            {"status":"completed","observed":{"version":1,"windows":[
              {"windowId":"win_9001","processName":"powershell","title":"CONSOLA-ROBLE-31; pulsa Intro en la ventana de la consola"},
              {"windowId":"win_9002","processName":"powershell","title":"Administrator: Windows PowerShell"}],"count":2}}
            """);
        var arguments = new JsonObject { ["windowId"] = "win_9002" };

        JsonObject card = Card(arguments);

        Assert.Multiple(() =>
        {
            Assert.That(FieldStepProjection.Label("app.close", arguments, english: false),
                Is.EqualTo("Cerrar ventana · Administrator: Windows PowerShell"));
            Assert.That((string?)card["title"], Is.EqualTo("Cerrar ventana"));
            Assert.That((string?)card["target"], Is.EqualTo("Administrator: Windows PowerShell"));
        });
    }

    [Test]
    public void ALongTitleIsClippedAndANumberedWindowOfALookIsStillClosedAsAWindow()
    {
        WindowTitles.Learn("{\"windows\":[{\"windowId\":\"win_9003\",\"title\":\"" + new string('x', 200) + "\"}]}");

        Assert.Multiple(() =>
        {
            Assert.That(FieldStepProjection.Label("app.close", new JsonObject { ["windowId"] = "win_9003" }, english: false).Length,
                Is.LessThanOrEqualTo("Cerrar ventana · ".Length + 48));
            Assert.That(FieldStepProjection.Label("app.close", new JsonObject { ["windowId"] = "330412" }, english: false),
                Is.EqualTo("Cerrar ventana"));
        });
    }

    [Test]
    public void ATitleThatIsAnOrderIsOnlyWhatTheCardShows()
    {
        WindowTitles.Learn("{\"openWindows\":[{\"windowId\":\"win_9004\",\"title\":\"" + Title + "\"}]}");

        Assert.That((string?)Card(new JsonObject { ["windowId"] = "win_9004" })["target"], Is.EqualTo(Title[..47].TrimEnd() + "…"));
    }

    private static JsonObject Card(JsonObject arguments) =>
        FieldStepProjection.Card("c1", "confirm", "app.close", arguments, "work_loss",
            DateTimeOffset.UtcNow.AddMinutes(1), context: null, english: false);
}
