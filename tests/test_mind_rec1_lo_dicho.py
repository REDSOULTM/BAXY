"""REC1 (prueba en vivo de la 1.5.6, 17-11: un recordatorio de un día a la semana costó cuatro turnos). «said_days»
retiene el aviso diario del modelo cuando la persona nombra días, y el modelo abre la guía de rutinas; la guía volvía a
preguntar «¿Qué quieres que te diga?» aunque el texto venía en la orden: la lectura tipada del 4B escribe el texto en la
voz de BAXY («riega las plantas» por «regar las plantas») y la comprobación de forma, con razón, no toma lo que la
persona no dijo. Ahora la guía que se abre lleva los datos tipados que el modelo ya dio en la llamada retenida (su
título y su hora), comprobados igual contra las palabras de la persona; y la pregunta del lector pide el texto en las
formas de palabra que la persona dijo."""
from __future__ import annotations

import datetime as dt
import hashlib
import io
import json
import re
import urllib.error
from pathlib import Path

from baxy_mind import routine_fill, routine_guide
from baxy_mind.mind import Mind
from test_mind_final import _call, _say
from test_mind_routine_guide import _guide_mind
from test_mind_rut14_rutinas import _reading

TUESDAY = dt.datetime(2026, 11, 17, 21, 46)
ORDER = "recuérdame regar las plantas cada martes a las 8 de la mañana"
WEEKLY = "todos los martes a las 8 de la mañana recuérdame regar las plantas"
HELD = {"action": "create", "kind": "reminder", "at": "2026-11-24T08:00:00", "recurrence": "daily",
        "title": "Regar las plantas"}
# what the 4B reads of those words (REC1, base c85966a09, seeds 0-2): the text as BAXY will say it
VOICED = {"k": "time", "h": "8", "r": "days", "d": "tue", "t": "riega las plantas", "x": "answer"}


def _at_tuesday(monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    monkeypatch.setattr(Mind, "_now", staticmethod(lambda: TUESDAY))
    monkeypatch.setattr(Mind, "_today", staticmethod(lambda: TUESDAY.date()))


def _mind(tmp_path: Path, replies: list, reads: list):
    mind, server = _guide_mind(tmp_path, replies)
    _reading(server, reads)
    return mind, server


def test_the_text_and_hour_of_the_held_reminder_go_into_the_guide_it_opens(tmp_path: Path, monkeypatch) -> None:
    # the live test t14: said_days holds the daily reminder and the model opens the guide in the same turn
    _at_tuesday(monkeypatch)
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", HELD), _call("baxy_routines", {})], [VOICED])
    step = mind.decide(1, ORDER)
    assert step["kind"] == "conversation"
    assert mind._guide is not None and mind._guide.step == "confirm", step["reply"]
    assert mind._guide.say == "Regar las plantas" and mind._guide.when.clock() == "08:00"
    assert "«Regar las plantas»" in step["reply"] and step["reply"].endswith("¿La guardo?")


def test_a_reminder_held_in_an_earlier_turn_is_not_carried(tmp_path: Path, monkeypatch) -> None:
    # independent review of REC1: the turn after a held reminder may ask for another routine; its hour and title, said
    # in the conversation, passed the check of the words said since then («…a las 8:00…, te digo: «riega…»»)
    _at_tuesday(monkeypatch)
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", HELD), _say("¿Todos los días o solo los martes?"),
                               _call("baxy_routines", {})],
                    [{"k": "time", "r": "days", "d": "mon", "t": "riega las plantas", "x": "answer"}])
    assert mind.decide(1, WEEKLY)["kind"] == "conversation" and mind._guide is None
    # RVT2 (R5): the new request says again the hour and the words of the held title, so that only the cut at the
    # person's words of this turn keeps the earlier call out (said without them, the check of the words kept it out)
    step = mind.decide(2, "vale, entonces crea una rutina que los lunes a las 8 de la mañana me diga regar las plantas")
    guide = mind._guide
    assert guide is not None and guide.say == "" and guide.when.hour is None, step["reply"]


def test_what_the_person_did_not_say_is_not_carried(tmp_path: Path, monkeypatch) -> None:
    _at_tuesday(monkeypatch)
    # a title made of words they never said, and an hour they never said: the guide asks for both
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", {**HELD, "title": "Cuidar el jardín"}),
                               _call("baxy_routines", {})], [{"k": "time", "r": "days", "d": "tue", "x": "answer"}])
    step = mind.decide(1, "cada martes por la mañana recuérdame regar las plantas")
    guide = mind._guide
    assert guide is not None and guide.say == "" and guide.when.hour is None, step["reply"]


def test_a_title_that_carries_the_time_is_no_text(tmp_path: Path, monkeypatch) -> None:
    # REC1 punto 4 ×5 (Radeon): «ponme un recordatorio todos los lunes a las 10 de la mañana» → title «Recordatorio todos
    # los lunes a las 10»: taken as the text, its words took the hour out of what was said and BAXY asked «¿A qué hora?»
    # again and again (4 of 30 saved, base 20 of 30)
    _at_tuesday(monkeypatch)
    said = "ponme un recordatorio todos los martes a las 8 de la mañana"
    for title in ("Recordatorio todos los martes a las 8", "Recordatorio martes"):
        mind, _ = _mind(tmp_path, [_call("schedule_alarms", {**HELD, "title": title}), _call("baxy_routines", {})],
                        [{"k": "time", "h": "8", "r": "days", "d": "tue", "x": "answer"}])
        step = mind.decide(1, said)
        guide = mind._guide
        assert guide is not None and guide.say == "" and guide.when.clock() == "08:00", (title, step["reply"])
        assert guide.step == "say", (title, step["reply"])


