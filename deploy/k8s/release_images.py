#!/usr/bin/env python3
"""Release image digests of the Studio k8s package (AGT-5030).

record       Resolve the digests of the images a release built once and tagged
             with its release id, and write them as release-images.json.
check        Validate a release-images.json; --released refuses the
             checked-in unreleased record.
environment  Write the release record of one environment folder of the
             environment repository (clusters/<env>/studio/release.env).
             Committing that file is the deploy; reverting the commit is the
             rollback.

The format is documented in release-images.md next to this script.
"""

import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile

SCHEMA_VERSION = 1
REGISTRY = "ghcr.io/agent-orc"
# Image key -> (repository, release.env setting). These are the images of the
# networked Compose stack that the release builds, and the runner image of the
# DEV runner roles (AGT-5033): on k3s a worker release is that image by digest.
# The Compose edge (Caddy) is replaced by the cluster's ingress controller and
# is not a release image.
IMAGES = {
    "api": (f"{REGISTRY}/agent-studio-api", "STUDIO_API_DIGEST"),
    "web": (f"{REGISTRY}/agent-studio-web", "STUDIO_WEB_DIGEST"),
    "operations-server": (f"{REGISTRY}/agent-operations-server", "STUDIO_OPERATIONS_SERVER_DIGEST"),
    "operations-agent": (f"{REGISTRY}/agent-operations-agent", "STUDIO_OPERATIONS_AGENT_DIGEST"),
    "runner": (f"{REGISTRY}/agent-host", "STUDIO_RUNNER_DIGEST"),
}
UNRELEASED = "unreleased"
UNRELEASED_DIGEST = "sha256:" + "0" * 64
DIGEST = re.compile(r"sha256:[0-9a-f]{64}")
RELEASE = re.compile(r"v[0-9]+\.[0-9]+\.[0-9]+(?:-dev\.sha[0-9a-f]{40})?")
COMMIT = re.compile(r"[0-9a-f]{40}")
ENVIRONMENTS = ("dev", "prod")


class RecordError(Exception):
    pass


def valid_release_identity(release, commit):
    return (isinstance(release, str) and RELEASE.fullmatch(release) is not None
            and isinstance(commit, str) and COMMIT.fullmatch(commit) is not None
            and ("-dev.sha" not in release or release.split("-dev.sha", 1)[1] == commit))


def validate(record, released=False):
    """Returns the record when it matches the documented format, else raises."""
    if not isinstance(record, dict) or record.get("schemaVersion") != SCHEMA_VERSION:
        raise RecordError(f"schemaVersion must be {SCHEMA_VERSION}")
    if set(record) != {"schemaVersion", "release", "commit", "images"}:
        raise RecordError("expected exactly schemaVersion, release, commit and images")
    release, commit, images = record["release"], record["commit"], record["images"]
    if release == UNRELEASED:
        if released:
            raise RecordError("the unreleased record has no release digests; use the record of a release")
        if commit is not None:
            raise RecordError("the unreleased record has no commit")
    elif not (isinstance(release, str) and RELEASE.fullmatch(release)):
        raise RecordError("release must be a version, an exact-SHA DEV candidate, or 'unreleased'")
    elif not (isinstance(commit, str) and COMMIT.fullmatch(commit)):
        raise RecordError("commit must be the full lowercase SHA of the release")
    elif not valid_release_identity(release, commit):
        raise RecordError("DEV candidate release id must end in its exact commit SHA")
    if not isinstance(images, dict) or set(images) != set(IMAGES):
        raise RecordError(f"images must name exactly {', '.join(sorted(IMAGES))}")
    for key, (repository, _) in IMAGES.items():
        entry = images[key]
        if not isinstance(entry, dict) or set(entry) != {"repository", "digest"}:
            raise RecordError(f"images.{key} needs exactly repository and digest")
        if entry["repository"] != repository:
            raise RecordError(f"images.{key}.repository must be {repository}")
        digest = entry["digest"]
        if not (isinstance(digest, str) and DIGEST.fullmatch(digest)):
            raise RecordError(f"images.{key}.digest must be sha256:<64 lowercase hex>")
        if (release == UNRELEASED) != (digest == UNRELEASED_DIGEST):
            raise RecordError(f"images.{key}.digest: only the unreleased record carries the all-zero digest")
    return record


