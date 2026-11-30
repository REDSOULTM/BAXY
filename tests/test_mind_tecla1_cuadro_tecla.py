"""TECLA1 (sobre SEG3): el cuadro «¿Guardar?» que una ventana saca tras una TECLA de BAXY (Ctrl+W, o Intro sobre su botón
Cerrar) llega en el recibo de la tecla con el mismo dialogWaiting que el del clic (WithProvokedDialogAsync, vía
IViewedFields). Como tras el clic (SEG3) y tras el cierre (GUA9), la aplicación le preguntó a la persona: las llamadas
del turno acaban con ese resultado y el modelo lee la misma nota del cuadro. Por la forma del recibo, nunca por las
palabras de nadie; un texto escrito (input.text.type) no lo trae y sigue igual.
"""
import json
from pathlib import Path

import pytest

from baxy_mind.close_dialog import closed_dialog, prompted
from test_mind_final import _call, _mind, _say

WAITING = {"window": "Sin título - Bloc de notas", "title": "Bloc de notas",
           "text": "¿Quieres guardar los cambios de Sin título?", "buttons": ["Sí", "No", "Cancelar"], "windowOpen": True}


def _pressed(**more) -> str:
    return json.dumps({"status": "completed", "verification": "readback", "observed": {
        "version": 1, "ok": True, "action": "key", "key": "ctrl_w", "windowChanged": True, **more}}, ensure_ascii=False)


def _tools(mind) -> list[str]:
    return [str(m.get("content")) for m in mind.conversation if m.get("role") == "tool"]


def test_a_key_its_window_answered_with_a_waiting_dialog_is_one_the_application_asked() -> None:
    assert prompted("input.key.press", _pressed(dialogWaiting=WAITING)) is True
    assert prompted("input_key_press", _pressed(dialogWaiting=WAITING)) is True


@pytest.mark.parametrize("observation", [
    _pressed(),
    _pressed(dialogWaiting={**WAITING, "windowOpen": False}),
    _pressed(dialogWaiting="sí"),
])
def test_any_other_key_is_not(observation: str) -> None:
    assert prompted("input.key.press", observation) is False


def test_a_keys_waiting_dialog_is_told_as_a_clicks() -> None:
    waiting = closed_dialog("input_key_press", _pressed(dialogWaiting=WAITING))
    assert waiting is not None and waiting.window == "Sin título - Bloc de notas" and waiting.app == ""
    assert waiting.buttons == ("Sí", "No", "Cancelar")
    assert closed_dialog("input.key.press", _pressed()) is None


def test_the_turns_calls_end_with_the_key_whose_window_asks(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call("input_key_press", {"key": "ctrl_w"}),
                               _say("La ventana sigue abierta: pregunta si guardas los cambios.")])
    mind.decide(1, "cierra la pestaña del Bloc de notas con control W")
    step = mind.continue_turn(2, _pressed(dialogWaiting=WAITING))
    assert step["kind"] == "conversation" and "no admite más herramientas" in _tools(mind)[-1]
    assert "la ventana de dialogWaiting.window sigue abierta con su propio cuadro esperando respuesta" in _tools(mind)[-1]


def test_a_key_with_no_dialog_waiting_leaves_the_turns_tools_open(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call("input_key_press", {"key": "ctrl_w"}), _say("Listo.")])
    mind.decide(1, "cierra la pestaña del Bloc de notas con control W")
    mind.continue_turn(2, _pressed())
    assert "no admite más herramientas" not in _tools(mind)[-1]
    assert "sigue abierta con su propio cuadro" not in _tools(mind)[-1]
