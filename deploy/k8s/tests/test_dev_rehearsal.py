#!/usr/bin/env python3
"""Deterministic checks of the rehearsal entry points with disposable evidence."""

import argparse
import copy
import datetime as dt
import importlib.machinery
import importlib.util
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

SCRIPTS = Path(__file__).resolve().parents[1] / "scripts"
sys.path.insert(0, str(SCRIPTS))
import rehearsal_receipts as proof  # noqa: E402
from deploy_tools import release_images  # noqa: E402
from dev_observations import WORKLOAD_IMAGES  # noqa: E402

loader = importlib.machinery.SourceFileLoader("dev_rehearsal", str(SCRIPTS / "dev-rehearsal"))
spec = importlib.util.spec_from_loader(loader.name, loader)
rehearsal = importlib.util.module_from_spec(spec)
loader.exec_module(rehearsal)


def record(version, revision):
    return {"schemaVersion": 1, "release": version, "commit": revision * 40,
            "images": {key: {"repository": repo, "digest": "sha256:" + revision * 64}
                       for key, (repo, _) in release_images.IMAGES.items()}}


class RehearsalTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.record = record("v1.2.3", "a")
        self.prior = record("v1.2.2", "b")
        self.candidate = proof.identity(self.record)
        self.config = {"origin": rehearsal.ORIGIN, "namespace": rehearsal.NAMESPACE, "devOrganization": "scratch-dev",
                       "workspaceId": "ws-default", "codingRunner": "runner_dev", "unknownReaderRunner": "runner_gate_dev",
                       "kubeContext": "kori", "providerRoutes": {"codex": ["api.openai.com:443"]}, "canaryMaxUsd": 0.1,
                       "secretReferences": ["studio-dev-key"], "remotes": {code: f"https://github.com/scratch-dev/studio-rehearsal-{code.lower()}" for code in rehearsal.PROJECTS}}
        self.started = (dt.datetime.now(dt.timezone.utc) - dt.timedelta(minutes=5)).isoformat()
        self.projects = [{"shortCode": code, "projectId": f"PROJ-{index:03}", "repositoryRemote": self.config["remotes"][code],
                          "environment": "dev", "tasks": [{"id": f"rehearsal-test-{purpose}", "purpose": purpose, "taskKey": f"{code}-{i}"}
                                                         for i, purpose in enumerate(rehearsal.PROJECTS[code][1], start=1)]}
                         for index, code in enumerate(rehearsal.PROJECTS, start=1)]
        self.pods = [{"workload": workload, "imageKey": key, "uid": workload,
                      "image": f"{self.record['images'][key]['repository']}@{self.candidate['digests'][key]}",
                      "imageId": f"{self.record['images'][key]['repository']}@{self.candidate['digests'][key]}",
                      "ready": True, "terminating": False} for workload, key in WORKLOAD_IMAGES.items()]
        self.samples = [{"id": sample_id, "at": proof.now(), "status": 200, "commit": self.record["commit"],
                         "releaseId": self.record["release"], "pods": self.pods} for sample_id in ("s1", "s2", "lost1", "lost2")]
        reader = {"role": "studio", "instance": "studio", "revision": self.record["commit"], "resolved": True}
        old = {"role": "runner", "instance": "old", "revision": self.prior["commit"], "resolved": True}
        unknown = {"role": "gate", "instance": "pull:unknown", "revision": None, "resolved": False}
        before_data = {"oldFormatResults": {"detail": {"key": "DDATA-1"}}, "journalDigest": "b" * 64, "commit": self.prior["commit"]}
        after_data = before_data | {"commit": self.record["commit"]}
        remote = self.config["remotes"]["DASSET"]
        self.journal = {"schemaVersion": 1, "candidate": self.candidate, "prior": proof.identity(self.prior), "runId": "test",
                        "startedAt": self.started, "receipts": [], "configSha256": proof.digest(self.config), "projects": self.projects,
                        "samples": self.samples, "scheduledSamples": [s["id"] for s in self.samples] + ["lost3"], "droppedSamples": ["lost3"],
                        "readerCaptures": {"known": {"catalogReadable": True, "readers": [reader]}, "final": {"catalogReadable": True, "readers": [reader]},
                                           "overlap": {"catalogReadable": True, "readers": [reader, old]},
                                           "unknown": {"catalogReadable": True, "readers": [reader, unknown]}},
                        "dataCaptures": {"prior": before_data, "restart": after_data, "restore": after_data},
                        "remoteCaptures": {"before": {"remote": remote, "head": "b" * 40},
                                           "published": {"remote": remote, "head": "c" * 40, "integrationStatus": "integrated", "integratedSha": "c" * 7, "taskKey": "DASSET-1"},
                                           "overlap": {"remote": remote, "head": "d" * 40, "integrationStatus": "integrated", "integratedSha": "d" * 7, "taskKey": "DASSET-2"},
                                           "held": {"remote": remote, "head": "d" * 40, "taskKey": "DASSET-3", "blockerType": "runtime-compatibility", "reason": "unknown pull:unknown"}}}
        self.journal_path = self.root / "journal.json"
        self.obs = self.root / "observations"
        self.obs.mkdir()
        for path, data in (("record.json", self.record), ("prior.json", self.prior), ("config.json", self.config)):
            proof.write(self.root / path, data)
        preflight = proof.receipt(proof.identity(self.record, "prod"), "preflight", "none", self.started, "pass", "test",
                                  network="none", apiImage=self.pods[0]["image"])
        proof.write(self.root / "preflight.json", preflight)
        self.create_evidence()

    def evidence(self, name, data):
        proof.write(self.obs / (name + ".json"), {**self.candidate, "runId": "test", "startedAt": self.started,
                                                   "finishedAt": proof.now(), **data})

    def create_evidence(self):
        lease = {"taskKey": "DFAST-1", "leaseId": "first", "runnerId": "runner_dev", "fencingToken": 1,
                 "acquiredAt": self.started, "expiresAt": self.started, "observedAt": self.started}
        renewed = lease | {"expiresAt": proof.now()}
        settled = lease | {"outcome": "Released"}
        baseline = {"workload": "routine", "requests": 20, "errors": 0, "fatalErrors": 0, "p95Milliseconds": 20,
                    "queueSeconds": 1, "throttledSeconds": 0}
        baseline["budgets"] = {key: 0 for key in ("errors", "fatalErrors", "p95Milliseconds", "queueSeconds", "throttledSeconds")}
        common = {"baseline": baseline, "measured": baseline, "expectedSamples": ["s1", "s2"]}
        publish = {"commit": "c" * 40, "receiptId": "compatibility-proof", "result": "published", "readers": ["studio"]}
        self.evidence("workload-W1", common | {"claim": lease, "renew": renewed, "settle": settled,
                      "review": {"outcome": "passed"}, "gate": {"outcome": "passed"}, "publication": publish,
                      "readerCapture": "known", "remoteBeforeCapture": "before", "remoteAfterCapture": "published"})
        switched = proof.now()
        across = {"before": lease, "after": lease | {"observedAt": (proof.instant(switched) + dt.timedelta(seconds=1)).isoformat(), "outcome": "settled"}}
        self.evidence("workload-W2", common | {"review": {key: value | {"taskKey": "DLONG-1"} for key, value in across.items()},
                      "gate": {key: value | {"taskKey": "DLONG-2"} for key, value in across.items()}, "switchedAt": switched,
                      "publication": publish | {"commit": "d" * 40, "readers": ["studio", "old"]}, "readerCapture": "overlap",
                      "remoteBeforeCapture": "published", "remoteAfterCapture": "overlap"})
        self.evidence("workload-W3", common | {"oldFormatBeforeCapture": "prior", "oldFormatAfterRestartCapture": "restart", "oldFormatAfterRestoreCapture": "restore",
                      "sameSchemaRollback": {"fromSchema": 1, "toSchema": 1, "observedCommit": self.prior["commit"], "restoredCandidate": self.record["commit"]},
                      "schemaAdvanceRestore": {"fromSchema": 1, "toSchema": 2, "backupId": "backup-one", "verified": True, "restoredSchema": 1}})
        self.evidence("stress", {"requests": 20, "providerCalls": 0, "result": "passed", "samples": self.samples * 5})
        self.evidence("workload-W4", common | {"canaries": [{"meterLabel": "agt-dev", "route": "codex", "calls": 1, "costUsd": 0.02, "outcome": "passed"}],
                      "quota": {"hold": "limit", "recovery": "renewed"}, "access": {"prodWork": "rejected", "prodRepository": "rejected", "prodDeploy": "rejected"}})
        self.evidence("lost-sample", {"expectedSamples": ["lost1", "lost2", "lost3"]})
        self.evidence("unknown-reader", {"beforeCapture": "known", "unknownCapture": "unknown", "remoteBeforeCapture": "overlap", "remoteAfterCapture": "held"})
        reclaim = lease | {"leaseId": "second", "fencingToken": 2, "acquiredAt": proof.now(), "taskKey": "DLONG-3"}
        self.evidence("dropped-lease", {"claim": lease | {"taskKey": "DLONG-3"}, "reclaim": reclaim, "staleRenewal": "StaleToken", "settle": reclaim | {"outcome": "Released"}})
        self.evidence("blocked-downgrade", {"currentSchema": 2, "targetSchema": 1, "target": proof.identity(self.prior)})
        self.evidence("fixture-inventory", {"projects": self.projects, "openLeases": [], "secretReferences": [{"name": "studio-dev-key", "environment": "dev"}],
                      "outboundConnections": ["api.openai.com:443", "github.com:443", "ghcr.io:443"], "captureComplete": True})

    def run_finish(self):
        proof.write(self.journal_path, self.journal)
        isolation = proof.read(Path(__file__).parent / "fixtures/dev-isolation/inventory.json")
        isolation["dev"]["release"] = {"release": self.record["release"], "commit": self.record["commit"]}
        proof.write(self.root / "isolation.json", isolation)
        result = subprocess.run([sys.executable, str(SCRIPTS / "dev-rehearsal"), "reset-and-run", "--record", str(self.root / "record.json"),
                                 "--downgrade-record", str(self.root / "prior.json"), "--config", str(self.root / "config.json"), "--journal", str(self.journal_path),
                                 "--observations", str(self.obs), "--preflight", str(self.root / "preflight.json"), "--isolation", str(self.root / "isolation.json")], capture_output=True, text=True)
        return result, proof.read(self.journal_path)

    def test_exact_release_workloads_and_separate_injections(self):
        result, journal = self.run_finish()
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        actual = {row["injection"]: row for row in journal["receipts"] if row["injection"] != "none"}
        self.assertEqual({name: expected for name, (_, expected) in proof.INJECTIONS.items()}, {name: row["result"] for name, row in actual.items()})
        for injection, reason in (("lost-sample", "lost3"), ("unknown-reader", "pull:unknown"), ("dropped-lease", "second"), ("blocked-downgrade", "current schema 2, target schema 1")):
            self.assertIn(reason, actual[injection]["reason"])
            self.assertEqual(self.record["release"], actual[injection]["releaseId"])
            self.assertEqual(self.candidate["digests"], actual[injection]["digests"])
        self.assertFalse((self.root / "blocked-switch").exists())
        self.assertTrue(journal["qualificationPassed"])
        self.assertTrue((self.root / "fixture-inventory.json").exists())

    def test_missing_injection_and_unexpected_destination_never_qualify(self):
        (self.obs / "unknown-reader.json").unlink()
        inventory = proof.read(self.obs / "fixture-inventory.json")
        inventory["outboundConnections"].append("prod.example:443")
        inventory["secretReferences"].append({"name": "studio-prod-key", "environment": "prod"})
        proof.write(self.obs / "fixture-inventory.json", inventory)
        result, journal = self.run_finish()
        self.assertNotEqual(0, result.returncode)
        self.assertFalse(journal["qualificationPassed"])
        self.assertTrue(proof.read(self.root / "fixture-inventory.json")["secretReferences"][-1]["belongsToProd"])
        self.assertEqual(["prod.example:443"], proof.read(self.root / "access-check.json")["unexpected"])

    def test_wrong_release_and_stale_lease_hold(self):
        w1 = proof.read(self.obs / "workload-W1.json")
        w1["digests"] = proof.identity(self.prior)["digests"]
        proof.write(self.obs / "workload-W1.json", w1)
        dropped = proof.read(self.obs / "dropped-lease.json")
        dropped["reclaim"]["fencingToken"] = dropped["claim"]["fencingToken"]
        proof.write(self.obs / "dropped-lease.json", dropped)
        result, journal = self.run_finish()
        self.assertNotEqual(0, result.returncode)
        self.assertIn("mismatch", next(row for row in journal["receipts"] if row["kind"] == "workload-W1" and row["injection"] == "none")["reason"])
        self.assertEqual("hold", next(row for row in journal["receipts"] if row["injection"] == "dropped-lease")["result"])

    def test_sample_dropped_before_append(self):
        journal = copy.deepcopy(self.journal)
        args = argparse.Namespace(token_file="ignored", sample_id="drop-real", drop=True, journal=self.journal_path)
        with patch.object(rehearsal, "DevApi"), patch.object(rehearsal, "check_health", return_value=self.samples[0]), patch.object(rehearsal, "fleet", return_value=self.pods):
            rehearsal.sample(args, journal, self.config)
        saved = proof.read(self.journal_path)
        self.assertIn("drop-real", saved["scheduledSamples"])
        self.assertIn("drop-real", saved["droppedSamples"])
        self.assertNotIn("drop-real", [row["id"] for row in saved["samples"]])

    def test_preflight_uses_pinned_digest_and_exports_only_receipt(self):
        output = self.root / "offline.json"
        args = argparse.Namespace(output=output, deadline=30)
        image = self.pods[0]["image"]
        complete = subprocess.CompletedProcess([], 0, f"Preflight of {image}, deadline 30s\nprivate diagnostic\nresult=healthy seconds=5\n", "")
        with patch.object(rehearsal.subprocess, "run", return_value=complete) as run:
            self.assertEqual(0, rehearsal.preflight(args, self.record))
        self.assertEqual(self.candidate["digests"]["api"], run.call_args.args[0][-2])
        saved = proof.read(output)
        self.assertEqual("prod", saved["environment"])
        self.assertEqual("none", saved["network"])
        self.assertNotIn("private diagnostic", output.read_text())

    def test_missing_sample_without_deliberate_drop_cannot_qualify(self):
        self.journal["droppedSamples"] = []
        result, journal = self.run_finish()
        self.assertNotEqual(0, result.returncode)
        row = next(row for row in journal["receipts"] if row["injection"] == "lost-sample")
        self.assertEqual("hold", row["result"])
        self.assertNotIn("observationSha256", row)

    def test_export_repositories_are_executable(self):
        output = self.root / "repos"
        rehearsal.export_repositories(output)
        for folder in output.iterdir():
            self.assertTrue((folder / ".agent-studio/prepare").exists())
            subprocess.run(["sh", "-n", "check.sh"], cwd=folder, check=True)
            if folder.name != "studio-rehearsal-dlong":
                subprocess.run(["sh", "check.sh"], cwd=folder, check=True)

    def test_seed_retry_reuses_registry_and_task_identities(self):
        class Api:
            def __init__(self):
                self.projects = []
                self.cards = {}

            def get(self, path):
                if path == "/api/projects?includeArchived=true":
                    return self.projects
                project = path.split("project=")[1]
                return list(self.cards.get(project, {}).values())

            def find_task(self, project_id, task_id):
                return self.cards.get(project_id, {}).get(task_id)

            def post(self, path, body):
                if path == "/api/projects":
                    project = body | {"id": f"PROJ-{len(self.projects) + 1:03}", "archived": False}
                    self.projects.append(project)
                    return project
                cards = self.cards.setdefault(body["project"], {})
                self.assert_absent(cards, body["id"])
                task = {"id": body["id"], "key": f"TASK-{len(cards) + 1}", "state": body["targetState"]}
                cards[task["id"]] = task
                return {"id": task["id"], "taskKey": task["key"]}

            @staticmethod
            def assert_absent(cards, key):
                if key in cards:
                    raise AssertionError("duplicate create")

        api = Api()
        first = rehearsal.seed(api, self.config, "test")
        second = rehearsal.seed(api, self.config, "test")
        self.assertEqual(first, second)
        self.assertEqual(4, len(api.projects))
        self.assertEqual(sum(len(project[1]) for project in rehearsal.PROJECTS.values()), sum(map(len, api.cards.values())))


if __name__ == "__main__":
    unittest.main()
