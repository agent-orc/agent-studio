#!/usr/bin/env python3
"""Check repository rules and the public edge. Emit one JSON result per sensor."""

import argparse
from datetime import datetime, timezone
import http.client
import json
import os
import re
import ssl
from urllib.parse import urlsplit


def definitions(platform_id):
    policies = []
    for target, refs, immutable in (
        ("branch", ["refs/heads/develop", "refs/heads/main"], ["deletion", "non_fast_forward"]),
        ("tag", ["refs/tags/release/*", "refs/tags/release/**/*", "refs/tags/v*.*.*"], ["update", "deletion", "non_fast_forward"]),
    ):
        for kind, rules, bypass in (
            ("integrity", immutable, []),
            ("publication", ["creation"] if target == "tag" else ["creation", "update"],
             [{"actor_id": platform_id, "actor_type": "Integration", "bypass_mode": "always"}]),
        ):
            policies.append({
                "name": f"studio-{target}-{kind}",
                "target": target,
                "enforcement": "active",
                "conditions": {"ref_name": {"include": refs, "exclude": []}},
                "bypass_actors": bypass,
                "rules": [{"type": rule} for rule in rules],
            })
    return policies


def rules_drift(expected, actual):
    findings = []
    for policy in expected:
        name = policy["name"]
        matching = [item for item in actual if item["name"] == name]
        if len(matching) != 1:
            findings.append(f"{name}: expected exactly one ruleset")
            continue
        observed = matching[0]
        for field in ("target", "enforcement"):
            if observed.get(field) != policy[field]:
                findings.append(f"{name}: {field} differs")
        conditions = observed.get("conditions", {}).get("ref_name", {})
        for field in ("include", "exclude"):
            if set(conditions.get(field, [])) != set(policy["conditions"]["ref_name"][field]):
                findings.append(f"{name}: ref {field} list differs")
        if "bypass_actors" not in observed:
            findings.append(f"{name}: GitHub did not disclose bypass actors")
        elif observed["bypass_actors"] != policy["bypass_actors"]:
            findings.append(f"{name}: bypass actors differ")
        if {rule["type"] for rule in observed.get("rules", [])} != {rule["type"] for rule in policy["rules"]}:
            findings.append(f"{name}: rules differ")
    return findings


def read_github_rules(api_url, repository, credential, policy_names):
    endpoint = urlsplit(api_url)
    if endpoint.scheme != "https" or not endpoint.hostname or endpoint.username or endpoint.password:
        raise ValueError("the GitHub API must use HTTPS")
    if not re.fullmatch(r"[a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+", repository):
        raise ValueError("the repository must be owner/name")
    headers = {
        "Accept": "application/vnd.github+json",
        "X-GitHub-Api-Version": "2022-11-28",
        "User-Agent": "agent-studio-repository-posture",
    }
    if credential:
        headers["Authorization"] = f"Bearer {credential}"

    def get(path):
        connection = http.client.HTTPSConnection(endpoint.hostname, endpoint.port, timeout=15)
        try:
            connection.request("GET", f"{endpoint.path.rstrip('/')}/repos/{repository}/rulesets{path}", headers=headers)
            response = connection.getresponse()
            if response.status != 200:
                raise ValueError(f"GitHub ruleset API responded with HTTP {response.status}")
            content = response.read(2_000_001)
            if len(content) > 2_000_000:
                raise ValueError("GitHub ruleset API exceeded the response limit")
            return json.loads(content)
        finally:
            connection.close()

    matches = []
    for page in range(1, 21):
        listing = get(f"?includes_parents=false&per_page=100&page={page}")
        for item in listing:
            if item["name"] in policy_names:
                matches.append(get(f"/{int(item['id'])}"))
        if len(listing) < 100:
            return matches
    raise ValueError("GitHub ruleset listing exceeded twenty pages")


