#!/usr/bin/env bash
set -eu

script_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
for arg do
    case "$arg" in
        --remote|--auto|--local) exec python3 "$script_dir/agent-check-remote" "$@" ;;
        --) break ;;
    esac
done
exec python3 "$script_dir/agent-check.py" "$@"
