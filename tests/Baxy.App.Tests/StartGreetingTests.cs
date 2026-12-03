using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Baxy.Contracts;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// SAL1 (orden del dueño, 01-12-2026): al arrancar, BAXY saluda con el modelo. La App reúne los datos sin el modelo
/// (lo que recuerda, sus alarmas y recordatorios próximos, sus tareas pendientes y el calendario de hoy) y arma el
/// prompt; lo que falta no se le da (que no diga lo que no sabe); lo que el modelo diga no se comprueba. Una vez por arranque.
/// </summary>
[TestFixture]
internal sealed class StartGreetingTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 23, 15, 0, DateTimeKind.Local);

    private static string Utc(DateTime local) =>
        new DateTimeOffset(local).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    [Test]
    public void EachItemKeepsItsDayAndHourAndOneWithoutDateKeepsItsTitle()
    {
        var tasks = new JsonObject
        {
            ["tasks"] = new JsonArray
            {
                new JsonObject { ["title"] = "Llevar el notebook", ["dueUtc"] = Utc(Now.AddHours(9)) },
                new JsonObject { ["title"] = "Comprar pan" },
            },
        };
        var reminders = new JsonArray
        {
            new JsonObject { ["text"] = "Despertar", ["due"] = "2026-12-02 07:00" },
            new JsonObject { ["text"] = "Pagar la luz", ["due"] = "2026-12-03 10:00" },
        };

        Assert.Multiple(() =>
        {
            Assert.That(StartGreeting.Items(tasks, Now, english: false),
                Is.EqualTo(new[] { "mañana 8:15 Llevar el notebook", "Comprar pan" }));
            Assert.That(StartGreeting.Items(reminders, Now, english: false),
                Is.EqualTo(new[] { "mañana 7:00 Despertar", "jueves 3 de diciembre 10:00 Pagar la luz" }));
        });
    }

    [Test]
    public void ThePromptCarriesWhatThereIsAndSaysNothingOfWhatIsMissing()
    {
        string full = StartGreeting.Prompt(Now, ["nombre: Emmanuel"], ["mañana 7:00 Despertar"], ["Comprar pan"],
            ["hoy 23:30 Llamada"], english: false);
        string empty = StartGreeting.Prompt(Now, [], [], [], [], english: false);
        string english = StartGreeting.Prompt(Now, [], ["tomorrow 7:00 Wake up"], [], [], english: true);

        Assert.Multiple(() =>
        {
            Assert.That(full, Does.Contain("23:15").And.Contain("2026").And.Contain("nombre: Emmanuel")
                .And.Contain("mañana 7:00 Despertar").And.Contain("Comprar pan").And.Contain("hoy 23:30 Llamada")
                .And.Contain("disponible").And.Contain("No menciones lo que no sabes"));
            Assert.That(empty, Does.Not.Contain("recuerdas de la persona").And.Not.Contain("alarmas y recordatorios")
                .And.Not.Contain("tareas pendientes").And.Not.Contain("calendario de hoy"));
            Assert.That(english, Does.Contain("Greet").And.Contain("tomorrow 7:00 Wake up").And.Not.Contain("remember of"));
        });
    }

    [Test]
    public void ItGreetsOncePerStart()
    {
        var greeting = new StartGreeting();
        Assert.That(new[] { greeting.Take(), greeting.Take() }, Is.EqualTo(new[] { true, false }));
    }

    // Feria 02-12 (causa 5): the greeting's calendar read started Outlook on every start (16-25 s) and the person's first
    // request waited behind it in the core. The greeting's reads go to the core asking to start nothing (the provider
    // answers at once with Outlook closed); a panel's read as always, with nothing more on the wire.
    [Test]
    public async Task TheGreetingsReadGoesToTheCoreStartingNothingAndAPanelsReadAsAlways()
    {
        using var fake = new FakeMind();
        var sent = new List<OperationRequest>();
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        {
            Ready(viewModel, (prepared, _) =>
            {
                sent.Add(prepared.CreateRequest());
                return Unread(prepared);
            });
            var today = new JsonObject { ["startUtc"] = Utc(Now.Date), ["endUtc"] = Utc(Now.Date.AddDays(1)) };

            _ = await viewModel.SendPanelOperationAsync("calendar.event.list", (JsonObject)today.DeepClone(),
                CancellationToken.None, startsNothing: true);
            _ = await viewModel.SendPanelOperationAsync("calendar.event.list", today, CancellationToken.None);
            viewModel.UseCoreClientForTests(new CoreProcessClient());
        }

        Assert.That(sent, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(sent[0].StartsNothing, Is.True, "the greeting's read starts nothing");
            Assert.That(sent[1].StartsNothing, Is.Null, "a panel's read as always");
            Assert.That(Encoding.UTF8.GetString(ProtocolJson.SerializeToUtf8Bytes(sent[1])), Does.Not.Contain("startsNothing"));
        });
    }

    // Feria 02-12 (causa 5): with the memory off (off by default, MemoryPanel) the greeting asked memory.list on every
    // start and the journal kept a failed memory_disabled each time. The App knows the switch (memory.status at the start,
    // MemorySwitched after): off, it asks nothing; on, it asks as always.
    [Test]
    public async Task WithTheMemoryOffTheGreetingAsksTheMemoryNothingAndWithItOnItAsks()
    {
        using var fake = new FakeMind();
        var asked = new List<string>();
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        {
            Ready(viewModel, (prepared, _) =>
            {
                asked.Add(prepared.OperationName);
                return Unread(prepared);
            });
            typeof(MainWindowViewModel).GetField("_memoryProtector", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(viewModel, new MemoryOperationProtector(
                    new Baxy.Security.Windows.BoundProtectedJsonCodec(new PlainPayload()), Guid.NewGuid().ToString("D")));

            viewModel.ToolProfileState.MemoryOff = true;
            IReadOnlyList<string> off = await viewModel.RememberedAsync(CancellationToken.None);
            int askedOff = asked.Count;
            viewModel.ToolProfileState.MemoryOff = false;
            _ = await viewModel.RememberedAsync(CancellationToken.None);
            viewModel.UseCoreClientForTests(new CoreProcessClient());

            Assert.Multiple(() =>
            {
                Assert.That(off, Is.Empty);
                Assert.That(askedOff, Is.Zero, "the memory is off: memory.list is not asked");
                Assert.That(asked, Is.EqualTo(new[] { "memory.list" }), "the memory is on: it is asked as always");
            });
        }
    }

    // Sealing that keeps the bytes as they are: the test reads which operation went, never what it carried.
    private sealed class PlainPayload : Baxy.Security.Windows.IProtectedPayload
    {
        public string ProtectionMode => "test";

        public byte[] Seal(ReadOnlySpan<byte> plaintext, string purpose) => plaintext.ToArray();

        public byte[] Open(ReadOnlySpan<byte> envelope, string purpose) => envelope.ToArray();
    }

    // A core that says it is ready and answers each call with the test's answer; the view model's own retry registry.
    private static void Ready(MainWindowViewModel viewModel, Func<PreparedOperation, string?, OperationResponse> answers)
    {
        const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        var core = new CoreProcessClient { AnswersForTests = answers };
        typeof(CoreProcessClient).GetField("_ready", Private)!.SetValue(core, true);
        typeof(CoreProcessClient).GetField("_process", Private)!.SetValue(core, Process.GetCurrentProcess());
        viewModel.UseCoreClientForTests(core);
        typeof(MainWindowViewModel).GetField("_retryableOperations", Private)!.SetValue(viewModel, new RetryableOperationRegistry());
    }

    private static OperationResponse Unread(PreparedOperation prepared) => new(
        ProtocolTypes.OperationResponse, Guid.NewGuid().ToString("D"), prepared.MissionId, prepared.InvocationId,
        OperationStatuses.Failed, "{}", Verified: false, Replayed: false, Result: null, ErrorCode: "test_unread");
}
