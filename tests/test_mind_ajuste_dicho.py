"""Aid «said_setting», SET159 (HELD6 familia C, 1.5.7 = d3 ×3: «pon el tema oscuro en tu ventana», a setting BAXY does
not have, became baxy_settings_set {setting: accessible_mode, value: on} 3 of 3, said done «para que sea menos
cansado»). Only the form is compared, as «said_app» compares an application: none of the setting's names (its row in
Ajustes, its id and the words its description says it by, in Spanish and in English; for the language, the tool profile
and the proposals, a name of the value too) is in the person's words of the conversation nor in BAXY's own they heard, not even alike in spelling. Nothing is
changed; the result says so, as data, with the setting's names and their words as said, and the model decides again:
the same setting again in that turn goes on as written. What the person meant is the model's to read, never this aid's."""
import json
from pathlib import Path

import pytest

from test_mind_final import _call, _mind, _say

SET = "baxy_settings_set"


@pytest.fixture(autouse=True)
def _in_bypass(tmp_path: Path, monkeypatch) -> Path:
    # LEYSET1: the aid gives a setting nobody named back to the model only in Bypass («Sin frenos», no «sí» there); in
    # Normal it goes on marked «unnamed» for the App's card (test_in_normal_mode_…). Each test here runs in Bypass unless
    # it says otherwise, with a data root of its own (never the machine's).
    root = tmp_path / "datos"
    root.mkdir()
    (root / "confirmation-mode").write_text("bypass", encoding="utf-8")
    monkeypatch.setenv("BAXY_DATA_DIR", str(root))
    return root


def _in_normal(root: Path) -> None:
    (root / "confirmation-mode").unlink()


def _with_settings(tmp_path: Path, replies: list):
    mind, server = _mind(tmp_path, replies)
    mind.tools = [{"type": "function", "function": {"name": SET, "description": "Change one of BAXY's own settings.",
                                                     "parameters": {"type": "object", "properties": {
                                                         "setting": {"type": "string"}, "value": {"type": "string"}},
                                                         "required": ["setting", "value"]}}}]
    return mind, server


def _not_run(mind) -> list[dict]:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    return told


def _change(setting: str, value: str) -> dict:
    return _call(SET, {"setting": setting, "value": value})


