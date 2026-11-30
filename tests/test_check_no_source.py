"""Aid «check_no_source» (LIM12B, casos 32 y 33 de la fila 24: H-090 y H-100 de VIVO23, «¿qué es Cola Cao?» → «un cereal
de arroz y maíz» con 0 llamadas): an answer in words in a turn where no call ran at all, with web_search among the tools,
is asked once more with that fact, the draft before it as the model's own, and its tools kept. Only the form is read (no
call in the turn, the tool in the catalog, and the answer names back a word of the person's with a capital); what the
person asked is the model's to read."""
import json
from pathlib import Path

import pytest

from baxy_mind.mind import TURN_FACTS as TURN_FACTS_MARK
from test_mind_final import _call, _mind, _say
from test_mind_aids import _trace

DRAFT = "Cola Cao es un cereal de arroz y maíz."
FACT = "no se ha consultado ninguna fuente"


def _searching_mind(tmp_path: Path, replies: list, with_search: bool = True):
    mind, server = _mind(tmp_path, replies)
    mind.wire_to_op = {"web_search": "web.search", "system_time": "system.time"} if with_search else {
        "system_time": "system.time"}
    mind.risk = {**mind.risk, "web_search": "read_only", "system_time": "read_only"}
    mind.effects = {**mind.effects, "web_search": ["network"], "system_time": []}
    return mind, server


def test_an_answer_with_no_call_in_the_turn_is_told_no_source_was_consulted_and_keeps_the_tools(tmp_path: Path,
                                                                                                 monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _searching_mind(tmp_path, [_say(DRAFT), _call("web_search", {"query": "Cola Cao"})])
    result = mind.decide(1, "¿qué es Cola Cao?")
    assert result["kind"] == "action" and result["operation"] == "web.search"
    last = server.bodies[-1]
    note = last["messages"][-1]
    assert note["role"] == "user" and note["content"].startswith("[Nota interna")
    assert FACT in note["content"] and "web_search" in note["content"]
    assert last["messages"][-2] == {"role": "assistant", "content": DRAFT}, "the draft goes before the note"
    assert last.get("tool_choice") != "none" and not last.get("logit_bias"), "its tools stay so it may search"


def test_the_answer_after_the_note_is_spoken_and_never_asked_again(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    again = "Cola Cao es una bebida."
    mind, server = _searching_mind(tmp_path, [_say(DRAFT), _say(again)])
    assert mind.decide(1, "¿qué es Cola Cao?")["reply"] == again
    assert len(server.bodies) == 2
    told = str(mind.conversation)
    assert FACT not in told and DRAFT not in told, "the note and the draft are for that one answer"


def test_a_turn_that_made_a_call_is_not_told(tmp_path: Path, monkeypatch) -> None:
    # RVS36 A1: an answer that names back a word of the person's, so that only the call keeps the note away.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    told = "En Tokio son las diez."
    mind, server = _searching_mind(tmp_path, [_call("system_time", {}), _say(told), _say(told)])
    mind.decide(1, "¿qué hora es en tokio?")
    assert mind.continue_turn(2, '{"status": "completed", "observed": {"time": "10:00"}}')["reply"] == told
    assert len(server.bodies) == 2


def test_without_web_search_in_the_catalog_nothing_is_told(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _searching_mind(tmp_path, [_say(DRAFT)], with_search=False)
    assert mind.decide(1, "¿qué es Cola Cao?")["reply"] == DRAFT
    assert len(server.bodies) == 1


def test_the_aid_can_be_switched_off(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "answer_check")
    mind, server = _searching_mind(tmp_path, [_say(DRAFT)])
    assert mind.decide(1, "¿qué es Cola Cao?")["reply"] == DRAFT
    assert len(server.bodies) == 1


def test_the_answer_after_the_search_the_note_brought_is_checked_as_any_other(tmp_path: Path, monkeypatch) -> None:
    # RVS34 B1: the note left the turn «checked»; the answer after the search was read as the second one, and with a
    # tool's name in it (rule «internal») the draft from memory was spoken in its place, the falsehood of H-100.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    found = "Cola Cao es un cacao soluble en polvo."
    mind, server = _searching_mind(tmp_path, [_say(DRAFT), _call("web_search", {"query": "Cola Cao"}),
                                              _say("Según web_search, Cola Cao es un cacao soluble en polvo."),
                                              _say(found)])
    assert mind.decide(1, "¿qué es Cola Cao?")["operation"] == "web.search"
    receipt = {"status": "completed", "observed": {"results": [{"title": "Cola Cao", "snippet": found}]}}
    assert mind.continue_turn(2, json.dumps(receipt))["reply"] == found
    rounds = [r.get("round") for r in _trace(mind) if r.get("stage") == "turn.check"]
    assert rounds == [1, 1, 2], "the answer after the search is a first reading; the one after its note, the second"


def test_an_answer_to_baxys_question_is_not_told(tmp_path: Path, monkeypatch) -> None:
    # RVS34 A1: «¿quieres que lo busque?» → «no»: the note's «si te pidió buscar algo… búscalo» there may make a «no» a search.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    # RVS36 A1: the answer names back the person's «cola cao», so that only «answering» keeps the note away.
    mind, server = _searching_mind(tmp_path, [_call("ask_user", {"question": "¿Quieres que lo busque?"}),
                                              _say("Vale, Cola Cao queda sin buscar."),
                                              _call("web_search", {"query": "Cola Cao"})])
    assert mind.decide(1, "¿qué es Cola Cao?")["kind"] == "clarify"
    assert mind.decide(2, "no, gracias, cola cao no")["reply"] == "Vale, Cola Cao queda sin buscar."
    assert len(server.bodies) == 2


def test_words_told_once_that_something_still_rings_are_not_told_again(tmp_path: Path, monkeypatch) -> None:
    # RVS34 A6: after RINGING_STILL_NOTE the answer in words is the model's decision on that note; one note a turn.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    alarm = {"id": "89abcdef", "kind": "alarm", "title": "sal a trabajar", "clock": "07:00"}
    # RVS36 A1: «BAXY» names back the person's «Baxy», so that only «ring_told» keeps the note away.
    told = "Bien. BAXY está aquí."
    mind, server = _searching_mind(tmp_path, [_say(told), _say(told), _say(told)])
    assert mind.decide(1, "¿qué tal Baxy?", None, None, None, None, [alarm])["reply"] == told
    assert len(server.bodies) == 2


def test_only_an_answer_that_names_back_a_word_of_the_person_is_told(tmp_path: Path, monkeypatch) -> None:
    # RVS34 A4 (the owner: as fast as the model alone): the note costs one more round of the model. Only by form, as
    # unsure_fact: a word the person said (four letters or more) that the answer writes with a capital outside a question
    # («cola cao» → «Cola Cao es…»). The hour, a thanks or a story asked for name nothing of theirs: said as written.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for text, answer in (("¿qué hora es?", "Son las diez."), ("gracias", "¡De nada!"),
                         ("inventa un cuento de dos líneas sobre un perro astronauta",
                          "Un perro llamado Rocco voló a la Luna. Volvió con una piedra.")):
        mind, server = _searching_mind(tmp_path, [_say(answer), _say(answer)])
        assert mind.decide(1, text)["reply"] == answer
        assert len(server.bodies) == 1, text
    mind, server = _searching_mind(tmp_path, [_say(DRAFT), _say(DRAFT)])
    assert mind.decide(1, "qué es cola cao")["reply"] == DRAFT
    assert len(server.bodies) == 2 and FACT in server.bodies[-1]["messages"][-1]["content"]


def test_a_name_memory_gave_in_an_earlier_turn_is_not_told(tmp_path: Path, monkeypatch) -> None:
    # RVS36 B1 (privacy): a contact memory_recall returned in an earlier turn is the person's, never a web query
    # (_unkept, as unsure_fact): named back in the next turn with no call, it brings no note and no search.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _searching_mind(tmp_path, [_call("memory_recall", {"query": "Telmira"}), _say("Telmira es tu prima."),
                                              _say("Telmira vive en Brumavel."),
                                              _call("web_search", {"query": "Telmira Brumavel"})])
    mind.wire_to_op = {**mind.wire_to_op, "memory_recall": "memory.recall"}
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [{"text": "Telmira es mi prima, vive en Brumavel"}]}))
    assert mind.decide(3, "¿y qué sabes de telmira?")["reply"] == "Telmira vive en Brumavel."
    assert len(server.bodies) == 3, "one request for that answer"
    assert FACT not in str(server.bodies[-1]["messages"])


