using System.Globalization;
using System.Text;
using System.Text.Json;
using Baxy.Providers.Windows.Audio;
using Baxy.Providers.Windows.Infrastructure;
using Windows.Media.Control;

namespace Baxy.Providers.Windows.External;

internal sealed class WindowsMediaSessionAdapter : IExternalOperationAdapter
{
    private const int SmtcPostreadPollIntervals = 7;
    private const int SmtcControlPostreadPollIntervals = 40;
    // TEC1 (camino A): a short margin (≈0,8 s at 50 ms) for a player to take the media key media.control delivered when
    // it had no session, and publish one. None after it is the honest «not confirmed»; a playing one «it plays now».
    private const int SmtcMediaKeyPollIntervals = 16;
    private static readonly TimeSpan SmtcPostreadPollInterval =
        TimeSpan.FromMilliseconds(50);
    // TEC5 (LIMITES fila 2): after the media key's session poll (16 × 50 ms), the mixer is read up to this many times, this
    // far apart, until what sounds differs from what sounded before the key: the waits add up to 1,8 s, and each read takes
    // its own time on top (on the notebook of 29-11, 10-160 ms with nothing playing; with a session playing, 150 ms more:
    // its four peak reads), so the last read ends ≈ 2-2,5 s after the key. A player that takes longer than that to sound is
    // read as «nothing sounds after the key».
    internal const int MediaKeyMixerAfterReads = 3;
    internal static readonly TimeSpan MediaKeyMixerAfterInterval = TimeSpan.FromMilliseconds(500);
    // Renew al máximo (6.1): media.status names the other sessions too, few and with short titles (the model reads
    // every token of the receipt).
    private const int StatusOtherSessionsLimit = 3;
    private const int StatusOtherTitleLimit = 60;
    private readonly Func<TimeSpan, CancellationToken, ValueTask> _delay;
    private readonly MediaSessionAccess _sessions;
    // TEC1 (camino A): the seam that delivers a media key when media.control has no session — the same SendInput every
    // key uses (a fake in tests). media.control is still catalog, kernel and provider; only its no-session branch now
    // reaches the keyboard, so no description or schema changes.
    private readonly IDesktopKeyboard _keyboard;

    /// <summary>Revisión nb-q-apps2: Windows' media session manager as the adapter asks for it (a fake in tests).</summary>
    internal Func<CancellationToken, Task<GlobalSystemMediaTransportControlsSessionManager>> RequestManager { get; init; } =
        static token => GlobalSystemMediaTransportControlsSessionManager.RequestAsync().Bounded(token);

    /// <summary>
    /// TEC3: Windows' current media session and all of them, as the manager gives them; null asks
    /// <see cref="RequestManager"/>. A seam for the provider's chain tests, which need «Windows has no media session»
    /// without the system's manager (a session cannot be faked, an empty list can).
    /// </summary>
    internal Func<CancellationToken, Task<(GlobalSystemMediaTransportControlsSession? Current,
        IReadOnlyList<GlobalSystemMediaTransportControlsSession> All)>>? RequestSessions { get; init; }

    private async Task<(GlobalSystemMediaTransportControlsSession? Current,
        IReadOnlyList<GlobalSystemMediaTransportControlsSession> All)> SessionsOfWindowsAsync(
        CancellationToken cancellationToken)
    {
        if (RequestSessions is { } requested)
        {
            return await requested(cancellationToken).ConfigureAwait(false);
        }

        GlobalSystemMediaTransportControlsSessionManager manager =
            await RequestManager(cancellationToken).ConfigureAwait(false);
        return (manager.GetCurrentSession(), manager.GetSessions());
    }

    internal WindowsMediaSessionAdapter(
        Func<TimeSpan, CancellationToken, ValueTask>? delay = null,
        MediaSessionAccess? sessions = null,
        IDesktopKeyboard? keyboard = null)
    {
        _delay = delay ?? DefaultDelayAsync;
        _sessions = sessions ?? MediaSessionAccess.System;
        _keyboard = keyboard ?? new WindowsDesktopKeyboard();
    }

    /// <summary>
    /// The system media sessions as BAXY's own-playback bookkeeping reads and pauses them (ronda 19). The product reads
    /// Windows' sessions; tests give a fake.
    /// </summary>
    internal sealed record MediaSessionAccess(
        Func<ValueTask<IReadOnlyList<(string Source, string Title, bool Playing)>>> Snapshot,
        Func<string, string, ValueTask> Pause,
        Func<string, string, ValueTask> Resume)
    {
        internal static MediaSessionAccess System { get; } =
            new(SnapshotAsync, PauseSystemSessionAsync, ResumeSystemSessionAsync)
            {
                CompleteSnapshot = CompleteSnapshotAsync,
                Sounding = WindowsCoreAudioPlatform.SoundingApplicationPrograms,
            };

        // The complete read (MediaSessionCalls.ReadCompleteAsync), or null; a fake without it uses Snapshot.
        internal Func<ValueTask<IReadOnlyList<(string Source, string Title, bool Playing)>?>>? CompleteSnapshot { get; init; }

        // MSES1 (LIMITES fila 1): the applications whose audio session on the default output sounds now, as Core Audio
        // reads them (WindowsCoreAudioPlatform.SoundingApplicationPrograms); null in a fake: nothing is read.
        internal Func<IReadOnlyList<AudioSessionProgram>>? Sounding { get; init; }
    }

