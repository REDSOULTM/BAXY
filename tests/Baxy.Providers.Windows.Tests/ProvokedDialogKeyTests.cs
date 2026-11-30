using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// TECLA1 (sobre SEG3): el cuadro «¿Guardar los cambios? Sí / No / Cancelar» que una ventana saca tras una TECLA de BAXY
/// (Ctrl+W, que cierra la pestaña o la ventana; Intro o espacio sobre su botón «Cerrar»; Escape) es el mismo que saca tras
/// un clic, y SEG3 sólo lo guardaba tras el clic: tras la tecla, ninguna guarda de seg1 valía (Intro pulsaba el «No» por
/// defecto) y el recibo no decía que la ventana seguía abierta con el cuadro esperando. Se guarda como el del cierre por la
/// misma condición de forma (WindowsVisibleControlAdapter.WithProvokedDialogAsync, vista por IViewedFields), nunca por sus
/// palabras. Una tecla sin cuadro deja el recibo como estaba y no espera más que antes cuando ya esperó a su ventana.
/// Ventanas propias fuera de la pantalla sin activarse; el worker y el teclado, falsos: nada llega al escritorio.
/// </summary>
[TestFixture]
public sealed class ProvokedDialogKeyTests
{
    private const string OwnerTitle = "BAXY TECLA1 fixture owner";
    private const string DialogTitle = "BAXY TECLA1 fixture dialog";

    private static readonly (string Kind, string Name)[] SaveQuestion =
    [
        ("Text", "¿Quieres guardar los cambios?"),
        ("Button", "Sí"),
        ("Button", "No"),
        ("Button", "Cancelar"),
    ];

    // Ctrl+W, a shortcut watched on its window (its witness: disabled under the dialog it raised); Intro, espacio and
    // Escape, plain keys to a window brought up for them.
    [TestCase("ctrl_w")]
    [TestCase("enter")]
    [TestCase("space")]
    [TestCase("escape")]
    public void ADecisionDialogThatCameOverTheKeysWindowIsKeptAndToldAsWaiting(string key)
    {
        Pressed pressed = AfterAKey(key, SaveQuestion);

        Assert.Multiple(() =>
        {
            Assert.That(pressed.Receipt.Verified, Is.True, pressed.Receipt.ErrorCode);
            Assert.That(pressed.Kept, Is.True, "kept as one BAXY provoked: every guard of seg1 holds for it");
            Assert.That(pressed.Receipt.Result!.Value.TryGetProperty("dialogWaiting", out JsonElement waiting), Is.True,
                pressed.Receipt.Result!.Value.GetRawText());
            if (waiting.ValueKind != JsonValueKind.Object)
                return;
            Assert.That(waiting.GetProperty("window").GetString(), Is.EqualTo(OwnerTitle));
            Assert.That(waiting.GetProperty("title").GetString(), Is.EqualTo(DialogTitle));
            Assert.That(waiting.GetProperty("text").GetString(), Is.EqualTo("¿Quieres guardar los cambios?"));
            Assert.That(waiting.GetProperty("buttons").EnumerateArray().Select(static b => b.GetString()),
                Is.EqualTo(new[] { "Sí", "No", "Cancelar" }));
            Assert.That(waiting.GetProperty("windowOpen").GetBoolean(), Is.True);
            Assert.That(waiting.GetProperty("processId").GetInt32(), Is.EqualTo(Environment.ProcessId));
            Assert.That(waiting.GetProperty("handle").GetInt64(), Is.EqualTo(pressed.Dialog));
            Assert.That(pressed.Receipt.Result!.Value.GetProperty("key").GetString(), Is.EqualTo(key), "what the key said stays");
            // What BAXY says is true: this was a key, not a click.
            // WIN6 (B1-bis of RVQ24): no title in the next; they stay in dialogWaiting. WIN6C (banco WIN6B, Alt+F4: «la
            // ventana se cerró» 6 of 20 with «the window in dialogWaiting.window is still open»): first that the window,
            // by its program beside the field, was not closed.
            Assert.That(pressed.Receipt.Result!.Value.GetProperty("next").GetString(), Does.StartWith(
                $"the window of {System.Diagnostics.Process.GetCurrentProcess().ProcessName} (in dialogWaiting.window) was "
                + "not closed: it is still open, and it answered this key with the dialog in dialogWaiting.title, which "
                + "waits for the person's answer; nothing it asks about was done yet")
                .And.Not.Contain(OwnerTitle).And.Not.Contain(DialogTitle));
            // F1 of VIVS1, after a key: Enter on it is refused before it is sent, as on a close's or a click's dialog.
            Assert.That(pressed.EnterRefused, Is.EqualTo("dialog_press_unnamed"));
        });
    }

