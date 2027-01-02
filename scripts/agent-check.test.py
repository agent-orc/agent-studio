"""Focused tests for the agent check wrapper. Run with python3 -B."""

from concurrent.futures import ThreadPoolExecutor
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import re
import select
import shutil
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
PIDFD_ENOSYS_STARTUP = (
    'import errno, os\n'
    'def unavailable(*args):\n'
    '    raise OSError(errno.ENOSYS, "pidfd_open unavailable")\n'
    'os.pidfd_open = unavailable\n'
)


class AgentCheckTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.results = Path(directory.name)
        self.fixture_script = self.copy_wrapper(self.results / "wrapper")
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
            [self.fixture_script, *args],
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

    @staticmethod
    def copy_wrapper(checkout):
        scripts = checkout / "scripts"
        scripts.mkdir(parents=True)
        for filename in ("agent-check.sh", "agent-check.py", "agent_check_scope.py"):
            shutil.copy2(SCRIPT.with_name(filename), scripts)
        return scripts / "agent-check.sh"

    def make_author_checkout(self):
        checkout = self.results / "checkout"
        script = self.copy_wrapper(checkout)
        script.with_name("npm-frontend.sh").write_text(
            '#!/bin/sh\nif [ -n "$EDIT_INPUT" ]; then printf "\\n" >> "$EDIT_INPUT"; fi\n'
        )
        script.with_name("lint-repository.mjs").write_text(
            "import { existsSync } from 'node:fs';\n"
            "if (!existsSync('agent-taskboard.sln')) process.exitCode = 1;\n"
        )
        projects = [
            "backend.Tests/OrchestratorApi.Tests.csproj",
            *agent_check.OTHER_PROJECTS.values(),
            "sample/Sample.csproj",
            "consumer/Consumer.csproj",
            "unrelated/Unrelated.csproj",
        ]
        config = "Debug|Any CPU"
        entries, mappings = [], []
        for index, path in enumerate(projects):
            identifier = f"{{project-{index}}}"
            entries.append(f'Project("{{type}}") = "Project{index}", "{path}", "{identifier}"\nEndProject')
            mappings.extend(f"{identifier}.{config}.{key} = {config}" for key in ("ActiveCfg", "Build.0"))
            project = checkout / path
            project.parent.mkdir()
            refs = '<ProjectReference Include="../sample/Sample.csproj" />' if path.startswith("consumer/") else ""
            project.write_text(f"<Project><ItemGroup>{refs}</ItemGroup></Project>")
        (checkout / "agent-taskboard.sln").write_text("\n".join([*entries, *mappings]) + "\n")
        (checkout / "sample/Source.cs").write_text("// Base source.\n")
        (checkout / ".gitignore").write_text("__pycache__/\n")
        git = ["git", "-C", checkout]
        subprocess.run([*git, "init", "-q"], check=True)
        subprocess.run([*git, "add", "."], check=True)
        subprocess.run([*git, "-c", "user.name=Agent check fixture", "-c", "user.email=fixture@example.invalid",
                        "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null",
                        "commit", "-qm", "Pin author-check fixture"], check=True)
        (checkout / "sample/Source.cs").write_text("// Changed source.\n")
        dotnet = self.results / "dotnet"
        dotnet.write_text(
            f"#!{sys.executable}\n"
            "import json, os, pathlib, sys, tempfile\n"
            "args = sys.argv[1:]\n"
            "assert not pathlib.Path(tempfile.gettempdir()).resolve().is_relative_to(pathlib.Path.cwd())\n"
            "if args[0] == 'build':\n"
            "    print('MSBUILDDISABLENODEREUSE=' + os.getenv('MSBUILDDISABLENODEREUSE', ''))\n"
            "    print('DOTNET_CLI_USE_MSBUILD_SERVER=' + os.getenv('DOTNET_CLI_USE_MSBUILD_SERVER', ''))\n"
            "    if os.getenv('AUTHOR_BUILD_READY'):\n"
            "        with open(os.environ['AUTHOR_BUILD_READY'], 'wb') as ready:\n"
            "            ready.write(b'R')\n"
            "        with open(os.environ['AUTHOR_BUILD_RELEASE'], 'rb') as release:\n"
            "            release.read(1)\n"
            "    if args[1].endswith('.slnf'):\n"
            "        print(json.loads(pathlib.Path(args[1]).read_text())['solution']['projects'])\n"
            "    sys.exit(int(os.getenv('BUILD_CODE', 0)))\n"
            "selection = args[args.index('--filter') + 1]\n"
            "if '--list-tests' in args:\n"
            "    assert '--no-build' in args and 'Category=MachineBound' in selection\n"
            "    assert 'FullyQualifiedName~MachineOnly' in selection or 'FullyQualifiedName~NoMatch' in selection\n"
            "    print('The following Tests are available:')\n"
            "    if 'NoMatch' in selection:\n"
            "        print('No test matches the given testcase filter')\n"
            "    else:\n"
            "        print('    Custom display name\\n    Another test')\n"
            "    sys.exit(int(os.getenv('LIST_CODE', 0)))\n"
            "if 'Category=Guard' in selection and os.getenv('EMPTY_GUARDS'):\n"
            "    sys.exit(0)\n"
            "if 'NoMatch' not in selection and 'MachineOnly' not in selection:\n"
            "    directory = pathlib.Path(args[args.index('--results-directory') + 1])\n"
            "    directory.mkdir()\n"
            "    (directory / 'fixture.trx').write_text('<TestRun><ResultSummary><Counters total=\"2\"/>"
            "</ResultSummary></TestRun>')\n"
        )
        return checkout

    def run_author_fixture(self, checkout, *args, **overrides):
        results = overrides.pop("JOB_RESULTS_DIR", None) or tempfile.mkdtemp(dir=self.results)
        output = Path(results) / "agent-check"
        previous = set(output.glob("*.json"))
        completed = subprocess.run(
            [checkout / "scripts/agent-check.sh", "verify", "--base", "HEAD", *args],
            cwd=checkout, env={
                **os.environ, "PATH": f"{self.results}{os.pathsep}{os.environ['PATH']}",
                # Never act on the compiler server of the attempt that runs these tests.
                "SharedCompilationId": "", "UseSharedCompilation": "false",
                "JOB_RESULTS_DIR": results, **overrides,
            }, capture_output=True, text=True, timeout=35,
        )
        receipts = set(output.glob("*.json")) - previous
        self.assertEqual(len(receipts), 1, completed.stdout + completed.stderr)
        receipt_path, = receipts
        receipt = json.loads(receipt_path.read_text())
        self.assertEqual(completed.returncode, receipt["exitCode"])
        self.assertIn(f"Receipt: {receipt_path}", completed.stdout)
        self.summary = completed.stdout.splitlines()[0]
        return receipt

    def test_author_builds_reverse_dependencies_and_runs_every_required_check(self):
        checkout = self.make_author_checkout()
        receipt = self.run_author_fixture(checkout, "--test", "backend", "FixtureTests")
        self.assertEqual(receipt["exitCode"], 0)
        self.assertEqual(receipt["buildScope"], "project-graph")
        self.assertIn("consumer/Consumer.csproj", receipt["projects"])
        self.assertNotIn("unrelated/Unrelated.csproj", receipt["projects"])
        self.assertEqual([step["name"] for step in receipt["steps"]],
                         ["build", *(["test"] * 6), "lint", "repository-lint"])
        self.assertEqual(receipt["steps"][-1]["command"], ["node", "scripts/lint-repository.mjs"])
        tests = [step for step in receipt["steps"] if step["name"] == "test"]
        self.assertEqual([step["matchedTests"] for step in tests], [2] * 6)
        self.assertTrue(all("--no-build" in step["command"] for step in tests))
        solution = checkout / "agent-taskboard.sln"
        solution.write_text(solution.read_text() + "\n")
        fallback = self.run_author_fixture(checkout)
        self.assertEqual(fallback["exitCode"], 0)
        self.assertEqual(fallback["buildScope"], "solution")
        self.assertIn("unrelated/Unrelated.csproj", fallback["projects"])

    def simulate_free_memory(self, available):
        # Replace the host's memory files. Without a cgroup file only meminfo counts.
        self.write_python_startup(
            "import pathlib\n"
            "real = pathlib.Path.read_text\n"
            "def read_text(path, *args, **kwargs):\n"
            "    if str(path) == '/proc/meminfo':\n"
            f"        return 'MemTotal: 100 kB\\nMemAvailable: {available} kB\\n'\n"
            "    if str(path) == '/proc/self/cgroup':\n"
            "        raise FileNotFoundError(path)\n"
            "    return real(path, *args, **kwargs)\n"
            "pathlib.Path.read_text = read_text\n"
        )
        return {"PYTHONPATH": str(self.results)}

    def start_stand_in(self, compiler_id, source="import time; print(flush=True); time.sleep(120)"):
        process = subprocess.Popen([sys.executable, "-c", source, f"-pipename:{compiler_id}"],
                                   stdout=subprocess.PIPE)
        self.addCleanup(process.stdout.close)
        self.addCleanup(process.wait)
        self.addCleanup(process.kill)
        process.stdout.readline()
        return process

    def test_author_reuses_the_compiler_of_the_attempt_above_the_memory_limit(self):
        checkout = self.make_author_checkout()
        for available, outcome in ((31, "kept"), (29, "stopped")):
            with self.subTest(available=available):
                # A unique ID keeps parallel runs of this file on one host apart.
                compiler_id = f"abc{uuid.uuid4().hex}"
                compiler = self.start_stand_in(compiler_id)
                other = self.start_stand_in(compiler_id + "d")
                results = tempfile.mkdtemp(dir=self.results)
                receipt = self.run_author_fixture(
                    checkout, SharedCompilationId=compiler_id, UseSharedCompilation="True",
                    MSBUILDDISABLENODEREUSE="0", DOTNET_CLI_USE_MSBUILD_SERVER="1",
                    JOB_RESULTS_DIR=results, **self.simulate_free_memory(available),
                )
                self.assertEqual(receipt["exitCode"], 0, receipt["diagnostics"])
                build = receipt["steps"][0]
                self.assertEqual(build["command"][3:], ["--no-restore", "-p:UseRazorBuildServer=false"])
                self.assertEqual((build["compiler"], build["freeMemoryShare"]), (outcome, available / 100))
                self.assertTrue(all("compiler" not in step for step in receipt["steps"][1:]))
                log, = (Path(results) / "agent-check").glob("verify-*.log")
                self.assertIn("MSBUILDDISABLENODEREUSE=1\nDOTNET_CLI_USE_MSBUILD_SERVER=0\n", log.read_text())
                self.assertEqual(compiler.poll(), -signal.SIGTERM if outcome == "stopped" else None)
                self.assertIsNone(other.poll())

    def test_author_uses_a_new_compiler_without_an_owned_server(self):
        checkout = self.make_author_checkout()
        for environment in ({"UseSharedCompilation": "true"},
                            {"SharedCompilationId": f"abc{uuid.uuid4().hex}", "UseSharedCompilation": "false"}):
            with self.subTest(environment=environment):
                build = self.run_author_fixture(checkout, **environment)["steps"][0]
                self.assertEqual(build["command"][3:], ["--no-restore", "--disable-build-servers"])
                self.assertEqual(build["compiler"], "new")
                self.assertNotIn("freeMemoryShare", build)

    def test_author_counts_the_processor_time_of_the_compiler_during_the_build(self):
        checkout = self.make_author_checkout()
        compiler_id = f"abc{uuid.uuid4().hex}"
        # The stand-in burns one second before the build and one more during it.
        burn = "import sys, time\ndef burn(end):\n    while time.process_time() < end: pass\n"
        trigger, done = self.results / "trigger", self.results / "done"
        for fifo in (trigger, done):
            os.mkfifo(fifo)
        self.start_stand_in(compiler_id, burn + (
            "burn(1)\nprint(flush=True)\n"
            f"open({str(trigger)!r}).read(1)\nburn(2)\nopen({str(done)!r}, 'w').write('D')\ntime.sleep(120)\n"
        ))
        receipt = self.run_author_fixture(
            checkout, SharedCompilationId=compiler_id, UseSharedCompilation="true",
            AUTHOR_BUILD_READY=str(trigger), AUTHOR_BUILD_RELEASE=str(done), **self.simulate_free_memory(90),
        )
        cpu_seconds = receipt["steps"][0]["cpuSeconds"]
        self.assertGreater(cpu_seconds, 0.9)
        self.assertLess(cpu_seconds, 1.9)

    def test_compiler_that_ignores_sigterm_is_killed(self):
        compiler_id = f"abc{uuid.uuid4().hex}"
        compiler = self.start_stand_in(compiler_id, (
            "import signal, time; signal.signal(signal.SIGTERM, signal.SIG_IGN); print(flush=True); time.sleep(120)"
        ))
        with patch.object(agent_check, "COMPILER_STOP_SECONDS", 0.3):
            self.assertTrue(agent_check.stop_compiler(compiler_id))
        self.assertEqual(compiler.wait(timeout=5), -signal.SIGKILL)

    def test_memory_rule_keeps_the_compiler_at_the_limit_and_stops_it_without_meminfo(self):
        self.assertIsNone(agent_check.free_memory_share(self.results / "missing"))
        for share, outcome in ((0.30, "kept"), (0.29, "stopped"), (None, "stopped")):
            with (self.subTest(share=share),
                  patch.object(agent_check, "free_memory_share", return_value=share),
                  patch.object(agent_check, "stop_compiler", return_value=True) as stop):
                self.assertEqual(agent_check.apply_compiler_memory_rule("abc"),
                                 {"compiler": outcome, "freeMemoryShare": share})
                self.assertEqual(stop.call_count, int(outcome == "stopped"))

    def test_free_memory_share_is_the_smallest_of_host_and_cgroups(self):
        proc, cgroups = self.results / "proc", self.results / "cgroup"
        (proc / "self").mkdir(parents=True)
        (proc / "self/cgroup").write_text("0::/worker/attempt\n")
        own, parent = cgroups / "worker/attempt", cgroups / "worker"
        own.mkdir(parents=True)

        def share(available, own_limit="max", parent_limit="max"):
            (proc / "meminfo").write_text(f"MemTotal: 100 kB\nMemFree: 1 kB\nMemAvailable: {available} kB\n")
            for group, limit in ((own, own_limit), (parent, parent_limit)):
                (group / "memory.max").write_text(f"{limit}\n")
                (group / "memory.current").write_text("9\n")
                (group / "memory.stat").write_text("anon 8\ninactive_file 1\n")
            return agent_check.free_memory_share(proc, cgroups)

        self.assertEqual(share(29), 0.29)
        self.assertEqual(share(30), 0.30)
        self.assertEqual(share(90, own_limit=10), 0.20)
        self.assertEqual(share(90, parent_limit=10), 0.20)
        self.assertEqual(share(10, own_limit=10), 0.10)

    def test_author_failed_build_skips_tests_but_runs_lint(self):
        receipt = self.run_author_fixture(self.make_author_checkout(), BUILD_CODE="7")
        self.assertEqual(receipt["exitCode"], 7)
        self.assertEqual([step["name"] for step in receipt["steps"]], ["build", "lint", "repository-lint"])

    def test_author_accepts_unignored_output_inside_the_checkout(self):
        checkout = self.make_author_checkout()
        results = checkout / "local-results"
        for _ in range(2):
            receipt = self.run_author_fixture(checkout, JOB_RESULTS_DIR=str(results))
            self.assertEqual(receipt["exitCode"], 0)
            self.assertEqual(receipt["buildScope"], "project-graph")
        (results / "agent-check" / "unrelated.cs").touch()
        receipt = self.run_author_fixture(checkout, JOB_RESULTS_DIR=str(results))
        self.assertEqual(receipt["exitCode"], 0)
        self.assertEqual(receipt["buildScope"], "solution")

    def test_author_ignores_changing_artifacts_from_another_results_directory(self):
        checkout = self.make_author_checkout()
        first_results = checkout / "first-results"
        second_results = checkout / "second-results"
        ready, release, queued = (self.results / name for name in ("ready", "release", "queued"))
        for fifo in (ready, release, queued):
            os.mkfifo(fifo)
        # A worker starts after its caller fingerprints the checkout and before
        # it takes the output lock. Hold the first build across that window.
        self.write_python_startup(
            "import os, sys\n"
            "if sys.argv[1:2] == ['--worker']:\n"
            "    with open(os.environ['AUTHOR_WORKER_QUEUED'], 'wb') as queued:\n"
            "        queued.write(b'Q')\n"
        )
        with (
            open(ready, "r+b", buffering=0, opener=self.open_fifo) as started,
            open(release, "r+b", buffering=0, opener=self.open_fifo) as finish,
            open(queued, "r+b", buffering=0, opener=self.open_fifo) as waiting,
            ThreadPoolExecutor(max_workers=2) as threads,
        ):
            first_run = threads.submit(
                self.run_author_fixture, checkout, JOB_RESULTS_DIR=str(first_results),
                AUTHOR_BUILD_READY=str(ready), AUTHOR_BUILD_RELEASE=str(release),
            )
            try:
                self.assertTrue(select.select([started], [], [], 10)[0], "first build did not start")
                self.assertEqual(started.read(1), b"R")
                log, = (first_results / "agent-check").glob("verify-*.log")
                previous_size = log.stat().st_size
                second_run = threads.submit(
                    self.run_author_fixture, checkout, JOB_RESULTS_DIR=str(second_results),
                    PYTHONPATH=str(self.results), AUTHOR_WORKER_QUEUED=str(queued),
                )
                self.assertTrue(select.select([waiting], [], [], 10)[0], "second worker did not start")
                self.assertEqual(waiting.read(1), b"Q")
            finally:
                finish.write(b"R")
            first = first_run.result()
            second = second_run.result()
        self.assertGreater(log.stat().st_size, previous_size)
        self.assertEqual(second["exitCode"], 0, second["diagnostics"])
        self.assertEqual(first["exitCode"], 0, first["diagnostics"])
        self.assertEqual(second["inputFingerprint"], first["inputFingerprint"])
        self.assertEqual(second["buildScope"], "project-graph")

    def test_author_accepts_unignored_tmpdir_inside_the_checkout(self):
        checkout = self.make_author_checkout()
        scratch = checkout / "local-tmp"
        scratch.mkdir()
        receipt = self.run_author_fixture(checkout, TMPDIR=str(scratch))
        self.assertEqual(receipt["exitCode"], 0, receipt["diagnostics"])
        self.assertEqual(receipt["buildScope"], "project-graph")
        self.assertEqual(list(scratch.iterdir()), [])

    def test_author_detects_drift_in_untracked_fixtures_named_like_artifacts(self):
        checkout = self.make_author_checkout()
        results = checkout / "local-results"
        output = results / "agent-check"
        output.mkdir(parents=True)
        for name in ("verify-fixture.json", "verify-fixture.log", ".verify-fixture.tmp"):
            with self.subTest(name=name):
                fixture = output / name
                fixture.write_text("Untracked source fixture.\n")
                stale = self.run_author_fixture(checkout, JOB_RESULTS_DIR=str(results), EDIT_INPUT=str(fixture))
                self.assertEqual(stale["exitCode"], 1, stale["diagnostics"])
                self.assertEqual(stale["buildScope"], "solution")
                self.assertIn("Worktree inputs changed during verification. Run verification again.",
                              stale["diagnostics"])

        stale = self.run_author_fixture(
            checkout, JOB_RESULTS_DIR=str(checkout / "other-results"), EDIT_INPUT=str(fixture),
        )
        self.assertEqual(stale["exitCode"], 1, stale["diagnostics"])
        self.assertIn("Worktree inputs changed during verification. Run verification again.",
                      stale["diagnostics"])

    def test_author_rejects_drift_after_the_worker_finishes(self):
        checkout = self.make_author_checkout()
        git = self.results / "git"
        real_git = shutil.which("git")
        git.write_text(
            f"#!{sys.executable}\n"
            "import os, pathlib, sys\n"
            "if sys.argv[1:3] == ['ls-files', '--others']:\n"
            "    counter = pathlib.Path(__file__).with_suffix('.count')\n"
            "    count = int(counter.read_text()) + 1 if counter.exists() else 1\n"
            "    counter.write_text(str(count))\n"
            "    if count == 4:\n"
            "        pathlib.Path('sample/Source.cs').write_text('// Late edit.\\n')\n"
            f"os.execv({real_git!r}, [{real_git!r}, *sys.argv[1:]])\n"
        )
        git.chmod(0o700)
        stale = self.run_author_fixture(checkout)
        self.assertEqual(stale["exitCode"], 1)
        self.assertIn("Worktree inputs changed before the result was returned.", stale["diagnostics"])
        self.assertEqual([step["exitCode"] for step in stale["steps"]], [0] * 8)
        retry = self.run_author_fixture(checkout)
        self.assertEqual(retry["exitCode"], 0)
        self.assertIn("--no-incremental", retry["steps"][0]["command"])

    def test_author_requires_a_match_for_each_focused_filter(self):
        receipt = self.run_author_fixture(self.make_author_checkout(), "--test", "backend", "NoMatch",
                                          "--test", "backend", "PassingTests")
        self.assertEqual(receipt["exitCode"], 1)
        self.assertEqual(receipt["steps"][1]["matchedTests"], 0)
        self.assertEqual(receipt["steps"][1]["exitCode"], 1)
        guards = [step for step in receipt["steps"][3:] if step["name"] == "test"]
        self.assertEqual([step["matchedTests"] for step in guards], [2] * 5)

    def test_author_skips_machine_only_and_runs_mixed_class(self):
        receipt = self.run_author_fixture(self.make_author_checkout(), "--test", "backend", "MachineOnly",
                                          "--test", "backend", "MixedTests")
        self.assertEqual(receipt["exitCode"], 0, receipt["diagnostics"])
        self.assertIn("Skipped MachineOnly (2 MachineBound)", self.summary)
        skipped, mixed = receipt["steps"][1:3]
        self.assertEqual(skipped["matchedTests"], 0)
        self.assertEqual(skipped["exitCode"], 0)
        self.assertEqual(skipped["testClass"], "MachineOnly")
        self.assertEqual(skipped["skipReason"], "MachineBound")
        self.assertEqual(skipped["excludedTests"], 2)
        self.assertEqual(mixed["matchedTests"], 2)
        self.assertNotIn("skipReason", mixed)
        self.assertIn("(Category!=MachineBound)&(FullyQualifiedName~MixedTests)", mixed["command"])

    def test_author_rejects_all_named_filters_skipped_even_with_passing_guards(self):
        receipt = self.run_author_fixture(self.make_author_checkout(), "--test", "backend", "MachineOnly",
                                          "--test", "runner", "MachineOnlyToo")
        self.assertEqual(receipt["exitCode"], 1)
        self.assertIn("No named test ran", self.summary)
        self.assertIn("MachineOnlyToo", self.summary)
        self.assertTrue(all(step["exitCode"] == 0 for step in receipt["steps"]))
        self.assertTrue(any("No named test ran" in line for line in receipt["diagnostics"]))

    def test_author_rejects_failed_discovery_even_with_partial_output(self):
        receipt = self.run_author_fixture(self.make_author_checkout(), "--test", "backend", "MachineOnly",
                                          "--test", "backend", "PassingTests", LIST_CODE="7")
        self.assertEqual(receipt["exitCode"], 7)
        self.assertNotIn("skipReason", receipt["steps"][1])

    def test_author_keeps_empty_guards_red_with_skipped_and_passing_classes(self):
        receipt = self.run_author_fixture(self.make_author_checkout(), "--test", "backend", "MachineOnly",
                                          "--test", "backend", "PassingTests", EMPTY_GUARDS="1")
        self.assertEqual(receipt["exitCode"], 1)
        self.assertEqual([step["exitCode"] for step in receipt["steps"][1:7]], [0, 0, 1, 1, 1, 1])

    def test_author_withholds_success_when_inputs_change_and_rebuilds_on_retry(self):
        checkout = self.make_author_checkout()
        stale = self.run_author_fixture(checkout, EDIT_INPUT="sample/Source.cs")
        self.assertEqual(stale["exitCode"], 1)
        self.assertTrue(any("changed during verification" in detail for detail in stale["diagnostics"]))
        retry = self.run_author_fixture(checkout)
        self.assertEqual(retry["exitCode"], 0)
        self.assertEqual(retry["buildScope"], "solution")
        self.assertIn("--no-incremental", retry["steps"][0]["command"])
        clean = self.run_author_fixture(checkout)
        self.assertEqual(clean["buildScope"], "project-graph")

    def test_author_requires_filters_for_changed_tests(self):
        checkout = self.make_author_checkout()
        test_dir = checkout / "runner.Tests"
        (test_dir / "AddedTests.cs").write_text("// New test source.\n")
        missing = self.run_author_fixture(checkout)
        self.assertEqual(missing["exitCode"], 1)
        self.assertEqual(missing["steps"], [])
        selected = self.run_author_fixture(checkout, "--test", "runner", "AddedTests")
        self.assertEqual(selected["exitCode"], 0)

    def make_reading_checkout(self, record=None):
        """An author checkout whose base holds documents, a frontend and the record of their guard readers."""
        checkout = self.make_author_checkout()
        (checkout / "sample/Source.cs").write_text("// Base source.\n")
        record = record if record is not None else {
            "frontend": {"backend.Tests": ["ScreenTests"]},
            "docs": {"backend.Tests": ["GuideTests"], "runner.Tests": ["Outer+RunbookTests"]},
            "root": {"backend.Tests": ["ReadmeTests"]},
            "undetermined": {"backend.Tests": ["TreeTests"]},
        }
        for path, text in {
            "backend.Tests/Architecture/agent-check-guard-readers.json": json.dumps(record), "README.md": "Base.\n",
            "frontend/src/app.ts": "// Base.\n", "docs/guide.md": "Base.\n", "docs/routes/list.json": "{}\n",
            "sample/Sample.csproj": '<Project><ItemGroup><Content Include="..\\docs\\routes\\*.json" /></ItemGroup></Project>',
            "runner.Tests/AgentRunner.Tests.csproj":
                '<Project><ItemGroup><ProjectReference Include="../consumer/Consumer.csproj" /></ItemGroup></Project>',
        }.items():
            (checkout / path).parent.mkdir(parents=True, exist_ok=True)
            (checkout / path).write_text(text)
        git = ["git", "-C", checkout]
        subprocess.run([*git, "add", "."], check=True)
        subprocess.run([*git, "-c", "user.name=Agent check fixture", "-c", "user.email=fixture@example.invalid",
                        "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null",
                        "commit", "-qm", "Add documents and a frontend"], check=True)
        return checkout

    def assert_reduced(self, receipt, places, guard_classes):
        self.assertEqual(receipt["exitCode"], 0, receipt["diagnostics"])
        self.assertEqual(receipt["checkScope"], "reduced")
        self.assertEqual(receipt["changedPlaces"], places)
        self.assertEqual(receipt["guardClasses"], guard_classes)
        self.assertIn("were left out", receipt["checkScopeReason"])
        self.assertIn(f".NET checks reduced to {sum(map(len, guard_classes.values()))} guard classes for "
                      f"{', '.join(places)}", self.summary)
        self.assertEqual([step["name"] for step in receipt["steps"][-2:]], ["lint", "repository-lint"])
        filters = {step["command"][2]: step["command"][5] for step in receipt["steps"]
                   if step["name"] == "test" and "testClass" not in step}
        self.assertEqual(filters, {
            project: "(Category!=MachineBound)&((FullyQualifiedName~.Architecture.|Category=Guard)&("
                     + "|".join(f"FullyQualifiedName~.{name}." for name in names) + "))"
            for project, names in guard_classes.items()})

    def assert_full(self, receipt, reason):
        self.assertEqual(receipt["exitCode"], 0, receipt["diagnostics"])
        self.assertEqual(receipt["checkScope"], "full")
        self.assertIn(reason, receipt["checkScopeReason"])
        self.assertNotIn("reduced", self.summary)
        guards = [step["command"][2] for step in receipt["steps"] if step["name"] == "test"
                  and step["command"][5] == "(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard)"]
        self.assertEqual(guards, ["backend.Tests/OrchestratorApi.Tests.csproj", *agent_check.OTHER_PROJECTS.values()])

    def test_author_runs_only_the_recorded_readers_of_a_changed_place(self):
        backend, runner = "backend.Tests/OrchestratorApi.Tests.csproj", "runner.Tests/AgentRunner.Tests.csproj"
        checkout = self.make_reading_checkout()
        cases = [
            (["frontend/src/app.ts"], ["frontend"], {backend: ["ScreenTests", "TreeTests"]}),
            (["docs/guide.md"], ["docs"], {backend: ["GuideTests", "TreeTests"], runner: ["Outer+RunbookTests"]}),
            (["README.md"], ["root"], {backend: ["ReadmeTests", "TreeTests"]}),
            (["frontend/src/new.ts", "docs/guide.md"], ["frontend", "docs"],
             {backend: ["GuideTests", "ScreenTests", "TreeTests"], runner: ["Outer+RunbookTests"]}),
        ]
        for changed, places, guard_classes in cases:
            with self.subTest(changed=changed):
                for path in changed:
                    (checkout / path).write_text("Changed.\n")
                receipt = self.run_author_fixture(checkout)
                self.assert_reduced(receipt, places, guard_classes)
                self.assertEqual(receipt["steps"][0]["name"], "build")
                self.assertEqual(receipt["buildScope"], "project-graph")
                # Only the test projects in use and what they reference.
                self.assertEqual(receipt["projects"], sorted([backend, *([runner, "consumer/Consumer.csproj",
                                 "sample/Sample.csproj"] if runner in guard_classes else [])]))
                subprocess.run(["git", "-C", checkout, "checkout", "-q", "."], check=True)
                subprocess.run(["git", "-C", checkout, "clean", "-qfd"], check=True)

    def test_author_keeps_every_check_for_other_paths_and_project_inputs(self):
        checkout = self.make_reading_checkout()
        cases = [
            ("sample/Source.cs", "sample/Source.cs is not"), ("frontend/Tool.cs", "frontend/Tool.cs is not"),
            ("scripts/tool.mjs", "scripts/tool.mjs is not"), ("prompts/run.md", "prompts/run.md is not"),
            ("LICENSE", "LICENSE is not"), ("docs/routes/list.json", "takes docs/routes/list.json as an input"),
        ]
        for path, reason in cases:
            with self.subTest(path=path):
                (checkout / path).parent.mkdir(exist_ok=True)
                (checkout / path).write_text("// Changed.\n")
                (checkout / "frontend/src/app.ts").write_text("// Changed.\n")
                self.assert_full(self.run_author_fixture(checkout), reason)
                subprocess.run(["git", "-C", checkout, "checkout", "-q", "."], check=True)
                subprocess.run(["git", "-C", checkout, "clean", "-qfd"], check=True)

    def test_author_full_and_recovery_keep_every_check_for_a_document(self):
        checkout = self.make_reading_checkout()
        (checkout / "docs/guide.md").write_text("Changed.\n")
        full = self.run_author_fixture(checkout, "--full")
        self.assert_full(full, "--full")
        self.assertEqual(full["buildScope"], "solution")
        stale = self.run_author_fixture(checkout, EDIT_INPUT="docs/guide.md")
        self.assertEqual((stale["exitCode"], stale["checkScope"]), (1, "reduced"))
        retry = self.run_author_fixture(checkout)
        self.assert_full(retry, "interrupted check")
        self.assertEqual(retry["buildScope"], "solution")
        self.assertIn("--no-incremental", retry["steps"][0]["command"])
        self.assertEqual(self.run_author_fixture(checkout)["checkScope"], "reduced")

    def test_author_without_a_dotnet_test_skips_the_build_and_keeps_its_marker(self):
        checkout = self.make_reading_checkout({"frontend": {}, "docs": {}, "root": {}, "undetermined": {}})
        (checkout / "frontend/src/app.ts").write_text("// Changed.\n")
        info = checkout.stat()
        key = hashlib.sha256(os.fsencode(checkout) + f":{info.st_dev}:{info.st_ino}".encode()).hexdigest()
        marker = Path("/tmp") / f"agent-check-outputs-{os.getuid()}" / key
        # The lint step sets the marker, as a check that stopped during its build would leave it.
        receipt = self.run_author_fixture(checkout, EDIT_INPUT=str(marker))
        self.assert_reduced(receipt, ["frontend"], {})
        self.assertEqual((receipt["buildScope"], receipt["projects"]), ("none", []))
        self.assertEqual([step["name"] for step in receipt["steps"]], ["lint", "repository-lint"])
        self.assertIn("no .NET build", self.summary)
        self.assertEqual(marker.read_bytes(), b"\n")
        self.assert_full(self.run_author_fixture(checkout), "interrupted check")

        named = self.run_author_fixture(checkout, "--test", "runner", "NamedTests")
        self.assert_reduced(named, ["frontend"], {})
        self.assertEqual([step["name"] for step in named["steps"]], ["build", "test", "lint", "repository-lint"])
        self.assertEqual(named["steps"][1]["testClass"], "NamedTests")
        self.assertEqual(named["projects"], ["consumer/Consumer.csproj", "runner.Tests/AgentRunner.Tests.csproj",
                                             "sample/Sample.csproj"])

    def test_author_keeps_a_reduced_guard_run_without_a_match_red(self):
        checkout = self.make_reading_checkout()
        (checkout / "frontend/src/app.ts").write_text("// Changed.\n")
        receipt = self.run_author_fixture(checkout, EMPTY_GUARDS="1")
        self.assertEqual((receipt["exitCode"], receipt["checkScope"]), (1, "reduced"))

    def test_project_inputs_cover_wildcards_properties_and_commands(self):
        checkout = self.results / "inputs"
        (checkout / "app").mkdir(parents=True)
        (checkout / "app/App.csproj").write_text(
            '<Project><PropertyGroup><Root>../frontend/</Root></PropertyGroup>'
            '<ItemGroup><None Include="../docs/a/**/*.md;..\\docs\\one.md" /><Content Update="$(Root)shared/?.txt" />'
            '<EmbeddedResource Include="$(MSBuildThisFileDirectory)../docs/two.md" /></ItemGroup><!-- docs/comment.md -->'
            '<Target Name="T"><Exec Command="git log -- docs/stamp.md" /></Target></Project>')
        taken = {Path(path) for path in ("docs/a/b/c.md", "docs/a/d.md", "docs/one.md", "docs/two.md",
                                         "docs/stamp.md", "frontend/shared/x.txt")}
        other = {Path(path) for path in ("docs/a/b.txt", "docs/comment.md", "docs/b/c.md", "frontend/shared/xy.txt")}
        cwd = os.getcwd()
        os.chdir(checkout)
        try:
            self.assertEqual(agent_check.scope.project_inputs(taken | other, {Path("app/App.csproj")}), (taken, None))
        finally:
            os.chdir(cwd)

    def test_project_inputs_resolve_known_properties_and_report_unknown_ones(self):
        checkout = self.results / "properties"
        (checkout / "app").mkdir(parents=True)
        (checkout / "Directory.Build.props").write_text(
            '<Project><PropertyGroup><SharedRoot>$(MSBuildThisFileDirectory)docs</SharedRoot>'
            "<Framework>net10.0</Framework></PropertyGroup></Project>")
        routes, other = Path("docs/routes/list.json"), Path("docs/guide.md")
        own = "<PropertyGroup><SomeRoot>../docs</SomeRoot></PropertyGroup>"
        optional = "<PropertyGroup Condition=\"'$(CI)' == ''\"><SomeRoot>../frontend</SomeRoot></PropertyGroup>"
        computed = '<Target Name="T"><Exec Command="x"><Output TaskParameter="ConsoleOutput" PropertyName="SomeRoot" /></Exec></Target>'
        cases = [
            # (project content, Include, the unresolved expression or None)
            (own, "$(SomeRoot)/routes/*.json", None),
            (own, "$(someroot)\\routes\\*.json", None),
            (own + optional, "$(SomeRoot)/routes/*.json", None),
            ("", "$(SharedRoot)/routes/*.json", None),
            ("", "$(MSBuildProjectDirectory)/../docs/routes/*.json", None),
            ("<PropertyGroup><Files>x.txt;../docs/routes/*.json</Files></PropertyGroup>", "$(Files)", None),
            ("", "$(SomeRoot)/routes/*.json", "$(SomeRoot)"),
            ("", "../lib/$(SomeRoot)/*.json", "$(SomeRoot)"),
            (optional, "$(SomeRoot)/routes/*.json", "$(SomeRoot)"),
            (own + computed, "$(SomeRoot)/routes/*.json", "$(SomeRoot)"),
            ("<PropertyGroup><A>$(B)</A><B>$(A)</B></PropertyGroup>", "$(A)/routes/*.json", "$(A)"),
            ("", "$([System.IO.Path]::GetFullPath('x'))/*.json", "$([System.IO.Path]"),
        ]
        cwd = os.getcwd()
        os.chdir(checkout)
        try:
            files = {Path("app/App.csproj"), Path("Directory.Build.props")}
            for content, include, unknown in cases:
                with self.subTest(content=content, include=include):
                    Path("app/App.csproj").write_text(
                        f'<Project>{content}<ItemGroup><Content Include="{include}" /></ItemGroup></Project>')
                    taken, unresolved = agent_check.scope.project_inputs({routes, other}, files)
                    places, reason = agent_check.scope.read_scope({routes, other}, files, False, False)
                    self.assertIsNone(places)
                    if unknown is None:
                        self.assertEqual((taken, unresolved), ({routes}, None))
                    else:
                        self.assertEqual(taken, set())
                        self.assertIn(f"app/App.csproj names an input through {unknown}", reason)
            # A build output path of known parts takes no document.
            Path("app/App.csproj").write_text(
                '<Project><ItemGroup><None Include="../lib/bin/$(Configuration)/$(Framework)/a.dll" /></ItemGroup></Project>')
            self.assertEqual(agent_check.scope.read_scope({routes}, files, False, False), (["docs"], None))
            # An item of an imported file starts in the folder of the project.
            Path("app/App.csproj").write_text("<Project />")
            Path("Directory.Build.props").write_text(
                '<Project><ItemGroup><Content Include="../docs/routes/*.json" /></ItemGroup></Project>')
            self.assertEqual(agent_check.scope.project_inputs({routes, other}, files), ({routes}, None))
        finally:
            os.chdir(cwd)

    def test_recorded_classes_of_a_split_backend_run_in_the_project_that_declares_them(self):
        checkout = self.split_checkout()
        folder = checkout / "backend.Tests/Guards"
        folder.rename(checkout / "backend.Tests/Files")
        (checkout / agent_check.scope.GUARD_READERS).parent.mkdir()
        (checkout / agent_check.scope.GUARD_READERS).write_text(json.dumps(
            {"frontend": {"backend.Tests": ["LayerTests", "LeaseTests"]}, "undetermined": {}}))
        cwd = os.getcwd()
        os.chdir(checkout)
        try:
            with patch.object(agent_check, "ROOT", checkout):
                _, classes = agent_check.guard_tests(["frontend"])
        finally:
            os.chdir(cwd)
        self.assertEqual({str(project): names for project, names in classes.items()}, {
            "backend.Tests/Files/OrchestratorApi.Guards.Tests.csproj": ["LayerTests"],
            "backend.Tests/Runner/OrchestratorApi.Runner.Tests.csproj": ["LeaseTests"]})

    def test_playwright_failures_keep_each_browser_and_its_first_assertion(self):
        # Substitute only the package manager. The wrapper still launches the
        # frontend-e2e command and summarizes its failed command log.
        shutil.copy2(SCRIPT.with_name("npm-frontend.sh"), self.fixture_script.parent)
        (self.fixture_script.parent.parent / "frontend").mkdir()
        corepack = self.results / "corepack"
        corepack.symlink_to(self.results / "dotnet")
        result = self.run_fixture(
            "  1) [chromium] › e2e/example.spec.ts:13:3 › opens the panel ──\n"
            "     Error: expect(locator).toBeVisible() failed\n"
            "  2) [firefox] › e2e/example.spec.ts:13:3 › opens the panel ──\n"
            "     Error: expect(locator).toBeVisible() failed\n",
            1, "frontend-e2e", "e2e/example.spec.ts",
        )
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertEqual(result.stdout.splitlines()[1:], [
            "Failed [chromium] › e2e/example.spec.ts:13:3 › opens the panel ── | Error: expect(locator).toBeVisible() failed",
            "Failed [firefox] › e2e/example.spec.ts:13:3 › opens the panel ── | Error: expect(locator).toBeVisible() failed",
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
                            self.assertEqual(self.read_remote_request(body), {"capabilities": True})
                            conn.sendall(b'{"capability":"named-author-check-v1"}\n')
                            request = self.read_remote_request(body)
                            conn.sendall(json.dumps({"receipt": receipt}).encode())
                            return request

                    response = thread.submit(respond)
                    result = subprocess.run([SCRIPT, name, "--remote", *options], capture_output=True, text=True,
                                            env={**os.environ, "STUDIO_AUTHOR_CHECK_SOCKET": str(address),
                                                 "JOB_RESULTS_DIR": str(self.results)}, timeout=10)
                    request = response.result()
                    self.assertEqual(request["name"], name)
                    self.assertEqual(request.get("testClass"), receipt.get("testClass"))
                    self.assertEqual(request.get("timeoutSeconds"), 30 if options else None)
                    self.assertEqual(request["helperSha256"],
                                     hashlib.sha256(SCRIPT.with_name("agent-check-remote").read_bytes()).hexdigest())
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

    @staticmethod
    def read_remote_request(body):
        size, = struct.unpack(">I", body.read(4))
        return json.loads(body.read(size))

    def test_new_remote_client_sends_only_plain_build_to_a_legacy_host(self):
        address = str(self.results / "legacy.sock")
        receipt = {"checkId": "legacy", "status": "passed", "tree": "a" * 40,
                   "inputBytes": 10, "planDigest": "b" * 64}
        with socket.socket(socket.AF_UNIX) as server, ThreadPoolExecutor(max_workers=1) as thread:
            server.bind(address)
            server.listen(1)
            server.settimeout(5)

            invocations = [
                ["frontend-lint", "--remote"],
                ["build", "--remote", "--timeout-seconds", "15"],
                ["build", "--auto"],
                ["build", "--remote", "--replaces-local"],
            ]

            def legacy_host():
                probes = ({"error": "only build is supported"},) * (len(invocations) + 1)
                for reply in (*probes, {"receipt": receipt}):
                    with server.accept()[0] as connection, connection.makefile("rb") as body:
                        connection.settimeout(5)
                        request = self.read_remote_request(body)
                        if "receipt" in reply:
                            self.assertEqual(set(request), {"name", "requestId", "additions", "reconnect"})
                            self.assertEqual(request["name"], "build")
                        else:
                            self.assertEqual(request, {"capabilities": True})
                        connection.sendall(json.dumps(reply).encode())

            response = thread.submit(legacy_host)
            env = {**os.environ, "STUDIO_AUTHOR_CHECK_SOCKET": address, "JOB_RESULTS_DIR": str(self.results)}
            for arguments in invocations:
                result = subprocess.run([SCRIPT, *arguments], env=env,
                                        capture_output=True, text=True, timeout=8)
                self.assertEqual(result.returncode, 2, result.stderr)
                self.assertIn("lacks named-author-check-v1", result.stdout)
            build = subprocess.run([SCRIPT, "build", "--remote"], env=env,
                                   capture_output=True, text=True, timeout=8)
            self.assertEqual(build.returncode, 0, build.stderr)
            response.result()

    def test_missing_remote_helper_exits_unavailable(self):
        wrapper = self.results / "agent-check.sh"
        shutil.copy2(SCRIPT, wrapper)
        result = subprocess.run([wrapper, "build", "--remote"], capture_output=True, text=True, timeout=5)
        self.assertEqual(result.returncode, 2)
        self.assertIn("helper is missing or unreadable", result.stdout)

    def test_auto_launches_local_only_after_a_pre_submission_decision(self):
        address = self.results / "route.sock"
        calls = self.results / "calls"
        plan = {"timeoutSeconds": 30, "steps": [{"command": f"touch {calls}"}]}

        def respond(server, reply):
            with server.accept()[0] as conn, conn.makefile("rb") as body:
                conn.settimeout(10)
                self.assertEqual(self.read_remote_request(body), {"capabilities": True})
                conn.sendall(b'{"capability":"named-author-check-v1"}\n')
                request = self.read_remote_request(body)
                self.assertEqual(request["helperSha256"],
                                 hashlib.sha256(SCRIPT.with_name("agent-check-remote").read_bytes()).hexdigest())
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
                    patch.object(agent_check, "run_command", return_value=(124, True, 0.0)) as run,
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

    def test_killed_supervisor_keeps_the_flight_until_its_command_finishes(self):
        self.assert_active_after_kill(kill_owner=False, kill_worker=False, kill_supervisor=True)

    def test_killed_worker_and_supervisor_keep_the_flight_until_its_command_finishes(self):
        self.assert_active_after_kill(kill_owner=False, kill_worker=True, kill_supervisor=True)

    def test_killed_worker_and_supervisor_keep_the_flight_without_pidfd_open(self):
        self.assert_active_after_kill(
            kill_owner=False, kill_worker=True, kill_supervisor=True,
            python_startup='import os\nif hasattr(os, "pidfd_open"):\n    del os.pidfd_open\n',
        )

    def test_killed_worker_and_supervisor_keep_the_flight_when_pidfd_open_returns_enosys(self):
        self.assert_active_after_kill(
            kill_owner=False, kill_worker=True, kill_supervisor=True,
            python_startup=PIDFD_ENOSYS_STARTUP,
        )

    def test_later_check_replaces_an_interrupted_flight_when_pidfd_open_returns_enosys(self):
        self.assert_active_after_kill(
            kill_owner=True, kill_worker=True, kill_supervisor=True,
            python_startup=PIDFD_ENOSYS_STARTUP,
        )

    def test_short_registration_write_still_publishes_the_worker_failure(self):
        # Inject a partial write only in the launcher, after it starts.
        self.write_python_startup(
            'import os, sys\n'
            'if sys.argv[1:2] == ["--exec-command"]:\n'
            '    write = os.write\n'
            '    def short_registration(fd, data):\n'
            '        return write(fd, data[:5]) if data.startswith(b\'{"pid"\') else write(fd, data)\n'
            '    os.write = short_registration\n'
        )
        with patch.dict(os.environ, {"PYTHONPATH": str(self.results)}):
            result = self.run_fixture("Build should not start\n", 0, "build")
        self.assertEqual(result.returncode, 1, result.stderr)
        self.assertIn("Error: Incomplete check command registration", result.stdout)
        log = Path(result.stdout.split(" | log: ")[1].splitlines()[0])
        self.assertNotIn("Build should not start", log.read_text())

    def write_python_startup(self, source):
        (self.results / "sitecustomize.py").write_text(source)

    @staticmethod
    def open_fifo(path, flags):
        return os.open(path, flags | os.O_NONBLOCK)

    def assert_active_after_kill(self, *, kill_owner, kill_worker, kill_supervisor=False, python_startup=None):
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
        if python_startup:
            self.write_python_startup(python_startup)
            env["PYTHONPATH"] = str(self.results)
        with (
            open(ready, "r+b", buffering=0, opener=self.open_fifo) as started,
            open(release, "r+b", buffering=0, opener=self.open_fifo) as finish,
        ):
            with subprocess.Popen([self.fixture_script, "build"], env=env, stdout=subprocess.PIPE) as owner:
                try:
                    self.assertTrue(select.select([started], [], [], 10)[0], "check did not start")
                    self.assertEqual(started.read(1), b"R")
                    if kill_worker or kill_supervisor:
                        worker = int(subprocess.check_output(
                            ["ps", "--no-headers", "-o", "pid", "--ppid", str(owner.pid)],
                            text=True, timeout=5,
                        ))
                    if kill_supervisor:
                        supervisor = int(subprocess.check_output(
                            ["ps", "--no-headers", "-o", "pid", "--ppid", str(worker)],
                            text=True, timeout=5,
                        ))
                    if kill_owner:
                        owner.kill()
                        owner.wait(timeout=5)
                    if kill_worker:
                        os.kill(worker, signal.SIGKILL)
                    if kill_supervisor:
                        os.kill(supervisor, signal.SIGKILL)
                    if kill_owner and kill_worker:
                        owner.communicate(timeout=10)
                    elif kill_worker or kill_supervisor:
                        self.assertFalse(select.select([owner.stdout], [], [], 0.2)[0])
                    state = self.results / f"agent-check-{os.getuid()}"
                    active, = (path for path in state.iterdir() if path.name != "gate")
                    with (state / "gate").open("a+b") as gate:
                        agent_check.fcntl.flock(gate, agent_check.fcntl.LOCK_EX)
                        flight = agent_check.join_flight(active)
                    self.assertIsNotNone(flight, "a surviving command lost its flight")
                    with flight:
                        finish.write(b"done\n")
                        if python_startup and kill_owner:
                            agent_check.wait_for_interrupted_command(flight.fileno())
                        stdout, _ = owner.communicate(timeout=10)
                        agent_check.fcntl.flock(flight, agent_check.fcntl.LOCK_SH)
                        if kill_worker:
                            self.assertNotIsInstance(agent_check.flight_record(flight.fileno()), list)
                            if not kill_owner:
                                self.assertIn(b" | FAIL | interrupted", stdout)
                        else:
                            code, summary = agent_check.flight_record(flight.fileno())
                            if kill_supervisor:
                                self.assertEqual(code, 1)
                                self.assertIn("Error: check command supervisor was interrupted", summary)
                            else:
                                self.assertEqual(code, 0)
                                self.assertIn(" | PASS | ", summary)
                    if python_startup and kill_owner:
                        # With the owner and worker gone, the active file remains.
                        # A later wrapper invocation must retire it and run again.
                        self.assertTrue(active.exists())
                        dotnet.write_text("#!/bin/sh\nexit 0\n")
                        later = subprocess.run(
                            [SCRIPT, "build"], env=env, capture_output=True, text=True, timeout=10,
                        )
                        self.assertEqual(later.returncode, 0, later.stderr)
                        self.assertIn(" | PASS | ", later.stdout)
                finally:
                    finish.write(b"done\n")
                    if owner.poll() is None:
                        owner.kill()
                    owner.communicate(timeout=10)

    def test_guards_cover_each_review_plan_dotnet_project(self):
        project_config = (SCRIPT.parent.parent / ".agent-studio/project.yml").read_text()
        test_section = project_config.split("  test:\n", 1)[1].split("  lint:\n", 1)[0]
        projects = re.findall(r"(?m)^    - dotnet test (\S+) --no-build", test_section)
        # After the split of backend.Tests (AGT-4750) its guards run in its Guards project only.
        guards = [project for project in projects if re.fullmatch(r"backend\.Tests/Guards/[^/]+\.csproj", project)]
        expected = []
        for project in projects:
            listed = guards if guards and project.startswith("backend.Tests/") else [project]
            expected.extend(listed if listed[0] not in expected else [])
        _, commands = agent_check.check_commands(agent_check.parse_check(["guards"]))
        self.assertEqual([command[2] for command in commands], expected)
        guard_filter = "(Category!=MachineBound)&(FullyQualifiedName~.Architecture.|Category=Guard)"
        self.assertEqual([command[-1] for command in commands], [guard_filter] * len(expected))

    def split_checkout(self):
        """A checkout with backend.Tests split into an area, Guards and Support (AGT-4750)."""
        checkout = self.results / "split"
        for name, source in (("Runner", "public sealed class LeaseTests { }"),
                             ("Guards", "internal sealed partial class LayerTests { }"),
                             ("Support", "public static class Builders { }")):
            folder = checkout / "backend.Tests" / name
            (folder / "obj").mkdir(parents=True)
            (folder / f"OrchestratorApi.{name}.Tests.csproj").write_text("<Project />")
            (folder / "obj" / "Stale.csproj").write_text("<Project />")
            (folder / f"{name}.cs").write_text(f"namespace AgentStudio.Tests;\n{source}\n")
        return checkout

    def test_split_backend_projects_get_area_aliases_and_guards_run_in_the_guards_project(self):
        checkout = self.split_checkout()
        with patch.object(agent_check, "ROOT", checkout):
            aliases = agent_check.project_aliases()
            self.assertEqual([str(project) for project in aliases["backend"]], [
                "backend.Tests/Guards/OrchestratorApi.Guards.Tests.csproj",
                "backend.Tests/Runner/OrchestratorApi.Runner.Tests.csproj",
                "backend.Tests/Support/OrchestratorApi.Support.Tests.csproj",
            ])
            self.assertEqual(aliases["backend-runner"], [Path("backend.Tests/Runner/OrchestratorApi.Runner.Tests.csproj")])
            _, guards = agent_check.check_commands(agent_check.parse_check(["guards"]))
            self.assertEqual([command[2] for command in guards], [
                "backend.Tests/Guards/OrchestratorApi.Guards.Tests.csproj",
                *agent_check.OTHER_PROJECTS.values()])

            # Without the solution filter every backend project runs on its own;
            # with it one parallel run replaces them.
            _, separate = agent_check.check_commands(agent_check.parse_check(["test", "LeaseTests", "--project", "backend"]))
            self.assertEqual(len(separate), 3)
            (checkout / agent_check.BACKEND_SOLUTION_FILTER).write_text("{}")
            seconds, combined = agent_check.check_commands(agent_check.parse_check(["test", "LeaseTests", "--project", "backend"]))
            self.assertEqual([command[2] for command in combined], ["backend.Tests/OrchestratorApi.Tests.slnf"])
            self.assertEqual(seconds, 900)
            _, everything = agent_check.check_commands(agent_check.parse_check(["test", "LeaseTests"]))
            self.assertEqual([command[2] for command in everything],
                             ["backend.Tests/OrchestratorApi.Tests.slnf", *agent_check.OTHER_PROJECTS.values()])

            self.assertEqual(agent_check.declaring_project(aliases["backend"], "AgentStudio.Tests.LayerTests"),
                             Path("backend.Tests/Guards/OrchestratorApi.Guards.Tests.csproj"))
            with self.assertRaisesRegex(ValueError, "declared in 0 of these projects"):
                agent_check.declaring_project(aliases["backend"], "MissingTests")

            # Shared module sources need no focused test class.
            self.assertEqual(agent_check.shared_test_sources(), set())
            (checkout / "backend.Tests/Directory.Build.props").write_text(
                '<Project><ItemGroup><Compile Include="$(MSBuildThisFileDirectory)Module\\BackendTestModule.cs" '
                'Link="Module\\BackendTestModule.cs" /></ItemGroup></Project>')
            self.assertEqual(agent_check.shared_test_sources(), {Path("backend.Tests/Module/BackendTestModule.cs")})

    def test_scope_reads_references_of_directory_build_files(self):
        checkout = self.results / "scope"
        for path, text in {
            "Directory.Build.props": "<Project><PropertyGroup><Version>1</Version></PropertyGroup></Project>",
            "backend.Tests/Directory.Build.props": (
                "<Project><Import Project=\"$([MSBuild]::GetPathOfFileAbove('Directory.Build.props', "
                "'$(MSBuildThisFileDirectory)../'))\" /><ItemGroup><ProjectReference "
                "Include=\"$(MSBuildThisFileDirectory)../backend/Backend.csproj\" /></ItemGroup></Project>"),
            "backend.Tests/Runner/Runner.Tests.csproj": "<Project />",
            "backend/Backend.csproj": "<Project />",
            "unrelated/Unrelated.csproj": "<Project />",
        }.items():
            (checkout / path).parent.mkdir(parents=True, exist_ok=True)
            (checkout / path).write_text(text)
        projects = {Path("backend.Tests/Runner/Runner.Tests.csproj"), Path("backend/Backend.csproj"),
                    Path("unrelated/Unrelated.csproj")}
        cwd = os.getcwd()
        os.chdir(checkout)
        try:
            affected, references = agent_check.scope.affected_projects("", projects, set(), {Path("backend/Backend.csproj")})
            self.assertEqual(references[Path("backend.Tests/Runner/Runner.Tests.csproj")], {Path("backend/Backend.csproj")})
            self.assertEqual(affected, {Path("backend/Backend.csproj"), Path("backend.Tests/Runner/Runner.Tests.csproj")})
            # A shared source of a Directory.Build file roots every project below it.
            (checkout / "backend.Tests/Directory.Build.props").write_text(
                "<Project><ItemGroup><Compile Include=\"$(MSBuildThisFileDirectory)Module/Init.cs\" />"
                "</ItemGroup></Project>")
            affected, _ = agent_check.scope.affected_projects("", projects, {Path("backend.Tests/Module/Init.cs")}, set())
            self.assertEqual(affected, {Path("backend.Tests/Runner/Runner.Tests.csproj")})
            # Any other import in a Directory.Build file needs the full solution.
            (checkout / "backend.Tests/Directory.Build.props").write_text(
                "<Project><Import Project=\"shared.props\" /></Project>")
            self.assertIsNone(agent_check.scope.affected_projects("", projects, set(), set()))
        finally:
            os.chdir(cwd)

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
