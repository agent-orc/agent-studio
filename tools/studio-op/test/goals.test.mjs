// AGT-4768: goal list, show, new, set, move, continue and doc set against the fake Studio.
// Every goal write sends the revision it read; Owner-only fields go to the governance route.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { main } from '../src/cli.mjs';
import { writePrivateFile } from '../src/login.mjs';
import { fakeToken, startFakeStudio } from './fake-studio.mjs';

async function fixture(t, goalScenario = null) {
  const studio = await startFakeStudio({ goalScenario });
  const token = fakeToken();
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-op-goals-'));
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
    // With --json, stdout is exactly one JSON document.
    return { code, stdout, stderr, data: json ? JSON.parse(stdout) : null };
  }
  const calls = () => studio.requests.map(request => `${request.method} ${request.path}`);
  return { studio, run, calls };
}

test('goal list prints Guardrails by rank, then Outcomes, and filters by type', async t => {
  const { run } = await fixture(t, { invalid: [{ path: 'docs/goals/broken.json', error: 'not valid JSON' }] });
  const all = await run(['goal', 'list', '--project', 'Demo App']);
  assert.equal(all.code, 0, all.stderr);
  assert.equal(all.data.command, 'goal list');
  assert.equal(all.data.project, 'Demo App');
  assert.deepEqual(all.data.goals.map(goal => goal.key), ['DEMO-G1', 'DEMO-G2', 'DEMO-G3']);
  assert.equal(all.data.count, 3);
  assert.deepEqual(all.data.invalid, [{ path: 'docs/goals/broken.json', error: 'not valid JSON' }]);

  const text = (await run(['goal', 'list', '--project', 'Demo App'], { json: false })).stdout;
  assert.match(text, /^DEMO-G1 guardrail healthy rank=1 hard-limit owner=security-officer The software is secure$/m);
  assert.match(text, /^DEMO-G3 outcome active health=on-track owner=reliability-engineer Cards start within a minute$/m);
  assert.match(text, /^invalid docs\/goals\/broken.json: not valid JSON$/m);

  const outcomes = await run(['goal', 'list', '--project', 'Demo App', '--type', 'outcome']);
  assert.deepEqual(outcomes.data.goals.map(goal => goal.key), ['DEMO-G2', 'DEMO-G3']);
  assert.equal(outcomes.data.count, 2);
});

test('goal show reads the project from the key and prints history and documents', async t => {
  const { run, studio } = await fixture(t);
  const shown = await run(['goal', 'show', 'DEMO-G1']);
  assert.equal(shown.code, 0, shown.stderr);
  assert.equal(shown.data.goal.key, 'DEMO-G1');
  assert.equal(studio.requests.at(-1).path, '/api/projects/DEMO/goals/DEMO-G1', 'the short code before -G names the project');
  const text = (await run(['goal', 'show', 'DEMO-G1', '--project', 'Demo App'], { json: false })).stdout;
  assert.equal(studio.requests.at(-1).path, '/api/projects/Demo%20App/goals/DEMO-G1');
  assert.match(text, /^DEMO-G1 guardrail healthy: The software is secure$/m);
  assert.match(text, /^rank: 1 \(hard limit\)$/m);
  assert.match(text, /^threshold: 0 findings \(proposed\)$/m);
  assert.match(text, /^ {2}2026-12-07T10:05:00Z Operator defined -> healthy: Check is green$/m);
  assert.match(text, /^ {2}DEMO-W3 Goal Dossier \(accepted\) docs\/goal-dossier\/index.html$/m);

  const missing = await run(['goal', 'show', 'DEMO-G404']);
  assert.equal(missing.code, 5);
  assert.equal(missing.data.error, 'not-found', 'the errorCode of the answer is the error code');
});

