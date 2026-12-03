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
import verify_full_capacity
from verify_full_capacity import Capacity


ROOT = Path(__file__).resolve().parents[2]
ENTRY_POINT = ROOT / "scripts/operator/fastpath-verify-full.sh"
FAKE_TOOL = r"""#!/usr/bin/env python3
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import time

args = sys.argv[1:]
mode = os.environ["VERIFY_FIXTURE"]
if mode in ("matched", "matched-red") and ("build" in args or "--blame-hang-timeout" in args):
    time.sleep(0.35)
if Path(sys.argv[0]).name == "corepack":
    if "build" in args and mode == "parallel-interrupt":
        (Path(os.environ["VERIFY_FIXTURE_ROOT"]) / "frontend-ready").touch()
        print("fixture frontend is running", flush=True)
        time.sleep(20)
    if "test:ci" in args:
        failed = mode == "frontend-red" and os.environ["FRONTEND_TEST_SEED"] == "1110"
        status = "failed" if failed else "passed"
        if failed:
            print(" FAIL  sample.spec.ts > assertion", flush=True)
        print("Application bundle generation complete. [0.032 seconds]", flush=True)
        print("   Duration  15ms (tests 8ms)", flush=True)
        if mode == "frontend-missing" and os.environ["FRONTEND_TEST_SEED"] == "1110":
            sys.exit(0)
        path = Path(os.environ["AGENT_STUDIO_GATE_VITEST_REPORT"])
        start_time = time.time_ns() // 1_000_000
        if mode == "frontend-stale" and os.environ["FRONTEND_TEST_SEED"] == "1110":
            start_time -= 60_000
        path.write_text(json.dumps({
            "numTotalTests": 1, "numPassedTests": int(not failed), "numFailedTests": int(failed),
            "numPendingTests": 0, "numTodoTests": 0, "success": not failed,
            "startTime": start_time,
            "testResults": [{"status": status, "assertionResults": [{"status": status}]}],
        }))
        sys.exit(int(failed))
    sys.exit(0)

if args[0] != "test":
    sys.exit(int(args[0] == "build" and mode == "build-red"))

backend = "--blame-hang-timeout" in args
failed = backend and mode in ("red", "matched-red")
aborted = backend and mode == "aborted"
empty = backend and mode == "empty"
pending = int(backend and mode == "pending")
in_progress = int(backend and mode == "in-progress")
if backend and mode == "missing":
    sys.exit(0)
if failed:
    print("[xUnit.net 00:00:00.01]     Sample.Backend.B [FAIL]", flush=True)
if backend and mode == "parallel-interrupt":
    ready = Path(os.environ["VERIFY_FIXTURE_ROOT"]) / "frontend-ready"
    deadline = time.monotonic() + 10
    while not ready.exists() and time.monotonic() < deadline:
        time.sleep(0.01)
    if not ready.exists():
        sys.exit(3)
    print("fixture backend is running", flush=True)
    time.sleep(0.1)
    os.kill(os.getppid(), signal.SIGTERM)
    time.sleep(3)
if backend and mode == "stale":
    subprocess_args = ["git", "-c", "user.name=Fixture", "-c", "user.email=fixture@example.test",
                       "commit", "--allow-empty", "-qm", "Different candidate"]
    subprocess.run(subprocess_args, check=True)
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


class FixtureCapacity(Capacity):
    limits = {"cpuMax": "400000 100000", "memoryMaxBytes": 8589934592}
    workers = "2"

    def __init__(self, root):
        self.groups = {}
        for lane in ("build", "frontend", "dotnet"):
            group = root / lane
            group.mkdir(exist_ok=True)
            self.groups[lane] = group

        if os.environ["VERIFY_FIXTURE"] == "capacity-lost":
            (self.groups["dotnet"] / "cgroup.procs").mkdir()

    def memory(self):
        return {"source": "fixture", "bytes": 4096, "events": {"oom_kill": 0}}

    def populated(self):
        return False

    def kill(self, _lane):
        pass

    def close(self):
        pass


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

    def run_gate(self, mode, expected_code, expected_status, *options, fixture_capacity=False):
        output = self.root / "evidence"
        before = set(output.glob("*/receipt.json"))
        command = (ENTRY_POINT, self.commit, output, *options)
        if fixture_capacity:
            command = (sys.executable, "-c", "import verify_full, test_verify_full; "
                       "verify_full.Capacity = test_verify_full.FixtureCapacity; "
                       "raise SystemExit(verify_full.main())", self.commit, output, *options,
                       "--capacity-root", self.root)
        env = {**os.environ, "PATH": f"{self.tools}:{os.environ['PATH']}",
               "PYTHONPATH": str(ENTRY_POINT.parent), "PYTHONDONTWRITEBYTECODE": "1",
               "HOME": str(self.root), "VERIFY_FIXTURE": mode, "VERIFY_FIXTURE_ROOT": str(self.root)}
        proc = subprocess.run(command, cwd=self.repo, env=env, text=True, capture_output=True, timeout=45)
        self.assertEqual(proc.returncode, expected_code, proc.stdout + proc.stderr)
        path, = set(output.glob("*/receipt.json")) - before
        receipt = json.loads(path.read_text())
        self.assertEqual(receipt["status"], expected_status)
        self.assertEqual(receipt["exitCode"], expected_code)
        self.assertEqual(receipt["candidate"], {"commit": self.commit, "tree": self.git("rev-parse", f"{self.commit}^{{tree}}")})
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

    def test_matched_schedules_keep_same_candidate_and_required_verdicts(self):
        serial, _ = self.run_gate("matched", 0, "green", "--schedule", "serial", fixture_capacity=True)
        overlap, evidence = self.run_gate("matched", 0, "green", "--schedule", "overlap", fixture_capacity=True)
        self.assertEqual(serial["candidate"], overlap["candidate"])
        self.assertEqual(serial["capacity"], overlap["capacity"])
        self.assertEqual(overlap["schedule"], {"requested": "overlap", "used": "overlap", "fallbackReason": None})
        self.assertEqual(overlap["peakMemory"]["bytes"], 4096)
        for receipt in (serial, overlap):
            self.assertIsNone(receipt["firstFailure"])
            self.assertGreater(receipt["wallSeconds"], 0)
            self.assertEqual({step["name"]: step["status"] for step in receipt["steps"]},
                             dict.fromkeys(receipt["plannedSteps"], "green"))
        steps = {step["name"]: step for step in overlap["steps"]}
        self.assertLessEqual(steps["build-dotnet"]["finishedAtUtc"], steps["test-backend"]["startedAtUtc"])
        self.assertLess(steps["test-backend"]["startedAtUtc"], steps["build-frontend"]["finishedAtUtc"])
        self.assertLess(steps["build-frontend"]["startedAtUtc"], steps["test-backend"]["finishedAtUtc"])
        for lane in ("frontend", "dotnet"):
            lane_steps = [step for step in overlap["steps"] if step["lane"] == lane]
            self.assertEqual([step["name"] for step in lane_steps],
                             [name for name in overlap["plannedSteps"] if steps[name]["lane"] == lane])
            log = (evidence / overlap["laneLogs"][lane]).read_text()
            self.assertEqual([line.split()[2] for line in log.splitlines() if " start " in line and line.startswith("=== STEP ")],
                             [step["name"] for step in lane_steps])
        self.assertNotEqual(steps["test-backend"]["environment"]["TMPDIR"], steps["lint"]["environment"]["TMPDIR"])

    def test_matched_red_runs_keep_first_failure_and_finish_both_lanes(self):
        for schedule in ("serial", "overlap"):
            with self.subTest(schedule=schedule):
                receipt, _ = self.run_gate("matched-red", 1, "red", "--schedule", schedule, fixture_capacity=True)
                self.assertEqual(receipt["firstFailure"]["step"], "test-backend")
                self.assertLess(receipt["firstFailure"]["elapsedSeconds"], receipt["wallSeconds"])
                self.assertEqual({step["name"]: step["status"] for step in receipt["steps"]},
                                 {name: "red" if name == "test-backend" else "green" for name in receipt["plannedSteps"]})

    def test_unavailable_capacity_retains_serial_schedule(self):
        receipt, _ = self.run_gate("green", 0, "green", "--schedule", "overlap",
                                   "--capacity-root", self.root)
        self.assertEqual(receipt["schedule"]["used"], "serial")
        self.assertIn("capacity unavailable", receipt["schedule"]["fallbackReason"])
        self.assertEqual(receipt["plannedSteps"], [step["name"] for step in receipt["steps"]])

    def test_inherited_cpu_limits_fall_back_before_reserving_capacity(self):
        mount = self.root / "cgroup"
        ancestor = mount / "outer"
        parent = ancestor / "inner"
        root = parent / "reserved"
        root.mkdir(parents=True)
        (root / "cpu.max").write_text("400000 100000\n")
        (root / "memory.max").write_text("8589934592\n")
        (root / "cgroup.events").write_text("populated 0\n")
        (parent / "cpu.max").write_text("max 100000\n")

        with patch.object(verify_full_capacity, "CGROUP_ROOT", mount):
            for quota, cpus, reason in (("99999 50000", "0-3", "CPU quota"),
                                        ("100000 50000", "3", "effective CPU set")):
                with self.subTest(quota=quota, cpus=cpus):
                    (ancestor / "cpu.max").write_text(quota + "\n")
                    (parent / "cpuset.cpus.effective").write_text(cpus + "\n")
                    attempt = self.make_attempt(schedule="overlap", capacity_root=root)
                    with patch.object(verify_full_capacity.tempfile, "mkdtemp",
                                      side_effect=AssertionError("Insufficient CPU capacity reached allocation.")):
                        attempt.reserve_capacity()
                    self.assertIsNone(attempt.capacity)
                    schedule = attempt.receipt["schedule"]
                    self.assertEqual(schedule["used"], "serial")
                    self.assertIn(reason, schedule["fallbackReason"])

    def test_capacity_loss_after_admission_blocks_green_without_replaying(self):
        receipt, evidence = self.run_gate("capacity-lost", 2, "incomplete", "--schedule", "overlap",
                                          fixture_capacity=True)
        self.assertEqual(receipt["schedule"]["used"], "overlap")
        steps = {step["name"]: step for step in receipt["steps"]}
        self.assertEqual(len(receipt["steps"]), len(receipt["plannedSteps"]))
        self.assertEqual(steps["test-backend"]["exitCode"], 125)
        self.assertEqual(steps["test-backend"]["status"], "incomplete")
        self.assertEqual(steps["lint"]["status"], "green")
        self.assertIn("cgroup.procs", (evidence / receipt["laneLogs"]["dotnet"]).read_text())

    def test_failed_build_prevents_both_lanes(self):
        receipt, _ = self.run_gate("build-red", 1, "red", "--schedule", "overlap", fixture_capacity=True)
        self.assertEqual([step["name"] for step in receipt["steps"]], ["restore", "build-dotnet"])
        self.assertEqual(receipt["firstFailure"]["step"], "build-dotnet")

    def test_parallel_missing_report_and_stale_candidate_cannot_pass(self):
        for mode, reason in (("missing", "incomplete"), ("stale", "HEAD differs")):
            with self.subTest(mode=mode):
                receipt, evidence = self.run_gate(mode, 2, "incomplete", "--schedule", "overlap",
                                                  fixture_capacity=True)
                self.assertIn(reason, receipt["incompleteReason"])
                self.assertEqual(set(receipt["plannedSteps"]), {step["name"] for step in receipt["steps"]})
                self.assertTrue(all((evidence / path).stat().st_size for path in receipt["laneLogs"].values()))

    def test_parallel_interrupt_stops_both_active_process_groups(self):
        receipt, evidence = self.run_gate("parallel-interrupt", 143, "incomplete", "--schedule", "overlap",
                                          fixture_capacity=True)
        self.assertEqual(receipt["incompleteReason"], "Received SIGTERM.")
        steps = {step["name"]: step for step in receipt["steps"]}
        for lane, name in (("frontend", "build-frontend"), ("dotnet", "test-backend")):
            self.assertEqual(steps[name]["status"], "incomplete")
            self.assertEqual(steps[name]["exitCode"], -signal.SIGTERM)
            self.assertIn(f"fixture {'backend' if lane == 'dotnet' else lane} is running",
                          (evidence / receipt["laneLogs"][lane]).read_text())
        self.assertEqual(len(steps), 4)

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

    def test_seeded_frontend_missing_or_stale_report_is_incomplete(self):
        for mode, reason in (
            ("frontend-missing", "report unavailable"),
            ("frontend-stale", "was not started during this verification step"),
        ):
            with self.subTest(mode=mode):
                receipt, _ = self.run_gate(mode, 2, "incomplete")
                step = next(step for step in receipt["steps"] if step.get("order") == 1110)
                self.assertEqual(step["exitCode"], 0)
                self.assertEqual(step["status"], "incomplete")
                self.assertIn(reason, step["incompleteReason"])

    def test_interrupted_attempt_reports_signal_and_stops(self):
        receipt, _ = self.run_gate("interrupt", 143, "incomplete")
        self.assertEqual(receipt["incompleteReason"], "Received SIGTERM.")
        self.assertEqual(receipt["steps"][-1]["name"], "test-backend")
        self.assertEqual(receipt["steps"][-1]["status"], "incomplete")

    def make_attempt(self, **options):
        directory = Path(tempfile.mkdtemp(dir=self.root))
        log = self.enterContext((directory / "attempt.log").open("w+", buffering=1))
        step = verify_full.Step("fixture", (sys.executable, "-c", "pass"))
        self.enterContext(patch.object(verify_full, "plan", return_value=[step]))
        return verify_full.Attempt(self.repo, directory, self.commit, self.git("rev-parse", "HEAD^{tree}"), log,
                                   **options)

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
        for surface in ("log", "staging", "staging-with-failed-retry"):
            with self.subTest(surface=surface):
                attempt = self.make_attempt()
                previous = signal.signal(signal.SIGTERM, attempt.interrupt)
                self.addCleanup(signal.signal, signal.SIGTERM, previous)
                write = attempt.log.write
                stage = verify_full.stage_json
                replace = Path.replace

                def interrupt_during_log(line):
                    if "=== DONE " in line and "status=green" in line:
                        signal.raise_signal(signal.SIGTERM)
                    return write(line)

                def interrupt_during_stage(path, receipt):
                    stage(path, receipt)
                    if receipt["status"] == "green":
                        signal.raise_signal(signal.SIGTERM)

                def fail_interrupted_replace(source, target):
                    if surface == "staging-with-failed-retry" and json.loads(source.read_text())["exitCode"] == 143:
                        raise OSError(errno.ENOSPC, "Fixture interrupted receipt replace failed")
                    return replace(source, target)

                if surface == "log":
                    mock = patch.object(attempt.log, "write", side_effect=interrupt_during_log)
                else:
                    mock = patch.object(verify_full, "stage_json", side_effect=interrupt_during_stage)
                with mock, patch.object(Path, "replace", autospec=True, side_effect=fail_interrupted_replace):
                    self.assertEqual(attempt.run(self.commit), 143)

                receipt = json.loads((attempt.directory / "receipt.json").read_text())
                self.assertEqual(receipt["status"], "incomplete")
                log = Path(attempt.log.name).read_text()
                if surface == "staging-with-failed-retry":
                    self.assertIsNone(receipt["exitCode"])
                    self.assertIsNone(receipt["finishedAtUtc"])
                    self.assertNotIn("=== DONE ", log)
                    continue
                self.assertEqual(receipt["exitCode"], 143)
                self.assertEqual(receipt["firstFailure"]["message"], "Received SIGTERM.")
                self.assertIn(f"=== DONE {receipt['finishedAtUtc']} status=incomplete rc=143", log)
                self.assertEqual(log.count("=== DONE "), 1)

    def test_signal_at_receipt_commit_keeps_receipt_log_and_exit_consistent(self):
        for rename_fails in (False, True):
            with self.subTest(rename_fails=rename_fails):
                attempt = self.make_attempt()
                previous = signal.signal(signal.SIGTERM, attempt.interrupt)
                self.addCleanup(signal.signal, signal.SIGTERM, previous)
                replace = Path.replace

                def interrupt_at_commit(source, target):
                    if target.name == "receipt.json" and json.loads(source.read_text())["status"] == "green":
                        if rename_fails:
                            signal.raise_signal(signal.SIGTERM)
                            raise OSError(errno.EIO, "Fixture terminal rename failed")
                        replace(source, target)
                        signal.raise_signal(signal.SIGTERM)
                        return target
                    return replace(source, target)

                with patch.object(Path, "replace", autospec=True, side_effect=interrupt_at_commit) as rename:
                    self.assertEqual(attempt.run(self.commit), 143 if rename_fails else 0)

                receipt_path = attempt.directory / "receipt.json"
                terminal_source = receipt_path.with_suffix(".tmp")
                self.assertEqual(rename.call_args.args, (terminal_source, receipt_path))
                self.assertFalse(terminal_source.exists())
                receipt = json.loads(receipt_path.read_text())
                log = Path(attempt.log.name).read_text()
                if rename_fails:
                    self.assertEqual(receipt["status"], "incomplete")
                    self.assertIsNone(receipt["exitCode"])
                    self.assertIsNone(receipt["finishedAtUtc"])
                    self.assertNotIn("=== DONE ", log)
                else:
                    self.assertEqual(receipt["status"], "green")
                    self.assertEqual(receipt["exitCode"], 0)
                    self.assertIn(f"=== DONE {receipt['finishedAtUtc']} status=green rc=0", log)
                    self.assertEqual(log.count("=== DONE "), 1)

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
