"""Exact deploy-plan inputs for the networked coordinator."""

import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import re
import stat


class DeployError(Exception):
    pass


def private_json(path, *, private_directory=False):
    if not path:
        raise DeployError("unverified: a private plan and exact operator approval are required")
    with Path(path).open("rb") as stream:
        mode = os.fstat(stream.fileno())
        forbidden = 0o022 if private_directory else 0o077
        if not stat.S_ISREG(mode.st_mode) or mode.st_uid != os.geteuid() or mode.st_mode & forbidden:
            raise DeployError("plan and approval files must be owned by the operator and private")
        payload = stream.read()
    return json.loads(payload), hashlib.sha256(payload).hexdigest()


def hex_value(value, length):
    return isinstance(value, str) and re.fullmatch(r"[a-f0-9]{%d}" % length, value) is not None


def identifier(value):
    return isinstance(value, str) and re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._:-]{0,127}", value) is not None


def require(result, key, expected):
    if not isinstance(result, dict) or result.get(key) != expected:
        raise DeployError(f"expected {key}={expected!r}")


def load_plan(args, manifest, state, check_plan, parse_utc, now, plan, plan_digest, approval=None):
    if approval is None:
        approval, _ = private_json(args.approval)
    require(approval, "planSha256", plan_digest)
    require(approval, "switch", True)
    if approval["switch"] is not True or type(approval.get("rollback")) is not bool:
        raise DeployError("exact approval requires a switch and an explicit rollback decision")
    expiry = check_plan(plan, state["commit"])
    gaps = plan.get("evidenceGaps")
    if gaps != []:
        details = ", ".join(item for item in gaps if identifier(item)) if isinstance(gaps, list) else ""
        raise DeployError("unverified operator plan" + (f": {details}" if details else ""))
    request = plan.get("operatorRequest")
    if not isinstance(request, dict) or not identifier(plan.get("id")) or not identifier(request.get("requestId")):
        raise DeployError("unverified: the plan needs one named operator request")
    require(request, "manifestSha256", state["manifestSha256"])
    environment = manifest.get("targetEnvironment")
    if not identifier(environment):
        raise DeployError("unverified: manifest targetEnvironment is required")
    require(request, "environment", environment)
    if not identifier(request.get("runnerMode")):
        raise DeployError("unverified: expected runner mode is required")
    seconds = request.get("healthDeadlineSeconds")
    if type(seconds) is not int or not 1 <= seconds <= 600:
        raise DeployError("unverified: health deadline must be between 1 and 600 seconds")

    candidate = request.get("candidate")
    require(candidate, "commit", state["commit"])
    for key in ("apiImage", "webImage"):
        if not isinstance(candidate.get(key), str) or not re.fullmatch(r"[^\s@]+@sha256:[a-f0-9]{64}", candidate[key]):
            raise DeployError(f"unverified: candidate {key} must be pinned")
    baseline = request.get("liveIdentities")
    if not isinstance(baseline, dict) or set(baseline) != {host["id"] for host in manifest["hosts"]}:
        raise DeployError("unverified: live identities must cover the manifest hosts")
    server = next(host for host in manifest["hosts"] if host["role"] == "server")
    rollback = request.get("rollbackCommit")
    if not hex_value(rollback, 40) or rollback == state["commit"]:
        raise DeployError("unverified: exact distinct rollback commit is required")
    require(baseline[server["id"]], "commit", rollback)

    def receipt(name):
        item = request.get(name)
        checked = parse_utc(item.get("checkedAtUtc")) if isinstance(item, dict) else None
        if checked is None or not now - dt.timedelta(hours=2) <= checked <= now \
                or item.get("source") != "observed" or not hex_value(item.get("logDigest"), 64):
            raise DeployError(f"unverified: fresh observed {name} receipt is required")
        return item

    verification = receipt("verification")
    require(verification, "commit", state["commit"])
    require(verification, "outcome", "passed")
    if not hex_value(verification.get("planDigest"), 64):
        raise DeployError("unverified: clean verification plan digest is required")
    startup = receipt("preflight")
    require(startup, "candidate", candidate)
    require(startup, "environment", environment)
    require(startup, "hostId", server["id"])
    if startup.get("result") != "healthy" or type(startup.get("exitCode")) is not int or startup["exitCode"] != 0 \
            or type(startup.get("seconds")) is not int or startup["seconds"] < 0:
        raise DeployError("startup preflight failed")

    state.update(planId=plan["id"], planSha256=plan_digest, planExpiresAtUtc=expiry,
                 rollbackApproved=approval["rollback"])
    return request
