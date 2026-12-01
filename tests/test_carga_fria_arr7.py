"""ARR7 (VIVO55, ARR6's p5l, 2026-11-29, the 1650): a cold start whose model was still loading at 600 s was cut there
(LlmServer._wait_health's fixed deadline, and wait_ready(600) from the catalog.configure), and the person read «dejó de
avanzar antes de terminar» while the server had read 3.1 GB of the model and faulted a million pages in the 140 s before.
A load is still cut no earlier than it was (600 s from its launch); past it, it goes on only while the server it
launched read its disk (memory.read_bytes) or touched pages (memory.page_faults) in the last window (LOAD_WINDOW_S), up
to a ceiling (LOAD_CEILING_S) with no cause the App would say falsely. A server that does neither is cut as before.

The clock is simulated (llm_server.time: each sleep of _wait_health's loop moves it), /health is scripted (503 «Loading
model» until the load is done, then 200) and so are the server's own counters: no socket, no server."""
from __future__ import annotations

import re
import subprocess
import sys
import tempfile
import threading
import time
import types
from pathlib import Path
from typing import Any, Callable

import pytest

from baxy_mind import llm_server
from baxy_mind.llm_server import LlmServer

MIB = 1 << 20


class _Clock:
    def __init__(self) -> None:
        self.now = 0.0
        self.seen: list[tuple[float, int]] = []  # (when, the windows told so far) at each pause of the loop
        self.server: LlmServer | None = None

    def monotonic(self) -> float:
        return self.now

    def sleep(self, seconds: float) -> None:
        if self.server is not None:
            self.seen.append((self.now, getattr(self.server, "_load_worked", 0)))
        self.now += seconds


class _Process:
    """A server's process as the mind holds it (subprocess.Popen): its handle, and whether it exited."""

    def __init__(self, handle: int, clock: _Clock, exits_at: float | None = None) -> None:
        self._handle = handle
        self.clock = clock
        self.exits_at = exits_at
        self.returncode: int | None = None

    def poll(self) -> int | None:
        if self.exits_at is not None and self.clock.now >= self.exits_at:
            self.returncode = 1
        return self.returncode


class _Health:
    def __init__(self, status: int) -> None:
        self.status = status

    def __enter__(self) -> "_Health":
        return self

    def __exit__(self, *args: Any) -> None:
        return None


Counter = Callable[[int, float], "int | None"]  # (the process's handle, seconds since the launch) → its count


def _load(monkeypatch: pytest.MonkeyPatch, ready_at: float | None, pages: Counter, reads: Counter, *,
          remote: bool = False, exits_at: float | None = None, relaunched: Callable[[_Clock], _Process] | None = None,
          ) -> tuple[LlmServer, _Clock]:
    """_wait_health over a server launched at 0 whose /health turns 200 at ``ready_at`` (never with None), with its
    counters ``pages`` and ``reads``. ``relaunched``: the process a relaunch (VELX1, when the first one exits at
    ``exits_at`` with the projector on the card) starts. Returns the server and the clock where the wait ended."""
    server, clock = _server(monkeypatch, ready_at, pages, reads, remote=remote, exits_at=exits_at,
                            relaunched=relaunched)
    server._wait_health()
    return server, clock


