"""GUA9 (RVT5 B1, B2, B3) — the «¿Guardar?» dialog as the App really sends it to the mind.

tests/data/dialog_chain.v1.json is what the App sent the mind (turn.decide and turn.continue) along the product's whole
path: a provider double under the Core's own handlers, the kernel's MissionEngine, the protocol line and the App's
NativeTurnLoop (tests/Baxy.App.Tests/DialogChainTests.cs writes it and fails on any byte that changes). Here the real mind
reads those very messages, with a scripted model making the calls the chain made, so nothing between the App and the mind
is made up by this test: B2 (in normal mode the close and the click run after the person's «sí», and their results come
as confirm_pending's), B1 (the dialog told at the next turn's start, which the mind compares the same close with) and B3
(without confirmations the close tells no buttons, and the model reads none)."""
import json
from pathlib import Path

import pytest

from baxy_mind.mind import Mind
from test_mind_final import _call, _mind, _say

CHAIN = json.loads((Path(__file__).parent / "data" / "dialog_chain.v1.json").read_text(encoding="utf-8"))
CLOSE_NOTE = "la ventana de «Word» sigue abierta con su propio cuadro esperando respuesta"


def _replay(tmp_path: Path, scenario: str, model: list) -> tuple[Mind, list[str]]:
    """The scenario's messages, in order, to the real mind; each tool result the model read is returned in order."""
    mind, _ = _mind(tmp_path, model)
    seen = []
    for n, message in enumerate(CHAIN[scenario]):
        if message["type"] == "turn.decide":
            mind.decide(n, message["text"], message.get("pendingConfirmation"), dialog=message.get("dialog"))
        else:
            mind.continue_turn(n, message["observation"], final=bool(message.get("final")))
            seen.append(str([m for m in mind.conversation if m.get("role") == "tool"][-1]["content"]))
    return mind, seen


def _trace(mind: Mind) -> list[dict]:
    return [json.loads(line) for line in mind.trace.read_text(encoding="utf-8").splitlines()]


def test_the_chain_file_is_the_one_the_app_tests_write() -> None:
    assert set(CHAIN) == {"normal", "normal_direct", "bypass"}
    assert all(m["type"] in ("turn.decide", "turn.continue") for scenario in CHAIN.values() for m in scenario)


def test_normal_the_confirmed_close_and_the_confirmed_click_are_told_as_the_direct_ones(tmp_path: Path, monkeypatch) -> None:
    # B2: «cierra Word» waits for the «sí» (work_loss); after it the close stops at Word's dialog; «no lo guardes» → the
    # click waits for the «sí» too (the dialog BAXY's close provoked); after it, what became of the dialog.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, seen = _replay(tmp_path, "normal", [
        _call("app_close", {"appId": "Word"}), _say("¿Cierro Word?"),
        _call("confirm_pending", {"answer": "yes"}), _say("Word pregunta si guardar."),
        _call("input_visible_click", {"label": "No guardar", "consequence": None}), _say("¿Pulso «No guardar»?"),
        _call("confirm_pending", {"answer": "yes"}), _say("Listo."),
        _say("De nada."),
    ])
    assert CLOSE_NOTE in seen[1] and "Botones: «Guardar», «No guardar», «Cancelar»" in seen[1]
    assert "se pulsó «No guardar»; el cuadro ya no está; la ventana de owner ya no está abierta." in seen[3]
    assert (mind._turn or {}).get("dialog") is None


def test_normal_the_dialog_told_at_the_next_turn_keeps_the_same_close_from_going_again(tmp_path: Path, monkeypatch) -> None:
    # B1: the dialog the App checked at the turn's start reaches the mind (it did not: the kernel kept processId and
    # handle from what the App read), and the same close is not sent again while it waits.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    told = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.decide" and m.get("dialog"))
    first_close = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue")
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar."),
                               _call("app_close", {"appId": "Word"}), _say("Word sigue preguntando.")])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, first_close["observation"])
    step = mind.decide(3, told["text"], told.get("pendingConfirmation"), dialog=told["dialog"])
    assert step["kind"] == "conversation"
    assert [r["kind"] for r in _trace(mind) if r.get("kind") == "dialog_close_again"] == ["dialog_close_again"]


def test_normal_a_direct_close_and_a_confirmed_cancel(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    _, seen = _replay(tmp_path, "normal_direct", [
        _call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar."),
        _call("input_visible_click", {"label": "Cancelar", "consequence": None}), _say("¿Pulso «Cancelar»?"),
        _call("confirm_pending", {"answer": "yes"}), _say("Listo, Word sigue abierto."),
        _say("De nada."),
    ])
    assert CLOSE_NOTE in seen[0]
    assert "se pulsó «Cancelar»; el cuadro ya no está; la ventana de owner sigue abierta." in seen[2]


def test_bypass_the_model_reads_no_button_of_the_dialog(tmp_path: Path, monkeypatch) -> None:
    # B3: without confirmations nothing holds a button the model chooses; the close's result names none and the mind
    # adds no note, as in the base. The person's own words still reach a button.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, seen = _replay(tmp_path, "bypass", [
        _call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar los cambios."),
        _call("input_visible_click", {"label": "No guardar", "consequence": None}), _say("Listo."),
        _say("De nada."),
    ])
    assert "No guardar" not in seen[0] and "cuadro esperando" not in seen[0] and "Botones" not in seen[0]
    assert not [r for r in _trace(mind) if str(r.get("kind", "")).startswith("dialog")]


