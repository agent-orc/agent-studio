#!/usr/bin/env python3
"""Compare backend-routine layouts on one prepared Linux gate host."""

import argparse
from collections import Counter
from contextlib import ExitStack, contextmanager, suppress
from hashlib import sha256
import fcntl
import json
import math
import os
from pathlib import Path
import re
import shlex
import shutil
import signal
import statistics
import subprocess
import sys
import tempfile
import time

from verify_full import git, host_sample, plan as operator_plan, utc_now, write_json
from verify_full_reports import trx_report


HERE = Path(__file__).resolve().parent
GATE_PREFIX = "agentstudio-build-test-gate"
LAYOUTS = (1, 2, 4)
HANG_FLAGS = next(step.command[-4:] for step in operator_plan() if step.name == "test-backend")
PAGE_KIB = os.sysconf("SC_PAGE_SIZE") // 1024
SAMPLE_SECONDS = 0.5


class Stop:
    signal = None

    def request(self, signum, _frame):
        self.signal = signum


@contextmanager
def gate_locks(repo, gate_repo, gate_tmp):
    checkout_locks = {Path(git(path, "rev-parse", "--path-format=absolute", "--git-path", "verify-full.lock"))
                      for path in (repo, gate_repo)}
    slots = [gate_tmp / f"{GATE_PREFIX}.{slot}.lock" for slot in range(64)]
    with ExitStack() as stack:
        for path in [*sorted(checkout_locks), gate_tmp / f"{GATE_PREFIX}.integration.0.lock", *slots]:
            lock = stack.enter_context(path.open("a"))
            try:
                fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError as error:
                raise ValueError(f"Gate or benchmark holds {path}. Try again when the host is idle.") from error
        yield


def check_checkout(repo, sha, smoke):
    paths = ["."]
    if smoke and HERE.is_relative_to(repo):
        # Allow in-progress harness files during smoke runs. The candidate's .NET inputs still match HEAD.
        paths.extend(f":(exclude){path.relative_to(repo)}" for path in (
            Path(__file__).resolve(), HERE / "test_benchmark_backend_shards.py",
            HERE / "backend-shard-benchmark/Planner.csproj", HERE / "backend-shard-benchmark/Program.cs",
            HERE / "verify_full_reports.py"))
    if git(repo, "rev-parse", "HEAD") != sha or git(repo, "status", "--porcelain", "--untracked-files=all", "--", *paths):
        raise ValueError("The candidate checkout must match the pinned SHA and have clean source inputs.")


def build_digest(directory):
    digest = sha256()
    files = sorted(path for path in directory.rglob("*") if path.is_file())
    if not files:
        raise ValueError(f"No build output under {directory}.")
    for path in files:
        with path.open("rb") as stream:
            digest.update(os.fsencode(path.relative_to(directory)) + b"\0")
            digest.update(sha256_file(stream))
    return digest.hexdigest()


def sha256_file(stream):
    digest = sha256()
    for block in iter(lambda: stream.read(1024 * 1024), b""):
        digest.update(block)
    return digest.digest()


def benchmark_build_digest(test_digest, gate_digest):
    return sha256(bytes.fromhex(test_digest) + bytes.fromhex(gate_digest)).hexdigest()


def session_rss(sessions):
    totals = dict.fromkeys(sessions, 0)
    if not totals:
        return totals
    for entry in Path("/proc").iterdir():
        if entry.name.isdecimal():
            try:
                fields = (entry / "stat").read_text(errors="replace").rsplit(")", 1)[1].split()
                session = int(fields[3])
                if session in totals:
                    totals[session] += max(0, int(fields[21])) * PAGE_KIB
            except (FileNotFoundError, ProcessLookupError, PermissionError):
                continue
    return totals


class Child:
    def __init__(self, command, directory, env, log, stdin=None):
        self.log = log
        self.started = time.monotonic()
        self.process = None
        self.problem = None
        self.peak = 0
        with log.open("wb") as stream:
            try:
                self.process = subprocess.Popen(
                    command, cwd=directory, env=env, stdout=stream, stderr=subprocess.STDOUT,
                    stdin=subprocess.DEVNULL if stdin is None else stdin, start_new_session=True)
            except OSError as error:
                self.problem = str(error)

    def group_signal(self, signum):
        if self.process is not None:
            with suppress(ProcessLookupError):
                os.killpg(self.process.pid, signum)

    def finish(self):
        # A child such as testhost can outlive the dotnet CLI.
        self.group_signal(signal.SIGKILL)
        self.exit_code = self.process.wait() if self.process else None
        self.duration_ms = round((time.monotonic() - self.started) * 1000)


