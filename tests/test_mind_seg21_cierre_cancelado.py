"""SEG21 (VIVO15 q614, 7 de 11) — tras «cancela» y el clic en el Cancelar del cuadro que dejó el cierre, el resultado dice
que ese cierre quedó cancelado.

En vivo, con Paint abierto y el cuadro ido, BAXY dijo «Paint ya se cerró» / «Ya cerraste Paint» tras el «sí» al clic en
«Cancelar»: la nota del destino del cuadro (GUA6) llegaba bien («se pulsó «Cancelar»; el cuadro ya no está; «X» sigue
abierto») y el 4B la leía como el cierre hecho (reenviada en banco sin nota, o sin el destino, igual). El dato lo da la
forma: el botón pulsado es el Cancelar que el resultado de ese cierre nombró (dialog.cancel) del cuadro de esa misma
ventana, y la ventana sigue abierta (ownerOpen). Los mensajes son los de la cadena real de la App
(tests/data/dialog_chain.v1.json), con un modelo de guion; el «sí» es el toque de la tarjeta (Mind.confirm)."""
import json
from pathlib import Path

import pytest

from test_mind_final import _call, _mind, _say
from test_mind_gua9_cadena import CHAIN, _close_with_cancel

TOLD = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.decide" and m.get("dialog"))
HELD = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue" and "needs_confirmation" in m["observation"])
PRESSED = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue" and "dialogClosed" in m["observation"])
CANCELLED = "el cierre de la ventana de owner quedó cancelado; esa ventana sigue abierta"
# SEG24 (VIVO17, 3 of 11 «Cancelado, el cuadro sigue abierto» with the dialog gone): the earlier result of that
# conversation still reads «… sigue abierto con su propio cuadro esperando respuesta»; the dialog's fate goes apart,
# named as the one that result gave as waiting.
GONE = "El cuadro, que el resultado anterior daba esperando respuesta, ya no está."


def _pressed(observed: dict) -> str:
    shown = json.loads(PRESSED["observation"])
    shown["observed"].update(observed)
    return json.dumps(shown, ensure_ascii=False)


def _after_press(tmp_path: Path, label: str, observation: str, close: str | None = None) -> str:
    """«cierra Word» stops at its dialog; «<label>» is held for the «sí», the card's «Sí» presses it; what the model
    then reads."""
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar."),
                               _call("input_visible_click", {"label": label, "consequence": None}),
                               _say(f"¿Pulso «{label}»?"), _say("Hecho.")])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, close or _close_with_cancel())
    mind.decide(3, "cancela", dialog=TOLD["dialog"])
    mind.continue_turn(4, HELD["observation"], final=True)
    mind.confirm(5, True, "Sí")
    mind.continue_turn(6, observation)
    return str([m for m in mind.conversation if m.get("role") == "tool"][-1]["content"])


def test_the_closes_cancel_pressed_with_the_window_open_says_the_close_was_cancelled(tmp_path: Path,
                                                                                     monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    seen = _after_press(tmp_path, "Cancelar", PRESSED["observation"])
    assert CANCELLED in seen
    assert GONE in seen
    assert seen.count("abiert") == 1


@pytest.mark.parametrize("label, observed, close", [
    # Another button of that dialog, its window still read open (an application slow to exit): only what was pressed.
    ("No guardar", {"label": "No guardar"}, None),
    # Its Cancel, and the window was not read open: no close to call cancelled.
    ("Cancelar", {"ownerOpen": False}, None),
    # RVS16 A-5: the same label in the dialog of another window: not the close this result named.
    ("Cancelar", {"owner": "Otra - Word"}, None),
    # RVS16 A-2: another dialog its window shows now (dialogWaiting beside dialogClosed): the close is not over.
    ("Cancelar", {"dialogWaiting": {"window": "Carta - Word", "title": "Guardar como", "buttons": ["Guardar", "Cancelar"],
                                    "windowOpen": True}}, None),
    # The close's result named no Cancel of its dialog: nothing to compare the press with.
    ("Cancelar", {}, next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue")["observation"]),
])
def test_any_other_press_is_told_as_before(tmp_path: Path, monkeypatch, label: str, observed: dict,
                                           close: str | None) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    seen = _after_press(tmp_path, label, _pressed(observed), close)
    assert "quedó cancelado" not in seen
    assert f"se pulsó «{label}»; el cuadro ya no está" in seen


def test_in_english_the_note_of_the_cancelled_close_is_english() -> None:
    # RVS16 B-1: the note was not in the es/en table, so in an English conversation the 4B read it in Spanish.
    from baxy_mind import harness_language, mind
    harness_language.use("en")
    try:
        note = mind.DIALOG_CANCELLED_NOTE.format(label="Cancel", owner="Letter - Word")
    finally:
        harness_language.use("es")
    assert "the close of the window in owner was cancelled; that window is still open" in note
    assert "The dialog, which the previous result gave as waiting for an answer, is gone." in note
    assert "cierre" not in note and "cuadro" not in note
