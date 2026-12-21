"""Read-only admission and one-time OCI build for DEV delivery."""

import hashlib
import json
import os
from pathlib import Path
import re
import tempfile
from urllib import error, parse, request

import deploy_tools as tools
from deploy_tools import ScriptError, release_images as images
import rehearsal_receipts as proof
from dev_observations import NoRedirect, read_owner_token

DOCKERFILES = {
    "api": "backend/Dockerfile",
    "web": "frontend/Dockerfile",
    "operations-server": "operations-server/Dockerfile",
    "operations-agent": "operations-agent/Dockerfile",
    "runner": "runner/Dockerfile",
}
LABEL_RECIPE = "org.agent-studio.recipe"
LABEL_SOURCE = "org.opencontainers.image.revision"


def source_api(config, path):
    origin = config["integrationOrigin"]
    url = parse.urlsplit(origin)
    proof.require(url.scheme == "https" and url.netloc and not url.username
                  and not url.path and not url.query and not url.fragment,
                  "integration origin must be an HTTPS origin")
    headers = {"Authorization": "Bearer " + read_owner_token(config["integrationTokenFile"], "integration")}
    opener = request.build_opener(request.ProxyHandler({}), NoRedirect())
    try:
        with opener.open(request.Request(origin + path, headers=headers), timeout=30) as response:
            return json.load(response)
    except (OSError, ValueError, error.HTTPError):
        raise ScriptError("durable integration evidence unavailable") from None


def git(repo, *args, check=True, env=None, timeout=120):
    return tools.run(["git", "-C", str(repo), *args], check=check,
                     env=dict(env or os.environ, GIT_TERMINAL_PROMPT="0"), timeout=timeout)


def source_tip(config):
    repo = config["sourceRepository"]
    # This checkout is a dedicated read-only full-history mirror of the product.
    proof.require(git(repo, "remote", "get-url", "origin").stdout.strip() == config["sourceUrl"],
                  "source mirror origin differs from the configured product repository")
    git(repo, "fetch", "--no-tags", "origin", "refs/heads/develop:refs/remotes/origin/develop")
    return git(repo, "rev-parse", "refs/remotes/origin/develop").stdout.strip()


def snapshot(config):
    tip = source_tip(config)
    project = config["integrationProject"]
    runs = source_api(config, "/api/projects/" + parse.quote(project, safe="") + "/post-merge-runs")
    states = source_api(config, "/api/develop-states")
    state = next((row for row in states if row["project"] == project), None)
    proof.require(state is not None, "integration project is missing or inaccessible")
    proof.require(source_tip(config) == tip and proof.sha(tip), "develop moved during evidence collection")
    return tip, runs, state


def wave_fact(verdict, tip):
    return {"commit": verdict["tipSha"], "runId": verdict["id"], "observedAt": proof.now(),
            "runStartedAt": verdict["startedAtUtc"], "kind": verdict["kind"], "observedDevelopSha": tip}


def exact_green(tip, runs, state):
    if state["developState"] != "green" or state.get("lineStop") or state["lastGreenSha"] != tip:
        return None
    # The summaries are newest first. A skipped duplicate is no new verdict.
    verdict = next((row for row in runs if row["tipSha"] == tip and row["status"] != "skipped"), None)
    if verdict and verdict["status"] == "green":
        return wave_fact(verdict, tip)
    return None


def eligible_wave(config):
    """Only a measured terminal green at the actual durable develop head can switch."""
    return exact_green(*snapshot(config))


def ancestor(config, older, newer):
    result = git(config["sourceRepository"], "merge-base", "--is-ancestor", older, newer, check=False)
    proof.require(result.returncode in (0, 1), "source ancestry unavailable")
    return result.returncode == 0


def file_digest(path):
    with Path(path).open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def build_manifest(config, checkout, release, directory):
    # The release generator validates both dependency identities against the
    # exact source lockfiles. The operator supplies verified registry provenance.
    path = directory / "build-manifest.json"
    if not path.exists():
        identities = proof.read(config["artifactIdentitiesFile"])
        backend_lock = proof.read(checkout / "backend/packages.lock.json")
        frontend_lock = proof.read(checkout / "frontend/package-lock.json")
        runner_versions = {framework["CodingAgentRunner"]["resolved"]
                           for framework in backend_lock["dependencies"].values() if "CodingAgentRunner" in framework}
        proof.require(len(runner_versions) == 1, "candidate must lock one CodingAgentRunner version")
        versions = {"car": next(iter(runner_versions)),
                    "cac": frontend_lock["packages"]["node_modules/coding-agent-chat"]["version"]}
        git(checkout, "-c", "tag.gpgSign=false", "tag", release)
        arguments = []
        for prefix in ("car", "cac"):
            for field in ("version", "tag", "commit", "integrity"):
                arguments.append(f"--{prefix}-{field}={identities[prefix][versions[prefix]][field]}")
        generated = checkout.parent / "build-manifest.json"
        tools.run(["node", str(tools.REPOSITORY / "scripts/release/generate-build-manifest.mjs"),
                   f"--root={checkout}", f"--tag={release}", f"--version={release[1:]}",
                   f"--output={generated}", *arguments], timeout=30)
        # A terminated generator leaves only disposable scratch.
        images.write_atomically(path, generated.read_text())
    manifest = proof.read(path)
    proof.require(manifest["commit"] == git(checkout, "rev-parse", "HEAD").stdout.strip()
                  and manifest["tag"] == release and manifest["dirty"] is False,
                  "saved build manifest does not describe the candidate")
    # The source checkout is disposable and clean until this generated build input.
    (checkout / "build-manifest.json").write_bytes(path.read_bytes())


