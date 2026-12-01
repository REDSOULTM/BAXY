"""APPB14 (VIVOPC7 caso 43: «abre un documento de Word en blanco para dictar», with another document open, became
office_document_create {title: "Nuevo documento", paragraphs: []} 3 of 3 on the PC with the stock model: a title nobody
said written inside, the file saved in Documents\\BAXY unasked, and 1 of 3 answers said it was blank; on the bench, in
Completo, «Documento en blanco» 6 of 6). The tool always takes a title, so with none said the model writes one. Aid
«said_title» compares the form: a new document with no text is only its title, which is the person's when every word of
it is theirs (as a reminder's text) and, read apart, it is the title they gave (as the name of an application, APPB12);
one with text is theirs when the title or the text holds a word of theirs (as a label). Not theirs: nothing is written
and the model reads why, with the call that opens a blank document with no title and nothing saved; made again in that
turn, it goes on marked for the App to hold for their «sí», the title on its card. No list of words."""
import json
from pathlib import Path

from baxy_mind.mind import TITLE_SAID_SYSTEM

from test_mind_final import _call, _mind, _say


def _with_tools(tmp_path: Path, replies: list, installed: str = "Calculadora; Excel; Paint; WordPad; Word"):
    mind, server = _mind(tmp_path, replies)
    mind.tools = [
        {"type": "function", "function": {"name": "office_document_create", "description": "Create a new Office document.",
                                          "parameters": {"type": "object", "properties": {
                                              "format": {"type": "string"}, "title": {"type": "string"},
                                              "paragraphs": {"type": "array", "items": {"type": "string"}}},
                                              "required": ["format", "title"]}}},
        {"type": "function", "function": {"name": "app_open", "description": "Opens an application. Installed applications "
                                          f"(use one of these names as appId): {installed}.", "parameters": {
            "type": "object", "properties": {"appId": {"type": "string"}, "newDocument": {"type": "boolean"}},
            "required": ["appId"]}}}]
    return mind, server


def _reads(server, title) -> list:
    """The title the model writes apart when asked which one the person gave (an exception: it fails)."""
    asked = []
    plain = server.ask_apart

    def ask_apart(body, timeout=60.0):
        if body["messages"][0]["content"] == TITLE_SAID_SYSTEM:
            asked.append(body)
            if isinstance(title, Exception):
                raise title
            return {"choices": [{"message": {"content": title}}]}
        return plain(body, timeout)

    server.ask_apart = ask_apart
    return asked


def _not_run(mind) -> list[dict]:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    return told


def _create(title: str, paragraphs: list[str] | None = None, fmt: str = "docx") -> dict:
    return _call("office_document_create", {"format": fmt, "title": title, "paragraphs": paragraphs or []})


BLANK = _call("app_open", {"appId": "Word", "newDocument": True, "foreground": True})


