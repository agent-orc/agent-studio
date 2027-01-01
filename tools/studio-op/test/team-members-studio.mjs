import assert from 'node:assert/strict';
import { execFile } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { once } from 'node:events';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';
import { main } from '../src/cli.mjs';
import { writeWindowsPrivateFile } from '../src/credential.mjs';
import { fakeToken } from './fake-studio.mjs';

export const root = '/api/workspaces/ws-test/team-members/instances';
export const install = '/api/team-members/installation/instances';
export const primary = {
  handle: '@quality-agt', displayName: 'Quality · AGT', roleId: 'quality-lead', descriptorRevision: 'v3',
  instanceId: 'prs_agt', place: { kind: 'project', id: 'PROJ-002' }, state: 'shadow',
  settings: { attributes: { autonomy: 'A0' } }, history: [{ action: 'activate' }],
};
const other = { ...primary, handle: '@quality-web', instanceId: 'prs_web',
  place: { kind: 'project', id: 'PROJ-003' } };
const editor = { ...primary, handle: '@editor-agt', instanceId: 'prs_editor', roleId: 'editor' };
export const installed = { ...primary, handle: '@watch-installation', instanceId: 'prs_watch', roleId: 'watch',
  place: { kind: 'installation', id: 'installation-model-watch' } };
export const instance = `${root}/prs_agt`;
export const notes = [
  { note: { id: 'N-1', kind: 'lesson', source: 'AGT-1', created: '2026-12-09', expires: null, areas: [],
    text: 'Measure the build first.' }, revision: 'sha256:one +', useCount: 0, lastUsedAtUtc: null },
  { note: { id: 'N-2', kind: 'owner-preference', source: 'owner', created: '2026-12-10', expires: null,
    areas: [], text: 'Link to results.' }, revision: 'sha256:two', useCount: 0, lastUsedAtUtc: null },
];
const decisions = [
  { id: 'pit_draft', kind: 'draft-card', state: 'draft', title: 'Review builds', createdAtUtc: '2026-12-10T00:00:00Z' },
  { id: 'pit_closed', kind: 'proposal', state: 'accepted', title: 'Measure lint',
    ownerDecision: { outcome: 'accepted', reason: 'Baseline needed', actor: 'owner', atUtc: '2026-12-10T04:00:00Z' } },
  { id: 'pit_deferred', kind: 'proposal', state: 'deferred', title: 'Later', createdAtUtc: '2026-12-10T00:00:00Z' },
];
const logEntry = (sequence, atUtc) => ({ sequence, event: { atUtc, kind: 'run-end', state: 'done', occurrenceKey: 'fixture' } });