def test_a_name_memory_gave_that_both_open_with_is_not_told(tmp_path: Path, monkeypatch) -> None:
    # RVS38 B1 (privacy): the word both open with was taken away before the guard looked, so with the contact as that
    # word («telmira, ¿se mudó a valparaíso?» → «Telmira vive en Brumavel; de Valparaíso…») the guard saw only
    # «valparaiso», found it nowhere in memory and let the note out. The guard reads every word named back.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    answer = "Telmira vive en Brumavel; de Valparaíso no sé nada."
    mind, server = _searching_mind(tmp_path, [_call("memory_recall", {"query": "Telmira"}), _say("Telmira es tu prima."),
                                              _say(answer), _call("web_search", {"query": "Telmira Valparaíso"})])
    mind.wire_to_op = {**mind.wire_to_op, "memory_recall": "memory.recall"}
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [{"text": "Telmira es mi prima, vive en Brumavel"}]}))
    assert mind.decide(3, "telmira, ¿se mudó a valparaíso?")["reply"] == answer
    assert len(server.bodies) == 3, "one request for that answer"
    assert FACT not in str(server.bodies[-1]["messages"])


def test_the_word_both_open_with_is_not_a_name_told_back(tmp_path: Path, monkeypatch) -> None:
    # RVS36 A3 (the owner: as fast as the model alone): «hola» → «¡Hola!» cost a round more, 16 of 20 greetings on
    # LIM12D's bench. Only by form: the word the person's words and the answer both open with is not counted; the brand
    # asked for and «busca cuánto dura…» → «Dura dos horas.» still are.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for text, answer in (("hola, ¿qué tal?", "¡Hola! Todo bien por aquí."), ("buenos días", "¡Buenos días!"),
                         ("cuatro por cinco", "Cuatro por cinco son veinte.")):
        mind, server = _searching_mind(tmp_path, [_say(answer), _say(answer)])
        assert mind.decide(1, text)["reply"] == answer
        assert len(server.bodies) == 1, text
    for text, answer in (("qué es cola cao", DRAFT), ("busca cuánto dura Brumas de Velmar", "Dura dos horas.")):
        mind, server = _searching_mind(tmp_path, [_say(answer), _say(answer)])
        assert mind.decide(1, text)["reply"] == answer
        assert len(server.bodies) == 2 and FACT in server.bodies[-1]["messages"][-1]["content"], text


def _acting_mind(tmp_path: Path, replies: list, wire: str, operation: str, risk: str):
    # The catalog's weights as the bench's cat_c.json gives them (CEN178): file.write low_reversible, app.installed
    # read_only, both with no effect; web.search read_only with the network effect.
    mind, server = _searching_mind(tmp_path, replies)
    mind.wire_to_op = {**mind.wire_to_op, wire: operation}
    mind.risk = {**mind.risk, wire: risk}
    mind.effects = {**mind.effects, wire: []}
    return mind, server


def test_a_file_written_after_the_note_never_runs_and_the_draft_is_spoken(tmp_path: Path, monkeypatch) -> None:
    # CEN178 cen-c-programa s2 (LIM12H): «hazme un programita en Python que sume dos números» → the code in words and a
    # question; after SOURCE_NOTE the model wrote file_write to a path it made up, a file nobody asked for. The round the
    # note brings ends only in a read of the network or in words: the call is dropped unrun and the draft is spoken.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    draft = ("Claro, aquí tienes un programa en Python que suma dos números.\n\na = float(input())\nb = float(input())\n"
             "print(a + b)\n\n¿Quieres que lo guarde en un archivo o prefieres ejecutarlo tú?")
    mind, server = _acting_mind(tmp_path, [_say(draft), _call("file_write", {"path": "C:/Users/Ana/programas.py",
                                                                             "content": "print(1)"})],
                                "file_write", "file.write", "low_reversible")
    result = mind.decide(1, "hazme un programita en Python que sume dos números")
    assert result["kind"] == "conversation" and result["reply"] == draft
    assert len(server.bodies) == 2 and FACT in server.bodies[-1]["messages"][-1]["content"]
    told = str(mind.conversation)
    assert "file_write" not in told and FACT not in told, "nothing of the dropped call is left to tell it done"
    assert mind.conversation[-1] == {"role": "assistant", "content": draft}
    dropped = [r for r in _trace(mind) if r.get("kind") == "source_act_dropped"]
    assert [r.get("operation") for r in dropped] == ["file.write"]


