using System.Runtime.InteropServices;
using Baxy.Providers.Windows.Windows;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// GUA8 (RVT1 G9, aviso de la revisión de GUA7): the buttons a waiting dialog is said to have are the ones a person can
/// press to answer it. A Win32 «Button» child is also a check box, a radio button or a group box (its BS_ type), and a
/// disabled button cannot be pressed: none of them is told as one of the dialog's buttons. Own windows only, off screen
/// and never activated (WS_EX_NOACTIVATE), destroyed by this test.
/// </summary>
[TestFixture]
public sealed class DialogButtonsOfTests
{
    private const uint ChildVisible = 0x50000000u; // WS_CHILD | WS_VISIBLE
    private const uint Disabled = 0x08000000u;     // WS_DISABLED

    [Test]
    public void OnlyTheEnabledPushButtonsAreTheDialogsButtons()
    {
        nint owner = CreateWindowEx(0x08000080, "STATIC", "BAXY buttons fixture owner", 0x90000000u, -31000, -31000, 400, 300, 0, 0, 0, 0);
        nint dialog = CreateWindowEx(0x08000080, "STATIC", "BAXY buttons fixture", 0x90000000u, -31000, -31000, 300, 200, owner, 0, 0, 0);
        Assert.That(owner != 0 && dialog != 0, Is.True, $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
        try
        {
            (string Text, uint Style)[] children =
            [
                ("Guardar", 0x1),                    // BS_DEFPUSHBUTTON
                ("&No guardar", 0x0),                // BS_PUSHBUTTON
                ("No volver a preguntar", 0x3),      // BS_AUTOCHECKBOX
                ("Sólo esta vez", 0x9),              // BS_AUTORADIOBUTTON
                ("Opciones", 0x7),                   // BS_GROUPBOX
                ("Ayuda", Disabled | 0x0),           // a push button that cannot be pressed
                ("Más opciones", 0xC),               // BS_SPLITBUTTON
                ("Cancelar", 0x0),
            ];
            int y = 0;
            foreach ((string text, uint style) in children)
            {
                nint child = CreateWindowEx(0, "BUTTON", text, ChildVisible | style, 0, y += 20, 100, 18, dialog, 0, 0, 0);
                Assert.That(child, Is.Not.EqualTo(nint.Zero), $"CreateWindowEx failed: {Marshal.GetLastPInvokeError()}");
            }

            IReadOnlyList<string>? buttons = WindowsWindowControlProvider.WaitingDialogButtons(Environment.ProcessId, dialog);

            Assert.That(buttons, Is.EqualTo(new[] { "Guardar", "No guardar", "Más opciones", "Cancelar" }));
        }
        finally
        {
            _ = DestroyWindow(dialog);
            _ = DestroyWindow(owner);
        }
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extendedStyle, string className, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint window);
}
