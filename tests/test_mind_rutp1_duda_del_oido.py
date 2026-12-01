"""RUTP1 (VOZ10, 30-11): a routine's «¿La guardo?» stayed open and swallowed what the person said next whenever the ear
was unsure of a word (voice.UNSURE_P): the guide answered every turn «No te oí bien. …¿La guardo?» with no model read, so
a «no» heard with a doubt did not close it and a question or an order after it was never attended. The doubt of the ear
only keeps the guide from taking a routine's content or a «sí» from doubtful words; a «no», a «cancela» or words the model
reads as another request are not a risk and are taken as when the ear was sure."""
from __future__ import annotations

import json
from pathlib import Path

from baxy_mind import routine_guide
from test_mind_final import _say
from test_mind_rut14_rutinas import _opened, _read

# an invented routine (RVRUT1 L4: not the dialogue of test_mind_rut14_rutinas)
TEXT = "hora de regar las plantas del balcón"
FIRST = f"quiero que todos los lunes, miércoles y viernes a las 10 de la mañana digas {TEXT}"
REPEATED = f"Los lunes, miércoles y viernes a las 10:00 de la mañana, te digo: «{TEXT}». ¿La guardo?"
TIMED = _read(trigger="time", hour=10, half="am", repeat="days", days=["mon", "wed", "fri"], text=TEXT)

CAPITAL = "¿Cuál es la capital de Australia?"
UNSURE_NO = [("no", 0.35)]
UNSURE_CAPITAL = [("Australia", 0.4)]


def _at_the_question(tmp_path: Path, reads: list, replies: list | None = None):
    mind, server = _opened(tmp_path, [TIMED, *reads], replies=replies)
    first = mind.decide(1, FIRST)
    assert first["kind"] == "conversation" and first["reply"] == REPEATED
    assert mind._guide is not None and mind._guide.step == "confirm"
    return mind, server


def test_a_no_the_ear_was_unsure_of_closes_the_question(tmp_path: Path) -> None:
    mind, server = _at_the_question(tmp_path, [])
    said = mind.decide(2, "no", None, UNSURE_NO)
    assert said["kind"] == "conversation" and said["reply"] == "No la guardé."
    assert mind._guide is None


def test_a_cancel_the_ear_was_unsure_of_closes_the_question(tmp_path: Path) -> None:
    mind, server = _at_the_question(tmp_path, [])
    said = mind.decide(2, "cancela", None, [("cancela", 0.3)])
    assert said["kind"] == "conversation" and mind._guide is None
    assert "No te oí bien" not in said["reply"]


def test_another_request_the_ear_was_unsure_of_is_the_models_turn_not_the_guides_question(tmp_path: Path) -> None:
    mind, server = _at_the_question(tmp_path, [_read("other")], replies=[_say("La capital de Australia es Canberra.")])
    said = mind.decide(2, CAPITAL, None, UNSURE_CAPITAL)
    assert said["reply"] == "La capital de Australia es Canberra."
    assert mind._guide is None
    # the model read that the routine was left unsaved (RUTP2, blind review M2)
    assert routine_guide.LEFT_NOTE in json.dumps(server.bodies[-1], ensure_ascii=False)


def test_the_voice_sequence_a_no_with_doubt_then_a_question_then_an_order(tmp_path: Path) -> None:
    mind, server = _at_the_question(tmp_path, [],
                                    replies=[_say("La capital de Australia es Canberra."), _say("¿Qué le digo?")])
    said = [mind.decide(2, "no", None, UNSURE_NO), mind.decide(3, CAPITAL, None, UNSURE_CAPITAL),
            mind.decide(4, "Mándale un WhatsApp a abuela diciendo que llego tarde.", None, [("abuela", 0.4)])]
    assert [turn["reply"] for turn in said] == ["No la guardé.", "La capital de Australia es Canberra.", "¿Qué le digo?"]
    # the question and the order reached the model, and nothing proposed to save the routine
    assert len(server.bodies) == 3 and mind._guide is None
    assert not any(turn["kind"] == "call" for turn in said)


