using Baxy.Providers.Windows.Applications;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// RCB1 (sesiones reales del 17 y 18-11): a receipt says verified only what it read. Each test is one case of the
/// sessions, with the provider's reads doubled.
/// </summary>
[TestFixture]
public sealed class ReceiptsTellWhatWasReadTests
{
    private static readonly nint Opened = 0x100;
    private static readonly nint Other = 0x200;

    // RCB1, caso 1 (S1·2): an application opened «al frente, comprobado» while a window of another application stayed
    // drawn over it: the front was read by the keyboard's focus alone. A window held by the focus and covered at its
    // centre by another program's is not said in front; the receipt names the window over it.
    [Test]
    public void AnOpenedWindowWithTheFocusButCoveredIsNotSaidInFront()
    {
        OpenedWindowFront front = OpenedWindowFront.Read(
            Opened,
            processOf: static hwnd => hwnd == Opened ? "OpenedApp" : "CoverApp",
            foreground: static () => Opened,
            isOrOwnedBy: static (window, foreground) => window == foreground,
            coveringWindow: static _ => (Other, true),
            titleOf: static hwnd => hwnd == Other ? "Cover window" : "Opened window");

        Assert.Multiple(() =>
        {
            Assert.That(front.Held, Is.False);
            Assert.That(front.Process, Is.EqualTo("OpenedApp"));
            Assert.That(front.HolderTitle, Is.EqualTo("Cover window"));
            Assert.That(front.HolderProcess, Is.EqualTo("CoverApp"));
            Assert.That(front.Covered, Is.True);
        });
    }

    // The same window with the focus and nothing over its centre stays in front, as before.
    [Test]
    public void AnOpenedWindowWithTheFocusAndUncoveredIsInFront()
    {
        OpenedWindowFront front = OpenedWindowFront.Read(
            Opened,
            processOf: static _ => "OpenedApp",
            foreground: static () => Opened,
            isOrOwnedBy: static (window, foreground) => window == foreground,
            coveringWindow: static _ => (0, true),
            titleOf: static _ => "Opened window");

        Assert.Multiple(() =>
        {
            Assert.That(front.Held, Is.True);
            Assert.That(front.HolderTitle, Is.Null);
            Assert.That(front.CoverRead, Is.Null);
        });
    }

    // RET3 (RVT17, R-B1): the front held by another window (shown above it without its keyboard, on another screen, or
    // beside it) is not a cover: the holder is named and nothing says it is drawn over the opened one.
    [Test]
    public void TheFrontHeldElsewhereIsNotACover()
    {
        OpenedWindowFront front = OpenedWindowFront.Read(
            Opened,
            processOf: static hwnd => hwnd == Opened ? "OpenedApp" : "PersonsApp",
            foreground: static () => Other,
            isOrOwnedBy: static (window, foreground) => window == foreground,
            coveringWindow: static _ => throw new AssertionException("the cover is read only with the opened one's focus"),
            titleOf: static hwnd => hwnd == Other ? "Person's window" : "Opened window");

        Assert.Multiple(() =>
        {
            Assert.That(front.Held, Is.False);
            Assert.That(front.HolderTitle, Is.EqualTo("Person's window"));
            Assert.That(front.Covered, Is.False);
        });
    }

    // RET3 (RVT17, R-B2): Windows reported no window in front: not held, no holder, and no cover.
    [Test]
    public void NoWindowInFrontReadNamesNoneAndNoCover()
    {
        OpenedWindowFront front = OpenedWindowFront.Read(
            Opened,
            processOf: static _ => "OpenedApp",
            foreground: static () => 0,
            isOrOwnedBy: static (window, foreground) => window == foreground,
            coveringWindow: static _ => (Other, true),
            titleOf: static _ => "Opened window");

        Assert.Multiple(() =>
        {
            Assert.That(front.Held, Is.False);
            Assert.That(front.HolderTitle, Is.Null);
            Assert.That(front.Covered, Is.False);
        });
    }

    // RET3 (RVT17, R-A1): with the focus and no read of what is over its centre (no bounds, the centre off every screen,
    // no window at the point), it is held by the focus alone, and the receipt says the cover was not read.
    [Test]
    public void AnUnreadCoverIsSaidUnread()
    {
        OpenedWindowFront front = OpenedWindowFront.Read(
            Opened,
            processOf: static _ => "OpenedApp",
            foreground: static () => Opened,
            isOrOwnedBy: static (window, foreground) => window == foreground,
            coveringWindow: static _ => (0, false),
            titleOf: static _ => "Opened window");

        Assert.Multiple(() =>
        {
            Assert.That(front.Held, Is.True);
            Assert.That(front.CoverRead, Is.False);
        });
    }
}
