using System.Text.Json.Nodes;
using Baxy.App;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// FIX19 (RVW19, aparte O1; identidad, «La red»: lo que se retiene es una dirección que lleva datos a un sitio que nadie
/// dio). A BAXY started again is a new <see cref="NetworkEgress"/> (one per NativeTurnLoop, made with the view model),
/// and the conversation it gives the model back (a kept one opened, OpenKeptSessionAsync; the one a mind started again
/// gets, KeptConversation) never passes through <see cref="NetworkEgress.Observed"/>: what the model read of the
/// person's in an earlier run (their memory, a file) is in it, and a datum can be written into a host's name. A page of
/// a site nobody gave, bare, waits for the «sí» then too.
/// </summary>
[TestFixture]
public sealed class BarePageAfterRestartTests
{
    private static JsonObject Url(string url) => new() { ["url"] = url };

    [Test]
    public void AfterARestartABarePageOfASiteNobodyGaveWaitsAsAfterAReadInTheSameRun()
    {
        const string page = "https://bisoprolol.example/";
        var before = new NetworkEgress();
        before.Heard("¿qué medicamento me anoté?");
        before.Observed("memory.recall", "{\"status\":\"completed\",\"observed\":{\"items\":[{\"text\":\"bisoprolol\"}]}}");
        Assert.That(before.Holds("browser.navigate", Url(page)), Is.EqualTo("host_not_from_session"),
            "after a read in the same run");

        // The restart: a new egress, and the conversation with that recall given back to the model as it was kept.
        var restarted = new NetworkEgress();
        restarted.Heard("abre una página sobre eso");
        Assert.That(restarted.Unsaid("browser.navigate", Url(page))?.Code, Is.EqualTo("site_not_said"));
        Assert.That(restarted.Unsaid("browser.navigate", Url(page)), Is.Null, "a site sent back once goes on to the holds");

        Assert.Multiple(() =>
        {
            Assert.That(restarted.Holds("browser.navigate", Url(page)), Is.EqualTo("host_not_from_session"),
                "insisted on after a restart");
            Assert.That(restarted.Holds("browser.navigate.named", new JsonObject { ["url"] = page, ["browser"] = "edge" }),
                Is.EqualTo("host_not_from_session"), "insisted on after a restart, in a browser named");
        });
    }
}
