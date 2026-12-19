import { test } from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { main } from '../src/cli.mjs';
import { fakeToken, startFakeStudio } from './fake-studio.mjs';

import { approval, latestReport, preview, roleRoutes, root } from './roles-studio.mjs';

async function fixture(t) {
  const studio = await startFakeStudio({ roles: roleRoutes() });
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-op-roles-'));
  const config = path.join(home, 'studio-op.json');
  fs.writeFileSync(config, JSON.stringify({ url: studio.url }));
  const token = fakeToken();
  t.after(async () => { await studio.close(); fs.rmSync(home, { recursive: true, force: true }); });
  async function run(args, json = true) {
    let stdout = '', stderr = '';
    const code = await main([...args, ...(json ? ['--json'] : []), '--config', config], {
      home, env: { STUDIO_OP_TOKEN: token }, stdout: { write: value => { stdout += value; } },
      stderr: { write: value => { stderr += value; } },
    });
    assert.ok(!stdout.includes(token) && !stderr.includes(token), 'output omits the bearer');
    return { code, stdout, stderr, data: json && stdout ? JSON.parse(stdout) : null };
  }
  return { run, requests: studio.requests };
}

test('role list reads the default workspace and prints all roles and their current or catalogue allowance', async t => {
  const { run, requests } = await fixture(t);
  const listed = await run(['role', 'list'], false);
  assert.equal(listed.code, 0, listed.stderr);
  assert.equal(listed.stdout, 'ID\tTitle\tState\tAutonomy\tTokens per week\tLast report\n'
    + `cost-controller\tCost controller\tactive\tA1\t80000\t${latestReport}\n`
    + 'steering\tSteering\tinactive\tA0\t120000\tNone\n');
  assert.equal(requests[0].path, '/api/workspaces');
  const explicit = await run(['role', 'list', '--workspace', 'ws-test']);
  assert.equal(explicit.code, 0, explicit.stderr);
  assert.deepEqual(explicit.data, { ok: true, command: 'role list', workspaceId: 'ws-test', roles: [
    { id: 'cost-controller', title: 'Cost controller', state: 'active', autonomy: 'A1', tokensPerWeek: 80000, lastReport: latestReport },
    { id: 'steering', title: 'Steering', state: 'inactive', autonomy: 'A0', tokensPerWeek: 120000, lastReport: null },
  ] });
  assert.equal(requests.filter(request => request.path === '/api/workspaces').length, 1);
  assert.ok(requests.every(request => request.method === 'GET' && request.authorization?.startsWith('Bearer ')));
});

test('role changes request approval and replay the exact action and arguments with the approval ID', async t => {
  const { run, requests } = await fixture(t);
  for (const [command, state] of [['activate', 'shadow'], ['pause', 'paused'], ['resume', 'active'], ['deactivate', 'inactive']]) {
    const args = ['role', command, 'cost-controller', '--workspace', 'ws-test', '--reason', 'Owner request'];
    const waiting = await run(args);
    assert.equal(waiting.code, 12);
    assert.equal(waiting.data.error, 'approval-required');
    assert.equal(waiting.data.answer.approvalId, approval);
    assert.match(waiting.stderr.split('\n')[0], /role change.*settings\/access\?approval=apr-role-change/);
    const applied = await run([...args, '--approval', approval]);
    assert.equal(applied.code, 0, applied.stderr);
    assert.equal(applied.data.state, state);
    const [asked, redeemed] = requests.slice(-2);
    assert.deepEqual([asked.path, asked.body, asked.approval],
      [`${root}/cost-controller/change-requests`, { action: command, reason: 'Owner request' }, null]);
    assert.deepEqual(redeemed, { ...asked, approval });
  }
});

test('role set sends one typed attribute and role activate binds the Steering preview', async t => {
  const { run, requests } = await fixture(t);
  const set = ['role', 'set', 'cost-controller', 'signalThreshold=0'];
  assert.equal((await run([...set, '--wait'])).code, 0);
  let writes = requests.filter(request => request.method === 'POST');
  assert.deepEqual(writes.map(request => request.body),
    Array(2).fill({ action: 'attributes', attributes: { signalThreshold: 0 } }));
  assert.equal(writes[1].approval, approval);
  const invalid = await run(['role', 'set', 'cost-controller', 'budget=4']);
  assert.equal(invalid.code, 2);
  assert.equal(invalid.data.error, 'invalid-role-attribute');
  const steering = ['role', 'activate', 'steering', '--workspace', 'ws-test'];
  assert.equal((await run(steering)).code, 12);
  assert.equal((await run([...steering, '--approval', approval])).code, 0);
  writes = requests.filter(request => request.method === 'POST');
  assert.equal(writes.length, 4);
  assert.deepEqual(writes[2].body, { action: 'activate', steering: preview });
  assert.deepEqual(writes[3], { ...writes[2], approval });
});
