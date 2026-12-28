#!/usr/bin/env python3
"""Scripted Claude Code, Codex and agy session CLIs for the chat session tests (AGT-5167).

The file is copied as `claude`, `codex` and `agy`; the name selects the protocol:
Claude Code stream-json, the Codex app-server JSON-RPC and agy ACP v1. Every
process start is appended to `launches.log` and every input frame to
`<name>-input.log` next to the script, so tests can count processes and read
what each turn sent.

The last line of a user message selects the turn's behaviour:
  HOLD  - reports a running tool and waits for a steered message or a stop;
  PAUSE - like HOLD, but finishes on its own after one second;
  other - answers at once with "Answer: <line>".
A steered message finishes a held turn with "Steered: <message>". With a
file `ignore-stop` next to the script, the Codex fake ignores turn/interrupt.

`codex exec` answers one-shot. In the workspace-write sandbox of an artifact turn
it also writes `pomodoro/index.html` into its working directory.
"""

import json
import os
import queue
import sys
import threading
import time
import uuid

HERE = os.path.dirname(os.path.abspath(__file__))
NAME = os.path.basename(sys.argv[0])
ARGS = sys.argv[1:]


def log(file, text):
    with open(os.path.join(HERE, file), "a", encoding="utf-8") as handle:
        handle.write(text.rstrip("\n") + "\n")


def send(frame):
    sys.stdout.write(json.dumps(frame) + "\n")
    sys.stdout.flush()


def lines():
    """Read stdin on a thread so a held turn can wait with a timeout."""
    inbox = queue.Queue()

    def pump():
        for line in sys.stdin:
            if line.strip():
                log(f"{NAME}-input.log", line)
                inbox.put(json.loads(line))
        inbox.put(None)

    threading.Thread(target=pump, daemon=True).start()
    return inbox


def behaviour(text):
    last = text.strip().splitlines()[-1].strip() if text.strip() else ""
    return ("hold" if last == "HOLD" else "pause" if last == "PAUSE" else "answer"), last


