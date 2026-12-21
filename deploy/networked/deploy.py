#!/usr/bin/env python3
"""Ordered networked release runner. The local manifest supplies host commands."""

import argparse
import concurrent.futures
import datetime as dt
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import tempfile
import threading
import time
import uuid

from artifact_retry import BUILD_ARTIFACTS, build_inputs, digest, json_digest, request_journal, retry_config
from deploy_proof import DeployError, hex_value, identifier, load_plan, private_json, require
from remote_host import pinned_in, registry_repository, OPERATIONS_SERVICES
import prod_promotion

ADAPTER_ROOT = Path(__file__).resolve().parent
ADAPTER_FILES = ("host_adapter.py", "remote_host.py", "artifact_retry.py", "deploy_proof.py")

ARTIFACTS = ("api", "web", *BUILD_ARTIFACTS)
ARCHIVES = ("agent_host", "gate_worker")
ROLES = ("server", "gate", "engine", "coding", "review")
ORDER = ("drain", "task-server", "readiness", "engine", "hosts")
STEPS = (
    "build", "snapshot", "preflight", "work_state", "host_drain", "host_status", "host_resume",
    "drain", "gate_publish", "gate_verify",
    "integration_switch_window", "server_switch", "server_health", "engine_switch", "engine_health",
    "coding_install", "coding_health", "model_probe", "review_copy",
    "review_build", "review_idle", "review_recreate", "review_verify", "runtime_catalog", "resume",
)


WORK_ROLES = ("coding", "review")
READER_ROLES = ("studio", "task-server", "runner", "gate")
# AGT-5032: Studio's observed reader cohort with catalog resolution (docs/system/contracts/runtime-assets.md).
RUNTIME_READERS = ["studio-op", "get", "/api/operator/runtime-compatibility/readers", "--json"]
CLIENT_ID = re.compile(r"[A-Za-z0-9][A-Za-z0-9._:-]{0,127}")
# AGT-3647: wait for a quiet point before the window opens. A batch is cut only
# in its middle: early it would only be re-formed, late it is about to publish.
QUIET_DEFAULTS = {"deadlineSeconds": 2700, "pollSeconds": 20,
                  "batchFirstMinutes": 5, "batchLastMinutes": 5, "batchExpectedMinutes": None}
BATCH_STARTING = ("formed", "assembling", "assembled")
BATCH_FINISHING = ("green", "publishing")


def parse_utc(value):
    if not isinstance(value, str) or not value:
        return None
    try:
        parsed = dt.datetime.fromisoformat(value.replace("Z", "+00:00"))
    except ValueError:
        return None
    return parsed if parsed.tzinfo is not None else None


def quiet_policy(manifest):
    policy = dict(QUIET_DEFAULTS)
    policy.update(manifest.get("quietPoint") or {})
    for key in ("deadlineSeconds", "pollSeconds", "batchFirstMinutes", "batchLastMinutes"):
        if not isinstance(policy[key], (int, float)) or policy[key] < 0:
            raise DeployError(f"quietPoint.{key} must be a non-negative number")
    expected = policy["batchExpectedMinutes"]
    if expected is not None and (not isinstance(expected, (int, float)) or expected <= 0):
        raise DeployError("quietPoint.batchExpectedMinutes must be a positive number")
    return policy


def quiet_blockers(work, host_statuses, now, policy):
    """What keeps the deploy from its quiet point: a running review on a host,
    a batch in its first or last minutes, or a pending push."""
    blockers = []
    for host_id, statuses in host_statuses.items():
        for status in statuses:
            for item in status.get("running") or []:
                if isinstance(item, dict) and item.get("kind") == "review":
                    blockers.append(f"review-running {host_id}/{item.get('taskKey') or item.get('attemptId')}")
    flights = work.get("flights")
    if flights is None:
        # An adapter without flight facts keeps the strict rule: any batch blocks.
        if work.get("formedBatches") or work.get("runningGates"):
            blockers.append("formed batches or running gates block deployment: " + ", ".join(
                [*work.get("formedBatches", []), *work.get("runningGates", [])]))
    else:
        first = dt.timedelta(minutes=policy["batchFirstMinutes"])
        last = dt.timedelta(minutes=policy["batchLastMinutes"])
        expected = policy["batchExpectedMinutes"]
        for flight in flights:
            if not isinstance(flight, dict):
                blockers.append("unverified integration flight")
                continue
            name = flight.get("id", "batch")
            phase = str(flight.get("phase") or "").lower()
            if phase not in (*BATCH_STARTING, *BATCH_FINISHING, "running", "red", "paused"):
                blockers.append(f"unverified integration flight phase {name}")
                continue
            started = parse_utc(flight.get("startedAtUtc"))
            if phase in BATCH_STARTING or (phase == "running" and (started is None or now - started < first)):
                blockers.append(f"batch-starting {name}")
            elif phase in BATCH_FINISHING or (phase == "running" and expected is not None
                                               and now - started > dt.timedelta(minutes=expected) - last):
                blockers.append(f"batch-finishing {name}")
    for push in work.get("pendingPushes") or []:
        blockers.append(f"pending-push {push.get('jobId', '') if isinstance(push, dict) else push}".strip())
    return blockers


def utc():
    return dt.datetime.now(dt.timezone.utc)


def timestamp():
    return utc().isoformat().replace("+00:00", "Z")