def _server(monkeypatch: pytest.MonkeyPatch, ready_at: float | None, pages: Counter, reads: Counter, *,
            remote: bool = False, exits_at: float | None = None, relaunched: Callable[[_Clock], _Process] | None = None,
            clock: _Clock | None = None) -> tuple[LlmServer, _Clock]:
    """The server of _load, launched at 0 on ``clock`` (a new one by default), before its _wait_health."""
    clock = clock or _Clock()
    monkeypatch.setattr(llm_server, "time", types.SimpleNamespace(
        monotonic=clock.monotonic, perf_counter=time.perf_counter, sleep=clock.sleep, time=time.time))

    def health(request: Any, timeout: float | None = None) -> _Health:
        if ready_at is not None and clock.now >= ready_at:
            return _Health(200)
        raise OSError("HTTP Error 503: Loading model")

    monkeypatch.setattr(llm_server.urllib.request, "urlopen", health)
    # raising=False: before ARR7 the mind read neither while loading, and these stand for nothing.
    monkeypatch.setattr(llm_server, "page_faults", lambda handle: pages(handle, clock.now), raising=False)
    monkeypatch.setattr(llm_server, "read_bytes", lambda handle: reads(handle, clock.now), raising=False)
    monkeypatch.setattr(LlmServer, "_spilled", lambda self: False)
    server = LlmServer("model.gguf", "llama-server.exe")
    clock.server = server
    server.remote = "127.0.0.1:1" if remote else ""
    server._process = None if remote else _Process(1, clock, exits_at)
    if relaunched is not None:
        server._placement = ["--mmproj-offload"]

        def launch(placement: list[str]) -> None:
            server._placement = placement
            server._process = relaunched(clock)

        monkeypatch.setattr(server, "_launch", launch)
    return server, clock


def _cause(server: LlmServer) -> str:
    """What the App is told (startup_failure), from what wait_ready raises now."""
    try:
        server.wait_ready(1.0)
    except RuntimeError as error:
        return server.startup_failure(error)["cause"]
    raise AssertionError("the load did not fail")


def _reading(per_s: float, until: float | None = None) -> Counter:
    """A server reading its model at ``per_s`` bytes a second (to ``until``, then nothing)."""
    return lambda handle, at: int(per_s * (at if until is None else min(at, until)))


def _none(handle: int, at: float) -> int:
    return 40_000  # the libraries it loaded at its launch, and nothing since


def _faulting(per_s: float, until: float | None = None, base: int = 40_000) -> Counter:
    return lambda handle, at: base + int(per_s * (at if until is None else min(at, until)))


def _cut_near(clock: _Clock, at: float) -> bool:
    # A look comes at each turn of the loop: a pause of 0.3 s after each /health that is not 200.
    return at <= clock.now <= at + 1.0


# --- the case of VIVO55 and p5l --------------------------------------------------------------------------------------

def test_a_cold_load_still_reading_its_model_at_600_s_is_waited_for(monkeypatch) -> None:
    # Ready at 700 s, reading 5 MB a second all along (p5l read 3.1 GB in the 140 s before its cut, at 662 s).
    server, clock = _load(monkeypatch, 700.0, _none, _reading(5e6))
    assert server._failure is None, f"cut at {clock.now:.0f} s: {server._failure}"
    assert server._ready.is_set() and _cut_near(clock, 700.0)


def test_a_load_that_only_touches_pages_is_waited_for_too(monkeypatch) -> None:
    # p5l after 425 s: a million page faults and nothing read (the context, its cache, the warm-up).
    server, clock = _load(monkeypatch, 700.0, _faulting(3000.0), lambda handle, at: 3_126 * MIB)
    assert server._failure is None and server._ready.is_set()


def test_a_pause_before_600_s_changes_nothing(monkeypatch) -> None:
    # p5l: nothing read nor faulted from 194 to 341 s (blocked in the driver), then the load went on.
    def reads(handle: int, at: float) -> int:
        return int(13.7e6 * min(at, 194.0)) + int(5e6 * max(0.0, at - 341.0))

    server, clock = _load(monkeypatch, 700.0, _none, reads)
    assert server._failure is None and server._ready.is_set()


class _Stepped:
    """FIXW12 (RVW12 I-4): the server's ``_ready`` while the App's request waits in wait_ready: each of its waits lets
    the load (_wait_health, on its own thread) take one look, one pause of its loop, on the simulated clock."""

    def __init__(self, go: threading.Semaphore, stepped: threading.Semaphore, done: threading.Event) -> None:
        self._event = threading.Event()
        self._go, self._stepped, self._done = go, stepped, done

    def set(self) -> None:
        self._event.set()

    def is_set(self) -> bool:
        return self._event.is_set()

    def wait(self, timeout: float) -> bool:
        if not self._done.is_set():
            self._go.release()
            assert self._stepped.acquire(timeout=30), "the load took no look"
        return self._event.is_set()


