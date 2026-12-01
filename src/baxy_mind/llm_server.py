"""The local model server: one llama-server process owned by the mind, one slot for the conversation (and, where it fits, one
for the questions apart: ANSW2, slots()), its prompt prefix kept in cache and on disk."""
from __future__ import annotations

import hashlib
import http.client
import json
import math
import os
import re
import secrets
import select
import socket
import statistics
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.request
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Callable

from . import alternation
from . import call_format as formats
from . import gguf_shape
from .gguf_shape import GgufShape
from .memory import (card_room_mb, free_memory_mb, gpu_dedicated_mb, gpu_shared_mb, installed_memory_mb, page_faults,
                     read_bytes)


# Uso 95 (F9, uso real 2026-11-04 12:06): how ggml says, in the server's log, that a buffer could not be reserved. The
# shape of the process's error only, never anything the person said. «failed/unable to allocate <buffer type> buffer»
# names the memory (ggml-alloc.c alloc_tensor_range and ggml_gallocr_reserve_n, ggml-backend.cpp
# ggml_backend_buft_alloc_buffer, llama-model.cpp «unable to allocate %s buffer»): a host type (CPU, CPU_Mapped,
# CPU_REPACK, CUDA_Host, Vulkan_Host) is the PC's RAM, any other (CUDA0, Vulkan0, ROCm0) the graphics card's.
_BUFFER_NAMED = re.compile(r"(?:failed|unable) to allocate (\S+) buffer")
_RAM_SHAPES = ("ggml_backend_cpu_buffer_type_alloc_buffer: failed to allocate",)
_VRAM_SHAPES = ("cudaMalloc failed: out of memory", "CUDA error: out of memory",
                "ggml_vulkan: Device memory allocation of size", "ErrorOutOfDeviceMemory")
# The assert that follows a buffer ggml could not reserve (ggml-backend.cpp, GGML_ASSERT(buffer) at b11609).
_ANY_MEMORY_SHAPES = ("GGML_ASSERT(buffer) failed",)
_BUFFER_SIZE = re.compile(r"(?:failed to allocate (?:\S+ )?buffer of size|Device memory allocation of size) (\d+)")
_LOG_TAIL_BYTES = 64 * 1024


def memory_failure(log: str) -> str | None:
    """The startup cause a server's log gives when it ran out of memory (MindStartupFailure.Causes): «ram_insuficiente»,
    «vram_insuficiente», «memoria_insuficiente» when it does not say which (or says both), or None."""
    kinds = {"ram" if name.startswith("CPU") or name.endswith("_Host") else "vram"
             for name in _BUFFER_NAMED.findall(log)}
    kinds |= {"ram"} if any(shape in log for shape in _RAM_SHAPES) else set()
    kinds |= {"vram"} if any(shape in log for shape in _VRAM_SHAPES) else set()
    if kinds == {"ram"}:
        return "ram_insuficiente"
    if kinds == {"vram"}:
        return "vram_insuficiente"
    return "memoria_insuficiente" if kinds or any(shape in log for shape in _ANY_MEMORY_SHAPES) else None


def buffer_size_mb(log: str) -> int | None:
    """uso-116 (N23): how big the buffer that did not fit was, the largest a server's log names as not reserved, or None."""
    sizes = [int(size) for size in _BUFFER_SIZE.findall(log)]
    return round(max(sizes) / (1024 * 1024)) if sizes else None


def model_file_failure(log: str) -> str | None:
    """The startup cause a server's log gives when it could not open or read the model's file (gguf.cpp at b11609)."""
    if "failed to open GGUF file" in log:
        return "modelo_ausente"
    return "modelo_danado" if "E gguf_init_from_reader:" in log else None


class _StreamBroken(Exception):
    """A streamed chat ended with an error after its first token, or its stream could not be read."""


class Yielded(Exception):
    """A read ahead (prefill) ended because a request was waiting (LlmServer.yields)."""


class ReadTooSlow(TimeoutError):
    """N9 (L5): the server will not read the prefix in time: at what pace it was reading (tokens per second) and what the
    whole prefix would take at that pace (seconds)."""

    def __init__(self, tokens_per_s: int, need_s: float) -> None:
        super().__init__(f"the prompt is being read at {tokens_per_s} tokens/s and would take {need_s} s")
        self.tokens_per_s, self.need_s = tokens_per_s, need_s


class _Advance:
    """Whether the server still advances through a prompt it streams (LlmServer.read_prefix, LlmServer.chat): each larger
    ``processed`` of its prompt progress, and any chunk after the prompt (what it writes), is an advance, told to
    ``on_moved``. ``stall`` seconds with none, or ``ceiling`` seconds in all, end the read (TimeoutError). N9 (L5): a
    ``paced`` read (the prefix's, LlmServer.read_prefix) whose cost will not fit the ceiling ends once PREFIX_PACE_TOKENS
    were read, instead of at the ceiling: the same outcome, said as what it is (ReadTooSlow). The cost is the server's own
    (time_ms and cache, server-context.cpp:2198-2201 at b11609), and not a mean: each token costs more the more were read
    (_read_cost). A stall whose read fits the ceiling is not slowness (a GPU's driver that hung reads nothing more at any
    pace): it stays a plain TimeoutError, which is relaunched. A turn's request (LlmServer.chat) is not paced: its cost was
    measured only for the prefix (INT2), so it ends as it did, at the stall or the ceiling.

    ARR6 (VIVO56, 2026-11-29): a server's first batch is also where it does what it does once, and on a cold disk that is
    slow: on the 1650 the model took 2 min 55 s to load from its hard disk and the first 2,048 tokens did not come in the
    120 s that followed (warm, 23 s), so a start that was working was taken for a hung one and relaunched («dejó de
    avanzar»). With ``work``, the server's own count of page faults (memory.page_faults), a window that ends with no
    progress but with WORK_PAGES or more pages touched since the last advance is not a stall: the server read the disk or
    loaded code in it, and it has the window again (``on_worked`` is told, the App's window starts again). A hung server
    touches none (a driver that hung reads nothing more), so it still ends at the stall: at the latest one window later
    than without ``work``, when it worked in the window before it hung. No more than WORK_WINDOWS such windows in a row
    (one that faults without end, a PC short of RAM reading the same pages again, is no read); the ceiling is the same.
    Each window that ended with no progress is kept in ``windows`` (seconds into the read, pages touched or None, whether
    it was taken as work), for the trace whether the read ends or not."""

    def __init__(self, stall: float, ceiling: float, on_progress: Callable[[int, int], None] | None,
                 on_moved: Callable[[], None] | None = None, *, paced: bool = True,
                 work: Callable[[], int | None] | None = None, on_worked: Callable[[], None] | None = None) -> None:
        now = time.monotonic()
        self.started = self.moved = now
        self.stall, self.ceiling, self.on_progress, self.on_moved = stall, ceiling, on_progress, on_moved
        self.paced = paced
        self.work, self.on_worked = work, on_worked
        self.pages = work() if work is not None else None  # the server's page faults at the last advance
        self.worked = 0  # the windows that ended with no progress but with the server working (ARR6)
        self.in_a_row = 0  # of them, since the last progress
        self.windows: list[tuple[float, int | None, bool]] = []
        self.processed = -1
        self.tokens_per_s: int | None = None
        self.need_s: float | None = None
        self.seconds_left: int | None = None
        self.mark = (0, 0)  # the tokens read and the server's ms at the last stretch's end
        self.stretches: list[tuple[float, float]] = []  # each stretch's middle (tokens in the slot) and its ms per token

    def _pace(self, progress: dict[str, Any], processed: int, total: int) -> None:
        cache = int(progress.get("cache") or 0)
        read, spent_ms = processed - cache, int(progress.get("time_ms") or 0)
        if read <= 0 or spent_ms <= 0:
            return
        self.tokens_per_s = round(read * 1000 / spent_ms)
        if read - self.mark[0] >= PREFIX_STRETCH_TOKENS and spent_ms > self.mark[1]:
            self.stretches.append((cache + (read + self.mark[0]) / 2, (spent_ms - self.mark[1]) / (read - self.mark[0])))
            self.mark = (read, spent_ms)
        base, growth = _read_cost(self.stretches, spent_ms / read)

        def seconds(start: int) -> float:
            return (base * (total - start) + growth * (total * total - start * start) / 2) / 1000

        self.need_s = seconds(cache)
        if len(self.stretches) >= PREFIX_TOLD_STRETCHES:
            told_base, told_growth = _told_cost(self.stretches, spent_ms / read)
            self.seconds_left = round((told_base * (total - processed)
                                       + told_growth * (total * total - processed * processed) / 2) / 1000)
        else:
            self.seconds_left = None
        if read >= PREFIX_PACE_TOKENS and self.need_s > self.ceiling:
            raise ReadTooSlow(self.tokens_per_s, self.need_s)

    def _working(self, now: float) -> bool:
        """ARR6: whether the server touched WORK_PAGES or more pages since the last advance (or the last window it worked
        in), and fewer than WORK_WINDOWS windows in a row were taken as work; the count read now is the next window's
        start. Kept in ``windows``."""
        pages, self.pages = self.pages, self.work() if self.work is not None else None
        touched = None if pages is None or self.pages is None else (self.pages - pages) % 2 ** 32
        working = touched is not None and touched >= WORK_PAGES and self.in_a_row < WORK_WINDOWS
        self.windows.append((round(now - self.started, 1), touched, working))
        return working

    def __call__(self, chunk: dict[str, Any] | None) -> None:
        now = time.monotonic()
        progress = chunk.get("prompt_progress") if chunk is not None else None
        moved = chunk is not None and not isinstance(progress, dict)
        if isinstance(progress, dict):
            processed = int(progress.get("processed") or 0)
            if processed > self.processed:
                self.processed, moved = processed, True
                total = int(progress.get("total") or 0)
                if self.paced:
                    self._pace(progress, processed, total)
                if self.on_progress is not None:
                    self.on_progress(processed, total)
        if moved:
            self.moved = now
            self.in_a_row = 0
            if self.work is not None:
                self.pages = self.work()
            if self.on_moved is not None:
                self.on_moved()
        elif self.work is not None and now - self.moved > self.stall and self._working(now):
            self.moved = now
            self.worked += 1
            self.in_a_row += 1
            if self.on_worked is not None:
                self.on_worked()
        over = now - self.started > self.ceiling
        if over or now - self.moved > self.stall:
            if self.tokens_per_s is not None and self.need_s is not None and (over or self.need_s > self.ceiling):
                raise ReadTooSlow(self.tokens_per_s, self.need_s)
            if now - self.moved > self.stall:
                raise TimeoutError(f"the server read nothing more of the prompt in {self.stall:.0f} s")
            raise TimeoutError(f"the prompt was not read in {self.ceiling:.0f} s")


# ARR6: the page faults that say a server with no progress in a window still worked in it (_Advance, ``work``): one MiB of
# 4 KiB pages. An idle llama-server faults none in 30 s (the 8282's on the 1650, 2026-11-29); a cold read faults that many
# in well under a second.
WORK_PAGES = 256
# ARR6: the windows in a row a read may have with work and no progress (_Advance): four of PREFIX_STALL_S, 8 to 10 min with the
# pings. The 1650 read its 2.7 GB model from its hard disk in 2 min 55 s (VIVO56): what a first batch reads cold of it, of
# the projector and of the server's 1.2 GB of libraries, at that pace, fits in them.
WORK_WINDOWS = 4
# ARR7: the bytes a loading server must read in a window for it to be loading (LlmServer._wait_health), besides WORK_PAGES
# pages: one MiB. The 1650 read its 2.7 GB model and projector at 5 to 30 MB a second (ARR6's p5l, 8 loops of CPU beside
# it); a hung server reads nothing.
LOAD_READ_BYTES = 1 << 20


# FIXW12 (RVW12 I-2): the cause of a load still working at its ceiling on a card that does not hold the profile whole
# (startup_failure; MindStartupFailure.LoadStillWorking in the App, causes.ts in the view).
LOAD_STILL_WORKING = "carga_lenta"


class LoadTooSlow(RuntimeError):
    """ARR7: the server was still loading its model, reading its disk or touching pages, at LlmServer.LOAD_CEILING_S. No
    hang, and no cause the App could say truly: «lectura_lenta» is a prefix read too slow and never tried again, and the
    next load may well come from Windows' file cache (startup_failure gives it no cause: the App says the attempt did not
    start and tries again, as it did at the 600 s before ARR7). On a card that does not hold the profile whole it has
    one, LOAD_STILL_WORKING (FIXW12), for the App to keep what the card found."""


# N9 (L5): the tokens read before a read's cost may end it, three of its batches (2,048 tokens by default, _Advance), and the
# least a stretch of the read needs to tell its cost by: the server's batches can end early (at a checkpoint).
PREFIX_PACE_TOKENS = 6144
PREFIX_STRETCH_TOKENS = 512
# VUL1 (2026-11-09): the stretches a read needs before the person is told what is left of it (seconds_left). The first
# one carries what the server does once (on an RX 7600 on Vulkan the first 1,024 tokens took ~9 s and the rest went at
# ~1,100 tokens/s: the window said «quedan unos 7 min» of a read that took 63 s, INFORME_AMD3.md §4). With two, that
# one still is half of the estimate (_read_cost's medians are then means); with three, the median leaves it out: a
# median of n values holds up to (n - 1) // 2 wrong ones (Rousseeuw & Leroy, «Robust Regression and Outlier
# Detection», 1987, ch. 1, breakdown point). ReadTooSlow does not wait for them: it has its own count of tokens.
PREFIX_TOLD_STRETCHES = 3


def _read_cost(stretches: list[tuple[float, float]], mean: float) -> tuple[float, float]:
    """What a token of the prompt costs (ms): ``base`` + ``growth`` × the tokens in the slot, from the read's stretches;
    ``mean`` alone with fewer than two. Measured with the prefix's 45,261 tokens, this GGUF, the product's arguments
    (the notebook, 2026-11-06), ms per token by 2,048-token batch: the CPU (Ryzen 7 5800H) 17, 21,
    27, 35, 55, 66, and 232 at 45,000 tokens, ~105 min in all where its first batches say 13; the integrated Radeon on
    Vulkan 20, 57, 124; the RTX 3060 0.41 to 0.70, 25 s in all. The attention of each token reads the whole cache
    (flash attention over its f16 copy: llm_server's KV notes). Theil-Sen (the median of the slopes of every pair, then of
    the bases: Sen 1968), so that a batch another program held for minutes is one outlier and not the curve."""
    if len(stretches) < 2:
        return mean, 0.0
    slopes = [(cost - earlier) / (middle - before)
              for index, (before, earlier) in enumerate(stretches) for middle, cost in stretches[index + 1:]]
    growth = max(0.0, statistics.median(slopes))
    return statistics.median(cost - growth * middle for middle, cost in stretches), growth


# ARR2 (P6, 2026-11-21): the least a token's cost grows with each token already in the slot, as a share of its base: the
# RTX 3060's, the flattest curve measured with this GGUF (0.41 to 0.70 ms a token over the prefix's 45,000 tokens,
# _read_cost; fitted on its 22 batches, tests/test_arranque_sin_gpu.RTX: 1.6e-5). The GTX 1650's grows 3.8e-5 (the
# restart of VIVR1, 5.1 to 9.4 ms over 25,308 tokens) and a processor's far more. Every token's attention reads the
# whole cache: no read is flat, though its first batches may look so (the 1650's cold start: 12.2, 12.1, 12.2 s).
TOLD_GROWTH_FLOOR = 1.6e-5


def _told_cost(stretches: list[tuple[float, float]], mean: float) -> tuple[float, float]:
    """ARR2 (P6): the cost the person is told what is left by (seconds_left), from _read_cost's curve with two changes
    that only make it closer to the end it promises. The first stretch is left out once three others say the curve: it
    carries what the server does once (PREFIX_TOLD_STRETCHES), and on the GTX 1650's cold start it took 94 s where the
    next took 12: two of the three slopes against it were negative, the growth came out 0, and «quedan unos 2 min» was
    said with 163 s left (INFORME_ARR1.md §5). And the growth is never under TOLD_GROWTH_FLOOR of the base. What ends a
    slow read (need_s, ReadTooSlow) keeps _read_cost's own figures."""
    kept = stretches[1:] if len(stretches) > PREFIX_TOLD_STRETCHES else stretches
    base, growth = _read_cost(kept, mean)
    if growth >= base * TOLD_GROWTH_FLOOR:
        return base, growth
    growth = base * TOLD_GROWTH_FLOOR
    return statistics.median(cost - growth * middle for middle, cost in kept) if len(kept) >= 2 else base, growth


def _closes_thought(content: str, end: str | None) -> bool:
    """MODX2: whether a reply begins with the mark that closes this model's thought (LlmServer.thought_end)."""
    return bool(end) and content.lstrip().startswith(str(end))


def _past_thought(content: str, end: str | None) -> str:
    """The reply past that mark when it begins with it (_closes_thought); else the reply as it came."""
    return content.lstrip()[len(end):].lstrip() if end and _closes_thought(content, end) else content


def _may_close_thought(content: str, end: str | None) -> bool:
    """While a reply streams, whether what it wrote so far is still only the beginning of that mark."""
    begun = content.lstrip()
    return bool(end) and len(begun) < len(str(end)) and str(end).startswith(begun)


def _tell(on_text: Callable[[str | None, bool], bool], text: str | None, done: bool) -> bool:
    """What the model has written so far to the voice's look-ahead, which never fails the answer."""
    try:
        return bool(on_text(text, done))
    except Exception:  # noqa: BLE001 - a failing look-ahead is dropped
        return True


