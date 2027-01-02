"""Run repository checks with quiet output and share overlapping results."""

import argparse
from collections import deque
from contextlib import contextmanager, ExitStack
import errno
import fcntl
import hashlib
import json
import math
import os
from pathlib import Path
import re
import resource
import select
import shlex
import signal
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET

import agent_check_scope as scope


ROOT = Path(__file__).resolve().parent.parent
BACKEND_TESTS = Path("backend.Tests")
# Runs every backend test project in parallel once backend.Tests is split (AGT-4750).
BACKEND_SOLUTION_FILTER = BACKEND_TESTS / "OrchestratorApi.Tests.slnf"
OTHER_PROJECTS = {
    "backend-isolated": "backend.Isolated.Tests/OrchestratorApi.Isolated.Tests.csproj",
    "runner": "runner.Tests/AgentRunner.Tests.csproj",
    "task-server": "task-server.Tests/TaskServer.Tests.csproj",
    "orchestrator-engine": "orchestrator-engine.Tests/OrchestratorEngine.Tests.csproj",
}
CLASS_DECLARATION = r"^[ \t]*(?:(?:public|internal|sealed|static|abstract|partial|file)\s+)*(?:class|record)\s+{}\b"
GUARD_FILTER = "FullyQualifiedName~.Architecture.|Category=Guard"
TEST_FILTER = "Category!=MachineBound"
NPM = ["bash", "scripts/npm-frontend.sh", "run"]
REPOSITORY_LINT = ["node", "scripts/lint-repository.mjs"]
CHECKS = {
    "build": (1800, ["dotnet", "build", "agent-taskboard.sln", "--no-restore"]),
    "release-build": (1800, ["bash", "scripts/check-release-build.sh"]),
    "frontend-build": (900, NPM + ["build"]),
    "frontend-lint": (900, NPM + ["lint"]),
    "self-test": (120, [sys.executable, "-B", "scripts/agent-check.test.py"]),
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
VERIFY_TEMP_ROOT = Path("/tmp")
# Below this share of free memory, verify stops the compiler of its attempt before the tests.
MIN_FREE_MEMORY_SHARE = 0.30
COMPILER_STOP_SECONDS = 5


def backend_projects():
    """The backend test projects: one before the split of AGT-4750, one per area after it."""
    folder = ROOT / BACKEND_TESTS
    found = sorted(path.relative_to(ROOT) for path in folder.rglob("*.csproj")
                   if not {"bin", "obj"} & set(path.relative_to(folder).parts))
    return found or [BACKEND_TESTS / "OrchestratorApi.Tests.csproj"]


def project_aliases():
    """Alias to its test projects. `backend` names every backend test project and,
    after the split, `backend-<area>` one of them."""
    backend = backend_projects()
    aliases = {"backend": backend}
    if len(backend) > 1:
        aliases.update({f"backend-{project.parent.name.lower()}": [project] for project in backend})
    aliases.update({name: [Path(path)] for name, path in OTHER_PROJECTS.items()})
    return aliases


def guard_projects():
    """The backend Guards project once it exists, else every backend test project, and the other
    projects that hold guard tests."""
    backend = backend_projects()
    guards = [project for project in backend if project.parent.name == "Guards"] or backend
    return [*guards, *(Path(path) for path in OTHER_PROJECTS.values())]


def test_targets(projects):
    """One parallel run of the solution filter replaces the separate backend test projects."""
    backend = backend_projects()
    if len(backend) > 1 and (ROOT / BACKEND_SOLUTION_FILTER).is_file() and set(backend) <= set(projects):
        return [BACKEND_SOLUTION_FILTER, *(project for project in projects if project not in backend)]
    return projects


def shared_test_sources():
    """Sources backend.Tests/Directory.Build.props compiles into every backend test project.

    They hold module initializers and global usings, not tests, so a change to
    one needs no focused test class; the guards still run.
    """
    props = ROOT / BACKEND_TESTS / "Directory.Build.props"
    if not props.is_file():
        return set()
    includes = re.findall(r'<Compile Include="\$\(MSBuildThisFileDirectory\)([^"*]+)"', props.read_text(encoding="utf-8"))
    return {BACKEND_TESTS / include.replace("\\", "/") for include in includes}


def declaring_project(projects, test_class):
    """The one project among projects whose sources declare a class named in test_class."""
    names = [name for name in test_class.split(".") if name]
    found = [project for project in projects if any(
        re.search(CLASS_DECLARATION.format(re.escape(name)), path.read_text(encoding="utf-8", errors="replace"), re.MULTILINE)
        for path in (ROOT / project.parent).rglob("*.cs") for name in names)]
    if len(found) != 1:
        raise ValueError(f"{test_class} is declared in {len(found)} of these projects; name one with backend-<area>")
    return found[0]


def parse_check(argv=None, named=False):
    parser = argparse.ArgumentParser(description=__doc__)
    checks = parser.add_subparsers(dest="check", required=True)
    for name in (*CHECKS, "guards", "docs"):
        checks.add_parser(name)
    verify = checks.add_parser("verify", help="build once, then run required local checks")
    verify.add_argument("--base", required=True, help="integration ref or SHA to compare with")
    verify.add_argument("--test", nargs=2, action="append", default=[], metavar=("PROJECT", "CLASS"),
                        help="required test class in a named or solution test project (repeatable)")
    verify.add_argument("--full", action="store_true", help="build the full solution")
    test = checks.add_parser("test", help="run a .NET test class or VSTest filter")
    test.add_argument("filter", nargs="?" if named else None)
    test.add_argument("--project", choices=project_aliases())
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
            ["node", "--test", "scripts/check-doc-index.test.mjs"],
            ["node", "scripts/check-doc-index.mjs"],
            ["node", "--test", "scripts/check-public-docs.test.mjs"],
            ["node", "scripts/check-public-docs.mjs", "--verify-install-urls"],
        ]

    test_filter = GUARD_FILTER
    projects = guard_projects()
    if args.check == "test":
        aliases = project_aliases()
        projects = aliases[args.project] if args.project else list(dict.fromkeys(
            project for listed in aliases.values() for project in listed))
        test_filter = args.filter
        if test_filter and re.fullmatch(r"[\w.]+", test_filter):
            test_filter = f"FullyQualifiedName~{test_filter}"
    return 300 * len(projects), [dotnet_test(project, test_filter) for project in test_targets(projects)]


