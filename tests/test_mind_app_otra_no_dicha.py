"""APPB12 (VIVO43 A2a: in a PC with no Notepad, «abre el bloc de notas» → app_open «Notas rápidas», an application with the
owner's data, opened with no card). «said_app» let it pass because «notas» is a word they said; «said_app_whole» (APP8)
only compares a name said that holds the installed one whole («Paint 3D» for «Paint»), and «rápidas» was not said. The
same comparison is extended: when the installed name is said only in part and the turn's words show it with something
glued to it (APP9's gate, reaching past a small word: «bloc de notas»), the model writes apart the name said (APP_NAME_*);
when that name has a word of content the installed one has not, which the person said («bloc»), and no name of theirs for
that application is said (app_aliases.v1.json), the call is not the one they named: another installed application named
that way goes back as data, and with none the call goes on marked for the App to hold for their «sí» with the name they
said on its card. No list of applications and none of words."""
import json
from pathlib import Path

from baxy_mind.mind import APP_NAME_SYSTEM

from test_mind_final import _call, _mind, _say

# The installed list of a PC with no classic Notepad (VIVO43, 1650), names made up beside the real ones.
LIST = ("Opens an application. Installed applications (use one of these names as appId): Calculadora; Epic Games Launcher; "
        "Google Chrome; Grabadora de pantalla; Microsoft Word; Notas rápidas; Paint 3D; Spotify; VLC media player; Visor 3D.")


def _with_list(tmp_path: Path, replies: list, listed: str = LIST):
    mind, server = _mind(tmp_path, replies)
    mind.tools = [{"type": "function", "function": {"name": "app_open", "description": listed, "parameters": {
        "type": "object", "properties": {"appId": {"type": "string"}}, "required": ["appId"]}}}]
    return mind, server


def _reads(server, name) -> list:
    """The name the model writes apart when asked which application the person asks to open (an exception: it fails)."""
    asked = []
    plain = server.ask_apart

    def ask_apart(body, timeout=60.0):
        if body["messages"][0]["content"] == APP_NAME_SYSTEM:
            asked.append(body)
            if isinstance(name, Exception):
                raise name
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


def test_the_notes_of_vivo43_wait_for_the_yes_with_the_name_said(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Notas rápidas", "newDocument": True})])
    asked = _reads(server, "bloc de notas")
    step = mind.decide(1, "abre el bloc de notas")
    assert step["kind"] == "action" and step["arguments"]["appId"] == "Notas rápidas"
    assert "unnamed" not in step and "saidName" not in step  # CONF1: opens unmarked
    assert len(asked) == 1 and "«abre el bloc de notas»" in asked[0]["messages"][1]["content"]
    assert _not_run(mind) == []  # nothing goes back to the model: the App holds it, the card says both names


def test_another_installed_application_named_so_goes_back_as_data(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    listed = LIST.replace("Calculadora;", "Bloc de notas; Calculadora;")
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Notas rápidas"}),
                                         _call("app_open", {"appId": "Bloc de notas"})], listed)
    _reads(server, "Bloc de notas")
    step = mind.decide(1, "ábreme el bloc de notas, porfa")
    assert step["kind"] == "action" and step["arguments"]["appId"] == "Bloc de notas" and not step.get("unnamed")
    told = _not_run(mind)
    assert len(told) == 1 and told[0]["error"] == "application_name_longer"
    assert told[0]["appId"] == "Notas rápidas" and told[0]["installedAs"] == "Bloc de notas"
    assert told[0]["extraWords"] == ["Bloc"]


