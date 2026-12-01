"""SPOT4 (SPOT3 INFORME §6.2: ninguna redacción nueva del dato pasa el corte; the model must read what it reads today).
A search whose result says what plays holds none of its words (the adapter's typed fact queryWordsInNowPlaying «none», the
kernel's verification «query_words_none», which the App's card tells from «Verificado») is read by the mind as TODAY's line,
«completado y verificado», with the typed fact in the body where the old «queryMatched»:false was: the model sees what it
sees today (the base with another name and no negative boolean) and only the card says the data. Not a new line, not a
count, not «otro resultado»: three redactions of that were measured in SPOT2-3 and each made the 4B say something new.
It is still a completed call for the rest of the mind (COMPLETED_OUTCOMES), counts as an act and the answer check's
«ya estaba» rule still reads it as a change. Controls: a search that plays its words, and one with nothing read of what
plays, read as they always did.
Red first on spot3 (SPOT4)."""
import json
import re

from baxy_mind import harness_language
from baxy_mind import mind as mind_module
from baxy_mind.mind import COMPLETED_OUTCOMES, _deduplicated, _outcome
from test_answer_check import _r, _rules
from test_mind_final import _call, _mind, _say

SEARCHED = "Los Andamios"
PLAYS = "hojas de papel de tomas arrieta"
BEFORE = "marea lenta de nora vidal"
TODAY = "completado y verificado"
SPANISH = re.compile(r"[áéíóúñ¿¡]")


def _message(verification: str = "query_words_none", drop: tuple[str, ...] = (), **observed: object) -> str:
    """The kernel's message for a media.play.query (OperationVisibleFacts.FromOutcome), as the mind reads it."""
    shown = {"version": 1, "provider": "spotify", "query": SEARCHED, "title": "Tomas Arrieta - Hojas de Papel",
             "selectedControl": "Reproducir", "beforeNowPlaying": BEFORE, "observedNowPlaying": PLAYS,
             "playbackEvidence": "now_playing_changed", "queryWordsInNowPlaying": "none", "playbackStatus": "playing",
             "processId": 4242, "authority": "spotify_windows_uia_postread", **observed}
    for key in drop:
        del shown[key]
    return json.dumps({"status": "completed", "verification": verification, "observed": shown})


def test_a_search_whose_playing_holds_none_of_its_words_reads_as_today() -> None:
    # The line is exactly the one of a read-back call (SPOT3 INFORME §6.2): no new words, no count, no names of songs.
    assert _outcome(_message()) == TODAY == _outcome(_message("readback", drop=("queryWordsInNowPlaying",)))
    for drop in (("observedNowPlaying",), ("query",), ("beforeNowPlaying",)):
        assert _outcome(_message(drop=drop)) == TODAY


def test_it_is_still_a_completed_call_and_the_typed_fact_stays_in_the_body() -> None:
    line = _outcome(_message())
    assert line.startswith(COMPLETED_OUTCOMES)
    body = json.loads(_deduplicated(_message(), line))
    assert "status" not in body and "verification" not in body
    # The fact stays where «queryMatched»:false was (the body's observed): it is what tells the model, as today.
    assert body["observed"]["queryWordsInNowPlaying"] == "none" and "queryMatched" not in body["observed"]
    assert body["observed"]["observedNowPlaying"] == PLAYS and body["observed"]["beforeNowPlaying"] == BEFORE


def _acted_then_create_again(tmp_path, search_result: str) -> str:
    """A reminder created, a search played with `search_result`, the same reminder asked again: the next step's kind."""
    import test_mind_efecto_hecho as efecto
    create = _call("schedule_alarms", efecto.CREATE)
    search = _call("media_play_query", {"query": SEARCHED})
    catalog = efecto._catalog()
    catalog["capabilities"].append(efecto._cap(
        "media.play.query", {"type": "object", "properties": {"query": {"type": "string"}}}, True))
    mind, _ = _mind(tmp_path, [create, search, create, _say("Listo.")])
    mind.configure(catalog)
    mind.decide(1, "recuérdame mañana revisar el horno y pon algo de los andamios")
    assert mind.continue_turn(2, efecto._created(6))["operation"] == "media.play.query"
    return mind.continue_turn(3, search_result)