def dotnet_test(project, test_filter, category=TEST_FILTER):
    selection = f"({category})&({test_filter})" if test_filter else category
    return ["dotnet", "test", str(project), "--no-build", "--filter", selection]


def author_request(args):
    # Resolve the ref as a commit before passing it to any other Git command.
    base = scope.git("rev-parse", "--verify", "--end-of-options", f"{args.base}^{{commit}}").decode().strip()
    _, _, fingerprint, _, _ = scope.snapshot(base)
    return {"base": base, "fingerprint": fingerprint, "full": args.full, "tests": args.test}


def host_timeout(base_seconds):
    try:
        load = os.getloadavg()[0]
    except OSError:
        return base_seconds
    cpu_count = os.cpu_count() or 1
    return math.ceil(base_seconds * max(1, min(4, load / cpu_count)))


@contextmanager
def check_flight(key, temp_root=None):
    # The gate protects the active file's name. Followers keep its descriptor,
    # so a new invocation can start immediately without replacing their result.
    state = (temp_root or Path(tempfile.gettempdir())) / f"agent-check-{os.getuid()}"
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
    with command_process(flight.fileno()) as (wait_for_exit, _):
        if wait_for_exit is not None and not wait_for_exit(0):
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


def write_flight_record(fd, record, *, kind="result"):
    encoded = json.dumps(record).encode() + b"\n"
    size = os.fstat(fd).st_size
    # A launcher may have died or received a short write before the newline.
    # Keep the next record on its own line so the reader can recover it.
    if size and os.pread(fd, 1, size - 1) != b"\n":
        encoded = b"\n" + encoded
    if os.write(fd, encoded) != len(encoded):
        raise OSError(f"Incomplete check {kind}")


def process_fields(pid):
    # The comm field may contain spaces and parentheses. The result starts
    # with field 3 of the stat file.
    stat = Path(f"/proc/{pid}/stat").read_bytes()
    return stat.rsplit(b")", 1)[1].split()


def process_identity(pid):
    # Field 22 is the process start time in clock ticks. Field 3 is the
    # process state.
    fields = process_fields(pid)
    return int(fields[19]), fields[0]


def command_is_running(record):
    try:
        start, state = process_identity(record["pid"])
    except (FileNotFoundError, ProcessLookupError):
        return False
    return start == record["start"] and state not in (b"Z", b"X")


