"""When a request heard ends (src/baxy_mind/voice.py, Voice._over) and how the call is cut from its transcript
(Voice._transcribe): pinned as measured with the owner's voice in WakewordBaxy/probar_baxy.py and TranscripcionBaxy,
so a change to the endpointing is a decision and not an accident."""
import math
import queue
from types import SimpleNamespace

import numpy
import pytest

from baxy_mind import voice
from baxy_mind.early import EARLY_SILENCE_S
from baxy_mind.voice import BLOCK, RATE, Voice

LOUD, QUIET = 0.05, 0.002  # above and below VOICE_RMS (0.012)


def _heard(mode: str, *pieces: tuple[float, float]) -> Voice:
    """A voice in `mode` whose request opened at 0 s and has heard each (seconds, level) in order, all of it heard as
    speech by Silero: here the levels decide."""
    listening = object.__new__(Voice)
    listening._mode, listening._released, listening._first = mode, False, 0
    listening._audio = numpy.concatenate([numpy.full(int(s * RATE), level, numpy.float32) for s, level in pieces])
    listening._speech = numpy.ones(len(listening._audio), bool)
    listening._soft = listening._speech  # the same marks at SPEECH_FIRST_P (_with_low: more there)
    listening._total = len(listening._audio)
    listening._early_at = listening._early_heard = None
    return listening


@pytest.mark.parametrize("mode", ["wake", "direct"])
def test_a_request_ends_after_the_silence_that_follows_its_last_voice(mode: str) -> None:
    assert not _heard(mode, (1.5, LOUD), (voice.END_SILENCE_S - 0.1, QUIET))._over(0.0)
    assert _heard(mode, (1.5, LOUD), (voice.END_SILENCE_S, QUIET))._over(0.0)


def test_a_pause_shorter_than_the_silence_does_not_end_it() -> None:
    assert not _heard("wake", (1.0, LOUD), (0.6, QUIET), (0.5, LOUD), (0.6, QUIET))._over(0.0)


@pytest.mark.parametrize("mode", ["wake", "direct"])
def test_under_steady_noise_a_request_ends_after_the_silence_that_follows_its_last_speech(mode: str) -> None:
    # the noise stays loud (above VOICE_RMS) all along; Silero heard speech only in the first 1.5 s
    def noisy(silence_s: float) -> Voice:
        heard = _heard(mode, (1.5 + silence_s, LOUD))
        heard._speech[int(1.5 * RATE):] = False
        return heard

    assert not noisy(voice.END_SILENCE_S - 0.1)._over(0.0)
    assert noisy(voice.END_SILENCE_S)._over(0.0)


def _called(room: float, *pieces: tuple[float, float, bool]) -> Voice:
    """«Baxy» heard after 3 s of a room at level ``room`` (no speech in it) and then each (seconds, level, speech) from
    the trigger, at 3 s."""
    heard = _heard("wake", (3.0, room), *[(s, level) for s, level, _ in pieces])
    heard._speech[:3 * RATE] = False
    at = 3 * RATE
    for s, _, speech in pieces:
        heard._speech[at:at + int(s * RATE)] = speech
        at += int(s * RATE)
    return heard


def test_in_a_loud_room_silero_s_hold_of_baxy_is_not_the_request() -> None:
    # Silero holds «Baxy» 0.7 s past the trigger in the noise; a pause of 0.9 s after that is not the end of a request
    pause = ((0.7, LOUD, True), (voice.END_SILENCE_S, LOUD, False))
    assert not _called(LOUD, *pause)._over(3.0)
    assert not _called(LOUD, *pause, (1.0, LOUD, True), (voice.END_SILENCE_S - 0.1, LOUD, False))._over(3.0)
    assert _called(LOUD, *pause, (1.0, LOUD, True), (voice.END_SILENCE_S, LOUD, False))._over(3.0)


def test_in_a_quiet_room_a_short_request_right_after_baxy_still_ends_after_its_silence() -> None:
    # «Baxy, sí»: the word ends 0.7 s after the trigger
    assert _called(QUIET, (0.7, LOUD, True), (voice.END_SILENCE_S, QUIET, False))._over(3.0)


def test_the_end_of_baxy_after_the_trigger_is_not_the_request() -> None:
    # voice only in the first WORD_TAIL_S: no request began, so it waits NO_COMMAND_S for one
    assert not _heard("wake", (voice.WORD_TAIL_S, LOUD), (2.0, QUIET))._over(0.0)
    assert _heard("wake", (voice.WORD_TAIL_S, LOUD), (voice.NO_COMMAND_S - voice.WORD_TAIL_S, QUIET))._over(0.0)


def _with_low(heard: Voice, *spans: tuple[float, float]) -> Voice:
    """The marks of the low threshold (SPEECH_FIRST_P): those of speech, and the voice heard only there."""
    heard._soft = heard._speech.copy()
    for at, seconds in spans:
        heard._soft[int(at * RATE):int((at + seconds) * RATE)] = True
    return heard


