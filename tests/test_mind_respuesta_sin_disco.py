"""ANSW2: answering a card that waits for the person's «sí» (SIS3's closed question, LlmServer.ask_apart) does not write
the conversation's slot to disk and read it back. LIM159 (the App on the notebook, BAXY open, 0.7-1.4 GB of RAM free):
saving the ~1.3 GB slot took ~16 s and restoring it ~44 s, and the «no» was read at 39-51 s, past the card's 24 s. On the
mind's own server the question goes to a slot of its own (-np 2 -kvu), which is erased at once; slot 0, the conversation's,
gets nothing between the decision before and the one after, so the next decision reads only its new words."""
import http.server
import json
import math
import threading
import urllib.error
from pathlib import Path

import pytest

from baxy_mind import llm_server
from baxy_mind.llm_server import LlmServer

QUESTION = {"messages": [{"role": "system", "content": "You read one exchange."},
                         {"role": "user", "content": "The assistant asked: «¿Abro la página?»\nThe person answered: «no»"}],
            "max_tokens": 4, "grammar": 'root ::= "now" | "no"', "temperature": 0.0, "seed": 0}
DECISION = {"messages": [{"role": "system", "content": "BAXY"}, {"role": "user", "content": "Abre la página del Sol."}],
            "max_tokens": 64, "temperature": 0.0, "seed": 0}


class _Server:
    """A llama-server of ``total_slots`` slots that records every request: (path, id_slot, cache_prompt)."""

    def __init__(self, folder: Path, total_slots: int) -> None:
        self.folder = folder
        folder.mkdir(parents=True, exist_ok=True)
        self.asked: list[tuple[str, object, object]] = []
        fake = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def log_message(self, *args: object) -> None:
                pass

            def _answer(self, payload: dict) -> None:
                data = json.dumps(payload).encode()
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

            def do_GET(self) -> None:  # noqa: N802 - http.server's name
                fake.asked.append((self.path, None, None))
                self._answer({"total_slots": total_slots, "build_info": "b11609"})

            def do_POST(self) -> None:  # noqa: N802 - http.server's name
                body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
                fake.asked.append((self.path, body.get("id_slot"), body.get("cache_prompt")))
                if self.path.startswith("/slots/"):
                    if "action=save" in self.path:
                        (fake.folder / body["filename"]).write_bytes(b"the conversation")
                        return self._answer({"n_saved": 48000, "n_written": 1_300_000_000})
                    if "action=restore" in self.path:
                        return self._answer({"n_restored": 48000, "n_read": 1_300_000_000})
                    return self._answer({"n_erased": 120})
                content = "no" if body.get("grammar") else "Listo."
                self._answer({"choices": [{"index": 0, "message": {"role": "assistant", "content": content},
                                           "finish_reason": "stop"}]})

        self.httpd = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        threading.Thread(target=self.httpd.serve_forever, daemon=True).start()

    def posts(self) -> list[tuple[str, object, object]]:
        return [entry for entry in self.asked if entry[0] != "/props"]


def _own(monkeypatch: pytest.MonkeyPatch, tmp_path: Path, total_slots: int) -> tuple[LlmServer, _Server]:
    """The mind's own server (no BAXY_MIND_LLAMA_REMOTE), already up, with ``total_slots`` slots."""
    fake = _Server(tmp_path / "slots", total_slots)
    monkeypatch.delenv("BAXY_MIND_LLAMA_REMOTE", raising=False)
    monkeypatch.delenv("BAXY_MIND_SLOT", raising=False)
    server = LlmServer(str(tmp_path / "model.gguf"), "llama-server.exe")
    server.port = fake.httpd.server_address[1]
    server.slot_dir = fake.folder
    server._ready.set()
    return server, fake


def test_the_mind_s_own_server_has_a_slot_for_the_questions_apart() -> None:
    for backend in ("cuda", "cpu"):
        command = llm_server.slots(backend)
        assert command[command.index("-np") + 1] == "2" and "-kvu" in command, backend
    # Vulkan: what a second slot takes of an AMD card is not measured; one slot, and the question sets it aside.
    assert llm_server.slots("vulkan") == ["-np", "1"]
    # external_model's engine: its translator says one slot (/props) and nothing is asked apart there.
    assert llm_server.slots("cuda", apart=False) == ["-np", "1"]


