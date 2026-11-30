"""RET2 (fila 14): what a completed result's own typed fields say that «completado y verificado» alone leaves out, in the
facts line the model reads (mind._outcome). Each from its own fields only; any other result reads as before.
RET3 (RVT17, R-B1 y R-B2): only what was read. «foreground false» says another window holds the front; that one covers
it only when the receipt says so (foregroundHeldBy.coversIt, from the read of the window over its centre); with no
window in front read, that nothing was read."""
import json

from baxy_mind.mind import _outcome


def _line(observed: dict) -> str:
    return _outcome(json.dumps({"status": "completed", "verification": "readback", "observed": observed}))


def test_an_application_this_call_opened_and_another_window_covers_is_told_so() -> None:
    # I160 / RCB1 caso 1: with foreground false the 4B said «ya estaba abierta» of one it had just opened.
    line = _line({"appId": "Notaria", "alreadyRunning": False, "foreground": False,
                  "foregroundHeldBy": {"title": "Presupuesto - Hoja", "process": "hoja", "coversIt": True}})
    assert line == ("completado y verificado; la abrió esta llamada (no estaba abierta antes), pero la tapa otra "
                    "ventana, «Presupuesto - Hoja»: no está al frente")


def test_another_window_with_the_keyboard_that_does_not_cover_it_adds_nothing() -> None:
    # R-B1: shown above the person's window without their keyboard, on another screen, or beside it. Medido (RET3): any
    # sentence here («el primer plano lo tiene otra ventana», «el teclado lo tiene…», «quedó a la vista, encima…») made
    # the 4B say «detrás» in samples where the base did not; the line stays the base's.
    for extra in ({}, {"shownWithoutFocus": True}):
        line = _line({"appId": "Notaria", "alreadyRunning": False, "foreground": False, **extra,
                      "foregroundHeldBy": {"title": "Informe - Editor", "process": "editor"}})
        assert line == "completado y verificado"


def test_no_window_read_in_front_adds_nothing() -> None:
    # R-B2: Windows reported no window in front (an activation under way, the secure desktop): nothing was read, and
    # nothing is said. Medido (RET3): «no se pudo leer qué ventana tiene el primer plano» was told «no está en primer
    # plano» in samples where the base's line said nothing of it.
    assert _line({"appId": "Notaria", "alreadyRunning": False, "foreground": False}) == "completado y verificado"


def test_an_application_in_front_or_already_open_reads_as_before() -> None:
    assert _line({"appId": "Notaria", "alreadyRunning": False, "foreground": True}) == "completado y verificado"
    assert _line({"appId": "Notaria", "alreadyRunning": True, "foreground": False}) == (
        "completado y verificado; ya estaba abierta antes de esta llamada, que no la abrió")
