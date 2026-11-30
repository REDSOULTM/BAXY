"""ALAR3 (VIVO8 and ALAR2, ×10 on the 18284): four failures of the reminders and routines with their cause, compared
by form only.
- R5: «por las mañanas a las 8» is the half of the day in the plural; it was asked «¿de la mañana o de la tarde?».
- R6: «cada mañana a las 8» is the morning that comes back, not «mañana» (the day after): with it read as tomorrow,
  «said_days» let a reminder once tomorrow at the hour of the request run.
- R1: with two days said once («el jueves a esta misma hora que el sábado a las 8…»), a reminder that writes no date
  rings on whichever comes first (Saturday) and ran because Saturday is named.
- T15: «borra la rutina de los lunes» names the routine by its days, which nothing compared."""
import datetime as dt
import json

from baxy_mind import routine_fill, routine_guide
from baxy_mind.mind import Mind
from test_mind_final import _call, _mind, _say
from test_mind_rut17_hora_en_palabras import _clock_mind

FRIDAY = dt.datetime(2026, 11, 20, 20, 42, 19)   # VIVO8's moment: Friday, 20:42:19
R1 = "recuérdame el jueves a esta misma hora que el sábado a las 8 de la noche viene el fontanero"
R6 = "a partir del lunes recuérdame cada mañana a las 8 regar las plantas"


def _not_run(mind) -> list[dict]:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    return told