def _said(heard: Voice, end: float, words: bool) -> Voice:
    """Whether the recognizer heard words in what was said up to ``end``, where the voice that went on from «Baxy» past
    the call's tail ended (Voice._said_in_hold)."""
    heard._heard_at = (end, words)
    return heard


def test_t1c_the_hold_of_baxy_that_goes_on_past_the_old_tail_is_not_the_request() -> None:
    # T1-c: Silero holds «Baxy» 0.5 s past the trigger, run on from it; a fixed 0.4 s took the last 0.15 s for the
    # request and closed it 1.0 s later, before the words said after the pause (3 of 78 real calls): the recognizer
    # heard nothing in it
    hold = (0.5, LOUD, True), (voice.END_SILENCE_S + 0.2, QUIET, False)
    assert not _said(_called(QUIET, *hold), 3.5, False)._over(3.0)
    assert _said(_called(QUIET, *hold), 3.5, False)._voice_end(3.0) is None
    # and the request said after the pause is heard whole
    said = _said(_called(QUIET, *hold, (0.8, LOUD, True), (voice.END_SILENCE_S, QUIET, False)), 3.5, False)
    assert said._voice_end(3.0) == pytest.approx(3.0 + 0.5 + voice.END_SILENCE_S + 0.2 + 0.8)


def test_t1c_the_hold_of_baxy_in_pieces_is_not_the_request() -> None:
    # real calls: nothing at the trigger, pieces of the hold 0.2-0.3 s and 0.5 s after it, one block of silence between
    # (and the request said seconds later): the last piece, past the first 0.4 s, is not the request that closes it
    pieces = (0.2, QUIET, False), (0.2, LOUD, True), (0.1, QUIET, False), (0.1, LOUD, True)
    heard = _said(_called(QUIET, *pieces, (voice.END_SILENCE_S + 0.3, QUIET, False)), 3.6, False)
    assert heard._voice_end(3.0) is None and not heard._over(3.0)
    # two blocks of silence end the hold: what comes after is the request
    apart = _called(QUIET, (0.2, LOUD, True), (0.2, QUIET, False), (0.2, LOUD, True), (voice.END_SILENCE_S, QUIET, False))
    assert apart._voice_end(3.0) == pytest.approx(3.0 + 0.6)


def test_t1c_a_short_reply_after_a_pause_right_behind_the_hold_is_the_request() -> None:
    # the hold ends 0.2 s after the trigger and «sí» comes 0.5 s after it, whatever the time since: not the call
    reply = _called(QUIET, (0.2, LOUD, True), (0.3, QUIET, False), (0.2, LOUD, True), (voice.END_SILENCE_S, QUIET, False))
    assert reply._voice_end(3.0) == pytest.approx(3.0 + 0.7)
    assert reply._over(3.0)


def test_t1c_voice_that_goes_on_past_the_hold_is_the_request() -> None:
    # no pause: «Baxy» and the request in one breath; what is past CALL_RUN_S is the request, as before
    assert _called(QUIET, (1.2, LOUD, True), (voice.END_SILENCE_S, QUIET, False))._over(3.0)
    assert not _called(QUIET, (1.2, LOUD, True), (voice.END_SILENCE_S - 0.2, QUIET, False))._over(3.0)


def test_t1c2_a_reply_said_right_behind_baxy_is_the_request_unless_the_recognizer_heard_nothing_in_it() -> None:
    # T1C1S: «esa» said 0.16 s after the trigger, with no silence between it and the hold of «Baxy»: t1c took it all for
    # the hold (up to CALL_RUN_S) and lost a reply the fixed tail heard. Its voice past WORD_TAIL_S is the request, as
    # with the fixed tail, while the recognizer has not said otherwise and when it heard words in it
    glued = (0.6, LOUD, True), (voice.END_SILENCE_S, QUIET, False)
    assert _called(QUIET, *glued)._voice_end(3.0) == pytest.approx(3.6)
    assert _called(QUIET, *glued)._over(3.0)
    assert not _called(QUIET, (0.6, LOUD, True), (voice.END_SILENCE_S - 0.1, QUIET, False))._over(3.0)
    assert _said(_called(QUIET, *glued), 3.6, True)._over(3.0)
    # nothing heard in it: the hold of «Baxy», and the wait for the request goes on
    assert not _said(_called(QUIET, *glued), 3.6, False)._over(3.0)


