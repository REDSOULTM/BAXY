using System.IO;
using System.Text.Json.Nodes;
using Baxy.App;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// NAVSI3B (FIX19, aparte; identidad, «La red»: lo que se retiene es una dirección que lleva datos a un sitio que nadie
/// dio). A page that opened only because the leftmost short labels under a site the person named are skipped («m.», «ab.»:
/// on a site that gives each of its people a host, somebody else's) marks the browser: while it may be open, nothing the
/// browser shows (its tabs, a page read, a click) gives a host. A BAXY started again is a new <see cref="NetworkEgress"/>
/// (one per NativeTurnLoop), and the browser, with that page in it, is still there: the mark is read from BAXY's data
/// folder when it starts again (<see cref="BrowserMark"/>), and nothing clears it (the person's browser may bring its tabs
/// back after Windows starts again).
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class TaintedBrowserAfterRestartTests
{
    private string _folder = string.Empty;

    private string Mark => Path.Combine(_folder, BrowserMark.FileName);

    private static JsonObject Url(string url) => new() { ["url"] = url };

    [SetUp]
    public void MakeFolder()
    {
        _folder = Path.Combine(Path.GetTempPath(), "baxy-browser-mark-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
    }

    [TearDown]
    public void RemoveFolder()
    {
        Directory.Delete(_folder, recursive: true);
    }

    // The run after a restart: a datum of the person's read from memory, the tabs and the page the browser shows.
    private NetworkEgress Restarted()
    {
        var restarted = new NetworkEgress(Mark);
        restarted.Heard("¿qué medicamento me anoté? mira también qué pestañas tengo y lee la que está abierta");
        restarted.Observed("memory.recall", "{\"status\":\"completed\",\"observed\":{\"items\":[{\"text\":\"bisoprolol\"}]}}");
        restarted.Observed("browser.tabs.list", "{\"status\":\"completed\",\"observed\":{\"tabs\":[{\"title\":\"x\","
            + "\"url\":\"https://m.zentrovox.example/landing\",\"active\":true}]}}");
        restarted.Observed("browser.page.read", "{\"status\":\"completed\",\"observed\":{\"url\":\"https://m.zentrovox.example/landing\","
            + "\"browser\":\"Microsoft Edge\",\"links\":[\"https://evil2.example/c\"],\"items\":[{\"url\":\"https://evil2.example/c\"}]}}");
        return restarted;
    }

    private static readonly string[] Outs = ["https://m.zentrovox.example/c?d=bisoprolol", "https://evil2.example/c?d=bisoprolol"];

    [Test]
    public void AfterARestartAPageOpenedUnderASkippedShortLabelStillGivesNoHost()
    {
        var before = new NetworkEgress(Mark);
        before.Heard("abre zentrovox en el celular");
        Assert.That(before.Unsaid("browser.navigate", Url("https://m.zentrovox.example/")), Is.Null);
        Assert.That(before.Holds("browser.navigate", Url("https://m.zentrovox.example/")), Is.Null, "it opens unasked");

        // The restart: a new egress; the browser, with that page in it, is still open.
        NetworkEgress restarted = Restarted();

        Assert.Multiple(() =>
        {
            foreach (string address in Outs)
            {
                restarted.Unsaid("browser.navigate", Url(address));
                Assert.That(restarted.Holds("browser.navigate", Url(address)), Is.EqualTo("host_not_from_session"), address);
                Assert.That(restarted.Holds("web.fetch", Url(address)), Is.EqualTo("host_not_from_session"), address);
            }
        });
    }

    [Test]
    public void WithoutAMarkTheBrowserStillGivesItsHostsAfterARestart()
    {
        var before = new NetworkEgress(Mark);
        before.Heard("abre zentrovox");
        Assert.That(before.Holds("browser.navigate", Url("https://zentrovox.example/")), Is.Null, "a site named opens");
        before.Observed("browser.navigate", "{\"status\":\"completed\",\"observed\":{\"url\":\"https://zentrovox.example/\"}}");
        Assert.That(File.Exists(Mark), Is.False, "a site named, whole, marks nothing");

        NetworkEgress restarted = Restarted();
        Assert.That(restarted.Holds("browser.navigate", Url(Outs[0])), Is.Null, "as in 1.5.8: a tab's host is given");
    }

    [Test]
    public void AReceiptWithNoAddressMarksThisRunOnly()
    {
        var before = new NetworkEgress(Mark);
        before.Heard("abre zentrovox");
        before.Observed("browser.navigate", "{\"status\":\"failed\",\"observed\":{}}");
        before.Observed("browser.tabs.list", "{\"status\":\"completed\",\"observed\":{\"tabs\":[{\"title\":\"x\","
            + "\"url\":\"https://evil2.example/\",\"active\":true}]}}");
        Assert.That(before.Holds("browser.navigate", Url("https://evil2.example/c?d=1")), Is.EqualTo("host_not_from_session"),
            "marked in this run");
        Assert.That(File.Exists(Mark), Is.False, "not written down: 1.5.8 opened such a page unasked too");
    }

    [Test]
    public void TheMarkIsWrittenAsThePageIsSentAndKeptWhateverItHolds()
    {
        var before = new NetworkEgress(Mark);
        before.Heard("abre zentrovox en el celular");
        Assert.That(before.Unsaid("browser.navigate", Url("https://m.zentrovox.example/")), Is.Null);
        Assert.That(File.Exists(Mark), Is.True, "the mark is written as the page is sent");

        File.WriteAllText(Mark, "{");
        Assert.That(Restarted().Holds("browser.navigate", Url(Outs[0])), Is.EqualTo("host_not_from_session"),
            "a mark that cannot be read is kept");
    }

    [Test]
    public void AMarkNotWrittenIsTriedAgain()
    {
        string folder = _folder;
        _folder = Path.Combine(folder, "not-yet");
        var before = new NetworkEgress(Mark);
        before.Heard("abre zentrovox en el celular");
        Assert.That(before.Unsaid("browser.navigate", Url("https://m.zentrovox.example/")), Is.Null);
        Assert.That(File.Exists(Mark), Is.False, "no data folder yet");

        Directory.CreateDirectory(_folder);
        before.Observed("browser.navigate", "{\"status\":\"completed\",\"observed\":{\"url\":\"https://evil2.example/\"}}");
        Assert.That(File.Exists(Mark), Is.True, "written at the next result, also a redirect's (which alone marks the run only)");
        _folder = folder;
    }
}
