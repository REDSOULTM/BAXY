using System.Runtime.InteropServices;
using System.Text.Json;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// SEG8 (RVS5 A-1, A-2): la relectura de una ventana guardada por el cuadro que dibuja dentro. A-1: en una ventana grande
/// el recorrido de 30 ms tras el clic alcanza el cuadro, pero la relectura sin tope (antes de Intro, un texto, un clic del
/// puntero o un clic por etiqueta) no acababa en el segundo del anfitrión, que mataba el worker: «no leído» dejaba la
/// ventana guardada para siempre. A-2: una ventana ya guardada no se volvía a leer tras otro acto, así que un segundo
/// cuadro (otro id) no salía en el recibo. Ventanas propias fuera de la pantalla sin activarse; el worker y el teclado,
/// falsos: el worker contesta como el de verdad en una ventana grande (sin tope no acaba; con tope llega al cuadro que
/// alcanza, y al cuadro ya conocido va derecho).
/// </summary>
[TestFixture]
public sealed class DrawnDialogRereadTests
{
    private const string OwnerTitle = "BAXY SEG8 drawn owner";
    private const string FirstId = "42.8.1.101";
    private const string SecondId = "42.8.1.202";

    // A-1: contestado a mano el cuadro que el clic guardó, la relectura antes de Intro dice que se fue (el cuadro conocido
    // ya no está y nada lo sustituye dentro del tope): Intro va y la ventana se olvida, sin ninguna lectura sin tope.
    [Test]
    public void AnAnsweredDrawnDialogOfABigWindowIsForgottenBeforeTheNextEnter()
    {
        using var big = new BigWindow();
        big.Click();
        Assume.That(AskedOnCloseDialogs.InsideDialog(big.Owner), Is.EqualTo(FirstId), "the click's walk reached it");

        big.Worker.Shown = null;
        ExternalCapabilityReceipt? enter = big.Enter();

        Assert.Multiple(() =>
        {
            Assert.That(enter?.ErrorCode, Is.Not.EqualTo("dialog_press_unnamed"));
            Assert.That(AskedOnCloseDialogs.InsideDialog(big.Owner), Is.Null);
            Assert.That(big.Worker.Unbounded, Is.Zero, "no read walks the whole window");
        });
    }

    // A-1: mientras el cuadro sigue ahí, Intro se rechaza igual, cada vez, y sin lecturas sin tope (el worker no muere).
    [Test]
    public void AStillShownDrawnDialogOfABigWindowRefusesEnterWithNoUnboundedRead()
    {
        using var big = new BigWindow();
        big.Click();
        Assume.That(AskedOnCloseDialogs.InsideDialog(big.Owner), Is.EqualTo(FirstId));

        ExternalCapabilityReceipt?[] enters = [big.Enter(), big.Enter(), big.Enter()];

        Assert.Multiple(() =>
        {
            Assert.That(enters.Select(static enter => enter?.ErrorCode), Is.All.EqualTo("dialog_press_unnamed"));
            Assert.That(big.Worker.Unbounded, Is.Zero);
        });
    }

    // A-2: otro acto de BAXY en la ventana ya guardada (el clic en «No guardar» del primero) y la ventana pregunta otra vez
    // con otro cuadro (la segunda pestaña): se lee, se guarda ése y el recibo lo dice.
    [Test]
    public void ASecondDrawnDialogAfterAnotherActIsKeptAndTold()
    {
        using var big = new BigWindow();
        big.Click();
        Assume.That(AskedOnCloseDialogs.InsideDialog(big.Owner), Is.EqualTo(FirstId));

        big.Worker.Shown = SecondId;
        ExternalCapabilityReceipt second = big.Click();

        Assert.Multiple(() =>
        {
            Assert.That(AskedOnCloseDialogs.InsideDialog(big.Owner), Is.EqualTo(SecondId));
            Assert.That(second.Result!.Value.TryGetProperty("dialogWaiting", out JsonElement waiting), Is.True,
                second.Result!.Value.GetRawText());
            Assert.That(waiting.ValueKind == JsonValueKind.Object && waiting.GetProperty("title").GetString() == "Pestaña 2",
                Is.True);
        });
    }

