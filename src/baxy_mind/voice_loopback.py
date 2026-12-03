"""What the default output device plays, read through WASAPI's loopback with ctypes alone (no package): the reference
voice_echo's canceller subtracts.

DIAX4 (2026-11-16, the owner's real use): the installed BAXY heard with the echo cancellation off all along
(«echo cancellation off: No module named 'pyaudiowpatch'» in its mind-stderr.log, «echo=off» at every firing), and a
song playing on the PC turned a spoken order to minimise an app into two words of something else (an order such as
«baja la persiana» read as «bajo la piscina», to give its shape). voice_echo read the loopback with PyAudioWPatch, which
left the runtime lock 17 minutes after the canceller came in (22b470dd0, «que ya no importa nada desde la voz de Renew»),
and whose binary cannot come back: it is built with mingw-w64 and the 1.3.0 license guard refuses it
(scripts/check_package_licenses.py, MARKERS). Windows gives the loopback to any shared-mode client: «In loopback mode, a
client of WASAPI can capture the audio stream that is being played by a rendering endpoint device»
(https://learn.microsoft.com/en-us/windows/win32/coreaudio/loopback-recording, read 2026-11-16), with
AUDCLNT_STREAMFLAGS_LOOPBACK on the render device's IAudioClient. The interfaces are called through their vtables
(mmdeviceapi.h, audioclient.h); every call runs on this module's own thread, in its multithreaded apartment.

As before, when nothing plays WASAPI sends nothing (the same page: «the loopback stream does not receive any data while
the rendering stream is silent»): the reader gets no packets and voice_echo.Loopback hands zeros.

AEC-SIGUE (2026-12-01, live on the notebook with the installed 1.5.9): a loopback opened on the default output keeps
reading that device when the default changes (headphones plugged in, or BAXY asked to switch the output), and the
canceller's reference went silent: the PC's own sound woke BAXY 4 times out of 5, against 0 of 5 once the microphone was
reopened. A direct WASAPI client has to route its stream itself: «if your media application uses MMDeviceAPI or WASAPI
directly, the application needs to provide the stream routing implementation»
(Microsoft Learn, «Stream Routing», read 2026-12-01), by getting the new default
with IMMDeviceEnumerator::GetDefaultAudioEndpoint and opening the stream on it in its format
(Microsoft Learn, «Stream Routing Implementation Considerations»). The reader asks
for the default's id every FOLLOW_S on its own thread instead of registering an IMMNotificationClient, whose callbacks
would come on another thread in a COM object built by hand; when the id changes it closes the old capture, opens the new
default's and tells ``switched``, so voice_echo drops what the old device left and resamples at the new mix rate.
"""
from __future__ import annotations

import ctypes
import sys
import threading
import time
from ctypes import POINTER, byref, c_uint32, c_void_p, c_wchar_p
from collections.abc import Callable
from typing import Protocol

import numpy as np

CLSID_MMDEVICE_ENUMERATOR = "{BCDE0395-E52F-467C-8E3D-C4579291692E}"
IID_IMMDEVICE_ENUMERATOR = "{A95664D2-9614-4F35-A746-DE8DB63617E6}"
IID_IAUDIO_CLIENT = "{1CB9AD4C-DBFA-4C32-B178-C2F568A703B2}"
IID_IAUDIO_CAPTURE_CLIENT = "{C8ADBD64-E71E-48A0-A4DE-185C395CD317}"
FLOAT_SUBTYPE = "{00000003-0000-0010-8000-00AA00389B71}"   # KSDATAFORMAT_SUBTYPE_IEEE_FLOAT
PCM_SUBTYPE = "{00000001-0000-0010-8000-00AA00389B71}"     # KSDATAFORMAT_SUBTYPE_PCM
E_RENDER, E_CONSOLE = 0, 0
CLSCTX_ALL = 0x17
COINIT_MULTITHREADED = 0x0
AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000
AUDCLNT_BUFFERFLAGS_SILENT = 0x2
BUFFER_100NS = 2_000_000    # 200 ms of shared buffer, read every POLL_S
POLL_S = 0.005
FOLLOW_S = 0.5              # how often the reader asks which device is the default output
# Vtable slots (IUnknown takes 0-2), in the order of their headers.
ENUM_GET_DEFAULT = 4
DEVICE_ACTIVATE, DEVICE_GET_ID = 3, 5
CLIENT_INITIALIZE, CLIENT_GET_MIX_FORMAT, CLIENT_START, CLIENT_STOP, CLIENT_GET_SERVICE = 3, 8, 10, 11, 14
CAPTURE_GET_BUFFER, CAPTURE_RELEASE, CAPTURE_NEXT_SIZE = 3, 4, 5
RELEASE = 2


