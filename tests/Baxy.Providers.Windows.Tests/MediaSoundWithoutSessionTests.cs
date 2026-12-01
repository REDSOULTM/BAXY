using System.Text.Json;
using Baxy.Providers.Windows.Audio;
using Baxy.Providers.Windows.External;
using Baxy.Providers.Windows.Infrastructure;
using NUnit.Framework;

namespace Baxy.Providers.Windows.Tests;

/// <summary>
/// MSES1 (LIMITES fila 1; MED3 punto 1b): a request to pause a video, with a video sounding in a browser that publishes no media
/// session. Windows lists no session, media.control failed with media_session_not_found and nothing else, and the 4B told
/// «no hay nada reproduciéndose» 15 of 15 with the video sounding. The failure now says first what is true: what sounds,
/// that it publishes no media controls, that this call cannot pause it and that nothing was pressed. No call is offered.
/// Fake sessions and mixer: the names are made up.
/// </summary>
[TestFixture]
public sealed class MediaSoundWithoutSessionTests
{
    // I166: a shown name that folds to the process name is not repeated in parentheses (NoSession); this one is not.
    private static readonly AudioSessionProgram Browser = new("lumen", "Lumen Browser");
    private static readonly AudioSessionProgram Chat = new("charlador", null);

    [TestCase("media.control")]
    [TestCase("media.status")]
    [TestCase("media.seek.relative")]
    public void NoSessionWithSoundInTheMixerSaysWhatSoundsAndThatNothingWasPressed(string operation)
    {
        using IDisposable setting = ModelAids.Use("all");

        ExternalCapabilityReceipt receipt = WindowsMediaSessionAdapter.NoSession(operation, [Browser]);

        Assert.That(receipt.Result, Is.Not.Null, "media_session_not_found said nothing of what sounds");
        JsonElement result = receipt.Result!.Value;
        JsonElement sounding = result.GetProperty("soundWithoutMediaControls");
        Assert.Multiple(() =>
        {
            Assert.That(receipt.ErrorCode, Is.EqualTo("media_session_not_found"));
            Assert.That(receipt.Verified, Is.False);
            Assert.That(receipt.EffectObserved, Is.False);
            Assert.That(receipt.EffectMayHaveOccurred, Is.False);
            Assert.That(sounding.GetArrayLength(), Is.EqualTo(1));
            Assert.That(sounding[0].GetProperty("process").GetString(), Is.EqualTo("lumen"));
            Assert.That(sounding[0].GetProperty("name").GetString(), Is.EqualTo("Lumen Browser"));
            Assert.That(result.GetProperty("mediaSessions").GetInt32(), Is.EqualTo(0));
            Assert.That(result.GetProperty("pressed").GetBoolean(), Is.False);
            Assert.That(result.GetProperty("next").GetString(), Does.StartWith("sound plays in lumen (Lumen Browser)"));
            Assert.That(result.GetProperty("next").GetString(), Does.Contain("this call cannot pause"));
        });
    }

    // R1 of MED3 named the browser and the model offered to pause it, which it cannot: the failure names no call.
    [Test]
    public void TheFailureOffersNoCall()
    {
        using IDisposable setting = ModelAids.Use("all");

        string next = WindowsMediaSessionAdapter.NoSession("media.control", [Browser, Chat])
            .Result!.Value.GetProperty("next").GetString()!;

        Assert.Multiple(() =>
        {
            // «this call cannot pause» says what this call is; what must not be there is another call to make.
            Assert.That(next, Does.Not.Contain("media."));
            Assert.That(next, Does.Not.Contain("media_"));
            Assert.That(next, Does.Not.Contain("with {"));
            Assert.That(next, Does.StartWith("sound plays in lumen (Lumen Browser), charlador,"));
        });
    }

    // The mixer could not be read (or was not asked: a fake, the aid off, a source named): media_session_not_found as
    // before, with no result. It says nothing of what sounds, because nobody read it.
    [Test]
    public void AMixerThatWasNotReadLeavesTheFailureAsBefore()
    {
        using IDisposable setting = ModelAids.Use("all");

        ExternalCapabilityReceipt receipt = WindowsMediaSessionAdapter.NoSession("media.control", null);

        Assert.Multiple(() =>
        {
            Assert.That(receipt.ErrorCode, Is.EqualTo("media_session_not_found"));
            Assert.That(receipt.Result, Is.Null);
        });
    }

