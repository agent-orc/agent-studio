"""Exercise the CLI against read-only fixtures, without host access."""

from contextlib import redirect_stdout, redirect_stderr
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import io
import json
import os
from pathlib import Path
import runpy
import shutil
import subprocess
import sys
import tempfile
import threading
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch
from urllib.request import OpenerDirector


SCRIPTS = Path(__file__).resolve().parents[1]
FIXTURE = Path(__file__).with_name("studio-deploy.fixture.json")
STEPS = [
    "Builds", "Full verification", "Review image", "Runtime compatibility catalog before the switch",
    "Switch window", "Idle integration lane", "Preflight on production data", "Compose override",
    "Server switch", "Agent host install", "Catalog after the host install", "Review host rollout",
    "Catalog after the rollout",
]


class DryRunFixture(unittest.TestCase):
    def setUp(self):
        self.scratch = tempfile.TemporaryDirectory()
        self.addCleanup(self.scratch.cleanup)
        self.root = Path(self.scratch.name)
        self.config = json.loads(FIXTURE.read_text())
        self.facts = self.config["fixture"]
        # Mirror only the required files to detect writes anywhere in the
        # invocation's checkout, including Python bytecode beside the writer.
        self.script = self.root / "deploy/compose/scripts/studio-deploy"
        self.script.parent.mkdir(parents=True)
        shutil.copy2(SCRIPTS / "studio-deploy", self.script)
        shared = self.root / "deploy/networked"
        shared.mkdir()
        shutil.copy2(SCRIPTS.parents[1] / "networked/remote_host.py", shared)

    def invoke(self, *args):
        path = self.root / "config.json"
        path.write_text(json.dumps(self.config))

        def snapshot():
            return {str(file.relative_to(self.root)): (
                file.stat().st_mode, hashlib.sha256(file.read_bytes()).hexdigest() if file.is_file() else None
            ) for file in self.root.rglob("*")}
        before = snapshot()
        result = subprocess.run([self.script, "--commit", self.facts["commit"], "--config", path, *args],
                                text=True, capture_output=True, timeout=5, cwd=self.root)
        self.assertEqual(before, snapshot())
        return result

    def record(self, result):
        return json.loads(result.stdout.split("Deploy record (dry run): ", 1)[1])


class DeployDryRunTests(DryRunFixture):
    def test_all_steps_and_no_writes(self):
        result = self.invoke("--dry-run")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout.splitlines()[1:14],
                         [f"{i:02}. {name}" for i, name in enumerate(STEPS, 1)])
        self.assertEqual(self.record(result)["outcome"], "succeeded")

    def test_skip_review_only(self):
        result = self.invoke("--dry-run", "--skip-kori")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual([line for line in result.stdout.splitlines() if "[skipped]" in line],
                         ["03. Review image [skipped]", "12. Review host rollout [skipped]"])
        self.assertEqual([step["name"] for step in self.record(result)["steps"] if step["outcome"] == "succeeded"],
                         [name for i, name in enumerate(STEPS, 1) if i not in (3, 12)])

    def test_accept_red_verification(self):
        self.facts["verification"] = "red"
        reason = "The inventory test passed all five targeted reruns"
        result = self.invoke("--dry-run", "--accept-red-verification", reason)
        self.assertEqual(result.returncode, 0, result.stderr)
        record = self.record(result)
        self.assertEqual(record["outcome"], "succeeded")
        self.assertIn(reason, result.stdout.split("Deploy record", 1)[0])
        self.assertIn(reason, record["note"])

    def refused(self, step, reason, *args):
        result = self.invoke("--dry-run", *args)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(reason, result.stderr)
        record = self.record(result)
        self.assertEqual(record["outcome"], "stopped-before-switch")
        self.assertEqual(record["fromCommit"], self.facts["fromCommit"])
        self.assertEqual(record["steps"][-1]["name"], step)
        self.assertEqual(record["steps"][-1]["outcome"], "failed")
        self.assertIn(reason, record["note"])

    def test_red_build(self):
        self.facts["builds"]["images"] = "red"
        self.refused("Builds", "image build not green", "--accept-red-verification", "exception")

    def test_red_verification(self):
        self.facts["verification"] = "red"
        self.refused("Full verification", "verification red", "--skip-kori")

    def test_no_switch_window(self):
        for state in ({"pushWait": {"taskKey": "AGT-1"}, "batches": []},
                      {"pushWait": None, "batches": [{"phase": "running"}]}):
            with self.subTest(state=state):
                self.facts["gateState"] = state
                self.refused("Switch window", "no switch window")

    def test_busy_lane(self):
        self.facts["laneLog"] = "remote-delivery-integration started project=Studio\n"
        self.refused("Idle integration lane", "integration lane busy")

    def test_live_mode_rejects_fixture(self):
        result = self.invoke()
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("fixture configuration requires --dry-run", result.stderr)


