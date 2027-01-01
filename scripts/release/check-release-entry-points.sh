#!/usr/bin/env bash
# Naming baseline (AGT-5002): checks that the executable, DLL, deps and
# runtimeconfig names recorded in release-entry-points.json match what
# `dotnet publish` produces for each release entry point, and that every
# recorded deploy consumer still names them. Rename cards run it before and
# after a project or assembly move.
#
#   scripts/release/check-release-entry-points.sh               publish and check
#   scripts/release/check-release-entry-points.sh --consumers-only
#
# The publish is framework-dependent (the layout api.sh, the Dockerfiles and
# the e2e fixtures launch). The release workflow publishes single files whose
# only output is the apphost, so the apphost names cover that layout too.
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
manifest="$root/scripts/release/release-entry-points.json"
mode=publish
case "${1:-}" in
  "") ;;
  --consumers-only) mode=consumers ;;
  *) echo "usage: $0 [--consumers-only]" >&2; exit 2 ;;
esac

out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT

python3 -I - "$root" "$manifest" "$out" "$mode" <<'PY'
import json, os, subprocess, sys

root, manifest, out, mode = sys.argv[1:5]
entries = json.load(open(manifest, encoding="utf-8"))["entryPoints"]
failures = []

for entry in entries:
    eid = entry["id"]
    name = entry["assemblyName"]
    expected = {
        "dll": name + ".dll",
        "deps": name + ".deps.json",
        "runtimeconfig": name + ".runtimeconfig.json",
        "apphost": name,
        "windowsApphost": name + ".exe",
    }
    for field, value in expected.items():
        if entry[field] != value:
            failures.append(f"{eid}: manifest {field} is {entry[field]!r}, assembly {name!r} implies {value!r}")

    for consumer in entry["consumers"]:
        path = os.path.join(root, consumer["path"])
        try:
            text = open(path, encoding="utf-8").read()
        except OSError as error:
            failures.append(f"{eid}: consumer {consumer['path']} unreadable ({error.strerror})")
            continue
        if consumer["name"] not in text:
            failures.append(f"{eid}: consumer {consumer['path']} no longer names {consumer['name']!r}")

    if mode != "publish":
        continue
    target = os.path.join(out, eid)
    publish = subprocess.run(
        ["dotnet", "publish", os.path.join(root, entry["project"]), "--configuration", "Release",
         "--no-restore", "--nologo", "-v:q", "-p:UseSharedCompilation=false", "--output", target],
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    if publish.returncode != 0:
        failures.append(f"{eid}: dotnet publish {entry['project']} failed:\n{publish.stdout[-4000:]}")
        continue
    apphost = entry["windowsApphost"] if os.name == "nt" else entry["apphost"]
    for published in (apphost, entry["dll"], entry["deps"], entry["runtimeconfig"]):
        if not os.path.isfile(os.path.join(target, published)):
            failures.append(f"{eid}: published output lacks {published}")
    deps = os.path.join(target, entry["deps"])
    if os.path.isfile(deps):
        libraries = json.load(open(deps, encoding="utf-8")).get("libraries", {})
        if not any(key.startswith(name + "/") for key in libraries):
            failures.append(f"{eid}: {entry['deps']} does not describe library {name}")
    print(f"{eid}: {entry['project']} -> {apphost}, {entry['dll']}, {entry['deps']}, {entry['runtimeconfig']}")

if failures:
    print("Release entry points differ from scripts/release/release-entry-points.json:", file=sys.stderr)
    for failure in failures:
        print("  " + failure, file=sys.stderr)
    sys.exit(1)
print(f"release entry points: {len(entries)} checked ({mode})")
PY