def test_a_setting_nobody_named_goes_back_with_its_names_and_their_words(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    said = "pon el tema oscuro en tu ventana porfa, que me quema los ojos de noche"
    mind, server = _with_settings(tmp_path, [_change("accessible_mode", "on"), _say("No tengo un tema oscuro.")])
    step = mind.decide(1, said)
    assert step["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 1
    assert told[0]["error"] == "setting_not_named" and told[0]["setting"] == "accessible_mode"
    assert told[0]["value"] == "on" and told[0]["theirWords"] == said
    assert "Modo accesible" in told[0]["reason"] and "Accessible mode" in told[0]["reason"]
    assert "nothing was changed" in told[0]["reason"]
    held = [m["content"] for m in server.bodies[-1]["messages"] if m["role"] == "tool"][-1]
    assert f"{SET} → no se ejecutó: cambiaba un ajuste que nadie nombró" in held


def test_the_same_setting_again_in_that_turn_changes_as_written(tmp_path: Path, monkeypatch) -> None:
    # The person may have named it in words this cannot match («que se lea mejor» for the accessible mode): told once,
    # the model decides, and the same setting called again runs.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    again = _change("accessible_mode", "on")
    mind, _ = _with_settings(tmp_path, [again, again])
    step = mind.decide(1, "haz que tu ventana se lea mejor")
    assert step["kind"] == "action" and step["arguments"] == {"setting": "accessible_mode", "value": "on"}
    assert len(_not_run(mind)) == 1


def test_another_setting_nobody_named_after_the_held_one_is_held_too(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_settings(tmp_path, [_change("accessible_mode", "on"), _change("overlay", "off"),
                                        _say("No tengo tema oscuro.")])
    step = mind.decide(1, "pon el tema oscuro en tu ventana")
    assert step["kind"] != "action"
    assert [t["setting"] for t in _not_run(mind)] == ["accessible_mode", "overlay"]


@pytest.mark.parametrize("normal", [False, True])
def test_a_setting_named_in_their_words_changes_at_the_first_call(tmp_path: Path, monkeypatch, _in_bypass: Path,
                                                                  normal: bool) -> None:
    # In Bypass by SET159's list, in Normal by the data's names: the same requests are named in both, unmarked.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    if normal:
        _in_normal(_in_bypass)
    for said, setting, value in (
            ("pon el modo accesible", "accessible_mode", "on"),
            ("turn on accessible mode", "accessible_mode", "on"),
            ("oculta el overlay", "overlay", "off"),
            ("Oye BAXY, quítate la voz, mejor contéstame por escrito", "voice", "off"),
            ("turn of the wether stuff, i dont care about it", "weather", "off"),  # errata: alike in spelling
            ("ya puedes buscar en internet", "web_search", "on"),
            ("no me propongas nada hasta mañana", "proposals", "tomorrow"),
            ("Silencia las propuestas una horita", "proposals", "1h"),
            ("quítame el sonido al despertar", "wake_sound", "off"),
            ("when I close you, stay in the tray", "close_to_tray", "on"),
            ("ok go back to normal mode, I don't want the no-brakes thing anymore", "confirmation_bypass", "off"),
            ("deja de decir un momento cada vez", "wait_notice", "off"),
            ("no me avises de versiones nuevas", "update_notice", "off"),
            ("deja de mirar la pantalla", "screen", "off"),
            ("no me interrumpas en los juegos", "no_interrupt_games", "on"),
            # by the words the tool's description says it by, or one of its examples whole
            ("ponme las letras más grandes y con más contraste", "accessible_mode", "on"),
            ("hide that small window in the corner", "overlay", "off"),
            ("ya no me hables en voz alta", "voice", "off"),
            ("silencia tu voz", "voice", "off"),
    ):
        mind, _ = _with_settings(tmp_path, [_change(setting, value)])
        step = mind.decide(1, said)
        assert step["kind"] == "action" and step["arguments"]["setting"] == setting, said
        assert _not_run(mind) == [] and not step.get("unnamed"), said


def test_in_normal_mode_a_setting_nobody_named_goes_on_marked_for_the_persons_yes(tmp_path: Path, monkeypatch,
                                                                                  _in_bypass: Path) -> None:
    # LEYSET1B (INFORME_LEY159L §2, B2, outside the tree; banco: given back, a setting asked for by what it is was not called again and the 4B said
    # it was done): in Normal mode it does not go back to the model; the step goes on marked «unnamed» and the App holds
    # it for the person's «sí», with the row and the value on its card (NativeTurnLoop.HeldForTheYes, setting_not_named).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    _in_normal(_in_bypass)
    for said, setting, value in (("pon el tema oscuro en tu ventana", "accessible_mode", "on"),
                                 ("quita el recuadro de la esquina", "overlay", "off")):
        mind, _ = _with_settings(tmp_path, [_change(setting, value)])
        step = mind.decide(1, said)
        assert step["kind"] == "action" and step["arguments"] == {"setting": setting, "value": value}, said
        assert step.get("unnamed") is True and _not_run(mind) == [], said
    # Named, it goes on unmarked, in Normal as in Bypass.
    mind, _ = _with_settings(tmp_path, [_change("overlay", "off")])
    step = mind.decide(1, "oculta el overlay")
    assert step["kind"] == "action" and not step.get("unnamed") and _not_run(mind) == []


def test_an_unreadable_mode_gives_it_back_to_the_model(tmp_path: Path, monkeypatch, _in_bypass: Path) -> None:
    # The mind reads an unreadable mode file as Bypass (_bypass, its safe side): held once and given back, as before.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    _in_normal(_in_bypass)
    (_in_bypass / "confirmation-mode").mkdir()
    mind, _ = _with_settings(tmp_path, [_change("accessible_mode", "on"), _say("No tengo tema oscuro.")])
    assert mind.decide(1, "pon el tema oscuro en tu ventana")["kind"] != "action"
    assert [t["setting"] for t in _not_run(mind)] == ["accessible_mode"]


def test_an_everyday_word_the_product_never_wrote_goes_to_the_card_in_normal_and_names_it_in_bypass(
        tmp_path: Path, monkeypatch, _in_bypass: Path) -> None:
    # LEYSET1B: the hand-written everyday words («recuadro», «pitido», «películas») are out of the names in Normal mode: a
    # setting asked for only by such a word goes on marked «unnamed» for the person's «sí». In Bypass (no «sí»), SET159's
    # list stays (setting_names_sin_frenos.v1.json): held with the data alone, the 4B said false things.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    cases = (("quita el recuadro de la esquina", "overlay", "off"),
             ("quítame el pitido cuando te llamo", "wake_sound", "off"),
             ("no me interrumpas en las películas", "no_interrupt_videos", "on"))
    for said, setting, value in cases:
        mind, _ = _with_settings(tmp_path, [_change(setting, value)])
        step = mind.decide(1, said)
        assert step["kind"] == "action" and not step.get("unnamed") and _not_run(mind) == [], said
    _in_normal(_in_bypass)
    for said, setting, value in cases:
        mind, _ = _with_settings(tmp_path, [_change(setting, value)])
        step = mind.decide(1, said)
        assert step["kind"] == "action" and step.get("unnamed") is True and _not_run(mind) == [], said


def test_in_bypass_the_names_are_set159s_list_as_it_was() -> None:
    # The list kept for Bypass is SET159's (pre-w15 setting_names.v1.json), unchanged but for its «about»: its settings and
    # values hash as they did. Normal's is the data's (test_the_names_are_the_data_s).
    import hashlib
    root = Path(__file__).resolve().parents[1]
    kept = json.loads((root / "src" / "baxy_mind" / "data" / "setting_names_sin_frenos.v1.json").read_text(encoding="utf-8"))
    body = json.dumps([kept["settings"], kept["values"]], ensure_ascii=False, sort_keys=True).encode()
    assert hashlib.sha256(body).hexdigest() == "ebe3f42023a5cbf8cc74c92d042612698389f219014fdd5b826f558fb792a123"
    assert "Bypass" in kept["about"]


@pytest.mark.parametrize("normal", [False, True])
def test_the_language_and_the_profile_are_named_by_their_value_too(tmp_path: Path, monkeypatch, _in_bypass: Path,
                                                                   normal: bool) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    if normal:
        _in_normal(_in_bypass)
    for said, setting, value in (
            ("switch to Spanish please, I wanna practice", "language", "spanish"),
            ("háblame en inglés desde ahora", "language", "english"),
            ("pásate al Diario", "tool_profile", "diario"),
            ("use the Advanced tools", "tool_profile", "avanzado"),
    ):
        mind, _ = _with_settings(tmp_path, [_change(setting, value)])
        step = mind.decide(1, said)
        assert step["kind"] == "action" and step["arguments"]["value"] == value, said
        assert _not_run(mind) == [] and not step.get("unnamed"), said


def test_a_name_baxy_said_and_the_person_answered_counts_as_theirs(tmp_path: Path, monkeypatch) -> None:
    # BAXY offered it in its words and the person said yes after them: what they took is said.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_settings(tmp_path, [_say("No tengo tema oscuro. ¿Quieres que active el modo accesible?"),
                                        _change("accessible_mode", "on")])
    mind.decide(1, "pon el tema oscuro en tu ventana")
    step = mind.decide(2, "sí, dale")
    assert step["kind"] == "action" and step["arguments"]["setting"] == "accessible_mode"
    assert _not_run(mind) == []


