// AGT-4761: an in-memory stand-in for the Dossier routes of Studio. It follows the backend contract
// (DossierAuthoringEndpoints): revisions, slug collisions, the area vocabulary, a reason on every move, and
// the states of each kind from the one shared map, which it reads from backend/Policies so no copy exists.
import fs from 'node:fs';
import { fileURLToPath } from 'node:url';

export const KIND_MAP = JSON.parse(fs.readFileSync(
  fileURLToPath(new URL('../../../backend/Policies/dossier-kinds.v1.json', import.meta.url)), 'utf8'));
export const AREAS = ['gates-and-review', 'token-economy', 'dossiers-and-documentation', 'observation'];
const FACETS = ['security', 'performance', 'ui-ux'];
const STATUSES = KIND_MAP.statuses.map(item => item.status);

const columnOf = (kind, state, status) => KIND_MAP.kinds.find(item => item.id === kind)?.states
  .find(item => item.state === state)?.column ?? KIND_MAP.statuses.find(item => item.status === status)?.column ?? null;

/**
 * Returns a route handler `(method, path, body, send) => handled` and the
 * stored Dossiers. `seed` adds Dossiers as the catalogue lists them.
 */
export function dossierRoutes(seed = []) {
  const dossiers = new Map();
  let key = 40;
  let revision = 0;
  const nextRevision = () => `rev-${++revision}`;
  for (const item of seed) dossiers.set(`${item.project}/${item.id}`, { revision: nextRevision(), history: [], tags: [],
    kind: null, state: null, documentation: { totalCount: 0, terminalCount: 0 }, openDecisionCount: 0, page: '<h1>x</h1>',
    entryFormat: 'html', summary: item.title, ...item });

  const view = dossier => ({
    id: dossier.id, key: dossier.key, title: dossier.title, summary: dossier.summary, status: dossier.status, valid: dossier.valid ?? true,
    kind: dossier.kind, kindLabel: KIND_MAP.kinds.find(item => item.id === dossier.kind)?.label ?? null, state: dossier.state, column: columnOf(dossier.kind, dossier.state, dossier.status), tags: dossier.tags,
    entryPath: `docs/${dossier.id}/${dossier.entryFormat === 'markdown' ? 'index.md' : 'index.html'}`, entryFormat: dossier.entryFormat,
    updatedAtUtc: '2026-12-07T10:00:00Z', lifecycleHistory: dossier.history, documentation: dossier.documentation,
    decisionEntries: dossier.decisionEntries,
    decisionRevision: dossier.decisionEntries?.length ? dossier.revision : null,
    openDecisionCount: dossier.openDecisionCount, error: dossier.error ?? null,
  });
  const answer = dossier => { const item = view(dossier); return { success: true, changed: true, id: item.id, key: item.key,
    path: item.entryPath, revision: dossier.revision, status: item.status, kind: item.kind, state: item.state, column: item.column,
    title: item.title, tags: item.tags, entryFormat: item.entryFormat }; };
  const refuse = (send, status, errorCode, error, extra = {}) => send(status, { success: false, errorCode, error, ...extra });
  const tagsOf = (send, current, area, tags) => {
    if (area && !AREAS.includes(area)) { refuse(send, 400, 'unknown-area', `'${area}' is not an area of this project.`, { allowed: AREAS }); return null; }
    if (tags && tags.some(tag => !FACETS.includes(tag))) { refuse(send, 400, 'unknown-tag', 'Unknown tag ids.'); return null; }
    const areas = area === undefined || area === null ? current.filter(tag => AREAS.includes(tag)) : area ? [area] : [];
    return [...areas, ...(tags ?? current.filter(tag => !AREAS.includes(tag)))];
  };

  function handle(method, path, query, body, send) {
    if (method === 'GET' && path === '/api/dossiers/kinds') return send(200, KIND_MAP), true;
    if (method === 'GET' && path === '/api/workbenches') {
      const items = [...dossiers.values()].filter(item => !query.project || item.project === query.project)
        .map(item => ({ projectName: item.project, workbench: view(item) }));
      return send(200, { projectName: query.project ?? null, count: items.length, items }), true;
    }
    const read = path.match(/^\/api\/projects\/([^/]+)\/dossiers\/([^/]+)$/);
    if (method === 'GET' && read) {
      const dossier = dossiers.get(`${decodeURIComponent(read[1])}/${decodeURIComponent(read[2])}`);
      if (!dossier) return send(404, { errorCode: 'not-found', error: `No Dossier ${decodeURIComponent(read[2])}.` }), true;
      return send(200, { dossier: view(dossier), revision: dossier.revision, page: query.page === 'true' ? dossier.page : null }), true;
    }
    if (method === 'DELETE' && read) {
      // CH-8: only a Draft is deleted, and only at the revision the caller read.
      const id = decodeURIComponent(read[2]);
      const dossier = dossiers.get(`${decodeURIComponent(read[1])}/${id}`);
      if (!query.expectedRevision) return refuse(send, 428, 'revision-required', 'Send the Dossier revision.'), true;
      if (!dossier) return refuse(send, 404, 'not-found', `No writable Dossier ${id}.`, { id }), true;
      if (query.expectedRevision !== dossier.revision)
        return refuse(send, 409, 'stale-revision', 'The Dossier changed since this revision.', { id, revision: dossier.revision }), true;
      if (columnOf(dossier.kind, dossier.state, dossier.status) !== 'draft')
        return refuse(send, 409, 'not-draft', `${dossier.key} ${id} is no longer a Draft; archive it with a move instead.`, { id }), true;
      dossiers.delete(`${dossier.project}/${id}`);
      return send(200, { ...answer(dossier), status: 'deleted', revision: null }), true;
    }
    const create = path.match(/^\/api\/projects\/([^/]+)\/dossiers$/);
    if (method === 'POST' && create) {
      const project = decodeURIComponent(create[1]);
      if (!body?.title) return refuse(send, 400, 'validation', 'The title is one line of 1 to 200 characters.'), true;
      if (body.kind && !KIND_MAP.kinds.some(kind => kind.id === body.kind))
        return refuse(send, 400, 'unknown-kind', `'${body.kind}' is not a Dossier kind.`, { allowed: KIND_MAP.kinds.map(kind => kind.id) }), true;
      if (/<script[^>]+src=["']?(https?:)?\/\//i.test(body.body ?? ''))
        return refuse(send, 400, 'remote-resource', 'The page loads a script from another host.'), true;
      const tags = tagsOf(send, [], body.area, body.tags);
      if (!tags) return true;
      const id = body.slug ?? body.title.toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
      if (dossiers.has(`${project}/${id}`))
        return refuse(send, 409, 'slug-taken', `docs/${id} already exists; choose another slug. Nothing was overwritten.`), true;
      const dossier = { project, id, key: `DEMO-W${++key}`, title: body.title, summary: body.summary ?? body.title, status: 'draft',
        kind: body.kind ?? null, state: body.kind ? 'draft' : null, tags, entryFormat: body.format ?? 'markdown',
        page: body.body ?? `# ${body.title}\n`, revision: nextRevision(), documentation: { totalCount: 0, terminalCount: 0 },
        openDecisionCount: 0, history: [{ state: 'draft', editedBy: 'operator', editedAtUtc: '2026-12-07T10:00:00Z', note: 'Created as a draft.' }] };
      dossiers.set(`${project}/${id}`, dossier);
      return send(201, answer(dossier)), true;
    }
    const write = path.match(/^\/api\/projects\/([^/]+)\/dossiers\/([^/]+)\/(page|fields|move|decisions)$/);
    if (!write) return false;
    const dossier = dossiers.get(`${decodeURIComponent(write[1])}/${decodeURIComponent(write[2])}`);
    const id = decodeURIComponent(write[2]);
    const operation = write[3];
    if (method !== (['move', 'decisions'].includes(operation) ? 'POST' : 'PUT')) return false;
    if (operation === 'move' && !body?.reason?.trim()) return refuse(send, 400, 'reason-required', 'A move needs a reason.'), true;
    if (!body?.expectedRevision) return refuse(send, 428, 'revision-required', 'Send the Dossier revision.'), true;
    if (!dossier) return refuse(send, 404, 'not-found', `No writable Dossier ${id}.`, { id }), true;
    if (body.expectedRevision !== dossier.revision)
      return refuse(send, 409, 'stale-revision', 'The Dossier changed since this revision.', { id, revision: dossier.revision }), true;
    if (operation === 'decisions') {
      const decisions = dossier.decisionEntries ?? [];
      if (body.action === 'decide') {
        const decision = decisions.find(entry => entry.id === body.decisionId);
        if (!decision) return refuse(send, 404, 'not-found', 'No decision with this id.'), true;
        decision.status = 'decided';
      } else {
        for (const decision of decisions.filter(entry => body.decisionIds.includes(entry.id))) decision.status = 'decided';
      }
    } else if (operation === 'page') {
      dossier.page = body.content;
      dossier.entryFormat = body.format;
    } else if (operation === 'fields') {
      const tags = body.area !== undefined || body.tags !== undefined ? tagsOf(send, dossier.tags, body.area, body.tags) : dossier.tags;
      if (!tags) return true;
      if (body.kind) {
        if (!KIND_MAP.kinds.some(kind => kind.id === body.kind)) return refuse(send, 400, 'unknown-kind', 'Unknown kind.'), true;
        dossier.kind = body.kind;
        dossier.state = body.state ?? 'draft';
      }
      Object.assign(dossier, { tags, title: body.title ?? dossier.title, summary: body.summary ?? dossier.summary });
    } else {
      const states = KIND_MAP.kinds.find(kind => kind.id === dossier.kind)?.states;
      const target = states ? states.find(state => state.state === body.to) : STATUSES.includes(body.to) ? { status: body.to } : null;
      if (!target) return refuse(send, 400, states ? 'state-not-in-kind' : 'invalid-status', `No state ${body.to}.`,
        { allowed: states ? states.map(state => state.state) : STATUSES }), true;
      dossier.status = target.status;
      dossier.state = target.state ?? null;
      dossier.history.push({ state: body.to, editedBy: 'operator', editedAtUtc: '2026-12-07T11:00:00Z', note: body.reason });
    }
    dossier.revision = nextRevision();
    return send(200, answer(dossier)), true;
  }
  return { handle, dossiers };
}
