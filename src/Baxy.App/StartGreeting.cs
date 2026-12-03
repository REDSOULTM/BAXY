using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Baxy.App;

/// <summary>
/// SAL1 (orden del dueño, 01-12-2026: «que al iniciar BAXY salude… que el modelo tenga libertad de hacer el primer
/// saludo»; «tiene que tomar en cuenta la memoria, las alarmas»): with the engine ready, BAXY greets once per start with
/// its model. The App gathers the data without the model (what the memory keeps, the date and hour, the alarms and
/// reminders still to ring, the open tasks and today's calendar events) and gives it to the model in a short ask in the
/// interface's language. What is missing is not given (the model is not to say what it does not know); what the model
/// writes is not checked (the owner's order), it is shown and said as the update's line is (LastUpdate). Settings →
/// General «Saludar al arrancar» switches it off.
/// </summary>
internal sealed class StartGreeting
{
    /// <summary>How long the model has to write it: past this BAXY does not greet (the start never waits for it).</summary>
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(20);

    /// <summary>At most this many of each list go in the ask: it stays short.</summary>
    internal const int PerList = 10;

    private static readonly string[] Titles = ["title", "subject", "text"];
    private static readonly string[] Whens = ["dueUtc", "startUtc", "nextRunLocal", "due", "start"];

    private int _taken;

    /// <summary>True the first time only: one greeting per start.</summary>
    internal bool Take() => Interlocked.Exchange(ref _taken, 1) == 0;

    /// <summary>The ask for the model: the date and hour, and each list that has something (one that is empty is left
    /// out, so the greeting does not speak of what is missing).</summary>
    internal static string Prompt(DateTime now, IReadOnlyList<string> remembered, IReadOnlyList<string> reminders,
        IReadOnlyList<string> tasks, IReadOnlyList<string> events, bool english)
    {
        CultureInfo culture = Culture(english);
        string date = now.ToString(english ? "dddd, MMMM d, yyyy" : "dddd d 'de' MMMM 'de' yyyy", culture);
        string hour = now.ToString("H:mm", CultureInfo.InvariantCulture);
        var ask = new StringBuilder();
        ask.Append(english
            ? "You have just started. Greet the person in two or three sentences, with the greeting that fits the hour, using this information, and tell them you are available. If you know their name, call them by it. Do not mention what you do not know or what is missing. Write only the greeting, without calling tools.\n"
            : "Acabas de arrancar. Saluda a la persona en dos o tres frases, con el saludo que corresponde a la hora, usando estos datos, y dile que estás disponible. Si sabes su nombre, llámala por él. No menciones lo que no sabes ni lo que falta. Escribe sólo el saludo, sin llamar herramientas.\n");
        ask.Append(english ? "Now: " : "Ahora: ").Append(date).Append(", ").Append(hour).Append('.');
        Line(remembered, english ? "What you remember of the person" : "Lo que recuerdas de la persona");
        Line(reminders, english ? "Their alarms and reminders" : "Sus alarmas y recordatorios");
        Line(tasks, english ? "Their open tasks" : "Sus tareas pendientes");
        Line(events, english ? "Their calendar today" : "Su calendario de hoy");
        return ask.ToString();

        void Line(IReadOnlyList<string> items, string label)
        {
            if (items.Count > 0)
            {
                ask.Append('\n').Append(label).Append(": ").Append(string.Join("; ", items.Take(PerList))).Append('.');
            }
        }
    }

    /// <summary>The items of a listing (tasks, alarms and reminders, calendar events), in its order, each as «day H:mm
    /// title» when it has a date that can be read (the day as «hoy», «mañana» or its name and date) and as its title
    /// when it has none. One without a title is left out.</summary>
    internal static IEnumerable<string> Items(JsonNode? listed, DateTime now, bool english)
    {
        switch (listed)
        {
            case JsonObject item when Text(item, Titles) is { } title:
                yield return When(item) is { } when ? $"{Day(when, now, english)} {when.ToString("H:mm", CultureInfo.InvariantCulture)} {title}" : title;
                break;
            case JsonObject other:
                foreach ((_, JsonNode? child) in other)
                {
                    foreach (string found in Items(child, now, english))
                    {
                        yield return found;
                    }
                }

                break;
            case JsonArray items:
                foreach (JsonNode? child in items)
                {
                    foreach (string found in Items(child, now, english))
                    {
                        yield return found;
                    }
                }

                break;
        }
    }

    private static CultureInfo Culture(bool english) => CultureInfo.GetCultureInfo(english ? "en-US" : "es-ES");

    private static string Day(DateTime when, DateTime now, bool english) => (when.Date - now.Date).Days switch
    {
        0 => english ? "today" : "hoy",
        1 => english ? "tomorrow" : "mañana",
        -1 => english ? "yesterday" : "ayer",
        _ => when.ToString(english ? "dddd, MMMM d" : "dddd d 'de' MMMM", Culture(english)),
    };

    private static string? Text(JsonObject item, string[] keys) =>
        keys.Select(key => item[key] is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text)
            ? text.Trim() : null).FirstOrDefault(static text => text is not null);

    private static DateTime? When(JsonObject item)
    {
        foreach (string key in Whens)
        {
            if (Text(item, [key]) is { } written && DateTimeOffset.TryParse(written, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeLocal, out DateTimeOffset at))
            {
                return at.ToLocalTime().DateTime;
            }
        }

        return null;
    }
}
