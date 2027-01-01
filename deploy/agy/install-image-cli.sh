#!/bin/sh
set -eu

pin=$1
bin_dir=$2

if [ "$(uname -m)" != x86_64 ]; then
    echo "The agy release pin requires Linux x86_64" >&2
    exit 1
fi
if [ -f /lib/ld-musl-x86_64.so.1 ]; then
    platform=linux_amd64_musl
elif getconf GNU_LIBC_VERSION >/dev/null 2>&1; then
    platform=linux_amd64
else
    echo "Could not identify glibc or musl for the agy release pin" >&2
    exit 1
fi

release=$(node - "$pin" "$platform" <<'NODE'
const fs = require("node:fs");
const [, , path, platform] = process.argv;
const {version, buildId, [platform]: {url, sha512}} = JSON.parse(fs.readFileSync(path, "utf8"));
const archive = platform === "linux_amd64_musl"
    ? "linux-x64-musl/cli_linux_x64_musl.tar.gz"
    : "linux-x64/cli_linux_x64.tar.gz";
const expectedUrl = `https://storage.googleapis.com/antigravity-public/antigravity-cli/${version}-${buildId}/${archive}`;
if (typeof version !== "string" || !/^\d+\.\d+\.\d+$/.test(version) ||
    typeof buildId !== "string" || !/^\d+$/.test(buildId) ||
    typeof sha512 !== "string" || !/^[0-9a-f]{128}$/.test(sha512) || url !== expectedUrl) {
    throw new Error("Invalid agy release pin");
}
console.log(version, url, sha512);
NODE
)
read -r version url sha512 <<EOF
$release
EOF
if [ "${AGY_CLI_VERSION:-$version}" != "$version" ]; then
    echo "AGY_CLI_VERSION must match the release pin ($version)" >&2
    exit 1
fi
if [ "${AGY_CLI_DISABLE_AUTO_UPDATE:-}" != true ]; then
    echo "The agy image requires AGY_CLI_DISABLE_AUTO_UPDATE=true" >&2
    exit 1
fi

scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT
curl --disable --fail --silent --show-error --location \
    --proto '=https' --proto-redir '=https' --connect-timeout 15 --max-time 180 \
    --output "$scratch/agy.tar.gz" "$url"
printf '%s  %s\n' "$sha512" "$scratch/agy.tar.gz" | sha512sum -c -
tar -xzf "$scratch/agy.tar.gz" -C "$scratch" antigravity
install -m 0755 "$scratch/antigravity" "$bin_dir/agy"
# Host deployment probes the staged binary separately as the runtime user.
if [ "${3:-}" = --stage-only ]; then
    exit 0
fi
observed=$(HOME="$scratch" "$bin_dir/agy" --version)
printf '%s\n' "$observed"
if [ "$observed" != "$version" ]; then
    echo "Expected agy --version to report $version" >&2
    exit 1
fi
