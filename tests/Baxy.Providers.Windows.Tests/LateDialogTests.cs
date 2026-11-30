using System.Runtime.InteropServices;
using System.Text.Json;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// SEG6 (RVS4 N-1, N-2, N-3): el cuadro que llega tarde sobre la ventana del último clic o tecla de BAXY
/// (WindowsVisibleControlAdapter.LateDialogAsync). Uno que no es una pregunta («Guardar como», con su campo) se mira una
/// vez, no antes de cada tecla o texto (N-3); uno que sale después de que la persona tocara esa aplicación puede ser suyo
/// y no se guarda (N-2); y un clic por etiqueta sobre uno que sí espera una decisión espera el sí como sobre cualquier
/// cuadro guardado (N-1). Por la forma, nunca por las palabras. Ventanas propias fuera de la pantalla sin activarse; el
/// worker y el teclado, falsos.
/// </summary>
[TestFixture]
public sealed class LateDialogTests
{
    private const string OwnerTitle = "BAXY SEG6 late owner";
    private const string DialogTitle = "BAXY SEG6 late dialog";

    private static readonly (string Kind, string Name)[] SaveQuestion =
    [
        ("Text", "¿Quieres guardar los cambios?"),
        ("Button", "Sí"),
        ("Button", "No"),
        ("Button", "Cancelar"),
    ];

    private static readonly (string Kind, string Name)[] SaveAs =
    [
        ("Text", "Nombre:"),
        ("Edit", "Nombre"),
        ("Button", "Guardar"),
        ("Button", "Cancelar"),
    ];

    // N-3: el «Guardar como» que llegó tarde no es una pregunta; cada texto, Intro o espacio en él volvía a pedir su vista
    // (hasta 3 s cada una). Se mira una vez.
    [Test]
    public void ALateDialogThatAsksNoDecisionIsReadOnce()
    {
        using var late = new Late(SaveAs);
        late.Came = true;
        ExternalCapabilityReceipt? enter = late.Preflight("input.key.press", new() { ["key"] = "enter", ["window"] = (long)late.Owner });
        ExternalCapabilityReceipt? text = late.Preflight("input.text.type", new() { ["text"] = "informe", ["window"] = (long)late.Owner });
        ExternalCapabilityReceipt? again = late.Preflight("input.key.press", new() { ["key"] = "enter", ["window"] = (long)late.Owner });

        Assert.Multiple(() =>
        {
            Assert.That(new[] { enter?.ErrorCode, text?.ErrorCode, again?.ErrorCode }, Has.None.EqualTo("dialog_press_unnamed"));
            Assert.That(late.Worker.Commands.Count(static command => command.Contains("\"cmd\":\"view\"", StringComparison.Ordinal)),
                Is.EqualTo(1), "its view is read once");
        });
    }

    // N-2: la persona tocó la aplicación después del acto de BAXY (un Ctrl+S suyo): el cuadro que salió puede ser suyo, y su
    // Intro no se frena por él.
    [Test]
    public void ALateDialogAfterThePersonsOwnInputToItsApplicationIsNotKept()
    {
        using var late = new Late(SaveQuestion) { PersonInputAgoMs = 0 };
        late.Came = true;
        ExternalCapabilityReceipt? enter = late.Preflight("input.key.press", new() { ["key"] = "enter", ["window"] = (long)late.Owner });

        Assert.Multiple(() =>
        {
            Assert.That(enter?.ErrorCode, Is.Not.EqualTo("dialog_press_unnamed"));
            Assert.That(AskedOnCloseDialogs.Holds(late.Dialog), Is.False);
        });
    }

    // N-2: la entrada de la persona a esa aplicación antes del acto de BAXY no cuenta: el cuadro sigue siendo del acto.
    [Test]
    public void ThePersonsInputBeforeTheActLeavesTheLateDialogKept()
    {
        using var late = new Late(SaveQuestion) { PersonInputAgoMs = 60_000 };
        late.Came = true;
        ExternalCapabilityReceipt? enter = late.Preflight("input.key.press", new() { ["key"] = "enter", ["window"] = (long)late.Owner });

        Assert.That(enter?.ErrorCode, Is.EqualTo("dialog_press_unnamed"));
    }

