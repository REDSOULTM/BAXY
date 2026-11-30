"""VYT4 (fila 22, E4 de VYTE1: «sube el volumen 20», 35 → 45, primera respuesta «quedó en 55»): NUMBER_NOTE cierra «con lo
demás tal como lo muestran los resultados» y, con un nivel, el 4B quitaba la cifra, dejaba lo demás y sacaba de lo pedido lo
que no se hizo («He subido el volumen en 20 puntos. Ahora está en 45.»: 14 de 30 en el 8282; 0 de 30 con la cola de
CHECK_NOTE). Esa cola con un tamaño (la memoria libre) sube K1 (6 de 10 contra 2), así que va sólo con la cifra de un nivel
que una llamada de nivel leyó o no leyó (el hallazgo lleva «level» por la clase de llamada, no por palabras)."""
import json
from pathlib import Path

from baxy_mind.answer_check import check
from baxy_mind.mind import CHECK_NOTE, NUMBER_LEVEL_NOTE, NUMBER_NOTE
from test_mind_aids import _trace  # noqa: F401
from test_mind_final import _call, _mind, _say


def _receipt(op: str, observation: dict, arguments: dict | None = None) -> dict:
    return {"op": op, "tool": op.replace(".", "_"), "arguments": arguments or {}, "observation": json.dumps(observation),
            "outcome": "completed", "completed": True, "read": True}


STATUS = _receipt("audio.status", {"status": "completed", "observed": {"state": {"volumePercent": 35, "muted": False}}})
SET = _receipt("audio.volume", {"status": "completed", "observed": {"baseline": {"volumePercent": 35},
                                                                     "final": {"volumePercent": 45}, "applied": True}},
               {"level": 45})
MEMORY = _receipt("system.status", {"status": "completed", "observed": {"memory": {
    "totalBytes": 17007398912, "availableBytes": 6442450944, "total": "15,8 GB", "available": "6 GB", "inUse": "9,8 GB",
    "inUseShare": "62,12 %"}}})


def test_the_note_of_a_level_closes_as_check_note_and_the_one_of_a_size_is_as_it_was() -> None:
    assert NUMBER_LEVEL_NOTE.rsplit("Escribe", 1)[1] == CHECK_NOTE.rsplit("Escribe", 1)[1]
    assert "con lo demás tal como lo muestran los resultados" in NUMBER_NOTE
    for note in (NUMBER_NOTE, NUMBER_LEVEL_NOTE):
        assert "{facts}" in note and "quítala, o di que no la leíste" in note
    assert NUMBER_NOTE.split("Escribe", 1)[0] == NUMBER_LEVEL_NOTE.split("Escribe", 1)[0]


def test_a_figure_of_a_level_is_found_as_a_level_and_a_size_or_a_share_is_not() -> None:
    level = [f for f in check("Listo, el volumen quedó en 55.", "sube el volumen 20", [STATUS, SET], [])
             if f["rule"] == "number"]
    assert level and all(f.get("level") is True for f in level), level
    share = [f for f in check("Tienes el 40 % de la memoria libre.", "qué porcentaje de la memoria tengo libre", [MEMORY], [])
             if f["rule"] == "number"]
    assert share and not any(f.get("level") for f in share), share
    size = [f for f in check("Tienes 99 GB de memoria.", "cuánta memoria tengo", [MEMORY], []) if f["rule"] == "number"]
    assert size and not any(f.get("level") for f in size), size


def _configured(tmp_path: Path, replies: list):
    mind, server = _mind(tmp_path, replies)
    mind.configure({"capabilities": [
        {"name": "audio.status", "description": "Reads the PC's volume.", "risk": "read_only",
         "argumentsSchema": {"type": "object", "properties": {}}}]})
    return mind, server


def test_the_round_of_a_level_figure_is_asked_with_the_level_note(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _configured(tmp_path, [_call("audio_status", {}), _say("El volumen está en 60."),
                                          _say("El volumen está en 35.")])
    first = mind.decide(1, "a cuánto está el volumen")
    assert first["kind"] == "action" and first["operation"] == "audio.status"
    final = mind.continue_turn(1, json.dumps({"status": "completed", "observed": {"volume": 35, "muted": False}}))
    assert final.get("reply") == "El volumen está en 35."
    note = server.bodies[-1]["messages"][-1]["content"]
    assert note.endswith(NUMBER_LEVEL_NOTE.rsplit("Escribe", 1)[1].split("{")[0]) or "contando sólo lo que muestran" in note, note
    assert "con lo demás" not in note, note


def test_the_english_of_the_level_note_is_there() -> None:
    data = json.loads((Path(__file__).resolve().parents[1] / "src" / "baxy_mind" / "data" / "harness.en.v1.json")
                      .read_text(encoding="utf-8"))
    english = next((en for es, en in _pairs(data) if es == NUMBER_LEVEL_NOTE), None)
    assert english is not None and english.endswith("telling only what the results show.]")
    assert "NUMBER_LEVEL_NOTE" in json.dumps(data)


def _pairs(data):
    for value in data.values() if isinstance(data, dict) else data:
        if isinstance(value, list) and len(value) == 2 and all(isinstance(v, str) for v in value):
            yield value
        elif isinstance(value, (list, dict)):
            yield from _pairs(value)
