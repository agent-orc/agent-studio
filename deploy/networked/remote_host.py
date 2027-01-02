#!/usr/bin/env python3
"""Remote half of host_adapter.py. Sent over SSH, never installed on a host."""

from contextlib import contextmanager
import datetime as dt
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import time
import uuid
import zipfile


CODEX_CLI_VERSION = "0.177.4"
CLAUDE_CLI_VERSION = "2.1.354"
SERVER_OWNER = "STUDIO_NETWORKED_SWITCH_OWNER"
IMAGE_REVISION = '{{index .Config.Labels "org.opencontainers.image.revision"}}'
REVIEW_PLAN_LABEL = '{{index .Config.Labels "org.agent-studio.review-plan"}}'


def fail(message):
    raise RuntimeError(message)


class ArtifactDeliveryError(RuntimeError):
    pass


REGISTRY_HOST = r"[a-z0-9][a-z0-9.-]*(?::[0-9]+)?"
REPOSITORY_PATH = r"[a-z0-9]+(?:[._-]+[a-z0-9]+)*(?:/[a-z0-9]+(?:[._-]+[a-z0-9]+)*)*"
LEGACY_GHCR_REPOSITORIES = {"api": "ghcr.io/agent-orc/agent-studio-api",
                            "web": "ghcr.io/agent-orc/agent-studio-web",
                            "engine": "ghcr.io/agent-orc/agent-studio-orchestrator-engine",
                            "operations-server": "ghcr.io/agent-orc/agent-operations-server",
                            "operations-agent": "ghcr.io/agent-orc/agent-operations-agent"}
OPERATIONS_SERVICES = ("operations-server", "operations-agent")


def operations_settings(refs):
    changes = {}
    for service in OPERATIONS_SERVICES:
        prefix = "STUDIO_" + service.upper().replace("-", "_")
        repository, digest = refs[service].rsplit("@sha256:", 1)
        changes[prefix + "_IMAGE_REPOSITORY"] = repository
        changes[prefix + "_DIGEST"] = digest
    return changes



def registry_repository(config, repository):
    registry = config.get("artifactRegistry")
    if not isinstance(registry, str) or not re.fullmatch(REGISTRY_HOST, registry) \
            or not ("." in registry or ":" in registry) \
            or registry.split(":")[0].rstrip(".") in ("ghcr.io", "docker.io", "registry-1.docker.io"):
        fail("configure artifactRegistry with the identity-authenticated internal OCI registry host")
    if not isinstance(repository, str) or not re.fullmatch(re.escape(registry) + "/" + REPOSITORY_PATH, repository):
        fail("image repository must be under the configured internal artifactRegistry")
    return repository


def pinned_in(repository, image):
    return isinstance(image, str) and re.fullmatch(re.escape(repository) + r"@sha256:[0-9a-f]{64}", image) is not None


def mirror_ref(repository, image, legacy=None):
    if pinned_in(repository, image):
        return image
    if legacy and pinned_in(legacy, image):
        return repository + "@" + image.rsplit("@", 1)[1]
    fail("image must be pinned in the internal repository or its declared legacy source")


def stage_image(image):
    try:
        return image_identity(image)
    except RuntimeError:
        pass
    # An explicit empty auths object suppresses Docker's default credential-store
    # detection. The daemon presents its registry-specific machine certificate.
    with tempfile.TemporaryDirectory(prefix="studio-registry-") as directory:
        (Path(directory) / "config.json").write_text('{"auths":{"https://index.docker.io/v1/":{}}}')
        try:
            run(["docker", "--config", directory, "--host", "unix:///var/run/docker.sock",
                 "pull", image], timeout=120)
            return image_identity(image)
        except (RuntimeError, OSError, subprocess.TimeoutExpired):
            raise ArtifactDeliveryError(
                f"internal artifact unavailable: {image}; check registry identity and digest replication") from None


def run(argv, cwd=None, timeout=None):
    result = subprocess.run(argv, cwd=cwd, text=True, capture_output=True, timeout=timeout)
    if result.returncode:
        fail(f"{argv[0]} exited {result.returncode}: {result.stderr.strip()}")
    return result.stdout.strip()


def prune_review_images(repository, current, previous):
    """Prune this repository only, preserving rollback and every container's image."""
    keep = {run(["docker", "image", "inspect", "--format", "{{.Id}}", ref])
            for ref in (current, previous) if ref}
    containers = run(["docker", "ps", "-aq"]).splitlines()
    for container in containers:
        keep.add(run(["docker", "inspect", "--format", "{{.Image}}", container]))
    candidates = set(run(["docker", "image", "ls", "--no-trunc", "-q", repository]).splitlines())
    removed = []
    for image_id in sorted(candidates - keep):
        refs = json.loads(run(["docker", "image", "inspect", "--format",
                               '{"tags":{{json .RepoTags}},"digests":{{json .RepoDigests}}}', image_id]))
        owned = [ref for ref in (refs["tags"] or []) if ref.startswith(repository + ":")]
        if not owned:
            owned = [ref for ref in (refs["digests"] or []) if ref.startswith(repository + "@")]
        for ref in owned:
            run(["docker", "image", "rm", ref])
            removed.append(ref)
    return removed


def check_command(host, key):
    argv = host.get(key)
    if not isinstance(argv, list) or not argv or not all(isinstance(x, str) and x for x in argv):
        fail(f"host needs {key} command array")
    return run(argv)


