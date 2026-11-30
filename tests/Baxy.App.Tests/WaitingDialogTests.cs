using System.IO;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// GUA6/GUA7: the dialog a close stopped at (closePrompted with stillOpen) is kept, checked at each turn's start with its
/// buttons read again, told to the mind only while it is there, and forgotten once it is not (a fake probe: nothing real
/// is read). RVT1 G4: the receipt is the one AppCloseHandler writes (tests/data/app_close_prompted.v1.json, checked
/// byte for byte by AppCloseByApplicationTests): «Informe» closed before, «Carta» asked.
/// </summary>
[TestFixture]
public sealed class WaitingDialogTests
{
    // GUA9 (RVT5 B1): the receipt itself, as the engine's response carries it (OperationResponse.Result), which is what the
    // App reads; the facts the model reads lose its processId and handle (DialogChainTests runs the whole path).
    private static readonly string Prompted =
        File.ReadAllText(Path.Combine(RepositoryRoot(), "tests", "data", "app_close_prompted.v1.json")).Trim();

    private sealed class Probe
    {
        internal List<(int, long)> Asked { get; } = [];
        internal IReadOnlyList<string>? Buttons { get; set; } = ["Guardar", "No guardar", "Cancelar"];

        internal IReadOnlyList<string>? Read(int processId, long dialog)
        {
            Asked.Add((processId, dialog));
            return Buttons;
        }
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Baxy.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Baxy.slnx was not found.");
    }

    [Test]
    public void ADialogStillThereIsToldWithItsButtonsReadNow()
    {
        var probe = new Probe();
        var dialog = new WaitingDialog(probe.Read);
        dialog.Observed("app.close", Prompted);
        probe.Buttons = ["Guardar", "No guardar", "Cancelar"];

        JsonObject? told = dialog.Now();

        Assert.Multiple(() =>
        {
            Assert.That(probe.Asked, Is.EqualTo(new[] { (5120, 263380L) }));
            Assert.That((string?)told!["window"], Is.EqualTo("Carta - Word"));
            Assert.That((string?)told["appId"], Is.EqualTo("Word"));
            Assert.That((string?)told["title"], Is.EqualTo("Microsoft Word"));
            Assert.That(told["buttons"]!.AsArray().Select(b => (string?)b), Is.EqualTo(new[] { "Guardar", "No guardar", "Cancelar" }));
        });
    }

    [Test]
    public void ButtonsTheDialogsWindowsDoNotSayAreTheReceipts()
    {
        var probe = new Probe { Buttons = [] };
        var dialog = new WaitingDialog(probe.Read);
        dialog.Observed("app.close", Prompted);

        JsonObject? told = dialog.Now();

        Assert.That(told!["buttons"]!.AsArray().Select(b => (string?)b), Is.EqualTo(new[] { "Guardar", "No guardar", "Cancelar" }));
    }

    [Test]
    public void ADialogGoneIsForgottenAndNotToldAgain()
    {
        var probe = new Probe { Buttons = null };
        var dialog = new WaitingDialog(probe.Read);
        dialog.Observed("app.close", Prompted);

        Assert.That(dialog.Now(), Is.Null);
        probe.Buttons = ["Guardar"];
        Assert.That(dialog.Now(), Is.Null, "forgotten: never asked again");
        Assert.That(probe.Asked, Has.Count.EqualTo(1));
    }

    [Test]
    public void AReceiptWithoutStillOpenKeepsNothing()
    {
        var probe = new Probe();
        var dialog = new WaitingDialog(probe.Read);
        dialog.Observed("app.close", Prompted.Replace("\"stillOpen\":true,", string.Empty, StringComparison.Ordinal));

        Assert.That(dialog.Now(), Is.Null);
        Assert.That(probe.Asked, Is.Empty);
    }

    // RVT5 A6: another close of that application that failed against the dialog still there forgot it; what the next
    // turn reads decides (gone: forgotten; there: told).
    [TestCase(true)]
    [TestCase(false)]
    public void AnotherCloseOfThatApplicationLeavesItToTheNextRead(bool stillThere)
    {
        var probe = new Probe();
        var dialog = new WaitingDialog(probe.Read);
        dialog.Observed("app.close", Prompted);
        dialog.Observed("app.close", "{\"version\":1,\"appId\":\"word\"," +
            "\"windows\":1,\"closedWindows\":1,\"processIds\":[5120],\"titles\":[\"Carta - Word\"]}");
        probe.Buttons = stillThere ? ["Guardar", "No guardar", "Cancelar"] : null;

        Assert.That(dialog.Now() is not null, Is.EqualTo(stillThere));
    }

    [Test]
    public void AnotherCallOrAnotherProcessLeavesItKept()
    {
        var probe = new Probe();
        var dialog = new WaitingDialog(probe.Read);
        dialog.Observed("app.close", Prompted);
        dialog.Observed("audio.volume", "{\"level\":50}");
        dialog.Observed("app.close", "{\"version\":1,\"appId\":\"Notepad\"," +
            "\"windows\":1,\"closedWindows\":1,\"processIds\":[777],\"titles\":[\"Sin título - Bloc de notas\"]}");

        Assert.That(dialog.Now(), Is.Not.Null);
    }

    // SEG3 2.ª parte (VIVS1, «pulsa el botón Cerrar»): the dialog a click's window answered with (dialogWaiting, as
    // WindowsVisibleControlAdapter.WithProvokedDialogAsync writes it) is kept and told as a close's, with no appId.
    private const string Clicked = "{\"version\":1,\"label\":\"Cerrar\",\"surfaceChanged\":true,\"dialogWaiting\":{"
        + "\"window\":\"Sin título - Bloc de notas\",\"title\":\"Bloc de notas\",\"text\":\"¿Guardar?\","
        + "\"buttons\":[\"Sí\",\"No\",\"Cancelar\"],\"windowOpen\":true,\"processId\":5200,\"handle\":263396}}";