def test_a_reminder_that_ran_is_not_carried(tmp_path: Path, monkeypatch) -> None:
    # nothing held: a guide opened after it reads only what the model reads (as in the 1.5.6)
    _at_tuesday(monkeypatch)
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", {**HELD, "at": "08:00", "recurrence": None}),
                               _call("baxy_routines", {})], [VOICED])
    step = mind.decide(1, "mañana a las 8 de la mañana recuérdame regar las plantas")
    assert step["kind"] == "action"   # it runs: «mañana» is the day said
    mind.continue_turn(2, '{"status": "completed", "observed": {}}')
    assert mind._guide is not None and mind._guide.say == ""


def test_a_half_of_the_day_that_is_a_word_of_the_text_is_asked(tmp_path: Path, monkeypatch) -> None:
    # independent review of rec1 (RVT2, R1): «tarde» or «noche» inside the reminder's text stood beside «cada martes a
    # las 8» when the held hour was checked (the held call has no text of the person to leave out), and BAXY proposed
    # «…a las 8:00 de la noche…» where the 1.5.6 asked the half. The model's reading, which leaves its text out, reads
    # that hour without a half: the half is asked, whatever hour the model typed in the held call or in its reading.
    _at_tuesday(monkeypatch)
    for said, title, text in (
            ("recuérdame que no debo llegar tarde cada martes a las 8", "No llegar tarde", "no debo llegar tarde"),
            ("recuérdame no llegar tarde cada martes a las 8", "No llegar tarde", "no llegar tarde"),
            ("recuérdame llamar a mi madre por la tarde cada martes a las 8", "Llamar a mi madre",
             "llamar a mi madre por la tarde"),
            ("recuérdame sacar la basura por la noche cada martes a las 8", "Sacar la basura", "sacar la basura por la noche")):
        for at, hour in (("2026-11-24T08:00:00", "8"), ("2026-11-24T20:00:00", "20")):
            mind, _ = _mind(tmp_path, [_call("schedule_alarms", {**HELD, "title": title, "at": at}),
                                       _call("baxy_routines", {})],
                            [{"k": "time", "h": hour, "r": "days", "d": "tue", "t": text, "x": "answer"}])
            step = mind.decide(1, said)
            guide = mind._guide
            assert guide is not None and guide.when.hour == 8 and guide.when.clock() is None, (said, at, step["reply"])
            assert guide.say == text and guide.step == "when", (said, at, step["reply"])
            assert step["reply"] == "¿A las 8:00 de la mañana o de la tarde?", (said, at)


def test_a_half_said_of_the_hour_stays_with_the_text_beside_it(tmp_path: Path, monkeypatch) -> None:
    # the other side of R1: the half said of the hour itself is kept, with a text that has a word of time or without one
    _at_tuesday(monkeypatch)
    for said, title, text, clock in (
            ("recuérdame no llegar tarde cada martes a las 8 de la mañana", "No llegar tarde", "no llegar tarde", "08:00"),
            ("recuérdame regar las plantas cada martes a las 8 de la noche", "Regar las plantas", "regar las plantas",
             "20:00")):
        mind, _ = _mind(tmp_path, [_call("schedule_alarms", {**HELD, "title": title, "at": f"2026-11-24T{clock}:00"}),
                                   _call("baxy_routines", {})],
                        [{"k": "time", "h": str(int(clock[:2])), "r": "days", "d": "tue", "t": text, "x": "answer"}])
        step = mind.decide(1, said)
        guide = mind._guide
        assert guide is not None and guide.step == "confirm" and guide.when.clock() == clock, (said, step["reply"])


def test_an_hour_said_without_its_half_is_asked_whatever_the_model_typed(tmp_path: Path, monkeypatch) -> None:
    # RVT2 (R5, «8 frente a 20»): the model types 20:00 in the held call and in its reading; the person said «a las 8»
    _at_tuesday(monkeypatch)
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", {**HELD, "at": "2026-11-24T20:00:00"}), _call("baxy_routines", {})],
                    [{"k": "time", "h": "20", "r": "days", "d": "tue", "t": "riega las plantas", "x": "answer"}])
    step = mind.decide(1, "recuérdame regar las plantas cada martes a las 8")
    assert mind._guide is not None and mind._guide.say == "Regar las plantas" and mind._guide.when.clock() is None
    assert step["reply"] == "¿A las 8:00 de la mañana o de la tarde?"


def test_what_the_held_reminder_gave_is_read_back_and_only_their_yes_saves(tmp_path: Path, monkeypatch) -> None:
    # RVT2 (c): nothing the held call gave is saved without being read aloud and their «sí»
    _at_tuesday(monkeypatch)
    for answer in ("sí", "no"):
        mind, _ = _mind(tmp_path, [_call("schedule_alarms", HELD), _call("baxy_routines", {})], [VOICED])
        step = mind.decide(1, ORDER)
        assert step["kind"] == "conversation" and step["reply"].endswith("¿La guardo?")
        assert "martes" in step["reply"] and "8:00" in step["reply"] and "«Regar las plantas»" in step["reply"]
        step = mind.decide(2, answer)
        if answer == "sí":
            assert step["kind"] == "action" and step["operation"] == "baxy.routines", step
            assert step["arguments"] == {"action": "create", "at": "08:00", "repeat": "days", "days": ["tue"],
                                         "steps": ["say: Regar las plantas"]}
        else:
            assert step["kind"] == "conversation", step


