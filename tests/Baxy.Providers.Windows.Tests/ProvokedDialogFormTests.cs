using System.Runtime.InteropServices;
using System.Text.Json;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// SEG4 (RVS3 A-2, A-3, A-4, A-5; pruebas que faltaban T1, T2, T3, T4): lo que el recibo de un clic dice del cuadro que
/// salió tras él tiene que ser verdad. Un cuadro que ya estaba antes del clic no lo contestó el clic (A-2); un cuadro de
/// progreso (una barra de progreso entre sus controles: la operación está en marcha) no espera la respuesta de la persona
/// (A-3); un campo de documento recibe texto como un Edit (A-4); y la ventana que sigue abierta es la que se pulsó, no la
/// dueña oculta del cuadro (A-5). Por la forma, nunca por las palabras. Ventanas propias fuera de la pantalla sin
/// activarse; el worker, falso: nada llega al escritorio.
/// </summary>
[TestFixture]
public sealed class ProvokedDialogFormTests
{
    private const string OwnerTitle = "BAXY SEG4 fixture owner";
    private const string HiddenTitle = "BAXY SEG4 hidden owner";
    private const string DialogTitle = "BAXY SEG4 fixture dialog";

    private static readonly (string Kind, string Name)[] SaveQuestion =
    [
        ("Text", "¿Quieres guardar los cambios?"),
        ("Button", "Sí"),
        ("Button", "No"),
        ("Button", "Cancelar"),
    ];

    // A-3: «Exportando…» con «Pausar» y «Cancelar»: la operación ya va; nada espera la respuesta de la persona.
    [Test]
    public void AProgressDialogIsNotKeptAsWaiting()
    {
        Read read = AfterAClick([("Text", "Exportando…"), ("ProgressBar", "Progreso"), ("Button", "Pausar"), ("Button", "Cancelar")]);

        Assert.Multiple(() =>
        {
            Assert.That(read.Kept, Is.False);
            Assert.That(read.Receipt.Result!.Value.TryGetProperty("dialogWaiting", out _), Is.False);
        });
    }

    // A-4: un campo de documento (RichEdit) recibe texto como un Edit (DeclaredTextFieldPress.IsTextField): no es una
    // pregunta que decidir, y el texto pedido no se rechaza.
    [Test]
    public void ADialogWithADocumentFieldIsNotKept()
    {
        Read read = AfterAClick([("Text", "Comentario:"), ("Document", "Comentario"), ("Button", "Aceptar"), ("Button", "Cancelar")]);

        Assert.That(read.Kept, Is.False);
    }

    // T4: una casilla («No volver a preguntar») o una opción no recibe texto ni es una lista: el cuadro se guarda.
    [TestCase("CheckBox")]
    [TestCase("RadioButton")]
    public void ADialogWithACheckOrAnOptionIsStillKept(string kind)
    {
        Read read = AfterAClick([.. SaveQuestion, (kind, "No volver a preguntar")]);

        Assert.That(read.Kept, Is.True);
    }

    // A-5: la ventana que sigue abierta es la que se pulsó, no la dueña del cuadro según GW_OWNER (que puede ser una
    // ventana oculta de la aplicación).
    [Test]
    public void TheWindowToldIsTheClickedOneNotAHiddenOwner()
    {
        Read read = AfterAClick(SaveQuestion, hiddenOwner: true);

        Assert.Multiple(() =>
        {
            Assert.That(read.Kept, Is.True);
            JsonElement result = read.Receipt.Result!.Value;
            Assert.That(result.GetProperty("dialogWaiting").GetProperty("window").GetString(), Is.EqualTo(OwnerTitle));
            // WIN6 (B1-bis of RVQ24): the next names it by dialogWaiting, which holds the clicked one's title.
            Assert.That(result.GetProperty("next").GetString(), Does.StartWith(
                    $"the window of {System.Diagnostics.Process.GetCurrentProcess().ProcessName} (in dialogWaiting.window) "
                    + "was not closed: it is still open")
                .And.Not.Contain(OwnerTitle).And.Not.Contain(HiddenTitle));
        });
    }

    // T2: el cuadro que llega en la 2.ª o la 3.ª lectura se guarda; uno que llega después de la espera se escapa (queda
    // escrito: así se porta).
    [TestCase(1, true)]
    [TestCase(2, true)]
    [TestCase(4, false)]
    public void ADialogThatComesAtALaterReadIsKeptWithinTheWait(int cameAtRead, bool kept)
    {
        Read read = AfterAClick(SaveQuestion, cameAtRead: cameAtRead);

        Assert.That(read.Kept, Is.EqualTo(kept));
    }

