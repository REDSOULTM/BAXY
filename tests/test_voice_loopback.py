"""DIAX4: the loopback read with ctypes (voice_loopback.py) hands voice_echo what PyAudioWPatch did: mono at 16 kHz."""
from __future__ import annotations

import time
from collections.abc import Callable

import numpy as np
import pytest

from baxy_mind import voice_echo, voice_loopback
from baxy_mind.voice_loopback import FLOAT_SUBTYPE, PCM_SUBTYPE, GUID, WAVEFORMATEX, WAVEFORMATEXTENSIBLE

RATE = 16000


def _format(tag: int, bits: int, subtype: str | None = None) -> tuple[WAVEFORMATEX, WAVEFORMATEXTENSIBLE | None]:
    fmt = WAVEFORMATEX(wFormatTag=tag, nChannels=2, nSamplesPerSec=48000, wBitsPerSample=bits)
    if subtype is None:
        return fmt, None
    extensible = WAVEFORMATEXTENSIBLE(Format=fmt, SubFormat=GUID.of(subtype))
    return fmt, extensible


def test_the_format_structures_have_the_sizes_of_mmreg_h() -> None:
    import ctypes
    assert (ctypes.sizeof(WAVEFORMATEX), ctypes.sizeof(WAVEFORMATEXTENSIBLE)) == (18, 40)
    assert WAVEFORMATEXTENSIBLE.SubFormat.offset == 24


@pytest.mark.parametrize(("tag", "bits", "subtype", "dtype"), [
    (0xFFFE, 32, FLOAT_SUBTYPE, "<f4"), (0xFFFE, 16, PCM_SUBTYPE, "<i2"), (0xFFFE, 32, PCM_SUBTYPE, "<i4"),
    (3, 32, None, "<f4"), (1, 16, None, "<i2")])
def test_the_mix_formats_windows_gives_are_read(tag: int, bits: int, subtype: str | None, dtype: str) -> None:
    assert voice_loopback.sample_format(*_format(tag, bits, subtype)) == np.dtype(dtype)


def test_a_mix_format_it_cannot_read_is_refused_not_guessed() -> None:
    with pytest.raises(OSError):
        voice_loopback.sample_format(*_format(0xFFFE, 24, PCM_SUBTYPE))


def test_samples_become_float_in_range() -> None:
    raw = np.array([32767, -32768, 0], "<i2").tobytes()
    assert np.allclose(voice_loopback.as_float(raw, np.dtype("<i2")), [32767 / 32768, -1.0, 0.0])
    floats = np.array([0.5, -0.25], "<f4")
    assert np.array_equal(voice_loopback.as_float(floats.tobytes(), np.dtype("<f4")), floats)


