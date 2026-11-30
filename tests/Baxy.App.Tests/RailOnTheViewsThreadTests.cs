using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Baxy.Kernel.Operations;
using NUnit.Framework;

namespace Baxy.App.Tests;

/// <summary>
/// I177 (VIVOE2, the notebook, 21-11-2026, the first cold start of a new tree with arr2): Esencial chosen for the card at the
/// mind's hello, and the rail said «Capacidades 195» from 2 s until 8 s after «Listo», and still at ~40 s; on the two starts
/// after (the profile already kept) it said 50 from 5-7 s. The order of that first start: the view connected and was told
/// its first count (Completo's, a new data root's) before the hello took Esencial. The hello is read off the view's thread
/// (MindSidecarClient, ConfigureAwait(false)), and WebView2 takes nothing from another thread: the bridge swallows the
/// refusal (FieldUiBridge.PostEnvelope). Here the view is a thread of its own, and its sink, as WebView2, delivers only
/// what is published on it.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class RailOnTheViewsThreadTests
{
    private static JsonObject ShortCardTakesEsencial() => new()
    {
        ["hello_card"] = new JsonObject { ["freeMb"] = 3292, ["needMb"] = 3880, ["needs"] = "last", ["context"] = 32768 },
        ["hello_card_memory"] = new JsonObject { ["totalMb"] = 4096, ["short"] = true },
        // the prefix's read: the mind is not ready for a while after its hello
        ["delay"] = new JsonObject { ["catalog.configure"] = 0.5 },
    };

    private static int Esencial(MainWindowViewModel viewModel) => ProductCatalog.ToolDescriptors.Count
        - viewModel.ToolProfileState.Withheld(ProductCatalog.ToolDescriptors.Select(static d => d.Name)).Count;

    /// <summary>What the person sees once BAXY says «Listo»: the tools of the profile the card's start took.</summary>
    [Test]
    public Task OnTheFirstColdStartTheRailSaysTheCardsProfileOnceTheMindIsReady() => ViewThread.RunAsync(async (view, sink) =>
    {
        using var fake = new FakeMind();
        fake.Script(ShortCardTakesEsencial());
        var viewModel = new MainWindowViewModel { Sound = static _ => { } };
        var telemetry = new FieldTelemetrySampler(static () => null);
        await using (viewModel)
        await using (telemetry)
        await using (var channel = new FieldProductChannel(viewModel, sink, telemetry, CancellationToken.None))
        {
            Connect(channel, sink);
            int catalog = ProductCatalog.ToolDescriptors.Count;
            // RAIL2: the sink keeps the numbers only; the first state said none (null, the view's «—»), not Completo's 195 of a
            // profile the card's start had not decided.
            Assert.That(sink.Tools, Is.Empty, "the view's first state has no count: the profile is not decided");

            await ViewModelHarness.StartMindAsync(viewModel);
            int esencial = Esencial(viewModel);
            bool said = await ViewModelHarness.UntilAsync(() => sink.LastTools == esencial, 5);

            Assert.Multiple(() =>
            {
                Assert.That(view.IsCurrent, Is.True, "the test runs on the view's thread");
                Assert.That(viewModel.IsMindReady, Is.True);
                Assert.That(viewModel.ToolProfileState.Profile, Is.EqualTo("esencial"), "the card's start took Esencial");
                Assert.That(esencial, Is.LessThan(catalog));
                Assert.That(sink.Tools.Select(static t => t.Tools), Has.None.EqualTo(catalog), "Completo's count was never said");
                Assert.That(said, Is.True,
                    $"the rail at «Listo» says {sink.LastTools}, not Esencial's {esencial} (refused off the view's thread: {sink.Refused})");
            });
        }
    });

    /// <summary>ARR2's P7, on the view's thread: the profile the card's start takes is told while the mind still reads.</summary>
    [Test]
    public Task OnTheFirstColdStartTheRailSaysTheCardsProfileBeforeTheMindIsReady() => ViewThread.RunAsync(async (view, sink) =>
    {
        using var fake = new FakeMind();
        fake.Script(ShortCardTakesEsencial());
        var viewModel = new MainWindowViewModel { Sound = static _ => { } };
        var telemetry = new FieldTelemetrySampler(static () => null);
        await using (viewModel)
        await using (telemetry)
        await using (var channel = new FieldProductChannel(viewModel, sink, telemetry, CancellationToken.None))
        {
            sink.MindReady = () => viewModel.IsMindReady;
            Connect(channel, sink);

            await ViewModelHarness.StartMindAsync(viewModel);
            int esencial = Esencial(viewModel);

            Assert.That(sink.Tools.Select(static t => t.Tools), Has.None.EqualTo(ProductCatalog.ToolDescriptors.Count), "no 195 on the way");
            Assert.That(sink.Tools.Any(t => t.Tools == esencial && !t.MindReady), Is.True,
                $"told before «Listo»: {string.Join(", ", sink.Tools.Select(static t => $"{t.Tools}{(t.MindReady ? " (ready)" : "")}"))}; refused off the view's thread: {sink.Refused}");
        }
    });

    // The view's socket opens: it is sent the current state (FieldUiBridge.OpenSocket), on its thread.
    private static void Connect(FieldProductChannel channel, ViewSink sink)
    {
        foreach (JsonObject bootstrap in channel.CreateSocketBootstrap())
        {
            _ = sink.Publish(bootstrap);
        }
    }

    /// <summary>What WebView2 takes: only what is posted on the view's own thread.</summary>
    private sealed class ViewSink(ViewThread view) : IFieldEventSink
    {
        private readonly List<(int Tools, bool MindReady)> _tools = [];
        private int _refused;

        internal Func<bool> MindReady { get; set; } = static () => false;

        internal int Refused => Volatile.Read(ref _refused);

        internal int? LastTools
        {
            get
            {
                lock (_tools)
                {
                    return _tools.Count > 0 ? _tools[^1].Tools : null;
                }
            }
        }

        internal IReadOnlyList<(int Tools, bool MindReady)> Tools
        {
            get
            {
                lock (_tools)
                {
                    return [.. _tools];
                }
            }
        }

        public bool Publish(JsonObject eventData)
        {
            if (!view.IsCurrent)
            {
                Interlocked.Increment(ref _refused);
                return false;
            }

            if ((string?)eventData["type"] == "surfaces" && (int?)eventData["tools"] is { } tools)
            {
                lock (_tools)
                {
                    _tools.Add((tools, MindReady()));
                }
            }

            return true;
        }
    }

    /// <summary>The view's thread: one thread that runs what is posted to it, in order, as the WPF dispatcher does.</summary>
    private sealed class ViewThread : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = [];
        private readonly Thread _thread;

        private ViewThread()
        {
            _thread = new Thread(Pump) { IsBackground = true, Name = "view" };
            _thread.Start();
        }

        internal bool IsCurrent => Thread.CurrentThread == _thread;

        internal static async Task RunAsync(Func<ViewThread, ViewSink, Task> body)
        {
            using var view = new ViewThread();
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            view.Post(_ => _ = RunOn(view, body, done), null);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
        }

        private static async Task RunOn(ViewThread view, Func<ViewThread, ViewSink, Task> body, TaskCompletionSource done)
        {
            try
            {
                await body(view, new ViewSink(view));
                done.SetResult();
            }
            catch (Exception exception)
            {
                done.SetException(exception);
            }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                _ = _queue.TryAdd((d, state));
            }
            catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
            {
                // posted once the test ended (the mind's last lines, a closing view model): nobody looks any more
            }
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            if (IsCurrent)
            {
                d(state);
                return;
            }

            using var ran = new ManualResetEventSlim();
            Post(s => { try { d(s); } finally { ran.Set(); } }, state);
            ran.Wait(TimeSpan.FromSeconds(30));
        }

        public override SynchronizationContext CreateCopy() => this;

        public void Dispose()
        {
            _queue.CompleteAdding();
            _ = _thread.Join(TimeSpan.FromSeconds(5));
            _queue.Dispose();
        }

        private void Pump()
        {
            SetSynchronizationContext(this);
            foreach ((SendOrPostCallback callback, object? state) in _queue.GetConsumingEnumerable())
            {
                callback(state);
            }
        }
    }
}
