#!/usr/bin/env python3
"""Snapshot or verify the Task Server model-call SQLite ledger."""
import argparse
import json
import os
from pathlib import Path
import sqlite3

TABLES = (
    "model_call", "model_call_revision", "model_call_price_repair", "model_call_import",
    "model_call_backfill", "codex_call_stream", "codex_call_delivery", "one_shot_execution",
    "model_call_stream_seal", "model_call_daily", "model_call_daily_coverage", "model_call_card_lifecycle", "model_call_rollup_repair",
)


def connect_read(path):
    return sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True)


def inspect(connection):
    if connection.execute("PRAGMA quick_check").fetchall() != [("ok",)]:
        raise ValueError("The ledger did not pass SQLite quick_check")
    if connection.execute("PRAGMA foreign_key_check").fetchone() is not None:
        raise ValueError("The ledger contains a broken reference")
    return {
        "schemaVersion": connection.execute("PRAGMA user_version").fetchone()[0],
        "rows": {table: connection.execute(f"SELECT COUNT(*) FROM {table}").fetchone()[0] for table in TABLES},
        "sealedBeforeMs": connection.execute("SELECT before_ms FROM model_call_seal").fetchone()[0],
        "archive": connection.execute("""
            SELECT COALESCE(SUM(responses), 0), COALESCE(SUM(known_tokens), 0), COALESCE(SUM(usd_nanos), 0)
            FROM model_call_daily
        """).fetchone(),
        "maxAcceptedSequence": connection.execute("SELECT MAX(through_sequence) FROM codex_call_stream").fetchone()[0],
        "erasureFences": connection.execute("SELECT COUNT(*) FROM model_call_project_erasure").fetchone()[0],
    }


def snapshot(source, target):
    # The destination must be a new file in an encrypted, access-controlled directory.
    # Publish it atomically only after backup and verification have succeeded.
    temporary = target.parent / f".{target.name}.{os.getpid()}.pending"
    with connect_read(source) as origin:
        with os.fdopen(os.open(temporary, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600), "wb"):
            pass
        try:
            with sqlite3.connect(temporary) as destination:
                destination.execute("PRAGMA journal_mode = DELETE")
                origin.backup(destination, pages=512)
                result = inspect(destination)
            os.link(temporary, target)
            directory = os.open(target.parent, os.O_RDONLY | os.O_DIRECTORY)
            try:
                os.fsync(directory)
            finally:
                os.close(directory)
        finally:
            temporary.unlink()
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("--copy", type=Path, help="Create a verified SQLite snapshot at a new path")
    args = parser.parse_args()
    if args.copy:
        result = snapshot(args.source, args.copy)
    else:
        with connect_read(args.source) as connection:
            connection.execute("BEGIN")
            result = inspect(connection)
    print(json.dumps(result, indent=2))


if __name__ == "__main__":
    main()