def test_t1c2_what_was_said_up_to_the_end_of_that_voice_is_decoded_once() -> None:
    heard = _called(QUIET, (0.6, LOUD, True), (voice.TURN_AT_S - 0.1, QUIET, False))
    assert heard._voice_end(3.0) == pytest.approx(3.6)  # until it is heard, the request, as with the fixed tail
    assert heard._said_in_hold(3.0) is None  # not yet TURN_AT_S into the silence after it
    heard = _called(QUIET, (0.6, LOUD, True), (voice.TURN_AT_S, QUIET, False))
    audio, offset, then = heard._said_in_hold(3.0)
    assert offset == pytest.approx(voice.BEFORE_S)
    assert len(audio) == int((voice.BEFORE_S + 0.6 + voice.TURN_AT_S) * RATE)
    assert heard._said_in_hold(3.0) is None  # asked once
    assert heard._voice_end(3.0) == pytest.approx(3.6)  # the request meanwhile, as with the fixed tail
    then(voice.Heard("Esa."))
    assert heard._heard_at == (pytest.approx(3.6), True)
    assert heard._voice_end(3.0) == pytest.approx(3.6)
    for nothing in ("", "Baxi."):  # a call left in the transcript is not a word of the request
        quiet = _called(QUIET, (0.6, LOUD, True), (voice.TURN_AT_S, QUIET, False))
        quiet._said_in_hold(3.0)[2](voice.Heard(nothing))
        assert quiet._heard_at == (pytest.approx(3.6), False)
        assert quiet._voice_end(3.0) is None
    # no voice past the call's tail, or the request went on past the hold: nothing to ask
    assert _called(QUIET, (0.3, LOUD, True), (0.5, QUIET, False))._said_in_hold(3.0) is None
    assert _called(QUIET, (1.2, LOUD, True), (0.5, QUIET, False))._said_in_hold(3.0) is None


def test_t1c3_soft_voice_in_the_wait_does_not_make_the_hold_of_baxy_the_request_again() -> None:
    # the blind reader of t1c2 (S3): the hold of «Baxy» past WORD_TAIL_S (a block at the voice's level, one softer) with
    # nothing heard in it, and then voice far off that Silero hears as speech under SPEAKER_FLOOR (a TV in another room):
    # the speaker's level falls with it, the softer block becomes voice and the end of the hold moves (3.5 → 3.6). t1c2
    # compared that end exactly, took the hold for the request again and closed it before the words came, as the base
    soft, far = 0.012, 0.0035
    hold = (0.5, LOUD, True), (0.1, soft, True), (0.3, QUIET, False)
    assert _said(_called(QUIET, *hold, (0.2, far, True)), 3.5, False)._voice_end(3.0) is None
    heard = _said(_called(QUIET, *hold, (2.5, far, True)), 3.5, False)
    assert heard._voice_end(3.0) is None and not heard._over(3.0)
    assert heard._said_in_hold(3.0) is None  # what was said up to there was decoded whole: not asked again
    # the request said over it is heard whole
    said = _said(_called(QUIET, *hold, (2.5, far, True), (0.8, LOUD, True), (0.5, far, True)), 3.5, False)
    assert said._voice_end(3.0) == pytest.approx(3.0 + 0.9 + 2.5 + 0.8) and not said._over(3.0)


def _call(listening: Voice, *pieces: tuple[float, float], trigger_after: int) -> None:
    """As _say, the call opened as a firing opens it (Voice._open_call), with nothing reset between calls."""
    listening._on_wake = None
    for index, (seconds, level) in enumerate(pieces):
        for _ in range(round(seconds * RATE / BLOCK)):
            job = listening._feed(numpy.full(BLOCK, level, numpy.float32))
            if job is not None:
                audio, wake_at, then = job
                then(listening._transcribe(audio, wake_at))
        if index == trigger_after:
            listening._open_call(listening._total / RATE, None)


@pytest.mark.parametrize("early", [None, []])
@pytest.mark.parametrize("second", ["glued", "one breath"])
def test_t1c4_what_the_last_call_heard_in_the_hold_of_baxy_does_not_stand_for_the_next(second: str,
                                                                                     early: list | None) -> None:
    # the blind reader of t1c3 (B1): a call whose hold of «Baxy» past WORD_TAIL_S had no words in it, and nothing after
    # (a false wake, or the person said nothing): it ends empty, BAXY does not speak and nothing is reset. t1c3 kept
    # «no words in the hold» for the next call too: «Baxi, esa» glued to the call and «Baxi, gracias» in one breath
    # were cut as its hold and lost
    listening, told = _ear(_Said((1.5, " Ba"), (1.7, "xi")), early)
    _call(listening, (2.5, QUIET), (0.5, LOUD), (0.6, LOUD), (voice.NO_COMMAND_S + 0.5, QUIET), trigger_after=1)
    assert listening._start is None and listening._heard_at[1] is False
    assert not [m for m in told if m.get("type") == "voice.transcript"]
    if second == "glued":
        listening._recognizer = _Said((1.5, " Ba"), (1.7, "xi"), (2.2, " E"), (2.35, "sa"), (2.5, "."))
        pieces, want = ((0.5, LOUD), (0.6, LOUD)), "Esa."
    else:
        listening._recognizer = _Said((1.5, " Ba"), (1.7, "xi"), (1.9, ","), (2.0, " gra"), (2.15, "cias"), (2.3, "."))
        pieces, want = ((0.5, LOUD), (0.3, LOUD)), "gracias."
    _call(listening, (2.5, QUIET), *pieces, (3.0, QUIET), trigger_after=1)
    assert [m["text"] for m in told if m.get("type") == "voice.transcript"] == [want]