def registry_labels(reference, environment):
    result = tools.run([*tools.tool("REGCTL", "regctl"), "image", "config", reference,
                        "--format", "{{json .Config.Labels}}"], env=environment, timeout=60)
    return json.loads(result.stdout)


def make_candidate(config, directory, wave):
    """Resume image publication without building an already published image."""
    commit = wave["commit"]
    progress_path = directory / "build.json"
    progress = proof.read(progress_path) if progress_path.exists() else {"startedAt": proof.now(), "images": {}}
    proof.write(progress_path, progress)
    tools.check_credential("studio-release-builder")
    with tempfile.TemporaryDirectory(prefix="studio-dev-build-") as scratch:
        checkout = Path(scratch) / "source"
        tools.run(["git", "clone", "--quiet", "--no-hardlinks", "--no-checkout",
                   config["sourceRepository"], str(checkout)], timeout=180)
        git(checkout, "checkout", "--quiet", "--detach", commit)
        version = (checkout / "VERSION").read_text().strip()
        proof.require(re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version) is not None, "invalid source VERSION")
        release = f"v{version}-dev.sha{commit}"
        # Hash the complete exact source archive before generating build inputs.
        archive = Path(scratch) / "source.tar"
        git(checkout, "archive", "--format=tar", f"--output={archive}", commit)
        source_digest = file_digest(archive)
        build_manifest(config, checkout, release, directory)
        recipe = {
            "platform": config["platform"], "version": release[1:], "commit": commit,
            "sourceSha256": source_digest,
            "buildManifestSha256": file_digest(directory / "build-manifest.json"),
            "dockerfiles": {key: {"path": name, "sha256": file_digest(checkout / name)}
                            for key, name in DOCKERFILES.items()},
            "buildOptions": ["buildx", "build", "--push", "--provenance=false", "--sbom=false",
                             "--platform", config["platform"]],
            "buildArgs": {"VERSION": release[1:], "SHA": commit},
            "context": ".",
        }
        recipe_digest = proof.digest(recipe)
        if "recipeSha256" in progress:
            proof.require(progress["recipeSha256"] == recipe_digest, "candidate build recipe changed during retry")
        progress.update(recipeSha256=recipe_digest, recipe=recipe)
        progress.pop("retryAfter", None)
        progress.pop("lastError", None)
        proof.write(progress_path, progress)
        docker_config = Path(scratch) / "docker"
        docker_config.mkdir(mode=0o700)
        environment = dict(os.environ, DOCKER_CONFIG=str(docker_config))
        # Never pass the DEV deploy key or integration token to the build process.
        environment.pop("STUDIO_ENV_REPO_KEY_FILE", None)
        token = Path(os.environ["STUDIO_REGISTRY_TOKEN_FILE"]).read_text().strip()
        docker = tools.tool("DOCKER", "docker")
        tools.run([*docker, "login", "ghcr.io", "--username",
                   os.environ.get("STUDIO_REGISTRY_USER", "studio-release-builder"), "--password-stdin"],
                  input_text=token, env=environment, timeout=60)
        labels = {LABEL_SOURCE: commit, LABEL_RECIPE: recipe_digest}
        for key, dockerfile in DOCKERFILES.items():
            repository = images.IMAGES[key][0]
            reference = f"{repository}:{release}"
            present = tools.registry_digest(reference, environment)
            saved = progress["images"].get(key)
            if saved:
                proof.require(present == saved["digest"], "previously published candidate digest changed or disappeared")
            if present is None:
                # Single builder lease and immutable registry tags fence retries.
                arguments = [argument for name, value in recipe["buildArgs"].items()
                             for argument in ("--build-arg", f"{name}={value}")]
                tools.run([*docker, *recipe["buildOptions"], "--file", dockerfile, "--tag", reference,
                           *arguments, "--label", f"{LABEL_SOURCE}={commit}", "--label", f"{LABEL_RECIPE}={recipe_digest}",
                           recipe["context"]],
                          cwd=checkout, env=environment, timeout=3600)
                present = tools.registry_digest(reference, environment)
            actual_labels = registry_labels(f"{repository}@{present}", environment) if present else {}
            proof.require(present and all(actual_labels.get(name) == value for name, value in labels.items()),
                          "published image does not attest the exact candidate recipe")
            progress["images"][key] = {"repository": repository, "digest": present}
            proof.write(progress_path, progress)
        record = images.validate({"schemaVersion": 1, "release": release, "commit": commit,
                                  "images": progress["images"]}, released=True)
        finished = proof.now()
        candidate = {"schemaVersion": 1, "wave": wave, "sourceSha256": source_digest,
                     "recipe": recipe, "recipeSha256": recipe_digest, "artifactSha256": proof.digest(record),
                     "buildStartedAt": progress["startedAt"], "availableAt": finished, "release": record}
        proof.write(directory / "release-images.json", record)
        proof.write(directory / "candidate.json", candidate)
        return candidate
