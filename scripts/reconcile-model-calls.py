#!/usr/bin/env python3
"""Stage sanitized Model Calls evidence and compare two replays of a fixed window."""
import argparse
from collections import Counter
import csv
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import re
from urllib.parse import quote, urlencode, urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener

SOURCES = ("bus", "card", "team-member", "one-shot", "chat", "review", "selection", "session", "pipeline", "legacy-report")


def digest(*values):
    return hashlib.sha256(json.dumps(values, separators=(",", ":"), sort_keys=True).encode()).hexdigest()


def millis(value):
    if isinstance(value, int):
        return value
    stamp = datetime.fromisoformat(value)
    return int(stamp.replace(tzinfo=stamp.tzinfo or timezone.utc).timestamp() * 1000)


def get(row, key):
    return row.get(key, row.get(key[:1].upper() + key[1:]))


def model_id(value):
    if isinstance(value, str) and re.fullmatch(r"[a-z0-9][a-z0-9._-]{0,63}", value.lower()):
        return value.lower()
    return None


def fact(source, identity, at, model, unit, counters=(None, None, None, None), evidence="unlinked", partition=None, total=None):
    if any(n is not None and (type(n) is not int or n < 0 or n > 100_000_000_000) for n in (*counters, total)):
        raise ValueError("Invalid counters")
    stored_source = "persona" if source == "team-member" else source
    return dict(source=source, sourceKey=digest("model-call-backfill-v1", stored_source, identity),
                atMs=millis(at), model=model_id(model), partitionKey=partition, evidence=evidence, unit=unit,
                fresh=counters[0], cached=counters[1], cacheWrite=counters[2], output=counters[3], reportedTotal=total)


def counters(row):
    # The legacy readers have source-specific normalization for ambiguous old
    # OpenAI rows. Preserve unknown fresh input if the split cannot be proved.
    fresh = get(row, "inputTokens")
    cached = get(row, "cacheReadTokens")
    model = model_id(get(row, "model"))
    if get(row, "inputIncludesCached") is None and (model or "").startswith(("gpt-", "o1", "o3", "o4")):
        fresh = None
    write = get(row, "cacheCreationTokens")
    if write is None:
        write = get(row, "cacheWriteTokens")
    return fresh, cached, write, get(row, "outputTokens")


def native_facts(source, row, name, project_names):
    if source == "card":
        card = get(row, "id")
        summary = get(row, "tokenSummary") or {}
        entries = get(summary, "entries") or []
        if not entries and card and get(summary, "lastUpdate"):
            yield fact(source, [card, "summary"], get(summary, "lastUpdate"), get(summary, "lastModel"),
                       "receipt", counters(summary))
        for entry in entries:
            at = get(entry, "ts")
            if card and at:
                token_counts = counters(entry)
                identity = [card, at, get(entry, "participantId"), get(entry, "model"), token_counts]
                yield fact(source, identity, at, get(entry, "model"), "receipt", token_counts)
    elif source in ("bus", "chat"):
        if row.get("kind") != "token-usage" or row.get("project") not in project_names:
            return
        usage = row.get("tokens") or {}
        model = usage.get("model")
        fresh = usage.get("input")
        if usage.get("inputIncludesCached") is None and (model_id(model) or "").startswith(("gpt-", "o1", "o3", "o4")):
            fresh = None
        yield fact(source, row["id"], row["createdAt"], model, "turn" if source == "chat" else "receipt",
                   (fresh, usage.get("cacheRead"), usage.get("cacheWrite"), usage.get("output")))
    elif source == "selection":
        if row.get("project") in project_names:
            yield fact(source, row["id"], row["at"], (row.get("to") or {}).get("model"),
                       "selection", evidence="routing")
    elif source == "one-shot":
        if row.get("project") in project_names:
            # The legacy recorder has no event ID. The retained shard and line
            # identity preserve distinct equal receipts within that shard.
            yield fact(source, name, row["ts"], row.get("model"), "turn", counters(row))
    elif source == "team-member":
        for receipt in row.get("receipts", [row]):
            if receipt.get("project") in project_names:
                yield fact(source, receipt["key"], receipt["createdAtUtc"], receipt.get("model"),
                           "receipt", counters(receipt))
    elif source == "review":
        for control in row.get("controls", []):
            for index, usage in enumerate(control.get("usage") or [None]):
                identity = [row["attemptId"], row["deliverySha"], control["stepId"], control.get("aspect"),
                            control.get("startedAt"), control["finishedAt"], index]
                if usage:
                    counts = list(counters(usage))
                    if usage.get("inputIncludesCached") is True:
                        raw = usage.get("inputTokens")
                        counts[0] = raw - counts[1] if raw is not None and counts[1] is not None else None
                    yield fact(source, identity, control["finishedAt"], usage.get("model"), "aspect", counts)
                elif control["kind"] == "process-span":
                    yield fact(source, identity, control["finishedAt"], None, "process-span")
                else:
                    yield fact(source, identity, control["finishedAt"], None, "aspect")
    elif source == "session":
        usage = (row.get("payload") or {}).get("usage") or {}
        response = (row.get("payload") or {}).get("response_id")
        if row.get("type") == "token_usage_record" and response:
            prompt, cached = usage.get("input_tokens"), usage.get("cached_input_tokens")
            write = usage.get("cache_write_tokens")
            fresh = prompt - cached if prompt is not None and cached is not None and write == 0 else None
            yield fact(source, response, row["timestamp"], usage.get("model"), "response",
                       (fresh, cached, write, usage.get("output_tokens")))
    elif source == "pipeline":
        yield fact(source, row["id"], row["finishedAt"], row.get("model"), "run", counters(row))
    else:
        yield fact(source, row["id"], row["at"], row.get("model"), "report", counters(row), "comparison",
                   total=row.get("totalTokens"))


