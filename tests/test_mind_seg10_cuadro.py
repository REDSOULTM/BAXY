"""SEG10 (VIVS3, el cuadro «¿Guardar?» de la ventana de prueba y de Paint): lo que el modelo recibe tras pulsar un botón del
cuadro que espera. El recibo real del clic (el del worker, Click-Result: «name», sin «label») no daba la nota de lo pulsado
(DIALOG_PRESSED_NOTE: 0 de ~25 clics en VIVS3) y el modelo contó «Guardaste los cambios» tras un «No» (s522) y «cerraste la
ventana» tras «Cancelar» (s509b). La nota sale también con el «name» del botón pulsado. Por la forma del recibo, nunca por
las palabras de nadie.
"""
import json
from pathlib import Path

from baxy_mind.close_dialog import pressed_dialog
from test_mind_final import _call, _mind, _say


def _pressed(name: str, open_: bool) -> str:
    return json.dumps({"status": "completed", "verification": "readback", "observed": {
        "version": 2, "name": name, "kind": "Button", "absentOrDisabled": True, "selected": False, "toggled": False,
        "surfaceChanged": False, "dialogClosed": True, "owner": "PruebaVIVS1", "ownerOpen": open_}}, ensure_ascii=False)


def test_a_press_told_by_the_buttons_name_says_what_became_of_the_dialog() -> None:
    assert pressed_dialog("input.visible.click", _pressed("No", False)) == ("No", "PruebaVIVS1", False)
    assert pressed_dialog("input.visible.click", _pressed("Cancelar", True)) == ("Cancelar", "PruebaVIVS1", True)


def test_the_pressed_note_comes_with_the_receipt_the_worker_writes(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call("input_visible_click", {"label": "No", "consequence": None}), _say("Hecho.")])
    mind.decide(1, "pulsa No en el cuadro de PruebaVIVS1")
    mind.continue_turn(2, _pressed("No", False))
    results = [str(m.get("content")) for m in mind.conversation if m.get("role") == "tool"]
    assert "se pulsó «No»; el cuadro ya no está; la ventana de owner ya no está abierta." in results[-1]
