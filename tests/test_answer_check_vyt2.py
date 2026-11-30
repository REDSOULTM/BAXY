"""VYT2 (revisión de lectura RVT15 de vyt1, B1 y B2): what two numbers of one result «give» backed figures the result
denies. With the shape the product really sends (system.status with cpu counts and installedBytes, process.list with
five numbers a process, audio.volume with its baseline and final state):
- B1: any two numbers of one object gave a share (cpu 4 of 8 → «50 %» for a processor at 12 %; a process's id, seconds
  and sizes → almost any whole percentage) and any two of one unit a sum (total + installed memory → «32 GB» for 16).
- B2: a level read ± a number the person said backed the level after a change that left it elsewhere («súbelo 20»,
  35 read, set to 45, «quedó en 55»).
Only a total and its part derive now (two sizes of one object, by their unit: what is left and the share). A level
moved by a number said backs nothing since RVL22 B1; B2 stays as a guard. The true figures still pass; invented ones
are found as the base found them."""
import json

from baxy_mind.answer_check import check

GB = 1024 ** 3
MB = 1024 ** 2


def _receipt(op: str, observation: dict, arguments: dict | None = None, read: bool = True) -> dict:
    return {"op": op, "tool": op.replace(".", "_"), "arguments": arguments or {},
            "observation": json.dumps(observation), "outcome": "completed", "completed": True, "read": read}


# system.status as SystemStatusResult serializes it (CoreOperationModels.cs): numbers and their written forms.
STATUS = {"status": "completed", "verification": "output_only", "observed": {
    "scope": "summary",
    "cpu": {"usagePercent": 12, "logicalProcessorCount": 8, "model": "Intel Core i5", "physicalCoreCount": 4,
            "usage": "12 %"},
    "memory": {"totalBytes": 17_007_398_912, "availableBytes": 6 * GB, "installedBytes": 16 * GB,
               "total": "15,8 GB", "available": "6 GB", "installed": "16 GB", "inUse": "9,8 GB",
               "inUseShare": "62,12 %"},
    "disk": {"totalBytes": 476 * GB, "availableBytes": 120 * GB, "total": "476 GB", "available": "120 GB",
             "inUse": "356 GB", "inUseShare": "74,79 %"},
    "battery": {"isPresent": True, "chargePercent": 81, "isCharging": False, "isAcOnline": True, "charge": "81 %"},
    "os": {"majorVersion": 10, "minorVersion": 0, "buildNumber": 19045, "architecture": "x64", "isWorkstation": True,
           "caption": "Windows 10 Home"},
    "uptimeSeconds": 93_412, "failures": []}}


def _process(pid: int, name: str, size: int, seconds: float, cpu: float) -> dict:
    return {"processId": pid, "name": name, "workingSetBytes": size, "totalProcessorSeconds": seconds,
            "cpuUsagePercent": cpu, "sampleDurationSeconds": 1.0, "cpuUsage": f"{cpu} %".replace(".", ","),
            "workingSet": f"{round(size / MB)} MB"}


# process.list as ProcessListResult serializes it.
PROCESSES = {"status": "completed", "verification": "output_only", "observed": {
    "version": 1, "sort": "cpu", "observedProcessCount": 212, "processes": [
        _process(4812, "editor", 612 * MB, 845.2, 6.4), _process(10244, "Code", 420 * MB, 312.75, 3.1),
        _process(2216, "explorer", 96 * MB, 58.3, 0.8), _process(7720, "chat", 305 * MB, 129.4, 1.6),
        _process(1188, "svchost", 41 * MB, 21.9, 0.3)],
    "returnedProcessCount": 5, "observationScope": "current_user", "logicalProcessorCount": 8,
    "observationComplete": True, "unmeasuredProcessCount": 61}}

# audio.status and audio.volume as AudioStatusResult / AudioControlResult serialize them.
AUDIO_READ = {"status": "completed", "verification": "output_only", "observed": {
    "operation": "audio.status", "targetId": "default", "endpointIdHash": "a1b2c3",
    "state": {"volumePercent": 35, "muted": False}}}
AUDIO_SET = {"status": "completed", "verification": "read_back", "observed": {
    "operation": "audio.volume", "targetId": "default", "endpointIdHash": "a1b2c3",
    "baseline": {"volumePercent": 35, "muted": False}, "final": {"volumePercent": 45, "muted": False},
    "applied": True, "reconciled": True}}


def _numbers_found(answer: str, request: str, receipts: list[dict]) -> list[dict]:
    return [f for f in check(answer, request, receipts, []) if f["rule"] == "number"]


def test_a_share_of_two_numbers_that_are_not_a_total_and_its_part_backs_nothing() -> None:
    # B1 escenario 1: cpu 4 of 8 cores is no share of the processor's use (12 %).
    assert _numbers_found("El procesador está al 50 %.", "cómo va el procesador",
                          [_receipt("system.status", STATUS)])
    # B1 escenario 3: a process's id, seconds and sizes give no share of the cpu.
    assert _numbers_found("El editor usa el 37 % de la CPU.", "qué programa usa más procesador",
                          [_receipt("process.list", PROCESSES)])


