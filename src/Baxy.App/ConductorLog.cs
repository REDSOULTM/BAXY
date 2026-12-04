using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace Baxy.App;

/// <summary>
/// The conductor's events (<see cref="ProductConductorHost"/>): each one a JSON line on the console the bench reads and,
/// with a capture folder, in its <c>events.jsonl</c>, stamped with the time since the run started. It follows the
/// product's view model (<see cref="Follow"/>): each line BAXY published, each call the model made, the notice of a silent
/// turn, and when the voice started and stopped.
/// <para>
/// B1510 (1.5.10 installed on the 1650, 03-12-2026): the capture was closed before the product was put away, and the end of
/// the voice that putting it away brings wrote to the closed file: «conductor_failed», exit 1 after a completed turn, on
/// the update and on the clean install alike. The log now outlives the product (RunAsync), and once disposed it no longer
/// follows it.
/// </para>
/// </summary>
internal sealed class ConductorLog : IDisposable
{
    private readonly TextWriter _console;
    private readonly StreamWriter? _capture;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<Action> _unfollow = [];
    private readonly object _gate = new();
    private bool _closed;

    internal ConductorLog(TextWriter console, string? captureDirectory)
    {
        ArgumentNullException.ThrowIfNull(console);
        _console = console;
        if (!string.IsNullOrWhiteSpace(captureDirectory))
        {
            Directory.CreateDirectory(captureDirectory);
            _capture = new StreamWriter(Path.Combine(captureDirectory, "events.jsonl"), append: false,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = true };
        }
    }

    internal long ElapsedMs => _clock.ElapsedMilliseconds;

    /// <summary>When the current turn (or beat) started, on the log's clock.</summary>
    internal long TurnStartedMs { get; private set; }

    /// <summary>Which utterance the voice says (the notice, or the last line BAXY published). Renew al máximo: the voice
    /// says which utterance is the notice (VoiceSounded); the order of the notice's acceptance and the voice's start did
    /// not.</summary>
    internal ConductorUtterances Utterances { get; } = new();

    internal void TurnStarted()
    {
        TurnStartedMs = ElapsedMs;
        Utterances.TurnStarted();
    }

    internal void Emit(JsonObject entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            entry["t_ms"] = _clock.ElapsedMilliseconds;
            string line = entry.ToJsonString();
            _console.WriteLine(line);
            _capture?.WriteLine(line);
        }
    }

    /// <summary>Writes what <paramref name="viewModel"/> does from now until this log is disposed.</summary>
    internal void Follow(MainWindowViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        void Message(ConversationMessage message)
        {
            if (!message.IsUser)
            {
                Utterances.Published(message.Body);
            }

            Emit(new JsonObject
            {
                ["type"] = "message",
                ["speaker"] = message.IsUser ? "person" : "baxy",
                ["route"] = message.Route,
                ["body"] = message.Body,
                ["since_turn_ms"] = ElapsedMs - TurnStartedMs,
            });
        }

        void Notice(string notice) => Emit(new JsonObject
        {
            ["type"] = "notice.queued",
            ["text"] = notice,
            ["since_turn_ms"] = ElapsedMs - TurnStartedMs,
        });

        void Step(NativeTurnStep step) => Emit(new JsonObject
        {
            ["type"] = "step",
            ["operation"] = step.Operation,
            ["arguments"] = step.Arguments.DeepClone(),
            ["status"] = step.Status,
            ["verified"] = step.Verified,
            ["error"] = step.ErrorCode,
            ["elapsed_ms"] = step.ElapsedMs,
            ["since_turn_ms"] = ElapsedMs - TurnStartedMs,
            // What the model read back: the benches audit every claim against it and the journal.
            ["observation"] = step.Observation,
        });

        // Each utterance's start (its first sound, with the line it says: the notice, or the last one BAXY published)
        // and its end.
        void Sounded(string? notice)
        {
            long since = ElapsedMs - TurnStartedMs;
            (string text, bool isNotice) = Utterances.Sounded(since, notice);
            Emit(new JsonObject
            {
                ["type"] = "speech.start",
                ["text"] = text,
                ["notice"] = isNotice,
                ["since_turn_ms"] = since,
            });
        }

        void Changed(object? sender, PropertyChangedEventArgs change)
        {
            if (change.PropertyName != nameof(MainWindowViewModel.IsVoiceSpeaking) || viewModel.IsVoiceSpeaking)
            {
                return;
            }

            Emit(new JsonObject
            {
                ["type"] = "speech.end",
                ["text"] = Utterances.Current.Text,
                ["notice"] = Utterances.Current.Notice,
                ["since_turn_ms"] = ElapsedMs - TurnStartedMs,
            });
        }

        viewModel.MessageAdded += Message;
        viewModel.NoticeQueued += Notice;
        viewModel.StepCompleted += Step;
        viewModel.VoiceSounded += Sounded;
        viewModel.PropertyChanged += Changed;
        lock (_gate)
        {
            _unfollow.Add(() =>
            {
                viewModel.MessageAdded -= Message;
                viewModel.NoticeQueued -= Notice;
                viewModel.StepCompleted -= Step;
                viewModel.VoiceSounded -= Sounded;
                viewModel.PropertyChanged -= Changed;
            });
        }
    }

    public void Dispose()
    {
        Action[] unfollow;
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            unfollow = [.. _unfollow];
            _unfollow.Clear();
            _capture?.Dispose();
        }

        foreach (Action stop in unfollow)
        {
            stop();
        }
    }
}