def digest(path):
    result = hashlib.sha256()
    with open(path, "rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            result.update(block)
    return result.hexdigest()


def env_read(path):
    result = {}
    for line in Path(path).read_text().splitlines():
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, value = line.split("=", 1)
        result[key] = value
    return result


def env_set(path, changes):
    with staged_env(path, changes) as staged:
        os.replace(staged, path)


@contextmanager
def staged_env(path, changes):
    source = Path(path)
    lines = source.read_text().splitlines()
    for value in changes.values():
        if value is not None and (not isinstance(value, str) or "\n" in value or "\r" in value):
            fail("invalid environment value")
    seen = set()
    output = []
    for line in lines:
        key = line.split("=", 1)[0] if "=" in line else ""
        if key in changes:
            if key not in seen and changes[key] is not None:
                output.append(f"{key}={changes[key]}")
            seen.add(key)
        else:
            output.append(line)
    output.extend(f"{key}={value}" for key, value in changes.items() if key not in seen and value is not None)
    descriptor, temporary = tempfile.mkstemp(prefix=".networked-env-", dir=source.parent)
    try:
        with os.fdopen(descriptor, "w") as stream:
            stream.write("\n".join(output) + "\n")
        os.chmod(temporary, source.stat().st_mode & 0o777)
        yield temporary
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def compose(directory, env_file, *args):
    run(["docker", "compose", "--env-file", env_file, "up", "-d", "--no-build", "--no-deps",
         "--pull", "never", *args], cwd=directory)


def compose_ps(directory, env_file, service, *, include_stopped=False):
    options = ["--all"] if include_stopped else []
    return run(["docker", "compose", "--env-file", env_file, "ps", "-q", *options, service], cwd=directory)


def verify_serving_candidate(image, workspace, home):
    if any(not path.is_absolute() or "," in str(path) for path in (workspace, home)):
        fail("serving candidate requires absolute workspace and home mount paths without commas")
    name = f"studio-serving-candidate-{uuid.uuid4().hex}"
    argv = ["docker", "run", "--pull=never", "--rm", "--name", name, "--network", "none", "--read-only",
            "--user", "10001:1654", "--cap-drop", "ALL", "--security-opt", "no-new-privileges:true",
            "--env", "DOTNET_EnableDiagnostics=0",
            "--mount", f"type=bind,src={workspace},dst=/data/workspace,readonly",
            "--mount", f"type=bind,src={home},dst=/data/home,readonly",
            image, "--verify-serving-generation", "/data/workspace", "/data/home/.local/share"]
    try:
        probe = json.loads(run(argv, timeout=180))
    except subprocess.TimeoutExpired:
        subprocess.run(["docker", "rm", "-f", name], capture_output=True, timeout=30)
        fail("serving candidate verification timed out")
    except json.JSONDecodeError:
        fail("image did not report serving candidate compatibility")

    revision = run(["docker", "image", "inspect", "--format",
                    '{{index .Config.Labels "org.opencontainers.image.revision"}}', image])
    if (not isinstance(probe, dict) or probe.get("formatVersion") != 1
            or type(probe.get("currentGeneration")) is not int or probe["currentGeneration"] < 0
            or type(probe.get("nextGeneration")) is not int
            or probe["nextGeneration"] != probe["currentGeneration"] + 1
            or not re.fullmatch(r"[0-9a-f]{40}", revision) or probe.get("releaseSha") != revision):
        fail("image did not verify the serving generation contract")
    return probe["nextGeneration"]


RETAINED_WEB_RELEASES = 3
# The stable edge retries failed dials for 85 seconds. Bound Docker's complete
# API replacement below that, allowing for the next dial and the public deadline.
EDGE_HOLD_SECONDS = 85
API_STOP_SECONDS = 10
API_WAIT_SECONDS = 60
API_SWITCH_SECONDS = 75
WEB_ASSET_PATH = "STUDIO_WEB_ASSET_PATH"
WEB_ASSET_BASE_PATH = "STUDIO_WEB_ASSET_BASE_PATH"
# AGT-4758: deployed reader releases for integration publication, below STUDIO_DATA_DIR.
CATALOG_DIRECTORY = "runtime-compatibility"
CATALOG_MOUNT = "/run/runtime-compatibility"


def has_edge_api_hold(config):
    if isinstance(config, list):
        return any(has_edge_api_hold(item) for item in config)
    if not isinstance(config, dict):
        return False
    if config.get("handler") == "reverse_proxy" and any(
            upstream.get("dial") == "api:5031" for upstream in config.get("upstreams", [])):
        return config.get("load_balancing", {}).get("try_duration") == EDGE_HOLD_SECONDS * 1_000_000_000
    return any(has_edge_api_hold(value) for value in config.values())


def verify_edge_proxy(directory, env_file):
    edge = compose_ps(directory, env_file, "edge")
    if not edge:
        fail("networked switch needs a running edge container")
    version = run(["docker", "exec", edge, "caddy", "version"], timeout=10)
    parsed = re.match(r"v(\d+)\.(\d+)\.(\d+)(?:\s|$)", version)
    # Earlier versions can close a streaming request body on a failed dial.
    if not parsed or tuple(map(int, parsed.groups())) < (2, 11, 2):
        fail("networked switch needs Caddy 2.11.2 or newer on the edge")
    servers = run(["docker", "exec", edge, "wget", "-qO-",
                   "http://127.0.0.1:2019/config/apps/http/servers/"], timeout=10)
    if not has_edge_api_hold(json.loads(servers)):
        fail("running edge needs the direct API retry configuration")


def copy_web_assets(root, staged, release, include=None):
    """Claim the static bundle, or its included names, using identical bytes at shared URLs."""
    root, staged = Path(root), Path(staged)
    files = root / "files"
    if not re.fullmatch(r"[0-9a-f]{12,64}", release):
        fail("retained web release needs a hex image identity")
    files.mkdir(parents=True, exist_ok=True)
    names = []
    for source in sorted(staged.rglob("*")):
        relative = source.relative_to(staged)
        if source.is_symlink():
            fail(f"web bundle contains a symbolic link: {relative}")
        if not source.is_file() or relative.as_posix() == "index.html":
            continue
        if include and not include(relative.as_posix()):
            continue
        target = files / relative
        if target.is_file():
            if digest(target) == digest(source):
                names.append(relative.as_posix())
                continue
            fail(f"web bundle changes the bytes of retained asset {relative.as_posix()}; "
                 "give changed static files a new name")
        target.parent.mkdir(parents=True, exist_ok=True)
        descriptor, temporary = tempfile.mkstemp(prefix=".retain-", dir=target.parent)
        try:
            with os.fdopen(descriptor, "wb") as stream, source.open("rb") as content:
                shutil.copyfileobj(content, stream)
                stream.flush()
                os.fsync(stream.fileno())
            os.chmod(temporary, 0o644)
            os.replace(temporary, target)
        finally:
            if os.path.exists(temporary):
                os.unlink(temporary)
        names.append(relative.as_posix())
    return names


def record_web_releases(root, staged_releases):
    """Keep the newest releases and their files in a private snapshot."""
    claim_web_releases(root, staged_releases)
    prune_web_releases(root, RETAINED_WEB_RELEASES)


def web_manifests(root):
    return {path.stem: json.loads(path.read_text()) for path in (Path(root) / "releases").glob("*.json")}


def claim_web_releases(root, staged_releases):
    """Record the files of each release, oldest first, without removing anything."""
    root = Path(root)
    files, releases = root / "files", root / "releases"
    files.mkdir(parents=True, exist_ok=True)
    releases.mkdir(parents=True, exist_ok=True)
    manifests = web_manifests(root)
    for release, names in staged_releases:
        sequence = max((value["sequence"] for value in manifests.values()), default=0) + 1
        manifests[release] = {"sequence": sequence, "files": names, "retainedAt": time.time()}
        descriptor, temporary = tempfile.mkstemp(prefix=".release-", dir=releases)
        with os.fdopen(descriptor, "w") as stream:
            json.dump(manifests[release], stream)
        os.replace(temporary, releases / f"{release}.json")
    # The web container reads as another user, whatever umask created these.
    for path in (files, *(path for path in files.rglob("*") if path.is_dir())):
        path.chmod(0o755)


def prune_web_releases(root, count, max_age_seconds=None):
    """Remove releases beyond the count or age, and every file no kept release claims."""
    root = Path(root)
    files, releases = root / "files", root / "releases"
    manifests = web_manifests(root)
    kept = sorted(manifests, key=lambda key: manifests[key]["sequence"])[-count:]
    if max_age_seconds is not None:
        # Manifests written before the timestamp existed fall back to their file time.
        oldest = time.time() - max_age_seconds
        kept = [key for key in kept if manifests[key].get(
            "retainedAt", (releases / f"{key}.json").stat().st_mtime) >= oldest]
    referenced = {name for key in kept for name in manifests[key]["files"]}
    for key in set(manifests) - set(kept):
        (releases / f"{key}.json").unlink()
    for path in sorted(files.rglob("*"), reverse=True):
        relative = path.relative_to(files).as_posix()
        if path.is_file() and relative not in referenced:
            path.unlink()
        elif path.is_dir() and not any(path.iterdir()):
            path.rmdir()


def stage_web_assets(root, source, release, from_image, include=None):
    """Copy /srv/studio out of a web image or running container into the retained set."""
    created = run(["docker", "create", "--pull=never", source]) if from_image else None
    with tempfile.TemporaryDirectory(prefix="studio-web-") as staged:
        try:
            run(["docker", "cp", f"{created or source}:/srv/studio/.", staged], timeout=300)
        finally:
            if created:
                subprocess.run(["docker", "rm", "-f", created], capture_output=True, timeout=60)
        return release, copy_web_assets(root, staged, release, include)


def seed_web_snapshot(previous, snapshot):
    """Import only claimed files. Legacy staging could leave unclaimed files live."""
    for manifest in sorted((previous / "releases").glob("*.json")):
        for name in json.loads(manifest.read_text())["files"]:
            source = previous / "files" / name
            if (not source.resolve().is_relative_to((previous / "files").resolve())
                    or not source.is_file() or source.is_symlink()):
                fail(f"retained asset manifest references an invalid file: {name}")
            target = snapshot / "files" / name
            target.parent.mkdir(parents=True, exist_ok=True)
            if not target.exists():
                os.link(source, target)
        releases = snapshot / "releases"
        releases.mkdir(exist_ok=True)
        shutil.copyfile(manifest, releases / manifest.name)


def stage_switch_web_assets(directory, env_file, retained, snapshot, web_image):
    """Build the next mount without changing any file the current frontend can see."""
    running_web = compose_ps(directory, env_file, "frontend", include_stopped=True)
    mounted = retained
    if running_web:
        mounts = json.loads(run(["docker", "inspect", "--format", "{{json .Mounts}}", running_web]))
        for mount in mounts:
            if mount["Destination"] == "/srv/retained":
                files = Path(mount["Source"])
                if (files.name != "files" or
                        (files.parent != retained and files.parent.parent != snapshot.parent)):
                    fail("frontend has an unexpected retained assets mount")
                mounted = files.parent
                break
    previous = mounted
    base_path = env_read(env_file).get(WEB_ASSET_BASE_PATH)
    if base_path is not None:
        # A failed replacement can already own the Compose service and its mount.
        if base_path != "files" and not re.fullmatch(r"snapshots/[0-9a-f]{32}/files", base_path):
            fail("invalid retained web assets base path")
        base_files = retained / base_path
        if base_path != "files" and not base_files.is_dir():
            fail("retained web assets base snapshot is missing")
        previous = base_files.parent
    seed_web_snapshot(previous, snapshot)
    staged = []
    if running_web and mounted == previous:
        running_image = run(["docker", "inspect", "--format", "{{.Image}}", running_web]).removeprefix("sha256:")
        staged.append(stage_web_assets(snapshot, running_web, running_image, from_image=False))
    staged.append(stage_web_assets(snapshot, web_image, image_identity(web_image), from_image=True))
    record_web_releases(snapshot, staged)
    return (previous / "files").relative_to(retained).as_posix()


def image_identity(reference):
    return run(["docker", "image", "inspect", "--format", "{{.Id}}", reference]).removeprefix("sha256:")


@contextmanager
def server_switch_lock(host):
    env_file = Path(host["envFile"]).resolve()
    # Keep one lock inode across environment replacements and release changes.
    with env_file.with_name(env_file.name + ".networked-switch.lock").open("a") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            fail("another server switch is in progress")
        yield str(env_file)


def switch_server(host, api_image, web_image, changes, check=None):
    with server_switch_lock(host) as env_file:
        if check:
            check(env_file)
        else:
            changes = {**changes, SERVER_OWNER: None}
        switch_server_locked(host, api_image, web_image, changes, env_file, check)


def switch_server_locked(host, api_image, web_image, changes, env_file, check=None):
    directory = host["composeDir"]
    env = env_read(env_file)
    data = Path(env.get("STUDIO_DATA_DIR", ""))
    workspace = data / "workspace"
    try:
        (workspace / ".serving-authority").stat()
        managed = True
    except FileNotFoundError:
        managed = False
    managed = managed or bool(env.get("STUDIO_SERVING_GENERATION"))
    if not data.is_absolute():
        fail("server switch needs an absolute STUDIO_DATA_DIR")
    # Created by this account before Compose would create the bind source as root.
    catalog = data / CATALOG_DIRECTORY
    catalog.mkdir(mode=0o755, exist_ok=True)
    generation = verify_serving_candidate(api_image, workspace, data / "home") if managed else None
    if generation is not None:
        changes = {**changes, "STUDIO_SERVING_GENERATION": str(generation)}

    retained = data / "web-assets"
    snapshots = retained / "snapshots"
    snapshot = snapshots / uuid.uuid4().hex
    files = snapshot / "files"
    changes = {**changes, WEB_ASSET_PATH: files.relative_to(retained).as_posix()}
    published = False
    try:
        with staged_env(env_file, changes) as staged:
            rendered = json.loads(run(["docker", "compose", "--env-file", staged, "config", "--format", "json"],
                                      cwd=directory))["services"]
            if "STUDIO_API_IMAGE_REPOSITORY" in changes and (
                    rendered["api"].get("image") != api_image or rendered["frontend"].get("image") != web_image):
                fail("installed Compose file does not use the staged internal API and frontend image references")
            if "STUDIO_OPERATIONS_SERVER_IMAGE_REPOSITORY" in changes:
                for service in OPERATIONS_SERVICES:
                    prefix = "STUDIO_" + service.upper().replace("-", "_")
                    ref = changes[prefix + "_IMAGE_REPOSITORY"] + "@sha256:" + changes[prefix + "_DIGEST"]
                    if rendered[service].get("image") != ref:
                        fail(f"installed Compose file does not use the exact {service} image")
            if generation is not None and rendered["api"]["environment"].get("ServingGeneration__Requested") != str(generation):
                fail("installed Compose file does not configure the verified serving generation")
            if not any(volume.get("target") == "/srv/retained" and volume.get("source") == str(files)
                       and volume.get("type") == "bind" and volume.get("read_only") is True
                       for volume in rendered["frontend"].get("volumes", [])):
                fail("installed Compose file does not isolate the retained web assets")
            api = rendered["api"]
            if api.get("environment", {}).get("RuntimeCompatibility__ArtifactRoot") != CATALOG_MOUNT \
                    or not any(volume.get("target") == CATALOG_MOUNT and volume.get("source") == str(catalog)
                               and volume.get("type") == "bind" and volume.get("read_only") is True
                               for volume in api.get("volumes", [])):
                fail("installed Compose file does not mount the runtime compatibility catalog read-only")
            verify_edge_proxy(directory, staged)
            base_path = stage_switch_web_assets(directory, env_file, retained, snapshot, web_image)
            env_set(staged, {WEB_ASSET_BASE_PATH: base_path})
            if check:
                check(env_file)
            os.replace(staged, env_file)
            published = True

        # Compose creates the replacement before stopping the old container.
        # The writer lock still serializes API startup and shutdown. Keep the
        # frontend available throughout the API replacement.
        run(["docker", "compose", "--env-file", env_file, "up", "-d", "--no-build",
             "--no-deps", "--pull", "never", "--timeout", str(API_STOP_SECONDS),
             "--wait", "--wait-timeout", str(API_WAIT_SECONDS), "api"],
            cwd=directory, timeout=API_SWITCH_SECONDS)
        compose(directory, env_file, "--wait", "--wait-timeout", str(API_WAIT_SECONDS), "frontend")
        if "STUDIO_OPERATIONS_SERVER_IMAGE_REPOSITORY" in changes:
            compose(directory, env_file, "--wait", "--wait-timeout", str(API_WAIT_SECONDS), *OPERATIONS_SERVICES)
        env_set(env_file, {WEB_ASSET_BASE_PATH: None})
        for old in snapshots.iterdir():
            if old != snapshot and re.fullmatch(r"[0-9a-f]{32}", old.name):
                shutil.rmtree(old)
    finally:
        if not published and snapshot.exists():
            shutil.rmtree(snapshot)


def check_serving_generation(container, generation):
    headers = run(["docker", "exec", container, "sh", "-ec",
                   'curl -fsS -o /dev/null -D - -H "Host: ${STUDIO_DOMAIN}" '
                   'http://127.0.0.1:5031/healthz/container'])
    if not any(line.lower() == f"x-agent-studio-serving-generation: {generation}" for line in headers.splitlines()):
        fail(f"API has not confirmed serving generation {generation}")


def running_compose_service(project, service):
    # Snapshot the installed stack without rendering the release's newer Compose file.
    # Its required variables may not exist until the first switch writes them.
    containers = run(["docker", "ps", "--filter", f"label=com.docker.compose.project={project}",
                      "--filter", f"label=com.docker.compose.service={service}",
                      "--format", "{{.ID}}"])
    matches = containers.splitlines()
    if len(matches) != 1:
        fail(f"expected one running {service} container in Compose project {project}, found {len(matches)}")
    return matches[0]


def installed_commit(path):
    return (Path(path).resolve() / "COMMIT").read_text().strip()


def install_archive(archive, expected, release_root, commit):
    source = Path(archive)
    if not re.fullmatch(r"[0-9a-f]{64}", expected) or digest(source) != expected:
        fail("transferred release digest mismatch")
    destination = Path(release_root) / expected
    if destination.exists():
        marker = destination / "COMMIT"
        if not marker.is_file():
            # Earlier versions extracted directly into the final directory.
            # A failed extraction left that directory behind without a marker.
            shutil.rmtree(destination)
        elif marker.read_text().strip() != commit:
            fail("release digest has a different commit")
    if not destination.exists():
        destination.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(prefix=".networked-release-", dir=destination.parent) as temporary:
            staged = Path(temporary)
            with tarfile.open(source) as stream:
                stream.extractall(staged, filter="data")
            (staged / "COMMIT").write_text(commit + "\n")
            os.chmod(staged, destination.parent.stat().st_mode & 0o777)
            os.replace(staged, destination)
    return destination


def review_built_at(value):
    """The deploy's build instant as second-precision UTC; the image build instant when absent."""
    if value:
        try:
            parsed = dt.datetime.fromisoformat(value.replace("Z", "+00:00"))
        except ValueError:
            fail("review build instant must be an ISO-8601 UTC timestamp")
        if parsed.tzinfo is None:
            fail("review build instant must carry a UTC offset")
    else:
        parsed = dt.datetime.now(dt.timezone.utc)
    return parsed.astimezone(dt.timezone.utc).replace(microsecond=0).strftime("%Y-%m-%dT%H:%M:%SZ")


def review_release_id(commit, built_at):
    """Stamped like a pipeline release id, so the runner and the server read both the instant and the commit."""
    stamp = built_at.replace("-", "").replace(":", "")
    return f"{stamp}-review-{commit[:12]}"


def review_dockerfile(base, commit, plan, release_id, built_at, agy_pin, agy_installer):
    version = json.loads(agy_pin)["version"]
    if not isinstance(version, str) or not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version):
        fail("review image needs a valid agy release version")
    # Without these the copied agent host reported only its assembly version,
    # "0.9.5+sha.unknown", and Execution Hosts called an old build current (AGT-3689).
    return (f"FROM {base}\n"
            "USER root\n"
            f"RUN npm install --global @openai/codex@{CODEX_CLI_VERSION} "
            f"@anthropic-ai/claude-code@{CLAUDE_CLI_VERSION} "
            f'&& test "$(codex --version)" = "codex-cli {CODEX_CLI_VERSION}" '
            f'&& test "$(claude --version)" = "{CLAUDE_CLI_VERSION} (Claude Code)"\n'
            f"ARG AGY_CLI_VERSION={version}\n"
            "ENV AGY_CLI_DISABLE_AUTO_UPDATE=true\n"
            # Embed the installer and pin so both are covered by the plan digest.
            f"COPY <<'AGY_RELEASE_PIN' /tmp/agy-install/agy-release.json\n{agy_pin.rstrip()}\nAGY_RELEASE_PIN\n"
            f"COPY <<'AGY_INSTALLER' /tmp/agy-install/install-image-cli.sh\n{agy_installer.rstrip()}\nAGY_INSTALLER\n"
            "RUN sh /tmp/agy-install/install-image-cli.sh /tmp/agy-install/agy-release.json /usr/local/bin "
            "&& rm -rf /tmp/agy-install\n"
            "USER agent\n"
            "COPY publish/ /opt/agent-host/\n"
            f"ENV RUNNER_RELEASE_ID={release_id} RUNNER_RELEASE_COMMIT={commit} "
            f"RUNNER_RELEASE_BUILT_AT={built_at}\n"
            f"LABEL org.opencontainers.image.revision={commit}\n"
            f"LABEL org.agent-studio.review-plan={plan}\n")


