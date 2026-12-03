"""memoria-baxy (01-12): a memory_recall that finds none of the person's memories still brings what BAXY knows of itself
(``baxy``: version, repository, website, its manual). ``empty_lookup`` told the model that read «no trae nada»; with that
data it did bring something, and the note would push the answer about BAXY towards «no lo sé»."""
import json

from baxy_mind.answer_check import check

ASKED = "¿cuál es tu repositorio?"
BAXY = {"version": "1.5.9", "repository": "https://github.com/REDSOULTM/BAXY", "website": "https://baxy.app",
        "about": "BAXY maneja tu PC con Windows contigo."}


def _read(**extra: object) -> dict:
    observation = {"status": "failed", "error": "memory_none", **extra}
    return {"op": "memory.recall", "tool": "memory_recall", "arguments": {"scope": "all"},
            "observation": json.dumps(observation), "outcome": "failed"}


def _rules(answer: str, receipt: dict) -> list[str]:
    session = [("memory.recall", True, True)]
    return [f["rule"] for f in check(answer, ASKED, [receipt], session) if f["rule"] == "empty_lookup"]


def test_a_recall_with_no_memories_but_baxy_s_own_data_is_not_an_empty_lookup() -> None:
    assert _rules("Mi repositorio es https://github.com/REDSOULTM/BAXY.", _read(baxy=BAXY)) == []


def test_a_recall_with_nothing_at_all_is_still_an_empty_lookup() -> None:
    assert _rules("No tengo nada guardado.", _read()) == ["empty_lookup"]