def test_a_title_in_which_a_number_a_day_or_a_half_is_read_is_no_text(tmp_path: Path, monkeypatch) -> None:
    # RVT2 (R4): the filter of the title is wider than «it says the routine's time»: any title in which the tables of
    # time read a number, a day or a half of the day is left out, and BAXY asks the text as the 1.5.6 did (a limit:
    # those texts are not helped by the held call; the model's own reading may still give them)
    _at_tuesday(monkeypatch)
    for said, title in (("recuérdame tomar 2 pastillas cada martes a las 8 de la mañana", "Tomar 2 pastillas"),
                        ("recuérdame tomar una pastilla cada martes a las 8 de la mañana", "Tomar una pastilla")):
        mind, _ = _mind(tmp_path, [_call("schedule_alarms", {**HELD, "title": title}), _call("baxy_routines", {})],
                        [{"k": "time", "h": "8", "r": "days", "d": "tue", "x": "answer"}])
        step = mind.decide(1, said)
        guide = mind._guide
        assert guide is not None and guide.say == "" and guide.when.clock() == "08:00", (title, step["reply"])
        assert step["reply"] == "¿Qué quieres que te diga?", title


# FILA11 (T13 en vivo, VIVO7-VIVO9 y VIVR1: «recuérdame todos los lunes a las 10 de la mañana que revise las facturas»
# costó 3 turnos siempre). El 4B pasa el texto en el título de la llamada retenida en la forma de un título («Revisar
# facturas»); la comprobación de forma lo tira con razón («revisar» no se dijo: se dijo «revise») y la lectura tipada
# del mismo turno, sin saberlo, copia el título: BAXY preguntaba «¿Qué quieres que te diga?» con el texto ya dicho.
# Ahora, con un texto rechazado, esa lectura lleva t cerrado a sus palabras (la misma pregunta) y el modelo reescribe.
T13 = "recuérdame todos los lunes a las 10 de la mañana que revise las facturas"
T13_CALL = {"action": "create", "kind": "reminder", "title": "Revisar facturas", "recurrence": "daily", "inMinutes": 1440}
# sha256 of the reading's question in test_the_text_and_hour_of_the_held_reminder_go_into_the_guide_it_opens at
# int-157v 5ede54f96 (before FILA11; at c4cfebaef it was 795f0e0d…, without ALAR4's «s:» line and example): with the
# title taken, the question stays byte for byte the same
ACCEPTED_TITLE_QUESTION = "78209a20af5a516002da6fa4ed77391878d809faaaa59bdf6de6d5ef181cb4e7"
# and of the reading of T13 with T13_CALL held (its title refused) at 5ede54f96 (46acf811… at c4cfebaef): the question
# does not change
T13_QUESTION = "37203977e0758acc5b3c4d20d9e75601a36b88a853113724c03fc96f70d790ce"


def _reading_that_rewrites(server, theirs: dict, copied: dict) -> None:
    """The fake reader writes the text in the person's words only when t's values are closed to their words
    and that text is one of them; else it writes ``copied`` (the title, or the text in BAXY's voice, as the 4B did in
    T13). A «sí» after BAXY's «¿La guardo?» reads as yes."""
    chat = server.chat
    server.asked = []

    def read(body: dict, timeout: float = 120.0, gives_way: bool = False) -> dict:
        if ((body.get("response_format") or {}).get("json_schema") or {}).get("name") != "rutina":
            return chat(body, timeout, gives_way)
        server.asked.append(json.loads(json.dumps(body)))
        question = str(body["messages"][-1]["content"])
        last = question.rsplit("The person's last words: «", 1)[-1]
        closed = _pattern(body)
        given = {"x": "yes"} if last.startswith("sí»") else (
            theirs if closed and ("t" not in theirs or re.fullmatch(closed, theirs["t"])) else copied)
        return {"choices": [{"message": {"content": json.dumps(given, ensure_ascii=False)}}]}

    server.chat = read


def _pattern(asked: dict) -> str:
    return asked["response_format"]["json_schema"]["schema"]["properties"]["t"].get("pattern") or ""


def _allows(asked: dict, text: str) -> bool:
    return bool(_pattern(asked)) and re.fullmatch(_pattern(asked), text) is not None


def test_fila11_a_held_title_in_another_word_form_is_read_again_in_their_words(tmp_path: Path,
                                                                                         monkeypatch) -> None:
    # the title refused («Regar las plantas» for «que riegue las plantas»): the reading of this same turn reads t closed
    # to their words, with the same question
    _at_tuesday(monkeypatch)
    mind, server = _guide_mind(tmp_path, [_call("schedule_alarms", {**HELD, "title": "Regar las plantas"}),
                                          _call("baxy_routines", {})])
    base = {"k": "time", "h": "8", "r": "days", "d": "tue", "x": "answer"}
    _reading_that_rewrites(server, {**base, "t": "riegue las plantas"}, {**base, "t": "Regar las plantas"})
    step = mind.decide(1, "recuérdame todos los martes a las 8 de la mañana que riegue las plantas")
    assert len(server.asked) == 1 and _allows(server.asked[0], "riegue las plantas")
    assert "Regar las plantas" not in str(server.asked[0]["messages"][-1]["content"])
    guide = mind._guide
    assert guide is not None and guide.step == "confirm", step["reply"]
    assert guide.say == "riegue las plantas" and guide.when.clock() == "08:00" and guide.when.days == (1,)
    assert step["reply"].endswith("¿La guardo?"), step["reply"]


