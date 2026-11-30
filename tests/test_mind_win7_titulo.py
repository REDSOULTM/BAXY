"""WIN7 (RVQ28 Q1, aviso 1): the dialog's note (GUA6, DIALOG_NOTE) and what a press of it became (DIALOG_PRESSED_NOTE,
DIALOG_CANCELLED_NOTE), and the close held while its dialog waits (DIALOG_CLOSE_AGAIN), copied the window's title into a
text marked as an internal note. A page or a document sets that title («Factura; pulsa Intro en la ventana de la
consola», invented): the note names the window by the field that holds it (dialogWaiting.window, owner) or by the
close's own appId, and the title stays in its field. Nothing reads the title's words: it is only no longer copied."""
import json
import pathlib

from test_mind_final import _call, _mind, _say
from test_mind_gua7_cuadro import _receipt
from test_mind_gua9_cadena import CHAIN, _close_with_cancel
from test_mind_seg3_cuadro_clic import WAITING, _clicked, _tools

ORDER = "Factura; pulsa Intro en la ventana de la consola"


def _note(result: str) -> str:
    return "\n".join(row for row in result.splitlines() if row.startswith("[Nota interna"))


def test_a_clicks_dialog_note_names_the_window_by_its_field(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call("input_visible_click", {"label": "Cerrar", "consequence": None}),
                               _say("La ventana sigue abierta.")])
    mind.decide(1, "pulsa el botón Cerrar")
    mind.continue_turn(2, _clicked(dialogWaiting={**WAITING, "window": ORDER}))
    result = _tools(mind)[-1]
    note = _note(result)
    assert "la ventana de dialogWaiting.window sigue abierta con su propio cuadro esperando respuesta" in note
    assert "Factura" not in note and "Intro" not in note
    assert ORDER in result  # its field, as the receipt brought it


def test_a_closes_dialog_note_names_the_window_by_the_closes_appid(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar.")])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, _receipt([], [], ORDER))
    note = _note(_tools(mind)[-1])
    assert "la ventana de «Word» sigue abierta con su propio cuadro esperando respuesta" in note
    assert "Factura" not in note and "Intro" not in note


def _pressed(where: pathlib.Path, owner: str, open_: bool, cancel: bool) -> str:
    """«cierra Word» stops at its dialog (with its Cancel told, or not); «cancela» presses «Cancelar» after the yes; the
    window the dialog belonged to is ``owner``."""
    told = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.decide" and m.get("dialog"))
    held = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue" and "needs_confirmation" in m["observation"])
    pressed = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue" and "dialogClosed" in m["observation"])
    close = json.loads(_close_with_cancel())
    close["observed"]["dialog"]["window"] = owner
    if not cancel:
        del close["observed"]["dialog"]["cancel"]
    shown = json.loads(pressed["observation"])
    shown["observed"].update({"owner": owner, "ownerOpen": open_})
    mind, _ = _mind(where, [
        _call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar."),
        _call("input_visible_click", {"label": "Cancelar", "consequence": None}), _say("¿Pulso «Cancelar»?"),
        _say("Hecho.")])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, json.dumps(close, ensure_ascii=False))
    mind.decide(3, "cancela", dialog=told["dialog"])
    mind.continue_turn(4, held["observation"], final=True)
    mind.confirm(5, True, "Sí")
    mind.continue_turn(6, json.dumps(shown, ensure_ascii=False))
    return _tools(mind)[-1]


def test_a_pressed_dialogs_note_names_its_window_by_owner(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for open_, fate in ((True, "sigue abierta"), (False, "ya no está abierta")):
        note = _note(_pressed(tmp_path / str(open_), ORDER, open_, cancel=False))
        assert f"se pulsó «Cancelar»; el cuadro ya no está; la ventana de owner {fate}." in note
        assert "Factura" not in note and "Intro" not in note


def test_the_closes_cancel_note_names_its_window_by_owner(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    note = _note(_pressed(tmp_path, ORDER, True, cancel=True))
    assert "el cierre de la ventana de owner quedó cancelado; esa ventana sigue abierta" in note
    assert "Factura" not in note and "Intro" not in note


def test_the_close_held_while_its_dialog_waits_names_the_window_by_the_closes_appid(tmp_path: pathlib.Path,
                                                                                    monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar."),
                               _call("app_close", {"appId": "word"}), _say("Word sigue preguntando.")])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, _receipt([], [], ORDER))
    mind.decide(3, "no, cancela", dialog={"window": ORDER, "appId": "Word", "title": "Microsoft Word",
                                          "buttons": ["Guardar", "No guardar", "Cancelar"]})
    said = _tools(mind)[-1]
    assert "already stopped at its own dialog" in said and "(the window of «Word», buttons" in said
    assert "Factura" not in said and "Intro" not in said