def load(path, released=False):
    try:
        record = json.loads(Path(path).read_text(encoding="utf-8"))
    except (OSError, ValueError) as error:
        raise RecordError(f"cannot read {path}: {error}") from None
    return validate(record, released)


def write_atomically(path, text):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    descriptor, temporary = tempfile.mkstemp(prefix=f".{path.name}-", dir=path.parent)
    try:
        with os.fdopen(descriptor, "w", encoding="utf-8") as stream:
            stream.write(text)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, path)
        if hasattr(os, "O_DIRECTORY"):
            parent = os.open(path.parent, os.O_RDONLY | os.O_DIRECTORY)
            try:
                os.fsync(parent)
            finally:
                os.close(parent)
    finally:
        Path(temporary).unlink(missing_ok=True)


def resolve_digest(reference):
    regctl = os.environ.get("REGCTL", "regctl")
    result = subprocess.run([regctl, "image", "digest", reference], capture_output=True, text=True)
    if result.returncode:
        raise RecordError(f"regctl could not resolve {reference}: {result.stderr.strip()}")
    digest = result.stdout.strip()
    if not DIGEST.fullmatch(digest):
        raise RecordError(f"invalid digest for {reference}: {digest!r}")
    return digest


def record(release, commit):
    images = {key: {"repository": repository, "digest": resolve_digest(f"{repository}:{release}")}
              for key, (repository, _) in IMAGES.items()}
    return validate({"schemaVersion": SCHEMA_VERSION, "release": release, "commit": commit, "images": images},
                    released=True)


def environment_record(record_, environment):
    validate(record_, released=True)
    lines = [
        f"# Studio release of the {environment} environment. Written by",
        "# deploy/k8s/release_images.py environment; commit it to deploy, revert it to roll back.",
        f"STUDIO_RELEASE={record_['release']}",
        f"STUDIO_COMMIT={record_['commit']}",
    ]
    lines += [f"{setting}={record_['images'][key]['digest']}" for key, (_, setting) in IMAGES.items()]
    return "\n".join(lines) + "\n"


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    record_command = commands.add_parser("record", help="resolve and write the digests of a release")
    record_command.add_argument("--release", required=True, help="release id or exact-SHA DEV candidate id")
    record_command.add_argument("--commit", required=True, help="full commit SHA of the release")
    record_command.add_argument("--output", required=True)
    check_command = commands.add_parser("check", help="validate a release-images.json")
    check_command.add_argument("file")
    check_command.add_argument("--released", action="store_true", help="refuse the unreleased record")
    environment_command = commands.add_parser("environment", help="write clusters/<env>/studio/release.env")
    environment_command.add_argument("file", help="release-images.json of the release to deploy")
    environment_command.add_argument("--environment", required=True, choices=ENVIRONMENTS)
    environment_command.add_argument("--output", required=True, help="path of release.env in the environment repository")
    args = parser.parse_args(argv)
    try:
        if args.command == "record":
            if not valid_release_identity(args.release, args.commit):
                raise RecordError("record needs a valid release id and its full lowercase commit SHA")
            write_atomically(args.output, json.dumps(record(args.release, args.commit), indent=2) + "\n")
            print(f"Recorded the {len(IMAGES)} release image digests of {args.release} in {args.output}.")
        elif args.command == "check":
            load(args.file, args.released)
            print(f"{args.file} is a valid release image record.")
        else:
            write_atomically(args.output, environment_record(load(args.file, released=True), args.environment))
            print(f"Wrote the {args.environment} release record to {args.output}.")
    except RecordError as error:
        print(f"release_images.py: {error}", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
