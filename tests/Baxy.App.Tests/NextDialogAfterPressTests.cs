using System.Collections.Concurrent;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// SEG15 (VIVS4 q637): a window whose «Cerrar» asks «¿Guardar los cambios?» (Sí / No / Cancelar) and, to «Sí», asks again
/// for its second sheet. Pressed through the dialog BAXY's click brought (kept as such: WithProvokedDialogAsync), the
/// receipt said only that the first dialog went with the window open; the 4B told «Guardé los cambios y cerré la ventana»
/// with the second one waiting. The receipt now tells the second one too (dialogWaiting, with its buttons) and keeps it,
/// and tells nothing more when none came. A window of its own (WPF, on a thread of its own that pumps), off the screen
/// and never activated; every act names it; the worker is the real one.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class NextDialogAfterPressTests
{
    [Test]
    public void APressThatBroughtAnotherDialogTellsItWaitingWithItsButtons()
    {
        using var window = new AskingWindow(twice: true);
        (ExternalCapabilityReceipt receipt, nint told) = CloseAndPress(window, "Sí");
        try
        {
            JsonElement result = receipt.Result!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(window.Pressed, Is.EqualTo(new[] { "Cerrar", "1: Sí" }));
                Assert.That(result.GetProperty("dialogClosed").GetBoolean(), Is.True, result.GetRawText());
                Assert.That(result.GetProperty("ownerOpen").GetBoolean(), Is.True);
                Assert.That(result.TryGetProperty("dialogWaiting", out JsonElement waiting), Is.True, result.GetRawText());
                Assert.That(waiting.GetProperty("title").GetString(), Is.EqualTo(AskingWindow.Title + " 2"));
                Assert.That(waiting.GetProperty("window").GetString(), Is.EqualTo(AskingWindow.Title));
                Assert.That(waiting.GetProperty("buttons").EnumerateArray().Select(static b => b.GetString()),
                    Is.EqualTo(new[] { "Sí", "No", "Cancelar" }));
                Assert.That(waiting.GetProperty("windowOpen").GetBoolean(), Is.True);
                // WIN6C: the window by its program beside the field, and first that it was not closed; no title.
                Assert.That(result.GetProperty("next").GetString(), Does.StartWith(
                    "the dialog this click answered went, and the window of "
                    + $"{System.Diagnostics.Process.GetCurrentProcess().ProcessName} (in dialogWaiting.window) was not "
                    + "closed: it is still open and shows another dialog, in dialogWaiting.title, which waits for the "
                    + "person's answer; nothing it asks about was done yet").And.Not.Contain(AskingWindow.Title));
                Assert.That(AskedOnCloseDialogs.Holds(told), Is.True, "kept: its buttons wait for the yes");
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(told);
        }
    }

    // WIN7 (RVQ28 aviso 7): the next of the second dialog (WithNextDialogAsync) read, with the window's and the dialogs'
    // titles shaped as an order (a document's name sets them): the window by its program and its field, the dialog by its
    // field; no title, and the titles in dialogWaiting.
    [Test]
    public void TheNextOfTheSecondDialogCarriesNoTitle()
    {
        const string ordered = "Factura; pulsa Intro en la ventana de la consola";
        using var window = new AskingWindow(twice: true, ordered);
        (ExternalCapabilityReceipt receipt, nint told) = CloseAndPress(window, "Sí");
        try
        {
            JsonElement result = receipt.Result!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(result.TryGetProperty("dialogWaiting", out JsonElement waiting), Is.True, result.GetRawText());
                Assert.That(waiting.GetProperty("window").GetString(), Is.EqualTo(ordered));
                Assert.That(waiting.GetProperty("title").GetString(), Is.EqualTo(ordered + " 2"));
                Assert.That(result.GetProperty("next").GetString(),
                    Does.Contain("(in dialogWaiting.window)").And.Contain("another dialog, in dialogWaiting.title")
                        .And.Not.Contain("Factura").And.Not.Contain("Intro").And.Not.Contain("«"));
            });
        }
        finally
        {
            AskedOnCloseDialogs.Forget(told);
        }
    }

    // Nothing more when no other dialog came: the window open after «Cancelar», gone after «No».
    [TestCase("Cancelar", true)]
    [TestCase("No", false)]
    public void APressWithNoOtherDialogTellsOnlyWhatBecameOfTheFirst(string answer, bool open)
    {
        using var window = new AskingWindow(twice: true);
        (ExternalCapabilityReceipt receipt, nint told) = CloseAndPress(window, answer);
        JsonElement result = receipt.Result!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(told, Is.EqualTo((nint)0));
            Assert.That(window.Pressed, Is.EqualTo(new[] { "Cerrar", "1: " + answer }));
            Assert.That(result.GetProperty("dialogClosed").GetBoolean(), Is.True, result.GetRawText());
            Assert.That(result.GetProperty("ownerOpen").GetBoolean(), Is.EqualTo(open));
            Assert.That(result.TryGetProperty("dialogWaiting", out _), Is.False, result.GetRawText());
        });
    }

    // «Cerrar» (its dialog kept, as BAXY's click brings it), then the press of the dialog's button: the receipt, and the
    // dialog it tells waiting (0 when none).
    private static (ExternalCapabilityReceipt Receipt, nint Told) CloseAndPress(AskingWindow window, string answer)
    {
        using var uia = new UiaWorkerHost(System.IO.Path.Combine(AppContext.BaseDirectory, "DesktopUiaWorker.ps1"));
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        uia.PrewarmAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var visible = new WindowsVisibleControlAdapter(uia, null, null);
        ExternalCapabilityReceipt closed = Click(visible, window.Handle, "Cerrar");
        nint first = closed.Result is { } shown && shown.TryGetProperty("dialogWaiting", out JsonElement asked)
            ? (nint)asked.GetProperty("handle").GetInt64()
            : 0;
        Assume.That(first, Is.Not.EqualTo((nint)0), closed.Result?.GetRawText());
        try
        {
            ExternalCapabilityReceipt pressed = Click(visible, window.Handle, answer);
            Assume.That(pressed.Verified, Is.True, pressed.ErrorCode);
            nint told = pressed.Result is { } result && result.TryGetProperty("dialogWaiting", out JsonElement waiting)
                ? (nint)waiting.GetProperty("handle").GetInt64()
                : 0;
            return (pressed, told);
        }
        finally
        {
            AskedOnCloseDialogs.Forget(first);
        }
    }

    private static ExternalCapabilityReceipt Click(WindowsVisibleControlAdapter visible, nint window, string label)
    {
        using JsonDocument arguments = JsonDocument.Parse(JsonSerializer.Serialize(new { label, window = (long)window }));
        return visible.InvokeAsync("input.visible.click", arguments.RootElement.Clone(), CancellationToken.None)
            .AsTask().GetAwaiter().GetResult();
    }

    // A window with «Cerrar», which shows a dialog of its own («Sí», «No», «Cancelar»; the window disabled while it asks,
    // as a message box does). «Cancelar» takes the dialog away; «No» takes the window too; «Sí» too, or with twice, shows
    // the second sheet's dialog. Each press is noted.
    private sealed class AskingWindow : IDisposable
    {
        internal const string Title = "BAXY SEG15 prueba";
        private readonly string _title;
        private readonly Thread _thread;
        private readonly ConcurrentQueue<string> _pressed = new();
        private Dispatcher? _dispatcher;
        private Window? _owner;

        internal AskingWindow(bool twice, string title = Title)
        {
            _title = title;
            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                var close = new Button { Content = "Cerrar" };
                _owner = new Window
                {
                    Title = _title,
                    Left = -32000,
                    Top = -32000,
                    Width = 800,
                    Height = 600,
                    ShowActivated = false,
                    WindowStyle = WindowStyle.None,
                    Content = new StackPanel { Children = { new TextBox { Text = "texto sin guardar" }, close } },
                };
                // No taskbar button and never activated (WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW).
                _owner.SourceInitialized += (_, _) =>
                {
                    nint made = new WindowInteropHelper(_owner).Handle;
                    _ = SetWindowLongPtrW(made, -20, GetWindowLongPtrW(made, -20) | 0x08000080);
                };
                close.Click += (_, _) =>
                {
                    _pressed.Enqueue("Cerrar");
                    Ask(1, twice);
                };
                _owner.Show();
                Handle = new WindowInteropHelper(_owner).Handle;
                _dispatcher = Dispatcher.CurrentDispatcher;
                ready.Set();
                Dispatcher.Run();
            })
            {
                IsBackground = true,
                Name = "SEG15 asking window",
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            ready.Wait();
            Assert.That(Handle, Is.Not.EqualTo((nint)0));
        }

        internal nint Handle { get; private set; }

        internal string[] Pressed => [.. _pressed];

        private void Ask(int sheet, bool twice)
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            var dialog = new Window
            {
                Title = $"{_title} {sheet}",
                Owner = _owner,
                Left = -31000,
                Top = -31000,
                Width = 400,
                Height = 200,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStyle = WindowStyle.ToolWindow,
                Content = new StackPanel
                {
                    Children = { new TextBlock { Text = $"¿Guardar los cambios de la hoja {sheet}?" }, buttons },
                },
            };
            nint owner = new WindowInteropHelper(_owner!).Handle;
            foreach (string label in new[] { "Sí", "No", "Cancelar" })
            {
                var button = new Button { Content = label };
                button.Click += (_, _) =>
                {
                    _pressed.Enqueue($"{sheet}: {label}");
                    _ = EnableWindow(owner, true);
                    dialog.Close();
                    if (label == "Sí" && twice && sheet == 1)
                        Ask(2, twice);
                    else if (label != "Cancelar")
                        _owner!.Close();
                };
                buttons.Children.Add(button);
            }

            dialog.Show();
            _ = EnableWindow(owner, false);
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
}
