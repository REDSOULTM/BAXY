"""ALAR7 (banco 30-11-2026): the facts line of a completed alarm or reminder said only «quedó puesto para más tarde» and the
day was in the result's scheduledFor and dueLocal, which the 4B did not set against the day it had been asked («mañana a las
16:45» went as at "16:55", set for today, and the answer said «para mañana»: 4 of 4 on the base). The line now says the day
its own typed fields say, in the words of the clock (hoy, mañana, or the weekday and date), and the time it rings."""
import json

import pytest

from baxy_mind.mind import SET_FOR_LATER, _outcome


def _set(**observed: object) -> str:
    return json.dumps({"status": "completed", "verification": "readback", "observed": {
        "version": 1, "kind": "alarm", "title": "Llamar", "dueLocal": "2026-11-30 16:55", "scheduledFor": "today",
        **observed}})


@pytest.mark.parametrize("fields,said", [
    ({}, "suena hoy (2026-11-30 16:55)"),
    ({"scheduledFor": "tomorrow", "dueLocal": "2026-12-01 10:30"}, "suena mañana (2026-12-01 10:30)"),
    ({"scheduledFor": "Thursday 2026-12-03", "dueLocal": "2026-12-03 11:00"}, "suena el 2026-12-03 11:00"),
])
def test_the_line_of_a_set_alarm_says_the_day_its_result_says(fields: dict, said: str) -> None:
    line = _outcome(_set(**fields))
    assert said in line and line.endswith(SET_FOR_LATER)


def test_a_snooze_or_a_result_with_no_day_keeps_its_line() -> None:
    assert "suena" not in _outcome(_set(snoozed=True, ringing=False))
    no_due = json.dumps({"status": "completed", "verification": "readback", "observed": {"scheduledFor": "today"}})
    assert "suena" not in _outcome(no_due) and _outcome(no_due).endswith(SET_FOR_LATER)
