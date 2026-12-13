"""Send 20 real chat turns to the isolated demo stack and record timings.

14 turns run one after another across project, task and Dossier contexts;
6 turns are fired at once to observe the process-wide session gate.

When the backend has the streamed turns route (CH-1), each turn is posted to
.../orchestrator-chat/turns and its events route is polled every 50 ms:
firstEventSeconds is the time to the first step or text event,
firstTextSeconds the time to the first answer text, and clientWallSeconds the
time to the terminal event. A backend without that route answers 404 and the
script uses the synchronous POST, where the first visible output is the final
answer. CHAT_TURN_MODE=sync forces the synchronous route.
"""
import json, os, sys, time, threading, urllib.error, urllib.request, urllib.parse
from datetime import datetime, timezone

BASE = os.environ['BACKEND_URL']
OUT = sys.argv[1]
MODE = {'mode': os.environ.get('CHAT_TURN_MODE', 'turns')}
HEADERS = {'Content-Type': 'application/json', 'X-Client-Id': 'local-default'}

def iso(s):
    return datetime.fromisoformat(s.replace('Z', '+00:00')) if s else None

def request(url, body=None, timeout=400):
    data = None if body is None else json.dumps(body).encode()
    req = urllib.request.Request(url, data=data, method='GET' if body is None else 'POST', headers=HEADERS)
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return json.load(r)


def streamed(url, text, t0):
    """Post to the turns route and poll its events until the turn ends."""
    accepted = request(url + '/turns', {"text": text})
    events_url = f"{url}/turns/{accepted['turnId']}/events"
    after, first_event, first_text, page = 0, None, None, {}
    while time.time() - t0 < 400:
        page = request(f"{events_url}?after={after}", timeout=30)
        for event in page['events']:
            after = event['seq']
            if event['type'].startswith(('step.', 'text.')) and first_event is None:
                first_event = time.time() - t0
            if event['type'].startswith('text.') and first_text is None:
                first_text = time.time() - t0
        if page['status'] != 'running':
            break
        time.sleep(0.05)
    t1 = time.time()
    terminal = page['events'][-1] if page.get('events') else {}
    turns = request(url)['turns']
    reply = next((t for t in turns if t.get('id') == terminal.get('replyTurnId')), {})
    steps = after - len([1 for e in page.get('events', []) if e['type'].startswith('turn.')])
    return reply, t1, first_event, first_text, page.get('status'), steps


def send(n, ctx, text, batch):
    seg = '/'.join(urllib.parse.quote(p) for p in ctx.split('/'))
    url = f"{BASE}/api/runner/{seg}/orchestrator-chat"
    t0 = time.time()
    err, first_event, first_text, status, events = None, None, None, None, None
    reply, t1 = {}, None
    if MODE['mode'] == 'turns':
        try:
            reply, t1, first_event, first_text, status, events = streamed(url, text, t0)
        except urllib.error.HTTPError as e:
            if e.code not in (404, 405):
                err, t1 = repr(e), time.time()
            else:  # a backend before CH-1 has no turns route
                MODE['mode'] = 'sync'
                t0 = time.time()
        except Exception as e:  # keep the failed turn in the sample
            err, t1 = repr(e), time.time()
    if MODE['mode'] == 'sync':
        try:
            reply = request(url, {"text": text}).get('reply') or {}
        except Exception as e:  # keep the failed turn in the sample
            err = repr(e)
        t1 = time.time()
    md = reply.get('metadata') or {}
    q, s, f = iso(reply.get('queuedAt')), iso(reply.get('startedAt')), iso(reply.get('finishedAt'))
    first_visible = first_event if first_event is not None else t1 - t0
    return {
        'n': n, 'batch': batch, 'context': ctx, 'question': text, 'route': MODE['mode'],
        'clientSentAt': datetime.fromtimestamp(t0, timezone.utc).isoformat(),
        'clientWallSeconds': round(t1 - t0, 2),
        'firstVisibleOutputSeconds': round(first_visible, 2),
        'firstEventSeconds': None if first_event is None else round(first_event, 2),
        'firstTextSeconds': None if first_text is None else round(first_text, 2),
        'turnStatus': status, 'events': events,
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
