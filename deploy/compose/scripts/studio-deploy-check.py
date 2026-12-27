#!/usr/bin/env python3
"""Run the full check of one commit on the gate host as its own process.

studio-deploy sends this file, studio-deploy-verify.sh and verify_full_reports.py to
DIRECTORY/run-RUN and calls it over SSH:

  start DIRECTORY RUN REPOSITORY COMMIT SECONDS   start a run, or join the running or finished one
  status DIRECTORY RUN                            read the state of a run

Both print {"run", "state", "log", "result"}. The state is running, finished, or gone for a
run that ended without a result. The rule for failed tests and the fields of result.json
are in docs/operations/setup/studio-deploy.md, "Results of the full check".
"""

from collections import namedtuple
from contextlib import contextmanager, suppress
from datetime import datetime, timezone
import fcntl
import json
import os
from pathlib import Path
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import traceback

from verify_full_reports import report_bytes, trx_report


VERIFY = Path(__file__).with_name("studio-deploy-verify.sh")
MOST_REPEATED = 3
REPETITIONS = 5
HEADER = "\nVerification stage "
MEMORY = re.compile(r"JavaScript heap out of memory|Cannot allocate memory")
UNHANDLED = re.compile(r"Vitest caught [1-9]\d* unhandled error")
# These names need no escaping in a VSTest filter.
SELECTABLE = re.compile(r"[\w.+`]+")

Stage = namedtuple("Stage", "kind code memory_kills report name")


class NoResult(Exception):
    """The check says nothing about the commit."""


def timestamp():
    return datetime.now(timezone.utc).isoformat(timespec="seconds")


def read_json(path):
    return json.loads(path.read_text()) if path.exists() else None


def write_json(path, value):
    temporary = path.with_name(path.name + ".tmp")
    with temporary.open("w") as stream:
        json.dump(value, stream, indent=2)
        stream.write("\n")
        stream.flush()
        os.fsync(stream.fileno())
    temporary.replace(path)


def log_path(directory, run):
    return directory / f"run-{run}" / "verification.log"


@contextmanager
def exclusive(directory):
    """Keep start and status from seeing each other's short use of the run lock."""
    with (directory / "start.lock").open("a") as mutex:
        fcntl.flock(mutex, fcntl.LOCK_EX)
        yield


def take(lock):
    try:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        return True
    except BlockingIOError:
        return False


def state_of(directory, run, running):
    result = read_json(directory / "result.json")
    state = "running" if running else "finished" if result and result.get("run") == run else "gone"
    return {"run": run, "state": state, "log": str(log_path(directory, run)),
            "result": result if state == "finished" else None}


def status(directory, run):
    with exclusive(directory), (directory / "lock").open("a") as lock:
        return state_of(directory, run, not take(lock))


def start(directory, run, repository, commit, seconds):
    with exclusive(directory), (directory / "lock").open("a") as lock:
        current = read_json(directory / "run.json") or {}
        running = not take(lock)
        result = read_json(directory / "result.json")
        if not running and current.get("run") != run and (result is None or result.get("result") == "no-result"):
            remove_leftovers(directory, run, current)
            write_json(directory / "run.json", {"run": run, "commit": commit})
            with log_path(directory, run).open("a") as log:
                # The child shares this lock until it ends.
                subprocess.Popen([sys.executable, "-B", __file__, "run", directory, run, repository, commit, seconds],
                                 start_new_session=True, stdin=subprocess.DEVNULL, stdout=log,
                                 stderr=subprocess.STDOUT, pass_fds=(lock.fileno(),))
            return state_of(directory, run, True)
        # A repeated start of this run finds the run itself. Any other start joins.
        joined = current["run"] if running or current.get("run") == run else result.get("run")
        if joined != run:
            shutil.rmtree(directory / f"run-{run}")
        return state_of(directory, joined, running)


def process_start(pid):
    try:
        return Path(f"/proc/{pid}/stat").read_text().rpartition(")")[2].split()[19]
    except OSError:
        return None