class LlmServer:
    # One slot (slot 0): every request (the person's turns and the heartbeat, which keeps the same tools and a system
    # text of its own) starts from the same cached tools. A second slot only served the composition and the forced arguments,
    # which the native loop no longer makes; it cost 950 MiB of VRAM (measured on the notebook, 2026-10-15). On a shared
    # remote server of several slots (measurement), the mind's one slot is BAXY_MIND_SLOT's (``slot``).

    # Review 2026-10-22: the App ends a turn's request at 30 s (MindSidecarClient.TurnRequestTimeout), and the mind waited
    # up to 120 s for a chat, 30 s for a fill and 10 s for a name, answering after the App had given up. Every call of
    # one request shares this budget (``deadline``, set per request by __main__; None for the warm-up and
    # session.load); spent, the request ends with an error, and the closed connection frees the slot.
    # Uso-124 (RX 7600 on Vulkan, ~100 tokens/s, 2026-11-05): a web.fetch's 2,850 tokens take ~29 s to read, and the turn
    # ended with nothing said while the server was still reading it. The budget is now what a request may go without the
    # server advancing: each advance gives it these seconds again (_advance), up to a ceiling in all (ceiling_s). A chat
    # that streams hears the server's own progress (return_progress, _Advance); one that cannot stream, because its token
    # probabilities are read (chat), looks at /slots (_answer). A hung server advances in neither: it fails as it did.
    # Revisión PCR1 (A2): the ceiling was 120 s, ~4,900 tokens at 50 tokens/s, and the RX 7600's first decision of a turn
    # read 7,369 tokens past its cache (147 s at that speed). It is now what this server may have to read, at the slowest
    # its window lets it go on (ceiling_s); REQUEST_CEILING_S only until the warm-up says what the server keeps (kept).
    # Both count from when the request arrived (__main__), as the App's own window and ceiling count from when it sent it.
    # A model behind an API takes longer than one second (ExternalModel); the App waits 6 s more (TurnRequestTimeout).
    # The ceiling is never shorter than that window (int-staging-1): a model on this PC behind the translator keeps its 294 s.
    REQUEST_SECONDS = float(os.environ.get("BAXY_MIND_TURN_SECONDS") or 30.0) - 6.0
    REQUEST_CEILING_S = max(120.0, REQUEST_SECONDS)
    # The longest ceiling the App takes from catalog.ready (MindSidecarClient.StartupCeiling, 45 min), less the margin
    # its own has over this one (TurnCeilingMargin, 6 s): past it the App keeps its own and gives up first.
    REQUEST_MOST_S = 45 * 60.0 - 6.0
    # What a request's answer may take past its read: DECISION_TOKENS (768, mind.py) at 13.5 tokens/s, the slowest
    # decode measured here (the output matrix in RAM on Vulkan, VULKAN_CONTEXT's note).
    ANSWER_S = 60.0
    # How often a chat that does not stream looks at /slots, and how long it waits for its answer: a decision that takes
    # less never asks. b11609 answers it while it decodes (below, _look).
    SLOTS_EVERY_S = 2.0
    SLOTS_LOOK_S = 1.0
    # A written answer advances at every token: the App is told at most this often.
    ADVANCE_TOLD_EVERY_S = 1.0
    # Uso real 2026-11-03 (F4): a turn's decision got an HTTP 500 from llama-server after 2.6 s and the turn ended with
    # nothing said; the same request 10 s later was answered. A 5xx is the server's own failure, not the request's (RFC
    # 9110 §15.6), and asking the model again has no effect on the PC, so it is asked again once, after a pause that
    # doubles per try (exponential backoff: Google Cloud «Retry strategy»; AWS Builders' Library «Timeouts, retries, and
    # backoff with jitter»), within the request's budget. Only at this one layer (the same sources: retries stacked at
    # several layers multiply); the mind's answer after it (Mind._next) is a different request, words only. One client
    # and one slot: no jitter, which spreads many clients.
    SERVER_ERROR_RETRIES = 1
    SERVER_ERROR_PAUSE_S = 0.5
    # MODX2: until Mind.warm reads the template (alternate, thought_end in __init__): neither joined nor taken off.
    alternate = False
    thought_end: str | None = None
    # Uso 84 (AMD RX 7600 on Vulkan, 2026-11-04): a cold start read its 45,240-token prefix at 298 tok/s in 167.5 s,
    # against a fixed 600 s here and 180 s in the App's conductor; a slower GPU (an integrated one) or a longer prefix
    # would have been taken for a failed start. The warm-up is waited for while the server advances through the prompt
    # (read_prefix), as it says itself: llama-server streams its progress per batch of the prompt it decodes
    # (return_progress, tools/server/README.md and server-context.cpp:3823 and 4313 at b11609; 2,048 tokens per batch
    # by default). It fails when no progress comes for PREFIX_STALL_S (one batch at ~17 tok/s, a sixth of what the AMD
    # GPU reads), or past PREFIX_CEILING_S in all (the prefix at ~25 tok/s), the safety ceiling.
    PREFIX_STALL_S = 120.0
    PREFIX_CEILING_S = 1800.0
    # ARR7 (VIVO55 at 738 s, ARR6's p5l at 662 s, the 1650 cold): the model's load had 600 s fixed from the server's launch
    # (_wait_health) and from the catalog.configure (__main__'s wait_ready), and nothing was looked at: a server still
    # reading its model was cut with «dejó de avanzar». A load is still cut no earlier (LOAD_STALL_FROM_S); past it, once
    # the server it launched read nothing (LOAD_READ_BYTES) and touched no pages (WORK_PAGES) in the last LOAD_WINDOW_S,
    # and at LOAD_CEILING_S in all. The window is the prefix's, so a server that hangs is cut at most one window after: a
    # wait with neither that is longer (p5l's 147 s, blocked in the driver at 194-341 s) and falls past LOAD_STALL_FROM_S
    # is still cut, as all of it was before. The ceiling, with the prefix's and the 59 s p5l took to launch the server
    # (8 loops of CPU beside it), fits the App's whole start (MindSidecarClient.StartupCeiling, 45 min) with a minute left.
    LOAD_STALL_FROM_S = 600.0
    LOAD_WINDOW_S = PREFIX_STALL_S
    LOAD_CEILING_S = 780.0

    def __init__(self, gguf: str, server: str, gpu_layers: str = "99", context: int | None = None,
                 extra_args: list[str] | None = None, log_name: str = "llama-server.log",
                 kv: tuple[str, str] | None = None, backend: str = "cuda") -> None:
        self.took_s: float | None = None  # how long the last chat took (chat)
        self.gguf = gguf
        # The KV cache's types (K, V): BAXY_RENEW_KV when not given (kv_types), by default q8_0 and q8_0, and the flash
        # attention that goes with them (flash_attention). ``backend`` is the folder's (declared_backend). On CUDA the
        # cells are those of the output matrix in RAM (OUTPUT_ON_CPU) unless BAXY_RENEW_OUTPUT_CPU=0; VELX1: start keeps it
        # on a card with room for it (_output_to_card), unless BAXY_RENEW_OUTPUT_CPU=1. On Vulkan it stays on the GPU.
        self.kv = kv or kv_types(os.environ.get("BAXY_RENEW_KV", ""))
        self.flash = flash_attention(backend, self.kv)
        self.backend = backend
        self.output_cpu = os.environ.get("BAXY_RENEW_OUTPUT_CPU", "").strip() != "0" if backend == "cuda" else False
        self.extra_args = list(extra_args or [])
        self.log_name = log_name
        self.server = server
        self.gpu_layers = gpu_layers
        # MOD5: what the model's own header says of its memory (card_mib) and its context; None when it cannot be read
        # (a test's name, a remote server's model): the factory's lines, as before.
        self.shape = None if _remote_port() else gguf_shape.read(gguf)
        # MODX2: what the model file declares of itself (its architecture, size, sampling), for its card (model_card.py);
        # read from the file wherever it is (a bench's remote server names the copy it serves), empty with none.
        self.declared = gguf_shape.declared(gguf)
        # The cells that fit the backend's budget with this cache (default_context) when not given; MOD5: never past the
        # model's own context (its GGUF's <arch>.context_length), the most it was trained to read.
        self.context = context or default_context(backend, self.kv, self.output_cpu)
        native = self.shape.context_length if self.shape is not None else 0
        if context is None and 0 < native < self.context:
            self.context = native
        # VRAM4: with no context given, the cells are the mind's to choose, and start fits them to the VRAM free then
        # (fit_card), on the one configuration its line was measured for: CUDA, the default cache, the output matrix in
        # RAM and every layer asked for. ``card_short`` is what start found when the server does not fit whole.
        # VRAM5 (AUD1 F1): and on Vulkan, with the output matrix on the GPU, its own line (card_mib). F4: a context the
        # person gave (Settings → Model, BAXY_RENEW_CTX) is checked the same way (_checks_card), but its cells are theirs:
        # they never change; a start that does not hold them whole says so (card_short) instead of spilling in silence.
        self._checks_card = (self.kv == ("q8_0", "q8_0") and gpu_layers.strip() == "99"
                             and ((backend == "cuda" and self.output_cpu) or (backend == "vulkan" and not self.output_cpu)))
        self._fits_card = context is None and self._checks_card
        self.card_short: dict[str, int | bool] | None = None
        # VRAM4B: what start found when the person never chose a tool profile and the card holds a smaller ready-made
        # one whole, not the factory's (the App takes that one for this run, ToolProfile.FitCard); and whether start
        # launched no server at all, because not even the fewest cells fit the card's free memory (startup_failure).
        self.card_fit: dict[str, int] | None = None
        self.card_refused = False
        # VRAM4D (REV18 R18-2): the card's whole memory as start read it, and whether it is short (card_short): only a
        # short card keeps the profile a start took for it (the App's ToolProfile.FitCard). None when not read.
        self.card_memory: dict[str, int | bool] | None = None
        # VELX2: the card's memory no process held when start read it, MiB (_card_room); None when not read.
        self.card_room: int | None = None
        self._closing = False  # VELX2: close() ran: no start again after it (_wait_health)
        # The most history a cut may leave for the model to read again in one decision (Mind._fits): what this cache
        # reads in time on this backend (reread_tokens).
        self.reread_tokens = reread_tokens(backend, self.kv)
        # PLAN_GENERAL A5: a pinned port lets the click's vision stage (BAXY_VISION_ENDPOINT) reach this same server.
        # Measurement only (ft-c3, 2026-10-29): BAXY_MIND_LLAMA_REMOTE=<port> uses a llama-server another machine runs,
        # reached on this loopback port (an ssh -L tunnel), started with this class's same arguments; nothing is launched.
        self.remote = _remote_port()
        # PRV1 (PRIV-04): the key this server asks of every request (server_key), and each of the mind's carries it.
        self.key = server_key()
        # Encargo 11 (measurement only): BAXY_MIND_SLOT=<n> is the slot this mind takes on that shared remote server,
        # so several minds share one server of several slots (-np); 0 when unset, the one slot of the mind's own server.
        self.slot = _mind_slot(self.remote)
        # ANSW2: the slots the server says it has (/props total_slots), read at the first question apart (_apart_slot).
        self._apart_slots: int | None = None
        # ANSW2 (RVANSW2 B1): whether the last start asked for the second slot (_apart_fits).
        self.apart = False
        self.port = self.remote or _pinned_port() or _free_port()
        # MOD3: how this model writes a call (call_format.py), read from its template by Mind.warm; until then the one
        # the mind was written with. None for a template it cannot be read from: what needs it is off (fill_call).
        self.call_format: formats.CallFormat | None = formats.CALIBRATED
        # MOD3: whether a call written as text is read by its form too (Mind.text_calls_by_form), or only by the marks
        # of the opening, as for Qwen3.5.
        self.text_calls_by_form = False
        # MODX2: whether this model's template wants the person's and the model's messages to alternate (alternation.py),
        # read from it by Mind.warm; then every conversation sent is joined as it wants (_alternated).
        self.alternate = False
        # MODX2: the mark that closes this model's thought (call_format.thought_end), read from its template by Mind.warm;
        # a reply that begins with it closes an empty thought, and the reply is what follows it (_after_thought).
        self.thought_end: str | None = None
        self._process: subprocess.Popen | None = None
        self._placement: list[str] = []  # where this run's server keeps the projector (projector_placement)
        self._ready = threading.Event()
        self._failure: str | None = None
        self._load_slow = False  # ARR7: the load met its ceiling while it still worked (LoadTooSlow)
        self._load_worked = 0  # ARR7: the windows of the load the server worked in so far (wait_ready tells the App)
        self.load_windows: list[tuple[float, int | None, int | None, bool]] = []  # ARR7: from LOAD_STALL_FROM_S on
        self.load_s: float | None = None  # ARR7: from the server's launch to its /health 200, or to the load's end
        self._deadline: float | None = None
        self._ceiling: float | None = None
        # The tokens of the prompt prefix the warm-up left in the server's cache (Mind.warm); 0 until it says.
        self.kept = 0
        # Told at each advance of the request under way (set by __main__, the App's window starts again), which lasts
        # while they come: a person's turn. None otherwise: anything else keeps its fixed budget.
        self.advanced: Callable[[], None] | None = None
        self._told = 0.0
        # Where the server writes a slot's state (--slot-save-path): the prompt prefix kept between starts (V1) and the
        # state a vision question sets aside (BAXY_VISION_SLOT_DIR, the same folder).
        self.slot_dir = _slot_dir()
        self._settings: list[str] = []  # the server's arguments but its address, set by start (part of the prefix key)
        # VELX1: and the same with the output matrix where its line puts it, set by start too: the prefix's key.
        self._keyed_settings: list[str] | None = None
        self.output_on_card = False  # VELX1: whether start kept the output matrix on the card (_output_to_card)
        # Al máximo, palancas 2 y 5 (early.py): the text the last prefill left in the slot, while no other call of this
        # mind has used the slot since; None otherwise. A prefill of that same text is not sent again: with the slot
        # already holding all of it, a hybrid model must go back to a checkpoint to read its last token again.
        self.resident: str | None = None
        # Whether a request waits for the mind (set by __main__): a read ahead gives way to it (prefill).
        self.yields: Callable[[], bool] = lambda: False
        # N9 (L5), told to the App (progress_facts): whether the processor computes, with no GPU the server can use
        # (computes_on_processor; None until known, and never asked when the prefix is restored: one process more at
        # every start for a start that takes a second), and the seconds left of the prefix being read (read_prefix).
        self.on_processor: bool | None = None
        self.prefix_left: int | None = None
        # ARR6: the windows of the last prefix read that ended with no progress but with the server working, and every window
        # that ended with no progress (seconds into the read, pages touched, taken as work), for the trace (read_prefix).
        self.prefix_worked = 0
        self.prefix_windows: list[tuple[float, int | None, bool]] = []

    @property
    def name(self) -> str:
        return Path(self.gguf).name

    @property
    def deadline(self) -> float | None:
        """When the request under way ends if the server does not advance, None with no budget."""
        return self._deadline

    @deadline.setter
    def deadline(self, value: float | None) -> None:
        # Set once per request (__main__), one window from its start: its ceiling counts from that start too.
        self._deadline = value
        self._ceiling = None if value is None else value - self.REQUEST_SECONDS + self.ceiling_s

    @property
    def ceiling_s(self) -> float:
        """The most a request may last while the server advances (revisión PCR1, A2): what the context leaves past the
        prefix the server keeps, read at the slowest the window lets a server go on (one batch, batch_size, every
        REQUEST_SECONDS: it tells its progress once a batch), one batch more for a read that does not start on a batch's
        edge, and its answer (ANSWER_S). So the ceiling never ends a read the window would let go on: it only ends one
        that advances without end. On the RX 7600 (61,440 cells, 45,361 kept, batches of 1,024) it is 468 s.
        Never past what the App takes from it (REQUEST_MOST_S, int-staging-1): a model behind an API, 84 s a window and
        a context of 200,000, came to ~8,100 s, the App kept its own 126 s, and the mind went on after it gave up."""
        if self.kept <= 0:
            return self.REQUEST_CEILING_S
        batches = math.ceil(max(self.context - self.kept, 0) / batch_size(self.backend)) + 1
        return min(self.REQUEST_SECONDS * batches + self.ANSWER_S, self.REQUEST_MOST_S)

    def _advance(self) -> None:
        """The server advanced: the request has its window again, within its ceiling, and the App is told."""
        now = time.monotonic()
        if self._deadline is not None and self._ceiling is not None:
            self._deadline = max(self._deadline, min(now + self.REQUEST_SECONDS, self._ceiling))
        if self.advanced is not None and now - self._told >= self.ADVANCE_TOLD_EVERY_S:
            self._told = now
            self.advanced()

    def new_window(self) -> None:
        """APP13: a question apart that found no answer in its window leaves the request none for the decision that reads
        what it held (VIVO16: the question took 24.2 s of 24 s). The window starts again, within the request's ceiling
        and the App told, as at an advance (_advance)."""
        self._advance()

    def _card_free(self) -> int | None:
        """The VRAM free for this server, MiB; None when the server does not say. VRAM4B: a test of this process alone
        may say it instead (CARD_FREE_TEST_VARIABLE), to walk a 4 GB card's start on a larger one."""
        said = os.environ.get(CARD_FREE_TEST_VARIABLE, "").strip()
        return int(said) if said.isdigit() else _free_vram_mib(self.server)

    def _card_total(self) -> int | None:
        """VRAM4D: the card's whole memory, MiB, from the same listing that said the free one (_card_free); None when
        it did not say. A test may say it instead (CARD_TOTAL_TEST_VARIABLE), with the free one, to walk a card of
        another size."""
        said = os.environ.get(CARD_TOTAL_TEST_VARIABLE, "").strip()
        return int(said) if said.isdigit() else _LISTED_TOTAL.get(self.server)

    def _card_integrated(self) -> bool:
        """VRAM5 (AUD1 F5): whether the device the start measured is integrated, so what it holds is the PC's RAM. A test
        may say it instead (CARD_INTEGRATED_TEST_VARIABLE), with the free memory."""
        said = os.environ.get(CARD_INTEGRATED_TEST_VARIABLE, "").strip()
        return said == "1" if said else device_integrated(self.server)

    def _card_room(self) -> int | None:
        """VELX2: the memory of the card the listing chose (chosen_device) that no process holds now, as Windows counts it
        (card_room_mb); None on an integrated GPU or when unread. A test that says the free memory says this too
        (CARD_ROOM_TEST_VARIABLE), or it is not known, as before VELX2."""
        said = os.environ.get(CARD_ROOM_TEST_VARIABLE, "").strip()
        if said.isdigit():
            return int(said)
        if os.environ.get(CARD_FREE_TEST_VARIABLE, "").strip():
            return None
        device = chosen_device(_LISTED_DEVICES.get(self.server, []))
        if device is None or device.integrated or not device.description:
            return None
        return card_room_mb(device.description)

    def _room_free(self, free: int | None, room: int | None) -> int | None:
        """VELX2: the free memory a start fits the cells and the profile to. What the listing says (CUDA's on Windows is the
        budget the OS gives that process less its own use: blind to what every other process holds, and on a GTX 1650 of
        4 GB 3,292 MiB where 3,900 are there) is never more than the card's memory no process holds (``room``), so a desktop
        on the same card counts. The factory's model keeps the listing's figure below that: its profile and cells on every
        card were chosen and measured with it (VRAM4B, VRAM4D), and they are its prefix. A model whose own header gives
        another estimate (MOD5, model_delta_mib) fits what the card has: on that GTX 1650, Llama-3.2-3B and Granite-4.2-3B
        were refused at 32,768 cells and ran alone in 3,777 and 3,589 MiB (C1650Y §20)."""
        if free is None or room is None:
            return free
        return room if model_delta_mib(CONTEXT, self.backend, self.shape) != 0 else min(free, room)

    def _held_on_card(self) -> int | None:
        """VELX2: the card's own memory this run's server holds, MiB (gpu_dedicated_mb); None when unread. A test says it
        here (CARD_HELD_TEST_VARIABLE)."""
        said = os.environ.get(CARD_HELD_TEST_VARIABLE, "").strip()
        if said.isdigit():
            return int(said)
        if self._process is None or os.environ.get(CARD_FREE_TEST_VARIABLE, "").strip():
            return None
        return gpu_dedicated_mb(self._process.pid)

    def _spilled(self) -> bool:
        """VELX2: whether the server, once up, holds on the card less than its estimate by more than CARD_SPILL_MIB: what
        NVIDIA's driver on Windows did not fit went to the PC's memory in silence («CUDA Sysmem Fallback Policy», see
        CARD_FIXED_MIB). Only on CUDA, where the estimate was measured against what Windows counts for the process, on a
        dedicated card whose memory start read (card_room) and with the projector off it. Told
        to the App the same way as a card short at start (card_short): a server that holds all of it on the card is not
        short, whatever the estimate said before it ran; one that does not is, with what it holds."""
        if (self.backend != "cuda" or self.remote or not self._checks_card or self.card_room is None
                or "--mmproj-offload" in self._placement):
            return False
        held = self._held_on_card()
        if held is None:
            return False
        need = card_mib(self.context, self.backend, self.shape) + (output_mib(self.shape) if self.output_on_card else 0)
        if held >= need - CARD_SPILL_MIB:
            self.card_short = None
            return False
        # What this run needs, with the output matrix where it is now: a start again with it in RAM is told its own figure.
        self.card_short = {**(self.card_short or {}), "freeMb": self.card_room, "needMb": need + CARD_MARGIN_MIB,
                           "context": self.context}
        return True

    def _card_given(self, free: int | None) -> None:
        """VRAM5 (AUD1 F4): a context the person gave is never changed, but a start whose free video memory does not hold
        it whole says so, with the most cells that fit (fitsContext), and launches no server where not even its cells
        without the margin fit (card_refused), as a ready-made profile's (VRAM4B): never a spill in silence."""
        if free is None or card_mib(self.context, self.backend, self.shape) + CARD_MARGIN_MIB <= free:
            return
        # VRAM5B: only cells «Automático» could take (fit_card, fit_profiles): none below what the smallest profile the
        # App may start in needs (one need when the person chose a profile), so the way out the App offers starts.
        needs = context_needs_all()
        least = min(needs) if needs else CONTEXT
        held = [cells for cells in CARD_CONTEXTS if least <= cells and card_mib(cells, self.backend, self.shape) + CARD_MARGIN_MIB <= free]
        self.card_short = {"freeMb": free, "needMb": card_mib(self.context, self.backend, self.shape) + CARD_MARGIN_MIB,
                           "context": self.context, "given": True, **({"fitsContext": max(held)} if held else {})}
        self.card_refused = card_mib(self.context, self.backend, self.shape) > free

    def _output_to_card(self, measured: tuple[int | None] | None, integrated: bool, projector_on_card: bool) -> bool:
        """VELX1: whether this start keeps the output matrix on the card instead of in RAM (OUTPUT_ON_CPU): on CUDA, with
        its line's placement asked (output_cpu) and not held in RAM by hand (BAXY_RENEW_OUTPUT_CPU=1), a dedicated card
        whose free memory this start read (``measured``) and that holds these cells whole with the margin (no card_short)
        holds the output matrix too (output_mib) beside them, and beside the projector when it goes there
        (``projector_on_card``: what it needs with the server, vision_gpu_needs_mib): the cells and the projector are
        placed first, as in 1.5.5, and nothing else moves. Elsewhere it stays in RAM, as in 1.5.5.

        C1650Y (15-11-2026, GTX 1650 4 GB, i5-9300H, INFORME_C1650Y.md §3): with it in RAM each written token reads its
        497 MiB from the PC's memory, 30.2 → 50.5 ms; uso-51 (INFORME_51.md) put it there on every CUDA card for 24k more
        cells inside 4 GB, and a card of 6 GB or more paid it with room to spare. Without source: own measurement."""
        if (self.backend != "cuda" or not self.output_cpu or not self._checks_card or self.remote or integrated
                or os.environ.get("BAXY_RENEW_OUTPUT_CPU", "").strip() == "1"):
            return False
        if measured is None or measured[0] is None or self.card_short is not None or self.card_refused:
            return False
        held = vision_gpu_needs_mib() if projector_on_card else card_mib(self.context, self.backend, self.shape) + CARD_MARGIN_MIB
        # VELX2: against the card's memory no process holds when it was read (card_room), not the listing's budget: on a
        # GTX 1650 the factory's Esencial and its output matrix take 3,493 MiB alone, 30.4 tokens/s against 18.9 with it
        # in RAM (C1650Y §16, M0), past the 3,292 the listing says and inside the 3,900 there.
        room = self.card_room if self.card_room is not None else measured[0]
        return held + output_mib(self.shape) <= room

    def _apart_fits(self, measured: tuple[int | None] | None, projector_on_card: bool) -> bool:
        """ANSW2 (RVANSW2 B1): whether this start asks for the second slot (APART_SLOT, slots()). It takes what apart_mib
        says on the card (a hybrid's recurrent state is per sequence, and -kvu does not share it: +50 MiB measured on the
        notebook's card with the factory's model, recurrent_values; and its APART_CELLS cells), which none of the card's
        lines counts (card_mib, CARD_MARGIN_MIB). So it is asked for only where it fits after everything else this start put
        on the card: the cells with their margin, or the projector's need, and the output matrix when it is there. Not on
        Vulkan (not measured), not on a remote server, not on a card short of this profile or refused; where the card's
        free memory is not known (no card read: the CPU, a test), nothing is measured against, as everywhere else here.
        Otherwise one slot, and the question apart sets the conversation aside as before."""
        if self.backend == "vulkan" or self.remote or self.card_short is not None or self.card_refused:
            return False
        if measured is None or measured[0] is None:
            return True
        held = vision_gpu_needs_mib() if projector_on_card else card_mib(self.context, self.backend, self.shape) + CARD_MARGIN_MIB
        held += output_mib(self.shape) if self.output_on_card else 0
        room = self.card_room if self.card_room is not None else measured[0]
        return held + apart_mib(self.backend, self.shape) <= room

    def start(self) -> None:
        self._apart_slots = None  # ANSW2: the slots are read again from the server this start launches (_apart_slot)
        vision = _vision_args()
        measured: tuple[int | None] | None = None
        integrated = False
        if self._checks_card and not self._fits_card and not self.remote:
            free = self._card_free()
            total = self._card_total()
            free = free if free is not None and free > 0 and (total is None or free <= total) else None
            integrated = free is not None and self._card_integrated()
            free = integrated_room(free) if integrated else free
            self.card_room = None if integrated else self._card_room()
            free = free if integrated else self._room_free(free, self.card_room)
            if (self.card_room is not None and free is not None and free < self.card_room
                    and card_mib(self.context, self.backend, self.shape) + CARD_MARGIN_MIB > free):
                free = self.card_room  # VELX2: the budget fell below what the card has (see the automatic context's)
            measured = (free,)
            self._card_given(free)
            if self.card_short is not None and integrated:
                self.card_short["integrated"] = True
        if self._fits_card and not self.remote:
            measured = (self._card_free(),)
            needs = context_needs_all()
            total = self._card_total()
            # R18-15: none free, or more than the card has, is no measure: as when the card says nothing.
            free = measured[0] if measured[0] is not None and measured[0] > 0 and (total is None or measured[0] <= total) else None
            # VRAM5 (AUD1 F5): on an integrated GPU what it holds is RAM: the room is what the PC's RAM leaves the server
            # (integrated_room), and that is the card's whole memory too (the card is short when it does not hold the
            # factory's profile).
            integrated = free is not None and self._card_integrated()
            if integrated:
                free = integrated_room(free)
                total = None if free is None else free + CARD_DESKTOP_MIB
            else:
                self.card_room = self._card_room()
                free = self._room_free(free, self.card_room)
            short = card_short(total, self.context, needs[0] if needs else None, self.backend, self.shape) if free is not None else None
            if short is not None:
                self.card_memory = {"totalMb": total, "short": short}
            # VRAM4D: the profile BAXY chose for this card before (context_kept) goes alone while the card is short, or
            # when its whole memory is not known: the start takes no other one by itself (VRAM4C). On a card with room
            # it is no choice to keep (R18-2): the start tries the factory's profile, as a new install's.
            kept = context_kept()
            if kept is not None and kept in needs and short is not False:
                needs = [kept]
            # VELX2: the listing's budget falls when other processes fill the card (C1650Y, GTX 1650: 2,963 and 2,763
            # listed with 400 and 600 MiB held by another process, where 3,500 and 3,300 are there, and the factory's
            # Esencial with its output matrix in RAM ran whole in both, 17.3 tokens/s): where it holds no profile whole, the
            # card's memory decides, so a start neither refuses nor calls short what fits.
            if (self.card_room is not None and free is not None and free < self.card_room
                    and not fit_profiles(free, self.context, needs, self.backend, self.shape)[1]):
                free = self.card_room
            # ARR4 (REVX1 A3-2; the leader, 15-11: where 1.5.4 started, with the margin or without it, 1.5.5 starts the
            # same): the person's own profile goes alone, as in 1.5.4, unless alone it launches no server (theirs_alone).
            if context_theirs():
                needs = theirs_alone(free, self.context, needs, self.backend, self.shape)
            asked = fit_card(free, self.context, needs[0] if needs else None, self.backend, self.shape)[0]
            self.context, whole, served = fit_profiles(free, self.context, needs, self.backend, self.shape)
            measured = (free,) if free is not None or measured[0] is None else measured
            if served and measured[0] is not None:
                # VRAM4B: the profile asked first does not fit and a smaller one of the App's list does: what was free,
                # what the first one takes, and the need served, for the App to start this run in that profile.
                self.card_fit = {"freeMb": measured[0], "needMb": card_mib(asked, self.backend, self.shape) + CARD_MARGIN_MIB,
                                 "needs": needs[served], "context": self.context}
            if not whole and measured[0] is not None:
                # What the App says to the person (LocalContext.CardShort): what was free, what these cells take, and
                # the most cells the card holds whole, when any, for the tool profile that fits them.
                held = [cells for cells in CARD_CONTEXTS if card_mib(cells, self.backend, self.shape) + CARD_MARGIN_MIB <= measured[0]]
                self.card_short = {"freeMb": measured[0], "needMb": card_mib(self.context, self.backend, self.shape) + CARD_MARGIN_MIB,
                                   "context": self.context, **({"fitsContext": max(held)} if held else {}),
                                   **({"integrated": True} if integrated else {})}
                # VRAM4B: the server's own memory at these cells is more than the card has free: NVIDIA's driver would
                # give the rest from the PC's memory and the prefix would be read at tens of tokens a second for half an
                # hour (INFORME_VRAM4.md). No server is launched: the start fails now, with what it found.
                self.card_refused = card_mib(self.context, self.backend, self.shape) > measured[0]
        # VELX1: the cells are chosen above with the output matrix in RAM, as their line was measured, and the projector
        # is placed as before; the output matrix goes on the card only with room for it beside both (_output_to_card).
        placement = [] if self.remote or self.card_refused else projector_placement(self.server, self.backend, measured)
        self.output_on_card = self._output_to_card(measured, integrated, "--mmproj-offload" in placement)
        self.apart = self._apart_fits(measured, "--mmproj-offload" in placement)
        common = [
            "-ngl", self.gpu_layers, *cells(self.context, self.apart), *slots(self.backend, apart=self.apart),
            *read_batch(self.backend),
            "-fa", self.flash,
            "-ctk", self.kv[0], "-ctv", self.kv[1], "--jinja", "--reasoning", "off", "--reasoning-budget", "0",
            # Read the GGUF into the GPU without mapping it: a mapped model keeps its pages in the working set after
            # they reach the GPU (measured on the PC 2026-10-15: RAM 3237 → 1132 MiB, same VRAM 3905 MiB and speed).
            "--load-mode", "none",
            # Al máximo 3.3 (2026-10-22): no prompt cache in RAM, and at most 10 context checkpoints instead of 32. The
            # cache (1,536 MiB) held nothing: it only takes a prompt the slot is losing over half of (f_keep < 0.5,
            # server-context.cpp:1751 at b11609), and no prompt with its state and checkpoints fit it
            # (server-task.cpp:1735). The checkpoints live in RAM (~50 MiB each): up to ~1.1 GB less in a long session
            # (the notebook's count, not yet measured). With the list full llama.cpp first drops the other tasks'
            # checkpoints closer than -cms to the one before, never the first, then the oldest
            # (server-context.cpp:2537-2563), so the one at the prefix's end stays. The two flags go together: with 10
            # checkpoints a prompt would fit the cache, and the RAM would grow instead. The spacing stays llama.cpp's
            # (every 512 tokens cost ~46 ms per decision and 55 MiB of VRAM, decision2 d6 vs d6b, 2026-10-15). Watch
            # «erasing old context checkpoint» with n_tokens ≈ the prefix in llama-server.log: it should stay at 0.
            "-cram", "0", "-ctxcp", "10",
        ]
        rest = vision + ["--slot-save-path", str(self.slot_dir)] + self.extra_args
        in_ram = ["-ot", OUTPUT_ON_CPU] if self.output_cpu else []
        self._settings = common + ([] if self.output_on_card else in_ram) + rest
        # The prefix's key (prefix_key) is of the settings with the output matrix where its line puts it: where it is
        # changes no cell of the slot's state (the token embedding is read in RAM either way, and the output matrix only
        # turns the last layer into the token's probabilities), so a card whose free memory moves around the line keeps
        # the prefix it saved, and a start that keeps it in RAM keeps 1.5.5's key.
        self._keyed_settings = common + in_ram + rest
        if self.remote:
            # Only the kept prefix's facts are written here (restore_prefix): its state is on the server's disk.
            self.slot_dir.mkdir(parents=True, exist_ok=True)
            threading.Thread(target=self._wait_health, daemon=True).start()
            return
        # A state a vision question set aside and never put back holds the person's conversation: none is kept. The
        # kept prefix (PREFIX) is not one of them: it is saved before any turn (Mind.warm).
        self.slot_dir.mkdir(parents=True, exist_ok=True)
        self.forget_set_aside()
        if self.card_refused:
            self._failure = "the card's free video memory does not hold the model's server"
            return
        self._launch(placement)
        threading.Thread(target=self._wait_health, daemon=True).start()

    def _launch(self, placement: list[str]) -> None:
        self._placement = placement
        command = [self.server, "-m", self.gguf, "--host", "127.0.0.1", "--port", str(self.port), *self._settings,
                   *device_args(self.server), *placement]
        log_path = self._log_path()
        log_path.parent.mkdir(parents=True, exist_ok=True)
        flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
        # Uso real 2026-11-03 (F4): each start wrote over the last run's log, and the cause of a 500 went with the
        # relaunch after it; the last run's log is kept beside it (.1), as the App keeps the mind's stderr.
        try:
            os.replace(log_path, log_path.with_name(log_path.name + ".1"))
        except FileNotFoundError:
            pass  # a first run
        except OSError:
            pass  # held by a server still closing: this run writes over it, as before
        # The server writes its log through its own inherited handle: the mind's copy is closed once it started.
        with open(log_path, "w", encoding="utf-8") as log:
            self._process = subprocess.Popen(command, stdout=log, stderr=subprocess.STDOUT, creationflags=flags,
                                             env=server_environment(self.key, self.backend))

    def _log_path(self) -> Path:
        return Path(os.environ.get("LOCALAPPDATA", ".")) / "BAXY" / "renew" / self.log_name

    def _headers(self) -> dict[str, str]:
        """What every request to the server carries: its body's type and the server's key (PRV1, PRIV-04)."""
        return {"Content-Type": "application/json", **authorization(self.key)}

    def _get(self, path: str) -> urllib.request.Request:
        return urllib.request.Request(f"http://127.0.0.1:{self.port}{path}", headers=authorization(self.key))

    def _wait_health(self) -> None:
        """Waits for the server to come up (/health 200) and says how it ended: ``_ready``, or ``_failure``. ARR7: the
        load's counters (_load_counters) are read at each look. The first sign of work (_load_moved) in each window of
        LOAD_WINDOW_S from the launch is told (``_load_worked``: wait_ready tells the App, whose window for the request
        starts again), and each window is kept in ``load_windows`` (and, when the load is cut, the one under way). From
        LOAD_STALL_FROM_S on, the load ends once the last LOAD_WINDOW_S hold no work, and at LOAD_CEILING_S (LoadTooSlow
        when they hold some)."""
        started = time.monotonic()
        seen = [(started, self._load_counters())]  # the looks since the last one at least LOAD_WINDOW_S ago
        windows, mark, told = 1, seen[0][1], False  # the window under way (from 1), its start's counters, whether told
        while True:
            now = time.monotonic()
            counters = self._load_counters()
            if not told and self._load_moved(mark, counters):
                told = True
                self._load_worked += 1
            if now - started >= windows * self.LOAD_WINDOW_S:
                self.load_windows.append((windows * self.LOAD_WINDOW_S, *self._load_since(mark, counters), told))
                windows, mark, told = windows + 1, counters, False
            seen.append((now, counters))
            while len(seen) > 1 and now - seen[1][0] >= self.LOAD_WINDOW_S:
                del seen[0]
            if now - started >= self.LOAD_STALL_FROM_S:
                worked = self._load_moved(seen[0][1], counters)
                if not worked or now - started >= self.LOAD_CEILING_S:
                    self.load_s = round(now - started, 1)
                    if not self.load_windows or self.load_s - self.load_windows[-1][0] >= 1.0:
                        self.load_windows.append((self.load_s, *self._load_since(mark, counters), told))
                    self._load_slow = worked
                    self._failure = (f"llama-server was still loading its model at {self.load_s:.0f} s" if worked
                                     else "llama-server did not become healthy" if counters[1:] == (None, None)
                                     else f"llama-server loaded nothing more in {self.LOAD_WINDOW_S:.0f} s")
                    return
            if self._process is not None and self._process.poll() is not None:
                # Uso-125: the VRAM counted free went to something else, or the driver cannot run the projector: a
                # slower vision, not a BAXY that does not start.
                # VELX1: and the output matrix back in RAM with it, in the same second start, with the settings its line
                # was measured with: the start they had before VELX1.
                if self._placement == ["--mmproj-offload"] or (self.output_on_card and self._keyed_settings is not None):
                    if self.output_on_card and self._keyed_settings is not None:
                        self.output_on_card = False
                        self._settings = list(self._keyed_settings)
                    self._launch(["--no-mmproj-offload"] if self._placement else [])
                    continue
                self.load_s = round(time.monotonic() - started, 1)
                self._failure = f"llama-server exited with {self._process.returncode}"
                return
            try:
                with urllib.request.urlopen(self._get("/health"), timeout=2) as reply:
                    if reply.status == 200:
                        self.load_s = round(time.monotonic() - started, 1)
                        self._failure = self._slot_missing()
                        if (self._failure is None and self._spilled() and self.output_on_card
                                and self._keyed_settings is not None and self._process is not None and not self._closing):
                            # VELX2: the output matrix did not fit beside the rest after all: the start of 1.5.5, with
                            # it in RAM, once the server that spilled is closed (its own process, by its handle), on a
                            # port of its own unless one is pinned (the closed one's may not be free to bind at once).
                            self._process.kill()
                            self._process.wait(30)
                            self.output_on_card = False
                            self._settings = list(self._keyed_settings)
                            if not self._closing:
                                self.port = _pinned_port() or _free_port()
                                self._launch(self._placement)
                            continue
                        if self._failure is None:
                            self._ready.set()
                        return
            except Exception:  # noqa: BLE001 - still loading
                time.sleep(0.3)

    def _load_counters(self) -> tuple[Any, int | None, int | None]:
        """ARR7: the server this mind launched (its process) with its page faults and the bytes it read so far, by its
        own handle; no counts for a remote one, or when unread."""
        process = self._process
        handle = self._server_handle(process)
        return (process, None, None) if handle is None else (process, page_faults(handle), read_bytes(handle))

    @staticmethod
    def _load_since(mark: tuple[Any, int | None, int | None],
                    now: tuple[Any, int | None, int | None]) -> tuple[int | None, int | None]:
        """ARR7: the pages touched and the bytes read from ``mark`` to ``now``. A process other than mark's (a relaunch,
        VELX1 and VELX2) counts from its own start, its counters' 0: what the last one did is none of its work. The page
        count is a DWORD (memory.page_faults): it wraps at 2**32."""
        same = now[0] is mark[0]
        pages = None if now[1] is None or (same and mark[1] is None) else (now[1] - (mark[1] if same else 0)) % 2 ** 32
        read = None if now[2] is None or (same and mark[2] is None) else now[2] - (mark[2] if same else 0)
        return pages, read

    @classmethod
    def _load_moved(cls, mark: tuple[Any, int | None, int | None], now: tuple[Any, int | None, int | None]) -> bool:
        """ARR7: whether the server loaded since ``mark``: it read LOAD_READ_BYTES or touched WORK_PAGES pages."""
        pages, read = cls._load_since(mark, now)
        return (pages is not None and pages >= WORK_PAGES) or (read is not None and read >= LOAD_READ_BYTES)

    def _slot_missing(self) -> str | None:
        """Why a shared server cannot give this mind its slot (BAXY_MIND_SLOT), or None. llama-server takes a slot
        number modulo its slots (get_slot_by_id, server-context.cpp:1663 at b11609): one past them would be another
        mind's slot, in silence."""
        if not self.slot:
            return None
        with urllib.request.urlopen(self._get("/props"), timeout=10) as reply:
            total = int(json.loads(reply.read()).get("total_slots") or 1)
        return None if self.slot < total else f"BAXY_MIND_SLOT {self.slot}: the server has {total} slots (-np)"

    def wait_ready(self, timeout: float, on_working: Callable[[], None] | None = None) -> None:
        """Waits ``timeout`` seconds at most for the server to come up; its load's end (_wait_health) is raised at once:
        a RuntimeError, LoadTooSlow at its ceiling. ARR7: each window of the load the server worked in is told to
        ``on_working`` (the catalog.configure's: the App's window starts again). FIXW12 (RVW12 I-4): the work counted
        before this wait began (the first window's, the request came after the launch) is told at once: counted from
        what it found, a load that worked only then never told the App."""
        deadline = time.monotonic() + timeout
        told = 0
        while not self._ready.wait(0.25):
            if on_working is not None and self._load_worked != told:
                told = self._load_worked
                on_working()
            if self._failure is not None or time.monotonic() > deadline:
                failure = self._failure or "llama-server is not ready"
                raise LoadTooSlow(failure) if self._load_slow else RuntimeError(failure)

    def startup_failure(self, error: BaseException | None = None) -> dict[str, Any]:
        """Why the model did not come up (_why_not_started), and with it what this start found on a card that does not
        hold the profile's cells whole (VRAM4, cardShort): the App says that, and the profile that fits, instead of a PC
        that only «reads too slowly»."""
        if self.card_refused:
            # VRAM4B: no server ran, so its log is an earlier run's: the cause is what the start measured.
            return {"cause": "vram_insuficiente", "cardShort": self.card_short}
        failure = self._why_not_started(error)
        if self.card_short:
            # RVARR7 (N1): the App takes what the card found only with a cause, and then makes one attempt and says the
            # card's text and its way out (VRAM4B). FIXW12 (RVW12 I-2): a load still working at its ceiling there has a
            # cause of its own, «carga_lenta» (it was still loading): «tiempo» («dejó de avanzar») was false of it.
            return {**(failure or {"cause": LOAD_STILL_WORKING}), "cardShort": self.card_short}
        return failure

    def _why_not_started(self, error: BaseException | None = None) -> dict[str, Any]:
        """The App's startup-failure shape (MindStartupFailure): why the model did not come up. A server that exited is
        «proceso_salio» unless its log says it ran out of memory (memory_failure); ``error``, what the start raised in
        the mind, is the PC's memory when it is a MemoryError (uso 95). A lack of memory goes with its figures where they
        are known (uso-116): needMb, the buffer that did not fit; freeMb, the PC's RAM free. The graphics card's free
        memory is not said: llama-server does not log it with the layers set by hand (b11609). A prefix this machine
        reads too slowly is «lectura_lenta» (N9): tokensPerS, its pace; needMinutes, what the whole of it would take."""
        code = self._process.poll() if self._process is not None else None
        log = self._log_tail()
        cause = memory_failure(log)
        # A server that said it ran out of memory may not have ended yet when the mind asks (uso-116: «tiempo»).
        if code is not None or cause:
            failure: dict[str, Any] = {"cause": cause or model_file_failure(log) or "proceso_salio"}
            if code is not None:
                failure["exitCode"] = code
            need = buffer_size_mb(log) if cause else None
            if need is not None:
                failure["needMb"] = need
                free = free_memory_mb() if cause == "ram_insuficiente" else None
                if free is not None:
                    failure["freeMb"] = free
            return failure
        if isinstance(error, MemoryError):
            return {"cause": "ram_insuficiente"}
        if isinstance(error, ReadTooSlow):
            return {"cause": "lectura_lenta", "tokensPerS": error.tokens_per_s,
                    "needMinutes": math.ceil(error.need_s / 60), **self._card_full()}
        if isinstance(error, LoadTooSlow):
            return {}  # ARR7: still loading at its ceiling: no cause the App has is true of it (LoadTooSlow)
        return {"cause": "tiempo"}

    def _card_full(self) -> dict[str, Any]:
        """VRAM5 (AUD1 F9): a read too slow on a card left with less free than the margin (CARD_MARGIN_MIB) as it counts it
        now, with the server running: what the card has free and the PC's RAM Windows gives the server as video memory
        («Shared Usage», memory.gpu_shared_mb), for the App to say the card ran out of memory instead of a slow PC. On
        Windows (WDDM) what does not fit the card goes to that memory in silence: NVIDIA's «CUDA Sysmem Fallback Policy»
        («allows the CUDA application to use system RAM when VRAM is exhausted», nvidia.custhelp.com a_id 5490), and
        AMD's driver the same (AMD3 V8: 6,740 + 1,298 MiB, the read at 56-84 tokens/s). The shared memory alone is no
        sign of it: a CUDA server that fits holds some (706 MiB measured on the PC, 2026-11-13). Empty otherwise.
        VRAM5B (REV19 V-4): every card fitted to the margin may have less than it free once the view starts, so a full
        card is told only when the server shares more than one that fits does (SHARED_FITTED_MIB) by the margin: never
        on a shared memory unread."""
        if self._process is None or self.remote or not self._checks_card or self._card_integrated():
            return {}
        # VELX2: the card's memory no process holds now, where it can be read: the listing's figure is the budget Windows
        # gives the asking process, the same with the server loaded (C1650Y §16: 3,292 both ways).
        room = self._card_room() if self.card_room is not None else None
        free = room if room is not None else self._card_free()
        if free is None or free >= CARD_MARGIN_MIB:
            return {}
        shared = gpu_shared_mb(self._process.pid)
        if shared is None or shared <= SHARED_FITTED_MIB[self.backend] + CARD_MARGIN_MIB:
            return {}
        return {"cardFull": {"freeMb": max(free, 0), "sharedMb": shared}}

    def _log_tail(self) -> str:
        """The end of this run's server log, where an exit's cause is written last; empty when it cannot be read."""
        try:
            with open(self._log_path(), "rb") as log:
                log.seek(0, os.SEEK_END)
                log.seek(max(0, log.tell() - _LOG_TAIL_BYTES))
                return log.read().decode("utf-8", errors="replace")
        except OSError:
            return ""

    def _alive(self) -> None:
        """The model server died: the sidecar exits, so the App sees the mind close and relaunches it. Before every call
        to it (review 2026-10-22: only chat() checked, and the history's tokenize raised URLError first, so the mind
        stayed up without its model and was never relaunched)."""
        if self._process is not None and self._process.poll() is not None:
            os._exit(70)

    def _read_device(self) -> None:
        self.on_processor = computes_on_processor(self.server, self.backend, self.gpu_layers)

    def _within(self, timeout: float) -> float:
        """A call's timeout within the request's budget (REQUEST_SECONDS); spent, the request ends (TimeoutError)."""
        self._alive()
        if self.deadline is None:
            return timeout
        left = self.deadline - time.monotonic()
        if left <= 0:
            raise TimeoutError("the request's time budget is spent")
        return min(timeout, left)

    def chat(self, body: dict[str, Any], *, timeout: float = max(120.0, REQUEST_SECONDS),
             on_text: Callable[[str | None, bool], bool] | None = None, gives_way: bool = False) -> dict[str, Any]:
        """One chat completion on the one slot, whose prefix stays cached between turns. With ``on_text`` it streams
        (_stream) and returns the same reply, unless it asks for token probabilities (below). How long it took stays in
        ``took_s``: a server that says no timings (the translator) is weighed by it (Mind._next, a notice's budget).
        ``gives_way``: a chat nobody waits for (a closed conversation's name), ended as a read ahead is (_aside)."""
        began = time.perf_counter()
        reply = self._chat(body, timeout, on_text, gives_way)
        self.took_s = time.perf_counter() - began
        return reply

    def _chat(self, body: dict[str, Any], timeout: float, on_text: Callable[[str | None, bool], bool] | None,
              gives_way: bool = False) -> dict[str, Any]:
        self.wait_ready(self._within(timeout))
        body = self._alternated(body)
        self.resident = None
        if gives_way:
            request = urllib.request.Request(
                f"http://127.0.0.1:{self.port}/v1/chat/completions",
                data=json.dumps({**body, "id_slot": self.slot, "cache_prompt": True}).encode("utf-8"),
                headers=self._headers(),
            )
            with self._open(request, timeout, self._aside) as reply:
                return self._after_thought(json.loads(reply.read()))
        # Only a request someone waits for (``advanced``) lasts while the server advances, and not a call with a time of
        # its own, shorter than the request's (a notice).
        patient = self.advanced is not None and timeout > self.REQUEST_SECONDS
        # The doubt (doubt.read) reads every token's logprobs. Streamed, b11609 sends a token's logprobs only on a
        # chunk whose parse adds a difference (server-task.cpp:1136-1145; the first token's always, with the role):
        # the tokens of «<tool_call>», «<function=» and a name being parsed, and text the partial parser holds back,
        # add none, and their probabilities are never sent. A call that asks for them is not streamed.
        if on_text is not None and not body.get("logprobs"):
            try:
                return self._stream(body, timeout, on_text, self._waited() if patient else None)
            except _StreamBroken:
                # A stream can fail where the same request does not: compute_diffs throws when a partial parse saw a
                # call the final parse does not (common/chat.cpp:255-267; a malformed call the non-streamed reply
                # returns as text). Asked again without streaming, on the same budget: the same answer (fixed seed).
                _tell(on_text, None, True)
        request = urllib.request.Request(
            f"http://127.0.0.1:{self.port}/v1/chat/completions",
            data=json.dumps({**body, "id_slot": self.slot, "cache_prompt": True}).encode("utf-8"),
            headers=self._headers(),
        )
        with self._open(request, timeout, self._answer if patient else None) as reply:
            return self._after_thought(json.loads(reply.read()))

    def _after_thought(self, reply: dict[str, Any]) -> dict[str, Any]:
        """MODX2: the reply with the mark that closes an empty thought taken off its beginning (``thought_end``, read from
        this model's template), as llama.cpp's reasoning parser takes it when the prompt left a thought open; nothing else
        of its words changes. Any other reply, the same."""
        for choice in reply.get("choices") or []:
            message = choice.get("message") or {}
            content = message.get("content")
            if isinstance(content, str) and _closes_thought(content, self.thought_end):
                message["content"] = _past_thought(content, self.thought_end)
        return reply

    def thinking_close(self, timeout: float = 10.0) -> str | None:
        """MODX2: the mark that closes this model's thought (call_format.thought_end), from the generation prompt its
        template writes for one message of the person with thinking on and off (/apply-template; nothing is read into the
        slot). None when the template does not write one so."""
        self.wait_ready(self._within(timeout))
        asked = [{"role": "user", "content": alternation.FIRST}]
        on, off = (self._post("/apply-template", {"messages": asked, "add_generation_prompt": True,
                                                  "chat_template_kwargs": {"enable_thinking": thinking}},
                              timeout)["prompt"] for thinking in (True, False))
        return formats.thought_end(on, off)

    def _waited(self) -> _Advance:
        """The watch of a turn's stream: its window (REQUEST_SECONDS) from each advance, within the request's ceiling. Not
        paced (_Advance): ReadTooSlow is the prefix's alone."""
        return _Advance(self.REQUEST_SECONDS, self.ceiling_s, None, self._advance, paced=False)

    def _answer(self, request: urllib.request.Request, timeout: float) -> Any:
        """The reply to a chat that does not stream, which says nothing until it ends: waited for while the server
        advances (_look), and its connection closed when the request's budget is spent, as a timeout does. It raises
        what ``urlopen`` raises for an error status, which the mind reads (a context overflow's 400, a 5xx)."""
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=self.REQUEST_SECONDS)
        try:
            connection.request("POST", request.selector, request.data, {**request.headers, "Connection": "close"})
            seen = None
            look = time.monotonic() + self.SLOTS_EVERY_S
            while not select.select([connection.sock], [], [], 0.05)[0]:
                self._within(timeout)
                if time.monotonic() >= look:
                    seen = self._look(seen)
                    look = time.monotonic() + self.SLOTS_EVERY_S
            response = connection.getresponse()
        except BaseException:
            connection.close()
            raise
        if response.status >= 400:
            raise urllib.error.HTTPError(request.full_url, response.status, response.reason, response.headers, response)
        return response

    def _aside(self, request: urllib.request.Request, timeout: float) -> Any:
        """The reply to a chat nobody waits for. Revisión total (M5, 2026-11-09): a closed conversation's name was asked
        on the request loop with up to TITLE_SECONDS of its own, and only looked at whether a request waited before it
        began; on a GPU that takes 20-60 s a turn (RX 7600 on Vulkan, AMD2) the first turn of the new conversation waited
        behind it. It gives way as a read ahead does (prefill): not sent with a request already waiting (``yields``), and
        its connection closed as soon as one waits, so llama-server cancels the task and the slot is the request's (at
        b11609 a reply that is not streamed is waited for with the connection's own «closed» as its stop, and a stop
        cancels the task: server-context.cpp:4874, server-http.cpp:685, server-queue.cpp:548-617). It raises Yielded
        then, and what ``urlopen`` raises for an error status, as _answer does."""
        if self.yields():
            raise Yielded("a request waits")
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=timeout)
        try:
            connection.request("POST", request.selector, request.data, {**request.headers, "Connection": "close"})
            until = time.monotonic() + timeout
            while not select.select([connection.sock], [], [], 0.05)[0]:
                if self.yields():
                    raise Yielded("a request waits")
                if time.monotonic() > until:
                    raise TimeoutError("the chat's time is spent")
            response = connection.getresponse()
        except BaseException:
            connection.close()
            raise
        if response.status >= 400:
            raise urllib.error.HTTPError(request.full_url, response.status, response.reason, response.headers, response)
        return response

    def _connect(self, request: urllib.request.Request, timeout: float,
                 connected: list[socket.socket]) -> http.client.HTTPResponse:
        """``request`` on a connection of its own, its socket kept in ``connected`` so that each read of the reply is given
        its own time (_stream). It raises what ``urlopen`` raises for an error status, as _answer does."""
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=timeout)
        try:
            connection.request("POST", request.selector, request.data, {**request.headers, "Connection": "close"})
            connected[:] = [connection.sock]
            response = connection.getresponse()
        except BaseException:
            connection.close()
            raise
        if response.status >= 400:
            raise urllib.error.HTTPError(request.full_url, response.status, response.reason, response.headers, response)
        return response

    def _look(self, seen: tuple | None) -> tuple | None:
        """This slot's count of what it has read and written, from /slots: a change from ``seen`` is an advance. At b11609
        n_prompt_tokens grows as each batch starts and n_decoded with each token written (server-context.cpp:746-755), and
        /slots is answered during a decode (server-context.cpp:4183-4189, yield_to_queue; process_single_task,
        server-context.cpp:2732), so a decode that never ends is told from one that goes on. No answer is no advance."""
        try:
            with urllib.request.urlopen(self._get("/slots"), timeout=self.SLOTS_LOOK_S) as reply:
                slots = json.loads(reply.read())
            slot = next(slot for slot in slots if slot.get("id") == self.slot)
            state = (slot.get("id_task"), slot.get("n_prompt_tokens"), slot["next_token"][0].get("n_decoded"))
        except (OSError, ValueError, http.client.HTTPException, AttributeError, KeyError, IndexError, StopIteration,
                TypeError):
            return seen
        if seen is not None and state != seen:
            self._advance()
        return state

    def read_prefix(self, body: dict[str, Any], on_progress: Callable[[int, int], None] | None = None,
                    on_working: Callable[[], None] | None = None) -> dict[str, Any]:
        """The warm-up's chat (Mind.warm), its reply as chat's: streamed with the server's progress through the prompt,
        each advance told to ``on_progress`` (tokens read so far, the prompt's tokens), and waited for while it advances
        (_Advance, PREFIX_STALL_S and PREFIX_CEILING_S). A server that stops advancing ends it with a TimeoutError: a
        silent one at the socket's own timeout, one that only sends its SSE pings (every 30 s by default,
        sse_ping_interval, server-task.h:58 at b11609) at the stall. ARR6: one that worked in a window with no progress
        (its page faults, _Advance ``work``) has it again, ``on_working`` told; how many such windows it had stays in
        ``prefix_worked``, and every window with no progress in ``prefix_windows``: this read's own, from 0 even when
        it fails before streaming (RVAA159)."""
        self.prefix_worked, self.prefix_windows = 0, []
        self.wait_ready(self._within(self.PREFIX_STALL_S))
        self.resident = None
        if not self.remote:
            threading.Thread(target=self._read_device, daemon=True).start()

        def advanced(done: int, total: int) -> None:
            self.prefix_left = watch.seconds_left
            if on_progress is not None:
                on_progress(done, total)

        watch = _Advance(self.PREFIX_STALL_S, self.PREFIX_CEILING_S, advanced, work=self._server_pages,
                         on_worked=on_working)
        try:
            return self._stream(self._alternated(body), self.PREFIX_STALL_S, lambda _text, _done: True, watch)
        finally:
            self.prefix_worked, self.prefix_windows = watch.worked, watch.windows

    def _server_pages(self) -> int | None:
        """ARR6: the page faults of the server this mind started (memory.page_faults, by its own handle); None for a
        remote one, or when unread."""
        handle = self._server_handle(self._process)
        return None if handle is None else page_faults(handle)

    def _server_handle(self, process: subprocess.Popen | None) -> int | None:
        """ARR6: the handle of the server this mind started (``process``, the one it holds), for its own counters; None
        for a remote one."""
        handle = getattr(process, "_handle", None) if process is not None and not self.remote else None
        return None if handle is None else int(handle)

    def _alternated(self, body: dict[str, Any]) -> dict[str, Any]:
        """MODX2: the request's conversation as this model's template takes it (alternation.fold, when it wants the two
        sides to alternate: ``alternate``); any other request, the same object."""
        if not self.alternate or not isinstance(body.get("messages"), list):
            return body
        return {**body, "messages": alternation.fold(body["messages"])}

    def _open(self, request: urllib.request.Request, timeout: float, send: Callable[..., Any] | None = None) -> Any:
        """``urlopen`` of one request to the server (or ``send``'s), asked again after a 5xx (SERVER_ERROR_RETRIES), each
        try and each pause within the request's budget (_within). Any other failure, or a 5xx past the retries, is raised."""
        send = send or urllib.request.urlopen
        for attempt in range(self.SERVER_ERROR_RETRIES):
            try:
                return send(request, timeout=self._within(timeout))
            except urllib.error.HTTPError as error:
                if not 500 <= error.code < 600:
                    raise
                error.close()
                time.sleep(self._within(self.SERVER_ERROR_PAUSE_S * 2 ** attempt))
        return send(request, timeout=self._within(timeout))

    def _stream(self, body: dict[str, Any], timeout: float,
                on_text: Callable[[str | None, bool], bool],
                watch: _Advance | None = None) -> dict[str, Any]:
        """Al máximo 9.4 (2026-10-22): the chat streamed (SSE) and its reply built as the non-streamed one is
        (common_chat_msg::to_json_oaicompat, common/chat.cpp:156-235; to_json_oaicompat_chat, server-task.cpp:410-452):
        choices[0] with finish_reason, index and the message (role, content, reasoning_content, tool_calls), usage and
        timings. While the answer is words, its text so far goes to ``on_text`` after each delta (and once more, done,
        at the end) until it returns True; once a call starts (or the words are a call written as text), ``on_text``
        gets None, done: what it foresaw is dropped.

        At b11609 streaming only changes how the result is sent: sampling is the same (server-context.cpp:2020,
        send_partial_response after the same add_token), the final message is parsed from the same accumulated text
        (common_chat_session feed/finish, common/chat.cpp:1740-1759; server-task.h:408-410), and the deltas are its
        successive differences (compute_diffs, common/chat.cpp:236-299; server_chat_msg_diff_to_json_oaicompat,
        server-chat.cpp:621-649): content and arguments as suffixes (string_diff, chat.cpp:58-71), a call's id and name
        whole whenever they change (a name that grows comes whole again). The last chunk carries the timings and, with
        include_usage, the usage (server-task.cpp:454-509). An error before the first token still comes as an HTTP
        error (a context overflow's 400, server-context.cpp:4902-4914); one later is _StreamBroken.

        With ``watch`` the server also streams its progress through the prompt (return_progress, read_prefix and chat), and
        ``watch`` sees every line: each data chunk, and None for any other line (the SSE pings it sends while silent).
        For a turn (``advanced``) each line is waited for only what is left of the request's budget, which each advance
        gives its window again (revisión PCR1, A3: with a whole window per line the mind could give up 24 s past its
        ceiling, after the App)."""
        progress = {"return_progress": True} if watch is not None else {}
        request = urllib.request.Request(
            f"http://127.0.0.1:{self.port}/v1/chat/completions",
            data=json.dumps({**body, "stream": True, "stream_options": {"include_usage": True}, **progress,
                             "id_slot": self.slot, "cache_prompt": True}).encode("utf-8"),
            headers=self._headers(),
        )
        content, reasoning = "", ""
        calls: dict[int, dict[str, Any]] = {}
        wires = [str((t.get("function") or {}).get("name") or "") for t in body.get("tools") or []]
        head: dict[str, Any] = {}
        finish: Any = None
        index = 0
        telling = True
        window = watch.stall if watch is not None and self.advanced is not None else None
        connected: list[socket.socket] = []
        send = None if window is None else lambda asked, timeout: self._connect(asked, window, connected)
        with self._open(request, timeout, send) as reply:
            try:
                while True:
                    if connected:
                        connected[0].settimeout(self._within(window))
                    raw = reply.readline()
                    if not raw:
                        break
                    line = raw.decode("utf-8").strip()
                    if not line.startswith("data:"):
                        if watch is not None:
                            watch(None)
                        continue
                    data = line[5:].strip()
                    if data == "[DONE]":
                        break
                    chunk = json.loads(data)
                    if "error" in chunk:
                        raise _StreamBroken(str(chunk["error"]))
                    if watch is not None:
                        watch(chunk)
                    head.update({key: chunk[key] for key in ("created", "id", "model", "system_fingerprint", "usage",
                                                             "timings") if key in chunk})
                    for choice in chunk.get("choices") or []:
                        index = choice.get("index", index)
                        finish = choice.get("finish_reason") or finish
                        delta = choice.get("delta") or {}
                        reasoning += delta.get("reasoning_content") or ""
                        for call in delta.get("tool_calls") or []:
                            held = calls.setdefault(int(call.get("index") or 0),
                                                    {"type": "function", "function": {"name": "", "arguments": ""}})
                            function = call.get("function") or {}
                            if call.get("id"):
                                held["id"] = call["id"]
                            if function.get("name"):
                                held["function"]["name"] = function["name"]
                            held["function"]["arguments"] += function.get("arguments") or ""
                            if telling:
                                _tell(on_text, None, True)  # a call: what was foreseen is dropped, nothing more told
                                telling = False
                        if delta.get("content"):
                            content += delta["content"]
                            # MOD3: a call written as text, by its form in this model's format or as JSON
                            # (call_format.may_be_call; Qwen3.5: «<tool_call>», «<function=»): dropped as well.
                            if telling and formats.may_be_call(content, self.call_format, wires,
                                                               self.text_calls_by_form):
                                _tell(on_text, None, True)
                                telling = False
                            elif telling and not _may_close_thought(content, self.thought_end):
                                # MODX2: what may still be the mark that closes an empty thought is not told yet.
                                telling = not _tell(on_text, _past_thought(content, self.thought_end), False)
                    self._within(timeout)  # the request's budget holds while the answer is written
            except (ValueError, http.client.HTTPException, ConnectionError) as error:
                raise _StreamBroken(repr(error)) from error
        content = _past_thought(content, self.thought_end)
        if telling:
            _tell(on_text, content, True)
        message: dict[str, Any] = {"role": "assistant", "content": content}
        if reasoning:
            message["reasoning_content"] = reasoning
        if calls:
            message["tool_calls"] = [calls[key] for key in sorted(calls)]
        return {"choices": [{"finish_reason": finish or "length", "index": index, "message": message}],
                **{key: head[key] for key in ("created", "id", "model", "system_fingerprint") if key in head},
                "object": "chat.completion", **{key: head[key] for key in ("usage", "timings") if key in head}}

    def template(self, body: dict[str, Any], timeout: float = 10.0) -> str:
        """The chat's own prompt as the server renders it (/apply-template). Al máximo V3 (2026-10-22): once per
        decision, for all of its rivals (complete_name); each rival rendered the whole prompt again (decisions with
        System One took 1.5-2.75 s against 1.1-1.4 s)."""
        self.wait_ready(self._within(timeout))
        body = self._alternated(body)
        return self._post("/apply-template", {k: body[k] for k in ("messages", "tools", "chat_template_kwargs")},
                          timeout)["prompt"]

    def render(self, messages: list[dict[str, Any]], tools: list[dict[str, Any]], add_generation_prompt: bool,
               timeout: float = 10.0) -> str:
        """A conversation as this model's template writes it (/apply-template), for reading its call format
        (call_format.derive; MOD3). Nothing is read into the slot."""
        self.wait_ready(self._within(timeout))
        messages = alternation.fold(messages) if self.alternate else messages
        return self._post("/apply-template", {"messages": messages, "tools": tools,
                                              "add_generation_prompt": add_generation_prompt,
                                              "chat_template_kwargs": {"enable_thinking": False}}, timeout)["prompt"]

    def complete_name(self, prompt: str, written: str, timeout: float = 10.0) -> str:
        """The rest of a tool name the model would write after `written` (its call so far), greedy, on the same slot:
        the chat's own prompt (template) plus that text, stopped at the name's end (the character this model's format
        writes after a name, call_format.CallFormat.name_stop; Qwen3.5: «>»)."""
        self.resident = None
        stop = (self.call_format or formats.CALIBRATED).name_stop
        reply = self._post("/completion", {"prompt": prompt + written, "n_predict": 24, "temperature": 0.0,
                                           "stop": [stop, "\n"], "cache_prompt": True, "id_slot": self.slot}, timeout)
        return str(reply.get("content", ""))

    def prefill(self, prompt: str, timeout: float = 60.0) -> dict[str, Any]:
        """``prompt`` (a chat's own text, as /apply-template renders it) read into the slot with nothing written: one
        token to predict, sampled and never decoded, so the slot then holds exactly the prompt's tokens (the warm-up's
        max_tokens 1 left n_tokens equal to its prompt's, llama-server.log). Tokenized as the chat's own prompt is
        (special tokens parsed, no BOS for this model). The text the slot already holds (``resident``) is not sent
        again: its reply then has no timings and says ``resident``.

        It gives way to any request that waits (``yields``; NB-R1, sesión larga en vivo 2026-10-27: one the server was
        slow to read, with the CPU at 90 %, ran out its 24 s budget while the person's turn waited behind it): it is not
        sent, or its connection closes as soon as one waits, so llama-server drops the task, and it raises Yielded."""
        self.wait_ready(self._within(timeout))
        if prompt == self.resident:
            return {"resident": True}
        self.resident = None
        if self.yields():
            raise Yielded("a request waits")
        connection = http.client.HTTPConnection("127.0.0.1", self.port, timeout=self._within(timeout))
        try:
            connection.request("POST", "/completion", json.dumps(
                {"prompt": prompt, "n_predict": 1, "temperature": 0.0, "cache_prompt": True,
                 "id_slot": self.slot}).encode("utf-8"), self._headers())
            until = time.monotonic() + self._within(timeout)
            while not select.select([connection.sock], [], [], 0.05)[0]:
                if self.yields():
                    raise Yielded("a request waits")
                if time.monotonic() > until:
                    raise TimeoutError("the read ahead's time is spent")
            response = connection.getresponse()
            if response.status != 200:
                raise http.client.HTTPException(f"/completion answered {response.status}")
            reply = json.loads(response.read())
        finally:
            connection.close()
        self.resident = prompt
        return reply

    def fill_call(self, body: dict[str, Any], wire: str, timeout: float = 30.0) -> dict[str, Any] | None:
        """The model's arguments for one tool another layer chose (System One, piece A): the same chat, with the call
        already started as the assistant's last message, so the prompt and its cached prefix stay the same and only the
        arguments are written. tool_choice «required» keeps the call grammar active from that prefix on, inside this
        tool's own parameters (llama.cpp b11609: common/sampling.cpp, common/chat.cpp, common/parsers/qwen3-coder.cpp).
        Returns the parsed call {"name", "arguments"} or None. Auditoría de la mente (w8): not the decision's token
        probabilities (logprobs, top_logprobs 10), which nothing reads of a fill; the server sorted the vocabulary at
        every argument token for them (al máximo 9.5's cost, −20 to −100 ms expected); greedy, the same arguments.
        MOD3: the call is started as this model's template writes one (call_format.CallFormat.call_start; Qwen3.5:
        «<tool_call>\n<function=NAME>\n»); with no format read, None (no fill)."""
        if self.call_format is None:
            return None
        messages = [*self._alternated(body)["messages"],
                    {"role": "assistant", "content": self.call_format.call_start(wire)}]
        request = {**{k: v for k, v in body.items()
                      if k not in ("logit_bias", "tool_choice", "max_tokens", "logprobs", "top_logprobs")},
                   "messages": messages, "tool_choice": "required", "parallel_tool_calls": False,
                   "continue_final_message": True, "add_generation_prompt": False, "max_tokens": 300,
                   "temperature": 0.0, "id_slot": self.slot, "cache_prompt": True}
        self.resident = None
        reply = self._post("/v1/chat/completions", request, timeout)
        calls = (reply.get("choices") or [{}])[0].get("message", {}).get("tool_calls") or []
        if not calls:
            return None
        call = calls[0].get("function") or {}
        try:
            arguments = json.loads(call.get("arguments") or "{}")
        except json.JSONDecodeError:
            return None
        return {"name": call.get("name"), "arguments": arguments if isinstance(arguments, dict) else {},
                "timings": reply.get("timings") or {}}

    def ask_apart(self, body: dict[str, Any], timeout: float = 60.0) -> dict[str, Any]:
        """SIS3: one short chat apart from the conversation the slot holds (Mind._their_answer). The one slot keeps one
        prompt and no other is kept in RAM (-cram 0), so the slot's state is saved before it and restored after, as the
        App's vision question does (_vision_args: 1.35 s and 0.74 s for 42,910 tokens, then 17 tokens re-read; POST
        /slots/{id}?action=save|restore, tools/server/README.md at b11609), and the next decision reads the
        conversation from the cache. A state that could not be saved or restored costs the next decision a read of the
        conversation, never its answer. The file holds the person's conversation: removed after (forget_set_aside
        removes any left, *.bin).
        SIS4 (VIVO15): each step done is the server advancing (_advance), as a streamed read is: the three steps took
        a request's whole window with none told, the question failed and the decision after it found the budget spent
        («El modelo no respondió»).
        ANSW2 (LIM159: on the notebook with BAXY open, saving ~1.3 GB took ~16 s and restoring it ~44 s, and the «no»
        to a card was read at 39-51 s, past the card's 24 s): on the mind's own server the question goes to a slot of its
        own (APART_SLOT, slots(): -np 2 -kvu), the same words and grammar, no prompt kept, and that slot is erased at once
        (POST /slots/1?action=erase: its cells and checkpoints freed, the cache's head back where slot 0 ends,
        llama-kv-cache.cpp seq_rm at b11609), so the conversation's slot is neither written nor read nor moved, and the
        next decision reads only its new words. A server with one slot (a remote one, or one started before) takes a
        slot number modulo its slots (get_slot_by_id): there it is set aside as before."""
        self.wait_ready(self._within(timeout))
        if self._apart_slot():
            try:
                reply = self._post("/v1/chat/completions",
                                   {**self._alternated(body), "id_slot": APART_SLOT, "cache_prompt": False}, timeout)
                self._advance()
                return reply
            except urllib.error.HTTPError as error:
                # RVANSW2 I1: the server answered the question with an error (no cells left for it, or any other): the
                # person's words are not lost; they are asked as before, setting the conversation aside, and it is said.
                print(f"[baxy-mind] the slot of the questions apart answered {error.code}: the question sets the "
                      "conversation aside", file=sys.stderr, flush=True)
            finally:
                try:
                    # Within the request's budget (_open) and never longer than ERASE_SECONDS: after a question that
                    # failed, the erase does not add another whole wait before the failure is told.
                    self._post(f"/slots/{APART_SLOT}?action=erase", {}, min(timeout, self.ERASE_SECONDS))
                except (OSError, ValueError, http.client.HTTPException) as error:
                    # Its few tokens stay until the next question's prompt replaces them; said, not hidden.
                    print(f"[baxy-mind] the slot of the questions apart was not erased: {type(error).__name__}",
                          file=sys.stderr, flush=True)
        self.resident = None
        held = f"{ANSWER_HOLD}{self.slot}.bin"
        try:
            saved = int(self._post(f"/slots/{self.slot}?action=save", {"filename": held}, timeout).get("n_saved") or 0)
            self._advance()
        except (OSError, ValueError, http.client.HTTPException):
            saved = 0
        try:
            reply = self._post("/v1/chat/completions",
                               {**self._alternated(body), "id_slot": self.slot, "cache_prompt": False}, timeout)
            self._advance()
            return reply
        finally:
            if saved:
                try:
                    self._post(f"/slots/{self.slot}?action=restore", {"filename": held}, timeout)
                    self._advance()
                except (OSError, ValueError, http.client.HTTPException):
                    pass  # the next decision reads the conversation again
                if not self.remote:
                    try:
                        (self.slot_dir / held).unlink(missing_ok=True)
                    except OSError:
                        pass  # held by the server this moment: forget_set_aside removes it

    # ANSW2: the most an erase of the slot of the questions apart may wait (a few cells freed: milliseconds).
    ERASE_SECONDS = 5.0

    def _apart_slot(self) -> bool:
        """ANSW2: whether a question apart goes to its own slot (APART_SLOT): only on the mind's own server, and only when
        it says it has that slot (/props total_slots; read once, a failed read is asked again next time)."""
        if self.remote or self.slot != 0:
            return False
        if self._apart_slots is None:
            try:
                with urllib.request.urlopen(self._get("/props"), timeout=self._within(10.0)) as reply:
                    self._apart_slots = int(json.loads(reply.read()).get("total_slots") or 1)
            except (OSError, ValueError, http.client.HTTPException) as error:
                # Set aside as before this time (slow, never wrong), and said: a card answered late says why.
                print(f"[baxy-mind] /props not read ({type(error).__name__}): the question apart sets the conversation aside",
                      file=sys.stderr, flush=True)
                return False
        return self._apart_slots > APART_SLOT

    def _post(self, path: str, body: dict[str, Any], timeout: float) -> dict[str, Any]:
        request = urllib.request.Request(f"http://127.0.0.1:{self.port}{path}", data=json.dumps(body).encode("utf-8"),
                                         headers=self._headers())
        with self._open(request, timeout) as reply:
            return json.loads(reply.read())

    def tokenize(self, text: str) -> list[int]:
        """The model's tokens for a text, special tokens included (<tool_call> is one)."""
        self.wait_ready(self._within(600))
        request = urllib.request.Request(
            f"http://127.0.0.1:{self.port}/tokenize",
            data=json.dumps({"content": text, "parse_special": True}).encode("utf-8"),
            headers=self._headers(),
        )
        with self._open(request, 30) as reply:
            return list(json.loads(reply.read())["tokens"])

    # ---- the prompt prefix kept between starts (al máximo V1) -------------------------------------------------------
    # Every start re-read the tools and the system prompt (~44,600 tokens, 18.3 s in llama-server.log) and the App was
    # ready at ~22-23 s. The slot's state after the warm-up is saved with the server's own slot save (the vision's:
    # 42,910 tokens restored in 0.74 s) under a key of everything that makes that state; the next start restores it.

    def prefix_key(self, warm: Any) -> str:
        """The key of the slot's state after the warm-up: the requests that make it (``warm``: the tools, the installed
        applications among them, and the system prompt), the server's arguments but its address (context, KV cache
        types, projector…), the GGUF and the server binary (size and time: hashing 2.7 GB costs what is saved), the GGUF's
        SHA-256 the App verified (BAXY_MIND_LLM_GGUF_SHA256: the stock and the tuned model differ by 448 bytes and share
        every shape, QWB2) and the server's build as it tells it. With a remote server (BAXY_MIND_LLAMA_REMOTE) the GGUF and the binary here are
        not the ones it runs: the model it serves and its slot's context, as its /props tells them, are in the key too."""
        self.wait_ready(self._within(600))
        try:
            with urllib.request.urlopen(self._get("/props"), timeout=self._within(10)) as reply:
                props = json.loads(reply.read())
        except (OSError, ValueError, http.client.HTTPException):
            props = {}
        props = props if isinstance(props, dict) else {}
        keyed = self._settings if self._keyed_settings is None else self._keyed_settings
        identity = {"settings": keyed, "gguf": _stamp(self.gguf), "server": _stamp(self.server),
                    "gguf_sha256": os.environ.get("BAXY_MIND_LLM_GGUF_SHA256", "").strip(),
                    "build": str(props.get("build_info") or ""), "warm": warm}
        if self.remote:
            served = props.get("default_generation_settings")
            identity["served"] = {"model": props.get("model_path"),
                                  "n_ctx": served.get("n_ctx") if isinstance(served, dict) else None}
        return hashlib.sha256(json.dumps(identity, sort_keys=True, ensure_ascii=False).encode("utf-8")).hexdigest()[:32]

    def restore_prefix(self, key: str) -> dict[str, Any] | None:
        """The slot back to the state saved under ``key``, and the facts kept beside it; None when there is none or the
        server could not restore it (the warm-up then runs as always).

        Encargo 27 (flota 03-11): a remote server (BAXY_MIND_LLAMA_REMOTE) writes the state in its own --slot-save-path,
        on the other machine, and only the facts are in this folder: its restore is asked for without the file here
        (POST /slots/{id}?action=restore takes a name in that folder; a missing one is an error, and the warm-up then
        saves it there again). llama-server checks the file's shape, not that it holds this prefix
        (llama_state_seq_load_file, server-context.cpp:2957-3000 at b11609): the name is the key, which with a remote
        server names the model it serves (prefix_key), and the tokens restored must be the ones saved (SLOT_TOKENS);
        another count is another state, which is erased from the slot."""
        state = self.slot_dir / f"{PREFIX}{key}.slot"
        try:
            facts = json.loads(state.with_suffix(".json").read_text(encoding="utf-8"))
        except (OSError, ValueError):
            return None
        if not isinstance(facts, dict):
            return None
        saved = facts.pop(SLOT_TOKENS, None)
        if not (state.is_file() or (self.remote and isinstance(saved, int) and saved > 0)):
            return None
        self.resident = None
        try:
            reply = self._post(f"/slots/{self.slot}?action=restore", {"filename": state.name}, 120)
        except (OSError, ValueError, http.client.HTTPException):
            return None
        restored = int(reply.get("n_restored") or 0)
        if self.remote and restored > 0 and restored != saved:
            try:
                self._post(f"/slots/{self.slot}?action=erase", {}, 30)
            except (OSError, ValueError, http.client.HTTPException):
                pass  # the warm-up's prompt then differs from what the slot holds, and is read where it differs
            return None
        if restored <= 0:
            return None
        try:
            os.utime(state.with_suffix(".json"))  # the state used last: save_prefix keeps it (P0.9)
        except OSError:
            pass  # held this moment: the state was restored all the same
        return facts

    def save_prefix(self, key: str, facts: dict[str, Any]) -> bool:
        """The slot's state saved under ``key`` with ``facts`` beside it, and the state of one other key: the one saved
        or restored last; every other is removed (each is ~1 GB). Only the prefix may be in the slot: Mind.warm saves
        it before any turn. P0.9 (feria, 2026-10-27): with every other state removed, one start whose prefix had
        another key (its tools from a catalog that came late) cost the next usual start the whole prefix too (~30 s)."""
        state = self.slot_dir / f"{PREFIX}{key}.slot"
        kept = state.with_suffix(".json")
        # Saving only spares the next start the warm-up: a file of the folder another process holds this moment (a
        # scan of the state just written) never fails the warm-up itself (it was told to the App as a model that did
        # not start).
        try:
            kept.unlink(missing_ok=True)  # the facts are written last: a state cut halfway is never restored
            reply = self._post(f"/slots/{self.slot}?action=save", {"filename": state.name}, 120)
            tokens = int(reply.get("n_saved") or 0)
            saved = tokens > 0
            if saved:
                kept.write_text(json.dumps({**facts, SLOT_TOKENS: tokens}, ensure_ascii=False), encoding="utf-8")
        except (OSError, ValueError, http.client.HTTPException):
            saved = False
        keep = {state.name, kept.name} if saved else set()
        earlier = [other for other in self.slot_dir.glob(f"{PREFIX}*.json")
                   if other.name != kept.name and other.with_suffix(".slot").is_file()]
        if earlier:
            last = max(earlier, key=lambda other: (_stamp(str(other)) or [0, 0])[1])
            keep |= {last.name, last.with_suffix(".slot").name}
        for stale in self.slot_dir.glob(f"{PREFIX}*"):
            if stale.name not in keep:
                try:
                    stale.unlink(missing_ok=True)
                except OSError:
                    pass  # held this moment: the next save removes it
        return saved

    def forget_set_aside(self) -> bool:
        """Every slot state a vision question set aside (*.bin, which holds the person's conversation) is removed; the
        kept prefix (PREFIX, saved before any turn) stays. Whether none is left. At start, and when the person had BAXY
        forget everything or deleted every conversation (trace.forget): a question under way then loses its state and
        the next decision reads the conversation again."""
        left = False
        for stale in self.slot_dir.glob("*.bin"):
            try:
                stale.unlink(missing_ok=True)
            except OSError:
                left = True  # held by the server this moment
        return not left

    def forget_log(self) -> bool:
        """The last run's log (.1, kept at start), whose errors may quote the model's words, is removed on trace.forget;
        the running server's own log stays (its handle is open). Whether it is gone."""
        try:
            self._log_path().with_name(self.log_name + ".1").unlink(missing_ok=True)
        except OSError:
            return False
        return True

    def close(self) -> None:
        self._closing = True
        if self._process is not None and self._process.poll() is None:
            self._process.terminate()
            try:
                self._process.wait(5)
            except subprocess.TimeoutExpired:
                self._process.kill()


