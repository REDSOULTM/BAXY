using System.Runtime.InteropServices;
using System.Text.Json;
using Baxy.Core.Operations;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// SEG1 (RVG14 sobre cand-166): una tecla, un texto tecleado o un clic «donde esté el puntero» que cae sobre el cuadro
/// con que una aplicación contestó al propio cierre de BAXY (AskedOnCloseDialogs: su respuesta decide si el trabajo se
/// guarda o se pierde) pulsa el botón que tenga el foco, el de por defecto, el de la letra o el que está debajo del
/// puntero: nunca uno que la persona nombrara. Se rechaza antes de cualquier efecto; los botones del cuadro se
/// pulsan por su etiqueta (input.visible.click, que espera el sí de esa misma etiqueta). Por el adaptador real, con su
/// lectura de controles real, ventanas propias como el cuadro (fuera de la pantalla, sin activarse) y teclado y worker
/// falsos: nada llega al escritorio.
/// </summary>
[TestFixture]
public sealed class UnnamedDialogPressTests
{
    private const string Refused = "dialog_press_unnamed";

    private static readonly (string Kind, string Name)[] SaveDialog =
    [
        ("Text", "¿Quieres guardar los cambios en Sin título?"),
        ("Button", "Guardar"),
        ("Button", "No guardar"),
        ("Button", "Cancelar"),
    ];

    // input.text.type (RVG14 §2.1): por SendInput, con el cuadro delante, cada espacio pulsa el botón con el foco y una
    // letra el botón cuya tecla de acceso es; en cand-166 nada lo miraba.
    [TestCase("hola mundo")]
    [TestCase("n")]
    public void ATextTypedIntoTheDialogBaxysCloseProvokedIsRefused(string text)
    {
        Sent sent = SendTo(SaveDialog, "input.text.type",
            dialog => new Dictionary<string, object?> { ["text"] = text, ["window"] = (long)dialog }, askedOnClose: true);

        Assert.Multiple(() =>
        {
            Assert.That(sent.Receipt.ErrorCode, Is.EqualTo(Refused));
            Assert.That(sent.Receipt.EffectMayHaveOccurred, Is.False);
            Assert.That(sent.Keyboard.Texts, Is.Empty);
            Assert.That(sent.Keyboard.Chords, Is.Empty);
        });
    }

    // Guarda (regresión que evita el acotado): el cuadro «Reemplazar» del Bloc de notas clásico (Ctrl+H) es una ventana
    // con dueño, título «Reemplazar» y botón «Reemplazar»; teclear lo que se busca allí no contesta a ningún cierre.
    [Test]
    public void ATextIntoAFindAndReplaceDialogGoesAsAlways()
    {
        Sent sent = SendTo(
            [("Text", "Buscar:"), ("Button", "Buscar siguiente"), ("Button", "Reemplazar"), ("Button", "Reemplazar todo"),
                ("Button", "Cancelar")],
            "input.text.type", dialog => new Dictionary<string, object?> { ["text"] = "hola", ["window"] = (long)dialog });

        Assert.That(sent.Receipt.ErrorCode, Is.Not.EqualTo(Refused));
    }

    // N1 (RVG14): Enter con un «onto» que el núcleo deja ir («Guardar») va sin pregunta y, en cand-166, el prevuelo del
    // proveedor lo hacía preguntar; ahora no se envía: el foco puede estar en «No guardar».
    [TestCase("""{"key":"enter","onto":"Guardar"}""")]
    [TestCase("""{"key":"space"}""")]
    public void AKeyOnTheDialogBaxysCloseProvokedIsRefused(string arguments)
    {
        Sent sent = SendTo(SaveDialog, "input.key.press", dialog => Named(arguments, dialog), askedOnClose: true);

        Assert.Multiple(() =>
        {
            Assert.That(sent.Receipt.ErrorCode, Is.EqualTo(Refused));
            Assert.That(sent.Keyboard.Chords, Is.Empty);
        });
    }

    // «haz clic» (input.pointer.control click) pulsa lo que esté debajo del puntero y no se retenía.
    [Test]
    public void AClickWhereThePointerIsOverTheDialogBaxysCloseProvokedIsRefused()
    {
        Sent sent = SendTo(SaveDialog, "input.pointer.control",
            _ => new Dictionary<string, object?> { ["action"] = "click" }, askedOnClose: true, pointerOnDialog: true);

        Assert.That(sent.Receipt.ErrorCode, Is.EqualTo(Refused));
    }

