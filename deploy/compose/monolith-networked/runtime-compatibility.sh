#!/bin/sh
# Writes the runtime compatibility evidence of the deployed releases (AGT-4735).
# Run it from the installed stack directory on every deploy, after the image
# digests in .env name the new release and before or right after
# `docker compose up -d`. The deployed Studio image writes the archives and
# catalog.json itself, so the writer and the reader share one row shape.
set -eu

usage() {
    cat <<'HELP'
Usage: runtime-compatibility.sh [options]
Write release archives, catalog.json and SSH gate release records into the
runtime compatibility artifact directory that the Studio API mounts read-only.

  --studio-release ID       Studio release when the image has no build-manifest.json
  --studio-revision SHA     Full commit of that Studio release
  --release ROLE=DIR:ENTRY  Archive an installed runner, gate or task-server release
                            directory, with ENTRY (a file name at its root) as the
                            probe entry point. Repeat for every deployed reader.
  --ssh-gate HOST=RELEASE:REVISION[:INTEGRITY]
                            Record the installed release of an SSH gate host that
                            cannot register itself. Repeat per host.
  --show                    Print the catalog and SSH records, write nothing.

Environment (read from .env when present): STUDIO_API_DIGEST, STUDIO_DATA_DIR,
STUDIO_RUNTIME_COMPATIBILITY_DIR (default: $STUDIO_DATA_DIR/runtime-compatibility).
HELP
}

stack_dir=${STUDIO_STACK_DIR:-$(pwd)}
if [ -f "$stack_dir/.env" ]; then
    set -a
    # shellcheck disable=SC1091
    . "$stack_dir/.env"
    set +a
fi
: "${STUDIO_API_DIGEST:?Set STUDIO_API_DIGEST (the deployed API image digest) or run from the stack directory}"
: "${STUDIO_DATA_DIR:?Set STUDIO_DATA_DIR or run from the stack directory}"
evidence=${STUDIO_RUNTIME_COMPATIBILITY_DIR:-$STUDIO_DATA_DIR/runtime-compatibility}
image="ghcr.io/agent-orc/agent-studio-api@sha256:$STUDIO_API_DIGEST"
case "$evidence" in
    /*) ;;
    *) echo "The runtime compatibility directory must be absolute: $evidence" >&2; exit 2 ;;
esac

studio_release=
studio_revision=
show=false
releases=
gates=
while [ "$#" -gt 0 ]; do
    case "$1" in
        -h|--help) usage; exit 0 ;;
        --studio-release) studio_release=${2:?}; shift 2 ;;
        --studio-revision) studio_revision=${2:?}; shift 2 ;;
        --release) releases="$releases
${2:?}"; shift 2 ;;
        --ssh-gate) gates="$gates
${2:?}"; shift 2 ;;
        --show) show=true; shift ;;
        *) echo "Unknown option $1; see --help" >&2; exit 2 ;;
    esac
done

# The API runs as UID 10001 and reads the directory; the writer runs as the same user.
if [ "$(id -u)" = 0 ]; then
    install -d -m 0755 -o 10001 -g 10001 "$evidence"
else
    mkdir -p "$evidence"
fi

catalog() {
    # $1: extra docker arguments (one mount), then the writer arguments.
    mount=$1
    shift
    # shellcheck disable=SC2086
    docker run --rm --network none --user 10001:10001 --read-only --tmpfs /tmp \
        -v "$evidence:/evidence" $mount --entrypoint dotnet "$image" \
        /app/OrchestratorApi.dll --runtime-compatibility-catalog "$@"
}

if [ "$show" = true ]; then
    catalog "" show --root /evidence
    exit 0
fi

if [ -n "$studio_release" ] || [ -n "$studio_revision" ]; then
    catalog "" add --root /evidence --role studio --source /app \
        --release "${studio_release:?--studio-release is required with --studio-revision}" \
        --revision "${studio_revision:?--studio-revision is required with --studio-release}"
else
    catalog "" add --root /evidence --role studio --source /app
fi

printf '%s\n' "$releases" | while IFS= read -r spec; do
    [ -n "$spec" ] || continue
    role=${spec%%=*}
    rest=${spec#*=}
    dir=${rest%:*}
    entry=${rest##*:}
    if [ "$role" = "$spec" ] || [ "$dir" = "$rest" ] || [ -z "$entry" ] || [ ! -d "$dir" ]; then
        echo "--release needs ROLE=DIR:ENTRY with an existing directory: $spec" >&2
        exit 2
    fi
    catalog "-v $dir:/release:ro" add --root /evidence --role "$role" --source /release --entry-point "$entry"
done

printf '%s\n' "$gates" | while IFS= read -r spec; do
    [ -n "$spec" ] || continue
    host=${spec%%=*}
    fields=${spec#*=}
    release=$(printf '%s' "$fields" | cut -d: -f1)
    revision=$(printf '%s' "$fields" | cut -d: -f2)
    integrity=$(printf '%s' "$fields" | cut -s -d: -f3-)
    if [ "$host" = "$spec" ] || [ -z "$release" ] || [ -z "$revision" ]; then
        echo "--ssh-gate needs HOST=RELEASE:REVISION[:INTEGRITY]: $spec" >&2
        exit 2
    fi
    if [ -n "$integrity" ]; then
        catalog "" ssh-gate --root /evidence --host "$host" --release "$release" --revision "$revision" --integrity "$integrity"
    else
        catalog "" ssh-gate --root /evidence --host "$host" --release "$release" --revision "$revision"
    fi
done

catalog "" show --root /evidence