    // The same form as after a click: a dialog that takes a text or a choice («Guardar como») or asks nothing to decide
    // (one button) is handled as always.
    [Test]
    public void ADialogThatTakesATextAfterAKeyIsNotKept()
    {
        Pressed pressed = AfterAKey("ctrl_w", [("Text", "Nombre:"), ("Edit", "Nombre"), ("Button", "Guardar"), ("Button", "Cancelar")]);

        Assert.Multiple(() =>
        {
            Assert.That(pressed.Kept, Is.False);
            Assert.That(pressed.Receipt.Result!.Value.TryGetProperty("dialogWaiting", out _), Is.False);
        });
    }

    [Test]
    public void ADialogWithOneButtonAfterAKeyIsNotKept()
    {
        Pressed pressed = AfterAKey("enter", [("Text", "Se terminó."), ("Button", "Aceptar")]);

        Assert.That(pressed.Kept, Is.False);
    }

    // Lo pedido que no se rompe: sin cuadro, el recibo de la tecla es el de antes, byte a byte, y una tecla que ya esperó a su
    // ventana (un atajo, leído hasta 1 s por su testigo) lee la superficie modal una vez, sin pausa. El recibo y el tiempo se
    // comparan con los de la misma prueba sobre el código de seg3c (el commit de la prueba roja).
    [TestCase("ctrl_w")]
    [TestCase("enter")]
    public void AKeyWithNoDialogLeavesItsReceiptAsItWas(string key)
    {
        Pressed none = AfterAKey(key, SaveQuestion, dialogCame: false);

        Assert.Multiple(() =>
        {
            Assert.That(none.Receipt.Verified, Is.True, none.Receipt.ErrorCode);
            Assert.That(none.Kept, Is.False);
            Assert.That(none.Receipt.Result!.Value.TryGetProperty("dialogWaiting", out _), Is.False);
        });
        // Measured against the same test on seg3c's code (the red commit): the receipt and the time.
        TestContext.Out.WriteLine($"TECLA1 {key} sin cuadro: {none.ElapsedMs} ms, {none.ModalReads} lecturas de la superficie "
            + $"modal; recibo {none.Receipt.Result!.Value.GetRawText()}");
    }

    [Test]
    public void AShortcutThatAlreadyWaitedForItsWindowReadsItsDialogOnceWithNoPause()
    {
        Pressed none = AfterAKey("ctrl_w", SaveQuestion, dialogCame: false);

        Assert.That(none.ModalReads, Is.LessThanOrEqualTo(1), "the shortcut's witness already waited past the dialog's time");
    }

    // Any other key moves or edits inside its window: no pause for a dialog, its window read once.
    [TestCase("arrow_down")]
    [TestCase("tab")]
    public void AKeyThatMovesInsideTheWindowReadsItsDialogOnceWithNoPause(string key)
    {
        Pressed none = AfterAKey(key, SaveQuestion, dialogCame: false);

        Assert.Multiple(() =>
        {
            Assert.That(none.Receipt.Verified, Is.True, none.Receipt.ErrorCode);
            Assert.That(none.ModalReads, Is.LessThanOrEqualTo(1));
            Assert.That(none.Receipt.Result!.Value.TryGetProperty("dialogWaiting", out _), Is.False);
        });
        TestContext.Out.WriteLine($"TECLA1 {key} sin cuadro: {none.ElapsedMs} ms, {none.ModalReads} lecturas de la superficie modal");
    }

    // Refused before it went (the window in front runs above BAXY): nothing is read, as a click that did nothing.
    [Test]
    public void AKeyThatWentNowhereReadsNoDialog()
    {
        Pressed pressed = AfterAKey("ctrl_w", SaveQuestion, refusedBefore: true);

        Assert.Multiple(() =>
        {
            Assert.That(pressed.Kept, Is.False);
            Assert.That(pressed.ModalReads, Is.Zero);
        });
    }

    // SEG5 (RVS3 A-1): el «¿Guardar?» que la aplicación dibuja dentro de la ventana de la tecla (sin ventana propia: el
    // Bloc de notas y Paint de Windows 11, tras Ctrl+W o Intro sobre su «Cerrar»): la misma lectura que tras un clic, por
    // el mismo camino (WithProvokedDialogAsync): se guarda como esa ventana y el recibo lo dice; Intro sobre ella se rechaza.
    private const string DrawnId = "42.9.4.228";

    private const string DrawnSave =
        "{\"ok\":true,\"dialogs\":[{\"id\":\"" + DrawnId + "\",\"title\":\"¿Quieres guardar los cambios?\","
        + "\"buttons\":[\"Guardar\",\"No guardar\",\"Cancelar\"],\"kinds\":[\"Text\",\"Button\"]}]}";