def wait_for_proc_exit(record, timeout):
    deadline = None if timeout is None else time.monotonic() + timeout
    while command_is_running(record):
        delay = 0.1 if deadline is None else min(0.1, deadline - time.monotonic())
        if delay <= 0:
            return False
        time.sleep(delay)
    return True


@contextmanager
def command_process(fd):
    record = flight_record(fd)
    if not isinstance(record, dict) or "pid" not in record:
        yield None, None
        return
    with ExitStack() as stack:
        process = None
        if hasattr(os, "pidfd_open"):
            try:
                process = os.pidfd_open(record["pid"])
            except ProcessLookupError:
                yield None, None
                return
            except OSError as error:
                if error.errno != errno.ENOSYS:
                    raise
            else:
                stack.callback(os.close, process)
        if not command_is_running(record):
            yield None, None
        elif process is None:
            yield lambda timeout: wait_for_proc_exit(record, timeout), record
        else:
            poll = select.poll()
            poll.register(process, select.POLLIN)
            yield lambda timeout: bool(poll.poll(None if timeout is None else math.ceil(timeout * 1000))), record


def wait_for_interrupted_command(fd):
    with command_process(fd) as (wait_for_exit, record):
        if wait_for_exit is None:
            return False
        remaining = max(0, record["deadline"] - time.monotonic())
        if wait_for_exit(remaining) or not command_is_running(record):
            return False
        try:
            os.killpg(record["pid"], signal.SIGKILL)
        except ProcessLookupError:
            pass
        wait_for_exit(None)
        return True


def stop_if_running(process):
    if process.returncode is None:
        process.terminate()
        process.wait()


def run_command(command, log, deadline, flight, output_lock=None):
    # The supervisor keeps the flight locked and enforces the timeout if the
    # worker is killed. The command records its identity before exec so a
    # surviving caller can wait for it if the supervisor is killed.
    log_fd = log.fileno()
    flight_fd = flight.fileno()
    request = json.dumps([command, log_fd, deadline, flight_fd])
    descriptors = (flight_fd, log_fd)
    if output_lock is not None:
        descriptors += (output_lock.fileno(),)
    supervisor = subprocess.Popen(
        [sys.executable, "-B", __file__, "--command", request],
        pass_fds=descriptors, stdout=subprocess.PIPE, start_new_session=True,
    )
    try:
        output, _ = supervisor.communicate()
    finally:
        stop_if_running(supervisor)
    if supervisor.returncode:
        timed_out = wait_for_interrupted_command(flight_fd)
        log.write(b"Error: check command supervisor was interrupted\n")
        return (124, True, 0.0) if timed_out else (1, False, 0.0)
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


def log_lines(start, end, log_path, *, strip=True):
    with log_path.open("rb") as log:
        log.seek(start)
        while log.tell() < end:
            line = ANSI.sub("", log.readline().decode(errors="replace"))
            yield line.strip() if strip else line.rstrip()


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


def run_check(commands, base_seconds, results, label, check, flight, output_lock=None, metrics=None):
    started = time.monotonic()
    budget = host_timeout(base_seconds)
    deadline = started + budget
    details = []
    code = 0
    timed_out = False
    test_matched = False
    cpu_seconds = 0.0
    with tempfile.NamedTemporaryFile(
        mode="wb", buffering=0, dir=results, prefix=f"{check}-", suffix=".log", delete=False,
    ) as log:
        log_path = Path(log.name)
        for command in commands:
            start = log.tell()
            code_for_command, timed_out, command_cpu_seconds = run_command(command, log, deadline, flight, output_lock)
            cpu_seconds += command_cpu_seconds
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
    if metrics is not None:
        metrics.update(elapsedMs=round((time.monotonic() - started) * 1000), cpuSeconds=cpu_seconds)
    return check_summary(label, code, timed_out, budget, started, log_path, details)


def check_summary(label, code, timed_out, budget, started, log_path, details):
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


@contextmanager
def lock_outputs(check):
    # Keep tests on the outputs from the same build, even when another wrapper
    # command is started with different arguments or a different results path.
    if check not in {"verify", "build", "test", "guards", "release-build", "frontend-e2e", "build-named", "test-named"}:
        yield None
        return
    info = ROOT.stat()
    checkout = hashlib.sha256(os.fsencode(ROOT) + f":{info.st_dev}:{info.st_ino}".encode()).hexdigest()
    # Use one lock namespace even if callers have different TMPDIR values.
    locks = Path("/tmp") / f"agent-check-outputs-{os.getuid()}"
    locks.mkdir(mode=0o700, exist_ok=True)
    with (locks / checkout).open("a+b") as lock:
        mode = fcntl.LOCK_SH if check in {"test", "guards"} else fcntl.LOCK_EX
        fcntl.flock(lock, mode)
        yield lock