    // SEG8 (RVS5 A-3): tras una tecla fuera del catálogo (sin espera: una flecha, F12) la hora del acto quedaba en −200, así
    // que cualquier entrada de la persona a esa aplicación, aunque fuera de antes, soltaba el cuadro tardío.
    [Test]
    public void ThePersonsInputBeforeAKeyOffTheCatalogLeavesTheLateDialogKept()
    {
        using var late = new Late(SaveQuestion, keyOffTheCatalog: true) { PersonInputAgoMs = 60_000 };
        late.Came = true;
        ExternalCapabilityReceipt? enter = late.Preflight("input.key.press", new() { ["key"] = "enter", ["window"] = (long)late.Owner });

        Assert.That(enter?.ErrorCode, Is.EqualTo("dialog_press_unnamed"));
    }

    // SEG8 (RVS5 N-1, N-9), límite escrito en las notas: sólo se mira la ventana del último acto de BAXY. Otro acto suyo en
    // otra ventana entre medias (un clic sin cuadro) la cambia, y el cuadro que llega tarde sobre la primera ya no se
    // mira: el Intro sobre ella va.
    [Test]
    public void AnotherActOfBaxyInBetweenLetsTheLateDialogGo()
    {
        using var late = new Late(SaveQuestion);
        nint other = CreateWindowEx(0x08000080, "STATIC", "BAXY SEG8 other window", 0x90000000u, -31000, -31000, 200, 100, 0, 0, 0, 0);
        try
        {
            _ = ComputerUseSpeedTests.Pumped(() =>
                late.Visible.WithProvokedDialogAsync(ExternalJson.Success("input.visible.click", Clicked, true), other,
                    Environment.TickCount64 + WindowsVisibleControlAdapter.ProvokedDialogWaitMs).AsTask());
            late.Came = true;
            ExternalCapabilityReceipt? enter = late.Preflight("input.key.press", new() { ["key"] = "enter", ["window"] = (long)late.Owner });

            Assert.Multiple(() =>
            {
                Assert.That(enter?.ErrorCode, Is.Not.EqualTo("dialog_press_unnamed"));
                Assert.That(AskedOnCloseDialogs.Holds(late.Dialog), Is.False);
            });
        }
        finally
        {
            _ = DestroyWindow(other);
        }
    }

