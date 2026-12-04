"""A stand-in for the mind in the App's tests: the baxy.mind.v1 JSONL protocol and nothing else (no model, no voice).

As the real mind (src/baxy_mind/__main__.py), the reader answers voice.speak, voice.cancel, voice.cancel_listen,
voice.status and voice.release as they arrive and every other request waits its turn on one loop. What it does is read from script.json
in its folder at each request: "hold" {type: file} waits until that file exists (or, for a type in "yield" [type], until
another request waits its turn, as the mind's name of a conversation does), "delay" {type: seconds}, "fail" [type]
answers an error, "progress" {type: {"every": seconds, "count": n, "facts": {...}}} writes n progress lines for the request, with those facts
(as the mind does while its model reads the prompt prefix) one every that many seconds before it answers, "time_out" {type: n} answers the first n of that type as past their budget, "reply" {type: object} answers that object, "replies" {type: [object]} answers the n-th request of that type with the
n-th object (the last one from there on), "emit" {type: [message]} writes those messages after the
reply, "stderr" {type: [line]} writes those lines to stderr before the reply; "delay" {"hello": seconds} holds the hello
at start, "hello_card" {...} says that of the card in it (VRAM4C; "needs": "last" is the last need the App put in
BAXY_RENEW_CTX_NEEDS, the smallest profile's), "hello_card_memory" {...} says that of the card's whole memory (VRAM4D), and "unoffered" [type] leaves those requests out of it (a mind with no voice does not offer voice.speak). Every request's type is appended to seen.log and the request itself to requests.jsonl, and each process
writes its pid under pids/ and the model it was started on (BAXY_MIND_LLM_GGUF) as a line of models.log.
"""

import json
import os
import queue
import sys
import threading
import time

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
REQUESTS = ["catalog.configure", "turn.decide", "turn.continue", "turn.confirm", "turn.beat", "turn.beat.end",
            "session.new", "session.export", "session.title", "session.load", "trace.forget",
            "voice.start", "voice.stop", "voice.release", "voice.status", "voice.speak", "voice.cancel",
            "voice.cancel_listen"]
READER = {"voice.speak", "voice.cancel", "voice.cancel_listen", "voice.status", "voice.release"}
_write_lock = threading.Lock()
_pending: queue.Queue = queue.Queue()


def write(message: dict) -> None:
    with _write_lock:
        sys.stdout.buffer.write(json.dumps(message).encode("utf-8") + b"\n")
        sys.stdout.buffer.flush()


def script() -> dict:
    try:
        with open(os.path.join(HERE, "script.json"), encoding="utf-8") as file:
            return json.load(file)
    except (OSError, ValueError):
        return {}


def seen(message: dict) -> None:
    with _write_lock:
        with open(os.path.join(HERE, "seen.log"), "a", encoding="utf-8") as file:
            file.write(str(message.get("type")) + "\n")
        with open(os.path.join(HERE, "requests.jsonl"), "a", encoding="utf-8") as file:
            file.write(json.dumps(message, ensure_ascii=False) + "\n")


def times_seen(kind: str) -> int:
    with _write_lock:
        with open(os.path.join(HERE, "seen.log"), encoding="utf-8") as file:
            return sum(1 for line in file if line.strip() == kind)


