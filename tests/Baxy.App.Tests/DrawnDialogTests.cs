using System.IO;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// APPC2: a dialog drawn inside the window that asked (no window of its own) still waits while the window shows a modal
/// drawn dialog with buttons: the first such, as read. By form only. APPC3 (RVA1 A2-3, C2): not read is never gone, and a
/// read that throws or outlasts its budget is not read; the turn never waits for it longer than the budget.
/// </summary>
[TestFixture]
public sealed class DrawnDialogTests
{
    private static (Func<bool>, Func<IReadOnlyList<string>>, Func<string?>) Dialog(bool modal, params string[] buttons) =>
        (() => modal, () => buttons, () => modal ? "¿Quieres guardar tu trabajo?" : "Otro");

    [Test]
    public void TheFirstModalDrawnDialogWithButtonsIsTheOneThatWaits()
    {
        DialogRead? read = DrawnDialog.First(
        [
            Dialog(false, "Cerrar"),
            Dialog(true),
            Dialog(true, "Guardar", "No guardar", "Cancelar"),
            Dialog(true, "Aceptar"),
        ]);

        Assert.Multiple(() =>
        {
            Assert.That(read!.Buttons, Is.EqualTo(new[] { "Guardar", "No guardar", "Cancelar" }));
            Assert.That(read.Title, Is.EqualTo("¿Quieres guardar tu trabajo?"));
        });
    }

    [Test]
    public void NoModalDrawnDialogWithButtonsIsNoneWaiting()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DrawnDialog.First([Dialog(false, "Guardar"), Dialog(true)]), Is.Null);
            Assert.That(DrawnDialog.First([]), Is.Null);
        });
    }

    // RVA1 A2-8: a dialog that is not modal has its buttons never read.
    [Test]
    public void TheButtonsOfADialogThatIsNotModalAreNotRead()
    {
        int read = 0;
        _ = DrawnDialog.First([(() => false, () => { read++; return ["Cerrar"]; }, () => { read++; return "Otro"; })]);

        Assert.That(read, Is.Zero);
    }

    // A handle that is no shown top-level window of that process is never read: nothing waits.
    [Test]
    public void AHandleThatIsNoWindowOfThatProcessIsNoneWaiting()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DrawnDialog.Drawn(Environment.ProcessId, 0), Is.Null);
            Assert.That(DrawnDialog.Drawn(0, 12345), Is.Null);
            Assert.That(DrawnDialog.WaitingRead(Environment.ProcessId, 0x7FFF_FFF0), Is.Null);
        });
    }

    // RVA1 C2: UI Automation against a hung window throws (UIA_E_TIMEOUT) or takes long; either is a read that did not
    // happen (empty: the dialog is kept), never an exception out of the turn, and never longer than the budget.
    [Test]
    public void AReadThatThrowsIsNotRead()
    {
        DialogRead? read = DrawnDialog.Bounded(() => throw new TimeoutException(), TimeSpan.FromSeconds(1));

        Assert.That(read!.Buttons, Is.Empty);
    }

    [Test]
    public void AReadThatOutlastsItsBudgetIsNotReadAndTheNextIsNotStackedOnIt()
    {
        using var release = new ManualResetEventSlim(false);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        DialogRead? slow = DrawnDialog.Bounded(() => { release.Wait(); return new DialogRead(null, ["Guardar"]); }, TimeSpan.FromMilliseconds(200));
        long waited = clock.ElapsedMilliseconds;
        int calls = 0;
        DialogRead? stacked = DrawnDialog.Bounded(() => { calls++; return new DialogRead(null, ["Guardar"]); }, TimeSpan.FromMilliseconds(200));
        release.Set();
        Thread.Sleep(100); // the released read ends before the next test asks

        Assert.Multiple(() =>
        {
            Assert.That(slow!.Buttons, Is.Empty);
            Assert.That(waited, Is.LessThan(1_000));
            Assert.That(stacked!.Buttons, Is.Empty, "the earlier read still runs");
            Assert.That(calls, Is.Zero);
        });
    }

    // RVA1 A2-3: WaitingDialog keeps a dialog its probe could not read (it threw), instead of forgetting it.
    [Test]
    public void AProbeThatFailsKeepsTheDialogWaiting()
    {
        string prompted = File.ReadAllText(Path.Combine(RepositoryRoot(), "tests", "data", "app_close_prompted.v1.json")).Trim();
        bool fail = true;
        var dialog = new WaitingDialog((_, _) => fail ? throw new TimeoutException() : ["Guardar", "Cancelar"]);
        dialog.Observed("app.close", prompted);

        var whileUnread = dialog.Now();
        fail = false;
        var readAgain = dialog.Now();

        Assert.Multiple(() =>
        {
            Assert.That(whileUnread, Is.Not.Null, "not read is not gone");
            Assert.That(readAgain!["buttons"]!.AsArray().Select(b => (string?)b), Is.EqualTo(new[] { "Guardar", "Cancelar" }),
                "the buttons read now, not the kept ones");
        });
    }

    // APPC4 (RVA1 N3): the mind is told the title read now with the buttons (another dialog drawn there since), not the one
    // the close's receipt read; a read with no title keeps the receipt's.
    [Test]
    public void TheTitleToldIsTheOneReadNow()
    {
        string prompted = File.ReadAllText(Path.Combine(RepositoryRoot(), "tests", "data", "app_close_prompted.v1.json")).Trim();
        DialogRead? next = new("Propiedades de imagen", ["Aceptar", "Cancelar"]);
        var dialog = new WaitingDialog((_, _) => next);
        dialog.Observed("app.close", prompted);

        string? readNow = (string?)dialog.Now()!["title"];
        next = new DialogRead(null, ["Guardar"]);
        string? untitled = (string?)dialog.Now()!["title"];

        Assert.Multiple(() =>
        {
            Assert.That(readNow, Is.EqualTo("Propiedades de imagen"));
            Assert.That(untitled, Is.EqualTo("Microsoft Word"), "the receipt's when none was read");
        });
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Baxy.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Baxy.slnx was not found.");
    }
}