    // MSES2 (RVL14 A-2): the mixer was read and nothing sounds in it. That is a fact, and the read that failed is not
    // the same receipt: this one carries mixerRead (and the empty list, which is the provider's «no player here» too).
    [Test]
    public void AMixerReadWithNothingSoundingCarriesThatItWasRead()
    {
        using IDisposable setting = ModelAids.Use("all");

        ExternalCapabilityReceipt receipt = WindowsMediaSessionAdapter.NoSession("media.control", []);

        Assert.That(receipt.Result, Is.Not.Null, "a mixer read with nothing in it was told like one that was not read");
        JsonElement result = receipt.Result!.Value;
        Assert.Multiple(() =>
        {
            Assert.That(receipt.ErrorCode, Is.EqualTo("media_session_not_found"));
            Assert.That(receipt.Verified, Is.False);
            Assert.That(receipt.EffectObserved, Is.False);
            Assert.That(receipt.EffectMayHaveOccurred, Is.False);
            Assert.That(result.GetProperty("mixerRead").GetBoolean(), Is.True);
            Assert.That(result.GetProperty("soundWithoutMediaControls").GetArrayLength(), Is.EqualTo(0));
            Assert.That(result.GetProperty("mediaSessions").GetInt32(), Is.EqualTo(0));
            Assert.That(result.GetProperty("authority").GetString(), Is.EqualTo("windows_core_audio_session_meter"));
            Assert.That(result.TryGetProperty("pressed", out _), Is.False);   // the chain may still press the key: not said here
        });
    }

    // What sounds carries mixerRead too: it was read.
    [Test]
    public void AMixerReadWithSomethingSoundingCarriesThatItWasRead()
    {
        using IDisposable setting = ModelAids.Use("all");

        JsonElement result = WindowsMediaSessionAdapter.NoSession("media.control", [Browser]).Result!.Value;

        Assert.That(result.GetProperty("mixerRead").GetBoolean(), Is.True);
    }

    [Test]
    public void WithTheAidOffTheFailureIsAsBefore()
    {
        using IDisposable setting = ModelAids.Use("none");

        Assert.Multiple(() =>
        {
            Assert.That(WindowsMediaSessionAdapter.NoSession("media.control", [Browser]).Result, Is.Null);
            Assert.That(WindowsMediaSessionAdapter.NoSession("media.control", []).Result, Is.Null);
        });
    }

    // The same application with two sessions is named once, and blank process names are left out.
    [Test]
    public void EachSoundingApplicationIsNamedOnce()
    {
        using IDisposable setting = ModelAids.Use("all");

        JsonElement sounding = WindowsMediaSessionAdapter.NoSession(
                "media.control", [Browser, new AudioSessionProgram("LUMEN", null), new AudioSessionProgram(" ", null)])
            .Result!.Value.GetProperty("soundWithoutMediaControls");

        Assert.That(sounding.GetArrayLength(), Is.EqualTo(1));
    }

    // RVW16A I2: when only something with no process name sounds, the failure says nothing of the mixer (no «mixerRead»
    // with an empty list, which the model reads as «nothing sounds»): the code alone, as with a mixer nobody read.
    [Test]
    public void OnlySomethingWithNoNameSoundingLeavesTheFailureAlone()
    {
        using IDisposable setting = ModelAids.Use("all");

        Assert.That(WindowsMediaSessionAdapter.NoSession("media.control", [new AudioSessionProgram("", null)]).Result, Is.Null);
    }

    // RVW15 (D1): an active session of the default output whose process cannot be named (it ended, or Windows will not say)
    // still sounds: it is kept, with no name, so that an empty list is «nothing sounds» and the receipt says «not_read» for
    // it. Only the system sounds and a session that is not active are left out.
    [Test]
    public void ASoundingSessionWhoseProcessHasNoNameIsKeptWithoutOne()
    {
        string? shownFor = null;
        int namesAsked = 0;
        AudioSessionProgram? unnamed = WindowsCoreAudioPlatform.SoundingProgram(false, true, () => null, () => shownFor = "asked");
        AudioSessionProgram? named = WindowsCoreAudioPlatform.SoundingProgram(false, true, () => "lumen", () => "Lumen");
        AudioSessionProgram? system = WindowsCoreAudioPlatform.SoundingProgram(true, true, () => { namesAsked++; return "audiodg"; }, () => null);
        AudioSessionProgram? idle = WindowsCoreAudioPlatform.SoundingProgram(false, false, () => { namesAsked++; return "lumen"; }, () => null);

        Assert.Multiple(() =>
        {
            Assert.That(unnamed, Is.EqualTo(new AudioSessionProgram(string.Empty, null)));
            Assert.That(shownFor, Is.Null, "no name is read for a process that has none");
            Assert.That(named, Is.EqualTo(new AudioSessionProgram("lumen", "Lumen")));
            Assert.That(system, Is.Null, "system sounds");
            Assert.That(idle, Is.Null, "not active");
            Assert.That(namesAsked, Is.Zero, "the process name is read only for a session that may sound");
        });
    }