def test_a_read_of_the_pc_after_the_note_never_runs_and_the_draft_is_spoken(tmp_path: Path, monkeypatch) -> None:
    # CEN178 cen-c-c129-V3 s1 (LIM12H): after the note the model read app_installed for the app the person named; a
    # read of the PC is no look-up of the world. Dropped unrun; the draft is the answer.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    draft = ("Para cerrarlo necesito saber si tienes una aplicación llamada Pirulo Chat instalada en tu PC. "
             "¿Tienes esa aplicación?")
    mind, server = _acting_mind(tmp_path, [_say(draft), _call("app_installed", {"name": "Pirulo Chat"})],
                                "app_installed", "app.installed", "read_only")
    result = mind.decide(1, "Porfa saca el Pirulo Chat de la bandeja, ciérralo entero")
    assert result["kind"] == "conversation" and result["reply"] == draft
    assert len(server.bodies) == 2
    assert "app_installed" not in str(mind.conversation)


def test_a_file_written_later_in_the_round_of_the_note_never_runs_either(tmp_path: Path, monkeypatch) -> None:
    # RVS42 B1 (LIM12I): the gate read only the first reply after SOURCE_NOTE. When that reply was a search that did not
    # run (cut at its length here; held by a doubt or corrected, the same way), the model decided again in the same round
    # and a file_write ran. The round ends only in a read of the network or in words, whichever reply of it writes them.
    from baxy_mind.mind import DECISION_TOKENS, LONG_CALL_TOKENS
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)

    def cut(tokens: int) -> dict:
        return {"choices": [{"finish_reason": "length", "message": {"content": "", "tool_calls": [
            {"id": "c1", "function": {"name": "web_search", "arguments": '{"query": "programa en Python que'}}]}}],
            "usage": {"prompt_tokens": 30000, "completion_tokens": tokens}}

    draft = ("Claro, aquí tienes un programa en Python que suma dos números.\n\nprint(1 + 2)\n\n"
             "¿Quieres que lo guarde en un archivo?")
    mind, server = _acting_mind(tmp_path, [_say(draft), cut(DECISION_TOKENS), cut(LONG_CALL_TOKENS),
                                           _call("file_write", {"path": "C:/Users/Ana/programas.py", "content": "x"})],
                                "file_write", "file.write", "low_reversible")
    result = mind.decide(1, "hazme un programita en Python que sume dos números")
    assert result["kind"] == "conversation" and result["reply"] == draft
    assert "file_write" not in str(mind.conversation)
    assert [r.get("operation") for r in _trace(mind) if r.get("kind") == "source_act_dropped"] == ["file.write"]


def test_a_search_after_the_note_runs_with_the_catalogs_weights(tmp_path: Path, monkeypatch) -> None:
    # LIM12H, what lim12g won (H-100): «¿qué es Cola Cao?» → note → web_search, read_only with the network effect: it runs.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _acting_mind(tmp_path, [_say(DRAFT), _call("web_search", {"query": "Cola Cao"})],
                                "file_write", "file.write", "low_reversible")
    result = mind.decide(1, "¿qué es Cola Cao?")
    assert result["kind"] == "action" and result["operation"] == "web.search"
    assert not [r for r in _trace(mind) if r.get("kind") == "source_act_dropped"]


RECALLED = {"text": "Telmira es mi prima, vive en Brumavel y canta en el coro Ilvenar"}  # made up (PRIV2)


def _recalling(tmp_path: Path, replies: list):
    mind, server = _searching_mind(tmp_path, replies)
    mind.wire_to_op = {**mind.wire_to_op, "memory_recall": "memory.recall", "memory_save": "memory.save"}
    mind.effects = {**mind.effects, "web_search": ["network"]}  # as the catalog gives it
    return mind, server


def _told(server) -> bool:
    return FACT in json.dumps(server.bodies[-1]["messages"], ensure_ascii=False)


def test_a_name_memory_gave_is_not_told_once_its_body_was_left_out(tmp_path: Path, monkeypatch) -> None:
    # PRIV2 (RVS38 A1, privacy): a reading of memory past OLD_BODY_CHARS keeps only its facts once a newer turn read
    # something (old_bodies); the guard read the conversation, the contact was no longer in it and the note came out.
    # What memory gave is compared as the mind keeps it for the session: never sent to the model or the trace, nor in
    # the conversation the App keeps («Ilvenar» is only in memory's result); PRIV3 (RVS39 A3): only in the session's own
    # state, folded.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    answer = "Telmira vive en Brumavel."
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                         _call("system_time", {}), _say("Son las diez."), _say(answer),
                                         _call("web_search", {"query": "Telmira Brumavel"})])
    mind.decide(1, "¿quién es telmira?")
    items = [RECALLED, *({"text": f"nota {n}: " + "x" * 60} for n in range(20))]
    mind.continue_turn(2, json.dumps({"status": "completed", "items": items}))
    mind.decide(3, "¿qué hora es?")
    mind.continue_turn(4, json.dumps({"status": "completed", "observed": {"time": "10:00"}}))
    assert mind.decide(5, "¿y dónde vive telmira?")["reply"] == answer
    assert "Ilvenar" not in json.dumps(server.bodies[4], ensure_ascii=False), "the body is left out for the model"
    assert len(server.bodies) == 5 and not _told(server), "one request for that answer, no note"
    session = mind.export_session()
    kept = json.dumps([session[:-1], (tmp_path / "turns.jsonl").read_text(encoding="utf-8")], ensure_ascii=False)
    assert "ilvenar" not in kept.lower(), "what memory gave is in no conversation kept and no trace"
    assert "ilvenar" in session[-1]["recalled"]["names"], "only in the session's state"


def test_a_name_memory_gave_is_not_told_once_its_turn_was_cut(tmp_path: Path, monkeypatch) -> None:
    # PRIV2 (RVS38 A1): the history's cut (_drop) takes the turn of the reading with it, its result too.
    import baxy_mind.mind as mind_module
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    monkeypatch.setattr(mind_module, "HISTORY_TURNS", 2)
    answer = "Telmira vive en Brumavel."
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                         _say("Son las diez."), _say("Bien."), _say(answer),
                                         _call("web_search", {"query": "Telmira Brumavel"})])
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
    mind.decide(3, "¿qué hora es?")
    mind.decide(4, "¿cómo estás?")
    assert mind.decide(5, "¿y dónde vive telmira?")["reply"] == answer
    assert "Brumavel" not in json.dumps(server.bodies[4], ensure_ascii=False), "the turn is cut for the model"
    assert len(server.bodies) == 5 and not _told(server)


