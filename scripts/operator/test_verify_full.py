import errno
import json
import os
from pathlib import Path
import shutil
import signal
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

import verify_full


ROOT = Path(__file__).resolve().parents[2]
ENTRY_POINT = ROOT / "scripts/operator/fastpath-verify-full.sh"
FAKE_TOOL = r"""#!/usr/bin/env python3
import json
import os
from pathlib import Path
import signal
import sys
import time

args = sys.argv[1:]
mode = os.environ["VERIFY_FIXTURE"]
if Path(sys.argv[0]).name == "corepack":
    if "test:ci" in args:
        failed = mode == "frontend-red" and os.environ["FRONTEND_TEST_SEED"] == "1110"
        status = "failed" if failed else "passed"
        if failed:
            print(" FAIL  sample.spec.ts > assertion", flush=True)
        print("Application bundle generation complete. [0.032 seconds]", flush=True)
        print("   Duration  15ms (tests 8ms)", flush=True)
        path = Path(os.environ["AGENT_STUDIO_GATE_VITEST_REPORT"])
        path.write_text(json.dumps({
            "numTotalTests": 1, "numPassedTests": int(not failed), "numFailedTests": int(failed),
            "numPendingTests": 0, "numTodoTests": 0, "success": not failed,
            "testResults": [{"status": status, "assertionResults": [{"status": status}]}],
        }))
        sys.exit(int(failed))
    sys.exit(0)

if args[0] != "test":
    sys.exit(0)

backend = "--blame-hang-timeout" in args
failed = backend and mode == "red"
aborted = backend and mode == "aborted"
empty = backend and mode == "empty"
pending = int(backend and mode == "pending")
in_progress = int(backend and mode == "in-progress")
if backend and mode == "missing":
    sys.exit(0)
if failed:
    print("[xUnit.net 00:00:00.01]     Sample.Backend.B [FAIL]", flush=True)
if backend and mode == "interrupt":
    print("fixture interrupted before VSTest completed", flush=True)
    os.kill(os.getppid(), signal.SIGTERM)
    time.sleep(3)
if aborted:
    print("Test Run Aborted.", flush=True)
outcome = "Aborted" if aborted else "Failed" if failed else "Completed"
cases = "" if empty else f'''
    <UnitTestResult executionId="1" testId="a" testName="Sample.Backend.A"
        outcome="Passed" duration="00:01:00.0000000" startTime="2026-11-29T10:00:00Z" endTime="2026-11-29T10:01:00Z" />
    <UnitTestResult executionId="2" testId="b" testName="Sample.Backend.B"
        outcome="{'Failed' if failed else 'Passed'}" duration="00:01:00.0000000"
        startTime="2026-11-29T10:00:00Z" endTime="2026-11-29T10:01:00Z" />
'''
run_info = (
    '<RunInfos><RunInfo outcome="Error"><Text>[xUnit.net 00:00:00.01]     Sample.Backend.B [FAIL]</Text>'
    '</RunInfo></RunInfos>' if failed else ""
)
stuff = Path(args[args.index("--results-directory") + 1])
report = stuff / "results.trx"
report.write_text(f'''<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Times start="2026-11-29T10:00:00Z" finish="2026-11-29T10:01:00Z" />
  <Results>{cases}</Results>
  <TestDefinitions>
    <UnitTest id="a"><TestMethod className="Sample.Backend" /></UnitTest>
    <UnitTest id="b"><TestMethod className="Sample.Backend" /></UnitTest>
  </TestDefinitions>
  <ResultSummary outcome="{outcome}">
    <Counters total="{0 if empty else 2}" passed="{0 if empty else 1 if failed else 2}"
        failed="{int(failed)}" pending="{pending}" inProgress="{in_progress}" />
    {run_info}
  </ResultSummary>
</TestRun>''')
print(f"Results File: {report}", flush=True)
sys.exit(int(failed or aborted))
"""


class VerifyFullTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.repo = self.root / "candidate"
        scripts = self.repo / "scripts"
        scripts.mkdir(parents=True)
        (self.repo / "frontend").mkdir()
        (self.repo / "frontend/.gitkeep").touch()
        shutil.copy(ROOT / "scripts/npm-frontend.sh", scripts)
        self.git("init", "-q")
        self.git("add", ".")
        self.git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.test", "commit", "-qm", "Candidate")
        self.commit = self.git("rev-parse", "HEAD")
        self.tools = self.root / "bin"
        self.tools.mkdir()
        tool = self.tools / "dotnet"
        tool.write_text(FAKE_TOOL)
        tool.chmod(0o700)
        (self.tools / "corepack").symlink_to(tool)

    def git(self, *args):
        return subprocess.check_output(("git", "-C", self.repo, *args), text=True).strip()

    def run_gate(self, mode, expected_code, expected_status):
        output = self.root / "evidence"
        before = set(output.glob("*/receipt.json"))
        proc = subprocess.run((ENTRY_POINT, self.commit, output), cwd=self.repo,
                              env={**os.environ, "PATH": f"{self.tools}:{os.environ['PATH']}", "VERIFY_FIXTURE": mode},
                              text=True, capture_output=True, timeout=45)
        self.assertEqual(proc.returncode, expected_code, proc.stdout + proc.stderr)
        path, = set(output.glob("*/receipt.json")) - before
        receipt = json.loads(path.read_text())
        self.assertEqual(receipt["status"], expected_status)
        self.assertEqual(receipt["exitCode"], expected_code)
        self.assertEqual(receipt["candidate"], {"commit": self.commit, "tree": self.git("rev-parse", "HEAD^{tree}")})
        log = (path.parent / receipt["log"]).read_text()
        self.assertEqual(log, proc.stdout)
        self.assertIn(f"=== DONE {receipt['finishedAtUtc']} status={expected_status} rc={expected_code} "
                      f"duration={receipt['wallSeconds']}s", log)
        for step in receipt["steps"]:
            self.assertIn(f"=== STEP {step['name']} start {step['startedAtUtc']}", log)
            self.assertIn(f"=== STEP {step['name']} rc={step['exitCode']} duration={step['wallSeconds']}s", log)
        return receipt, path.parent

    def test_green_keeps_reports_and_uses_elapsed_gate_wall_time(self):
        receipt, evidence = self.run_gate("green", 0, "green")
        self.assertIsNone(receipt["firstFailure"])
        self.assertEqual(receipt["plannedSteps"], [step["name"] for step in receipt["steps"]])
        self.assertTrue(receipt["hostAtStart"]["affinityCpus"])
        self.assertIsNotNone(receipt["hostAtFinish"]["loadAverage"])
        frontend = [step for step in receipt["steps"] if "order" in step]
        self.assertEqual([step["order"] for step in frontend], ["default", 3641, 1110])
        for step in frontend:
            self.assertEqual((step["bundleSeconds"], step["runnerSeconds"]), (0.032, 0.015))
            self.assertTrue((evidence / step["report"]).exists())
        dotnet = [step for step in receipt["steps"] if "timing" in step]
        self.assertEqual(len(dotnet), 5)
        timing = json.loads((evidence / dotnet[0]["timing"]).read_text())
        self.assertEqual(timing["perClassSeconds"], {"Sample.Backend": 120})
        self.assertEqual([item["testId"] for item in timing["cases"]], ["a", "b"])
        self.assertEqual(timing["total"]["wallSeconds"], 60)
        self.assertLess(timing["total"]["wallSeconds"], timing["total"]["sumSeconds"])
        self.assertLess(receipt["wallSeconds"], sum(step["total"]["wallSeconds"] for step in dotnet))
        self.run_gate("green", 0, "green")

    def test_red_records_assertion_before_process_exit_and_runs_remaining_steps(self):
        receipt, _ = self.run_gate("red", 1, "red")
        self.assertEqual(receipt["firstFailure"]["step"], "test-backend")
        self.assertEqual(receipt["firstFailure"]["source"], "output")
        self.assertIn("Sample.Backend.B [FAIL]", receipt["firstFailure"]["message"])
        self.assertLess(receipt["firstFailure"]["elapsedSeconds"], receipt["wallSeconds"])
        self.assertEqual(receipt["steps"][-1]["name"], "guards-TaskServer.Tests")

    def test_seeded_frontend_assertion_is_red_and_keeps_the_report(self):
        receipt, evidence = self.run_gate("frontend-red", 1, "red")
        self.assertEqual(receipt["firstFailure"]["step"], "test-frontend-shuffle-1110")
        step = next(step for step in receipt["steps"] if step.get("order") == 1110)
        self.assertEqual(step["total"]["failed"], 1)
        self.assertEqual(step["status"], "red")
        self.assertTrue((evidence / step["report"]).exists())

    def test_interrupted_attempt_reports_signal_and_stops(self):
        receipt, _ = self.run_gate("interrupt", 143, "incomplete")
        self.assertEqual(receipt["incompleteReason"], "Received SIGTERM.")
        self.assertEqual(receipt["steps"][-1]["name"], "test-backend")
        self.assertEqual(receipt["steps"][-1]["status"], "incomplete")

    def make_attempt(self):
        directory = Path(tempfile.mkdtemp(dir=self.root))
        log = self.enterContext((directory / "attempt.log").open("w+", buffering=1))
        step = verify_full.Step("fixture", (sys.executable, "-c", "pass"))
        self.enterContext(patch.object(verify_full, "plan", return_value=[step]))
        return verify_full.Attempt(self.repo, directory, self.commit, self.git("rev-parse", "HEAD^{tree}"), log)

    def test_terminal_log_write_failure_preserves_incomplete_checkpoint(self):
        attempt = self.make_attempt()
        write = attempt.log.write

        def fail_on_done(line):
            if line.startswith("=== DONE "):
                write(line[:10])
                raise OSError(errno.ENOSPC, "Fixture log is full")
            return write(line)

        with patch.object(attempt.log, "write", side_effect=fail_on_done):
            with self.assertRaisesRegex(OSError, "Fixture log is full"):
                attempt.run(self.commit)

        receipt = json.loads((attempt.directory / "receipt.json").read_text())
        self.assertEqual(receipt["status"], "incomplete")
        self.assertIsNone(receipt["finishedAtUtc"])
        self.assertIsNone(receipt["exitCode"])
        self.assertEqual(receipt["steps"][0]["status"], "green")
        self.assertNotIn("=== DONE ", Path(attempt.log.name).read_text())

    def test_terminal_receipt_replace_failure_leaves_no_done_record(self):
        attempt = self.make_attempt()
        replace = Path.replace

        def fail_final_replace(source, target):
            if target.name == "receipt.json" and json.loads(source.read_text())["finishedAtUtc"]:
                raise OSError(errno.ENOSPC, "Fixture terminal replace failed")
            return replace(source, target)

        with patch.object(Path, "replace", autospec=True, side_effect=fail_final_replace):
            with self.assertRaisesRegex(OSError, "Fixture terminal replace failed"):
                attempt.run(self.commit)

        receipt = json.loads((attempt.directory / "receipt.json").read_text())
        self.assertEqual(receipt["status"], "incomplete")
        self.assertIsNone(receipt["finishedAtUtc"])
        self.assertEqual(receipt["steps"][0]["status"], "green")
        self.assertNotIn("=== DONE ", Path(attempt.log.name).read_text())

    def test_signal_during_terminal_publication_controls_receipt_log_and_exit(self):
        for surface in ("log", "receipt", "receipt-with-failed-retry"):
            with self.subTest(surface=surface):
                attempt = self.make_attempt()
                previous = signal.signal(signal.SIGTERM, attempt.interrupt)
                self.addCleanup(signal.signal, signal.SIGTERM, previous)
                write = attempt.log.write
                replace = Path.replace

                def interrupt_during_log(line):
                    if "=== DONE " in line and "status=green" in line:
                        signal.raise_signal(signal.SIGTERM)
                    return write(line)

                def interrupt_during_replace(source, target):
                    if target.name == "receipt.json" and surface == "receipt-with-failed-retry":
                        if json.loads(source.read_text())["exitCode"] == 143:
                            raise OSError(errno.ENOSPC, "Fixture interrupted receipt replace failed")
                    result = replace(source, target)
                    if target.name == "receipt.json" and json.loads(target.read_text())["status"] == "green":
                        signal.raise_signal(signal.SIGTERM)
                    return result

                if surface == "log":
                    mock = patch.object(attempt.log, "write", side_effect=interrupt_during_log)
                else:
                    mock = patch.object(Path, "replace", autospec=True, side_effect=interrupt_during_replace)
                with mock:
                    self.assertEqual(attempt.run(self.commit), 143)

                receipt = json.loads((attempt.directory / "receipt.json").read_text())
                self.assertEqual(receipt["status"], "incomplete")
                log = Path(attempt.log.name).read_text()
                if surface == "receipt-with-failed-retry":
                    self.assertIsNone(receipt["exitCode"])
                    self.assertIsNone(receipt["finishedAtUtc"])
                    self.assertNotIn("=== DONE ", log)
                    continue
                self.assertEqual(receipt["exitCode"], 143)
                self.assertEqual(receipt["firstFailure"]["message"], "Received SIGTERM.")
                self.assertIn(f"=== DONE {receipt['finishedAtUtc']} status=incomplete rc=143", log)
                self.assertEqual(log.count("=== DONE "), 1)

    def test_signal_with_failed_checkpoint_link_exits_with_signal_code(self):
        attempt = self.make_attempt()
        previous = signal.signal(signal.SIGTERM, attempt.interrupt)
        self.addCleanup(signal.signal, signal.SIGTERM, previous)

        def fail_link(path, target):
            signal.raise_signal(signal.SIGTERM)
            raise OSError(errno.EPERM, "Fixture link failed")

        with patch.object(Path, "hardlink_to", autospec=True, side_effect=fail_link):
            self.assertEqual(attempt.run(self.commit), 143)

        receipt = json.loads((attempt.directory / "receipt.json").read_text())
        self.assertEqual(receipt["status"], "incomplete")
        self.assertNotIn("=== DONE ", Path(attempt.log.name).read_text())

    def test_late_signal_with_failed_restore_preserves_incomplete_checkpoint(self):
        for rollback in ("republish", "withdraw", "overwrite", "retain-checkpoint"):
            with self.subTest(rollback=rollback):
                attempt = self.make_attempt()
                previous = signal.signal(signal.SIGTERM, attempt.interrupt)
                self.addCleanup(signal.signal, signal.SIGTERM, previous)
                replace = Path.replace
                unlink = Path.unlink
                copyfile = shutil.copyfile

                def interrupt_then_fail_restore(source, target):
                    if source.name == "receipt.checkpoint":
                        raise OSError(errno.EIO, "Fixture restore failed")
                    if rollback != "republish" and attempt.interruption and source.name == "receipt.tmp":
                        raise OSError(errno.EIO, "Fixture checkpoint copy publication failed")
                    result = replace(source, target)
                    if target.name == "receipt.json" and json.loads(target.read_text())["status"] == "green":
                        signal.raise_signal(signal.SIGTERM)
                    return result

                def withdraw_receipt(path, *args, **kwargs):
                    if rollback in ("overwrite", "retain-checkpoint") and path.name == "receipt.json":
                        raise OSError(errno.EIO, "Fixture receipt withdrawal failed")
                    return unlink(path, *args, **kwargs)

                def copy_checkpoint(source, target):
                    if rollback == "retain-checkpoint" and target.name == "receipt.json":
                        raise OSError(errno.EIO, "Fixture in-place restore failed")
                    return copyfile(source, target)

                with (
                    patch.object(Path, "replace", autospec=True, side_effect=interrupt_then_fail_restore),
                    patch.object(Path, "unlink", autospec=True, side_effect=withdraw_receipt),
                    patch.object(shutil, "copyfile", side_effect=copy_checkpoint) as copy,
                ):
                    self.assertEqual(attempt.run(self.commit), 143)

                receipt_path = attempt.directory / "receipt.json"
                backup = attempt.directory / "receipt.checkpoint"
                if rollback in ("overwrite", "retain-checkpoint"):
                    copy.assert_called_with(backup, receipt_path)
                self.assertEqual(receipt_path.exists(), rollback != "withdraw")
                self.assertEqual(backup.exists(), rollback != "republish")
                checkpoints = [receipt_path] if rollback in ("republish", "overwrite") else []
                if backup.exists():
                    checkpoints.append(backup)
                for checkpoint in checkpoints:
                    receipt = json.loads(checkpoint.read_text())
                    self.assertEqual(receipt["status"], "incomplete")
                    self.assertIsNone(receipt["exitCode"])
                    self.assertIsNone(receipt["finishedAtUtc"])
                    self.assertEqual(receipt["steps"][0]["status"], "green")
                self.assertFalse((attempt.directory / "receipt.tmp").exists())
                self.assertNotIn("=== DONE ", Path(attempt.log.name).read_text())

    def test_signal_during_final_host_sample_controls_receipt_log_and_exit(self):
        attempt = self.make_attempt()
        previous = signal.signal(signal.SIGTERM, attempt.interrupt)
        self.addCleanup(signal.signal, signal.SIGTERM, previous)
        sample = verify_full.host_sample

        def interrupt_during_sample():
            signal.raise_signal(signal.SIGTERM)
            return sample()

        with patch.object(verify_full, "host_sample", side_effect=interrupt_during_sample):
            self.assertEqual(attempt.run(self.commit), 143)

        receipt = json.loads((attempt.directory / "receipt.json").read_text())
        self.assertEqual(receipt["status"], "incomplete")
        self.assertEqual(receipt["exitCode"], 143)
        self.assertEqual(receipt["incompleteReason"], "Received SIGTERM.")
        self.assertEqual(receipt["firstFailure"]["message"], "Received SIGTERM.")
        self.assertIn(f"=== DONE {receipt['finishedAtUtc']} status=incomplete rc=143",
                      Path(attempt.log.name).read_text())

    def test_invalid_test_evidence_is_incomplete(self):
        for mode in ("empty", "missing", "aborted", "pending", "in-progress"):
            with self.subTest(mode=mode):
                receipt, _ = self.run_gate(mode, 2, "incomplete")
                step = next(step for step in receipt["steps"] if step["name"] == "test-backend")
                self.assertEqual(step["status"], "incomplete")
                if mode == "aborted":
                    self.assertEqual(step["total"]["tests"], 2)
                    self.assertIn("Test Run Aborted", receipt["firstFailure"]["message"])

    def test_dirty_candidate_cannot_produce_a_green_receipt(self):
        (self.repo / "scripts/npm-frontend.sh").write_text("dirty")
        receipt, _ = self.run_gate("green", 2, "incomplete")
        self.assertEqual(receipt["steps"], [])
        self.assertIn("tracked changes", receipt["incompleteReason"])


if __name__ == "__main__":
    unittest.main()
