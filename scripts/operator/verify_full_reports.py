"""Read the full gate's retained VSTest and Vitest reports."""

from collections import Counter, defaultdict
from datetime import datetime
from hashlib import sha256
import json
import re
import xml.etree.ElementTree as ET


MAX_REPORT_BYTES = 64 * 1024 * 1024
XUNIT_FAILURE = re.compile(r"\[xUnit\.net [^\]]+\]\s+(.+?)\s+\[FAIL\]")
DURATION = re.compile(r"(?:(\d+)\.)?(\d\d):(\d\d):(\d\d(?:\.\d+)?)")


def report_bytes(path):
    with path.open("rb") as stream:
        content = stream.read(MAX_REPORT_BYTES + 1)
    if len(content) > MAX_REPORT_BYTES:
        raise ValueError("Report exceeds 64 MiB.")
    return content


def case_seconds(value):
    match = DURATION.fullmatch(value or "")
    if match is None:
        raise ValueError("Invalid VSTest case duration.")
    days, hours, minutes, seconds = match.groups()
    return int(days or 0) * 86400 + int(hours) * 3600 + int(minutes) * 60 + float(seconds)


def unexpected_run_error(info, failed_cases):
    if info.get("outcome") != "Error":
        return False
    match = XUNIT_FAILURE.fullmatch("".join(info.itertext()).strip())
    return match is None or match[1] not in failed_cases


def trx_report(path, *, recorded_at, host, host_load, exit_code, allow_skipped_only=False):
    try:
        content = report_bytes(path)
        # VSTest writes UTF-8. Disallow entity expansion and keep the same size bound as review.
        if b"\0" in content or re.search(rb"<!\s*(?:DOCTYPE|ENTITY)\b", content, re.IGNORECASE):
            raise ValueError("Unsupported VSTest report encoding or DTD.")
        root = ET.fromstring(content)
        ns = root.tag.removesuffix("TestRun")
        if not root.tag.endswith("TestRun") or ns and not ns.endswith("}"):
            raise ValueError("Expected a VSTest TestRun.")
        methods = {
            unit.get("id"): unit.find(f"{ns}TestMethod")
            for unit in root.findall(f"{ns}TestDefinitions/{ns}UnitTest")
            if unit.find(f"{ns}TestMethod") is not None
        }
        cases = []
        sums = defaultdict(float)
        for item in root.iter(f"{ns}UnitTestResult"):
            test_id = item.get("testId")
            method = methods[test_id].attrib if test_id in methods else {}
            class_name = method.get("className") or "unknown"
            seconds = case_seconds(item.get("duration"))
            sums[class_name] += seconds
            cases.append({
                "testId": test_id, "executionId": item.get("executionId"),
                "class": class_name, "method": method.get("name"), "name": item.get("testName"), "seconds": seconds,
                "outcome": item.get("outcome"), "startedAt": item.get("startTime"),
                "finishedAt": item.get("endTime"),
            })
        counts = Counter(case["outcome"] for case in cases)
        summary = root.find(f"{ns}ResultSummary")
        counters = summary.find(f"{ns}Counters") if summary is not None else None
        times = root.find(f"{ns}Times")
        started = times.get("start") if times is not None else None
        finished = times.get("finish") if times is not None else None
        wall = None
        if started and finished:
            wall = round((datetime.fromisoformat(finished) - datetime.fromisoformat(started)).total_seconds(), 3)
        total = {
            "tests": len(cases), "sumSeconds": round(sum(sums.values()), 3), "wallSeconds": wall,
            "passed": counts["Passed"], "failed": counts["Failed"], "skipped": counts["NotExecuted"],
        }
        # The review timing artifact's source, total, perClassSeconds and slowest50
        # keep their existing meanings. The full receipt also retains case identifiers.
        slowest = sorted(cases, key=lambda case: -case["seconds"])[:50]
        timing = {
            "schemaVersion": 1, "recordedAtUtc": recorded_at,
            "host": host, "hostLoad1AtCapture": host_load,
            "concurrentSuitesAtCapture": None, "retries": 0, "source": path.name,
            "trxSha256": sha256(content).hexdigest(), "startedAt": started, "finishedAt": finished,
            "total": total, "perClassSeconds": {name: round(value, 3) for name, value in sorted(sums.items())},
            "slowest50": [{key: case[key] for key in ("class", "name", "seconds", "outcome")}
                          for case in slowest],
            "cases": cases,
        }
        reported = counters.attrib if counters is not None else {}
        outcome = summary.get("outcome") if summary is not None else None
        failed_cases = {case["name"] for case in cases if case["outcome"] == "Failed"}
        complete = (
            cases and wall is not None and wall >= 0 and set(counts) <= {"Passed", "Failed", "NotExecuted"}
            and all(case["testId"] and case["executionId"] and case["name"] and case["class"] != "unknown"
                    for case in cases)
            and len({case["executionId"] for case in cases}) == len(cases)
            and outcome in {"Completed", "Failed" if failed_cases else "Passed"}
            and int(reported.get("total", -1)) == len(cases)
            and int(reported.get("passed", -1)) == counts["Passed"]
            and int(reported.get("failed", -1)) == counts["Failed"]
            and all(int(reported.get(key, 0)) == 0 for key in
                    ("aborted", "error", "timeout", "passedButRunAborted", "notRunnable", "disconnected",
                     "pending", "inProgress"))
            and not any(unexpected_run_error(info, failed_cases)
                        for info in summary.findall(f"{ns}RunInfos/{ns}RunInfo"))
            and (allow_skipped_only or counts["Passed"] + counts["Failed"] > 0)
            and exit_code == (1 if counts["Failed"] else 0)
        )
        return timing, None if complete else "VSTest report does not account for a completed test selection."
    except (OSError, ET.ParseError, TypeError, ValueError) as error:
        return None, f"VSTest report unavailable or invalid ({error})."


