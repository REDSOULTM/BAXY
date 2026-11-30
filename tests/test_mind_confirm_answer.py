"""Prefijo c3, S4 (T6 of BRIEF_FT_C3): confirm_pending answers yes, no or unclear; an unclear answer leaves the call
waiting and the model asks again (the App's side: NativeTurnLoopTests, AnUnclearAnswer…)."""
import json
import re

import pytest

ASKS = json.dumps({"status": "needs_confirmation", "next": "ask the person"})
ASKED_AGAIN = json.dumps({"status": "needs_confirmation", "operation": "app.close", "next": "ask the person again"})
CLOSED = json.dumps({"status": "completed", "verification": "readback", "observed": {"appId": "Calculadora"}})


def test_confirm_pending_answers_yes_no_or_unclear() -> None:
    from baxy_mind.mind import CONFIRM
    function = CONFIRM["function"]
    assert function["parameters"] == {"type": "object", "required": ["answer"], "properties": {
        "answer": {"type": "string", "enum": ["yes", "no", "unclear"]}}}
    assert "unclear when their words do not settle it" in function["description"]
    assert "approve" not in json.dumps(CONFIRM)


@pytest.fixture
def asked_again(tmp_path, monkeypatch):
    """BAXY asked whether to close the Calculator, the person's words settled nothing and the model asked again."""
    from test_mind_final import _call, _mind, _say
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_call("app_close", {"appId": "Calculadora"}), _say("¿Cierro la Calculadora?"),
                                    _call("confirm_pending", {"answer": "unclear"}), _say("¿La cierro, sí o no?"),
                                    _say("Listo."), _say("Vale.")])
    mind.wire_to_op = {"app_close": "app.close"}
    mind.decide(1, "ciérrala")
    mind.continue_turn(2, ASKS, final=True)
    result = mind.decide(3, "no sé", {"operation": "app.close", "arguments": {"appId": "Calculadora"}})
    assert (result["operation"], result["arguments"]) == ("confirmation.answer", {"answer": "unclear"})
    mind.continue_turn(4, ASKED_AGAIN, final=True)
    return mind, server


def test_a_press_after_an_unclear_answer_names_the_call_that_still_waits(asked_again) -> None:
    mind, server = asked_again
    assert mind.confirm(5, True, "Sí")["arguments"] == {"answer": "yes"}
    call = mind.conversation[-1]["tool_calls"][0]["function"]
    assert (call["name"], json.loads(call["arguments"])) == ("confirm_pending", {"answer": "yes"})
    mind.continue_turn(6, CLOSED)
    facts = [m["content"] for m in server.bodies[-1]["messages"] if m["role"] == "tool"][-1]
    assert "[En este turno: confirm_pending (app_close) → completado y verificado" in facts


@pytest.mark.parametrize("ended, how", [("dropped", "su pregunta quedó sin respuesta"),
                                        ("expired", "se acabó el tiempo para contestar su pregunta")])
def test_a_question_asked_again_that_ended_unanswered_no_longer_waits(asked_again, ended, how) -> None:
    # Vivo larga (2026-10-27) held for the first question only: the confirm_pending an unclear answer left waiting
    # still said «espera el sí» in the clock and in its own turn once the question ended.
    from baxy_mind.mind import WAITS_FOR_YES

    from test_mind_w8_audit import _clock_of
    mind, server = asked_again
    mind.decide(5, "otra cosa", {"operation": "app.close", "ended": ended})
    clock = _clock_of(server)
    assert WAITS_FOR_YES not in clock
    assert f"app_close → no se ejecutó: {how}" in clock
    assert f"confirm_pending (app_close) → no se ejecutó: {how}" in clock
    facts = [m["content"] for m in server.bodies[-1]["messages"] if m["role"] == "tool"]
    assert len(facts) == 2 and not any(WAITS_FOR_YES in told for told in facts)


