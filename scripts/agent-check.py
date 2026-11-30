"""Run repository checks with quiet output and share overlapping results."""

import argparse
from collections import deque
from contextlib import contextmanager, ExitStack
import fcntl
import hashlib
import json
import math
import os
from pathlib import Path
import re
import select
import shlex
import signal
import subprocess
import sys
import tempfile
import time


ROOT = Path(__file__).resolve().parent.parent
PROJECTS = {
    "backend": "backend.Tests/OrchestratorApi.Tests.csproj",
    "runner": "runner.Tests/AgentRunner.Tests.csproj",
    "task-server": "task-server.Tests/TaskServer.Tests.csproj",
    "orchestrator-engine": "orchestrator-engine.Tests/OrchestratorEngine.Tests.csproj",
}
GUARD_FILTER = "FullyQualifiedName~.Architecture.|Category=Guard"
TEST_FILTER = "Category!=MachineBound"
NPM = ["bash", "scripts/npm-frontend.sh", "run"]
CHECKS = {
    "build": (1800, ["dotnet", "build", "agent-taskboard.sln", "--no-restore"]),
    "release-build": (1800, ["bash", "scripts/check-release-build.sh"]),
    "frontend-build": (900, NPM + ["build"]),
    "frontend-lint": (900, NPM + ["lint"]),
    "self-test": (60, [sys.executable, "-B", "scripts/agent-check.test.py"]),
}
ANSI = re.compile(r"\x1b\[[0-?]*[ -/]*[@-~]")
BUILD_ERROR = re.compile(r":\s*error\b|\b(?:ERROR|Error TS\d+)\b")
VSTEST_FAILURE = re.compile(
    r"Failed (.+?)\s+\[(?:<\s*)?\d+(?:\.\d+)?\s*(?:ms|s|min|m|h)"
    r"(?:\s+\d+(?:\.\d+)?\s*(?:ms|s|min|m|h))*\]$"
)
TEST_FAILURE = re.compile(r"(?:FAIL\s+|(?:FAIL|ERROR):\s+)(.+)")
PLAYWRIGHT_FAILURE = re.compile(r"\d+\)\s+(\[.+?\]\s+›\s+.+)")
TEST_ERROR = re.compile(r"(?:\w*Error|expect)\b")
MAX_SUMMARY_LINES = 20


