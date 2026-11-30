"""VYT1 (sesiones del 17-11, grupo 20; measured on the 4B at c85966a09): a figure the answer worked out of what a read
brought («estás usando 10,7 GB de los 16», «ocupas 320 GB», «tienes libre el 25 %», «si lo subes 20 quedaría en 55»)
matched no single number of the results, and the rule «number» found it in each of three rounds: ~60 s a turn, and the
true figure was kept every time. What two typed numbers of one object of a result give (sum, difference, share) back
a figure as a reading does; an invented one is still found. (RVL22 B1: a level moved by a number the person said no
longer backs one: it let a change told as done with no call that made it pass.)"""
import json

from baxy_mind.answer_check import check

VOLUME = {"status": "completed", "observed": {"volume": 35, "muted": False}}


def _receipt(op: str, observation: dict, arguments: dict | None = None) -> dict:
    return {"op": op, "tool": op.replace(".", "_"), "arguments": arguments or {},
            "observation": json.dumps(observation), "outcome": "completed", "completed": True, "read": True}


GB = 1024 ** 3
MEMORY = {"status": "completed", "verification": "output_only", "observed": {
    "memory": {"totalBytes": 16 * GB, "availableBytes": 6 * GB}}}
DISK = {"status": "completed", "verification": "output_only", "observed": {
    "disks": [{"name": "C:", "totalBytes": 500 * 10 ** 9, "freeBytes": 180 * 10 ** 9}]}}
SMALL = {"status": "completed", "verification": "output_only", "observed": {
    "memory": {"totalBytes": 16 * GB, "availableBytes": 4 * GB}}}


def _numbers_found(answer: str, request: str, op: str, observation: dict) -> list[dict]:
    return [f for f in check(answer, request, [_receipt(op, observation)], []) if f["rule"] == "number"]


def test_a_difference_a_sum_or_a_share_of_two_readings_of_one_thing_is_backed() -> None:
    for answer, request, observation in (
            ("Estás usando unos 10 GB de los 16 GB de RAM.", "cuánta ram estoy usando", MEMORY),
            ("Estás usando alrededor de 10,7 GB de memoria RAM de los 16 GB totales.", "cuánta ram estoy usando", MEMORY),
            ("Tienes 180 GB libres en el disco C, así que ocupas 320 GB.", "cuánto tengo ocupado en el disco", DISK),
            ("Tienes libre el 25 % de la memoria.", "qué porcentaje de memoria tengo libre", SMALL),
            ("Estás usando el 75 % de la RAM.", "qué porcentaje de memoria uso", SMALL),
            ("Tienes libre el 36 % del disco C.", "qué porcentaje del disco tengo libre", DISK)):
        assert not _numbers_found(answer, request, "system.status", observation), answer


def test_a_figure_no_reading_nor_two_of_them_give_is_still_found() -> None:
    assert _numbers_found("Tienes 32 GB de RAM y quedan libres 6 GB.", "cuánta ram tengo", "system.status", MEMORY)
    assert _numbers_found("Tienes libre el 40 % de la memoria.", "qué porcentaje de memoria tengo libre",
                          "system.status", SMALL)
    assert _numbers_found("El volumen está al 60 %.", "a cuánto está el volumen", "audio.status", VOLUME)
    assert _numbers_found("El volumen está en 55.", "a cuánto está el volumen", "audio.status", VOLUME)
