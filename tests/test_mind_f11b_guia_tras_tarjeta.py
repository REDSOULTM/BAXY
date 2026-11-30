"""F11B (VIVO32, `cand-179`, Completo ×2 de 2): «créame una rutina para los lunes por la mañana» with a card of BAXY still
waiting (its offer to turn on a tool, unanswered) opens the guide, and «¿A qué hora?» is a line that is not the card's
question, so the App drops the card when that turn ends (NativeTurnLoop.Publish → DropLeftBehind) and tells it once with
the person's next words: ``{"operation": …, "ended": "dropped"}`` (TakeWaitingCall). That notice is no call waiting for
a «sí»; the guide took it for one, left with nothing said, and the model read «a las nueve y cuarto» alone: a daily
schedule_alarms reminder, made without any «sí», said «de lunes en adelante».

Form only: what leaves the guide is a call that waits (Mind._waits), as RUT7 says; a call whose question already ended
(dropped or expired) is told to the model as before and the person's words still answer the guide."""
from __future__ import annotations

from pathlib import Path

import pytest

from test_mind_rut14_rutinas import _opened, _read

MONDAYS = _read(trigger="time", repeat="days", days=["mon"])
HOUR = _read(trigger="time", hour=9, minute=15, repeat="days", days=["mon"])
ORDER = "créame una rutina para los lunes por la mañana"


@pytest.mark.parametrize("ended", ["dropped", "expired"])
def test_a_card_whose_question_ended_does_not_take_the_guide_away(tmp_path: Path, ended: str) -> None:
    mind, server = _opened(tmp_path, [MONDAYS, HOUR, HOUR, HOUR])
    first = mind.decide(1, ORDER, pending={"operation": "baxy.settings.set"})
    assert first["kind"] == "conversation" and mind._guide is not None and mind._guide.step == "when"
    asked = len(server.bodies)
    second = mind.decide(2, "a las nueve y cuarto", pending={"operation": "baxy.settings.set", "ended": ended})
    # the guide answered: no call, no model decision, the routine is still being made
    assert second["kind"] == "conversation"
    assert len(server.bodies) == asked
    assert mind._guide is not None and (mind._guide.when.hour, mind._guide.when.minute) == (9, 15)


def test_a_call_that_still_waits_for_its_yes_leaves_the_guide_as_before(tmp_path: Path) -> None:
    mind, _ = _opened(tmp_path, [MONDAYS, HOUR], replies=[{"choices": [{"message": {"role": "assistant",
                                                                                       "content": "¿La enciendo?"}}]}])
    mind.decide(1, ORDER)
    assert mind._guide is not None
    mind.decide(2, "a las nueve y cuarto", pending={"operation": "baxy.settings.set"})
    assert mind._guide is None


# F11B, tercera parte (banco c11b, B 10 de 10): the 4B read the whole order as the text to say («prepárame una rutina de
# cada lunes a primera hora»), every word of it said, and the guide took it: «…te digo: «prepárame una rutina…». ¿La
# guardo?». A text that carries every word of the turn that opens the guide is that order, not what to say: it is asked.
WHOLE = "prepárame una rutina de cada lunes a primera hora"


def test_the_whole_order_read_as_the_text_is_not_the_text(tmp_path: Path) -> None:
    mind, _ = _opened(tmp_path, [_read(trigger="time", repeat="days", days=["mon"], text=WHOLE)] * 3)
    mind.decide(1, WHOLE)
    assert mind._guide is not None and mind._guide.say == ""


def test_a_text_inside_the_order_is_still_taken(tmp_path: Path) -> None:
    said = "créame una rutina los lunes que me diga que saque la basura"
    mind, _ = _opened(tmp_path, [_read(trigger="time", repeat="days", days=["mon"], text="que saque la basura")] * 3)
    mind.decide(1, said)
    assert mind._guide is not None and mind._guide.say == "que saque la basura"


# Revisión ciega del commit anterior (H1, H2): with the model's own call the turn may be an answer, not the order: only a
# text that also says a time (an hour or days) of its own is the order.
from test_mind_final import _call, _say  # noqa: E402
from test_mind_routine_guide import _guide_mind  # noqa: E402
from test_mind_rut14_rutinas import _reading  # noqa: E402



def _model_mind(tmp_path: Path, replies: list, reads: list):
    mind, server = _guide_mind(tmp_path, replies)
    _reading(server, reads)
    return mind, server


# H1: el modelo pregunta en sus palabras «¿Qué quieres que te diga?» (sin guía) y la persona contesta sólo el texto;
# en ese turno el modelo llama a baxy_routines y _guide_filled lee el turno: el texto ES todo el turno, y se tira.
def test_h1_answer_that_is_only_the_text_is_kept(tmp_path: Path) -> None:
    mind, _ = _model_mind(
        tmp_path,
        [_say("Claro. ¿Qué quieres que te diga cada lunes a las 8?"), _call("baxy_routines", {})],
        [_read(trigger="time", hour=8, repeat="days", days=["mon"], text="saca la basura")] * 3)
    mind.decide(1, "quiero algo para cada lunes a las 8 de la mañana")
    mind.decide(2, "saca la basura")
    assert mind._guide is not None
    assert mind._guide.say == "saca la basura" 


# H2: el turno que abre la guía (por la llamada del modelo) es un «sí» a una propuesta suya en palabras; el texto viene
# del turno anterior y lleva «si» (fold(«sí») == «si»): {«si»} ⊆ palabras del texto, y se tira.
def test_h2_yes_turn_does_not_throw_a_text_with_si(tmp_path: Path) -> None:
    mind, _ = _model_mind(
        tmp_path, [_say("¿Quieres que lo deje como rutina?"), _call("baxy_routines", {})],
        [_read(trigger="time", hour=7, repeat="daily", text="mira si llueve")] * 3)
    mind.decide(1, "todos los días a las 7 de la mañana me gustaría oír: mira si llueve")
    assert mind._guide is None   # el modelo contestó en palabras: ninguna guía abierta aún
    mind.decide(2, "sí")
    assert mind._guide is not None
    assert mind._guide.say == "mira si llueve" 


# H3 (lo que el arreglo no cubre): el 4B escribe la orden sin la parte de la hora, que ya va en sus campos. No lleva todas
