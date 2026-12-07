#!/usr/bin/env python3
"""Repository-owned transport and artifact builder for networked deploy."""

import argparse
import base64
import hashlib
import io
import json
import os
from pathlib import Path
import re
import shlex
import shutil
import subprocess
import sys
import tarfile
import tempfile
import time

from artifact_retry import BUILD_ARTIFACTS, build_inputs, digest, transport_evidence
from deploy_proof import DeployError, hex_value


class AdapterError(Exception):
    pass


def run(argv, **kwargs):
    result = subprocess.run(argv, text=True, capture_output=True, **kwargs)
    if result.returncode:
        raise AdapterError(f"{argv[0]} exited {result.returncode}: {result.stderr.strip()}")
    return result.stdout


def sha(path):
    digest = hashlib.sha256()
    with open(path, "rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def exact_source(repo, commit, target):
    git = ["git", "--no-replace-objects", "-C", repo]
    run([*git, "cat-file", "-e", f"{commit}^{{commit}}"])
    source = subprocess.run([*git, "archive", "--format=tar", commit], capture_output=True, check=True).stdout
    with tarfile.open(fileobj=io.BytesIO(source)) as archive:
        archive.extractall(target, filter="data")


class BuildToolFailure(AdapterError):
    def __init__(self, tool, result):
        super().__init__(f"{tool} exited {result.returncode}")
        self.evidence = transport_evidence(result.stdout, result.stderr)


def run_build(argv, source, retry):
    if retry is None:
        return run(argv, cwd=source)
    deadline = retry.get("deadline")
    if deadline is not None and time.time() >= deadline:
        raise AdapterError("artifact retry permission expired before builder started")
    result = subprocess.run(argv, capture_output=True, cwd=source)
    if result.returncode:
        raise BuildToolFailure(argv[0], result)


def build(config, action, commit, retry=None):
    name = action.removeprefix("build-").replace("-", "_")
    if name not in ("api", "web", "engine", "agent_host", "gate_worker"):
        raise AdapterError(f"unknown build: {name}")
    base = Path(config["artifactDirectory"]).expanduser().resolve() / commit
    if retry is not None:
        base = base / retry["stage"]
    base.mkdir(parents=True, exist_ok=True)
    if name in ("agent_host", "gate_worker"):
        existing = base / f"{name}.tar.gz"
        checksum = base / f"{name}.sha256"
        if existing.exists():
            if checksum.is_file():
                recorded = checksum.read_text().strip()
                if re.fullmatch(r"[0-9a-f]{64}", recorded):
                    if recorded != sha(existing):
                        raise AdapterError(f"existing release has no matching checksum: {existing}")
                    return {"commit": commit, "ref": str(existing), "sha256": recorded}
    with tempfile.TemporaryDirectory(prefix="networked-build-") as scratch:
        source = Path(scratch) / "source"
        source.mkdir()
        exact_source(config["repository"], commit, source)
        if name in ("api", "web", "engine"):
            image = config["images"][name]
            dockerfile = {"api": "backend/Dockerfile", "web": "frontend/Dockerfile",
                          "engine": "orchestrator-engine/Dockerfile"}[name]
            metadata = Path(scratch) / "metadata.json"
            tag = retry["stage"] if retry is not None else commit
            argv = ["docker", "buildx", "build", "--push", "--metadata-file", str(metadata),
                    "--build-arg", f"SHA={commit}", "--tag", f"{image}:{tag}"]
            if retry is not None:
                argv += ["--build-arg", f"VERSION={retry['version']}"]
            run_build([*argv, "-f", dockerfile, "."], source, retry)
            digest = json.loads(metadata.read_text())["containerimage.digest"]
            if not re.fullmatch(r"sha256:[0-9a-f]{64}", digest):
                raise AdapterError("buildx did not report an immutable image digest")
            return {"commit": commit, "ref": f"{image}@{digest}", "sha256": digest[7:]}
        project = "runner/AgentRunner.csproj" if name == "agent_host" else "backend/OrchestratorApi.csproj"
        output = Path(scratch) / "publish"
        publish = ["dotnet", "publish", project, "-c", "Release", "-o", str(output),
                   f"-p:SourceRevisionId={commit}"]
        if name == "gate_worker":
            publish.append("/p:UseAppHost=false")
        run_build(publish, source, retry)
        if name == "agent_host":
            shutil.copytree(source / "deploy/agent-host", output / "deploy/agent-host")
            (output / "scripts").mkdir(exist_ok=True)
            shutil.copy2(source / "scripts/upgrade-agent-runner-deploy.sh",
                         output / "scripts/upgrade-agent-runner-deploy.sh")
        destination = base / f"{name}.tar.gz"
        checksum_path = base / f"{name}.sha256"
        descriptor, temporary = tempfile.mkstemp(prefix=f".{name}-", suffix=".tar.gz", dir=base)
        os.close(descriptor)
        checksum_temporary = None
        try:
            with tarfile.open(temporary, "w:gz") as archive:
                for path in sorted(output.rglob("*")):
                    archive.add(path, path.relative_to(output))
            checksum = sha(temporary)
            os.replace(temporary, destination)
            # The checksum is the completion marker. A crash before it is written
            # leaves an archive that the next build can replace from the commit.
            descriptor, checksum_temporary = tempfile.mkstemp(prefix=f".{name}-", suffix=".sha256", dir=base)
            with os.fdopen(descriptor, "w") as stream:
                stream.write(checksum + "\n")
            os.replace(checksum_temporary, checksum_path)
            return {"commit": commit, "ref": str(destination), "sha256": checksum}
        finally:
            Path(temporary).unlink(missing_ok=True)
            if checksum_temporary is not None:
                Path(checksum_temporary).unlink(missing_ok=True)


REMOTE_CAPABILITY = "python-tar-data-filter-v1"
REMOTE_BOOTSTRAP = """
import base64
import hashlib
import json
import os
import sys
import tarfile

capability = "python-tar-data-filter-v1"
if not hasattr(tarfile, "data_filter"):
    sys.exit(f"remote host lacks {capability}")
source = base64.b64decode(sys.argv[1], validate=True)
digest = hashlib.sha256(source).hexdigest()
if digest != sys.argv[2]:
    sys.exit("remote helper digest mismatch")
scope = {"__name__": "networked_remote_host"}
exec(compile(source, "remote_host.py", "exec"), scope)
result = scope["main"](json.load(sys.stdin))
result["remoteHelper"] = {"sha256": digest, "capability": capability,
                          "executable": os.path.realpath(sys.executable), "version": sys.version}
print(json.dumps(result, separators=(",", ":")))
"""


def remote(config, host, action, fields):
    target = host["target"]
    if target.startswith("-") or any(c.isspace() for c in target):
        raise AdapterError("invalid SSH target")
    root = Path(__file__).resolve().parent
    script = (root / "remote_host.py").read_bytes()
    digest = hashlib.sha256(script).hexdigest()
    binding = root / "remote_host.sha256"
    if binding.exists() and binding.read_text(encoding="ascii") != digest:
        raise AdapterError("remote helper digest differs from the deployment binding")
    request = {"action": action, "host": host, "settings": config, "fields": fields}
    command = ["ssh", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes", "--", target,
               shlex.join(["python3", "-c", REMOTE_BOOTSTRAP, base64.b64encode(script).decode("ascii"), digest])]
    result = subprocess.run(command, input=json.dumps(request), text=True, capture_output=True)
    if result.returncode:
        raise AdapterError(f"remote {action} failed on {host['id']}: {result.stderr.strip()}")
    try:
        response = json.loads(result.stdout)
    except json.JSONDecodeError as error:
        raise AdapterError(f"remote {action} returned invalid JSON on {host['id']}") from error
    proof = response.get("remoteHelper") if isinstance(response, dict) else None
    if not isinstance(proof, dict) or proof.get("sha256") != digest or proof.get("capability") != REMOTE_CAPABILITY \
            or not proof.get("executable") or not proof.get("version"):
        raise AdapterError(f"remote {action} returned no matching helper evidence on {host['id']}")
    return response


def copy_release(host, path, digest, destination):
    if sha(path) != digest:
        raise AdapterError("release archive digest changed")
    target = host["target"]
    if target.startswith("-") or any(c.isspace() for c in target):
        raise AdapterError("invalid SSH target")
    # Transfer to a unique, untrusted staging path; remote code checks the hash before use.
    run(["scp", "-q", "--", path, f"{target}:{destination}"])


def work_state(response):
    """Batch facts for the deploy quiet point, from the operator triage view."""
    projects = response.get("projects")
    if not isinstance(projects, list):
        raise AdapterError("triage response has no projects")
    result = {"checkedAtUtc": response.get("generatedAtUtc"),
              "formedBatches": [], "runningGates": [], "flights": [], "pendingPushes": []}
    for project in projects:
        for flight in project.get("flights", []):
            name = f"{project['project']}/{flight['batchId']}"
            result["formedBatches"].append(name)
            runs = (flight.get("state") or {}).get("runs") or []
            started = [item.get("startedAtUtc") for item in runs
                       if isinstance(item, dict) and item.get("startedAtUtc") and not item.get("finishedAtUtc")]
            result["flights"].append({"id": name, "phase": flight.get("phase"),
                                      "startedAtUtc": started[-1] if started else None})
        # A flight covers active gate work; the preflight also checks pending pushes.
        result["runningGates"].extend(f"{project['project']}/{member['taskKey']}"
                                      for member in project.get("members", [])
                                      if member.get("status") == "in-batch")
        result["pendingPushes"].extend({"jobId": f"{project['project']}/{push.get('jobId')}",
                                        "sinceUtc": push.get("sinceUtc")}
                                       for push in project.get("pendingPushes", []))
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--config", required=True)
    parser.add_argument("action")
    parser.add_argument("args", nargs="*")
    args = parser.parse_args()
    try:
        payload = Path(args.config).read_bytes()
        config = json.loads(payload)
        if args.action.startswith("build-"):
            if len(args.args) not in (1, 2) or not hex_value(args.args[0], 40):
                raise AdapterError("build needs a full commit SHA")
            commit = args.args[0]
            retry = None
            if len(args.args) == 2:
                retry = json.loads(args.args[1])
                name = args.action.removeprefix("build-").replace("-", "_")
                if (name not in BUILD_ARTIFACTS or not hex_value(retry["plan"], 64)
                        or not re.fullmatch(r"op-build-[a-f0-9]{64}", retry["stage"])):
                    raise AdapterError("invalid staged build request")
                actual = build_inputs(config, digest(payload), Path(__file__).resolve(), args.config,
                                      name, commit, retry["plan"])
                if any(retry.get(key) != value for key, value in actual.items()):
                    raise AdapterError("verified build inputs changed")
            try:
                result = build(config, args.action, commit, retry)
            except BuildToolFailure as error:
                print(json.dumps({"error": str(error), "buildFailure": error.evidence}))
                return 1
        elif args.action == "work-state":
            response = json.loads(run(["studio-op", "triage", "--json"]))
            result = work_state(response)
        elif args.action in ("host-drain", "host-status", "host-resume"):
            # AGT-3647: the deploy drain of one runner identity the manifest names.
            if len(args.args) != 2:
                raise AdapterError(f"{args.action} needs host id and client id")
            host = next((h for h in config["hosts"] if h["id"] == args.args[0]), None)
            if host is None or args.args[1] not in host.get("drainClients", []):
                raise AdapterError("client id is not a drain client of that host")
            response = json.loads(run(["studio-op", "host", args.action.removeprefix("host-"),
                                       args.args[1], "--json"]))
            if response.get("ok") is not True:
                raise AdapterError(f"studio-op host {args.action} refused {args.args[1]}")
            result = response
        else:
            if not args.args:
                raise AdapterError("host action needs host id")
            host = next((h for h in config["hosts"] if h["id"] == args.args[0]), None)
            if host is None:
                raise AdapterError("unknown host id")
            fields = args.args[1:]
            action = args.action.replace("-", "_")
            if action in ("gate_publish", "coding_install", "review_copy"):
                if len(fields) < 2:
                    raise AdapterError("release transfer needs path and digest")
                filename = f"/tmp/networked-{fields[1]}.tar.gz"
                copy_release(host, fields[0], fields[1], filename)
                fields = [filename, *fields]
            elif action == "runtime_catalog":
                # AGT-4758: the Studio host converts both release archives into catalog archives.
                if len(fields) != 5:
                    raise AdapterError("runtime catalog needs its spec and both release archives")
                spec, runner, runner_sha, gate, gate_sha = fields
                staged = []
                for path, archive_digest in ((runner, runner_sha), (gate, gate_sha)):
                    if not hex_value(archive_digest, 64):
                        raise AdapterError("runtime catalog needs pinned release archives")
                    filename = f"/tmp/networked-{archive_digest}.tar.gz"
                    copy_release(host, path, archive_digest, filename)
                    staged += [filename, archive_digest]
                fields = [spec, *staged]
            elif action == "gate_verify":
                if len(fields) != 2:
                    raise AdapterError("gate verify needs release digest and commit")
                fields = [f"/tmp/networked-{fields[0]}.tar.gz", fields[0], fields[1]]
            if action == "worker_roll":
                payload, archive = fields
                rollout = json.loads(payload)
                result = remote(config, host, action, [payload])
                if result.get("phase") == "needs-artifact":
                    owner, archive_digest = rollout["owner"], rollout["agentHostSha256"]
                    if not hex_value(owner, 32) or not hex_value(archive_digest, 64):
                        raise AdapterError("invalid worker rollout archive staging identity")
                    copy_release(host, archive, archive_digest, f"/tmp/networked-{owner}-{archive_digest}.tar.gz")
                    result = remote(config, host, action, [payload])
            else:
                result = remote(config, host, action, fields)
        print(json.dumps(result, separators=(",", ":")))
    except (AdapterError, DeployError, OSError, ValueError, KeyError, IndexError, TypeError, subprocess.CalledProcessError) as error:
        print(f"host-adapter: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
