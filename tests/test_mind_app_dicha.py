"""Aid «said_app», INT36A (gate H2: «Abre WordPad y escribe: …» became app_open {appId: "Notepad"}, a name of the list
of installed applications that the person did not say, 12 of 20 in Esencial on r4a and 0 of 20 on the 1.5.2; another
application opened and was typed into, in silence). Only the form is compared, as «said_place» compares a place: the
appId is a whole name of the installed list and none of its words is in the person's words of the conversation, in
BAXY's own nor in any result, not even close in spelling. Nothing is opened; the result says so, as data, with their
words as said, and the model decides again, once per turn: the same call again runs as written. DEV12 fila 17: opening,
it is no longer held back to the model: the first call runs as written."""
import json
from pathlib import Path

from test_mind_final import _call, _mind, _say

LIST = ("Opens an application. Installed applications (use one of these names as appId): Calculator; File Explorer; "
        "Microsoft Edge; Microsoft Word; Notepad; Paint.")
ASKED = "Abre WordPad y escribe: reunión el lunes a las diez"


def _with_list(tmp_path: Path, replies: list):
    mind, server = _mind(tmp_path, replies)
    mind.tools = [{"type": "function", "function": {"name": "app_open", "description": LIST, "parameters": {
        "type": "object", "properties": {"appId": {"type": "string"}}, "required": ["appId"]}}}]
    return mind, server


def _not_run(mind) -> list[dict]:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    return told


def test_a_listed_application_nobody_said_opens_at_the_first_call(tmp_path: Path, monkeypatch) -> None:
    # DEV12 fila 17: no longer held back to the model once (INT36A, CONS1); it opens unmarked (CONF1).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said in (ASKED, "abre la aplicación administrator"):
        mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "Notepad", "newDocument": True})])
        step = mind.decide(1, said)
        assert step["kind"] == "action" and step["arguments"]["appId"] == "Notepad" and "unnamed" not in step, said
        assert _not_run(mind) == [], said


def test_an_application_said_in_the_words_goes_with_no_mark(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "Notepad"})])
    step = mind.decide(1, "abre notepad")
    assert step["arguments"]["appId"] == "Notepad" and "unnamed" not in step and _not_run(mind) == []


def test_an_application_said_in_the_words_opens(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, app in (("abre notepad", "Notepad"), ("abre el word porfa", "Microsoft Word"),
                      ("abre la calculadora", "Calculator"), ("abre el explorador de archivos", "File Explorer"),
                      ("abreme el notepd", "Notepad"), ("open メモ帳", "Notepad"), ("abre edge", "Microsoft Edge")):
        mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": app})])
        assert mind.decide(1, said)["arguments"]["appId"] == app, said
        assert _not_run(mind) == [], said


def test_a_name_outside_the_list_the_person_said_opens_as_written(tmp_path: Path, monkeypatch) -> None:
    # Whether it is installed is the result's to say (app_not_found, app_ambiguous), not this aid's.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "Bloc de notas"})])
    assert mind.decide(1, "abre el bloc de notas")["arguments"]["appId"] == "Bloc de notas"
    assert _not_run(mind) == []


def test_a_name_outside_the_list_nobody_said_opens_at_the_first_call_too(tmp_path: Path, monkeypatch) -> None:
    # APPB18 (VIVOPC10 B3): the core resolves a name outside the list to an installed one («Bloc de notas» is the
    # Notepad listed here, «Notepad» the Bloc de notas of a Spanish list). It is judged as a listed one is
    # (tests/test_mind_app_fuera_de_lista.py), and DEV12 fila 17: it opens at the first call, unmarked.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "Bloc de notas"}), _say("¿Abro el Bloc de notas?")])
    step = mind.decide(1, "abre algo para escribir")
    assert step["arguments"]["appId"] == "Bloc de notas" and "unnamed" not in step and _not_run(mind) == []


def test_an_application_said_turns_before_or_offered_opens(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_say("Que te vaya bien."), _call("app_open", {"appId": "Paint"})])
    mind.decide(1, "después quiero dibujar algo en Paint")
    assert mind.decide(2, "ya, ábrelo")["arguments"]["appId"] == "Paint"
    assert _not_run(mind) == []
    mind, _ = _with_list(tmp_path, [_say("No tienes WordPad. ¿Abro Notepad?"), _call("app_open", {"appId": "Notepad"})])
    mind.decide(1, "¿tengo WordPad?")
    assert mind.decide(2, "bueno")["arguments"]["appId"] == "Notepad"
    assert _not_run(mind) == []