def save_json(path, value):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    descriptor, temporary = tempfile.mkstemp(prefix=".deploy-", dir=path.parent)
    try:
        with os.fdopen(descriptor, "w", encoding="utf-8") as file:
            json.dump(value, file, indent=2, sort_keys=True)
            file.write("\n")
            file.flush()
            os.fsync(file.fileno())
        os.chmod(temporary, 0o600)
        os.replace(temporary, path)
        directory = os.open(path.parent, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(directory)
        finally:
            os.close(directory)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def command(manifest, name, role=None):
    commands = manifest["commands"]
    value = commands.get(name)
    if name == "integration_switch_window" and value is None:
        value = ["studio-op", "deploy", "integration-switch-window", "--until", "{switch_until}", "--json"]
    if name == "runtime_readers" and value is None:
        value = RUNTIME_READERS
    if role is not None:
        value = value.get(role) if isinstance(value, dict) else None
    if not isinstance(value, list) or not value or not all(isinstance(x, str) and x for x in value):
        raise DeployError(f"missing command: {name}{'.' + role if role else ''}")
    adapter = manifest.get("_boundAdapter")
    return [part.replace("{adapter}", adapter) for part in value] if adapter else value


def bind_adapter(manifest, directory):
    if "{adapter}" not in json.dumps(manifest["commands"]):
        return
    bindings = {}
    for name in ADAPTER_FILES:
        source = (ADAPTER_ROOT / name).read_bytes()
        (directory / name).write_bytes(source)
        bindings[name] = hashlib.sha256(source).hexdigest()
    (directory / "remote_host.sha256").write_text(bindings["remote_host.py"], encoding="ascii")
    manifest["_boundAdapter"] = str(directory / "host_adapter.py")
    manifest["_scriptBindings"] = bindings


CODING_SERVICES = ("agent-runner.service", "agent-runner-review.service")


def worker_rollout_policy(manifest):
    policy = manifest.get("workerRollout")
    if policy is None:
        return None
    if not isinstance(policy, dict):
        raise DeployError("workerRollout must be an object")
    for key, low, high in (("deadlineSeconds", 1, 6600), ("pollSeconds", 1, 60),
                           ("canarySeconds", 1, 600)):
        if type(policy.get(key)) is not int or not low <= policy[key] <= high:
            raise DeployError(f"workerRollout needs {key} between {low} and {high}")
    for key in ("previousServerCommit", "candidateCommit"):
        if not hex_value(policy.get(key), 40):
            raise DeployError(f"workerRollout needs an exact {key}")
    all_roles = set()
    seen_paths = set()
    host_state = {}
    for host in (item for item in manifest["hosts"] if item["role"] != "server"):
        rollout = host.get("workerGenerations")
        if not isinstance(rollout, dict) or not identifier(host["id"]):
            raise DeployError(f"{host['id']} needs workerGenerations")
        state_dir = rollout.get("stateDirectory")
        if not isinstance(state_dir, str) or not Path(state_dir).is_absolute():
            raise DeployError(f"{host['id']} needs an absolute worker stateDirectory")
        if host_state.setdefault(host["target"], state_dir) != state_dir:
            raise DeployError("worker generations on the same SSH target must share the rollout lock")
        roles = None
        generations = set()
        for side in ("previous", "candidate"):
            slot = rollout.get(side)
            if not isinstance(slot, dict) or not hex_value(slot.get("commit"), 40) \
                    or not identifier(slot.get("id")):
                raise DeployError(f"{host['id']} needs an exact {side} worker identity")
            generations.add(slot["id"])
            controls = slot.get("controls")
            if not isinstance(controls, dict) or not set(controls) <= {"coding", "review", "engine", "gate", "post"}:
                raise DeployError("invalid worker role controls")
            if roles is None:
                roles = set(controls)
            if roles != set(controls) or host["role"] not in roles:
                raise DeployError("worker slots must cover the same roles, including the host role")
            for path in controls.values():
                if not isinstance(path, str) or not Path(path).is_absolute() \
                        or (host["target"], path) in seen_paths:
                    raise DeployError("worker role state directories must be absolute and distinct")
                seen_paths.add((host["target"], path))
            for key in ("start", "health", "stop") if side == "candidate" else ("health", "stop"):
                worker_command(slot, key)
        if len(generations) != 2 or rollout["candidate"]["commit"] != policy["candidateCommit"]:
            raise DeployError("worker rollout requires two slots for the approved release pair")
        worker_command(rollout, "capacity")
        if roles != {"engine"}:
            root = host.get("runnerReleaseRoot")
            if not isinstance(root, str) or not Path(root).is_absolute():
                raise DeployError(f"{host['id']} needs an absolute runnerReleaseRoot")
        all_roles.update(roles)
    if all_roles != {"coding", "review", "engine", "gate", "post"}:
        raise DeployError("worker rollout must cover coding, review, engine, gate and post")
    command(manifest, "worker_roll")
    return policy


def worker_command(settings, key):
    argv = settings.get(key)
    if not isinstance(argv, list) or not argv or not all(isinstance(part, str) and part for part in argv):
        raise DeployError(f"worker rollout needs a {key} command")


def validate(manifest):
    if manifest.get("schema") != 1 or not isinstance(manifest.get("commands"), dict):
        raise DeployError("manifest schema must be 1 with commands")
    hosts = manifest.get("hosts")
    if not isinstance(hosts, list) or not hosts:
        raise DeployError("manifest needs hosts")
    ids = set()
    for host in hosts:
        if not isinstance(host, dict) or host.get("role") not in ROLES or not host.get("id") or not host.get("target"):
            raise DeployError("each host needs id, role and target")
        if host["id"] in ids:
            raise DeployError("duplicate host id")
        ids.add(host["id"])
    if any(sum(h["role"] == role for h in hosts) != 1 for role in ("server", "gate", "engine")):
        raise DeployError("exactly one server, gate and engine host are required")
    if not any(h["role"] == "coding" for h in hosts) or not any(h["role"] == "review" for h in hosts):
        raise DeployError("coding and review hosts are required")
    for host in hosts:
        if host["role"] not in WORK_ROLES:
            continue
        clients = host.get("drainClients")
        if not isinstance(clients, list) or not clients \
                or not all(isinstance(item, str) and CLIENT_ID.fullmatch(item) for item in clients):
            raise DeployError(f"{host['id']} needs drainClients: the runner identities it hosts")
    for host in hosts:
        services = host.get("services", list(CODING_SERVICES))
        if host["role"] == "coding" and (
                not isinstance(services, list)
                or not all(isinstance(item, str) for item in services)
                or "agent-runner.service" not in services
                or not set(services) <= set(CODING_SERVICES) or len(set(services)) != len(services)):
            raise DeployError(f"{host['id']} services must list agent-runner.service "
                              "and optionally agent-runner-review.service")
    quiet_policy(manifest)
    worker_rollout_policy(manifest)
    retry_config(manifest)
    if "availability_probe" in manifest["commands"]:
        command(manifest, "availability_probe")
        interval = manifest.get("availabilityIntervalSeconds", 1)
        if isinstance(interval, bool) or not isinstance(interval, (int, float)) or not 0.2 <= interval <= 30:
            raise DeployError("availabilityIntervalSeconds must be between 0.2 and 30")
    for artifact in ARTIFACTS:
        build_command = command(manifest, "build", artifact)
        if not any("{commit}" in part for part in build_command):
            raise DeployError(f"build.{artifact} must receive the exact commit")
    for role in {h["role"] for h in hosts}:
        command(manifest, "snapshot", role)
        command(manifest, "rollback", role)
    for name in STEPS[2:]:
        if name.startswith("coding_") or name == "model_probe":
            if not any(h["role"] == "coding" for h in hosts):
                continue
        if name.startswith("review_"):
            if not any(h["role"] == "review" for h in hosts):
                continue
        command(manifest, name)
    for name, role in (("server_switch", None), ("server_health", None), ("rollback", "server")):
        if "{switch_fence}" not in command(manifest, name, role):
            raise DeployError(f"{name} must pass the server switch fence")
    if "artifactRegistry" in manifest:
        command(manifest, "prepare_images")
        for action, parameter in (("prepare_images", "{image_plan}"), ("review_recreate", "{previous}"),
                                  ("review_build", "{agent_host_ref}"), ("engine_switch", "{commit}")):
            if parameter not in command(manifest, action):
                raise DeployError(f"{action} must pass {parameter} for internal registry delivery")
    elif any("{adapter}" in part for role in ("api", "web", "engine")
             for part in command(manifest, "build", role)):
        raise DeployError("the repository image builder requires artifactRegistry, artifactBuilder and prepare_images")
    if "recovery_observation" in manifest["commands"]:
        command(manifest, "recovery_observation")


def host_of(manifest, role):
    return [host for host in manifest["hosts"] if host["role"] == role]


def render(argv, values):
    try:
        return [part.format_map(values) for part in argv]
    except (KeyError, ValueError) as error:
        raise DeployError(f"invalid command placeholder: {error}") from error


class CommandFailed(DeployError):
    def __init__(self, message, receipt):
        super().__init__(message)
        self.receipt = receipt


def invoke(argv, values, timeout=None, extra_args=()):
    rendered = [*render(argv, values), *extra_args]
    try:
        result = subprocess.run(rendered, text=True, capture_output=True, check=False, timeout=timeout)
    except subprocess.TimeoutExpired as error:
        raise DeployError(f"command exceeded its deadline: {rendered[0]}") from error
    if result.returncode:
        detail = ""
        failure = None
        try:
            failure = json.loads(result.stdout)
            blockers = failure.get("blockers") or failure.get("answer", {}).get("blockers") or []
            if blockers:
                detail = ": " + ", ".join(
                    f"{item.get('code', 'blocker')} {item.get('subject', '')}".strip()
                    for item in blockers)
            elif failure.get("error"):
                detail = ": " + str(failure["error"])
        except (json.JSONDecodeError, AttributeError, TypeError):
            pass
        raise CommandFailed(f"command exited {result.returncode}: {rendered[0]}{detail}", failure)
    try:
        return json.loads(result.stdout)
    except json.JSONDecodeError as error:
        raise DeployError(f"command did not return JSON: {rendered[0]}") from error


def artifact(result, commit, name, require_local=False):
    require(result, "commit", commit)
    ref = result.get("ref")
    digest = result.get("sha256")
    if not isinstance(ref, str) or not ref or not isinstance(digest, str) \
            or not re.fullmatch(r"[0-9a-f]{64}", digest):
        raise DeployError(f"{name} artifact needs ref and sha256")
    if name in ("api", "web", "engine") and "@sha256:" not in ref:
        raise DeployError(f"{name} image must use an immutable digest ref")
    if name in ("api", "web", "engine") and ref.rsplit("@sha256:", 1)[1] != digest:
        raise DeployError(f"{name} image ref and SHA-256 disagree")
    path = Path(ref)
    if path.is_symlink():
        raise DeployError(f"{name} artifact ref must not be a mutable symlink")
    if path.is_file():
        actual = hashlib.sha256()
        with path.open("rb") as stream:
            for chunk in iter(lambda: stream.read(1024 * 1024), b""):
                actual.update(chunk)
        if actual.hexdigest() != digest:
            raise DeployError(f"{name} local artifact digest mismatch")
    elif require_local:
        raise DeployError(f"{name} local artifact is missing")
    return {"ref": ref, "sha256": digest, "commit": commit}


class AvailabilitySampler:
    """Samples the public path while the server converges (AGT-4548).

    The release record keeps what clients saw (external availability) apart
    from how long the hosts took to reach the new release (host convergence).
    A sample is one run of the operator's probe command; exit 0 is available.
    """

    def __init__(self, argv, interval, timeout=10):
        self.argv, self.interval, self.timeout = argv, interval, timeout
        self.samples = self.failures = 0
        self.longest = 0.0
        self._failing_since = None
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._loop, daemon=True)

    def sample(self):
        started = time.monotonic()
        try:
            ok = subprocess.run(self.argv, capture_output=True, timeout=self.timeout, check=False).returncode == 0
        except (OSError, subprocess.TimeoutExpired):
            ok = False
        self.samples += 1
        if ok:
            if self._failing_since is not None:
                # The streak lasts until this probe returned and observed recovery.
                self.longest = max(self.longest, time.monotonic() - self._failing_since)
            self._failing_since = None
            return
        self.failures += 1
        if self._failing_since is None:
            self._failing_since = started
        self.longest = max(self.longest, time.monotonic() - self._failing_since)

    def _loop(self):
        while not self._stop.is_set():
            self.sample()
            self._stop.wait(self.interval)

    def __enter__(self):
        self.startedAtUtc = timestamp()
        self._thread.start()
        return self

    def __exit__(self, *_):
        self._stop.set()
        self._thread.join()
        # One closing sample proves the path answers after convergence.
        self.sample()
        self.endedAtUtc = timestamp()

    def result(self, window):
        return {"window": window, "startedAtUtc": self.startedAtUtc, "endedAtUtc": self.endedAtUtc,
                "samples": self.samples, "failures": self.failures,
                "longestFailureSeconds": round(self.longest, 3),
                "available": self.failures == 0}


def availability_window(manifest, state, journal, window, action):
    """Run the server switch under the configured public probe, if any."""
    probe = manifest["commands"].get("availability_probe")
    if probe is None:
        return action()
    interval = manifest.get("availabilityIntervalSeconds", 1)
    sampler = AvailabilitySampler(render(command(manifest, "availability_probe"), values(state)), interval)
    try:
        with sampler:
            return action()
    finally:
        state.setdefault("externalAvailability", []).append(sampler.result(window))
        save_json(journal, state)


def record_convergence(state, journal, window, first, last):
    """Host convergence: start of the first switch step to the end of its last health step."""
    steps = {step["step"]: step for step in state["steps"]}
    if first not in steps or last not in steps or steps[last].get("status") != "passed":
        return
    start = dt.datetime.fromisoformat(steps[first]["startedAtUtc"].replace("Z", "+00:00"))
    end = dt.datetime.fromisoformat(steps[last]["endedAtUtc"].replace("Z", "+00:00"))
    state.setdefault("hostConvergence", []).append({
        "window": window, "startedAtUtc": steps[first]["startedAtUtc"], "endedAtUtc": steps[last]["endedAtUtc"],
        "seconds": round((end - start).total_seconds(), 3)})
    save_json(journal, state)


def check_plan(result, commit):
    require(result, "targetVersion", commit)
    if result.get("ok", True) is not True:
        raise DeployError("operator deploy plan was refused")
    steps = result.get("steps", [])
    if not isinstance(steps, list) or not all(isinstance(item, dict) for item in steps):
        raise DeployError("OP-6 plan has invalid steps")
    if [(item.get("order"), item.get("kind")) for item in steps] != list(enumerate(ORDER, 1)):
        raise DeployError("OP-6 plan must order drain, task-server, readiness, engine, hosts")
    expiry = result.get("expiresAtUtc")
    try:
        deadline = dt.datetime.fromisoformat(expiry.replace("Z", "+00:00"))
    except (AttributeError, ValueError) as error:
        raise DeployError("OP-6 plan has no valid expiry") from error
    now = utc()
    if deadline.tzinfo is None or deadline <= now or deadline > now + dt.timedelta(minutes=121):
        raise DeployError("OP-6 plan expiry must be within its bounded window")
    return expiry


def assert_window(state):
    if dt.datetime.fromisoformat(state["planExpiresAtUtc"].replace("Z", "+00:00")) <= utc():
        raise DeployError("OP-6 plan expired; stop before the next change")


def run_step(state, journal, name, action):
    record = {"step": name, "startedAtUtc": timestamp(), "status": "running"}
    state["steps"].append(record)
    save_json(journal, state)
    print(f"{name}: start", flush=True)
    try:
        value = action()
        record["status"] = "passed"
        return value
    except Exception as error:
        record["status"] = "failed"
        record["error"] = str(error)
        state["status"] = "failed"
        state["endedAtUtc"] = timestamp()
        raise
    finally:
        record["endedAtUtc"] = timestamp()
        start = dt.datetime.fromisoformat(record["startedAtUtc"].replace("Z", "+00:00"))
        end = dt.datetime.fromisoformat(record["endedAtUtc"].replace("Z", "+00:00"))
        record["durationSeconds"] = round((end - start).total_seconds(), 3)
        save_json(journal, state)


