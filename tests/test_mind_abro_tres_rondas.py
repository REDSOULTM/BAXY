"""APPB18B (VIVO47, 1650, Esencial, appb18: «abre algo para hacer cuentas» → «Abro la Calculadora para que hagas tus
cuentas.» 10 of 10 with no call: the check found it in the three rounds, no_call, and the third answer was spoken as it
was). An act told as done now in a turn where no operation ran is said to the model as a typed fact (what it said, that no
operation ran, which tool of its catalog would do it), with its own answer before the note, words only; and when the
third answer still tells it, that answer is not spoken: the model is asked once more, words only, only to ask the
person (ASK_ONLY, as a doubt is asked). Every word spoken is still the model's."""
import json
import pathlib

import pytest

from test_mind_final import _mind, _say

ASKED = "abre algo para hacer cuentas"
FALSE = "Abro la Calculadora para que hagas tus cuentas."
QUESTION = "¿Qué aplicación quieres que abra para hacer cuentas?"
APP_OPEN = {"type": "function", "function": {"name": "app_open", "description": (
    "Opens an application. Installed applications (use one of these names as appId): Calculadora; Spotify."),
    "parameters": {"type": "object", "properties": {"appId": {"type": "string"}}}}}


def _rows(tmp_path: pathlib.Path) -> list[dict]:
    return [json.loads(line) for line in (tmp_path / "turns.jsonl").read_text(encoding="utf-8").splitlines()]


def _notes(body: dict) -> list[str]:
    return [m["content"] for m in body["messages"] if m["role"] == "user" and "Nota interna" in str(m["content"])]


def test_the_same_false_act_three_times_is_not_spoken(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_say(FALSE), _say(FALSE), _say(FALSE), _say(QUESTION)])
    mind.tools = [APP_OPEN]
    step = mind.decide(1, ASKED)
    assert step["reply"] == QUESTION
    assert len(server.bodies) == 4
    last = server.bodies[-1]
    assert last.get("tool_choice") == "none"  # words only: nothing runs
    assert "pregúntale en una frase corta" in _notes(last)[-1]
    rounds = [r for r in _rows(tmp_path) if r.get("stage") == "turn.check"]
    assert [r.get("round") for r in rounds] == [1, 2, 3, 4]
    assert rounds[2].get("asked_only") is True


def test_the_note_says_what_was_told_that_nothing_ran_and_which_tool_would(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_say(FALSE), _say("¿Quieres que abra la Calculadora?")])
    mind.tools = [APP_OPEN]
    mind.wire_to_op["app_open"] = "app.open"
    step = mind.decide(1, ASKED)
    assert step["reply"] == "¿Quieres que abra la Calculadora?"
    second = server.bodies[1]
    assert second.get("tool_choice") == "none"
    note = _notes(second)[-1]
    assert f"«{FALSE}»" in note and "app_open" in note and "ninguna" in note
    # the model's own answer goes before the note (GUA2), and it is no part of the conversation after the turn
    assert any(m["role"] == "assistant" and m.get("content") == FALSE for m in second["messages"])
    assert not any(m.get("content") == FALSE for m in mind.conversation)


def test_the_question_after_the_last_note_is_spoken_whatever_it_says(tmp_path: pathlib.Path, monkeypatch) -> None:
    # no loop: the answer after ASK_ONLY is the model's decision and is said as it is
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_say(FALSE), _say(FALSE), _say(FALSE), _say(FALSE)])
    mind.tools = [APP_OPEN]
    step = mind.decide(1, ASKED)
    assert len(server.bodies) == 4
    assert step["reply"] == FALSE


def test_a_past_act_with_no_call_keeps_the_note_it_had(tmp_path: pathlib.Path, monkeypatch) -> None:
    # only the present told as done now changes: «Abrí la Calculadora.» to an order keeps its tools (UNDONE_NOTE), as before
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    told = "Abrí la Calculadora."
    mind, server = _mind(tmp_path, [_say(told), _say(told), _say(told)])
    mind.tools = [APP_OPEN]
    step = mind.decide(1, ASKED)
    assert len(server.bodies) == 3 and step["reply"] == told
    assert "hazlo ahora con su herramienta" in _notes(server.bodies[1])[-1]


def test_the_fourth_answer_is_spoken_even_with_a_new_kind_of_contradiction(tmp_path: pathlib.Path, monkeypatch) -> None:
    # revisión de APPB18B (grave): check_no_worse spoke the answer before a worse one, and every earlier answer told the act
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    fourth = "¿Quieres que abra la Calculadora? Hoy es lunes 3 de marzo."
    mind, server = _mind(tmp_path, [_say(FALSE), _say(FALSE), _say(FALSE), _say(fourth)])
    mind.tools = [APP_OPEN]
    step = mind.decide(1, ASKED)
    assert step["reply"] == fourth
    assert [r.get("round") for r in _rows(tmp_path) if r.get("stage") == "turn.check"][-1] == 4


