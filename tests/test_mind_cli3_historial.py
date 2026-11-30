"""CLI3 (sessions of 17/18-11 with a model by API): the translator to an API (or to Ollama) renders no template
(/apply-template answers an empty prompt), so the mind kept the 4B's call format, and with it the aid «calls_as_written»:
every null of a past call went to the API as the text "null" and every boolean as the text "true"/"false". In a tool_use
those are texts: the model by API read its own clicks back with «consequence: "null"» and wrote the text "null" in the
clicks after it; on the new machine, after the switch from the 4B (whose clicks wrote null) to the API, 16 of 16 clicks
were refused (invalid_arguments). A server that renders no template gets the calls as the model wrote them."""
import json
import urllib.error
from pathlib import Path

import pytest

from plantillas_llamada import qwen35
from test_mind_diax2_nulo import CLICK
from test_mind_prefill import _call, _mind, _say


def _arguments_sent(server) -> dict:
    call = next(m for m in reversed(server.bodies[-1]["messages"]) if m.get("tool_calls"))["tool_calls"][0]
    return json.loads(call["function"]["arguments"])


def _read_format(mind, server, render) -> None:
    """The warm-up's read of the call format, with ``render`` as the server's /apply-template."""
    own = server.render
    server.render = render
    try:
        mind._read_call_format()
    finally:
        server.render = own


def _empty(messages, tools, add_generation_prompt, **_) -> str:
    return ""  # as the translator's /apply-template answers: {"prompt": ""}


def _refusing(status: int, probe: int | None):
    """llama-server with the 4B's template that answers ``status`` to one of the format's probes (every one: None)."""
    asked = []

    def render(messages, tools, add_generation_prompt, **_) -> str:
        asked.append(1)
        if probe is None or len(asked) == probe:
            raise urllib.error.HTTPError("http://127.0.0.1:8080/apply-template", status, "refused", None, None)
        return qwen35(messages, tools, add_generation_prompt)
    return render


@pytest.mark.parametrize("setting", ["all", "calls_as_written"])
def test_a_server_that_renders_no_template_gets_the_null_and_the_boolean_as_written(
        tmp_path: Path, monkeypatch, setting: str) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", setting)
    given = {"consequence": None, "label": "Aceptar", "index": 2, "double": True}
    mind, server = _mind(tmp_path, [_call("input_visible_click", given), _say("Listo.")], monkeypatch)
    _read_format(mind, server, _empty)
    mind.tools = [CLICK]
    mind.decide(1, "dale a aceptar")
    mind.continue_turn(2, json.dumps({"status": "completed", "verification": "readback"}))
    assert _arguments_sent(server) == given


# Review RVT4 (C1, C2): only a server that renders no template turns the aid off. The factory's llama-server whose template
# is read, or that answers an HTTP status to a probe (its format is then the one the mind was measured with, as before
# CLI3), sends the 4B its past calls as its template writes them, exactly as the 1.5.6 did.
FACTORY = {"no read (the benches)": None, "the 4B's template read": qwen35,
           "500 to every probe": _refusing(500, None), "500 to the first probe": _refusing(500, 1),
           "503 to the second": _refusing(503, 2), "400 to the third": _refusing(400, 3)}


@pytest.mark.parametrize("read", list(FACTORY))
def test_the_factory_server_still_gets_them_as_its_template_writes_them(tmp_path: Path, monkeypatch, read: str) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "all")
    given = {"consequence": None, "label": "Aceptar", "index": 2, "double": True}
    mind, server = _mind(tmp_path, [_call("input_visible_click", given), _say("Listo.")], monkeypatch)
    if FACTORY[read] is not None:
        _read_format(mind, server, FACTORY[read])
    mind.tools = [CLICK]
    mind.decide(1, "dale a aceptar")
    mind.continue_turn(2, json.dumps({"status": "completed", "verification": "readback"}))
    assert _arguments_sent(server) == {**given, "consequence": "null", "double": "true"}


def test_a_warm_up_that_reads_the_template_after_one_that_read_none_brings_the_aid_back(
        tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "all")
    given = {"consequence": None, "label": "Aceptar"}
    mind, server = _mind(tmp_path, [_call("input_visible_click", given), _say("Listo.")], monkeypatch)
    _read_format(mind, server, _empty)
    _read_format(mind, server, qwen35)
    mind.tools = [CLICK]
    mind.decide(1, "dale a aceptar")
    mind.continue_turn(2, json.dumps({"status": "completed", "verification": "readback"}))
    assert _arguments_sent(server) == {**given, "consequence": "null"}


def test_the_trace_says_why_the_format_was_not_read(tmp_path: Path, monkeypatch) -> None:
    mind, server = _mind(tmp_path, [], monkeypatch)
    _read_format(mind, server, _refusing(503, 2))
    _read_format(mind, server, _empty)
    rows = [json.loads(line) for line in (tmp_path / "turns.jsonl").read_text(encoding="utf-8").splitlines()]
    unread = [row for row in rows if row.get("stage") == "warm.format_unread"]
    assert [(row["status"], row["calls_as_written"]) for row in unread] == [(503, True), (None, False)]