def parse_check(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    checks = parser.add_subparsers(dest="check", required=True)
    for name in (*CHECKS, "guards", "docs"):
        checks.add_parser(name)
    test = checks.add_parser("test", help="run a .NET test class or VSTest filter")
    test.add_argument("filter")
    test.add_argument("--project", choices=PROJECTS)
    specs = checks.add_parser("frontend-specs", help="run selected Angular unit specs")
    specs.add_argument("paths", nargs="+")
    e2e = checks.add_parser("frontend-e2e", help="run Playwright, optionally narrowed to selected specs")
    e2e.add_argument("paths", nargs="*")
    return parser.parse_args(argv)


def check_commands(args):
    if args.check in CHECKS:
        seconds, command = CHECKS[args.check]
        return seconds, [command]
    if args.check == "frontend-specs":
        includes = [arg for path in args.paths for arg in ("--include", path)]
        return 900, [NPM + ["test:ci", "--", *includes]]
    if args.check == "frontend-e2e":
        command = NPM + ["e2e"]
        if args.paths:
            command += ["--", *args.paths]
        return 1800, [command]
    if args.check == "docs":
        return 300, [
            ["node", "--test", "scripts/check-public-docs.test.mjs"],
            ["node", "scripts/check-public-docs.mjs", "--verify-install-urls"],
        ]

    test_filter = GUARD_FILTER
    projects = PROJECTS.values()
    if args.check == "test":
        if args.project:
            projects = [PROJECTS[args.project]]
        test_filter = args.filter
        if re.fullmatch(r"[\w.]+", test_filter):
            test_filter = f"FullyQualifiedName~{test_filter}"
    return 300 * len(projects), [
        ["dotnet", "test", project, "--no-build", "--filter", f"({TEST_FILTER})&({test_filter})"]
        for project in projects
    ]


def host_timeout(base_seconds):
    try:
        load = os.getloadavg()[0]
    except OSError:
        return base_seconds
    cpu_count = os.cpu_count() or 1
    return math.ceil(base_seconds * max(1, min(4, load / cpu_count)))


@contextmanager
def check_flight(key):
    # The gate protects the active file's name. Followers keep its descriptor,
    # so a new invocation can start immediately without replacing their result.
    state = Path(tempfile.gettempdir()) / f"agent-check-{os.getuid()}"
    state.mkdir(mode=0o700, exist_ok=True)
    active = state / key
    with ExitStack() as stack:
        gate = stack.enter_context((state / "gate").open("a+b"))
        fcntl.flock(gate, fcntl.LOCK_EX)
        flight = join_flight(active)
        writer = None
        if flight is None:
            writer = stack.enter_context(active.open("x+b"))
            fcntl.flock(writer, fcntl.LOCK_EX)
            flight = active.open("rb")
        stack.enter_context(flight)
        fcntl.flock(gate, fcntl.LOCK_UN)
        yield writer, flight
        if writer is not None:
            fcntl.flock(gate, fcntl.LOCK_EX)
            # A new invocation may already have replaced the completed flight.
            if active.exists() and os.path.samestat(active.stat(), os.fstat(flight.fileno())):
                active.unlink()


def join_flight(active):
    try:
        flight = active.open("rb")
    except FileNotFoundError:
        return None
    try:
        fcntl.flock(flight, fcntl.LOCK_SH | fcntl.LOCK_NB)
    except BlockingIOError:
        return flight
    with command_process(flight.fileno()) as (poll, _):
        if poll is not None and not poll.poll(0):
            return flight
    # No process is still running this flight. Followers that already opened
    # the file can still read its result after unlink.
    flight.close()
    active.unlink()
    return None


def flight_record(fd):
    contents = os.pread(fd, os.fstat(fd).st_size, 0)
    try:
        return json.loads(contents.splitlines()[-1])
    except (IndexError, ValueError):
        return None


def process_start(pid):
    # The comm field may contain spaces and parentheses. Field 22 is the
    # process start time in clock ticks.
    stat = Path(f"/proc/{pid}/stat").read_bytes()
    return int(stat.rsplit(b")", 1)[1].split()[19])


@contextmanager
def command_process(fd):
    record = flight_record(fd)
    if not isinstance(record, dict) or not hasattr(os, "pidfd_open"):
        yield None, None
        return
    pid = record["pid"]
    with ExitStack() as stack:
        poll = None
        try:
            process = os.pidfd_open(pid)
            stack.callback(os.close, process)
            if process_start(pid) == record["start"]:
                poll = select.poll()
                poll.register(process, select.POLLIN)
        except (FileNotFoundError, ProcessLookupError):
            pass
        yield poll, record


def wait_for_interrupted_command(fd):
    with command_process(fd) as (poll, record):
        if poll is None:
            return False
        remaining = max(0, record["deadline"] - time.monotonic())
        if poll.poll(math.ceil(remaining * 1000)):
            return False
        try:
            os.killpg(record["pid"], signal.SIGKILL)
        except ProcessLookupError:
            pass
        poll.poll()
        return True


def stop_if_running(process):
    if process.returncode is None:
        process.terminate()
        process.wait()


def run_command(command, log, deadline, flight):
    # The supervisor keeps the flight locked and enforces the timeout if the
    # worker is killed. The command records its identity before exec so a
    # surviving caller can wait for it if the supervisor is killed.
    log_fd = log.fileno()
    flight_fd = flight.fileno()
    request = json.dumps([command, log_fd, deadline, flight_fd])
    supervisor = subprocess.Popen(
        [sys.executable, "-B", __file__, "--command", request],
        pass_fds=(flight_fd, log_fd), stdout=subprocess.PIPE, start_new_session=True,
    )
    try:
        output, _ = supervisor.communicate()
    finally:
        stop_if_running(supervisor)
    if supervisor.returncode:
        timed_out = wait_for_interrupted_command(flight_fd)
        log.write(b"Error: check command supervisor was interrupted\n")
        return (124, True) if timed_out else (1, False)
    return json.loads(output)


def wait_for_command(command, log, deadline, flight_fd):
    child = None
    shutdown_signal = None

    def stop_command(signum, frame):
        nonlocal shutdown_signal
        shutdown_signal = signum
        # Let Popen finish so the cleanup below always has the process group.
        if child is not None:
            interrupted(signum, frame)

    signal.signal(signal.SIGTERM, stop_command)
    if time.monotonic() >= deadline:
        return 124, True
    log.write(f"$ {shlex.join(command)}\n".encode())
    try:
        request = json.dumps([command, log.fileno(), deadline, flight_fd])
        child = subprocess.Popen(
            [sys.executable, "-B", __file__, "--exec-command", request],
            stdin=subprocess.DEVNULL, stderr=log,
            start_new_session=True, pass_fds=(flight_fd, log.fileno()),
        )
        if shutdown_signal is not None:
            interrupted(shutdown_signal, None)
        code = child.wait(timeout=max(0, deadline - time.monotonic()))
        return code if code >= 0 else 128 - code, False
    except subprocess.TimeoutExpired:
        return 124, True
    except OSError as error:
        log.write(f"Error: {error}\n".encode())
        return 1, False
    finally:
        if child is not None and child.returncode is None:
            signal.signal(signal.SIGTERM, signal.SIG_IGN)
            try:
                os.killpg(child.pid, signal.SIGKILL)
            except ProcessLookupError:
                pass
            child.wait()


def log_lines(start, end, log_path):
    with log_path.open("rb") as log:
        log.seek(start)
        while log.tell() < end:
            yield ANSI.sub("", log.readline().decode(errors="replace")).strip()


def failure_details(lines):
    tests = {}
    diagnostics = {}
    tail = deque(maxlen=4)
    current = None
    message = None
    for line in lines:
        if not line or line.startswith("$ "):
            continue
        tail.append(line)
        vstest = VSTEST_FAILURE.fullmatch(line)
        other_test = TEST_FAILURE.fullmatch(line) or PLAYWRIGHT_FAILURE.fullmatch(line)
        if vstest or other_test:
            current = (vstest or other_test)[1]
            tests.setdefault(current, "")
            message = "exception" if other_test else None
        elif current and line == "Error Message:":
            message = "vstest"
        elif current and line == "Stack Trace:":
            current = None
        elif current and not tests[current] and (
            message == "vstest" or (message == "exception" and TEST_ERROR.match(line))
        ):
            tests[current] = line
        elif BUILD_ERROR.search(line) or line.startswith(("Error:", "npm error", "No test matches")):
            diagnostics.setdefault(line, None)

    if tests:
        return [f"Failed {name}" + (f" | {message}" if message else "") for name, message in tests.items()]
    return list(diagnostics) or list(tail)


def run_check(commands, base_seconds, results, label, check, flight):
    started = time.monotonic()
    budget = host_timeout(base_seconds)
    deadline = started + budget
    details = []
    code = 0
    timed_out = False
    test_matched = False
    with tempfile.NamedTemporaryFile(
        mode="wb", buffering=0, dir=results, prefix=f"{check}-", suffix=".log", delete=False,
    ) as log:
        log_path = Path(log.name)
        for command in commands:
            start = log.tell()
            code_for_command, timed_out = run_command(command, log, deadline, flight)
            end = log.tell()
            if check == "test" and not code_for_command:
                test_matched |= any(line.startswith(("Passed!", "Skipped!")) for line in log_lines(start, end, log_path))
            if code_for_command:
                code = code_for_command
                errors = failure_details(log_lines(start, end, log_path))
                details.extend(errors or [f"{shlex.join(command)} produced no diagnostic output"])
            if timed_out:
                break

    if check == "test" and not code and not test_matched:
        code = 1
        details.append("No test results matched the filter in the selected projects.")
    duration = time.monotonic() - started
    if timed_out:
        status = f"TIMEOUT after {budget}s"
    elif code:
        status = f"FAIL (exit {code})"
    else:
        status = "PASS"
    summary = f"{label} | {status} | {duration:.1f}s | log: {log_path}"
    details = list(dict.fromkeys(details))
    if len(details) >= MAX_SUMMARY_LINES:
        shown = MAX_SUMMARY_LINES - 2
        details = details[:shown] + [f"{len(details) - shown} more diagnostic lines in the full log"]
    return code, "\n".join([summary, *(line[:500] for line in details)])


def interrupted(signum, _frame):
    raise SystemExit(128 + signum)


def run_worker(flight, commands, seconds, results, label, check):
    # Share the locked descriptor with the worker. If this invocation is
    # killed, the worker still enforces the deadline and publishes the result.
    with flight:
        fd = flight.fileno()
        request = json.dumps([commands, seconds, str(results), label, check])
        worker = subprocess.Popen(
            [sys.executable, "-B", __file__, "--worker", str(fd), request],
            pass_fds=(fd,), start_new_session=True,
        )
    try:
        worker.wait()
    finally:
        stop_if_running(worker)


def worker_main(fd, request):
    commands, seconds, results, label, check = json.loads(request)
    signal.signal(signal.SIGTERM, interrupted)
    with os.fdopen(int(fd), "wb") as flight:
        code, summary = run_check(commands, seconds, Path(results), label, check, flight)
        flight.write(json.dumps([code, summary]).encode() + b"\n")


def command_main(request):
    command, log_fd, deadline, flight_fd = json.loads(request)
    with os.fdopen(log_fd, "wb", buffering=0) as log:
        result = wait_for_command(command, log, deadline, flight_fd)
    try:
        os.write(sys.stdout.fileno(), json.dumps(result).encode())
    except BrokenPipeError:
        # The command is finished, but the worker that requested it is gone.
        pass


def exec_command(request):
    command, log_fd, deadline, flight_fd = json.loads(request)
    try:
        # Keep the flight lock and the supervisor's status pipe until the
        # record is visible. The check and its descendants get only the log.
        if hasattr(os, "pidfd_open"):
            pid = os.getpid()
            record = {"pid": pid, "start": process_start(pid), "deadline": deadline}
            encoded = json.dumps(record).encode() + b"\n"
            if os.write(flight_fd, encoded) != len(encoded):
                raise OSError("Incomplete check command registration")
        os.close(flight_fd)
        os.dup2(log_fd, sys.stdout.fileno())
        os.close(log_fd)
        os.execvpe(command[0], command, {**os.environ, "DOTNET_CLI_UI_LANGUAGE": "en-US", "NO_COLOR": "1"})
    except OSError as error:
        print(f"Error: {error}", file=sys.stderr)
        return 1


def shared_result(key, commands, seconds, results, label, check):
    with check_flight(key) as (writer, flight):
        if writer is not None:
            run_worker(writer, commands, seconds, results, label, check)
        fcntl.flock(flight, fcntl.LOCK_SH)
        record = flight_record(flight.fileno())
        if isinstance(record, list):
            return record
        wait_for_interrupted_command(flight.fileno())
        return 1, f"{label} | FAIL | interrupted"


def main():
    args = parse_check()
    seconds, commands = check_commands(args)
    # The managed attempt supplies its own results directory. The fallback is
    # useful for local contributors and stays scoped to the current checkout.
    result_root = Path(os.environ.get("JOB_RESULTS_DIR") or ROOT / "results").resolve()
    results = result_root / "agent-check"
    results.mkdir(parents=True, exist_ok=True)
    os.chdir(ROOT)
    identity = [str(ROOT), str(result_root), args.check, commands, os.environ.get("SKIP_BILLABLE")]
    key = hashlib.sha256(json.dumps(identity).encode()).hexdigest()
    label = shlex.join(["agent-check", *sys.argv[1:]]).replace("\n", "\\n").replace("\r", "\\r")
    for signum in (signal.SIGINT, signal.SIGTERM):
        signal.signal(signum, interrupted)
    code, summary = shared_result(key, commands, seconds, results, label, args.check)
    print(summary)
    return code


if __name__ == "__main__":
    if sys.argv[1:2] == ["--worker"]:
        worker_main(*sys.argv[2:])
    elif sys.argv[1:2] == ["--command"]:
        command_main(*sys.argv[2:])
    elif sys.argv[1:2] == ["--exec-command"]:
        raise SystemExit(exec_command(*sys.argv[2:]))
    else:
        raise SystemExit(main())