def test_answering_a_card_neither_saves_nor_restores_the_conversation_s_slot(monkeypatch: pytest.MonkeyPatch,
                                                                            tmp_path: Path) -> None:
    server, fake = _own(monkeypatch, tmp_path, total_slots=2)
    server.chat(DECISION, timeout=10)
    reply = server.ask_apart(QUESTION, timeout=10)
    server.chat(DECISION, timeout=10)

    assert reply["choices"][0]["message"]["content"] == "no"
    # Nothing of slot 0 is set aside, and no file with the person's conversation is written.
    assert not [path for path, _, _ in fake.posts() if "action=save" in path or "action=restore" in path]
    assert not list(fake.folder.iterdir())
    # The question goes to slot 1, keeps no prompt, and slot 1 is erased right after it.
    assert fake.posts() == [("/v1/chat/completions", 0, True),
                            ("/v1/chat/completions", 1, False),
                            ("/slots/1?action=erase", None, None),
                            ("/v1/chat/completions", 0, True)]


def test_the_decision_after_the_answer_finds_slot_0_as_the_one_before_left_it(monkeypatch: pytest.MonkeyPatch,
                                                                              tmp_path: Path) -> None:
    server, fake = _own(monkeypatch, tmp_path, total_slots=2)
    server.chat(DECISION, timeout=10)
    before = len(fake.posts())
    server.ask_apart(QUESTION, timeout=10)
    between = fake.posts()[before:]
    # Nothing between the two decisions asks anything of slot 0: its cache, and the checkpoints at its end, stay.
    assert all(id_slot != 0 and not path.startswith("/slots/0") for path, id_slot, _ in between), between


def test_a_server_with_one_slot_still_sets_the_conversation_aside(monkeypatch: pytest.MonkeyPatch,
                                                                  tmp_path: Path) -> None:
    # llama-server takes a slot number modulo its slots: on a server of one, slot 1 would be the conversation's.
    server, fake = _own(monkeypatch, tmp_path, total_slots=1)
    server.ask_apart(QUESTION, timeout=10)
    assert [path for path, _, _ in fake.posts()] == ["/slots/0?action=save", "/v1/chat/completions",
                                                     "/slots/0?action=restore"]
    assert all(id_slot in (None, 0) for _, id_slot, _ in fake.posts())
    assert not list(fake.folder.iterdir())  # the file set aside is removed after it, as before


def test_an_erase_that_fails_leaves_the_answer_and_is_said(monkeypatch: pytest.MonkeyPatch, tmp_path: Path,
                                                           capsys: pytest.CaptureFixture[str]) -> None:
    # Revisión a ciegas (ANSW2, I-3): the erase is bounded (ERASE_SECONDS, within the request's budget), and its failure
    # neither loses the answer read nor is hidden.
    server, fake = _own(monkeypatch, tmp_path, total_slots=2)
    plain = server._post

    def post(path: str, body: dict, timeout: float) -> dict:
        if "action=erase" in path:
            assert timeout <= LlmServer.ERASE_SECONDS
            raise TimeoutError("timed out")
        return plain(path, body, timeout)

    monkeypatch.setattr(server, "_post", post)
    reply = server.ask_apart(QUESTION, timeout=60)
    assert reply["choices"][0]["message"]["content"] == "no"
    assert "was not erased: TimeoutError" in capsys.readouterr().err


def test_the_slots_are_read_again_from_each_server_started(monkeypatch: pytest.MonkeyPatch, tmp_path: Path) -> None:
    server, fake = _own(monkeypatch, tmp_path, total_slots=2)
    assert server._apart_slot()
    monkeypatch.setattr(llm_server, "_vision_args", lambda: (_ for _ in ()).throw(RuntimeError("stop here")))
    with pytest.raises(RuntimeError):
        server.start()
    assert server._apart_slots is None


def test_slots_not_read_set_the_conversation_aside_and_say_it(monkeypatch: pytest.MonkeyPatch, tmp_path: Path,
                                                              capsys: pytest.CaptureFixture[str]) -> None:
    # Revisión a ciegas (2.ª lectura, menor 7): /props that fails is the old way (never the conversation's slot), said.
    server, fake = _own(monkeypatch, tmp_path, total_slots=2)

    def no_props(path: str) -> object:
        raise OSError("refused")

    monkeypatch.setattr(server, "_get", no_props)
    server.ask_apart(QUESTION, timeout=10)
    assert [path for path, _, _ in fake.posts()] == ["/slots/0?action=save", "/v1/chat/completions",
                                                     "/slots/0?action=restore"]
    assert "/props not read (OSError)" in capsys.readouterr().err
    assert server._apart_slots is None  # asked again next time