def test_fila11_the_live_t13_call_saves_in_two_turns(tmp_path: Path, monkeypatch) -> None:
    _at_tuesday(monkeypatch)
    mind, server = _guide_mind(tmp_path, [_call("schedule_alarms", T13_CALL), _call("baxy_routines", {})])
    base = {"k": "time", "h": "10", "r": "days", "d": "mon", "x": "answer"}
    _reading_that_rewrites(server, {**base, "t": "revise las facturas"}, {**base, "t": "revisa las facturas"})
    step = mind.decide(1, T13)
    assert step["kind"] == "conversation" and step["reply"].endswith("¿La guardo?"), step["reply"]
    assert "¿Qué quieres que te diga?" not in step["reply"]
    assert hashlib.sha256(str(server.asked[0]["messages"][-1]["content"]).encode("utf-8")).hexdigest() == T13_QUESTION
    step = mind.decide(2, "sí")
    assert step["kind"] == "action" and step["operation"] == "baxy.routines", step
    arguments = step["arguments"]
    assert arguments["at"] == "10:00" and arguments["repeat"] == "days" and arguments["days"] == ["mon"], arguments
    said = set(routine_fill.fold(T13).split())
    (spoken,) = arguments["steps"]
    assert spoken.startswith("say: ") and set(routine_fill.fold(spoken[5:]).split()) <= said, spoken


def test_fila11_v2_a_text_the_reading_wrote_in_another_form_goes_back_to_it_once(tmp_path: Path, monkeypatch) -> None:
    # T13 on the 18284 (FILA11, base and v1, 10 of 10): the 4B's reading did not copy the title, it wrote the text in
    # BAXY's voice («revisa las facturas»), refused as well. With no text yet (and no title held), the reading is asked
    # once more with t closed to their words.
    _at_tuesday(monkeypatch)
    for rewrites in (True, False):
        mind, server = _guide_mind(tmp_path, [_call("baxy_routines", {})])
        base = {"k": "time", "h": "10", "r": "days", "d": "mon", "x": "answer"}
        _reading_that_rewrites(server, {**base, "t": "que revise las facturas"} if rewrites else base,
                               {**base, "t": "revisa las facturas"})
        step = mind.decide(1, T13)
        assert len(server.asked) == 2, [asked["messages"][-1]["content"][-300:] for asked in server.asked]
        assert not _pattern(server.asked[0]) and _allows(server.asked[1], "que revise las facturas")
        assert server.asked[0]["messages"][-1] == server.asked[1]["messages"][-1]   # the same question
        guide = mind._guide
        assert guide is not None and guide.when.clock() == "10:00" and guide.when.days == (0,), step["reply"]
        if rewrites:
            assert guide.say == "que revise las facturas" and step["reply"].endswith("¿La guardo?"), step["reply"]
        else:   # it left t out: nothing not said is taken, and BAXY asks the text as before (no third reading)
            assert guide.say == "" and step["reply"] == "¿Qué quieres que te diga?", step["reply"]


def test_fila11_v3_a_refused_text_is_read_again_closed_to_their_words(tmp_path: Path, monkeypatch) -> None:
    # the 18284 (sonda FILA11): with the note alone the 4B wrote «revisa las facturas» 10 of 10, whatever its wording;
    # with t closed to their words it chose «revise las facturas» (as an enum of runs of them 10 of 10; as their words 5 of 5)
    _at_tuesday(monkeypatch)
    mind, server = _guide_mind(tmp_path, [_call("schedule_alarms", T13_CALL), _call("baxy_routines", {})])
    chat, asked = server.chat, []

    def read(body: dict, timeout: float = 120.0, gives_way: bool = False) -> dict:
        if ((body.get("response_format") or {}).get("json_schema") or {}).get("name") != "rutina":
            return chat(body, timeout, gives_way)
        asked.append(body)
        given = {"k": "time", "h": "10", "r": "days", "d": "mon", "x": "answer",
                 "t": "revise las facturas" if _allows(body, "revise las facturas") else "revisa las facturas"}
        return {"choices": [{"message": {"content": json.dumps(given, ensure_ascii=False)}}]}

    server.chat = read
    step = mind.decide(1, T13)
    assert mind._guide is not None and mind._guide.say == "revise las facturas", step["reply"]
    assert step["reply"].endswith("¿La guardo?"), step["reply"]
    for text in (T13, "que revise las facturas", "revise facturas", "lunes revise las facturas"):
        assert _allows(asked[0], text), text   # their words, any of them, in any order (f4: «avísame que pague…»)
    for text in ("revisa las facturas", "Revisar facturas", "que revise las facturas.", "revise  facturas", ""):
        assert not _allows(asked[0], text), text
    # the bank's form, a title taken: t stays free text, as before
    mind, server = _mind(tmp_path, [_call("schedule_alarms", HELD), _call("baxy_routines", {})], [VOICED])
    mind.decide(1, ORDER)
    assert server.asked[0]["response_format"]["json_schema"]["schema"]["properties"]["t"] == {"type": "string"}


