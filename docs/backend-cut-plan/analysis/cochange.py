#!/usr/bin/env python3
"""Card-level co-change data set from the first-parent history of a git commit.

    python3 -I cochange.py --repo REPO --end SHA --since ISO_DATE --out DIR

Read-only on the repository: only `git log`, `git cat-file` and `git rev-parse`
are used, in a handful of batched calls (no per-file or per-commit processes).
Standard library only. Output is deterministic (no timestamps, sorted rows).

Definitions
-----------
Window        `git log --first-parent --since=ISO_DATE END` (committer date >= since).
Changed files diff of the commit against its FIRST parent (also for merges),
              renames NOT detected: a rename is a delete plus an add and both paths
              count as changed files (so cross-area moves touch both areas).
Card          `Integrate AGT-N: ...`            -> AGT-N                (kind integrate)
              `Integrate net change from <sha>` -> `Agent-Studio-Task:` trailer of the commit
                  named by the `Agent-Studio-Net-Change-Of:` trailer, else the AGT-N PREFIX of
                  its subject, else `net:<sha8>`; also `net:<sha8>` when that commit does not
                  exist in the object database ("not reachable")      (kind net-change)
              any other commit                  -> `Agent-Studio-Task:` trailer, else first AGT-N in
                  the subject, else `commit:<sha8>`  (kind direct; dossier-accept for subjects
                  starting with `chore(dossier)`)
              Trailers are read from any `Agent-Studio-Task: X` line of the message body.
              A card's change set is the union of the files of all its window commits.
Area          backend/Features/<Area>/*.cs -> <Area>; backend/Shared/*.cs -> Shared;
              backend/Host/*.cs -> Host; every other path under backend/ (including every
              non-.cs file) -> backend-root; backend.Tests, backend.Isolated.Tests,
              runner.Tests, task-server.Tests -> test:<top folder>; anything else -> other:<top>.
              "Backend areas" are the areas of paths under backend/ (backend-root included).
Lines         added/removed lines of backend/**/*.cs files only (`git log --numstat`, default 3-line
              context, myers), summed over the commits of a card (and per area for the area table).
API change    per (card, backend area), from the zero-context diff (`git log -p -U0`): a .cs file of
              the area was added or deleted in one of the card's commits, or an added/removed .cs
              line of the area (trimmed text not starting with // or *) matches
              `^\\s*(public|internal|protected)\\b` or
              `^\\s*((sealed|static|abstract|partial|readonly|file|ref)\\s+)*(class|record|struct|interface|enum)\\s+\\w`.
              (A zero-context diff can align lines differently from a 3-line-context one, so its
              +/- line counts may differ by a few lines from --numstat; the counts are not mixed.)
Timestamps    committer dates, normalised to UTC (+00:00).

Outputs in --out: commits.csv, card-areas.csv, cochange.csv, area-frequency.csv, summary.json.
"""

import argparse
import csv
import datetime as dt
import json
import os
import re
import subprocess
import sys
from collections import Counter, defaultdict
from itertools import combinations

TEST_ROOTS = ('backend.Tests', 'backend.Isolated.Tests', 'runner.Tests', 'task-server.Tests')
CLAIM_PERCENT = 59

RE_INTEGRATE = re.compile(r'^Integrate (AGT-\d+):')
RE_NET_SUBJECT = re.compile(r'^Integrate net change from ([0-9a-fA-F]{4,40})\b')
RE_NET_TRAILER = re.compile(r'^Agent-Studio-Net-Change-Of:[ \t]*([0-9a-fA-F]{4,40})[ \t\r]*$', re.M)
RE_TASK_TRAILER = re.compile(r'^Agent-Studio-Task:[ \t]*(\S+)[ \t\r]*$', re.M)
RE_AGT = re.compile(r'AGT-\d+')
RE_API_MEMBER = re.compile(r'^\s*(public|internal|protected)\b')
RE_API_TYPE = re.compile(
    r'^\s*((sealed|static|abstract|partial|readonly|file|ref)\s+)*(class|record|struct|interface|enum)\s+\w')
