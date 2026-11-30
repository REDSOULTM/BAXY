using System.Runtime.InteropServices;
using System.Text.Json;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// SEG4 (RVS3 A-8): un cuadro guardado (AskedOnCloseDialogs) sólo se olvidaba cuando alguien volvía a preguntar por ese
/// mismo handle. Cuando el cuadro se iba, la superficie modal de su dueño volvía a ser el dueño y nadie lo miraba: «Any»
/// quedaba en verdadero mientras viviera el Core (cada clic con etiqueta pasaba por la lectura previa). Y la ventana que
/// se guarda por un cuadro dibujado dentro de ella (APPC2) seguía «guardada» mientras la ventana se viera, aunque la
/// persona ya hubiera contestado el cuadro a mano: Intro, un texto o un clic donde está el puntero en esa aplicación se
/// rechazaban para siempre (dialog_press_unnamed). Un cuadro que ya no existe deja de contar en el momento de mirar.
/// Ventanas propias fuera de la pantalla, sin activarse; el worker y el teclado, falsos.
/// </summary>
[TestFixture]
public sealed class KeptDialogPurgeTests
{
    private const string DialogId = "42.7.4.228";

    [Test]
    public void ADialogWhoseWindowIsGoneNoLongerCounts()
    {
        nint dialog = CreateWindowEx(0x08000080, "STATIC", "BAXY SEG4 kept dialog", 0x90000000u, -31000, -31000, 300, 120,
            0, 0, 0, 0);
        Assert.That(dialog, Is.Not.EqualTo((nint)0), $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
        AskedOnCloseDialogs.Add(dialog, Environment.ProcessId);
        Assert.That(AskedOnCloseDialogs.Any, Is.True, "kept while it shows");
        _ = DestroyWindow(dialog);
        try
        {
            _ = AskedOnCloseDialogs.Any;
            // SEG6 (RVS4 N-9): this very entry, not «Any» of every test's (a still kept one of another would make it true):
            // a read that would still take it as shown says whether «Any» forgot it.
            Assert.That(AskedOnCloseDialogs.Holds(dialog, _ => true, _ => Environment.ProcessId), Is.False,
                "nobody asked for that handle again: gone, it is forgotten");
        }
        finally
        {
            AskedOnCloseDialogs.Forget(dialog);
        }
    }

    // SEG6 (RVS4 B-2): Windows oculta los cuadros con dueño cuando se minimiza su dueño y los vuelve a mostrar, con el mismo
    // handle, al restaurarlo. Un cuadro guardado que sólo estaba oculto mientras se miraba «Any» se olvidaba, y al volver
    // Intro pulsaba su botón por defecto. Sólo se olvida el que ya no existe; mientras está oculto no cuenta.
    [Test]
    public void ADialogHiddenWithItsMinimizedOwnerIsStillKeptWhenItComesBack()
    {
        nint owner = CreateWindowEx(0x08000080, "STATIC", "BAXY SEG6 owner", 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
        nint dialog = CreateWindowEx(0x08000080, "STATIC", "BAXY SEG6 kept dialog", 0x90000000u, -31000, -31000, 300, 120,
            owner, 0, 0, 0);
        Assert.That(owner != 0 && dialog != 0, Is.True, $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
        AskedOnCloseDialogs.Add(dialog, Environment.ProcessId);
        try
        {
            _ = ShowWindow(owner, 7); // SW_SHOWMINNOACTIVE
            Assert.That(IsWindowVisible(dialog), Is.False, "Windows hid the dialog with its minimized owner");
            Assert.That(AskedOnCloseDialogs.Holds(dialog), Is.False, "hidden, it does not count");
            _ = AskedOnCloseDialogs.Any;
            _ = ShowWindow(owner, 4); // SW_SHOWNOACTIVATE
            Assert.That(IsWindowVisible(dialog), Is.True, "and showed it again with its owner");

            var desktop = new WindowsDesktopInteractionAdapter(
                new NoProcessRunner(), "folder.ps1", "file.ps1", "select.ps1", "keys.ps1", new FakeDesktopKeyboard(),
                new WindowsVisibleControlAdapter(new InnerWorker("{\"ok\":false}"), null, null));
            ExternalCapabilityReceipt? before = ComputerUseSpeedTests.Pumped(() => desktop.PreflightAsync("input.key.press",
                JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["key"] = "enter", ["window"] = (long)dialog }),
                CancellationToken.None).AsTask());

            Assert.Multiple(() =>
            {
                Assert.That(AskedOnCloseDialogs.Holds(dialog), Is.True, "back, it is the same kept dialog");
                Assert.That(before?.ErrorCode, Is.EqualTo("dialog_press_unnamed"));
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(dialog);
            _ = DestroyWindow(dialog);
            _ = DestroyWindow(owner);
        }
    }

    // APPC2 + SEG1: la ventana guardada por su cuadro dibujado. Con el cuadro aún dibujado (o sin poder leerlo), un texto a
    // esa ventana se rechaza como siempre; con ninguno leído allí, la ventana se olvida y el texto va.
    [TestCase("{\"ok\":true,\"dialogs\":[]}", false, false)]
    [TestCase("{\"ok\":true,\"dialogs\":[{\"id\":\"" + DialogId + "\",\"title\":\"¿Guardar?\",\"buttons\":[\"Guardar\",\"No guardar\",\"Cancelar\"]}]}", true, true)]
    [TestCase("{\"ok\":false,\"error\":\"inner_not_read\"}", true, true)]
    public void ATextToAWindowWhoseDrawnDialogIsGoneGoes(string inner, bool refused, bool kept)
    {
        nint window = CreateWindowEx(0x08000080, "STATIC", "cuadro.png - Editor", 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
        Assert.That(window, Is.Not.EqualTo((nint)0), $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
        AskedOnCloseDialogs.AddInside(window, Environment.ProcessId, DialogId);
        try
        {
            var visible = new WindowsVisibleControlAdapter(new InnerWorker(inner), null, null);
            var desktop = new WindowsDesktopInteractionAdapter(
                new NoProcessRunner(), "folder.ps1", "file.ps1", "select.ps1", "keys.ps1", new FakeDesktopKeyboard(), visible);
            ExternalCapabilityReceipt? before = ComputerUseSpeedTests.Pumped(() => desktop.PreflightAsync("input.text.type",
                JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["text"] = "hola", ["window"] = (long)window }),
                CancellationToken.None).AsTask());

            Assert.Multiple(() =>
            {
                Assert.That(before?.ErrorCode == "dialog_press_unnamed", Is.EqualTo(refused));
                Assert.That(AskedOnCloseDialogs.InsideDialog(window) is not null, Is.EqualTo(kept));
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(window);
            _ = DestroyWindow(window);
        }
    }

    // Answers «innerdialogs» with what a case says and any other command with nothing read.
    private sealed class InnerWorker(string inner) : IUiaWorker
    {
        public ValueTask PrewarmAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<JsonDocument?> SendAsync(string commandJson, TimeSpan timeout, CancellationToken cancellationToken) =>
            ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse(
                commandJson.Contains("\"cmd\":\"innerdialogs\"", StringComparison.Ordinal) ? inner : "{\"ok\":false}"));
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

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);
}
