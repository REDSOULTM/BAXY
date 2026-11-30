using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// SEG7 (fusión de `seg5` y `seg4b`): lo que ninguna de las dos ramas pudo probar sola. El cuadro que la aplicación dibuja
/// dentro de su ventana tras un clic (SEG5, RVS3 A-1) junto a lo que `seg4b` cerró de RVS4: la ventana guardada por él
/// sigue guardada si se minimiza y se restaura (B-2) y deja de contar contestado (A-8); la lectura del dibujado no pisa
/// el cuadro tardío (N-1/N-2/N-3), y un dibujado que llega tarde no se mira (límite escrito); y lo que el worker da como
/// campo dentro de un dibujado sigue la regla de sólo lectura de N-4. Ventanas propias fuera de la pantalla sin
/// activarse; el worker y el teclado, falsos, salvo la última, que pregunta al worker de verdad por controles propios.
/// </summary>
[TestFixture]
public sealed class DrawnDialogMergeTests
{
    private const string OwnerTitle = "BAXY SEG7 drawn owner";
    private const string DialogTitle = "BAXY SEG7 late dialog";
    private const string DrawnId = "42.9.7.228";

    private const string DrawnSave =
        "{\"ok\":true,\"dialogs\":[{\"id\":\"" + DrawnId + "\",\"title\":\"Bloc de notas\",\"text\":\"¿Quieres guardar los cambios?\","
        + "\"buttons\":[\"Guardar\",\"No guardar\",\"Cancelar\"],\"kinds\":[\"Text\",\"Button\"]}]}";

    private const string NothingDrawn = "{\"ok\":true,\"dialogs\":[]}";

