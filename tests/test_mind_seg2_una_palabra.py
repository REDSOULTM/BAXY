"""SEG2 (RVS1 B-1 sobre seg1): una etiqueta de una palabra que pierde, dicha tal cual, sigue siendo su sí.

SEG1 hizo que decir la etiqueta de una pulsación marcada «no se puede deshacer» sólo contara con dos palabras o más, para
que «no» a «¿Cierro sin guardar?» no pulsara el «No» marcado. Pero eso alcanzaba a toda etiqueta de una palabra
(«Descartar», «Eliminar», «Discard»): dicha tal cual iba a la pregunta cerrada y, si ésta no la leía como sí, no había
camino por voz para pulsarla. Por forma (RVS1, b): una etiqueta de una palabra dicha tal cual es su sí después de la
pregunta cerrada, cuando ésta la leyó y no es ni un sí ni un no. «no» y «sí» los lee la pregunta cerrada como
respuesta; si no pudo leerlas (el servidor falla), en la duda no se pulsa nada."""
import json
from pathlib import Path

import pytest

from baxy_mind.mind import Mind
from test_mind_final import _call, _mind, _say
from test_mind_gua9_cadena import ASK_CLICK, CLOSED, N, PENDING_CLICK, PENDING_CLOSE, TOLD, _ran_yes
from test_mind_seg1_sin_etiqueta import _marked


def _renamed(raw: str, label: str) -> str:
    """The chain's text (a JSON string, or one inside another) with its «No guardar» renamed ``label``."""
    return raw.replace("No guardar", label)


def _to_the_held(tmp_path: Path, label: str, question: str, after: list) -> tuple[Mind, dict, dict]:
    """The chain's «¿Guardar?» dialog with a one-word discard button (``label``, as some applications write it):
    «cierra Word» → «sí» → the dialog → another request, where the model picks ``label`` and declares it cannot be undone
    → the kernel holds it → BAXY asks ``question``. Returns the mind, the dialog the App tells and the waiting call."""
    dialog = json.loads(_renamed(json.dumps(TOLD, ensure_ascii=False), label))
    pending = _marked(json.loads(_renamed(json.dumps(PENDING_CLICK, ensure_ascii=False), label)))
    mind, _ = _mind(tmp_path, [
        _call("app_close", {"appId": "Word"}), _say("¿Lo cierro?"),
        _call("confirm_pending", {"answer": "yes"}), _say("Word te pide guardar o no. ¿Qué haces?"),
        _call("input_visible_click", {"label": label, "consequence": "irreversible"}), _say(question), *after])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, N[1]["observation"], final=True)
    mind.decide(3, "sí", PENDING_CLOSE)
    mind.continue_turn(4, _renamed(CLOSED, label))
    step = mind.decide(5, "déjalo. Abre el Bloc de notas, escribe hola y pulsa intro", dialog=dialog)
    assert step["operation"] == "input_visible_click"
    assert mind.continue_turn(6, _renamed(ASK_CLICK, label), final=True)["reply"] == question
    return mind, dialog, pending


@pytest.mark.parametrize(("label", "said"), [("Descartar", "descartar"), ("Descartar", "Descartar."),
                                             ("Discard", "discard")])
def test_a_one_word_label_said_as_it_is_still_presses_when_the_closed_question_reads_no_answer(
        tmp_path: Path, monkeypatch, label: str, said: str) -> None:
    # RVS1 B-1: «¿Pulso «Descartar»?» → la persona dice la etiqueta, la forma que pide GUA10C. La pregunta cerrada no lo
    # lee como sí ni como no (aquí «maybe»). Roja en seg1 a7c5a2048: iba al modelo y no se pulsaba; en cand-166 sí.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, dialog, pending = _to_the_held(tmp_path, label, f"¿Pulso «{label}»? Word se cierra sin guardar.", [
        _say("¿Qué quieres que haga?")])
    step = mind.decide(7, said, pending, dialog=dialog)
    assert _ran_yes(step) and step.get("theirYes") is True


def test_a_one_word_label_the_closed_question_reads_as_a_yes_presses_as_always(tmp_path: Path, monkeypatch) -> None:
    # Guarda: leída como sí, sus palabras son la etiqueta (_yes_unnamed) y se pulsa, como en cand-166 y seg1.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, dialog, pending = _to_the_held(tmp_path, "Descartar", "¿Pulso «Descartar»? Word se cierra sin guardar.", [
        _call("confirm_pending", {"answer": "yes"}), _say("Listo.")])
    step = mind.decide(7, "descartar", pending, dialog=dialog)
    assert _ran_yes(step) and step.get("theirYes") is True


def test_a_one_word_label_the_closed_question_reads_as_a_no_is_a_no(tmp_path: Path, monkeypatch) -> None:
    # La forma de «no» a un «No» marcado: lo que la pregunta cerrada lee como un no es un no, sea cual sea la palabra.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, dialog, pending = _to_the_held(tmp_path, "Descartar", "¿Pulso «Descartar»? Word se cierra sin guardar.", [
        _call("confirm_pending", {"answer": "no"}), _call("confirm_pending", {"answer": "no"}), _say("Vale.")])
    step = mind.decide(7, "descartar", pending, dialog=dialog)
    assert not _ran_yes(step) and not step.get("theirYes")


@pytest.mark.parametrize("said", ["no", "No."])
def test_a_no_to_a_marked_no_the_closed_question_could_not_read_presses_nothing(
        tmp_path: Path, monkeypatch, said: str) -> None:
    # «no» a secas no vale como etiqueta ni cuando la pregunta cerrada no pudo leerse (el servidor falla): en la duda no
    # se pulsa nada (SIS3). Guarda del atajo nuevo: sin ella, «no» sería la etiqueta «No» dicha y se pulsaría.
    from test_mind_gua9_cadena import _to_the_held_no

    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, dialog, pending = _to_the_held_no(tmp_path, "¿Pulso «No»? Word se cierra sin guardar.", [_say("Vale.")])

    def fails(body: dict, timeout: float = 60.0) -> dict:
        raise OSError("closed question unread")

    monkeypatch.setattr(mind.server, "ask_apart", fails)
    step = mind.decide(7, said, _marked(pending), dialog=dialog)
    assert not _ran_yes(step) and not step.get("theirYes")
