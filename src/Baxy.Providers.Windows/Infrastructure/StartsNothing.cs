using Baxy.Contracts;

namespace Baxy.Providers.Windows.Infrastructure;

/// <summary>
/// Feria 02-12 (causa 5): a request may ask to be served only from what is already open
/// (<see cref="OperationRequest.StartsNothing"/>). The App's start greeting reads the calendar that way: a read that
/// started Outlook took 16-25 s, sometimes failed, and the person's first request waited behind it in the core's
/// one-at-a-time line. A provider that would have to start an application answers at once that it is not open; a request
/// that does not ask (the person's, the model's) runs as always. The core takes it before it runs the request
/// (Baxy.Core.CoreRequest), for that request only: it flows with the request's own work and no further.
/// </summary>
public static class StartsNothing
{
    private static readonly AsyncLocal<bool> Asked = new();

    /// <summary>True when the request being run asked to start nothing.</summary>
    public static bool IsAsked => Asked.Value;

    /// <summary>The request being run asks to start nothing when <paramref name="asked"/> is true.</summary>
    public static void Use(bool? asked) => Asked.Value = asked == true;
}
