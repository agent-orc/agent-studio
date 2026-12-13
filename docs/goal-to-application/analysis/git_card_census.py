#!/usr/bin/env python3
"""Card-size census from git history (AGT-5014).

Usage: python3 -I git_card_census.py <repo> [--since YYYY-MM-DD] [--until YYYY-MM-DD]
       [--branch develop] [--out census.json]

Reads only git. Every first-parent commit on the branch inside the window is
one integration unit:

- a merge commit integrates its second parent (subject "Integrate AGT-n" or
  "Batch gate: merge ..."),
- "Integrate net change from <sha>" integrates the commit named by its
  Agent-Studio-Net-Change-Of trailer,
- any other commit integrates itself.

The commits a unit introduces are `git log <first parent>..<tip>`. Their
Agent-Studio-Task and Agent-Studio-Run trailers name the card and its runs.
A unit with no card key (for example the early-November "wip(runner)"
salvage commits) or with several keys is counted but not attributed.

Per card the census reports: delivered change (files, added + deleted lines
of the first-parent diff, summed over its units), kind (docs-only or code),
runs (distinct Agent-Studio-Run ids, the round proxy), run outcomes, time
from the first run commit to the first integration, and the brief size when
the card title matches an implementationTasks entry of a Dossier
workbench.json at HEAD. Git holds no model, effort, token, cost or review
verdict; see store_card_census.py for those.
"""
import collections
import datetime as dt
import glob
import json
import os
import re
import statistics
import subprocess
import sys

TRAILER = re.compile(r"^(Agent-Studio-[A-Za-z-]+|Card): (.*)$", re.M)
KEY = re.compile(r"\bAGT-\d+\b")
SUBJECT_KEY = re.compile(r"^(AGT-\d+)(?::| )")
PREFIX = re.compile(r"^[A-Z]{1,4}-\d+[a-z]? · ")


def git(repo, *args):
    return subprocess.run(["git", "-C", repo, *args], check=True, capture_output=True,
                          text=True, encoding="utf-8", errors="replace").stdout


def commits(repo, *rev_args):
    out = git(repo, "log", "--format=%x1e%H%x1f%P%x1f%aI%x1f%cI%x1f%s%x1f%B", *rev_args)
    for rec in out.split("\x1e")[1:]:
        sha, parents, adate, cdate, subject, body = rec.split("\x1f", 5)
        yield {"sha": sha, "parents": parents.split(), "authored": adate, "committed": cdate,
               "subject": subject, "trailers": TRAILER.findall(body)}


def numstat(repo, base, tip):
    files, added, deleted, test_lines, paths = 0, 0, 0, 0, []
    for line in git(repo, "diff", "--numstat", "--no-renames", base, tip).splitlines():
        a, d, path = line.split("\t", 2)
        files += 1
        paths.append(path)
        if a == "-":
            continue
        a, d = int(a), int(d)
        added += a
        deleted += d
        if re.search(r"(\.Tests/|\.spec\.ts$|/e2e/|Tests?\.cs$)", path):
            test_lines += a + d
    return files, added, deleted, test_lines, paths


def norm(title):
    return re.sub(r"\s+", " ", PREFIX.sub("", title or "")).strip().lower()


def dossier_briefs(repo):
    briefs = {}
    for path in glob.glob(os.path.join(repo, "docs", "**", "workbench.json"), recursive=True):
        try:
            with open(path, encoding="utf-8") as handle:
                data = json.load(handle)
        except (OSError, ValueError):
            continue
        for task in data.get("implementationTasks") or []:
            if isinstance(task, dict) and task.get("title") and task.get("promptMarkdown"):
                briefs.setdefault(norm(task["title"]), len(task["promptMarkdown"]))
    return briefs


def pct(values, q):
    if not values:
        return None
    values = sorted(values)
    k = (len(values) - 1) * q
    lo, hi = int(k), min(int(k) + 1, len(values) - 1)
    return round(values[lo] + (values[hi] - values[lo]) * (k - lo), 2)