def matched_tests(directory):
    total = 0
    for report in directory.glob("*.trx"):
        counters = ET.parse(report).find("./{*}ResultSummary/{*}Counters")
        if counters is None:
            raise ValueError(f"Missing VSTest counters in {report.name}")
        total += int(counters.attrib["total"])
    return total


def machine_bound_count(project, test_class, log, deadline, flight, output_lock):
    selection = f"FullyQualifiedName~{test_class}"
    listing = dotnet_test(project, selection, category="Category=MachineBound") + ["--list-tests"]
    start = log.tell()
    code, timed_out, cpu = run_command(listing, log, deadline, flight, output_lock)
    count = 0
    if not code:
        # VSTest indents display names, which can omit the class name entirely.
        lines = log_lines(start, log.tell(), Path(log.name), strip=False)
        for line in lines:
            if line.strip() == "The following Tests are available:":
                count = sum(row.startswith("    ") for row in lines)
                break
    return code, timed_out, cpu, count


def named_class(test_filter):
    """The class of a --test filter, or None for a guard filter."""
    return None if GUARD_FILTER in test_filter else test_filter.removeprefix("FullyQualifiedName~")


def guard_tests(places):
    """Guard filters per project: every guard, or only the recorded readers of the changed places.

    The second value names the recorded classes per project for the receipt.
    """
    if places is None:
        return [(project, GUARD_FILTER) for project in guard_projects()], {}
    classes = {}
    for folder, names in scope.recorded_guards(places).items():
        candidates = [project for project in guard_projects() if Path(folder) in project.parents]
        if not candidates:
            raise ValueError(f"{scope.GUARD_READERS} names the unknown test folder {folder}")
        for name in names:
            project = candidates[0] if len(candidates) == 1 else declaring_project(candidates, name.split("+")[-1])
            classes.setdefault(project, []).append(name)
    return [(project, f"({GUARD_FILTER})&({'|'.join(f'FullyQualifiedName~.{name}.' for name in names)})")
            for project, names in sorted(classes.items())], classes


def author_tests(request, projects, changed, solution, places=None):
    focused = set()
    aliases = project_aliases()
    for name, test_class in request["tests"]:
        if not re.fullmatch(r"[\w.]+", test_class):
            raise ValueError(f"Expected a test class name: {test_class}")
        candidates = aliases.get(name, [Path(name)])
        project = candidates[0] if len(candidates) == 1 else declaring_project(candidates, test_class)
        if project not in projects or not project.stem.endswith(".Tests"):
            raise ValueError(f"Unknown solution test project: {name}")
        focused.add((project, f"FullyQualifiedName~{test_class}"))

    test_projects = {project for project in projects if project.stem.endswith(".Tests")}
    shared = shared_test_sources()
    changed_tests = scope.source_owners(
        {path for path in changed if path.suffix == ".cs" and path not in shared
         and any(part.endswith(".Tests") for part in path.parts[:-1])},
        test_projects,
    )
    selected = {project for project, _ in focused}
    if changed_tests is None or changed_tests - selected:
        missing = ", ".join(map(str, sorted(changed_tests - selected))) if changed_tests else "unmapped tests"
        raise ValueError(f"Supply required --test filters for changed test projects: {missing}")
    guards, guard_classes = guard_tests(places)
    required_projects = selected | {project for project, _ in guards}
    for project in sorted(required_projects):
        if not scope.default_test_build(solution, project):
            raise ValueError(f"The solution must build {project} in Debug|Any CPU for --no-build tests")
    return sorted(focused) + guards, required_projects, guard_classes


def mark_outputs_dirty(output_lock):
    output_lock.seek(0)
    output_lock.write(b"1")
    output_lock.flush()


@contextmanager
def author_log(results):
    with ExitStack() as stack:
        with scope.artifact_records(results) as records:
            log = stack.enter_context(tempfile.NamedTemporaryFile(
                mode="wb", buffering=0, dir=results, prefix="verify-", suffix=".log", delete=False,
            ))
            log_path = Path(log.name)
            try:
                scope.record_artifact(records, log_path.name, os.fstat(log.fileno()))
            except OSError:
                log_path.unlink()
                raise
        yield log


