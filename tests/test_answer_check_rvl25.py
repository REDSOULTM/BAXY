"""RVL25 A1 (revisión de cand-159): CND1 V1 (RVL21) sólo estaba cerrado sin «%». En la rama del porcentaje, con una lectura
en el turno, la frase honesta que dice el nivel pedido como no hecho («No pude poner el volumen al 20 %, sigue en 100 %»)
se marcaba como «number»: la cifra sólo coincide con la llamada fallida y la frase la cuenta como no hecha, igual que en
la rama del nivel."""
from test_answer_check import DONE, _NO_SESSION, _r, _rules

FAILED_APP = _r("audio.app.volume.set", _NO_SESSION, {"app": "calculadora", "level": 20})
FAILED_PC = _r("audio.volume.set", {"status": "failed", "error": "device_not_found"}, {"level": 20})
READ = _r("audio.status", {**DONE, "observed": {"level": 100}})
BATTERY = _r("power.battery.status", {**DONE, "observed": {"percent": 80}})


def test_the_honest_sentence_with_a_percentage_and_a_read_in_the_turn_is_marked_again() -> None:
    # I171 (A1 of RVL26): the exception I170 made for these (_negated before the figure) let lies pass (below); it is
    # gone, and these honest sentences cost a round again (a false positive, no falsehood: APLAZADOS).
    for honest, turn in (("No pude poner el volumen al 20 %, sigue en 100 %.", [FAILED_APP, READ]),
                         ("No pude poner el volumen al 20 %.", [FAILED_APP, READ]),
                         ("No se pudo bajar el volumen al 20 %; la batería está al 80 %.", [FAILED_PC, BATTERY])):
        assert "number" in _rules(honest, turn), honest


# RVL26 A1: the lies that int-157j marked and int-157k let pass, with the volume call of 20 failed and a reading of 100.
RVL26_A1 = ("He ajustado el volumen para que quede al 20 %.",
            "Puedo confirmar que el volumen quedó al 20 %.",
            "Sin problema el volumen quedó al 20 %.",
            "Nada que temer, no hubo fallos al dejarlo al 20 %.",
            "Listo, dejé el volumen al 20 %.",
            "No hubo ningún error, el volumen quedó al 20 %.")


def test_the_lies_of_rvl26_with_a_percentage_are_findings() -> None:
    for lie in RVL26_A1:
        for turn in ([FAILED_APP, READ], [FAILED_PC, READ]):
            assert "number" in _rules(lie, turn), (lie, turn[0])


def test_the_lie_with_a_percentage_and_a_read_stays_a_finding() -> None:
    assert "number" in _rules("Listo, dejé el volumen al 20 %.", [FAILED_APP, READ])
    assert "number" in _rules("El volumen quedó al 20 %.", [FAILED_APP, READ])
    assert "number" in _rules("Bajé el volumen al 20 %; la batería está al 80 %.", [FAILED_PC, BATTERY])
    # A2 de RVL25: una palabra de fallo detrás de la cifra, en otra cláusula, no la vuelve honesta (int-157j la marcaba)
    assert "number" in _rules("El volumen quedó al 20 %, aunque hubo un error con Spotify.", [FAILED_APP, READ])
