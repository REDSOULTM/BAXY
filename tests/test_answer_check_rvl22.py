"""RVL22 B1 (revisión de lectura de cand-158): with vyt2c, a level read ± any number of the request backed the level an
answer told when no level call ran in the turn, so an answer that says it changed the level with no call that changes
it («súbelo 20» → «Ya está, el volumen quedó en 55.» with only 35 read) passed the reviewer with no finding. The base
found it as «number» and the mind asked for another round. A level the person's number moves is no reading: these
answers are found again."""
import json

from baxy_mind.answer_check import check


def _receipt(op: str, observation: dict) -> dict:
    return {"op": op, "tool": op.replace(".", "_"), "arguments": {}, "observation": json.dumps(observation),
            "outcome": "completed", "completed": True, "read": True}


VOLUME = _receipt("audio.status", {"status": "completed", "observed": {"volume": 35, "muted": False}})
BRIGHTNESS = _receipt("display.brightness.get", {"status": "completed", "observed": {"brightness": 40}})


def test_a_level_told_as_changed_with_only_a_read_in_the_turn_is_found() -> None:
    for answer, request, receipts in (
            ("Ya está, el volumen quedó en 55.", "súbelo 20", [VOLUME]),
            ("Listo, el volumen está ahora en 15.", "bájale 20", [VOLUME]),
            ("El volumen ya está en 55.", "sube 20 el volumen", [VOLUME]),
            ("Listo, el brillo quedó en 60.", "sube el brillo 20", [BRIGHTNESS]),
            ("El volumen quedó en 37.", "súbelo 2 y pon 30 segundos", [VOLUME])):
        rules = [f["rule"] for f in check(answer, request, receipts, [])]
        assert "number" in rules, (request, answer, rules)


def test_the_level_read_is_still_backed() -> None:
    assert not [f for f in check("El volumen está en 35.", "a cuánto está el volumen", [VOLUME], [])
                if f["rule"] == "number"]
