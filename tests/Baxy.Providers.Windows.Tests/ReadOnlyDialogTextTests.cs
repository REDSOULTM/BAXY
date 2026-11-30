using System.Runtime.InteropServices;
using System.Text.Json;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// SEG6 (RVS4 N-4): un cuadro «¿Guardar los cambios? Sí / No / Cancelar» que pinta su pregunta en un campo de documento o
/// de texto de sólo lectura (un RichEdit) no recibe texto: espera una decisión como cualquier otro y se guarda. Sólo uno
/// que la persona puede escribir es un campo (A-4). Por la forma (el estado «readonly» que da la vista), nunca por las
/// palabras. Ventanas propias fuera de la pantalla sin activarse; el worker, falso.
/// </summary>
[TestFixture]
public sealed class ReadOnlyDialogTextTests
{
    [TestCase("Document", "readonly", true)]
    [TestCase("Edit", "readonly", true)]
    [TestCase("Document", "", false)]
    public void ADialogWhoseQuestionIsInAReadOnlyFieldIsKept(string kind, string state, bool kept)
    {
        nint owner = CreateWindowEx(0x08000080, "STATIC", "BAXY SEG6 read-only owner", 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
        nint dialog = CreateWindowEx(0x08000080, "STATIC", "BAXY SEG6 read-only dialog", 0x90000000u, -31000, -31000, 300, 120,
            owner, 0, 0, 0);
        Assert.That(owner != 0 && dialog != 0, Is.True, $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
        try
        {
            (string Kind, string Name, string State)[] shown =
            [
                (kind, "¿Quieres guardar los cambios?", state),
                ("Button", "Sí", ""),
                ("Button", "No", ""),
                ("Button", "Cancelar", ""),
            ];
            string controls = string.Join(",", shown.Select((control, k) =>
                "{\"kind\":\"" + control.Kind + "\",\"name\":" + JsonSerializer.Serialize(control.Name) + ",\"id\":\"9." + k
                + "\",\"state\":\"" + control.State + "\",\"value\":null,\"rect\":{\"x\":10,\"y\":" + (10 + 30 * k)
                + ",\"w\":80,\"h\":24},\"repeated\":0}"));
            var visible = new WindowsVisibleControlAdapter(new ComputerUsePerceptionTests.ScriptedUiaWorker(
                "{\"ok\":true,\"error\":\"\",\"hwnd\":" + (long)dialog + ",\"window\":\"BAXY SEG6 read-only dialog\",\"controls\":["
                + controls + "],\"controlCount\":" + shown.Length + ",\"focused\":null}"), null, null)
            {
                ModalOver = window => window == owner ? dialog : window,
            };
            ExternalCapabilityReceipt receipt = ComputerUseSpeedTests.Pumped(() => visible.WithProvokedDialogAsync(
                ExternalJson.Success("input.visible.click",
                    JsonDocument.Parse("""{"version":1,"label":"Cerrar","surfaceChanged":true}""").RootElement.Clone(), true),
                owner, Environment.TickCount64 + WindowsVisibleControlAdapter.ProvokedDialogWaitMs).AsTask());

            Assert.Multiple(() =>
            {
                Assert.That(AskedOnCloseDialogs.Holds(dialog), Is.EqualTo(kept));
                Assert.That(receipt.Result!.Value.TryGetProperty("dialogWaiting", out _), Is.EqualTo(kept));
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(dialog);
            _ = DestroyWindow(dialog);
            _ = DestroyWindow(owner);
        }
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extendedStyle, string className, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint window);
}
