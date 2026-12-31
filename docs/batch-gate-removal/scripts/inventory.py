#!/usr/bin/env python3
"""Read-only inventory of every batch gate file in the repository.

Usage: python3 -I inventory.py <repo root>

Finds every file whose path contains "batchgate" or "batch-gate"
(case-insensitive), classifies it into product / test / doc-or-skill, and for
each product file outside the core BatchGate folders, greps the rest of the
backend and frontend trees for a reference to one of its declared C#/TS type
names to find at least one external caller. Prints a JSON report to stdout
and a short Markdown summary to stderr. Pure read, no network, no mutation.

This script is the source for the inventory tables in index.html (AGT-5779).
Re-run it against a later commit to see what the removal still has to cover.
"""
import json
import os
import re
import subprocess
import sys

EXCLUDE_DIR_PARTS = {"node_modules", ".git", "obj", "bin"}


def find_files(root):
    out = []
    for dirpath, dirnames, filenames in os.walk(root):
        dirnames[:] = [d for d in dirnames if d not in EXCLUDE_DIR_PARTS]
        for name in filenames:
            path = os.path.join(dirpath, name)
            rel = os.path.relpath(path, root)
            low = rel.lower()
            if "batchgate" in low or "batch-gate" in low:
                out.append(rel)
    return sorted(out)


def line_count(root, rel):
    try:
        with open(os.path.join(root, rel), encoding="utf-8", errors="replace") as handle:
            return sum(1 for _ in handle)
    except OSError:
        return 0


def classify(rel):
    top = rel.split(os.sep)[0]
    if top in ("backend.Tests", "backend.Isolated.Tests"):
        return "test"
    if top == "frontend":
        if "/e2e/" in rel.replace(os.sep, "/") or rel.endswith(".spec.ts"):
            return "test"
        return "product"
    if top in ("docs",):
        return "doc"
    if top == ".agents":
        return "skill"
    if top in ("backend", "orchestration-decisions", "contracts"):
        return "product"
    return "other"


# Files inside the BatchGate-named folders that other, non-batch call sites
# depend on for their own (non-batch) function. Found by grepping every
# declared type name in the product set for references outside that set;
# confirmed by reading each file's purpose. Kept and relocated, not deleted.
SHARED_RELOCATE = {
    "backend/Features/Gates/BatchGate/GateRunLedger.cs",
}

DECL_RE = re.compile(
    r"^\s*(?:\[[^\]]*\]\s*)*"
    r"(?:public|internal|private|protected|static|sealed|abstract|partial|readonly|\s)*"
    r"\b(class|record|struct|interface|enum)\s+([A-Za-z_][A-Za-z0-9_]*)"
)


def declared_types(root, rel):
    names = []
    try:
        with open(os.path.join(root, rel), encoding="utf-8", errors="replace") as handle:
            for line in handle:
                stripped = line.strip()
                if stripped.startswith("//") or stripped.startswith("*") or stripped.startswith("/*"):
                    continue
                m = DECL_RE.match(line)
                if m:
                    names.append(m.group(2))
    except OSError:
        pass
    return names


def external_caller(root, type_name, own_set):
    try:
        res = subprocess.run(
            ["grep", "-rl", r"\b" + re.escape(type_name) + r"\b", "backend", "frontend", "orchestration-decisions", "contracts"],
            cwd=root, capture_output=True, text=True, timeout=30,
        )
    except Exception:
        return None
    for line in res.stdout.splitlines():
        rel = line.strip()
        if rel and rel.replace("\\", "/") not in own_set:
            return rel
    return None


def main(argv):
    root = argv[1] if len(argv) > 1 else "."
    root = os.path.abspath(root)
    files = find_files(root)
    own_set = set(f.replace("\\", "/") for f in files)

    report = []
    group_totals = {}
    for rel in files:
        posix = rel.replace("\\", "/")
        kind = classify(posix)
        lines = line_count(root, rel)
        entry = {"path": posix, "kind": kind, "lines": lines}
        if kind == "product":
            if posix in SHARED_RELOCATE:
                entry["group"] = "shared-relocate"
            else:
                entry["group"] = "batch-only"
                caller = None
                for t in declared_types(root, rel):
                    caller = external_caller(root, t, own_set)
                    if caller:
                        break
                entry["externalCaller"] = caller
        report.append(entry)
        key = (kind, entry.get("group"))
        agg = group_totals.setdefault(key, {"files": 0, "lines": 0})
        agg["files"] += 1
        agg["lines"] += lines

    summary = {
        "generatedFromCommand": "python3 -I docs/batch-gate-removal/scripts/inventory.py .",
        "totals": [
            {"kind": k[0], "group": k[1], "files": v["files"], "lines": v["lines"]}
            for k, v in sorted(group_totals.items(), key=lambda kv: (-kv[1]["lines"]))
        ],
        "fileCount": len(files),
    }

    print(json.dumps({"summary": summary, "files": report}, indent=2))

    print("# Batch gate inventory summary", file=sys.stderr)
    for row in summary["totals"]:
        print(f"- {row['kind']}/{row['group']}: {row['files']} files, {row['lines']} lines", file=sys.stderr)
    with_caller = sum(1 for e in report if e.get("group") == "batch-only" and e.get("externalCaller"))
    without_caller = sum(1 for e in report if e.get("group") == "batch-only" and not e.get("externalCaller"))
    print(f"- batch-only product files with a found external caller: {with_caller}", file=sys.stderr)
    print(f"- batch-only product files with no external caller found: {without_caller}", file=sys.stderr)
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
