"""CALC4 (LECTOR_CALC2 §3; CALC1: VIVO53 C1-C5, X4, «abre algo para hacer cuentas» → app_open {appId: "Calculator"}
opened the Calculadora with no card 5 of 5). The core reads the Start catalog when it starts; that read failed on a fresh
profile and the mind was configured with no installed list (applicationCatalog verified false, names []). CALC2 reads it
again for up to ~6.5 min, but until a verified list reaches the mind (or for the whole session if every read fails)
«said_app» judged an appId only when it was on the list or the data gave it a name of that list (_listed_as): with no list
every name ran, while the core, which can read the catalog in the opening itself, opened it. The mind also ignored
applicationCatalog.verified.

A list that is missing or came unverified does not let anything by: an app_open whose appId is not among the words of
the person, of BAXY or of the results is held and goes to the person's «sí», with the same comparison of form
(says_a_word_of, the other names of it in app_aliases.v1.json / app_places.v1.json). Nothing changes with a verified
list. No list of applications and none of words: the data the kernel reads."""
import json
from pathlib import Path

import pytest

from test_mind_final import _call, _mind, _say

NO_LIST = "Opens an application."  # what configure leaves in app_open's description with an empty applicationCatalog
LIST = ("Opens an application. Installed applications (use one of these names as appId): Bloc de notas; Calculadora; "
        "Configuración; Discord; Fotos; Spotify.")


def _with(tmp_path: Path, replies: list, description: str = NO_LIST, verified: bool | None = None):
    mind, server = _mind(tmp_path, replies)
    mind.tools = [{"type": "function", "function": {"name": "app_open", "description": description, "parameters": {
        "type": "object", "properties": {"appId": {"type": "string"}}, "required": ["appId"]}}}]
    # What configure keeps of applicationCatalog: with no list, it was not a verified one (a mind never configured, as
    # the other tests' fixture, has no catalog at all and is left as it was).
    mind.apps_unverified = description == NO_LIST if verified is None else not verified
    return mind, server


def _configured(tmp_path: Path, replies: list, catalog: dict):
    """A mind configured as the App configures it, with this applicationCatalog."""
    mind, server = _mind(tmp_path, replies)
    mind.configure({"capabilities": [{"name": "app.open", "description": "Opens an application.",
                                      "argumentsSchema": {"type": "object", "properties": {"appId": {"type": "string"}},
                                                      "required": ["appId"]}}],
                    "applicationCatalog": catalog, "lang": "es"})
    return mind, server


def _not_run(mind) -> list[dict]:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    return told


def _held(mind, step, app: str, said: str) -> None:
    told = _not_run(mind)
    assert len(told) == 1 and told[0]["appId"] == app and told[0]["error"] == "application_not_named"
    assert told[0]["theirWords"] == said
    # The same call again does not open by itself: it goes to the App for the person's «sí» (CONS1).
    assert step["kind"] == "action" and step["arguments"]["appId"] == app and "unnamed" not in step  # CONF1: no longer marked


def _ran(mind, step, app: str) -> None:
    assert step["arguments"]["appId"] == app and "unnamed" not in step and _not_run(mind) == []


# ---- no list: a name nobody said waits for the «sí» ------------------------------------------------------------------

@pytest.mark.parametrize("app", ["Calculator", "Calculadora", "calc", "Zorblax Studio"])
def test_with_no_installed_list_an_application_nobody_said_waits_for_the_yes(tmp_path: Path, monkeypatch, app: str) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    said = "abre algo para hacer cuentas"
    mind, _ = _with(tmp_path, [_call("app_open", {"appId": app, "foreground": True})] * 2)
    _held(mind, mind.decide(1, said), app, said)


@pytest.mark.parametrize("said", ["abre la calculadora", "open the calculator", "abre la calcu"])
def test_with_no_installed_list_a_calculator_they_said_runs_with_no_card(tmp_path: Path, monkeypatch, said: str) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with(tmp_path, [_call("app_open", {"appId": "Calculator"})])
    _ran(mind, mind.decide(1, said), "Calculator")


@pytest.mark.parametrize(("app", "said"), [("Notepad", "abre el bloc de notas"), ("Settings", "abre la configuración"),
                                           ("Zorblax Studio", "abre zorblax studio")])
def test_with_no_installed_list_a_name_they_said_by_another_of_its_names_runs(tmp_path: Path, monkeypatch, app: str,
                                                                             said: str) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with(tmp_path, [_call("app_open", {"appId": app})])
    _ran(mind, mind.decide(1, said), app)


