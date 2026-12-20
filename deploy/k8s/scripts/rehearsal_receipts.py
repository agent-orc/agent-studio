"""Receipt grammar and qualification checks for AGT-DEV rehearsals."""

import datetime as dt
import hashlib
import json
from pathlib import Path
import re

from deploy_tools import ScriptError, release_images

INJECTIONS = {
    "lost-sample": ("workload-W1", "hold"),
    "unknown-reader": ("workload-W2", "hold"),
    "dropped-lease": ("workload-W2", "pass"),
    "blocked-downgrade": ("workload-W3", "fail"),
}
KINDS = ("preflight", "switch", "convergence", *[f"workload-W{i}" for i in range(1, 5)],
         "canary", "retirement")
TIMINGS = ("queueSeconds", "buildSeconds", "availabilitySeconds", "convergenceSeconds")


def now():
    return dt.datetime.now(dt.timezone.utc).isoformat(timespec="milliseconds")


def instant(value):
    if not isinstance(value, str):
        raise ValueError("time must be a string")
    parsed = dt.datetime.fromisoformat(value.replace("Z", "+00:00"))
    if parsed.tzinfo is None:
        raise ValueError("time needs an offset")
    return parsed


def sha(value):
    return isinstance(value, str) and re.fullmatch(r"[0-9a-f]{40}", value) is not None


def identity(record, environment="dev"):
    release_images.validate(record, released=True)
    return {"environment": environment, "releaseId": record["release"], "commit": record["commit"],
            "digests": {key: entry["digest"] for key, entry in record["images"].items()}}


def digest(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True, separators=(",", ":"), allow_nan=False).encode()).hexdigest()


def write(path, value):
    release_images.write_atomically(path, json.dumps(value, indent=2, allow_nan=False) + "\n")


def read(path):
    with Path(path).open(encoding="utf-8") as source:
        value = json.load(source)
    require(isinstance(value, dict), "expected a JSON object")
    return value


def require(condition, reason):
    if not condition:
        raise ScriptError(reason)


def receipt(candidate, kind, injection, started, result, reason, **details):
    require(kind in KINDS and (injection == "none" or INJECTIONS.get(injection, (None,))[0] == kind),
            "invalid receipt kind or injection")
    require(result in ("pass", "hold", "fail") and bool(reason), "invalid receipt result")
    return {**candidate, "kind": kind, "injection": injection, "startedAt": started,
            "finishedAt": now(), "result": result, "reason": reason, **details}


def bound(observation, candidate, run_id, started):
    require(all(observation.get(key) == value for key, value in candidate.items()), "observation release or environment mismatch")
    require(observation.get("runId") == run_id, "observation run mismatch")
    require(instant(started) <= instant(observation["startedAt"]) <= instant(observation["finishedAt"]) <= instant(now()),
            "observation is outside this rehearsal")
    return observation


def lease_pair(first, second, *, reclaimed=False):
    for row in (first, second):
        require(bool(row["leaseId"]) and bool(row["taskKey"]) and bool(row["runnerId"])
                and type(row["fencingToken"]) is int and row["fencingToken"] > 0, "invalid lease identity")
    require(first["taskKey"] == second["taskKey"], "lease task changed")
    if reclaimed:
        require(first["leaseId"] != second["leaseId"] and second["fencingToken"] > first["fencingToken"]
                and instant(second["acquiredAt"]) >= instant(first["expiresAt"]), "lease was not reclaimed after expiry")
    else:
        require(all(first[key] == second[key] for key in ("leaseId", "runnerId", "fencingToken")), "lease authority changed")
        require(all(first.get(key) == second.get(key) for key in ("attemptId", "authorityEpoch")), "attempt authority changed")


def lease_evidence(row):
    return {key: row[key] for key in ("taskKey", "leaseId", "runnerId", "fencingToken", "attemptId", "authorityEpoch",
                                     "acquiredAt", "expiresAt", "observedAt", "outcome") if key in row}


