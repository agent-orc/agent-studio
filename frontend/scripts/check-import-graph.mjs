#!/usr/bin/env node
/**
 * Frontend layer import guard (AGT-4998, frontend layering slice F01).
 *
 * Builds the compiler-resolved import graph of production TypeScript under
 * src/app (see scripts/import-graph.mjs) and enforces the layer direction of
 * docs/frontend-layering/index.html (R1 to R5):
 *   - core may not import domain or features; domain may not import features;
 *   - legacy shared folders (services, models, components, utils, pipes,
 *     directives, concept-docs) may not import features;
 *   - only registered root entries compose the app, and nothing below them
 *     imports a root file;
 *   - a cross-feature import must target a registered public entry and must
 *     not be an edge inside a feature cycle.
 * Existing violations are allowed only by the exact checked-in baseline
 * (source, target, edge kind, rule, owner). A stale baseline entry fails, so
 * the exceptions can only shrink deliberately. The baseline also lists the
 * members of each import cycle, and a member that joins or leaves a cycle
 * fails. Counts are only reported, never recorded, so an edge that keeps the
 * cycle members needs no change of the recorded cycles.
 *
 * Usage:
 *   node scripts/check-import-graph.mjs                 enforce policy and baseline
 *   node scripts/check-import-graph.mjs --report        print graph counts only (any revision)
 *   node scripts/check-import-graph.mjs --update-baseline   rewrite the baseline from the current tree
 * Options: --root <frontend dir> --tsconfig <file> --policy <file> --baseline <file> --json
 */
import { existsSync, readFileSync, writeFileSync } from 'node:fs';
import { resolve } from 'node:path';

import { analyzeFeatures, buildFileGraph, classify } from './import-graph.mjs';

const args = process.argv.slice(2);
function option(name, fallback) {
  const at = args.indexOf(`--${name}`);
  return at < 0 ? fallback : args[at + 1];
}
const flag = (name) => args.includes(`--${name}`);
const root = resolve(option('root', '.'));
const tsconfig = option('tsconfig', 'tsconfig.app.json');
const policyPath = resolve(root, option('policy', 'scripts/import-graph-policy.json'));
const baselinePath = resolve(root, option('baseline', 'scripts/import-graph-baseline.json'));

const NON_DYNAMIC = ['import', 'type-import', 're-export', 'import-equals', 'import-type'];

/** Slice of the Dossier card plan that owns the removal of an exception. */
function defaultOwner({ rule, source, target }) {
  const from = classify(source).feature;
  const to = classify(target).feature;
  const pair = new Set([from, to]);
  if (rule === 'legacy-shared-to-feature') return 'F14 Close legacy shared import paths';
  if (rule === 'root-composition') return 'F15 Apply the layout choice at the root';
  if (rule === 'core-to-domain' || rule === 'core-to-feature' || rule === 'domain-to-feature') return 'F28 Enforce strict frontend layer and timer rules';
  if (pair.has('polling')) return 'F05 Invert task poller fetch dependencies';
  if (pair.has('team-member-team') && pair.has('orchestrator')) return 'F06 Separate team member assignments from orchestration';
  if ((pair.has('shell') && pair.has('studio-shell')) || (from === 'release-pages' && to === 'project-detail')) {
    return 'F16 Separate shell composition and route codecs';
  }
  if (pair.has('board') && pair.has('task-detail')) return 'F17 Separate board commands from task detail';
  if (rule === 'feature-cycle' && (pair.has('board') || pair.has('orchestrator'))) return 'F24 Remove board and orchestration cycle edges';
  if (rule === 'feature-cycle') return 'F25 Remove workspace and usage cycle edges';
  return 'F28 Enforce strict frontend layer and timer rules';
}

function witness(adjacency, from, to) {
  // Shortest feature path to -> ... -> from, which closes the cycle with from -> to.
  const previous = new Map([[to, null]]);
  const queue = [to];
  while (queue.length) {
    const node = queue.shift();
    if (node === from) break;
    for (const next of adjacency.get(node) ?? []) {
      if (!previous.has(next)) { previous.set(next, node); queue.push(next); }
    }
  }
  if (!previous.has(from)) return null;
  const path = [];
  for (let node = from; node !== null; node = previous.get(node)) path.unshift(node);
  return [from, ...path].join(' -> ');
}