    [TestCase("ctrl_w")]
    [TestCase("enter")]
    [TestCase("space")]
    public void ADialogDrawnInsideTheKeysWindowIsKeptAndToldAsWaiting(string key)
    {
        Pressed pressed = AfterAKey(key, SaveQuestion, dialogCame: false, drawn: DrawnSave);

        Assert.Multiple(() =>
        {
            Assert.That(pressed.Receipt.Verified, Is.True, pressed.Receipt.ErrorCode);
            Assert.That(pressed.DrawnKept, Is.EqualTo(DrawnId), "kept as the window it is drawn in, as a close's");
            Assert.That(pressed.Receipt.Result!.Value.TryGetProperty("dialogWaiting", out JsonElement waiting), Is.True,
                pressed.Receipt.Result!.Value.GetRawText());
            if (waiting.ValueKind != JsonValueKind.Object)
                return;
            Assert.That(waiting.GetProperty("window").GetString(), Is.EqualTo(OwnerTitle));
            Assert.That(waiting.GetProperty("title").GetString(), Is.EqualTo("¿Quieres guardar los cambios?"));
            Assert.That(waiting.GetProperty("buttons").EnumerateArray().Select(static b => b.GetString()),
                Is.EqualTo(new[] { "Guardar", "No guardar", "Cancelar" }));
            Assert.That(waiting.GetProperty("handle").GetInt64(), Is.EqualTo(pressed.Owner), "the App checks it as a close's");
            Assert.That(pressed.Receipt.Result!.Value.GetProperty("key").GetString(), Is.EqualTo(key), "what the key said stays");
            Assert.That(pressed.EnterRefused, Is.EqualTo("dialog_press_unnamed"));
            // SEG7 (RVS4 N-7 con SEG5): by the path an Enter takes (PreflightAsync), which reads the drawn dialog still there.
            Assert.That(pressed.InnerReadsByTheEnter, Is.EqualTo(1));
        });
    }

    // Una tecla fuera del catálogo (se mueve o edita dentro de su ventana) no espera ningún cuadro: tampoco lee el dibujado.
    [TestCase("arrow_down")]
    [TestCase("tab")]
    public void AKeyOffTheCatalogReadsNoDrawnDialog(string key)
    {
        Pressed pressed = AfterAKey(key, SaveQuestion, dialogCame: false, drawn: DrawnSave);

        Assert.Multiple(() =>
        {
            Assert.That(pressed.InnerReads, Is.Zero);
            Assert.That(pressed.DrawnKept, Is.Null);
            Assert.That(pressed.Receipt.Result!.Value.TryGetProperty("dialogWaiting", out _), Is.False);
        });
    }

    private sealed record Pressed(
        ExternalCapabilityReceipt Receipt, bool Kept, string? EnterRefused, int ModalReads, long ElapsedMs, long Dialog,
        long Owner = 0, string? DrawnKept = null, int InnerReads = 0, int InnerReadsByTheEnter = 0);

