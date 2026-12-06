#!/usr/bin/env bash
set -eu

script_dir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
for arg do
    case "$arg" in
        --remote|--auto|--local)
            exec python3 -c '
import hashlib
from pathlib import Path
import sys

path = sys.argv.pop(1)
sys.argv[0] = path
sys.path[0] = str(Path(path).parent)
try:
    source = Path(path).read_bytes()
except OSError:
    print("unavailable | remote author-check helper is missing or unreadable")
    sys.exit(2)
exec(compile(source, path, "exec"),
     {"__name__": "__main__", "__file__": path, "HELPER_SHA256": hashlib.sha256(source).hexdigest()})
' "$script_dir/agent-check-remote" "$@" ;;
        --) break ;;
    esac
done
exec python3 "$script_dir/agent-check.py" "$@"