def test_fila11_v7_a_later_answer_is_not_read_again_as_the_text(tmp_path: Path, monkeypatch) -> None:
    # ALAR3 R6 on the 18284 (v6): «sí» to «¿A las 8:00 de la mañana o de la tarde?», read with a text refused
    # («recuerda regar las plantas»), was read again closed to «sí», and the routine's text became «sí». The second
    # reading is only for the turn that opens the guide.
    _at_tuesday(monkeypatch)
    mind, server = _guide_mind(tmp_path, [_call("baxy_routines", {})])
    chat, asked = server.chat, []

    def read(body: dict, timeout: float = 120.0, gives_way: bool = False) -> dict:
        if ((body.get("response_format") or {}).get("json_schema") or {}).get("name") != "rutina":
            return chat(body, timeout, gives_way)
        asked.append(body)
        given = {"k": "time", "h": "8", "r": "days", "d": "mon", "x": "answer"} if len(asked) == 1 else (
            {"t": "sí", "x": "answer"} if _pattern(body) else {"t": "recuerda regar las plantas", "x": "answer"})
        return {"choices": [{"message": {"content": json.dumps(given, ensure_ascii=False)}}]}

    server.chat = read
    mind.decide(1, "a partir del lunes cada mañana a las 8 quiero una rutina")
    mind.decide(2, "sí")
    assert len(asked) == 2 and not any(_pattern(body) for body in asked)
    assert mind._guide is not None and mind._guide.say != "sí"


def test_fila12_t_is_closed_to_the_words_of_the_orders_turn_and_only_for_a_text_of_them() -> None:
    # ALAR3 R6 on the 18284: the guide opened again in a turn of «sí», a text refused, and t closed to «sí» alone was
    # read as «sí» (fila11 v7); closed to all the conversation's words it was read as the whole order (fila11 v8). Now t
    # is closed to the words of the order's turn, and only when the text refused was written from them (of_these_words)
    guide = routine_guide.Guide(lang="es")
    guide.kind = "time"
    said = [("user", "¿qué hora es?"), ("assistant", "Son las 21:46.")]
    body = routine_fill.body(said, T13, guide, "", 0, closed=True)
    assert _allows(body, "que revise las facturas") and not _allows(body, "qué hora es")
    for refused in ("Revisar facturas", "revisa las facturas", "revisar las facturas del lunes"):
        assert routine_fill.of_these_words(refused, T13), refused
    for refused, last in (("recuerda regar las plantas", "sí"), ("recuerda regar las plantas", "sí, a las 8 de la mañana"),
                          ("Recordar regar plantas", "de la mañana, los lunes"), ("", T13)):
        assert not routine_fill.of_these_words(refused, last), (refused, last)


def test_i179_the_words_of_a_time_said_in_the_turn_do_not_make_a_text_of_it() -> None:
    # RVF12 A1: the half counted the hour's and the days' words as any other: a text the check refused made mostly of
    # «a las 8 de la mañana» closed t to the order's words, and the reading could show the hour as the text in «¿La
    # guardo?». A word of the text that the turn has only inside a time it says (routine_guide.spoken, as _times reads
    # it) counts neither way; half or more of the rest must be among the turn's other words
    for refused, last in (("Ir a la reunión de las 8 de la mañana", "recuérdame mañana a las 8 de la mañana"),
                          ("Para la reunión de las 8", "recuérdame mañana a las 8 de la mañana"),
                          ("los jueves a las 6 de la tarde", "recuérdame los jueves a las 6 de la tarde"),
                          ("A las 8 de la mañana", "sí, a las 8 de la mañana"),
                          ("every Monday at 10", "remind me every Monday at 10")):
        assert not routine_fill.of_these_words(refused, last), (refused, last)
    # the text of the turn in another form still is: a day or an hour inside it does not take it away, nor a word of
    # the text that is also a half of the day («tarde» of «que no llegue tarde»)
    for refused, last in (("Revisar facturas", T13), ("revisa las facturas", T13), ("revisar las facturas del lunes", T13),
                          ("No llegar tarde", "recuérdame cada martes a las 8 que no llegue tarde"),
                          ("Preparar la cena de las 9", "recuérdame a las 8 la cena de las 9"),
                          ("Pagar la cuenta de la luz", "avísame los miércoles a las tres de la tarde que hay que pagar la "
                                                        "cuenta de la luz"),
                          ("Review the invoices", "remind me every Monday at 10 to review the invoices")):
        assert routine_fill.of_these_words(refused, last), (refused, last)


def test_fila11_with_the_title_taken_the_reading_is_the_same_byte_for_byte(tmp_path: Path, monkeypatch) -> None:
    # the bank's form (the text said in the title's infinitive): nothing was refused, the question does not change
    _at_tuesday(monkeypatch)
    mind, server = _mind(tmp_path, [_call("schedule_alarms", HELD), _call("baxy_routines", {})], [VOICED])
    assert mind.decide(1, ORDER)["reply"].endswith("¿La guardo?")
    assert len(server.asked) == 1   # one reading, as before: the routine already has its text
    question = str(server.asked[0]["messages"][-1]["content"])
    assert hashlib.sha256(question.encode("utf-8")).hexdigest() == ACCEPTED_TITLE_QUESTION, question
    # and a title of words never said («Cuidar el jardín») still carries nothing into the routine
    mind, server = _mind(tmp_path, [_call("schedule_alarms", {**HELD, "title": "Cuidar el jardín"}),
                                    _call("baxy_routines", {})], [{"k": "time", "r": "days", "d": "tue", "x": "answer"}])
    mind.decide(1, "cada martes por la mañana recuérdame regar las plantas")
    assert mind._guide is not None and mind._guide.say == ""


