"""Aid «effect_done» (REPE1, VIVO9 R6): the same call with an effect, the same arguments, made again in the same turn of
the person after the first one completed, is not handed to the App when the catalog says that making it again adds
nothing (catalog.configure «addsOnRepeat»: false). VIVO9 (cand-166, 32.768 cells): the 4B wrote the same «create a
reminder» fifteen times in one turn, all fifteen ran (fifteen reminders) and it answered «¡Listo!»; the repeat aids
compare the result too, and every receipt of a create brings its own time. What the model reads is the first call's
receipt and that it was not made again; the first refusal leaves the turn's tools open, a second one ends them.
Aid «effects_counted»: the facts line of calls grouped as «×N with the same arguments» that acted says that each acted."""
import json
import pathlib

import pytest

from baxy_mind.mind import Mind

from test_mind_final import _call, _mind, _say

ALARMS = {"type": "object", "properties": {
    "action": {"type": "string", "enum": ["create", "list", "cancel"]}, "kind": {"type": "string"},
    "title": {"type": "string"}, "inMinutes": {"type": "integer"}, "at": {"type": "string"}}}
VOLUME = {"type": "object", "properties": {"direction": {"type": "string"}, "amount": {"type": "integer"}}}
MEDIA = {"type": "object", "properties": {"action": {"type": "string", "enum": ["next", "pause", "play"]}}}
OPEN = {"type": "object", "properties": {"appId": {"type": "string"}, "newDocument": {"type": "boolean"}}}


def _cap(name: str, schema: dict, adds=None, risk: str = "low_reversible") -> dict:
    cap = {"name": name, "description": f"Tool {name}.", "argumentsSchema": schema, "risk": risk, "confirms": []}
    if adds is not None:
        cap["addsOnRepeat"] = adds
    return cap


def _catalog(adds=False, media=None, volume=True, opens=None) -> dict:
    return {"capabilities": [
        _cap("schedule.alarms", ALARMS, adds),
        _cap("audio.volume.adjust", VOLUME, volume),
        _cap("media.control", MEDIA, media if media is not None else [{"argument": "action", "is": "next"}]),
        _cap("app.open", OPEN, opens if opens is not None else [{"argument": "newDocument", "isTrue": True}]),
        _cap("window.list", {"type": "object", "properties": {}}, risk="read_only")]}


CREATE = {"action": "create", "kind": "reminder", "title": "Revisar el horno", "inMinutes": 1440}


def _created(second: int) -> str:
    """A create's receipt: its own due time each time, to the second (WindowsScheduledNotificationAdapter)."""
    return json.dumps({"status": "completed", "verification": "readback", "observed": {
        "kind": "reminder", "title": "Revisar el horno", "dueUtc": f"2026-11-22T02:11:{second:02d}.4+00:00",
        "dueLocal": "2026-11-21 23:11", "scheduledFor": "tomorrow"}})


def _configured(tmp_path: pathlib.Path, replies: list, catalog: dict | None = None):
    mind, server = _mind(tmp_path, replies)
    mind.configure(catalog or _catalog())
    return mind, server


def _tools(server) -> list[str]:
    return [message["content"] for message in server.bodies[-1]["messages"] if message["role"] == "tool"]


def _trace(mind) -> list[dict]:
    return [json.loads(line) for line in mind.trace.read_bytes().decode().splitlines()]


def _run(mind, step, results: dict, limit: int = 20) -> list[str]:
    """Hands each call the mind returns its result, as the App does, until it answers in words: the calls that ran."""
    ran = []
    while step["kind"] == "action" and len(ran) < limit:
        ran.append(f"{step['operation']} {json.dumps(step['arguments'], sort_keys=True)}")
        result = results[step["operation"]]
        step = mind.continue_turn(len(ran) + 1, result(len(ran)) if callable(result) else result)
    return ran


@pytest.fixture(autouse=True)
def _aids(monkeypatch):
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)


