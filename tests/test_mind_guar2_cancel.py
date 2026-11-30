"""GUAR2 — the receipt of a close that stopped at a dialog says which of its buttons is the Cancel (Windows' contract: the
button whose control id is IDCANCEL, «dialog.cancel») and which ones the kernel holds because pressing them cannot be undone
(«dialog.cannotBeUndone»: RiskPolicy of that very click), and the note says what each does to the close, as data. Measured
(GUAR1): with the Cancel going with no yes, «no lo guardes, ciérralo así» made the 4B press it 9 of 10 (0 in the base) and
close again; telling what Cancel does alone did not move it, telling that «No guardar» goes on with the close and cannot be
undone did (10 of 10). Nothing here reads the person's words: fields of the receipt, compared by form with the buttons it
lists."""
import json
from pathlib import Path

from baxy_mind.close_dialog import closed_dialog
from test_mind_final import _call, _mind, _say
from test_mind_gua7_cuadro import ONE_WINDOW, _note, _receipt, _results

BUTTONS = ["Guardar", "No guardar", "Cancelar"]


def _with(**facts: object) -> str:
    receipt = json.loads(_receipt([], [], "Documento1 - Word", BUTTONS))
    receipt["observed"]["dialog"].update(facts)
    return json.dumps(receipt)


def _note_after(tmp_path: Path, monkeypatch, receipt: str) -> str:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar.")])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, receipt)
    return _note(_results(mind)[-1])


def test_the_close_note_says_what_the_cancel_and_the_discard_do_to_the_close(tmp_path: Path, monkeypatch) -> None:
    note = _note_after(tmp_path, monkeypatch, _with(cancel="Cancelar", cannotBeUndone=["No guardar"]))
    assert "Botones: «Guardar», «No guardar», «Cancelar»" in note
    assert note.endswith("; «No guardar» sigue con el cierre y no se puede deshacer"
                         "; «Cancelar» cancela el cierre.]")


def test_each_fact_is_told_alone_when_only_it_was_read(tmp_path: Path, monkeypatch) -> None:
    only_undone = _note_after(tmp_path / "a", monkeypatch, _with(cannotBeUndone=["No guardar"]))
    only_cancel = _note_after(tmp_path / "b", monkeypatch, _with(cancel="Cancelar"))
    assert only_undone.endswith("Botones: «Guardar», «No guardar», «Cancelar»; «No guardar» sigue con el cierre y no se puede deshacer.]")
    assert only_cancel.endswith("Botones: «Guardar», «No guardar», «Cancelar»; «Cancelar» cancela el cierre.]")


def test_a_receipt_with_neither_tells_the_note_it_always_told(tmp_path: Path, monkeypatch) -> None:
    # A dialog whose buttons are no windows of their own tells no id, and none of its buttons is one the kernel holds.
    note = _note_after(tmp_path, monkeypatch, ONE_WINDOW)
    assert "cierre" not in note and note.endswith("Botones: «Guardar», «No guardar», «Cancelar».]")


def test_what_is_none_of_the_buttons_listed_is_not_told(tmp_path: Path, monkeypatch) -> None:
    for i, facts in enumerate([{"cancel": "Cerrar"}, {"cancel": ""}, {"cancel": None}, {"cancel": 3},
                               {"cannotBeUndone": ["Cerrar"]}, {"cannotBeUndone": "No guardar"}, {"cannotBeUndone": []}]):
        assert "cierre" not in _note_after(tmp_path / str(i), monkeypatch, _with(**facts)), facts


def test_the_cancel_is_never_told_as_something_that_goes_on_with_the_close(tmp_path: Path, monkeypatch) -> None:
    note = _note_after(tmp_path, monkeypatch, _with(cancel="Cancelar", cannotBeUndone=["Cancelar", "No guardar"]))
    assert "«Cancelar» sigue con el cierre" not in note and "«No guardar» sigue con el cierre" in note


def test_the_waiting_dialog_carries_what_the_receipt_told() -> None:
    waiting = closed_dialog("app_close", _with(cancel="Cancelar", cannotBeUndone=["No guardar"]))
    assert waiting is not None and waiting.cancel == "Cancelar" and waiting.undone == ("No guardar",)
    bare = closed_dialog("app_close", ONE_WINDOW)
    assert bare is not None and bare.cancel == "" and bare.undone == ()
