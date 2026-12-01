using System.Globalization;
using System.Text.Json.Nodes;

namespace Baxy.App;

/// <summary>
/// The conversation as the view shows it (design v4): the person's words, BAXY's replies with a step per call under
/// them, the Sí/No cards and the shell's own lines. The host keeps it, so a view that reconnects or a session that is
/// opened again shows exactly what happened; every change returns the item the view must add or replace.
/// The calls of a turn gather under the reply that follows them (a turn's steps arrive before its words).
/// </summary>
internal sealed class FieldTranscript
{
    internal const int MaximumItems = 400;

    private readonly List<JsonObject> _items = [];
    private JsonObject? _open;
    private long _sequence;

    internal IReadOnlyList<JsonObject> Items => _items;

    /// <summary>The turn the open reply belongs to (the face's walk), or null between turns.</summary>
    internal string? Turn { get; private set; }

    internal int Requests => _items.Count(static i => (string?)i["who"] == "you");

    internal JsonArray Snapshot() => new([.. _items.Select(static i => (JsonNode)i.DeepClone())]);

    /// <summary>FIXW13 (RVW13 1.1, blind review B1): the conversation as it is written to disk. A card that still waits
    /// is dropped when its conversation is opened again (<see cref="Replace"/>), so what it carries of a message that
    /// has not gone (its whole text and subject) is of no use there: it is left out of what is kept. A conversation
    /// saved before the answer (a new one, another opened, BAXY closed) or with a card that expired and nobody noticed
    /// keeps none of it.</summary>
    internal JsonArray KeptSnapshot() => new([.. _items.Select(static i =>
    {
        var copy = (JsonObject)i.DeepClone();
        if ((string?)copy["who"] == "card" && (string?)copy["status"] == "pending")
        {
            NeverWent(copy);
        }

        return (JsonNode)copy;
    })]);

    internal void Replace(JsonArray? items)
    {
        _items.Clear();
        _open = null;
        Turn = null;
        foreach (JsonNode? item in items ?? [])
        {
            if (item is JsonObject value)
            {
                var kept = (JsonObject)value.DeepClone();
                // A card kept pending (the session was saved while it waited) waits for nobody now: a new or opened
                // session drops what was pending (NativeTurnLoop.Reset), so it is never shown with a live Sí / No.
                if ((string?)kept["who"] == "card" && (string?)kept["status"] == "pending")
                {
                    kept["status"] = "dropped";
                    NeverWent(kept);
                }

                // INT16 (second blind review): a ring kept ringing (saved while it rang) rings here no more; the App gives
                // back the ones that still ring (FieldProductChannel.StartSession). Left «ringing», its Parar stayed live
                // and the view held Enter and Esc for every card after it.
                if ((string?)kept["who"] == "ring" && kept["ring"] is JsonObject rung && (string?)rung["status"] == "ringing")
                {
                    rung["status"] = "ended";
                }

                _items.Add(kept);
            }
        }

        _sequence = _items.Count;
    }

    /// <param name="byApi">The mind thinks with a company's API now: these words leave this PC (REV_VISTA V-03). The mark stays
    /// with the conversation, also when it is kept and opened again.</param>
    internal JsonObject You(string text, bool byApi = false)
    {
        _open = null;
        Turn = NextId("t");
        return Clone(Store(ByApi(new JsonObject { ["who"] = "you", ["id"] = NextId("y"), ["text"] = text, ["ts"] = Now() }, byApi)));
    }

    private static JsonObject ByApi(JsonObject item, bool byApi)
    {
        if (byApi)
        {
            item["api"] = true;
        }

        return item;
    }

    internal JsonObject System(string text) =>
        Clone(Store(new JsonObject { ["who"] = "sys", ["id"] = NextId("s"), ["text"] = text, ["ts"] = Now() }));

    /// <summary>A call started or finished: the open reply gets (or replaces) that step.</summary>
    internal JsonObject Step(JsonObject step)
    {
        if (_open is null)
        {
            Turn ??= NextId("t");
            _open = Store(Reply(string.Empty));
        }

        var steps = (JsonArray)_open["steps"]!;
        string id = (string)step["id"]!;
        int index = steps.ToList().FindIndex(s => (string?)s?["id"] == id);
        if (index >= 0)
        {
            steps[index] = step.DeepClone();
        }
        else
        {
            steps.Add(step.DeepClone());
        }

        string[] nets = [.. steps.Select(static s => (string?)s?["net"]).Where(static n => n is not null).Distinct()!];
        _open["net"] = nets.Length == 0 ? null : string.Join(" · ", nets);
        return Clone(_open);
    }