def test_the_same_create_made_again_is_not_handed_to_the_app(tmp_path: pathlib.Path) -> None:
    create = _call("schedule_alarms", CREATE)
    mind, server = _configured(tmp_path, [create, create, _say("Te lo recuerdo mañana.")])
    step = mind.decide(1, "recuérdame mañana revisar el horno")
    assert step["operation"] == "schedule.alarms"
    step = mind.continue_turn(2, _created(6))
    assert step["kind"] == "conversation"  # the second create never reached the App
    tools = _tools(server)
    refused = json.loads(tools[1].split("\n")[0])
    assert refused["status"] == "not_run" and refused["earlier"] == json.loads(_created(6))
    assert "BAXY does not repeat, in the same turn, a call with the same arguments" in refused["reason"]
    assert "the earlier one ended «completado y verificado»" in refused["reason"]
    assert "nothing failed and no application refused it" in refused["next"]
    assert ("schedule_alarms → no se ejecutó: BAXY no repite en el mismo turno la misma llamada con los mismos "
            "argumentos; la anterior acabó «completado y verificado»") in tools[1]
    assert [r["kind"] for r in _trace(mind) if r.get("kind") == "effect_done"] == ["effect_done"]


def test_the_first_refusal_leaves_the_tools_and_the_second_ends_them(tmp_path: pathlib.Path) -> None:
    create = _call("schedule_alarms", CREATE)
    mind, server = _configured(tmp_path, [create, create, create, _say("Listo.")])
    mind.decide(1, "recuérdame mañana revisar el horno")
    mind.continue_turn(2, _created(6))
    first_refusal = server.bodies[2]
    assert "tool_choice" not in first_refusal and first_refusal.get("tools")
    assert server.bodies[3]["tool_choice"] == "none"
    assert len([r for r in _trace(mind) if r.get("kind") == "effect_done"]) == 2


def test_fifteen_creates_become_one(tmp_path: pathlib.Path) -> None:
    # VIVO9 R6: the model writes the same create again and again; only the first runs.
    create = _call("schedule_alarms", CREATE)
    mind, _ = _configured(tmp_path, [create] * 15 + [_say("Listo.")] * 3)
    ran = _run(mind, mind.decide(1, "recuérdame mañana revisar el horno"), {"schedule.alarms": _created})
    assert len(ran) == 1


def test_a_step_that_adds_runs_every_time(tmp_path: pathlib.Path) -> None:
    up = _call("audio_volume_adjust", {"direction": "up", "amount": 10})
    mind, _ = _configured(tmp_path, [up, up, up, _say("Subí el volumen tres pasos.")])
    done = json.dumps({"status": "completed", "verification": "readback", "observed": {"final": 40}})
    ran = _run(mind, mind.decide(1, "sube el volumen tres pasos"), {"audio.volume.adjust": done})
    assert len(ran) == 3


def test_the_condition_of_the_catalog_decides_by_the_arguments(tmp_path: pathlib.Path) -> None:
    nxt, pause = _call("media_control", {"action": "next"}), _call("media_control", {"action": "pause"})
    done = json.dumps({"status": "completed", "verification": "readback", "observed": {"track": "Otra"}})
    mind, _ = _configured(tmp_path, [nxt, nxt, nxt, _say("Pasé tres canciones.")])
    assert len(_run(mind, mind.decide(1, "pasa tres canciones"), {"media.control": done})) == 3
    mind, _ = _configured(tmp_path, [pause, pause, _say("Pausé.")])
    assert len(_run(mind, mind.decide(1, "pausa la música"), {"media.control": done})) == 1


def test_a_new_document_opens_each_time_and_the_same_app_once(tmp_path: pathlib.Path) -> None:
    new = _call("app_open", {"appId": "Paint", "newDocument": True})
    same = _call("app_open", {"appId": "Paint"})
    done = json.dumps({"status": "completed", "verification": "readback", "observed": {"appId": "Paint"}})
    mind, _ = _configured(tmp_path, [new, new, _say("Abrí dos.")])
    assert len(_run(mind, mind.decide(1, "dos lienzos nuevos en Paint, porfa"), {"app.open": done})) == 2
    mind, _ = _configured(tmp_path, [same, same, _say("Abierto.")])
    assert len(_run(mind, mind.decide(1, "quiero Paint"), {"app.open": done})) == 1