@pytest.mark.parametrize("sound_s", [0.7, 1.0, 2.0])
def test_t1c5_the_last_call_s_early_transcript_is_not_the_next_call_s(sound_s: float) -> None:
    # the blind reader of t1c4 (C1, already in the release): palanca 2 on, «Baxi, gracias» in one breath, then a call
    # with only a loud sound past the hold of «Baxy» (a cough, a knock: no words), BAXY silent between them. The second
    # call's early transcript had no words, so the first one's was kept (_early_heard): its request ended on it and
    # «gracias.» was told again, nothing decoded
    early: list = []
    said = _Said((1.5, " Ba"), (1.7, "xi"), (1.9, ","), (2.0, " gra"), (2.15, "cias"), (2.3, "."))
    listening, told = _ear(said, early)
    _call(listening, (2.5, QUIET), (0.5, LOUD), (0.3, LOUD), (3.0, QUIET), trigger_after=1)
    assert [m["text"] for m in told if m.get("type") == "voice.transcript"] == ["gracias."]
    listening._recognizer = _Said((1.5, " Ba"), (1.7, "xi"))
    _call(listening, (2.5, QUIET), (0.5, LOUD), (sound_s, LOUD), (6.0, QUIET), trigger_after=1)
    assert listening._start is None
    assert [m["text"] for m in told if m.get("type") == "voice.transcript"] == ["gracias."]


NEAR = 0.02  # over SPEAKER_FLOOR and no more than SPEAKER_DB under the voice of «Baxy»; heard only at the low threshold


def test_t1c2_a_steady_soft_sound_after_baxy_does_not_begin_a_request() -> None:
    # the blind reader of t1c: music or a TV under the call kept the request open to MAX_S, and it was transcribed
    heard = _with_low(_called(QUIET, (0.3, LOUD, True), (0.7, QUIET, False), (voice.NO_COMMAND_S - 1.0, NEAR, False)),
                      (4.0, 12.0))
    assert heard._voice_end(3.0) is None
    assert heard._over(3.0)  # NO_COMMAND_S after the trigger, as with nothing after the call


def test_t1c2_a_cough_after_baxy_does_not_begin_a_request() -> None:
    # 0.3 s of a cough or a knock 1.2 s after the call: t1c closed a request on it 2.5 s after the trigger
    pieces = (0.3, LOUD, True), (0.9, QUIET, False), (0.3, NEAR, False)
    assert not _with_low(_called(QUIET, *pieces, (1.0, QUIET, False)), (4.2, 0.3))._over(3.0)
    heard = _with_low(_called(QUIET, *pieces, (voice.NO_COMMAND_S - 1.5, QUIET, False)), (4.2, 0.3))
    assert heard._voice_end(3.0) is None and heard._over(3.0)


def test_t1c2_a_long_soft_hold_of_baxy_does_not_end_the_wait_for_the_request() -> None:
    # Silero holds «Baxy» softly to 1.0 s after the trigger and the request comes at 2.5 s: t1c closed at 2.0 s, lost
    hold = (0.3, LOUD, True), (0.7, NEAR, False)
    assert not _with_low(_called(QUIET, *hold, (1.0, QUIET, False)), (3.0, 1.0))._over(3.0)
    heard = _with_low(_called(QUIET, *hold, (1.5, QUIET, False), (0.8, LOUD, True), (voice.END_SILENCE_S, QUIET, False)),
                      (3.0, 1.0))
    assert heard._voice_end(3.0) == pytest.approx(3.0 + 3.3)
    assert heard._over(3.0)


def test_t1c_a_blip_at_the_first_word_threshold_does_not_begin_it() -> None:
    soft = 0.02
    pieces = [(0.2, LOUD, True), (0.8, QUIET, False), (0.1, soft, False), (voice.END_SILENCE_S + 0.5, QUIET, False)]
    heard = _with_low(_called(QUIET, *pieces), (3.0 + 1.0, 0.1))
    assert heard._voice_end(3.0) is None
    assert not heard._over(3.0)


def test_t1c_in_a_loud_room_the_first_word_threshold_is_not_used() -> None:
    soft = 0.02
    heard = _called(LOUD, (0.7, LOUD, True), (0.8, QUIET, False), (0.4, soft, False), (1.5, QUIET, False))
    _with_low(heard, (3.0 + 1.5, 0.4))
    assert heard._voice_end(3.0) is None


