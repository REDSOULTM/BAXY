"""ARR6 (VIVO56, 2026-11-29, the 1650): the first start of a new profile loaded the model in 2 min 55 s from a cold hard
disk, and its first batch of 2,048 tokens did not come in the 120 s that followed (warm, 23 s): the mind took the start
for a hung one (PREFIX_STALL_S), the App said «dejó de avanzar antes de terminar» and relaunched it. A window with no
progress in which the server still worked (its own page faults, memory.page_faults) is no stall; a server that touches
nothing is cut as before.

The clock is simulated (llm_server.time.monotonic), the stream is scripted (_stream drives the read's _Advance with each
line: None for an SSE ping, b11609's every 30 s) and so are the server's page faults: no socket, no sleep."""
from __future__ import annotations

import subprocess
import sys
import time
import types
from typing import Any, Callable

import pytest

from baxy_mind import llm_server
from baxy_mind.llm_server import LlmServer

LOADED_S = 180.0  # the server started at 0 and its model came up 2 min 55 s later (VIVO56), the stream right after
PING_S = 30.0  # sse_ping_interval at b11609
BATCH = 2048
TOTAL = 4 * BATCH


class _Clock:
    def __init__(self, now: float) -> None:
        self.now = now

    def monotonic(self) -> float:
        return self.now


class _Process:
    """The server's process as the mind holds it (subprocess.Popen): alive, with a handle."""
    _handle = 4242

    def poll(self) -> None:
        return None


def _progress(processed: int, spent_s: float) -> dict[str, Any]:
    return {"choices": [{"index": 0, "finish_reason": None, "delta": {"role": "assistant", "content": None}}],
            "prompt_progress": {"total": TOTAL, "cache": 0, "processed": processed, "time_ms": int(spent_s * 1000)}}


REPLY = {"choices": [{"index": 0, "finish_reason": "length", "message": {"role": "assistant", "content": "H"}}],
         "usage": {"prompt_tokens": TOTAL, "completion_tokens": 1}}


def _read(monkeypatch: pytest.MonkeyPatch, lines: list[tuple[float, dict[str, Any] | None]],
          faults: Callable[[float], int | None], on_working: Callable[[], None] | None = None,
          told: list[tuple[int, int]] | None = None, remote: bool = False,
          ) -> tuple[LlmServer, _Clock, dict[str, Any] | None, BaseException | None]:
    """read_prefix over ``lines`` (seconds since the server started, the chunk or None for a ping), the server having
    faulted ``faults(seconds)`` pages by then. Returns the server, the clock where the read ended, its reply or error."""
    clock = _Clock(LOADED_S)
    monkeypatch.setattr(llm_server, "time", types.SimpleNamespace(
        monotonic=clock.monotonic, perf_counter=time.perf_counter, sleep=lambda _s: None, time=time.time))
    # raising=False: before ARR6 the mind read no page faults, and this stands for none.
    monkeypatch.setattr(llm_server, "page_faults", lambda handle: faults(clock.now), raising=False)
    monkeypatch.setattr(LlmServer, "_read_device", lambda self: None)
    server = LlmServer("model.gguf", "llama-server.exe")
    server._process = _Process()
    server.remote = remote
    server._ready.set()

    def stream(body: dict[str, Any], timeout: float, on_text: Any, watch: Any = None) -> dict[str, Any]:
        for at, chunk in lines:
            clock.now = at
            watch(chunk)
        return REPLY

    monkeypatch.setattr(server, "_stream", stream)
    args: dict[str, Any] = {} if on_working is None else {"on_working": on_working}
    try:
        reply = server.read_prefix({"messages": [{"role": "user", "content": "hola"}], "max_tokens": 1},
                                   (lambda done, total: told.append((done, total))) if told is not None else None, **args)
        return server, clock, reply, None
    except TimeoutError as error:
        return server, clock, None, error


def _pings(start: float, end: float) -> list[tuple[float, None]]:
    lines, at = [], start + PING_S
    while at < end:
        lines.append((at, None))
        at += PING_S
    return lines


FIRST_S = 200.0  # the first batch on that cold start: past PREFIX_STALL_S (120 s), against 23 s warm
COLD = (_pings(LOADED_S, LOADED_S + FIRST_S)
        + [(LOADED_S + FIRST_S + 25.0 * step, _progress(BATCH * (step + 1), FIRST_S + 25.0 * step)) for step in range(4)])


HUNG = _pings(LOADED_S, LOADED_S + 900.0)  # no progress ever: only its pings


def _reading(at: float) -> int:
    """A server reading its disk all through its first batch: 2,000 pages every ping (8 MiB in 30 s)."""
    return 10_000 + int((at - LOADED_S) / PING_S * 2000)