def test_after_a_failure_the_same_call_runs(tmp_path: pathlib.Path) -> None:
    create = _call("schedule_alarms", CREATE)
    failed = json.dumps({"status": "failed", "error": "scheduler_unavailable"})
    mind, _ = _configured(tmp_path, [create, create, _say("Listo.")])
    step = mind.decide(1, "recuérdame mañana revisar el horno")
    assert mind.continue_turn(2, failed)["operation"] == "schedule.alarms"


def test_one_whose_effect_is_uncertain_does_not_count(tmp_path: pathlib.Path) -> None:
    create = _call("schedule_alarms", CREATE)
    unsure = json.dumps({"status": "failed", "error": "timeout", "effectUncertain": True})
    mind, _ = _configured(tmp_path, [create, create, _say("Listo.")])
    mind.decide(1, "recuérdame mañana revisar el horno")
    assert mind.continue_turn(2, unsure)["operation"] == "schedule.alarms"


def test_other_arguments_run(tmp_path: pathlib.Path) -> None:
    other = _call("schedule_alarms", {**CREATE, "title": "Llamar al taller"})
    mind, _ = _configured(tmp_path, [_call("schedule_alarms", CREATE), other, _say("Listo.")])
    mind.decide(1, "recuérdame mañana revisar el horno y llamar al taller")
    step = mind.continue_turn(2, _created(6))
    assert step["kind"] == "action" and step["arguments"]["title"] == "Llamar al taller"


def test_the_same_arguments_in_another_order_or_with_a_null_are_the_same_call(tmp_path: pathlib.Path) -> None:
    again = _call("schedule_alarms", {"inMinutes": 1440, "title": "Revisar el horno", "kind": "reminder",
                                      "action": "create", "at": None})
    mind, _ = _configured(tmp_path, [_call("schedule_alarms", CREATE), again, _say("Listo.")])
    mind.decide(1, "recuérdame mañana revisar el horno")
    assert mind.continue_turn(2, _created(6))["kind"] == "conversation"


def test_another_turn_of_the_person_runs(tmp_path: pathlib.Path) -> None:
    create = _call("schedule_alarms", CREATE)
    mind, _ = _configured(tmp_path, [create, _say("Listo."), create, _say("Puse otro.")])
    mind.decide(1, "recuérdame mañana revisar el horno")
    assert mind.continue_turn(2, _created(6))["kind"] == "conversation"
    assert mind.decide(3, "ponme otro igual")["operation"] == "schedule.alarms"


def test_another_call_that_acted_between_them_opens_it_again(tmp_path: pathlib.Path) -> None:
    # An opening, a close and the same opening again: what acted between the two may have undone the first.
    same = _call("app_open", {"appId": "Paint"})
    up = _call("audio_volume_adjust", {"direction": "up", "amount": 10})
    done = json.dumps({"status": "completed", "verification": "readback", "observed": {"final": 1}})
    mind, _ = _configured(tmp_path, [same, up, same, _say("Listo.")])
    ran = _run(mind, mind.decide(1, "Paint, luego más volumen, y Paint otra vez"),
               {"app.open": done, "audio.volume.adjust": done})
    assert len(ran) == 3


def test_a_read_between_them_does_not(tmp_path: pathlib.Path) -> None:
    create = _call("schedule_alarms", CREATE)
    seen = json.dumps({"status": "completed", "verification": "output_only", "windows": []})
    mind, _ = _configured(tmp_path, [create, _call("window_list", {}), create, _say("Listo.")])
    ran = _run(mind, mind.decide(1, "recuérdame mañana revisar el horno"),
               {"schedule.alarms": _created, "window.list": seen})
    assert [r.split()[0] for r in ran] == ["schedule.alarms", "window.list"]


