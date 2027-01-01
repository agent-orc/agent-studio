#!/usr/bin/env python3
"""AGT-4752: derive the Dossier data files from the backend dependency map and git change coupling.

Inputs
  --map       output directory of DependencyMap (files.csv, types.csv, refs-by-file.csv, type-edges.csv,
              di.csv, modules.csv, endpoints.csv, resolves.csv, summary.json)
  --coupling  output directory of cochange.py (card-areas.csv, cochange.csv, area-frequency.csv, summary.json)
  --compile-seconds  measured Csc time of backend/OrchestratorApi.csproj, to convert lines to seconds
  --out       Dossier data directory

Standard library only; deterministic output (sorted rows, fixed float precision).
"""
import argparse
import collections
import csv
import json
import os
import statistics

# ---------------------------------------------------------------------------------------------
# Plan definition: target projects, bottom to top, and the ordered steps that reach them.
# ---------------------------------------------------------------------------------------------

# Areas the 6 December rough count put into the 16-area core (files >= 10 by type names).
ROUGH_CORE = ['Runner', 'Pipeline', 'Tasks', 'Git', 'Cli', 'Projects', 'Security', 'Shared', 'Docs',
              'Management', 'Operator', 'Deploy', 'Review', 'Registry', 'Tokens', 'Magazine']

# Small infrastructure areas the core uses; they become one Platform project below the core.
PLATFORM = ['Persistence', 'State', 'Configuration', 'Runtime', 'GeneratedFiles', 'ExecutionPreparation',
            'AdHoc', 'TaskAccess', 'Quota', 'TestRuns', 'Clients', 'Bus', 'Prompts', 'Secrets', 'Telemetry',
            'Diagnostics', 'QualityStudio', 'Areas', 'RegressionRadar']

# Consumers that only Host and other consumers use; extracted above the remaining feature project.
CONSUMERS_OWN = ['TeamMembers', 'Drift', 'Watcher', 'Supervisor', 'Analysis', 'Dispatch', 'Orchestrator']
APPS = ['Tags', 'Publishing', 'Connector', 'ProjectChat', 'Readiness', 'GitHubApp', 'ProjectGraph',
        'Projection', 'Design', 'Search', 'Companion', 'Proposals', 'DemoReplay', 'Admin', 'HostSetup',
        'Conversation']

PROJECT_NAMES = {
    'Shared': 'AgentStudio.Shared',
    'Platform': 'AgentStudio.Platform',
    'Git': 'AgentStudio.Git',
    'Security': 'AgentStudio.Security',
    'Cli': 'AgentStudio.Cli',
    'Tasks': 'AgentStudio.Tasks',
    'Pipeline': 'AgentStudio.Pipeline',
    'Features': 'AgentStudio.Features',
    'Apps': 'AgentStudio.Apps',
    'Host': 'OrchestratorApi (Host)',
    'Monolith': 'OrchestratorApi',
}


def build_steps(all_areas):
    """Ordered steps. Each step lists its layout (projects bottom to top) after the step."""
    features = [a for a in all_areas if a not in ('Shared', 'Host')]
    steps = []

    def layout(platform, core_libs, consumers, apps):
        lay = [('Shared', ['Shared'])]
        if platform:
            lay.append(('Platform', list(platform)))
        for name, areas in core_libs:
            lay.append((name, list(areas)))
        taken = set(platform) | {a for _, al in core_libs for a in al} | set(consumers) | set(apps)
        lay.append(('Features', [a for a in features if a not in taken]))
        if apps:
            lay.append(('Apps', list(apps)))
        for c in consumers:
            lay.append((c, [c]))
        lay.append(('Host', ['Host']))
        return lay

    steps.append(dict(id='baseline', title='Today: one project', kind='baseline',
                      layout=[('Monolith', list(all_areas))]))
    steps.append(dict(id='shared', title='Shared stops referencing features; AgentStudio.Shared', kind='cut',
                      layout=[('Shared', ['Shared']), ('Monolith', [a for a in all_areas if a != 'Shared'])]))
    steps.append(dict(id='host', title='Features stop referencing Host; Host becomes the composition root',
                      kind='cut', layout=layout([], [], [], [])))
    platform_leaves = ['Persistence', 'State', 'Configuration', 'Runtime', 'GeneratedFiles', 'ExecutionPreparation']
    steps.append(dict(id='platform', title='Platform project with the leaf infrastructure areas', kind='extract',
                      layout=layout(platform_leaves, [], [], [])))
    platform = list(platform_leaves)
    for group_id, group in [('platform-services', ['AdHoc', 'TaskAccess', 'Quota', 'TestRuns', 'Clients', 'Bus']),
                            ('platform-prompts-secrets', ['Prompts', 'Secrets', 'Telemetry']),
                            ('platform-diagnostics', ['Diagnostics', 'QualityStudio', 'Areas', 'RegressionRadar'])]:
        platform += group
        steps.append(dict(id=group_id, title='Platform: ' + ', '.join(group), kind='extract',
                          layout=layout(platform, [], [], [])))
    core = []
    for cid, name, areas, title in [
        ('core-git', 'Git', ['Git'], 'Git stops referencing Tasks, Pipeline and Runner; AgentStudio.Git'),
        ('core-security', 'Security', ['Security'], 'Security below the features; AgentStudio.Security'),
        ('core-cli', 'Cli', ['Cli'], 'Cli below the features; AgentStudio.Cli'),
        ('core-tasks', 'Tasks', ['Tasks', 'Projects', 'Registry'],
         'Tasks stops referencing Runner and Pipeline; AgentStudio.Tasks with Projects and Registry'),
        ('core-pipeline', 'Pipeline', ['Pipeline', 'Review'],
         'Pipeline stops referencing Runner; AgentStudio.Pipeline with Review'),
    ]:
        core.append((name, areas))
        steps.append(dict(id=cid, title=title, kind='cut', layout=layout(platform, list(core), [], [])))
    consumers = []
    for c in ['Drift', 'Supervisor', 'Watcher']:
        consumers.append(c)
        steps.append(dict(id=f'consumer-{c.lower()}', title=f'{c} as its own project above the features',
                          kind='extract', layout=layout(platform, list(core), list(consumers), [])))
    zero_in = ['Design', 'Search', 'Companion', 'Proposals', 'DemoReplay', 'Admin', 'HostSetup', 'Conversation',
               'ProjectGraph', 'Connector']
    steps.append(dict(id='apps', title='Apps project with the consumers nothing else uses', kind='extract',
                      layout=layout(platform, list(core), list(consumers), zero_in)))
    apps = zero_in + ['Tags', 'Publishing', 'ProjectChat', 'Readiness', 'GitHubApp', 'Projection']
    steps.append(dict(id='apps-rest', title='Remaining small consumers into Apps', kind='extract',
                      layout=layout(platform, list(core), list(consumers), apps)))
    for c in ['Analysis', 'Dispatch', 'Orchestrator', 'TeamMembers']:
        consumers.append(c)
        steps.append(dict(id=f'consumer-{c.lower()}', title=f'{c} as its own project above the features',
                          kind='extract', layout=layout(platform, list(core), list(consumers), apps)))
    return steps


# ---------------------------------------------------------------------------------------------
# Loading
# ---------------------------------------------------------------------------------------------

def read_csv(path):
    with open(path, newline='', encoding='utf-8') as f:
        return list(csv.DictReader(f))


def write_csv(path, header, rows):
    with open(path, 'w', newline='', encoding='utf-8') as f:
        w = csv.writer(f, lineterminator='\n')
        w.writerow(header)
        for r in rows:
            w.writerow(r)


def write_json(path, value):
    with open(path, 'w', encoding='utf-8') as f:
        json.dump(value, f, indent=1, sort_keys=False)
        f.write('\n')


class Map:
    def __init__(self, d):
        self.files = read_csv(os.path.join(d, 'files.csv'))
        self.types = {r['type']: r for r in read_csv(os.path.join(d, 'types.csv'))}
        self.refs = read_csv(os.path.join(d, 'refs-by-file.csv'))
        self.di = read_csv(os.path.join(d, 'di.csv'))
        self.modules = read_csv(os.path.join(d, 'modules.csv'))
        self.endpoints = read_csv(os.path.join(d, 'endpoints.csv'))
        self.resolves = read_csv(os.path.join(d, 'resolves.csv'))
        with open(os.path.join(d, 'summary.json'), encoding='utf-8') as f:
            self.summary = json.load(f)
        self.lines = collections.Counter()
        self.code_lines = collections.Counter()
        self.nfiles = collections.Counter()
        for f in self.files:
            self.lines[f['area']] += int(f['physical_lines'])
            self.code_lines[f['area']] += int(f['code_lines'])
            self.nfiles[f['area']] += 1
        self.areas = sorted((a for a in self.lines if not a.startswith('(')), key=lambda a: (-self.lines[a], a))
        self.type_area = {t: r['area'] for t, r in self.types.items()}
        self.type_file = {t: r['file'] for t, r in self.types.items()}
        self.tedges = collections.defaultdict(collections.Counter)
        self.tin = collections.defaultdict(collections.Counter)
        for r in read_csv(os.path.join(d, 'type-edges.csv')):
            s, t = r['source_type'], r['target_type']
            if s.startswith('(') or not t:
                continue
            self.tedges[s][t] += int(r['count'])
            self.tin[t][s] += int(r['count'])
            self.type_area.setdefault(s, r['source_area'])
            self.type_area.setdefault(t, r['target_area'])

    def real(self, area):
        return not area.startswith('(')


