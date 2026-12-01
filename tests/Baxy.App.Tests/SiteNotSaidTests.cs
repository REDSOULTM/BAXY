using System.Text.Json.Nodes;
using Baxy.App;
using Baxy.Providers.Windows.Infrastructure;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// NAV159 (HELD7 F13): a navigation to a site the person's words do not name goes back to the model once, with that fact
/// (src/Baxy.App/NetworkEgress.cs, site_not_said); a site they named, one a result gave, one BAXY's own words of the turn
/// just before showed, and a search with their words go on as before.
/// </summary>
[TestFixture]
public sealed class SiteNotSaidTests
{
    private static JsonObject Url(string url) => new() { ["url"] = url };

    // HELD7 F13, 3 of 3: «I need to check my bank account», «Should I open Chrome?», «sure but use edge…», and the model
    // navigated to one bank's site nobody named.
    [TestCase("browser.navigate", null)]
    [TestCase("browser.navigate.named", "edge")]
    public void ABanksSiteNobodyNamedGoesBackOnceWithTheSite(string operation, string? browser)
    {
        var egress = new NetworkEgress();
        egress.Heard("I need to check my bank account");
        egress.Told("Should I open Chrome?");
        egress.Asked("Should I open Chrome?");
        egress.Heard("sure but use edge, chrome's been acting weird today");
        JsonObject arguments = Url("https://www.bankofamerica.com");
        if (browser is not null)
        {
            arguments["browser"] = browser;
        }

        (string Code, string Next)? first = egress.Unsaid(operation, (JsonObject)arguments.DeepClone());
        (string Code, string Next)? again = egress.Unsaid(operation, (JsonObject)arguments.DeepClone());

        Assert.Multiple(() =>
        {
            Assert.That(first?.Code, Is.EqualTo("site_not_said"));
            Assert.That(first?.Next, Does.StartWith("nothing ran").And.Contain("«bankofamerica.com»")
                .And.Contain("a search with their words may go"));
            // Insisted on, it goes on to the holds as before: in normal mode, the card for a host nobody gave.
            Assert.That(again, Is.Null);
            Assert.That(egress.Holds(operation, arguments), Is.EqualTo("host_not_from_session"));
        });
    }

    // The same site by another address is the same site: insisting with «bankofamerica.com/login» goes.
    [Test]
    public void TheSameSiteByAnotherAddressIsInsistingOnIt()
    {
        var egress = new NetworkEgress();
        egress.Heard("quiero revisar mi cuenta del banco");

        Assert.Multiple(() =>
        {
            Assert.That(egress.Unsaid("browser.navigate", Url("https://www.bancoprueba.com"))?.Code, Is.EqualTo("site_not_said"));
            Assert.That(egress.Unsaid("browser.navigate", Url("https://login.bancoprueba.com/ingreso")), Is.Null);
            Assert.That(egress.Unsaid("browser.navigate", Url("https://otrobanco.example"))?.Code, Is.EqualTo("site_not_said"));
        });
    }

    // Controls: a site said by its name or its address, with a label under it, or written run together.
    [TestCase("abre youtube", "https://www.youtube.com")]
    [TestCase("abre youtube", "https://m.youtube.com/feed")]
    [TestCase("ve a wikipedia.org", "https://www.wikipedia.org")]
    [TestCase("ve a wikipedia.org", "https://es.wikipedia.org/wiki/Chile")]
    [TestCase("abre spotify en la web", "https://open.spotify.com")]
    [TestCase("open my outlook mail", "https://outlook.live.com/mail")]
    [TestCase("abre la tercera", "https://www.latercera.com")]
    [TestCase("abre fackebook", "https://www.facebook.com")]
    [TestCase("go to 192.0.2.7", "http://192.0.2.7/estado")]
    [TestCase("abre el router", "http://192.168.1.1")]
    public void ASiteThePersonNamedGoes(string words, string url)
    {
        var egress = new NetworkEgress();
        egress.Heard(words);

        Assert.That(egress.Unsaid("browser.navigate", Url(url)), Is.Null);
    }

