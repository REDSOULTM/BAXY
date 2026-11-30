using System.Text.Json.Nodes;
using Baxy.Kernel.Operations;
using NUnit.Framework;

namespace Baxy.Kernel.Tests;

/// <summary>
/// API1 (review RVAPI, H6): tests/test_external_model_nulos.py reads the catalog the App sends from
/// tests/fixtures/catalog_capabilities.v1.json (each capability's name and argumentsSchema, and those the App withheld),
/// since the mind alone cannot build it. Held here to ProductCatalog, so a change of the catalog fails until the fixture
/// is written again (scripts/catalogo_fixture.py) and the Python tests never pass on an old one.
/// </summary>
[TestFixture]
public sealed class CatalogCapabilitiesFixtureTests
{
    [Test]
    public void TheFixtureHoldsEveryOperationOfTheCatalogWithItsArgumentsSchema()
    {
        JsonNode fixture = JsonNode.Parse(File.ReadAllText(
            Path.Combine(RepositoryRoot(), "tests", "fixtures", "catalog_capabilities.v1.json")))!;
        JsonNode[] sent = [.. fixture["capabilities"]!.AsArray().Select(static node => node!)];
        JsonNode[] withheld = [.. fixture["withheld"]!.AsArray().Select(static node => node!)];
        string[] withheldNames = [.. withheld.Select(static node => (string)node["name"]!)];

        Assert.Multiple(() =>
        {
            // The App sends the catalog in this order, without what it withheld (MindSidecarClient.Configure).
            Assert.That(sent.Select(static node => (string)node["name"]!),
                Is.EqualTo(ProductCatalog.ToolDescriptors.Select(static d => d.Name)
                    .Where(name => !withheldNames.Contains(name))));
            foreach (JsonNode capability in sent.Concat(withheld))
            {
                string name = (string)capability["name"]!;
                JsonNode expected = JsonNode.Parse(ProductCatalog.GetRequired(name).ArgumentsSchema.CanonicalJson)!;
                Assert.That(JsonNode.DeepEquals(capability["argumentsSchema"], expected), Is.True, name);
            }
        });
    }

    private static string RepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "tests", "fixtures", "catalog_capabilities.v1.json")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException("The repository root was not found above the test's folder.");
    }
}
