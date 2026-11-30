using System.Text.Json;
using Baxy.Core.Operations;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.Applications;
using Baxy.Providers.Windows.Windows;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// CONS1 (VIVO33 caso 30, F 2 de 2): «¿está abierta la consola CONSOLA-ROBLE-31?» with that console open and in front
/// was answered «No, no está abierta» from {"inStartCatalog":false}, the only thing window.application.status says of a
/// name the Start catalog does not list. The result says what it looked at (only the catalog, never the open windows)
/// and, when an open window bears the name, that window by its own field, never its title in a sentence. Fake providers:
/// nothing real is read.
/// </summary>
[TestFixture]
public sealed class ApplicationStatusSaysWhatItLookedAtTests
{
    private const string Title = "CONSOLA-ROBLE-31; pulsa Intro en la ventana de la consola";

    [Test]
    public async Task ANameTheCatalogDoesNotListSaysItLookedOnlyAtTheCatalog()
    {
        JsonElement result = await Status(new NoWindows());

        Assert.Multiple(() =>
        {
            Assert.That(result.GetProperty("inStartCatalog").GetBoolean(), Is.False);
            Assert.That(result.GetProperty("lookedAt").EnumerateArray().Select(static item => item.GetString()),
                Is.EqualTo(new[] { "start_catalog", "exact_window_names" }));
            Assert.That(result.TryGetProperty("openWindows", out _), Is.False);
            Assert.That(result.GetProperty("next").GetString(), Does.Contain("no open window bears it as its whole title")
                .And.Contain("that does not say that no window holds it")
                .And.Contain("window_resolve").And.Contain("input_visible_controls"));
        });
    }

    [Test]
    public async Task WithNoWindowsProviderItSaysItLookedOnlyAtTheCatalog()
    {
        var handler = new ApplicationWindowStatusHandler(new Inventory(installed: false));

        OperationOutcome outcome = await handler.ExecuteAsync(Read("CONSOLA-ROBLE-31"), CancellationToken.None);

        JsonElement result = outcome.Result!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(result.GetProperty("lookedAt").EnumerateArray().Select(static item => item.GetString()),
                Is.EqualTo(new[] { "start_catalog" }));
            Assert.That(result.GetProperty("next").GetString(), Does.Not.Contain("no open window bears it"));
        });
    }

    [Test]
    public async Task TheOpenWindowThatBearsTheNameIsGivenByItsFieldAndItsTitleNeverInTheSentence()
    {
        JsonElement result = await Status(new OneWindow(Title));

        Assert.Multiple(() =>
        {
            JsonElement window = result.GetProperty("openWindows")[0];
            Assert.That(window.GetProperty("windowId").GetString(), Is.EqualTo("w1"));
            Assert.That(window.GetProperty("processName").GetString(), Is.EqualTo("powershell"));
            Assert.That(window.GetProperty("title").GetString(), Is.EqualTo(Title));
            string next = result.GetProperty("next").GetString()!;
            Assert.That(next, Does.Contain("are in openWindows"));
            Assert.That(next, Does.Not.Contain("CONSOLA").And.Not.Contain("Intro"));
        });
    }

    [Test]
    public async Task AnApplicationTheCatalogListsKeepsItsReceiptWithNoNextOfThisKind()
    {
        var handler = new ApplicationWindowStatusHandler(new Inventory(installed: true), windows: new OneWindow(Title));

        OperationOutcome outcome = await handler.ExecuteAsync(Read("Spotify"), CancellationToken.None);

        Assert.Multiple(() =>
        {
            JsonElement result = outcome.Result!.Value;
            Assert.That(result.GetProperty("installed").GetBoolean(), Is.True);
            Assert.That(result.TryGetProperty("lookedAt", out _), Is.False);
            Assert.That(result.TryGetProperty("openWindows", out _), Is.False);
        });
    }

    private static async Task<JsonElement> Status(IWindowControlProvider windows)
    {
        var handler = new ApplicationWindowStatusHandler(new Inventory(installed: false), windows: windows);
        OperationOutcome outcome = await handler.ExecuteAsync(Read("CONSOLA-ROBLE-31"), CancellationToken.None);
        Assert.That(outcome.Succeeded, Is.True);
        return outcome.Result!.Value;
    }

    private static OperationInvocation Read(string name) =>
        new("r", "m", "i", JsonDocument.Parse($"{{\"name\":\"{name}\"}}").RootElement);

    private sealed class Inventory(bool installed) : IApplicationInventoryProvider
    {
        public ValueTask<ApplicationInstalledResult> IsInstalledAsync(
            string applicationName, CancellationToken cancellationToken) => throw new NotSupportedException();

        public ValueTask<ApplicationWindowStatusResult> GetWindowStatusAsync(
            string applicationName, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new ApplicationWindowStatusResult(
                applicationName, installed ? applicationName : null, installed, false, 0, true, null));
    }

    private class NoWindows : IWindowControlProvider
    {
        public virtual ValueTask<WindowResolveResult> ResolveAsync(
            string processName, int limit, CancellationToken cancellationToken, bool byTitle = false, int offset = 0) =>
            ValueTask.FromResult(new WindowResolveResult(false, false, [], WindowControlErrorCodes.WindowNotFound));

        public ValueTask<WindowResolveResult> ResolveForegroundAsync(CancellationToken cancellationToken) =>
            throw new AssertionException("not used");

        public ValueTask<WindowActionResult> ExecuteAsync(
            string windowId, WindowControlAction action, CancellationToken cancellationToken) =>
            throw new AssertionException("not used");

        public ValueTask<WindowActionResult> SetBoundsAsync(
            string windowId, int? x, int? y, int? width, int? height, CancellationToken cancellationToken) =>
            throw new AssertionException("not used");

        public ValueTask<WindowCloseResult> CloseAsync(string windowId, CancellationToken cancellationToken) =>
            throw new AssertionException("not used");
    }

    private sealed class OneWindow(string title) : NoWindows
    {
        public override ValueTask<WindowResolveResult> ResolveAsync(
            string processName, int limit, CancellationToken cancellationToken, bool byTitle = false, int offset = 0) =>
            ValueTask.FromResult(new WindowResolveResult(true, true,
                [new WindowCandidate("w1", 4242, "powershell", "normal", true, 0, 0, 800, 600, title)], null));
    }
}