def answer(message: dict) -> None:
    kind, request_id, plan = str(message.get("type")), message.get("id"), script()
    hold = plan.get("hold", {}).get(kind)
    if hold:
        deadline = time.monotonic() + 60
        yields = kind in plan.get("yield", [])
        while (not os.path.exists(os.path.join(HERE, hold)) and time.monotonic() < deadline
               and not (yields and not _pending.empty())):
            time.sleep(0.02)
    time.sleep(float(plan.get("delay", {}).get(kind, 0)))
    progress = plan.get("progress", {}).get(kind) or {}
    for done in range(int(progress.get("count", 0))):
        time.sleep(float(progress.get("every", 0)))
        write({"type": "progress", "id": request_id, "done": done + 1, "total": int(progress["count"]),
               **progress.get("facts", {})})
    for line in plan.get("stderr", {}).get(kind, []):
        sys.stderr.write(line + "\n")
    sys.stderr.flush()
    if kind in plan.get("fail", []):
        reply = {"type": "error", "code": plan.get("failCode", "request_failed"), "detail": kind}
    elif times_seen(kind) <= int(plan.get("time_out", {}).get(kind, 0)):
        reply = {"type": "error", "code": "request_timed_out", "detail": kind}
    elif kind in plan.get("replies", {}):
        chain = plan["replies"][kind]
        reply = dict(chain[min(times_seen(kind), len(chain)) - 1])
    elif kind in plan.get("reply", {}):
        reply = dict(plan["reply"][kind])
    elif kind == "catalog.configure":
        reply = {"type": "catalog.ready", "count": len(message.get("capabilities") or [])}
    elif kind in ("turn.decide", "turn.continue", "turn.confirm", "turn.beat"):
        reply = {"type": "turn.result", "kind": "conversation", "reply": "hola"}
    elif kind == "turn.beat.end":
        reply = {"type": "turn.beat.ended"}
    elif kind in ("session.new", "session.load"):
        reply = {"type": "session.ready"}
    elif kind == "session.export":
        reply = {"type": "session.exported", "conversation": []}
    elif kind == "trace.forget":
        reply = {"type": "trace.forgotten", "cleared": True}
    elif kind == "voice.start":
        reply = {"type": "voice.started", "mode": message.get("mode")}
    elif kind == "voice.stop":
        reply = {"type": "voice.stopped"}
    elif kind == "voice.status":
        reply = {"type": "voice.status.result",
                 "status": {"available": False, "input": False, "stt": False, "pending": False}}
    elif kind == "voice.release":
        reply = {"type": "voice.released"}
    elif kind == "voice.speak":
        reply = {"type": "voice.speak.result", "accepted": True}
    elif kind == "voice.cancel":
        reply = {"type": "voice.cancelled"}
    elif kind == "voice.cancel_listen":
        reply = {"type": "voice.listen_cancelled"}
    else:
        reply = {"type": "error", "code": "unknown_request", "detail": kind}
    reply["id"] = request_id
    write(reply)
    for extra in plan.get("emit", {}).get(kind, []):
        write(extra)


def main() -> None:
    os.makedirs(os.path.join(HERE, "pids"), exist_ok=True)
    open(os.path.join(HERE, "pids", str(os.getpid())), "w", encoding="utf-8").close()
    # MOD5: the model each process was started on, one line each, in models.log.
    with open(os.path.join(HERE, "models.log"), "a", encoding="utf-8") as models:
        models.write(os.environ.get("BAXY_MIND_LLM_GGUF", "") + "\n")
    time.sleep(float(script().get("delay", {}).get("hello", 0)))
    unoffered = script().get("unoffered", [])
    hello = {"type": "hello", "protocol": "baxy.mind.v1", "models": {"llm": "fake"},
             "requests": [kind for kind in REQUESTS if kind not in unoffered]}
    card = script().get("hello_card")
    if isinstance(card, dict):
        card = dict(card)
        if card.get("needs") == "last":
            card["needs"] = int(os.environ["BAXY_RENEW_CTX_NEEDS"].split(",")[-1])
        hello["card"] = card
    memory = script().get("hello_card_memory")
    if isinstance(memory, dict):
        hello["cardMemory"] = memory
    write(hello)
    def read() -> None:
        for line in sys.stdin:
            if not line.strip():
                continue
            message = json.loads(line)
            seen(message)
            if message.get("type") in READER:
                answer(message)
            else:
                _pending.put(message)
        _pending.put(None)

    threading.Thread(target=read, daemon=True).start()
    while (message := _pending.get()) is not None:
        answer(message)


main()