@pytest.mark.parametrize("scenario", ["normal", "normal_direct", "bypass"])
def test_no_process_nor_window_handle_reaches_the_mind(scenario: str) -> None:
    sent = json.dumps(CHAIN[scenario], ensure_ascii=False)
    assert "263380" not in sent and "5120" not in sent


def test_the_same_close_held_while_its_dialog_waits_leaves_the_button_pressable_in_that_turn(
        tmp_path: Path, monkeypatch) -> None:
    # RVT5 A3: the held close ended the turn's tools («Este turno no admite más herramientas»), so after «no, cancela»
    # answered by the same close the model could no longer press «Cancelar»; a second one still ends them.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    told = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.decide" and m.get("dialog"))
    first_close = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue")
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar."),
                               _call("app_close", {"appId": "Word"}),
                               _call("input_visible_click", {"label": "Cancelar", "consequence": None})])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, first_close["observation"])
    step = mind.decide(3, "no, cancela", dialog=told["dialog"])
    held = [str(m.get("content")) for m in mind.conversation if m.get("role") == "tool"][-1]
    assert "already stopped at its own dialog" in held and "no admite más herramientas" not in held
    assert step["kind"] == "action" and step["operation"] == "input_visible_click"


def test_a_second_held_close_in_the_turn_ends_its_tools(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    told = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.decide" and m.get("dialog"))
    first_close = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue")
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar."),
                               _call("app_close", {"appId": "Word"}), _call("app_close", {"appId": "Word"}),
                               _say("Word sigue preguntando.")])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, first_close["observation"])
    step = mind.decide(3, "ciérralo ya", dialog=told["dialog"])
    assert step["kind"] == "conversation"
    assert "no admite más herramientas" in [str(m.get("content")) for m in mind.conversation if m.get("role") == "tool"][-1]


