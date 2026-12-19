#!/usr/bin/env python3
"""Re-check of the backend cut plan against a later develop commit and the AGT-4750 test split.

    python3 -I docs/backend-cut-plan/analysis/recheck.py [--at REV] [--out DIR]

Read-only on the repository and without a build: only git objects and the committed data
files of the Dossier are read. Standard library only; the output is deterministic.

Inputs
------
../data/summary.json, map/files.csv, areas.csv, shared-to-feature.csv, cut-plan.json,
cut-plan-actions.csv, recompile-model.csv, coupling/card-areas.csv, coupling/summary.json
    the compiler measurement at its subject commit S
tools/dependency-map/backend-tests.plan.json at REV
    the reviewed AGT-4750 split plan (file placements of backend.Tests)
git objects of S and REV, and the first-parent history of the change-coupling window
    (card attribution as in cochange.py)

Definitions
-----------
Lines           physical lines as Roslyn counts them (line breaks + 1), the measure of
                map/files.csv; the script recounts S and fails unless every file matches.
Area            the area of map/files.csv: backend/Features/<Area>, backend/Shared,
                backend/Host; other backend .cs files are (root).
Textual state   a Shared -> feature row is "present" when its file exists at REV, still names
                the referenced member or type, and the target area still declares the type;
                a planned type action is "present" when its file still declares the type.
                Both are name checks, not a compiler measurement, and both must hold at S.
AGT-4750 test   backend.Tests split as the plan places its files, every project compiling the
recompile       shared module files and, as the plan's shared props do, referencing the whole
                backend. Per card of the window: a declaration change in any backend area
                rebuilds every test project; a card that changes tests but no declaration
                rebuilds the projects of its changed test files plus Guards, and all projects
                for a Support, module, project or fixture file. Changes in the other test
                folders count as in the recompile model: they charge backend.Tests too.
                runner.Tests is charged exactly as in the recompile model. The difference to
                the "as today" column does not depend on the step, so the column is
                "as today" plus the mean difference per card.

Outputs in --out (default ../data/recheck)
------------------------------------------
drift.csv, shared-to-feature.csv, shared-added-names.csv, actions.csv, paths.csv,
test-projects.csv, test-recompile.csv, test-only-cards.csv, summary.json
"""

import argparse
import collections
import csv
import importlib.util
import json
import os
import re
import statistics
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
DOSSIER = os.path.dirname(HERE)
DATA = os.path.join(DOSSIER, 'data')
PLAN_PATH = 'tools/dependency-map/backend-tests.plan.json'
TEST_ROOT = 'backend.Tests/'
OTHER_TEST_ROOTS = ('backend.Isolated.Tests/', 'runner.Tests/', 'task-server.Tests/')
RE_BREAK = re.compile('\r\n|[\r\n\u0085\u2028\u2029]')
RE_DECL = re.compile(r'\b(?:record\s+(?:struct|class)|class|record|struct|interface|enum)\s+(\w+)'
                     r'|\bdelegate\s+[^;(=]*?\b(\w+)\s*[<(]')
RE_WORD = re.compile(r'\b[A-Z]\w*\b')
TOP_FOLDERS = ('backend', 'backend.Tests', 'backend.Isolated.Tests', 'runner', 'runner.Tests',
               'task-server', 'task-server.Tests', 'tools', 'docs', 'scripts', 'frontend', 'cli-hosting',
               'orchestrator-engine', 'orchestration-decisions', 'contracts', 'operations-server',
               'update-service', 'retention', 'testsupport')
RE_PATH = re.compile(r'(?<![\w./-])((?:%s)/[A-Za-z0-9_./*-]*[A-Za-z0-9_*])' % '|'.join(
    re.escape(t) for t in sorted(TOP_FOLDERS, key=len, reverse=True)))
RE_ROOT_FILE = re.compile(r'(?<![\w./-])(agent-taskboard\.sln|AGENTS\.md)\b')
PATH_SOURCES = ('index.html', 'workbench.json', 'analysis/README.md', 'analysis/run.sh', 'data/README.md')