# The kept prefix's files in the slot folder: its state (.slot, never *.bin: start() removes those) and its facts (.json).
PREFIX = "baxy_prefix_"
# Beside the facts: the tokens the server saved in the state (its n_saved), which a restore must give back (n_restored).
SLOT_TOKENS = "slot_tokens"
# The slot's state set aside around a question apart from the conversation (ask_apart), as the App's vision does
# (baxy_vision_hold_<slot>.bin, LocalVisionEndpoint.HeldFile).
ANSWER_HOLD = "baxy_answer_hold_"
# ANSW2: the slot of the mind's own server the questions apart are asked in (slots(): -np 2 -kvu), slot 0 being the
# conversation's.
APART_SLOT = 1
# ANSW2 (RVANSW2 I1): the cells the server has beside the mind's context for the question apart (-c context + these): with
# -kvu both slots share the cells, so a conversation at the end of its context left the question none (llama.cpp b11609
# then purges the idle slot 0, server-context.cpp:1813, and the next decision reads the conversation again). A question
# apart is the exchange's two lines and a note (THEIR_ANSWER_ASKED: 400 characters of BAXY's words): 176 tokens measured.
APART_CELLS = 512

# w6-lat (2026-10-23): the KV cache's types, an option for an A/B over the default (q8_0 for K and V on every backend,
# see kv_types). BAXY_RENEW_KV is one type for both («q4_0») or «K,V» («q8_0,q4_0»).
# Qwen3.5-4B keeps K and V only in its 8 full-attention layers of 32 (4 KV heads × 256): 17 KiB per cell at q8_0, 9 at
# q4_0. uso-51 (2026-11-03, measured on the PC, INFORME_51.md): q4_0 reads and writes as fast as q8_0 and decided the
# same 30 practice cases with a 22k-token history (28 identical), but the decision gate (encargo 50) lost the close
# calls of «sin_cliente» with it: 11 of 25 right against 16 of q8_0, the same code, catalog and seeds, at 53,248 cells as
# at 86,016 (U33 5/5 → 0/5). llama.cpp measures K at 4 bits moving the output most (PR #7412: KL divergence 0.0365 for
# q4_0 K and V, 0.0010 for q8_0). So q8_0 stays. A mixed «q8_0,q4_0» cache has no fast kernel in this CUDA build
# (decode 27 → 15 tokens/s, with another load on the GPU).
KV_TYPES = ("f16", "q8_0", "q5_1", "q5_0", "q4_1", "q4_0")