RE_RAW = re.compile(r'^:\d{6} \d{6} [0-9a-f]+ [0-9a-f]+ ([A-Z])\d*$')
RE_NUMSTAT = re.compile(r'^(\d+|-)\t(\d+|-)\t(.*)$', re.S)

META_FMT = '%x1eC%H%x1f%P%x1f%ct%x1f%s%x1f%b'
RAW_FMT = '%x01C%H%x1f%P'
PATCH_FMT = '%x01C%H'
# Options that make the diff output independent of user/repo configuration.
LOG_COMMON = ['--no-show-signature', '--diff-merges=first-parent', '--no-renames', '--no-ext-diff',
              '--no-textconv', '--no-color', '--no-abbrev', '-a', '--diff-algorithm=myers',
              '--src-prefix=a/', '--dst-prefix=b/']
BACKEND_CS = 'backend/*.cs'  # git pathspec (no glob magic): '*' also matches '/'


class Git:
    def __init__(self, repo):
        self.repo = repo
        self.env = {k: v for k, v in os.environ.items()
                    if k not in ('GIT_DIR', 'GIT_WORK_TREE', 'GIT_INDEX_FILE')}
        self.env['GIT_OPTIONAL_LOCKS'] = '0'
        self.calls = 0

    def __call__(self, args, stdin=None):
        cmd = ['git', '--no-pager', '-C', self.repo, '-c', 'core.quotePath=false', '-c', 'diff.context=3',
               '-c', 'diff.interHunkContext=0'] + list(args)
        proc = subprocess.run(cmd, input=stdin, capture_output=True, env=self.env)
        self.calls += 1
        if proc.returncode != 0:
            raise SystemExit('git %s failed (%d): %s' % (
                ' '.join(args[:4]), proc.returncode, proc.stderr.decode('utf-8', 'replace')[-800:]))
        return proc.stdout


class Commit:
    __slots__ = ('sha', 'parents', 'ct', 'subject', 'body', 'kind', 'card', 'ref', 'ref_how',
                 'paths', 'cs', 'areas', 'touches_backend', 'tests', 'api', 'lines')

    def __init__(self, sha, parents, ct, subject, body):
        self.sha, self.parents, self.ct, self.subject, self.body = sha, parents, ct, subject, body
        self.kind = self.card = self.ref = self.ref_how = None
        self.paths = []
        self.cs = set()
        self.areas = set()
        self.touches_backend = False
        self.tests = False
        self.api = set()
        self.lines = {}


class Card:
    def __init__(self, name):
        self.name = name
        self.commits = 0
        self.first = self.last = None
        self.cs = set()
        self.areas = set()
        self.api = set()
        self.tests = False
        self.lines = defaultdict(lambda: [0, 0])

    def add(self, c):
        self.commits += 1
        self.first = c.ct if self.first is None else min(self.first, c.ct)
        self.last = c.ct if self.last is None else max(self.last, c.ct)
        self.cs.update(c.cs)
        self.areas.update(c.areas)
        self.api.update(c.api)
        self.tests = self.tests or c.tests
        for area, (added, removed) in c.lines.items():
            self.lines[area][0] += added
            self.lines[area][1] += removed

    @property
    def added(self):
        return sum(v[0] for v in self.lines.values())

    @property
    def removed(self):
        return sum(v[1] for v in self.lines.values())


# --------------------------------------------------------------------------- helpers

def iso_utc(epoch):
    return dt.datetime.fromtimestamp(epoch, dt.timezone.utc).isoformat()


def is_backend_cs(path):
    return path.startswith('backend/') and path.endswith('.cs')


