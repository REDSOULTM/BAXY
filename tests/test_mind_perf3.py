"""PERF3 (RVS15's reading of PERF2): the clock line while a start stands in for the person's profile. A-b: it named the call
with the profile as shown («con Completo»); the value the schema takes is «completo», and the App gives the call as written
(WireNames.Call). A-e (RVS13 A3): the line went in each turn's clock and stayed in the history, +82 tokens a turn; it is
said while no clock still in the conversation says it.
"""
import pathlib

from test_mind_final import _mind
from test_mind_vram4b import OPEN

CALL = 'baxy_settings_set {"setting":"tool_profile","value":"completo"}'
STOOD_IN = {"profile": "Esencial", "factory": "Completo", "freeMb": 3292, "needMb": 3704, "chosen": True, "call": CALL}


def test_the_line_names_the_call_as_the_app_wrote_it(tmp_path: pathlib.Path) -> None:
    mind, _ = _mind(tmp_path, [])
    mind.configure({"capabilities": [OPEN], "cardProfile": STOOD_IN})
    line = mind._clock()
    assert f"si no se llama otra vez a {CALL} o se elige en Ajustes → Herramientas" in line
    assert "con Completo" not in line


def test_the_line_goes_while_a_clock_in_the_conversation_says_it(tmp_path: pathlib.Path) -> None:
    mind, _ = _mind(tmp_path, [])
    mind.configure({"capabilities": [OPEN], "cardProfile": STOOD_IN})
    first = mind._clock()
    assert "perfil de herramientas que corre en este arranque" in first
    clock = {"role": "user", "content": ""}
    mind.conversation.append(clock)
    assert mind._clock() == first, "the turn's own clock, blanked and built again after the trim, keeps it"
    clock["content"] = first
    later = mind._clock()
    assert "perfil de herramientas" not in later and later.endswith("]")
    mind.conversation.clear()  # the trim took the turn that said it
    assert mind._clock() == first