def attempt_compiler():
    """Return the ID of the compiler server that the runner gave this attempt, or None."""
    if os.environ.get("UseSharedCompilation", "").lower() != "true":
        return None
    return os.environ.get("SharedCompilationId") or None


def compiler_processes(compiler_id):
    """Map the (pid, start) of each compiler server with this pipe name to its processor seconds."""
    argument = f"-pipename:{compiler_id}".encode()
    processes = {}
    for directory in Path("/proc").glob("[0-9]*"):
        try:
            if directory.stat().st_uid != os.getuid():
                continue
            fields = process_fields(directory.name)
            if argument not in (directory / "cmdline").read_bytes().split(b"\0"):
                continue
        except OSError:
            continue  # The process ended during the scan.
        # Fields 14 and 15 are utime and stime in clock ticks.
        ticks = int(fields[11]) + int(fields[12])
        processes[int(directory.name), int(fields[19])] = ticks / os.sysconf("SC_CLK_TCK")
    return processes


def stop_compiler(compiler_id):
    """Stop the compiler server with this pipe name. Return False if it still runs."""
    records = [{"pid": pid, "start": start} for pid, start in compiler_processes(compiler_id)]
    for signum in (signal.SIGTERM, signal.SIGKILL):
        records = [record for record in records if command_is_running(record)]
        for record in records:
            try:
                os.kill(record["pid"], signum)
            except ProcessLookupError:
                pass
        deadline = time.monotonic() + COMPILER_STOP_SECONDS
        records = [record for record in records
                   if not wait_for_proc_exit(record, max(0, deadline - time.monotonic()))]
    return not records


def free_memory_share(proc=Path("/proc"), cgroups=Path("/sys/fs/cgroup")):
    """Return the smallest free share of the host and the own cgroups, or None without /proc/meminfo."""
    try:
        meminfo = dict(line.split(":", 1) for line in (proc / "meminfo").read_text().splitlines())
        total, available = (int(meminfo[name].split()[0]) for name in ("MemTotal", "MemAvailable"))
        shares = [available / total]
    except (OSError, ValueError, KeyError, IndexError, ZeroDivisionError):
        return None
    try:
        own = [line[3:] for line in (proc / "self/cgroup").read_text().splitlines() if line.startswith("0::")]
    except OSError:
        own = []
    for path in own:
        for group in (Path(path), *Path(path).parents):
            directory = cgroups / str(group).lstrip("/")
            try:
                limit = (directory / "memory.max").read_text().strip()
                if limit == "max":
                    continue
                current = int((directory / "memory.current").read_text())
                stat = dict(line.split() for line in (directory / "memory.stat").read_text().splitlines())
                shares.append((int(limit) - current + int(stat["inactive_file"])) / int(limit))
            except (OSError, ValueError, KeyError, ZeroDivisionError):
                continue  # The root cgroup has no memory limit files.
    return min(shares)


def apply_compiler_memory_rule(compiler_id):
    share = free_memory_share()
    low = share is None or share < MIN_FREE_MEMORY_SHARE
    stopped = low and stop_compiler(compiler_id)
    return {"compiler": "stopped" if stopped else "kept",
            "freeMemoryShare": None if share is None else round(share, 2)}


