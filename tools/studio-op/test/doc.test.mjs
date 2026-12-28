// AGT-4761 (Owner decision S3): studio-op doc creates and maintains Dossiers from the terminal. These tests
// cover the parser, the text and JSON output, and the exit codes: 2 for a refused input (no reason, unknown
// area, a state the kind lacks, a page over 2 MiB), 5 for an unknown Dossier, 6 for a stale revision or a
// taken slug. The fake follows the Dossier routes and reads the one kind map from backend/Policies.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { main } from '../src/cli.mjs';
import { EXIT } from '../src/exit-codes.mjs';
import { MAX_PAGE_BYTES, boardOf, filterDossiers, pageFormat } from '../src/doc.mjs';
import { writePrivateFile } from '../src/login.mjs';
import { fakeToken, startFakeStudio } from './fake-studio.mjs';
import { KIND_MAP, dossierRoutes } from './dossier-fake.mjs';

const seed = [
  { project: 'Demo', id: 'spend-audit', key: 'DEMO-W3', title: 'Spend audit', status: 'active', kind: 'research', state: 'in-progress',
    tags: ['token-economy'], documentation: { totalCount: 4, terminalCount: 3 } },
  { project: 'Demo', id: 'retry-budget', key: 'DEMO-W4', title: 'Retry budget', status: 'decision-pending', kind: 'decision', state: 'open',
    tags: ['gates-and-review', 'security'], openDecisionCount: 2 },
  { project: 'Demo', id: 'token-guide', key: 'DEMO-W5', title: 'Token guide', status: 'documented', tags: ['token-economy', 'performance'],
    documentation: { totalCount: 2, terminalCount: 2 } },
  { project: 'Other', id: 'elsewhere', key: 'OTH-W1', title: 'Elsewhere', status: 'draft', tags: ['token-economy'] },
];

async function fixture(t) {
  const routes = dossierRoutes(seed);
  const studio = await startFakeStudio({ dossiers: routes });
  const token = fakeToken();
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-op-doc-'));
  const tokenFile = path.join(home, 'credential');
  writePrivateFile(tokenFile, token);
  const folder = path.join(home, '.config', 'agent-studio');
  fs.mkdirSync(folder, { recursive: true, mode: 0o700 });
  fs.writeFileSync(path.join(folder, 'studio-op.json'), JSON.stringify({ url: studio.url }));
  t.after(async () => { await studio.close(); fs.rmSync(home, { recursive: true, force: true }); });
  async function run(args, { json = true } = {}) {
    let stdout = '', stderr = '';
    const code = await main([...args, ...(json ? ['--json'] : []), '--token-file', tokenFile], {
      home, env: { STUDIO_OP_URL: studio.url }, stdout: { write: value => { stdout += value; } }, stderr: { write: value => { stderr += value; } },
    });
    assert.ok(!stdout.includes(token) && !stderr.includes(token), 'no output exposes the token');
    return { code, stdout, stderr, data: json && stdout ? JSON.parse(stdout) : null };
  }
  const writes = () => studio.requests.filter(request => request.method !== 'GET');
  const file = (name, content) => { const target = path.join(home, name); fs.writeFileSync(target, content); return target; };
  return { studio, routes, run, writes, file };
}

test('doc new creates a draft and prints key, id, path and revision', async t => {
  const { run, studio } = await fixture(t);

  const result = await run(['doc', 'new', '--project', 'Demo', '--title', 'Gate retry budget', '--kind', 'decision',
    '--area', 'gates-and-review', '--tag', 'security']);

  assert.equal(result.code, EXIT.OK, result.stderr);
  assert.deepEqual([result.data.dossier.key, result.data.dossier.id, result.data.dossier.path, result.data.dossier.status],
    ['DEMO-W41', 'gate-retry-budget', 'docs/gate-retry-budget/index.md', 'draft']);
  assert.ok(result.data.dossier.revision);
  const request = studio.requests.at(-1);
  assert.deepEqual([request.method, request.path], ['POST', '/api/projects/Demo/dossiers']);
  assert.deepEqual(request.body, { title: 'Gate retry budget', kind: 'decision', area: 'gates-and-review', tags: ['security'], format: 'markdown' });

  const text = await run(['doc', 'new', '--project', 'Demo', '--title', 'Second draft'], { json: false });
  assert.equal(text.code, EXIT.OK, text.stderr);
  assert.match(text.stdout, /^Created draft DEMO-W42 second-draft \(draft, column draft\) at docs\/second-draft\/index\.md, revision rev-\d+\n$/);
});