def test_with_the_aids_off_it_changes_as_before(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "none")
    mind, _ = _with_settings(tmp_path, [_change("accessible_mode", "on")])
    step = mind.decide(1, "pon el tema oscuro en tu ventana")
    assert step["kind"] == "action" and _not_run(mind) == []


def test_a_result_and_baxy_own_words_of_the_turn_do_not_name_it(tmp_path: Path, monkeypatch) -> None:
    # A read of BAXY's state lists every setting, and what BAXY writes after their last words nobody heard.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    status = _call("assistant_status", {"scope": "confirmation"})
    mind, _ = _with_settings(tmp_path, [status, _change("accessible_mode", "on"), _say("No tengo tema oscuro.")])
    assert mind.decide(1, "pon el tema oscuro en tu ventana")["kind"] == "action"
    step = mind.continue_turn(2, json.dumps({"status": "completed", "observed": {
        "settings": "accessible_mode on, overlay on, voice on"}}))
    assert step["kind"] != "action" and [t["setting"] for t in _not_run(mind)] == ["accessible_mode"]


def test_a_setting_it_does_not_know_or_no_setting_goes_on_as_written(tmp_path: Path, monkeypatch) -> None:
    # Whether the setting exists is the core's to say (OwnSettingDomain): its refusal reaches the model.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for arguments in ({"setting": "dark_theme", "value": "on"}, {"value": "on"}, {"setting": None, "value": "on"}):
        mind, _ = _with_settings(tmp_path, [_call(SET, arguments)])
        assert mind.decide(1, "pon el tema oscuro en tu ventana")["kind"] == "action", arguments
        assert _not_run(mind) == [], arguments