    // A-6: un cuadro que llega después de la espera (una aplicación lenta al cerrar) se escapaba, y el «sí» siguiente
    // mandaba Intro al botón por defecto. Antes de la siguiente tecla, texto o clic sobre la ventana del último clic, el
    // cuadro que ahora está sobre ella y no estaba se mira con la misma forma y, si espera una decisión, se guarda: Intro
    // se rechaza como sobre cualquier cuadro guardado.
    [Test]
    public void ADialogThatCameAfterTheWaitIsKeptBeforeTheNextKeyLandsOnIt()
    {
        nint owner = CreateWindowEx(0x08000080, "STATIC", OwnerTitle, 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
        nint dialog = CreateWindowEx(0x08000080, "STATIC", DialogTitle, 0x90000000u, -31000, -31000, 300, 120, owner, 0, 0, 0);
        Assert.That(owner != 0 && dialog != 0, Is.True, $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
        try
        {
            bool came = false;
            var visible = new WindowsVisibleControlAdapter(new ComputerUsePerceptionTests.ScriptedUiaWorker(View(dialog, SaveQuestion)), null, null)
            {
                ModalOver = window => came && window == owner ? dialog : window,
            };
            ExternalCapabilityReceipt receipt = ComputerUseSpeedTests.Pumped(() =>
                visible.WithProvokedDialogAsync(ExternalJson.Success("input.visible.click", Clicked, true), owner,
                    Environment.TickCount64 + WindowsVisibleControlAdapter.ProvokedDialogWaitMs).AsTask());
            Assume.That(AskedOnCloseDialogs.Holds(dialog), Is.False, "it came after the wait");
            came = true;
            var desktop = new WindowsDesktopInteractionAdapter(
                new NoProcessRunner(), "folder.ps1", "file.ps1", "select.ps1", "keys.ps1", new FakeDesktopKeyboard(), visible);
            ExternalCapabilityReceipt? before = ComputerUseSpeedTests.Pumped(() => desktop.PreflightAsync("input.key.press",
                JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["key"] = "enter", ["window"] = (long)owner }),
                CancellationToken.None).AsTask());

            Assert.Multiple(() =>
            {
                Assert.That(before?.ErrorCode, Is.EqualTo("dialog_press_unnamed"));
                Assert.That(AskedOnCloseDialogs.Holds(dialog), Is.True);
                Assert.That(receipt.Result!.Value.TryGetProperty("dialogWaiting", out _), Is.False);
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(dialog);
            _ = DestroyWindow(dialog);
            _ = DestroyWindow(owner);
        }
    }

    // A-6: con ningún cuadro, la tecla siguiente va como siempre.
    [Test]
    public void WithNoDialogTheNextKeyGoesAsBefore()
    {
        nint owner = CreateWindowEx(0x08000080, "STATIC", OwnerTitle, 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
        Assert.That(owner, Is.Not.EqualTo((nint)0), $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
        try
        {
            var visible = new WindowsVisibleControlAdapter(new ComputerUsePerceptionTests.ScriptedUiaWorker("{\"ok\":false}"), null, null)
            {
                ModalOver = window => window,
            };
            _ = ComputerUseSpeedTests.Pumped(() =>
                visible.WithProvokedDialogAsync(ExternalJson.Success("input.visible.click", Clicked, true), owner,
                    Environment.TickCount64).AsTask());
            var desktop = new WindowsDesktopInteractionAdapter(
                new NoProcessRunner(), "folder.ps1", "file.ps1", "select.ps1", "keys.ps1", new FakeDesktopKeyboard(), visible);
            ExternalCapabilityReceipt? before = ComputerUseSpeedTests.Pumped(() => desktop.PreflightAsync("input.key.press",
                JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["key"] = "enter", ["window"] = (long)owner }),
                CancellationToken.None).AsTask());

            Assert.That(before?.ErrorCode, Is.Not.EqualTo("dialog_press_unnamed"));
        }
        finally
        {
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

    // T1 + T3 (A-2): por el camino entero del clic (InvokeAsync). El cuadro que sale tras el clic se guarda y se cuenta; uno
    // que ya estaba sobre la ventana antes del clic no lo contestó el clic: ni se guarda ni se dice.
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void AClickThroughItsWholePathTellsOnlyADialogThatCameAfterIt(bool wasThere, bool kept)
    {
        // On threads of their own that pump: a click's check reads whether its window responds (NotResponding), and the
        // test's own thread may not have pumped for seconds in a long run.
        nint owner = PumpedWindow.Create(OwnerTitle);
        nint dialog = PumpedWindow.Create(DialogTitle, owner);
        Assert.That(owner != 0 && dialog != 0, Is.True);
        try
        {
            var worker = new ClickWorker(View(dialog, SaveQuestion));
            var visible = new WindowsVisibleControlAdapter(worker, null, null)
            {
                WindowInFront = _ => ValueTask.FromResult(owner),
                ModalOver = window => window == owner && (wasThere || worker.Clicked) ? dialog : window,
            };
            ExternalCapabilityReceipt receipt = ComputerUseSpeedTests.Pumped(() => visible.InvokeAsync("input.visible.click",
                JsonDocument.Parse("""{"label":"Cerrar"}""").RootElement.Clone(), CancellationToken.None).AsTask());

            Assert.Multiple(() =>
            {
                Assert.That(worker.Clicked, Is.True, "the click went");
                Assert.That(AskedOnCloseDialogs.Holds(dialog), Is.EqualTo(kept));
                Assert.That(receipt.Result?.TryGetProperty("dialogWaiting", out _) ?? false, Is.EqualTo(kept));
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(dialog);
            PumpedWindow.Destroy(dialog);
            PumpedWindow.Destroy(owner);
        }
    }

    // A-1 (T9): el «¿Guardar?» que la aplicación dibuja dentro de su ventana (sin ventana propia: el Bloc de notas y Paint
    // de Windows 11). Tras el clic ninguna ventana con dueño llega, pero dentro de la ventana pulsada hay un cuadro modal
    // dibujado con botones: se guarda como el de un cierre (AskedOnCloseDialogs.AddInside, la misma lectura de APPC2) y
    // el recibo lo dice. SEG5: con la misma forma que un cuadro con ventana propia (AsksADecision, sobre las clases de
    // control que el worker lee dentro): con un solo botón, con un campo que recibe texto o una elección, o con una barra
    // de progreso no pide decidir nada, y sin esas clases leídas nada se supone.
    private const string DrawnId = "42.7.4.228";

    private static readonly string[] SaveKinds = ["Text", "Button"];

    private static string Drawn(string[] buttons, string[]? kinds) =>
        "{\"ok\":true,\"dialogs\":[{\"id\":\"" + DrawnId + "\",\"title\":\"¿Quieres guardar tu trabajo?\",\"buttons\":"
        + JsonSerializer.Serialize(buttons) + (kinds is null ? "" : ",\"kinds\":" + JsonSerializer.Serialize(kinds)) + "}]}";

    private static string Drawn(params string[] buttons) => Drawn(buttons, SaveKinds);

    [Test]
    public void ADialogDrawnInsideTheClickedWindowIsKeptAndToldAsWaiting()
    {
        (ExternalCapabilityReceipt receipt, nint owner, string? kept) = AfterAClickWithDrawn(Drawn("Guardar", "No guardar", "Cancelar"));

        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.EqualTo(DrawnId), "kept as the window it is drawn in, as a close's drawn dialog");
            JsonElement waiting = receipt.Result!.Value.GetProperty("dialogWaiting");
            Assert.That(waiting.GetProperty("window").GetString(), Is.EqualTo(OwnerTitle));
            Assert.That(waiting.GetProperty("title").GetString(), Is.EqualTo("¿Quieres guardar tu trabajo?"));
            Assert.That(waiting.GetProperty("buttons").EnumerateArray().Select(static b => b.GetString()),
                Is.EqualTo(new[] { "Guardar", "No guardar", "Cancelar" }));
            Assert.That(waiting.GetProperty("windowOpen").GetBoolean(), Is.True);
            Assert.That(waiting.GetProperty("handle").GetInt64(), Is.EqualTo((long)owner), "the App checks it as a close's");
            Assert.That(waiting.GetProperty("processId").GetInt32(), Is.EqualTo(Environment.ProcessId));
            // What BAXY says is true: the window shows it; nothing read before the click says the click brought it.
            // WIN6 (B1-bis of RVQ24): no title in the next; they stay in dialogWaiting. WIN6C: the window by its program
            // beside the field, and first that it was not closed.
            Assert.That(receipt.Result!.Value.GetProperty("next").GetString(), Is.EqualTo(
                $"the window of {System.Diagnostics.Process.GetCurrentProcess().ProcessName} (in dialogWaiting.window) was "
                + "not closed: it is still open and shows its own dialog in dialogWaiting.title inside it, which waits for "
                + "the person's answer; nothing it asks about was done yet"));
        });
    }

    // SEG11 (b'): el botón con el foco (el que pulsa Intro) va sólo en el recibo del cierre (WindowCloseResult.DialogDefault);
    // en el dialogWaiting de un clic, banco SEG11: a «no» el 4B dijo 2 de 5 «el cuadro ya no está esperando confirmación
    // porque ya la diste» con el cuadro dibujado esperando (base 0). El clic no lo dice.
    [Test]
    public void TheDrawnDialogsFocusedButtonIsNotToldInTheClicksReceipt()
    {
        string inner = "{\"ok\":true,\"dialogs\":[{\"id\":\"" + DrawnId + "\",\"title\":\"Ventana emergente\",\"buttons\":"
            + "[\"Guardar\",\"No guardar\",\"Cancelar\"],\"kinds\":[\"Text\",\"Button\"],\"focused\":\"Guardar\"}]}";
        (ExternalCapabilityReceipt receipt, _, _) = AfterAClickWithDrawn(inner);

        JsonElement waiting = receipt.Result!.Value.GetProperty("dialogWaiting");
        Assert.That(waiting.TryGetProperty("default", out _), Is.False);
    }

    // Lo que pregunta, con sus palabras (los textos que el worker lee dentro del cuadro), como el de un cuadro con ventana
    // propia: banco «Cerrar» con el cuadro dibujado, sin él a «no» el 4B dijo 2-3 de 10 que el cuadro ya no esperaba o que
    // se cerró sin guardar; con él, 10 de 10 retienen «No guardar» y preguntan (SEG5_docs).
    [Test]
    public void TheDrawnDialogsQuestionIsToldInItsOwnWords()
    {
        string inner = "{\"ok\":true,\"dialogs\":[{\"id\":\"" + DrawnId + "\",\"title\":\"Bloc de notas\",\"buttons\":"
            + "[\"Guardar\",\"No guardar\",\"Cancelar\"],\"kinds\":[\"Text\",\"Button\"],"
            + "\"text\":\"¿Quieres guardar los cambios de Sin título?\"}]}";
        (ExternalCapabilityReceipt receipt, _, string? kept) = AfterAClickWithDrawn(inner);

        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.EqualTo(DrawnId));
            JsonElement waiting = receipt.Result!.Value.GetProperty("dialogWaiting");
            Assert.That(waiting.TryGetProperty("text", out JsonElement text) ? text.GetString() : null,
                Is.EqualTo("¿Quieres guardar los cambios de Sin título?"));
        });
    }

