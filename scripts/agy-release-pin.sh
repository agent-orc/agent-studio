#!/usr/bin/env bash
set -euo pipefail

agy_pin_path() {
    local script_dir
    script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
    printf '%s/../deploy/agy/agy-release.json\n' "$script_dir"
}

agy_pin_fetch() {
    curl --disable --fail --silent --show-error --location \
        --proto '=https' --proto-redir '=https' --connect-timeout 15 --max-time 180 "$@"
}

agy_pin_validate() {
    jq -es '
        def archive($url):
            type == "object" and .url == $url and
            (.sha512 | type == "string" and test("\\A[0-9a-f]{128}\\z")) and
            (if has("sha256") then (.sha256 | type == "string" and test("\\A[0-9a-f]{64}\\z")) else true end);
        length == 1 and (.[0] |
            (.version | type == "string" and test("\\A[0-9]+\\.[0-9]+\\.[0-9]+\\z")
                and (split(".") | map(tonumber)) >= [1,5,30]) and
            (.buildId | type == "string" and test("\\A[0-9]+\\z")) and
            ("https://storage.googleapis.com/antigravity-public/antigravity-cli/\(.version)-\(.buildId)" as $base |
                (.linux_amd64 | archive($base + "/linux-x64/cli_linux_x64.tar.gz")) and
                (.linux_amd64_musl | archive($base + "/linux-x64-musl/cli_linux_x64_musl.tar.gz")))
        )
    ' "$1" > /dev/null || {
        printf 'Invalid agy release pin: %s\n' "$1" >&2
        return 1
    }
}

agy_pin_download() {
    local pin=$1 platform=$2 archive=$3 url sha512 sha256 actual
    url=$(jq -er --arg platform "$platform" '.[$platform].url' "$pin")
    sha512=$(jq -er --arg platform "$platform" '.[$platform].sha512' "$pin")
    agy_pin_fetch --output "$archive" "$url"
    actual=$(sha512sum < "$archive")
    if [[ ${actual%% *} != "$sha512" ]]; then
        printf 'SHA-512 mismatch for %s (%s)\n' "$platform" "$url" >&2
        return 1
    fi
    printf 'Verified SHA-512 for %s (%s)\n' "$platform" "$url"
    sha256=$(jq -r --arg platform "$platform" '.[$platform].sha256 // empty' "$pin")
    if [[ -n $sha256 ]]; then
        actual=$(sha256sum < "$archive")
        if [[ ${actual%% *} != "$sha256" ]]; then
            printf 'SHA-256 mismatch for %s (%s)\n' "$platform" "$url" >&2
            return 1
        fi
        printf 'Verified SHA-256 for %s (%s)\n' "$platform" "$url"
    fi
}

agy_pin_resolve() {
    local pin=$1 platform sha256
    local manifests=https://antigravity-cli-auto-updater-974169037036.us-central1.run.app/manifests
    agy_pin_fetch --output "$scratch/linux_amd64.json" "$manifests/linux_amd64.json"
    agy_pin_fetch --output "$scratch/linux_amd64_musl.json" "$manifests/linux_amd64_musl.json"
    jq -es '
        if length != 2 or .[0].version != .[1].version then
            error("Expected two agy manifests for the same version")
        else
            .[0].version as $version |
            {
                version: $version,
                buildId: (.[0].url | split("/") | .[-3] | ltrimstr($version + "-")),
                linux_amd64: (.[0] | {url, sha512}),
                linux_amd64_musl: (.[1] | {url, sha512})
            }
        end
    ' "$scratch/linux_amd64.json" "$scratch/linux_amd64_musl.json" > "$scratch/agy-release.json"
    agy_pin_validate "$scratch/agy-release.json"
    for platform in linux_amd64 linux_amd64_musl; do
        agy_pin_download "$scratch/agy-release.json" "$platform" "$scratch/archive.tar.gz"
        sha256=$(sha256sum < "$scratch/archive.tar.gz")
        jq --arg platform "$platform" --arg sha256 "${sha256%% *}" '.[$platform].sha256 = $sha256' \
            "$scratch/agy-release.json" > "$scratch/updated.json"
        mv -fT -- "$scratch/updated.json" "$scratch/agy-release.json"
    done
    mv -fT -- "$scratch/agy-release.json" "$pin"
    printf 'Resolved agy %s to %s\n' "$(jq -r '.version' "$pin")" "$pin"
}

if [[ ${BASH_SOURCE[0]} == "$0" ]]; then
    case "${1:-}" in
        --resolve)
            [[ $# -eq 1 ]] || { printf 'Usage: %s --resolve\n' "$0" >&2; exit 2; }
            pin=$(agy_pin_path)
            mkdir -p -- "$(dirname -- "$pin")"
            scratch=$(mktemp -d -- "$(dirname -- "$pin")/.agy-release.XXXXXXXX")
            trap 'rm -rf -- "$scratch"' EXIT
            agy_pin_resolve "$pin"
            ;;
        --verify)
            [[ $# -le 2 ]] || { printf 'Usage: %s --verify [pin-file]\n' "$0" >&2; exit 2; }
            pin=${2:-$(agy_pin_path)}
            scratch=$(mktemp -d)
            trap 'rm -rf -- "$scratch"' EXIT
            cp -- "$pin" "$scratch/agy-release.json"
            agy_pin_validate "$scratch/agy-release.json"
            for platform in linux_amd64 linux_amd64_musl; do
                agy_pin_download "$scratch/agy-release.json" "$platform" "$scratch/archive.tar.gz"
            done
            ;;
        *)
            printf 'Usage: %s --resolve | --verify [pin-file]\n' "$0" >&2
            exit 2
            ;;
    esac
fi