    // The key's window (in front for a shortcut, brought up for a plain key) and, over it once the key went when
    // dialogCame, a dialog it owns (its modal surface, by the seam the visible adapter reads it through), whose controls
    // the worker answers for any look.
    private static Pressed AfterAKey(string key, (string Kind, string Name)[] shown, bool dialogCame = true,
        bool refusedBefore = false, string? drawn = null)
    {
        nint owner = CreateWindowEx(0x08000080, "STATIC", OwnerTitle, 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
        nint dialog = CreateWindowEx(0x08000080, "STATIC", DialogTitle, 0x90000000u, -31000, -31000, 300, 120, owner, 0, 0, 0);
        Assert.That(owner != 0 && dialog != 0, Is.True, $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
        // The key's window is asked whether it responds before anything goes (VisibleControlSurface.NotResponding): after
        // other tests this thread may have pumped nothing for 5 s, which Windows calls hung.
        while (PeekMessage(out PumpedMessage message, 0, 0, 0, 1))
            _ = DispatchMessage(message);
        try
        {
            string controls = string.Join(",", shown.Select((control, k) =>
                "{\"kind\":\"" + control.Kind + "\",\"name\":" + JsonSerializer.Serialize(control.Name) + ",\"id\":\"9." + k
                + "\",\"state\":\"\",\"value\":null,\"rect\":{\"x\":10,\"y\":" + (10 + 30 * k) + ",\"w\":80,\"h\":24},\"repeated\":0}"));
            var scripted = new ComputerUsePerceptionTests.ScriptedUiaWorker(
                "{\"ok\":true,\"error\":\"\",\"hwnd\":" + (long)dialog + ",\"window\":" + JsonSerializer.Serialize(DialogTitle)
                + ",\"controls\":[" + controls + "],\"controlCount\":" + shown.Length + ",\"focused\":null}");
            var worker = new DrawnOrScripted(scripted, drawn);
            int modalReads = 0;
            FakeDesktopKeyboard? sentBy = null;
            var visible = new WindowsVisibleControlAdapter(worker, null, null)
            {
                ModalOver = window =>
                {
                    // SEG4 (RVS3 A-2): the dialog already over the window is read once before the key (no pause); what
                    // is counted is what is read after it.
                    if (sentBy is { Chords.Count: > 0 })
                        modalReads++;
                    return dialogCame && sentBy is { Chords.Count: > 0 } && window == owner ? dialog : window;
                },
            };
            // A shortcut's witness: its window turned disabled under the dialog it raised (none came: as it was).
            var before = new WindowWitness(OwnerTitle, true, ((long)owner).ToString(System.Globalization.CultureInfo.InvariantCulture), owner);
            bool shortcut = key.StartsWith("ctrl_", StringComparison.Ordinal);
            var keyboard = new FakeDesktopKeyboard
            {
                Front = new DesktopForeground(owner, Environment.ProcessId, OwnerTitle),
                FrontProcess = "testhost",
                WitnessBefore = shortcut ? before : null,
                WitnessAfter = shortcut ? (dialogCame ? before with { Enabled = false, Front = dialog } : before) : null,
                Raised = shortcut && dialogCame ? new RaisedWindow(dialog, DialogTitle) : null,
                FrontAbove = refusedBefore ? "input_window_above_baxy" : null,
            };
            sentBy = keyboard;
            if (shortcut)
                keyboard.Holding.Add(owner);
            var desktop = new WindowsDesktopInteractionAdapter(
                new NoProcessRunner(), "folder.ps1", "file.ps1", "select.ps1", "keys.ps1", keyboard,
                visible);
            var clock = Stopwatch.StartNew();
            ExternalCapabilityReceipt receipt = ComputerUseSpeedTests.Pumped(() => desktop.InvokeAsync(
                "input.key.press", JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["key"] = key,
                    ["window"] = (long)owner,
                }), CancellationToken.None).AsTask());
            long elapsed = clock.ElapsedMilliseconds;
            bool kept = AskedOnCloseDialogs.Holds(dialog);
            int readAfterTheKey = modalReads;
            int innerAfterTheKey = worker.InnerReads;
            string? refused = ComputerUseSpeedTests.Pumped(() => desktop.PreflightAsync("input.key.press",
                JsonSerializer.SerializeToElement(new Dictionary<string, object?>
                {
                    ["key"] = "enter",
                    ["window"] = (long)(drawn is null ? dialog : owner),
                }), CancellationToken.None).AsTask())?.ErrorCode;
            return new Pressed(receipt, kept, refused, readAfterTheKey, elapsed, (long)dialog, (long)owner,
                AskedOnCloseDialogs.InsideDialog(owner), innerAfterTheKey, worker.InnerReads - innerAfterTheKey);
        }
        finally
        {
            AskedOnCloseDialogs.Forget(owner);
            AskedOnCloseDialogs.Forget(dialog);
            _ = DestroyWindow(dialog);
            _ = DestroyWindow(owner);
        }
    }

    // SEG5: «innerdialogs» answers the drawn dialogs a case gives (none read without one: as a worker that cannot read
    // them); anything else goes to the scripted worker, in its order.
    private sealed class DrawnOrScripted(ComputerUsePerceptionTests.ScriptedUiaWorker scripted, string? drawn) : IUiaWorker
    {
        internal int InnerReads { get; private set; }

        public ValueTask PrewarmAsync(CancellationToken cancellationToken) => scripted.PrewarmAsync(cancellationToken);

        public ValueTask<JsonDocument?> SendAsync(string commandJson, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (!commandJson.Contains("\"cmd\":\"innerdialogs\"", StringComparison.Ordinal))
                return scripted.SendAsync(commandJson, timeout, cancellationToken);
            InnerReads++;
            return ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse(drawn ?? "{\"ok\":false}"));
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

    [StructLayout(LayoutKind.Sequential)]
    private struct PumpedMessage
    {
        public nint Window;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", EntryPoint = "PeekMessageW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out PumpedMessage message, nint window, uint first, uint last, uint remove);

    [DllImport("user32.dll", EntryPoint = "DispatchMessageW", ExactSpelling = true)]
    private static extern nint DispatchMessage(in PumpedMessage message);
}
