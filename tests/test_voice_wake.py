"""The staggered wake detector (src/baxy_mind/voice.py, StaggeredWake): each copy is primed a fraction of a chunk of
silence behind the one before, its firings are told in the audio's own time, and one «Baxy» counts once."""
from dataclasses import dataclass
from types import SimpleNamespace

import numpy as np
import pytest

from baxy_mind.voice import RATE, StaggeredWake, wake_primer_s


@dataclass
class Hit:
    time_s: float
    probability: float


class FakeDetector:
    """Fires once when its fed audio passes `at` seconds of its own time."""

    shift = 128  # fbank frames per chunk, as k4's Kroko encoder (1.28 s)

    def __init__(self, at: float) -> None:
        self.at = at
        self.reset()

    def reset(self) -> None:
        self.samples = 0
        self.fired = False

    def accept(self, audio: np.ndarray) -> list[Hit]:
        self.samples += len(audio)
        if not self.fired and self.samples / RATE >= self.at:
            self.fired = True
            return [Hit(self.at, 0.9)]
        return []


def test_copies_are_primed_a_fraction_of_a_chunk_apart_and_told_in_the_audios_time() -> None:
    made: list[FakeDetector] = []

    def make() -> FakeDetector:
        made.append(FakeDetector(at=2.0 + wake_primer_s(FakeDetector.shift)))  # its own time begins with the primer
        return made[-1]

    wake = StaggeredWake(make, 2, rearm_s=2.0)
    assert [d.samples for d in wake._copies] == [0, int(0.64 * RATE)]
    heard = []
    for _ in range(40):
        heard += wake.accept(np.zeros(1600, np.float32))
    # the second copy, 0.64 s of silence ahead, reaches its 2.0 s first, at 1.36 s of the audio; the first copy's
    # firing at 2.0 s is the same «Baxy» and is not told again
    assert [round(h.time_s, 2) for h in heard] == [1.36]


def test_reset_primes_the_copies_again() -> None:
    made: list[FakeDetector] = []
    wake = StaggeredWake(lambda: made.append(FakeDetector(at=5.0)) or made[-1], 4, rearm_s=2.0)
    wake.accept(np.zeros(1600, np.float32))
    wake.reset()
    assert [d.samples for d in wake._copies] == [0, int(0.32 * RATE), int(0.64 * RATE), int(0.96 * RATE)]


def test_one_detector_is_built_and_the_copies_share_its_sessions_with_their_own_state() -> None:
    made: list[FakeDetector] = []
    wake = StaggeredWake(lambda: made.append(FakeDetector(at=5.0)) or made[-1], 4, rearm_s=2.0)
    assert len(made) == 1  # the model sessions are loaded once, not once per copy
    assert len({id(d) for d in wake._copies}) == 4
    assert all(d.at is made[0].at for d in wake._copies)  # what reset() does not make again is shared
    wake._copies[1].samples += 1
    assert wake._copies[2].samples == int(0.64 * RATE)  # each copy's state is its own


def test_the_detector_hears_a_soft_call_raised_and_a_loud_one_as_it_is() -> None:
    from baxy_mind import voice as _voice
    soft = np.full(_voice.BLOCK, 0.05, np.float32)
    peak = 0.0
    for _ in range(50):  # seconds of a soft room: the gain reaches its cap
        peak, raised = _voice.wake_gain(peak, soft)
    assert np.allclose(raised, soft * _voice.WAKE_GAIN_CAP)
    loud = np.full(_voice.BLOCK, 0.9, np.float32)
    peak, raised = _voice.wake_gain(peak, loud)
    assert np.array_equal(raised, loud * (_voice.WAKE_TARGET / 0.9)) and np.abs(raised).max() <= _voice.WAKE_TARGET + 1e-6


_FAKE_RUNTIME = '''
class _Options:
    def __init__(self):
        self.entries = {}

    def add_session_config_entry(self, key, value):
        self.entries[key] = value


class _Ort:
    SessionOptions = _Options
    version = "fake"


ort = _Ort()


class BaxyWakeDetector:
    shift = 128

    def __init__(self, encoder, head, threshold, debounce_s, threads):
        self.threads = threads
        self.options = ort.SessionOptions()
        self.version = ort.version

    def reset(self):
        pass

    def accept(self, audio):
        return []
'''