def _asked_at(monkeypatch: pytest.MonkeyPatch, asked_at: float, ready_at: float | None, pages: Counter,
              reads: Counter) -> tuple[LlmServer, _Clock, list[float], BaseException | None]:
    """FIXW12 (RVW12 I-4): the load as the mind runs it (__main__.py): _wait_health on its own thread from the server's
    launch at 0, and the App's catalog.configure asked at ``asked_at`` (simulated), waiting in wait_ready with its
    on_working. Returns the server, the clock, when each notice was sent to the App, and what wait_ready raised."""
    clock = _Clock()
    go, stepped, done = threading.Semaphore(0), threading.Semaphore(0), threading.Event()
    pause = clock.sleep

    def sleep(seconds: float) -> None:
        pause(seconds)
        if clock.now >= asked_at:  # the request is here: the load goes on only in step with wait_ready
            stepped.release()
            go.acquire()

    clock.sleep = sleep  # type: ignore[method-assign]
    server, _ = _server(monkeypatch, ready_at, pages, reads, clock=clock)
    server._ready = _Stepped(go, stepped, done)  # type: ignore[assignment]

    def load() -> None:
        try:
            server._wait_health()
        finally:
            done.set()
            stepped.release()

    thread = threading.Thread(target=load, daemon=True)
    thread.start()
    assert stepped.acquire(timeout=30), "the load never reached the request"
    told: list[float] = []
    raised: BaseException | None = None
    try:
        server.wait_ready(LlmServer.LOAD_CEILING_S + LlmServer.LOAD_WINDOW_S, on_working=lambda: told.append(clock.now))
    except RuntimeError as error:
        raised = error
    go.release()
    thread.join(30)
    assert not thread.is_alive(), "the load did not end"
    return server, clock, told, raised


def test_the_app_is_told_while_the_load_works_before_its_own_window_ends(monkeypatch) -> None:
    # The App's window for the catalog.configure starts when it wrote it, a few seconds after the server's launch, and
    # again at each notice (progress) the mind sends. RVW12 I-4: the work of the first window, counted before the
    # request came, was never told (wait_ready counted from what it found): the first notice came only with the
    # second window's work. Told what the load did before it, the App hears at once, and then in each window with work.
    server, clock, told, raised = _asked_at(monkeypatch, 5.0, 700.0, _none, _reading(5e6))
    assert raised is None and server._ready.is_set(), raised
    assert told, "the App was never told"
    assert told[0] <= 5.0 + 1.0, told
    assert all(later - earlier <= 121.0 for earlier, later in zip(told, told[1:])), told
    assert any(at > 600.0 for at in told), told


def test_a_load_that_worked_only_before_the_request_tells_the_app_before_it_is_cut(monkeypatch) -> None:
    # It read its first 100 s, before the request came at 110 s, and then nothing: the App heard of that work, and the
    # mind's cut (at 600 s, «tiempo») is the reply, not the end of the App's window.
    server, clock, told, raised = _asked_at(monkeypatch, 110.0, None, _none, _reading(5e6, until=100.0))
    assert isinstance(raised, RuntimeError) and _cut_near(clock, 600.0), (raised, clock.now)
    assert told and told[0] <= 110.0 + 1.0, told
    assert server.startup_failure(raised)["cause"] == "tiempo"


def test_wait_ready_tells_each_working_window_to_the_app(monkeypatch) -> None:
    server = LlmServer("model.gguf", "llama-server.exe")
    event = server._ready
    steps = iter([lambda: None, lambda: setattr(server, "_load_worked", 1), lambda: None,
                  lambda: setattr(server, "_load_worked", 2), event.set])

    class Ready:
        def wait(self, timeout: float) -> bool:
            next(steps)()
            return event.is_set()

    server._ready = Ready()
    told: list[int] = []
    server.wait_ready(600.0, on_working=lambda: told.append(server._load_worked))
    assert told == [1, 2]