def test_a_yes_the_ear_was_unsure_of_still_saves_nothing(tmp_path: Path) -> None:
    mind, server = _at_the_question(tmp_path, [])
    said = mind.decide(2, "sí", None, [("sí", 0.3)])
    assert said["kind"] == "conversation" and said["reply"].startswith("No te oí bien.")
    assert REPEATED in said["reply"] and mind._guide is not None and mind._guide.step == "confirm"


def test_an_answer_that_changes_the_routine_heard_with_doubt_is_not_taken(tmp_path: Path) -> None:
    # the model reads «mejor a las 9» as a change of the routine: heard with doubt it is not taken, the question again
    changed = _read("answer", trigger="time", hour=9, half="am", repeat="days", days=["mon", "wed", "fri"])
    mind, server = _at_the_question(tmp_path, [changed])
    said = mind.decide(2, "mejor a las nueve de la mañana", None, [("nueve", 0.3)])
    assert said["reply"].startswith("No te oí bien.") and REPEATED in said["reply"]
    assert mind._guide.when.hour == 10


def test_a_read_the_model_cannot_give_keeps_a_short_reply_asked_again(tmp_path: Path) -> None:
    mind, server = _at_the_question(tmp_path, ["no sé"])
    said = mind.decide(2, "quizá luego", None, [("quizá", 0.3)])
    assert said["reply"].startswith("No te oí bien.") and mind._guide is not None


def _sure_and_unsure(tmp_path: Path, reads: list, said: list[str], replies: list | None = None) -> tuple[list, list]:
    """RUTP2 (blind review B1 of RUTP1's second commit): the same words and the same readings of the model, once heard
    sure and once with the ear unsure of their longest word: what BAXY says and whether the guide is still open."""
    turns = []
    for name, doubt in (("sure", False), ("unsure", True)):
        (tmp_path / name).mkdir()
        mind, server = _at_the_question(tmp_path / name, list(reads), list(replies or []))
        run = []
        for n, text in enumerate(said, start=2):
            word = max(text.replace("¿", " ").replace("?", " ").split(), key=len)
            step = mind.decide(n, text, None, [(word, 0.3)]) if doubt else mind.decide(n, text)
            run.append((step["kind"], step.get("reply"), mind._guide is not None))
        turns.append(run)
    return turns[0], turns[1]


def test_an_answer_that_adds_nothing_heard_with_doubt_is_taken_as_in_a_sure_turn(tmp_path: Path) -> None:
    # The 4B reads «¿Qué hora es?» at «¿La guardo?» as an answer that changes nothing. RUTP1's second commit judged it,
    # heard with doubt only, by Guide.leaves's form (it left the guide), where a sure turn takes the model's reading:
    # asked again once with what there is, and «No la guardé.» at the second (RUT14B). The doubt only keeps words from
    # filling the routine or giving the «sí»: the reading of the model decides the rest as in a sure turn.
    nothing = _read("answer", trigger="time", hour=10, half="am", repeat="days", days=["mon", "wed", "fri"], text=TEXT)
    sure, unsure = _sure_and_unsure(tmp_path, [nothing, nothing], ["¿Qué hora es?", "léemela otra vez"])
    assert unsure == sure
    assert sure[0][1].endswith(REPEATED) and sure[0][2]
    assert sure[1][1] == "No la guardé." and not sure[1][2]


def test_a_read_the_model_cannot_give_is_judged_by_form_as_in_a_sure_turn(tmp_path: Path) -> None:
    # no reading (the server wrote no reading): longer words that are neither «sí» nor «no» leave the guide, unsaved,
    # heard sure or with doubt alike (Guide.leaves, RUT9); a short reply is asked again (the test before)
    sure, unsure = _sure_and_unsure(tmp_path, ["no sé"], ["ponme algo de música tranquila"], [_say("Vale.")])
    assert unsure == sure == [("conversation", "Vale.", False)]


YES_WORDS = "me parece perfecto, adelante con eso"


def test_a_yes_read_from_doubtful_words_is_asked_again(tmp_path: Path) -> None:
    # RUTP2 (blind review M-2): the model reads them as the «sí»; heard with doubt they never save, nor end the guide
    mind, server = _at_the_question(tmp_path, [_read("yes")])
    said = mind.decide(2, YES_WORDS, None, [("perfecto", 0.3)])
    assert said["kind"] == "conversation" and said["reply"].startswith("No te oí bien.") and REPEATED in said["reply"]
    assert mind._guide is not None and mind._guide.step == "confirm" and len(server.asked) == 2