test('goal new creates an Outcome and a Guardrail and refuses flags of the other type', async t => {
  const { run, studio } = await fixture(t);
  const outcome = await run(['goal', 'new', '--project', 'Demo App', '--type', 'outcome', '--title', 'Docs are current',
    '--owner', 'documentation-editor', '--contributor', 'product-manager', '--measure', 'drift age', '--target-date', '2027-01-31']);
  assert.equal(outcome.code, 0, outcome.stderr);
  assert.equal(outcome.data.goal.state, 'proposed');
  assert.deepEqual(studio.requests.at(-1).body, { type: 'outcome', title: 'Docs are current', owner: 'documentation-editor',
    contributors: ['product-manager'], measure: 'drift age', targetDate: '2027-01-31', actor: 'Operator' });

  const guardrail = await run(['goal', 'new', '--project', 'Demo App', '--type', 'guardrail', '--title', 'Work flows',
    '--owner', 'reliability-engineer', '--check', 'standstill', '--frequency', 'hourly', '--threshold', 'under 2 hours',
    '--consequence', 'Page the operator', '--rank', '3', '--reason', 'Seed G3'], { json: false });
  assert.equal(guardrail.code, 0, guardrail.stderr);
  assert.match(guardrail.stdout, /^Created DEMO-G5 \(guardrail, defined\): Work flows$/m);
  assert.deepEqual(studio.requests.at(-1).body, { type: 'guardrail', title: 'Work flows', owner: 'reliability-engineer',
    checkWhat: 'standstill', checkFrequency: 'hourly', threshold: 'under 2 hours', consequence: 'Page the operator', rank: 3,
    actor: 'Operator', reason: 'Seed G3' });

  const before = studio.requests.length;
  for (const args of [
    ['--type', 'outcome', '--title', 'T', '--owner', 'p', '--rank', '2'],
    ['--type', 'guardrail', '--title', 'T', '--owner', 'p', '--measure', 'm'],
    ['--type', 'guardrail', '--title', 'T', '--owner', 'p', '--check', 'c'],
    ['--type', 'banana', '--title', 'T', '--owner', 'p'],
    ['--type', 'outcome', '--owner', 'p'],
    ['--type', 'outcome', '--title', 'T', '--owner', 'p', '--target-date', '31.01.2027'],
  ]) {
    const refused = await run(['goal', 'new', '--project', 'Demo App', ...args]);
    assert.equal(refused.code, 2, `${args.join(' ')}: ${refused.stdout}`);
    assert.equal(refused.data.ok, false);
  }
  assert.equal(studio.requests.length, before, 'a usage error sends no request');
});

test('goal set sends the read revision and splits Owner-only fields into the governance route', async t => {
  const { run, studio, calls } = await fixture(t);
  const fields = await run(['goal', 'set', 'DEMO-G1', '--title', 'The software stays secure', '--contributor', 'design-lead']);
  assert.equal(fields.code, 0, fields.stderr);
  const put = studio.requests.at(-1);
  assert.equal(put.path, '/api/projects/DEMO/goals/DEMO-G1');
  assert.deepEqual(put.body, { expectedRevision: 'rev-1', title: 'The software stays secure', contributors: ['design-lead'] });
  assert.deepEqual(fields.data.changed, ['title', 'contributors']);

  const start = studio.requests.length;
  const both = await run(['goal', 'set', 'DEMO-G1', '--threshold', 'no finding', '--rank', '2', '--no-hard-limit', '--reason', 'Owner reorders']);
  assert.equal(both.code, 0, both.stderr);
  assert.deepEqual(calls().slice(start), ['GET /api/projects/DEMO/goals/DEMO-G1', 'PUT /api/projects/DEMO/goals/DEMO-G1',
    'PUT /api/projects/DEMO/goals/DEMO-G1/governance']);
  assert.deepEqual(studio.requests.at(-2).body, { expectedRevision: 'rev-2', threshold: 'no finding' });
  assert.deepEqual(studio.requests.at(-1).body, { rank: 2, hardLimit: false, reason: 'Owner reorders', actor: 'Operator',
    expectedRevision: 'rev-3' }, 'governance carries the revision of the field write');
  assert.equal(both.data.goal.rank, 2);
  assert.equal(both.data.goal.hardLimit, false);
  assert.deepEqual(both.data.goal.history.filter(entry => entry.field).map(entry => entry.field), ['rank', 'hardLimit']);

  const before = studio.requests.length;
  for (const args of [['DEMO-G1'], ['DEMO-G1', '--rank', '2'], ['DEMO-G1', '--title', 'T', '--reason', 'why'],
    ['DEMO-G1', '--hard-limit', '--no-hard-limit', '--reason', 'why'], ['DEMO-G1', '--contributor', 'a', '--clear-contributors'],
    ['DEMO-G3', '--health', 'at-risk'], ['DEMO-G1', '--rank', 'first', '--reason', 'why']]) {
    const refused = await run(['goal', 'set', ...args]);
    assert.equal(refused.code, 2, `${args.join(' ')}: ${refused.stdout}`);
  }
  assert.equal(studio.requests.length, before, 'a usage error sends no request');
});