def test_with_no_installed_list_a_name_baxy_offered_and_they_took_runs(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with(tmp_path, [_say("¿Quieres que abra la Calculadora?"), _call("app_open", {"appId": "Calculator"})])
    assert mind.decide(1, "necesito hacer unas cuentas")["kind"] != "action"
    _ran(mind, mind.decide(2, "sí"), "Calculator")


# ---- an unverified list does not authorize either; a verified one changes nothing ----------------------------------

def test_an_unverified_list_holds_a_name_outside_it_nobody_said(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    said = "abre algo para hacer cuentas"
    mind, _ = _with(tmp_path, [_call("app_open", {"appId": "Zorblax Studio"})] * 2, LIST, verified=False)
    _held(mind, mind.decide(1, said), "Zorblax Studio", said)


def test_a_verified_list_lets_a_name_outside_it_the_data_do_not_know_run_as_before(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with(tmp_path, [_call("app_open", {"appId": "Zorblax Studio"})], LIST, verified=True)
    _ran(mind, mind.decide(1, "abre algo para hacer cuentas"), "Zorblax Studio")


@pytest.mark.parametrize("verified", [True, False])
def test_a_listed_name_nobody_said_is_held_with_either_list(tmp_path: Path, monkeypatch, verified: bool) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    said = "abre algo para hacer cuentas"
    mind, _ = _with(tmp_path, [_call("app_open", {"appId": "Calculadora"})] * 2, LIST, verified=verified)
    _held(mind, mind.decide(1, said), "Calculadora", said)


# ---- configure keeps applicationCatalog.verified ---------------------------------------------------------------------

@pytest.mark.parametrize("catalog", [{"version": 1, "verified": False, "complete": False, "names": []},
                                     {"version": 1, "verified": False, "complete": False, "names": ["Calculadora"]},
                                     {"names": ["Calculadora"]}])
def test_configured_with_no_verified_list_an_unnamed_opening_waits_for_the_yes(tmp_path: Path, monkeypatch,
                                                                                catalog: dict) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    said = "abre algo para hacer cuentas"
    mind, _ = _configured(tmp_path, [_call("app_open", {"appId": "Zorblax Studio"})] * 2, catalog)
    _held(mind, mind.decide(1, said), "Zorblax Studio", said)


def test_configured_with_a_verified_list_an_unknown_name_runs_as_before(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _configured(tmp_path, [_call("app_open", {"appId": "Zorblax Studio"})],
                          {"version": 1, "verified": True, "complete": True, "names": ["Calculadora"]})
    _ran(mind, mind.decide(1, "abre algo para hacer cuentas"), "Zorblax Studio")


def test_a_verified_list_that_arrives_later_is_the_one_kept(tmp_path: Path, monkeypatch) -> None:
    """The App configures the mind again when the core's late read arrives (CALC2): the later verified list counts."""
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _configured(tmp_path, [_call("app_open", {"appId": "Zorblax Studio"})],
                          {"version": 1, "verified": False, "complete": False, "names": []})
    mind.configure({"capabilities": [{"name": "app.open", "description": "Opens an application.",
                                      "argumentsSchema": {"type": "object", "properties": {"appId": {"type": "string"}},
                                                      "required": ["appId"]}}],
                    "applicationCatalog": {"version": 1, "verified": True, "complete": True, "names": ["Calculadora"]},
                    "lang": "es"})
    _ran(mind, mind.decide(1, "abre algo para hacer cuentas"), "Zorblax Studio")


# ---- revisión: one word of another name of it is no name said; closing does not change ------------------------------

@pytest.mark.parametrize(("app", "said"), [("Calculator", "en Windows tengo que hacer unas cuentas"),
                                           ("Calculator", "abre lo de microsoft para hacer cuentas"),
                                           ("Opera", "abre el navegador")])
def test_with_no_installed_list_one_word_of_another_name_of_it_is_no_name_said(tmp_path: Path, monkeypatch, app: str,
                                                                               said: str) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with(tmp_path, [_call("app_open", {"appId": app})] * 2)
    _held(mind, mind.decide(1, said), app, said)


def test_with_no_installed_list_closing_runs_as_before(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Calculator"})])
    mind.apps_unverified = True
    mind.tools = [{"type": "function", "function": {"name": "app_close", "description": "Closes an application.",
                                                    "parameters": {"type": "object", "properties": {
                                                        "appId": {"type": "string"}}, "required": ["appId"]}}}]
    step = mind.decide(1, "cierra lo de hacer cuentas")
    assert step["arguments"]["appId"] == "Calculator" and _not_run(mind) == []


def test_a_mind_never_configured_judges_as_before(tmp_path: Path, monkeypatch) -> None:
    """The other tests' fixture: no catalog.configure at all, so no word on the list either way (the App always sends
    one before the first turn, with its verified mark)."""
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call("app_open", {"appId": "Zorblax Studio"})])
    mind.tools = [{"type": "function", "function": {"name": "app_open", "description": NO_LIST, "parameters": {
        "type": "object", "properties": {"appId": {"type": "string"}}, "required": ["appId"]}}}]
    _ran(mind, mind.decide(1, "abre algo para hacer cuentas"), "Zorblax Studio")


def test_configured_with_a_verified_list_that_is_empty_an_unnamed_opening_waits_for_the_yes(tmp_path: Path,
                                                                                            monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    said = "abre algo para hacer cuentas"
    mind, _ = _configured(tmp_path, [_call("app_open", {"appId": "Calculator"})] * 2,
                          {"version": 1, "verified": True, "complete": True, "names": []})
    _held(mind, mind.decide(1, said), "Calculator", said)
