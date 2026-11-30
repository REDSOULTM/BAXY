"""I171 (B1 of RVL26) and I172 (A1 of RVL28): «said_ring_hour» held reminders set right. I171 narrowed it to a call that
rings at the time of day of the request (VIVO6 T13: inMinutes 1440 at 19:55 for «las 10»), far from every clock time
named. RVL28 found the class it still hit: the reminder asked is itself at the time of the request («recuérdame mañana
por la tarde que el lunes a las 10 tengo examen» said at 17:00 → inMinutes 1440), so the right call was held, and the
result named an hour nobody said («22:00»). I172 measured it with the clock at the request: held, the 4B set the
reminder at the event's hour 27 of 35 even with no hour in the result; cand-157, with no such hold, 0 of 35. The hold is
gone: these calls run at the first attempt, and T13's chain is still held by «said_days» (days of the week said)."""
import datetime as dt
from pathlib import Path

from baxy_mind.mind import Mind
from test_mind_final import _call, _mind, _say
from test_mind_dias_dichos import T13, T13_CALL, _not_run

NOON = dt.datetime(2026, 11, 20, 13, 10)   # Friday, 13:10
FRIDAY = NOON.date()

# The rows of RVL26's table of B1 (each call is the right one for the words): all run at the first attempt.
EVENT_HOUR = (
    ("recuérdame mañana por la mañana que a las 6 de la tarde tengo partido", {"at": "09:00"}),
    ("recuérdame esta tarde que el lunes a las 10 tengo examen", {"at": "17:00"}),
    ("recuérdame mañana temprano que a las 5 recojo a los niños", {"at": "08:00"}),
    ("recuérdame esta noche que mañana a las 7 tengo vuelo", {"at": "21:00"}),
    ("recuérdame esta noche que mañana a las 8 tengo médico", {"at": "22:00"}),
    ("recuérdame esta noche que mañana a las 8 tengo médico", {"at": "21:00"}),
    ("despiértame a las 8 pero que suene dos antes", {"at": "06:00"}),
    ("recuérdame al mediodía que a las 6 tengo cita", {"at": "12:00"}),
    # the same rows with the call counted from now or dated
    ("recuérdame mañana por la mañana que a las 6 de la tarde tengo partido", {"at": "2026-11-21T09:00"}),
    ("recuérdame esta tarde que el lunes a las 10 tengo examen", {"inMinutes": 230}),
)

# Every row of the table of A1 of RVL28, each with the clock at the hour of the request and the right call.
RVL28_A1 = (
    ((17, 0), "recuérdame mañana por la tarde que el lunes a las 10 tengo examen", {"inMinutes": 1440}),
    ((21, 0), "recuérdame mañana por la noche que el sábado a las 7 tengo vuelo", {"inMinutes": 1440}),
    ((9, 0), "recuérdame mañana por la mañana que a las 6 de la tarde tengo partido", {"at": "09:00"}),
    ((9, 0), "recuérdame mañana por la mañana que a las 6 de la tarde tengo partido", {"inMinutes": 1440}),
    ((10, 10), "recuérdame mañana por la mañana que a las 6 de la tarde tengo partido", {"inMinutes": 1440}),
    ((8, 0), "recuérdame mañana temprano que a las 5 recojo a los niños", {"inMinutes": 1440}),
    ((6, 0), "despiértame mañana a las 8 pero que suene dos antes", {"inMinutes": 1440}),
    ((13, 10), "recuérdame mañana a esta misma hora que a las 6 tengo partido", {"inMinutes": 1440}),
    ((13, 10), "pon una alarma para mañana a esta hora, que a las 8 tengo que salir", {"inMinutes": 1440}),
    ((13, 10), "recuérdame en 24 horas que a las 6 tengo partido", {"inMinutes": 1440}),
    ((13, 10), "remind me tomorrow at this time that the meeting at 9 moved", {"inMinutes": 1440}),
    ((13, 10), "recuérdame el lunes a esta hora que el martes a las 9 es la reunión", {"at": "2026-11-23T13:10"}),
)


def _at_noon(monkeypatch, moment: dt.datetime = NOON) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    monkeypatch.setattr(Mind, "_now", staticmethod(lambda: moment))
    monkeypatch.setattr(Mind, "_today", staticmethod(lambda: moment.date()))


def _runs(tmp_path: Path, said: str, args: dict) -> None:
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", {"action": "create", "kind": "reminder", "title": "Aviso",
                                                          **args}), _say("¿A qué hora?")])
    assert mind.decide(1, said)["kind"] == "action", (said, args)
    assert _not_run(mind) == [], (said, args)


def test_a_reminder_set_at_its_own_hour_with_the_event_hour_in_the_words_runs(tmp_path: Path, monkeypatch) -> None:
    _at_noon(monkeypatch)
    for said, args in EVENT_HOUR:
        _runs(tmp_path, said, args)


def test_every_row_of_rvl28_a1_runs_at_the_first_attempt(tmp_path: Path, monkeypatch) -> None:
    # int-157l and int-157m held all twelve once (and int-157l named an hour nobody said in each of them)
    for (hour, minute), said, args in RVL28_A1:
        _at_noon(monkeypatch, dt.datetime.combine(FRIDAY, dt.time(hour, minute)))
        _runs(tmp_path, said, args)


def test_a_call_at_the_hour_of_the_request_with_no_days_said_runs(tmp_path: Path, monkeypatch) -> None:
    # what said_ring_hour held (VIVO6's one-off form «mañana a las 10» rung at the hour of the request): the model
    # decides, as in cand-157 (limit written in APLAZADOS and the notes)
    _at_noon(monkeypatch, dt.datetime(2026, 11, 19, 19, 55))
    for args in ({"inMinutes": 1440}, {"inSeconds": 86400}, {"at": "19:55"}, {"at": "19:57"},
                 {"at": "2026-11-20T19:55"}, {"inMinutes": 1440, "recurrence": "daily"}):
        _runs(tmp_path, "recuérdame mañana a las 10 de la mañana que revise las facturas", args)


def test_the_vivo6_t13_chain_is_still_held(tmp_path: Path, monkeypatch) -> None:
    # va-T13p / va-T13hp: «todos los lunes a las 10 de la mañana», both calls daily inMinutes 1440 at 19:54, held by
    # «said_days», with and without history
    _at_noon(monkeypatch, dt.datetime(2026, 11, 19, 19, 54))
    daily = _call("schedule_alarms", T13_CALL)
    for history in ([], ["abre la calculadora", "pon el volumen de la calculadora al 20"]):
        mind, _ = _mind(tmp_path, [daily, daily, _say("¿Lo hago como rutina?")])
        for words in history:
            mind.conversation.append({"role": "user", "content": words})
            mind.conversation.append({"role": "assistant", "content": "Hecho."})
        assert mind.decide(1, T13)["kind"] != "action"
        told = _not_run(mind)
        assert len(told) == 2 and all(body.get("error") != "ring_hour_not_said" for body in told)
