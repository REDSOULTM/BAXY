using System.Runtime.InteropServices;
using System.Text.Json;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// SEG3 (VIVS1 F1-F3, en vivo con seg1): «pulsa el botón Cerrar de la ventana» y la ventana contesta con su cuadro «¿Guardar
/// los cambios? Sí / No / Cancelar» (No por defecto). El cuadro no salió de un cierre de BAXY (app.close), así que no se
/// guardaba como tal (AskedOnCloseDialogs) y ninguna guarda de seg1 valía: Intro sin retener pulsó «No» con un «sí»
/// (F1), un clic «No» sin consecuencia declarada fue sin pregunta (F3), y el recibo del clic no decía que la ventana seguía
/// abierta con el cuadro esperando: «Ya cerré la ventana» 22 de 22 (F2). Un cuadro que espera una decisión y que llega
/// sobre la ventana tras un clic de BAXY se guarda como el del cierre y el recibo lo dice. Por su forma (una ventana con
/// dueño sobre la del clic, dos botones o más, nada que reciba un texto o una elección), nunca por sus palabras. Ventanas
/// propias fuera de la pantalla sin activarse; el worker y el teclado, falsos: nada llega al escritorio.
/// </summary>
[TestFixture]
public sealed class ProvokedDialogTests
{
    private const string OwnerTitle = "BAXY SEG3 fixture owner";
    private const string DialogTitle = "BAXY SEG3 fixture dialog";

    private static readonly (string Kind, string Name)[] SaveQuestion =
    [
        ("Text", "¿Quieres guardar los cambios?"),
        ("Button", "Sí"),
        ("Button", "No"),
        ("Button", "Cancelar"),
    ];

    [Test]
    public void ADecisionDialogThatCameOverTheClickedWindowIsKeptAndToldAsWaiting()
    {
        Read read = AfterAClick(SaveQuestion);

        Assert.Multiple(() =>
        {
            Assert.That(read.Kept, Is.True, "kept as one BAXY provoked: every guard of seg1 holds for it");
            JsonElement waiting = read.Receipt.Result!.Value.GetProperty("dialogWaiting");
            Assert.That(waiting.GetProperty("window").GetString(), Is.EqualTo(OwnerTitle));
            Assert.That(waiting.GetProperty("title").GetString(), Is.EqualTo(DialogTitle));
            Assert.That(waiting.GetProperty("buttons").EnumerateArray().Select(static b => b.GetString()),
                Is.EqualTo(new[] { "Sí", "No", "Cancelar" }));
            Assert.That(waiting.GetProperty("windowOpen").GetBoolean(), Is.True);
            // SEG3 2.ª parte: for the App's WaitingDialog, as a close's «dialog» (OperationVisibleFacts drops both).
            Assert.That(waiting.GetProperty("processId").GetInt32(), Is.EqualTo(Environment.ProcessId));
            Assert.That(waiting.GetProperty("handle").GetInt64(), Is.EqualTo(read.Dialog));
            Assert.That(read.Receipt.Result!.Value.GetProperty("label").GetString(), Is.EqualTo("Cerrar"),
                "what the click said stays");
            // WIN6 (B1-bis of RVQ24): the next is an instruction to the model, and titles are set by the application or the
            // document: they stay in dialogWaiting. WIN6C (banco WIN6B): the window by its program beside the field, and
            // first that it was not closed.
            Assert.That(read.Receipt.Result!.Value.GetProperty("next").GetString(), Is.EqualTo(
                $"the window of {System.Diagnostics.Process.GetCurrentProcess().ProcessName} (in dialogWaiting.window) was "
                + "not closed: it is still open, and it answered this click with the dialog in dialogWaiting.title, which "
                + "waits for the person's answer; nothing it asks about was done yet"));
            // Banco SEG3 (camino «Cerrar», 5 de 5): con «a button of it is pressed only by its label, with
            // input_visible_click» el 4B pulsaba «Sí» del cuadro en el mismo turno, sin que la persona lo dijera (retenido,
            // y luego «¿Lo cierras?»). Sólo hechos: lo que pregunta, en sus propias palabras.
            Assert.That(waiting.GetProperty("text").GetString(), Is.EqualTo("¿Quieres guardar los cambios?"));
            // F1 and F3 (VIVS1 SIs29, A1s33, A1s34): Enter on it is refused before it is sent, as on a close's dialog.
            Assert.That(read.EnterRefused, Is.EqualTo("dialog_press_unnamed"));
        });
    }

    // Guardas: un cuadro que recibe un texto o una elección («Guardar como», «Buscar», «Fuente») o que no pide decidir
    // nada (un solo botón: «Aceptar») se sigue manejando como siempre; sin cuadro nuevo, el recibo queda igual.
    [TestCase("Edit")]
    [TestCase("ComboBox")]
    [TestCase("List")]
    public void ADialogThatTakesATextOrAChoiceIsNotKept(string field)
    {
        Read read = AfterAClick([("Text", "Nombre:"), (field, "Nombre"), ("Button", "Guardar"), ("Button", "Cancelar")]);

        Assert.Multiple(() =>
        {
            Assert.That(read.Kept, Is.False);
            Assert.That(read.Receipt.Result!.Value.TryGetProperty("dialogWaiting", out _), Is.False);
            Assert.That(read.EnterRefused, Is.Not.EqualTo("dialog_press_unnamed"));
        });
    }

