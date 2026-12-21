"""Serialized DEV environment delivery and release-bound receipts."""

from contextlib import contextmanager
import datetime as dt
import fcntl
import json
from pathlib import Path
import tempfile
import subprocess
import uuid

import deploy_tools as tools
from deploy_tools import RecordError, ScriptError, release_images as images
import dev_delivery_sources as sources
import dev_observations as observations
import rehearsal_receipts as proof
import promotion_soak

RELEASE_ENV = "clusters/dev/studio/release.env"
DEPLOYER = "studio-dev-deployer"
QUALIFICATION_KINDS = (*proof.WORKLOADS, "canary", "retirement")


@contextmanager
def lease(directory, name):
    directory.mkdir(parents=True, exist_ok=True)
    with (directory / (name + ".lock")).open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        yield


def seconds(start, end):
    return max(0, (proof.instant(end) - proof.instant(start)).total_seconds())


def parse_release(text):
    values = dict(line.split("=", 1) for line in text.splitlines() if line and not line.startswith("#"))
    return images.validate({
        "schemaVersion": 1, "release": values["STUDIO_RELEASE"], "commit": values["STUDIO_COMMIT"],
        "images": {key: {"repository": repo, "digest": values[setting]}
                   for key, (repo, setting) in images.IMAGES.items()},
    }, released=True)


def ready_at(resource, sha):
    status = resource.get("status", {})
    generation = resource["metadata"]["generation"]
    return (status.get("lastAppliedRevision", "").rsplit(":", 1)[-1] == sha
            and status.get("observedGeneration") == generation
            and any(condition["type"] == "Ready" and condition["status"] == "True"
                    and condition.get("observedGeneration") == generation
                    for condition in status.get("conditions", [])))


def flux_observation(config, record, environment_commit):
    """The bootstrap applies the environment commit; studio-dev applies the product SHA."""
    def read(kind, name):
        result = tools.run(["kubectl", "--context", config["kubeContext"], "-n", "flux-system",
                            "get", kind, name, "-o", "json", "--request-timeout=20s"], timeout=30)
        return json.loads(result.stdout)

    root = read("kustomizations.kustomize.toolkit.fluxcd.io", config["fluxRoot"])
    studio = read("kustomizations.kustomize.toolkit.fluxcd.io", "studio-dev")
    source = read("gitrepositories.source.toolkit.fluxcd.io", "studio-dev")
    expected = {(entry["repository"], entry["digest"]) for entry in record["images"].values()}
    spec = studio["spec"]
    actual = {(entry["name"], entry.get("digest")) for entry in spec["images"]}
    proof.require(root["spec"]["path"].rstrip("/") in ("./clusters/dev", "clusters/dev")
                  and ready_at(root, environment_commit), "DEV bootstrap has not applied the environment commit")
    proof.require(source["spec"]["ref"].get("commit") == record["commit"]
                  and source["spec"]["url"] == config["fluxProductUrl"]
                  and spec["sourceRef"]["kind"] == "GitRepository"
                  and spec["sourceRef"]["name"] == "studio-dev"
                  and spec["path"] == "./deploy/k8s/overlays/dev"
                  and spec.get("wait") is True
                  and studio["metadata"]["annotations"]["agent-studio/release"] == record["release"]
                  and len(spec["images"]) == len(expected) and actual == expected
                  and all(set(entry) == {"name", "digest"} for entry in spec["images"])
                  and ready_at(studio, record["commit"]),
                  "studio-dev is not healthy at the candidate source and digest set")
    return {"environmentCommit": environment_commit,
            "environmentRevision": root["status"]["lastAppliedRevision"],
            "studioRevision": studio["status"]["lastAppliedRevision"],
            "observedGeneration": studio["status"]["observedGeneration"]}