def replace_link(link, destination):
    path = Path(link)
    temporary = path.with_name(path.name + ".networked-next")
    temporary.unlink(missing_ok=True)
    temporary.symlink_to(destination)
    os.replace(temporary, path)


def require_idle(host):
    output = check_command(host, "reviewIdleCommand")
    try:
        observation = json.loads(output)
    except json.JSONDecodeError:
        fail("review idle command must return JSON")
    if observation.get("idle") is not True:
        fail("review host is busy")


def running_image(container, repository, legacy=None):
    original = run(["docker", "inspect", "--format", "{{.Config.Image}}", container])
    image_id = run(["docker", "inspect", "--format", "{{.Image}}", container])
    if not re.fullmatch(r"sha256:[0-9a-f]{64}", image_id):
        fail("running container has no image ID")
    repositories = (repository, legacy) if legacy else (repository,)
    if any(pinned_in(repo, original) for repo in repositories):
        pinned = original
    else:
        # A container from the prior Compose file may use a tag. Resolve the
        # tag's repository digest while checking that the tag still names the
        # image used by the running container.
        lookup = original
        try:
            if run(["docker", "image", "inspect", "--format", "{{.Id}}", original]) != image_id:
                lookup = image_id
        except RuntimeError:
            lookup = image_id
        refs = json.loads(run(["docker", "image", "inspect", "--format",
                               "{{json .RepoDigests}}", lookup]))
        if not isinstance(refs, list):
            fail("running image has no repository digests")
        source = original.split("@", 1)[0]
        if ":" in source.rsplit("/", 1)[-1]:
            source = source.rsplit(":", 1)[0]
        matches = [ref for ref in refs if pinned_in(source if source in repositories else repository, ref)]
        if len(matches) != 1:
            fail(f"running image needs one digest for {repository}")
        pinned = matches[0]
    return {"image": original, "digest": pinned.rsplit("@sha256:", 1)[1], "imageId": image_id}


CODING_SERVICES = ("agent-runner.service", "agent-runner-review.service")
CODING_REVIEW_SERVICE = "agent-runner-review.service"


def coding_services(host):
    """Native systemd units the coding host runs; defaults to the runner pair."""
    services = host.get("services", list(CODING_SERVICES))
    if not isinstance(services, list) or not all(isinstance(item, str) for item in services) \
            or "agent-runner.service" not in services \
            or not set(services) <= set(CODING_SERVICES) or len(set(services)) != len(services):
        fail("coding services must list agent-runner.service and optionally agent-runner-review.service")
    return services


def require_active(services):
    for service in services:
        run(["systemctl", "is-active", "--quiet", service])



def server_snapshot(host, config):
    images = {}
    revisions = set()
    for service, key in (("api", "api"), ("frontend", "web")):
        container = running_compose_service(host["composeProject"], service)
        image = running_image(container, config["images"][key], LEGACY_GHCR_REPOSITORIES[key])
        images.update({key + "Image": image["image"], key + "Digest": image["digest"],
                       key + "ImageId": image["imageId"]})
        revisions.add(run(["docker", "inspect", "--format", IMAGE_REVISION, container]))
        if service == "api":
            running_env = run(["docker", "inspect", "--format", '{{range .Config.Env}}{{println .}}{{end}}',
                               container]).splitlines()
            values = dict(line.split("=", 1) for line in running_env if "=" in line)
            gate = values.get("RemoteGate__SshHost") or None
            recorded = f"RuntimeCompatibility__SshReleases__{gate}__"
            images.update(workerPath=values.get("RemoteGate__WorkerPath") or None, gateSshHost=gate,
                          gateRelease=values.get(recorded + "Release") or None if gate else None,
                          gateRevision=values.get(recorded + "Revision") or None if gate else None)
    if len(revisions) != 1 or not re.fullmatch(r"[a-f0-9]{40}", next(iter(revisions))):
        fail("running API and web need the same exact commit")
    if config.get("prodPromotion"):
        images["environmentSettingsSha256"] = hashlib.sha256(Path(host["envFile"]).read_bytes()).hexdigest()
        for service in OPERATIONS_SERVICES:
            container = running_compose_service(host["composeProject"], service)
            observed = running_image(container, config["images"][service], LEGACY_GHCR_REPOSITORIES[service])
            images.update({service + "Digest": observed["digest"], service + "ImageId": observed["imageId"]})
    return {**images, "commit": revisions.pop(), "switchOwner": env_read(host["envFile"]).get(SERVER_OWNER)}


