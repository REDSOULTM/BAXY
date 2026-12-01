using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Baxy.Contracts;
using Baxy.Security.Windows;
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
    // FLAKY1 (2): the two «marked nothing» below waited 500 ms and looked; a notice that had not run yet (or never ran)
    // passed them as well. They wait now until the notice has run on the view's thread, then look.
    [Test]
    public async Task TheLateNoticeMarksOnlyTheCurrentCoreThatHasNotSaidHello()
    {
        using var fake = new FakeMind();
        var view = new CountingViewThread();
        MainWindowViewModel viewModel = view.Build(static () => new MainWindowViewModel());
        await using (viewModel)
        await using (var current = new CoreProcessClient())
        await using (var other = new CoreProcessClient())
        {
            viewModel.UseCoreClientForTests(current);

            int ran = view.NoticesRun;
            viewModel.CoreLateNotice(other)();
            Assert.That(await view.NoticeRanAsync(ran), Is.True, "the notice reached the view's thread and ran there");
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
        var view = new CountingViewThread();
        MainWindowViewModel viewModel = view.Build(static () => new MainWindowViewModel());
        await using (viewModel)
        await using (CoreProcessClient ready = SlowCoreHelloTests.StandIn(SlowCoreHelloTests.HelloAfter(folder.Path, TimeSpan.Zero)))
        {
            await ready.StartAsync(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), late: null, CancellationToken.None);
            viewModel.UseCoreClientForTests(ready);

            int ran = view.NoticesRun;
            viewModel.CoreLateNotice(ready)();

            Assert.That(await view.NoticeRanAsync(ran), Is.True, "the notice reached the view's thread and ran there");
            Assert.That(viewModel.IsCoreLate, Is.False, "ready: nothing is late");
        }
    }

    // FLAKY1 (3): the whole start (InitializeAsync) with a core that is alive and says its hello only after the usual time,
    // inside the budget: that same core is used (not killed, not launched again), the view is told the engine takes longer
    // while it waits, and the notice goes once the core is ready. The hello is said when the test opens a gate, after it saw
    // the notice: no guess of how long anything takes.
    [Test]
    public async Task AStartWhoseCoreSaysHelloLateInsideTheBudgetKeepsThatCoreAndTheNoticeComesAndGoes()
    {
        using var fake = new FakeMind();
        using var folder = new TempFolder();
        string gate = Path.Combine(folder.Path, "hello.go");
        var launched = new List<CoreProcessClient>();
        var late = new List<bool>();
        var viewModel = new MainWindowViewModel
        {
            NewCoreClientForTests = () =>
            {
                CoreProcessClient core = SlowCoreHelloTests.StandIn(SlowCoreHelloTests.HelloWhen(folder.Path, gate));
                core.AnswersForTests = MemoryStatusOnly;
                lock (launched)
                {
                    launched.Add(core);
                }

                return core;
            },
        };
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainWindowViewModel.IsCoreLate))
            {
                lock (late)
                {
                    late.Add(viewModel.IsCoreLate);
                }
            }
        };
        await using (viewModel)
        {
            Task start = viewModel.InitializeAsync(CancellationToken.None);

            Assert.That(await ViewModelHarness.UntilAsync(() => viewModel.IsCoreLate, seconds: 45), Is.True,
                "past the usual time, the engine is told as taking longer");
            Assert.Multiple(() =>
            {
                Assert.That(start.IsCompleted, Is.False, "the start still waits for its core");
                Assert.That(launched, Has.Count.EqualTo(1));
                Assert.That(launched[0].IsReady, Is.False, "no hello yet");
            });

            File.WriteAllText(gate, string.Empty);
            await start.WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.IsReady, Is.True, "the start ended ready");
                Assert.That(launched, Has.Count.EqualTo(1), "no other core was launched");
                Assert.That(launched[0].IsReady, Is.True, "the slow core itself is the one used: alive, not killed");
                Assert.That(viewModel.IsCoreLate, Is.False, "the notice goes once the core is ready");
                lock (late)
                {
                    Assert.That(late, Is.EqualTo(new[] { true, false }), "told once, and taken back once");
                }
            });
        }
    }

    // FLAKY1 (4): a message waits for the engine's recovery up to a limit, and the end of that wait comes back on its own
    // thread. When the limit ran out and the recovery ended (or another took its place) before that thread took the end,
    // the filter judged the field again, found it ended and let the wait's own TimeoutException out to the turn
    // (FieldProductChannel.HandleTurnAsync, answered to the view as an error). A thread kept busy makes that order certain.
    [TestCase(false, TestName = "AMessagesWaitThatRunsOutAsTheRecoveryEndsIsNotAnError")]
    [TestCase(true, TestName = "AMessagesWaitThatRunsOutAsAnotherRecoveryTakesItsPlaceIsNotAnError")]
    public async Task AMessagesWaitThatRunsOutAsTheRecoveryEndsIsNotAnError(bool another)
    {
        using var fake = new FakeMind();
        var clock = new ManualClock();
        var recovery = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var viewModel = new MainWindowViewModel { CoreWaitClock = clock };
        await using (viewModel)
        {
            viewModel.HoldCoreRecoveryForTests(recovery.Task);
            var caller = new HeldThread();
            caller.Hold();
            Task wait = caller.Run(() => viewModel.WaitForCoreRecoveryAsync(CoreStartupBudget.TurnWaitsForCoreRecovery));
            await clock.WaitForTimerAsync();

            clock.Advance(CoreStartupBudget.TurnWaitsForCoreRecovery); // the limit ran out: its end waits for the thread
            if (another)
            {
                viewModel.HoldCoreRecoveryForTests(Task.CompletedTask); // a later recovery, already ended, in its place
            }
            else
            {
                recovery.SetResult(); // the recovery ended meanwhile
            }

            caller.Release();

            Assert.That(async () => await wait.WaitAsync(TimeSpan.FromSeconds(10)), Throws.Nothing,
                "the wait ran out: the message goes on as «not ready» or ready, never as a failure");
        }
    }

    // memory.status as the core answers it (sealed with this profile's key, as the start opens it); nothing else is asked.
    private static OperationResponse MemoryStatusOnly(PreparedOperation prepared, string? token)
    {
        Assert.That(prepared.OperationName, Is.EqualTo("memory.status"));
        var codec = new BoundProtectedJsonCodec(new WindowsProtectedPayload(
            Path.Combine(MemoryOperationProtector.ResolveDataRoot(), "security", "private-payload.v1.key")));
        string session;
        using (OpenedBoundProtectedJson arguments = codec.OpenArguments(
                   prepared.Arguments, prepared.OperationName, prepared.MissionId, prepared.InvocationId))
        {
            session = arguments.SessionId;
        }

        var status = new JsonObject
        {
            ["version"] = 1,
            ["enabled"] = true,
            ["totalRecords"] = 0,
            ["persistentRecords"] = 0,
            ["sessionRecords"] = 0,
            ["temporaryRecords"] = 0,
            ["maximumRecords"] = 100,
        };
        JsonElement result = codec.SealResult(prepared.OperationName, prepared.MissionId, prepared.InvocationId, session,
            JsonSerializer.SerializeToElement(status));
        return new OperationResponse(ProtocolTypes.OperationResponse, "flaky1", prepared.MissionId, prepared.InvocationId,
            OperationStatuses.Completed, "memory_status", Verified: true, Replayed: false, result, ErrorCode: null);
    }

    /// <summary>The thread a message's wait goes back to, which a test can keep busy: while held, what is posted waits.</summary>
    private sealed class HeldThread : SynchronizationContext
    {
        private readonly List<(SendOrPostCallback Callback, object? State)> _held = [];
        private bool _holding;

        internal Task Run(Func<Task> body)
        {
            SynchronizationContext? before = Current;
            SetSynchronizationContext(this);
            try
            {
                return body();
            }
            finally
            {
                SetSynchronizationContext(before);
            }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_held)
            {
                if (_holding)
                {
                    _held.Add((d, state));
                    return;
                }
            }

            ThreadPool.QueueUserWorkItem(_ => d(state));
        }

        internal void Hold()
        {
            lock (_held)
            {
                _holding = true;
            }
        }

        internal void Release()
        {
            (SendOrPostCallback Callback, object? State)[] held;
            lock (_held)
            {
                _holding = false;
                held = [.. _held];
                _held.Clear();
            }

            foreach ((SendOrPostCallback callback, object? state) in held)
            {
                callback(state);
            }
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

    /// <summary>
    /// The view's thread as the view model takes it (built under it, it posts there): what is posted runs on the pool, and
    /// each late notice that ran to its end is counted (the notice's callback is the one CoreLateNotice posts), so a test
    /// can wait for the notice itself before it says the notice marked nothing.
    /// </summary>
    private sealed class CountingViewThread : SynchronizationContext
    {
        private int _noticesRun;

        internal int NoticesRun => Volatile.Read(ref _noticesRun);

        internal T Build<T>(Func<T> make)
        {
            SynchronizationContext? before = Current;
            SetSynchronizationContext(this);
            try
            {
                return make();
            }
            finally
            {
                SetSynchronizationContext(before);
            }
        }

        public override void Post(SendOrPostCallback d, object? state) => ThreadPool.QueueUserWorkItem(_ =>
        {
            d(state);
            if (d.Method.Name.Contains(nameof(MainWindowViewModel.CoreLateNotice), StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _noticesRun);
            }
        });

        // Whether one more notice than <paramref name="before"/> ran (up to 30 s: never a guess of how long it takes).
        internal async Task<bool> NoticeRanAsync(int before)
        {
            var clock = Stopwatch.StartNew();
            while (NoticesRun <= before && clock.Elapsed < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(10);
            }

            return NoticesRun > before;
        }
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