def _fake_package(folder):
    folder.mkdir()
    (folder / "config.json").write_text('{"encoder": {"file": "e.onnx"}, "head": {"file": "h.onnx"}, '
                                        '"threshold": 0.5, "debounce_s": 2.0}', encoding="utf-8")
    (folder / "baxy_wake_runtime.py").write_text(_FAKE_RUNTIME, encoding="utf-8")
    return folder


def test_the_wake_encoder_runs_on_two_threads_that_sleep_when_idle(tmp_path, monkeypatch) -> None:
    from baxy_mind import voice as _voice
    monkeypatch.delenv("BAXY_RENEW_WAKE_THREADS", raising=False)
    wake = _voice.load_wake(_fake_package(tmp_path / "wake"))
    assert len(wake._copies) == _voice.WAKE_COPIES
    first = wake._copies[0]
    assert first.threads == 2
    # an idle ONNX Runtime thread spins by default: two spinning threads tripled the CPU of a copy (0.108 -> 0.334 of a
    # core) for the same chunk time
    assert first.options.entries == {"session.intra_op.allow_spinning": "0"}
    assert first.version == "fake"  # the rest of the package's onnxruntime is the same


def test_one_wake_thread_comes_back_with_the_variable(tmp_path, monkeypatch) -> None:
    from baxy_mind import voice as _voice
    monkeypatch.setenv("BAXY_RENEW_WAKE_THREADS", "1")
    assert _voice.load_wake(_fake_package(tmp_path / "wake"))._copies[0].threads == 1
    monkeypatch.setenv("BAXY_RENEW_WAKE_THREADS", "dos")
    assert _voice.load_wake(_fake_package(tmp_path / "wake2"))._copies[0].threads == _voice.WAKE_THREADS


class _CountingWake:
    """Counts its resets; after the second one, «Baxy» is heard 0.5 s into what it hears."""

    def __init__(self) -> None:
        self.resets, self.t, self.fired = 0, 0.0, False

    def reset(self) -> None:
        self.resets, self.t = self.resets + 1, 0.0

    def accept(self, block) -> list:
        self.t += len(block) / RATE
        if self.resets == 2 and not self.fired and self.t >= 0.5:
            self.fired = True
            return [SimpleNamespace(time_s=0.5)]
        return []


def _listening_quietly(speech: bool):
    from baxy_mind import voice as _voice

    class _Marks:
        def reset(self) -> None:
            pass

        def marks(self, block, settle: bool = False) -> np.ndarray:
            self.first = np.full(len(block), speech, bool)  # Vad.first: the same at SPEECH_FIRST_P
            return self.first

    listening = object.__new__(_voice.Voice)
    listening._mode, listening._detector, listening._vad = "wake", _CountingWake(), _Marks()
    listening._on_early, listening._on_wake, listening._heard = None, None, 0
    listening._wake_peak, listening._write = _voice.WAKE_TARGET, lambda message: None
    listening.speech = SimpleNamespace(speaking=False)  # BAXY silent
    listening._reset()
    return listening


def test_with_no_request_the_wake_detector_starts_afresh_after_a_quiet_minute() -> None:
    from baxy_mind import voice as _voice
    listening = _listening_quietly(speech=False)
    block = np.zeros(_voice.BLOCK, np.float32)
    for _ in range(int(_voice.WAKE_RESET_S * 10) + 6):  # a minute and 0.6 s of a quiet room
        listening._feed(block)
    assert listening._detector.resets == 2
    # reset with the block that completes the minute (it began 0.1 s before), «Baxy» 0.5 s into what it heard since
    assert listening._start == pytest.approx(_voice.WAKE_RESET_S - _voice.BLOCK / RATE + 0.5)


def test_while_someone_speaks_the_wake_detector_is_not_reset() -> None:
    from baxy_mind import voice as _voice
    listening = _listening_quietly(speech=True)
    block = np.full(_voice.BLOCK, 0.0, np.float32)
    for _ in range(int(_voice.WAKE_RESET_S * 10) + 20):
        listening._feed(block)
    assert listening._detector.resets == 1  # only the start's


