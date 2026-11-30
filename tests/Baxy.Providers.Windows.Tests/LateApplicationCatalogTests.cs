using Baxy.Contracts;
using Baxy.Core;
using Baxy.Providers.Windows.Applications;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// CALC2: the installed applications are read once at start; when that read failed (a cold PowerShell on a machine under
/// load, a profile with no list kept) the mind went the whole session without the list and an application the person
/// never named opened without asking for their «sí». A read that ends unverified, with no verified list sent at the
/// hello, is made again a few times, and the first verified one goes to the App (and from it to the mind) as any late read.
/// </summary>
[TestFixture]
public sealed class LateApplicationCatalogTests
{
    private static readonly InstalledApplicationCatalogSnapshot Failed = new(false, false, []);
    private static readonly InstalledApplicationCatalogSnapshot Good = new(true, true, ["Calculadora", "Paint"]);
    private static readonly TimeSpan[] Waits = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(90)];

    private sealed class Probe
    {
        public List<ApplicationCatalogSnapshot> Written { get; } = [];
        public List<TimeSpan> Waited { get; } = [];
        public List<string> Said { get; } = [];
        public int Rereads { get; private set; }
        public Queue<InstalledApplicationCatalogSnapshot> Next { get; } = new();

        public Task RunAsync(
            InstalledApplicationCatalogSnapshot first,
            ApplicationCatalogSnapshot? sent,
            CancellationToken cancellationToken = default) =>
            RunAsync(Task.FromResult(first), sent, cancellationToken);

        public Task RunAsync(
            Task<InstalledApplicationCatalogSnapshot> first,
            ApplicationCatalogSnapshot? sent,
            CancellationToken cancellationToken = default) =>
            LateApplicationCatalog.SendAsync(
                first,
                sent,
                _ =>
                {
                    Rereads++;
                    return Task.FromResult(Next.Count > 0 ? Next.Dequeue() : Failed);
                },
                (snapshot, _) =>
                {
                    Written.Add(snapshot);
                    return Task.CompletedTask;
                },
                (wait, _) =>
                {
                    Waited.Add(wait);
                    return Task.CompletedTask;
                },
                Waits,
                Said.Add,
                cancellationToken);
    }

    private static ApplicationCatalogSnapshot Hello(bool verified, params string[] names) =>
        new(ApplicationCatalogContract.CurrentVersion, verified, verified, names);

    [Test]
    public async Task AFirstReadThatFailedIsReadAgainAndTheVerifiedOneIsSent()
    {
        var probe = new Probe();
        probe.Next.Enqueue(Failed);
        probe.Next.Enqueue(Good);

        await probe.RunAsync(Failed, Hello(false));

        Assert.Multiple(() =>
        {
            Assert.That(probe.Rereads, Is.EqualTo(2));
            Assert.That(probe.Waited, Is.EqualTo(Waits.Take(2)));
            Assert.That(probe.Written, Has.Count.EqualTo(1));
            Assert.That(probe.Written[0].Verified, Is.True);
            Assert.That(probe.Written[0].Names, Is.EqualTo(Good.Names));
        });
    }

    [Test]
    public async Task AGoodFirstReadIsSentOnceAndNeverReadAgain()
    {
        var probe = new Probe();

        await probe.RunAsync(Good, Hello(false));

        Assert.Multiple(() =>
        {
            Assert.That(probe.Rereads, Is.Zero);
            Assert.That(probe.Waited, Is.Empty);
            Assert.That(probe.Written, Has.Count.EqualTo(1));
            Assert.That(probe.Said, Is.Empty);
        });
    }

    [Test]
    public async Task AGoodFirstReadTheHelloAlreadyCarriedCostsNothing()
    {
        var probe = new Probe();

        await probe.RunAsync(Good, Hello(true, "Calculadora", "Paint"));

        Assert.Multiple(() =>
        {
            Assert.That(probe.Rereads, Is.Zero);
            Assert.That(probe.Waited, Is.Empty);
            Assert.That(probe.Written, Is.Empty);
        });
    }

    [Test]
    public async Task AFailedReadWhenTheHelloCarriedAKeptVerifiedListIsNotReadAgain()
    {
        var probe = new Probe();

        await probe.RunAsync(Failed, Hello(true, "Calculadora"));

        Assert.Multiple(() =>
        {
            Assert.That(probe.Rereads, Is.Zero);
            Assert.That(probe.Written, Is.Empty);
        });
    }

    [Test]
    public async Task AReadThatAlwaysFailsStopsAtTheLimitAndSaysSo()
    {
        var probe = new Probe();

        await probe.RunAsync(Failed, Hello(false));

        Assert.Multiple(() =>
        {
            Assert.That(probe.Rereads, Is.EqualTo(Waits.Length));
            Assert.That(probe.Waited, Is.EqualTo(Waits));
            Assert.That(probe.Written, Is.Empty);
            Assert.That(probe.Said, Is.Not.Empty);
            Assert.That(probe.Said[^1], Does.Contain("gave up"));
        });
    }

    [Test]
    public async Task AReadThatThrowsCountsAsAFailedOne()
    {
        var written = new List<ApplicationCatalogSnapshot>();
        int reads = 0;

        await LateApplicationCatalog.SendAsync(
            Task.FromResult(Failed),
            Hello(false),
            _ => ++reads == 1 ? throw new InvalidOperationException("powershell") : Task.FromResult(Good),
            (snapshot, _) =>
            {
                written.Add(snapshot);
                return Task.CompletedTask;
            },
            (_, _) => Task.CompletedTask,
            Waits,
            _ => { },
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(reads, Is.EqualTo(2));
            Assert.That(written, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void TheCoreEndingStopsTheRetries()
    {
        using var cts = new CancellationTokenSource();
        int reads = 0;

        Assert.ThrowsAsync<OperationCanceledException>(() => LateApplicationCatalog.SendAsync(
            Task.FromResult(Failed),
            Hello(false),
            _ =>
            {
                reads++;
                return Task.FromResult(Failed);
            },
            (_, _) => Task.CompletedTask,
            (_, token) =>
            {
                cts.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
            Waits,
            _ => { },
            cts.Token));

        Assert.That(reads, Is.Zero);
    }

    // D2AC (SUPERVISOR_1759 §4): a read that ends by its OWN limit (the 20 s budget the catalog read runs on, a token with
    // a timer that is not the caller's) may surface as a cancellation. That is a read that found nothing, not the core
    // ending: the retries go on. The limit is made to fire by hand (a token cancelled before the read), never by the clock.
    private static OperationCanceledException OwnLimit()
    {
        using var own = new CancellationTokenSource();
        own.Cancel();
        try
        {
            own.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException exception)
        {
            return exception;
        }

        throw new InvalidOperationException("unreachable");
    }

    [Test]
    public async Task ARereadThatEndsByItsOwnLimitIsAFailedReadAndTheRetriesGoOn()
    {
        var written = new List<ApplicationCatalogSnapshot>();
        var said = new List<string>();
        int reads = 0;

        await LateApplicationCatalog.SendAsync(
            Task.FromResult(Failed),
            Hello(false),
            _ =>
            {
                reads++;
                if (reads <= 2)
                {
                    throw new TaskCanceledException("the read's own 20 s budget", OwnLimit());
                }

                return Task.FromResult(Good);
            },
            (snapshot, _) =>
            {
                written.Add(snapshot);
                return Task.CompletedTask;
            },
            (_, _) => Task.CompletedTask,
            Waits,
            said.Add,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(reads, Is.EqualTo(3));
            Assert.That(said, Has.Some.Contains("read failed: TaskCanceledException"));
            Assert.That(written, Has.Count.EqualTo(1));
            Assert.That(written[0].Names, Is.EqualTo(Good.Names));
        });
    }

    [Test]
    public async Task AFirstReadThatEndedByItsOwnLimitIsReadAgain()
    {
        using var own = new CancellationTokenSource();
        own.Cancel();
        var probe = new Probe();
        probe.Next.Enqueue(Good);

        await probe.RunAsync(Task.FromCanceled<InstalledApplicationCatalogSnapshot>(own.Token), Hello(false));

        Assert.Multiple(() =>
        {
            Assert.That(probe.Rereads, Is.EqualTo(1));
            Assert.That(probe.Written, Has.Count.EqualTo(1));
            Assert.That(probe.Said, Has.Some.Contains("read failed: TaskCanceledException"));
        });
    }

    [Test]
    public async Task ARereadThatKeepsEndingByItsOwnLimitStopsAtTheLimitOfRetries()
    {
        var written = new List<ApplicationCatalogSnapshot>();
        var said = new List<string>();
        int reads = 0;

        await LateApplicationCatalog.SendAsync(
            Task.FromResult(Failed),
            Hello(false),
            _ =>
            {
                reads++;
                throw new TaskCanceledException("the read's own 20 s budget", OwnLimit());
            },
            (snapshot, _) =>
            {
                written.Add(snapshot);
                return Task.CompletedTask;
            },
            (_, _) => Task.CompletedTask,
            Waits,
            said.Add,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(reads, Is.EqualTo(Waits.Length));
            Assert.That(written, Is.Empty);
            Assert.That(said[^1], Does.Contain("gave up"));
        });
    }

    // The other side: the caller's own cancellation (the core ending) still stops the retries, whichever read it surfaces in.
    [Test]
    public void TheCoreEndingDuringARereadStopsTheRetries()
    {
        using var cts = new CancellationTokenSource();
        int reads = 0;
        int waits = 0;

        Assert.ThrowsAsync<OperationCanceledException>(() => LateApplicationCatalog.SendAsync(
            Task.FromResult(Failed),
            Hello(false),
            token =>
            {
                reads++;
                cts.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(Failed);
            },
            (_, _) => Task.CompletedTask,
            (_, _) =>
            {
                waits++;
                return Task.CompletedTask;
            },
            Waits,
            _ => { },
            cts.Token));

        Assert.Multiple(() =>
        {
            Assert.That(reads, Is.EqualTo(1));
            Assert.That(waits, Is.EqualTo(1));
        });
    }

    [Test]
    public void TheCoreEndingDuringTheFirstReadStopsTheRetries()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        int reads = 0;

        Assert.ThrowsAsync<TaskCanceledException>(() => LateApplicationCatalog.SendAsync(
            Task.FromCanceled<InstalledApplicationCatalogSnapshot>(cts.Token),
            Hello(false),
            _ =>
            {
                reads++;
                return Task.FromResult(Good);
            },
            (_, _) => Task.CompletedTask,
            (_, _) => Task.CompletedTask,
            Waits,
            _ => { },
            cts.Token));

        Assert.That(reads, Is.Zero);
    }

    // CALC4 (LECTOR_CALC2 §4): the first read is the start's task itself; one that ended faulted is a read that found
    // nothing, read again as an unverified one.
    [Test]
    public async Task AFirstReadWhoseTaskFaultedIsReadAgainAndTheVerifiedOneIsSent()
    {
        var probe = new Probe();
        probe.Next.Enqueue(Good);

        await probe.RunAsync(
            Task.FromException<InstalledApplicationCatalogSnapshot>(new InvalidOperationException("no catalog")),
            null);

        Assert.Multiple(() =>
        {
            Assert.That(probe.Said, Has.Some.Contains("read failed: InvalidOperationException"));
            Assert.That(probe.Rereads, Is.EqualTo(1));
            Assert.That(probe.Waited, Is.EqualTo(Waits.Take(1)));
            Assert.That(probe.Written, Has.Count.EqualTo(1));
            Assert.That(probe.Written[0].Verified, Is.True);
            Assert.That(probe.Written[0].Names, Is.EqualTo(Good.Names));
        });
    }
}