def test_a_name_the_heartbeat_read_in_memory_and_said_is_not_told(tmp_path: Path, monkeypatch) -> None:
    # PRIV2 (RVS38 A2): what the heartbeat read of memory stays out of the conversation (end_beat keeps what BAXY said
    # and did), so no memory result held the contact it named.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    decision = {"pedido": "ninguno", "preferencia": "ninguna", "vence": "cumpleaños de Telmira", "bloqueo": "nada",
                "analisis": "Hoy cumple años Telmira.", "intervenir": True}
    answer = "No sé cuántos cumple Telmira."
    mind, server = _recalling(tmp_path, [_say(json.dumps(decision, ensure_ascii=False)),
                                         _say("Hoy cumple años Telmira."), _say(answer),
                                         _call("web_search", {"query": "Telmira edad"})])
    mind.beat(1, {"now": "10:00", "memory": ["el cumpleaños de mi prima Telmira es el 24 de noviembre"]})
    mind.end_beat()
    assert mind.decide(2, "¿cuántos cumple telmira?")["reply"] == answer
    assert len(server.bodies) == 3 and not _told(server)


def test_a_name_saved_in_this_conversation_is_not_told(tmp_path: Path, monkeypatch) -> None:
    # PRIV2 (RVS38 A2): memory_save's result says back only the value («remembered»), and nothing of a sensitive one;
    # the name the call kept was only in its arguments, which the guard did not read.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    answer = "Telmira vive en Brumavel."
    mind, server = _recalling(tmp_path, [_call("memory_save", {"name": "prima Telmira", "value": "vive en Brumavel"}),
                                         _say("Guardado."), _say(answer),
                                         _call("web_search", {"query": "Telmira Brumavel"})])
    mind.decide(1, "recuerda que mi prima telmira vive en brumavel")
    mind.continue_turn(2, json.dumps({"status": "completed", "observed": {"saved": True, "remembered": "vive en Brumavel"}}))
    assert mind.decide(3, "¿dónde vive telmira?")["reply"] == answer
    assert len(server.bodies) == 3 and not _told(server)


def test_a_name_memory_gave_before_a_session_was_kept_is_not_told_when_it_is_taken_up(tmp_path: Path,
                                                                                      monkeypatch) -> None:
    # PRIV2 (load_session): what the guards keep of memory is the process's, never in the session the App keeps; taken
    # up again, it is made anew from what that session shows: a memory result whole, and, for one whose body was left
    # out before it was kept, what BAXY said in that turn.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Telmira es tu prima."),
                                         _call("system_time", {}), _say("Son las diez."), _say("Bien.")])
    mind.decide(1, "¿quién es telmira?")
    items = [RECALLED, *({"text": f"nota {n}: " + "x" * 60} for n in range(20))]
    mind.continue_turn(2, json.dumps({"status": "completed", "items": items}))
    mind.decide(3, "¿qué hora es?")
    mind.continue_turn(4, json.dumps({"status": "completed", "observed": {"time": "10:00"}}))
    mind.decide(5, "¿cómo estás?")
    kept = mind.export_session()
    assert "Ilvenar" not in json.dumps(kept, ensure_ascii=False)
    answer = "Telmira vive en Brumavel."
    (tmp_path / "again").mkdir()
    again, server = _recalling(tmp_path / "again", [_say(answer), _call("web_search", {"query": "Telmira"})])
    again.load_session(kept)
    assert again.decide(1, "¿y qué sabes de telmira?")["reply"] == answer
    assert len(server.bodies) == 1, "one request for that answer, no note"


def test_a_name_of_a_turn_cut_before_a_session_was_kept_is_not_told_when_it_is_taken_up(tmp_path: Path,
                                                                                        monkeypatch) -> None:
    # PRIV2 (load_session): a turn cut before the session was kept leaves only its line in the cut's note; the line of
    # a turn that called memory stands for what it gave.
    import baxy_mind.mind as mind_module
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    monkeypatch.setattr(mind_module, "HISTORY_TURNS", 2)
    mind, _ = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                    _say("Son las diez."), _say("Bien.")])
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
    mind.decide(3, "¿qué hora es?")
    mind.decide(4, "¿cómo estás?")
    kept = mind.export_session()
    assert "Brumavel" not in json.dumps(kept, ensure_ascii=False)
    answer = "Telmira vive en Brumavel."
    (tmp_path / "again").mkdir()
    again, server = _recalling(tmp_path / "again", [_say(answer), _call("web_search", {"query": "Telmira"})])
    again.load_session(kept)
    assert again.decide(1, "¿y qué sabes de telmira?")["reply"] == answer
    assert len(server.bodies) == 1, "one request for that answer, no note"


def test_a_search_the_model_writes_with_a_name_memory_gave_is_not_sent_and_the_person_is_asked(tmp_path: Path,
                                                                                                monkeypatch) -> None:
    # PRIV2 (privacy, the model's own call): «telmira, ¿se mudó a valparaíso?» → web_search «Telmira se mudó a
    # Valparaíso», 9 of 10 on the bench with no aid's note. A call that would send out a name memory gave in this
    # session does not run: its result says so, and the model asks. Only the form: the name compared, never what was
    # asked. PRIV4 (RVS41 A1): the App holds it for the person's «Sí» and says so; a «sí» in words is no permission of
    # the mind's: the call written again goes held too (the App takes their answer, confirm_pending).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    asked = "Telmira es de tu memoria. ¿Quieres que la busque en internet?"
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                         _call("web_search", {"query": "Telmira se mudó a Valparaíso"}), _say(asked),
                                         _call("web_search", {"query": "Telmira Valparaíso"})])
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
    assert _held_for_the_yes(mind.decide(3, "telmira, ¿se mudó a valparaíso?"))
    assert mind.continue_turn(4, HELD_FOR_THE_YES)["reply"] == asked
    result = mind.decide(5, "sí")
    assert _held_for_the_yes(result) and result["arguments"] == {"query": "Telmira Valparaíso"}