class GUID(ctypes.Structure):
    _fields_ = [("data1", ctypes.c_uint32), ("data2", ctypes.c_uint16), ("data3", ctypes.c_uint16),
                ("data4", ctypes.c_ubyte * 8)]

    @classmethod
    def of(cls, text: str) -> GUID:
        guid = cls()
        ctypes.oledll.ole32.CLSIDFromString(c_wchar_p(text), byref(guid))
        return guid

    def __str__(self) -> str:
        tail = bytes(self.data4)
        return (f"{{{self.data1:08X}-{self.data2:04X}-{self.data3:04X}-{tail[:2].hex().upper()}-"
                f"{tail[2:].hex().upper()}}}")


class WAVEFORMATEX(ctypes.Structure):
    _pack_ = 1  # mmreg.h packs the format structures: 18 bytes, the extensible part right after
    _fields_ = [("wFormatTag", ctypes.c_uint16), ("nChannels", ctypes.c_uint16), ("nSamplesPerSec", ctypes.c_uint32),
                ("nAvgBytesPerSec", ctypes.c_uint32), ("nBlockAlign", ctypes.c_uint16),
                ("wBitsPerSample", ctypes.c_uint16), ("cbSize", ctypes.c_uint16)]


class WAVEFORMATEXTENSIBLE(ctypes.Structure):
    _pack_ = 1
    _fields_ = [("Format", WAVEFORMATEX), ("wValidBitsPerSample", ctypes.c_uint16), ("dwChannelMask", ctypes.c_uint32),
                ("SubFormat", GUID)]


def _call(pointer: c_void_p, slot: int, argtypes: tuple[type, ...] = (), *args: object) -> None:
    """The method in ``slot`` of the COM object ``pointer``, with its argument types; a failed HRESULT raises OSError."""
    vtable = ctypes.cast(pointer, POINTER(POINTER(c_void_p))).contents
    ctypes.WINFUNCTYPE(ctypes.HRESULT, c_void_p, *argtypes)(vtable[slot])(pointer, *args)


def _release(pointer: c_void_p) -> None:
    if pointer:
        vtable = ctypes.cast(pointer, POINTER(POINTER(c_void_p))).contents
        ctypes.WINFUNCTYPE(ctypes.c_ulong, c_void_p)(vtable[RELEASE])(pointer)


def sample_format(fmt: WAVEFORMATEX, extensible: WAVEFORMATEXTENSIBLE | None) -> np.dtype:
    """The numpy type of the mix format's samples: 32-bit float, or 16/32-bit PCM; anything else is refused."""
    if fmt.wFormatTag == 0xFFFE and extensible is not None:
        subtype = str(extensible.SubFormat)
        kind = "float" if subtype == FLOAT_SUBTYPE else "pcm" if subtype == PCM_SUBTYPE else subtype
    else:
        kind = {3: "float", 1: "pcm"}.get(fmt.wFormatTag, str(fmt.wFormatTag))
    if kind == "float" and fmt.wBitsPerSample == 32:
        return np.dtype("<f4")
    if kind == "pcm" and fmt.wBitsPerSample in (16, 32):
        return np.dtype("<i2" if fmt.wBitsPerSample == 16 else "<i4")
    raise OSError(f"loopback mix format not read: {kind}, {fmt.wBitsPerSample} bits")


def as_float(raw: bytes, dtype: np.dtype) -> np.ndarray:
    """``raw`` samples as float32 in [-1, 1]."""
    samples = np.frombuffer(raw, dtype)
    if dtype.kind == "f":
        return samples.astype(np.float32, copy=False)
    return (samples / float(2 ** (8 * dtype.itemsize - 1))).astype(np.float32)


def _endpoint_id(device: c_void_p) -> str:
    """IMMDevice::GetId: the endpoint's id, not the name Windows shows."""
    name = c_void_p()
    _call(device, DEVICE_GET_ID, (POINTER(c_void_p),), byref(name))
    try:
        return ctypes.wstring_at(name.value) if name.value else ""
    finally:
        ctypes.windll.ole32.CoTaskMemFree(name)


class Capture(Protocol):
    """One render endpoint's loopback, open and started; ``name`` is the endpoint's id."""
    name: str
    rate: int
    channels: int

    def read(self) -> list[np.ndarray]: ...

    def close(self) -> None: ...


class Devices(Protocol):
    """What the reader asks the MMDevice API, on its own thread: the default output's id, and opening its loopback."""

    def default_id(self) -> str: ...

    def open(self) -> Capture: ...

    def close(self) -> None: ...


