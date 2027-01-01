#!/usr/bin/env python3
"""Exercise the same qualification and artifact selection used by networked deploy."""

import argparse
import copy
import datetime as dt
import json
from pathlib import Path
import sys
import subprocess
import tempfile
import unittest
from unittest.mock import patch

PACKAGE = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(PACKAGE / "scripts"))
sys.path.insert(0, str(PACKAGE.parent / "networked"))
import deploy
import prod_promotion
import promotion_soak
import rehearsal_receipts as proof
from deploy_tools import release_images

NOW = dt.datetime(2026, 12, 21, 12, tzinfo=dt.timezone.utc)
SHA = "a" * 40


class PromotionTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)
        record = {"schemaVersion": 1, "release": f"v1.2.3-dev.sha{SHA}", "commit": SHA,
                  "images": {name: {"repository": repo, "digest": "sha256:" + "f" * 64}
                             for name, (repo, _) in release_images.IMAGES.items()}}
        self.identity = proof.identity(record)
        switched = NOW - dt.timedelta(hours=25)
        admitted = NOW - dt.timedelta(hours=24)
        wave_dir = self.root / "waves" / SHA
        wave = {"commit": SHA, "runId": "green-wave"}
        proof.write(wave_dir / "wave.json", wave)
        proof.write(wave_dir / "release-images.json", record)
        proof.write(wave_dir / "candidate.json", {"release": record, "wave": wave,
                                                  "artifactSha256": proof.digest(record)})
        receipts = [{**self.identity, "kind": kind, "injection": "none", "result": "pass",
                     "finishedAt": admitted.isoformat()} for kind in
                    ("switch", "convergence", *proof.WORKLOADS, "canary", "retirement")]
        journal = {"candidate": self.identity, "qualificationPassed": True, "isolationPassed": True,
                   "receipts": [{**self.identity, "kind": kind, "injection": injection,
                                 "result": result, "observationSha256": "f" * 64}
                                for injection, (kind, result) in proof.INJECTIONS.items()]}
        journal_hash = proof.digest(journal)
        proof.write(self.root / "qualifications" / (journal_hash + ".json"), journal)
        live = {"operation": "switch", "phase": "live", "commit": "b" * 40,
                "release": record, "switchedAt": switched.isoformat(), "receipts": receipts,
                "qualificationJournals": [journal_hash],
                "promotionSamples": [{**self.identity, "at": (admitted + dt.timedelta(minutes=i)).isoformat(),
                                      "health": True, "readersReady": True, "converged": True, "runtimeGreen": True,
                                      "baselineSha256": "e" * 64}
                                     for i in range(1441)]}
        self.state = {"environment": "dev", "pending": None, "live": live}
        self.manifest_sha = "c" * 64
        self.plan_sha = "d" * 64
        self.plan = {"expiresAtUtc": (NOW + dt.timedelta(minutes=30)).isoformat(),
                     "operatorRequest": {"environment": "agt-prod", "liveIdentities": {"server": {"environmentSettingsSha256": "e" * 64}},
                                         "candidate": {
                         "commit": SHA, "apiImage": "registry.example/studio/api@" + self.identity["digests"]["api"],
                         "webImage": "registry.example/studio/web@" + self.identity["digests"]["web"]}}}
        artifacts = {}
        for name in deploy.BUILD_ARTIFACTS:
            if name in deploy.ARCHIVES:
                ref = self.root / (name + ".tar.gz")
                ref.write_bytes(name.encode())
                artifacts[name] = {"ref": str(ref), "sha256": deploy.digest(ref.read_bytes()), "commit": SHA}
            else:
                artifacts[name] = {"ref": "registry.example/studio/engine@sha256:" + "e" * 64,
                                   "sha256": "e" * 64, "commit": SHA}
        self.readiness = {"environment": "agt-prod", "planSha256": self.plan_sha,
                          "manifestSha256": self.manifest_sha, "releaseId": record["release"], "commit": SHA,
                          "digests": self.identity["digests"], "checkedAt": NOW.isoformat(),
                          **dict.fromkeys(("targetApproved", "settingsPinned", "retainedImages", "retainedArchives",
                                           "backupVerified", "restoreVerified", "quietPoint", "admissionChecked"), True),
                          "backupId": "backup-one", "settingsSha256": "e" * 64,
                          "schemaCompatible": True, "rollbackApproved": True, "networkedArtifacts": artifacts,
                          "runnerImageDigest": self.identity["digests"]["runner"],
                          "networkedReviewImages": {"review": {"imageRef": "review-ref"}},
                          "operationsImages": {key: "registry.example/studio/" + key + "@" + self.identity["digests"][key]
                                               for key in ("operations-server", "operations-agent")}}
        self.config = {"devJournal": str(self.root), "readinessFile": str(self.root / "ready.json"),
                       "project": "Agent Studio", "origin": "https://prod.example.invalid"}
        self.save()

    def save(self):
        proof.write(self.root / "delivery.json", self.state)
        proof.write(self.root / "ready.json", self.readiness)

    def qualify(self, now=NOW):
        self.save()
        return prod_promotion.qualify(self.config, {"manifestSha256": self.manifest_sha},
                                      self.plan, self.plan_sha, now)

    def test_exact_release_passes_and_uses_retained_artifacts_without_build(self):
        evidence, readiness = self.qualify()
        self.assertEqual(self.identity["digests"], evidence["digests"])
        manifest = {"targetEnvironment": "agt-prod", "artifactRegistry": "registry.example",
                    "prodPromotion": self.config, "images": {"api": "registry.example/studio/api",
                                                              "web": "registry.example/studio/web"}}
        state = {"commit": SHA, "operatorRequest": self.plan["operatorRequest"], "artifacts": {},
                 "promotionArtifacts": readiness["networkedArtifacts"]}
        with patch.object(deploy, "build_one", side_effect=AssertionError("promotion rebuilt an artifact")):
            deploy.build_artifacts(manifest, state, self.root / "deploy.json")
        self.assertEqual(set(deploy.ARTIFACTS), set(state["artifacts"]))
        self.assertEqual(self.plan["operatorRequest"]["candidate"]["apiImage"], state["artifacts"]["api"]["ref"])

    def test_networked_plan_entry_point_consumes_the_exact_qualified_decision(self):
        plan = self.plan
        plan.update(id="plan-1", targetVersion=SHA, evidenceGaps=[],
                    steps=[{"order": i, "kind": kind} for i, kind in enumerate(deploy.ORDER, 1)])
        request = plan["operatorRequest"]
        request.update(requestId="request-1", manifestSha256=self.manifest_sha, runnerMode="manual",
                       healthDeadlineSeconds=30, rollbackCommit="b" * 40)
        request["liveIdentities"]["server"]["commit"] = "b" * 40
        request["verification"] = {"commit": SHA, "checkedAtUtc": NOW.isoformat(), "source": "observed",
                                   "logDigest": "c" * 64, "planDigest": "c" * 64, "outcome": "passed"}
        request["preflight"] = {"candidate": request["candidate"], "environment": "agt-prod", "hostId": "server",
                                "checkedAtUtc": NOW.isoformat(), "source": "observed", "logDigest": "c" * 64,
                                "result": "healthy", "exitCode": 0, "seconds": 1}
        path = self.root / "plan.json"
        proof.write(path, plan)
        self.plan_sha = deploy.digest(path.read_bytes())
        self.readiness["planSha256"] = self.plan_sha
        self.save()
        manifest = {"targetEnvironment": "agt-prod", "artifactRegistry": "registry.example",
                    "prodPromotion": self.config, "hosts": [{"id": "server", "role": "server"}]}
        args = argparse.Namespace(plan_file=str(path), approval=None)
        state = {"commit": SHA, "manifestSha256": self.manifest_sha}
        response = {"decisionId": "DEC-AGT-1", "planSha256": self.plan_sha, "approved": True}
        with patch.object(deploy, "utc", return_value=NOW), patch.object(prod_promotion, "send", return_value=response):
            deploy.read_plan(args, manifest, state)
        self.assertTrue(state["rollbackApproved"])
        self.assertEqual(self.plan_sha, state["planSha256"])
        self.assertEqual("DEC-AGT-1", state["promotionDecisionId"])
        self.assertEqual(self.identity["digests"], state["promotionEvidence"]["digests"])

    def test_live_decision_is_checked_again_and_owner_hold_stops_forward_promotion(self):
        state = {"manifestSha256": self.manifest_sha}
        response = {"decisionId": "DEC-AGT-1", "planSha256": self.plan_sha, "approved": True}
        with patch.object(prod_promotion, "send", return_value=response) as authority:
            prod_promotion.authorize(self.config, state, self.plan, self.plan_sha, NOW, True)
            self.assertEqual("propose", authority.call_args.args[1])
            self.assertEqual("DEC-AGT-1", state["promotionDecisionId"])
            authority.return_value = {**response, "approved": False, "reason": "Owner hold"}
            with self.assertRaisesRegex(deploy.DeployError, "Owner hold"):
                prod_promotion.authorize(self.config, state, self.plan, self.plan_sha, NOW, False)
            self.assertEqual("check", authority.call_args.args[1])

    def test_stale_gap_red_health_missing_reader_and_runtime_error_hold(self):
        original = copy.deepcopy(self.state)
        for mutate in (
            lambda rows: rows.pop(100),
            lambda rows: [rows[i].update(health=False) for i in (100, 101)],
            lambda rows: rows[100].update(readersReady=False),
            lambda rows: rows[100].update(runtimeGreen=False),
            lambda rows: rows[100].update(commit="b" * 40),
        ):
            self.state = copy.deepcopy(original)
            mutate(self.state["live"]["promotionSamples"])
            with self.assertRaises(deploy.DeployError):
                self.qualify()
        self.state = original
        with self.assertRaises(deploy.DeployError):
            self.qualify(NOW + dt.timedelta(minutes=2))

    def test_red_prod_verification_stops_rollout(self):
        manifest = {"targetEnvironment": "agt-prod", "artifactRegistry": "registry.example",
                    "prodPromotion": {**self.config, "verifyCommand": ["prod-observe"]}}
        state = {"commit": SHA, "planSha256": self.plan_sha, "promotionEvidence": self.identity}
        row = {"phase": "edge", "commit": SHA, "planSha256": self.plan_sha,
               "edgeAvailable": False, "checkedAt": NOW.isoformat(),
               "serverDigests": {key: value for key, value in self.identity["digests"].items() if key != "runner"}}
        with patch.object(prod_promotion.subprocess, "run",
                          return_value=subprocess.CompletedProcess([], 0, json.dumps(row), "")):
            with self.assertRaisesRegex(deploy.DeployError, "edgeAvailable"):
                prod_promotion.verify_live(manifest, state, "edge")
        self.assertNotIn("promotionVerification", state)

    def test_wrong_digest_missing_backup_unapproved_target_and_new_deployment_hold(self):
        for key in ("backupVerified", "targetApproved", "settingsPinned", "retainedArchives"):
            self.readiness[key] = False
            with self.assertRaises(deploy.DeployError):
                self.qualify()
            self.readiness[key] = True
        self.plan["operatorRequest"]["candidate"]["apiImage"] = "registry.example/studio/api@sha256:" + "0" * 64
        with self.assertRaises(deploy.DeployError):
            self.qualify()
        self.plan["operatorRequest"]["candidate"]["apiImage"] = "registry.example/studio/api@" + self.identity["digests"]["api"]
        self.state["pending"] = 1
        with self.assertRaises(deploy.DeployError):
            self.qualify()


if __name__ == "__main__":
    unittest.main()
