#!/bin/bash
# Publish from an operator-approved source into a local seed volume.
set -euo pipefail

usage() {
    echo "Usage: $0 package <volume-path> <sha> <prepared-cache-dir>"
    echo "       $0 mirror <volume-path> <sha> <trusted-bare-source>"
    echo "       $0 quarantine <volume-path> <generation.git>"
    exit 2
}

[[ $# -ge 3 && -d $2 ]] || usage
operation=$1
volume=$(realpath -- "$2")
umask 022
exec 9>"$volume/.seed.lock"
flock 9

case "$operation" in
    package|mirror)
        [[ $# == 4 && $3 =~ ^([0-9a-f]{40}|[0-9a-f]{64})$ && -d $4 ]] || usage
        sha=$3
        source=$(realpath -- "$4")
        stage=$(mktemp -d "$volume/.publish.XXXXXXXX")
        trap 'rm -rf -- "$stage"' EXIT
        ;;
    quarantine)
        [[ $# == 3 && $3 =~ ^[a-zA-Z0-9._-]+\.git$ ]] || usage
        # A repeated request or a newly published generation requires no change.
        if [[ $(readlink -- "$volume/current" || true) == "generations/$3" ]]; then
            rm -- "$volume/current"
        fi
        exit 0
        ;;
    *) usage ;;
esac

if [[ $operation == package ]]; then
    if [[ -e $volume/seed ]]; then
        [[ $(cat "$volume/seed/subject-sha") == "$sha" ]] && exit 0
        echo "Use a fresh cache version to publish a different prepared input." >&2
        exit 1
    fi
    if [[ -n $(find "$source" ! -type d ! -type f -print -quit) ]]; then
        echo "Package seeds require regular files and directories." >&2
        exit 1
    fi
    mkdir -p "$stage/seed/content"
    cp -R -- "$source/." "$stage/seed/content"
    printf '%s\n' "$sha" > "$stage/seed/subject-sha"
    chmod -R a+rX,u+w,go-w "$stage/seed"
    mv -T -- "$stage/seed" "$volume/seed"
else
    mkdir -p "$volume/generations"
    name="$sha-${stage##*.}.git"
    git clone --quiet --mirror --no-local -- "$source" "$stage/$name"
    git --git-dir="$stage/$name" cat-file -e "$sha^{commit}"
    git --git-dir="$stage/$name" fsck --strict --no-dangling
    chmod -R a+rX,go-w "$stage/$name"
    mv -T -- "$stage/$name" "$volume/generations/$name"
    ln -s -- "generations/$name" "$stage/current"
    mv -Tf -- "$stage/current" "$volume/current"
    printf '%s\n' "$name"
fi
