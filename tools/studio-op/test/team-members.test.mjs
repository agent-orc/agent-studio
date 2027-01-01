import { test } from 'node:test';
import assert from 'node:assert/strict';
import { install, installed, instance, notes, teamMemberStudio, primary, root } from './team-members-studio.mjs';

test('member list prints one row per Agent Studio instance and filters by Agent role', async t => {
  const { run, runBinary, requests } = await teamMemberStudio(t);
  const out = await runBinary(['list', '--project', 'Agent Studio']);
  assert.deepEqual(out.stdout.trimEnd().split('\n'), [
    'Handle\tName\tAgent role\tRevision\tPlace\tState\tGoals owned\tNotes count\tOpen decisions\tBudget used',
    '@quality-agt\tQuality · AGT\tquality-lead\tv3\tproject/PROJ-002\tshadow\tUnavailable\t2\t2\tUnavailable',
    '@editor-agt\tQuality · AGT\teditor\tv3\tproject/PROJ-002\tshadow\tUnavailable\t0\t0\tUnavailable',
  ]);
  assert.ok(requests.every(request => request.method === 'GET' && request.pathname !== install));
  const filtered = await run(['list', '--project', 'agt', '--role', 'quality-lead']);
  assert.deepEqual(filtered.data.teamMembers.map(teamMember => teamMember.handle), ['@quality-agt']);
  const all = await run(['list']);
  assert.deepEqual(all.data.teamMembers.map(teamMember => teamMember.handle), [
    '@quality-agt', '@quality-web', '@editor-agt', '@watch-installation',
  ]);
});

test('member list keeps rows when counts are unavailable and team member show reads by stable ID', async t => {
  const { run, requests, refuseNotes } = await teamMemberStudio(t);
  refuseNotes();
  const out = await run(['list', '--project', 'PROJ-002']);
  assert.equal(out.code, 0, out.stderr);
  assert.equal(out.data.teamMembers[0].notesCount, null);
  const bearerList = await run(['list', '--project', 'PROJ-002'], { owner: false });
  assert.equal(bearerList.code, 0, bearerList.stderr);
  assert.equal(bearerList.data.teamMembers[0].openDecisions, null);
  assert.equal((await run(['show', '@QUALITY-AGT'])).data.teamMember.instanceId, primary.instanceId);
  assert.equal(requests.at(-1).pathname, instance);
  assert.equal((await run(['show', '@watch-installation'])).data.teamMember.instanceId, installed.instanceId);
  assert.equal(requests.at(-1).pathname, `${install}/prs_watch`);
  assert.equal((await run(['show', '@missing'])).code, 5);
});

test('member create sends placements and copies with the source instance ID', async t => {
  const { run, requests, url } = await teamMemberStudio(t);
  for (const [flags, collection, place, optional] of [
    [['--project', 'Website', '--from', '@quality-agt', '--name', 'Quality copy'], root,
      { kind: 'project', id: 'PROJ-003' }, { copyFromInstanceId: 'prs_agt', displayName: 'Quality copy' }],
    [['--workspace'], root, { kind: 'workspace', id: 'ws-test' }, {}],
    [['--installation'], install, installed.place, {}],
  ]) {
    const result = await run(['create', '--role', 'quality-lead', ...flags]);
    assert.equal(result.code, 0, result.stderr);
    assert.deepEqual(result.data.teamMember.place, place);
    assert.deepEqual(requests.at(-1), {
      method: 'POST', pathname: collection, query: {}, body: { roleId: 'quality-lead', place, ...optional },
      owner: true, serviceAccount: false, origin: url,
    });
  }
  const invalid = await run(['create', '--role', 'quality-lead', '--project', 'Website', '--workspace']);
  assert.equal(invalid.data.error, 'invalid-team-member-place');
  assert.equal(requests.filter(request => request.method === 'POST').length, 3);
});

