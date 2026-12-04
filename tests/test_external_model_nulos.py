"""API1 (filas 4-6 de la tabla de la App, 21-11): with a model by API, a click came refused. The catalog's ``consequence``
of input.visible.click is ``{"type": ["null", "string"], "enum": [null, "irreversible", "overwrite"]}`` and required; the
mind takes "null" out of every type to save prefix (_model_schema, bd6a4ba34), so what an API read was
``{"type": "string", "enum": [null, ...]}``: a plain click (null) had no valid value, and Claude wrote the text "null" or
left it out (CLI3: 8 and 2 of 10, invalid_arguments). The 4B never saw it: llama-server builds its grammar from the list.

The mind, when its server renders no template (the translator to an API or to Ollama: Mind._no_template), keeps "null"
in the type of every argument the catalog lets be null, list or no list (review RVAPI, H4-H5: task.update's ``due`` on any
change of a task with no date, memory.forget's ``selector`` for «forget everything»), and each route of the translator
sends that schema as it is. With the factory's llama-server it shows the 4B the tools exactly as before, byte for byte.

The catalog is the App's own (tests/fixtures/catalog_capabilities.v1.json: the name and argumentsSchema of each
capability of the catalog.configure.json BAXY 1.5.7 sent in a bench run, and of the ones it withheld; nothing else of it).
It is written by scripts/catalogo_fixture.py and held to ProductCatalog by CatalogCapabilitiesFixtureTests
(tests/Baxy.Kernel.Tests) and, here, to tests/fixtures/wire_names.v1.json, which WireNamesTests holds to it."""
import copy
import hashlib
import json
import os
import subprocess
import sys
from pathlib import Path

import pytest

from baxy_mind import external_model, harness_language
from test_mind_cli3_historial import FACTORY, _empty, _read_format
from test_mind_prefill import _mind

REPO = Path(__file__).resolve().parents[1]
CATALOG = REPO / "tests" / "fixtures" / "catalog_capabilities.v1.json"
WIRE_NAMES = REPO / "tests" / "fixtures" / "wire_names.v1.json"
LIVE = REPO / "tests" / "fixtures" / "catalog_vivo.v1.json"


@pytest.fixture(autouse=True)
def _language_as_it_was():
    # The catalog's «lang» sets the harness's language for the whole process (Mind.use_language): put back after each test.
    before = harness_language.current()
    yield
    harness_language.use(before)


@pytest.fixture(autouse=True)
def _no_aids_setting(monkeypatch: pytest.MonkeyPatch) -> None:
    # BAXY_AYUDAS changes descriptions and the system text (mind._aid_on): the product's default, whatever the shell has.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)


def _fixture() -> dict:
    return json.loads(CATALOG.read_text(encoding="utf-8"))


def _catalog(lang: str = "es") -> dict:
    return {"type": "catalog.configure", "capabilities": _fixture()["capabilities"], "lang": lang}


def _configured(tmp_path: Path, monkeypatch: pytest.MonkeyPatch, lang: str = "es"):
    mind, server = _mind(tmp_path, [], monkeypatch)
    mind.configure(_catalog(lang))
    return mind, server


def _tools(tmp_path: Path, monkeypatch: pytest.MonkeyPatch, lang: str = "es") -> list[dict]:
    return _configured(tmp_path, monkeypatch, lang)[0].tools


def _nullable_by_list(schema: dict, path: tuple = ()) -> list[tuple]:
    """Where a schema lists null among its values: the path of each such property, at any depth."""
    found = []
    for name, prop in (schema.get("properties") or {}).items():
        if not isinstance(prop, dict):
            continue
        here = path + ("properties", name)
        if isinstance(prop.get("enum"), list) and None in prop["enum"]:
            found.append(here)
        found += _nullable_by_list(prop, here)
        if isinstance(prop.get("items"), dict):
            found += _nullable_by_list(prop["items"], here + ("items",))
    return found


