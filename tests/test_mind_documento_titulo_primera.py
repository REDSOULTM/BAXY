"""DEV12 fila 19 (medida de dev12, 02-12): an office_document_create whose title
(or title and text) holds no word of the person's no longer goes back to the model once («said_title», APPB14), nor is
the title they gave asked of the model apart: the first call goes on as the second did, unmarked."""
import json
from pathlib import Path

from test_mind_final import _call, _mind, _say


def _with_tools(tmp_path: Path, replies: list):
    mind, server = _mind(tmp_path, replies)
    mind.tools = [
        {"type": "function", "function": {"name": "office_document_create", "description": "Create a new Office document.",
                                          "parameters": {"type": "object", "properties": {
                                              "format": {"type": "string"}, "title": {"type": "string"},
                                              "paragraphs": {"type": "array", "items": {"type": "string"}}},
                                              "required": ["format", "title"]}}},
        {"type": "function", "function": {"name": "app_open", "description": "Opens an application. Installed applications "
                                          "(use one of these names as appId): Calculadora; Excel; Word.", "parameters": {
            "type": "object", "properties": {"appId": {"type": "string"}, "newDocument": {"type": "boolean"}},
            "required": ["appId"]}}}]
    asked = []
    plain = server.ask_apart

    def ask_apart(body, timeout=60.0):
        asked.append(body)
        return plain(body, timeout)

    server.ask_apart = ask_apart
    return mind, asked


def _not_run(mind) -> list[dict]:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    return told


def test_a_document_with_a_title_nobody_said_is_created_at_the_first_call(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for title, paragraphs in (("Nuevo documento", []), ("Documento en blanco", []),
                              ("Notas varias", ["Lunes: comprar pan."])):
        create = _call("office_document_create", {"format": "docx", "title": title, "paragraphs": paragraphs})
        mind, asked = _with_tools(tmp_path, [create, _say("No creé nada.")])
        step = mind.decide(1, "abre un documento de Word en blanco para dictar")
        assert step["kind"] == "action" and step["operation"] == "office_document_create", title
        assert step["arguments"]["title"] == title and not step.get("unnamed"), title
        assert _not_run(mind) == [] and asked == [], title
