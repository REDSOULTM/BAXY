using System.Text.Json.Nodes;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// VIS3 (real session, 17-11-2026, group 3 of FALLOS_SESIONES): BAXY told the person to press a button «abajo a la derecha»
/// itself, and its overlay was on top of that button, where it stays 20 s after a step that failed. The overlay is on top
/// of everything and never takes the keyboard: when the pointer comes onto it, it steps aside to the other corner of the
/// same side (top ↔ bottom), once, until the next request; there it can be clicked as before. A card that waits for the
/// person's «sí» never moves: its answers are what the pointer comes for.
/// </summary>
[TestFixture]
public sealed class OverlayStepsAsideTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 17, 23, 6, 0, TimeSpan.Zero);

    [TestCase("br", "tr")]
    [TestCase("bl", "tl")]
    [TestCase("tr", "br")]
    [TestCase("tl", "bl")]
    public void ThePointerOnTheOverlayMovesItToTheOtherCornerOfItsSideUntilTheNextRequest(string chosen, string aside)
    {
        var model = new OverlayModel();
        model.Apply(You("y1", "para la grabación"), T0);
        model.Apply(Step("start", "s1", "Pulsar en la ventana · Detener"), T0.AddSeconds(1));
        Assert.That(model.CornerFor(chosen), Is.EqualTo(chosen), "nothing moves it before the pointer comes");

        model.PointerOn(T0.AddSeconds(2), english: false);
        Assert.That(model.CornerFor(chosen), Is.EqualTo(aside));

        // Once: the pointer that follows it there can click it (it opens BAXY, as before).
        model.PointerOn(T0.AddSeconds(3), english: false);
        Assert.That(model.CornerFor(chosen), Is.EqualTo(aside));

        model.Apply(You("y2", "gracias"), T0.AddSeconds(30));
        Assert.That(model.CornerFor(chosen), Is.EqualTo(chosen), "the next request is shown where the person chose");
    }

    [Test]
    public void TheEndOfATurnWithAFailedStepStepsAsideToo()
    {
        var model = new OverlayModel();
        model.Apply(You("y1", "para la grabación"), T0);
        model.Apply(Step("start", "s1", "Pulsar en la ventana · Detener"), T0.AddSeconds(1));
        model.Apply(Step("end", "s1", "Pulsar en la ventana · Detener", "fail"), T0.AddSeconds(2));
        model.Apply(State(busy: true), T0.AddSeconds(2));
        model.Apply(State(busy: false), T0.AddSeconds(3));
        Assert.That(model.Snapshot(T0.AddSeconds(10), 8, false)?.Kind, Is.EqualTo("fail"), "still shown, as a failure stays");

        model.PointerOn(T0.AddSeconds(10), english: false);
        Assert.That(model.CornerFor("br"), Is.EqualTo("tr"));
    }

    [Test]
    public void ACardWaitingForTheSiNeverMoves()
    {
        var model = new OverlayModel();
        model.Apply(You("y1", "borra notas.txt"), T0);
        model.Apply(new JsonObject
        {
            ["type"] = "item",
            ["item"] = new JsonObject
            {
                ["who"] = "card", ["id"] = "c1", ["status"] = "pending", ["title"] = "Borrar notas.txt",
                ["expires"] = T0.AddMinutes(2).ToUnixTimeMilliseconds(),
            },
        }, T0.AddSeconds(1));
        Assert.That(model.Snapshot(T0.AddSeconds(2), 8, false)?.Kind, Is.EqualTo("ask"));

        model.PointerOn(T0.AddSeconds(2), english: false);
        Assert.That(model.CornerFor("br"), Is.EqualTo("br"));
    }

    private static JsonObject You(string id, string text) =>
        new() { ["type"] = "item", ["item"] = new JsonObject { ["who"] = "you", ["id"] = id, ["text"] = text } };

    private static JsonObject Step(string phase, string id, string label, string? status = null) =>
        new() { ["type"] = "step", ["phase"] = phase, ["id"] = id, ["label"] = label, ["status"] = status };

    private static JsonObject State(bool busy) => new()
    {
        ["type"] = "state", ["value"] = busy ? "thinking" : "idle", ["quiet"] = busy ? "thinking" : "idle", ["busy"] = busy,
    };
}