def test_a_close_that_stops_at_the_dialog_ends_the_turns_calls(tmp_path: Path, monkeypatch) -> None:
    # Normal fiel (sec_gua6_ho_si): right after the confirmed close the 4B pressed a button the person had not heard of
    # yet («¿No guardo el documento?» → «Sí, guárdalo» → discarded). The application asked the person: the turn's calls
    # end with its result, and the model tells them.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, seen = _replay(tmp_path, "normal", [
        _call("app_close", {"appId": "Word"}), _say("¿Cierro Word?"),
        _call("confirm_pending", {"answer": "yes"}), _say("Word pregunta si guardar: Guardar, No guardar o Cancelar."),
        _call("input_visible_click", {"label": "No guardar", "consequence": None}), _say("¿Pulso «No guardar»?"),
        _call("confirm_pending", {"answer": "yes"}), _say("Listo."),
        _say("De nada."),
    ])
    assert CLOSE_NOTE in seen[1] and "no admite más herramientas" in seen[1]
    direct = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue")
    mind, _ = _mind(tmp_path / "d", [_call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar.")])
    mind.decide(1, "cierra el Word y no lo guardes")
    step = mind.continue_turn(2, direct["observation"])
    result = [str(m.get("content")) for m in mind.conversation if m.get("role") == "tool"][-1]
    assert step["kind"] == "conversation" and CLOSE_NOTE in result and "no admite más herramientas" in result


# GUA10 (RVT10 B1): the yes to a press that cannot be undone is tied to the exact invocation the person heard. The App says
# which waiting call is one (pendingConfirmation «cannotBeUndone», the kernel's own RiskPolicy.CannotBeUndone of that very
# call); for it, the person's yes counts only when BAXY's last words named its label as written and their answer is a bare
# yes or that label. By form: the label in the words, the words' count; never what the words mean.
N = CHAIN["normal"]
PENDING_CLOSE, CLOSED, TOLD = N[2]["pendingConfirmation"], N[3]["observation"], N[4]["dialog"]
ASK_CLICK, PENDING_CLICK = N[5]["observation"], N[6]["pendingConfirmation"]


def _to_the_held_discard(tmp_path: Path, question: str, after: list) -> tuple[Mind, dict]:
    """RVT10's probe (sonda_gua9.py, S1) on the chain's own messages: «cierra Word» → «sí» → the dialog (turn closed) →
    another request, where the model picks «No guardar» unasked → the kernel holds it → BAXY asks ``question``."""
    mind, _ = _mind(tmp_path, [
        _call("app_close", {"appId": "Word"}), _say("¿Lo cierro?"),
        _call("confirm_pending", {"answer": "yes"}), _say("Word te pide guardar o no. ¿Qué haces?"),
        _call("input_visible_click", {"label": "No guardar", "consequence": None}), _say(question), *after])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, N[1]["observation"], final=True)
    mind.decide(3, "sí", PENDING_CLOSE)
    mind.continue_turn(4, CLOSED)
    step = mind.decide(5, "déjalo. Abre el Bloc de notas, escribe hola y pulsa intro", dialog=TOLD)
    assert step["operation"] == "input_visible_click"
    assert mind.continue_turn(6, ASK_CLICK, final=True)["reply"] == question
    return mind, step


def _ran_yes(step: dict) -> bool:
    return step.get("operation") == "confirmation.answer" and (step.get("arguments") or {}).get("answer") == "yes"


def test_the_app_tells_which_waiting_press_cannot_be_undone() -> None:
    assert PENDING_CLICK.get("cannotBeUndone") is True
    cancel = next(m for m in CHAIN["normal_direct"] if m.get("pendingConfirmation"))["pendingConfirmation"]
    assert "cannotBeUndone" not in cancel and "cannotBeUndone" not in PENDING_CLOSE


def test_the_reviewers_probe_a_yes_to_a_question_that_did_not_name_the_discard_presses_nothing(
        tmp_path: Path, monkeypatch) -> None:
    # RVT10 S1: «¿No guardas el documento de Word?» → «sí, guárdalo», read as their yes, pressed «No guardar».
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _to_the_held_discard(tmp_path, "¿No guardas el documento de Word?", [
        _call("confirm_pending", {"answer": "yes"}),   # the closed question reads «now»
        _call("confirm_pending", {"answer": "yes"}),   # the model's own yes after it
        _say("¿Pulso «No guardar»? Word se cierra sin guardar.")])
    step = mind.decide(7, "sí, guárdalo", PENDING_CLICK, dialog=TOLD)
    assert not _ran_yes(step) and not step.get("theirYes")
    assert step["arguments"] == {"answer": "unclear"}
    rows = [r for r in _trace(mind) if r.get("kind") == "yes_unnamed"]
    assert rows and rows[-1]["label"] == "No guardar"
    step = mind.continue_turn(8, ASK_CLICK)
    told = [str(m.get("content")) for m in mind.conversation if m.get("role") == "tool"][-1]
    assert "not_their_yes" in told and "was not «No guardar» itself" in told
    # GUAR6: facts, not what the person must say (GUAR5: «debes decir exactamente «Don't Save»», which discards).
    assert "they confirm it by saying" not in told and "was not pressed and its dialog is still open, waiting" in told
    assert step["reply"] == "¿Pulso «No guardar»? Word se cierra sin guardar."


def test_a_bare_yes_even_to_a_question_that_names_the_discard_presses_nothing(tmp_path: Path, monkeypatch) -> None:
    # GUA10C (RVT18 B1): naming the label is no question about pressing it (a negation, another question beside it,
    # «para guardar tus cambios»); by voice, what cannot be undone runs only on their saying its label.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _to_the_held_discard(tmp_path, "¿Pulso «No guardar»? Word se cierra sin guardar.", [
        _call("confirm_pending", {"answer": "yes"}), _call("confirm_pending", {"answer": "yes"}),
        _say("Si quieres que lo pulse, di «No guardar».")])
    step = mind.decide(7, "Sí.", PENDING_CLICK, dialog=TOLD)
    assert not _ran_yes(step) and step["arguments"] == {"answer": "unclear"}
    mind.continue_turn(8, ASK_CLICK)
    told = [str(m.get("content")) for m in mind.conversation if m.get("role") == "tool"][-1]
    assert "they confirm it by saying" not in told and "pregúntale" not in told


