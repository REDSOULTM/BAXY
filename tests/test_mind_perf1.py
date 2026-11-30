"""PERF1 (RAIL4's live run, 23-11-2026, 4 GB simulated): in the same conversation, «pon el perfil Completo» again after the
start that stood in Esencial for it was answered «¡Listo, ya tienes el perfil Completo de nuevo!» without a call, 7 of 7.
The start's fact is in the system text, far above; each turn's clock line now says which profile runs and which the person
chose while a start stands in for theirs (the App's «chosen»), and nothing otherwise.
"""
import pathlib

import pytest

from baxy_mind import harness_language
from baxy_mind.mind import CLOCK_MARK
from test_mind_final import _mind
from test_mind_vram4b import OPEN

STOOD_IN = {"profile": "Esencial", "factory": "Completo", "freeMb": 3292, "needMb": 3704, "chosen": True,
            "call": 'baxy_settings_set {"setting":"tool_profile","value":"completo"}'}


def test_while_a_start_stands_in_each_clock_line_says_what_runs(tmp_path: pathlib.Path) -> None:
    mind, _ = _mind(tmp_path, [])
    mind.configure({"capabilities": [OPEN], "cardProfile": STOOD_IN})
    line = mind._clock()
    assert line.startswith(CLOCK_MARK) and line.endswith("]")
    assert ("perfil de herramientas que corre en este arranque: Esencial; la persona eligió Completo y este arranque ya lo "
            "intentó, pero no cupo en la tarjeta gráfica; cada arranque nuevo del modelo lo vuelve a intentar, y en este arranque nada más "
            "lo intenta si no se llama otra vez a baxy_settings_set {\"setting\":\"tool_profile\",\"value\":\"completo\"} o se elige en "
            "Ajustes → Herramientas]") in line


@pytest.mark.parametrize("card", [None, {"profile": "Esencial", "factory": "Completo", "freeMb": 3292, "needMb": 3704},
                                  {"profile": "Esencial", "factory": "Completo", "chosen": True}])
def test_otherwise_the_clock_line_is_the_one_of_before(tmp_path: pathlib.Path, card) -> None:
    # BAXY's own choice for the card (no «chosen») or a fact the App did not say whole: the line as it was.
    plain, _ = _mind(tmp_path / "plain", [])
    plain.configure({"capabilities": [OPEN]})
    mind, _ = _mind(tmp_path / "card", [])
    mind.configure({"capabilities": [OPEN], "cardProfile": card})
    assert mind._clock() == plain._clock()
    assert "perfil de herramientas" not in mind._clock()


def test_the_line_is_english_in_english(tmp_path: pathlib.Path) -> None:
    mind, _ = _mind(tmp_path, [])
    try:
        mind.configure({"capabilities": [OPEN], "cardProfile": {**STOOD_IN, "profile": "Essential", "factory": "Complete"},
                        "lang": "en"})
        line = mind._clock()
        assert ("tool profile running at this start: Essential; the person chose Complete and this start already tried it, "
                "but it did not fit in the graphics card; each new start of the model tries it again, and at this start nothing more tries "
                "it unless baxy_settings_set {\"setting\":\"tool_profile\",\"value\":\"completo\"} is called again or it is chosen in "
                "Settings → Tools]") in line
        assert "perfil" not in line
    finally:
        harness_language.use(harness_language.SPANISH)