# RVANSW2 B1: the second slot takes video memory no line of the card counted (a hybrid's recurrent state is per sequence:
# +50 MiB measured on the notebook's card, 4,514 → 4,564 MiB used). It is counted, and asked for only where it fits.

def test_the_second_slot_costs_one_sequence_s_recurrent_state_and_its_cells() -> None:
    state = llm_server.MEASURED_SHAPE.recurrent_values * 4 / 2**20
    assert round(state, 2) == 50.25
    assert llm_server.apart_mib() == math.ceil(state + llm_server.APART_CELLS * llm_server.CARD_CELL_MIB) == 62


@pytest.mark.parametrize(("free", "apart"), [(None, True), (6000, True), (4032 + 200 + 62, True), (4032 + 200 + 61, False)])
def test_the_second_slot_is_asked_for_only_where_it_fits_beside_the_rest(monkeypatch: pytest.MonkeyPatch, tmp_path: Path,
                                                                        free: int | None, apart: bool) -> None:
    from test_mind_vram_libre import COMPLETO, _given, _started

    monkeypatch.setenv("BAXY_RENEW_CTX_NEEDS", str(COMPLETO))
    server, command = _started(monkeypatch, tmp_path, free)
    assert _given(command, "-c") == "77824" and server.context == 77824  # the conversation's cells never change
    assert server.apart is apart
    if apart:
        assert command[command.index("-c") + 1] == "78336" and "--kv-unified-per-slot" in command
        assert command[command.index("-np") + 1] == "2" and "-kvu" in command
    else:  # one slot, as 1.5.9 starts: the question apart sets the conversation aside
        assert command[command.index("-np") + 1] == "1" and "-kvu" not in command
        assert "--kv-unified-per-slot" not in command


def test_vulkan_and_a_short_card_keep_one_slot(monkeypatch: pytest.MonkeyPatch, tmp_path: Path) -> None:
    from test_mind_vram_libre import COMPLETO, _started

    monkeypatch.setenv("BAXY_RENEW_CTX_NEEDS", str(COMPLETO))
    server, command = _started(monkeypatch, tmp_path, 6000, backend="vulkan")
    assert not server.apart and command[command.index("-np") + 1] == "1"
    # A card short of the profile (the App tells the person) or refused: nothing more is asked of it.
    server, _ = _started(monkeypatch, tmp_path / "otra", 6000)
    server.card_short = {"freeMb": 6000}
    assert not server._apart_fits((6000,), False)
    server.card_short, server.card_refused = None, True
    assert not server._apart_fits((6000,), False)


# RVANSW2 I1: with -kvu both slots share the pool. The question has APART_CELLS of its own (-c context + APART_CELLS, each
# slot capped at the context), and a server that still answers it with an error does not lose the person's words.

def test_the_question_s_cells_are_beside_the_conversation_s() -> None:
    assert llm_server.cells(77824) == ["-c", "77824"]
    assert llm_server.cells(77824, apart=True) == ["-c", str(77824 + llm_server.APART_CELLS), "--kv-unified-per-slot", "77824"]


def test_a_question_the_second_slot_cannot_take_is_asked_as_before(monkeypatch: pytest.MonkeyPatch, tmp_path: Path,
                                                                  capsys: pytest.CaptureFixture[str]) -> None:
    server, fake = _own(monkeypatch, tmp_path, total_slots=2)
    monkeypatch.setattr(LlmServer, "SERVER_ERROR_RETRIES", 0)
    plain = server._post

    def post(path: str, body: dict, timeout: float) -> dict:
        if path == "/v1/chat/completions" and body.get("id_slot") == 1:
            raise urllib.error.HTTPError(path, 500, "Context size has been exceeded.", {}, None)  # type: ignore[arg-type]
        return plain(path, body, timeout)

    monkeypatch.setattr(server, "_post", post)
    reply = server.ask_apart(QUESTION, timeout=10)
    assert reply["choices"][0]["message"]["content"] == "no"  # read, not lost
    assert [path for path, _, _ in fake.posts()] == ["/slots/1?action=erase", "/slots/0?action=save",
                                                     "/v1/chat/completions", "/slots/0?action=restore"]
    assert "answered 500: the question sets the conversation aside" in capsys.readouterr().err
    assert not list(fake.folder.iterdir())