def frontend_report(path, step, code):
    try:
        report = json.loads(report_bytes(path))
        started = report.get("startTime")
        if type(started) is not int or not (
            round(datetime.fromisoformat(step["startedAtUtc"]).timestamp() * 1000)
            <= started
            <= round(datetime.fromisoformat(step["finishedAtUtc"]).timestamp() * 1000)
        ):
            return "Vitest report was not started during this verification step.", False
        total = {name: report.get(key) for name, key in (
            ("tests", "numTotalTests"), ("passed", "numPassedTests"), ("failed", "numFailedTests"),
            ("pending", "numPendingTests"), ("todo", "numTodoTests"),
        )}
        files = report.get("testResults")
        if not isinstance(files, list) or not all(type(count) is int and count >= 0 for count in total.values()):
            return "Vitest report has invalid counts.", False
        step["total"] = total
        step["testFiles"] = len(files)
        cases = Counter(case.get("status") for file in files for case in file["assertionResults"])
        reconciled = (
            files and sum(cases.values()) == total["tests"]
            and cases["passed"] == total["passed"] and cases["failed"] == total["failed"]
            and cases["pending"] == 0
            and cases["skipped"] == total["pending"] and cases["todo"] == total["todo"]
            and total["passed"] + total["failed"] > 0
            and all(file.get("status") in {"passed", "failed"} and not file.get("message") for file in files)
            and all(file["status"] != "failed" or any(case.get("status") == "failed"
                                                      for case in file["assertionResults"]) for file in files)
            and report.get("success") is (total["failed"] == 0)
            and code == (1 if total["failed"] else 0)
            and step["bundleSeconds"] is not None and step["runnerSeconds"] is not None
        )
        return (None if reconciled else "Vitest report or phase timings do not account for a completed test selection.",
                total["failed"] > 0)
    except (OSError, AttributeError, KeyError, TypeError, ValueError) as error:
        return f"Vitest report unavailable or invalid ({error}).", False