def test_a_yes_heard_with_doubt_after_an_answer_that_adds_nothing_is_asked_again_not_ended(tmp_path: Path) -> None:
    # RUTP2: the answer that adds nothing counts once (RUT14B), as in a sure turn; a «sí» heard with doubt after it is
    # no second answer of that kind: it is asked again, and the guide is not ended with «No la guardé.»
    nothing = _read("answer", trigger="time", hour=10, half="am", repeat="days", days=["mon", "wed", "fri"], text=TEXT)
    mind, server = _at_the_question(tmp_path, [nothing, _read("yes")])
    assert mind.decide(2, "léemela otra vez", None, [("léemela", 0.3)])["reply"].endswith(REPEATED)
    said = mind.decide(3, YES_WORDS, None, [("perfecto", 0.3)])
    assert said["reply"].startswith("No te oí bien.") and REPEATED in said["reply"]
    assert mind._guide is not None and mind._guide.step == "confirm"


def test_a_yes_read_from_doubtful_words_after_an_answer_that_adds_nothing_is_asked_again(tmp_path: Path) -> None:
    # RVRUT1 (I1): a sure answer that adds nothing first (counted once, RUT14B), then words heard with doubt that the
    # model reads as the «sí»: asked again, never «No la guardé.» against their «sí»
    nothing = _read("answer", trigger="time", hour=10, half="am", repeat="days", days=["mon", "wed", "fri"], text=TEXT)
    mind, server = _at_the_question(tmp_path, [nothing, _read("yes")])
    assert mind.decide(2, "léemela otra vez")["reply"].endswith(REPEATED)
    said = mind.decide(3, YES_WORDS, None, [("perfecto", 0.3)])
    assert said["reply"].startswith("No te oí bien.") and REPEATED in said["reply"]
    assert mind._guide is not None and mind._guide.step == "confirm"


def test_a_bare_yes_heard_with_doubt_is_asked_again_never_counted_as_an_answer_that_adds_nothing(tmp_path: Path) -> None:
    # RVRUT2 (I1 a): «pues dale, como quieras» is a «sí» the 4B reads as an answer carrying nothing of a routine
    # (Read.bare). In a sure turn SIS3's closed question decides whether it is the «sí»; heard with doubt the same
    # question is asked, only to tell what it was, never to save: a «sí» is asked again, as any doubtful «sí» (rutp2
    # counted it as a second answer that adds nothing and ended the guide with «No la guardé.» against their «sí»)
    nothing = _read("answer", trigger="time", hour=10, half="am", repeat="days", days=["mon", "wed", "fri"], text=TEXT)
    mind, server = _opened(tmp_path, [TIMED, nothing, _read("answer")], yeses=["now"])
    assert mind.decide(1, FIRST)["reply"] == REPEATED
    assert mind.decide(2, "léemela otra vez")["reply"].endswith(REPEATED)
    said = mind.decide(3, "pues dale, como quieras", None, [("quieras", 0.3)])
    assert said["kind"] == "conversation" and said["reply"].startswith("No te oí bien.") and REPEATED in said["reply"]
    assert mind._guide is not None and mind._guide.step == "confirm"
    assert len(server.yes_asked) == 1


def test_an_order_read_bare_heard_with_doubt_leaves_at_the_second_as_in_a_sure_turn(tmp_path: Path) -> None:
    # RVRUT2 (I1 a): an order the 4B reads as an answer carrying nothing («¿Qué hora es?», VOZ10) is no «sí» to the
    # closed question: heard with doubt it counts as in a sure turn, asked once and «No la guardé.» at the second
    turns = []
    for name, doubt in (("sure", False), ("unsure", True)):
        (tmp_path / name).mkdir()
        mind, server = _opened(tmp_path / name, [TIMED, _read("answer"), _read("answer")], yeses=["later", "later"])
        assert mind.decide(1, FIRST)["reply"] == REPEATED
        run = []
        for n in (2, 3):
            step = mind.decide(n, "¿Qué hora es?", None, [("hora", 0.3)]) if doubt else mind.decide(n, "¿Qué hora es?")
            run.append((step["kind"], step.get("reply"), mind._guide is not None))
        turns.append((run, len(server.yes_asked)))
    assert turns[1] == turns[0]
    run = turns[0][0]
    assert run[0][1].endswith(REPEATED) and run[0][2]
    assert run[1] == ("conversation", "No la guardé.", False)