def test_another_pair_of_the_same_form_waits_too(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Grabadora de pantalla"})])
    _reads(server, "grabadora de sonidos")
    step = mind.decide(1, "abre la grabadora de sonidos")
    assert "unnamed" not in step and "saidName" not in step  # CONF1: opens unmarked


def test_three_letters_in_capitals_are_a_word_of_content(tmp_path: Path, monkeypatch) -> None:
    # «PDF» has three letters and is no word of an installed name, but the person wrote it in capitals.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    listed = LIST.replace("Microsoft Word;", "Lector de noticias; Microsoft Word;")
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Lector de noticias"})], listed)
    _reads(server, "lector de PDF")
    step = mind.decide(1, "abre el lector de PDF")
    assert "unnamed" not in step and "saidName" not in step  # CONF1: opens unmarked


def test_ordinary_openings_ask_nothing(tmp_path: Path, monkeypatch) -> None:
    # A name said in part with nothing glued to it, or said whole, or by one of its names: no question, nothing held.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, app in (("abre Epic", "Epic Games Launcher"), ("abre word", "Microsoft Word"),
                      ("abre la calculadora", "Calculadora"), ("abre spotify", "Spotify"), ("abre notas", "Notas rápidas"),
                      ("abre las notas rápidas", "Notas rápidas"), ("abre vlc", "VLC media player"),
                      ("abre Epic Games", "Epic Games Launcher"), ("pon el visor 3D", "Visor 3D")):
        mind, server = _with_list(tmp_path, [_call("app_open", {"appId": app})])
        asked = _reads(server, said)
        step = mind.decide(1, said)
        assert step["arguments"]["appId"] == app and not step.get("unnamed"), said
        assert asked == [] and _not_run(mind) == [], said


def test_a_name_said_with_a_word_more_that_names_it_runs(tmp_path: Path, monkeypatch) -> None:
    # The gate asks («navegador» before «Chrome»), and what the model writes is the installed name, or holds a name of
    # theirs for it (app_aliases: «chrome»), or only words of it: it opens as before.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, app, read in (("abre el navegador Chrome", "Google Chrome", "navegador Chrome"),
                            ("abre el navegador Chrome", "Google Chrome", "Chrome"),
                            ("abre el programa de Word", "Microsoft Word", "Word"),
                            ("abre la app de Spotify", "Spotify", "app de Spotify")):
        mind, server = _with_list(tmp_path, [_call("app_open", {"appId": app})])
        _reads(server, read)
        step = mind.decide(1, said)
        assert step["arguments"]["appId"] == app and not step.get("unnamed"), (said, read)
        assert _not_run(mind) == [], (said, read)


def test_the_name_on_the_card_holds_only_their_words(tmp_path: Path, monkeypatch) -> None:
    # The model wrote apart words nobody said around theirs: the card says only theirs.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Notas rápidas"})])
    _reads(server, "Bloc de notas de Windows")
    step = mind.decide(1, "abre el bloc de notas")
    assert "unnamed" not in step and "saidName" not in step  # CONF1: opens unmarked


def test_the_installed_one_named_so_goes_back_every_time(tmp_path: Path, monkeypatch) -> None:
    # Called again after it went back as data, it goes back again: a card would say no installed one has that name.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    listed = LIST.replace("Calculadora;", "Bloc de notas; Calculadora;")
    same = _call("app_open", {"appId": "Notas rápidas"})
    mind, server = _with_list(tmp_path, [same, same, _say("¿Abro el Bloc de notas?")], listed)
    _reads(server, "bloc de notas")
    step = mind.decide(1, "abre el bloc de notas")
    assert step["kind"] != "action"
    assert [t["installedAs"] for t in _not_run(mind)] == ["Bloc de notas", "Bloc de notas"]


def test_a_word_the_person_did_not_say_is_not_theirs(tmp_path: Path, monkeypatch) -> None:
    # I181: the model wrote apart a word nobody said in the turn; it opens as before.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Notas rápidas"})])
    _reads(server, "cuaderno de notas")
    step = mind.decide(1, "abre el bloc de notas")
    assert not step.get("unnamed") and _not_run(mind) == []


