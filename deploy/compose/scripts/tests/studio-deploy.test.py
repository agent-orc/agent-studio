"""Exercise the CLI against read-only fixtures, without host access."""

from contextlib import redirect_stdout, redirect_stderr
import fcntl
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import io
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import time
from types import SimpleNamespace
import unittest
from unittest.mock import Mock, patch
from urllib.error import HTTPError, URLError
from urllib.request import OpenerDirector


SCRIPTS = Path(__file__).resolve().parents[1]
FIXTURE = Path(__file__).with_name("studio-deploy.fixture.json")
STEPS = [
    "Builds", "Full verification", "Review image", "Runtime compatibility catalog before the switch",
    "Switch window", "Idle integration lane", "Preflight on production data", "Compose override",
    "Server switch", "Agent host install", "Catalog after the host install", "Review host rollout",
    "Catalog after the rollout",
]
PREPARED_STEPS = [STEPS[index] for index in (0, 1, 2, 3, 6)]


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
        shutil.copy2(SCRIPTS / "version_message.py", self.script.parent)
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

    def test_check_without_result_cannot_be_accepted(self):
        self.facts["verification"] = "no-result"
        self.refused("Full verification", "verification has no result", "--accept-red-verification", "exception")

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
        self.driver.journal = self.stack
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
        missing = self.namespace["NOT_RETAINED"]
        message = reporter.message(report + "\n" + missing)
        self.assertLessEqual(len(message.encode("utf-16-le")), 1024)
        self.assertIn("Older differences:", message)
        self.assertTrue(message.endswith(missing))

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


def version_facts(stores=None, roles="1" * 64, sign_in="2" * 64):
    """The answer of `OrchestratorApi.dll --version-facts`, checked by VersionFactsTests.cs."""
    return json.dumps({"stores": stores or {"AttemptAuthorityService": 7, "TaskServerStore": 48},
                       "roleCatalogue": roles, "signInSources": sign_in}).encode()


class OwnerFactTests(unittest.TestCase):
    """Compare two versions in a real Git repository. Only `docker compose config` is replaced."""
    STACK = "deploy/compose/monolith-networked"
    COMPOSE = "services:\n  api:\n    environment:\n      OLD: old\n"

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)
        self.source, self.stack = self.root / "source", self.root / "stack"
        self.stack.mkdir()
        subprocess.run(["git", "init", "-q", self.source], check=True)
        self.namespace = runpy.run_path(str(SCRIPTS / "studio-deploy"))["execute"].__globals__
        self.live = self.version({"compose.yaml": self.COMPOSE, "Caddyfile.frontend": "@api path /api/*\n"})

    def git(self, *args):
        return subprocess.run(["git", "-C", self.source, "-c", "user.name=t", "-c", "user.email=t@example.invalid", *args],
                              check=True, text=True, capture_output=True).stdout.strip()

    def version(self, stack=(), files=()):
        for name, content in {**{f"{self.STACK}/{name}": text for name, text in dict(stack).items()}, **dict(files)}.items():
            path = self.source / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(content)
        self.git("add", "-A")
        self.git("commit", "-q", "--allow-empty", "-m", "version")
        return self.git("rev-parse", "HEAD")

    def compare(self, candidate, before=None, after=None, *, live=None, installed=None, effective=None):
        """Run the check of a preparation. The installed stack and service are those of the live version."""
        import yaml

        live = live or self.live
        driver = self.namespace["Preparation"].__new__(self.namespace["Preparation"])
        driver.stack, driver.previous, driver.commit = self.stack, live, candidate
        driver.base_images, driver.ids = {"api": "live-image"}, {"api": "new-image"}
        driver.version_facts = {"live-image": version_facts() if before is None else before,
                                "new-image": version_facts() if after is None else after}
        with patch.dict(self.namespace, SOURCE=self.source, ROOT=self.root / (installed or live)):
            for name, content in self.namespace["release_stack"](live).items():
                (self.stack / name).write_text(content + "\n")
            if effective is None:
                services = {}
                for service, kind, name in self.namespace["release_compose_fields"](
                        live, yaml.safe_load((self.stack / "compose.yaml").read_text())):
                    entry = services.setdefault(service, {"environment": {}, "volumes": []})
                    if kind == "setting":
                        entry["environment"][name] = "value"
                    elif kind == "volume":
                        entry["volumes"].append({"target": name})
                effective = {"services": services}
            config = self.root / "effective.json"
            config.write_text(json.dumps(effective))
            driver.compose_call = lambda _stack, *_args: (["cat", config], {})
            self.report = driver.stack_check()
        return driver

    def facts(self, *args, **kwargs):
        return self.compare(*args, **kwargs).owner_facts

    def test_no_change(self):
        driver = self.compare(self.version())
        self.assertEqual((driver.owner_facts, driver.service_update), ([], False))
        self.assertIn("Owner facts: none\nDeploy service: no change", self.report)

    def test_stored_data(self):
        for store in ("TaskServerStore", "AttemptAuthorityService"):
            with self.subTest(store=store):
                stores = {"AttemptAuthorityService": 7, "TaskServerStore": 48}
                facts = self.facts(self.live, after=version_facts({**stores, store: stores[store] + 1}))
                self.assertEqual(facts, [{"rule": "stored-data", "subject": store,
                                          "old": stores[store], "new": stores[store] + 1}])
        self.assertIn("Owner facts: stored-data (AttemptAuthorityService): 7 -> 8", self.report)
        self.assertEqual(self.facts(self.live, after=version_facts(stores)), [])

    def test_new_and_removed_store(self):
        stores = {"AttemptAuthorityService": 7, "TaskServerStore": 48, "NextStore": 1}
        new = {"rule": "stored-data", "subject": "NextStore"}
        self.assertEqual(self.facts(self.live, after=version_facts(stores)), [{**new, "old": None, "new": 1}])
        self.assertEqual(self.facts(self.live, before=version_facts(stores)), [{**new, "old": 1, "new": None}])

    def test_roles(self):
        facts = self.facts(self.live, after=version_facts(roles="3" * 64))
        self.assertEqual(facts, [{"rule": "roles", "subject": "role catalogue", "old": "1" * 64, "new": "3" * 64}])
        self.assertEqual(self.facts(self.live, after=version_facts(roles="1" * 64)), [])

    def test_sign_in(self):
        facts = self.facts(self.live, after=version_facts(sign_in="3" * 64))
        self.assertEqual(facts, [{"rule": "sign-in", "subject": "sign-in sources", "old": "2" * 64, "new": "3" * 64}])
        self.assertEqual(self.facts(self.live, after=version_facts(sign_in="2" * 64)), [])

    def test_server_setup_without_values(self):
        secret = os.urandom(20).hex()
        effective = {"services": {"api": {"environment": {"OLD": secret, "PRIVATE": secret}}}}
        changed = self.version({"compose.yaml": self.COMPOSE + "      ADDED: release-value\n"})
        driver = self.compare(changed, effective=effective)
        self.assertEqual(driver.owner_facts, [{"rule": "server-setup", "subject": "installed stack", "old": [],
                                               "new": ["compose.yaml api setting ADDED", "compose.yaml"]}])
        for value in (secret, "release-value"):
            self.assertNotIn(value, self.report + json.dumps(driver.owner_facts))
        # A stack that differs from both versions in the same way is not a change of this version.
        same = self.version({"compose.yaml": self.COMPOSE})
        self.assertEqual(self.facts(same, effective={"services": {"api": {}}}), [])
        self.assertIn("Older differences: compose.yaml api setting OLD", self.report)

    def test_unreadable_values_count_as_changed(self):
        unreadable = {("stored-data", "AttemptAuthorityService"), ("stored-data", "TaskServerStore"),
                      ("roles", "role catalogue"), ("sign-in", "sign-in sources")}
        wrong = json.dumps({"stores": {"TaskServerStore": "48", "AttemptAuthorityService": True},
                            "roleCatalogue": "", "signInSources": None}).encode()
        for content in (b"", b"{", b"\xff", b"[]", b'{"stores": 1}', wrong):
            for side in ({"before": content}, {"after": content}, {"before": content, "after": content}):
                with self.subTest(**side):
                    facts = self.namespace["owner_facts"](side.get("before", version_facts()),
                                                          side.get("after", version_facts()), [])
                    self.assertEqual({(fact["rule"], fact["subject"]) for fact in facts}, unreadable)
                    self.assertTrue(all(fact["old" if "before" in side else "new"] is None for fact in facts))
        self.compare(self.live, b"", b"")
        self.assertIn("sign-in (sign-in sources): not readable -> not readable", self.report)

    def test_unchecked_stack_counts_as_changed(self):
        facts = self.facts(self.live, effective={})
        self.assertEqual(facts, [{"rule": "server-setup", "subject": "installed stack", "old": [], "new": None}])
        self.assertIn("Stack comparison: not checked", self.report)
        self.assertIn("server-setup (installed stack): none -> not readable", self.report)

    def test_service_update(self):
        script = "deploy/compose/scripts/studio-deploy"
        tests = self.version(files={"deploy/compose/scripts/tests/studio-deploy.test.py": "new"})
        self.assertFalse(self.compare(tests).service_update)
        changed = self.version(files={script: "new"})
        driver = self.compare(changed)
        self.assertEqual((driver.owner_facts, driver.service_update), ([], True))
        self.assertIn("Deploy service: this version brings a new one", self.report)
        # The installed service is already newer than an older candidate.
        self.assertFalse(self.compare(tests, installed=changed).service_update)
        self.assertTrue(self.compare(changed, installed="unknown").service_update)

    def test_service_update_covers_every_unit_of_the_deploy_service(self):
        units = {f"deploy/systemd/{path.name}" for path in (SCRIPTS.parents[1] / "systemd").glob("studio-*")}
        self.assertLessEqual({"deploy/systemd/studio-deploy-hosts.timer", "deploy/systemd/studio-quick.service"}, units)
        self.assertEqual(units - set(self.namespace["SERVICE_PATHS"]), set())

    def test_live_versions_of_deploys_78_to_82(self):
        extracts = json.loads(Path(__file__).with_name("owner-facts.deploys-78-82.json").read_text())
        roles = hashlib.sha256("\n".join(extracts["roleCatalogue"]).encode()).hexdigest()
        found, previous = {}, None
        for version in extracts["versions"]:
            commit = self.version({name: "\n".join(extracts["files"][blob]) + "\n"
                                   for name, blob in version["stack"].items()})
            answer = version_facts(version["stores"], roles)
            if previous:
                found[version["deploy"]] = self.facts(commit, previous[1], answer, live=previous[0])
            previous = commit, answer
        setup = {deploy: {entry.split()[0] for entry in fact["new"]} for deploy, facts in found.items()
                 for fact in facts if fact["rule"] == "server-setup"}
        self.assertEqual(setup, {79: {"compose.yaml", "Caddyfile.cloudflare", "Caddyfile.private", "Caddyfile.public"},
                                 82: {"compose.yaml"}})
        self.assertEqual({deploy: [fact for fact in facts if fact["rule"] != "server-setup"]
                          for deploy, facts in found.items()},
                         {79: [{"rule": "stored-data", "subject": "TaskServerStore", "old": 48, "new": 49}],
                          80: [], 81: [], 82: []})


