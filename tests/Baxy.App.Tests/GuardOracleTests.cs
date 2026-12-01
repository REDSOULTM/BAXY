using System.IO;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// The guard oracle of the decision benches (tests/Baxy.GuardOracle) answers a call as the App's guards would: refused
/// with the observation the model reads, or the call as it would run.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class GuardOracleTests
{
    private const string Draft = """{"call": "message.draft", "arguments": {"channel": "whatsapp", "recipient": "Pedro", "text": "Hola"}}""";

    [Test]
    public void AMessageByAChannelThePersonDidNotNameIsRefusedAsTheModelWouldReadIt()
    {
        var oracle = new GuardOracle.GuardOracle();

        string heard = oracle.Answer("""{"heard": "saluda a Pedro que está aquí", "answering": false}""");
        JsonNode answer = JsonNode.Parse(oracle.Answer(Draft))!;
        JsonNode refused = JsonNode.Parse((string)answer["refused"]!)!;

        Assert.Multiple(() =>
        {
            Assert.That(heard, Is.EqualTo("{}"));
            Assert.That((string?)refused["status"], Is.EqualTo("rejected"));
            Assert.That((string?)refused["error"], Is.EqualTo("channel_not_said"));
            Assert.That((string?)refused["next"], Does.StartWith("nothing ran"));
        });
    }

    [Test]
    public void AMessageByTheChannelThePersonNamedGoesAsWritten()
    {
        var oracle = new GuardOracle.GuardOracle();

        oracle.Answer("""{"heard": "mándale a Pedro por whatsapp que ya voy"}""");
        JsonNode answer = JsonNode.Parse(oracle.Answer(Draft))!;

        Assert.Multiple(() =>
        {
            Assert.That(answer["refused"], Is.Null);
            Assert.That((string?)answer["operation"], Is.EqualTo("message.draft"));
            Assert.That((string?)answer["arguments"]!["channel"], Is.EqualTo("whatsapp"));
            Assert.That(answer["note"], Is.Null);
        });
    }

    [Test]
    public void AGameTheyDidNotNameGoesHeldForTheirYesWithItsCause()
    {
        var oracle = new GuardOracle.GuardOracle();

        oracle.Answer("""{"heard": "pon algo para jugar"}""");
        JsonNode answer = JsonNode.Parse(oracle.Answer("""{"call": "game.launch", "arguments": {"title": "Rocket League"}}"""))!;

        Assert.Multiple(() =>
        {
            Assert.That((string?)answer["operation"], Is.EqualTo("game.launch"));
            Assert.That((string?)answer["held"], Is.EqualTo("game_title_not_said"));
        });
    }

    // PROC1 (LIMITES fila 6): a search with none of their words goes back once, and made again it is held for their
    // «sí» (it went unheld before); the bench reads it as the App would.
    [Test]
    public void ASearchTheyDidNotSayGoesBackOnceAndMadeAgainIsHeldForTheirYes()
    {
        var oracle = new GuardOracle.GuardOracle();
        const string Search = """{"call": "media.play.youtube", "arguments": {"query": "Quelentaro"}}""";

        oracle.Answer("""{"heard": "pon algo de Jelentaro"}""");
        JsonNode first = JsonNode.Parse(oracle.Answer(Search))!;
        JsonNode again = JsonNode.Parse(oracle.Answer(Search))!;

        Assert.Multiple(() =>
        {
            Assert.That((string?)JsonNode.Parse((string)first["refused"]!)!["error"], Is.EqualTo("query_not_said"));
            Assert.That(again["refused"], Is.Null);
            Assert.That((string?)again["held"], Is.EqualTo("query_not_said"));
            Assert.That((string?)again["arguments"]!["query"], Is.EqualTo("Quelentaro"));
        });
    }

    // NAV159 (HELD7 F13): a site nobody named goes back once, and made again it is held for their «sí» as before; a site
    // BAXY's question showed goes on to that hold at once. The bench passes the question as the App does.
    [TestCase("Should I open Chrome?", "site_not_said")]
    [TestCase("Should I open bankofamerica.com?", null)]
    public void ASiteNobodyNamedGoesBackOnceUnlessBaxysQuestionShowedIt(string question, string? refused)
    {
        var oracle = new GuardOracle.GuardOracle();
        const string Navigate = """{"call": "browser.navigate", "arguments": {"url": "https://www.bankofamerica.com"}}""";

        oracle.Answer("""{"heard": "I need to check my bank account"}""");
        Assert.That(oracle.Answer(new JsonObject { ["asked"] = true, ["question"] = question }.ToJsonString()),
            Is.EqualTo("{}"));
        oracle.Answer("""{"heard": "sure but use edge"}""");
        JsonNode first = JsonNode.Parse(oracle.Answer(Navigate))!;
        JsonNode again = JsonNode.Parse(oracle.Answer(Navigate))!;

        Assert.Multiple(() =>
        {
            Assert.That(first["refused"] is null ? null : (string?)JsonNode.Parse((string)first["refused"]!)!["error"],
                Is.EqualTo(refused));
            Assert.That((string?)again["held"], Is.EqualTo("host_not_from_session"));
        });
    }

    [Test]
    public void BaxysAnswerIsToldToo()
    {
        var oracle = new GuardOracle.GuardOracle();

        oracle.Answer("""{"heard": "quiero ver el pronóstico"}""");
        Assert.That(oracle.Answer("""{"told": "Puedo abrirte meteored.cl si quieres."}"""), Is.EqualTo("{}"));
        oracle.Answer("""{"heard": "dale"}""");

        Assert.That(JsonNode.Parse(oracle.Answer(
            """{"call": "browser.navigate", "arguments": {"url": "https://www.meteored.cl"}}"""))!["refused"], Is.Null);
    }

    [Test]
    public void AResultComesBackAsTheModelReadsItAndACallThatGoesUnheldSaysSo()
    {
        var oracle = new GuardOracle.GuardOracle();

        oracle.Answer("""{"heard": "mándale a Pedro por whatsapp que ya voy"}""");
        JsonNode answer = JsonNode.Parse(oracle.Answer(Draft))!;
        JsonNode ran = JsonNode.Parse(oracle.Answer(
            """{"ran": "message.draft", "arguments": {}, "observation": "{\"status\":\"completed\"}"}"""))!;

        Assert.Multiple(() =>
        {
            Assert.That(answer["held"], Is.Null);
            Assert.That((string?)JsonNode.Parse((string)ran["observation"]!)!["status"], Is.EqualTo("completed"));
        });
    }

    [Test]
    public void AnOperationNoCatalogHasIsRefusedAsUnknown()
    {
        JsonNode answer = JsonNode.Parse(new GuardOracle.GuardOracle().Answer("""{"call": "nada.inventado", "arguments": {}}"""))!;

        Assert.That((string?)JsonNode.Parse((string)answer["refused"]!)!["error"], Is.EqualTo("unknown_operation"));
    }

    [Test]
    public void AWriteThatLeavesOutTheFolderNamedIsRefusedBySaidFolders()
    {
        string home = Path.Combine(Path.GetTempPath(), "baxy-oracle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(home, "banco-local"));
        try
        {
            var oracle = new GuardOracle.GuardOracle(label => label == "home" ? home : null);
            var heard = new JsonObject
            {
                ["heard"] = $@"guarda en {home}\banco-local un archivo recados.txt que diga: comprar pan",
            };
            oracle.Answer(heard.ToJsonString());

            JsonNode answer = JsonNode.Parse(oracle.Answer(
                """{"call": "file.write", "arguments": {"path": "recados.txt", "text": "comprar pan"}}"""))!;

            Assert.That((string?)JsonNode.Parse((string)answer["refused"]!)!["error"], Is.EqualTo("said_folder_left_out"));
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    // The limits of SaidVerbs (SAYV2 and SAYV3): «sobrescribe» puts the file's hash on the write, «agrégale» append on a
    // write over the file and «copia» copy on a move, through the oracle as through NativeTurnLoop.ExecuteAsync.
    [TestCase("sobrescribe jugadores.txt de Documentos con: Matías, arquero", "file.write",
        """{"path": "documents/jugadores.txt", "text": "Matías, arquero"}""", "expectedSha256")]
    [TestCase("agrégale a jugadores.txt de Documentos la línea: Matías, arquero", "file.write",
        """{"path": "documents/jugadores.txt", "text": "Matías, arquero"}""", "append")]
    [TestCase("copia jugadores.txt de Documentos a Respaldo", "filesystem.sandbox.move.named",
        """{"sourceFileName": "jugadores.txt", "destinationRelativePath": "Respaldo/jugadores.txt", "path": "documents"}""",
        "copy")]
    public void AVerbOfAMeasuredLimitRewritesTheCall(string words, string operation, string arguments, string key)
    {
        string home = Path.Combine(Path.GetTempPath(), "baxy-oracle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(home, "Documents"));
        File.WriteAllText(Path.Combine(home, "Documents", "jugadores.txt"), "Benja, delantero\nTomi, defensa\nFeña, volante\n");
        try
        {
            var oracle = new GuardOracle.GuardOracle(label => label == "documents" ? Path.Combine(home, "Documents") : null);
            oracle.Answer(new JsonObject { ["heard"] = words }.ToJsonString());

            JsonNode answer = JsonNode.Parse(oracle.Answer(
                new JsonObject { ["call"] = operation, ["arguments"] = JsonNode.Parse(arguments) }.ToJsonString()))!;

            Assert.Multiple(() =>
            {
                Assert.That(answer["arguments"]?[key]?.ToJsonString(), Is.Not.Null.And.Not.EqualTo("\"53\""));
                Assert.That((string?)answer["note"], Does.Contain("the person said to"));
            });
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }

    // LEYOPE1 (LEY159L §1c): «súmale 53» no longer puts «+» before the model's «53»; the call goes to the Calculator as
    // written (its refusal says what the display shows) and carries no note of an operation the person named.
    [TestCase("a lo que tiene la calculadora súmale 53", "53")]
    [TestCase("pon 53 en la calculadora y dime la suma con lo que había", "53")]
    [TestCase("multiplícalo por 2,5", "2,5")]
    public void ABareNumberGoesToTheCalculatorAsWritten(string words, string expression)
    {
        var oracle = new GuardOracle.GuardOracle(_ => null);
        oracle.Answer(new JsonObject { ["heard"] = words }.ToJsonString());

        JsonNode answer = JsonNode.Parse(oracle.Answer(new JsonObject
        {
            ["call"] = "calculator.expression.evaluate",
            ["arguments"] = new JsonObject { ["expression"] = expression },
        }.ToJsonString()))!;

        Assert.Multiple(() =>
        {
            Assert.That((string?)answer["operation"], Is.EqualTo("calculator.expression.evaluate"));
            Assert.That((string?)answer["arguments"]?["expression"], Is.EqualTo(expression));
            Assert.That(answer["note"], Is.Null);
        });
    }

    // RVSAYV3, LIN159F (RVLIN159 B1): «sobrescribe» with a file.edit. The oracle answers what NativeTurnLoop.ExecuteAsync
    // sends: the file.edit as the model wrote it, which fits its schema, and no note of an overwrite. The rule that gave it
    // file.write's arguments under the hash (a call the kernel refused, read by a bench as a whole-file write) went.
    [Test]
    public void AnOverwriteOfAnEditGoesAsTheEditTheModelWrote()
    {
        string home = Path.Combine(Path.GetTempPath(), "baxy-oracle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(home, "Documents"));
        File.WriteAllText(Path.Combine(home, "Documents", "jugadores.txt"), "Benja, delantero\nTomi, defensa\nFeña, volante\n");
        try
        {
            var oracle = new GuardOracle.GuardOracle(label => label == "documents" ? Path.Combine(home, "Documents") : null);
            oracle.Answer(new JsonObject { ["heard"] = "sobrescribe jugadores.txt de Documentos con la palabra pendiente" }
                .ToJsonString());

            JsonNode answer = JsonNode.Parse(oracle.Answer(new JsonObject
            {
                ["call"] = "file.edit",
                ["arguments"] = new JsonObject
                {
                    ["path"] = "documents/jugadores.txt", ["oldText"] = "Benja, delantero", ["newText"] = "pendiente",
                },
            }.ToJsonString()))!;
            using var given = System.Text.Json.JsonDocument.Parse(answer["arguments"]!.ToJsonString());

            Assert.Multiple(() =>
            {
                Assert.That((string?)answer["operation"], Is.EqualTo("file.edit"));
                Assert.That(answer["arguments"]?.ToJsonString(), Is.EqualTo(new JsonObject
                {
                    ["path"] = "documents/jugadores.txt", ["oldText"] = "Benja, delantero", ["newText"] = "pendiente",
                }.ToJsonString()));
                Assert.That((string?)answer["note"], Is.Null.Or.Not.Contain("overwrite"));
                Assert.That(Baxy.Kernel.Operations.ProductCatalog.TryGet("file.edit",
                        out Baxy.Kernel.Operations.ProductOperationDescriptor? edit) && edit is not null
                    && Baxy.Kernel.Operations.OperationArgumentValidator.IsValid(given.RootElement, edit.ArgumentsSchema),
                    Is.True);
            });
        }
        finally
        {
            Directory.Delete(home, recursive: true);
        }
    }
}
