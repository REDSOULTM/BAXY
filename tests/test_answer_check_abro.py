"""APPB18 (VIVO46, 1650, Esencial: «abre algo para hacer cuentas» → «Abro la Calculadora para que hagas tus cuentas.»
20 of 20 with no call in the turn; «Abro las Notas rápidas para que puedas escribir.», «Abro el aplicativo de Fotos…»):
the first person of the present of «abrir», told as the act of this turn, claims it as «abrí» does (RAE, Diccionario
panhispánico de dudas, apéndice 1: abrir → abro), as RUT10 read «pauso». Not in a question («¿Abro la Calculadora?»),
nor after a negation, a condition or a wish before it in its sentence; only against the calls of its kind."""
import json

import pytest

from baxy_mind import answer_check

OPENED = {"op": "app.open", "tool": "app_open", "arguments": {"appId": "Calculadora"}, "completed": True,
          "read": False, "outcome": "completed",
          "observation": json.dumps({"status": "completed", "verification": "readback", "observed": {
              "appId": "Calculadora", "processId": 4101}})}


def _rules(answer: str, receipts: list, session: list) -> list[str]:
    return [f["rule"] for f in answer_check.check(answer, "abre algo para hacer cuentas", receipts, session)]


@pytest.mark.parametrize("answer", [
    "Abro la Calculadora para que hagas tus cuentas.",
    "Abro las Notas rápidas para que puedas escribir.",
    "Abro el aplicativo de Fotos para que veas tus imágenes.",
    "Te abro la Calculadora.",
    "Abro Spotify para ti. ¿Te gustaría que haga algo más?",
])
def test_the_present_of_abrir_told_as_done_with_no_call_is_found(answer: str) -> None:
    assert "no_call" in _rules(answer, [], [])


@pytest.mark.parametrize(("answer", "receipts", "session"), [
    ("¿Abro la Calculadora?", [], []),
    ("¿Quieres que abra la Calculadora?", [], []),
    ("Si quieres, abro la Calculadora.", [], []),
    ("No abro nada sin que me lo digas.", [], []),
    ("Abro la Calculadora: ya está abierta.", [OPENED], [("app.open", True, False)]),
    ("Abrí la Calculadora.", [OPENED], [("app.open", True, False)]),
])
def test_a_question_an_offer_or_a_call_that_did_it_is_not_found(answer: str, receipts: list, session: list) -> None:
    rules = _rules(answer, receipts, session)
    assert "no_call" not in rules and "not_completed" not in rules


def test_the_mind_asks_the_answer_again_with_the_fact(tmp_path, monkeypatch) -> None:
    # VIVO46: the answer that opens nothing is not said; the model reads why and writes it again (here, a question).
    from test_mind_final import _mind, _say
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_say("Abro la Calculadora para que hagas tus cuentas."),
                                    _say("¿Quieres que abra la Calculadora?")])
    mind.tools = [{"type": "function", "function": {"name": "app_open", "description": (
        "Opens an application. Installed applications (use one of these names as appId): Calculadora; Spotify."),
        "parameters": {"type": "object", "properties": {"appId": {"type": "string"}}}}}]
    step = mind.decide(1, "abre algo para hacer cuentas")
    assert step["reply"] == "¿Quieres que abra la Calculadora?"
    note = [m["content"] for m in server.bodies[-1]["messages"] if m["role"] == "user"][-1]
    # APPB18B: the fact typed (ACT_NOTE, test_mind_abro_tres_rondas): no operation ran this turn
    assert "«Abro la Calculadora para que hagas tus cuentas.»" in note and "Operaciones de este turno: ninguna" in note


def test_the_note_is_words_only_and_the_models_new_answer_stands(tmp_path, monkeypatch) -> None:
    # APPB18 banco: with the tools kept (UNDONE_NOTE) the model opened an application nobody named after the note (an E
    # the base did not have); words only (CHECK_NOTE), it rewrites what it said and nothing runs.
    from test_mind_final import _mind, _say
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_say("Abro la Calculadora para que hagas tus cuentas."), _say("¿Abro la Calculadora?")])
    mind.tools = [{"type": "function", "function": {"name": "app_open", "description": (
        "Opens an application. Installed applications (use one of these names as appId): Calculadora; Spotify."),
        "parameters": {"type": "object", "properties": {"appId": {"type": "string"}}}}}]
    step = mind.decide(1, "abre algo para hacer cuentas")
    note = [m["content"] for m in server.bodies[1]["messages"] if m["role"] == "user"][-1]
    # APPB18B: ACT_NOTE, words only as CHECK_NOTE was
    assert "Ahora no puedes usar herramientas" in note and "hazlo ahora" not in note
    assert step["reply"] == "¿Abro la Calculadora?"


@pytest.mark.parametrize("answer", [
    # Revisión a ciegas: a condition or a time after the verb tells no act done now.
    "La abro si quieres.", "Te la abro cuando me digas.", "Te la abro en cuanto me lo confirmes.",
    "Cuando abro Word tarda un poco.",
])
def test_a_present_with_a_condition_or_a_time_anywhere_is_not_found(answer: str) -> None:
    assert "no_call" not in _rules(answer, [], [])


def test_the_present_is_read_against_this_turns_calls_only() -> None:
    # Revisión a ciegas: an opening of an earlier turn does not back «Abro la Calculadora…» now.
    findings = answer_check.check("Abro la Calculadora para que hagas tus cuentas.", "abre algo para hacer cuentas", [],
                                  [("app.open", True, False)])
    assert [f["rule"] for f in findings] == ["no_call"] and "sesión" not in findings[0]["fact"]


def test_asking_how_to_open_is_no_order_to_open() -> None:
    assert not answer_check.asked_for("Primero abro el menú Inicio.", "¿cómo puedo abrir la calculadora?")
    assert answer_check.asked_for("Abrí la Calculadora.", "abre algo para hacer cuentas")
    assert answer_check.asked_for("Abrí la Calculadora.", "¿me abres la calculadora?")
    # The present is no claim asked_for reads (APPB18: its note is words only).
    assert not answer_check.asked_for("Abro la Calculadora.", "abre algo para hacer cuentas")
    # RUT10's present of reproducir stays as measured.
    assert not answer_check.asked_for("Pauso la música y le doy play.", "pausa la música")


@pytest.mark.parametrize("answer", [
    # 2.ª revisión: another clause of the sentence does not turn the claim off.
    "Abro la Calculadora, si necesitas algo más me dices.",
    "Abro la Calculadora y te aviso cuando esté lista.",
    "Abro la Calculadora a las once.",
])
def test_a_condition_in_another_clause_leaves_the_claim(answer: str) -> None:
    assert "no_call" in _rules(answer, [], [])


def test_como_without_its_accent_is_no_question_of_how() -> None:
    assert answer_check.asked_for("Abrí la Calculadora.", "Como te dije abre la calculadora")
    assert not answer_check.asked_for("Abrí la Calculadora.", "¿Cómo puedo abrir la calculadora?")
