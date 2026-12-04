"""BAXY's spoken voice: Supertonic 3 (sherpa-onnx, CPU) with BAXY's own voice, resident and played on its own thread.

The voice (chosen by the owner by ear, 2026-10-17) is a blend of three of Supertonic's male styles built by
scripts/voice/make_baxy_voice.py into BAXY_RENEW_TTS_DIR, beside the model and baxy-voice.json, the rest of the recipe:
flow-matching steps, speed, a fixed seed (the same sentence always sounds the same) and «shift», a fraction of a
semitone that makes the voice a little smaller (pitch and formants together: the engine speaks that much slower and the take is resampled that much shorter, so the tempo stays). The text is first turned into
what is said (speech_text.py: numbers, dates, English names); every sentence is brought to the same loudness, since the
engine's level varies with the sentence. Each answer, foreseen take and notice is said in the language its own text is
in, Spanish or English (language_id.py: the model answers in the person's language, whatever the interface's), carried
by its text (speech_text.Utterance) to the normalization and Supertonic's tag; a text too short to settle it («Listo.»,
«Done.») is said in the language the App tagged (voice.speak's «lang», or the turn's: the interface's).

An answer sounds sentence by sentence: the first plays as soon as it is synthesized and the next is synthesized while
it sounds; a loaded voice starts synthesizing an answer the moment it is given, while what is ahead of it still sounds.
An answer is even seen as the model writes it (foresee, al máximo 9.4), or as soon as it is in when it came whole (the
decision whose doubt is read, al máximo V2): its first sentence is synthesized then and kept, and the answer given later
uses that take; a call written after it drops the take; nothing sounds before the App
publishes the answer.
The turn's notice (said when a turn has been silent for 2.5 s) is the phrase the model wrote for the call the turn runs
(turn.notice; al máximo 9.2a: it was «Un momento.», fixed in the code; feria 2026-10-27: one phrase written at warm-up
for every turn). It is synthesized as soon as the voice has it, and the mind answers the App once its audio is kept
(set_notice), so it is said from that audio only: a notice never takes the one synthesis an answer
needs (owner, 2026-10-20: an answer waited 3.6 s behind a notice synthesized like any sentence). It is dropped if an
answer was given after it and before it began to sound: said then, it came right before the answer and held it back
(owner, 2026-10-20: the notice cut in on what BAXY was about to say; answers waited up to 4.8 s behind it). An answer
given before it that is still being synthesized does not drop it: the notice sounds from its audio while that synthesis
runs (al máximo 9.2b), and never once an answer has begun to sound. The first sound of each
utterance is told (on_spoken), and whether it was the notice, so the App knows when the answer is heard. Opening the output takes 0.38 s on the PC (its USB interface, under MME, DirectSound and WASAPI alike), so it
opens when a turn starts, while the model thinks (prepare), and closes after HOLD_S without sound, so the voice still
follows the default output.
"""
from __future__ import annotations

import itertools
import json
import os
import queue
import re
import sys
import threading
import time
from collections.abc import Generator, Iterator
from concurrent.futures import Future, ThreadPoolExecutor, wait
from contextlib import contextmanager
from dataclasses import dataclass
from fractions import Fraction
from pathlib import Path
from typing import Callable

import numpy as np

from . import language_id
from .memory import commit_available_mb
from .resample import resample_poly
from .speech_text import NUMBER_WORDS, Utterance, lang_of, language, spoken, unmarked