class _WasapiCapture:
    """The loopback of the default output (eRender, eConsole) as it is when this opens."""

    def __init__(self, enumerator: c_void_p) -> None:
        self._device, self._client, self._capture = c_void_p(), c_void_p(), c_void_p()
        self._mix = POINTER(WAVEFORMATEX)()
        self._started = False
        try:
            _call(enumerator, ENUM_GET_DEFAULT, (ctypes.c_int, ctypes.c_int, POINTER(c_void_p)), E_RENDER, E_CONSOLE,
                  byref(self._device))
            self.name = _endpoint_id(self._device)
            _call(self._device, DEVICE_ACTIVATE, (POINTER(GUID), c_uint32, c_void_p, POINTER(c_void_p)),
                  byref(GUID.of(IID_IAUDIO_CLIENT)), CLSCTX_ALL, None, byref(self._client))
            _call(self._client, CLIENT_GET_MIX_FORMAT, (POINTER(POINTER(WAVEFORMATEX)),), byref(self._mix))
            fmt = self._mix.contents
            extensible = (ctypes.cast(self._mix, POINTER(WAVEFORMATEXTENSIBLE)).contents
                          if fmt.wFormatTag == 0xFFFE and fmt.cbSize >= 22 else None)
            self._dtype = sample_format(fmt, extensible)
            self.rate, self.channels, self._block = int(fmt.nSamplesPerSec), int(fmt.nChannels), int(fmt.nBlockAlign)
            _call(self._client, CLIENT_INITIALIZE, (ctypes.c_int, c_uint32, ctypes.c_int64, ctypes.c_int64,
                                                    POINTER(WAVEFORMATEX), c_void_p),
                  0, AUDCLNT_STREAMFLAGS_LOOPBACK, BUFFER_100NS, 0, self._mix, None)
            _call(self._client, CLIENT_GET_SERVICE, (POINTER(GUID), POINTER(c_void_p)),
                  byref(GUID.of(IID_IAUDIO_CAPTURE_CLIENT)), byref(self._capture))
            _call(self._client, CLIENT_START)
            self._started = True
        except BaseException:
            self.close()
            raise

    def read(self) -> list[np.ndarray]:
        """The packets played since the last read, each float32 frames × channels."""
        packets: list[np.ndarray] = []
        data, frames, flags, waiting = c_void_p(), c_uint32(), c_uint32(), c_uint32()
        _call(self._capture, CAPTURE_NEXT_SIZE, (POINTER(c_uint32),), byref(waiting))
        while waiting.value:
            _call(self._capture, CAPTURE_GET_BUFFER,
                  (POINTER(c_void_p), POINTER(c_uint32), POINTER(c_uint32), c_void_p, c_void_p),
                  byref(data), byref(frames), byref(flags), None, None)
            count = frames.value
            if flags.value & AUDCLNT_BUFFERFLAGS_SILENT or not data.value:
                audio = np.zeros((count, self.channels), np.float32)
            else:
                audio = as_float(ctypes.string_at(data.value, count * self._block), self._dtype).reshape(-1, self.channels)
            _call(self._capture, CAPTURE_RELEASE, (c_uint32,), count)
            if count:
                packets.append(audio)
            _call(self._capture, CAPTURE_NEXT_SIZE, (POINTER(c_uint32),), byref(waiting))
        return packets

    def close(self) -> None:
        if self._started:
            self._started = False
            try:
                _call(self._client, CLIENT_STOP)
            except OSError as error:  # a device that is gone refuses its stop: said, and the rest is still released
                sys.stderr.write(f"baxy_mind_renew_voice: loopback stop: {error!r}\n")
                sys.stderr.flush()
        for pointer in (self._capture, self._client, self._device):
            _release(pointer)
        self._device, self._client, self._capture = c_void_p(), c_void_p(), c_void_p()
        if self._mix:
            ctypes.windll.ole32.CoTaskMemFree(self._mix)
            self._mix = POINTER(WAVEFORMATEX)()


class _WasapiDevices:
    """The MMDevice enumerator, made on the reader's thread in its multithreaded apartment, where every call stays."""

    def __init__(self) -> None:
        ctypes.oledll.ole32.CoInitializeEx(None, COINIT_MULTITHREADED)
        self._enumerator = c_void_p()
        try:
            ctypes.oledll.ole32.CoCreateInstance(byref(GUID.of(CLSID_MMDEVICE_ENUMERATOR)), None, CLSCTX_ALL,
                                                 byref(GUID.of(IID_IMMDEVICE_ENUMERATOR)), byref(self._enumerator))
        except BaseException:
            self.close()
            raise

    def default_id(self) -> str:
        device = c_void_p()
        try:
            _call(self._enumerator, ENUM_GET_DEFAULT, (ctypes.c_int, ctypes.c_int, POINTER(c_void_p)), E_RENDER,
                  E_CONSOLE, byref(device))
            return _endpoint_id(device)
        finally:
            _release(device)

    def open(self) -> _WasapiCapture:
        return _WasapiCapture(self._enumerator)

    def close(self) -> None:
        _release(self._enumerator)
        self._enumerator = c_void_p()
        ctypes.windll.ole32.CoUninitialize()