def run_command(command, directory, env, log, stop, seconds, stdin=None):
    if stop.signal:
        raise InterruptedError("Interrupted before command launch.")
    child = Child(command, directory, env, log, stdin)
    try:
        if child.process:
            deadline = time.monotonic() + seconds
            while child.process.poll() is None and not stop.signal and time.monotonic() < deadline:
                time.sleep(0.1)
            if child.process.poll() is None:
                child.group_signal(signal.SIGTERM)
                with suppress(subprocess.TimeoutExpired):
                    child.process.wait(5)
                child.problem = "Interrupted." if stop.signal else "Command exceeded its deadline."
    finally:
        child.finish()
    if stop.signal:
        raise InterruptedError("Interrupted.")
    if child.problem or child.exit_code:
        raise ValueError(f"{command[0]} failed ({child.problem or child.exit_code}). See {log}.")


def read_observation(child, index, trx):
    hang_path = trx.with_suffix(".hang")
    hang = hang_path.read_text() if hang_path.exists() else None
    timing, problem = trx_report(trx, recorded_at=utc_now(), host="", host_load=None,
                                 exit_code=child.exit_code, allow_skipped_only=True)
    cases = timing["cases"] if timing else []
    totals = timing["total"] if timing else dict.fromkeys(("tests", "passed", "failed", "skipped"), 0)
    return {
        "index": index, "exitCode": child.exit_code, "durationMs": child.duration_ms,
        "problem": child.problem or hang or problem, "log": str(child.log),
        "tests": {"total": totals["tests"], **{key: totals[key] for key in ("passed", "failed", "skipped")}},
        "classes": sorted({case["class"].strip() for case in cases}),
        "failedTests": sorted({case["name"] for case in cases if case["outcome"] == "Failed"}),
        "peakRssKiB": child.peak,
    }, [([case["class"], case["name"], case["testId"]], case["outcome"]) for case in cases]


def case_identity(cases):
    return Counter((tuple(case), outcome == "NotExecuted") for case, outcome in cases)


