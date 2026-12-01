using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// The conversations kept on this PC (src/Baxy.App/FieldSessionStore.cs). The mind's export carries the whole
/// conversation, secrets the view masked and what memory calls read included: it never lies on disk in clear.
/// </summary>
[TestFixture]
public sealed class FieldSessionStoreTests
{
    private const string Secret = "hunter2Xy!9Qz";
    private string _root = string.Empty;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "baxy-app-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // Who gave a kept conversation its name: the model may name it again when it closes, never over the person's own.
    [Test]
    public void WhoNamedAConversationIsKeptAndOneKeptBeforeCountsAsThePersons()
    {
        var store = new FieldSessionStore(_root);
        Assert.That(store.Save(Session("byfirst") with { LabelBy = FieldSessionStore.LabelByFirst }), Is.True);
        Assert.That(store.Save(Session("bymodel") with { LabelBy = FieldSessionStore.LabelByModel }), Is.True);
        File.WriteAllText(Path.Combine(_root, "sessions", "older1.json"),
            "{\"schema\":\"baxy.field-session.v1\",\"id\":\"older1\",\"label\":\"Lo de ayer\",\"created\":\"2026-11-01T10:00:00.0000000+00:00\",\"updated\":\"2026-11-01T10:00:00.0000000+00:00\",\"items\":[]}");

        Assert.Multiple(() =>
        {
            Assert.That(store.Load("byfirst")?.LabelBy, Is.EqualTo(FieldSessionStore.LabelByFirst));
            Assert.That(store.Load("bymodel")?.LabelBy, Is.EqualTo(FieldSessionStore.LabelByModel));
            Assert.That(store.Load("older1")?.LabelBy, Is.EqualTo(FieldSessionStore.LabelByPerson));
            Assert.That(store.Rename("bymodel", "Mío") && store.Load("bymodel")?.LabelBy == FieldSessionStore.LabelByPerson,
                Is.True, "a name the person gave stayed the model's");
        });
    }

    [Test]
    public void ASavedSessionIsNotReadableOnDiskAndComesBackWhole()
    {
        var store = new FieldSessionStore(_root);

        Assert.That(store.Save(Session("abc123")), Is.True);

        string file = Path.Combine(_root, "sessions", "abc123.json");
        Assert.That(File.Exists(file), Is.True);
        byte[] onDisk = File.ReadAllBytes(file);
        Assert.That(Contains(onDisk, Secret), Is.False, "the secret lies in clear on disk");
        Assert.That(Contains(onDisk, "contraseña"), Is.False, "the conversation lies in clear on disk");

        FieldSessionStore.Session? loaded = store.Load("abc123");
        Assert.That(loaded, Is.Not.Null);
        Assert.That(loaded!.Mind!.ToJsonString(), Does.Contain(Secret));
        Assert.That((string?)loaded.Items[0]!["text"], Is.EqualTo("mi contraseña es " + Secret));
        Assert.That(loaded.Label, Is.EqualTo("Contraseña"));
        Assert.That(store.List().Select(static s => s.Id), Is.EqualTo(new[] { "abc123" }));
    }

    [Test]
    public void ASessionKeptInClearBeforeIsReadOnceAndKeptSealed()
    {
        Directory.CreateDirectory(Path.Combine(_root, "sessions"));
        string file = Path.Combine(_root, "sessions", "old42.json");
        File.WriteAllText(file, new JsonObject
        {
            ["schema"] = "baxy.field-session.v1",
            ["id"] = "old42",
            ["label"] = "Contraseña",
            ["created"] = "2026-10-20T10:00:00.0000000+00:00",
            ["updated"] = "2026-10-20T10:05:00.0000000+00:00",
            ["items"] = new JsonArray(new JsonObject { ["who"] = "you", ["text"] = "mi contraseña es " + Secret }),
            ["mind"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "mi contraseña es " + Secret }),
        }.ToJsonString());
        var store = new FieldSessionStore(_root);

