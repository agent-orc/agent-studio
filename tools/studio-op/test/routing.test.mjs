// AGT-4746: route, prompt append, routing set-step and undo, routing prefer against a fake that answers
// with the shapes of the Studio routes (PUT /api/tasks/{key}/route, POST .../prompt/append,
// /api/projects/{p}/step-routes, /api/model-selection/policy/provider-preference).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { routeOf, routingStudio as fixture } from './routing-studio.mjs';

test('route pins several cards hard, refuses the running one by name and records each change', async t => {
  const f = await fixture(t);
  const output = await f.run(['route', 'claude', 'claude-opus-5-5', 'high', 'DEMO-1', 'DEMO-2', 'DEMO-3'], { json: false });
  assert.equal(output.code, 6, 'a refused running card decides the exit code');
  assert.match(output.stdout, /DEMO-1: codex\/gpt-6-sol\/high \(preference\) -> claude\/claude-opus-5-5\/high \(hard\)/);
  assert.match(output.stdout, /DEMO-2: card-running: The card is running/);
  assert.match(output.stdout, /Routed 2 of 3 cards; 1 not routed\./);
  assert.deepEqual(routeOf(f.cards.get('DEMO-1')), { cliType: 'claude', model: 'claude-opus-5-5', thinkingLevel: 'high', pinMode: 'hard' });
  assert.equal(f.cards.get('DEMO-2').cliType, 'codex', 'the running card keeps its route');
  assert.equal(f.cards.get('DEMO-3').pinMode, 'hard');
  const puts = f.requests.filter(item => item.method === 'PUT' && item.route.endsWith('/route'));
  assert.deepEqual(puts.map(item => item.route), ['/api/tasks/DEMO-1/route', '/api/tasks/DEMO-2/route', '/api/tasks/DEMO-3/route']);
  for (const put of puts) {
    assert.deepEqual(put.body, { cliType: 'claude', model: 'claude-opus-5-5', thinkingLevel: 'high', pinMode: 'hard' });
    assert.equal(put.query, '?project=Demo');
    assert.equal(put.ifMatch, '"7"', 'the write carries the attention revision');
  }
  assert.equal(f.log.length, 1);
  assert.equal(f.log[0].kind, 'did');
  assert.deepEqual(f.log[0].cardKeys, ['DEMO-1', 'DEMO-3'], 'only the routed cards are logged');
  assert.match(f.log[0].text, /DEMO-1 codex\/gpt-6-sol\/high \(preference\) -> claude\/claude-opus-5-5\/high \(hard\)/);
});

test('route --dry-run changes nothing and names the running card; a bad CLI writes nothing', async t => {
  const f = await fixture(t);
  const preview = await f.run(['route', 'claude', 'claude-opus-5-5', 'high', 'DEMO-1', 'DEMO-2', '--dry-run']);
  assert.equal(preview.code, 0, preview.stderr);
  assert.deepEqual(preview.data.results.map(item => [item.key, item.wouldRoute]), [['DEMO-1', true], ['DEMO-2', false]]);
  assert.deepEqual(f.writes(), []);
  assert.equal(f.log.length, 0);
  const wrong = await f.run(['route', 'gpt', 'm', 'high', 'DEMO-1']);
  assert.equal(wrong.code, 2);
  assert.equal(f.requests.filter(item => item.route.startsWith('/api/tasks/')).length, 2, 'only the dry-run reads');
  assert.equal((await f.run(['route', 'claude', 'm', 'high', 'DEMO-1', '--pin-mode', 'soft'])).code, 2);
  assert.equal((await f.run(['route', 'claude', 'm', 'high', 'MISSING'])).code, 5);
});