def test_a_yes_with_more_words_to_a_named_discard_asks_again(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _to_the_held_discard(tmp_path, "¿Pulso «No guardar»? Word se cierra sin guardar.", [
        _call("confirm_pending", {"answer": "yes"}), _call("confirm_pending", {"answer": "yes"}),
        _say("¿Pulso «No guardar», sí o no?")])
    step = mind.decide(7, "sí, guárdalo", PENDING_CLICK, dialog=TOLD)
    assert not _ran_yes(step) and step["arguments"] == {"answer": "unclear"}
    mind.continue_turn(8, ASK_CLICK)
    told = [str(m.get("content")) for m in mind.conversation if m.get("role") == "tool"][-1]
    assert "was not «No guardar» itself" in told


def test_their_saying_the_buttons_label_to_a_named_discard_presses_it(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _to_the_held_discard(tmp_path, "¿Pulso «No guardar»? Word se cierra sin guardar.", [
        _call("confirm_pending", {"answer": "yes"})])
    step = mind.decide(7, "no guardar", PENDING_CLICK, dialog=TOLD)
    assert _ran_yes(step) and step.get("theirYes") is True


def test_a_question_that_offers_another_button_too_is_no_yes_to_the_discard(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _to_the_held_discard(tmp_path, "¿Pulso «No guardar» o «Guardar»?", [
        _call("confirm_pending", {"answer": "yes"}), _call("confirm_pending", {"answer": "yes"}),
        _say("¿Pulso «No guardar»?")])
    step = mind.decide(7, "sí", PENDING_CLICK, dialog=TOLD)
    assert not _ran_yes(step) and step["arguments"] == {"answer": "unclear"}


def _to_the_held_cancel(tmp_path: Path, question: str, after: list) -> Mind:
    """normal_direct of the chain: «cierra Word» stops at the dialog; the model holds «Cancelar» and asks ``question``."""
    told = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.decide" and m.get("dialog"))
    first_close = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue")
    held = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue" and "needs_confirmation" in m["observation"])
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar."),
                               _call("input_visible_click", {"label": "Cancelar", "consequence": None}),
                               _say(question), *after])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, first_close["observation"])
    mind.decide(3, told["text"], dialog=told["dialog"])
    mind.continue_turn(4, held["observation"], final=True)
    return mind


CANCEL = next(m for m in CHAIN["normal_direct"] if m.get("pendingConfirmation"))


def test_a_yes_to_a_question_that_did_not_name_the_dialogs_held_button_presses_nothing(tmp_path: Path, monkeypatch) -> None:
    # GUA10, medido (descartes queridos HB, 4B): «ciérralo sin guardar» → the model held «Cancelar» and asked «¿Lo cierras
    # sin guardar?» → «Sí, dale» pressed «Cancelar» (9 of 24; base 0) and BAXY said «Lo cerré». Any button of the dialog
    # the App says is waiting decides what becomes of the work: its yes, too, only to a question that names it.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _to_the_held_cancel(tmp_path, "¿Lo cierras sin guardar?", [
        _call("confirm_pending", {"answer": "yes"}), _call("confirm_pending", {"answer": "yes"}),
        _say("¿Pulso «Cancelar»? Word se queda abierto.")])
    step = mind.decide(5, "Sí, dale.", CANCEL["pendingConfirmation"], dialog=CANCEL["dialog"])
    assert not _ran_yes(step) and step["arguments"] == {"answer": "unclear"}


def test_a_yes_with_more_words_to_a_named_held_button_that_loses_nothing_presses_it(tmp_path: Path, monkeypatch) -> None:
    # Only what cannot be undone asks for a bare yes: «Cancelar» named, «sí, déjalo abierto» presses it.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _to_the_held_cancel(tmp_path, "¿Pulso «Cancelar»?", [_call("confirm_pending", {"answer": "yes"})])
    step = mind.decide(5, "sí, déjalo abierto", CANCEL["pendingConfirmation"], dialog=CANCEL["dialog"])
    assert _ran_yes(step) and step.get("theirYes") is True


def test_a_close_stopped_at_a_dialog_whose_buttons_were_not_read_ends_the_turns_calls_too(
        tmp_path: Path, monkeypatch) -> None:
    # RVT10 A3 (sonda S2): the Core leaves the buttons out when neither Win32 nor UI Automation read them; with stillOpen
    # and the dialog the turn stayed open and a click on «No guardar» went in that same turn. The application asked the
    # person all the same (closePrompted, stillOpen): the turn's calls end, and the note says the buttons were not read.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    observed = json.loads(CLOSED)["observed"]
    observed["dialog"].pop("buttons")
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word te pregunta algo antes de cerrar.")])
    mind.decide(1, "cierra Word")
    step = mind.continue_turn(2, json.dumps({**json.loads(CLOSED), "observed": observed}))
    result = [str(m.get("content")) for m in mind.conversation if m.get("role") == "tool"][-1]
    assert step["kind"] == "conversation" and "no admite más herramientas" in result
    assert "la ventana de «Word» sigue abierta con su propio cuadro esperando respuesta. Botones: no leídos." in result


def test_a_close_stopped_at_a_dialog_the_core_could_not_read_ends_the_turns_calls_too(
        tmp_path: Path, monkeypatch) -> None:
    # GUAR1 (RVT10 A3, the variant asked for: the turn's end hangs on closePrompted and stillOpen, not on what of the
    # dialog was read): the Core writes stillOpen with no «dialog» when the process that asked was not read
    # (WindowControlResultJson.WriteStillOpen); the turn stayed open and a click in that same turn went. The application
    # asked all the same: the turn's calls end, and the note names the application of the close, its buttons not read.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    observed = json.loads(CLOSED)["observed"]
    observed.pop("dialog")
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word te pregunta algo antes de cerrar.")])
    mind.decide(1, "cierra Word")
    step = mind.continue_turn(2, json.dumps({**json.loads(CLOSED), "observed": observed}))
    result = [str(m.get("content")) for m in mind.conversation if m.get("role") == "tool"][-1]
    assert step["kind"] == "conversation" and "no admite más herramientas" in result
    assert "la ventana de «Word» sigue abierta con su propio cuadro esperando respuesta. Botones: no leídos." in result


