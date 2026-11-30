"""EXT1 C: what the translator sends to Claude keeps its prompt cache, and a notice after parallel calls is not refused.

Real session of 17-11-2026 (1.5.6, Claude Opus 5.5 by API, 357 calls, 37.94 USD): 82 calls wrote the whole prefix again
(37k to 103k tokens, 0.36 to 0.45 USD each, 85 % of the spend), 80 of them seconds after the call before, reading nothing.
44 were the progress notice (Mind.notice_of: tool_choice «none» and the low effort of a 24-token phrase, while the decisions
ask with tools and the turn's effort); the rest, first calls of a turn and side readings whose extra system text the
translator puts after the mind's. With the top-level automatic breakpoint alone the only cache entry is the request's end,
so whatever changes the messages' tier (tool_choice, effort: «Invalidation hierarchy» of the prompt-caching docs) leaves no
entry to read, and tools and system (~37k tokens, never changed) are written again. And 4 calls were refused with a 400:
each a notice after a decision that asked for two tools at once, sent with the running result of only one.

The cache here is a model of the documented rules, not the API: a prefix match by tiers (tools, system, messages; tool_choice
and effort key only the messages' tier), entries only where a request had a breakpoint, 20 positions of lookback, writes
counted in characters. No API is called.
"""
from __future__ import annotations

import hashlib
import json

import pytest

pytest.importorskip("anthropic")

from baxy_mind import external_model as traductor  # noqa: E402

LOOKBACK = 20
TOOLS = [{"type": "function", "function": {"name": f"tool.{n}", "description": "Hace algo concreto. " * 40,
                                           "parameters": {"type": "object", "properties": {"x": {"type": "string"}}}}}
         for n in range(30)]
SYSTEM = {"role": "system", "content": "Eres BAXY. " * 400}
NOTICE_ASK = "{\"status\": \"running\"}\n[Escribe sólo una frase de no más de 10 palabras...]"


class Cache:
    """Claude's prompt cache as the docs describe it, over the requests to_request builds."""

    def __init__(self) -> None:
        self.entries: set[str] = set()

    @staticmethod
    def _positions(request: dict) -> list[tuple[str, str, bool]]:
        """(tier, rendered block, breakpoint here) in render order: tools, system, messages."""
        out = [("tools", json.dumps(tool, sort_keys=True), "cache_control" in tool) for tool in request.get("tools", [])]
        out += [("system", block["text"], "cache_control" in block) for block in request.get("system", [])]
        for message in request["messages"]:
            blocks = message["content"] if isinstance(message["content"], list) else [{"text": message["content"]}]
            plain = [{k: v for k, v in block.items() if k != "cache_control"} for block in blocks]
            marked = any("cache_control" in block for block in blocks)
            out.append(("messages", message["role"] + json.dumps(plain, sort_keys=True, ensure_ascii=False), marked))
        return out

    def send(self, request: dict) -> int:
        """The characters this request writes to the cache."""
        positions = self._positions(request)
        settings = json.dumps([request.get("tool_choice"), (request.get("output_config") or {}).get("effort")])
        breakpoints = [i for i, (_, _, marked) in enumerate(positions) if marked]
        if request.get("cache_control"):
            breakpoints.append(len(positions) - 1)
        digest, keys = hashlib.sha256(), []
        for tier, text, _ in positions:
            digest.update(text.encode())
            keys.append(digest.hexdigest() + (settings if tier == "messages" else ""))
        written, read_to = 0, 0
        for point in sorted(set(breakpoints)):
            hit = next((p for p in range(point, max(point - LOOKBACK, -1), -1) if keys[p] in self.entries), None)
            if hit is not None:
                read_to = max(read_to, hit + 1)
            if keys[point] not in self.entries:
                written += sum(len(text) for _, text, _ in positions[read_to:point + 1])
                self.entries.add(keys[point])
            read_to = max(read_to, point + 1)
        return written


def _call(cid: str, name: str = "tool.1") -> dict:
    return {"id": cid, "type": "function", "function": {"name": name, "arguments": "{\"x\": \"a\"}"}}


def _turns() -> list[list[dict]]:
    """Two turns as the mind asks them: the decision, its notice while the call runs, the next decision with the result,
    the answer; the second turn also a side reading with its own system text after the conversation (routine_fill)."""
    said = [SYSTEM, {"role": "user", "content": "abre la carpeta de fotos"}]
    called = [*said, {"role": "assistant", "content": "", "tool_calls": [_call("c1")]}]
    done = [*called, {"role": "tool", "tool_call_id": "c1", "content": "{\"status\": \"completed\"}"}]
    answered = [*done, {"role": "assistant", "content": "Listo, la abrí."}, {"role": "user", "content": "y ahora la de música"}]
    called2 = [*answered, {"role": "assistant", "content": "", "tool_calls": [_call("c2")]}]
    done2 = [*called2, {"role": "tool", "tool_call_id": "c2", "content": "{\"status\": \"completed\"}"}]
    decide = {"tools": TOOLS, "max_tokens": 768, "parallel_tool_calls": True}
    notice = {"tools": TOOLS, "max_tokens": 24, "tool_choice": "none"}
    side = {"tools": TOOLS, "max_tokens": 400, "tool_choice": "none"}
    return [
        [{**decide, "messages": said},
         {**notice, "messages": [*called, {"role": "tool", "tool_call_id": "c1", "content": NOTICE_ASK}]},
         {**decide, "messages": done}],
        [{**decide, "messages": answered},
         {**notice, "messages": [*called2, {"role": "tool", "tool_call_id": "c2", "content": NOTICE_ASK}]},
         {**side, "messages": [*done2, {"role": "system", "content": "Lee la rutina y devuelve sus campos."},
                               {"role": "user", "content": "la rutina"}]},
         {**decide, "messages": done2}],
    ]


