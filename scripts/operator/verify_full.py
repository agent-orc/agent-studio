"""Run the operator's deploy-candidate checks and retain evidence for each attempt."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack, suppress
from dataclasses import dataclass, field
from datetime import datetime, timezone
import fcntl
import json
import os
from pathlib import Path
import re
import resource
import signal
import socket
import subprocess
import sys
import tempfile
import threading
import time

from verify_full_capacity import Capacity
from verify_full_reports import frontend_report, trx_report


GUARD_FILTER = "FullyQualifiedName~.Architecture.|Category=Guard"
NPM = ("bash", "scripts/npm-frontend.sh", "run")
ANSI = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")
FAILURE = re.compile(
    r"\[FAIL\]\s*$|^\s*Failed\s+\S|^\s*(?:FAIL\s|❯ .*\([\d]+ tests? \| [1-9]\d* failed\))"
    r"|^not ok \d+|\berror (?:CS|MSB|NU|TS)\d+:|✘\s*\[ERROR\]",
    re.IGNORECASE,
)
HOST_ABORT = re.compile(
    r"Test Run Aborted|active test run was aborted|test host (?:process )?(?:crashed|terminated)"
    r"|host process exited unexpectedly",
    re.IGNORECASE,
)
VITEST_ABORT = re.compile(r"Vitest caught [1-9]\d* unhandled error|Some tests are still running when generating the JSON report")
BUNDLE_TIME = re.compile(r"Application bundle generation (?:complete|failed)\. \[([\d.]+) seconds\]")
RUNNER_TIME = re.compile(r"^\s*Duration\s+([\d.]+)(ms|s)\b")


@dataclass(frozen=True)
class Step:
    name: str
    command: tuple
    kind: str = "command"
    required_for_later_steps: bool = False
    environment: dict = field(default_factory=dict)
    order: str | int | None = None
    lane: str = "build"


def plan():
    def dotnet(name, project, test_filter, *extra):
        return Step(name, ("dotnet", "test", project, "--no-build", "--filter", test_filter,
                           "--logger", "console;verbosity=minimal", *extra), "dotnet", lane="dotnet")

    steps = [
        Step("restore", ("dotnet", "restore", "agent-taskboard.sln", "--locked-mode"),
             required_for_later_steps=True),
        Step("build-dotnet", ("dotnet", "build", "agent-taskboard.sln", "--no-restore"),
             required_for_later_steps=True),
        Step("build-frontend", (*NPM, "build"), lane="frontend"),
    ]
    for order in ("default", 3641, 1110):
        suffix = "" if order == "default" else f"-shuffle-{order}"
        steps.append(Step(f"test-frontend{suffix}", (*NPM, "test:ci"), "frontend", environment={
            "FRONTEND_TEST_SHUFFLE": "0" if order == "default" else "1",
            "FRONTEND_TEST_SEED": "" if order == "default" else str(order),
        }, order=order, lane="frontend"))
    steps.extend([
        Step("lint", (*NPM, "lint"), lane="frontend"),
        dotnet("test-backend", "backend.Tests/OrchestratorApi.Tests.csproj", "Category!=MachineBound",
               "--blame-hang-timeout", "6m", "--blame-hang-dump-type", "none"),
        dotnet("test-engine", "orchestrator-engine.Tests/OrchestratorEngine.Tests.csproj",
               "Category!=MachineBound"),
    ])
    for folder, assembly in (("backend", "OrchestratorApi"), ("runner", "AgentRunner"),
                             ("task-server", "TaskServer")):
        steps.append(dotnet(f"guards-{assembly}.Tests", f"{folder}.Tests/{assembly}.Tests.csproj",
                            GUARD_FILTER))
    return steps


def utc_now():
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds")


def read_text(path):
    try:
        return Path(path).read_text().strip()
    except OSError:
        return None


def host_sample():
    load = os.getloadavg()
    cgroup = next((line[3:] for line in (read_text("/proc/self/cgroup") or "").splitlines()
                   if line.startswith("0::")), None)
    cpu_limits = []
    cpu_stat = None
    if cgroup is not None:
        root = Path("/sys/fs/cgroup")
        directory = root / cgroup.lstrip("/")
        cpu_stat = read_text(directory / "cpu.stat")
        for group in (directory, *directory.parents):
            if group != root and root not in group.parents:
                break
            limit = read_text(group / "cpu.max")
            if limit:
                cpu_limits.append({"cgroup": str(group.relative_to(root)), "cpuMax": limit})
    return {
        "atUtc": utc_now(), "host": socket.gethostname(), "onlineCpus": os.cpu_count(),
        "affinityCpus": sorted(os.sched_getaffinity(0)), "dotnetProcessorCount": os.getenv("DOTNET_PROCESSOR_COUNT"),
        "cgroup": cgroup, "cpuLimits": cpu_limits, "cpuStat": cpu_stat,
        "loadAverage": load, "cpuPressure": read_text("/proc/pressure/cpu"),
        "maxChildRssKiB": resource.getrusage(resource.RUSAGE_CHILDREN).ru_maxrss,
    }


def write_json(path, value):
    temporary = path.with_suffix(".tmp")
    with temporary.open("w", encoding="utf-8") as stream:
        json.dump(value, stream, indent=2, ensure_ascii=False)
        stream.write("\n")
    temporary.replace(path)


def git(repo, *args):
    return subprocess.check_output(("git", "-C", str(repo), *args), text=True).strip()


def candidate_problem(repo, candidate):
    if git(repo, "rev-parse", "HEAD") != candidate:
        return "Checkout HEAD differs from the candidate commit."
    if git(repo, "status", "--porcelain", "--untracked-files=normal"):
        return "Candidate checkout has tracked changes or untracked files."
    return None


class Attempt:
    def __init__(self, repo, directory, candidate, tree, log, schedule="serial", capacity_root=None, lock_fds=()):
        self.repo = repo
        self.directory = directory
        self.log = log
        self.started = time.monotonic()
        self.active_processes = {}
        self.process_lock = threading.RLock()
        self.evidence_lock = threading.RLock()
        self.schedule = schedule
        self.capacity_root = capacity_root
        self.lock_fds = lock_fds
        self.capacity = None
        self.lane_logs = {}
        self.scratch_root = None
        self.steps = plan()
        self.interruption = None
        self.finalized = False
        self.receipt = {
            "schemaVersion": 1, "candidate": {"commit": candidate, "tree": tree},
            "startedAtUtc": utc_now(), "finishedAtUtc": None, "wallSeconds": None,
            "status": "incomplete", "incompleteReason": "Attempt did not finalize.",
            "exitCode": None, "firstFailure": None, "log": Path(log.name).name,
            "hostAtStart": host_sample(), "hostAtFinish": None, "steps": [],
            "plannedSteps": [step.name for step in self.steps],
            "schedule": {"requested": schedule, "used": "serial", "fallbackReason": None},
            "capacity": None, "peakMemory": None, "laneLogs": {},
        }

    def checkpoint(self):
        write_json(self.directory / "receipt.json", self.receipt)

    def emit(self, line, lane=None):
        with self.evidence_lock:
            self.log.write(line + "\n")
            if lane in self.lane_logs:
                self.lane_logs[lane].write(line + "\n")
            # A disconnected console must not discard either archived lane.
            with suppress(BrokenPipeError):
                print(line, flush=True)

    def failure(self, step, line, source, *, persist=True):
        with self.evidence_lock:
            if self.receipt["firstFailure"] is None:
                self.receipt["firstFailure"] = {
                    "step": step, "atUtc": utc_now(), "elapsedSeconds": self.elapsed(),
                    "source": source, "message": line.strip(),
                }
                if persist:
                    self.checkpoint()

    def elapsed(self):
        return round(time.monotonic() - self.started, 3)

    def interrupt(self, signum, _frame):
        if self.finalized or self.interruption is not None:
            return
        self.interruption = signum
        with self.process_lock:
            for process, (lane, timer) in self.active_processes.items():
                if timer is None:
                    self.stop_child(process, lane)

    def stop_child(self, process, lane):
        self.signal_child(process, self.interruption)
        timer = threading.Timer(5, self.kill_child, (process, lane))
        timer.daemon = True
        self.active_processes[process] = (lane, timer)
        timer.start()

    def kill_child(self, process, lane):
        self.signal_child(process, signal.SIGKILL)
        if self.capacity:
            with suppress(OSError):
                self.capacity.kill(lane)

    @staticmethod
    def signal_child(process, signum):
        try:
            os.killpg(process.pid, signum)
        except ProcessLookupError:
            pass

    def run_step(self, step):
        command = list(step.command)
        environment = dict(step.environment)
        if step.lane != "frontend":
            environment.update(MSBUILDDISABLENODEREUSE="1", DOTNET_CLI_USE_MSBUILD_SERVER="0",
                               UseSharedCompilation="false")
        if self.capacity and step.lane == "dotnet":
            environment["DOTNET_PROCESSOR_COUNT"] = self.capacity.workers
        if self.capacity and step.lane == "frontend":
            environment["NG_BUILD_MAX_WORKERS"] = self.capacity.workers
        if step.lane != "build":
            scratch = self.scratch_root / step.lane
            scratch.mkdir(exist_ok=True)
            environment["TMPDIR"] = str(scratch)
            if step.lane == "frontend":
                environment.update(npm_config_cache=str(scratch / "npm"),
                                   npm_config_logs_dir=str(self.directory / "npm-logs"))
            else:
                environment["AGENT_STUDIO_TEST_TEMP_ROOT"] = str(scratch)
        report_path = None
        if step.kind == "dotnet":
            results = self.directory / step.name
            results.mkdir()
            report_path = results / "results.trx"
            command.extend(["--logger", "trx;LogFileName=results.trx", "--results-directory", str(results)])
        elif step.kind == "frontend":
            report_path = self.directory / f"{step.name}.vitest.json"
            environment["AGENT_STUDIO_GATE_VITEST_REPORT"] = str(report_path)

        launch = self.capacity.command(step.lane, command) if self.capacity else command
        start = time.monotonic()
        result = {
            "name": step.name, "lane": step.lane, "command": command, "environment": environment,
            "startedAtUtc": utc_now(), "finishedAtUtc": None, "wallSeconds": None,
            "status": "incomplete", "exitCode": None,
        }
        if report_path is not None:
            result["report"] = str(report_path.relative_to(self.directory))
        if step.kind == "frontend":
            result.update(order=step.order, bundleSeconds=None, runnerSeconds=None)
        # Only publish completed result updates under the evidence lock.
        with self.evidence_lock:
            slot = len(self.receipt["steps"])
            self.receipt["steps"].append(dict(result))
            self.checkpoint()
        self.emit(f"=== STEP {step.name} start {result['startedAtUtc']}", step.lane)
        child_aborted = False
        if self.interruption is not None:
            return result

        with subprocess.Popen(launch, cwd=self.repo, env={**os.environ, **environment},
                              start_new_session=True, pass_fds=self.lock_fds,
                              stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                              text=True, encoding="utf-8", errors="replace") as process:
            with self.process_lock:
                self.active_processes[process] = (step.lane, None)
                if self.interruption is not None and self.active_processes[process][1] is None:
                    self.stop_child(process, step.lane)
            try:
                for raw in process.stdout:
                    line = raw.rstrip("\n")
                    plain = ANSI.sub("", line)
                    abort_message = ((step.kind == "dotnet" and HOST_ABORT.search(plain))
                                     or (step.kind == "frontend" and VITEST_ABORT.search(plain)))
                    child_aborted |= bool(abort_message)
                    with self.evidence_lock:
                        self.emit(line, step.lane)
                        if abort_message or FAILURE.search(plain):
                            self.failure(step.name, plain, "output")
                    if step.kind == "frontend":
                        if match := BUNDLE_TIME.search(plain):
                            result["bundleSeconds"] = float(match[1])
                        if match := RUNNER_TIME.search(plain):
                            result["runnerSeconds"] = float(match[1]) / (1000 if match[2] == "ms" else 1)
                code = process.wait()
            except BaseException:
                self.kill_child(process, step.lane)
                raise
            finally:
                with self.process_lock:
                    _, timer = self.active_processes.pop(process)
                    if timer is not None:
                        timer.cancel()
                        self.kill_child(process, step.lane)
        result.update(exitCode=code, finishedAtUtc=utc_now(), wallSeconds=round(time.monotonic() - start, 3))
        self.emit(f"=== STEP {step.name} rc={code} duration={result['wallSeconds']}s", step.lane)

        reason = None
        failed = code != 0
        if report_path is not None:
            if step.kind == "dotnet":
                timing_path = report_path.with_name("timing.json")
                timing, reason = trx_report(
                    report_path, recorded_at=utc_now(), host=self.receipt["hostAtStart"]["host"],
                    host_load=os.getloadavg()[0], exit_code=code,
                )
                if timing is not None:
                    write_json(timing_path, timing)
                    result["timing"] = str(timing_path.relative_to(self.directory))
                    result["total"] = timing["total"]
                    failed = timing["total"]["failed"] > 0
            else:
                reason, failed = frontend_report(report_path, result, code)
        if self.interruption is not None or code < 0 or child_aborted:
            reason = "Child process or test host was interrupted."
        if self.capacity and code == 125:
            reason = "Command did not complete inside reserved capacity (exit 125)."
        if reason:
            result["incompleteReason"] = reason
        result["status"] = "incomplete" if reason else "red" if failed else "green"
        if result["status"] != "green":
            self.failure(step.name, reason or f"Command exited with code {code}.", "step-result")
        with self.evidence_lock:
            self.receipt["steps"][slot] = result
            self.checkpoint()
        return result

    def run_steps(self, steps):
        for step in steps:
            if self.interruption is not None:
                return False
            result = self.run_step(step)
            if step.required_for_later_steps and result["status"] != "green":
                return False
        return True

    def reserve_capacity(self):
        reason = None
        if self.capacity_root:
            try:
                self.capacity = Capacity(self.capacity_root)
            except (OSError, ValueError, subprocess.SubprocessError) as error:
                reason = f"Reserved capacity unavailable: {error}"
        elif self.schedule == "overlap":
            reason = "No capacity root supplied."
        schedule = self.receipt["schedule"]
        if self.capacity:
            self.receipt["capacity"] = self.capacity.limits
            schedule["used"] = self.schedule
        schedule["fallbackReason"] = reason
        self.emit(f"=== SCHEDULE {schedule['used']}" + (f" ({reason})" if reason else ""))
        self.checkpoint()

    def run_checks(self):
        build = [step for step in self.steps if step.lane == "build"]
        checks = [step for step in self.steps if step.lane != "build"]
        if not self.run_steps(build):
            return False
        if self.receipt["schedule"]["used"] == "serial":
            self.run_steps(checks)
        else:
            with ThreadPoolExecutor(max_workers=2) as pool:
                lanes = [pool.submit(self.run_steps, [step for step in checks if step.lane == lane])
                         for lane in ("frontend", "dotnet")]
                # Leaving the pool joins both lanes even when a worker raises.
                for lane in lanes:
                    lane.result()
        return True

    def run(self, candidate):
        self.checkpoint()
        final_reason = None
        build_passed = False
        try:
            final_reason = candidate_problem(self.repo, candidate)
            if final_reason is None:
                self.reserve_capacity()
                with ExitStack() as resources:
                    # Keep .NET test fixture paths within the Unix suite-root length budget.
                    scratch = resources.enter_context(tempfile.TemporaryDirectory(prefix="vf-", dir="/tmp"))
                    self.scratch_root = Path(scratch)
                    for lane in ("frontend", "dotnet"):
                        path = self.directory / f"{lane}.log"
                        self.lane_logs[lane] = resources.enter_context(path.open("w", buffering=1, encoding="utf-8"))
                        self.receipt["laneLogs"][lane] = path.name
                    build_passed = self.run_checks()
        except (OSError, subprocess.SubprocessError, ValueError, RuntimeError) as error:
            final_reason = str(error)
        finally:
            if self.capacity:
                try:
                    try:
                        memory = self.capacity.memory()
                        self.receipt["peakMemory"] = memory
                        if memory["events"]["oom_kill"] or self.capacity.populated():
                            final_reason = final_reason or "Reserved capacity recorded an OOM kill or retained processes."
                    finally:
                        self.capacity.close()
                except (OSError, ValueError) as error:
                    final_reason = final_reason or f"Capacity evidence or cleanup failed: {error}"
        host_at_finish = host_sample()
        if self.receipt["peakMemory"] is None:
            self.receipt["peakMemory"] = {
                "source": "largest-reaped-child-rss", "bytes": host_at_finish["maxChildRssKiB"] * 1024,
            }
        if final_reason is None:
            try:
                final_reason = candidate_problem(self.repo, candidate)
            except (OSError, subprocess.SubprocessError) as error:
                final_reason = str(error)
        results = self.receipt["steps"]
        if not final_reason:
            if any(step["status"] == "incomplete" for step in results):
                final_reason = "One or more verification steps are incomplete."
            elif build_passed and sorted(step["name"] for step in results) != sorted(self.receipt["plannedSteps"]):
                final_reason = "Required verification results are missing or duplicated."
            elif not build_passed and not any(step["status"] == "red" for step in results):
                final_reason = "Build did not complete."
        completed_status = "red" if any(step["status"] == "red" for step in results) else "green"
        return self.finalize(final_reason, completed_status, host_at_finish)

    def finalize(self, final_reason, completed_status, host_at_finish):
        receipt_path = self.directory / "receipt.json"
        backup = self.directory / "receipt.checkpoint"
        log_end = self.log.tell()
        published = False
        try:
            # Keep the incomplete checkpoint available if a late signal forces a second publication.
            backup.hardlink_to(receipt_path)
            while True:
                interruption = self.interruption
                reason = f"Received {signal.Signals(interruption).name}." if interruption is not None else final_reason
                if reason:
                    self.failure(None, reason, "attempt-result", persist=False)
                status = "incomplete" if reason else completed_status
                code = 128 + interruption if interruption is not None else {"green": 0, "red": 1, "incomplete": 2}[status]
                self.receipt.update(status=status, exitCode=code, incompleteReason=reason,
                                    wallSeconds=self.elapsed(), finishedAtUtc=utc_now(), hostAtFinish=host_at_finish)
                line = (f"=== DONE {self.receipt['finishedAtUtc']} status={status} rc={code} "
                        f"duration={self.receipt['wallSeconds']}s receipt={receipt_path}\n")
                self.log.write(line)
                self.log.flush()
                if interruption == self.interruption:
                    self.checkpoint()
                    published = True
                    self.finalized = True
                    if interruption == self.interruption:
                        break
                    # Withdraw the superseded verdict before removing its terminal log line.
                    backup.replace(receipt_path)
                    published = False
                self.log.seek(log_end)
                self.log.truncate()
        except OSError as error:
            if published:
                try:
                    backup.replace(receipt_path)
                except OSError:
                    if self.interruption is None:
                        raise
                    # Withdraw the superseded verdict when its incomplete checkpoint cannot be restored.
                    with suppress(OSError):
                        receipt_path.unlink(missing_ok=True)
            else:
                with suppress(OSError):
                    backup.unlink(missing_ok=True)
            try:
                self.log.seek(log_end)
                self.log.truncate()
            except OSError:
                if self.interruption is None:
                    raise
            if self.interruption is None:
                raise
            # The incomplete checkpoint stays published; the caught signal still decides the exit code.
            with suppress(OSError):
                os.write(sys.stderr.fileno(), f"verify-full: terminal publication failed: {error}\n".encode("utf-8"))
            return 128 + self.interruption
        finally:
            with suppress(OSError):
                receipt_path.with_suffix(".tmp").unlink(missing_ok=True)
        with suppress(OSError):
            backup.unlink(missing_ok=True)
        # The archived log is authoritative. A closed console cannot change the published verdict.
        with suppress(OSError):
            os.write(sys.stdout.fileno(), line.encode("utf-8"))
        return code


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("candidate", help="Commit or ref that must match the checkout HEAD")
    parser.add_argument("output_root", type=Path, help="Directory outside the checkout for attempt logs and receipts")
    parser.add_argument("--repo", type=Path, default=Path.cwd(), help="Prepared candidate checkout")
    parser.add_argument("--schedule", choices=("serial", "overlap"), default="serial")
    parser.add_argument("--capacity-root", type=Path, help="Dedicated, delegated cgroup v2 with CPU and memory limits")
    args = parser.parse_args()
    try:
        repo = Path(git(args.repo, "rev-parse", "--show-toplevel")).resolve()
        candidate = git(repo, "rev-parse", "--verify", "--end-of-options", args.candidate + "^{commit}")
        tree = git(repo, "rev-parse", f"{candidate}^{{tree}}")
    except subprocess.CalledProcessError as error:
        parser.error(str(error))
    output = args.output_root.resolve()
    if output.is_relative_to(repo):
        parser.error("The output root must be outside the candidate checkout.")
    output.mkdir(parents=True, exist_ok=True)
    # Git resolves a private lock path for each worktree, including linked worktrees.
    lock_path = Path(git(repo, "rev-parse", "--path-format=absolute", "--git-path", "verify-full.lock"))
    host_lock = Path.home() / ".cache/agent-studio/verify-full.lock"
    host_lock.parent.mkdir(parents=True, exist_ok=True)
    with host_lock.open("a") as trial_lock, lock_path.open("a") as lock:
        fcntl.flock(trial_lock, fcntl.LOCK_EX)
        fcntl.flock(lock, fcntl.LOCK_EX)
        directory = Path(tempfile.mkdtemp(prefix=f"verify-full-{candidate}-", dir=output))
        with (directory / f"verify-full-{candidate}.log").open("w", buffering=1, encoding="utf-8") as log:
            attempt = Attempt(repo, directory, candidate, tree, log, args.schedule, args.capacity_root,
                              (trial_lock.fileno(), lock.fileno()))
            for sig in (signal.SIGINT, signal.SIGTERM):
                signal.signal(sig, attempt.interrupt)
            attempt.emit(f"=== CANDIDATE {candidate} tree={tree}")
            return attempt.run(candidate)


if __name__ == "__main__":
    raise SystemExit(main())
