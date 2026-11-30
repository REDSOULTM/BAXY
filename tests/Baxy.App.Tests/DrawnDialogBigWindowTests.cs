using System.Diagnostics;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// SEG8 (RVS5 A-1): una ventana grande que dibuja dentro su cuadro modal, sin ventana propia, en el tercer nivel, con miles
/// de controles en el cuarto. El recorrido de 30 ms tras un clic alcanza el cuadro y lo guarda; la relectura (la del
/// proveedor antes de Intro, un texto o un clic, y la de la App al empezar cada turno) recorría la ventana entera, sin tope:
/// no acababa en su segundo, el anfitrión mataba el worker, y «no leído» dejaba la ventana guardada y el cuadro «esperando»
/// para siempre, aunque la persona ya lo hubiera contestado. Una ventana WPF propia fuera de la pantalla, sin activarse,
/// en su hilo; el cuadro es un elemento con un par de automatización de tipo Window con WindowPattern.IsModal (como un
/// cuadro dibujado de verdad: sin handle propio). El worker es el de verdad.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class DrawnDialogBigWindowTests
{
    private const int Crowd = 6000;

    [Test]
    public void TheProviderForgetsAnAnsweredDrawnDialogOfABigWindowWithinItsSecond()
    {
        using var window = new BigWindow();
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);
        try
        {
            // The first UI Automation call into a WPF window builds its peers and outlasts the 30 ms (measured: 91 ms, cut
            // with nothing found); a window a person works in has been read before.
            _ = visible.InnerDialogsAsync(window.Handle, CancellationToken.None, 30).AsTask().GetAwaiter().GetResult();
            using JsonDocument clicked = JsonDocument.Parse("""{"version":1,"label":"Cerrar","surfaceChanged":true}""");
            _ = visible.WithProvokedDialogAsync(
                ExternalJson.Success("input.visible.click", clicked.RootElement.Clone(), true),
                window.Handle, Environment.TickCount64 + WindowsVisibleControlAdapter.ProvokedDialogWaitMs)
                .AsTask().GetAwaiter().GetResult();
            Assume.That(AskedOnCloseDialogs.InsideDialog(window.Handle), Is.Not.Null, "the click's walk reached the dialog");
            bool shown = visible.StillAskingAsync(window.Handle, CancellationToken.None).AsTask().GetAwaiter().GetResult();

            window.Answer();
            var clock = Stopwatch.StartNew();
            bool asking = visible.StillAskingAsync(window.Handle, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            clock.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(shown, Is.True, "still shown, it still asks");
                Assert.That(asking, Is.False, "answered, it no longer asks");
                Assert.That(AskedOnCloseDialogs.InsideDialog(window.Handle), Is.Null);
                Assert.That(clock.ElapsedMilliseconds, Is.LessThan(1000), "read within the host's second");
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(window.Handle);
        }
    }

    // SEG14 (RVS7 B-1): tras un acto de BAXY en la ventana guardada, con su cuadro ya contestado, la lectura del acto va
    // derecha al cuadro conocido, lo ve ido y recorre la ventana 300 ms: cortada, no es «ninguno» (RVS6 A-1: la pestaña
    // siguiente puede estar sin alcanzar) y la ventana sigue guardada. Pero el worker ya había olvidado el cuadro, y la
    // relectura siguiente no podía volver a verlo ido: la ventana quedaba guardada mientras viviera, Intro y texto se
    // rechazaban por un cuadro que no espera y cada clic pedía el sí.
    [Test]
    public void AnAnsweredDrawnDialogWhoseActsWalkIsCutShortIsForgottenByTheNextReread()
    {
        using var window = new BigWindow();
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);
        try
        {
            // Kept as a close keeps it: the worker read it (and knows it), and the window is kept by its id. The 30 ms of a
            // click's walk reached it only now and then on a worker just started.
            IReadOnlyList<Baxy.Providers.Windows.Windows.InnerDialog>? shown =
                visible.InnerDialogsAsync(window.Handle, CancellationToken.None, 300).AsTask().GetAwaiter().GetResult();
            Assume.That(shown?.Count, Is.EqualTo(1), "the walk reached the dialog");
            AskedOnCloseDialogs.AddInside(window.Handle, Environment.ProcessId, shown![0].Id);

            window.Answer();
            using JsonDocument answered = JsonDocument.Parse("""{"version":1,"name":"Cancelar","surfaceChanged":true}""");
            ExternalCapabilityReceipt receipt = visible.WithProvokedDialogAsync(
                ExternalJson.Success("input.visible.click", answered.RootElement.Clone(), true),
                window.Handle, Environment.TickCount64 + WindowsVisibleControlAdapter.ProvokedDialogWaitMs)
                .AsTask().GetAwaiter().GetResult();
            string? keptAfterTheAct = AskedOnCloseDialogs.InsideDialog(window.Handle);
            var clock = Stopwatch.StartNew();
            bool asking = visible.StillAskingAsync(window.Handle, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            clock.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(keptAfterTheAct, Is.Not.Null, "the act's walk was cut short: not read, still kept (RVS6 A-1)");
                Assert.That(receipt.Result!.Value.TryGetProperty("dialogClosed", out _), Is.False, "not read: nothing told");
                Assert.That(asking, Is.False, "the next reread sees the dialog it knew gone: it no longer asks");
                Assert.That(AskedOnCloseDialogs.InsideDialog(window.Handle), Is.Null);
                Assert.That(clock.ElapsedMilliseconds, Is.LessThan(1000), "read within the host's second");
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(window.Handle);
        }
    }

    // SEG16 (RVS8 A-7): RVS7 A-1 with the real worker, which its test made with a double. Kept → answered → a click whose
    // read walks the window whole with none: its fate is read (the wait for the window, then the reread at its end), the
    // receipt says the dialog went and the window is forgotten. The worker still knows the dialog after that reread: had
    // the reread been cut short (the window kept by it), the next reread before an input sees it gone and lets it go.
    [Test]
    public void TheWorkerStillKnowsTheAnsweredDialogAfterTheRereadAtTheEndOfItsFate()
    {
        using var window = new BigWindow(crowd: 0);
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);
        try
        {
            IReadOnlyList<Baxy.Providers.Windows.Windows.InnerDialog>? shown =
                visible.InnerDialogsAsync(window.Handle, CancellationToken.None, 300).AsTask().GetAwaiter().GetResult();
            Assume.That(shown?.Count, Is.EqualTo(1), "the walk reached the dialog");
            string kept = shown![0].Id;
            AskedOnCloseDialogs.AddInside(window.Handle, Environment.ProcessId, kept);

            window.Answer();
            using JsonDocument answered = JsonDocument.Parse("""{"version":1,"name":"Cancelar","surfaceChanged":true}""");
            ExternalCapabilityReceipt receipt = visible.WithProvokedDialogAsync(
                ExternalJson.Success("input.visible.click", answered.RootElement.Clone(), true),
                window.Handle, Environment.TickCount64 + WindowsVisibleControlAdapter.ProvokedDialogWaitMs)
                .AsTask().GetAwaiter().GetResult();
            string? keptAfterTheFate = AskedOnCloseDialogs.InsideDialog(window.Handle);
            using JsonDocument? known = uia.SendAsync(
                $$"""{"cmd":"innerdialogs","hwnd":{{(long)window.Handle}},"budgetMs":300,"known":{{JsonSerializer.Serialize(kept)}}}""",
                TimeSpan.FromSeconds(1), CancellationToken.None).AsTask().GetAwaiter().GetResult();
            AskedOnCloseDialogs.AddInside(window.Handle, Environment.ProcessId, kept);
            bool asking = visible.StillAskingAsync(window.Handle, CancellationToken.None).AsTask().GetAwaiter().GetResult();

            Assert.Multiple(() =>
            {
                JsonElement result = receipt.Result!.Value;
                Assert.That(result.TryGetProperty("dialogClosed", out JsonElement closed) && closed.GetBoolean(), Is.True,
                    result.GetRawText());
                Assert.That(result.GetProperty("ownerOpen").GetBoolean(), Is.True);
                Assert.That(keptAfterTheFate, Is.Null, "read whole with none: forgotten");
                Assert.That(known?.RootElement.TryGetProperty("gone", out JsonElement gone) == true && gone.GetBoolean(), Is.True,
                    known?.RootElement.GetRawText());
                Assert.That(asking, Is.False, "seen gone: it no longer asks");
                Assert.That(AskedOnCloseDialogs.InsideDialog(window.Handle), Is.Null);
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(window.Handle);
        }
    }

    [Test]
    public void TheAppTellsAnAnsweredDrawnDialogOfABigWindowGone()
    {
        using var window = new BigWindow();
        int process = Environment.ProcessId;
        DialogRead? shown = DrawnDialog.Drawn(process, window.Handle);

        window.Answer();
        var clock = Stopwatch.StartNew();
        DialogRead? after = DrawnDialog.Drawn(process, window.Handle);
        clock.Stop();

        Assert.Multiple(() =>
        {
            Assert.That(shown?.Buttons, Is.EqualTo(new[] { "Guardar", "No guardar", "Cancelar" }), "shown, read with its buttons");
            Assert.That(after, Is.Null, $"answered, gone (read in {clock.ElapsedMilliseconds} ms)");
        });
    }

    // RVS5 A-5: a drawn dialog with a long text (a licence, release notes) put every text of it in the receipt; at most 30,
    // as the view of a dialog that is a window (limit 30).
    [Test]
    public void ADrawnDialogTellsAtMostThirtyOfItsTexts()
    {
        using var window = new BigWindow(crowd: 0, texts: 40);
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);

        IReadOnlyList<Baxy.Providers.Windows.Windows.InnerDialog>? read =
            visible.InnerDialogsAsync(window.Handle, CancellationToken.None).AsTask().GetAwaiter().GetResult();

        Assert.That(read?.Count, Is.EqualTo(1), "the dialog is read");
        Assert.Multiple(() =>
        {
            Assert.That(read![0].Texts, Does.Contain("Línea 30"));
            Assert.That(read[0].Texts, Does.Not.Contain("Línea 31"));
        });
    }

    // SEG14 (RVS7 A-4): the worker reads which button has the keyboard focus; in a window that is not active none has it,
    // and none is told (the receipt then says no default: an omission, never a guess). With the focus in it: unchecked
    // here (it would take activating a window).
    [Test]
    public void ADrawnDialogInAWindowThatIsNotActiveTellsNoFocusedButton()
    {
        using var window = new BigWindow(crowd: 0);
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);

        IReadOnlyList<Baxy.Providers.Windows.Windows.InnerDialog>? read =
            visible.InnerDialogsAsync(window.Handle, CancellationToken.None).AsTask().GetAwaiter().GetResult();

        Assert.That(read?.Count, Is.EqualTo(1), "the dialog is read");
        Assert.That(read![0].Focused, Is.Null);
    }

    // RVS5 (los dos falsos positivos posibles que no pudo comprobar), lo que se puede hacer con una ventana propia: un
    // emergente dibujado que UI Automation da como Window pero no modal (un flyout), y un cuadro que da como Pane con
    // WindowPattern modal (como Chromium da un <dialog> web), con dos botones o más: el worker de verdad no los da como
    // cuadro, y un clic en la ventana no la guarda. Si un emergente XAML real se da como Window modal: sin comprobar (vivo).
    [TestCase(AutomationControlType.Window, false)]
    [TestCase(AutomationControlType.Pane, true)]
    public void APopupNotModalOrADialogGivenAsAPaneIsNoDrawnDialog(AutomationControlType kind, bool modal)
    {
        using var window = new BigWindow(crowd: 0, kind: kind, modal: modal);
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);
        try
        {
            IReadOnlyList<Baxy.Providers.Windows.Windows.InnerDialog>? read =
                visible.InnerDialogsAsync(window.Handle, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            using JsonDocument clicked = JsonDocument.Parse("""{"version":1,"label":"Cerrar","surfaceChanged":true}""");
            var receipt = visible.WithProvokedDialogAsync(
                ExternalJson.Success("input.visible.click", clicked.RootElement.Clone(), true),
                window.Handle, Environment.TickCount64 + WindowsVisibleControlAdapter.ProvokedDialogWaitMs)
                .AsTask().GetAwaiter().GetResult();

            Assert.Multiple(() =>
            {
                Assert.That(read, Is.Empty, "read whole, with no drawn dialog");
                Assert.That(AskedOnCloseDialogs.InsideDialog(window.Handle), Is.Null);
                Assert.That(receipt.Result!.Value.TryGetProperty("dialogWaiting", out _), Is.False);
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(window.Handle);
        }
    }

    // A window of its own (WPF, on a thread of its own that pumps), off the screen and never activated: a group in a group,
    // and in the third level the drawn dialog (with its question in that many texts) and a group with that crowd of
    // buttons (the fourth).
    private sealed class BigWindow : IDisposable
    {
        private readonly Thread _thread;
        private Dispatcher? _dispatcher;
        private StackPanel? _third;
        private DrawnBox? _dialog;

        internal BigWindow(int crowd = Crowd, int texts = 1, AutomationControlType kind = AutomationControlType.Window,
            bool modal = true)
        {
            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                var many = new WrapPanel();
                for (int i = 0; i < crowd; i++)
                    many.Children.Add(new Button { Content = $"Elemento {i}" });
                _dialog = new DrawnBox { Kind = kind, Modal = modal };
                var buttons = new StackPanel { Orientation = Orientation.Horizontal };
                foreach (string label in new[] { "Guardar", "No guardar", "Cancelar" })
                    buttons.Children.Add(new Button { Content = label });
                var inside = new StackPanel { Children = { new TextBlock { Text = "¿Quieres guardar los cambios?" } } };
                for (int line = 2; line <= texts; line++)
                    inside.Children.Add(new TextBlock { Text = $"Línea {line}" });
                inside.Children.Add(buttons);
                _dialog.Child = inside;
                _third = new StackPanel { Children = { _dialog, new GroupBox { Header = "Lista", Content = many } } };
                var shown = new Window
                {
                    Title = "BAXY SEG8 big drawn",
                    Left = -32000,
                    Top = -32000,
                    Width = 1200,
                    Height = 900,
                    ShowActivated = false,
                    WindowStyle = WindowStyle.None,
                    Content = new GroupBox { Header = "Uno", Content = new GroupBox { Header = "Dos", Content = _third } },
                };
                // No owner (WPF gives a window kept off the taskbar a hidden one) and no taskbar button: a tool window that
                // is never activated, as the other tests' windows (WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW).
                shown.SourceInitialized += (_, _) =>
                {
                    nint made = new WindowInteropHelper(shown).Handle;
                    _ = SetWindowLongPtrW(made, -20, GetWindowLongPtrW(made, -20) | 0x08000080);
                };
                shown.Show();
                Handle = new WindowInteropHelper(shown).Handle;
                _dispatcher = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            })
            {
                IsBackground = true,
                Name = "SEG8 big drawn window",
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            ready.Wait();
            Assert.That(Handle, Is.Not.EqualTo((nint)0));
        }

        internal nint Handle { get; private set; }

        // The person answers it by hand: the application takes it away.
        internal void Answer() => _dispatcher!.Invoke(() => _third!.Children.Remove(_dialog));

        public void Dispose()
        {
            _dispatcher?.InvokeShutdown();
            _thread.Join(TimeSpan.FromSeconds(10));
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindowLongPtrW(nint window, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SetWindowLongPtrW(nint window, int index, nint value);

    // A dialog drawn inside the window: no window of its own, a Window to UI Automation (or what Kind says), modal unless
    // Modal says not.
    private sealed class DrawnBox : Border
    {
        internal AutomationControlType Kind { get; init; } = AutomationControlType.Window;

        internal bool Modal { get; init; } = true;

        protected override AutomationPeer OnCreateAutomationPeer() => new DrawnPeer(this);
    }

    private sealed class DrawnPeer(DrawnBox owner) : FrameworkElementAutomationPeer(owner), IWindowProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => owner.Kind;

        protected override string GetNameCore() => "¿Guardar?";

        protected override bool IsControlElementCore() => true;

        protected override bool IsContentElementCore() => true;

        public override object GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Window ? this : base.GetPattern(patternInterface);

        public bool IsModal => owner.Modal;

        public bool IsTopmost => false;

        public bool Maximizable => false;

        public bool Minimizable => false;

        public WindowInteractionState InteractionState => WindowInteractionState.Running;

        public WindowVisualState VisualState => WindowVisualState.Normal;

        public void Close()
        {
        }

        public void SetVisualState(WindowVisualState state)
        {
        }

        public bool WaitForInputIdle(int milliseconds) => true;
    }
}
