"""Release-bound PROD qualification from the DEV controller's retained observations."""

import datetime as dt
import re

import rehearsal_receipts as proof

MAX_GAP = dt.timedelta(seconds=90)
DWELL = dt.timedelta(hours=24)
METRICS = ("errorRate", "p95Milliseconds", "queueSeconds", "throttledSeconds", "workerCapacityDeficit")
BLOCKERS = ("fatalStartupOrReplay", "catalogMiss", "publishRefusal", "repeatedServiceError",
            "droppedWork", "unexpectedLeaseLoss", "failedSettlement", "stuckQueue")


def metrics_green(observation, identity):
    """The operator's telemetry collector supplies measured like-load comparisons."""
    try:
        proof.require(all(observation[key] == identity[key] for key in identity), "telemetry identity changed")
        proof.require(all(observation["blockers"][key] is False for key in BLOCKERS), "blocking runtime signal")
        baseline, measured = observation["baseline"], observation["measured"]
        proof.require(baseline["workload"] == measured["workload"] and bool(measured["workload"])
                      and type(measured["requests"]) is int and measured["requests"] > 0
                      and baseline["requests"] == measured["requests"],
                      "telemetry load differs from baseline")
        for field in METRICS:
            before, after, budget = baseline[field], measured[field], baseline["budgets"][field]
            proof.require(all(type(value) in (float, int) and 0 <= value < float("inf")
                              for value in (before, after, budget)) and after - before <= budget,
                          f"telemetry budget exceeded: {field}")
        return True
    except (proof.ScriptError, KeyError, TypeError, ValueError):
        return False


def record_sample(deployment, started, smoke, retirement, telemetry, flux_ready):
    identity = proof.identity(deployment["release"])
    # The sample belongs to this deployment even if it is red. A later deployment
    # starts with a new list and cannot inherit an earlier qualification clock.
    sample = {**identity, "at": started, "health": smoke["result"] == "pass",
              "readersReady": retirement == "pass", "converged": flux_ready,
              "runtimeGreen": metrics_green(telemetry, identity)}
    if sample["runtimeGreen"]:
        sample["baselineSha256"] = proof.digest(telemetry["baseline"])
    samples = deployment.setdefault("promotionSamples", [])
    samples.append(sample)
    cutoff = proof.instant(started) - dt.timedelta(hours=26)
    deployment["promotionSamples"] = [row for row in samples if proof.instant(row["at"]) >= cutoff]


def qualify(directory, now):
    state = proof.read(directory / "delivery.json")
    live = state["live"]
    proof.require(state["environment"] == "dev" and state["pending"] is None and live
                  and live["operation"] == "switch" and live["phase"] == "live", "DEV release is not settled")
    identity = proof.identity(live["release"])
    wave_dir = directory / "waves" / identity["commit"]
    candidate = proof.read(wave_dir / "candidate.json")
    wave = proof.read(wave_dir / "wave.json")
    proof.require(candidate["wave"] == wave and wave["commit"] == identity["commit"]
                  and bool(wave["runId"]) and candidate["release"] == live["release"]
                  and candidate["artifactSha256"] == proof.digest(live["release"])
                  and proof.read(wave_dir / "release-images.json") == live["release"],
                  "exact green release record is unavailable or changed")
    switched = proof.instant(live["switchedAt"])
    latest = {}
    for row in live["receipts"]:
        if row.get("injection") == "none":
            latest[row["kind"]] = row
    for kind in ("switch", "convergence", *proof.WORKLOADS, "canary", "retirement"):
        row = latest.get(kind, {})
        proof.require(row.get("result") == "pass" and all(row.get(key) == value for key, value in identity.items())
                      and switched <= proof.instant(row["finishedAt"]) <= now, f"missing or red {kind} receipt")
    journals = live.get("qualificationJournals", [])
    proof.require(bool(journals), "DEV rehearsal is missing")
    digest = journals[-1]
    proof.require(re.fullmatch(r"[a-f0-9]{64}", digest), "invalid rehearsal journal identity")
    journal = proof.read(directory / "qualifications" / (digest + ".json"))
    proof.require(proof.digest(journal) == digest and journal["candidate"] == identity
                  and journal["qualificationPassed"] is True and journal["isolationPassed"] is True,
                  "DEV rehearsal is held or mismatched")
    for injection, (kind, result) in proof.INJECTIONS.items():
        proof.require(any(row["kind"] == kind and row["injection"] == injection and row["result"] == result
                          and row.get("observationSha256")
                          and all(row.get(key) == value for key, value in identity.items())
                          for row in journal["receipts"]), f"missing checked {injection} drill")
    admitted = max(switched, proof.instant(latest["canary"]["finishedAt"]),
                   proof.instant(latest["convergence"]["finishedAt"]))
    started = previous = None
    failed_health = False
    baseline = None
    for sample in live.get("promotionSamples", []):
        at = proof.instant(sample["at"])
        if at < admitted:
            continue
        proof.require(at <= now and (previous is None or at > previous), "invalid soak sample time")
        if previous is None or at - previous > MAX_GAP:
            started = None
            failed_health = False
        previous = at
        if not all(sample.get(key) == value for key, value in identity.items()) or not all(
                sample.get(key) is True for key in ("readersReady", "converged", "runtimeGreen")) \
                or not re.fullmatch(r"[a-f0-9]{64}", sample.get("baselineSha256", "")):
            started = None
            failed_health = False
        elif sample.get("health") is True:
            if baseline != sample.get("baselineSha256"):
                started = None
                baseline = sample.get("baselineSha256")
            started = started or at
            failed_health = False
        elif failed_health:
            started = None
        else:
            failed_health = True
    proof.require(previous is not None and now - previous <= MAX_GAP and started is not None
                  and not failed_health and previous - started >= DWELL,
                  "24 continuous hours of qualified DEV soak are required")
    return {**identity, "deployment": live["commit"], "qualificationSha256": digest,
            "soakStartedAt": started.isoformat(), "soakFinishedAt": previous.isoformat()}