def area_of(path):
    parts = path.split('/')
    top = parts[0]
    if top == 'backend' and len(parts) > 1:
        if path.endswith('.cs'):
            if parts[1] == 'Features' and len(parts) >= 4:
                return parts[2]
            if parts[1] in ('Shared', 'Host') and len(parts) >= 3:
                return parts[1]
        return 'backend-root'
    if top in TEST_ROOTS and len(parts) > 1:
        return 'test:' + top
    return 'other:' + (top if len(parts) > 1 else '(root)')


def card_sort_key(name):
    m = re.fullmatch(r'AGT-(\d+)', name)
    return (0, int(m.group(1)), '') if m else (1, 0, name)


def card_type(name):
    if name.startswith('net:'):
        return 'net'
    if name.startswith('commit:'):
        return 'commit'
    return 'AGT' if RE_AGT.fullmatch(name) else 'other'


def task_trailer(body):
    found = RE_TASK_TRAILER.findall(body)
    return found[0] if found else None


def api_line(text):
    """True when an added/removed .cs line declares a non-private member or a type."""
    text = text.lstrip('\ufeff')
    trimmed = text.strip()
    if trimmed.startswith('//') or trimmed.startswith('*'):
        return False
    return bool(RE_API_MEMBER.match(text) or RE_API_TYPE.match(text))


def pct(num, den):
    return round(100.0 * num / den, 2) if den else None


# --------------------------------------------------------------------------- git readers

def parse_meta(raw):
    out = []
    for rec in raw.decode('utf-8', 'replace').split('\x1eC')[1:]:
        sha, parents, ct, subject, body = rec.split('\x1f', 4)
        out.append(Commit(sha, parents.split(), int(ct), subject, body))
    return out


def parse_raw(raw):
    """git log --raw -z output -> {sha: (parents, [(status, [paths])])} in log order."""
    out = {}
    for chunk in raw.decode('utf-8', 'replace').split('\x01C')[1:]:
        head, _, rest = chunk.partition('\x00')
        sha, _, parents = head.partition('\x1f')
        toks = rest.split('\x00')
        if toks and toks[0].startswith('\n'):
            toks[0] = toks[0][1:]
        entries, i = [], 0
        while i < len(toks):
            tok = toks[i]
            if tok == '':
                i += 1
                continue
            m = RE_RAW.match(tok)
            if not m:
                raise SystemExit('unparsable raw entry for %s: %r' % (sha[:8], tok[:80]))
            status = m.group(1)
            n = 2 if status in 'RC' else 1
            entries.append((status, toks[i + 1:i + 1 + n]))
            i += 1 + n
        out[sha] = (parents.split(), entries)
    return out


def header_path(line):
    """Path of a `diff --git a/P b/P` header (renames are disabled, both halves are equal)."""
    s = line[len('diff --git '):]
    length = (len(s) - 5) // 2
    path = s[2:2 + length]
    if s != 'a/%s b/%s' % (path, path):
        raise SystemExit('unparsable diff header (quoted path?): %r' % line[:200])
    return path


def parse_patch(raw):
    """git log -p -U0 output -> {sha: {path: True when an added/removed line declares API}}.

    Header lines (`--- a/..`, `+++ b/..`) precede the first `@@` of a file section; after it every
    line starting with `+` or `-` is content, up to the next `diff --git` line.
    """
    out = {}
    for chunk in raw.decode('utf-8', 'replace').split('\x01C')[1:]:
        head, _, body = chunk.partition('\n')
        files, cur, in_hunk = {}, None, False
        for line in body.split('\n'):
            if line.startswith('diff --git '):
                cur = header_path(line)
                files.setdefault(cur, False)
                in_hunk = False
            elif cur is None:
                continue
            elif not in_hunk:
                in_hunk = line.startswith('@@')
            elif (line.startswith('+') or line.startswith('-')) and not files[cur] and api_line(line[1:]):
                files[cur] = True
        out[head.strip()] = files
    return out