def test_a_package_that_names_its_copies_and_threads_gets_them(tmp_path) -> None:
    # uso-79: k6r decides every 40 ms from what it already heard; it was measured as one copy on one thread
    import json
    from baxy_mind import voice as _voice
    folder = _fake_package(tmp_path / "k6r")
    config = json.loads((folder / "config.json").read_text(encoding="utf-8"))
    (folder / "config.json").write_text(json.dumps({**config, "copies": 1, "threads": 1}), encoding="utf-8")
    wake = _voice.load_wake(folder)
    assert len(wake._copies) == 1 and wake._copies[0].threads == 1


def test_the_fast_package_is_loaded_only_when_it_is_set(tmp_path, monkeypatch, capsys) -> None:
    from baxy_mind import voice as _voice
    monkeypatch.delenv("BAXY_RENEW_WAKE_FAST_DIR", raising=False)
    assert _voice.load_fast_wake() is None  # a machine without the package: k5 alone, as before
    assert capsys.readouterr().err == ""
    monkeypatch.setenv("BAXY_RENEW_WAKE_FAST_DIR", str(_fake_package(tmp_path / "k6r")))
    assert isinstance(_voice.load_fast_wake(), StaggeredWake)
    # uso-93: on by default, so the mind's stderr log says it is heard (an installed BAXY has no other trace of it)
    assert "k6r heard beside the wake word" in capsys.readouterr().err


def test_none_turns_the_fast_package_off_without_a_failure(tmp_path, monkeypatch, capsys) -> None:
    # uso-93: the App gives the registered package by default; a bench (or whoever wants it off) says none
    from baxy_mind import voice as _voice
    for off in ("none", "NONE", " none "):
        monkeypatch.setenv("BAXY_RENEW_WAKE_FAST_DIR", off)
        assert _voice.load_fast_wake() is None
    assert capsys.readouterr().err == ""


def test_a_fast_package_that_does_not_load_leaves_k5_alone(tmp_path, monkeypatch, capsys) -> None:
    from baxy_mind import voice as _voice
    monkeypatch.setenv("BAXY_RENEW_WAKE_FAST_DIR", str(tmp_path / "missing"))
    assert _voice.load_fast_wake() is None
    assert "k5 is heard alone" in capsys.readouterr().err


def _either(k5_at: float, fast_at: float):
    from baxy_mind import voice as _voice
    k5 = StaggeredWake(lambda: FakeDetector(at=k5_at + wake_primer_s(FakeDetector.shift)), 1, rearm_s=2.0)  # primer first
    fast = StaggeredWake(lambda: FakeDetector(at=fast_at + wake_primer_s(FakeDetector.shift)), 1, rearm_s=2.0)
    return _voice.EitherWake(k5, fast), k5


def _heard(wake, seconds: float) -> list[float]:
    heard = []
    for _ in range(int(seconds * 10)):
        heard += [round(h.time_s, 2) for h in wake.accept(np.zeros(1600, np.float32))]
    return heard


def test_either_tells_the_first_firing_and_the_other_one_of_the_same_word_never() -> None:
    # k6r fires at the word's end (3.0 s); k5 tells the same word a chunk later, with its frame's time (2.9 s)
    wake, _ = _either(k5_at=2.9, fast_at=3.0)
    wake._main._copies[0].samples = -int(1.2 * RATE)  # k5's firing reaches it 1.2 s later than its frame time
    assert _heard(wake, 6) == [3.0]


def test_either_still_hears_what_only_k5_hears_and_a_later_word() -> None:
    wake, _ = _either(k5_at=1.0, fast_at=99.0)  # the fast package never fires: k5 alone, as before
    assert _heard(wake, 3) == [1.0]
    wake, _ = _either(k5_at=1.0, fast_at=3.5)    # another word past the re-arm is told again
    assert _heard(wake, 5) == [1.0, 3.5]


def test_either_resets_both_and_scores_are_k5s() -> None:
    wake, k5 = _either(k5_at=1.0, fast_at=1.0)
    assert _heard(wake, 2) == [1.0]
    wake.reset()
    assert _heard(wake, 2) == [1.0]  # both heard from zero again, the re-arm with them
    k5._copies[0].trace = [(0.5 + k5.primer_s, 0.2)]
    assert wake.scores() == [(0.5, 0.2)]  # in the audio's time, the primer taken off