# Encargo 8 (2026-11-02): on Vulkan (AMD and Intel GPUs) with 8 GB the KV cache was f16 with flash attention «auto»,
# because the q8_0 cache read the prefix 24 times slower than CUDA on an RX 7600. Two causes in ggml-vulkan.cpp at b11609:
# (1) «-fa on» forces flash attention, and a device that cannot run it (supports_op, FLASH_ATTN_EXT: no coopmat2 nor
# subgroup shuffle and vote) runs it on the CPU in silence; «auto» lets llama.cpp check it (llama-context.cpp
# resolve_fused_ops), which it can only do with an unquantized V (a quantized V forces it on, llama-context.cpp:4063);
# (2) a quantized K and V are dequantized inside the flash-attention shader for every block of queries on the paths AMD
# gets (scalar or coopmat1). uso-60 (2026-11-03, measured on that RX 7600 with -np 3 -kvu, INFORME_60.md): the f16 cache
# reads the history past the prefix at 527 tokens/s and q8_0 at 174, both decode at ~27, but the f16 one takes 4,460 MiB
# of the GPU at 53,248 cells, past the owner's 4 GB, and with the 48.8k-token prefix no f16 cache fits in them. So
# q8_0 on every backend (VULKAN_CONTEXT); f16 only when BAXY_RENEW_KV asks for it.


