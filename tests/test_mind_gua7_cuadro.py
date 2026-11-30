"""GUA7 — the dialog an application answers BAXY's close with («¿Guardar?»), without reading the person's words.

RVT1 found gua4 deciding by words (G1: a list of verbs held closes of other applications; G2: «no» + «guar…» let a
discard through and held what was said) and naming the wrong window (G3/G4). Here the mind only tells facts the program
read and never holds a button the model chose: the discard is guarded by the kernel's confirmation (C#, tied to the
click). What the mind still does by form: the same close as the one whose dialog the App checked is still waiting is not
sent again, and says so. Receipts in the shape AppCloseHandler writes (AppCloseByApplicationTests)."""
import json
from pathlib import Path

import pytest

from baxy_mind.mind import Mind
from test_mind_final import _call, _mind, _say

BUTTONS = ["Guardar", "No guardar", "Cancelar"]


def _receipt(titles: list[str], pids: list[int], window: str, buttons: list[str] = BUTTONS) -> str:
    """app.close {appId: Word} stopped at a dialog: «titles»/«processIds» are the windows it closed before (none, or
    «Informe»); ``dialog.window`` the one that asked."""
    dialog = {"processId": 5120, "window": window, "handle": 263380, "title": "Microsoft Word"}
    if buttons:
        dialog["buttons"] = buttons
    return json.dumps({"status": "failed", "error": "close_prompted", "observed": {
        "version": 1, "appId": "Word", "windows": len(titles) + 1, "closedWindows": len(titles), "processIds": pids,
        "titles": titles, "closePrompted": True, "stillOpen": True, "dialog": dialog}})


ONE_WINDOW = _receipt([], [], "Documento1 - Word")
TWO_WINDOWS = _receipt(["Informe - Word"], [5120], "Carta - Word")
# What the App tells the mind at the next turn's start (WaitingDialog.Now, read from that receipt).
TOLD = {"window": "Documento1 - Word", "appId": "Word", "title": "Microsoft Word", "buttons": BUTTONS}


def _trace(mind) -> list[dict]:
    return [json.loads(line) for line in mind.trace.read_text(encoding="utf-8").splitlines()]


def _results(mind) -> list[str]:
    return [str(m.get("content")) for m in mind.conversation if m.get("role") == "tool"]


def _note(result: str) -> str:
    """The dialog's note in a result (GUA9: the turn's end, NO_MORE_CALLS, may follow it)."""
    return next(row for row in result.splitlines() if "sigue abierta con su propio cuadro" in row)


def _after_close(tmp_path: Path, script: list) -> Mind:
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar."), *script])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, ONE_WINDOW)
    return mind


@pytest.mark.parametrize("words", ["apaga Spotify", "mata el navegador", "fuera Spotify", "kill Spotify",
                                   "quita Spotify", "cierra Spotify"])
def test_with_the_dialog_waiting_a_close_of_another_application_runs_whatever_its_verb(
        tmp_path: Path, monkeypatch, words: str) -> None:
    # RVT1 G1 (sonda C): gua4 held four of these by a list of verbs; the base ran them all.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _after_close(tmp_path, [_call("app_close", {"appId": "Spotify"})])
    step = mind.decide(3, words, dialog=TOLD)
    assert step["kind"] == "action" and step["operation"] == "app_close" and step["arguments"] == {"appId": "Spotify"}


