"""Run the operator's deploy-candidate checks and retain evidence for each attempt."""

import argparse
from contextlib import suppress
from dataclasses import dataclass, field
from datetime import datetime, timezone
import fcntl
import json
import os
from pathlib import Path
import re
import resource
import shutil
import signal
import socket
import subprocess
import sys
import tempfile
import threading
import time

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


def plan():
    def dotnet(name, project, test_filter, *extra):
        return Step(name, ("dotnet", "test", project, "--no-build", "--filter", test_filter,
                           "--logger", "console;verbosity=minimal", *extra), "dotnet")

    steps = [
        Step("restore", ("dotnet", "restore", "agent-taskboard.sln", "--locked-mode"),
             required_for_later_steps=True),
        Step("build-dotnet", ("dotnet", "build", "agent-taskboard.sln", "--no-restore"),
             required_for_later_steps=True),
        Step("build-frontend", (*NPM, "build")),
    ]
    for order in ("default", 3641, 1110):
        suffix = "" if order == "default" else f"-shuffle-{order}"
        steps.append(Step(f"test-frontend{suffix}", (*NPM, "test:ci"), "frontend", environment={
            "FRONTEND_TEST_SHUFFLE": "0" if order == "default" else "1",
            "FRONTEND_TEST_SEED": "" if order == "default" else str(order),
        }, order=order))
    steps.extend([
        Step("lint", (*NPM, "lint")),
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
    def __init__(self, repo, directory, candidate, tree, log):
        self.repo = repo
        self.directory = directory
        self.log = log
        self.started = time.monotonic()
        self.process = None
        self.kill_timer = None
        self.interruption = None
        self.finalized = False
        self.receipt = {
            "schemaVersion": 1, "candidate": {"commit": candidate, "tree": tree},
            "startedAtUtc": utc_now(), "finishedAtUtc": None, "wallSeconds": None,
            "status": "incomplete", "incompleteReason": "Attempt did not finalize.",
            "exitCode": None, "firstFailure": None, "log": Path(log.name).name,
            "hostAtStart": host_sample(), "hostAtFinish": None, "steps": [],
            "plannedSteps": [step.name for step in plan()],
        }

    def checkpoint(self):
        write_json(self.directory / "receipt.json", self.receipt)

    def emit(self, line):
        self.log.write(line + "\n")
        print(line, flush=True)

    def failure(self, step, line, source, *, persist=True):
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
        if self.finalized:
            return
        if self.interruption is None:
            self.interruption = signum
        if self.process is not None:
            self.signal_child(self.process, signum)
            if self.kill_timer is None:
                self.kill_timer = threading.Timer(5, self.signal_child, (self.process, signal.SIGKILL))
                self.kill_timer.daemon = True
                self.kill_timer.start()

    @staticmethod
    def signal_child(process, signum):
        try:
            os.killpg(process.pid, signum)
        except ProcessLookupError:
            pass

    def run_step(self, step):
        command = list(step.command)
        environment = dict(step.environment)
        report_path = None
        if step.kind == "dotnet":
            results = self.directory / step.name
            results.mkdir()
            report_path = results / "results.trx"
            command.extend(["--logger", "trx;LogFileName=results.trx", "--results-directory", str(results)])
        elif step.kind == "frontend":
            report_path = self.directory / f"{step.name}.vitest.json"
            environment["AGENT_STUDIO_GATE_VITEST_REPORT"] = str(report_path)

        start = time.monotonic()
        result = {
            "name": step.name, "command": command, "environment": environment,
            "startedAtUtc": utc_now(), "finishedAtUtc": None, "wallSeconds": None,
            "status": "incomplete", "exitCode": None,
        }
        if report_path is not None:
            result["report"] = str(report_path.relative_to(self.directory))
        if step.kind == "frontend":
            result.update(order=step.order, bundleSeconds=None, runnerSeconds=None)
        self.receipt["steps"].append(result)
        self.checkpoint()
        self.emit(f"=== STEP {step.name} start {result['startedAtUtc']}")
        child_aborted = False
        if self.interruption is not None:
            return result

        with subprocess.Popen(command, cwd=self.repo, env={**os.environ, **environment},
                              start_new_session=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                              text=True, encoding="utf-8", errors="replace") as process:
            self.process = process
            try:
                if self.interruption is not None:
                    self.interrupt(self.interruption, None)
                for raw in process.stdout:
                    line = raw.rstrip("\n")
                    self.emit(line)
                    plain = ANSI.sub("", line)
                    abort_message = ((step.kind == "dotnet" and HOST_ABORT.search(plain))
                                     or (step.kind == "frontend" and VITEST_ABORT.search(plain)))
                    child_aborted |= bool(abort_message)
                    if abort_message or FAILURE.search(plain):
                        self.failure(step.name, plain, "output")
                    if step.kind == "frontend":
                        if match := BUNDLE_TIME.search(plain):
                            result["bundleSeconds"] = float(match[1])
                        if match := RUNNER_TIME.search(plain):
                            result["runnerSeconds"] = float(match[1]) / (1000 if match[2] == "ms" else 1)
                code = process.wait()
            except BaseException:
                self.signal_child(process, signal.SIGKILL)
                raise
            finally:
                self.process = None
                if self.kill_timer is not None:
                    if self.interruption is not None:
                        self.signal_child(process, signal.SIGKILL)
                    self.kill_timer.cancel()
                    self.kill_timer = None
        result.update(exitCode=code, finishedAtUtc=utc_now(), wallSeconds=round(time.monotonic() - start, 3))
        self.emit(f"=== STEP {step.name} rc={code} duration={result['wallSeconds']}s")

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
        if reason:
            result["incompleteReason"] = reason
        result["status"] = "incomplete" if reason else "red" if failed else "green"
        if result["status"] != "green":
            self.failure(step.name, reason or f"Command exited with code {code}.", "step-result")
        self.checkpoint()
        return result

    def run(self, candidate):
        self.checkpoint()
        final_reason = None
        try:
            final_reason = candidate_problem(self.repo, candidate)
            for step in plan() if final_reason is None else ():
                if self.interruption is not None:
                    break
                result = self.run_step(step)
                if step.required_for_later_steps and result["status"] != "green":
                    break
            final_reason = final_reason or candidate_problem(self.repo, candidate)
        except (OSError, subprocess.SubprocessError, ValueError) as error:
            final_reason = str(error)
        results = self.receipt["steps"]
        if not final_reason and any(step["status"] == "incomplete" for step in results):
            final_reason = "One or more verification steps are incomplete."
        completed_status = "red" if any(step["status"] == "red" for step in results) else "green"
        return self.finalize(final_reason, completed_status, host_sample())

    def finalize(self, final_reason, completed_status, host_at_finish):
        receipt_path = self.directory / "receipt.json"
        temporary = receipt_path.with_suffix(".tmp")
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
                    # Preserve the checkpoint even if moving the backup itself fails.
                    try:
                        shutil.copyfile(backup, temporary)
                        temporary.replace(receipt_path)
                    except OSError:
                        try:
                            receipt_path.unlink(missing_ok=True)
                        except OSError:
                            # The receipt may still be writable even if directory updates fail.
                            # Keep the backup as evidence if the in-place write also fails.
                            try:
                                shutil.copyfile(backup, receipt_path)
                            except OSError as overwrite_error:
                                error = overwrite_error
                    else:
                        with suppress(OSError):
                            backup.unlink(missing_ok=True)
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
            # The caught signal still decides the exit code after rollback.
            with suppress(OSError):
                os.write(sys.stderr.fileno(), f"verify-full: terminal publication failed: {error}\n".encode("utf-8"))
            return 128 + self.interruption
        finally:
            with suppress(OSError):
                temporary.unlink(missing_ok=True)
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
    with lock_path.open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        directory = Path(tempfile.mkdtemp(prefix=f"verify-full-{candidate}-", dir=output))
        with (directory / f"verify-full-{candidate}.log").open("w", buffering=1, encoding="utf-8") as log:
            attempt = Attempt(repo, directory, candidate, tree, log)
            for sig in (signal.SIGINT, signal.SIGTERM):
                signal.signal(sig, attempt.interrupt)
            attempt.emit(f"=== CANDIDATE {candidate} tree={tree}")
            return attempt.run(candidate)


if __name__ == "__main__":
    raise SystemExit(main())