def kv_types(setting: str) -> tuple[str, str]:
    """The KV cache's (K, V) types from BAXY_RENEW_KV's text: empty, q8_0 and q8_0; one type, both; «K,V», each. Any
    other text fails the start with its cause (RuntimeError, as a pinned port in use)."""
    parts = [part.strip().lower() for part in setting.split(",")] if setting.strip() else ["q8_0"]
    if len(parts) == 1:
        parts *= 2
    if len(parts) != 2 or any(part not in KV_TYPES for part in parts):
        raise RuntimeError(f"BAXY_RENEW_KV {setting!r}: one of {', '.join(KV_TYPES)}, or two of them as «K,V»")
    return parts[0], parts[1]


def flash_attention(backend: str, kv: tuple[str, str]) -> str:
    """llama-server's «-fa»: «auto» on Vulkan with an f16 V, so llama.cpp checks the GPU runs the attention (kv_types);
    «on» otherwise (a quantized V needs it, and CUDA was measured so)."""
    return "auto" if backend == "vulkan" and kv[1] == "f16" else "on"


# uso-51 (2026-11-03, «aumentar el contexto»; the owner's budget: 4 GB of VRAM for all of BAXY, 4-5 GB of RAM): the
# prefix grew to 48,541 tokens (catalog of 2026-11-03), so 53,248 cells left the history ~1.1k tokens beside the turn.
# Measured on the PC (RTX 4060 Ti, b11609, this GGUF, the product's arguments; ft_v1/c5/INFORME_51.md): the server's
# dedicated memory is 4,000 MiB at 53,248 cells with q8_0; each cell more costs ~22 KiB with q8_0 and ~14 with q4_0
# (the cache, and ~4 KiB of compute buffer: flash attention reads a quantized cache through an f16 copy of one layer's K
# and V). The most cells inside 4 GB (4,096 MiB) for all of BAXY, the App's WebView2 included (~34 MiB of the GPU, as
# another WebView2 measured here), by cache and by where the output matrix is:
CUDA_CONTEXT = {("q8_0", True): 77824,    # 4,032 MiB: the default
                ("q8_0", False): 53248,   # 4,000 MiB with BAXY_RENEW_OUTPUT_CPU=0, as before
                ("q4_0", True): 122880,   # 4,040 MiB with BAXY_RENEW_KV=q4_0 (see KV_TYPES: not the default)
                ("q4_0", False): 86016}   # 4,032 MiB