test('doc new --body-file sends the file and takes its format from the extension', async t => {
  const { run, studio, file } = await fixture(t);
  const page = file('page.html', '<h1>Body</h1>');

  const result = await run(['doc', 'new', '--project', 'Demo', '--title', 'From file', '--body-file', page]);

  assert.equal(result.code, EXIT.OK, result.stderr);
  assert.deepEqual([studio.requests.at(-1).body.format, studio.requests.at(-1).body.body], ['html', '<h1>Body</h1>']);
});

test('doc new refuses missing input before any request', async t => {
  const { run, writes, file } = await fixture(t);

  for (const args of [['doc', 'new', '--title', 'No project'], ['doc', 'new', '--project', 'Demo'],
    ['doc', 'new', '--project', 'Demo', '--title', 'T', '--body-file', file('notes.txt', 'x')],
    ['doc', 'new', '--project', 'Demo', '--title', 'T', '--format', 'pdf'], ['doc', 'new', 'extra', '--project', 'Demo', '--title', 'T']]) {
    const result = await run(args);
    assert.equal(result.code, EXIT.USAGE, `${args.join(' ')}: ${result.stdout}`);
    assert.equal(result.data.ok, false);
  }
  assert.equal(writes().length, 0);
});

test('a refused area, a taken slug and a remote script keep their exit codes', async t => {
  const { run, file } = await fixture(t);

  const area = await run(['doc', 'new', '--project', 'Demo', '--title', 'T', '--area', 'nowhere']);
  const taken = await run(['doc', 'new', '--project', 'Demo', '--title', 'T', '--slug', 'spend-audit']);
  const remote = await run(['doc', 'publish', file('remote.html', '<script src="https://cdn.example.com/x.js"></script>'),
    '--project', 'Demo', '--new', '--title', 'Remote']);

  assert.deepEqual([area.code, area.data.error], [EXIT.USAGE, 'unknown-area']);
  assert.match(area.data.message, /Allowed: gates-and-review, token-economy/);
  assert.deepEqual([taken.code, taken.data.error], [EXIT.CONFLICT, 'slug-taken']);
  assert.deepEqual([remote.code, remote.data.error], [EXIT.USAGE, 'remote-resource']);
});

test('doc publish --new publishes a local page; --id reads the revision and replaces the page', async t => {
  const { run, studio, routes, file } = await fixture(t);
  const page = file('page.html', '<!doctype html><h1>Guide</h1>');

  const created = await run(['doc', 'publish', page, '--project', 'Demo', '--new', '--title', 'Operator guide', '--kind', 'guide',
    '--area', 'dossiers-and-documentation']);
  assert.equal(created.code, EXIT.OK, created.stderr);
  assert.deepEqual([created.data.created, created.data.dossier.kind, created.data.dossier.path],
    [true, 'guide', 'docs/operator-guide/index.html']);
  assert.equal(studio.requests.at(-1).body.body, '<!doctype html><h1>Guide</h1>');

  const markdown = file('page.md', '# Replaced\n');
  const revision = routes.dossiers.get('Demo/token-guide').revision;
  const replaced = await run(['doc', 'publish', markdown, '--project', 'Demo', '--id', 'token-guide']);
  assert.equal(replaced.code, EXIT.OK, replaced.stderr);
  const [read, put] = studio.requests.slice(-2);
  assert.deepEqual([read.method, read.path], ['GET', '/api/projects/Demo/dossiers/token-guide']);
  assert.deepEqual([put.method, put.path, put.body], ['PUT', '/api/projects/Demo/dossiers/token-guide/page',
    { content: '# Replaced\n', format: 'markdown', expectedRevision: revision }]);
});

test('doc publish refuses a page over 2 MiB, an unknown extension and a missing target before any write', async t => {
  const { run, writes, file } = await fixture(t);
  const large = file('large.md', 'x'.repeat(MAX_PAGE_BYTES + 1));

  const tooLarge = await run(['doc', 'publish', large, '--project', 'Demo', '--new', '--title', 'Large']);
  const unknown = await run(['doc', 'publish', file('page.txt', 'x'), '--project', 'Demo', '--new', '--title', 'T']);
  const neither = await run(['doc', 'publish', file('ok.md', '# ok'), '--project', 'Demo']);
  const both = await run(['doc', 'publish', file('ok2.md', '# ok'), '--project', 'Demo', '--new', '--id', 'x', '--title', 'T']);
  const fieldOnExisting = await run(['doc', 'publish', file('ok3.md', '# ok'), '--project', 'Demo', '--id', 'token-guide', '--kind', 'plan']);

  assert.deepEqual([tooLarge.code, tooLarge.data.error], [EXIT.USAGE, 'page-too-large']);
  assert.equal(unknown.code, EXIT.USAGE);
  assert.equal(neither.code, EXIT.USAGE);
  assert.equal(both.code, EXIT.USAGE);
  assert.equal(fieldOnExisting.code, EXIT.USAGE);
  assert.equal(writes().length, 0);
  assert.equal(pageFormat('x.HTM'), 'html');
});