test('prompt append adds the section once, skips a card that has it and refuses a running card', async t => {
  const f = await fixture(t);
  const section = f.file('addendum.md', '\n## Addendum: verify on Windows\n\nRun the tools contract on Windows 11.\n');
  const first = await f.run(['prompt', 'append', 'DEMO-1', 'DEMO-3', '--file', section]);
  assert.equal(first.code, 0, first.stderr);
  assert.deepEqual(first.data.results.map(item => [item.key, item.appended]), [['DEMO-1', true], ['DEMO-3', true]]);
  const once = f.cards.get('DEMO-1').prompt;
  assert.equal(once, '# Task\n\nFix the parser.\n\n## Addendum: verify on Windows\n\nRun the tools contract on Windows 11.\n');
  const again = await f.run(['prompt', 'append', 'DEMO-1', '--file', section], { json: false });
  assert.equal(again.code, 0, 'a repeated append is not a failure');
  assert.match(again.stdout, /DEMO-1: skipped, the prompt already holds "## Addendum: verify on Windows"/);
  assert.equal(f.cards.get('DEMO-1').prompt, once, 'the prompt holds the section once');
  const running = await f.run(['prompt', 'append', 'DEMO-2', '--file', section], { json: false });
  assert.equal(running.code, 6);
  assert.match(running.stdout, /DEMO-2: card-running/);
  assert.equal(f.cards.get('DEMO-2').prompt, '# Task\n');
  const appends = f.requests.filter(item => item.route.endsWith('/prompt/append'));
  assert.ok(appends.every(item => item.body.section.includes('## Addendum: verify on Windows') && item.ifMatch === '"7"'));
  const empty = f.file('empty.md', '\n  \n');
  const before = f.requests.length;
  assert.equal((await f.run(['prompt', 'append', 'DEMO-1', '--file', empty])).code, 2);
  assert.equal(f.requests.length, before, 'an empty section sends nothing');
  assert.equal((await f.run(['prompt', 'append', 'DEMO-1'])).code, 2, '--file is required');
});

test('routing set-step applies a pattern per category, logs the undo id, and undo restores newest first', async t => {
  const f = await fixture(t);
  const preview = await f.run(['routing', 'set-step', '--project', 'Demo', '--category', 'bug', '--category', 'feature',
    '--match', '^aspect-code-quality', '--cli', 'claude', '--model', 'claude-opus-5-5', '--thinking', 'high', '--dry-run']);
  assert.equal(preview.code, 0, preview.stderr);
  assert.equal(f.ledger.length, 0, 'a dry run writes no change');
  assert.equal(f.log.length, 0);
  const first = await f.run(['routing', 'set-step', '--project', 'Demo', '--category', 'bug,feature',
    '--match', '^aspect-code-quality', '--cli', 'claude', '--model', 'claude-opus-5-5', '--thinking', 'high', '--reason', 'Codex quota saved for coding']);
  assert.equal(first.code, 0, first.stderr);
  const sent = f.requests.filter(item => item.method === 'POST' && item.route === '/api/projects/Demo/step-routes').at(-1);
  assert.deepEqual(sent.body, { pipelineTypes: ['bug', 'feature'], steps: null, pattern: '^aspect-code-quality', cliType: 'claude',
    model: 'claude-opus-5-5', thinkingLevel: 'high', pinMode: 'preference', dryRun: false, reason: 'Codex quota saved for coding' });
  assert.deepEqual(first.data.steps.map(step => `${step.pipelineType}:${step.stepId}`),
    ['bug:aspect-code-quality', 'bug:aspect-code-quality-verify', 'feature:aspect-code-quality', 'feature:aspect-code-quality-verify']);
  const firstId = first.data.id;
  assert.equal(f.log.length, 1);
  assert.match(f.log[0].text, new RegExp(`routing undo ${firstId} --project Demo`));
  assert.match(f.log[0].text, /Reason: Codex quota saved for coding/);

  const second = await f.run(['routing', 'set-step', '--project', 'Demo', '--category', 'bug', '--step', 'aspect-code-quality',
    '--cli', 'codex', '--model', 'gpt-6-sol', '--thinking', 'medium']);
  assert.equal(second.code, 0, second.stderr);
  const blocked = await f.run(['routing', 'undo', firstId, '--project', 'Demo'], { json: false });
  assert.equal(blocked.code, 6, 'a later write on the same step refuses the older undo');
  assert.match(blocked.stderr, /target-changed/);
  assert.equal(f.steps.get('bug:aspect-code-quality').model, 'gpt-6-sol', 'a refused undo changes nothing');

  assert.equal((await f.run(['routing', 'undo', second.data.id, '--project', 'Demo'])).code, 0);
  assert.equal(f.steps.get('bug:aspect-code-quality').model, 'claude-opus-5-5', 'undo restores the previous value');
  const undone = await f.run(['routing', 'undo', firstId, '--project', 'Demo']);
  assert.equal(undone.code, 0, undone.stderr);
  assert.equal(f.steps.size, 0, 'undoing the older change restores the defaults');
  const replay = await f.run(['routing', 'undo', firstId, '--project', 'Demo']);
  assert.equal(replay.code, 0);
  assert.equal(replay.data.replay, true);
  assert.equal(f.log.filter(entry => /^Undid step route change/.test(entry.text)).length, 2, 'a replay logs nothing');

  const changes = await f.run(['routing', 'changes', '--project', 'Demo'], { json: false });
  assert.equal(changes.code, 0);
  assert.match(changes.stdout, new RegExp(`^${firstId} .* undone`, 'm'));
  assert.equal((await f.run(['routing', 'undo', 'sr-999999999999', '--project', 'Demo'])).code, 5);
});

