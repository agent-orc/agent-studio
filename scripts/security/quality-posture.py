#!/usr/bin/env python3
"""Build a SARIF release report and submit it through Quality Studio's SARIF sensor."""

import argparse
import fcntl
import http.client
import json
import os
from pathlib import Path
import re
import subprocess
from tempfile import NamedTemporaryFile
from urllib.parse import quote, urlsplit


PRODUCER = "Agent Studio security posture"
REPORT = "security-posture.sarif"
FILES = (
    "repository-pins", "repository-rules", "public-url",
    "local-monolith", "networked-monolith", "networked-proxy",
)


def subject(posture):
    return f"{posture['commit']}:{posture['runId']}:{posture['runAttempt']}"


def build_report(folder, identity):
    results = []
    for name in FILES:
        try:
            result = json.loads((folder / f"{name}.json").read_text())
        except (OSError, ValueError):
            result = {"sensor": name, "status": "unavailable", "findings": ["check did not produce evidence"]}
        results.extend(result if isinstance(result, list) else [result])
    posture = {"schemaVersion": 1, **identity,
               "sensors": [{key: value for key, value in check.items() if key != "routes"} for check in results]}
    sarif_results = []
    for check in results:
        sensor = check["sensor"]
        target = {
            "repository-rules": "scripts/security/repository-posture.py",
            "repository-pins": "scripts/security/check-pins.mjs",
            "route-permission-inventory": "backend.Tests/Features/Security/Iam/RoutePermissionInventoryTests.cs",
        }.get(sensor, ".github/workflows/security-posture.yml")
        label = " ".join(check[key] for key in ("profile", "topology") if key in check)
        for finding in check["findings"] or ["check completed"]:
            sarif_results.append({
                "ruleId": sensor,
                "level": {"pass": "note", "fail": "error", "unavailable": "warning"}[check["status"]],
                "message": {"text": f"{label + ' ' if label else ''}{check['status']}: {finding}"},
                "locations": [{"physicalLocation": {"artifactLocation": {"uri": target}}}],
            })
    sarif = {"version": "2.1.0", "runs": [{
        "tool": {"driver": {"name": PRODUCER, "version": subject(posture)}},
        "invocations": [{"executionSuccessful": True}],
        "results": sarif_results,
    }]}
    (folder / "posture.json").write_text(json.dumps(posture, indent=2) + "\n")
    (folder / REPORT).write_text(json.dumps(sarif, indent=2) + "\n")
    return posture


def trigger_scan(url, repository_id, client_id, token):
    endpoint = urlsplit(url)
    if endpoint.scheme != "https" or not endpoint.hostname or endpoint.username or endpoint.password:
        raise ValueError("Quality Studio requires a trusted HTTPS origin")
    route = f"{endpoint.path.rstrip('/')}/api/repos/{quote(repository_id, safe='')}/sensors/sarif/scan"
    connection = http.client.HTTPSConnection(endpoint.hostname, endpoint.port, timeout=90)
    try:
        connection.request("POST", route, headers={
            "X-Client-Id": client_id,
            "Authorization": f"Bearer {token}",
        })
        result = connection.getresponse()
        if result.status != 200:
            raise ValueError(f"Quality Studio SARIF scan returned HTTP {result.status}")
        body = result.read(8_000_001)
        if len(body) > 8_000_000:
            raise ValueError("Quality Studio SARIF result exceeded the response limit")
        return json.loads(body)
    finally:
        connection.close()