    /// <summary>A started call that is no step of its own (held for the person's «sí»: the card shows it) leaves the
    /// open reply: the reply without it, and the step as it was; null when there was nothing to remove.</summary>
    internal (JsonObject Reply, JsonObject Step)? Drop(string stepId)
    {
        if (_open?["steps"] is not JsonArray steps
            || steps.FirstOrDefault(s => (string?)s?["id"] == stepId) is not JsonObject step)
        {
            return null;
        }

        steps.Remove(step);
        return (Clone(_open), step);
    }

    /// <summary>BAXY's words: they complete the open reply (its steps came first) and close the turn's reply.</summary>
    internal JsonObject Words(string text, string? silent, bool byApi = false)
    {
        JsonObject item = _open is { } open && string.IsNullOrEmpty((string?)open["text"]) ? open : Store(Reply(string.Empty));
        item["text"] = text;
        item["ts"] = Now();
        if (silent is not null)
        {
            item["silent"] = silent;
        }

        _open = null;
        return Clone(ByApi(item, byApi));
    }

    internal JsonObject Card(JsonObject card)
    {
        _open = null;
        return Clone(Store(Clone(card)));
    }

    /// <summary>ALR1: an alarm's or a reminder's card, new or changed (the same id): it leaves the reply being written
    /// open, since a ring comes when it comes.</summary>
    internal JsonObject Ring(JsonObject ring)
    {
        int at = _items.FindIndex(item => (string?)item["id"] == (string?)ring["id"]);
        if (at < 0)
        {
            return Clone(Store(Clone(ring)));
        }

        _items[at] = Clone(ring);
        return Clone(ring);
    }

    /// <summary>A card's end: answered (yes or no), expired, or dropped because the person asked something else.</summary>
    internal JsonObject? Resolve(string status, string? via)
    {
        JsonObject? card = _items.LastOrDefault(static i => (string?)i["who"] == "card" && (string?)i["status"] == "pending");
        if (card is null)
        {
            return null;
        }

        card["status"] = status;
        card["via"] = via;
        if (status != "yes")
        {
            NeverWent(card);
        }

        return Clone(card);
    }

    /// <summary>FIXW13 (RVW13 1.1): the card of a message carries its whole text and subject (MSGV2) for the person's Sí.
    /// A message that never went (no, expired, dropped) does not keep them in the conversation, which is saved to disk;
    /// who it was for and by which app stay, as the card's target.</summary>
    private static void NeverWent(JsonObject card)
    {
        card.Remove("text");
        card.Remove("subject");
    }

    /// <summary>The card <paramref name="id"/>, still pending, was also sent as a Windows notification.</summary>
    internal JsonObject? Notified(string id)
    {
        JsonObject? card = _items.LastOrDefault(i => (string?)i["who"] == "card" && (string?)i["id"] == id
            && (string?)i["status"] == "pending");
        if (card is null)
        {
            return null;
        }

        card["notified"] = true;
        return Clone(card);
    }

    internal string NextId(string prefix) =>
        prefix + Interlocked.Increment(ref _sequence).ToString(CultureInfo.InvariantCulture) + "-"
        + Guid.NewGuid().ToString("N")[..6];

    private JsonObject Reply(string text) => new()
    {
        ["who"] = "baxy",
        ["id"] = NextId("b"),
        ["text"] = text,
        ["ts"] = Now(),
        ["steps"] = new JsonArray(),
        ["net"] = null,
        ["silent"] = null,
    };

    private JsonObject Store(JsonObject item)
    {
        _items.Add(item);
        if (_items.Count > MaximumItems)
        {
            // V-03: a turn by API that falls off leaves its mark on the first item kept, so the conversation is still said to
            // have gone out in part (the view does the same with its own shorter list).
            int dropped = _items.Count - MaximumItems;
            bool wentOut = _items.Take(dropped).Any(static i => (bool?)i["api"] == true || (bool?)i["apiBefore"] == true);
            _items.RemoveRange(0, dropped);
            if (wentOut)
            {
                _items[0]["apiBefore"] = true;
            }
        }

        return item;
    }

    private static JsonObject Clone(JsonObject item) => (JsonObject)item.DeepClone();

    private static string Now() => DateTimeOffset.Now.ToString("HH:mm", CultureInfo.InvariantCulture);
}
