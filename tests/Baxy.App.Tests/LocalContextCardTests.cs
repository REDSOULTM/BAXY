using System.IO;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// VRAM4 (2026-11-12; the owner: «Baxi debe de funcionar en un hardware de 4 GB… Tiene que caber en 4 GB»): with
/// «Automático» the mind fits its context to the video memory free at its start (llm_server.fit_card). The App tells it
/// what the person's profile needs, shows the cells it took, and says a profile the card does not hold whole, with the one
/// that fits, on the running model and on the breakdown card of a start that failed.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class LocalContextCardTests
{
    private string _root = "";
    private string? _before;
    private string? _needs;

    [SetUp]
    public void SetUp()
    {
        _root = Directory.CreateTempSubdirectory("baxy-card-").FullName;
        _before = Environment.GetEnvironmentVariable(LocalContext.Variable);
        _needs = Environment.GetEnvironmentVariable(LocalContext.NeedsVariable);
        Environment.SetEnvironmentVariable(LocalContext.Variable, null);
        Environment.SetEnvironmentVariable(LocalContext.NeedsVariable, null);
    }

    [TearDown]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable(LocalContext.Variable, _before);
        Environment.SetEnvironmentVariable(LocalContext.NeedsVariable, _needs);
        Directory.Delete(_root, recursive: true);
    }

    private static string? Fitting(int cells) => ToolProfile.LargestFitting(cells, null, null);

    [Test]
    public void TheMindIsToldWhatThePersonsProfileNeeds()
    {
        var context = new LocalContext(_root);
        context.ApplyEnvironment("cuda", 30073);
        Assert.That(Environment.GetEnvironmentVariable(LocalContext.NeedsVariable), Is.EqualTo("30073"));
        // «Automático» still gives the mind no context of the App's: it is the mind that fits it to the card.
        Assert.That(Environment.GetEnvironmentVariable(LocalContext.Variable), Is.Null);
        context.ApplyEnvironment("cuda");
        Assert.That(Environment.GetEnvironmentVariable(LocalContext.NeedsVariable), Is.Null);
    }

    [Test]
    public void TheMindIsToldWhenTheFirstNeedIsThePersonsOwn()
    {
        // ARR4 (REVX1 A3-2): a profile the person chose goes alone wherever alone it starts (llm_server.theirs_alone).
        var context = new LocalContext(_root);
        context.ApplyEnvironment("cuda", 43619, [30073], theirs: true);
        Assert.That(Environment.GetEnvironmentVariable(LocalContext.NeedsVariable), Is.EqualTo("43619,30073"));
        Assert.That(Environment.GetEnvironmentVariable(LocalContext.TheirsVariable), Is.EqualTo("1"));
        context.ApplyEnvironment("cuda", 55034, [43619, 30073]);
        Assert.That(Environment.GetEnvironmentVariable(LocalContext.TheirsVariable), Is.Null, "the factory's: none chosen");
        context.ApplyEnvironment("cuda", theirs: true);
        Assert.That(Environment.GetEnvironmentVariable(LocalContext.TheirsVariable), Is.Null, "no need, nothing");
    }

    [Test]
    public void AutomaticIsShownAsTheCellsTheMindTook()
    {
        var context = new LocalContext(_root);
        context.ApplyEnvironment("cuda", 30073);
        Assert.That((int?)context.Json(null, "cuda", switching: false)["automatic"], Is.EqualTo(77824));
        context.Started(ownModel: true, context: 32768);
        Assert.That((int?)context.Json(null, "cuda", switching: false)["automatic"], Is.EqualTo(32768));
        // Another model's mind says nothing of BAXY's own server.
        context.Started(ownModel: false, context: 32768);
        Assert.That((int?)context.Json(null, "cuda", switching: false)["automatic"], Is.EqualTo(77824));
        // Nor do cells the person chose change what «Automático» would take.
        Assert.That(context.Apply(new JsonObject { ["context"] = 65536 }, prefixTokens: null), Is.Null);
        context.ApplyEnvironment("cuda", 30073);
        context.Started(ownModel: true, context: 65536);
        Assert.That((int?)context.Json(null, "cuda", switching: false)["automatic"], Is.EqualTo(77824));
    }

    [Test]
    public void AProfileTheCardDoesNotHoldWholeIsSaidWithTheOneThatFits()
    {
        var found = LocalContext.CardFound.From(new JsonObject { ["freeMb"] = 3400, ["needMb"] = 3881, ["context"] = 61440, ["fitsContext"] = 32768 });
        Assert.That(found, Is.EqualTo(new LocalContext.CardFound(3400, 3881, 61440, 32768)));
        var context = new LocalContext(_root);
        context.ApplyEnvironment("cuda", 55034);
        Assert.That(context.CardShort("completo", Fitting), Is.Null);
        context.Started(ownModel: true, context: 61440, cardShort: found);
        JsonObject said = context.CardShort("completo", Fitting)!;
        Assert.Multiple(() =>
        {
            Assert.That((string?)said["profile"], Is.EqualTo("completo"));
            Assert.That((int?)said["freeMb"], Is.EqualTo(3400));
            Assert.That((int?)said["needMb"], Is.EqualTo(3881));
            Assert.That((string?)said["fittingProfile"], Is.EqualTo("esencial"));
        });
        // A start with room says nothing.
        context.Started(ownModel: true, context: 77824);
        Assert.That(context.CardShort("completo", Fitting), Is.Null);
    }

    [Test]
    public void AStartThatFailedOnACardShortOfMemoryKeepsWhatItFound()
    {
        var reply = new JsonObject
        {
            ["type"] = "error",
            ["startup"] = new JsonObject
            {
                ["cause"] = "lectura_lenta", ["tokensPerS"] = 47, ["needMinutes"] = 31,
                ["cardShort"] = new JsonObject { ["freeMb"] = 3400, ["needMb"] = 3881, ["context"] = 61440 },
            },
        };
        MindStartupFailure failure = MindStartupFailure.FromReply(reply)!;
        Assert.That(failure.CardShort, Is.EqualTo(new LocalContext.CardFound(3400, 3881, 61440, null)));
        var context = new LocalContext(_root);
        context.Failed(failure.CardShort);
        JsonObject said = context.CardShort("completo", Fitting)!;
        Assert.That((int?)said["freeMb"], Is.EqualTo(3400));
        Assert.That(said["fittingProfile"], Is.Null);
        // The next failure with no card found (another cause) does not keep the old one.
        context.Failed(null);
        Assert.That(context.CardShort("completo", Fitting), Is.Null);
        Assert.That(LocalContext.CardFound.From(new JsonObject { ["freeMb"] = 3400 }), Is.Null);
    }

    // FIXW12 (RVW12 I-2): a load still working at its ceiling on a card short of memory has a cause of its own
    // (llm_server.startup_failure, «carga_lenta»): the App takes it with what the card found, and so tries it once and
    // says the card's text (RetryMindOrGiveUp), instead of a «tiempo» («dejó de avanzar») that was false of it.
    [Test]
    public void ALoadStillWorkingAtItsCeilingOnACardShortKeepsItsCauseAndTheCard()
    {
        var reply = new JsonObject
        {
            ["type"] = "error",
            ["startup"] = new JsonObject
            {
                ["cause"] = "carga_lenta",
                ["cardShort"] = new JsonObject { ["freeMb"] = 2900, ["needMb"] = 3880, ["context"] = 77824 },
            },
        };
        MindStartupFailure? failure = MindStartupFailure.FromReply(reply);
        Assert.That(failure, Is.Not.Null, "the App dropped the cause, and the card with it");
        Assert.That(failure!.Cause, Is.EqualTo(MindStartupFailure.LoadStillWorking));
        Assert.That(failure.CardShort, Is.EqualTo(new LocalContext.CardFound(2900, 3880, 77824, null)));
    }

    [Test]
    public void VRAM5_AContextThePersonGaveOffersNoProfileButTheCellsThatFit()
    {
        // AUD1 F4: another profile keeps the person's cells, so «Arrancar en Esencial» would fail again: the cells instead.
        var reply = new JsonObject
        {
            ["type"] = "error",
            ["startup"] = new JsonObject
            {
                ["cause"] = "vram_insuficiente",
                ["cardShort"] = new JsonObject
                {
                    ["freeMb"] = 3400, ["needMb"] = 4232, ["context"] = 77824, ["given"] = true, ["fitsContext"] = 32768,
                },
            },
        };
        MindStartupFailure failure = MindStartupFailure.FromReply(reply)!;
        Assert.That(failure.CardShort, Is.EqualTo(new LocalContext.CardFound(3400, 4232, 77824, 32768, Given: true)));
        var context = new LocalContext(_root);
        context.Failed(failure.CardShort);
        JsonObject said = context.CardShort("completo", Fitting)!;
        Assert.That(said["fittingProfile"], Is.Null, "no profile holds other cells than the person's");
        Assert.That((int?)said["fitsContext"], Is.EqualTo(32768));
        Assert.That((bool?)said["given"], Is.True);
    }

    [Test]
    public void VRAM5_AnIntegratedGpuAndAFullCardReachTheView()
    {
        var reply = new JsonObject
        {
            ["type"] = "error",
            ["startup"] = new JsonObject
            {
                ["cause"] = "vram_insuficiente",
                ["cardShort"] = new JsonObject { ["freeMb"] = 0, ["needMb"] = 4083, ["context"] = 61440, ["integrated"] = true },
            },
        };
        var context = new LocalContext(_root);
        context.Failed(MindStartupFailure.FromReply(reply)!.CardShort);
        Assert.That((bool?)context.CardShort("completo", Fitting)!["integrated"], Is.True);

        // AUD1 F9: a read too slow on a card left without memory.
        // As the mind's reply line is read: parsed from its text.
        JsonObject slow = JsonNode.Parse("""
            {"type":"error","startup":{"cause":"lectura_lenta","tokensPerS":47,"needMinutes":32,"cardFull":{"freeMb":40,"sharedMb":1298}}}
            """)!.AsObject();
        Assert.That(MindStartupFailure.FromReply(slow)!.CardFull, Is.EqualTo(new MindCardFull(40, 1298)));
        slow["startup"]!.AsObject().Remove("cardFull");
        Assert.That(MindStartupFailure.FromReply(slow)!.CardFull, Is.Null);
    }
}