def test_a_packet_is_held_as_mono_at_the_ears_rate() -> None:
    loop = voice_echo.Loopback.__new__(voice_echo.Loopback)
    loop._lock, loop._rate, loop.trimmed = voice_echo.threading.Lock(), RATE, 0
    loop._held, loop._samples, loop._resample = voice_echo.deque(), 0, None
    t = np.arange(48000 * 2) / 48000
    tone = np.sin(2 * np.pi * 440 * t).astype(np.float32)
    for at in range(0, len(tone), 480):     # 10 ms packets, two channels
        loop._heard(np.stack([tone[at:at + 480], tone[at:at + 480]], 1), 48000)
    held = np.concatenate(list(loop._held))
    assert abs(len(held) - 2 * RATE) <= 64 and loop._samples == len(held)
    wave = held[RATE // 2:RATE]
    spectrum = np.abs(np.fft.rfft(wave))
    assert abs(np.argmax(spectrum) * RATE / len(wave) - 440) < 3


def test_a_reader_that_ended_by_itself_says_so(capsys: pytest.CaptureFixture[str]) -> None:
    # RVT6 E2: the failure of a running reader was kept where nobody read it. No device is opened here.
    reader = voice_loopback.WasapiLoopback.__new__(voice_loopback.WasapiLoopback)
    reader._failure, reader._stop = None, voice_loopback.threading.Event()
    assert reader.failed is False
    reader._lost(OSError("AUDCLNT_E_DEVICE_INVALIDATED"))
    assert reader.failed is True
    assert "echo cancellation lost: OSError('AUDCLNT_E_DEVICE_INVALIDATED')" in capsys.readouterr().err
    loop = voice_echo.Loopback.__new__(voice_echo.Loopback)
    loop._reader = reader
    assert loop.failed() is True


# AEC-SIGUE (2026-12-01, live on the notebook with the installed 1.5.9): the reference was the loopback of the output
# that was the default when the microphone opened. After «cambia la salida de audio a los altavoces» it kept reading the
# old device (silence) and the PC's own sound woke BAXY 4 times out of 5; reopening the microphone fixed it (0/5).


def _bare_loopback() -> voice_echo.Loopback:
    loop = voice_echo.Loopback.__new__(voice_echo.Loopback)
    loop._lock, loop._rate, loop.trimmed = voice_echo.threading.Lock(), RATE, 0
    loop._held, loop._samples, loop._resample = voice_echo.deque(), 0, None
    return loop


def _tone(rate: int, seconds: float, hz: float = 440.0) -> np.ndarray:
    t = np.arange(int(rate * seconds)) / rate
    return np.sin(2 * np.pi * hz * t).astype(np.float32)


def _feed(loop: voice_echo.Loopback, tone: np.ndarray, rate: int) -> None:
    step = rate // 100
    for at in range(0, len(tone), step):
        loop._heard(np.stack([tone[at:at + step], tone[at:at + step]], 1), rate)


def test_a_new_source_rate_is_resampled_at_its_own_rate() -> None:
    # The new default output can mix at another rate (48 kHz speakers, 44.1 kHz headphones).
    loop = _bare_loopback()
    _feed(loop, _tone(48000, 0.5), 48000)
    loop.take(loop._samples)
    _feed(loop, _tone(44100, 1.0), 44100)
    held = np.concatenate(list(loop._held))
    assert abs(len(held) - RATE) <= 200     # a new resampler starts with its filter's delay (~10 ms at 44.1 kHz)
    wave = held[RATE // 4:RATE * 3 // 4]
    assert abs(np.argmax(np.abs(np.fft.rfft(wave))) * RATE / len(wave) - 440) < 4


def test_a_new_default_output_drops_what_the_old_one_left_held() -> None:
    loop = _bare_loopback()
    _feed(loop, _tone(48000, 0.5), 48000)
    assert loop._samples
    loop._switched("{0.0.0.00000000}.{headphones}")
    assert (loop._samples, list(loop._held), loop.name) == (0, [], "{0.0.0.00000000}.{headphones}")
    _feed(loop, np.full(4410, 0.5, np.float32), 44100)
    assert abs(loop._samples - 1600) <= 200     # 0.1 s at 16 kHz, plus the new resampler's delay


class _FakeCapture:
    """One device's loopback: each read hands a 10 ms packet whose samples are its ``level``."""

    def __init__(self, devices: _FakeDevices, name: str) -> None:
        self.name, self.rate, self.channels = name, devices.rates[name], 2
        self.level, self.closed, self.lost = devices.levels[name], False, False
        devices.opened.append(self)

    def read(self) -> list[np.ndarray]:
        if self.lost:
            raise OSError("AUDCLNT_E_DEVICE_INVALIDATED")
        return [np.full((self.rate // 100, self.channels), self.level, np.float32)]

    def close(self) -> None:
        self.closed = True


class _FakeDevices:
    """The MMDevice layer, faked: which render endpoint is the default, and opening its loopback."""

    def __init__(self) -> None:
        self.default: str | None = "speakers"
        self.rates = {"speakers": 48000, "headphones": 44100}
        self.levels = {"speakers": 0.25, "headphones": 0.75}
        self.refuse: set[str] = set()
        self.opened: list[_FakeCapture] = []
        self.closed = False

    def __call__(self) -> _FakeDevices:     # the factory the reader calls on its own thread
        return self

    def default_id(self) -> str:
        if self.default is None:        # no output at all: GetDefaultAudioEndpoint gives E_NOTFOUND
            raise OSError("E_NOTFOUND")
        return self.default

    def open(self) -> _FakeCapture:
        if self.default is None:
            raise OSError("E_NOTFOUND")
        if self.default in self.refuse:
            raise OSError("AUDCLNT_E_UNSUPPORTED_FORMAT")
        return _FakeCapture(self, self.default)

    def close(self) -> None:
        self.closed = True


def _until(condition: Callable[[], bool], seconds: float = 3.0) -> bool:
    end = time.monotonic() + seconds
    met = condition()
    while not met and time.monotonic() < end:
        time.sleep(0.005)
        met = condition()
    return met


def _reader(monkeypatch: pytest.MonkeyPatch, devices: _FakeDevices
            ) -> tuple[voice_loopback.WasapiLoopback, list[tuple[float, int]], list[str]]:
    monkeypatch.setattr(voice_loopback, "FOLLOW_S", 0.02, raising=False)
    heard: list[tuple[float, int]] = []
    switched: list[str] = []
    reader = voice_loopback.WasapiLoopback(lambda audio, rate: heard.append((float(audio[0, 0]), rate)),
                                           switched.append, devices=devices)
    return reader, heard, switched


def test_the_reader_follows_the_default_output_when_it_changes(monkeypatch: pytest.MonkeyPatch) -> None:
    devices = _FakeDevices()
    reader, heard, switched = _reader(monkeypatch, devices)
    try:
        assert reader.name == "speakers" and _until(lambda: (0.25, 48000) in heard)
        devices.default = "headphones"
        assert _until(lambda: (0.75, 44100) in heard)
        assert switched == ["headphones"] and reader.name == "headphones" and reader.rate == 44100
        assert devices.opened[0].closed and not reader.failed
        after = heard[heard.index((0.75, 44100)):]
        assert all(packet == (0.75, 44100) for packet in after)
    finally:
        reader.close()
    assert devices.opened[-1].closed and devices.closed


def test_a_default_output_unplugged_under_the_reader_is_followed(monkeypatch: pytest.MonkeyPatch) -> None:
    # Unplugged headphones: the old stream fails (device invalidated) and Windows has already picked another default.
    devices = _FakeDevices()
    reader, heard, switched = _reader(monkeypatch, devices)
    try:
        assert _until(lambda: bool(heard))
        devices.default = "headphones"
        devices.opened[0].lost = True
        assert _until(lambda: switched == ["headphones"]) and not reader.failed
    finally:
        reader.close()


# Blind review of AEC-SIGUE (01-12): a reopen that failed once ended the reader, so the echo cancellation stayed off
# until the microphone reopened: an output that is not ready yet (a headset still connecting), none at all for a
# moment, or a stream broken on the same output (its rate changed, the driver reset). The reader keeps trying the
# default every FOLLOW_S, says the cancellation is off meanwhile, once, and comes back by itself.


def test_a_new_default_that_does_not_open_is_retried_until_it_does(monkeypatch: pytest.MonkeyPatch,
                                                                   capsys: pytest.CaptureFixture[str]) -> None:
    devices = _FakeDevices()
    devices.refuse.add("headphones")
    reader, heard, switched = _reader(monkeypatch, devices)
    try:
        assert _until(lambda: bool(heard))
        devices.default = "headphones"
        assert _until(lambda: reader.failed) and devices.opened[0].closed and switched == []
        time.sleep(0.15)                # several retries while it does not open
        assert capsys.readouterr().err.count("echo cancellation lost: OSError('AUDCLNT_E_UNSUPPORTED_FORMAT')") == 1
        devices.refuse.clear()
        assert _until(lambda: (0.75, 44100) in heard)
        assert switched == ["headphones"] and not reader.failed and not devices.closed
    finally:
        reader.close()
    assert devices.closed


def test_a_lost_stream_on_the_same_default_is_reopened(monkeypatch: pytest.MonkeyPatch) -> None:
    devices = _FakeDevices()
    reader, heard, switched = _reader(monkeypatch, devices)
    try:
        assert _until(lambda: bool(heard))
        devices.opened[0].lost = True
        assert _until(lambda: len(devices.opened) == 2) and devices.opened[0].closed
        assert _until(lambda: switched == ["speakers"]) and not reader.failed
        count = len(heard)
        assert _until(lambda: len(heard) > count)
    finally:
        reader.close()


def test_no_default_output_for_a_moment_is_waited_for(monkeypatch: pytest.MonkeyPatch) -> None:
    devices = _FakeDevices()
    reader, heard, switched = _reader(monkeypatch, devices)
    try:
        assert _until(lambda: bool(heard))
        devices.default = None
        devices.opened[0].lost = True
        assert _until(lambda: reader.failed)
        devices.default = "headphones"
        assert _until(lambda: switched == ["headphones"]) and not reader.failed
        assert _until(lambda: (0.75, 44100) in heard)
    finally:
        reader.close()


# Review point 9 (02-12): a stream that broke was reopened on the next poll, so an output whose stream opens and fails
# at once (a driver resetting, a format it cannot hold) was opened and closed every POLL_S, some 200 times a second.


class _BrokenDevices(_FakeDevices):
    """An output that opens but whose stream fails at the first read, every time."""

    def open(self) -> _FakeCapture:
        capture = super().open()
        capture.lost = True
        return capture


def test_a_stream_that_breaks_at_once_is_retried_every_follow_s(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(voice_loopback, "FOLLOW_S", 0.1, raising=False)
    devices = _BrokenDevices()
    reader = voice_loopback.WasapiLoopback(lambda audio, rate: None, lambda name: None, devices=devices)
    try:
        time.sleep(1.0)
        opened = len(devices.opened)
    finally:
        reader.close()
    assert opened <= 1 + round(1.0 / 0.1) + 1, opened


def test_a_stream_that_was_reading_is_reopened_at_once_when_it_breaks(monkeypatch: pytest.MonkeyPatch) -> None:
    monkeypatch.setattr(voice_loopback, "FOLLOW_S", 0.3, raising=False)
    devices = _FakeDevices()
    heard: list[float] = []
    reader = voice_loopback.WasapiLoopback(lambda audio, rate: heard.append(float(audio[0, 0])), lambda name: None,
                                           devices=devices)
    try:
        assert _until(lambda: bool(heard))
        time.sleep(0.4)                 # it has been reading longer than FOLLOW_S
        broke = time.monotonic()
        devices.opened[0].lost = True
        assert _until(lambda: len(devices.opened) == 2)
        assert time.monotonic() - broke < 0.2
    finally:
        reader.close()