    // Guardas: lo mismo fuera de un cuadro que pierde va como siempre (aquí el teclado falso lo acepta, o falta el script
    // del clic, que en la prueba no existe): no se rechaza nada que no caiga en un cuadro así.
    [Test]
    public void ATextIntoAnOrdinaryWindowGoesAsAlways()
    {
        Sent sent = SendTo(SaveDialog, "input.text.type",
            dialog => new Dictionary<string, object?> { ["text"] = "hola", ["window"] = (long)dialog }, owned: false);

        Assert.That(sent.Receipt.ErrorCode, Is.Not.EqualTo(Refused));
    }

    [Test]
    public void ATextIntoADialogThatAsksToDestroyNothingGoesAsAlways()
    {
        Sent sent = SendTo([("Text", "Escribe el nombre del archivo"), ("Button", "Aceptar"), ("Button", "Cancelar")],
            "input.text.type", dialog => new Dictionary<string, object?> { ["text"] = "hola", ["window"] = (long)dialog });

        Assert.That(sent.Receipt.ErrorCode, Is.Not.EqualTo(Refused));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void AClickWhereThePointerIsElsewhereGoesAsAlways(bool askedOnClose)
    {
        Sent sent = SendTo(SaveDialog, "input.pointer.control",
            _ => new Dictionary<string, object?> { ["action"] = "click" }, askedOnClose: askedOnClose,
            pointerOnDialog: false, owned: askedOnClose);

        Assert.That(sent.Receipt.ErrorCode, Is.EqualTo("desktop_interaction_script_missing"));
    }

    [Test]
    public void AMoveOfThePointerOverTheDialogGoesAsAlways()
    {
        Sent sent = SendTo(SaveDialog, "input.pointer.control",
            _ => new Dictionary<string, object?> { ["action"] = "move_center" }, askedOnClose: true, pointerOnDialog: true);

        Assert.That(sent.Receipt.ErrorCode, Is.EqualTo("desktop_interaction_script_missing"));
    }

    // SEG2 (RVS1 A-4): lo que el rechazo le dice al modelo es verdad de cada entrada que rechaza: no se envió nada, iba al
    // cuadro con que la aplicación contestó al cierre y un botón de ese cuadro se pulsa sólo por su etiqueta. SEG1 decía
    // además que pulsaría «el botón que tenga el foco o esté bajo el puntero, no uno nombrado», que no es cierto de un
    // texto que quizá no pulse nada ni de un Enter con un «onto» que el modelo sí nombró.
    [TestCase("input.text.type", """{"text":"hola mundo"}""")]
    [TestCase("input.key.press", """{"key":"enter","onto":"Guardar"}""")]
    [TestCase("input.pointer.control", """{"action":"click"}""")]
    public void TheRefusalSaysOnlyWhatIsTrueOfEveryInputItRefuses(string operation, string arguments)
    {
        Sent sent = SendTo(SaveDialog, operation, dialog => Named(arguments, dialog), askedOnClose: true,
            pointerOnDialog: true);

        Assert.That(sent.Receipt.Result?.GetProperty("next").GetString(), Is.EqualTo(
            "nothing was sent: this would land on the application's dialog that waits for the person's answer, where a "
            + "button is pressed only by its label, with " + WireNames.Of("input.visible.click")));
    }

    // SEG2 (RVS1 A-5): el texto y el clic también se rechazan en la lectura de antes de la pregunta, no sólo Enter y
    // espacio. El núcleo la hace siempre que la llamada pediría el «sí» (el clic donde esté el puntero, K-1) y su fallo
    // antes de cualquier efecto contesta sin preguntar (MissionEngine, InvocationRiskTests
    // ATargetThatIsNotThereFailsWithoutAskingForAYes); un texto no pide el «sí» en modo normal. Así nadie oye una pregunta
    // por algo que luego se rechaza.
    [TestCase("input.text.type", """{"text":"hola mundo"}""")]
    [TestCase("input.pointer.control", """{"action":"click"}""")]
    [TestCase("input.key.press", """{"key":"enter"}""")]
    public void TheReadBeforeTheQuestionEndsTheInputAsTheRefusal(string operation, string arguments)
    {
        InvocationPreflightResult read = Around(SaveDialog, askedOnClose: true, pointerOnDialog: true, owned: true,
            (adapter, dialog) => new ExternalCapabilityHandler(operation, new ReadOnly(adapter)).PreflightAsync(
                JsonSerializer.SerializeToElement(Named(arguments, dialog)), CancellationToken.None).AsTask());

        Assert.That(read.Failure?.ErrorCode, Is.EqualTo(Refused));
    }

    private sealed class ReadOnly(WindowsDesktopInteractionAdapter adapter) : IExternalCapabilityProvider
    {
        public ValueTask<ExternalCapabilityReceipt> InvokeAsync(
            string operation, JsonElement arguments, CancellationToken cancellationToken) =>
            throw new AssertionException("a read runs nothing");

        public ValueTask<ExternalCapabilityReceipt?> PreflightAsync(
            string operation, JsonElement arguments, CancellationToken cancellationToken) =>
            adapter.PreflightAsync(operation, arguments, cancellationToken);
    }

    private static Dictionary<string, object?> Named(string arguments, nint dialog)
    {
        using JsonDocument parsed = JsonDocument.Parse(arguments);
        var named = new Dictionary<string, object?>();
        foreach (JsonProperty property in parsed.RootElement.EnumerateObject())
            named[property.Name] = property.Value.GetString();
        named["window"] = (long)dialog;
        return named;
    }

    private sealed record Sent(ExternalCapabilityReceipt Receipt, FakeDesktopKeyboard Keyboard);

    // An owned window (a dialog, as F013 tells it) or one that is not, with the controls the worker answers for it;
    // kept as one BAXY's close provoked when askedOnClose. The adapter runs the act itself (InvokeAsync).
    private static Sent SendTo(
        (string Kind, string Name)[] shown,
        string operation,
        Func<nint, Dictionary<string, object?>> arguments,
        bool askedOnClose = false,
        bool pointerOnDialog = false,
        bool owned = true)
    {
        var keyboard = new FakeDesktopKeyboard();
        ExternalCapabilityReceipt receipt = Around(shown, askedOnClose, pointerOnDialog, owned,
            (adapter, dialog) => adapter.InvokeAsync(
                operation, JsonSerializer.SerializeToElement(arguments(dialog)), CancellationToken.None).AsTask(),
            keyboard);
        return new Sent(receipt, keyboard);
    }

    // The windows, the worker and the adapter of SendTo, for any call of the adapter's.
    private static T Around<T>(
        (string Kind, string Name)[] shown,
        bool askedOnClose,
        bool pointerOnDialog,
        bool owned,
        Func<WindowsDesktopInteractionAdapter, nint, Task<T>> act,
        FakeDesktopKeyboard? keyboard = null)
    {
        nint owner = CreateWindowEx(0x08000080, "STATIC", "BAXY SEG1 fixture owner", 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
        nint dialog = CreateWindowEx(0x08000080, "STATIC", "Bloc de notas", 0x90000000u, -31000, -31000, 300, 120, owned ? owner : 0, 0, 0, 0);
        Assert.That(owner != 0 && dialog != 0, Is.True, $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
        if (askedOnClose)
            AskedOnCloseDialogs.Add(dialog, Environment.ProcessId);
        try
        {
            string controls = string.Join(",", shown.Select((control, k) =>
                "{\"kind\":\"" + control.Kind + "\",\"name\":" + JsonSerializer.Serialize(control.Name) + ",\"id\":\"9." + k
                + "\",\"state\":\"\",\"value\":null,\"rect\":{\"x\":10,\"y\":" + (10 + 30 * k) + ",\"w\":80,\"h\":24},\"repeated\":0}"));
            var worker = new ViewWorker(
                "{\"ok\":true,\"error\":\"\",\"hwnd\":" + (long)dialog + ",\"window\":\"Bloc de notas\",\"controls\":["
                + controls + "],\"controlCount\":" + shown.Length + ",\"focused\":null}");
            var adapter = new WindowsDesktopInteractionAdapter(
                new NoProcessRunner(), "folder.ps1", "file.ps1", "select.ps1", "keys.ps1",
                keyboard ?? new FakeDesktopKeyboard(), new WindowsVisibleControlAdapter(worker, null, null))
            {
                PointerRoot = () => pointerOnDialog ? dialog : owner,
            };
            return ComputerUseSpeedTests.Pumped(() => act(adapter, dialog));
        }
        finally
        {
            AskedOnCloseDialogs.Forget(dialog);
            _ = DestroyWindow(dialog);
            _ = DestroyWindow(owner);
        }
    }

    // The worker: the focus is not read (a close's dialog holds whatever has it); any look, the dialog's controls.
    private sealed class ViewWorker(string view) : IUiaWorker
    {
        public ValueTask<JsonDocument?> SendAsync(string commandJson, TimeSpan timeout, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse(
                commandJson.Contains("\"cmd\":\"focuskind\"", StringComparison.Ordinal)
                    ? """{"ok":false,"error":"focus_not_found"}"""
                    : view));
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