# Qwen3.5-4B ties its output to the token embedding (token_embd.weight, Q6_K, 497 MiB): the input's copy is in RAM
# already, the output's was on the GPU. Kept on the CPU (llama.cpp's -ot/--override-tensor) it frees 496 MiB for 24k
# more cells: the RAM did not grow and the prompt reads as fast (prefix ~2,200-2,400 and history ~1,430 tokens/s), but
# each written token costs ~9 ms more (47 → 33 tokens/s at 70k with the GPU alone; the server had 8 logical processors).
# The decision gate stayed as with the output on the GPU (INFORME_51.md). The CPU kept 53,248, not measured, until ATR1
# (2026-11-11): with the routines' tools Completo's prefix is 51,417 tokens as the App measured it (ToolProfile.cs), and
# with a turn (mind.TURN_ROOM_TOKENS) 55,001; the next of the App's presets (LocalContext.Presets) holds it, and it is
# what a cache with no cells measured for it gets too.
CONTEXT = 61440
OUTPUT_ON_CPU = r"token_embd\.weight=CPU"
# uso-60 (2026-11-03, measured on an RX 7600 8 GB, b11609 Vulkan, -np 3 -kvu, this GGUF; ft_v1/c5/INFORME_60.md): llama.cpp
# counts 2,604 MiB of weights, 151 of recurrent state (three slots) and ~140 of compute on the GPU, and 17 KiB per q8_0
# cell. 61,440 cells take 3,916 MiB (3,830 seen by Windows with 53.7k of them in use), 9.1k tokens of history beside the
# prefix and the turn. A q8_0 cache past 1 GiB (62,464 cells or more) runs ~4 times slower here (the prompt read 1,054 →
# 258 tokens/s and the decode 32 → 18, the GPU's dedicated memory falling as the shared one grows): the cause inside
# ggml-vulkan is not isolated. The output matrix stays on the GPU (output_cpu): in RAM, as on CUDA, it read the prefix at
# 231 tokens/s against 901 and decoded at 13.5 against 27. An f16 cache keeps the 53,248 cells it had (4,460 MiB).
VULKAN_CONTEXT = {("q8_0", False): 61440,
                  ("f16", False): 53248}


def default_context(backend: str, kv: tuple[str, str], output_cpu: bool = False) -> int:
    """The server's context when BAXY_RENEW_CTX does not say it: on CUDA and Vulkan the cells measured to fit 4 GB with
    this cache (CUDA_CONTEXT, VULKAN_CONTEXT; with another cache, CONTEXT), CONTEXT on the CPU."""
    measured = {"cuda": CUDA_CONTEXT, "vulkan": VULKAN_CONTEXT}.get(backend, {})
    return measured.get((kv[0], output_cpu), CONTEXT) if kv[0] == kv[1] else CONTEXT


# VRAM4 (2026-11-12; the owner: «Baxi debe de funcionar en un hardware de 4 GB… Tiene que caber en 4 GB»): CUDA_CONTEXT's
# 4,032 MiB were measured as the server's own memory on a 16 GB card. A card of 4 GB in all has 3.3-3.6 GB free with
# Windows and a desktop open, the server asked for 77,824 cells and every layer all the same («-ngl 99», which stops
# llama.cpp's own fit: «n_gpu_layers already set by user to 99, abort»), and NVIDIA's driver on Windows gives what does
# not fit from the system's memory instead of failing («CUDA Sysmem Fallback Policy», on by default: «allows the CUDA
# application to use system RAM when VRAM is exhausted», https://nvidia.custhelp.com/app/answers/detail/a_id/5490, read
# 2026-11-12): a GTX 1050 Ti read the prefix at 62 → 47 tokens/s, 31-42 min, and the App gave up (INFORME_VRAM4.md).
# So with the context left to the mind («Automático») the cells follow the VRAM free when the server starts, as the
# server itself counts it (--list-devices): what the default cache takes on CUDA with the output matrix in RAM is a line
# over the cells (INFORME_51.md: 3,504 MiB at 53,248 cells, 4,032 at 77,824; INFORME_VRAM4.md §2 measures it again).
CARD_FIXED_MIB = 2360
CARD_CELL_MIB = (4032 - 3504) / (77824 - 53248)
# Left free beside the server: what a desktop takes and gives back while BAXY runs (INFORME_VRAM4.md §2).
CARD_MARGIN_MIB = 200
# The contexts tried, the App's presets (LocalContext.Presets) up to the automatic one: a start on a card whose free
# memory moves a little keeps the same cells, and with them the prefix kept on disk (prefix_key).
CARD_CONTEXTS = (32768, 45056, 53248, 61440, 65536, 77824)
# The App says here the cells the person's tool profile needs, its prompt and a turn (LocalContext.NeedsVariable).
CONTEXT_NEEDS_VARIABLE = "BAXY_RENEW_CTX_NEEDS"
# VRAM4D: and here, one of those needs: the profile's BAXY chose for this card on a start before (LocalContext.KeptVariable).
CONTEXT_KEPT_VARIABLE = "BAXY_RENEW_CTX_KEPT"
# VRAM4D (REV18 R18-2; the leader: «la tarjeta es corta si el perfil de fábrica no cabe ni con la tarjeta entera menos
# una reserva fija para Windows y el escritorio»): what Windows and the desktop keep of a card's memory beside BAXY. The
# most measured: 923 MiB in use with nothing of BAXY's on the PC's RTX 4060 Ti with its owner's desktop (INFORME_VRAM4B.md
# §3); a card of 4 GB in all leaves 3.3-3.6 GB free (INFORME_VRAM4.md §1), 500-800 MiB. Any figure from 217 to 2,263 MiB
# says the same of the cards sold (4 GB short; 6, 8 and more not); this one, the largest measured.
CARD_DESKTOP_MIB = 923
# VRAM5 (AUD1 F1): the same line on Vulkan, with its line's own placement: the output matrix on the GPU (output_cpu), one
# slot (slots), the projector on the CPU (on a card short of memory it never holds it, VISION_GPU_NEEDS_MIB). Measured by
# Windows on an RX 7600 (AMD3, 2026-11-09, INFORME_AMD3.md §3, b11609, VULKAN_PLAIN_VIDEO_MEMORY set, 46k tokens in use,
# the process's dedicated memory): 5,022 MiB at 61,440 cells and 4,878 at 53,248 (144 MiB per 8,192 cells, the 17 KiB of
# a q8_0 cell llama.cpp counts, uso-60, and its compute), 277 MiB less with one slot and 862 less with the projector on
# the CPU: 3,883 MiB at 61,440, 3,379 at 32,768. The 618-648 MiB the same process keeps in shared memory are the PC's RAM.
VULKAN_CARD_CELL_MIB = (5022 - 4878) / (61440 - 53248)
# VRAM5B (REV19 V-4): the PC's RAM a server that fits whole keeps as «Shared Usage» by itself (no spill): CUDA, 706 MiB
# (the PC, 2026-11-13, INFORME_VRAM5.md §1 F9); Vulkan, 618-648 MiB (AMD3 §3, above). Without source: own measurement.
SHARED_FITTED_MIB = {"cuda": 706, "vulkan": 648}
VULKAN_CARD_FIXED_MIB = 5022 - 277 - 862 - 61440 * VULKAN_CARD_CELL_MIB


