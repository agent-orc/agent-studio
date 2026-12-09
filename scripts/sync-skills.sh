#!/usr/bin/env bash
set -euo pipefail

case "${1:---sync}" in
  --sync|--check) mode="${1:---sync}" ;;
  *) echo "Usage: bash scripts/sync-skills.sh [--sync|--check]" >&2; exit 2 ;;
esac
if (( $# > 1 )); then
  echo "Usage: bash scripts/sync-skills.sh [--sync|--check]" >&2
  exit 2
fi

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$repo"
if [[ "$mode" == --sync ]]; then
  mkdir -p .claude/skills
fi

sync_skill() {
  local slug="$1" target="../../.agents/skills/$1" link=".claude/skills/$1"
  if [[ ! -f ".agents/skills/$slug/SKILL.md" ]]; then
    echo "Missing source skill .agents/skills/$slug/SKILL.md" >&2
    return 1
  fi
  if [[ -L "$link" && "$(readlink "$link")" == "$target" ]]; then
    return
  fi
  if [[ "$mode" == --check ]]; then
    echo "$link must link to $target. Run bash scripts/sync-skills.sh." >&2
    return 1
  fi
  if [[ ! -L "$link" && -e "$link" ]]; then
    echo "Move $link aside before syncing it to $target." >&2
    return 1
  fi
  ln -sfn "$target" "$link"
}

# Native discovery requires this link even if it is missing from the checkout.
sync_skill visual-design

# Any other skill present in both locations must also use the central source.
for path in .agents/skills/*/SKILL.md; do
  directory="${path%/SKILL.md}"
  slug="${directory##*/}"
  [[ "$slug" != visual-design ]] || continue
  link=".claude/skills/$slug"
  if [[ -e "$link" || -L "$link" ]]; then
    sync_skill "$slug"
  fi
done
