"""Print the most recent Orchestrator chat turns of a Studio installation.

Usage: python3 -I chat-turn-baseline.py <workspace-root> [count]

Reads <workspace-root>/projects/*/.orchestrator/orchestrator-chat.jsonl and
.../context-chats/*.jsonl (the monolith chat store), keeps orchestrator turns
that carry queuedAt/startedAt/finishedAt, and prints queue time, run time,
configured and executed model, tokens and cost for the newest <count> turns
(default 20). Without streaming, time to first visible output equals queue
plus run time. Read-only; it never writes to the workspace.
"""
import glob, json, os, statistics, sys
from datetime import datetime


def ts(value):
    if not value:
        return None
    value = value.replace('Z', '+00:00')
    head, _, tail = value.partition('.')
    if tail:  # .NET writes seven fractional digits; Python accepts six
        digits = ''.join(ch for ch in tail if ch.isdigit())
        value = f"{head}.{digits[:6]}{tail[len(digits):]}"
    return datetime.fromisoformat(value)


root, count = sys.argv[1], int(sys.argv[2]) if len(sys.argv) > 2 else 20
files = glob.glob(os.path.join(root, 'projects', '*', '.orchestrator', 'orchestrator-chat.jsonl'))
files += glob.glob(os.path.join(root, 'projects', '*', '.orchestrator', 'context-chats', '*.jsonl'))
rows = []
for path in files:
    with open(path, encoding='utf-8') as handle:
        for line in handle:
            line = line.strip()
            if not line:
                continue
            turn = json.loads(line)
            role = turn.get('role') or turn.get('Role')
            queued, started, finished = (ts(turn.get(k)) for k in ('queuedAt', 'startedAt', 'finishedAt'))
            if role != 'orchestrator' or not (queued and started and finished):
                continue
            meta = turn.get('metadata') or {}
            rows.append({
                'finished': finished,
                'file': os.path.relpath(path, root),
                'queue': (started - queued).total_seconds(),
                'run': (finished - started).total_seconds(),
                'configured': turn.get('configuredModel') or '-',
                'executed': meta.get('model') or turn.get('model') or '-',
                'effort': meta.get('effort') or '-',
                'tokens': sum(meta.get(k) or 0 for k in ('inputTokens', 'cachedInputTokens', 'outputTokens')),
                'cost': meta.get('cost'),
                'error': turn.get('errorMessage') or '',
            })
rows.sort(key=lambda r: r['finished'])
rows = rows[-count:]
print('finished_utc\tqueue_s\trun_s\tfirst_output_s\tconfigured\texecuted\teffort\ttokens\tcost_usd\tfile\terror')
for r in rows:
    print(f"{r['finished']:%Y-%m-%d %H:%M:%S}\t{r['queue']:.1f}\t{r['run']:.1f}\t{r['queue'] + r['run']:.1f}\t"
          f"{r['configured']}\t{r['executed']}\t{r['effort']}\t{r['tokens']}\t"
          f"{'' if r['cost'] is None else format(r['cost'], '.4f')}\t{r['file']}\t{r['error']}")
if rows:
    total = [r['queue'] + r['run'] for r in rows]
    print(f"\nturns={len(rows)} median_first_output_s={statistics.median(total):.1f} "
          f"max_first_output_s={max(total):.1f} median_queue_s={statistics.median(r['queue'] for r in rows):.1f} "
          f"cost_usd={sum(r['cost'] or 0 for r in rows):.4f}")
