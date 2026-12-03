import fcntl
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import threading
import time
from types import SimpleNamespace
import unittest

from benchmark_backend_shards import (
    GATE_PREFIX, Stop, benchmark_build_digest, build_digest, case_identity, gate_locks, read_observation, run_command,
)
from verify_full_reports import trx_report


class BenchmarkTests(unittest.TestCase):
    def test_refuses_all_gate_locks_and_releases_partial_acquisitions(self):
        with tempfile.TemporaryDirectory() as work:
            scratch = Path(work)
            candidate, operator = scratch / "candidate", scratch / "operator"
            for repo in (candidate, operator):
                subprocess.run(["git", "init", "-q", str(repo)], check=True)
            operator_lock = operator / ".git/verify-full.lock"
            integration_lock = scratch / f"{GATE_PREFIX}.integration.0.lock"
            last_slot = scratch / f"{GATE_PREFIX}.63.lock"
            for blocked in (operator_lock, integration_lock, last_slot):
                with self.subTest(blocked=blocked), blocked.open("a") as lock:
                    fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
                    with self.assertRaisesRegex(ValueError, "holds .*" + blocked.name):
                        with gate_locks(candidate, operator, scratch):
                            self.fail("Started while the gate held a lock")
                with gate_locks(candidate, operator, scratch), last_slot.open("a") as lock:
                    with self.assertRaises(BlockingIOError):
                        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)

    def test_parity_requires_the_same_nested_rows_duplicates_and_skips(self):
        first = ["Ns.Outer+Inner", "Reads(value: 1)", "test-one"]
        second = ["Ns.Outer+Inner", "Reads(value: 2)", "test-two"]
        serial = [(first, "Passed"), (first, "Passed"), (second, "NotExecuted")]
        self.assertEqual(case_identity(serial), case_identity(list(reversed(serial))))
        self.assertNotEqual(case_identity(serial), case_identity([
            (first, "Passed"), (second, "Passed"), (second, "NotExecuted")]))
        self.assertNotEqual(case_identity(serial), case_identity([
            (first, "Passed"), (first, "NotExecuted"), (second, "Passed")]))

    def test_build_identity_changes_with_each_output(self):
        with tempfile.TemporaryDirectory() as work:
            test_output, gate_output = Path(work) / "tests", Path(work) / "gate"
            for output in (test_output, gate_output):
                output.mkdir()
                (output / "Assembly.dll").write_bytes(b"first build")
            original = benchmark_build_digest(build_digest(test_output), build_digest(gate_output))
            for output in (test_output, gate_output):
                assembly = output / "Assembly.dll"
                assembly.write_bytes(b"second build")
                self.assertNotEqual(original, benchmark_build_digest(build_digest(test_output), build_digest(gate_output)))
                assembly.write_bytes(b"first build")

    def test_completed_skipped_only_shards_are_evidence_for_the_benchmark(self):
        with tempfile.TemporaryDirectory() as work:
            path = Path(work) / "skipped.trx"
            path.write_text("""
                <TestRun>
                    <Times start="2026-01-01T00:00:00Z" finish="2026-01-01T00:00:01Z"/>
                    <Results><UnitTestResult testId="test-one" executionId="run-one"
                        testName="Test" duration="00:00:00" outcome="NotExecuted"/></Results>
                    <TestDefinitions><UnitTest id="test-one"><TestMethod className="Ns.TestClass"/>
                        </UnitTest></TestDefinitions>
                    <ResultSummary outcome="Completed"><Counters total="1" passed="0" failed="0"/>
                        </ResultSummary>
                </TestRun>""")
            inputs = {"recorded_at": "", "host": "", "host_load": 0, "exit_code": 0}
            report, problem = trx_report(path, **inputs, allow_skipped_only=True)
            self.assertIsNone(problem)
            self.assertEqual(report["total"]["skipped"], 1)
            _, operator_problem = trx_report(path, **inputs)
            self.assertIsNotNone(operator_problem)

            hang_problem = "completed report but host still alive"
            path.with_suffix(".hang").write_text(hang_problem)
            child = SimpleNamespace(problem=None, exit_code=1, duration_ms=10, log=path.with_suffix(".log"), peak=0)
            observation, _ = read_observation(child, 0, path)
            self.assertEqual(observation["problem"], hang_problem)

    def test_interruption_terminates_the_running_command(self):
        with tempfile.TemporaryDirectory() as work:
            directory = Path(work)
            ready = directory / "ready"
            stop = Stop()

            def request_stop():
                deadline = time.monotonic() + 10
                while not ready.exists() and time.monotonic() < deadline:
                    time.sleep(0.01)
                stop.request(signal.SIGTERM, None)

            stopper = threading.Thread(target=request_stop)
            stopper.start()
            try:
                code = ("import os, pathlib, signal, sys; "
                        "pathlib.Path(sys.argv[1]).write_text(str(os.getpid())); signal.pause()")
                with self.assertRaises(InterruptedError):
                    run_command([sys.executable, "-c", code, str(ready)], directory, os.environ,
                                directory / "child.log", stop, 20)
            finally:
                stopper.join()
            with self.assertRaises(ProcessLookupError):
                os.kill(int(ready.read_text()), 0)


if __name__ == "__main__":
    unittest.main()
