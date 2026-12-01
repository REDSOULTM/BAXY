"""Aid «said_app», APPB18 (VIVOPC10 B3, PC, Esencial: «ábreme un programa para escribir» became app_open {appId:
"Notepad"} and the Bloc de notas opened with no question, 2 of 2). «Notepad» is no whole entry of the installed list
(«Bloc de notas»; «Notepad++»), and «said_app» judged only names of the list: a name outside it was let run, since its
result would say it is not installed. But the core resolves it (Windows runs notepad.exe: the Bloc de notas). An
appId outside the list is judged too: by its own words and by the installed name it stands for (its other names in
app_aliases.v1.json, the data the kernel reads too: «notepad» is a name of the Bloc de notas). Only the form is
compared; nothing is opened while it is held, once per turn, and the same call again goes to the App for the person's
«sí» (CONS1). A name the person said, in another language or with a slip, runs as before."""
import json
from pathlib import Path

import pytest

from test_mind_final import _call, _mind

LIST = ("Opens an application. Installed applications (use one of these names as appId): Bloc de notas; Calculadora; "
        "Fotos; Notepad++; Spotify.")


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


def test_the_case_of_vivopc10_an_app_out_of_the_list_nobody_named_goes_back_with_their_words(tmp_path: Path,
                                                                                             monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    said = "ábreme un programa para escribir"
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Notepad", "newDocument": True}),
                                         _call("app_open", {"appId": "Notepad", "newDocument": True})])
    step = mind.decide(1, said)
    told = _not_run(mind)
    assert len(told) == 1 and told[0]["appId"] == "Notepad" and told[0]["error"] == "application_not_named"
    assert told[0]["theirWords"] == said
    # What it says is true: «Notepad» is no name of the list.
    assert told[0]["reason"] == "nothing was opened yet and nothing failed: «Notepad» is not among their words"
    # The same call again does not open by itself: it goes to the App marked, for the person's «sí» (CONS1).
    assert step["kind"] == "action" and step["arguments"]["appId"] == "Notepad" and "unnamed" not in step  # CONF1: no longer marked


@pytest.mark.parametrize(("said", "app"), [
    ("abre notepad", "Notepad"),                    # its English name, said
    ("open notepad", "Notepad"),
    ("abre el bloc", "Notepad"),                    # the installed name it stands for, said in part
    ("abre el bloc de notas", "Notepad"),
    ("abre el blok de notas", "Notepad"),           # with a slip: a word of the installed name is said
    ("open the calculator", "Calculator"),
    ("abre la calcu", "Calculator"),                # another name of it in app_aliases
    ("abre photos", "Photos"),
    ("abre WordPad y escribe hola", "WordPad"),     # said and not installed: its result says so
])
def test_an_app_out_of_the_list_the_person_named_runs_with_no_mark(tmp_path: Path, monkeypatch, said: str,
                                                                   app: str) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": app})])
    step = mind.decide(1, said)
    assert step["kind"] == "action" and step["arguments"]["appId"] == app and "unnamed" not in step
    assert _not_run(mind) == []


def test_a_listed_name_said_still_runs_and_one_not_said_is_held_as_before(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "Spotify"})])
    assert "unnamed" not in mind.decide(1, "abre spotify")
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "Calculadora"}), _call("app_open", {"appId": "Calculadora"})])
    step = mind.decide(1, "abre algo para hacer cuentas")
    told = _not_run(mind)
    assert len(told) == 1 and "«Calculadora»" in told[0]["reason"] and "unnamed" not in step  # CONF1: no longer marked


def _call_saying(text: str, name: str, arguments: dict) -> dict:
    reply = _call(name, arguments)
    reply["choices"][0]["message"]["content"] = text
    return reply