def values(state, host=None, **extra):
    if hashlib.sha256(Path(state["manifest"]).read_bytes()).hexdigest() != state["manifestSha256"]:
        raise DeployError("manifest changed during the release window")
    data = {"commit": state["commit"], "target_version": state["commit"],
            "built_at": state.get("builtAtUtc", ""),
            "manifest": state["manifest"]}
    for name, item in state.get("artifacts", {}).items():
        data[f"{name}_ref"] = item["ref"]
        data[f"{name}_sha256"] = item["sha256"]
    if host:
        data.update(host=host["target"], host_id=host["id"], role=host["role"])
        previous = state["previous"][host["id"]]["value"]
        data["previous"] = json.dumps(previous, separators=(",", ":")) if isinstance(previous, dict) else previous
    switch = state.get("switch")
    if switch:
        data["switch_fence"] = json.dumps(switch, separators=(",", ":"))
    data.update(extra)
    return data


def invoke_host(argv, parameters, state, name, host, timeout=None):
    result = invoke(argv, parameters, timeout=timeout)
    if host and isinstance(result, dict) and (proof := result.get("remoteHelper")):
        state.setdefault("remoteHelperAttempts", []).append(
            {"action": name, "hostId": host["id"], **proof})
    return result


def execute(manifest, name, state, host=None, timeout=None, **extra):
    return invoke_host(command(manifest, name), values(state, host, **extra),
                       state, name, host, timeout=timeout)


def snapshot(manifest, state):
    required = {"server": {"apiImage", "webImage", "apiDigest", "webDigest",
                            "apiImageId", "webImageId", "gateSshHost", "workerPath", "commit", "switchOwner"},
                "gate": {"workerPath"}, "engine": {"engineVersion"},
                "coding": {"agentHostRelease"},
                "review": {"agentHostRelease", "image"}}
    for host in manifest["hosts"]:
        result = invoke_host(command(manifest, "snapshot", host["role"]),
                             {**values(state), "host_id": host["id"], "host": host["target"]},
                             state, "snapshot", host)
        value = result.get("value") if isinstance(result, dict) else None
        optional = {"gateSshHost", "workerPath", "switchOwner"} if host["role"] == "server" else set()
        expected = required[host["role"]]
        if host["role"] == "server" and manifest.get("prodPromotion"):
            expected = expected | {"environmentSettingsSha256"} | {
                service + suffix for service in OPERATIONS_SERVICES for suffix in ("Digest", "ImageId")}
        if manifest.get("workerRollout") and host["role"] != "server":
            slot = host["workerGenerations"]["previous"]
            require(value, "workerGeneration", slot["id"])
            require(value, "commit", slot["commit"])
            require(value, "roles", sorted(slot["controls"]))
            expected = {"workerGeneration", "commit"}
        if not isinstance(value, dict) or not expected.issubset(value) \
                or any(not isinstance(value[key], str) or not value[key]
                       for key in expected - optional) \
                or any(value[key] is not None and (not isinstance(value[key], str) or not value[key])
                       for key in optional):
            raise DeployError(f"snapshot for {host['id']} needs {sorted(expected)}")
        if host["role"] == "server" and (any(
                not re.fullmatch(r"[0-9a-f]{64}", value[key])
                for key in ("apiDigest", "webDigest")) or any(
                not re.fullmatch(r"sha256:[0-9a-f]{64}", value[key])
                for key in ("apiImageId", "webImageId"))):
            raise DeployError("server snapshot needs valid image digests and IDs")
        state["previous"][host["id"]] = {"role": host["role"], "target": host["target"],
                                        "value": result["value"]}


def initial_state(args, manifest):
    state = {"schema": 1, "id": uuid.uuid4().hex, "commit": args.commit,
             "manifest": str(Path(args.manifest).resolve()), "manifestSha256": args.manifest_sha256,
             "status": "running", "startedAtUtc": timestamp(),
             "steps": [], "artifacts": {}, "previous": {}, "reviewPlanDigests": {}, "reviewImages": {},
             "hostVersions": {}, "reviewHostsRolled": []}
    if bindings := manifest.get("_scriptBindings"):
        state["scriptBindings"] = bindings
    return state


def read_plan(args, manifest, state):
    plan, plan_digest = private_json(args.plan_file)
    request = plan.get("operatorRequest") if isinstance(plan, dict) else None
    if isinstance(plan, dict) and identifier(plan.get("id")):
        state["planId"] = plan["id"]
    if isinstance(request, dict):
        state["preflightReceipt"] = request.get("preflight")
        state["requestId"] = request.get("requestId")
        state["fromCommit"] = request.get("rollbackCommit")
    accepted_at = utc()
    config = prod_promotion.configured(manifest)
    approval = None
    if config:
        qualification = prod_promotion.qualify(config, state, plan, plan_digest, accepted_at)
        approval = {"planSha256": plan_digest, "switch": True, "rollback": qualification[0]["rollbackApproved"]}
    state["operatorRequest"] = load_plan(args, manifest, state, check_plan, parse_utc,
                                         accepted_at, plan, plan_digest, approval=approval)
    if config:
        prod_promotion.authorize(config, state, plan, plan_digest, accepted_at, True, qualification)
        state["promotionPlan"] = plan
        state["promotionApproval"] = approval
    state["planAcceptedAtUtc"] = accepted_at.isoformat()
    state["evidenceStatus"] = "verified"


def build_identity(manifest, state, name, build_values):
    adapter = Path(manifest.get("_boundAdapter", ADAPTER_ROOT / "host_adapter.py"))
    expected = ["python3", str(adapter), "--config", state["manifest"],
                "build-" + name.replace("_", "-"), state["commit"]]
    if render(command(manifest, "build", name), build_values) != expected:
        raise DeployError("artifactRetry requires the repository-owned build command")
    return build_inputs(manifest, state["manifestSha256"], adapter, state["manifest"],
                        name, state["commit"], state["planSha256"])


def build_one(manifest, state, name, build_values, record, deadline=None):
    extra = ()
    try:
        if "identity" in record:
            staged = {**record["identity"], "plan": state["planSha256"],
                      "stage": "op-build-" + digest(state["requestId"].encode())}
            if deadline is not None:
                staged["deadline"] = deadline.timestamp()
            extra = (json.dumps(staged),)
        item = artifact(invoke(command(manifest, "build", name), build_values, extra_args=extra),
                        state["commit"], name, require_local=bool(extra) and name in ARCHIVES)
        record.update(status="passed", artifactSha256=item["sha256"])
        return item, None
    except Exception as error:
        record.update(status="failed", error=str(error))
        if extra and isinstance(error, CommandFailed) and isinstance(error.receipt, dict):
            evidence = error.receipt.get("buildFailure")
            if isinstance(evidence, dict) and hex_value(evidence.get("logSha256"), 64):
                record["logSha256"] = evidence["logSha256"]
                record["classification"] = ("transient-download" if
                    evidence.get("classification") == "transient-download" else "unclassified")
        return None, error
    finally:
        record["endedAtUtc"] = timestamp()
        record["durationSeconds"] = round((parse_utc(record["endedAtUtc"]) -
                                           parse_utc(record["startedAtUtc"])).total_seconds(), 3)


def build_artifacts(manifest, state, journal):
    config = retry_config(manifest)
    if config is not None and journal != request_journal(config, state["requestId"]):
        raise DeployError("deployment must use the canonical retry journal for the verified request")
    candidate = state["operatorRequest"]["candidate"]
    for name in ("api", "web"):
        ref = candidate[name + "Image"]
        if "artifactRegistry" in manifest:
            repository = registry_repository(manifest, manifest["images"][name])
            if not pinned_in(repository, ref):
                raise DeployError(f"approve the pinned {name} image in {repository} and repeat startup preflight")
        state["artifacts"][name] = artifact(
            {"ref": ref, "commit": state["commit"], "sha256": ref.rsplit("@sha256:", 1)[1]}, state["commit"], name)
    if prod_promotion.configured(manifest):
        for name in BUILD_ARTIFACTS:
            item = state["promotionArtifacts"][name]
            state["artifacts"][name] = artifact(item, state["commit"], name, require_local=name in ARCHIVES)
        state["builtAtUtc"] = timestamp()
        return
    build_values = values(state)
    attempts = {}
    identities = {name: build_identity(manifest, state, name, build_values)
                  for name in BUILD_ARTIFACTS} if config is not None else {}
    for name in BUILD_ARTIFACTS:
        record = {"step": f"build:{name}", "startedAtUtc": timestamp(), "status": "running"}
        if name in identities:
            record["identity"] = identities[name]
        attempts[name] = record
        state["steps"].append(record)
    save_json(journal, state)

    errors = {}
    with concurrent.futures.ThreadPoolExecutor(max_workers=len(attempts)) as pool:
        # Workers own their copies so an unrelated journal write cannot record a partial result.
        def one(name, record):
            item, error = build_one(manifest, state, name, build_values, record)
            return record, item, error

        futures = {pool.submit(one, name, dict(record)): name for name, record in attempts.items()}
        for future in concurrent.futures.as_completed(futures):
            name = futures[future]
            record, item, error = future.result()
            attempts[name].update(record)
            if error is not None:
                errors[name] = error
            else:
                state["artifacts"][name] = item
            save_json(journal, state)
    if not errors:
        state["builtAtUtc"] = timestamp()
        return

    if config is not None and len(errors) == 1:
        name = next(iter(errors))
        failure = attempts[name]
        if failure.get("classification") == "transient-download":
            assert_window(state)
            state["artifactRetry"] = {
                "status": "offered", "expiresAt": state["planExpiresAtUtc"],
                "scope": {key: config[key] for key in ("workspace", "project")},
                "arguments": {"host": config["host"], "requestId": state["requestId"],
                              "artifact": name, "commit": state["commit"], "manifest": state["manifestSha256"],
                              "attempt": json_digest(failure), **identities[name]},
            }
            raise DeployError(f"request {state['requestId']}: exact {name} build retry awaits admission")
    raise next(errors[name] for name in BUILD_ARTIFACTS if name in errors)