class RunReportingTests(DryRunFixture):
    def setUp(self):
        super().setUp()
        self.calls = []
        self.status = 200
        self.response_delay = 0
        self.secret = "dpr" + "." + "fixture-" + os.urandom(16).hex()
        owner = self

        class Handler(BaseHTTPRequestHandler):
            def report(self):
                body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
                owner.calls.append((self.command, self.path, self.headers["Authorization"], body))
                if owner.response_delay:
                    threading.Event().wait(owner.response_delay)
                try:
                    self.send_response(owner.status)
                    self.end_headers()
                    # Even an error response echoing the credential must stay private.
                    self.wfile.write(owner.secret.encode())
                except OSError:
                    pass  # The client may have timed out.

            do_POST = report
            do_PUT = report

            def log_message(self, *_args):
                pass

        server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        self.addCleanup(server.server_close)
        self.addCleanup(thread.join)
        self.addCleanup(server.shutdown)
        self.config["studioUrl"] = f"http://127.0.0.1:{server.server_port}"
        self.token_file = self.root / "reporter-token"
        self.token_file.write_text(self.secret + "\n")
        self.token_file.chmod(0o600)
        self.config["reporter_token_file"] = str(self.token_file)

    def invoke(self, *args, root_owned=True):
        # The runner is unprivileged. Emulate root ownership only for this
        # fixture inode, leaving the actual mode and all HTTP requests intact.
        real_fstat = os.fstat
        token_inode = self.token_file.stat().st_ino

        def fstat(fd):
            info = real_fstat(fd)
            if info.st_ino == token_inode:
                return SimpleNamespace(st_mode=info.st_mode, st_uid=0 if root_owned else 1000)
            return info

        path = self.root / "config.json"
        path.write_text(json.dumps(self.config))
        stdout, stderr = io.StringIO(), io.StringIO()
        with (patch("os.fstat", side_effect=fstat), patch("time.sleep") as delay,
              patch.object(sys, "argv", [str(self.script), "--commit", self.facts["commit"],
                                        "--config", str(path), *args]),
              redirect_stdout(stdout), redirect_stderr(stderr)):
            with self.assertRaises(SystemExit) as exited:
                runpy.run_path(str(self.script), run_name="__main__")
        self.delays = [call.args for call in delay.call_args_list]
        result = SimpleNamespace(returncode=exited.exception.code, stdout=stdout.getvalue(),
                                 stderr=stderr.getvalue())
        self.assertNotIn(self.secret, result.stdout + result.stderr)
        return result

    # These cases exercise the same CLI entry point and the real HTTP transport.
    def test_reporting_payloads(self):
        for skip in (False, True):
            with self.subTest(skip=skip):
                self.calls.clear()
                result = self.invoke("--dry-run", *(["--skip-kori"] if skip else []))
                self.assertEqual(result.returncode, 0)
                record = self.record(result)
                base = "/api/instance/deploy/runs"
                self.assertEqual(len(self.calls), 15)
                for _, _, auth, _ in self.calls:
                    self.assertTrue(auth == "Bearer " + self.secret)
                method, path, _, start = self.calls[0]
                self.assertEqual((method, path), ("POST", base))
                self.assertEqual(start["runId"], record["id"])
                self.assertEqual(start["targetCommit"], record["toCommit"])
                self.assertEqual(start["version"], record["version"])
                self.assertEqual(start["startedAtUtc"], record["startedAtUtc"])
                tag = "v0.9.5-012345678"
                components = {"server": tag, "frontend": tag, "orchestrator-engine": "012345678",
                              "agent-host": tag, "gate-worker": self.facts["commit"]}
                if not skip:
                    components["review-host"] = tag
                self.assertEqual(start["components"], components)
                run_path = f"{base}/{record['id']}"
                expected = [
                    ("builds", "build"), ("verification", "build"), ("review_image", "review-host"),
                    ("catalog_before", "other"), ("switch_window", "other"), ("idle_lane", "other"),
                    ("preflight", "other"), ("override", "server-switch"), ("switch", "server-switch"),
                    ("install", "host"), ("catalog_after_install", "other"),
                    ("review_rollout", "review-host"), ("catalog_final", "other"),
                ]
                for (method, path, _, body), (name, kind), step in zip(
                        self.calls[1:-1], expected, record["steps"]):
                    self.assertEqual((method, path), ("PUT", f"{run_path}/steps/{name}"))
                    self.assertEqual(body, {"state": step["outcome"], "kind": kind,
                                           "startedAtUtc": step["startedAtUtc"],
                                           "finishedAtUtc": step["endedAtUtc"], "message": step.get("note")})
                self.assertEqual([body["state"] for _, _, _, body in self.calls[1:-1]].count("skipped"),
                                 2 if skip else 0)
                self.assertEqual(self.calls[-1][:2], ("POST", f"{run_path}/finish"))
                self.assertEqual(self.calls[-1][3], {"outcome": "succeeded",
                                                     "finishedAtUtc": record["endedAtUtc"], "message": None})

    def test_reporting_failure_preserves_deploy(self):
        self.status = 500
        for fail in (False, True):
            with self.subTest(fail=fail):
                self.facts["builds"]["images"] = "red" if fail else "green"
                self.calls.clear()
                path = self.config.pop("reporter_token_file")
                baseline = self.invoke("--dry-run")
                self.assertEqual(self.calls, [])
                self.config["reporter_token_file"] = path
                result = self.invoke("--dry-run")
                self.assertEqual(result.returncode, baseline.returncode)

                def without_attempt_identity(record):
                    return {key: value for key, value in record.items()
                            if key not in ("id", "startedAtUtc", "endedAtUtc", "steps")} | {
                        "steps": [{key: value for key, value in step.items()
                                   if key not in ("startedAtUtc", "endedAtUtc")}
                                  for step in record["steps"]]
                    }

                self.assertEqual(without_attempt_identity(self.record(result)),
                                 without_attempt_identity(self.record(baseline)))
                count = 3 if fail else 15
                self.assertEqual(len(self.calls), count * 2)
                self.assertEqual(self.calls[::2], self.calls[1::2])
                self.assertEqual(self.delays, [(5,)] * count)
                self.assertEqual(result.stderr.count("Warning: run reporting failed"), count)
                self.assertEqual(self.calls[-1][3]["outcome"], "failed" if fail else "succeeded")

    def test_timeout_retries_without_changing_failed_deploy(self):
        self.facts["builds"]["images"] = "red"
        self.response_delay = 0.2
        real_open = OpenerDirector.open
        timeouts = []

        def open_with_short_timeout(opener, request, *, timeout):
            timeouts.append(timeout)
            return real_open(opener, request, timeout=0.05)

        with patch.object(OpenerDirector, "open", open_with_short_timeout):
            result = self.invoke("--dry-run")
        self.assertEqual(timeouts, [10] * 6)
        self.assertEqual(self.delays, [(5,)] * 3)
        self.assertEqual(result.returncode, 1)
        self.assertEqual(self.record(result)["outcome"], "stopped-before-switch")
        self.assertEqual(result.stderr.count("Warning: run reporting failed"), 3)
        self.assertEqual(len(self.calls), 6)
        self.assertEqual(self.calls[::2], self.calls[1::2])

    def test_non_root_token_owner(self):
        result = self.invoke("--dry-run", root_owned=False)
        self.assertEqual(result.returncode, 0)
        self.assertIn("run reporting unavailable", result.stderr)
        self.assertEqual(self.calls, [])

    def test_reporting_off(self):
        del self.config["reporter_token_file"]
        result = self.invoke("--dry-run")
        self.assertEqual(result.returncode, 0)
        self.assertEqual(result.stdout.count("run reporting off"), 1)
        self.assertEqual(self.calls, [])

    def test_insecure_token_mode(self):
        self.token_file.chmod(0o644)
        result = self.invoke("--dry-run")
        self.assertEqual(result.returncode, 0)
        self.assertIn("run reporting unavailable", result.stderr)
        self.assertEqual(self.calls, [])


class StackComparisonTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.stack = Path(scratch.name)
        self.namespace = runpy.run_path(str(SCRIPTS / "studio-deploy"))["execute"].__globals__
        self.live, self.target = "a" * 40, "b" * 40
        self.before = {
            "compose.yaml": "services:\n  api:\n    environment:\n      OLD: old\n",
            "Caddyfile.frontend": "@api path /api/*\n",
        }
        self.after = {
            "compose.yaml": self.before["compose.yaml"] + "      HostedGit__BaseUrl: release\n"
                            "    volumes:\n      - /host:/git-data:ro\n  git:\n    image: git\n",
            "Caddyfile.frontend": "@api path /api/* /git/*\n",
        }
        for name, contents in self.before.items():
            (self.stack / name).write_bytes(("# local comment\r\n" + contents.replace("\n", "\r\n")).encode())
        self.secret = os.urandom(20).hex()
        (self.stack / ".env").write_text(f"SECRET={self.secret}\n")
        (self.stack / "compose.override.yaml").write_text(f"services:\n  api:\n    environment:\n      PRIVATE: {self.secret}\n")
        self.effective = {"services": {"api": {"environment": {"OLD": "old", "PRIVATE": self.secret}}}}
        self.driver = self.namespace["Installation"].__new__(self.namespace["Installation"])
        self.driver.stack, self.driver.engine, self.driver.env = self.stack, None, self.stack / ".env"
        self.driver.previous, self.driver.commit = self.live, self.target
        self.driver.outage, self.driver.outcome = None, "stopped-before-switch"
        self.driver.save, self.driver.report = Mock(), Mock()
        self.driver.runner_release_id = Mock(return_value="fixture")
        self.driver.perform = Mock(return_value=None)
        self.release = patch.dict(self.namespace, release_stack=lambda commit: {
            self.live: self.before, self.target: self.after}[commit])
        self.release.start()
        self.addCleanup(self.release.stop)

    def compare(self, *, failure=False):
        reporter = self.namespace["RunReporter"].__new__(self.namespace["RunReporter"])
        reporter.token = "fixture-token"
        reporter.send = Mock()
        record = {"id": "fixture", "toCommit": self.target, "fromCommit": self.live,
                  "version": "0.9.5", "startedAtUtc": "2026-12-20T00:00:00Z", "steps": []}
        result = SimpleNamespace(stdout=json.dumps(self.effective), stderr=self.secret)
        stdout = io.StringIO()
        with patch("subprocess.run", return_value=result) as command, redirect_stdout(stdout):
            if failure:
                command.side_effect = subprocess.CalledProcessError(1, "docker", stderr=self.secret)
            status = self.namespace["execute"](self.driver, record,
                SimpleNamespace(skip_kori=True, accept_red_verification=None), reporter)
        self.assertEqual(status, 0)
        self.assertEqual(record["outcome"], "succeeded")
        self.assertIn("switch", [call.args[0] for call in self.driver.perform.call_args_list])
        self.assertEqual(command.call_args.args[0][-5:], ["--profile", "*", "config", "--format", "json"])
        messages = [call.args[2].get("message") for call in reporter.send.call_args_list]
        for output in (stdout.getvalue(), json.dumps(record), json.dumps(messages)):
            self.assertNotIn(self.secret, output)
        self.assertIn(record["note"], messages)
        self.assertIn(record["note"], stdout.getvalue())
        return record["note"]

    def test_release_changes_and_private_configuration(self):
        note = self.compare()
        introduced, older = note.split("Older differences: ")
        self.assertIn("HostedGit__BaseUrl", introduced)
        self.assertIn("Caddyfile.frontend route @api path /api/* /git/*", introduced)
        self.assertIn("api volume /git-data", introduced)
        self.assertIn("git service", introduced)
        self.assertEqual(older, "none")

    def test_older_drift_and_effective_override(self):
        (self.stack / "compose.yaml").write_text("services:\n  api: {}\n")
        self.effective["services"]["api"]["environment"] = {"HostedGit__BaseUrl": self.secret}
        introduced, older = self.compare().split("Older differences: ")
        self.assertNotIn("HostedGit__BaseUrl", introduced)
        self.assertIn("api setting OLD", older)

    def test_comparison_failure_is_advisory(self):
        self.assertEqual(self.compare(failure=True), "Stack comparison: not checked")

    def test_nested_volume_default_and_inherited_setting(self):
        inherited = "services:\n  base:\n    environment:\n      - INHERITED=value\n"
        compose = ("services:\n  api:\n    extends: {file: common.yaml, service: base}\n"
                   "    volumes:\n      - ${SOCKET_DIR:-${DATA_DIR}/socket}:/run/socket:ro\n")
        self.before["compose.yaml"] = self.after["compose.yaml"] = compose
        (self.stack / "compose.yaml").write_text(compose)
        self.after["Caddyfile.frontend"] = self.before["Caddyfile.frontend"]
        self.effective = {"services": {"api": {"volumes": [{"target": "/run/socket", "source": self.secret}]}}}
        with patch.dict(self.namespace, run=Mock(return_value=inherited)):
            note = self.compare()
        self.assertIn("Older differences: compose.yaml api setting INHERITED", note)
        self.assertNotIn("volume", note)

    def test_long_report_preserves_both_categories(self):
        reporter = self.namespace["RunReporter"].__new__(self.namespace["RunReporter"])
        reporter.token = "fixture-token"
        report = "Stack comparison\nIntroduced by this release: " + "new " * 200 + "\nOlder differences: " + "old " * 200
        message = reporter.message(report)
        self.assertLessEqual(len(message.encode("utf-16-le")), 1024)
        self.assertIn("Introduced by this release:", message)
        self.assertIn("Older differences:", message)
        self.assertIn("see record", message)

    def test_standalone_command(self):
        config = self.stack / "config.json"
        config.write_text(json.dumps({"studio": {"stack": str(self.stack)}}))
        stdout = io.StringIO()
        with (patch.object(sys, "argv", ["studio-deploy", "--check-stack", "--live-commit", self.live,
                                        "--commit", self.target, "--config", str(config)]),
              patch("subprocess.run", return_value=SimpleNamespace(stdout=json.dumps(self.effective))),
              redirect_stdout(stdout)):
            self.assertEqual(self.namespace["main"](), 0)
        self.assertIn("HostedGit__BaseUrl", stdout.getvalue())
        self.assertNotIn(self.secret, stdout.getvalue())


class ServerTransactionTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        namespace = runpy.run_path(str(SCRIPTS / "studio-deploy"))
        cls.installation = namespace["Installation"]
        cls.refusal = namespace["Refusal"]

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        root = Path(scratch.name)
        driver = self.installation.__new__(self.installation)
        self.driver = driver
        driver.stack, driver.engine, driver.journal = [root / name for name in ("studio", "engine", "journal")]
        for path in (driver.stack, driver.engine, driver.journal):
            path.mkdir()
        driver.env = driver.stack / ".env"
        driver.engine_env = driver.engine / ".env"
        driver.override_path = driver.stack / "compose.override.yaml"
        driver.pending = root / "switch-pending"
        driver.catalog_root = root / "catalog"
        driver.env.write_text("STUDIO_VERSION=old\n")
        driver.engine_env.write_text("ENGINE_VERSION=old\n")
        driver.override_path.write_text("services:\n  api:\n    environment:\n      EXISTING: retained\n")
        self.original = {path: path.read_bytes()
                         for path in (driver.env, driver.engine_env, driver.override_path)}
        driver.gate = {"studioSshHost": "gate"}
        driver.worker = root / "worker"
        driver.commit = "a" * 40
        driver.tag = "v0.9.5-aaaaaaaaa"
        driver.refs = {"api": "api:new", "web": "web:new", "engine": "engine:new"}
        driver.ids = {"api": "api-new", "web": "web-new", "engine": "engine-new"}
        driver.base_images = {"api": "api-old", "frontend": "web-old", "orchestrator-engine": "engine-old"}
        driver.outcome = "stopped-before-switch"
        driver.assert_original = Mock()
        driver.check_candidate_images = Mock()
        driver.gate_is_quiet = Mock(return_value=True)
        driver.lane_is_idle = Mock(return_value=True)
        driver.healthy = Mock(return_value=True)
        driver.compose = Mock()
        driver.up = Mock()
        driver.capture_start_log = Mock()
        driver.check_rollback_owner = Mock()

    def assert_restored(self):
        for path, contents in self.original.items():
            self.assertEqual(path.read_bytes(), contents)
        self.assertFalse(self.driver.pending.exists())

    def test_invalid_override_restores_original(self):
        self.driver.compose.side_effect = self.refusal("invalid Compose configuration")
        with self.assertRaisesRegex(self.refusal, "invalid Compose configuration"):
            self.driver.override()
        self.assert_restored()
        self.driver.up.assert_not_called()

    def test_server_health_failure_restores_and_restarts_prior_release(self):
        self.driver.override()
        rendered = json.loads(self.driver.override_path.read_text())
        self.assertEqual(rendered["services"]["api"]["environment"]["EXISTING"], "retained")
        self.driver.observe_switch = Mock(side_effect=self.refusal("API health timed out"))
        with self.assertRaisesRegex(self.refusal, "API health timed out"):
            self.driver.switch()
        self.assert_restored()
        self.driver.check_rollback_owner.assert_called_once()
        self.driver.up.assert_called_once_with(self.driver.stack, "api", "frontend")
        self.assertEqual(self.driver.outcome, "rolled-back")

    def test_replaced_api_preserves_recovery_marker(self):
        self.driver.override()
        self.driver.observe_switch = Mock(side_effect=self.refusal("replaced: API is running another image"))
        with self.assertRaisesRegex(self.refusal, "replaced"):
            self.driver.switch()
        self.driver.up.assert_not_called()
        self.assertTrue(self.driver.pending.exists())
        self.assertEqual(self.driver.outcome, "partial")


if __name__ == "__main__":
    unittest.main()
