#!/usr/bin/env python3
"""Per-model card-size census from the Studio stores (AGT-5014).

Usage: python3 -I store_card_census.py <task-server data dir> <git census json>
       [--project AGT] [--since YYYY-MM-DD] [--until YYYY-MM-DD] [--out file.json]

Run it on the machine that holds the Task Server data directory. It opens
two SQLite files read-only and writes nothing next to them:

- model-calls.sqlite (task-server/ModelCalls/ModelCallSchema.cs):
  model_call(card, task_id, run) and model_call_revision(kind, model,
  reasoning_level, fresh_input, cached_input, output, total_tokens,
  usd_nanos), with model_call_price_repair for repriced calls;
- task-server.db (task-server/TaskServerStore.cs and the review stores):
  tasks(task_key, body), runs(task_id, started_at, finished_at),
  review_attempts(task_id, attempt_number, outcome) and
  integration_commands(task_id, status, updated_at).

The second argument is the output of git_card_census.py. It supplies the
delivered change size per card key. A card counts as accepted when it has
an integration unit in git inside the window.

A card's model is the coding model with the largest priced share of its
coding calls; its effort is the reasoning level with the largest share of
that model. A card whose leading model has less than 80 percent of the
coding spend is reported as "mixed". Cost per accepted card is all priced
calls of the card (coding, review, planning, one-shot) divided by accepted
cards; unpriced calls are counted separately and never treated as zero.
"""
import collections
import json
import os
import sqlite3
import statistics
import sys

FAMILIES = (
    ("claude-opus-5-5", "Claude Opus 5.5"),
    ("fable-5-2", "Fable 5.2"),
    ("gpt-6.2-sol", "GPT-6.2 Sol"),
    ("gpt-6-2-sol", "GPT-6.2 Sol"),
    ("gpt-6.2-astra", "GPT-6.2 Astra"),
    ("gpt-6-2-astra", "GPT-6.2 Astra"),
)


def family(model):
    model = (model or "").lower()
    for needle, name in FAMILIES:
        if needle in model:
            return name
    return "other: " + (model or "unknown")


def band(lines):
    return "S" if lines <= 200 else ("M" if lines <= 800 else "L")


def connect(path):
    return sqlite3.connect("file:" + path + "?mode=ro&immutable=1", uri=True)


def median(values):
    return round(statistics.median(values), 2) if values else None


def mean(values):
    return round(statistics.mean(values), 2) if values else None