def test_the_tool_is_told_as_an_example_of_the_kind(tmp_path: pathlib.Path, monkeypatch) -> None:
    # revisión de APPB18B: «Abro la página…» is no app_open; the note says a call such as the kind's first, never that it is the one
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_say("Abro la página de YouTube en el navegador."), _say("¿La abro?")])
    mind.tools = [APP_OPEN]
    mind.wire_to_op["app_open"] = "app.open"
    mind.decide(1, "pon algo de música")
    note = _notes(server.bodies[1])[-1]
    assert "lo haría una llamada como app_open, y no se llamó" in note


def test_the_fourth_request_out_of_time_says_nothing_and_the_trace_keeps_round_4(tmp_path: pathlib.Path,
                                                                                 monkeypatch) -> None:
    # APPB18D (revisión de APPB18B, M1): every answer of the turn told the act; out of time, nothing of it is spoken, the
    # failure goes on as any request's (the turn is taken back: the request does not stay unanswered), and the trace
    # keeps round 4
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_say(FALSE), _say(FALSE), _say(FALSE), TimeoutError("spent")])
    mind.tools = [APP_OPEN]
    with pytest.raises(TimeoutError):
        mind.decide(1, ASKED)
    assert len(server.bodies) == 4
    last = [r for r in _rows(tmp_path) if r.get("stage") == "turn.check"][-1]
    assert last.get("round") == 4 and last.get("timed_out") is True
    assert not any(ASKED in str(m.get("content")) or m.get("content") == FALSE for m in mind.conversation)


def test_an_empty_fourth_answer_says_nothing_and_leaves_no_request_unanswered(tmp_path: pathlib.Path,
                                                                             monkeypatch) -> None:
    # APPB18D: the base said the second answer, the false one, in its place. APPB18E (revisión de APPB18D, C2): ended
    # empty, the turn left the request in the conversation with no answer, for the next turn to read before its own; it
    # fails as a request out of time does, and decide takes it back
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_say(FALSE), _say(FALSE), _say(FALSE), _say(""), _say("De nada.")])
    mind.tools = [APP_OPEN]
    with pytest.raises(TimeoutError):
        mind.decide(1, ASKED)
    assert len(server.bodies) == 4
    last = [r for r in _rows(tmp_path) if r.get("stage") == "turn.check"][-1]
    assert last.get("round") == 4 and last.get("empty") is True
    assert mind.conversation == []
    mind.decide(2, "gracias")
    assert not any(ASKED in str(m.get("content")) for m in server.bodies[-1]["messages"])


@pytest.mark.parametrize("fifth", [_say(""), TimeoutError("spent")])
def test_after_its_own_words_again_the_false_act_is_not_spoken_in_their_place(tmp_path: pathlib.Path, monkeypatch,
                                                                              fifth) -> None:
    # revisión de APPB18D (G1): the first answer was BAXY's last words letter for letter (say_once asks again); the
    # chain of ACT_NOTE and ACT_ASK_NOTE followed, and an empty or out-of-time fifth answer spoke the first, the false one.
    # The fifth out of time is a control, not a red test on the base: pre-t8 already let that TimeoutError go on (it was
    # red only against APPB18D's first commit, c87dd5ac1). APPB18E (C2): an empty fifth fails as one out of time does,
    # and the turn is taken back: the conversation is as it was before it.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_say(FALSE), _say(FALSE), _say(FALSE), _say(FALSE), fifth])
    mind.tools = [APP_OPEN]
    before = [{"role": "user", "content": ASKED}, {"role": "assistant", "content": FALSE}]
    mind.conversation += [dict(m) for m in before]
    with pytest.raises(TimeoutError):
        mind.decide(1, "otra vez")
    assert len(server.bodies) == 5
    assert mind.conversation == before


SAID = "¿Quieres que abra la Calculadora?"


def _asked_before(tmp_path: pathlib.Path, fourth: dict, fifth) -> tuple:
    """The turn before ended in BAXY's own question; the turn's three answers told the act, and the fourth, written after
    ACT_ASK_NOTE, is BAXY's question again letter for letter (say_once asks for a fifth)."""
    mind, server = _mind(tmp_path, [_say(FALSE), _say(FALSE), _say(FALSE), fourth, fifth])
    mind.tools = [APP_OPEN]
    mind.wire_to_op["app_open"] = "app.open"
    mind._memory_was_off = getattr(mind, "_memory_was_off", False)
    mind.conversation += [{"role": "user", "content": ASKED}, {"role": "assistant", "content": SAID}]
    return mind, server


def test_a_fourth_answer_that_repeats_baxys_question_is_not_lost(tmp_path: pathlib.Path, monkeypatch) -> None:
    # revisión de APPB18D (C1, its probe test_rv18d_cuarta_repetida): the fourth was written after ACT_ASK_NOTE, the
    # model's decision, and told no act; with the fifth empty the base said it, and APPB18D said nothing (its G1 fix read
    # act_asked, set before that fourth was written). Its round is no empty fourth in the trace (m1).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _asked_before(tmp_path, _say(SAID), _say(""))
    step = mind.decide(1, ASKED)
    assert len(server.bodies) == 5
    assert step["reply"] == SAID
    assert mind.conversation[-1] == {"role": "assistant", "content": SAID}
    assert not any(r.get("empty") for r in _rows(tmp_path) if r.get("stage") == "turn.check")