DATA_KINDS = {'record', 'record struct', 'struct', 'enum', 'interface', 'delegate'}


def shape(m, t):
    ty = m.types.get(t)
    if not ty:
        return 'unknown'
    k = ty['kind']
    if k in DATA_KINDS or ty['base_type'].endswith('Exception'):
        return 'data'
    if k == 'static class':
        return 'helper'
    if k == 'class' and int(ty['ctor_parameters']) == 0 and int(ty['methods']) == 0:
        return 'data'
    return 'service'


def type_lines(m, t):
    return int(m.types.get(t, {}).get('lines', 0) or 0)


# ---------------------------------------------------------------------------------------------
# Graph metrics
# ---------------------------------------------------------------------------------------------

def area_edges(m):
    e = collections.defaultdict(lambda: {'files': set(), 'refs': 0, 'symbols': set(), 'types': set(),
                                         'internal': set(), 'kinds': collections.Counter()})
    for r in m.refs:
        a, b = r['source_area'], r['target_area']
        if not (m.real(a) and m.real(b)):
            continue
        x = e[(a, b)]
        x['files'].add(r['source_file'])
        x['refs'] += int(r['count'])
        x['symbols'].add(r['target_symbol'])
        x['types'].add(r['target_top_type'])
        if r['target_access'] != 'public':
            x['internal'].add(r['target_symbol'])
        x['kinds'][r['kind']] += int(r['count'])
    return e


def tarjan(nodes, adj):
    index, low, onstack, stack, comps = {}, {}, set(), [], []
    counter = [0]
    for root in sorted(nodes):
        if root in index:
            continue
        work = [(root, iter(sorted(adj.get(root, ()))))]
        index[root] = low[root] = counter[0]
        counter[0] += 1
        stack.append(root)
        onstack.add(root)
        while work:
            v, it = work[-1]
            advanced = False
            for w in it:
                if w not in index:
                    index[w] = low[w] = counter[0]
                    counter[0] += 1
                    stack.append(w)
                    onstack.add(w)
                    work.append((w, iter(sorted(adj.get(w, ())))))
                    advanced = True
                    break
                if w in onstack:
                    low[v] = min(low[v], index[w])
            if advanced:
                continue
            work.pop()
            if work:
                low[work[-1][0]] = min(low[work[-1][0]], low[v])
            if low[v] == index[v]:
                comp = []
                while True:
                    w = stack.pop()
                    onstack.discard(w)
                    comp.append(w)
                    if w == v:
                        break
                comps.append(comp)
    return comps


def cycles(m, edges, thresholds):
    out = []
    for th in thresholds:
        adj = collections.defaultdict(set)
        for (a, b), x in edges.items():
            if len(x['files']) >= th:
                adj[a].add(b)
        comps = [c for c in tarjan(m.areas, adj) if len(c) > 1]
        comps.sort(key=lambda c: -sum(m.lines[a] for a in c))
        out.append({
            'minimumFiles': th,
            'components': [{
                'areas': sorted(c, key=lambda a: (-m.lines[a], a)),
                'areaCount': len(c),
                'lines': sum(m.lines[a] for a in c),
                'edgesInside': sum(1 for (a, b), x in edges.items() if a in c and b in c and len(x['files']) >= th),
            } for c in comps],
            'areasOutsideCycles': sorted([a for a in m.areas if not any(a in c for c in comps)],
                                         key=lambda a: (-m.lines[a], a)),
        })
    return out


# ---------------------------------------------------------------------------------------------
# Cut planner (type level)
# ---------------------------------------------------------------------------------------------

MOVE_LIMIT_TYPES = 12
MOVE_LIMIT_LINES = 1500


class Planner:
    """Resolves upward type references of a layout. A referencing type that nothing at or below its
    layer uses moves up; a data or helper target with a small upward closure moves down; any other
    target gets an interface in the lower project."""

    def __init__(self, m):
        self.m = m

    def resolve(self, layout, assigned_prev, prev_layout, resolved_prev):
        m = self.m
        layer = {p: i for i, (p, _) in enumerate(layout)}
        proj_of_area = {a: p for p, al in layout for a in al}
        prev_proj_of_area = {a: p for p, al in prev_layout for a in al}
        # A project that disappears continues as the new project holding most of its lines.
        renamed = {}
        for p, al in prev_layout:
            if p not in layer:
                share = collections.Counter()
                for a in al:
                    share[proj_of_area.get(a)] += m.lines[a]
                renamed[p] = share.most_common(1)[0][0]
        assigned = {}
        for t, a in m.type_area.items():
            prev = assigned_prev.get(t)
            moved_before = prev is not None and prev != prev_proj_of_area.get(a)
            prev = renamed.get(prev, prev)
            # A type moved by an earlier step keeps its project while that project exists.
            assigned[t] = prev if moved_before and prev in layer else proj_of_area.get(a)
        initial = dict(assigned)
        host = 'Host' if 'Host' in layer else None

        def violations():
            v = []
            for s, outs in m.tedges.items():
                ps = assigned.get(s)
                if ps is None:
                    continue
                for t in outs:
                    pt = assigned.get(t)
                    if pt is None or pt == ps or (s, t) in resolved_prev:
                        continue
                    if layer[pt] > layer[ps]:
                        v.append((s, t))
            return v

        before = violations()
        actions = []
        inverted = collections.defaultdict(set)

        def upward_closure(t, ps):
            closure, stack = {t}, [t]
            while stack:
                x = stack.pop()
                for y in m.tedges.get(x, ()):
                    py = assigned.get(y)
                    if py is None or y in closure:
                        continue
                    if layer[py] > layer[ps]:
                        closure.add(y)
                        stack.append(y)
                        if len(closure) > MOVE_LIMIT_TYPES:
                            return closure, False
            return closure, True

        def lift_target(s):
            """Layer s can move up to when only Host and higher layers use it; None otherwise."""
            ps = assigned[s]
            ups = [t for t in m.tedges.get(s, ()) if assigned.get(t) is not None and layer[assigned[t]] > layer[ps]]
            if not ups:
                return None
            highest = max(layer[assigned[t]] for t in ups)
            users = [layer[assigned[u]] for u in m.tin.get(s, ())
                     if u != s and assigned.get(u) is not None and assigned[u] != host]
            if users and min(users) < highest:
                return None
            target = layout[highest][0]
            return None if target == host else target

        # Per upward reference: move a small data or helper target down; otherwise lift the referencing
        # type when nothing below needs it; otherwise give the lower project an interface.
        for _ in range(80):
            progressed = False
            for s, t in sorted(violations()):
                ps, pt = assigned[s], assigned[t]
                if layer[pt] <= layer[ps] or ps in inverted[t]:
                    continue
                closure, ok = upward_closure(t, ps)
                movable = (ok and sum(type_lines(m, x) for x in closure) <= MOVE_LIMIT_LINES
                           and all(shape(m, x) != 'service' for x in closure))
                if movable:
                    for x in sorted(closure):
                        actions.append({'action': 'move down', 'type': x, 'from': assigned[x], 'to': ps})
                        assigned[x] = ps
                    progressed = True
                    continue
                lift = lift_target(s) if ps != host else None
                if lift is not None:
                    actions.append({'action': 'move up', 'type': s, 'from': ps, 'to': lift})
                    assigned[s] = lift
                    progressed = True
                    continue
                inverted[t].add(ps)
                actions.append({'action': 'interface', 'type': t, 'from': pt, 'to': ps})
                progressed = True
            if not progressed:
                break
        remaining = [(s, t) for s, t in violations() if assigned[s] not in inverted[t]]
        resolved = set(resolved_prev)
        for s, t in violations():
            if assigned[s] in inverted[t]:
                resolved.add((s, t))
        return assigned, initial, before, actions, inverted, remaining, resolved


# ---------------------------------------------------------------------------------------------
# Recompile model
# ---------------------------------------------------------------------------------------------