def test_a_cold_first_batch_past_the_stall_window_is_waited_for_while_the_server_works(monkeypatch) -> None:
    told: list[tuple[int, int]] = []
    server, clock, reply, error = _read(monkeypatch, COLD, _reading, told=told)
    assert error is None, f"cut {clock.now - LOADED_S:.0f} s into the read: {error}"
    assert reply == REPLY
    assert told == [(BATCH * (step + 1), TOTAL) for step in range(4)]


def test_each_window_the_server_worked_in_is_told_to_the_app(monkeypatch) -> None:
    working: list[int] = []
    server, clock, reply, error = _read(monkeypatch, COLD, _reading, lambda: working.append(1))
    assert error is None and reply == REPLY
    # The App was told at each window it worked in (its own 600 s window starts again), and the trace can say how many:
    # one, the window that ended 150 s into a first batch of 200 s.
    assert len(working) == server.prefix_worked == 1


def test_a_hung_server_that_touches_nothing_is_still_cut_where_it_was(monkeypatch) -> None:
    # The same read, but the server touches no page after its load (a driver that hung): only its pings come.
    server, clock, reply, error = _read(monkeypatch, HUNG, lambda at: 10_000)
    assert isinstance(error, TimeoutError) and "read nothing more" in str(error)
    # As before ARR6: at the first ping past PREFIX_STALL_S, 150 s into the read.
    assert clock.now - LOADED_S == 150.0
    assert getattr(server, "prefix_worked", 0) == 0


def test_a_few_faults_from_its_pings_are_no_work(monkeypatch) -> None:
    # A hung server's HTTP thread still answers with pings: a few pages, far under WORK_PAGES, are no advance.
    server, clock, reply, error = _read(monkeypatch, HUNG, lambda at: 10_000 + int((at - LOADED_S) / PING_S) * 8)
    assert isinstance(error, TimeoutError) and clock.now - LOADED_S == 150.0


def test_a_server_that_worked_and_then_hung_is_cut_one_window_later_at_most(monkeypatch) -> None:
    hangs_at = LOADED_S + 60.0
    server, clock, reply, error = _read(monkeypatch, HUNG, lambda at: _reading(min(at, hangs_at)))
    assert isinstance(error, TimeoutError)
    # The window that ended at 150 s saw the work of its first 60 s; the next one saw none: cut at the first ping past it.
    assert clock.now - LOADED_S == 300.0
    assert server.prefix_worked == 1


def test_unread_faults_leave_the_stall_window_as_it_was(monkeypatch) -> None:
    # No count (a remote server, or Windows said nothing): the read ends at the stall, as before.
    server, clock, reply, error = _read(monkeypatch, HUNG, lambda at: None)
    assert isinstance(error, TimeoutError) and clock.now - LOADED_S == 150.0


def test_a_count_that_wraps_past_its_dword_still_reads_as_work(monkeypatch) -> None:
    # PageFaultCount is a DWORD: on a server that faulted 2**32 pages the count starts again from 0.
    server, clock, reply, error = _read(monkeypatch, COLD, lambda at: (2 ** 32 - 1000 + _reading(at)) % 2 ** 32)
    assert error is None and reply == REPLY


def test_a_remote_server_has_no_count_and_is_cut_at_the_stall(monkeypatch) -> None:
    # Its process is not this mind's: whatever pages some process faults here say nothing of it.
    server, clock, reply, error = _read(monkeypatch, HUNG, _reading, remote=True)
    assert isinstance(error, TimeoutError) and clock.now - LOADED_S == 150.0


def test_work_without_progress_is_waited_for_four_windows_in_a_row_at_most(monkeypatch) -> None:
    # A server that faults without end and never says a token (a PC short of RAM reading the same pages again): it has
    # WORK_WINDOWS windows, and the next one ends it as a stall, far under the ceiling (1,800 s).
    server, clock, reply, error = _read(monkeypatch, HUNG, _reading)
    assert isinstance(error, TimeoutError) and "read nothing more" in str(error)
    assert server.prefix_worked == llm_server.WORK_WINDOWS == 4
    assert clock.now - LOADED_S == 150.0 * 5
    # Every window with no progress is kept for the trace: four taken as work, the last one not.
    assert [counted for _, _, counted in server.prefix_windows] == [True, True, True, True, False]
    assert all(touched and touched >= llm_server.WORK_PAGES for _, touched, _ in server.prefix_windows)


def test_a_read_that_fails_before_streaming_keeps_no_windows_of_the_read_before(monkeypatch) -> None:
    # RVAA159 B1: a first read that had windows, then one whose wait for the server fails (relaunched and dead) before
    # _stream: what the trace reads for this one must be its own, not the windows of the read before.
    server, clock, reply, error = _read(monkeypatch, HUNG, _reading)
    assert server.prefix_worked == 4 and server.prefix_windows

    def gone(_within: float) -> None:
        raise TimeoutError("the server did not come up")

    monkeypatch.setattr(server, "wait_ready", gone)
    with pytest.raises(TimeoutError):
        server.read_prefix({"messages": [{"role": "user", "content": "hola"}], "max_tokens": 1})
    assert server.prefix_worked == 0
    assert server.prefix_windows == []


