"""ALAR7H (banco del 30-11-2026, N1 s1, Esencial): «ponme una alarma para mañana a las siete y cuarto de la mañana…»; the 4B
called schedule.alarms with at "07:45", the result said dueLocal 2026-12-01 07:45, and the answer told «Puse la alarma para
mañana a las siete y cuarto de la mañana…»: the day was right, the hour false. Rule ``ring_clock``, sister of ``ring_day``: the
clock times an answer tells (read by routine_guide.spoken, Spanish or English, words or digits) against the HH:MM of the
dueLocal of the alarms the turn set; a finding only when it tells one or more and none is one of them. A time said without the
half of the day («7:45») agrees with both readings of the 12-hour clock. The model rewrites the answer once, from the facts."""
import datetime as dt

import pytest

from baxy_mind.answer_check import check
from test_answer_check import _r

TODAY = dt.date(2026, 11, 30)


def _set(due: str, scheduled: str = "tomorrow", **more) -> dict:
    return {"status": "completed", "verification": "readback", "observed": {
        "version": 1, "kind": "alarm", "title": "Llevar el coche al taller", "dueLocal": due, "scheduledFor": scheduled,
        **more}}


def _ring(due: str, at: str) -> list[dict]:
    return [_r("schedule.alarms", _set(due), {"action": "create", "at": at, "kind": "alarm",
                                              "title": "Llevar el coche al taller"})]


def _findings(answer: str, receipts: list[dict]) -> list[dict]:
    calls = [(r["op"], r["completed"], r["read"]) for r in receipts]
    return [f for f in check(answer, "ponme una alarma", receipts, calls, today=TODAY) if f["rule"] == "ring_clock"]


MORNING = _ring("2026-12-01 07:45", "07:45")
EVENING = _ring("2026-12-01 19:45", "19:45")
NOON = _ring("2026-12-01 12:00", "12:00")
TWO = MORNING + _ring("2026-12-01 19:00", "19:00")


def test_n1_s1_literal_the_hour_told_is_not_the_hour_set() -> None:
    found = _findings("Puse la alarma para mañana a las siete y cuarto de la mañana para que te recuerde llevar el coche al "
                      "taller. ¿Quieres que te diga algo más?", MORNING)
    assert [f["rule"] for f in found] == ["ring_clock"]
    assert "2026-12-01 07:45" in found[0]["fact"] and "7:45 de la mañana" in found[0]["fact"]
    assert "siete y cuarto" in found[0]["said"]


@pytest.mark.parametrize("answer, receipts", [
    ("Alarma puesta para mañana a las 7:15.", MORNING),                                   # digits, no half of the day
    ("Listo: suena mañana a las 7:45 PM.", MORNING),                                       # 12 h, the other half
    ("Quedó para mañana a las ocho menos cuarto de la tarde.", MORNING),                   # words, the other half
    ("Te la puse para mañana a las 19.15.", MORNING),                                      # 24 h with a dot
    ("Alarma puesta para mañana a las siete y cuarto de la mañana.", EVENING),             # 24 h result, morning told
    ("Done, I set it for tomorrow at quarter past seven.", MORNING),                       # English words
    ("Te lo recuerdo mañana a mediodía.", MORNING),                                        # mediodía
    ("Puse dos alarmas: a las 7:15 y a las 8 de la tarde.", TWO),                          # two told, none set
])
def test_a_clock_told_that_is_none_of_the_set_ones_is_found(answer: str, receipts: list[dict]) -> None:
    assert _findings(answer, receipts)


@pytest.mark.parametrize("answer, receipts", [
    ("¡Listo! La alarma está puesta para mañana a las 7:45 a.m. para recordarte llevar el coche al taller.", MORNING),
    ("Puse la alarma para mañana a las ocho menos cuarto de la mañana.", MORNING),       # words
    ("Quedó para mañana a las siete cuarenta y cinco.", MORNING),                        # words without the half
    ("Quedó para mañana a las 7:45.", EVENING),                                          # 7:45 is also 19:45
    ("Suena mañana a las 19:45.", EVENING),                                              # 24 h
    ("Te la puse para mañana a las ocho menos cuarto de la tarde.", EVENING),
    ("Alarm set for tomorrow at 7:45 AM.", MORNING),                                     # English digits
    ("Alarm set for tomorrow at quarter to eight.", MORNING),                            # English words
    ("Te lo recuerdo mañana a mediodía.", NOON),
    ("Listo, alarma puesta para mañana.", MORNING),                                      # no clock told
    ("Puse la alarma a las 7:45; ahora son las 10:30.", MORNING),                        # two told, one set
    ("No la puse a las 7:15: quedó a las 7:45.", MORNING),
    ("No la puse a las 7:15.", MORNING),                                                 # a time the clause denies
    ("Puse la alarma a las 7:45 y mañana por la tarde te aviso.", MORNING),              # the half of another clause
    ("Puse dos alarmas: a las 7:45 y a las 7 de la tarde.", TWO),                        # two alarms, both right
    ("Puse la alarma para el 15 de diciembre y subí el volumen al 30.", MORNING),       # numbers that are no clock
    ("Tu alarma suena en 45 minutos.", MORNING),
    ("¿La quieres a las 7:15?", MORNING),                                                # a question is no claim
])
def test_a_clock_that_is_set_or_no_clock_at_all_is_not_found(answer: str, receipts: list[dict]) -> None:
    assert not _findings(answer, receipts)


def test_nothing_is_read_without_a_completed_alarm() -> None:
    failed = [_r("schedule.alarms", {"status": "failed", "error": "notification_schedule_invalid"}, {"action": "create"})]
    assert not _findings("La alarma de mañana a las 7:15 no se pudo poner.", failed)
    listed = [_r("schedule.alarms", {"status": "completed", "verification": "output_only", "observed": {"count": 0}},
                 {"action": "list"})]
    assert not _findings("No tienes alarmas a las 7:15.", listed)
