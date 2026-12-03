using System.Text.Json;
using System.Text.Json.Nodes;
using Baxy.Contracts;
using Baxy.Core.Operations;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.Infrastructure;
using Baxy.Providers.Windows.Memory;
using Baxy.Security.Windows;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// FT/proveedores goal (E4): memory.recall with scope all takes no selector, and may leave it out. The model reads the
/// selector as a plain string (the mind drops «null» from its types), so every recall of everything carried one and read
/// a bare invalid_arguments; now the selector is optional and «all» with one recalls everything.
/// </summary>
[TestFixture]
public sealed class MemoryRecallScopeTests
{
    [Test]
    public void TheCatalogDoesNotRequireASelector()
    {
        Assert.That(ProductCatalog.GetRequired("memory.recall").ArgumentsSchema.Required,
            Is.EquivalentTo(new[] { "scope", "version" }));
    }

    [Test]
    public async Task ScopeAllWithoutASelectorIsAValidRecall()
    {
        using var temporary = new Temporary();
        OperationOutcome outcome = await temporary.RecallAsync(new JsonObject { ["version"] = 1, ["scope"] = "all" });
        Assert.That(outcome.ErrorCode, Is.Not.EqualTo("invalid_arguments"));
    }

    // Uso real 2026-12-01 (versión instalada): asked about BAXY's own repository, the model sent scope all with a
    // selector and read memory_recall_all_takes_no_selector. A recall of everything that also names something is a recall
    // of everything (the selector is left aside), as an exact recall that names nothing already is.
    [Test]
    public async Task ScopeAllWithASelectorRecallsEverything()
    {
        using var temporary = new Temporary();
        temporary.Remember("comida favorita", "pizza");
        JsonObject recalled = await temporary.RecallOpenedAsync(
            new JsonObject { ["version"] = 1, ["scope"] = "all", ["selector"] = "repositorio de BAXY" });
        Assert.That(recalled["records"]!.AsArray(), Has.Count.EqualTo(1));
    }

