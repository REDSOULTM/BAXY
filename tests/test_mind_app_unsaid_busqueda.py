"""FIX19C (RVW19C, «Fallos de código» 1). An app_open nobody named went back to the model once («said_app»); made again
with a placeValue (a store's or a player's search, which goes out to its server) it is marked «unnamed» and, in Normal,
the App holds it for the person's «sí» (NativeTurnLoop.HeldCause, app_not_named). DEV12 fila 17: nothing goes back to the
model any more; the first call goes on as the second did: with a placeValue marked for the App (which does not hold it
in «Sin frenos»), without it unmarked."""
import json
from pathlib import Path

import pytest

from test_mind_final import _call, _mind

LIST = ("Opens an application. Installed applications (use one of these names as appId): Bloc de notas; Calculadora; "
        "Configuración; Spotify.")
SAID = "busca música de lluvia"


def _with(tmp_path: Path, monkeypatch, replies: list, mode: str | None):
    data = tmp_path / "data"
    data.mkdir()
    if mode:
        (data / "confirmation-mode").write_text(mode, encoding="utf-8")
    monkeypatch.setenv("BAXY_DATA_DIR", str(data))
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _mind(tmp_path, replies)
    mind.tools = [{"type": "function", "function": {"name": "app_open", "description": LIST, "parameters": {
        "type": "object", "properties": {"appId": {"type": "string"}, "place": {"type": "string"},
                                         "placeValue": {"type": "string"}}, "required": ["appId"]}}}]
    mind.apps_unverified = False
    return mind, server


def _not_run(mind) -> list[dict]:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    return told


@pytest.mark.parametrize("mode", [None, "bypass"])
def test_an_unnamed_opening_with_a_search_goes_marked_at_the_first_call(tmp_path: Path, monkeypatch, mode) -> None:
    # In «Sin frenos» the App does not hold it (NativeTurnLoop: «_unnamed && !InBypass()»): no card comes.
    call = _call("app_open", {"appId": "Spotify", "place": "search", "placeValue": "lluvia"})
    mind, _ = _with(tmp_path, monkeypatch, [call], mode)
    step = mind.decide(1, SAID)
    assert step["kind"] == "action" and step.get("unnamed") is True and _not_run(mind) == []


@pytest.mark.parametrize("mode", [None, "bypass"])
def test_an_unnamed_opening_with_no_search_goes_unmarked_at_the_first_call(tmp_path: Path, monkeypatch, mode) -> None:
    mind, _ = _with(tmp_path, monkeypatch, [_call("app_open", {"appId": "Spotify"})], mode)
    step = mind.decide(1, SAID)
    assert step["kind"] == "action" and "unnamed" not in step and _not_run(mind) == []


def test_with_no_verified_list_an_unnamed_opening_with_a_search_goes_marked_at_the_first_call(tmp_path: Path,
                                                                                             monkeypatch) -> None:
    # The branch of a name outside a list that is missing or unverified (CALC4) is marked the same.
    call = _call("app_open", {"appId": "Spotify", "place": "search", "placeValue": "lluvia"})
    mind, _ = _with(tmp_path, monkeypatch, [call], None)
    mind.tools[0]["function"]["description"] = "Opens an application."
    mind.apps_unverified = True
    step = mind.decide(1, SAID)
    assert step.get("unnamed") is True and _not_run(mind) == []
