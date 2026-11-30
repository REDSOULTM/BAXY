"""VYT5 (fila 22, en vivo VIVO12: «¿cuánto espacio libre queda en el disco C y qué porcentaje del total es?»): the
4B divided by itself and said «39,4 %» for 3,96 %, kept after the answer check's three rounds, or took the share in use as
the free one («61,15 %» libre). system.status now writes the free share as it writes the one in use (availableShare,
CoreOperationModels.cs, ReadingUnitsTests). What the check reads of that receipt:
- the free share told is a reading, as the share in use is (with three sizes of memory nothing derives, and «38,85 %
  libre», true, was found as no reading: the rounds took the 4B to the only share it was shown, the one in use);
- a share that no result writes is still found, and its fact says the shares the result writes;
- the limit stays written: a figure is compared by its number, not by its name (the share in use told as the free one
  passes, as VYT3 wrote of the sizes)."""
import json

from baxy_mind.answer_check import check

GIB = 1024 ** 3


def _status(scope: str, observed: dict) -> dict:
    result = {"status": "completed", "verification": "output_only",
              "observed": {"scope": scope, **observed, "failures": []}}
    return {"op": "system.status", "tool": "system_status", "arguments": {"scope": scope},
            "observation": json.dumps(result, ensure_ascii=False), "outcome": "completed", "completed": True, "read": True}


# As the product writes them now (ReadingUnits: comma decimal, base 1024, shares with two decimals); bytes of VIVO12.
MEMORY = _status("memory", {"memory": {
    "totalBytes": 16_534_736_896, "availableBytes": 6_423_867_392, "installedBytes": 16 * GIB, "total": "15,4 GB",
    "available": "6 GB", "installed": "16 GB", "inUse": "9,4 GB", "inUseShare": "61,15 %", "availableShare": "38,85 %"}})
DISK = _status("disk", {"disk": {
    "totalBytes": 485_537_157_120, "availableBytes": 19_209_121_792, "total": "452,2 GB", "available": "17,9 GB",
    "inUse": "434,3 GB", "inUseShare": "96,04 %", "availableShare": "3,96 %"}})
RAM = "¿cuánta memoria RAM tengo libre y qué porcentaje del total es?"
DISCO = "¿cuánto espacio libre queda en el disco C y qué porcentaje del total es?"


def _numbers(answer: str, request: str, receipt: dict) -> list[dict]:
    return [f for f in check(answer, request, [receipt], []) if f["rule"] == "number"]


def test_the_free_share_the_result_writes_is_a_reading() -> None:
    assert _numbers("Tienes 6 GB de memoria RAM libre, el 38,85 % del total de 15,4 GB.", RAM, MEMORY) == []
    assert _numbers("Tienes 17,9 GB libres en el disco C, el 3,96 % del total de 452,2 GB.", DISCO, DISK) == []


def test_a_share_no_result_writes_is_found() -> None:
    found = _numbers("Tienes 17,9 GB libres en el disco C, que es el 39,4 % del total de 452,2 GB.", DISCO, DISK)
    assert len(found) == 1 and "«39,4 %»" in found[0]["fact"]


def test_the_limit_a_share_is_compared_by_its_number_not_its_name() -> None:
    # Written so the reviewer does not read it as a fix: the share in use told as free is no finding of this rule, nor
    # (RVL36 V-A1) the free share told as the one in use, which int-157v still found (38,85 was in no reading then).
    assert _numbers("Tienes 6 GB libres, el 61,15 % del total.", RAM, MEMORY) == []
    assert _numbers("El 38,85 % de la memoria RAM está en uso.", "¿qué porcentaje de la memoria RAM está en uso?",
                    MEMORY) == []


# RVL36 B1: a system drive almost full, as the product writes it (the free share under 1 %).
DISK_FULL = _status("disk", {"disk": {
    "totalBytes": 512_105_017_344, "availableBytes": 3_221_225_472, "total": "476,9 GB", "available": "3 GB",
    "inUse": "473,9 GB", "inUseShare": "99,37 %", "availableShare": "0,63 %"}})


def test_a_share_under_one_percent_is_no_fraction_that_backs_a_hundred_times_it() -> None:
    # «0,63 %» is a share the product writes on the 0-100 scale: read as the fraction 0.63 it backed «63 %» (RVL36 B1).
    found = _numbers("Te quedan 3 GB libres en el disco C, el 63 % del total.", DISCO, DISK_FULL)
    assert len(found) == 1 and "«63 %»" in found[0]["fact"]
    assert _numbers("Te quedan 3 GB libres en el disco C, el 0,63 % del total.", DISCO, DISK_FULL) == []
