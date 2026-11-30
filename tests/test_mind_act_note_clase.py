"""APPB18D (revisión de APPB18B, C1 y M4): ACT_NOTE gives, as an example, a tool of the turn's catalog of the act's own
kind, read as answer_check._matches reads KINDS (a prefix or a whole name, in KINDS' order): «Pauso la música.» with
media_control offered is done by a call such as media_control, never app_open. With no tool of the kind in the catalog the
note offers nothing: it says that nothing was done and asks what the person wants, never «whether they want you to do it».
Form only: no application is named and no word is listed."""
import pathlib
from typing import Iterator

import pytest

from baxy_mind import answer_check, harness_language
from test_mind_final import _mind, _say


def _tool(name: str, description: str) -> dict:
    return {"type": "function", "function": {"name": name, "description": description,
                                             "parameters": {"type": "object", "properties": {}}}}


APP_OPEN = _tool("app_open", "Opens an application.")
MEDIA = _tool("media_control", "Pauses or resumes what is playing.")
TIME = _tool("system_time", "Tells the time.")


@pytest.fixture(autouse=True)
def _back_to_spanish() -> Iterator[None]:
    yield
    harness_language.use("es")


def _note(body: dict) -> str:
    return [m["content"] for m in body["messages"] if m["role"] == "user"][-1]


def _run(tmp_path: pathlib.Path, monkeypatch, tools: dict[str, str], asked: str, told: str, after: str) -> str:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, [_say(told), _say(after)])
    mind.tools = [{"app_open": APP_OPEN, "media_control": MEDIA, "system_time": TIME}[wire] for wire in tools]
    mind.wire_to_op.update(tools)
    step = mind.decide(1, asked)
    assert step["reply"] == after
    assert len(server.bodies) == 2 and server.bodies[1].get("tool_choice") == "none"
    return _note(server.bodies[1])


def test_the_example_is_a_tool_of_the_acts_kind(tmp_path: pathlib.Path, monkeypatch) -> None:
    note = _run(tmp_path, monkeypatch, {"app_open": "app.open", "media_control": "media.control"},
                "pausa la música", "Pauso la música.", "¿Quieres que pause la música?")
    assert "«Pauso la música.»" in note and "Operaciones de este turno: ninguna" in note
    assert "lo haría una llamada como media_control, y no se llamó" in note
    assert "app_open" not in note


def test_the_kinds_order_is_kept_for_opening(tmp_path: pathlib.Path, monkeypatch) -> None:
    note = _run(tmp_path, monkeypatch, {"media_control": "media.control", "app_open": "app.open"},
                "abre algo para hacer cuentas", "Abro la Calculadora para que hagas tus cuentas.",
                "¿Quieres que abra la Calculadora?")
    assert "lo haría una llamada como app_open, y no se llamó" in note and "media_control" not in note


def test_with_no_tool_of_the_kind_the_note_offers_nothing(tmp_path: pathlib.Path, monkeypatch) -> None:
    note = _run(tmp_path, monkeypatch, {"system_time": "system.time"},
                "abre algo para hacer cuentas", "Abro la Calculadora para que hagas tus cuentas.",
                "¿Qué quieres hacer?")
    assert "«Abro la Calculadora para que hagas tus cuentas.»" in note and "Operaciones de este turno: ninguna" in note
    assert "nada de eso se hizo" in note
    assert "lo haría" not in note and "si quiere que lo hagas" not in note and "system_time" not in note
    assert "qué quiere" in note


def test_in_english_the_example_is_of_the_kind_too(tmp_path: pathlib.Path, monkeypatch) -> None:
    harness_language.use("en")
    note = _run(tmp_path, monkeypatch, {"app_open": "app.open", "media_control": "media.control"},
                "pausa la música", "Pauso la música.", "Do you want me to pause the music?")
    assert "it would be done by a call such as media_control, and it was not called" in note
    assert "app_open" not in note


def test_in_english_with_no_tool_of_the_kind_the_note_offers_nothing(tmp_path: pathlib.Path, monkeypatch) -> None:
    harness_language.use("en")
    note = _run(tmp_path, monkeypatch, {"system_time": "system.time"},
                "abre algo para hacer cuentas", "Abro la Calculadora para que hagas tus cuentas.", "What do you want?")
    assert "Operations of this turn: none" in note and "nothing of that was done" in note
    assert "it would be done by" not in note and "whether they want you to do it" not in note
    assert "what they want" in note


def test_act_operation_reads_the_kinds_ops_as_prefixes_in_their_order() -> None:
    assert answer_check.act_operation("reproducir", ["app.open", "media.control"]) == "media.control"
    assert answer_check.act_operation("reproducir", ["app.open"]) == "app.open"  # KINDS: opening a player plays
    assert answer_check.act_operation("abrir", ["media.control", "browser.navigate", "app.open"]) == "app.open"
    assert answer_check.act_operation("abrir", ["browser.navigate"]) == "browser.navigate"
    assert answer_check.act_operation("reproducir", ["system.time"]) is None
    assert answer_check.act_operation("", ["app.open"]) is None