def test_a_list_of_the_same_tool_between_them_does_not_open_it_again(tmp_path: pathlib.Path) -> None:
    # Revisión ciega: «create, list, create, list…» let every create run; a list only gave its output.
    create, listed = _call("schedule_alarms", CREATE), _call("schedule_alarms", {"action": "list"})
    items = json.dumps({"status": "completed", "verification": "output_only", "observed": {"items": []}})
    mind, _ = _configured(tmp_path, [create, listed, create, listed, create, _say("Listo.")] + [_say("Listo.")] * 2)
    ran = _run(mind, mind.decide(1, "recuérdame mañana revisar el horno"),
               {"schedule.alarms": lambda i: items if i % 2 == 0 else _created(i)})
    assert [json.loads(r.split(" ", 1)[1])["action"] for r in ran].count("create") == 1


def test_the_refusal_says_how_many_times_it_was_done_in_the_turn(tmp_path: pathlib.Path) -> None:
    # Revisión ciega: «app.open X, another act, app.open X, app.open X»: the fourth was told «it happened once», and it
    # had happened twice.
    same = _call("app_open", {"appId": "Paint"})
    up = _call("audio_volume_adjust", {"direction": "up", "amount": 10})
    done = json.dumps({"status": "completed", "verification": "readback", "observed": {"final": 1}})
    mind, server = _configured(tmp_path, [same, up, same, same, _say("Listo."), _say("Listo.")])
    ran = _run(mind, mind.decide(1, "quiero Paint"), {"app.open": done, "audio.volume.adjust": done})
    assert len(ran) == 3
    refused = _tools(server)[3]
    assert "(times made in this turn: 2)" in json.loads(refused.split("\n")[0])["reason"]
    assert "lo que hay es lo que hizo ella (veces en este turno: 2)" in refused


def test_the_calls_written_after_a_refused_one_are_told_the_turn_goes_on(tmp_path: pathlib.Path) -> None:
    # Revisión ciega: with the tools still open, the calls behind the refused one read «the turn ended», which was false.
    both = {"choices": [{"message": {"content": "", "tool_calls": [
        {"id": "c2", "function": {"name": "schedule_alarms", "arguments": json.dumps(CREATE)}},
        {"id": "c3", "function": {"name": "app_open", "arguments": json.dumps({"appId": "Calendario"})}}]}}]}
    mind, server = _configured(tmp_path, [_call("schedule_alarms", CREATE), both, _say("Listo.")])
    mind.decide(1, "recuérdame mañana revisar el horno y abre el calendario")
    mind.continue_turn(2, _created(6))
    behind = [message for message in server.bodies[-1]["messages"] if message.get("tool_call_id") == "c3"]
    assert json.loads(behind[0]["content"])["reason"].startswith("a call before this one in the same message")
    assert "tool_choice" not in server.bodies[-1]


def test_the_refusal_says_how_the_first_ended_not_that_it_was_done(tmp_path: pathlib.Path) -> None:
    # Revisión RVR1 A1: a first call «sent without checking» was told «already completed… ya se hizo», more than its
    # receipt said; the refusal says how the first one ended, as its facts line did.
    sent = json.dumps({"status": "completed", "verification": "delivered_only", "observed": {"after": {"same": True}}})
    create = _call("schedule_alarms", CREATE)
    mind, server = _configured(tmp_path, [create, create, _say("Listo.")])
    mind.decide(1, "recuérdame mañana revisar el horno")
    mind.continue_turn(2, sent)
    refused = _tools(server)[1]
    assert "already completed" not in refused and "ya se hizo" not in refused
    assert "«enviado sin verificar" in refused and "ended «sent" not in refused


