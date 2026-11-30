"""MSES1 (LIMITES fila 1; MED3 punto 1b): a request to pause a video, with a video sounding in a browser that publishes no media
session. The facts line said «falló (media_session_not_found)» and the 4B told «no hay nada reproduciéndose» 15 of 15.
A failure whose result names what sounds without media controls (soundWithoutMediaControls, from Core Audio:
WindowsMediaSessionAdapter.NoSession) is told by that state first; it offers no call. Names made up."""

import json

from baxy_mind import harness_language
from baxy_mind.mind import SOUND_WITHOUT_CONTROLS, _outcome

# MSES2: what the line says when the mixer was not read / was read and nothing sounds (the fragments, not the whole).
NOT_READ = "no se leyó qué suena"
NOTHING_SOUNDS = "no suena nada"


def _no_session(sounding: object = None) -> str:
    observed = {"version": 1, "mediaSessions": 0, "pressed": False, "authority": "windows_core_audio_session_meter"}
    if sounding is not None:
        observed["soundWithoutMediaControls"] = sounding
    return json.dumps({"status": "failed", "error": "media_session_not_found", "observed": observed})


def test_what_sounds_without_controls_opens_the_line() -> None:
    told = _outcome(_no_session([{"process": "lumenbrowser", "name": "Lumen Browser"}]))
    assert told == SOUND_WITHOUT_CONTROLS.format(apps="lumenbrowser (Lumen Browser)") + " (media_session_not_found)"
    assert told.startswith("suena en lumenbrowser (Lumen Browser), que no publica controles de medios")
    assert "no se pulsó nada" in told
    assert not told.startswith("falló")


def test_a_name_that_is_the_process_is_said_once_and_several_are_joined() -> None:
    told = _outcome(_no_session([{"process": "charlador", "name": "Charlador"}, {"process": "lumenbrowser"}]))
    assert told.startswith("suena en charlador, lumenbrowser, que no publica")


def test_without_the_field_the_failure_says_it_was_not_read() -> None:
    # MSES2 (RVL14 A-2): a failure with no mixer read in it does not say nothing sounds; it says what is true.
    for observed in (_no_session(), _no_session([]), _no_session([{"process": " "}, "lumenbrowser"])):
        told = _outcome(observed)
        assert told.startswith("falló (media_session_not_found)") and NOT_READ in told and NOTHING_SOUNDS not in told


def test_with_the_aid_off_the_failure_is_told_as_before(monkeypatch) -> None:
    monkeypatch.setenv("BAXY_AYUDAS", "none")
    assert _outcome(_no_session([{"process": "lumenbrowser"}])) == "falló (media_session_not_found)"


def test_in_english_it_says_it_in_english() -> None:
    try:
        harness_language.use("en")
        from baxy_mind import mind
        told = mind._outcome(_no_session([{"process": "lumenbrowser", "name": "Lumen Browser"}]))
        assert told.startswith("sound plays in lumenbrowser (Lumen Browser), which publishes no media controls")
    finally:
        harness_language.use("es")


def test_the_turn_line_opens_with_the_sound_and_adds_no_next_not_done(tmp_path) -> None:
    # RVP1 hallazgo 4: the line no longer opens with «falló», so the aid «esta llamada falló y lo que dice su next no lo
    # hizo ella» does not join it (its next names no call, only what was read). A failure that still opens with «falló»
    # and has a next keeps it, as before.
    from baxy_mind.mind import NEXT_NOT_DONE
    from test_mind_final import _call, _mind, _say

    control = {"name": "media.control", "description": "Controla una sesión SMTC.", "group": "Música y audio",
               "argumentsSchema": {"type": "object", "properties": {"action": {"type": "string"}},
                                   "required": ["action"]}}

    def tool_line(observed: dict) -> str:
        mind, server = _mind(tmp_path, [_call("media_control", {"action": "pause"}), _say("Listo.")])
        mind.configure({"capabilities": [control], "baxyVersion": "1.5.6"})
        mind.decide(1, "detén lo que suena")
        mind.continue_turn(2, json.dumps({"status": "failed", "error": "media_session_not_found", "observed": observed}))
        return [m["content"] for m in server.bodies[-1]["messages"] if m["role"] == "tool"][-1]

    sounding = json.loads(_no_session([{"process": "lumenbrowser", "name": "Lumen Browser"}]))["observed"]
    sounding["next"] = "sound plays in lumenbrowser (Lumen Browser), which publishes no media controls"
    told = tool_line(sounding)
    assert "suena en lumenbrowser (Lumen Browser), que no publica controles de medios" in told
    assert NEXT_NOT_DONE.strip() not in told
    assert NEXT_NOT_DONE.strip() in tool_line({"version": 1, "next": "something else"})


def test_without_pressed_false_in_the_result_the_line_does_not_say_nothing_was_pressed() -> None:
    # RVP10 N-1: «no se pulsó nada» rests on the result's own pressed:false, not on the list being there.
    for pressed in (True, None):
        observed = json.loads(_no_session([{"process": "lumenbrowser", "name": "Lumen Browser"}]))
        observed["observed"].pop("pressed")
        observed["observed"]["mixerRead"] = True   # MSES2: the C# now writes it with the list
        if pressed is not None:
            observed["observed"]["pressed"] = pressed
        told = _outcome(json.dumps(observed))
        assert told == "falló (media_session_not_found)"
        assert "no se pulsó nada" not in told


def _read_nothing(**extra: object) -> str:
    observed = {"version": 1, "mediaSessions": 0, "mixerRead": True, "soundWithoutMediaControls": [],
                "authority": "windows_core_audio_session_meter", **extra}
    return json.dumps({"status": "failed", "error": "media_session_not_found", "observed": observed})


def test_a_mixer_read_with_nothing_sounding_says_so_and_not_that_it_was_not_read() -> None:
    # MSES2 (RVL14 A-2): the read that found nothing carries mixerRead:true; only it may be told «no suena nada».
    told = _outcome(_read_nothing())
    assert told.startswith("falló (media_session_not_found)") and NOTHING_SOUNDS in told
    assert NOT_READ not in told


def test_a_mixer_read_that_named_what_sounds_is_not_told_nothing_sounds() -> None:
    # The list is the fact; with it the line is the sound's (or, without pressed:false, plain), never «no suena nada».
    observed = json.loads(_read_nothing(pressed=True))
    observed["observed"]["soundWithoutMediaControls"] = [{"process": "lumenbrowser"}]
    told = _outcome(json.dumps(observed))
    assert NOTHING_SOUNDS not in told and NOT_READ not in told


def test_the_read_facts_are_told_only_with_the_aid_on_and_only_for_that_failure(monkeypatch) -> None:
    other = json.dumps({"status": "failed", "error": "smtc_session_access_failed", "observed": {"version": 1}})
    assert _outcome(other) == "falló (smtc_session_access_failed)"
    monkeypatch.setenv("BAXY_AYUDAS", "none")
    assert _outcome(_no_session()) == "falló (media_session_not_found)"
    assert _outcome(_read_nothing()) == "falló (media_session_not_found)"


def test_in_english_the_read_facts_are_told_in_english() -> None:
    try:
        harness_language.use("en")
        from baxy_mind import mind
        assert mind._outcome(_no_session()).endswith("what sounds was not read")
        assert mind._outcome(_read_nothing()).endswith("nothing sounds")
    finally:
        harness_language.use("es")
