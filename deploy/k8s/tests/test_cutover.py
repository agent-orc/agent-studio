#!/usr/bin/env python3
"""Exercise the operator command contracts with isolated observations."""

import copy
import json
import os
import shutil
import sys
from unittest.mock import patch
import runpy
from pathlib import Path
import subprocess
import tempfile
import unittest

SCRIPTS = Path(__file__).resolve().parents[1] / "scripts"

sys.path.insert(0, str(SCRIPTS))
sys.path.insert(0, str(Path(__file__).resolve().parent))
import cutover_inventory


class CutoverTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)

    def write(self, name, value):
        path = self.root / name
        path.write_text(json.dumps(value))
        return str(path)

    def test_separate_histories_and_timing(self):
        previous, candidate = "a" * 40, "b" * 40
        self.write("delivery.json", {"environment": "dev", "deployments": [
            {"release": {"commit": candidate, "release": "candidate"}, "operation": "switch",
             "receipts": [{"kind": "convergence", "result": "pass", "finishedAt": "2026-12-20T01:00:00Z"}]},
            {"release": {"commit": previous, "release": "previous"}, "operation": "switch",
             "receipts": [{"kind": "convergence", "result": "hold"}]}]})
        prod = self.write("prod.json", {"runningRevision": previous, "releases": [
            {"revision": previous, "atUtc": "2026-12-19T00:00:00Z", "timeBasis": "deploy"},
            {"revision": candidate, "atUtc": "2026-12-21T02:00:00Z", "timeBasis": "deploy", "running": False}]})
        version = self.write("prod-version.json", {"commit": previous, "tag": "v1.2.3", "dirty": False, "legacy": False})
        result = subprocess.run([str(SCRIPTS / "release-history"), "--dev-journal", str(self.root),
                                 "--prod-releases", prod, "--prod-version", version, "--dev-commit", candidate, "--commit", candidate,
                                 "--integrated-at", "2026-12-20T00:00:00Z"],
                                check=True, capture_output=True, text=True)
        report = json.loads(result.stdout)
        self.assertEqual(report["dev"]["runningRevision"], candidate)
        self.assertEqual(report["prod"]["runningRevision"], previous)
        self.assertEqual(report["prod"]["runningRelease"], "v1.2.3")
        self.assertEqual([row["revision"] for row in report["dev"]["releases"]], [candidate])
        self.assertEqual(len(report["prod"]["releases"]), 2)
        self.assertEqual(report["timing"], {"devSeconds": 3600, "prodSeconds": 93600})

    def test_drill_observations(self):
        before = {"environment": "agt-prod", "edgeAvailable": True,
                  "cardOwnership": {"AGT-1": "prod-project"},
                  "runnerAdmission": {"runner_1": "open"}, "deployIdentity": {"reporterId": "prod"}}
        config = self.write("config.json", {"environment": "dev"})
        # The command reads one observation per invocation, as the live observer does.
        observer = self.root / "observer.py"
        observer.write_text("import json, pathlib, sys\np = pathlib.Path(sys.argv[1])\n"
                            "rows = json.loads(p.read_text())\nprint(json.dumps(rows.pop(0)))\n"
                            "p.write_text(json.dumps(rows))\n")
        for field in (None, "cardOwnership", "runnerAdmission", "deployIdentity"):
            with self.subTest(field=field):
                after = copy.deepcopy(before)
                if field:
                    after[field] = {"changed": "changed"}
                observations = self.write("observations.json", [before, after])
                receipt = self.root / f"{field}.json"
                result = subprocess.run([str(SCRIPTS / "drill-dev-outage"), "--dry-run",
                                         "--config", config, "--journal", str(self.root / "journal"),
                                         "--result", str(receipt), "--observe-command",
                                         json.dumps(["python3", str(observer), observations])],
                                        capture_output=True, text=True)
                self.assertEqual(result.returncode, 1 if field else 0, result.stderr)
                record = json.loads(receipt.read_text())
                self.assertEqual(record["changed"], [field] if field else [])
                self.assertEqual(record["status"], "fail" if field else "dry-run-pass")

    def test_archive_inventory_reads_every_page(self):
        def get(path):
            if "/archive?" not in path:
                return [{"key": "AGT-1"}]
            if "offset=0" in path:
                return {"items": [{"key": "AGT-2"}], "total": 2}
            return {"items": [{"key": "AGT-3"}], "total": 2}

        self.assertEqual(cutover_inventory.card_keys(get, "prod"), {"AGT-1", "AGT-2", "AGT-3"})

    def test_dev_data_rejects_foreign_archived_card(self):
        journal = self.write("qualification.json", {
            "candidate": {"environment": "dev"}, "projects": [{"projectId": "dev",
                "shortCode": "DDATA", "repositoryRemote": "https://example.invalid/rehearsal",
                "environment": "dev", "belongsToProd": False, "tasks": [{"taskKey": "DDATA-1"}]}]})
        module = runpy.run_path(str(SCRIPTS / "check-dev-data"))
        responses = {
            "/api/projects?includeArchived=true": [{"id": "dev", "shortCode": "DDATA",
                                                   "repositoryUrl": "https://example.invalid/rehearsal"}],
            "/api/tasks/?project=dev&includeFixtures=true": [],
            "/api/tasks/archive?project=dev&includeFixtures=true&offset=0&limit=200":
                {"items": [{"key": "DDATA-1"}], "total": 1}}
        argv = ["check-dev-data", "--token-file", "fixture", "--qualification", journal]
        with patch.object(sys, "argv", argv), patch("dev_observations.DevApi") as api, \
                patch("builtins.print"):
            api.return_value.get.side_effect = responses.__getitem__
            self.assertEqual(module["main"](), 0)
            responses["/api/tasks/archive?project=dev&includeFixtures=true&offset=0&limit=200"] = {
                "items": [{"key": "AGT-1"}], "total": 1}
            with self.assertRaisesRegex(cutover_inventory.proof.ScriptError, "unexpected DEV card"):
                module["main"]()

    def test_prod_observer_reads_actual_authorities(self):
        origin = "https://prod.example.invalid"
        profile = self.write("profile.json", {"profile": "agt-prod", "url": origin, "tokenFile": "read"})
        reporter = self.root / "reporter"
        reporter_id = os.urandom(16).hex()
        reporter.write_text(".".join(("dpr", reporter_id, os.urandom(16).hex())))
        reporter.chmod(0o600)
        manifest = self.write("manifest.json", {"targetEnvironment": "agt-prod",
                                               "prodPromotion": {"origin": origin, "tokenFile": str(reporter)}})
        sha = "a" * 40
        module = runpy.run_path(str(SCRIPTS / "observe-prod-outage"))
        responses = {
            "/healthz": {"status": "ok"},
            "/api/system/version": {"commit": sha, "dirty": False, "legacy": False},
            "/api/projects?includeArchived=true": [{"id": "prod"}],
            "/api/tasks/?project=prod&includeFixtures=true": [{"key": "AGT-1"}],
            "/api/tasks/archive?project=prod&includeFixtures=true&offset=0&limit=200": {"items": [], "total": 0},
            "/api/instance/deploy/reporter-tokens": [{"id": reporter_id, "revokedAt": None, "expiresAt": None}],
        }
        def get(config, path):
            self.assertEqual(config["integrationOrigin"], origin)
            return responses[path]

        hosts = {"sources": {"clients": True, "hosts": True}, "runners": [{"id": "r", "mode": "admitting"}]}
        argv = ["observe-prod-outage", "--manifest", manifest, "--profile", profile,
                "--reporter-id", reporter_id, "--expected-commit", sha]
        with patch.object(sys, "argv", argv), patch("dev_delivery_sources.source_api", side_effect=get), \
                patch("deploy_tools.run", return_value=subprocess.CompletedProcess([], 0, json.dumps(hosts))), \
                patch("builtins.print") as output:
            self.assertEqual(module["main"](), 0)
        observed = json.loads(output.call_args.args[0])
        self.assertEqual(observed["cardOwnership"], {"AGT-1": "prod"})
        self.assertEqual(observed["runnerAdmission"], {"r": "admitting"})
        self.assertEqual(observed["deployIdentity"]["reporterId"], reporter_id)

    def test_live_drill_commits_only_dev_patch(self):
        repo = self.root / "environment"
        shutil.copytree(SCRIPTS.parent / "flux/environment-repository", repo)
        env = dict(os.environ, GIT_AUTHOR_NAME="Fixture", GIT_AUTHOR_EMAIL="fixture@example.invalid",
                   GIT_COMMITTER_NAME="Fixture", GIT_COMMITTER_EMAIL="fixture@example.invalid")

        def git(*args):
            return subprocess.run(["git", "-C", str(repo), *args], env=env,
                                  check=True, capture_output=True, text=True).stdout.strip()

        git("init", "-b", "main")
        git("add", ".")
        git("commit", "-m", "Initial environment")
        # A non-bare fixture accepts branch updates while preserving its original worktree.
        git("config", "receive.denyCurrentBranch", "ignore")
        config = {"environment": "dev", "environmentRepository": str(repo),
                  "environmentBranch": "main", "kubeContext": "fixture",
                  "fluxRoot": "flux-system", "convergenceTimeoutSeconds": 5}
        config_path = self.write("config.json", config)
        journal = self.root / "journal"
        journal.mkdir()
        (journal / "binding.json").write_text(json.dumps(config))
        (journal / "delivery.json").write_text(json.dumps({"held": True, "pending": None}))
        observer = self.root / "observer.json"
        observer.write_text(json.dumps({"environment": "agt-prod", "edgeAvailable": True,
                                       "cardOwnership": {"AGT-1": "prod"}, "runnerAdmission": {"r": "open"},
                                       "deployIdentity": {"id": "prod"}}))
        # Return the actual pushed environment revision and simulated converged replicas.
        kubectl = self.root / "kubectl"
        kubectl.write_text("""#!/usr/bin/env python3
import json, os, subprocess, sys
args = sys.argv
kind = args[args.index("get") + 1]
if kind == "kustomization":
    commit = subprocess.check_output(["git", "-C", os.environ["FIXTURE_REPO"], "rev-parse", "HEAD"], text=True).strip()
    body = {"metadata": {"generation": 2}, "status": {"observedGeneration": 2,
            "lastAppliedRevision": "main@sha1:" + commit, "conditions": [
            {"type": "Ready", "status": "True", "observedGeneration": 2}]}}
elif kind == "deployments":
    body = {"items": [{"metadata": {"name": name}, "spec": {"replicas": 0}, "status": {}}
                     for name in ("api", "frontend", "operations-server", "operations-agent", "runner-coding", "runner-review")]}
else:
    body = {"items": []}
print(json.dumps(body))
""")
        kubectl.chmod(0o755)
        env.update(PATH=str(self.root) + os.pathsep + env["PATH"], FIXTURE_REPO=str(repo))
        receipt = self.root / "live.json"
        result = subprocess.run([str(SCRIPTS / "drill-dev-outage"), "--config", config_path,
                                 "--journal", str(journal), "--result", str(receipt),
                                 "--observe-command", json.dumps(["cat", str(observer)])],
                                env=env, capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        record = json.loads(receipt.read_text())
        self.assertEqual(record["status"], "pass")
        self.assertEqual(record["outageCommit"], git("rev-parse", "HEAD"))
        self.assertEqual(git("diff", "--name-only", "HEAD^", "HEAD"), "clusters/dev/studio/studio.yaml")
        changed = git("show", "HEAD:clusters/dev/studio/studio.yaml")
        self.assertIn("value: 0", changed)

        from test_k8s_package import by_kind, documents, kustomize
        (repo / "clusters/dev/studio/studio.yaml").write_text(changed)
        flux = by_kind(documents(kustomize(repo / "clusters/dev/studio")), "Kustomization")["studio-dev"]
        consumer = self.root / "consumer"
        consumer.mkdir()
        (consumer / "kustomization.yaml").write_text(json.dumps({
            "apiVersion": "kustomize.config.k8s.io/v1beta1", "kind": "Kustomization",
            "resources": [os.path.relpath(SCRIPTS.parent / "overlays/dev", consumer)],
            "patches": flux["spec"]["patches"]}))
        rendered = by_kind(documents(kustomize(consumer)), "Deployment")
        self.assertEqual(len(rendered), 6)
        self.assertTrue(all(row["spec"]["replicas"] == 0 for row in rendered.values()))


if __name__ == "__main__":
    unittest.main()