    // Uso real 2026-12-01: about itself the model reads memory_recall, and BAXY's own facts were nowhere; it searched the
    // web and found other projects. Every recall carries them apart from the person's records: the version installed,
    // the repository only when distribution.json names one, the site, and a short manual of BAXY.
    [Test]
    public async Task ARecallCarriesBaxysOwnFacts()
    {
        using var temporary = new Temporary(new BaxyOwnFacts(
            new BaxyDistribution(BaxyDistribution.GitHub, Path.GetTempPath(), "REDSOULTM/BAXY"), new Version(1, 5, 9)));
        temporary.Remember("comida favorita", "pizza");
        JsonObject recalled = await temporary.RecallOpenedAsync(new JsonObject { ["version"] = 1, ["scope"] = "all" });
        JsonObject baxy = recalled["baxy"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That((string?)baxy["version"], Is.EqualTo("1.5.9"));
            Assert.That((string?)baxy["repository"], Is.EqualTo("https://github.com/REDSOULTM/BAXY"));
            Assert.That((string?)baxy["website"], Is.EqualTo("https://baxy.app"));
            Assert.That((string?)baxy["about"], Is.Not.Null.And.Not.Empty);
            Assert.That(recalled["records"]!.AsArray(), Has.Count.EqualTo(1));
            Assert.That((int?)recalled["totalCount"], Is.EqualTo(1));
        });
    }

    [Test]
    public async Task WithoutARepositoryInTheDistributionTheRecallNamesNone()
    {
        using var temporary = new Temporary(new BaxyOwnFacts(
            new BaxyDistribution(BaxyDistribution.Development, Path.GetTempPath(), null), new Version(1, 5, 9)));
        temporary.Remember("comida favorita", "pizza");
        JsonObject recalled = await temporary.RecallOpenedAsync(new JsonObject { ["version"] = 1, ["scope"] = "all" });
        JsonObject baxy = recalled["baxy"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(baxy.ContainsKey("repository"), Is.False);
            Assert.That((string?)baxy["website"], Is.EqualTo("https://baxy.app"));
        });
    }

    // The manual is in the language the model reads (ING6); a list is the person's records alone.
    [Test]
    public async Task TheManualIsInTheModelsLanguageAndAListCarriesNone()
    {
        using var temporary = new Temporary();
        temporary.Remember("comida favorita", "pizza");
        try
        {
            ModelLanguage.Use(ProtocolLanguages.English);
            JsonObject english = await temporary.RecallOpenedAsync(new JsonObject { ["version"] = 1, ["scope"] = "all" });
            ModelLanguage.Use(null);
            JsonObject spanish = await temporary.RecallOpenedAsync(new JsonObject { ["version"] = 1, ["scope"] = "all" });
            JsonObject listed = await temporary.RunOpenedAsync("memory.list", new JsonObject
            {
                ["version"] = 1, ["limit"] = 20, ["offset"] = 0,
            });
            Assert.Multiple(() =>
            {
                Assert.That((string?)english["baxy"]!["about"], Does.Contain("Settings → Voice"));
                Assert.That((string?)spanish["baxy"]!["about"], Does.Contain("Ajustes → Voz"));
                Assert.That(listed.ContainsKey("baxy"), Is.False);
            });
        }
        finally
        {
            ModelLanguage.Use(null);
        }
    }

    // Uso real 2026-10-21: «¿cuál es mi comida favorita?» makes the model send scope exact with no selector, every time
    // (reproduced with the real catalog); a bare invalid_arguments made it say nothing was remembered. An exact recall
    // that names nothing reads what is remembered.
    [Test]
    public async Task ScopeExactWithoutASelectorReadsWhatIsRemembered()
    {
        using var temporary = new Temporary();
        OperationOutcome outcome = await temporary.RecallAsync(new JsonObject { ["version"] = 1, ["scope"] = "exact" });
        Assert.That(outcome.ErrorCode, Is.Not.EqualTo("invalid_arguments"));
    }

    // Revisión del núcleo (q-core): an empty selector (the catalog takes any string, a model fills optional strings with
    // «») is no selector: exact reads what is remembered and all is a recall, never a bare invalid_arguments.
    [TestCase("exact", "")]
    [TestCase("exact", "  ")]
    [TestCase("all", "")]
    public async Task ABlankSelectorIsNoSelector(string scope, string selector)
    {
        using var temporary = new Temporary();
        temporary.Remember("comida favorita", "pizza");
        JsonObject recalled = await temporary.RecallOpenedAsync(
            new JsonObject { ["version"] = 1, ["scope"] = scope, ["selector"] = selector });
        Assert.That(recalled["records"]!.AsArray(), Has.Count.EqualTo(1));
    }

    // Revisión del núcleo (q-core): a page the catalog takes (offset up to 512, limit up to 100) near the end of the store
    // is that page, short or empty; offset + limit over 512 was refused, so the memory panel (pages of 100) failed at
    // offset 500 with more than 500 records, and the last records could not be reached by pages of 20.
    [TestCase(500, 20)]
    [TestCase(500, 100)]
    [TestCase(450, 100)]
    public async Task APageNearTheEndOfTheStoreIsListed(int offset, int limit)
    {
        using var temporary = new Temporary();
        temporary.Remember("comida favorita", "pizza");
        JsonObject listed = await temporary.RunOpenedAsync("memory.list", new JsonObject
        {
            ["version"] = 1, ["limit"] = limit, ["offset"] = offset,
        });
        Assert.Multiple(() =>
        {
            Assert.That(listed["records"]!.AsArray(), Is.Empty);
            Assert.That((int?)listed["totalCount"], Is.EqualTo(1));
        });
    }

    // Al máximo 11.2: an exact recall that matched nothing showed what is remembered as if it were the match (the model
    // told the favorite food as the name asked for). The list comes back said as not the exact match.
    [Test]
    public async Task AnExactRecallThatMatchesNothingSaysSo()
    {
        using var temporary = new Temporary();
        temporary.Remember("comida favorita", "pizza");
        JsonObject missed = await temporary.RecallOpenedAsync(
            new JsonObject { ["version"] = 1, ["scope"] = "exact", ["selector"] = "nombre" });
        JsonObject matched = await temporary.RecallOpenedAsync(
            new JsonObject { ["version"] = 1, ["scope"] = "exact", ["selector"] = "comida favorita" });
        Assert.Multiple(() =>
        {
            Assert.That((bool?)missed["exactMatch"], Is.False);
            Assert.That(missed["records"]!.AsArray(), Has.Count.EqualTo(1));
            Assert.That((bool?)matched["exactMatch"], Is.True);
        });
    }

    // Renew al máximo (w8): a corrected record says whether it is sensitive (the App then never says its value back).
    [TestCase(MemorySensitivity.Sensitive, true)]
    [TestCase(MemorySensitivity.Normal, false)]
    public async Task ACorrectSaysWhetherTheRecordIsSensitive(MemorySensitivity sensitivity, bool flagged)
    {
        using var temporary = new Temporary();
        temporary.Remember("mi direccion", "Calle Uno 1", sensitivity);
        JsonObject corrected = await temporary.RunOpenedAsync("memory.correct", new JsonObject
        {
            ["version"] = 1, ["selector"] = "mi direccion", ["value"] = "Calle Dos 2", ["retention"] = "persistent",
        });
        Assert.Multiple(() =>
        {
            Assert.That(corrected.ContainsKey("sensitive"), Is.EqualTo(flagged));
            Assert.That(corrected.ToJsonString(), Does.Not.Contain("Calle"));
        });
    }

    // Renew al máximo (w8): the expectedValue of a sensitive record is compared with its real value (the store's), never
    // with the redacted one the handler reads: the right one corrects it, a wrong one still conflicts.
    [TestCase("Calle Uno 1", true)]
    [TestCase("Calle Tres 3", false)]
    public async Task ACorrectOfASensitiveRecordComparesItsRealValue(string expectedValue, bool corrects)
    {
        using var temporary = new Temporary();
        temporary.Remember("mi direccion", "Calle Uno 1", MemorySensitivity.Sensitive);
        OperationOutcome outcome = await temporary.RunAsync("memory.correct", new JsonObject
        {
            ["version"] = 1, ["selector"] = "mi direccion", ["value"] = "Calle Dos 2", ["retention"] = "persistent",
            ["expectedValue"] = expectedValue,
        });
        Assert.That(outcome.Succeeded ? null : outcome.ErrorCode,
            corrects ? Is.Null : Is.EqualTo("memory_conflict"));
    }

    // DIAX10B (H-062, vivo en la GTX 1650): «olvida el color de mi bicicleta» sent «color de mi bicicleta» with the memory
    // saved as «color de la bicicleta»; nothing matched and the result said only that, so BAXY told the person «no
    // había nada guardado» with the memory still there. A forget by name that matches nothing names what is saved.
    [TestCase("exact")]
    [TestCase("topic")]
    public async Task AForgetByANameThatMatchesNothingNamesWhatIsSaved(string scope)
    {
        using var temporary = new Temporary();
        temporary.Remember("color de la bicicleta", "verde");
        JsonObject forgotten = await temporary.RunOpenedAsync("memory.forget", new JsonObject
        {
            ["version"] = 1, ["scope"] = scope, ["selector"] = "color de mi bicicleta", ["confirmationRequired"] = true,
        });
        Assert.Multiple(() =>
        {
            Assert.That((int?)forgotten["deletedCount"], Is.EqualTo(0));
            Assert.That(forgotten["kept"]!.AsArray().Select(static name => (string?)name),
                Is.EqualTo(new[] { "color de la bicicleta" }));
            Assert.That((int?)forgotten["keptTotal"], Is.EqualTo(1));
            Assert.That(forgotten.ToJsonString(), Does.Not.Contain("verde"));
            Assert.That(temporary.Count(), Is.EqualTo(1));
        });
    }

    // A sensitive or secret memory is counted, never named, as a listing shows it.
    [Test]
    public async Task AForgetThatMatchesNothingCountsASensitiveMemoryWithoutNamingIt()
    {
        using var temporary = new Temporary();
        temporary.Remember("color de la bicicleta", "verde");
        temporary.Remember("clave del portal", "4321", MemorySensitivity.Sensitive, "save-2");
        JsonObject forgotten = await temporary.RunOpenedAsync("memory.forget", new JsonObject
        {
            ["version"] = 1, ["scope"] = "exact", ["selector"] = "mi bici", ["confirmationRequired"] = true,
        });
        Assert.Multiple(() =>
        {
            Assert.That(forgotten["kept"]!.AsArray().Select(static name => (string?)name),
                Is.EqualTo(new[] { "color de la bicicleta" }));
            Assert.That((int?)forgotten["keptTotal"], Is.EqualTo(2));
            Assert.That(forgotten.ToJsonString(), Does.Not.Contain("portal").And.Not.Contain("4321"));
        });
    }

    // A forget that deleted, and one with the memory off, read as before: no names.
    [Test]
    public async Task AForgetThatDeletesNamesNothing()
    {
        using var temporary = new Temporary();
        temporary.Remember("color de la bicicleta", "verde");
        JsonObject forgotten = await temporary.RunOpenedAsync("memory.forget", new JsonObject
        {
            ["version"] = 1, ["scope"] = "exact", ["selector"] = "Color de la bicicleta", ["confirmationRequired"] = true,
        });
        Assert.Multiple(() =>
        {
            Assert.That((int?)forgotten["deletedCount"], Is.EqualTo(1));
            Assert.That(forgotten.ContainsKey("kept"), Is.False);
            Assert.That(forgotten.ContainsKey("keptTotal"), Is.False);
            Assert.That(temporary.Count(), Is.EqualTo(0));
        });
    }

    [Test]
    public async Task AForgetWithTheMemoryOffNamesNothing()
    {
        using var temporary = new Temporary();
        JsonObject forgotten = await temporary.RunOpenedAsync("memory.forget", new JsonObject
        {
            ["version"] = 1, ["scope"] = "exact", ["selector"] = "mi bici", ["confirmationRequired"] = true,
        });
        Assert.Multiple(() =>
        {
            Assert.That((int?)forgotten["deletedCount"], Is.EqualTo(0));
            Assert.That(forgotten.ContainsKey("kept"), Is.False);
        });
    }

    private sealed class Temporary : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), "baxy-memory-recall-" + Guid.NewGuid().ToString("N"));
        private readonly WindowsProtectedPayload _protector;
        private readonly LocalMemoryStore _store;
        private readonly BoundProtectedJsonCodec _codec;
        private readonly BaxyOwnFacts? _baxy;

        internal Temporary(BaxyOwnFacts? baxy = null)
        {
            _baxy = baxy;
            Directory.CreateDirectory(_path);
            _protector = new WindowsProtectedPayload(Path.Combine(_path, "payload.key"));
            _store = new LocalMemoryStore(Path.Combine(_path, "memory-store"), _protector);
            _codec = new BoundProtectedJsonCodec(_protector);
        }

        internal void Remember(
            string selector,
            string value,
            MemorySensitivity sensitivity = MemorySensitivity.Normal,
            string invocation = "save-1")
        {
            _store.Configure(new MemoryConfigureRequest("enable-1", Enabled: true));
            _store.Save(new MemorySaveRequest(invocation, selector, selector, value, Sensitivity: sensitivity));
        }

        internal int Count() => _store.Status(new MemoryStatusRequest()).TotalRecords;

        internal async Task<OperationOutcome> RunAsync(string operation, JsonObject payload)
        {
            IOperationHandler handler = MemoryHandlers.Create(_store, _codec, baxy: _baxy)
                .Single(candidate => candidate.Definition.Name == operation);
            string mission = Guid.NewGuid().ToString("D");
            string invocation = Guid.NewGuid().ToString("D");
            JsonElement sealedArguments = _codec.SealArguments(operation, mission, invocation,
                Guid.NewGuid().ToString("D"), payload);
            return await handler.ExecuteAsync(
                new OperationInvocation("r1", mission, invocation, sealedArguments), CancellationToken.None);
        }

        internal async Task<JsonObject> RunOpenedAsync(string operation, JsonObject payload)
        {
            IOperationHandler handler = MemoryHandlers.Create(_store, _codec, baxy: _baxy)
                .Single(candidate => candidate.Definition.Name == operation);
            string mission = Guid.NewGuid().ToString("D");
            string invocation = Guid.NewGuid().ToString("D");
            JsonElement sealedArguments = _codec.SealArguments(operation, mission, invocation,
                Guid.NewGuid().ToString("D"), payload);
            OperationOutcome outcome = await handler.ExecuteAsync(
                new OperationInvocation("r1", mission, invocation, sealedArguments), CancellationToken.None);
            Assert.That(outcome.Succeeded, Is.True, outcome.ErrorCode);
            using OpenedBoundProtectedJson opened = _codec.OpenResult(outcome.Result!.Value, operation, mission, invocation);
            return JsonNode.Parse(opened.Payload.GetRawText())!.AsObject();
        }

        internal async Task<OperationOutcome> RecallAsync(JsonObject payload) =>
            (await RecallSealedAsync(payload)).Outcome;

        internal async Task<JsonObject> RecallOpenedAsync(JsonObject payload)
        {
            (OperationOutcome outcome, string mission, string invocation) = await RecallSealedAsync(payload);
            Assert.That(outcome.Succeeded, Is.True, outcome.ErrorCode);
            using OpenedBoundProtectedJson opened = _codec.OpenResult(outcome.Result!.Value, "memory.recall", mission,
                invocation);
            return JsonNode.Parse(opened.Payload.GetRawText())!.AsObject();
        }

        private async Task<(OperationOutcome Outcome, string Mission, string Invocation)> RecallSealedAsync(
            JsonObject payload)
        {
            IOperationHandler recall = MemoryHandlers.Create(_store, _codec, baxy: _baxy)
                .Single(static handler => handler.Definition.Name == "memory.recall");
            string mission = Guid.NewGuid().ToString("D");
            string invocation = Guid.NewGuid().ToString("D");
            JsonElement sealedArguments = _codec.SealArguments("memory.recall", mission, invocation,
                Guid.NewGuid().ToString("D"), payload);
            return (await recall.ExecuteAsync(new OperationInvocation("r1", mission, invocation, sealedArguments),
                CancellationToken.None), mission, invocation);
        }

        public void Dispose()
        {
            if (Directory.Exists(_path)) Directory.Delete(_path, recursive: true);
        }
    }
}