    /// <summary>
    /// TEC5: how long one read of the mixer around the media key may take; one that has not come back by then is «not
    /// read» (never «nothing sounds») and the key's receipt goes on without it. A setting for tests.
    /// </summary>
    internal TimeSpan MixerReadLimit { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The system media sessions now, as this adapter reads them.</summary>
    internal ValueTask<IReadOnlyList<(string Source, string Title, bool Playing)>> SessionsAsync() =>
        _sessions.Snapshot();

    /// <summary>Ronda final 11 (regla 3): the sessions as a «before» that tells an old session from a new one: the
    /// complete read, or null when a session or the service did not answer (nothing is then remembered as BAXY's).
    /// </summary>
    internal async ValueTask<IReadOnlyList<(string Source, string Title, bool Playing)>?> CompleteSessionsAsync() =>
        _sessions.CompleteSnapshot is { } complete
            ? await complete().ConfigureAwait(false)
            : await _sessions.Snapshot().ConfigureAwait(false);

    // Where a track is now: a playing one's reported Position plus the time since Windows took it.
    private static TimeSpan PositionNow(GlobalSystemMediaTransportControlsSessionTimelineProperties timeline, bool playing)
    {
        if (!playing || timeline.LastUpdatedTime == default)
            return timeline.Position;
        TimeSpan since = DateTimeOffset.Now - timeline.LastUpdatedTime;
        TimeSpan now = timeline.Position + (since > TimeSpan.Zero ? since : TimeSpan.Zero);
        return now > timeline.EndTime ? timeline.EndTime : now;
    }

    public bool CanHandle(string operation) =>
        operation is "media.control" or "media.seek.relative" or "media.play.exact" or "media.status";

    private string? _assistantSource;

    /// <summary>The media session of the last playback BAXY verified (its SMTC source).</summary>
    internal void RememberAssistantPlayback(string sourceAppUserModelId) =>
        Volatile.Write(ref _assistantSource, sourceAppUserModelId);

    private (string Source, string Title, string Operation)? _assistantPlaying;

    private readonly object _assistantGate = new();

    /// <summary>
    /// The media session of the last playback BAXY started, the title it was playing then and the operation that
    /// started it. Without a title nothing is remembered for pausing: a session BAXY cannot tell from a later one of
    /// the person's is never paused. The source alone still answers unnamed media requests, as before.
    /// </summary>
    internal void RememberAssistantPlayback(string sourceAppUserModelId, string? title, string operation)
    {
        Volatile.Write(ref _assistantSource, sourceAppUserModelId);
        lock (_assistantGate)
        {
            _assistantPlaying = string.IsNullOrWhiteSpace(title) ? null : (sourceAppUserModelId, title, operation);
        }
    }

    /// <summary>
    /// The way a play operation plays: the desktop music client (an exact or searched track) or the person's browser
    /// (a video, a streaming title).
    /// </summary>
    internal static string PlaybackWay(string operation) =>
        operation is "media.play.exact" or "media.play.query" ? "client" : "browser";

    /// <summary>
    /// Ronda 19 (t2-c01 T2 «no mejor en youtube…» right after BAXY put music on in the desktop client, which kept
    /// playing): a new playback that does not replace it first pauses the session BAXY itself left playing.
    /// Only that session (the same source still playing the same title BAXY left playing) and only while it plays.
    /// Revisión 2: a session of the person's is never touched, not even in the app BAXY used (the person's own stream
    /// in the browser after BAXY's video ended, a song the person put on by hand in the client), and a new track in
    /// the desktop client replaces its own there. Uso real 2026-11-02 (stop it, play another): a new page in the
    /// browser replaces nothing (it opens in another tab, and the browser then shows only the newest media session, so
    /// the old one can no longer be stopped): BAXY's own playback there is paused too.
    /// </summary>
    internal static (string Source, string Title)? AssistantSessionToPause(
        IReadOnlyList<(string Source, string Title, bool Playing)> sessions,
        (string Source, string Title, string Operation)? assistant,
        string newOperation)
    {
        if (assistant is not { } own || string.IsNullOrEmpty(own.Source) || string.IsNullOrWhiteSpace(own.Title)
            || (PlaybackWay(own.Operation) == "client" && PlaybackWay(newOperation) == "client"))
        {
            return null;
        }

        return sessions.Any(session => session.Playing
                && string.Equals(session.Source, own.Source, StringComparison.Ordinal)
                && string.Equals(session.Title, own.Title, StringComparison.Ordinal))
            ? (own.Source, own.Title)
            : null;
    }

    /// <summary>
    /// The session a playback BAXY started when its receipt does not name one: a session playing now whose source and
    /// title were not playing before the operation. Null when none or more than one source did.
    /// </summary>
    internal static string? NewlyPlayingSource(
        IReadOnlyList<(string Source, string Title, bool Playing)> before,
        IReadOnlyList<(string Source, string Title, bool Playing)> after)
    {
        string[] started = Started(before, after, source: null)
            .Select(session => session.Source)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return started.Length == 1 ? started[0] : null;
    }

    /// <summary>
    /// The title a playback BAXY started plays in <paramref name="source"/>: the one title of that source that started
    /// playing during the operation. Null when none or more than one did (nothing is then remembered for pausing).
    /// </summary>
    internal static string? NewlyPlayingTitle(
        IReadOnlyList<(string Source, string Title, bool Playing)> before,
        IReadOnlyList<(string Source, string Title, bool Playing)> after,
        string source)
    {
        string[] titles = Started(before, after, source)
            .Select(session => session.Title)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return titles.Length == 1 ? titles[0] : null;
    }

    private static IEnumerable<(string Source, string Title, bool Playing)> Started(
        IReadOnlyList<(string Source, string Title, bool Playing)> before,
        IReadOnlyList<(string Source, string Title, bool Playing)> after,
        string? source) =>
        after.Where(session => session.Playing
            && (source is null || string.Equals(session.Source, source, StringComparison.Ordinal))
            && !before.Any(earlier => earlier.Playing
                && string.Equals(earlier.Source, session.Source, StringComparison.Ordinal)
                && string.Equals(earlier.Title, session.Title, StringComparison.Ordinal)));

    /// <summary>The system media sessions now, read whole, or null when a session or the service did not answer.</summary>
    internal static async ValueTask<IReadOnlyList<(string Source, string Title, bool Playing)>?> CompleteSnapshotAsync() =>
        (await MediaSessionCalls.ReadCompleteAsync().ConfigureAwait(false))?
            .Select(session => (session.SourceAppUserModelId, session.Title, session.PlaybackStatus == "playing"))
            .ToArray();

    /// <summary>The system media sessions now: source, title and whether each plays. Empty when unreadable.</summary>
    internal static async ValueTask<IReadOnlyList<(string Source, string Title, bool Playing)>> SnapshotAsync() =>
        (await MediaSessionCalls.ReadAsync().ConfigureAwait(false))
            .Select(session => (session.SourceAppUserModelId, session.Title, session.PlaybackStatus == "playing"))
            .ToArray();

    /// <summary>
    /// Pauses the session BAXY left playing when <paramref name="newOperation"/> does not replace it, and says
    /// which one it paused (null when none: nothing remembered, the person's, or no longer playing). Revisión 2: the
    /// caller resumes it when the new playback fails before its effect, so a failure never silences the music.
    /// </summary>
    internal async ValueTask<(string Source, string Title)?> PauseAssistantPlaybackBeforeAsync(string newOperation)
    {
        (string Source, string Title, string Operation)? own;
        lock (_assistantGate)
        {
            own = _assistantPlaying;
        }
        if (own is null)
        {
            return null;
        }

        try
        {
            (string Source, string Title)? pause = AssistantSessionToPause(
                await _sessions.Snapshot().ConfigureAwait(false), own, newOperation);
            if (pause is { } session)
            {
                await _sessions.Pause(session.Source, session.Title).ConfigureAwait(false);
                return session;
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Nothing paused is the state before: the new playback goes on.
        }

        return null;
    }

    /// <summary>
    /// Resumes a session this adapter paused for a playback that then failed before its effect, and says whether the
    /// session reads playing again. False when it could not be resumed or read.
    /// </summary>
    internal async ValueTask<bool> ResumeAssistantPlaybackAsync((string Source, string Title) paused)
    {
        try
        {
            await _sessions.Resume(paused.Source, paused.Title).ConfigureAwait(false);
            for (int attempt = 0; attempt < SmtcControlPostreadPollIntervals; attempt++)
            {
                IReadOnlyList<(string Source, string Title, bool Playing)> sessions =
                    await _sessions.Snapshot().ConfigureAwait(false);
                if (sessions.Any(session => session.Playing
                        && string.Equals(session.Source, paused.Source, StringComparison.Ordinal)
                        && string.Equals(session.Title, paused.Title, StringComparison.Ordinal)))
                {
                    return true;
                }

                await _delay(SmtcPostreadPollInterval, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Unread is unverified.
        }

        return false;
    }

    private static async ValueTask PauseSystemSessionAsync(string source, string title) =>
        _ = await MediaSessionCalls.ControlAsync(source, title, pause: true).ConfigureAwait(false);

    private static async ValueTask ResumeSystemSessionAsync(string source, string title) =>
        _ = await MediaSessionCalls.ControlAsync(source, title, pause: false).ConfigureAwait(false);

    /// <summary>
    /// The session an unnamed media request means when BAXY played something itself: that session while it plays, or
    /// while it is paused and nothing else plays (so «sigue» resumes it). Otherwise null: Windows' current session.
    /// </summary>
    internal static string? PreferAssistantSession(
        IReadOnlyList<(string Source, bool Playing, bool Paused)> sessions,
        string? assistantSource)
    {
        if (string.IsNullOrEmpty(assistantSource))
            return null;
        (string Source, bool Playing, bool Paused)? own = sessions
            .Where(candidate => string.Equals(candidate.Source, assistantSource, StringComparison.Ordinal))
            .Select(candidate => ((string, bool, bool)?)candidate)
            .FirstOrDefault();
        if (own is null)
            return null;
        bool otherPlaying = sessions.Any(candidate =>
            candidate.Playing && !string.Equals(candidate.Source, assistantSource, StringComparison.Ordinal));
        return own.Value.Playing || (own.Value.Paused && !otherPlaying) ? own.Value.Source : null;
    }

    /// <summary>
    /// Renew al máximo (R6.1): the session an unnamed media.control acts on instead of Windows' current one: when the
    /// current one does not play and exactly one session does, a pause, stop, skip or toggle means that one («pausa la
    /// música» with a paused session in front and the person's music playing). Null: the current one, as before.
    /// </summary>
    internal static int? PlayingInsteadOfCurrent(bool currentPlays, IReadOnlyList<bool> playing, string? action)
    {
        if (currentPlays || action is not ("pause" or "stop" or "next" or "previous" or "toggle"))
            return null;
        int[] playingNow = Enumerable.Range(0, playing.Count).Where(index => playing[index]).ToArray();
        return playingNow.Length == 1 ? playingNow[0] : null;
    }

    /// <summary>
    /// The session an unnamed <paramref name="operation"/> reaches instead of the current one, or null. Renew al máximo
    /// (auditoría de flujos): media.status reads «what is playing now», so with the current one not playing and exactly
    /// one session playing it reports that one (the current one then among otherSessions).
    /// </summary>
    internal static int? PlayingInsteadOfCurrent(
        bool currentPlays, IReadOnlyList<bool> playing, string operation, string? action) => operation switch
        {
            "media.control" => PlayingInsteadOfCurrent(currentPlays, playing, action),
            "media.status" => PlayingInsteadOfCurrent(currentPlays, playing, "pause"),
            _ => null,
        };

    /// <summary>
    /// The session that answers instead of a closed one (owner's test 2026-09-21: Edge kept a Closed session in front of
    /// the tab that played): a session of the same application that is not closed. MED3 (grupo 10: «no hay sesión de
    /// reproducción» with a tab playing; the current session was a closed one of another application): for an unnamed
    /// request, else the open session that plays. I163 (RVT13 aviso 1): another application's paused player answers
    /// only a «play» (<paramref name="firstOpenWillDo"/>): a pause, stop, toggle, skip or status with nothing playing
    /// goes on down the chain (a tab that plays without a session), as before. A session the model named
    /// (<paramref name="named"/>) is never replaced by another application's. Null: no open session to answer.
    /// </summary>
    internal static int? OpenInsteadOfClosed(
        IReadOnlyList<(string Source, bool Closed, bool Playing)> sessions, string closedSource, bool named,
        bool firstOpenWillDo = false)
    {
        int[] open = Enumerable.Range(0, sessions.Count).Where(index => !sessions[index].Closed).ToArray();
        int[] sameApplication = open
            .Where(index => sessions[index].Source.Contains(closedSource, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (sameApplication.Length > 0)
            return sameApplication[0];
        if (named || open.Length == 0)
            return null;
        int[] playing = open.Where(index => sessions[index].Playing).ToArray();
        if (playing.Length > 0)
            return playing[0];
        return firstOpenWillDo ? open[0] : null;
    }

    /// <summary>
    /// The desktop music client's session media.play.exact checks (the operation plays on that client by its schema):
    /// the index of one whose source names it, or null. Renew al máximo (R6.5): with several, the one playing, else
    /// the first (its title and play are read back on it); two used to throw and read as smtc_session_access_failed.
    /// </summary>
    internal static int? ClientSession(IReadOnlyList<(string Source, bool Playing)> sessions)
    {
        int[] client = Enumerable.Range(0, sessions.Count)
            .Where(index => sessions[index].Source.Contains("spotify", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return client.Length == 0 ? null : client.FirstOrDefault(index => sessions[index].Playing, client[0]);
    }

    public async ValueTask<ExternalCapabilityReceipt> InvokeAsync(
        string operation,
        JsonElement arguments,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        GlobalSystemMediaTransportControlsSession? session;
        IReadOnlyList<GlobalSystemMediaTransportControlsSession> others = [];
        string? insteadOfCurrent = null;
        bool namedSource = false;
        // MSES1 (LIMITES fila 1): how many sessions Windows lists that are not closed; with none, nothing on this PC
        // publishes media controls Windows can reach.
        int openSessions = 0;
        try
        {
            (GlobalSystemMediaTransportControlsSession? current,
                IReadOnlyList<GlobalSystemMediaTransportControlsSession> sessions) =
                await SessionsOfWindowsAsync(cancellationToken).ConfigureAwait(false);
            if (operation is "media.status" or "media.control" or "media.seek.relative")
            {
                session = current;
                openSessions = sessions.Count(candidate => candidate.GetPlaybackInfo().PlaybackStatus
                    != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed);
                if (session is null)
                {
                    foreach (GlobalSystemMediaTransportControlsSession candidate in sessions)
                    {
                        if (candidate.GetPlaybackInfo().PlaybackStatus
                            == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                        {
                            session = candidate;
                            break;
                        }
                    }
                }
                session ??= sessions.Count > 0 ? sessions[0] : null;
                // Owner's live check 2026-10-06: Spotify kept playing while BAXY played a YouTube video in Opera
                // GX, Windows still named Spotify as the current session, and «para la música» paused Spotify.
                // What BAXY itself just played answers an unnamed media request while it is the one playing.
                string? preferred = PreferAssistantSession(
                    sessions.Select(candidate => (candidate.SourceAppUserModelId,
                        candidate.GetPlaybackInfo().PlaybackStatus
                            == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                        candidate.GetPlaybackInfo().PlaybackStatus
                            == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused)).ToArray(),
                    Volatile.Read(ref _assistantSource));
                if (preferred is not null)
                {
                    session = sessions.First(candidate =>
                        string.Equals(candidate.SourceAppUserModelId, preferred, StringComparison.Ordinal));
                }
                if (arguments.TryGetProperty("sourceApp", out JsonElement sourceAppValue)
                    && sourceAppValue.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(sourceAppValue.GetString()))
                {
                    // The session the model named by the id media.status gave, compared whole (BAXY Renew audit
                    // 2026-10-15: a part of it anywhere in the id).
                    string requestedSource = sourceAppValue.GetString()!;
                    namedSource = true;
                    session = sessions.FirstOrDefault(candidate => string.Equals(
                        candidate.SourceAppUserModelId, requestedSource, StringComparison.OrdinalIgnoreCase));
                }
                // Owner's test 2026-09-21 (turn 148, a request to stop the song right after a
                // YouTube playback): Edge kept a session whose status was Closed, so
                // «stop» was verified against nothing and the final said nothing was
                // playing. A closed session is not a player: it stands aside so the
                // tab that actually plays answers.
                if (session is not null
                    && session.GetPlaybackInfo().PlaybackStatus
                        == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed)
                {
                    session = OpenInsteadOfClosed(
                        sessions.Select(candidate => (candidate.SourceAppUserModelId,
                            candidate.GetPlaybackInfo().PlaybackStatus
                                == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed,
                            candidate.GetPlaybackInfo().PlaybackStatus
                                == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)).ToArray(),
                        session.SourceAppUserModelId,
                        namedSource,
                        firstOpenWillDo: operation == "media.control"
                            && arguments.ValueKind == JsonValueKind.Object
                            && arguments.TryGetProperty("action", out JsonElement playAction)
                            && playAction.ValueKind == JsonValueKind.String
                            && playAction.GetString() == "play") is int open ? sessions[open] : null;
                }
                if (session is not null
                    && !namedSource
                    && PlayingInsteadOfCurrent(
                        session.GetPlaybackInfo().PlaybackStatus
                            == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                        sessions.Select(candidate => candidate.GetPlaybackInfo().PlaybackStatus
                            == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing).ToArray(),
                        operation,
                        arguments.ValueKind == JsonValueKind.Object
                            && arguments.TryGetProperty("action", out JsonElement action)
                            && action.ValueKind == JsonValueKind.String ? action.GetString() : null) is int playing)
                {
                    insteadOfCurrent = session.SourceAppUserModelId;
                    session = sessions[playing];
                }
                if (operation == "media.status" && session is not null)
                {
                    // Renew al máximo (6.1): every session but the one reported (by reference, else its first of
                    // that source, as the current one may come back as another wrapper of the same session).
                    GlobalSystemMediaTransportControlsSession reported = session;
                    GlobalSystemMediaTransportControlsSession? self =
                        sessions.FirstOrDefault(candidate => ReferenceEquals(candidate, reported))
                        ?? sessions.FirstOrDefault(candidate => string.Equals(
                            candidate.SourceAppUserModelId, reported.SourceAppUserModelId, StringComparison.Ordinal));
                    others = sessions.Where(candidate => !ReferenceEquals(candidate, self)).ToArray();
                }
            }
            else
            {
                session = ClientSession(sessions.Select(item => (item.SourceAppUserModelId,
                        item.GetPlaybackInfo().PlaybackStatus
                            == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)).ToArray())
                    is int client ? sessions[client] : null;
            }
        }
        // Revisión nb-q-apps2: the turn's cancel is the caller's, never a session that could not be read (which sends
        // the request on to the next adapter).
        catch (Exception exception) when (!(exception is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            return ExternalJson.Failure(operation, "smtc_session_access_failed");
        }

        if (session is null)
        {
            // TEC3 (RVT1 T1): no media key here. BAXY's own browser tab, next in the provider's chain, may play where
            // Windows publishes no session; the key is the chain's last resort (WindowsExternalCapabilityProvider).
            // MSES1: the failure itself says what sounds without media controls (read only when Windows lists no open
            // session and no source was named); the provider decides afterwards whether the key replaces it (PINT2 A-1).
            return operation is "media.status" or "media.control" or "media.seek.relative"
                ? NoSession(operation, openSessions == 0 && !namedSource
                    ? await SoundingNowAsync(cancellationToken).ConfigureAwait(false)
                    : null)
                : ExternalJson.Failure(operation, "spotify_smtc_session_not_found");
        }

        return operation switch
        {
            "media.play.exact" => await PlayExactCurrentAsync(
                operation, arguments, session, cancellationToken).ConfigureAwait(false),
            "media.status" => await StatusAsync(
                operation, session, others, cancellationToken).ConfigureAwait(false),
            "media.seek.relative" => await SeekRelativeAsync(
                operation, arguments, session, cancellationToken).ConfigureAwait(false),
            _ => await ControlAsync(
                operation, arguments, session, insteadOfCurrent, cancellationToken).ConfigureAwait(false),
        };
    }

    // VK_MEDIA_PLAY_PAUSE 0xB3 (learn.microsoft.com/windows/win32/inputdev/virtual-key-codes, leído 16-11-2026): Windows
    // hands it to whatever takes it, with or without a media session.
    private const ushort VkMediaPlayPause = 0xB3;

    // TEC2 (CEN2 sobre tec1: with «keyDelivered» and a sentence, 20 of 170 answers claimed the effect — «pausado»,
    // «pasaste a la siguiente», «el reproductor la recibió»). The receipt is typed data, no sentence: what was done, that
    // no player of any kind had a media session, that the effect was not checked and the player that took the key is
    // unknown. effectReadBack false makes the Kernel say «enviado sin verificar» (not «completado y verificado»), the
    // program's own words for a delivered act nothing read back. Measured against two other typed forms on the 1650: a
    // receipt without «done» (only «sentTo»/«playerSessions: none») read as «no hay nada, no se pudo» — denying the key.
    internal const string MediaKeyDone = "media key sent to Windows";

    /// <summary>
    /// TEC1 (camino A): the keyboard's media key (its name and virtual-key code) that asks what the
    /// <paramref name="arguments"/>' <c>action</c> asks, for a media.control that names no other player (a key cannot
    /// choose one); null when it names a player, has no key-mappable action, or is not an object. No description or
    /// schema carries this: the model reaches it only through media.control, so the prefix does not change.
    /// The criterion for each action: can its key produce the opposite of what was asked? TEC2: «pause» gets no key —
    /// with no session there is nothing to pause, and the only key for it alternates: it could start music. TEC3 (RVT1
    /// T6): nor «play», by the same criterion — that alternating key reaches players that take media keys without
    /// publishing a session, and one of them playing would be paused by «play». «toggle» asks for the alternating key
    /// itself (whatever it does is what was asked), and it is the one key left. TEC3, by the regla de corte (what lowers
    /// a figure goes): «next» and «previous» got their keys out — measured with the 4B, the key sent with no player made
    /// the reply claim the skip («te he pasado la siguiente», 2 of 5 held-out in English; base 0) or deny the key sent
    /// («no pude pasar a la siguiente», 3 of 10 with a player named) — and «stop» too: the same kind of change of state,
    /// that nothing here can read, with no measurement that its key helps. They keep the base's honest failure.
    /// </summary>
    internal static (ushort Vk, string Key)? MediaKeyForNoSession(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object
            || (arguments.TryGetProperty("sourceApp", out JsonElement source) && source.ValueKind != JsonValueKind.Null)
            || !arguments.TryGetProperty("action", out JsonElement action) || action.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return action.GetString() == "toggle" ? (VkMediaPlayPause, "media_play_pause") : null;
    }

    /// <summary>
    /// TEC1-TEC3: a media.control that no player answered — the provider's chain ended with no media session to act on
    /// and no tab of BAXY's — is when a keyboard sends the media key (a real case of 16-11: the play key asked for with
    /// nothing playing or paused). Called only by the provider, last (RVT1 T1: before the tab, the key hid BAXY's own
    /// playback there). TEC3 (RVT1 T2-T3): the sessions are read whole first; any session of any player (playing, paused
    /// or closed: Windows' pick may have passed it by) or a read that did not answer means no key (null: the caller
    /// keeps the chain's failure). After the key the sessions are read again, each time after a wait, and the receipt
    /// states only what was read: «it started» only when a session now plays that did not before (a read success: the
    /// one key sent is the alternating one, asked as such by «toggle»); otherwise the key was sent and the effect not checked, with the read after it as it
    /// came — no session («none»), the sessions seen, or «not_read». A player a key starts is not remembered as BAXY's
    /// own: a key did not choose it. Returns null too for any operation but media.control and an action with no key.
    /// TEC5: with the aid on, the receipt also says what sounded on the default output right before the key and what
    /// sounds after it (the mixer, read as MSES1 reads it, each read bounded: a list or «not_read»).
    /// The input lease the other keys wait for (the person's pause, the window holding the front) does not apply: a media
    /// key names no window and types nothing into the one in front; Windows routes it past the front (the shell, the
    /// player that registered for it), so it cannot land in what the person is writing nor split their keys.
    /// </summary>
    internal async ValueTask<ExternalCapabilityReceipt?> TryMediaKeyNoSessionAsync(
        string operation, JsonElement arguments, CancellationToken cancellationToken)
    {
        if (operation != "media.control" || MediaKeyForNoSession(arguments) is not { } mediaKey)
        {
            return null;
        }

        IReadOnlyList<(string Source, string Title, bool Playing)>? before =
            await WholeSessionsOrNullAsync().ConfigureAwait(false);
        if (before is not { Count: 0 })
        {
            return null;
        }

        // TEC5: what sounds on the default output right before the key (bounded; null = not read), with the aid on. It
        // is read whatever follows (a player that starts leaves the receipt without the mixer): it cannot be read after
        // the key, and costs up to MixerReadLimit (RVW15 7).
        bool mixer = ModelAids.On(ModelAids.MediaSoundWithoutSession);
        (IReadOnlyList<AudioSessionProgram>? soundBefore, bool mixerHung) =
            mixer ? await SoundingBoundedAsync(cancellationToken).ConfigureAwait(false) : (null, false);

        uint accepted = _keyboard.PressChord([mediaKey.Vk], () => !cancellationToken.IsCancellationRequested);
        if (accepted == 0)
        {
            // The key reached nothing (cancelled before its first event): honest, and not a session failure.
            return ExternalJson.Failure(operation, "media_key_not_delivered");
        }

        IReadOnlyList<(string Source, string Title, bool Playing)>? after = null;
        for (int attempt = 0; attempt < SmtcMediaKeyPollIntervals; attempt++)
        {
            await _delay(SmtcPostreadPollInterval, cancellationToken).ConfigureAwait(false);
            after = await WholeSessionsOrNullAsync().ConfigureAwait(false);
            if (after is not null && after.Any(session => session.Playing))
            {
                break;
            }
        }

        (string Source, string Title, bool Playing)[] started =
            after is not null ? Started(before, after, source: null).ToArray() : [];
        if (started.Length > 0)
        {
            (string Source, string Title, bool Playing) player = started[0];
            return ExternalJson.Success(operation, ExternalJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", 1);
                writer.WriteString("done", MediaKeyDone);
                writer.WriteString("key", mediaKey.Key);
                writer.WriteString("mediaSessionsBefore", "none");
                writer.WriteString("sourceAppUserModelId", player.Source);
                writer.WriteString("title", player.Title);
                writer.WriteString("playbackStatus", "playing");
                writer.WriteString("authority", "windows_smtc");
                writer.WriteEndObject();
            }));
        }

        // TEC5: what sounds on the default output after the key, read after the session poll above (not at all when the
        // read before the key did not come back: a mixer that hangs is not asked three more times).
        IReadOnlyList<AudioSessionProgram>? soundAfter = mixer && !mixerHung
            ? await SoundAfterKeyAsync(soundBefore, cancellationToken).ConfigureAwait(false)
            : null;

        // The observed effect is the key's delivery to Windows (PressChord accepted its events), not a playback the
        // receipt does not claim: effectObserved is true so the Core's RequiresObservedEffect gate (media.control,
        // LowReversible) reads this as the honest completed fallback it is, not «no pude»; the Kernel's verification
        // reads effectReadBack false and tells the model it was sent, not verified.
        return ExternalJson.Success(operation, ExternalJson.Create(writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", 1);
            writer.WriteString("done", MediaKeyDone);
            writer.WriteString("key", mediaKey.Key);
            if (after is { Count: 0 })
            {
                // TEC2: no session of any player, read before and after the key: the model cannot credit one with it.
                writer.WriteString("mediaSessionOfAnyPlayer", "none");
            }
            else
            {
                writer.WriteString("mediaSessionsBefore", "none");
                if (after is null)
                {
                    writer.WriteString("mediaSessionsAfter", "not_read");
                }
                else
                {
                    writer.WriteStartArray("mediaSessionsAfter");
                    foreach ((string source, _, bool playing) in after)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("sourceAppUserModelId", source);
                        writer.WriteBoolean("playing", playing);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                }
            }

            if (mixer)
            {
                // TEC5 (LIMITES fila 2; TEC4N: with only the read before the key, «no sonaba nada» was told as «así que
                // no hubo cambio»): before AND after the key, each as read. The key's effect stays unchecked: what
                // sounds is the mixer's, not which player took the key.
                WriteSound(writer, "defaultOutputSoundBeforeKey", soundBefore);
                WriteSound(writer, "defaultOutputSoundAfterKey", soundAfter);
            }

            writer.WriteString("effect", "not_checked");
            writer.WriteString("playerThatTookIt", "unknown");
            writer.WriteBoolean("effectReadBack", false);
            writer.WriteEndObject();
        }), effectObserved: true);
    }

    // The sessions read whole, or null when the read did not answer (or failed): never an unread «none».
    private async ValueTask<IReadOnlyList<(string Source, string Title, bool Playing)>?> WholeSessionsOrNullAsync()
    {
        try
        {
            return await CompleteSessionsAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// TEC5: what sounds on the default output now (MSES1's mixer read), or null when it was not read: no reader, a read
    /// that threw, or one that did not come back within <see cref="MixerReadLimit"/> (left to end on its own, its failure
    /// observed: TimedOut). The turn's cancellation is the caller's. Never an empty list for a read that was not made.
    /// </summary>
    private async ValueTask<(IReadOnlyList<AudioSessionProgram>? Sound, bool TimedOut)> SoundingBoundedAsync(
        CancellationToken cancellationToken)
    {
        if (_sessions.Sounding is not { } sounding)
        {
            return (null, false);
        }

        Task<IReadOnlyList<AudioSessionProgram>> read = Task.Run(sounding, cancellationToken);
        try
        {
            return (await read.WaitAsync(MixerReadLimit, cancellationToken).ConfigureAwait(false), false);
        }
        catch (TimeoutException)
        {
            return (null, true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (null, false);
        }
        finally
        {
            if (!read.IsCompleted)
            {
                _ = read.ContinueWith(
                    static abandoned => _ = abandoned.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    /// <summary>
    /// TEC5: what sounds after the media key: read up to <see cref="MediaKeyMixerAfterReads"/> times, <see
    /// cref="MediaKeyMixerAfterInterval"/> apart, stopping at the first read that differs from <paramref name="before"/>
    /// (when «before» was not read: at the first read where something sounds). The last read is what the receipt says:
    /// null (not read) when it did not come back, even if an earlier one did — «nothing sounds after the key» only from
    /// the read made at the end of the wait. A read that does not come back, that throws or that has no reader ends the reads (null). The key was sent:
    /// the turn cancelled during these reads leaves the receipt with «not read», never without the key's receipt.
    /// </summary>
    private async ValueTask<IReadOnlyList<AudioSessionProgram>?> SoundAfterKeyAsync(
        IReadOnlyList<AudioSessionProgram>? before, CancellationToken cancellationToken)
    {
        IReadOnlyList<AudioSessionProgram>? after = null;
        try
        {
            for (int read = 0; read < MediaKeyMixerAfterReads; read++)
            {
                if (read > 0)
                {
                    await _delay(MediaKeyMixerAfterInterval, cancellationToken).ConfigureAwait(false);
                }

                (after, _) = await SoundingBoundedAsync(cancellationToken).ConfigureAwait(false);
                // RVW15 (7): a read that did not come back (SoundingBoundedAsync gives null then), that threw or that has no
                // reader (null) ends the reads: asking again may not come back either; the reads end there (the doc above).
                if (after is null
                    || (before is null ? after.Count > 0 : !SameSound(before, after)))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }

        return after;
    }

    // TEC5: the same applications sound (by process name, as the mixer names them). RVW16 I1: compared as WriteSound reads
    // them: all the ones with a process name (the receipt writes the first SoundingLimit), and «something with no name
    // sounds» only when none has one (its «not_read»).
    private static bool SameSound(IReadOnlyList<AudioSessionProgram> before, IReadOnlyList<AudioSessionProgram> after)
    {
        HashSet<string> named = Named(before);
        return named.SetEquals(Named(after)) && (named.Count > 0 || (before.Count == 0) == (after.Count == 0));
    }

    private static HashSet<string> Named(IReadOnlyList<AudioSessionProgram> sound) => new(
        sound.Select(static program => program.Process).Where(static process => !string.IsNullOrWhiteSpace(process)),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// TEC5: one of the key's mixer reads, as MSES1's failure names what sounds: the applications with a process name,
    /// once each, at most <see cref="SoundingLimit"/>, their shown name when they have one; an empty list for a read with
    /// nothing sounding; «not_read» for no read, and for a read where only something with no name to say sounded
    /// («nothing» would be false of it).
    /// </summary>
    private static void WriteSound(Utf8JsonWriter writer, string field, IReadOnlyList<AudioSessionProgram>? sound)
    {
        AudioSessionProgram[] shown = sound is null
            ? []
            : sound
                .Where(static program => !string.IsNullOrWhiteSpace(program.Process))
                .DistinctBy(static program => program.Process, StringComparer.OrdinalIgnoreCase)
                .Take(SoundingLimit)
                .ToArray();
        if (sound is null || (shown.Length == 0 && sound.Count > 0))
        {
            writer.WriteString(field, "not_read");
            return;
        }

        writer.WriteStartArray(field);
        foreach (AudioSessionProgram program in shown)
        {
            writer.WriteStartObject();
            writer.WriteString("process", program.Process);
            if (program.Name is { } name)
                writer.WriteString("name", name);
            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private async ValueTask<ExternalCapabilityReceipt> PlayExactCurrentAsync(
        string operation,
        JsonElement arguments,
        GlobalSystemMediaTransportControlsSession session,
        CancellationToken cancellationToken)
    {
        bool effectBoundaryCrossed = false;
        try
        {
            string requested = ExternalJson.RequiredString(arguments, "title");
            GlobalSystemMediaTransportControlsSessionMediaProperties properties =
                await session.TryGetMediaPropertiesAsync().Bounded(cancellationToken);
            if (!string.Equals(Fold(properties.Title), Fold(requested), StringComparison.Ordinal))
            {
                return ExternalJson.Failure(operation, "spotify_exact_selection_requires_verified_uia");
            }

            bool dispatched = false;
            GlobalSystemMediaTransportControlsSessionPlaybackStatus beforeStatus =
                session.GetPlaybackInfo().PlaybackStatus;
            if (beforeStatus
                != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
            {
                effectBoundaryCrossed = true;
                dispatched = await session.TryPlayAsync().Bounded(cancellationToken);
                if (!dispatched)
                {
                    // Ronda final 11 (regla 3): the play was sent; «false» is the app's word, not a read.
                    return ExternalJson.FailureAfterEffect(operation, "spotify_play_dispatch_rejected");
                }
            }

            GlobalSystemMediaTransportControlsSessionMediaProperties after = properties;
            GlobalSystemMediaTransportControlsSessionPlaybackStatus status =
                beforeStatus;
            bool verified = false;
            Exception? observationError = null;
            for (int attempt = 0; attempt <= SmtcPostreadPollIntervals; attempt++)
            {
                try
                {
                    after = await session.TryGetMediaPropertiesAsync().Bounded(cancellationToken);
                    status = session.GetPlaybackInfo().PlaybackStatus;
                    verified = string.Equals(
                            Fold(after.Title),
                            Fold(requested),
                            StringComparison.Ordinal)
                        && status
                            == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                    observationError = null;
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                    && exception is not TimeoutException)
                {
                    observationError = exception;
                    verified = false;
                }

                if (verified || !dispatched || attempt == SmtcPostreadPollIntervals)
                {
                    if (!verified && observationError is not null)
                    {
                        throw observationError;
                    }

                    break;
                }

                await _delay(SmtcPostreadPollInterval, cancellationToken)
                    .ConfigureAwait(false);
            }

            // The title already playing is the state asked for, reached by no press of this call.
            return verified
                ? ExternalJson.Switched(operation,
                    MediaResult(after, "playing", session.SourceAppUserModelId, provider: "spotify"), dispatched)
                : ExternalJson.Failure(operation, "spotify_now_playing_not_verified", dispatched);
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            return ExternalJson.Failure(
                operation,
                "spotify_now_playing_observation_failed",
                effectBoundaryCrossed);
        }
    }

    /// <summary>
    /// The command media.control sends to a session that reads <paramref name="before"/>, or null when it already reads
    /// the state asked for. Uso real 2026-11-02 (stop it, play another): SMTC hands a Play or a Pause to the app,
    /// which may take it as its play/pause key, so a play sent to what already plays can pause it; nothing is sent then.
    /// </summary>
    internal static string? ControlCommand(string action, GlobalSystemMediaTransportControlsSessionPlaybackStatus before) =>
        action switch
        {
            "toggle" => before == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing ? "pause" : "play",
            _ when InState(action, before) => null,
            _ => action,
        };

    // The state play, pause and stop ask for; a session that closed on «stop» is the stopped playback.
    private static bool InState(string action, GlobalSystemMediaTransportControlsSessionPlaybackStatus status) =>
        action switch
        {
            "play" => status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
            "pause" => status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused,
            "stop" => status is GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped
                or GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed,
            _ => false,
        };

    private async ValueTask<ExternalCapabilityReceipt> ControlAsync(
        string operation,
        JsonElement arguments,
        GlobalSystemMediaTransportControlsSession session,
        string? insteadOfCurrent,
        CancellationToken cancellationToken)
    {
        bool effectBoundaryCrossed = false;
        try
        {
            string action = ExternalJson.RequiredString(arguments, "action");
            GlobalSystemMediaTransportControlsSessionMediaProperties before =
                await session.TryGetMediaPropertiesAsync().Bounded(cancellationToken);
            GlobalSystemMediaTransportControlsSessionPlaybackStatus beforeStatus =
                session.GetPlaybackInfo().PlaybackStatus;
            // A session already in the state asked for (paused on «pausa») is done with no effect of this call.
            if (ControlCommand(action, beforeStatus) is not { } command)
            {
                return ExternalJson.Switched(operation,
                    ControlResult(before, StatusName(action, beforeStatus), session.SourceAppUserModelId,
                        insteadOfCurrent),
                    effectObserved: false);
            }

            if (NotOffered(operation, command, OfferedControls.Of(session.GetPlaybackInfo().Controls),
                    session.SourceAppUserModelId, before.Title, before.Artist, StatusName(action, beforeStatus),
                    insteadOfCurrent) is { } refused)
            {
                return refused;
            }

            effectBoundaryCrossed = true;
            bool dispatched = command switch
            {
                "play" => await session.TryPlayAsync().Bounded(cancellationToken),
                "pause" => await session.TryPauseAsync().Bounded(cancellationToken),
                "stop" => await session.TryStopAsync().Bounded(cancellationToken),
                "next" => await session.TrySkipNextAsync().Bounded(cancellationToken),
                "previous" => await session.TrySkipPreviousAsync().Bounded(cancellationToken),
                _ => false,
            };
            if (!dispatched)
            {
                // Ronda final 11 (regla 3): the command was sent; «false» is the app's word, not a read.
                return ExternalJson.FailureAfterEffect(operation, "smtc_control_dispatch_rejected");
            }

            GlobalSystemMediaTransportControlsSessionMediaProperties after = before;
            GlobalSystemMediaTransportControlsSessionPlaybackStatus status =
                beforeStatus;
            bool IsVerified() => action switch
            {
                "play" or "pause" or "stop" => InState(action, status),
                "next" or "previous" => !string.Equals(
                    Fold(before.Title + "\n" + before.Artist),
                    Fold(after.Title + "\n" + after.Artist),
                    StringComparison.Ordinal),
                "toggle" => beforeStatus
                    == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
                        ? status
                            == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused
                        : status
                            == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing,
                _ => false,
            };
            bool verified = false;
            Exception? observationError = null;
            for (int attempt = 0; attempt <= SmtcControlPostreadPollIntervals; attempt++)
            {
                try
                {
                    after = await session.TryGetMediaPropertiesAsync().Bounded(cancellationToken);
                    status = session.GetPlaybackInfo().PlaybackStatus;
                    verified = IsVerified();
                    observationError = null;
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                    && exception is not TimeoutException)
                {
                    observationError = exception;
                    verified = false;
                }

                bool terminal = attempt == SmtcControlPostreadPollIntervals;
                if (verified || terminal)
                {
                    if (!verified && observationError is not null)
                    {
                        throw observationError;
                    }

                    break;
                }

                verified = false;
                await _delay(SmtcPostreadPollInterval, cancellationToken)
                    .ConfigureAwait(false);
            }

            return verified
                ? ExternalJson.Switched(operation,
                    ControlResult(after, StatusName(action, status), session.SourceAppUserModelId, insteadOfCurrent,
                        PreviousStatus(action, beforeStatus), command),
                    effectObserved: true)
                : ExternalJson.Failure(operation, "smtc_postcondition_not_verified", effectObserved: true);
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            return ExternalJson.Failure(
                operation,
                "smtc_control_observation_failed",
                effectBoundaryCrossed);
        }
    }

    /// <summary>
    /// The commands a session offers now, as the app publishes them on its playback controls (IsNextEnabled and the
    /// rest; a browser publishes «next» only when the page has a next track). A play or a pause also goes through the
    /// play/pause key when the app publishes only that.
    /// </summary>
    internal sealed record OfferedControls(bool Play, bool Pause, bool Stop, bool Next, bool Previous, bool Toggle)
    {
        private static readonly string[] Commands = ["play", "pause", "stop", "next", "previous"];

        internal static OfferedControls Of(GlobalSystemMediaTransportControlsSessionPlaybackControls controls) =>
            new(controls.IsPlayEnabled, controls.IsPauseEnabled, controls.IsStopEnabled, controls.IsNextEnabled,
                controls.IsPreviousEnabled, controls.IsPlayPauseToggleEnabled);

        internal bool Offers(string command) => command switch
        {
            "play" => Play || Toggle,
            "pause" => Pause || Toggle,
            "stop" => Stop,
            "next" => Next,
            "previous" => Previous,
            _ => false,
        };

        internal IReadOnlyList<string> Names => Commands.Where(Offers).ToArray();
    }

    /// <summary>
    /// DIAX19 (H-081, caso 21 del 16-11): a command the session does not offer is not sent, and the failure is certain
    /// (media_action_not_offered, nothing happened) with the session, what it plays and the commands it does offer;
    /// null when it offers the command. A single YouTube video in Edge said IsNextEnabled = false, the skip was sent
    /// anyway, nothing changed and the receipt read «pudo o no ocurrir»: the model then told «ya suena la siguiente».
    /// </summary>
    internal static ExternalCapabilityReceipt? NotOffered(
        string operation,
        string command,
        OfferedControls offered,
        string sourceAppUserModelId,
        string title,
        string artist,
        string status,
        string? insteadOfCurrent) =>
        offered.Offers(command)
            ? null
            : new(operation, false, false, ExternalJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", 1);
                writer.WriteString("sourceAppUserModelId", sourceAppUserModelId);
                writer.WriteString("title", title);
                writer.WriteString("artist", artist);
                writer.WriteString("playbackStatus", status);
                writer.WriteString("actionNotOffered", command);
                WriteActionsOffered(writer, offered.Names);
                writer.WriteString("authority", "windows_smtc");
                if (insteadOfCurrent is not null)
                {
                    writer.WriteString("sessionFrom", "only_playing_session");
                    writer.WriteString("currentSourceAppUserModelId", insteadOfCurrent);
                }
                // MSES1 (LIMITES fila 4; MED3 punto 4: «siguiente» on a single video, then full screen or new tabs in
                // Completo): the refusal says as a fact that nothing was pressed and the session is as it was. No call is
                // named: what the model does next with what the session offers is its own choice.
                if (ModelAids.On(ModelAids.MediaNothingPressed))
                {
                    writer.WriteBoolean("pressed", false);
                    // MSES2: only what is known (I166: «it is playing as before» made 4 of 10 explain «porque la música ya
                    // está sonando»): the session does not offer it, what it does offer, and that nothing was pressed.
                    // How it is (status) is the receipt's own playbackStatus.
                    IReadOnlyList<string> names = offered.Names;
                    writer.WriteString("next", $"this session does not offer \"{command}\""
                        + (names.Count > 0 ? $" (it offers: {string.Join(", ", names)})" : string.Empty)
                        + ": nothing was pressed");
                }
                writer.WriteEndObject();
            }), "media_action_not_offered");

    // MSES1: at most this many sounding applications are named in a media_session_not_found.
    private const int SoundingLimit = 4;

    /// <summary>
    /// MSES1 (LIMITES fila 1; MED3 punto 1b: a request to pause a video, with a video playing in a browser that publishes no media
    /// session → media_session_not_found alone, told as «no hay nada reproduciéndose» 15 of 15): the failure when Windows
    /// lists no media session. With applications whose audio session sounds now (<paramref name="sounding"/>, read from
    /// Core Audio, as the volume adapter reads the mixer), the failure says first what is true: sound plays in them, they
    /// publish no media controls, this call cannot pause them and nothing was pressed (only what was read: RVP1 hallazgo 1).
    /// It offers no call (MED3 R1 named the browser and the model offered to pause it, which it cannot). With none, as
    /// before.
    /// </summary>
    internal static ExternalCapabilityReceipt NoSession(string operation, IReadOnlyList<AudioSessionProgram>? sounding)
    {
        ExternalCapabilityReceipt failure = ExternalJson.Failure(operation, "media_session_not_found");
        // MSES2 (RVL14 A-2): null is a mixer nobody read (a fake, the aid off, a source named, a read that threw): the
        // failure alone, as before. An empty list is a mixer that WAS read with nothing sounding in it: that is a fact, and
        // it carries mixerRead, so the two are no longer the same receipt.
        if (sounding is null || !ModelAids.On(ModelAids.MediaSoundWithoutSession))
        {
            return failure;
        }

        AudioSessionProgram[] shown = sounding
            .Where(static program => !string.IsNullOrWhiteSpace(program.Process))
            .DistinctBy(static program => program.Process, StringComparer.OrdinalIgnoreCase)
            .Take(SoundingLimit)
            .ToArray();
        if (shown.Length == 0)
        {
            // Something sounded that has no name to say: «nothing sounds» would be false; only an empty read says it.
            return sounding.Count > 0
                ? failure
                : failure with
                {
                    Result = ExternalJson.Create(writer =>
                    {
                        writer.WriteStartObject();
                        writer.WriteNumber("version", 1);
                        writer.WriteBoolean("mixerRead", true);
                        writer.WriteStartArray("soundWithoutMediaControls");
                        writer.WriteEndArray();
                        writer.WriteNumber("mediaSessions", 0);
                        writer.WriteString("authority", "windows_core_audio_session_meter");
                        writer.WriteEndObject();
                    }),
                };
        }

        string named = string.Join(", ", shown.Select(static program => program.Name is { } name
            && WindowsCoreAudioPlatform.FoldToken(name) != WindowsCoreAudioPlatform.FoldToken(program.Process)
                ? $"{program.Process} ({name})"
                : program.Process));
        return failure with
        {
            Result = ExternalJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", 1);
                writer.WriteBoolean("mixerRead", true);
                writer.WriteStartArray("soundWithoutMediaControls");
                foreach (AudioSessionProgram program in shown)
                {
                    writer.WriteStartObject();
                    writer.WriteString("process", program.Process);
                    if (program.Name is { } name)
                        writer.WriteString("name", name);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteNumber("mediaSessions", 0);
                writer.WriteBoolean("pressed", false);
                writer.WriteString("next", $"sound plays in {named}, which publishes no media controls to Windows: "
                    + "this call cannot pause, resume or skip it, and nothing was pressed");
                writer.WriteString("authority", "windows_core_audio_session_meter");
                writer.WriteEndObject();
            }),
        };
    }

    // MSES1: the sounding applications now. MSES2 (RVL14 A-2): null when nobody read the mixer (no reader: a fake; the aid
    // off; the read threw): an unread mixer is no list, the code alone stands. An empty list is a mixer read with nothing
    // sounding.
    private async ValueTask<IReadOnlyList<AudioSessionProgram>?> SoundingNowAsync(CancellationToken cancellationToken)
    {
        if (_sessions.Sounding is not { } sounding || !ModelAids.On(ModelAids.MediaSoundWithoutSession))
        {
            return null;
        }

        try
        {
            return await Task.Run(sounding, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    private static void WriteActionsOffered(Utf8JsonWriter writer, IReadOnlyList<string> offered)
    {
        writer.WriteStartArray("actionsOffered");
        foreach (string command in offered)
        {
            writer.WriteStringValue(command);
        }
        writer.WriteEndArray();
    }

    // Owner's test 2026-09-21 (turn 148): a session that closed on «stop» is the stopped playback, not «nothing was
    // playing»; the narrator reads playing/paused/stopped and the observed status said «closed».
    private static string StatusName(string action, GlobalSystemMediaTransportControlsSessionPlaybackStatus status) =>
        action == "stop" && status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed
            ? "stopped"
            : status.ToString().ToLowerInvariant();

    /// <summary>
    /// What the session read before a play, pause, stop or toggle that changed it, for the receipt; null for a skip,
    /// which changes the title and not the state. RUT8 (the owner's routine «tiempo», the play/pause key): a toggle's
    /// receipt said only the state after («paused»), and the model, which cannot know which way a toggle went, told it
    /// backwards 2 of 3 times («estaba pausado, ahora suena»). The state read before the command says which way.
    /// </summary>
    internal static string? PreviousStatus(
        string action, GlobalSystemMediaTransportControlsSessionPlaybackStatus before) =>
        action is "play" or "pause" or "stop" or "toggle" ? before.ToString().ToLowerInvariant() : null;

    // Renew al máximo (R6.1): the receipt says it acted on the one session playing, not on Windows' current one.
    private static JsonElement ControlResult(
        GlobalSystemMediaTransportControlsSessionMediaProperties properties,
        string status,
        string sourceAppUserModelId,
        string? insteadOfCurrent,
        string? previousStatus = null,
        string? commandSent = null) =>
        ControlResult(sourceAppUserModelId, properties.Title, properties.Artist, status, previousStatus, insteadOfCurrent,
            commandSent);

    /// <summary>
    /// The media.control result: the session, what it plays and its state read after the command; with
    /// <paramref name="previousStatus"/>, the command that was sent to it (commandSent: a toggle sends a play or a pause)
    /// and the state read before it (previousPlaybackStatus, written right before playbackStatus: what it was, then what
    /// it is).
    /// </summary>
    internal static JsonElement ControlResult(
        string sourceAppUserModelId,
        string title,
        string artist,
        string status,
        string? previousStatus,
        string? insteadOfCurrent,
        string? commandSent = null) => ExternalJson.Create(writer =>
    {
        writer.WriteStartObject();
        writer.WriteNumber("version", 1);
        writer.WriteString("sourceAppUserModelId", sourceAppUserModelId);
        writer.WriteString("title", title);
        writer.WriteString("artist", artist);
        if (previousStatus is not null)
        {
            if (commandSent is not null)
                writer.WriteString("commandSent", commandSent);
            writer.WriteString("previousPlaybackStatus", previousStatus);
        }

        writer.WriteString("playbackStatus", status);
        writer.WriteString("authority", "windows_smtc");
        if (insteadOfCurrent is not null)
        {
            writer.WriteString("sessionFrom", "only_playing_session");
            writer.WriteString("currentSourceAppUserModelId", insteadOfCurrent);
        }
        writer.WriteEndObject();
    });

    private static async ValueTask<ExternalCapabilityReceipt> StatusAsync(
        string operation,
        GlobalSystemMediaTransportControlsSession session,
        IReadOnlyList<GlobalSystemMediaTransportControlsSession> others,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            GlobalSystemMediaTransportControlsSessionMediaProperties properties =
                await session.TryGetMediaPropertiesAsync().Bounded(cancellationToken);
            GlobalSystemMediaTransportControlsSessionPlaybackStatus status =
                session.GetPlaybackInfo().PlaybackStatus;
            IReadOnlyList<UserMediaSession> othersRead = [];
            try
            {
                // Renew al máximo (6.1): the others read as every session read is, each within the limit; a session
                // that does not answer is left out.
                othersRead = await MediaSessionCalls.ReadEachAsync(
                    others, MediaSessionCalls.ReadOneAsync, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // An unread list is no list: the status itself stands.
            }

            JsonElement result = StatusResult(session.SourceAppUserModelId, properties.Title, properties.Artist,
                properties.AlbumTitle, status.ToString().ToLowerInvariant(), othersRead,
                OfferedControls.Of(session.GetPlaybackInfo().Controls).Names);
            return ExternalJson.Success(operation, result, effectObserved: false);
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            return ExternalJson.Failure(operation, "media_status_observation_failed");
        }
    }

    /// <summary>
    /// The media.status result for the session it reports. Renew al máximo (6.1): media.control's sourceApp is an id a
    /// media.status result gave, so the other sessions are named too (otherSessions: those playing first, closed ones
    /// left out, at most <see cref="StatusOtherSessionsLimit"/>, titles cut short); with none the property is absent.
    /// </summary>
    internal static JsonElement StatusResult(
        string sourceAppUserModelId,
        string title,
        string artist,
        string? album,
        string playbackStatus,
        IReadOnlyList<UserMediaSession> others,
        IReadOnlyList<string>? offered = null) => ExternalJson.Create(writer =>
    {
        writer.WriteStartObject();
        writer.WriteNumber("version", 1);
        writer.WriteString("sourceAppUserModelId", sourceAppUserModelId);
        writer.WriteString("title", title);
        writer.WriteString("artist", artist);
        // M89 (DEV-D v3r D-w05-t3 «de qué disco es esta»): the album is part of what the session
        // publishes; without it the reply could only repeat the song's name.
        if (!string.IsNullOrWhiteSpace(album))
        {
            writer.WriteString("album", album);
        }

        writer.WriteString("playbackStatus", playbackStatus);
        // DIAX19: the commands media.control can send to it (the same list a refused one names).
        if (offered is not null)
        {
            WriteActionsOffered(writer, offered);
        }

        WriteOtherSessions(writer, others);
        writer.WriteString("authority", "windows_smtc_current_session_read");
        writer.WriteEndObject();
    });

    /// <summary>
    /// The otherSessions of a media.status result (6.1): those playing first, closed ones left out, at most
    /// <see cref="StatusOtherSessionsLimit"/>, titles cut short; with none nothing is written.
    /// </summary>
    private static void WriteOtherSessions(Utf8JsonWriter writer, IReadOnlyList<UserMediaSession> others)
    {
        UserMediaSession[] shown = others
            .Where(other => other.SourceAppUserModelId.Length > 0 && other.PlaybackStatus != "closed")
            .OrderBy(other => other.PlaybackStatus == "playing" ? 0 : 1)
            .Take(StatusOtherSessionsLimit)
            .ToArray();
        if (shown.Length == 0)
        {
            return;
        }

        writer.WriteStartArray("otherSessions");
        foreach (UserMediaSession other in shown)
        {
            writer.WriteStartObject();
            writer.WriteString("sourceAppUserModelId", other.SourceAppUserModelId);
            writer.WriteString("title", ShortTitle(other.Title));
            writer.WriteString("playbackStatus", other.PlaybackStatus);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    // A title cut at a whole text element, never inside one.
    private static string ShortTitle(string title)
    {
        var text = new StringInfo(title);
        return text.LengthInTextElements <= StatusOtherTitleLimit
            ? title
            : text.SubstringByTextElements(0, StatusOtherTitleLimit);
    }

    private async ValueTask<ExternalCapabilityReceipt> SeekRelativeAsync(
        string operation,
        JsonElement arguments,
        GlobalSystemMediaTransportControlsSession session,
        CancellationToken cancellationToken)
    {
        bool effectBoundaryCrossed = false;
        try
        {
            if (!arguments.TryGetProperty("seconds", out JsonElement secondsElement)
                || !secondsElement.TryGetInt32(out int seconds)
                || seconds is 0 or < -3_600 or > 3_600)
            {
                return ExternalJson.Failure(operation, "media_seek_delta_invalid");
            }

            GlobalSystemMediaTransportControlsSessionTimelineProperties before =
                session.GetTimelineProperties();
            if (before.EndTime <= before.StartTime)
            {
                return ExternalJson.Failure(operation, "media_timeline_not_available");
            }
            // Ronda final 11 (regla 3): a playing track's Position is where it was at LastUpdatedTime; where it is now
            // is that plus the time since (the app may report it only on events).
            bool playingBefore = session.GetPlaybackInfo().PlaybackStatus
                == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            TimeSpan positionBefore = PositionNow(before, playingBefore);
            TimeSpan requested = positionBefore + TimeSpan.FromSeconds(seconds);
            TimeSpan desired = requested < before.StartTime
                ? before.StartTime
                : requested > before.EndTime
                    ? before.EndTime
                    : requested;
            // Ronda final: a target that is where the track already is (clamped at its start or its end), read before,
            // is the state reached (changed:false): nothing is sent.
            if (!playingBefore && (positionBefore - desired).Duration() <= TimeSpan.FromMilliseconds(500))
            {
                return ExternalJson.Switched(operation, ExternalJson.Create(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("version", 1);
                    writer.WriteNumber("requestedDeltaSeconds", seconds);
                    writer.WriteNumber("positionSeconds", positionBefore.TotalSeconds);
                    writer.WriteNumber("durationSeconds", before.EndTime.TotalSeconds);
                    writer.WriteString("sourceAppUserModelId", session.SourceAppUserModelId);
                    writer.WriteString("authority", "windows_smtc_timeline_preread");
                    writer.WriteEndObject();
                }), effectObserved: false);
            }

            effectBoundaryCrossed = true;
            if (!await session.TryChangePlaybackPositionAsync(desired.Ticks).Bounded(cancellationToken))
            {
                // Ronda final 11 (regla 3): the seek was sent; «false» is the app's word, not a read.
                return ExternalJson.FailureAfterEffect(operation, "media_seek_dispatch_rejected");
            }

            GlobalSystemMediaTransportControlsSessionTimelineProperties after = before;
            bool alreadyWithinPostreadTolerance =
                (positionBefore - desired).Duration() <= TimeSpan.FromSeconds(2.5);
            // Ronda final 13 (regla 3): the receipt says the position the check read (PositionNow), not the raw report.
            TimeSpan positionAfter = positionBefore;
            bool verified = false;
            Exception? observationError = null;
            for (int attempt = 0; attempt <= SmtcPostreadPollIntervals; attempt++)
            {
                try
                {
                    after = session.GetTimelineProperties();
                    bool playing = session.GetPlaybackInfo().PlaybackStatus
                        == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                    TimeSpan tolerance = TimeSpan.FromSeconds(playing ? 2.5 : 1.0);
                    positionAfter = PositionNow(after, playing);
                    verified = (positionAfter - desired).Duration() <= tolerance;
                    observationError = null;
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested
                    && exception is not TimeoutException)
                {
                    observationError = exception;
                    verified = false;
                }

                bool terminal = attempt == SmtcPostreadPollIntervals;
                if ((verified && (!alreadyWithinPostreadTolerance || terminal)) || terminal)
                {
                    if (!verified && observationError is not null)
                    {
                        throw observationError;
                    }

                    break;
                }

                verified = false;
                await _delay(SmtcPostreadPollInterval, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (!verified)
            {
                return ExternalJson.Failure(
                    operation,
                    "media_seek_postcondition_not_verified",
                    effectObserved: true);
            }

            JsonElement result = ExternalJson.Create(writer =>
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", 1);
                writer.WriteNumber("requestedDeltaSeconds", seconds);
                writer.WriteNumber("previousPositionSeconds", positionBefore.TotalSeconds);
                writer.WriteNumber("positionSeconds", positionAfter.TotalSeconds);
                writer.WriteNumber("durationSeconds", after.EndTime.TotalSeconds);
                writer.WriteString("sourceAppUserModelId", session.SourceAppUserModelId);
                writer.WriteString("authority", "windows_smtc_timeline_postread");
                // Ronda final: a jump within the post-read's tolerance cannot be told from a session that did not move.
                if (alreadyWithinPostreadTolerance)
                    writer.WriteBoolean("effectReadBack", false);
                writer.WriteEndObject();
            });
            return ExternalJson.Success(operation, result, effectObserved: true);
        }
        catch when (!cancellationToken.IsCancellationRequested)
        {
            return ExternalJson.Failure(
                operation,
                "media_seek_observation_failed",
                effectBoundaryCrossed);
        }
    }

    private static JsonElement MediaResult(
        GlobalSystemMediaTransportControlsSessionMediaProperties properties,
        string status,
        string sourceAppUserModelId,
        string? provider = null) => ExternalJson.Create(writer =>
    {
        writer.WriteStartObject();
        writer.WriteNumber("version", 1);
        if (provider is not null)
            writer.WriteString("provider", provider);
        writer.WriteString("sourceAppUserModelId", sourceAppUserModelId);
        writer.WriteString("title", properties.Title);
        writer.WriteString("artist", properties.Artist);
        writer.WriteString("playbackStatus", status);
        writer.WriteString("authority", "windows_smtc");
        writer.WriteEndObject();
    });

    private static async ValueTask DefaultDelayAsync(
        TimeSpan delay,
        CancellationToken cancellationToken)
    {
        await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
    }

    private static string Fold(string value)
    {
        string normalized = value.Normalize(NormalizationForm.FormD).ToLowerInvariant();
        var builder = new StringBuilder(normalized.Length);
        foreach (char character in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(char.IsLetterOrDigit(character) ? character : ' ');
            }
        }
        return string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }
}