def test_a_search_for_a_name_memory_did_not_give_runs_after_a_memory_read(tmp_path: Path, monkeypatch) -> None:
    # PRIV2 (control): what is not memory's is searched as without the read.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                         _call("web_search", {"query": "Cola Cao"})])
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
    result = mind.decide(3, "¿qué es Cola Cao?")
    assert result["kind"] == "action" and result["arguments"] == {"query": "Cola Cao"} and len(server.bodies) == 3


def test_a_yes_in_words_to_baxys_own_question_lets_no_name_out_the_app_holds_the_call(tmp_path: Path,
                                                                                       monkeypatch) -> None:
    # PRIV3 (RVS39 B1): asked with ask_user, the person's «sí» goes on in the same turn. PRIV4 (RVS41 A1): an answer in
    # words to ask_user is no permission either: the call goes held to the App, which asks for its typed «Sí».
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    asked = "¿Quieres que busque a Telmira en internet?"
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                         _call("ask_user", {"question": asked}), _call("web_search", {"query": "Telmira"})])
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
    assert mind.decide(3, "busca a telmira en internet")["kind"] == "clarify"
    result = mind.decide(4, "sí")
    assert _held_for_the_yes(result) and result["arguments"] == {"query": "Telmira"}


def test_after_a_no_a_name_memory_gave_is_held_again_turns_later(tmp_path: Path, monkeypatch) -> None:
    # PRIV3 (RVS39 A6): asked once, the name went free for the whole session whatever the person answered. It is free
    # only for the person's next message; a call three turns after a «no» is held again and the person asked again.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    asked = "Telmira es de tu memoria. ¿Quieres que la busque en internet?"
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                         _call("web_search", {"query": "Telmira se mudó a Valparaíso"}), _say(asked),
                                         _say("Vale, no la busco."), _say("Son las diez."), _say("Bien."),
                                         _call("web_search", {"query": "Telmira trabajo"})])
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
    assert _held_for_the_yes(mind.decide(3, "telmira, ¿se mudó a valparaíso?"))
    assert mind.continue_turn(3, HELD_FOR_THE_YES)["reply"] == asked
    mind.decide(4, "no, déjalo")
    mind.decide(5, "¿qué hora es?")
    mind.decide(6, "¿cómo estás?")
    assert _held_for_the_yes(mind.decide(7, "¿y a qué se dedica telmira?")), "held again, the person asked again"


def test_a_word_of_the_minds_own_line_for_a_left_out_body_is_no_name_memory_gave(tmp_path: Path, monkeypatch) -> None:
    # PRIV3 (RVS39 B2): a memory result whose body was left out reads «[Resultado omitido para que quepa…»: «Resultado»
    # went into what memory gave, and «busca el resultado del partido» was held with a reason that is not true.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    query = {"query": "resultado del partido de anoche"}
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                         _call("system_time", {}), _say("Son las diez."), _call("web_search", query),
                                         _say("¿Quieres que lo busque?")])
    mind.decide(1, "¿quién es telmira?")
    items = [RECALLED, *({"text": f"nota {n}: " + "x" * 60} for n in range(20))]
    mind.continue_turn(2, json.dumps({"status": "completed", "items": items}))
    mind.decide(3, "¿qué hora es?")
    mind.continue_turn(4, json.dumps({"status": "completed", "observed": {"time": "10:00"}}))
    result = mind.decide(5, "busca el resultado del partido de anoche")
    assert result["kind"] == "action" and result["arguments"] == query


def test_a_true_or_false_in_memorys_result_is_no_name_memory_gave(tmp_path: Path, monkeypatch) -> None:
    # PRIV3 (RVS39 B2): memory_save's result says «"saved": true»; its value read as text, «True», was a name.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _recalling(tmp_path, [_call("memory_save", {"name": "prima Telmira", "value": "vive en Brumavel"}),
                                         _say("Guardado."), _call("web_search", {"query": "True crime"}),
                                         _say("¿Quieres que lo busque?")])
    mind.decide(1, "recuerda que mi prima telmira vive en brumavel")
    mind.continue_turn(2, json.dumps({"status": "completed", "observed": {"saved": True, "exactMatch": False,
                                                                          "remembered": "vive en Brumavel"}}))
    result = mind.decide(3, "busca qué es el true crime")
    assert result["kind"] == "action" and result["arguments"] == {"query": "True crime"}


def test_the_word_baxy_opened_a_sentence_with_is_no_name_when_a_session_is_taken_up(tmp_path: Path,
                                                                                      monkeypatch) -> None:
    # PRIV3 (RVS39 A4): taken up, what BAXY said after a memory call stands for what it gave; the word that opens each
    # of its sentences («Mañana tienes…») counted as a name. A session kept before its state held what memory gave.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _recalling(tmp_path, [_call("memory_recall", {"query": "agenda"}),
                                    _say("Mañana tienes reunión con Telmira.")])
    mind.decide(1, "¿qué tengo mañana?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [{"text": "reunión con Telmira el martes"}]}))
    kept = [m for m in mind.export_session() if m.get("role") != "baxy.session"]
    query = {"query": "Tiempo mañana Valparaíso"}
    (tmp_path / "again").mkdir()
    again, _ = _recalling(tmp_path / "again", [_call("web_search", query), _say("¿Quieres que lo busque?")])
    again.load_session(kept)
    result = again.decide(1, "busca el tiempo de mañana en valparaíso")
    assert result["kind"] == "action" and result["arguments"] == query


def test_a_search_the_heartbeat_writes_with_a_name_it_read_in_memory_is_not_sent(tmp_path: Path, monkeypatch) -> None:
    # PRIV3 (RVS39 A1): what the heartbeat read of memory went into what the guards compare only when it ended, so a
    # search the heartbeat itself wrote with that name was not held in the mind (the App asks first, NetworkEgress).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    decision = {"pedido": "ninguno", "preferencia": "ninguna", "vence": "cumpleaños de Telmira", "bloqueo": "nada",
                "analisis": "Hoy cumple años Telmira.", "intervenir": True}
    asked = "Hoy cumple años Telmira. ¿Quieres que busque un regalo en internet?"
    mind, server = _recalling(tmp_path, [_say(json.dumps(decision, ensure_ascii=False)),
                                         _call("web_search", {"query": "regalo Telmira"}), _say(asked)])
    result = mind.beat(1, {"now": "10:00", "memory": ["el cumpleaños de mi prima Telmira es el 24 de noviembre"]})
    assert result["kind"] != "action" and result["reply"] == asked, "nothing sent out: held, and the person is asked"


