using System.Text.Json;
using Baxy.Kernel.Operations;
using Baxy.Providers.Windows.Audio;
using Baxy.Providers.Windows.External;
using Baxy.Providers.Windows.Infrastructure;
using NUnit.Framework;
using Windows.Media.Control;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// TEC1-TEC3: a media.control with no player at all can deliver the keyboard's media key, which Windows hands to
/// whatever takes it with or without a media session (a real case of 16-11: the person asked for the play key with
/// nothing playing or paused, and media.control answered only «no session»). No description or schema carries it, so
/// the prefix stays +0. TEC3 (revisión RVT1): the key is the last resort of the whole provider chain — never before
/// BAXY's own YouTube tab, never with a session of any player or a read that failed — and the receipt states only what
/// was read. Every test goes through <see cref="WindowsExternalCapabilityProvider.InvokeAsync"/> with the real
/// <see cref="WindowsMediaSessionAdapter"/>; Windows' sessions, the tab and the keyboard are fakes: nothing is pressed.
/// </summary>
[TestFixture]
public sealed class MediaKeyNoSessionTests
{
    private static JsonElement Json(string value) => JsonDocument.Parse(value).RootElement.Clone();

    private static readonly IReadOnlyList<(string Source, string Title, bool Playing)> Nothing = [];

    // What the media session reads return, read by read: before the key (none pressed yet) and after it, with how
    // many waits came first. A null read is one that did not answer.
    private sealed class Sessions(FakeDesktopKeyboard keyboard, Waits waits)
    {
        internal Func<IReadOnlyList<(string Source, string Title, bool Playing)>?> BeforeKey { get; init; } = () => Nothing;

        internal Func<IReadOnlyList<(string Source, string Title, bool Playing)>?> AfterKey { get; init; } = () => Nothing;

        // PINT2 (RVL14 A-1): the applications that sound in the mixer while Windows lists no session (MSES1); none by default.
        internal Func<IReadOnlyList<AudioSessionProgram>>? Sounding { get; init; }

        // (keys pressed, waits) at each read.
        internal List<(int Keys, int Waits)> Reads { get; } = [];

        private IReadOnlyList<(string Source, string Title, bool Playing)>? Read()
        {
            Reads.Add((keyboard.Chords.Count, waits.Count));
            return keyboard.Chords.Count == 0 ? BeforeKey() : AfterKey();
        }

        internal WindowsMediaSessionAdapter.MediaSessionAccess Access() =>
            new(
                // The partial read: an unanswered read is an empty list, as MediaSessionCalls.ReadAsync gives it.
                () => ValueTask.FromResult(Read() ?? Nothing),
                static (_, _) => ValueTask.CompletedTask,
                static (_, _) => ValueTask.CompletedTask)
            {
                CompleteSnapshot = () => ValueTask.FromResult(Read()),
                Sounding = Sounding,
            };
    }

    private sealed class Waits
    {
        internal int Count { get; private set; }

        // TEC5: the time the waits add up to (nothing really waits).
        internal TimeSpan Total { get; private set; }

        internal ValueTask Wait(TimeSpan interval, CancellationToken cancellationToken)
        {
            Count++;
            Total += interval;
            return ValueTask.CompletedTask;
        }
    }

    // BAXY's browser tab adapter: answers media.control with the receipt it is given and counts the orders it got.
    private sealed class Tab(ExternalCapabilityReceipt? receipt = null) : IExternalOperationAdapter
    {
        internal int Orders { get; private set; }

        public bool CanHandle(string operation) => operation is "media.control" or "media.status";

        public ValueTask<ExternalCapabilityReceipt> InvokeAsync(
            string operation, JsonElement arguments, CancellationToken cancellationToken)
        {
            Orders++;
            return ValueTask.FromResult(receipt ?? ExternalJson.FailureBeforeEffect(operation, "youtube_tab_not_found"));
        }
    }

    private static readonly JsonElement TabPlayback = Json("""
        {"version":1,"provider":"youtube","sourceAppUserModelId":"BAXY YouTube (Edge)","playbackStatus":"paused",
         "authority":"youtube_cdp_video_postread"}
        """);

