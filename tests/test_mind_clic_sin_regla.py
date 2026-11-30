"""APPB17 (VIVOPC10: «en la calculadora pulsa el 9, menos, 4 e igual» → «Cuatro», the 2.nd click, held «que no nombraste»
3 of 3; held-out: «el botón de cambiar el signo» → «Positivo negativo» held). The click rule of APPB11-APPB11C went out
whole: by form, «4» is no word of «Cuatro», and a control asked for by what it does has none of their words. No click goes
to the App marked «unnamed»: each one is pressed as before APPB11 (the 1.5.6). What the kernel asks itself («Comprar
ahora», a declared consequence: RiskPolicy) is not the mind's."""
import json
import pathlib

from test_mind_final import _call, _mind

PRESSED = json.dumps({"status": "completed", "verification": "postread", "observed": {"surfaceChanged": True}})


def _with_tools(tmp_path: pathlib.Path, replies: list):
    mind, server = _mind(tmp_path, replies)
    click = {"type": "object", "properties": {"label": {"type": "string"}, "consequence": {"type": ["string", "null"]}}}
    # The click's schema first: the same tool as the bench's, in another order of its keys.
    mind.tools = [dict(type="function", function=dict(parameters=click, description="Click a control.",
                                                      name="input_visible_click"))]
    return mind, server


def _click(label: str) -> dict:
    return _call("input_visible_click", {"label": label, "consequence": None})


def _chain(tmp_path: pathlib.Path, said: str, labels: list[str]) -> list[dict]:
    mind, _ = _with_tools(tmp_path, [_click(label) for label in labels])
    steps = [mind.decide(1, said)]
    for _ in labels[1:]:
        steps.append(mind.continue_turn(1, PRESSED))
    return steps


def test_a_chain_of_clicks_they_asked_for_goes_with_no_mark(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, labels in (("en la calculadora pulsa el 9, menos, 4 e igual", ["Nueve", "Menos", "Cuatro", "Es igual a"]),
                         ("a ver, ocho, el botón de cambiar el signo, más dos", ["Ocho", "Positivo negativo", "Más", "Dos"]),
                         ("press 9, minus, 4, equals", ["Nine", "Minus", "Four", "Equals"])):
        steps = _chain(tmp_path, said, labels)
        assert [s["arguments"]["label"] for s in steps] == labels, said
        assert not any(s.get("unnamed") for s in steps), said


def test_a_click_after_another_on_a_label_nobody_said_goes_with_no_mark(tmp_path: pathlib.Path, monkeypatch) -> None:
    # VIVOPC7 E2's «Regalar» after the edition: pressed as in the 1.5.6, with no card of the mind's; its dialog is what
    # opens (a purchase in it asks the kernel's «sí»).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    steps = _chain(tmp_path, "en la tienda de Epic busca Vientos de Arena",
                   ["Vientos de Arena Deluxe Edition", "Regalar"])
    assert steps[-1]["arguments"]["label"] == "Regalar" and "unnamed" not in steps[-1]
