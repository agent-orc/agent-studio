"""Send 20 real chat turns to the isolated demo stack and record timings.

14 turns run one after another across project, task and Dossier contexts;
6 turns are fired at once to observe the process-wide session gate.
"""
import json, os, sys, time, threading, urllib.request, urllib.parse
from datetime import datetime, timezone

BASE = os.environ['BACKEND_URL']
OUT = sys.argv[1]

def iso(s):
    return datetime.fromisoformat(s.replace('Z', '+00:00')) if s else None

def send(n, ctx, text, batch):
    seg = '/'.join(urllib.parse.quote(p) for p in ctx.split('/'))
    url = f"{BASE}/api/runner/{seg}/orchestrator-chat"
    body = json.dumps({"text": text}).encode()
    req = urllib.request.Request(url, data=body, method='POST', headers={
        'Content-Type': 'application/json', 'X-Client-Id': 'local-default'})
    t0 = time.time()
    err = None
    try:
        with urllib.request.urlopen(req, timeout=400) as r:
            data = json.load(r)
    except Exception as e:  # keep the failed turn in the sample
        data, err = {}, repr(e)
    t1 = time.time()
    reply = data.get('reply') or {}
    md = reply.get('metadata') or {}
    q, s, f = iso(reply.get('queuedAt')), iso(reply.get('startedAt')), iso(reply.get('finishedAt'))
    return {
        'n': n, 'batch': batch, 'context': ctx, 'question': text,
        'clientSentAt': datetime.fromtimestamp(t0, timezone.utc).isoformat(),
        'clientWallSeconds': round(t1 - t0, 2),
        'firstVisibleOutputSeconds': round(t1 - t0, 2),
        'queueSeconds': round((s - q).total_seconds(), 2) if q and s else None,
        'runSeconds': round((f - s).total_seconds(), 2) if s and f else None,
        'configuredModel': reply.get('configuredModel'), 'cliType': reply.get('cliType'),
        'executedModel': md.get('model') or reply.get('model'), 'effort': md.get('effort'),
        'inputTokens': md.get('inputTokens'), 'cachedInputTokens': md.get('cachedInputTokens'),
        'outputTokens': md.get('outputTokens'), 'reasoningTokens': md.get('reasoningTokens'),
        'costUsd': md.get('cost'), 'replyChars': len(reply.get('text') or ''),
        'error': err or reply.get('errorMessage'),
    }

P, T, W = 'project:Demo App', 'task:Demo App/DEMO-9', 'workbench:Demo App/DEMO-W2'
sequential = [
    (P, 'Which cards are blocked or escalated right now, and why?'),
    (P, 'Summarise what changed on the board in the last day in five bullets.'),
    (P, 'Which card should I review first and why?'),
    (P, 'List the open decisions in this project with their recommended options.'),
    (P, 'What does the Wiki say about the release process? Quote the page title.'),
    (T, 'What is this card about, in two sentences?'),
    (T, 'What evidence does the last review cite?'),
    (T, 'Which files did the delivery change?'),
    (T, 'Draft a follow-up card title and prompt for the open concern.'),
    (W, 'Summarise this Dossier and its open decisions.'),
    (W, 'Which option does the Dossier recommend for retention and why?'),
    (W, 'Which implementation slices does this Dossier propose?'),
    (P, 'Compare the Demo App lanes with a small markdown table: lane and count.'),
    (P, 'Write a one-paragraph status note for the owner.'),
]
burst = [
    (P, 'How many cards are in Ready?'),
    (T, 'Who reviewed this card last?'),
    (W, 'What is the status of this Dossier?'),
    (P, 'Which card finished most recently?'),
    (T, 'Is this card ready to accept?'),
    (W, 'Which cards reference this Dossier?'),
]
rows = []
for i, (c, q) in enumerate(sequential, 1):
    rows.append(send(i, c, q, 'sequential'))
    print(json.dumps(rows[-1])[:220], flush=True)
results = [None] * len(burst)
def run(i, c, q):
    results[i] = send(len(sequential) + i + 1, c, q, 'burst-of-6')
threads = [threading.Thread(target=run, args=(i, c, q)) for i, (c, q) in enumerate(burst)]
for t in threads: t.start()
for t in threads: t.join()
rows += results
for r in results: print(json.dumps(r)[:220], flush=True)
json.dump({'capturedAt': datetime.now(timezone.utc).isoformat(), 'backend': 'isolated worktree demo stack (ADR-0056 pinned seed)', 'turns': rows}, open(OUT, 'w'), indent=1)