def retry_build(args, manifest, journal, state):
    config = retry_config(manifest)
    if config is None or not identifier(state.get("requestId")) \
            or journal.resolve() != request_journal(config, state["requestId"]) \
            or state.get("commit") != args.commit or state.get("evidenceStatus") != "verified":
        raise DeployError("retry-build requires the original verified build request")
    retry = state.get("artifactRetry", {})
    status = retry.get("status")
    if (status == "passed" and not args.cancel_retry) or (status == "cancelled" and args.cancel_retry):
        return
    if status == "running":
        retry["status"] = "unknown"
        next(step for step in state["steps"] if step["step"] == retry["intent"]["step"])["status"] = "unknown"
        finish_record(state, journal)
    if status != "offered" or state.get("status") != "failed":
        raise DeployError(f"request {state['requestId']}: no retry is available ({retry.get('status', 'unavailable')})")
    if args.cancel_retry:
        retry.update(status="cancelled", reason="operator-cancelled")
        finish_record(state, journal)
        return

    arguments = retry["arguments"]
    name = arguments["artifact"]
    failure = next((step for step in state["steps"] if step["step"] == f"build:{name}"), None)
    if name not in BUILD_ARTIFACTS or failure is None or failure.get("status") != "failed" \
            or failure.get("classification") != "transient-download" or json_digest(failure) != arguments["attempt"] \
            or set(state["artifacts"]) != set(ARTIFACTS) - {name}:
        raise DeployError("original build outcome is unavailable")
    permission_path = journal.with_suffix(".permit.json")
    permission, _ = private_json(permission_path, private_directory=True) if permission_path.exists() else ({}, None)
    if not permission:
        raise DeployError(f"request {state['requestId']}: artifact retry permission is required")
    expiry = parse_utc(permission.get("expiresAt"))
    try:
        assert_window(state)
        if permission.get("scope") != retry["scope"] or permission.get("arguments") != arguments \
                or not identifier(permission.get("writeKey")) or expiry is None or expiry <= utc():
            raise DeployError("artifact retry permission is stale or mismatched")
        if args.manifest_sha256 != state["manifestSha256"] or str(Path(args.manifest).resolve()) != state["manifest"]:
            raise DeployError("manifest changed during the release window")
        build_values = values(state)
        identity = build_identity(manifest, state, name, build_values)
        if identity != failure["identity"]:
            raise DeployError("verified build inputs changed")
        for sibling, item in state["artifacts"].items():
            artifact(item, state["commit"], sibling, require_local=sibling in ARCHIVES)
        if expiry <= utc():
            raise DeployError("artifact retry permission expired during validation")
    except (DeployError, OSError, ValueError, KeyError) as error:
        retry.update(status="cancelled", reason=str(error))
        finish_record(state, journal)
        raise
    record = {"step": f"build:{name}:retry", "startedAtUtc": timestamp(), "status": "running", "identity": identity}
    retry.update(status="running", intent={"step": record["step"], "writeKey": permission["writeKey"]})
    state["steps"].append(record)
    save_json(journal, state)
    item, error = build_one(manifest, state, name, build_values, record, expiry)
    retry["status"] = record["status"]
    if error is None:
        state["artifacts"][name] = item
        state.update(builtAtUtc=timestamp(), status="build-ready")
    finish_record(state, journal)
    if error is not None:
        raise DeployError(f"request {state['requestId']}: artifact retry failed: {error}") from error


def deploy(args, manifest, journal):
    state = initial_state(args, manifest)
    build_complete = False
    if journal.exists():
        if retry_config(manifest) is None:
            raise DeployError(f"journal already exists: {journal}")
        state, _ = private_json(journal)
        if state.get("status") != "build-ready" or state.get("artifactRetry", {}).get("status") != "passed":
            raise DeployError(f"journal already exists: {journal}")
        verified = initial_state(args, manifest)
        read_plan(args, manifest, verified)
        if any(state.get(key) != verified[key] for key in
               ("commit", "manifest", "manifestSha256", "planSha256", "requestId", "rollbackApproved")):
            raise DeployError("deployment requires the original approved plan")
        bindings = verified.get("scriptBindings")
        if state.get("scriptBindings", bindings) != bindings:
            raise DeployError("deployment script bindings changed since the original build")
        if bindings:
            state["scriptBindings"] = bindings
        for name in ARTIFACTS:
            artifact(state["artifacts"][name], args.commit, name, require_local=name in ARCHIVES)
        build_complete = True
        state["status"] = "running"
    try:
        run_deploy(args, manifest, state, journal, build_complete)
    finally:
        finish_record(state, journal)
        if state.get("promotionReportStarted"):
            prod_promotion.report(manifest, state, state["deployRecord"])


def run_deploy(args, manifest, state, journal, build_complete=False):
    if not build_complete:
        state["evidenceStatus"] = "unverified"
        run_step(state, journal, "plan", lambda: read_plan(args, manifest, state))
        run_step(state, journal, "build", lambda: build_artifacts(manifest, state, journal))

    def capture():
        snapshot(manifest, state)
        actual = {host_id: entry["value"] for host_id, entry in state["previous"].items()}
        if actual != state["operatorRequest"]["liveIdentities"]:
            raise DeployError("live identities differ from the approved rollback and fleet snapshot")

    run_step(state, journal, "snapshot", capture)

    if prod_promotion.configured(manifest):
        if manifest.get("workerRollout"):
            raise DeployError("PROD promotion requires the drained server-first path for this release")
        prod_promotion.recheck(manifest, state)
        state["promotionReportStarted"] = True
        save_json(journal, state)
        prod_promotion.report(manifest, state, {"id": state["id"], "startedAtUtc": state["startedAtUtc"],
            "fromCommit": state["fromCommit"], "toCommit": state["commit"],
            "version": state["promotionEvidence"]["releaseId"],
            "rollout": {"promotionDecisionId": state["promotionDecisionId"], "planId": state["planId"],
                        "requestId": state["requestId"], "durationSeconds": 0, "evidenceStatus": "verified"}})
    policy = quiet_policy(manifest)
    rollout = worker_rollout_policy(manifest)
    if "artifactRegistry" in manifest:
        prepare_images(manifest, state, journal, rollout)
    work_hosts = [host for host in manifest["hosts"] if host["role"] in WORK_ROLES]

    def preflight():
        result = execute(manifest, "preflight", state, timeout=30)
        state["operatorPreflight"] = result
        if not isinstance(result, dict) or not isinstance(result.get("blockers"), list):
            raise DeployError("unverified: operator preflight needs explicit blockers")
        checked = parse_utc(result.get("checkedAtUtc"))
        facts = result.get("facts")
        if checked is None or not dt.timedelta(seconds=-5) <= utc() - checked <= dt.timedelta(minutes=1) \
                or not isinstance(facts, dict) or any(not isinstance(facts.get(key), list)
                    for key in ("pendingPushes", "activeCommits", "flights")):
            raise DeployError("unverified: fresh operator preflight facts are required")
        if result.get("allowed") is not True or result["blockers"] or facts["pendingPushes"] or facts["activeCommits"]:
            blockers = [str(item.get("code", item)) if isinstance(item, dict) else str(item)
                        for item in result["blockers"]]
            raise DeployError("OP-6 deploy preflight refused: " + ", ".join(blockers))

    def read_work_state():
        result = execute(manifest, "work_state", state, timeout=30)
        if not isinstance(result, dict) or any(not isinstance(result.get(key), list)
                                               for key in ("formedBatches", "runningGates", "pendingPushes")):
            raise DeployError("unverified: work state needs formedBatches, runningGates and pendingPushes arrays")
        checked = parse_utc(result.get("checkedAtUtc"))
        if checked is None or not dt.timedelta(seconds=-5) <= utc() - checked <= dt.timedelta(minutes=1):
            raise DeployError("unverified: fresh integration state is required")
        state["integrationState"] = result
        if result.get("flights") is not None and not isinstance(result["flights"], list):
            raise DeployError("work state flights must be an array")
        return result

    def host_statuses():
        statuses = {}
        for host in work_hosts:
            statuses[host["id"]] = []
            for client in host["drainClients"]:
                status = execute(manifest, "host_status", state, host, timeout=30, client_id=client)
                require(status, "clientId", client)
                require(status, "draining", True)
                if not isinstance(status.get("running"), list):
                    raise DeployError(f"unverified: host status of {client} needs a running array")
                statuses[host["id"]].append(status)
        state["drainState"] = statuses
        return statuses

    def blockers_now():
        found = []
        try:
            preflight()
        except DeployError as error:
            found.append(str(error))
        found.extend(quiet_blockers(read_work_state(), host_statuses(), utc(), policy))
        return found

    def work_state():
        found = quiet_blockers(read_work_state(), host_statuses(), utc(), policy)
        for host in host_of(manifest, "review"):
            if not host["drainClients"]:
                raise DeployError("unverified: review host must declare its runner identities")
            require(execute(manifest, "review_idle", state, host), "idle", True)
        if found:
            raise DeployError("no quiet point: " + "; ".join(found))

    if rollout:
        require(state, "commit", rollout["candidateCommit"])
        server = host_of(manifest, "server")[0]
        require(state["previous"][server["id"]]["value"], "commit", rollout["previousServerCommit"])
        deploy_window(args, manifest, state, journal, preflight, None, [])
        state["status"] = "passed"
        observe_recovery(manifest, state)
        return

    drained = []

    def resume_drained(prefix):
        for host, client in list(drained):
            try:
                run_step(state, journal, f"{prefix}:{host['id']}:{client}", lambda h=host, c=client: require(
                    execute(manifest, "host_resume", state, h, client_id=c), "admitting", True))
                drained.remove((host, client))
            except Exception as error:  # every drained host gets its own resume attempt
                print(f"{prefix}: {client}: {error}", file=sys.stderr, flush=True)

    def wait_for_quiet_point():
        deadline = utc() + dt.timedelta(seconds=policy["deadlineSeconds"])
        if "planExpiresAtUtc" in state:
            deadline = min(deadline, parse_utc(state["planExpiresAtUtc"]))
        polls = 0
        while True:
            polls += 1
            found = blockers_now()
            state["quietPoint"] = {"polls": polls, "checkedAtUtc": timestamp(), "blockers": found}
            save_json(journal, state)
            if not found:
                return
            if utc() >= deadline:
                raise DeployError(f"no quiet point before the deadline after {polls} checks: " + "; ".join(found))
            print(f"quiet_point: waiting on {'; '.join(found)}", flush=True)
            time.sleep(min(policy["pollSeconds"], max(0.0, (deadline - utc()).total_seconds())))

    try:
        for host in work_hosts:
            for client in host["drainClients"]:
                assert_window(state)
                drained.append((host, client))
                run_step(state, journal, f"host_drain:{host['id']}:{client}", lambda h=host, c=client: require(
                    execute(manifest, "host_drain", state, h, client_id=c), "draining", True))
        run_step(state, journal, "quiet_point", wait_for_quiet_point)
        deploy_window(args, manifest, state, journal, preflight, work_state, drained)
    except Exception:
        # Before the server switch nothing changed: give every drained host back.
        if state.get("switchAttempted") and manifest.get("prodPromotion"):
            state["promotionRecoveryRequired"] = True
            save_json(journal, state)
        if not state.get("switchAttempted"):
            if any(step["step"] == "drain" for step in state["steps"]):
                try:
                    run_step(state, journal, "resume_after_abort", lambda: require(
                        execute(manifest, "resume", state, host_of(manifest, "server")[0]), "admitting", True))
                except DeployError as error:
                    print(f"resume_after_abort: {error}", file=sys.stderr)
            resume_drained("host_resume_after_abort")
        raise
    if manifest.get("prodPromotion"):
        state["promotionRecoveryRequired"] = False
    state["status"] = "passed"
    observe_recovery(manifest, state)


def build_review(manifest, state, journal, host):
    def build():
        result = execute(manifest, "review_build", state, host, timeout=600)
        require(result, "commit", state["commit"])
        require(result, "agentHostSha256", state["artifacts"]["agent_host"]["sha256"])
        plan = result.get("planDigest")
        if not isinstance(plan, str) or not plan:
            raise DeployError("review build needs a planDigest")
        image = result.get("imageRef")
        if not isinstance(image, str) or not re.search(r"@sha256:[0-9a-f]{64}$", image):
            raise DeployError("review build needs an immutable imageRef")
        state.setdefault("runnerReleases", {})[host["id"]] = {"release": result.get("releaseId"), "integrity": image}
        state["reviewPlanDigests"][host["id"]] = plan
        state["reviewImages"][host["id"]] = image
    run_step(state, journal, f"review_build:{host['id']}", build)