def rows(path):
    if path.suffix == ".json":
        yield 1, json.loads(path.read_text(encoding="utf-8-sig"))
    else:
        with path.open(encoding="utf-8-sig") as file:
            for index, line in enumerate(file, 1):
                if line.strip():
                    try:
                        yield index, json.loads(line)
                    except json.JSONDecodeError:
                        yield index, None


def prepare(args, start, end):
    facts = {}
    files = Counter()
    failures = Counter()

    def add(row):
        if not start <= row["atMs"] < end:
            return
        key = (row["source"], row["sourceKey"])
        if key in facts and facts[key] != row:
            raise ValueError(f"{row['source']} has conflicting facts for one source key")
        facts[key] = row

    for source, path in args.source:
        files[source] += 1
        try:
            for index, row in rows(path):
                try:
                    records = list(native_facts(source, row, (path.name, index), set(args.project_name)))
                except (KeyError, TypeError, AttributeError, ValueError):
                    failures[source] += 1
                    continue
                for record in records:
                    add(record)
        except (OSError, KeyError, TypeError, json.JSONDecodeError):
            failures[source] += 1

    # Only the published night importer may promote this provisional CSV to
    # response detail. This copy is a comparison source with preserved gaps.
    if args.night_csv:
        files["session"] += 1
        with args.night_csv.open(encoding="utf-8", newline="") as file:
            for row in csv.DictReader(file):
                add(fact("session", ["agt-4375", row["card"], row["cli_run"], row["response_in_turn"]],
                         row["utc"], None, "response",
                         (None, int(row["cached_input"]), None, int(row["output"]))))
    if args.night_measurements:
        snapshot = json.loads(args.night_measurements.read_bytes())
        for source in ("review", "pipeline", "legacy-report"):
            files[source] += 1
        for card in snapshot["cards"]:
            for review in card["review"]:
                if review["ts"]:
                    add(fact("review", ["agt-4375", card["key"], review["number"]], review["ts"], None, "receipt",
                             total=review["tokens"]))
            for pipeline in card["pipeline"]:
                if pipeline["start"]:
                    for step, total in pipeline["steps"].items():
                        add(fact("pipeline", ["agt-4375", card["key"], pipeline["attempt"], step],
                                 pipeline["start"], None, "run", total=total))
            if card["mode"] == "coding":
                for run in card["runs"]:
                    if run["cli_usage"] is None or not run["start"]:
                        continue
                    prompt, cached, output = run["cli_usage"]
                    if 0 <= cached <= prompt:
                        add(fact("legacy-report", ["agt-4375", card["key"], run["n"]], run["start"],
                                 run["model"], "report", (prompt - cached, cached, None, output),
                                 "comparison", total=prompt + output))
    if args.verified:
        fields = set(fact("bus", "", start, None, "receipt"))
        for _, row in rows(args.verified):
            if row.keys() - fields:
                raise ValueError("Verified input must contain only backfill contract fields")
            add(row)

    coverage = {source: {"files": files[source], "readOrRecordErrors": failures[source]} for source in SOURCES}
    print(json.dumps({"inputCoverage": coverage, "facts": len(facts)}))
    return sorted(facts.values(), key=lambda row: (row["source"], row["sourceKey"]))


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def replay(args, start, end):
    target = urlsplit(args.server)
    if (target.scheme != "https" and not (target.scheme == "http" and target.hostname in {"localhost", "127.0.0.1", "::1"})
            or target.username or target.password or target.query or target.fragment or not target.netloc):
        raise ValueError("Use an HTTPS or loopback HTTP Task Server URL")
    root = f"{args.server.rstrip('/')}/api/v1/management/model-calls/{quote(args.project, safe='')}/backfill"
    headers = {"Authorization": f"Bearer {os.environ['MODEL_CALL_IMPORT_TOKEN']}",
               "Content-Type": "application/json", "X-Task-Protocol-Version": "2", "X-Task-Client-Version": "1.0.0"}
    client = build_opener(NoRedirect())
    snapshots = []
    acknowledgements = []
    for _ in range(2):
        counts = Counter()
        batch = []

        def send():
            with client.open(Request(root, json.dumps({"facts": batch}).encode(), headers), timeout=120) as ack:
                counts.update(json.load(ack))
            batch.clear()

        for _, row in rows(args.snapshot):
            if row is None:
                raise ValueError("The snapshot contains invalid JSON")
            batch.append(row)
            if len(batch) == 1_000:
                send()
        if batch:
            send()
        query = urlencode({"fromMs": start, "untilMs": end})
        with client.open(Request(f"{root}?{query}", headers=headers), timeout=120) as result:
            snapshots.append(json.load(result))
        acknowledgements.append(dict(counts))

    print(json.dumps({"replays": acknowledgements, "unchanged": snapshots[0] == snapshots[1],
                      "audit": snapshots[1]}, indent=2))
    if snapshots[0] != snapshots[1] or acknowledgements[1].get("inserted", 0):
        raise SystemExit("Replay changed the audit. Check concurrent live writes and source mutations.")


