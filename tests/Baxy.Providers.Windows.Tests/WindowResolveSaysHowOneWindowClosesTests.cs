using System.Text.Json;
using Baxy.Core.Operations;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.Windows;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// CONS1 (VIVO33 caso 31): «cierra la ventana administrator» resolved the console's windows and then closed the application
/// by its name, whose card said «Cerrar app · powershell». The windows a resolve gives say how one of them is closed (its
/// windowId) and that the application's name closes all of them (which one is for the mind to ask when the person's
/// words do not say) (fake windows: nothing real is read).
/// </summary>
[TestFixture]
public sealed class WindowResolveSaysHowOneWindowClosesTests
{
    [Test]
    public async Task SeveralWindowsSayThatTheNameClosesAllAndThatTheWindowIdClosesOneAndAskNothing()
    {
        JsonElement result = await Resolve(Window("w1", "Administrator: Windows PowerShell"), Window("w2", "CONSOLA-ROBLE-31"));

        string next = result.GetProperty("next").GetString()!;
        Assert.Multiple(() =>
        {
            Assert.That(next, Does.StartWith("if the person asked to close one of these windows, app_close with its windowId "
                + "closes only that window, and app_close with appId closes every window of the application"));
            // Not «ask which»: asked of a person who only wanted a window brought to the front (banco CONS1, C4), the
            // model asked which one instead of bringing it. Which one is asked by the mind when the close goes by name.
            Assert.That(next, Does.EndWith("closes every window of the application").And.Not.Contain("ask them"));
            // The windows by their own fields, never by their titles in the sentence.
            Assert.That(next, Does.Not.Contain("PowerShell").And.Not.Contain("ROBLE"));
        });
    }

    [Test]
    public async Task OneWindowSaysTheSameWithNothingToAsk()
    {
        JsonElement result = await Resolve(Window("w1", "Administrator: Windows PowerShell"));

        string next = result.GetProperty("next").GetString()!;
        Assert.Multiple(() =>
        {
            Assert.That(next, Does.StartWith("if the person asked to close this window, app_close with its windowId closes only that window"));
            Assert.That(next, Does.Not.Contain("ask them"));
        });
    }

    [Test]
    public void NoWindowsAddNothingAndAnEarlierNextKeepsItsWordsFirst()
    {
        using JsonDocument none = JsonDocument.Parse("""{"version":1,"windows":[],"count":0}""");
        using JsonDocument had = JsonDocument.Parse("""{"version":1,"windows":[],"count":1,"next":"it was said"}""");

        Assert.Multiple(() =>
        {
            Assert.That(WindowResolveHandler.WithCloseNext(none.RootElement, 0).TryGetProperty("next", out _), Is.False);
            Assert.That(WindowResolveHandler.WithCloseNext(had.RootElement, 1).GetProperty("next").GetString(),
                Does.StartWith("it was said; if the person asked to close this window"));
        });
    }

    private static WindowCandidate Window(string id, string title) =>
        new(id, 4242, "powershell", "normal", false, 0, 0, 800, 600, title);

    private static async Task<JsonElement> Resolve(params WindowCandidate[] windows)
    {
        OperationOutcome outcome = await new WindowResolveHandler(new Windows(windows)).ExecuteAsync(
            new OperationInvocation("r", "m", "i", JsonDocument.Parse("{\"process\":\"powershell\"}").RootElement),
            CancellationToken.None);
        Assert.That(outcome.Succeeded, Is.True);
        return outcome.Result!.Value;
    }

    private sealed class Windows(WindowCandidate[] windows) : IWindowControlProvider
    {
        public ValueTask<WindowResolveResult> ResolveAsync(
            string processName, int limit, CancellationToken cancellationToken, bool byTitle = false, int offset = 0) =>
            ValueTask.FromResult(new WindowResolveResult(true, true, windows, null));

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
}
