"""Shared helpers of the DEV install scripts (AGT-5033).

publish-images, write-env and check-dev-isolation read the release record of
deploy/k8s/release_images.py and ask the authorization matrix of AGT-5031
(deploy/identities/authorization-matrix.mjs) which identity may do what. They
read credentials only from the files named by STUDIO_REGISTRY_TOKEN_FILE and
STUDIO_ENV_REPO_KEY_FILE, at run time.
"""

import json
import os
from pathlib import Path
import re
import shlex
import subprocess
import sys

SCRIPTS = Path(__file__).resolve().parent
PACKAGE = SCRIPTS.parent
REPOSITORY = PACKAGE.parents[1]
MATRIX_TOOL = REPOSITORY / "deploy/identities/authorization-matrix.mjs"
sys.path.insert(0, str(PACKAGE))

import release_images  # noqa: E402

RecordError = release_images.RecordError


class ScriptError(Exception):
    """A refusal or failure the script reports on one line and exits 1 for."""


def tool(variable, default):
    """A command named by an environment variable (tests substitute fakes), split like a shell word list."""
    return shlex.split(os.environ.get(variable) or default)


def run(argv, *, check=True, input_text=None, env=None, cwd=None, timeout=None):
    try:
        result = subprocess.run(argv, capture_output=True, text=True, input=input_text, env=env, cwd=cwd, timeout=timeout)
    except subprocess.TimeoutExpired:
        raise ScriptError(f"{argv[0]} exceeded its deadline") from None
    except FileNotFoundError:
        raise ScriptError(f"{argv[0]} is not installed or not on PATH") from None
    if check and result.returncode:
        detail = (result.stderr or result.stdout).strip().splitlines()
        raise ScriptError(f"{' '.join(argv[:3])} failed: {detail[-1] if detail else f'exit {result.returncode}'}")
    return result


def load_release(path, release):
    """The release record of release; refuses the unreleased record and another release's record."""
    record = release_images.load(path, released=True)
    if record["release"] != release:
        raise ScriptError(f"{path} is the record of {record['release']}, not of {release}")
    return record


def matrix(*args, check=True, matrix_file=None):
    argv = [*tool("STUDIO_NODE", "node"), str(MATRIX_TOOL), *args]
    if matrix_file:
        argv += ["--matrix", str(matrix_file)]
    return run(argv, check=check)


def check_credential(identity):
    """Refuses a credential file that is missing, shared with others or inside the repository."""
    result = matrix("credential", "--identity", identity, check=False)
    if result.returncode:
        raise ScriptError(f"credential of {identity}: {result.stderr.strip()}")


def authorize(identity, paths, matrix_file=None):
    """True when identity may write every path of the environment repository."""
    return matrix("authorize", "--identity", identity, "--paths", ",".join(paths),
                  check=False, matrix_file=matrix_file).returncode == 0


def dry_run_table(matrix_file=None):
    return json.loads(matrix("dry-run", "--json", check=False, matrix_file=matrix_file).stdout)


def main(body):
    """Runs body() and maps refusals to exit 1 with one line on stderr."""
    try:
        return body()
    except (ScriptError, RecordError) as error:
        print(f"{Path(sys.argv[0]).name}: {error}", file=sys.stderr)
        return 1


def registry_digest(reference, environment):
    """The digest the registry holds for reference, or None when the tag does not exist."""
    repository, tag = reference.rsplit(":", 1)
    tags = run([*tool("REGCTL", "regctl"), "tag", "ls", repository], env=environment, timeout=60).stdout.split()
    if tag not in tags:
        return None
    digest = run([*tool("REGCTL", "regctl"), "image", "digest", reference], env=environment, timeout=60).stdout.strip()
    if not release_images.DIGEST.fullmatch(digest):
        raise ScriptError(f"the registry answered {digest!r} for {reference}")
    return digest


def dev_git_environment():
    """Only the DEV deploy key may authenticate environment repository writes."""
    check_credential("studio-dev-deployer")
    key = os.environ["STUDIO_ENV_REPO_KEY_FILE"]
    return dict(os.environ, GIT_SSH_COMMAND=(
        f"ssh -i {shlex.quote(key)} -o IdentitiesOnly=yes -o IdentityAgent=none "
        "-o BatchMode=yes -o ConnectTimeout=15 -o ServerAliveInterval=10 -o ServerAliveCountMax=3"),
        GIT_TERMINAL_PROMPT="0")


def source_schema(repository, commit):
    """Read the supported attempt authority schema from the immutable source."""
    service = run(["git", "-C", str(repository), "show",
                   commit + ":backend/Features/Review/AttemptAuthorityService.cs"], timeout=30).stdout
    match = re.search(r"private const int CurrentSchemaVersion = (\d+);", service)
    if not match or int(match[1]) < 1:
        raise ScriptError("source attempt authority schema unavailable")
    return int(match[1])