UNTIMED = _read(trigger="time", repeat="days", days=["mon", "wed", "fri"], text=TEXT)
UNTIMED_FIRST = f"quiero que todos los lunes, miércoles y viernes digas {TEXT}"


def _at_the_hour(tmp_path: Path, reads: list, replies: list | None = None, yeses: list | None = None):
    mind, server = _opened(tmp_path, [UNTIMED, *reads], yeses=yeses, replies=replies)
    first = mind.decide(1, UNTIMED_FIRST)
    assert first["kind"] == "conversation" and first["reply"] == "¿A qué hora?"
    assert mind._guide is not None and mind._guide.step == "when"
    return mind, server


def test_a_yes_heard_with_doubt_after_an_answer_that_adds_nothing_at_the_hour_is_asked_again(tmp_path: Path) -> None:
    # RVRUT2 (I1 b): at «¿A qué hora?», a sure answer that adds nothing, then words heard with doubt the model reads as
    # «sí»: take's second unread would leave the guide, and rutp2 looked at «left» before the «sí»; a doubtful «sí» is
    # always asked again, at every step
    nothing = _read("answer", trigger="time", repeat="days", days=["mon", "wed", "fri"], text=TEXT)
    mind, server = _at_the_hour(tmp_path, [nothing, _read("yes")], replies=[_say("Vale.")])
    assert mind.decide(2, "léemela otra vez")["reply"].endswith("¿A qué hora?")
    before = len(server.bodies)
    said = mind.decide(3, YES_WORDS, None, [("perfecto", 0.3)])
    assert said["kind"] == "conversation" and said["reply"].startswith("No te oí bien.")
    assert mind._guide is not None and mind._guide.step == "when" and len(server.bodies) == before


def test_a_no_heard_with_doubt_twice_at_the_hour_is_as_in_a_sure_turn(tmp_path: Path) -> None:
    # RVRUT2 (I2): at «¿A qué hora?», «no, mejor no» the model reads as «no» changes nothing of the routine: in a sure
    # turn it is asked again once with what there is, and the second is the model's turn (LEFT_NOTE). rutp2 asked
    # every doubtful «no» again («No te oí bien») without counting it, for as long as the ear doubted
    turns = []
    for name, doubt in (("sure", False), ("unsure", True)):
        (tmp_path / name).mkdir()
        mind, server = _at_the_hour(tmp_path / name, [_read("no"), _read("no")], replies=[_say("Vale, no la guardo.")])
        run = []
        for n in (2, 3):
            step = (mind.decide(n, "no, mejor no", None, [("mejor", 0.3)]) if doubt
                    else mind.decide(n, "no, mejor no"))
            run.append((step["kind"], step.get("reply"), mind._guide is not None))
        turns.append((run, routine_guide.LEFT_NOTE in json.dumps(server.bodies[-1], ensure_ascii=False)))
    assert turns[1] == turns[0]
    run, noted = turns[0]
    assert run[0][1].endswith("¿A qué hora?") and run[0][2]
    assert run[1] == ("conversation", "Vale, no la guardo.", False) and noted


# RVRUT2 (I3): in a change or a deletion the guide asks the model for no reading; the guide's form decides. Words heard
# with doubt that answer nothing were asked again («No te oí bien») and never counted toward leaving at the second, so
# two questions heard with doubt in a row never left the guide: now they count as in a sure turn.
EARLY = {"id": "r-0006a0", "name": "06:30", "trigger": {"at": "06:30", "repeat": "daily"}, "active": True,
         "steps": [{"say": "Arriba, que llegas tarde"}]}
LATE = {"id": "r-0021b0", "name": "21:00", "trigger": {"at": "21:00", "repeat": "days", "days": ["mon", "fri"]},
        "active": True, "steps": [{"say": "Recoge la cocina"}]}
OTHER = "¿Cuál es la capital de Australia?"