def test_a_page_opened_in_a_named_browser_with_a_name_memory_gave_is_not_sent(tmp_path: Path, monkeypatch) -> None:
    # PRIV3 (RVS39 A2): only web.search, web.fetch and browser.navigate were held by their names; any call whose effect
    # in the catalog is the network, with its text arguments, is held the same (as the App reads it, NetworkEgress).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    asked = "¿Quieres que busque a Telmira en YouTube?"
    page = {"browser": "chrome", "url": "https://www.youtube.com/results?search_query=Telmira"}
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                         _call("browser_navigate_named", page), _say(asked)])
    mind.wire_to_op["browser_navigate_named"] = "browser.navigate.named"
    mind.risk["browser_navigate_named"], mind.effects["browser_navigate_named"] = "read_only", ["network"]
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
    assert _held_for_the_yes(mind.decide(3, "abre youtube en chrome y busca a telmira"))


def test_a_name_memory_gave_with_an_apostrophe_or_a_hyphen_after_it_is_not_sent(tmp_path: Path, monkeypatch) -> None:
    # PRIV3 (RVS39 A7): «Telmira's» and «Telmira-Brumavel» were one word each, never «telmira»: each part is compared.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for query in ("Telmira's birthday", "Telmira-Brumavel"):
        asked = "¿Quieres que lo busque en internet?"
        (tmp_path / query).mkdir()
        mind, server = _recalling(tmp_path / query, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                                     _call("web_search", {"query": query}), _say(asked)])
        mind.decide(1, "who is telmira?")
        mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
        assert _held_for_the_yes(mind.decide(3, "search for her birthday")), query


def test_a_name_memory_gave_is_not_sent_from_a_session_taken_up_after_its_body_was_left_out(tmp_path: Path,
                                                                                             monkeypatch) -> None:
    # PRIV3 (RVS39 A3): taken up, what memory gave was made anew from what the kept session shows; a name only an
    # answer of a turn without a memory call repeated, once the reading's body was left out, was lost. What the guards
    # keep of memory goes with the session's own state, on the disk that keeps the session: never in its conversation,
    # never in the trace.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}),
                                    _say("Tienes tres contactos de familia."), _say("Telmira vive en Brumavel."),
                                    _call("system_time", {}), _say("Son las diez."), _say("De nada.")])
    mind.decide(1, "¿quién es de mi familia?")
    items = [RECALLED, *({"text": f"nota {n}: " + "x" * 60} for n in range(20))]
    mind.continue_turn(2, json.dumps({"status": "completed", "items": items}))
    mind.decide(3, "¿dónde vive mi prima?")
    mind.decide(4, "¿qué hora es?")
    mind.continue_turn(5, json.dumps({"status": "completed", "observed": {"time": "10:00"}}))
    mind.decide(6, "gracias")
    kept = mind.export_session()
    shown = json.dumps([m for m in kept if m.get("role") != "baxy.session"], ensure_ascii=False)
    assert "Ilvenar" not in shown and "ilvenar" not in (tmp_path / "turns.jsonl").read_text(encoding="utf-8").lower()
    asked = "¿Quieres que busque en internet si Telmira se mudó a Valparaíso?"
    (tmp_path / "again").mkdir()
    again, server = _recalling(tmp_path / "again", [_call("web_search", {"query": "Telmira Valparaíso"}), _say(asked)])
    again.load_session(kept)
    assert _held_for_the_yes(again.decide(1, "telmira, ¿se mudó a valparaíso?"))


# PRIV4 (RVS41 A1): what the App answers a call it holds for the person's «sí» (NativeTurnLoop.HeldForTheYes).
HELD_FOR_THE_YES = json.dumps({"status": "needs_confirmation", "cause": "memory_name",
                               "next": "nothing ran: ask the person whether to do it; their answer goes in confirm_pending"})


def _held_for_the_yes(result: dict) -> bool:
    """The call goes to the App marked as one that sends a name memory gave: the App holds it for the person's «Sí»."""
    return result["kind"] == "action" and result.get("recalled") is True


def test_in_the_message_after_baxys_question_a_call_with_a_name_memory_gave_is_held_whatever_it_says(
        tmp_path: Path, monkeypatch) -> None:
    # PRIV4 (RVS41 A1): the person's next message was the permission, whatever it said: in the «no» itself, or in
    # another order, a call with the name went out. The permission is typed: the App's card «Sí» (confirm_pending).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    asked = "¿Quieres que busque en internet si Telmira se mudó a Valparaíso?"
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                         _call("web_search", {"query": "Telmira Valparaíso"}), _say(asked),
                                         _call("web_search", {"query": "Telmira Valparaíso"}),
                                         _call("web_search", {"query": "tiempo Valparaíso Telmira"}),
                                         _call("web_search", {"query": "Telmira everest"})])
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
    assert _held_for_the_yes(mind.decide(3, "telmira, ¿se mudó a valparaíso?"))
    assert mind.continue_turn(4, HELD_FOR_THE_YES)["reply"] == asked
    for n, words in enumerate(("no", "no, mejor busca el tiempo en Valparaíso", "busca cuánto mide el everest"), 5):
        assert _held_for_the_yes(mind.decide(n, words, pending={"operation": "web.search"})), words


def test_in_bypass_the_mind_asks_nothing_for_a_name_memory_gave_and_reads_the_search_as_any(
        tmp_path: Path, monkeypatch) -> None:
    # PRIV7 (the owner's rule: in «Sin frenos» BAXY asks no «sí»): the mind does not decide the mode of the guard, the App
    # does (HeldForTheYes: _recalled && !InBypass(); the mind's own _bypass() reads an unreadable file as Bypass, the App
    # reads it as not Bypass, and for a guard the safe side is the App's). In Bypass the App holds nothing: the call goes
    # out as in the delivery, and the result the mind reads has no «their answer to» (that is only for a held call).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    (tmp_path / "data").mkdir()
    (tmp_path / "data" / "confirmation-mode").write_text("bypass", encoding="utf-8")
    monkeypatch.setenv("BAXY_DATA_DIR", str(tmp_path / "data"))
    answer = "No encontré nada de Telmira."
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                         _call("web_search", {"query": "Telmira Valparaíso"}), _say(answer)])
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
    result = mind.decide(3, "telmira, ¿se mudó a valparaíso?")
    assert result["kind"] == "action" and result["operation"] == "web.search"
    assert result["arguments"] == {"query": "Telmira Valparaíso"}
    assert mind.continue_turn(4, json.dumps({"status": "completed", "results": [{"title": "Valparaíso"}]}))["reply"] == answer
    read = json.loads(server.bodies[-1]["messages"][-1]["content"].split(TURN_FACTS_MARK)[0])
    assert "theirAnswer" not in read


