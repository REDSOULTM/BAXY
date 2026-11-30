using System.Text.Json;
using System.Text.Json.Nodes;

namespace Baxy.App;

/// <summary>
/// GUA6/GUA7 (the «¿Guardar?» dialog across turns): a close an application answered with its own dialog leaves the
/// window open and the dialog waiting; the receipt says which (closePrompted, stillOpen and «dialog»: the process and the
/// window that asked, the dialog's own window, title and buttons, as AppCloseHandler writes them). The App keeps it and,
/// at the start of each turn, checks that very dialog still shows as that process's window, reading its buttons again;
/// only then does it tell the mind (turn.decide «dialog»: window, appId, title, buttons), which does not send the same
/// close again while it waits. One gone is forgotten: checked, never supposed. GUA9 (RVT5 B1/B2): it reads the engine's
/// receipt (NativeTurnLoop.SendAsync, also after the person's «sí»), not the facts the model reads, which lose the process
/// and the window.
/// </summary>
/// <param name="read">What dialog <c>handle</c> of process <c>processId</c> shows now (its title when read, and its buttons;
/// no buttons: not read, kept as it was), or null when it is gone.</param>
internal sealed class WaitingDialog(Func<int, long, DialogRead?> read)
{
    /// <summary>A probe that reads only the buttons (a dialog that is a window: its title is the receipt's).</summary>
    internal WaitingDialog(Func<int, long, IReadOnlyList<string>?> probe)
        : this((processId, handle) => probe(processId, handle) is { } buttons ? new DialogRead(null, buttons) : null)
    {
    }

    // GUA9 (RVT5 nota): app.restart writes no dialog (AppRestartHandler); only the close's receipt brings one.
    private const string Close = "app.close";
    private const string Click = "input.visible.click";
    private const string Key = "input.key.press";

    private sealed record Kept(int ProcessId, long Handle, string Window, string? AppId, string? Title,
        IReadOnlyList<string> Buttons);

    private Kept? _kept;

    /// <summary>What a close's receipt (the engine's OperationResponse.Result, as AppCloseHandler wrote it) says of a
    /// dialog it stopped at. Whether one kept is still there is only what the next turn's read says (RVT5 A6: another
    /// close of that application that failed against it forgot one still waiting).</summary>
    internal void Observed(string operation, string? receipt)
    {
        if (operation is not (Close or Click or Key) || string.IsNullOrWhiteSpace(receipt))
            return;
        JsonObject? observed;
        try
        {
            observed = JsonNode.Parse(receipt) as JsonObject;
        }
        catch (JsonException)
        {
            return;
        }

        if (observed is null)
            return;
        // SEG3 2.ª parte: a click its window answered with a dialog that waits (dialogWaiting, with its process and
        // window: WindowsVisibleControlAdapter.WithProvokedDialogAsync), kept as a close's, with no application named.
        // TECLA1: or a key its window answered so (Ctrl+W, Enter on its «Cerrar»), whose receipt the same method writes.
        if (operation is Click or Key && observed["dialogWaiting"] is JsonObject waiting && Flag(waiting, "windowOpen")
            && Number(waiting["processId"]) is { } clicked && Number(waiting["handle"]) is { } shown)
        {
            string[] shownButtons = (waiting["buttons"] as JsonArray)?.Select(Text).OfType<string>().ToArray() ?? [];
            _kept = new Kept((int)clicked, shown, Text(waiting["window"]) ?? string.Empty, null, Text(waiting["title"]),
                shownButtons);
            return;
        }

        string? appId = Text(observed["appId"]);
        if (Flag(observed, "closePrompted") && Flag(observed, "stillOpen") && observed["dialog"] is JsonObject dialog
            && Number(dialog["processId"]) is { } asking && Number(dialog["handle"]) is { } handle)
        {
            string[] buttons = (dialog["buttons"] as JsonArray)?.Select(Text).OfType<string>().ToArray() ?? [];
            _kept = new Kept((int)asking, handle, Text(dialog["window"]) ?? appId ?? string.Empty, appId,
                Text(dialog["title"]), buttons);
        }
    }

    /// <summary>GUA10C: whether <paramref name="label"/> is a button of the dialog kept as waiting (as its close's receipt or
    /// the last check read them), the press whose yes the mind ties to a question that names it (Mind._held_press).</summary>
    internal bool HasButton(string label) =>
        _kept is { } kept && kept.Buttons.Any(button => string.Equals(button.Trim(), label, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Extra 1 of VIVS1 («No se pulsó el botón No, así que los cambios se guardaron»): for the person's «no» to a press of
    /// the dialog kept as waiting, that dialog as it is now (the window, its title and buttons, windowOpen, and the
    /// button not pressed), read again (Now); null for any other label, or once it is gone.
    /// </summary>
    internal JsonObject? StillWaiting(string label)
    {
        if (!HasButton(label) || Now() is not { } now)
            return null;
        now.Remove("appId");
        now["windowOpen"] = true;
        now["notPressed"] = label;
        return now;
    }

    /// <summary>The dialog still waiting, checked now, for turn.decide; null when none is (and then none is kept).</summary>
    internal JsonObject? Now()
    {
        if (_kept is not { } kept)
            return null;
        DialogRead? now;
        try
        {
            now = read(kept.ProcessId, kept.Handle);
        }
        // APPC3 (RVA1 A2-3, C2): a read that failed (or timed out) is not a dialog gone: it is kept as it was, with the
        // buttons last read, and checked again next turn; only a read that finds it gone forgets it.
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception
                                              or TimeoutException or System.Runtime.InteropServices.COMException)
        {
            now = new DialogRead(null, []);
        }

        if (now is null)
        {
            _kept = null;
            return null;
        }

        var told = new JsonObject { ["window"] = kept.Window };
        if (kept.AppId is not null)
            told["appId"] = kept.AppId;
        // APPC4 (RVA1 N3): the title read now when it was read with its buttons (a dialog drawn inside the window), else
        // the one its close's receipt read.
        string? title = now.Buttons.Count > 0 && !string.IsNullOrWhiteSpace(now.Title) ? now.Title : kept.Title;
        if (title is not null)
            told["title"] = title;
        // Buttons read again when the dialog's own windows say them; otherwise the ones its close's receipt read (UI
        // Automation, in the Core): the same window of the same process, checked just now.
        IReadOnlyList<string> buttons = now.Buttons.Count > 0 ? now.Buttons : kept.Buttons;
        told["buttons"] = new JsonArray([.. buttons.Select(button => (JsonNode?)JsonValue.Create(button))]);
        return told;
    }

    private static bool Flag(JsonObject observed, string name) =>
        observed[name] is JsonValue value && value.TryGetValue(out bool flag) && flag;

    private static long? Number(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out long number) ? number : null;

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out string? text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}

/// <summary>APPC4: what a kept dialog shows now: its title when it was read (null: not read) and its buttons (none: not
/// read).</summary>
internal sealed record DialogRead(string? Title, IReadOnlyList<string> Buttons);
