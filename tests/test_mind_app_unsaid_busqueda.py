"""FIX19C (RVW19C, «Fallos de código» 1). An app_open nobody named goes back to the model once («said_app»,
app_unsaid_not_run); its next said «call it again exactly as before and it opens (CONF1: there is no card)». Made again
with a placeValue (a store's or a player's search, which goes out to its server) it is marked «unnamed» and, in Normal,
the App holds it for the person's «sí» (NativeTurnLoop.HeldCause, app_not_named): the model was told there would be no
card and one came. The next says what will happen in each case: with what it would search, in Normal, BAXY asks them
first; without it, or in «Sin frenos», it opens as before."""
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


def _told(mind) -> dict:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    assert len(told) == 1 and told[0]["error"] == "application_not_named" and told[0]["appId"] == "Spotify"
    return told[0]


def test_an_unnamed_opening_with_a_search_is_told_baxy_asks_them_first(tmp_path: Path, monkeypatch) -> None:
    call = _call("app_open", {"appId": "Spotify", "place": "search", "placeValue": "lluvia"})
    mind, _ = _with(tmp_path, monkeypatch, [call] * 2, None)
    step = mind.decide(1, SAID)
    assert step["kind"] == "action" and step.get("unnamed") is True  # the App holds it for their «sí»
    told = _told(mind)["next"]
    assert "there is no card" not in told and "opens" not in told.split(". ")[0]
    assert "BAXY asks them first" in told


@pytest.mark.parametrize("mode", [None, "bypass"])
def test_an_unnamed_opening_with_no_search_is_still_told_it_opens(tmp_path: Path, monkeypatch, mode) -> None:
    mind, _ = _with(tmp_path, monkeypatch, [_call("app_open", {"appId": "Spotify"})] * 2, mode)
    step = mind.decide(1, SAID)
    assert "unnamed" not in step
    assert "call app_open again exactly as before and «Spotify» opens (CONF1: there is no card)" in _told(mind)["next"]


def test_in_sin_frenos_an_unnamed_opening_with_a_search_is_told_it_opens(tmp_path: Path, monkeypatch) -> None:
    # The App does not hold it in Bypass (NativeTurnLoop: «_unnamed && !InBypass()»): no card comes.
    call = _call("app_open", {"appId": "Spotify", "place": "search", "placeValue": "lluvia"})
    mind, _ = _with(tmp_path, monkeypatch, [call] * 2, "bypass")
    mind.decide(1, SAID)
    told = _told(mind)["next"]
    assert "«Spotify» opens (CONF1: there is no card)" in told and "asks them first" not in told


def test_with_no_verified_list_an_unnamed_opening_with_a_search_is_told_baxy_asks_them_first(tmp_path: Path,
                                                                                             monkeypatch) -> None:
    # The branch of a name outside a list that is missing or unverified (CALC4) gets the same next.
    call = _call("app_open", {"appId": "Spotify", "place": "search", "placeValue": "lluvia"})
    mind, _ = _with(tmp_path, monkeypatch, [call] * 2, None)
    mind.tools[0]["function"]["description"] = "Opens an application."
    mind.apps_unverified = True
    step = mind.decide(1, SAID)
    assert step.get("unnamed") is True
    told = _told(mind)["next"]
    assert "BAXY asks them first" in told and "there is no card" not in told