def test_a_setting_written_with_spaces_is_told_once_too(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    again = _change(" accessible_mode ", "on")
    mind, _ = _with_settings(tmp_path, [again, again])
    assert mind.decide(1, "pon el tema oscuro en tu ventana")["kind"] == "action"
    assert len(_not_run(mind)) == 1


def test_a_new_turn_holds_it_again(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_settings(tmp_path, [_change("accessible_mode", "on"), _say("No tengo tema oscuro."),
                                        _change("accessible_mode", "on"), _say("Sigo sin tema oscuro.")])
    mind.decide(1, "pon el tema oscuro en tu ventana")
    assert mind.decide(2, "y ponlo más oscuro de noche")["kind"] != "action"
    assert len(_not_run(mind)) == 2


def test_with_a_list_of_aids_that_leaves_it_out_it_changes_as_before(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "said_app,said_place")
    mind, _ = _with_settings(tmp_path, [_change("accessible_mode", "on")])
    assert mind.decide(1, "pon el tema oscuro en tu ventana")["kind"] == "action" and _not_run(mind) == []


def test_baxy_words_written_with_the_call_do_not_name_it(tmp_path: Path, monkeypatch) -> None:
    # SET159C (RVSET159 C3): what BAXY writes after the person's last words, with this very call, nobody heard; it would
    # name the setting, and the call is held all the same (without «at < heard» this turn changed it unasked).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    spoken = _change("accessible_mode", "on")
    spoken["choices"][0]["message"]["content"] = "Activo el modo accesible para que se vea mejor."
    mind, _ = _with_settings(tmp_path, [spoken, _say("No tengo tema oscuro.")])
    assert mind.decide(1, "pon el tema oscuro en tu ventana")["kind"] != "action"
    assert [t["setting"] for t in _not_run(mind)] == ["accessible_mode"]


def test_a_name_said_in_an_earlier_turn_lets_the_call_by(tmp_path: Path, monkeypatch) -> None:
    # SET159C (RVSET159 §2 camino 2, fixed as it is today): the words compared are those of the whole conversation, so a
    # name BAXY read aloud in an earlier turn («¿qué ajustes tienes?»), or an everyday word of the person's that is alike
    # one of the names in spelling («contigo», four first letters of «contraste»), counts as said for the rest of the
    # conversation and the call runs at the first; LIMITES says so.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for first, answer in (("¿qué ajustes tienes?", "Tengo la voz, el overlay, el modo accesible y las propuestas."),
                          ("quiero hablar contigo un rato", "Claro, aquí estoy.")):
        mind, _ = _with_settings(tmp_path, [_say(answer), _change("accessible_mode", "on")])
        mind.decide(1, first)
        step = mind.decide(2, "pon el tema oscuro en tu ventana")
        assert step["kind"] == "action" and step["arguments"]["setting"] == "accessible_mode", first
        assert _not_run(mind) == [], first
    # Asked in the same words with nothing before, it is held (the first turn is what lets it by).
    mind, _ = _with_settings(tmp_path, [_change("accessible_mode", "on"), _say("No tengo tema oscuro.")])
    assert mind.decide(1, "pon el tema oscuro en tu ventana")["kind"] != "action"


def test_in_english_what_the_model_reads_of_a_held_setting_has_no_spanish(tmp_path: Path, monkeypatch) -> None:
    # SET159C (RVLIN159 I3, B2): with the harness in English, the line of the turn's facts for a held setting is
    # English too; the 4B answers in the language of the last thing it reads (ING5).
    from baxy_mind import harness_language
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    harness_language.use("en")
    try:
        mind, server = _with_settings(tmp_path, [_change("accessible_mode", "on"), _say("I have no dark theme.")])
        assert mind.decide(1, "put your window in dark theme")["kind"] != "action"
        held = [m["content"] for m in server.bodies[-1]["messages"] if m["role"] == "tool"][-1]
        assert f"{SET} → not run:" in held
        assert "no se ejecutó" not in held and "ajuste" not in held and "nadie" not in held
    finally:
        harness_language.use("es")


def test_a_brake_nobody_named_is_held_here_and_its_second_call_goes_on(tmp_path: Path, monkeypatch) -> None:
    # SET159C (RVLIN159 I2, fixed as it is today): «web_search on» nobody named is held here once, and the result says
    # «call … again exactly as before and it changes»; the second call goes on to the App, whose OwnBrakes holds it again
    # for the person's «sí» (OwnBrakesTests.TheBrakesTheMindLetsByStillWaitForTheirYes, the same words). Two holds and
    # two data for one request: LIMITES says so.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    again = _change("web_search", "on")
    mind, _ = _with_settings(tmp_path, [again, again])
    step = mind.decide(1, "quiero que vuelvas a mirar cosas en la red por mí")
    assert step["kind"] == "action" and step["arguments"] == {"setting": "web_search", "value": "on"}
    told = _not_run(mind)
    assert [t["setting"] for t in told] == ["web_search"] and "and it changes" in told[0]["next"]
    # Named by a word of its list, the mind lets it by at the first; the App still holds it (no clause ends in its row).
    mind, _ = _with_settings(tmp_path, [_change("web_search", "on")])
    step = mind.decide(1, "ya puedes buscar en internet")
    assert step["kind"] == "action" and _not_run(mind) == []


def test_the_names_are_the_data_s() -> None:
    # LEYSET1B (INFORME_LEY159L §2, RVSET159 :24, outside the tree): the names are derived from the system's data, none written by hand: setting_names.v1.json
    # is what scripts/setting_names.py writes from OwnBrakes.cs (its rows in Ajustes, es/en), the setting's id and the
    # words baxy.settings.set's description says it by. Everyday words nobody wrote in the product («cuadrito»,
    # «pitido», «películas») are no names.
    import importlib.util
    root = Path(__file__).resolve().parents[1]
    spec = importlib.util.spec_from_file_location("setting_names_script", root / "scripts" / "setting_names.py")
    script = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(script)
    data = json.loads((root / "src" / "baxy_mind" / "data" / "setting_names.v1.json").read_text(encoding="utf-8"))
    assert data == script.generate()
    every = {name.lower() for entry in data["settings"].values() for side in ("es", "en") for name in entry[side]}
    assert not every & {"cuadrito", "recuadro", "pitido", "películas", "letras", "horita", "background"}