def test_the_calls_behind_a_refused_one_are_in_the_facts_line(tmp_path: pathlib.Path) -> None:
    # RVR1 A4: the 7:05 alarm written behind a repeated 7:00 one did not run and the facts line did not say so.
    both = {"choices": [{"message": {"content": "", "tool_calls": [
        {"id": "c2", "function": {"name": "schedule_alarms", "arguments": json.dumps(CREATE)}},
        {"id": "c3", "function": {"name": "app_open", "arguments": json.dumps({"appId": "Calendario"})}}]}}]}
    mind, server = _configured(tmp_path, [_call("schedule_alarms", CREATE), both, _say("Listo.")])
    mind.decide(1, "recuérdame mañana revisar el horno y abre el calendario")
    mind.continue_turn(2, _created(6))
    told = [message["content"] for message in server.bodies[-1]["messages"] if message.get("tool_call_id") == "c2"][0]
    assert "app_open → no se ejecutó" in told


def test_a_command_between_them_opens_it_again(tmp_path: pathlib.Path) -> None:
    # RVR1 A5: a shell command only gives its output, and it may have undone the first one (the folder deleted).
    create = _call("schedule_alarms", CREATE)
    catalog = _catalog()
    catalog["capabilities"].append(_cap("shell.command.run", {"type": "object", "properties": {
        "command": {"type": "string"}}}))
    output = json.dumps({"status": "completed", "verification": "output_only", "observed": {"stdout": ""}})
    mind, _ = _configured(tmp_path, [create, _call("shell_command_run", {"command": "x"}), create, _say("Listo.")],
                          catalog)
    ran = _run(mind, mind.decide(1, "recuérdame mañana revisar el horno"),
               {"schedule.alarms": _created, "shell.command.run": output})
    assert [r.split()[0] for r in ran] == ["schedule.alarms", "shell.command.run", "schedule.alarms"]


def test_a_grouped_call_that_only_gave_its_output_is_not_counted_as_acting(tmp_path: pathlib.Path,
                                                                         monkeypatch) -> None:
    # RVR1 A8: «effects_counted» and «effect_done» read «acted» the same way: an output alone is no act.
    monkeypatch.setenv("BAXY_AYUDAS", "effects_counted")
    listed = _call("schedule_alarms", {"action": "list"})
    items = json.dumps({"status": "completed", "verification": "output_only", "observed": {"items": []}})
    mind, server = _configured(tmp_path, [listed, listed, _say("No hay.")])
    _run(mind, mind.decide(1, "qué alarmas tengo"), {"schedule.alarms": items})
    assert "cada una actuó" not in _tools(server)[-1]


def test_a_catalog_without_the_fact_blocks_nothing(tmp_path: pathlib.Path) -> None:
    # An older App, or a bench's --catalog without it: nothing is held for a fact the catalog did not give.
    create = _call("schedule_alarms", CREATE)
    catalog = _catalog()
    for cap in catalog["capabilities"]:
        cap.pop("addsOnRepeat", None)
    mind, _ = _configured(tmp_path, [create, create, _say("Listo.")], catalog)
    mind.decide(1, "recuérdame mañana revisar el horno")
    assert mind.continue_turn(2, _created(6))["operation"] == "schedule.alarms"


def test_with_the_aid_off_the_same_create_runs(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "same_call_closes,same_call_next,facts_once")
    create = _call("schedule_alarms", CREATE)
    mind, _ = _configured(tmp_path, [create, create, _say("Listo.")])
    mind.decide(1, "recuérdame mañana revisar el horno")
    assert mind.continue_turn(2, _created(6))["operation"] == "schedule.alarms"


