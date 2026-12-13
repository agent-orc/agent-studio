"""Compare one-shot and persistent CLI chat runtimes outside the Studio.

Usage: python3 -I measure-cli-runtimes.py <context-file> <out.json>

Runtimes measured with the same context and the same five questions:
  codex-oneshot     one `codex exec --experimental-json` process per turn, the
                    whole context plus the recent conversation re-sent each turn
                    (what OrchestratorChat does today and AGT-5004 streams);
  codex-app-server  one `codex app-server` process, one thread, context sent
                    once in the first turn, later turns send only the question.
Then, on the app-server: stop (turn/interrupt), mid-turn message (turn/steer),
restart and thread/resume, idle memory, and shutdown time.
Claude Code: process start and idle memory of a persistent
`claude -p --input-format stream-json` process; model turns need a login.
Memory is the summed RSS of the process tree read from /proc.
"""
import json, os, subprocess, sys, threading, time, queue
from datetime import datetime, timezone

CTX_FILE, OUT = sys.argv[1], sys.argv[2]
MODEL, EFFORT = 'gpt-6.2-sol', 'medium'
WORK = os.path.dirname(os.path.abspath(OUT))
CONTEXT = open(CTX_FILE, encoding='utf-8').read()
PREAMBLE = ('You are the Studio chat. Answer the user from the context below. '
            'Do not run commands and do not change files. Answer briefly.\n\n'
            '<context>\n' + CONTEXT + '\n</context>\n')
QUESTIONS = [
    'Summarise this Dossier and its open decisions in five bullets.',
    'Which option does it recommend for the turn runtime, and why?',
    'Which slices depend on CH-3?',
    'What did the burst of six turns measure? Give the queue times.',
    'Write a one-paragraph status note for the owner.',
]
LONG = ('Write a detailed 1500-word essay on the history of version control systems, '
        'with headings. Do not use tools.')


def tree_rss_kb(pid):
    pids, todo = set(), [pid]
    while todo:
        p = todo.pop()
        if p in pids:
            continue
        pids.add(p)
        try:
            for t in os.listdir(f'/proc/{p}/task'):
                with open(f'/proc/{p}/task/{t}/children') as fh:
                    todo += [int(x) for x in fh.read().split()]
        except OSError:
            pass
    total = 0
    for p in pids:
        try:
            with open(f'/proc/{p}/status') as fh:
                for line in fh:
                    if line.startswith('VmRSS:'):
                        total += int(line.split()[1])
        except OSError:
            pass
    return total, len(pids)


class PeakRss(threading.Thread):
    def __init__(self, pid):
        super().__init__(daemon=True)
        self.pid, self.peak, self.stop_flag = pid, 0, False

    def run(self):
        while not self.stop_flag:
            kb, _ = tree_rss_kb(self.pid)
            self.peak = max(self.peak, kb)
            time.sleep(0.1)