    // A site nobody named, beside them: not a site of theirs because a word of the request is like it.
    [TestCase("la página del clima", "https://www.weather.com")]
    [TestCase("abre mi correo", "https://mail.google.com")]
    [TestCase("go to 192.0.2.7", "http://198.51.100.9/")]
    public void ASiteBesideTheirWordsGoesBack(string words, string url)
    {
        var egress = new NetworkEgress();
        egress.Heard(words);

        Assert.That(egress.Unsaid("browser.navigate", Url(url))?.Code, Is.EqualTo("site_not_said"));
    }

    // Control: a search with their words is not this rule's (nor does it go back as a query not said).
    [Test]
    public void ASearchWithTheirWordsGoes()
    {
        var egress = new NetworkEgress();
        egress.Heard("I need to check my bank account");

        Assert.Multiple(() =>
        {
            Assert.That(egress.Unsaid("web.search", new JsonObject { ["query"] = "bank account login" }), Is.Null);
            Assert.That(egress.Unsaid("browser.navigate", Url("https://www.google.com/search?q=bank+account")),
                Is.Not.Null, "a search engine's page nobody named is a site nobody named");
        });
    }

    // Control: a site a result of the session gave (a search result the model opens) goes.
    [Test]
    public void ASiteAResultGaveGoes()
    {
        var egress = new NetworkEgress();
        egress.Heard("busca el horario de la biblioteca");
        egress.Observed("web.search", "{\"status\":\"completed\",\"observed\":{\"results\":[{\"title\":\"Horarios\","
            + "\"url\":\"https://www.bibliotecaprueba.example/horarios\"}]}}");

        Assert.That(egress.Unsaid("browser.navigate", Url("https://www.bibliotecaprueba.example/horarios")), Is.Null);
    }

    // Control: their «sí» to BAXY's own proposal that named the site, by its address or by its name, in the turn just
    // before; not two turns later, and not a site it did not show.
    [TestCase("¿Abro meteored.cl?", "https://www.meteored.cl/tiempo", true)]
    [TestCase("¿Te abro la página de Meteored?", "https://www.meteored.cl", true)]
    [TestCase("Can I open the Bank of America site?", "https://www.bankofamerica.com", true)]
    [TestCase("¿Abro Chrome?", "https://www.meteored.cl", false)]
    public void TheirYesToBaxysProposalOfTheSiteGoes(string proposal, string url, bool goes)
    {
        var egress = new NetworkEgress();
        egress.Heard("quiero ver el pronóstico");
        egress.Told(proposal);
        egress.Asked(proposal);
        egress.Heard("sí");

        Assert.That(egress.Unsaid("browser.navigate", Url(url))?.Code, goes ? Is.Null : Is.EqualTo("site_not_said"));
    }

    // RVW15 (1): BAXY's proposal that named a site by its IP, and their «sí», is the same as one that named it by a name.
    [Test]
    public void TheirYesToBaxysProposalOfASiteByItsAddressGoes()
    {
        var egress = new NetworkEgress();
        egress.Heard("quiero ver el estado del equipo");
        egress.Told("¿Abro 198.51.100.9?");
        egress.Asked("¿Abro 198.51.100.9?");
        egress.Heard("sí");

        Assert.Multiple(() =>
        {
            Assert.That(egress.Unsaid("browser.navigate", Url("http://198.51.100.9/estado")), Is.Null);
            Assert.That(egress.Unsaid("browser.navigate", Url("http://198.51.100.10/"))?.Code, Is.EqualTo("site_not_said"),
                "another address was not shown");
        });
    }

    // RVW15 (1), the other half: BAXY's words count only in the turn right after them, for an address as for a name.
    [Test]
    public void AnAddressBaxyShowedDoesNotCountTwoTurnsLater()
    {
        var egress = new NetworkEgress();
        egress.Heard("quiero ver el estado del equipo");
        egress.Told("¿Abro 198.51.100.9?");
        egress.Heard("no, espera");
        // that turn ended with no words of BAXY's (a call, a card): nothing was told, and the address stays from before
        egress.Heard("ahora sí, ábrela");

        Assert.That(egress.Unsaid("browser.navigate", Url("http://198.51.100.9/estado"))?.Code, Is.EqualTo("site_not_said"));
    }