def project_graph(m, layout, assigned):
    """Project -> set of projects it references after the step. Upward type references are resolved by
    interfaces in the lower project, so only downward references remain project references."""
    layer = {p: i for i, (p, _) in enumerate(layout)}
    deps = collections.defaultdict(set)
    for s, outs in m.tedges.items():
        ps = assigned.get(s)
        if ps is None:
            continue
        for t in outs:
            pt = assigned.get(t)
            if pt is not None and pt != ps and layer[pt] < layer[ps]:
                deps[ps].add(pt)
    host = 'Host'
    if host in dict(layout):
        for p, _ in layout:
            if p != host:
                deps[host].add(p)
    return deps


def dependents(deps):
    rev = collections.defaultdict(set)
    for p, ds in deps.items():
        for d in ds:
            rev[d].add(p)
    closure = {}
    for p in set(deps) | set(rev):
        seen, stack = set(), [p]
        while stack:
            x = stack.pop()
            for y in rev.get(x, ()):
                if y not in seen:
                    seen.add(y)
                    stack.append(y)
        closure[p] = seen
    return closure


def project_lines(m, layout, assigned):
    pl = collections.Counter()
    for f in m.files:
        if not m.real(f['area']):
            continue
    proj_of_area = {a: p for p, al in layout for a in al}
    for a in m.areas:
        pl[proj_of_area[a]] += m.lines[a]
    # moved types carry their lines from the area project to the new project
    for t, p in assigned.items():
        home = proj_of_area.get(m.type_area.get(t))
        if p is not None and home is not None and p != home and not m.types.get(t, {}).get('container'):
            moved = type_lines(m, t)
            pl[home] -= moved
            pl[p] += moved
    return pl


def recompile(m, layout, assigned, cards):
    """Lines compiled per backend card: touched projects, plus every project that references a project
    whose declarations changed (reference assemblies include internals because of InternalsVisibleTo)."""
    proj_of_area = {a: p for p, al in layout for a in al}
    deps = project_graph(m, layout, assigned)
    dep_closure = dependents(deps)
    pl = project_lines(m, layout, assigned)
    per_card = []
    for c in cards:
        touched = {proj_of_area[a] for a in c['areas'] if a in proj_of_area}
        api = {proj_of_area[a] for a in c['api'] if a in proj_of_area}
        if not touched:
            continue
        rebuilt = set(touched)
        for p in api:
            rebuilt |= dep_closure.get(p, set())
        per_card.append(sum(pl[p] for p in rebuilt))
    return per_card, pl, deps


class Tests:
    """backend.Tests and runner.Tests, measured as consumers of the backend compilation."""

    def __init__(self, d):
        self.projects = {}
        for name in sorted(os.listdir(d)):
            files = read_csv(os.path.join(d, name, 'files.csv'))
            refs = read_csv(os.path.join(d, name, 'refs-by-file.csv'))
            lines = {f['file']: int(f['physical_lines']) for f in files}
            areas = collections.defaultdict(set)
            refcount = collections.Counter()
            for r in refs:
                a = r['target_area']
                if a.startswith('test:') or a.startswith('('):
                    continue
                areas[r['source_file']].add(a)
                refcount[(r['source_file'], a)] += int(r['count'])
            self.projects[name] = {'lines': lines, 'areas': areas, 'refs': refcount}

    def total_lines(self):
        return sum(sum(p['lines'].values()) for p in self.projects.values())


def recompile_with_tests(m, layout, assigned, cards, tests, mirrored):
    """Adds test projects to the recompile model. mirrored=False: every test project references every
    backend project, as today. mirrored=True: each test file lives in a test project for the highest
    backend project it references; that test project references what its files use."""
    proj_of_area = {a: p for p, al in layout for a in al}
    layer = {p: i for i, (p, _) in enumerate(layout)}
    deps = project_graph(m, layout, assigned)
    dep_closure = dependents(deps)
    pl = project_lines(m, layout, assigned)

    def down_closure(ps):
        seen, stack = set(ps), list(ps)
        while stack:
            x = stack.pop()
            for y in deps.get(x, ()):
                if y not in seen:
                    seen.add(y)
                    stack.append(y)
        return seen

    test_projects = {}   # name -> (lines, set of backend projects it references, home project or None)
    for name, tp in tests.projects.items():
        if not mirrored:
            test_projects[name] = (sum(tp['lines'].values()), {p for p, _ in layout}, None)
            continue
        groups = collections.defaultdict(lambda: [0, set()])
        for f, n in tp['lines'].items():
            ps = {proj_of_area[a] for a in tp['areas'].get(f, ()) if a in proj_of_area}
            home = max(ps, key=lambda p: layer[p]) if ps else None
            g = groups[home]
            g[0] += n
            g[1] |= ps
        for home, (n, ps) in groups.items():
            test_projects[f'{name}:{home or "none"}'] = (n, down_closure(ps), home)
    per_card = []
    for c in cards:
        touched = {proj_of_area[a] for a in c['areas'] if a in proj_of_area}
        api = {proj_of_area[a] for a in c['api'] if a in proj_of_area}
        if not touched:
            continue
        rebuilt = set(touched)
        for p in api:
            rebuilt |= dep_closure.get(p, set())
        total = sum(pl[p] for p in rebuilt)
        for name, (n, refs, home) in test_projects.items():
            hit = bool(api & refs)
            if c['tests'] and (home is None and not mirrored or home in touched):
                hit = True
            if hit:
                total += n
        per_card.append(total)
    return per_card


# ---------------------------------------------------------------------------------------------
# SVG diagrams
# ---------------------------------------------------------------------------------------------

def esc(s):
    return s.replace('&', '&amp;').replace('<', '&lt;').replace('>', '&gt;')


TEXT_HALO = 'paint-order="stroke" stroke="var(--article-paper)" stroke-width="4" stroke-linejoin="round"'