export async function teamMemberStudio(t) {
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-op-team-members-'));
  const config = path.join(home, 'studio-op.json');
  const ownerFile = path.join(home, 'owner-session.json');
  const bearer = fakeToken();
  const session = ['ssn', randomUUID().replaceAll('-', ''), randomUUID()].join('.');
  const csrf = randomUUID();
  const requests = [];
  let stepUp = true;
  let confirmed = null;
  let notesUnavailable = false;
  let stale = false;
  let current = primary;

  function route({ method, pathname, query, body, owner, origin }) {
    if (method === 'GET' && pathname === '/api/projects') return [200, [
      { id: 'PROJ-002', displayName: 'Agent Studio', shortCode: 'AGT', workspaceId: 'ws-test' },
      { id: 'PROJ-003', displayName: 'Website', shortCode: 'WEB', workspaceId: 'ws-test' },
    ]];
    if (method === 'GET' && pathname === '/api/workspaces') return [200, [{ id: 'ws-test', isDefault: true }]];
    if (method === 'GET' && pathname === root) return [200, [current, other, editor].filter(member => !query.q
      || member.nameHistory?.some(change => change.oldName.toLowerCase().includes(query.q.toLowerCase())))];
    if (method === 'GET' && pathname === instance) return [200, current];
    if (!owner) return [403, { error: 'owner-required', message: 'Owner role is required.' }];
    if (method !== 'GET' && origin !== url) return [403, { error: 'origin-required' }];
    if (method === 'GET' && pathname === install) return [200, [installed]];
    if (method === 'GET' && pathname === `${install}/prs_watch`) return [200, installed];
    if (method === 'POST' && pathname === '/api/auth/step-up') {
      confirmed = body.purpose;
      return [204];
    }
    if (method === 'POST' && [root, install].includes(pathname)) {
      if (confirmed) stepUp = confirmed.path === pathname && confirmed.body === JSON.stringify(body);
      if (!stepUp) return [403, { error: 'step-up-required', message: 'Verify a second factor before activating a team member.' }];
      return [201, { ...primary, instanceId: 'prs_new', roleId: body.roleId, place: body.place,
        displayName: body.displayName ?? primary.displayName }];
    }
    if (method === 'PUT' && pathname === `${instance}/identity`) {
      current = { ...current, handle: body.displayName ? `@${body.displayName.toLowerCase().replaceAll(' ', '-')}-agt` : current.handle,
        displayName: body.displayName ?? current.displayName,
        previousHandles: [current.handle, body.handle].filter(Boolean),
        nameHistory: [{ at: '2026-12-10T01:00:00Z', action: 'rename', oldName: current.displayName, newName: body.displayName }] };
      return [200, current];
    }
    for (const [action, state] of [['pause', 'paused'], ['resume', 'active'], ['retire', 'retired']]) {
      if (method === 'POST' && pathname === `${instance}/${action}`) return [200, { ...primary, state }];
    }
    if (method === 'GET' && pathname.endsWith('/notes')) {
      if (notesUnavailable) return [409, { error: 'team-member-notes-repository-unavailable' }];
      return [200, pathname === `${instance}/notes` ? notes : []];
    }
    if (method === 'GET' && pathname.endsWith('/decisions'))
      return [200, pathname === `${instance}/decisions` ? decisions : []];
    if (method === 'DELETE' && pathname === `${instance}/notes/N-1`)
      return !stale && query.revision === notes[0].revision ? [204] : [409, { error: 'team-member-note-changed' }];
    if (method === 'POST' && pathname === `${instance}/notes/N-2/propose-rule` && body.revision === notes[1].revision)
      return [201, { id: 'draft-1', taskKey: 'AGT-506' }];
    if (method === 'GET' && pathname === `${instance}/log`) {
      if (query.before === '2') return [200, { entries: [logEntry(1, '2026-12-10T00:00:00Z')], nextBefore: null }];
      if (query.before === undefined) return [200, {
        entries: [logEntry(3, '2026-12-11T00:00:00Z'), logEntry(2, '2026-12-09T00:00:00Z')], nextBefore: 2, nameHistory: current.nameHistory,
      }];
    }
    return [404, { error: 'unmatched-route' }];
  }

  const server = http.createServer(async (req, res) => {
    const target = new URL(req.url, url);
    let content = '';
    for await (const chunk of req) content += chunk;
    const request = {
      method: req.method, pathname: target.pathname, query: Object.fromEntries(target.searchParams),
      body: content ? JSON.parse(content) : null, origin: req.headers.origin,
      serviceAccount: req.headers.authorization === `Bearer ${bearer}`,
      owner: req.headers.cookie === `agentstudio-session=${session}` && req.headers['x-csrf-token'] === csrf
        && !req.headers.authorization,
    };
    requests.push(request);
    const [status, payload] = route(request);
    res.writeHead(status, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify(payload));
  });
  server.listen(0, '127.0.0.1');
  await once(server, 'listening');
  const url = `http://127.0.0.1:${server.address().port}`;
  t.after(() => {
    server.close();
    server.closeAllConnections();
    fs.rmSync(home, { recursive: true, force: true });
  });
  fs.writeFileSync(config, JSON.stringify({ url }));
  const ownerContents = JSON.stringify({ origin: url, session, csrf });
  if (process.platform === 'win32') writeWindowsPrivateFile(ownerFile, ownerContents);
  else fs.writeFileSync(ownerFile, ownerContents, { mode: 0o600 });

  async function run(args, { owner = true, json = true, command = 'member' } = {}) {
    let stdout = '', stderr = '';
    const code = await main([command, ...args, ...(owner ? ['--owner-session-file', ownerFile] : []),
      ...(json ? ['--json'] : []), '--config', config], {
      home, env: owner ? {} : { STUDIO_OP_TOKEN: bearer },
      stdout: { write: value => { stdout += value; } },
      stderr: { write: value => { stderr += value; } },
    });
    for (const secret of [session, csrf, bearer]) assert.ok(!(stdout + stderr).includes(secret));
    return { code, stdout, stderr, data: json && stdout ? JSON.parse(stdout) : null };
  }
  async function runBinary(args) {
    const binary = fileURLToPath(new URL('../studio-op.mjs', import.meta.url));
    return promisify(execFile)(process.execPath, [binary, 'member', ...args,
      '--owner-session-file', ownerFile, '--config', config]);
  }
  return { run, runBinary, requests, url, refuseStepUp: () => { stepUp = false; },
    refuseNotes: () => { notesUnavailable = true; }, changeNoteRevision: () => { stale = true; } };
}