def spearman(xs, ys):
    def ranks(values):
        order = sorted(range(len(values)), key=lambda i: values[i])
        out = [0.0] * len(values)
        i = 0
        while i < len(order):
            j = i
            while j + 1 < len(order) and values[order[j + 1]] == values[order[i]]:
                j += 1
            for k in range(i, j + 1):
                out[order[k]] = (i + j) / 2
            i = j + 1
        return out
    if len(xs) < 3:
        return None
    a, b = ranks(xs), ranks(ys)
    ma, mb = statistics.mean(a), statistics.mean(b)
    cov = sum((x - ma) * (y - mb) for x, y in zip(a, b))
    var = (sum((x - ma) ** 2 for x in a) * sum((y - mb) ** 2 for y in b)) ** 0.5
    return round(cov / var, 3) if var else None


def summary(values):
    return {"n": len(values), "p25": pct(values, .25), "median": pct(values, .5),
            "p75": pct(values, .75), "p90": pct(values, .9),
            "mean": round(statistics.mean(values), 2) if values else None}


def main(argv):
    if len(argv) < 2:
        print(__doc__)
        return 2
    repo = argv[1]
    opts = dict(zip(argv[2::2], argv[3::2]))
    since = opts.get("--since", "2026-11-01")
    until = opts.get("--until")
    branch = opts.get("--branch", "develop")
    window = ["--since=" + since + "T00:00:00Z"] + (["--until=" + until + "T23:59:59Z"] if until else [])
    head = git(repo, "rev-parse", branch).strip()

    units = []
    unattributed = collections.Counter()
    for c in commits(repo, "--first-parent", *window, branch):
        sha = c["sha"]
        base = c["parents"][0] if c["parents"] else None
        if base is None:
            continue
        tip = sha
        net = [v for k, v in c["trailers"] if k == "Agent-Studio-Net-Change-Of"]
        if len(c["parents"]) > 1:
            tip = c["parents"][1]
        elif net:
            tip = net[0].strip()
        introduced = list(commits(repo, base + ".." + tip)) if tip != sha else [c]
        keys = {v.strip() for i in introduced for k, v in i["trailers"] if k == "Agent-Studio-Task"}
        m = re.match(r"Integrate (AGT-\d+):", c["subject"])
        if m:
            keys.add(m.group(1))
        if not keys:
            keys = {s.group(1) for i in introduced for s in [SUBJECT_KEY.match(i["subject"])] if s}
        if len(keys) != 1:
            unattributed["no-key" if not keys else "several-keys"] += 1
            unattributed["subject:" + c["subject"].split(":")[0].split(" ")[0][:24]] += 1
            continue
        key = keys.pop()
        files, added, deleted, test_lines, paths = numstat(repo, base, sha)
        runs = {}
        title = None
        for i in introduced:
            t = dict(i["trailers"])
            if t.get("Agent-Studio-Task", "").strip() != key:
                continue
            title = title or t.get("Card")
            run = t.get("Agent-Studio-Run")
            if run:
                prev = runs.get(run)
                if prev is None or i["authored"] < prev["authored"]:
                    runs[run] = {"authored": i["authored"], "outcome": t.get("Agent-Studio-Outcome", "").strip()}
        if title is None and m:
            title = c["subject"].split(": ", 1)[1]
        units.append({"key": key, "sha": sha, "integrated": c["committed"], "files": files,
                      "added": added, "deleted": deleted, "testLines": test_lines,
                      "paths": paths, "runs": runs, "title": title,
                      "form": "merge" if len(c["parents"]) > 1 else ("net-change" if net else "direct")})

    briefs = dossier_briefs(repo)
    cards = {}
    for u in units:
        card = cards.setdefault(u["key"], {"key": u["key"], "title": u["title"], "units": 0,
                                           "files": set(), "changedLines": 0, "testLines": 0,
                                           "runs": {}, "firstIntegrated": u["integrated"],
                                           "forms": collections.Counter()})
        card["units"] += 1
        card["files"].update(u["paths"])
        card["changedLines"] += u["added"] + u["deleted"]
        card["testLines"] += u["testLines"]
        card["runs"].update(u["runs"])
        card["firstIntegrated"] = min(card["firstIntegrated"], u["integrated"])
        card["forms"][u["form"]] += 1
        card["title"] = card["title"] or u["title"]

    rows = []
    for card in cards.values():
        paths = card["files"]
        docs_only = bool(paths) and all(p.startswith("docs/") or p.endswith(".md") for p in paths)
        first_run = min((r["authored"] for r in card["runs"].values()), default=None)
        hours = None
        if first_run:
            delta = dt.datetime.fromisoformat(card["firstIntegrated"]) - dt.datetime.fromisoformat(first_run)
            hours = round(max(delta.total_seconds(), 0) / 3600, 2)
        outcomes = collections.Counter(r["outcome"] or "none" for r in card["runs"].values())
        rows.append({"key": card["key"], "title": card["title"], "kind": "docs" if docs_only else "code",
                     "files": len(paths), "changedLines": card["changedLines"],
                     "testLines": card["testLines"], "runs": len(card["runs"]),
                     "nonDoneRuns": sum(v for k, v in outcomes.items() if k != "Done"),
                     "integrations": card["units"], "firstIntegrated": card["firstIntegrated"],
                     "firstRunToIntegrationHours": hours,
                     "briefChars": briefs.get(norm(card["title"]))})
    rows.sort(key=lambda r: r["firstIntegrated"])

    def band(lines):
        return "S" if lines <= 200 else ("M" if lines <= 800 else "L")

    groups = collections.defaultdict(list)
    for r in rows:
        if r["files"] == 0:
            continue
        groups[(r["kind"], band(r["changedLines"]))].append(r)
    by_band = []
    for kind in ("code", "docs"):
        for b in ("S", "M", "L"):
            g = groups.get((kind, b), [])
            if not g:
                continue
            with_runs = [r for r in g if r["runs"]]
            by_band.append({
                "kind": kind, "band": b, "cards": len(g),
                "cardsWithRunTrailers": len(with_runs),
                "changedLines": summary([r["changedLines"] for r in g]),
                "files": summary([r["files"] for r in g]),
                "runs": summary([r["runs"] for r in with_runs]),
                "shareOneRun": round(sum(1 for r in with_runs if r["runs"] == 1) / len(with_runs), 3) if with_runs else None,
                "shareThreePlusRuns": round(sum(1 for r in with_runs if r["runs"] >= 3) / len(with_runs), 3) if with_runs else None,
                "extraRuns": sum(r["runs"] - 1 for r in with_runs),
                "nonDoneRuns": sum(r["nonDoneRuns"] for r in with_runs),
                "testLineShare": round(sum(r["testLines"] for r in g) / max(1, sum(r["changedLines"] for r in g)), 3),
                "shareIntegratedTwice": round(sum(1 for r in g if r["integrations"] > 1) / len(g), 3),
                "firstRunToIntegrationHours": summary([r["firstRunToIntegrationHours"] for r in g
                                                       if r["firstRunToIntegrationHours"] is not None]),
            })
    edges = [50, 100, 200, 400, 800, 1600, 3200]
    bins = []
    code = [r for r in rows if r["kind"] == "code" and r["files"] and r["runs"]]
    lower = 0
    for upper in edges + [None]:
        g = [r for r in code if r["changedLines"] > lower and (upper is None or r["changedLines"] <= upper)]
        bins.append({"from": lower + 1, "to": upper, "cards": len(g),
                     "oneRun": sum(1 for r in g if r["runs"] == 1),
                     "twoRuns": sum(1 for r in g if r["runs"] == 2),
                     "threePlusRuns": sum(1 for r in g if r["runs"] >= 3),
                     "meanRuns": round(statistics.mean(r["runs"] for r in g), 2) if g else None,
                     "linesPerRun": round(sum(r["changedLines"] for r in g) / sum(r["runs"] for r in g), 1) if g else None})
        lower = upper or lower
    rule_bands = []
    for lo, hi in ((0, 400), (401, 800), (801, None)):
        g = [r for r in code if r["changedLines"] >= lo and (hi is None or r["changedLines"] <= hi)]
        rule_bands.append({"from": lo, "to": hi, "cards": len(g),
                           "reworkCards": sum(1 for r in g if r["runs"] > 1),
                           "reworkShare": round(sum(1 for r in g if r["runs"] > 1) / len(g), 3) if g else None,
                           "runs": sum(r["runs"] for r in g),
                           "meanRuns": round(statistics.mean(r["runs"] for r in g), 2) if g else None,
                           "integratedTwice": sum(1 for r in g if r["integrations"] > 1)})
    periods = []
    for name, lo, hi in (("2026-11-01..2026-11-30", "2026-11-01", "2026-11-30"),
                         ("2026-12-01..2026-12-13", "2026-12-01", "2026-12-13")):
        for b in ("S", "M", "L"):
            g = [r for r in code if lo <= r["firstIntegrated"][:10] <= hi and band(r["changedLines"]) == b]
            periods.append({"period": name, "band": b, "cards": len(g),
                            "meanRuns": round(statistics.mean(r["runs"] for r in g), 2) if g else None,
                            "shareOneRun": round(sum(1 for r in g if r["runs"] == 1) / len(g), 3) if g else None})
    with_brief = [r for r in rows if r["briefChars"]]
    ranked = sorted((r for r in with_brief if r["runs"]), key=lambda r: r["briefChars"])
    thirds = [ranked[i * len(ranked) // 3:(i + 1) * len(ranked) // 3] for i in range(3)]
    brief_tertiles = [{"cards": len(t), "briefChars": [t[0]["briefChars"], t[-1]["briefChars"]],
                       "medianChangedLines": pct([r["changedLines"] for r in t], .5),
                       "meanRuns": round(statistics.mean(r["runs"] for r in t), 2),
                       "oneRun": sum(1 for r in t if r["runs"] == 1)} for t in thirds if t]
    result = {
        "schemaVersion": 1,
        "source": "git first-parent history of %s at %s" % (branch, head),
        "window": {"since": since, "until": until},
        "bands": {"S": "<= 200 changed lines", "M": "201-800", "L": "> 800"},
        "units": len(units) + sum(v for k, v in unattributed.items() if k in ("no-key", "several-keys")),
        "attributedUnits": len(units),
        "unattributed": dict(unattributed),
        "cards": len(rows),
        "cardsWithRunTrailers": sum(1 for r in rows if r["runs"]),
        "cardsWithDossierBrief": len(with_brief),
        "byKindAndBand": by_band,
        "codeRunsBySizeBin": bins,
        "codeBandsByPeriod": periods,
        "codeRuleBands": rule_bands,
        "codeMedianChangedLines": pct([r["changedLines"] for r in code], .5),
        "briefMatched": {
            "briefChars": summary([r["briefChars"] for r in with_brief]),
            "changedLines": summary([r["changedLines"] for r in with_brief]),
            "runs": summary([r["runs"] for r in with_brief if r["runs"]]),
            "tertiles": brief_tertiles,
            "spearmanBriefToLines": spearman([r["briefChars"] for r in ranked], [r["changedLines"] for r in ranked]),
            "spearmanBriefToRuns": spearman([r["briefChars"] for r in ranked], [r["runs"] for r in ranked]),
        },
        "spearmanLinesToRunsCode": spearman([r["changedLines"] for r in code], [r["runs"] for r in code]),
        "codeCardsWithRuns": len(code),
        "rows": rows,
    }
    text = json.dumps(result, indent=1, ensure_ascii=False)
    out = opts.get("--out")
    if out:
        with open(out, "w", encoding="utf-8") as handle:
            handle.write(text + "\n")
    else:
        print(text)
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
