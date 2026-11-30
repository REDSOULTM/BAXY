"""ALAR4, the independent review of alar4 (RVA4, aebfb9e2f):
- B1: the rule of e1493f9a0 (a day said once is no day of every week) refused every answer to «¿Qué días?» that the
  guide's own reader does not read whole («lunes y miércoles, por favor», «Monday and Thursday please»): the guide asked
  the days again and again. And a first request with days and no article («recuérdame lunes y viernes a las 7…») cost
  one more turn than cand-166. The rule is for what it fixed (R5): one day, said once, in the first request.
- A1: the hold of an undated call with two or more days said once (R1) took spans («del lunes al viernes», «from
  Monday to Friday»), which _weekly does not read: those days are not said once.
- A2: «this call has no date in at either» was false after a hold of a call that had a date."""
import datetime as dt
import json

from baxy_mind import routine_fill
from baxy_mind.mind import Mind, ring_undated_again
from test_mind_final import _call, _mind, _say


def _fields(**given) -> dict:
    fields = {"does": "answer", **given}
    fields["given"] = sorted(key for key in given if key != "does")
    return fields


def test_b1_an_answer_to_which_days_with_more_words_is_taken() -> None:
    for said, code, days in ((["crea una rutina a las 8 de la mañana que me diga toma agua", "lunes y miércoles, por favor"],
                              "mon wed", (0, 2)),
                             (["make a routine at 7 am that tells me to stretch", "Monday and Thursday please"],
                              "mon thu", (0, 3)),
                             (["crea una rutina a las 8 que diga hola", "el lunes nada más"], "mon", (0,))):
        read = routine_fill.checked(_fields(repeat="days", days=code), said)
        assert read.when is not None and read.when.days == days, said


def test_b1_a_first_request_with_two_days_and_no_article_is_read() -> None:
    said = ["recuérdame lunes y viernes a las 7 de la tarde que saque la basura"]
    read = routine_fill.checked(_fields(trigger="time", hour="19", repeat="days", days="mon fri",
                                        text="saque la basura"), said)
    assert read.when is not None and read.when.days == (0, 4)
    # what the rule was for stays: one day said once in the first request is asked
    r5 = ["a partir del lunes recuérdame por las mañanas a las 8 regar las plantas"]
    assert routine_fill.checked(_fields(trigger="time", hour="8", repeat="days", days="mon"), r5).when.repeat is None


def _not_run(mind) -> list[dict]:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    return told


def test_a1_a_span_of_days_is_no_two_days_said_once(tmp_path, monkeypatch) -> None:
    sunday = dt.datetime(2026, 11, 22, 21, 0)
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    monkeypatch.setattr(Mind, "_now", staticmethod(lambda: sunday))
    monkeypatch.setattr(Mind, "_today", staticmethod(lambda: sunday.date()))
    for said in ("despiértame del lunes al viernes a las 6 y media diciéndome arriba",
                 "wake me up from Monday to Friday at 6:30"):
        once = _call("schedule_alarms", {"action": "create", "kind": "alarm", "at": "06:30"})
        mind, _ = _mind(tmp_path, [once, _say("Listo.")])
        mind.decide(1, said)
        assert not any("no date in at" in told.get("reason", "") for told in _not_run(mind)), said


def test_a2_the_hold_again_does_not_say_either() -> None:
    again = json.loads(ring_undated_again({3, 5}))
    assert "either" not in again["reason"] and "no date in at" in again["reason"]
