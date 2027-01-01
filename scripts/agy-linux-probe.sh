#!/usr/bin/env bash
set -euo pipefail

if [[ $# -ne 1 || -z $1 || ( $1 == -* && $1 != --host ) ]]; then
    printf 'Usage: %s <image> | --host\n' "$0" >&2
    exit 2
fi

script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
source "$script_dir/agy-release-pin.sh"

scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
pin="$scratch/agy-release.json"
cp -- "$(agy_pin_path)" "$pin"
agy_pin_validate "$pin"
version=$(jq -er '.version' "$pin")

detect_platform='
    if [ "$(uname -s)" != Linux ] || [ "$(uname -m)" != x86_64 ]; then
        printf "The probe requires Linux x86_64\n" >&2
        exit 1
    fi
    if [ -f /lib/ld-musl-x86_64.so.1 ]; then
        printf "linux_amd64_musl\n"
    elif getconf GNU_LIBC_VERSION >/dev/null 2>&1; then
        printf "linux_amd64\n"
    else
        printf "Could not identify glibc or musl in the base image\n" >&2
        exit 1
    fi
'
if [[ $1 == --host ]]; then
    printf 'Direct host probe: %s\n' "$(uname -sm)"
    platform=$(sh -eu -c "$detect_platform")
else
    image=$1
    printf 'Base image: %s\n' "$image"
    container=(docker run --rm --platform linux/amd64 --network none --entrypoint /bin/sh)
    platform=$("${container[@]}" "$image" -eu -c "$detect_platform")
fi
printf 'Platform: %s\n' "$platform"
agy_pin_download "$pin" "$platform" "$scratch/archive.tar.gz"

probe='
    probe_dir=$(mktemp -d /tmp/agy-probe.XXXXXXXX)
    trap "rm -rf -- \"$probe_dir\"" EXIT
    cd "$probe_dir"
    mkdir -p home/.local/bin tmp runtime
    chmod 700 runtime
    tar -xzf - antigravity
    mv antigravity home/.local/bin/agy
    agy="$probe_dir/home/.local/bin/agy"
    chmod +x "$agy"
    before=$(sha512sum "$agy")

    run_agy() {
        limit=$1
        shift
        env -i HOME="$probe_dir/home" PATH=/usr/local/bin:/usr/bin:/bin LC_ALL=C \
            TMPDIR="$probe_dir/tmp" XDG_RUNTIME_DIR="$probe_dir/runtime" \
            AGY_CLI_DISABLE_AUTO_UPDATE=true timeout -k 5 "$limit" "$agy" "$@" </dev/null
    }
    updater_lock=absent
    check_lock() {
        lock="$probe_dir/home/.gemini/antigravity-cli/updater/update.lock"
        if [ -e "$lock" ] || [ -L "$lock" ]; then updater_lock=present; fi
    }

    result=0
    version_exit=0
    run_agy 30 --version > version.txt || version_exit=$?
    printf "agy --version (exit %s):\n" "$version_exit"
    cat version.txt
    if [ "$version_exit" -ne 0 ] || ! tr -cs "[:alnum:]." "\n" < version.txt | grep -Fxq -- "$1"; then
        printf "Expected pinned version %s\n" "$1" >&2
        result=1
    fi
    check_lock

    help_exit=0
    run_agy 30 --help > help.txt 2>&1 || help_exit=$?
    printf "agy --help exit: %s\n" "$help_exit"
    if [ "$help_exit" -ne 0 ]; then result=1; fi
    for flag in -p --output-format --input-format --effort --mode --sandbox \
        --conversation --dangerously-skip-permissions; do
        if grep -Eq -- "(^|[[:space:],])${flag}([[:space:],=]|$)" help.txt; then
            printf "  %s: found\n" "$flag"
        else
            printf "  %s: missing\n" "$flag"
            result=1
        fi
    done
    check_lock

    prompt_exit=0
    # Allow agy to finish its own unauthenticated sign-in wait.
    run_agy 90 -p ok > prompt.stdout 2> prompt.stderr || prompt_exit=$?
    printf "agy -p ok without credentials exit: %s\n" "$prompt_exit"
    printf "agy -p ok stderr:\n"
    sed "s@https://accounts.google.com/[^[:space:]]*@[Google sign-in URL omitted]@g" prompt.stderr
    if [ "$prompt_exit" -eq 0 ] || [ "$prompt_exit" -ge 124 ] ||
        ! grep -Eiq "authentication required|please sign in|not logged in|not authenticated|no credentials" prompt.stderr; then
        printf "Expected a normal exit with a sign-in error on stderr\n" >&2
        result=1
    fi

    check_lock
    printf "Updater lock: %s\n" "$updater_lock"
    if [ "$updater_lock" = present ]; then result=1; fi
    after=$(sha512sum "$agy")
    if [ "$before" != "$after" ]; then
        printf "Installed agy binary changed during the probe\n" >&2
        result=1
    fi
    exit "$result"
'
if [[ $1 == --host ]]; then
    sh -eu -c "$probe" agy-probe "$version" < "$scratch/archive.tar.gz"
else
    "${container[@]}" -i "$image" -eu -c "$probe" agy-probe "$version" < "$scratch/archive.tar.gz"
fi