def run_author(request, results, flight, output_lock):
    started = time.monotonic()
    steps = []
    details = []
    code = 1
    timed_out = False
    budget = host_timeout(
        1800 + 300 * (len(request["tests"]) + len(guard_projects()) + 1) + CHECKS["frontend-lint"][0]
    )
    deadline = started + budget
    receipt = {"inputFingerprint": request["fingerprint"], "steps": steps}
    with (
        tempfile.TemporaryDirectory(dir=VERIFY_TEMP_ROOT, prefix="agent-check-verify-") as scratch,
        author_log(results) as log,
    ):
        log_path = Path(log.name)
        scratch = Path(scratch)
        try:
            head, base, fingerprint, changed, inputs = scope.snapshot(request["base"])
            if fingerprint != request["fingerprint"]:
                raise ValueError("Worktree inputs changed before verification started.")
            solution = scope.SOLUTION.read_text(encoding="utf-8-sig")
            projects = scope.solution_projects(solution)
            output_lock.seek(0)
            recovery = bool(output_lock.read(1))
            places, full_reason = scope.read_scope(changed, inputs, request["full"], recovery)
            tests, test_projects, guard_classes = author_tests(request, projects, changed, solution, places)
            if places is None:
                build_scope, selected = scope.build_scope(
                    solution, projects, changed, inputs, test_projects, request["full"] or recovery,
                )
                receipt.update(checkScope="full", checkScopeReason=full_reason)
            else:
                build_scope, selected = scope.tests_scope(solution, projects, test_projects)
                receipt.update(
                    checkScope="reduced", changedPlaces=places,
                    guardClasses={str(project): names for project, names in sorted(guard_classes.items())},
                    checkScopeReason=f"Every changed path lies in {', '.join(places)} and no .NET project takes one as an "
                                     f"input. Guard classes that {scope.GUARD_READERS} does not record for these places "
                                     "do not read the changed files, so they and the build for them were left out.",
                )
            receipt.update(head=head, mergeBase=base, buildScope=build_scope, projects=list(map(str, sorted(selected))))
            target = scope.SOLUTION if build_scope == "solution" else scope.write_filter(scratch, ROOT, selected)
            compiler_id = attempt_compiler()
            build = ["dotnet", "build", str(target), "--no-restore",
                     "-p:UseRazorBuildServer=false" if compiler_id else "--disable-build-servers"]
            if recovery:
                build.append("--no-incremental")
            builds = build_scope != "none"
            checks = [("build", build, None, None)] if builds else []
            for i, (project, test_filter) in enumerate(tests):
                reports = scratch / str(i)
                command = dotnet_test(project, test_filter) + [
                    "--logger", "trx", "--results-directory", str(reports),
                ]
                checks.append(("test", command, reports, named_class(test_filter)))
            checks.append(("lint", CHECKS["frontend-lint"][1], None, None))
            checks.append(("repository-lint", REPOSITORY_LINT, None, None))
            build_failed = False
            # If this worker is killed or inputs drift during the check, the
            # next verification must replace potentially mixed build outputs.
            if builds and not recovery:
                mark_outputs_dirty(output_lock)
            code = 0
            for name, command, reports, test_class in checks:
                if build_failed and reports is not None:
                    continue
                reuse_compiler = name == "build" and compiler_id is not None
                compilers = compiler_processes(compiler_id) if reuse_compiler else {}
                start, step_started = log.tell(), time.monotonic()
                exit_code, timed_out, cpu_seconds = run_command(command, log, deadline, flight, output_lock)
                step = {"name": name, "command": command,
                        "wallSeconds": round(time.monotonic() - step_started, 3), "cpuSeconds": round(cpu_seconds, 3)}
                if reuse_compiler:
                    # The server is no child of the build command, so its processor time is counted here.
                    cpu_seconds += sum(seconds - compilers.get(process, 0)
                                       for process, seconds in compiler_processes(compiler_id).items())
                    step["cpuSeconds"] = round(cpu_seconds, 3)
                    step.update(apply_compiler_memory_rule(compiler_id))
                elif name == "build":
                    step["compiler"] = "new"
                if reports is not None:
                    if test_class:
                        step["testClass"] = test_class
                    try:
                        step["matchedTests"] = matched_tests(reports)
                    except (ET.ParseError, ValueError, KeyError) as error:
                        details.append(f"Invalid VSTest report for {command[2]}: {error}")
                        step["matchedTests"] = 0
                        exit_code = exit_code or 1
                    if not exit_code and step["matchedTests"] == 0 and test_class:
                        exit_code, timed_out, discovery_cpu, excluded = machine_bound_count(
                            command[2], test_class, log, deadline, flight, output_lock,
                        )
                        step["cpuSeconds"] = round(cpu_seconds + discovery_cpu, 3)
                        step["wallSeconds"] = round(time.monotonic() - step_started, 3)
                        if exit_code:
                            details.append(f"Test discovery failed for {test_class} in {command[2]}")
                        elif excluded:
                            step.update(skipReason="MachineBound", excludedTests=excluded)
                    if not exit_code and step["matchedTests"] <= 0 and "skipReason" not in step:
                        exit_code = 1
                        details.append(f"No tests matched in {command[2]} for {command[5]}")
                step["exitCode"] = exit_code
                steps.append(step)
                if exit_code:
                    code = exit_code
                    build_failed |= name == "build"
                    details.extend(failure_details(log_lines(start, log.tell(), log_path)))
                if timed_out:
                    break
            named_count = sum(named_class(test_filter) is not None for _, test_filter in tests)
            if named_count and sum("skipReason" in step for step in steps) == named_count:
                receipt["allNamedTestsSkipped"] = True
                code = code or 1
                details.insert(0, "No named test ran. All named filters matched only MachineBound tests.")
            if scope.snapshot(request["base"])[2] != fingerprint:
                raise ValueError("Worktree inputs changed during verification. Run verification again.")
            # A skipped build proves nothing about the outputs, so it leaves their marker alone.
            if builds and not timed_out and (not recovery or not build_failed):
                output_lock.truncate(0)
        except (ValueError, OSError, subprocess.CalledProcessError, ET.ParseError) as error:
            details.append(str(error))
            code = code or 1

    receipt.update(exitCode=code, timedOut=timed_out, wallSeconds=round(time.monotonic() - started, 3))
    return {"receipt": receipt, "details": details, "log": str(log_path), "started": started, "budget": budget}


