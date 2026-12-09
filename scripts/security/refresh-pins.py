#!/usr/bin/env python3
"""Refresh the documented GitHub action tags and registry tags in existing pins."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import json
from pathlib import Path
import re
import subprocess
from urllib.parse import quote, urlencode
from urllib.request import Request, urlopen


ACTION = re.compile(r"(\buses:\s+)([\w.-]+/[\w.-]+)([\w./-]*)@[a-f0-9]{40}(\s+#\s+)(v[\w.-]+)")
IMAGE = re.compile(r"(?<![\w@/])([\w./-]+:[\w.-]+)@sha256:[a-f0-9]{64}")
MANIFESTS = ", ".join((
    "application/vnd.oci.image.index.v1+json",
    "application/vnd.docker.distribution.manifest.list.v2+json",
    "application/vnd.oci.image.manifest.v1+json",
    "application/vnd.docker.distribution.manifest.v2+json",
))


def commit(reference):
    action, tag = reference
    with urlopen(f"https://api.github.com/repos/{action}/commits/{quote(tag, safe='')}", timeout=15) as result:
        sha = json.load(result)["sha"]
    if not re.fullmatch(r"[a-f0-9]{40}", sha):
        raise ValueError(f"{action} did not return a Git commit SHA")
    return sha


def image_digest(reference):
    name, tag = reference.rsplit(":", 1)
    headers = {"Accept": MANIFESTS}
    registry, _, repo = name.partition("/")
    if "." not in registry:
        registry = "registry-1.docker.io"
        repo = name if "/" in name else f"library/{name}"
        options = urlencode({"service": "registry.docker.io", "scope": f"repository:{repo}:pull"})
        with urlopen(f"https://auth.docker.io/token?{options}", timeout=15) as result:
            headers["Authorization"] = f"Bearer {json.load(result)['token']}"
    elif registry != "mcr.microsoft.com":
        raise ValueError(f"Configure a public registry resolver for {registry}")
    request = Request(f"https://{registry}/v2/{repo}/manifests/{tag}", headers=headers, method="HEAD")
    with urlopen(request, timeout=15) as result:
        digest = result.headers["Docker-Content-Digest"]
    if not digest or not re.fullmatch(r"sha256:[a-f0-9]{64}", digest):
        raise ValueError(f"{reference} did not return a manifest digest")
    return digest


def refresh(write):
    root = Path(__file__).resolve().parents[2]
    names = subprocess.check_output(
        ["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard"], cwd=root
    ).decode().split("\0")
    selected = {}
    actions, images = set(), set()
    for name in sorted(set(names)):
        path = root / name
        if not path.is_file() or path.is_symlink() or name.startswith("docs/"):
            continue
        workflow = (name.startswith(".github/workflows/") or path.name in ("action.yml", "action.yaml"))
        dockerfile = path.name == "Dockerfile" or path.name.endswith(".Dockerfile")
        compose = re.fullmatch(r"(?:docker-)?compose\.ya?ml", path.name)
        if not (workflow or dockerfile or compose):
            continue
        text = path.read_text()
        selected[name] = (text, workflow)
        if workflow:
            actions.update((match[2], match[5]) for match in ACTION.finditer(text))
        images.update(IMAGE.findall(text))
    actions, images = sorted(actions), sorted(images)
    with ThreadPoolExecutor(max_workers=8) as pool:
        action_pins = dict(zip(actions, pool.map(commit, actions)))
        image_pins = dict(zip(images, pool.map(image_digest, images)))

    def action_pin(match):
        return f"{match[1]}{match[2]}{match[3]}@{action_pins[match[2], match[5]]}{match[4]}{match[5]}"

    for name, (original, workflow) in selected.items():
        updated = ACTION.sub(action_pin, original) if workflow else original
        updated = IMAGE.sub(lambda item: f"{item[1]}@{image_pins[item[1]]}", updated)
        if original != updated:
            print(f"{'Updated' if write else 'Update available for'} {name}")
            if write:
                (root / name).write_text(updated)
    print(f"Resolved {len(actions)} action tags and {len(images)} image tags")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--write", action="store_true", help="Apply refreshes for review")
    refresh(parser.parse_args().write)