def test_the_windows_count_again_after_each_progress(monkeypatch) -> None:
    # Two slow batches of 400 s each, the server working all through them: each one has its own windows.
    lines = (_pings(LOADED_S, LOADED_S + 400.0) + [(LOADED_S + 400.0, _progress(BATCH, 400.0))]
             + _pings(LOADED_S + 400.0, LOADED_S + 800.0) + [(LOADED_S + 800.0, _progress(TOTAL, 800.0))])
    server, clock, reply, error = _read(monkeypatch, lines, _reading)
    assert error is None and reply == REPLY
    assert server.prefix_worked == 4  # two in each batch


def test_the_ceiling_still_ends_a_read_that_works_forever(monkeypatch) -> None:
    monkeypatch.setattr(LlmServer, "PREFIX_CEILING_S", 600.0)
    server, clock, reply, error = _read(monkeypatch, HUNG, _reading)
    assert isinstance(error, TimeoutError) and "not read in 600 s" in str(error)
    assert 600.0 < clock.now - LOADED_S <= 630.0


def test_the_warm_up_tells_the_working_windows_and_traces_them(tmp_path) -> None:
    from baxy_mind.mind import Mind

    class Server(LlmServer):
        render = None  # no template read: the format the mind was measured with

        def __init__(self) -> None:
            super().__init__("model.gguf", "llama-server.exe")

        def thinking_close(self) -> None:
            return None

        def tokenize(self, text: str) -> list[int]:
            return [248058]

        def prefix_key(self, warm) -> str:
            return "key"

        def restore_prefix(self, key: str) -> None:
            return None

        def save_prefix(self, key: str, facts: dict) -> bool:
            return True

        def read_prefix(self, body: dict, on_progress=None, on_working=None) -> dict:
            on_working()
            self.prefix_worked, self.prefix_windows = 1, [(150.0, 9000, True)]
            on_progress(BATCH, TOTAL)
            return REPLY

    mind = Mind(Server(), tmp_path / "turns.jsonl")
    mind.tools = []
    working: list[int] = []
    mind.warm(lambda done, total: None, on_working=lambda: working.append(1))
    assert working == [1]
    assert '"worked": 1' in (tmp_path / "turns.jsonl").read_text(encoding="utf-8")


def test_a_read_that_ends_in_a_stall_traces_what_its_windows_saw(tmp_path) -> None:
    # RVARR6 (2): the start that fails says in the trace what each window with no progress touched.
    from baxy_mind.mind import Mind

    class Server(LlmServer):
        render = None

        def __init__(self) -> None:
            super().__init__("model.gguf", "llama-server.exe")

        def thinking_close(self) -> None:
            return None

        def tokenize(self, text: str) -> list[int]:
            return [248058]

        def prefix_key(self, warm) -> str:
            return "key"

        def restore_prefix(self, key: str) -> None:
            return None

        def read_prefix(self, body: dict, on_progress=None, on_working=None) -> dict:
            self.prefix_worked, self.prefix_windows = 1, [(150.0, 9000, True), (300.0, 0, False)]
            raise TimeoutError("the server read nothing more of the prompt in 120 s")

    mind = Mind(Server(), tmp_path / "turns.jsonl")
    mind.tools = []
    with pytest.raises(TimeoutError):
        mind.warm(lambda done, total: None)
    trace = (tmp_path / "turns.jsonl").read_text(encoding="utf-8")
    assert '"failed": "TimeoutError"' in trace and '"windows": [[150.0, 9000, true], [300.0, 0, false]]' in trace


@pytest.mark.skipif(sys.platform != "win32", reason="GetProcessMemoryInfo")
def test_page_faults_count_what_a_process_touches() -> None:
    from baxy_mind.memory import page_faults

    child = subprocess.Popen([sys.executable, "-I", "-c", "import sys; sys.stdin.read(1); b = b'x' * (64 << 20); "
                              "sys.stdout.write('t'); sys.stdout.flush(); sys.stdin.read(1)"],
                             stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    try:
        before = page_faults(int(child._handle))
        child.stdin.write(b"g")
        child.stdin.flush()
        assert child.stdout.read(1) == b"t"
        after = page_faults(int(child._handle))
        assert before is not None and after is not None
        assert after - before >= (64 << 20) // 4096  # 64 MiB of 4 KiB pages, each faulted once
    finally:
        try:
            child.stdin.write(b"e")
            child.stdin.close()
        except OSError:
            pass  # the child already ended: the assertion above says why
        try:
            child.wait(30)
        except subprocess.TimeoutExpired:  # wait raises, it never returns None: what the test opened, it closes (RVAA159)
            child.kill()
            child.wait(30)
        child.stdout.close()