def finish_author(author, result, results, label):
    receipt = result["receipt"]
    details = result["details"]
    if not receipt["exitCode"]:
        try:
            if scope.snapshot(author["base"])[2] != author["fingerprint"]:
                raise ValueError("Worktree inputs changed before the result was returned.")
        except (ValueError, OSError, subprocess.CalledProcessError) as error:
            details.append(str(error))
            receipt["exitCode"] = 1
            with lock_outputs("verify") as output_lock:
                mark_outputs_dirty(output_lock)

    # Callers share the build and log. Each caller publishes its own receipt
    # after validating inputs, since followers can receive the result later.
    receipt["diagnostics"] = details[:MAX_SUMMARY_LINES]
    log_path = Path(result["log"])
    with scope.artifact_records(results) as records:
        with tempfile.NamedTemporaryFile(mode="w", dir=results, prefix=f".{log_path.stem}-", suffix=".tmp",
                                        delete=False) as pending:
            pending_path = Path(pending.name)
            receipt_path = results / f"{pending_path.stem[1:]}.json"
            try:
                info = os.fstat(pending.fileno())
                scope.record_artifact(records, pending_path.name, info)
                json.dump(receipt, pending, indent=2)
                scope.record_artifact(records, receipt_path.name, info)
                pending.close()
                pending_path.replace(receipt_path)
            finally:
                pending_path.unlink(missing_ok=True)
                if records is not None:
                    (records / pending_path.name).unlink(missing_ok=True)
    if receipt.get("checkScope") == "reduced":
        count = sum(map(len, receipt["guardClasses"].values()))
        label += f" | .NET checks reduced to {count} guard classes for {', '.join(receipt['changedPlaces'])}"
        if receipt.get("buildScope") == "none":
            label += ", no .NET build"
    for step in receipt["steps"]:
        if "skipReason" in step:
            label += f" | Skipped {step['testClass']} ({step['excludedTests']} {step['skipReason']})"
    if receipt.get("allNamedTestsSkipped"):
        label += " | No named test ran"
    return check_summary(label, receipt["exitCode"], receipt["timedOut"], result["budget"],
                         result["started"], log_path,
                         [f"Receipt: {receipt_path}", *details])


def interrupted(signum, _frame):
    raise SystemExit(128 + signum)


def author_environment():
    env = os.environ.copy()
    # Build and test tools also create temporary files. Keep their scratch
    # outside the snapshot when callers supply an in-checkout temp directory.
    for name in ("TMPDIR", "TEMP", "TMP"):
        if env.get(name) and Path(env[name]).resolve().is_relative_to(ROOT):
            env[name] = str(VERIFY_TEMP_ROOT)
    if attempt_compiler():
        # Only the compiler server may outlive the build, no MSBuild process.
        env.update(MSBUILDDISABLENODEREUSE="1", DOTNET_CLI_USE_MSBUILD_SERVER="0")
    return env


def run_worker(flight, commands, seconds, results, label, check, author=None, measured=False):
    # Share the locked descriptor with the worker. If this invocation is
    # killed, the worker still enforces the deadline and publishes the result.
    with flight:
        fd = flight.fileno()
        request = json.dumps([commands, seconds, str(results), label, check, author, measured])
        worker = subprocess.Popen(
            [sys.executable, "-B", __file__, "--worker", str(fd), request],
            pass_fds=(fd,), start_new_session=True, env=author_environment() if author is not None else None,
        )
    try:
        worker.wait()
    finally:
        stop_if_running(worker)