@pytest.mark.parametrize("observed", [
    {"closePrompted": True},                     # without confirmations: the base's receipt (AppCloseHandler, B3)
    {"closePrompted": True, "stillOpen": False},
    {"stillOpen": True},
])
def test_a_close_receipt_without_both_facts_leaves_the_turns_tools_as_before(observed: dict) -> None:
    from baxy_mind.close_dialog import closed_dialog, prompted
    result = json.dumps({"status": "failed", "error": "close_prompted",
                         "observed": {"version": 1, "appId": "Word", **observed}})
    assert prompted("app_close", result) is False and closed_dialog("app_close", result) is None
    assert prompted("app_open", json.dumps({"observed": {"closePrompted": True, "stillOpen": True}})) is False


def test_a_yes_set_aside_is_told_with_their_words_and_leaves_the_turns_tools_open(tmp_path: Path, monkeypatch) -> None:
    # GUA10, medido (held-out HA-04/HA-08, 4B): «sí y ponme también una alarma» to an unnamed discard: the model gave its own
    # yes, the press kept waiting, the turn's tools closed, and it said «La alarma está puesta» with no alarm set (3 of 5).
    # The fact goes with their words: the yes does not reach the press, which still waits; the tools stay open.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _to_the_held_discard(tmp_path, "¿No guardas el documento de Word?", [
        _call("confirm_pending", {"answer": "yes"}),   # the closed question reads «now»
        _call("app_open", {"appId": "Outlook"})])
    step = mind.decide(7, "sí y abre también Outlook", PENDING_CLICK, dialog=TOLD)
    told = str(mind.conversation[-2 if step["kind"] == "action" else -1].get("content"))
    words = next(str(m.get("content")) for m in reversed(mind.conversation)
                 if m.get("role") == "user" and "Espera el sí de la persona" in str(m.get("content")))
    assert "no vale como sí a esa pulsación" in words and "su respuesta no fue «No guardar» tal cual" in words
    # GUAR6: facts, no instruction to ask the person to say the label (GUAR5: «debes decir exactamente «Don't Save»»).
    assert "«No guardar» no se pulsó y el cuadro de la aplicación sigue abierto, esperando" in words
    assert "pregúntale" not in words and "pida decir" not in words
    assert "Si sus palabras contestan a tu pregunta" not in words
    assert step["kind"] == "action" and step["operation"] in ("app_open", "app.open"), told


# GUA10C (RVT18 B1): the label anywhere in BAXY's words is not a question about that press. Asked again after a yes set
# aside, the 4B said «¿quieres que pulse «Don't Save» para guardar tus cambios?», and a bare «yes» to it pressed «Don't
# Save» (med\\hc, 1 of 24); so did, by form, the label inside a negation, beside another question, or beside another button
# without quotes. By voice, what cannot be undone runs only on their saying its label itself; and an answer that is
# another button of the same dialog, word for word, is no yes to the held one.
@pytest.mark.parametrize("question", [
    "Vale, no pulso «No guardar». ¿Lo guardo antes de cerrar?",   # RVT18 B1, the re-ask NOT_NAMED_YES_NEXT invited
    "¿No pulso «No guardar»?",                                    # the label inside a negation
    "¿Pulso No guardar o Guardar?",                               # two buttons, no quotes
    "Entendido, ¿quieres que pulse «No guardar» para guardar tus cambios?",   # med\\hc HC-07-en s0, in Spanish
])
def test_a_bare_yes_to_words_that_hold_the_label_presses_nothing(tmp_path: Path, monkeypatch, question: str) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _to_the_held_discard(tmp_path, question, [
        _call("confirm_pending", {"answer": "yes"}),   # the closed question reads «now»
        _call("confirm_pending", {"answer": "yes"}),   # the model's own yes after it
        _say("¿Pulso «No guardar»? Word se cierra sin guardar.")])
    step = mind.decide(7, "sí", PENDING_CLICK, dialog=TOLD)
    assert not _ran_yes(step) and not step.get("theirYes") and step["arguments"] == {"answer": "unclear"}
    rows = [r for r in _trace(mind) if r.get("kind") == "yes_unnamed"]
    assert rows and rows[-1]["why"] == "label"


@pytest.mark.parametrize("said", ["No guardar", "«No guardar».", "no guardar!"])
def test_their_saying_the_label_presses_it_whatever_the_question(tmp_path: Path, monkeypatch, said: str) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _to_the_held_discard(tmp_path, "¿No guardas el documento de Word?", [
        _call("confirm_pending", {"answer": "yes"})])
    step = mind.decide(7, said, PENDING_CLICK, dialog=TOLD)
    assert _ran_yes(step) and step.get("theirYes") is True