def parse_numstat(raw):
    out = {}
    for chunk in raw.decode('utf-8', 'replace').split('\x01C')[1:]:
        sha, _, rest = chunk.partition('\x00')
        files = {}
        for tok in rest.split('\x00'):
            tok = tok.lstrip('\n')
            if not tok:
                continue
            m = RE_NUMSTAT.match(tok)
            if not m:
                raise SystemExit('unparsable numstat entry for %s: %r' % (sha[:8], tok[:80]))
            added, removed, path = m.groups()
            files[path] = (0 if added == '-' else int(added), 0 if removed == '-' else int(removed))
        out[sha.strip()] = files
    return out


def log_list(git, args):
    out = git(['log', '--no-show-signature', '--format=%H%x1f%P%x1f%ct'] + args).decode()
    rows = []
    for line in out.splitlines():
        sha, parents, ct = line.split('\x1f')
        rows.append((sha, parents.split(), int(ct)))
    return rows


def touch_backend(entries):
    return any(p.startswith('backend/') for _, paths in entries for p in paths)


def raw_pass(git, args):
    """-> {sha: (parents, entries)} for `git log <args>` diffed against the first parent."""
    return parse_raw(git(['log'] + LOG_COMMON + ['--raw', '-z', '--format=' + RAW_FMT] + args))


# --------------------------------------------------------------------------- card assignment

def resolve_objects(git, names):
    """name -> full sha of the commit it denotes, or None when it is not in the object database."""
    if not names:
        return {}
    out = git(['cat-file', '--batch-check'],
              stdin=''.join('%s^{commit}\n' % n for n in names).encode()).decode().splitlines()
    res = {}
    for name, line in zip(names, out):
        parts = line.split()
        res[name] = parts[0] if len(parts) >= 3 and parts[1] == 'commit' else None
    return res


def load_commits(git, shas):
    if not shas:
        return {}
    out = git(['log', '--no-walk=unsorted', '--stdin', '--no-show-signature', '--format=' + META_FMT],
              stdin=''.join(s + '\n' for s in shas).encode())
    return {c.sha: c for c in parse_meta(out)}


def assign_cards(git, commits, net_match):
    wanted = []
    for c in commits:
        m = RE_INTEGRATE.match(c.subject)
        if m:
            c.kind, c.card = 'integrate', m.group(1)
            continue
        m = RE_NET_SUBJECT.match(c.subject)
        if m:
            t = RE_NET_TRAILER.search(c.body)
            c.kind, c.ref = 'net-change', (t.group(1) if t else m.group(1))
            wanted.append(c.ref)
            continue
        c.kind = 'dossier-accept' if c.subject.startswith('chore(dossier)') else 'direct'
        c.card = task_trailer(c.body)
        if not c.card:
            m = RE_AGT.search(c.subject)
            c.card = m.group(0) if m else 'commit:' + c.sha[:8]
    resolved = resolve_objects(git, sorted(set(wanted)))
    infos = load_commits(git, sorted({v for v in resolved.values() if v}))
    for c in commits:
        if c.kind != 'net-change':
            continue
        full = resolved[c.ref]
        card, how = None, 'unreachable'
        if full:
            ref = infos[full]
            card, how = task_trailer(ref.body), 'trailer'
            if not card:
                m = RE_AGT.match(ref.subject)
                card, how = (m.group(0) if m else None), 'subject-prefix'
                if not card and net_match == 'any':
                    m = RE_AGT.search(ref.subject)
                    card, how = (m.group(0) if m else None), 'subject-any'
                if not card:
                    how = ('net-fallback-agt-elsewhere-in-subject' if RE_AGT.search(ref.subject)
                           else 'net-fallback-no-agt-in-subject')
        c.card = card or 'net:' + (full or c.ref)[:8]
        c.ref_how = how


# --------------------------------------------------------------------------- main