test('goal set names the Owner-only refusal when governance answers 403 and keeps the saved fields', async t => {
  const { run } = await fixture(t, { governanceForbidden: true });
  const refused = await run(['goal', 'set', 'DEMO-G1', '--consequence', 'Stop all feature work', '--confirm-threshold', '--reason', 'Confirmed by phone']);
  assert.equal(refused.code, 4, refused.stdout);
  assert.equal(refused.data.error, 'owner-only');
  assert.match(refused.data.message, /Only the Owner changes rank, hard limit and threshold confirmation/);
  assert.match(refused.data.message, /The other fields were saved \(revision rev-2\)/);
  const text = await run(['goal', 'set', 'DEMO-G1', '--rank', '4', '--reason', 'Reorder'], { json: false });
  assert.equal(text.code, 4);
  assert.match(text.stderr, /owner-only: Only the Owner/);
});

test('goal set maps a stale revision to exit 6', async t => {
  const { run, studio } = await fixture(t);
  // Another writer lands between the read and the write.
  const goal = studio.goals.goals.find(item => item.key === 'DEMO-G3');
  const original = studio.requests.push.bind(studio.requests);
  studio.requests.push = entry => { if (entry.method === 'PUT') goal.revision += 1; return original(entry); };
  const stale = await run(['goal', 'set', 'DEMO-G3', '--measure', 'p99 claim wait']);
  assert.equal(stale.code, 6, stale.stdout);
  assert.equal(stale.data.error, 'stale-revision');
});

test('goal move needs a one-line reason and sends the revision', async t => {
  const { run, studio } = await fixture(t);
  const before = studio.requests.length;
  for (const args of [['DEMO-G1', '--to', 'at-risk'], ['DEMO-G1', '--to', 'at-risk', '--reason', ''],
    ['DEMO-G1', '--to', 'at-risk', '--reason', 'two\nlines'], ['DEMO-G1', '--to', 'at-risk', '--reason', 'x'.repeat(501)],
    ['DEMO-G1', '--to', 'sideways', '--reason', 'why'], ['DEMO-G1', '--reason', 'why'], ['--to', 'at-risk', '--reason', 'why']]) {
    const refused = await run(['goal', 'move', ...args]);
    assert.equal(refused.code, 2, `${args.join(' ')}: ${refused.stdout}`);
  }
  assert.equal(studio.requests.length, before, 'a usage error sends no request');

  const moved = await run(['goal', 'move', 'DEMO-G1', '--to', 'at-risk', '--reason', 'Two High findings are 6 days old'], { json: false });
  assert.equal(moved.code, 0, moved.stderr);
  assert.equal(moved.stdout.trim(), 'Moved DEMO-G1 from healthy to at-risk: Two High findings are 6 days old');
  assert.deepEqual(studio.requests.at(-1).body, { to: 'at-risk', reason: 'Two High findings are 6 days old', actor: 'Operator',
    expectedRevision: 'rev-1' });

  const wrong = await run(['goal', 'move', 'DEMO-G1', '--to', 'closed', '--reason', 'Not a Guardrail state', '--actor', 'chief-of-staff']);
  assert.equal(wrong.code, 6);
  assert.equal(wrong.data.error, 'invalid-transition');
  assert.equal(studio.requests.at(-1).body.actor, 'chief-of-staff');
});

