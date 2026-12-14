"""AGT-5032 fixture: a Studio host's runtime compatibility catalog and the readers Studio observes.

The catalog is written by the real remote_host.runtime_catalog with a fake docker.
Studio's reader cohort and publication's resolution are modelled independently of
the writer, after RuntimeAssetPublication.Matches and its archive digest check.
"""

import hashlib
import io
import json
from pathlib import Path
import re
import subprocess
import sys
import tarfile
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import deploy
import remote_host as remote

API_REPOSITORY = "registry.example/api"


def release_tar(path, files, prefix=""):
    target = {"fileobj": path} if isinstance(path, io.BytesIO) else {"name": path}
    with tarfile.open(mode="w:gz" if str(path).endswith(".gz") else "w", **target) as archive:
        for name, data in files.items():
            info = tarfile.TarInfo(prefix + name)
            info.size = len(data)
            info.mode = 0o755 if name.endswith("agent-host") else 0o644
            archive.addfile(info, io.BytesIO(data))
    return path


def sha256(path):
    return hashlib.sha256(Path(path).read_bytes()).hexdigest()


class Release:
    """One deployed commit: its pinned API image and agent-host and gate-worker archives."""

    def __init__(self, root, number):
        self.number = number
        self.commit = format(number, "x") * 40 if number < 16 else hashlib.sha1(str(number).encode()).hexdigest()
        self.api_digest = hashlib.sha256(f"api-{number}".encode()).hexdigest()
        self.api_image = f"{API_REPOSITORY}@sha256:{self.api_digest}"
        self.tag = f"v{number}"
        self.integrity = f"sha256-studio-{number}"
        folder = Path(root) / "releases" / str(number)
        folder.mkdir(parents=True)
        self.agent_host = release_tar(folder / "agent_host.tar.gz", {
            "agent-host.dll": f"agent {self.commit}".encode(), "agent-host.deps.json": b"{}"})
        self.gate_worker = release_tar(folder / "gate_worker.tar.gz", {
            "OrchestratorApi.dll": f"gate {self.commit}".encode()})
        self.studio_files = {
            "OrchestratorApi.dll": f"studio {self.commit}".encode(),
            "build-manifest.json": json.dumps({"schemaVersion": 1, "tag": self.tag, "commit": self.commit,
                                               "dirty": False, "integrity": self.integrity}).encode()}

    def artifacts(self):
        return {"api": {"ref": self.api_image, "sha256": self.api_digest, "commit": self.commit},
                "web": {"ref": f"registry.example/web@sha256:{self.api_digest}", "sha256": self.api_digest,
                        "commit": self.commit},
                "engine": {"ref": f"registry.example/engine@sha256:{self.api_digest}", "sha256": self.api_digest,
                           "commit": self.commit},
                "agent_host": {"ref": str(self.agent_host), "sha256": sha256(self.agent_host), "commit": self.commit},
                "gate_worker": {"ref": str(self.gate_worker), "sha256": sha256(self.gate_worker),
                                "commit": self.commit}}

    def studio(self, instance="studio"):
        return reader("studio", instance, self.tag, self.commit, self.integrity, "build")

    def snapshot(self):
        return {"commit": self.commit, "apiDigest": self.api_digest, "apiImage": self.api_image}


def reader(role, instance, release, revision, integrity=None, source="runner-snapshot"):
    return {"role": role, "instance": instance, "release": release, "revision": revision,
            "integrity": integrity, "source": source}