def main():
    ap = argparse.ArgumentParser(description='Card-level co-change data set from first-parent git history.')
    ap.add_argument('--repo', required=True)
    ap.add_argument('--end', required=True, help='end commit (use a full SHA)')
    ap.add_argument('--since', required=True, help='ISO date, e.g. 2026-11-08T00:00:00+01:00')
    ap.add_argument('--out', required=True)
    ap.add_argument('--claim-since', default='2026-11-29T00:00:00+01:00',
                    help='start of the window of the backend-share claim check')
    ap.add_argument('--net-subject-match', choices=('prefix', 'any'), default='prefix',
                    help='how the subject of the commit referenced by a net-change commit yields a card: '
                         '"prefix" = AGT-N at the start (spec), "any" = first AGT-N anywhere in the subject')
    args = ap.parse_args()

    git = Git(args.repo)
    end = git(['rev-parse', '--verify', args.end + '^{commit}']).decode().strip()
    since_epoch = int(dt.datetime.fromisoformat(args.since).timestamp())
    claim_epoch = int(dt.datetime.fromisoformat(args.claim_since).timestamp())
    os.makedirs(args.out, exist_ok=True)

    # ---- 1. window, metadata, changed files, patches -------------------------------------------
    sel = ['--first-parent', '--since=' + args.since, end]
    commits = parse_meta(git(['log', '--no-show-signature', '--format=' + META_FMT] + sel))
    if not commits:
        raise SystemExit('no commits in the window')
    raw = raw_pass(git, sel)
    if [c.sha for c in commits] != list(raw):
        raise SystemExit('metadata and raw passes disagree on the commit list')
    patch = parse_patch(git(['log'] + LOG_COMMON + ['-U0', '-p', '--format=' + PATCH_FMT] + sel + ['--', BACKEND_CS]))
    numstat = parse_numstat(git(['log'] + LOG_COMMON + ['--numstat', '-z', '--format=' + PATCH_FMT]
                                + sel + ['--', BACKEND_CS]))

    assign_cards(git, commits, args.net_subject_match)

    for c in commits:
        for status, paths in raw[c.sha][1]:
            for p in paths:
                if p not in c.paths:
                    c.paths.append(p)
            if status in 'ADRC':  # a .cs file of the area was added, deleted or renamed
                c.api.update(area_of(p) for p in paths if is_backend_cs(p))
        c.cs = {p for p in c.paths if is_backend_cs(p)}
        c.areas = {area_of(p) for p in c.paths if p.startswith('backend/')}
        c.touches_backend = any(p.startswith('backend/') for p in c.paths)
        c.tests = any(area_of(p).startswith('test:') for p in c.paths)
        api_files, line_files = patch.get(c.sha, {}), numstat.get(c.sha, {})
        if set(api_files) != c.cs or set(line_files) != c.cs:
            raise SystemExit('patch/numstat passes and raw pass disagree on the .cs files of %s' % c.sha[:8])
        for p, api in api_files.items():
            if api:
                c.api.add(area_of(p))
        for p, (added, removed) in line_files.items():
            cur = c.lines.setdefault(area_of(p), [0, 0])
            cur[0] += added
            cur[1] += removed
    if set(patch) != {c.sha for c in commits if c.cs} or set(numstat) != set(patch):
        raise SystemExit('commit sets of the patch/numstat passes and the raw pass disagree')

    # ---- 2. cards -------------------------------------------------------------------------------
    cards = {}
    for c in commits:
        cards.setdefault(c.card, Card(c.card)).add(c)
    ordered_cards = sorted(cards.values(), key=lambda k: card_sort_key(k.name))

    # ---- 3. co-change and area tables ----------------------------------------------------------
    area_cards, area_api, pair_cards = Counter(), Counter(), Counter()
    area_lines = defaultdict(lambda: [0, 0])
    area_commits = Counter()
    for k in cards.values():
        names = sorted(k.areas)
        for a in names:
            area_cards[a] += 1
            if a in k.api:
                area_api[a] += 1
            area_lines[a][0] += k.lines[a][0] if a in k.lines else 0
            area_lines[a][1] += k.lines[a][1] if a in k.lines else 0
        for a, b in combinations(names, 2):
            pair_cards[(a, b)] += 1
    for c in commits:
        for a in c.areas:
            area_commits[a] += 1

    # ---- 4. CSV output --------------------------------------------------------------------------
    def write_csv(name, header, rows):
        with open(os.path.join(args.out, name), 'w', encoding='utf-8', newline='') as fh:
            w = csv.writer(fh, lineterminator='\n')
            w.writerow(header)
            w.writerows(rows)

    write_csv('commits.csv',
              ['sha', 'committed_at', 'card', 'kind', 'files_changed', 'backend_cs_files_changed',
               'touches_backend', 'areas'],
              [[c.sha, iso_utc(c.ct), c.card, c.kind, len(c.paths), len(c.cs), int(c.touches_backend),
                ' '.join(sorted(c.areas))]
               for c in sorted(commits, key=lambda c: (c.ct, c.sha))])
    write_csv('card-areas.csv',
              ['card', 'first_committed_at', 'last_committed_at', 'commits', 'backend_cs_files_changed',
               'lines_added', 'lines_removed', 'areas', 'api_change_areas', 'touches_backend_tests'],
              [[k.name, iso_utc(k.first), iso_utc(k.last), k.commits, len(k.cs), k.added, k.removed,
                ' '.join(sorted(k.areas)), ' '.join(sorted(k.api)), int(k.tests)] for k in ordered_cards])
    pair_rows = sorted(pair_cards.items(), key=lambda kv: (-kv[1], kv[0]))
    write_csv('cochange.csv', ['area_a', 'area_b', 'cards_both', 'cards_a', 'cards_b'],
              [[a, b, n, area_cards[a], area_cards[b]] for (a, b), n in pair_rows])
    area_rows = sorted(area_cards, key=lambda a: (-area_cards[a], a))
    write_csv('area-frequency.csv',
              ['area', 'cards', 'cards_with_api_change', 'commits', 'lines_added', 'lines_removed'],
              [[a, area_cards[a], area_api[a], area_commits[a], area_lines[a][0], area_lines[a][1]]
               for a in area_rows])

    # ---- 5. summary -----------------------------------------------------------------------------
    def bucket_counts(sizes):
        counts = Counter('5+' if n >= 5 else str(n) for n in sizes)
        return {key: counts.get(key, 0) for key in ('1', '2', '3', '4', '5+')}

    backend_cards = [k for k in ordered_cards if k.areas]
    named = [len(k.areas - {'backend-root'}) for k in backend_cards if k.areas - {'backend-root'}]
    cs_cards = [k for k in ordered_cards if k.cs]
    api_cards = [k for k in cs_cards if k.api]

    # claim check on the window since --claim-since, three ways
    def share(rows):
        n = sum(1 for _, (_, entries) in rows.items() if touch_backend(entries))
        return {'touching_backend': n, 'commits': len(rows), 'share_percent': pct(n, len(rows))}

    claim_sel = ['--since=' + args.claim_since, end]
    fp_rows = raw_pass(git, ['--first-parent'] + claim_sel)
    nm_rows = raw_pass(git, ['--no-merges'] + claim_sel)
    all_rows = raw_pass(git, claim_sel)
    if set(nm_rows) != {s for s, (p, _) in all_rows.items() if len(p) <= 1} or not set(fp_rows) <= set(all_rows):
        raise SystemExit('claim-check commit sets are inconsistent')

    # does `git log --since` agree with a plain committer-date filter? (it stops walking at old commits)
    fp_all = log_list(git, ['--first-parent', end])
    every = log_list(git, [end])
    checks = {
        'window_matches_committer_date_filter': {s for s, _, t in fp_all if t >= since_epoch} == {c.sha for c in commits},
        'claim_first_parent_matches_date_filter': {s for s, _, t in fp_all if t >= claim_epoch} == set(fp_rows),
        'claim_all_commits_match_date_filter': {s for s, _, t in every if t >= claim_epoch} == set(all_rows),
        'claim_no_merges_match_date_filter': {s for s, p, t in every if t >= claim_epoch and len(p) <= 1} == set(nm_rows),
        'patch_numstat_and_raw_passes_agree': True,
    }
    net = [c for c in commits if c.kind == 'net-change']
    summary = {
        'window': {
            'since': args.since, 'since_utc': iso_utc(since_epoch), 'end_sha': end,
            'end_committed_at': iso_utc(commits[0].ct) if commits[0].sha == end else None,
            'oldest_commit_in_window': commits[-1].sha,
            'oldest_commit_committed_at': iso_utc(commits[-1].ct),
        },
        'first_parent_commits': len(commits),
        'commits_by_kind': dict(sorted(Counter(c.kind for c in commits).items())),
        'cards': len(cards),
        'cards_by_type': dict(sorted(Counter(card_type(k.name) for k in cards.values()).items())),
        'cards_touching_backend_any_path': len(backend_cards),
        'cards_touching_backend_cs': len(cs_cards),
        'cards_touching_backend_cs_by_type': dict(sorted(Counter(card_type(k.name) for k in cs_cards).items())),
        'backend_areas_per_card': {
            'basis': 'cards with any path under backend/ (areas include backend-root)',
            'cards': len(backend_cards), **bucket_counts([len(k.areas) for k in backend_cards])},
        'backend_areas_per_card_excluding_backend_root': {
            'basis': 'cards with at least one named area (backend-root ignored)',
            'cards': len(named), **bucket_counts(named)},
        'api_change': {
            'backend_cs_cards': len(cs_cards), 'cards_with_api_change': len(api_cards),
            'share_percent': pct(len(api_cards), len(cs_cards))},
        'net_change_commits': {
            'total': len(net), 'referenced_commit_resolution': dict(sorted(Counter(c.ref_how for c in net).items())),
            'subject_match_mode': args.net_subject_match},
        'claim_check': {
            'claim': '%d %% of develop commits since 29 November touch backend/' % CLAIM_PERCENT,
            'since': args.claim_since, 'end_sha': end,
            'first_parent_merges_diffed_against_first_parent': share(fp_rows),
            'all_reachable_no_merges': share(nm_rows),
            'all_reachable_incl_merges_first_parent_diff': share(all_rows),
        },
        'checks': checks,
    }
    with open(os.path.join(args.out, 'summary.json'), 'w', encoding='utf-8', newline='') as fh:
        json.dump(summary, fh, indent=2, ensure_ascii=False)
        fh.write('\n')

    # ---- 6. short report ------------------------------------------------------------------------
    p = print
    p('commits in window: %d   cards: %d   (%s)' % (len(commits), len(cards), summary['cards_by_type']))
    p('cards touching backend .cs: %d %s   with any backend path: %d' % (
        len(cs_cards), summary['cards_touching_backend_cs_by_type'], len(backend_cards)))
    p('areas per backend card: %s' % {k: v for k, v in summary['backend_areas_per_card'].items() if k != 'basis'})
    p('API change: %d of %d backend .cs cards (%s %%)' % (len(api_cards), len(cs_cards),
                                                          summary['api_change']['share_percent']))
    p('top 15 areas by cards:')
    for a in area_rows[:15]:
        p('  %-22s cards=%d api=%d commits=%d' % (a, area_cards[a], area_api[a], area_commits[a]))
    p('top 20 pairs by cards_both:')
    for (a, b), n in pair_rows[:20]:
        p('  %-20s %-20s both=%d a=%d b=%d' % (a, b, n, area_cards[a], area_cards[b]))
    for key in ('first_parent_merges_diffed_against_first_parent', 'all_reachable_no_merges',
                'all_reachable_incl_merges_first_parent_diff'):
        v = summary['claim_check'][key]
        p('claim %-46s %d / %d = %s %%' % (key, v['touching_backend'], v['commits'], v['share_percent']))
    p('checks: %s' % checks)
    p('git calls: %d' % git.calls)
    return 0


if __name__ == '__main__':
    sys.exit(main())