def prepare_images(manifest, state, journal, rollout):
    artifacts = state["artifacts"]

    def stage(host, **spec):
        assert_window(state)
        spec.update(commit=state["commit"], previous=state["previous"][host["id"]]["value"])
        require(execute(manifest, "prepare_images", state, host, timeout=540,
                        image_plan=json.dumps(spec, separators=(",", ":"))), "prepared", True)

    server = host_of(manifest, "server")[0]
    engine = host_of(manifest, "engine")[0]
    operations = state.get("promotionOperationsImages", {})
    run_step(state, journal, f"prepare_images:{server['id']}", lambda: stage(
        server, api=artifacts["api"]["ref"], web=artifacts["web"]["ref"], **operations))
    run_step(state, journal, f"prepare_images:{engine['id']}", lambda: stage(engine, image=artifacts["engine"]["ref"]))
    if not rollout:
        for host in host_of(manifest, "review"):
            assert_window(state)
            if manifest.get("prodPromotion"):
                item = state["promotionReviewImages"][host["id"]]
                if not hex_value(item["planDigest"], 64) or not pinned_in(
                        registry_repository(manifest, host["reviewImageRepository"]), item["imageRef"]):
                    raise DeployError("review image is not pinned to its retained plan")
                require(item, "agentHostSha256", state["artifacts"]["agent_host"]["sha256"])
                require(item, "commit", state["commit"])
                state["reviewPlanDigests"][host["id"]] = item["planDigest"]
                state["reviewImages"][host["id"]] = item["imageRef"]
                state.setdefault("runnerReleases", {})[host["id"]] = {"release": item["releaseId"], "integrity": item["imageRef"]}
            else:
                build_review(manifest, state, journal, host)
            run_step(state, journal, f"prepare_images:{host['id']}", lambda: stage(
                host, image=state["reviewImages"][host["id"]], plan=state["reviewPlanDigests"][host["id"]]))


def deploy_window(args, manifest, state, journal, preflight, work_state, drained):
    def resume_host(host):
        for drained_host, client in list(drained):
            if drained_host is host:
                run_step(state, journal, f"host_resume:{host['id']}:{client}", lambda c=client: require(
                    checked("host_resume", host, client_id=c), "admitting", True))
                drained.remove((drained_host, client))

    gate = host_of(manifest, "gate")[0]
    server = host_of(manifest, "server")[0]
    engine = host_of(manifest, "engine")[0]

    def checked(name, host=None, **extra):
        assert_window(state)
        if state.get("serverConfirmed") and name in (
                "engine_switch", "coding_install", "review_copy", "review_recreate", "runtime_catalog",
                "host_resume", "resume"):
            prod_promotion.recheck(manifest, state)
            # A healthy observation leases the server to this candidate until the plan expires,
            # so the downstream command must end inside that lease.
            require_candidate_health(execute(manifest, "server_health", state, server, timeout=10), state)
            assert_window(state)
            lease = (parse_utc(state["planExpiresAtUtc"]) - utc()).total_seconds()
            if lease <= 0:
                raise DeployError("candidate server lease expired")
            return execute(manifest, name, state, host, timeout=lease, **extra)
        return execute(manifest, name, state, host, **extra)

    def wait_for_integration():
        expiry = parse_utc(state["planExpiresAtUtc"])
        deadline = expiry - dt.timedelta(seconds=state["operatorRequest"]["healthDeadlineSeconds"])
        while (budget := (deadline - utc()).total_seconds()) > 0:
            result = execute(manifest, "integration_switch_window", state, timeout=min(budget, 30),
                             switch_until=state["planExpiresAtUtc"])
            if result.get("supported") is False:
                return
            require(result, "supported", True)
            if result.get("gateBusy") is False:
                return
            require(result, "gateBusy", True)
            time.sleep(max(0, min(5, (deadline - utc()).total_seconds())))
        raise DeployError("integration did not drain before the switch deadline")

    if work_state is not None:
        run_step(state, journal, "drain", lambda: require(checked("drain", server), "drained", True))
    run_step(state, journal, "integration_switch_window", wait_for_integration)
    if work_state is not None:
        run_step(state, journal, "preflight_after_drain", preflight)
        run_step(state, journal, "work_state_after_drain", work_state)
    else:
        run_step(state, journal, "preflight_before_gate_publish", preflight)
        for host in (item for item in manifest["hosts"] if item["role"] != "server"):
            def verify_workers():
                assert_window(state)
                result = worker_action(manifest, state, host, parse_utc(state["planExpiresAtUtc"]).timestamp(), True)
                require(result, "phase", "verified")
            run_step(state, journal, f"worker_verify:{host['id']}", verify_workers)
    def publish_gate():
        prod_promotion.recheck(manifest, state)
        result = checked("gate_publish", gate)
        require(result, "commit", args.commit)
        require(result, "artifactRef", state["artifacts"]["gate_worker"]["ref"])
        worker_path = result.get("workerPath")
        if not isinstance(worker_path, str) or not worker_path.startswith("/"):
            raise DeployError("gate publish needs an absolute workerPath")
        release = result.get("release")
        if not isinstance(release, str) or not release:
            raise DeployError("gate publish needs the installed release")
        state["gateWorkerPath"] = worker_path
        state["gateRelease"] = release
    run_step(state, journal, "gate_publish", publish_gate)
    run_step(state, journal, "gate_verify", lambda: require(
        checked("gate_verify", gate), "sha256", state["artifacts"]["gate_worker"]["sha256"]))
    if work_state is not None:
        state["hostVersions"][gate["id"]] = args.commit
    run_step(state, journal, "preflight_before_switch", preflight)
    if work_state is not None:
        run_step(state, journal, "work_state_before_switch", work_state)
    def health(name, host):
        result = checked(name, host)
        require(result, "healthy", True)
        require(result, "commit", args.commit)
        state["hostVersions"][host["id"]] = args.commit

    def write_catalog(spec):
        return checked("runtime_catalog", server, runtime_catalog=json.dumps(spec, separators=(",", ":")))

    if work_state is None:
        # AGT-5032: without a server drain the candidate Studio admits work at the switch,
        # so its record and the gate record exist before the switch.
        run_step(state, journal, "runtime_catalog_stage", lambda: stage_runtime_catalog(manifest, state, write_catalog))
    if manifest.get("prodPromotion"):
        run_step(state, journal, "promotion_check", lambda: prod_promotion.recheck(manifest, state))
    switch_and_confirm(manifest, state, journal, server)
    if manifest.get("prodPromotion"):
        run_step(state, journal, "promotion_edge", lambda: prod_promotion.verify_live(manifest, state, "edge"))
    if work_state is None:
        roll_workers(manifest, state, journal)
        settle_rollout_catalog(manifest, state, journal)
        return
    run_step(state, journal, "engine_switch", lambda: require(checked("engine_switch", engine), "switched", True))
    run_step(state, journal, "engine_health", lambda: health("engine_health", engine))
    def install_coding(h):
        result = checked("coding_install", h)
        require(result, "installed", True)
        state.setdefault("runnerReleases", {})[h["id"]] = {"release": result.get("releaseId"), "integrity": None}

    for host in host_of(manifest, "coding"):
        run_step(state, journal, f"coding_install:{host['id']}", lambda h=host: install_coding(h))
        run_step(state, journal, f"coding_health:{host['id']}", lambda h=host: health("coding_health", h))
        run_step(state, journal, f"model_probe:{host['id']}", lambda h=host: require(checked("model_probe", h), "accepted", True))
        if not manifest.get("prodPromotion"):
            resume_host(host)
    for host in host_of(manifest, "review"):
        run_step(state, journal, f"review_copy:{host['id']}", lambda h=host: require(
            checked("review_copy", h), "sha256", state["artifacts"]["agent_host"]["sha256"]))
        if "artifactRegistry" not in manifest:
            assert_window(state)
            build_review(manifest, state, journal, host)
        digest, image_ref = state["reviewPlanDigests"][host["id"]], state["reviewImages"][host["id"]]
        run_step(state, journal, f"review_idle:{host['id']}",
                 lambda h=host: require(checked("review_idle", h), "idle", True))
        run_step(state, journal, f"review_recreate:{host['id']}",
                 lambda h=host, d=digest, i=image_ref: require(checked("review_recreate", h,
                     review_plan_digest=d, review_image_ref=i), "recreated", True))
        def verify_review(h, d, i):
            result = checked("review_verify", h)
            require(result, "planDigest", d)
            require(result, "imageRef", i)
            require(result, "commit", args.commit)
        run_step(state, journal, f"review_verify:{host['id']}",
                 lambda h=host, d=digest, i=image_ref: verify_review(h, d, i))
        state["hostVersions"][host["id"]] = state["commit"]
        state["reviewHostsRolled"].append(host["id"])
        if not manifest.get("prodPromotion"):
            resume_host(host)
    # Publication resolves every reader in the catalog, so it must name the new releases
    # before admission reopens. A failure leaves admission drained for the operator.
    run_step(state, journal, "runtime_catalog",
             lambda: write_runtime_catalog(manifest, state, journal, write_catalog, rollout=False))
    if manifest.get("prodPromotion"):
        run_step(state, journal, "promotion_fleet", lambda: prod_promotion.verify_live(manifest, state, "fleet"))
        prod_promotion.recheck(manifest, state)
        for host in host_of(manifest, "coding") + host_of(manifest, "review"):
            resume_host(host)
    run_step(state, journal, "resume", lambda: require(checked("resume", server), "admitting", True))




def installed_readers(manifest, state):
    """Reader releases a standard deploy installed. The server adds the Studio record from its API image."""
    readers = [{"role": "gate", "release": state.get("gateRelease"), "archive": "gate_worker"}]
    for host in manifest["hosts"]:
        if host["role"] in WORK_ROLES:
            installed = state.get("runnerReleases", {}).get(host["id"], {})
            readers.append({"role": "runner", "host": host["id"], "release": installed.get("release"),
                            "integrity": installed.get("integrity"), "archive": "agent_host"})
    for reader in readers:
        if not isinstance(reader["release"], str) or not reader["release"]:
            where = f" on {reader['host']}" if "host" in reader else ""
            raise DeployError(f"runtime compatibility catalog has no {reader['role']} release{where}; "
                              "add its record by hand (docs/operations/setup/networked-deploy.md)")
    return readers


