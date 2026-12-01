r"""LEYSET1B: writes src/baxy_mind/data/setting_names.v1.json, the names aid «said_setting» (Mind._unsaid_setting) weighs
the person's words against in Normal mode, derived from the data of the system with the fixed rules below and none
written by hand:

- the setting's rows in Ajustes, as OwnBrakes.cs gives them (src/Baxy.App/OwnBrakes.cs: «Brakes» — the names the App
  itself weighs the person's words against, and the row its card shows —, «Others», and for the values «Profiles» and
  «Values»), each in Spanish and in English, whole; the first of «Brakes»'s names is the Spanish one;
- the words of its id («accessible_mode» → «accessible mode»), whole;
- each example of a request in the tool's description, whole, for the setting whose id, row or item words it has, if
  only one (an example with none, as «cállate pero sigue por escrito», names none);
- the words the tool's description says that setting by (baxy.settings.set in tool_descriptions.en.v1.json and
  .en_only.v1.json, what the model reads to know what each setting is): the description lists the settings one after
  another, split here at «, » and « or » outside parentheses («its voice (off: BAXY stops speaking aloud …), its overlay
  (the small window in a corner …), …»); each item goes to the setting with the most words of its id, then of its row,
  in it (if only one), and the words of four letters or more inside its parentheses that no other item and no other part
  of the description has, and that at most one in fifty of the other tools' descriptions use, are names of that setting,
  one by one («corner», «contrast», «aloud»). These rules are a choice (the threshold, the lengths, the splits): some
  words that do not name the setting come in («rules», «answers» for the language; «small», «behind» for the overlay),
  and they let the model's call by at the first.

Nothing here reads what a person meant: a name only lets the model's own call by. In Normal mode a setting none of whose
names is in their words goes to the person's «sí» (NativeTurnLoop.SettingNotNamedCause); in Bypass the mind weighs SET159's
list (setting_names_sin_frenos.v1.json) instead. Run it after a change to OwnBrakes.cs or to the description;
tests/test_mind_ajuste_dicho.py::test_the_names_are_the_data_s fails while the JSON and this differ.

Usage: py scripts/setting_names.py [--check]
"""
from __future__ import annotations

import json
import re
import sys
import unicodedata
from collections import Counter
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
BRAKES = ROOT / "src" / "Baxy.App" / "OwnBrakes.cs"
DESCRIPTIONS = [ROOT / "src" / "baxy_mind" / "data" / f"tool_descriptions.{side}.v1.json" for side in ("en", "en_only")]
OUT = ROOT / "src" / "baxy_mind" / "data" / "setting_names.v1.json"
OPERATION = "baxy.settings.set"

ABOUT = ("LEYSET1B, aid «said_setting» (Mind._unsaid_setting), Normal mode: what each of BAXY's own settings "
         "(baxy.settings.set) is called, derived by scripts/setting_names.py from the data of the system: its rows in "
         "Ajustes as OwnBrakes.cs gives them (es, en), the words of its id, the examples of the tool's description that "
         "name it, whole, and the words of four letters or more inside the description's parentheses for that setting "
         "that no other of its items has and at most one in fifty other tools' descriptions use. A setting is said when "
         "every word of three letters or more of one of its names is alike a word the person said (or BAXY said and they "
         "heard). «values»: for the settings whose value is a name of its own (language, tool profile, proposals), the "
         "names of each value count as the setting said. A name only lets a call by: nothing here reads what the person "
         "meant; a setting none of whose names is among their words waits for their «sí». Do not edit by hand: run the "
         "script.")


def _fold(text: str) -> str:
    return "".join(c for c in unicodedata.normalize("NFD", text.lower()) if unicodedata.category(c) != "Mn")


def _words(text: str) -> list[str]:
    return re.findall(r"[^\W_]+", _fold(text))


def _strings(text: str) -> list[str]:
    return re.findall(r'"((?:[^"\\]|\\.)*)"', text)