def publish(folder, checkout, identity, scan):
    posture = json.loads((folder / "posture.json").read_text())
    if any(posture[key] != identity[key] for key in ("commit", "ref", "runId")) or not (
        1 <= int(posture["runAttempt"]) <= int(identity["runAttempt"])
    ):
        raise ValueError("posture artifact does not belong to this release run")
    content = (folder / REPORT).read_bytes()
    if len(content) > 1_000_000:
        raise ValueError("SARIF report exceeded the publication limit")
    report = json.loads(content)
    if report["runs"][0]["tool"]["driver"]["version"] != subject(posture):
        raise ValueError("SARIF report does not match the posture artifact")
    with (checkout / ".git" / "security-posture.lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        synchronize_checkout(checkout, identity["commit"])
        directory = (checkout / ".quality" / "security").resolve()
        if not directory.is_relative_to(checkout.resolve()):
            raise ValueError("the report directory must be inside the registered checkout")
        directory.mkdir(parents=True, exist_ok=True)
        with NamedTemporaryFile(dir=directory, delete=False) as handle:
            pending = Path(handle.name)
            try:
                handle.write(content)
                handle.flush()
                os.fchmod(handle.fileno(), 0o644)
                pending.replace(directory / REPORT)
            finally:
                pending.unlink(missing_ok=True)
        result = scan()
        provenance = result.get("provenance", {}).get("toolVersions", {})
        if result.get("available") is not True or provenance.get(PRODUCER) != subject(posture):
            raise ValueError("Quality Studio did not confirm the requested SARIF report")


def synchronize_checkout(checkout, commit):
    environment = {key: value for key, value in os.environ.items()
                   if not key.startswith(("GIT_", "QUALITY_STUDIO_"))}
    environment.update(GIT_TERMINAL_PROMPT="0", GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL="/dev/null")

    def git(*args):
        return subprocess.check_output([
            "git", "-C", str(checkout), "-c", "core.hooksPath=/dev/null", "-c", "core.fsmonitor=false",
            "-c", "credential.helper=", "-c", "http.followRedirects=false", *args,
        ], env=environment, stderr=subprocess.PIPE, text=True, timeout=60).strip()

    if git("status", "--porcelain", "--untracked-files=no"):
        raise ValueError("the registered Quality Studio checkout has local edits")
    if git("rev-parse", "HEAD") != commit:
        git("fetch", "--no-tags", "--no-recurse-submodules", "origin", commit)
        git("checkout", "--detach", commit)
    if git("rev-parse", "HEAD") != commit:
        raise ValueError("the registered Quality Studio checkout did not reach the release commit")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("operation", choices=["build", "publish"])
    parser.add_argument("artifact", type=Path)
    options = parser.parse_args()
    identity = {"commit": os.environ["GITHUB_SHA"], "ref": os.environ["GITHUB_REF"],
                "runId": os.environ["GITHUB_RUN_ID"], "runAttempt": os.environ["GITHUB_RUN_ATTEMPT"]}
    if not re.fullmatch(r"[a-f0-9]{40}", identity["commit"]):
        parser.error("GITHUB_SHA must be a full commit SHA")
    if options.operation == "build":
        options.artifact.mkdir(parents=True, exist_ok=True)
        posture = build_report(options.artifact, identity)
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a") as summary:
            summary.write("## Security posture\n\n")
            for result in posture["sensors"]:
                summary.write(f"- {result['sensor']}: **{result['status']}**\n")
                for finding in result["findings"]:
                    summary.write(f"  - {finding}\n")
        return int(any(check["status"] != "pass" for check in posture["sensors"]))
    checkout = Path(os.environ["QUALITY_STUDIO_POSTURE_CHECKOUT"])
    if not checkout.is_absolute():
        parser.error("QUALITY_STUDIO_POSTURE_CHECKOUT must be an absolute path")
    url = os.environ["QUALITY_STUDIO_POSTURE_URL"]
    repo_id = os.environ["QUALITY_STUDIO_POSTURE_REPOSITORY_ID"]
    client = os.environ["QUALITY_STUDIO_POSTURE_CLIENT_ID"]
    token = os.environ["QUALITY_STUDIO_POSTURE_TOKEN"]
    if not all((repo_id, client, token)):
        parser.error("configure the registered Quality Studio repository and its service credential")
    try:
        publish(options.artifact, checkout, identity, lambda: trigger_scan(url, repo_id, client, token))
    except (ValueError, KeyError) as error:
        parser.exit(1, f"{error}\n")
    except (OSError, http.client.HTTPException, subprocess.SubprocessError):
        parser.exit(1, "Could not publish the posture report or reach Quality Studio.\n")
    print(f"Quality Studio confirmed security posture for {identity['commit']}.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