@pytest.mark.parametrize(("words", "arguments"), [
    ("no", {"label": "No guardar"}), ("no", {"label": "Cancelar"}), ("sí", {"label": "Guardar"}),
    ("no, cancela", {"label": "Cancelar"}), ("no cancela", {"label": "No guardar"}),
    ("no mejor guárdalo", {"label": "Guardar"}), ("cierra Word sin guardar", {"label": "No guardar"}),
    ("déjalo abierto", {"label": "Cancelar"}), ("ya veré", {"index": 1}), ("ya veré", {"index": 5}),
])
def test_the_button_the_model_chose_is_never_held_nor_let_through_by_the_persons_words(
        tmp_path: Path, monkeypatch, words: str, arguments: dict) -> None:
    # RVT1 G2 (sondas A, D, G): gua4 held or let through these by matching words. The mind hands the click as the model
    # made it; a discard waits for the person's yes in the kernel (WindowsVisibleControlAdapter.PreflightAsync).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _after_close(tmp_path, [_call("input_visible_click", arguments)])
    step = mind.decide(3, words, dialog=TOLD)
    assert step["kind"] == "action" and step["operation"] == "input_visible_click" and step["arguments"] == arguments
    assert not [r for r in _trace(mind) if str(r.get("kind", "")).startswith("dialog")]


def test_an_earlier_turns_words_change_nothing_of_a_blind_click(tmp_path: Path, monkeypatch) -> None:
    # RVT1 G2 (sonda B): in gua4 «no lo guardes» said for another close let a blind «No guardar» through, and without it
    # the same click was held. Now both run the same: what the model chose, with the kernel's yes in front of a discard.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    discard = _call("input_visible_click", {"label": "No guardar"})
    steps = []
    for first in ("cierra el bloc de notas, no lo guardes", "pon algo de música"):
        mind, _ = _mind(tmp_path / first[:4], [_say("Hecho."), _call("app_close", {"appId": "Word"}), discard])
        mind.decide(1, first)
        mind.decide(2, "cierra Word")
        steps.append(mind.continue_turn(3, ONE_WINDOW))
    assert [(s["kind"], s.get("arguments")) for s in steps] == [("action", {"label": "No guardar"})] * 2


def test_the_same_close_again_while_its_dialog_waits_is_not_sent_and_says_why(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _after_close(tmp_path, [_call("app_close", {"appId": "word"}), _say("Word sigue preguntando.")])
    step = mind.decide(3, "no, cancela", dialog=TOLD)
    assert step["kind"] == "conversation"
    assert [r["kind"] for r in _trace(mind) if r.get("kind") == "dialog_close_again"] == ["dialog_close_again"]
    said = _results(mind)[-1]
    assert "already stopped at its own dialog" in said and "(the window of «Word», buttons" in said and "Documento1" not in said
    assert "«Guardar», «No guardar», «Cancelar»" in said and "the person" not in said


def test_the_same_close_runs_when_the_app_tells_no_dialog_waiting(tmp_path: Path, monkeypatch) -> None:
    # RVT1 sonda F: with no dialog told (gone, or never), the close runs as in the base.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _after_close(tmp_path, [_call("app_close", {"appId": "Word"})])
    step = mind.decide(3, "ciérralo")
    assert step["kind"] == "action" and step["operation"] == "app_close"


def test_the_close_note_names_the_window_that_asked(tmp_path: Path, monkeypatch) -> None:
    # RVT1 G3 (sonda H): «Informe» closed, «Carta» asked; gua4 named «Informe - Word» (titles[0], the closed ones).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar «Carta».")])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, TWO_WINDOWS)
    note = _note(_results(mind)[-1])
    # GUA10 (RVT10 A8): the window that asked, and not the other one the close closed.
    assert "la ventana de «Word» sigue abierta con su propio cuadro" in note and "Informe" not in note
    assert "Botones: «Guardar», «No guardar», «Cancelar»" in note


def test_the_close_note_with_the_receipt_of_one_window(tmp_path: Path, monkeypatch) -> None:
    # RVT1 G4: with one window the Core writes processIds [] and titles []; the window that asked is in the dialog.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _after_close(tmp_path, [])
    assert "la ventana de «Word» sigue abierta con su propio cuadro" in _results(mind)[-1]


def test_a_receipt_with_no_buttons_read_tells_the_dialog_and_no_call_to_press_them(tmp_path: Path, monkeypatch) -> None:
    # GUA10 (RVT10 A3): the dialog is waiting all the same (closePrompted, stillOpen); its buttons were not read.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word pregunta algo.")])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, _receipt([], [], "Documento1 - Word", buttons=[]))
    note = _note(_results(mind)[-1])
    assert "la ventana de «Word» sigue abierta con su propio cuadro esperando respuesta. Botones: no leídos.]" in note
    assert "se pulsa con" not in note


def test_the_turns_datum_is_no_note_to_the_model(tmp_path: Path, monkeypatch) -> None:
    # Measured (GUA6): a note at every turn with the dialog waiting moved the controls; the datum is not said.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_say("Vale.")])
    mind.decide(1, "pon algo de música", dialog=TOLD)
    assert not [m for m in mind.conversation if m.get("role") == "user" and "cuadro" in str(m.get("content"))]


@pytest.mark.parametrize(("open_", "fate"), [(True, "sigue abierta"),
                                             (False, "ya no está abierta")])
def test_a_click_that_answered_the_dialog_says_what_was_read_of_it(
        tmp_path: Path, monkeypatch, open_: bool, fate: str) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _after_close(tmp_path, [_call("input_visible_click", {"label": "Cancelar"}), _say("Hecho.")])
    mind.decide(3, "cancela", dialog=TOLD)
    mind.continue_turn(4, json.dumps({"status": "completed", "verification": "readback", "observed": {
        "version": 1, "label": "Cancelar", "surfaceChanged": True, "window": "Microsoft Word", "dialogClosed": True,
        "owner": "Documento1 - Word", "ownerOpen": open_}}))
    assert f"se pulsó «Cancelar»; el cuadro ya no está; la ventana de owner {fate}." in _results(mind)[-1]


def test_the_held_close_says_how_its_buttons_are_pressed_when_the_profile_has_the_click(
        tmp_path: Path, monkeypatch) -> None:
    # Measured (GUA7, Radeon): with the fact alone the 4B answered «no, cancela» in words and pressed nothing (0 of 6).
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar."),
                               _call("app_close", {"appId": "Word"}), _say("Word sigue preguntando.")])
    monkeypatch.setattr(mind, "_dialog_press", lambda words: words.format(click="input_visible_click"))
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, ONE_WINDOW)
    mind.decide(3, "no, cancela", dialog=TOLD)
    assert "«Cancelar»; each one is pressed with input_visible_click and its label)" in _results(mind)[-1]