    [Test]
    public void ADialogWithOneButtonIsNotKept()
    {
        Read read = AfterAClick([("Text", "Se terminó."), ("Button", "Aceptar")]);

        Assert.Multiple(() =>
        {
            Assert.That(read.Kept, Is.False);
            Assert.That(read.Receipt.Result!.Value.TryGetProperty("dialogWaiting", out _), Is.False);
        });
    }

    [Test]
    public void NoDialogOverTheClickedWindowLeavesTheReceiptAsItWas()
    {
        Read read = AfterAClick(SaveQuestion, dialogCame: false);

        Assert.Multiple(() =>
        {
            Assert.That(read.Kept, Is.False);
            Assert.That(read.Receipt.Result!.Value.GetRawText(), Is.EqualTo(Clicked.GetRawText()));
            Assert.That(read.Commands, Is.Empty, "no dialog's controls are read when no dialog came");
            // SEG5 (RVS3 A-1): one read more, of a dialog drawn inside the window (the «¿Guardar?» of Windows 11's
            // Notepad and Paint, which no window of its own shows); not read, the receipt stays as it was.
            Assert.That(read.InnerDialogReads, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void AClickThatDidNothingReadsNothing()
    {
        Read read = AfterAClick(SaveQuestion, clickWent: false);

        Assert.Multiple(() =>
        {
            Assert.That(read.Kept, Is.False);
            Assert.That(read.Commands, Is.Empty);
            Assert.That(read.InnerDialogReads, Is.Empty);
        });
    }

    private static readonly JsonElement Clicked =
        JsonDocument.Parse("""{"version":1,"label":"Cerrar","surfaceChanged":true}""").RootElement.Clone();

    private sealed record Read(
        ExternalCapabilityReceipt Receipt, bool Kept, string? EnterRefused, IReadOnlyList<string> Commands, long Dialog = 0,
        IReadOnlyList<string>? InnerDialogReads = null);

    // The clicked window and, over it after the click when dialogCame, a dialog it owns (its modal surface, by the seam
    // the adapter reads it through), whose controls the worker answers for any look.
    private static Read AfterAClick((string Kind, string Name)[] shown, bool dialogCame = true, bool clickWent = true)
    {
        nint owner = CreateWindowEx(0x08000080, "STATIC", OwnerTitle, 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
        nint dialog = CreateWindowEx(0x08000080, "STATIC", DialogTitle, 0x90000000u, -31000, -31000, 300, 120, owner, 0, 0, 0);
        Assert.That(owner != 0 && dialog != 0, Is.True, $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
        try
        {
            string controls = string.Join(",", shown.Select((control, k) =>
                "{\"kind\":\"" + control.Kind + "\",\"name\":" + JsonSerializer.Serialize(control.Name) + ",\"id\":\"9." + k
                + "\",\"state\":\"\",\"value\":null,\"rect\":{\"x\":10,\"y\":" + (10 + 30 * k) + ",\"w\":80,\"h\":24},\"repeated\":0}"));
            var worker = new ComputerUsePerceptionTests.ScriptedUiaWorker(
                "{\"ok\":true,\"error\":\"\",\"hwnd\":" + (long)dialog + ",\"window\":" + JsonSerializer.Serialize(DialogTitle)
                + ",\"controls\":[" + controls + "],\"controlCount\":" + shown.Length + ",\"focused\":null}");
            var visible = new WindowsVisibleControlAdapter(worker, null, null)
            {
                ModalOver = window => dialogCame && window == owner ? dialog : window,
            };
            ExternalCapabilityReceipt clicked = clickWent
                ? ExternalJson.Success("input.visible.click", Clicked, true)
                : new ExternalCapabilityReceipt("input.visible.click", false, false, Clicked, "visible_button_not_found");
            ExternalCapabilityReceipt receipt = ComputerUseSpeedTests.Pumped(() =>
                visible.WithProvokedDialogAsync(clicked, owner,
                Environment.TickCount64 + WindowsVisibleControlAdapter.ProvokedDialogWaitMs).AsTask());
            bool kept = AskedOnCloseDialogs.Holds(dialog);
            string[] readAfterTheClick = [.. worker.Commands];
            var desktop = new WindowsDesktopInteractionAdapter(
                new NoProcessRunner(), "folder.ps1", "file.ps1", "select.ps1", "keys.ps1", new FakeDesktopKeyboard(), visible);
            string[] innerAfterTheClick = [.. worker.InnerDialogReads];
            string? refused = ComputerUseSpeedTests.Pumped(() => desktop.PreflightAsync("input.key.press",
                JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["key"] = "enter", ["window"] = (long)dialog }),
                CancellationToken.None).AsTask())?.ErrorCode;
            return new Read(receipt, kept, refused, readAfterTheClick, (long)dialog, innerAfterTheClick);
        }
        finally
        {
            AskedOnCloseDialogs.Forget(dialog);
            _ = DestroyWindow(dialog);
            _ = DestroyWindow(owner);
        }
    }

    private sealed class NoProcessRunner : IExternalProcessRunner
    {
        public ValueTask<ExternalProcessResult> RunAsync(
            string executable, IReadOnlyList<string> arguments, TimeSpan timeout,
            CancellationToken cancellationToken) =>
            throw new AssertionException("no process is started here");
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extendedStyle, string className, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint window);
}