# MOD5 (MOD2 §1, point 2): both lines were measured with the factory's model (Qwen3.5-4B Q4_K_M) alone, and another GGUF
# in the mind's engine was given them too: «cabe» for a model that does not fit, or the other way round. Its own header
# says what changes (gguf_shape: the weights the card keeps, the layers that keep a cache and how wide, the window of those
# that slide, a hybrid's recurrent state, the compute buffer), so another model's line is the measured one moved by the
# difference of the two estimates at the same cells: what llama.cpp counts the same way for both (the CUDA runtime beside
# it, the measured part the estimate leaves out: 109 MiB on the 4060 Ti, INFORME_MOD5.md §1) stays as measured. This is the
# header of the model the lines were measured with, as gguf_shape.read gives it: for it, and for one whose estimate differs
# by less than a MiB (the tuned model, the same tensors), nothing changes. Validated against what four models of MOD2's
# ladder took on a card at two contexts (INFORME_MOD5.md §1).
MEASURED_SHAPE = GgufShape(
    architecture="qwen35", layers=32, context_length=262144, embedding=2560, feed_forward=9216, full_cell_values=16384,
    sliding_cell_values=0, sliding_window=0, layer_cell_values=2048, recurrent_values=13172736,
    token_embedding_bytes=521472000, input_bytes=521472000, file_bytes=2740937888, tied=True, has_tools=True)


def model_delta_mib(context: int, backend: str, shape: GgufShape | None) -> float:
    """MOD5: what ``shape``'s model takes on the card at ``context`` cells beyond (or short of) the measured one's, MiB;
    0 with no shape (a header that could not be read, a remote server) or less than a MiB apart."""
    if shape is None:
        return 0.0
    in_ram = backend == "cuda"  # the output matrix: in RAM on CUDA (OUTPUT_ON_CPU), on the GPU on Vulkan (output_cpu)
    delta = (gguf_shape.gpu_bytes(shape, context, "q8_0", in_ram)
             - gguf_shape.gpu_bytes(MEASURED_SHAPE, context, "q8_0", in_ram)) / gguf_shape.MIB
    return delta if abs(delta) >= 1 else 0.0


def output_mib(shape: GgufShape | None = None) -> int:
    """VELX1: what the card takes more on CUDA with the output matrix on it than in RAM (OUTPUT_ON_CPU), MiB: a model that
    ties its output to the token embedding keeps a copy of it there (gguf_shape.gpu_bytes), the measured one's without a
    header (MEASURED_SHAPE: 498 by its header; 496 measured, INFORME_51.md and INFORME_C1650Y.md §3). None more for a
    model with an output matrix of its own: it is on the card either way."""
    shape = shape or MEASURED_SHAPE
    return math.ceil((shape.token_embedding_bytes or 0) / gguf_shape.MIB) if shape.tied else 0


def apart_mib(backend: str = "cuda", shape: GgufShape | None = None) -> int:
    """ANSW2 (RVANSW2 B1): what the second slot takes on the card beyond card_mib: one more sequence's recurrent state
    (f32, per sequence whatever -kvu shares: gguf_shape's recurrent_values, the measured model's 50.25 MiB; measured on the
    notebook's RTX 3060 Laptop at 77,824 cells, 4,514 → 4,564 MiB used, INFORME_ANSW2.md) and its APART_CELLS cells."""
    shape = shape or MEASURED_SHAPE
    cell = VULKAN_CARD_CELL_MIB if backend == "vulkan" else CARD_CELL_MIB
    return math.ceil(shape.recurrent_values * 4 / gguf_shape.MIB + APART_CELLS * cell)


def card_mib(context: int, backend: str = "cuda", shape: GgufShape | None = None) -> int:
    """The video memory the server takes at ``context`` cells of the default cache on ``backend`` (see CARD_FIXED_MIB;
    VRAM5: VULKAN_CARD_FIXED_MIB on Vulkan), with the model of ``shape`` (MOD5, model_delta_mib; the measured one's
    without it)."""
    delta = model_delta_mib(context, backend, shape)
    if backend == "vulkan":
        return math.ceil(VULKAN_CARD_FIXED_MIB + context * VULKAN_CARD_CELL_MIB + delta)
    return math.ceil(CARD_FIXED_MIB + context * CARD_CELL_MIB + delta)


def fit_card(free: int | None, automatic: int, needs: int | None, backend: str = "cuda",
             shape: GgufShape | None = None) -> tuple[int, bool]:
    """VRAM4: the cells an automatic context gets on a card with ``free`` MiB, and whether the server fits it whole.
    The automatic ones when they fit, or when the free memory is not known: nothing changes there. Else the most of
    CARD_CONTEXTS that fits and holds what the person's profile needs (``needs``; CONTEXT, which holds every profile,
    when the App did not say). When none fits, the fewest that hold it, not whole: the server starts as it did, and
    what it found goes to the App (LlmServer.card_short), which says the profile that does not fit and the one that
    does. Layers are not shared out with the processor here: llama.cpp's own fit does not act with the output matrix
    placed by hand («tensor_buft_overrides already set by user, abort», common/fit.cpp) and no split was measured."""
    if free is None or card_mib(automatic, backend, shape) + CARD_MARGIN_MIB <= free:
        return automatic, True
    holding = [cells for cells in CARD_CONTEXTS if (needs or CONTEXT) <= cells <= automatic]
    fitting = [cells for cells in holding if card_mib(cells, backend, shape) + CARD_MARGIN_MIB <= free]
    if fitting:
        return max(fitting), True
    return (min(holding) if holding else automatic), False


def card_short(total: int | None, automatic: int, factory: int | None, backend: str = "cuda",
               shape: GgufShape | None = None) -> bool | None:
    """VRAM4D: whether a card of ``total`` MiB in all is short: the factory's profile (``factory``, the first need the App
    gave) does not fit whole (fit_card) even in all of it but what the desktop keeps (CARD_DESKTOP_MIB). None when
    either is not known."""
    if total is None or factory is None:
        return None
    return not fit_card(total - CARD_DESKTOP_MIB, automatic, factory, backend, shape)[1]


def context_kept(environ: dict[str, str] | None = None) -> int | None:
    """VRAM4D: what CONTEXT_KEPT_VARIABLE says, the need of the profile BAXY chose for this card; None without one."""
    given = (os.environ if environ is None else environ).get(CONTEXT_KEPT_VARIABLE, "").strip()
    return int(given) if given.isdigit() and int(given) > 0 else None


def context_needs(environ: dict[str, str] | None = None) -> int | None:
    """What CONTEXT_NEEDS_VARIABLE says of the person's profile (its first figure), or None with nothing usable in it."""
    needs = context_needs_all(environ)
    return needs[0] if needs else None


def context_needs_all(environ: dict[str, str] | None = None) -> list[int]:
    """VRAM4B: every figure of CONTEXT_NEEDS_VARIABLE, separated by commas: the cells the profile needs and, only when
    the person never chose one (the factory's), the ones each smaller ready-made profile needs, largest first. ARR3: a
    profile the person chose comes with the smaller ones too (the App stands in for it on that start alone). Empty
    with anything unusable in it."""
    given = (os.environ if environ is None else environ).get(CONTEXT_NEEDS_VARIABLE, "").strip()
    parts = [part.strip() for part in given.split(",")] if given else []
    return [int(part) for part in parts] if parts and all(part.isdigit() and int(part) > 0 for part in parts) else []


# ARR4: and here «1» when the first of those needs is a profile the person chose (ToolProfile.Chosen), not the factory's.
CONTEXT_THEIRS_VARIABLE = "BAXY_RENEW_CTX_THEIRS"


def context_theirs(environ: dict[str, str] | None = None) -> bool:
    """ARR4: whether CONTEXT_THEIRS_VARIABLE says the first need is the person's own profile."""
    return (os.environ if environ is None else environ).get(CONTEXT_THEIRS_VARIABLE, "").strip() == "1"


def theirs_alone(free: int | None, automatic: int, needs: list[int], backend: str = "cuda",
                 shape: GgufShape | None = None) -> list[int]:
    """ARR4 (REVX1 A3-2: with Diario chosen and 3,400 MiB free, 1.5.4 started Diario at 45,056 cells without the margin,
    ARR3 Esencial at 32,768): the needs a start serves when the first is the person's own profile. Theirs alone, as 1.5.4
    gave it, wherever alone it starts, whole or without the margin (fit_profiles); the smaller ones after it (ARR3,
    VIVO23: Completo chosen on a 4 GB card, «BAXY no logra arrancar») only where alone it launches no server, its fewest
    cells taking more than is free (card_refused)."""
    cells = fit_profiles(free, automatic, needs[:1], backend, shape)[0]
    return needs[:1] if free is None or card_mib(cells, backend, shape) <= free else list(needs)


# VRAM4B: a test says here the VRAM free the start «measured», MiB, instead of asking the card (this process only; unset,
# nothing changes): a 4 GB card's first start, walked on a card with more.
CARD_FREE_TEST_VARIABLE = "BAXY_TEST_VRAM_FREE_MIB"
# VRAM4D: and here the card's whole memory, MiB (LlmServer._card_total).
CARD_TOTAL_TEST_VARIABLE = "BAXY_TEST_VRAM_TOTAL_MIB"
# VRAM5: and here «1» for an integrated GPU (LlmServer._card_integrated), «0» for a dedicated one.
CARD_INTEGRATED_TEST_VARIABLE = "BAXY_TEST_VRAM_INTEGRATED"
# VELX2: and here the card's memory no process holds (LlmServer._card_room), and what the started server holds on it
# (LlmServer._held_on_card). With the free memory said and these not, neither is known: start goes as before VELX2.
CARD_ROOM_TEST_VARIABLE = "BAXY_TEST_VRAM_ROOM_MIB"
CARD_HELD_TEST_VARIABLE = "BAXY_TEST_VRAM_HELD_MIB"
# VELX2: a server holds all its estimate on the card unless it holds less by more than this (LlmServer._spilled). The
# estimate errs high by 57-98 MiB for the models measured on a GTX 1650 (C1650Y §20) and 66-77 for the factory's (2,987-
# 2,998 against 3,064); a buffer that went to the PC's memory is the cache, the weights or the compute buffer, hundreds of
# MiB. Without source: own measurement.
CARD_SPILL_MIB = 256
# VRAM5 (AUD1 F5): an integrated GPU's memory is the PC's RAM, which Windows and the rest of BAXY use too. What they keep:
# Windows 11's own minimum, «RAM: 4 gigabyte (GB) or greater» (Microsoft, Windows 11 specifications,
# https://www.microsoft.com/windows/windows-11-specifications, read 2026-11-13), and all of BAXY's processes but the
# server's GPU memory, 3,748 MiB with its window and the voice loaded, measured on the PC on 2026-11-05 (INFORME_AUD1.md
# §2; it counts the server's own RAM too, so it errs on the side of less room).
WINDOWS_RAM_MIB = 4096
BAXY_RAM_MIB = 3748


def integrated_room(free: int | None) -> int | None:
    """VRAM5 (AUD1 F5): the memory an integrated GPU has for BAXY's server: what the device says free, but never more than
    the RAM installed leaves past Windows and the rest of BAXY (WINDOWS_RAM_MIB, BAXY_RAM_MIB); none on a PC without
    that much. As the device says when the RAM installed is not known."""
    installed = installed_memory_mb()
    if installed is None or free is None:
        return free
    return max(0, min(free, installed - WINDOWS_RAM_MIB - BAXY_RAM_MIB))


def fit_profiles(free: int | None, automatic: int, needs: list[int], backend: str = "cuda",
                 shape: GgufShape | None = None) -> tuple[int, bool, int]:
    """VRAM4B (the leader's decision on what VRAM4 left open; the owner: «Tiene que caber en 4 GB»): the cells of an
    automatic context on a card with ``free`` MiB when the App gave more than one need (the person never chose a tool
    profile: the factory's first, then each smaller ready-made one), whether the server fits whole, and which need
    they serve (its place in ``needs``). The first need that fits whole (fit_card) wins: a new install on a 4 GB card
    starts by itself in the profile the card holds. With none whole, the first whose fewest cells are no more than the
    free memory, without the margin; with none of those either, the first need's, not whole: start launches nothing."""
    tried: list[int | None] = list(needs) or [None]
    for place, need in enumerate(tried):
        cells, whole = fit_card(free, automatic, need, backend, shape)
        if whole:
            return cells, True, place
    for place, need in enumerate(tried):
        cells, _ = fit_card(free, automatic, need, backend, shape)
        if free is not None and card_mib(cells, backend, shape) <= free:
            return cells, False, place
    return fit_card(free, automatic, tried[0], backend, shape)[0], False, 0


# uso-51: a cut keeps at most this many tokens of history (Mind._fits), which the model re-reads in the decision that cut
# it (from the prefix's checkpoint on), inside the decision's REQUEST_SECONDS with its own reading and writing. Measured on
# the PC (b11609, history past the 48.5k-token prefix, INFORME_51.md): ~1,440 tokens/s with the GPU to itself (~4.3 s),
# 500-660 with another model on it (~10-12 s); the notebook's re-reads ran 1.1-1.6k tokens/s. uso-60 (the RX 7600,
# INFORME_60.md): 527 tokens/s on Vulkan with f16 and 174 with a quantized K, where 6,144 tokens would take ~35 s: 2,048
# there (~12 s).
REREAD_TOKENS = 6144
REREAD_TOKENS_SLOW = 2048


def reread_tokens(backend: str, kv: tuple[str, str]) -> int:
    """The most history a cut may leave on this backend with this cache (REREAD_TOKENS)."""
    return REREAD_TOKENS_SLOW if backend == "vulkan" and kv[0] != "f16" else REREAD_TOKENS


def slots(backend: str, apart: bool = True) -> list[str]:
    """llama-server's slots: ANSW2, two on one unified cache (-np 2 -kvu): the mind's (slot 0) and the one the questions
    apart are asked in (APART_SLOT, LlmServer.ask_apart), so the conversation's state is not written to disk and read back
    for a question of a few tokens; -kvu keeps one cache of -c cells for both, so slot 0 still has all of them (without it
    each slot would get half). One with ``apart`` false (external_model's engine: its translator answers /props itself,
    with one slot, and nothing is asked apart there). Vulkan keeps one (the question apart sets the conversation aside
    there, as before): what a second slot takes of an AMD card's memory is not measured, and its driver moved a buffer to
    shared memory with three (VRAM5, below). Before: one, the mind's (slot 0), on every backend. Vulkan had three on one unified cache
    («-np 3 -kvu»): measured on an RX 7600 (b11609, 2026-11-03, ft_v1/c5/AMD_TUKIPC_0311.md), with one or two slots the
    ~45k-token prefix read at 244 tokens/s and with three at 946. VRAM5 (AUD1 F1b): that was not the slots. With VUL1's
    VULKAN_PLAIN_VIDEO_MEMORY the same card read the same way with one slot (AMD3, 2026-11-09, INFORME_AMD3.md §3, the
    product's line: 1,176 against 1,182 tokens/s at 2k, 523 against 531 at 46k, 40.1 tokens/s written both ways) and took
    277 MiB less of its memory (4,745 against 5,022 MiB): the gap was which buffer the driver put in shared memory."""
    return ["-np", "2", "-kvu"] if apart and backend != "vulkan" else ["-np", "1"]


def cells(context: int, apart: bool = False) -> list[str]:
    """llama-server's cells: ``context`` (-c). ANSW2 (RVANSW2 I1): with the second slot (``apart``), -kvu shares one pool of
    cells, so the pool has APART_CELLS more and each slot is capped at ``context`` (--kv-unified-per-slot,
    server-context.cpp n_ctx_slot at b11609): the conversation's slot is refused past its context as before, and the
    question apart always finds its cells free."""
    return ["-c", str(context + APART_CELLS), "--kv-unified-per-slot", str(context)] if apart else ["-c", str(context)]


def batch_size(backend: str) -> int:
    """The tokens llama-server reads between two of its progress reports: its batch (-b; 2,048 by default, README.md:52 at
    b11609), 1,024 on Vulkan (read_batch)."""
    return 1024 if backend == "vulkan" else 2048


def read_batch(backend: str) -> list[str]:
    """llama-server's batch (-b) where a batch may take as long as a request may go without an advance (REQUEST_SECONDS):
    the server tells its progress once per batch (server-context.cpp:4313 at b11609), and 2,048 tokens, its default, take
    24 s at 85 tokens/s, what an RX 7600 on Vulkan reads with BAXY running beside it: a request still reading was given up
    on. At 1,024 the same run's requests and replies came out byte for byte the same, token probabilities included, in the
    same time (5 turns on the RX 7600, 2026-11-05): a batch is cut in ubatches of 512 either way (-ub, llama_decode), and
    context checkpoints depend on the ubatch and the messages, not on it (server-context.cpp:4008-4020). 512 cost time
    (1,918 tokens: 18 to 24 s against 16 s). On CUDA a batch takes under 2 s; the CPU is not measured."""
    return ["-b", str(batch_size(backend))] if backend == "vulkan" else []


