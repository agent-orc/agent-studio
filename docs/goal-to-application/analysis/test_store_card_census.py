#!/usr/bin/env python3
"""Self-test for store_card_census.py on synthetic stores (AGT-5014).

Usage: python3 -I test_store_card_census.py
Builds throwaway SQLite files with the column names of the real schemas
(task-server/ModelCalls/ModelCallSchema.cs, task-server/TaskServerStore.cs,
task-server/TaskServerReviewStore.cs) in a temporary directory and checks
the per-model aggregation. It reads no Studio data.
"""
import json
import os
import sqlite3
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))


def build(root):
    calls = sqlite3.connect(os.path.join(root, "model-calls.sqlite"))
    calls.executescript("""
        CREATE TABLE model_call (id TEXT PRIMARY KEY, workspace_id TEXT, project_id TEXT, fingerprint TEXT,
            task_id TEXT, card TEXT, run INTEGER, ordinal INTEGER, happened_at_ms INTEGER, current_revision INTEGER);
        CREATE TABLE model_call_revision (call_id TEXT, revision INTEGER, received_ms INTEGER, kind TEXT, model TEXT,
            reasoning_level TEXT, service_tier TEXT, prompt_tokens INTEGER, fresh_input INTEGER, cached_input INTEGER,
            output INTEGER, reasoning INTEGER, total_tokens INTEGER, price_status TEXT, usd_nanos INTEGER,
            price_evidence TEXT, current_price_revision INTEGER);
        CREATE TABLE model_call_price_repair (call_id TEXT, usage_revision INTEGER, price_revision INTEGER,
            received_ms INTEGER, actor_id TEXT, catalog_revision TEXT, price_status TEXT, usd_nanos INTEGER,
            price_evidence TEXT);
    """)
    rows = [
        ("c1", "AGT-1", 1, "coding", "gpt-6.2-sol", "medium", 1_500_000_000, None),
        ("c2", "AGT-1", 1, "review", "claude-opus-5-5", "medium", 500_000_000, None),
        ("c3", "AGT-2", 1, "coding", "gpt-6.2-sol", "medium", 2_000_000_000, 2),
        ("c4", "AGT-3", 1, "coding", "claude-opus-5-5", "high", 9_000_000_000, None),
        ("c5", "AGT-3", 2, "coding", "claude-opus-5-5", "high", None, None),
    ]
    for cid, card, run, kind, model, effort, nanos, repriced in rows:
        calls.execute("INSERT INTO model_call VALUES (?,?,?,?,?,?,?,?,?,1)",
                      (cid, "w", "AGT", "f", "t-" + card, card, run, 0, 0))
        calls.execute("INSERT INTO model_call_revision VALUES (?,1,0,?,?,?,NULL,0,10,90,5,0,105,?,?,NULL,?)",
                      (cid, kind, model, effort, "priced" if nanos else "unpriced", nanos, repriced))
        if repriced:
            calls.execute("INSERT INTO model_call_price_repair VALUES (?,1,?,0,'a','r','priced',?,NULL)",
                          (cid, repriced, 3_000_000_000))
    calls.commit()
    tasks = sqlite3.connect(os.path.join(root, "task-server.db"))
    tasks.executescript("""
        CREATE TABLE tasks (id TEXT PRIMARY KEY, project_id TEXT, task_key TEXT, title TEXT, body TEXT,
            state TEXT, version INTEGER, created_at TEXT, updated_at TEXT);
        CREATE TABLE runs (id TEXT PRIMARY KEY, task_id TEXT, status TEXT, runner_id TEXT, fence INTEGER,
            created_at TEXT, started_at TEXT, finished_at TEXT);
        CREATE TABLE review_attempts (id TEXT PRIMARY KEY, subject_id TEXT, task_id TEXT, attempt_number INTEGER,
            status TEXT, outcome TEXT, created_at TEXT);
    """)
    for key, body in (("AGT-1", "x" * 1200), ("AGT-2", "y" * 2400), ("AGT-3", "z" * 3000)):
        tasks.execute("INSERT INTO tasks VALUES (?,?,?,?,?,?,1,'','')", ("t-" + key, "AGT", key, key, body, "done"))
        tasks.execute("INSERT INTO runs VALUES (?,?,'done',NULL,1,'',?,NULL)", ("r-" + key, "t-" + key, "2026-12-01T08:00:00Z"))
    for i, (key, n, outcome) in enumerate((("AGT-1", 1, "Pass"), ("AGT-2", 1, "ProductFailure"),
                                           ("AGT-2", 2, "Pass"), ("AGT-3", 1, "Pass"))):
        tasks.execute("INSERT INTO review_attempts VALUES (?,?,?,?,'reported',?,'')", ("a%d" % i, "s", "t-" + key, n, outcome))
    tasks.commit()
    census = {"rows": [
        {"key": "AGT-1", "kind": "code", "changedLines": 120, "files": 3, "runs": 1, "firstIntegrated": "2026-12-01T10:00:00Z"},
        {"key": "AGT-2", "kind": "code", "changedLines": 150, "files": 4, "runs": 2, "firstIntegrated": "2026-12-02T10:00:00Z"},
        {"key": "AGT-3", "kind": "code", "changedLines": 1200, "files": 30, "runs": 2, "firstIntegrated": "2026-12-03T10:00:00Z"},
    ]}
    path = os.path.join(root, "git-census.json")
    with open(path, "w", encoding="utf-8") as handle:
        json.dump(census, handle)
    return path


def main():
    with tempfile.TemporaryDirectory() as root:
        census = build(root)
        out = subprocess.run([sys.executable, "-I", os.path.join(HERE, "store_card_census.py"), root, census,
                              "--project", "AGT"], check=True, capture_output=True, text=True).stdout
    result = json.loads(out)
    table = {(r["model"], r["effort"], r["band"]): r for r in result["byModelEffortBand"]}
    sol = table[("GPT-6.2 Sol", "medium", "S")]
    assert sol["acceptedCards"] == 2, sol
    assert sol["usdPerAcceptedCard"]["mean"] == 2.5, sol  # AGT-1: 1.5 + 0.5; AGT-2: repriced 3.0
    assert sol["firstReviewPassShare"] == 0.5, sol
    opus = table[("Claude Opus 5.5", "high", "L")]
    assert opus["acceptedCards"] == 1 and opus["fullyPricedCards"] == 0, opus  # one unpriced call
    assert result["cardsWithUnpricedCalls"] == 1, result
    print("store_card_census self-test passed")


if __name__ == "__main__":
    main()
