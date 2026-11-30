using Baxy.Providers.Windows.External;
using Baxy.Providers.Windows.Windows;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// WIN2 (P4, VIVO25 H-078/H-082): a document's name said without its extension («vivo25-chat» for the window titled
/// «vivo25-chat.txt») is no application, and was never compared with the titles of the windows open: the model answered
/// «no lo tengo instalado» with the window in front. The whole title, folded, with or without its extension and its
/// «*» of unsaved, names the window: form only, never a word of it.
/// </summary>
[TestFixture]
public sealed class WindowTitledByNameTests
{
    [TestCase("vivo25-chat.txt", "vivo25-chat", true)]
    [TestCase("vivo25-chat.txt", "Vivo25-Chat.txt", true)]
    [TestCase("*vivo25-chat.txt", "vivo25-chat", true)]
    [TestCase("vivo25-chat.txt - Bloc de notas", "vivo25-chat", true)]
    [TestCase("*vivo25-chat.txt: Bloc de notas", "vivo25-chat", true)]
    [TestCase("lista de la compra.txt", "Lista  de la compra", true)]
    [TestCase("Visor de Prueba", "visor de prueba", true)]
    [TestCase("vivo25-chat.txt", "vivo25", false)]
    [TestCase("vivo25-chat.txt", "chat", false)]
    [TestCase("Cuaderno Lumbre", "Cuaderno", false)]
    [TestCase("Recetas de pan - Sitio - Navegador", "Sitio", false)]
    [TestCase("versión 1.2 final", "versión 1", false)]
    [TestCase("vivo25-chat.txt - Bloc de notas", "Bloc de notas", false)]
    public void AWholeTitleNamesTheWindowWithOrWithoutItsExtension(string title, string name, bool names)
    {
        Assert.That(VisibleControlSurface.TitleNamesWholeDocument(title, name), Is.EqualTo(names));
    }

