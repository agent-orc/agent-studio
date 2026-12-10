import { test } from 'node:test';
import assert from 'node:assert/strict';
import { install, installed, instance, notes, personaStudio, primary, root } from './personas-studio.mjs';

test('persona list prints one row per Agent Studio instance and filters by Agent role', async t => {
  const { run, runBinary, requests } = await personaStudio(t);
  const out = await runBinary(['list', '--project', 'Agent Studio']);
  assert.deepEqual(out.stdout.trimEnd().split('\n'), [
    'Handle\tName\tAgent role\tRevision\tPlace\tState\tGoals owned\tNotes count\tOpen decisions\tBudget used',
    '@quality-agt\tQuality · AGT\tquality-lead\tv3\tproject/PROJ-002\tshadow\tUnavailable\t2\t2\tUnavailable',
    '@editor-agt\tQuality · AGT\teditor\tv3\tproject/PROJ-002\tshadow\tUnavailable\t0\t0\tUnavailable',
  ]);
  assert.ok(requests.every(request => request.method === 'GET' && request.pathname !== install));
  const filtered = await run(['list', '--project', 'agt', '--role', 'quality-lead']);
  assert.deepEqual(filtered.data.personas.map(persona => persona.handle), ['@quality-agt']);
  const all = await run(['list']);
  assert.deepEqual(all.data.personas.map(persona => persona.handle), [
    '@quality-agt', '@quality-web', '@editor-agt', '@watch-installation',
  ]);
});

test('persona list keeps rows when counts are unavailable and persona show reads by stable ID', async t => {
  const { run, requests, refuseNotes } = await personaStudio(t);
  refuseNotes();
  const out = await run(['list', '--project', 'PROJ-002']);
  assert.equal(out.code, 0, out.stderr);
  assert.equal(out.data.personas[0].notesCount, null);
  const bearerList = await run(['list', '--project', 'PROJ-002'], { owner: false });
  assert.equal(bearerList.code, 0, bearerList.stderr);
  assert.equal(bearerList.data.personas[0].openDecisions, null);
  assert.equal((await run(['show', '@QUALITY-AGT'])).data.persona.instanceId, primary.instanceId);
  assert.equal(requests.at(-1).pathname, instance);
  assert.equal((await run(['show', '@watch-installation'])).data.persona.instanceId, installed.instanceId);
  assert.equal(requests.at(-1).pathname, `${install}/prs_watch`);
  assert.equal((await run(['show', '@missing'])).code, 5);
});

test('persona create sends placements and copies with the source instance ID', async t => {
  const { run, requests, url } = await personaStudio(t);
  for (const [flags, collection, place, optional] of [
    [['--project', 'Website', '--from', '@quality-agt', '--name', 'Quality copy'], root,
      { kind: 'project', id: 'PROJ-003' }, { copyFromInstanceId: 'prs_agt', displayName: 'Quality copy' }],
    [['--workspace'], root, { kind: 'workspace', id: 'ws-test' }, {}],
    [['--installation'], install, installed.place, {}],
  ]) {
    const result = await run(['create', '--role', 'quality-lead', ...flags]);
    assert.equal(result.code, 0, result.stderr);
    assert.deepEqual(result.data.persona.place, place);
    assert.deepEqual(requests.at(-1), {
      method: 'POST', pathname: collection, query: {}, body: { roleId: 'quality-lead', place, ...optional },
      owner: true, serviceAccount: false, origin: url,
    });
  }
  const invalid = await run(['create', '--role', 'quality-lead', '--project', 'Website', '--workspace']);
  assert.equal(invalid.data.error, 'invalid-persona-place');
  assert.equal(requests.filter(request => request.method === 'POST').length, 3);
});

test('persona rename, pause, resume and retire send the documented methods and bodies', async t => {
  const { run, requests } = await personaStudio(t);
  const renamed = await run(['rename', '@quality-agt', '--name', 'Quality', '--handle', '@quality-new']);
  assert.equal(renamed.code, 0, renamed.stderr);
  assert.equal(renamed.data.persona.handle, '@quality-new');
  assert.deepEqual(requests.at(-1).body, { displayName: 'Quality', handle: '@quality-new' });
  assert.equal(requests.at(-1).method, 'PUT');
  assert.equal(requests.at(-1).pathname, `${instance}/identity`);
  for (const [action, state] of [['pause', 'paused'], ['resume', 'active'], ['retire', 'retired']]) {
    const changed = await run([action, '@quality-agt', '--reason', 'Owner request']);
    assert.equal(changed.code, 0, changed.stderr);
    assert.equal(changed.data.persona.state, state);
    assert.equal(requests.at(-1).pathname, `${instance}/${action}`);
    assert.equal(requests.at(-1).method, 'POST');
    assert.deepEqual(requests.at(-1).body, { reason: 'Owner request' });
  }
});

