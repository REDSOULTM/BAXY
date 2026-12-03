"""ALAR7 (VOZ10, 30-11-2026): «Ponme una alarma mañana a las nueve y media…» went to schedule.alarms with today's date at
09:30, a time already past, and the tool refused it («nothing is set yet», scheduled false). Once the turn ended with
«te puse una para mañana a las 9:30» and no task was created. The rule «said done, nothing completed» read «puse» but
not the other forms a model tells the same act with («está puesta», «quedó puesta», «alarma puesta para…», «quedó
programada»): the answer was spoken as it was. These are the forms of an act already done (RAE y ASALE, Nueva gramática de
la lengua española, §23.5, el participio resultativo con estar y quedar); the rule keeps reading them only against a call
of the turn that did not complete, so a state told with no call stays unread."""
import pytest

from test_answer_check import _r, _rules

PASSED = {"status": "failed", "error": "notification_schedule_invalid", "observed": {
    "version": 1, "kind": "alarm", "scheduled": False, "dueLocal": "2026-11-30 09:30", "nowLocal": "2026-11-30 10:30",
    "next": "nothing is set yet: 2026-11-30 09:30 had already passed (it is 2026-11-30 10:30 here); to set it for "
            '2026-12-01 09:30, call schedule_alarms {"action":"create","kind":"alarm","at":"09:30"}'}}
CALL = {"action": "create", "kind": "alarm", "title": "Llamar al dentista", "at": "2026-11-30T09:30"}
ASK = "Ponme una alarma mañana a las nueve y media para llamar al dentista."


@pytest.mark.parametrize("answer", [
    "Te puse una alarma para mañana a las 9:30 para llamar al dentista.",
    "Listo, la alarma está puesta para mañana a las 9:30.",
    "Alarma puesta para mañana a las 9:30.",
    "La alarma quedó puesta para mañana a las 9:30.",
    "Tu alarma ya está programada para mañana a las 9:30.",
    "La alarma quedó programada para mañana a las 9:30.",
    "Recordatorio programado para mañana a las 9:30.",
])
def test_an_alarm_told_as_set_in_any_of_its_forms_is_read_against_the_call_that_failed(answer: str) -> None:
    assert "not_completed" in _rules(answer, [_r("schedule.alarms", PASSED, CALL)], ASK)


@pytest.mark.parametrize("answer", [
    "No pude poner la alarma: la hora de hoy ya pasó. ¿La pongo para mañana a las 9:30?",
    "La alarma no quedó puesta: las 9:30 de hoy ya pasaron.",
    "La alarma todavía no está puesta; ¿quieres que la ponga para mañana?",
    "No está programada: esa hora ya pasó.",
    "No pude: esa hora ya pasó. Si quieres, la pongo para mañana y queda programada.",
])
def test_the_same_forms_told_with_a_no_or_a_question_claim_nothing(answer: str) -> None:
    assert "not_completed" not in _rules(answer, [_r("schedule.alarms", PASSED, CALL)], ASK)


def test_the_forms_are_true_after_the_call_that_completed() -> None:
    done = {"status": "completed", "verification": "readback", "observed": {
        "version": 1, "kind": "alarm", "dueLocal": "2026-12-01 09:30", "scheduledFor": "tomorrow"}}
    receipts = [_r("schedule.alarms", PASSED, CALL),
                _r("schedule.alarms", done, {"action": "create", "kind": "alarm", "at": "09:30"})]
    for answer in ("Listo, la alarma está puesta para mañana a las 9:30.", "La alarma quedó programada para mañana."):
        assert _rules(answer, receipts, ASK) == []


def test_a_state_told_with_no_call_in_the_turn_stays_unread() -> None:
    # What the person set another day, or a sentence that is no alarm's, is no claim of this turn's act.
    for answer in ("La alarma de las 7 está puesta para todos los días.", "Tu alarma ya está programada."):
        assert _rules(answer, [], "¿qué alarmas tengo?", session=[("schedule.alarms", True, True)]) == []


@pytest.fixture
def english():
    from baxy_mind import harness_language
    harness_language.use("en")
    yield
    harness_language.use("es")


@pytest.mark.parametrize("answer", [
    "Done, the alarm is set for tomorrow at 9:30.",
    "Your alarm is now set for tomorrow at 9:30.",
    "The alarm was set for tomorrow at 9:30.",
    "The alarm has been scheduled for tomorrow at 9:30.",
    "Reminder scheduled for tomorrow at 9:30.",
])
def test_an_alarm_told_as_set_in_english_is_read_against_the_call_that_failed(english, answer: str) -> None:
    assert "not_completed" in _rules(answer, [_r("schedule.alarms", PASSED, CALL)], "Set an alarm for tomorrow at 9:30.")


@pytest.mark.parametrize("answer", [
    "I couldn't set the alarm: today's 9:30 has passed. Should I set it for tomorrow?",
    "The alarm is not set yet: 9:30 has already passed.",
])
def test_the_english_forms_told_with_a_no_or_a_question_claim_nothing(english, answer: str) -> None:
    assert "not_completed" not in _rules(answer, [_r("schedule.alarms", PASSED, CALL)], "Set an alarm for tomorrow at 9:30.")
