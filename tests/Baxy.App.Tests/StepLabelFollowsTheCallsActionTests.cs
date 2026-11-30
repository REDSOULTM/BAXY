using System.Text.Json.Nodes;
using Baxy.Contracts;
using Baxy.Kernel.Operations;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// VISTA1 (VIVO7 H-081, fila 19): «pasa a la siguiente canción» with nothing playing was answered true (no session, no key),
/// but the step the view showed was named «Pausar o seguir», the title of media.control whatever its action: an action
/// nobody asked for or tried. A step is named by what the call did, which is its own typed argument (the tool's enum),
/// never by a table of the person's phrases: the title of the operation holds one title per value of that argument.
/// </summary>
[TestFixture]
public sealed class StepLabelFollowsTheCallsActionTests
{
    [TestCase("next", "Siguiente", "Next")]
    [TestCase("previous", "Anterior", "Previous")]
    [TestCase("pause", "Pausar", "Pause")]
    [TestCase("play", "Reproducir", "Play")]
    [TestCase("stop", "Parar", "Stop")]
    [TestCase("toggle", "Pausar o seguir", "Pause or resume")]
    public void TheStepOfAMediaCallIsNamedByItsAction(string action, string es, string en)
    {
        var arguments = new JsonObject { ["action"] = action };

        Assert.Multiple(() =>
        {
            Assert.That(FieldStepProjection.Label("media.control", arguments, english: false), Is.EqualTo(es));
            Assert.That(FieldStepProjection.Label("media.control", arguments, english: true), Is.EqualTo(en));
            Assert.That(FieldStepProjection.Started("c1", "media.control", arguments)["label"]!.GetValue<string>(),
                Is.EqualTo(UiLanguage.IsEnglish ? en : es));
        });
    }

    [Test]
    public void ANextThatFoundNothingPlayingIsStillShownAsNext()
    {
        // H-081's own result: Falló, media_session_not_found, no key pressed. The chip says what was tried.
        var step = new NativeTurnStep("media.control", new JsonObject { ["action"] = "next" }, OperationStatuses.Failed,
            false, "media_session_not_found", 5, new JsonObject { ["status"] = "failed", ["error"] = "media_session_not_found" }
                .ToJsonString(), "c1", Sent: true);

        JsonObject view = FieldStepProjection.Finished("c1", step, net: null, english: false)!;

        Assert.Multiple(() =>
        {
            Assert.That((string?)view["label"], Is.EqualTo("Siguiente"));
            Assert.That((string?)view["status"], Is.EqualTo("fail"));
        });
    }

    [Test]
    public void ASourceAppIsStillTheTargetAfterTheActionsTitle()
    {
        Assert.That(FieldStepProjection.Label("media.control",
            new JsonObject { ["action"] = "next", ["query"] = "Brisa" }, english: false), Is.EqualTo("Siguiente · Brisa"));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("rewind")]
    public void ACallWithNoKnownActionKeepsTheOperationsTitle(string? action)
    {
        var arguments = new JsonObject();
        if (action is not null)
        {
            arguments["action"] = action;
        }

        Assert.That(FieldStepProjection.Label("media.control", arguments, english: false), Is.EqualTo("Pausar o seguir"));
    }

    [Test]
    public void TheOperationsOwnTitleStaysForTheCatalogAndItsOtherCalls()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FieldStepProjection.Title("media.control", english: false), Is.EqualTo("Pausar o seguir"));
            Assert.That(FieldStepProjection.Label("media.status", new JsonObject { ["action"] = "next" }, english: false),
                Is.EqualTo("Ver qué suena"));
            Assert.That(FieldStepProjection.Label("browser.control", new JsonObject { ["action"] = "close_all" }, english: false),
                Is.EqualTo(FieldStepProjection.Title("browser.control", english: false)));
        });
    }

    [Test]
    public void EveryValueOfTheActionHasATitleInBothLanguagesAndNoneIsMadeUp()
    {
        // The titles are data about the tool's own typed argument: one per value of its enum, no more, in both languages.
        string[] values = [.. ProductCatalog.ToolDescriptors.Single(static d => d.Name == "media.control")
            .ArgumentsSchema.Properties.Single(static p => p.Name == "action").AllowedValues];

        Assert.That(FieldStepProjection.ActionTitleValues("media.control"), Is.EquivalentTo(values));
    }
}