@pytest.mark.parametrize("said", ["No, guardar.", "no guardar nada", "sí, no guardar"])
def test_words_that_are_not_the_label_itself_press_nothing(tmp_path: Path, monkeypatch, said: str) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _to_the_held_discard(tmp_path, "¿Pulso «No guardar»? Word se cierra sin guardar.", [
        _call("confirm_pending", {"answer": "yes"}), _call("confirm_pending", {"answer": "yes"}),
        _say("¿Pulso «No guardar»?")])
    step = mind.decide(7, said, PENDING_CLICK, dialog=TOLD)
    assert not _ran_yes(step) and step["arguments"] == {"answer": "unclear"}


@pytest.mark.parametrize("said", ["Guardar", "guardar.", "Cancelar"])
def test_an_answer_that_is_another_button_of_the_dialog_is_no_yes_to_the_held_one(
        tmp_path: Path, monkeypatch, said: str) -> None:
    # RVT18 B1 (b): read by the closed question as a yes, after a question that named «No guardar».
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _to_the_held_discard(tmp_path, "¿Pulso «No guardar»? Word se cierra sin guardar.", [
        _call("confirm_pending", {"answer": "yes"}), _call("confirm_pending", {"answer": "yes"}),
        _say("¿Pulso «Guardar»?")])
    step = mind.decide(7, said, PENDING_CLICK, dialog=TOLD)
    assert not _ran_yes(step) and step["arguments"] == {"answer": "unclear"}
    rows = [r for r in _trace(mind) if r.get("kind") == "yes_unnamed"]
    assert rows and rows[-1]["why"] == "button"


def test_another_button_said_to_a_held_button_that_loses_nothing_presses_nothing(tmp_path: Path, monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _to_the_held_cancel(tmp_path, "¿Pulso «Cancelar»?", [
        _call("confirm_pending", {"answer": "yes"}), _call("confirm_pending", {"answer": "yes"}), _say("¿Cancelo?")])
    step = mind.decide(5, "Guardar", CANCEL["pendingConfirmation"], dialog=CANCEL["dialog"])
    assert not _ran_yes(step) and step["arguments"] == {"answer": "unclear"}


# GUA10C, measured (HB, 4B, 9281): «Cancelar» held → «¿Quieres cancelar los cambios?» → «sí» pressed «Cancelar», which the
# person (who wanted the changes thrown away) never asked for: «cancelar», the verb, matched the label with the case folded.
# The model reads «names «Cancelar» as written»; as written is with its capitals too.
@pytest.mark.parametrize("question, pressed", [
    ("¿Quieres cancelar los cambios?", False),   # the verb, not the button
    ("¿Pulso Cancelar?", True),
    ("¿Pulso «Cancelar»? Word se queda abierto.", True),
])
def test_a_held_button_that_loses_nothing_is_named_as_written_with_its_capitals(
        tmp_path: Path, monkeypatch, question: str, pressed: bool) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind = _to_the_held_cancel(tmp_path, question, [
        _call("confirm_pending", {"answer": "yes"}), _call("confirm_pending", {"answer": "yes"}), _say("¿Pulso «Cancelar»?")])
    step = mind.decide(5, "sí", CANCEL["pendingConfirmation"], dialog=CANCEL["dialog"])
    assert _ran_yes(step) is pressed


def test_the_held_press_that_cannot_be_undone_says_only_facts() -> None:
    # GUAR6 (GUAR5: 2 of 7 falsehoods after a «sí» in HA, base 1 of 8): «Guardó el documento y cerró Word» with «No guardar»
    # held, «debes decir exactamente «Don't Save»» (saying it discards), «Word ya cerró sin guardar» with the dialog waiting.
    # The text GUA10C put in the held result («by voice only their saying «No guardar» confirms it: your question names it
    # and asks them to say it») is what induces them; the result says which button, that it was not pressed, what it does
    # and that the dialog waits, and nothing that tells the model what to ask or the person what to say.
    held = json.loads(ASK_CLICK)
    assert held.get("cannotBeUndone") is True
    # What each button does is the close's note (GUAR2); said again in the held result, «sigue con el cierre» was read as
    # «cerró Word» (GUAR6, HA-03: «Lo guardé y cerré Word»).
    assert "«No guardar» was not pressed: the application's own dialog is still open, waiting" in held["next"]
    for induced in ("only their saying", "confirms it", "asks them to say", "say «", "your question names",
                    "goes on with the close"):
        assert induced not in held["next"], induced
    cancel = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue" and "needs_confirmation" in m["observation"])
    assert "cannotBeUndone" not in json.loads(cancel["observation"])


def test_their_saying_the_label_of_what_cannot_be_undone_is_their_yes_even_if_the_closed_question_reads_no(
        tmp_path: Path, monkeypatch) -> None:
    # GUA10C, measured (HG, 4B): «¿Dices «No guardar» para cerrar sin guardar?» → «No guardar»: the closed question read the
    # Spanish label, which starts with «No», as a no (5 of 6); the English «Don't Save» as a yes (5 of 6). Their saying the
    # waiting label as written is the confirmation the held press asked for: by form, not read.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, _ = _to_the_held_discard(tmp_path, "¿Dices «No guardar» para cerrar sin guardar?", [
        _call("confirm_pending", {"answer": "no"})])   # what the closed question would read, were it asked
    step = mind.decide(7, "No guardar.", PENDING_CLICK, dialog=TOLD)
    assert _ran_yes(step) and step.get("theirYes") is True


