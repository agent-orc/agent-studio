"""Exercise the CLI against read-only fixtures, without host access."""

import hashlib
import json
from pathlib import Path
import runpy
import shutil
import subprocess
import tempfile
import unittest
from unittest.mock import Mock


SCRIPTS = Path(__file__).resolve().parents[1]
FIXTURE = Path(__file__).with_name("studio-deploy.fixture.json")
STEPS = [
    "Builds", "Full verification", "Review image", "Runtime compatibility catalog before the switch",
    "Switch window", "Idle integration lane", "Preflight on production data", "Compose override",
    "Server switch", "Agent host install", "Catalog after the host install", "Review host rollout",
    "Catalog after the rollout",
]


class DeployDryRunTests(unittest.TestCase):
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

    def test_all_steps_and_no_writes(self):
        result = self.invoke("--dry-run")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(result.stdout.splitlines()[:13],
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
