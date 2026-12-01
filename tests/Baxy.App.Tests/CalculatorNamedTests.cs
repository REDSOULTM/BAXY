using System.IO;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// A currency result with the Calculator's name in the person's words (src/Baxy.App/CalculatorNamed.cs). Encargo 61
/// (banco de uso R18): the result keeps its figure and says the fact and the call with the expression; SAYV2: never that
/// they asked for it, and a negation is the model's to read.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class CalculatorNamedTests
{
    private static string Currency(string amount, string rate) =>
        "{\"status\":\"completed\",\"verification\":\"output_only\",\"observed\":{\"version\":1,\"source\":\"currency\","
        + "\"results\":[{\"from\":\"CLP\",\"to\":\"COP\",\"amount\":" + amount + ",\"rate\":" + rate
        + ",\"date\":\"2026-11-03\",\"converted\":812500.00}],\"resultCount\":1,\"answeredBy\":\"Frankfurter\"}}";

    private static string? CalculatorNext(string words, string observation, string operation = "web.search")
    {
        var named = new CalculatorNamed();
        named.Heard(words);
        return JsonNode.Parse(named.WithCalculatorNamed(operation, observation))!["observed"]?["next"]?.GetValue<string>();
    }

    private static string[]? NamedInWords(string words, string observation)
    {
        var named = new CalculatorNamed();
        named.Heard(words);
        return JsonNode.Parse(named.WithCalculatorNamed("web.search", observation))!["observed"]?["namedInWords"]?
            .AsArray().Select(name => (string)name!).ToArray();
    }

    // Encargo 61 (banco de uso R18, 6 of 6): «usa la calculadora para pasar…» went to the currency search, and the model
    // said the figure and never opened the Calculator. The result keeps the figure and says the call with the expression.
    [TestCase("Usa la calculadora para pasar 250 mil pesos chilenos a pesos colombianos con la tasa de hoy")]
    [TestCase("en la calcu pásame esos pesos")]
    [TestCase("Open the Windows calculator and convert it at today's rate")]
    public void ACurrencyResultSaysTheCallWhenTheirWordsNameTheCalculator(string words)
    {
        string? next = CalculatorNext(words, Currency("250000", "3.25"));

        Assert.Multiple(() =>
        {
            Assert.That(next, Does.Contain("""calculator_expression_evaluate {"expression":"250000*3.25"}"""));
            // SAYV2: the fact (the name is in their words) and the call, never that they asked for it.
            Assert.That(next, Does.Not.Contain("asked"));
            Assert.That(NamedInWords(words, Currency("250000", "3.25")), Is.EqualTo(new[] { "Calculator" }));
        });
    }

    [TestCase("Pasa 250 mil pesos chilenos a pesos colombianos con la tasa de hoy")]
    [TestCase("¿a cuánto calculas que está el dólar?")]
    [TestCase("calcula cuánto son 250 mil pesos chilenos en colombianos")]
    public void ACurrencyResultStaysAsItIsWhenTheirWordsDoNotNameIt(string words) =>
        Assert.That(CalculatorNext(words, Currency("250000", "3.25")), Is.Null);

    // Encargo 61b: the Calculator is named by any name of the application the operation presses its keypad in, as the
    // names data hold it (app_aliases: its name and its abbreviations, whole words), not by a list of this aid's own.
    [TestCase("pásalo en la calc a pesos colombianos")]
    [TestCase("hazlo con la Calculadora de Windows")]
    [TestCase("abre la calc y pásame 1250.50 dólares a pesos mexicanos al cambio de hoy")]
    [TestCase("no sé a cuánto está el cambio hoy, así que hazlo en la calculadora: 18000 yenes a pesos argentinos")]
    public void TheCalculatorIsNamedByAnyNameOfItsApplication(string words) =>
        Assert.That(CalculatorNext(words, Currency("250000", "3.25")), Does.Contain("calculator_expression_evaluate"));

    // SAYV2 (SAYV1 uso 6): a negation is the model's to read. Encargo 61b cut their words into clauses at a list of
    // negations and joints and said «the person asked» when none came before the name, so «la calculadora déjala
    // cerrada» was told as asked; now the result says only that the name is in their words, and the call.
    [TestCase("no uses la calculadora, dime la tasa de hoy")]
    [TestCase("pasa esos pesos sin la calculadora")]
    [TestCase("la calculadora déjala cerrada, pásame los pesos")]
    [TestCase("Don't use the calculator, just tell me the rate")]
    public void ANegationIsLeftToTheModel(string words) =>
        Assert.Multiple(() =>
        {
            Assert.That(NamedInWords(words, Currency("250000", "3.25")), Is.EqualTo(new[] { "Calculator" }));
            Assert.That(CalculatorNext(words, Currency("250000", "3.25")), Does.Not.Contain("asked"));
        });

    // What the Calculator can take: at most 6 decimals (the catalog's expression); a rate they round to nothing, or an
    // amount past its 12 digits, has no call to offer. Any other search or call stays as it is.
    [TestCase("1", "0.70774", "1*0.70774")]
    [TestCase("200000", "0.000241234", "200000*0.000241")]
    [TestCase("12.5", "940.25", "12.5*940.25")]
    public void TheExpressionIsOneTheCalculatorTakes(string amount, string rate, string expression) =>
        Assert.That(CalculatorNext("en la calculadora", Currency(amount, rate)), Does.Contain($"\"expression\":\"{expression}\""));

    [TestCase("1", "0.0000001")]
    [TestCase("1000000000000", "3.25")]
    public void AValueTheCalculatorCannotTakeHasNoCall(string amount, string rate) =>
        Assert.That(CalculatorNext("en la calculadora", Currency(amount, rate)), Is.Null);

    [Test]
    public void OtherResultsStayAsTheyAre()
    {
        string web = """{"status":"completed","observed":{"source":"web","results":[{"title":"t"}]}}""";
        var named = new CalculatorNamed();
        named.Heard("en la calculadora");

        Assert.Multiple(() =>
        {
            Assert.That(named.WithCalculatorNamed("web.search", web), Is.EqualTo(web));
            Assert.That(named.WithCalculatorNamed("file.find", Currency("1", "2")), Is.EqualTo(Currency("1", "2")));
            Assert.That(named.WithCalculatorNamed("web.search", "no es json"), Is.EqualTo("no es json"));
        });
    }

    // RVSAYV3 (prueba 3): the decision bench's currency receipts (scripts/renew/decisiones/casos) still told the model the
    // receipt SAYV2 took out («the person asked to compute this in the Calculator…»), and a negated name got no call, so
    // that family measured nothing of this change. Each currency receipt there is what this class makes of it from the
    // case's words: the bench reads what the App gives.
    [TestCase("herramienta_nombrada.json")]
    [TestCase("r18_flota.json")]
    public void TheBenchsCurrencyReceiptsAreTheOnesTheAppGives(string family)
    {
        string path = Path.Combine(RepositoryRoot(), "scripts", "renew", "decisiones", "casos", family);
        Assume.That(File.Exists(path), Is.True, "needs the decision bench, which is not in the public repository");
        JsonArray cases = JsonNode.Parse(File.ReadAllText(path))!["casos"]!.AsArray();
        int compared = 0;
        int withCall = 0;
        Assert.Multiple(() =>
        {
            foreach (JsonNode? one in cases)
            {
                string words = (string)one!["frases"]!.AsArray().Single()!;
                foreach (JsonNode? receipt in one["recibos"]?.AsArray() ?? [])
                {
                    if ((string?)receipt!["op"] != "web.search" || receipt["da"]?["observed"] is not JsonObject observed
                        || (string?)observed["source"] != "currency")
                        continue;
                    var bare = (JsonObject)receipt["da"]!.DeepClone();
                    ((JsonObject)bare["observed"]!).Remove("next");
                    ((JsonObject)bare["observed"]!).Remove("namedInWords");
                    var named = new CalculatorNamed();
                    named.Heard(words);
                    JsonNode given = JsonNode.Parse(named.WithCalculatorNamed("web.search", bare.ToJsonString()))!;
                    Assert.That(JsonNode.DeepEquals(given, receipt["da"]), Is.True,
                        $"{one["id"]}: the bench has {receipt["da"]!.ToJsonString()}, the App gives {given.ToJsonString()}");
                    compared++;
                    withCall += observed["next"] is null ? 0 : 1;
                }
            }
        });

        // 33 cases, one currency receipt each: the 26 whose words name the Calculator (a negation before it or not)
        // carry the call.
        Assert.That((compared, withCall), Is.EqualTo((33, 26)));
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Baxy.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Baxy.slnx was not found.");
    }

    // The words of the turn that asked still hold when the person answers its «sí»; after Clear none do.
    [Test]
    public void AnAnswerKeepsTheTurnsWordsAndClearDropsThem()
    {
        var named = new CalculatorNamed();
        named.Heard("pásame 250 mil pesos chilenos a colombianos en la calculadora");
        named.Answered("sí");
        string answered = named.WithCalculatorNamed("web.search", Currency("250000", "3.25"));
        named.Clear();

        Assert.Multiple(() =>
        {
            Assert.That(JsonNode.Parse(answered)!["observed"]?["next"], Is.Not.Null);
            Assert.That(named.WithCalculatorNamed("web.search", Currency("250000", "3.25")),
                Is.EqualTo(Currency("250000", "3.25")));
        });
    }
}