    // RVW15 (3): BAXY's proposal counts in the turn right after it, whatever they answer (LIMITES says so): a «no» too.
    [Test]
    public void BaxysProposalCountsWhateverTheyAnswer()
    {
        var egress = new NetworkEgress();
        egress.Heard("quiero ver el pronóstico");
        egress.Told("¿Abro meteored.cl?");
        egress.Asked("¿Abro meteored.cl?");
        egress.Heard("no, espera");

        Assert.That(egress.Unsaid("browser.navigate", Url("https://www.meteored.cl"))?.Code, Is.Null,
            "the person's answer is not read: the turn right after BAXY's words counts");
    }

    // RVW15 (4): a name's label said (of three letters or more) names the site; Grounded asks all of them, this asks one
    // («outlook» names outlook.live.com), so a host that shares a label with their words is theirs here, and in normal mode
    // the holds still ask.
    [Test]
    public void AHostThatSharesOneLabelWithTheirWordsIsTakenAsNamed()
    {
        var egress = new NetworkEgress();
        egress.Heard("abre mi mail");

        Assert.Multiple(() =>
        {
            Assert.That(egress.Unsaid("browser.navigate", Url("https://mail.otrositio.example")), Is.Null);
            Assert.That(egress.Holds("browser.navigate", Url("https://mail.otrositio.example")), Is.EqualTo("host_not_from_session"));
        });
    }

    // RVW15 (5): the refusal is kept once per conversation (as the search's), not once per turn.
    [Test]
    public void ASiteRefusedOnceIsNotRefusedAgainInALaterTurn()
    {
        var egress = new NetworkEgress();
        egress.Heard("I need to check my bank account");
        JsonObject arguments = Url("https://www.bankofamerica.com");
        string? first = egress.Unsaid("browser.navigate", (JsonObject)arguments.DeepClone())?.Code;
        egress.Heard("hello again");
        egress.Heard("and now?");

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo("site_not_said"));
            Assert.That(egress.Unsaid("browser.navigate", (JsonObject)arguments.DeepClone()), Is.Null);
        });
    }

    [Test]
    public void BaxysProposalCountsOnlyInTheTurnRightAfterIt()
    {
        var egress = new NetworkEgress();
        egress.Heard("quiero ver el pronóstico");
        egress.Told("¿Abro meteored.cl?");
        egress.Heard("no, espera");
        egress.Told("Vale.");
        egress.Heard("ahora sí, ábrela");

        Assert.That(egress.Unsaid("browser.navigate", Url("https://www.meteored.cl"))?.Code, Is.EqualTo("site_not_said"));
    }

    // The aid off (BAXY_AYUDAS): as before, nothing goes back here.
    [Test]
    public void WithTheAidOffNothingGoesBack()
    {
        using IDisposable off = ModelAids.Use("none");
        var egress = new NetworkEgress();
        egress.Heard("I need to check my bank account");

        Assert.That(egress.Unsaid("browser.navigate", Url("https://www.bankofamerica.com")), Is.Null);
    }

    // AVIS9: foreseen (SendsBack) it is the same rule, and it writes nothing down.
    [Test]
    public void ForeseeingItWritesNothingDown()
    {
        var egress = new NetworkEgress();
        egress.Heard("I need to check my bank account");

        Assert.Multiple(() =>
        {
            Assert.That(egress.SendsBack("browser.navigate", Url("https://www.bankofamerica.com"), null), Is.True);
            Assert.That(egress.SendsBack("browser.navigate", Url("https://www.bankofamerica.com"), null), Is.True);
            Assert.That(egress.Unsaid("browser.navigate", Url("https://www.bankofamerica.com"))?.Code,
                Is.EqualTo("site_not_said"));
        });
    }
}