def load_cochange():
    spec = importlib.util.spec_from_file_location('cochange', os.path.join(HERE, 'cochange.py'))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class Repo:
    def __init__(self, root):
        self.root = root
        self.env = {k: v for k, v in os.environ.items() if k not in ('GIT_DIR', 'GIT_WORK_TREE', 'GIT_INDEX_FILE')}
        self.env['GIT_OPTIONAL_LOCKS'] = '0'

    def __call__(self, args, stdin=None):
        proc = subprocess.run(['git', '--no-pager', '-C', self.root, '-c', 'core.quotePath=false'] + list(args),
                              input=stdin, capture_output=True, env=self.env)
        if proc.returncode != 0:
            raise SystemExit('git %s failed: %s' % (' '.join(args[:3]), proc.stderr.decode('utf-8', 'replace')[-600:]))
        return proc.stdout

    def rev(self, name):
        return self(['rev-parse', '--verify', name + '^{commit}']).decode().strip()

    def tree(self, commit, *roots):
        """path -> blob id of every file under the roots at the commit."""
        out = self(['ls-tree', '-r', '-z', '--full-tree', commit, '--'] + list(roots)).decode('utf-8', 'replace')
        files = {}
        for entry in out.split('\0'):
            if not entry:
                continue
            meta, _, path = entry.partition('\t')
            mode, kind, blob = meta.split()
            if kind == 'blob':
                files[path] = blob
        return files

    def blobs(self, ids):
        """blob id -> bytes, in one batch."""
        ids = sorted(set(ids))
        if not ids:
            return {}
        raw = self(['cat-file', '--batch'], stdin=''.join(i + '\n' for i in ids).encode())
        out, pos = {}, 0
        for i in ids:
            end = raw.index(b'\n', pos)
            header = raw[pos:end].split()
            size = int(header[2])
            out[i] = raw[end + 1:end + 1 + size]
            pos = end + 1 + size + 1
        return out

    def exists(self, commit, paths):
        """path -> True when the path names a blob or tree at the commit."""
        paths = sorted(set(paths))
        if not paths:
            return {}
        out = self(['cat-file', '--batch-check'], stdin=''.join('%s:%s\n' % (commit, p) for p in paths).encode())
        lines = out.decode('utf-8', 'replace').splitlines()
        return {p: not line.endswith(' missing') for p, line in zip(paths, lines)}


def text_of(data):
    return data.decode('utf-8', 'replace').lstrip('﻿')


def physical_lines(data):
    return len(RE_BREAK.findall(text_of(data))) + 1


def area_of(path):
    parts = path.split('/')
    if parts[0] != 'backend' or not path.endswith('.cs'):
        return None
    if parts[1] == 'Features' and len(parts) >= 4:
        return parts[2]
    if parts[1] in ('Shared', 'Host') and len(parts) >= 3:
        return parts[1]
    return '(root)'


def simple_name(type_name):
    name = re.sub(r'<.*>', '', type_name)
    return name.rsplit('.', 1)[-1]


def symbol_name(symbol, type_name):
    """The name a reference to the symbol writes: the member name, or the type name for a type or constructor."""
    name = re.sub(r'\(.*\)$', '', re.sub(r'<[^<>]*>', '', symbol)).rsplit('.', 1)[-1]
    return simple_name(type_name) if name in ('', 'ctor', '#ctor', simple_name(type_name)) else name


def read_csv(path):
    with open(path, encoding='utf-8', newline='') as fh:
        return list(csv.DictReader(fh))


def write_csv(path, header, rows):
    with open(path, 'w', encoding='utf-8', newline='') as fh:
        w = csv.writer(fh, lineterminator='\n')
        w.writerow(header)
        w.writerows(rows)


def pct(num, den):
    return round(100.0 * num / den, 2) if den else None


def target_layout():
    """Area -> target project after the last step, and the project order bottom-up."""
    plan = json.load(open(os.path.join(DATA, 'cut-plan.json'), encoding='utf-8'))
    steps = plan['steps']
    order = list(steps[-1]['projectLines'])
    area_project, previous = {}, None
    for step in steps:
        if step['id'] == 'host':
            project = 'OrchestratorApi (Host)'
        elif step['newProjects']:
            project = step['newProjects'][0]
        else:
            project = previous
        for area in step['areas']:
            area_project[area] = project
        previous = project
    areas = [r['area'] for r in read_csv(os.path.join(DATA, 'areas.csv'))]
    for area in areas:
        area_project.setdefault(area, 'AgentStudio.Features')
    counts = collections.Counter(area_project[a] for a in areas)
    if len(order) != 17 or set(counts) != set(order) or counts['AgentStudio.Platform'] != 19 \
            or counts['AgentStudio.Apps'] != 16:
        raise SystemExit('target layout does not match the Dossier: %s' % dict(counts))
    return {a: area_project[a] for a in areas}, order


