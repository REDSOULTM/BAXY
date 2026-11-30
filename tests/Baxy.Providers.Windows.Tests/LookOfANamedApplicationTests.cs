using System.Text.Json;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// RCB1, caso 4: a look that names an application reads only that application's window.
/// </summary>
[TestFixture]
public sealed class LookOfANamedApplicationTests
{
    // RCB1, caso 4 (S1·14): a look named an application with no window (it lived in the notification area) and read the
    // window another application had just opened (a chat client opened a moment before), marked done. A look that names
    // an application reads the opened window only when that window is of it; otherwise nothing is looked at.
    [TestCase(false)]
    [TestCase(true)]
    public async Task ALookNamingAnApplicationReadsTheOpenedWindowOnlyWhenItIsOfIt(bool openedIsOfIt)
    {
        const long openedWindow = 0x4A10;
        var worker = new ViewWorker(openedWindow);
        var adapter = new WindowsVisibleControlAdapter(
            worker, null, null, new JustOpened(openedWindow), VisibleClickTiming.Default,
            requestedWindow: (_, _) => ValueTask.FromResult((nint)0),
            capture: (_, _, _) => ValueTask.FromResult<VisibleControlSurface.CapturedWindow?>(null))
        {
            WindowAlive = window => window == (nint)openedWindow,
            OpeningRuns = _ => null,
            OpenedWindowOf = (_, _, _) => openedIsOfIt,
        };

        ExternalCapabilityReceipt receipt = await adapter.InvokeAsync(
            "input.visible.controls",
            JsonDocument.Parse("""{"application":"Zqx Programa De Bandeja"}""").RootElement.Clone(),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(worker.Viewed, Is.EqualTo(openedIsOfIt ? new[] { openedWindow } : Array.Empty<long>()));
            Assert.That(receipt.Verified, Is.EqualTo(openedIsOfIt));
            if (!openedIsOfIt)
                Assert.That(receipt.ErrorCode, Is.EqualTo("application_window_not_found"));
        });
    }

    // The rule behind it: the opening was asked by that name (folded as titles are), or the program its window shows is
    // the executable a verified opening by that name found; another application's opening is neither.
    [TestCase("Bloc de notas", new[] { "bloc de notas", "notepad" }, false, true)]
    [TestCase("NOTEPAD", new[] { "bloc de notas", "notepad" }, false, true)]
    [TestCase("Calculadora", new string[0], true, true)]
    [TestCase("Zqx Programa De Bandeja", new[] { "cliente de chat" }, false, false)]
    [TestCase("Zqx Programa De Bandeja", new string[0], false, false)]
    public void TheOpenedWindowStandsForANamedApplicationOnlyWhenOpenedAsItOrRunningIt(
        string application, string[] openedNames, bool executableLearned, bool standsFor) =>
        Assert.That(WindowsVisibleControlAdapter.OpenedFor(application, openedNames, () => executableLearned), Is.EqualTo(standsFor));

    private sealed class ViewWorker(long window) : IUiaWorker
    {
        internal List<long> Viewed { get; } = [];

        public ValueTask<JsonDocument?> SendAsync(string commandJson, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var command = (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(commandJson)!;
            if ((string?)command["cmd"] != "view")
                return ValueTask.FromResult<JsonDocument?>(null);
            Viewed.Add((long)command["hwnd"]!);
            return ValueTask.FromResult<JsonDocument?>(JsonDocument.Parse(
                "{\"ok\":true,\"error\":\"\",\"hwnd\":" + window + ",\"window\":\"Chat\",\"controls\":["
                + "{\"kind\":\"Button\",\"name\":\"Enviar\",\"id\":\"4.0\",\"state\":\"\",\"value\":null,\"rect\":null,\"repeated\":0}"
                + "],\"controlCount\":1}"));
        }
    }

    private sealed class JustOpened(long window) : IOpenedApplicationFocus
    {
        private readonly VisibleControlSurface.OpenedApplication _opening =
            new(4242, DateTime.UtcNow.AddSeconds(-30), DateTime.UtcNow.AddSeconds(-20), false, (nint)window);

        public VisibleControlSurface.OpenedApplication? TakeOpened() => _opening;

        public VisibleControlSurface.OpenedApplication? PeekOpened() => _opening;

        public ValueTask<VisibleControlSurface.OpenedSurface> FrontAsync(
            VisibleControlSurface.OpenedApplication opened,
            bool judgeDrawn,
            CancellationToken cancellationToken,
            bool bringToFront = false) =>
            ValueTask.FromResult(new VisibleControlSurface.OpenedSurface((nint)window, true));
    }
}