def codex_oneshot(question, history):
    convo = ''.join(f'\nUser: {q}\nAssistant: {a}\n' for q, a in history[-6:])
    prompt = PREAMBLE + ('\n<recent-conversation>' + convo + '</recent-conversation>\n' if convo else '') + '\nUser: ' + question
    t0 = time.time()
    p = subprocess.Popen(['codex', 'exec', '--experimental-json', '--skip-git-repo-check', '--sandbox', 'read-only',
                          '-m', MODEL, '-c', f'model_reasoning_effort="{EFFORT}"', '-'],
                         cwd=WORK, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
    mon = PeakRss(p.pid); mon.start()
    p.stdin.write(prompt); p.stdin.close()
    first_event = first_text = None
    text, usage, model, kinds = '', None, None, []
    for line in p.stdout:
        now = time.time() - t0
        try:
            ev = json.loads(line)
        except ValueError:
            continue
        first_event = first_event if first_event is not None else now
        kinds.append(ev.get('type'))
        item = ev.get('item') or {}
        if ev.get('type') == 'item.completed' and item.get('type') in ('agent_message', 'assistant_message'):
            first_text = first_text if first_text is not None else now
            text = item.get('text') or text
        if ev.get('type') == 'turn.completed':
            usage = ev.get('usage')
        model = ev.get('model') or model
    p.wait()
    mon.stop_flag = True
    return {'question': question, 'promptChars': len(prompt), 'firstEventSeconds': round(first_event or -1, 2),
            'firstTextSeconds': round(first_text or -1, 2), 'finalSeconds': round(time.time() - t0, 2),
            'exitCode': p.returncode, 'peakTreeRssMb': round(mon.peak / 1024, 1), 'usage': usage,
            'eventKinds': sorted(set(k for k in kinds if k)), 'replyChars': len(text),
            'stderrTail': p.stderr.read()[-300:] if p.returncode else ''}, text


class AppServer:
    def __init__(self):
        self.t0 = time.time()
        self.p = subprocess.Popen(['codex', 'app-server'], cwd=WORK, stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  stderr=subprocess.DEVNULL, text=True, bufsize=1)
        self.q, self.next_id, self.responses = queue.Queue(), 0, {}
        threading.Thread(target=self._read, daemon=True).start()

    def _read(self):
        for line in self.p.stdout:
            try:
                msg = json.loads(line)
            except ValueError:
                continue
            self.q.put((time.time(), msg))

    def send(self, method, params=None, notify=False):
        msg = {'jsonrpc': '2.0', 'method': method}
        if params is not None:
            msg['params'] = params
        if not notify:
            self.next_id += 1
            msg['id'] = self.next_id
        self.p.stdin.write(json.dumps(msg) + '\n'); self.p.stdin.flush()
        return msg.get('id')

    def wait(self, pred, timeout=300):
        end = time.time() + timeout
        seen = []
        while time.time() < end:
            try:
                ts, msg = self.q.get(timeout=max(0.05, end - time.time()))
            except queue.Empty:
                break
            seen.append((ts, msg))
            if 'id' in msg and 'method' in msg:  # server request (approval): decline
                self.p.stdin.write(json.dumps({'jsonrpc': '2.0', 'id': msg['id'], 'result': {'decision': 'decline'}}) + '\n'); self.p.stdin.flush()
            if pred(msg):
                return ts, msg, seen
        return None, None, seen

    def request(self, method, params):
        rid = self.send(method, params)
        ts, msg, seen = self.wait(lambda m: m.get('id') == rid and 'method' not in m, 120)
        return ts, msg

    def init(self):
        ts, msg = self.request('initialize', {'clientInfo': {'name': 'agt-5017-measure', 'version': '0.1'}})
        self.send('initialized', notify=True)
        return ts - self.t0, msg

    def turn(self, thread_id, text, effort=EFFORT):
        t0 = time.time()
        ts, resp = self.request('turn/start', {'threadId': thread_id, 'input': [{'type': 'text', 'text': text}],
                                               'effort': effort})
        if not resp or 'error' in resp:
            return {'error': resp}, None
        turn_id = resp['result']['turn']['id']
        return self._collect(t0, ts, turn_id)

    def _collect(self, t0, accepted_ts, turn_id, timeout=300):
        first_note = first_delta = None
        text, kinds, completed = '', set(), None
        end = time.time() + timeout
        while time.time() < end:
            ts, msg, _ = self.wait(lambda m: 'method' in m, end - time.time())
            if msg is None:
                break
            method = msg['method']
            kinds.add(method)
            params = msg.get('params') or {}
            if params.get('turnId', turn_id) != turn_id and method != 'turn/completed':
                continue
            first_note = first_note if first_note is not None else ts - t0
            if method == 'item/agentMessage/delta':
                first_delta = first_delta if first_delta is not None else ts - t0
                text += params.get('delta', '')
            if method == 'turn/completed' and (params.get('turn') or {}).get('id') == turn_id:
                completed = (ts - t0, params['turn'])
                break
        turn = completed[1] if completed else {}
        return {'acceptedSeconds': round(accepted_ts - t0, 2) if accepted_ts else None,
                'firstNotificationSeconds': round(first_note or -1, 2),
                'firstTextDeltaSeconds': round(first_delta or -1, 2),
                'finalSeconds': round(completed[0], 2) if completed else None,
                'status': turn.get('status'), 'error': turn.get('error'),
                'notificationKinds': sorted(kinds), 'replyChars': len(text),
                'treeRssMbAfter': round(tree_rss_kb(self.p.pid)[0] / 1024, 1)}, text

    def close(self):
        t0 = time.time()
        self.p.stdin.close()
        try:
            self.p.wait(timeout=30)
        except subprocess.TimeoutExpired:
            self.p.kill(); self.p.wait()
        return round(time.time() - t0, 2)


def thread_start(srv):
    ts, resp = srv.request('thread/start', {'cwd': WORK, 'model': MODEL, 'sandbox': 'read-only',
                                            'approvalPolicy': 'never', 'ephemeral': False})
    return resp['result']['thread']['id'], resp


def run_app_server(out):
    srv = AppServer()
    init_s, _ = srv.init()
    out['initializeSeconds'] = round(init_s, 2)
    out['idleTreeRssMbAfterInit'], out['processesAfterInit'] = round(tree_rss_kb(srv.p.pid)[0] / 1024, 1), tree_rss_kb(srv.p.pid)[1]
    t0 = time.time()
    thread_id, resp = thread_start(srv)
    out['threadStartSeconds'] = round(time.time() - t0, 2)
    out['turns'] = []
    for i, q in enumerate(QUESTIONS):
        text = (PREAMBLE + '\nUser: ' + q) if i == 0 else q
        row, reply = srv.turn(thread_id, text)
        row['question'], row['inputChars'] = q, len(text)
        out['turns'].append(row)
        print('app-server', json.dumps(row)[:200], flush=True)
    time.sleep(10)
    out['idleTreeRssMbAfterTurns'] = round(tree_rss_kb(srv.p.pid)[0] / 1024, 1)

    # Stop: interrupt a long turn after the first text delta (or 8 s).
    t0 = time.time()
    _, resp = srv.request('turn/start', {'threadId': thread_id, 'input': [{'type': 'text', 'text': LONG}], 'effort': 'low'})
    turn_id = resp['result']['turn']['id']
    ts, _, _ = srv.wait(lambda m: m.get('method') == 'item/agentMessage/delta', 60)
    time.sleep(1.0)
    t_int = time.time()
    srv.request('turn/interrupt', {'threadId': thread_id, 'turnId': turn_id})
    row, partial = srv._collect(t_int, None, turn_id, 60)
    out['interrupt'] = {'firstDeltaSeconds': round(ts - t0, 2) if ts else None,
                        'interruptToCompletedSeconds': row['finalSeconds'], 'status': row['status'],
                        'partialCharsAfterInterrupt': len(partial)}
    print('interrupt', out['interrupt'], flush=True)

    # Mid-turn message: steer a running turn.
    t0 = time.time()
    _, resp = srv.request('turn/start', {'threadId': thread_id, 'input': [{'type': 'text', 'text': LONG}], 'effort': 'low'})
    turn_id = resp['result']['turn']['id']
    srv.wait(lambda m: m.get('method') == 'item/agentMessage/delta', 60)
    t_steer = time.time()
    ts, sresp = srv.request('turn/steer', {'threadId': thread_id, 'expectedTurnId': turn_id,
                                           'input': [{'type': 'text', 'text': 'Change of plan: stop the essay now and reply only with the word STEERED.'}]})
    row, text = srv._collect(t_steer, ts, turn_id, 240)
    out['steer'] = {'steerAcceptedSeconds': round(ts - t_steer, 2) if ts else None, 'steerResponse': sresp,
                    'steerToCompletedSeconds': row['finalSeconds'], 'status': row['status'],
                    'replyEndsWith': text[-120:]}
    print('steer', json.dumps(out['steer'])[:300], flush=True)
    out['shutdownSeconds'] = srv.close()

    # Restart and resume the same thread; ask about the first question.
    srv = AppServer()
    srv.init()
    t0 = time.time()
    _, resp = srv.request('thread/resume', {'threadId': thread_id, 'cwd': WORK, 'model': MODEL, 'sandbox': 'read-only', 'approvalPolicy': 'never'})
    out['resume'] = {'restartAndResumeSeconds': round(time.time() - srv.t0, 2), 'resumeSeconds': round(time.time() - t0, 2),
                     'resumeOk': bool(resp and 'result' in resp)}
    row, text = srv.turn(thread_id, 'Quote my very first question in this conversation, word for word.')
    out['resume'].update({'turn': row, 'reply': text[:300]})
    print('resume', json.dumps(out['resume'])[:300], flush=True)
    srv.close()


def run_claude_idle(out):
    t0 = time.time()
    p = subprocess.Popen(['claude', '-p', '--input-format', 'stream-json', '--output-format', 'stream-json', '--verbose'],
                         cwd=WORK, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
    time.sleep(8)
    kb, n = tree_rss_kb(p.pid)
    out['idleTreeRssMbAfter8s'], out['processes'] = round(kb / 1024, 1), n
    t1 = time.time()
    p.stdin.write(json.dumps({'type': 'user', 'message': {'role': 'user', 'content': 'Reply with OK.'}}) + '\n'); p.stdin.flush()
    events = []
    for line in p.stdout:
        try:
            ev = json.loads(line)
        except ValueError:
            continue
        events.append({'t': round(time.time() - t1, 2), 'type': ev.get('type'), 'subtype': ev.get('subtype'),
                       'result': str(ev.get('result', ''))[:80]})
        if ev.get('type') == 'result':
            break
    out['firstMessageEvents'] = events
    out['stillRunningAfterResult'] = p.poll() is None
    t2 = time.time(); p.stdin.close()
    try:
        p.wait(timeout=30)
    except subprocess.TimeoutExpired:
        p.kill()
    out['exitAfterStdinCloseSeconds'] = round(time.time() - t2, 2)


result = {'capturedAt': datetime.now(timezone.utc).isoformat(), 'host': os.uname().nodename, 'model': MODEL,
          'effort': EFFORT, 'contextChars': len(CONTEXT), 'codexVersion': subprocess.run(['codex', '--version'], capture_output=True, text=True).stdout.strip(),
          'claudeVersion': subprocess.run(['claude', '--version'], capture_output=True, text=True).stdout.strip()}
result['codexOneshot'], history = [], []
for q in QUESTIONS:
    row, text = codex_oneshot(q, history)
    history.append((q, text[:1500]))
    result['codexOneshot'].append(row)
    print('oneshot', json.dumps(row)[:200], flush=True)
result['codexAppServer'] = {}
try:
    run_app_server(result['codexAppServer'])
except Exception as exc:  # keep what was measured
    result['codexAppServer']['failure'] = repr(exc)
result['claudeStreamJsonIdle'] = {}
try:
    run_claude_idle(result['claudeStreamJsonIdle'])
except Exception as exc:
    result['claudeStreamJsonIdle']['failure'] = repr(exc)
json.dump(result, open(OUT, 'w'), indent=1)
print('written', OUT)