    // N-1: un clic por etiqueta sobre un botón del cuadro tardío («No») iba sin el sí si el modelo no declaraba
    // consecuencia: el cuadro se mira también antes del clic, y sus botones esperan el sí.
    [Test]
    public void AClickByALabelOfALateDialogWaitsForTheYes()
    {
        using var late = new Late(SaveQuestion);
        late.Came = true;
        JsonElement click = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["label"] = "No", ["window"] = (long)late.Dialog });
        bool mayRaise = late.Visible.PreflightMayRaise("input.visible.click", click);
        ExternalCapabilityReceipt? before = ComputerUseSpeedTests.Pumped(() =>
            late.Visible.PreflightAsync("input.visible.click", click, CancellationToken.None).AsTask());

        Assert.Multiple(() =>
        {
            Assert.That(mayRaise, Is.True);
            Assert.That(before?.NeedsConfirmation, Is.True);
            Assert.That(AskedOnCloseDialogs.Holds(late.Dialog), Is.True);
        });
    }

    // N-1: sin cuadro tardío, el clic por etiqueta no pasa por la lectura previa (ningún coste nuevo).
    [Test]
    public void WithNoLateDialogAClickByALabelIsNotReadBefore()
    {
        using var late = new Late(SaveQuestion);
        JsonElement click = JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["label"] = "Ayuda", ["window"] = (long)late.Owner });

        Assert.That(late.Visible.PreflightMayRaise("input.visible.click", click), Is.False);
    }

    // A clicked window (the owner) after whose click no dialog came within the wait, and the dialog it owns, which is over
    // it once Came is set. With keyOffTheCatalog the act is a key that waited for nothing (readUntil 0), not a click.
    private sealed class Late : IDisposable
    {
        internal Late((string Kind, string Name)[] shown, bool keyOffTheCatalog = false)
        {
            Owner = CreateWindowEx(0x08000080, "STATIC", OwnerTitle, 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
            Dialog = CreateWindowEx(0x08000080, "STATIC", DialogTitle, 0x90000000u, -31000, -31000, 300, 120, Owner, 0, 0, 0);
            Assert.That(Owner != 0 && Dialog != 0, Is.True, $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
            Worker = new ComputerUsePerceptionTests.ScriptedUiaWorker(View(Dialog, shown));
            Visible = new WindowsVisibleControlAdapter(Worker, null, null)
            {
                ModalOver = window => Came && window == Owner ? Dialog : window,
                PersonInputToProcessAgoMs = _ => PersonInputAgoMs,
            };
            _ = ComputerUseSpeedTests.Pumped(() => keyOffTheCatalog
                ? Visible.WithProvokedDialogAsync(ExternalJson.Success("input.key.press", Pressed, true), Owner, 0).AsTask()
                : Visible.WithProvokedDialogAsync(ExternalJson.Success("input.visible.click", Clicked, true), Owner,
                    Environment.TickCount64 + WindowsVisibleControlAdapter.ProvokedDialogWaitMs).AsTask());
            Assume.That(AskedOnCloseDialogs.Holds(Dialog), Is.False, "it came after the wait");
            Desktop = new WindowsDesktopInteractionAdapter(
                new NoProcessRunner(), "folder.ps1", "file.ps1", "select.ps1", "keys.ps1", new FakeDesktopKeyboard(), Visible);
        }

        internal nint Owner { get; }

        internal nint Dialog { get; }

        internal bool Came { get; set; }

        // How long ago the person's last input reached the dialog's application; null: none (or not told).
        internal long? PersonInputAgoMs { get; init; }

        internal ComputerUsePerceptionTests.ScriptedUiaWorker Worker { get; }

        internal WindowsVisibleControlAdapter Visible { get; }

        private WindowsDesktopInteractionAdapter Desktop { get; }

        internal ExternalCapabilityReceipt? Preflight(string operation, Dictionary<string, object?> arguments) =>
            ComputerUseSpeedTests.Pumped(() => Desktop.PreflightAsync(operation,
                JsonSerializer.SerializeToElement(arguments), CancellationToken.None).AsTask());

        public void Dispose()
        {
            AskedOnCloseDialogs.Forget(Dialog);
            _ = DestroyWindow(Dialog);
            _ = DestroyWindow(Owner);
        }
    }

    private static readonly JsonElement Clicked =
        JsonDocument.Parse("""{"version":1,"label":"Cerrar","surfaceChanged":true}""").RootElement.Clone();

    private static readonly JsonElement Pressed = JsonDocument.Parse("""{"version":1,"key":"f12"}""").RootElement.Clone();

    private static string View(nint dialog, (string Kind, string Name)[] shown)
    {
        string controls = string.Join(",", shown.Select((control, k) =>
            "{\"kind\":\"" + control.Kind + "\",\"name\":" + JsonSerializer.Serialize(control.Name) + ",\"id\":\"9." + k
            + "\",\"state\":\"\",\"value\":null,\"rect\":{\"x\":10,\"y\":" + (10 + 30 * k) + ",\"w\":80,\"h\":24},\"repeated\":0}"));
        return "{\"ok\":true,\"error\":\"\",\"hwnd\":" + (long)dialog + ",\"window\":" + JsonSerializer.Serialize(DialogTitle)
            + ",\"controls\":[" + controls + "],\"controlCount\":" + shown.Length + ",\"focused\":null}";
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