def test_the_blank_document_of_vivopc7_is_not_written_with_a_title_nobody_said(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_tools(tmp_path, [_create("Nuevo documento"), BLANK])
    asked = _reads(server, "NINGUNO")
    step = mind.decide(1, "abre un documento de Word en blanco para dictar")
    assert step["kind"] == "action" and step["operation"] == "app_open" and step["arguments"]["newDocument"] is True
    told = _not_run(mind)
    assert len(told) == 1 and told[0]["error"] == "title_not_said" and told[0]["title"] == "Nuevo documento"
    assert "«Nuevo» is not among the person's words" in told[0]["reason"]
    assert 'app_open {"appId": "Word", "newDocument": true, "foreground": true}' in told[0]["next"]
    assert asked == []  # a word of the title is not theirs: no question apart


def test_a_title_of_their_words_said_for_something_else_is_read_apart(tmp_path: Path, monkeypatch) -> None:
    # The base on the bench: «Documento en blanco», every word said. Read apart, they gave no title.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_tools(tmp_path, [_create("Documento en blanco"), BLANK])
    asked = _reads(server, "NINGUNO")
    step = mind.decide(1, "abre un documento de Word en blanco para dictar")
    assert step["operation"] == "app_open"
    told = _not_run(mind)
    assert len(told) == 1 and told[0]["error"] == "title_not_said"
    assert told[0]["reason"].endswith("the person's words give it no title")
    assert len(asked) == 1 and "«abre un documento de Word en blanco para dictar»" in asked[0]["messages"][1]["content"]


def test_made_again_it_goes_on_unmarked(  # CONF1: it waited for their «sí»
    tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_tools(tmp_path, [_create("Nuevo documento"), _create("Nuevo documento")])
    _reads(server, "NINGUNO")
    step = mind.decide(1, "abre un documento de Word en blanco para dictar")
    assert step["kind"] == "action" and step["operation"] == "office_document_create"
    # CONF1 (orden del propietario 30-11: crear en lo propio va directo): back once, then on, unmarked.
    assert not step.get("unnamed") and "unsaidTitle" not in step
    assert [t["error"] for t in _not_run(mind)] == ["title_not_said"]


def test_a_title_said_runs_as_before(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, title, read, fmt in (
            ("crea un documento nuevo en blanco del procesador de textos y ponle de título proyecto", "Proyecto",
             "proyecto", "docx"),
            ("crea un documento de word llamado informe", "informe", "informe", "docx"),
            ("haz una planilla excel de gastos", "Gastos", "gastos", "xlsx"),
            ("crea un excel que se llame presupuesto 2027", "Presupuesto 2027", "presupuesto 2027", "xlsx"),
            ("crea un word nuevo que se llame informe de ventas de octubre", "Informe de ventas de octubre",
             "informe de ventas de octubre", "docx")):
        mind, server = _with_tools(tmp_path, [_create(title, fmt=fmt)])
        asked = _reads(server, read)
        step = mind.decide(1, said)
        assert step["operation"] == "office_document_create" and not step.get("unnamed"), said
        assert _not_run(mind) == [], said
        assert asked == [], said  # its words come one after another in what they said: no question apart


def test_a_title_of_their_words_not_in_a_row_runs_when_read_as_theirs(tmp_path: Path, monkeypatch) -> None:
    # «Planilla de gastos» for «…una planilla excel de gastos»: not one after another, read apart as the title they gave.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_tools(tmp_path, [_create("Planilla de gastos", fmt="xlsx")])
    asked = _reads(server, "planilla de gastos")
    step = mind.decide(1, "haz una planilla excel de gastos")
    assert step["operation"] == "office_document_create" and not step.get("unnamed") and _not_run(mind) == []
    assert len(asked) == 1


def test_a_title_given_as_the_answer_to_baxy_runs(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for question, answer, title in (("¿Qué título le pongo?", "proyecto", "Proyecto"),
                                    ("¿Le pongo de título «Notas de clase»?", "sí, dale", "Notas de clase")):
        mind, server = _with_tools(tmp_path, [_say(question), _create(title)])
        asked = _reads(server, "NINGUNO")
        mind.decide(1, "crea un documento de word")
        step = mind.decide(2, answer)
        assert step["operation"] == "office_document_create" and not step.get("unnamed"), answer
        assert _not_run(mind) == [] and asked == [], answer


def test_the_question_apart_reads_baxys_question_too(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_tools(tmp_path, [_say("¿Cómo lo llamo?"), _create("Reunión de lunes")])
    asked = _reads(server, "reunión del lunes")
    mind.decide(1, "crea un documento de word")
    step = mind.decide(2, "ponle reunión del lunes")
    assert step["operation"] == "office_document_create" and not step.get("unnamed") and _not_run(mind) == []
    assert "BAXY había preguntado: «¿Cómo lo llamo?»" in asked[0]["messages"][1]["content"]


def test_a_text_with_their_words_runs_with_no_question(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_tools(tmp_path, [_create("Solicitud", ["Estimado jefe: le pido el viernes libre."])])
    asked = _reads(server, "NINGUNO")
    step = mind.decide(1, "escribe en word una carta corta para mi jefe pidiendo el viernes libre")
    assert step["operation"] == "office_document_create" and not step.get("unnamed")
    assert asked == [] and _not_run(mind) == []


def test_a_text_with_none_of_their_words_goes_back(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_tools(tmp_path, [_create("Nuevo", ["Escribe aquí."]), _say("¿Qué quieres que escriba?")])
    _reads(server, "NINGUNO")
    step = mind.decide(1, "abre un documento de Word en blanco para dictar")
    assert step["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 1 and told[0]["error"] == "document_not_said"


def test_a_question_with_no_answer_holds_nothing(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_tools(tmp_path, [_create("Documento en blanco")])
    _reads(server, TimeoutError("slow"))
    step = mind.decide(1, "abre un documento de Word en blanco para dictar")
    assert step["operation"] == "office_document_create" and not step.get("unnamed") and _not_run(mind) == []


def test_off_with_the_aid(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "said_app")
    mind, server = _with_tools(tmp_path, [_create("Nuevo documento")])
    asked = _reads(server, "NINGUNO")
    step = mind.decide(1, "abre un documento de Word en blanco para dictar")
    assert step["operation"] == "office_document_create" and not step.get("unnamed")
    assert asked == [] and _not_run(mind) == []


def test_no_blank_document_is_offered_in_a_program_not_installed(tmp_path: Path, monkeypatch) -> None:
    # RVAPPB14: «opens a new blank document in Word» would be false with no Word (office_document_create needs no Office).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_tools(tmp_path, [_create("Nuevo documento"), _say("¿Qué título le pongo?")],
                               installed="Calculadora; Paint; WordPad")
    _reads(server, "NINGUNO")
    mind.decide(1, "abre un documento de Word en blanco para dictar")
    told = _not_run(mind)
    assert len(told) == 1 and "app_open" not in told[0]["next"] and "WordPad" not in told[0]["next"]


def test_none_read_with_more_words_is_none(tmp_path: Path, monkeypatch) -> None:
    # RVAPPB14: «Ninguno, la persona no dio título» is no title they gave, and the result does not quote it as one.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_tools(tmp_path, [_create("Documento en blanco"), BLANK])
    _reads(server, "Ninguno, la persona no dio título")
    mind.decide(1, "abre un documento de Word en blanco para dictar")
    told = _not_run(mind)
    assert told[0]["reason"].endswith("the person's words give it no title")


def test_without_the_shortcut_a_title_said_in_a_row_is_read_apart(tmp_path: Path, monkeypatch) -> None:
    import baxy_mind.mind as module
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    monkeypatch.setattr(module, "TITLE_IN_A_ROW", False)
    mind, server = _with_tools(tmp_path, [_create("Documento en blanco"), BLANK])
    asked = _reads(server, "NINGUNO")
    step = mind.decide(1, "abre word, un documento en blanco")
    assert step["operation"] == "app_open" and len(asked) == 1


# APPB14C (RVAPPB14, condición 2 y menor 9): the limits of the gate as they are today, fixed by tests so that what was
# measured keeps standing. Each one says what the gate lets through; an arrangement by form is in APLAZADOS.

def test_the_second_call_with_another_title_not_said_goes_on(  # CONF1
    tmp_path: Path, monkeypatch) -> None:
    # The comment of the gate promises «the same title or another one not said»: the card carries the second one.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_tools(tmp_path, [_create("Nuevo documento"), _create("Sin nombre")])
    _reads(server, "NINGUNO")
    step = mind.decide(1, "abre un documento de Word en blanco para dictar")
    assert step["kind"] == "action" and step["operation"] == "office_document_create"
    assert step["arguments"]["title"] == "Sin nombre" and not step.get("unnamed")  # CONF1: no longer marked
    told = _not_run(mind)
    assert [t["title"] for t in told] == ["Nuevo documento"] and told[0]["error"] == "title_not_said"


def test_limit_a_title_baxy_proposed_and_the_person_refused_is_created_with_no_card(tmp_path: Path, monkeypatch) -> None:
    # Limit of today (RVAPPB14 n01, n02): the words BAXY asked just before count as the person's, so after «¿Lo dejo como
    # «Nuevo documento»?» and a «no» the call with that title runs: no data back, no card. The base would create it too.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for question, answer, title in (("¿Qué título le pongo? ¿Lo dejo como «Nuevo documento»?", "no, sin título",
                                     "Nuevo documento"),
                                    ("¿Lo creo con el título «Documento nuevo»?", "no", "Documento nuevo")):
        mind, server = _with_tools(tmp_path, [_say(question), _create(title)])
        asked = _reads(server, "NINGUNO")
        mind.decide(1, "abre un documento de Word en blanco para dictar")
        step = mind.decide(2, answer)
        assert step["kind"] == "action" and step["operation"] == "office_document_create", answer
        assert not step.get("unnamed") and _not_run(mind) == [] and asked == [], answer


def test_limit_a_title_made_of_words_said_in_a_row_for_something_else_runs_with_no_question(tmp_path: Path,
                                                                                            monkeypatch) -> None:
    # Limit of today (RVAPPB14 q02-q05): with no «Word» or «Excel» in the middle the title's words are all said, one after
    # another, so «Documento en blanco» for «abre un documento en blanco» and «Nuevo documento» for «crea un nuevo
    # documento» are created and saved as before; the measured phrases all had «Word» or «Excel» in the middle.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, title in (("abre un documento en blanco", "Documento en blanco"),
                        ("crea un nuevo documento", "Nuevo documento")):
        mind, server = _with_tools(tmp_path, [_create(title)])
        asked = _reads(server, "NINGUNO")
        step = mind.decide(1, said)
        assert step["operation"] == "office_document_create" and not step.get("unnamed"), said
        assert _not_run(mind) == [] and asked == [], said


def test_limit_a_number_alike_is_taken_as_said(tmp_path: Path, monkeypatch) -> None:
    # Limit of today (RVAPPB14 c17): the words are compared with their spelling (`_alike`), a number too, so «Presupuesto
    # 2026» for «presupuesto 2027» is taken as said.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_tools(tmp_path, [_create("Presupuesto 2026")])
    asked = _reads(server, "presupuesto 2027")
    step = mind.decide(1, "crea un documento llamado presupuesto 2027")
    assert step["operation"] == "office_document_create" and not step.get("unnamed")
    assert _not_run(mind) == [] and asked == []