    // The provider chain as the product builds it for media.control: Windows' media sessions first, then the tab.
    // Windows names no current session and lists none (the seam), as on a PC where nothing publishes one; what the
    // whole reads give before and after the key is «before» and «after» (none by default). With «windowsDoesNotAnswer»
    // the adapter's own request for the sessions throws, as when the service fails: its receipt is then a read that
    // failed, not «no session».
    private static (WindowsExternalCapabilityProvider Provider, FakeDesktopKeyboard Keyboard, Sessions Sessions) Chain(
        Tab tab,
        Func<IReadOnlyList<(string Source, string Title, bool Playing)>?>? before = null,
        Func<IReadOnlyList<(string Source, string Title, bool Playing)>?>? after = null,
        Func<IReadOnlyList<AudioSessionProgram>>? sounding = null,
        bool windowsDoesNotAnswer = false,
        Func<int, IReadOnlyList<AudioSessionProgram>>? soundingAfterKey = null,
        TimeSpan? mixerReadLimit = null,
        Waits? waitsSeen = null)
    {
        var keyboard = new FakeDesktopKeyboard();
        var waits = waitsSeen ?? new Waits();
        // TEC5: with soundingAfterKey, the mixer gives «sounding» until the key is pressed and then, read by read after
        // it (0, 1, …), what soundingAfterKey says.
        int afterReads = 0;
        Func<IReadOnlyList<AudioSessionProgram>>? mixer = soundingAfterKey is null
            ? sounding
            : () => keyboard.Chords.Count == 0 ? (sounding ?? (static () => []))() : soundingAfterKey(afterReads++);
        var sessions = new Sessions(keyboard, waits)
        {
            BeforeKey = before ?? (static () => Nothing),
            AfterKey = after ?? (static () => Nothing),
            Sounding = mixer,
        };
        var media = new WindowsMediaSessionAdapter(waits.Wait, sessions.Access(), keyboard)
        {
            MixerReadLimit = mixerReadLimit ?? TimeSpan.FromSeconds(10),
            RequestSessions = windowsDoesNotAnswer
                ? static _ => throw new InvalidOperationException("the media session service does not answer")
                : static _ => Task.FromResult<(GlobalSystemMediaTransportControlsSession?,
                    IReadOnlyList<GlobalSystemMediaTransportControlsSession>)>(
                    (null, Array.Empty<GlobalSystemMediaTransportControlsSession>())),
        };
        return (new WindowsExternalCapabilityProvider([media, tab]), keyboard, sessions);
    }

