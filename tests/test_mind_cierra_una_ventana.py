"""Aid «close_one», CONS1 (VIVO33 caso 31, F2 2 de 2: «cierra la ventana administrator» → window_resolve of the console's
program, which lists two windows, and app_close {appId: "powershell"}, whose card read «Cerrar app · powershell»: with a «sí»
every console would close, the leader's among them). An app_close by the application's name after a window_resolve of the
turn listed several windows of that very application closes all of them. Only the form is compared (the appId against the
program of the windows a result of this turn listed): it goes back once, as data, with those windows by their own fields,
and the same call again runs as written."""
import json
import pathlib

from test_mind_final import _call, _mind

TWO = json.dumps({"status": "completed", "verification": "output_only", "observed": {"version": 1, "count": 2, "windows": [
    {"windowId": "win_31", "processName": "powershell", "title": "Administrator: Windows PowerShell", "state": "normal",
     "foreground": True},
    {"windowId": "win_32", "processName": "powershell", "title": "Consola de prueba", "state": "normal",
     "foreground": False}]}})
ONE = json.dumps({"status": "completed", "verification": "output_only", "observed": {"version": 1, "count": 1, "windows": [
    {"windowId": "win_31", "processName": "powershell", "title": "Administrator: Windows PowerShell", "state": "normal",
     "foreground": True}]}})
ASKED = "cierra la ventana administrator"


def _with_tools(tmp_path: pathlib.Path, replies: list):
    mind, server = _mind(tmp_path, replies)
    app = {"type": "object", "properties": {"appId": {"type": "string"}, "windowId": {"type": "string"}}}
    mind.tools = [dict(type="function", function=dict(
        name="window_resolve", description="Resolve windows.",
        parameters={"type": "object", "properties": {"applicationName": {"type": "string"}}})),
        dict(type="function", function=dict(name="app_close", description="Close an open application.", parameters=app))]
    return mind, server


def _held(mind) -> list[dict]:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    return told


def _resolved(mind, listing: str):
    step = mind.decide(1, ASKED)
    assert step["kind"] == "action" and step["operation"] in ("window_resolve", "window.resolve")
    return mind.continue_turn(1, listing)


