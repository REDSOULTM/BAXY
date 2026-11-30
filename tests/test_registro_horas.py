"""PEQ1 (grupo 25): the mind's trace (turns.jsonl) and the spend log (gasto.jsonl) wrote the local time with no zone while
the rest of BAXY's logs are in UTC, and a reading of a real session took one for the other (a session read as not logged).
Each time now says its zone, and it is still the same instant."""
from __future__ import annotations

import datetime as dt
import json
import time
from pathlib import Path

from baxy_mind import external_model
from baxy_mind.mind import Mind


def _instant(text: str) -> dt.datetime:
    at = dt.datetime.fromisoformat(text)
    assert at.tzinfo is not None, f"{text} has no zone"
    return at


def test_a_trace_row_says_its_zone(tmp_path: Path) -> None:
    trace = tmp_path / "turns.jsonl"
    mind = Mind(None, trace)  # type: ignore[arg-type]
    before = time.time()
    mind._log("turn.decide", time.perf_counter(), None)
    row = json.loads(trace.read_text(encoding="utf-8").splitlines()[-1])
    assert abs(_instant(row["t"]).timestamp() - before) < 5


def test_a_spend_line_says_its_zone_and_its_total_is_still_read(tmp_path: Path) -> None:
    log = tmp_path / "gasto.jsonl"
    before = time.time()
    external_model.Spend(log, 3.0).count("un-modelo", "end_turn", 10, 5, 0, 0, 0.25, 1.2)
    line = json.loads(log.read_text(encoding="utf-8").splitlines()[-1])
    assert abs(_instant(line["t"]).timestamp() - before) < 5
    assert external_model.Spend(log, 3.0).total == 0.25
