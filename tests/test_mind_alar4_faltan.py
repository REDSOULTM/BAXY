"""ALAR4 (revisión de ALAR3, apartados 6 y 7): the cases ALAR3's tests left without an assertion.
- Three days said once and a reminder once that writes no date: held, with the three days (rut14 used to have it).
- T15 in English: «delete the routine for mondays» asks about the Monday routine, and «yes» deletes it by its id.
- A «sí» after another request does not delete the routine asked about before."""
import datetime as dt
import json

from baxy_mind.mind import Mind
from test_mind_final import _call, _say
from test_mind_routine_guide import _guide_mind

FRIDAY = dt.datetime(2026, 11, 20, 20, 42, 19)
MONDAYS = {"id": "r-5b20f1", "name": "10:00", "active": True, "trigger": {"at": "10:00", "repeat": "days", "days": ["mon"]},
           "steps": [{"say": "que revise las facturas"}]}
SATURDAYS = {"id": "r-126adc", "name": "20:00", "active": True,
             "trigger": {"at": "20:00", "repeat": "days", "days": ["sat"]}, "steps": [{"say": "hora de sacar la basura"}]}


def _not_run(mind) -> list[dict]:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    return told


def test_three_days_said_once_and_a_call_with_no_date_is_held_with_the_three_days(tmp_path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    monkeypatch.setattr(Mind, "_now", staticmethod(lambda: FRIDAY))
    monkeypatch.setattr(Mind, "_today", staticmethod(lambda: FRIDAY.date()))
    undated = _call("schedule_alarms", {"action": "create", "kind": "reminder", "title": "buenos días", "at": "10:00"})
    mind, _ = _guide_mind(tmp_path, [undated, _say("¿Qué día te lo recuerdo?")])
    said = "recuérdame el lunes, el miércoles y el sábado a las 10 de la mañana que diga buenos días"
    assert mind.decide(1, said)["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 1 and told[0]["days"] == ["Monday", "Wednesday", "Saturday"]
    assert "Monday, Wednesday and Saturday" in told[0]["reason"]


def test_in_english_the_routine_named_by_its_days_is_asked_and_deleted_on_yes(tmp_path) -> None:
    mind, _ = _guide_mind(tmp_path, [], [MONDAYS, SATURDAYS])
    mind.lang = "en"
    asked = mind.decide(1, "delete the routine for mondays")
    assert asked["kind"] == "conversation" and asked["operation"] is None and "Monday" in asked["reply"]
    deleted = mind.decide(2, "yes")
    assert deleted["kind"] == "action" and deleted["arguments"] == {"action": "delete", "name": MONDAYS["id"]}


def test_a_yes_after_another_request_deletes_nothing(tmp_path) -> None:
    mind, _ = _guide_mind(tmp_path, [_say("Son las 20:42."), _say("¿Sí a qué?")], [MONDAYS, SATURDAYS])
    asked = mind.decide(1, "borra la rutina de los lunes")
    assert asked["reply"].startswith("¿Borro esta rutina:")
    other = mind.decide(2, "¿qué hora es?")
    assert other["kind"] != "action"
    after = mind.decide(3, "Sí.")
    assert not (after["kind"] == "action" and (after.get("arguments") or {}).get("action") == "delete")