def test_a_direct_request_waits_longer_for_its_first_word() -> None:
    assert not _heard("direct", (voice.NO_COMMAND_S + 0.5, QUIET))._over(0.0)
    assert _heard("direct", (voice.DIRECT_WAIT_S, QUIET))._over(0.0)


def test_a_request_that_never_goes_quiet_ends_at_its_cap_and_a_release_ends_it_at_once() -> None:
    assert _heard("wake", (voice.MAX_S, LOUD))._over(0.0)
    held = _heard("direct", (0.5, LOUD))
    assert not held._over(0.0)
    held._released = True
    assert held._over(0.0)


class _Recognizer:
    def __init__(self, tokens: list[str], timestamps: list[float]) -> None:
        self.result = SimpleNamespace(text="".join(tokens), tokens=tokens, timestamps=timestamps,
                                      ys_log_probs=[0.0] * len(tokens))

    def create_stream(self) -> SimpleNamespace:
        return SimpleNamespace(accept_waveform=lambda rate, audio: None, result=self.result)

    def decode_stream(self, stream: SimpleNamespace) -> None:
        pass


def test_the_call_and_what_came_before_it_are_cut_by_time() -> None:
    listening = object.__new__(Voice)
    listening._hotwords = ""
    # «Hola. Baxi, abre Steam.» with the trigger at 2.0 s: «Baxi» began 0.6 s before it
    listening._recognizer = _Recognizer([" Hola", ".", " Ba", "xi", ",", " abre", " Ste", "am", "."],
                                        [0.3, 0.6, 1.4, 1.6, 1.8, 2.1, 2.4, 2.5, 2.7])
    assert listening._transcribe(numpy.full(BLOCK * 30, 0.1, numpy.float32), 2.0).text == "abre Steam."
    # a word that began within CALL_LEAD_S of the trigger is the request's
    listening._recognizer = _Recognizer([" Ba", "xi", " abre"], [1.2, 1.4, 2.0 - voice.CALL_LEAD_S])
    assert listening._transcribe(numpy.full(BLOCK * 30, 0.1, numpy.float32), 2.0).text == "abre"


def test_near_silence_is_never_transcribed() -> None:
    listening = object.__new__(Voice)
    listening._hotwords, listening._recognizer = "", None  # it would fail if it were asked
    assert listening._transcribe(numpy.full(RATE, 0.005, numpy.float32), None).text == ""


@pytest.mark.parametrize("voiced_blocks", range(1, 61))
def test_the_silence_is_counted_exactly_whatever_the_request_s_length(voiced_blocks: int) -> None:
    # in direct mode 48 of 120 lengths waited one block more: 2.4 - 1.5 is 0.8999… in floating point
    silent_blocks = round(voice.END_SILENCE_S * RATE / BLOCK)
    heard = _heard("direct", (voiced_blocks * BLOCK / RATE, LOUD), (silent_blocks * BLOCK / RATE, QUIET))
    heard._audio = numpy.concatenate([numpy.full(voiced_blocks * BLOCK, LOUD, numpy.float32),
                                   numpy.full(silent_blocks * BLOCK, QUIET, numpy.float32)])
    heard._speech = numpy.ones(len(heard._audio), bool)
    heard._total = len(heard._audio)
    assert heard._over(0.0)


@pytest.mark.parametrize("mode", ["wake", "direct"])
def test_speech_far_under_the_speaker_does_not_keep_the_request_open(mode: str) -> None:
    # a TV or people talking behind: speech to Silero, loud to VOICE_RMS, but more than SPEAKER_DB under the speaker
    near = 0.2
    behind = near * 10 ** (-(voice.SPEAKER_DB + 3) / 20)
    assert behind >= voice.VOICE_RMS
    assert _heard(mode, (1.5, near), (voice.END_SILENCE_S, behind))._over(0.0)
    assert not _heard(mode, (1.5, near), (voice.END_SILENCE_S, near * 10 ** (-(voice.SPEAKER_DB - 3) / 20)))._over(0.0)


@pytest.mark.parametrize("mode", ["wake", "direct"])
def test_a_soft_speaker_under_voice_rms_is_heard_to_the_end(mode: str) -> None:
    soft = voice.VOICE_RMS / 2
    assert not _heard(mode, (1.5, soft), (voice.END_SILENCE_S - 0.1, QUIET))._over(0.0)
    assert _heard(mode, (1.5, soft), (voice.END_SILENCE_S, QUIET))._over(0.0)


def test_a_request_with_no_voice_after_the_call_is_not_transcribed() -> None:
    # «Baxy» alone (a false wake in noise): only the end of the word after the trigger, then the room
    heard = _heard("wake", (voice.WORD_TAIL_S, LOUD), (voice.NO_COMMAND_S, QUIET))
    heard._start, heard._early_at = 0.0, None
    heard._event = lambda name: None
    audio, _, _ = heard._finish(0.0)
    assert len(audio) == 0
    spoken = _heard("wake", (1.5, LOUD), (voice.END_SILENCE_S, QUIET))
    spoken._start, spoken._early_at = 0.0, None
    spoken._event = lambda name: None
    assert len(spoken._finish(0.0)[0]) == len(spoken._audio)


