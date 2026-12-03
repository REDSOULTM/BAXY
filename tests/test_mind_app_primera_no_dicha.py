"""DEV12 fila 17 (medida de dev12, 02-12): an app_open whose application
nobody said no longer goes back to the model once («said_app», CONS1); the first call goes on as the second did. One
with a placeValue goes to the App marked «unnamed» (its card, app_not_named) at the first call, as the second did."""
import json
from pathlib import Path

from test_mind_final import _call, _mind, _say

LIST = ("Opens an application. Installed applications (use one of these names as appId): Calculator; File Explorer; "
        "Microsoft Edge; Microsoft Word; Notepad; Paint; Spotify.")


def _with_list(tmp_path: Path, replies: list):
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


def test_an_application_nobody_said_opens_at_the_first_call(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "Notepad"}), _say("No abrí nada.")])
    step = mind.decide(1, "Abre WordPad y escribe: reunión el lunes a las diez")
    assert step["kind"] == "action" and step["arguments"]["appId"] == "Notepad" and "unnamed" not in step
    assert _not_run(mind) == []


def test_one_with_a_search_goes_to_its_card_at_the_first_call(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    call = _call("app_open", {"appId": "Spotify", "place": "search", "placeValue": "lluvia"})
    mind, _ = _with_list(tmp_path, [call, _say("No abrí nada.")])
    step = mind.decide(1, "busca música de lluvia")
    assert step["kind"] == "action" and step.get("unnamed") is True
    assert _not_run(mind) == []