class Delivery:
    def __init__(self, config, directory):
        self.config = config
        self.directory = directory
        self.waves = directory / "waves"
        self.path = directory / "delivery.json"
        directory.mkdir(parents=True, exist_ok=True)
        self.waves.mkdir(exist_ok=True)

    def state(self):
        if self.path.exists():
            return proof.read(self.path)
        return {"schemaVersion": 1, "environment": "dev", "pending": None, "live": None,
                "pin": None, "pinHistory": [], "held": False, "deployments": [], "supersessions": []}

    def save(self, state):
        proof.write(self.path, state)

    def collect(self):
        with lease(self.directory, "collect"):
            tip, runs, state = sources.snapshot(self.config)
            cursor = self.directory / "collection.json"
            previous = proof.read(cursor) if cursor.exists() else {}
            seen = set(previous["terminalRunIds"]) if cursor.exists() else None
            waves = []
            exact = sources.exact_green(tip, runs, state)
            if exact and exact["commit"] != self.config["bootstrapCommit"]:
                waves.append(exact)
            # Catch green waves that finished between polls, including while
            # builds and a soak are in progress. A historical green permits
            # candidate construction. Only the exact current green permits a switch.
            if seen is not None:
                latest = {}
                for row in runs:
                    if row["status"] != "skipped":
                        latest.setdefault(row["tipSha"], row)
                for sha, row in latest.items():
                    if (sha != tip and sha != self.config["bootstrapCommit"] and row["id"] not in seen
                            and row["status"] == "green" and proof.sha(sha)
                            and sources.ancestor(self.config, sha, tip)):
                        waves.append(sources.wave_fact(row, tip))
            for wave in waves:
                directory = self.waves / wave["commit"]
                directory.mkdir(exist_ok=True)
                path = directory / "wave.json"
                if not path.exists():
                    proof.write(path, wave)
            # Advance only after all wave intents have been persisted.
            terminal_ids = [row["id"] for row in runs if row["status"] != "running"]
            gaps = previous.get("historyGaps", [])
            if seen and len(terminal_ids) >= 512 and not seen.intersection(terminal_ids):
                gaps.append({"at": proof.now(), "developSha": tip, "reason": "post-merge retention window exceeded"})
            proof.write(cursor, {"terminalRunIds": terminal_ids, "observedAt": proof.now(), "developSha": tip,
                                 "historyGaps": gaps})

    def build(self):
        with lease(self.directory, "build"):
            paths = sorted(self.waves.glob("*/wave.json"), key=lambda path: proof.read(path)["observedAt"])
            for path in paths:
                if (path.parent / "candidate.json").exists():
                    continue
                progress_path = path.parent / "build.json"
                progress = proof.read(progress_path) if progress_path.exists() else {}
                if progress.get("retryAfter") and proof.instant(progress["retryAfter"]) > proof.instant(proof.now()):
                    continue
                try:
                    sources.make_candidate(self.config, path.parent, proof.read(path))
                except (RecordError, ScriptError, OSError, ValueError, KeyError, TypeError) as failure:
                    progress = proof.read(progress_path) if progress_path.exists() else {
                        "startedAt": proof.now(), "images": {}}
                    progress.update(lastError=str(failure), retryAfter=(
                        proof.instant(proof.now()) + dt.timedelta(minutes=5)).isoformat())
                    proof.write(progress_path, progress)
                    raise
                return

    def candidate(self, sha):
        path = self.waves / sha / "candidate.json"
        if not path.exists():
            return None
        candidate = proof.read(path)
        record = images.validate(candidate["release"], released=True)
        proof.require(record["commit"] == sha and candidate["wave"] == proof.read(path.parent / "wave.json")
                      and proof.digest(record) == candidate["artifactSha256"]
                      and candidate["sourceSha256"] == candidate["recipe"]["sourceSha256"]
                      and proof.digest(candidate["recipe"]) == candidate["recipeSha256"],
                      "candidate manifest failed integrity checks")
        return candidate

    @contextmanager
    def environment(self):
        environment = tools.dev_git_environment()
        with tempfile.TemporaryDirectory(prefix="studio-dev-env-") as scratch:
            repo = Path(scratch) / "environment"
            tools.run(["git", "clone", "--quiet", "--single-branch", "--no-tags",
                       "--branch", self.config["environmentBranch"], self.config["environmentRepository"], str(repo)],
                      env=environment, timeout=120)
            yield repo, environment

    @staticmethod
    def head(repo):
        return sources.git(repo, "rev-parse", "HEAD").stdout.strip()

    @staticmethod
    def env_at(repo, revision):
        return sources.git(repo, "show", f"{revision}:{RELEASE_ENV}").stdout

    def receipt(self, deployment, kind, started, result, reason, **details):
        candidate = proof.identity(deployment["release"])
        timings = deployment.get("timings", {})
        deployment["receipts"].append(proof.receipt(candidate, kind, "none", started, result, reason,
                                                    **timings, **details))

    def start(self, state, candidate):
        record = candidate["release"]
        with self.environment() as (repo, _):
            base = self.head(repo)
            before = self.env_at(repo, base)
            previous = parse_release(before)
            proof.require(previous["commit"] != record["commit"], "candidate already selected outside delivery journal")
            if state["live"]:
                proof.require(sources.ancestor(self.config, previous["commit"], record["commit"]),
                              "candidate is not a descendant of the current DEV release")
            else:
                proof.require(previous["commit"] == self.config["bootstrapCommit"],
                              "initial DEV release differs from the configured bootstrap commit")
            proof.require(tools.source_schema(self.config["sourceRepository"], record["commit"]) >=
                          tools.source_schema(self.config["sourceRepository"], previous["commit"]), "candidate would downgrade the authority schema")
            if state["live"]:
                proof.require(previous == state["live"]["release"], "DEV release changed outside delivery journal")
            deployment = {
                "operation": "switch", "release": record, "previousRelease": previous,
                "base": base, "startedAt": proof.now(), "commit": None, "receipts": [],
                "timings": {"queueSeconds": seconds(candidate["wave"]["observedAt"], candidate["buildStartedAt"]),
                            "buildSeconds": seconds(candidate["buildStartedAt"], candidate["availableAt"])},
                "availableAt": candidate["availableAt"],
                "phase": "publishing",
            }
            state["deployments"].append(deployment)
            state["pending"] = len(state["deployments"]) - 1
            self.save(state)

    def rollback(self, state):
        proof.require((state["live"] and state["live"]["operation"] == "switch") or state["pending"] is not None,
                      "no controller switch to revert")
        target = (state["deployments"][state["pending"]] if state["pending"] is not None else state["live"])
        proof.require(target["operation"] == "switch" and target["commit"], "no confirmed switch to revert")
        with self.environment() as (repo, _):
            base = self.head(repo)
            proof.require(self.env_at(repo, base) == images.environment_record(target["release"], "dev")
                          and sources.git(repo, "merge-base", "--is-ancestor", target["commit"], base,
                                          check=False).returncode == 0,
                          "the switch is no longer the current DEV release")
            previous = self.env_at(repo, target["commit"] + "^")
            previous_record = parse_release(previous)
            proof.require(tools.source_schema(self.config["sourceRepository"], previous_record["commit"]) >=
                          tools.source_schema(self.config["sourceRepository"], target["release"]["commit"]),
                          "revert would downgrade the authority schema; restore the recorded backup first")
            deployment = {
                "operation": "rollback", "release": previous_record, "previousRelease": target["release"],
                "base": base, "reverts": target["commit"], "startedAt": proof.now(),
                "commit": None, "receipts": [], "phase": "publishing", "targetContents": previous,
            }
            target["phase"] = "reverting"
            # The live projection read from disk is a separate JSON object.
            next(row for row in state["deployments"] if row["commit"] == target["commit"])["phase"] = "reverting"
            state["deployments"].append(deployment)
            state["pending"] = len(state["deployments"]) - 1
            state["held"] = True
            if state["pin"]:
                state["pin"]["cancelledAt"] = proof.now()
            self.save(state)

    def rebase_unpublished_intent(self, state, repo, deployment):
        """Advance the expected head over unrelated environment commits only."""
        head = self.head(repo)
        base = deployment["base"]
        if head == base:
            return
        if sources.git(repo, "merge-base", "--is-ancestor", base, head, check=False).returncode != 0:
            return
        changed = sources.git(repo, "log", "--first-parent", "--format=%H", f"{base}..{head}", "--", RELEASE_ENV).stdout
        if not changed and self.env_at(repo, base) == self.env_at(repo, head):
            deployment.setdefault("previousBases", []).append(base)
            deployment["base"] = head
            self.save(state)

    def verify_publication(self, repo, deployment):
        head = self.head(repo)
        base = deployment["base"]
        proof.require(sources.git(repo, "merge-base", "--is-ancestor", base, head, check=False).returncode == 0,
                      "environment head no longer descends from the switch intent")
        commits = sources.git(repo, "rev-list", "--first-parent", "--reverse", f"{base}..{head}").stdout.split()
        proof.require(bool(commits), "environment commit is not published")
        commit = commits[0]
        parent = sources.git(repo, "rev-parse", commit + "^")
        changed = sources.git(repo, "diff-tree", "--no-commit-id", "--name-only", "-r", commit).stdout.split()
        record = deployment["release"]
        expected = deployment.get("targetContents", images.environment_record(record, "dev"))
        author = sources.git(repo, "show", "-s", "--format=%an", commit).stdout.strip()
        message = sources.git(repo, "show", "-s", "--format=%B", commit).stdout
        subsequent = sources.git(repo, "log", "--first-parent", "--format=%H", f"{commit}..{head}", "--", RELEASE_ENV).stdout
        expected_message = (f"This reverts commit {deployment['reverts']}." if deployment["operation"] == "rollback"
                            else f"Deploy {record['release']} to dev")
        proof.require(parent.stdout.strip() == base and changed == [RELEASE_ENV]
                      and self.env_at(repo, commit) == expected and self.env_at(repo, head) == expected
                      and not subsequent and author == DEPLOYER and expected_message in message,
                      "environment head differs from the journaled switch intent")
        return commit

    def publish(self, state, deployment):
        """Reconcile the remote before retrying any write, including a lost push reply."""
        try:
            with self.environment() as (repo, environment):
                self.rebase_unpublished_intent(state, repo, deployment)
                if self.head(repo) == deployment["base"]:
                    if deployment["operation"] == "switch":
                        wave = sources.eligible_wave(self.config)
                        if not wave or wave["commit"] != deployment["release"]["commit"]:
                            self.receipt(deployment, "switch", deployment["startedAt"], "hold",
                                         "exact green tip changed before the switch")
                            deployment["phase"] = "cancelled"
                            state["pending"] = None
                            self.save(state)
                            return
                        record_path = self.waves / wave["commit"] / "release-images.json"
                        proof.require(images.load(record_path, released=True) == deployment["release"],
                                      "release image record differs from the immutable candidate")
                        tools.run([str(tools.SCRIPTS / "write-env"), "--release", deployment["release"]["release"],
                                   "--record", str(record_path), "--env", "dev", "--repository", str(repo),
                                   "--expected-head", deployment["base"]], env=environment, timeout=1200)
                    else:
                        proof.require(tools.authorize(DEPLOYER, [RELEASE_ENV]), "DEV revert path refused")
                        sources.git(repo, "-c", f"user.name={DEPLOYER}",
                                    "-c", f"user.email={DEPLOYER}@users.noreply.invalid",
                                    "-c", "commit.gpgsign=false", "revert", "--no-edit", deployment["reverts"], env=environment)
                        self.verify_publication(repo, deployment)
                        branch = self.config["environmentBranch"]
                        sources.git(repo, "push", f"--force-with-lease=refs/heads/{branch}:{deployment['base']}",
                                    "origin", f"HEAD:{branch}", env=environment)
            # A fresh clone provides remote proof even if a local push returned success.
            with self.environment() as (repo, _):
                commit = self.verify_publication(repo, deployment)
        except (RecordError, ScriptError, OSError) as failure:
            previous = deployment["receipts"][-1] if deployment["receipts"] else {}
            if previous.get("result") != "hold" or previous.get("reason") != str(failure):
                self.receipt(deployment, "switch", deployment["startedAt"], "hold", str(failure))
            print(f"DEV switch held: {failure}")
            self.save(state)
            return
        deployment["commit"] = commit
        deployment["switchedAt"] = proof.now()
        if "availableAt" in deployment:
            deployment["timings"]["availabilitySeconds"] = seconds(deployment["availableAt"], deployment["switchedAt"])
        deployment["phase"] = "converging"
        deployment["deadline"] = (proof.instant(deployment["switchedAt"])
                                  + dt.timedelta(seconds=self.config["convergenceTimeoutSeconds"])).isoformat()
        self.receipt(deployment, "switch", deployment["startedAt"], "pass", "DEV environment commit confirmed",
                     environmentCommit=commit, operation=deployment["operation"],
                     **({"reverts": deployment["reverts"]} if deployment["operation"] == "rollback" else {}))
        self.save(state)

    def converge(self, state, deployment):
        started = deployment["switchedAt"]
        try:
            proof.require(proof.instant(proof.now()) < proof.instant(deployment["deadline"]), "Flux convergence deadline expired")
            observation = flux_observation(self.config, deployment["release"], deployment["commit"])
            proof.require(proof.instant(proof.now()) < proof.instant(deployment["deadline"]), "Flux convergence deadline expired")
        except (ScriptError, OSError, KeyError, ValueError, TypeError) as failure:
            deployment["lastConvergenceError"] = str(failure)
            if proof.instant(proof.now()) >= proof.instant(deployment["deadline"]):
                deployment["phase"] = "convergence-held"
                deployment.setdefault("timings", {})["convergenceSeconds"] = seconds(started, proof.now())
                self.receipt(deployment, "convergence", started, "hold", "Flux convergence deadline expired",
                             environmentCommit=deployment["commit"], lastObservation=str(failure))
            self.save(state)
            return
        elapsed = seconds(started, proof.now())
        deployment.setdefault("timings", {})["convergenceSeconds"] = elapsed
        self.receipt(deployment, "convergence", started, "pass", "Flux applied both revisions and is healthy", **observation)
        for kind in QUALIFICATION_KINDS:
            self.receipt(deployment, kind, started, "hold", "release-bound DEV rehearsal evidence pending")
        deployment["phase"] = "live"
        state["live"] = deployment
        state["pending"] = None
        if deployment["operation"] == "rollback":
            reverted = next(row for row in state["deployments"] if row["commit"] == deployment["reverts"])
            reverted.update(phase="rolled-back", revertedBy=deployment["commit"])
        self.save(state)
        if deployment["operation"] == "switch":
            self.supersede(state, deployment["release"]["commit"])
            self.save(state)
        self.probe(state)

    def supersede(self, state, newer):
        known = {row["commit"] for row in state["supersessions"]}
        delivered = {row["release"]["commit"] for row in state["deployments"] if row["commit"]}
        for path in self.waves.glob("*/wave.json"):
            older = proof.read(path)["commit"]
            if older != newer and older not in known and older not in delivered and sources.ancestor(self.config, older, newer):
                state["supersessions"].append({"commit": older, "supersededBy": newer, "at": proof.now()})

    def tick(self, state):
        if state["pending"] is not None:
            deployment = state["deployments"][state["pending"]]
            if deployment["phase"] == "publishing":
                self.publish(state, deployment)
            if deployment["phase"] == "converging":
                self.converge(state, deployment)
            return
        if state["live"]:
            if state["live"]["operation"] == "switch":
                self.supersede(state, state["live"]["release"]["commit"])
                self.save(state)
            self.probe(state)
        if state["held"]:
            return
        pin = state["pin"]
        if pin and not pin.get("cancelledAt") and proof.instant(proof.now()) < proof.instant(pin["until"]):
            return
        wave = sources.eligible_wave(self.config)
        if not wave:
            return
        sha = wave["commit"]
        if any(row["release"]["commit"] == sha and row["commit"] for row in state["deployments"]):
            return
        candidate = self.candidate(sha)
        if candidate:
            self.start(state, candidate)
            self.tick(state)

    def retry(self, state):
        proof.require(state["pending"] is not None, "no pending deployment to retry")
        pending = state["deployments"][state["pending"]]
        if pending["phase"] == "convergence-held":
            pending["deadline"] = (proof.instant(proof.now()) + dt.timedelta(
                seconds=self.config["convergenceTimeoutSeconds"])).isoformat()
            pending["phase"] = "converging"
            self.save(state)
        self.tick(state)

    def pin(self, state):
        proof.require(state["pending"] is None and state["live"] and not state["held"], "no settled DEV release to pin")
        proof.require(state["pin"] is None or state["pin"].get("cancelledAt")
                      or proof.instant(state["pin"]["until"]) <= proof.instant(proof.now()), "soak is already booked")
        started = proof.now()
        if state["pin"]:
            state.setdefault("pinHistory", []).append(state["pin"])
        state["pin"] = {"commit": state["live"]["release"]["commit"], "startedAt": started,
                        "until": (proof.instant(started) + dt.timedelta(hours=24)).isoformat()}
        self.save(state)

    def attach_qualification(self, state, path):
        journal = proof.read(path)
        proof.require(state["pending"] is None and state["live"], "no settled DEV release")
        deployment = state["deployments"][next(index for index, row in enumerate(state["deployments"])
                                               if row["commit"] == state["live"]["commit"])]
        identity = proof.identity(deployment["release"])
        proof.require(journal["schemaVersion"] == 1 and bool(journal["runId"])
                      and type(journal["qualificationPassed"]) is bool and type(journal["isolationPassed"]) is bool
                      and journal["candidate"] == identity and journal.get("receipts")
                      and journal["prior"] == proof.identity(deployment["previousRelease"]),
                      "qualification is not for the live candidate")
        digest = proof.digest(journal)
        if digest in deployment.get("qualificationJournals", []):
            return
        for kind in QUALIFICATION_KINDS:
            rows = [row for row in journal["receipts"] if row["kind"] == kind and row["injection"] == "none"]
            proof.require(len(rows) == 1, f"qualification must contain one ordinary {kind} receipt")
            row = rows[0]
            proof.require(all(row.get(key) == value for key, value in identity.items())
                          and proof.instant(deployment["switchedAt"]) <= proof.instant(row["finishedAt"])
                          <= proof.instant(proof.now())
                          and proof.instant(journal["startedAt"]) <= proof.instant(row["startedAt"]) <= proof.instant(row["finishedAt"])
                          and row["result"] in ("pass", "hold", "fail") and row["reason"],
                          "qualification receipt identity or time differs from deployment")
            if kind in proof.WORKLOADS and row["result"] == "pass":
                proof.require(bool(row.get("observationSha256")), "passed workload requires measured observations")
            if kind == "canary" and row["result"] == "pass":
                proof.require(journal.get("isolationPassed") is True
                              and row.get("workloadReceipt") == "workload-W4"
                              and any(r["kind"] == "workload-W4" and r["injection"] == "none"
                                      and r["result"] == "pass" and r.get("canaries") for r in journal["receipts"]),
                              "provider canary requires the passed isolated W4 workload")
            deployment["receipts"].append(row)
        qualification_path = self.directory / "qualifications" / (digest + ".json")
        if qualification_path.exists():
            proof.require(proof.digest(proof.read(qualification_path)) == digest, "retained qualification journal is corrupted")
        else:
            proof.write(qualification_path, journal)
        deployment.setdefault("qualificationJournals", []).append(digest)
        state["live"] = deployment
        self.save(state)

    def probe(self, state):
        """Collect the real DEV non-billable smoke and runtime retirement evidence."""
        deployment = next(row for row in state["deployments"] if row["commit"] == state["live"]["commit"])
        last_canary = next(row for row in reversed(deployment["receipts"]) if row["kind"] == "canary")
        started = proof.now()
        candidate = proof.identity(deployment["release"])
        try:
            api = observations.DevApi(self.config["devTokenFile"])
            sample = observations.check_health(api, uuid.uuid4().hex)
            sample["pods"] = observations.fleet(self.config)
            proof.require(sample["status"] == 200 and sample["commit"] == candidate["commit"]
                          and sample["releaseId"] == candidate["releaseId"], "DEV smoke identity or health mismatch")
            pods = proof.convergence([sample], candidate)
            smoke = {"result": "pass", "sample": sample}
        except (ScriptError, OSError, KeyError, ValueError, TypeError, StopIteration, subprocess.SubprocessError) as failure:
            smoke = {"result": "hold", "reason": str(failure)}
            pods = None
        # The provider canary is controlled by the staffed rehearsal's account cap.
        # A non-billable success cannot qualify its provider workload.
        previous = deployment.get("smoke", {}).get("result")
        deployment["smoke"] = smoke
        if previous != smoke["result"]:
            deployment.setdefault("smokeEvents", []).append({"at": started, **smoke})
            if last_canary["result"] == "hold":
                self.receipt(deployment, "canary", started, "hold", "provider canary evidence pending", smoke=smoke)
        retirement = "hold"
        details = {}
        if pods:
            try:
                readers = api.get("/api/operator/runtime-compatibility/readers")
                rows = readers["readers"]
                proof.require(readers["catalogReadable"] is True and bool(rows)
                              and all(row["resolved"] is True and row["revision"] == candidate["commit"] for row in rows),
                              "old or unresolved runtime readers remain")
                retirement = "pass"
                details = {"pods": pods, "readers": [
                    {key: row.get(key) for key in ("role", "instance", "release", "revision", "integrity", "source", "resolved")}
                    for row in rows]}
            except (ScriptError, KeyError, ValueError, TypeError):
                pass
        last = next(row for row in reversed(deployment["receipts"]) if row["kind"] == "retirement")
        if last["result"] != retirement:
            self.receipt(deployment, "retirement", started, retirement,
                         "all DEV roles and runtime readers reached the candidate" if retirement == "pass"
                         else "old or unresolved runtime readers or pods remain", **details)
        if command := self.config.get("promotionTelemetryCommand"):
            telemetry = {}
            flux_ready = False
            try:
                flux_observation(self.config, deployment["release"], deployment["commit"])
                flux_ready = True
                telemetry = json.loads(tools.run(command, timeout=20).stdout)
                expected_readers = self.config["promotionReaderPrefixes"]
                proof.require(isinstance(expected_readers, list) and len(expected_readers) >= 3
                              and all(isinstance(prefix, str) and prefix for prefix in expected_readers),
                              "required DEV reader inventory is missing")
                observed_readers = details["readers"]
                proof.require(all(any(row["instance"] == prefix or row["instance"].startswith(prefix + "/")
                                      for row in observed_readers) for prefix in expected_readers),
                              "a required DEV reader is absent")
                proof.require(abs((proof.instant(started) - proof.instant(telemetry["at"])).total_seconds()) <= 60,
                              "stale promotion telemetry")
            except (ScriptError, OSError, KeyError, ValueError, TypeError, subprocess.SubprocessError):
                telemetry = {}
            promotion_soak.record_sample(deployment, started, smoke, retirement, telemetry, flux_ready)
        state["live"] = deployment
        self.save(state)