def test_with_three_sizes_in_one_object_no_pair_of_them_is_a_total_and_its_part() -> None:
    # Held-out (VYT2): used memory worked out with the installed memory instead of the total (16 − 6 = 10 GB, 62,5 %
    # instead of 9,8 GB, 62,12 %... and 10,6 GB, 66,3 % with other numbers): which two of three are a total and its part
    # no shape says.
    status = json.loads(json.dumps(STATUS))
    status["observed"]["memory"].update(installedBytes=17 * GB, installed="17 GB")
    assert _numbers_found("Estás usando 11 GB de RAM, el 64,7 %.", "cuánta ram estoy usando",
                          [_receipt("system.status", status)])


def test_a_sum_of_two_sizes_backs_nothing() -> None:
    # B1 escenario 2: total + installed memory (15,8 + 16) is no memory the PC has.
    assert _numbers_found("Tienes 32 GB de RAM.", "cuánta ram tengo", [_receipt("system.status", STATUS)])


def test_a_level_a_change_left_elsewhere_is_not_backed_by_the_read_level_and_the_step_said() -> None:
    # B2: 35 read, set to 45 (bad arithmetic), «quedó en 55» = 35 + 20: the change's result says 45.
    receipts = [_receipt("audio.status", AUDIO_READ),
                _receipt("audio.volume", AUDIO_SET, {"level": 45}, read=False)]
    assert _numbers_found("Listo, el volumen quedó en 55.", "sube el volumen 20", receipts)
    assert _numbers_found("Listo, el volumen quedó al 55 %.", "sube el volumen 20", receipts)


def test_what_the_real_results_say_and_what_a_total_and_its_part_give_is_still_backed() -> None:
    status = [_receipt("system.status", STATUS)]
    for answer, request in (("Estás usando 9,8 GB de los 16 GB de RAM.", "cuánta ram estoy usando"),
                            ("Te queda libre el 25 % del disco.", "cuánto disco me queda libre"),
                            ("Ocupas 356 GB del disco y te quedan 120 GB.", "cuánto disco ocupo"),
                            ("El procesador está al 12 %.", "cómo va el procesador")):
        assert not _numbers_found(answer, request, status), answer
    # A memory whose installed size Windows did not give: its total and its part.
    two = json.loads(json.dumps(STATUS))
    for key in ("installedBytes", "installed"):
        two["observed"]["memory"][key] = None
    assert not _numbers_found("Tienes libre el 38 % de la memoria.", "qué porcentaje de memoria tengo libre",
                              [_receipt("system.status", two)])
    assert not _numbers_found("El editor usa el 6,4 % de la CPU.", "qué programa usa más procesador",
                              [_receipt("process.list", PROCESSES)])
    changed = [_receipt("audio.status", AUDIO_READ), _receipt("audio.volume", AUDIO_SET, {"level": 45}, read=False)]
    assert not _numbers_found("Listo, el volumen quedó en 45.", "sube el volumen 10", changed)


def test_a_private_turns_row_does_not_keep_the_figure_the_answer_told() -> None:
    # RVT15 A2.3: in a private turn the row keeps {"rule", "fact"}, never what was said; since VYT1 the fact of «number»
    # began with the answer's figure («8 GB»…), so a figure of a private answer reached the log.
    from baxy_mind.mind import _shown_privately
    finding = _numbers_found("El volumen está al 60 %.", "a cuánto está el volumen",
                             [_receipt("audio.status", AUDIO_READ)])[0]
    shown = _shown_privately(finding)
    assert set(shown) == {"rule", "fact"} and "60" not in shown["fact"], shown
    assert shown["fact"].endswith(finding["fact"].split("» ", 1)[1]), shown


def test_a_derived_share_is_read_with_the_decimals_the_answer_wrote() -> None:
    # VYT2C (measured on the 4B, K2): the share a total and its part give is exact (120 of 476 GB = 25,21 %), but it was
    # backed within ±0,51 whatever the decimals said, so «25,3 %», «25,39 %» and «25,4 %» passed for 25,21 % (the base
    # found them). A figure is read at its own precision: a whole number within 0,5, one decimal within 0,05...
    status = [_receipt("system.status", STATUS)]
    for answer in ("Te queda libre el 25,3 % del disco.", "Te queda libre el 25,39 % del disco.",
                   "Es aproximadamente el 25,4% del disco libre."):
        assert _numbers_found(answer, "qué porcentaje del disco me queda libre", status), answer
    for answer in ("Te queda libre el 25 % del disco.", "Te queda libre el 25,2 % del disco.",
                   "Te queda libre el 25,21 % del disco.", "Te queda libre el 25.2% del disco."):
        assert not _numbers_found(answer, "qué porcentaje del disco me queda libre", status), answer