def worker_main(fd, request):
    commands, seconds, results, label, check, author, measured = json.loads(request)
    signal.signal(signal.SIGTERM, interrupted)
    with os.fdopen(int(fd), "wb", buffering=0) as flight, lock_outputs(check) as output_lock:
        if author is None:
            metrics = {} if measured else None
            result = run_check(commands, seconds, Path(results), label, check, flight, output_lock, metrics)
            if metrics is not None:
                result = (*result, metrics)
        else:
            result = run_author(author, Path(results), flight, output_lock)
        write_flight_record(flight.fileno(), result)


def command_main(request):
    command, log_fd, deadline, flight_fd = json.loads(request)
    with os.fdopen(log_fd, "wb", buffering=0) as log:
        result = wait_for_command(command, log, deadline, flight_fd)
        usage = resource.getrusage(resource.RUSAGE_CHILDREN)
        result = (*result, usage.ru_utime + usage.ru_stime)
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
        pid = os.getpid()
        start, _ = process_identity(pid)
        write_flight_record(flight_fd, {"pid": pid, "start": start, "deadline": deadline},
                            kind="command registration")
        os.close(flight_fd)
        os.dup2(log_fd, sys.stdout.fileno())
        os.close(log_fd)
        os.execvpe(command[0], command, {**os.environ, "DOTNET_CLI_UI_LANGUAGE": "en-US", "NO_COLOR": "1"})
    except OSError as error:
        print(f"Error: {error}", file=sys.stderr)
        return 1


def shared_result(key, commands, seconds, results, label, check, author=None, measure=None):
    with check_flight(key, VERIFY_TEMP_ROOT if author is not None else None) as (writer, flight):
        if writer is not None:
            run_worker(writer, commands, seconds, results, label, check, author, measure is not None)
        fcntl.flock(flight, fcntl.LOCK_SH)
        record = flight_record(flight.fileno())
        if isinstance(record, list):
            code, summary, *metrics = record
            if measure is not None and metrics:
                measure({**metrics[0], "executionOwner": writer is not None})
            return code, summary
        if author is not None and isinstance(record, dict) and "receipt" in record:
            return record
        wait_for_interrupted_command(flight.fileno())
        return 1, f"{label} | FAIL | interrupted"


def main(argv=None, plan=None, measure=None, named=False):
    argv = sys.argv[1:] if argv is None else argv
    args = parse_check(argv, named=named)
    check = args.check
    result_root = Path(os.environ.get("JOB_RESULTS_DIR") or ROOT / "results").resolve()
    results = result_root / "agent-check"
    os.chdir(ROOT)
    author = None
    if args.check == "verify":
        try:
            author = author_request(args)
        except (OSError, subprocess.CalledProcessError) as error:
            print(f"agent-check verify | FAIL | Cannot snapshot inputs: {error}", file=sys.stderr)
            return 1
        seconds, commands = 0, []
    elif plan is not None:
        seconds = plan["timeoutSeconds"]
        commands = [
            ["env", "DOTNET_CLI_USE_MSBUILD_SERVER=0", "MSBUILDDISABLENODEREUSE=1",
             "/bin/sh", "-ec", step["command"]]
            for step in plan["steps"]
        ]
        # Approved suite commands carry their own test and exit validation.
        check += "-named"
    else:
        seconds, commands = check_commands(args)
    # The managed attempt supplies its own results directory. The fallback is
    # useful for local contributors and stays scoped to the current checkout.
    results.mkdir(parents=True, exist_ok=True)
    identity = [str(ROOT), str(result_root), check, commands, seconds, author, os.environ.get("SKIP_BILLABLE")]
    key = hashlib.sha256(json.dumps(identity).encode()).hexdigest()
    label = shlex.join(["agent-check", *argv]).replace("\n", "\\n").replace("\r", "\\r")
    for signum in (signal.SIGINT, signal.SIGTERM):
        signal.signal(signum, interrupted)
    result = shared_result(key, commands, seconds, results, label, check, author, measure)
    if author is not None and isinstance(result, dict):
        try:
            result = finish_author(author, result, results, label)
        except OSError as error:
            print(f"{label} | FAIL | Cannot finalize verification: {error}", file=sys.stderr)
            return 1
    code, summary = result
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