def svg_before(m, edges, cyc):
    """Area graph today: the cycle groups at 10 and 3 files as nested rings, circles sized by lines."""
    import math
    th3 = next(x for x in cyc if x['minimumFiles'] == 3)
    th10 = next(x for x in cyc if x['minimumFiles'] == 10)
    c1 = set(cyc[0]['components'][0]['areas']) if cyc[0]['components'] else set()
    c3 = set(th3['components'][0]['areas']) if th3['components'] else set()
    c10 = set(th10['components'][0]['areas']) if th10['components'] else set()
    W, H = 1100, 760
    cx, cy = 550, 380
    rings = [(c10, 125, 1.0, 0.92), (c3 - c10, 250, 1.22, 0.9), (set(m.areas) - c3, 345, 1.22, 0.97)]
    pos = {}
    for members, radius, sx, sy in rings:
        ms = sorted(members, key=lambda a: (-m.lines[a], a))
        n = max(len(ms), 1)
        for i, a in enumerate(ms):
            ang = -math.pi / 2 + 2 * math.pi * i / n + (0.35 if radius == 125 else 0.08)
            pos[a] = (cx + radius * sx * math.cos(ang), cy + radius * sy * math.sin(ang))
    out = [f'<svg viewBox="0 0 {W} {H}" role="img" aria-labelledby="graph-before-title graph-before-desc" '
           f'font-family="system-ui, -apple-system, Segoe UI, sans-serif">',
           '<title id="graph-before-title">Backend area graph today</title>',
           f'<desc id="graph-before-desc">{len(m.areas)} areas of backend, drawn as circles sized by lines of code. '
           f'Lines join areas where one references the other in at least 10 files; red lines mark pairs that do so '
           f'in both directions. The shaded centre holds the {len(c10)} areas that form a cycle at 10 files, the '
           f'dashed ring the further {len(c3 - c10)} areas in the cycle at 3 files, and the outer ring the '
           f'{len(set(m.areas) - c3)} areas outside it. With every reference counted, {len(c1)} of the '
           f'{len(m.areas)} areas form one cycle.</desc>',
           f'<ellipse cx="{cx}" cy="{cy}" rx="160" ry="150" fill="var(--article-bad-soft)" stroke="var(--article-bad)" stroke-opacity="0.35"/>',
           f'<ellipse cx="{cx}" cy="{cy}" rx="{int(250 * 1.22 + 26)}" ry="{int(250 * 0.9 + 26)}" fill="none" stroke="var(--article-warn)" stroke-opacity="0.6" stroke-dasharray="6 6"/>']
    drawn = sorted(((a, b), len(x['files'])) for (a, b), x in edges.items()
                   if len(x['files']) >= 10 and a in pos and b in pos and a < b or
                   (len(x['files']) >= 10 and a in pos and b in pos and not ((b, a) in edges and len(edges[(b, a)]['files']) >= 10)))
    seen = set()
    for (a, b), n in drawn:
        key = tuple(sorted((a, b)))
        if key in seen:
            continue
        seen.add(key)
        x1, y1 = pos[a]
        x2, y2 = pos[b]
        fwd = len(edges.get((a, b), {'files': ()})['files'])
        bwd = len(edges.get((b, a), {'files': ()})['files'])
        both = fwd >= 10 and bwd >= 10
        width = 0.8 + min(max(fwd, bwd), 160) / 45
        color = 'var(--article-bad)' if both else 'var(--article-faint)'
        opacity = '0.8' if both else '0.45'
        title = f'{a} to {b}: {fwd} files; {b} to {a}: {bwd} files'
        out.append(f'<line x1="{x1:.1f}" y1="{y1:.1f}" x2="{x2:.1f}" y2="{y2:.1f}" stroke="{color}" '
                   f'stroke-opacity="{opacity}" stroke-width="{width:.2f}" stroke-linecap="round"><title>{esc(title)}</title></line>')
    for a, (x, y) in sorted(pos.items()):
        r = 3.5 + (m.lines[a] / 1000) ** 0.5 * 2.5
        stroke = 'var(--article-bad)' if a in c10 else 'var(--article-warn)' if a in c3 else 'var(--article-faint)'
        out.append(f'<circle cx="{x:.1f}" cy="{y:.1f}" r="{r:.1f}" fill="var(--article-surface-strong)" stroke="{stroke}" '
                   f'stroke-width="1.6"><title>{esc(a)}: {m.lines[a]:,} lines</title></circle>')
        if a in c10:
            size, weight, color = 15, '650', 'var(--article-ink)'
        elif a in c3:
            size, weight, color = 12, '500', 'var(--article-ink)'
        else:
            size, weight, color = 10.5, '400', 'var(--article-muted)'
        if a in c10:
            ty = y + 5
            out.append(f'<text x="{x:.1f}" y="{ty:.1f}" text-anchor="middle" font-size="{size}" font-weight="{weight}" '
                       f'fill="{color}" {TEXT_HALO}>{esc(a)}</text>')
        else:
            dx, dy = x - cx, y - cy
            norm = (dx * dx + dy * dy) ** 0.5 or 1
            lx, ly = x + dx / norm * (r + 6), y + dy / norm * (r + 6) + size / 3
            anchor = 'start' if dx > 25 else 'end' if dx < -25 else 'middle'
            if anchor == 'middle':
                ly = y + (r + size if dy > 0 else -r - 5)
            out.append(f'<text x="{lx:.1f}" y="{ly:.1f}" text-anchor="{anchor}" font-size="{size}" font-weight="{weight}" '
                       f'fill="{color}" {TEXT_HALO}>{esc(a)}</text>')
    lx, ly = 24, H - 54
    out.append(f'<g font-size="12.5" fill="var(--article-muted)">'
               f'<line x1="{lx}" y1="{ly}" x2="{lx + 26}" y2="{ly}" stroke="var(--article-bad)" stroke-width="3"/>'
               f'<text x="{lx + 34}" y="{ly + 4}">both directions in 10+ files</text>'
               f'<line x1="{lx}" y1="{ly + 22}" x2="{lx + 26}" y2="{ly + 22}" stroke="var(--article-faint)" stroke-width="2"/>'
               f'<text x="{lx + 34}" y="{ly + 26}">one direction in 10+ files</text>'
               f'<text x="{W - 24}" y="{ly + 4}" text-anchor="end">shaded: cycle at 10 files ({len(c10)} areas, {sum(m.lines[a] for a in c10) // 1000}k lines)</text>'
               f'<text x="{W - 24}" y="{ly + 26}" text-anchor="end">dashed ring: cycle at 3 files ({len(c3)} areas, {sum(m.lines[a] for a in c3) // 1000}k lines)</text>'
               f'</g>')
    out.append('</svg>')
    return '\n'.join(out)


def svg_after(m, final_layout, final_lines, final_deps):
    """Target projects as layers, bottom to top, with lines of code and member areas."""
    W = 960
    order = [p for p, _ in final_layout]
    areas_of = {p: al for p, al in final_layout}
    groups = [['Host'],
              ['Apps'] + [p for p in order if p in CONSUMERS_OWN],
              ['Features'],
              ['Pipeline'], ['Tasks'],
              ['Git', 'Security', 'Cli'],
              ['Platform'], ['Shared']]
    groups = [[p for p in g if p in order] for g in groups]
    groups = [g for g in groups if g]
    row_h, gap, top = 66, 22, 16
    H = top + len(groups) * (row_h + gap)
    out = [f'<svg viewBox="0 0 {W} {H}" role="img" aria-labelledby="graph-after-title graph-after-desc" '
           f'font-family="system-ui, -apple-system, Segoe UI, sans-serif">',
           '<title id="graph-after-title">Target backend projects</title>',
           '<desc id="graph-after-desc">Target projects from top to bottom: the Host as composition root; the Apps '
           'project and seven consumer projects; AgentStudio.Features with Runner, Operator, Tokens, Docs, '
           'Management, Deploy and Magazine; AgentStudio.Pipeline; AgentStudio.Tasks; the Git, Security and Cli '
           'libraries; AgentStudio.Platform; AgentStudio.Shared. Every project references only projects below it.</desc>']
    for gi, g in enumerate(groups):
        y = top + gi * (row_h + gap)
        avail = W - 48
        weights = [max(final_lines[p], 7000) ** 0.5 for p in g]
        total = sum(weights)
        x = 24.0
        for p, wgt in zip(g, weights):
            w = avail * wgt / total - (8 if len(g) > 1 else 0)
            name = PROJECT_NAMES.get(p, 'AgentStudio.' + p)
            label = name if w > 190 else p
            members = [a for a in areas_of[p] if a != p]
            out.append(f'<g><title>{esc(name)}: {final_lines[p]:,} lines'
                       f'{": " + ", ".join(sorted(areas_of[p])) if members else ""}</title>'
                       f'<rect x="{x:.1f}" y="{y}" width="{w:.1f}" height="{row_h}" rx="9" '
                       f'fill="var(--article-surface)" stroke="var(--article-line)"/>')
            out.append(f'<text x="{x + w / 2:.1f}" y="{y + 24}" text-anchor="middle" font-size="{14 if w > 190 else 12}" '
                       f'font-weight="650" fill="var(--article-ink)">{esc(label)}</text>')
            out.append(f'<text x="{x + w / 2:.1f}" y="{y + 42}" text-anchor="middle" font-size="12" '
                       f'fill="var(--article-muted)">{final_lines[p] / 1000:.1f}k lines</text>')
            if members and w > 300:
                text = ', '.join(sorted(areas_of[p], key=lambda a: (-m.lines[a], a)))
                if len(text) > 120:
                    text = text[:117].rsplit(', ', 1)[0] + ', ...'
                out.append(f'<text x="{x + w / 2:.1f}" y="{y + 58}" text-anchor="middle" font-size="10.5" '
                           f'fill="var(--article-faint)">{esc(text)}</text>')
            out.append('</g>')
            x += w + 8
        if gi < len(groups) - 1:
            ax, ay = W / 2, y + row_h + 3
            out.append(f'<path d="M{ax:.0f} {ay} v{gap - 9}" stroke="var(--article-link)" stroke-width="2"/>'
                       f'<path d="M{ax - 5:.0f} {ay + gap - 10} h10 l-5 6 z" fill="var(--article-link)"/>')
    out.append('</svg>')
    return '\n'.join(out)


