#!/usr/bin/env python3
"""Scripted Codex app-server for the Studio chat turn integration tests."""

import json
import os
from pathlib import Path
import sys
import uuid

home = Path(os.environ["CODEX_HOME"])
home.mkdir(exist_ok=True)
loaded = set()
active = {}
reject_steer = set()


def send(frame):
    print(json.dumps(frame), flush=True)


def notify(method, **params):
    send({"method": method, "params": params})


if sys.argv[1] == "exec":
    sys.stdin.read()
    send({"type": "item.completed", "item": {"id": "answer", "type": "agent_message", "text": "One-shot answer."}})
    sys.exit(0)

assert sys.argv[1:] == ["app-server"]
for line in sys.stdin:
    frame = json.loads(line)
    with (home / "requests.jsonl").open("a") as log:
        log.write(line)
    method = frame.get("method")
    if method == "initialized" or method is None:
        continue
    params = frame["params"]
    thread = params.get("threadId")
    result = {}
    if method == "thread/start":
        assert "SCOPED ORCHESTRATOR CHAT PREAMBLE" in params["developerInstructions"]
        assert "CONTEXT EVIDENCE" in params["developerInstructions"]
        assert params["sandbox"] == "read-only" and params["approvalPolicy"] == "never"
        assert params["cwd"] and params["model"]
        thread = str(uuid.uuid4())
        (home / thread).touch()
        loaded.add(thread)
        result = {"thread": {"id": thread}}
    elif method == "thread/resume":
        assert params["sandbox"] == "read-only" and params["approvalPolicy"] == "never"
        assert (home / thread).exists()
        loaded.add(thread)
        result = {"thread": {"id": thread}}
    elif method == "thread/unsubscribe":
        loaded.remove(thread)
        result = {"status": "unsubscribed"}
    elif method == "turn/start":
        assert thread in loaded and thread not in active
        assert params["sandboxPolicy"] == {"type": "readOnly", "networkAccess": False}
        turn_id = str(uuid.uuid4())
        active[thread] = turn_id
        result = {"turn": {"id": turn_id, "status": "inProgress"}}

    elif method == "turn/steer":
        assert active[thread] == params["expectedTurnId"]
        if thread in reject_steer:
            reject_steer.remove(thread)
            notify("turn/completed", threadId=thread, turn={"id": active.pop(thread), "status": "completed", "error": None})
            send({"id": frame["id"], "error": {"code": -32600, "message": "no active turn"}})
            continue
        if params["input"][0]["text"] == "Refuse this input":
            send({"id": frame["id"], "error": {"code": -32602, "message": "invalid input"}})
            continue
        result = {"turnId": active[thread]}

    send({"id": frame["id"], "result": result})
    if method == "turn/start":
        user_text = params["input"][0]["text"].split("\n")[-1]
        notify("turn/started", threadId=thread, turn={"id": turn_id, "status": "inProgress"})
        command = {"id": "step", "type": "commandExecution", "command": "cat README.md"}
        notify("item/started", threadId=thread, turnId=turn_id, item=command)
        notify("item/completed", threadId=thread, turnId=turn_id, item=command | {"exitCode": 1})
        send({"id": "approval", "method": "item/commandExecution/requestApproval", "params": {}})
        notify("item/agentMessage/delta", threadId=thread, turnId=turn_id, itemId="answer", delta="Partial")
        notify("item/agentMessage/delta", threadId=thread, turnId=turn_id, itemId="answer", delta=" answer.\n`")
        notify("item/agentMessage/delta", threadId=thread, turnId=turn_id, itemId="answer", delta="``studio-")
        notify("item/agentMessage/delta", threadId=thread, turnId=turn_id, itemId="answer", delta="action\nPrivate proposal")
        if user_text == "Crash":
            sys.exit(17)
        if user_text == "Reject steer":
            reject_steer.add(thread)
        if user_text in ("Hold", "Ignore stop", "Reject steer"):
            continue
        notify("item/completed", threadId=thread, turnId=turn_id,
               item={"id": "answer", "type": "agentMessage", "text": "Partial answer.\n```studio-action\n{}\n```"})
        notify("thread/tokenUsage/updated", threadId=thread, turnId=turn_id,
               tokenUsage={"last": {"inputTokens": 10, "cachedInputTokens": 4, "outputTokens": 2}})
        notify("turn/completed", threadId=thread, turn={"id": turn_id, "status": "completed", "error": None})
        del active[thread]
    elif method == "turn/steer":
        turn_id = active.pop(thread)
        notify("item/completed", threadId=thread, turnId=turn_id,
               item={"id": "answer", "type": "agentMessage", "text": "Steered: " + params["input"][0]["text"]})
        notify("turn/completed", threadId=thread, turn={"id": turn_id, "status": "completed", "error": None})
    elif method == "turn/interrupt":
        assert active[thread] == params["turnId"]
        if (home / "ignore-stop").exists():
            continue
        notify("turn/completed", threadId=thread, turn={"id": active.pop(thread), "status": "interrupted"})
