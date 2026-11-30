"""DIAX4: the loopback read with ctypes (voice_loopback.py) hands voice_echo what PyAudioWPatch did: mono at 16 kHz."""
from __future__ import annotations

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