def _nullable_by_type(schema: dict, path: tuple = ()) -> list[tuple]:
    """Where the catalog lets a value be null by its type: the path of each such property, at any depth."""
    found = []
    for name, prop in (schema.get("properties") or {}).items():
        if not isinstance(prop, dict):
            continue
        here = path + ("properties", name)
        if "null" in _kinds(prop):
            found.append(here)
        found += _nullable_by_type(prop, here)
        if isinstance(prop.get("items"), dict):
            found += _nullable_by_type(prop["items"], here + ("items",))
    return found


def _at(schema: dict, path: tuple) -> dict | None:
    for key in path:
        if not isinstance(schema, dict) or key not in schema:
            return None
        schema = schema[key]
    return schema


def _kinds(prop: dict) -> list:
    kind = prop.get("type")
    return kind if isinstance(kind, list) else [kind]


def _sent(route: str, tools: list[dict], monkeypatch: pytest.MonkeyPatch) -> list[dict]:
    """The schema each route sends of each tool, in the mind's order."""
    body = {"messages": [{"role": "system", "content": "Eres BAXY"}, {"role": "user", "content": "haz clic en el 7"}],
            "tools": tools, "max_tokens": 64}
    if route == "anthropic":
        return [tool["input_schema"] for tool in external_model.to_request(body, None)["tools"]]
    if route == "compatible":
        sent = external_model.Compatible("https://api.example.org/v1", "", "m", "compatible").to_request(body)
        return [tool["function"]["parameters"] for tool in sent["tools"]]
    if route == "responses":
        sent = external_model.Responses("https://api.example.org/v1", "", "m", "openai").to_request(body)
        return [tool["parameters"] for tool in sent["tools"]]
    monkeypatch.setattr(external_model, "_show", lambda url, model: {})
    sent = external_model.Ollama("http://127.0.0.1:11434", "m").to_request(body)
    return [tool["function"]["parameters"] for tool in sent["tools"]]


ROUTES = ["anthropic", "compatible", "responses", "ollama"]


def test_the_fixture_holds_every_operation_of_the_catalog_in_its_order() -> None:
    # A capability added to or taken out of ProductCatalog fails here (and in WireNamesTests) until the fixture is written
    # again; CatalogCapabilitiesFixtureTests holds each argumentsSchema to it.
    fixture = _fixture()
    names = json.loads(WIRE_NAMES.read_text(encoding="utf-8"))["names"]
    withheld = [entry["name"] for entry in fixture["withheld"]]
    assert [entry["name"] for entry in fixture["capabilities"]] == [name for name in names if name not in withheld]
    assert set(withheld) <= set(names)