test('doc set and doc move with a stale revision exit with the conflict code 6', async t => {
  const { run, routes } = await fixture(t);
  const before = { ...routes.dossiers.get('Demo/retry-budget') };

  const set = await run(['doc', 'set', 'retry-budget', '--project', 'Demo', '--title', 'New', '--revision', 'rev-old']);
  const move = await run(['doc', 'move', 'retry-budget', '--project', 'Demo', '--to', 'decided', '--reason', 'Agreed.', '--revision', 'rev-old']);

  assert.deepEqual([set.code, set.data.error], [EXIT.CONFLICT, 'stale-revision']);
  assert.deepEqual([move.code, move.data.error], [EXIT.CONFLICT, 'stale-revision']);
  assert.equal(set.data.status, 409);
  assert.equal(routes.dossiers.get('Demo/retry-budget').title, before.title);
});

test('doc move without a reason is refused before any request; a state the kind lacks names the allowed ones', async t => {
  const { run, writes, studio } = await fixture(t);

  const noReason = await run(['doc', 'move', 'retry-budget', '--project', 'Demo', '--to', 'decided']);
  const blank = await run(['doc', 'move', 'retry-budget', '--project', 'Demo', '--to', 'decided', '--reason', '  ']);
  assert.deepEqual([noReason.code, noReason.data.error, blank.code], [EXIT.USAGE, 'reason-required', EXIT.USAGE]);
  assert.equal(studio.requests.length, 0);

  const notInKind = await run(['doc', 'move', 'retry-budget', '--project', 'Demo', '--to', 'documented', '--reason', 'Done.']);
  assert.deepEqual([notInKind.code, notInKind.data.error], [EXIT.USAGE, 'state-not-in-kind']);
  assert.match(notInKind.data.message, /Allowed: draft, open, decided, superseded\./);
  assert.equal(writes().length, 1);
});

test('doc move and doc set use the current revision and report the new state', async t => {
  const { run, studio } = await fixture(t);

  const moved = await run(['doc', 'move', 'retry-budget', '--project', 'Demo', '--to', 'decided', '--reason', 'Agreed on 7 December.'],
    { json: false });
  assert.equal(moved.code, EXIT.OK, moved.stderr);
  assert.match(moved.stdout, /^Moved DEMO-W4 retry-budget \(decision decided, column current\)/);
  assert.equal(studio.requests.at(-1).body.reason, 'Agreed on 7 December.');

  const set = await run(['doc', 'set', 'retry-budget', '--project', 'Demo', '--area', 'token-economy', '--clear-tags']);
  assert.equal(set.code, EXIT.OK, set.stderr);
  assert.deepEqual(set.data.dossier.tags, ['token-economy']);
  assert.deepEqual(studio.requests.at(-1).body.tags, []);

  const nothing = await run(['doc', 'set', 'retry-budget', '--project', 'Demo']);
  const missing = await run(['doc', 'set', 'no-such', '--project', 'Demo', '--title', 'X']);
  assert.equal(nothing.code, EXIT.USAGE);
  assert.deepEqual([missing.code, missing.data.error], [EXIT.NOT_FOUND, 'not-found']);
});

test('doc delete removes a Draft at its current revision; a published Dossier exits with the conflict code 6', async t => {
  const { run, routes, studio } = await fixture(t);
  const created = await run(['doc', 'new', '--project', 'Demo', '--title', 'Chat draft']);
  assert.equal(created.code, EXIT.OK, created.stderr);

  const deleted = await run(['doc', 'delete', 'chat-draft', '--project', 'Demo'], { json: false });
  assert.equal(deleted.code, EXIT.OK, deleted.stderr);
  assert.match(deleted.stdout, /^Deleted draft DEMO-W\d+ chat-draft \(docs\/chat-draft\/index\.md\)\n$/);
  const request = studio.requests.at(-1);
  assert.deepEqual([request.method, request.path, request.query.expectedRevision],
    ['DELETE', '/api/projects/Demo/dossiers/chat-draft', created.data.dossier.revision]);
  assert.equal(routes.dossiers.has('Demo/chat-draft'), false);

  const published = await run(['doc', 'delete', 'token-guide', '--project', 'Demo']);
  assert.deepEqual([published.code, published.data.error], [EXIT.CONFLICT, 'not-draft']);
  assert.equal(routes.dossiers.has('Demo/token-guide'), true);
});