def source_arg(value):
    source, separator, path = value.partition("=")
    if not separator or source not in SOURCES or not path:
        raise argparse.ArgumentTypeError("Use SOURCE=PATH with a supported source")
    return source, Path(path)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    extract = commands.add_parser("prepare")
    extract.add_argument("--source", type=source_arg, action="append", default=[])
    extract.add_argument("--project-name", action="append", default=[], help="Accept this exact source project identity")
    extract.add_argument("--night-csv", type=Path)
    extract.add_argument("--night-measurements", type=Path, help="AGT-4375 measurements.json for review, pipeline and run controls")
    extract.add_argument("--verified", type=Path, help="Pre-normalized JSONL exact join evidence supplied by an authorized exporter")
    extract.add_argument("--snapshot", type=Path, required=True)
    upload = commands.add_parser("replay")
    upload.add_argument("--snapshot", type=Path, required=True)
    upload.add_argument("--server", required=True)
    upload.add_argument("--project", required=True)
    for command in [extract, upload]:
        command.add_argument("--from", dest="start", required=True)
        command.add_argument("--until", dest="end", required=True)
    args = parser.parse_args()
    start, end = millis(args.start), millis(args.end)
    if not 0 <= start < end <= start + 31 * 86_400_000:
        parser.error("Use a half-open window of at most 31 days")
    if args.command == "replay":
        replay(args, start, end)
    else:
        prepared = prepare(args, start, end)
        with args.snapshot.open("x", encoding="utf-8") as file:
            for row in prepared:
                file.write(json.dumps(row, separators=(",", ":")) + "\n")


if __name__ == "__main__":
    main()