def runtime_catalog_spec(manifest, state, cohort=None, readers=None):
    """The host-side catalog write. With a cohort it also asks for retention (AGT-5032).

    Retention is bound to the installation, the observed reader identities and the
    exact rollback release: the previous server commit and API image digest.
    """
    spec = {"owner": state["id"], "commit": state["commit"], "apiImage": state["artifacts"]["api"]["ref"],
            "installation": manifest.get("targetEnvironment"),
            "readers": installed_readers(manifest, state) if readers is None else readers}
    if cohort is not None:
        previous = state["previous"][host_of(manifest, "server")[0]["id"]]["value"]
        spec["retention"] = {"cohort": cohort["readers"],
                             "rollback": {"commit": previous.get("commit"), "apiDigest": previous.get("apiDigest")}}
    return spec


def runtime_cohort(result):
    """Validates GET /api/operator/runtime-compatibility/readers, also inside a studio-op --json envelope."""
    if isinstance(result, dict) and isinstance(result.get("answer"), dict):
        result = result["answer"]
    if not isinstance(result, dict) or type(result.get("catalogReadable")) is not bool \
            or not isinstance(result.get("readers"), list):
        raise DeployError("runtime reader cohort needs catalogReadable and readers")
    readers = []
    for item in result["readers"]:
        if not isinstance(item, dict) or item.get("role") not in READER_ROLES \
                or not isinstance(item.get("instance"), str) or type(item.get("resolved")) is not bool \
                or any(item.get(key) is not None and not isinstance(item[key], str)
                       for key in ("release", "revision", "integrity", "source")):
            raise DeployError("runtime reader cohort has a malformed reader")
        readers.append({key: item.get(key) for key in
                        ("role", "instance", "release", "revision", "integrity", "source", "resolved")})
    if not any(reader["role"] == "studio" for reader in readers):
        raise DeployError("runtime reader cohort has no Studio reader")
    return {"catalogReadable": result["catalogReadable"], "readers": readers}


def read_runtime_readers(manifest, state, attempts=3, pause=5):
    for attempt in range(1, attempts + 1):
        try:
            return runtime_cohort(execute(manifest, "runtime_readers", state, timeout=30))
        except DeployError as error:
            if attempt == attempts:
                raise DeployError(f"runtime reader cohort unavailable: {error}") from error
            time.sleep(pause)


def candidate_reader(state, reader):
    """A reader of this deploy's release: the running Studio, or a runner or gate of the candidate commit."""
    revision = reader.get("revision")
    return (reader["role"] == "studio" and reader.get("source") == "build") or (
        reader["role"] in ("runner", "gate") and isinstance(revision, str)
        and re.fullmatch(r"[0-9a-fA-F]{7,64}", revision) is not None and state["commit"].startswith(revision.lower()))


def observed_slot_readers(state, cohort):
    """Gate release plus the candidate readers of site-defined worker slots Studio already observes.

    A slot installs the deploy's pinned agent-host archive, so a runner of the candidate
    commit reads that archive and a gate of the candidate commit reads the gate-worker archive.
    """
    readers = [{"role": "gate", "release": state.get("gateRelease"), "archive": "gate_worker"}]
    seen = set()
    for reader in (cohort or {}).get("readers", []):
        release = reader.get("release")
        if reader["role"] not in ("runner", "gate") or reader["resolved"] or not candidate_reader(state, reader) \
                or not isinstance(release, str) or not release.strip():
            continue
        key = (reader["role"], release, reader.get("integrity"))
        if key not in seen and key != ("gate", state.get("gateRelease"), None):
            seen.add(key)
            readers.append({"role": reader["role"], "instance": reader["instance"], "release": release,
                            "integrity": reader.get("integrity"),
                            "archive": "agent_host" if reader["role"] == "runner" else "gate_worker"})
    return readers


def catalog_receipt(result):
    if not isinstance(result, dict) or not isinstance(result.get("records"), list):
        raise DeployError("runtime catalog needs the written records")
    return {key: result.get(key) for key in ("records", "pruned", "removedArchives", "catalogSha256", "retention")}


def stage_runtime_catalog(manifest, state, write):
    """Candidate Studio and gate records, added before the overlapping rollout switches the server."""
    receipt = catalog_receipt(write(runtime_catalog_spec(manifest, state, readers=observed_slot_readers(state, None))))
    state["runtimeCatalog"] = {**receipt, "status": "staged"}


def write_runtime_catalog(manifest, state, journal, write, rollout):
    """Adds the candidate records, then retires what no live reader, rollback or candidate needs.

    Retention reads Studio's reader cohort first and again after the write. An
    unavailable cohort or an unresolved candidate reader leaves every record in
    place and fails the step, so admission stays closed (AGT-5032).
    """
    cohort = unavailable = None
    try:
        cohort = read_runtime_readers(manifest, state)
    except DeployError as error:
        unavailable = error
    readers = observed_slot_readers(state, cohort) if rollout else installed_readers(manifest, state)
    receipt = catalog_receipt(write(runtime_catalog_spec(manifest, state, cohort, readers)))
    state["runtimeCatalog"] = receipt
    save_json(journal, state)
    if unavailable is not None:
        receipt["status"] = "held"
        raise DeployError(f"{unavailable}; the catalog added the candidate records and pruned nothing")
    after = read_runtime_readers(manifest, state)
    unresolved = [reader for reader in after["readers"] if not reader["resolved"]]
    receipt.update(status=(receipt.get("retention") or {}).get("status"), observedReaders=after["readers"],
                   unresolvedReaders=unresolved)
    save_json(journal, state)
    if not after["catalogReadable"]:
        raise DeployError("Studio cannot read the runtime compatibility catalog after the write")
    blocking = [reader for reader in unresolved if candidate_reader(state, reader)]
    if blocking:
        raise DeployError("candidate readers do not resolve in the runtime catalog: " + ", ".join(
            f"{reader['role']} {reader['release']} ({reader['instance']})" for reader in blocking))
    retention = receipt.get("retention") or {}
    rollback = retention.get("rollback") or {}
    print(f"runtime_catalog: {len(after['readers'])} observed readers; retention {retention.get('status')}; "
          f"rollback {rollback.get('commit')} keeps "
          f"{', '.join(sorted({item['archive'] for item in rollback.get('artifacts', [])})) or 'no archive'}; "
          f"retired {', '.join(item['owner'] for item in retention.get('retired', [])) or 'none'}", flush=True)
    for reason in retention.get("held", []):
        print(f"runtime_catalog: retention held: {reason}", file=sys.stderr, flush=True)
    for reader in unresolved:
        print(f"runtime_catalog: publication holds for {reader['role']} {reader['release']} "
              f"({reader['instance']}) until its record is added", file=sys.stderr, flush=True)
    return receipt


def reconcile_rollout_catalog(manifest, state, journal, server, deadline):
    """Records candidate slot readers Studio already observes, from a slot receipt. Never retires."""
    try:
        cohort = read_runtime_readers(manifest, state, attempts=1)
        readers = observed_slot_readers(state, cohort)
        if len(readers) == 1:
            return
        budget = deadline - time.time()
        if budget <= 0:
            return
        catalog_receipt(execute(manifest, "runtime_catalog", state, server, timeout=budget, runtime_catalog=json.dumps(
            runtime_catalog_spec(manifest, state, readers=readers), separators=(",", ":"))))
        state.setdefault("runtimeCatalogReconciled", []).append(
            {"checkedAtUtc": timestamp(), "readers": [reader for reader in readers if "instance" in reader]})
        state.pop("runtimeCatalogError", None)
    except DeployError as error:
        # The settle step after the rollout repeats this with retention and fails visibly.
        state["runtimeCatalogError"] = str(error)
    save_json(journal, state)


def settle_rollout_catalog(manifest, state, journal):
    server = host_of(manifest, "server")[0]

    def write(spec):
        require_candidate_health(execute(manifest, "server_health", state, server, timeout=10), state)
        assert_window(state)
        lease = (parse_utc(state["planExpiresAtUtc"]) - utc()).total_seconds()
        return execute(manifest, "runtime_catalog", state, server, timeout=lease,
                       runtime_catalog=json.dumps(spec, separators=(",", ":")))

    run_step(state, journal, "runtime_catalog",
             lambda: write_runtime_catalog(manifest, state, journal, write, rollout=True))


def worker_action(manifest, state, host, deadline, verify=False):
    remaining = deadline - time.time()
    if remaining <= 0:
        raise DeployError("worker rollout window expired")
    payload = {"owner": state["id"], "commit": state["commit"], "verify": verify,
               "expiresUtc": deadline, "agentHostSha256": state["artifacts"]["agent_host"]["sha256"],
               "engineImage": state["artifacts"]["engine"]["ref"]}
    result = execute(manifest, "worker_roll", state, host, timeout=min(remaining, 100),
                     worker_rollout=json.dumps(payload, separators=(",", ":")))
    require(result, "owner", state["id"])
    require(result, "commit", state["commit"])
    return result


def roll_workers(manifest, state, journal):
    policy = manifest["workerRollout"]
    server = host_of(manifest, "server")[0]
    expiry = parse_utc(state["planExpiresAtUtc"]).timestamp()
    deadline = min(time.time() + policy["deadlineSeconds"], expiry)
    hosts = [host for host in manifest["hosts"] if host["role"] != "server"]
    progress = state.setdefault("workerRollout", {})
    while time.time() < deadline:
        for host in hosts:
            key = host["id"]
            previous = progress.get(key, {})
            if previous.get("phase") in ("completed", "rejected", "restored"):
                continue
            remaining = deadline - time.time()
            if remaining <= 0:
                break
            def advance():
                require_candidate_health(execute(manifest, "server_health", state, server,
                                                 timeout=min(remaining, 10)), state)
                result = worker_action(manifest, state, host, deadline)
                if result.get("phase") not in ("deferred", "staging", "draining", "recovering",
                                                "completed", "rejected", "restored"):
                    raise DeployError("invalid worker rollout phase")
                roles = result.get("roles")
                if not isinstance(roles, dict) or set(roles) != set(host["workerGenerations"]["candidate"]["controls"]):
                    raise DeployError("worker rollout receipt must cover the configured roles")
                if result["phase"] == "completed":
                    require(result, "roles", dict.fromkeys(roles, "completed"))
                    state["hostVersions"][key] = state["commit"]
                    if host["role"] == "review" and key not in state["reviewHostsRolled"]:
                        state["reviewHostsRolled"].append(key)
                return {"phase": result["phase"], "roles": roles}

            # Waiting hosts do not block healthy hosts from beginning or retiring.
            try:
                started = timestamp()
                receipt = advance()
                progress[key] = receipt
                state.get("workerRolloutErrors", {}).pop(key, None)
                if receipt["phase"] in ("staging", "draining", "completed") and receipt["phase"] != previous.get("phase"):
                    # AGT-5032: a started candidate slot registers its readers; record them from the cohort.
                    reconcile_rollout_catalog(manifest, state, journal, server, deadline)
                for role, status in receipt["roles"].items():
                    if previous.get("roles", {}).get(role) != status:
                        state["steps"].append({"step": f"worker_{status}:{key}:{role}",
                                               "startedAtUtc": started, "endedAtUtc": timestamp(),
                                               "status": "failed" if status in ("rejected", "restored") else "passed"})
                save_json(journal, state)
            except DeployError as error:
                state.setdefault("workerRolloutErrors", {})[key] = str(error)
                save_json(journal, state)
        if len(progress) == len(hosts) and all(item["phase"] in ("completed", "rejected", "restored")
                                                for item in progress.values()):
            if all(item["phase"] == "completed" for item in progress.values()):
                return
            raise DeployError("worker canary failed; see per-host rollout evidence")
        time.sleep(max(0, min(policy["pollSeconds"], deadline - time.time())))
    raise DeployError("worker convergence deadline reached; see per-host rollout evidence")


