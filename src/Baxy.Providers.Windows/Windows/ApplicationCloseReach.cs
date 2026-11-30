using Baxy.Providers.Windows.Applications;

namespace Baxy.Providers.Windows.Windows;

/// <summary>
/// CONS6 (VIVO35 31·A3: app.close of «Símbolo del sistema», which nobody named, had no window and closed a cmd.exe of
/// another session): read only, how many windows and processes app.close by that application name reaches now, for the
/// card of a close the App holds for the person's «sí» (NativeTurnLoop.HeldForTheYes). Its windows are the frames the
/// close would close (ApplicationWindowCloser: not the dialogs they own), its processes those of the frames and those with
/// no window it would ask to quit. Nothing is closed nor asked.
/// </summary>
public static class ApplicationCloseReach
{
    private const int MaximumWindows = 20;

    private static readonly Lazy<WindowsWindowControlProvider> Desktop = new(static () => new WindowsWindowControlProvider());

    /// <summary>The application's windows and processes on this desktop; null when they cannot be read.</summary>
    public static ValueTask<(int Windows, int Processes)?> ReadAsync(string appId, CancellationToken cancellationToken) =>
        ReadAsync(Desktop.Value, appId, cancellationToken);

    internal static async ValueTask<(int Windows, int Processes)?> ReadAsync(
        IWindowControlProvider windows,
        string appId,
        CancellationToken cancellationToken)
    {
        if (!ApplicationIds.IsValidRequest(appId))
            return null;
        try
        {
            WindowResolveResult resolved = await windows.ResolveApplicationAsync(appId, MaximumWindows, cancellationToken)
                .ConfigureAwait(false);
            WindowCandidate[] frames = resolved.Succeeded && resolved.Verified
                ? [.. resolved.Windows.Where(static window => !window.Owned)]
                : [];
            IReadOnlyList<int> background = await windows.BackgroundProcessesAsync(appId, cancellationToken)
                .ConfigureAwait(false);
            return (frames.Length, frames.Select(static frame => frame.ProcessId).Concat(background).Distinct().Count());
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }
}