    // A-2: el mismo cuadro, aún ahí tras el otro acto, ya se dijo: el recibo queda como estaba y la ventana sigue guardada.
    [Test]
    public void TheSameDrawnDialogAfterAnotherActIsNotToldAgain()
    {
        using var big = new BigWindow();
        big.Click();
        Assume.That(AskedOnCloseDialogs.InsideDialog(big.Owner), Is.EqualTo(FirstId));

        ExternalCapabilityReceipt again = big.Click();

        Assert.Multiple(() =>
        {
            Assert.That(again.Result!.Value.TryGetProperty("dialogWaiting", out _), Is.False);
            Assert.That(AskedOnCloseDialogs.InsideDialog(big.Owner), Is.EqualTo(FirstId));
        });
    }

    // A window acted on, whose drawn dialogs the worker answers as a big one's: Shown is the id of the dialog drawn there
    // now (null: none).
    private sealed class BigWindow : IDisposable
    {
        private static readonly JsonElement Clicked =
            JsonDocument.Parse("""{"version":1,"label":"Cerrar","surfaceChanged":true}""").RootElement.Clone();

        private readonly WindowsDesktopInteractionAdapter _desktop;

        internal BigWindow()
        {
            Owner = CreateWindowEx(0x08000080, "STATIC", OwnerTitle, 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
            Assert.That(Owner, Is.Not.EqualTo((nint)0), $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
            Visible = new WindowsVisibleControlAdapter(Worker, null, null) { PersonInputToProcessAgoMs = static _ => null };
            _desktop = new WindowsDesktopInteractionAdapter(
                new NoProcessRunner(), "folder.ps1", "file.ps1", "select.ps1", "keys.ps1", new FakeDesktopKeyboard(), Visible);
        }

        internal nint Owner { get; }

        internal BigWorker Worker { get; } = new();

        internal WindowsVisibleControlAdapter Visible { get; }

        internal ExternalCapabilityReceipt Click() => ComputerUseSpeedTests.Pumped(() =>
            Visible.WithProvokedDialogAsync(ExternalJson.Success("input.visible.click", Clicked, true), Owner,
                Environment.TickCount64 + WindowsVisibleControlAdapter.ProvokedDialogWaitMs).AsTask());

        internal ExternalCapabilityReceipt? Enter() =>
            ComputerUseSpeedTests.Pumped(() => _desktop.PreflightAsync("input.key.press",
                JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["key"] = "enter", ["window"] = (long)Owner }),
                CancellationToken.None).AsTask());

        public void Dispose()
        {
            AskedOnCloseDialogs.Forget(Owner);
            _ = DestroyWindow(Owner);
        }
    }

    // «innerdialogs» as the real worker answers it in a big window: with no budget the walk outlasts the host's second (no
    // answer, the host replaces the worker: counted); with one, the walk is cut after the dialog it reaches (partial), and
    // a dialog it already found (known) is read straight, or said gone.
    private sealed class BigWorker : IUiaWorker
    {
        internal string? Shown { get; set; } = FirstId;

        internal int Unbounded { get; private set; }

        public ValueTask PrewarmAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<JsonDocument?> SendAsync(string commandJson, TimeSpan timeout, CancellationToken cancellationToken)
        {
            using JsonDocument command = JsonDocument.Parse(commandJson);
            JsonElement root = command.RootElement;
            if (root.GetProperty("cmd").GetString() != "innerdialogs")
                return ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse("{\"ok\":false}"));
            if (!root.TryGetProperty("budgetMs", out _))
            {
                Unbounded++;
                return ValueTask.FromResult<JsonDocument?>(null);
            }

            string? known = root.TryGetProperty("known", out JsonElement id) ? id.GetString() : null;
            if (known is not null && known == Shown)
                return ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse("{\"ok\":true,\"dialogs\":[" + Dialog(known) + "]}"));
            string gone = known is not null ? ",\"gone\":true" : string.Empty;
            return ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse(Shown is null
                ? "{\"ok\":true,\"dialogs\":[],\"partial\":true" + gone + "}"
                : "{\"ok\":true,\"dialogs\":[" + Dialog(Shown) + "],\"partial\":true" + gone + "}"));
        }

        private static string Dialog(string id) =>
            "{\"id\":\"" + id + "\",\"title\":\"" + (id == FirstId ? "Pestaña 1" : "Pestaña 2")
            + "\",\"text\":\"¿Quieres guardar los cambios?\",\"buttons\":[\"Guardar\",\"No guardar\",\"Cancelar\"],"
            + "\"kinds\":[\"Text\",\"Button\"]}";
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