# --- a hung server is cut where it was (green before and after) -------------------------------------------------------

def test_a_hung_load_that_reads_and_touches_nothing_is_cut_at_600_s(monkeypatch) -> None:
    server, clock = _load(monkeypatch, None, _none, _reading(5e6, until=60.0))
    assert server._failure is not None and not server._ready.is_set()
    assert _cut_near(clock, 600.0), clock.now
    assert _cause(server) == "tiempo"


def test_unread_counters_leave_the_600_s_as_they_were(monkeypatch) -> None:
    server, clock = _load(monkeypatch, None, lambda handle, at: None, lambda handle, at: None)
    assert _cut_near(clock, 600.0) and _cause(server) == "tiempo"
    assert "loaded nothing" not in str(server._failure)  # nothing was measured


def test_a_remote_server_has_no_counters_and_is_cut_at_600_s(monkeypatch) -> None:
    server, clock = _load(monkeypatch, None, _faulting(3000.0), _reading(5e6), remote=True)
    assert _cut_near(clock, 600.0) and _cause(server) == "tiempo"


def test_a_server_that_exited_is_told_at_once(monkeypatch) -> None:
    server, clock = _load(monkeypatch, None, _faulting(3000.0), _reading(5e6), exits_at=100.0)
    assert _cut_near(clock, 100.0) and "exited" in str(server._failure)
    assert _cause(server) == "proceso_salio"


def test_a_few_faults_and_bytes_are_no_load(monkeypatch) -> None:
    # A hung server's HTTP thread still answers /health: a few pages and no read, far under the least that counts.
    server, clock = _load(monkeypatch, None, _faulting(1.0), lambda handle, at: 4 * MIB + int(at) * 1024)
    assert _cut_near(clock, 600.0) and _cause(server) == "tiempo"


# --- past 600 s ------------------------------------------------------------------------------------------------------

def test_a_load_that_worked_and_then_hung_is_cut_one_window_later(monkeypatch) -> None:
    # It read up to 550 s and then nothing: cut once a whole window (120 s) holds no work.
    server, clock = _load(monkeypatch, None, _none, _reading(5e6, until=550.0))
    assert _cut_near(clock, 670.0), clock.now
    assert "loaded nothing more" in str(server._failure)
    assert _cause(server) == "tiempo"  # «dejó de avanzar»: true now


def test_a_load_that_hangs_right_after_600_s_is_cut_one_window_after_it(monkeypatch) -> None:
    # RVARR7 (2): with windows counted from the launch, work at 600-601 s gave the whole window to 720 s and the cut came
    # at 840 s, two windows after the hang.
    server, clock = _load(monkeypatch, None, _none, _reading(5e6, until=601.0))
    assert _cut_near(clock, 721.0), clock.now
    assert _cause(server) == "tiempo"


def test_a_pause_past_600_s_longer_than_a_window_is_cut_as_a_stall(monkeypatch) -> None:
    # The limit said: a wait with no read and no fault (p5l's 147 s) that falls past 600 s is no load that counters see.
    def reads(handle: int, at: float) -> int:
        return int(5e6 * min(at, 590.0)) + int(5e6 * max(0.0, at - 800.0))

    server, clock = _load(monkeypatch, 820.0, _none, reads)
    assert _cut_near(clock, 710.0) and _cause(server) == "tiempo"