def run_trial(args, repo, env, helper, plan, layout, directory, stop, baseline):
    directory.mkdir()
    started = time.monotonic()
    deadline = started + args.trial_timeout
    count = layout["plan"]["count"]
    lanes = min(len(layout["shards"]), args.max_parallel)
    processors = max(1, args.effective_cpus // lanes)
    trial_env = {**env, "DOTNET_PROCESSOR_COUNT": str(processors)}
    pending = iter(layout["shards"])
    active = {}
    observations = []
    cases = []
    peak = 0
    loads = [os.getloadavg()[0]]
    next_sample = started
    try:
        while True:
            now = time.monotonic()
            if now >= next_sample:
                loads.append(os.getloadavg()[0])
                rss = session_rss(child.process.pid for child, _ in active.values() if child.process)
                peak = max(peak, sum(rss.values()))
                for child, _ in active.values():
                    if child.process:
                        child.peak = max(child.peak, rss[child.process.pid])
                next_sample = now + SAMPLE_SECONDS
            halt = "Interrupted." if stop.signal else "Trial exceeded its deadline." if now >= deadline else None
            if halt:
                for child, _ in active.values():
                    child.problem = halt
                    child.group_signal(signal.SIGTERM)
                # All lanes share the same bounded grace period.
                grace = time.monotonic() + 5
                for child, _ in active.values():
                    if child.process:
                        with suppress(subprocess.TimeoutExpired):
                            child.process.wait(max(0, grace - time.monotonic()))
            for index, (child, trx) in list(active.items()):
                if halt or child.process is None or child.process.poll() is not None:
                    child.finish()
                    observation, results = read_observation(child, index, trx)
                    observations.append(observation)
                    cases.extend(results)
                    del active[index]
            if halt:
                break
            for shard in (next(pending, None) for _ in range(lanes - len(active))):
                if shard is None:
                    break
                index = shard["index"]
                settings = directory / f"shard-{index + 1}.runsettings"
                settings.write_text(shard["settings"])
                trx = directory / f"shard-{index + 1}.trx"
                flags = ["--settings", str(settings)] if count > 1 else ["--filter", plan["baseFilter"]]
                watch = json.dumps({
                    "index": index, "count": count, "classes": shard["classes"], "estimatedMs": shard["estimatedMs"],
                })
                command = [*helper, "watch", watch, str(trx),
                           *shlex.split(plan["commandWithoutFilter"]), *flags, *HANG_FLAGS,
                           "--results-directory", str(directory), "--logger", f"trx;LogFileName={trx.name}",
                           "--logger", "console;verbosity=normal"]
                active[index] = (Child(command, repo, trial_env, trx.with_suffix(".log")), trx)
            if not active:
                break
            time.sleep(0.1)
    finally:
        for child, _ in active.values():
            child.finish()

    verdict_path = directory / "verdict.log"
    if stop.signal:
        verdict = {"failureKind": "Cancellation", "shards": []}
    else:
        with tempfile.TemporaryFile(mode="w+") as request:
            json.dump({"plan": layout["plan"], "shards": observations}, request)
            request.seek(0)
            try:
                run_command([*helper, "verdict"], repo, env, verdict_path, stop, 60, request)
                verdict = json.loads(verdict_path.read_text())
            except (ValueError, InterruptedError) as error:
                verdict = {"failureKind": "Cancellation" if stop.signal else "Environment",
                           "shards": [], "problem": str(error)}
    elapsed = time.monotonic() - started
    loads.append(os.getloadavg()[0])
    identity = case_identity(cases)
    complete = verdict["failureKind"] in ("None", "Code") and len(observations) == len(layout["shards"]) and all(
        item["outcome"] in ("passed", "failed", "empty") for item in verdict["shards"])
    if baseline is None and count == 1 and complete:
        baseline = identity
    parity = identity == baseline if complete and baseline is not None else None
    load_match = all(args.load_min <= load <= args.load_max for load in loads)
    shards = verdict["shards"]
    slowest = max(observations, key=lambda shard: shard["durationMs"], default=None)
    result = {
        "layout": count, "lanes": lanes, "processorsPerLane": processors,
        "planDigest": layout["plan"]["digest"], "strategy": layout["plan"]["strategy"],
        "wallSeconds": round(elapsed, 3), "peakRssKiB": peak, "slowestShard": slowest,
        "cases": len(cases), "skipped": sum(n for (_, skipped), n in identity.items() if skipped),
        "caseIdentities": [[*case, skipped, n] for (case, skipped), n in sorted(identity.items())],
        "parity": parity, "complete": complete, "failureKind": verdict["failureKind"],
        "infrastructureReds": sum(item["outcome"] == "infrastructure" for item in shards) if shards else 1,
        "verdictProblem": verdict.get("problem"), "shards": shards, "observations": observations,
        "load1": {"start": loads[0], "end": loads[-1], "min": min(loads), "max": max(loads), "inBand": load_match},
        "eligible": complete and parity is True and load_match and verdict["failureKind"] == "None",
    }
    write_json(directory.parent / f"{directory.name}.json", result)
    return result, baseline


def summary(directory, results, requested, valid_inputs):
    rows = ["| Layout | Eligible / requested | Wall p50 (s) | Wall p90 (s) | Slowest shard (s) | Peak RSS (MiB) | Cases / skips | Infrastructure reds |",
            "| --- | ---: | ---: | ---: | ---: | ---: | --- | ---: |"]
    for layout in LAYOUTS:
        group = [result for result in results if result["layout"] == layout]
        eligible = [result for result in group if result["eligible"] and valid_inputs]
        wall = sorted(result["wallSeconds"] for result in eligible)
        p50 = f"{statistics.median(wall):.3f}" if wall else "-"
        p90 = f"{wall[math.ceil(0.9 * len(wall)) - 1]:.3f}" if wall else "-"
        peak = max((result["peakRssKiB"] for result in group), default=0) / 1024
        slowest = max((result["slowestShard"]["durationMs"] for result in group if result["slowestShard"]), default=0)
        counts = ", ".join(sorted({f'{result["cases"]}/{result["skipped"]}' for result in group})) or "-"
        reds = sum(result["infrastructureReds"] for result in group)
        rows.append(f"| {layout} | {len(eligible)} / {requested} | {p50} | {p90} | {slowest / 1000:.3f} | {peak:.1f} | {counts} | {reds} |")
    table = "\n".join(rows) + "\n"
    if not valid_inputs:
        table += "\nInput validation failed. This run cannot be used for a layout decision.\n"
    temporary = directory / "summary.tmp"
    temporary.write_text(table)
    temporary.replace(directory / "summary.md")
    print(table, flush=True)


def arguments():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("sha", help="Full SHA of the prepared candidate checkout")
    parser.add_argument("output", type=Path, help="External directory for a new run folder")
    parser.add_argument("--repo", type=Path, default=Path.cwd(), help="Prepared candidate checkout with restored .NET assets")
    parser.add_argument("--gate-repo", type=Path, required=True, help="Checkout used by the host's verify_full.py")
    parser.add_argument("--gate-tmp", type=Path, default=Path("/tmp"), help="Effective temp directory of the managed gate")
    parser.add_argument("--cpus", required=True, help="Comma-separated Linux CPU IDs shared by all layouts")
    parser.add_argument("--load-min", type=float, required=True, help="Inclusive minimum 1-minute host load")
    parser.add_argument("--load-max", type=float, required=True, help="Inclusive maximum 1-minute host load")
    parser.add_argument("--trials", type=int, default=5, help="Trials per layout")
    parser.add_argument("--trial-timeout", type=int, default=2400, help="Whole-suite deadline in seconds")
    parser.add_argument("--timings", type=Path, help="Frozen copy of a gate timing snapshot")
    parser.add_argument("--select", action="append", default=[],
                        help="Smoke-only class or method prefix, optionally followed by @display-name-substring")
    parser.add_argument("--max-parallel", type=int, default=4, help="Smoke-only simultaneous test-process cap")
    parser.add_argument("--smoke-build-from", type=Path, help="Reuse a prior smoke run.json with the same SHA and build digest")
    args = parser.parse_args()
    if not re.fullmatch(r"[a-fA-F0-9]{40}|[a-fA-F0-9]{64}", args.sha):
        parser.error("Pass a full commit SHA.")
    if not re.fullmatch(r"\d+(,\d+)*", args.cpus):
        parser.error("Pass comma-separated numeric CPU IDs.")
    args.cpus = set(map(int, args.cpus.split(",")))
    args.cpu_count = len(args.cpus)
    if not args.cpus <= os.sched_getaffinity(0):
        parser.error("Requested CPUs are outside this process's allowed affinity.")
    if not (1 <= args.max_parallel <= 4
            and args.trials > 0 and args.trial_timeout > 0
            and 0 <= args.load_min <= args.load_max and math.isfinite(args.load_max)):
        parser.error("Invalid trial count, parallelism, deadline or load bounds.")
    if any(not re.fullmatch(r"[A-Za-z_][\w.+]*(?:@[\w: ,.]+)?", item) for item in args.select):
        parser.error("Use a fully qualified class or method prefix and an optional literal display-name substring.")
    if not args.select and (args.cpu_count % 4 or args.max_parallel != 4 or args.smoke_build_from):
        parser.error("Full measurements require a multiple of four CPUs and all four lanes.")
    return args


def cpu_budget(sample):
    return [entry for entry in sample["cpuLimits"] if entry["cpuMax"].split()[0] != "max"]


def run(args, stop):
    repo = Path(git(args.repo, "rev-parse", "--show-toplevel")).resolve()
    gate_repo = Path(git(args.gate_repo, "rev-parse", "--show-toplevel")).resolve()
    output = args.output.resolve()
    if output.is_relative_to(repo) or output.is_relative_to(gate_repo):
        raise ValueError("The output must be outside both checkouts.")
    sha = args.sha.lower()
    with gate_locks(repo, gate_repo, args.gate_tmp.resolve()):
        check_checkout(repo, sha, args.select)
        before = host_sample()
        original_cpus = set(before["affinityCpus"])
        args.effective_cpus = args.cpu_count
        for entry in cpu_budget(before):
            quota, period = map(int, entry["cpuMax"].split())
            if not args.select and quota < period * args.cpu_count:
                raise ValueError("The cgroup CPU quota is below the requested affinity budget.")
            args.effective_cpus = max(1, min(args.effective_cpus, quota // period))
        if not args.load_min <= before["loadAverage"][0] <= args.load_max:
            raise ValueError("The 1-minute host load is outside the configured band.")
        output.mkdir(parents=True, exist_ok=True)
        directory = Path(tempfile.mkdtemp(prefix=f"backend-shards-{sha[:12]}-", dir=output))
        print(f"Evidence directory {directory}", flush=True)
        try:
            return benchmark(args, repo, sha, directory, before, stop)
        finally:
            os.sched_setaffinity(0, original_cpus)


def benchmark(args, repo, sha, directory, before, stop):
    env = {**os.environ, "DOTNET_NOLOGO": "1", "MSBUILDDISABLENODEREUSE": "1",
           "DOTNET_CLI_USE_MSBUILD_SERVER": "0",
           "JOB_RESULTS_DIR": str(directory / "build-check")}
    if not args.smoke_build_from:
        run_command(["bash", "scripts/agent-check.sh", "build"], repo, env, directory / "build.log", stop, 2400)
    with tempfile.TemporaryDirectory(prefix="backend-shard-planner-") as work:
        scratch = Path(work)
        # Compile and resolve gate assemblies from the same private snapshot.
        build_bin = scratch / "gate-bin"
        shutil.copytree(repo / "backend/bin/Debug/net10.0", build_bin)
        gate_digest = build_digest(build_bin)
        # Keep the helper's obj/bin out of both source checkouts and the evidence.
        for path in (HERE / "backend-shard-benchmark").iterdir():
            if path.suffix in {".csproj", ".cs"}:
                (scratch / path.name).write_bytes(path.read_bytes())
        helper_bin = scratch / "bin"
        run_command(["dotnet", "build", str(scratch / "Planner.csproj"), "--disable-build-servers",
                     "-o", str(helper_bin), f"-p:GateBin={build_bin}"], repo, env,
                    directory / "planner-build.log", stop, 300)
        helper = ["dotnet", str(helper_bin / "Planner.dll"), str(build_bin)]
        timing = "-"
        if args.timings:
            snapshot = directory / "timings.json"
            snapshot.write_bytes(args.timings.read_bytes())
            timing = str(snapshot)
        plan_path = directory / "plan.json"
        run_command([*helper, "plan", str(repo), timing, *args.select], repo, env, plan_path, stop, 60)
        plan = json.loads(plan_path.read_text())
        if not args.select and any(len(layout["shards"]) != layout["plan"]["count"] for layout in plan["layouts"]):
            raise ValueError("The gate catalog cannot produce all requested lanes for this candidate.")
        test_output = repo / Path(plan["testProject"]).parent / "bin/Debug/net10.0"
        test_digest = build_digest(test_output)
        digest = benchmark_build_digest(test_digest, gate_digest)
        if args.smoke_build_from:
            previous = json.loads(args.smoke_build_from.read_text())
            if not (previous.get("smoke") and previous.get("sha") == sha and previous.get("buildDigest") == digest):
                raise ValueError("Reused smoke build does not match the previous run's SHA and digest.")
        write_json(directory / "run.json", {
            "sha": sha, "buildDigest": digest, "testBuildDigest": test_digest, "gateBuildDigest": gate_digest,
            "baseFilter": plan["baseFilter"],
            "cpus": sorted(args.cpus), "hostBefore": before, "trialsPerLayout": args.trials,
            "effectiveProcessorCount": args.effective_cpus,
            "loadBand": [args.load_min, args.load_max], "trialTimeoutSeconds": args.trial_timeout,
            "hangFlags": HANG_FLAGS, "timingDigest": plan["timingDigest"], "smoke": bool(args.select),
            "maxParallel": args.max_parallel,
        })
        results = []
        baseline = None
        valid_inputs = False
        test_output_unchanged = True
        os.sched_setaffinity(0, args.cpus)
        try:
            for index in range(args.trials):
                for offset in range(len(LAYOUTS)):
                    if stop.signal:
                        break
                    if not args.load_min <= os.getloadavg()[0] <= args.load_max:
                        raise ValueError("Host load left the configured band before the next trial.")
                    layout = plan["layouts"][(index + offset) % len(LAYOUTS)]
                    count = layout["plan"]["count"]
                    result, baseline = run_trial(args, repo, env, helper, plan, layout,
                                                 directory / f"trial-{index + 1:02d}-layout-{count}", stop, baseline)
                    results.append(result)
                    if not stop.signal and build_digest(test_output) != test_digest:
                        test_output_unchanged = False
                        break
                if stop.signal or not test_output_unchanged:
                    break
            if stop.signal:
                return 1
            check_checkout(repo, sha, args.select)
            after = host_sample()
            valid_inputs = (test_output_unchanged and gate_digest == build_digest(build_bin)
                            and cpu_budget(before) == cpu_budget(after)
                            and set(after["affinityCpus"]) == args.cpus)
            write_json(directory / "validation.json", {"inputsUnchanged": valid_inputs, "hostAfter": after})
        finally:
            summary(directory, results, args.trials, valid_inputs)
        return 0 if valid_inputs and len(results) == args.trials * len(LAYOUTS) and all(
            item["eligible"] for item in results) else 1


def main():
    args = arguments()
    stop = Stop()
    for signum in (signal.SIGINT, signal.SIGTERM):
        signal.signal(signum, stop.request)
    try:
        code = run(args, stop)
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        print(f"backend shard benchmark: {error}", file=sys.stderr)
        code = 1
    return 128 + stop.signal if stop.signal else code


if __name__ == "__main__":
    raise SystemExit(main())