    [Test]
    public void TheExactTitleOfAWindowStillMatchesAsItDid()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Win32WindowControlPlatform.TitleIsAsked("Calculadora", "Calculadora", "calculadora", "CalculatorApp"), Is.True);
            Assert.That(Win32WindowControlPlatform.TitleIsAsked("vivo25-chat.txt", "vivo25-chat", "vivo25-chat", "Notepad"), Is.True);
            Assert.That(Win32WindowControlPlatform.TitleIsAsked("vivo25-chat.txt", "vivo25", "vivo25", "Notepad"), Is.False);
        });
    }

    // WIN3 (RVQ16 A1): window.close / focus / move are not judged by ActRefused, so the lax rescue of the title (without its
    // extension, before its last separator) must not reach a window of a protected process: «administrator» is not the
    // console titled «Administrator: Windows PowerShell». Its whole title, folded, is, and that only to look at it.
    [Test]
    public void ALaxNameDoesNotReachTheWindowOfAProtectedProcess()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Win32WindowControlPlatform.TitleIsAsked("Administrator: Windows PowerShell", "administrator", "administrator", "powershell"), Is.False);
            Assert.That(Win32WindowControlPlatform.TitleIsAsked("vivo19-editor.txt", "vivo19-editor", "vivo19-editor", "powershell"), Is.False);
            Assert.That(Win32WindowControlPlatform.TitleIsAsked("VIVO19-EDITOR - consola", "vivo19-editor", "vivo19-editor", "powershell"), Is.False);
            Assert.That(Win32WindowControlPlatform.TitleIsAsked("Administrator: Windows PowerShell", "Administrator:  Windows PowerShell", "administrator: windows powershell", "powershell"), Is.True);
            Assert.That(Win32WindowControlPlatform.TitleIsAsked("VIVO19-EDITOR", "vivo19-editor", "vivo19-editor", "powershell"), Is.True);
        });
    }

    // WIN3 (RVQ16 A1): what app.open says of a window (openWindow, and the window.resolve call that resolves it) is only
    // what window.resolve will find: a protected process's window is named whole, folded, as TitleIsAsked has it.
    [Test]
    public void AppOpenNamesAProtectedProcessWindowOnlyByItsWholeTitle()
    {
        (string Process, string Title)[] desktop = [("powershell", "Administrator: Windows PowerShell"), ("Notepad", "vivo19-editor.txt")];

        Assert.Multiple(() =>
        {
            Assert.That(DesktopWindowNames.OnlyWindowNamed(desktop, "administrator"), Is.Null);
            Assert.That(DesktopWindowNames.OnlyWindowNamed(desktop, "Administrator:  Windows PowerShell")?.Process, Is.EqualTo("powershell"));
            Assert.That(DesktopWindowNames.OnlyWindowNamed(desktop, "vivo19-editor")?.Process, Is.EqualTo("Notepad"));
        });
    }

    [Test]
    public void TheLaxNameKeepsReachingAWindowOfAnUnprotectedProcess()
    {
        Assert.Multiple(() =>
        {
            Assert.That(Win32WindowControlPlatform.TitleIsAsked("vivo19-editor.txt - Bloc de notas", "vivo19-editor", "vivo19-editor", "Notepad"), Is.True);
            Assert.That(Win32WindowControlPlatform.TitleIsAsked("vivo19-editor.txt", "vivo19-editor", "vivo19-editor", "Notepad"), Is.True);
        });
    }

    // Two windows of the one process: the one asked for, never the one in front of it (WIN1 §2).
    [Test]
    public void TheLookNamesTheWindowAskedForAndNotTheTopOneOfItsProcess()
    {
        VisibleControlSurface.DestinationWindow[] desktop =
        [
            new("Notepad", "vivo25-otra.txt", 20),
            new("Notepad", "vivo25-editor.txt", 10),
            new("Discord", "Amigos - Discord", 30),
        ];

        VisibleControlSurface.DestinationWindow? found = WindowsVisibleControlAdapter.OnlyWindowTitled("vivo25-editor", desktop);

        Assert.Multiple(() =>
        {
            Assert.That(found?.Handle, Is.EqualTo((nint)10));
            Assert.That(found?.Title, Is.EqualTo("vivo25-editor.txt"));
        });
    }

    // WIN3 (RVQ16 A3): two windows of the one process bearing the same title are never chosen between, with or without a
    // handle, and a window with no handle is never read by its process (that is the window in front of its siblings): the
    // look of a handle 0 is the look of no window.
    [Test]
    public void TwoWindowsOfTheSameProcessAndTitleAreNotChosenBetweenAndNoHandleIsNoWindow()
    {
        Assert.Multiple(() =>
        {
            Assert.That(WindowsVisibleControlAdapter.OnlyWindowTitled("vivo25-editor", [new("Notepad", "vivo25-editor.txt"), new("Notepad", "vivo25-editor.txt")]), Is.Null);
            Assert.That(WindowsVisibleControlAdapter.OnlyWindowTitled("vivo25-editor", [new("Notepad", "vivo25-editor.txt", 5), new("Notepad", "vivo25-editor.txt", 6)]), Is.Null);
            Assert.That(VisibleControlSurface.FamilySurface(0), Is.EqualTo((nint)0));
        });
    }

    [Test]
    public void TwoWindowsHoldingTheSameNameAreNotChosenBetween()
    {
        VisibleControlSurface.DestinationWindow[] desktop =
        [
            new("Notepad", "vivo25-editor.txt", 20),
            new("Notepad", "*vivo25-editor.txt", 10),
        ];

        Assert.That(WindowsVisibleControlAdapter.OnlyWindowTitled("vivo25-editor", desktop), Is.Null);
    }

    // WIN2 (WIN1 §3, VIVO23 H-078/H-082/H-085): four forms inside powershell.exe are protected by their process, and the
    // look by their exact title said «no aparece» with the windows in the list. Seeing is not acting: the window whose
    // whole title is the name, alone, is found; its protection is told by the look and the acts stay refused.
    [Test]
    public void AProtectedWindowTitledExactlyAsAskedIsFoundWhenItIsTheOnlyOne()
    {
        VisibleControlSurface.DestinationWindow[] desktop =
        [
            new("powershell", "VIVO19-EDITOR", 11),
            new("powershell", "VIVO19-OTRA", 12),
            new("Discord", "Amigos - Discord", 13),
        ];

        VisibleControlSurface.DestinationWindow? found = WindowsVisibleControlAdapter.OnlyWindowTitled("vivo19-editor", desktop);

        Assert.Multiple(() =>
        {
            Assert.That(found?.Handle, Is.EqualTo((nint)11), "the window itself, not the top one of its process");
            Assert.That(found?.Process, Is.EqualTo("powershell"));
        });
    }

    [Test]
    public void TwoProtectedWindowsWithTheSameTitleAreNotChosenBetween()
    {
        VisibleControlSurface.DestinationWindow[] desktop =
        [
            new("powershell", "VIVO19-EDITOR", 11),
            new("pwsh", "VIVO19-EDITOR", 12),
        ];

        Assert.That(WindowsVisibleControlAdapter.OnlyWindowTitled("VIVO19-EDITOR", desktop), Is.Null);
    }

    [Test]
    public void AProtectedAndAnUnprotectedWindowOfTheSameTitleAreNotChosenBetween()
    {
        VisibleControlSurface.DestinationWindow[] desktop =
        [
            new("powershell", "VIVO19-EDITOR", 11),
            new("Notepad", "VIVO19-EDITOR.txt", 12),
        ];

        Assert.That(WindowsVisibleControlAdapter.OnlyWindowTitled("VIVO19-EDITOR", desktop), Is.Null);
    }

    [TestCase("VIVO19", "VIVO19-EDITOR")]
    [TestCase("EDITOR", "VIVO19-EDITOR")]
    [TestCase("vivo19-editor", "VIVO19-EDITOR - consola")]
    public void AProtectedWindowIsNeverNamedByPartOfItsTitle(string asked, string title)
    {
        Assert.That(WindowsVisibleControlAdapter.OnlyWindowTitled(asked, [new("powershell", title, 11)]), Is.Null);
    }

    // The look of a window found by its title only tells it protected, whatever the title says (a title that is the
    // process's own name would otherwise count as naming it); the acts' refusal (ActRefused) follows that mark, which is
    // never noted as named (NoteNamedProtected is the else of this).
    [Test]
    public void ALookOfAProtectedWindowFoundByItsTitleOnlyIsProtectedEvenIfTheTitleIsTheProcessName()
    {
        Assert.Multiple(() =>
        {
            Assert.That(WindowsVisibleControlAdapter.ProtectedLook(false, true, "powershell", static () => false), Is.True);
            Assert.That(WindowsVisibleControlAdapter.ProtectedLook(false, false, "powershell", static () => false), Is.False,
                "a terminal named by its application keeps being acted on");
            Assert.That(WindowsVisibleControlAdapter.ProtectedLook(false, true, "Notepad", static () => false), Is.False);
            Assert.That(WindowsVisibleControlAdapter.ProtectedLook(true, false, "Notepad", static () => false), Is.True);
            Assert.That(WindowsVisibleControlAdapter.ProtectedLook(false, false, "Notepad", static () => true), Is.True);
        });
    }

    // The acts stay refused: a protected process is protected for any title but its own name, which is what ActRefused
    // judges (ClickOfTheLastLookTests prove the click, and the typing, refused as protected_window on that mark).
    [Test]
    public void AProtectedProcessIsProtectedForAnyTitleButItsOwnName()
    {
        Assert.Multiple(() =>
        {
            Assert.That(VisibleControlSurface.ProtectedFrom("powershell", "VIVO19-EDITOR"), Is.True);
            Assert.That(VisibleControlSurface.ProtectedFrom("powershell", null), Is.True);
            Assert.That(VisibleControlSurface.ProtectedFrom("powershell", "powershell"), Is.False);
        });
    }
}
