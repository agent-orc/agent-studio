"""Memory of open chat sessions: N threads in one `codex app-server` versus
N app-server processes, one short turn per session.
Usage: python3 -I measure-session-memory.py <out.json> [N]
Needs measure-cli-runtimes-lib.py (the classes of measure-cli-runtimes.py) next to it."""
import json, os, sys, time, importlib.util
from datetime import datetime, timezone
spec = importlib.util.spec_from_file_location('m', os.path.join(os.path.dirname(os.path.abspath(__file__)), 'measure-cli-runtimes-lib.py'))
os.environ.setdefault('CTX_FILE', '/dev/null'); os.environ.setdefault('OUT_FILE', sys.argv[1])
m = importlib.util.module_from_spec(spec); spec.loader.exec_module(m)
N = int(sys.argv[2]) if len(sys.argv) > 2 else 4
res = {'capturedAt': datetime.now(timezone.utc).isoformat(), 'n': N, 'sharedProcess': [], 'processPerSession': []}
srv = m.AppServer(); srv.init()
res['sharedProcess'].append({'threads': 0, 'rssMb': round(m.tree_rss_kb(srv.p.pid)[0] / 1024, 1)})
for i in range(N):
    tid, _ = m.thread_start(srv)
    row, _ = srv.turn(tid, f'You are member {i}. Reply with OK.', effort='low')
    time.sleep(2)
    res['sharedProcess'].append({'threads': i + 1, 'rssMb': round(m.tree_rss_kb(srv.p.pid)[0] / 1024, 1), 'finalSeconds': row['finalSeconds']})
srv.close()
procs = []
for i in range(N):
    s = m.AppServer(); s.init(); tid, _ = m.thread_start(s)
    row, _ = s.turn(tid, f'You are member {i}. Reply with OK.', effort='low')
    procs.append(s); time.sleep(2)
    res['processPerSession'].append({'processes': i + 1, 'rssMb': round(sum(m.tree_rss_kb(p.p.pid)[0] for p in procs) / 1024, 1), 'finalSeconds': row['finalSeconds']})
for p in procs: p.close()
json.dump(res, open(sys.argv[1], 'w'), indent=1); print(json.dumps(res))