def _rows(source: str) -> tuple[dict[str, tuple[list[str], list[str]]], dict[str, tuple[str, str]]]:
    """The rows OwnBrakes.cs gives each setting ({id: (es names, en names)}) and each value ({value: (es, en)})."""
    consts = dict(re.findall(r'internal const string (\w+) = "([^"]*)";', source))
    rows: dict[str, tuple[list[str], list[str]]] = {}
    values: dict[str, tuple[str, str]] = {}

    def block(name: str) -> str:
        start = source.index(f"> {name} =")
        return source[start:source.index("};", start)]


    for match in re.finditer(r'\[(?:"(\w+)"|(\w+))\]\s*=\s*\(', block("Brakes")):
        key = match.group(1) or consts[match.group(2)]
        body = block("Brakes")[match.end():]
        body = body[:body.index("),")]
        names = re.search(r"\[(.*?)\]", body, re.S)
        listed = _strings(names.group(1)) if names else []
        rest = _strings(body[names.end():] if names else body)
        es, en = (rest + ["", ""])[:2]
        # The names list holds the Spanish name first, then its English ones (Bypass: «Sin frenos», «Bypass», «No brakes»).
        rows[key] = ([listed[0], es] if listed else [es], [*listed[1:], en])
    for name in ("Others", "Profiles", "Values"):
        for match in re.finditer(r'\[(?:"(\w+)"|(\w+))\]\s*=\s*\(\s*"((?:[^"\\]|\\.)*)"\s*,\s*"((?:[^"\\]|\\.)*)"\s*\)',
                                 block(name)):
            key = match.group(1) or consts[match.group(2)]
            if name == "Others":
                rows[key] = ([match.group(3)], [match.group(4)])
            else:
                values[key] = (match.group(3), match.group(4))
    return rows, values


def _items(description: str) -> tuple[list[str], str]:
    """The items of the description's list of settings, and the rest of the description (head, uses, examples)."""
    head, _, body = description.partition(": ")
    body, cut, tail = body.partition(". Do not use when:")
    tail = tail.split("Examples:")[0]
    items, depth, start = [], 0, 0
    for at, char in enumerate(body):
        depth += {"(": 1, ")": -1}.get(char, 0)
        if depth:
            continue
        for sep in (", ", " or "):
            if body.startswith(sep, at):
                items.append(body[start:at])
                start = at + len(sep)
    items.append(body[start:])
    return [item.strip() for item in items if item.strip()], head + cut + tail


def _owner(item: str, ids: dict[str, set[str]], said: dict[str, set[str]]) -> str | None:
    """The setting an item of the description says, outside its parentheses: the one with the most words of its id in
    it (the description calls each setting by its id: «its overlay», «the accessible mode»), then of its row; if only one."""
    words = set(_words(re.sub(r"\([^()]*\)", " ", item)))
    score = {setting: (len(words & ids[setting]), len(words & said[setting])) for setting in said}
    best = max(score.values(), default=(0, 0))
    owners = [setting for setting, n in score.items() if n == best]
    return owners[0] if best > (0, 0) and len(owners) == 1 else None


def _gloss(item: str) -> list[str]:
    """What an item of the description says its setting is: the words inside its parentheses."""
    return [word for inside in re.findall(r"\(([^()]*)\)", item) for word in _words(inside)]


def _examples(description: str) -> list[str]:
    """The description's own examples of a request («silencia tu voz», «hide the overlay»)."""
    return re.findall(r"«([^»]*)»", description.partition("Examples:")[2])


def _example_owner(example: str, named: dict[str, set[str]], items: dict[str, set[str]]) -> str | None:
    """The setting an example asks for: the one with the most of its id and row words in it, then of the words of its
    item of the description (the same words); if only one."""
    words = {w for w in _words(example) if len(w) >= 3}
    score = {setting: (len(words & named[setting]), len(words & items.get(setting, set()))) for setting in named}
    best = max(score.values(), default=(0, 0))
    owners = [setting for setting, n in score.items() if n == best]
    return owners[0] if best > (0, 0) and len(owners) == 1 else None


