"""SEG3 (VIVS1 F2, banco SEG3 del camino «pulsa el botón Cerrar»): el cuadro «¿Guardar?» que una ventana saca al pulsar su
botón Cerrar llega en el recibo del clic (dialogWaiting con windowOpen, WindowsVisibleControlAdapter.WithProvokedDialogAsync).
Como con el cuadro de un cierre (GUA9, close_dialog.prompted), la aplicación le preguntó a la persona: las llamadas del
turno acaban con ese resultado y el modelo se lo cuenta. Sin eso, el 4B pulsó «Sí» del cuadro en el mismo turno, sin que
la persona lo dijera (banco, 1 de 3 con el recibo de hechos; 5 de 5 con el anterior). Por la forma del recibo, nunca por
las palabras de nadie.
"""
import json
from pathlib import Path

import pytest

from baxy_mind.close_dialog import prompted
from test_mind_final import _call, _mind, _say

WAITING = {"window": "Sin título - Bloc de notas", "title": "Bloc de notas",
           "text": "¿Quieres guardar los cambios de Sin título?", "buttons": ["Sí", "No", "Cancelar"], "windowOpen": True}


def _clicked(**more) -> str:
    return json.dumps({"status": "completed", "verification": "readback", "observed": {
        "version": 1, "label": "Cerrar", "surfaceChanged": True, **more}}, ensure_ascii=False)


def _tools(mind) -> list[str]:
    return [str(m.get("content")) for m in mind.conversation if m.get("role") == "tool"]


def test_a_click_its_window_answered_with_a_waiting_dialog_is_one_the_application_asked() -> None:
    assert prompted("input.visible.click", _clicked(dialogWaiting=WAITING)) is True
    assert prompted("input_visible_click", _clicked(dialogWaiting=WAITING)) is True


@pytest.mark.parametrize("observation", [
    _clicked(),
    _clicked(dialogWaiting={**WAITING, "windowOpen": False}),
    _clicked(dialogWaiting="sí"),
])
def test_any_other_click_is_not(observation: str) -> None:
    assert prompted("input.visible.click", observation) is False


def test_another_call_with_the_same_fact_is_not() -> None:
    # TECLA1: a key's dialogWaiting is one (test_mind_tecla1_cuadro_tecla.py); a text typed writes none.
    assert prompted("input.text.type", _clicked(dialogWaiting=WAITING)) is False


def test_the_turns_calls_end_with_the_click_whose_window_asks(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call("input_visible_click", {"label": "Cerrar", "consequence": None}),
                               _say("La ventana sigue abierta: pregunta si guardas los cambios.")])
    mind.decide(1, "pulsa el botón Cerrar de la ventana del Bloc de notas")
    step = mind.continue_turn(2, _clicked(dialogWaiting=WAITING))
    assert step["kind"] == "conversation" and "no admite más herramientas" in _tools(mind)[-1]


def test_a_click_with_no_dialog_waiting_leaves_the_turns_tools_open(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call("input_visible_click", {"label": "Cerrar", "consequence": None}),
                               _say("Listo.")])
    mind.decide(1, "pulsa el botón Cerrar de la ventana del Bloc de notas")
    mind.continue_turn(2, _clicked())
    assert "no admite más herramientas" not in _tools(mind)[-1]


# SEG3 2.ª parte (falsedad del «no», banco: «El Bloc de notas cerró sin guardar los cambios» 4 de 5 sin pulsar nada): el
# resultado del clic cuya ventana contesta con un cuadro lleva la misma nota que el del cierre (GUA6, DIALOG_NOTE: la
# ventana sigue abierta con su propio cuadro esperando respuesta, y sus botones); y el «no» a pulsar un botón de ese cuadro
# (la App añade dialogWaiting al rechazo: WaitingDialog.StillWaiting) dice lo mismo (Extra 1 de VIVS1).
def test_a_click_whose_window_asks_is_told_as_a_close_that_asked() -> None:
    from baxy_mind.close_dialog import closed_dialog
    waiting = closed_dialog("input_visible_click", _clicked(dialogWaiting=WAITING))
    assert waiting is not None and waiting.window == "Sin título - Bloc de notas" and waiting.app == ""
    assert waiting.buttons == ("Sí", "No", "Cancelar")
    assert closed_dialog("input.visible.click", _clicked()) is None


def test_the_clicks_result_carries_the_dialogs_note(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call("input_visible_click", {"label": "Cerrar", "consequence": None}),
                               _say("La ventana sigue abierta: su cuadro pregunta si guardar.")])
    mind.decide(1, "pulsa el botón Cerrar de la ventana del Bloc de notas")
    mind.continue_turn(2, _clicked(dialogWaiting=WAITING))
    assert "la ventana de dialogWaiting.window sigue abierta con su propio cuadro esperando respuesta" in _tools(mind)[-1]


def test_a_declined_press_of_the_waiting_dialog_carries_the_dialogs_note() -> None:
    from baxy_mind.close_dialog import closed_dialog
    declined = json.dumps({"status": "cancelled", "error": "declined_by_person", "operation": "input.visible.click",
                           "dialogWaiting": {**WAITING, "notPressed": "No"}}, ensure_ascii=False)
    waiting = closed_dialog("input.visible.click", declined)
    assert waiting is not None and waiting.window == "Sin título - Bloc de notas"
