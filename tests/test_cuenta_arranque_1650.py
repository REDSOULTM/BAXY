"""ARR2 (P6, 2026-11-21): what the window says is left of the prefix's read, against two reads of the GTX 1650 (4 GB).

The cold start of cand-166 (VIVR1, arranque_frio.txt: the window's percentage of the 23,571 tokens, read every second)
said «quedan unos 2 min» from 26 % to 69 %, 89 s, and at 26 % 163 s were left: the count promised ~60 s too few. Its
first batch took 94 s (what the server does once) and the next three cost the same, 12.2 s; only then did the batches
grow to 18.3 s. Two of the three slopes of the first stretches go against the slow one and the median is negative, so
the curve had no growth (llm_server._read_cost), and three flat batches do not show any either.

The second read is the restart of the same session (U6, llama-server.log of VIVR1, the server's own times): 25,308
tokens, no slow first batch, the cost growing from the start. The count was already right there, and stays so.

The bound fixed here: the count is never more than 45 s from what was really left on the cold read, and 10 s on the
restart. Of those 45 s, 27 are the end of the cold read (from 99 % to 100 %, its last 14 tokens), which the server
spent once and no count can see before it happens (the restart spent 5 s there)."""
from __future__ import annotations

from baxy_mind import llm_server
from baxy_mind.llm_server import LlmServer

# The cold read, as the window showed it (seconds of arranque_frio.txt; the percentage of the 23,571 tokens): 0 % at
# 327.3 s, and the server's batches of 2,048 tokens, then the last ones the server cuts at its checkpoints (as the
# restart's log shows them: 516 and 14 tokens before the end). It ended at 609.4 s («100 %»).
COLD_TOTAL, COLD_START, COLD_END = 23571, 327.3, 609.4
COLD = [(2048, 421.7), (4096, 433.9), (6144, 446.0), (8192, 458.2), (10240, 472.4), (12288, 486.6), (14336, 501.8),
        (16384, 518.1), (18432, 535.3), (20480, 553.6), (22528, 571.9), (23055, 581.0), (23557, 582.0)]
# The restart's read (llama-server.log of VIVR1, «prompt processing, n_tokens = …, t = … s»), 192.4 s in all.
RESTART_TOTAL, RESTART_END = 25308, 192.4
RESTART = [(2048, 10.45), (4096, 21.89), (6144, 34.11), (8192, 47.09), (10240, 60.83), (12288, 75.35), (14336, 90.68),
           (16384, 106.89), (18432, 123.87), (20480, 141.63), (22528, 160.18), (24576, 179.50), (24792, 184.45),
           (25294, 186.74), (25304, 191.86)]


def _told(series: list[tuple[int, float]], total: int, start: float, end: float) -> list[tuple[float, int | None, float]]:
    """At each advance of the read: when it came, what the mind said was left, and what really was."""
    watch = llm_server._Advance(LlmServer.PREFIX_STALL_S, LlmServer.PREFIX_CEILING_S, None)
    told = []
    for processed, at in series:
        watch({"prompt_progress": {"total": total, "cache": 0, "processed": processed,
                                   "time_ms": int((at - start) * 1000)}})
        told.append((at, watch.seconds_left, end - at))
    return told


def test_the_cold_read_of_the_1650_is_told_within_45_s_of_what_was_left():
    told = [(at, left, real) for at, left, real in _told(COLD, COLD_TOTAL, COLD_START, COLD_END) if left is not None]
    assert told[0][0] == 446.0  # told from the third batch on (VUL1), as it was
    worst = max(abs(left - real) for _at, left, real in told)
    assert worst <= 45, [(at, left, round(real)) for at, left, real in told]


def test_at_26_percent_it_says_3_min_and_not_2():
    # 163 s were left: «quedan unos 2 min» was 43 s short, the person waited past it.
    at, left, real = _told(COLD, COLD_TOTAL, COLD_START, COLD_END)[2]
    assert (at, round(real)) == (446.0, 163)
    assert left is not None and 120 < left <= real


def test_the_count_never_says_more_than_what_was_left():
    # The fix does not swap one wrong for the other: no promise past the read's real end.
    for series, total, start, end in [(COLD, COLD_TOTAL, COLD_START, COLD_END), (RESTART, RESTART_TOTAL, 0.0, RESTART_END)]:
        for at, left, real in _told(series, total, start, end):
            assert left is None or left <= real + 5, (at, left, real)


def test_the_restart_that_was_already_right_stays_within_10_s():
    told = [(left, real) for _at, left, real in _told(RESTART, RESTART_TOTAL, 0.0, RESTART_END) if left is not None]
    assert max(abs(left - real) for left, real in told) <= 10


def test_what_decides_a_slow_read_is_not_changed():
    # ReadTooSlow and its figures stay the curve's own (need_s): only what the person is told changed.
    watch = llm_server._Advance(LlmServer.PREFIX_STALL_S, LlmServer.PREFIX_CEILING_S, None)
    for processed, at in COLD[:3]:
        watch({"prompt_progress": {"total": COLD_TOTAL, "cache": 0, "processed": processed,
                                   "time_ms": int((at - COLD_START) * 1000)}})
    base, growth = llm_server._read_cost(watch.stretches, (COLD[2][1] - COLD_START) * 1000 / COLD[2][0])
    assert watch.need_s == (base * COLD_TOTAL + growth * COLD_TOTAL * COLD_TOTAL / 2) / 1000