def test_the_catalog_has_a_required_argument_whose_list_holds_null_and_the_mind_takes_null_out_of_its_type(
        tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    # What the failure needs, read from the real catalog and not named here: a required argument whose values list null.
    tools = _tools(tmp_path, monkeypatch)
    required = [(tool["function"]["name"], path) for tool in tools
                for path in _nullable_by_list(tool["function"]["parameters"])
                if len(path) == 2 and path[1] in (tool["function"]["parameters"].get("required") or [])]
    assert required, "the catalog no longer has a required argument that lists null"
    for name, path in required:
        prop = _at(next(t for t in tools if t["function"]["name"] == name)["function"]["parameters"], path)
        assert "null" not in _kinds(prop)  # the mind's schema, as the 4B reads it


def _for_the_translator(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> list[dict]:
    """The mind's tools after the warm-up's read of a server that renders no template (the translator)."""
    mind, server = _configured(tmp_path, monkeypatch)
    _read_format(mind, server, _empty)
    return mind.tools


@pytest.mark.parametrize("route", ROUTES)
def test_every_argument_whose_list_holds_null_admits_null_in_the_schema_an_api_is_sent(
        tmp_path: Path, monkeypatch: pytest.MonkeyPatch, route: str) -> None:
    tools = _for_the_translator(tmp_path, monkeypatch)
    sent = _sent(route, tools, monkeypatch)
    assert len(sent) == len(tools)
    checked = 0
    for tool, schema in zip(tools, sent):
        for path in _nullable_by_list(tool["function"]["parameters"]):
            prop = _at(schema, path)
            assert "null" in _kinds(prop), (route, tool["function"]["name"], path, prop.get("type"))
            assert None in prop["enum"]
            checked += 1
    assert checked > 0


@pytest.mark.parametrize("route", ROUTES)
def test_each_route_sends_the_minds_schema_as_it_is(tmp_path: Path, monkeypatch: pytest.MonkeyPatch, route: str) -> None:
    # The translator does not mend schemas (review RVAPI2 A2: its own mending was dead once the mind's): what the mind
    # shows a model by API is what each route sends, and the mind's tools are not changed in place.
    tools = _for_the_translator(tmp_path, monkeypatch)
    original = copy.deepcopy(tools)
    sent = _sent(route, tools, monkeypatch)
    assert tools == original
    assert sent == [tool["function"]["parameters"] for tool in tools]


def _nullable_in_catalog(mind, catalog: dict | None = None) -> list[tuple[str, tuple]]:
    """Each argument the catalog lets be null by its type, as (wire name, path), where the mind shows it to the model."""
    catalog = catalog or _fixture()
    raw = {entry["name"]: entry["argumentsSchema"] for entry in catalog["capabilities"]}
    raw.update({entry["whole"]["name"]: entry["whole"]["argumentsSchema"] for entry in catalog.get("withheld") or []
                if isinstance(entry.get("whole"), dict)})
    found = []
    for tool in mind.tools:
        wire = tool["function"]["name"]
        for path in _nullable_by_type(raw.get(mind.wire_to_op.get(wire, ""), {})):
            if _at(tool["function"]["parameters"], path) is not None:  # not a constant the mind fills itself
                found.append((wire, path))
    return found


def test_with_a_server_that_renders_no_template_every_argument_the_catalog_lets_be_null_admits_null(
        tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    # The translator to an API or to Ollama: the mind keeps "null" in the type, list of values or not. Among them the
    # required ones with no list (memory.forget's selector, task.update's due, memory.correct's and
    # memory.sensitive.save's value), which a model by API could not leave null.
    mind, server = _configured(tmp_path, monkeypatch)
    _read_format(mind, server, _empty)
    nullable = _nullable_in_catalog(mind)
    required = [(wire, path) for wire, path in nullable if len(path) == 2 and path[1] in (
        next(t for t in mind.tools if t["function"]["name"] == wire)["function"]["parameters"].get("required") or [])]
    assert len(required) >= 2 and any("enum" not in _at(next(
        t for t in mind.tools if t["function"]["name"] == wire)["function"]["parameters"], path) for wire, path in required)
    for wire, path in nullable:
        prop = _at(next(t for t in mind.tools if t["function"]["name"] == wire)["function"]["parameters"], path)
        assert "null" in _kinds(prop), (wire, path, prop.get("type"))


def test_with_a_server_that_renders_no_template_nothing_but_those_types_changes(
        tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    mind, server = _configured(tmp_path, monkeypatch)
    before = copy.deepcopy(mind.tools)
    _read_format(mind, server, _empty)
    nullable = set(_nullable_in_catalog(mind))
    assert len(mind.tools) == len(before)
    for old, new in zip(before, mind.tools):
        expected = copy.deepcopy(old)
        for wire, path in nullable:
            if wire == old["function"]["name"]:
                prop = _at(expected["function"]["parameters"], path)
                if "null" not in _kinds(prop):
                    prop["type"] = [*_kinds(prop), "null"]
        assert new == expected, old["function"]["name"]


# What the 4B reads before its first turn (Mind.warm sends the system text and the tools) for this catalog, after the
# warm-up's read of the call format with the factory's llama-server: hashes taken on cand-166 b5ed0d9c1 (before the
# mind's change) by running this same test there. This is what proves that the 4B reads the same bytes after the change
# (it fails on any change of the mind that alters them, this one included); it says nothing of the translator, which the
# mind never loads (the last test).
# 1.5.11 (integración de la voz, 03-12-2026): the settings tool names two more settings, «barge_in» and «follow_up»
# (ProductCatalog, setting_names.v1.json); without those two names the bytes are the ones of cand-166 to the last
# (es e512c906fb271013, en 1224a341dad7b61c), so nothing else the 4B reads changed.
# sonidos-1511 (03-12-2026): five more, «notice_sounds», «ring_sound», «notification_sound», «start_greeting» and
# «continuous_conversation»; without those five the bytes are the ones above (es 067684d1cbf432b2, en 32d5a497008ef9b2).
PREFIX_4B = {"es": "8450c6cf8d7e916b", "en": "c6a8f37b751c6f71"}


@pytest.mark.parametrize("read", list(FACTORY))
@pytest.mark.parametrize("lang", ["es", "en"])
def test_what_the_4b_reads_is_the_same_byte_for_byte(tmp_path: Path, monkeypatch: pytest.MonkeyPatch, lang: str,
                                                     read: str) -> None:
    mind, server = _configured(tmp_path, monkeypatch, lang)
    if FACTORY[read] is not None:
        _read_format(mind, server, FACTORY[read])
    warm = json.dumps({"messages": [{"role": "system", "content": mind._system()}], "tools": mind.tools},
                      ensure_ascii=False, separators=(",", ":"))
    assert hashlib.sha256(warm.encode("utf-8")).hexdigest()[:16] == PREFIX_4B[lang]


def test_a_tool_turned_on_after_the_warm_up_keeps_null_with_the_translator(tmp_path: Path,
                                                                         monkeypatch: pytest.MonkeyPatch) -> None:
    # Mind.tool_on builds a tool whole after the warm-up (TPV7): with the translator it is shown as the catalog lets it.
    mind, server = _configured(tmp_path, monkeypatch)
    _read_format(mind, server, _empty)
    task = next(entry for entry in _fixture()["capabilities"] if entry["name"] == "task.update")
    wire = next(w for w, op in mind.wire_to_op.items() if op == "task.update")
    mind._stubs.add(wire)
    assert mind.tool_on({"name": "task.update", "argumentsSchema": task["argumentsSchema"]})
    due = next(t for t in mind.tools if t["function"]["name"] == wire)["function"]["parameters"]["properties"]["due"]
    assert "null" in _kinds(due)


def test_the_mind_never_loads_the_translator(tmp_path: Path) -> None:
    # The 4B's path is the mind and llama-server; the translator is a process of its own (python -m
    # baxy_mind.external_model), so nothing it does reaches what the 4B reads.
    code = ("import sys, baxy_mind.mind, baxy_mind.__main__; "
            "print('baxy_mind.external_model' in sys.modules)")
    out = subprocess.run([sys.executable, "-c", code], capture_output=True, text=True, cwd=REPO,
                         env={"PYTHONPATH": str(REPO / "src"), "SYSTEMROOT": os.environ.get("SYSTEMROOT", ""),
                              "LOCALAPPDATA": str(tmp_path), "PYTHONUTF8": "1"}, timeout=120)
    assert out.returncode == 0, out.stderr[-2000:]
    assert out.stdout.strip() == "False"


def test_an_early_decision_does_not_copy_the_catalogs_schemas(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    # Review RVAPI2 A1: early.set_aside deep-copies the mind's own state on each early voice decision (~256 KB more with
    # the catalog's schemas); they are set by the catalog and no decision writes them, as the other ones in SHARED.
    from baxy_mind.early import SHARED, set_aside
    mind, _ = _configured(tmp_path, monkeypatch)
    assert "_catalog_schemas" in SHARED
    assert "_catalog_schemas" not in set_aside(mind)


def test_a_new_catalog_leaves_nothing_of_the_one_before(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> None:
    # Review RVAPI2 A4: a schema of an earlier catalog never decides one of the next.
    mind, _ = _configured(tmp_path, monkeypatch)
    kept = [entry for entry in _fixture()["capabilities"] if entry["name"] == "task.update"]
    mind.configure({"type": "catalog.configure", "capabilities": kept, "lang": "es"})
    assert set(mind._catalog_schemas) == {tool["function"]["name"] for tool in mind.tools
                                          if mind.wire_to_op.get(tool["function"]["name"]) == "task.update"}


# Live profiles (review RVAPI2 A3), as the App sent them in the live tests of 20-11 (tests/fixtures/catalog_vivo.v1.json,
# written by scripts/catalogo_fixture.py --vivo: only what the catalog sets): vivo9_a, 61 tools with memory on and the
# rest withheld as stubs; vivo9_b, Esencial (50) with memory off and two tools withheld whole (ESE6). Hashes taken on
# cand-166 b5ed0d9c1 by running this same test there, as PREFIX_4B. 1.5.11: the fixture names «barge_in» and «follow_up»
# among the settings, as PREFIX_4B; without them each hash is cand-166's (vivo9_a 5bce3831722847f5/6496df6b0a79b8c0,
# vivo9_b da7d849e1528c782/57d795d3d7b66748).
# sonidos-1511: the same five names; without them each hash is the 1.5.11 one (vivo9_a f62f19772bf6b31c/d08be36d58cbdf4e,
# vivo9_b bbf2e54295ecb5a1/65d5d63ab90efb68).
PREFIX_4B_LIVE = {("vivo9_a", "es"): "84e28ec9b71fd230", ("vivo9_a", "en"): "23cbdcf35d254b49",
                  ("vivo9_b", "es"): "f0a21a60bfecd0c3", ("vivo9_b", "en"): "fd527f1762cefce4"}


def _live(profile: str, lang: str) -> dict:
    return {"type": "catalog.configure", **json.loads(LIVE.read_text(encoding="utf-8"))[profile], "lang": lang}


@pytest.mark.parametrize("read", list(FACTORY))
@pytest.mark.parametrize(("profile", "lang"), list(PREFIX_4B_LIVE))
def test_what_the_4b_reads_in_a_live_profile_is_the_same_byte_for_byte(
        tmp_path: Path, monkeypatch: pytest.MonkeyPatch, profile: str, lang: str, read: str) -> None:
    mind, server = _mind(tmp_path, [], monkeypatch)
    mind.configure(_live(profile, lang))
    if FACTORY[read] is not None:
        _read_format(mind, server, FACTORY[read])
    warm = json.dumps({"messages": [{"role": "system", "content": mind._system()}], "tools": mind.tools},
                      ensure_ascii=False, separators=(",", ":"))
    assert hashlib.sha256(warm.encode("utf-8")).hexdigest()[:16] == PREFIX_4B_LIVE[(profile, lang)]


@pytest.mark.parametrize("profile", ["vivo9_a", "vivo9_b"])
def test_in_a_live_profile_with_the_translator_every_argument_the_catalog_lets_be_null_admits_null(
        tmp_path: Path, monkeypatch: pytest.MonkeyPatch, profile: str) -> None:
    mind, server = _mind(tmp_path, [], monkeypatch)
    catalog = _live(profile, "es")
    mind.configure(catalog)
    _read_format(mind, server, _empty)
    nullable = _nullable_in_catalog(mind, catalog)
    assert nullable
    for wire, path in nullable:
        prop = _at(next(t for t in mind.tools if t["function"]["name"] == wire)["function"]["parameters"], path)
        assert "null" in _kinds(prop), (profile, wire, path, prop.get("type"))