def test_the_yes_on_the_card_runs_the_held_call_once_and_a_later_call_with_the_name_is_held_again(
        tmp_path: Path, monkeypatch) -> None:
    # PRIV4 (RVS41 A1, RVS39 A6): the «sí» is the App's: confirm_pending runs the call it holds, and nothing else of
    # the mind's lets the name out; a call with it in a later message is held again.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    asked = "¿Quieres que busque a Telmira en internet?"
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                         _call("web_search", {"query": "Telmira"}), _say(asked),
                                         _call("confirm_pending", {"answer": "yes"}), _say("Telmira es cantante."),
                                         _call("web_search", {"query": "Telmira trabajo"})])
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
    assert _held_for_the_yes(mind.decide(3, "busca a telmira en internet"))
    mind.continue_turn(4, HELD_FOR_THE_YES)
    yes = mind.decide(5, "sí", pending={"operation": "web.search", "arguments": {"query": "Telmira"}})
    assert yes["kind"] == "action" and yes["operation"] == "confirmation.answer" and not yes.get("recalled")
    mind.continue_turn(6, json.dumps({"status": "completed", "results": [{"title": "Telmira, cantante"}]}))
    assert _held_for_the_yes(mind.decide(7, "¿y a qué se dedica telmira?")), "held again: asked again"


@pytest.mark.parametrize("press, result, told", [
    (True, {"status": "completed", "verification": "output_only", "results": [{"title": "Resultados de Telmira"}]},
     "approved running web_search and it ran; it is not a yes to what they asked"),
    (False, {"status": "cancelled", "error": "declined_by_person", "operation": "web.search"},
     "declined running web_search; it is not a no to what they asked")])
def test_the_card_s_answer_to_a_call_held_for_a_name_says_what_it_answered(tmp_path: Path, monkeypatch, press, result,
                                                                           told) -> None:
    # PRIV5 (RVS43 A2): after «telmira, ¿se mudó a valparaíso?» held and the card's «Sí», the model read a «Sí» of the
    # person, answer: yes and a search that said nothing of it, and answered «Sí, Telmira se mudó a Valparaíso» (bench,
    # press, 3 of 5); after «No», «No, no se ha movido». What it reads says what the person's answer was to.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                         _call("web_search", {"query": "Telmira Valparaíso"}),
                                         _say("¿Busco si Telmira se mudó a Valparaíso?"), _say("Vale.")])
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
    mind.decide(3, "telmira, ¿se mudó a valparaíso?")
    held = {"status": "needs_confirmation", "cause": "memory_name", "next": "nothing ran: ask the person",
            "arguments": {"query": "Telmira Valparaíso"}, "waiting": "web_search waits for the person's yes and has not run"}
    mind.continue_turn(4, json.dumps(held))
    read = json.loads(server.bodies[-1]["messages"][-1]["content"].split(TURN_FACTS_MARK)[0])
    assert "until they approve it nothing ran, so what they asked is not known" in read["theirAnswer"]
    mind.confirm(5, press, "Sí" if press else "No")
    mind.continue_turn(6, json.dumps(result))
    read = json.loads(server.bodies[-1]["messages"][-1]["content"].split(TURN_FACTS_MARK)[0])
    assert told in read["theirAnswer"]


def test_a_decision_that_fails_after_a_name_memory_gave_was_held_lets_nothing_out_when_repeated(
        tmp_path: Path, monkeypatch) -> None:
    # PRIV4 (RVS41 A2): failing after the hold, the count of messages and what was held stayed; the message repeated
    # counted as the answer and the call went out with nobody asked.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    words = "telmira, ¿se mudó a valparaíso?"
    call = _call("web_search", {"query": "Telmira Valparaíso"})
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."), call,
                                         RuntimeError("server down"), call, call])
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
    results = []
    for n in (3, 4, 5):
        try:
            results.append(mind.decide(n, words))
        except RuntimeError:
            results.append(None)
    assert any(results) and all(r is None or _held_for_the_yes(r) for r in results), results


def test_once_memory_forgot_everything_a_name_the_open_conversation_still_shows_is_held(tmp_path: Path,
                                                                                      monkeypatch) -> None:
    # PRIV4 (RVS41 A4): «olvida todo» deletes every kept session but the open one (FieldProductChannel.
    # OnEverythingForgotten), and the App tells the mind trace.forget. PRIV5 (RVS43 B1): emptying what the guards kept let
    # out a name the open conversation still shows the model (memory's result stays in it): «Brumavel» went with no card.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                         _call("system_time", {}), _say("Son las diez."),
                                         _call("web_search", {"query": "tiempo en Brumavel"})])
    mind.decide(1, "¿qué sabes de mi prima?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
    assert mind.forget_trace()
    mind.decide(3, "¿qué hora es?")
    mind.continue_turn(4, json.dumps({"status": "completed", "observed": {"time": "10:00"}}))
    assert _held_for_the_yes(mind.decide(5, "¿y qué tiempo hace donde vive?"))


def test_once_memory_forgot_everything_a_name_baxy_said_from_a_body_left_out_is_held(tmp_path: Path,
                                                                                   monkeypatch) -> None:
    # RVS44 B1: a long reading of memory keeps only its facts once a newer turn read something (old_bodies); «olvida
    # todo» after that kept again only the bodies still whole, and «Brumavel», which the open conversation still shows
    # the model in what BAXY said of that reading, went out with no card.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}),
                                         _say("Tu prima Telmira vive en Brumavel."),
                                         _call("system_time", {}), _say("Son las diez."), _say("De nada."),
                                         _call("web_search", {"query": "tiempo en Brumavel"})])
    mind.decide(1, "¿qué sabes de mi prima?")
    items = [RECALLED, *({"text": f"nota {n}: " + "x" * 60} for n in range(20))]
    mind.continue_turn(2, json.dumps({"status": "completed", "items": items}))
    mind.decide(3, "¿qué hora es?")
    mind.continue_turn(4, json.dumps({"status": "completed", "observed": {"time": "10:00"}}))
    mind.decide(5, "gracias")
    shown = json.dumps(mind.conversation, ensure_ascii=False)
    assert "Ilvenar" not in shown and "Brumavel" in shown, "the body is left out; what BAXY said of it is not"
    assert mind.forget_trace()
    assert _held_for_the_yes(mind.decide(6, "¿y qué tiempo hace donde vive?"))


