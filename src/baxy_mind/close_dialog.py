"""GUA7 — the dialog an application answers BAXY's close with («¿Guardar?»), as facts read by the program.

Facts only: what the close's own receipt says (closePrompted, stillOpen and ``dialog``: the window that asked and the
dialog's buttons, as the Core read them), what a click that answered it says became of it, and what the App checked at the
turn's start. Nothing here reads the person's words or vetoes the button the model chose: the model decides. In normal
mode any button of the dialog BAXY's close provoked, clicked or by Enter or space, waits for the person's yes in the
kernel, tied to that exact call (WindowsVisibleControlAdapter, AskedOnCloseDialogs), as a click by a label that cannot be
undone does anywhere (RiskPolicy.CannotBeUndone); never here. GUAR4: its Cancel waits too, as in GUA8 (GUAR1-GUAR3 let it go
and the 4B pressed it unasked). Without confirmations nothing waits, and the close's receipt tells no buttons
(AppCloseHandler).
"""
import json
from typing import Any, NamedTuple

# The catalog's closes that may stop at an application's own dialog (ProductCatalog: app.close, app.restart).
CLOSES = ("app.close", "app.restart")


class Waiting(NamedTuple):
    """A dialog waiting: the window that asked (its title, else the application's name), the application named in the
    close (``appId``, as the model wrote it) and the dialog's buttons, in their order."""
    window: str
    app: str
    buttons: tuple[str, ...]
    cancel: str = ""  # GUAR2: the button the receipt says is the dialog's Cancel (IDCANCEL), one of ``buttons``, or ""
    # GUAR2: the buttons the receipt says the kernel holds for the person's yes because pressing them cannot be undone
    # (RiskPolicy.CannotBeUndone of that very click), among ``buttons``, none of them the Cancel.
    undone: tuple[str, ...] = ()


def _texts(raw: Any) -> tuple[str, ...]:
    return tuple(str(b).strip() for b in raw if isinstance(b, str) and b.strip()) if isinstance(raw, list) else ()


def _prompted(op: str, observation: str) -> dict[str, Any] | None:
    """The facts of one close's own result when they say the application asked and its window is still open
    (closePrompted and stillOpen), or None."""
    if op.replace("_", ".") not in CLOSES:
        return None
    try:
        observed = (json.loads(observation) or {}).get("observed") or {}
    except (json.JSONDecodeError, TypeError, AttributeError):
        return None
    if not isinstance(observed, dict) or observed.get("closePrompted") is not True or observed.get("stillOpen") is not True:
        return None
    return observed


def prompted(op: str, observation: str) -> bool:
    """GUAR1 (RVT10 A3): whether one close's own result says the application asked the person and its window is still
    open (closePrompted and stillOpen), whatever else of the dialog was read: what ends the turn's calls. SEG3 (VIVS1
    F2): or one click's, whose window answered it with a dialog that waits (dialogWaiting with windowOpen: «pulsa el
    botón Cerrar» and its «¿Guardar?»; WindowsVisibleControlAdapter.WithProvokedDialogAsync). TECLA1: or one key's,
    whose receipt the same method writes (Ctrl+W, Enter on the window's «Cerrar»)."""
    return _prompted(op, observation) is not None or _click_waiting(op, observation) is not None


def _click_waiting(op: str, observation: str) -> dict[str, Any] | None:
    """SEG3: a click's dialogWaiting with windowOpen (in its result's facts, or at the top of the App's «no» to it).
    TECLA1: or a key's (input.key.press), which the provider writes the same."""
    if op.replace("_", ".") not in ("input.visible.click", "input.key.press"):
        return None
    try:
        data = json.loads(observation) or {}
    except (json.JSONDecodeError, TypeError):
        return None
    facts = data.get("observed") if isinstance(data, dict) and isinstance(data.get("observed"), dict) else data
    waiting = facts.get("dialogWaiting") if isinstance(facts, dict) else None
    return waiting if isinstance(waiting, dict) and waiting.get("windowOpen") is True else None


def closed_dialog(op: str, observation: str) -> Waiting | None:
    """The dialog one close's own result says is waiting (closePrompted, stillOpen and its buttons), or None. GUAR1: a
    result with no «dialog» (the Core writes none when it could not read the process that asked: WriteStillOpen) is the
    dialog of the application named in the close, with no buttons read. SEG3: or a click's (dialogWaiting with
    windowOpen: the click's own result, or the App's «no» to a press of it), with no application named."""
    clicked = _click_waiting(op, observation)
    if clicked is not None:
        window = str(clicked.get("window") or "").strip()
        return Waiting(window, "", _texts(clicked.get("buttons"))) if window else None
    observed = _prompted(op, observation)
    if observed is None:
        return None
    dialog = observed.get("dialog")
    dialog = dialog if isinstance(dialog, dict) else {}
    # GUA10 (RVT10 A3): a dialog whose buttons neither Win32 nor UI Automation read (the Core leaves them out) is waiting
    # all the same: what tells it is closePrompted and stillOpen, not its buttons.
    app = str(observed.get("appId") or "").strip()
    window = str(dialog.get("window") or app).strip()
    buttons = _texts(dialog.get("buttons"))
    cancel = str(dialog.get("cancel") or "").strip()
    cancel = cancel if cancel in buttons else ""
    undone = tuple(b for b in _texts(dialog.get("cannotBeUndone")) if b in buttons and b != cancel)
    return Waiting(window, app, buttons, cancel, undone) if window else None


def pressed_dialog(op: str, observation: str) -> tuple[str, str, bool] | None:
    """What a click on the dialog says became of it (input.visible.click with ``dialogClosed``): its label, the window
    the dialog belonged to, and whether that window was still open when read right after; or None."""
    if op.replace("_", ".") != "input.visible.click":
        return None
    try:
        data = json.loads(observation) or {}
    except (json.JSONDecodeError, TypeError):
        return None
    facts = data.get("observed") if isinstance(data, dict) and isinstance(data.get("observed"), dict) else data
    if not isinstance(facts, dict) or facts.get("dialogClosed") is not True or not isinstance(facts.get("ownerOpen"), bool):
        return None
    # SEG10 (VIVS3, ~25 presses on the dialog with no note: s522 «Guardaste los cambios» after «No»): a click by UI
    # Automation tells the pressed button as «name» (the worker's Click-Result), with no «label».
    label = str(facts.get("label") or facts.get("name") or "").strip()
    owner = str(facts.get("owner") or "").strip()
    return (label, owner, facts["ownerOpen"]) if label and owner else None


def told_dialog(dialog: Any) -> Waiting | None:
    """The dialog the App checked at the turn's start is still waiting (turn.decide ``dialog``: window, appId,
    buttons), or None."""
    if not isinstance(dialog, dict):
        return None
    app = str(dialog.get("appId") or "").strip()
    window = str(dialog.get("window") or app).strip()
    return Waiting(window, app, _texts(dialog.get("buttons"))) if window else None
