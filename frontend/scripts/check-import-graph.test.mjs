import { test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdtempSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const checker = fileURLToPath(new URL('./check-import-graph.mjs', import.meta.url));
const frontend = fileURLToPath(new URL('../', import.meta.url));

const tsconfig = {
  compilerOptions: {
    strict: true,
    target: 'ES2022',
    module: 'preserve',
    paths: { '@app/*': ['./src/app/*'] },
  },
  include: ['src/**/*.ts'],
};

/** A small app with one file per layer and only downward or public imports. */
const allowedApp = {
  'app.ts': "import { Board } from './features/board/index';\nexport const App = Board;\n",
  'app.config.ts': "export const config = { lazy: () => import('./features/board/index') };\n",
  'core/http/transport.ts': 'export const get = (url: string) => url;\n',
  'domain/tasks/task.ts': "import { get } from '../../core/http/transport';\nexport interface Task { id: string }\nexport const load = () => get('/tasks');\n",
  'domain/tasks/index.ts': "export * from './task';\n",
  'services/task.service.ts': "import { load } from '@app/domain/tasks/index';\nexport const service = load;\n",
  'features/tokens/index.ts': "export { cost } from './cost';\n",
  'features/tokens/cost.ts': "import type { Task } from '../../domain/tasks/task';\nexport const cost = (task: Task) => task.id.length;\n",
  'features/board/index.ts': "export { Board } from './board';\n",
  'features/board/board.ts': [
    "import { cost } from '../tokens/index';",
    "import { service } from '../../services/task.service';",
    "import { get } from '@app/core/http/transport';",
    "export const Board = () => [cost({ id: get('x') }), service()];",
    "export const lazyDetail = () => import('./board-detail');",
    '',
  ].join('\n'),
  'features/board/board-detail.ts': 'export const detail = 1;\n',
  'features/board/board.spec.ts': "import '../tokens/cost';\n",
  'features/board/testing/fake-board.ts': "import '../../tokens/cost';\n",
};

const policy = {
  rootEntries: ['app.config.ts', 'app.ts'],
  publicEntries: { board: ['features/board/index.ts'], tokens: ['features/tokens/index.ts'] },
};

function writeApp(dir, files) {
  writeFileSync(join(dir, 'tsconfig.app.json'), JSON.stringify(tsconfig));
  for (const [path, text] of Object.entries(files)) {
    if (text === undefined) continue;
    const file = join(dir, 'src', 'app', path);
    mkdirSync(dirname(file), { recursive: true });
    writeFileSync(file, text);
  }
}

function exec(dir, extra) {
  const result = spawnSync(process.execPath, [checker, '--root', dir, ...extra], { encoding: 'utf8' });
  return { code: result.status, out: `${result.stdout}${result.stderr}` };
}

function report(dir) {
  const result = exec(dir, ['--report', '--json']);
  assert.equal(result.code, 0, result.out);
  return JSON.parse(result.out);
}

/**
 * Record the baseline of the allowed app plus `recorded`, then run the guard on
 * the allowed app plus `changes`. Both trees are the same unless
 * options.recorded says otherwise, so a run only fails for rule violations or
 * the scenario under test.
 */
function run(changes = {}, options = {}) {
  const dir = mkdtempSync(join(tmpdir(), 'import-graph-'));
  try {
    const files = ['--policy', 'policy.json', '--baseline', 'baseline.json'];
    const baselinePath = join(dir, 'baseline.json');
    writeFileSync(join(dir, 'policy.json'), JSON.stringify(options.policy ?? policy));
    writeApp(dir, { ...allowedApp, ...(options.recorded ?? changes) });
    // The exit code reports failures of the tree that a baseline cannot allow; the baseline is written anyway.
    exec(dir, ['--update-baseline', ...files]);
    const baseline = JSON.parse(readFileSync(baselinePath, 'utf8'));
    baseline.exceptions = options.exceptions ?? [];
    writeFileSync(baselinePath, JSON.stringify(options.edit ? options.edit(baseline) : baseline));
    rmSync(join(dir, 'src'), { recursive: true });
    writeApp(dir, { ...allowedApp, ...changes });
    return exec(dir, files);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}

test('accepts downward imports, public peer entries, aliases and literal lazy loads', () => {
  const result = run();
  assert.equal(result.code, 0, result.out);
  assert.match(result.out, /2 features, 1 direct feature edges/);
});

test('ignores specs and testing helpers', () => {
  // Both files above import a private tokens file; the allowed run proves they are out of scope.
  assert.equal(run({ 'features/board/fixtures/data.ts': "import '../../tokens/cost';\n" }).code, 0);
});

test('rejects a relative core import of a feature', () => {
  const result = run({ 'core/http/transport.ts': "import { cost } from '../../features/tokens/index';\nexport const get = (url: string) => url + cost;\n" });
  assert.equal(result.code, 1);
  assert.match(result.out, /core\/http\/transport\.ts:1: import of features\/tokens\/index\.ts breaks core-to-feature/);
});

test('rejects a core import of domain', () => {
  const result = run({ 'core/http/extra.ts': "import { load } from '../../domain/tasks/task';\nexport const x = load;\n" });
  assert.equal(result.code, 1);
  assert.match(result.out, /breaks core-to-domain/);
});

test('rejects an aliased domain import of a feature', () => {
  const result = run({ 'domain/tasks/extra.ts': "import { Board } from '@app/features/board/index';\nexport const x = Board;\n" });
  assert.equal(result.code, 1);
  assert.match(result.out, /domain\/tasks\/extra\.ts:1: import of features\/board\/index\.ts breaks domain-to-feature/);
});

test('rejects a type-only import from a legacy shared folder', () => {
  const result = run({ 'models/task.model.ts': "import type { cost } from '../features/tokens/cost';\nexport type C = typeof cost;\n" });
  assert.equal(result.code, 1);
  assert.match(result.out, /models\/task\.model\.ts:1: type-import of features\/tokens\/cost\.ts breaks legacy-shared-to-feature/);
});

test('rejects named type imports and inline import types', () => {
  const named = run({ 'utils/a.ts': "import { type cost } from '../features/tokens/cost';\nexport type C = typeof cost;\n" });
  assert.match(named.out, /type-import of features\/tokens\/cost\.ts breaks legacy-shared-to-feature/);
  const inline = run({ 'pipes/a.ts': "export type C = typeof import('../features/tokens/cost').cost;\n" });
  assert.equal(inline.code, 1);
  assert.match(inline.out, /import-type of features\/tokens\/cost\.ts breaks legacy-shared-to-feature/);
});

test('a domain barrel cannot hide a feature behind a re-export', () => {
  const result = run({ 'domain/tasks/index.ts': "export * from './task';\nexport { Board } from '../../features/board/board';\n" });
  assert.equal(result.code, 1);
  assert.match(result.out, /domain\/tasks\/index\.ts:2: re-export of features\/board\/board\.ts breaks domain-to-feature/);
});

test('a directory barrel import resolves to its index file', () => {
  const result = run({ 'services/extra.ts': "import { Board } from '../features/board';\nexport const x = Board;\n" });
  assert.equal(result.code, 1);
  assert.match(result.out, /import of features\/board\/index\.ts breaks legacy-shared-to-feature/);
});

test('rejects a literal lazy load and import-equals of a feature from shared code', () => {
  const lazy = run({ 'components/a.ts': "export const open = () => import('../features/board/index');\n" });
  assert.equal(lazy.code, 1);
  assert.match(lazy.out, /dynamic-import of features\/board\/index\.ts breaks legacy-shared-to-feature/);
  const equals = run({ 'directives/a.ts': "import board = require('../features/board/index');\nexport const x = board;\n" });
  assert.equal(equals.code, 1);
  assert.match(equals.out, /import-equals of features\/board\/index\.ts breaks legacy-shared-to-feature/);
});

test('rejects a computed lazy load target', () => {
  const result = run({ 'features/board/open.ts': "const name = 'board-detail';\nexport const open = () => import(`./${name}`);\n" });
  assert.equal(result.code, 1);
  assert.match(result.out, /features\/board\/open\.ts:2: dynamic import\(\) needs a string literal target/);
});

test('rejects a peer import that bypasses the public entry', () => {
  const result = run({ 'features/board/extra.ts': "import { cost } from '../tokens/cost';\nexport const x = cost;\n" });
  assert.equal(result.code, 1);
  assert.match(result.out, /import of features\/tokens\/cost\.ts breaks feature-private-entry/);
});

test('rejects a new feature cycle edge even through public entries', () => {
  const result = run({
    'features/tokens/index.ts': "export { cost } from './cost';\nexport const lazyBoard = () => import('../board/index');\n",
  });
  assert.equal(result.code, 1);
  assert.match(result.out, /features\/tokens\/index\.ts:2: dynamic-import of features\/board\/index\.ts breaks feature-cycle \(cycle tokens -> board -> tokens\)/);
  assert.match(result.out, /direct feature SCC: 2 folders/);
});

test('rejects imports of root composition and unregistered root files', () => {
  const upward = run({ 'services/extra.ts': "import { App } from '../app';\nexport const x = App;\n" });
  assert.equal(upward.code, 1);
  assert.match(upward.out, /breaks root-composition/);
  const unregistered = run({ 'bootstrap.ts': "import { Board } from './features/board/index';\nexport const x = Board;\n" });
  assert.equal(unregistered.code, 1);
  assert.match(unregistered.out, /bootstrap\.ts: file at the app root is not a registered root entry/);
});

test('rejects an internal specifier that does not resolve', () => {
  const result = run({ 'services/extra.ts': "import { gone } from '../features/gone/index';\nexport const x = gone;\n" });
  assert.equal(result.code, 1);
  assert.match(result.out, /cannot resolve '\.\.\/features\/gone\/index'/);
});

test('an exact baseline exception allows an existing edge and a stale one fails', () => {
  const change = { 'models/task.model.ts': "import type { cost } from '../features/tokens/cost';\nexport type C = typeof cost;\n" };
  const exception = { source: 'models/task.model.ts', target: 'features/tokens/cost.ts', kind: 'type-import', rule: 'legacy-shared-to-feature', owner: 'F14' };
  assert.equal(run(change, { exceptions: [exception] }).code, 0);
  // A different edge kind is a new violation, not the baselined one.
  const valueImport = run({ 'models/task.model.ts': "import { cost } from '../features/tokens/cost';\nexport const c = cost;\n" }, { exceptions: [exception] });
  assert.equal(valueImport.code, 1);
  assert.match(valueImport.out, /stale exception models\/task\.model\.ts\|features\/tokens\/cost\.ts\|type-import/);
  const stale = run({}, { exceptions: [exception] });
  assert.equal(stale.code, 1);
  assert.match(stale.out, /stale exception/);
  const ownerless = run(change, { exceptions: [{ ...exception, owner: '' }] });
  assert.equal(ownerless.code, 1);
  assert.match(ownerless.out, /needs an owner/);
});

/** A feature with one file that imports the public entries of other features. */
const feature = (...targets) => [...targets.map((target) => `import '../${target}/index';`), 'export {};', ''].join('\n');
const cycleEdge = (source, target) => ({
  source: `features/${source}/index.ts`, target: `features/${target}/index.ts`, kind: 'import', rule: 'feature-cycle', owner: 'F25',
});
const cyclePolicy = {
  ...policy,
  publicEntries: { ...policy.publicEntries, ...Object.fromEntries(['a', 'b', 'c', 'd'].map((name) => [name, [`features/${name}/index.ts`]])) },
};
/** a -> b -> c -> a is a cycle; d stands outside and only imports a. */
const cycleApp = {
  'features/a/index.ts': feature('b'),
  'features/b/index.ts': feature('c'),
  'features/c/index.ts': feature('a'),
  'features/d/index.ts': feature('a'),
};
const cycleExceptions = [cycleEdge('a', 'b'), cycleEdge('b', 'c'), cycleEdge('c', 'a')];

test('an additional feature edge inside a cycle needs only its exception', () => {
  const changes = { ...cycleApp, 'features/a/index.ts': feature('b', 'c') };
  const options = { recorded: cycleApp, policy: cyclePolicy };
  const result = run(changes, { ...options, exceptions: [...cycleExceptions, cycleEdge('a', 'c')] });
  assert.equal(result.code, 0, result.out);
  assert.match(result.out, /direct feature SCC: 3 folders, 4 internal edges/);
  const unlisted = run(changes, { ...options, exceptions: cycleExceptions });
  assert.equal(unlisted.code, 1);
  assert.match(unlisted.out, /features\/a\/index\.ts:2: import of features\/c\/index\.ts breaks feature-cycle/);
});

test('an additional allowed edge inside a projected cycle passes without a new baseline', () => {
  // board -> services -> models -> board is the cycle; board -> models is new and breaks no rule.
  const recorded = {
    'services/task.service.ts': "import '../models/task.model';\nexport const service = () => 1;\n",
    'models/task.model.ts': "import '../features/board/index';\nexport const model = 1;\n",
  };
  const exception = { source: 'models/task.model.ts', target: 'features/board/index.ts', kind: 'import', rule: 'legacy-shared-to-feature', owner: 'F14' };
  const before = run(recorded, { exceptions: [exception] });
  assert.equal(before.code, 0, before.out);
  assert.match(before.out, /projected area SCC: 3 areas \(1 features\), 3 internal edges/);
  const result = run({ ...recorded, 'features/board/board-detail.ts': "import '../../models/task.model';\nexport const detail = 1;\n" },
    { recorded, exceptions: [exception] });
  assert.equal(result.code, 0, result.out);
  assert.match(result.out, /projected area SCC: 3 areas \(1 features\), 4 internal edges/);
});

test('a feature that joins a cycle fails with its name', () => {
  const result = run({ ...cycleApp, 'features/c/index.ts': feature('a', 'd') }, {
    recorded: cycleApp, policy: cyclePolicy, exceptions: [...cycleExceptions, cycleEdge('c', 'd'), cycleEdge('d', 'a')],
  });
  assert.equal(result.code, 1);
  assert.match(result.out, /check FAILED \(2\)/);
  assert.match(result.out, /cycles: d joined the recorded direct cycle of a;/);
  assert.match(result.out, /cycles: features\/d joined the recorded projected cycle of features\/a;/);
});

test('a feature that left a cycle fails with its name', () => {
  const result = run({ ...cycleApp, 'features/b/index.ts': feature('c', 'a'), 'features/c/index.ts': feature() }, {
    recorded: cycleApp, policy: cyclePolicy, exceptions: [cycleEdge('a', 'b'), cycleEdge('b', 'a')],
  });
  assert.equal(result.code, 1);
  assert.match(result.out, /check FAILED \(2\)/);
  assert.match(result.out, /cycles: c left the recorded direct cycle of a;/);
  assert.match(result.out, /cycles: features\/c left the recorded projected cycle of features\/a;/);
});

test('two cycles that merge, split or appear are named', () => {
  const pairs = {
    'features/a/index.ts': feature('b'), 'features/b/index.ts': feature('a'),
    'features/c/index.ts': feature('d'), 'features/d/index.ts': feature('c'),
  };
  const merged = { ...pairs, 'features/b/index.ts': feature('a', 'c'), 'features/d/index.ts': feature('c', 'a') };
  const pairExceptions = [cycleEdge('a', 'b'), cycleEdge('b', 'a'), cycleEdge('c', 'd'), cycleEdge('d', 'c')];
  const mergedExceptions = [...pairExceptions, cycleEdge('b', 'c'), cycleEdge('d', 'a')];
  const merge = run(merged, { recorded: pairs, policy: cyclePolicy, exceptions: mergedExceptions });
  assert.equal(merge.code, 1);
  assert.match(merge.out, /cycles: c joined the recorded direct cycle of a;/);
  const split = run(pairs, { recorded: merged, policy: cyclePolicy, exceptions: pairExceptions });
  assert.equal(split.code, 1);
  assert.match(split.out, /cycles: c left the recorded direct cycle of a;/);
  const appeared = run(pairs, { recorded: {}, policy: cyclePolicy, exceptions: pairExceptions });
  assert.equal(appeared.code, 1);
  assert.match(appeared.out, /cycles: a joined a new direct cycle \(a, b\);/);
});

test('recorded cycle members must be sorted', () => {
  const edit = (baseline) => ({ ...baseline, cycles: { ...baseline.cycles, direct: baseline.cycles.direct.map((cycle) => [...cycle].reverse()) } });
  const result = run(cycleApp, { policy: cyclePolicy, exceptions: cycleExceptions, edit });
  assert.equal(result.code, 1);
  assert.match(result.out, /recorded members are not sorted or not unique/);
});

test('rejects a public entry outside its feature', () => {
  const result = run({}, { policy: { ...policy, publicEntries: { board: ['features/tokens/index.ts'] } } });
  assert.equal(result.code, 1);
  assert.match(result.out, /public entry features\/tokens\/index\.ts is not inside features\/board/);
});

// Acceptance of AGT-4998: the Dossier counts at develop f71abd0f38 (8 December 2026).
const pinned = 'f71abd0f38';
const hasPinned = spawnSync('git', ['cat-file', '-e', `${pinned}^{commit}`], { cwd: frontend }).status === 0;
test('reports 51 features, 177 edges and the 29-folder SCC at the pinned Dossier revision', { skip: hasPinned ? false : `${pinned} is not in this clone` }, () => {
  const dir = mkdtempSync(join(tmpdir(), 'import-graph-pinned-'));
  try {
    const top = execFileSync('git', ['rev-parse', '--show-toplevel'], { cwd: frontend, encoding: 'utf8' }).trim();
    const archive = execFileSync('git', ['archive', pinned, 'frontend/src/app', 'frontend/tsconfig.json', 'frontend/tsconfig.app.json'], { cwd: top, maxBuffer: 1 << 30 });
    execFileSync('tar', ['-x', '-C', dir], { input: archive });
    const graph = report(join(dir, 'frontend'));
    assert.equal(graph.features, 51);
    assert.equal(graph.featureEdges, 177);
    assert.equal(graph.directSccs.length, 1);
    assert.equal(graph.directSccs[0].size, 29);
    assert.equal(graph.directSccs[0].edges, 126);
    assert.equal(graph.withoutDynamic.directSccs[0].size, 29);
    assert.equal(graph.withoutDynamic.directSccs[0].edges, 125);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