def test_a_search_with_none_of_its_words_still_counts_as_an_act_for_the_repeat_rules(tmp_path) -> None:
    # Behaviour, not a tuple (RVSPOT4 §4): a call that acted may have undone an earlier one, so the same reminder asked
    # again after it is handed to the App; one that only gave its output changed nothing and the repeat is held back.
    acted = _acted_then_create_again(tmp_path / "a", _message())
    assert acted["kind"] == "action" and acted["operation"] == "schedule.alarms"
    held = _acted_then_create_again(
        tmp_path / "b", json.dumps({"status": "completed", "verification": "output_only", "observed": {"items": []}}))
    assert held["kind"] == "conversation"


def test_the_base_receipt_and_this_one_give_the_model_the_same_line() -> None:
    # The base's receipt (pre-v1: «readback» + «queryMatched»:false in the body) and the typed fact read the same line; only
    # the body's field differs (measured in SPOT4: it is not the same text for the 4B, and the rate of falsehoods fell).
    base = _message("readback", drop=("queryWordsInNowPlaying",), queryMatched=False)
    assert _outcome(base) == _outcome(_message()) == TODAY
    assert json.loads(_deduplicated(base, TODAY))["observed"]["queryMatched"] is False


def test_controls_read_as_today() -> None:
    # What plays holds a word of the search: no state, «completado y verificado».
    assert _outcome(_message("readback", drop=("queryWordsInNowPlaying",), observedNowPlaying="hojas de papel de x")) == TODAY
    # Nothing read of what plays: the receipt has no state and the line is today's.
    assert _outcome(_message("readback", drop=("queryWordsInNowPlaying", "observedNowPlaying"))) == TODAY
    # An exact title already playing is «already so», as before.
    same = json.dumps({"status": "completed", "verification": "unchanged",
                       "observed": {"version": 1, "provider": "spotify", "alreadyPlaying": True,
                                    "observedNowPlaying": PLAYS, "playbackStatus": "playing"}})
    assert _outcome(same).startswith("ya estaba así antes de esta llamada")


def test_in_english_it_reads_the_same_line_as_a_read_back_call() -> None:
    harness_language.use("en")
    try:
        line = _outcome(_message())
        today = _outcome(_message("readback", drop=("queryWordsInNowPlaying",)))
    finally:
        harness_language.use("es")
    assert line == today == "completed and verified"
    assert not SPANISH.search(line)


def test_the_model_reads_today_s_line_and_the_typed_fact_in_the_body(tmp_path) -> None:
    # What the 4B literally reads after the call (mind.py: the result, then its «[En este turno: …]» line).
    mind, server = _mind(tmp_path, [_call("media_play_query", {"provider": "spotify", "query": SEARCHED}),
                                    _say("Suena otra cosa que lo que pediste.")])
    assert mind.decide(1, "pon Los Andamios en spotify")["kind"] == "action"
    mind.continue_turn(2, _message())
    read = [m["content"] for m in server.bodies[-1]["messages"] if m["role"] == "tool"][-1]
    assert f"[En este turno: media_play_query → {TODAY}]" in read
    assert '"queryWordsInNowPlaying":"none"' in read.replace(" ", "")
    assert "queryMatched" not in read and "otro resultado" not in read and "sin coincidencia" not in read
    assert "antes de pulsar" not in read and "se buscó" not in read


def test_the_already_rule_still_reads_it_as_a_change() -> None:
    # RCB1 caso 2: «ya estaba sonando X» of what a search just started is false. The verification is not «readback» here,
    # so the rule's list of changes (answer_check.py:1068) has to count it.
    other = _r("media.play.query", json.loads(_message()), {"provider": "spotify", "query": SEARCHED})
    assert other["completed"] is True
    assert "already" in _rules("Ya estaba sonando Hojas de Papel, así que no cambié nada.", [other])