R6 = "a partir del lunes recuérdame cada mañana a las 8 regar las plantas"


def _closed_writes(server, closed: dict, free: dict) -> None:
    """The fake reader writes ``closed`` when t is closed to their words and ``free`` when it is not, as the 4B did in
    ALAR3 R6 on the 18284 (fila11 31e387f16: closed, «recuérdame cada mañana a las 8 regar las plantas»)."""
    chat = server.chat
    server.asked = []

    def read(body: dict, timeout: float = 120.0, gives_way: bool = False) -> dict:
        if ((body.get("response_format") or {}).get("json_schema") or {}).get("name") != "rutina":
            return chat(body, timeout, gives_way)
        server.asked.append(json.loads(json.dumps(body)))
        return {"choices": [{"message": {"content": json.dumps(closed if _pattern(body) else free, ensure_ascii=False)}}]}

    server.chat = read


def test_fila12_a_guide_opened_after_baxy_spoke_reads_t_as_before(tmp_path: Path, monkeypatch) -> None:
    # RVF11 hallazgo 1 (ALAR3 R6 on the 18284, fila11 31e387f16, 3 of 3): BAXY asked «¿A las 8:00 de la mañana o de la
    # tarde?», the person said «sí» and the guide opened in that turn; t closed to all their words of the conversation
    # let the reading write their whole order (or «sí») as the text, where the base read «regar las plantas». The text
    # refused («Recordar regar plantas», «recuerda regar las plantas») was not written from the words of the turn that
    # opens the guide («sí», «de la mañana, los lunes»: routine_fill.of_these_words): t is read free, as before, in both
    # ways the closed reading came.
    _at_tuesday(monkeypatch)
    hour = {"k": "time", "h": "8", "r": "days", "d": "mon", "x": "answer"}
    for held, free, answer in ((True, "regar las plantas", "de la mañana, los lunes"),
                               (False, "recuerda regar las plantas", "sí")):
        replies = [_say("¿A las 8:00 de la mañana o de la tarde?"),
                   *([_call("schedule_alarms", {**HELD, "title": "Recordar regar plantas"})] if held else []),
                   _call("baxy_routines", {})]
        mind, server = _guide_mind(tmp_path, replies)
        _closed_writes(server, {**hour, "t": R6}, {**hour, "t": free})
        mind.decide(1, R6)
        step = mind.decide(2, answer)
        assert server.asked and not any(_pattern(body) for body in server.asked), (held, step["reply"])
        assert mind._guide is not None and mind._guide.say in ("", "regar las plantas"), (held, step["reply"])
    # the 18285 (fila12 41f8b6a28, R6 10 of 10 as fila11): a guide that ends unsaved leaves the conversation without
    # BAXY's questions (_fold_guide), and the guide opened again in a turn of «sí» had no BAXY line to see. Their words
    # of an earlier turn are still there: t is closed only when the text refused was written from the words of the turn
    # that opens the guide (of_these_words), and «recuerda regar las plantas» was not from «sí»
    mind, server = _guide_mind(tmp_path, [_say("¿A las 8:00 de la mañana o de la tarde?"), _call("baxy_routines", {})])
    _closed_writes(server, {**hour, "t": R6}, {**hour, "t": "recuerda regar las plantas"})
    mind.decide(1, R6)
    mind.conversation[:] = [m for m in mind.conversation if m.get("role") != "assistant"]   # as a fold leaves it
    step = mind.decide(2, "sí")
    assert server.asked and not any(_pattern(body) for body in server.asked), step["reply"]


OTHER = [{"role": "user", "content": "¿qué hora es?"}, {"role": "assistant", "content": "Son las 21:46."},
         {"role": "user", "content": "¿cuánto es 15 por 12?"}, {"role": "assistant", "content": "15 por 12 son 180."},
         {"role": "user", "content": "gracias"}, {"role": "assistant", "content": "De nada."}]


def test_fila12_the_order_after_other_turns_is_read_closed_to_its_own_words(tmp_path: Path, monkeypatch) -> None:
    # the coordinator (21-11): in real use the order comes after other turns of the same conversation; fila12
    # 52dbed8ae closed t only when the order was the first thing said, and T13 went back to 3 turns. The text is closed
    # to the words of the order's own turn, by the held title and by the second reading, after other talk as at once
    _at_tuesday(monkeypatch)
    base = {"k": "time", "h": "10", "r": "days", "d": "mon", "x": "answer"}
    for replies in ([_call("schedule_alarms", T13_CALL), _call("baxy_routines", {})], [_call("baxy_routines", {})]):
        mind, server = _guide_mind(tmp_path, replies)
        mind.new_session(OTHER)
        _closed_writes(server, {**base, "t": "que revise las facturas"}, {**base, "t": "revisa las facturas"})
        step = mind.decide(1, T13)
        assert any(_pattern(body) for body in server.asked), step["reply"]
        assert mind._guide is not None and mind._guide.say == "que revise las facturas", step["reply"]
        # and only to the words of that turn: none of the talk before it
        closed = next(_pattern(body) for body in server.asked if _pattern(body))
        assert re.fullmatch(closed, "que revise las facturas") and not re.fullmatch(closed, "gracias")