def svg_model(steps, total_lines, compile_seconds):
    """Step line: mean compiled lines per backend change after each plan step (backend projects only)."""
    W, H = 960, 380
    left, right, top, bottom = 78, 150, 26, 66
    pw, ph = W - left - right, H - top - bottom
    ymax = 600000
    n = len(steps)

    def X(i):
        return left + pw * i / (n - 1)

    def Y(v):
        return top + ph * (1 - v / ymax)

    out = [f'<svg viewBox="0 0 {W} {H}" role="img" aria-labelledby="model-title model-desc" '
           f'font-family="system-ui, -apple-system, Segoe UI, sans-serif">',
           '<title id="model-title">Mean compiled lines per backend change after each step</title>',
           f'<desc id="model-desc">Backend projects only. Today every backend change compiles all '
           f'{total_lines:,} lines. After all {n - 1} steps the mean is {round(steps[-1]["metrics"]["mean"]):,} lines. '
           'The largest drops come from the Shared cut and the Git, Security, Cli, Tasks and Pipeline extractions. '
           'The table below the figure lists every value.</desc>']
    for v in range(0, ymax + 1, 100000):
        out.append(f'<line x1="{left}" y1="{Y(v):.1f}" x2="{left + pw}" y2="{Y(v):.1f}" stroke="var(--article-line)" stroke-width="1"/>')
        out.append(f'<text x="{left - 10}" y="{Y(v) + 4:.1f}" text-anchor="end" font-size="12" fill="var(--article-muted)">'
                   f'{"0" if v == 0 else f"{v // 1000}K"}</text>')
    for i in range(n):
        out.append(f'<text x="{X(i):.1f}" y="{top + ph + 18}" text-anchor="middle" font-size="11" fill="var(--article-muted)">{i}</text>')
    out.append(f'<text x="{left + pw / 2:.0f}" y="{H - 14}" text-anchor="middle" font-size="12" fill="var(--article-muted)">'
               'Plan step (0 = today; numbers match the cut plan table)</text>')
    pts = []
    for i, st in enumerate(steps):
        v = st['metrics']['mean']
        if i > 0:
            pts.append(f'L{X(i):.1f} {Y(steps[i - 1]["metrics"]["mean"]):.1f}')
        pts.append(f'{"M" if i == 0 else "L"}{X(i):.1f} {Y(v):.1f}')
    out.append(f'<path d="{" ".join(pts)}" fill="none" stroke="var(--article-link)" stroke-width="2" '
               'stroke-linejoin="round" stroke-linecap="round"/>')
    labelled = {'baseline': 'today', 'shared': 'Shared leaf', 'core-git': 'Git library', 'core-tasks': 'Tasks project',
                'core-pipeline': 'Pipeline project'}
    for i, st in enumerate(steps):
        v = st['metrics']['mean']
        secs = v / total_lines * compile_seconds
        out.append(f'<g><title>Step {i} {esc(st["id"])}: {round(v):,} lines, about {secs:.0f} s at the measured rate</title>'
                   f'<circle cx="{X(i):.1f}" cy="{Y(v):.1f}" r="11" fill="transparent"/>'
                   f'<circle cx="{X(i):.1f}" cy="{Y(v):.1f}" r="4.5" fill="var(--article-link)" stroke="var(--article-paper)" stroke-width="2"/></g>')
        if st['id'] in labelled and i < n - 1:
            below = st['id'] == 'shared'
            out.append(f'<text x="{X(i) + 6:.1f}" y="{Y(v) + (22 if below else -12):.1f}" font-size="12" fill="var(--article-ink)" {TEXT_HALO}>'
                       f'{labelled[st["id"]]}: {v / 1000:.0f}K</text>')
    last = steps[-1]['metrics']['mean']
    out.append(f'<text x="{X(n - 1) + 10:.1f}" y="{Y(last) + 4:.1f}" font-size="12.5" font-weight="650" '
               f'fill="var(--article-ink)">{last / 1000:.0f}K lines</text>')
    out.append(f'<text x="{X(n - 1) + 10:.1f}" y="{Y(last) + 21:.1f}" font-size="12" fill="var(--article-muted)">'
               f'about {last / total_lines * compile_seconds:.0f} s of {compile_seconds:.0f} s</text>')
    out.append('</svg>')
    return '\n'.join(out)


def _simple_name_areas(m):
    out = collections.defaultdict(set)
    for t, r in m.types.items():
        out[r['display'].split('<')[0].split('.')[-1]].add(r['area'])
    return out


# ---------------------------------------------------------------------------------------------
# Main
# ---------------------------------------------------------------------------------------------

def effort_size(types_changed, files):
    if types_changed <= 25 and files <= 40:
        return 'S'
    if types_changed <= 90 and files <= 140:
        return 'M'
    if types_changed <= 250 and files <= 400:
        return 'L'
    return 'XL'