def test_a_load_that_works_without_end_meets_its_ceiling_with_no_false_cause(monkeypatch) -> None:
    server, clock = _load(monkeypatch, None, _none, _reading(5e6))
    assert _cut_near(clock, 780.0), clock.now
    # RVARR7 (1): no «dejó de avanzar» (it did not stop) and no «lectura_lenta» (a prefix read too slow, never tried
    # again, with «BAXY necesita una tarjeta gráfica…»): no cause, so the App says the attempt did not start and tries
    # again (MindStartupFailure.FromReply → «desconocida»), as at the 600 s before.
    with pytest.raises(llm_server.LoadTooSlow) as raised:
        server.wait_ready(1.0)
    assert server.startup_failure(raised.value) == {}


def test_the_ceiling_on_a_card_found_short_keeps_its_cause_and_its_card(monkeypatch) -> None:
    # RVARR7 (N1): with no cause the App drops the whole reply, and with it what the card found (cardShort): one attempt
    # and the card's text, as before ARR7.
    server, clock = _load(monkeypatch, None, _none, _reading(5e6))
    server.card_short = {"freeMb": 2900, "needMb": 3880, "context": 77824}
    with pytest.raises(llm_server.LoadTooSlow) as raised:
        server.wait_ready(1.0)
    # FIXW12 (RVW12 I-2): with a cause of its own, true of it: it was still loading («carga_lenta»), never «tiempo»
    # («dejó de avanzar»).
    assert server.startup_failure(raised.value) == {"cause": "carga_lenta", "cardShort": server.card_short}


def test_a_load_that_hung_on_a_card_found_short_still_says_it_stopped(monkeypatch) -> None:
    server, clock = _load(monkeypatch, None, _none, _reading(5e6, until=60.0))
    server.card_short = {"freeMb": 2900, "needMb": 3880, "context": 77824}
    with pytest.raises(RuntimeError) as raised:
        server.wait_ready(1.0)
    assert not isinstance(raised.value, llm_server.LoadTooSlow)
    assert server.startup_failure(raised.value) == {"cause": "tiempo", "cardShort": server.card_short}


def _app_start_window_s() -> float:
    """The App's window for a start (MainWindowViewModel's TryStartAsync: the hello, and catalog.configure again from
    each notice), as its source says it."""
    app = Path(__file__).resolve().parents[1] / "src" / "Baxy.App"
    model = (app / "MainWindowViewModel.cs").read_text(encoding="utf-8")
    given = re.search(r"mind\.TryStartAsync\(catalog, ([^,]+), linked\.Token\)", model)
    assert given, "MainWindowViewModel no longer starts the mind with a window"
    window = given.group(1).strip()
    if window.startswith("MindSidecarClient."):
        client = (app / "MindSidecarClient.cs").read_text(encoding="utf-8")
        named = re.search(re.escape(window.split(".", 1)[1]) + r" = TimeSpan\.FromSeconds\((\d+)\)", client)
        assert named, window
        return float(named.group(1))
    seconds = re.fullmatch(r"TimeSpan\.FromSeconds\((\d+)\)", window)
    assert seconds, window
    return float(seconds.group(1))


def test_the_apps_window_lets_the_mind_say_why_a_load_that_never_worked_is_cut() -> None:
    # FIXW12 (RVW12 I-3): a load that never worked tells the App nothing, so the App's window for the catalog.configure
    # runs whole from when it wrote it, a few seconds after the server's launch; the mind cuts that load at
    # LOAD_STALL_FROM_S from the launch, at the end of a look (an /health of up to 2 s and a pause of 0.3 s). With a
    # window of 600 s the two fell together and whichever came first said what the person read: «tiempo» (the mind's) or
    # «desconocida» and «reintentando» (the App's, ARR7M). The App's window outlasts the mind's cut by far more than a look.
    assert _app_start_window_s() >= LlmServer.LOAD_STALL_FROM_S + 30.0, _app_start_window_s()


def test_the_ceiling_fits_the_apps_ceiling_with_the_prefix_read() -> None:
    # MindSidecarClient.StartupCeiling (45 min) holds the load, the prefix's ceiling, the 59 s p5l took to launch the
    # server and a minute more.
    assert LlmServer.LOAD_CEILING_S + LlmServer.PREFIX_CEILING_S + 59.0 + 60.0 <= 45 * 60