    // VK_MEDIA_PLAY_PAUSE 0xB3: the one key left, for «toggle» (which asks for the alternating key itself).
    [TestCase("""{"action":"toggle"}""")]
    [TestCase("""{"action":"toggle","sourceApp":null}""")]
    public void ToggleMapsToThePlayPauseKey(string arguments)
    {
        (ushort Vk, string Key)? mapped = WindowsMediaSessionAdapter.MediaKeyForNoSession(Json(arguments));

        Assert.That(mapped, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(mapped!.Value.Vk, Is.EqualTo((ushort)0xB3));
            Assert.That(mapped.Value.Key, Is.EqualTo("media_play_pause"));
        });
    }

    // A key cannot choose a player. TEC2: «pause» has nothing to pause and its only key alternates (it could start
    // music). TEC3 (T6): «play» neither — the same key could pause a player that plays without publishing a session.
    // TEC3 (regla de corte, measured with the 4B): «next», «previous» and «stop» neither — the reply claimed the skip or
    // denied the key sent; they keep the base's honest failure.
    [TestCase("""{"action":"toggle","sourceApp":"Reproductor.exe"}""")]
    [TestCase("""{"action":"seek"}""")]
    [TestCase("""{"action":"pause"}""")]
    [TestCase("""{"action":"pause","sourceApp":null}""")]
    [TestCase("""{"action":"play"}""")]
    [TestCase("""{"action":"play","sourceApp":null}""")]
    [TestCase("""{"action":"next"}""")]
    [TestCase("""{"action":"previous"}""")]
    [TestCase("""{"action":"stop"}""")]
    [TestCase("""{"action":"unknown"}""")]
    [TestCase("""{}""")]
    public void NoKeyForANamedPlayerOrAnActionTheKeyCouldReverse(string arguments) =>
        Assert.That(WindowsMediaSessionAdapter.MediaKeyForNoSession(Json(arguments)), Is.Null);

    // T1: BAXY's own tab plays where Windows publishes no session: the tab gets the order by its verified path, and no
    // key is pressed (a key first would have hidden the tab, the receipt saying «sent, not checked»).
    [TestCase("""{"action":"toggle"}""")]
    [TestCase("""{"action":"stop"}""")]
    [TestCase("""{"action":"play"}""")]
    public async Task TheTabOfBaxyGetsTheOrderAndNoKeyIsPressed(string arguments)
    {
        var tab = new Tab(ExternalJson.Success("media.control", TabPlayback));
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, _) = Chain(tab);
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json(arguments), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(tab.Orders, Is.EqualTo(1));
                Assert.That(keyboard.Chords, Is.Empty);
                Assert.That(receipt.Verified, Is.True);
                Assert.That(receipt.Result!.Value.GetProperty("authority").GetString(),
                    Is.EqualTo("youtube_cdp_video_postread"));
            });
        }
    }

    // T1: a skip with the tab there keeps the tab's answer (the skip is not its own, with the state it read).
    [TestCase("next")]
    [TestCase("previous")]
    public async Task ASkipWithTheTabThereKeepsTheTabsReadAndPressesNothing(string action)
    {
        var tab = new Tab(new ExternalCapabilityReceipt(
            "media.control", EffectObserved: false, Verified: false, TabPlayback, "youtube_tab_action_unsupported"));
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, _) = Chain(tab);
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json($$"""{"action":"{{action}}"}"""), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(keyboard.Chords, Is.Empty);
                Assert.That(receipt.ErrorCode, Is.EqualTo("youtube_tab_action_unsupported"));
            });
        }
    }

    // No player anywhere (no session read whole, no tab): the key, last, after a read before it; the receipt says what
    // was read — no session before or after — and that the effect was not checked (the Kernel: «delivered_only»).
    [TestCase("""{"action":"toggle"}""")]
    [TestCase("""{"action":"toggle","sourceApp":null}""")]
    public async Task WithNoPlayerAnywhereTheKeyIsTheLastResort(string arguments)
    {
        var tab = new Tab();
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, Sessions sessions) = Chain(tab);
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json(arguments), CancellationToken.None);

            JsonElement result = receipt.Result!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(tab.Orders, Is.EqualTo(1));                            // the tab was asked first
                Assert.That(keyboard.Chords.Single(), Is.EqualTo(new ushort[] { 0xB3 }));
                Assert.That(sessions.Reads.Any(read => read.Keys == 0), Is.True);   // read whole before the key
                Assert.That(sessions.Reads.Where(read => read.Keys > 0).All(read => read.Waits > 0), Is.True);
                Assert.That(receipt.Verified, Is.True);
                Assert.That(receipt.EffectObserved, Is.True);
                Assert.That(result.GetProperty("done").GetString(), Is.EqualTo("media key sent to Windows"));
                Assert.That(result.GetProperty("key").GetString(), Is.EqualTo("media_play_pause"));
                Assert.That(result.GetProperty("mediaSessionOfAnyPlayer").GetString(), Is.EqualTo("none"));
                Assert.That(result.GetProperty("effect").GetString(), Is.EqualTo("not_checked"));
                Assert.That(result.GetProperty("playerThatTookIt").GetString(), Is.EqualTo("unknown"));
                Assert.That(result.GetProperty("effectReadBack").GetBoolean(), Is.False);
                Assert.That(result.TryGetProperty("playbackStatus", out _), Is.False);
                Assert.That(OperationVisibleFacts.Verification("media.control", result),
                    Is.EqualTo(OperationVisibleFacts.VerificationDeliveredOnly));
            });
        }
    }

    // I157 (revisión RVT2, A1): the gate of the last resort itself. With «toggle» and whole reads that find no session
    // (TryMediaKeyNoSessionAsync alone would send the key), the chain still sends nothing when an adapter's failure is
    // not «no player here»: the sessions of Windows could not be read (a player may be there), with no tab of BAXY's.
    [Test]
    public async Task AToggleWhenWindowsDidNotAnswerForItsSessionsSendsNoKey()
    {
        var tab = new Tab();
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, Sessions sessions) =
            Chain(tab, windowsDoesNotAnswer: true);
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json("""{"action":"toggle"}"""), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(tab.Orders, Is.EqualTo(1));
                Assert.That(keyboard.Chords, Is.Empty);
                Assert.That(sessions.Reads.Where(read => read.Keys > 0), Is.Empty);
                Assert.That(receipt.Verified, Is.False);
                Assert.That(receipt.EffectObserved, Is.False);
                Assert.That(receipt.ErrorCode, Is.EqualTo("smtc_session_access_failed"));
            });
        }
    }

    // I157 (RVT2, A1): nor when BAXY's tab is there and failed after reading its own state (a Result: its video is not
    // playing), or failed in any way that is not «no tab of mine»: the tab's answer stays, no key lands on it.
    [TestCase("youtube_playing_video_not_found", true)]
    [TestCase("web_adapter_unavailable", false)]
    public async Task AToggleTheTabFailedForAnotherReasonThanNoTabSendsNoKey(string error, bool readItsState)
    {
        var tab = new Tab(readItsState
            ? new ExternalCapabilityReceipt("media.control", EffectObserved: false, Verified: false, TabPlayback, error)
            : ExternalJson.FailureBeforeEffect("media.control", error));
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, Sessions sessions) = Chain(tab);
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json("""{"action":"toggle"}"""), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(tab.Orders, Is.EqualTo(1));
                Assert.That(keyboard.Chords, Is.Empty);
                Assert.That(sessions.Reads.Where(read => read.Keys > 0), Is.Empty);
                Assert.That(receipt.Verified, Is.False);
                Assert.That(receipt.ErrorCode, Is.EqualTo(error));
                Assert.That(receipt.Result.HasValue, Is.EqualTo(readItsState));
            });
        }
    }

    // T2: Windows' current session gave nothing to act on, yet a player has a session (playing or not: a closed current
    // one of another source hides it, the review's case): no key — the alternating key could pause the music, and a
    // «playing» read after it would be taken for a start. The base's honest «no session to act on» stays.
    [TestCase(true)]
    [TestCase(false)]
    public async Task ASessionOfAnyPlayerMeansNoKey(bool playing)
    {
        var tab = new Tab();
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, _) =
            Chain(tab, before: () => [("Reproductor.exe", "Una pista", playing)]);
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json("""{"action":"toggle"}"""), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(keyboard.Chords, Is.Empty);
                Assert.That(receipt.Verified, Is.False);
                Assert.That(receipt.EffectObserved, Is.False);
                Assert.That(receipt.ErrorCode, Is.EqualTo("media_session_not_found"));
            });
        }
    }

    // T2-T3: a read before the key that did not answer is not «none»: no key, the base's failure.
    [Test]
    public async Task AReadThatFailedBeforeTheKeyMeansNoKey()
    {
        var tab = new Tab();
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, _) = Chain(tab, before: () => null);
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json("""{"action":"toggle"}"""), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(keyboard.Chords, Is.Empty);
                Assert.That(receipt.ErrorCode, Is.EqualTo("media_session_not_found"));
            });
        }
    }

    // T6: «play» and «pause» with no player send nothing; the base's failure stays (the model can go on: search, play).
    // Nor «next», «previous» or «stop» (TEC3, regla de corte: their key made the reply claim the skip or deny the key).
    [TestCase("""{"action":"play"}""")]
    [TestCase("""{"action":"pause"}""")]
    [TestCase("""{"action":"next"}""")]
    [TestCase("""{"action":"previous"}""")]
    [TestCase("""{"action":"stop"}""")]
    public async Task OnlyToggleWithNoPlayerSendsAKey(string arguments)
    {
        var tab = new Tab();
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, _) = Chain(tab);
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json(arguments), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(keyboard.Chords, Is.Empty);
                Assert.That(receipt.ErrorCode, Is.EqualTo("media_session_not_found"));
            });
        }
    }

    // A named player, and media.status: no key (a key cannot choose a player; a read sends nothing).
    [TestCase("media.control", """{"action":"toggle","sourceApp":"Reproductor.exe"}""")]
    [TestCase("media.status", """{}""")]
    public async Task ANamedPlayerOrAReadSendNoKey(string operation, string arguments)
    {
        var tab = new Tab();
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, _) = Chain(tab);
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                operation, Json(arguments), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(keyboard.Chords, Is.Empty);
                Assert.That(receipt.Verified, Is.False);
            });
        }
    }

    // T2: «it started» is a session that plays after the toggle key and did not before, read after a wait: a read
    // success (the Kernel's «readback»), naming the player as read.
    [Test]
    public async Task AToggleAfterWhichAPlayerPlaysIsReadAsStarted()
    {
        var tab = new Tab();
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, Sessions sessions) =
            Chain(tab, after: () => [("Reproductor.exe", "Una pista", true)]);
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json("""{"action":"toggle"}"""), CancellationToken.None);

            JsonElement result = receipt.Result!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(keyboard.Chords.Single(), Is.EqualTo(new ushort[] { 0xB3 }));
                Assert.That(sessions.Reads.Where(read => read.Keys > 0).All(read => read.Waits > 0), Is.True);
                Assert.That(receipt.Verified, Is.True);
                Assert.That(result.GetProperty("mediaSessionsBefore").GetString(), Is.EqualTo("none"));
                Assert.That(result.GetProperty("sourceAppUserModelId").GetString(), Is.EqualTo("Reproductor.exe"));
                Assert.That(result.GetProperty("title").GetString(), Is.EqualTo("Una pista"));
                Assert.That(result.GetProperty("playbackStatus").GetString(), Is.EqualTo("playing"));
                Assert.That(result.TryGetProperty("effectReadBack", out _), Is.False);
                Assert.That(OperationVisibleFacts.Verification("media.control", result),
                    Is.EqualTo(OperationVisibleFacts.VerificationReadback));
            });
        }
    }

    // T2-T3: a session that appears after the key without playing is no start: it is listed as read, the effect stays
    // unchecked (the receipt says only what was read).
    [Test]
    public async Task ASessionThatAppearsWithoutPlayingIsListedNotClaimed()
    {
        var tab = new Tab();
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, _) =
            Chain(tab, after: () => [("Reproductor.exe", "Una pista", false)]);
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json("""{"action":"toggle"}"""), CancellationToken.None);

            JsonElement result = receipt.Result!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(keyboard.Chords.Single(), Is.EqualTo(new ushort[] { 0xB3 }));
                Assert.That(result.TryGetProperty("playbackStatus", out _), Is.False);
                Assert.That(result.TryGetProperty("mediaSessionOfAnyPlayer", out _), Is.False);
                Assert.That(result.GetProperty("mediaSessionsBefore").GetString(), Is.EqualTo("none"));
                JsonElement seen = result.GetProperty("mediaSessionsAfter")[0];
                Assert.That(seen.GetProperty("sourceAppUserModelId").GetString(), Is.EqualTo("Reproductor.exe"));
                Assert.That(seen.GetProperty("playing").GetBoolean(), Is.False);
                Assert.That(result.GetProperty("effect").GetString(), Is.EqualTo("not_checked"));
                Assert.That(result.GetProperty("effectReadBack").GetBoolean(), Is.False);
                Assert.That(OperationVisibleFacts.Verification("media.control", result),
                    Is.EqualTo(OperationVisibleFacts.VerificationDeliveredOnly));
            });
        }
    }

    // T3: a read after the key that did not answer is «not_read», never «none».
    [Test]
    public async Task AReadAfterTheKeyThatFailedIsNotRead()
    {
        var tab = new Tab();
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, _) = Chain(tab, after: () => null);
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json("""{"action":"toggle"}"""), CancellationToken.None);

            JsonElement result = receipt.Result!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(keyboard.Chords.Single(), Is.EqualTo(new ushort[] { 0xB3 }));
                Assert.That(result.TryGetProperty("mediaSessionOfAnyPlayer", out _), Is.False);
                Assert.That(result.GetProperty("mediaSessionsBefore").GetString(), Is.EqualTo("none"));
                Assert.That(result.GetProperty("mediaSessionsAfter").GetString(), Is.EqualTo("not_read"));
                Assert.That(result.GetProperty("effectReadBack").GetBoolean(), Is.False);
            });
        }
    }

    private static readonly AudioSessionProgram Browser = new("lumenbrowser", "Lumen Browser");

    // PINT2 (RVL14 A-1, condition of integrating MSES1 over TEC3): MSES1's «no session» that says what sounds carries a
    // Result, and IsNoPlayer asked for none, so the key — the last resort, the one «toggle» is asked with — was never
    // tried exactly where it helps most: a browser that sounds with no media session, «play/pause» asked as a toggle.
    // The key is sent (the whole sessions read first, as always) and ITS receipt replaces the failure: it does not
    // inherit «pressed: false» nor the failure's list (TEC5: the key's receipt reads the mixer itself, before and after).
    [Test]
    public async Task ASoundWithoutAMediaSessionStillLetsAToggleSendTheKeyAndItsReceiptReplacesTheFailure()
    {
        using IDisposable aids = ModelAids.Use("all");
        var tab = new Tab();
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, _) =
            Chain(tab, sounding: () => [Browser]);
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json("""{"action":"toggle"}"""), CancellationToken.None);

            Assert.That(receipt.Result, Is.Not.Null);
            JsonElement result = receipt.Result!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(tab.Orders, Is.EqualTo(1));                              // the tab was asked first
                Assert.That(keyboard.Chords.Single(), Is.EqualTo(new ushort[] { 0xB3 }));
                Assert.That(receipt.ErrorCode, Is.Null);
                Assert.That(receipt.Verified, Is.True);
                Assert.That(result.GetProperty("done").GetString(), Is.EqualTo("media key sent to Windows"));
                Assert.That(result.TryGetProperty("pressed", out _), Is.False);      // not the failure's «pressed: false»
                Assert.That(result.TryGetProperty("mediaSessions", out _), Is.False);
            });
        }
    }

    // The same sound with «pause»: the key is not for it (it alternates, and could start music), so nothing is pressed
    // and the failure stays — with what sounds and «pressed: false», which here is true.
    [Test]
    public async Task ASoundWithoutAMediaSessionAndAPauseSendsNoKeyAndKeepsTheFailureThatSaysSo()
    {
        using IDisposable aids = ModelAids.Use("all");
        var tab = new Tab();
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, _) =
            Chain(tab, sounding: () => [Browser]);
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json("""{"action":"pause"}"""), CancellationToken.None);

            Assert.That(receipt.Result, Is.Not.Null);
            JsonElement result = receipt.Result!.Value;
            Assert.Multiple(() =>
            {
                Assert.That(tab.Orders, Is.EqualTo(1));
                Assert.That(keyboard.Chords, Is.Empty);
                Assert.That(receipt.ErrorCode, Is.EqualTo("media_session_not_found"));
                Assert.That(receipt.Verified, Is.False);
                Assert.That(result.GetProperty("pressed").GetBoolean(), Is.False);
                Assert.That(result.GetProperty("soundWithoutMediaControls")[0].GetProperty("process").GetString(),
                    Is.EqualTo("lumenbrowser"));
            });
        }
    }

    // MSES2 (RVL14 A-2): the paths that end in «no session», through the provider. Only a mixer that was read says so
    // (mixerRead), with nothing in it or with what sounds; one that threw, one with no reader and one that was not
    // asked (a source named) leave the failure as before: nothing says «nothing sounds» when nobody read it.
    private static async Task<ExternalCapabilityReceipt> NoSessionAsync(
        Func<IReadOnlyList<AudioSessionProgram>>? sounding, string arguments = """{"action":"pause"}""")
    {
        using IDisposable aids = ModelAids.Use("all");
        (WindowsExternalCapabilityProvider provider, _, _) = Chain(new Tab(), sounding: sounding);
        using (provider)
        {
            return await provider.InvokeAsync("media.control", Json(arguments), CancellationToken.None);
        }
    }

    [Test]
    public async Task AMixerReadWithNothingSoundingSaysItWasRead()
    {
        ExternalCapabilityReceipt receipt = await NoSessionAsync(() => []);

        Assert.Multiple(() =>
        {
            Assert.That(receipt.ErrorCode, Is.EqualTo("media_session_not_found"));
            Assert.That(receipt.Result?.GetProperty("mixerRead").GetBoolean(), Is.True);
        });
    }

    [Test]
    public async Task AMixerThatThrewIsNotToldRead()
    {
        ExternalCapabilityReceipt receipt = await NoSessionAsync(
            static () => throw new InvalidOperationException("the mixer did not answer"));

        Assert.Multiple(() =>
        {
            Assert.That(receipt.ErrorCode, Is.EqualTo("media_session_not_found"));
            Assert.That(receipt.Result, Is.Null);
        });
    }

    [Test]
    public async Task WithNoMixerReaderTheFailureIsNotToldRead()
    {
        ExternalCapabilityReceipt receipt = await NoSessionAsync(null);

        Assert.That(receipt.Result, Is.Null);
    }

    [Test]
    public async Task ANamedSourceDoesNotAskTheMixerSoNothingIsToldRead()
    {
        ExternalCapabilityReceipt receipt = await NoSessionAsync(
            () => [], """{"action":"pause","sourceApp":"Reproductor.exe"}""");

        Assert.That(receipt.Result, Is.Null);
    }

    // PINT2 (RVL14 A-4, the part that needs no COM): WHEN the mixer is asked. Windows lists no session and the request
    // names no source: it is asked once. With a source named (a session that does not exist) it is not asked at all:
    // «publishes no media controls» would be false of what the person named. The failure then carries no list.
    [TestCase("""{"action":"pause"}""", 1)]
    [TestCase("""{"action":"pause","sourceApp":"Reproductor.exe"}""", 0)]
    public async Task TheMixerIsAskedOnlyWhenNoSourceWasNamed(string arguments, int asked)
    {
        using IDisposable aids = ModelAids.Use("all");
        int calls = 0;
        var tab = new Tab();
        (WindowsExternalCapabilityProvider provider, _, _) = Chain(tab, sounding: () =>
        {
            calls++;
            return [Browser];
        });
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json(arguments), CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(calls, Is.EqualTo(asked));
                Assert.That(receipt.ErrorCode, Is.EqualTo("media_session_not_found"));
                Assert.That(receipt.Result is null, Is.EqualTo(asked == 0));
            });
        }
    }

    // TEC5 (LIMITES fila 2; TEC4N: the play/pause key with nothing sounding, and a receipt that read the mixer only
    // before the key, was told «no sonaba nada, así que no hubo cambio» 10 of 10): the key's receipt says what sounded
    // on the default output before the key and what sounds after it, each as read — a list, or «not_read».
    private static readonly AudioSessionProgram Player = new("tonalplayer", "Tonal Player");

    private static async Task<(JsonElement Result, FakeDesktopKeyboard Keyboard)> ToggleAsync(
        Func<IReadOnlyList<AudioSessionProgram>>? before,
        Func<int, IReadOnlyList<AudioSessionProgram>>? after,
        string aid = "all",
        TimeSpan? mixerReadLimit = null,
        Waits? waits = null)
    {
        using IDisposable aids = ModelAids.Use(aid);
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, _) = Chain(
            new Tab(), sounding: before, soundingAfterKey: after, mixerReadLimit: mixerReadLimit, waitsSeen: waits);
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json("""{"action":"toggle"}"""), CancellationToken.None);
            return (receipt.Result ?? throw new AssertionException("the key's receipt has no result"), keyboard);
        }
    }

    private static string?[] Processes(JsonElement list) =>
        [.. list.EnumerateArray().Select(static program => program.GetProperty("process").GetString())];

    [Test]
    public async Task NothingBeforeAndSomethingAfterTheKeyNamesWhatSoundsAfter()
    {
        (JsonElement result, FakeDesktopKeyboard keyboard) = await ToggleAsync(() => [], _ => [Player]);

        Assert.Multiple(() =>
        {
            Assert.That(keyboard.Chords.Single(), Is.EqualTo(new ushort[] { 0xB3 }));
            Assert.That(result.GetProperty("defaultOutputSoundBeforeKey").GetArrayLength(), Is.Zero);
            Assert.That(Processes(result.GetProperty("defaultOutputSoundAfterKey")), Is.EqualTo(new[] { "tonalplayer" }));
            Assert.That(result.GetProperty("defaultOutputSoundAfterKey")[0].GetProperty("name").GetString(),
                Is.EqualTo("Tonal Player"));
            Assert.That(result.GetProperty("effect").GetString(), Is.EqualTo("not_checked"));
            Assert.That(result.GetProperty("effectReadBack").GetBoolean(), Is.False);
        });
    }

    [Test]
    public async Task NothingBeforeAndNothingAfterTheKeySaysNothingSoundsAfterIt()
    {
        (JsonElement result, _) = await ToggleAsync(() => [], _ => []);

        Assert.Multiple(() =>
        {
            Assert.That(result.GetProperty("defaultOutputSoundBeforeKey").ValueKind, Is.EqualTo(JsonValueKind.Array));
            Assert.That(result.GetProperty("defaultOutputSoundBeforeKey").GetArrayLength(), Is.Zero);
            Assert.That(result.GetProperty("defaultOutputSoundAfterKey").ValueKind, Is.EqualTo(JsonValueKind.Array));
            Assert.That(result.GetProperty("defaultOutputSoundAfterKey").GetArrayLength(), Is.Zero);
        });
    }

    [Test]
    public async Task SomethingBeforeAndTheSameAfterTheKeySaysSo()
    {
        (JsonElement result, _) = await ToggleAsync(() => [Browser], _ => [Browser]);

        Assert.Multiple(() =>
        {
            Assert.That(Processes(result.GetProperty("defaultOutputSoundBeforeKey")), Is.EqualTo(new[] { "lumenbrowser" }));
            Assert.That(Processes(result.GetProperty("defaultOutputSoundAfterKey")), Is.EqualTo(new[] { "lumenbrowser" }));
        });
    }

    // «Nothing sounds after the key» is said only after the whole wait: a player that sounds at the second read after
    // the key is named, and the empty read that counts comes ≈ 2 s after the key (the session poll and the mixer's waits).
    [Test]
    public async Task APlayerThatSoundsLateWithinTheWaitIsNamedAndNothingIsSaidOnlyAfterTheWholeWait()
    {
        (JsonElement late, _) = await ToggleAsync(() => [], read => read >= 1 ? [Player] : []);
        var waits = new Waits();
        (JsonElement none, _) = await ToggleAsync(() => [], _ => [], waits: waits);

        Assert.Multiple(() =>
        {
            Assert.That(Processes(late.GetProperty("defaultOutputSoundAfterKey")), Is.EqualTo(new[] { "tonalplayer" }));
            Assert.That(none.GetProperty("defaultOutputSoundAfterKey").GetArrayLength(), Is.Zero);
            Assert.That(waits.Total, Is.GreaterThanOrEqualTo(TimeSpan.FromSeconds(1.8)));
        });
    }

    // A read that does not come back (within MixerReadLimit), one that throws and one with no reader are «not_read»,
    // never an empty list: before the key, after it, or both. The key is still sent.
    [Test]
    public async Task AMixerReadThatDoesNotComeBackIsNotReadNeverNothing()
    {
        using var never = new ManualResetEventSlim(false);
        int beforeReads = 0;
        try
        {
            // The chain's «no session» read the mixer first (MSES1, unbounded as before): only the key's own read hangs.
            (JsonElement before, FakeDesktopKeyboard keyboard) = await ToggleAsync(
                () =>
                {
                    if (beforeReads++ > 0)
                        never.Wait(TimeSpan.FromSeconds(30));
                    return [];
                },
                _ => [],
                mixerReadLimit: TimeSpan.FromMilliseconds(200));
            (JsonElement after, _) = await ToggleAsync(
                () => [],
                _ =>
                {
                    never.Wait(TimeSpan.FromSeconds(30));
                    return [];
                },
                mixerReadLimit: TimeSpan.FromMilliseconds(200));

            Assert.Multiple(() =>
            {
                Assert.That(keyboard.Chords.Single(), Is.EqualTo(new ushort[] { 0xB3 }));
                Assert.That(before.GetProperty("defaultOutputSoundBeforeKey").GetString(), Is.EqualTo("not_read"));
                // RVTEC5 (3): a mixer that hung before the key is not asked after it.
                Assert.That(before.GetProperty("defaultOutputSoundAfterKey").GetString(), Is.EqualTo("not_read"));
                Assert.That(after.GetProperty("defaultOutputSoundBeforeKey").GetArrayLength(), Is.Zero);
                Assert.That(after.GetProperty("defaultOutputSoundAfterKey").GetString(), Is.EqualTo("not_read"));
            });
        }
        finally
        {
            never.Set();
        }
    }

    [Test]
    public async Task AMixerThatThrowsOrIsNotThereIsNotReadAroundTheKey()
    {
        (JsonElement threw, _) = await ToggleAsync(
            static () => throw new InvalidOperationException("the mixer did not answer"),
            static _ => throw new InvalidOperationException("the mixer did not answer"));
        (JsonElement absent, _) = await ToggleAsync(null, null);

        Assert.Multiple(() =>
        {
            Assert.That(threw.GetProperty("defaultOutputSoundBeforeKey").GetString(), Is.EqualTo("not_read"));
            Assert.That(threw.GetProperty("defaultOutputSoundAfterKey").GetString(), Is.EqualTo("not_read"));
            Assert.That(absent.GetProperty("defaultOutputSoundBeforeKey").GetString(), Is.EqualTo("not_read"));
            Assert.That(absent.GetProperty("defaultOutputSoundAfterKey").GetString(), Is.EqualTo("not_read"));
        });
    }

    // RVW15 (7): a reader that throws after the key ends the reads at once (as one that does not come back): one read, no
    // wait of the mixer's three. (What WriteSound says for a read where only something with no name sounds is pinned by the next test.)
    [Test]
    public async Task AMixerThatThrowsAfterTheKeyIsNotAskedAgain()
    {
        int afterReads = 0;
        var waits = new Waits();
        (JsonElement result, _) = await ToggleAsync(() => [], _ =>
        {
            afterReads++;
            throw new InvalidOperationException("the mixer did not answer");
        }, waits: waits);

        Assert.Multiple(() =>
        {
            Assert.That(result.GetProperty("defaultOutputSoundAfterKey").GetString(), Is.EqualTo("not_read"));
            Assert.That(afterReads, Is.EqualTo(1));
            Assert.That(waits.Count, Is.EqualTo(16), "only the session poll's waits: none of the mixer's");
        });
    }

    [Test]
    public async Task OnlySomethingWithNoNameThatSoundsAfterTheKeyIsReadAsNotReadNeverNothing()
    {
        (JsonElement result, _) = await ToggleAsync(() => [], _ => [new AudioSessionProgram("", null)]);

        Assert.Multiple(() =>
        {
            Assert.That(result.GetProperty("defaultOutputSoundBeforeKey").GetArrayLength(), Is.Zero);
            Assert.That(result.GetProperty("defaultOutputSoundAfterKey").GetString(), Is.EqualTo("not_read"));
        });
    }

    // RVW16 I1: the reads after the key compare what the receipt writes. Something with no name that starts sounding
    // next to a player that sounded before is not «a different sound» (the receipt says that player alone, as before):
    // the reads go on, and the one where the player stopped is what the receipt says.
    [Test]
    public async Task SomethingWithNoNameNextToTheSamePlayerDoesNotEndTheReadsAfterTheKey()
    {
        int afterReads = 0;
        (JsonElement result, _) = await ToggleAsync(() => [Browser], read =>
        {
            afterReads++;
            return read == 0 ? [Browser, new AudioSessionProgram("", null)] : [];
        });

        Assert.Multiple(() =>
        {
            Assert.That(Processes(result.GetProperty("defaultOutputSoundBeforeKey")), Is.EqualTo(new[] { "lumenbrowser" }));
            Assert.That(result.GetProperty("defaultOutputSoundAfterKey").ValueKind, Is.EqualTo(JsonValueKind.Array));
            Assert.That(result.GetProperty("defaultOutputSoundAfterKey").GetArrayLength(), Is.Zero);
            Assert.That(afterReads, Is.EqualTo(2), "the read with the same player and something with no name, then the empty one");
        });
    }

    // RVW16 I1 (relectura): with no player named, «nothing sounds» and «only something with no name sounds» are two
    // receipts ([] and «not_read»): going from one to the other ends the reads, as a player that starts does.
    [TestCase(false, "not_read")]
    [TestCase(true, "[]")]
    public async Task NothingAndOnlySomethingWithNoNameAreDifferentSounds(bool nameless, string said)
    {
        int afterReads = 0;
        AudioSessionProgram unnamed = new("", null);
        (JsonElement result, _) = await ToggleAsync(() => nameless ? [unnamed] : [], read =>
        {
            afterReads++;
            return nameless ? (read == 0 ? [] : [unnamed]) : [unnamed];
        });

        JsonElement after = result.GetProperty("defaultOutputSoundAfterKey");
        Assert.Multiple(() =>
        {
            Assert.That(after.ValueKind == JsonValueKind.String ? after.GetString() : after.GetRawText(), Is.EqualTo(said));
            Assert.That(afterReads, Is.EqualTo(1));
        });
    }

    // With the aid off the key's receipt is the one before TEC5, field for field, the mixer is not asked after the key
    // and the only waits are the session poll's 16 (guard).
    [Test]
    public async Task WithTheAidOffTheKeysReceiptCarriesNoMixer()
    {
        int afterReads = 0;
        var waits = new Waits();
        (JsonElement result, _) = await ToggleAsync(() => [Browser], _ =>
        {
            afterReads++;
            return [Browser];
        }, aid: "none", waits: waits);

        Assert.Multiple(() =>
        {
            Assert.That(result.EnumerateObject().Select(static field => field.Name), Is.EqualTo(new[]
            {
                "version", "done", "key", "mediaSessionOfAnyPlayer", "effect", "playerThatTookIt", "effectReadBack",
            }));
            Assert.That(afterReads, Is.Zero);
            Assert.That(waits.Count, Is.EqualTo(16));
        });
    }

    // RVTEC5 (revisión a ciegas, 1): with the read before the key not made, an empty read after it does not end the wait:
    // a player that sounds at the third read is named.
    [Test]
    public async Task WithNothingReadBeforeTheKeyAnEmptyReadAfterItDoesNotEndTheWait()
    {
        (JsonElement result, _) = await ToggleAsync(
            static () => throw new InvalidOperationException("the mixer did not answer"), read => read >= 2 ? [Player] : []);

        Assert.Multiple(() =>
        {
            Assert.That(result.GetProperty("defaultOutputSoundBeforeKey").GetString(), Is.EqualTo("not_read"));
            Assert.That(Processes(result.GetProperty("defaultOutputSoundAfterKey")), Is.EqualTo(new[] { "tonalplayer" }));
        });
    }

    // RVTEC5 (3): a mixer that does not come back before the key is not asked again after it (no more blocked reads).
    [Test]
    public async Task AMixerThatHungBeforeTheKeyIsNotAskedAfterIt()
    {
        using var never = new ManualResetEventSlim(false);
        int beforeReads = 0, afterReads = 0;
        try
        {
            (JsonElement result, _) = await ToggleAsync(
                () =>
                {
                    if (beforeReads++ > 0)
                        never.Wait(TimeSpan.FromSeconds(30));
                    return [];
                },
                _ =>
                {
                    afterReads++;
                    return [];
                },
                mixerReadLimit: TimeSpan.FromMilliseconds(200));

            Assert.Multiple(() =>
            {
                Assert.That(result.GetProperty("defaultOutputSoundBeforeKey").GetString(), Is.EqualTo("not_read"));
                Assert.That(result.GetProperty("defaultOutputSoundAfterKey").GetString(), Is.EqualTo("not_read"));
                Assert.That(afterReads, Is.Zero);
            });
        }
        finally
        {
            never.Set();
        }
    }

    // RVTEC5 (2): the turn cancelled while the mixer is read after the key: the key was sent, so its receipt stays (done),
    // with what sounds after it «not_read».
    [Test]
    public async Task ATurnCancelledAfterTheKeyKeepsTheKeysReceiptWithNothingReadAfterIt()
    {
        using IDisposable aids = ModelAids.Use("all");
        using var cancel = new CancellationTokenSource();
        (WindowsExternalCapabilityProvider provider, FakeDesktopKeyboard keyboard, _) = Chain(
            new Tab(), sounding: () => [], soundingAfterKey: _ =>
            {
                cancel.Cancel();
                return [Player];
            });
        using (provider)
        {
            ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
                "media.control", Json("""{"action":"toggle"}"""), cancel.Token);

            JsonElement result = receipt.Result ?? throw new AssertionException("the key's receipt has no result");
            Assert.Multiple(() =>
            {
                Assert.That(keyboard.Chords.Single(), Is.EqualTo(new ushort[] { 0xB3 }));
                Assert.That(result.GetProperty("done").GetString(), Is.EqualTo("media key sent to Windows"));
                Assert.That(result.GetProperty("defaultOutputSoundAfterKey").GetString(), Is.EqualTo("not_read"));
            });
        }
    }
}