def _at_friday(monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    monkeypatch.setattr(Mind, "_now", staticmethod(lambda: FRIDAY))
    monkeypatch.setattr(Mind, "_today", staticmethod(lambda: FRIDAY.date()))


# R5
def test_the_half_of_the_day_said_in_the_plural_is_read() -> None:
    for said, half in (("por las mañanas a las 8", "am"), ("por las tardes a las 5", "pm"),
                       ("por las noches a las 10", "night"), ("todas las noches a las 11", "night"),
                       ("in the mornings at 8", "am"), ("in the evenings at 7", "pm")):
        when = routine_guide.spoken(said)
        assert when is not None and when.meridiem == half and when.hour24() is not None, said
    times = routine_fill._times(["a partir del lunes recuérdame por las mañanas a las 8 regar las plantas"], [])
    assert any(when.hour == 8 and when.meridiem == "am" for when, _ in times)


def test_the_day_something_starts_is_no_day_of_a_routine() -> None:
    # R5 measured with the plural read (ALAR3, 18284): the guide then said «Los lunes a las 8:00… ¿La guardo?» 5 of 5
    # for «a partir del lunes … por las mañanas»: the day it starts was taken for the days of every week (R6h1 of ALAR2).
    # ALAR4: which day is the start is the model's reading (``s``), not a list of words before a day
    for said, start in (("a partir del lunes recuérdame por las mañanas a las 8 regar las plantas", 0),
                        ("desde el martes recuérdame cada noche a las 11 poner a cargar el móvil", 1),
                        ("starting Monday remind me every morning at 8", 0)):
        assert routine_fill._days_may_be([said], (), start) == [], said
    for said, days in (("los lunes a las 8 dime hola", {0}), ("el lunes y el jueves a las 9", {0, 3}),
                       ("de lunes a viernes a las 7", {0, 1, 2, 3, 4})):
        assert routine_fill._days_may_be([said], ()) == [days], said


# R6
def test_cada_manana_is_the_morning_that_comes_back_and_manana_alone_is_still_tomorrow() -> None:
    every = routine_guide.spoken("cada mañana a las 8")
    assert every is not None and every.offset is None and every.meridiem == "am"
    assert all(when.offset is None for when, _ in routine_fill._times([R6], []))
    for said, offset in (("mañana a las 8", 1), ("mañana por la mañana a las 9", 1), ("pasado mañana a las 7", 2)):
        when = routine_guide.spoken(said)
        assert when is not None and when.offset == offset and when.repeat == "once", said


def test_a_reminder_once_tomorrow_for_cada_manana_from_a_day_said_goes_back(tmp_path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    once = _call("schedule_alarms", {"action": "create", "kind": "reminder", "title": "regar las plantas",
                                     "inMinutes": 1440})
    mind, _ = _mind(tmp_path, [once, _say("¿Desde el lunes a las 8 cada día?")])
    assert mind.decide(1, R6)["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 1 and "Saturday 2026-11-21 at 20:42" in told[0]["reason"] and told[0]["days"] == ["Monday"]


def test_manana_as_tomorrow_beside_a_day_named_still_runs(tmp_path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", {"action": "create", "kind": "reminder", "at": "08:00"})])
    assert mind.decide(1, "recuérdame mañana a las 8 que el lunes viene el técnico")["kind"] == "action"
    assert _not_run(mind) == []


# R1
def test_with_two_days_said_a_reminder_with_no_date_goes_back_with_the_dates(tmp_path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    undated = _call("schedule_alarms", {"action": "create", "kind": "reminder", "title": "viene el fontanero",
                                        "at": "20:42"})
    mind, _ = _mind(tmp_path, [undated, _say("¿El jueves 26 a las 20:42?")])
    assert mind.decide(1, R1)["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 1 and told[0]["days"] == ["Thursday", "Saturday"]
    assert "no date in at" in told[0]["reason"] and "Saturday 2026-11-21" in told[0]["reason"]
    assert "The next Thursday is 2026-11-26" in told[0]["reason"] and "The next Saturday is 2026-11-21" in told[0]["reason"]


def test_the_same_call_with_no_date_again_does_not_run(tmp_path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    undated = _call("schedule_alarms", {"action": "create", "kind": "reminder", "title": "viene el fontanero",
                                        "at": "20:42"})
    mind, _ = _mind(tmp_path, [undated, undated, _say("No puse nada: ¿qué día te aviso?")])
    assert mind.decide(1, R1)["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 2 and told[1]["error"] == "ring_day_not_written"


def test_with_the_date_of_the_day_asked_it_runs(tmp_path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    for said, args in ((R1, {"at": "2026-11-26T20:42"}),
                       ("recuérdame el sábado a esta misma hora sacar la basura", {"at": "20:42"}),
                       ("remind me on Saturday at this time to take out the trash", {"at": "20:42"})):
        mind, _ = _mind(tmp_path, [_call("schedule_alarms", {"action": "create", "kind": "reminder", **args})])
        assert mind.decide(1, said)["kind"] == "action", said
        assert _not_run(mind) == [], said


def test_minutes_from_now_and_a_clock_still_to_come_today_are_no_undated_call(tmp_path, monkeypatch) -> None:
    # blind review of ALAR3: inMinutes fixes its own moment, and a clock still to come today rings on the day said
    _at_friday(monkeypatch)
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", {"action": "create", "kind": "reminder", "inMinutes": 8640})])
    assert mind.decide(1, R1)["kind"] == "action" and _not_run(mind) == []   # Thursday 26 at 20:42, what was asked
    monday = dt.datetime(2026, 11, 23, 9, 0)
    monkeypatch.setattr(Mind, "_now", staticmethod(lambda: monday))
    monkeypatch.setattr(Mind, "_today", staticmethod(lambda: monday.date()))
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", {"action": "create", "kind": "reminder", "at": "10:00"})])
    assert mind.decide(1, "recuérdame el lunes a las 10 que el martes hay reunión")["kind"] == "action"
    assert _not_run(mind) == []


# T15
MONDAYS = {"id": "r-5b20f1", "name": "10:00", "active": True, "trigger": {"at": "10:00", "repeat": "days", "days": ["mon"]},
           "steps": [{"say": "que revise las facturas"}]}
SATURDAYS = {"id": "r-126adc", "name": "20:00", "active": True, "trigger": {"at": "20:00", "repeat": "days",
                                                                             "days": ["sat"]},
             "steps": [{"say": "hora de sacar la basura"}]}


def test_a_routine_named_by_its_days_is_asked_by_what_it_is_and_deleted_on_their_yes(tmp_path) -> None:
    mind, server = _clock_mind(tmp_path, '{"h": "none"}', routines=[MONDAYS, SATURDAYS])
    asked = mind.decide(1, "borra la rutina de los lunes")
    assert asked["kind"] == "conversation" and asked["operation"] is None
    assert asked["reply"].startswith("¿Borro esta rutina:") and "lunes" in asked["reply"] and "facturas" in asked["reply"]
    assert server.clock_asked == []
    deleted = mind.decide(2, "Sí.")
    assert deleted["kind"] == "action" and deleted["arguments"] == {"action": "delete", "name": MONDAYS["id"]}


def test_two_routines_on_those_days_are_asked_which(tmp_path) -> None:
    other = {**MONDAYS, "id": "r-77e0c2", "name": "despertar", "trigger": {**MONDAYS["trigger"], "at": "07:00"}}
    mind, _ = _clock_mind(tmp_path, '{"h": "none"}', routines=[MONDAYS, other, SATURDAYS])
    asked = mind.decide(1, "borra la rutina de los lunes")
    assert asked["kind"] == "conversation" and asked["reply"].startswith("¿Cuál de tus rutinas?")
    assert "«10:00»" in asked["reply"] and "«despertar»" in asked["reply"] and "«20:00»" not in asked["reply"]


def test_days_no_routine_is_on_go_on_as_before_and_the_routines_there_are_say_what_they_are(tmp_path) -> None:
    mind, _ = _clock_mind(tmp_path, '{"h": "none"}', routines=[MONDAYS, SATURDAYS])
    told = mind.decide(1, "borra la rutina de los martes")
    assert told["kind"] == "action" and told["arguments"] == {"action": "delete", "name": "martes"}
    have = routine_guide.have([MONDAYS, SATURDAYS], "es")
    assert have.startswith("Tienes: «10:00» (los lunes a las 10:00") and "«20:00» (los sábados" in have
    receipt = json.dumps({"status": "failed", "error": "routine_not_found"})
    sentence = routine_guide.told(receipt, "delete", "es", "martes", [MONDAYS])
    assert sentence is not None and "lunes" in sentence and "facturas" in sentence
    assert routine_guide.on_days("las 10", [MONDAYS]) == [] and routine_guide.on_days("lunes a las 10", [MONDAYS]) == []
