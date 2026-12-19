// AGT-4746: a fake Studio that answers with the shapes of the routing routes (PUT /api/tasks/{key}/route,
// POST .../prompt/append, /api/projects/{p}/step-routes, /api/model-selection/policy/provider-preference).
// routing.test.mjs and json-output.test.mjs share it.
import http from 'node:http';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { main } from '../src/cli.mjs';
import { writePrivateFile } from '../src/login.mjs';
import { fakeToken } from './fake-studio.mjs';

export const routeOf = card => ({ cliType: card.cliType, model: card.model, thinkingLevel: card.thinkingLevel, pinMode: card.pinMode });
const firstLine = text => text.replace(/\r\n/g, '\n').split('\n').map(line => line.trim()).find(Boolean);

export async function routingStudio(t) {
  const token = fakeToken();
  const home = fs.mkdtempSync(path.join(os.tmpdir(), 'studio-routing-'));
  const tokenFile = path.join(home, 'credential');
  writePrivateFile(tokenFile, token);
  const cards = new Map([
    ['DEMO-1', { key: 'DEMO-1', projectName: 'Demo', state: '2-ready', cliType: 'codex', model: 'gpt-6-sol', thinkingLevel: 'high', pinMode: 'preference', prompt: '# Task\n\nFix the parser.\n' }],
    ['DEMO-2', { key: 'DEMO-2', projectName: 'Demo', state: '3-progress', running: true, cliType: 'codex', model: 'gpt-6-sol', thinkingLevel: 'high', pinMode: 'preference', prompt: '# Task\n' }],
    ['DEMO-3', { key: 'DEMO-3', projectName: 'Demo', state: '0-backlog', cliType: 'claude', model: 'claude-sonnet-5-5', thinkingLevel: 'medium', pinMode: 'preference', prompt: '' }],
  ]);
  // Step settings per "type:step": the route a change writes, the revision it leaves, the ledger for undo.
  const steps = new Map();
  const revisions = new Map();
  const ledger = [];
  const log = [];
  const requests = [];
  const state = { preference: null, attention: new Map() };
  const routable = ['aspect-requirement-fit', 'aspect-code-quality', 'aspect-code-quality-verify', 'post-code-review-grade', 'post-conflict-resolution'];
  const server = http.createServer(async (req, res) => {
    const url = new URL(req.url, 'http://localhost');
    const route = url.pathname;
    let text = '';
    for await (const chunk of req) text += chunk;
    const body = text ? JSON.parse(text) : undefined;
    requests.push({ method: req.method, route, query: url.search, body, ifMatch: req.headers['if-match'] });
    const send = (status, answer) => { res.writeHead(status, { 'Content-Type': 'application/json' }); res.end(JSON.stringify(answer)); };
    if (req.headers.authorization !== `Bearer ${token}`) return send(401, { error: 'unauthenticated' });
    if (route === '/api/watch-paths') return send(200, [{ name: 'Demo', path: '/demo' }, { name: 'Other', path: '/other' }]);
    if (route === '/api/operator/log' && req.method === 'POST') { log.push(body); return send(200, { cursor: log.length, ...body }); }

    const card = route.match(/^\/api\/tasks\/([^/]+)(\/.*)?$/);
    if (card) {
      const entry = cards.get(decodeURIComponent(card[1]));
      const suffix = card[2] ?? '';
      if (!entry) return send(404, { error: 'not-found' });
      if (req.method === 'GET' && !suffix) return send(200, { info: entry, promptMarkdown: entry.prompt });
      if (suffix === '/attention') { state.attention.set(entry.key, true); return send(200, { revision: '"7"' }); }
      if (suffix === '/route' && req.method === 'PUT') {
        if (entry.running) return send(409, { error: 'card-running', message: 'The card is running; its run keeps the route it started with. Set the route after the run ends.' });
        const from = routeOf(entry);
        Object.assign(entry, { cliType: body.cliType, model: body.model, thinkingLevel: body.thinkingLevel, pinMode: body.pinMode });
        return send(200, { from, to: routeOf(entry) });
      }
      if (suffix === '/prompt/append' && req.method === 'POST') {
        const marker = firstLine(body.section ?? '');
        if (!marker) return send(400, { error: 'empty-section', message: 'The section is empty.' });
        if (entry.running) return send(409, { error: 'card-running', message: 'The card is running; its run keeps the prompt it started with. Append after the run ends.' });
        if (entry.prompt.split('\n').some(line => line.trim() === marker)) return send(200, { appended: false, reason: 'section-present', marker });
        entry.prompt = entry.prompt.trim() ? `${entry.prompt.trimEnd()}\n\n${body.section.trim()}\n` : `${body.section.trim()}\n`;
        return send(200, { appended: true, marker });
      }
      return send(404, { error: 'not-found' });
    }

    const stepRoutes = route.match(/^\/api\/projects\/Demo\/step-routes(?:\/([^/]+)\/undo)?$/);
    if (stepRoutes && req.method === 'GET') return send(200, { project: 'Demo', changes: [...ledger].reverse() });
    if (stepRoutes && !stepRoutes[1] && req.method === 'POST') {
      const types = body.pipelineTypes ?? ['task'];
      let ids;
      if (body.pattern) { const pattern = new RegExp(body.pattern, 'i'); ids = routable.filter(id => pattern.test(id)); }
      else {
        const unknown = body.steps.find(id => !routable.includes(id));
        if (unknown) return send(400, { error: 'unknown-step', message: `Unknown pipeline step '${unknown}' in pipeline type task.` });
        ids = body.steps;
      }
      if (ids.length === 0) return send(400, { error: 'no-matching-step', message: `No step that runs a model matches '${body.pattern}'.` });
      const after = { cliType: body.cliType, model: body.model, thinkingLevel: body.thinkingLevel, pinMode: body.pinMode };
      const items = types.flatMap(type => ids.map(stepId => ({ pipelineType: type, stepId, before: steps.get(`${type}:${stepId}`) ?? null })));
      const lines = items.map(item => ({ pipelineType: item.pipelineType, stepId: item.stepId,
        before: item.before ?? { cliType: null, model: null, thinkingLevel: null, pinMode: 'preference' }, after }));
      if (body.dryRun) return send(200, { id: null, project: 'Demo', dryRun: true, modelAcceptanceWarnings: [], steps: lines });
      const id = `sr-${String(ledger.length + 1).padStart(12, '0')}`;
      for (const item of items) {
        steps.set(`${item.pipelineType}:${item.stepId}`, after);
        revisions.set(`${item.pipelineType}:${item.stepId}`, id);
      }
      ledger.push({ id, at: '2026-12-07T10:00:00Z', actor: 'service-account:operator',
        route: { cli: body.cliType, model: body.model, thinking: body.thinkingLevel, pin: body.pinMode },
        steps: items.map(item => ({ ...item, applied: id })), reason: body.reason, undoneAt: null });
      return send(200, { id, project: 'Demo', dryRun: false, modelAcceptanceWarnings: [], steps: lines });
    }
    if (stepRoutes?.[1] && req.method === 'POST') {
      const change = ledger.find(item => item.id === stepRoutes[1]);
      if (!change) return send(404, { error: 'step-route-not-found', message: `Demo has no step route change ${stepRoutes[1]}.` });
      const restored = change.steps.map(item => ({ pipelineType: item.pipelineType, stepId: item.stepId,
        restored: item.before ?? { cliType: null, model: null, thinkingLevel: null, pinMode: 'preference' } }));
      if (change.undoneAt) return send(200, { id: change.id, status: 'undone', replay: true, steps: restored });
      const changed = change.steps.filter(item => revisions.get(`${item.pipelineType}:${item.stepId}`) !== change.id)
        .map(item => `${item.pipelineType}:${item.stepId}`);
      if (changed.length) return send(409, { error: 'target-changed', message: `A later write changed ${changed.join(', ')}; undo the later change first or set the steps again.`, steps: changed });
      for (const item of [...change.steps].reverse()) {
        const key = `${item.pipelineType}:${item.stepId}`;
        if (item.before) steps.set(key, item.before); else steps.delete(key);
        const earlier = ledger.filter(other => other !== change && !other.undoneAt && other.steps.some(step => `${step.pipelineType}:${step.stepId}` === key)).at(-1);
        if (earlier) revisions.set(key, earlier.id); else revisions.delete(key);
      }
      change.undoneAt = '2026-12-07T11:00:00Z';
      return send(200, { id: change.id, status: 'undone', replay: false, steps: restored });
    }

    if (route === '/api/model-selection/policy/provider-preference') {
      const stateOf = preference => ({ preference, active: preference !== null, endReason: null, usedPercent: preference ? 41 : null });
      if (req.method === 'GET') return send(200, stateOf(state.preference));
      if (req.method === 'PUT') {
        if (body.until && Date.parse(body.until) <= Date.now())
          return send(400, { error: 'invalid-provider-preference', message: 'until must lie in the future.' });
        const previous = state.preference;
        state.preference = { provider: body.provider, until: body.until, untilUsedPercent: body.untilUsedPercent, keep: body.keep,
          setAt: '2026-12-07T10:00:00Z', setBy: 'service-account:operator' };
        return send(200, { previous, state: stateOf(state.preference) });
      }
      if (req.method === 'DELETE') {
        const previous = state.preference;
        state.preference = null;
        return send(200, { ended: previous !== null, previous, state: stateOf(null) });
      }
    }
    return send(404, { error: 'not-found' });
  });
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const url = `http://127.0.0.1:${server.address().port}`;
  fs.mkdirSync(path.join(home, '.config', 'agent-studio'), { recursive: true, mode: 0o700 });
  fs.writeFileSync(path.join(home, '.config', 'agent-studio', 'studio-op.json'), JSON.stringify({ url }));
  t.after(async () => { server.closeAllConnections(); await new Promise(resolve => server.close(resolve)); fs.rmSync(home, { recursive: true, force: true }); });
  async function run(args, { json = true } = {}) {
    let stdout = '', stderr = '';
    const code = await main([...args, ...(json ? ['--json'] : []), '--token-file', tokenFile], {
      home, env: {}, stdout: { write: value => { stdout += value; } }, stderr: { write: value => { stderr += value; } },
    });
    return { code, stdout, stderr, data: json && stdout ? JSON.parse(stdout) : null };
  }
  const file = (name, content) => { const target = path.join(home, name); fs.writeFileSync(target, content); return target; };
  const writes = () => requests.filter(item => item.method !== 'GET' && !item.route.endsWith('/attention') && item.route !== '/api/operator/log');
  return { cards, steps, ledger, log, requests, state, run, file, writes };
}
