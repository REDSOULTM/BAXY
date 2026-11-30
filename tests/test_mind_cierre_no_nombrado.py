"""CONS6 (VIVO35 31·A3: «cierra la ventana Administrator: Windows PowerShell» → window_resolve of «Símbolo del sistema», not
found, and app_close {appId: "Símbolo del sistema"} ran with no card: a cmd.exe of another session, with no window, was
asked to quit and did, and BAXY said «La ventana de PowerShell se cerró»). An app_close by an application's name that the
person's own words of the conversation do not name (names_app: the form compared), nor the window in front when they spoke,
nor BAXY's last reply they answer, goes to the App marked «unnamed», as an app_open nobody named (CONS1): the App holds it
for their «sí». BAXY's own earlier words («¿Abro Símbolo del sistema?») do not name it for them."""
import json
import pathlib

from test_mind_final import _call, _mind, _say

FRONT = {"title": "Administrator: Windows PowerShell", "process": "powershell"}
ASKED = "cierra la ventana Administrator: Windows PowerShell"
NOT_FOUND = json.dumps({"status": "failed", "error": "window_not_found"})


def _with_tools(tmp_path: pathlib.Path, replies: list):
    mind, server = _mind(tmp_path, replies)
    app = {"type": "object", "properties": {"appId": {"type": "string"}, "windowId": {"type": "string"}}}
    mind.tools = [dict(type="function", function=dict(
        name="window_resolve", description="Resolve windows.",
        parameters={"type": "object", "properties": {"applicationName": {"type": "string"}}})),
        dict(type="function", function=dict(name="app_open", description="Open an application.", parameters=app)),
        dict(type="function", function=dict(name="app_close", description="Close an open application.", parameters=app))]
    return mind, server


