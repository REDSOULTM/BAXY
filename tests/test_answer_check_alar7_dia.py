"""ALAR7 (banco 30-11-2026, Esencial, base pre-w17f): the 4B wrote «mañana a las cinco menos cuarto» as at "16:55" (a clock time
alone, which the tool sets for the next time it comes: today) and «pasado mañana a las siete y veinte» as inMinutes 1440
(tomorrow); the results said so (scheduledFor «today» / «tomorrow», dueLocal) and the answers told «puesta para mañana…»
and «te he recordado para pasado mañana…»: 4 of 4. Rule ``ring_day``: the day an answer tells for an alarm or reminder it
set («para mañana», «hoy a las 8») against the day that call's result says it rings. Only the day words of the clock
(hoy, mañana, pasado mañana) and only after the words that give a day to a time; the model rewrites the answer once, in
words, from the facts."""
import datetime as dt

import pytest

from baxy_mind.answer_check import check
from test_answer_check import _r

TODAY = dt.date(2026, 11, 30)


def _set(due: str, scheduled: str, **more) -> dict:
    return {"status": "completed", "verification": "readback", "observed": {
        "version": 1, "kind": "alarm", "title": "Llamar", "dueLocal": due, "scheduledFor": scheduled, **more}}


def _rules(answer: str, receipts: list[dict]) -> list[str]:
    calls = [(r["op"], r["completed"], r["read"]) for r in receipts]
    return [f["rule"] for f in check(answer, "ponme una alarma", receipts, calls, today=TODAY)]


TODAY_RING = [_r("schedule.alarms", _set("2026-11-30 16:55", "today"), {"action": "create", "at": "16:55"})]
TOMORROW_RING = [_r("schedule.alarms", _set("2026-12-01 10:30", "tomorrow"), {"action": "create", "inMinutes": 1440})]


@pytest.mark.parametrize("answer", [
    "¡Alarma puesta para mañana a las 16:55 para que llames a Marisa!",
    "Listo, la alarma de mañana a las 16:55 está puesta.",
    "Quedó para pasado mañana a las 16:55.",
])
def test_a_day_told_that_is_not_the_day_the_result_says_it_rings_is_found(answer: str) -> None:
    assert "ring_day" in _rules(answer, TODAY_RING)


@pytest.mark.parametrize("answer", [
    "¡Ya está! Te he recordado para pasado mañana a las siete y veinte.",
    "Quedó puesto para hoy a las 10:30.",
    "Te he recordado que saques la basura a las 10:30 de mañana pasado mañana.",
])
def test_a_reminder_of_tomorrow_told_as_another_day_is_found(answer: str) -> None:
    assert "ring_day" in _rules(answer, TOMORROW_RING)


@pytest.mark.parametrize("answer", [
    "Listo, la alarma está puesta para hoy a las 16:55.",
    "Te la puse para hoy, a las 16:55 de la tarde.",
    "Suena hoy a las 16:55; mañana no.",
    # The day word of another clause, not the day it rings: a title, a time of the day, a question.
    "Puse la alarma a las 16:55 para que llames mañana a Marisa.",
    "Alarma puesta a las 16:55 de la tarde; esta mañana no sonó nada.",
    "¿La quieres para mañana a las 16:55?",
    "No la puse para mañana: quedó para hoy a las 16:55.",
    "No la puse para mañana.",
    "Alarma puesta a las 16:55. Esta mañana a las 8 sonó la otra.",
    "Recordatorio puesto para hoy a las 16:55. Las alarmas de la mañana a las 8 siguen igual.",
    "I set it for today at 16:55. I'll stay quiet until tomorrow.",
])
def test_the_day_that_is_right_or_that_is_no_claim_of_the_day_is_not_found(answer: str) -> None:
    assert "ring_day" not in _rules(answer, TODAY_RING)


def test_a_day_told_to_the_person_in_a_question_is_no_claim() -> None:
    assert "ring_day" not in _rules("Puse la alarma para hoy a las 16:55. ¿Te la pongo para mañana a las 16:55?", TODAY_RING)
    assert "ring_day" not in _rules("¿La quieres para mañana a las 16:55? Ahora suena hoy a las 16:55.", TODAY_RING)


def test_a_clock_time_past_today_that_moved_to_tomorrow_is_told_with_both_days() -> None:
    moved = [_r("schedule.alarms", _set("2026-12-01 08:50", "tomorrow", movedToNextDay=True, nowLocal="2026-11-30 10:30"),
                {"action": "create", "at": "08:50"})]
    for answer in ("Lo puse para mañana a las 8:50, porque hoy ya pasó esa hora.",
                   "La alarma está puesta para mañana a las 8:50. ¿La cambio a hoy?"):
        assert "ring_day" not in _rules(answer, moved)
    assert "ring_day" in _rules("Listo, alarma puesta para hoy a las 8:50.", moved)


def test_nothing_is_read_without_a_completed_alarm_or_without_the_clock() -> None:
    failed = [_r("schedule.alarms", {"status": "failed", "error": "notification_schedule_invalid"}, {"action": "create"})]
    assert "ring_day" not in _rules("La alarma para mañana a las 9:30 no se pudo poner.", failed)
    listed = [_r("schedule.alarms", {"status": "completed", "verification": "output_only", "observed": {"count": 0}},
                 {"action": "list"})]
    assert "ring_day" not in _rules("No tienes alarmas para mañana.", listed)
    calls = [(r["op"], r["completed"], r["read"]) for r in TODAY_RING]
    assert "ring_day" not in [f["rule"] for f in check("Alarma puesta para mañana a las 16:55.", "x", TODAY_RING, calls)]


def test_a_date_further_away_is_compared_with_its_own_days_from_today() -> None:
    far = [_r("schedule.alarms", _set("2026-12-03 11:00", "Thursday 2026-12-03"), {"action": "create", "at": "2026-12-03T11:00"})]
    assert "ring_day" not in _rules("Alarma puesta para el jueves 3 de diciembre a las once.", far)
    assert "ring_day" in _rules("Alarma puesta para mañana a las once.", far)