def test_the_question_an_unclear_answer_asks_again_is_not_written_once_more(tmp_path, monkeypatch) -> None:
    # GUAM7 (E P1 de GUAM6, seeds 4 and 5): after its unclear the 4B asked the same question again, as the result told it
    # to, and aid «say_once» took it for a stutter (turn.repeat) and asked for other words about what the person said:
    # «sí». It answered «Entendido, no te haré más sugerencias hasta mañana» with nothing done. The question that a result
    # that still waits asked for is not a repeat of its last answer: it is spoken as it came, with no note.
    from baxy_mind.mind import SAID_AGAIN_NOTE

    from test_mind_final import _call, _mind, _say
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    question = "¿Quieres que no te proponga nada hasta mañana?"
    waiting = {"operation": "baxy.settings.set", "arguments": {"setting": "proposals", "value": "tomorrow"}}
    mind, server = _mind(tmp_path, [_call("baxy_settings_set", {"setting": "proposals", "value": "tomorrow"}),
                                    _say(question), _call("confirm_pending", {"answer": "unclear"}), _say(question),
                                    _say("Entendido, no te haré más sugerencias hasta mañana.")])
    mind.wire_to_op = {"baxy_settings_set": "baxy.settings.set"}
    mind.decide(1, "Dejá de hacerme sugerencias, por favor.")
    mind.continue_turn(2, ASKS, final=True)
    first = mind.decide(3, "sí", waiting)
    assert (first["operation"], first["arguments"]) == ("confirmation.answer", {"answer": "unclear"})
    asked = mind.continue_turn(4, json.dumps({"status": "needs_confirmation", "operation": "baxy.settings.set",
                                              "next": "nothing ran and it still waits: ask the person again"}),
                               final=True)
    assert asked["reply"] == question
    assert not [m for m in server.bodies[-1]["messages"] if m.get("content") == SAID_AGAIN_NOTE]
    assert len(server.bodies) == 4


STILL_WAITS = json.dumps({"status": "needs_confirmation", "operation": "baxy.settings.set",
                          "next": "nothing ran and it still waits: ask the person again"})
MUTE = {"operation": "baxy.settings.set", "arguments": {"setting": "proposals", "value": "tomorrow"}}


def _asked_to_mute(tmp_path, replies, question="¿Quieres que no te proponga nada hasta mañana?"):
    """The person asked BAXY to stop suggesting; the call is held and BAXY asked (decide 1, continue 2); then «sí»."""
    from test_mind_final import _call, _mind, _say
    mind, server = _mind(tmp_path, [_call("baxy_settings_set", {"setting": "proposals", "value": "tomorrow"}),
                                    _say(question), *replies])
    mind.wire_to_op = {"baxy_settings_set": "baxy.settings.set"}
    mind.decide(1, "Dejá de hacerme sugerencias, por favor.")
    mind.continue_turn(2, ASKS, final=True)
    return mind, server


def test_a_check_past_its_time_after_the_question_asked_again_is_asked_once_more_as_it_always_was(
        tmp_path, monkeypatch) -> None:
    # GUAM8 (aviso 1 de RVQ11): the exception of «say_once» for the question a still waiting result asks again has a key of
    # its own. «asked_again» is read by the answer check that runs out of time: while the App has not asked once more it
    # raises (the App asks again), it does not speak the answer it holds. A confirm_pending that still waits changes
    # nothing there: with guam3 (no exception) the check raised, and so it does.
    from test_answer_check import _timed_out
    from test_mind_final import _call, _say
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    found = {"on": False}
    monkeypatch.setattr("baxy_mind.mind.check_answer", lambda *_, **__: (
        [{"rule": "partial", "said": "lo dicho", "fact": "lo que lo contradice"}] if found["on"] else []))
    mind, _ = _asked_to_mute(tmp_path, [_call("confirm_pending", {"answer": "unclear"}),
                                        _say("¿Sí o no: callo las sugerencias hasta mañana?"), _timed_out()])
    first = mind.decide(3, "sí", MUTE)
    assert first["arguments"] == {"answer": "unclear"}
    found["on"] = True
    with pytest.raises(TimeoutError):  # the App asks once more (NativeTurnLoop, request_timed_out)
        mind.continue_turn(4, STILL_WAITS, final=True)


@pytest.mark.parametrize("final", [True, False])
def test_the_question_a_waiting_result_asks_again_is_spoken_as_it_came_whether_or_not_the_turn_ends(
        tmp_path, monkeypatch, final) -> None:
    # GUAM8 (aviso 6 de RVQ11): the same with the turn going on (final=False: the model could still ask for tools) and
    # with it closing; and with the question written again to the letter, that no other words are asked for.
    from baxy_mind.mind import SAID_AGAIN_NOTE

    from test_mind_final import _call, _say
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    question = "¿Quieres que no te proponga nada hasta mañana?"
    mind, server = _asked_to_mute(tmp_path, [_call("confirm_pending", {"answer": "unclear"}), _say(question),
                                             _say("Entendido, no te haré más sugerencias hasta mañana.")], question)
    assert mind.decide(3, "sí", MUTE)["arguments"] == {"answer": "unclear"}
    asked = mind.continue_turn(4, STILL_WAITS, final=final)
    assert asked["reply"] == question
    assert not [m for m in server.bodies[-1]["messages"] if m.get("content") == SAID_AGAIN_NOTE]
    assert len(server.bodies) == 4