class _Said:
    """Ultra on the request window (it opens BEFORE_S before a trigger at 2.0 s into it): the (seconds, token) said up to
    where the audio it is given ends, each token as sure as ``sure`` says (1.0 when it does not name it)."""

    def __init__(self, *said: tuple[float, str], sure: dict[str, float] | None = None, probabilities: bool = True) -> None:
        self._said = said
        self._sure = sure or {}
        self._probabilities = probabilities  # False: Ultra gave none (Heard.words is empty)

    def create_stream(self) -> SimpleNamespace:
        stream = SimpleNamespace(result=None)
        stream.accept_waveform = lambda rate, audio: setattr(stream, "seconds", len(audio) / rate)
        return stream

    def decode_stream(self, stream: SimpleNamespace) -> None:
        said = [(at, token) for at, token in self._said if at < stream.seconds]
        stream.result = SimpleNamespace(text="".join(t for _, t in said), tokens=[t for _, t in said],
                                        timestamps=[at for at, _ in said],
                                        ys_log_probs=[math.log(self._sure.get(t, 1.0)) for _, t in said]
                                        if self._probabilities else [])


class _Still:
    """A detector or Silero that is only asked: the trigger is set by hand, and every block is speech (levels decide).
    As Silero, it keeps whether each block allowed its state to be reset (``settled``)."""

    def __init__(self) -> None:
        self.settled: list[bool] = []

    def accept(self, block: numpy.ndarray) -> list:
        return []

    def reset(self) -> None:
        pass

    def scores(self) -> list:
        return []

    def marks(self, block: numpy.ndarray, settle: bool = False) -> numpy.ndarray:
        self.settled.append(settle)
        self.first = numpy.ones(len(block), bool)  # Vad.first: the same at SPEECH_FIRST_P
        return self.first


def _ear(said: _Said, early: list | None = None) -> tuple[Voice, list[dict]]:
    """A voice in wake mode; with ``early``, palanca 2 on as the product runs it, its early transcripts kept there."""
    listening = object.__new__(Voice)
    listening._mode, listening._heard, listening._wake_log = "wake", 0, None
    listening._on_early = None if early is None else lambda seq, text: early.append(text)
    listening._early_s, listening._early_seq = EARLY_SILENCE_S, 0
    listening._detector = listening._vad = _Still()
    listening._wake_peak, listening._hotwords, listening._recognizer = voice.WAKE_TARGET, "", said
    listening._blocks = queue.Queue()
    listening.speech = SimpleNamespace(speaking=False)
    told: list[dict] = []
    listening._write = told.append
    listening._reset()
    return listening, told


def _say(listening: Voice, told: list[dict], *pieces: tuple[float, float], trigger_after: int) -> list[float]:
    """Each (seconds, level) heard block by block, every job run as Voice._listen runs it; the trigger is set when the
    piece numbered ``trigger_after`` has been heard. When (seconds heard) each transcript was told."""
    told_at: list[float] = []
    for index, (seconds, level) in enumerate(pieces):
        for _ in range(round(seconds * RATE / BLOCK)):
            job = listening._feed(numpy.full(BLOCK, level, numpy.float32))
            if job is not None:
                audio, wake_at, then = job
                before = len(told)
                then(listening._transcribe(audio, wake_at))
                if any(m.get("type") == "voice.transcript" for m in told[before:]):
                    told_at.append(listening._total / RATE)
        if index == trigger_after:
            listening._start = listening._total / RATE
    return told_at


@pytest.mark.parametrize("early", [None, []])
def test_a_short_request_said_in_one_breath_after_baxy_is_heard(early: list | None) -> None:
    # VOZ1: «Baxi, gracias» with no pause (DEP6, 2026-11-09): the causal detector fires as the word ends, so all of
    # «gracias» falls in the first WORD_TAIL_S after the trigger and the request was closed with nothing transcribed.
    # The trigger is at 3.0 s, so the request window opens at 1.0 s: «Baxi» 0.5-1.0 s before it, «gracias» right after.
    listening, told = _ear(_Said((1.5, " Ba"), (1.7, "xi"), (1.9, ","), (2.0, " gra"), (2.15, "cias"), (2.3, ".")),
                           early)
    told_at = _say(listening, told, (2.5, QUIET), (0.5, LOUD), (0.3, LOUD), (3.0, QUIET), trigger_after=1)
    assert [m["text"] for m in told if m.get("type") == "voice.transcript"] == ["gracias."]
    # told after the long silence (words only in the call's tail may be the end of «Baxy» misheard), before NO_COMMAND_S
    assert voice.END_SLOW_S <= told_at[0] - 3.3 <= voice.END_SLOW_S + 0.2 < voice.NO_COMMAND_S
    if early is not None:  # the mind could decide on it early, as on any request
        assert early == ["gracias."]


