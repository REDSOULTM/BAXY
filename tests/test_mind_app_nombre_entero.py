"""Aid «said_app_whole», APP8 (fila 16 de VIVO12: «abre Paint 3D» → app_open Paint sin preguntar 4 de 4 en vivo, «abre Super
Lupa» → Lupa). «said_app» lets an app_open pass when its appId shares a word with what the person said, and «Paint» is a
word of «Paint 3D». The first call of a conversation is chosen by the model before any receipt, so nothing else says that
«3D» is missing. The name the person said is compared whole with the name of the application about to open: the model
writes it apart (a slot, as DIAX16 does for the application to close), and only the form is compared: when it holds every
word of the installed name and has words that name has not, the call is held and goes back as data (installed, said, in
the list or not) for the model to ask. No list of applications and none of words."""
import json
from pathlib import Path

from baxy_mind.mind import APP_NAME_SYSTEM

from test_mind_final import _call, _mind, _say

LIST = ("Opens an application. Installed applications (use one of these names as appId): Calculator; File Explorer; "
        "Lupa; Microsoft Edge; Notepad; Paint; Paint.NET; Spotify.")


def _with_list(tmp_path: Path, replies: list):
    mind, server = _mind(tmp_path, replies)
    mind.tools = [{"type": "function", "function": {"name": "app_open", "description": LIST, "parameters": {
        "type": "object", "properties": {"appId": {"type": "string"}}, "required": ["appId"]}}}]
    return mind, server


def _reads(server, name: str) -> list:
    """The name the model writes apart when asked which application the person asks to open."""
    asked = []
    plain = server.ask_apart

    def ask_apart(body, timeout=60.0):
        if body["messages"][0]["content"] == APP_NAME_SYSTEM:
            asked.append(body)
            return {"choices": [{"message": {"content": name}}]}
        return plain(body, timeout)

    server.ask_apart = ask_apart
    return asked


def _not_run(mind) -> list[dict]:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    return told


