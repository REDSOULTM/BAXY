using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Baxy.App;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// HANG1 (2026-11-26): the App's suite hung after <c>TheSocketsOfADocumentThatLeavesAreForgotten</c>. The reads of visible
/// rows (VisibleRows) that earlier tests' turns started against a window of the desktop whose accessibility did not
/// answer were still inside UI Automation minutes after their 3 s budget, one more thread per turn; the finalizer stopped
/// releasing their COM objects, and the test's STA thread, on leaving, waited for it forever. VROW1: a window of this
/// test's own, in a process of its own, whose list does not answer UI Automation (a WPF list whose automation peer never
/// gives its children); each read comes back within its budget saying the window was not read in time (never as a window
/// with no rows), and once the budgets are over no read is left alive.
/// </summary>
[TestFixture]
public sealed class VisibleRowsUnansweredWindowTests
{
    private const int Reads = 6;

    // How long past its own budget the warm-up read may take to come back.
    private static readonly TimeSpan WarmSlack = TimeSpan.FromSeconds(3);

    // Windows PowerShell (WPF on .NET Framework): a window off the screen, not activated and out of the taskbar, whose list
    // stops its own thread when UI Automation asks for its children; its handle on a line, «inside» once asked.
    private const string UnansweredList = """
        $ErrorActionPreference = 'Stop'
        Add-Type -WarningAction SilentlyContinue -ReferencedAssemblies PresentationFramework,PresentationCore,WindowsBase,System.Xaml,UIAutomationProvider -TypeDefinition @'
        using System.Collections.Generic;
        using System.Windows.Automation.Peers;
        using System.Windows.Controls;
        public class VrowUnansweredList : ListBox {
          protected override AutomationPeer OnCreateAutomationPeer() { return new Peer(this); }
          private sealed class Peer : ListBoxAutomationPeer {
            public Peer(ListBox owner) : base(owner) { }
            protected override List<AutomationPeer> GetChildrenCore() {
              System.Console.Out.WriteLine("inside"); System.Console.Out.Flush();
              System.Threading.Thread.Sleep(120000);
              return base.GetChildrenCore();
            }
          }
        }
        '@
        $window = New-Object System.Windows.Window
        $window.Title = 'VROW1 lista que no contesta'
        $window.Width = 300; $window.Height = 200; $window.Left = -10000; $window.Top = -10000
        $window.WindowStartupLocation = 'Manual'; $window.ShowActivated = $false; $window.ShowInTaskbar = $false
        $list = New-Object VrowUnansweredList
        [void]$list.Items.Add('Fila de prueba')
        $window.Content = $list
        $window.Show()
        [Console]::Out.WriteLine((New-Object System.Windows.Interop.WindowInteropHelper $window).Handle.ToInt64())
        [Console]::Out.Flush()
        [System.Windows.Threading.Dispatcher]::Run()
        """;

    // Windows PowerShell (Windows Forms on .NET Framework): the same with a control that answers accessibility through
    // MSAA alone (IAccessible), as the window HANG1 read did (the stack went through the MSAA proxy): its accessible
    // object stops its own thread when asked how many children it has.
    private const string UnansweredAccessible = """
        $ErrorActionPreference = 'Stop'
        Add-Type -WarningAction SilentlyContinue -ReferencedAssemblies System.Windows.Forms,System.Drawing,Accessibility -TypeDefinition @'
        using System.Windows.Forms;
        public class VrowQuietForm : Form {
          protected override bool ShowWithoutActivation { get { return true; } }
          protected override AccessibleObject CreateAccessibilityInstance() { return new Accessible(this); }
          private sealed class Accessible : Control.ControlAccessibleObject {
            public Accessible(Control owner) : base(owner) { }
            public override AccessibleRole Role { get { return AccessibleRole.List; } }
            public override int GetChildCount() {
              System.Console.Out.WriteLine("inside"); System.Console.Out.Flush();
              System.Threading.Thread.Sleep(120000);
              return 0;
            }
          }
        }
        '@
        $form = New-Object VrowQuietForm
        $form.Text = 'VROW1 control que no contesta'
        $form.StartPosition = 'Manual'; $form.Location = New-Object System.Drawing.Point(-10000, -10000)
        $form.ShowInTaskbar = $false
        $form.Show()
        [Console]::Out.WriteLine($form.Handle.ToInt64())
        [Console]::Out.Flush()
        [System.Windows.Forms.Application]::Run()
        """;

