using Baxy.Contracts;
using Baxy.Providers.Windows.Applications;

namespace Baxy.Core;

/// <summary>
/// What the App is sent of the installed applications once the hello has gone (ajuste c3, and CALC2). A read that ends
/// verified and says other names than the hello did is sent as it always was. CALC2: a read that ends <b>unverified</b>
/// (a cold PowerShell on a machine under load timing out, a first start with no list kept) used to be the end of it: the
/// mind went the whole session without the list, the model saw none, and the mind's rule «an application you did not
/// name asks for your yes» compared against nothing, so it opened one the person never named. Now, when the hello
/// carried no verified list either, the core waits and reads again, at most <see cref="RetryWaits"/>.Count times, and
/// sends the first verified read; the App passes it on to the mind (<c>catalog.configure</c>) as any late read. A first
/// read that is good, or a hello that already carried a kept verified list, costs nothing: no wait, no second read.
/// </summary>
internal static class LateApplicationCatalog
{
    /// <summary>
    /// The waits before each re-read, counted from the end of the one before: 10 s, 30 s, 90 s and 180 s (310 s in all),
    /// so the last re-read ends at most ≈ 6.5 min after the first read ended (the waits plus each of the four reads' own
    /// 20 s budget; LECTOR_CALC2 §2), and the cost of a machine whose catalog never reads is four PowerShell reads, then
    /// none. Until then the mind has no verified list and asks the person's «sí» for any application they did not name
    /// (CALC4, Mind._unsaid_app).
    /// </summary>
    internal static readonly IReadOnlyList<TimeSpan> RetryWaits =
    [
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromSeconds(90),
        TimeSpan.FromSeconds(180),
    ];

    private static readonly InstalledApplicationCatalogSnapshot NoList = new(false, false, []);

    internal static async Task SendAsync(
        Task<InstalledApplicationCatalogSnapshot> firstRead,
        ApplicationCatalogSnapshot? sent,
        Func<CancellationToken, Task<InstalledApplicationCatalogSnapshot>> readAgain,
        Func<ApplicationCatalogSnapshot, CancellationToken, Task> write,
        Func<TimeSpan, CancellationToken, Task> wait,
        IReadOnlyList<TimeSpan> retryWaits,
        Action<string> say,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(firstRead);
        ArgumentNullException.ThrowIfNull(readAgain);
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(wait);
        ArgumentNullException.ThrowIfNull(retryWaits);
        ArgumentNullException.ThrowIfNull(say);
        InstalledApplicationCatalogSnapshot had = sent is null ? NoList : new(sent.Verified, sent.Complete, sent.Names);
        InstalledApplicationCatalogSnapshot live = await ReadAsync(() => firstRead, say, cancellationToken).ConfigureAwait(false);
        int tries = 0;
        while (!live.Verified && !had.Verified && tries < retryWaits.Count)
        {
            await wait(retryWaits[tries], cancellationToken).ConfigureAwait(false);
            tries++;
            say($"BAXY core: the installed applications were not read at start; reading again ({tries}/{retryWaits.Count}).");
            live = await ReadAsync(() => readAgain(cancellationToken), say, cancellationToken).ConfigureAwait(false);
        }

        if (!live.Verified && !had.Verified)
        {
            say($"BAXY core: the installed applications could not be read; gave up after {tries} more reads, the session goes without the list.");
            return;
        }

        if (HelloCatalogWait.LateUpdate(had, live) is { } update)
        {
            await write(
                new ApplicationCatalogSnapshot(
                    ApplicationCatalogContract.CurrentVersion, true, update.Complete, [.. update.Names]),
                cancellationToken).ConfigureAwait(false);
        }
    }

    // A read that throws is a read that found nothing; the next try is as good as any. D2AC: the one exception that goes
    // on is the CALLER's own cancellation (the core ending). A cancellation that is not theirs, whatever token raised it (a
    // read's own limit that surfaced as a TaskCanceledException), is a failed read like any other. Today's provider turns
    // its own 20 s limit into an unverified list before it gets here, so this filter was not seen to cut the retries; it
    // is kept right (a type filter alone would end them at the first such read) and tested with a read that throws it.
    private static async Task<InstalledApplicationCatalogSnapshot> ReadAsync(
        Func<Task<InstalledApplicationCatalogSnapshot>> read,
        Action<string> say,
        CancellationToken cancellationToken)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception exception) when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            say($"BAXY core: the installed applications read failed: {exception.GetType().Name}");
            return NoList;
        }
    }
}