def main():
    ap = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    ap.add_argument('--at', default='HEAD', help='commit to re-check against (default HEAD)')
    ap.add_argument('--out', default=os.path.join(DATA, 'recheck'))
    args = ap.parse_args()

    git = Repo(subprocess.run(['git', '-C', HERE, 'rev-parse', '--show-toplevel'], capture_output=True,
                              text=True, check=True).stdout.strip())
    summary = json.load(open(os.path.join(DATA, 'summary.json'), encoding='utf-8'))
    subject = git.rev(summary['subject'])
    at = git.rev(args.at)
    os.makedirs(args.out, exist_ok=True)
    out = {'subject': subject, 'at': at,
           'commitsBetween': int(git(['rev-list', '--count', '%s..%s' % (subject, at)]).decode()),
           'firstParentCommitsBetween': int(git(['rev-list', '--count', '--first-parent',
                                                 '%s..%s' % (subject, at)]).decode())}

    # ---- 1. lines per file at S and REV, validated against the measurement -------------------
    roots = ('backend', 'backend.Tests', 'runner.Tests')
    tree_s, tree_at = git.tree(subject, *roots), git.tree(at, *roots)
    cs_s = {p: b for p, b in tree_s.items() if p.endswith('.cs')}
    cs_at = {p: b for p, b in tree_at.items() if p.endswith('.cs')}
    content = git.blobs(list(cs_s.values()) + list(cs_at.values()))
    lines_s = {p: physical_lines(content[b]) for p, b in cs_s.items()}
    lines_at = {p: physical_lines(content[b]) for p, b in cs_at.items()}

    measured = {r['file']: r for r in read_csv(os.path.join(DATA, 'map', 'files.csv'))}
    backend_s = {p for p in cs_s if p.startswith('backend/')}
    mismatch = [p for p in backend_s if p not in measured or int(measured[p]['physical_lines']) != lines_s[p]
                or measured[p]['area'] != area_of(p)]
    if mismatch:
        raise SystemExit('line or area recount differs from map/files.csv for %d files, e.g. %s'
                         % (len(mismatch), sorted(mismatch)[:5]))
    tests_s = {name: sum(n for p, n in lines_s.items() if p.startswith(name + '/'))
               for name in ('backend.Tests', 'runner.Tests')}
    if sum(tests_s.values()) != summary['tests']['linesAllTestProjects']:
        raise SystemExit('test lines at S %s differ from summary.json %s'
                         % (tests_s, summary['tests']['linesAllTestProjects']))

    # ---- 2. drift per area ----------------------------------------------------------------------
    areas = read_csv(os.path.join(DATA, 'areas.csv'))
    area_names = [r['area'] for r in areas]
    fixed = ('(root)', 'backend.Tests', 'runner.Tests')
    agg = {}
    for label, lines in (('s', lines_s), ('at', lines_at)):
        files, total = collections.Counter(), collections.Counter()
        for p, n in lines.items():
            key = area_of(p) or (p.split('/')[0] if p.split('/')[0] in fixed else None)
            if key:
                files[key] += 1
                total[key] += n
        agg[label] = (files, total)
    for r in areas:
        a = r['area']
        if agg['s'][0][a] != int(r['files']) or agg['s'][1][a] != int(r['physical_lines']):
            raise SystemExit('area %s recount differs from areas.csv' % a)
    keys = area_names + sorted(k for k in set(agg['at'][0]) if k not in area_names and k not in fixed) + list(fixed)
    drift_rows = []
    for k in keys:
        fs, ls = agg['s'][0][k], agg['s'][1][k]
        fa, la = agg['at'][0][k], agg['at'][1][k]
        state = 'new area' if fs == 0 and fa else 'area gone' if fa == 0 and fs else ''
        drift_rows.append([k, fs, ls, fa, la, la - ls, pct(la - ls, ls) if ls else '', state])
    write_csv(os.path.join(args.out, 'drift.csv'),
              ['area', 'files_at_subject', 'lines_at_subject', 'files_at_recheck', 'lines_at_recheck',
               'line_change', 'line_change_percent', 'state'], drift_rows)
    area_lines_s = sum(agg['s'][1][a] for a in area_names)
    area_lines_at = sum(v for k, v in agg['at'][1].items() if k not in fixed)
    big = sorted(((r[0], r[6]) for r in drift_rows if r[0] in area_names and r[2] >= 3000 and abs(r[5]) >= 0.05 * r[2]),
                 key=lambda x: -abs(x[1]))
    core16 = [r['area'] for r in areas if r['in_rough_16_area_core'] == '1']
    out['drift'] = {
        'areaLinesAtSubject': area_lines_s, 'areaLinesAtRecheck': area_lines_at,
        'areaLineChangePercent': pct(area_lines_at - area_lines_s, area_lines_s),
        'areaFilesAtSubject': sum(agg['s'][0][a] for a in area_names),
        'areaFilesAtRecheck': sum(v for k, v in agg['at'][0].items() if k not in fixed),
        'core16LinesAtSubject': sum(agg['s'][1][a] for a in core16),
        'core16LinesAtRecheck': sum(agg['at'][1][a] for a in core16),
        'newAreas': [r[0] for r in drift_rows if r[7] == 'new area'],
        'goneAreas': [r[0] for r in drift_rows if r[7] == 'area gone'],
        'areasOver3000LinesChangedBy5PercentOrMore': [{'area': a, 'percent': p} for a, p in big],
        'testLines': {k: {'subject': agg['s'][1][k], 'recheck': agg['at'][1][k]} for k in ('backend.Tests', 'runner.Tests')},
    }

    # declarations and text per backend file at S and REV (textual)
    def declared(data):
        return {m.group(1) or m.group(2) for m in RE_DECL.finditer(text_of(data))}
    decl = {label: {p: declared(content[b]) for p, b in files.items() if p.startswith('backend/')}
            for label, files in (('s', cs_s), ('at', cs_at))}
    texts = {label: {p: text_of(content[b]) for p, b in files.items() if p.startswith('backend/')}
             for label, files in (('s', cs_s), ('at', cs_at))}
    declared_in_area = {label: collections.defaultdict(set) for label in decl}
    for label, per_file in decl.items():
        for p, names in per_file.items():
            for n in names:
                declared_in_area[label][area_of(p)].add(n)

    def reference_state(label, f, name, type_name, area):
        if f not in texts[label]:
            return 'source file gone'
        if not re.search(r'\b%s\b' % re.escape(name), texts[label][f]):
            return 'name no longer in file'
        if simple_name(type_name) not in declared_in_area[label][area]:
            return 'type no longer declared in %s' % area
        return 'present'

    def action_state(label, f, name):
        if f not in decl[label]:
            return 'file gone'
        return 'present' if name in decl[label][f] else 'type no longer declared in file'

    # ---- 3. Shared -> feature rows at REV -----------------------------------------------------
    shared_rows, states = [], collections.Counter()
    for r in read_csv(os.path.join(DATA, 'shared-to-feature.csv')):
        name = symbol_name(r['target_symbol'], r['target_type'])
        args_ = (r['source_file'], name, r['target_type'], r['target_area'])
        if reference_state('s', *args_) != 'present':
            raise SystemExit('textual check does not find %s at the subject commit' % (args_,))
        state = reference_state('at', *args_)
        states[state] += 1
        shared_rows.append([r['source_file'], r['first_line'], r['target_area'], r['target_symbol'], name,
                            r['use'], state])
    write_csv(os.path.join(args.out, 'shared-to-feature.csv'),
              ['source_file', 'first_line_at_subject', 'target_area', 'target_symbol', 'name_checked', 'use',
               'state_at_recheck'], shared_rows)
    changed_shared = git(['diff', '--name-status', '--no-renames', subject, at, '--', 'backend/Shared']) \
        .decode('utf-8', 'replace').split('\n')
    shared_status = collections.Counter(line.split('\t')[0] for line in changed_shared if line.strip())
    feature_names = collections.defaultdict(set)
    for area, names in declared_in_area['at'].items():
        if area not in ('Shared', '(root)'):
            for n in names:
                feature_names[n].add(area)
    shared_names = declared_in_area['at']['Shared']
    added = git(['diff', '-U0', '--no-renames', '--no-color', subject, at, '--', 'backend/Shared']) \
        .decode('utf-8', 'replace')
    candidates, current = set(), None
    for line in added.split('\n'):
        if line.startswith('+++ '):
            current = line[6:] if line.startswith('+++ b/') else None
        elif line.startswith('+') and current and current.endswith('.cs'):
            code = line[1:].split('//', 1)[0]
            for word in RE_WORD.findall(code):
                if word in feature_names and word not in shared_names:
                    candidates.add((current, word, ' '.join(sorted(feature_names[word])), code.strip()))
    write_csv(os.path.join(args.out, 'shared-added-names.csv'),
              ['shared_file', 'name', 'declared_in_feature_areas', 'added_line'], sorted(candidates))
    out['sharedToFeature'] = {'rows': len(shared_rows), 'states': dict(sorted(states.items())),
                              'sharedFilesChanged': dict(sorted(shared_status.items())),
                              'featureTypeNamesInAddedSharedLines': len(candidates)}

    # ---- 4. planned type actions at REV -------------------------------------------------------
    per_step = collections.OrderedDict()
    for r in read_csv(os.path.join(DATA, 'cut-plan-actions.csv')):
        s = per_step.setdefault(r['step'], collections.Counter())
        s['actions'] += 1
        f, name = r['file'], simple_name(r['type'])
        if action_state('s', f, name) != 'present':
            raise SystemExit('textual check does not find %s in %s at the subject commit' % (name, f))
        s[action_state('at', f, name)] += 1
    action_rows = [[step, c['actions'], c['present'], c['file gone'], c['type no longer declared in file'],
                    pct(c['present'], c['actions'])] for step, c in per_step.items()]
    write_csv(os.path.join(args.out, 'actions.csv'),
              ['step', 'actions', 'present', 'file_gone', 'type_no_longer_declared_in_file', 'present_percent'],
              action_rows)
    total_actions = sum(r[1] for r in action_rows)
    out['actions'] = {'actions': total_actions, 'present': sum(r[2] for r in action_rows),
                      'fileGone': sum(r[3] for r in action_rows),
                      'typeNoLongerDeclaredInFile': sum(r[4] for r in action_rows),
                      'presentPercent': pct(sum(r[2] for r in action_rows), total_actions)}

    # ---- 5. repository paths the Dossier names ------------------------------------------------
    named = collections.defaultdict(set)
    for source in PATH_SOURCES:
        with open(os.path.join(DOSSIER, source), encoding='utf-8') as fh:
            text = fh.read()
        for m in list(RE_PATH.finditer(text)) + list(RE_ROOT_FILE.finditer(text)):
            path = m.group(1).rstrip('.')
            if '*' in path:
                path = path[:path.index('*')].rstrip('/')
            if path.startswith('docs/backend-cut-plan'):
                continue
            named[path].add(source)
    at_s, at_rev = git.exists(subject, named), git.exists(at, named)
    path_rows = []
    for p in sorted(named):
        state = 'exists' if at_rev[p] else 'gone since subject' if at_s[p] else 'not in the repository (planned)'
        path_rows.append([p, int(at_s[p]), int(at_rev[p]), state, ' '.join(sorted(named[p]))])
    write_csv(os.path.join(args.out, 'paths.csv'),
              ['path', 'at_subject', 'at_recheck', 'state', 'named_in'], path_rows)
    out['paths'] = {'named': len(path_rows),
                    'states': dict(sorted(collections.Counter(r[3] for r in path_rows).items())),
                    'goneSinceSubject': [r[0] for r in path_rows if r[3] == 'gone since subject'],
                    'planned': [r[0] for r in path_rows if r[3].startswith('not in')]}

    # ---- 6. AGT-4750 test projects and the target layout --------------------------------------
    plan = json.loads(git(['show', '%s:%s' % (at, PLAN_PATH)]))
    area_project, order = target_layout()
    layer = {p: i for i, p in enumerate(order)}
    features_layer = layer['AgentStudio.Features']

    def target_of(area):
        if not area:
            return '(no main area)'
        base = area.split('.', 1)[0] if area.startswith('Pipeline.') else area
        if base in area_project:
            return area_project[base]
        return '(backend root)' if base in ('Policies', 'Properties') else '(outside backend)'

    placed = {f['path']: f for f in plan['files']}
    shared_at_s = []
    for path in plan['shared']:
        if path in cs_s:
            shared_at_s.append(path)
        else:
            moved = TEST_ROOT + path.rsplit('/', 1)[-1]
            if moved in cs_s:
                shared_at_s.append(moved)
    test_files_s = {p for p in cs_s if p.startswith(TEST_ROOT)}
    unplaced_s = sorted(test_files_s - set(placed) - set(shared_at_s))
    if unplaced_s:
        raise SystemExit('backend.Tests files at S that the plan neither places nor shares: %s' % unplaced_s[:5])
    shared_lines = sum(lines_s[p] for p in shared_at_s)
    project_lines = collections.Counter()
    for path, f in placed.items():
        project_lines[f['project']] += lines_s.get(path, 0)
    names = [p['name'] for p in plan['projects']]
    for n in names:
        project_lines[n] += shared_lines
    all_projects = sum(project_lines.values())

    tp_rows = []
    for p in plan['projects']:
        mains = collections.Counter(f['area'] for f in plan['files'] if f['project'] == p['name'])
        targets = collections.Counter()
        for area, n in mains.items():
            targets[target_of(area)] += n
        in_layout = [t for t in targets if t in layer]
        top = max(in_layout, key=lambda t: layer[t]) if in_layout else ''
        above = sum(n for t, n in targets.items() if t in layer and layer[t] >= features_layer)
        tp_rows.append([p['name'], p['role'], p['files'], p['lines'], p['tests'], project_lines[p['name']],
                        ' '.join(p.get('areas', [])),
                        '; '.join('%s %d' % (t, n) for t, n in sorted(targets.items(), key=lambda x: (layer.get(x[0], 99), x[0]))),
                        top, above, pct(above, p['files'])])
    write_csv(os.path.join(args.out, 'test-projects.csv'),
              ['test_project', 'role', 'files', 'lines_in_plan', 'tests', 'lines_at_subject_with_shared_sources',
               'configured_areas', 'target_projects_of_main_areas_with_files', 'highest_target_project',
               'files_with_main_area_at_or_above_features', 'share_at_or_above_features_percent'], tp_rows)

    # ---- 7. recompile model with backend.Tests split as planned (shared references) ------------
    cc = load_cochange()
    window = json.load(open(os.path.join(DATA, 'coupling', 'summary.json'), encoding='utf-8'))['window']
    if git.rev(window['end_sha']) != subject:
        raise SystemExit('change-coupling window does not end at the subject commit')
    cgit = cc.Git(git.root)
    sel = ['--first-parent', '--since=' + window['since'], subject]
    commits = cc.parse_meta(cgit(['log', '--no-show-signature', '--format=' + cc.META_FMT] + sel))
    raw = cc.raw_pass(cgit, sel)
    cc.assign_cards(cgit, commits, 'prefix')
    card_paths = collections.defaultdict(set)
    for c in commits:
        for _, paths in raw[c.sha][1]:
            card_paths[c.card].update(paths)

    real = set(area_names)
    cards = []
    for r in read_csv(os.path.join(DATA, 'coupling', 'card-areas.csv')):
        touched = set(r['areas'].split()) & real
        if not touched:
            continue
        tests_flag = r['touches_backend_tests'] == '1'
        changed = card_paths.get(r['card'])
        if changed is None or tests_flag != any(p.startswith((TEST_ROOT,) + OTHER_TEST_ROOTS) for p in changed):
            raise SystemExit('card %s: recomputed test paths disagree with card-areas.csv' % r['card'])
        cards.append((r['card'], bool(set(r['api_change_areas'].split()) & real), tests_flag, changed))
    model = read_csv(os.path.join(DATA, 'recompile-model.csv'))
    if len(cards) != int(model[0]['backend_cards']):
        raise SystemExit('backend cards %d differ from recompile-model.csv %s' % (len(cards), model[0]['backend_cards']))

    bt, rt = tests_s['backend.Tests'], tests_s['runner.Tests']
    today, split, test_only = [], [], []
    for card, api, tests_flag, changed in cards:
        if not (api or tests_flag):
            today.append(0)
            split.append(0)
            continue
        today.append(bt + rt)
        if api:
            split.append(all_projects + rt)
            continue
        hit, everything = set(), False
        for p in changed:
            if p.startswith(TEST_ROOT):
                f = placed.get(p)
                if f is None or f['project'] == 'Support':
                    everything = True
                else:
                    hit.update((f['project'], 'Guards'))
            elif p.startswith(OTHER_TEST_ROOTS):
                everything = True
        projects = set(names) if everything else hit
        cost = sum(project_lines[n] for n in projects) + rt
        split.append(cost)
        test_only.append([card, sum(1 for p in changed if p.startswith(TEST_ROOT)),
                          sum(1 for p in changed if p.startswith(OTHER_TEST_ROOTS)),
                          'all' if everything else ' '.join(sorted(hit)), bt + rt, cost])
    n = len(cards)
    test_mean_today = statistics.mean(today)
    for row in model:
        expected = int(row['mean_lines_with_test_projects_as_today']) - int(row['mean_lines_per_backend_card'])
        if abs(expected - test_mean_today) > 1.5:
            raise SystemExit('test share of the as-today column differs at step %s: %s vs %.1f'
                             % (row['step'], expected, test_mean_today))
    delta = statistics.mean(split) - test_mean_today
    base_today = int(model[0]['mean_lines_with_test_projects_as_today'])
    rec_rows = []
    for row in model:
        t = int(row['mean_lines_with_test_projects_as_today'])
        m = int(row['mean_lines_with_tests_mirrored'])
        s = round(t + delta)
        rec_rows.append([row['order'], row['step'], row['mean_lines_per_backend_card'], t, s, m,
                         pct(base_today - t, base_today), pct(base_today - s, base_today), pct(base_today - m, base_today)])
    write_csv(os.path.join(args.out, 'test-recompile.csv'),
              ['order', 'step', 'mean_backend_lines', 'mean_with_tests_as_today',
               'mean_with_tests_agt4750_shared_references', 'mean_with_tests_mirrored',
               'saving_as_today_percent', 'saving_agt4750_shared_references_percent', 'saving_mirrored_percent'],
              rec_rows)
    write_csv(os.path.join(args.out, 'test-only-cards.csv'),
              ['card', 'backend_tests_paths', 'other_test_paths', 'agt4750_projects_rebuilt',
               'test_lines_as_today', 'test_lines_agt4750'], sorted(test_only))
    partial = [r for r in test_only if r[3] != 'all']
    out['testSplit'] = {
        'planBaseCommit': plan['baseCommit'], 'planAt': at,
        'projects': len(names), 'filesPlaced': len(placed), 'sharedSources': len(plan['shared']),
        'linesInPlan': sum(p['lines'] for p in plan['projects']),
        'backendTestsFilesAtSubject': len(test_files_s), 'backendTestsLinesAtSubject': bt,
        'filesAtSubjectPlaced': len(test_files_s & set(placed)), 'filesAtSubjectShared': len(shared_at_s),
        'filesPlacedNotAtSubject': sorted(set(placed) - test_files_s),
        'sharedSourceLinesAtSubject': shared_lines,
        'linesAllProjectsWithSharedSources': all_projects,
        'backendCards': n,
        'cardsRebuildingTests': sum(1 for c in cards if c[1] or c[2]),
        'cardsWithDeclarationChange': sum(1 for c in cards if c[1]),
        'cardsChangingTestsOnly': len(test_only),
        'testOnlyCardsRebuildingSomeProjects': len(partial),
        'meanTestLinesPerCardAsToday': round(test_mean_today),
        'meanTestLinesPerCardAgt4750SharedReferences': round(statistics.mean(split)),
        'columnDelta': round(delta),
        'baselineAsToday': base_today,
        'baselineAgt4750SharedReferences': rec_rows[0][4],
        'finalAsToday': rec_rows[-1][3], 'finalAgt4750SharedReferences': rec_rows[-1][4],
        'finalMirrored': rec_rows[-1][5],
        'savingPercent': {'asToday': rec_rows[-1][6], 'agt4750SharedReferences': rec_rows[-1][7],
                          'mirrored': rec_rows[-1][8]},
    }
    with open(os.path.join(args.out, 'summary.json'), 'w', encoding='utf-8') as fh:
        json.dump(out, fh, indent=1, ensure_ascii=False)
        fh.write('\n')
    print(json.dumps(out, indent=1, ensure_ascii=False))
    return 0


if __name__ == '__main__':
    sys.exit(main())