class WasapiLoopback:
    """Reads the loopback of the default output on its own thread and hands each packet to ``heard`` as float32
    frames × channels, with the device's rate. ``name`` is the endpoint's id (IMMDevice::GetId), not the name Windows
    shows. When the default output changes, the reader moves to the new one and tells ``switched`` its id before its
    first packet. While no output opens (none at all, one still connecting, a stream broken under it) ``failed`` is
    true, a line on stderr says so once, and the default is tried again every FOLLOW_S until one opens. ``devices`` makes the MMDevice layer on the reader's thread (a fake one in tests)."""

    def __init__(self, heard: Callable[[np.ndarray, int], None], switched: Callable[[str], None] = lambda _name: None,
                 *, devices: Callable[[], Devices] = _WasapiDevices) -> None:
        self._heard = heard
        self._switched = switched
        self._devices = devices
        self._stop = threading.Event()
        self._ready = threading.Event()
        self._failure: BaseException | None = None
        self.rate = 0
        self.channels = 0
        self.name = ""
        self._thread = threading.Thread(target=self._run, name="baxy-loopback", daemon=True)
        self._thread.start()
        self._ready.wait(10.0)
        if self._failure is not None or not self._ready.is_set():
            self._stop.set()
            self._thread.join(2.0)
            raise self._failure or OSError("the loopback did not open in 10 s")

    def _open(self, devices: Devices) -> Capture:
        capture = devices.open()
        self.name, self.rate, self.channels = capture.name, capture.rate, capture.channels
        return capture

    def _run(self) -> None:
        devices: Devices | None = None
        try:
            devices = self._devices()
            capture: Capture | None = self._open(devices)
        except BaseException as error:  # noqa: BLE001 - told to the opener, which says why the echo stays off
            self._failure = error
            self._ready.set()
            if devices is not None:
                devices.close()
            return
        self._ready.set()
        try:
            asked = opened = time.monotonic()
            while True:
                if self._stop.wait(POLL_S):
                    break
                if capture is None:
                    # Blind review of AEC-SIGUE: no output opens right now (one still connecting, none at all, a
                    # driver that reset). The reference is silence and ``failed`` says so; the default is tried again
                    # every FOLLOW_S and the reader comes back by itself.
                    if time.monotonic() - asked < FOLLOW_S:
                        continue
                    asked = time.monotonic()
                    try:
                        capture = self._open(devices)
                    except OSError as error:
                        self._down(error)
                        continue
                    opened = time.monotonic()
                    self._failure = None
                    self._switched(capture.name)
                    sys.stderr.write(f"baxy_mind_renew_voice: echo cancellation follows: {capture.name}\n")
                    sys.stderr.flush()
                    continue
                try:
                    packets = capture.read()
                except OSError as error:
                    # The stream broke: headphones unplugged (Windows has another default by now), or the same
                    # output's stream invalidated (its format changed, the driver reset). Reopened at once if it had
                    # been reading for FOLLOW_S; one that breaks sooner waits FOLLOW_S like any retry, or an output
                    # whose stream fails at the first read is opened and closed every POLL_S (review point 9).
                    capture.close()
                    now = time.monotonic()
                    capture, asked = None, (0.0 if now - opened >= FOLLOW_S else now)
                    self._down(error)
                    continue
                for audio in packets:
                    self._heard(audio, capture.rate)
                if time.monotonic() - asked >= FOLLOW_S:
                    asked = time.monotonic()
                    try:
                        current = devices.default_id()
                    except OSError:
                        current = capture.name      # no default for a moment: the stream says when it breaks
                    if current != capture.name:
                        capture.close()
                        capture, asked = None, 0.0  # opened on the next poll; not closed twice if it does not
        except Exception as error:  # noqa: BLE001 - ``heard`` failed: a fault of ours, not of the device
            self._lost(error)
        finally:
            if capture is not None:
                capture.close()
            devices.close()

    def _down(self, error: BaseException) -> None:
        """The cancellation is off until an output opens again: said once, not at every retry."""
        if self._failure is None:
            self._lost(error)

    def _lost(self, error: BaseException) -> None:
        """RVT6 E2: a running reader ended by itself; its failure stayed where nobody read it and the status said the
        echo cancellation went on. From here ``failed`` is true and the canceller's reference is silence."""
        self._failure = error
        sys.stderr.write(f"baxy_mind_renew_voice: echo cancellation lost: {error!r}\n")
        sys.stderr.flush()

    @property
    def failed(self) -> bool:
        """Whether what the reader hands is not what the PC plays now: no output opened yet, or the reader ended."""
        return self._failure is not None and not self._stop.is_set()

    def close(self) -> None:
        self._stop.set()
        self._thread.join(2.0)