test('goal continue turns an achieved Outcome into a Guardrail and prints both keys', async t => {
  const { run, studio } = await fixture(t);
  const args = ['goal', 'continue', 'DEMO-G2', '--check', 'restore test age', '--frequency', 'weekly', '--threshold', 'under 30 days',
    '--consequence', 'Plan a restore drill', '--rank', '2', '--hard-limit', '--review-date', '2027-06-30', '--reason', 'Keep restores fast'];
  const missing = await run(args.filter(arg => arg !== '--reason' && arg !== 'Keep restores fast'));
  assert.equal(missing.code, 2, 'the reason is required');
  const result = await run(args);
  assert.equal(result.code, 0, result.stderr);
  assert.equal(result.data.outcome.key, 'DEMO-G2');
  assert.equal(result.data.outcome.state, 'achieved');
  assert.equal(result.data.outcome.heldAs, 'DEMO-G4');
  assert.equal(result.data.guardrail.key, 'DEMO-G4');
  assert.equal(result.data.guardrail.continuesOutcome, 'DEMO-G2');
  assert.deepEqual(studio.requests.at(-1).body, { checkWhat: 'restore test age', checkFrequency: 'weekly', threshold: 'under 30 days',
    consequence: 'Plan a restore drill', rank: 2, hardLimit: true, reviewDate: '2027-06-30', reason: 'Keep restores fast',
    actor: 'Operator', expectedRevision: 'rev-1' });
  assert.equal(studio.requests.at(-1).path, '/api/projects/DEMO/goals/DEMO-G2/continue-as-guardrail');

  const again = await run(args, { json: false });
  assert.equal(again.code, 6);
  assert.match(again.stderr, /invalid-transition/);
});

test('doc set resolves a Dossier key, replaces its goals and clears them', async t => {
  const { run, studio, calls } = await fixture(t);
  const start = studio.requests.length;
  const set = await run(['doc', 'set', 'DEMO-W3', '--project', 'Demo App', '--goal', 'DEMO-G1', '--goal', 'demo-g3']);
  assert.equal(set.code, 0, set.stderr);
  assert.deepEqual(calls().slice(start), ['GET /api/projects/Demo%20App/workbenches', 'PUT /api/projects/Demo%20App/workbenches/goal-dossier/goals']);
  assert.deepEqual(studio.requests.at(-1).body, { goals: ['DEMO-G1', 'DEMO-G3'] });
  assert.deepEqual(set.data.goals, ['DEMO-G1', 'DEMO-G3']);
  assert.equal(set.data.dossier, 'goal-dossier');
  assert.equal(set.data.key, 'DEMO-W3');

  const byId = await run(['doc', 'set', 'goal-dossier', '--project', 'Demo App', '--clear-goals'], { json: false });
  assert.equal(byId.code, 0, byId.stderr);
  assert.equal(byId.stdout.trim(), 'Dossier goal-dossier serves no goal.');
  assert.deepEqual(studio.requests.at(-1).body, { goals: [] });
  assert.equal(studio.requests.at(-1).path, '/api/projects/Demo%20App/workbenches/goal-dossier/goals', 'an id needs no catalogue read');

  const unknown = await run(['doc', 'set', 'DEMO-W99', '--goal', 'DEMO-G1']);
  assert.equal(unknown.code, 5);
  assert.equal(unknown.data.error, 'dossier-not-found');
  assert.equal(studio.requests.at(-1).path, '/api/projects/DEMO/workbenches', 'the key names the project');

  const before = studio.requests.length;
  for (const args of [['DEMO-W3', '--project', 'Demo App'], ['DEMO-W3', '--project', 'Demo App', '--goal', 'DEMO-G1', '--clear-goals'],
    ['DEMO-W3', '--project', 'Demo App', '--goal', 'G1'], ['goal-dossier', '--goal', 'DEMO-G1'], ['--project', 'Demo App', '--clear-goals'],
    ['DEMO-W3', '--project', 'Demo App', '--goal', 'DEMO-G1', '--title', 'Mixed']]) {
    const refused = await run(['doc', 'set', ...args]);
    assert.equal(refused.code, 2, `${args.join(' ')}: ${refused.stdout}`);
  }
  assert.equal(studio.requests.length, before, 'a usage error sends no request');
});