def test_a_long_address_memory_gave_is_held_when_the_model_writes_its_short_reference(tmp_path: Path,
                                                                                    monkeypatch) -> None:
    # PRIV5 (RVS43 A3): an address past LONG_REF_CHARS reaches the model as «ref:rN»; the guard compared the call as
    # written, before the mind put the address back, and a web_fetch of memory's address went out with no card.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    address = "https://coros.example/agenda/" + "temporada-de-invierno/" * 4 + "telmira-canta-en-el-coro"
    mind, server = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima."),
                                         _call("web_search", {"query": "Telmira coro"}), _say("¿Busco a Telmira?"),
                                         _call("confirm_pending", {"answer": "yes"}), _say("Hay una agenda."),
                                         _call("web_fetch", {"url": "ref:r1"})])
    mind.wire_to_op = {**mind.wire_to_op, "web_fetch": "web.fetch"}
    mind.effects = {**mind.effects, "web_fetch": ["network"]}
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
    mind.decide(3, "busca dónde canta telmira")
    mind.continue_turn(4, HELD_FOR_THE_YES)
    mind.decide(5, "sí", pending={"operation": "web.search", "arguments": {"query": "Telmira coro"}})
    mind.continue_turn(6, json.dumps({"status": "completed", "results": [{"title": "Agenda", "url": address}]}))
    assert "ref:r1" in json.dumps(server.bodies[-1]["messages"], ensure_ascii=False)
    result = mind.decide(7, "abre esa página")
    assert result["arguments"]["url"] == address and _held_for_the_yes(result)


def test_the_session_keeps_on_disk_only_the_names_memory_gave(tmp_path: Path, monkeypatch) -> None:
    # PRIV4 (RVS41 A4): every word memory gave, folded and sorted, went with the session («prima», «coro»…): enough to
    # rebuild part of it. Only the names the guard compares go; taken up, they are held as before.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _recalling(tmp_path, [_call("memory_recall", {"query": "familia"}), _say("Es tu prima.")])
    mind.decide(1, "¿quién es telmira?")
    mind.continue_turn(2, json.dumps({"status": "completed", "items": [RECALLED]}))
    kept = mind.export_session()
    assert kept[-1]["recalled"] == {"names": ["brumavel", "ilvenar", "telmira"]}, kept[-1]["recalled"]
    (tmp_path / "again").mkdir()
    again, _ = _recalling(tmp_path / "again", [_call("web_search", {"query": "Brumavel"})])
    again.load_session([m for m in kept if m.get("role") in ("baxy.session",)])
    assert _held_for_the_yes(again.decide(1, "¿qué tal es brumavel?"))


def test_what_a_silent_heartbeat_read_of_memory_is_neither_kept_nor_compared(tmp_path: Path, monkeypatch) -> None:
    # PRIV4 (RVS41 A3): every heartbeat put what it read of memory (up to 20 memories) into what the guards keep, silent
    # or not: the session kept it on disk, and a later search with any of those names was held. Only a heartbeat that
    # acted keeps it, as BAXY then said or did something with it.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    quiet = {"pedido": "ninguno", "preferencia": "ninguna", "vence": "nada", "bloqueo": "nada",
             "analisis": "Nada que hacer.", "intervenir": False}
    mind, server = _recalling(tmp_path, [_say(json.dumps(quiet, ensure_ascii=False)),
                                         _call("web_search", {"query": "Brumavel turismo"})])
    assert mind.beat(1, {"now": "10:00", "memory": ["mi prima Telmira vive en Brumavel"]})["kind"] == "silence"
    mind.end_beat()
    assert "recalled" not in mind.export_session()[-1]
    result = mind.decide(2, "busca qué ver en Brumavel")
    assert result["kind"] == "action" and not result.get("recalled")


def test_what_a_heartbeat_is_told_to_ask_names_the_call_it_held_not_a_search(tmp_path: Path, monkeypatch) -> None:
    # PRIV4 (RVS41 A5): the result of a call held for a name memory gave told the model to ask «whether to search them on
    # the internet», for the weather or music too. It says which call was held, as a fact of it.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    act = {"pedido": "ninguno", "preferencia": "ninguna", "vence": "visita a Telmira", "bloqueo": "nada",
           "analisis": "Hoy visita a Telmira en Brumavel.", "intervenir": True}
    mind, server = _recalling(tmp_path, [_say(json.dumps(act, ensure_ascii=False)),
                                         _call("weather_current", {"location": "Brumavel"}),
                                         _say("¿Quieres que mire el tiempo en Brumavel?")])
    mind.wire_to_op["weather_current"] = "weather.current"
    mind.risk["weather_current"], mind.effects["weather_current"] = "read_only", ["network"]
    mind.beat(1, {"now": "10:00", "memory": ["mi prima Telmira vive en Brumavel"]})
    told = next(m["content"] for m in server.bodies[-1]["messages"][::-1] if m["role"] == "tool")
    assert "weather_current" in told and "internet" not in told, told


def test_a_name_after_a_colon_in_what_baxy_said_counts_when_a_session_kept_before_is_taken_up(tmp_path: Path,
                                                                                              monkeypatch) -> None:
    # PRIV4 (RVS41 A9): taken up without its state (kept before PRIV3), what BAXY said after a memory call stands for
    # what it gave, without the word that opens a sentence; a colon or a new line opened one too: «Tus primos: Telmira…»
    # lost «Telmira».
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    kept = [{"role": "user", "content": "¿quiénes son mis primos?"},
            {"role": "assistant", "content": "", "tool_calls": [{"id": "c1", "type": "function", "function": {
                "name": "memory_recall", "arguments": json.dumps({"query": "primos"})}}]},
            {"role": "tool", "tool_call_id": "c1", "content": "[Resultado omitido]"},
            {"role": "assistant", "content": "Tus primos: Telmira y Bruno."}]
    mind, _ = _recalling(tmp_path, [_call("web_search", {"query": "Telmira"})])
    mind.load_session(kept)
    assert _held_for_the_yes(mind.decide(1, "busca a telmira en internet"))
