"""Exercise the coordinator and SSH host helper with a deterministic worker fleet."""

import datetime as dt
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import time
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
sys.path.insert(0, str(Path(__file__).resolve().parent))

from runtime_fleet import API_REPOSITORY, CatalogHost, Release, cohort_response, deploy_spec, publication_holds, reader
import deploy
import remote_host as remote


class WorkerRolloutTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)
        # AGT-5032: the Studio host keeps a real runtime catalog with the previous release's generation.
        self.catalog = CatalogHost(self.root / "studio")
        self.previous_release = self.catalog.register(Release(self.root, 10))
        self.release = self.catalog.register(Release(self.root, 11))
        self.archive_digest = self.release.artifacts()["agent_host"]["sha256"]
        self.old = self.previous_release.commit
        self.commit = self.release.commit
        self.image = "example/engine@sha256:" + self.archive_digest
        self.server = {"id": "server", "role": "server", "target": "server"}
        self.hosts = [self.server, self.host("engine", ["engine"]),
                      self.host("coding", ["coding", "post"]), self.host("gate", ["gate"]),
                      self.host("review", ["review"])]
        self.policy = {"deadlineSeconds": 10, "pollSeconds": 1, "canarySeconds": 5,
                       "previousServerCommit": self.old, "candidateCommit": self.commit}
        self.manifest = {"hosts": self.hosts, "workerRollout": self.policy, "targetEnvironment": self.catalog.installation,
                         "images": {"engine": "example/engine", "api": API_REPOSITORY},
                         "commands": {"worker_roll": ["fixture"]}}
        manifest_path = self.root / "manifest.json"
        manifest_path.write_text(json.dumps(self.manifest))
        self.args = SimpleNamespace(commit=self.commit, manifest=str(manifest_path),
                                    manifest_sha256=deploy.digest(manifest_path.read_bytes()))
        self.state = deploy.initial_state(self.args, self.manifest)
        self.state.update(operatorRequest={"liveIdentities": {"server": self.previous_release.snapshot()},
                                           "healthDeadlineSeconds": 1},
                          planExpiresAtUtc=(deploy.utc() + dt.timedelta(seconds=60)).isoformat(),
                          artifacts={**self.release.artifacts(),
                                     "engine": {"ref": self.image, "sha256": self.archive_digest}})
        self.journal = self.root / "journal.json"
        self.capacity = {host["id"]: True for host in self.hosts[1:]}
        self.running = {(host["id"], "old") for host in self.hosts[1:]}
        self.old_claims = {role: 1 for host in self.hosts[1:] for role in self.slot(host, "previous")["controls"]}
        self.starts = []
        self.stops = []
        self.candidate_claims = set()
        self.actions = []
        self.reject = None
        self.clock = time.time()
        self.switched = False
        self.opened_readers = []
        # A review worker of the previous release still holds an unresolved lease.
        self.leases = [reader("runner", "review/old-lease", "review-old", self.old, None, "review-lease")]
        previous = self.previous_release
        self.catalog.write(deploy_spec(self.catalog, previous, None, [
            {"role": "gate", "release": "gate-old", "archive": "gate_worker"},
            *({"role": item["role"], "release": item["release"], "archive": "agent_host" if item["role"] == "runner"
               else "gate_worker"} for item in self.slot_readers(("old",)))], None), previous)

    def host(self, name, roles):
        host = {"id": name, "role": name, "target": name, "runnerReleaseRoot": str(self.root / name / "releases")}
        release = Path(host["runnerReleaseRoot"]) / self.archive_digest
        release.mkdir(parents=True)
        (release / "COMMIT").write_text(self.commit)
        rollout = {"stateDirectory": str(self.root / name / "rollout"), "capacity": ["capacity", name, "new"]}
        for side, slot, commit in (("previous", "old", self.old), ("candidate", "new", self.commit)):
            rollout[side] = {"id": slot, "commit": commit,
                             "controls": {role: str(self.root / name / slot / role) for role in roles},
                             **{operation: [operation, name, slot] for operation in ("health", "start", "stop")}}
        host["workerGenerations"] = rollout
        return host

    def slot(self, host, side):
        return host["workerGenerations"][side]

    def slot_readers(self, slots=None):
        """Runner and pull-gate readers of the running worker slots, with site-defined release names."""
        found = []
        for host in self.hosts[1:]:
            for side in ("previous", "candidate"):
                descriptor = self.slot(host, side)
                if (slots is None and (host["id"], descriptor["id"]) not in self.running) \
                        or (slots is not None and descriptor["id"] not in slots):
                    continue
                for role in descriptor["controls"]:
                    if role in ("coding", "review"):
                        found.append(reader("runner", f"{host['id']}/{descriptor['id']}/{role}",
                                            f"{role}-{descriptor['id']}", descriptor["commit"]))
                    elif role == "gate":
                        found.append(reader("gate", f"pull:{host['id']}/{descriptor['id']}",
                                            f"pull-gate-{descriptor['id']}", descriptor["commit"], None, "pull-gate"))
        return found

    def cohort(self):
        release = self.release if self.switched else self.previous_release
        gate = reader("gate", "ssh:gate", "fixture" if self.switched else "gate-old", release.commit, None, "ssh-gate")
        return [release.studio(), gate, *self.slot_readers(), *self.leases]

    def acknowledge(self, slot, occupancy):
        for role, path in remote.worker_controls(slot, "requested").items():
            if request := remote.read_worker_json(path):
                ack = path.with_name(path.name.replace("requested", "acknowledged"))
                remote.write_worker_json(ack, {"id": request["id"], "processId": 10,
                                               "activeSlots": occupancy.get(role, 0)})

    def subprocess(self, argv, **kwargs):
        operation, name, slot = argv
        host = next(item for item in self.hosts if item["id"] == name)
        descriptor = self.slot(host, "candidate" if slot == "new" else "previous")
        key = (name, slot)
        body, code = {}, 0
        if operation == "capacity":
            body = {"available": self.capacity[name]}
        elif operation == "start":
            self.starts.append(key)
            self.running.add(key)
            self.acknowledge(descriptor, {})
            if name == self.reject:
                code = 1
        elif operation == "health":
            body = {"healthy": key in self.running, "compatible": True,
                    "commit": descriptor["commit"], "generation": slot,
                    "roles": sorted(descriptor["controls"])}
        elif operation == "stop":
            self.stops.append(key)
            self.running.discard(key)
        return subprocess.CompletedProcess(argv, code, json.dumps(body), "")

    def dispatch(self, manifest, action, state, host=None, timeout=None, **extra):
        self.actions.append(action)
        if action == "worker_roll":
            result = remote.main({"action": "worker_roll", "host": host, "fields": [extra["worker_rollout"]],
                                  "settings": manifest})
            previous, candidate = self.slot(host, "previous"), self.slot(host, "candidate")
            if result["phase"] == "draining":
                # AGT-5032: the candidate's readers resolve before its claims open.
                opened = [item for item in self.slot_readers() if item["instance"].startswith(host["id"] + "/new")
                          or item["instance"] == f"pull:{host['id']}/new"]
                self.assertEqual([], publication_holds(self.catalog, opened))
                self.opened_readers.extend(item["instance"] for item in opened)
                # A claim accepted just before closure remains active and counted.
                if host["role"] == "review" and "review" not in self.candidate_claims:
                    self.old_claims["review"] += 1
                self.acknowledge(previous, self.old_claims)
                self.assertTrue(all(not path.exists() for path in remote.worker_controls(candidate, "requested").values()))
                self.candidate_claims.update(candidate["controls"])
            return result
        if action == "integration_switch_window":
            return {"supported": True, "gateBusy": False}
        if action == "server_switch":
            self.switched = True
            return {"switched": True}
        if action == "runtime_readers":
            return cohort_response(self.catalog, self.cohort())
        if action == "runtime_catalog":
            try:
                return self.catalog.write(json.loads(extra["runtime_catalog"]), self.release)
            except RuntimeError as error:
                raise deploy.DeployError(f"command exited 1: {error}") from error
        if action == "server_health":
            return {"healthy": True, "owned": True, "matched": True, "commit": self.commit}
        if action == "preflight":
            return {"checkedAtUtc": deploy.timestamp(), "allowed": True, "blockers": [],
                    "facts": {"pendingPushes": [], "activeCommits": [], "flights": []}}
        if action == "gate_publish":
            return {"commit": self.commit, "artifactRef": self.state["artifacts"]["gate_worker"]["ref"],
                    "release": "fixture", "workerPath": "/fixture/gate/OrchestratorApi.dll"}
        if action == "gate_verify":
            return {"sha256": self.state["artifacts"]["gate_worker"]["sha256"]}
        self.fail(f"unexpected command: {action}")

    def release_original_work(self, _):
        # The previous generation keeps ownership until its acknowledgement.
        for host in self.hosts[1:]:
            old = self.slot(host, "previous")
            candidate = self.slot(host, "candidate")
            if all(role in self.candidate_claims for role in candidate["controls"]):
                for role in old["controls"]:
                    self.old_claims[role] = max(0, self.old_claims[role] - 1)
                self.acknowledge(old, self.old_claims)

    def deploy(self, on_poll):
        with patch.object(remote.subprocess, "run", side_effect=self.subprocess), \
                patch.object(deploy, "execute", side_effect=self.dispatch), \
                patch.object(deploy, "snapshot", side_effect=lambda _, state: state.update(
                    previous={"server": {"value": self.previous_release.snapshot()}})), \
                patch.object(deploy.time, "time", side_effect=lambda: self.clock), \
                patch.object(deploy.time, "sleep", side_effect=on_poll):
            deploy.run_deploy(self.args, self.manifest, self.state, self.journal, build_complete=True)

    def test_mixed_work_admits_new_claims_before_retiring_after_last_acknowledgement(self):
        checked_overlap = False

        def poll(seconds):
            nonlocal checked_overlap
            if len(self.candidate_claims) == 5 and not checked_overlap:
                checked_overlap = True
                self.assertFalse(self.stops)
                self.assertEqual(2, self.old_claims["review"])
                self.release_original_work(seconds)
                return
            if checked_overlap and self.old_claims["review"] == 1:
                self.assertNotIn(("review", "old"), self.stops)
            self.release_original_work(seconds)

        self.deploy(poll)
        self.assertTrue(checked_overlap)
        self.assertEqual({"engine", "post", "gate", "coding", "review"}, self.candidate_claims)
        self.assertEqual(("review", "old"), self.stops[-1])
        self.assertNotIn("host_drain", self.actions)
        self.assertNotIn("drain", self.actions)
        self.assertEqual(5, sum(step["step"].startswith("worker_completed:") for step in self.state["steps"]))
        self.assertTrue(all(item["phase"] == "completed" for item in self.state["workerRollout"].values()))

    def test_mixed_version_rehearsal_journal_names_observed_readers_and_the_rollback_artifact(self):
        self.deploy(self.release_original_work)

        record = json.loads(self.journal.read_text())
        names = [step["step"] for step in record["steps"]]
        actions = self.actions
        self.assertLess(names.index("runtime_catalog_stage"), names.index("server_switch"))
        self.assertLess(actions.index("runtime_catalog"), actions.index("server_switch"))
        self.assertEqual("runtime_catalog", names[-1])
        # Each candidate slot's readers resolved when its claims opened.
        self.assertEqual({item["instance"] for item in self.slot_readers(("new",))}, set(self.opened_readers))
        # Candidate slot readers were recorded from the cohort while the rollout ran.
        reconciled = {item["instance"] for entry in record["runtimeCatalogReconciled"] for item in entry["readers"]}
        self.assertEqual({item["instance"] for item in self.slot_readers(("new",))}, reconciled)
        catalog = record["runtimeCatalog"]
        self.assertEqual("applied", catalog["status"])
        self.assertEqual([], catalog["unresolvedReaders"])
        observed = {item["instance"] for item in catalog["observedReaders"]}
        self.assertIn("review/old-lease", observed)
        self.assertTrue({item["instance"] for item in self.slot_readers(("new",))} <= observed)
        self.assertFalse(any("/old/" in instance for instance in observed))
        rollback = catalog["retention"]["rollback"]
        self.assertEqual(self.old, rollback["commit"])
        self.assertIn("review-old", {item["release"] for item in rollback["artifacts"]})
        for item in rollback["artifacts"]:
            self.assertTrue((self.catalog.catalog / item["archive"]).is_file())
        self.assertEqual([], catalog["retention"]["retired"])
        self.assertEqual([], publication_holds(self.catalog, self.cohort()))

    def test_capacity_exhaustion_preserves_previous_admission_while_other_hosts_finish(self):
        self.capacity["review"] = False
        self.policy["deadlineSeconds"] = 4
        def exhaust_capacity_window(seconds):
            self.release_original_work(seconds)
            self.clock += seconds
        with self.assertRaisesRegex(deploy.DeployError, "convergence deadline"):
            self.deploy(exhaust_capacity_window)
        self.assertEqual("deferred", self.state["workerRollout"]["review"]["phase"])
        self.assertEqual("completed", self.state["workerRollout"]["coding"]["phase"])
        self.assertIn(("review", "old"), self.running)
        self.assertNotIn(("review", "new"), self.starts)
        self.assertFalse(any(path.exists() for path in remote.worker_controls(
            self.slot(self.hosts[-1], "previous"), "requested").values()))

    def test_one_host_without_spare_capacity_keeps_all_previous_roles_admitting(self):
        for host in self.hosts[1:]:
            host["target"] = "one-host"
            host["workerGenerations"]["stateDirectory"] = str(self.root / "shared-rollout")
            self.capacity[host["id"]] = False
        self.policy["deadlineSeconds"] = 1

        def expire_window(seconds):
            self.clock += seconds

        with self.assertRaisesRegex(deploy.DeployError, "convergence deadline"):
            self.deploy(expire_window)
        self.assertEqual(4, len(self.state["workerRollout"]))
        self.assertTrue(all(item["phase"] == "deferred" for item in self.state["workerRollout"].values()))
        self.assertFalse(self.starts)
        self.assertFalse(self.stops)
        for host in self.hosts[1:]:
            self.assertIn((host["id"], "old"), self.running)
            self.assertFalse(any(path.exists() for path in remote.worker_controls(
                self.slot(host, "previous"), "requested").values()))

    def test_failed_canary_stops_only_candidate_and_reports_per_role(self):
        self.reject = "coding"
        with self.assertRaisesRegex(deploy.DeployError, "canary failed"):
            self.deploy(self.release_original_work)
        self.assertEqual({"coding": "rejected", "post": "rejected"},
                         self.state["workerRollout"]["coding"]["roles"])
        self.assertIn(("coding", "old"), self.running)
        self.assertIn(("coding", "new"), self.stops)
        self.assertNotIn("coding", self.candidate_claims)
        self.assertEqual("completed", self.state["workerRollout"]["review"]["phase"])

    def test_remote_refuses_control_directory_aliases_before_staging(self):
        host = self.hosts[1]
        previous = Path(self.slot(host, "previous")["controls"]["engine"])
        candidate = Path(self.slot(host, "candidate")["controls"]["engine"])
        previous.mkdir(parents=True)
        candidate.parent.mkdir(parents=True)
        candidate.symlink_to(previous, target_is_directory=True)
        with patch.object(deploy, "execute", side_effect=self.dispatch), \
                patch.object(remote.subprocess, "run", side_effect=self.subprocess):
            with self.assertRaisesRegex(RuntimeError, "share a control directory"):
                deploy.worker_action(self.manifest, self.state, host, self.clock + 30, True)
        self.assertFalse(self.starts)
        self.assertFalse(self.stops)

    def test_resume_reconfirms_server_after_lost_coordinator_checkpoint(self):
        original = {"candidate": {"commit": self.commit}, "liveIdentities": {"server": {"commit": self.old}},
                    "runnerMode": "remote", "environment": "fixture"}
        self.state.update(switchAttempted=True, operatorRequest=original, status="failed",
                          planSha256="a" * 64, switch={"expiresUtc": self.clock - 1})
        started = self.state["startedAtUtc"]
        deployment = self.state["id"]
        deploy.save_json(self.journal, self.state)
        new_expiry = deploy.utc() + dt.timedelta(seconds=60)

        def renew_plan(_, __, verified):
            verified.update(operatorRequest=original, planId="renewal", planSha256="b" * 64,
                            planExpiresAtUtc=new_expiry.isoformat())

        with patch.object(deploy, "read_plan", side_effect=renew_plan), \
                patch.object(deploy, "execute", side_effect=self.dispatch), \
                patch.object(deploy, "roll_workers") as roll, \
                patch.object(deploy, "settle_rollout_catalog") as settle:
            deploy.resume_workers(self.args, self.manifest, self.journal)
        recovered = json.loads(self.journal.read_text())
        self.assertEqual(["server_health"], self.actions)
        self.assertEqual(new_expiry.timestamp(), recovered["switch"]["expiresUtc"])
        self.assertEqual(started, recovered["startedAtUtc"])
        self.assertEqual(deployment, recovered["id"])
        self.assertTrue(recovered["serverConfirmed"])
        roll.assert_called_once()
        settle.assert_called_once()

    def test_lost_reply_after_retirement_replays_durable_host_receipt(self):
        host = self.hosts[1]
        request = {"action": "worker_roll", "host": host, "settings": self.manifest,
                   "fields": [json.dumps({"owner": self.state["id"], "commit": self.commit, "verify": False,
                                          "expiresUtc": time.time() + 30, "engineImage": self.image,
                                          "agentHostSha256": self.archive_digest})]}
        with patch.object(remote.subprocess, "run", side_effect=self.subprocess):
            self.assertEqual("staging", remote.main(request)["phase"])
            self.assertEqual("draining", remote.main(request)["phase"])
            self.acknowledge(self.slot(host, "previous"), {})
            remote.main(request)
            replayed = remote.main(request)
        self.assertEqual("completed", replayed["phase"])
        self.assertEqual([("engine", "old")], self.stops)


if __name__ == "__main__":
    unittest.main()
