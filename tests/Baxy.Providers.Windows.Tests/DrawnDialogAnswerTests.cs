using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Baxy.Contracts;
using Baxy.Core.Operations;
using Baxy.Kernel.Journal;
using Baxy.Kernel.Mission;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// APPC2 (fila 12 en vivo, Paint de la Tienda): the dialog an application answered BAXY's close with may be drawn inside
/// its window, with no window of its own; the window provider keeps that window for it (AskedOnCloseDialogs.AddInside).
/// A click into it waits for the person's yes, as a click into a dialog that is a window does, while UI Automation still
/// reads that very dialog there; read gone (the person answered it by hand), the window is forgotten and a click goes as
/// before; not read, it still waits (nothing is supposed).
/// </summary>
[TestFixture]
public sealed class DrawnDialogAnswerTests
{
    private const string DialogId = "42.7.4.228";

    private const string Drawn =
        "{\"ok\":true,\"dialogs\":[{\"id\":\"" + DialogId + "\",\"title\":\"¿Quieres guardar tu trabajo?\","
        + "\"buttons\":[\"Guardar\",\"No guardar\",\"Cancelar\"],\"cancel\":\"Cancelar\"}]}";

    [TestCase("No guardar")]
    [TestCase("Guardar")]
    [TestCase("Cancelar")]
    [InteractiveDesktop]
    public void AnyButtonOfTheDrawnDialogStillThereWaitsForTheYes(string label)
    {
        (OperationResponse response, int acted, bool kept) = ClickInWindow(Drawn, label);

        Assert.Multiple(() =>
        {
            Assert.That(response.ErrorCode, Is.EqualTo("confirmation_required"));
            Assert.That(acted, Is.Zero, "nothing goes before the yes");
            Assert.That(kept, Is.True);
        });
    }

    [Test]
    [InteractiveDesktop]
    public void AnUnreadWindowStillWaitsForTheYes()
    {
        (OperationResponse response, int acted, bool kept) = ClickInWindow("{\"ok\":false,\"error\":\"inner_not_read\"}", "Guardar");

        Assert.Multiple(() =>
        {
            Assert.That(response.ErrorCode, Is.EqualTo("confirmation_required"));
            Assert.That(acted, Is.Zero);
            Assert.That(kept, Is.True, "nothing is supposed");
        });
    }

    // The person answered the dialog by hand: it is no longer drawn there, the window is forgotten and a click into it goes
    // as any click in that window goes.
    [Test]
    [InteractiveDesktop]
    public void AWindowWhoseDrawnDialogIsGoneIsForgottenAndTheClickGoes()
    {
        (OperationResponse response, int acted, bool kept) = ClickInWindow("{\"ok\":true,\"dialogs\":[]}", "Guardar");

        Assert.Multiple(() =>
        {
            Assert.That(response.ErrorCode, Is.Not.EqualTo("confirmation_required"));
            Assert.That(acted, Is.EqualTo(1));
            Assert.That(kept, Is.False);
        });
    }

    // APPC3 (RVA1 A2-5): the application built its dialog anew (another runtime id) and it still shows: it still waits for
    // the yes; the window is forgotten only when no modal drawn dialog with buttons is read there.
    [Test]
    [InteractiveDesktop]
    public void TheDrawnDialogBuiltAnewWithAnotherIdStillWaitsForTheYes()
    {
        (OperationResponse response, int acted, bool kept) = ClickInWindow(Drawn.Replace(DialogId, "42.7.4.999"), "Guardar");

        Assert.Multiple(() =>
        {
            Assert.That(response.ErrorCode, Is.EqualTo("confirmation_required"));
            Assert.That(acted, Is.Zero);
            Assert.That(kept, Is.True);
        });
    }

