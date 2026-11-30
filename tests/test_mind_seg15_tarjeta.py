"""SEG15 (VIVS4 q633, q634, q637 y los toques de Paint): lo que el modelo recibe tras pulsar con la tarjeta un botón del cuadro
que espera. Tras un «sí» que no nombra el botón (GUA10), la mente aparta el «sí» del modelo y su resultado dice «el sí no
fue a una pregunta que nombrara…», no «espera el sí»; el toque de la tarjeta que venía después no sabía a qué llamada
respondía, y la nota de lo que fue del cuadro (DIALOG_PRESSED_NOTE) no salía aunque el recibo lo traía: «Ya cerraste la
ventana» con la ventana abierta (q633), «La ventana sigue abierta» con la ventana cerrada (q634). Y tras un «Sí» que trajo
otro cuadro, la nota decía sólo que el primero se fue (q637: «Guardé los cambios y cerré la ventana» con el segundo
esperando). Por la forma de los resultados que da la App, nunca por las palabras de nadie.
"""
import json
from pathlib import Path

from test_mind_final import _call, _mind, _say

DIALOG = {"window": "PruebaVIVS1", "title": "PruebaVIVS1 633", "buttons": ["Sí", "No", "Cancelar", "Cerrar"]}


def _held(label: str) -> str:
    return json.dumps({"status": "needs_confirmation", "next": "nothing ran: ask the person whether to do it; their answer "
                       "goes in confirm_pending (answer yes, no or unclear); calling input_visible_click again before they "
                       "answer is not their answer: it is a new call", "arguments": {"label": label, "consequence": None},
                       "effectStarted": False, "waiting": "input_visible_click waits for the person's yes and has not run"})


def _asked_again(label: str) -> str:
    return json.dumps({"status": "needs_confirmation", "operation": "input.visible.click",
                       "arguments": {"label": label, "consequence": None},
                       "next": "nothing ran and it still waits: ask the person again, in one short sentence they can "
                       "answer by voice, whether to do exactly this call (never ask them to click, press or type); "
                       "something else they want is a new call"})


def _waiting(name: str, title: str, buttons: list[str], **pressed) -> str:
    observed = {"version": 2, "name": name, "kind": "Button", "effectObserved": True, **pressed,
                "dialogWaiting": {"window": "PruebaVIVS1", "title": title, "buttons": buttons, "windowOpen": True}}
    return json.dumps({"status": "completed", "verification": "readback", "observed": observed}, ensure_ascii=False)


def _pressed(name: str, open_: bool) -> str:
    return json.dumps({"status": "completed", "verification": "readback", "observed": {
        "version": 2, "name": name, "kind": "Button", "absentOrDisabled": True, "effectObserved": True,
        "dialogClosed": True, "owner": "PruebaVIVS1", "ownerOpen": open_}}, ensure_ascii=False)


def _last_result(mind) -> str:
    return str([m for m in mind.conversation if m.get("role") == "tool"][-1]["content"])


def _set_aside_then_card(tmp_path: Path, label: str, receipt: str):
    """«pulsa el botón Cerrar» → tarjeta → cuadro; «<label>» retenido; «sí» apartado (GUA10: no nombra el botón, y el «sí»
    del modelo pasa a «unclear»); tarjeta: se pulsa, con ``receipt``."""
    mind, _ = _mind(tmp_path, [
        _call("input_visible_click", {"label": "Cerrar", "consequence": None}), _say("¿Quieres cerrar la ventana?"),
        _say("¿Quieres guardar los cambios?"),
        _call("input_visible_click", {"label": label, "consequence": None}), _say("¿Lo pulso?"),
        _call("confirm_pending", {"answer": "yes"}), _call("confirm_pending", {"answer": "yes"}), _say(f"¿Pulso «{label}»?"),
        _say("Hecho.")])
    mind.decide(1, "pulsa el botón Cerrar de la ventana PruebaVIVS1")
    mind.continue_turn(2, _held("Cerrar"), final=True)
    mind.confirm(3, True, "Sí")
    mind.continue_turn(4, _waiting("Cerrar", "PruebaVIVS1 633", DIALOG["buttons"], dialogOpened=True))
    mind.decide(5, label.lower(), dialog=DIALOG)
    mind.continue_turn(6, _held(label), final=True)
    pending = {"operation": "input.visible.click", "arguments": {"label": label, "consequence": None}}
    step = mind.decide(7, "sí", pending, dialog=DIALOG)
    assert step["arguments"] == {"answer": "unclear"}, "their «sí» did not name the button: set aside"
    mind.continue_turn(8, _asked_again(label))
    mind.confirm(9, True, "Sí")
    mind.continue_turn(10, receipt)
    return mind


def test_a_card_press_after_a_set_aside_yes_says_the_dialog_went_and_the_window_is_open(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    told = _last_result(_set_aside_then_card(tmp_path, "Cancelar", _pressed("Cancelar", True)))
    assert "confirm_pending (input_visible_click) → completado" in told
    assert "se pulsó «Cancelar»; el cuadro ya no está; la ventana de owner sigue abierta." in told


def test_a_card_press_after_a_set_aside_yes_says_the_window_closed(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    told = _last_result(_set_aside_then_card(tmp_path, "No", _pressed("No", False)))
    assert "se pulsó «No»; el cuadro ya no está; la ventana de owner ya no está abierta." in told
    assert "sigue abierto" not in told


def test_a_press_that_brought_another_dialog_says_so_with_its_buttons(tmp_path: Path, monkeypatch) -> None:
    # q637: «Sí» to the first dialog, and the window shows a second one (hoja 2). The note says the pressed one went and
    # the other waits, with its buttons; the turn's calls end there (the application asked the person).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    receipt = _waiting("Sí", "PruebaVIVS1 (hoja 2)", ["Sí", "No", "Cancelar"],
                       dialogClosed=True, owner="PruebaVIVS1", ownerOpen=True)
    told = _last_result(_set_aside_then_card(tmp_path, "Sí", receipt))
    assert "se pulsó «Sí»; el cuadro ya no está; la ventana de owner sigue abierta." in told
    assert "la ventana de dialogWaiting.window sigue abierta con su propio cuadro esperando respuesta. Botones: «Sí», «No», «Cancelar»" in told
    assert "Este turno no admite más herramientas" in told