    // MSES2 (RVL14 A-3): BAXY's voice leaves through the mind's Python process, a sibling of this one under the App, so it
    // sounded as «something that publishes no media controls». The process table is simulated: the App (100) started this
    // process (200) and the mind (300), which started a helper (310); a browser (400) and a chat (410) are somebody else's.
    [Test]
    public void TheVoiceOfBaxyIsNotCountedAsSomethingThatSounds()
    {
        var parents = Table(new Dictionary<int, int> { [4] = 1, [100] = 4, [200] = 100, [300] = 100, [310] = 300, [400] = 4, [410] = 1 });
        IReadOnlySet<uint> baxy = WindowsCoreAudioPlatform.BaxyProcessIds(200, parents);

        IReadOnlyList<AudioSessionProgram> shown = WindowsCoreAudioPlatform.OutsideBaxy(
            [(300, new AudioSessionProgram("python", null)), (310, new AudioSessionProgram("helper", null)),
             (200, new AudioSessionProgram("core", null)), (400, Browser), (410, Chat)],
            baxy);

        Assert.That(shown.Select(static program => program.Process), Is.EqualTo(new[] { "lumen", "charlador" }));
    }

    // MSES3 (RVL24 B1): what this process (the core) starts for the person (the application that opens a video, the browser
    // with its UIA flag) hangs from the core, and is not BAXY's: it is what sounds. The App (100) started the core (200)
    // and the mind (300); the core started a player (210) and its audio helper (211).
    [Test]
    public void WhatTheCoreOpensForThePersonStillCountsAsSomethingThatSounds()
    {
        var parents = Table(new Dictionary<int, int> { [4] = 1, [100] = 4, [200] = 100, [300] = 100, [210] = 200, [211] = 210 });
        IReadOnlySet<uint> baxy = WindowsCoreAudioPlatform.BaxyProcessIds(200, parents);

        IReadOnlyList<AudioSessionProgram> shown = WindowsCoreAudioPlatform.OutsideBaxy(
            [(300, new AudioSessionProgram("python", null)), (210, Browser), (211, Chat)], baxy);

        Assert.Multiple(() =>
        {
            Assert.That(shown.Select(static program => program.Process), Is.EqualTo(new[] { "lumen", "charlador" }));
            Assert.That(baxy, Does.Contain(300u).And.Contain(200u).And.Not.Contain(210u).And.Not.Contain(211u));
        });
    }

    // Without a parent in the table (it ended, or it is not readable) the tree is this process alone: nothing else is
    // taken for BAXY's.
    [Test]
    public void WithoutAParentInTheTableOnlyThisProcessIsBaxys()
    {
        IReadOnlySet<uint> baxy = WindowsCoreAudioPlatform.BaxyProcessIds(200, Table(new Dictionary<int, int> { [200] = 999, [300] = 999 }));

        Assert.That(baxy, Is.EquivalentTo(new uint[] { 200 }));
    }