test('doc list filters by project, kind, area, tag and status', async t => {
  const { run } = await fixture(t);
  const keys = async args => (await run(['doc', 'list', ...args])).data.dossiers.map(row => row.key);

  assert.deepEqual(await keys([]), ['DEMO-W3', 'DEMO-W4', 'DEMO-W5', 'OTH-W1']);
  assert.deepEqual(await keys(['--project', 'Demo', '--area', 'token-economy']), ['DEMO-W3', 'DEMO-W5']);
  assert.deepEqual(await keys(['--project', 'Demo', '--kind', 'decision']), ['DEMO-W4']);
  assert.deepEqual(await keys(['--area', 'token-economy', '--tag', 'performance']), ['DEMO-W5']);
  assert.deepEqual(await keys(['--status', 'in-progress']), ['DEMO-W3']);
  assert.deepEqual(await keys(['--status', 'current']), ['DEMO-W5']);

  const text = await run(['doc', 'list', '--project', 'Demo', '--kind', 'research'], { json: false });
  assert.equal(text.stdout, 'DEMO-W3    Research/in-progress     Spend audit  [token-economy]\n');
  const none = await run(['doc', 'list', '--kind', 'story'], { json: false });
  assert.equal(none.stdout, 'No Dossiers match.\n');
});

test('doc list --kind goal shows the goal documents with the label from the server', async t => {
  const { run, routes } = await fixture(t);
  assert.equal((await run(['doc', 'list', '--kind', 'goal'], { json: false })).stdout, 'No Dossiers match.\n');
  routes.dossiers.set('Demo/move-page', { ...routes.dossiers.get('Demo/spend-audit'), id: 'move-page', key: 'DEMO-W6', title: 'The move',
    kind: 'goal', state: 'active', status: 'decided', tags: [] });

  const listed = await run(['doc', 'list', '--kind', 'goal']);
  assert.deepEqual(listed.data.dossiers.map(row => [row.key, row.kind, row.kindLabel, row.state, row.column]),
    [['DEMO-W6', 'goal', 'Goal', 'active', 'in-delivery']]);
  const text = await run(['doc', 'list', '--kind', 'goal'], { json: false });
  assert.equal(text.stdout, 'DEMO-W6    Goal/active              The move\n');
});

test('doc board groups by the map columns with counts, cards done and open decisions', async t => {
  const { run } = await fixture(t);

  const board = await run(['doc', 'board', '--project', 'Demo']);
  assert.equal(board.code, EXIT.OK, board.stderr);
  assert.deepEqual(board.data.columns.map(column => [column.id, column.count, column.cardsDone, column.cardsTotal, column.openDecisions]), [
    ['draft', 0, 0, 0, 0], ['proposed', 1, 0, 0, 2], ['in-delivery', 1, 3, 4, 0], ['current', 1, 2, 2, 0], ['archived', 0, 0, 0, 0]]);

  const area = await run(['doc', 'board', '--project', 'Demo', '--area', 'token-economy'], { json: false });
  assert.equal(area.stdout, [
    'Draft (0): cards 0/0 done, 0 open decisions', '  -',
    'Proposed (0): cards 0/0 done, 0 open decisions', '  -',
    'In delivery (1): cards 3/4 done, 0 open decisions', '  DEMO-W3    Research  Spend audit  cards 3/4',
    'Current (1): cards 2/2 done, 0 open decisions', '  DEMO-W5    -         Token guide  cards 2/2',
    'Archived (0): cards 0/0 done, 0 open decisions', '  -', ''].join('\n'));
});

test('doc show prints the revision and history; an unknown Dossier exits 5', async t => {
  const { run } = await fixture(t);

  const shown = await run(['doc', 'show', 'spend-audit', '--project', 'Demo']);
  assert.equal(shown.code, EXIT.OK, shown.stderr);
  assert.deepEqual([shown.data.dossier.key, shown.data.dossier.state, shown.data.dossier.column, shown.data.dossier.cardsDone],
    ['DEMO-W3', 'in-progress', 'in-delivery', 3]);
  assert.match(shown.data.dossier.revision, /^rev-/);
  const page = await run(['doc', 'show', 'spend-audit', '--project', 'Demo', '--page'], { json: false });
  assert.equal(page.stdout, '<h1>x</h1>\n');
  const missing = await run(['doc', 'show', 'nothing', '--project', 'Demo']);
  assert.equal(missing.code, EXIT.NOT_FOUND);
});

test('the board helpers keep map order and put invalid descriptors last', () => {
  const rows = [
    { key: 'A', column: 'current', tags: [], cardsDone: 1, cardsTotal: 2, openDecisions: 0, status: 'documented' },
    { key: 'B', column: null, tags: [], cardsDone: 0, cardsTotal: 0, openDecisions: 0, status: 'invalid' },
  ];
  const groups = boardOf(rows, KIND_MAP.columns);
  assert.deepEqual(groups.map(group => group.id), ['draft', 'proposed', 'in-delivery', 'current', 'archived', 'needs-attention']);
  assert.deepEqual(filterDossiers(rows, { status: 'CURRENT' }).map(row => row.key), ['A']);
});