def resume_workers(args, manifest, journal):
    state, _ = private_json(journal)
    if not state.get("switchAttempted") or not manifest.get("workerRollout"):
        raise DeployError("resume-workers needs an attempted server switch and a worker rollout journal")
    verified = initial_state(args, manifest)
    read_plan(args, manifest, verified)
    if any(state.get(key) != verified.get(key) for key in
           ("commit", "manifest", "manifestSha256", "scriptBindings", "rollbackApproved")) or any(
               state["operatorRequest"][key] != verified["operatorRequest"][key]
               for key in ("candidate", "liveIdentities", "runnerMode", "environment")):
        raise DeployError("worker rollout requires approval of the original release, fleet and adapter binding")
    if state["status"] == "passed":
        return
    if state["planSha256"] != verified["planSha256"]:
        plans = state.setdefault("workerResumePlans", [])
        if not plans or plans[-1]["planSha256"] != verified["planSha256"]:
            plans.append({key: verified[key] for key in ("planId", "planSha256", "planExpiresAtUtc")})
    state["planExpiresAtUtc"] = verified["planExpiresAtUtc"]
    state["switch"]["expiresUtc"] = parse_utc(verified["planExpiresAtUtc"]).timestamp()
    state["status"] = "running"
    save_json(journal, state)
    try:
        if not state.get("serverConfirmed"):
            server = host_of(manifest, "server")[0]
            run_step(state, journal, "server_health_resume", lambda: require_candidate_health(
                execute(manifest, "server_health", state, server, timeout=10), state))
            state["serverConfirmed"] = True
            state["hostVersions"][server["id"]] = state["commit"]
        roll_workers(manifest, state, journal)
        settle_rollout_catalog(manifest, state, journal)
        state["status"] = "passed"
        observe_recovery(manifest, state)
    finally:
        finish_record(state, journal)


def require_candidate_health(result, state):
    for key in ("owned", "healthy", "matched"):
        if not isinstance(result, dict) or result.get(key) is not True:
            raise DeployError(f"server readiness proof requires {key}=true")
    require(result, "commit", state["commit"])


def switch_and_confirm(manifest, state, journal, server):
    deadline = utc() + dt.timedelta(seconds=state["operatorRequest"]["healthDeadlineSeconds"])
    expiry = parse_utc(state["planExpiresAtUtc"])
    if deadline >= expiry:
        raise DeployError("plan window cannot contain the fixed health deadline")
    state["switch"] = {"owner": state["id"], "deadlineUtc": deadline.timestamp(), "expiresUtc": expiry.timestamp(),
                       "commit": state["commit"], "apiImage": state["artifacts"]["api"]["ref"],
                       "webImage": state["artifacts"]["web"]["ref"], "workerPath": state["gateWorkerPath"],
                       "gateRelease": state["gateRelease"], "previous": state["previous"][server["id"]]["value"]}
    if "promotionOperationsImages" in state:
        state["switch"]["operationsImages"] = state["promotionOperationsImages"]
    monotonic_deadline = time.monotonic() + (deadline - utc()).total_seconds()

    def remaining():
        return min(monotonic_deadline - time.monotonic(), (deadline - utc()).total_seconds())

    def switch():
        def activate():
            budget = remaining()
            if budget <= 0:
                raise DeployError("server health deadline expired before activation")
            prod_promotion.recheck(manifest, state)
            budget = remaining()
            if budget <= 0:
                raise DeployError("server health deadline expired during promotion check")
            state["switchAttempted"] = True
            if manifest.get("prodPromotion"):
                state["promotionRecoveryRequired"] = True
            save_json(journal, state)
            require(execute(manifest, "server_switch", state, server, timeout=budget,
                            gate_worker_path=state["gateWorkerPath"]), "switched", True)

        def confirm():
            while (budget := remaining()) > 0:
                try:
                    result = execute(manifest, "server_health", state, server, timeout=min(budget, 10))
                except DeployError:
                    result = None
                if isinstance(result, dict):
                    state["lastServerHealth"] = result
                    save_json(journal, state)
                    if result.get("owned") is False:
                        raise DeployError("server switch ownership changed")
                    if result.get("healthy") is True:
                        require_candidate_health(result, state)
                        if remaining() > 0:
                            return
                time.sleep(max(0, min(2, remaining())))
            raise DeployError("server health deadline expired")

        run_step(state, journal, "server_switch", activate)
        run_step(state, journal, "server_health", confirm)

    try:
        availability_window(manifest, state, journal, "server_switch", switch)
    except DeployError:
        if state.get("switchAttempted"):
            state["rollbackState"] = "approval-required" if not state["rollbackApproved"] else "pending"
            if state.get("lastServerHealth", {}).get("owned") is False:
                state["rollbackState"] = "ownership-lost"
            save_json(journal, state)
            if state["rollbackState"] == "pending":
                time.sleep(max(0, remaining()))
                try:
                    restore_failed_server(manifest, state, journal, server)
                except (DeployError, OSError, ValueError, TypeError, KeyError) as error:
                    print(f"rollback: {error}", file=sys.stderr)
        raise
    state["serverConfirmed"] = True
    state["hostVersions"][server["id"]] = state["commit"]
    record_convergence(state, journal, "server_switch", "server_switch", "server_health")


def restore_failed_server(manifest, state, journal, server):
    if time.time() < state["switch"]["deadlineUtc"]:
        raise DeployError("rollback is available after the fixed health deadline")
    if utc() >= parse_utc(state["planExpiresAtUtc"]):
        raise DeployError("rollback authority expired")
    name = f"rollback:{server['id']}"

    def restore():
        result = invoke_host(command(manifest, "rollback", "server"), values(state, server),
                             state, "rollback", server, timeout=300)
        if isinstance(result, dict) and result.get("owned") is False:
            state["rollbackState"] = "ownership-lost"
            raise DeployError("rollback stopped because server switch ownership changed")
        require(result, "restored", True)
        state["hostVersions"][server["id"]] = state["switch"]["previous"]["commit"]
        state["rollbackState"] = "restored"

    try:
        availability_window(manifest, state, journal, "server_rollback",
                            lambda: run_step(state, journal, name, restore))
    except Exception:
        if state.get("rollbackState") not in ("ownership-lost", "restored"):
            state["rollbackState"] = "restore-unconfirmed"
        raise
    state["status"] = "rolled-back"
    record_convergence(state, journal, "server_rollback", name, name)


def rollback(args, manifest, journal):
    state, _ = private_json(journal)
    state["manifest"] = str(Path(args.manifest).resolve())
    values(state)
    if state.get("commit") != args.commit:
        raise DeployError("rollback commit does not match journal")
    if state.get("rollbackState") == "restored":
        if state["status"] != "rolled-back" and not args.dry_run:
            state["status"] = "rolled-back"
            finish_record(state, journal)
        if state.get("promotionReportStarted") and not args.dry_run:
            prod_promotion.report(manifest, state, state["deployRecord"])
        print("the captured server release was already restored")
        return
    recovery = bool(manifest.get("prodPromotion") and state.get("promotionRecoveryRequired")
                    and not any(step["step"] == "resume" and step["status"] == "passed" for step in state["steps"]))
    if not state.get("switchAttempted") or state.get("serverConfirmed") and not recovery \
            or state.get("rollbackState") == "ownership-lost":
        raise DeployError("journal has no failed server switch eligible for rollback")
    # Ordinary deployments cannot roll back after a durable healthy switch.
    # A gated promotion also requires G5 before its recovery window closes.
    if not recovery and any(step["step"] == "server_health" and step["status"] == "passed" for step in state["steps"]):
        raise DeployError("the candidate server already passed its health deadline")
    # An interrupted coordinator may have activated the switch without recording its outcome;
    # the deadline, the approved plan and the remote ownership check still guard the restore.
    if state.get("lastServerHealth", {}).get("owned") is False:
        raise DeployError("the candidate no longer owns the server switch")
    if args.dry_run:
        print(f"Restore {state['switch']['previous']['commit']} if switch {state['id']} still owns the server")
        return
    original_digest = state["planSha256"]
    observed = load_plan(args, manifest, state, check_plan, parse_utc,
                         parse_utc(state["planAcceptedAtUtc"]), *private_json(args.plan_file),
                         approval=state.get("promotionApproval"))
    server = host_of(manifest, "server")[0]
    fence = state["switch"]
    if state["planSha256"] != original_digest or observed != state["operatorRequest"] \
            or not state["rollbackApproved"] or fence["owner"] != state["id"] \
            or fence["previous"] != observed["liveIdentities"][server["id"]] \
            or any(fence[key] != observed["candidate"][key] for key in ("apiImage", "webImage", "commit")):
        raise DeployError("rollback needs human approval of the original exact plan")
    if manifest.get("prodPromotion") and fence.get("operationsImages") != state.get("promotionOperationsImages"):
        raise DeployError("rollback operations images differ from the approved promotion")
    if bindings := manifest.get("_scriptBindings"):
        state.setdefault("rollbackScriptBindings", []).append(bindings)
    try:
        restore_failed_server(manifest, state, journal, server)
    finally:
        finish_record(state, journal)
        if state.get("promotionReportStarted"):
            prod_promotion.report(manifest, state, state["deployRecord"])


def observe_recovery(manifest, state):
    result = {"status": "pending", "postMerge": "pending"}
    state["recovery"] = result
    if "recovery_observation" not in manifest["commands"]:
        return
    server = host_of(manifest, "server")[0]
    try:
        require_candidate_health(execute(manifest, "server_health", state, server, timeout=10), state)
        receipt = execute(manifest, "recovery_observation", state, timeout=30)
        require_candidate_health(execute(manifest, "server_health", state, server, timeout=10), state)
        require(receipt, "source", "observed")
        require(receipt, "commit", state["commit"])
        checked = parse_utc(receipt.get("checkedAtUtc"))
        confirmation = next(step for step in state["steps"] if step["step"] == "server_health")
        if checked is None or not parse_utc(confirmation["endedAtUtc"]) <= checked <= utc() \
                or utc() - checked > dt.timedelta(minutes=5):
            raise DeployError("recovery observation is stale")
        for key in ("runnerMode", "strategy"):
            if not identifier(receipt.get(key)):
                raise DeployError(f"unverified {key}")
            result[key] = receipt[key]
        for key in ("reattachments", "firstClaims"):
            items = receipt.get(key)
            if not isinstance(items, list) or not all(identifier(item) for item in items):
                raise DeployError(f"unverified {key}")
            result[key] = items
        rejections = receipt.get("dispatchRejections")
        if type(rejections) is not int or rejections < 0:
            raise DeployError("unverified dispatch rejections")
        result["dispatchRejections"] = rejections
        post_merge = receipt.get("firstPostMergeReceipt")
        if post_merge is not None:
            require(post_merge, "commit", state["commit"])
            at = parse_utc(post_merge.get("checkedAtUtc"))
            if not identifier(post_merge.get("id")) or at is None or not parse_utc(
                    confirmation["startedAtUtc"]) <= at <= checked:
                raise DeployError("unverified post-merge receipt")
            result["postMerge"] = post_merge["id"]
        if result["runnerMode"] != state["operatorRequest"]["runnerMode"]:
            result["status"] = "mode-mismatch"
        elif post_merge and result["firstClaims"]:
            if receipt.get("hostVersions") == state["hostVersions"]:
                result["status"] = "verified"
            else:
                result["detail"] = "Current host versions are missing or differ from the rollout"
    except (DeployError, OSError, ValueError, TypeError, KeyError) as error:
        result["status"] = "unverified"
        result["detail"] = str(error)


