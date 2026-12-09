"""Identity and transport evidence shared by the deploy coordinator and builder."""

import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess

from deploy_proof import DeployError, identifier

BUILD_ARTIFACTS = ("engine", "agent_host", "gate_worker")
LOG_LIMIT = 64 * 1024
APT_ERROR = re.compile(r"^(?:(?:#\d+\s+)?[\d.]+\s+)?E: (.*)$", re.MULTILINE)
APT_DOWNLOAD = re.compile(
    r"Failed to fetch https?://\S+\s+"
    r"(?:Connection (?:timed out|reset by peer|failed)|"
    r"Could not connect to \S+|Temporary failure resolving '\S+'|"
    r"(?:502 Bad Gateway|503 Service Unavailable|504 Gateway Timeout))"
    r"(?:\s*\[IP: [^\]\n]+\])?\s*", re.IGNORECASE)
HARD_FAILURE = re.compile(
    r"signature|not signed|certificate|authentication|unauthorized|forbidden|"
    r"hash sum mismatch|checksum|no_pubkey|public key|"
    r"unmet dependencies|unable to (?:locate|correct)|no installation candidate|"
    r"held broken packages|could not resolve dependency|invalid configuration|"
    r"no such file|not found|permission denied|does not have a release file", re.IGNORECASE)


def digest(payload):
    return hashlib.sha256(payload).hexdigest()


def json_digest(value):
    return digest(json.dumps(value, sort_keys=True, separators=(",", ":")).encode())


def transport_evidence(stdout, stderr):
    fingerprint = hashlib.sha256()
    for part in (stdout, b"\n", stderr):
        fingerprint.update(part)
    evidence = {"logSha256": fingerprint.hexdigest(), "classification": "unclassified"}
    if len(stdout) + 1 + len(stderr) <= LOG_LIMIT:
        detail = (stdout + b"\n" + stderr).decode("utf-8", errors="replace")
        apt_errors = APT_ERROR.findall(detail)
        downloads = [APT_DOWNLOAD.fullmatch(error) is not None for error in apt_errors]
        if (any(downloads) and not HARD_FAILURE.search(detail)
                and all(download or error.startswith("Unable to fetch some archives,")
                        for download, error in zip(downloads, apt_errors))):
            evidence["classification"] = "transient-download"
    return evidence


def retry_config(manifest):
    config = manifest.get("artifactRetry")
    if "artifactRetry" not in manifest:
        return None
    if not isinstance(config, dict) or set(config) != {"directory", "workspace", "project", "host", "inputFiles"} \
            or not all(identifier(config[key]) for key in ("workspace", "project", "host")) \
            or not isinstance(config["directory"], str) or not Path(config["directory"]).is_absolute() \
            or not isinstance(config["inputFiles"], list) or not all(
                isinstance(path, str) and Path(path).is_absolute() for path in config["inputFiles"]):
        raise DeployError("artifactRetry needs a private absolute directory, scope, host and inputFiles")
    return config


def request_journal(config, request_id):
    return Path(config["directory"]).resolve() / (digest(request_id.encode()) + ".json")


def build_inputs(manifest, manifest_sha, adapter, manifest_path, name, commit, plan_sha):
    """Fingerprint the exact tree, executable recipe and local build configuration."""
    git = ["git", "--no-replace-objects", "-C", manifest["repository"]]
    try:
        actual = subprocess.check_output(git + ["rev-parse", "--verify", f"{commit}^{{commit}}"],
                                         stderr=subprocess.DEVNULL).decode().strip()
        if actual != commit:
            raise DeployError("build needs the exact commit object")
        version_file = subprocess.check_output(git + ["cat-file", "blob", f"{commit}:VERSION"],
                                               stderr=subprocess.DEVNULL)
    except subprocess.CalledProcessError:
        raise DeployError("build commit or VERSION is unavailable locally") from None
    version = version_file.decode().strip()
    if not identifier(version):
        raise DeployError("build VERSION is invalid")
    # Each invocation uses a fresh snapshot directory. Bind the recipe to the script name and bytes.
    argv = ["python3", adapter.name, "--config", str(manifest_path),
            "build-" + name.replace("_", "-"), commit]
    launcher = "buildctl" if name == "engine" else "dotnet"
    tools = {}
    for tool in ("git", "python3", launcher):
        executable = shutil.which(tool)
        if executable is None:
            raise DeployError(f"build tool is unavailable: {tool}")
        tools[tool] = [executable, digest(Path(executable).read_bytes())]
    recipe = json_digest({"argv": argv, "adapter": digest(Path(adapter).read_bytes()),
                          "contract": digest(Path(__file__).read_bytes()),
                          "proof": digest(adapter.with_name("deploy_proof.py").read_bytes()),
                          "registry": digest(adapter.with_name("remote_host.py").read_bytes()),
                          "tools": tools})
    return {"version": version, "recipe": recipe, "inputs": json_digest({
        "manifest": manifest_sha, "plan": plan_sha, "commit": commit, "version": digest(version_file),
        # Bash may set or remove its last-command marker when launching Python.
        "recipe": recipe, "environment": {key: value for key, value in os.environ.items() if key != "_"},
        "files": {path: digest(Path(path).read_bytes()) for path in retry_config(manifest)["inputFiles"]},
    })}