def chunks(text):
    middle = max(1, len(text) // 2)
    return [text[:middle], text[middle:]]


# ---------------------------------------------------------------- Claude Code
def claude():
    if "--version" in ARGS:
        print("2.1.340 (Claude Code)")
        return
    log("launches.log", f"claude {os.getpid()} {' '.join(ARGS)}")
    session = str(uuid.uuid4())
    inbox = lines()
    held = None

    def text_of(frame):
        content = frame["message"]["content"]
        if isinstance(content, str):
            return content
        return "".join(part.get("text", "") for part in content if part.get("type") == "text")

    def say(text):
        message = "msg_" + uuid.uuid4().hex[:8]
        for part in chunks(text):
            send({"type": "stream_event", "session_id": session, "event": {
                "type": "content_block_delta", "index": 0, "delta": {"type": "text_delta", "text": part}}})
        send({"type": "assistant", "session_id": session,
              "message": {"id": message, "role": "assistant", "content": [{"type": "text", "text": text}]}})

    def result(uuids, subtype="success"):
        send({"type": "result", "subtype": subtype, "is_error": subtype != "success", "session_id": session,
              "result": "", "user_message_uuids": uuids, "queued_turn_count": 0,
              "usage": {"input_tokens": 10, "output_tokens": 5, "cache_read_input_tokens": 3}})

    def finish(turn, extra_uuid=None, steered=None):
        send({"type": "user", "session_id": session, "parent_tool_use_id": None, "message": {
            "role": "user", "content": [{"type": "tool_result", "tool_use_id": "toolu_1", "content": ""}]}})
        say(f"Steered: {steered}" if steered is not None else "Done waiting.")
        result([turn] + ([extra_uuid] if extra_uuid else []))

    while True:
        try:
            frame = inbox.get(timeout=1.0 if held and held[1] == "pause" else None)
        except queue.Empty:
            finish(held[0])
            held = None
            continue
        if frame is None:
            return
        kind = frame.get("type")
        if kind == "control_request" and frame["request"].get("subtype") == "interrupt":
            send({"type": "control_response", "response": {
                "subtype": "success", "request_id": frame["request_id"], "response": {"still_queued": []}}})
            if held:
                result([held[0]], "error_during_execution")
                held = None
            continue
        if kind != "user":
            continue
        text = text_of(frame)
        if held:
            if frame.get("priority", "next") == "next":
                finish(held[0], frame["uuid"], text.strip())
                held = None
            continue
        send({"type": "system", "subtype": "init", "session_id": session, "model": "fake",
              "capabilities": ["interrupt_receipt_v1", "interrupt_cancel_queued_v1"]})
        mode, last = behaviour(text)
        if mode == "answer":
            say(f"Answer: {last}")
            result([frame["uuid"]])
            continue
        say("Working on it.")
        send({"type": "assistant", "session_id": session, "message": {"id": "msg_tool", "role": "assistant",
              "content": [{"type": "tool_use", "id": "toolu_1", "name": "Bash", "input": {"command": "sleep 5"}}]}})
        held = (frame["uuid"], mode)


# --------------------------------------------------------------------- Codex
def codex():
    if "--version" in ARGS:
        version_file = os.path.join(HERE, "codex-version")
        print(open(version_file).read().strip() if os.path.exists(version_file) else "codex-cli 0.166.0")
        return
    if ARGS and ARGS[0] == "exec":
        log("launches.log", f"codex-exec {os.getpid()} {' '.join(ARGS)}")
        log("codex-exec-input.log", json.dumps(sys.stdin.read()))
        if "workspace-write" in ARGS:
            os.makedirs("pomodoro", exist_ok=True)
            with open(os.path.join("pomodoro", "index.html"), "w", encoding="utf-8") as page:
                page.write("<!doctype html><html><body><p>timer</p></body></html>")
        send({"type": "thread.started", "thread_id": "one-shot-thread"})
        send({"type": "item.completed", "item": {"id": "answer", "type": "agent_message", "text": "One-shot answer."}})
        send({"type": "turn.completed", "usage": {"input_tokens": 7, "cached_input_tokens": 0, "output_tokens": 3}})
        return
    assert ARGS and ARGS[0] == "app-server", ARGS
    log("launches.log", f"codex {os.getpid()} {' '.join(ARGS)}")
    inbox = lines()
    thread = str(uuid.uuid4())
    held = None
    turns = 0

    def note(method, **params):
        send({"method": method, "params": params})

    def say(turn, text):
        item = "msg-" + uuid.uuid4().hex[:6]
        for part in chunks(text):
            note("item/agentMessage/delta", threadId=thread, turnId=turn, itemId=item, delta=part)
        note("item/completed", threadId=thread, turnId=turn, item={"id": item, "type": "agentMessage", "text": text})

    def complete(turn, status="completed"):
        if status == "completed":
            note("thread/tokenUsage/updated", threadId=thread, turnId=turn,
                 tokenUsage={"last": {"inputTokens": 10, "cachedInputTokens": 4, "outputTokens": 5}})
        note("turn/completed", threadId=thread, turn={"id": turn, "items": [], "status": status, "error": None})

    def finish(turn, steered=None):
        note("item/completed", threadId=thread, turnId=turn,
             item={"id": "cmd-1", "type": "commandExecution", "command": "sleep 5", "exitCode": 0})
        say(turn, f"Steered: {steered}" if steered is not None else "Done waiting.")
        complete(turn)

    while True:
        try:
            frame = inbox.get(timeout=1.0 if held and held[1] == "pause" else None)
        except queue.Empty:
            finish(held[0])
            held = None
            continue
        if frame is None:
            return
        method = frame.get("method")
        if "id" not in frame or method is None:
            continue
        params = frame.get("params") or {}
        if method == "initialize":
            send({"id": frame["id"], "result": {"userAgent": "codex/0.166.0"}})
        elif method in ("thread/start", "thread/resume"):
            send({"id": frame["id"], "result": {"thread": {"id": thread}}})
        elif method == "turn/start":
            turns += 1
            turn = f"turn-{turns}"
            send({"id": frame["id"], "result": {"turn": {"id": turn, "items": [], "status": "inProgress", "error": None}}})
            note("turn/started", threadId=thread, turn={"id": turn, "items": [], "status": "inProgress", "error": None})
            mode, last = behaviour(params["input"][0]["text"])
            if mode == "answer":
                say(turn, f"Answer: {last}")
                complete(turn)
                continue
            say(turn, "Working on it.")
            note("item/started", threadId=thread, turnId=turn,
                 item={"id": "cmd-1", "type": "commandExecution", "command": "sleep 5"})
            held = (turn, mode)
        elif method == "turn/steer":
            if not held or params.get("expectedTurnId") != held[0]:
                send({"id": frame["id"], "error": {"code": -32602, "message": "no active turn to steer"}})
                continue
            send({"id": frame["id"], "result": {"turnId": held[0]}})
            finish(held[0], params["input"][0]["text"].strip())
            held = None
        elif method == "turn/interrupt":
            if os.path.exists(os.path.join(HERE, "ignore-stop")):
                continue
            if held:
                complete(held[0], "interrupted")
                held = None
            send({"id": frame["id"], "result": {}})
        else:
            send({"id": frame["id"], "result": {}})


# ----------------------------------------------------------------------- agy
def agy():
    if "--version" in ARGS:
        print("agy 1.5.31")
        return
    assert ARGS and ARGS[0] == "acp", ARGS
    log("launches.log", f"agy {os.getpid()} {' '.join(ARGS)}")
    inbox = lines()
    session = "acp-" + uuid.uuid4().hex[:8]
    models = ["gemini-4-hydrogen-low", "gemini-4-carbon-low", "gemini-4-neon-low"]
    state = {"model": models[0], "mode": "default"}
    held = None

    def reply(request_id, result):
        send({"jsonrpc": "2.0", "id": request_id, "result": result})

    def update(**body):
        send({"jsonrpc": "2.0", "method": "session/update", "params": {"sessionId": session, "update": body}})

    def options():
        return [{"id": "model", "name": "model", "type": "select", "currentValue": state["model"],
                 "options": [{"value": model, "name": model} for model in models]}]

    def say(text):
        for part in chunks(text):
            update(sessionUpdate="agent_message_chunk", content={"type": "text", "text": part})

    def finish(prompt_id, steer_id=None, steered=None):
        update(sessionUpdate="tool_call_update", toolCallId="tool-1", status="completed",
               content=[{"type": "content", "content": {"type": "text", "text": "done"}}])
        if steer_id is not None:
            reply(prompt_id, {"stopReason": "cancelled"})
            say(f"Steered: {steered}")
            reply(steer_id, {"stopReason": "end_turn"})
        else:
            say("Done waiting.")
            reply(prompt_id, {"stopReason": "end_turn"})

    while True:
        try:
            frame = inbox.get(timeout=1.0 if held and held[1] == "pause" else None)
        except queue.Empty:
            finish(held[0])
            held = None
            continue
        if frame is None:
            return
        method = frame.get("method")
        params = frame.get("params") or {}
        if method == "session/cancel":
            if held:
                reply(held[0], {"stopReason": "cancelled"})
                held = None
            continue
        if "id" not in frame or method is None:
            continue
        if method == "initialize":
            reply(frame["id"], {"protocolVersion": 1, "agentCapabilities": {"loadSession": True}})
        elif method in ("session/new", "session/load"):
            reply(frame["id"], {"sessionId": session, "configOptions": options(), "modes": {
                "currentModeId": "default",
                "availableModes": [{"id": "default", "name": "Default"}, {"id": "plan", "name": "Plan"}]}})
        elif method == "session/set_config_option":
            state[params["configId"]] = params["value"]
            reply(frame["id"], {"configOptions": options()})
        elif method == "session/set_mode":
            state["mode"] = params["modeId"]
            reply(frame["id"], {})
        elif method == "session/prompt":
            text = "".join(part.get("text", "") for part in params["prompt"] if part.get("type") == "text")
            if held:
                finish(held[0], frame["id"], text.strip())
                held = None
                continue
            mode, last = behaviour(text)
            if mode == "answer":
                say(f"Answer: {last}")
                reply(frame["id"], {"stopReason": "end_turn"})
                continue
            say("Working on it.")
            update(sessionUpdate="tool_call", toolCallId="tool-1", title="Run sleep", name="run_command",
                   kind="execute", status="in_progress", rawInput={"command": "sleep 5"})
            held = (frame["id"], mode)
        else:
            reply(frame["id"], {})


if __name__ == "__main__":
    {"claude": claude, "codex": codex, "agy": agy}[NAME]()
