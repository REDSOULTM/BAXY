"""Aid «said_days», RUT16 (RUT15's owner phrase in Esencial: «todos los lunes, miércoles y viernes a las 10 10 de la
mañana digas Buenos días…» became a reminder with recurrence daily at 10:10, or three reminders once each on Saturday,
Sunday and Monday). An alarm or reminder rings once, every day or every hour: a create is compared by form with the days
of the week the person's words of the turn name. Nothing is set; the result says so, as data, with what rings on some
days of the week, and the model decides again, once per turn."""
import datetime as dt
import json
from pathlib import Path

from baxy_mind.mind import Mind
from test_mind_final import _call, _mind, _say

OWNER = ("quiero que todos los lunes, miércoles y viernes a las 10 10 de la mañana digas Buenos días, Aurelio, que "
         "tengas una linda jornada")
FRIDAY = dt.datetime(2026, 11, 13, 16, 27)   # the owner's moment: Friday, 16:27


def _not_run(mind) -> list[dict]:
    told = []
    for message in mind.conversation:
        if message["role"] == "tool" and str(message.get("content")).startswith("{"):
            body = json.loads(str(message["content"]).split("\n", 1)[0])
            if body.get("status") == "not_run":
                told.append(body)
    return told


def _at_friday(monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    monkeypatch.setattr(Mind, "_now", staticmethod(lambda: FRIDAY))
    monkeypatch.setattr(Mind, "_today", staticmethod(lambda: FRIDAY.date()))


def test_a_daily_reminder_for_days_said_goes_back_with_the_days_and_the_number_said_twice(tmp_path: Path,
                                                                                         monkeypatch) -> None:
    _at_friday(monkeypatch)
    daily = {"action": "create", "kind": "reminder", "title": "Buenos días, Aurelio", "at": "10:10",
             "recurrence": "daily"}
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", daily), _say("¿Lo hago como rutina?")])
    step = mind.decide(1, OWNER)
    assert step["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 1 and told[0]["days"] == ["Monday", "Wednesday", "Friday"]
    assert "all seven days" in told[0]["reason"] and "«10» twice in a row" in told[0]["reason"]


def test_reminders_once_on_days_not_said_go_back_and_the_ones_queued_behind_do_not_run(tmp_path: Path,
                                                                                      monkeypatch) -> None:
    _at_friday(monkeypatch)
    calls = [{"action": "create", "kind": "reminder", "title": "Buenos días, Aurelio", "inMinutes": minutes}
             for minutes in (1440, 2880, 4320)]
    three = {"choices": [{"message": {"content": "", "tool_calls": [
        {"id": f"c{n}", "function": {"name": "schedule_alarms", "arguments": json.dumps(args)}}
        for n, args in enumerate(calls)]}}]}
    mind, _ = _mind(tmp_path, [three, _say("Entendido.")])
    assert mind.decide(1, OWNER)["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 3 and "Saturday 2026-11-14 at 16:27" in told[0]["reason"]
    assert all(f"The next {day} is 2026-11-{date}" in told[0]["reason"]
               for day, date in (("Monday", 16), ("Wednesday", 18), ("Friday", 20)))
    assert all("did not complete" in later["reason"] for later in told[1:])


def test_it_is_told_once_and_the_same_call_runs(tmp_path: Path, monkeypatch) -> None:
    # VIVA2: for days said as every week («todos los lunes…») a daily call has no escape of «once» (see the end of this
    # file); I173: nor for days said once with nothing that comes back («el lunes y el viernes», below). Words that say
    # something comes back besides a day («desde el lunes, cada mañana») keep the escape: the same call again runs.
    # ALAR5: «the same call again runs» holds where its first ring is on the day said; a call that first rings on another
    # day (10:00 from Friday 16:27 rings on Saturday) does not run twice: the one that rings from Monday does.
    _at_friday(monkeypatch)
    daily = _call("schedule_alarms", {"action": "create", "at": "10:00", "recurrence": "daily", "title": "Buenos días"})
    monday = _call("schedule_alarms", {"action": "create", "at": "2026-11-16T10:00", "recurrence": "daily",
                                       "title": "Buenos días"})
    mind, _ = _mind(tmp_path, [daily, monday])
    assert mind.decide(1, "desde el lunes pon una alarma cada mañana a las 10")["arguments"]["recurrence"] == "daily"
    assert len(_not_run(mind)) == 1


def test_what_the_days_said_allow_runs(tmp_path: Path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    for said, args in (
            ("pon una alarma todos los días a las 7 menos los domingos", {"at": "07:00", "recurrence": "daily"}),
            ("despiértame el lunes a las 7", {"at": "2026-11-16T07:00"}),
            ("recuérdame el martes a las 9 llamar a mi madre", {"at": "2026-11-17 09:00"}),
            ("recuérdame mañana a las 9 que el viernes es el cumpleaños de Ana", {"at": "09:00"}),
            ("ponme una alarma a las 8", {"at": "08:00", "recurrence": "daily"}),
            ("avísame cada hora los lunes", {"inMinutes": 60, "recurrence": "hourly"}),
            ("on Saturday at 9 remind me", {"at": "2026-11-14T09:00"})):   # VIVA2: inMinutes 1440 rings at 16:27
        mind, _ = _mind(tmp_path, [_call("schedule_alarms", {"action": "create", "kind": "reminder", **args})])
        assert mind.decide(1, said)["kind"] == "action", said
        assert _not_run(mind) == [], said


def test_a_day_said_in_english_is_compared_too(tmp_path: Path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", {"action": "create", "at": "2026-11-18T09:00"}), _say("Ok.")])
    mind.decide(1, "set an alarm for Thursday at 9")
    told = _not_run(mind)
    assert len(told) == 1 and "Wednesday 2026-11-18 at 09:00" in told[0]["reason"] and told[0]["days"] == ["Thursday"]
    # the date the day said comes next, so the model need not count it (held-out u04: «el jueves» set on Friday 20)
    assert "The next Thursday is 2026-11-19" in told[0]["reason"]


def test_without_the_aid_it_runs(tmp_path: Path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    monkeypatch.setenv("BAXY_AYUDAS", "none")
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", {"action": "create", "at": "10:10", "recurrence": "daily"})])
    assert mind.decide(1, OWNER)["arguments"]["recurrence"] == "daily"


def test_once_on_a_day_said_as_every_week_goes_back(tmp_path: Path, monkeypatch) -> None:
    # DIAX20 (la 1650, 16-11): «todos los lunes a las 10» → un aviso el lunes siguiente y «cada lunes», o uno por lunes.
    _at_friday(monkeypatch)
    for said, at in (("quiero que todos los lunes a las 10 de la mañana digas hola", "2026-11-16T10:00"),
                     ("cada martes a las 8 recuérdame regar", "2026-11-17T08:00"),
                     ("los sábados a las 9 dime que salga a correr", "2026-11-14T09:00"),
                     ("every Saturday at 9 remind me", "2026-11-14T09:00")):
        mind, _ = _mind(tmp_path, [_call("schedule_alarms", {"action": "create", "kind": "reminder", "at": at}),
                                   _say("¿Lo hago como rutina?")])
        assert mind.decide(1, said)["kind"] != "action", said
        told = _not_run(mind)
        assert len(told) == 1 and "as every week" in told[0]["reason"] and "is a routine" in told[0]["reason"], said


# VIVA2 (T13 de VIVO6, 19-11: «recuérdame todos los lunes a las 10 de la mañana que revise las facturas» → una alarma
# diaria a las 19:55 que decía «las 10»). La traza: `said_days` retuvo la primera llamada (recurrence daily, inMinutes
# 1440), cuyo texto decía «the same call again sets it», y el modelo repitió la misma llamada, que corrió.
T13 = "recuérdame todos los lunes a las 10 de la mañana que revise las facturas"
T13_CALL = {"action": "create", "kind": "reminder", "title": "Revisar facturas", "recurrence": "daily", "inMinutes": 1440}


def test_a_daily_alarm_on_a_weekly_phrase_is_held_every_time_not_once(tmp_path: Path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    daily = _call("schedule_alarms", T13_CALL)
    mind, _ = _mind(tmp_path, [daily, daily, _say("Eso es una rutina: ¿la guardo?")])
    step = mind.decide(1, T13)
    assert step["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 2 and all(body["days"] == ["Monday"] for body in told)
    assert "the same call again sets it" not in told[0]["reason"]


def test_a_daily_alarm_on_days_not_said_as_every_week_is_still_told_once(tmp_path: Path, monkeypatch) -> None:
    # not a weekly phrase, and words that say something comes back («a partir del martes, todas las noches»): the first
    # create is held and the same call again runs, as before
    _at_friday(monkeypatch)
    daily = _call("schedule_alarms", {"action": "create", "at": "10:00", "recurrence": "daily", "title": "Buenos días"})
    tuesday = _call("schedule_alarms", {"action": "create", "at": "2026-11-17T10:00", "recurrence": "daily",
                                        "title": "Buenos días"})   # ALAR5: the call that rings from the day said runs
    mind, _ = _mind(tmp_path, [daily, tuesday])
    assert mind.decide(1, "a partir del martes ponme una alarma todas las noches a las 10")["arguments"]["recurrence"] == "daily"
    told = _not_run(mind)
    # ALAR6: the text says what the program does, not that the same call again sets it (it does not run: ring_start_again)
    assert len(told) == 1 and "the same call again sets it" not in told[0]["reason"]
    assert "The same call again does not run; a call that rings first on" in told[0]["reason"]


def test_with_no_days_said_a_call_at_the_hour_of_the_request_runs_as_in_cand_157(tmp_path: Path, monkeypatch) -> None:
    # I172 (A1 of RVL28): «said_ring_hour» is gone. It held a call that rings at the hour of the request (16:27 here)
    # when the words say another clock time; measured with the clock at the request, it held the right reminder of
    # «mañana por la tarde que el lunes a las 10…» and the 4B then set it at the event's hour (27 of 35; cand-157 0).
    # With no days of the week said, nothing holds the hour: the model decides, as in cand-157 (limit written).
    _at_friday(monkeypatch)
    for said, args in (("recuérdame mañana a las 10 de la mañana que revise las facturas", {"inMinutes": 1440}),
                       ("recuérdame todos los días a las 8 y media que tome la pastilla",
                        {"inMinutes": 1440, "recurrence": "daily"})):
        mind, _ = _mind(tmp_path, [_call("schedule_alarms", {"action": "create", "kind": "reminder", "title": "Aviso",
                                                              **args})])
        assert mind.decide(1, said)["kind"] == "action", said
        assert _not_run(mind) == [], said


def test_what_the_hour_said_allows_runs(tmp_path: Path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    for said, args in (
            ("recuérdame mañana a las 10 de la mañana que revise las facturas", {"at": "10:00"}),
            ("recuérdame a las 10 llamar al banco", {"at": "10:00"}),
            ("recuérdame a las 10 llamar al banco", {"at": "22:00"}),            # no half said: either
            ("recuérdame todos los días a las 8 y media que tome la pastilla", {"at": "08:30", "recurrence": "daily"}),
            ("recuérdame todos los días a las 8 que tome la pastilla", {"at": "20:00", "recurrence": "daily"}),
            ("recuérdame mañana a las 9 que el viernes es el cumpleaños de Ana", {"at": "2026-11-14 09:00"}),
            ("recuérdame en 10 minutos que apague el horno", {"inMinutes": 10}),
            ("recuérdame en 5 minutos que apague el horno", {"inMinutes": 5}),
            ("avísame dentro de una hora", {"inMinutes": 60}),
            ("recuérdame en 30 minutos que a las 6 tengo cita", {"inMinutes": 30}),
            ("avísame cada hora", {"inMinutes": 60, "recurrence": "hourly"}),
            ("pon un recordatorio de llamar a dos clientes", {"inMinutes": 45}),
            ("recuérdame a las 22 horas que cierre", {"at": "22:00"}),
            ("remind me every day at 9 pm to stretch", {"at": "21:00", "recurrence": "daily"})):
        mind, _ = _mind(tmp_path, [_call("schedule_alarms", {"action": "create", "kind": "reminder", **args})])
        assert mind.decide(1, said)["kind"] == "action", said
        assert _not_run(mind) == [], said


# VIVA3 (A1 de RVL23): «avísame 15 minutos antes de mi reunión de las 3» → `at: "14:45"`: la hora dicha (las 3) y la de la
# llamada son distintas a propósito. Una frase que dice además una duración («15 minutos», «media hora», «una hora»,
# «dos horas») no se compara con la hora que suena la llamada, la cuente en minutos o la ponga con `at`.
BEFORE_AFTER = (
    ("avísame 15 minutos antes de mi reunión de las 3", {"at": "14:45"}),
    ("avísame media hora antes de las 8", {"at": "07:30"}),
    ("avísame una hora después de las 5", {"at": "18:00"}),
    ("recuérdame un cuarto de hora antes de las 4 y media que llame", {"at": "16:15"}),
    ("recuérdame dos horas antes de las 9 que salga", {"at": "2026-11-14T19:00"}),
    ("remind me 15 minutes before my 3 pm meeting", {"at": "14:45"}),
    ("remind me an hour after 5 pm to call", {"at": "18:00"}),
    ("avísame 15 minutos antes de mi reunión de las 3", {"inMinutes": 1318}))


def test_a_reminder_counted_back_or_forward_from_an_hour_said_runs(tmp_path: Path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    for said, args in BEFORE_AFTER:
        mind, _ = _mind(tmp_path, [_call("schedule_alarms", {"action": "create", "kind": "reminder", **args})])
        assert mind.decide(1, said)["kind"] == "action", said
        assert _not_run(mind) == [], said


def test_a_clock_said_with_no_length_of_time_is_not_compared_any_more(tmp_path: Path, monkeypatch) -> None:
    # held-out de VIVA2 (ho-h09): «a las nueve y cuarto» puesta con `at` a la hora del pedido (16:27) o a otra (19:30).
    # I172 (A1 de RVL28): sin «said_ring_hour», las dos corren, como en cand-157; decide el modelo (límite escrito).
    _at_friday(monkeypatch)
    for at in ("2026-11-14T16:27", "2026-11-14T19:30"):
        mind, _ = _mind(tmp_path, [_call("schedule_alarms", {"action": "create", "kind": "reminder", "at": at,
                                                              "title": "Comprar el regalo"})])
        assert mind.decide(1, "recuérdame mañana a las nueve y cuarto que compre el regalo")["kind"] == "action", at
        assert _not_run(mind) == [], at


# VIVA3 (A2 de RVL23): una llamada `recurrence: "hourly"` ante «todos los lunes a las 10» no la retenía nada, y el texto
# de la retención diaria le enseñaba la salida horaria («every day or every hour»).
HOURLY = {"action": "create", "kind": "reminder", "title": "Revisar facturas", "recurrence": "hourly", "inMinutes": 60}


def test_an_hourly_alarm_on_a_weekly_phrase_is_held_and_the_second_one_ends_the_turn(tmp_path: Path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    hourly = _call("schedule_alarms", HOURLY)
    mind, _ = _mind(tmp_path, [hourly, hourly, _say("Eso es una rutina: ¿la guardo?")])
    assert mind.decide(1, T13)["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 2 and all(body["days"] == ["Monday"] for body in told)
    assert "every hour" in told[0]["reason"] and "does not run" in told[0]["reason"]


def test_the_texts_of_the_days_held_do_not_teach_the_hourly_way_out(tmp_path: Path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    daily = _call("schedule_alarms", T13_CALL)
    mind, _ = _mind(tmp_path, [daily, daily, _say("¿Lo hago como rutina?")])
    assert mind.decide(1, T13)["kind"] != "action"
    for body in _not_run(mind):
        assert "every hour" not in json.dumps(body) and "or every hour" not in json.dumps(body)


def test_an_hourly_alarm_whose_words_say_every_length_of_time_runs(tmp_path: Path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    for said, args in (("avísame cada hora los lunes", {"inMinutes": 60}),
                       ("avísame cada 2 horas los lunes que beba agua", {"inMinutes": 120}),
                       ("remind me every 30 minutes on Mondays to stretch", {"inMinutes": 30}),
                       ("remind me every hour on Monday", {"inMinutes": 60}),
                       ("recuérdame cada media hora los lunes que me levante", {"inMinutes": 30})):
        mind, _ = _mind(tmp_path, [_call("schedule_alarms", {"action": "create", "kind": "reminder",
                                                              "recurrence": "hourly", **args})])
        assert mind.decide(1, said)["kind"] == "action", said
        assert _not_run(mind) == [], said


# I170 (B1 de RVL25): la hora que la persona cuenta hacia atrás desde otra («un cuarto para las 8», «a las 7, pero que
# suene un cuarto antes») o que `forms` lee mal («6 y tres cuartos» → 06:03) no es la hora en que suena la alarma bien
# puesta: la retención (con `clocks_said`, quitado en I174) leía la hora del reloj nombrado y afirmaba esa hora como la dicha y no ponía la alarma.
# Ahora sólo retiene una llamada que suena lejos (más de 60 minutos) de toda hora dicha: aritmética, no palabras.
COUNTED_BACK = (
    ("ponme una alarma a un cuarto para las 8", {"at": "07:45"}),
    ("despiértame a las 6 y tres cuartos", {"at": "06:45"}),
    ("despiértame a las 7, pero que suene un cuarto antes", {"at": "06:45"}),
    ("despiértame a las 7, pero que suene 10 antes", {"at": "06:50"}),
    ("alarma a cinco para las 8", {"at": "07:55"}),
    ("despiértame a veinte para las siete", {"at": "06:40"}),
    ("recuérdame a las once y media de la noche que cierre", {"at": "2026-11-14T00:10"}),   # pasada la medianoche
)


def test_an_alarm_counted_back_from_the_hour_said_runs(tmp_path: Path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    for said, args in COUNTED_BACK:
        mind, _ = _mind(tmp_path, [_call("schedule_alarms", {"action": "create", "kind": "alarm", **args})])
        assert mind.decide(1, said)["kind"] == "action", said
        assert _not_run(mind) == [], said


def test_the_vivo6_t13_daily_alarm_on_mondays_is_still_held_by_the_days(tmp_path: Path, monkeypatch) -> None:
    # VIVO6 T13: «todos los lunes a las 10 de la mañana» as a daily call rung at the hour of the request (19:55). What
    # holds it is «said_days» (days of the week said), not the hour: I172 took «said_ring_hour» out.
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    evening = dt.datetime(2026, 11, 19, 19, 55)
    monkeypatch.setattr(Mind, "_now", staticmethod(lambda: evening))
    monkeypatch.setattr(Mind, "_today", staticmethod(lambda: evening.date()))
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", T13_CALL), _say("¿Lo hago como rutina?")])
    assert mind.decide(1, T13)["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 1 and told[0]["days"] == ["Monday"]


# I173 (ho-03 de I172): «recuérdame el jueves a esta misma hora que el sábado a las 8 de la noche viene el fontanero», dicho
# el viernes a las 21:15. La traza: el 4B pone primero un aviso hoy a las 21:15 («a esta misma hora»), `said_days` lo retiene
# (viernes no es un día dicho) y después pone un recordatorio diario desde el jueves (5 de 10), que corría porque la
# retención se dice una vez por turno. Un día dicho una vez y una llamada que suena todos los días no casan.
HO03 = "recuérdame el jueves a esta misma hora que el sábado a las 8 de la noche viene el fontanero"
HO03_TODAY = {"action": "create", "at": "2026-11-20T21:15", "kind": "reminder", "title": "Fontanero el jueves a las 21:15"}
HO03_DAILY = {"action": "create", "at": "2026-11-26T21:15", "kind": "reminder", "title": "Fontanero el jueves a las 21:15",
              "recurrence": "daily"}


def _at_ho03(monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    evening = dt.datetime(2026, 11, 20, 21, 15)
    monkeypatch.setattr(Mind, "_now", staticmethod(lambda: evening))
    monkeypatch.setattr(Mind, "_today", staticmethod(lambda: evening.date()))


def test_ho03_a_daily_call_after_the_days_held_a_call_today_does_not_run(tmp_path: Path, monkeypatch) -> None:
    _at_ho03(monkeypatch)
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", HO03_TODAY), _call("schedule_alarms", HO03_DAILY),
                               _say("No puse ningún aviso: ¿a qué hora del jueves te lo recuerdo?")])
    step = mind.decide(1, HO03)
    assert step["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 2 and told[0]["days"] == ["Thursday", "Saturday"]
    assert told[1]["error"] == "ring_days_not_asked" and "routine" not in json.dumps(told[1])


def test_a_daily_call_on_days_said_once_is_held_every_time_not_once(tmp_path: Path, monkeypatch) -> None:
    _at_friday(monkeypatch)
    daily = _call("schedule_alarms", {"action": "create", "at": "10:00", "recurrence": "daily", "title": "Buenos días"})
    for said in ("pon una alarma el lunes y el viernes a las 10", HO03, "remind me on Thursday and Saturday at 10 to call the bank"):
        mind, _ = _mind(tmp_path, [daily, daily, _say("¿Qué días quieres que suene?")])
        assert mind.decide(1, said)["kind"] != "action", said
        told = _not_run(mind)
        assert len(told) == 2 and "does not run" in told[0]["reason"], said


def test_ho03_the_reminder_once_on_the_day_said_still_runs(tmp_path: Path, monkeypatch) -> None:
    _at_ho03(monkeypatch)
    once = dict(HO03_DAILY)
    once.pop("recurrence")
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", HO03_TODAY), _call("schedule_alarms", once)])
    step = mind.decide(1, HO03)
    assert step["kind"] == "action" and step["arguments"]["at"] == "2026-11-26T21:15"
    assert len(_not_run(mind)) == 1


def test_t13_is_still_held_with_the_days_said_as_every_week(tmp_path: Path, monkeypatch) -> None:
    _at_ho03(monkeypatch)
    daily = _call("schedule_alarms", T13_CALL)
    mind, _ = _mind(tmp_path, [daily, daily, _say("Eso es una rutina: ¿la guardo?")])
    assert mind.decide(1, T13)["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 2 and "routine" in json.dumps(told[1])


def test_ho03_the_call_held_once_says_what_an_alarm_rings_and_an_hourly_one_after_it_does_not_run(tmp_path: Path,
                                                                                                    monkeypatch) -> None:
    # I173: the sentence of cand-157 is back where the call is held once («rings once, every day or every hour»); the
    # way out it names is closed by form: an hourly call after it does not run either, and the turn's calls end.
    _at_ho03(monkeypatch)
    hourly = {"action": "create", "kind": "reminder", "title": "Fontanero", "recurrence": "hourly", "inMinutes": 60}
    mind, _ = _mind(tmp_path, [_call("schedule_alarms", HO03_TODAY), _call("schedule_alarms", hourly),
                               _say("No puse ningún aviso.")])
    assert mind.decide(1, HO03)["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 2 and "rings once, every day or every hour" in told[0]["reason"]
    assert told[1]["error"] == "ring_days_not_asked"


# I174 (A1 de RVL30): «ponme una alarma diaria a las 7 a partir del lunes» (viernes 10:00) → una diaria desde el lunes a
# las 7 se retenía siempre («not what they asked», «with nothing that comes back»): la alarma pedida no se ponía nunca, y
# el resultado afirmaba lo que la persona quería. Una diaria que empieza el único día dicho no suena ningún día antes ni
# entre días dichos: se retiene una vez, sólo con datos de forma, y la misma llamada otra vez corre (como en cand-157).
A1 = (("ponme una alarma diaria a las 7 a partir del lunes", "2026-11-23T07:00"),
      ("empezando el lunes recuérdame siempre a las 9 beber agua", "2026-11-23T09:00"),
      ("starting monday remind me mornings at 8 to take my pill", "2026-11-23T08:00"),
      ("set a nightly reminder at 10 starting monday to take my pill", "2026-11-23T22:00"))
INTENT = ("not what they asked", "nothing that comes back", "do not say every day", "once,")


def _at_ten(monkeypatch) -> None:
    monkeypatch.delenv("BAXY_AYUDAS", raising=False)
    morning = dt.datetime(2026, 11, 20, 10, 0)
    monkeypatch.setattr(Mind, "_now", staticmethod(lambda: morning))
    monkeypatch.setattr(Mind, "_today", staticmethod(lambda: morning.date()))


def test_a1_a_daily_call_from_the_one_day_said_is_held_once_and_the_same_call_runs(tmp_path: Path,
                                                                                  monkeypatch) -> None:
    _at_ten(monkeypatch)
    for said, at in A1:
        daily = _call("schedule_alarms", {"action": "create", "at": at, "recurrence": "daily", "title": "Aviso"})
        mind, _ = _mind(tmp_path, [daily, daily])
        step = mind.decide(1, said)
        assert step["kind"] == "action" and step["arguments"]["recurrence"] == "daily", said
        told = _not_run(mind)
        assert len(told) == 1 and told[0]["days"] == ["Monday"], said
        reason = told[0]["reason"]
        # la retención de una vez dice lo mismo que en cand-157 (I174: con «first on…» y sin «do not say every day», el
        # 4B reescribía la diaria sin fecha y decía «empezando el lunes» de una que empezaba el sábado)
        assert "the same call again sets it" in reason and "first on" not in reason, said
        assert not any(claim in reason for claim in INTENT[:2]), said


def test_a1_a_daily_call_from_a_day_not_said_is_held_once_as_in_cand_157(tmp_path: Path, monkeypatch) -> None:
    # La misma frase con una diaria que empieza mañana (sábado; el 4B la escribe así, sin fecha): con un solo día dicho se
    # retiene una vez y la misma llamada otra vez corre, como en cand-157 (I174: retenerla siempre dejaba sin poner la
    # alarma pedida «de lunes en adelante» donde cand-157 la ponía).
    # ALAR5: la misma llamada otra vez ya no corre si empieza otro día que el dicho (ring_start_again: sin fecha del lunes
    # la diaria suena desde mañana y el 4B decía «a partir del lunes», R7 de VIVO8); la que lleva la fecha del lunes corre.
    _at_ten(monkeypatch)
    daily = _call("schedule_alarms", {"action": "create", "at": "07:00", "recurrence": "daily", "title": "Alarma"})
    monday = _call("schedule_alarms", {"action": "create", "at": "2026-11-23T07:00", "recurrence": "daily",
                                       "title": "Alarma"})
    mind, _ = _mind(tmp_path, [daily, monday])
    step = mind.decide(1, A1[0][0])
    assert step["kind"] == "action" and step["arguments"]["at"] == "2026-11-23T07:00"
    told = _not_run(mind)
    # ALAR6: the text says what the program does, not that the same call again sets it (it does not run: ring_start_again)
    assert len(told) == 1 and "the same call again sets it" not in told[0]["reason"]
    assert "The same call again does not run; a call that rings first on" in told[0]["reason"]
    assert not any(claim in json.dumps(told) for claim in INTENT[:2])


def test_a1_with_two_days_said_once_a_daily_call_says_only_data_and_ends_the_turn(tmp_path: Path, monkeypatch) -> None:
    # Con dos días dichos una vez la diaria suena entre ellos días que nadie nombra: se retiene siempre y el turno se
    # cierra, pero el resultado ya no afirma qué quiso la persona («not what they asked», «nothing that comes back»).
    _at_ten(monkeypatch)
    daily = _call("schedule_alarms", {"action": "create", "at": "07:00", "recurrence": "daily", "title": "Alarma"})
    mind, _ = _mind(tmp_path, [daily, daily, _say("No puse la alarma.")])
    assert mind.decide(1, "ponme una alarma a las 7 el lunes y el jueves")["kind"] != "action"
    told = _not_run(mind)
    assert len(told) == 2 and "first on Saturday 2026-11-21 at 07:00" in told[0]["reason"]
    assert "also on days the person's words do not name" in told[0]["reason"]
    assert told[1]["error"] == "ring_days_not_asked" and "they name Monday and Thursday" in told[1]["reason"]
    assert not any(claim in json.dumps(told) for claim in INTENT)


def test_a1_ho03_and_t13_still_do_not_run(tmp_path: Path, monkeypatch) -> None:
    # Guardas de I173 con la aritmética nueva: ho-03 nombra dos días (la diaria desde el jueves suena el viernes, que
    # no dicen) y T13 los dice como cada semana.
    _at_ho03(monkeypatch)
    for said, calls in ((HO03, [HO03_TODAY, HO03_DAILY]), (HO03, [HO03_DAILY, HO03_DAILY]), (T13, [T13_CALL, T13_CALL])):
        mind, _ = _mind(tmp_path, [_call("schedule_alarms", c) for c in calls] + [_say("No puse ningún aviso.")])
        assert mind.decide(1, said)["kind"] != "action", (said, calls)
        assert len(_not_run(mind)) == 2, (said, calls)