def test_baxy_alone_still_waits_for_the_request_after_a_pause() -> None:
    # the end of «Baxi» heard after the trigger, a pause, then the request: the pause does not end it, and the call is
    # never the request
    listening, told = _ear(_Said((1.5, " Ba"), (1.7, "xi"), (3.2, " abre"), (3.5, " Ste"), (3.7, "am"), (3.9, ".")))
    _say(listening, told, (2.5, QUIET), (0.5, LOUD), (0.2, LOUD), (1.0, QUIET), (0.8, LOUD), (2.0, QUIET), trigger_after=1)
    assert [m["text"] for m in told if m.get("type") == "voice.transcript"] == ["abre Steam."]


def test_the_end_of_baxy_misheard_as_a_word_does_not_end_the_request_before_its_words() -> None:
    # VOZ1, the owner's real calls with a pause after «Baxi»: Ultra heard its last syllable as a word that began at the
    # trigger («see.», «seat.»); with the usual 0.8-0.9 s the request ended on it and the words said after the pause
    # (0.5-1.9 s) were lost, or came as a second request after a second «Baxi».
    said = _Said((1.5, " Ba"), (1.7, "ck"), (2.0, " see"), (2.1, "."), (3.6, " abre"), (3.9, " Ste"), (4.1, "am"),
                 (4.3, "."))
    listening, told = _ear(said)
    _say(listening, told, (2.5, QUIET), (0.5, LOUD), (0.1, LOUD), (1.4, QUIET), (0.8, LOUD), (2.5, QUIET),
         trigger_after=1)
    heard = [m["text"] for m in told if m.get("type") == "voice.transcript"]
    assert len(heard) == 1 and heard[0].endswith("abre Steam.")


@pytest.mark.parametrize("probabilities", [True, False])
def test_a_word_in_the_call_s_tail_the_ear_is_unsure_of_is_the_end_of_baxy(probabilities: bool) -> None:
    # VOZ1: on the owner's real calls the misheard last syllable of «Baxi» was unsure (0.33-0.50), a request said in one
    # breath sure (0.54 and over, 36 decoded in two voices): an unsure word alone in the tail is no request, and after a
    # pause of more than END_SLOW_S the words said then are the request, as before; a word Ultra gave no probability
    # for is not known to be sure
    said = _Said((1.5, " Ba"), (1.7, "ck"), (2.0, " see"), (2.1, "."), (4.9, " abre"), (5.2, " Ste"), (5.4, "am"),
                 (5.6, "."), sure={" see": voice.UNSURE_P - 0.1 if probabilities else 1.0}, probabilities=probabilities)
    listening, told = _ear(said)
    _say(listening, told, (2.5, QUIET), (0.5, LOUD), (0.1, LOUD), (2.7, QUIET), (0.8, LOUD), (2.5, QUIET),
         trigger_after=1)
    assert [m["text"] for m in told if m.get("type") == "voice.transcript"] == ["see. abre Steam."]


def test_silero_is_reset_only_while_no_request_is_open() -> None:
    # VOZ1: a reset in a 0.7 s pause inside a request heard the owner's soft words after it too late, and the request was
    # cut; Pipecat resets once the user is quiet, its turn over
    listening, told = _ear(_Said((1.5, " Ba"), (1.7, "xi"), (2.1, " abre"), (2.4, " Ste"), (2.6, "am"), (2.8, ".")))
    _say(listening, told, (2.5, QUIET), (0.5, LOUD), (1.0, LOUD), (3.0, QUIET), trigger_after=1)
    settled = listening._vad.settled
    request = range(30, 30 + 10 + round((voice.END_SILENCE_S + 0.1) * RATE / BLOCK) - 1)  # trigger to close
    assert all(settled[:30]) and not any(settled[i] for i in request) and settled[-1]
    assert [m["text"] for m in told if m.get("type") == "voice.transcript"] == ["abre Steam."]


@pytest.mark.parametrize(("heard", "asked"), [
    ("Baxi.", ""), ("Paksi.", ""), ("Baxy, Baxi", ""), ("Baxi, abre la calculadora.", "abre la calculadora."),
    ("Maxi, prepárate para mañana.", "prepárate para mañana."), ("¿Baxi? sube el volumen", "sube el volumen"),
    ("abre el taxi de la app", "abre el taxi de la app"), ("Pásame la sal", "Pásame la sal"),
    ("Hola, ¿qué hora es?", "Hola, ¿qué hora es?")])
def test_the_call_is_never_part_of_the_request(heard: str, asked: str) -> None:
    assert voice.without_call(heard) == asked