# Code paths that read their own assembly; extracting the area changes what they see.
ASSEMBLY_BOUND = {
    'Cli': 'DurableLocalCliProcess starts the worker with typeof(DurableLocalCliProcess).Assembly.Location; '
           'ModelEquivalenceCatalog reads a package resource',
    'Pipeline': 'ConceptWorkbenchContract, ModelMigrationCatalogRegistry and ModelRoutingPolicyRegistry read '
                'embedded resources from their own assembly',
    'TeamMembers': 'TeamMemberCatalogue and LineGuardianRole read embedded team member JSON from their own assembly',
    'Dispatch': 'DispatcherCapabilities reads embedded dispatcher JSON from its own assembly',
    'Connector': 'ConnectorRouteInventory reads the embedded routes.json from its own assembly',
    'Diagnostics': 'MemoryFootprintCensus scans only its own assembly for static collections',
    'Runtime': 'BuildIdentity reads its own assembly identity',
    'Management': 'ManagementService and StudioBackupService read their own assembly',
    'Git': 'GitService passes typeof(GitService).Assembly to RuntimeAssetPublication',
    'Runner': 'OrchestrationRolloutStore reports its own assembly version',
    'Companion': 'CompanionSyncService reports its own assembly version',
    'Host': 'TaskServerPlaneProxy reports its own assembly version',
}


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--map', required=True)
    ap.add_argument('--coupling', required=True)
    ap.add_argument('--compile-seconds', type=float, required=True)
    ap.add_argument('--tests', required=True, help='consumers directory of DependencyMap (backend.Tests, runner.Tests)')
    ap.add_argument('--out', required=True)
    args = ap.parse_args()
    os.makedirs(args.out, exist_ok=True)
    m = Map(args.map)
    tests = Tests(args.tests)
    edges = area_edges(m)
    total_lines = sum(m.lines[a] for a in m.lines)

    # --- coupling --------------------------------------------------------------------------------
    cards = []
    for r in read_csv(os.path.join(args.coupling, 'card-areas.csv')):
        areas = [a for a in r['areas'].split() if a in m.lines]
        if not areas:
            continue
        cards.append({'card': r['card'], 'areas': areas,
                      'api': [a for a in r['api_change_areas'].split() if a in m.lines],
                      'tests': r.get('touches_backend_tests') == '1'})
    freq = {r['area']: r for r in read_csv(os.path.join(args.coupling, 'area-frequency.csv'))}
    cochange = read_csv(os.path.join(args.coupling, 'cochange.csv'))
    with open(os.path.join(args.coupling, 'summary.json'), encoding='utf-8') as f:
        coupling_summary = json.load(f)

    # --- areas, edges, cycles ----------------------------------------------------------------------
    thresholds = [1, 2, 3, 5, 10, 20, 30]
    cyc = cycles(m, edges, thresholds)
    scc_of = {}
    for th in (1, 3, 10):
        x = next(c for c in cyc if c['minimumFiles'] == th)
        for comp in x['components']:
            for a in comp['areas']:
                scc_of[(th, a)] = 1
    in_files = collections.defaultdict(set)
    out_files = collections.defaultdict(set)
    for (a, b), x in edges.items():
        if a != 'Host' and b != 'Shared':
            out_files[a] |= x['files'] if b != 'Host' else set()
        if a != 'Host':
            in_files[b] |= x['files']
    type_count = collections.Counter(r['area'] for r in m.types.values())
    rows = []
    for a in m.areas:
        inf, outf = len(in_files[a]), len(out_files[a])
        role = 'library' if inf > 2 * outf else 'consumer' if outf > 2 * inf else 'mixed'
        fr = freq.get(a, {})
        rows.append([a, m.nfiles[a], m.lines[a], m.code_lines[a], type_count[a], role, inf, outf,
                     fr.get('cards', 0), fr.get('cards_with_api_change', 0),
                     scc_of.get((1, a), 0), scc_of.get((3, a), 0), scc_of.get((10, a), 0),
                     1 if a in ROUGH_CORE else 0])
    write_csv(os.path.join(args.out, 'areas.csv'),
              ['area', 'files', 'physical_lines', 'code_lines', 'types', 'role', 'inbound_files', 'outbound_files',
               'cards_4_weeks', 'cards_with_declaration_change', 'in_cycle_files_ge_1', 'in_cycle_files_ge_3',
               'in_cycle_files_ge_10', 'in_rough_16_area_core'], rows)

    kind_cols = ['member', 'static access', 'signature', 'constructor parameter', 'field', 'new', 'inherit',
                 'attribute', 'body', 'typeof', 'using']
    write_csv(os.path.join(args.out, 'edges.csv'),
              ['source_area', 'target_area', 'files', 'references', 'symbols', 'types', 'internal_symbols']
              + [k.replace(' ', '_') for k in kind_cols],
              [[a, b, len(x['files']), x['refs'], len(x['symbols']), len(x['types']), len(x['internal'])]
               + [x['kinds'].get(k, 0) for k in kind_cols]
               for (a, b), x in sorted(edges.items(), key=lambda kv: (-len(kv[1]['files']), kv[0]))])
    write_json(os.path.join(args.out, 'cycles.json'), {
        'method': 'Tarjan strongly connected components of the area graph; an edge counts when at least '
                  'minimumFiles source files reference the target area.',
        'thresholds': cyc})

    # edge x target type
    et = collections.defaultdict(lambda: {'files': set(), 'refs': 0, 'symbols': set(), 'kinds': collections.Counter(),
                                          'internal': 0})
    for r in m.refs:
        a, b = r['source_area'], r['target_area']
        if not (m.real(a) and m.real(b)):
            continue
        x = et[(a, b, r['target_top_type'])]
        x['files'].add(r['source_file'])
        x['refs'] += int(r['count'])
        x['symbols'].add(r['target_symbol'])
        x['kinds'][r['kind']] += int(r['count'])
        if r['target_access'] != 'public':
            x['internal'] += int(r['count'])
    write_csv(os.path.join(args.out, 'edge-types.csv'),
              ['source_area', 'target_area', 'target_type', 'target_kind', 'shape', 'target_lines', 'files',
               'references', 'symbols', 'internal_references', 'main_use'],
              [[a, b, t, m.types.get(t, {}).get('kind', ''), shape(m, t), type_lines(m, t), len(x['files']), x['refs'],
                len(x['symbols']), x['internal'], x['kinds'].most_common(1)[0][0]]
               for (a, b, t), x in sorted(et.items(), key=lambda kv: (kv[0][0], kv[0][1], -len(kv[1]['files']), kv[0][2]))])

    # Shared -> feature list
    shared_rows = []
    proposal = {
        'record': 'move the record into Shared', 'record struct': 'move into Shared', 'enum': 'move the enum into Shared',
        'static class': 'move the helper into Shared or pass the value in', 'class': 'move the helper into Shared',
        'static method': 'see the type row', 'property': 'see the type row', 'constructor': 'see the type row',
    }
    for r in sorted((r for r in m.refs if r['source_area'] == 'Shared' and m.real(r['target_area'])
                     and r['target_area'] != 'Shared'),
                    key=lambda r: (r['target_area'], r['source_file'], int(r['first_line']), r['target_symbol'])):
        shared_rows.append([r['source_file'], r['first_line'], r['source_type'], r['target_area'], r['target_top_type'],
                            r['target_symbol'], r['symbol_kind'], r['kind'], r['count'],
                            proposal.get(r['symbol_kind'], '')])
    write_csv(os.path.join(args.out, 'shared-to-feature.csv'),
              ['source_file', 'first_line', 'source_type', 'target_area', 'target_type', 'target_symbol', 'symbol_kind',
               'use', 'references', 'proposed_fix'], shared_rows)

    # Host composition
    comp = collections.defaultdict(collections.Counter)
    for d in m.di:
        area = d['implementation_area'] or d['service_area']
        if d['area'] == 'Host':
            comp[area]['host_registrations'] += 1
            for t, a in ((d['service_type'], d['service_area']), (d['implementation_type'], d['implementation_area'])):
                if a == area and m.types.get(t.split('<')[0], {}).get('accessibility') == 'internal':
                    comp[area]['host_registrations_internal_type'] += 1
                    break
        else:
            comp[d['area']]['registrations_in_area'] += 1
    for mod in m.modules:
        if mod['area'] == 'Host':
            comp[mod['method_area']]['module_calls_from_host'] += 1
    for e in m.endpoints:
        comp[e['area']]['route_map_calls'] += 1
    for r in m.resolves:
        if r['area'] == 'Host':
            comp[r['type_area']]['host_service_locator_reads'] += 1
    cols = ['host_registrations', 'host_registrations_internal_type', 'registrations_in_area', 'module_calls_from_host',
            'route_map_calls', 'host_service_locator_reads']
    write_csv(os.path.join(args.out, 'composition.csv'), ['area'] + cols,
              [[a] + [comp[a].get(c, 0) for c in cols]
               for a in sorted(comp, key=lambda a: (-comp[a]['host_registrations'], a)) if a and m.real(a)])

    # --- plan -----------------------------------------------------------------------------------------
    steps = build_steps(m.areas)
    planner = Planner(m)
    assigned_prev = None
    resolved_prev = set()
    internal_prev = set()
    plan_rows = []
    plan_json = []
    model_rows = []
    baseline_cards = None
    files_of_type = m.type_file
    for idx, st in enumerate(steps):
        lay = st['layout']
        if st['kind'] == 'baseline':
            assigned = {t: 'Monolith' for t in m.type_area}
            per_card, pl, deps = recompile(m, lay, assigned, cards)
            baseline_cards = per_card
            assigned_prev = assigned
            stats = dict(step=st['id'])
        else:
            assigned, initial, before, actions, inverted, remaining, resolved = planner.resolve(
                lay, assigned_prev, steps[idx - 1]['layout'], resolved_prev)
            resolved_prev = resolved
            per_card, pl, deps = recompile(m, lay, assigned, cards)
            # what changed against the previous step
            pairs = collections.defaultdict(lambda: {'refs': 0, 'targets': set(), 'sources': set()})
            for s, t in before:
                p = pairs[(initial[s], initial[t])]
                p['refs'] += m.tedges[s][t]
                p['targets'].add(t)
                p['sources'].add(s)
            ups = [a for a in actions if a['action'] == 'move up']
            downs = [a for a in actions if a['action'] == 'move down']
            ifaces = [a for a in actions if a['action'] == 'interface']
            moved_types = {a['type'] for a in ups + downs}
            files_moved = {files_of_type.get(t) for t in moved_types if files_of_type.get(t)}
            consumer_files = set()
            for a in ifaces:
                for s in m.tin.get(a['type'], ()):
                    if assigned.get(s) == a['to']:
                        f = files_of_type.get(s)
                        if f:
                            consumer_files.add(f)
            source_files = {files_of_type.get(s) for s, _ in before if files_of_type.get(s)}
            target_types = {t for _, t in before}
            internal_cross_all = set()
            area_proj = {a: p for p, al in lay for a in al}
            for r in m.refs:
                sp = assigned.get(r['source_type']) or area_proj.get(r['source_area'])
                tp = assigned.get(r['target_top_type'])
                if sp and tp and sp != tp and r['target_access'] != 'public':
                    internal_cross_all.add(r['target_symbol'])
            internal_cross = internal_cross_all - internal_prev
            internal_prev = internal_cross_all
            new_projects = [p for p, _ in lay if p not in {q for q, _ in steps[idx - 1]['layout']}]
            if st['id'] == 'host':
                changed_areas = ['Host']
            elif not new_projects:
                prev_area_proj = {a: p for p, al in steps[idx - 1]['layout'] for a in al}
                changed_areas = sorted(a for p, al in lay for a in al if prev_area_proj.get(a) != p)
            else:
                changed_areas = sorted({a for p in new_projects for a in dict(lay)[p]})
            internal_types = {t for t, r in m.types.items() if r['accessibility'] != 'public'}
            regs_scope = set(m.areas) - {'Host'} if st['id'] == 'host' else set(changed_areas)
            host_regs = sum(1 for d in m.di if d['area'] == 'Host'
                            and ((d['implementation_area'] in regs_scope and d['implementation_type'].split('<')[0] in internal_types)
                                 or (d['service_area'] in regs_scope and d['service_type'].split('<')[0] in internal_types)))
            types_changed = len(moved_types) + len({a['type'] for a in ifaces})
            files_touched = len(files_moved | consumer_files)
            stats = dict(step=st['id'], before=before, ups=ups, downs=downs, ifaces=ifaces, pairs=pairs,
                         files_moved=files_moved, consumer_files=consumer_files, source_files=source_files,
                         target_types=target_types, internal_cross=internal_cross, new_projects=new_projects,
                         changed_areas=changed_areas, host_regs=host_regs, types_changed=types_changed,
                         files_touched=files_touched, remaining=remaining)
            assigned_prev = assigned
        with_tests = recompile_with_tests(m, lay, assigned, cards, tests, mirrored=False)
        mirrored = recompile_with_tests(m, lay, assigned, cards, tests, mirrored=True)
        st['tests'] = (statistics.mean(with_tests), statistics.mean(mirrored), statistics.median(mirrored))
        st['state'] = (dict(assigned), set(resolved_prev))
        mean = statistics.mean(per_card) if per_card else 0
        p50 = statistics.median(per_card) if per_card else 0
        p90 = sorted(per_card)[int(0.9 * (len(per_card) - 1))] if per_card else 0
        full = sum(1 for x in per_card if x >= 0.95 * total_lines)
        model_rows.append([idx, st['id'], len(lay), round(mean), round(p50), round(p90),
                           round(mean / total_lines * args.compile_seconds, 1), full, len(per_card),
                           round(st['tests'][0]), round(st['tests'][1]), round(st['tests'][2])])
        st['metrics'] = dict(mean=mean, p50=p50, p90=p90, full=full, cards=len(per_card),
                             projects=len(lay), project_lines={p: pl[p] for p, _ in lay})
        st['stats'] = stats
        st['assigned'] = assigned

    write_csv(os.path.join(args.out, 'recompile-model.csv'),
              ['order', 'step', 'projects', 'mean_lines_per_backend_card', 'median_lines', 'p90_lines',
               'mean_seconds_at_measured_rate', 'cards_rebuilding_95pct_or_more', 'backend_cards',
               'mean_lines_with_test_projects_as_today', 'mean_lines_with_tests_mirrored',
               'median_lines_with_tests_mirrored'], model_rows)

    # plan rows
    prev_mean = None
    for idx, st in enumerate(steps):
        mt = st['metrics']
        if st['kind'] == 'baseline':
            prev_mean = mt['mean']
            continue
        s = st['stats']
        risk = []
        for a in s['changed_areas']:
            if a in ASSEMBLY_BOUND:
                risk.append(f'{a}: {ASSEMBLY_BOUND[a]}')
        if s['ifaces']:
            risk.append(f"{len({a['type'] for a in s['ifaces']})} services get an interface and a DI registration change")
        if s['host_regs']:
            risk.append(f"{s['host_regs']} Host registrations name internal types of the moved areas")
        level = 'low'
        if s['ifaces'] and len({a['type'] for a in s['ifaces']}) > 10 or any(a in ASSEMBLY_BOUND for a in s['changed_areas']):
            level = 'medium'
        if len({a['type'] for a in s['ifaces']}) > 30 or s['types_changed'] > 200:
            level = 'high'
        plan_rows.append([idx, st['id'], st['title'], ' '.join(PROJECT_NAMES.get(p, 'AgentStudio.' + p) for p in s['new_projects']),
                          ' '.join(s['changed_areas']), len(s['before']), len(s['source_files']), len(s['target_types']),
                          len(s['ups']), len({a['type'] for a in s['downs']}), len({a['type'] for a in s['ifaces']}),
                          len(s['consumer_files']), s['types_changed'], s['files_touched'], len(s['internal_cross']),
                          s['host_regs'], effort_size(s['types_changed'], s['files_touched']), level,
                          round(prev_mean), round(mt['mean']), round((prev_mean - mt['mean']) / total_lines * args.compile_seconds, 1),
                          '; '.join(risk)])
        plan_json.append({
            'order': idx, 'id': st['id'], 'title': st['title'], 'kind': st['kind'],
            'newProjects': [PROJECT_NAMES.get(p, 'AgentStudio.' + p) for p in s['new_projects']],
            'areas': s['changed_areas'],
            'upwardTypeReferences': len(s['before']),
            'upwardPairs': sorted([{'from': a, 'to': b, 'references': v['refs'], 'targetTypes': len(v['targets']),
                                    'sourceTypes': len(v['sources'])} for (a, b), v in s['pairs'].items()],
                                  key=lambda x: -x['references']),
            'moveUp': sorted({a['type'] for a in s['ups']}),
            'moveDown': sorted({a['type'] for a in s['downs']}),
            'interfaces': sorted({a['type'] for a in s['ifaces']}),
            'filesWithUpwardReferences': len(s['source_files']),
            'filesTouchedEstimate': s['files_touched'],
            'internalSymbolsCrossing': len(s['internal_cross']),
            'hostRegistrations': s['host_regs'],
            'effort': effort_size(s['types_changed'], s['files_touched']),
            'risk': level, 'riskNotes': risk,
            'meanLinesBefore': round(prev_mean), 'meanLinesAfter': round(mt['mean']),
            'medianLinesAfter': round(mt['p50']), 'p90LinesAfter': round(mt['p90']),
            'cardsRebuildingEverything': mt['full'], 'projects': mt['projects'],
            'projectLines': {PROJECT_NAMES.get(p, 'AgentStudio.' + p): v for p, v in mt['project_lines'].items()},
            'unresolved': len(s['remaining']),
        })
        prev_mean = mt['mean']
    action_rows = []
    for st in steps:
        if st['kind'] == 'baseline':
            continue
        for a in st['stats']['ups'] + st['stats']['downs'] + st['stats']['ifaces']:
            t = a['type']
            action_rows.append([st['id'], a['action'], t, m.type_area.get(t, ''), m.types.get(t, {}).get('kind', ''),
                                shape(m, t), type_lines(m, t), PROJECT_NAMES.get(a['from'], 'AgentStudio.' + str(a['from'])),
                                PROJECT_NAMES.get(a['to'], 'AgentStudio.' + str(a['to'])), m.type_file.get(t, '')])
    write_csv(os.path.join(args.out, 'cut-plan-actions.csv'),
              ['step', 'action', 'type', 'owning_area', 'kind', 'shape', 'lines', 'from_project', 'to_project', 'file'],
              action_rows)
    write_csv(os.path.join(args.out, 'cut-plan.csv'),
              ['order', 'step', 'title', 'new_projects', 'areas', 'upward_type_references', 'files_with_upward_references',
               'upward_target_types', 'types_moved_up', 'types_moved_down', 'interfaces', 'consumer_files_to_edit',
               'types_changed', 'files_touched_estimate', 'internal_symbols_crossing', 'host_registrations',
               'effort', 'risk', 'mean_lines_before', 'mean_lines_after', 'seconds_saved_per_card', 'risk_notes'],
              plan_rows)
    write_json(os.path.join(args.out, 'cut-plan.json'), {
        'method': {
            'planner': 'Type-level. A type that references a higher project and is used by nothing at or below its '
                       'project moves up. A data type or static helper whose upward closure has at most '
                       f'{MOVE_LIMIT_TYPES} types and {MOVE_LIMIT_LINES} lines and no service moves down with that '
                       'closure. Any other target keeps its project and gets an interface in the lower project.',
            'recompileModel': 'For each backend card of the last four weeks: the projects it touches, plus every '
                              'project that references (directly or transitively) a touched project whose '
                              'declarations changed. Reference assemblies include internal members because of '
                              'InternalsVisibleTo, so a changed internal signature also rebuilds dependents.',
            'compileSeconds': args.compile_seconds, 'compiledLines': total_lines,
        },
        'steps': plan_json})

    # --- loose areas: what-if extraction of each area alone, from the state after the Host step -------------
    host_step = next(st for st in steps if st['id'] == 'host')
    host_assigned, host_resolved = host_step['state']
    host_mean = host_step['metrics']['mean']
    step_of_area = {}
    for st in steps:
        prev_areas = None
    for i, st in enumerate(steps[1:], start=1):
        prev = {a: p for p, al in steps[i - 1]['layout'] for a in al}
        for p, al in st['layout']:
            for a in al:
                if prev.get(a) != p and a not in step_of_area and p not in ('Features', 'Monolith'):
                    step_of_area[a] = st['id']
    loose_rows = []
    for a in m.areas:
        if a in ROUGH_CORE or a == 'Host':
            continue
        lay = [x for x in host_step['layout']]
        feats = [b for b in dict(lay)['Features'] if b != a]
        if a in PLATFORM:
            lay = [('Shared', ['Shared']), (a, [a]), ('Features', feats), ('Host', ['Host'])]
            position = 'below the features'
        else:
            lay = [('Shared', ['Shared']), ('Features', feats), (a, [a]), ('Host', ['Host'])]
            position = 'above the features'
        assigned, initial, before, actions, inverted, remaining, resolved = planner.resolve(
            lay, host_assigned, host_step['layout'], host_resolved)
        per_card, _, _ = recompile(m, lay, assigned, cards)
        mean_after = statistics.mean(per_card)
        moved = {x['type'] for x in actions if x['action'] in ('move up', 'move down')}
        ifs = {x['type'] for x in actions if x['action'] == 'interface'}
        consumer_files = set()
        for x in actions:
            if x['action'] == 'interface':
                for u in m.tin.get(x['type'], ()):
                    if assigned.get(u) == x['to'] and m.type_file.get(u):
                        consumer_files.add(m.type_file[u])
        files_touched = len({m.type_file.get(t) for t in moved if m.type_file.get(t)} | consumer_files)
        source_files = {m.type_file.get(x) for x, _ in before if m.type_file.get(x)}
        fr = freq.get(a, {})
        gain_lines = host_mean - mean_after
        loose_rows.append({
            'area': a, 'lines': m.lines[a], 'position': position, 'upward_type_references': len(before),
            'files_with_upward_references': len(source_files), 'types_moved': len(moved), 'interfaces': len(ifs),
            'files_touched_estimate': files_touched, 'effort': effort_size(len(moved) + len(ifs), files_touched),
            'cards_4_weeks': int(fr.get('cards', 0) or 0), 'mean_lines_saved_per_card': round(gain_lines),
            'seconds_saved_per_card': round(gain_lines / total_lines * args.compile_seconds, 2),
            'planned_step': step_of_area.get(a, ''), 'assembly_bound_code': ASSEMBLY_BOUND.get(a, ''),
        })
    effort_rank = {'S': 1, 'M': 2, 'L': 3, 'XL': 4}
    loose_rows.sort(key=lambda r: (-(r['mean_lines_saved_per_card'] + 50) / (effort_rank[r['effort']] * (1 + r['types_moved'] + 2 * r['interfaces'])), r['area']))
    for i, r in enumerate(loose_rows, start=1):
        r['rank'] = i
    cols = ['rank', 'area', 'lines', 'position', 'upward_type_references', 'files_with_upward_references', 'types_moved',
            'interfaces', 'files_touched_estimate', 'effort', 'cards_4_weeks', 'mean_lines_saved_per_card',
            'seconds_saved_per_card', 'planned_step', 'assembly_bound_code']
    write_csv(os.path.join(args.out, 'loose-areas.csv'), cols, [[r[c] for c in cols] for r in loose_rows])

    # --- test usage ---------------------------------------------------------------------------------------
    usage_rows = []
    for name, tp in sorted(tests.projects.items()):
        per_area_files = collections.defaultdict(set)
        per_area_refs = collections.Counter()
        for (f, a), n in tp['refs'].items():
            per_area_files[a].add(f)
            per_area_refs[a] += n
        for a in sorted(per_area_files, key=lambda a: (-len(per_area_files[a]), a)):
            usage_rows.append([name, a, len(per_area_files[a]), per_area_refs[a]])
        dist = collections.Counter(min(len(v), 6) for v in tp['areas'].values())
        usage_rows.append([name, '(files referencing the backend)', len(tp['areas']), sum(per_area_refs.values())])
        usage_rows.append([name, '(all files)', len(tp['lines']), sum(tp['lines'].values())])
        for k in sorted(dist):
            usage_rows.append([name, f'(files referencing {k}{"+" if k == 6 else ""} areas)', dist[k], ''])
    write_csv(os.path.join(args.out, 'test-usage.csv'), ['test_project', 'backend_area', 'files', 'references'],
              usage_rows)

    # --- change coupling (backend areas) -------------------------------------------------------------
    write_csv(os.path.join(args.out, 'change-coupling.csv'),
              ['area_a', 'area_b', 'cards_both', 'cards_a', 'cards_b', 'share_of_smaller'],
              [[r['area_a'], r['area_b'], r['cards_both'], r['cards_a'], r['cards_b'],
                f"{int(r['cards_both']) / max(1, min(int(r['cards_a']), int(r['cards_b']))):.2f}"]
               for r in sorted(cochange, key=lambda r: (-int(r['cards_both']), r['area_a'], r['area_b']))
               if r['area_a'] in m.lines and r['area_b'] in m.lines])

    # --- rough vs measured ---------------------------------------------------------------------------------
    rough = [('Runner', 'Pipeline', 239), ('Pipeline', 'Runner', 147), ('Runner', 'Tasks', 94), ('Tasks', 'Runner', 85),
             ('Pipeline', 'Tasks', 89), ('Tasks', 'Pipeline', 73), ('Pipeline', 'Git', 73), ('Git', 'Pipeline', 24),
             ('Tasks', 'Git', 52), ('Git', 'Tasks', 20), ('Shared', 'Runner', 28), ('Shared', 'Pipeline', 23),
             ('Shared', 'Tasks', 12), ('Shared', 'Git', 12), ('Runner', 'Shared', 142), ('Pipeline', 'Shared', 143),
             ('Tasks', 'Shared', 149)]
    write_csv(os.path.join(args.out, 'rough-vs-measured.csv'),
              ['source_area', 'target_area', 'rough_files_by_type_names', 'measured_files', 'measured_types',
               'measured_symbols', 'measured_references'],
              [[a, b, n, len(edges[(a, b)]['files']), len(edges[(a, b)]['types']), len(edges[(a, b)]['symbols']),
                edges[(a, b)]['refs']] for a, b, n in rough])

    # --- alternatives: B (no core projects) next to C (all steps) -------------------------------------------
    core_projects = {'Git', 'Security', 'Cli', 'Tasks', 'Pipeline'}

    def without_core(layout):
        moved_back = [a for p, al in layout if p in core_projects for a in al]
        return [(p, al + moved_back if p == 'Features' else al) for p, al in layout if p not in core_projects]

    b_steps = [dict(st, layout=without_core(st['layout'])) for st in steps if not st['id'].startswith('core-')]
    b_assigned, b_resolved, b_changes, b_interfaces = None, set(), 0, 0
    for i, st in enumerate(b_steps):
        if i == 0:
            b_assigned = {t: 'Monolith' for t in m.type_area}
            continue
        b_assigned, _, _, actions, _, _, b_resolved = planner.resolve(
            st['layout'], b_assigned, b_steps[i - 1]['layout'], b_resolved)
        b_changes += (len({a['type'] for a in actions if a['action'] != 'interface'})
                      + len({a['type'] for a in actions if a['action'] == 'interface'}))
        b_interfaces += len({a['type'] for a in actions if a['action'] == 'interface'})
    b_layout = b_steps[-1]['layout']
    b_mean = statistics.mean(recompile(m, b_layout, b_assigned, cards)[0])
    b_today = statistics.mean(recompile_with_tests(m, b_layout, b_assigned, cards, tests, mirrored=False))
    b_mirrored = statistics.mean(recompile_with_tests(m, b_layout, b_assigned, cards, tests, mirrored=True))
    final_step = steps[-1]
    write_csv(os.path.join(args.out, 'alternatives.csv'),
              ['alternative', 'steps', 'cards', 'type_changes', 'interfaces', 'projects', 'mean_backend_lines',
               'mean_lines_with_tests_as_today', 'mean_lines_with_tests_mirrored'],
              [['A guard only', 0, 1, 0, 0, 1, round(steps[0]['metrics']['mean']), round(steps[0]['tests'][0]),
                round(steps[0]['tests'][1])],
               ['B peel the edges', len(b_steps) - 1, len(b_steps), b_changes, b_interfaces, len(b_layout), round(b_mean),
                round(b_today), round(b_mirrored)],
               ['C layered core', len(steps) - 1, len(steps) + 2, sum(int(r[12]) for r in plan_rows),
                sum(int(r[10]) for r in plan_rows), len(final_step['layout']), round(final_step['metrics']['mean']),
                round(final_step['tests'][0]), round(final_step['tests'][1])]])

    # --- summary ----------------------------------------------------------------------------------------
    final = steps[-1]
    summary = {
        'subject': '2bc014b29da926e4125a6bbabd41f2aff954638a',
        'measuredAt': '2026-12-06',
        'analysis': {k: v for k, v in m.summary.items() if k != 'timingsSeconds'},
        'areas': len(m.areas), 'files': sum(m.nfiles[a] for a in m.areas),
        'physicalLines': total_lines, 'areaLines': sum(m.lines[a] for a in m.areas),
        'codeLines': sum(m.code_lines[a] for a in m.lines),
        'declaredTypes': len(m.types),
        'internalSymbolsAcrossAreas': len({r['target_symbol'] for r in m.refs if r['target_access'] != 'public'
                                           and m.real(r['source_area']) and m.real(r['target_area'])}),
        'simpleTypeNamesInSeveralAreas': sum(1 for names in _simple_name_areas(m).values() if len(names) > 1),
        'areaEdges': len(edges),
        'crossAreaReferences': sum(x['refs'] for x in edges.values()),
        'cycles': {str(c['minimumFiles']): [{'areas': x['areaCount'], 'lines': x['lines']} for x in c['components']]
                   for c in cyc},
        'sharedToFeature': {'rows': len(shared_rows), 'files': len({r[0] for r in shared_rows}),
                            'targetAreas': len({r[3] for r in shared_rows}), 'targetTypes': len({r[4] for r in shared_rows})},
        'compileSeconds': args.compile_seconds,
        'coupling': {'backendCards': len(cards),
                     'cardsWithDeclarationChange': sum(1 for c in cards if c['api']),
                     'areasPerCard': coupling_summary.get('backend_areas_per_card_excluding_backend_root'),
                     'claim59': coupling_summary.get('claim_check')},
        'tests': {'linesAllTestProjects': tests.total_lines(),
                  'baselineWithTests': round(steps[0]['tests'][0]), 'finalWithTestsAsToday': round(final['tests'][0]),
                  'finalWithTestsMirrored': round(final['tests'][1]), 'finalMedianWithTestsMirrored': round(final['tests'][2])},
        'model': {'baselineMean': round(steps[0]['metrics']['mean']), 'finalMean': round(final['metrics']['mean']),
                  'finalMedian': round(final['metrics']['p50']), 'finalP90': round(final['metrics']['p90']),
                  'finalProjects': final['metrics']['projects']},
    }
    write_json(os.path.join(args.out, 'summary.json'), summary)

    with open(os.path.join(args.out, 'graph-before.svg'), 'w', encoding='utf-8') as f:
        f.write(svg_before(m, edges, cyc) + '\n')
    final_lines = collections.Counter(final['metrics']['project_lines'])
    with open(os.path.join(args.out, 'graph-after.svg'), 'w', encoding='utf-8') as f:
        f.write(svg_after(m, final['layout'], final_lines, None) + '\n')
    with open(os.path.join(args.out, 'recompile-steps.svg'), 'w', encoding='utf-8') as f:
        f.write(svg_model(steps, total_lines, args.compile_seconds) + '\n')
    print(json.dumps(summary['model']), json.dumps(summary['cycles']))



if __name__ == '__main__':
    main()
