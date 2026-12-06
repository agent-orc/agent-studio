#!/usr/bin/env python3
"""Validate the H11 study receipt offline. This script never invokes Codex."""
import json
import sys
from datetime import datetime
from pathlib import Path

# Order matters. C is an independently enrolled home inside a fresh container.
STEPS = (
    ("baseline-a", "a", "accepted"),
    ("baseline-b", "b", "accepted"),
    ("refresh-a", "a", "accepted"),
    ("peer-after-refresh", "b", "accepted"),
    ("fresh-canary", "c", "accepted"),
    ("cancel-login-a", "a", "cancelled-preserved"),
    ("drain-a", "a", "settled"),
    ("revoke-a", "a", "provider-revoked"),
    ("target-after-revoke", "a", "provider-denied"),
    ("peer-after-revoke", "b", "accepted"),
    ("cleanup", "all", "clean"),
)
OTHER_OUTCOMES = {
    "auth-denied", "quota-limited", "timed-out", "unsupported",
    "inconclusive", "local-signout-only", "cleanup-pending", "skipped",
}
MAX_RECEIPT_BYTES = 16384


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def fields(record, names):
    require(type(record) is dict and record.keys() == set(names.split()),
            "Unexpected or missing receipt fields")


def unique_fields(pairs):
    result = dict(pairs)
    require(len(result) == len(pairs), "Duplicate receipt field")
    return result


def number(value, low, high):
    return type(value) is int and low <= value <= high


def utc(value):
    require(type(value) is str and len(value) == 20, "Expected a UTC timestamp")
    try:
        return datetime.strptime(value, "%Y-%m-%dT%H:%M:%SZ")
    except ValueError:
        raise ValueError("Invalid UTC timestamp") from None


def evaluate(receipt):
    fields(receipt, "schema provider approval isolation steps")
    require(type(receipt["schema"]) is int and receipt["schema"] == 1
            and receipt["provider"] == "codex", "Expected H11 Codex receipt v1")
    steps = receipt["steps"]
    require(type(steps) is list and len(steps) <= len(STEPS), "Invalid step count")
    if receipt["approval"] is None:
        require(not steps and receipt["isolation"] is None,
                "Observations require recorded owner approval")
        return "awaiting-owner"

    approval = receipt["approval"]
    fields(approval, "owner_receipt window_start window_end request_limit")
    require(number(approval["owner_receipt"], 1, 999999)
            and number(approval["request_limit"], 1, 12), "Invalid approval or request limit")
    start, end = utc(approval["window_start"]), utc(approval["window_end"])
    require(start < end, "Invalid study window")

    isolation = receipt["isolation"]
    fields(isolation, "a_machine b_machine c_machine private_native_homes fresh_c")
    require(all(number(isolation[key], 1, 3) for key in ("a_machine", "b_machine", "c_machine"))
            and isolation["a_machine"] != isolation["b_machine"]
            and isolation["private_native_homes"] is True and type(isolation["fresh_c"]) is bool,
            "Isolation evidence is incomplete")

    last_time, calls, complete = start, 0, True
    for row, (stage, context, expected) in zip(steps, STEPS):
        fields(row, "stage context utc outcome generation window requests")
        require(row["stage"] == stage and row["context"] == context,
                "Unexpected study step or context")
        when = utc(row["utc"])
        outcome = row["outcome"]
        require(type(outcome) is str and (outcome == expected or outcome in OTHER_OUTCOMES
                or (stage == "target-after-revoke" and outcome == "accepted")
                or (stage == "cancel-login-a" and outcome == "cancelled-changed")),
                "Unexpected study outcome")
        require(number(row["requests"], 0, 12), "Invalid provider request count")
        require(last_time <= when and (when <= end or
                (row["requests"] == 0 and (stage == "cleanup" or outcome == "skipped"))),
                "Observation outside chronology or approved window")
        last_time = when
        if when > end:
            complete = False
        calls += row["requests"]
        require(calls <= approval["request_limit"], "Approved provider request limit exceeded")

        if outcome in ("accepted", "provider-denied"):
            require(row["requests"] > 0, "Provider outcome requires a charged probe")
        if outcome == "skipped":
            require(not complete and row["requests"] == 0, "Cannot skip an active study step")
        if outcome in ("accepted", "provider-denied", "cancelled-preserved",
                       "cancelled-changed", "provider-revoked"):
            require(number(row["generation"], 1, 999999) and number(row["window"], 1, 999999),
                    "Expected opaque generation and canonical window aliases")
        else:
            require(row["generation"] is None and row["window"] is None,
                    "Aliases are only accepted for a known binding observation")
        complete &= outcome == expected

    if not complete:
        return "observed-no-go"
    if len(steps) < len(STEPS):
        return "incomplete"

    if not isolation["fresh_c"]:
        return "fresh-canary-isolation-inconclusive"
    windows = {row["window"] for row in steps if row["window"] is not None}
    if len(windows) != 1:
        return "account-window-mismatch"
    generations = {row["stage"]: row["generation"] for row in steps}
    refreshed = generations["refresh-a"]
    if refreshed == generations["baseline-a"] or any(
        generations[stage] != refreshed
        for stage in ("cancel-login-a", "revoke-a", "target-after-revoke")
    ):
        return "refresh-lineage-inconclusive"
    peer = generations["baseline-b"]
    if peer in {generations["baseline-a"], refreshed}:
        return "host-lineage-inconclusive"
    if any(generations[stage] != peer for stage in ("peer-after-refresh", "peer-after-revoke")):
        return "peer-lineage-inconclusive"
    if generations["fresh-canary"] in {generations["baseline-a"], refreshed, peer}:
        return "fresh-canary-lineage-inconclusive"
    return "candidate-native-sessions"


def main():
    if len(sys.argv) != 2:
        print("Usage: python3 scripts/codex-session-study.py RECEIPT.json", file=sys.stderr)
        return 2
    try:
        with Path(sys.argv[1]).open("rb") as stream:
            data = stream.read(MAX_RECEIPT_BYTES + 1)
        require(len(data) <= MAX_RECEIPT_BYTES, "Receipt is too large")
        try:
            receipt = json.loads(data, object_pairs_hook=unique_fields)
        except (UnicodeError, json.JSONDecodeError, RecursionError):
            raise ValueError("Invalid receipt JSON") from None
        verdict = evaluate(receipt)
    except OSError:
        print("Receipt unavailable", file=sys.stderr)
        return 2
    except ValueError as exc:
        print(str(exc), file=sys.stderr)
        return 2
    print(verdict)
    return 0 if verdict == "candidate-native-sessions" else 1


if __name__ == "__main__":
    sys.exit(main())
