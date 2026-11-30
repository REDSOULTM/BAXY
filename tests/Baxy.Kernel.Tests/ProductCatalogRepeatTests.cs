using System.Text.Json;
using Baxy.Contracts;
using Baxy.Kernel.Operations;
using NUnit.Framework;

namespace Baxy.Kernel.Tests;

/// <summary>
/// REPE1 (VIVO9 R6: the same «create a reminder» fifteen times in one turn, fifteen reminders): which operations say
/// that the same call made again adds another effect like the first (ProductOperationDescriptor.AddsOnRepeat), and with
/// which arguments. An operation with an effect that does not say it does the same thing once more when made again.
/// </summary>
[TestFixture]
public sealed class ProductCatalogRepeatTests
{
    // Each operation with an effect to observe whose repeat adds one, with the actions it adds with (none listed: every
    // call adds). REPE0's study of the 125 providers: ten steps by nature, three that step by an argument, and, by
    // prudence until they are measured, the doubtful ones that have an effect to observe (shell.command.run and
    // client.channel.locate have none: they say nothing and run as before).
    private static readonly Dictionary<string, string[]> Adding = new(StringComparer.Ordinal)
    {
        ["app.open"] = ["newDocument"],
        ["audio.app.volume.adjust"] = [],
        ["audio.volume.adjust"] = [],
        ["baxy.routines"] = ["action=run"],
        ["browser.control"] = ["action=back", "action=close", "action=new_tab", "action=reload", "action=scroll_down",
            "action=scroll_up", "action=switch_tab"],
        ["calculator.expression.evaluate"] = [],
        ["capture.active.window"] = [],
        ["capture.screenshot"] = [],
        ["clipboard.paste"] = [],
        ["clipboard.paste.into"] = [],
        ["file.write"] = ["append"],
        ["input.key.press"] = ["consequence"],
        ["input.pointer.control"] = ["action=click", "action=scroll_down"],
        ["input.scroll"] = [],
        ["input.text.type"] = [],
        ["input.visible.click"] = ["consequence"],
        ["media.control"] = ["action=next", "action=previous"],
        ["media.seek.relative"] = [],
        ["office.format.apply"] = [],
        ["peripheral.print"] = [],
        ["system.settings.adjust"] = [],
    };

    [Test]
    public void TheOperationsWhoseRepeatAddsAreExactlyTheStepsAndTheDoubtfulOnes()
    {
        string[] declared = [.. ProductCatalog.ToolDescriptors
            .Where(static descriptor => descriptor.AddsOnRepeat is not null)
            .Select(static descriptor => descriptor.Name + " " + string.Join(',', descriptor.AddsOnRepeat!.When
                .Select(static condition => condition.Expected is null
                    ? condition.Argument
                    : $"{condition.Argument}={condition.Expected}")))];

        Assert.That(declared, Is.EquivalentTo(Adding.Select(static pair => pair.Key + " " + string.Join(',', pair.Value))));
    }

    // Every operation with an effect to observe gets an answer: true, false or by its arguments; a new one with an effect
    // is one that does the same thing again unless it says otherwise.
    [Test]
    public void EveryOperationWithAnEffectSaysWhetherARepeatAddsAndNoOtherDoes()
    {
        ProductOperationDescriptor[] effectful = ProductCatalog.ToolDescriptors
            .Where(static descriptor => descriptor.RequiresObservedEffect && descriptor.Risk != OperationRisks.ReadOnly)
            .ToArray();
        using JsonDocument none = JsonDocument.Parse("{}");

        Assert.Multiple(() =>
        {
            Assert.That(effectful, Has.Length.EqualTo(123));
            Assert.That(effectful.Select(descriptor => descriptor.RepeatAdds(none.RootElement)), Has.None.Null);
            Assert.That(ProductCatalog.ToolDescriptors.Except(effectful)
                .Select(descriptor => descriptor.RepeatAdds(none.RootElement)), Has.All.Null);
            Assert.That(ProductCatalog.GetRequired("schedule.alarms").RepeatAdds(none.RootElement), Is.False);
            Assert.That(ProductCatalog.GetRequired("input.scroll").RepeatAdds(none.RootElement), Is.True);
        });
    }

    [Test]
    public void AConditionDecidesByTheArgumentsOfTheCall()
    {
        ProductOperationDescriptor media = ProductCatalog.GetRequired("media.control");
        ProductOperationDescriptor open = ProductCatalog.GetRequired("app.open");
        Assert.Multiple(() =>
        {
            Assert.That(media.RepeatAdds(Json("{\"action\":\"next\"}")), Is.True);
            Assert.That(media.RepeatAdds(Json("{\"action\":\"PREVIOUS\"}")), Is.True);
            Assert.That(media.RepeatAdds(Json("{\"action\":\"pause\"}")), Is.False);
            Assert.That(open.RepeatAdds(Json("{\"appId\":\"Bloc de notas\",\"newDocument\":true}")), Is.True);
            Assert.That(open.RepeatAdds(Json("{\"appId\":\"Bloc de notas\"}")), Is.False);
            // RVR1 A3: a toggle made again turns back the first one; A2: append writes the text once more; A10: a click or
            // a key the model marked as one that cannot be undone or overwrites is no step.
            Assert.That(media.RepeatAdds(Json("{\"action\":\"toggle\"}")), Is.False);
            ProductOperationDescriptor write = ProductCatalog.GetRequired("file.write");
            Assert.That(write.RepeatAdds(Json("{\"path\":\"a.txt\",\"text\":\"x\",\"append\":true}")), Is.True);
            Assert.That(write.RepeatAdds(Json("{\"path\":\"a.txt\",\"text\":\"x\"}")), Is.False);
            ProductOperationDescriptor click = ProductCatalog.GetRequired("input.visible.click");
            Assert.That(click.RepeatAdds(Json("{\"label\":\"+\"}")), Is.True);
            Assert.That(click.RepeatAdds(Json("{\"label\":\"Enviar\",\"consequence\":\"irreversible\"}")), Is.False);
            Assert.That(ProductCatalog.GetRequired("input.key.press")
                .RepeatAdds(Json("{\"key\":\"enter\",\"consequence\":\"overwrite\"}")), Is.False);
        });
    }

    [Test]
    public void ARepeatIsDeclaredOnlyWithAnEffectAndOnlyOnArgumentsOfTheSchema()
    {
        var action = new OperationArgumentsSchema([new OperationArgumentProperty("action", OperationJsonType.String)],
            ["action"]);
        Assert.Multiple(() =>
        {
            Assert.That(() => new ProductOperationDescriptor("example.read", action, OperationRisks.ReadOnly,
                    "example.read.v1", "Lee.", addsOnRepeat: OperationRepeat.Always()),
                Throws.ArgumentException);
            Assert.That(() => new ProductOperationDescriptor("example.step", action, OperationRisks.LowReversible,
                    "example.step.v1", "Avanza.", addsOnRepeat: OperationRepeat.With(EffectCondition.Is("other", "x"))),
                Throws.ArgumentException);
            Assert.That(new ProductOperationDescriptor("example.step", action, OperationRisks.LowReversible,
                    "example.step.v1", "Avanza.", addsOnRepeat: OperationRepeat.With(EffectCondition.Is("action", "next")))
                .RepeatAdds(Json("{\"action\":\"next\"}")), Is.True);
        });
    }

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }
}
