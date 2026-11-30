using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using Baxy.Contracts;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// ARR3D (blind review of ARR3C, conditions C1-C4): the core of a recovery (the mind already up, the engine relaunched)
/// that takes longer than usual is told to the person, and a message written meanwhile is answered as «not ready» after
/// the usual time, not after the 60 s the live core is now waited for. The waits here use a manual clock.
/// </summary>
[TestFixture]
public sealed class SlowCoreRecoveryTests
{
    [Test]
    public async Task AMessageWrittenWhileTheEngineIsRecoveringIsAnsweredNotReadyAtTheUsualTimeAndTheEngineIsNotCut()
    {
        using var fake = new FakeMind();
        var clock = new ManualClock();
        var recovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = new MainWindowViewModel { CoreWaitClock = clock };
        await using (viewModel)
        await using (var view = new ChannelHarness(viewModel))
        {
            viewModel.HoldCoreRecoveryForTests(recovery.Task);

            Task<(int Status, JsonObject Body)> turn = view.SendAsync("POST", "/turn", new JsonObject { ["text"] = "hola" });
            await clock.WaitForTimerAsync();
            clock.Advance(CoreStartupBudget.TurnWaitsForCoreRecovery - TimeSpan.FromSeconds(1));
            await Task.Delay(200);
            Assert.That(turn.IsCompleted, Is.False, "it waits for the engine up to the usual time");

            clock.Advance(TimeSpan.FromSeconds(1));
            (int status, JsonObject body) = await turn.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Multiple(() =>
            {
                Assert.That(status, Is.EqualTo(FieldBridgeContract.AgentNotReadyStatus));
                Assert.That((string?)body["error"], Is.EqualTo(FieldBridgeContract.AgentNotReadyError));
                Assert.That(recovery.Task.IsCompleted, Is.False, "the recovery goes on: the live engine is not cut for it");
                Assert.That(CoreStartupBudget.TurnWaitsForCoreRecovery, Is.LessThanOrEqualTo(TimeSpan.FromSeconds(10)));
            });
        }
    }

    [Test]
    public async Task AMessageWrittenWhileTheEngineRecoversIsTakenAsSoonAsItIsReadyWithoutWaitingTheClock()
    {
        using var fake = new FakeMind();
        var clock = new ManualClock();
        var recovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = new MainWindowViewModel { CoreWaitClock = clock };
        await using (viewModel)
        {
            viewModel.HoldCoreRecoveryForTests(recovery.Task);

            Task wait = viewModel.WaitForCoreRecoveryAsync(CoreStartupBudget.TurnWaitsForCoreRecovery);
            await clock.WaitForTimerAsync();
            recovery.SetResult();

            await wait.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(recovery.Task.IsCompleted, Is.True, "the recovery ended inside the wait: nothing waited for the clock");
        }
    }

    // The wiring InitializeAsync gives the core's «late» notice: it marks the start only while that core is the current
    // one and has not said hello (a Post that runs late must not mark a core that said hello and died, or another one).
    [Test]
    public async Task TheLateNoticeMarksOnlyTheCurrentCoreThatHasNotSaidHello()
    {
        using var fake = new FakeMind();
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (var current = new CoreProcessClient())
        await using (var other = new CoreProcessClient())
        {
            viewModel.UseCoreClientForTests(current);

            viewModel.CoreLateNotice(other)();
            await Task.Delay(500); // the notice is posted to another thread: give it time to run before saying it marked nothing
            Assert.That(viewModel.IsCoreLate, Is.False, "a notice of a core that is not the current one");

            viewModel.CoreLateNotice(current)();
            Assert.That(await Settled(viewModel, expected: true), Is.True, "the current core, not ready: the engine takes longer");
        }
    }

    [Test]
    public async Task TheLateNoticeOfACoreThatSaidHelloMarksNothing()
    {
        using var fake = new FakeMind();
        using var folder = new TempFolder();
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        await using (CoreProcessClient ready = SlowCoreHelloTests.StandIn(SlowCoreHelloTests.HelloAfter(folder.Path, TimeSpan.Zero)))
        {
            await ready.StartAsync(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), late: null, CancellationToken.None);
            viewModel.UseCoreClientForTests(ready);

            viewModel.CoreLateNotice(ready)();

            await Task.Delay(500);
            Assert.That(viewModel.IsCoreLate, Is.False, "ready: nothing is late");
        }
    }

    // C2 (R2 of the review): a start begins with no wait of an earlier one left on the view.
    [Test]
    public async Task AStartBeginsWithNoLateNoticeOfAnEarlierOneLeftOn()
    {
        using var fake = new FakeMind();
        var viewModel = new MainWindowViewModel();
        await using (viewModel)
        {
            viewModel.MarkCoreLate();
            bool? lateWhenItBegan = null;
            viewModel.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainWindowViewModel.StatusDescription))
                {
                    lateWhenItBegan ??= viewModel.IsCoreLate;
                }
            };
            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();

            Assert.That(async () => await viewModel.InitializeAsync(cancelled.Token), Throws.InstanceOf<OperationCanceledException>());

            Assert.That(lateWhenItBegan, Is.False, "«tarda más de lo normal» is not said from the first second of the next start");
        }
    }

    private static async Task<bool> Settled(MainWindowViewModel viewModel, bool expected)
    {
        for (int i = 0; i < 50 && viewModel.IsCoreLate != expected; i++)
        {
            await Task.Delay(20);
        }

        return viewModel.IsCoreLate;
    }

    private sealed class TempFolder : IDisposable
    {
        internal TempFolder()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "baxy-arr3d-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        internal string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    // A clock whose timers fire only when the test advances it.
    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            lock (_timers)
            {
                _timers.Add(timer);
            }

            timer.Change(dueTime, period);
            return timer;
        }

        internal async Task WaitForTimerAsync()
        {
            for (int i = 0; i < 500; i++)
            {
                lock (_timers)
                {
                    if (_timers.Any(static t => t.Armed))
                    {
                        return;
                    }
                }

                await Task.Delay(10);
            }

            Assert.Fail("nothing waited on the clock");
        }

        internal void Advance(TimeSpan by)
        {
            ManualTimer[] due;
            lock (_timers)
            {
                _now += by;
                due = [.. _timers.Where(t => t.Armed && t.Due <= by)];
                foreach (ManualTimer timer in _timers.Where(t => t.Armed && t.Due > by))
                {
                    timer.Due -= by;
                }
            }

            foreach (ManualTimer timer in due)
            {
                timer.Fire();
            }
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
    {
        internal bool Armed { get; private set; }

        internal TimeSpan Due { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Armed = dueTime != Timeout.InfiniteTimeSpan;
            Due = dueTime;
            return true;
        }

        internal void Fire()
        {
            Armed = false;
            callback(state);
        }

        public void Dispose() => Armed = false;

        public ValueTask DisposeAsync()
        {
            Armed = false;
            return ValueTask.CompletedTask;
        }
    }
}
