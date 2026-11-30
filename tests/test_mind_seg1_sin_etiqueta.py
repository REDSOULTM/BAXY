"""SEG1 (RVG14 B1 sobre cand-166): un botón que pierde el trabajo no se pulsa sin que la persona dijera su etiqueta.

GUA10C deja que decir la etiqueta de una pulsación que no se puede deshacer («cannotBeUndone») sea su sí, aunque la
pregunta cerrada lea esas palabras como un no: «No guardar» empieza por «No» (5 de 6 leídas como no). Pero cuando la
etiqueta es una sola palabra, decirla sola tiene la forma de una respuesta cerrada: el «No» de un cuadro «Sí / No /
Cancelar» que el modelo marcó con su consecuencia, y la persona contesta «no» a «¿Cierro sin guardar?». Ahí GUA10C pulsaba
«No» y se perdía el trabajo. Por forma (cuántas palabras tiene la etiqueta), nunca por lo que dicen: una etiqueta de una
palabra la lee la pregunta cerrada, como cualquier respuesta, y la de varias sigue como en GUA10C."""
import json
from pathlib import Path

import pytest

from test_mind_final import _call, _say
from test_mind_gua9_cadena import PENDING_CLICK, TOLD, _ran_yes, _to_the_held_discard, _to_the_held_no


def _marked(pending: dict, consequence: str = "irreversible") -> dict:
    """The waiting call as the App tells it when the model declared the click's consequence (RiskPolicy.CannotBeUndone
    of that very call: «cannotBeUndone»)."""
    marked = json.loads(json.dumps(pending, ensure_ascii=False))
    marked["arguments"]["consequence"] = consequence
    marked["cannotBeUndone"] = True
    return marked


@pytest.mark.parametrize("said", ["no", "No.", "«No»", "no!"])
def test_a_no_to_a_marked_no_of_a_yes_no_cancel_dialog_presses_nothing(tmp_path: Path, monkeypatch, said: str) -> None:
    # RVG14 B1 (con marca, ya en cand-166): «cierra Word» → cuadro «Sí / No / Cancelar» → el 4B retiene «No» con su
    # consecuencia → «¿Cierro sin guardar?» → la persona cambia de idea: «no». Roja en cand-166: _label_said («no» es «No»)
    # mandaba confirm_pending yes y se pulsaba «No».
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, dialog, pending = _to_the_held_no(tmp_path, "¿Cierro Word sin guardar?", [
        _call("confirm_pending", {"answer": "no"}),     # what the closed question reads, asked
        _call("confirm_pending", {"answer": "no"}), _say("Vale, no lo cierro.")])
    step = mind.decide(7, said, _marked(pending), dialog=dialog)
    assert not _ran_yes(step) and not step.get("theirYes")


def test_the_marked_no_asked_by_its_name_takes_no_yes_by_its_label_either(tmp_path: Path, monkeypatch) -> None:
    # Tras la pregunta que nombra el botón («¿Pulso «No»?»), «no» sigue siendo un no.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, dialog, pending = _to_the_held_no(tmp_path, "¿Pulso «No»? Word se cierra sin guardar.", [
        _call("confirm_pending", {"answer": "no"}), _call("confirm_pending", {"answer": "no"}), _say("Vale.")])
    step = mind.decide(7, "no", _marked(pending), dialog=dialog)
    assert not _ran_yes(step) and not step.get("theirYes")


def test_a_label_of_several_words_said_is_still_their_yes(tmp_path: Path, monkeypatch) -> None:
    # Guarda de GUA10C: «No guardar» dicho tal cual es su sí aunque la pregunta cerrada lo lea como no.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _to_the_held_discard(tmp_path, "¿Dices «No guardar» para cerrar sin guardar?", [
        _call("confirm_pending", {"answer": "no"})])
    step = mind.decide(7, "No guardar.", PENDING_CLICK, dialog=TOLD)
    assert _ran_yes(step) and step.get("theirYes") is True


def test_a_yes_to_a_marked_one_word_label_said_as_it_is_still_presses(tmp_path: Path, monkeypatch) -> None:
    # Guarda: la etiqueta de una palabra que la pregunta cerrada lee como sí («Sí» de un cuadro, marcado) se pulsa con
    # ese sí, como antes (_yes_unnamed: sus palabras son la etiqueta). Nada cambia para quien dice que sí.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, dialog, pending = _to_the_held_no(tmp_path, "¿Pulso «Sí»? Word guarda y se cierra.", [
        _call("confirm_pending", {"answer": "yes"}), _say("Listo.")], label="Sí")
    step = mind.decide(7, "sí", _marked(pending, "overwrite"), dialog=dialog)
    assert _ran_yes(step) and step.get("theirYes") is True


def test_a_no_to_an_unmarked_no_was_already_a_no_in_cand_166(tmp_path: Path, monkeypatch) -> None:
    # RVG14 B1: sin marca (sin «cannotBeUndone»), «no» a «¿Cierro sin guardar?» ya se rechazaba en cand-166 (es un botón
    # del cuadro que espera, y la pregunta cerrada lo lee como no). Guarda: verde antes y después.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, dialog, pending = _to_the_held_no(tmp_path, "¿Cierro Word sin guardar?", [
        _call("confirm_pending", {"answer": "no"}), _call("confirm_pending", {"answer": "no"}), _say("Vale.")])
    step = mind.decide(7, "no", pending, dialog=dialog)
    assert not _ran_yes(step) and not step.get("theirYes")
