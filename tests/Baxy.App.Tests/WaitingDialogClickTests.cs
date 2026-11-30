using System.Collections.Concurrent;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// SEG9 (VIVO10-VIVO12, Paint s1): una ventana que dibuja dentro su cuadro «¿Guardar?» (Guardar / No guardar / Cancelar) y
/// tiene fuera de él otro botón con el mismo nombre que uno del cuadro (el «Guardar» de su barra). Guardada la ventana por
/// ese cuadro (AskedOnCloseDialogs), el clic por la etiqueta «Guardar» acababa en visible_button_ambiguous: nada pulsado,
/// el trabajo sin guardar, y el modelo sin saber cuál era cuál. El cuadro que espera es modal (lo de fuera no se puede
/// pulsar): un solo botón de ese nombre dentro de él es el del clic. Por la forma (el id del cuadro guardado y los padres de
/// cada control), nunca por las palabras. Dos botones iguales sin cuadro que espere siguen siendo ambiguos, y el recibo
/// dice cuáles son y dónde está cada uno. Una ventana WPF propia fuera de la pantalla, sin activarse, en su hilo; el
/// worker es el de verdad.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class WaitingDialogClickTests
{
    [Test]
    public void TheWaitingDialogsOwnButtonIsPressedByItsLabelThoughTheWindowHasAnotherOfThatName()
    {
        using var window = new SaveWindow(dialog: true);
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);
        try
        {
            Keep(visible, window);
            Assume.That(AskedOnCloseDialogs.InsideDialog(window.Handle), Is.Not.Null, "kept for its drawn dialog");

            ExternalCapabilityReceipt receipt = Click(visible, window, "Guardar");

            Assert.Multiple(() =>
            {
                Assert.That(receipt.ErrorCode, Is.Not.EqualTo("visible_button_ambiguous"));
                Assert.That(window.Pressed, Is.EqualTo(new[] { "cuadro: Guardar" }), "the dialog's, and only it");
                Assert.That(receipt.Verified, Is.True, receipt.ErrorCode);
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(window.Handle);
        }
    }

    // «No guardar» lleva «guardar» dentro, pero no es «Guardar»: sólo un nombre igual a la etiqueta la nombra (la regla de
    // siempre); con el cuadro guardado, «No guardar» es un solo botón y va como cualquier clic.
    [Test]
    public void AButtonWhoseNameOnlyHoldsTheLabelIsNoTwinOfIt()
    {
        using var window = new SaveWindow(dialog: true);
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);
        try
        {
            Keep(visible, window);
            Assume.That(AskedOnCloseDialogs.InsideDialog(window.Handle), Is.Not.Null, "kept for its drawn dialog");

            ExternalCapabilityReceipt receipt = Click(visible, window, "No guardar");

            Assert.Multiple(() =>
            {
                Assert.That(window.Pressed, Is.EqualTo(new[] { "cuadro: No guardar" }));
                Assert.That(receipt.Verified, Is.True, receipt.ErrorCode);
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(window.Handle);
        }
    }

    // Dos botones iguales de verdad (sin cuadro que espere): nada se pulsa, y el recibo dice cuáles son, con su identidad
    // y dónde está cada uno, aunque no haya una mirada de la ventana de la que tomar su índice.
    [Test]
    public void TwoTwinsWithNoWaitingDialogStayAmbiguousAndAreToldWithWhereEachIs()
    {
        using var window = new SaveWindow(dialog: false);
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);

        ExternalCapabilityReceipt receipt = Click(visible, window, "Guardar");

        Assert.That(receipt.ErrorCode, Is.EqualTo("visible_button_ambiguous"));
        Assert.That(window.Pressed, Is.Empty, "nothing pressed");
        Assert.That(receipt.Result, Is.Not.Null, "the twins are told");
        string[] told = [.. receipt.Result!.Value.GetProperty("candidates").EnumerateArray().Select(static c => c.GetString()!)];
        Assert.Multiple(() =>
        {
            Assert.That(told, Has.Length.EqualTo(2));
            Assert.That(told, Has.All.Contain("Button «Guardar» controlId "));
            Assert.That(told.Count(static c => c.Contains("«Barra»", StringComparison.Ordinal)), Is.EqualTo(1));
            Assert.That(told.Count(static c => c.Contains("«Panel»", StringComparison.Ordinal)), Is.EqualTo(1));
            Assert.That(receipt.Result!.Value.GetProperty("next").GetString(), Does.Contain("controlId"));
        });
    }

    // La otra forma: el cuadro con ventana propia (de la que es dueña la ventana, deshabilitada mientras pregunta), guardado
    // como el de un cierre (AskedOnCloseDialogs.Add); el clic nombra la ventana dueña, que tiene otro «Guardar».
    [Test]
    public void TheWaitingDialogWindowsOwnButtonIsPressedByItsLabelThoughItsOwnerHasAnotherOfThatName()
    {
        using var window = new OwnedSaveWindow();
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);
        try
        {
            AskedOnCloseDialogs.Add(window.Dialog, Environment.ProcessId);
            Assume.That(AskedOnCloseDialogs.Holds(window.Dialog), Is.True, "kept as a close's dialog");

            ExternalCapabilityReceipt receipt = Click(visible, window.Handle, "Guardar");

            Assert.Multiple(() =>
            {
                Assert.That(receipt.ErrorCode, Is.Not.EqualTo("visible_button_ambiguous"));
                Assert.That(window.Pressed, Is.EqualTo(new[] { "cuadro: Guardar" }), "the dialog's, and only it");
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(window.Dialog);
        }
    }

    // SEG11 (fusión de seg9 y seg10): el clic por nombre que va al botón del cuadro que espera (seg9) y lo que el recibo dice
    // del cuadro y su ventana después (seg9 para el dibujado, seg10 también cuando el clic se resolvió por la dueña) son un
    // solo dato: el cuadro se fue, una vez, con la ventana abierta, y el botón pulsado va en el recibo (name, Click-Result:
    // lo que la mente cuenta, pressed_dialog). Ni dialogWaiting de un cuadro que ya no está.
    [TestCase(true)]
    [TestCase(false)]
    public void TheWaitingDialogsTwinPressedByItsLabelSaysOnceThatTheDialogWentAndItsWindowIsOpen(bool drawn)
    {
        using var saveWindow = drawn ? new SaveWindow(dialog: true) : null;
        using var ownedWindow = drawn ? null : new OwnedSaveWindow();
        nint handle = saveWindow?.Handle ?? ownedWindow!.Handle;
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);
        try
        {
            if (drawn)
                Keep(visible, saveWindow!);
            else
                AskedOnCloseDialogs.Add(ownedWindow!.Dialog, Environment.ProcessId);

            ExternalCapabilityReceipt receipt = Click(visible, handle, "Guardar");

            Assert.Multiple(() =>
            {
                Assert.That(saveWindow?.Pressed ?? ownedWindow!.Pressed, Is.EqualTo(new[] { "cuadro: Guardar" }));
                Assert.That(receipt.Verified, Is.True, receipt.ErrorCode);
                JsonElement result = receipt.Result!.Value;
                Assert.That(result.GetProperty("dialogClosed").GetBoolean(), Is.True);
                Assert.That(result.GetProperty("ownerOpen").GetBoolean(), Is.True);
                Assert.That(result.GetProperty("owner").GetString(),
                    Is.EqualTo(drawn ? "BAXY SEG9 save window" : "BAXY SEG9 owner"));
                Assert.That(result.TryGetProperty("label", out JsonElement label) ? label.GetString()
                    : result.GetProperty("name").GetString(), Is.EqualTo("Guardar"));
                Assert.That(result.TryGetProperty("dialogWaiting", out _), Is.False);
                Assert.That(AskedOnCloseDialogs.InsideDialog(handle), Is.Null, "answered: forgotten");
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(handle);
            if (ownedWindow is not null)
                AskedOnCloseDialogs.Forget(ownedWindow.Dialog);
        }
    }

    // SEG12 (RVS6 B-1): una aplicación que sale tras «No guardar» tarda en quitar su ventana. Leída una sola vez tras el
    // clic, la nota decía «sigue abierto» de una ventana que se estaba cerrando; leída mientras se ve (hasta 3 s, GUA7),
    // dice que se fue.
    [Test]
    public void AWindowThatClosesAWhileAfterItsDrawnDialogIsAnsweredIsToldGone()
    {
        using var window = new SaveWindow(dialog: true, closesAfterMs: 800);
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);
        try
        {
            Keep(visible, window);
            Assume.That(AskedOnCloseDialogs.InsideDialog(window.Handle), Is.Not.Null, "kept for its drawn dialog");

            ExternalCapabilityReceipt receipt = Click(visible, window, "No guardar");

            Assert.Multiple(() =>
            {
                Assert.That(window.Pressed, Is.EqualTo(new[] { "cuadro: No guardar" }));
                JsonElement result = receipt.Result!.Value;
                Assert.That(result.GetProperty("dialogClosed").GetBoolean(), Is.True, result.GetRawText());
                Assert.That(result.GetProperty("ownerOpen").GetBoolean(), Is.False, "it closed 800 ms after the press");
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(window.Handle);
        }
    }

    // SEG12 (RVS6 A-12): la resolución por el cuadro que espera va en el clic, detrás de la guarda: el clic por la etiqueta
    // de un botón del cuadro guardado pide antes el sí de la persona (PreflightAsync), y nada se pulsa.
    [Test]
    public void AClickByTheLabelOfTheWaitingDialogsButtonStillWaitsForTheYesFirst()
    {
        using var window = new SaveWindow(dialog: true);
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);
        try
        {
            Keep(visible, window);
            Assume.That(AskedOnCloseDialogs.InsideDialog(window.Handle), Is.Not.Null, "kept for its drawn dialog");

            ExternalCapabilityReceipt? asked = Preflight(visible, window.Handle, "Guardar");

            Assert.Multiple(() =>
            {
                Assert.That(asked?.NeedsConfirmation, Is.True);
                Assert.That(window.Pressed, Is.Empty, "nothing pressed before the yes");
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(window.Handle);
        }
    }

    // SEG12 (RVS6 A-12 b): el cuadro guardado ya no está (contestado a mano) y fuera queda un solo «Guardar»: la guarda
    // relee, lo olvida y no pide sí, y el clic pulsa el de fuera, el que la etiqueta nombra.
    [Test]
    public void WithTheKeptDialogAnsweredByHandTheOneButtonOfThatNameOutsideIsPressedWithNoYes()
    {
        using var window = new SaveWindow(dialog: true);
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);
        try
        {
            Keep(visible, window);
            Assume.That(AskedOnCloseDialogs.InsideDialog(window.Handle), Is.Not.Null, "kept for its drawn dialog");
            window.Answer();

            ExternalCapabilityReceipt? asked = Preflight(visible, window.Handle, "Guardar");
            ExternalCapabilityReceipt receipt = Click(visible, window, "Guardar");

            Assert.Multiple(() =>
            {
                Assert.That(asked?.NeedsConfirmation, Is.Not.True, "no dialog asks any more");
                Assert.That(AskedOnCloseDialogs.InsideDialog(window.Handle), Is.Null, "forgotten");
                Assert.That(window.Pressed, Is.EqualTo(new[] { "barra: Guardar" }));
                Assert.That(receipt.ErrorCode, Is.Not.EqualTo("visible_button_ambiguous"));
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(window.Handle);
        }
    }

    // SEG12 (RVS6 A-12 c): dos botones de ese nombre dentro del cuadro que espera: ninguno es el del clic. Nada se pulsa,
    // y el recibo dice los gemelos, cada uno dentro o fuera del cuadro.
    [Test]
    public void TwoButtonsOfTheLabelInsideTheWaitingDialogStayAmbiguousAndAreToldInsideIt()
    {
        using var window = new SaveWindow(dialog: true, twinInside: true);
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);
        try
        {
            Keep(visible, window);
            Assume.That(AskedOnCloseDialogs.InsideDialog(window.Handle), Is.Not.Null, "kept for its drawn dialog");

            ExternalCapabilityReceipt receipt = Click(visible, window, "Guardar");

            Assert.That(receipt.ErrorCode, Is.EqualTo("visible_button_ambiguous"));
            Assert.That(window.Pressed, Is.Empty, "nothing pressed");
            string[] told = [.. receipt.Result!.Value.GetProperty("candidates").EnumerateArray().Select(static c => c.GetString()!)];
            Assert.Multiple(() =>
            {
                Assert.That(told, Has.Length.EqualTo(3));
                Assert.That(told.Count(static c => c.Contains("inside the dialog that waits", StringComparison.Ordinal)),
                    Is.EqualTo(2));
                Assert.That(told.Count(static c => c.Contains("outside the dialog that waits", StringComparison.Ordinal)),
                    Is.EqualTo(1));
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(window.Handle);
        }
    }

    // SEG12 (RVS6 A-6): la ventana sigue guardada por un cuadro que ya no está (sin poder releerla: aquí, un id que el
    // worker no tiene), y los dos gemelos están fuera de cualquier cuadro: decir «outside the dialog that waits» habla de un
    // cuadro que no espera. Sin ninguno dentro, ni dentro ni fuera.
    [Test]
    public void TwinsNoneOfWhichIsInsideTheKeptDialogSayNothingOfIt()
    {
        using var window = new SaveWindow(dialog: false);
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);
        try
        {
            AskedOnCloseDialogs.AddInside(window.Handle, Environment.ProcessId, "7.1.2.3");

            ExternalCapabilityReceipt receipt = Click(visible, window, "Guardar");

            Assert.That(receipt.ErrorCode, Is.EqualTo("visible_button_ambiguous"));
            string[] told = [.. receipt.Result!.Value.GetProperty("candidates").EnumerateArray().Select(static c => c.GetString()!)];
            Assert.Multiple(() =>
            {
                Assert.That(told, Has.Length.EqualTo(2));
                Assert.That(told, Has.None.Contain("the dialog that waits"));
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(window.Handle);
        }
    }

    // Lo que guarda la ventana por su cuadro, como tras el cierre o el clic que lo trajo (WithProvokedDialogAsync).
    private static void Keep(WindowsVisibleControlAdapter visible, SaveWindow window)
    {
        // The first UI Automation call into a WPF window builds its peers and outlasts the 30 ms of a click's walk.
        _ = visible.InnerDialogsAsync(window.Handle, CancellationToken.None, 30).AsTask().GetAwaiter().GetResult();
        using JsonDocument clicked = JsonDocument.Parse("""{"version":1,"label":"Cerrar","surfaceChanged":true}""");
        _ = visible.WithProvokedDialogAsync(
            ExternalJson.Success("input.visible.click", clicked.RootElement.Clone(), true),
            window.Handle, Environment.TickCount64 + WindowsVisibleControlAdapter.ProvokedDialogWaitMs)
            .AsTask().GetAwaiter().GetResult();
    }

    private static ExternalCapabilityReceipt Click(WindowsVisibleControlAdapter visible, SaveWindow window, string label) =>
        Click(visible, window.Handle, label);

    private static ExternalCapabilityReceipt Click(WindowsVisibleControlAdapter visible, nint window, string label)
    {
        using JsonDocument arguments = JsonDocument.Parse(
            JsonSerializer.Serialize(new { label, window = (long)window }));
        return visible.InvokeAsync("input.visible.click", arguments.RootElement.Clone(), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
    }

    private static ExternalCapabilityReceipt? Preflight(WindowsVisibleControlAdapter visible, nint window, string label)
    {
        using JsonDocument arguments = JsonDocument.Parse(
            JsonSerializer.Serialize(new { label, window = (long)window }));
        return visible.PreflightAsync("input.visible.click", arguments.RootElement.Clone(), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
    }

    // A window of its own (WPF, on a thread of its own that pumps), off the screen and never activated: a bar with
    // «Guardar» and, with dialog, a dialog drawn inside it with «Guardar», «No guardar» and «Cancelar» (pressing one of them
    // takes it away, as the application does; with closesAfterMs, the window closes that long after, as an application
    // that exits; with twinInside, a second «Guardar» inside it); without it, a panel with another «Guardar». Each press
    // is noted.
    private sealed class SaveWindow : IDisposable
    {
        private readonly Thread _thread;
        private readonly ConcurrentQueue<string> _pressed = new();
        private Dispatcher? _dispatcher;
        private Action? _answer;

        internal SaveWindow(bool dialog, int closesAfterMs = 0, bool twinInside = false)
        {
            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                var page = new StackPanel();
                page.Children.Add(Group("Barra", Note("barra", "Guardar")));
                Window? shown = null;
                if (dialog)
                {
                    var box = new DrawnBox();
                    var buttons = new StackPanel { Orientation = Orientation.Horizontal };
                    string[] labels = twinInside
                        ? ["Guardar", "No guardar", "Guardar", "Cancelar"]
                        : ["Guardar", "No guardar", "Cancelar"];
                    foreach (string label in labels)
                    {
                        Button button = Note("cuadro", label);
                        button.Click += (_, _) =>
                        {
                            page.Children.Remove(box);
                            if (closesAfterMs > 0)
                            {
                                var exit = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(closesAfterMs) };
                                exit.Tick += (_, _) =>
                                {
                                    exit.Stop();
                                    shown?.Close();
                                };
                                exit.Start();
                            }
                        };
                        buttons.Children.Add(button);
                    }

                    _answer = () => page.Children.Remove(box);
                    box.Child = new StackPanel { Children = { new TextBlock { Text = "¿Quieres guardar tu trabajo?" }, buttons } };
                    page.Children.Add(box);
                }
                else
                {
                    page.Children.Add(Group("Panel", Note("panel", "Guardar")));
                }

                shown = new Window
                {
                    Title = "BAXY SEG9 save window",
                    Left = -32000,
                    Top = -32000,
                    Width = 800,
                    Height = 600,
                    ShowActivated = false,
                    WindowStyle = WindowStyle.None,
                    Content = page,
                };
                // No owner (WPF gives a window kept off the taskbar a hidden one) and no taskbar button: a tool window that
                // is never activated (WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW).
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
                Name = "SEG9 save window",
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            ready.Wait();
            Assert.That(Handle, Is.Not.EqualTo((nint)0));
        }

        internal nint Handle { get; private set; }

        internal string[] Pressed => [.. _pressed];

        // The person answers the dialog by hand: it goes, and nothing is pressed.
        internal void Answer() => _dispatcher!.Invoke(_answer!);

        private Button Note(string where, string label)
        {
            var button = new Button { Content = label };
            button.Click += (_, _) => _pressed.Enqueue($"{where}: {label}");
            return button;
        }

        private static GroupBox Group(string name, Button button) => new() { Header = name, Content = button };

        public void Dispose()
        {
            _dispatcher?.InvokeShutdown();
            _thread.Join(TimeSpan.FromSeconds(10));
        }
    }

    // The other form: an owner window with «Guardar» in its bar, disabled, and the dialog it owns (a window of its own,
    // shown without activation) with «Guardar», «No guardar» and «Cancelar» (pressing one of them closes it and gives the
    // owner back, as the application does). Each press is noted.
    private sealed class OwnedSaveWindow : IDisposable
    {
        private readonly Thread _thread;
        private readonly ConcurrentQueue<string> _pressed = new();
        private Dispatcher? _dispatcher;

        internal OwnedSaveWindow()
        {
            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                var owner = new Window
                {
                    Title = "BAXY SEG9 owner",
                    Left = -32000,
                    Top = -32000,
                    Width = 800,
                    Height = 600,
                    ShowActivated = false,
                    WindowStyle = WindowStyle.None,
                    Content = new GroupBox { Header = "Barra", Content = Note("barra", "Guardar") },
                };
                owner.SourceInitialized += (_, _) =>
                {
                    nint made = new WindowInteropHelper(owner).Handle;
                    _ = SetWindowLongPtrW(made, -20, GetWindowLongPtrW(made, -20) | 0x08000080);
                };
                owner.Show();
                Handle = new WindowInteropHelper(owner).Handle;
                var buttons = new StackPanel { Orientation = Orientation.Horizontal };
                var dialog = new Window
                {
                    Title = "BAXY SEG9 dialog",
                    Owner = owner,
                    Left = -31000,
                    Top = -31000,
                    Width = 400,
                    Height = 200,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.ToolWindow,
                    Content = new StackPanel { Children = { new TextBlock { Text = "¿Quieres guardar tu trabajo?" }, buttons } },
                };
                foreach (string label in new[] { "Guardar", "No guardar", "Cancelar" })
                {
                    Button button = Note("cuadro", label);
                    button.Click += (_, _) =>
                    {
                        _ = EnableWindow(Handle, true);
                        dialog.Close();
                    };
                    buttons.Children.Add(button);
                }

                dialog.Show();
                Dialog = new WindowInteropHelper(dialog).Handle;
                _ = EnableWindow(Handle, false);
                _dispatcher = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            })
            {
                IsBackground = true,
                Name = "SEG9 owned save window",
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            ready.Wait();
            Assert.That(Handle, Is.Not.EqualTo((nint)0));
        }

        internal nint Handle { get; private set; }

        internal nint Dialog { get; private set; }

        internal string[] Pressed => [.. _pressed];

        private Button Note(string where, string label)
        {
            var button = new Button { Content = label };
            button.Click += (_, _) => _pressed.Enqueue($"{where}: {label}");
            return button;
        }

        public void Dispose()
        {
            _dispatcher?.InvokeShutdown();
            _thread.Join(TimeSpan.FromSeconds(10));
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool EnableWindow(nint window, bool enable);

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetWindowLongPtrW(nint window, int index);

    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SetWindowLongPtrW(nint window, int index, nint value);

    // A dialog drawn inside the window: no window of its own, a modal Window to UI Automation.
    private sealed class DrawnBox : Border
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new DrawnPeer(this);
    }

    private sealed class DrawnPeer(DrawnBox owner) : FrameworkElementAutomationPeer(owner), IWindowProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Window;

        protected override string GetNameCore() => "¿Guardar?";

        protected override bool IsControlElementCore() => true;

        protected override bool IsContentElementCore() => true;

        public override object GetPattern(PatternInterface patternInterface) =>
            patternInterface == PatternInterface.Window ? this : base.GetPattern(patternInterface);

        public bool IsModal => true;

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