def test_a_fifth_request_out_of_time_is_round_5_in_the_trace(tmp_path: pathlib.Path, monkeypatch) -> None:
    # revisión de APPB18D (m1): the fourth came (it repeated BAXY's question) and the fifth ran out of time; the trace
    # said round 4 timed out
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _asked_before(tmp_path, _say(SAID), TimeoutError("spent"))
    with pytest.raises(TimeoutError):
        mind.decide(1, ASKED)
    assert len(server.bodies) == 5
    timed = [r for r in _rows(tmp_path) if r.get("stage") == "turn.check" and r.get("timed_out")]
    assert [r.get("round") for r in timed] == [5]
    assert mind.conversation[-1] == {"role": "assistant", "content": SAID}


def test_a_fifth_answer_after_baxys_question_again_is_round_5_in_the_trace(tmp_path: pathlib.Path, monkeypatch) -> None:
    # revisión de APPB18D (m1, P5): the fifth answer is spoken as it comes, and the trace numbers it as the fifth
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    other = "¿Qué aplicación quieres para las cuentas?"
    mind, server = _asked_before(tmp_path, _say(SAID), _say(other))
    step = mind.decide(1, ASKED)
    assert step["reply"] == other
    assert [r.get("round") for r in _rows(tmp_path) if r.get("stage") == "turn.check"] == [1, 2, 3, 5]


@pytest.mark.parametrize("fourth", [_say(""), TimeoutError("spent")])
def test_a_failed_answer_to_baxys_question_takes_its_marks_back(tmp_path: pathlib.Path, monkeypatch, fourth) -> None:
    # revisión de APPB18E (G-A): the answer to BAXY's own ask_user failed (the fourth empty or out of time) and decide put
    # back the question it answers, but act_asked stayed set: said again, the second answer went to round 4 and the act
    # told with no call was spoken. Taken back whole, the chain of notes runs again.
    from baxy_mind.mind import ASK_USER
    from test_mind_final import _call
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_call("ask_user", {"question": "¿Para qué quieres la aplicación?"}),
                                    _say(FALSE), _say(FALSE), _say(FALSE), fourth,
                                    _say(FALSE), _say(FALSE), _say(FALSE), _say(QUESTION)])
    mind.tools = [ASK_USER, APP_OPEN]
    mind.wire_to_op["app_open"] = "app.open"
    assert mind.decide(1, "abre algo")["kind"] == "clarify"
    with pytest.raises(TimeoutError):
        mind.decide(2, "para hacer cuentas")
    step = mind.decide(3, "para hacer cuentas")
    assert step["reply"] == QUESTION
    assert len(server.bodies) == 9


def test_an_empty_answer_after_the_last_note_speaks_no_earlier_round(tmp_path: pathlib.Path, monkeypatch) -> None:
    # revisión de APPB18E (G-B): round 1 found a denial_lookup (spoken when a request runs out of time) and rounds 2-3 the
    # act told; the empty answer after ACT_ASK_NOTE spoke that denial through round 1's handler of the time spent
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    web = {"type": "function", "function": {"name": "web_search", "description": "Search the internet.",
                                            "parameters": {"type": "object", "properties": {"query": {"type": "string"}}}}}
    deny = "No puedo hacer eso. No tengo herramientas para abrir Steam, navegar por su tienda ni ver sus páginas."
    mind, server = _mind(tmp_path, [_say(deny), _say("Abro Steam ahora."), _say("Abro Steam ahora."), _say("")])
    mind.tools = [web, APP_OPEN]
    mind.wire_to_op.update({"web_search": "web.search", "app_open": "app.open"})
    mind.risk = {**mind.risk, "web_search": "read_only"}
    with pytest.raises(TimeoutError):
        mind.decide(1, "Indícame cómo publicar en Steam")
    assert len(server.bodies) == 4
    assert mind.conversation == []
    assert not any(r.get("timed_out") for r in _rows(tmp_path) if r.get("stage") == "turn.check")


@pytest.mark.parametrize("said", [FALSE, "Ya abrí la Calculadora."])
def test_a_fourth_answer_that_repeats_the_false_act_is_not_filled_in(tmp_path: pathlib.Path, monkeypatch, said) -> None:
    # revisión de APPB18E (m-1, and its second pass for an act told as past): BAXY's last words were the false act; the
    # fourth repeats it (say_once asks again, so nothing checked it) and the fifth is empty: it is not spoken for it
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    other = "Ya abro la Calculadora."
    mind, server = _mind(tmp_path, [_say(other), _say(other), _say(other), _say(said), _say("")])
    mind.tools = [APP_OPEN]
    mind._memory_was_off = getattr(mind, "_memory_was_off", False)
    before = [{"role": "user", "content": ASKED}, {"role": "assistant", "content": said}]
    mind.conversation += [dict(m) for m in before]
    with pytest.raises(TimeoutError):
        mind.decide(1, "otra vez")
    assert len(server.bodies) == 5
    assert mind.conversation == before
