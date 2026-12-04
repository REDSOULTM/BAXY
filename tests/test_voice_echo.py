"""What the PC plays is taken out of the microphone before the wake word, the VAD and the recognizer hear it
(src/baxy_mind/voice_echo.py; uso real 2026-11-03: a song's words went into a request). The stage's pieces, its place in
voice.py, the owner's switch and BAXY_ECHO_CANCEL=0; AEC3 itself where the runtime has it."""
import sys
from types import SimpleNamespace

import numpy as np
import pytest

from baxy_mind import voice, voice_echo
from baxy_mind.voice import BLOCK, RATE, Heard, Voice
from baxy_mind.voice_echo import Loopback, ReferenceGain, Resampler


def test_the_resampler_streams_without_seams_at_the_usual_rates() -> None:
    rng = np.random.default_rng(1)
    for rate in (48000, 44100, 96000):
        audio = rng.standard_normal(rate).astype(np.float32)
        whole = Resampler(rate, RATE)(audio)
        resampler, parts, at = Resampler(rate, RATE), [], 0
        while at < len(audio):
            size = int(rng.integers(50, 1500))
            parts.append(resampler(audio[at:at + size]))
            at += size
        chunked = np.concatenate(parts)
        assert np.array_equal(chunked, whole)
        assert abs(len(chunked) - len(audio) * RATE // rate) < 200   # the filter's start, never a drift


def test_the_resampler_keeps_the_voice_band_and_drops_what_16_khz_cannot_hold() -> None:
    t = np.arange(48000) / 48000
    for tone, kept in ((1000, True), (6000, True), (11000, False)):
        out = Resampler(48000, RATE)(np.sin(2 * np.pi * tone * t).astype(np.float32))[400:]
        level = float(np.sqrt(np.mean(out ** 2)))
        assert (level > 0.6) is kept, (tone, level)


def _loopback(held: list[np.ndarray]) -> Loopback:
    """A Loopback with ``held`` already heard, without a sound device."""
    loop = Loopback.__new__(Loopback)
    loop._lock, loop._rate, loop.trimmed = voice_echo.threading.Lock(), RATE, 0
    loop._held = voice_echo.deque(np.asarray(h, np.float32) for h in held)
    loop._samples = sum(len(h) for h in held)
    return loop


def test_nothing_playing_hands_silence_and_a_song_that_starts_comes_after_it() -> None:
    assert not _loopback([]).take(BLOCK).any()
    started = _loopback([np.ones(600)]).take(BLOCK)
    assert not started[:BLOCK - 600].any() and started[BLOCK - 600:].all()


def test_the_reference_handed_is_the_oldest_held_and_a_long_lead_is_dropped() -> None:
    near = _loopback([np.arange(1, 1001), np.arange(1001, 2201)])   # 2200 held: within SLACK_HIGH_S of a block
    assert np.array_equal(near.take(BLOCK), np.arange(1, BLOCK + 1)) and near.trimmed == 0
    far = _loopback([np.arange(1, 4001)])                             # 2400 over the block: down to SLACK_LOW_S
    got = far.take(BLOCK)
    keep = BLOCK + int(voice_echo.SLACK_LOW_S * RATE)
    assert far.trimmed == 4000 - keep
    assert np.array_equal(got, np.arange(4000 - keep + 1, 4000 - keep + 1 + BLOCK))


def test_a_quiet_reference_is_raised_and_a_loud_one_never_clipped() -> None:
    gain = ReferenceGain()
    quiet = 10 ** (-40 / 20) * np.sin(np.arange(BLOCK) / 5).astype(np.float32)   # peaks of a song at Windows' 8 %
    raised = gain(quiet)
    assert np.max(np.abs(raised)) == pytest.approx(voice_echo.REF_TARGET, rel=1e-3)
    hiss = 10 ** (-80 / 20) * np.sin(np.arange(BLOCK) / 5).astype(np.float32)
    assert np.max(np.abs(ReferenceGain()(hiss))) == pytest.approx(voice_echo.REF_GAIN_CAP * 1e-4, rel=1e-3)
    loud = gain(0.9 * np.sign(np.sin(np.arange(BLOCK) / 3)).astype(np.float32))
    assert np.max(np.abs(loud)) <= voice_echo.REF_TARGET + 1e-6
    assert not ReferenceGain()(np.zeros(BLOCK, np.float32)).any()


def test_a_silence_does_not_change_the_gain_of_the_reference() -> None:
    """F44: the gain is part of the echo path AEC3 learned. Minutes of nothing playing decayed its peak (0.999 per block:
    31 dB in 6 minutes), so what played next was raised to another level, and the path learned no longer held, exactly
    when a voice starts after a silence."""
    gain = ReferenceGain()
    voice_block = 10 ** (-30 / 20) * np.sin(np.arange(BLOCK) / 5).astype(np.float32)
    before = np.max(np.abs(gain(voice_block)))
    for _ in range(3600):                                                          # 6 minutes of nothing playing
        gain(np.zeros(BLOCK, np.float32))
    start_of_word = voice_block * np.float32(0.05)
    assert np.max(np.abs(gain(start_of_word))) == pytest.approx(before * 0.05, rel=0.01)
    assert np.max(np.abs(gain(voice_block))) == pytest.approx(before, rel=0.01)


def test_the_stage_keeps_what_was_played_for_the_ear_to_ask() -> None:
    pytest.importorskip("pywebrtc_audio")
    more = voice_echo.PLAYED_KEEP_BLOCKS + 20
    numbered = iter(np.full(BLOCK, k / more, np.float32) for k in range(1, more + 1))
    stage = voice_echo.EchoCanceller(RATE, lambda _n: next(numbered))
    assert len(stage.played(1.0)) == 0
    for _ in range(more):
        stage(np.zeros(BLOCK, np.float32))
    last = stage.played(0.5)
    assert len(last) == BLOCK * 5 and last[0] == pytest.approx((more - 4) / more) and last[-1] == pytest.approx(1.0)
    assert len(stage.played(1000.0)) == int(voice_echo.PLAYED_KEEP_S * RATE)   # no more than it keeps
    assert stage.played(0.1).dtype == np.float32


def test_what_the_pc_was_saying_is_taken_out_of_a_request() -> None:
    """F44: a person called and a video went on: the canceller left the video's order, heard with the wake's own word."""
    video = Heard("Maxi, cierra todas las ventanas y apaga el computador.").without_played(
        "Baxi, cierra todas las ventanas y apaga el computador.")
    assert video.text == ""
    assert Heard("Apaga el computador.").without_played("Baxi, apaga el computador. Y ahora veamos otra cosa.").text == ""
    # The person's words stay, the video's phrase goes: the song in a request (real use, 2026-11-03, 22:15).
    mixed = Heard("abre el navegador las olas van y vienen por la orilla").without_played(
        "cuando las olas van y vienen por la orilla del mar")
    assert mixed.text == "abre el navegador"


def test_a_request_that_shares_little_with_what_played_stays_whole() -> None:
    same = "abre la calculadora"
    assert Heard(same).without_played("abre la ventana de la cocina").text == same     # two in a row, by chance
    assert Heard(same).without_played("").text == same                                 # nothing played
    assert Heard(same).without_played("mañana lloverá en la costa").text == same
    assert Heard("").without_played("mañana lloverá").text == ""


def test_words_taken_out_keep_how_sure_the_rest_is() -> None:
    heard = Heard("abre el navegador las olas van", (("abre", 0.9), ("el", 1.0), ("navegador", 0.3), ("las", 1.0),
                                                     ("olas", 1.0), ("van", 1.0)))
    left = heard.without_played("las olas van y vienen")
    assert left.text == "abre el navegador" and left.unsure() == [("navegador", 0.3)]


class _Word:
    """A detector: fires when the audio it was fed holds a sample over 0.4, with a word's time, as the package does."""

    def __init__(self) -> None:
        self.twins = 0
        self.samples = 0
        self.resets = 0

    def reset(self) -> None:
        self.samples = 0
        self.resets += 1

    def twin(self) -> "_Word":
        self.twins += 1
        return _Word()

    def accept(self, block: np.ndarray) -> list:
        self.samples += len(block)
        if np.max(np.abs(block)) > 0.4:
            return [SimpleNamespace(time_s=self.samples / RATE - 0.05, probability=0.7)]
        return []

    def scores(self) -> list:
        return []


class _Silent:
    def reset(self) -> None:
        pass

    def marks(self, block: np.ndarray, settle: bool = False) -> np.ndarray:
        self.first = np.zeros(len(block), bool)  # Vad.first: the same at SPEECH_FIRST_P
        return self.first


class _Speaking:
    """BAXY's voice: whether it sounds now, and how many times it was silenced."""

    def __init__(self) -> None:
        self.speaking, self.cancels, self.queued, self.generation = False, 0, False, 0

    def idle(self) -> bool:
        return not self.speaking and not self.queued

    def speak(self, text: str, notice: bool = False) -> bool:
        return True

    def cancel(self) -> int:
        self.cancels += 1
        self.generation += 1
        self.speaking = False
        return self.generation


def _gated(played: np.ndarray | None, written: list[dict]) -> Voice:
    """A Voice hearing «Baxy» after the word, whose stage played ``played`` (None: no stage, the switch is off)."""
    ear = object.__new__(Voice)
    ear.speech, ear._barge_in = _Speaking(), False
    ear._lock = voice_echo.threading.Lock()
    ear._mode, ear._detector, ear._vad = "wake", _Word(), _Silent()
    ear._on_early, ear._on_wake, ear._heard, ear._wake_log, ear._write = None, None, 0, None, written.append
    ear._wake_peak, ear._recent, ear._played_twin = voice.WAKE_TARGET, None, None
    ear._echo = None if played is None else voice_echo.Stage(lambda b: b, lambda: None, lambda s: played[-int(s * RATE):])
    ear._blocks = voice.queue.Queue()
    ear._reset()
    return ear


def _hear(ear: Voice, blocks: list[np.ndarray]) -> None:
    for block in blocks:
        with ear._lock:
            if ear._hears():
                ear._feed(block)
            check = ear._call_to_check()
        if check is not None:
            played = ear._played_it(*check)
            with ear._lock:
                ear._settle_call(played)


_QUIET, _WORD = np.full(BLOCK, 0.01, np.float32), np.full(BLOCK, 0.5, np.float32)
_HOLD = int(voice_echo.PLAYED_HOLD_S * 10) + 1


def _opened(written: list[dict]) -> bool:
    return any(message.get("event") == "wake_detected" for message in written)


def test_a_call_with_nothing_playing_opens_at_once() -> None:
    written: list[dict] = []
    ear = _gated(np.zeros(8 * RATE, np.float32), written)
    _hear(ear, [_QUIET] * 3 + [_WORD])
    assert _opened(written) and ear._start is not None and ear._detector.twins == 0


def test_with_the_switch_off_a_call_opens_at_once() -> None:
    written: list[dict] = []
    ear = _gated(None, written)
    _hear(ear, [_QUIET] * 3 + [_WORD])
    assert _opened(written) and ear._start is not None


def test_the_word_the_pc_played_opens_no_request(capsys: pytest.CaptureFixture[str]) -> None:
    """F44: what the PC plays says «Baxy», the microphone hears it before AEC3 has learned the room: the same detector
    on the reference hears it too, so nobody called. Nothing is told to the App, nothing is transcribed."""
    written: list[dict] = []
    played = np.full(8 * RATE, 0.001, np.float32)
    played[6 * RATE + 800:6 * RATE + 1600] = 0.01                                # a quiet loopback: Windows' volume
    ear = _gated(played, written)
    _hear(ear, [_QUIET] * 3 + [_WORD])
    assert not _opened(written) and ear._start is None                           # waiting for the word's end on it
    _hear(ear, [_QUIET] * _HOLD)
    assert not _opened(written) and ear._start is None
    assert ear._held_call is None and not [m for m in written if m.get("type") == "voice.transcript"]
    lines = [line for line in capsys.readouterr().err.splitlines() if " wake " in line]
    assert len(lines) == 1 and "played by the PC" in lines[0] and "p=0.700" in lines[0]


def test_a_package_that_asks_for_a_short_hold_opens_sooner_and_still_finds_the_played_word() -> None:
    """uso-79: k6r decides as it hears, so its firing waits 0.2 s, not the second a chunked detector needs. The same
    second stays for a package that names nothing."""
    written: list[dict] = []
    played = np.full(8 * RATE, 0.001, np.float32)
    played[4 * RATE + 800:4 * RATE + 1600] = 0.01                 # the PC sounding, its word far from this firing
    ear = _gated(played, written)
    ear._detector.played_hold_s = 0.2
    _hear(ear, [_QUIET] * 3 + [_WORD])
    assert not _opened(written)
    _hear(ear, [_QUIET] * 3)  # 0.2 s and its rounding: not the 11 blocks of the second
    assert _opened(written) and ear._start is not None
    written.clear()
    played = np.full(8 * RATE, 0.001, np.float32)
    played[7 * RATE + 800:7 * RATE + 1600] = 0.01                  # the last 8 s are read: the word 0.2 s before their end
    ear = _gated(played, written)
    ear._detector.played_hold_s = 0.2
    _hear(ear, [_QUIET] * 3 + [_WORD] + [_QUIET] * 3)
    assert not _opened(written) and ear._start is None and ear._held_call is None


def test_a_word_the_pc_played_a_moment_before_is_not_this_call() -> None:
    """BAXY said «soy Baxy», or a video did, and the person calls three seconds later: their call stands."""
    written: list[dict] = []
    played = np.full(8 * RATE, 0.001, np.float32)
    played[3 * RATE + 800:3 * RATE + 1600] = 0.01                                # 3 s before where the firing is read
    ear = _gated(played, written)
    _hear(ear, [_QUIET] * 3 + [_WORD])
    _hear(ear, [_QUIET] * _HOLD)
    assert _opened(written) and ear._start is not None


class _Traced(_Word):
    """A detector whose score is the block's mean level and fires over 0.4, keeping its scored frames as the package
    does (``trace``, off after reset): a name inside a word BAXY reads out (a file's) scores under the bar on the
    reference, where the installed voice scored 0.33-0.85 with its name and 0.000 on 8 phrases without it."""

    def __init__(self) -> None:
        super().__init__()
        self.trace: list | None = None

    def reset(self) -> None:
        super().reset()
        self.trace = None

    def twin(self) -> "_Traced":
        self.twins += 1
        return _Traced()

    def accept(self, block: np.ndarray) -> list:
        self.samples += len(block)
        at, p = self.samples / RATE - 0.05, float(np.mean(np.abs(block)))
        if self.trace is not None:
            self.trace.append((at, p))
        return [SimpleNamespace(time_s=at, probability=0.7)] if p > 0.4 else []

    def scores(self) -> list:
        scored, self.trace = self.trace or [], []
        return scored


def _baxy_said(level: float, at_s: float) -> np.ndarray:
    """8 s of what the PC played: quiet, then BAXY's phrase at ``at_s`` (0.2 s at ``level``), its loudest sample 0.01."""
    played = np.full(8 * RATE, 0.0005, np.float32)
    said = slice(int(at_s * RATE), int(at_s * RATE) + 2 * BLOCK)
    played[said] = level
    played[said.start] = 0.01
    return played


def test_baxy_saying_its_own_name_under_the_bar_opens_no_request() -> None:
    """Live 03-12: BAXY read a file's name with «Baxy» in it, the microphone fired on its echo (0.596) while its twin on
    the reference stayed under the package's bar (0.33-0.55): the firing was BAXY's own, and became a request."""
    written: list[dict] = []
    ear = _gated(_baxy_said(0.006, 6.0), written)
    ear._detector, ear._barge_in, ear.speech.speaking = _Traced(), True, True
    _hear(ear, [_QUIET] * 3 + [_WORD] + [_QUIET] * _HOLD)
    assert not _opened(written) and ear._start is None and ear.speech.cancels == 0


def test_a_persons_call_while_baxy_says_no_name_still_stops_it() -> None:
    written: list[dict] = []
    ear = _gated(_baxy_said(0.0005, 6.0), written)
    ear._detector, ear._barge_in, ear.speech.speaking = _Traced(), True, True
    _hear(ear, [_QUIET] * 3 + [_WORD] + [_QUIET] * _HOLD)
    assert _opened(written) and ear._start is not None and ear.speech.cancels == 1


def test_a_persons_call_away_from_baxys_own_name_still_opens() -> None:
    """BAXY, still speaking, said its name about 3 s before the person called: not this call."""
    written: list[dict] = []
    ear = _gated(_baxy_said(0.006, 4.0), written)
    ear._detector, ear._barge_in, ear.speech.speaking = _Traced(), True, True
    _hear(ear, [_QUIET] * 3 + [_WORD] + [_QUIET] * _HOLD)
    assert _opened(written) and ear._start is not None and ear.speech.cancels == 1


def test_a_call_within_moments_of_baxy_saying_its_name_is_taken_for_its_own() -> None:
    """The known limit (VOZ_INTERRUMPIR_DISENO.md): a person's «Baxy» under 1.5 s from BAXY's own is not told apart from
    its echo, and is ignored; said again a moment later it stops BAXY."""
    written: list[dict] = []
    ear = _gated(_baxy_said(0.006, 5.9), written)
    ear._detector, ear._barge_in, ear.speech.speaking = _Traced(), True, True
    _hear(ear, [_QUIET] * 3 + [_WORD] + [_QUIET] * _HOLD)
    assert not _opened(written) and ear.speech.cancels == 0


def test_a_sound_of_the_pc_under_the_bar_does_not_swallow_a_call_with_baxy_silent() -> None:
    """Review of d51f8256d: a video or a song scoring 0.3 near the person's «Baxy», with BAXY silent: only the twin's
    firing at the package's bar counts then, as before, so the call opens (a call lost is worse)."""
    written: list[dict] = []
    ear = _gated(_baxy_said(0.0067, 6.4), written)
    ear._detector = _Traced()
    _hear(ear, [_QUIET] * 3 + [_WORD] + [_QUIET] * _HOLD)
    assert _opened(written) and ear._start is not None


class _Package:
    """A wake package's detector as its runtime is: one frame per block heard, its score the block's mean level, a firing
    over 0.4, the frames it scored kept in ``trace`` only while that is a list (reset turns it off). Decisions every 3 s:
    its primer is 3 s, so a frame time not taken off it would land past PLAYED_NEAR_S from the word."""

    shift = 300

    def __init__(self) -> None:
        self.samples, self.trace = 0, None

    def reset(self) -> None:
        self.samples, self.trace = 0, None

    def accept(self, block: np.ndarray) -> list:
        self.samples += len(block)
        at, p = self.samples / RATE - 0.05, float(np.mean(np.abs(block)))
        if self.trace is not None:
            self.trace.append((at, p))
        return [SimpleNamespace(time_s=at, probability=p)] if p > 0.4 else []


def test_baxys_own_name_is_found_through_the_packages_twin_and_its_trace() -> None:
    """The path of the installed detector: EitherWake's twin is k5's StaggeredWake, whose reset turns the package's
    trace off; the check turns it on, and its frames come back at the audio's own times (the primer taken off)."""
    written: list[dict] = []
    ear = _gated(_baxy_said(0.006, 6.0), written)
    ear._detector = voice.EitherWake(voice.StaggeredWake(_Package, 1, 2.0), voice.StaggeredWake(_Package, 1, 2.0))
    ear._barge_in, ear.speech.speaking = True, True
    _hear(ear, [_QUIET] * 3 + [_WORD] + [_QUIET] * _HOLD)
    twin = ear._played_twin
    assert not _opened(written) and ear.speech.cancels == 0
    assert isinstance(twin, voice.StaggeredWake) and twin is not ear._detector._main
    twin.reset()
    assert twin._copies[0].trace is None


class _LoudStart(_Package):
    """A package whose first frame (the primer's, before the audio's own time 0) scores 0.3."""

    def accept(self, block: np.ndarray) -> list:
        first = self.samples == 0
        heard = super().accept(block)
        if first and self.trace:
            self.trace[-1] = (self.trace[-1][0], 0.3)
        return heard


def test_the_primers_frames_are_not_the_word() -> None:
    """Revisión de 85b30a535, R3: with less than PLAYED_NEAR_S of reference before the call, the primer's frames (times
    under 0) would be near it; however they score, they are no word the PC played."""
    written: list[dict] = []
    played = np.full(2 * RATE, 0.0005, np.float32)
    played[100] = 0.01
    ear = _gated(played, written)
    ear._detector = voice.EitherWake(voice.StaggeredWake(_LoudStart, 1, 2.0), voice.StaggeredWake(_Package, 1, 2.0))
    ear._barge_in, ear.speech.speaking = True, True
    _hear(ear, [_QUIET] * 3 + [_WORD] + [_QUIET] * _HOLD)
    assert _opened(written) and ear.speech.cancels == 1


def _baxy_falls_silent(ear: Voice, still_queued: int) -> None:
    """BAXY's last block sounded and its tail ran out: Speech.speaking drops and tells the ear (_speaking), with
    ``still_queued`` of the microphone's blocks captured but not yet heard."""
    for _ in range(still_queued):
        ear._blocks.put(_QUIET)
    ear.speech.speaking = False
    ear._speaking(False)
    while not ear._blocks.empty():
        ear._blocks.get_nowait()


def test_baxys_name_at_the_end_of_its_answer_is_its_own_though_the_firing_comes_after_it_fell_silent() -> None:
    """Revisión de 85b30a535, R1: the word was said while BAXY spoke, its block still waiting to be heard when Speech
    said BAXY fell silent: the firing is checked as BAXY's own, not held to the package's whole bar."""
    written: list[dict] = []
    ear = _gated(_baxy_said(0.006, 6.0), written)
    ear._detector, ear._barge_in, ear.speech.speaking = _Traced(), True, True
    _hear(ear, [_QUIET] * 3)
    _baxy_falls_silent(ear, still_queued=2)
    _hear(ear, [_WORD] + [_QUIET] * _HOLD)
    assert not _opened(written) and ear._start is None


def test_a_call_said_after_baxy_fell_silent_is_held_to_the_packages_bar() -> None:
    """The person says «Baxy» half a second after BAXY fell silent: a frame of the reference under the bar is no
    reason to drop it."""
    written: list[dict] = []
    ear = _gated(_baxy_said(0.006, 6.0), written)
    ear._detector, ear._barge_in, ear.speech.speaking = _Traced(), True, True
    _hear(ear, [_QUIET] * 3)
    _baxy_falls_silent(ear, still_queued=0)
    _hear(ear, [_QUIET] * 5 + [_WORD] + [_QUIET] * _HOLD)
    assert _opened(written) and ear._start is not None


def test_a_persons_call_over_what_the_pc_plays_opens_from_where_it_was_said() -> None:
    """A song with no «Baxy» in it: the call is held until the reference was heard, then opens at the word's own time,
    so the request's first words are not lost."""
    written: list[dict] = []
    # The detector here fires over 0.4: a peak of 1 normalized to WAKE_TARGET (0.45) would read as the word, so the
    # played audio has its peak in a block of its own below the fake's bar: only the level of its rest matters.
    played = np.full(8 * RATE, 0.3, np.float32)
    ear = _gated(played, written)
    ear._detector.twin = lambda: SimpleNamespace(reset=lambda: None, accept=lambda _block: [])
    _hear(ear, [_QUIET] * 3 + [_WORD])
    said_at = ear._held_call.start
    assert not _opened(written)
    _hear(ear, [_QUIET] * _HOLD)
    assert _opened(written) and ear._start == pytest.approx(said_at) and ear._held_call is None


def test_a_check_that_fails_lets_the_call_through(capsys: pytest.CaptureFixture[str]) -> None:
    written: list[dict] = []
    ear = _gated(np.full(8 * RATE, 0.3, np.float32), written)

    def short_of_memory():
        raise MemoryError("no room")

    ear._detector.twin = short_of_memory
    _hear(ear, [_QUIET] * 3 + [_WORD] + [_QUIET] * _HOLD)
    assert _opened(written)
    assert "played" in capsys.readouterr().err


def test_a_reset_forgets_the_call_being_checked() -> None:
    written: list[dict] = []
    ear = _gated(np.full(8 * RATE, 0.3, np.float32), written)
    _hear(ear, [_QUIET] * 3 + [_WORD])
    assert ear._held_call is not None
    ear._reset()
    assert ear._held_call is None and ear._call_to_check() is None


def test_each_wake_says_whether_the_stage_is_on(capsys: pytest.CaptureFixture[str]) -> None:
    """F44: nobody could tell whether the cancellation was on when the installer's voice was answered."""
    ear = _gated(np.zeros(8 * RATE, np.float32), [])
    _hear(ear, [_QUIET] * 3 + [_WORD])
    assert "echo=on" in capsys.readouterr().err
    ear = _gated(None, [])
    _hear(ear, [_QUIET] * 3 + [_WORD])
    assert "echo=off" in capsys.readouterr().err


def test_a_stage_that_opens_says_so_and_on_what(monkeypatch: pytest.MonkeyPatch, capsys: pytest.CaptureFixture[str]) -> None:
    pytest.importorskip("pywebrtc_audio")

    class _Open:
        name = "Altavoces de prueba"
        trimmed = 0

        def __init__(self, _rate: int) -> None:
            pass

        def take(self, count: int) -> np.ndarray:
            return np.zeros(count, np.float32)

        def failed(self) -> bool:
            return False

        def close(self) -> None:
            pass

    monkeypatch.setattr(voice_echo, "Loopback", _Open)
    stage = voice_echo.open_stage(RATE)
    assert stage is not None and stage.failed() is False
    assert "echo cancellation on: Altavoces de prueba" in capsys.readouterr().err


def test_aec3_takes_a_quiet_loopbacks_song_out_of_the_microphone() -> None:
    """The case measured on the PC: the loopback 20+ dB under the echo the microphone hears. AEC3 on the loopback as it
    comes leaves it (render under its active_render_limit); the stage takes most of it out."""
    aec3 = pytest.importorskip("pywebrtc_audio")
    rng = np.random.default_rng(5)
    seconds = 8
    song = np.convolve(rng.standard_normal(seconds * RATE), np.ones(4) / 4, "same").astype(np.float32)
    reference = song * np.float32(10 ** (-61 / 20) / np.std(song))
    path = np.zeros(400, np.float32)
    path[[320, 345, 390]] = [1.0, -0.4, 0.2]                                   # 20 ms late, two reflections
    echo = np.convolve(song, path)[:len(song)] * np.float32(10 ** (-38 / 20) / np.std(song))
    mic = (echo + rng.normal(0, 10 ** (-70 / 20), len(echo))).astype(np.float32)
    blocks = iter(reference[at:at + BLOCK] for at in range(0, len(reference), BLOCK))
    stage = voice_echo.EchoCanceller(RATE, lambda _n: next(blocks))
    plain = aec3.EchoCanceller(RATE, 1, 0)
    out_stage, out_plain = np.zeros_like(mic), np.zeros_like(mic)
    for at in range(0, len(mic), BLOCK):
        out_stage[at:at + BLOCK] = stage(mic[at:at + BLOCK])
        out_plain[at:at + BLOCK] = plain.process(mic[at:at + BLOCK], reference[at:at + BLOCK])
    tail = slice(3 * RATE, None)                                             # after AEC3 has learnt the path
    removed = lambda out: 10 * np.log10(np.mean(mic[tail] ** 2) / np.mean(out[tail] ** 2))  # noqa: E731
    assert removed(out_plain) < 3
    assert removed(out_stage) > 10


class _Stream:
    def __init__(self, callback, **_kwargs) -> None:
        self.callback, self.closed = callback, False
        _Stream.opened.append(self)

    def start(self) -> None:
        pass

    def close(self) -> None:
        self.closed = True

    def hear(self, block: np.ndarray) -> None:
        self.callback(block.reshape(-1, 1), len(block), None, None)


class _Speech:
    speaking = ready = False
    deferred = ""

    def __init__(self, *_args) -> None:
        pass


def _ear(monkeypatch: pytest.MonkeyPatch, events: list[str]) -> Voice:
    """A Voice whose microphone is a fake sounddevice stream and whose stage halves each block."""
    _Stream.opened = []
    monkeypatch.setitem(sys.modules, "sounddevice", SimpleNamespace(InputStream=_Stream))

    def open_stage(rate: int):
        events.append("open")
        return voice_echo.Stage(lambda block: block * 0.5, lambda: events.append("close"), lambda _seconds: np.zeros(0))

    def load(self: Voice) -> None:
        self._recognizer, self._input, self._vad = object(), True, None
        self._loaded.set()

    monkeypatch.setattr(voice_echo, "open_stage", open_stage)
    monkeypatch.setattr(voice, "Speech", _Speech)
    monkeypatch.setattr(Voice, "_load", load)
    monkeypatch.setattr(Voice, "_device", lambda self: None)
    monkeypatch.setattr(Voice, "_listen", lambda self: None)
    return Voice(lambda _message: None)


def test_the_microphone_is_heard_through_the_stage_and_the_switch_reopens_it(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.delenv("BAXY_ECHO_CANCEL", raising=False)
    events: list[str] = []
    ear = _ear(monkeypatch, events)
    assert ear.start("direct")
    _Stream.opened[-1].hear(np.full(BLOCK, 0.4, np.float32))
    assert ear._blocks.get_nowait() == pytest.approx(0.2) and ear.status()["echo"] is True
    assert ear.start("direct")                        # the same switch: the open microphone stays
    assert len(_Stream.opened) == 1 and events == ["open"]
    assert ear.start("direct", echo_cancel=False)     # the owner switched it off: opened again without it
    assert _Stream.opened[0].closed and events == ["open", "close"] and ear.status()["echo"] is False
    _Stream.opened[-1].hear(np.full(BLOCK, 0.4, np.float32))
    assert ear._blocks.get_nowait() == pytest.approx(0.4)
    assert ear.start("direct", echo_cancel=True)
    ear.stop()
    assert _Stream.opened[-1].closed and events == ["open", "close", "open", "close"]


def test_baxy_echo_cancel_0_turns_the_stage_off_whatever_the_switch(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setenv("BAXY_ECHO_CANCEL", "0")
    events: list[str] = []
    ear = _ear(monkeypatch, events)
    assert ear.start("direct", echo_cancel=True)
    _Stream.opened[-1].hear(np.full(BLOCK, 0.4, np.float32))
    assert ear._blocks.get_nowait() == pytest.approx(0.4) and events == [] and ear.status()["echo"] is False


def test_a_loopback_that_does_not_open_leaves_the_microphone_as_before(monkeypatch: pytest.MonkeyPatch) -> None:
    def broken(_rate: int) -> Loopback:
        raise OSError("no WASAPI loopback")

    monkeypatch.setattr(voice_echo, "Loopback", broken)
    assert voice_echo.open_stage(RATE) is None


def test_a_stage_wanted_that_did_not_open_is_said_in_the_status(monkeypatch: pytest.MonkeyPatch) -> None:
    # EXT1 (1.5.6 installed, 2026-11-17): «echo cancellation off: No module named 'pyaudiowpatch'» went only to stderr; the
    # App read nothing and the owner heard no word of it. Wanted and not open is «echo_off»; switched off is not.
    monkeypatch.delenv("BAXY_ECHO_CANCEL", raising=False)
    events: list[str] = []
    ear = _ear(monkeypatch, events)
    assert ear.status()["echo_off"] is False          # no microphone opened yet: nothing to say
    monkeypatch.setattr(voice_echo, "open_stage", lambda _rate: None)
    assert ear.start("direct")
    assert ear.status()["echo"] is False and ear.status()["echo_off"] is True
    assert ear.start("direct", echo_cancel=False)     # the owner's switch off: nothing failed
    assert ear.status()["echo_off"] is False
    monkeypatch.setenv("BAXY_ECHO_CANCEL", "0")
    assert ear.start("direct", echo_cancel=True)
    assert ear.status()["echo_off"] is False


def test_a_stage_whose_loopback_died_is_no_longer_said_to_work(monkeypatch: pytest.MonkeyPatch) -> None:
    # RVT6 E2: the reader's thread ended (an output unplugged with «Siempre activo») and the status kept «echo: True».
    monkeypatch.delenv("BAXY_ECHO_CANCEL", raising=False)
    ear = _ear(monkeypatch, [])
    lost: list[bool] = [False]
    monkeypatch.setattr(voice_echo, "open_stage", lambda _rate: voice_echo.Stage(
        lambda block: block, lambda: None, lambda _seconds: np.zeros(0), lambda: lost[0]))
    assert ear.start("direct")
    assert ear.status()["echo"] is True and ear.status()["echo_off"] is False
    lost[0] = True
    assert ear.status()["echo"] is False and ear.status()["echo_off"] is True


# --- Interrumpir hablando (misión «BAXY voz: interrumpir hablando y micrófono abierto», diseño A) -----------------------

def test_while_baxy_speaks_the_ear_hears_only_with_the_stage_open_and_the_switch_on() -> None:
    """Without the stage the detector on the raw microphone fires with BAXY's own voice and misses the person
    (VOZ_INTERRUMPIR_PROGRESO.md, base medida): while BAXY speaks the ear stays deaf as before, unless both hold."""
    for played, barge_in, mode, hears in ((np.zeros(8 * RATE, np.float32), True, "wake", True),
                                          (np.zeros(8 * RATE, np.float32), False, "wake", False),
                                          (None, True, "wake", False),
                                          (np.zeros(8 * RATE, np.float32), True, "direct", False)):
        ear = _gated(played, [])
        ear._barge_in, ear._mode = barge_in, mode
        ear.speech.speaking = True
        assert ear._hears() is hears, (played is None, barge_in, mode)
        ear.speech.speaking = False
        assert ear._hears()


def test_a_persons_baxy_over_baxys_voice_silences_it_and_opens_the_request() -> None:
    """A: the person says «Baxy» while BAXY speaks a reply with no «Baxy» in it; once F44 found no word in what
    played, the request opens from where it was said and BAXY's voice is cut there, without waiting for the App."""
    written: list[dict] = []
    ear = _gated(np.full(8 * RATE, 0.3, np.float32), written)
    ear._barge_in = True
    ear._detector.twin = lambda: SimpleNamespace(reset=lambda: None, accept=lambda _block: [])
    ear.speech.speaking = True
    _hear(ear, [_QUIET] * 3 + [_WORD])
    said_at = ear._held_call.start
    assert not _opened(written) and ear.speech.cancels == 0                      # F44 first: BAXY keeps speaking
    _hear(ear, [_QUIET] * _HOLD)
    assert _opened(written) and ear._start == pytest.approx(said_at)
    assert ear.speech.cancels == 1


def test_baxys_own_name_in_its_reply_neither_silences_it_nor_opens_a_request() -> None:
    """«Soy Baxy, tu asistente…»: the word is in what played, so F44 drops it and BAXY goes on speaking."""
    written: list[dict] = []
    played = np.full(8 * RATE, 0.001, np.float32)
    played[6 * RATE + 800:6 * RATE + 1600] = 0.01
    ear = _gated(played, written)
    ear._barge_in = True
    ear.speech.speaking = True
    _hear(ear, [_QUIET] * 3 + [_WORD] + [_QUIET] * _HOLD)
    assert not _opened(written) and ear._start is None and ear.speech.cancels == 0


def test_a_voice_that_starts_while_the_persons_request_is_open_is_silenced_and_the_request_kept() -> None:
    """An answer that was still on its way when the person cut in starts to sound: the person has the floor, so it is
    silenced and what they are saying is not dropped (a start of speech resets the ear only with no request open)."""
    written: list[dict] = []
    ear = _gated(np.full(8 * RATE, 0.3, np.float32), written)
    ear._barge_in = True
    ear._state = lambda: None
    ear._detector.twin = lambda: SimpleNamespace(reset=lambda: None, accept=lambda _block: [])
    _hear(ear, [_QUIET] * 3 + [_WORD] + [_QUIET] * _HOLD)
    start = ear._start
    assert start is not None
    ear.speech.speaking = True
    ear._speaking(True)
    assert ear.speech.cancels == 1 and ear._start == start
    ear._start = None                                         # the request was told: the next voice resets the ear
    ear.speech.speaking = True
    ear._speaking(True)
    assert ear.speech.cancels == 1 and ear._start is None and ear._total == 0


def test_what_sounded_of_an_answer_reaches_the_mind_only_when_the_persons_call_cut_it() -> None:
    """A typed message or the App's cancel also cut the voice, but the screen showed the whole answer: only the cut this
    ear made for a call is told."""
    told: list[str] = []
    ear = _gated(np.zeros(8 * RATE, np.float32), [])
    ear._on_cut = told.append
    ear._cut("Claro.", ear.speech.cancel() - 1)             # the App's cancel
    ear.speech.speaking = True
    ear._silence()                                          # a call over BAXY's voice
    ear._cut("Claro. Abrí Descargas.", ear.speech.generation - 1)
    ear._cut("otra", ear.speech.generation - 1)             # once
    assert told == ["Claro. Abrí Descargas."] and ear.speech.cancels == 2


def test_the_mind_keeps_the_cut_answer_whole_and_says_what_was_heard_of_it() -> None:
    """Turno a medias: the next turn reads the answer as written (the screen showed it) and what the voice said of it."""
    from baxy_mind.mind import CUT_NOTE_NOTHING, Mind

    mind = object.__new__(Mind)
    mind._turn = None
    answer = "Claro. Abrí Descargas. Ahí tienes los últimos."
    mind.conversation = [{"role": "user", "content": "abre descargas"}, {"role": "assistant", "content": answer}]
    mind.heard_only("Claro. Abrí Descargas.")
    mind.heard_only("Claro.")                               # once
    said = mind.conversation[-1]["content"]
    assert said.startswith(answer) and said.endswith("sólo alcanzó a oír: «Claro. Abrí Descargas.»]")
    mind.conversation[-1]["content"] = answer
    mind.heard_only("")
    assert mind.conversation[-1]["content"] == answer + CUT_NOTE_NOTHING
    mind.conversation.append({"role": "user", "content": "y la otra"})   # the person's next message: nothing to mark
    mind.heard_only("Claro.")
    assert mind.conversation[-1]["content"] == "y la otra"
    mind.conversation.append({"role": "assistant", "content": "Listo."})
    mind._turn = {"conv": mind.conversation}                 # a turn open (a confirmation waits): its messages stay
    mind.heard_only("")
    assert mind.conversation[-1]["content"] == "Listo."


# --- Micrófono abierto tras preguntar (diseño B) -------------------------------------------------------------------------

class _Talks(_Silent):
    """A VAD that hears voice while ``on``."""
    on = False

    def marks(self, block: np.ndarray, settle: bool = False) -> np.ndarray:
        self.first = np.full(len(block), self.on, bool)
        return self.first


def _asked(written: list[dict]) -> Voice:
    """An ear in wake mode whose answer just said asked something (voice.speak with follow)."""
    ear = _gated(np.zeros(8 * RATE, np.float32), written)
    ear._state = lambda: written.append({"state": True, "window": ear._start is not None and ear._window})
    ear.say("¿Cuál de las dos?", follow=True)
    ear.speech.speaking = True
    ear._speaking(True)
    return ear


def test_after_baxy_asks_and_falls_silent_the_ear_listens_without_the_word_for_the_window_only() -> None:
    written: list[dict] = []
    ear = _asked(written)
    ear.speech.speaking = False
    ear._speaking(False)
    assert ear._start is not None and ear._window and written[-1] == {"state": True, "window": True}
    assert not _opened(written)                                         # no «Baxy», no chime
    _hear(ear, [_QUIET] * (int(voice.FOLLOW_S * 10) - 1))
    assert ear._start is not None
    _hear(ear, [_QUIET] * 2)
    assert ear._start is None and not ear._window                       # nobody answered: closed
    assert not [m for m in written if m.get("event") == "transcribing" or m.get("type") == "voice.transcript"]


def test_the_window_opens_after_the_last_thing_said_and_only_after_an_answer_that_asks() -> None:
    written: list[dict] = []
    ear = _asked(written)
    ear.speech.speaking, ear.speech.queued = False, True                # the notice ended, the answer waits
    ear._speaking(False)
    assert ear._start is None
    ear.speech.queued = False
    ear._speaking(False)                                                # the answer ended
    assert ear._start is not None and ear._window
    ear._reset()
    ear.speech.speaking = True
    ear._speaking(True)
    ear.speech.speaking = False
    ear._speaking(False)                                                # an answer that asked nothing
    assert ear._start is None


def test_baxy_speaking_again_closes_an_unanswered_window_instead_of_being_silenced() -> None:
    written: list[dict] = []
    ear = _asked(written)
    ear._barge_in = True
    ear.speech.speaking = False
    ear._speaking(False)
    assert ear._window
    ear.speech.speaking = True
    ear._speaking(True)
    assert ear.speech.cancels == 0 and ear._start is None and not ear._window


def test_what_is_said_in_the_window_is_told_as_said_without_the_word() -> None:
    written: list[dict] = []
    ear = _asked(written)
    ear._vad = _Talks()
    ear._turn_heard = None
    ear.speech.speaking = False
    ear._speaking(False)
    jobs = []
    for on in [True] * 8 + [False] * 30:
        ear._vad.on = on
        with ear._lock:
            job = ear._feed(np.full(BLOCK, 0.05, np.float32))
        if job is not None:
            jobs.append(job)
            if ear._start is None:
                break
    audio, wake_at, then = jobs[-1]
    with ear._lock:
        then(Heard("sí, la de ayer"))
    told = [m for m in written if m.get("type") == "voice.transcript"]
    assert told == [{"type": "voice.transcript", "text": "sí, la de ayer", "unsure": False, "follow": True}]
    assert not ear._window


def test_a_request_said_in_the_window_tells_the_model_how_it_came_once() -> None:
    """B: the ear says the transcript came without «Baxy» after BAXY asked (taken once, only for that text), and the
    mind adds the note to the person's words; a request after it has none."""
    from baxy_mind.mind import FOLLOW_NOTE, Mind

    ear = _gated(np.zeros(8 * RATE, np.float32), [])
    ear._told, ear._told_follow = Heard("sí, la de ayer"), True
    assert not ear.followed("otra cosa")
    ear._told_follow = True
    assert ear.followed("sí, la de ayer ") and not ear.followed("sí, la de ayer")
    mind = object.__new__(Mind)
    mind.heard_follow = True
    assert mind._unsure_note([]) == "\n" + FOLLOW_NOTE
    assert mind._unsure_note([]) == ""


# --- Conversación continua (1.5.11, fase A) -----------------------------------------------------------------------------

def _answered(written: list[dict], seconds: float, follow: bool = False) -> Voice:
    """An ear in wake mode that just said an answer with the owner's «Conversación continua» (voice.speak with listen)."""
    ear = _gated(np.zeros(8 * RATE, np.float32), written)
    ear._state = lambda: written.append({"state": True, "window": ear._start is not None and ear._window})
    ear.say("Son las cinco y media.", follow=follow, listen=seconds)
    ear.speech.speaking = True
    ear._speaking(True)
    ear.speech.speaking = False
    ear._speaking(False)
    return ear


@pytest.mark.parametrize("seconds", [8.0, 20.0, 30.0])
def test_keep_listening_leaves_the_ear_open_for_the_owners_seconds_after_any_answer(seconds: float) -> None:
    written: list[dict] = []
    ear = _answered(written, seconds)
    assert ear._start is not None and ear._window and written[-1] == {"state": True, "window": True}
    assert not _opened(written)                                         # no «Baxy», no chime
    _hear(ear, [_QUIET] * (int(seconds * 10) - 1))
    assert ear._start is not None and ear._window                       # longer than a request (MAX_S) too
    _hear(ear, [_QUIET] * 2)
    assert ear._start is None and not ear._window                       # nobody spoke: closed, nothing told
    assert not [m for m in written if m.get("event") == "transcribing" or m.get("type") == "voice.transcript"]


def test_what_is_said_late_in_a_keep_listening_window_is_a_plain_request() -> None:
    """Said 15 s into a 20 s window: heard whole (the window's audio is what it was after a «Baxy»), and told as any
    request, without the mark of an answer to BAXY's question (FOLLOW_NOTE is followUp's). Tope de cadena: the event
    carries «continuous» for the App to count its chain; the model gets the same as after «Baxy» (text, no note)."""
    from baxy_mind.mind import Mind

    written: list[dict] = []
    ear = _answered(written, 20.0)
    ear._vad = _Talks()
    ear._turn_heard = None
    _hear(ear, [_QUIET] * 150)
    jobs = []
    for on in [True] * 8 + [False] * 30:
        ear._vad.on = on
        with ear._lock:
            job = ear._feed(np.full(BLOCK, 0.05, np.float32))
        if job is not None:
            jobs.append(job)
            if ear._start is None:
                break
    audio, wake_at, then = jobs[-1]
    assert len(audio) <= (voice.FOLLOW_S + voice.BEFORE_S + 4.0) * RATE  # not the 15 s of silence before
    with ear._lock:
        then(Heard("y mañana a qué hora"))
    told = [m for m in written if m.get("type") == "voice.transcript"]
    assert told == [{"type": "voice.transcript", "text": "y mañana a qué hora", "unsure": False, "continuous": True}]
    assert not ear.followed("y mañana a qué hora ")
    marked, called = object.__new__(Mind), object.__new__(Mind)
    marked.heard_follow, called.heard_follow = ear.followed("y mañana a qué hora"), False   # as after «Baxy»
    assert marked._unsure_note([]) == called._unsure_note([])


def test_with_both_switches_a_question_keeps_its_note_and_the_longer_window() -> None:
    from baxy_mind.mind import FOLLOW_NOTE, Mind

    written: list[dict] = []
    ear = _answered(written, 10.0, follow=True)
    _hear(ear, [_QUIET] * 99)
    assert ear._start is not None and ear._window
    # Reparo 3 (revisión de cand-1511c): what is said in that longer window, past followUp's own FOLLOW_S, is told with
    # followUp's mark, and the model gets its note.
    written = []
    ear = _answered(written, 10.0, follow=True)
    _hear(ear, [_QUIET] * 60)
    ear._vad = _Talks()
    ear._turn_heard = None
    jobs = []
    for on in [True] * 8 + [False] * 30:
        ear._vad.on = on
        with ear._lock:
            job = ear._feed(np.full(BLOCK, 0.05, np.float32))
        if job is not None:
            jobs.append(job)
            if ear._start is None:
                break
    with ear._lock:
        jobs[-1][2](Heard("la de ayer"))
    told = [m for m in written if m.get("type") == "voice.transcript"]
    assert told == [{"type": "voice.transcript", "text": "la de ayer", "unsure": False, "follow": True,
                     "continuous": True}]
    mind = object.__new__(Mind)
    mind.heard_follow = ear.followed("la de ayer")                     # as __main__ takes it with the turn.decide
    assert mind._unsure_note([]) == "\n" + FOLLOW_NOTE
    ear = _answered([], 3.0, follow=True)
    _hear(ear, [_QUIET] * (int(voice.FOLLOW_S * 10) - 1))
    assert ear._start is not None                                       # followUp's own window stays
    _hear(ear, [_QUIET] * 2)
    assert ear._start is None


def test_a_questions_window_the_app_cut_back_to_followups_tells_no_continuous_mark() -> None:
    """With both switches, the App closing «Conversación continua»'s part (cancel_listen) leaves followUp's window: what
    is said in it is followUp's answer, not one more link of the continuous chain."""
    written: list[dict] = []
    ear = _answered(written, 10.0, follow=True)
    _hear(ear, [_QUIET] * 20)
    ear.cancel_listen()
    ear._vad = _Talks()
    ear._turn_heard = None
    jobs = []
    for on in [True] * 8 + [False] * 30:
        ear._vad.on = on
        with ear._lock:
            job = ear._feed(np.full(BLOCK, 0.05, np.float32))
        if job is not None:
            jobs.append(job)
            if ear._start is None:
                break
    with ear._lock:
        jobs[-1][2](Heard("la de ayer"))
    told = [m for m in written if m.get("type") == "voice.transcript"]
    assert told == [{"type": "voice.transcript", "text": "la de ayer", "unsure": False, "follow": True}]


def test_a_window_nobody_spoke_in_closes_when_asked_and_one_the_person_speaks_in_goes_on() -> None:
    """Reparo 1 (revisión de cand-1511c): an alarm due, a line of the App's own, a request typed or the switch turned
    off close the window if nobody has started to speak in it; the person already speaking is heard as after «Baxy»."""
    written: list[dict] = []
    ear = _answered(written, 30.0)
    _hear(ear, [_QUIET] * 20)
    ear.cancel_listen()
    assert ear._start is None and not ear._window and written[-1] == {"state": True, "window": False}
    assert not [m for m in written if m.get("event") == "transcribing" or m.get("type") == "voice.transcript"]

    written = []
    ear = _answered(written, 30.0)
    ear._vad = _Talks()
    ear._turn_heard = None
    jobs = []
    for at, on in enumerate([True] * 8 + [False] * 30):
        ear._vad.on = on
        with ear._lock:
            job = ear._feed(np.full(BLOCK, 0.05, np.float32))
        if at == 4:
            ear.cancel_listen()                                          # while they speak: it stays open
            assert ear._start is not None and ear._window
        if job is not None:
            jobs.append(job)
            if ear._start is None:
                break
    with ear._lock:
        jobs[-1][2](Heard("y mañana"))
    assert [m["text"] for m in written if m.get("type") == "voice.transcript"] == ["y mañana"]


def test_the_close_asked_just_as_the_person_starts_to_speak_keeps_their_first_words() -> None:
    """Segunda ronda, C: no «Baxy» was said in this window, so its first 0.4-0.8 s are the person's, not the end of the
    word: the close asked 0.2 s after they start to speak leaves the window open."""
    written: list[dict] = []
    ear = _answered(written, 30.0)
    ear._vad = _Talks()
    ear._turn_heard = None
    for at, on in enumerate([True] * 3):
        ear._vad.on = on
        with ear._lock:
            ear._feed(np.full(BLOCK, 0.05, np.float32))
        if at == 1:
            ear.cancel_listen()
    assert ear._start is not None and ear._window


def _said_until_the_close(follow: bool, seconds: float) -> Voice:
    """An answer said with its marks; the close comes while it still sounds (the switch turned off as it speaks)."""
    ear = _gated(np.zeros(8 * RATE, np.float32), [])
    ear._state = lambda: None
    ear.say("¿Cuál de las dos?" if follow else "Son las cinco.", follow=follow, listen=seconds)
    ear.speech.speaking = True
    ear._speaking(True)
    ear.cancel_listen()
    ear.speech.speaking = False
    ear._speaking(False)
    return ear


def test_the_close_before_the_window_opens_drops_the_continuous_one_and_a_question_keeps_its_own() -> None:
    """Segunda ronda, A: «Conversación continua» turned off while BAXY still says its answer: no window opens when it
    falls silent. A question with «Contestar sin decir "Baxy"» on keeps followUp's own window (FOLLOW_S, its note)."""
    ear = _said_until_the_close(follow=False, seconds=20.0)
    assert ear._start is None and not ear._window
    ear = _said_until_the_close(follow=True, seconds=20.0)
    assert ear._start is not None and ear._window and ear._window_note
    _hear(ear, [_QUIET] * (int(voice.FOLLOW_S * 10) - 1))
    assert ear._start is not None
    _hear(ear, [_QUIET] * 2)
    assert ear._start is None


def test_the_close_leaves_a_question_window_its_followup_seconds_never_less() -> None:
    """Segunda ronda, B: followUp does not change. Its window after BAXY's question is not closed by an alarm, a line of
    the App's own or the switch turned off; with both switches the close cuts the longer window back to FOLLOW_S from
    its opening, never less."""
    for seconds in (0.0, 20.0):
        ear = _answered([], seconds, follow=True)
        _hear(ear, [_QUIET] * 10)
        ear.cancel_listen()
        assert ear._start is not None and ear._window, seconds
        _hear(ear, [_QUIET] * (int(voice.FOLLOW_S * 10) - 11))
        assert ear._start is not None, seconds
        _hear(ear, [_QUIET] * 2)
        assert ear._start is None, seconds
    written: list[dict] = []
    ear = _answered(written, 20.0, follow=True)
    _hear(ear, [_QUIET] * (int(voice.FOLLOW_S * 10) + 10))
    ear.cancel_listen()                                                 # already past FOLLOW_S: it closes now
    assert ear._start is None and written[-1] == {"state": True, "window": False}


# --- A bis: a voice the PC plays begins no request in «Conversación continua»'s window ----------------------------------

class _OwnVad:
    """Silero on the reference: voice wherever it sounds (``voice``), or never (music without voice); counts its blocks."""

    def __init__(self, voice: bool = True) -> None:
        self.voice, self.heard = voice, 0

    def reset(self) -> None:
        pass

    def marks(self, block: np.ndarray, settle: bool = False) -> np.ndarray:
        self.heard += 1
        return np.full(len(block), self.voice and bool(block.any()), bool)


def _window_over(played: np.ndarray, own: _OwnVad | None, written: list[dict], follow: bool = False,
                 seconds: float = 5.0) -> Voice:
    """An ear whose answer just ended with «Conversación continua» (``seconds``) or a question (``follow``), the stage
    playing ``played`` (the microphone hears its residue as voice: _Talks); ``own`` None: as before A bis."""
    ear = _gated(played, written)
    if own is not None:
        ear._own_vad_make = own if callable(own) else lambda: own   # a callable: how it is built (it may fail)
    ear._state = lambda: written.append({"state": True, "window": ear._start is not None and ear._window})
    ear.say("Son las cinco y media.", follow=follow, listen=seconds)
    ear.speech.speaking = True
    ear._speaking(True)
    ear.speech.speaking = False
    ear._speaking(False)
    ear._vad = _Talks()
    ear._turn_heard = None
    return ear


def _voice_then_quiet(ear: Voice, voiced: int = 8, quiet: int = 60) -> list:
    """Voice in ``voiced`` blocks, then quiet; the jobs the ear handed (a request's end hands its audio)."""
    jobs = []
    for on in [True] * voiced + [False] * quiet:
        ear._vad.on = on
        with ear._lock:
            job = ear._feed(np.full(BLOCK, 0.05, np.float32))
        if job is not None:
            jobs.append(job)
    return jobs


_PLAYING = np.full(8 * RATE, 0.1, np.float32)


def test_a_voice_the_pc_plays_begins_no_request_in_the_continuous_window(capsys: pytest.CaptureFixture[str]) -> None:
    """Real use 03-12: a sound on the PC went into two windows in a row and BAXY answered it. AEC3 leaves a residue of
    what plays and Silero hears it as voice: while the reference has voice, the continuous window takes none; it closes
    at its time, nothing transcribed, once said on stderr (no words, no audio)."""
    written: list[dict] = []
    ear = _window_over(_PLAYING.copy(), _OwnVad(), written)
    assert ear._start is not None and ear._window
    _voice_then_quiet(ear)
    assert ear._start is None and not ear._window and not _transcribing(written)
    assert not [m for m in written if m.get("type") == "voice.transcript"]
    lines = [line for line in capsys.readouterr().err.splitlines() if "voice_window_own_audio" in line]
    assert lines == ["baxy_mind_renew_voice: voice_window_own_audio"]


@pytest.mark.parametrize("played, own", [(np.zeros(8 * RATE, np.float32), _OwnVad()),   # nothing plays
                                         (_PLAYING, _OwnVad(voice=False))])            # music without voice
def test_with_nothing_playing_or_music_without_voice_the_continuous_window_hears_as_before(
        played: np.ndarray, own: _OwnVad) -> None:
    heard = []
    for vad in (own, None):                                             # with A bis, and as before it
        written: list[dict] = []
        ear = _window_over(played.copy(), vad, written)
        jobs = _voice_then_quiet(ear)
        heard.append(([job[0].tobytes() for job in jobs], written, ear._speech.tobytes(), ear._start))
    assert heard[0] == heard[1] and _transcribing(heard[0][1])
    assert (own.heard == 0) == (not played.any())                       # nothing played: its Silero never ran


@pytest.mark.parametrize("seconds", [0.0, 20.0])
def test_a_question_window_hears_as_before_with_a_voice_playing(seconds: float) -> None:
    """followUp's window (the owner's other switch, which does not change) is not touched: the reference's Silero
    never runs in it, with or without «Conversación continua» on."""
    written: list[dict] = []
    own = _OwnVad()
    ear = _window_over(_PLAYING.copy(), own, written, follow=True, seconds=seconds)
    assert ear._window and ear._window_note
    _voice_then_quiet(ear)
    assert _transcribing(written) and own.heard == 0


def test_a_request_begun_with_nothing_playing_goes_on_when_a_voice_starts_playing() -> None:
    written: list[dict] = []
    played = np.zeros(8 * RATE, np.float32)
    own = _OwnVad()
    ear = _window_over(played, own, written)
    ear._vad.on = True
    for _ in range(10):
        with ear._lock:
            ear._feed(np.full(BLOCK, 0.05, np.float32))
    assert ear._request_voice(ear._start)                               # the person began
    played[:] = 0.1                                                     # a video starts under the request
    _voice_then_quiet(ear, voiced=6)
    assert _transcribing(written) and own.heard == 0                    # begun: the reference is no longer heard


def test_the_reference_is_heard_only_while_the_continuous_window_waits_not_in_a_call_nor_after_it_closed() -> None:
    """A request after «Baxy» is not touched; the reference's Silero runs only while the continuous window waits for a
    request, never after it closed."""
    written: list[dict] = []
    own = _OwnVad()
    ear = _gated(_PLAYING.copy(), written)
    ear._own_vad_make = lambda: own
    _hear(ear, [_QUIET] * 3 + [_WORD] + [_QUIET] * _HOLD)
    assert own.heard == 0 and ear._own_gain is None
    ear = _window_over(_PLAYING.copy(), own, written)
    _voice_then_quiet(ear, quiet=50)
    heard = own.heard
    assert ear._start is None and heard > 0
    _voice_then_quiet(ear, quiet=10)                                    # the window closed: waiting for «Baxy»
    assert own.heard == heard


_WORD_NOT_PLAYED = _PLAYING.copy()     # louder elsewhere: raised to its peak, F44's twin hears no «Baxy» at the word
_WORD_NOT_PLAYED[int(3.1 * RATE):int(3.3 * RATE)] = 1.0


@pytest.mark.parametrize("played_word", [True, False])
def test_baxy_said_over_a_voice_playing_in_the_continuous_window_goes_as_a_call_and_the_app_is_told(
        played_word: bool) -> None:
    """The window took no voice while the video talked; «Baxy» said then closes it and goes as any call. The App is
    told the window closed before F44 decides (revisión a ciegas de A bis): a call F44 takes for the video's own
    («played by the PC») leaves no «Te escucho…» waiting for ever, and one it lets through opens as any call."""
    written: list[dict] = []
    ear = _window_over((_PLAYING if played_word else _WORD_NOT_PLAYED).copy(), _OwnVad(), written)
    ear._vad = _Silent()
    _hear(ear, [_QUIET] * 3)
    assert ear._window and ear._start is not None
    told = len(written)
    _hear(ear, [_WORD] + [_QUIET] * (_HOLD + 3))
    after = [("state", m["window"]) if m.get("state") else m.get("event") for m in written[told:]]
    if played_word:
        assert after == [("state", False)] and ear._start is None and ear._held_call is None
    else:
        assert after == [("state", False), "wake_detected"] and ear._start is not None and not ear._window
    assert ear._own_gain is None


def test_a_reference_silero_that_cannot_be_built_leaves_the_continuous_window_as_before() -> None:
    def broken() -> _OwnVad:
        raise RuntimeError("no model")

    heard = []
    for own in (broken, None):
        written: list[dict] = []
        ear = _window_over(_PLAYING.copy(), own, written)
        assert ear._window and ear._start is not None and written[-1] == {"state": True, "window": True}
        jobs = _voice_then_quiet(ear)
        heard.append(([job[0].tobytes() for job in jobs], written))
    assert heard[0] == heard[1] and _transcribing(heard[0][1])


def test_no_live_caption_is_told_while_the_continuous_window_takes_no_voice_for_a_voice_playing() -> None:
    """The window is deaf then: the words of the video are not shown as what the person is saying."""
    written: list[dict] = []
    ear = _window_over(_PLAYING.copy(), _OwnVad(), written)
    jobs = _voice_then_quiet(ear)
    for job in jobs:
        job[2](Heard("las olas van y vienen"))
    assert jobs and not [m for m in written if m.get("event") == "partial"]


class _Soft(_Silent):
    """A VAD that marks voice only at SPEECH_FIRST_P (Vad.first): someone may be starting to speak."""

    def marks(self, block: np.ndarray, settle: bool = False) -> np.ndarray:
        self.first = np.ones(len(block), bool)
        return np.zeros(len(block), bool)


def _hear_voice(ear: Voice, voiced: list[bool]) -> None:
    """Blocks of sound the VAD (_Talks) takes for voice where ``voiced`` says so."""
    for on in voiced:
        ear._vad.on = on
        _hear(ear, [np.full(BLOCK, 0.05, np.float32)])


def _transcribing(written: list[dict]) -> list[dict]:
    return [m for m in written if m.get("event") == "transcribing" or m.get("type") == "voice.transcript"]


def test_a_cough_in_the_first_blocks_of_a_continuous_window_does_not_keep_it_open_after_the_close() -> None:
    """Tercera ronda, K: a cough 0.2-0.4 s into a 30 s window is the tail every window leaves out, and it keeps the
    window open; the close that finds it closes it CLOSE_GRACE_S later at most, with nothing transcribed."""
    for close in (False, True):
        written: list[dict] = []
        ear = _answered(written, 30.0)
        ear._vad = _Talks()
        ear._turn_heard = None
        _hear_voice(ear, [False, False, True, True, False, False])
        if close:
            ear.cancel_listen()
        _hear_voice(ear, [False] * int(voice.CLOSE_GRACE_S * 10 + 1))
        assert (ear._start is None and not ear._window) is close, close  # without the close it stays open
        assert not _transcribing(written), close


def test_a_cough_as_a_continuous_window_opens_leaves_it_open_for_what_is_said_after() -> None:
    """Cuarta ronda (P1 of the third): an echo left, a click or a cough 0.1-0.3 s after the window opens is the tail it
    leaves out, as after «Baxy»: the window is not closed on it, and what is said 3 s in is heard whole."""
    written: list[dict] = []
    ear = _answered(written, 30.0)
    ear._vad = _Talks()
    ear._turn_heard = None
    _hear_voice(ear, [False, True, True] + [False] * 27)
    assert ear._start is not None and ear._window and not _transcribing(written)
    jobs = []
    for on in [True] * 8 + [False] * 30:
        ear._vad.on = on
        with ear._lock:
            job = ear._feed(np.full(BLOCK, 0.05, np.float32))
        if job is not None:
            jobs.append(job)
            if ear._start is None:
                break
    audio, wake_at, then = jobs[-1]
    assert len(audio) >= (3.0 + 0.8) * RATE                             # from the opening, the words all in it
    with ear._lock:
        then(Heard("y mañana a qué hora"))
    assert [m["text"] for m in written if m.get("type") == "voice.transcript"] == ["y mañana a qué hora"]


def test_with_both_switches_the_close_cuts_the_window_to_followup_even_with_voice_in_it() -> None:
    """Tercera ronda, K: the cut to FOLLOW_S comes before the voice is looked at; a cough in the question's first blocks
    (the tail it leaves out) does not keep the 20 s window open."""
    ear = _answered([], 20.0, follow=True)
    ear._vad = _Talks()
    ear._turn_heard = None
    _hear_voice(ear, [False, False, True, True, False, False])
    ear.cancel_listen()
    _hear_voice(ear, [False] * (int(voice.FOLLOW_S * 10) - 7))
    assert ear._start is not None and ear._window                       # followUp's own seconds, never less
    _hear_voice(ear, [False] * 2)
    assert ear._start is None and not ear._window


def test_the_question_window_of_followup_alone_leaves_out_the_tail_and_lasts_followup() -> None:
    """followUp alone (5b21dde85) does not change: a cough in its first blocks is the tail it leaves out, nothing is
    transcribed, and it closes at FOLLOW_S."""
    written: list[dict] = []
    ear = _answered(written, 0.0, follow=True)
    ear._vad = _Talks()
    ear._turn_heard = None
    _hear_voice(ear, [False, False, True, True])
    _hear_voice(ear, [False] * (int(voice.FOLLOW_S * 10) - 5))
    assert ear._start is not None and ear._window
    _hear_voice(ear, [False] * 2)
    assert ear._start is None and not ear._window
    assert not [m for m in written if m.get("event") == "transcribing" or m.get("type") == "voice.transcript"]


def test_the_close_as_someone_may_be_starting_to_speak_keeps_the_audio_for_a_short_while() -> None:
    """Tercera ronda, L: only Silero's soft marks (SPEECH_FIRST_P) so far, no speaker level yet: the close does not erase
    what was heard; with no voice after it, the window closes CLOSE_GRACE_S later."""
    written: list[dict] = []
    ear = _answered(written, 30.0)
    _hear(ear, [_QUIET] * 5)
    ear._vad = _Soft()
    _hear(ear, [np.full(BLOCK, 0.05, np.float32)] * 2)
    heard = ear._total
    ear.cancel_listen()
    assert ear._start is not None and ear._window and ear._total == heard
    ear._vad = _Silent()
    _hear(ear, [_QUIET] * (int(voice.CLOSE_GRACE_S * 10) - 1))
    assert ear._start is not None
    _hear(ear, [_QUIET] * 2)
    assert ear._start is None and not ear._window
    assert not [m for m in written if m.get("event") == "transcribing" or m.get("type") == "voice.transcript"]


def test_turning_the_switch_off_while_someone_speaks_drops_the_continuous_mark_of_the_next_answer() -> None:
    """Tercera ronda, M: a window the person speaks in and an answer marked for «Conversación continua» waiting: the
    close leaves the request, and no window opens after that answer."""
    ear = _answered([], 30.0)
    ear._vad = _Talks()
    ear._turn_heard = None
    _hear_voice(ear, [True] * 6)
    ear.say("Te aviso a las cinco.", listen=30.0)
    ear.cancel_listen()
    assert ear._start is not None and ear._window                       # the person still speaks
    ear.speech.speaking = True
    ear._speaking(True)
    ear.speech.speaking = False
    ear._speaking(False)
    assert ear._start is None and not ear._window


def test_without_keep_listening_an_answer_that_asks_nothing_opens_no_window() -> None:
    ear = _answered([], 0.0)
    assert ear._start is None and not ear._window


# --- Revisión de la rama de voz 1.5.11 ------------------------------------------------------------------------------------

def test_a_cut_note_of_a_call_while_a_turn_is_open_reaches_the_next_turn() -> None:
    """Reparo 2: «Baxy» over an answer said while its turn is still open (a tool runs, a confirmation waits): the turn's
    messages are not touched, and the note is told with the person's next words instead of being dropped."""
    from baxy_mind.mind import Mind

    mind = object.__new__(Mind)
    mind.heard_follow = False
    mind.conversation = [{"role": "user", "content": "abre descargas"},
                         {"role": "assistant", "content": "Claro. Abrí Descargas. Ahí tienes los últimos."}]
    mind._turn = {"conv": mind.conversation}
    mind.heard_only("Claro.")
    assert mind.conversation[-1]["content"] == "Claro. Abrí Descargas. Ahí tienes los últimos."
    mind._turn = None
    note = mind._unsure_note([])
    assert "«Baxy»" in note and "«Claro.»" in note
    assert mind._unsure_note([]) == ""                       # once


def test_a_short_answer_that_asks_opens_the_window_even_when_it_ended_before_the_mark_came() -> None:
    """Reparo 3: the mark came after speak (voice.follow() after speech.speak); a short answer could end before it,
    and the window never opened. The mark now goes with the speak (Voice.say), before the answer can sound."""
    written: list[dict] = []
    ear = _gated(np.zeros(8 * RATE, np.float32), written)
    ear._state = lambda: None
    assert ear.say("¿Cuál?", follow=True)
    ear.speech.speaking = True
    ear._speaking(True)
    ear.speech.speaking = False
    ear._speaking(False)                                     # the answer ended
    assert ear._start is not None and ear._window


def test_a_cancelled_answer_that_asked_opens_no_window_then_or_after_the_next_answer() -> None:
    """Reparo 3: the App's cancel of the answer that asked left the mark armed."""
    written: list[dict] = []
    ear = _asked(written)
    ear.speech.cancel()                                      # the App's voice.cancel
    ear._speaking(False)
    assert ear._start is None and not ear._window
    ear.speech.speaking = True
    ear._speaking(True)                                      # another answer, that asks nothing
    ear.speech.speaking = False
    ear._speaking(False)
    assert ear._start is None and not ear._window


def test_barge_in_asked_without_the_stage_is_said_in_the_status(monkeypatch: pytest.MonkeyPatch) -> None:
    """Reparo 4: the switch on and no stage (it did not open, or the owner turned it off): BAXY cannot be called over
    its voice, and the status says so instead of the switch doing nothing unsaid."""
    monkeypatch.delenv("BAXY_ECHO_CANCEL", raising=False)
    ear = _ear(monkeypatch, [])
    ear._detector = SimpleNamespace(reset=lambda: None)
    monkeypatch.setattr(voice_echo, "open_stage", lambda _rate: None)
    assert ear.start("wake", barge_in=True)
    assert ear.status()["barge_in_off"] is True
    assert ear.start("wake", barge_in=False)
    assert ear.status()["barge_in_off"] is False