@pytest.mark.parametrize(("tokens", "timestamps", "asked"), [
    # DIAX4: «Baxi sí» in one breath, written glued to the call («Baxisi.») and wholly before the cut: the reply stays
    ([" Bax", "is", "i", "."], [1.3, 1.45, 1.6, 1.7], "si."),
    ([" Bak", "s", "isi", ",", " bor", "rala", "."], [1.3, 1.4, 1.5, 1.7, 1.8, 1.9, 2.1], "si, borrala."),
    # the call alone, however it was written, is still nothing; the call with a request after it, the request
    ([" Bax", "is", "."], [1.3, 1.45, 1.6], ""),
    ([" Ba", "xi", ",", " abre", " Ste", "am", "."], [1.4, 1.6, 1.8, 2.1, 2.4, 2.5, 2.7], "abre Steam."),
    # a word before the call that does not begin with its sound is never taken back
    ([" Hola", ".", " Bag", "si", "."], [0.3, 0.6, 1.4, 1.6, 1.7], ""),
])
def test_a_reply_glued_to_the_call_is_not_cut_with_it(tokens: list[str], timestamps: list[float], asked: str) -> None:
    listening = object.__new__(Voice)
    listening._hotwords = ""
    listening._recognizer = _Recognizer(tokens, timestamps)
    heard = listening._transcribe(numpy.full(BLOCK * 30, 0.1, numpy.float32), 2.0)
    assert heard.text == asked
    assert [word for word, _ in heard.words] == asked.split()  # how sure each word is still travels with it


def test_a_glued_reply_is_as_sure_as_the_word_it_was_written_in() -> None:
    listening = object.__new__(Voice)
    listening._hotwords = ""
    listening._recognizer = _Recognizer([" Bax", "is", "i", "."], [1.3, 1.45, 1.6, 1.7])
    listening._recognizer.result.ys_log_probs = [0.0, math.log(0.2), 0.0, 0.0]
    assert listening._transcribe(numpy.full(BLOCK * 30, 0.1, numpy.float32), 2.0).unsure() == [("si.", pytest.approx(0.2))]


def test_words_left_hanging_keep_their_long_wait_when_the_end_of_voice_moves_back_a_block() -> None:
    # OID1 (real use, 2026-11-18: a message dictated by voice was cut right after «para»): the early transcript was
    # decoded at one end of voice, and a block later the speaker's level had moved, so the same end was read a block
    # (100 ms) earlier; it was no longer «the same end», the hanging words were not looked at, and the request closed
    # after END_SILENCE_S in the middle of the sentence. The early transcript still holds all the voice up to that end.
    def heard(silence_s: float) -> Voice:
        listening = _heard("direct", (1.5, LOUD), (silence_s, QUIET))
        listening._early_at, listening._early_heard = 1.6, voice.Heard("anota en la lista comprar pilas para")
        return listening

    assert not heard(voice.END_SLOW_S - 0.2)._over(0.0)
    assert heard(voice.END_SLOW_S)._over(0.0)


def test_an_early_transcript_of_voice_that_came_before_the_last_end_sets_no_wait() -> None:
    # the person went on after it: its words do not end the request (early.py takes it back)
    listening = _heard("direct", (1.5, LOUD), (voice.END_SILENCE_S, QUIET))
    listening._early_at, listening._early_heard = 1.0, voice.Heard("abre la carpeta de")
    assert listening._over(0.0)


def test_a_pause_as_long_as_the_old_silence_does_not_end_a_request() -> None:
    # OID1 (real use, 2026-11-17, audio of the session replayed through this path): a request with a second order after
    # a pause of 0.9 s inside it closed at the pause, and the person called again to say the rest
    assert not _heard("direct", (1.5, LOUD), (0.9, QUIET))._over(0.0)
    assert _heard("direct", (1.5, LOUD), (voice.END_SILENCE_S, QUIET))._over(0.0)


@pytest.mark.parametrize("p, unsure", [(voice.UNSURE_P - 0.2, True), (0.9, False)])
def test_the_app_is_told_whether_the_ear_was_unsure_of_the_request_it_hears(p: float, unsure: bool) -> None:
    # VIS3 (real session, 17-11: a conversation was titled with its first words, a call to BAXY misheard and unsure): the
    # App names a conversation by its first words, and it is told what the mind is told, how sure the ear was of them
    listening, told = _ear(_Said((1.5, " Ba"), (1.7, "xi"), (3.2, " abre"), (3.5, " la"), (3.7, " nota"), (3.9, "."),
                                 sure={" abre": p}))
    _say(listening, told, (2.5, QUIET), (0.5, LOUD), (0.2, LOUD), (1.0, QUIET), (0.8, LOUD), (2.0, QUIET), trigger_after=1)
    heard = [m for m in told if m.get("type") == "voice.transcript"]
    assert [(m["text"], m.get("unsure")) for m in heard] == [("abre la nota.", unsure)]
