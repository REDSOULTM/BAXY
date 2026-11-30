"""VOZ39B: installing the voice from the repository must leave a recognizer that hears, with no manual step.

Shape checks only (nothing is downloaded): every script the manifest and the scripts inventory cite exists, the
environment variable the manifest declares for the recognizer is the one voice.py reads, and the script that brings
the recognizer pins the bundle the manifest names (URL and SHA-256) and says so where a person stuck without
a recognizer will look (the manifest's repair text and bootstrap.ps1's exit message).
"""

from __future__ import annotations

import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
MANIFEST = ROOT / "assets.manifest.json"
INVENTORY = (
    ROOT / "documentacion" / "01_ARQUITECTURA" / "GUIA_AGENTES_IA" / "06_INVENTARIO_DE_SCRIPTS_Y_GATES.md"
)
BOOTSTRAP = ROOT / "scripts" / "bootstrap.ps1"
INSTALLER = ROOT / "scripts" / "voice" / "instalar_reconocedor.ps1"
VOICE = ROOT / "src" / "baxy_mind" / "voice.py"


def _text(path: Path) -> str:
    return path.read_text(encoding="utf-8")


def _script_names_under_scripts() -> set[str]:
    return {p.name for p in (ROOT / "scripts").rglob("*.ps1")}


def _runtime_section(inventory: str) -> str:
    # Only the runtime/voice section: other sections cite scripts that live outside scripts/ (not this case).
    start = inventory.index("## Dependencias y runtime mind")
    section = inventory[start:].split("\n## ", 2)[0]
    # A row marked «privado» is a script the public repository does not ship on purpose.
    return "\n".join(line for line in section.splitlines() if "privado" not in line)


def _manifest() -> dict:
    return json.loads(_text(MANIFEST))


def _bundle_name() -> str:
    candidates = _manifest()["assets"]["stt_parakeet"]["candidates"]
    return candidates[0].replace("\\", "/").rsplit("/", 1)[-1]


def test_every_script_the_manifest_and_the_inventory_cite_exists() -> None:
    names = _script_names_under_scripts()
    cited: list[tuple[str, str]] = []
    for match in re.finditer(r"scripts[/\\]+((?:[\w.\-]+[/\\]+)*[\w.\-]+\.ps1)", _text(MANIFEST)):
        cited.append(("assets.manifest.json", match.group(1).replace("\\", "/").rsplit("/", 1)[-1]))
    for match in re.finditer(r"`((?:[\w.\-]+[/\\])*[\w.\-]+\.ps1)`", _runtime_section(_text(INVENTORY))):
        cited.append(("06_INVENTARIO", match.group(1).replace("\\", "/").rsplit("/", 1)[-1]))
    assert cited, "the check found nothing to check"
    missing = sorted({f"{where}: {name}" for where, name in cited if name not in names})
    assert not missing, f"cited scripts that do not exist: {missing}"


def test_manifest_variable_for_the_recognizer_is_the_one_voice_reads() -> None:
    declared = _manifest()["assets"]["stt_parakeet"]["environment"]
    assert re.search(rf"environ\.get\(\s*[\"']{re.escape(declared)}[\"']", _text(VOICE)), (
        f"assets.manifest.json declares {declared} for stt_parakeet but voice.py does not read it"
    )


def test_installer_pins_the_bundle_the_manifest_names() -> None:
    assert INSTALLER.is_file(), "scripts/voice/instalar_reconocedor.ps1 does not exist"
    script = _text(INSTALLER)
    bundle = _bundle_name()
    assert bundle in script, "the script does not name the bundle the manifest names"
    urls = re.findall(r"https://[^\s'\"]+", script)
    assert any(url.endswith(f"/{bundle}.tar.bz2") for url in urls), f"no pinned URL for {bundle}.tar.bz2: {urls}"
    assert re.search(r"\$sha256\s*=\s*'[0-9a-f]{64}'", script), "the bundle SHA-256 is not pinned"
    for required in _manifest()["assets"]["stt_parakeet"]["required_files"]:
        assert required in script, f"the script does not check {required} after extracting"
    assert "-Destination" in script or "$Destination" in script


def test_installer_checks_the_hash_before_extracting_and_stays_inside_destination() -> None:
    script = _text(INSTALLER)
    assert script.index("Get-FileHash") < script.index("$pyCommand ="), "the hash must be checked before extracting"
    assert "Remove-Item" in script, "a failed or partial download must be cleaned up"
    assert "LOCALAPPDATA" not in script, "nothing may default to or write into the profile"


def test_the_ways_out_of_a_missing_recognizer_name_the_script() -> None:
    repair = _manifest()["assets"]["stt_parakeet"]["repair"]
    assert "instalar_reconocedor.ps1" in repair
    assert "instalar_reconocedor.ps1" in _text(BOOTSTRAP)