def test_once_the_dialog_is_answered_in_the_turn_a_close_of_that_application_runs(tmp_path: Path, monkeypatch) -> None:
    # Revisión de GUA7 (N1): the dialog told at the turn's start, answered by a click in that same turn, waits no more.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _after_close(tmp_path, [_call("input_visible_click", {"label": "Cancelar"}),
                                   _call("app_close", {"appId": "Word"})])
    mind.decide(3, "cancela y ciérralo de nuevo", dialog=TOLD)
    step = mind.continue_turn(4, json.dumps({"status": "completed", "verification": "readback", "observed": {
        "version": 1, "label": "Cancelar", "surfaceChanged": True, "window": "Microsoft Word", "dialogClosed": True,
        "owner": "Documento1 - Word", "ownerOpen": True}}))
    assert step["kind"] == "action" and step["operation"] == "app_close"
    assert not [r for r in _trace(mind) if r.get("kind") == "dialog_close_again"]


def test_the_close_note_tells_facts_and_no_rule_for_the_persons_next_words(tmp_path: Path, monkeypatch) -> None:
    # GUA8: the note stays in the conversation the next turns read. «Si sus palabras piden otra cosa, hazla como siempre»
    # made the 4B act on «espera un momento» (baxy_settings_set proposals 30m, 7 of 10; base 0; Radeon, sec_gua6_3):
    # the note says what was read (the window, its buttons, how they are pressed), nothing on what to do next.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    note = _note(_results(_after_close(tmp_path, []))[-1])
    assert note.startswith("[Nota interna, no la escribió la persona: la ventana de «Word» sigue abierta")  # RVT10 A8
    assert "Botones: «Guardar», «No guardar», «Cancelar»" in note
    assert "palabras" not in note and "hazla" not in note