    // B-2 con el dibujado: la ventana guardada por su cuadro dibujado se minimiza (la purga de «Any» corre mientras tanto,
    // con un clic por etiqueta en otra ventana) y se restaura: sigue guardada, e Intro sobre ella se rechaza.
    [Test]
    public void AWindowKeptForItsDrawnDialogIsStillKeptWhenItIsMinimizedAndRestored()
    {
        using var drawn = new Drawn(DrawnSave);
        drawn.Click();
        Assume.That(AskedOnCloseDialogs.InsideDialog(drawn.Owner), Is.EqualTo(DrawnId), "kept by the click");

        _ = ShowWindow(drawn.Owner, 7); // SW_SHOWMINNOACTIVE
        _ = AskedOnCloseDialogs.Any;
        _ = drawn.Visible.PreflightMayRaise("input.visible.click",
            JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["label"] = "Bluetooth", ["window"] = 1 }));
        _ = ShowWindow(drawn.Owner, 4); // SW_SHOWNOACTIVATE
        ExternalCapabilityReceipt? enter = drawn.Enter();

        Assert.Multiple(() =>
        {
            Assert.That(AskedOnCloseDialogs.InsideDialog(drawn.Owner), Is.EqualTo(DrawnId), "back, it is still kept");
            Assert.That(enter?.ErrorCode, Is.EqualTo("dialog_press_unnamed"));
        });
    }

    // A-8 con el dibujado de un clic: contestado a mano (ya no se lee allí), la ventana deja de contar e Intro va.
    [Test]
    public void AWindowWhoseDrawnDialogWasAnsweredNoLongerCounts()
    {
        using var drawn = new Drawn(DrawnSave);
        drawn.Click();
        Assume.That(AskedOnCloseDialogs.InsideDialog(drawn.Owner), Is.EqualTo(DrawnId), "kept by the click");

        _ = ShowWindow(drawn.Owner, 7);
        _ = ShowWindow(drawn.Owner, 4);
        drawn.Inner = NothingDrawn;
        ExternalCapabilityReceipt? enter = drawn.Enter();

        Assert.Multiple(() =>
        {
            Assert.That(enter?.ErrorCode, Is.Not.EqualTo("dialog_press_unnamed"));
            Assert.That(AskedOnCloseDialogs.InsideDialog(drawn.Owner), Is.Null);
        });
    }

    // N-1/N-2/N-3 con el dibujado: tras un clic sin cuadro inmediato, la lectura del dibujado (que no ve ninguno) no suelta
    // la ventana del cuadro tardío: el que llega después con ventana propia se guarda antes de Intro, como en `seg4b`.
    [Test]
    public void AfterAClickWithNothingDrawnALateDialogIsStillKeptBeforeTheNextEnter()
    {
        using var drawn = new Drawn(NothingDrawn);
        drawn.Click();
        drawn.Came = true;
        ExternalCapabilityReceipt? enter = drawn.Enter();

        Assert.Multiple(() =>
        {
            Assert.That(drawn.InnerReads, Is.EqualTo(1), "the click read the drawn dialog once");
            Assert.That(enter?.ErrorCode, Is.EqualTo("dialog_press_unnamed"));
            Assert.That(AskedOnCloseDialogs.Holds(drawn.Dialog), Is.True, "kept as a late dialog");
        });
    }

    // Y al revés: un clic cuyo dibujado se guardó deja la ventana del cuadro tardío como estaba; uno con ventana propia que
    // llega después sobre ella se sigue mirando (LateDialogAsync, lo que Intro, un texto o un clic por etiqueta miran).
    [Test]
    public void AfterAClickWhoseDrawnDialogIsKeptALateDialogOverItIsStillLookedAt()
    {
        using var drawn = new Drawn(DrawnSave);
        drawn.Click();
        drawn.Came = true;
        bool late = ComputerUseSpeedTests.Pumped(() =>
            drawn.Visible.LateDialogAsync(drawn.Owner, CancellationToken.None).AsTask());

        Assert.Multiple(() =>
        {
            Assert.That(AskedOnCloseDialogs.InsideDialog(drawn.Owner), Is.EqualTo(DrawnId));
            Assert.That(late, Is.True);
            Assert.That(AskedOnCloseDialogs.Holds(drawn.Dialog), Is.True, "the late one is kept too");
        });
    }

    // Límite (escrito en las notas): el dibujado se lee una vez tras el clic; uno que la ventana dibuja después no se mira
    // antes de Intro, un texto ni un clic por etiqueta (sólo el cuadro tardío con ventana propia), así que Intro va.
    [Test]
    public void ADrawnDialogThatComesAfterTheClicksReadIsNotLookedAtBeforeTheNextEnter()
    {
        using var drawn = new Drawn(NothingDrawn);
        drawn.Click();
        drawn.Inner = DrawnSave;
        ExternalCapabilityReceipt? enter = drawn.Enter();

        Assert.Multiple(() =>
        {
            Assert.That(enter?.ErrorCode, Is.Not.EqualTo("dialog_press_unnamed"));
            Assert.That(AskedOnCloseDialogs.InsideDialog(drawn.Owner), Is.Null);
            Assert.That(drawn.InnerReads, Is.EqualTo(1), "read once, after the click");
        });
    }

    // N-4 con el dibujado: un cuadro con ventana propia cuya pregunta va en un campo de sólo lectura se guarda (`seg4b`);
    // el dibujado se juzga por las clases que el worker da de dentro (`seg5`), que contaban ese campo como uno que recibe
    // texto. El worker de verdad (Get-InnerKind) sobre controles propios: el Edit de sólo lectura sale sin clase; el que
    // se puede escribir, como Edit.
    [Test]
    public void TheWorkerGivesNoKindForAReadOnlyFieldInsideADrawnDialog()
    {
        string worker = Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1");
        Assume.That(File.Exists(worker), "the worker script is copied next to the tests");
        using var fields = new Fields();
        string script = """
            $ErrorActionPreference='Stop'
            [Console]::OutputEncoding=New-Object System.Text.UTF8Encoding($false)
            Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
            # As the worker does: with no client-side providers an edit box comes as an opaque Pane.
            $AE=[System.Windows.Automation.AutomationElement]
            $null=$AE::RootElement
            $providers=$AE.Assembly.GetName()
            $providers.Name='UIAutomationClientsideProviders'
            $table=[Reflection.Assembly]::Load($providers).GetType('UIAutomationClientsideProviders.UIAutomationClientSideProviders').GetField('ClientSideProviderDescriptionTable',[Reflection.BindingFlags]'Public,NonPublic,Static').GetValue($null)
            [System.Windows.Automation.ClientSettings]::RegisterClientSideProviders([System.Windows.Automation.ClientSideProviderDescription[]]@($table | Where-Object { -not [string]::IsNullOrEmpty($_.ClassName) }))
            $tokens=$null;$errors=$null
            $ast=[System.Management.Automation.Language.Parser]::ParseFile($env:BAXY_SEG7_WORKER,[ref]$tokens,[ref]$errors)
            if($errors.Count -gt 0){ throw 'worker does not parse' }
            $found=@($ast.FindAll({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-InnerKind' },$true))
            if($found.Count -ne 1){ throw 'Get-InnerKind missing' }
            . ([scriptblock]::Create($found[0].Extent.Text))
            $kinds=@($env:BAXY_SEG7_FIELDS -split ',' | ForEach-Object { Get-InnerKind ([System.Windows.Automation.AutomationElement]::FromHandle([IntPtr][long]$_)) })
            [Console]::Out.Write((ConvertTo-Json -Compress $kinds))
            """;
        var start = new ProcessStartInfo("powershell.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand" })
            start.ArgumentList.Add(argument);
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        start.Environment["BAXY_SEG7_WORKER"] = worker;
        start.Environment["BAXY_SEG7_FIELDS"] = (long)fields.ReadOnly + "," + (long)fields.Writable;
        using Process process = Process.Start(start)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = ChildOutput.Read(process);
        Assert.That(process.WaitForExit(60_000), Is.True, "the worker function answers");
        Assert.That(process.ExitCode, Is.EqualTo(0), error.Result);

        Assert.That(JsonDocument.Parse(output).RootElement.EnumerateArray().Select(static kind => kind.GetString()),
            Is.EqualTo(new[] { "", "Edit" }));
    }

    // A window acted on (the owner), whose drawn dialogs the worker answers as Inner says, and a dialog it owns that is
    // over it once Came is set (a late one with a window of its own, a «¿Guardar?» of two buttons and more).
    private sealed class Drawn : IDisposable
    {
        private static readonly JsonElement Clicked =
            JsonDocument.Parse("""{"version":1,"label":"Cerrar","surfaceChanged":true}""").RootElement.Clone();

        private readonly InnerOrView _worker;
        private readonly WindowsDesktopInteractionAdapter _desktop;

        internal Drawn(string inner)
        {
            Owner = CreateWindowEx(0x08000080, "STATIC", OwnerTitle, 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
            Dialog = CreateWindowEx(0x08000080, "STATIC", DialogTitle, 0x90000000u, -31000, -31000, 300, 120, Owner, 0, 0, 0);
            Assert.That(Owner != 0 && Dialog != 0, Is.True, $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
            _worker = new InnerOrView(View(Dialog)) { Inner = inner };
            Visible = new WindowsVisibleControlAdapter(_worker, null, null)
            {
                ModalOver = window => Came && window == Owner ? Dialog : window,
                PersonInputToProcessAgoMs = static _ => null,
            };
            _desktop = new WindowsDesktopInteractionAdapter(
                new NoProcessRunner(), "folder.ps1", "file.ps1", "select.ps1", "keys.ps1", new FakeDesktopKeyboard(), Visible);
        }

        internal nint Owner { get; }

        internal nint Dialog { get; }

        internal bool Came { get; set; }

        internal string Inner
        {
            set => _worker.Inner = value;
        }

        internal int InnerReads => _worker.InnerReads;

        internal WindowsVisibleControlAdapter Visible { get; }

        internal void Click() => _ = ComputerUseSpeedTests.Pumped(() =>
            Visible.WithProvokedDialogAsync(ExternalJson.Success("input.visible.click", Clicked, true), Owner,
                Environment.TickCount64 + WindowsVisibleControlAdapter.ProvokedDialogWaitMs).AsTask());

        internal ExternalCapabilityReceipt? Enter() =>
            ComputerUseSpeedTests.Pumped(() => _desktop.PreflightAsync("input.key.press",
                JsonSerializer.SerializeToElement(new Dictionary<string, object?> { ["key"] = "enter", ["window"] = (long)Owner }),
                CancellationToken.None).AsTask());

        public void Dispose()
        {
            AskedOnCloseDialogs.Forget(Dialog);
            AskedOnCloseDialogs.Forget(Owner);
            _ = DestroyWindow(Dialog);
            _ = DestroyWindow(Owner);
        }

        private static string View(nint dialog)
        {
            (string Kind, string Name)[] shown =
                [("Text", "¿Quieres guardar los cambios?"), ("Button", "Sí"), ("Button", "No"), ("Button", "Cancelar")];
            string controls = string.Join(",", shown.Select((control, k) =>
                "{\"kind\":\"" + control.Kind + "\",\"name\":" + JsonSerializer.Serialize(control.Name) + ",\"id\":\"9." + k
                + "\",\"state\":\"\",\"value\":null,\"rect\":{\"x\":10,\"y\":" + (10 + 30 * k) + ",\"w\":80,\"h\":24},\"repeated\":0}"));
            return "{\"ok\":true,\"error\":\"\",\"hwnd\":" + (long)dialog + ",\"window\":" + JsonSerializer.Serialize(DialogTitle)
                + ",\"controls\":[" + controls + "],\"controlCount\":" + shown.Length + ",\"focused\":null}";
        }
    }

    // «innerdialogs» answers Inner and is counted; a view answers the late dialog's controls; anything else, nothing read.
    private sealed class InnerOrView(string view) : IUiaWorker
    {
        internal string Inner { get; set; } = NothingDrawn;

        internal int InnerReads { get; private set; }

        public ValueTask PrewarmAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask<JsonDocument?> SendAsync(string commandJson, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (commandJson.Contains("\"cmd\":\"innerdialogs\"", StringComparison.Ordinal))
            {
                InnerReads++;
                return ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse(Inner));
            }

            return ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse(
                commandJson.Contains("\"cmd\":\"view\"", StringComparison.Ordinal) ? view : "{\"ok\":false}"));
        }
    }

    // Two edit boxes of a window of its own, one read-only (ES_READONLY), made and pumped on a thread of their own (UI
    // Automation from another process waits for their thread to answer).
    private sealed class Fields : IDisposable
    {
        private readonly Thread _thread;
        private uint _threadId;

        internal Fields()
        {
            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                _threadId = GetCurrentThreadId();
                nint window = CreateWindowEx(0x08000080, "STATIC", "BAXY SEG7 fields", 0x90000000u, -31000, -31000, 300, 120,
                    0, 0, 0, 0);
                ReadOnly = CreateWindowEx(0, "EDIT", "¿Quieres guardar los cambios?", 0x50000800u, 5, 5, 280, 24, window, 101, 0, 0);
                Writable = CreateWindowEx(0, "EDIT", "", 0x50000000u, 5, 40, 280, 24, window, 102, 0, 0);
                ready.Set();
                while (GetMessageW(out PumpedMessage message, 0, 0, 0) > 0)
                    _ = DispatchMessageW(ref message);
                _ = DestroyWindow(window);
            })
            {
                IsBackground = true,
                Name = "SEG7 fields",
            };
            _thread.Start();
            ready.Wait();
            Assert.That(ReadOnly != 0 && Writable != 0, Is.True, "the edit boxes were made");
        }

        internal nint ReadOnly { get; private set; }

        internal nint Writable { get; private set; }

        public void Dispose()
        {
            _ = PostThreadMessageW(_threadId, 0x0012, 0, 0); // WM_QUIT
            _thread.Join(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class NoProcessRunner : IExternalProcessRunner
    {
        public ValueTask<ExternalProcessResult> RunAsync(
            string executable, IReadOnlyList<string> arguments, TimeSpan timeout,
            CancellationToken cancellationToken) =>
            throw new AssertionException("no process is started here");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PumpedMessage
    {
        public nint Window;
        public uint Id;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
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
    private static extern int GetMessageW(out PumpedMessage message, nint window, uint first, uint last);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DispatchMessageW(ref PumpedMessage message);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessageW(uint thread, uint message, nint wParam, nint lParam);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();
}
