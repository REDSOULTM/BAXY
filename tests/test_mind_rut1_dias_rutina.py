"""RUT1 (VIVF12, 21-11: «recuérdame todos los <día> a las <hora> que <texto>» tras otra conversación): «said_days» retiene
el aviso diario y el 4B, que lee en el resultado que eso es una rutina, contesta con su propia pregunta («¿Quieres que
configure una rutina…?», tomándola por una de palabra) o pone un aviso de una vez por cada <día> de las próximas
semanas, en vez de abrir la guía. Medido en banco (Completo, 3 turnos previos con herramientas, ×20, semillas 0-19 de la
elección; INFORME_RUT1): la base abre la guía en el turno de la orden 9 de 20, guarda la rutina 9 de 20 y pone esos
avisos sueltos en 9 de 20 muestras (58 avisos); con `next` en el resultado (la herramienta de rutinas, que pregunta y no
guarda nada sin el sí) 13 de 20, 16 de 20 y 0 de 20. Sólo cuando los días se dicen como cada semana."""
import datetime as dt
import json
from pathlib import Path

from baxy_mind.mind import Mind
from test_mind_final import _call, _say
from test_mind_routine_guide import _guide_mind

TUESDAY = dt.datetime(2026, 11, 17, 21, 46)
WEEKLY = "recuérdame todos los jueves a las 7 de la tarde que saque la basura"
DAILY = {"action": "create", "kind": "reminder", "at": "19:00", "recurrence": "daily", "title": "Sacar la basura"}


def _at_tuesday(monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    monkeypatch.setattr(Mind, "_now", staticmethod(lambda: TUESDAY))
    monkeypatch.setattr(Mind, "_today", staticmethod(lambda: TUESDAY.date()))


def _not_run(mind) -> list[dict]:
    return [json.loads(str(message["content"]).split("\n", 1)[0]) for message in mind.conversation
            if message["role"] == "tool" and str(message.get("content")).startswith('{"status": "not_run"')]


def test_a_call_held_by_days_of_every_week_says_next_the_routines_tool(tmp_path: Path, monkeypatch) -> None:
    _at_tuesday(monkeypatch)
    for call in (DAILY, {**DAILY, "at": None, "recurrence": None, "inMinutes": 1440}):
        mind, _ = _guide_mind(tmp_path, [_call("schedule_alarms", {k: v for k, v in call.items() if v is not None}),
                                         _say("¿Lo guardo?")])
        mind.decide(1, WEEKLY)
        told = _not_run(mind)
        assert len(told) == 1 and told[0]["days"] == ["Thursday"], told
        assert told[0]["next"].startswith("baxy_routines:"), told[0]
        assert "saves nothing without their yes" in told[0]["next"]


def test_days_said_once_have_no_routine_next(tmp_path: Path, monkeypatch) -> None:
    # «el jueves» once: no routine is what those words name; the result stays as it was
    _at_tuesday(monkeypatch)
    mind, _ = _guide_mind(tmp_path, [_call("schedule_alarms", DAILY), _say("¿Qué día?")])
    mind.decide(1, "recuérdame el jueves a las 7 de la tarde que saque la basura")
    told = _not_run(mind)
    assert len(told) == 1 and "next" not in told[0], told


def test_without_the_routines_tool_there_is_no_next(tmp_path: Path, monkeypatch) -> None:
    _at_tuesday(monkeypatch)
    mind, _ = _guide_mind(tmp_path, [_call("schedule_alarms", DAILY), _say("No puse el aviso.")])
    mind.wire_to_op.pop("baxy_routines")
    mind.decide(1, WEEKLY)
    told = _not_run(mind)
    assert len(told) == 1 and "next" not in told[0], told
