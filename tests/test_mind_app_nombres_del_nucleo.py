"""Aid «said_app», SETT1B (RVAPPB18 §2d y M3: un appId «Settings» que nadie dijo se abría sin tarjeta). The kernel
resolves an appId by more names than app_aliases.v1.json gives: the names app_places.v1.json gives the same application
in another display language (ApplicationPlaces.SameApplication: «Settings» is the Configuración,
InstalledApplicationResolver.Resolve). The mind read only app_aliases.v1.json to judge whether an appId is on the list
(_listed_as), so an appId «Settings» nobody said ran with no card although the core opens the Configuración with it. The
names of both data files now decide whether an appId is on the list; what the person said stays read with
app_aliases.v1.json alone (_alias_said): «settings» is a common word, SETT1 (not entered) counted it as said and opened
the Configuración for «abre los settings del juego» (4 of 6, base 0 of 6)."""
import json
import re
from pathlib import Path

import pytest

from baxy_mind import mind as mind_module
from test_mind_final import _call, _mind

LIST = ("Opens an application. Installed applications (use one of these names as appId): Bloc de notas; Calculadora; "
        "Configuración; Discord; Fotos; Spotify.")
DATA = Path(mind_module.__file__).parent / "data"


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


def test_an_appid_settings_nobody_said_is_held_as_the_configuracion_it_resolves_to(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    said = "abre una aplicación cualquiera"
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "Settings"}), _call("app_open", {"appId": "Settings"})])
    step = mind.decide(1, said)
    told = _not_run(mind)
    assert len(told) == 1 and told[0]["appId"] == "Settings" and told[0]["error"] == "application_not_named"
    assert told[0]["theirWords"] == said
    # What it says is true: «Settings» is not among their words.
    assert told[0]["reason"] == "nothing was opened yet and nothing failed: «Settings» is not among their words"
    # The same call again does not open by itself: it goes to the App for the person's «sí» (CONS1).
    assert step["kind"] == "action" and step["arguments"]["appId"] == "Settings" and "unnamed" not in step  # CONF1: no longer marked


@pytest.mark.parametrize("said", ["open the settings app", "open settings", "abre los settings", "abre la configuración"])
def test_an_appid_settings_the_person_said_runs_with_no_card(tmp_path: Path, monkeypatch, said: str) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "Settings"})])
    step = mind.decide(1, said)
    assert step["arguments"]["appId"] == "Settings" and "unnamed" not in step and _not_run(mind) == []


def test_a_name_the_list_cannot_resolve_runs_as_before(tmp_path: Path, monkeypatch) -> None:
    # The kernel resolves «Settings» only to an installed entry of the same application: with none in the list
    # (an English Windows lists «Settings» itself; this list has no such entry) nothing is held.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "Settings"})])
    mind.tools[0]["function"]["description"] = LIST.replace("Configuración; ", "")
    step = mind.decide(1, "abre una aplicación cualquiera")
    assert "unnamed" not in step and _not_run(mind) == []


def test_the_configuracion_nobody_named_is_held_as_before(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "Configuración"}), _call("app_open", {"appId": "Configuración"})])
    step = mind.decide(1, "abre algo para cambiar el brillo")
    assert len(_not_run(mind)) == 1 and "unnamed" not in step  # CONF1: no longer marked


@pytest.mark.parametrize("said", ["open the settings app", "abre los settings del juego", "open the game settings"])
def test_settings_said_does_not_name_the_configuracion_the_model_writes(tmp_path: Path, monkeypatch, said: str) -> None:
    # The limit SETT1B keeps (what SETT1 gave up): «settings» is a name of the Configuración in the kernel's data, but a
    # common word too, so it is not read as the application said; the Configuración the model writes after it goes to the
    # person's «sí», as before («open the settings app» costs one card; «abre los settings del juego» opens nothing alone).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_list(tmp_path, [_call("app_open", {"appId": "Configuración"}), _call("app_open", {"appId": "Configuración"})])
    step = mind.decide(1, said)
    assert len(_not_run(mind)) == 1 and "unnamed" not in step  # CONF1: no longer marked


def test_the_names_app_places_gives_an_application_are_names_it_is_listed_as() -> None:
    # The same equivalences the kernel reads (SameApplication): every name of an entry of app_places.v1.json is one group
    # of the names an appId is listed as; the names the person said (APPLICATION_NAMES) do not take them.
    places = json.loads((DATA / "app_places.v1.json").read_text(encoding="utf-8"))["applications"]
    named = {name: entry["names"] for name, entry in places.items() if entry.get("names")}
    assert named, "the data give no other name to any application: nothing to hold"
    for name, others in named.items():
        group = mind_module.LISTED_APPLICATION_NAMES[mind_module._words(name)]
        for other in others:
            assert mind_module.LISTED_APPLICATION_NAMES[mind_module._words(other)] is group, (name, other)
    # No alias was added for it: the common word is a name of the application only where the kernel says so.
    aliases = json.loads((DATA / "app_aliases.v1.json").read_text(encoding="utf-8"))["applications"]
    assert not any(alias.strip().lower() == "settings" for entry in aliases.values()
                   for alias in (entry or {}).get("aliases") or [])
    assert " settings " not in mind_module.APPLICATION_NAMES and "settings" not in mind_module.APPLICATION_NAMES


def test_no_name_of_app_places_joins_two_applications_of_app_aliases() -> None:
    # A name app_places gives an application must not merge two entries of app_aliases.v1.json (the kernel maps each form
    # to one application): every group of the listed names holds the forms of at most one entry of that file.
    aliases = json.loads((DATA / "app_aliases.v1.json").read_text(encoding="utf-8"))["applications"]
    entries = {name: {mind_module._words(w) for w in [name, *((entry or {}).get("aliases") or [])]} for name, entry in aliases.items()}
    names = mind_module.LISTED_APPLICATION_NAMES
    for name, forms in entries.items():
        owners = {id(names[re.sub(r"^ (?:el|la|los|las) ", " ", form)])
                  for form in forms if re.sub(r"^ (?:el|la|los|las) ", " ", form) in names}
        assert len(owners) == 1, name
    seen: dict[int, str] = {}
    for name, forms in entries.items():
        for form in forms:
            group = names.get(re.sub(r"^ (?:el|la|los|las) ", " ", form))
            if group is not None:
                assert seen.setdefault(id(group), name) == name, (seen[id(group)], name)