def finish_record(state, journal, close=True):
    """Project the cumulative journal to the existing AGT-4254 report contract."""
    if state["status"] == "running":
        state["status"] = "failed"
    if close:
        state["endedAtUtc"] = timestamp()
    state["durationSeconds"] = round((parse_utc(state["endedAtUtc"]) -
                                      parse_utc(state["startedAtUtc"])).total_seconds(), 3)
    outcome = {"passed": "succeeded", "rolled-back": "rolled-back"}.get(state["status"])
    if outcome is None:
        outcome = "partial" if state.get("switchAttempted") or any(
            step["step"] == "gate_publish" for step in state["steps"]) else "stopped-before-switch"
    from_commit = state.get("fromCommit")
    # Keep copy/verification details in the private journal, including failed receipts.
    receipt = state.get("preflightReceipt")
    recovery = state.get("recovery", {"status": "pending", "postMerge": "pending"})
    state["deployRecord"] = {
        "id": state["id"], "startedAtUtc": state["startedAtUtc"], "endedAtUtc": state["endedAtUtc"],
        "fromCommit": from_commit if hex_value(from_commit, 40) else None, "toCommit": state["commit"],
        "outcome": outcome, "machines": list(state["previous"]),
        **({"version": state["promotionEvidence"]["releaseId"]} if state.get("promotionEvidence") else {}),
        "externalAvailability": state.get("externalAvailability"), "hostConvergence": state.get("hostConvergence"),
        "steps": [{"name": step["step"], "startedAtUtc": step["startedAtUtc"], "endedAtUtc": step.get("endedAtUtc"),
                   "outcome": {"passed": "succeeded", "running": "skipped", "unknown": "skipped"}.get(
                       step["status"], step["status"]),
                   "note": "Build outcome unknown" if step["status"] == "unknown" else step.get("error")} for step in state["steps"]],
        "rollout": {"promotionDecisionId": state.get("promotionDecisionId"), "planId": state.get("planId"), "requestId": state.get("requestId"),
                    "durationSeconds": state["durationSeconds"], "evidenceStatus": state.get("evidenceStatus"),
                    "preflightResult": receipt.get("result") if isinstance(receipt, dict)
                    and identifier(receipt.get("result")) else None,
                    "preflightSeconds": receipt["seconds"] if isinstance(receipt, dict)
                    and type(receipt.get("seconds")) is int and receipt["seconds"] >= 0 else None,
                    "rollbackState": state.get("rollbackState"), "hostVersions": state["hostVersions"],
                    "reviewHostsRolled": state["reviewHostsRolled"], "recoveryStatus": recovery["status"],
                    "runnerMode": recovery.get("runnerMode"), "strategy": recovery.get("strategy"),
                    "dispatchRejections": recovery.get("dispatchRejections"), "reattachments": recovery.get("reattachments"),
                    "firstClaims": recovery.get("firstClaims"), "firstPostMergeReceipt": recovery["postMerge"]},
    }
    save_json(journal, state)


def print_dry_run(commit, manifest):
    print(f"Deploy {commit}:")
    print("  verify exact operator plan, approval, and API/web preflight")
    for artifact_name in ARTIFACTS[2:]:
        print(f"  build {artifact_name} (parallel)")
    for host in manifest["hosts"]:
        print(f"  snapshot {host['role']} {host['id']}")
    if "artifactRegistry" in manifest:
        print("  stage pinned candidate and rollback images before draining")
        if not manifest.get("workerRollout"):
            print("  build and stage review images through the central builder")
    if manifest.get("workerRollout"):
        print("  hold speculative integration and drain its gates, verify preflight, stage gate worker and switch fenced server")
        print("  runtime_catalog_stage: candidate Studio and gate records before the switch")
        print("  canary, admit, drain and retire each worker generation; record observed candidate slot readers")
        print("  runtime_catalog: retain live, rollback and candidate readers; retire the rest")
        return
    for host in manifest["hosts"]:
        for client in host.get("drainClients", []) if host["role"] in WORK_ROLES else []:
            print(f"  host_drain {host['id']} {client}")
    policy = quiet_policy(manifest)
    print(f"  quiet_point (preflight, work_state, host_status; deadline {policy['deadlineSeconds']} s)")
    for name in ("drain", "integration_switch_window", "preflight_after_drain",
                 "work_state_after_drain", "gate_publish", "gate_verify",
                 "preflight_before_switch", "work_state_before_switch", "server_switch", "server_health",
                 "engine_switch", "engine_health"):
        print(f"  {name}")
    for host in host_of(manifest, "coding"):
        for name in ("coding_install", "coding_health", "model_probe", "host_resume"):
            print(f"  {name} {host['id']}")
    for host in host_of(manifest, "review"):
        build = () if "artifactRegistry" in manifest else ("review_build",)
        for name in ("review_copy", *build, "review_idle", "review_recreate", "review_verify", "host_resume"):
            print(f"  {name} {host['id']}")
    print("  runtime_catalog (retain live, rollback and candidate readers; retire the rest)")
    print("  resume")
    print("  rollback uses the captured journal")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=("snapshot", "propose", "deploy", "rollback", "observe", "report-promotion", "retry-build", "resume-workers"))
    parser.add_argument("commit", help="full Git commit SHA")
    parser.add_argument("--manifest", required=True, help="operator-owned local JSON manifest")
    parser.add_argument("--journal", help="owner-only duration and rollback JSON")
    parser.add_argument("--plan-file", help="private copy of the exact operator deploy plan")
    parser.add_argument("--approval", help="private human approval of the plan SHA-256")
    parser.add_argument("--dry-run", action="store_true")
    parser.add_argument("--cancel-retry", action="store_true", help="cancel an unused artifact retry")
    args = parser.parse_args()
    try:
        if (args.cancel_retry and args.operation != "retry-build") or (args.dry_run and args.operation == "retry-build"):
            raise DeployError("retry-build runs only with a real journal and accepts optional --cancel-retry")
        if not re.fullmatch(r"[0-9a-f]{40}", args.commit):
            raise DeployError("commit must be a full lowercase Git SHA")
        payload = Path(args.manifest).read_bytes()
        manifest = json.loads(payload)
        args.manifest_sha256 = hashlib.sha256(payload).hexdigest()
        validate(manifest)
        prod_promotion.configured(manifest)
        with tempfile.TemporaryDirectory(prefix="networked-adapter-") as scratch:
            if not args.dry_run or args.operation == "snapshot":
                bind_adapter(manifest, Path(scratch))
            if args.operation == "snapshot":
                state = initial_state(args, manifest)
                snapshot(manifest, state)
                print(json.dumps({"manifestSha256": state["manifestSha256"],
                                  "environment": manifest.get("targetEnvironment"),
                                  "liveIdentities": {key: item["value"] for key, item in state["previous"].items()}}))
            elif args.operation == "propose":
                if not prod_promotion.configured(manifest) or args.dry_run:
                    raise DeployError("propose requires a PROD promotion manifest and an exact plan")
                state = initial_state(args, manifest)
                read_plan(args, manifest, state)
                print(json.dumps({"decisionId": state["promotionDecisionId"], "planSha256": state["planSha256"]}))
            elif args.operation == "deploy" and args.dry_run:
                print_dry_run(args.commit, manifest)
            else:
                if not args.journal:
                    raise DeployError("--journal is required")
                journal = Path(args.journal).absolute()
                config = retry_config(manifest)
                if config is not None and args.operation in ("deploy", "retry-build"):
                    directory = Path(config["directory"]).resolve()
                    metadata = directory.stat()
                    if not stat.S_ISDIR(metadata.st_mode) or metadata.st_uid != os.geteuid() or metadata.st_mode & 0o077:
                        raise DeployError("artifact retry directory must be owned by the operator and private")
                    if args.operation == "deploy":
                        plan, _ = private_json(args.plan_file)
                        request = plan.get("operatorRequest") if isinstance(plan, dict) else None
                        request_id = request.get("requestId") if isinstance(request, dict) else None
                        if not identifier(request_id) or journal.resolve() != request_journal(config, request_id):
                            raise DeployError("deployment must use the canonical retry journal for the request")
                    elif journal.resolve().parent != directory:
                        raise DeployError("retry journal must be in the configured directory")
                    journal = journal.resolve()
                journal.parent.mkdir(parents=True, exist_ok=True)
                with journal.with_name(journal.name + ".lock").open("a") as lock:
                    try:
                        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                    except BlockingIOError as error:
                        raise DeployError("the journal is in use") from error
                    if args.operation == "retry-build":
                        state, _ = private_json(journal)
                        retry_build(args, manifest, journal, state)
                    elif args.operation == "resume-workers":
                        if args.dry_run:
                            raise DeployError("resume-workers requires a live approved journal")
                        resume_workers(args, manifest, journal)
                    elif args.operation == "rollback":
                        rollback(args, manifest, journal)
                    elif args.operation == "report-promotion":
                        state, _ = private_json(journal)
                        state["manifest"] = str(Path(args.manifest).resolve())
                        values(state)
                        if (args.dry_run or state["commit"] != args.commit or not state.get("promotionReportStarted")
                                or not state.get("deployRecord")):
                            raise DeployError("a durable promotion deployment report is required")
                        prod_promotion.report(manifest, state, state["deployRecord"])
                    elif args.operation == "observe":
                        state, _ = private_json(journal)
                        state["manifest"] = str(Path(args.manifest).resolve())
                        values(state)
                        if args.dry_run:
                            raise DeployError("observe refreshes the journal and does not have a dry run")
                        if state.get("commit") != args.commit or state.get("status") != "passed":
                            raise DeployError("observation needs the journal of a completed candidate rollout")
                        observe_recovery(manifest, state)
                        finish_record(state, journal, close=False)
                        print(json.dumps(state["deployRecord"]))
                    else:
                        deploy(args, manifest, journal)
    except (DeployError, RuntimeError, OSError, ValueError, KeyError, TypeError) as error:
        print(f"deploy: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