test('routing set-step refuses an incomplete scope before any request and passes Studio refusals through', async t => {
  const f = await fixture(t);
  const base = ['routing', 'set-step', '--project', 'Demo', '--cli', 'claude', '--model', 'm', '--thinking', 'high'];
  assert.equal((await f.run(base)).code, 2, 'steps are required');
  assert.equal((await f.run([...base, '--step', 'a', '--match', 'b'])).code, 2, 'not both');
  assert.equal((await f.run([...base.slice(0, 4), '--model', 'm', '--thinking', 'high', '--step', 'a'])).code, 2, '--cli is required');
  assert.equal((await f.run([...base, '--step', 'aspect-code-quality', '--host', 'review-runner'])).code, 2, 'set-step has no canary host');
  assert.equal(f.requests.length, 0);
  const unknown = await f.run([...base, '--step', 'aspect-nope']);
  assert.equal(unknown.code, 2);
  assert.equal(unknown.data.error, 'unknown-step');
  assert.equal((await f.run([...base, '--match', 'nothing-matches'])).code, 2);
  assert.equal(f.ledger.length, 0);
});

test('routing prefer sets the provider preference with a keep list, shows it, and --off ends it', async t => {
  const f = await fixture(t);
  const keep = f.file('codex-keep.txt', '# cards that stay on Codex\nDEMO-1\nDEMO-3, DEMO-4\n');
  const set = await f.run(['routing', 'prefer', 'claude', '--until', '2099-12-08T12:00Z', '--until', '80%', '--keep-file', keep,
    '--keep', 'DEMO-5', '--project', 'Demo']);
  assert.equal(set.code, 0, set.stderr);
  const put = f.requests.find(item => item.method === 'PUT');
  assert.deepEqual(put.body, { provider: 'claude', until: '2099-12-08T12:00:00.000Z', untilUsedPercent: 80,
    keep: ['DEMO-5', 'DEMO-1', 'DEMO-3', 'DEMO-4'] });
  assert.equal(f.log.length, 1, 'logged in the named project');
  assert.equal(f.log[0].project, 'Demo');
  assert.match(f.log[0].text, /Prefer claude for new and waiting cards until 2099-12-08T12:00:00.000Z or 80% claude quota; keep DEMO-5, DEMO-1, DEMO-3, DEMO-4\./);

  const shown = await f.run(['routing', 'prefer'], { json: false });
  assert.equal(shown.code, 0);
  assert.match(shown.stdout, /Prefer claude for new and waiting cards until 2099-12-08T12:00:00.000Z or until claude quota reaches 80%: active\./);

  const off = await f.run(['routing', 'prefer', '--off']);
  assert.equal(off.code, 0, off.stderr);
  assert.equal(f.state.preference, null);
  assert.deepEqual(f.log.slice(1).map(entry => entry.project), ['Demo', 'Other'], 'without --project the end is logged in every readable project');
  const again = await f.run(['routing', 'prefer', '--off'], { json: false });
  assert.match(again.stdout, /No provider preference was set\./);
  assert.equal(f.log.length, 3, 'ending nothing logs nothing');
});

test('routing prefer refuses an ambiguous or missing end before any request', async t => {
  const f = await fixture(t);
  assert.equal((await f.run(['routing', 'prefer', 'claude'])).code, 2, 'an end is required');
  assert.equal((await f.run(['routing', 'prefer', 'claude', '--until', '2026-12-08T12:00'])).code, 2, 'a time needs its zone');
  assert.equal((await f.run(['routing', 'prefer', 'claude', '--until', '0%'])).code, 2);
  assert.equal((await f.run(['routing', 'prefer', 'gemini', '--until', '80%'])).code, 2);
  assert.equal((await f.run(['routing', 'prefer', 'claude', '--off'])).code, 2);
  assert.equal(f.requests.length, 0);
  const past = await f.run(['routing', 'prefer', 'claude', '--until', '2020-01-01T00:00Z']);
  assert.equal(past.code, 2, 'Studio refuses a past time with 400');
  assert.equal(past.data.error, 'invalid-provider-preference');
});