def health(samples, expected, candidate):
    require(len(expected) >= 2 and len(expected) == len(set(expected)), "at least two distinct scheduled sample ids are required")
    ids = [sample["id"] for sample in samples]
    require(len(ids) == len(set(ids)) and set(ids) <= set(expected), "duplicate or unexpected sample")
    missing = [sample_id for sample_id in expected if sample_id not in ids]
    require(not missing, "missing health sample " + ", ".join(missing))
    for sample in samples:
        require(sample["status"] == 200 and sample["commit"] == candidate["commit"]
                and sample["releaseId"] == candidate["releaseId"], f"health or release mismatch at sample {sample['id']}")
        require(any(row["imageKey"] == "api" and pinned_ready(row, candidate) for row in sample["pods"]),
                f"candidate API digest not observed at sample {sample['id']}")


def pinned_ready(row, candidate):
    key = row["imageKey"]
    digest_value = candidate["digests"][key]
    repository = release_images.IMAGES[key][0]
    return (row["image"] == f"{repository}@{digest_value}" and row["imageId"].endswith("@" + digest_value)
            and row["ready"] is True and row["terminating"] is False)


def convergence(samples, candidate):
    require(bool(samples), "no fleet sample")
    rows = samples[-1]["pods"]
    expected = {"api", "frontend", "operations-server", "operations-agent", "runner-coding", "runner-review"}
    require({row["workload"] for row in rows} == expected and all(pinned_ready(row, candidate) for row in rows),
            "fleet convergence or retirement is incomplete")
    return rows


def baseline_comparison(baseline, measured):
    require(baseline["workload"] == measured["workload"] and baseline["requests"] == measured["requests"]
            and type(measured["requests"]) is int and measured["requests"] > 0, "workload baseline is not equivalent")
    deltas = {}
    for field in ("errors", "fatalErrors", "p95Milliseconds", "queueSeconds", "throttledSeconds"):
        before, after = baseline[field], measured[field]
        budget = baseline["budgets"][field]
        require(all(type(value) in (int, float) and 0 <= value < float("inf") for value in (before, after, budget)),
                f"invalid baseline metric {field}")
        delta = after - before
        require(delta <= budget and (field != "fatalErrors" or delta <= 0), f"{field} increased by {delta}, budget {budget}")
        deltas[field] = delta
    return deltas


def publication(value, remotes, readers):
    require(value["remote"] in remotes and sha(value["commit"]) and value["remoteHead"] == value["commit"],
            "runtime publication was not verified at the DEV Git remote")
    require(value["receiptId"] and value["result"] == "published", "runtime compatibility publication receipt missing")
    names = {reader["instance"] for reader in readers}
    require(bool(names) and set(value["readers"]) == names, "publication did not cover the observed reader cohort")
    require(all(reader["resolved"] is True for reader in readers), "publication cohort contains unresolved readers")
    return {key: value[key] for key in ("remote", "commit", "remoteHead", "receiptId", "readers", "result")}


def evaluate_w1(evidence, candidate, config):
    health(evidence["samples"], evidence["expectedSamples"], candidate)
    claim, renew, settle = (evidence[key] for key in ("claim", "renew", "settle"))
    lease_pair(claim, renew)
    lease_pair(claim, settle)
    require(instant(renew["expiresAt"]) > instant(claim["expiresAt"]), "lease renewal did not extend expiry")
    require(settle["outcome"] in ("Released", "settled") and evidence["review"]["outcome"] == "passed"
            and evidence["gate"]["outcome"] == "passed", "work did not settle through review and gate")
    published = publication(evidence["publication"], config["remotes"].values(), evidence["readers"])
    return {"errorDeltas": baseline_comparison(evidence["baseline"], evidence["measured"]),
            "readers": evidence["readers"], "claim": lease_evidence(claim), "renew": lease_evidence(renew),
            "settle": lease_evidence(settle), "publication": published}


