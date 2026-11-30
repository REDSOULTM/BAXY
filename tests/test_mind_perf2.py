"""PERF2 (RVS13's reading of PERF1): the clock line while a start stands in for the person's profile says what is true. B2:
«nada más se intenta si no se llama otra vez a baxy_settings_set» was false (each start tries it, and Settings → Tools; the
system text says so), and with a Personalizado («again»: false) it named a call that cannot put it back. A4: the person
chose in Settings the profile that runs, nothing was relaunched, and the line stayed.
"""
import pathlib

from baxy_mind import early
from baxy_mind.mind import CARD_PROFILE_CHOSEN_NOW
from test_mind_final import _mind
from test_mind_vram4b import OPEN

STOOD_IN = {"profile": "Esencial", "factory": "Completo", "freeMb": 3292, "needMb": 3704, "chosen": True,
            "call": 'baxy_settings_set {"setting":"tool_profile","value":"completo"}'}


def test_the_line_says_what_tries_again_as_the_system_text_does(tmp_path: pathlib.Path) -> None:
    mind, _ = _mind(tmp_path, [])
    mind.configure({"capabilities": [OPEN], "cardProfile": STOOD_IN})
    line = mind._clock()
    assert "nada más se intenta" not in line
    assert "este arranque ya lo intentó, pero no cupo en la tarjeta gráfica" in line
    assert 'se llama otra vez a baxy_settings_set {"setting":"tool_profile","value":"completo"}' in line
    assert "Ajustes → Herramientas" in line and "cada arranque nuevo del modelo lo vuelve a intentar" in line
    assert "Ajustes → Herramientas" in CARD_PROFILE_CHOSEN_NOW


def test_a_personalizado_names_no_call(tmp_path: pathlib.Path) -> None:
    mind, _ = _mind(tmp_path, [])
    mind.configure({"capabilities": [OPEN], "cardProfile": {**STOOD_IN, "factory": "Personalizado", "again": False,
                                                              "call": None}})
    line = mind._clock()
    assert "la persona eligió Personalizado" in line
    assert "baxy_settings_set" not in line and "nada más se intenta" not in line
    assert "Ajustes → Herramientas" in line and "cada arranque" in line


def test_a_stand_in_over_leaves_the_line_of_before(tmp_path: pathlib.Path) -> None:
    plain, _ = _mind(tmp_path / "plain", [])
    plain.configure({"capabilities": [OPEN]})
    mind, _ = _mind(tmp_path / "card", [])
    mind.configure({"capabilities": [OPEN], "cardProfile": STOOD_IN})
    assert "perfil de herramientas" in mind._clock()
    for key, value in early.told({"type": "turn.decide", "text": "hola"}).items():
        setattr(mind, key, value)
    assert "perfil de herramientas" in mind._clock(), "a turn that says nothing of it keeps it"
    for key, value in early.told({"type": "turn.decide", "text": "hola", "standInOver": True}).items():
        setattr(mind, key, value)
    assert mind._clock() == plain._clock()
