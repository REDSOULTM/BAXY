"""Aid «dated_search» (feria 2026-10-27): a question about something of a given year, answered in words from memory with
nothing looked at, is decided once more with a note to look it up. After «conversación nueva» the 4B model answered every
dated sports question from memory, 3 of 5 wrong; the rule of the prompt alone did not hold."""
import json
from pathlib import Path

from baxy_mind.mind import DATED_NOTE

from test_mind_final import _call, _mind, _say


def _trace(mind) -> list[dict]:
    return [json.loads(line) for line in mind.trace.read_text(encoding="utf-8").splitlines()]


def test_a_dated_question_answered_from_memory_is_looked_up(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    search = _call("web_search", {"query": "ganador mundial 2022"})
    mind, server = _mind(tmp_path, [_say("Lo ganó Francia."), search])
    step = mind.decide(1, "¿Quién ganó el mundial de fútbol 2022?")
    assert step["kind"] == "action" and step["operation"] == "web_search"
    assert server.bodies[-1]["messages"][-1]["content"] == DATED_NOTE
    assert "tool_choice" not in server.bodies[-1]
    assert DATED_NOTE not in [m.get("content") for m in mind.conversation]
    assert "Lo ganó Francia." not in [m.get("content") for m in mind.conversation]
    assert [r["stage"] for r in _trace(mind)].count("turn.dated") == 1


def test_the_answer_after_the_note_stands_whatever_it_says(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_say("Lo ganó Francia."), _say("Lo ganó Argentina.")])
    step = mind.decide(1, "¿quién ganó el mundial 2022?")
    assert step["kind"] == "conversation" and step["reply"] == "Lo ganó Argentina." and len(server.bodies) == 2


def test_questions_without_one_year_alone_and_answers_after_calls_are_not_held(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_say("Canberra."), _say("6000."), _say("En 1969."), _say("Vale."),
                                    _call("system_status", {}), _say("Son las 10 del 2026.")])
    assert mind.decide(1, "¿Cuál es la capital de Australia?")["reply"] == "Canberra."
    assert mind.decide(2, "¿Cuánto es 2000 por 3?")["reply"] == "6000."
    assert mind.decide(3, "¿En qué año llegó el hombre a la Luna?")["reply"] == "En 1969."
    assert mind.decide(4, "Escribe un poema sobre el 2026")["reply"] == "Vale."
    mind.decide(5, "¿Qué hora es en 2026?")
    assert mind.continue_turn(6, json.dumps({"status": "completed"}))["reply"] == "Son las 10 del 2026."
    assert len(server.bodies) == 6


def test_without_the_aid_a_dated_question_is_answered_as_written(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "none")
    mind, server = _mind(tmp_path, [_say("Lo ganó Francia.")])
    assert mind.decide(1, "¿Quién ganó el mundial 2022?")["reply"] == "Lo ganó Francia." and len(server.bodies) == 1


def test_a_curiosity_asked_for_is_looked_up_too(tmp_path: Path, monkeypatch) -> None:
    # feria 2026-10-27: «Dime un dato curioso del cuerpo humano» → «el estribo, en el pie», from memory
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_say("El estribo está en el pie."), _call("web_search", {"query": "dato curioso"}),
                                    _say("Un chiste."), _say("Hola.")])
    assert mind.decide(1, "Dime un dato curioso del cuerpo humano.")["kind"] == "action"
    assert mind.decide(2, "Cuéntame un chiste corto.")["reply"] == "Un chiste."
    assert mind.decide(3, "Curiosamente, hola.")["reply"] == "Hola." and len(server.bodies) == 4


def test_curiosity_named_without_asking_for_one_is_not_held(tmp_path: Path, monkeypatch) -> None:
    # PC review 2026-10-27: «Por curiosidad, ¿qué hora es?» names curiosity and asks for no curious fact
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_say("Son las 10."), _say("Bien."), _call("web_search", {"query": "pulpos"})])
    assert mind.decide(1, "Por curiosidad, ¿qué hora es?")["reply"] == "Son las 10."
    assert mind.decide(2, "Tengo curiosidad: ¿cómo estás hoy?")["reply"] == "Bien."
    mind, server = _mind(tmp_path, [_say("Tienen tres corazones."), _call("web_search", {"query": "pulpos"})])
    assert mind.decide(3, "Cuéntame una curiosidad sobre los pulpos.")["kind"] == "action"


def test_the_model_writes_the_search_itself_when_it_can(tmp_path: Path, monkeypatch) -> None:
    # soak 2026-10-27: after the note alone, «¿Quieres que busque en internet…?» 3 of 8; the model fills web_search
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_say("¿Quieres que busque quién ganó el Nobel de Física 2023?")])
    fills: list[str] = []

    def fill_call(body, wire):
        fills.append(wire)
        return {"name": "web_search", "arguments": {"query": "Nobel de Física 2023"}, "timings": {}}

    server.fill_call = fill_call
    step = mind.decide(1, "¿Quién ganó el premio Nobel de Física 2023?")
    assert step["kind"] == "action" and step["operation"] == "web_search" and fills == ["web_search"]
    assert len(server.bodies) == 1 and DATED_NOTE not in [m.get("content") for m in mind.conversation]


def test_a_dated_question_about_a_name_memory_gave_is_not_looked_up(tmp_path: Path, monkeypatch) -> None:
    # PRIV2 (privacy): the look-up of a dated question had no guard: a contact memory returned in an earlier turn, asked
    # of with a year, went to web_search. Only the form: a word of the person's that memory gave in this session.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                    _say("No sé si se casó en 2019."), _call("web_search", {"query": "Telmira boda 2019"})])
    mind.wire_to_op = {**mind.wire_to_op, "memory_recall": "memory.recall"}
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [{"text": "Telmira es mi prima"}]}))  # made up
    assert mind.decide(3, "¿telmira se casó en 2019?")["reply"] == "No sé si se casó en 2019."
    assert len(server.bodies) == 3 and DATED_NOTE not in json.dumps(server.bodies[-1], ensure_ascii=False)


def test_a_dated_question_of_the_world_after_a_memory_read_is_still_looked_up(tmp_path: Path, monkeypatch) -> None:
    # PRIV2: only what memory gave counts, not the keys of its result nor the mind's facts line after it («…terminó sin
    # verificar su efecto»): «efecto» asked of the world is looked up as without the read.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                    _say("Subió el paro."), _call("web_search", {"query": "efecto crisis 2008"})])
    mind.wire_to_op = {**mind.wire_to_op, "memory_recall": "memory.recall"}
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "observed": {"facts": [{"text": "Telmira es mi prima"}]}}))
    assert mind.decide(3, "¿qué efecto tuvo la crisis de 2008?")["kind"] == "action"
    assert server.bodies[-1]["messages"][-1]["content"] == DATED_NOTE


def test_a_dated_question_with_a_word_memory_gave_that_is_no_name_is_still_looked_up(tmp_path: Path,
                                                                                    monkeypatch) -> None:
    # PRIV3 (RVS39 A5): the look-up was off for any word of four letters or more memory gave («costa», «para»…); only
    # the names it gave keep a dated question from the web.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                    _say("Hubo un temporal."), _call("web_search", {"query": "temporal costa 2019"})])
    mind.wire_to_op = {**mind.wire_to_op, "memory_recall": "memory.recall"}
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [{"text": "Telmira es mi prima y vive en la costa"}]}))
    assert mind.decide(3, "¿qué pasó en la costa en 2019?")["kind"] == "action"  # made up
    assert server.bodies[-1]["messages"][-1]["content"] == DATED_NOTE
