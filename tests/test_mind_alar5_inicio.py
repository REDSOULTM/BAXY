"""ALAR5 (VIVOE2 E11/E16 y VIVO8 R4/R7: «ponme un recordatorio diario a las 7 a partir del lunes» dicho un sábado, el 4B
escribió `at` 2026-11-24 —el martes— o «07:00» —el domingo— y dijo «a partir del lunes»): una llamada diaria con UN día de
la semana dicho una vez que empieza otro día vuelve con el dato (el primer disparo y la fecha del próximo día dicho);
la misma llamada otra vez NO corre (ALAR6: y el texto lo dice); la que empieza en el día dicho corre sin más."""
import datetime as dt
import json

from baxy_mind.mind import Mind, ring_start_not_run
from test_mind_final import _call, _mind, _say

SATURDAY = dt.datetime(2026, 11, 21, 11, 0)


def _at_saturday(monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    monkeypatch.setattr(Mind, "_now", staticmethod(lambda: SATURDAY))
    monkeypatch.setattr(Mind, "_today", staticmethod(lambda: SATURDAY.date()))


def _not_run(mind) -> list[dict]:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    return told


def _create(at: str, kind: str = "reminder", recurrence: str = "daily") -> dict:
    return _call("schedule_alarms", {"action": "create", "kind": kind, "at": at, "recurrence": recurrence,
                                     "title": "t"})


def test_a_daily_call_that_starts_the_day_after_the_one_said_goes_back_with_the_dates(tmp_path, monkeypatch) -> None:
    _at_saturday(monkeypatch)
    for said, day, nxt in (("ponme un recordatorio diario a las 7 a partir del lunes", "Monday", "2026-11-23"),
                           ("desde el jueves en adelante, avísame diariamente a las 6 de la mañana para revisar el correo",
                            "Thursday", "2026-11-26")):
        for at in ("2026-11-24T07:00", "2026-11-27T07:00", "07:00"):
            mind, _ = _mind(tmp_path, [_create(at), _say("Listo.")])
            mind.decide(1, said)
            held = _not_run(mind)
            assert held and f"The next {day} is {nxt}" in held[0]["reason"], (said, at, held)


def test_the_call_that_starts_on_the_day_said_runs(tmp_path, monkeypatch) -> None:
    _at_saturday(monkeypatch)
    mind, _ = _mind(tmp_path, [_create("2026-11-23T07:00"), _say("Listo.")])
    mind.decide(1, "ponme un recordatorio diario a las 7 a partir del lunes")
    assert not [t for t in _not_run(mind) if "next Monday" in t.get("reason", "")]


def test_the_same_call_again_does_not_run_and_says_why(tmp_path, monkeypatch) -> None:
    _at_saturday(monkeypatch)
    mind, _ = _mind(tmp_path, [_create("2026-11-24T07:00"), _create("2026-11-24T07:00"), _say("No quedó puesta.")])
    mind.decide(1, "ponme un recordatorio diario a las 7 a partir del lunes")
    held = _not_run(mind)
    assert len(held) == 2 and held[1]["error"] == "ring_start_not_asked"
    assert "the next Monday is 2026-11-23" in held[1]["reason"] and "short question" in held[1]["next"]


def test_the_first_hold_promises_only_what_the_program_does_with_the_same_call_again(tmp_path, monkeypatch) -> None:
    """ALAR6 (B1 de RVAL5): el primer resultado decía «the same call again sets it» y la misma llamada otra vez cae en
    ring_start_again y no corre. El texto de la retención y lo que el programa hace con la llamada siguiente no pueden
    contradecirse: se mide con las dos llamadas, sin leer palabras del texto más que la promesa."""
    _at_saturday(monkeypatch)
    said = "ponme un recordatorio diario a las 7 a partir del lunes"
    for at in ("2026-11-24T07:00", "07:00"):
        mind, _ = _mind(tmp_path, [_create(at), _create(at), _say("No quedó puesta.")])
        mind.decide(1, said)
        held = _not_run(mind)
        assert len(held) == 2 and held[1]["error"] == "ring_start_not_asked", (at, held)   # the same call does not run
        first = held[0]["reason"]
        assert "same call again sets it" not in first and "same call again runs" not in first, first
        assert "The same call again does not run; a call that rings first on Monday does" in first, first
        # and what it does say runs: a call whose first ring is on the day said
        mind, _ = _mind(tmp_path, [_create(at), _create("2026-11-23T07:00"), _say("Listo.")])
        mind.decide(1, said)
        assert len(_not_run(mind)) == 1


def test_the_call_on_the_day_said_after_the_hold_runs(tmp_path, monkeypatch) -> None:
    _at_saturday(monkeypatch)
    mind, _ = _mind(tmp_path, [_create("2026-11-24T07:00"), _create("2026-11-23T07:00"), _say("Listo.")])
    mind.decide(1, "ponme un recordatorio diario a las 7 a partir del lunes")
    assert len(_not_run(mind)) == 1


def test_a_daily_call_with_no_day_said_or_every_week_is_not_held_by_this(tmp_path, monkeypatch) -> None:
    _at_saturday(monkeypatch)
    for said in ("ponme un recordatorio diario a las 7 de la mañana", "recuérdame todos los días a las 7 que tome agua"):
        mind, _ = _mind(tmp_path, [_create("2026-11-22T07:00"), _say("Listo.")])
        mind.decide(1, said)
        assert not [t for t in _not_run(mind) if "next " in t.get("reason", "")], said


def test_the_result_says_only_data() -> None:
    body = json.loads(ring_start_not_run({0}, dt.datetime(2026, 11, 24, 7, 0), dt.date(2026, 11, 21)))
    assert body["status"] == "not_run" and body["days"] == ["Monday"]
    assert "Tuesday 2026-11-24" in body["reason"] and "The next Monday is 2026-11-23" in body["reason"]


FRIDAY = dt.datetime(2026, 11, 20, 10, 0)


def _at_friday(monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    monkeypatch.setattr(Mind, "_now", staticmethod(lambda: FRIDAY))
    monkeypatch.setattr(Mind, "_today", staticmethod(lambda: FRIDAY.date()))


def _held_by_start(mind) -> list[dict]:
    return [t for t in _not_run(mind) if t.get("error", "").startswith("ring_start")
            or "this call rings every day, first on" in t.get("reason", "")]


def test_a_day_said_inside_what_is_to_be_remembered_is_no_start_of_a_daily_call(tmp_path, monkeypatch) -> None:
    """FIX168 (A1 de RVL35): una diaria pedida «todos los días» con un día dentro del texto a recordar corría con cand-167c
    y alar5 la retenía: sólo corría la que empezaba el jueves. La que empieza mañana (lo pedido) corre."""
    _at_saturday(monkeypatch)
    for said in ("recuérdame todos los días a las 9 de la noche sacar la basura, que el jueves pasa el camión",
                 "a diario a las once de la noche recuérdame regar las plantas, que el sábado me voy de viaje",
                 "ponme una alarma diaria a las siete y cuarto, que el martes llevo el coche al taller"):
        for at in ("2026-11-22T21:00", "21:00"):
            mind, _ = _mind(tmp_path, [_create(at), _say("Listo.")])
            mind.decide(1, said)
            assert not _held_by_start(mind), (said, at, _not_run(mind))


def test_a_day_after_today_is_no_start_either(tmp_path, monkeypatch) -> None:
    """«desde hoy viernes» dicho un viernes pasada la hora: la correcta empieza mañana, no el viernes siguiente."""
    _at_friday(monkeypatch)
    mind, _ = _mind(tmp_path, [_create("2026-11-21T06:30"), _say("Listo.")])
    mind.decide(1, "ponme una alarma diaria a las 6:30 desde hoy viernes")
    assert not _held_by_start(mind), _not_run(mind)


def test_a_day_tied_to_the_start_or_the_end_still_holds_the_daily_call(tmp_path, monkeypatch) -> None:
    """Lo de ALAR5/ALAR6 no se pierde: el día atado a un inicio («a partir del», «desde el», «empezando este»,
    «que arranque el», «en adelante») o a un fin («hasta el») sigue reteniendo la que empieza otro día."""
    _at_saturday(monkeypatch)
    for said in ("ponme una alarma diaria a las 7 a partir del lunes",
                 "Oye, ponme una alarma todos los días a las seis y media desde el martes en adelante, pa' pasear al perro",
                 "agendame un recordatorio diario a las nueve de la noche empezando este miércoles, que tomo la pastilla",
                 "ponme una alarma diaria a las 5:45 que arranque el jueves, es pa' ir al gym",
                 "avísame todos los días a las 8 de la mañana de lunes en adelante",
                 "set a daily reminder at 7 starting next Monday",
                 "ponme un recordatorio a diario a las 8 de la noche hasta el viernes"):
        mind, _ = _mind(tmp_path, [_create("2026-11-22T07:00"), _say("Listo.")])
        mind.decide(1, said)
        assert _held_by_start(mind), said
