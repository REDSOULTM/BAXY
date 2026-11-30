using System.IO;
using System.Text.Json.Nodes;
using Baxy.Kernel.Operations;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// PERF2 (RVS13's reading of PERF1): the note beside the engine's receipt of «pon el perfil Completo» says only what
/// happened. B1: with no file (a card with room that a start found short, or one whose size is not known) the engine writes
/// nothing («changed»: false) and nothing restarts, and the note said «saved» and a restart. A1: from the second opening on
/// a 4 GB card (BAXY's choice kept, the hello says no card) no note came at all. A4: the person chose in Settings the
/// profile that runs, and the clock line kept saying they chose another.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class CardProfileSavedTests
{
    private const string EngineUnchanged = """{"status":"completed","verification":"readback","observed":{"version":1,"setting":"tool_profile","value":"completo","changed":false}}""";
    private string _root = "";

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("baxy-cardsaved-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    private static IEnumerable<string> Catalog => ProductCatalog.ToolDescriptors.Select(static descriptor => descriptor.Name);

    private static JsonObject Asked(string profile) => new() { ["setting"] = "tool_profile", ["value"] = profile };

    [TestCase(false)]
    [TestCase(null)]
    public void NothingSavedIsNeverToldAsSavedNorARestart(bool? shortCard)
    {
        var profile = new ToolProfile(_root);
        profile.FitCard(new ToolProfile.CardFitted("esencial", 3292, 3704), shortCard);
        Assert.That(File.Exists(Path.Combine(_root, Baxy.Kernel.Policy.ToolProfileStore.FileName)), Is.False, "this start's alone");
        profile.Started(profile.Withheld(Catalog));

        // The engine reads Completo (no file) and writes nothing.
        JsonObject? note = profile.StandInNote(Asked(ToolProfile.Completo));
        TestContext.Out.WriteLine(note?.ToJsonString());
        Assert.That(profile.NeedsSwitch, Is.False, "nothing restarts");
        Assert.That(note, Is.Not.Null, "Esencial runs: the engine's «changed»: false alone reads as Completo set");
        Assert.That((bool?)note!["saved"], Is.False);
        Assert.That(note.ContainsKey("toolsFrom"), Is.False);
        Assert.That((string?)note["running"], Is.EqualTo("Esencial").Or.EqualTo("Essential"));
        Assert.That((string?)note["next"], Does.StartWith("Nothing was saved and nothing restarts now")
            .And.Not.Contain("Right after this reply"));
        JsonObject observed = JsonNode.Parse(NativeTurnLoop.SavedOverTheCard(EngineUnchanged, note))!["observed"]!.AsObject();
        Assert.That((bool?)observed["changed"], Is.False);
        Assert.That((bool?)observed["saved"], Is.False);

        // Diario: the engine writes it, and the mind restarts once this turn ends.
        Baxy.Kernel.Policy.ToolProfileStore.WritePreset(_root, "diario");
        Assert.That(profile.NeedsSwitch, Is.True);
        Assert.That((bool?)profile.StandInNote(Asked("diario"))?["saved"], Is.True);
    }

    [Test]
    public void TheEnginesUnchangedReceiptIsNeverToldAsSaved()
    {
        var saved = new JsonObject { ["saved"] = true, ["toolsFrom"] = "next_request_if_it_fits", ["next"] = "Saved…" };
        Assert.That(NativeTurnLoop.SavedOverTheCard(EngineUnchanged, saved), Is.EqualTo(EngineUnchanged));
        Assert.That(NativeTurnLoop.SavedOverTheCard("not json", saved), Is.EqualTo("not json"));
    }

    [Test]
    public void FromTheSecondOpeningWhatTheCardHeldWhenBaxyChoseIsTold()
    {
        // The first opening on a 4 GB card: BAXY's Esencial kept for this PC (byCard).
        new ToolProfile(_root).FitCard(new ToolProfile.CardFitted("esencial", 3292, 3704), shortCard: true);

        // BAXY opened again: the start serves the kept profile alone and its hello says no card.
        var profile = new ToolProfile(_root);
        profile.FitCard(null, shortCard: true);
        Baxy.Kernel.Policy.ToolProfileStore.WritePreset(_root, ToolProfile.Completo);
        JsonObject? note = profile.StandInNote(Asked(ToolProfile.Completo));
        TestContext.Out.WriteLine(note?.ToJsonString());
        Assert.That(note, Is.Not.Null, "the App knows what the card held when BAXY chose");
        Assert.That((bool?)note!["saved"], Is.True);
        Assert.That((string?)note["running"], Is.EqualTo("Esencial").Or.EqualTo("Essential"));
        Assert.That((double?)note["videoMemoryFreeGb"], Is.EqualTo(3.2));
        Assert.That((double?)note["chosenNeedsGb"], Is.EqualTo(3.6));
        Assert.That((string?)note["measuredAt"], Is.EqualTo("an_earlier_start"), "this start did not try Completo");
        Assert.That((string?)note["next"], Does.Contain("at an earlier start").And.Not.Contain("at the last start"));

        // The first opening's own measure says this start.
        string other = Directory.CreateTempSubdirectory("baxy-cardsaved-").FullName;
        try
        {
            var first = new ToolProfile(other);
            first.FitCard(new ToolProfile.CardFitted("esencial", 3292, 3704), shortCard: true);
            Baxy.Kernel.Policy.ToolProfileStore.WritePreset(other, ToolProfile.Completo);
            Assert.That((string?)first.StandInNote(Asked(ToolProfile.Completo))?["measuredAt"], Is.EqualTo("this_start"));
        }
        finally
        {
            Directory.Delete(other, recursive: true);
        }
    }

    [Test]
    public void ACardWithRoomIsNotTold()
    {
        // A card with room: BAXY's choice goes (FitCard), and nothing is told.
        new ToolProfile(_root).FitCard(new ToolProfile.CardFitted("esencial", 3292, 3704), shortCard: true);
        var profile = new ToolProfile(_root);
        profile.FitCard(null, shortCard: false);
        Baxy.Kernel.Policy.ToolProfileStore.WritePreset(_root, ToolProfile.Completo);
        Assert.That(profile.StandInNote(Asked(ToolProfile.Completo)), Is.Null);
    }

    [Test]
    public void TheProfileThatRunsChosenInSettingsEndsTheStandInForTheClockLine()
    {
        var profile = new ToolProfile(_root);
        Assert.That(profile.Apply(new JsonObject { ["profile"] = ToolProfile.Completo }), Is.Null);
        profile.FitCard(new ToolProfile.CardFitted("esencial", 3292, 3704), shortCard: true);
        JsonObject? told = profile.CardProfileFact();
        Assert.That((bool?)told?["chosen"], Is.True);
        var turn = new JsonObject { ["type"] = "turn.decide" };
        Assert.That(MindSidecarClient.StandInOver(turn.DeepClone().AsObject(), true, told).ContainsKey("standInOver"), Is.False);

        // Esencial, what runs: nothing to relaunch (ARR3), and each turn says the stand-in is over.
        Assert.That(profile.Apply(new JsonObject { ["profile"] = "esencial" }), Is.Null);
        Assert.That((bool?)MindSidecarClient.StandInOver(turn.DeepClone().AsObject(), true, profile.CardProfileFact())["standInOver"],
            Is.True);
        Assert.That(MindSidecarClient.StandInOver(turn.DeepClone().AsObject(), false, null).ContainsKey("standInOver"), Is.False,
            "none told: the request sent before");
    }

    [Test]
    public void FromTheSecondOpeningASizeNotKnownStillTellsWhatTheCardHeldWhenBaxyChose()
    {
        // PERF3 (RVS15 A-c): the start serves BAXY's kept choice alone unless the card has room (llm_server: short is not
        // False); with the size not known no note came, and the engine's receipt alone said «next_request».
        new ToolProfile(_root).FitCard(new ToolProfile.CardFitted("esencial", 3292, 3704), shortCard: true);
        var profile = new ToolProfile(_root);
        profile.FitCard(null, shortCard: null);
        Baxy.Kernel.Policy.ToolProfileStore.WritePreset(_root, ToolProfile.Completo);
        JsonObject? note = profile.StandInNote(Asked(ToolProfile.Completo));
        TestContext.Out.WriteLine(note?.ToJsonString());
        Assert.That((bool?)note?["saved"], Is.True);
        Assert.That((string?)note?["measuredAt"], Is.EqualTo("an_earlier_start"));
    }

    [TestCase(false)]
    [TestCase(null)]
    public void NothingSavedSaysWhatTheNextStartTriesAndWhenTheCardDidNotHoldIt(bool? shortCard)
    {
        // PERF3 (RVS15 A-a): «each start tries Completo first» stops being true once a later start keeps BAXY's choice
        // (byCard). A-i: the time of the figure is said as the saved note says it.
        var profile = new ToolProfile(_root);
        profile.FitCard(new ToolProfile.CardFitted("esencial", 3292, 3704), shortCard);
        string? next = (string?)profile.StandInNote(Asked(ToolProfile.Completo))?["next"];
        TestContext.Out.WriteLine(next);
        Assert.That(next, Does.Contain(" the next start tries ").And.Not.Contain("each start"));
        Assert.That(next, Does.Contain("at this start the graphics card did not hold "));
    }

    [Test]
    public void TheStandInsFigureIsToldAsThisStarts()
    {
        // PERF3 (RVS15 A-g): ARR3's note said «does not fit … now» with the figure this start measured.
        var profile = new ToolProfile(_root);
        Assert.That(profile.Apply(new JsonObject { ["profile"] = ToolProfile.Completo }), Is.Null);
        profile.FitCard(new ToolProfile.CardFitted("esencial", 3292, 3704), shortCard: true);
        string? next = (string?)profile.StandInNote(Asked(ToolProfile.Completo))?["next"];
        TestContext.Out.WriteLine(next);
        Assert.That(next, Does.Contain("did not fit in this graphics card at this start").And.Not.Contain(" now "));
    }

    [Test]
    public void TheClockLineNamesTheCallAsTheWireTakesIt()
    {
        // PERF3 (RVS15 A-b): the line named the profile as shown («Completo», «Complete»); the value the schema takes is
        // «completo», and a call copied as written is refused.
        var profile = new ToolProfile(_root);
        Assert.That(profile.Apply(new JsonObject { ["profile"] = ToolProfile.Completo }), Is.Null);
        profile.FitCard(new ToolProfile.CardFitted("esencial", 3292, 3704), shortCard: true);
        Assert.That((string?)profile.CardProfileFact()?["call"],
            Is.EqualTo(WireNames.Call("baxy.settings.set", Asked(ToolProfile.Completo))));
    }

    [Test]
    public void AMindThatStoppedDoesNotKeepTheStartsFigureForAnotherModelAsked()
    {
        // I191 (RVQ10 A-4): perf3 kept _startFit only until StartAgain; rail5's Stopped() (another model, a mind lost, a
        // switch) clears it too. After a start that stood in Esencial, with BAXY's model gone, a «pon Completo» is not told
        // «BAXY's model restarts»: nothing of that start is true of another model.
        var profile = new ToolProfile(_root);
        profile.FitCard(new ToolProfile.CardFitted("esencial", 3292, 3704), shortCard: true);
        Baxy.Kernel.Policy.ToolProfileStore.WritePreset(_root, ToolProfile.Completo);
        Assert.That(profile.StandInNote(Asked(ToolProfile.Completo)), Is.Not.Null, "while that start runs the note is told");

        profile.Stopped();
        Baxy.Kernel.Policy.ToolProfileStore.WritePreset(_root, ToolProfile.Completo);
        Assert.That(profile.StandInNote(Asked(ToolProfile.Completo)), Is.Null,
            "the start is over: its figures are nobody's now");
    }
}