class ServerTransactionFixture(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        namespace = runpy.run_path(str(SCRIPTS / "studio-deploy"))
        cls.installation = namespace["Installation"]
        cls.namespace = namespace["execute"].__globals__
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
        driver.commit, driver.previous = "a" * 40, "b" * 40
        driver.tag = "v0.9.5-aaaaaaaaa"
        driver.refs = {"api": "api:new", "web": "web:new", "engine": "engine:new"}
        driver.ids = {"api": "api-new", "web": "web-new", "engine": "engine-new"}
        driver.base_images = {"api": "api-old", "frontend": "web-old", "orchestrator-engine": "engine-old"}
        driver.outcome = "stopped-before-switch"
        driver.web_root, driver.web_releases = None, []
        driver.assert_original = Mock()
        driver.check_candidate_images = Mock()
        driver.gate_is_quiet = Mock(return_value=True)
        driver.lane_is_idle = Mock(return_value=True)
        driver.healthy = Mock(return_value=True)
        driver.compose = Mock()
        driver.up = Mock()
        driver.capture_start_log = Mock()
        driver.check_rollback_owner = Mock()
        driver.open_admission = Mock()
        # MessageTests cover the messages with the real command.
        driver.report_result = driver.send_messages = Mock()
        driver.measure_before = Mock(return_value={"reason": "not in this test"})
        driver.missing_quick_changes = Mock(return_value=[])
        driver.watch = Mock(side_effect=lambda: driver.enter("live"))
        with redirect_stdout(io.StringIO()):
            driver.open_transaction()
            driver.enter("closing")


class ServerTransactionTests(ServerTransactionFixture):
    def assert_restored(self):
        for path, contents in self.original.items():
            self.assertEqual(path.read_bytes(), contents)
        self.assertFalse(self.driver.pending.exists())

    def test_invalid_override_restores_original(self):
        self.driver.compose.side_effect = self.refusal("invalid Compose configuration")
        with self.assertRaisesRegex(self.refusal, "invalid Compose configuration"):
            self.driver.override()
        self.driver.settle()
        self.assert_restored()
        self.assertEqual(self.driver.phase, "prepared")
        self.driver.open_admission.assert_called_once()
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
        self.assertEqual((self.driver.outcome, self.driver.phase), ("rolled-back", "went-back"))

    def test_run_report_shows_the_switch_as_running_until_the_watch_has_passed(self):
        self.driver.actions, self.driver.previous = ("switch",), "b" * 40
        self.driver.report = Mock()
        self.driver.perform = lambda action, reason: self.driver.progress("Round 5 of the watch passed")
        states = []
        reporter = Mock(hook_step=lambda record, step, action, kind: states.append((action, step["outcome"], step["note"]
                                                                                   if "note" in step else None)))
        with redirect_stdout(io.StringIO()):
            code = self.namespace["execute"](self.driver, {"steps": []}, SimpleNamespace(
                skip_kori=True, accept_red_verification=None), reporter)
        self.assertEqual(code, 0)
        self.assertEqual(states, [("switch", "running", "Round 5 of the watch passed"), ("switch", "succeeded", None)])

    def test_replaced_api_preserves_recovery_marker(self):
        self.driver.override()
        self.driver.observe_switch = Mock(side_effect=self.refusal("replaced: API is running another image"))
        with self.assertRaisesRegex(self.refusal, "replaced"):
            self.driver.perform("switch", None)
        self.assertEqual((self.driver.phase, self.driver.cause), ("needs-operator", "replaced"))
        self.driver.up.assert_not_called()
        self.assertTrue(self.driver.pending.exists())
        self.assertEqual(self.driver.outcome, "partial")


class RetainedWebAssetTests(ServerTransactionFixture):
    """Files for open tabs across preflight, switch, way back and cleanup."""

    def setUp(self):
        super().setUp()
        self.root = self.driver.stack.parent
        self.assets = self.root / "data/web-assets"
        (self.assets / "files").mkdir(parents=True)
        caddyfile = self.driver.stack / "Caddyfile.frontend"
        shutil.copy2(SCRIPTS.parent / "monolith-networked/Caddyfile.frontend", caddyfile)
        self.volumes = [
            {"type": "bind", "source": str(caddyfile), "target": "/etc/caddy/Caddyfile", "read_only": True},
            {"type": "bind", "source": str(self.assets / "files"), "target": "/srv/retained", "read_only": True}]
        self.driver.studio = {"images": {"api": "repo/api"}, "preflight": "preflight"}
        self.driver.compose = Mock(side_effect=lambda *_args, **_kwargs: json.dumps({"services": {
            "api": {"image": "repo/api:old"}, "frontend": {"volumes": self.volumes}}}))
        self.driver.observe_switch = Mock()
        self.bundles = {version: {f"chunk-AAAAAAA{version.upper()}.js": version, "media/font-SHAREDAA.woff2": "font",
                                  "index.html": version, "ngsw.json": version, "favicon.ico": version}
                        for version in "abcd"}

        def docker(argv, **_kwargs):
            if argv[1] == "create":
                return argv[-1]
            self.assertEqual(argv[1], "cp")
            for name, content in self.bundles[argv[2].split(":")[1][0]].items():
                target = Path(argv[3]) / name
                target.parent.mkdir(exist_ok=True)
                target.write_text(content)
            return ""

        shared = self.namespace["stage_web_assets"].__globals__
        for patcher in (patch.dict(shared, run=docker), patch.object(shared["subprocess"], "run"),
                        patch.dict(self.namespace, run=Mock(return_value="reverse-start=healthy seconds=1"))):
            patcher.start()
            self.addCleanup(patcher.stop)

    def files(self):
        root = self.assets / "files"
        return {path.relative_to(root).as_posix() for path in root.rglob("*") if path.is_file()}

    def expected(self, versions):
        return {f"chunk-AAAAAAA{version.upper()}.js" for version in versions} | {"media/font-SHAREDAA.woff2"}

    def prepare(self, live, target):
        self.driver.base_images["frontend"] = "sha256:" + live * 64
        self.driver.ids["web"] = "sha256:" + target * 64
        return self.driver.preflight()

    def deploy(self, live, target):
        self.assertIsNone(self.prepare(live, target))
        self.driver.override()
        return self.driver.switch()

    def test_third_version_removes_the_files_of_the_first(self):
        self.assertIsNone(self.deploy("a", "b"))
        self.assertEqual(self.files(), self.expected("ab"))
        self.assertIsNone(self.prepare("b", "c"))
        # The running frontend serves this directory, so nothing disappears before the switch.
        self.assertEqual(self.files(), self.expected("abc"))
        self.driver.override()
        self.driver.switch()
        self.assertEqual(self.files(), self.expected("bc"))
        self.assertEqual({path.stem[0] for path in (self.assets / "releases").glob("*.json")}, {"b", "c"})

    def test_files_are_complete_before_compose_replaces_a_container(self):
        def observe(_ready):
            self.assertEqual(self.files(), self.expected("ab"))
            self.assertEqual(len(list((self.assets / "releases").glob("*.json"))), 2)
            self.assertEqual((self.assets / "files/media").stat().st_mode & 0o777, 0o755)

        self.driver.observe_switch.side_effect = observe
        previous = os.umask(0o077)
        self.addCleanup(os.umask, previous)
        self.deploy("a", "b")
        self.driver.observe_switch.assert_called_once()

    def test_way_back_serves_the_version_taken_back(self):
        self.driver.observe_switch.side_effect = self.refusal("API health timed out")
        with self.assertRaisesRegex(self.refusal, "API health timed out"):
            self.deploy("a", "b")
        self.assertEqual(self.driver.outcome, "rolled-back")
        self.assertEqual(self.files(), self.expected("ab"))
        self.driver.observe_switch.side_effect = None
        self.deploy("a", "c")
        self.assertEqual(self.files(), self.expected("ac"))

    def test_different_content_stops_before_the_switch(self):
        self.deploy("a", "b")
        self.bundles["c"]["chunk-AAAAAAAB.js"] = "other content"
        with self.assertRaisesRegex(self.refusal, "not switched.*chunk-AAAAAAAB.js"):
            self.prepare("b", "c")
        self.assertEqual((self.assets / "files/chunk-AAAAAAAB.js").read_text(), "b")
        self.assertFalse(self.driver.pending.exists())
        self.driver.observe_switch.assert_called_once()

    def test_stop_before_the_switch_keeps_both_earlier_versions(self):
        self.deploy("a", "b")
        self.prepare("b", "c")
        self.prune()
        self.assertEqual(self.files(), self.expected("ab"))

    def test_missing_mount_is_reported_and_does_not_stop(self):
        for volumes in (self.volumes[:1], [self.volumes[1]], [self.volumes[0], self.volumes[1] | {"read_only": False}]):
            with self.subTest(volumes=volumes):
                self.volumes = volumes
                self.assertEqual(self.prepare("a", "b"), self.namespace["NOT_RETAINED"])
                self.driver.override()
                self.assertIsNone(self.driver.switch())
                self.assertEqual(self.files(), set())

    def test_failed_cleanup_is_a_note_on_a_successful_switch(self):
        self.prepare("a", "b")
        self.driver.override()
        with (patch.dict(self.namespace, prune_web_releases=Mock(side_effect=OSError("read-only"))),
              redirect_stderr(io.StringIO())):
            self.assertIn("read-only", self.driver.switch())
        self.assertFalse(self.driver.pending.exists())

    def prune(self):
        config = self.root / "config.json"
        config.write_text(json.dumps({"studio": {"stack": str(self.driver.stack)}, "journalDirectory": str(self.root)}))
        rendered = self.driver.compose()
        stdout = io.StringIO()
        with (patch.object(sys, "argv", ["studio-deploy", "--prune-web-assets", "--config", str(config)]),
              patch.dict(self.namespace, run=Mock(return_value=rendered)), redirect_stdout(stdout)):
            self.assertEqual(self.namespace["main"](), 0)
        return stdout.getvalue()

    def test_files_go_after_seven_days(self):
        self.deploy("a", "b")
        for days, versions in ((6.9, "ab"), (7.1, "")):
            for path in (self.assets / "releases").glob("*.json"):
                manifest = json.loads(path.read_text())
                manifest["retainedAt"] = time.time() - days * 24 * 3600
                path.write_text(json.dumps(manifest))
            self.driver.pending.touch()
            self.assertIn("unfinished", self.prune())
            self.assertEqual(self.files(), self.expected("ab"))
            self.driver.pending.unlink()
            self.assertIn("pruned", self.prune())
            self.assertEqual(self.files(), self.expected(versions) if versions else set())
        self.assertTrue((self.assets / "files").is_dir())

    def test_cleanup_leaves_files_alone_during_a_deploy(self):
        self.deploy("a", "b")
        with (self.root / "lock").open("a") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            self.assertIn("a deploy or preparation is running", self.prune())

    def test_only_names_with_a_content_hash_count(self):
        hashed = self.namespace["hashed_asset"]
        for name in ("chunk-2ABCDEF7.js", "media/inter-ABCDEFGH.woff2", "catalogue/main-ABCDEFGH.js.map"):
            self.assertTrue(hashed(name), name)
        for name in ("index.html", "catalogue/index.html", "ngsw.json", "worker-basic.min.js", "icons/icon-512x512.png",
                     "chunk-abcdefgh.js", "chunk-ABCDEFGH"):
            self.assertFalse(hashed(name), name)


class LiveInterfaceTests(ServerTransactionFixture):
    """The folder of the quick interface changes across a switch, a way back and the cleanup."""
    CURRENT, UNUSED = "1" * 64, "2" * 64

    def setUp(self):
        super().setUp()
        self.root = self.driver.stack.parent / "web-live"
        for name in (self.CURRENT, self.UNUSED, "notes"):
            (self.root / name).mkdir(parents=True)
            (self.root / name / "index.html").write_text(name)
        (self.root / "current").symlink_to(self.CURRENT)
        self.driver.live_root = self.root
        self.driver.observe_switch = Mock()

    def link(self):
        return os.readlink(self.root / "current") if (self.root / "current").is_symlink() else None

    def noted(self):
        return json.loads((self.driver.journal / "phase.json").read_text())["webLive"]

    def folders(self):
        return {path.name for path in self.root.iterdir() if not path.is_symlink()}

    def switch(self, days=0):
        self.driver.override()
        now = time.time()
        with patch("time.time", return_value=now + days * 24 * 3600):
            return self.driver.switch()

    def test_link_goes_directly_after_the_new_frontend_is_healthy(self):
        events = []

        def healthy(_stack, service, image):
            events.append((service, image, self.link()))
            return True

        self.driver.healthy = healthy
        self.assertIn(self.CURRENT, self.switch())
        self.assertEqual(events[-2:], [("frontend", "web-new", self.CURRENT), ("orchestrator-engine", "engine-new", None)])
        self.assertIsNone(self.link())
        self.assertEqual(self.noted(), {"root": str(self.root), "target": self.CURRENT})

    def test_target_is_on_the_disk_before_the_link_goes(self):
        def remove(root, target):
            self.assertEqual((root, target, self.link()), (self.root, None, self.CURRENT))
            self.assertEqual(self.noted()["target"], self.CURRENT)

        with patch.dict(self.namespace, set_live_link=Mock(side_effect=remove)) as namespace:
            self.switch()
            namespace["set_live_link"].assert_called_once()

    def test_way_back_restores_the_link_after_the_old_container_runs(self):
        links = {}

        def healthy(_stack, service, image):
            if image == "engine-new":
                raise self.refusal("engine health timed out")
            links[image] = self.link()
            return True

        self.driver.healthy = healthy
        with self.assertRaisesRegex(self.refusal, "engine health"):
            self.switch(days=8)
        self.assertEqual((links["web-old"], self.link()), (None, self.CURRENT))
        self.assertEqual((self.driver.outcome, self.driver.phase), ("rolled-back", "went-back"))
        # Only a successful switch cleans up.
        self.assertEqual(self.folders(), {self.CURRENT, self.UNUSED, "notes"})

    def test_unhealthy_frontend_leaves_the_link_alone(self):
        self.driver.healthy_frontend = Mock(side_effect=self.refusal("frontend health timed out"))
        with self.assertRaisesRegex(self.refusal, "frontend health"):
            self.switch()
        self.assertEqual((self.link(), self.noted()), (self.CURRENT, None))

    def test_link_that_cannot_be_removed_takes_the_switch_back(self):
        with (patch.dict(self.namespace, set_live_link=Mock(side_effect=PermissionError("read-only"))),
              self.assertRaisesRegex(OSError, "read-only")):
            self.switch()
        self.assertEqual((self.driver.outcome, self.driver.phase, self.link()),
                         ("rolled-back", "went-back", self.CURRENT))

    def test_cleanup_after_seven_days_keeps_both_protected_folders(self):
        self.assertIn(self.CURRENT, self.switch(days=6.9))
        self.assertEqual(self.folders(), {self.CURRENT, self.UNUSED, "notes"})
        set_link, prune = (self.namespace[name] for name in ("set_live_link", "prune_live"))
        # A quick change after the switch: the noted folder and the new target both stay.
        newer = "3" * 64
        (self.root / newer).mkdir()
        (self.root / f".removed-{'4' * 64}").mkdir()
        set_link(self.root, newer)
        with patch("time.time", return_value=time.time() + 8 * 24 * 3600):
            prune(self.root, self.CURRENT)
        self.assertEqual(self.folders(), {self.CURRENT, newer, "notes"})
        self.assertEqual(self.link(), newer)

    def test_successful_switch_removes_old_folders(self):
        self.switch(days=8)
        self.assertEqual(self.folders(), {self.CURRENT, "notes"})

    def test_failed_cleanup_is_a_note_on_a_successful_switch(self):
        with (patch.dict(self.namespace, prune_live=Mock(side_effect=OSError("read-only"))),
              redirect_stderr(io.StringIO())):
            self.assertIn("Old quick interface changes not removed: read-only", self.switch())
        self.assertEqual(self.driver.phase, "live")

    def test_report_of_the_mount(self):
        caddyfile = self.driver.stack / "Caddyfile.frontend"
        shutil.copy2(SCRIPTS.parent / "monolith-networked/Caddyfile.frontend", caddyfile)
        volumes = [{"type": "bind", "source": str(caddyfile), "target": "/etc/caddy/Caddyfile"},
                   {"type": "bind", "source": str(self.root), "target": "/srv/live", "read_only": True}]
        report = self.namespace["live_mount"]
        self.assertEqual(report({"frontend": {"volumes": volumes[:1]}}), (
            None, "Quick interface changes are not possible: the folder web-live is not mounted"))
        root, text = report({"frontend": {"volumes": volumes}})
        self.assertEqual(root, self.root)
        self.assertIn("are possible", text)
        caddyfile.write_text("root /srv/studio\n")
        root, text = report({"frontend": {"volumes": volumes}})
        self.assertEqual(root, self.root)
        self.assertIn("Caddyfile.frontend does not serve /srv/live", text)


class PreparedFixtureTests(DryRunFixture):
    def test_fixture_run_writes_complete_result(self):
        self.config["journalDirectory"] = str(self.root / "journal")
        path = self.root / "config.json"
        path.write_text(json.dumps(self.config))
        result = subprocess.run([self.script, "--commit", self.facts["commit"], "--config", path, "--prepare-only"],
                                text=True, capture_output=True, timeout=10, cwd=self.root)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(sorted(entry.name for entry in (self.root / "journal").iterdir() if entry.is_file()), ["lock"])
        prepared = json.loads(next((self.root / "journal").glob("prepare-*/prepared.json")).read_text())
        assert_complete(self, prepared, self.facts["commit"], self.facts["fromCommit"])
        self.assertEqual(prepared["ownerFacts"], self.facts["artifacts"]["ownerFacts"])
        self.assertIs(prepared["serviceUpdate"], False)

    def test_dry_run_plans_five_steps(self):
        result = self.invoke("--dry-run", "--prepare-only")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual([step["name"] for step in self.record(result)["steps"]], PREPARED_STEPS)

    def test_red_verification_cannot_be_accepted(self):
        result = self.invoke("--prepare-only", "--accept-red-verification", "exception")
        self.assertEqual(result.returncode, 2)


def assert_complete(case, prepared, commit, live):
    case.assertEqual((prepared["outcome"], prepared["commit"], prepared["liveCommit"], prepared["workerCommit"]),
                     ("prepared", commit, live, commit))
    case.assertEqual(sorted(prepared["images"]), ["api", "engine", "web"])
    for image in (*prepared["images"].values(), prepared["reviewImage"]):
        case.assertTrue(image["ref"] and image["id"])
    case.assertRegex(prepared["agentHostReleaseId"], r"^\d{8}T\d{6}Z-v0\.9\.5-" + commit[:9] + "$")
    case.assertEqual(prepared["verification"], {"result": "green", "repeatedTests": []})
    case.assertEqual(prepared["reverseStart"], {"result": "healthy", "seconds": 41})
    case.assertNotIn("no-way-back", [fact["rule"] for fact in prepared["ownerFacts"]])
    case.assertEqual([step["name"] for step in prepared["steps"]], PREPARED_STEPS)
    for step in prepared["steps"]:
        case.assertEqual(step["outcome"], "succeeded")
        case.assertTrue(step["startedAtUtc"] and step["endedAtUtc"])
    case.assertTrue(prepared["startedAtUtc"] and prepared["endedAtUtc"])


# The fixture hosts are this machine: ssh runs the remote command here. A file
# "lost" holds shell patterns, and each one drops the first matching connection.
SSH_STUB = """#!/bin/sh
while [ "$1" = -o ]; do shift 2; done
[ "$1" != -- ] || shift
host=$1; shift
echo "ssh $host $*" >> "$STUB/calls"
if [ -e "$STUB/down" ]; then echo "connect to $host: timed out" >&2; exit 255; fi
for lost in "$STUB"/lost/*; do
    [ -e "$lost" ] || continue
    pattern=$(cat "$lost")
    case "$*" in $pattern)
        rm "$lost"
        case "$lost" in *-after) sh -c "$*" >/dev/null 2>&1 ;; esac
        echo "Connection reset" >&2; exit 255 ;;
    esac
done
exec sh -c "$*"
"""
DOCKER_STUB = """#!/bin/sh
echo "docker $*" >> "$STUB/calls"
for last; do :; done
image() { echo "$STUB/images/$(echo "${1#id-}" | tr '/:' '__')"; }
release() {
    mkdir -p "$STUB/tar/$1"; echo binary > "$STUB/tar/$1/$2"; tar -C "$STUB/tar" -cf - "$1"
}
case "$*" in
    "info -f"*) echo "$STUB" ;;
    compose*" ps -aq "*) echo "c-$last" ;;
    compose*"config --format json") echo '{"services":{"api":{"image":"api:old"},"frontend":{}}}' ;;
    *"{{json .Config.Env}} c-api") echo '[]' ;;
    *"{{json .Config.Env}} c-review") echo "[\\"RUNNER_RELEASE_ID=live\\",\\"RUNNER_RELEASE_COMMIT=$LIVE\\"]" ;;
    *"{{.Image}} c-"*) echo live-image ;;
    "image inspect"*"image.revision"*live-image) echo "$LIVE" ;;
    "images -q --filter "*) file=$(image "${last#reference=}"); [ ! -e "$file" ] || cut -d' ' -f1 "$file" ;;
    "image inspect -f {{.Id}} {{index"*) cat "$(image "$last")" ;;
    "image inspect -f {{.Id}} "*) cut -d' ' -f1 "$(image "$last")" ;;
    "image inspect -f {{index"*) cut -d' ' -f2 "$(image "$last")" ;;
    "image rm "*) rm "$(image "$last")" ;;
    "build "*)
        while [ "$1" != --tag ]; do shift; done
        [ "$last" != - ] || cat > /dev/null
        echo "id-$2 $TARGET" > "$(image "$2")" ;;
    create*) echo "$last" > "$STUB/created"; echo created ;;
    "cp created:/app -")
        rm -rf "$STUB/tar/app"; mkdir -p "$STUB/tar/app"
        facts="$STUB/facts/$(cut -d: -f1 "$STUB/created")"
        [ ! -e "$facts" ] || cp "$facts" "$STUB/tar/app/version-facts.json"
        release app OrchestratorApi.dll ;;
    "cp c-review:/opt/agent-host -") release agent-host agent-host.dll ;;
    "rm created") ;;
    *) echo "unexpected docker $*" >&2; exit 64 ;;
esac
"""
DOTNET_STUB = """#!/bin/sh
echo "dotnet $*" >> "$STUB/calls"
[ "$1" = publish ] || exit 0
for last; do :; done
mkdir -p "$last"
echo binary > "$last/OrchestratorApi.dll"; echo binary > "$last/agent-host.dll"
printf '#!/bin/sh\\necho 0.9.5+sha.%s\\n' "$TARGET" > "$last/agent-host"; chmod 755 "$last/agent-host"
"""
SUDO_STUB = """#!/bin/sh
echo "sudo $*" >> "$STUB/calls"
[ "$2" != /usr/local/sbin/studio-deploy-approve ] || touch "$STUB/approvals/$(cat "$STUB/publish/$3/release-id").sha256"
[ "$2" != /stack/preflight-start.sh ] || cat "$STUB/preflight"
"""
OLD, PREVIOUS, LIVE = "c" * 40, "b" * 40, "a" * 40


class HostFixture(unittest.TestCase):
    """Stub programs for the hosts, with real Git, tar and shell commands."""

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = root = Path(scratch.name)
        for name in ("bin", "images", "lost", "approvals", "publish", "gate/releases", "source", "home",
                     "runner/live-release"):
            (root / name).mkdir(parents=True)
        for name, body in (("ssh", SSH_STUB), ("docker", DOCKER_STUB), ("dotnet", DOTNET_STUB),
                           ("sudo", SUDO_STUB), ("node", "#!/bin/sh\n")):
            (root / "bin" / name).write_text(body)
            (root / "bin" / name).chmod(0o755)
        (root / "runner/live-release/COMMIT").write_text(LIVE + "\n")
        (root / "runner/live-release/agent-host.dll").write_text("binary")
        (root / "runner/current").symlink_to("live-release")
        for name, body in (("VERSION", "0.9.5\n"), ("deploy/agy/agy-release.json", '{"version": "1.5.30"}'),
                           ("deploy/agy/install-image-cli.sh", "true\n"), ("scripts/npm-frontend.sh", "true\n")):
            path = root / "source" / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(body)
        self.git("init", "-q")
        self.git("add", ".")
        self.git("-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-qm", "fixture")
        self.commit = self.git("rev-parse", "HEAD")
        subprocess.run(["git", "init", "-q", "--bare", root / "gate/source"], check=True)
        # An installed copy holds only the files of the runbook's install command and no Git repository.
        self.script = root / "opt/deploy/compose/scripts/studio-deploy"
        self.script.parent.mkdir(parents=True)
        for name in ("studio-deploy", "studio-deploy-check.py", "studio-deploy-review.py", "studio-deploy-verify.sh",
                     "version_message.py"):
            shutil.copy2(SCRIPTS / name, self.script.parent)
        for name in ("deploy/networked/remote_host.py", "scripts/operator/verify_full_reports.py"):
            (root / "opt" / name).parent.mkdir(parents=True)
            shutil.copy2(SCRIPTS.parents[2] / name, root / "opt" / name)
        self.journal = root / "journal"
        self.config = root / "config.json"
        self.config.write_text(json.dumps({
            "studioUrl": "https://studio.example.invalid", "project": "Studio", "journalDirectory": str(self.journal),
            "studio": {
                "hostname": os.uname().nodename, "stack": str(root), "engineStack": str(root / "home"),
                "sourceRepository": str(root / "source"), "catalogDirectory": str(root / "catalog"),
                "preflight": "/stack/preflight-start.sh", "buildStatusRoot": str(root / "status"),
                "runnerBuildRoot": str(root / "publish"), "runnerApprovals": str(root / "approvals"),
                "runnerCurrent": str(root / "runner/current"), "runnerInstaller": "/sbin/agent-runner-deploy",
                "runnerServices": ["agent-runner.service", "agent-runner-review.service"],
                "runnerClients": ["runner", "runner-review"],
                "images": {"api": "api", "web": "web", "engine": "engine"},
            },
            "gate": {"ssh": "gate-host", "studioSshHost": "gate-host", "sourceRepository": str(root / "gate/source"),
                     "releases": str(root / "gate/releases")},
            "review": {"ssh": "review-host", "stack": "/review", "runnerDirectory": "/opt/agent-host",
                       "imageRepository": "review", "baseImage": "base@sha256:" + "0" * 64,
                       "services": {"review": {"role": "review", "clientId": "client", "workRoot": "/work"}}},
        }))
        (root / "preflight").write_text("Preflight healthy after 37s\nreverse-start=healthy seconds=41\n"
                                         "result=healthy seconds=37\n")
        self.now = 1000.0
        self.disk = SimpleNamespace(total=1000 * 10**9, free=500 * 10**9)
        environment = {"PATH": f"{root / 'bin'}:{os.environ['PATH']}", "STUB": str(root), "TARGET": self.commit,
                       "LIVE": LIVE, "HOME": str(root / "home")}

        real_sleep = time.sleep

        def sleep(seconds):
            # subprocess polls its children with shorter sleeps.
            if seconds < 1:
                real_sleep(seconds)
            else:
                self.now += seconds
                self.while_waiting()
                # The full check is a real process and needs real time between two reads.
                real_sleep(0.05)

        for replaced in (patch.dict(os.environ, environment), patch("time.sleep", side_effect=sleep),
                         patch("time.monotonic", side_effect=lambda: self.now),
                         patch("shutil.disk_usage", side_effect=lambda _path: self.disk)):
            replaced.start()
            self.addCleanup(replaced.stop)
        self.addCleanup(os.umask, os.umask(0o077))
        for signum in (signal.SIGTERM, signal.SIGINT, signal.SIGHUP):
            self.addCleanup(signal.signal, signum, signal.getsignal(signum))

    def while_waiting(self):
        """Tests replace this to change a host while the chain waits."""

    def git(self, *args):
        return subprocess.run(["git", "-C", self.root / "source", *args], check=True, text=True,
                              capture_output=True).stdout.strip()

    def prepare(self):
        stderr = io.StringIO()
        with (patch.object(sys, "argv", [str(self.script), "--commit", self.commit, "--config", str(self.config),
                                        "--prepare-only"]),
              redirect_stdout(io.StringIO()), redirect_stderr(stderr)):
            with self.assertRaises(SystemExit) as exited:
                runpy.run_path(str(self.script), run_name="__main__")
        results = sorted(self.journal.glob("prepare-*/prepared.json"), key=lambda path: path.stat().st_mtime_ns)
        return exited.exception.code, json.loads(results[-1].read_text()), stderr.getvalue()

    def calls(self):
        return (self.root / "calls").read_text().splitlines()


class PreparationTests(HostFixture):
    """Run the real preparation."""

    def test_prepares_without_touching_a_running_container(self):
        code, prepared, stderr = self.prepare()
        self.assertEqual(code, 0, stderr)
        assert_complete(self, prepared, self.commit, LIVE)
        self.assertIn("Open tabs lose their files at this switch", prepared["steps"][-1]["note"])
        self.assertFalse((self.journal / "switch-pending").exists())
        self.assertEqual(list(self.journal.glob("*/deploy-record.json")), [])
        changes = [call for call in self.calls() if "docker" in call
                   and {"up", "restart", "stop", "start", "kill"} & set(call.split())]
        self.assertEqual(changes, [])
        worker = self.root / "gate/releases" / self.commit
        self.assertEqual((worker / "backend/COMMIT").read_text().strip(), self.commit)
        for status in (worker / "build.status", *(self.root / "status" / self.commit / f"{name}.status"
                                                  for name in ("images", "runner"))):
            self.assertEqual(status.read_text().strip(), "green")
        rows = json.loads((self.root / "catalog/catalog.json").read_text())
        self.assertEqual({row["role"] for row in rows if row["revision"] == self.commit}, {"studio", "gate"})
        # Images and releases must stay readable for the users of the containers.
        self.assertEqual((self.root / "publish" / self.commit / "agent-host.dll").stat().st_mode & 0o777, 0o644)

    def test_failed_start_of_the_live_version_waits_for_the_owner(self):
        for lines, reverse in ((["reverse-start=exited seconds=12", "result=healthy seconds=37"],
                                {"result": "exited", "seconds": 12}),
                               # An older installed preflight does not know the second start.
                               (["result=healthy seconds=37"], {"result": "not-reported", "seconds": 0})):
            with self.subTest(reverse=reverse):
                (self.root / "preflight").write_text("\n".join(lines) + "\n")
                code, prepared, stderr = self.prepare()
                self.assertEqual((code, prepared["outcome"]), (0, "prepared"), stderr)
                self.assertEqual(prepared["reverseStart"], reverse)
                # The comparison of the two versions stays in the list.
                self.assertEqual([fact["rule"] for fact in prepared["ownerFacts"]],
                                 ["stored-data", "stored-data", "roles", "sign-in", "server-setup", "no-way-back"])
                self.assertEqual(prepared["ownerFacts"][-1], {"rule": "no-way-back", "subject": "live version",
                                                              "old": LIVE, "new": self.commit})
                self.assertIn(f"Way back not proven: {reverse['result']}. Owner fact no-way-back",
                              prepared["steps"][-1]["note"])

    def test_failed_start_of_the_candidate_ends_the_preparation(self):
        sudo = self.root / "bin/sudo"
        sudo.write_text(SUDO_STUB + '[ "$2" != /stack/preflight-start.sh ] || exit 1\n')
        code, prepared, _ = self.prepare()
        self.assertEqual((code, prepared["outcome"], prepared["reverseStart"]), (1, "failed", None))
        self.assertEqual([fact["rule"] for fact in prepared["ownerFacts"]],
                         ["stored-data", "stored-data", "roles", "sign-in", "server-setup"])
        self.assertIn("preflight failed, not switched", prepared["steps"][-1]["note"])

    def test_owner_facts_come_from_the_two_images_and_stop_nothing(self):
        # Images from before the answer existed, and a stack that cannot be read.
        code, prepared, stderr = self.prepare()
        self.assertEqual((code, prepared["outcome"]), (0, "prepared"), stderr)
        self.assertEqual([(fact["rule"], fact["old"], fact["new"]) for fact in prepared["ownerFacts"]],
                         [("stored-data", None, None)] * 2 + [("roles", None, None), ("sign-in", None, None),
                                                              ("server-setup", [], None)])
        self.assertIs(prepared["serviceUpdate"], True)
        (self.root / "facts").mkdir()
        (self.root / "facts/live-image").write_bytes(version_facts())
        (self.root / "facts/id-api").write_bytes(version_facts({"AttemptAuthorityService": 7, "TaskServerStore": 49}))
        code, prepared, stderr = self.prepare()
        self.assertEqual((code, prepared["outcome"]), (0, "prepared"), stderr)
        self.assertEqual(prepared["ownerFacts"], [
            {"rule": "stored-data", "subject": "TaskServerStore", "old": 48, "new": 49},
            {"rule": "server-setup", "subject": "installed stack", "old": [], "new": None}])
        line = "Owner facts: stored-data (TaskServerStore): 48 -> 49; server-setup (installed stack): none -> not readable"
        self.assertIn(line, prepared["note"])
        self.assertIn(line, prepared["steps"][-1]["note"])

    def test_second_preparation_reuses_the_builds(self):
        self.assertEqual(self.prepare()[0], 0)
        (self.root / "calls").unlink()
        code, prepared, stderr = self.prepare()
        self.assertEqual(code, 0, stderr)
        assert_complete(self, prepared, self.commit, LIVE)
        self.assertEqual([call for call in self.calls() if call.startswith(("docker build --file", "dotnet publish"))], [])

    def test_one_lost_connection_is_repeated(self):
        lost = {"read": "docker images -q *", "ref": "git-receive-pack *", "archive": "docker cp *",
                "copy": "*tar -xf*", "promote-after": "*OrchestratorApi.dll*mv*", "build-after": "*docker build *",
                "status": "cat */build.status"}
        for name, pattern in lost.items():
            (self.root / "lost" / name).write_text(pattern)
        code, prepared, stderr = self.prepare()
        self.assertEqual(code, 0, stderr)
        assert_complete(self, prepared, self.commit, LIVE)
        self.assertEqual(list((self.root / "lost").iterdir()), [])
        self.assertEqual(stderr.count("did not answer, trying again"), len(lost))
        # The first review build finished although its answer was lost.
        self.assertEqual(len([call for call in self.calls() if call.startswith("docker build --tag review:")]), 1)

    def test_host_down_ends_after_ten_minutes_with_its_name(self):
        (self.root / "down").touch()
        started = self.now
        code, prepared, stderr = self.prepare()
        self.assertEqual((code, prepared["outcome"]), (1, "failed"))
        self.assertIn("gate-host did not answer for 10 minutes", prepared["steps"][-1]["note"])
        self.assertIn("gate-host did not answer for 10 minutes", stderr)
        self.assertEqual(self.now - started, 600)

    def test_remote_failure_is_not_repeated(self):
        namespace = runpy.run_path(str(self.script))
        with self.assertRaisesRegex(namespace["Refusal"], "exited 3"):
            namespace["repeat"]("gate-host", lambda: namespace["run"](namespace["ssh"]("gate-host", "sh", "-c", "exit 3")))
        self.assertEqual(self.now, 1000.0)

    def test_low_disk_space_stops_before_the_builds(self):
        for free, total in ((19 * 10**9, 100 * 10**9), (140 * 10**9, 1000 * 10**9)):
            with self.subTest(free=free):
                self.disk = SimpleNamespace(total=total, free=free)
                code, prepared, _ = self.prepare()
                self.assertEqual((code, prepared["outcome"]), (1, "failed"))
                self.assertIn("the builds need 20 GB and 15 %", prepared["steps"][-1]["note"])
                self.assertFalse(any("build" in call.split() or "publish" in call.split() for call in self.calls()))

    def test_failed_build_is_red_and_can_be_repeated(self):
        dotnet = self.root / "bin/dotnet"
        dotnet.write_text("#!/bin/sh\nexit 1\n")
        code, prepared, _ = self.prepare()
        self.assertEqual((code, prepared["steps"][-1]["name"]), (1, "Builds"))
        self.assertEqual((self.root / "status" / self.commit / "runner.status").read_text(), "red\n")
        dotnet.write_text(DOTNET_STUB)
        code, prepared, stderr = self.prepare()
        self.assertEqual(code, 0, stderr)
        assert_complete(self, prepared, self.commit, LIVE)

    def old_artifacts(self, commit, *, owned=True):
        """Files that an older attempt left for a commit."""
        paths = [self.root / "images" / f"api_{commit}", self.root / "publish" / commit,
                 self.root / "gate/releases" / commit]
        paths[0].write_text(f"id {commit}\n")
        for path in paths[1:]:
            path.mkdir()
        if owned:
            (self.journal / "artifacts").mkdir(parents=True, exist_ok=True)
            (self.journal / "artifacts" / f"{commit}.json").write_text(json.dumps(
                [["image", f"api:{commit}"], ["runner", None], ["worker", None], ["ref", None]]))
        return paths

    def test_cleanup_keeps_live_previous_and_foreign_artifacts(self):
        old = self.old_artifacts(OLD)
        kept = [*self.old_artifacts(LIVE), *self.old_artifacts(PREVIOUS), *self.old_artifacts("d" * 40, owned=False)]
        self.assertEqual(self.prepare()[0], 0)
        self.assertTrue(all(path.exists() for path in old), "without a deploy record the previous version is unknown")
        record = self.journal / "deploy-1/deploy-record.json"
        record.parent.mkdir()
        record.write_text(json.dumps({"toCommit": LIVE, "fromCommit": PREVIOUS, "startedAtUtc": "2026-12-20T00:00:00Z",
                                      "steps": [{"name": "Server switch", "outcome": "succeeded"}]}))
        code, _, stderr = self.prepare()
        self.assertEqual(code, 0, stderr)
        self.assertEqual([path for path in old if path.exists()], [])
        self.assertEqual([path for path in kept if not path.exists()], [])
        self.assertTrue((self.root / "publish" / self.commit).exists())
        self.assertFalse((self.journal / "artifacts" / f"{OLD}.json").exists())

    def test_switch_reuses_the_prepared_attempt(self):
        code, prepared, stderr = self.prepare()
        self.assertEqual(code, 0, stderr)
        namespace = runpy.run_path(str(self.script))["execute"].__globals__
        namespace["SOURCE"] = self.root / "source"
        with patch.dict(os.environ, {"STUDIO_DEPLOY_TOKEN": "fixture"}):
            driver = namespace["Installation"](json.loads(self.config.read_text()), self.commit, False)
        driver.use_prepared(prepared["id"])
        driver.missing_quick_changes = Mock(return_value=[])
        (self.root / "calls").unlink()
        driver.builds()
        self.assertIn(prepared["id"], driver.verification(None))
        self.assertIn(prepared["id"], driver.review_image())
        self.assertEqual(driver.review_id, prepared["reviewImage"]["id"])
        self.assertFalse(any("studio-deploy-check.py" in call or "build" in call.split() for call in self.calls()))
        (self.root / "images" / f"web_v0.9.5-{self.commit[:9]}").write_text(f"other {self.commit}\n")
        with self.assertRaisesRegex(namespace["Refusal"], "the builds changed after"):
            driver.builds()
        with self.assertRaisesRegex(namespace["Refusal"], "expected the name"):
            driver.use_prepared("../" + prepared["id"])

    def test_missing_commit_is_fetched_after_a_lost_connection(self):
        repository = self.root / "mirror"
        subprocess.run(["git", "init", "-q", repository], check=True)
        subprocess.run(["git", "-C", repository, "remote", "add", "origin", f"origin-host:{self.root / 'source'}"], check=True)
        (self.root / "lost/fetch").write_text("git-upload-pack *")
        namespace = runpy.run_path(str(self.script))
        with patch.dict(os.environ, {"GIT_SSH_COMMAND": "ssh"}), redirect_stderr(io.StringIO()) as stderr:
            namespace["fetch_commit"](repository, self.commit)
            self.assertIn("origin-host did not answer, trying again", stderr.getvalue())
            with self.assertRaisesRegex(namespace["Refusal"], "not our ref"):
                namespace["fetch_commit"](repository, "e" * 40)
        self.assertEqual(self.now, 1002.0)

    def test_signal_ends_the_wait_for_builds(self):
        namespace = runpy.run_path(str(self.script))
        driver = namespace["Installation"].__new__(namespace["Installation"])
        driver.studio, driver.commit = {"buildStatusRoot": str(self.root / "status")}, self.commit
        driver.worker = self.root / "worker"
        driver.gate_repeat = Mock(side_effect=namespace["Abort"]("deploy interrupted by signal 15"))
        with self.assertRaisesRegex(namespace["Abort"], "signal 15"):
            driver.check_builds()


# Containers, images and Compose settings with a state, so that a stopped switch leaves a real mixture.
CONTAINER_STUB = """#!/usr/bin/env -S python3 -I -S
import io, json, os, signal, sys, tarfile
from pathlib import Path
stub, args = Path(os.environ["STUB"]), sys.argv[1:]
with (stub / "calls").open("a") as calls: calls.write("docker " + " ".join(args) + "\\n")
state = json.loads((stub / "containers.json").read_text())
def image(ref): return (stub / "images" / ref.removeprefix("id-").replace("/", "_").replace(":", "_")).read_text().split()
def settings():
    env = dict(line.split("=", 1) for line in Path(".env").read_text().splitlines())
    if "ENGINE_VERSION" in env:
        return {"orchestrator-engine": env.get("ORCHESTRATOR_ENGINE_IMAGE_REF", "engine:" + env["ENGINE_VERSION"])}
    images = {"api": "api:" + env["STUDIO_VERSION"], "frontend": "web:" + env["STUDIO_VERSION"]}
    override = Path("compose.override.yaml")
    services = json.loads(override.read_text())["services"] if override.exists() else {}
    return images | {name: service["image"] for name, service in services.items() if "image" in service}
def save():
    # Another docker process reads this file at the same time.
    (stub / "containers.tmp").write_text(json.dumps(state))
    (stub / "containers.tmp").replace(stub / "containers.json")
def named(name): return (stub / name).read_text().split() if (stub / name).exists() else []
if args[:2] == ["container", "inspect"]: args = args[1:]
entry = next((entry for entry in state.values() if entry["id"] == args[-1]), {}) if args[0] == "inspect" else {}
service = next((name for name, value in state.items() if value is entry), None)
if args[:2] == ["compose", "--project-directory"] and args[3] != "ps":
    # The review Compose project.
    entry = state[args[-1]]
    if args[3] == "stop": entry.update(exit="137" if args[-1] in named("stuck") else "0", status="exited")
    else:
        ref = os.environ["REVIEW_IMAGE_REF"]
        entry.update(id=entry["id"] + "+", image=image(ref)[0], ref=ref, restarts=0, status="running")
    save()
elif args[0] == "inspect" and ("State.ExitCode" in args[2] or "RestartCount" in args[2] or "Config" in args[2]
                               or args[2] in ("{{.State.Health.Status}}", "{{.State.Status}}")):
    if "RestartCount" in args[2]:
        if service in named("loop") and entry["image"] != "id-review:old":
            entry["restarts"] += 1
            save()
        print(entry["id"] + "/start " + str(entry["restarts"]))
    elif "ExitCode" in args[2]: print(entry["exit"])
    elif "{{.State.Status}}" == args[2]: print(entry.get("status", "running"))
    elif "json" in args[2]: print(json.dumps(["RUNNER_RELEASE_ID=" + entry["image"], "RUNNER_RELEASE_COMMIT=" + image(entry["image"])[1]]))
    elif "Config.Image" in args[2]: print(entry.get("ref", "review:old"), entry["image"])
    else: print("unhealthy" if entry["image"] in named("unhealthy") else "healthy")
elif args[0] == "top":
    if next(value for value in state.values() if value["id"] == args[1]).get("status", "running") != "running":
        sys.exit("Error response from daemon: container " + args[1] + " is not running")
    rows = stub / ("top-" + next(name for name, value in state.items() if value["id"] == args[1]))
    print("PID ELAPSED COMMAND\\n7 90000 /opt/agent-host/agent-host --role x" + ("\\n" + rows.read_text() if rows.exists() else ""))
elif args[0] == "cp":
    with tarfile.open(fileobj=sys.stdout.buffer, mode="w|") as archive:
        for name in ("agent-host", "agent-host.dll"):
            member = tarfile.TarInfo("agent-host/" + name)
            member.size = 6
            archive.addfile(member, io.BytesIO(b"binary"))
elif args[0] == "compose":
    if "config" in args:
        services = {name: {"image": ref} for name, ref in settings().items()}
        if "frontend" in services and (stub / "web-live").exists():
            services["frontend"]["volumes"] = [
                {"type": "bind", "source": str(stub / "web-live"), "target": "/srv/live", "read_only": True}]
        print(json.dumps({"services": services}))
    elif "ps" in args: print(state[args[-1]]["id"])
    elif "up" in args:
        for service in args[args.index("never") + 1:]:
            wanted = image(settings()[service])[0]
            if state[service]["image"] != wanted:
                state[service] = {"id": state[service]["id"] + "+", "image": wanted}
                save()
            kill = stub / "kill-up"
            if kill.exists() and kill.read_text() == service:
                kill.unlink()
                os.kill(int((stub / "pid").read_text()), signal.SIGKILL)
                sys.exit(1)
    else: sys.exit("unexpected " + " ".join(args))
elif args[0] == "inspect":
    found = next((entry["image"] for entry in state.values() if entry["id"] == args[-1]), None)
    if found is None: sys.exit("Error: No such object: " + args[-1])
    sick = (stub / "unhealthy").read_text().split() if (stub / "unhealthy").exists() else []
    print(found if "Running" not in args[2] else found + (" true unhealthy" if {found, args[-1]} & set(sick) else " true healthy"))
elif args[:2] == ["image", "inspect"]:
    found = image(args[-1])
    print(" ".join(part for part, name in zip(found, (".Id", "revision")) if name in args[3]))
elif args[0] == "info": print(stub)
elif args[0] == "images": print("id-" + args[-1].removeprefix("reference="))
elif args[0] == "exec":
    # CPU time of the API: the cores of its version for each second of the fast clock.
    new = args[1] == state["api"]["id"] and not state["api"]["image"].endswith(":old")
    clock = float((stub / "clock").read_text()) if (stub / "clock").exists() else 0
    cores = (float((stub / "cores").read_text()) if new and (stub / "cores").exists() else 0.5) if args[1] == state["api"]["id"] else 0
    print(f"usage_usec {int(clock * cores * 1e6)}\\nuser_usec 0")
elif args[0] == "logs":
    if (stub / "log").exists() and not state["api"]["image"].endswith(":old"): print((stub / "log").read_text())
else: sys.exit("unexpected " + " ".join(args))
"""
# Runs the real command line in its own process, with a fast clock and a Studio that answers from files.
SWITCH_RUNNER = """
import contextlib, io, json, os, re, runpy, shlex, shutil, subprocess, sys, time
from datetime import datetime, timedelta, timezone
from email.message import Message
from pathlib import Path
from types import SimpleNamespace
from urllib.error import HTTPError, URLError
stub, options = Path(os.environ["STUB"]), json.loads(os.environ["OPTIONS"])
(stub / "pid").write_text(str(os.getpid()))
script = runpy.run_path(sys.argv[1])["main"].__globals__
# Only the tests of the watch itself need all of its rounds.
script["WATCH_SECONDS"] = options.get("watch", 240)
script["HOST_PROOF_POLL"], script["HOST_POLL"] = 150, options.get("host_poll", 60)
Installation, enter = script["Installation"], script["Installation"].enter
passed, sleep, monotonic = 0, time.sleep, time.monotonic
def fast_sleep(seconds):
    global passed
    passed += seconds * options.get("speed", 1) if seconds >= 1 else 0
    (stub / "clock").write_text(str(passed))
    if passed >= options.get("stop_at", 10**9): os.kill(os.getpid(), options.get("signal", 9))
    sleep(min(seconds, 0.01))
    while seconds >= 1 and (stub / "hold").exists(): sleep(0.01)
time.sleep, time.monotonic = fast_sleep, lambda: monotonic() + passed
shutil.disk_usage = lambda path: SimpleNamespace(total=10**12, free=options.get("free", 10**11))
def entered(driver, phase, *args):
    enter(driver, phase, *args)
    with (stub / "phases").open("a") as log: log.write(json.dumps([phase, monotonic() + passed]) + "\\n")
    if options.get("swap") == phase:
        state = json.loads((stub / "containers.json").read_text())
        state["api"] = {"id": "c-foreign", "image": "foreign"}
        (stub / "containers.json").write_text(json.dumps(state))
    if options.get("stop") in (phase, *args): os.kill(os.getpid(), options.get("signal", 9))
Installation.enter = entered
note_check = Installation.note_check
def checked(driver, entry):
    note_check(driver, entry)
    if options.get("stop_check"):
        options["stop_check"] -= entry["stage"] == "Watch"
        if not options["stop_check"]: os.kill(os.getpid(), options.get("signal", 9))
Installation.note_check = checked
def version(): return "old" if json.loads((stub / "containers.json").read_text())["api"]["image"].endswith(":old") else "new"
def fails(path):
    for rule in options.get("fail", ()):
        part, on, skip, count = rule
        # A part with "$" at its end belongs to the end of the path.
        if part in path + "$" and version() in on:
            rule[2] -= skip > 0
            if not skip and count:
                rule[3] -= 1
                return True
class Answer(io.BytesIO):
    def __init__(self, body, kind="application/json"):
        super().__init__(body if isinstance(body, bytes) else json.dumps(body).encode())
        self.headers = Message()
        self.headers["Content-Type"] = kind
cards = {}
# The answers of StudioVersionStartEndpoints for the hold, the file and the ways back. "answers" replaces them in order.
def studio_version(path, body):
    saved = stub / "studio-version.json"
    hold = json.loads(saved.read_text()) if saved.exists() else {"on": False, "offAtUtc": None}
    if path.endswith("/hold"):
        hold = {**hold, "on": body["on"], "reason": body["reason"]}
        saved.write_text(json.dumps(hold))
        return Answer({"settings": {"hold": hold}, "next": None, "decision": None, "canWrite": False})
    ways_back = [item for item in body["switches"]
                 if item["wentBack"] and item["atUtc"] > (hold["offAtUtc"] or "")]
    reason = "hold" if hold["on"] or body["holdFile"] else "two-ways-back" if len(ways_back) > 1 else None
    decision = {"result": "wait" if reason else "may-start", "reason": reason, "earliestUtc": None, "facts": []}
    if options.get("answers"): decision |= options["answers"].pop(0)
    return Answer({"settings": {"hold": hold}, "next": {"commit": body["commit"]}, "decision": decision, "canWrite": False})
# "quick" lists the answers about missing quick changes in order: card keys, a status with its error code, or "down".
def quick_changes(path):
    asked = options.get("quick") or [[]]
    answer = asked.pop(0) if len(asked) > 1 else asked[0]
    if answer == "down": raise URLError("reset")
    if isinstance(answer, dict):
        body = json.dumps({"error": answer["error"]}).encode() if "error" in answer else b""
        if answer["status"] >= 400: raise HTTPError(path, answer["status"], "refused", {}, io.BytesIO(body))
        found = Answer(body)
        found.status = answer["status"]
        return found
    return Answer({"project": "Studio", "target": "master", "commit": path[-40:], "missing": answer})
def studio(path, body):
    if "/quick-changes/missing" in path: return quick_changes(path)
    if path.endswith("/studio-version/message-content"): return Answer(options.get("content", {}))
    if path.endswith("/studio-version/messages"): return Answer({"id": body["id"]})
    if path.startswith("/api/operations/studio-version"): return studio_version(path, body)
    if path == "/": return Answer(b'<link href="styles-ABCDEFGH.css"><script src="main-ABCDEFGH.js"></script><a href="/help">', "text/html")
    if path.endswith((".js", ".css")): return Answer(b"content", "text/html" if fails("asset") else "text/javascript")
    if path == "/api/system/version":
        found = json.loads((stub / "containers.json").read_text())["api"]["image"]
        return Answer({"commit": (stub / "images" / found.removeprefix("id-").replace(":", "_")).read_text().split()[1]})
    if path == "/api/tasks/grouped": return Answer({"ready": [], "progress": [{"id": "card", "projectName": "Studio"}], "gitStateStale": False})
    if path.startswith("/hubs/jobs/negotiate"): return Answer({"connectionToken": "a b"})
    if path.startswith("/hubs/jobs?id=a%20b"): return Answer(b"" if body else b":\\r\\n\\r\\ndata: {}\\x1e\\r\\n\\r\\n", "text/event-stream")
    if path == "/api/clients/":
        now = (datetime.now(timezone.utc) + timedelta(seconds=2)).strftime("%Y-%m-%dT%H:%M:%S.1234567Z")
        def proof(name, failed, detail): return {"projectName": name, "status": "failed" if failed else "ready", "checkedAt": now, "detail": detail}
        return Answer([{"id": "no-host"}, {"runnerProjectPreflights": [
            proof("Customer", version() in options.get("undelivered", ""), "fatal: could not read from remote"),
            proof("Remote", True, "Remote execution is not claimable: repositoryUrl is missing")]}])
    if path == "/api/tasks/":
        cards[body["id"]] = monotonic() + passed
        return Answer({"id": body["id"], "taskKey": "DT-" + str(len(cards))})
    if path.startswith("/api/tasks/deploy-check-") and "/move?" in path: return Answer({})
    if path.startswith("/api/tasks/"):
        name = path.split("/")[-1].split("?")[0]
        state = {"id": name, "state": "3-progress", "integration": None}
        if version() in options.get("unclaimed", ""): state["state"] = "2-ready"
        elif name in cards and monotonic() + passed - cards[name] > 60: state["integration"] = {"status": "integrated", "sha": "f" * 40}
        return Answer({"info": state})
    if "claim-decisions" in path: return Answer({"decisions": [{"kind": "rejected", "code": "schema", "reason": "refused by the fixture"}]})
    if "runtime-compatibility/readers" in path:
        return Answer({"catalogReadable": True, "readers": [
            {"role": "studio", "instance": "api", "revision": None, "resolved": not fails("unresolved reader")},
            *({"role": "runner", "instance": client + "/i", "revision": runs(client), "resolved": True} for client in clients)]})
    if path == "/api/operator/hosts":
        now, asleep = datetime.now(timezone.utc), named("asleep")
        return Answer({"observedAtUtc": stamp(now), "runners": [
            {"runnerId": client, "instanceId": "i", "lastSeenAt": stamp(now - timedelta(hours=client in asleep))} for client in clients]})
    client = re.match("/api/clients/([^/]+)/(drain-status|drain|resume)$", path)
    if client:
        name, drained = client[1], stub / "drained"
        closed = set(named("drained"))
        if client[2] != "drain-status":
            closed = closed | {name} if client[2] == "drain" else closed - {name}
            drained.write_text(" ".join(closed))
            with (stub / "admission").open("a") as log: log.write(json.dumps([client[2], name, runs(name), monotonic() + passed]) + "\\n")
        busy = json.loads((stub / "busy").read_text()).get(name) if (stub / "busy").exists() else None
        # [kind, card, end]: the attempt ends at this time of the fast clock.
        running = [{"kind": busy[0], "taskKey": busy[1]}] if busy and passed < busy[2] else []
        return Answer({"draining": name in closed, "drained": name in closed and not running, "running": running, "reportedActiveSlots": len(running)})
    return Answer({})
def named(name): return (stub / name).read_text().split() if (stub / name).exists() else []
def stamp(at): return at.strftime("%Y-%m-%dT%H:%M:%S.1234567Z")
review = json.loads(Path(sys.argv[-1]).read_text())["review"]["services"]
clients = ["runner", "runner-review", *(service["clientId"] for service in review.values())]
def runs(client):
    # What a host reports is what it really runs.
    if client.startswith("runner"): return (stub / "runner/current/COMMIT").read_text().strip()
    service = next(name for name, item in review.items() if item["clientId"] == client)
    state = json.loads((stub / "containers.json").read_text())
    found = state[service]["image"] if service in state else "api_old"
    return (stub / "images" / found.removeprefix("id-").replace(":", "_")).read_text().split()[1]
class Studio:
    def open(self, request, timeout):
        body = json.loads(request.data.rstrip(b"\\x1e")) if request.data else None
        if request.host == "hooks.example.invalid":
            if options.get("chat") == "down": raise HTTPError(request.full_url, 500, "broken", {}, io.BytesIO())
            assert not request.has_header("Authorization")
            with (stub / "chat").open("a") as log: log.write(json.dumps(body) + "\\n")
            return Answer(b"ok")
        with (stub / "api").open("a") as log: log.write(json.dumps([request.selector, body, monotonic() + passed]) + "\\n")
        down, gate = options.get("down"), "switch-window" in request.selector or "batch-gate" in request.selector
        if down is True or gate and (down == "gate" or options.get("lost") and options["lost"].pop(0)): raise URLError("reset")
        if fails(request.selector): raise HTTPError(request.full_url, 503, "broken", {}, io.BytesIO())
        if request.selector.endswith("integration-switch-window"):
            if "open" in body and options.get("old"): raise HTTPError(request.full_url, 400, "invalid", {}, io.BytesIO())
            (stub / "held").unlink(missing_ok=True) if "open" in body else (stub / "held").touch()
            return Answer({"gateBusy": bool(options.get("busy"))})
        if "batch-gate/state" in request.selector: return Answer({"pushWait": None, "batches": []})
        return studio(request.selector, body)
# A watch reads the containers hundreds of times. Run the stub in this process for all but a change.
scenario = options
stub_code, start = compile((stub / "bin/docker").read_text(), "docker", "exec"), subprocess.run
def run(argv, **options):
    if argv[0] == "ssh" and "review-host" in argv:
        # The review host runs in this process too. "asleep" lists its clients while it sleeps.
        if "client" in named("asleep"):
            if options.get("check"): raise subprocess.CalledProcessError(255, argv)
            return subprocess.CompletedProcess(argv, 255, "", "timed out")
        words = shlex.split(argv[-1])
        if words[0] == "env":
            os.environ.pop("REVIEW_IMAGE_REF", None)
            words = words[3:] if words[1] == "-u" else words[1:]
            if "=" in words[0]: os.environ["REVIEW_IMAGE_REF"] = words.pop(0).split("=", 1)[1]
        if words[0] == "true": return subprocess.CompletedProcess(argv, 0, "", "")
        if words[0] == "python3":
            if "image" in words[4:] and scenario.get("stop") == "save-image": os.kill(os.getpid(), 9)
            if "image" in words[4:] and scenario.get("lost_image"):
                scenario["lost_image"] -= 1
                if options.get("check"): raise subprocess.CalledProcessError(255, argv)
                return subprocess.CompletedProcess(argv, 255, "", "Connection reset")
            with (stub / "calls").open("a") as log: log.write("review file operation " + " ".join(words[4:]) + "\\n")
            return subprocess.CompletedProcess(argv, 0, "", "")
        argv = words
        if scenario.get("sleep_after") in words:
            # The command still ends well. Then the host sleeps.
            result = start(argv, **options)
            (stub / "asleep").write_text("client client-2 coding")
            return result
    if argv[0] != "docker" or "cp" in argv or "up" in argv and "--project-directory" not in argv: return start(argv, **options)
    output, caller, code, error = io.StringIO(), (sys.argv, os.getcwd()), 0, ""
    try:
        sys.argv = list(map(str, argv))
        os.chdir(options.get("cwd") or ".")
        with contextlib.redirect_stdout(output): exec(stub_code, {"__name__": "docker"})
    except SystemExit as stopped: code, error = 1, str(stopped)
    finally:
        sys.argv = caller[0]
        os.chdir(caller[1])
    if code and options.get("check"): raise subprocess.CalledProcessError(code, argv)
    return subprocess.CompletedProcess(argv, code, output.getvalue(), error)
subprocess.run = run
script["build_opener"] = lambda *_: Studio()
Installation.runtime_catalog = lambda *_: None
sys.argv = sys.argv[1:]
sys.exit(script["main"]())
"""


class SwitchFixture(HostFixture):
    """A real preparation, then the switch as its own process."""

    def setUp(self):
        super().setUp()
        code, self.prepared, stderr = self.prepare()
        self.assertEqual(code, 0, stderr)
        (self.root / "bin/docker").write_text(CONTAINER_STUB)
        (self.root / "run.py").write_text(SWITCH_RUNNER)
        for name in ("api", "web", "engine"):
            (self.root / f"images/{name}_old").write_text(f"id-{name}:old {LIVE}\n")
        (self.root / ".env").write_text("STUDIO_VERSION=old\n")
        (self.root / "home/.env").write_text("ENGINE_VERSION=old\n")
        self.containers = self.root / "containers.json"
        self.containers.write_text(json.dumps({
            "api": {"id": "c-api", "image": "id-api:old"}, "frontend": {"id": "c-web", "image": "id-web:old"},
            "orchestrator-engine": {"id": "c-engine", "image": "id-engine:old"}}))
        self.configure(watch={"testProject": "Deploy test"})
        self.environment = {**os.environ, "STUDIO_DEPLOY_TOKEN": "fixture"}
        (self.root / "calls").unlink()

    def configure(self, **values):
        self.config.write_text(json.dumps({**json.loads(self.config.read_text()), **values}))

    def start(self, *args, **options):
        return subprocess.Popen(
            [sys.executable, "-B", self.root / "run.py", self.script, *args, "--config", self.config],
            env={**self.environment, "OPTIONS": json.dumps(options)}, text=True,
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, start_new_session=True,
            # A test host started with nohup would pass its ignored hangup on.
            preexec_fn=lambda: signal.signal(signal.SIGHUP, signal.SIG_DFL))

    def finish(self, process):
        output, _ = process.communicate(timeout=60)
        self.output = output
        return process.returncode

    def switch(self, **options):
        return self.finish(self.start("--switch", self.prepared["id"], **options))

    def resume(self, **options):
        return self.finish(self.start("--resume", **options))

    def attempt(self):
        return max(self.journal.glob("deploy-*/phase.json"), key=lambda path: path.stat().st_mtime_ns).parent

    def phase(self):
        state = json.loads((self.attempt() / "phase.json").read_text())
        return state["phase"], state["cause"]

    def record(self):
        return json.loads((self.attempt() / "deploy-record.json").read_text())

    def images(self):
        return [entry["image"] for entry in json.loads(self.containers.read_text()).values()]

    def assert_version(self, expected):
        """All three containers and all settings belong to one version, and nothing blocks the next switch."""
        tag = f"v0.9.5-{self.commit[:9]}"
        self.assertEqual(self.images(), ["id-api:old", "id-web:old", "id-engine:old"] if expected == "old" else [
            f"id-api:{tag}", f"id-web:{tag}", f"id-engine:{self.commit[:9]}"], self.output)
        self.assertEqual((self.root / ".env").read_text(), f"STUDIO_VERSION={'old' if expected == 'old' else tag}\n")
        self.assertEqual("ENGINE_VERSION=old\n" == (self.root / "home/.env").read_text(), expected == "old")
        self.assertEqual((self.root / "compose.override.yaml").exists(), expected == "new")
        self.assertFalse((self.journal / "switch-pending").exists())
        self.assertFalse((self.root / "held").exists(), "admission is still closed")

    def requests(self):
        log = self.root / "api"
        return [json.loads(line) for line in log.read_text().splitlines()] if log.exists() else []

    def ups(self):
        return [call for call in self.calls() if " up " in call]


class SwitchTests(SwitchFixture):
    def test_switches_a_prepared_attempt(self):
        self.assertEqual(self.switch(), 0, self.output)
        self.assert_version("new")
        self.assertEqual(self.phase(), ("live", None))
        # Step 1 reports the missing mount, and the switch continues.
        self.assertEqual(self.output.splitlines()[1:3], [
            "01. Builds", "Quick interface changes are not possible: the folder web-live is not mounted"])
        record = self.record()
        self.assertEqual([step["name"] for step in record["steps"][:5]], [STEPS[index] for index in (0, 4, 5, 7, 8)])
        self.assertEqual({step["name"].split(":")[0] for step in record["steps"][5:]},
                         {"Before the switch", "After the switch", "Watch"})
        self.assertEqual((record["outcome"], record["fromCommit"], record["toCommit"]), ("succeeded", LIVE, self.commit))
        # A second switch needs a preparation against the version that is live now.
        self.assertEqual(self.switch(), 1)
        self.assertIn("prepare the commit again", self.output)

    def test_hosts_wait_for_the_server(self):
        self.assertEqual(self.finish(self.start("--hosts", "--commit", self.commit, "--prepared", self.prepared["id"])), 1)
        self.assertIn("is not live", self.output)

    def test_unhealthy_version_goes_back(self):
        (self.root / "unhealthy").write_text(f"id-engine:{self.commit[:9]}")
        self.assertEqual(self.switch(speed=10), 1)
        self.assertEqual(self.phase(), ("went-back", None))
        self.assert_version("old")
        self.assertEqual(self.record()["outcome"], "rolled-back")

    def test_changed_image_stops_before_admission_closes(self):
        (self.root / "images" / f"web_v0.9.5-{self.commit[:9]}").write_text(f"other {self.commit}\n")
        self.assertEqual(self.switch(), 1)
        self.assertIn("the builds changed after", self.output)
        self.assert_untouched()

    def assert_untouched(self):
        self.assertEqual(self.ups(), [])
        self.assertFalse(any("switch-window" in path for path, *_ in self.requests()))
        self.assert_version("old")

    def test_way_back_is_reserved_before_admission_closes(self):
        self.assertEqual(self.switch(free=4 * 10**9), 1)
        self.assertIn("no way back", self.output)
        (self.root / "images/engine_old").write_text(f"other {LIVE}\n")
        self.assertEqual(self.switch(), 1)
        self.assertIn("not the running image of orchestrator-engine", self.output)
        self.assert_untouched()

    def test_one_failed_read_does_not_end_the_wait(self):
        for lost in ([True], [False, True]):
            with self.subTest(lost=lost):
                self.assertEqual(self.switch(lost=lost, stop="switching"), -signal.SIGKILL, self.output)
                self.assertIn("did not answer, trying again", self.output)
                self.assertEqual(self.resume(), 0, self.output)
                self.assert_version("old")

    def test_three_minutes_without_an_answer_end_before_the_switch(self):
        self.assertEqual(self.switch(down="gate"), 1)
        self.assertIn("did not answer for 3 minutes", self.output)
        self.assertEqual((self.phase(), self.ups()), (("prepared", None), []))
        self.assert_version("old")
        times = [at for path, body, at in self.requests() if body and "untilUtc" in body]
        self.assertAlmostEqual(times[-1] - times[0], 180, delta=5)
        self.assertEqual(self.record()["outcome"], "stopped-before-switch")

    def test_no_quiet_moment_opens_admission_after_45_minutes(self):
        self.assertEqual(self.switch(busy=True), 1)
        self.assertIn("no switch window", self.output)
        requests = [(body, at) for path, body, at in self.requests() if "switch-window" in path]
        self.assertEqual(requests[-1][0], {"open": True})
        self.assertAlmostEqual(requests[-2][1] - requests[0][1], 2700, delta=25)
        self.assertEqual((self.phase(), self.ups()), (("prepared", None), []))
        self.assert_version("old")

    def test_live_version_without_the_open_request_does_not_stop_the_attempt(self):
        self.assertEqual(self.switch(old=True), 0, self.output)
        self.assertIn("opens by itself within 15 minutes", self.output)
        (self.root / "held").unlink()
        self.assert_version("new")

    def test_signals_end_the_attempt_with_a_way_back(self):
        # SIGHUP is a lost terminal.
        for signum in (signal.SIGHUP, signal.SIGTERM):
            for phase in ("closing", "switching"):
                with self.subTest(signum=signum, phase=phase):
                    self.assertEqual(self.switch(stop=phase, signal=signum), 1, self.output)
                    self.assertIn(f"signal {signum}", self.record()["note"])
                    self.assertEqual(self.phase(), ("prepared", None))
                    self.assert_version("old")

    def test_second_start_is_refused_by_the_lock(self):
        (self.root / "hold").touch()
        first = self.start("--switch", self.prepared["id"], lost=[True])
        self.addCleanup(first.kill)
        deadline = time.time() + 30
        while not (self.journal / "switch-pending").exists() and time.time() < deadline:
            threading.Event().wait(0.02)
        for args in (("--switch", self.prepared["id"]), ("--resume",)):
            self.assertEqual(self.finish(self.start(*args)), 1)
            self.assertIn("another deploy, preparation or quick change is running", self.output)
        self.assertEqual(len(list(self.journal.glob("deploy-*"))), 1)
        (self.root / "hold").unlink()
        self.assertEqual(self.finish(first), 0, self.output)
        self.assert_version("new")


class QuickChangeTests(SwitchFixture):
    """A version without a quick change that is live does not replace the running one."""

    def questions(self):
        return [path for path, *_ in self.requests() if "/quick-changes/missing" in path]

    def record(self):
        # A stop in step 1 comes before the first phase.
        return json.loads(max(self.journal.glob("deploy-*/deploy-record.json"),
                              key=lambda path: path.stat().st_mtime_ns).read_text())

    def assert_not_switched(self, message):
        self.assertIn(message, self.output)
        self.assertEqual(self.ups(), [])
        self.assert_version("old")
        self.assertEqual(self.record()["outcome"], "stopped-before-switch")

    def assert_stopped_in_step_1(self, message):
        self.assert_not_switched(message)
        self.assertEqual([step["name"] for step in self.record()["steps"]], [STEPS[0]])
        self.assertFalse(any("switch-window" in path for path, *_ in self.requests()))

    def test_nothing_missing_is_asked_twice_and_switches(self):
        self.assertEqual(self.switch(), 0, self.output)
        self.assert_version("new")
        self.assertEqual(self.questions(), [
            f"/api/projects/Studio/deploy/quick-changes/missing?target=master&commit={self.commit}"] * 2)

    def test_missing_change_stops_in_step_1(self):
        self.assertEqual(self.switch(quick=[["AGT-1", "AGT-2"]]), 1)
        self.assert_stopped_in_step_1(f"live in Master are missing in {self.commit}: AGT-1, AGT-2.")

    def test_change_that_appears_before_the_switch_stops_before_the_first_container(self):
        self.assertEqual(self.switch(quick=[[], ["AGT-3"]]), 1)
        self.assert_not_switched(f"live in Master are missing in {self.commit}: AGT-3.")
        step, = [step for step in self.record()["steps"] if step["name"] == STEPS[8]]
        self.assertEqual(step["outcome"], "failed")
        self.assertEqual(self.phase(), ("prepared", None))

    def test_no_answer_stops(self):
        self.assertEqual(self.switch(quick=["down"]), 1)
        self.assert_stopped_in_step_1("did not answer for 2 minutes")
        self.assertEqual(self.switch(quick=[[], "down"]), 1)
        self.assert_not_switched("did not answer for 2 minutes")

    def test_asks_again_while_studio_compares(self):
        self.assertEqual(self.switch(quick=[{"status": 503, "error": "Ask again."}, ["AGT-1"]]), 1)
        self.assert_stopped_in_step_1(f"live in Master are missing in {self.commit}: AGT-1.")
        self.assertEqual(len(self.questions()), 2)

    def test_refusal_stops(self):
        for answer in ({"status": 404, "error": "Unknown project 'Studio'"}, {"status": 409, "error": "unreadable"},
                       {"status": 403, "error": "permission-denied"}, {"status": 401}, {"status": 200, "error": "other"}):
            with self.subTest(answer=answer):
                self.assertEqual(self.switch(quick=[answer]), 1)
                self.assert_stopped_in_step_1("Studio did not say which quick changes are missing")

    def test_server_without_the_route_counts_as_nothing_missing(self):
        for answer in ({"status": 404, "error": "route-not-mapped"}, {"status": 204},
                       {"status": 403, "error": "permission-undeclared"}):
            with self.subTest(answer=answer):
                # Past step 1 the missing space for the way back stops the attempt.
                self.assertEqual(self.switch(quick=[answer], free=4 * 10**9), 1)
                self.assert_not_switched("no way back")
        self.assertEqual(self.switch(quick=[{"status": 404}]), 0, self.output)
        self.assert_version("new")

    def test_earlier_version_is_never_refused(self):
        self.git("-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-q", "--allow-empty", "-m", "newer")
        live = self.git("rev-parse", "HEAD")
        for name in ("api", "web", "engine"):
            (self.root / f"images/{name}_old").write_text(f"id-{name}:old {live}\n")
        (self.root / "runner/live-release/COMMIT").write_text(live + "\n")
        path = self.journal / self.prepared["id"] / "prepared.json"
        path.write_text(json.dumps({**json.loads(path.read_text()), "liveCommit": live}))
        self.assertEqual(self.switch(quick=[["AGT-1"]]), 0, self.output)
        self.assert_version("new")
        self.assertEqual(self.questions(), [])


# The root helper, systemd and ps of the agent host on the Studio server.
FLEET_STUBS = {
    "sudo": """#!/bin/sh
echo "sudo $*" >> "$STUB/calls"
case "$3" in
    --closed-host) release=$(cat "$4/release-id"); cp -R "$4" "$STUB/runner/$release" ;;
    activate) release=$4 ;;
    *) exit 0 ;;
esac
[ -d "$STUB/runner/$release" ] || exit 1
ln -sfn "$release" "$STUB/runner/current"
echo start >> "$STUB/starts"
if [ "$3" = --closed-host ] && [ -e "$STUB/stuck-unit" ]; then
    echo "post-restart failure: stop-timed-out:agent-runner.service" >&2; exit 1
fi
""",
    "systemctl": """#!/bin/sh
[ ! -e "$STUB/loop-unit" ] || [ "$(readlink "$STUB/runner/current")" = live-release ] || echo loop >> "$STUB/restarts"
echo ActiveState=active
echo "InvocationID=$(cat "$STUB/starts" "$STUB/restarts" 2>/dev/null | wc -l)"
echo "NRestarts=$(cat "$STUB/restarts" 2>/dev/null | wc -l)"
""",
    "ps": """#!/bin/sh
echo "    7   90000 agent-runner.service /opt/agent-host/agent-host --role coding"
cat "$STUB/ps-rows" 2>/dev/null || true
""",
}


class HostsTests(SwitchFixture):
    """The server is switched, then its hosts follow: the agent host here, two review containers and coding."""

    def setUp(self):
        super().setUp()
        for name, body in FLEET_STUBS.items():
            (self.root / "bin" / name).write_text(body)
            (self.root / "bin" / name).chmod(0o755)
        (self.root / "images/review_old").write_text(f"id-review:old {LIVE}\n")
        services = ("coding", "review", "review-2")
        self.containers.write_text(json.dumps({**json.loads(self.containers.read_text()), **{
            name: {"id": f"c-{name}", "image": "id-review:old", "restarts": 0} for name in services}}))
        config = json.loads(self.config.read_text())
        # Coding stands first here, and is still the last to be updated.
        config["review"]["services"] = {
            name: {"role": name.split("-")[0], "clientId": name.replace("review", "client"), "workRoot": "/work"}
            for name in services}
        self.configure(**config)
        self.studio = os.uname().nodename
        self.review, self.second, self.coding = (f"review-host {name}" for name in ("review", "review-2", "coding"))

    def follow(self, **options):
        """As the timer does it."""
        return self.finish(self.start("--hosts", **options))

    def switched(self):
        self.assertEqual(self.switch(), 0, self.output)
        self.assertEqual(self.phase(), ("live", None))

    def hosts(self, field="state"):
        found = json.loads((self.journal / "hosts.json").read_text())["hosts"]
        return {name: entry.get(field) for name, entry in found.items()}

    def hosts_record(self):
        paths = self.journal.glob("hosts-*/deploy-record.json")
        return json.loads(max(paths, key=lambda path: path.stat().st_mtime_ns).read_text())

    def host_step(self, host):
        step, = [step for step in self.hosts_record()["steps"] if step["name"] == f"Host {host}"]
        return step

    def admission(self):
        """[drain or resume, client, the version it really runs, time]"""
        log = self.root / "admission"
        return [json.loads(line) for line in log.read_text().splitlines()] if log.exists() else []

    def closed(self):
        log = self.root / "drained"
        return set(log.read_text().split()) if log.exists() else set()

    def busy(self, client, until, kind="coding", card="AGT-1"):
        (self.root / "busy").write_text(json.dumps({client: [kind, card, until]}))

    def tearDown(self):
        # The rule of every scenario: no host takes work with a version other than the live or the last one.
        for action, client, commit, _ in self.admission():
            if action == "resume":
                self.assertIn(commit, (LIVE, self.commit), client)

    def assert_server_live(self):
        self.assertEqual((self.phase(), self.record()["outcome"]), (("live", None), "succeeded"))
        self.assertEqual(self.images()[0], f"id-api:v0.9.5-{self.commit[:9]}")
        self.assertFalse((self.journal / "switch-pending").exists())

    def test_idle_hosts_follow_one_after_the_other(self):
        self.switched()
        self.assertEqual(self.follow(), 0, self.output)
        log = self.admission()
        self.assertEqual([entry[:2] for entry in log], [
            ["drain", "runner"], ["drain", "runner-review"], ["drain", "runner"], ["drain", "runner-review"],
            ["resume", "runner"], ["resume", "runner-review"],
            *([action, client] for client in ("client", "client-2", "coding") for action in ("drain", "drain", "resume"))])
        self.assertEqual({entry[2] for entry in log if entry[0] == "resume"}, {self.commit})
        for client in ("runner", "client", "client-2", "coding"):
            closed, opened = (next(entry[3] for entry in log if entry[:2] == [action, client]) for action in ("drain", "resume"))
            self.assertGreaterEqual(opened - closed, 900)
        self.assertEqual(set(self.hosts().values()), {"done"})
        record = self.hosts_record()
        self.assertEqual((record["outcome"], record["toCommit"]), ("succeeded", self.commit))
        self.assertEqual([step["name"] for step in record["steps"]], [
            *(STEPS[index] for index in (0, 9, 10, 11, 12)),
            *(f"Host {name}" for name in (self.studio, self.review, self.second, self.coding))])
        self.assertTrue(any(call.startswith("review file operation image") for call in self.calls()))
        self.assert_server_live()
        # The next look of the timer finds nothing to do and leaves no attempt behind.
        attempts = len(list(self.journal.glob("hosts-*/")))
        self.assertEqual(self.follow(), 0, self.output)
        self.assertIn("No host to update", self.output)
        self.assertEqual(len(list(self.journal.glob("hosts-*/"))), attempts)

    def test_busy_host_stays_closed_after_seven_hours(self):
        self.switched()
        self.busy("client", 10**9, kind="review", card="AGT-7")
        (self.root / "top-review").write_text(
            "8 60 bash\n42 10900 /usr/bin/node /opt/worker.js --detached-review-worker --key hidden\n")
        self.assertEqual(self.follow(host_poll=600), 0, self.output)
        # The others did not wait for it until the end.
        self.assertEqual(self.hosts(), {self.studio: "done", self.review: "late", self.second: "done", self.coding: "done"})
        self.assertEqual(self.closed(), {"client"})
        step = self.host_step(self.review)
        self.assertEqual(step["outcome"], "failed")
        for text in (self.review, "review of AGT-7", "process node --detached-review-worker (pid 42, running 3 h)",
                     "stays closed after 7 h"):
            self.assertIn(text, step["note"])
        self.assertNotIn("hidden", json.dumps(self.hosts_record()))
        self.assertIn(step["note"], self.hosts_record()["note"])
        first = next(entry[3] for entry in self.admission())
        last = max(at for path, _, at in self.requests() if path.endswith("/client/drain-status"))
        self.assertAlmostEqual(last - first, 7 * 3600, delta=700)
        # The deployment history keeps the version as live although one host is late.
        self.assertEqual(self.hosts_record()["outcome"], "succeeded")
        self.assert_server_live()
        self.assertEqual(json.loads(self.containers.read_text())["review"]["image"], "id-review:old")
        # While it is busy nothing starts. Once it is idle, the next look updates it.
        self.assertEqual(self.follow(), 0, self.output)
        self.assertIn("No host to update", self.output)
        (self.root / "busy").unlink()
        self.assertEqual(self.follow(), 0, self.output)
        self.assertIn("No host to update", self.output, "its worker process still runs")
        (self.root / "top-review").unlink()
        self.assertEqual(self.follow(), 0, self.output)
        self.assertEqual((self.hosts()[self.review], self.closed()), ("done", set()))

    def test_forgotten_process_on_the_studio_host_is_named(self):
        self.switched()
        (self.root / "ps-rows").write_text("   81  10800 session-4.scope /opt/agent-host/current/agent-host --detached-worker run\n")
        self.assertEqual(self.follow(host_poll=600), 0, self.output)
        self.assertIn("process agent-host --detached-worker (pid 81, running 3 h)", self.host_step(self.studio)["note"])
        self.assertEqual(self.hosts(), {self.studio: "late", self.review: "done", self.second: "done", self.coding: "done"})
        self.assertEqual(self.closed(), {"runner", "runner-review"})

    def test_host_that_finishes_its_work_is_updated_after_it(self):
        self.switched()
        self.busy("runner", 3000)
        self.assertEqual(self.follow(), 0, self.output)
        self.assertEqual(set(self.hosts().values()), {"done"})
        waited, installed = (self.output.index(text) for text in ("finishes its work: coding of AGT-1", "runs the new version"))
        self.assertLess(waited, installed)
        times = {action: at for action, client, _, at in reversed(self.admission()) if client == "runner"}
        self.assertGreaterEqual(times["resume"] - times["drain"], 3000 + 900)

    def test_sleeping_host_is_updated_before_it_takes_work(self):
        self.switched()
        (self.root / "asleep").write_text("client client-2 coding")
        self.assertEqual(self.follow(), 0, self.output)
        self.assertEqual(self.hosts(), {self.studio: "done", self.review: "asleep", self.second: "asleep", self.coding: "asleep"})
        self.assertEqual(self.closed(), {"client", "client-2", "coding"})
        self.assertEqual({self.host_step(name)["outcome"] for name in (self.review, self.second, self.coding)}, {"skipped"})
        self.assertIn("does not answer", self.host_step(self.review)["note"])
        self.assertEqual(self.hosts_record()["outcome"], "succeeded")
        self.assert_server_live()
        self.assertEqual(self.follow(), 0, self.output)
        self.assertIn("No host to update", self.output)
        self.assertEqual(self.closed(), {"client", "client-2", "coding"})
        (self.root / "asleep").unlink()
        self.assertEqual(self.follow(), 0, self.output)
        self.assertEqual((set(self.hosts().values()), self.closed()), ({"done"}, set()))
        for client in ("client", "client-2", "coding"):
            self.assertEqual([entry[2] for entry in self.admission() if entry[:2] == ["resume", client]], [self.commit])

    def test_host_that_sleeps_with_a_stopped_container_is_updated_when_it_is_back(self):
        self.switched()
        self.assertEqual(self.follow(sleep_after="stop"), 0, self.output)
        self.assertEqual(json.loads(self.containers.read_text())["review"]["status"], "exited")
        self.assertEqual((self.hosts()[self.review], self.closed()), ("asleep", {"client", "client-2", "coding"}))
        (self.root / "asleep").unlink()
        self.assertEqual(self.follow(), 0, self.output)
        self.assertEqual((set(self.hosts().values()), self.closed()), ({"done"}, set()))

    def test_stop_signal_after_a_lost_installation_ends_the_wait_for_a_busy_host(self):
        self.switched()
        self.busy("runner", 10**9)
        self.assertEqual(self.follow(sleep_after="stop", stop_at=12000, signal=signal.SIGTERM, host_poll=600), 1, self.output)
        self.assertIn("deploy interrupted by signal 15", self.output)
        self.assertEqual(self.hosts_record()["outcome"], "stopped-before-switch")

    def test_restart_loop_puts_the_last_release_back_and_stops_the_rollout(self):
        self.switched()
        (self.root / "loop").write_text("review")
        self.assertEqual(self.follow(), 1, self.output)
        self.assertEqual(self.hosts(), {self.studio: "done", self.review: "failed"})
        self.assertRegex(self.host_step(self.review)["note"], r"restarted \d+ times after its update\. Its last release runs again")
        state = json.loads(self.containers.read_text())
        self.assertEqual([state[name]["image"] for name in ("review", "review-2", "coding")], ["id-review:old"] * 3)
        self.assertEqual([entry[2] for entry in self.admission() if entry[:2] == ["resume", "client"]], [LIVE])
        self.assertFalse(any(entry[1] in ("client-2", "coding") for entry in self.admission()))
        self.assertEqual(self.closed(), set())
        self.assertEqual(self.hosts_record()["outcome"], "partial")
        self.assert_server_live()
        # The timer does not try again. An operator can.
        self.assertEqual(self.follow(), 0, self.output)
        self.assertIn("The hosts do not follow", self.output)
        (self.root / "loop").unlink()
        self.assertEqual(self.finish(self.start("--hosts", "--commit", self.commit, "--prepared", self.prepared["id"])),
                         0, self.output)
        self.assertEqual(set(self.hosts().values()), {"done"})

    def test_restart_loop_of_the_agent_host_here(self):
        self.switched()
        (self.root / "loop-unit").touch()
        self.assertEqual(self.follow(), 1, self.output)
        self.assertEqual(os.readlink(self.root / "runner/current"), "live-release")
        self.assertEqual((self.hosts(), self.closed()), ({self.studio: "failed"}, set()))
        self.assertIn("The other hosts do not follow this version", self.hosts_record()["note"])
        self.assert_server_live()

    def test_failed_stop_within_90_seconds(self):
        for stub, host, clients in (("stuck-unit", self.studio, ("runner", "runner-review")), ("stuck", self.review, ("client",))):
            with self.subTest(host=host):
                self.setUp()
                self.switched()
                (self.root / stub).write_text("review")
                self.assertEqual(self.follow(), 1, self.output)
                note = self.host_step(host)["note"]
                self.assertRegex(note, r"stop-timed-out:agent-runner\.service|did not stop within 90 s and was killed")
                self.assertIn("Its last release runs again", note)
                self.assertEqual((self.hosts()[host], self.closed()), ("failed", set()))
                self.assertEqual([entry[2] for entry in self.admission() if entry[0] == "resume" and entry[1] in clients],
                                 [LIVE] * len(clients))
                self.assert_server_live()
        self.assertTrue(any("stop -t 90 review" in call for call in self.calls()))

    def test_no_switch_while_a_working_host_would_be_two_versions_behind(self):
        (self.root / "images/review_old").write_text(f"id-review:old {PREVIOUS}\n")
        self.assertEqual(self.switch(), 1)
        self.assertIn(f"{self.review} (client) works with {PREVIOUS[:18]} and would be two versions behind", self.output)
        self.assertEqual((self.ups(), self.images()[0]), ([], "id-api:old"))
        self.assertFalse(any("switch-window" in path for path, *_ in self.requests()))

    def test_outdated_host_that_sleeps_is_closed_by_the_switch(self):
        (self.root / "images/review_old").write_text(f"id-review:old {PREVIOUS}\n")
        (self.root / "asleep").write_text("client client-2 coding")
        self.switched()
        self.assertEqual(self.closed(), {"client", "client-2", "coding"})
        self.assertEqual(self.hosts(), dict.fromkeys((self.review, self.second, self.coding), "asleep"))
        # Its last release is two versions old. After a failed update it must not take work with it.
        (self.root / "asleep").unlink()
        (self.root / "loop").write_text("review")
        self.assertEqual(self.follow(), 1, self.output)
        self.assertIn("but the host stays closed", self.host_step(self.review)["note"])
        self.assertEqual(self.closed(), {"client", "client-2", "coding"})

    def test_refusal_of_studio_after_the_checks_closes_no_host(self):
        (self.root / "images/review_old").write_text(f"id-review:old {PREVIOUS}\n")
        (self.root / "asleep").write_text("client client-2 coding")
        self.assertEqual(self.switch(answers=[{}, {"result": "wait", "reason": "hold"}]), 1)
        self.assertIn("does not allow a switch now: hold", self.output)
        self.assertEqual((self.admission(), self.closed(), self.ups()), ([], set(), []))
        self.assertFalse((self.journal / "hosts.json").exists() or (self.journal / "switch-pending").exists())

    def test_interrupted_update_goes_on(self):
        for signum, code in ((signal.SIGKILL, -signal.SIGKILL), (signal.SIGTERM, 1)):
            with self.subTest(signum=signum):
                self.setUp()
                self.switched()
                self.assertEqual(self.follow(stop_at=400, signal=signum), code, self.output)
                self.assertEqual(self.closed(), {"runner", "runner-review"})
                if signum == signal.SIGTERM:
                    self.assertEqual(self.hosts_record()["outcome"], "stopped-before-switch")
                started = json.loads((self.journal / "hosts.json").read_text())["startedAtUtc"]
                self.assertEqual(self.follow(), 0, self.output)
                self.assertEqual((set(self.hosts().values()), self.closed()), ({"done"}, set()))
                self.assertEqual(json.loads((self.journal / "hosts.json").read_text())["startedAtUtc"], started)
                self.assertEqual(sum("--closed-host" in call for call in self.calls()), 1)

    def test_hosts_wait_for_a_hold_and_for_an_unfinished_switch(self):
        self.switched()
        for marker, text in (("hold", "the hold is set"), ("switch-pending", "a server switch is not finished")):
            (self.journal / marker).write_text(str(self.attempt()))
            self.assertEqual(self.follow(), 0, self.output)
            self.assertIn(text, self.output)
            (self.journal / marker).unlink()
        self.assertEqual(self.admission(), [])

    def saved_images(self):
        return [call for call in self.calls() if call.startswith("review file operation image")]

    def test_interrupted_save_of_the_review_image_is_repeated(self):
        self.switched()
        self.assertEqual(self.follow(stop="save-image"), -signal.SIGKILL, self.output)
        # Every host is done already, and still something is left to do.
        self.assertEqual((set(self.hosts().values()), self.saved_images()), ({"done"}, []))
        attempts = len(list(self.journal.glob("hosts-*/")))
        (self.root / "asleep").write_text("client client-2 coding")
        self.assertEqual(self.follow(), 0, self.output)
        self.assertIn("The review image is not saved yet", self.output)
        self.assertEqual(len(list(self.journal.glob("hosts-*/"))), attempts)
        (self.root / "asleep").unlink()
        self.assertEqual(self.follow(), 0, self.output)
        self.assertEqual(len(self.saved_images()), 1)
        self.assertIn(f"review:v0.9.5-{self.commit[:9]}", self.saved_images()[0])
        self.assertEqual(self.follow(), 0, self.output)
        self.assertIn("No host to update", self.output)
        self.assertEqual(len(self.saved_images()), 1)

    def test_lost_connection_while_the_review_image_is_saved(self):
        self.switched()
        self.assertEqual(self.follow(lost_image=1), 0, self.output)
        self.assertEqual((self.hosts_record()["outcome"], len(self.saved_images())), ("succeeded", 1))

    def test_studio_without_an_answer_does_not_fail_the_version(self):
        self.switched()
        self.assertEqual(self.follow(fail=[["/api/operator/hosts", "new", 0, 999]]), 1, self.output)
        self.assertIn("did not answer for 10 minutes", self.output)
        self.assertEqual(self.hosts_record()["outcome"], "stopped-before-switch")
        self.assertEqual(self.closed(), {"runner", "runner-review"})
        self.assertEqual(self.follow(), 0, self.output)
        self.assertEqual((set(self.hosts().values()), self.closed()), ({"done"}, set()))

    def test_hold_during_the_update_pauses_it(self):
        self.switched()
        self.busy("runner", 10**9)
        process = self.start("--hosts", speed=0.001)
        self.addCleanup(process.kill)
        deadline = time.time() + 30
        while "runner" not in self.closed() and time.time() < deadline:
            threading.Event().wait(0.02)
        (self.journal / "hold").touch()
        self.assertEqual(self.finish(process), 1)
        self.assertIn("the hold is set", self.output)
        self.assertEqual(self.hosts_record()["outcome"], "stopped-before-switch")
        # The host that nothing changed on works again.
        self.assertEqual((self.hosts()[self.studio], self.closed()), ("open", set()))
        (self.journal / "hold").unlink()
        (self.root / "busy").unlink()
        self.assertEqual(self.follow(), 0, self.output)
        self.assertEqual(set(self.hosts().values()), {"done"})

    def test_host_closed_by_an_operator_is_left_alone(self):
        self.switched()
        (self.root / "drained").write_text("client-2")
        self.assertEqual(self.follow(), 0, self.output)
        self.assertEqual(self.hosts()[self.second], "foreign")
        self.assertIn("closed by another hand", self.host_step(self.second)["note"])
        self.assertEqual(self.closed(), {"client-2"})
        self.assertFalse(any(entry[1] == "client-2" for entry in self.admission()))

    def test_full_chain_goes_on_with_the_hosts(self):
        self.assertEqual(self.finish(self.start("--commit", self.commit, "--prepared", self.prepared["id"])), 0, self.output)
        self.assertEqual(set(self.hosts().values()), {"done"})
        self.assertEqual([step["name"] for step in self.record()["steps"][:9]], list(STEPS[:9]))
        self.assert_server_live()

    def test_configuration_must_name_the_clients_and_the_roles(self):
        config = json.loads(self.config.read_text())
        for change, text in ((lambda c: c["studio"].pop("runnerClients"), "set studio.runnerClients"),
                             (lambda c: c["review"]["services"]["coding"].pop("role"), "set role to review or coding"),
                             (lambda c: c["review"]["services"]["coding"].update(clientId="runner"), "its own registered")):
            changed = json.loads(json.dumps(config))
            change(changed)
            self.config.write_text(json.dumps(changed))
            self.assertEqual(self.switch(), 1)
            self.assertIn(text, self.output)


class StudioQuestionTests(SwitchFixture):
    """The switch unit asks Studio before it closes admission."""

    def questions(self):
        return [body for path, body, *_ in self.requests() if path.endswith("/studio-version/question")]

    def assert_not_started(self, message):
        self.assertIn(message, self.output)
        # The first question comes before the first Docker call.
        self.assertFalse((self.root / "calls").exists() and self.ups())
        self.assertFalse(any("switch-window" in path for path, *_ in self.requests()))
        self.assert_version("old")

    def test_asks_with_the_facts_of_the_preparation_before_admission_closes(self):
        self.assertEqual(self.switch(), 0, self.output)
        paths = [path for path, *_ in self.requests()]
        asked = [index for index, path in enumerate(paths) if path.endswith("/studio-version/question")]
        self.assertEqual(len(asked), 2)
        self.assertLess(asked[1], next(index for index, path in enumerate(paths) if "switch-window" in path))
        self.assertEqual(self.questions()[1], {
            "commit": self.commit, "liveCommit": LIVE, "version": "0.9.5", "attempt": self.prepared["id"], "holdFile": False,
            "ownerFacts": self.prepared["ownerFacts"], "switches": []})

    def test_hold_in_studio_ends_without_closing_admission(self):
        (self.root / "studio-version.json").write_text(json.dumps({"on": True, "offAtUtc": None}))
        self.assertEqual(self.switch(), 1)
        self.assert_not_started("does not allow a switch now: hold")
        # Nothing began, so the history gets no record. A preparation is still possible.
        self.assertEqual(list(self.journal.glob("deploy-*")), [])

    def test_hold_during_the_checks_ends_without_closing_admission(self):
        self.assertEqual(self.switch(answers=[{}, {"result": "wait", "reason": "hold"}]), 1)
        self.assert_not_started("does not allow a switch now: hold")

    def test_hold_during_the_switch_does_not_stop_it(self):
        self.assertEqual(self.switch(answers=[{}, {}, {"result": "wait", "reason": "hold"}]), 0, self.output)
        self.assertEqual(len(self.questions()), 2)
        self.assert_version("new")

    def test_other_answers_do_not_start(self):
        fact = {"rule": "stored-data", "subject": "TaskServerStore", "old": 48, "new": 49}
        for answer, message in (
                ({"result": "needs-owner", "facts": [fact]},
                 "waits for the Owner. Owner facts: stored-data (TaskServerStore): 48 -> 49"),
                ({"result": "wait", "reason": "refused"}, "does not allow a switch now: refused"),
                ({"result": "wait", "reason": "quiet-time", "earliestUtc": "2026-12-29T06:00:00+00:00"},
                 "quiet-time, at the earliest at 2026-12-29T06:00:00+00:00")):
            with self.subTest(message=message):
                self.assertEqual(self.switch(answers=[answer]), 1)
                self.assert_not_started(message)

    def test_no_answer_does_not_start(self):
        self.assertEqual(self.switch(fail=[["studio-version", "old", 0, 999]]), 1)
        self.assert_not_started("did not answer for 2 minutes")

    def test_preparation_without_owner_facts_does_not_start(self):
        path = self.journal / self.prepared["id"] / "prepared.json"
        path.write_text(json.dumps({**self.prepared, "ownerFacts": None}))
        self.assertEqual(self.switch(), 1)
        self.assert_not_started("has no Owner facts; prepare the commit again")

    def test_two_ways_back_set_the_hold_until_the_owner_turns_it_off(self):
        unhealthy, hold = self.root / "unhealthy", self.journal / "hold"
        unhealthy.write_text(f"id-engine:{self.commit[:9]}")
        for _ in range(2):
            self.assertEqual(self.switch(speed=10), 1)
            self.assertEqual(self.phase(), ("went-back", None), self.output)
        unhealthy.unlink()
        (self.root / "api").unlink()
        # Studio does not store the hold at first. The file holds alone, and the next start tries again.
        self.assertEqual(self.switch(fail=[["studio-version/hold", "old", 0, 999]]), 1)
        self.assertIn("Studio did not store the hold", self.output)
        self.assertEqual(json.loads(hold.read_text())["reason"], "two-ways-back")
        self.assertFalse((self.root / "studio-version.json").exists())
        for _ in range(2):
            self.assertEqual(self.switch(), 1)
            self.assertIn("the hold is set after two ways back within 24 h", self.output)
        stored = json.loads((self.root / "studio-version.json").read_text())
        self.assertEqual((stored["on"], stored["reason"]), (True, "two ways back within 24 h"))
        self.assertEqual(sum(path.endswith("/hold") for path, *_ in self.requests() if "studio-version" in path) > 1, True)
        self.assertFalse(any("switch-window" in path for path, *_ in self.requests()))
        off = time.strftime("%Y-%m-%dT%H:%M:%S.1234567+00:00", time.gmtime(time.time() + 2))
        (self.root / "studio-version.json").write_text(json.dumps({"on": False, "offAtUtc": off}))
        self.assertEqual(self.switch(), 0, self.output)
        self.assertFalse(hold.exists())
        self.assert_version("new")

    def test_file_of_an_operator_is_not_removed(self):
        hold = self.journal / "hold"
        hold.touch()
        (self.root / "studio-version.json").write_text(json.dumps({"on": False, "offAtUtc": "2999-01-01T00:00:00+00:00"}))
        self.assertEqual(self.switch(), 1)
        self.assert_not_started("Find the cause, then remove this file")
        self.assertEqual(hold.read_bytes(), b"")
        self.assertIs(self.questions()[0]["holdFile"], True)
        self.assertFalse(any(path.endswith("studio-version/hold") for path, *_ in self.requests()))

    def test_switches_of_the_journal(self):
        script = runpy.run_path(str(self.script))
        step = {"name": "Server switch", "startedAtUtc": "s", "outcome": "succeeded"}
        record = {"id": "a", "fromCommit": LIVE, "toCommit": self.commit, "outcome": "partial", "endedAtUtc": "e", "steps": [step]}
        for changes, expected in (
                ({}, {"id": "a", "atUtc": "s", "wentBack": False}),
                ({"outcome": "rolled-back", "steps": [{**step, "outcome": "failed"}]}, {"id": "a", "atUtc": "e", "wentBack": True}),
                ({"outcome": "stopped-before-switch", "steps": []}, None),
                # The hosts follow the live version.
                ({"fromCommit": self.commit, "outcome": "succeeded"}, None)):
            with self.subTest(changes=changes):
                self.assertEqual(script["switch_of"]({**record, **changes}), expected)


class MessageTests(SwitchFixture):
    """One message for each version, way back and wait, in Studio and in the configured chat."""

    CONTENT = {"timeZone": "UTC", "summary": None, "backup": None,
               "cards": [{"title": "Tabs", "text": "Project settings have tabs.", "repair": False}]}
    FACT = {"rule": "stored-data", "subject": "TaskServerStore", "old": 48, "new": 49}

    def setUp(self):
        super().setUp()
        self.address = self.root / "webhook"
        self.address.write_text("https://hooks.example.invalid/secret-token\n")
        self.configure(messages={"webhookFile": str(self.address)})

    def chat(self):
        log = self.root / "chat"
        return [json.loads(line) for line in log.read_text().splitlines()] if log.exists() else []

    def studio(self):
        return [body for path, body, *_ in self.requests() if path.endswith("/studio-version/messages")]

    def messages(self, folder):
        return [json.loads(path.read_text()) for path in sorted((self.journal / "messages" / folder).glob("*.json"))]

    def send(self, **options):
        self.assertEqual(self.finish(self.start("--send-messages", **options)), 0, self.output)

    def test_live_version_sends_one_message_to_both(self):
        self.assertEqual(self.switch(content=self.CONTENT), 0, self.output)
        in_chat, = self.chat()
        in_studio, = self.studio()
        self.assertEqual((in_chat["id"], in_chat["event"]), (f"{self.attempt().name}-live", "studio-version-live"))
        self.assertEqual((in_studio["id"], in_studio["event"], in_studio["text"]), (in_chat["id"], "live", in_chat["text"]))
        self.assertIn("\nNew for you: Project settings have tabs.\n", in_chat["text"])
        self.assertEqual((self.messages("queue"), len(self.messages("sent"))), ([], 1))
        self.send()
        self.assertEqual((len(self.chat()), len(self.studio())), (1, 1))

    def test_chat_gets_the_message_while_studio_is_down_and_studio_once_later(self):
        self.assertEqual(self.switch(stop="switching", content=self.CONTENT), -signal.SIGKILL, self.output)
        self.assertEqual(self.chat(), [])
        self.assertEqual(self.resume(down=True), 0, self.output)
        self.assertEqual(self.phase()[0], "went-back")
        message, = self.chat()
        self.assertEqual(message["event"], "studio-version-went-back")
        self.assertIn("The old version runs again since", message["text"])
        self.assertEqual([item["waitingFor"] for item in self.messages("queue")], [["studio"]])
        (self.root / "api").unlink()
        self.send(down=True)
        (self.root / "api").unlink()
        for _ in range(2):
            self.send()
        self.assertEqual([item["id"] for item in self.studio()], [message["id"]])
        self.assertEqual((len(self.chat()), self.messages("queue")), (1, []))

    def test_without_a_chat_nothing_waits_and_a_later_chat_gets_only_new_messages(self):
        self.address.unlink()
        self.assertEqual(self.switch(), 0, self.output)
        self.assertEqual((len(self.studio()), self.messages("queue")), (1, []))
        self.address.write_text("https://hooks.example.invalid/secret-token")
        self.send()
        self.assertEqual(self.chat(), [])

    def test_chat_that_is_down_or_not_readable_keeps_the_message_and_not_the_switch(self):
        self.address.write_text("not an address")
        self.assertEqual(self.switch(), 0, self.output)
        self.assertEqual([item["waitingFor"] for item in self.messages("queue")], [["webhook"]])
        self.address.write_text("https://hooks.example.invalid/secret-token")
        self.send(chat="down")
        self.assertIn("webhook did not accept message", self.output)
        self.assertNotIn("secret-token", self.output)
        self.send()
        self.assertEqual((len(self.chat()), len(self.studio()), self.messages("queue")), (1, 1, []))

    def test_wait_for_the_owner_is_one_message_for_the_version(self):
        for _ in range(2):
            answer = {"result": "needs-owner", "facts": [self.FACT]}
            self.assertEqual(self.switch(answers=[answer], content=self.CONTENT), 1)
            self.assertIn("waits for the Owner", self.output)
        message, = self.chat()
        self.assertEqual((message["id"], len(self.studio())), (f"{self.commit}-waits-for-owner", 1))
        self.assertIn("It changes how Studio stores cards.", message["text"])
        self.assertIn('press "Start this version"', message["text"])
        # The Owner has started it. The new version has its own message.
        self.assertEqual(self.switch(content=self.CONTENT), 0, self.output)
        self.assertEqual([item["event"] for item in self.chat()],
                         ["studio-version-waits-for-owner", "studio-version-live"])

    def test_version_without_card_texts_is_switched(self):
        self.assertEqual(self.switch(fail=[["message-content", "old", 0, 999]]), 0, self.output)
        self.assertIn("The message has no texts of the cards", self.output)
        self.assertNotIn("New for you", self.chat()[0]["text"])

    def test_way_back_of_the_watch_and_a_stop_before_the_switch(self):
        self.assertEqual(self.switch(busy=True), 1)
        self.assertEqual((self.chat(), self.studio()), ([], []))
        self.assertEqual(self.switch(fail=[["tasks/grouped", "new", 2, 9]]), 1, self.output)
        message, = self.chat()
        self.assertIn("This version is not tried again.", message["text"])
        self.assertIn("You do not have to do anything.", message["text"])

    def test_restart_after_live_sends_the_message_once(self):
        self.assertEqual(self.switch(stop="live", content=self.CONTENT), -signal.SIGKILL, self.output)
        self.assertEqual(self.chat(), [])
        self.assertEqual(self.resume(), 0, self.output)
        self.assertEqual(self.resume(), 0, self.output)
        message, = self.chat()
        self.assertIn("New for you: Project settings have tabs.", message["text"])
        self.assertRegex(message["text"], r"reachable")

    def test_admission_is_closed_90_seconds_before_the_server_changes(self):
        self.assertEqual(self.switch(), 0, self.output)
        closed = next(at for path, body, at in self.requests() if path.endswith("switch-window") and "untilUtc" in body)
        phases = [json.loads(line) for line in (self.root / "phases").read_text().splitlines()]
        self.assertGreaterEqual(next(at for name, at in phases if name == "watching") - closed, 90)

    def test_summary_and_cards_hide_alphabetic_settings_as_whole_words(self):
        (self.root / "home/.env").write_text(
            "ENGINE_VERSION=old\nREGION=westport\nZONE=north\nAPP=Studio\nASPNETCORE_ENVIRONMENT=Production\n")
        content = {**self.CONTENT, "summary": "Files moved to data/archive in westport.", "cards": [
            {"title": "Files moved", "text": "Files moved to Westport.", "repair": False},
            {"title": "Search improved", "text": "Search works in north.", "repair": False},
            {"title": "Reports", "text": "Agent Studio shows northern reports in production.", "repair": False}]}
        self.assertEqual(self.switch(content=content), 0, self.output)
        for message in (self.chat()[0], self.studio()[0]):
            self.assertIn("New for you: Files moved. Search improved. Agent Studio shows northern reports in production.",
                          message["text"])

    def test_text_names_no_part_of_the_installation(self):
        (self.root / "home/.env").write_text("ENGINE_VERSION=old\nKEY=v4lue-of-a-setting\n")
        cards = [{"title": f"Card {index}", "text": text, "repair": False} for index, text in enumerate((
            f"Runs on {os.uname().nodename}.", "Moves to review-host.", "Uses v4lue-of-a-setting now."))]
        self.assertEqual(self.switch(content={**self.CONTENT, "cards": cards}), 0, self.output)
        self.assertIn("New for you: Card 0. Card 1. Card 2.", self.chat()[0]["text"])


class ResumeTests(SwitchFixture):
    """The process dies without a chance to clean up, then --resume runs as after a start of the server."""

    def killed(self, **options):
        self.assertEqual(self.switch(**options), -signal.SIGKILL, self.output)
        self.assertTrue((self.journal / "switch-pending").exists())

    def test_stop_after_each_phase_before_the_health_check(self):
        for phase, after, outcome in (("prepared", "prepared", "stopped-before-switch"),
                                      ("closing", "prepared", "stopped-before-switch"),
                                      ("switching", "went-back", "rolled-back")):
            with self.subTest(phase=phase):
                if phase == "prepared":
                    # The marker follows this first write. Add it, for a stop between it and the next phase.
                    self.assertEqual(self.switch(stop=phase), -signal.SIGKILL, self.output)
                    self.assertFalse((self.journal / "switch-pending").exists())
                    (self.journal / "switch-pending").write_text(f"{self.attempt()}\n")
                else:
                    self.killed(stop=phase)
                self.assertEqual(self.switch(), 1)
                self.assertIn("unfinished server transaction", self.output)
                self.assertEqual(self.resume(), 0, self.output)
                self.assertEqual(self.record()["outcome"], outcome)
                self.assertEqual(self.phase(), (after, None))
                self.assert_version("old")
                self.assertEqual(self.resume(), 0)
                self.assertIn("No interrupted switch", self.output)
        self.assertEqual(self.switch(), 0, self.output)
        self.assert_version("new")

    def test_stop_with_a_mixture_of_containers(self):
        # Three ways back in a row. None counts, because the Owner turned the hold off later.
        (self.root / "studio-version.json").write_text(json.dumps({"on": False, "offAtUtc": "2999-01-01T00:00:00+00:00"}))
        for service, mixed in (("api", 1), ("frontend", 2), ("orchestrator-engine", 3)):
            with self.subTest(service=service):
                (self.root / "kill-up").write_text(service)
                self.killed()
                self.assertEqual(sum(not image.endswith(":old") for image in self.images()), mixed)
                self.assertEqual(self.resume(), 0, self.output)
                self.assertEqual(self.phase(), ("went-back", None))
                self.assert_version("old")

    def test_stop_after_the_link_was_removed_restores_it(self):
        target = "1" * 64
        (self.root / "web-live" / target).mkdir(parents=True)
        link = self.root / "web-live/current"
        link.symlink_to(target)
        (self.root / "kill-up").write_text("orchestrator-engine")
        self.killed()
        self.assertFalse(link.is_symlink())
        self.assertEqual(self.resume(), 0, self.output)
        self.assertEqual(os.readlink(link), target)
        self.assert_version("old")
        self.assertEqual(self.switch(), 0, self.output)
        self.assertFalse(link.is_symlink())
        self.assertIn(f"pointed to {target}", self.record()["note"])
        self.assert_version("new")

    def test_stop_after_live_keeps_the_new_version(self):
        self.killed(stop="live")
        ups = len(self.ups())
        self.assertEqual(self.resume(), 0, self.output)
        self.assertEqual((self.phase(), len(self.ups())), (("live", None), ups))
        self.assertEqual(self.record()["outcome"], "succeeded")
        self.assertIn(("Server switch", "succeeded"), [(step["name"], step["outcome"]) for step in self.record()["steps"]])
        self.assert_version("new")

    def test_stop_after_the_way_back(self):
        (self.root / "unhealthy").write_text(f"id-api:v0.9.5-{self.commit[:9]}")
        self.killed(stop="went-back", speed=10)
        ups = len(self.ups())
        self.assertEqual(self.resume(), 0, self.output)
        self.assertEqual((self.phase(), len(self.ups())), (("went-back", None), ups))
        self.assert_version("old")

    def test_way_back_needs_no_studio_and_no_token(self):
        self.killed(stop="switching")
        del self.environment["STUDIO_DEPLOY_TOKEN"]
        (self.root / "held").unlink()
        self.assertEqual(self.resume(down=True), 0, self.output)
        self.assert_version("old")
        self.assertIn("Replay", self.output)

    def test_failed_way_back_is_tried_again(self):
        # The old image is healthy until the way back starts it again.
        (self.root / "unhealthy").write_text(f"id-api:v0.9.5-{self.commit[:9]} c-api++")
        self.killed(stop="needs-operator", speed=10)
        self.assertEqual(self.phase(), ("needs-operator", "way-back-failed"))
        self.assertEqual(self.resume(speed=10), 1)
        self.assertEqual(self.phase(), ("needs-operator", "way-back-failed"))
        (self.root / "unhealthy").unlink()
        self.assertEqual(self.resume(), 0, self.output)
        self.assertEqual(self.phase(), ("went-back", None))
        self.assertEqual(self.record()["outcome"], "rolled-back")
        self.assert_version("old")

    def assert_operator(self):
        self.assertEqual(self.phase(), ("needs-operator", "replaced"))
        self.assertFalse((self.root / "held").exists())
        state, ups = self.containers.read_text(), self.ups()
        self.assertIn("foreign", state)
        for _ in range(2):
            self.assertEqual(self.resume(), 3, self.output)
        self.assertEqual((self.containers.read_text(), self.ups()), (state, ups))
        self.assertTrue((self.journal / "switch-pending").exists())

    def test_replaced_container_waits_for_the_operator(self):
        for phase in ("closing", "switching"):
            with self.subTest(phase=phase):
                self.setUp()
                self.assertEqual(self.switch(swap=phase), 1)
                self.assertEqual(self.ups(), [])
                self.assert_operator()

    def test_container_replaced_after_the_stop_waits_for_the_operator(self):
        self.killed(stop="switching", swap="switching")
        self.assertEqual(self.resume(), 3, self.output)
        self.assertEqual(self.ups(), [])
        self.assert_operator()

    def test_marker_without_a_phase_is_left_alone(self):
        self.killed(stop="switching")
        (self.attempt() / "phase.json").unlink()
        self.assertEqual(self.resume(), 3)
        self.assertIn("no readable phase", self.output)
        self.assertTrue((self.journal / "switch-pending").exists())
        self.assertEqual(self.ups(), [])

    def test_units_stay_out_of_what_the_chain_restarts(self):
        script = runpy.run_path(str(self.script))["main"].__globals__
        units = {name: (SCRIPTS.parents[1] / "systemd" / name).read_text()
                 for name in ("studio-deploy-switch@.service", "studio-deploy-resume.service", "studio-deploy-hosts.service")}
        # The limit for all hosts, then one installation with its way back, both starts and the proof.
        self.assertIn("TimeoutStartSec=9h\n", units["studio-deploy-hosts.service"])
        self.assertLess(script["HOSTS_SECONDS"] + script["HOST_PROOF_SECONDS"] + script["HOST_REPORT_SECONDS"]
                        + script["HOST_CATALOG_SECONDS"] + 2 * 900 + 2 * 180, 9 * 3600)
        # The unit must outlast the checks, the quiet moment, the watch, the way back and its last check.
        self.assertIn("TimeoutStartSec=3h\n", units["studio-deploy-switch@.service"])
        self.assertLess(script["QUIET_SECONDS"] + 3 * script["SETTLE_SECONDS"] + script["WATCH_SECONDS"]
                        + script["PUSH_WAIT_SECONDS"] + script["RECHECK_SECONDS"], 2.5 * 3600)
        self.assertLess(script["PUSH_SECONDS"], script["SETTLE_SECONDS"])
        for name, unit in units.items():
            for line in unit.splitlines():
                self.assertNotRegex(line, r"^(Requires|BindsTo|PartOf|Requisite)=", name)
            self.assertEqual("OnFailure=studio-deploy-resume.service" in unit, "switch" in name)
            self.assertRegex(unit, r"(?m)^After=.*docker\.service$")
        self.assertIn(f"RestartPreventExitStatus={script['OPERATOR_EXIT']}\n", units["studio-deploy-resume.service"])
        self.assertIn("RestartSec=5min\n", units["studio-deploy-resume.service"])
        config = json.loads(self.config.read_text())
        config["studio"]["runnerServices"] = ["agent-runner.service", "studio-deploy-switch@x.service"]
        self.config.write_text(json.dumps(config))
        self.assertEqual(self.switch(), 1)
        self.assertIn("must not restart itself", self.output)


class WatchTests(SwitchFixture):
    """The checks before the switch, the watch after it, and the way back that a failed check starts."""

    BOARD, CLAIM = "Board and one card", "One claim and one push in the test project"

    def checks(self, stage, title):
        lines = (self.attempt_directory() / "checks.jsonl").read_text().splitlines()
        return [entry for entry in map(json.loads, lines) if (entry["stage"], entry["check"]) == (stage, title)]

    def attempt_directory(self):
        # A stop before admission closes leaves no phase file.
        return max(self.journal.glob("deploy-*"), key=lambda path: path.stat().st_mtime_ns)

    def step(self, name):
        return next(step for step in self.record()["steps"] if step["name"] == name)

    def seconds_between(self, first, last):
        phases = [json.loads(line) for line in (self.root / "phases").read_text().splitlines()]
        return next(at for name, at in reversed(phases) if name == last) - next(at for name, at in phases if name == first)

    def assert_excluded(self):
        self.assert_version("old")
        self.assertEqual((self.phase()[0], self.record()["outcome"]), ("went-back", "rolled-back"))
        self.assertFalse((self.journal / "hold").exists())
        self.assertTrue((self.journal / "excluded" / self.commit).exists())
        self.assertIn("passes on the old version", self.record()["note"])

    def test_one_failure_stays_and_the_record_lists_each_check(self):
        # The first board request of the new version is the first pass, the second is the first round.
        self.assertEqual(self.switch(fail=[["tasks/grouped", "new", 2, 1]], watch=1800), 0, self.output)
        self.assert_version("new")
        self.assertEqual((self.phase(), self.record()["outcome"]), (("live", None), "succeeded"))
        self.assertGreaterEqual(self.seconds_between("watching", "live"), 1800)
        self.assertEqual([run["outcome"] for run in self.checks("Watch", self.BOARD)][:3], ["passed", "failed", "passed"])
        step = self.step(f"Watch: {self.BOARD}")
        self.assertEqual(step["outcome"], "succeeded")
        self.assertRegex(step["note"], r"^1[5-7] runs, 1 failed\. Last failure .*503")
        record = self.record()
        for stage, titles in (("Before the switch", 7), ("After the switch", 7), ("Watch", 8)):
            steps = [step for step in record["steps"] if step["name"].startswith(stage + ":")]
            self.assertEqual(len(steps), titles)
            for step in steps:
                self.assertTrue(record["startedAtUtc"] <= step["startedAtUtc"] <= step["endedAtUtc"] <= record["endedAtUtc"])
        self.assertIn("claimed and pushed", self.step(f"After the switch: {self.CLAIM}")["note"])
        moves = [body for path, body, _ in self.requests() if "/move?" in path]
        self.assertEqual(len(moves), sum(path == "/api/tasks/" for path, *_ in self.requests()))
        self.assertEqual({body["targetState"] for body in moves}, {"7-archive"})

    def runbook(self, last_line):
        """Run the runbook's command block that ends in this line, against the fixture's configuration."""
        text = (SCRIPTS.parents[2] / "docs/operations/setup/studio-deploy.md").read_text()
        block, = [block for block in re.findall(r"(?ms)^```sh\n(.*?)^```$", text) if block.endswith(last_line + "\n")]
        self.assertIn("/etc/agent-studio/studio-deploy.json", block)
        block = block.replace("/etc/agent-studio/studio-deploy.json", str(self.config)).replace("sudo ", "")
        return subprocess.run(["sh", "-euc", block], check=True, capture_output=True, text=True,
                              env={**os.environ, "commit": self.commit}).stdout

    def test_two_failures_go_back_and_exclude_the_version(self):
        self.assertEqual(self.switch(fail=[["tasks/grouped", "new", 2, 9]]), 1, self.output)
        self.assert_excluded()
        self.assertEqual([run["outcome"] for run in self.checks("Watch", self.BOARD)], ["passed", "failed", "failed"])
        self.assertEqual(self.checks("After the way back", self.BOARD)[-1]["outcome"], "passed")
        self.assertEqual(self.step("Server switch")["outcome"], "failed")
        self.assertEqual(self.switch(), 1)
        self.assertIn("is not tried again", self.output)
        excluded = json.loads(self.runbook('sudo rm "$journal/excluded/$commit"'))
        self.assertEqual((excluded["commit"], excluded["check"]), (self.commit, "board"))
        self.assertEqual(self.switch(), 0, self.output)
        self.assert_version("new")

    def test_failure_before_the_switch_does_not_switch(self):
        for part, title in (("system/version", "Health and commit"), ("asset", "Public sign-in page"),
                            ("tasks/grouped", self.BOARD), ("hubs/jobs?", "Live updates"),
                            ("/api/clients/$", "Delivery check"), ("/api/tasks/deploy-check", self.CLAIM),
                            ("unresolved reader", "Catalog for every reader")):
            with self.subTest(part=part):
                self.assertEqual(self.switch(fail=[[part, "old", 0, 9]]), 1)
                self.assertIn("not switched, a check fails before the switch: " + title, self.output)
                self.assertEqual(self.ups(), [])
                self.assertFalse(any("switch-window" in path for path, *_ in self.requests()))
                self.assert_version("old")
                record = json.loads((self.attempt_directory() / "deploy-record.json").read_text())
                self.assertEqual(record["outcome"], "stopped-before-switch")

    def test_failure_on_the_old_version_too_sets_the_hold(self):
        self.assertEqual(self.switch(fail=[["tasks/grouped", "new", 2, 9], ["tasks/grouped", "old", 1, 99]]), 1)
        self.assert_version("old")
        self.assertEqual((self.phase()[0], self.record()["outcome"]), ("went-back", "rolled-back"))
        self.assertIn("Cause outside of the version", self.record()["note"])
        self.assertEqual((self.journal / "hold").read_bytes(), b"")
        self.assertFalse((self.journal / "excluded").exists())
        for args in (("--switch", self.prepared["id"]), ("--commit", self.commit, "--prepared", self.prepared["id"]),
                     ("--hosts", "--commit", self.commit, "--prepared", self.prepared["id"])):
            self.assertEqual(self.finish(self.start(*args)), 1)
            self.assertIn("the hold is set", self.output)
        self.runbook('sudo rm "$journal/hold"')
        self.assertFalse((self.journal / "hold").exists())
        self.runbook('sudo touch "$journal/hold"')
        self.assertEqual(self.switch(), 1)
        self.assertIn("the hold is set", self.output)
        self.runbook('sudo rm "$journal/hold"')
        self.assertEqual(self.switch(), 0, self.output)

    def test_hold_that_the_operator_set_during_the_watch_stays_untouched(self):
        self.assertEqual(self.switch(stop="watching"), -9)
        hold = self.journal / "hold"
        self.runbook('sudo touch "$journal/hold"')
        # A new time would fail on a file that belongs to root.
        os.utime(hold, (1, 1))
        self.assertEqual(self.resume(fail=[["tasks/grouped", "oldnew", 0, 999]]), 0, self.output)
        self.assertEqual(self.phase()[0], "went-back")
        self.assertIn("Cause outside of the version", self.record()["note"])
        self.assertEqual(hold.stat().st_mtime, 1)

    def test_healthy_version_that_refuses_every_claim_goes_back_within_15_minutes(self):
        self.assertEqual(self.switch(unclaimed="new"), 1, self.output)
        self.assert_excluded()
        times = [json.loads(line) for line in (self.root / "phases").read_text().splitlines()]
        back = [at for name, at in times if name == "went-back"][0]
        self.assertLessEqual(back - next(at for name, at in times if name == "watching"), 900)
        self.assertIn("refused by the fixture", self.record()["note"])

    def test_without_a_test_project_the_claim_is_not_configured(self):
        self.configure(watch=None)
        self.assertEqual(self.switch(unclaimed="new"), 0, self.output)
        step = self.step(f"Watch: {self.CLAIM}")
        self.assertEqual((step["outcome"], step["note"].split(". ")[-1]), ("skipped", "not configured"))
        self.assertFalse(any(path == "/api/tasks/" for path, *_ in self.requests()))

    def test_project_without_a_delivering_host_goes_back(self):
        self.assertEqual(self.switch(undelivered="new"), 1, self.output)
        self.assert_excluded()
        self.assertIn("Customer: fatal: could not read from remote", self.record()["note"])
        self.assertNotIn("Remote:", self.record()["note"])

    def sample(self, cores=0.5):
        (self.journal / "load.jsonl").write_text(json.dumps({
            "at": time.time() - 3600, "cpuSeconds": -3600 * cores,
            "containers": {name: entry["id"] for name, entry in json.loads(self.containers.read_text()).items()}}) + "\n")

    def test_double_load_for_ten_minutes_goes_back(self):
        for name, content, text in (("cores", "2.5", "CPU cores 2."), ("log", "[22:45:00 ERR] refused\n" * 40, "errors")):
            with self.subTest(name=name):
                self.setUp()
                self.sample()
                (self.root / name).write_text(content)
                self.assertEqual(self.switch(watch=1800), 1, self.output)
                self.assert_excluded()
                self.assertIn(text, self.record()["note"])
                self.assertAlmostEqual(self.seconds_between("watching", "went-back"), 840, delta=150)

    def test_normal_load_stays(self):
        self.sample()
        (self.root / "cores").write_text("0.7")
        self.assertEqual(self.switch(), 0, self.output)
        self.assertRegex(self.step("Watch: CPU and error rate")["note"], r"CPU cores 0\.[67]\d \(before 0\.5")

    def test_load_sampler_keeps_two_hours(self):
        old = {"at": time.time() - 7300, "cpuSeconds": 1, "containers": {}}
        (self.journal / "load.jsonl").write_text("".join(json.dumps({**old, "at": old["at"] + add}) + "\n" for add in (0, 200)))
        del self.environment["STUDIO_DEPLOY_TOKEN"]
        self.assertEqual(self.finish(self.start("--sample-load")), 0, self.output)
        samples = [json.loads(line) for line in (self.journal / "load.jsonl").read_text().splitlines()]
        self.assertEqual(len(samples), 2)
        self.assertEqual(samples[-1]["containers"]["api"], "c-api")

    def test_restart_starts_the_30_minutes_again(self):
        for signum, code in ((signal.SIGKILL, -signal.SIGKILL), (signal.SIGTERM, 1)):
            with self.subTest(signum=signum):
                self.setUp()
                self.assertEqual(self.switch(stop_check=20, signal=signum, watch=1800), code, self.output)
                self.assertEqual(self.phase(), ("watching", None))
                self.assertTrue((self.journal / "switch-pending").exists())
                self.assertNotIn("endedAtUtc", self.record())
                ups, before = len(self.ups()), len(self.checks("Watch", self.BOARD))
                self.assertEqual(self.finish(self.start(
                    "--hosts", "--commit", self.commit, "--prepared", self.prepared["id"])), 1)
                self.assertIn("a server switch is not finished", self.output)
                (self.root / "phases").unlink()
                self.assertEqual(self.resume(watch=1800), 0, self.output)
                self.assertEqual((self.phase(), len(self.ups())), (("live", None), ups))
                self.assertGreaterEqual(len(self.checks("Watch", self.BOARD)) - before, 15)
                self.assertEqual((self.record()["outcome"], self.step("Server switch")["outcome"]), ("succeeded",) * 2)
                self.assert_version("new")

    def test_resumed_watch_goes_back(self):
        self.assertEqual(self.switch(stop_check=20, signal=9), -9)
        self.assertEqual(self.resume(fail=[["tasks/grouped", "new", 1, 9]]), 0, self.output)
        self.assert_excluded()

    def test_stop_during_the_way_back_of_the_watch(self):
        for stop in ("check-failed", "went-back"):
            with self.subTest(stop=stop):
                self.setUp()
                self.assertEqual(self.switch(fail=[["tasks/grouped", "new", 1, 9]], stop=stop), -9)
                self.assertEqual(self.phase()[0], "switching" if stop == "check-failed" else "went-back")
                self.assertEqual(self.resume(), 0, self.output)
                self.assert_excluded()

    def test_watch_needs_the_token(self):
        self.assertEqual(self.switch(stop="watching"), -9)
        ups = self.ups()
        token = self.environment.pop("STUDIO_DEPLOY_TOKEN")
        self.assertEqual(self.resume(), 1)
        self.assertIn("needs STUDIO_DEPLOY_TOKEN", self.output)
        self.assertEqual((self.phase(), self.ups()), (("watching", None), ups))
        self.environment["STUDIO_DEPLOY_TOKEN"] = token
        self.assertEqual(self.resume(), 0, self.output)
        self.assert_version("new")

    def test_container_replaced_in_the_watch_waits_for_the_operator(self):
        self.assertEqual(self.switch(swap="watching"), 1)
        self.assertEqual(self.phase(), ("needs-operator", "replaced"))
        self.assertEqual(self.resume(), 3, self.output)
        self.assertIn("foreign", self.containers.read_text())


# Adds what a server-only build and the version report need to CONTAINER_STUB.
SERVER_ONLY_STUB = """#!/usr/bin/env -S python3 -I -S
import json, os, sys
from pathlib import Path
stub, args = Path(os.environ["STUB"]), sys.argv[1:]
def log():
    with (stub / "calls").open("a") as calls: calls.write("docker " + " ".join(args) + "\\n")
def image(ref): return stub / "images" / ref.replace("/", "_").replace(":", "_")
if args[0] == "build":
    log()
    ref, sha = args[args.index("--tag") + 1], next(arg[4:] for arg in args if arg.startswith("SHA="))
    image(ref).write_text(f"id-{ref} {sha}\\n")
elif args[0] == "images":
    log()
    ref = args[-1].removeprefix("reference=")
    if image(ref).exists(): print("id-" + ref)
elif args[:2] == ["image", "rm"]:
    log()
    image(args[-1]).unlink()
elif args[0] == "inspect" and "Config.Env" in args[2]:
    print(json.dumps(["RemoteGate__WorkerPath=" + str(stub / "gate/releases" / os.environ["WORKER"] / "backend")]))
# SWITCH_RUNNER runs this stub in its own process, so an exec of another program would replace the switch.
else: exec(compile((stub / "bin/docker-state").read_text(), "docker-state", "exec"))
"""


class ServerOnlyFixture(SwitchFixture):
    """A live version from the source repository, with a newer server commit on top."""

    def setUp(self):
        super().setUp()
        (self.root / "bin/docker").rename(self.root / "bin/docker-state")
        (self.root / "bin/docker").write_text(SERVER_ONLY_STUB)
        (self.root / "bin/docker").chmod(0o755)
        self.live = self.commit
        for name in ("api", "web", "engine", "review"):
            (self.root / f"images/{name}_old").write_text(f"id-{name}:old {self.live}\n")
        state = json.loads(self.containers.read_text())
        self.containers.write_text(json.dumps(state | {"review": {"id": "c-review", "image": "id-review:old"}}))
        self.environment["WORKER"] = self.live
        (self.root / "runner/live-release/COMMIT").write_text(self.live + "\n")
        self.commit = self.add("backend/Program.cs")

    def add(self, *names, parent=None):
        """Commit changed files on top of the live version, or of another parent."""
        self.git("checkout", "-q", "--detach", parent or self.live)
        for name in names:
            path = self.root / "source" / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("changed\n")
        self.git("add", "-A")
        self.git("-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-qm", "change")
        return self.git("rev-parse", "HEAD")

    def full_check(self, result="green", commit=None, **fields):
        path = self.root / "gate/releases/verification" / self.commit / "result.json"
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text(json.dumps({"commit": commit or self.commit, "run": "r", "result": result, "reason": None,
                                    "failedStages": [], "failedTests": []} | fields))

    def short_check(self, result="green", commit=None):
        path = self.root / "short.json"
        path.write_text(json.dumps({"commit": commit or self.commit, "result": result}))
        return "--short-check", str(path)

    def server_only(self, *args, **options):
        return self.finish(self.start("--server-only", "--commit", self.commit, *args, **{"free": 5 * 10**11, **options}))

    def last(self, name="deploy-record.json"):
        return json.loads(max(self.journal.glob(f"deploy-*/{name}"), key=lambda path: path.stat().st_mtime_ns).read_text())

    def assert_refused(self, *messages, args=()):
        """The attempt ends before any build and before admission closes."""
        self.assertEqual(self.server_only(*args), 1, self.output)
        for message in messages:
            self.assertIn(message, self.output)
        self.assertFalse(any(call.startswith("docker build") for call in self.calls()), self.output)
        self.assertEqual(self.last()["outcome"], "stopped-before-switch")
        self.assert_unswitched()

    def assert_unswitched(self):
        self.assertEqual(self.ups(), [])
        self.assertEqual(self.requests_for("switch-window"), [])
        self.assert_server("old")

    def requests_for(self, part):
        log = self.root / "api"
        rows = [json.loads(line) for line in log.read_text().splitlines()] if log.exists() else []
        return [body for path, body, _ in rows if part in path]

    def assert_server(self, expected):
        api = "id-api:old" if expected == "old" else f"id-api:v0.9.5-{self.commit[:9]}"
        self.assertEqual(self.images(), [api, "id-web:old", "id-engine:old", "id-review:old"], self.output)
        self.assertEqual((self.root / ".env").read_text(), "STUDIO_VERSION=old\n")
        self.assertEqual((self.root / "home/.env").read_text(), "ENGINE_VERSION=old\n")
        self.assertEqual((self.root / "compose.override.yaml").exists(), expected == "new")
        self.assertFalse((self.journal / "switch-pending").exists())
        self.assertFalse((self.root / "held").exists(), "admission is still closed")


class ServerOnlyRefusalTests(ServerOnlyFixture):
    def test_missing_quick_change(self):
        self.full_check()
        with self.subTest("before the build"):
            self.assertEqual(self.server_only(quick=[["AGT-1"]]), 1)
            self.assertIn(f"live in Master are missing in {self.commit}: AGT-1.", self.output)
            self.assertFalse(any(call.startswith("docker build") for call in self.calls()), self.output)
            self.assert_unswitched()

    def test_commit_without_the_live_server_commit(self):
        # The live commit is only a second parent here, so the first-parent chain does not contain it.
        self.git("checkout", "-q", "--orphan", "other")
        self.git("-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-qm", "other")
        other = self.git("rev-parse", "HEAD")
        self.git("-c", "user.name=t", "-c", "user.email=t@example.invalid", "merge", "-q", "--no-ff",
                 "--allow-unrelated-histories", "-m", "merge", self.live)
        merged = self.git("rev-parse", "HEAD")
        for commit in (other, merged):
            with self.subTest(commit=commit):
                self.commit = commit
                self.full_check()
                self.assert_refused(f"does not contain the live server commit {self.live}")

    def test_file_outside_the_server_folders(self):
        self.commit = self.add("backend/Program.cs", "runner/Program.cs", "scripts/seed.sh")
        self.full_check()
        self.assert_refused("outside the server folders: runner/Program.cs, scripts/seed.sh")
        self.assertNotIn("backend/Program.cs", self.output)

    def test_moved_file_counts_at_its_old_place(self):
        before = self.add("runner/Moved.cs")
        for name in ("api", "web", "engine", "review"):
            (self.root / f"images/{name}_old").write_text(f"id-{name}:old {before}\n")
        (self.root / "source/backend").mkdir()
        self.git("mv", "runner/Moved.cs", "backend/Moved.cs")
        self.git("-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-qm", "move")
        self.commit = self.git("rev-parse", "HEAD")
        self.full_check()
        self.assert_refused("outside the server folders: runner/Moved.cs")

    def test_project_or_package_file(self):
        for name in ("backend/Api.csproj", "backend/Directory.Build.props", "contracts/Build.targets",
                     "backend.Tests/packages.lock.json", "backend/global.json"):
            with self.subTest(name=name):
                self.commit = self.add(name)
                self.full_check()
                self.assert_refused(f"project or package files: {name}")

    def test_migration_in_the_path(self):
        for name in ("backend/Features/DataMigrations/Step.cs", "backend/store-migration.sql"):
            with self.subTest(name=name):
                self.commit = self.add(name)
                self.full_check()
                self.assert_refused(f"migrations: {name}")

    def test_no_green_full_check(self):
        self.assert_refused("no full check of " + self.commit)
        for result in ("red", "no-result"):
            with self.subTest(result=result):
                self.full_check(result)
                self.assert_refused("verification")
        self.full_check(commit=self.live)
        self.assert_refused("belongs to another commit")
        self.assertFalse(any("studio-deploy-check.py" in call for call in self.calls()), "a check was started")

    def test_short_check_that_is_red_or_for_another_commit(self):
        self.assert_refused("the short check is not green: red", args=self.short_check("red"))
        self.assert_refused("the short check belongs to another commit", args=self.short_check(commit=self.live))

    def test_other_options(self):
        for args in (["--dry-run"], ["--skip-kori"], ["--prepare-only"], ["--accept-red-verification", "reason"]):
            with self.subTest(args=args):
                self.assertEqual(self.server_only(*args), 2)
        self.assertEqual(self.finish(self.start("--commit", self.commit, *self.short_check())), 2)
        self.assertIn("--short-check requires --server-only", self.output)


class ServerOnlySwitchTests(ServerOnlyFixture):
    def test_installed_server_command_imports_the_checked_bundle_and_emits_the_three_steps(self):
        self.commit = self.add("backend/Features/Tasks/Title.cs")
        state = self.root / "short"
        ident = "a" * 32
        folder = state / ident
        folder.mkdir(parents=True)
        self.environment["STUDIO_QUICK_STATE"] = str(state)
        request = state / "pending"
        request.write_text(json.dumps({
            "commit": self.commit, "id": ident, "previous": self.live, "result": "green",
            "runId": "short", "kind": "switch",
            "steps": [{"name": step, "result": "passed"} for step in ("server", "affected", "build", "templates", "pages")],
        }))
        self.git("bundle", "create", str(folder / "commit.bundle"), "HEAD", "^" + self.live)
        (folder / "restart.sent").touch()
        self.assertEqual(self.server_only("--short-check", str(request)), 0, self.output)
        self.assertEqual([name for name in ("trial", "waiting", "restart") if (folder / name).is_file()],
                         ["trial", "waiting", "restart"])
        self.assert_server("new")
        receipt = self.journal / "quick-servers" / self.commit
        self.assertEqual(json.loads(receipt.read_text())["previous"], self.live)

        # The same installed command restores the recorded baseline without a new check.
        previous, self.commit = self.commit, self.live
        back = state / ("b" * 32)
        back.mkdir()
        (back / "restart.sent").touch()
        request.write_text(json.dumps({
            "commit": self.commit, "id": back.name, "previous": previous, "result": "restore",
            "kind": "take-back",
        }))
        self.assertEqual(self.server_only("--short-check", str(request)), 0, self.output)
        self.assert_server("new")
        self.assertTrue(self.last("verification.json")["quickRollback"])
        self.assertEqual(self.last()["toCommit"], self.live)

    def test_order_and_only_the_api_container(self):
        self.full_check()
        self.assertEqual(self.server_only(), 0, self.output)
        self.assert_server("new")
        calls = self.calls()

        def first(text):
            return next(index for index, call in enumerate(calls) if text in call)

        tag = f"v0.9.5-{self.commit[:9]}"
        order = [first("docker build"), first(f"sudo -n /stack/preflight-start.sh {tag} 240 --then-live"),
                 first("docker logs --since 30m"), first(" up ")]
        self.assertEqual(order, sorted(order), calls)
        self.assertEqual([call.split("--tag ")[1].split()[0] for call in calls if call.startswith("docker build")],
                         [f"api:{tag}"])
        self.assertFalse(any(call.startswith("dotnet") for call in calls))
        # Every command that changes a container, on every host, names only the API.
        changing = [call for call in calls if {"up", "restart", "stop", "start", "kill", "rm", "run", "create"}
                    & set(call.split())]
        self.assertEqual([call.split("--pull never ")[1] for call in changing], ["api"], changing)

    def test_journal_history_and_report_name_the_kind_and_the_versions(self):
        self.full_check()
        self.assertEqual(self.server_only(), 0, self.output)
        record = self.last()
        self.assertEqual((record["kind"], record["fromCommit"], record["toCommit"], record["outcome"]),
                         ("server-only", self.live, self.commit, "succeeded"))
        self.assertEqual(record["unchangedVersions"], {
            "frontend": self.live, "orchestrator-engine": self.live, "agent-host": "live-release",
            "gate-worker": self.live, "review-host": self.live})
        self.assertEqual(self.last("phase.json")["kind"], "server-only")
        self.assertEqual(self.requests_for("deploy-records"), [record])
        self.assertIn(f"Server only: {self.live[:9]} to {self.commit[:9]}. Unchanged: frontend {self.live[:9]}",
                      record["note"])
        # A green full check has no note. The release of finished cards reads this.
        self.assertNotIn("note", next(step for step in record["steps"] if step["name"] == "Full verification"))
        reporter = self.namespace["RunReporter"].__new__(self.namespace["RunReporter"])
        reporter.token, reporter.send = "fixture", Mock()
        reporter.hook_start(record, None, False)
        body = reporter.send.call_args.args[2]
        self.assertEqual((body["kind"], body["targetCommit"]), ("server-only", self.commit))
        self.assertEqual(body["components"], {"server": f"v0.9.5-{self.commit[:9]}", **record["unchangedVersions"]})

    @property
    def namespace(self):
        return runpy.run_path(str(self.script))["execute"].__globals__

    def test_frontend_change_is_reported_and_not_switched(self):
        self.commit = self.add("backend/Program.cs", "frontend/src/a.ts", "frontend/src/b.ts")
        self.full_check()
        self.assertEqual(self.server_only(), 0, self.output)
        self.assertIn("Not switched: 2 changed file(s) below frontend/", self.output)
        self.assertIn("Not switched: 2 changed file(s)", self.last()["note"])
        self.assert_server("new")

    def test_short_check_is_recorded(self):
        self.assertEqual(self.server_only(*self.short_check()), 0, self.output)
        self.assert_server("new")
        step = next(step for step in self.last()["steps"] if step["name"] == "Full verification")
        self.assertIn("Only a short check was used", step["note"])
        self.assertIn("Only a short check was used", self.last()["note"])
        self.assertTrue(self.last("verification.json")["shortCheck"])

    def test_unreachable_review_host_does_not_stop_the_switch(self):
        self.full_check()
        state = json.loads(self.containers.read_text())
        del state["review"]
        self.containers.write_text(json.dumps(state))
        self.assertEqual(self.server_only(), 0, self.output)
        self.assertEqual(self.last()["unchangedVersions"]["review-host"], "unknown")

    def test_old_version_that_fails_on_the_copy_stops_before_the_switch(self):
        self.full_check()
        (self.root / "bin/sudo").write_text(
            SUDO_STUB + 'case "$*" in *--then-live) echo "No way back: the live version is exited" >&2; exit 1 ;; esac\n')
        self.assertEqual(self.server_only(), 1, self.output)
        self.assertIn("No way back: the live version is exited", self.output)
        self.assertEqual(self.last()["steps"][-1]["name"], "Preflight on production data")
        self.assert_unswitched()

    def test_unhealthy_server_goes_back(self):
        self.full_check()
        (self.root / "unhealthy").write_text(f"id-api:v0.9.5-{self.commit[:9]}")
        self.assertEqual(self.server_only(speed=10), 1, self.output)
        self.assertIn("API health timed out", self.output)
        self.assertEqual(self.phase(), ("went-back", None))
        self.assertEqual(self.last()["outcome"], "rolled-back")
        self.assert_server("old")
        self.assertTrue((self.root / "images/api_old").exists())
        self.assertEqual([call.split("--pull never ")[1] for call in self.ups()], ["api", "api"])

    def test_resume_after_a_kill_restores_only_the_api(self):
        self.full_check()
        (self.root / "kill-up").write_text("api")
        self.assertEqual(self.server_only(), -signal.SIGKILL, self.output)
        self.assertNotEqual(self.images()[0], "id-api:old")
        self.assertEqual(self.resume(), 0, self.output)
        self.assertEqual(self.phase(), ("went-back", None))
        self.assert_server("old")
        self.assertEqual((self.last()["kind"], self.last()["outcome"]), ("server-only", "rolled-back"))
        self.assertEqual([call.split("--pull never ")[1] for call in self.ups()], ["api", "api"])

    def test_failed_watch_takes_back_only_the_api(self):
        self.full_check()
        self.assertEqual(self.server_only(fail=[["tasks/grouped", "new", 2, 9]]), 1, self.output)
        self.assert_server("old")
        self.assertEqual((self.phase()[0], self.last()["outcome"]), ("went-back", "rolled-back"))
        self.assertEqual([call.split("--pull never ")[1] for call in self.ups()], ["api", "api"])
        self.assertTrue((self.journal / "excluded" / self.commit).exists())
        self.assertEqual(self.server_only(), 1)
        self.assertIn("is not tried again", self.output)

    def test_watch_compares_the_load_with_the_samples_of_all_three_containers(self):
        self.full_check()
        state = json.loads(self.containers.read_text())
        (self.journal / "load.jsonl").write_text(json.dumps({
            "at": time.time() - 3600, "cpuSeconds": -1800,
            "containers": {name: state[name]["id"] for name in ("api", "frontend", "orchestrator-engine")}}) + "\n")
        self.assertEqual(self.server_only(), 0, self.output)
        step = next(step for step in self.last()["steps"] if step["name"] == "Watch: CPU and error rate")
        self.assertEqual(step["outcome"], "succeeded", step)

    def test_watch_checks_the_health_of_the_parts_that_stay(self):
        self.full_check()
        (self.root / "unhealthy").write_text("id-engine:old")
        self.assertEqual(self.server_only(), 1, self.output)
        self.assertIn("orchestrator-engine is not healthy", self.output)
        self.assert_unswitched()

    def test_cleanup_keeps_the_versions_of_the_other_parts(self):
        """After several server-only switches the other parts are older than the version before the live one."""
        self.full_check()
        before, worker = "1" * 40, "2" * 40
        self.environment["WORKER"] = worker
        for name, commit in (("web", "3" * 40), ("engine", "4" * 40)):
            (self.root / f"images/{name}_old").write_text(f"id-{name}:old {commit}\n")
        for commit in (OLD, before, worker, "3" * 40, "4" * 40):
            (self.root / f"images/api_{commit}").write_text(f"id {commit}\n")
            (self.journal / "artifacts" / f"{commit}.json").write_text(json.dumps([["image", f"api:{commit}"]]))
        record = self.journal / "deploy-1/deploy-record.json"
        record.parent.mkdir()
        record.write_text(json.dumps({"toCommit": self.live, "fromCommit": before, "startedAtUtc": "2026-12-20T00:00:00Z",
                                      "steps": [{"name": "Server switch", "outcome": "succeeded"}]}))
        self.assertEqual(self.server_only(), 0, self.output)
        self.assertEqual({path.name[4:] for path in (self.root / "images").glob("api_?????????" + "?" * 31)},
                         {before, worker, "3" * 40, "4" * 40})

    def test_catalog_gets_only_the_two_server_versions(self):
        (self.root / "bin/docker").write_text(DOCKER_STUB)
        self.journal.joinpath("a").mkdir()
        (self.root / "catalog/catalog.json").unlink()
        namespace = self.namespace
        namespace["SOURCE"] = self.root / "source"
        with patch.dict(os.environ, {"STUDIO_DEPLOY_TOKEN": "fixture"}):
            driver = namespace["ServerOnly"](json.loads(self.config.read_text()), self.commit, None)
        driver.journal = self.journal / "a"
        (self.root / "images/new").write_text(f"id-new {self.commit}\n")
        driver.base_images, driver.ids = {"api": "live-image"}, {"api": "new"}
        driver.catalog_before()
        rows = json.loads((self.root / "catalog/catalog.json").read_text())
        self.assertEqual({(row["role"], row["revision"]) for row in rows}, {("studio", LIVE), ("studio", self.commit)})


# Stands in for .NET and for the frontend scripts of the commit. STUB/plan.json maps a test to
# the outcomes of its next runs, or a command to its next exit codes. Everything else passes.
SUITES_STUB = """#!/usr/bin/env -S python3 -I -S
import json, os, sys, time
from pathlib import Path
from xml.sax.saxutils import quoteattr
stub, args = Path(os.environ["STUB"]), sys.argv[1:]
with (stub / "calls").open("a") as calls: calls.write("suites " + " ".join(args) + "\\n")
plan = json.loads((stub / "plan.json").read_text())
def following(name, default):
    planned = plan.get(name) or [default]
    value = planned.pop(0)
    (stub / "plan.json").write_text(json.dumps(plan))
    return value
while (stub / "hold").exists(): time.sleep(0.02)
code = following(" ".join(args[:2]), 0)
if code: sys.exit(code)
def option(name): return args[args.index(name) + 1] if name in args else None
report = os.environ.get("AGENT_STUDIO_GATE_VITEST_REPORT") if args[0] != "test" else option("--results-directory")
if not report or "Tests" not in args[1] and args[1] != "test:ci": sys.exit(0)
frontend = args[0] != "test"
if not frontend and not args[1].startswith("backend.Tests/"): sys.exit(0)
selected = option("--filter")
names = ["opens (x) + y"] if frontend else ["Area.Unstable.One", "Area.Unstable.Two", "Area.Rows.All(n: 1)", "Area.Rows.All(n: 2)"]
if frontend and selected: assert selected == "^opens\\\\ \\\\(x\\\\)\\\\ \\\\+\\\\ y$", selected
if not frontend and "FullyQualifiedName=" in selected:
    names = [name for name in names if name.split("(")[0] == selected.split("=")[-1].rstrip(")")]
outcomes = {name: following(name, "Passed") for name in names}
failed = "Failed" in outcomes.values()
if frontend:
    Path(report).write_text(json.dumps({"testResults": [{"name": str(Path("frontend/src/app/x.spec.ts").resolve()),
        "status": "failed" if failed else "passed", "message": "", "assertionResults": [
            {"fullName": name, "status": outcome.lower()} for name, outcome in outcomes.items()]}]}))
else:
    results = "".join(f'<UnitTestResult executionId="e{i}" testId="t{i}" testName={quoteattr(name)} duration="00:00:01" '
                      f'outcome="{outcome}"/>' for i, (name, outcome) in enumerate(outcomes.items()))
    units = "".join('<UnitTest id="t%d"><TestMethod className="%s" name="%s"/></UnitTest>'
                    % (i, *name.split("(")[0].rsplit(".", 1)) for i, name in enumerate(names))
    count = list(outcomes.values()).count("Failed")
    (Path(report) / option("--logger").split("=")[1]).write_text(
        '<TestRun><Times start="2026-12-27T10:00:00+00:00" finish="2026-12-27T10:00:01+00:00"/>'
        f'<Results>{results}</Results><TestDefinitions>{units}</TestDefinitions>'
        f'<ResultSummary outcome="{"Failed" if failed else "Completed"}"><Counters total="{len(names)}" '
        f'passed="{len(names) - count}" failed="{count}"/></ResultSummary></TestRun>')
sys.exit(1 if failed else 0)
"""


class FullCheckTests(HostFixture):
    """Run the real check process on a simulated gate host."""

    def setUp(self):
        super().setUp()
        for name in ("dotnet", "npm-suites"):
            (self.root / "bin" / name).write_text(SUITES_STUB)
            (self.root / "bin" / name).chmod(0o755)
        (self.root / "source/scripts/npm-frontend.sh").write_text('exec npm-suites "$@"\n')
        self.git("-c", "user.name=t", "-c", "user.email=t@example.invalid", "commit", "-qam", "suites")
        self.commit = self.git("rev-parse", "HEAD")
        subprocess.run(["git", "-C", self.root / "source", "push", "-q", self.root / "gate/source", "HEAD:refs/heads/x"],
                       check=True)
        self.plan({})
        (self.root / "calls").touch()
        self.temporary = self.root / "tmp"
        self.temporary.mkdir()
        environment = patch.dict(os.environ, {"TMPDIR": str(self.temporary), "STUDIO_DEPLOY_TOKEN": "fixture"})
        environment.start()
        self.addCleanup(environment.stop)
        self.checks = self.root / "gate/releases/verification"
        self.namespace = runpy.run_path(str(self.script))["execute"].__globals__
        self.namespace["SOURCE"] = self.root / "source"
        self.driver = self.namespace["Installation"](json.loads(self.config.read_text()), self.commit, False)
        self.driver.previous = LIVE
        self.driver.journal = self.journal
        self.journal.mkdir()
        self.addCleanup(self.end_check)

    def end_check(self):
        (self.root / "hold").unlink(missing_ok=True)
        for lock in self.checks.glob("*/lock"):
            subprocess.run(["flock", lock, "true"], check=True, timeout=30)

    def plan(self, outcomes):
        (self.root / "plan.json").write_text(json.dumps(outcomes))

    def result(self, commit=None):
        return json.loads((self.checks / (commit or self.commit) / "result.json").read_text())

    def saved(self):
        return json.loads((self.journal / "verification.json").read_text())

    def verify(self, reason=None):
        stdout, stderr = io.StringIO(), io.StringIO()
        with redirect_stdout(stdout), redirect_stderr(stderr):
            try:
                return self.driver.verification(reason)
            finally:
                self.stdout, self.stderr = stdout.getvalue(), stderr.getvalue()

    def refused(self, message, reason=None):
        with self.assertRaisesRegex(self.namespace["Refusal"], message):
            self.verify(reason)

    def runs(self):
        """Number of started checks."""
        return self.suites("restore").count("suites restore agent-taskboard.sln")

    def suites(self, text):
        return [call for call in (self.root / "calls").read_text().splitlines()
                if call.startswith("suites ") and text in call]

    def live_result(self, commit=LIVE, tests=("Area.Unstable.One",)):
        path = self.checks / LIVE / "result.json"
        path.parent.mkdir(parents=True)
        path.write_text(json.dumps({"commit": commit, "run": "live", "result": "green-after-repeat",
                                    "failedTests": [{"test": test, "passes": 5} for test in tests]}))

    def test_green_result_and_unchanged_test_selection(self):
        self.assertIsNone(self.verify())
        result = self.result()
        self.assertEqual((result["result"], result["commit"], result["exitCode"], result["failedTests"]),
                         ("green", self.commit, 0, []))
        self.assertTrue(result["startedAtUtc"] <= result["endedAtUtc"])
        self.assertEqual(Path(result["log"]).read_text(), (self.journal / "verification.log").read_text())
        self.assertEqual(list(self.temporary.iterdir()), [], "the scratch directory is removed")
        projects = ["backend.Tests/OrchestratorApi", "backend.Isolated.Tests/OrchestratorApi.Isolated",
                    "runner.Tests/AgentRunner", "task-server.Tests/TaskServer", "orchestrator-engine.Tests/OrchestratorEngine"]
        self.assertEqual([call.split(" --logger")[0] for call in self.suites("suites test ")],
                         [f"suites test {project}.Tests.csproj --no-build --filter {selection}" for project in projects
                          for selection in ("Category!=MachineBound", "FullyQualifiedName~.Architecture.|Category=Guard")])
        self.assertEqual(self.suites("suites run "), ["suites run build", *["suites run test:ci"] * 3, "suites run lint"])

    def test_result_is_read_after_five_minutes_without_a_connection(self):
        (self.root / "hold").touch()

        def while_waiting():
            if not (self.root / "down").exists():
                self.lost_at = self.now
                (self.root / "down").touch()
                (self.root / "hold").unlink()
            elif self.now - self.lost_at >= 300:
                (self.root / "down").unlink()
                self.while_waiting = lambda: None

        self.while_waiting = while_waiting
        self.assertIsNone(self.verify())
        self.assertGreaterEqual(self.now - self.lost_at, 300)
        self.assertEqual(self.runs(), 1)
        self.assertEqual(self.stderr.count("did not answer, the check goes on"), 1)

    def test_lost_start_does_not_start_twice(self):
        (self.root / "lost/start-after").write_text("*studio-deploy-check.py*start*")
        self.assertIsNone(self.verify())
        self.assertEqual(list((self.root / "lost").iterdir()), [])
        self.assertEqual(self.runs(), 1)

    def test_one_test_passes_five_of_five(self):
        self.plan({"Area.Unstable.One": ["Failed"]})
        self.assertIn("Area.Unstable.One (5 of 5)", self.verify())
        self.assertEqual(self.result()["result"], "green-after-repeat")
        self.assertEqual(self.result()["failedTests"], [
            {"suite": "backend.Tests/OrchestratorApi.Tests.csproj", "test": "Area.Unstable.One",
             "cases": ["Area.Unstable.One"], "passes": 5}])
        self.assertEqual(self.saved()["repeatedTests"], ["Area.Unstable.One"])
        repeated = self.suites("FullyQualifiedName=Area.Unstable.One")
        self.assertEqual(len(repeated), 5)
        self.assertIn("--no-build --filter (Category!=MachineBound)&(FullyQualifiedName=Area.Unstable.One)", repeated[0])
        self.assertEqual(len(self.suites("suites build ")), 1, "the repetitions use the same build")
        self.assertIn("No full check of the live version", self.stdout)

    def test_one_test_passes_four_of_five(self):
        self.plan({"Area.Unstable.One": ["Failed", "Passed", "Passed", "Failed"]})
        self.refused(r"verification red: .*Area.Unstable.One \(4 of 5\)")
        self.assertEqual((self.result()["result"], self.saved()["repeatedTests"]), ("red", ["Area.Unstable.One"]))
        # The result of a commit stays. The manual chain can accept it without another full check.
        self.assertIn("rerun evidence", self.verify("rerun evidence"))
        self.assertEqual(self.runs(), 1)

    def test_repetition_without_the_test_is_not_a_pass(self):
        self.plan({"Area.Unstable.One": ["Failed", *["NotExecuted"] * 5]})
        self.refused(r"0 of 5")

    def test_frontend_test_is_repeated_in_its_order(self):
        # It passes in the regular order and fails with the first shuffle seed.
        self.plan({"opens (x) + y": ["Passed", "Failed"]})
        self.assertIn("app/x.spec.ts > opens (x) + y (5 of 5)", self.verify())
        self.assertEqual(self.result()["failedTests"][0]["suite"], "frontend shuffle seed 17")
        self.assertEqual(len(self.suites("run test:ci -- --include app/x.spec.ts --filter ^opens")), 5)

    def test_four_failed_tests_are_not_repeated(self):
        self.plan({name: ["Failed"] for name in ("Area.Unstable.One", "Area.Unstable.Two", "Area.Rows.All(n: 1)",
                                                 "Area.Rows.All(n: 2)")})
        self.refused("verification red: 4 tests failed")
        self.assertEqual(self.suites("FullyQualifiedName="), [])
        self.assertEqual([test["cases"] for test in self.result()["failedTests"]][-1],
                         ["Area.Rows.All(n: 1)", "Area.Rows.All(n: 2)"])

    def test_failed_lint_build_and_guard_are_red(self):
        guards = "test runner.Tests/AgentRunner.Tests.csproj"
        for outcomes, name in (({"run lint": [1]}, "frontend lint"), ({"build agent-taskboard.sln": [1]}, ".NET build"),
                               ({guards: [0, 1]}, "guards")):
            with self.subTest(name=name):
                self.plan({"opens (x) + y": ["Failed"], **outcomes})
                shutil.rmtree(self.checks, ignore_errors=True)
                self.refused(f"verification red: .*{name} failed")
                self.assertEqual(self.suites("--include"), [])
                if name == "guards":
                    self.assertIn("exception", self.verify("exception"))
                else:
                    self.refused("verification red", "exception")

    def test_suite_that_names_no_test_is_red(self):
        self.plan({"test backend.Tests/OrchestratorApi.Tests.csproj": [1]})
        self.refused("without a complete list of failed tests")

    def test_same_test_in_the_live_version_is_red(self):
        self.live_result()
        self.plan({"Area.Unstable.One": ["Failed"]})
        self.refused("verification red: failed in the live version aaaaaaaaa too: Area.Unstable.One")
        self.assertEqual((self.saved()["result"], self.saved()["repeatedTests"]), ("red", ["Area.Unstable.One"]))

    def test_other_test_in_the_live_version_is_green(self):
        self.live_result(tests=("Area.Unstable.Two",))
        self.plan({"Area.Unstable.One": ["Failed"]})
        self.assertIn("green after repetition", self.verify())

    def test_memory_end_gets_one_new_run(self):
        backend = "test backend.Tests/OrchestratorApi.Tests.csproj"
        self.plan({backend: [137]})
        self.assertIsNone(self.verify())
        self.assertEqual(self.runs(), 2)
        self.assertIn("the memory ended during backend.Tests", self.stderr)
        self.assertTrue((self.journal / "verification-rerun.log").exists())

    def test_second_memory_end_stops_without_a_result(self):
        # The guards use the same command, so every other exit code belongs to the suite.
        self.plan({"test backend.Tests/OrchestratorApi.Tests.csproj": [137, 0, 137]})
        self.refused("verification has no result: the memory ended", "exception")
        self.assertEqual((self.result()["result"], self.saved()["result"], self.runs()), ("no-result", "no-result", 2))

    def test_killed_check_gets_one_new_run(self):
        (self.root / "hold").touch()

        def while_waiting():
            run = json.loads((self.checks / self.commit / "run.json").read_text())
            if "group" in run:
                self.while_waiting = lambda: None
                pids = subprocess.run(["pgrep", "-f", f"studio-deploy-check.py run {self.checks / self.commit}"],
                                      text=True, capture_output=True, check=True).stdout.split()
                for pid in pids:
                    os.kill(int(pid), signal.SIGKILL)
                self.group = run["group"]
                (self.root / "hold").unlink()

        self.while_waiting = while_waiting
        self.assertIsNone(self.verify())
        self.assertIn("the check process ended without a result", self.stderr)
        self.assertEqual(self.result()["result"], "green")
        self.assertEqual(list(self.temporary.iterdir()), [], "the new run removes the scratch directory of the old one")
        with self.assertRaises(ProcessLookupError):
            os.killpg(self.group, 0)

    def test_gate_down_until_the_limit_has_no_result(self):
        self.while_waiting = lambda: (self.root / "down").touch()
        (self.root / "hold").touch()
        started = self.now
        self.refused("verification has no result: gate-host did not answer for 10 minutes")
        self.assertIn("gate-host did not answer until the time limit", self.stderr)
        self.assertEqual(self.now - started, 6300 + 600)

    def test_time_limit_ends_the_check(self):
        self.namespace["CHECK_SECONDS"] = 1
        self.namespace["CHECK_MARGIN"] = 6000
        (self.root / "hold").touch()
        self.refused("the time limit of 0 minutes ended the check")
        self.assertEqual(list(self.temporary.iterdir()), [])

    def test_second_start_joins_the_running_check(self):
        (self.root / "hold").touch()
        directory = self.checks / self.commit
        first = self.driver.start_check(directory, "first")
        second = self.driver.start_check(directory, "second")
        self.assertEqual((first["run"], second["run"], second["state"]), ("first", "first", "running"))
        self.assertEqual([path.name for path in directory.glob("run-*")], ["run-first"])
        (self.root / "hold").unlink()
        self.assertIsNone(self.verify())
        self.assertEqual((self.result()["run"], self.runs()), ("first", 1))

    def test_result_of_another_commit_is_refused(self):
        self.live_result(commit=PREVIOUS)
        self.plan({"Area.Unstable.One": ["Failed"]})
        self.refused(f"result.json .* another commit than {LIVE}", "exception")
        result = self.checks / self.commit / "result.json"
        result.write_text(json.dumps({**self.result(), "commit": PREVIOUS, "result": "green"}))
        self.refused(f"result.json .* another commit than {self.commit}", "exception")

    def test_preparation_records_the_repeated_test(self):
        (self.root / "bin/dotnet").write_text(
            '#!/bin/sh\n[ "$1" != publish ] || exec "$STUB/bin/publish" "$@"\nexec npm-suites "$@"\n')
        (self.root / "bin/publish").write_text(DOTNET_STUB)
        (self.root / "bin/publish").chmod(0o755)
        os.environ["TARGET"] = self.commit
        self.plan({"Area.Unstable.One": ["Failed"]})
        code, prepared, stderr = self.prepare()
        self.assertEqual(code, 0, stderr)
        self.assertEqual(prepared["verification"], {"result": "green-after-repeat", "repeatedTests": ["Area.Unstable.One"]})
        self.assertIn("Area.Unstable.One", prepared["note"])
        self.assertIn(["verification", None], json.loads((self.journal / "artifacts" / f"{self.commit}.json").read_text()))
        # Another version became live after the preparation, and the same test failed there.
        self.driver.use_prepared(prepared["id"])
        self.assertIn("Area.Unstable.One", self.verify())
        self.live_result()
        self.driver.prepared["liveCommit"] = PREVIOUS
        self.refused("verification red: failed in the live version")

    def test_cleanup_keeps_a_running_check(self):
        (self.root / "hold").touch()
        directory = self.checks / self.commit
        self.driver.start_check(directory, "first")
        remove = self.namespace["Preparation"].remove
        with self.assertRaises(self.namespace["Refusal"]):
            remove(self.driver, "verification", None, self.commit)
        self.assertTrue(directory.exists())
        self.end_check()
        remove(self.driver, "verification", None, self.commit)
        self.assertFalse(directory.exists())


class HttpRepeatTests(unittest.TestCase):
    def setUp(self):
        self.namespace = runpy.run_path(str(SCRIPTS / "studio-deploy"))
        self.driver = self.namespace["Installation"].__new__(self.namespace["Installation"])
        self.driver.origin, self.driver.token = "https://studio.example.invalid", "fixture"
        self.driver.http = Mock()
        self.now = 0.0

        def sleep(seconds):
            self.now += seconds

        for replaced in (patch("time.sleep", side_effect=sleep), patch("time.monotonic", side_effect=lambda: self.now),
                         redirect_stderr(io.StringIO())):
            if hasattr(replaced, "start"):
                replaced.start()
                self.addCleanup(replaced.stop)
            else:
                replaced.__enter__()
                self.addCleanup(replaced.__exit__, None, None, None)

    def http_error(self, code):
        error = HTTPError("https://studio.example.invalid", code, "fixture", {}, io.BytesIO())
        self.addCleanup(error.close)
        return error

    def test_one_failed_read_is_repeated(self):
        for failure in (URLError("reset"), TimeoutError("timed out"), self.http_error(502)):
            with self.subTest(failure=failure):
                held, state = '{"gateBusy": false}', '{"pushWait": null, "batches": []}'
                self.driver.config = {"project": "Studio"}
                for answers in ([failure, held, state], [held, failure, state]):
                    answers = [io.StringIO(answer) if isinstance(answer, str) else answer for answer in answers]
                    self.driver.http.open = Mock(side_effect=answers)
                    self.assertTrue(self.driver.gate_is_quiet())
                    self.assertEqual(self.driver.http.open.call_count, 3)

    def test_refusal_and_change_are_not_repeated(self):
        for failure, post in ((self.http_error(403), False), (URLError("reset"), True)):
            with self.subTest(post=post):
                self.driver.http.open = Mock(side_effect=failure)
                with self.assertRaises(URLError):
                    self.driver.api("/api/fixture", post=post)
                self.assertEqual(self.driver.http.open.call_count, 1)

    def test_ten_minutes_end_with_the_host(self):
        self.driver.http.open = Mock(side_effect=URLError("unreachable"))
        with self.assertRaisesRegex(self.namespace["Abort"], "studio.example.invalid did not answer for 10 minutes"):
            self.driver.api("/api/fixture")
        self.assertEqual(self.now, 600)


class ApprovalHelperTests(unittest.TestCase):
    COMMIT = "0123456789abcdef0123456789abcdef01234567"

    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        # A caller-owned directory replaces the root-owned ancestors, which a test user cannot create.
        self.root = Path(scratch.name).resolve()
        self.publish = self.root / "builds" / self.COMMIT
        self.approvals = self.root / "approvals"
        self.publish.mkdir(parents=True, mode=0o755)
        self.approvals.mkdir()
        self.release = f"20261227T120000Z-v0.9.5-{self.COMMIT[:9]}"
        for name, content in (("COMMIT", self.COMMIT), ("release-id", self.release), ("agent-host.dll", "binary")):
            (self.publish / name).write_text(content + "\n")
            (self.publish / name).chmod(0o644)
        config = self.root / "config.json"
        config.write_text(json.dumps({"studio": {"runnerBuildRoot": str(self.root / "builds"),
                                                 "runnerApprovals": str(self.approvals)}}))
        deployer = self.root / "agent-runner-deploy"
        deployer.write_text(f"#!/bin/sh\necho \"$*\" >> {self.root}/calls\necho {'5' * 64}\n")
        deployer.chmod(0o755)
        self.cgroup = self.root / "cgroup"
        self.enter(f"/system.slice/system-studio.slice/studio-deploy-prepare@{self.COMMIT}.service")
        self.approver = runpy.run_path(str(SCRIPTS / "studio-deploy-approve"))["approve"]
        self.namespace = self.approver.__globals__
        self.protected = Mock()
        self.namespace.update(CONFIG=config, DEPLOYER=str(deployer), CGROUP=self.cgroup, ROOT_UID=0)
        self.real_protected, self.namespace["protected"] = self.namespace["protected"], self.protected
        self.uid = os.getuid() or 1

    def enter(self, path):
        self.cgroup.write_text(f"0::{path}\n")

    def approve(self, commit=None):
        # Ancestors such as /tmp are writable for everybody. Only the build root is under test.
        parents = {str(path) for path in self.root.parents} | {str(self.root)}
        real = Path.lstat

        def lstat(path):
            info = real(path)
            if str(path) in parents:
                return SimpleNamespace(st_uid=0, st_mode=0o040755)
            return SimpleNamespace(st_uid=self.uid if info.st_uid == os.getuid() else info.st_uid, st_mode=info.st_mode)

        with patch.object(Path, "lstat", lstat):
            return self.approver(commit or self.COMMIT, self.uid)

    def test_approves_the_build_of_its_unit_once(self):
        approval = self.approve()
        self.assertEqual(approval.name, self.release + ".sha256")
        self.assertEqual(approval.read_text(), "5" * 64 + "\n")
        self.assertEqual((approval.stat().st_mode & 0o777, approval.stat().st_nlink), (0o644, 1))
        self.assertEqual((self.root / "calls").read_text(), f"--release-digest {self.publish}\n")
        self.assertEqual(self.approve(), approval)
        approval.write_text("6" * 64 + "\n")
        self.refused("approves other content")
        self.assertEqual([call.args[0] for call in self.protected.call_args_list[:2]],
                         [self.namespace["CONFIG"], self.approvals])

    def refused(self, reason, commit=None):
        with self.assertRaisesRegex(ValueError, reason):
            self.approve(commit)

    def test_refuses_every_other_caller(self):
        for path in ("/user.slice/user-1000.slice/session-1.scope", "/system.slice/ssh.service",
                     f"/user.slice/user@1000.service/app.slice/studio-deploy-prepare@{self.COMMIT}.service",
                     f"/system.slice/studio-deploy-prepare@{'a' * 40}.service"):
            with self.subTest(path=path):
                self.enter(path)
                self.refused("can approve its own build")
        self.assertEqual(list(self.approvals.iterdir()), [])

    def test_refuses_a_foreign_release(self):
        cases = (
            ("another commit", lambda: (self.publish / "COMMIT").write_text("a" * 40)),
            ("does not name this commit", lambda: (self.publish / "release-id").write_text("../x")),
            ("another account", lambda: (self.publish / "agent-host.dll").chmod(0o666)),
            ("not a file or directory", lambda: (self.publish / "link").symlink_to("/etc/passwd")),
        )
        for reason, change in cases:
            with self.subTest(reason=reason):
                self.setUp()
                change()
                self.refused(reason)
                self.assertEqual(list(self.approvals.iterdir()), [])
        self.refused("full lowercase commit", commit="../etc")

    def test_configuration_must_belong_to_root(self):
        self.namespace["ROOT_UID"] = os.getuid() + 1
        with self.assertRaisesRegex(ValueError, "must belong to root"):
            self.real_protected(self.namespace["CONFIG"])


if __name__ == "__main__":
    unittest.main()