# VUL1 (2026-11-09): ggml-vulkan asks first for video memory the processor can also see (DEVICE_LOCAL | HOST_VISIBLE |
# HOST_COHERENT), and only then for plain video memory (ggml_vk_create_buffer_device, ggml-vulkan-buffers.cpp:219-249 at
# b11609). That type is the whole VRAM only with Resizable BAR; without it, it is a 256 MiB window, and what AMD's
# driver gives on Windows to a buffer asked from it is system memory, counted to the process as «shared»
# (ggml-org/llama.cpp#30888, an RX 6950 XT, 2026-10-20; #27097, an RX 7900 XTX, 2026-08). Measured in the product on an
# RX 7600 without it (AMD3, INFORME_AMD3.md §2 and §4, the product's line and model): 1,161 MiB shared from the load,
# the 46,176-token prefix read at 274 → 118 tokens/s, 522 s the first start and 6-18 s a turn; with this variable 1,182
# → 531 tokens/s, 63 s and 1-5 s, the same reply. On an RTX 4060 Ti without it, on Vulkan (NVIDIA's driver; VUL1, 13
# rounds in turn, INFORME_VUL1.md §2), the variable moved neither the read (1,894 and 1,922 tokens/s at 46k) nor the
# memory (4,899 + 167 MiB both ways). With Resizable BAR on it is not measured. The engine reads it as set or not,
# whatever its value (getenv != nullptr, ggml-vulkan.cpp:4015-4016), and not at all on an integrated GPU (the «uma»
# branch comes first). From b12236 it looks for Resizable BAR itself, card by card (ggml-org/llama.cpp#31658, merged
# 2026-11-06): the variable goes out in the change that brings that engine, where it would still force every card.
VULKAN_PLAIN_VIDEO_MEMORY = "GGML_VK_DISABLE_HOST_VISIBLE_VIDMEM"
# VELX1: the packaged llama-server's CPU code is built with OpenMP (libomp.dll beside it), and ggml sets KMP_BLOCKTIME to
# 200 ms when nobody did (ggml/src/ggml-cpu/ggml-cpu.c:3907-3920 at b11609): after each piece of CPU work its threads go
# on spinning that long before they sleep («KMP_BLOCKTIME: Sets the time that a thread should wait, after completing the
# execution of a parallel region, before sleeping. Default: 200 milliseconds», https://openmp.llvm.org/design/Runtimes.html,
# read 2026-11-16). On a GPU a token has a piece of CPU work every 30-60 ms, so they never sleep and spin beside the view
# and the mind while the card works (ggml-org/llama.cpp discussion #3210: threads at 100 % with every layer offloaded).
# --poll does nothing in this build (only the threadpool without OpenMP reads it, ggml-cpu.c:3176-3312).
OMP_BLOCKTIME_VARIABLE = "KMP_BLOCKTIME"
GPU_BLOCKTIME = "0"


def server_environment(key: str, backend: str, environ: dict[str, str] | None = None) -> dict[str, str]:
    """The environment a llama-server of BAXY starts with (LlmServer._launch, external_model.Engine): this process's,
    and its key; on Vulkan also VULKAN_PLAIN_VIDEO_MEMORY, and on a GPU (VELX1) OpenMP's threads sleeping as soon as their
    work is done (GPU_BLOCKTIME), unless the person's environment already has them: theirs is left as it is."""
    environment = {**(os.environ if environ is None else environ), "LLAMA_API_KEY": key}
    if backend == "vulkan":
        environment.setdefault(VULKAN_PLAIN_VIDEO_MEMORY, "1")
    if backend in ("cuda", "vulkan"):
        environment.setdefault(OMP_BLOCKTIME_VARIABLE, GPU_BLOCKTIME)
    return environment


def _vision_args() -> list[str]:
    """PLAN_GENERAL A5 (measured 2026-10-21): the model's own projector, so the click's last stage can ask this server
    where a control is on a window without an accessible tree; the one slot's state is set aside meanwhile in the slot
    folder (_slot_dir). A question on the slot evicted the conversation, whose state (2 GB) the RAM prompt cache refused,
    and the next decision re-read it for 25 s; a second slot on a unified KV cache lost it too with this hybrid model
    (21 s). Saved and restored around the question: 1.35 s and 0.74 s for 42,910 tokens, then 17 tokens re-read. Where
    it runs is apart (projector_placement): it changes nothing in the slot's state, so it is not in the prefix's key."""
    projector = os.environ.get("BAXY_MIND_MMPROJ", "").strip()
    if not projector or not Path(projector).is_file():
        return []
    return ["--mmproj", projector]


# Uso-125 (2026-11-05): measured on the PC (RTX 4060 Ti, b11609 CUDA, c4c2 and its
# projector, 3840x2160 shrunk to 1280: 952 tokens): the image read in 0.5-1.0 s on the GPU against 8.4-16 s on the
# CPU, the same description quality by a blind judge (ft_v1/c5/tanda100/uso-125-vision.md). The projector takes 920 MiB
# of VRAM beside the server's 4,032 and leaves ~720 MiB of RAM. llama.cpp keeps it loaded for the server's life (it
# cannot be held on the GPU only while reading), so it goes there only where the VRAM free when the server starts holds
# both, with a margin: the most the server's cells take (CUDA_CONTEXT, VULKAN_CONTEXT, 4,096 MiB), the projector and
# 300 MiB. A 4 GB card keeps it on the CPU; 6 GB and up take it.
VISION_GPU_NEEDS_MIB = 4096 + 920 + 300
_DEVICE_MEMORY = re.compile(r"\((\d+) MiB, (\d+) MiB free\)")
# VRAM4D: the whole memory each server's last listing said, beside the free one (_free_vram_mib), for LlmServer._card_total.
_LISTED_TOTAL: dict[str, int] = {}


def _listed_devices(server: str) -> str | None:
    """What the server says with --list-devices, the same for CUDA and Vulkan, whatever the make; None when it cannot.
    VRAM5: with «-v» its log comes too (stderr), where ggml-vulkan says which device is integrated (listed_devices)."""
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0)
    try:
        ran = subprocess.run([server, "-v", "--list-devices"], capture_output=True, text=True, encoding="utf-8",
                             errors="replace", timeout=20, creationflags=flags)
    except (OSError, subprocess.SubprocessError):
        return None
    return (ran.stdout or "") + (ran.stderr or "")


# VRAM5 (AUD1 F6): one line per device of --list-devices, «  <name>: <description> (<total> MiB, <free> MiB free)»
# (common_print_available_devices, common/arg.cpp:1143-1160 at b11609), and ggml-vulkan's own line per device with -v,
# «ggml_vulkan: <index> = <description> (<driver>) | uma: <0|1> | …» (ggml_vk_print_gpu_info, ggml-vulkan.cpp:5164: uma
# is VK_PHYSICAL_DEVICE_TYPE_INTEGRATED_GPU, :5117), the index the one of its name «Vulkan<index>» (:16200). Measured on
# this PC (2026-11-13, b11609 Vulkan): the integrated Intel GPU first as «Vulkan0», uma 1, with some 15 GB «free»,
# and the NVIDIA card second: an integrated GPU's total and free are its share of the PC's RAM (the sum of its heaps,
# ggml-vulkan.cpp:15248-15268), and the first line was what the mind read.
_DEVICE_LINE = re.compile(r"^\s*(\S+): (.*) \((\d+) MiB, (\d+) MiB free\)\s*$", re.MULTILINE)
_VULKAN_UMA = re.compile(r"ggml_vulkan: (\d+) = .*\| uma: (\d)")


@dataclass(frozen=True)
class Device:
    """A device the server lists: its name for «-dev», its memory in MiB, and whether it is integrated (shares RAM)."""
    name: str
    total: int
    free: int
    integrated: bool = False
    # Whether its kind is known: a Vulkan device's only from ggml-vulkan's own line (CUDA lists no integrated ones).
    known: bool = True
    # VELX2: its description as listed («NVIDIA GeForce GTX 1650»), the name Windows gives the same card (card_room_mb).
    description: str = ""


def listed_devices(listed: str) -> list[Device]:
    """VRAM5: every device of a --list-devices output (with its -v log), in its order."""
    kinds = {f"Vulkan{index}": uma == "1" for index, uma in _VULKAN_UMA.findall(listed)}
    return [Device(name, int(total), int(free), kinds.get(name, False), name in kinds or not name.startswith("Vulkan"),
                   description.strip())
            for name, description, total, free in _DEVICE_LINE.findall(listed)]


def chosen_device(devices: list[Device]) -> Device | None:
    """VRAM5 (AUD1 F6): the device BAXY's server uses: of the dedicated ones, the one with the most memory (the first of
    them on a tie); an integrated one only when there is no dedicated one, as llama.cpp itself does (integrated GPUs only
    if no discrete one was found, src/llama.cpp:260-284 at b11609). With a device of unknown kind (another engine's log),
    the one with the least free (VRAM5B, REV19 V-6): an integrated one lists its share of the RAM as free and could pass
    for the largest, the first listed is the integrated one on a PC that has one, and llama.cpp runs on a discrete one
    whatever the order; the least free is never more than the device used has. None with no device."""
    if any(not device.known for device in devices):
        # and the least total too, so a card short in all is never taken for one with room (card_short)
        least = min(devices, key=lambda device: device.free)
        return Device(least.name, min(device.total for device in devices), least.free, False, False, least.description)
    dedicated = [device for device in devices if not device.integrated] or devices
    return max(dedicated, key=lambda device: device.total) if dedicated else None


# VRAM5: what each server's last listing said: its devices, for «-dev» (device_args) and the integrated one (F5).
_LISTED_DEVICES: dict[str, list[Device]] = {}


def _free_vram_mib(server: str) -> int | None:
    """The VRAM free on the device the server uses (chosen_device), as the server itself counts it; None when it does
    not say."""
    devices = listed_devices(_listed_devices(server) or "")
    device = chosen_device(devices)
    if device is not None:
        _LISTED_TOTAL[server] = device.total
        _LISTED_DEVICES[server] = devices
    else:
        _LISTED_TOTAL.pop(server, None)
        _LISTED_DEVICES.pop(server, None)
    return device.free if device is not None else None


def device_args(server: str) -> list[str]:
    """VRAM5 (AUD1 F6, R18-15): «-dev <name>» of the device measured (chosen_device) when the server listed more than one,
    so the memory measured is the memory used: llama-server's -dev takes «a comma-separated list of devices to use for
    offloading» and the projector «follows --device» (llama-server --help at b11609). With one device the command is as
    it was; with none listed, nothing."""
    devices = _LISTED_DEVICES.get(server, [])
    device = chosen_device(devices)
    known = all(listed.known for listed in devices)
    return ["-dev", device.name] if device is not None and len(devices) > 1 and known else []


def device_integrated(server: str) -> bool:
    """VRAM5 (AUD1 F5): whether the device the server's last listing chose is integrated: what it holds is the PC's RAM."""
    device = chosen_device(_LISTED_DEVICES.get(server, []))
    return device is not None and device.integrated


def computes_on_processor(server: str, backend: str, layers: str) -> bool | None:
    """N9 (L5): whether the model runs on the processor: a folder with no GPU backend or no layers on the GPU, or a
    server that lists no device («(none)»: a CUDA folder on a PC with no NVIDIA, which runs on the CPU in silence). None
    when it does not say."""
    if backend == "cpu" or layers.strip() == "0":
        return True
    listed = _listed_devices(server)
    if listed is None or "Available devices" not in listed:
        return None
    return _DEVICE_MEMORY.search(listed) is None


def progress_facts(server: LlmServer) -> dict[str, Any]:
    """What a progress line says beside its tokens (uso 84), each only when known: the seconds left and the processor."""
    facts: dict[str, Any] = {}
    if server.prefix_left is not None:
        facts["secondsLeft"] = server.prefix_left
    if server.on_processor is not None:
        facts["onProcessor"] = server.on_processor
    return facts


def projector_placement(server: str, backend: str, measured: tuple[int | None] | None = None) -> list[str]:
    """Where the projector reads an image: on the GPU when the VRAM really free holds it (see VISION_GPU_NEEDS_MIB), on
    the CPU otherwise, or with BAXY_VISION_OFFLOAD=0; nothing without a projector. ``measured`` holds the VRAM free when
    this start already asked the server for it (LlmServer.start): one process less."""
    if not _vision_args():
        return []
    if backend == "cpu" or os.environ.get("BAXY_VISION_OFFLOAD", "").strip() == "0":
        return ["--no-mmproj-offload"]
    free = measured[0] if measured else _free_vram_mib(server)
    return ["--mmproj-offload"] if free is not None and free >= vision_gpu_needs_mib() else ["--no-mmproj-offload"]


def vision_gpu_needs_mib() -> int:
    """The VRAM free the projector needs beside the server: what the App works out for the context the server starts with
    (BAXY_VISION_GPU_NEEDS_MIB, LocalContext from ModelMemory: the server's estimate, the projector's and the same 300 MiB),
    or with nothing given, VISION_GPU_NEEDS_MIB, the default context's."""
    given = os.environ.get("BAXY_VISION_GPU_NEEDS_MIB", "").strip()
    return int(given) if given.isdigit() and int(given) > 0 else VISION_GPU_NEEDS_MIB


def _slot_dir() -> Path:
    """The server's --slot-save-path: BAXY_VISION_SLOT_DIR, where the App's vision sets the slot's state aside, or the
    same folder the App gives it (MindRuntimeDiscovery) when the vision is off."""
    held = os.environ.get("BAXY_VISION_SLOT_DIR", "").strip()
    return Path(held) if held else Path(os.environ.get("LOCALAPPDATA", ".")) / "BAXY" / "renew" / "slots"


def _stamp(path: str) -> list[int] | None:
    """A file's size and modification time, or None when it is not there."""
    try:
        status = os.stat(path)
    except OSError:
        return None
    return [status.st_size, status.st_mtime_ns]


# The llama-server builds the mind may start, by the SHA-256 of their files (00_IDENTIDAD: no piece changes in silence).
BUILDS = Path(__file__).with_name("data") / "llama_server.v1.json"


def declared_build(server: str, builds: Path = BUILDS) -> str:
    """The name of the declared build (data/llama_server.v1.json) that ``server`` is: each file the declaration names,
    in the folder of the given llama-server.exe, with that build's SHA-256. w11-llama (2026-10-25): the product ran
    whatever BAXY_MIND_LLAMA_SERVER named, unhashed; the registration's hash (MindRuntimeDiscovery) was of a server the
    launcher overrode, and of the 10 KB launcher only, while llama.cpp's code lives in its DLLs. RuntimeError names
    the files that match no build, or says the folder mixes builds."""
    declaration = json.loads(builds.read_text(encoding="utf-8"))
    path = Path(server)
    if path.name.lower() != "llama-server.exe":
        raise RuntimeError(f"BAXY_MIND_LLAMA_SERVER is not a llama-server.exe: {server}")
    actual: dict[str, str | None] = {}
    for name in declaration["files"]:
        try:
            actual[name] = hashlib.sha256((path.parent / name).read_bytes()).hexdigest()
        except OSError:
            actual[name] = None
    for build, entry in declaration["builds"].items():
        if entry["sha256"] == actual:
            return build
    unknown = [f"{name} {digest[:12] if digest else 'missing'}" for name, digest in actual.items()
               if digest is None or all(entry["sha256"][name] != digest for entry in declaration["builds"].values())]
    detail = ", ".join(unknown) if unknown else "its files belong to different builds"
    raise RuntimeError(f"llama-server not declared in {builds.name}: {server} ({detail})")


def declared_backend(server: str, build: str, builds: Path = BUILDS) -> str:
    """The GPU backend the folder of ``server`` computes on: the one of ``build``'s declared backends (data/
    llama_server.v1.json, «backends») whose DLL is there, with its SHA-256; «cpu» when none is. Encargo 8 (2026-11-02):
    the backend's DLL was not compared, and the settings (LlmServer) depend on it. A folder with two of them does not
    start: llama.cpp loads both and computes on the first that sees the GPU (CUDA's on NVIDIA, Vulkan's elsewhere), so
    the settings could be the other backend's."""
    declared = json.loads(builds.read_text(encoding="utf-8"))["builds"][build].get("backends", {})
    folder = Path(server).parent
    present: list[str] = []
    for name, files in declared.items():
        for file, digest in files.items():
            path = folder / file
            if not path.is_file():
                continue
            with open(path, "rb") as data:
                actual = hashlib.file_digest(data, "sha256").hexdigest()
            if actual != digest:
                raise RuntimeError(f"llama-server's {file} {actual[:12]} is not {build}'s: {server}")
            present.append(name)
    if len(present) > 1:
        raise RuntimeError(f"llama-server has two GPU backends ({', '.join(present)}), keep one: {server}")
    return present[0] if present else "cpu"


# PRV1 (revisión de privacidad 2026-11-09, PRIV-04): llama-server started with no key, on the loopback, and by default
# «the server reflects any Origin header back with credentials allowed» (llama.cpp, tools/server/README.md, «CORS»,
# read 2026-11-09): a page open in any browser of this PC, or another program, could ask the model, and read or erase
# the slot that holds the person's conversation (/slots, --slot-save-path). The server takes a key, «--api-key KEY: API
# key to use for authentication … (env: LLAMA_API_KEY)», and then answers 401 «Invalid API Key» to a request without
# it; only /health is public (the same README). One key at random for each start of BAXY: the App makes it and gives it
# to the mind and to its own vision calls (BAXY_MIND_LLAMA_KEY, MindRuntimeDiscovery); a mind started without the App
# makes its own. It reaches the server in its environment, never on its command line, which other programs can read.
KEY_VARIABLE = "BAXY_MIND_LLAMA_KEY"


def server_key(environ: dict[str, str] | None = None) -> str:
    source = os.environ if environ is None else environ
    return source.get(KEY_VARIABLE, "").strip() or secrets.token_urlsafe(32)


def authorization(key: str) -> dict[str, str]:
    return {"Authorization": f"Bearer {key}"}


def _pinned_port() -> int | None:
    """BAXY_MIND_LLAMA_PORT when set; None when not (a free port is taken). Review 2026-10-22: a pinned port in use
    fails the start with its cause; another port taken in silence left the core's vision pointing at the pinned one."""
    try:
        port = int(os.environ.get("BAXY_MIND_LLAMA_PORT", ""))
    except ValueError:
        return None
    with socket.socket() as probe:
        try:
            probe.bind(("127.0.0.1", port))
        except OSError as error:
            raise RuntimeError(f"BAXY_MIND_LLAMA_PORT {port} is in use on the loopback: {error}") from error
    return port


def _remote_port() -> int | None:
    """BAXY_MIND_LLAMA_REMOTE: the loopback port of a remote llama-server's tunnel (measurement only); None when unset."""
    value = os.environ.get("BAXY_MIND_LLAMA_REMOTE", "").strip()
    if not value:
        return None
    try:
        return int(value)
    except ValueError as error:
        raise RuntimeError(f"BAXY_MIND_LLAMA_REMOTE is not a port: {value}") from error


def _mind_slot(remote: int | None) -> int:
    """BAXY_MIND_SLOT: the mind's slot on a shared remote server (measurement only); 0 when unset. Another slot needs
    BAXY_MIND_LLAMA_REMOTE: the mind's own server is not shared (slot 0 is the conversation's; slot 1, where it fits, the
    questions apart: ANSW2)."""
    value = os.environ.get("BAXY_MIND_SLOT", "").strip()
    if not value:
        return 0
    if not value.isdigit():
        raise RuntimeError(f"BAXY_MIND_SLOT is not a slot number: {value}")
    if int(value) and remote is None:
        raise RuntimeError(f"BAXY_MIND_SLOT {value} needs BAXY_MIND_LLAMA_REMOTE: the mind's own server is not shared")
    return int(value)


def _free_port() -> int:
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        return probe.getsockname()[1]
