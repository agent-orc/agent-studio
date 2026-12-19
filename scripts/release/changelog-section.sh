#!/usr/bin/env bash
# Generated CHANGELOG.md section of one release (Owner decision E18, AGT-4788).
#
# Fetches the section the Studio generates from the release record
# (GET /api/projects/<project>/deploy/release-pages/<version>/changelog) and
# writes it to a file, inserts it into CHANGELOG.md, or both. Hand-written
# sections stay untouched: the section goes right above the newest released
# section (below [Unreleased]), and a section this script wrote before for
# the same release is replaced, never duplicated.

set -Eeuo pipefail

usage() {
  cat <<'EOF'
Usage:
  changelog-section.sh --project <name> --version <release version or id> [options]

Options:
  --out <file>          Write the generated section to <file>.
  --changelog <path>    Insert the section into <path> (for example CHANGELOG.md).
  --section-file <file> Use this section instead of asking the Studio (insert only).
  --wait <seconds>      How long to wait while the Studio compares the release commits (default 120).
  -h, --help            Show this help.

Without --out and --changelog the section is printed to stdout.

Environment:
  ATP_API                 Backend base URL (default: http://127.0.0.1:5031).
  AGENT_STUDIO_API_TOKEN  Bearer token, when the Studio requires one.
EOF
}

project=
version=
out=
changelog=
section_file=
wait_seconds=120
api="${ATP_API:-http://127.0.0.1:5031}"

while (($#)); do
  case "$1" in
    --project) project="${2:?--project needs a value}"; shift 2 ;;
    --version) version="${2:?--version needs a value}"; shift 2 ;;
    --out) out="${2:?--out needs a value}"; shift 2 ;;
    --changelog) changelog="${2:?--changelog needs a value}"; shift 2 ;;
    --section-file) section_file="${2:?--section-file needs a value}"; shift 2 ;;
    --wait) wait_seconds="${2:?--wait needs a value}"; shift 2 ;;
    -h|--help) usage; exit 0 ;;
    *) printf 'changelog-section: unknown argument %s\n' "$1" >&2; usage >&2; exit 2 ;;
  esac
done

[[ "$wait_seconds" =~ ^[0-9]+$ ]] || { echo 'changelog-section: --wait takes whole seconds' >&2; exit 2; }
if [[ -z "$section_file" ]]; then
  [[ -n "$project" && -n "$version" ]] || { usage >&2; exit 2; }
fi
[[ -z "$changelog" || -f "$changelog" ]] || { printf 'changelog-section: %s does not exist\n' "$changelog" >&2; exit 2; }

urlencode() {
  python3 -c 'import sys, urllib.parse; print(urllib.parse.quote(sys.argv[1], safe=""))' "$1"
}

section="$(mktemp)"
trap 'rm -f "$section"' EXIT

if [[ -n "$section_file" ]]; then
  cp "$section_file" "$section"
else
  url="$api/api/projects/$(urlencode "$project")/deploy/release-pages/$(urlencode "$version")/changelog?format=markdown"
  auth=()
  [[ -n "${AGENT_STUDIO_API_TOKEN:-}" ]] && auth=(-H "Authorization: Bearer $AGENT_STUDIO_API_TOKEN")
  deadline=$((SECONDS + wait_seconds))
  while :; do
    code=$(curl -sS -o "$section" -w '%{http_code}' --max-time 30 -H 'X-Client-Id: local-default' \
      "${auth[@]}" "$url") || { echo 'changelog-section: the Studio did not answer' >&2; exit 3; }
    [[ "$code" == 200 ]] && break
    if [[ "$code" == 202 && $SECONDS -lt $deadline ]]; then
      sleep 5
      continue
    fi
    printf 'changelog-section: HTTP %s for release %s of %s: %s\n' "$code" "$version" "$project" \
      "$(head -c 400 "$section")" >&2
    exit 3
  done
fi

grep -q '^<!-- generated-release-section: ' "$section" \
  || { echo 'changelog-section: the answer is not a generated release section' >&2; exit 3; }

[[ -n "$out" ]] && cp "$section" "$out"
[[ -z "$out" && -z "$changelog" ]] && cat "$section"

if [[ -n "$changelog" ]]; then
  python3 - "$changelog" "$section" <<'PY'
import re
import sys

path, section_path = sys.argv[1], sys.argv[2]
with open(path, encoding="utf-8") as handle:
    lines = handle.read().split("\n")
with open(section_path, encoding="utf-8") as handle:
    section = handle.read().strip("\n").split("\n")

marker = next(line for line in section if line.startswith("<!-- generated-release-section: "))
heading = re.compile(r"^## \[")

def section_end(start):
    for index in range(start + 1, len(lines)):
        if heading.match(lines[index]):
            return index
    return len(lines)

# Replace the section this script wrote before for the same release.
for index, line in enumerate(lines):
    if heading.match(line) and marker in lines[index + 1:index + 4]:
        lines[index:section_end(index)] = section + [""]
        break
else:
    unreleased = next((i for i, line in enumerate(lines) if line.lower().startswith("## [unreleased]")), None)
    if unreleased is not None:
        at = section_end(unreleased)
    else:
        at = next((i for i, line in enumerate(lines) if heading.match(line)), len(lines))
    if at > 0 and lines[at - 1].strip():
        section = [""] + section
    lines[at:at] = section + [""]

with open(path, "w", encoding="utf-8") as handle:
    handle.write("\n".join(lines))
PY
  printf 'changelog-section: %s now carries the generated section of %s\n' "$changelog" "${version:-$section_file}" >&2
fi