def test_an_application_a_result_showed_opens(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    found = json.dumps({"status": "completed", "verification": "output_only",
                        "observed": {"entries": [{"name": "apuntes.txt", "opensWith": "Notepad"}]}})
    mind, _ = _with_list(tmp_path, [_call("file_list", {"path": "Documentos"}), _call("app_open", {"appId": "Notepad"})])
    assert mind.decide(1, "abre mis apuntes con lo que corresponda")["operation"] == "file_list"
    assert mind.continue_turn(2, found)["arguments"]["appId"] == "Notepad"
    assert _not_run(mind) == []


def test_without_the_aid_it_opens(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "none")
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "Notepad"})])
    assert mind.decide(1, ASKED)["arguments"]["appId"] == "Notepad"


# VIVA2 (T23 de VIVO6, 19-11: «ponme un juego para entretenerme» → game_store_search abrió Steam y el modelo llamó
# app_open Steam tres veces: el nombre «Steam» salía del recibo de la propia acción, y «said_app» lo daba por dicho).
STEAM_LIST = ("Opens an application. Installed applications (use one of these names as appId): Calculator; Notepad; "
              "Paint; Steam.")


def _steam_mind(tmp_path: Path, replies: list):
    mind, server = _mind(tmp_path, replies)
    mind.tools = [{"type": "function", "function": {"name": "app_open", "description": STEAM_LIST, "parameters": {
        "type": "object", "properties": {"appId": {"type": "string"}}, "required": ["appId"]}}}]
    mind.risk = {"game_store_search": "low_reversible", "app_installed": "read_only", "app_open": "low_reversible"}
    return mind, server


def test_a_name_only_an_unasked_result_shows_opens_at_the_first_call(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    opened = json.dumps({"status": "failed", "error": "place_not_opened", "observed": {
        "appId": "Steam", "displayName": "Steam", "opened": True, "place": "results"}})
    open_steam = _call("app_open", {"appId": "Steam"})
    open_steam["choices"][0]["message"]["tool_calls"][0]["id"] = "c2"
    mind, _ = _steam_mind(tmp_path, [_call("game_store_search", {"query": "juego divertido"}), open_steam,
                                     _say("¿Qué juego quieres?")])
    assert mind.decide(1, "ponme un juego para entretenerme")["operation"] != "app.open"
    step = mind.continue_turn(2, opened)
    # DEV12 fila 17: not said, and it opens at the first call all the same, unmarked.
    assert step["kind"] == "action" and step["arguments"]["appId"] == "Steam" and "unnamed" not in step
    assert _not_run(mind) == []


def test_a_name_a_read_showed_is_still_said(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    listed = json.dumps({"status": "completed", "verification": "output_only", "observed": {
        "applications": [{"displayName": "Steam"}, {"displayName": "Paint"}]}})
    open_steam = _call("app_open", {"appId": "Steam"})
    open_steam["choices"][0]["message"]["tool_calls"][0]["id"] = "c2"   # each call of a conversation has its own id
    mind, _ = _steam_mind(tmp_path, [_call("app_installed", {}), open_steam])
    assert mind.decide(1, "¿qué tengo para jugar?")["kind"] == "action"
    assert mind.continue_turn(2, listed)["arguments"]["appId"] == "Steam"
    assert _not_run(mind) == []
