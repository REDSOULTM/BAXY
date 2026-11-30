using System.Text.Json;
using System.Text.Json.Nodes;
using Baxy.Kernel.Operations;

namespace Baxy.Providers.Windows.External;

internal static partial class VisibleControlSurface
{
    // GUA6 (the «¿Guardar?» dialog across turns, measured on the bench): after a click on «Cancelar» of an application's
    // own dialog, a receipt that only said «surfaceChanged» left the 4B closing the application again (the dialog came
    // back) or saying it had closed; what became of the dialog and of the window it belonged to is read after the
    // click, as the close reads whether its window went (WaitForClosedAsync), and said. Read, never supposed.

    /// <summary>A dialog a click may answer: the window, the window that owns it and that window's title.</summary>
    internal sealed record OwnedDialog(nint Dialog, nint Owner, string OwnerTitle);

    /// <summary>The dialog the click goes to, when it is one another window owns; null otherwise.</summary>
    internal static OwnedDialog? DialogOf(nint window)
    {
        if (window == 0 || !IsDialogWindow(window))
            return null;
        nint owner = GetWindow(window, 4);
        return owner == 0 ? null : new OwnedDialog(window, owner, WindowTitle(owner));
    }

    /// <summary>Whether a window still exists and shows.</summary>
    internal static bool Shows(nint window) => IsWindow(window) && IsWindowVisible(window);

    /// <summary>SEG6: whether a window still exists, shown or hidden.</summary>
    internal static bool Exists(nint window) => IsWindow(window);

    /// <summary>
    /// What became of a dialog and its owner after a click: whether the dialog went (within <paramref name="reads"/>
    /// reads, <paramref name="pause"/> apart) and, once it went, whether its owner window is still there after up to
    /// <paramref name="ownerReads"/> more (GUA7, RVT1 G6: an application that exits after «No guardar» or «Guardar» may
    /// take seconds; one still there after them is open). Null when the dialog is still there.
    /// </summary>
    internal static async ValueTask<(bool Closed, bool OwnerOpen)?> DialogFateAsync(
        OwnedDialog dialog, Func<nint, bool> shows, TimeSpan pause, int reads, int ownerReads,
        CancellationToken cancellationToken)
    {
        bool closed = false;
        for (int read = 0; read < reads && !(closed = !shows(dialog.Dialog)); read++)
            await Task.Delay(pause, cancellationToken).ConfigureAwait(false);
        if (!closed)
            return null;
        return (true, await OwnerOpenAsync(dialog.Owner, shows, pause, ownerReads, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>Whether the window a dialog belonged to is still there after up to <paramref name="ownerReads"/> reads,
    /// <paramref name="pause"/> apart, while it shows (GUA7); SEG12 (RVS6 A-9): the one read of a drawn dialog's window
    /// too.</summary>
    internal static async ValueTask<bool> OwnerOpenAsync(
        nint owner, Func<nint, bool> shows, TimeSpan pause, int ownerReads, CancellationToken cancellationToken)
    {
        bool ownerOpen = shows(owner);
        for (int read = 0; read < ownerReads && ownerOpen; read++)
        {
            await Task.Delay(pause, cancellationToken).ConfigureAwait(false);
            ownerOpen = shows(owner);
        }

        return ownerOpen;
    }

    /// <summary>The click's receipt with what became of the dialog: dialogClosed, owner (its window's title), ownerOpen.</summary>
    internal static ExternalCapabilityReceipt WithDialogFate(
        ExternalCapabilityReceipt receipt, OwnedDialog dialog, bool ownerOpen)
    {
        if (receipt.Result is not { ValueKind: JsonValueKind.Object } result)
            return receipt;
        JsonObject node = JsonNode.Parse(result.GetRawText())!.AsObject();
        node["dialogClosed"] = true;
        if (!string.IsNullOrWhiteSpace(dialog.OwnerTitle))
            node["owner"] = dialog.OwnerTitle;
        node["ownerOpen"] = ownerOpen;
        using JsonDocument told = JsonDocument.Parse(node.ToJsonString());
        return receipt with { Result = told.RootElement.Clone() };
    }
}