def evaluate_w2(evidence, candidate, config):
    health(evidence["samples"], evidence["expectedSamples"], candidate)
    for name in ("review", "gate"):
        before, after = evidence[name]["before"], evidence[name]["after"]
        lease_pair(before, after)
        require(instant(before["observedAt"]) < instant(evidence["switchedAt"]) < instant(after["observedAt"])
                and after["outcome"] == "settled", f"{name} did not settle across switch")
    readers = evidence["readers"]
    require(any(row["revision"] == candidate["commit"] for row in readers)
            and any(row["revision"] != candidate["commit"] for row in readers), "mixed release readers were not observed")
    published = publication(evidence["publication"], config["remotes"].values(), readers)
    return {"readers": readers, "errorDeltas": baseline_comparison(evidence["baseline"], evidence["measured"]),
            "switchedAt": evidence["switchedAt"], "publication": published,
            "review": {key: lease_evidence(evidence["review"][key]) for key in ("before", "after")},
            "gate": {key: lease_evidence(evidence["gate"][key]) for key in ("before", "after")}}


def evaluate_w3(evidence, candidate, _config):
    health(evidence["samples"], evidence["expectedSamples"], candidate)
    for key in ("oldFormatBefore", "oldFormatAfterRestart", "oldFormatAfterRestore"):
        require(isinstance(evidence[key], dict) and bool(evidence[key]), f"missing {key} read results")
    require(evidence["oldFormatBefore"] == evidence["oldFormatAfterRestart"] == evidence["oldFormatAfterRestore"],
            "old-format reads changed after restart or restore")
    require(evidence["oldFormatBeforeJournal"] == evidence["oldFormatAfterRestartJournal"] == evidence["oldFormatAfterRestoreJournal"]
            and re.fullmatch(r"[0-9a-f]{64}", evidence["oldFormatBeforeJournal"]), "journal replay changed the recorded outcome")
    rollback = evidence["sameSchemaRollback"]
    require(rollback["fromSchema"] == rollback["toSchema"] and sha(rollback["observedCommit"])
            and rollback["observedCommit"] != candidate["commit"] and rollback["restoredCandidate"] == candidate["commit"],
            "same-schema rollback and return were not observed")
    restore = evidence["schemaAdvanceRestore"]
    require(type(restore["fromSchema"]) is int and type(restore["toSchema"]) is int
            and restore["toSchema"] > restore["fromSchema"] and restore["backupId"]
            and restore["verified"] is True and restore["restoredSchema"] == restore["fromSchema"], "schema advance restore was not verified")
    return {"oldFormatResults": evidence["oldFormatAfterRestore"], "backupId": restore["backupId"],
            "journalDigest": evidence["oldFormatAfterRestoreJournal"],
            "restoredSchema": restore["restoredSchema"], "rollbackCommit": rollback["observedCommit"]}


def evaluate_w4(evidence, candidate, config):
    routes = evidence["canaries"]
    require(bool(routes) and sorted(row["route"] for row in routes) == sorted(config["providerRoutes"]), "enabled provider route coverage is incomplete")
    for row in routes:
        require(row["meterLabel"] == "agt-dev" and row["calls"] == 1 and row["outcome"] == "passed"
                and type(row["costUsd"]) in (int, float) and 0 <= row["costUsd"] <= config["canaryMaxUsd"], "canary cap or result failed")
    require(sum(row["costUsd"] for row in routes) <= 2, "DEV canaries exceeded the combined USD 2 budget")
    stress = evidence["stress"]
    require(stress["requests"] > 0 and stress["providerCalls"] == 0 and stress["result"] == "passed", "non-billable stress failed")
    require(len(stress["samples"]) == stress["requests"] and all(row["status"] == 200 and row["commit"] == candidate["commit"]
                and row["releaseId"] == candidate["releaseId"] for row in stress["samples"]), "stress samples do not cover the exact candidate")
    require(evidence["quota"]["hold"] and evidence["quota"]["recovery"], "quota hold and recovery were not observed")
    require(evidence["access"]["prodWork"] == "rejected" and evidence["access"]["prodRepository"] == "rejected"
            and evidence["access"]["prodDeploy"] == "rejected", "DEV access refusal evidence incomplete")
    return {"errorDeltas": baseline_comparison(evidence["baseline"], evidence["measured"]), "canaries": routes}


WORKLOADS = {f"workload-W{index}": function for index, function in enumerate(
    (evaluate_w1, evaluate_w2, evaluate_w3, evaluate_w4), start=1)}
