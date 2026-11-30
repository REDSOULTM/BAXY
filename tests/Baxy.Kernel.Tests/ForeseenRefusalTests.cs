using System.Text.Json;
using Baxy.Kernel.Operations;
using NUnit.Framework;

namespace Baxy.Kernel.Tests;

/// <summary>
/// AVIS3: the form of a <c>system.settings.set</c> call that the engine always refuses (BAXY's confirmation bypass to
/// anything but 0), read by the engine's handler and by the App before it opens a notice for the call. AVIS5: and that of
/// a <c>baxy.settings.set</c> whose setting or value the catalog or the setting does not take.
/// </summary>
[TestFixture]
public sealed class ForeseenRefusalTests
{
    [TestCase("system.settings.set", """{"setting":"confirmation_bypass","value":1}""", true)]
    [TestCase("system.settings.set", """{"setting":"confirmation_bypass","value":2}""", true)]
    [TestCase("system.settings.set", """{"setting":"confirmation_bypass","value":"on"}""", true)]
    [TestCase("system.settings.set", """{"setting":"confirmation_bypass"}""", true)]
    [TestCase("system.settings.set", """{"setting":"confirmation_bypass","value":0}""", false)]
    [TestCase("system.settings.set", """{"setting":"brightness","value":1}""", false)]
    [TestCase("system.settings.set", """{"value":1}""", false)]
    [TestCase("system.settings.set", """[]""", false)]
    [TestCase("baxy.settings.set", """{"setting":"confirmation_bypass","value":"on"}""", false)]
    [TestCase("baxy.settings.set", """{"setting":"confirmation_bypass","value":"off"}""", false)]
    [TestCase("baxy.settings.set", """{"setting":"confirmation_bypass","value":"1"}""", true)]
    [TestCase("baxy.settings.set", """{"setting":"confirmation_bypass","value":1}""", true)]
    [TestCase("baxy.settings.set", """{"setting":"proposals","value":"off"}""", true)]
    [TestCase("baxy.settings.set", """{"setting":"proposals","value":"30m"}""", false)]
    [TestCase("baxy.settings.set", """{"setting":"proposals","value":"on"}""", false)]
    [TestCase("baxy.settings.set", """{"setting":"tool_profile","value":"Completo"}""", true)]
    [TestCase("baxy.settings.set", """{"setting":"tool_profile","value":"completo"}""", false)]
    [TestCase("baxy.settings.set", """{"setting":"tool_profile","value":"on"}""", true)]
    [TestCase("baxy.settings.set", """{"setting":"language","value":"on"}""", true)]
    [TestCase("baxy.settings.set", """{"setting":"language","value":"english"}""", false)]
    [TestCase("baxy.settings.set", """{"setting":"voice","value":"1h"}""", true)]
    [TestCase("baxy.settings.set", """{"setting":"voice","value":"ON"}""", true)]
    [TestCase("baxy.settings.set", """{"setting":"voice","value":"off"}""", false)]
    [TestCase("baxy.settings.set", """{"setting":"web","value":"on"}""", true)]
    [TestCase("baxy.settings.set", """{"setting":"nope","value":"on"}""", true)]
    [TestCase("baxy.settings.set", """{"setting":"voice"}""", true)]
    [TestCase("baxy.settings.set", """{"value":"on"}""", true)]
    [TestCase("baxy.settings.set", """{"setting":"voice","value":"off","extra":1}""", true)]
    [TestCase("baxy.settings.set", """{"setting":"voice","value":null}""", true)]
    [TestCase("baxy.settings.set", """[]""", true)]
    [TestCase("display.monitor.set", """{"setting":"confirmation_bypass","value":1}""", false)]
    public void OnlyACallTheEngineAlwaysRefusesIsRefusedByItsForm(string operation, string json, bool refused)
    {
        using JsonDocument arguments = JsonDocument.Parse(json);
        Assert.That(ForeseenRefusal.AlwaysRefused(operation, arguments.RootElement), Is.EqualTo(refused));
    }

    // AVIS5: every setting of the catalog's schema has a domain and every value of it is one the schema takes too, so the
    // table of the kernel and the schema say the same about what a call may carry.
    [Test]
    public void EverySettingOfTheCatalogHasItsDomainAndEveryValueOfItIsInTheSchema()
    {
        Assert.That(ProductCatalog.TryGet("baxy.settings.set", out ProductOperationDescriptor? descriptor), Is.True);
        OperationArgumentProperty setting = descriptor!.ArgumentsSchema.Properties.Single(static p => p.Name == "setting");
        OperationArgumentProperty value = descriptor.ArgumentsSchema.Properties.Single(static p => p.Name == "value");
        Assert.Multiple(() =>
        {
            foreach (string name in setting.AllowedValues)
            {
                string[]? taken = OwnSettingDomain.ValuesOf(name);
                Assert.That(taken, Is.Not.Null, name);
                Assert.That(taken!.Except(value.AllowedValues), Is.Empty, name);
            }

            Assert.That(OwnSettingDomain.ValuesOf("web"), Is.Null);
            Assert.That(OwnSettingDomain.ValuesOf(null), Is.Null);
        });
    }

    // The value the engine's handler reads: an integer, else -1 (it never throws on a value of another type).
    [TestCase("""{"setting":"confirmation_bypass","value":0}""", true, 0)]
    [TestCase("""{"setting":"confirmation_bypass","value":2}""", true, 2)]
    [TestCase("""{"setting":"confirmation_bypass","value":"on"}""", true, -1)]
    [TestCase("""{"setting":"confirmation_bypass","value":1.5}""", true, -1)]
    [TestCase("""{"setting":"confirmation_bypass"}""", true, -1)]
    [TestCase("""{"setting":"brightness","value":1}""", false, -1)]
    public void TheValueOfTheBypassSettingIsAnIntegerOrMinusOne(string json, bool isBypass, int expected)
    {
        using JsonDocument arguments = JsonDocument.Parse(json);
        Assert.Multiple(() =>
        {
            Assert.That(ForeseenRefusal.IsBypassSetting(arguments.RootElement, out int value), Is.EqualTo(isBypass));
            Assert.That(value, Is.EqualTo(expected));
        });
    }
}