def test_the_close_of_vivo35_goes_to_the_app_held_for_their_yes(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_tools(tmp_path, [_say("¿Abro Símbolo del sistema?"), _say("No lo abrí."),
                                     _say("No puedo escribir en esa ventana."),
                                     _call("window_resolve", {"applicationName": "Símbolo del sistema"}),
                                     _call("app_close", {"appId": "Símbolo del sistema"})])
    mind.decide(1, "abre administrator", front=FRONT)
    mind.decide(2, "no", front=FRONT)
    mind.decide(3, "escribe dir en la consola", front=FRONT)
    assert mind.decide(4, ASKED, front=FRONT)["operation"] in ("window_resolve", "window.resolve")

    step = mind.continue_turn(4, NOT_FOUND)

    assert step["kind"] == "action" and step["arguments"] == {"appId": "Símbolo del sistema"}
    assert step["unnamed"] is True


def test_a_close_of_an_application_nobody_named_is_marked_with_no_window_in_front(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, app in (("cierra la ventana administrator", "powershell"), ("cierra la ventana roble", "Command Prompt"),
                      ("cierra eso que te dije", "Spotify")):
        mind, _ = _with_tools(tmp_path, [_call("app_close", {"appId": app})])
        step = mind.decide(1, said)
        assert step["arguments"] == {"appId": app} and step["unnamed"] is True, said


def test_an_application_they_named_closes_with_no_mark(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said, app in (("cierra el bloc", "Notepad"), ("ciérrame ya el bloc de notas, gracias", "Notepad"),
                      ("cierra la calculadora", "Calculator"), ("cierra powershell", "powershell"),
                      ("cierra chrome", "Google Chrome"), ("ciérrame el explorador de archivos", "File Explorer")):
        mind, _ = _with_tools(tmp_path, [_call("app_close", {"appId": app})])
        step = mind.decide(1, said)
        assert step["arguments"] == {"appId": app} and "unnamed" not in step, said


def test_the_window_in_front_names_what_this_closes(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_tools(tmp_path, [_call("app_close", {"appId": "powershell"})])
    step = mind.decide(1, "cierra esta ventana", front=FRONT)
    assert step["arguments"] == {"appId": "powershell"} and "unnamed" not in step


def test_an_application_said_in_an_earlier_turn_or_offered_just_before_closes(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_tools(tmp_path, [_say("Listo."), _call("app_close", {"appId": "Spotify"})])
    mind.decide(1, "pon música en spotify")
    assert "unnamed" not in mind.decide(2, "ya, ciérralo")
    mind, _ = _with_tools(tmp_path, [_say("¿Cierro Spotify?"), _call("app_close", {"appId": "Spotify"})])
    mind.decide(1, "tengo demasiadas cosas abiertas")
    assert "unnamed" not in mind.decide(2, "sí")


def test_a_close_by_windowid_or_without_the_aid_goes_with_no_mark(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_tools(tmp_path, [_call("app_close", {"windowId": "win_31"})])
    assert "unnamed" not in mind.decide(1, "cierra la ventana roble")
    monkeypatch.setenv("BAXY_AYUDAS", "none")
    mind, _ = _with_tools(tmp_path, [_call("app_close", {"appId": "Spotify"})])
    assert "unnamed" not in mind.decide(1, "cierra eso que te dije")


# CONS6B (RVQ39 B1): the card's question names the application, and it was BAXY's last reply: the same app_close made again
# after it, with no «sí», ran with no card. A close of that appId held as not named, or refused, is named by their words only.
HELD = json.dumps({"status": "needs_confirmation", "cause": "app_not_named",
                   "next": "the person's words did not name this application: your question names it and asks whether "
                           "to close it"})
DECLINED = json.dumps({"status": "cancelled", "error": "declined_by_person", "operation": "app.close"})
CLOSE_CMD = _call("app_close", {"appId": "Símbolo del sistema"})


def _held_once(tmp_path: pathlib.Path, replies: list):
    mind, server = _with_tools(tmp_path, [CLOSE_CMD, _say("¿Cierro el Símbolo del sistema?"), *replies])
    assert mind.decide(1, ASKED, front=FRONT)["unnamed"] is True
    assert mind.continue_turn(1, HELD, final=True)["reply"] == "¿Cierro el Símbolo del sistema?"
    return mind


def test_the_close_made_again_after_the_card_is_held_again(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for said in (ASKED, "no, la de PowerShell"):
        mind = _held_once(tmp_path, [CLOSE_CMD])
        step = mind.decide(2, said, front=FRONT)
        assert step["arguments"] == {"appId": "Símbolo del sistema"} and step["unnamed"] is True, said


def test_the_close_made_again_after_their_written_no_is_held_again(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _held_once(tmp_path, [_call("confirm_pending", {"answer": "no"}), _say("Vale, no cierro el Símbolo del sistema."),
                                 CLOSE_CMD])
    mind.decide(2, "no", front=FRONT, pending={"operation": "app.close", "arguments": {"appId": "Símbolo del sistema"}})
    assert mind.continue_turn(2, DECLINED, final=True)["reply"] == "Vale, no cierro el Símbolo del sistema."

    step = mind.decide(3, ASKED, front=FRONT)

    assert step["arguments"] == {"appId": "Símbolo del sistema"} and step["unnamed"] is True


def test_the_close_made_again_after_the_no_pressed_is_held_again(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _held_once(tmp_path, [_say("No cerré el Símbolo del sistema."), CLOSE_CMD])
    assert mind.confirm(2, False, "No")["arguments"] == {"answer": "no"}
    assert mind.continue_turn(2, DECLINED, final=True)["reply"] == "No cerré el Símbolo del sistema."

    step = mind.decide(3, ASKED, front=FRONT)

    assert step["arguments"] == {"appId": "Símbolo del sistema"} and step["unnamed"] is True


def test_another_application_offered_in_words_after_a_card_closes_at_their_yes(tmp_path: pathlib.Path, monkeypatch) -> None:
    # REPC1 stays: what was held is that appId alone; BAXY's offer of another, answered «sí», asks no second «sí».
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _held_once(tmp_path, [_say("¿Cierro Spotify?"), _call("app_close", {"appId": "Spotify"})])
    mind.decide(2, "tengo demasiadas cosas abiertas")
    step = mind.decide(3, "sí")
    assert step["arguments"] == {"appId": "Spotify"} and "unnamed" not in step