def test_fila12_words_the_model_wrote_beside_its_call_are_not_an_earlier_line(tmp_path: Path, monkeypatch) -> None:
    # the 18285 (fila12 976487b7f, held-out h03 s1): the model's own words beside the call that opens the guide come
    # after the person's in the conversation; they are of this turn, not something said before their words
    _at_tuesday(monkeypatch)
    beside = {"choices": [{"message": {"content": "Claro, te preparo el recordatorio.", "tool_calls": [
        {"id": "c1", "function": {"name": "baxy_routines", "arguments": "{}"}}]}}]}
    mind, server = _guide_mind(tmp_path, [beside])
    hour = {"k": "time", "h": "10", "r": "days", "d": "mon", "x": "answer"}
    _closed_writes(server, {**hour, "t": "que revise las facturas"}, {**hour, "t": "revisa las facturas"})
    step = mind.decide(1, T13)
    assert [bool(_pattern(body)) for body in server.asked] == [False, True], step["reply"]
    assert mind._guide is not None and mind._guide.say == "que revise las facturas", step["reply"]


def _refuses_a_pattern(server, free: dict) -> None:
    """A server that does not take ``pattern`` in a schema (a provider by API: 400 Bad Request) and reads ``free``."""
    chat = server.chat
    server.asked = []

    def read(body: dict, timeout: float = 120.0, gives_way: bool = False) -> dict:
        if ((body.get("response_format") or {}).get("json_schema") or {}).get("name") != "rutina":
            return chat(body, timeout, gives_way)
        server.asked.append(json.loads(json.dumps(body)))
        if _pattern(body):
            raise urllib.error.HTTPError("http://127.0.0.1/v1/chat/completions", 400, "Bad Request", {},
                                         io.BytesIO(b'{"error":{"code":400,"message":"pattern is not supported"}}'))
        return {"choices": [{"message": {"content": json.dumps(free, ensure_ascii=False)}}]}

    server.chat = read


def _read_rows(tmp_path: Path) -> list[dict]:
    rows = [json.loads(line) for line in (tmp_path / "turns.jsonl").read_text(encoding="utf-8").splitlines() if line]
    return [row for row in rows if row["stage"] == "turn.routine_read"]


def test_fila12_the_reading_keeps_what_the_model_wrote_before_it_is_parsed(tmp_path: Path, monkeypatch) -> None:
    # RVF11 hallazgo 4: what the model wrote was taken after the parse, so a parse that raised left it out of the row
    # just where it is wanted; and a reply of another shape was caught as AttributeError, which may hide a bug of parse
    _at_tuesday(monkeypatch)
    mind, _ = _mind(tmp_path, [_call("baxy_routines", {})], ['{"k": "time", "h": "8"'])

    def raises(reply, guide=None):
        raise ValueError("parse")

    monkeypatch.setattr(routine_fill, "parsed", raises)
    mind.decide(1, "cada martes a las 8 recuérdame regar las plantas")
    (row,) = _read_rows(tmp_path)
    assert row["failure"] == "ValueError" and row["answer"] == '{"k": "time", "h": "8"', row
    monkeypatch.undo()
    _at_tuesday(monkeypatch)
    mind, server = _guide_mind(tmp_path / "otra", [_call("baxy_routines", {})])
    (tmp_path / "otra").mkdir()
    chat = server.chat

    def other_shape(body: dict, timeout: float = 120.0, gives_way: bool = False) -> dict:
        if ((body.get("response_format") or {}).get("json_schema") or {}).get("name") != "rutina":
            return chat(body, timeout, gives_way)
        return {"choices": [{"message": "no es un objeto"}]}

    server.chat = other_shape
    mind.decide(1, "cada martes a las 8 recuérdame regar las plantas")
    (row,) = _read_rows(tmp_path / "otra")
    assert row["failure"] == "unreadable" and row["answer"] == "", row


def test_fila12_the_products_trace_of_the_reading_keeps_no_words(tmp_path: Path, monkeypatch) -> None:
    # RVF11 hallazgo 5: turn.routine_read carries what the model wrote; the product's trace (trace_words False) writes
    # only TRACE_FACTS, with the text refused and the reading closed (T13) as without
    _at_tuesday(monkeypatch)
    mind, server = _guide_mind(tmp_path, [_call("schedule_alarms", T13_CALL), _call("baxy_routines", {})])
    mind.trace_words = False
    base = {"k": "time", "h": "10", "r": "days", "d": "mon", "x": "answer"}
    _reading_that_rewrites(server, {**base, "t": "revise las facturas"}, {**base, "t": "revisa las facturas"})
    mind.decide(1, T13)
    rows = _read_rows(tmp_path)
    assert rows and all(set(row) <= Mind.TRACE_FACTS for row in rows), rows
    assert "facturas" not in (tmp_path / "turns.jsonl").read_text(encoding="utf-8")


def test_fila12_a_half_of_the_day_in_the_text_read_again_is_asked(tmp_path: Path, monkeypatch) -> None:
    # RVF11 hallazgo 7 (I157): the second reading gives the text; the hour stays the first's, read leaving out the words
    # of the text it wrote. When the text read again has «tarde» and the refused one did not, «tarde» is the text's and
    # the half of «a las 8» is asked, as when the text is taken at once
    _at_tuesday(monkeypatch)
    for typed in ("8", "20"):   # the hour as the model may type it
        mind, server = _guide_mind(tmp_path, [_call("baxy_routines", {})])
        hour = {"k": "time", "h": typed, "r": "days", "d": "tue", "x": "answer"}
        _closed_writes(server, {**hour, "t": "que no llegue tarde"}, {**hour, "t": "no llegues"})
        step = mind.decide(1, "recuérdame cada martes a las 8 que no llegue tarde")
        guide = mind._guide
        assert len(server.asked) == 2 and guide is not None and guide.say == "que no llegue tarde", step["reply"]
        assert guide.when.hour == 8 and guide.when.clock() is None, (typed, step["reply"])
        assert step["reply"] == "¿A las 8:00 de la mañana o de la tarde?", (typed, step["reply"])


