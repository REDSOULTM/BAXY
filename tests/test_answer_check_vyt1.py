"""VYT1 (sesiones del 17-11, grupo 20; S3·3): an answer told a size of memory that no result of the turn brought (a
search's results had none); the check found it three times (rule «number») and it went out as told. The fact said only
«ese número no está en los resultados» and listed numbers of the results: which number of the answer it was, the model
had to guess, and the note («cuenta sólo lo que muestran los resultados») asked nothing of a figure the model may take
for general knowledge. Now the fact names the figure said, and an answer whose only findings are such figures is asked
again with NUMBER_NOTE: that figure is not given as a datum (taken out, or said as not read). Every word stays the
model's: nothing is cut out of an answer."""
import json
from pathlib import Path

from baxy_mind.answer_check import check
from baxy_mind.mind import CHECK_NOTE, NUMBER_NOTE
from test_mind_aids import _trace
from test_mind_final import _call, _mind, _say

SEARCH = {"status": "completed", "observed": {"query": "Brumaluna requisitos PC", "results": [
    {"title": "Brumaluna - página oficial", "snippet": "Un juego de exploración en un mundo de niebla, en PC desde 2026.",
     "url": "https://example.org/brumaluna"}]}}
VOLUME = {"status": "completed", "observed": {"volume": 35, "muted": False}}


def _receipt(op: str, observation: dict, arguments: dict | None = None) -> dict:
    return {"op": op, "tool": op.replace(".", "_"), "arguments": arguments or {},
            "observation": json.dumps(observation), "outcome": "completed", "completed": True, "read": True}


def test_the_fact_names_the_figure_the_answer_told() -> None:
    findings = check("Brumaluna pide 8 GB de RAM y es un juego ligero.", "qué requisitos pide Brumaluna",
                     [_receipt("web.search", SEARCH, {"query": "Brumaluna requisitos PC"})], [])
    numbers = [f for f in findings if f["rule"] == "number"]
    assert numbers and numbers[0]["fact"].startswith("«8 GB» no está en los resultados"), findings


def test_a_level_and_a_percentage_are_named_too() -> None:
    reading = _receipt("audio.status", VOLUME)
    for answer, said in (("El volumen está al 60 %.", "«60 %»"), ("El volumen está en 60.", "«60»")):
        numbers = [f for f in check(answer, "a cuánto está el volumen", [reading], []) if f["rule"] == "number"]
        assert numbers and numbers[0]["fact"].startswith(said + " no está en los resultados"), (answer, numbers)


def test_a_figure_read_is_not_found() -> None:
    reading = _receipt("audio.status", VOLUME)
    assert not [f for f in check("El volumen está al 35 %.", "a cuánto está el volumen", [reading], [])
                if f["rule"] == "number"]


# ---- the mind --------------------------------------------------------------------------------------------------------
def _configured(tmp_path: Path, replies: list):
    mind, server = _mind(tmp_path, replies)
    mind.configure({"capabilities": [
        {"name": "web.search", "description": "Searches the web.", "risk": "read_only",
         "argumentsSchema": {"type": "object", "properties": {"query": {"type": "string"}}}},
        {"name": "audio.status", "description": "Reads the PC's volume.", "risk": "read_only",
         "argumentsSchema": {"type": "object", "properties": {}}}]})
    return mind, server


def test_an_answer_whose_only_findings_are_figures_not_read_is_told_the_figure_and_not_to_give_it(
        tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _configured(tmp_path, [_call("web_search", {"query": "Brumaluna requisitos PC"}),
                                          _say("Brumaluna pide 8 GB de RAM y es un juego ligero."),
                                          _say("No encontré cuánta RAM pide Brumaluna; es un juego ligero.")])
    first = mind.decide(1, "qué requisitos pide Brumaluna")
    assert first["kind"] == "action" and first["operation"] == "web.search"
    final = mind.continue_turn(1, json.dumps(SEARCH))
    assert final.get("reply") == "No encontré cuánta RAM pide Brumaluna; es un juego ligero."
    note = server.bodies[-1]["messages"][-1]
    assert note["role"] == "user" and note["content"].startswith(NUMBER_NOTE[:60]), note["content"]
    assert "«8 GB»" in note["content"]
    assert server.bodies[-1].get("tool_choice") == "none"  # words only, as CHECK_NOTE asks
    checks = [r for r in _trace(mind) if r["stage"] == "turn.check"]
    assert [c["round"] for c in checks] == [1, 2] and checks[-1]["kept"] is False


def test_a_figure_beside_another_finding_keeps_the_note_of_before(tmp_path: Path, monkeypatch) -> None:
    # A figure and an act told done that no call did: the act weighs more, CHECK_NOTE as before (only figures change).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _configured(tmp_path, [_call("audio_status", {}),
                                          _say("Lo subí y ahora el volumen está al 60 %."),
                                          _say("El volumen está al 35 %.")])
    mind.decide(1, "súbele y dime a cuánto está")
    mind.continue_turn(1, json.dumps(VOLUME))
    rules = {f["rule"] for r in _trace(mind) if r["stage"] == "turn.check" for f in r["findings"]}
    assert "number" in rules and rules - {"number"}, rules
    assert server.bodies[-1]["messages"][-1]["content"].startswith(CHECK_NOTE[:60])