        Assert.That(store.List().Select(static s => s.Id), Is.EqualTo(new[] { "old42" }));
        Assert.That(store.Load("old42")?.Mind?.ToJsonString(), Does.Contain(Secret));
        Assert.That(Contains(File.ReadAllBytes(file), Secret), Is.False, "the old session stayed in clear");
    }

    // BAXY Renew al máximo 11.4: «olvida todo» and the view's «borrar» leave no conversation behind but the one shown.
    [Test]
    public void DeletingAllLeavesOnlyTheConversationKept()
    {
        var store = new FieldSessionStore(_root);
        foreach (string id in (string[])["old1", "old2", "now3"])
        {
            Assert.That(store.Save(Session(id)), Is.True);
        }

        File.WriteAllText(Path.Combine(_root, "sessions", "old4.json.tmp"), "half");

        Assert.That(store.DeleteAll(keep: "now3"), Is.EqualTo(2));

        Assert.That(Directory.GetFiles(Path.Combine(_root, "sessions")).Select(Path.GetFileName),
            Is.EqualTo(new[] { "now3.json" }));
        Assert.That(store.DeleteAll(), Is.EqualTo(1));
        Assert.That(store.List(), Is.Empty);
    }

    // FLAKY1 (5): after each turn the App saves the conversation in the background, and the next turn's save, the one of
    // «nueva conversación» and the opening of a kept one met it on the same file. Traced (SessionTests, whole class): a save
    // failed on the shared .tmp (IOException, swallowed: «unsaved») and /sessions/load found the file missing (File.Replace
    // had it out of place) and answered 404. Two writers and a reader on one conversation, as there.
    [Test]
    public async Task AConversationBeingSavedIsNeitherReadAsMissingNorLeftUnsaved()
    {
        var store = new FieldSessionStore(_root);
        Assert.That(store.Save(Session("busy1")), Is.True);
        int missing = 0, unsaved = 0;
        using var saved = new CancellationTokenSource();
        Task[] writers =
        [
            .. Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                for (int i = 0; i < 60; i++)
                {
                    if (!store.Save(Session("busy1")))
                    {
                        Interlocked.Increment(ref unsaved);
                    }
                }
            })),
        ];
        Task reader = Task.Run(() =>
        {
            while (!saved.IsCancellationRequested)
            {
                if (store.Load("busy1") is null)
                {
                    Interlocked.Increment(ref missing);
                }
            }
        });

        await Task.WhenAll(writers);
        await saved.CancelAsync();
        await reader;

        Assert.Multiple(() =>
        {
            Assert.That(missing, Is.Zero, "a kept conversation read as missing while it was saved (/sessions/load: 404)");
            Assert.That(unsaved, Is.Zero, "a save that met another one was lost");
        });
    }

    // FLAKY1 (5): the picture a save writes is taken when that save's turn comes. A save that starts while another is still
    // taking its picture writes after it, with the later picture (FLAKYL: a reopened conversation without its last answer,
    // an older picture written over a newer one). The first picture is held until the second save has started.
    [Test]
    public void ASaveThatStartsWhileAnotherTakesItsPictureWritesAfterIt()
    {
        var store = new FieldSessionStore(_root);
        using var taking = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        var first = new Thread(() => store.Save(() =>
        {
            taking.Set();
            go.Wait();
            return Session("order1") with { Label = "first" };
        }));
        first.Start();
        Assert.That(taking.Wait(TimeSpan.FromSeconds(10)), Is.True);
        var second = new Thread(() => store.Save(() => Session("order1") with { Label = "second" }));
        second.Start();
        // the second save either waits its turn (blocked) or, if nothing made it wait, has already written
        bool started = SpinWait.SpinUntil(
            () => !second.IsAlive || second.ThreadState.HasFlag(ThreadState.WaitSleepJoin), TimeSpan.FromSeconds(10));
        go.Set();
        first.Join();
        second.Join();

        Assert.Multiple(() =>
        {
            Assert.That(started, Is.True);
            Assert.That(store.Load("order1")?.Label, Is.EqualTo("second"), "an older picture was written over a newer one");
        });
    }

    private static FieldSessionStore.Session Session(string id) => new(
        id,
        "Contraseña",
        DateTimeOffset.UtcNow.AddMinutes(-5),
        DateTimeOffset.UtcNow,
        new JsonArray(new JsonObject { ["who"] = "you", ["text"] = "mi contraseña es " + Secret }),
        new JsonArray(
            new JsonObject { ["role"] = "user", ["content"] = "mi contraseña es " + Secret },
            new JsonObject { ["role"] = "tool", ["content"] = "{\"value\":\"" + Secret + "\"}" }));

    private static bool Contains(byte[] haystack, string needle) =>
        haystack.AsSpan().IndexOf(Encoding.UTF8.GetBytes(needle)) >= 0
        || haystack.AsSpan().IndexOf(Encoding.Unicode.GetBytes(needle)) >= 0;
}