    // I171 (A3 of RVL26): Windows keeps a process's parent id after the parent ended, and ids are reused. A game of the
    // person (500) started before the App (100) by a launcher that ended, whose id the App holds now, is not BAXY's: it
    // still sounds. And a parent id of this process held now by a process younger than it is not the App: this process alone.
    [Test]
    public void AChildOlderThanItsParentIsNotBaxys()
    {
        var parents = Table(new Dictionary<int, int> { [4] = 1, [100] = 4, [200] = 100, [300] = 100, [310] = 300 });
        var withGame = new Dictionary<int, (int Parent, DateTime Started)>(parents)
        {
            [500] = (100, Start.AddSeconds(1)), [510] = (500, Start.AddSeconds(2)),
        };

        IReadOnlySet<uint> baxy = WindowsCoreAudioPlatform.BaxyProcessIds(200, withGame);
        IReadOnlyList<AudioSessionProgram> shown = WindowsCoreAudioPlatform.OutsideBaxy(
            [(300, new AudioSessionProgram("python", null)), (500, Browser), (510, Chat)], baxy);

        var reused = new Dictionary<int, (int Parent, DateTime Started)>
        {
            [100] = (4, Start.AddSeconds(900)), [200] = (100, Start.AddSeconds(200)), [300] = (100, Start.AddSeconds(950)),
        };

        Assert.Multiple(() =>
        {
            Assert.That(baxy, Is.EquivalentTo(new uint[] { 100, 200, 300, 310 }));
            Assert.That(shown.Select(static program => program.Process), Is.EqualTo(new[] { "lumen", "charlador" }));
            Assert.That(WindowsCoreAudioPlatform.BaxyProcessIds(200, reused), Is.EquivalentTo(new uint[] { 200 }));
        });
    }

    private static readonly DateTime Start = new(2026, 11, 20, 8, 0, 0, DateTimeKind.Utc);

    // A process table whose every process started after its parent: a second after it per id (the ids of the tables here
    // grow from parent to child), so the start times change nothing of what these tests show.
    private static Dictionary<int, (int Parent, DateTime Started)> Table(Dictionary<int, int> parents) =>
        parents.ToDictionary(static entry => entry.Key, static entry => (entry.Value, Start.AddSeconds(entry.Key)));

    // The YouTube tab's «no tab of mine» that comes after it never replaces what the mixer said (the chain keeps the
    // first failure that read something: WindowsExternalCapabilityProvider.DispatchAsync).
    [Test]
    public async Task TheProviderKeepsWhatSoundsOverTheTabsNotFound()
    {
        using IDisposable setting = ModelAids.Use("all");
        var media = new Fixed(WindowsMediaSessionAdapter.NoSession("media.control", [Browser]));
        var tab = new Fixed(ExternalJson.Failure("media.control", "youtube_tab_not_found"));
        using var provider = new WindowsExternalCapabilityProvider([media, tab]);

        ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
            "media.control", JsonDocument.Parse("""{"action":"pause"}""").RootElement.Clone(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(tab.Invoked, Is.True);
            Assert.That(receipt.ErrorCode, Is.EqualTo("media_session_not_found"));
            Assert.That(receipt.Result?.TryGetProperty("soundWithoutMediaControls", out _), Is.True);
        });
    }

    // Tanda 5 as before: a later failure that read its own player (the YouTube tab's video, not playing) answers more
    // than the system's «no session», with or without what sounds in the mixer.
    [Test]
    public async Task ALaterFailureThatReadItsPlayerStillAnswers()
    {
        using IDisposable setting = ModelAids.Use("all");
        JsonElement read = JsonDocument.Parse("""{"version":1,"playing":false}""").RootElement.Clone();
        var media = new Fixed(WindowsMediaSessionAdapter.NoSession("media.control", [Browser]));
        var tab = new Fixed(ExternalJson.Failure("media.control", "youtube_tab_not_playing") with { Result = read });
        using var provider = new WindowsExternalCapabilityProvider([media, tab]);

        ExternalCapabilityReceipt receipt = await provider.InvokeAsync(
            "media.control", JsonDocument.Parse("""{"action":"pause"}""").RootElement.Clone(), CancellationToken.None);

        Assert.That(receipt.ErrorCode, Is.EqualTo("youtube_tab_not_playing"));
    }

    [TestCase(new[] { 0f, 0f, 0f, 0f }, false)]
    [TestCase(new[] { 0f, 0.02f, 0f, 0f }, true)]
    public void AnActiveSessionSoundsWhenOneReadOfItsMeterIsAboveZero(float[] peaks, bool sounds) =>
        Assert.That(WindowsCoreAudioPlatform.Sounds(peaks), Is.EqualTo(sounds));

    private sealed class Fixed(ExternalCapabilityReceipt receipt) : IExternalOperationAdapter
    {
        internal bool Invoked { get; private set; }

        public bool CanHandle(string operation) => operation == receipt.Operation;

        public ValueTask<ExternalCapabilityReceipt> InvokeAsync(
            string operation, JsonElement arguments, CancellationToken cancellationToken)
        {
            Invoked = true;
            return ValueTask.FromResult(receipt);
        }
    }
}
