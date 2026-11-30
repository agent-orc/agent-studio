"""Focused tests for the agent check wrapper. Run with python3 -B."""

from concurrent.futures import ThreadPoolExecutor
import importlib.util
import json
import os
from pathlib import Path
import re
import select
import signal
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import unittest
from unittest.mock import patch
import uuid


SCRIPT = Path(__file__).with_name("agent-check.sh")
SPEC = importlib.util.spec_from_file_location("agent_check", SCRIPT.with_suffix(".py"))
agent_check = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(agent_check)


class AgentCheckTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.results = Path(directory.name)
        dotnet = self.results / "dotnet"
        dotnet.write_text(
            "#!/bin/sh\n"
            'cat "$AGENT_CHECK_FIXTURE"\n'
            'exit "$AGENT_CHECK_FIXTURE_CODE"\n'
        )
        dotnet.chmod(0o700)

    def run_fixture(self, output, code, *args):
        fixture = self.results / "fixture"
        fixture.write_text(output)
        return subprocess.run(
            [SCRIPT, *args],
            cwd=self.results,
            env={
                **os.environ, "JOB_RESULTS_DIR": str(self.results),
                "PATH": f"{self.results}{os.pathsep}{os.environ['PATH']}",
                "AGENT_CHECK_FIXTURE": str(fixture), "AGENT_CHECK_FIXTURE_CODE": str(code),
            },
            capture_output=True, text=True, timeout=20, check=False,
        )

    def test_green_is_one_line_with_log(self):
        result = self.run_fixture("Build succeeded.\n    0 Error(s)\n", 0, "build")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(len(result.stdout.splitlines()), 1)
        self.assertRegex(result.stdout, r"agent-check build \| PASS \| \d+\.\d+s \| log: ")
        log = Path(result.stdout.split(" | log: ")[1].strip())
        self.assertEqual(log.parent, self.results / "agent-check")
        self.assertIn("    0 Error(s)", log.read_text())

    def test_build_reports_unique_compile_errors_and_caps_summary(self):
        lines = [f"File.cs({i},8): error CS1002: ; expected [Example.csproj]" for i in range(7, 31)]
        result = self.run_fixture("\n".join(lines + lines) + "\n", 1, "build")
        self.assertEqual(result.returncode, 1)
        summary = result.stdout.splitlines()
        self.assertEqual(summary[1:19], lines[:18])
        self.assertEqual(summary[19], "6 more diagnostic lines in the full log")
        self.assertEqual(len(summary), 20)

    def test_two_failures_report_each_first_assertion(self):
        result = self.run_fixture(
            "[xUnit.net 00:00:01.21]     SampleTests.First [FAIL]\n"
            "  Failed SampleTests.First [17 ms]\n"
            "  Error Message:\n"
            "   Assert.Equal() Failure: Values differ\n"
            "Expected: 2\nActual: 1\n"
            "  Stack Trace:\n"
            "     at SampleTests.First() in SampleTests.cs:line 13\n"
            "  Failed SampleTests.Second(text: \"value\") [< 1 ms]\n"
            "  Error Message:\n"
            "   Assert.True() Failure\n"
            "Expected: True\n",
            1, "test", "SampleTests", "--project", "backend",
        )
        self.assertEqual(result.returncode, 1)
        self.assertEqual(result.stdout.splitlines()[1:], [
            "Failed SampleTests.First | Assert.Equal() Failure: Values differ",
            'Failed SampleTests.Second(text: "value") | Assert.True() Failure',
        ])

    def test_playwright_failures_keep_each_browser_and_its_first_assertion(self):
        self.assertEqual(agent_check.failure_details([
            "1) [chromium] › e2e/example.spec.ts:13:3 › opens the panel",
            "e2e/example.spec.ts:17",
            "Error: expect(locator).toBeVisible() failed",
            "  at PanelSpec",
            "2) [firefox] › e2e/example.spec.ts:13:3 › opens the panel",
            "e2e/example.spec.ts:17",
            "Error: expect(locator).toBeVisible() failed",
            "  at PanelSpec",
        ]), [
            "Failed [chromium] › e2e/example.spec.ts:13:3 › opens the panel | Error: expect(locator).toBeVisible() failed",
            "Failed [firefox] › e2e/example.spec.ts:13:3 › opens the panel | Error: expect(locator).toBeVisible() failed",
        ])

    def test_slow_vstest_failures_keep_their_names_and_assertions(self):
        result = self.run_fixture(
            "  Failed SampleTests.Slow [1 m 2 s]\n"
            "  Error Message:\n"
            "   Assert.Equal() Failure: Values differ\n"
            "  Failed SampleTests.Slower [1 h 3 m 2 s]\n"
            "  Error Message:\n"
            "   Assert.True() Failure\n",
            1, "test", "SampleTests", "--project", "backend",
        )
        self.assertEqual(result.stdout.splitlines()[1:], [
            "Failed SampleTests.Slow | Assert.Equal() Failure: Values differ",
            "Failed SampleTests.Slower | Assert.True() Failure",
        ])

    def test_empty_filter_match_fails(self):
        result = self.run_fixture("No test matches the given testcase filter\n", 0, "test", "Missing", "--project", "backend")
        self.assertEqual(result.returncode, 1)
        self.assertIn("No test results matched the filter", result.stdout)

    def test_remote_named_checks_preserve_typed_arguments_and_compact_receipts(self):
        cases = [
            ("prepare", [], "passed", 0),
            ("build", [], "failed", 1),
            ("test", [], "passed", 0),
            ("test", ["--test-class", "Sample.Tests.Exact", "--timeout-seconds", "30"], "timed-out", 124),
            ("lint", [], "passed", 0),
        ]
        address = self.results / "command.sock"
        with socket.socket(socket.AF_UNIX) as server, ThreadPoolExecutor(max_workers=1) as thread:
            server.bind(str(address))
            server.listen(1)
            server.settimeout(10)
            for name, options, status, exit_code in cases:
                with self.subTest(name=name, status=status):
                    path = "results/agent-check/ac_fixture/full.log"
                    receipt = {
                        "checkId": "ac_fixture", "status": status, "tree": "e" * 40,
                        "name": name, "inputBytes": 42, "planDigest": "a" * 64, "profileDigest": "b" * 64,
                        "timeoutSeconds": 30 if options else 600, "hostId": "fixture", "exitCode": exit_code,
                        "elapsedMs": 30_000, "queueMs": 200, "logPath": path, "logBytes": 1000,
                        "omittedLogBytes": 40, "logRedacted": True,
                        "diagnostics": ["Error: first actionable diagnostic", *["x" * 500] * 30],
                        "steps": [{"id": "prepare", "exitCode": 0},
                                  {"id": name + "-1", "exitCode": None if status == "timed-out" else exit_code}],
                    }
                    if options:
                        receipt["testClass"] = {"fullyQualifiedName": "Sample.Tests.Exact"}

                    def respond():
                        with server.accept()[0] as conn, conn.makefile("rb") as body:
                            conn.settimeout(10)
                            size, = struct.unpack(">I", body.read(4))
                            request = json.loads(body.read(size))
                            conn.sendall(json.dumps({"receipt": receipt}).encode())
                            return request

                    response = thread.submit(respond)
                    result = subprocess.run([SCRIPT, name, "--remote", *options], capture_output=True, text=True,
                                            env={**os.environ, "STUDIO_AUTHOR_CHECK_SOCKET": str(address),
                                                 "JOB_RESULTS_DIR": str(self.results)}, timeout=10)
                    request = response.result()
                    self.assertEqual(request["name"], name)
                    self.assertEqual(request["testClass"], receipt.get("testClass"))
                    self.assertEqual(request["timeoutSeconds"], 30 if options else None)
                    self.assertEqual(set(request), {"name", "requestId", "additions", "reconnect", "testClass", "timeoutSeconds"})
                    self.assertEqual(result.returncode, exit_code, result.stderr)
                    self.assertIn(path, result.stdout)
                    self.assertIn("advisory", result.stdout)
                    self.assertIn("incomplete, 40 bytes omitted", result.stdout)
                    self.assertIn("Error: first actionable diagnostic", result.stdout)
                    if status == "timed-out":
                        self.assertIn("Execution budget 30s", result.stdout)
                        self.assertIn("test-1=interrupted", result.stdout)
                    self.assertEqual(len(result.stdout.splitlines()), 20)
                    self.assertLessEqual(max(map(len, result.stdout.splitlines())), 300)

    def test_auto_launches_local_only_after_a_pre_submission_decision(self):
        address = self.results / "route.sock"
        calls = self.results / "calls"
        plan = {"timeoutSeconds": 30, "steps": [{"command": f"touch {calls}"}]}

        def respond(server, reply):
            with server.accept()[0] as conn, conn.makefile("rb") as body:
                size, = struct.unpack(">I", body.read(4))
                request = json.loads(body.read(size))
                if reply is not None:
                    conn.sendall(json.dumps(reply).encode())
                return request

        receipt = {"checkId": "ac_fixture", "status": "passed", "tree": "e" * 40, "inputBytes": 42}
        with socket.socket(socket.AF_UNIX) as server, ThreadPoolExecutor(max_workers=1) as executor:
            server.bind(str(address))
            server.listen()
            server.settimeout(10)
            env = {**os.environ, "STUDIO_AUTHOR_CHECK_SOCKET": str(address), "JOB_RESULTS_DIR": str(self.results)}
            cases = [
                (["--auto"], None, 2, False),
                (["--auto"], {"error": "capacity lost after submission"}, 2, False),
                (["--remote"], {"local": "capacity-unavailable", "plan": plan, "error": "unavailable"}, 2, False),
                (["--local", "--retry-request-id", str(uuid.uuid4())], {"error": "retry-unconfirmed"}, 2, False),
                (["--auto", "--replaces-local"],
                 {"receipt": {**receipt, "replacedLocal": True}, "submission": "replayed"}, 0, False),
                (["--auto", "--replaces-local"], {"receipt": receipt, "submission": "deduplicated"}, 0, False),
                (["--auto", "--replaces-local"], {"local": "insufficient-timing", "plan": plan}, 0, True),
            ]
            for options, reply, code, launched in cases:
                with self.subTest(options=options, reply=reply):
                    future = executor.submit(respond, server, reply)
                    result = subprocess.run([SCRIPT, "build", *options], env=env, capture_output=True,
                                            text=True, timeout=10)
                    self.assertEqual(result.returncode, code, result.stderr)
                    request = future.result(10)
                    self.assertEqual(request.get("replacesLocal", False), "--replaces-local" in options)
                    if "--retry-request-id" in options:
                        self.assertEqual(request["retryRequestId"], options[-1])
                    self.assertEqual(calls.exists(), launched)
        records = [json.loads(line) for line in (self.results / "agent-check" / "routing.jsonl").read_text().splitlines()]
        self.assertEqual([record["route"] for record in records], ["unavailable"] * 4 + ["remote", "remote", "local"])
        self.assertTrue(records[-1]["executionOwner"])
        self.assertEqual(sum(record.get("replacedLocal", False) for record in records), 1)

    def test_unreachable_command_host_allows_explicit_local_but_not_local_retry(self):
        calls = self.results / "calls"
        (self.results / "dotnet").write_text('#!/bin/sh\nprintf "build\\n" >> "$CHECK_CALLS"\n')
        env = {
            **os.environ, "STUDIO_AUTHOR_CHECK_SOCKET": str(self.results / "missing.sock"),
            "JOB_RESULTS_DIR": str(self.results), "CHECK_CALLS": str(calls),
            "PATH": f"{self.results}{os.pathsep}{os.environ['PATH']}",
        }
        for options in (["--remote"], ["--auto"], ["--local", "--retry-request-id", str(uuid.uuid4())]):
            with self.subTest(options=options):
                result = subprocess.run([SCRIPT, "build", *options], env=env, capture_output=True,
                                        text=True, timeout=10)
                self.assertEqual(result.returncode, 2, result.stderr)
                self.assertFalse(calls.exists())
        result = subprocess.run([SCRIPT, "build", "--local"], env=env, capture_output=True,
                                text=True, timeout=10)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(calls.read_text().splitlines(), ["build"])

    def test_remote_rejects_commands_expressions_and_environment_options(self):
        for args in [
            ["dotnet build"], ["test", "--test-class", "A.B|C.D"], ["test", "--test-class", "--no-build"],
            ["test", "--test-class", "A.B", "--test-class", "C.D"], ["test", "--env", "ENV=value"],
        ]:
            with self.subTest(args=args):
                result = subprocess.run([SCRIPT, *args, "--remote"], capture_output=True, text=True, timeout=10)
                self.assertEqual(result.returncode, 2)
                self.assertIn("error:", result.stderr)
                self.assertEqual(result.stdout, "")

    def test_timeout_reports_budget_and_stops_command(self):
        would_finish = self.results / "finished"
        child = [
            sys.executable, "-c",
            "import pathlib, sys, time; time.sleep(10); pathlib.Path(sys.argv[1]).touch()",
            str(would_finish),
        ]
        with (
            tempfile.TemporaryFile() as flight,
            patch.object(agent_check, "host_timeout", return_value=0.2),
        ):
            code, summary = agent_check.run_check([child], 1, self.results, "agent-check build", "build", flight)
        self.assertEqual(code, 124)
        self.assertIn("TIMEOUT after 0.2s", summary)
        self.assertFalse(would_finish.exists())

    def test_timeout_stretches_with_simulated_host_load_and_is_bounded(self):
        with patch.object(agent_check.os, "cpu_count", return_value=8):
            for load, expected in [(3, 300), (12, 450), (64, 1200)]:
                with (
                    self.subTest(load=load),
                    tempfile.TemporaryFile() as flight,
                    patch.object(agent_check.os, "getloadavg", return_value=(load, 0, 0)),
                    patch.object(agent_check.time, "monotonic", return_value=1000),
                    patch.object(agent_check, "run_command", return_value=(124, True)) as run,
                ):
                    _, summary = agent_check.run_check(
                        [["dotnet", "build"]], 300, self.results, "agent-check build", "build", flight,
                    )
                    self.assertEqual(run.call_args.args[2], 1000 + expected)
                    self.assertIn(f"TIMEOUT after {expected}s", summary)

    def test_identical_checks_wait_for_one_result_and_a_later_call_runs_again(self):
        owner_started = threading.Event()
        follower_waiting = threading.Event()
        release_owner = threading.Event()
        key = uuid.uuid4().hex
        original_flock = agent_check.fcntl.flock

        def observe_wait(file, operation):
            if operation == agent_check.fcntl.LOCK_SH:
                follower_waiting.set()
            return original_flock(file, operation)

        def run_worker(flight, *_args):
            with flight:
                owner_started.set()
                if not release_owner.wait(10):
                    raise TimeoutError("The test did not release the first check")
                flight.write(b'[1, "shared failed result"]')

        def invocation():
            return tuple(agent_check.shared_result(key, [], 1, self.results, "agent-check build", "build"))

        with (
            patch.object(agent_check.fcntl, "flock", side_effect=observe_wait),
            patch.object(agent_check, "run_worker", side_effect=run_worker) as run,
            ThreadPoolExecutor(max_workers=2) as executor,
        ):
            leader = executor.submit(invocation)
            try:
                self.assertTrue(owner_started.wait(5))
                follower = executor.submit(invocation)
                self.assertTrue(follower_waiting.wait(5))
                self.assertFalse(follower.done())
                self.assertEqual(run.call_count, 1)
            finally:
                release_owner.set()
            self.assertEqual(leader.result(5), (1, "shared failed result"))
            self.assertEqual(follower.result(5), leader.result())
            self.assertEqual(run.call_count, 1)
            self.assertEqual(invocation(), leader.result())
            self.assertEqual(run.call_count, 2)

    def test_killed_invocation_keeps_the_flight_until_its_command_finishes(self):
        self.assert_active_after_kill(kill_owner=True, kill_worker=False)

    def test_killed_worker_keeps_the_flight_until_its_command_finishes(self):
        self.assert_active_after_kill(kill_owner=False, kill_worker=True)

    def test_killed_invocation_and_worker_keep_the_flight_until_its_command_finishes(self):
        self.assert_active_after_kill(kill_owner=True, kill_worker=True)

    @staticmethod
    def open_fifo(path, flags):
        return os.open(path, flags | os.O_NONBLOCK)

    def assert_active_after_kill(self, *, kill_owner, kill_worker):
        ready = self.results / "ready"
        release = self.results / "release"
        for fifo in (ready, release):
            os.mkfifo(fifo)
        dotnet = self.results / "dotnet"
        dotnet.write_text("#!/bin/sh\nprintf R > \"$CHECK_READY\"\nread -r line < \"$CHECK_RELEASE\"\n")
        env = {
            **os.environ, "JOB_RESULTS_DIR": str(self.results), "TMPDIR": str(self.results),
            "PATH": f"{self.results}{os.pathsep}{os.environ['PATH']}",
            "CHECK_READY": str(ready), "CHECK_RELEASE": str(release),
        }
        with (
            open(ready, "r+b", buffering=0, opener=self.open_fifo) as started,
            open(release, "r+b", buffering=0, opener=self.open_fifo) as finish,
        ):
            with subprocess.Popen([SCRIPT, "build"], env=env, stdout=subprocess.PIPE) as owner:
                try:
                    self.assertTrue(select.select([started], [], [], 10)[0], "check did not start")
                    self.assertEqual(started.read(1), b"R")
                    if kill_worker:
                        worker = int(subprocess.check_output(
                            ["ps", "--no-headers", "-o", "pid", "--ppid", str(owner.pid)],
                            text=True, timeout=5,
                        ))
                    if kill_owner:
                        owner.kill()
                        owner.wait(timeout=5)
                    if kill_worker:
                        os.kill(worker, signal.SIGKILL)
                        if kill_owner:
                            owner.communicate(timeout=10)
                        else:
                            self.assertFalse(select.select([owner.stdout], [], [], 0.2)[0])
                    state = self.results / f"agent-check-{os.getuid()}"
                    active, = (path for path in state.iterdir() if path.name != "gate")
                    with (state / "gate").open("a+b") as gate:
                        agent_check.fcntl.flock(gate, agent_check.fcntl.LOCK_EX)
                        flight = agent_check.join_flight(active)
                    self.assertIsNotNone(flight, "a surviving command lost its flight")
                    with flight:
                        finish.write(b"done\n")
                        stdout, _ = owner.communicate(timeout=10)
                        agent_check.fcntl.flock(flight, agent_check.fcntl.LOCK_SH)
                        if kill_worker:
                            self.assertEqual(flight.read(), b"")
                            if not kill_owner:
                                self.assertIn(b" | FAIL | interrupted", stdout)
                        else:
                            code, summary = json.load(flight)
                            self.assertEqual(code, 0)
                            self.assertIn(" | PASS | ", summary)
                finally:
                    finish.write(b"done\n")
                    if owner.poll() is None:
                        owner.kill()
                    owner.communicate(timeout=10)

    def test_guards_cover_each_review_plan_dotnet_project(self):
        project_config = (SCRIPT.parent.parent / ".agent-studio/project.yml").read_text()
        test_section = project_config.split("  test:\n", 1)[1].split("  lint:\n", 1)[0]
        projects = re.findall(r"(?m)^    - dotnet test (\S+) --no-build", test_section)
        _, commands = agent_check.check_commands(agent_check.parse_check(["guards"]))
        self.assertEqual([command[2] for command in commands], projects)
        guard_filter = "(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard)"
        self.assertEqual([command[-1] for command in commands], [guard_filter] * len(projects))

    def test_frontend_specs_forward_paths_to_the_existing_scripts(self):
        cases = [
            (["frontend-specs", "src/first.spec.ts", "src/second spec.ts"],
             ["test:ci", "--", "--include", "src/first.spec.ts", "--include", "src/second spec.ts"]),
            (["frontend-e2e", "e2e/example.spec.ts"], ["e2e", "--", "e2e/example.spec.ts"]),
            (["frontend-e2e"], ["e2e"]),
        ]
        for args, npm_args in cases:
            with self.subTest(args=args):
                _, commands = agent_check.check_commands(agent_check.parse_check(args))
                self.assertEqual(commands, [["bash", "scripts/npm-frontend.sh", "run", *npm_args]])


if __name__ == "__main__":
    unittest.main()