def test_the_facts_line_says_each_grouped_call_acted(tmp_path: pathlib.Path, monkeypatch) -> None:
    # Aid «effects_counted»: «×3 con los mismos argumentos → completado» read as one thing done; it says three acted.
    monkeypatch.setenv("BAXY_AYUDAS", "effects_counted")
    up = _call("audio_volume_adjust", {"direction": "up", "amount": 10})
    done = json.dumps({"status": "completed", "verification": "readback", "observed": {"final": 40}})
    mind, server = _configured(tmp_path, [up, up, up, _say("Listo.")])
    _run(mind, mind.decide(1, "sube el volumen tres pasos"), {"audio.volume.adjust": done})
    assert ("audio_volume_adjust ×3 con los mismos argumentos → completado y verificado; fueron 3 llamadas y cada una "
            "actuó: 3 veces, no una") in _tools(server)[-1]


def test_a_grouped_read_or_unchanged_call_is_not_counted_as_acting(tmp_path: pathlib.Path, monkeypatch) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "effects_counted")
    look = _call("window_list", {})
    seen = json.dumps({"status": "completed", "verification": "output_only", "windows": []})
    mind, server = _configured(tmp_path, [look, look, _say("No hay ventanas.")])
    _run(mind, mind.decide(1, "qué ventanas hay"), {"window.list": seen})
    assert "cada una actuó" not in _tools(server)[-1]


def test_the_fact_changes_no_byte_of_what_the_model_reads_before_the_request(tmp_path: pathlib.Path) -> None:
    # The prefix: the tools and the system text are the same with the fact and without it.
    with_fact, _ = _configured(tmp_path, [])
    catalog = _catalog()
    for cap in catalog["capabilities"]:
        cap.pop("addsOnRepeat", None)
    (tmp_path / "otra").mkdir()
    without, _ = _mind(tmp_path / "otra", [])
    without.configure(catalog)
    assert json.dumps(with_fact.tools, ensure_ascii=False) == json.dumps(without.tools, ensure_ascii=False)
    assert with_fact.system == without.system
    assert isinstance(Mind, type)


def test_the_refusal_says_as_data_that_it_was_not_made_and_how_many_were_made(tmp_path: pathlib.Path) -> None:
    # REPE2 (DI02, REPE1: «puse dos eventos» with one made): what the model needs to count is in the result as data
    # too: it was not made, and how many times this call was made in the turn.
    create = _call("schedule_alarms", CREATE)
    mind, server = _configured(tmp_path, [create, create, _say("Listo.")])
    mind.decide(1, "ponme dos recordatorios iguales mañana para revisar el horno")
    mind.continue_turn(2, _created(6))
    refused = json.loads(_tools(server)[1].split("\n")[0])
    # After the reason and what to tell (measured: first, the model made up a reason of its own).
    assert list(refused) == ["status", "reason", "earlier", "next", "made", "timesMadeInThisTurn"]
    assert refused["made"] is False and refused["timesMadeInThisTurn"] == 1


def test_the_data_of_the_refusal_counts_the_times_it_was_made_in_the_turn(tmp_path: pathlib.Path) -> None:
    same = _call("app_open", {"appId": "Paint"})
    up = _call("audio_volume_adjust", {"direction": "up", "amount": 10})
    done = json.dumps({"status": "completed", "verification": "readback", "observed": {"final": 1}})
    mind, server = _configured(tmp_path, [same, up, same, same, _say("Listo."), _say("Listo.")])
    _run(mind, mind.decide(1, "quiero Paint"), {"app.open": done, "audio.volume.adjust": done})
    refused = json.loads(_tools(server)[3].split("\n")[0])
    assert refused["made"] is False and refused["timesMadeInThisTurn"] == 2


def test_the_refusal_is_said_in_english_with_the_harness_in_english(tmp_path: pathlib.Path) -> None:
    create = _call("schedule_alarms", CREATE)
    mind, server = _mind(tmp_path, [create, create, _say("Done.")])
    try:
        mind.configure({**_catalog(), "lang": "en"})
        mind.decide(1, "remind me tomorrow to check the oven")
        mind.continue_turn(2, _created(6))
        assert ("not run: BAXY does not repeat in the same turn the same call with the same arguments; the earlier one "
                "ended «completed and verified»") in _tools(server)[1]
    finally:
        mind.configure({**_catalog(), "lang": "es"})