def test_a_package_names_how_long_f44_holds_its_firings_and_k5_keeps_the_second(tmp_path) -> None:
    import json
    from baxy_mind import voice as _voice, voice_echo
    assert _voice.load_wake(_fake_package(tmp_path / "k5")).played_hold_s == voice_echo.PLAYED_HOLD_S
    folder = _fake_package(tmp_path / "k6r")
    config = json.loads((folder / "config.json").read_text(encoding="utf-8"))
    (folder / "config.json").write_text(json.dumps({**config, "played_hold_s": 0.2}), encoding="utf-8")
    fast = _voice.load_wake(folder)
    assert fast.played_hold_s == 0.2
    # beside k5 the check is k5's (EitherWake.twin), so its second stands
    assert _voice.EitherWake(_voice.load_wake(_fake_package(tmp_path / "k5b")), fast).played_hold_s == voice_echo.PLAYED_HOLD_S


@pytest.mark.parametrize("given", [None, "", "  "])
def test_no_wake_folder_given_loads_none_from_the_current_folder(tmp_path, monkeypatch, capsys, given) -> None:
    # V132 (1.3.2): the App names no wake folder when the product's is gone or changed (MindRuntimeDiscovery); Path("") is
    # the current folder, so a config.json there was taken for the wake word. The ear starts without one and says so.
    import sys
    import types
    from baxy_mind import voice as _voice
    (tmp_path / "config.json").write_text("{}", encoding="utf-8")
    monkeypatch.chdir(tmp_path)
    if given is None:
        monkeypatch.delenv("BAXY_RENEW_WAKE_DIR", raising=False)
    else:
        monkeypatch.setenv("BAXY_RENEW_WAKE_DIR", given)
    (tmp_path / "stt").mkdir()
    (tmp_path / "stt" / "tokens.txt").write_text("a 0", encoding="utf-8")
    monkeypatch.setenv("BAXY_RENEW_STT_DIR", str(tmp_path / "stt"))
    monkeypatch.setitem(sys.modules, "sherpa_onnx", types.ModuleType("sherpa_onnx"))
    monkeypatch.setattr(_voice, "Vad", lambda _sherpa: object())
    loaded: list = []
    monkeypatch.setattr(_voice, "load_wake", lambda folder: loaded.append(folder))
    ear = SimpleNamespace(failure="", _detector=None, _hear_from=lambda _vad: None, _load_turn=lambda: None,
                          _load_recognizer=lambda _sherpa, _stt: None,
                          _loaded=SimpleNamespace(set=lambda: None))
    _voice.Voice._load(ear)
    assert loaded == [] and ear._detector is None
    assert ear.failure == "BAXY_RENEW_WAKE_DIR has no wake word"
    assert "BAXY_RENEW_WAKE_DIR has no wake word" in capsys.readouterr().err


class _Listener:
    """Keeps what it hears since its last reset; «Baxy» once its own time passes `at`, told in that time."""

    shift = 4  # k6r: decides every 40 ms (no chunks)

    def __init__(self, at: float = 99.0) -> None:
        self.at = at
        self.reset()

    def reset(self) -> None:
        self.heard: list[np.ndarray] = []

    def accept(self, audio: np.ndarray) -> list[Hit]:
        before = sum(len(b) for b in self.heard)
        self.heard.append(np.array(audio, np.float32, copy=True))
        at = round(self.at * RATE)
        return [Hit(self.at, 0.9)] if before < at <= before + len(audio) else []