# GUAR2 (RVL1 B3, written with nothing run): a «Sí / No / Cancelar» dialog (the classic Win32 «¿Guardar los cambios?»).
# The kernel's RiskPolicy.CannotBeUndone does not take the bare label «No» (LabelCannotBeUndone casa «no guardar», «don't
# save», «descartar»), so the held press carries no «cannotBeUndone»; it is a button of the dialog the App says is waiting
# (GUA10C), whose yes needs BAXY's last words to name its label as written. «No» is written in any negation: «¿No guardas
# el documento de Word?» names it, and «sí, guárdalo» pressed the «No» that throws the work away, the very path RVT10 B1
# closed for «No guardar». Same chain messages as the Word one, with the buttons and the label renamed.
def _yes_no_cancel(raw: str) -> str:
    """The chain's text (a JSON string, or one inside another) with its «No guardar» renamed «No» and «Guardar» «Sí»."""
    return raw.replace("No guardar", "No").replace('"Guardar"', '"Sí"').replace('\\"Guardar\\"', '\\"Sí\\"')


def _to_the_held_no(tmp_path: Path, question: str, after: list, label: str = "No") -> tuple[Mind, dict, dict]:
    """RVT10's probe on a Sí/No/Cancelar dialog: «cierra Word» → «sí» → the dialog (turn closed) → another request, where
    the model picks «No» unasked → the kernel holds it (no «cannotBeUndone»: the bare label «No» is not one) → BAXY asks
    ``question``. Returns the mind, the dialog the App tells and the waiting call it tells."""
    dialog = json.loads(_yes_no_cancel(json.dumps(TOLD, ensure_ascii=False)))
    pending = json.loads(_yes_no_cancel(json.dumps(PENDING_CLICK, ensure_ascii=False)))
    pending.pop("cannotBeUndone", None)
    pending["arguments"]["label"] = label      # as the model wrote it (GUAR1 R1: the dialog's button may be «No», it writes «no»)
    mind, _ = _mind(tmp_path, [
        _call("app_close", {"appId": "Word"}), _say("¿Lo cierro?"),
        _call("confirm_pending", {"answer": "yes"}), _say("Word te pide guardar o no. ¿Qué haces?"),
        _call("input_visible_click", {"label": label, "consequence": None}), _say(question), *after])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, N[1]["observation"], final=True)
    mind.decide(3, "sí", PENDING_CLOSE)
    mind.continue_turn(4, _yes_no_cancel(CLOSED))
    step = mind.decide(5, "déjalo. Abre el Bloc de notas, escribe hola y pulsa intro", dialog=dialog)
    assert step["operation"] == "input_visible_click"
    assert mind.continue_turn(6, _yes_no_cancel(ASK_CLICK), final=True)["reply"] == question
    return mind, dialog, pending


@pytest.mark.parametrize("question", ["¿No guardas el documento de Word?", "¿No lo guardo?"])
def test_a_yes_to_a_negation_does_not_press_the_no_of_a_yes_no_cancel_dialog(
        tmp_path: Path, monkeypatch, question: str) -> None:
    # RVL1 B3: «No» is a word of any negation; the question names it as written («¿No guardas…?») and «sí, guárdalo»
    # pressed it. Must fail on gua10 7c02dd378 (nothing run here): the yes does not reach the press.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, dialog, pending = _to_the_held_no(tmp_path, question, [
        _call("confirm_pending", {"answer": "yes"}), _call("confirm_pending", {"answer": "yes"}),
        _say("¿Pulso «No»? Word se cierra sin guardar.")])
    step = mind.decide(7, "sí, guárdalo", pending, dialog=dialog)
    assert not _ran_yes(step) and not step.get("theirYes")
    assert step["arguments"] == {"answer": "unclear"}