    [TestCase(nameof(UnansweredList))]
    [TestCase(nameof(UnansweredAccessible))]
    public void ReadsOfAWindowThatDoesNotAnswerEndWithTheirBudgetAndLeaveNoThreadBehind(string window)
    {
        string script = window == nameof(UnansweredList) ? UnansweredList : UnansweredAccessible;
        TimeSpan budget = TimeSpan.FromMilliseconds(500);
        // As in the App once DrawnDialog has read a dialog, the managed UI Automation client is loaded in this process: its
        // in-process MSAA proxies were HANG1's stack, and the reader of the rows goes through them for an MSAA window.
        _ = System.Windows.Automation.AutomationElement.RootElement;
        using var inside = new ManualResetEventSlim();
        var warmClock = new Stopwatch();
        long[] insideAt = [-1];
        string shell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0",
            "powershell.exe");
        var start = new ProcessStartInfo(shell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        foreach (string argument in (string[])["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                     "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))])
        {
            start.ArgumentList.Add(argument);
        }

        using var lines = new System.Collections.Concurrent.BlockingCollection<string>();
        using Process child = Process.Start(start) ?? throw new InvalidOperationException("powershell did not start");
        try
        {
            child.OutputDataReceived += (_, line) =>
            {
                if (line.Data == "inside")
                {
                    if (insideAt[0] < 0 && warmClock.IsRunning)
                    {
                        insideAt[0] = (long)warmClock.Elapsed.TotalMilliseconds;
                    }

                    inside.Set();
                }
                else if (line.Data is { } data)
                {
                    lines.Add(data);
                }
            };
            child.BeginOutputReadLine();
            long shown = 0;
            var waited = Stopwatch.StartNew();
            while (shown == 0 && waited.Elapsed < TimeSpan.FromSeconds(60)
                && lines.TryTake(out string? line, TimeSpan.FromSeconds(60) - waited.Elapsed))
            {
                _ = long.TryParse(line, out shown);
            }

            Assert.That(shown, Is.Not.Zero, "the window of the test's own process was shown");
            nint handle = (nint)shown;

            // VRWT1: how long the accessibility client takes to start (its first call in the process, the window's first
            // answer) depends on how busy the machine is; a read whose 500 ms went by before it reached the window never
            // makes the window stop answering, which is the premise of this test and not the behavior of the product (it
            // failed once in a whole run of the App's suite with the PC busy). So a first read with ample time (15 s, the
            // client is up in far less) goes first, and its own budget ends it; once it is over the window has said it is
            // inside, and no read is left (a WPF window is cut by the transaction timeout of its budget, the MSAA one
            // by the cancelled call). Only then come the reads measured here, each one from the start and with the budget
            // of 500 ms.
            TimeSpan ample = TimeSpan.FromSeconds(15);
            warmClock.Start();
            var warming = Task.Run(() =>
            {
                _ = VisibleRows.Read([handle], static _ => true, static _ => true, ample);
                return warmClock.Elapsed;
            });
            // Measured (VRWT1B, 20 cases with 8 busy loops on the 4 cores): the window was reached after 0.4 to 8.1 s (p90
            // 5.8 s), under the 15 s, and the read ended 15.1 to 15.9 s after it started: its budget, within 3 s of it.
            bool warmed = warming.Wait(ample + WarmSlack);
            TimeSpan warmTook = warmed ? warming.Result : warmClock.Elapsed;
            bool reached = inside.Wait(TimeSpan.Zero);
            var settling = Stopwatch.StartNew();
            int leftAfterWarming = Settled(budget, TimeSpan.FromSeconds(40));
            TimeSpan settledAfter = settling.Elapsed;
            var clock = Stopwatch.StartNew();

            var reads = new List<(TimeSpan Took, RowsRead Read)>();
            int before = 0;
            for (int turn = 0; turn < Reads; turn++)
            {
                // As turns whose rule asks for the rows (NativeTurnLoop.NamedWindows), each with its own budget.
                clock.Restart();
                RowsRead read = VisibleRows.Read([handle], static _ => true, static _ => true, budget);
                reads.Add((clock.Elapsed, read));
                if (turn == 0)
                {
                    before = Settled(budget);
                }
            }

            int after = Settled(budget);
            // HANG1: the process's finalizer stopped releasing what the reads held, the window still not answering.
            bool finalized = Task.Run(static () =>
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }).Wait(TimeSpan.FromSeconds(10));
            TestContext.Out.WriteLine($"warm-up: the window was reached after {insideAt[0]} ms, the read ended after "
                + $"{(int)warmTook.TotalMilliseconds} ms, {leftAfterWarming} reads alive after it (waited "
                + $"{(int)settledAfter.TotalMilliseconds} ms)");
            TestContext.Out.WriteLine($"readers alive after the first read {before}, after {Reads} reads {after}; reads "
                + "returned in " + string.Join(", ", reads.Select(static read => (int)read.Took.TotalMilliseconds)) + " ms");
            Assert.Multiple(() =>
            {
                Assert.That(reached, Is.True, "a read reached the list that does not answer");
                Assert.That(warmed, Is.True, $"the read with ample time ends with its budget (within {WarmSlack.TotalSeconds} s)");
                Assert.That(leftAfterWarming, Is.Zero,
                    "no read is left after the warm-up, so each measured read starts clean and not by the shortcut of one in flight");
                foreach ((TimeSpan took, RowsRead read) in reads)
                {
                    Assert.That(took, Is.LessThan(budget + TimeSpan.FromMilliseconds(250)),
                        "each turn gets its answer within the budget");
                    Assert.That(read.Rows, Is.Empty);
                    Assert.That(read.NotReadInTime, Is.EqualTo(new[] { "powershell" }),
                        "the window not read is said so, never as a window with no rows");
                }

                // Not for the MSAA window (VROW1, measured): the managed client's proxies keep their own COM objects of the
                // window's process, which only the finalizer releases; without that client loaded it is not stopped.
                if (script == UnansweredList)
                {
                    Assert.That(finalized, Is.True, "the finalizer is not stopped by what the reads held");
                }
                // At most one read in flight after the first (its call may come back late for the cut of its own budget; the
                // next read cuts it again), never stacked up; none once the reads and their budgets are over.
                Assert.That(before, Is.LessThanOrEqualTo(1), $"the reads are not stacked up (after the first {before})");
                Assert.That(after, Is.Zero,
                    $"after the reads and their budgets no read is left alive (after {Reads} {after})");
            });
        }
        finally
        {
            child.Kill(entireProcessTree: true);
            _ = child.WaitForExit(10_000);
        }
    }

    // The reads still alive once what is left of the last budget, and as much again for a call cut at it to come back,
    // went by (at once when none is). VRWT1: how long a call cut at its budget takes to come back also depends on how busy
    // the machine is (measured: past 2 s with it loaded), so the wait is at least 10 s, and it ends as soon as none is
    // alive: what HANG1 left behind stayed minutes, the window's call being 120 s.
    private static int Settled(TimeSpan budget, TimeSpan? atMost = null)
    {
        var clock = Stopwatch.StartNew();
        TimeSpan most = atMost ?? (TimeSpan.FromSeconds(10) > budget * 4 ? TimeSpan.FromSeconds(10) : budget * 4);
        int alive;
        while ((alive = Readers()) > 0 && clock.Elapsed < most)
        {
            Thread.Sleep(50);
        }

        return alive;
    }

    // This process's threads that VisibleRows started to read (.NET gives Windows a thread's name as its description).
    private static int Readers()
    {
        int readers = 0;
        using Process process = Process.GetCurrentProcess();
        foreach (ProcessThread thread in process.Threads)
        {
            using (thread)
            {
                nint opened = OpenThread(QueryLimitedInformation, false, (uint)thread.Id);
                if (opened == 0)
                {
                    continue;
                }

                try
                {
                    if (GetThreadDescription(opened, out nint text) >= 0 && text != 0)
                    {
                        readers += Marshal.PtrToStringUni(text) == "BAXY visible rows" ? 1 : 0;
                        _ = LocalFree(text);
                    }
                }
                finally
                {
                    _ = CloseHandle(opened);
                }
            }
        }

        return readers;
    }

    private const uint QueryLimitedInformation = 0x0800;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenThread(uint access, bool inherit, uint threadId);

    [DllImport("kernel32.dll")]
    private static extern int GetThreadDescription(nint thread, out nint description);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);
}