def _two_questions(mind, server, doubt: bool) -> list:
    server.replies.append(_say("Canberra."))
    run = []
    for n in (5, 6):
        step = mind.decide(n, OTHER, None, UNSURE_CAPITAL) if doubt else mind.decide(n, OTHER)
        run.append((step["kind"], step.get("reply"), mind._guide is not None))
    return run


def test_two_other_questions_heard_with_doubt_at_what_to_change_leave_the_guide_at_the_second(tmp_path: Path) -> None:
    from test_mind_int36g_rutina_por_hora import _opened as _have_opened
    runs = []
    for name, doubt in (("sure", False), ("unsure", True)):
        (tmp_path / name).mkdir()
        mind, server = _have_opened(tmp_path / name, [{"a": "change", "r": "06:30"}],
                                    [_read(hour=6, minute=30, half="am")], routines=[EARLY, LATE])
        assert mind.decide(1, "Quiero cambiar la de las 06:30.")["reply"].startswith("¿Qué cambio de «06:30»")
        runs.append(_two_questions(mind, server, doubt))
    sure, unsure = runs
    assert sure[0][2] and unsure[0][2] and unsure[0][1].startswith("No te oí bien.")
    assert unsure[1] == sure[1] == ("conversation", "Canberra.", False)


def test_two_other_questions_heard_with_doubt_at_which_routine_leave_the_guide_at_the_second(tmp_path: Path) -> None:
    from test_mind_routine_guide import HEADSET, MORNING, _guide_mind, _receipt
    runs = []
    for name, doubt in (("sure", False), ("unsure", True)):
        (tmp_path / name).mkdir()
        mind, server = _guide_mind(tmp_path / name, [], [HEADSET, MORNING])
        mind.decide(1, "qué rutinas tengo")
        mind.continue_turn(2, _receipt({"routines": [HEADSET, MORNING], "count": 2}))
        mind.decide(3, "bórrala")
        assert mind._guide is not None and mind._guide.step == "which"
        runs.append(_two_questions(mind, server, doubt))
    sure, unsure = runs
    assert sure[0][2] and unsure[0][2] and unsure[0][1].startswith("No te oí bien.")
    assert unsure[1] == sure[1] == ("conversation", "Canberra.", False)


def test_a_no_in_more_words_heard_with_doubt_to_shall_i_delete_or_change_it_ends_as_in_a_sure_turn(tmp_path: Path) -> None:
    # RVRUT2 (L1): a sure «no, déjala así» to «¿Borro…?» or «¿La cambio?» ends the guide with nothing done (the step's own
    # rule: led by «no» with no yes in it); heard with doubt only the whole «no» did, and it was asked again
    from test_mind_int36g_rutina_por_hora import _opened as _have_opened
    from test_mind_rem2 import NIGHT, WAKE
    from test_mind_routine_guide import _guide_mind
    runs = []
    for name, doubt in (("sure", False), ("unsure", True)):
        for what in ("delete", "change"):
            (tmp_path / name / what).mkdir(parents=True)
            if what == "delete":
                mind, server = _guide_mind(tmp_path / name / what, [], [WAKE, NIGHT])
                assert mind.decide(1, "borra la rutina 07:00")["reply"] == "¿Borro tu rutina «despertar»?"
            else:
                mind, server = _have_opened(tmp_path / name / what, [{"a": "change", "r": "21:00"}],
                                            [_read(hour=21, minute=30)], routines=[EARLY, LATE])
                asked = mind.decide(1, "Cambia la de las 21:00 a las 21:30, que antes no me da tiempo.")
                assert asked["reply"].endswith("¿La cambio?")
            said = (mind.decide(2, "no, déjala así", None, [("déjala", 0.3)]) if doubt
                    else mind.decide(2, "no, déjala así"))
            runs.append((what, said["kind"], said.get("reply"), mind._guide is not None))
    sure, unsure = runs[:2], runs[2:]
    assert unsure == sure
    assert all(kind == "conversation" and not open_ and "No te oí bien" not in reply for _, kind, reply, open_ in sure)