def worker_repository(host, config):
    review = host["role"] == "review"
    repository = host["reviewImageRepository"] if review else config["images"]["engine"]
    legacy = host.get("legacyReviewImageRepository") if review else LEGACY_GHCR_REPOSITORIES["engine"]
    return registry_repository(config, repository), legacy


def previous_worker_image(host, config, container):
    repository, legacy = worker_repository(host, config)
    observed = running_image(container, repository, legacy)
    # Keep the source reference when pinned so existing snapshots still compare.
    original = observed["image"]
    if pinned_in(repository, original) or (legacy and pinned_in(legacy, original)):
        return original
    return f"{repository}@sha256:{observed['digest']}"


def verify_image(label, image, expected):
    if run(["docker", "image", "inspect", "--format", label, image]) != expected:
        fail(f"staged image provenance mismatch: {image}")


def prepare_images(host, config, spec):
    prior = spec["previous"]
    role = host["role"]
    if role == "server":
        keys = ("api", "web", *OPERATIONS_SERVICES) if config.get("prodPromotion") else ("api", "web")
        for key in keys:
            repository = registry_repository(config, config["images"][key])
            candidate = mirror_ref(repository, spec[key])
            stage_image(candidate)
            verify_image(IMAGE_REVISION, candidate, spec["commit"])
            previous = mirror_ref(repository, f"{repository}@sha256:{prior[key + 'Digest']}")
            if "sha256:" + stage_image(previous) != prior[key + "ImageId"]:
                fail("internal rollback digest differs from the captured image")
    elif role in ("engine", "review"):
        repository, legacy = worker_repository(host, config)
        candidate = mirror_ref(repository, spec["image"])
        stage_image(candidate)
        verify_image(IMAGE_REVISION, candidate, spec["commit"])
        if role == "review":
            verify_image(REVIEW_PLAN_LABEL, candidate, spec["plan"])
        key = "image" if role == "review" else "engineVersion"
        if key in prior:
            stage_image(mirror_ref(repository, prior[key], legacy))
    else:
        fail("image preparation is only available for server, engine and review")
    return {"prepared": True}


def activate_worker_image(directory, env_file, changes, image, services):
    with staged_env(env_file, changes) as staged:
        rendered = json.loads(run(["docker", "compose", "--env-file", staged, "config", "--format", "json"],
                                  cwd=directory))["services"]
        if any(rendered.get(service, {}).get("image") != image for service in services):
            fail("installed Compose file does not use the staged internal worker image")
        os.replace(staged, env_file)
    compose(directory, env_file, *services)


def lease_path(env_file):
    return Path(env_file).with_name(Path(env_file).name + ".networked-switch.lease")


def require_no_foreign_lease(env_file, owner):
    # A confirmed candidate keeps the server until its plan expires so that its
    # downstream host installs never run against a different server release.
    try:
        lease = json.loads(lease_path(env_file).read_text())
    except FileNotFoundError:
        return
    except (OSError, ValueError):
        fail("server candidate lease is unreadable")
    if not isinstance(lease, dict):
        fail("server candidate lease is unreadable")
    if lease.get("owner") != owner and time.time() < float(lease.get("untilUtc", 0)):
        fail("a confirmed candidate still holds the server")


def candidate_settings(host, fence):
    # The recorded gate release changes with the worker path it describes (AGT-4758).
    release = fence.get("gateRelease")
    return {**server_repositories(fence["apiImage"], fence["webImage"]),
            **(operations_settings(fence["operationsImages"]) if "operationsImages" in fence else {}),
            "STUDIO_API_DIGEST": fence["apiImage"].rsplit("@sha256:", 1)[1],
            "STUDIO_WEB_DIGEST": fence["webImage"].rsplit("@sha256:", 1)[1],
            "STUDIO_GATE_SSH_HOST": host["gateSshHost"],
            "STUDIO_GATE_WORKER_PATH": fence["workerPath"],
            "STUDIO_GATE_RELEASE": release, "STUDIO_GATE_REVISION": fence["commit"] if release else None,
            SERVER_OWNER: fence["owner"]}


def server_repositories(api, web):
    return {"STUDIO_API_IMAGE_REPOSITORY": api.rsplit("@", 1)[0],
            "STUDIO_WEB_IMAGE_REPOSITORY": web.rsplit("@", 1)[0]}


def owns_candidate(host, fence, env_file):
    env = env_read(env_file)
    return all(env.get(key) == value for key, value in candidate_settings(host, fence).items())


def observe_candidate(host, fence):
    # The same lock covers environment activation, readiness, and any competing rollback.
    with server_switch_lock(host) as env_file:
        if not owns_candidate(host, fence, env_file):
            return {"owned": False, "healthy": False, "matched": False}
        generation = env_read(env_file).get("STUDIO_SERVING_GENERATION")
        result = {"owned": True, "healthy": False, "matched": False}
        try:
            run(["curl", "-fsS", "--max-time", "5", host["healthUrl"]])
            for service, image in (("api", fence["apiImage"]), ("frontend", fence["webImage"])):
                container = running_compose_service(host["composeProject"], service)
                revision = run(["docker", "inspect", "--format", IMAGE_REVISION, container])
                if revision != fence["commit"] or image_identity(image) != run(
                        ["docker", "inspect", "--format", "{{.Image}}", container]).removeprefix("sha256:"):
                    return {"owned": True, "healthy": True, "matched": False, "commit": revision}
                if run(["docker", "inspect", "--format", "{{.State.Health.Status}}", container]) != "healthy":
                    return result
                if service == "api" and generation:
                    check_serving_generation(container, generation)
            for service, image in fence.get("operationsImages", {}).items():
                container = running_compose_service(host["composeProject"], service)
                if (run(["docker", "inspect", "--format", IMAGE_REVISION, container]) != fence["commit"]
                        or image_identity(image) != run(["docker", "inspect", "--format", "{{.Image}}", container]).removeprefix("sha256:")):
                    return {"owned": True, "healthy": True, "matched": False}
        except RuntimeError:
            return result
        lease = lease_path(env_file)
        staged = lease.with_name(lease.name + ".tmp")
        staged.write_text(json.dumps({"owner": fence["owner"], "untilUtc": fence["expiresUtc"]}))
        os.replace(staged, lease)
        return {"owned": True, "healthy": True, "matched": True, "commit": fence["commit"]}


def running_images_allow_restore(host, fence):
    # A failed switch may leave the old container running, or either service
    # stopped. An unrelated running image belongs to a different intervention.
    services = [("api", "api"), ("frontend", "web"), *((service, service) for service in fence.get("operationsImages", {}))]
    for service, key in services:
        running = run(["docker", "ps", "--filter", f"label=com.docker.compose.project={host['composeProject']}",
                       "--filter", f"label=com.docker.compose.service={service}", "--format", "{{.ID}}"]).splitlines()
        if len(running) > 1:
            return False
        if running:
            observed = run(["docker", "inspect", "--format", "{{.Image}}", running[0]])
            if observed not in (fence["previous"][key + "ImageId"],
                                "sha256:" + image_identity(fence.get("operationsImages", {}).get(key) or fence[key + "Image"])):
                return False
    return True


def restore_server(host, config, fence):
    previous = fence["previous"]
    api = previous["apiDigest"]
    web = previous["webDigest"]
    if not all(re.fullmatch(r"[0-9a-f]{64}", value) for value in (api, web)):
        fail("server rollback snapshot has invalid image digests")
    api_image = f'{config["images"]["api"]}@sha256:{api}'
    web_image = f'{config["images"]["web"]}@sha256:{web}'
    operations = {key: f'{config["images"][key]}@sha256:{previous[key + "Digest"]}'
                  for key in fence.get("operationsImages", {})}
    for key in ("api", "web", *operations):
        registry_repository(config, config["images"][key])

    def restore_images():
        for image, key in ((api_image, "apiImageId"), (web_image, "webImageId"),
                           *((image, service + "ImageId") for service, image in operations.items())):
            if "sha256:" + stage_image(image) != previous[key]:
                fail("rollback digest does not identify the captured image")

    def verify(env_file):
        run(["curl", "-fsS", "--max-time", "5", host["healthUrl"]])
        generation = env_read(env_file).get("STUDIO_SERVING_GENERATION")
        for service, expected in (("api", previous["apiImageId"]), ("frontend", previous["webImageId"])):
            container = compose_ps(host["composeDir"], env_file, service)
            if run(["docker", "inspect", "--format", "{{.Image}}", container]) != expected:
                fail(f"{service} rollback image mismatch")
            if run(["docker", "inspect", "--format", "{{.State.Health.Status}}", container]) != "healthy":
                fail(f"{service} rollback container is not healthy")
            if service == "api" and generation:
                check_serving_generation(container, generation)
        for service, image in operations.items():
            container = running_compose_service(host["composeProject"], service)
            if run(["docker", "inspect", "--format", "{{.Image}}", container]) != previous[service + "ImageId"]:
                fail(f"{service} rollback image mismatch")

    changes = {**server_repositories(api_image, web_image),
               **(operations_settings(operations) if operations else {}),
               "STUDIO_API_DIGEST": api, "STUDIO_WEB_DIGEST": web,
               "STUDIO_GATE_SSH_HOST": previous["gateSshHost"], "STUDIO_GATE_WORKER_PATH": previous["workerPath"],
               "STUDIO_GATE_RELEASE": previous.get("gateRelease"),
               "STUDIO_GATE_REVISION": previous.get("gateRevision")}
    with server_switch_lock(host) as env_file:
        def check(path):
            if not fence["deadlineUtc"] <= time.time() < fence["expiresUtc"]:
                fail("server rollback is outside its approved window")
            if not owns_candidate(host, fence, path) or not running_images_allow_restore(host, fence):
                fail("server switch ownership changed before rollback activation")

        if not fence["deadlineUtc"] <= time.time() < fence["expiresUtc"]:
            fail("server rollback is outside its approved window")
        env = env_read(env_file)
        restored_owner = "rollback:" + fence["owner"]
        if env.get(SERVER_OWNER) == restored_owner:
            if not all(env.get(key) == value for key, value in changes.items()):
                return {"owned": False, "restored": False}
            try:
                verify(env_file)
                return {"restored": True}
            except RuntimeError:
                pass

            # An interrupted rollback wrote the environment but may not have
            # activated it: reconcile the captured release again.
            def check(path):
                if not fence["deadlineUtc"] <= time.time() < fence["expiresUtc"]:
                    fail("server rollback is outside its approved window")
                current = env_read(path)
                if current.get(SERVER_OWNER) != restored_owner \
                        or not all(current.get(key) == value for key, value in changes.items()):
                    fail("server switch ownership changed before rollback activation")

            restore_images()
            switch_server_locked(host, api_image, web_image, {**changes, SERVER_OWNER: restored_owner},
                                 env_file, check)
        elif not owns_candidate(host, fence, env_file) or not running_images_allow_restore(host, fence):
            return {"owned": False, "restored": False}
        else:
            restore_images()
            switch_server_locked(host, api_image, web_image, {**changes, SERVER_OWNER: restored_owner},
                                 env_file, check)
        verify(env_file)
    return {"restored": True}