def inspect_headers(headers):
    findings = []
    hsts = headers.get("Strict-Transport-Security", "")
    match = re.search(r"(?:^|;)\s*max-age=(\d+)\s*(?:;|$)", hsts, re.IGNORECASE)
    if not match or int(match[1]) < 31_536_000:
        findings.append("Strict-Transport-Security needs max-age of at least one year")
    if headers.get("X-Content-Type-Options", "").lower() != "nosniff":
        findings.append("X-Content-Type-Options needs nosniff")
    if headers.get("Referrer-Policy", "").lower() not in {
        "same-origin", "no-referrer", "strict-origin", "strict-origin-when-cross-origin"
    }:
        findings.append("Referrer-Policy is absent or permissive")
    csp = headers.get("Content-Security-Policy", "")
    directives = {parts[0]: parts[1:] for raw in csp.split(";") if (parts := raw.split())}
    if not directives.get("default-src"):
        findings.append("Content-Security-Policy needs default-src")
    if directives.get("frame-ancestors") not in (["'none'"], ["'self'"]):
        findings.append("Content-Security-Policy needs frame-ancestors 'none' or 'self'")
    permissions = headers.get("Permissions-Policy", "")
    # The shell keeps the microphone for its own pages, for the voice conversation (AGT-5520).
    for name, allowed in (("camera", ""), ("geolocation", ""), ("microphone", "(?:self)?")):
        if not re.search(rf"(?:^|,)\s*{name}=\({allowed}\)\s*(?:,|$)", permissions):
            findings.append(f"Permissions-Policy must disable {name}" + (" for other origins" if allowed else ""))
    return findings


def inspect_url(url):
    endpoint = urlsplit(url)
    if endpoint.scheme != "https" or not endpoint.hostname or endpoint.username or endpoint.password:
        raise ValueError("configure the canonical HTTPS public URL")
    context = ssl.create_default_context()
    context.minimum_version = ssl.TLSVersion.TLSv1_2
    connection = http.client.HTTPSConnection(endpoint.hostname, endpoint.port, context=context, timeout=15)
    try:
        try:
            connection.connect()
        except (OSError, ssl.SSLError):
            return ["site unavailable for header inspection"], ["verified TLS 1.2+ connection failed"]
        expires = ssl.cert_time_to_seconds(connection.sock.getpeercert()["notAfter"])
        days = (datetime.fromtimestamp(expires, timezone.utc) - datetime.now(timezone.utc)).days
        tls = [f"leaf certificate has {days} days remaining, expected at least 21"] if days < 21 else []
        try:
            connection.request("GET", endpoint.path or "/")
            response = connection.getresponse()
            if not 200 <= response.status < 300:
                return [f"canonical public URL responded with HTTP {response.status}"], tls
            return inspect_headers(response.headers), tls
        except (OSError, http.client.HTTPException):
            return ["could not read public response headers"], tls
    finally:
        connection.close()


def report(sensor, findings, unavailable=False):
    return {"sensor": sensor, "status": "unavailable" if unavailable else "fail" if findings else "pass",
            "findings": findings}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("check", choices=["definitions", "repository-rules", "public-url"])
    parser.add_argument("--platform-app-id", type=int, default=os.getenv("PLATFORM_APP_ID"))
    parser.add_argument("--agent-app-id", type=int, default=os.getenv("AGENT_APP_ID"))
    parser.add_argument("--observed", type=argparse.FileType("r"))
    options = parser.parse_args()
    if options.check == "public-url":
        try:
            header_findings, tls_findings = inspect_url(os.getenv("STUDIO_PUBLIC_URL", ""))
            results = [report("response-headers", header_findings), report("tls", tls_findings)]
        except (ValueError, KeyError):
            unavailable = ["configure the canonical HTTPS public URL"]
            results = [report("response-headers", unavailable, True), report("tls", unavailable, True)]
    else:
        platform, agent = options.platform_app_id, options.agent_app_id
        if not platform or platform <= 0 or not agent or agent <= 0 or platform == agent:
            if options.check == "definitions":
                parser.error("provide distinct positive platform and agent App IDs")
            results = [report("repository-rules", ["platform and agent App IDs are missing or equal"], True)]
        else:
            expected = definitions(platform)
            if options.check == "definitions":
                print(json.dumps(expected, indent=2))
                return 0
            try:
                actual = json.load(options.observed) if options.observed else read_github_rules(
                    os.environ.get("GITHUB_API_URL", ""), os.environ.get("GITHUB_REPOSITORY", ""),
                    os.environ.get("REPOSITORY_RULES_READ_TOKEN"), {rule["name"] for rule in expected})
                results = [report("repository-rules", rules_drift(expected, actual))]
            except (ValueError, KeyError, TypeError, OSError, http.client.HTTPException):
                results = [report("repository-rules", ["could not read GitHub ruleset details"], True)]
    print(json.dumps(results, indent=2))
    return int(any(item["status"] != "pass" for item in results))


if __name__ == "__main__":
    raise SystemExit(main())
