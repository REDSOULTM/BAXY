using System.Text.Json;
using System.Text.Json.Nodes;
using Baxy.Contracts;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.External;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// SPOT4B (RVSPOT4 §5.2): the receipt the Spotify adapter writes, carried through the kernel's visible facts to the card
/// the App shows, with no field written by hand in between. The name of the typed fact («queryWordsInNowPlaying») is the
/// only seam between the three; a rename on one side would turn the card back to «Verificado» without any other test
/// failing. Receipt with <c>none</c> ⇒ the doubtful chip; a receipt without the field ⇒ «Verificado», as always.
/// </summary>
[TestFixture]
public sealed class SpotifyDoubtCardEndToEndTests
{
    private const string Before = "marea lenta de nora vidal";

    private static string Answer(string nowPlaying, string title) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["effectObserved"] = true,
            ["error"] = null,
            ["title"] = title,
            ["selectedControl"] = "Reproducir",
            ["pressedResult"] = null,
            ["beforeNowPlaying"] = Before,
            ["observedNowPlaying"] = nowPlaying,
            ["playbackEvidence"] = "now_playing_changed",
            ["processId"] = 42,
        });

    /// <summary>Adapter → the handler's success outcome (ExternalCapabilityHandlers: <c>OperationOutcome.Success(receipt.Result)</c>)
    /// → the kernel's visible facts → the step as the App's turn loop keeps it → the card's chip.</summary>
    private static async Task<JsonObject> CardOf(string query, string nowPlaying, string title, bool english = false)
    {
        var adapter = new SpotifyDesktopAdapter(new Runner(Answer(nowPlaying, title)));
        using JsonDocument arguments = JsonDocument.Parse(new JsonObject { ["provider"] = "spotify", ["query"] = query }.ToJsonString());

        ExternalCapabilityReceipt receipt = await adapter.InvokeAsync("media.play.query", arguments.RootElement.Clone(), CancellationToken.None);
        Assert.That(receipt.Verified, Is.True, receipt.ErrorCode);

        OperationOutcome outcome = OperationOutcome.Success(receipt.Result);
        string observation = OperationVisibleFacts.FromOutcome("media.play.query", outcome);
        var step = new NativeTurnStep("media.play.query", new JsonObject(), OperationStatuses.Completed, outcome.Verified, null, 5,
            observation, "c1", Sent: true);
        return FieldStepProjection.Finished("c1", step, net: null, english)!;
    }

    [TestCase(false, "Lo que suena no lleva las palabras de lo buscado")]
    [TestCase(true, "What is playing holds none of the words asked for")]
    public async Task AReceiptWithNoWordOfTheSearchInWhatPlaysIsTheDoubtfulChipOnTheCard(bool english, string said)
    {
        JsonObject view = await CardOf("Los Andamius Cobri", "hojas de papel de tomas arrieta", "Tomas Arrieta - Hojas de Papel", english);

        Assert.Multiple(() =>
        {
            Assert.That((string?)view["status"], Is.EqualTo("doubt"));
            Assert.That((string?)view["reason"], Is.EqualTo(said));
            Assert.That(view.ToJsonString(), Does.Not.Contain("Verificado").And.Not.Contain("Verified"));
        });
    }

    // The control: the song that was asked for. Without the field the same path ends «Verificado» (the typed fact is
    // only written when it was read and holds none of the words).
    [TestCase(false, "Verificado")]
    [TestCase(true, "Verified")]
    public async Task AReceiptWithAWordOfTheSearchInWhatPlaysStaysVerifiedOnTheCard(bool english, string said)
    {
        JsonObject view = await CardOf("Los Andamios", "lluvia de cobre de los andamios", "Los Andamios - Lluvia de Cobre", english);

        Assert.Multiple(() =>
        {
            Assert.That((string?)view["status"], Is.EqualTo("ok"));
            Assert.That((string?)view["obs"], Does.StartWith(said));
            Assert.That(view["reason"], Is.Null);
        });
    }

    private sealed class Runner(string output) : IExternalProcessRunner
    {
        public ValueTask<ExternalProcessResult> RunAsync(
            string executable, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new ExternalProcessResult(0, output, ""));
    }
}