def test_closing_by_name_after_a_resolve_that_listed_several_windows_goes_back_with_them(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_tools(tmp_path, [_call("window_resolve", {"applicationName": "powershell"}),
                                     _call("app_close", {"appId": "powershell"}),
                                     _call("app_close", {"windowId": "win_31"})])
    step = _resolved(mind, TWO)

    assert step["kind"] == "action" and step["arguments"] == {"windowId": "win_31"}
    told = _held(mind)
    assert len(told) == 1 and told[0]["error"] == "application_has_several_windows" and told[0]["appId"] == "powershell"
    assert [window["windowId"] for window in told[0]["windows"]] == ["win_31", "win_32"]
    assert told[0]["windows"][0]["title"] == "Administrator: Windows PowerShell"
    # The next names the window by its windowId and says the same call again closes the application: never by title.
    assert "with the windowId of that one" in told[0]["next"] and "again exactly as before" in told[0]["next"]
    assert "Administrator" not in told[0]["next"] and "Consola de prueba" not in told[0]["next"]


def test_it_is_told_once_and_the_same_close_runs(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    close = _call("app_close", {"appId": "powershell"})
    mind, _ = _with_tools(tmp_path, [_call("window_resolve", {"applicationName": "powershell"}), close, close])

    step = _resolved(mind, TWO)

    assert step["kind"] == "action" and step["arguments"] == {"appId": "powershell"}
    assert len(_held(mind)) == 1


def test_one_window_listed_a_windowid_or_another_application_closes(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    for listing, arguments in ((ONE, {"appId": "powershell"}), (TWO, {"windowId": "win_32"}), (TWO, {"appId": "Notepad"})):
        mind, _ = _with_tools(tmp_path, [_call("window_resolve", {"applicationName": "powershell"}),
                                         _call("app_close", arguments)])
        step = _resolved(mind, listing)
        assert step["kind"] == "action" and step["arguments"] == arguments
        assert _held(mind) == []


def test_a_close_by_name_with_no_resolve_before_it_runs(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _with_tools(tmp_path, [_call("app_close", {"appId": "powershell"})])

    step = mind.decide(1, "cierra powershell")

    assert step["kind"] == "action" and step["arguments"] == {"appId": "powershell"}
    assert _held(mind) == []


def test_without_the_aid_it_closes(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "none")
    mind, _ = _with_tools(tmp_path, [_call("window_resolve", {"applicationName": "powershell"}),
                                     _call("app_close", {"appId": "powershell"})])

    step = _resolved(mind, TWO)

    assert step["kind"] == "action" and step["arguments"] == {"appId": "powershell"} and _held(mind) == []


def test_the_whole_title_of_a_window_their_words_say_makes_the_close_by_name_go_back_three_times(tmp_path: pathlib.Path, monkeypatch) -> None:
    # Esencial, banco: «cierra la ventana Administrator: Windows PowerShell» went straight to app_close {appId: "Windows
    # PowerShell"} with no resolve: the App says which open windows their words name, and one of them is said by its whole
    # title. With «call again as before» offered the model repeated it (9 of 10): now it is told three times, with no such offer.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    named = [{"title": "Administrator: Windows PowerShell", "process": "powershell"}]
    close = _call("app_close", {"appId": "Windows PowerShell"})
    mind, _ = _with_tools(tmp_path, [close, close, close, close])

    step = mind.decide(1, "cierra la ventana Administrator: Windows PowerShell", named=named)

    assert step["kind"] == "action" and step["arguments"] == {"appId": "Windows PowerShell"}
    told = _held(mind)
    assert len(told) == 3 and all(one["error"] == "application_has_the_window_named" for one in told)
    assert told[0]["windows"] == named and "their words name that window, not the application" in told[0]["next"]
    assert "again exactly as before" not in told[0]["next"]


def test_a_name_that_is_only_a_part_of_the_title_or_another_program_closes(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    named = [{"title": "win2-a.txt - Bloc de notas", "process": "Notepad"}]
    for said, arguments in (("cierra el bloc de notas", {"appId": "Notepad"}),
                            ("cierra la ventana win2-a.txt - Bloc de notas", {"appId": "Paint"})):
        mind, _ = _with_tools(tmp_path, [_call("app_close", arguments)])
        step = mind.decide(1, said, named=named)
        assert step["kind"] == "action" and step["arguments"] == arguments
        assert _held(mind) == [], said


def test_the_window_their_words_name_whole_and_a_resolve_listed_is_the_one_that_closes(tmp_path: pathlib.Path, monkeypatch) -> None:
    # Banco CONS1, Completo: resolved by its whole title the window came back with its windowId and the model still wrote
    # app_close {appId: "powershell"} (5 of 10), whose card closes every console. The call goes as the person said it.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    named = [{"title": "Administrator: Windows PowerShell", "process": "powershell"}]
    for written in ({"appId": "powershell"}, {"appId": "Administrator: Windows PowerShell"}):
        mind, _ = _with_tools(tmp_path, [_call("window_resolve", {"applicationName": "Administrator: Windows PowerShell"}),
                                         _call("app_close", written)])
        mind.decide(1, "cierra la ventana Administrator: Windows PowerShell", named=named)
        step = mind.continue_turn(1, ONE)

        assert step["kind"] == "action" and step["arguments"] == {"windowId": "win_31"}, written
        assert _held(mind) == [], written


def test_two_windows_with_that_title_or_none_listed_do_not_choose_for_them(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    named = [{"title": "Administrator: Windows PowerShell", "process": "powershell"}]
    twice = json.dumps({"observed": {"windows": [
        {"windowId": "win_31", "processName": "powershell", "title": "Administrator: Windows PowerShell"},
        {"windowId": "win_33", "processName": "powershell", "title": "Administrator: Windows PowerShell"}]}})
    mind, _ = _with_tools(tmp_path, [_call("window_resolve", {"applicationName": "powershell"}),
                                     *[_call("app_close", {"appId": "powershell"}) for _ in range(6)]])
    mind.decide(1, "cierra la ventana Administrator: Windows PowerShell", named=named)

    step = mind.continue_turn(1, twice)

    assert step["arguments"] == {"appId": "powershell"} and len(_held(mind)) >= 1


def test_the_one_window_found_by_a_title_and_not_by_its_program_is_the_one_that_closes(tmp_path: pathlib.Path, monkeypatch) -> None:
    # Banco CONS1, Esencial: «cierra la ventana win2-b» → window_resolve {applicationName: "win2-b"} found one Bloc de notas
    # window and the model wrote app_close {appId: "Notepad"}, whose card closes every one of them.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    found = json.dumps({"observed": {"windows": [{"windowId": "win_34", "processName": "Notepad",
                                                  "title": "win2-b.txt - Bloc de notas"}]}})
    mind, _ = _with_tools(tmp_path, [_call("window_resolve", {"applicationName": "win2-b"}),
                                     _call("app_close", {"appId": "win_34"}), _call("app_close", {"appId": "Notepad"})])
    mind.decide(1, "cierra la ventana win2-b")

    step = mind.continue_turn(1, found)
    assert step["arguments"] == {"appId": "win_34"}
    step = mind.continue_turn(1, json.dumps({"status": "failed", "error": "app_not_found"}))

    assert step["kind"] == "action" and step["arguments"] == {"windowId": "win_34"} and _held(mind) == []


def test_a_look_by_the_programs_own_name_keeps_the_close_by_name(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    found = json.dumps({"observed": {"windows": [{"windowId": "win_34", "processName": "Notepad",
                                                  "title": "win2-b.txt - Bloc de notas"}]}})
    mind, _ = _with_tools(tmp_path, [_call("window_resolve", {"applicationName": "Notepad"}),
                                     _call("app_close", {"appId": "Notepad"})])
    mind.decide(1, "cierra el bloc de notas")

    step = mind.continue_turn(1, found)

    assert step["kind"] == "action" and step["arguments"] == {"appId": "Notepad"}