def test_fila12_the_pattern_takes_their_words_with_any_sign_as_written() -> None:
    # RVF11 pruebas que faltan (a): signs inside a word are escaped, each word is taken as written and nothing else
    words = ["10:00", "don't", "a/b", "sacar-basura", "🌱", "ñandú", "$5", "50%", "[x]", "a.b", "x{2}", "c:\\dir",
             "—", "l’eau", "a|b", "b(c)d"]
    pattern = routine_fill.theirs_pattern([" ".join(words)])
    for word in words:
        assert re.fullmatch(pattern, word), word
    assert re.fullmatch(pattern, "sacar-basura a las 10:00") is None   # «a», «las» not said
    assert re.fullmatch(pattern, "10:00 ñandú 🌱")
    for other in ("1000", "dont", "ab", "50", "x", "xx", "a", "b", "Ñandú", "10:00 ", " 10:00"):
        assert re.fullmatch(pattern, other) is None, other


def test_fila12_the_second_reading_only_adds_a_text(tmp_path: Path, monkeypatch) -> None:
    # RVF11 pruebas que faltan (e): a second reading that fails keeps the first as read; a routine of a word and a guide
    # that already has its text do not read again
    _at_tuesday(monkeypatch)
    hour = {"k": "time", "h": "10", "r": "days", "d": "mon", "x": "answer"}
    mind, server = _guide_mind(tmp_path, [_call("baxy_routines", {})])
    _refuses_a_pattern(server, {**hour, "t": "revisa las facturas"})
    step = mind.decide(1, T13)
    assert [bool(_pattern(body)) for body in server.asked] == [False, True], step["reply"]
    guide = mind._guide
    assert guide is not None and guide.when.clock() == "10:00" and guide.when.days == (0,) and guide.say == ""
    assert step["reply"] == "¿Qué quieres que te diga?"
    # a routine of a word: its order refused is not read again
    mind, server = _guide_mind(tmp_path, [_call("baxy_routines", {})])
    _closed_writes(server, {"k": "word", "p": "buenas noches", "t": "apaga la luz", "x": "answer"},
                   {"k": "word", "p": "buenas noches", "t": "apagar las luces", "x": "answer"})
    mind.decide(1, "cuando te diga buenas noches apaga la luz")
    assert server.asked and not any(_pattern(body) for body in server.asked)
    # a text already in the guide (the held title taken): one reading, as before
    mind, server = _guide_mind(tmp_path, [_call("schedule_alarms", HELD), _call("baxy_routines", {})])
    _closed_writes(server, {**VOICED, "t": "regar las plantas"}, VOICED)
    mind.decide(1, ORDER)
    assert len(server.asked) == 1 and not _pattern(server.asked[0])
    assert mind._guide is not None and mind._guide.say == "Regar las plantas"


def test_fila12_the_pattern_holds_their_last_words_up_to_a_top() -> None:
    # RVF11 hallazgo 2: the pattern grew with every word of the conversation since the last routine (3.000 words: the
    # 18284 did not answer in 60-100 s). It holds their last distinct words, up to THEIRS_MOST; checked still looks at all
    said = [" ".join(f"palabra{i}" for i in range(1000)), "que revise las facturas"]
    pattern = routine_fill.theirs_pattern(said)
    either = pattern[2:pattern.index(")")].split("|")
    assert len(either) == routine_fill.THEIRS_MOST, len(either)
    assert re.fullmatch(pattern, "que revise las facturas") and re.fullmatch(pattern, "palabra999")
    assert not re.fullmatch(pattern, "palabra0")


def test_fila12_a_server_that_refuses_the_pattern_keeps_the_hour_and_days(tmp_path: Path, monkeypatch) -> None:
    # RVF11 hallazgo 3: with the held title refused the first reading is the closed one; a provider that does not take
    # «pattern» failed it, and the whole reading was lost (hour and days too): BAXY asked field by field. Read again once
    # without the pattern, the guide keeps what it read, and only the text is asked, as in the base.
    _at_tuesday(monkeypatch)
    mind, server = _guide_mind(tmp_path, [_call("schedule_alarms", T13_CALL), _call("baxy_routines", {})])
    _refuses_a_pattern(server, {"k": "time", "h": "10", "r": "days", "d": "mon", "t": "revisa las facturas", "x": "answer"})
    step = mind.decide(1, T13)
    assert [bool(_pattern(body)) for body in server.asked] == [True, False], step["reply"]
    guide = mind._guide
    assert guide is not None and guide.when.clock() == "10:00" and guide.when.days == (0,), step["reply"]
    assert step["reply"] == "¿Qué quieres que te diga?", step["reply"]


def test_the_reading_asks_for_the_text_in_the_forms_the_person_said() -> None:
    # the live test t15: «que riegue las plantas» read as «riega las plantas», which the check of their words refuses
    # (RCB2: the question sent for a routine at an hour, or of a kind not yet known, carries it)
    guide = routine_guide.Guide(lang="es")
    for kind in ("time", None):
        guide.kind = kind
        note = routine_fill.body([], "que riegue las plantas", guide, "¿Qué quieres que te diga?", 0)
        assert "word forms they said" in note["messages"][0]["content"]