def test_in_english_the_question_a_waiting_result_asks_again_is_spoken_as_it_came(tmp_path, monkeypatch) -> None:
    # GUAM8 (aviso 6 de RVQ11): the exception does not look at the language; the English note is not asked for either.
    from baxy_mind import harness_language
    from baxy_mind import mind as mind_module

    from test_mind_final import _call, _mind, _say
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    question = "Do you want me to stop suggesting things until tomorrow?"
    mind, server = _mind(tmp_path, [_call("baxy_settings_set", {"setting": "proposals", "value": "tomorrow"}),
                                    _say(question), _call("confirm_pending", {"answer": "unclear"}), _say(question),
                                    _say("Understood, no more suggestions until tomorrow.")])
    try:
        mind.configure({"capabilities": [], "baxyVersion": "1.5.2", "lang": "en"})
        mind.wire_to_op = {"baxy_settings_set": "baxy.settings.set"}
        assert not re.search(r"[áéíóúñ¿¡]", mind_module.SAID_AGAIN_NOTE)
        mind.decide(1, "Please stop suggesting things.")
        mind.continue_turn(2, ASKS, final=True)
        assert mind.decide(3, "yes", MUTE)["arguments"] == {"answer": "unclear"}
        asked = mind.continue_turn(4, STILL_WAITS, final=True)
        assert asked["reply"] == question
        assert not [m for m in server.bodies[-1]["messages"] if m.get("content") == mind_module.SAID_AGAIN_NOTE]
        assert len(server.bodies) == 4
    finally:
        harness_language.use("es")


def test_say_once_still_acts_after_a_confirm_pending_that_was_cancelled(tmp_path, monkeypatch) -> None:
    # GUAM8 (aviso 6 de RVQ11): only a result that still waits (needs_confirmation) puts «say_once» aside. After a
    # confirm_pending that ended (a «no»: cancelled), BAXY's last answer written again to the letter is asked for in other
    # words, as it always was.
    from baxy_mind.mind import SAID_AGAIN_NOTE

    from test_mind_final import _call, _say
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    question = "¿Quieres que no te proponga nada hasta mañana?"
    mind, server = _asked_to_mute(tmp_path, [_call("confirm_pending", {"answer": "no"}), _say(question),
                                             _say("Vale, lo dejo como estaba.")], question)
    assert mind.decide(3, "no", MUTE)["arguments"] == {"answer": "no"}
    step = mind.continue_turn(4, json.dumps({"status": "cancelled", "error": "declined_by_person"}), final=True)
    assert step["reply"] == "Vale, lo dejo como estaba."
    assert server.bodies[-1]["messages"][-1]["content"] == SAID_AGAIN_NOTE
    assert len(server.bodies) == 5


def test_a_confirm_pending_that_completed_leaves_say_once_as_it_was(tmp_path, monkeypatch) -> None:
    # GUAM8 (aviso 6 de RVQ11): a confirm_pending that completed (any «completed» receipt) already put «say_once» aside
    # before GUAM7 (the call did something: its answer is not a stutter); the exception adds nothing there, and the
    # same turn on guam3 speaks the same words, with no note.
    from baxy_mind.mind import SAID_AGAIN_NOTE

    from test_mind_final import _call, _say
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    question = "¿Quieres que no te proponga nada hasta mañana?"
    mind, server = _asked_to_mute(tmp_path, [_call("confirm_pending", {"answer": "yes"}), _say(question)], question)
    assert mind.decide(3, "sí", MUTE)["arguments"] == {"answer": "yes"}
    step = mind.continue_turn(4, json.dumps({"status": "completed", "operation": "baxy.settings.set"}), final=True)
    assert step["reply"] == question
    assert not [m for m in server.bodies[-1]["messages"] if m.get("content") == SAID_AGAIN_NOTE]
