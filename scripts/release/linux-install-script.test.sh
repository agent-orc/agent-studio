#!/bin/sh
set -eu

repo_root=$(CDPATH= cd -- "$(dirname -- "$0")/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT HUP INT TERM
mkdir -p "$work/bin" "$work/release"
cat >"$work/bin/curl" <<'CURL'
#!/bin/sh
set -eu
output=
url=
identity=
redirect=no
status=no
[ "$1" != -q ] || { shift; isolated=yes; }
while [ "$#" -gt 0 ]; do
    case "$1" in
        -o) output=$2; shift 2 ;;
        --cert) identity=$2; shift 2 ;;
        --key|--proto|--proto-redir) shift 2 ;;
        -w) status=yes; shift 2 ;;
        -fsSL) redirect=yes; shift ;;
        -*) shift ;;
        *) url=$1; shift ;;
    esac
done
case "$url" in
    https://mirror.test/*)
        [ "${isolated:-}" = yes ] && [ "$identity" = /fixture/cert ] && [ "$redirect" = no ] || exit 60 ;;
    *)
        [ -z "$identity" ] || exit 60 ;;
esac
source_file="${FAKE_RELEASE_DIR:?}/${url##*/}"
[ -f "$source_file" ] || exit 22
if [ -n "$output" ]; then cp "$source_file" "$output"; else cat "$source_file"; fi
[ "$status" = no ] || printf '%s' "${FAKE_HTTP_STATUS:-200}"
CURL
chmod 0755 "$work/bin/curl"
cat >"$work/release/agent-studio-setup" <<'SETUP'
#!/bin/sh
set -eu
printf '%s\n' "$*" >>"${FAKE_SETUP_CALLS:?}"
SETUP
chmod 0755 "$work/release/agent-studio-setup"
cp "$repo_root/install.sh" "$work/release/install.sh"
(
    cd "$work/release"
    sha256sum agent-studio-setup install.sh >SHA256SUMS
)
export FAKE_RELEASE_DIR="$work/release" FAKE_SETUP_CALLS="$work/calls"
export AGENT_STUDIO_RELEASE_URL=https://installer.test/release
PATH="$work/bin:$PATH" sh "$work/release/install.sh" --version >/dev/null
PATH="$work/bin:$PATH" curl -fsSL https://installer.test/release/install.sh \
    | PATH="$work/bin:$PATH" sh -s -- --mode studio --target native >/dev/null
[ "$(sed -n '1p' "$work/calls")" = '--version' ]
[ "$(sed -n '2p' "$work/calls")" = '--mode studio --target native' ]

export AGENT_STUDIO_ARTIFACT_BASE_URL=https://mirror.test/releases
export AGENT_STUDIO_ARTIFACT_CLIENT_CERT=/fixture/cert AGENT_STUDIO_ARTIFACT_CLIENT_KEY=/fixture/key
PATH="$work/bin:$PATH" sh "$work/release/install.sh" --private-test >/dev/null
test "$(sed -n '3p' "$work/calls")" = '--private-test'
if FAKE_HTTP_STATUS=302 PATH="$work/bin:$PATH" sh "$work/release/install.sh" >"$work/out" 2>&1; then
    echo 'Private release unexpectedly accepted an HTTP redirect.' >&2
    exit 1
fi
grep -q 'Check release availability and artifact service identity' "$work/out"
unset AGENT_STUDIO_ARTIFACT_BASE_URL AGENT_STUDIO_ARTIFACT_CLIENT_CERT AGENT_STUDIO_ARTIFACT_CLIENT_KEY

printf '# tampered\n' >>"$work/release/agent-studio-setup"
if PATH="$work/bin:$PATH" sh "$work/release/install.sh" --version >"$work/out" 2>&1; then
    echo 'Tampered setup unexpectedly ran.' >&2
    exit 1
fi
grep -q 'SHA256SUMS verification failed' "$work/out"
[ "$(wc -l <"$work/calls")" -eq 3 ]
printf 'Linux installer verified anonymous and identity-routed assets and refused redirects and tampering.\n'
