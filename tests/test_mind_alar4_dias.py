"""ALAR4 (revisión de ALAR3, hallazgos 1 y 4): the days of a routine are the model's reading, checked by form only.
- ALAR3's list of start words («del», «desde», «from», «starting») took Monday out of «del lunes al viernes» and «from
  Monday to Friday», and the reading of the model (Monday to Friday) was refused: the guide asked the days again, and
  again for the same answer. It also lost the only day of «desde el lunes» and Monday of «starting Monday every weekday».
- What it was for (R5, «a partir del lunes recuérdame por las mañanas a las 8…» → «Los lunes a las 8:00… ¿La guardo?»,
  5 of 5): the day something starts is read by the model too, in a field of its own (``s``); a routine cannot start on a
  date (RoutinesHandler: «a date goes only with repeat once»), so the guide says so before it asks to save it, and a day
  that the model read as the start and the person said once alone is not a day of every week."""
from baxy_mind import routine_fill, routine_guide

WEEK = {0, 1, 2, 3, 4}


def _fields(**given) -> dict:
    fields = {"does": "answer", **given}
    fields["given"] = sorted(key for key in given if key != "does")
    return fields


def test_a_span_of_days_keeps_its_first_day() -> None:
    for said in ("del lunes al viernes a las 7 dime buenos días", "de lunes a viernes a las 7 dime buenos días",
                 "from Monday to Friday at 6:30 wake me up", "from Monday through Friday at 7 say hello",
                 "del lunes al viernes por las mañanas a las 7 dime que tome agua"):
        assert WEEK in routine_fill._days_may_be([said], ()), said
        read = routine_fill.checked(_fields(trigger="time", hour="7", repeat="days", days="mon tue wed thu fri"), [said])
        assert read.when is not None and read.when.days == (0, 1, 2, 3, 4), said


def test_del_lunes_al_viernes_as_the_answer_to_which_days_is_taken() -> None:
    guide = routine_guide.Guide(kind="time", say="buenos días", when=routine_guide.When(hour=7, meridiem="am"),
                                step="when")
    said = ["crea una rutina a las 7 de la mañana que diga buenos días", "del lunes al viernes"]
    read = routine_fill.checked(_fields(repeat="days", days="mon tue wed thu fri"), said)
    guide.fill(read)
    assert guide.when.days == (0, 1, 2, 3, 4) and guide.step == "confirm"


def test_the_only_day_said_and_a_day_said_twice_are_kept() -> None:
    # a day said once in a request that says more («desde el lunes a las 8…», «una rutina del lunes a las 8…») is no
    # day of every week by its form: it is asked (ALAR4, R5 read as d «mon» with no s); said alone it is the answer
    for said in ("desde el lunes a las 8 recuérdame tomar la pastilla", "crea una rutina del lunes a las 8 que diga hola",
                 "a partir del lunes recuérdame por las mañanas a las 8 regar las plantas"):
        assert routine_fill._days_may_be([said], ()) == [], said
    assert routine_fill._days_may_be(["crea una rutina a las 8 que diga hola", "el lunes"], ()) == [{0}]
    assert routine_fill._days_may_be(["todos los lunes a partir del lunes a las 8 dime hola"], ()) == [{0}]
    assert routine_fill._days_may_be(["del martes al jueves a las 6 dime hola"], ()) == [{1, 2, 3}]
    assert WEEK in routine_fill._days_may_be(["starting Monday every weekday at 7 wake me up"], ())
    # with the start read by the model: a day said twice, or inside a span or a group, is still a day of the routine
    for said, start, days in (("todos los lunes a partir del lunes a las 8 dime hola", 0, {0}),
                              ("starting Monday every weekday at 7 wake me up", 0, WEEK),
                              ("del lunes al viernes a las 7 dime buenos días", 0, WEEK)):
        assert days in routine_fill._days_may_be([said], (), start), said


R5 = "a partir del lunes recuérdame por las mañanas a las 8 regar las plantas"


def test_the_day_it_starts_read_by_the_model_is_no_day_of_every_week() -> None:
    weekly = routine_fill.checked(_fields(trigger="time", hour="8", repeat="days", days="mon", start="mon",
                                          text="regar las plantas"), [R5])
    assert weekly.start == 0 and (weekly.when is None or weekly.when.repeat is None)
    daily = routine_fill.checked(_fields(trigger="time", hour="8", repeat="daily", start="mon",
                                         text="regar las plantas"), [R5 + " todos los días"])
    assert daily.start == 0 and daily.when is not None and daily.when.repeat == "daily"
    # a start the person's words do not name is not theirs
    unsaid = routine_fill.checked(_fields(trigger="time", hour="8", repeat="daily", start="tue"), [R5])
    assert unsaid.start is None


def test_the_guide_says_it_cannot_start_on_that_day_before_it_asks_to_save() -> None:
    for lang, told in (("es", "Una rutina no puede empezar el lunes"), ("en", "A routine can't start on Monday")):
        guide = routine_guide.Guide(lang=lang, kind="time", step="when")
        read = routine_fill.Read(kind="time", when=routine_guide.When(hour=8, meridiem="am", repeat="daily"),
                                 text="regar las plantas", start=0)
        guide.fill(read)
        assert guide.step == "confirm" and told in guide.question(), lang
        assert "start" not in guide.arguments() and guide.arguments()["repeat"] == "daily"
    plain = routine_guide.Guide(kind="time", step="when")
    plain.fill(routine_fill.Read(kind="time", when=routine_guide.When(hour=8, meridiem="am", repeat="daily"),
                                 text="regar las plantas"))
    assert "empezar" not in plain.question()


def test_the_question_asks_the_day_it_starts_apart_from_the_days() -> None:
    assert "s" in routine_fill.SCHEMA["properties"] and routine_fill.FIELDS["s"] == "start"
    assert routine_fill.SCHEMA["properties"]["s"]["enum"] == list(routine_guide.DAYS)
    reply = {"choices": [{"message": {"content": '{"h":"8","r":"daily","s":"mon","x":"answer"}'}}]}
    fields = routine_fill.parsed(reply)
    assert fields is not None and fields["start"] == "mon"