    // APPC3 (RVA1 A2-6): Enter or space in that window presses one of the drawn dialog's buttons: it waits for the yes
    // while the dialog shows or cannot be read; with none read there, the window is forgotten and the key is as any.
    [TestCase(Drawn, "enter", true, true)]
    [TestCase(Drawn, "space", true, true)]
    [TestCase("{\"ok\":false,\"error\":\"inner_not_read\"}", "enter", true, true)]
    [TestCase("{\"ok\":true,\"dialogs\":[]}", "enter", false, false)]
    [TestCase(Drawn, "tab", false, true)]
    [InteractiveDesktop]
    public void EnterOrSpaceInTheWindowWaitsForTheYesWhileTheDrawnDialogShows(string inner, string key, bool asks, bool kept)
    {
        nint window = CreateWindowEx(0x08000080, "STATIC", "cuadro.png - Editor", 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
        Assert.That(window, Is.Not.EqualTo((nint)0), $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
        AskedOnCloseDialogs.AddInside(window, Environment.ProcessId, DialogId);
        try
        {
            var adapter = new WindowsVisibleControlAdapter(new ByCommandWorker("{\"ok\":false}", inner), null, null);
            bool answered = ComputerUseSpeedTests.Pumped(() => adapter.KeyAnswersDestructiveDialogAsync(window, key, CancellationToken.None).AsTask());

            Assert.Multiple(() =>
            {
                Assert.That(answered, Is.EqualTo(asks));
                Assert.That(AskedOnCloseDialogs.InsideDialog(window) is not null, Is.EqualTo(kept));
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(window);
            _ = DestroyWindow(window);
        }
    }

    // A top-level window of this process (no owner, as an application's own window), kept for a dialog drawn inside it;
    // the look's worker answers the drawn dialogs with <paramref name="inner"/> and anything else with the window's view.
    private static (OperationResponse Response, int Acted, bool Kept) ClickInWindow(string inner, string label)
    {
        nint window = CreateWindowEx(0x08000080, "STATIC", "cuadro.png - Editor", 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
        Assert.That(window, Is.Not.EqualTo((nint)0), $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
        AskedOnCloseDialogs.AddInside(window, Environment.ProcessId, DialogId);
        try
        {
            string view = "{\"ok\":true,\"error\":\"\",\"hwnd\":" + (long)window + ",\"window\":\"cuadro.png - Editor\",\"controls\":["
                + string.Join(",", new[] { "Guardar", "No guardar", "Cancelar" }.Select((name, k) =>
                    "{\"kind\":\"Button\",\"name\":\"" + name + "\",\"id\":\"9." + k
                    + "\",\"state\":\"\",\"value\":null,\"rect\":{\"x\":10,\"y\":" + (10 + 30 * k) + ",\"w\":80,\"h\":24},\"repeated\":0}"))
                + "],\"controlCount\":3,\"focused\":null}";
            var worker = new ByCommandWorker(view, inner);
            var adapter = new WindowsVisibleControlAdapter(worker, null, null, requestedWindow: (_, _) => ValueTask.FromResult(window));
            _ = ComputerUseSpeedTests.Pumped(() => adapter.InvokeAsync(
                "input.visible.controls", JsonDocument.Parse("""{"application":"el editor"}""").RootElement.Clone(),
                CancellationToken.None).AsTask());
            int acted = 0;
            using var provider = new WindowsExternalCapabilityProvider([adapter], actRefused: (_, _) => { acted++; return true; });
            var handler = new ExternalCapabilityHandler("input.visible.click", provider);
            OperationResponse response = ComputerUseSpeedTests.Pumped(() => ClickThroughEngine(handler, label));
            return (response, acted, AskedOnCloseDialogs.InsideDialog(window) is not null);
        }
        finally
        {
            AskedOnCloseDialogs.Forget(window);
            _ = DestroyWindow(window);
        }
    }

    private static async Task<OperationResponse> ClickThroughEngine(IOperationHandler handler, string label)
    {
        string root = Path.Combine(Path.GetTempPath(), "baxy-drawn-dialog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using FileInvocationJournal journal = await FileInvocationJournal.OpenAsync(
                Path.Combine(root, "journal.jsonl"),
                new JournalHmacAuthenticator(RandomNumberGenerator.GetBytes(JournalHmacAuthenticator.KeyLength)));
            using var engine = new MissionEngine(new OperationRegistry([handler]), journal);
            var request = new OperationRequest(
                ProtocolTypes.OperationRequest,
                Guid.NewGuid().ToString("D"),
                Guid.NewGuid().ToString("D"),
                Guid.NewGuid().ToString("D"),
                "input.visible.click",
                JsonSerializer.SerializeToElement(new { consequence = (string?)null, label }));
            return await engine.ExecuteAsync(request, CancellationToken.None);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // Answers «innerdialogs» with what a case says and every other command with the window's view.
    private sealed class ByCommandWorker(string view, string inner) : IUiaWorker
    {
        public ValueTask PrewarmAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<JsonDocument?> SendAsync(string commandJson, TimeSpan timeout, CancellationToken cancellationToken) =>
            ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse(
                commandJson.Contains("\"cmd\":\"innerdialogs\"", StringComparison.Ordinal) ? inner : view));
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extendedStyle, string className, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint window);
}
