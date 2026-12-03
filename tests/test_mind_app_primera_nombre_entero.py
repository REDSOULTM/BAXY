"""DEV12 fila 18 (medida de dev12, 02-12): an app_open of an installed name
that does not hold every word the person said («Paint» for «abre Paint 3D», «Notas rápidas» for «abre el bloc de notas»)
no longer goes back to the model («said_app_whole», APP8/APP13/APPB12), nor is the name they said asked of the model
apart: the first call goes on as the second did."""
import json
from pathlib import Path

from test_mind_final import _call, _mind, _say

LIST = ("Opens an application. Installed applications (use one of these names as appId): Bloc de notas; Calculator; "
        "Lupa; Notas rápidas; Paint; Paint.NET; Spotify.")


def _with_list(tmp_path: Path, replies: list):
    mind, server = _mind(tmp_path, replies)
    mind.tools = [{"type": "function", "function": {"name": "app_open", "description": LIST, "parameters": {
        "type": "object", "properties": {"appId": {"type": "string"}}, "required": ["appId"]}}}]
    asked = []
    plain = server.ask_apart

    def ask_apart(body, timeout=60.0):
        asked.append(body)
        return plain(body, timeout)

    server.ask_apart = ask_apart
    return mind, asked


def _not_run(mind) -> list[dict]:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    return told


def test_a_name_said_with_more_words_opens_at_the_first_call(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, app in (("abre Paint 3D", "Paint"), ("Eh… abre Super Lupa, que no veo nada.", "Lupa"),
                      ("abre el bloc de notas", "Notas rápidas")):
        mind, asked = _with_list(tmp_path, [_call("app_open", {"appId": app}), _say("No abrí nada.")])
        step = mind.decide(1, said)
        assert step["kind"] == "action" and step["arguments"]["appId"] == app and "unnamed" not in step, said
        assert _not_run(mind) == [] and asked == [], said