@pytest.mark.parametrize(("said", "text", "app"), [
    # APPB18 banco (lista del PC, Esencial): the model writes the call with its own words, and those words named it.
    ("abre una aplicación cualquiera", "Abro Spotify para ti.", "Spotify"),
    ("abre algo para escribir", "Abro Word para que escribas.", "Microsoft Word"),
    ("ábreme un programa para escribir", "Abro el Bloc de notas.", "Notepad"),
])
def test_baxys_own_words_with_the_call_are_not_the_person_naming_it(tmp_path: Path, monkeypatch, said: str, text: str,
                                                                     app: str) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_call_saying(text, "app_open", {"appId": app}),
                                    _call_saying(text, "app_open", {"appId": app})])
    mind.tools[0]["function"]["description"] = LIST.replace("Fotos;", "Fotos; Microsoft Word;")
    step = mind.decide(1, said)
    assert len(_not_run(mind)) == 1 and "unnamed" not in step  # CONF1: no longer marked


def test_baxys_offer_the_person_answered_still_names_it(tmp_path: Path, monkeypatch) -> None:
    from test_mind_final import _say
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_say("¿Abro Spotify?"), _call("app_open", {"appId": "Spotify"})])
    mind.decide(1, "pon algo de música")
    step = mind.decide(2, "sí, dale")
    assert step["arguments"]["appId"] == "Spotify" and "unnamed" not in step and _not_run(mind) == []


def test_an_app_out_of_the_list_with_the_aid_off_runs_as_before(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "-said_app")
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "Notepad"})])
    step = mind.decide(1, "ábreme un programa para escribir")
    assert "unnamed" not in step and _not_run(mind) == []


@pytest.mark.parametrize(("said", "app"), [
    # Revisión a ciegas: names outside the list the data do not resolve run as before; a file name is its name.
    ("abre el bloc de notas", "notepad.exe"),
    ("abre los ajustes", "Settings"),
    ("abre las fotos", "Microsoft Photos"),
    ("abre word", "winword"),
    ("abre algo para escribir", "WordPad"),
])
def test_names_out_of_the_list_said_or_not_resolved_by_the_data_run_as_before(tmp_path: Path, monkeypatch, said: str,
                                                                              app: str) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": app})])
    step = mind.decide(1, said)
    assert step["arguments"]["appId"] == app and "unnamed" not in step and _not_run(mind) == []


def test_a_file_name_the_data_resolve_nobody_said_is_held(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "notepad.exe"}), _call("app_open", {"appId": "notepad.exe"})])
    step = mind.decide(1, "ábreme un programa para escribir")
    assert len(_not_run(mind)) == 1 and "unnamed" not in step  # CONF1: no longer marked


def test_closing_baxys_own_words_with_the_call_still_count_as_before(tmp_path: Path, monkeypatch) -> None:
    # Revisión a ciegas (INT36F saw a held close left open): the closing path is as it was.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call_saying("Cierro Spotify.", "app_close", {"appId": "Spotify"})])
    mind.tools = [{"type": "function", "function": {"name": "app_close", "description": LIST, "parameters": {
        "type": "object", "properties": {"appId": {"type": "string"}}, "required": ["appId"]}}}]
    step = mind.decide(1, "cierra la música")
    assert step["arguments"]["appId"] == "Spotify" and _not_run(mind) == []



@pytest.mark.parametrize(("said", "app"), [
    # Banco APPB18: a listed application said by another of its names (app_aliases) opens with no mark.
    ("abre notepad", "Bloc de notas"), ("open notepad", "Bloc de notas"), ("abre el notepad", "Bloc de notas"),
    ("open the calculator", "Calculadora"), ("abre photos", "Fotos"),
])
def test_a_listed_name_said_by_another_of_its_names_opens_with_no_mark(tmp_path: Path, monkeypatch, said: str,
                                                                      app: str) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": app})])
    step = mind.decide(1, said)
    assert step["arguments"]["appId"] == app and "unnamed" not in step and _not_run(mind) == []


def test_another_name_said_with_another_installed_name_is_held_as_before(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "Bloc de notas"}), _call("app_open", {"appId": "Spotify"})])
    step = mind.decide(1, "abre spotify, no el notepad")
    assert step["arguments"]["appId"] == "Spotify" and len(_not_run(mind)) == 1