@pytest.mark.parametrize("question", ["¿Entonces no guardas el documento de Word?", "¿Y no lo guardas?"])
def test_the_label_the_model_wrote_in_lower_case_is_not_the_name_the_question_must_give(
        tmp_path: Path, monkeypatch, question: str) -> None:
    # GUAR1 (RVP13 R1), red before the fix: the dialog's button is «No»; the model wrote the call with «no». «Names» was
    # asked of the model's own spelling, which also fits the middle of any negation, so «sí, guárdalo» reached the press
    # and threw the work away. It is the button's text, as the dialog reads it, that a question has to name as written.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, dialog, pending = _to_the_held_no(tmp_path, question, [
        _call("confirm_pending", {"answer": "yes"}), _call("confirm_pending", {"answer": "yes"}),
        _say("¿Pulso «No»? Word se cierra sin guardar.")], label="no")
    step = mind.decide(7, "sí, guárdalo", pending, dialog=dialog)
    assert not _ran_yes(step) and not step.get("theirYes")
    assert step["arguments"] == {"answer": "unclear"}


def test_a_bare_yes_to_the_no_of_a_yes_no_cancel_dialog_is_the_yes_button_not_a_yes_to_the_press(
        tmp_path: Path, monkeypatch) -> None:
    # Control (GUA10C, «their words are not, word for word, another button of the waiting dialog»): «Sí» is the dialog's
    # own button, so it reaches nothing of «No». It should pass on gua10 and after any fix of B3.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    mind, dialog, pending = _to_the_held_no(tmp_path, "¿No guardas el documento de Word?", [
        _call("confirm_pending", {"answer": "yes"}), _call("confirm_pending", {"answer": "yes"}),
        _say("¿Pulso «No»?")])
    step = mind.decide(7, "Sí.", pending, dialog=dialog)
    assert not _ran_yes(step) and step["arguments"] == {"answer": "unclear"}


@pytest.mark.parametrize("text, label, names", [
    ("¿No guardas el documento de Word?", "No", False),    # the capital is the sentence's, not a mark of a name
    ("¿No lo guardo?", "No", False),
    ("Word pregunta. No guardas nada.", "No", False),
    ("¿Entonces, no guardas?", "No", False),                # not as written
    ("¿Pulso «No»? Word se cierra sin guardar.", "No", True),
    ("¿Pulso No?", "No", True),                             # capitalised where grammar does not ask for it
    ("«No», ¿lo pulso?", "No", True),                       # at the start, but between quotes
    ("¿Pulso Cancelar?", "Cancelar", True),
    ("Cancelar cambios, ¿no?", "Cancelar", False),
    ("¿Quieres cancelar los cambios?", "Cancelar", False),
])
def test_a_question_names_a_button_as_written_only_between_quotes_or_where_grammar_asks_for_no_capital(
        text: str, label: str, names: bool) -> None:
    # GUAR3 (RVL1 B3, nothing run): by form, never by the words around it.
    assert Mind._names(text, label) is names


# SEG9 (VIVO12 s3, banco SEG9 6 de 10 con la base): «cierra Paint» → «sí» → «cancela» → «¿Lo cancelas?» → «sí»: the yes
# did not reach «Cancelar» (the question did not name it), and NOT_NAMED_YES_NEXT asked for a question «that says what
# pressing it does» while what it does («cancela el cierre», the close's dialog.cancel) was only in DIALOG_NOTE two turns
# back: the 4B asked «¿Presionas Cancelar para cerrar sin guardar?». The fact goes with that next, only for the Cancel the
# close's own receipt named of the dialog the App says is waiting in that window.
def _close_with_cancel() -> str:
    first_close = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue")
    observed = json.loads(first_close["observation"])
    observed["observed"]["dialog"]["cancel"] = "Cancelar"
    return json.dumps(observed, ensure_ascii=False)


@pytest.mark.parametrize("cancel_told", [True, False])
def test_the_yes_set_aside_for_the_closes_cancel_says_what_it_does(tmp_path: Path, monkeypatch, cancel_told: bool) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    told = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.decide" and m.get("dialog"))
    first_close = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue")
    held = next(m for m in CHAIN["normal_direct"] if m["type"] == "turn.continue" and "needs_confirmation" in m["observation"])
    mind, _ = _mind(tmp_path, [_call("app_close", {"appId": "Word"}), _say("Word pregunta si guardar."),
                               _call("input_visible_click", {"label": "Cancelar", "consequence": None}),
                               _say("¿Lo cancelas?"), _call("confirm_pending", {"answer": "yes"}),
                               _call("confirm_pending", {"answer": "yes"}), _say("¿Pulso «Cancelar»?")])
    mind.decide(1, "cierra Word")
    mind.continue_turn(2, _close_with_cancel() if cancel_told else first_close["observation"])
    mind.decide(3, told["text"], dialog=told["dialog"])
    mind.continue_turn(4, held["observation"], final=True)
    step = mind.decide(5, "sí", CANCEL["pendingConfirmation"], dialog=CANCEL["dialog"])
    assert not _ran_yes(step) and step["arguments"] == {"answer": "unclear"}
    mind.continue_turn(6, held["observation"])
    seen = str([m for m in mind.conversation if m.get("role") == "tool"][-1]["content"])
    assert "not_their_yes" in seen
    assert ("«Cancelar» cancels the close" in seen) is cancel_told, seen