test('persona memory filters notes, forgets by revision and promotes to a draft card', async t => {
  const { run, requests, changeNoteRevision } = await personaStudio(t);
  const listed = await run(['memory', '@quality-agt', '--kind', 'lesson']);
  assert.deepEqual(listed.data.notes, [notes[0]]);
  const promoted = await run(['memory', 'promote', '@quality-agt', 'N-2']);
  assert.equal(promoted.data.command, 'persona memory promote');
  assert.equal(promoted.data.draft.taskKey, 'AGT-506');
  assert.equal(requests.at(-1).pathname, `${instance}/notes/N-2/propose-rule`);
  assert.deepEqual(requests.at(-1).body, { revision: notes[1].revision });
  const missingReason = await run(['memory', 'forget', '@quality-agt', 'N-1']);
  assert.equal(missingReason.code, 2);
  const forgot = await run(['memory', 'forget', '@quality-agt', 'N-1', '--reason', 'Superseded']);
  assert.equal(forgot.code, 0, forgot.stderr);
  assert.equal(forgot.data.reason, 'Superseded');
  assert.equal(requests.at(-1).method, 'DELETE');
  assert.equal(requests.at(-1).pathname, `${instance}/notes/N-1`);
  assert.deepEqual(requests.at(-1).query, { revision: notes[0].revision });
  assert.equal(requests.at(-1).body, null);
  changeNoteRevision();
  const conflict = await run(['memory', 'forget', '@quality-agt', 'N-1', '--reason', 'Superseded']);
  assert.equal(conflict.code, 6);
  assert.equal(conflict.data.error, 'persona-note-changed');
  assert.equal(requests.filter(request => request.method === 'DELETE').length, 2);
});

test('persona decisions shows outcomes and persona log pages through a since date', async t => {
  const { run, requests } = await personaStudio(t);
  const decided = await run(['decisions', '@quality-agt'], { json: false });
  assert.match(decided.stdout, /accepted\tBaseline needed\towner/);
  assert.equal(requests.at(-1).pathname, `${instance}/decisions`);
  const newest = await run(['log', '@quality-agt']);
  assert.deepEqual(newest.data.entries.map(entry => entry.sequence), [3, 2]);
  assert.equal(newest.data.nextBefore, 2);
  const since = await run(['log', '@quality-agt', '--since', '2026-12-10']);
  assert.deepEqual(since.data.entries.map(entry => entry.sequence), [3, 1]);
  assert.equal(since.data.nextBefore, null);
  assert.deepEqual(requests.at(-1).query, { before: '2' });
  assert.equal((await run(['log', '@quality-agt', '--since', 'yesterday'])).code, 2);
});

test('persona changes surface service-account refusals and explain Owner step-up', async t => {
  const { run, requests, refuseStepUp } = await personaStudio(t);
  const denied = await run(['pause', '@quality-agt'], { owner: false });
  assert.equal(denied.code, 4);
  assert.equal(denied.data.error, 'owner-required');
  assert.match(denied.data.message, /--owner-session-file/);
  assert.equal(requests.at(-1).pathname, `${instance}/pause`);
  assert.equal(requests.at(-1).owner, false);
  assert.equal(requests.at(-1).serviceAccount, true);
  refuseStepUp();
  const waiting = await run(['create', '--role', 'quality-lead', '--project', 'Agent Studio', '--wait']);
  assert.equal(waiting.code, 4);
  assert.equal(waiting.data.error, 'step-up-required');
  assert.match(waiting.data.message, /same Owner browser session.*second factor.*five minutes/);
  assert.equal(requests.filter(request => request.method === 'POST' && request.pathname === root).length, 1);
});

test('persona Owner session credentials stay bound to the recorded Studio origin', async t => {
  const { run, requests } = await personaStudio(t);
  const mismatch = await run(['list', '--url', 'http://127.0.0.1:1']);
  assert.equal(mismatch.code, 3);
  assert.equal(mismatch.data.error, 'origin-mismatch');
  assert.equal(requests.length, 0);
});