test('member rename, pause, resume and retire send the documented methods and bodies', async t => {
  const { run, requests } = await teamMemberStudio(t);
  const renamed = await run(['rename', '@quality-agt', '--name', 'Quinn', '--handle', '@quinn-alias']);
  assert.equal(renamed.code, 0, renamed.stderr);
  assert.equal(renamed.data.teamMember.handle, '@quinn-agt');
  assert.deepEqual(requests.at(-1).body, { displayName: 'Quinn', handle: '@quinn-alias' });
  assert.equal(requests.at(-1).method, 'PUT');
  assert.equal(requests.at(-1).pathname, `${instance}/identity`);
  assert.equal((await run(['show', '@quality-agt'])).data.teamMember.handle, '@quinn-agt');
  assert.equal((await run(['show', '@quinn-alias'])).data.teamMember.handle, '@quinn-agt');
  assert.equal((await run(['list', '--search', 'Quality'])).data.teamMembers[0].handle, '@quinn-agt');
  const log = await run(['log', '@quality-agt']);
  assert.deepEqual(log.data.nameHistory.map(change => [change.oldName, change.newName]), [['Quality · AGT', 'Quinn']]);
  for (const [action, state] of [['pause', 'paused'], ['resume', 'active'], ['retire', 'retired']]) {
    const changed = await run([action, '@quality-agt', '--reason', 'Owner request']);
    assert.equal(changed.code, 0, changed.stderr);
    assert.equal(changed.data.teamMember.state, state);
    assert.equal(requests.at(-1).pathname, `${instance}/${action}`);
    assert.equal(requests.at(-1).method, 'POST');
    assert.deepEqual(requests.at(-1).body, { reason: 'Owner request' });
  }
});

test('member memory filters notes, forgets by revision and promotes to a draft card', async t => {
  const { run, requests, changeNoteRevision } = await teamMemberStudio(t);
  const listed = await run(['memory', '@quality-agt', '--kind', 'lesson']);
  assert.deepEqual(listed.data.notes, [notes[0]]);
  const promoted = await run(['memory', 'promote', '@quality-agt', 'N-2']);
  assert.equal(promoted.data.command, 'member memory promote');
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
  assert.equal(conflict.data.error, 'team-member-note-changed');
  assert.equal(requests.filter(request => request.method === 'DELETE').length, 2);
});

test('member decisions shows outcomes and team member log pages through a since date', async t => {
  const { run, requests } = await teamMemberStudio(t);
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

test('team member changes surface service-account refusals and explain Owner step-up', async t => {
  const { run, requests, refuseStepUp } = await teamMemberStudio(t);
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
  assert.match(waiting.data.message, /only the exact request.*--code.*in Studio/);
  assert.equal(requests.filter(request => request.method === 'POST' && request.pathname === root).length, 1);
  const code = String(100_000 + Math.floor(Math.random() * 899_999));
  const confirmed = await run(['create', '--role', 'quality-lead', '--project', 'Agent Studio', '--code', code]);
  assert.equal(confirmed.code, 0);
  const [stepUp, create] = requests.slice(-2);
  assert.equal(stepUp.pathname, '/api/auth/step-up');
  assert.deepEqual(stepUp.body, { code, purpose: {
    action: 'team-member.change', method: 'POST', path: root, query: '', body: JSON.stringify(create.body) } });
  assert.doesNotMatch(confirmed.stdout + confirmed.stderr, new RegExp(code));
});

test('team member Owner session credentials stay bound to the recorded Studio origin', async t => {
  const { run, requests } = await teamMemberStudio(t);
  const mismatch = await run(['list', '--url', 'http://127.0.0.1:1']);
  assert.equal(mismatch.code, 3);
  assert.equal(mismatch.data.error, 'origin-mismatch');
  assert.equal(requests.length, 0);
});

test('the legacy CLI command returns the member list and exit status', async t => {
  const { run } = await teamMemberStudio(t);
  const current = await run(['list']);
  const legacy = await run(['list'], { command: 'persona' });
  assert.equal(current.code, 0);
  assert.equal(legacy.code, current.code);
  assert.equal(legacy.stdout, current.stdout);
});

test('only the legacy CLI command prints a one-line deprecation notice', async t => {
  const { run } = await teamMemberStudio(t);
  assert.equal((await run(['list'])).stderr, '');
  assert.equal((await run(['list'], { command: 'persona' })).stderr,
    'studio-op persona is deprecated. Use studio-op member.\n');
});