MAX_CHARS = 8192
BLOCK_S = 0.03      # playback block: a cancel stops the sound within one block
TAIL_S = 0.55       # BAXY counts as speaking this long after the last block (Definitivo's measured tail grace)
HOLD_S = 20.0       # an open output with nothing to say closes after this long
CLOSE_S = 2.0       # close() waits this long for the speech thread to close its output (a sentence being synthesized)
THREADS = 2         # sherpa-onnx CPU threads: first sentence 1.08 s with 2, 1.11 s with 4, 1.59 s with 8 (PC, 2026-10-17)
LOUDNESS = 0.11     # every sentence's RMS (about -19 dBFS) over its voice only, its peaks kept under PEAK
PEAK = 0.95
FADE_S = 0.015      # no click at a sentence's trimmed edges
# Supertonic leaves 0.35-0.67 s of near silence before and after each take: the pause BAXY played between sentences was
# 1.0-1.2 s, not its 0.2 s (measured 2026-10-20). Each take is cut to its voice (frames above -40 dB of its loudest,
# 30 ms before, 100 ms of decay after) and the pause is then BAXY's own: read Spanish pauses 391-482 ms on average
# (Schwab 2015); a question gets a little more.
SILENCE_DB = -40.0
LEAD_S, TAIL_S_KEPT = 0.03, 0.10
GAP_S, GAP_QUESTION_S = 0.35, 0.45
# The first take may end at the first clause (clause_cut), so the voice starts on it while the model still writes the
# sentence; 80 of 82 replies were one sentence, and the first sound waited for the whole reply (H7 on the notebook,
# 2026-10-24: −0.46 s in 35 of 82 replies simulated on real turns; spoken A/B, 2026-10-25: the first answer 378 ms
# sooner on average, sooner in 7 of 10 orders; behind a switch until then, now the behaviour). The trimmed edges
# already leave 0.13 s of near silence at the joint (TAIL_S_KEPT + LEAD_S): GAP_CLAUSE_S makes it 0.23 s, under half
# of the pause between sentences (0.48 s), a comma's and not a full stop's. At least CLAUSE_MIN_CHARS (about 10 syllables, 1.5 s of voice: the rest of the sentence is synthesized while it
# sounds, and _speed no longer slows it as a short phrase) and CLAUSE_MIN_WORDS on each side (three words or fewer are
# Supertonic's weak spot, issue #30).
GAP_CLAUSE_S = 0.10
CLAUSE_MIN_CHARS, CLAUSE_MIN_WORDS = 25, 4
# The mouth follows the voice (owner, 2026-10-21: the avatar's speaking animation ended while BAXY still spoke): each
# take's loudness every LIP_STEP_S, from LIP_FLOOR_DB (closed) to LIP_TOP_DB (open), goes to the view with the wall
# clock time its first sample sounds, so the view moves the mouth with what is heard and not with the state.
LIP_STEP_S = 0.04
LIP_FLOOR_DB, LIP_TOP_DB = -45.0, -12.0
_SENTENCE_END = re.compile(r"(?<=[.!?…])\s+")
_VOWELS = re.compile(r"[aeiouáéíóúü]+", re.IGNORECASE)
_MODEL_FILES = ("duration_predictor.int8.onnx", "text_encoder.int8.onnx", "vector_estimator.int8.onnx",
                "vocoder.int8.onnx", "tts.json", "unicode_indexer.bin", "voice.bin", "baxy-voice.json")
# Uso real 2026-11-02: with about 1 GB left to commit on the PC, loading the voice died inside the engine («bad
# allocation», 0xC0000409: the C runtime's abort, a fail-fast no handler of the process catches) and the mind with it.
# A model is loaded only with the memory it needs left to commit. Measured on the notebook (2026-11-02, the peak commit
# of a process over its own before): the voice and its first synthesis +258 MB, the recognizer (voice.py) and a first
# decode +814 MB; half as much again is left for what other processes commit meanwhile (the model server starting).
VOICE_COMMIT_MB = 400
EAR_COMMIT_MB = 1200
# Encargo 10 (punto 6): a load that found too little memory to commit is retried on the next use, so a passing low
# point does not turn the voice or the ear off for the whole session; after this many tries without room it gives up.
NATIVE_LOAD_RETRIES = 3
# One native load at a time, so each one's check sees what the one before it took (both start with the mind).
_NATIVE_LOAD = threading.Lock()


class NotEnoughMemory(MemoryError):
    """Uso 95: a native load that did not fit, with its figures (what was left to commit, what it needs) for the App."""

    def __init__(self, what: str, left_mb: int, need_mb: int) -> None:
        super().__init__(f"{what} not loaded: {left_mb} MB of memory left to commit, {need_mb} MB needed")
        self.left_mb, self.need_mb = left_mb, need_mb


@contextmanager
def native_load(need_mb: int, what: str) -> Generator[None, None, None]:
    """A native model load, alone, and only with ``need_mb`` left to commit; otherwise NotEnoughMemory says how much
    was."""
    with _NATIVE_LOAD:
        left = commit_available_mb()
        if left is not None and left < need_mb:
            raise NotEnoughMemory(what, left, need_mb)
        try:
            yield
        except RuntimeError as error:
            # uso-116: what fills the memory while a model loads is another process's. The engine says it as std::bad_alloc's
            # what() on MSVC inside a RuntimeError, and a load that failed on it is a lack of memory like the check's.
            if "bad allocation" not in str(error) and "bad_alloc" not in str(error):
                raise
            raise NotEnoughMemory(what, commit_available_mb() or 0, need_mb) from error


def _speed(text: str) -> float:
    """Supertonic predicts one length per call, so a short sentence came out rushed (7.9 syllables/s) and a long one
    slow (5.3); natural Spanish speeds up with the phrase's length (Schwab 2015): the recipe's speed is scaled by it."""
    syllables = len(_VOWELS.findall(text))
    return 0.94 if syllables <= 8 else 1.0 if syllables <= 20 else 1.06