def boot():
    return Path("/proc/sys/kernel/random/boot_id").read_text().strip()


def remove_leftovers(directory, run, current):
    """Remove what a killed run left: its processes, its scratch directory and older logs."""
    group = current.get("group")
    if group and current["boot"] == boot() and process_start(group) in (None, current["groupStart"]):
        with suppress(ProcessLookupError, PermissionError):
            os.killpg(group, signal.SIGKILL)
    remove_scratch(directory)
    for older in directory.glob("run-*"):
        if older.name != f"run-{run}":
            shutil.rmtree(older, ignore_errors=True)


def remove_scratch(directory):
    scratch = directory / "scratch"
    if scratch.is_symlink():
        shutil.rmtree(os.readlink(scratch), ignore_errors=True)
        scratch.unlink()


class Check:
    def __init__(self, directory, run, repository, commit, seconds):
        self.directory, self.repository, self.commit = directory, repository, commit
        self.seconds = float(seconds)
        self.deadline = time.monotonic() + self.seconds
        self.identity = {"run": run, "commit": commit}
        self.log = log_path(directory, run)
        self.result = {"schemaVersion": 1, "commit": commit, "run": run, "startedAtUtc": timestamp(),
                       "endedAtUtc": None, "exitCode": None, "result": "no-result", "reason": None,
                       "failedStages": [], "failedTests": [], "log": str(self.log)}

    def run(self):
        try:
            self.work = Path(tempfile.mkdtemp(prefix="studio-deploy-verify-")).resolve()
            (self.directory / "scratch").symlink_to(self.work)
            outcome, reason = self.evaluate()
        except NoResult as error:
            outcome, reason = "no-result", str(error)
        except Exception as error:
            traceback.print_exc()
            outcome, reason = "no-result", f"the check itself failed: {error}"
        remove_scratch(self.directory)
        self.result.update(endedAtUtc=timestamp(), result=outcome, reason=reason)
        write_json(self.directory / "result.json", self.result)

    def execute(self, *args):
        # Build servers would outlive the check, and other builds of this account could use them.
        environment = {**os.environ, "MSBUILDDISABLENODEREUSE": "1", "DOTNET_CLI_USE_MSBUILD_SERVER": "0",
                       "UseSharedCompilation": "false"}
        process = subprocess.Popen(["bash", VERIFY, self.work, *args], start_new_session=True,
                                   stdin=subprocess.DEVNULL, env=environment)
        try:
            write_json(self.directory / "run.json", {**self.identity, "group": process.pid, "boot": boot(),
                                                     "groupStart": process_start(process.pid)})
            return process.wait(timeout=max(0, self.deadline - time.monotonic()))
        except subprocess.TimeoutExpired as error:
            raise NoResult(f"the time limit of {self.seconds / 60:.0f} minutes ended the check") from error
        finally:
            with suppress(ProcessLookupError):
                os.killpg(process.pid, signal.SIGKILL)
            process.wait()

    def stages(self):
        rows = (line.split("\t", 4) for line in (self.work / "stages").read_text().splitlines())
        return [Stage(kind, int(code), int(kills), report, name) for kind, code, kills, report, name in rows]

    def output(self, stage):
        text = self.log.read_text(errors="replace")
        return text[text.rindex(f"{HEADER}{stage.name}\n") + len(HEADER):].split(HEADER, 1)[0]

    def require_memory(self, stage):
        if stage.memory_kills or stage.code == 137 or MEMORY.search(self.output(stage)):
            raise NoResult(f"the memory ended during {stage.name}")

    def outcomes(self, stage):
        """Read (test, case, outcome) from a complete report. A theory is one test with several cases."""
        if stage.name.startswith("frontend"):
            if UNHANDLED.search(self.output(stage)):
                raise ValueError("an error outside of the tests")
            report = json.loads(report_bytes(Path(stage.report)))
            outcomes = []
            for file in report["testResults"]:
                path = os.path.relpath(file["name"], self.work / "source/frontend/src")
                cases = [(f"{path} > {case['fullName']}", case["fullName"], case["status"].capitalize())
                         for case in file["assertionResults"]]
                if file.get("message") or file["status"] == "failed" and all(case[2] != "Failed" for case in cases):
                    raise ValueError(f"{path} failed outside of its tests")
                outcomes.extend(cases)
            return outcomes
        report, problem = trx_report(Path(stage.report), recorded_at=None, host=None, host_load=None,
                                     exit_code=stage.code)
        if problem:
            raise ValueError(problem)
        return [(f"{case['class']}.{case['method']}", case["name"], case["outcome"]) for case in report["cases"]]

    def failed_tests(self, stages):
        """Name each failed test once, with the first suite that it failed in."""
        tests, unnamed = {}, []
        for stage in stages:
            try:
                failed = [outcome[:2] for outcome in self.outcomes(stage) if outcome[2] == "Failed"]
                if not failed:
                    raise ValueError("no failed test in the report")
            except (OSError, ValueError, KeyError, TypeError) as error:
                unnamed.append(f"{stage.name} failed without a complete list of failed tests ({error})")
                continue
            for test, case in failed:
                entry = tests.setdefault(test, {"suite": stage.name, "test": test, "cases": [], "passes": None})
                if case not in entry["cases"]:
                    entry["cases"].append(case)
        return list(tests.values()), unnamed

    def evaluate(self):
        code = self.result["exitCode"] = self.execute("all", self.repository, self.commit)
        failed = [stage for stage in self.stages() if stage.code]
        if code == 0:
            return "green", None
        for stage in failed:
            self.require_memory(stage)
        self.result["failedStages"] = [{"kind": stage.kind, "name": stage.name} for stage in failed]
        tests, unnamed = self.failed_tests([stage for stage in failed if stage.kind == "test"])
        self.result["failedTests"] = tests
        for stage in failed:
            if stage.kind == "prepare":
                raise NoResult(f"{stage.name} failed with exit {stage.code}")
        blocked = [f"{stage.name} failed" for stage in failed if stage.kind != "test"] + unnamed
        if code != 42 and not any(stage.kind in ("build", "lint") for stage in failed):
            raise NoResult(f"the check ended early with exit {code}")
        if blocked:
            return "red", "; ".join(blocked)
        cases = sum(len(test["cases"]) for test in tests)
        if cases > MOST_REPEATED:
            return "red", f"{cases} tests failed, and at most {MOST_REPEATED} are repeated"
        for test in tests:
            if not test["suite"].startswith("frontend") and not SELECTABLE.fullmatch(test["test"]):
                return "red", f"{test['test']} cannot be selected for a repetition"
        for test in tests:
            self.repeat(test)
        summary = ", ".join(f"{test['test']} ({test['passes']} of {REPETITIONS})" for test in tests)
        stable = all(test["passes"] == REPETITIONS for test in tests)
        return "green-after-repeat" if stable else "red", f"repeated tests that passed: {summary}"

    def repeat(self, test):
        if test["suite"].startswith("frontend"):
            path, name = test["test"].split(" > ", 1)
            selection = ("--include", path, "--filter", f"^{re.escape(name)}$")
        else:
            selection = (f"FullyQualifiedName={test['test']}",)
        test["passes"] = 0
        for _ in range(REPETITIONS):
            code = self.execute("repeat", test["suite"], *selection)
            stage = self.stages()[-1]
            if code:
                self.require_memory(stage)
            if code not in (0, 42):
                raise NoResult(f"a repetition of {test['test']} ended early with exit {code}")
            # A selection without a match also ends with exit 0.
            with suppress(OSError, ValueError, KeyError, TypeError):
                passed = {case for _, case, outcome in self.outcomes(stage) if outcome == "Passed"}
                test["passes"] += code == 0 and passed.issuperset(test["cases"])


def main():
    command, directory, *args = sys.argv[1:]
    directory = Path(directory)
    if command == "run":
        Check(directory, *args).run()
    else:
        print(json.dumps({"start": start, "status": status}[command](directory, *args)))


if __name__ == "__main__":
    main()