class CatalogHost:
    """The Studio host's STUDIO_DATA_DIR with its catalog directory."""

    def __init__(self, root, installation="fixture-installation"):
        self.root = Path(root)
        (self.root / "data").mkdir(parents=True, exist_ok=True)
        self.env = self.root / "server.env"
        self.env.write_text(f"STUDIO_DATA_DIR={self.root / 'data'}\n")
        self.catalog = self.root / "data" / remote.CATALOG_DIRECTORY
        self.host = {"id": "server", "role": "server", "target": "server", "envFile": str(self.env)}
        self.installation = installation
        self.releases = {}

    def register(self, release):
        self.releases[release.api_image] = release
        return release

    def records(self):
        path = self.catalog / "catalog.json"
        return json.loads(path.read_text()) if path.exists() else []

    def generations(self):
        path = self.catalog / "deploy-generations.json"
        return json.loads(path.read_text()) if path.exists() else []

    def write(self, spec, release, fail_cp=False):
        """Runs the remote runtime_catalog action as the adapter would after staging both archives."""
        def docker(argv, cwd=None, timeout=None):
            if argv[:2] == ["docker", "create"]:
                return "studio-" + argv[-1].rsplit(":", 1)[1][:12]
            if argv[:2] == ["docker", "rm"]:
                return ""
            assert argv[:4] == ["docker", "image", "inspect", "--format"], argv
            return self.releases[argv[-1]].commit

        def copy(argv, stdout, stderr, timeout):
            if fail_cp:
                return subprocess.CompletedProcess(argv, 1, None, b"copy failed")
            image = next(item for item in self.releases.values()
                         if argv[2] == f"studio-{item.api_digest[:12]}:/app")
            buffer = io.BytesIO()
            release_tar(buffer, image.studio_files, "app/")
            stdout.write(buffer.getvalue())
            return subprocess.CompletedProcess(argv, 0, None, b"")

        fields = [json.dumps(spec), str(release.agent_host), sha256(release.agent_host),
                  str(release.gate_worker), sha256(release.gate_worker)]
        with patch.object(remote, "run", side_effect=docker), \
                patch.object(remote.subprocess, "run", side_effect=copy):
            return remote.main({"action": "runtime_catalog", "host": self.host,
                                "settings": {"images": {"api": API_REPOSITORY}}, "fields": fields})


def publication_matches(records, item):
    """RuntimeAssetPublication.Matches, kept apart from the writer's own copy."""
    revision = item.get("revision") or ""
    return [record for record in records if record.get("role") == item["role"]
            and record.get("release") == item["release"]
            and re.fullmatch(r"[0-9a-fA-F]{40,64}", record.get("revision") or "")
            and record["revision"].lower().startswith(revision.lower())
            and (item.get("integrity") is None or record.get("integrity") == item["integrity"])]


def publication_holds(host, readers):
    """Why publication would hold for these readers: an unknown identity, no single row, or altered bytes."""
    records = host.records()
    reasons = []
    for item in readers:
        if not item.get("release") or not re.fullmatch(r"[0-9a-fA-F]{7,64}", item.get("revision") or ""):
            reasons.append(f"unknown {item['role']} {item['instance']}")
            continue
        matches = publication_matches(records, item)
        if len(matches) != 1:
            reasons.append(f"no single artifact for {item['role']} {item['release']}")
            continue
        archive = host.catalog / matches[0]["archive"]
        if not archive.is_file() or sha256(archive) != matches[0]["sha256"]:
            reasons.append(f"archive of {item['role']} {item['release']} does not resolve")
    return reasons


def cohort_response(host, readers):
    """GET /api/operator/runtime-compatibility/readers: rows with resolved from catalog rows only."""
    records = host.records()
    return {"ok": True, "command": "get", "answer": {"catalogReadable": True, "readers": [
        {**item, "resolved": bool(item.get("release"))
         and re.fullmatch(r"[0-9a-fA-F]{7,64}", item.get("revision") or "") is not None
         and len(publication_matches(records, item)) == 1} for item in readers]}}


def deploy_spec(host, release, previous, readers, cohort):
    """The spec deploy.py sends for a standard deploy of `release` after `previous`."""
    state = {"id": hashlib.md5(f"deploy-{release.number}".encode()).hexdigest(), "commit": release.commit,
             "artifacts": release.artifacts(),
             "previous": {"server": {"value": previous.snapshot() if previous else {"commit": "0" * 40,
                                                                                   "apiDigest": "0" * 64}}}}
    manifest = {"targetEnvironment": host.installation, "hosts": [{"id": "server", "role": "server"}]}
    return deploy.runtime_catalog_spec(manifest, state, None if cohort is None else
                                       deploy.runtime_cohort(cohort_response(host, cohort)), readers)
