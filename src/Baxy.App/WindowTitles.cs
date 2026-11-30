using System.Text.Json;
using System.Text.Json.Nodes;

namespace Baxy.App;

/// <summary>
/// CONS1 (VIVO33 caso 31): a window closed by its windowId showed its card as «Cerrar app» with no subject, and the one closed
/// by the application's name as «Cerrar app · powershell»: with a «sí» every console would have closed. The windows the
/// model resolved (window.resolve, window.active, the open windows a status of an application gives) say their title in a
/// field of their own, and this keeps the last ones by their windowId, so the card of a close by windowId says «Cerrar
/// ventana · title» and the person sees which window it is. Only the card and the chip read it, never the model.
/// </summary>
internal static class WindowTitles
{
    private const int Capacity = 64;

    private static readonly object Gate = new();
    private static readonly Dictionary<string, string> Titles = new(StringComparer.Ordinal);
    private static readonly Queue<string> Order = new();

    /// <summary>The windows a result lists, by their windowId.</summary>
    internal static void Learn(string observation)
    {
        try
        {
            if (JsonNode.Parse(observation) is not JsonObject root)
            {
                return;
            }

            foreach (JsonObject scope in new[] { root, root["observed"] as JsonObject }.OfType<JsonObject>())
            {
                foreach (string list in new[] { "windows", "openWindows" })
                {
                    if (scope[list] is JsonArray windows)
                    {
                        foreach (JsonNode? window in windows)
                        {
                            Remember(window as JsonObject);
                        }
                    }
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    private static void Remember(JsonObject? window)
    {
        if (window?["windowId"] is not JsonValue id || !id.TryGetValue(out string? windowId) || string.IsNullOrEmpty(windowId)
            || window["title"] is not JsonValue title || !title.TryGetValue(out string? text) || string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        lock (Gate)
        {
            if (Titles.TryAdd(windowId, text.Trim()))
            {
                Order.Enqueue(windowId);
                while (Order.Count > Capacity)
                {
                    Titles.Remove(Order.Dequeue());
                }
            }
            else
            {
                Titles[windowId] = text.Trim();
            }
        }
    }

    /// <summary>The title a window listed by a result had, by its windowId, or null when none was listed.</summary>
    internal static string? Of(string windowId)
    {
        lock (Gate)
        {
            return Titles.GetValueOrDefault(windowId);
        }
    }
}
