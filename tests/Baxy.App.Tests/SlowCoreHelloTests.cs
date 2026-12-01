using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using Baxy.Contracts;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// ARR3C (from ARR3B, 28-11, laptop of the 1650, 4 cores, HDD; 41 cold starts a minute apart, no model): inside the App
/// the core's hello took 6 s at the median and up to 8.8 s in a healthy start, and in 14 of 41 starts it went past the
/// App's 10 s. Each time the App killed a core that was alive and only slow (0-1.3 s of CPU in its first 20 s: waiting,
/// not stuck) and relaunched it after 10, 20 and 40 s: 30 to 60 s of «Arrancando» with nothing said. A core that is
/// alive is waited for (up to <see cref="CoreStartupBudget.HelloTimeout"/>), the wait past the usual is told as such,
/// and a core that ends before its hello is seen when it ends and relaunched as before.
/// These tests start a stand-in core (powershell.exe) that says a real hello late, ends, or says nothing.
/// </summary>
[TestFixture]
public sealed class SlowCoreHelloTests
{
    private const string PidMark = "987654321"; // the hello's pid, replaced by the stand-in's own
    private string _folder = null!;

    [SetUp]
    public void CreateFolder()
    {
        _folder = Path.Combine(Path.GetTempPath(), "baxy-arr3c-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
    }

    [TearDown]
    public void DeleteFolder()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Test]
    public async Task ALiveCoreThatHasNotSaidHelloYetIsWaitedForAndNotKilled()
    {
        int lates = 0;
        await using var client = StandIn(HelloAfter(_folder, TimeSpan.FromSeconds(1)));

        await client.StartAsync(
            TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(60), () => Interlocked.Increment(ref lates),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(client.IsReady, Is.True, "the same core, alive and slow, said its hello and is used");
            Assert.That(lates, Is.EqualTo(1), "the wait past the usual is told once");
        });
    }

    [Test]
    public async Task ACoreThatEndsBeforeItsHelloIsSeenWhenItEndsNotAtTheBudget()
    {
        int lates = 0;
        await using var client = StandIn("Start-Sleep -Milliseconds 300; exit 3");
        var clock = Stopwatch.StartNew();

        Assert.That(
            async () => await client.StartAsync(
                TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), () => Interlocked.Increment(ref lates),
                CancellationToken.None),
            Throws.InstanceOf<IOException>(), "an ended core is a failed start, retried as before (StartupRetries)");
        Assert.Multiple(() =>
        {
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "seen when it ended, not after 60 s");
            Assert.That(lates, Is.Zero, "an ended core is not told as a slow one");
        });
    }

    [Test]
    public async Task ACoreStillSilentAtTheBudgetIsStoppedAsBefore()
    {
        int lates = 0;
        await using var client = StandIn("Start-Sleep -Seconds 600");
        var clock = Stopwatch.StartNew();

        Assert.That(
            async () => await client.StartAsync(
                TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(3), () => Interlocked.Increment(ref lates),
                CancellationToken.None),
            Throws.InstanceOf<TimeoutException>());
        Assert.Multiple(() =>
        {
            Assert.That(clock.Elapsed, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(2.9)),
                "the core is given the whole budget, not the first seconds of it");
            Assert.That(lates, Is.EqualTo(1));
            Assert.That(client.IsReady, Is.False);
        });
    }

    // ARR3D (C3, P1 of the blind review): the core that is alive past the usual time, is told as slow, and then ends:
    // the notice was given once and the end is seen when it comes (the second wait), not at the budget.
    [Test]
    public async Task ACoreThatEndsAfterTheLateNoticeIsSeenWhenItEndsAndTheNoticeWasGivenOnce()
    {
        int lates = 0;
        await using var client = StandIn("Start-Sleep -Milliseconds 2500; exit 3");
        var clock = Stopwatch.StartNew();

        Assert.That(
            async () => await client.StartAsync(
                TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(60), () => Interlocked.Increment(ref lates),
                CancellationToken.None),
            Throws.InstanceOf<IOException>(), "an ended core is a failed start, retried as before (StartupRetries)");
        Assert.Multiple(() =>
        {
            Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "seen when it ended, not after 60 s");
            Assert.That(lates, Is.EqualTo(1), "it was alive and silent when the usual time passed");
            Assert.That(client.IsReady, Is.False);
        });
    }

    // ARR3D (C4, R1): a guard, not the proof of the reorder: with a child still holding the core's output open the channel
    // does not end and only the exit tells, so the end is seen when it comes, not after the whole budget. Setting the
    // fields before the exit's subscription closes a window of microseconds that no test can force.
    // FLAKY1 (1): the child (cmd, and the ping under it) is outside the core's job by design (childrenOutside: what the
    // core opens for the person outlives it), so nothing ended it: it stayed ~11 s after the test. The stand-in writes the
    // ids of what it opened; the test ends them by id, with their tree, and checks that none is left.
    [Test]
    public async Task ACoreThatEndsWhileAChildHoldsItsChannelIsSeenWhenItEnds()
    {
        int lates = 0;
        string opened = Path.Combine(_folder, "children.txt");
        DateTime begun = DateTime.Now;
        await using var client = StandIn(
            "$c = Start-Process -FilePath cmd.exe -ArgumentList '/c','ping -n 12 127.0.0.1 >nul' -NoNewWindow -PassThru; "
            + "$p = $null; for ($i = 0; $i -lt 250 -and -not $p; $i++) { "
            + "$p = Get-CimInstance Win32_Process -Filter \"ParentProcessId=$($c.Id) AND Name='PING.EXE'\"; "
            + "if (-not $p) { Start-Sleep -Milliseconds 20 } }; "
            + $"[IO.File]::WriteAllText('{opened}', \"$($c.Id) $($p.ProcessId)\"); Start-Sleep -Milliseconds 500; exit 3");
        var clock = Stopwatch.StartNew();
        int[] children = [];
        try
        {
            Assert.That(
                async () => await client.StartAsync(
                    TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), () => Interlocked.Increment(ref lates),
                    CancellationToken.None),
                Throws.InstanceOf<IOException>());
            Assert.Multiple(() =>
            {
                Assert.That(clock.Elapsed, Is.LessThan(TimeSpan.FromSeconds(20)), "seen when it ended, not after 60 s");
                Assert.That(lates, Is.Zero);
            });
        }
        finally
        {
            children = OpenedBy(opened);
            EndTrees(children, begun);
        }

        Assert.Multiple(() =>
        {
            Assert.That(children, Has.Length.EqualTo(2), "the stand-in said the ids of the cmd and of its ping");
            Assert.That(children.Where(Running), Is.Empty, "nothing the test opened is left running");
        });
    }

    // The ids the stand-in wrote (cmd's, then its ping's); none if it wrote nothing.
    private static int[] OpenedBy(string file) => File.Exists(file)
        ? [.. File.ReadAllText(file).Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse)]
        : [];

    // Each one, by its id and with what it started, only if it is the one this test opened (started since the test began;
    // an id can be reused once its process ended).
    private static void EndTrees(IEnumerable<int> ids, DateTime begun)
    {
        foreach (int id in ids)
        {
            try
            {
                using Process process = Process.GetProcessById(id);
                if (process.StartTime >= begun.AddSeconds(-1))
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(TimeSpan.FromSeconds(10));
                }
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException
                or System.ComponentModel.Win32Exception)
            {
                // It ended already.
            }
        }
    }

    private static bool Running(int id)
    {
        try
        {
            using Process process = Process.GetProcessById(id);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    // The healthy hellos measured in the App (ARR3B) ended by 8.8 s; the late ones were killed at 10 s and the third core
    // of a start said its hello in about 3 s, so a late one would have come at 11-20 s. Today's kills and relaunches put
    // «núcleo listo» at up to 60.5 s: waiting 60 s for a live core never ends later than that, and the notice comes only
    // once a start is slower than every healthy one.
    [Test]
    public void TheLateNoticeComesAfterEveryHealthyHelloAndWellBeforeTheBudget()
    {
        TimeSpan slowestHealthyHello = TimeSpan.FromSeconds(8.8);

        Assert.Multiple(() =>
        {
            Assert.That(CoreStartupBudget.HelloLateAfter, Is.GreaterThan(slowestHealthyHello));
            Assert.That(CoreStartupBudget.HelloTimeout, Is.GreaterThanOrEqualTo(CoreStartupBudget.HelloLateAfter * 3));
            Assert.That(CoreStartupBudget.HelloTimeout, Is.LessThanOrEqualTo(TimeSpan.FromSeconds(60.5)));
        });
    }

    [Test]
    public async Task TheWaitPastTheUsualIsToldAsTheEngineTakingLongerNeverAsAFailure()
    {
        using var fake = new FakeMind();
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            (_, JsonObject before) = await view.SendAsync("GET", "/agent/status");
            viewModel.MarkCoreLate();
            (_, JsonObject late) = await view.SendAsync("GET", "/agent/status");
            bool published = view.Sink.Events.Any(static e => (string?)e["type"] == "agent" && (bool?)e["engineLate"] == true);
            viewModel.CoreStartFailed(new TimeoutException("El core no emitió el saludo local a tiempo."), DateTimeOffset.UtcNow);
            (_, JsonObject failed) = await view.SendAsync("GET", "/agent/status");

            Assert.Multiple(() =>
            {
                Assert.That((bool?)before["engineLate"], Is.Not.True);
                Assert.That((bool?)late["engineLate"], Is.True, "the view is told the engine takes longer than usual");
                Assert.That((string?)late["failure"], Is.EqualTo((string?)before["failure"]), "a core that is only slow adds no failure");
                Assert.That(published, Is.True, "the view hears it when it happens");
                Assert.That((bool?)failed["engineLate"], Is.Not.True, "once it failed, it is a failure, not a wait");
                Assert.That((string?)failed["failure"], Is.EqualTo("retry_without_close"));
            });
        }
    }

    // Blind review of ARR3C: a late core that then ended saying the profile is unreadable left the notice on, and the
    // start on a new profile («empezar con un perfil nuevo») would have said «tarda más de lo normal» from its first second.
    [Test]
    public async Task ALateStartThatEndsInAnUnreadableProfileLeavesNoWaitBehind()
    {
        using var fake = new FakeMind();
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            viewModel.MarkCoreLate();
            viewModel.CoreStartFailed(new CoreProfileUnreadableException(), DateTimeOffset.UtcNow);
            (_, JsonObject agent) = await view.SendAsync("GET", "/agent/status");

            Assert.Multiple(() =>
            {
                Assert.That((string?)agent["failure"], Is.EqualTo(MainWindowViewModel.ProfileUnreadable));
                Assert.That((bool?)agent["engineLate"], Is.Not.True);
                Assert.That(viewModel.IsCoreLate, Is.False);
            });
        }
    }

    internal static CoreProcessClient StandIn(string script) => new()
    {
        ExecutableForTests = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
        ArgumentsForTests =
        [
            "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
        ],
    };

    // FLAKY1: the same hello, said once the file <paramref name="gate"/> exists (the test opens the gate).
    internal static string HelloWhen(string folder, string gate) =>
        HelloAfter(folder, TimeSpan.Zero).Replace(
            "Start-Sleep -Milliseconds 0; ",
            $"while (-not [IO.File]::Exists('{gate}')) {{ Start-Sleep -Milliseconds 50 }}; ",
            StringComparison.Ordinal);

    // A real hello (the operations the interface requires) with the stand-in's own process id, said after the wait.
    internal static string HelloAfter(string folder, TimeSpan wait)
    {
        var hello = new ProtocolHello(
            ProtocolTypes.Hello,
            ProtocolVersion.Current,
            "arr3c-test",
            987_654_321,
            CoreProcessClient.RequiredInteractiveOperations);
        string path = Path.Combine(folder, "hello.json");
        File.WriteAllBytes(path, ProtocolJson.SerializeToUtf8Bytes(hello));
        return $"$h = [IO.File]::ReadAllText('{path}').Replace('{PidMark}', [string]$PID); "
            + $"Start-Sleep -Milliseconds {(int)wait.TotalMilliseconds}; "
            + "[Console]::Out.Write($h + \"`n\"); [Console]::Out.Flush(); Start-Sleep -Seconds 600";
    }
}