def test_after_each_reset_the_detector_hears_a_quiet_room_before_the_audio() -> None:
    """WAK1 (real use, 17/18-11): BAXY resets the detector when it starts to speak and feeds it nothing while it speaks,
    so the next call reached a detector with no past: reset 0.1 s before «Baxi» it heard 83 of 101 real calls it hears
    with its past. Before the first audio after a reset it hears WAKE_PRIME_S of a quiet room (low noise, never digital
    silence nor a sound)."""
    from baxy_mind import voice as _voice
    made: list[_Listener] = []
    wake = StaggeredWake(lambda: made.append(_Listener()) or made[-1], 1, rearm_s=2.0)
    block = np.full(1600, 0.2, np.float32)
    wake.accept(block)
    heard = wake._copies[0].heard
    assert len(heard) == 2 and np.array_equal(heard[1], block)
    primer = heard[0]
    assert len(primer) == round(wake.primer_s * RATE) and wake.primer_s == pytest.approx(_voice.WAKE_PRIME_S)
    assert 0.0 < float(np.sqrt(np.mean(primer ** 2))) <= 0.002 and np.abs(primer).max() < 0.02
    wake.accept(block)
    assert len(wake._copies[0].heard) == 3  # once per reset
    wake.reset()  # BAXY starts to speak
    wake.accept(block)
    assert len(wake._copies[0].heard) == 2 and np.array_equal(wake._copies[0].heard[0], primer)


def test_a_call_after_the_primer_is_told_in_the_audios_time() -> None:
    from baxy_mind import voice as _voice
    wake = StaggeredWake(lambda: _Listener(at=_voice.WAKE_PRIME_S + 0.3), 1, rearm_s=2.0)
    heard = []
    for _ in range(5):
        heard += wake.accept(np.full(1600, 0.2, np.float32))
    assert [round(h.time_s, 2) for h in heard] == [0.3]


def test_a_firing_inside_the_primer_is_neither_told_nor_holds_the_next_call() -> None:
    made: list[_Listener] = []
    wake = StaggeredWake(lambda: made.append(_Listener(at=0.1)) or made[-1], 1, rearm_s=2.0)
    assert wake.accept(np.zeros(1600, np.float32)) == []
    first = wake._copies[0]
    first.at = sum(len(b) for b in first.heard) / RATE + 0.1  # a real call 0.2 s into the audio
    heard = []
    for _ in range(3):
        heard += wake.accept(np.full(1600, 0.2, np.float32))
    assert [round(h.time_s, 2) for h in heard] == [0.2]


@pytest.mark.parametrize("shift", [4, 128])
def test_the_primer_is_a_whole_number_of_the_detectors_decisions(shift) -> None:
    """A primer of half a decision moved every later decision of the stream (k6r decides every 4 fbank frames, 40 ms:
    0.5 s is 12.5 of them; a call 27 s later went 0.94 → 0.28): it is whole decisions, so past the detector's reach
    after a reset it decides as it did without one."""
    class _Shifted(_Listener):
        pass
    _Shifted.shift = shift
    wake = StaggeredWake(_Shifted, 1, rearm_s=2.0)
    wake.accept(np.zeros(1600, np.float32))
    primer = wake._copies[0].heard[0]
    assert len(primer) % (shift * RATE // 100) == 0 and len(primer) > 0
    assert len(primer) / RATE == pytest.approx(wake.primer_s)


class _Repeated:
    """«Baxy» each time its own time passes one of `at`, told in that time; it keeps no audio."""

    shift = 4

    def __init__(self, at: list[float]) -> None:
        self.at = at
        self.reset()

    def reset(self) -> None:
        self.samples = 0

    def accept(self, audio: np.ndarray) -> list[Hit]:
        before, self.samples = self.samples, self.samples + len(audio)
        return [Hit(t, 0.9) for t in self.at if before < round(t * RATE) <= self.samples]


def test_a_call_repeated_exactly_when_the_rearm_ends_is_told() -> None:
    """RVT7 W1 (the traces of the real sessions, 18-11): the name said again exactly the re-arm after a firing (the
    detector decides on a 40 ms grid, so 2.00 s is common) was lost: with the primer taken off both times, their
    difference came out a rounding under the re-arm (3.36 - 0.48 and 1.36 - 0.48 are 1.9999999999999998 s apart)."""
    step = _Repeated.shift / 100
    wake = StaggeredWake(lambda: _Repeated([34 * step, 84 * step, 133 * step]), 1, rearm_s=2.0)
    assert wake.primer_s == 12 * step
    heard = []
    for _ in range(60):
        heard += wake.accept(np.zeros(1600, np.float32))
    # the third, one decision before the re-arm ends, is still the same «Baxy» as the second
    assert [round(h.time_s, 2) for h in heard] == [0.88, 2.88]