    [Test]
    public void TheDialogAClicksWindowAnsweredWithIsKeptAndToldAsAClosesOne()
    {
        var probe = new Probe { Buttons = ["Sí", "No", "Cancelar"] };
        var dialog = new WaitingDialog(probe.Read);
        dialog.Observed("input.visible.click", Clicked);

        JsonObject? told = dialog.Now();

        Assert.Multiple(() =>
        {
            Assert.That(probe.Asked, Is.EqualTo(new[] { (5200, 263396L) }));
            Assert.That((string?)told!["window"], Is.EqualTo("Sin título - Bloc de notas"));
            Assert.That(told.ContainsKey("appId"), Is.False);
            Assert.That((string?)told["title"], Is.EqualTo("Bloc de notas"));
            Assert.That(dialog.HasButton("No"), Is.True);
        });
    }

    // TECLA1: the dialog a key's window answered with (Ctrl+W, Enter on its «Cerrar»: the same dialogWaiting, written by
    // the same WithProvokedDialogAsync) is kept and told as a click's.
    private const string Pressed = "{\"version\":1,\"ok\":true,\"action\":\"key\",\"key\":\"ctrl_w\",\"dialogWaiting\":{"
        + "\"window\":\"Sin título - Bloc de notas\",\"title\":\"Bloc de notas\",\"text\":\"¿Guardar?\","
        + "\"buttons\":[\"Sí\",\"No\",\"Cancelar\"],\"windowOpen\":true,\"processId\":5200,\"handle\":263396}}";

    [Test]
    public void TheDialogAKeysWindowAnsweredWithIsKeptAndToldAsAClicksOne()
    {
        var probe = new Probe { Buttons = ["Sí", "No", "Cancelar"] };
        var dialog = new WaitingDialog(probe.Read);
        dialog.Observed("input.key.press", Pressed);

        JsonObject? told = dialog.Now();

        Assert.Multiple(() =>
        {
            Assert.That(probe.Asked, Is.EqualTo(new[] { (5200, 263396L) }));
            Assert.That((string?)told?["window"], Is.EqualTo("Sin título - Bloc de notas"));
            Assert.That(told?.ContainsKey("appId"), Is.False);
            Assert.That(dialog.HasButton("No"), Is.True);
            Assert.That(dialog.StillWaiting("No")?["notPressed"]?.GetValue<string>(), Is.EqualTo("No"));
        });
    }

    [Test]
    public void AKeyWithoutAWaitingDialogKeepsNothing()
    {
        var probe = new Probe();
        var dialog = new WaitingDialog(probe.Read);
        dialog.Observed("input.key.press", Pressed.Replace("\"windowOpen\":true", "\"windowOpen\":false", StringComparison.Ordinal));
        dialog.Observed("input.text.type", Pressed);

        Assert.That(dialog.Now(), Is.Null);
    }

    [TestCase("\"windowOpen\":true", "\"windowOpen\":false")]
    [TestCase("\"processId\":5200,", "")]
    public void AClickWithoutAWaitingDialogKeepsNothing(string fact, string instead)
    {
        var probe = new Probe();
        var dialog = new WaitingDialog(probe.Read);
        dialog.Observed("input.visible.click", Clicked.Replace(fact, instead, StringComparison.Ordinal));

        Assert.That(dialog.Now(), Is.Null);
    }

    // Extra 1 (VIVS1 A1s35: «No se pulsó el botón No, así que los cambios se guardaron»): the «no» to a press of the
    // dialog kept as waiting says what is true then: that very dialog, read now, still waits (dialogWaiting, as the
    // click's receipt says it); for a press of no kept dialog, or one gone, nothing.
    [Test]
    public void ADeclinedPressOfTheWaitingDialogSaysItStillWaits()
    {
        var probe = new Probe { Buttons = ["Sí", "No", "Cancelar"] };
        var dialog = new WaitingDialog(probe.Read);
        dialog.Observed("input.visible.click", Clicked);

        JsonObject? still = dialog.StillWaiting("No");
        JsonObject? other = dialog.StillWaiting("Aceptar");
        probe.Buttons = null;
        JsonObject? gone = dialog.StillWaiting("No");

        Assert.Multiple(() =>
        {
            Assert.That((string?)still!["window"], Is.EqualTo("Sin título - Bloc de notas"));
            Assert.That((bool?)still["windowOpen"], Is.True);
            Assert.That((string?)still["notPressed"], Is.EqualTo("No"));
            Assert.That(other, Is.Null);
            Assert.That(gone, Is.Null);
        });
    }

    [Test]
    public void TheTurnRequestCarriesTheDialogOnlyWhenOneWaits()
    {
        var waiting = new JsonObject { ["window"] = "Carta - Word", ["buttons"] = new JsonArray("Guardar") };

        JsonObject request = MindSidecarClient.DecideRequest("no", null, TimeSpan.Zero, dialog: waiting);
        JsonObject quiet = MindSidecarClient.DecideRequest("hola", null, TimeSpan.Zero);

        Assert.Multiple(() =>
        {
            Assert.That((string?)request["dialog"]!["window"], Is.EqualTo("Carta - Word"));
            Assert.That(quiet.ContainsKey("dialog"), Is.False);
        });
    }
}