def clause_cut(sentence: str, lang: str = "es") -> int | None:
    """Where a first take that ends at a clause ends: just after the first «,» «;» or «:»
    followed by a space that closes CLAUSE_MIN_CHARS characters and CLAUSE_MIN_WORDS words, outside quotes and
    brackets and not after a number («1,5» has no space; «1, 2, 3» and «uno, dos o tres» are lists); a dash is
    already «, » in what is said (spoken). None when what
    follows that mark has fewer than CLAUSE_MIN_WORDS words: a later mark would leave fewer still. It looks only at the
    text up to the mark and counts the words after it, so a sentence still being written that has a cut has the
    whole sentence's (foresee). lang: the take's, whose number words are a list («one, two» in English only)."""
    depth, quoted = 0, False
    for at, char in enumerate(sentence):
        if char in "«“(":
            depth += 1
        elif char in "»”)":
            depth = max(0, depth - 1)
        elif char == '"':
            quoted = not quoted
        elif char in ",;:" and sentence[at + 1:at + 2].isspace() and not depth and not quoted:
            words = sentence[:at + 1].split()
            if at + 1 < CLAUSE_MIN_CHARS or len(words) < CLAUSE_MIN_WORDS:
                continue
            last = words[-1].strip(",;:¿?¡!«»“”\"()").lower()
            if last[-1:].isdigit() or last in NUMBER_WORDS[lang]:
                continue
            return at + 1 if len(sentence[at + 1:].split()) >= CLAUSE_MIN_WORDS else None
    return None


def _gap(take: str) -> float:
    """The pause after a take: a question's is a little longer, a clause's shorter."""
    end = take.rstrip()[-1:]
    if end == "?":
        return GAP_QUESTION_S
    return GAP_CLAUSE_S if end in ",;:" else GAP_S


