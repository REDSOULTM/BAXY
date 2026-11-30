"""Writes the catalogs the tests read from catalog.configure.json files the App sent, from a bench run or a profile of its
own (BAXY_RENEW_TRACE_DIR, an isolated BAXY_DATA), never the installed BAXY's: nothing of the person goes in (no
descriptions, no applications or games, no behavior or language), only what the catalog itself sets.
- tests/fixtures/catalog_capabilities.v1.json: each capability's name and argumentsSchema, and those of the ones the App
  withheld. Run it again when ProductCatalog changes; CatalogCapabilitiesFixtureTests (tests/Baxy.Kernel.Tests) and
  tests/test_external_model_nulos.py say when.
- tests/fixtures/catalog_vivo.v1.json (--vivo): catalogs of live profiles as the mind reads them (name, argumentsSchema,
  group, risk and confirms of each capability; each withheld one's name, title and whole capability; memoryOff), for
  the hash of what the 4B reads.
Usage: py -I scripts/catalogo_fixture.py <catalog.configure.json>
       py -I scripts/catalogo_fixture.py --vivo <profile>=<catalog.configure.json> ..."""
import json
import sys
from pathlib import Path

FIXTURES = Path(__file__).resolve().parents[1] / "tests" / "fixtures"
KEPT = ("name", "argumentsSchema", "group", "risk", "confirms")


def _write(name: str, kept: dict) -> None:
    (FIXTURES / name).write_bytes((json.dumps(kept, ensure_ascii=False, indent=1) + "\n").encode("utf-8"))


def _read(path: str) -> dict:
    return json.loads(Path(path).read_text(encoding="utf-8"))


def capabilities(path: str) -> None:
    sent = _read(path)
    _write("catalog_capabilities.v1.json", {
        "type": "catalog.configure",
        "capabilities": [{"name": c["name"], "argumentsSchema": c["argumentsSchema"]} for c in sent["capabilities"]],
        # What the App withheld (a tool profile, the memory switch) comes as a stub with the whole capability beside it.
        "withheld": [{"name": w["name"], "argumentsSchema": w["whole"]["argumentsSchema"]}
                     for w in sent.get("withheld") or [] if isinstance(w, dict) and isinstance(w.get("whole"), dict)]})


def _capability(capability: dict) -> dict:
    return {key: capability[key] for key in KEPT if key in capability}


def live(profiles: list[str]) -> None:
    kept = {}
    for profile in profiles:
        name, _, path = profile.partition("=")
        sent = _read(path)
        catalog = {"capabilities": [_capability(c) for c in sent["capabilities"]],
                   "withheld": [{"name": w["name"], "title": w.get("title"),
                                 **({"whole": _capability(w["whole"])} if isinstance(w.get("whole"), dict) else {})}
                                for w in sent.get("withheld") or [] if isinstance(w, dict)]}
        if "memoryOff" in sent:
            catalog["memoryOff"] = sent["memoryOff"]
        kept[name] = catalog
    _write("catalog_vivo.v1.json", kept)


if __name__ == "__main__":
    if sys.argv[1] == "--vivo":
        live(sys.argv[2:])
    else:
        capabilities(sys.argv[1])