def test_a_name_with_words_the_installed_one_has_not_goes_back_as_data(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Paint", "newDocument": True}),
                                         _say("No tengo Paint 3D, pero sí Paint. ¿Lo abro?")])
    asked = _reads(server, "Paint 3D")
    step = mind.decide(1, "abre Paint 3D")
    assert step["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 1 and told[0]["error"] == "application_name_longer"
    assert told[0]["appId"] == "Paint" and told[0]["saidName"] == "Paint 3D" and told[0]["extraWords"] == ["3D"]
    assert told[0]["inInstalledList"] is False
    assert "app_open" not in told[0]["next"]  # no call written: whether it is the one meant is the person's to say
    note = asked[0]["messages"][1]["content"]
    assert "«abre Paint 3D»" in note
    held = [m["content"] for m in server.bodies[-1]["messages"] if m["role"] == "tool"][-1]
    assert "app_open → no se ejecutó: el nombre que dijo la persona tiene palabras que el de la aplicación no tiene" in held


def test_a_word_before_the_name_is_held_too(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Lupa"}), _say("¿Abro Lupa?")])
    _reads(server, "Super Lupa")
    assert mind.decide(1, "Eh… abre Super Lupa, que no veo nada.")["kind"] != "action"
    told = _not_run(mind)
    assert [t["extraWords"] for t in told] == [["Super"]]


def test_the_name_said_whole_in_the_list_goes_back_with_its_name(tmp_path: Path, monkeypatch) -> None:
    # The model wrote «Paint» for «Paint.NET», which is installed: the data says so.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Paint"}), _call("app_open", {"appId": "Paint.NET"})])
    _reads(server, "Paint.NET")
    step = mind.decide(1, "abre Paint.NET")
    assert step["kind"] == "action" and step["arguments"]["appId"] == "Paint.NET"
    told = _not_run(mind)
    assert len(told) == 1 and told[0]["inInstalledList"] is True and told[0]["installedAs"] == "Paint.NET"


def test_the_name_asked_for_opens_as_the_model_wrote_it(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, app, read in (("abre Paint", "Paint", "Paint"), ("Abre PAINT, por favor", "Paint", "PAINT"),
                            ("abre la calculadora", "Calculator", "calculadora"),
                            ("ábreme el Spotify", "Spotify", "Spotify"), ("abre edge", "Microsoft Edge", "Edge"),
                            ("abre el explorador", "File Explorer", "explorador"), ("abre lúpa", "Lupa", "lúpa")):
        mind, server = _with_list(tmp_path, [_call("app_open", {"appId": app})])
        _reads(server, read)
        assert mind.decide(1, said)["arguments"]["appId"] == app, said
        assert _not_run(mind) == [], said


def test_an_answer_the_model_does_not_give_holds_the_call_as_not_checked(tmp_path: Path, monkeypatch) -> None:
    # APP13 (VIVO16, fila 16: «abre Paint 3D» → Paint abierto sin preguntar). The gate said «ask» (3D is glued to the
    # name) and the question has no answer: a reply with no words, or one that holds not the installed name, is no
    # reading of what they asked. The call is held, as data: nothing opened, what the gate saw, that it could not check.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for read in ("maybe", "", "   "):
        mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Paint"}), _say("¿Paint o Paint 3D?")])
        _reads(server, read)
        assert mind.decide(1, "abre Paint 3D")["kind"] != "action", read
        told = _not_run(mind)
        assert len(told) == 1 and told[0]["error"] == "application_name_unchecked", read
        assert told[0]["appId"] == "Paint" and told[0]["wordsNextToName"] == ["3D"]
        assert told[0]["nameChecked"] is False and "app_open" not in told[0]["next"]
        held = [m["content"] for m in server.bodies[-1]["messages"] if m["role"] == "tool"][-1]
        assert "app_open → no se ejecutó: no se pudo comprobar el nombre que dijo la persona" in held


def test_it_is_told_once_and_the_same_call_runs(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    same = _call("app_open", {"appId": "Paint"})
    mind, server = _with_list(tmp_path, [same, same])
    asked = _reads(server, "Paint 3D")
    assert mind.decide(1, "abre Paint 3D")["arguments"]["appId"] == "Paint"
    assert len(_not_run(mind)) == 1 and len(asked) == 1


def test_a_name_the_turns_own_words_do_not_hold_is_not_asked(tmp_path: Path, monkeypatch) -> None:
    # «sí» after BAXY offered Paint: the turn's words have no «Paint»; the offer was taken.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_list(tmp_path, [_say("No tengo Paint 3D, pero sí Paint. ¿Lo abro?"),
                                         _call("app_open", {"appId": "Paint"})])
    asked = _reads(server, "Paint 3D")
    mind.decide(1, "abre Paint 3D porfa")
    assert mind.decide(2, "sí, ábrelo")["arguments"]["appId"] == "Paint"
    assert asked == [] and _not_run(mind) == []


def test_a_name_outside_the_list_or_closing_is_not_asked(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Paint 3D"})])
    asked = _reads(server, "Paint 3D")
    assert mind.decide(1, "abre Paint 3D")["arguments"]["appId"] == "Paint 3D"
    assert asked == [] and _not_run(mind) == []
    mind, server = _with_list(tmp_path, [_call("app_close", {"appId": "Paint"})])
    asked = _reads(server, "Paint 3D")
    assert mind.decide(1, "cierra Paint 3D")["arguments"]["appId"] == "Paint"
    assert asked == []


def test_without_the_aid_it_opens(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "none")
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Paint"})])
    asked = _reads(server, "Paint 3D")
    assert mind.decide(1, "abre Paint 3D")["arguments"]["appId"] == "Paint"
    assert asked == []


def test_in_english_mode_the_line_of_the_turn_has_no_spanish(tmp_path: Path, monkeypatch) -> None:
    from baxy_mind import harness_language

    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Paint"}), _say("Paint 3D is not installed.")])
    _reads(server, "Paint 3D")
    harness_language.use("en")
    try:
        mind.decide(1, "open Paint 3D")
    finally:
        harness_language.use("es")
    held = [m["content"] for m in server.bodies[-1]["messages"] if m["role"] == "tool"][-1]
    assert "app_open → not run: the name the person said has words the application's has not" in held and "ejecut" not in held


# APP9: the question apart costs ~5 s on the 1650 (it saves and restores the slot), so it only runs when the words of the
# turn show the name of the application with words glued to it that the name has not, or do not show it in one piece.
# What is said as the installed name is, as in the base, opened without asking. A form of the words, not an intent.
def test_the_name_said_as_it_is_installed_opens_without_the_question(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, app in (("abre Paint", "Paint"), ("Abre PAINT, por favor", "Paint"), ("ábreme el Paint, porfa", "Paint"),
                      ("abre la calculadora", "Calculator"), ("Abre el Spotify", "Spotify"), ("abre edge", "Microsoft Edge"),
                      ("ABRE LA LUPA", "Lupa"), ("abre Paint.NET", "Paint.NET"), ("open Notepad", "Notepad"),
                      ("abre Paint por favor", "Paint"), ("Abre la Lupa", "Lupa"), ("ábreme Notepad", "Notepad")):
        mind, server = _with_list(tmp_path, [_call("app_open", {"appId": app})])
        asked = _reads(server, app)
        assert mind.decide(1, said)["arguments"]["appId"] == app, said
        assert asked == [] and _not_run(mind) == [], said


def test_words_glued_to_the_name_still_ask(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, app, read in (("abre Paint 3D", "Paint", "Paint 3D"), ("abre Super Lupa", "Lupa", "Super Lupa"),
                            ("abre Paint.NET", "Paint", "Paint.NET"), ("Eh… ábreme la Lupa HD, por favor", "Lupa", "Lupa HD"),
                            ("open Microsoft Edge Dev", "Microsoft Edge", "Microsoft Edge Dev"),
                            ("abre la Lupa Pro", "Lupa", "Lupa Pro"), ("Open Notepad for Business.", "Notepad", "Notepad for Business"), ("ABRE EL MICROSOFT EDGE DEV", "Microsoft Edge", "Microsoft Edge Dev"), ("abre el Notepad plus plus", "Notepad", "Notepad plus plus")):
        mind, server = _with_list(tmp_path, [_call("app_open", {"appId": app}), _say("¿Cuál?")])
        asked = _reads(server, read)
        assert mind.decide(1, said)["kind"] != "action", said
        assert len(asked) == 1 and len(_not_run(mind)) == 1, said


def test_the_name_in_pieces_asks_and_a_name_one_word_alone_with_a_verb_does_not(tmp_path: Path, monkeypatch) -> None:
    # «Explorer File» is not the installed name in one piece: the question decides. «abre Lupa» is a verb and the name.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "File Explorer"}), _say("¿Cuál?")])
    asked = _reads(server, "Explorer de File")
    mind.decide(1, "abre el explorer de file")
    assert len(asked) == 1
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Lupa"})])
    asked = _reads(server, "Lupa")
    assert mind.decide(1, "abre Lupa")["arguments"]["appId"] == "Lupa" and asked == []


# I181 (C1 y C3 de RVL37): the words the name has of more must be words of the turn; if the model writes apart one nobody
# said («Paint 3D» for «abre Paint ahora»), the result would say the person said it. Then it runs as before.
def test_a_word_of_more_the_turn_does_not_hold_is_not_said_by_the_person(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, app, read in (("abre Paint ahora", "Paint", "Paint 3D"), ("abre la Lupa grande", "Lupa", "Super Lupa")):
        mind, server = _with_list(tmp_path, [_call("app_open", {"appId": app})])
        asked = _reads(server, read)
        assert mind.decide(1, said)["arguments"]["appId"] == app, said
        assert len(asked) == 1 and _not_run(mind) == [], said


def test_a_question_apart_that_fails_holds_the_call_and_the_decision_after_it_has_its_window(
        tmp_path: Path, monkeypatch) -> None:
    # APP13: the question ran out of the request's window in the server (VIVO16: TimeoutError at 24.2 s and 23.4 s, then
    # Paint opened, 2 of 2). Whatever way it fails, the call is held with the form the gate saw, and the decision that
    # reads the held result has a window again (new_window) instead of the one the question spent.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for error in (TimeoutError("the request's time budget is spent"), ConnectionResetError("reset"), OSError("down")):
        mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Paint"}), _say("¿Paint o Paint 3D?")])
        plain = server.ask_apart
        windows = []
        server.new_window = lambda windows=windows: windows.append(1)

        def ask_apart(body, timeout=60.0, plain=plain, error=error):
            if body["messages"][0]["content"] == APP_NAME_SYSTEM:
                raise error
            return plain(body, timeout)

        server.ask_apart = ask_apart
        assert mind.decide(1, "abre Paint 3D")["kind"] != "action", repr(error)
        told = _not_run(mind)
        assert [t["error"] for t in told] == ["application_name_unchecked"], repr(error)
        assert told[0]["wordsNextToName"] == ["3D"] and told[0]["nameChecked"] is False, repr(error)
        assert windows == [1], repr(error)


def test_a_name_the_gate_does_not_ask_about_opens_whether_or_not_the_question_could_be_asked(
        tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said in ("abre Paint", "Abre PAINT, por favor", "abre el Paint"):
        mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Paint"})])
        asked = []

        def ask_apart(body, timeout=60.0, asked=asked):
            asked.append(body)
            raise TimeoutError("the request's time budget is spent")

        server.ask_apart = ask_apart
        assert mind.decide(1, said)["arguments"]["appId"] == "Paint", said
        assert asked == [] and _not_run(mind) == [], said


def test_the_unchecked_name_is_told_once_and_the_same_call_runs(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    same = _call("app_open", {"appId": "Paint"})
    mind, server = _with_list(tmp_path, [same, same])
    asked = _reads(server, "")
    assert mind.decide(1, "abre Paint 3D")["arguments"]["appId"] == "Paint"
    assert [t["error"] for t in _not_run(mind)] == ["application_name_unchecked"] and len(asked) == 1


def test_a_name_in_pieces_that_could_not_be_checked_holds_with_no_words_next_to_it(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "File Explorer"}), _say("¿Cuál?")])
    _reads(server, "")
    assert mind.decide(1, "abre el explorer de file")["kind"] != "action"
    told = _not_run(mind)
    assert [t["error"] for t in told] == ["application_name_unchecked"] and told[0]["wordsNextToName"] == []