def test_a_correction_led_by_no_the_model_reads_as_a_change_heard_with_doubt_is_asked_again_not_ended(tmp_path: Path) -> None:
    # blind review of RUTP3 D/E (B1): «no, mejor a las nueve de la mañana» at «¿La guardo?», read by the model as a new
    # hour; heard with doubt the reading is not taken, and the step's form rule (a «no» in front ends it) must not pass
    # over it: asked again, never «No la guardé.»
    changed = _read("answer", trigger="time", hour=9, half="am", repeat="days", days=["mon", "wed", "fri"])
    mind, server = _at_the_question(tmp_path, [changed])
    said = mind.decide(2, "no, mejor a las nueve de la mañana", None, [("nueve", 0.3)])
    assert said["reply"].startswith("No te oí bien.") and REPEATED in said["reply"]
    assert mind._guide is not None and mind._guide.when.hour == 10


def test_an_hour_the_model_reads_heard_with_doubt_is_not_counted_as_an_answer_that_answers_nothing(tmp_path: Path) -> None:
    # blind review of RUTP3 D/E (I1): «a eso de las nueve de la noche» at «¿A qué hora?», read by the model as 21:00, is
    # asked again; it answered, so it does not count toward leaving: the next doubtful words with no reading are asked
    # again as after a first answer, not let go at once
    hour = _read("answer", trigger="time", hour=9, half="pm", repeat="days", days=["mon", "wed", "fri"], text=TEXT)
    mind, server = _at_the_hour(tmp_path, [hour, "no sé"], replies=[_say("Hace sol.")])
    first = mind.decide(2, "a eso de las nueve de la noche", None, [("nueve", 0.3)])
    assert first["reply"].startswith("No te oí bien.") and mind._guide.misses == 0
    second = mind.decide(3, "y qué tiempo hace hoy por aquí", None, [("tiempo", 0.3)])
    assert second["reply"].startswith("No te oí bien.") and mind._guide is not None


def test_two_refused_words_heard_with_doubt_at_which_word_leave_as_in_a_sure_turn() -> None:
    # blind review of RUTP3 D/E (L1): at «¿Qué palabra…?» leaves asks for a word refused; heard with doubt the refusal
    # was worked out on the copy and thrown away, so two refused words never left the guide
    runs = []
    for doubt in (False, True):
        guide = routine_guide.Guide(lang="es", step="phrase", mode="create", kind="word")
        for _ in range(2):
            guide.answer("sí", [], doubt, None)
        runs.append((guide.misses, guide.refused, guide.leaves("sí", [], None)))
    assert runs[1] == runs[0] and runs[0][2]


def test_a_doubtful_correction_the_model_reads_starts_the_count_again_as_a_sure_one(tmp_path: Path) -> None:
    # blind review of RUTP3 G (2): «léemela otra vez» (counted once), then «no, mejor a las nueve…» heard with doubt that
    # the model reads as a new hour: it answered, so as when heard sure the count starts again and the next answer that
    # adds nothing is asked again, not ended «No la guardé.»
    nothing = _read("answer", trigger="time", hour=10, half="am", repeat="days", days=["mon", "wed", "fri"], text=TEXT)
    changed = _read("answer", trigger="time", hour=9, half="am", repeat="days", days=["mon", "wed", "fri"])
    mind, server = _at_the_question(tmp_path, [nothing, changed, nothing])
    assert mind.decide(2, "léemela otra vez")["reply"].endswith(REPEATED)
    assert mind.decide(3, "no, mejor a las nueve de la mañana", None, [("nueve", 0.3)])["reply"].startswith(
        "No te oí bien.")
    third = mind.decide(4, "¿cómo dices?")
    assert third["reply"].endswith(REPEATED) and mind._guide is not None


def test_a_doubtful_yes_at_the_hour_neither_counts_nor_starts_the_count_again(tmp_path: Path) -> None:
    # blind review of RUTP3 G (1): a «sí» read from doubtful words at «¿A qué hora?» is asked again; it answered nothing,
    # so it does not wipe what was counted
    # «la verdad, no lo sé» heard sure with no reading of the model: the guide's form counts it (misses)
    mind, server = _at_the_hour(tmp_path, ["no sé", _read("yes")])
    assert mind.decide(2, "la verdad, no lo sé")["kind"] == "conversation" and mind._guide is not None
    counted = (mind._guide.misses, mind._guide.unread)
    assert mind.decide(3, YES_WORDS, None, [("perfecto", 0.3)])["reply"].startswith("No te oí bien.")
    assert (mind._guide.misses, mind._guide.unread) == counted and counted != (0, 0)