def write_worker_json(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(mode="w", dir=path.parent, delete=False) as stream:
        temporary = Path(stream.name)
        try:
            # Controls may be read by a service account with access to the slot.
            os.fchmod(stream.fileno(), 0o644)
            json.dump(value, stream)
            stream.flush()
            os.fsync(stream.fileno())
            os.replace(temporary, path)
        finally:
            temporary.unlink(missing_ok=True)
    sync_worker_directory(path.parent)


def sync_worker_directory(directory):
    descriptor = os.open(directory, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(descriptor)
    finally:
        os.close(descriptor)

def read_worker_json(path):
    try:
        return json.loads(path.read_text())
    except FileNotFoundError:
        return None


def worker_controls(slot, suffix):
    return {role: Path(directory) / f"host-{role}-drain-{suffix}.json"
            for role, directory in slot["controls"].items()}


def worker_acknowledgements(slot, token):
    return {role: ack for role, path in worker_controls(slot, "acknowledged").items()
            if isinstance(ack := read_worker_json(path), dict) and ack.get("id") == token
            and type(ack.get("activeSlots")) is int and ack["activeSlots"] >= 0}


def worker_hold(slot, token, standby, replace=None):
    controls = {path: read_worker_json(path) for path in worker_controls(slot, "requested").values()}
    if any(item and item["id"] not in (token, replace) for item in controls.values()):
        fail("worker slot has a foreign admission barrier")
    for path, existing in controls.items():
        if existing and existing["id"] == token:
            continue
        write_worker_json(path, {"id": token, "standby": standby,
                                 "requestedAtUtc": dt.datetime.now(dt.timezone.utc).isoformat()})


def worker_open(slot, token, deadline):
    controls = {path: read_worker_json(path) for path in worker_controls(slot, "requested").values()}
    if any(item and item["id"] != token for item in controls.values()):
        fail("worker slot has a foreign admission barrier")
    for path, existing in controls.items():
        if existing is None:
            continue
        if time.time() >= deadline:
            fail("worker rollout window expired")
        path.unlink()
        sync_worker_directory(path.parent)


def worker_roll(host, config, payload):
    """Advance one physical host under its rollout lock. All mutations are replayable."""
    rollout = host["workerGenerations"]
    old = rollout["previous"]
    candidate = rollout["candidate"]
    owner = payload["owner"]
    commit = payload["commit"]
    deadline = payload["expiresUtc"]
    policy = config["workerRollout"]
    if not re.fullmatch(r"[a-f0-9]{32}", owner) or commit != candidate["commit"] \
            or commit != policy["candidateCommit"]:
        fail("worker rollout identity differs from the manifest")
    image = payload["engineImage"]
    if not re.fullmatch(re.escape(config["images"]["engine"]) + r"@sha256:[a-f0-9]{64}", image):
        fail("worker rollout requires an engine image pinned in the manifest repository")
    expected = payload["agentHostSha256"]
    if not re.fullmatch(r"[a-f0-9]{64}", expected):
        fail("worker rollout requires a pinned agent host archive")
    if not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._:-]{0,127}", host["id"]):
        fail("invalid worker host id")
    controls = set()
    for entry in config["hosts"]:
        if entry["target"] != host["target"] or "workerGenerations" not in entry:
            continue
        for slot in ("previous", "candidate"):
            for value in entry["workerGenerations"][slot]["controls"].values():
                control = Path(value).resolve()
                try:
                    metadata = control.stat()
                    identity = (metadata.st_dev, metadata.st_ino)
                except FileNotFoundError:
                    identity = control
                if identity in controls:
                    fail("worker slots on the same host share a control directory")
                controls.add(identity)
    directory = Path(rollout["stateDirectory"])
    directory.mkdir(parents=True, exist_ok=True)
    with (directory / "worker-rollout.lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        return advance_worker_roll(host, rollout, old, candidate, directory / f"{host['id']}.json",
                                   owner, expected, image, deadline, policy["canarySeconds"], payload["verify"])


def worker_command(slot, operation, deadline, release=None, image=None):
    if (seconds := deadline - time.time()) <= 0:
        fail("worker rollout window expired")
    values = {**os.environ,
              "STUDIO_WORKER_GENERATION": slot["id"], "STUDIO_WORKER_COMMIT": slot["commit"]}
    if image:
        values.update(STUDIO_WORKER_RELEASE=str(release or ""), STUDIO_ENGINE_IMAGE=image)
    completed = subprocess.run(slot[operation], env=values, text=True, capture_output=True,
                               timeout=min(20, seconds))
    if completed.returncode:
        fail(f"worker {operation} failed for slot {slot['id']} (exit {completed.returncode})")
    return json.loads(completed.stdout) if operation in ("health", "capacity") else None


def worker_healthy(slot, deadline, release=None, image=None):
    observed = worker_command(slot, "health", deadline, release, image)
    return (isinstance(observed, dict) and observed.get("healthy") is True
            and observed.get("compatible") is True
            and observed.get("commit") == slot["commit"]
            and observed.get("generation") == slot["id"]
            and observed.get("roles") == sorted(slot["controls"]))


def advance_worker_roll(host, rollout, old, candidate, path, owner, expected, image,
                        deadline, canary_seconds, verify):
    commit = candidate["commit"]
    standby, draining, reverse = (f"{owner}-{kind}" for kind in ("standby", "previous", "candidate"))
    state = read_worker_json(path)

    def remaining():
        seconds = deadline - time.time()
        if seconds <= 0:
            fail("worker rollout window expired")
        return seconds

    def phase(value):
        state["phase"] = value
        write_worker_json(path, state)

    def result(value=None, roles=None):
        value = value or state["phase"]
        return {"owner": owner, "commit": commit, "phase": value,
                "roles": {role: (roles or {}).get(role, value) for role in candidate["controls"]}}

    def command(slot, operation):
        return worker_command(slot, operation, deadline, release, image if slot is candidate else None)

    def healthy(slot):
        return worker_healthy(slot, deadline, release, image if slot is candidate else None)

    def try_health(slot):
        try:
            return healthy(slot)
        except (RuntimeError, ValueError, OSError, TypeError, subprocess.TimeoutExpired):
            return False

    def acknowledged(slot, token):
        acks = worker_acknowledgements(slot, token)
        return {role: "acknowledged" if acks.get(role, {}).get("activeSlots") == 0 else "draining"
                for role in slot["controls"]}

    release = None
    if set(candidate["controls"]) != {"engine"}:
        release = Path(host["runnerReleaseRoot"]) / expected
    remaining()
    if verify or not state or state["owner"] != owner:
        prior_barrier = None
        if state and state["phase"] != "deferred":
            if state["phase"] == "completed" and state["previous"] == candidate["id"] \
                    and state["candidate"] == old["id"]:
                prior_barrier = state["owner"] + "-previous"
            elif state["phase"] in ("restored", "rejected") and state["candidate"] == candidate["id"] \
                    and state["previous"] == old["id"]:
                suffix = "candidate" if state["phase"] == "restored" else "standby"
                prior_barrier = state["owner"] + "-" + suffix
            else:
                fail("worker host has an unfinished or different rollout")
        if not healthy(old) or any(read_worker_json(p) is not None
                                   for p in worker_controls(old, "requested").values()):
            fail("previous worker generation is not serving with open admission")
        if verify:
            return result("verified")
        state = {"owner": owner, "commit": commit, "previous": old["id"], "candidate": candidate["id"],
                 "agentHostSha256": expected, "engineImage": image, "priorBarrier": prior_barrier}
        phase("deferred")
    elif (state["commit"], state["previous"], state["candidate"], state["agentHostSha256"],
          state["engineImage"]) != (commit, old["id"], candidate["id"], expected, image):
        fail("worker rollout inputs changed")

    if state["phase"] == "deferred":
        capacity = command({**candidate, "capacity": rollout["capacity"]}, "capacity")
        if not isinstance(capacity, dict) or type(capacity.get("available")) is not bool:
            fail("worker capacity check requires an explicit availability result")
        if not capacity["available"]:
            return result()
        if release is not None and (not (release / "COMMIT").is_file() or installed_commit(release) != commit):
            archive = Path(f"/tmp/networked-{owner}-{expected}.tar.gz")
            if not archive.exists():
                return result("needs-artifact")
            install_archive(archive, expected, host["runnerReleaseRoot"], commit)
            archive.unlink(missing_ok=True)
        remaining()
        state["canaryDeadline"] = min(deadline, time.time() + canary_seconds)
        phase("staging")

    if state["phase"] == "staging":
        remaining()
        # Persist intent before startup. A lost SSH reply can only leave a closed candidate.
        worker_hold(candidate, standby, True, state["priorBarrier"])
        if try_health(candidate) and all(value == "acknowledged"
                                         for value in acknowledged(candidate, standby).values()):
            phase("opening")
        elif time.time() >= state["canaryDeadline"]:
            phase("rejecting")
        else:
            try:
                command(candidate, "start")
            except (RuntimeError, subprocess.TimeoutExpired):
                phase("rejecting")
            else:
                return result()

    if state["phase"] == "rejecting":
        command(candidate, "stop")
        phase("rejected")

    if state["phase"] == "opening":
        if not try_health(candidate):
            phase("recovering")
        else:
            worker_open(candidate, standby, deadline)
            # Opening the candidate may have succeeded before a reply was lost.
            # From here it must drain even if the old role has never closed.
            phase("draining")

    if state["phase"] == "draining":
        if not try_health(candidate):
            phase("recovering")
        else:
            remaining()
            worker_hold(old, draining, False)
            roles = acknowledged(old, draining)
            if any(value != "acknowledged" for value in roles.values()):
                return result(roles=roles)
            phase("retiring")

    if state["phase"] == "retiring":
        # Retirement is irrevocable once stop starts. A replay may finish it
        # only while the replacement still passes the live check.
        if not try_health(candidate):
            fail("candidate health unconfirmed during previous generation retirement")
        command(old, "stop")
        phase("completed")

    if state["phase"] == "recovering":
        worker_open(old, draining, deadline)
        # Keep the candidate serving until the previous slot is ready again.
        if not try_health(old):
            return result()
        remaining()
        worker_hold(candidate, reverse, False, standby)
        roles = acknowledged(candidate, reverse)
        if any(value != "acknowledged" for value in roles.values()):
            return result(roles=roles)
        command(candidate, "stop")
        phase("restored")

    return result()

# AGT-5032: retention follows live readers and rollback evidence, not a fixed number
# of deploy generations. Deploy 77 evicted a generation that older review workers still read.
CATALOG_ENTRY_POINTS = {"studio": "OrchestratorApi.dll", "gate": "OrchestratorApi.dll", "runner": "agent-host.dll"}
CATALOG_READER_ROLES = ("studio", "task-server", "runner", "gate")
# RuntimeAssetPublication refuses to extract archives beyond these limits.
CATALOG_MAX_ENTRIES = 20000
CATALOG_MAX_BYTES = 2 * 1024 * 1024 * 1024


def catalog_key(record):
    return [record.get("role"), record.get("release"), record.get("revision"), record.get("integrity")]


def write_catalog_file(path, value):
    descriptor, temporary = tempfile.mkstemp(prefix=f".{path.name}-", dir=path.parent)
    try:
        with os.fdopen(descriptor, "w") as stream:
            json.dump(value, stream, indent=2)
            stream.write("\n")
            stream.flush()
            os.fsync(stream.fileno())
        os.chmod(temporary, 0o644)
        os.replace(temporary, path)
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def release_zip(source, root, role, prefix=""):
    """Deterministic zip of a release tar's regular files. Returns its name, digest and small identity files."""
    identity = {}
    descriptor, temporary = tempfile.mkstemp(prefix=".archive-", suffix=".zip", dir=root)
    os.close(descriptor)
    try:
        with tarfile.open(source) as stream:
            entries = []
            for member in stream.getmembers():
                name = member.name.removeprefix("./")
                if not member.isfile() or not name.startswith(prefix):
                    continue
                name = name[len(prefix):]
                if not name or name.startswith("/") or ".." in name.split("/"):
                    fail(f"runtime compatibility catalog: the {role} release has an unsafe path {member.name}")
                entries.append((name, member))
            entries.sort(key=lambda entry: entry[0])
            if len(entries) > CATALOG_MAX_ENTRIES or sum(member.size for _, member in entries) > CATALOG_MAX_BYTES:
                fail(f"runtime compatibility catalog: the {role} release exceeds the publication extraction limit")
            if CATALOG_ENTRY_POINTS[role] not in (name for name, _ in entries):
                fail(f"runtime compatibility catalog: the {role} release lacks {CATALOG_ENTRY_POINTS[role]}")
            with zipfile.ZipFile(temporary, "w", zipfile.ZIP_DEFLATED) as archive:
                for name, member in entries:
                    info = zipfile.ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
                    info.compress_type = zipfile.ZIP_DEFLATED
                    info.external_attr = (0o755 if member.mode & 0o111 else 0o644) << 16
                    with stream.extractfile(member) as content, archive.open(info, "w") as target:
                        shutil.copyfileobj(content, target)
                    if name in ("build-manifest.json", "RELEASE-SHA", "version-facts.json"):
                        with stream.extractfile(member) as content:
                            identity[name] = content.read(64 * 1024)
        sha256 = digest(temporary)
        name = f"{sha256}.zip"
        os.chmod(temporary, 0o644)
        os.replace(temporary, Path(root) / name)
        return name, sha256, identity
    finally:
        if os.path.exists(temporary):
            os.unlink(temporary)


def studio_release(image, scratch):
    """The API image's /app as a tar, read without starting the container."""
    container = run(["docker", "create", "--pull=never", image])
    try:
        path = Path(scratch) / "studio.tar"
        with path.open("wb") as stream:
            copied = subprocess.run(["docker", "cp", f"{container}:/app", "-"], stdout=stream,
                                    stderr=subprocess.PIPE, timeout=600)
        if copied.returncode:
            fail(f"docker cp exited {copied.returncode}: {copied.stderr.decode(errors='replace').strip()}")
        return path
    finally:
        run(["docker", "rm", container])


def studio_identity(files, image_revision):
    """The release, revision and integrity StudioRuntimeReaders reports for this image.

    Mirrors BuildIdentity.Load and PublishedArtifactSha.Load: an image without a
    build manifest reports the legacy identity "untagged" with its source revision.
    """
    marker = files.get("RELEASE-SHA", b"").decode("utf-8", errors="replace").strip()
    published = marker if re.fullmatch(r"[0-9a-fA-F]{40}", marker) else None
    if "build-manifest.json" not in files:
        return "untagged", published or image_revision, None
    manifest = {key.lower(): value for key, value in json.loads(files["build-manifest.json"]).items()}
    if manifest.get("legacy") is True:
        return manifest.get("tag"), published or manifest.get("commit"), None
    if manifest.get("dirty") is True:
        fail("runtime compatibility catalog: the studio image is a dirty build and reports no revision")
    return manifest.get("tag"), published or manifest.get("commit"), manifest.get("integrity")


def known_reader(reader):
    """A reader publication can resolve: RuntimeAssetPublication.HasReleaseIdentity."""
    release, revision = reader.get("release"), reader.get("revision")
    return isinstance(release, str) and bool(release.strip()) \
        and isinstance(revision, str) and re.fullmatch(r"[0-9a-fA-F]{7,64}", revision) is not None


def reader_matches(record, reader):
    """The catalog rows publication resolves for a reader: RuntimeAssetPublication.Matches."""
    revision = record.get("revision")
    return record.get("role") == reader.get("role") and record.get("release") == reader.get("release") \
        and isinstance(revision, str) and re.fullmatch(r"[0-9a-fA-F]{40,64}", revision) is not None \
        and revision.lower().startswith(reader["revision"].lower()) \
        and (reader.get("integrity") is None or record.get("integrity") == reader["integrity"])


def archive_resolves(root, record, checked):
    """True when the record's archive exists below the catalog and has the recorded SHA-256."""
    name, sha256 = record.get("archive"), record.get("sha256")
    if not isinstance(name, str) or not name or Path(name).name != name \
            or not isinstance(sha256, str) or not re.fullmatch(r"[0-9a-fA-F]{64}", sha256):
        return False
    if name not in checked:
        path = root / name
        checked[name] = digest(path) if path.is_file() else None
    return checked[name] == sha256.lower()


def add_generation(history, owner, metadata, records):
    """Adds records to this deploy's generation. A retry or a later write of the same deploy adds nothing twice."""
    generations = [dict(item, records=list(item["records"])) for item in history]
    own = next((item for item in generations if item.get("owner") == owner), None)
    if own is None:
        own = {"owner": owner, "records": []}
        generations.append(own)
    own.update(metadata)
    for record in records:
        if catalog_key(record) not in own["records"]:
            own["records"].append(catalog_key(record))
    return generations


def plan_retention(root, catalog, generations, owner, retention):
    """Decides which deploy generations a checked retirement may prune (AGT-5032).

    A generation stays while it is the candidate, the intended rollback, or holds a
    record a live reader resolves to. Anything uncertain (an unknown reader, a reader
    without exactly one record, a rollback without its generation, or a needed archive
    whose bytes do not resolve) holds retirement, so nothing is pruned.
    """
    def name(item):
        return json.dumps(item)

    held, observed, live = [], [], set()
    for reader in retention["cohort"]:
        entry = {key: reader.get(key) for key in ("role", "instance", "release", "revision", "integrity", "source")}
        matches = [record for record in catalog if reader_matches(record, reader)] if known_reader(reader) else []
        live.update(name(catalog_key(record)) for record in matches)
        if not known_reader(reader):
            held.append(f"{reader['role']} reader {reader['instance']} reports no release identity")
        elif len(matches) != 1:
            held.append(f"{reader['role']} {reader['release']} ({reader['revision']}) of {reader['instance']} "
                        f"matches {len(matches)} catalog records")
        observed.append({**entry, "archive": matches[0]["archive"] if len(matches) == 1 else None,
                         "resolved": len(matches) == 1})
    target = retention.get("rollback") or {}
    earlier = [item for item in generations if item.get("owner") != owner]
    exact = [item for item in earlier if target.get("commit") and item.get("commit") == target["commit"]
             and item.get("apiDigest") == target.get("apiDigest")]
    rollback = exact[-1] if exact else None
    if rollback is None and earlier and "commit" not in earlier[-1]:
        # Generations written before AGT-5032 carry no release identity: the newest one is the rollback.
        rollback = earlier[-1]
    if rollback is None and earlier:
        held.append(f"the rollback release {target.get('commit')} has no catalog generation")
    reasons = {}
    for item in generations:
        keys = {name(key) for key in item["records"]}
        if item.get("owner") == owner:
            reasons[item["owner"]] = "candidate"
        elif item is rollback:
            reasons[item["owner"]] = "rollback"
        elif keys & live:
            reasons[item["owner"]] = "live"
    needed = live | {name(key) for item in generations if item["owner"] in reasons
                     and reasons[item["owner"]] in ("candidate", "rollback") for key in item["records"]}
    present = {name(catalog_key(record)) for record in catalog}
    checked = {}
    for record in catalog:
        if name(catalog_key(record)) in needed and not archive_resolves(root, record, checked):
            held.append(f"the archive {record.get('archive')} of {record.get('role')} {record.get('release')} "
                        "does not resolve")
    if rollback is not None:
        missing = [key for key in rollback["records"] if name(key) not in present]
        if missing:
            held.append(f"the rollback generation lacks {len(missing)} catalog record(s)")
    retired = [] if held else [item for item in generations if item["owner"] not in reasons]
    kept = {name(key) for item in generations if item["owner"] in reasons for key in item["records"]}
    prunable = {name(key) for item in retired for key in item["records"]} - kept - live
    report = {
        "status": "held" if held else "applied", "held": held, "observedReaders": observed,
        "rollback": None if rollback is None else {
            "owner": rollback["owner"], "commit": rollback.get("commit"), "apiDigest": rollback.get("apiDigest"),
            "artifacts": [{"role": record["role"], "release": record["release"], "archive": record.get("archive")}
                          for record in catalog if catalog_key(record) in rollback["records"]]},
        "retained": [{"owner": item["owner"], "commit": item.get("commit"), "reason": reasons[item["owner"]]}
                     for item in generations if item["owner"] in reasons],
        "retired": [{"owner": item["owner"], "commit": item.get("commit")} for item in retired],
    }
    return prunable, {item["owner"] for item in retired}, report


def candidate_blockers(cohort, studio, commit):
    """Readers of this candidate that publication could not resolve. They keep its admission closed."""
    blockers = []
    studios = [reader for reader in cohort if reader.get("role") == "studio"]
    if not studios or not all(known_reader(reader) and reader_matches(studio, reader) for reader in studios):
        blockers.append("the reader cohort does not come from this installation's candidate Studio "
                        f"{studio['release']} ({studio['revision']})")
    for reader in cohort:
        if reader.get("role") in ("runner", "gate") and known_reader(reader) \
                and commit.startswith(reader["revision"].lower()) and not reader["resolved"]:
            blockers.append(f"candidate {reader['role']} {reader['release']} of {reader['instance']} has no catalog record")
    return blockers


def runtime_catalog(host, config, spec, archives):
    """Writes the catalog records and archives of the reader releases a deploy installed (AGT-4758).

    With a `retention` object it also retires generations no live reader, rollback
    or candidate needs and prunes their records and archives (AGT-5032).
    """
    owner, commit, image = spec["owner"], spec["commit"], spec["apiImage"]
    if not re.fullmatch(r"[0-9a-f]{32}", owner) or not re.fullmatch(r"[0-9a-f]{40}", commit):
        fail("runtime compatibility catalog needs the deploy owner and exact commit")
    if not re.fullmatch(re.escape(config["images"]["api"]) + r"@sha256:[0-9a-f]{64}", image):
        fail("runtime compatibility catalog needs the pinned candidate API image")
    installation = spec.get("installation")
    if installation is not None and (not isinstance(installation, str) or not installation):
        fail("runtime compatibility catalog needs a named installation")
    retention = spec.get("retention")
    if retention is not None:
        cohort = retention.get("cohort") if isinstance(retention, dict) else None
        if installation is None or not isinstance(cohort, list) or not all(
                isinstance(reader, dict) and reader.get("role") in CATALOG_READER_ROLES
                and isinstance(reader.get("instance"), str) and type(reader.get("resolved")) is bool
                and all(reader.get(key) is None or isinstance(reader[key], str)
                        for key in ("release", "revision", "integrity")) for reader in cohort):
            fail("runtime compatibility retention needs the installation and the observed reader cohort")
    data = Path(env_read(host["envFile"]).get("STUDIO_DATA_DIR", ""))
    if not data.is_absolute():
        fail("runtime compatibility catalog needs an absolute STUDIO_DATA_DIR")
    for reader in spec["readers"]:
        if reader.get("role") not in ("gate", "runner") or reader.get("archive") not in archives:
            fail("runtime compatibility catalog has an unknown reader")
        if not isinstance(reader.get("release"), str) or not reader["release"].strip():
            fail(f"runtime compatibility catalog cannot write a {reader['role']} record: its release is unknown")
    root = data / CATALOG_DIRECTORY
    root.mkdir(mode=0o755, exist_ok=True)
    for path, expected in archives.values():
        if digest(path) != expected:
            fail("transferred release digest mismatch")
    with (root / ".catalog.lock").open("a") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            fail("another runtime compatibility catalog update is in progress")
        catalog_path, history_path = root / "catalog.json", root / "deploy-generations.json"
        try:
            existing = json.loads(catalog_path.read_text()) if catalog_path.exists() else []
            history = json.loads(history_path.read_text()) if history_path.exists() else []
        except ValueError:
            fail("runtime compatibility catalog is unreadable; rebuild it by hand before deploying")
        if not isinstance(existing, list) or not isinstance(history, list) \
                or not all(isinstance(record, dict) for record in existing) \
                or not all(isinstance(item, dict) and isinstance(item.get("owner"), str)
                           and isinstance(item.get("records"), list) for item in history):
            fail("runtime compatibility catalog is unreadable; rebuild it by hand before deploying")
        foreign = {item["installation"] for item in history if item.get("installation") not in (None, installation)}
        if installation is not None and foreign:
            fail(f"runtime compatibility catalog belongs to installation {sorted(foreign)[0]}, not {installation}")

        records = []
        with tempfile.TemporaryDirectory(prefix="networked-catalog-") as scratch:
            source = studio_release(image, scratch)
            name, sha256, files = release_zip(source, root, "studio", "app/")
            release, revision, integrity = studio_identity(
                files, run(["docker", "image", "inspect", "--format", IMAGE_REVISION, image]))
            records.append({"role": "studio", "release": release, "revision": revision, "integrity": integrity,
                            "archive": name, "sha256": sha256, "entryPoint": CATALOG_ENTRY_POINTS["studio"]})
        converted = {}
        for reader in spec["readers"]:
            role, release = reader["role"], reader["release"]
            if reader["archive"] not in converted:
                converted[reader["archive"]] = release_zip(archives[reader["archive"]][0], root, role)[:2]
            name, sha256 = converted[reader["archive"]]
            records.append({"role": role, "release": release, "revision": commit,
                            "integrity": reader.get("integrity"), "archive": name, "sha256": sha256,
                            "entryPoint": CATALOG_ENTRY_POINTS[role]})
        studio = records[0]
        if not isinstance(studio["release"], str) or not studio["release"].strip() \
                or not isinstance(studio["revision"], str) \
                or not re.fullmatch(r"[0-9a-fA-F]{40,64}", studio["revision"]):
            fail("runtime compatibility catalog cannot write a studio record: its release or full revision is unknown")
        unique = list({json.dumps(catalog_key(record)): record for record in records}.values())
        added = {json.dumps(catalog_key(record)) for record in unique}
        # Candidate records are additive: a same-identity row is replaced, nothing else changes here.
        catalog = [record for record in existing if json.dumps(catalog_key(record)) not in added] + unique
        metadata = {"commit": commit, "apiDigest": image.rsplit("@sha256:", 1)[1]}
        if installation is not None:
            metadata["installation"] = installation
        generations = add_generation(history, owner, metadata, unique)
        checked = {}
        if not all(archive_resolves(root, record, checked) for record in unique):
            fail("runtime compatibility catalog cannot verify the candidate archives it wrote")
        report, blockers, prunable, retired = None, [], set(), set()
        if retention is not None:
            cohort = [dict(reader, resolved=known_reader(reader) and sum(
                reader_matches(record, reader) for record in catalog) == 1) for reader in retention["cohort"]]
            blockers = candidate_blockers(cohort, studio, commit)
            prunable, retired, report = plan_retention(root, catalog, generations, owner,
                                                       {**retention, "cohort": cohort})
            if blockers:
                report.update(status="held", held=report["held"] + blockers, retired=[])
                prunable, retired = set(), set()
        pruned = [record for record in catalog if json.dumps(catalog_key(record)) in prunable]
        catalog = [record for record in catalog if json.dumps(catalog_key(record)) not in prunable]
        # The catalog never names a missing archive: archives first, then the catalog,
        # then the generations, and only after a checked retirement removal of archives no record names.
        write_catalog_file(catalog_path, catalog)
        write_catalog_file(history_path, [item for item in generations if item["owner"] not in retired])
        removed = []
        if report is not None and report["status"] == "applied":
            referenced = {record.get("archive") for record in catalog}
            for path in root.iterdir():
                if re.fullmatch(r"[0-9a-f]{64}\.zip", path.name) and path.name not in referenced:
                    path.unlink()
                    removed.append(path.name)
        if blockers:
            fail("runtime compatibility catalog wrote the candidate records and pruned nothing, but admission "
                 "stays closed: " + "; ".join(blockers))
    return {"records": unique, "pruned": pruned, "removedArchives": sorted(removed),
            "catalogSha256": digest(catalog_path), "retention": report}


def main(request):
    action = request["action"]
    host = request["host"]
    fields = request["fields"]
    config = request["settings"]
    commit = fields[-1] if fields else None
    if action == "snapshot":
        role = host["role"]
        if role == "server":
            return {"value": server_snapshot(host, config)}
        if config.get("workerRollout"):
            slot = host["workerGenerations"]["previous"]
            if not worker_healthy(slot, time.time() + 20):
                fail("worker snapshot requires a healthy previous generation")
            return {"value": {"workerGeneration": slot["id"], "commit": slot["commit"],
                              "roles": sorted(slot["controls"])}}
        if role == "engine":
            container = running_compose_service(host["engineComposeProject"], "orchestrator-engine")
            return {"value": {"engineVersion": previous_worker_image(host, config, container)}}
        if role == "gate":
            return {"value": {"workerPath": str(Path(host["gateCurrent"]).resolve())}}
        if role == "coding":
            return {"value": {"agentHostRelease": str(Path(host["runnerCurrent"]).resolve())}}
        if role == "review":
            images = {previous_worker_image(host, config, compose_ps(host["reviewComposeDir"],
                       host["reviewEnvFile"], service)) for service in host["reviewServices"]}
            if len(images) != 1:
                fail("review snapshot needs one running image shared by all review services")
            return {"value": {"agentHostRelease": str(Path(host["runnerCurrent"]).resolve()),
                              "image": images.pop()}}
    if action == "prepare_images":
        return prepare_images(host, config, json.loads(fields[0]))
    if action == "worker_roll":
        return worker_roll(host, config, json.loads(fields[0]))
    if action == "drain":
        check_command(host, "admissionDrainCommand")
        return {"drained": True}
    if action == "resume":
        check_command(host, "admissionResumeCommand")
        return {"admitting": True}
    if action == "gate_publish":
        archive, original, expected, commit = fields
        destination = install_archive(archive, expected, host["gateReleaseRoot"], commit)
        if not (destination / "OrchestratorApi.dll").is_file():
            fail("gate worker release lacks OrchestratorApi.dll")
        replace_link(host["gateCurrent"], destination)
        return {"commit": commit, "artifactRef": original, "release": destination.name,
                "workerPath": str(Path(host["gateCurrent"]).resolve() / "OrchestratorApi.dll")}
    if action == "gate_verify":
        archive, expected, commit = fields
        current = Path(host["gateCurrent"]).resolve()
        if digest(archive) != expected or not current.is_dir() or installed_commit(current) != commit:
            fail("gate worker verification failed")
        return {"sha256": expected}
    if action == "server_switch":
        api, web, worker, guard = fields
        fence = json.loads(guard)
        if (api, web, worker) != (fence["apiImage"], fence["webImage"], fence["workerPath"]):
            fail("switch inputs differ from the approved fence")
        if not host.get("gateSshHost") or not os.path.isabs(worker):
            fail("server switch needs a gate SSH host and absolute worker path")
        for key, image in (("api", api), ("web", web)):
            repository = registry_repository(config, config["images"][key])
            mirror_ref(repository, image)
            verify_image(IMAGE_REVISION, image, fence["commit"])

        if config.get("prodPromotion"):
            if set(fence.get("operationsImages", {})) != set(OPERATIONS_SERVICES):
                fail("PROD switch needs both exact operations images")
            for key, image in fence["operationsImages"].items():
                mirror_ref(registry_repository(config, config["images"][key]), image)
                verify_image(IMAGE_REVISION, image, fence["commit"])

        def check(env_file):
            require_no_foreign_lease(env_file, fence["owner"])
            if config.get("workerRollout"):
                data = Path(env_read(env_file).get("STUDIO_DATA_DIR", ""))
                if not data.is_absolute() or not (data / "workspace" / ".serving-authority").exists():
                    fail("worker overlap requires an initialized serving authority")
            if server_snapshot(host, config) != fence["previous"]:
                fail("live server differs from the approved rollback identity")
            if time.time() >= fence["deadlineUtc"]:
                fail("server health deadline expired before activation")

        switch_server(host, api, web, candidate_settings(host, fence), check)
        return {"switched": True}
    if action == "server_health":
        expected, guard = fields
        fence = json.loads(guard)
        if expected != fence["commit"]:
            fail("health target differs from the approved commit")
        return observe_candidate(host, fence)
    if action == "engine_switch":
        repository, _ = worker_repository(host, config)
        image = mirror_ref(repository, fields[0])
        verify_image(IMAGE_REVISION, image, fields[1])
        activate_worker_image(host["engineComposeDir"], host["engineEnvFile"],
                              {"ORCHESTRATOR_ENGINE_IMAGE_REF": image}, image, ["orchestrator-engine"])
        return {"switched": True}
    if action == "engine_health":
        expected = fields[0]
        container = compose_ps(host["engineComposeDir"], host["engineEnvFile"], "orchestrator-engine")
        revision = run(["docker", "inspect", "--format", '{{index .Config.Labels "org.opencontainers.image.revision"}}', container])
        if revision != expected:
            fail("engine running revision mismatch")
        if run(["docker", "inspect", "--format", "{{.State.Health.Status}}", container]) != "healthy":
            fail("engine container is not healthy")
        return {"healthy": True, "commit": expected}
    if action == "coding_install":
        archive, original, expected, commit = fields
        services = coding_services(host)
        incoming = Path(host["runnerIncoming"])
        if not re.fullmatch(r"[0-9a-f]{64}", expected) or digest(archive) != expected:
            fail("transferred coding release digest mismatch")
        release_id = f"{commit[:12]}-{expected[:12]}"
        if incoming.exists() and any(incoming.iterdir()):
            marker = incoming / "COMMIT"
            identity = incoming / "release-id"
            if marker.is_file() and identity.is_file():
                if marker.read_text().strip() != commit or identity.read_text().strip() != release_id:
                    fail("runner incoming directory contains another release")
            else:
                # Recover an extraction interrupted by the previous direct-write flow.
                for entry in incoming.iterdir():
                    if entry.is_dir() and not entry.is_symlink():
                        shutil.rmtree(entry)
                    else:
                        entry.unlink()
        if not incoming.exists() or not any(incoming.iterdir()):
            incoming.mkdir(exist_ok=True)
            with tarfile.open(archive) as stream:
                stream.extractall(incoming, filter="data")
            (incoming / "COMMIT").write_text(commit + "\n")
            (incoming / "release-id").write_text(release_id + "\n")
        if CODING_REVIEW_SERVICE in services:
            run(["sudo", "/usr/local/sbin/agent-runner-deploy", "--restart-review-drain"])
        else:
            run(["sudo", "/usr/local/sbin/agent-runner-deploy"])
        return {"installed": True, "releaseId": release_id}
    if action == "coding_health":
        expected = fields[0]
        if installed_commit(host["runnerCurrent"]) != expected:
            fail("coding release commit mismatch")
        require_active(coding_services(host))
        return {"healthy": True, "commit": expected}
    if action == "model_probe":
        probes = host.get("modelProbes")
        if not isinstance(probes, list) or not probes:
            fail("coding host needs modelProbes")
        for probe in probes:
            argv, marker = probe["argv"], probe["contains"]
            if not isinstance(argv, list) or not argv or not isinstance(marker, str) or not marker:
                fail("invalid model acceptance probe")
            if marker not in run(argv):
                fail("model acceptance probe did not return its marker")
        return {"accepted": True}
    if action == "review_copy":
        archive, original, expected, commit = fields
        install_archive(archive, expected, host["runnerReleaseRoot"], commit)
        return {"sha256": expected}
    if action == "runtime_catalog":
        spec, runner_archive, runner_sha, gate_archive, gate_sha = fields
        return runtime_catalog(host, config, json.loads(spec), {"agent_host": (runner_archive, runner_sha),
                                                                "gate_worker": (gate_archive, gate_sha)})
    if action == "review_idle":
        require_idle(host)
        return {"idle": True}
    if action == "review_recreate":
        image, plan, agent_sha, prior = fields
        repository, legacy = worker_repository(host, config)
        mirror_ref(repository, image)
        previous = mirror_ref(repository, json.loads(prior)["image"], legacy)
        verify_image(REVIEW_PLAN_LABEL, image, plan)
        release = Path(host["runnerReleaseRoot"]) / agent_sha
        if not release.is_dir():
            fail("review release is missing")
        check_command(host, "reviewDrainCommand")
        require_idle(host)
        activate_worker_image(host["reviewComposeDir"], host["reviewEnvFile"],
                              {"REVIEW_IMAGE_REF": image, "REVIEW_PREVIOUS_IMAGE_REF": previous},
                              image, host["reviewServices"])
        replace_link(host["runnerCurrent"], release)
        return {"recreated": True}
    if action == "review_verify":
        commit = fields[0]
        image = env_read(host["reviewEnvFile"])["REVIEW_IMAGE_REF"]
        plans = set()
        for service in host["reviewServices"]:
            container = compose_ps(host["reviewComposeDir"], host["reviewEnvFile"], service)
            revision = run(["docker", "inspect", "--format", '{{index .Config.Labels "org.opencontainers.image.revision"}}', container])
            plan = run(["docker", "inspect", "--format", REVIEW_PLAN_LABEL, container])
            if revision != commit:
                fail("review running revision mismatch")
            configured_image = run(["docker", "inspect", "--format", "{{.Config.Image}}", container])
            if configured_image != image:
                fail("review container image differs from pinned image")
            if run(["docker", "inspect", "--format", "{{.State.Health.Status}}", container]) != "healthy":
                fail("review container is not healthy")
            plans.add(plan)
        if len(plans) != 1:
            fail("review containers use different plans")
        previous = env_read(host["reviewEnvFile"]).get("REVIEW_PREVIOUS_IMAGE_REF")
        removed = prune_review_images(host["reviewImageRepository"], image, previous)
        return {"commit": commit, "planDigest": plans.pop(), "imageRef": image,
                "removedImages": removed}
    if action.startswith("rollback_"):
        previous = json.loads(fields[0])
        role = action.removeprefix("rollback_")
        if role == "review":
            repository, legacy = worker_repository(host, config)
            image = mirror_ref(repository, previous["image"], legacy)
            stage_image(image)
            release = Path(previous["agentHostRelease"])
            if not release.is_dir() or not release.is_relative_to(host["runnerReleaseRoot"]):
                fail("review rollback release is outside the release root or missing")
            check_command(host, "reviewDrainCommand")
            require_idle(host)
            activate_worker_image(host["reviewComposeDir"], host["reviewEnvFile"],
                                  {"REVIEW_IMAGE_REF": image}, image, host["reviewServices"])
            require_idle(host)
            for service in host["reviewServices"]:
                container = compose_ps(host["reviewComposeDir"], host["reviewEnvFile"], service)
                if run(["docker", "inspect", "--format", "{{.Config.Image}}", container]) != image:
                    fail("review rollback image mismatch")
                if run(["docker", "inspect", "--format", "{{.State.Health.Status}}", container]) != "healthy":
                    fail("review rollback container is not healthy")
            replace_link(host["runnerCurrent"], release)
        elif role == "coding":
            release = Path(previous["agentHostRelease"])
            if not release.is_dir() or not release.is_relative_to(host["runnerReleaseRoot"]):
                fail("coding rollback release is outside the release root")
            services = coding_services(host)
            run(["sudo", "ln", "-sfnT", str(release), host["runnerCurrent"]])
            if CODING_REVIEW_SERVICE in services:
                run(["sudo", "/usr/local/sbin/agent-runner-deploy", "restart-review"])
            run(["sudo", "systemctl", "restart", "agent-runner.service"])
            require_active(services)
        elif role == "server":
            fence = json.loads(fields[1])
            if fence["previous"] != previous:
                fail("rollback differs from the approved snapshot")
            return restore_server(host, config, fence)
        elif role == "engine":
            repository, legacy = worker_repository(host, config)
            image = mirror_ref(repository, previous["engineVersion"], legacy)
            stage_image(image)
            activate_worker_image(host["engineComposeDir"], host["engineEnvFile"],
                                  {"ORCHESTRATOR_ENGINE_IMAGE_REF": image}, image, ["orchestrator-engine"])
            container = compose_ps(host["engineComposeDir"], host["engineEnvFile"], "orchestrator-engine")
            if run(["docker", "inspect", "--format", "{{.Config.Image}}", container]) != image:
                fail("engine rollback image mismatch")
            if run(["docker", "inspect", "--format", "{{.State.Health.Status}}", container]) != "healthy":
                fail("engine rollback container is not healthy")
        elif role == "gate":
            replace_link(host["gateCurrent"], previous["workerPath"])
            if not Path(host["gateCurrent"]).resolve().is_dir():
                fail("gate rollback target missing")
        return {"restored": True}
    fail(f"unknown action: {action}")


if __name__ == "__main__":
    try:
        print(json.dumps(main(json.load(sys.stdin)), separators=(",", ":")))
    except (RuntimeError, OSError, ValueError, KeyError, IndexError, TypeError, subprocess.TimeoutExpired) as error:
        print(f"remote-host: {error}", file=sys.stderr)
        sys.exit(1)
