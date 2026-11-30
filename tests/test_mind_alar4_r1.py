"""ALAR4 (revisión de ALAR3, hallazgo 2): the result that holds an undated reminder with two days said gives the true
cause. «…name Thursday and Saturday, different days: nothing was set» put the days being different as the cause, and
the 4B said «la del sábado no se pudo porque pediste dos días distintos» (R1 s7, both judges: false). What happened is
that the call has no date in ``at``, so it does not say which of the days named it is for."""
import datetime as dt
import json

from baxy_mind.mind import ring_undated_again, ring_undated_not_run

FRIDAY = dt.datetime(2026, 11, 20, 20, 42, 19)


def test_the_hold_says_the_call_has_no_date_and_not_that_the_days_differ() -> None:
    held = json.loads(ring_undated_not_run({3, 5}, dt.datetime(2026, 11, 21, 20, 42), FRIDAY.date()))
    reason = held["reason"]
    assert held["status"] == "not_run" and "different days" not in reason
    assert reason.startswith("nothing was set: this call has no date in at")
    assert "Saturday 2026-11-21" in reason and "Thursday and Saturday" in reason
    assert "The next Thursday is 2026-11-26" in reason and "The next Saturday is 2026-11-21" in reason
    again = json.loads(ring_undated_again({3, 5}))
    assert "different days" not in again["reason"] and "no date in at" in again["reason"]


def test_a_reminder_on_one_day_with_another_day_as_context(tmp_path, monkeypatch) -> None:
    # hallazgo 3 of the review: «recuérdame el sábado a las 8 que el lunes viene el técnico» names Monday as what is
    # to be remembered. With its date the call runs; with none it is held, saying the date it would ring on (the 4B
    # wrote the date 10 of 10 in ALAR4's measurement, so the hold did not take a call that was right).
    from baxy_mind.mind import Mind
    from test_mind_alar3_alarmas import _not_run
    from test_mind_final import _call, _mind, _say
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    monkeypatch.setattr(Mind, "_now", staticmethod(lambda: FRIDAY))
    monkeypatch.setattr(Mind, "_today", staticmethod(lambda: FRIDAY.date()))
    said = "recuérdame el sábado a las 8 que el lunes viene el técnico"
    dated = _call("schedule_alarms", {"action": "create", "kind": "reminder", "title": "viene el técnico",
                                      "at": "2026-11-21T08:00"})
    mind, _ = _mind(tmp_path, [dated])
    assert mind.decide(1, said)["kind"] == "action" and _not_run(mind) == []
    undated = _call("schedule_alarms", {"action": "create", "kind": "reminder", "title": "viene el técnico", "at": "08:00"})
    mind, _ = _mind(tmp_path, [undated, _say("¿El sábado 21 a las 8?")])
    assert mind.decide(1, said)["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 1 and "Saturday 2026-11-21" in told[0]["reason"] and "different days" not in told[0]["reason"]
