"""SEG12 (RVS6 A-3) — ««Cancelar» cancels the close» sólo del cuadro que ese cierre trajo.

La nota de SEG9 (NOT_NAMED_YES_CANCEL) recordaba la ventana y el Cancelar del último cierre que paró en su cuadro, y no
se borraba: ni al pulsarse un botón de ese cuadro, ni cuando la App decía al empezar un turno que ya no esperaba ninguno.
Otro cuadro posterior de la misma ventana, que no viene de un cierre, con un botón de ese nombre, recibía «cancels the
close» sin cierre que cancelar. Y comparaba por el título de la ventana, no por el cuadro: un cuadro con otros botones en
la misma ventana también. Los mensajes son los de la cadena real de la App (tests/data/dialog_chain.v1.json), con un
modelo de guion."""
import json
from pathlib import Path

from baxy_mind.mind import Mind
from test_mind_final import _call, _mind, _say
from test_mind_gua9_cadena import CHAIN, _close_with_cancel, _ran_yes

TOLD = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.decide" and m.get("dialog"))
HELD = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue" and "needs_confirmation" in m["observation"])
CANCEL = next(m for m in CHAIN["normal_direct"] if m.get("pendingConfirmation"))
PRESSED = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue" and "dialogClosed" in m["observation"])
HOLD_AND_ASK = [_call("input_visible_click", {"label": "Cancelar", "consequence": None}), _say("¿Lo cancelas?")]
SET_ASIDE = [_call("confirm_pending", {"answer": "yes"}), _call("confirm_pending", {"answer": "yes"}),
             _say("¿Pulso «Cancelar»?")]


def _set_aside(mind: Mind, n: int, dialog: dict) -> str:
    """«cancela» with ``dialog`` waiting: the model holds «Cancelar», asks «¿Lo cancelas?», and their «sí» is set aside;
    what the model then reads."""
    mind.decide(n, "cancela", dialog=dialog)
    mind.continue_turn(n + 1, HELD["observation"], final=True)
    step = mind.decide(n + 2, "sí", CANCEL["pendingConfirmation"], dialog=dialog)
    assert not _ran_yes(step) and step["arguments"] == {"answer": "unclear"}
    mind.continue_turn(n + 3, HELD["observation"])
    seen = str([m for m in mind.conversation if m.get("role") == "tool"][-1]["content"])
    assert "not_their_yes" in seen
    return seen


def _closed(tmp_path: Path, model: list) -> Mind:
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar."), *model])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, _close_with_cancel())
    return mind


def test_the_closes_cancel_is_still_told_of_its_own_dialog(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _closed(tmp_path, [*HOLD_AND_ASK, *SET_ASIDE])
    assert "«Cancelar» cancels the close" in _set_aside(mind, 3, TOLD["dialog"])


def test_once_its_dialog_was_answered_by_a_press_a_later_dialog_is_not_the_closes(tmp_path: Path, monkeypatch) -> None:
    # «cancela» → «¿Pulso «Cancelar»?» → «sí»: pressed, and the dialog went (dialogClosed). Later the same window shows a
    # dialog with the same buttons (one a click brought): no close waits behind it.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _closed(tmp_path, [_call("input_visible_click", {"label": "Cancelar", "consequence": None}),
                              _say("¿Pulso «Cancelar»?"), _call("confirm_pending", {"answer": "yes"}), _say("Cancelado."),
                              *HOLD_AND_ASK, *SET_ASIDE])
    mind.decide(3, "cancela", dialog=TOLD["dialog"])
    mind.continue_turn(4, HELD["observation"], final=True)
    assert _ran_yes(mind.decide(5, "sí", CANCEL["pendingConfirmation"], dialog=TOLD["dialog"]))
    mind.continue_turn(6, PRESSED["observation"])
    assert "cancels the close" not in _set_aside(mind, 7, TOLD["dialog"])


def test_once_the_app_said_no_dialog_waits_a_later_dialog_is_not_the_closes(tmp_path: Path, monkeypatch) -> None:
    # The person answered the dialog by hand: the next turn's start says none waits. A later one is another.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _closed(tmp_path, [_say("De nada."), *HOLD_AND_ASK, *SET_ASIDE])
    mind.decide(3, "gracias", dialog=None)
    assert "cancels the close" not in _set_aside(mind, 4, TOLD["dialog"])


def test_another_dialog_of_the_same_window_is_not_the_closes(tmp_path: Path, monkeypatch) -> None:
    # Compared by the dialog (its buttons), not by its window's title.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    other = dict(TOLD["dialog"], buttons=["Reintentar", "Cancelar"])
    mind = _closed(tmp_path, [*HOLD_AND_ASK, *SET_ASIDE])
    assert "cancels the close" not in _set_aside(mind, 3, other)


def test_the_chain_still_has_the_press_that_answered_the_dialog() -> None:
    assert json.loads(PRESSED["observation"])["observed"]["dialogClosed"] is True