def test_a_question_with_no_answer_holds_it_as_not_checked(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Notas rápidas"}), _say("¿Abro Notas rápidas?")])
    _reads(server, TimeoutError("slow"))
    assert mind.decide(1, "abre el bloc de notas")["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 1 and told[0]["error"] == "application_name_unchecked" and told[0]["wordsNextToName"] == ["bloc"]


def test_off_with_the_aid(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "said_app")
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Notas rápidas"})])
    asked = _reads(server, "bloc de notas")
    step = mind.decide(1, "abre el bloc de notas")
    assert not step.get("unnamed") and asked == []


# APPB12C (C1 de RVAPPB12): a three-letter word of the catalog is a word of content only when the installed name
# writes it in capitals («VLC», «OBS»), as is asked of what the person writes («PDF»); «del» of «Editor del Registro»
# or «app» of «Xbox app» are small words there too.
EMPTY = LIST.replace("Calculadora;", "Calculadora; EA app; Editor del Registro; OBS Studio; Xbox app;")


def test_a_small_word_of_the_catalog_in_lowercase_is_no_word_of_content(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, app, read in (("abre la grabadora del PC", "Grabadora de pantalla", "grabadora del PC"),
                            ("open the notes app", "Notas rápidas", "notes app")):
        mind, server = _with_list(tmp_path, [_call("app_open", {"appId": app})], EMPTY)
        _reads(server, read)
        step = mind.decide(1, said)
        assert step["arguments"]["appId"] == app and not step.get("unnamed"), said
        assert _not_run(mind) == [], said


def test_three_capitals_of_the_catalog_still_are_a_word_of_content(tmp_path: Path, monkeypatch) -> None:
    # «obs» said in lowercase is «OBS» of «OBS Studio»: not «Grabadora de pantalla», it does not run as it was asked.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Grabadora de pantalla"}),
                                         _say("¿Abro OBS Studio?")], EMPTY)
    _reads(server, "grabadora obs")
    step = mind.decide(1, "abre la grabadora obs")
    # CONF1: no longer marked for the App to hold: it opens (a wrong application opened is the model's, in LIMITES).
    assert not step.get("unnamed")


# APPB12C (C3 de RVAPPB12): limits, written in documentacion/APLAZADOS.md and in the 1.5.7 notes. They are fixed here so
# that they do not change unseen: a name said with no verb before it, and a three-letter word in lowercase that is of no
# installed name, still open the installed one with no card (as before APPB12).
def test_limit_a_name_said_with_no_verb_before_it_runs_with_no_card(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said in ("Bloc de notas.", "Baxi, bloc de notas", "bloc de notas, por favor"):
        mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Notas rápidas"})])
        asked = _reads(server, "bloc de notas")
        step = mind.decide(1, said)
        assert step["arguments"]["appId"] == "Notas rápidas" and not step.get("unnamed"), said
        assert asked == [] and _not_run(mind) == [], said


def test_limit_a_name_given_alone_as_the_answer_to_which_one_runs_with_no_card(tmp_path: Path, monkeypatch) -> None:
    # Alone, its first word is a clause's first word; with an article before it («el bloc de notas») it is held.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for answer, held in (("bloc de notas", False), ("Bloc de notas", False), ("el bloc de notas", True)):
        replies = [_say("¿Qué aplicación abro?"), _call("app_open", {"appId": "Notas rápidas"})]
        mind, server = _with_list(tmp_path, replies)
        asked = _reads(server, "bloc de notas")
        assert mind.decide(1, "abre una aplicación")["kind"] != "action"
        step = mind.decide(2, answer)
        # CONF1 (orden del propietario 30-11): the gate still reads it, but the call is no longer marked: it opens.
        assert step["arguments"]["appId"] == "Notas rápidas" and not step.get("unnamed"), answer
        assert len(asked) == int(held) and _not_run(mind) == [], answer


def test_limit_three_lowercase_letters_of_no_installed_name_are_no_word_of_content(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    listed = LIST.replace("Microsoft Word;", "Lector de noticias; Microsoft Word;")
    for said, app, read in (("abre la grabadora de voz", "Grabadora de pantalla", "grabadora de voz"),
                            ("abre el lector de pdf", "Lector de noticias", "lector de pdf")):
        mind, server = _with_list(tmp_path, [_call("app_open", {"appId": app})], listed)
        _reads(server, read)
        step = mind.decide(1, said)
        assert step["arguments"]["appId"] == app and not step.get("unnamed"), said
        assert _not_run(mind) == [], said


# APPB12C (menor 2 de RVAPPB12): the installed one goes back as data because a name of it (app_aliases) is inside what
# they said: the result does not say that its name is the one they said.
def test_one_found_by_one_of_its_names_is_not_said_to_be_their_name(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    listed = LIST.replace("Calculadora;", "Calculadora; Fotos;")
    mind, server = _with_list(tmp_path, [_call("app_open", {"appId": "Visor 3D"}), _say("¿Abro Fotos?")], listed)
    _reads(server, "visor de fotos")
    mind.decide(1, "abre el visor de fotos")
    told = _not_run(mind)
    assert told and told[0]["installedAs"] == "Fotos"
    assert "is the name they said" not in told[0]["next"] and "«visor de fotos»" in told[0]["next"]