def test_a_relaunched_server_counts_its_own_work_and_not_the_last_ones(monkeypatch) -> None:
    # VELX1: the first server exits at 590 s and the second one (a process of its own, its counters from 0) hangs after
    # its launch: what the first one faulted is no work of the second's (a difference across the two would be 2**32 -
    # 1.5 million pages of «work»).
    def pages(handle: int, at: float) -> int:
        return 1_500_000 if handle == 1 else 10

    second = lambda clock: _Process(2, clock)
    server, clock = _load(monkeypatch, None, pages, lambda handle, at: 0, exits_at=590.0, relaunched=second)
    assert _cut_near(clock, 600.0) and _cause(server) == "tiempo"


def test_a_relaunched_server_that_loads_is_waited_for(monkeypatch) -> None:
    def reads(handle: int, at: float) -> int:
        return int(5e6 * at) if handle == 1 else int(5e6 * max(0.0, at - 590.0))

    second = lambda clock: _Process(2, clock)
    server, clock = _load(monkeypatch, 760.0, _none, reads, exits_at=590.0, relaunched=second)
    assert server._failure is None and server._ready.is_set()


def test_a_page_count_that_wraps_past_its_dword_still_reads_as_work(monkeypatch) -> None:
    server, clock = _load(monkeypatch, 700.0, _faulting(3000.0, base=2 ** 32 - 900_000),
                          lambda handle, at: 0)
    assert server._failure is None and server._ready.is_set()


def test_the_windows_past_600_s_are_kept_for_the_trace(monkeypatch) -> None:
    server, clock = _load(monkeypatch, None, _none, _reading(5e6, until=550.0))
    windows = server.load_windows
    assert [round(end) for end, *_ in windows] == [120, 240, 360, 480, 600, 670]
    assert [worked for *_, worked in windows] == [True] * 5 + [False]
    assert server.load_s == windows[-1][0]


def test_the_load_is_traced_whether_it_ends_or_not(tmp_path) -> None:
    from baxy_mind.mind import Mind

    server = LlmServer("model.gguf", "llama-server.exe")
    server.load_windows = [(600.0, 0, 600_000_000, True), (720.0, 0, 0, False)]
    server.load_s = 720.0
    mind = Mind(server, tmp_path / "turns.jsonl")
    mind.loaded("RuntimeError")
    trace = (tmp_path / "turns.jsonl").read_text(encoding="utf-8")
    assert '"stage": "warm.load"' in trace and '"failed": "RuntimeError"' in trace
    assert '"windows": [[600.0, 0, 600000000, true], [720.0, 0, 0, false]]' in trace


@pytest.mark.skipif(sys.platform != "win32", reason="GetProcessIoCounters")
def test_read_bytes_counts_what_a_process_reads() -> None:
    from baxy_mind.memory import read_bytes

    with tempfile.TemporaryDirectory() as folder:
        data = Path(folder) / "model.bin"
        data.write_bytes(b"x" * (8 << 20))
        child = subprocess.Popen([sys.executable, "-I", "-c", "import sys; sys.stdin.read(1); "
                                  f"open({str(data)!r}, 'rb').read(); sys.stdout.write('t'); sys.stdout.flush(); "
                                  "sys.stdin.read(1)"], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
        try:
            before = read_bytes(int(child._handle))
            child.stdin.write(b"g")
            child.stdin.flush()
            assert child.stdout.read(1) == b"t"
            after = read_bytes(int(child._handle))
            assert before is not None and after is not None
            assert after - before >= 8 << 20
        finally:
            try:
                child.stdin.write(b"e")
                child.stdin.close()
            except OSError:
                pass  # the child already ended: the assertion above says why
            try:
                child.wait(30)
            except subprocess.TimeoutExpired:
                child.kill()
                child.wait(30)
            child.stdout.close()
