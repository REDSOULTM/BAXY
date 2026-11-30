using System.Text.Json;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// GUA6: a click that answered an application's own dialog («¿Guardar?»: Guardar, No guardar, Cancelar) says what became
/// of the dialog and of the window it belonged to, read after the click (fake windows: nothing real is read).
/// </summary>
[TestFixture]
public sealed class DialogFateTests
{
    private static readonly VisibleControlSurface.OwnedDialog Dialog = new(4_040, 654, "Documento1 - Word");

    private static Func<nint, bool> Showing(int dialogReads, int ownerReads)
    {
        int dialog = 0, owner = 0;
        return window => window == Dialog.Dialog ? dialog++ < dialogReads : owner++ < ownerReads;
    }

    [Test]
    public async Task ACancelLeavesTheWindowOpenAndSaysSo()
    {
        var fate = await VisibleControlSurface.DialogFateAsync(
            Dialog, Showing(dialogReads: 1, ownerReads: int.MaxValue), TimeSpan.Zero, 6, 20, CancellationToken.None);

        Assert.That(fate, Is.EqualTo((true, true)));
    }

    [Test]
    public async Task AWindowThatExitsAMomentAfterTheDialogIsReadAsGone()
    {
        var fate = await VisibleControlSurface.DialogFateAsync(
            Dialog, Showing(dialogReads: 0, ownerReads: 3), TimeSpan.Zero, 6, 20, CancellationToken.None);

        Assert.That(fate, Is.EqualTo((true, false)));
    }

    // GUA7 (RVT1 G6): an application that takes longer to exit than the dialog's reads (here 12 reads of its window) is
    // still read as gone: its window's own margin is longer; with gua4's 6 it read «still open».
    [TestCase(20, false)]
    [TestCase(6, true)]
    public async Task ASlowApplicationIsReadGoneWithinItsWindowsMargin(int ownerReads, bool open)
    {
        var fate = await VisibleControlSurface.DialogFateAsync(
            Dialog, Showing(dialogReads: 0, ownerReads: 12), TimeSpan.Zero, 6, ownerReads, CancellationToken.None);

        Assert.That(fate, Is.EqualTo((true, open)));
    }

    [Test]
    public async Task ADialogStillThereSaysNothing()
    {
        var fate = await VisibleControlSurface.DialogFateAsync(
            Dialog, Showing(dialogReads: int.MaxValue, ownerReads: int.MaxValue), TimeSpan.Zero, 6, 20, CancellationToken.None);

        Assert.That(fate, Is.Null);
    }

    private sealed class ViewWorker(string answer) : IUiaWorker
    {
        internal string? Sent { get; private set; }

        public ValueTask<JsonDocument?> SendAsync(string commandJson, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Sent = commandJson;
            return ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse(answer));
        }
    }

    [Test]
    public async Task ADialogsButtonsAreReadByAutomationAsALookReadsThem()
    {
        var worker = new ViewWorker("{\"ok\":true,\"controls\":[{\"name\":\"¿Quiere guardar los cambios?\",\"kind\":\"Text\"}," +
            "{\"name\":\"Guardar\",\"kind\":\"Button\"},{\"name\":\"No guardar\",\"kind\":\"Button\"}," +
            "{\"name\":\"Cancelar\",\"kind\":\"Button\"}]}");
        var adapter = new WindowsVisibleControlAdapter(worker, null, null);

        IReadOnlyList<string> buttons = await adapter.DialogButtonsAsync(4_040, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(buttons, Is.EqualTo(new[] { "Guardar", "No guardar", "Cancelar" }));
            Assert.That(worker.Sent, Does.Contain("\"cmd\":\"view\"").And.Contain("\"hwnd\":4040"));
        });
    }

    [Test]
    public void TheReceiptSaysTheDialogWentAndWhetherItsWindowIsOpen()
    {
        ExternalCapabilityReceipt pressed = ExternalJson.Success("input.visible.click", JsonDocument.Parse(
            "{\"version\":1,\"label\":\"Cancelar\",\"surfaceChanged\":true}").RootElement.Clone(), true);

        JsonElement told = VisibleControlSurface.WithDialogFate(pressed, Dialog, ownerOpen: true).Result!.Value;

        Assert.Multiple(() =>
        {
            Assert.That(told.GetProperty("label").GetString(), Is.EqualTo("Cancelar"));
            Assert.That(told.GetProperty("dialogClosed").GetBoolean(), Is.True);
            Assert.That(told.GetProperty("owner").GetString(), Is.EqualTo("Documento1 - Word"));
            Assert.That(told.GetProperty("ownerOpen").GetBoolean(), Is.True);
        });
    }
}