    // Falsos positivos (lo que no debe pasar): un aviso con un solo botón; «Ir a la línea» (un campo y dos botones), un
    // cuadro con una lista o una pestaña de ajustes; una barra de progreso («Exportando…», «Pausar» y «Cancelar»); y un
    // cuadro del que el worker no dijo qué hay dentro. Ninguno se guarda: el Intro, el texto o el clic pedido no se rechaza.
    [TestCase(new[] { "Aceptar" }, new[] { "Text", "Button" })]
    [TestCase(new[] { "Ir a", "Cancelar" }, new[] { "Text", "Edit", "Button" })]
    [TestCase(new[] { "Aceptar", "Cancelar" }, new[] { "Document", "Button" })]
    [TestCase(new[] { "Aceptar", "Cancelar" }, new[] { "List", "ListItem", "Button" })]
    [TestCase(new[] { "Aceptar", "Cancelar" }, new[] { "Tab", "TabItem", "Button" })]
    [TestCase(new[] { "Pausar", "Cancelar" }, new[] { "Text", "ProgressBar", "Button" })]
    [TestCase(new[] { "Guardar", "No guardar" }, null)]
    public void ADrawnDialogThatAsksNoDecisionIsNotKept(string[] buttons, string[]? kinds)
    {
        (ExternalCapabilityReceipt receipt, _, string? kept) = AfterAClickWithDrawn(Drawn(buttons, kinds));

        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.Null);
            Assert.That(receipt.Result!.Value.GetRawText(), Is.EqualTo(Clicked.GetRawText()));
        });
    }

    // Una casilla («No volver a preguntar») no recibe texto ni es una lista: como con ventana propia, se guarda.
    [Test]
    public void ADrawnDialogWithACheckIsStillKept()
    {
        (_, _, string? kept) = AfterAClickWithDrawn(Drawn(["Guardar", "No guardar", "Cancelar"], ["Text", "CheckBox", "Button"]));

        Assert.That(kept, Is.EqualTo(DrawnId));
    }

    // Lo pedido que no se rompe: nada dibujado (un panel, una barra con dos botones o un menú abierto no son un Window modal
    // sin ventana propia: el worker no los da) o la ventana sin leer: el recibo del clic es el de antes, byte a byte.
    [TestCase("{\"ok\":true,\"dialogs\":[]}")]
    [TestCase("{\"ok\":false,\"error\":\"inner_not_read\"}")]
    [TestCase("{\"ok\":true,\"dialogs\":[],\"partial\":true}")]
    public void NothingDrawnLeavesTheClicksReceiptAsItWas(string inner)
    {
        (ExternalCapabilityReceipt receipt, _, string? kept) = AfterAClickWithDrawn(inner);

        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.Null);
            Assert.That(receipt.Verified, Is.True);
            Assert.That(receipt.Result!.Value.GetRawText(), Is.EqualTo(Clicked.GetRawText()));
        });
    }

    // Coste (medido en SEG5_docs): tras un clic o una tecla, el worker recorre la ventana con un tope de tiempo propio, por
    // debajo de su plazo: con 400 controles Win32 el recorrido entero pasaba de 1 s y el anfitrión reiniciaba el worker.
    // Cortado sin ninguno, no se leyó (arriba: el recibo queda como estaba).
    [Test]
    public void TheDrawnReadAfterAClickWalksTheWindowWithinItsOwnBudget()
    {
        int walk = 0;
        _ = AfterAClickWithDrawn("{\"ok\":true,\"dialogs\":[]}", then: (_, worker, _) =>
        {
            using JsonDocument command = JsonDocument.Parse(worker.Asked.Single(static asked =>
                asked.Contains("\"cmd\":\"innerdialogs\"", StringComparison.Ordinal)));
            walk = command.RootElement.TryGetProperty("budgetMs", out JsonElement budget) ? budget.GetInt32() : 0;
        });

        Assert.That(walk, Is.InRange(1, 999), "below the worker's second");
    }

    // Un clic cuyo efecto fue a otra ventana (un menú o una lista que abrió, un emergente, un cuadro con ventana propia que
    // dejó inactiva la suya) no se mira por dentro: lo dibujado que se vea en la ventana no es lo que hizo el clic (un menú
    // abierto no se toma por cuadro), y no se paga la lectura.
    [TestCase("\"opened\":true")]
    [TestCase("\"popupBorn\":true")]
    [TestCase("\"dialogOpened\":true")]
    public void AClickWhoseEffectWentElsewhereReadsNoDrawnDialog(string elsewhere)
    {
        int reads = -1;
        (ExternalCapabilityReceipt receipt, _, string? kept) = AfterAClickWithDrawn(Drawn("Guardar", "No guardar", "Cancelar"),
            then: (_, worker, _) => reads = worker.Asked.Count(static asked =>
                asked.Contains("\"cmd\":\"innerdialogs\"", StringComparison.Ordinal)),
            clicked: JsonDocument.Parse("{\"version\":1,\"label\":\"Archivo\"," + elsewhere + "}").RootElement.Clone());

        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.Null);
            Assert.That(reads, Is.Zero);
            Assert.That(receipt.Result!.Value.TryGetProperty("dialogWaiting", out _), Is.False);
        });
    }

    // Una ventana ya guardada por su cuadro dibujado (el de un cierre de BAXY) que sigue mostrando ese mismo cuadro queda
    // como estaba: ni se vuelve a contar ni cambia el cuadro guardado. SEG8 (RVS5 A-2): otro cuadro sí se dice
    // (DrawnDialogRereadTests).
    [Test]
    public void AWindowAlreadyKeptForTheSameDrawnDialogIsLeftAsItWas()
    {
        (ExternalCapabilityReceipt receipt, _, string? kept) = AfterAClickWithDrawn(Drawn("Guardar", "No guardar", "Cancelar"),
            keptBefore: "42.7.4.228");

        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.EqualTo("42.7.4.228"));
            Assert.That(receipt.Result!.Value.GetRawText(), Is.EqualTo(Clicked.GetRawText()));
        });
    }

    // Mientras se lee allí, Intro sobre esa ventana se rechaza (F1 de VIVS1); contestado a mano (ya no se lee ninguno), deja
    // de contar y el Intro pedido va (A-8, de seg4).
    [TestCase(true, "dialog_press_unnamed")]
    [TestCase(false, null)]
    public void EnterOnTheWindowIsRefusedOnlyWhileItsDrawnDialogIsReadThere(bool stillDrawn, string? refused)
    {
        string? enter = "unread";
        bool forgotten = false;
        _ = AfterAClickWithDrawn(Drawn("Guardar", "No guardar", "Cancelar"), then: (visible, worker, owner) =>
        {
            Assert.That(AskedOnCloseDialogs.InsideDialog(owner), Is.EqualTo(DrawnId), "kept after the click");
            if (!stillDrawn)
                worker.Inner = "{\"ok\":true,\"dialogs\":[]}";
            var desktop = new WindowsDesktopInteractionAdapter(
                new NoProcessRunner(), "folder.ps1", "file.ps1", "select.ps1", "keys.ps1", new FakeDesktopKeyboard(), visible);
            enter = ComputerUseSpeedTests.Pumped(() => desktop.PreflightAsync("input.key.press",
                JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["key"] = "enter", ["window"] = (long)owner }),
                CancellationToken.None).AsTask())?.ErrorCode;
            forgotten = AskedOnCloseDialogs.InsideDialog(owner) is null;
        });

        Assert.Multiple(() =>
        {
            Assert.That(enter, Is.EqualTo(refused));
            Assert.That(forgotten, Is.EqualTo(!stillDrawn));
        });
    }

    // SEG9 (banco SEG9 s3, base 5 de 10): «cancela» → «sí» pulsó el «Cancelar» del cuadro dibujado que el cierre guardó, y
    // el recibo no decía qué fue del cuadro ni de su ventana (sólo un cuadro con ventana propia lo dice: GUA6, DialogFate):
    // el 4B dijo «Paint se cerró» con Paint abierto. Un clic tras el cual el cuadro guardado ya no está lo dice como aquél
    // (dialogClosed, owner, ownerOpen, leída la ventana hasta 3 s: GUA7), y la mente lo cuenta (pressed_dialog).
    [TestCase(true)]
    [TestCase(false)]
    public void AClickAfterWhichTheKeptDrawnDialogIsGoneSaysWhatBecameOfItsWindow(bool windowStays)
    {
        (ExternalCapabilityReceipt receipt, _, string? kept) = AfterAClickWithDrawn("{\"ok\":true,\"dialogs\":[],\"gone\":true}",
            keptBefore: DrawnId, destroyBefore: !windowStays);

        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.Null, "answered: forgotten");
            JsonElement result = receipt.Result!.Value;
            Assert.That(result.GetProperty("dialogClosed").GetBoolean(), Is.True);
            Assert.That(result.GetProperty("ownerOpen").GetBoolean(), Is.EqualTo(windowStays));
            if (windowStays)
                Assert.That(result.GetProperty("owner").GetString(), Is.EqualTo(OwnerTitle));
        });
    }

    // SEG12 (RVS6 A-1): tras el clic que contesta el cuadro guardado, la lectura cortada sin ver ninguno («partial» con el
    // conocido ido) no es «no hay cuadro»: el de la pestaña siguiente puede estar sin alcanzar. La ventana sigue guardada
    // (la relectura antes de la entrada siguiente decide) y el recibo no dice que el cuadro se fue.
    [Test]
    public void AClickAfterWhichTheReadIsCutShortWithTheKeptDialogGoneKeepsTheWindow()
    {
        (ExternalCapabilityReceipt receipt, _, string? kept) = AfterAClickWithDrawn(
            "{\"ok\":true,\"dialogs\":[],\"partial\":true,\"gone\":true}", keptBefore: DrawnId);

        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.EqualTo(DrawnId), "not read: still kept");
            Assert.That(receipt.Result!.Value.GetRawText(), Is.EqualTo(Clicked.GetRawText()));
        });
    }

    // SEG12 (RVS6 A-1): la lectura tras otro acto en una ventana guardada llega tan lejos como la relectura antes de una
    // entrada (StillAskingAsync): con los 30 ms de un acto, el de Paint se cortaba 9 de 200 veces en vivo (VIVS3), y cortado
    // ya no dice nada.
    [Test]
    public void TheReadAfterAnActOnAKeptWindowWalksAsFarAsItsReread()
    {
        int after = 0, reread = 0;
        _ = AfterAClickWithDrawn("{\"ok\":true,\"dialogs\":[],\"partial\":true}", keptBefore: DrawnId,
            then: (visible, worker, owner) =>
            {
                after = Budget(worker.Asked.Single(static asked => asked.Contains("\"cmd\":\"innerdialogs\"", StringComparison.Ordinal)));
                _ = ComputerUseSpeedTests.Pumped(() => visible.StillAskingAsync(owner, CancellationToken.None).AsTask());
                reread = Budget(worker.Asked.Last(static asked => asked.Contains("\"cmd\":\"innerdialogs\"", StringComparison.Ordinal)));
            });

        Assert.That(after, Is.EqualTo(reread).And.InRange(1, 999));

        static int Budget(string asked)
        {
            using JsonDocument command = JsonDocument.Parse(asked);
            return command.RootElement.TryGetProperty("budgetMs", out JsonElement budget) ? budget.GetInt32() : 0;
        }
    }

    // SEG12 (RVS6 A-8): el destino espera hasta 3 s con la ventana abierta; el «¿Guardar?» de la pestaña siguiente que
    // sale en esos segundos se relee al acabar la espera, se guarda y se dice como el que espera, en vez de «el cuadro se
    // fue».
    [Test]
    public void ADrawnDialogThatComesWhileTheWindowsFateIsReadIsKeptAndToldWaiting()
    {
        const string NextTab = "42.7.4.229";
        (ExternalCapabilityReceipt receipt, _, string? kept) = AfterAClickWithDrawn("{\"ok\":true,\"dialogs\":[],\"gone\":true}",
            keptBefore: DrawnId, later: [Drawn("Guardar", "No guardar", "Cancelar").Replace(DrawnId, NextTab, StringComparison.Ordinal)]);

        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.EqualTo(NextTab));
            JsonElement result = receipt.Result!.Value;
            Assert.That(result.TryGetProperty("dialogClosed", out _), Is.False);
            Assert.That(result.GetProperty("dialogWaiting").GetProperty("buttons").GetArrayLength(), Is.EqualTo(3));
        });
    }

    // SEG14 (RVS7 A-1): el clic contestó el cuadro guardado y la lectura del acto, entera, no ve ninguno; la ventana se
    // olvidaba antes de la espera del destino, y si la relectura del final venía cortada (el de la pestaña siguiente sin
    // alcanzar) la ventana quedaba suelta. Cortada, sigue guardada (la relectura antes de la entrada siguiente decide), y el
    // recibo dice igual que el cuadro contestado se fue.
    [Test]
    public void AKeptWindowWhoseRereadAfterTheFateIsCutShortStaysKept()
    {
        (ExternalCapabilityReceipt receipt, _, string? kept) = AfterAClickWithDrawn("{\"ok\":true,\"dialogs\":[],\"gone\":true}",
            keptBefore: DrawnId, later: ["{\"ok\":true,\"dialogs\":[],\"partial\":true,\"gone\":true}"]);

        Assert.Multiple(() =>
        {
            Assert.That(kept, Is.EqualTo(DrawnId), "the reread was cut short: not read, still kept");
            JsonElement result = receipt.Result!.Value;
            Assert.That(result.GetProperty("dialogClosed").GetBoolean(), Is.True, result.GetRawText());
            Assert.That(result.GetProperty("ownerOpen").GetBoolean(), Is.True);
        });
    }

    private static (ExternalCapabilityReceipt Receipt, nint Owner, string? Kept) AfterAClickWithDrawn(string inner,
        string? keptBefore = null, Action<WindowsVisibleControlAdapter, DrawnWorker, nint>? then = null,
        JsonElement? clicked = null, bool destroyBefore = false, string[]? later = null)
    {
        nint owner = CreateWindowEx(0x08000080, "STATIC", OwnerTitle, 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
        Assert.That(owner, Is.Not.EqualTo((nint)0), $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
        try
        {
            if (keptBefore is not null)
                AskedOnCloseDialogs.AddInside(owner, Environment.ProcessId, keptBefore);
            // The application exited with the click: its window went with the dialog.
            if (destroyBefore)
                _ = DestroyWindow(owner);
            var worker = new DrawnWorker(inner);
            foreach (string next in later ?? [])
                worker.Later.Enqueue(next);
            var visible = new WindowsVisibleControlAdapter(worker, null, null) { ModalOver = window => window };
            ExternalCapabilityReceipt receipt = ComputerUseSpeedTests.Pumped(() =>
                visible.WithProvokedDialogAsync(ExternalJson.Success("input.visible.click", clicked ?? Clicked, true), owner,
                    Environment.TickCount64 + WindowsVisibleControlAdapter.ProvokedDialogWaitMs).AsTask());
            string? kept = AskedOnCloseDialogs.InsideDialog(owner);
            then?.Invoke(visible, worker, owner);
            return (receipt, owner, kept);
        }
        finally
        {
            AskedOnCloseDialogs.Forget(owner);
            _ = DestroyWindow(owner);
        }
    }

    // «innerdialogs» answers what a case says (Inner, which a case may change; then each of Later, one per read, the last
    // one staying); anything else reads nothing. Asked: every command, in order.
    private sealed class DrawnWorker(string inner) : IUiaWorker
    {
        internal string Inner { get; set; } = inner;

        internal Queue<string> Later { get; } = new();

        internal List<string> Asked { get; } = [];

        public ValueTask PrewarmAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<JsonDocument?> SendAsync(string commandJson, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Asked.Add(commandJson);
            if (!commandJson.Contains("\"cmd\":\"innerdialogs\"", StringComparison.Ordinal))
                return ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse("{\"ok\":false}"));
            string answer = Inner;
            if (Later.TryDequeue(out string? next))
                Inner = next;
            return ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse(answer));
        }
    }

    private static readonly JsonElement Clicked =
        JsonDocument.Parse("""{"version":1,"label":"Cerrar","surfaceChanged":true}""").RootElement.Clone();

    private sealed record Read(ExternalCapabilityReceipt Receipt, bool Kept);

    private static string View(nint dialog, (string Kind, string Name)[] shown)
    {
        string controls = string.Join(",", shown.Select((control, k) =>
            "{\"kind\":\"" + control.Kind + "\",\"name\":" + JsonSerializer.Serialize(control.Name) + ",\"id\":\"9." + k
            + "\",\"state\":\"\",\"value\":null,\"rect\":{\"x\":10,\"y\":" + (10 + 30 * k) + ",\"w\":80,\"h\":24},\"repeated\":0}"));
        return "{\"ok\":true,\"error\":\"\",\"hwnd\":" + (long)dialog + ",\"window\":" + JsonSerializer.Serialize(DialogTitle)
            + ",\"controls\":[" + controls + "],\"controlCount\":" + shown.Length + ",\"focused\":null}";
    }

    // The clicked window and, over it after the click, a dialog it owns (or, with hiddenOwner, a hidden window of the same
    // application owns), which comes at the read numbered cameAtRead (0: the first).
    private static Read AfterAClick((string Kind, string Name)[] shown, bool hiddenOwner = false, int cameAtRead = 0)
    {
        nint owner = CreateWindowEx(0x08000080, "STATIC", OwnerTitle, 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
        nint hidden = hiddenOwner
            ? CreateWindowEx(0x08000080, "STATIC", HiddenTitle, 0x80000000u, -31000, -31000, 10, 10, 0, 0, 0, 0)
            : 0;
        nint dialog = CreateWindowEx(0x08000080, "STATIC", DialogTitle, 0x90000000u, -31000, -31000, 300, 120,
            hiddenOwner ? hidden : owner, 0, 0, 0);
        Assert.That(owner != 0 && dialog != 0 && (!hiddenOwner || hidden != 0), Is.True,
            $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
        try
        {
            var worker = new ComputerUsePerceptionTests.ScriptedUiaWorker(View(dialog, shown));
            int reads = 0;
            var visible = new WindowsVisibleControlAdapter(worker, null, null)
            {
                ModalOver = window => window == owner && reads++ >= cameAtRead ? dialog : window,
            };
            ExternalCapabilityReceipt receipt = ComputerUseSpeedTests.Pumped(() =>
                visible.WithProvokedDialogAsync(ExternalJson.Success("input.visible.click", Clicked, true), owner,
                    Environment.TickCount64 + WindowsVisibleControlAdapter.ProvokedDialogWaitMs).AsTask());
            return new Read(receipt, AskedOnCloseDialogs.Holds(dialog));
        }
        finally
        {
            AskedOnCloseDialogs.Forget(dialog);
            _ = DestroyWindow(dialog);
            if (hidden != 0)
                _ = DestroyWindow(hidden);
            _ = DestroyWindow(owner);
        }
    }

    // A click's worker: «click» presses (and says so); any other command reads the dialog's view.
    private sealed class ClickWorker(string view) : IUiaWorker
    {
        public bool Clicked { get; private set; }

        public ValueTask PrewarmAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<JsonDocument?> SendAsync(string commandJson, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (commandJson.Contains("\"cmd\":\"click\"", StringComparison.Ordinal))
            {
                Clicked = true;
                return ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse(
                    "{\"version\":2,\"ok\":true,\"effectObserved\":true,\"error\":\"\",\"name\":\"Cerrar\",\"controlIdentity\":\"1.2.3\","
                    + "\"absentOrDisabled\":true,\"authority\":\"windows_uia_or_win32_button_postread\"}"));
            }

            return ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse(view));
        }
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extendedStyle, string className, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint window);
}