/** Evaluate the layer rules; returns { violations, failures } (failures cannot be baselined). */
function evaluate(graph, analysis, policy) {
  const violations = [];
  const failures = [];
  const rootEntries = new Set(policy.rootEntries ?? []);
  const publicEntries = policy.publicEntries ?? {};
  const files = new Set(graph.files);
  const sccOf = new Map();
  analysis.directSccs.forEach((component, index) => component.members.forEach((member) => sccOf.set(member, index)));

  for (const entry of rootEntries) if (!files.has(entry)) failures.push(`policy: registered root entry ${entry} does not exist.`);
  for (const [feature, entries] of Object.entries(publicEntries)) {
    for (const entry of entries) {
      if (classify(entry).feature !== feature) failures.push(`policy: public entry ${entry} is not inside features/${feature}.`);
      else if (!files.has(entry)) failures.push(`policy: public entry ${entry} does not exist.`);
    }
  }
  for (const file of graph.files) {
    const { layer } = classify(file);
    if (layer === 'root' && !rootEntries.has(file)) {
      failures.push(`${file}: file at the app root is not a registered root entry; add it to rootEntries in the policy or move it into a layer.`);
    } else if (layer === 'unclassified') {
      failures.push(`${file}: folder is not a known layer (core, domain, features/<name> or a legacy shared folder).`);
    }
  }
  for (const item of graph.computed) {
    failures.push(`${item.source}:${item.line}: dynamic import() needs a string literal target so the guard can resolve it.`);
  }
  for (const item of graph.unresolved) {
    failures.push(`${item.source}:${item.line}: cannot resolve '${item.specifier}'.`);
  }

  for (const edge of graph.edges) {
    const from = classify(edge.source);
    const to = classify(edge.target);
    const flag = (rule, detail) => violations.push({ ...edge, rule, detail });
    if (from.layer === 'root') continue;
    if (to.layer === 'root') { flag('root-composition', 'only registered root entries compose the app'); continue; }
    if (from.layer === 'core' && to.layer === 'domain') flag('core-to-domain', 'core may not import domain');
    if (from.layer === 'core' && to.layer === 'feature') flag('core-to-feature', 'core may not import features');
    if (from.layer === 'domain' && to.layer === 'feature') flag('domain-to-feature', 'domain may not import features');
    if (from.layer === 'legacy-shared' && to.layer === 'feature') flag('legacy-shared-to-feature', `${from.area}/ may not import features`);
    if (from.layer === 'feature' && to.layer === 'feature' && from.feature !== to.feature) {
      if (!(publicEntries[to.feature] ?? []).includes(edge.target)) {
        flag('feature-private-entry', `features/${to.feature} has no registered public entry at this path`);
      }
      const component = sccOf.get(from.feature);
      if (component !== undefined && component === sccOf.get(to.feature)) {
        flag('feature-cycle', `cycle ${witness(analysis.directAdjacency, from.feature, to.feature)}`);
      }
    }
  }
  return { violations, failures };
}

const keyOf = (entry) => `${entry.source}|${entry.target}|${entry.kind}|${entry.rule}`;

function graphSummary(analysis) {
  return {
    features: analysis.features,
    featureEdges: analysis.featureEdges,
    directSccs: analysis.directSccs,
    projectedSccs: analysis.projectedSccs,
  };
}

/** Members of each cycle, ordered by first member so a change of size moves no other cycle. */
function cycleMembers(analysis) {
  const members = (components) => components.map((component) => component.members)
    .sort((a, b) => (a[0] < b[0] ? -1 : a[0] > b[0] ? 1 : 0));
  return { direct: members(analysis.directSccs), projected: members(analysis.projectedSccs) };
}

/** The cycle that shares the most members with the given one, or an empty list. */
function closestCycle(cycle, candidates) {
  let best = [];
  let shared = 0;
  for (const candidate of candidates) {
    const count = candidate.filter((member) => cycle.includes(member)).length;
    if (count > shared) { best = candidate; shared = count; }
  }
  return best;
}

/** Name every member that joined or left a recorded cycle, including merged and split cycles. */
function compareCycles(recorded, current) {
  const hint = 'if this is intended, run npm run lint:import-graph:update and review the diff.';
  const failures = [];
  for (const kind of ['direct', 'projected']) {
    const before = recorded?.[kind] ?? [];
    const after = current[kind];
    for (const cycle of after) {
      const known = closestCycle(cycle, before);
      const target = known.length ? `the recorded ${kind} cycle of ${known[0]}` : `a new ${kind} cycle (${cycle.join(', ')})`;
      for (const member of cycle) if (!known.includes(member)) failures.push(`cycles: ${member} joined ${target}; ${hint}`);
    }
    for (const cycle of before) {
      const remaining = closestCycle(cycle, after);
      for (const member of cycle) if (!remaining.includes(member)) failures.push(`cycles: ${member} left the recorded ${kind} cycle of ${cycle[0]}; ${hint}`);
    }
  }
  if (!failures.length && JSON.stringify(recorded) !== JSON.stringify(current)) {
    failures.push('cycles: the recorded members are not sorted or not unique; run npm run lint:import-graph:update.');
  }
  return failures;
}