def _trim(audio: np.ndarray, rate: int) -> np.ndarray:
    """The take cut to its voice: from 30 ms before the first 10 ms frame above -40 dB of its loudest to 100 ms after
    the last one."""
    hop = max(1, rate // 100)
    frames = audio[: audio.size // hop * hop].reshape(-1, hop)
    if not frames.size:
        return audio
    level = np.sqrt((frames ** 2).mean(axis=1))
    loud = np.flatnonzero(level >= level.max() * 10 ** (SILENCE_DB / 20))
    if not loud.size:
        return audio
    start = max(0, loud[0] * hop - int(rate * LEAD_S))
    end = min(audio.size, (loud[-1] + 1) * hop + int(rate * TAIL_S_KEPT))
    return audio[start:end]


def default_follower(sd, kind: str = "output") -> int | None:
    """The MME sound mapper (WAVE_MAPPER, which PortAudio lists first among MME outputs, and among MME inputs for the
    microphone), or PortAudio's default. PortAudio's own default is the device that was Windows' default when it
    started, for the microphone too (on the PC: «Micrófono (3- USB PnP Audio Dev», not the mapper, 2026-10-23)."""
    for api in sd.query_hostapis():
        if api["name"] == "MME":
            found = [index for index in api["devices"] if sd.query_devices(index)[f"max_{kind}_channels"] > 0]
            return found[0] if found else None
    return None


class _Sentences:
    """An answer's audio, sentence by sentence (Speech._sentences), and its first sentence's synthesis."""

    def __init__(self, first: Future, audio: Iterator[np.ndarray], takes: list[str] | None = None) -> None:
        self.first = first
        self._audio = audio
        self.takes = takes or []  # the text of each take, in order: what sounded of a cut answer (Speech._play)

    def __iter__(self) -> "_Sentences":
        return self

    def __next__(self) -> np.ndarray:
        return next(self._audio)


@dataclass
class _Notice:
    """A notice asked for: said only while no answer was given after it nor began to sound since it was asked."""
    generation: int
    answers: int
    sounded: int
    audio: np.ndarray
    queued: float
    said: bool = False


class Speech:
    """speak() and cancel() only post to the speech thread, which owns the voice and the audio output."""

    def __init__(self, on_state: Callable[[bool], None], on_spoken: Callable[[float, float, bool], None],
                 on_lip: Callable[[dict], None] = lambda _lip: None,
                 on_cut: Callable[[str, int], None] = lambda _said, _generation: None) -> None:
        self._on_state = on_state            # speaking started (True) or ended (False)
        # An answer cut by cancel() while it sounded: the takes that had sounded to their end, joined (VOZ_INTERRUMPIR
        # A: what was not said is not taken as said), and the generation the answer was said in: the cancel that cut it
        # is the one that made the next (Voice._cut tells only its own)
        self._on_cut = on_cut
        self._on_spoken = on_spoken          # (queued at, first sound at, a notice), perf_counter seconds (the trace's clock)
        self._on_lip = on_lip                # a take's loudness and when it sounds, or when the sound was cut
        # (generation, text or None to open the output, queued at, a notice, its audio when its synthesis already
        # started), or None to end the speech thread (close)
        self._queue: queue.Queue[tuple[int, str | None, float, _Notice | None, Iterator[np.ndarray] | None] | None] = \
            queue.Queue(maxsize=16)
        # speak() (the reader) and prepare() (the request loop) share the queue; a notice's synthesis keeps its audio
        # under it too
        self._posting = threading.RLock()
        self._generation = 0                 # cancel() moves it on; older utterances are dropped
        self._answers = 0                    # answers given so far: a notice with an answer after it is not said
        self._sounded = 0                    # answers that began to sound: a notice is not said after its answer
        self._answer_sounding = False        # an answer sounds now: a notice asked meanwhile is refused
        self._early: _Notice | None = None   # the last notice asked: said while an answer's first sentence is synthesized
        # Al máximo 9.4: first sentences synthesized while the model still wrote their answer (foresee), by the text
        # synthesized, with the generation they were asked in; an answer whose first sentence is one of them uses it.
        # By (language, take): the same words are another take in another language.
        self._foreseen: dict[tuple[str, str], tuple[int, Future]] = {}
        # The language the App last tagged (voice.speak, speak_in): a text too short to settle its own is said in it.
        self._lang = "es"
        self._notice_text = ""               # the turn's notice phrase (set_notice), said only as a notice
        self._notice_audio: np.ndarray | None = None  # its audio, synthesized once, with no pause after it
        self._ready = threading.Event()
        self.failure = ""
        # Encargo 10 (punto 6): why the voice is not loaded yet when it is not a failure (too little memory to commit at
        # load time); cleared once it loads, turned into a failure once the retries run out. The App's status says it.
        self.deferred = ""
        self._load_tries = 0
        self.speaking = False
        self._tts = None
        self._voice: dict = {}
        self._shift = Fraction(1)            # baxy-voice.json's «shift» as a resampling ratio
        self.rate = 44100
        self._synthesis = ThreadPoolExecutor(1, thread_name_prefix="speech-synthesis")
        self._stream = None                  # the output, open from a turn's start until HOLD_S without sound
        self._stream_until = 0.0
        self._thread: threading.Thread | None = None
        # A voice whose files are not there fails now, not after the load: speak() never takes what will not sound.
        folder = Path(os.environ.get("BAXY_RENEW_TTS_DIR", ""))
        missing = [name for name in _MODEL_FILES if not (folder / name).is_file()]
        if missing:
            self.failure = repr(FileNotFoundError(f"BAXY_RENEW_TTS_DIR has no {', '.join(missing)}"))
            sys.stderr.write(f"baxy_mind_renew_speech: {self.failure}\n")
            sys.stderr.flush()
            self._ready.set()
            return
        self._thread = threading.Thread(target=self._run, name="speech", daemon=True)
        self._thread.start()

    def idle(self) -> bool:
        """Nothing sounds and nothing waits to be said (VOZ_INTERRUMPIR B: the window opens after the last answer)."""
        return not self.speaking and self._queue.empty()

    @property
    def ready(self) -> bool:
        return self._ready.is_set() and not self.failure

    def speak(self, text: str, notice: bool = False) -> bool:
        """text: an Utterance tagged with the App's language (a plain str is Spanish); it is said in its own when it
        settles it (language_id)."""
        # FT/proveedores goal (E001): while the voice still loads (about 26 s after the catalog on the notebook) the
        # answer waits in the queue and sounds once it is loaded; it was dropped, and the first answer after BAXY
        # started was never heard. Only a voice that failed refuses it.
        self._lang = lang_of(text)
        text = self._said(str(text or ""))
        if not text or self.failure:
            return False
        with self._posting:
            # A refused answer leaves nothing behind: not counted (it would drop a notice) and not synthesized.
            if self._queue.full():
                return False
            if notice:
                # Only the mind's phrase, from its audio: ready at once and nothing to synthesize, it never holds the
                # synthesis an answer given now needs. With no audio yet (the voice still loads) it is not said, nor
                # while an answer sounds (it would follow it).
                if (text != self._notice_text or text.lang != lang_of(self._notice_text) or self._notice_audio is None
                        or self._answer_sounding):
                    return False
                self._early = _Notice(self._generation, self._answers, self._sounded, self._notice_audio,
                                      time.perf_counter())
                self._queue.put_nowait((self._generation, text, self._early.queued, self._early, None))
                return True
            self._answers += 1
            audio = None
            if self.ready:
                try:
                    audio = self._sentences(text)
                except Exception:  # noqa: BLE001 - the speech thread synthesizes it then, and says what failed
                    audio = None
            self._queue.put_nowait((self._generation, text, time.perf_counter(), None, audio))
        return True

    def speak_in(self, lang: object) -> None:
        """The language the turn's answer will be said in (turn.decide's or turn.notice's «lang»), told before it is
        written: what is foreseen and the turn's notice are made in it, from a session's first turn (until then only
        voice.speak told it, and the first English answer lost its foreseen take and its notice)."""
        self._lang = language(lang)

    def _said(self, text: str) -> Utterance:
        """text as said: without the marks the model writes (speech_text.unmarked: the screen draws them, VIVO2 F16), its
        spaces folded, cut at MAX_CHARS, in its own language or the App's (language_id.said_in)."""
        text = " ".join(unmarked(text).split())[:MAX_CHARS]
        return Utterance(text, language_id.said_in(text, self._lang) if text else self._lang)

    def foresee(self, text: str | None, done: bool) -> bool:
        """An answer as the model writes it (al máximo 9.4): once its first sentence is closed (or the answer is done),
        its first take (that sentence, or its first clause once that one is closed) is synthesized now, the same take
        _sentences would make, and kept; nothing sounds until the App publishes the answer and asks for it (speak).
        None: the model went on to call a tool, and what was foreseen is dropped. True once there is nothing more to
        look at."""
        if text is None:
            with self._posting:
                for _generation, future in self._foreseen.values():
                    future.cancel()  # not synthesized if it had not started: it never holds an answer's synthesis
                self._foreseen.clear()
            return True
        raw = text
        text = self._said(raw)  # the language of what is written so far
        if not self.ready:
            return True
        if not text:
            return done
        # A sentence is closed by the space after its stop, which the text so far may end with.
        pieces = _SENTENCE_END.split(spoken(text) + (" " if raw[-1:].isspace() else ""))
        units = [piece for piece in pieces if piece.strip()]
        if not units:
            return done
        if not done and len(pieces) < 2:
            # the first sentence is not closed yet; its first clause may be, and it is the take the whole sentence will
            # start with
            cut = clause_cut(units[0], text.lang)
            if cut is None:
                return False
            first = units[0][:cut]
        elif not done and len(units[0].split()) <= 3:
            # a reply that starts with a word or two is one take with the sentence after them: wait for that one
            # to close too (with BAXY_RENEW_TTS_JOIN_ALL, for the reply's end)
            if len(pieces) < 3 or os.environ.get("BAXY_RENEW_TTS_JOIN_ALL", "").strip() == "1":
                return False
            first = f"{units[0]} {units[1]}"
        else:
            first = self._takes(units, text)[0]
        first = Utterance(first, text.lang)
        with self._posting:
            if (first.lang, first) not in self._foreseen:
                generation = self._generation
                future = self._synthesis.submit(
                    lambda: self._synthesize(first) if generation == self._generation else np.zeros(0, np.float32))
                self._foreseen[(first.lang, first)] = (generation, future)
                while len(self._foreseen) > 4:
                    self._foreseen.pop(next(iter(self._foreseen)))
        return True

    def set_notice(self, text: str) -> Future | None:
        """The turn's notice phrase (turn.notice), synthesized now: the synthesis, done once its audio is kept. Empty,
        or with the voice not loaded, no notice is said (None). It is made in its own language (_said)."""
        text = self._said(str(text or ""))
        with self._posting:
            self._notice_text, self._notice_audio = text, None
            if text and self.ready:
                return self._synthesize_notice(text)
        return None

    def _synthesize_notice(self, text: str) -> Future:
        """Called under _posting. Kept only while it is still the mind's phrase, before the synthesis is done."""
        def keep() -> None:
            audio = self._synthesize(text, False)
            with self._posting:
                if self._notice_text == text and lang_of(self._notice_text) == text.lang:
                    self._notice_audio = audio

        def failed(done) -> None:
            if done.exception() is not None:
                sys.stderr.write(f"baxy_mind_renew_speech: notice: {done.exception()!r}\n")
                sys.stderr.flush()

        synthesis = self._synthesis.submit(keep)
        synthesis.add_done_callback(failed)
        return synthesis

    def prepare(self) -> None:
        """A turn started: open the output now, so its answer does not wait for the device."""
        if self.ready:
            with self._posting:
                if not self._queue.full():
                    self._queue.put_nowait((self._generation, None, time.perf_counter(), None, None))

    @property
    def generation(self) -> int:
        """What is said from now on is said in it; every cancel() moves it on."""
        return self._generation

    def cancel(self) -> int:
        """The generation this cancel made: the answer it cuts was said in the one before it."""
        self._generation += 1
        return self._generation

    def close(self) -> None:
        """The speech thread closes its own output: closed from here it was aborted in the middle of a write."""
        self.cancel()
        if self._thread is None:
            return
        try:
            with self._posting:
                self._queue.put(None, timeout=CLOSE_S)
        except queue.Full:
            return
        self._thread.join(CLOSE_S)

    # --- the speech thread ----------------------------------------------------------------------------------------

    def _run(self) -> None:
        while True:
            try:
                self._start()
                self.deferred = ""
                break
            except MemoryError as error:
                # Encargo 10 (punto 6): a low-memory moment does not turn the voice off for the session. It is deferred
                # and retried on the next use (the next queued answer, or a close), up to NATIVE_LOAD_RETRIES; only then
                # is it a failure. «ready» stays false meanwhile (no _ready.set), so the App's status says it is pending.
                self._load_tries += 1
                self.deferred = repr(error)
                sys.stderr.write(f"baxy_mind_renew_speech: deferred ({self._load_tries}): {self.deferred}\n")
                sys.stderr.flush()
                if self._load_tries >= NATIVE_LOAD_RETRIES:
                    self.failure = self.deferred
                    break
                if self._queue.get() is None:  # a use, or a close; nothing sounds until the voice loads
                    self._ready.set()
                    return
            except Exception as error:  # noqa: BLE001 - without a voice BAXY still answers on screen
                self.failure = repr(error)
                sys.stderr.write(f"baxy_mind_renew_speech: {self.failure}\n")
                sys.stderr.flush()
                break
        self._ready.set()
        while not self.failure:
            try:
                item = self._queue.get(timeout=1.0)
            except queue.Empty:
                if self._stream is not None and time.monotonic() > self._stream_until:
                    self._close_stream()
                continue
            if item is None:
                self._close_stream()
                return
            generation, text, queued, notice, audio = item
            try:
                if text is None:
                    self._open_stream()
                elif notice is not None:
                    self._say_notice(notice)
                elif generation == self._generation:
                    sentences = audio if audio is not None else self._sentences(text)
                    self._await_first(sentences, generation)
                    self._play(sentences, generation, queued)
            except Exception as error:  # noqa: BLE001 - one failed phrase never ends the voice
                self._close_stream()
                sys.stderr.write(f"baxy_mind_renew_speech: {error!r}\n")
                sys.stderr.flush()

    def _say_notice(self, notice: _Notice, answer: Future | None = None) -> None:
        """Said unless an answer was given or began to sound since it was asked; answer: the first take of the answer
        it is said in front of (_await_first), whose readiness ends the notice's tail."""
        with self._posting:
            due = (not notice.said and notice.generation == self._generation and notice.answers == self._answers
                   and notice.sounded == self._sounded)
            notice.said = True
        if due:
            self._play(iter([notice.audio]), notice.generation, notice.queued, True, answer)

    def _await_first(self, sentences: Iterator[np.ndarray], generation: int) -> None:
        """While an answer's first sentence is synthesized, a notice asked meanwhile sounds (from its own audio)."""
        first = getattr(sentences, "first", None)
        while first is not None and not first.done() and generation == self._generation:
            notice = self._early
            if notice is not None and not notice.said:
                self._say_notice(notice, first)
            else:
                wait([first], timeout=0.02)

    def _open_stream(self):
        import sounddevice as sd

        if self._stream is None:
            # "low" latency: 91 ms against 183 ms on the notebook. PortAudio's default output is the device that was
            # Windows' default when it started (2026-10-17: the owner changed the default and heard nothing); the MME
            # sound mapper sends each stream to the default of the moment.
            self._stream = sd.OutputStream(samplerate=self.rate, channels=1, dtype="float32", latency="low",
                                           device=default_follower(sd))
            self._stream.start()
        self._stream_until = time.monotonic() + HOLD_S
        return self._stream

    def _close_stream(self) -> None:
        stream, self._stream = self._stream, None
        if stream is not None:
            try:
                stream.abort()
                stream.close()
            except Exception:  # noqa: BLE001 - a device already gone has nothing to close
                pass

    def _start(self) -> None:
        import sherpa_onnx

        folder = Path(os.environ.get("BAXY_RENEW_TTS_DIR", ""))
        self._voice = json.loads((folder / "baxy-voice.json").read_text(encoding="utf-8"))
        with native_load(VOICE_COMMIT_MB, "voice"):
            self._tts = sherpa_onnx.OfflineTts(sherpa_onnx.OfflineTtsConfig(model=sherpa_onnx.OfflineTtsModelConfig(
                supertonic=sherpa_onnx.OfflineTtsSupertonicModelConfig(
                    duration_predictor=str(folder / "duration_predictor.int8.onnx"),
                    text_encoder=str(folder / "text_encoder.int8.onnx"),
                    vector_estimator=str(folder / "vector_estimator.int8.onnx"),
                    vocoder=str(folder / "vocoder.int8.onnx"), tts_json=str(folder / "tts.json"),
                    unicode_indexer=str(folder / "unicode_indexer.bin"), voice_style=str(folder / "voice.bin")),
                num_threads=THREADS, provider="cpu")))
            self.rate = int(self._tts.sample_rate)
            self._shift = Fraction(2 ** (float(self._voice.get("shift", 0)) / 12)).limit_denominator(100)
            # Loads the voice now, so the first answer does not wait for it, nor for the language model.
            self._synthesize("Hola.", pause=False)
            language_id.load()

    def _sentences(self, text: str) -> _Sentences:
        """Each sentence's audio in order: the first is already being synthesized (while the output opens), and each
        next one is synthesized while the previous one sounds. text: an Utterance; each take keeps its language."""
        lang = lang_of(text)
        sentences = [Utterance(take, lang) for take in self._takes(self._units(text), text)]
        generation = self._generation

        def synthesize(sentence: str) -> np.ndarray:
            # What was cancelled before its turn to be synthesized is not: it held the one synthesis thread, and the
            # next turn's answer waited 2.8-5.7 s behind sentences nobody would hear (owner talking over BAXY,
            # 2026-10-20).
            return self._synthesize(sentence) if generation == self._generation else np.zeros(0, np.float32)

        with self._posting:
            foreseen = self._foreseen.pop((lang, sentences[0]), None)
        if foreseen is not None and foreseen[0] == generation:
            first = foreseen[1]
        else:
            first = self._synthesis.submit(synthesize, sentences[0])

        def audio() -> Iterator[np.ndarray]:
            pending = first
            for following in sentences[1:]:
                ready = pending.result()
                if generation != self._generation:
                    return
                pending = self._synthesis.submit(synthesize, following)
                yield ready
            yield pending.result()

        return _Sentences(first, audio(), [str(sentence) for sentence in sentences])

    @staticmethod
    def _units(text: str) -> list[str]:
        """The sentences of what is said, in the text's language (spoken)."""
        return [sentence for sentence in _SENTENCE_END.split(spoken(text)) if sentence.strip()]

    @staticmethod
    def _takes(sentences: list[str], text: str) -> list[str]:
        """What is synthesized, one take each. A reply that starts with a word or two («Listo.», «Hecho.») says them
        in one call with the sentence after them: the very short utterance is Supertonic's weak spot (issue #30). Any
        other first sentence is synthesized alone, so it sounds sooner: joining every reply of up to 120 characters
        (84 % of them) cost 1 595 ms to the first audio against 989 ms for the first sentence alone (p50 of 16
        two-sentence replies, 10 steps, PC CPU, renew al máximo 9.3, 2026-10-22). The short opener was joined with the
        whole reply, so a reply of three or four sentences waited for all of them: its first take 3 059 ms against
        1 686 ms with only the next sentence (p50 of 8 such replies, voice D, 6 steps, PC CPU, 2026-10-23); the
        sentences after the second are takes of their own, with BAXY's pause, as in any other reply.
        BAXY_RENEW_TTS_JOIN_ALL=1 joins the whole reply again. Any other first sentence is two takes when it has a
        clause to end at (clause_cut): that clause, and the rest of the sentence after GAP_CLAUSE_S; the words and
        their marks are the same, only the space at the cut is the pause."""
        if len(sentences) > 1 and len(sentences[0].split()) <= 3:
            if os.environ.get("BAXY_RENEW_TTS_JOIN_ALL", "").strip() == "1":
                return [spoken(text)]
            return [f"{sentences[0]} {sentences[1]}", *sentences[2:]]
        if sentences:
            cut = clause_cut(sentences[0], lang_of(text))
            if cut is not None:
                return [sentences[0][:cut], sentences[0][cut:].lstrip(), *sentences[1:]]
        return sentences

    def _synthesize(self, text: str, pause: bool = True) -> np.ndarray:
        import sherpa_onnx

        assert self._tts is not None
        config = sherpa_onnx.GenerationConfig()
        config.sid = 0
        config.num_steps = int(self._voice.get("steps", 8))
        config.speed = float(self._voice.get("speed", 1.0)) * _speed(text) / float(self._shift)
        # The whole map, never config.extra[key] = ...: pybind11 hands Python a copy of it and the keys were lost, so
        # BAXY spoke with Supertonic's default «en» tag and a new random seed every time (found 2026-10-20). The tag is
        # the take's own language (an Utterance's: «es» or «en», two of Supertonic 3's 31); a plain str, the recipe's.
        lang = getattr(text, "lang", None) or str(self._voice.get("lang", "es"))
        config.extra = {"lang": lang, "seed": str(self._voice.get("seed", 7))}
        audio = np.asarray(self._tts.generate(text, config).samples, dtype=np.float32)
        audio = _trim(shifted(audio, self._shift), self.rate).copy()
        rms = float(np.sqrt(np.mean(audio ** 2))) if audio.size else 0.0
        if rms > 0:
            audio *= min(LOUDNESS / rms, PEAK / float(np.max(np.abs(audio))))
        fade = min(int(self.rate * FADE_S), audio.size // 2)
        if fade:
            audio[:fade] *= np.linspace(0, 1, fade, dtype=np.float32)
            audio[-fade:] *= np.linspace(1, 0, fade, dtype=np.float32)
        if not pause:
            return audio
        gap = np.zeros(int(self.rate * _gap(text)), dtype=np.float32)
        return np.concatenate([audio, gap])

    def _play(self, sentences: Iterator[np.ndarray], generation: int, queued: float, notice: bool = False,
              answer: Future | None = None) -> None:
        """answer: the first take of the answer this notice is said in front of (_await_first), when there is one."""
        stream = self._open_stream()
        audio = next(sentences, None)  # none when it was cancelled before its first sentence was synthesized
        if audio is None or generation != self._generation:
            return
        block = int(self.rate * BLOCK_S)
        if not notice:
            with self._posting:
                self._sounded += 1
                self._answer_sounding = True
        self.speaking = True
        self._on_state(True)
        heard_until = 0.0  # wall clock (s) when what was written so far ends sounding
        takes = [] if notice else list(getattr(sentences, "takes", []))
        ends: list[float] = []  # wall clock (s) when each take begun ends sounding
        try:
            # The first block sounds once the device's output latency has passed.
            self._on_spoken(queued, time.perf_counter() + stream.latency, notice)
            for audio in itertools.chain([audio], sentences):
                # A take written right after the last one sounds right after it; one that waited for its synthesis
                # (the output ran dry) sounds once the device's latency has passed.
                starts = max(time.time() + stream.latency, heard_until)
                heard_until = starts + len(audio) / self.rate
                ends.append(heard_until)
                self._on_lip({"t0": round(starts * 1000), "step": round(LIP_STEP_S * 1000),
                              "env": lip_envelope(audio, self.rate)})
                for at in range(0, len(audio), block):
                    if generation != self._generation:
                        self._close_stream()  # what was written is dropped at once
                        cut = time.time()
                        self._on_lip({"stop": round(cut * 1000)})
                        if takes:
                            self._on_cut(" ".join(take for take, end in zip(takes, ends) if end <= cut), generation)
                        break
                    stream.write(audio[at:at + block].reshape(-1, 1))
                else:
                    continue
                break
            else:
                time.sleep(stream.latency)  # the blocks written are still in the device buffer
                self._stream_until = time.monotonic() + HOLD_S
            ends = time.monotonic() + TAIL_S
            # nb-f4-velocidad (2026-10-25): a notice said while its answer's first take was synthesized held that
            # answer for the whole tail, since the answer is no longer in the queue: in 117 of 522 e2e turns the answer
            # sounded right as the notice's tail ended, up to 0.64 s after its take was ready. Once the take is ready
            # the tail ends after BAXY's own pause between sentences (GAP_S, the device's latency counted in it), so
            # the notice and the answer are heard as two sentences of one reply.
            pause = time.monotonic() + max(0.0, GAP_S - stream.latency)
            while (time.monotonic() < ends and generation == self._generation and self._queue.empty()
                   and not (answer is not None and answer.done() and time.monotonic() >= pause)):
                time.sleep(0.05 if answer is None else 0.01)
        finally:
            self._answer_sounding = False
            self.speaking = False
            self._on_state(False)


def shifted(audio: np.ndarray, shift: Fraction) -> np.ndarray:
    """A take resampled by baxy-voice.json's «shift»: shorter by that much, so pitch and formants rise together."""
    return resample_poly(audio, shift.denominator, shift.numerator) if shift != 1 else audio


def lip_envelope(audio: np.ndarray, rate: int) -> list[float]:
    """How open the mouth is every LIP_STEP_S of a take, 0 (closed) to 1, from its loudness in dB."""
    step = max(1, int(rate * LIP_STEP_S))
    count = len(audio) // step + (1 if len(audio) % step else 0)
    if not count:
        return []
    padded = np.zeros(count * step, np.float32)
    padded[:len(audio)] = audio
    rms = np.sqrt(np.mean(padded.reshape(count, step) ** 2, axis=1))
    db = 20 * np.log10(rms + 1e-9)
    level = np.clip((db - LIP_FLOOR_DB) / (LIP_TOP_DB - LIP_FLOOR_DB), 0.0, 1.0)
    return [round(float(v), 2) for v in level]