test('milestone commands forward route, body and current revision', async t => {
  const { run, studio } = await fixture(t);
  const cases = [
    [['add', 'DEMO-G3', '--title', 'Review', '--due', '2027-01-01', '--criterion', 'Proof'], 'POST', '', { title: 'Review', due: '2027-01-01', criteria: ['Proof'] }],
    [['edit', 'DEMO-G3', 'M1', '--criterion', 'C1=New proof'], 'PUT', '/M1', { criteria: { C1: 'New proof' } }],
    [['check', 'DEMO-G3', 'M1', 'C1', '--done', 'false', '--evidence-ref', 'review:1'], 'POST', '/M1/criteria/C1', { done: false, evidenceRef: 'review:1' }],
    [['move', 'DEMO-G3', 'M1', '--to-due', '2027-01-02', '--reason', 'Time'], 'POST', '/M1/move', { toDue: '2027-01-02', reason: 'Time' }],
    [['reach', 'DEMO-G3', 'M1'], 'POST', '/M1/reach', {}],
    [['miss', 'DEMO-G3', 'M2', '--reason', 'Late'], 'POST', '/M2/miss', { reason: 'Late' }],
  ];
  for (const [index, [args, method, suffix, body]] of cases.entries()) {
    const result = await run(['goal', 'milestone', ...args]);
    assert.equal(result.code, 0, result.stderr);
    const request = studio.requests.at(-1);
    assert.equal(request.method, method);
    assert.equal(request.path, '/api/projects/DEMO/goals/DEMO-G3/milestones' + suffix);
    assert.deepEqual(request.body, { ...body, expectedRevision: `rev-${index + 1}` });
  }
});

test('goal journal add posts an operator entry; Studio sets time and author', async t => {
  const { run, studio } = await fixture(t);
  const added = await run(['goal', 'journal', 'add', 'DEMO-G3', '--text', ' Paused the deploy cards. ', '--ref', 'DEMO-12', '--ref', 'M1']);
  assert.equal(added.code, 0, added.stderr);
  const request = studio.requests.at(-1);
  assert.equal(`${request.method} ${request.path}`, 'POST /api/projects/DEMO/goals/DEMO-G3/journal');
  assert.deepEqual(request.body, { kind: 'operator', text: 'Paused the deploy cards.', refs: ['DEMO-12', 'M1'] });
  assert.equal(added.data.command, 'goal journal add');
  assert.equal(added.data.entry.id, 'entry:000000000001');
  assert.equal(added.data.activityLogged, true);

  const text = (await run(['goal', 'journal', 'add', 'DEMO-G3', '--text', 'Second note.'], { json: false })).stdout;
  assert.match(text, /^Added entry:000000000002 to the journal of DEMO-G3 at 2026-12-08T09:00:00Z\.$/m);

  const before = studio.requests.length;
  for (const args of [['DEMO-G3'], ['DEMO-G3', '--text', ' '], ['DEMO-G3', '--text', 'x'.repeat(4001)],
    ['DEMO-G3', '--text', 'Note', ...Array.from({ length: 21 }, (_, index) => ['--ref', `DEMO-${index + 1}`]).flat()]]) {
    const refused = await run(['goal', 'journal', 'add', ...args]);
    assert.equal(refused.code, 2, `${args.join(' ')}: ${refused.stderr}`);
  }
  assert.equal(studio.requests.length, before, 'a usage error sends no request');
});