function printReport(summary, extra) {
  console.log(`Import graph: ${summary.features} features, ${summary.featureEdges} direct feature edges.`);
  for (const scc of summary.directSccs) {
    console.log(`  direct feature SCC: ${scc.size} folders, ${scc.edges} internal edges: ${scc.members.join(', ')}`);
  }
  for (const scc of summary.projectedSccs) {
    console.log(`  projected area SCC: ${scc.size} areas (${scc.features} features), ${scc.edges} internal edges`);
  }
  if (extra) console.log(extra);
}

function main() {
  const graph = buildFileGraph({ frontendRoot: root, tsconfig });
  const analysis = analyzeFeatures(graph);
  const summary = graphSummary(analysis);
  const withoutDynamic = analyzeFeatures(graph, { includeKinds: NON_DYNAMIC });
  const dynamicNote = `  without literal dynamic imports: ${withoutDynamic.featureEdges} edges; largest direct SCC `
    + `${withoutDynamic.directSccs[0]?.size ?? 0} folders, ${withoutDynamic.directSccs[0]?.edges ?? 0} internal edges.`;

  if (flag('report')) {
    if (flag('json')) {
      console.log(JSON.stringify({ ...summary, withoutDynamic: graphSummary(withoutDynamic), files: graph.files.length, fileEdges: graph.edges.length }, null, 2));
    } else {
      printReport(summary, dynamicNote);
    }
    return;
  }

  const policy = JSON.parse(readFileSync(policyPath, 'utf8'));
  const { violations, failures } = evaluate(graph, analysis, policy);
  const current = new Map();
  for (const violation of violations) if (!current.has(keyOf(violation))) current.set(keyOf(violation), violation);

  if (flag('update-baseline')) {
    const previous = existsSync(baselinePath) ? JSON.parse(readFileSync(baselinePath, 'utf8')) : { exceptions: [] };
    const owners = new Map((previous.exceptions ?? []).map((entry) => [keyOf(entry), entry.owner]));
    const exceptions = [...current.values()]
      .map(({ source, target, kind, rule }) => ({ source, target, kind, rule, owner: owners.get(keyOf({ source, target, kind, rule })) ?? defaultOwner({ source, target, rule }) }))
      .sort((a, b) => keyOf(a).localeCompare(keyOf(b)));
    const baseline = {
      description: 'Exact existing frontend import exceptions (AGT-4998, slice F01 of docs/frontend-layering). Remove entries as the layering cards land; never add new ones.',
      cycles: cycleMembers(analysis),
      exceptions,
    };
    // One exception per line keeps review diffs of removals readable.
    const head = JSON.stringify({ description: baseline.description, cycles: baseline.cycles }, null, 2).replace(/\n}$/, '');
    const rows = exceptions.map((entry) => `    ${JSON.stringify(entry)}`).join(',\n');
    writeFileSync(baselinePath, `${head},\n  "exceptions": [\n${rows}\n  ]\n}\n`);
    printReport(summary, `Wrote ${exceptions.length} exceptions to ${baselinePath}.`);
    if (failures.length) {
      console.error(`Import graph check has failures that a baseline cannot allow:\n${failures.map((line) => `  - ${line}`).join('\n')}`);
      process.exitCode = 1;
    }
    return;
  }

  const baseline = JSON.parse(readFileSync(baselinePath, 'utf8'));
  const allowed = new Map();
  for (const entry of baseline.exceptions ?? []) {
    const key = keyOf(entry);
    if (allowed.has(key)) failures.push(`baseline: duplicate exception ${key}.`);
    if (typeof entry.owner !== 'string' || entry.owner.trim() === '') failures.push(`baseline: exception ${key} needs an owner.`);
    allowed.set(key, entry);
  }
  for (const [key, violation] of current) {
    if (!allowed.has(key)) {
      const lines = violations.filter((item) => keyOf(item) === key).map((item) => item.line).join(', ');
      failures.push(`${violation.source}:${lines}: ${violation.kind} of ${violation.target} breaks ${violation.rule} (${violation.detail}).`);
    }
  }
  for (const [key, entry] of allowed) {
    if (!current.has(key)) failures.push(`baseline: stale exception ${key} (owner ${entry.owner}); remove it.`);
  }
  failures.push(...compareCycles(baseline.cycles, cycleMembers(analysis)));

  printReport(summary, dynamicNote);
  if (failures.length) {
    console.error(`Import graph check FAILED (${failures.length}):\n${failures.map((line) => `  - ${line}`).join('\n')}`);
    process.exitCode = 1;
    return;
  }
  console.log(`Import graph check OK: ${allowed.size} baseline exceptions, ${graph.edges.length} resolved file edges.`);
}

main();
