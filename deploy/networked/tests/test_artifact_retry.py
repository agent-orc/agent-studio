"""Offline deploy/build coordinator fixtures for FO-11."""

import datetime as dt
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

DEPLOY = Path(__file__).resolve().parents[1]
DIGEST = "b" * 64
TRANSIENT = "#12 8.44 E: Failed to fetch https://packages.example/pool/p.deb  Connection timed out [IP: 192.0.2.1 443]"
TOOL = """#!/usr/bin/env python3
import json, os, pathlib, sys
root = pathlib.Path(sys.argv[0]).resolve().parent
args = sys.argv[1:]
if pathlib.Path(sys.argv[0]).name == "dotnet":
    with (root / "publishes").open("a") as out:
        print(args[1], file=out)
    path = pathlib.Path(args[args.index("-o") + 1])
    path.mkdir()
    (path / "program.dll").write_text("fixture")
else:
    config = json.loads((pathlib.Path(os.environ["DOCKER_CONFIG"]) / "config.json").read_text())
    assert config == {"auths": {"https://index.docker.io/v1/": {}}}
    counter = root / "builds"
    count = int(counter.read_text()) + 1 if counter.exists() else 1
    counter.write_text(str(count))
    (root / f"argv-{count}").write_text(json.dumps(args))
    if count == 1 or (root / "always-fail").exists():
        print((root / "failure").read_text(), file=sys.stderr)
        sys.exit(100)
    pathlib.Path(args[args.index("--metadata-file") + 1]).write_text(
        json.dumps({"containerimage.digest": "sha256:" + "b" * 64}))
"""


class ArtifactRetryTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)
        self.repo = self.root / "source"
        self.repo.mkdir()
        (self.repo / "VERSION").write_text("1.2.3\n")
        (self.repo / "deploy/agent-host").mkdir(parents=True)
        (self.repo / "deploy/agent-host/config").touch()
        (self.repo / "scripts").mkdir()
        (self.repo / "scripts/upgrade-agent-runner-deploy.sh").touch()
        self.git("init", "--quiet")
        self.git("add", ".")
        self.git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                 "commit", "--quiet", "-m", "Exact source")
        self.commit = self.git("rev-parse", "HEAD")
        for tool in ("buildctl", "dotnet"):
            path = self.root / tool
            path.write_text(TOOL)
            path.chmod(0o700)
        self.env = {**os.environ, "PATH": f"{self.root}:{os.environ['PATH']}"}
        self.inputs = self.root / "package-sources"
        self.inputs.write_text("https://packages.example")
        self.failure = self.root / "failure"
        self.failure.write_text(TRANSIENT)
        self.manifest_file = self.root / "manifest.json"
        self.plan = self.root / "plan.json"
        self.approval = self.root / "approval.json"
        self.request = "fixture-build"
        self.journal = self.root / (hashlib.sha256(self.request.encode()).hexdigest() + ".json")
        self.manifest = json.loads((DEPLOY / "manifest.example.json").read_text())
        self.manifest.update(repository=str(self.repo), artifactDirectory=str(self.root / "stage"),
                             targetEnvironment="fixture")
        self.manifest["artifactRetry"] = {"directory": str(self.root), "project": "test", "workspace": "fixture",
                                          "host": "build-host", "inputFiles": [str(self.inputs)]}
        self.manifest["commands"]["snapshot"] = {
            host["role"]: [sys.executable, "-c", "raise SystemExit(4)"] for host in self.manifest["hosts"]}
        self.prepare()

    def git(self, *args):
        return subprocess.check_output(["git", "-C", str(self.repo), *args], text=True).strip()

    def prepare(self):
        self.write(self.manifest_file, self.manifest)
        observed = dt.datetime.now(dt.timezone.utc)
        common = {"checkedAtUtc": observed.isoformat(), "source": "observed", "logDigest": "c" * 64}
        candidate = {"commit": self.commit, **{
            name + "Image": f"{self.manifest['images'][name]}@sha256:{DIGEST}" for name in ("api", "web")}}
        old_commit = "f" * 40
        self.write(self.plan, {"id": "test-plan", "targetVersion": self.commit, "evidenceGaps": [],
                               "expiresAtUtc": (observed + dt.timedelta(minutes=30)).isoformat(),
                               "steps": [{"order": i, "kind": name} for i, name in enumerate(
                                   ("drain", "task-server", "readiness", "engine", "hosts"), 1)],
                               "operatorRequest": {"requestId": self.request, "environment": "fixture",
                                                   "runnerMode": "test", "manifestSha256": self.sha(self.manifest_file),
                                                   "candidate": candidate, "rollbackCommit": old_commit,
                                                   "liveIdentities": {host["id"]: {"commit": old_commit}
                                                                      for host in self.manifest["hosts"]},
                                                   "healthDeadlineSeconds": 60,
                                                   "verification": {**common, "commit": self.commit,
                                                                    "outcome": "passed", "planDigest": "d" * 64},
                                                   "preflight": {**common, "candidate": candidate,
                                                                 "environment": "fixture", "hostId": "server",
                                                                 "result": "healthy", "exitCode": 0, "seconds": 1}}})
        self.write(self.approval, {"planSha256": self.sha(self.plan), "switch": True, "rollback": False})

    @staticmethod
    def write(path, data):
        path.write_text(json.dumps(data))
        path.chmod(0o600)

    @staticmethod
    def sha(path):
        return hashlib.sha256(path.read_bytes()).hexdigest()

    def execute(self, operation, *extra, approved=False, interrupt=False):
        argv = ["bash", str(DEPLOY / "deploy.sh"), operation, self.commit, "--manifest",
                str(self.manifest_file), "--journal", str(self.journal), *extra]
        if interrupt:
            # Exit after the real build tool has returned, before the coordinator records the result.
            script = """
import os, sys
sys.path.insert(0, sys.argv.pop(1))
import deploy
build = deploy.build_one
def crash_after_build(*args):
    build(*args)
    os._exit(79)
deploy.build_one = crash_after_build
sys.exit(deploy.main())
"""
            argv = ["bash", "-c", 'exec python3 -c "$@"', "crash-fixture", script, str(DEPLOY), *argv[2:]]
        if approved:
            argv += ["--plan-file", str(self.plan), "--approval", str(self.approval)]
        return subprocess.run(argv, env=self.env, capture_output=True, text=True, timeout=15)

    def state(self):
        return json.loads(self.journal.read_text())

    def offer(self):
        result = self.execute("deploy", approved=True)
        self.assertIn("awaits admission", result.stderr)
        self.assertEqual(1, result.returncode)
        return self.state()["artifactRetry"]

    def permit(self, offer, **changes):
        permission = {key: offer[key] for key in ("scope", "arguments", "expiresAt")}
        self.write(self.journal.with_suffix(".permit.json"),
                   {**permission, "writeKey": "operator-admission:fixture:apply", **changes})

    def test_transport_failure_then_second_build_only_and_explicit_deploy(self):
        offer = self.offer()
        initial = self.state()
        self.assertEqual(1, self.execute("retry-build").returncode)
        self.assertEqual("1", (self.root / "builds").read_text())
        self.permit(offer)
        result = self.execute("retry-build")
        self.assertEqual(0, result.returncode, result.stderr)
        state = self.state()
        self.assertEqual("build-ready", state["status"])
        self.assertEqual("passed", state["artifactRetry"]["status"])
        for name, artifact in initial["artifacts"].items():
            self.assertEqual(artifact, state["artifacts"][name])
        first, retry = [step for step in state["steps"] if step["step"].startswith("build:engine")]
        self.assertEqual(first["identity"], retry["identity"])
        self.assertEqual("1.2.3", first["identity"]["version"])
        self.assertEqual(64, len(first["logSha256"]))
        self.assertEqual(DIGEST, retry["artifactSha256"])
        self.assertGreaterEqual(first["durationSeconds"], 0)
        self.assertGreaterEqual(retry["durationSeconds"], 0)
        self.assertFalse(any(step["step"] == "snapshot" for step in state["steps"]))
        self.assertEqual(0, self.execute("retry-build").returncode)
        self.assertEqual(1, self.execute("deploy").returncode)
        result = self.execute("deploy", approved=True)
        self.assertIn("snapshot: start", result.stdout)
        self.assertEqual("2", (self.root / "builds").read_text())
        self.assertEqual(2, len((self.root / "publishes").read_text().splitlines()))
        first_argv = json.loads((self.root / "argv-1").read_text())
        retry_argv = json.loads((self.root / "argv-2").read_text())
        for argv in (first_argv, retry_argv):
            argv[argv.index("--metadata-file") + 1] = "metadata"
            for index in (i + 1 for i, value in enumerate(argv) if value == "--local"):
                argv[index] = argv[index].split("=", 1)[0] + "=source"
        self.assertIn("build-arg:VERSION=1.2.3", retry_argv)
        self.assertIn("type=image,name=" + self.manifest["images"]["engine"] +
                      ":op-build-" + self.journal.stem + ",push=true", retry_argv)
        self.assertEqual(first_argv, retry_argv)

    def test_bare_apt_exit_100_and_mixed_signature_failure_are_refused(self):
        for log in ("apt-get exited 100", TRANSIENT + "\nE: invalid repository signature",
                    TRANSIENT + "\nE: Unsupported repository layout", TRANSIENT + "\n" + "x" * (64 * 1024)):
            with self.subTest(log=log[:145]):
                self.failure.write_text(log)
                result = self.execute("deploy", approved=True)
                self.assertEqual(1, result.returncode, result.stderr)
                self.assertNotIn("artifactRetry", self.state())
                self.assertEqual(1, self.execute("retry-build").returncode)
                self.assertEqual("1", (self.root / "builds").read_text())
                self.journal.unlink()
                (self.root / "builds").unlink()

    def test_missing_commit_is_refused_before_any_build(self):
        self.commit = "a" * 40
        self.prepare()
        result = self.execute("deploy", approved=True)
        self.assertIn("commit or VERSION is unavailable locally", result.stderr)
        self.assertNotIn("artifactRetry", self.state())
        self.assertEqual(1, self.execute("retry-build").returncode)
        self.assertFalse((self.root / "builds").exists())

    def test_detects_configuration_change_before_consumption(self):
        offer = self.offer()
        self.permit(offer)
        self.inputs.write_text("https://changed.example")
        result = self.execute("retry-build")
        self.assertIn("verified build inputs changed", result.stderr)
        self.assertEqual("cancelled", self.state()["artifactRetry"]["status"])
        self.assertEqual("1", (self.root / "builds").read_text())

    def test_missing_successful_sibling_cancels_the_unused_permission(self):
        self.permit(self.offer())
        Path(self.state()["artifacts"]["agent_host"]["ref"]).unlink()
        result = self.execute("retry-build")
        self.assertIn("agent_host local artifact is missing", result.stderr)
        self.assertEqual("cancelled", self.state()["artifactRetry"]["status"])
        self.assertEqual("1", (self.root / "builds").read_text())

    def test_manifest_change_before_consumption(self):
        offer = self.offer()
        self.permit(offer)
        self.manifest["images"]["engine"] = "example/other-engine"
        self.write(self.manifest_file, self.manifest)
        self.assertIn("manifest changed", self.execute("retry-build").stderr)
        self.assertEqual("1", (self.root / "builds").read_text())

    def test_crash_after_builder_returns_never_launches_another_attempt(self):
        self.permit(self.offer())
        crashed = self.execute("retry-build", interrupt=True)
        self.assertEqual(79, crashed.returncode, crashed.stderr)
        self.assertEqual("running", self.state()["artifactRetry"]["status"])
        self.assertEqual("2", (self.root / "builds").read_text())
        for _ in range(2):
            self.assertIn("unknown", self.execute("retry-build").stderr)
        state = self.state()
        self.assertEqual("unknown", state["steps"][-1]["status"])
        self.assertEqual("skipped", state["deployRecord"]["steps"][-1]["outcome"])
        self.assertEqual("2", (self.root / "builds").read_text())

    def test_enabled_manifest_uses_one_canonical_journal_per_request(self):
        self.offer()
        alternate = self.root / "another.json"
        original, self.journal = self.journal, alternate
        self.assertIn("canonical retry journal", self.execute("deploy", approved=True).stderr)
        self.assertFalse(alternate.exists())
        alternate.symlink_to(original)
        self.permit(json.loads(original.read_text())["artifactRetry"])
        # Publishing a sidecar at the alias does not authorize the canonical request.
        self.assertIn("permission is required", self.execute("retry-build").stderr)
        self.assertEqual("1", (self.root / "builds").read_text())

    def test_legacy_manifest_does_not_offer_retry_for_transient_logs(self):
        del self.manifest["artifactRetry"]
        self.prepare()
        result = self.execute("deploy", approved=True)
        self.assertEqual(1, result.returncode, result.stderr)
        self.assertNotIn("artifactRetry", self.state())
        self.assertEqual(1, self.execute("retry-build").returncode)
        self.assertEqual("1", (self.root / "builds").read_text())

    def test_second_failure_spends_permission(self):
        self.permit(self.offer())
        (self.root / "always-fail").touch()
        self.assertIn("fixture-build: artifact retry failed", self.execute("retry-build").stderr)
        self.assertEqual("failed", self.state()["artifactRetry"]["status"])
        self.assertIn("logSha256", self.state()["steps"][-1])
        self.assertIn("no retry is available", self.execute("retry-build").stderr)
        self.assertEqual("2", (self.root / "builds").read_text())

    def test_cancel_leaves_siblings_and_blocks_unused_permission(self):
        self.permit(self.offer())
        artifacts = self.state()["artifacts"]
        self.assertEqual(0, self.execute("retry-build", "--cancel-retry").returncode)
        self.assertEqual(1, self.execute("retry-build").returncode)
        self.assertEqual(artifacts, self.state()["artifacts"])
        self.assertEqual("1", (self.root / "builds").read_text())


if __name__ == "__main__":
    unittest.main()