def _static(request: dict) -> int:
    return sum(len(json.dumps(tool, sort_keys=True)) for tool in request["tools"]) + len(SYSTEM["content"])


def test_tools_and_the_minds_system_are_written_once_whatever_a_request_changes_after_them():
    cache, static = Cache(), 0
    written: list[list[int]] = []
    for turn in _turns():
        row = []
        for body in turn:
            request = traductor.to_request(body, "medium", "claude-opus-5-5")
            static = _static(request)
            row.append(cache.send(request))
        written.append(row)
    # The first decision writes tools and system; nothing after it writes them again: the notice (tool_choice and effort of
    # its own) and the side reading (its system text after the mind's) write only what follows them.
    assert written[0][0] >= static
    later = [w for row in written for w in row][1:]
    assert all(w < static for w in later), (static, written)


def test_the_breakpoint_is_on_the_minds_system_not_on_a_side_readings_text():
    body = {"tools": TOOLS, "max_tokens": 400, "tool_choice": "none",
            "messages": [SYSTEM, {"role": "user", "content": "x"}, {"role": "system", "content": "Lee la rutina."},
                         {"role": "user", "content": "la rutina"}]}
    request = traductor.to_request(body, "medium", "claude-opus-5-5")
    marked = [block for block in request["system"] if "cache_control" in block]
    assert marked == [{"type": "text", "text": SYSTEM["content"], "cache_control": {"type": "ephemeral"}}]
    assert request["cache_control"] == {"type": "ephemeral"}   # the growing conversation keeps its automatic breakpoint


def test_a_notice_after_parallel_calls_answers_every_call():
    # The 4 refusals of 17-11 (400 invalid_request_error): the decision asked for two tools at once and the notice went with
    # the running result of only one; the API asks for a tool_result of each tool_use right after it.
    history = [SYSTEM, {"role": "user", "content": "cierra el navegador y abre la música"},
               {"role": "assistant", "content": "", "tool_calls": [_call("c1", "tool.1"), _call("c2", "tool.2")]},
               {"role": "tool", "tool_call_id": "c1", "content": NOTICE_ASK}]
    request = traductor.to_request({"tools": TOOLS, "max_tokens": 24, "tool_choice": "none", "messages": history},
                                   "medium", "claude-opus-5-5")
    calls = [b["id"] for b in request["messages"][-2]["content"] if b["type"] == "tool_use"]
    results = request["messages"][-1]["content"]
    assert calls == ["c1", "c2"]
    assert [b["tool_use_id"] for b in results] == ["c1", "c2"]
    assert all(b["type"] == "tool_result" for b in results)
    assert results[1]["content"] == [{"type": "text", "text": "{\"status\": \"pending\"}"}]
    assert results[0]["content"][0]["text"] == NOTICE_ASK   # the asked one keeps its words


def test_results_that_all_came_are_left_as_they_are():
    history = [SYSTEM, {"role": "user", "content": "dos cosas"},
               {"role": "assistant", "content": "", "tool_calls": [_call("c1"), _call("c2")]},
               {"role": "tool", "tool_call_id": "c2", "content": "b"}, {"role": "tool", "tool_call_id": "c1", "content": "a"}]
    request = traductor.to_request({"tools": TOOLS, "max_tokens": 768, "messages": history}, "medium", "claude-opus-5-5")
    assert [b["tool_use_id"] for b in request["messages"][-1]["content"]] == ["c2", "c1"]


def test_only_the_notices_own_step_is_said_pending():
    # RVT6 C2: «pending» is true of the call a notice leaves in the queue (the last step, some of its results in). A call
    # of an older step with no result, or one the person spoke after, may never have run: nothing is said for it here.
    older = [SYSTEM, {"role": "user", "content": "dos cosas"},
             {"role": "assistant", "content": "", "tool_calls": [_call("a1", "tool.1"), _call("a2", "tool.2")]},
             {"role": "tool", "tool_call_id": "a1", "content": "a"},
             {"role": "user", "content": "y ahora otra"},
             {"role": "assistant", "content": "", "tool_calls": [_call("c1", "tool.1"), _call("c2", "tool.2")]},
             {"role": "tool", "tool_call_id": "c1", "content": NOTICE_ASK}]
    request = traductor.to_request({"tools": TOOLS, "max_tokens": 24, "tool_choice": "none", "messages": older},
                                   "medium", "claude-opus-5-5")
    said = [(b["tool_use_id"], b["content"][0]["text"]) for m in request["messages"] if m["role"] == "user"
            for b in m["content"] if b.get("type") == "tool_result"]
    assert said == [("a1", "a"), ("c1", NOTICE_ASK), ("c2", traductor.PENDING)]
    spoken = [SYSTEM, {"role": "user", "content": "abre la música"},
              {"role": "assistant", "content": "", "tool_calls": [_call("c1", "tool.1")]},
              {"role": "user", "content": "no, déjalo"}]
    request = traductor.to_request({"tools": TOOLS, "max_tokens": 768, "messages": spoken}, "medium", "claude-opus-5-5")
    assert request["messages"][-1]["content"] == [{"type": "text", "text": "no, déjalo"}]