def main(argv):
    if len(argv) < 3:
        print(__doc__)
        return 2
    data_dir, git_census = argv[1], argv[2]
    opts = dict(zip(argv[3::2], argv[4::2]))
    project = opts.get("--project")
    with open(git_census, encoding="utf-8") as handle:
        git_rows = {r["key"]: r for r in json.load(handle)["rows"]}
    since, until = opts.get("--since"), opts.get("--until")
    accepted = {k: r for k, r in git_rows.items()
                if (since is None or r["firstIntegrated"][:10] >= since)
                and (until is None or r["firstIntegrated"][:10] <= until)}

    calls = connect(os.path.join(data_dir, "model-calls.sqlite"))
    price_repair = calls.execute(
        "SELECT 1 FROM sqlite_master WHERE type='table' AND name='model_call_price_repair'").fetchone()
    usd_expr = "r.usd_nanos"
    join = ""
    if price_repair:
        join = ("LEFT JOIN model_call_price_repair p ON p.call_id = r.call_id "
                "AND p.usage_revision = r.revision AND p.price_revision = r.current_price_revision")
        usd_expr = "COALESCE(p.usd_nanos, r.usd_nanos)"
    query = ("SELECT c.card, r.kind, r.model, r.reasoning_level, COALESCE(r.fresh_input, 0), "
             "COALESCE(r.cached_input, 0), COALESCE(r.output, 0), COALESCE(r.total_tokens, 0), "
             + usd_expr + " FROM model_call c JOIN model_call_revision r "
             "ON r.call_id = c.id AND r.revision = c.current_revision " + join +
             (" WHERE c.project_id = ?" if project else ""))
    per_card = collections.defaultdict(lambda: {"usd": 0.0, "unpricedCalls": 0, "calls": 0,
                                                "fresh": 0, "cached": 0, "output": 0, "total": 0,
                                                "codingUsd": collections.Counter(),
                                                "effortUsd": collections.defaultdict(collections.Counter),
                                                "kindUsd": collections.Counter()})
    for card, kind, model, effort, fresh, cached, output, total, nanos in calls.execute(
            query, (project,) if project else ()):
        if card not in accepted:
            continue
        c = per_card[card]
        c["calls"] += 1
        c["fresh"] += fresh
        c["cached"] += cached
        c["output"] += output
        c["total"] += total
        if nanos is None:
            c["unpricedCalls"] += 1
            continue
        usd = nanos / 1e9
        c["usd"] += usd
        c["kindUsd"][kind] += usd
        if kind == "coding":
            c["codingUsd"][family(model)] += usd
            c["effortUsd"][family(model)][effort or "unknown"] += usd

    tasks = connect(os.path.join(data_dir, "task-server.db"))
    meta = {}
    for task_id, key, body in tasks.execute("SELECT id, task_key, body FROM tasks"):
        if key in accepted:
            meta[task_id] = {"key": key, "briefChars": len(body or "")}
    review = collections.defaultdict(list)
    for task_id, number, outcome in tasks.execute(
            "SELECT task_id, attempt_number, outcome FROM review_attempts WHERE outcome IS NOT NULL "
            "ORDER BY task_id, attempt_number"):
        if task_id in meta:
            review[meta[task_id]["key"]].append(outcome)
    first_start = {}
    for task_id, started in tasks.execute(
            "SELECT task_id, MIN(started_at) FROM runs WHERE started_at IS NOT NULL GROUP BY task_id"):
        if task_id in meta:
            first_start[meta[task_id]["key"]] = started
    brief = {m["key"]: m["briefChars"] for m in meta.values()}

    rows = []
    for key, g in accepted.items():
        c = per_card.get(key)
        lead, share, effort = None, None, None
        if c and c["codingUsd"]:
            lead, lead_usd = c["codingUsd"].most_common(1)[0]
            share = lead_usd / sum(c["codingUsd"].values())
            effort = c["effortUsd"][lead].most_common(1)[0][0]
        outcomes = review.get(key, [])
        rows.append({
            "key": key, "kind": g["kind"], "band": band(g["changedLines"]),
            "changedLines": g["changedLines"], "files": g["files"], "runs": g["runs"],
            "briefChars": brief.get(key), "model": (lead if share is not None and share >= 0.8 else
                                                    ("mixed" if lead else None)),
            "effort": effort if share is not None and share >= 0.8 else None,
            "usd": round(c["usd"], 4) if c else None,
            "unpricedCalls": c["unpricedCalls"] if c else None,
            "tokens": {"fresh": c["fresh"], "cached": c["cached"], "output": c["output"],
                       "total": c["total"]} if c else None,
            "usdByKind": {k: round(v, 4) for k, v in c["kindUsd"].items()} if c else None,
            "reviewAttempts": len(outcomes),
            "firstReviewPass": (outcomes[0] == "Pass") if outcomes else None,
            "firstRunStart": first_start.get(key), "integrated": g["firstIntegrated"],
        })

    groups = collections.defaultdict(list)
    for r in rows:
        if r["kind"] == "code" and r["model"]:
            groups[(r["model"], r["effort"], r["band"])].append(r)
    table = []
    for (model, effort, b), g in sorted(groups.items(), key=lambda kv: (kv[0][0], str(kv[0][1]), kv[0][2])):
        priced = [r for r in g if r["usd"] is not None and not r["unpricedCalls"]]
        reviewed = [r for r in g if r["firstReviewPass"] is not None]
        table.append({
            "model": model, "effort": effort, "band": b, "acceptedCards": len(g),
            "fullyPricedCards": len(priced),
            "usdPerAcceptedCard": {"median": median([r["usd"] for r in priced]),
                                   "mean": mean([r["usd"] for r in priced])},
            "usdPer100ChangedLines": round(100 * sum(r["usd"] for r in priced) /
                                           max(1, sum(r["changedLines"] for r in priced)), 3) if priced else None,
            "meanRuns": mean([r["runs"] for r in g if r["runs"]]),
            "meanReviewAttempts": mean([r["reviewAttempts"] for r in reviewed]),
            "firstReviewPassShare": round(sum(r["firstReviewPass"] for r in reviewed) / len(reviewed), 3) if reviewed else None,
            "reviewedCards": len(reviewed),
            "medianTotalTokens": median([r["tokens"]["total"] for r in g if r["tokens"]]),
            "medianBriefChars": median([r["briefChars"] for r in g if r["briefChars"]]),
        })
    result = {"schemaVersion": 1, "dataDir": os.path.abspath(data_dir), "project": project,
              "window": {"since": since, "until": until}, "acceptedCards": len(accepted),
              "cardsWithLedgerCalls": sum(1 for r in rows if r["usd"] is not None),
              "cardsWithModel": sum(1 for r in rows if r["model"] and r["model"] != "mixed"),
              "mixedModelCards": sum(1 for r in rows if r["model"] == "mixed"),
              "cardsWithUnpricedCalls": sum(1 for r in rows if r["unpricedCalls"]),
              "byModelEffortBand": table, "rows": rows}
    text = json.dumps(result, indent=1, ensure_ascii=False)
    if opts.get("--out"):
        with open(opts["--out"], "w", encoding="utf-8") as handle:
            handle.write(text + "\n")
    else:
        print(text)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