def generate() -> dict:
    rows, values = _rows(BRAKES.read_text(encoding="utf-8"))
    ids = {setting: " ".join(setting.split("_")) for setting in rows}
    id_words = {setting: {w for w in _words(ids[setting]) if len(w) >= 3} for setting in rows}
    said = {setting: {w for w in _words(" ".join(rows[setting][0] + rows[setting][1])) if len(w) >= 3}
            for setting in rows}
    gloss: dict[str, list[str]] = {setting: [] for setting in rows}
    examples: dict[str, list[str]] = {setting: [] for setting in rows}
    catalogs = [json.loads(path.read_text(encoding="utf-8"))["tools"] for path in DESCRIPTIONS]
    # A word that more than one in fifty of the other tools' descriptions also use, in either language of the harness
    # («that», «while», «more»), says nothing of one setting.
    common = [Counter(w for name, text in tools.items() if name != OPERATION and isinstance(text, str)
                      for w in set(_words(text))) for tools in catalogs]
    rare = {w for tools in catalogs for w in _words(tools[OPERATION])
            if all(count[w] <= len(tools) / 50 for count, tools in zip(common, catalogs))}
    for tools in catalogs:
        items, rest = _items(tools[OPERATION])
        elsewhere = set(_words(rest))
        owned = [(item, _owner(item, id_words, said)) for item in items]
        item_words: dict[str, set[str]] = {}
        for item, owner in owned:
            if owner is not None:
                item_words.setdefault(owner, set()).update(w for w in _words(item) if len(w) >= 4)
        # Each example of the description, whole, is a name of the setting it asks for.
        for example in _examples(tools[OPERATION]):
            owner = _example_owner(example, {k: said[k] | id_words[k] for k in rows}, item_words)
            if owner is not None and example not in examples[owner]:
                examples[owner].append(example)
        for at, (item, owner) in enumerate(owned):
            if owner is None:
                continue
            others = {w for k, (other, _) in enumerate(owned) if k != at for w in _words(other)}
            # A value's own name counts for that value only («values»).
            for word in _gloss(item):
                if len(word) >= 4 and word in rare and word not in others | elsewhere | set(values) \
                        and word not in said[owner] | id_words[owner] and word not in gloss[owner]:
                    gloss[owner].append(word)
    settings = {}
    for setting in sorted(rows):
        es, en = rows[setting]
        # The examples of the Spanish harness's description are Spanish; those of the English one, English.
        spanish = [e for e in examples[setting] if e in _examples(catalogs[0][OPERATION])]
        settings[setting] = {"es": list(dict.fromkeys([*(n for n in es if n), *spanish])),
                             "en": list(dict.fromkeys([*(n for n in en if n), ids[setting], *gloss[setting],
                                                       *(e for e in examples[setting] if e not in spanish)]))}
    value_names = {value: list(dict.fromkeys([es, en, value])) for value, (es, en) in values.items()
                   if value not in ("on", "off")}
    return {"about": ABOUT, "settings": settings, "values": value_names}


def render(data: dict) -> str:
    lines = ["{", f'  "about": {json.dumps(data["about"], ensure_ascii=False)},', '  "settings": {']
    keys = list(data["settings"])
    for at, key in enumerate(keys):
        lines.append(f'    {json.dumps(key)}: {json.dumps(data["settings"][key], ensure_ascii=False)}'
                     + ("," if at < len(keys) - 1 else ""))
    lines += ["  },", '  "values": {']
    keys = list(data["values"])
    for at, key in enumerate(keys):
        lines.append(f'    {json.dumps(key)}: {json.dumps(data["values"][key], ensure_ascii=False)}'
                     + ("," if at < len(keys) - 1 else ""))
    lines += ["  }", "}", ""]
    return "\n".join(lines)


def main() -> int:
    text = render(generate())
    if "--check" in sys.argv[1:]:
        same = OUT.read_text(encoding="utf-8") == text
        print("setting_names.v1.json is what the script writes" if same else
              "setting_names.v1.json differs from what scripts/setting_names.py writes: run it")
        return 0 if same else 1
    OUT.write_text(text, encoding="utf-8", newline="\n")
    print(f"wrote {OUT.relative_to(ROOT)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
