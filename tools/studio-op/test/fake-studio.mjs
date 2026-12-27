// A stand-in Studio for the studio-op tests. Every JSON answer carries the
// Authorization header the request arrived with, so a command that prints a
// response unredacted would leak the token.
import http from 'node:http';
import { goalRoutes, seedGoals } from './fake-goals.mjs';

export function fakeToken(prefix = 'api') {
  // Assembled at runtime: never a provider-shaped literal in source.
  const id = Array.from({ length: 32 }, (_, index) => '0123456789abcdef'[(index * 7 + 3) % 16]).join('');
  const secret = Buffer.from(String(Math.random()) + String(Date.now())).toString('base64url').padEnd(43, 'q');
  return [prefix, id, secret].join('.');
}

export function remoteAttempt(overrides = {}) {
  return {
    plane: 'Remote', attemptId: 'review-1', receivedAt: '2026-11-05T10:00:00Z', outcome: 'Pass',
    buildTestsResult: 'passed', aspects: [], subjectSha: 'a'.repeat(40), reportRef: 'remote-review-grade-review-1.md',
    ...overrides,
  };
}

export function reviewProjection(overrides = {}) {
  const attempts = overrides.attempts ?? [remoteAttempt()];
  return {
    attempts, rounds: attempts.length, latestOutcome: attempts[0]?.outcome ?? null,
    blockingAspects: [], delivery: { status: 'not-attempted' }, decisionRequired: { required: false },
    ...overrides,
  };
}

export function card(key, overrides = {}) {
  return {
    id: key.toLowerCase(), taskKey: `/demo/app::${key.toLowerCase()}`, key, title: `Card ${key}`, state: '5-human-review', kind: 'task',
    projectName: 'Demo App', watchPath: '/demo/app', parkedBlocker: null, needsInput: null,
    orchestratorVerdict: null, steerPendingSince: null, ...overrides,
  };
}

/**
 * Starts the fake. `cards` maps a card key to { card, projection }. Returns
 * helpers to push decision events to open streams and to inspect requests.
 */
export async function startFakeStudio({ cards = {}, preflightBlockers = [], dispatch = null, hosts = null, dossiers = null, roles = null, goalScenario = null } = {}) {
  // AGT-4768: goals and the Dossiers that serve them; `goalScenario` overrides the seed; `governanceForbidden` answers the Owner-only route with 403.
  const goalState = { goals: seedGoals(), invalid: [], governanceForbidden: false,
    workbenches: [{ id: 'goal-dossier', key: 'DEMO-W3', title: 'Goal Dossier', status: 'accepted', goals: [] }], ...goalScenario };
  const requests = [];
  const streams = new Set();
  const events = [];
  let lease = null;
  let leaseCounter = 0;
  // Scripted heartbeat answers (status codes), used in order before the normal answer.
  const heartbeats = [];
  let created = 0;
  let revision = 1;
  const log = [];
  // Approval id -> state the requesting principal reads; an unknown id reads as approved.
  const approvalStates = new Map();
  // Magazine articles by "scope/slug": the same revision rules as Studio.
  const articles = new Map();
  // Keys whose next read is followed by another writer's revision.
  const articleRaces = new Set();

  const server = http.createServer((req, res) => {
    let body = '';
    req.on('data', chunk => { body += chunk; });
    req.on('end', () => {
      const url = new URL(req.url, 'http://fake');
      const authorization = req.headers.authorization ?? null;
      const parsed = body ? safeJson(body) : null;
      requests.push({ method: req.method, path: url.pathname, query: Object.fromEntries(url.searchParams),
        authorization, ifMatch: req.headers['if-match'] ?? null, clientId: req.headers['x-client-id'] ?? null,
        approval: req.headers['x-operator-approval'] ?? null, body: parsed });
      const send = (status, payload) => {
        res.writeHead(status, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify(Array.isArray(payload)
          ? payload.map(item => ({ ...item, echo: authorization }))
          : { ...payload, echo: authorization }));
      };
      route(req, url, parsed, send, res);
    });
  });

  function route(req, url, body, send, res) {
    const path = url.pathname;
    const method = req.method;
    const cardMatch = path.match(/^\/api\/tasks\/([^/]+)(\/.*)?$/);
    // AGT-4761: the Dossier routes of studio-op doc (test/dossier-fake.mjs).
    if (dossiers?.handle(method, path, Object.fromEntries(url.searchParams), body, send)) return;
    if (roles?.(method, path, body, req.headers['x-operator-approval'], send)) return;
    if (method === 'GET' && path === '/api/watch-paths')
      return send(200, [{ name: 'Demo App', path: '/demo/app' }]);
    if (path === '/api/test/unauthenticated') return send(401, { error: 'session-ended', message: 'The session ended. Run studio-op login.' });
    if (method === 'GET' && path === '/api/operator/decisions')
      return send(200, { events: [], cursor: '0', headCursor: String(events.length) });
    if (method === 'GET' && path === '/api/operator/decisions/stream') {
      res.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-cache' });
      res.write('retry: 5000\n\n');
      const after = Number(url.searchParams.get('after') ?? events.length);
      for (const event of events.filter(item => Number(item.cursor) > after)) writeEvent(res, event);
      streams.add(res);
      res.on('close', () => streams.delete(res));
      return;
    }
    if (path === '/api/operator/watcher/lease' && method === 'POST') {
      if (lease && !body?.takeOver)
        return send(409, { error: 'watcher-active', holder: lease.holder, session: lease.session,
          lastHeartbeatUtc: '2026-11-05T10:00:00Z', message: 'Another watcher holds the lease.' });
      lease = { leaseId: `lease-${++leaseCounter}`, holder: 'service-account:demo', session: body?.session ?? null,
        heartbeatSeconds: 1 };
      return send(200, { outcome: 'granted', lease });
    }
    const heartbeat = path.match(/^\/api\/operator\/watcher\/lease\/([^/]+)\/heartbeat$/);
    if (heartbeat && method === 'POST') {
      const scripted = heartbeats.shift();
      if (scripted) return send(scripted, { error: scripted === 401 ? 'session-ended' : scripted === 403 ? 'permission-denied' : 'unavailable' });
      return lease?.leaseId === heartbeat[1] ? send(200, { lease }) : send(409, { error: 'watcher-lease-lost' });
    }
    const release = path.match(/^\/api\/operator\/watcher\/lease\/([^/]+)$/);
    if (release && method === 'DELETE') {
      if (lease?.leaseId === release[1]) lease = null;
      res.writeHead(204); res.end(); return;
    }
    if (method === 'GET' && path === '/api/operator/batch-triage')
      return send(200, { generatedAtUtc: '2026-11-05T10:00:00Z', pendingPushAlertMinutes: 3, projects: [{
        project: 'Demo App', batchGateEnabled: true, plan: 'wait', flights: [], members: [],
        redMembers: [], isolatingMembers: [], pendingPushes: [] }] });
    if (method === 'GET' && path === '/api/operator/backups')
      return send(200, { state: 'failing', running: false, lastGoodAgeHours: 13,
        lastGood: { id: 'studio-backup-20261105T000000Z-abc123', createdAt: '2026-11-05T00:00:00+00:00', sizeBytes: 1024 },
        lastVerification: { at: '2026-11-05T00:05:00+00:00', outcome: 'verified' },
        offHost: { kind: 'sftp', state: 'current', listing: { state: 'not-listable', archiveCount: 0, notInCatalog: [] } },
        lastRestore: { backupId: 'studio-backup-20261104T000000Z-def456', archiveCreatedAt: '2026-11-04T00:00:00+00:00',
          restoredAt: '2026-11-04T09:00:00+00:00', restoredBy: 'owner@host-b' },
        warnings: [{ code: 'backup-stale', severity: 'danger', message: 'The newest good backup is 13 hours old.' }] });
    // AGT-4781: runner identities, the hosts read, the central load threshold and re-probes.
    if (hosts && method === 'GET' && path === '/api/clients') return send(200, hosts.clients);
    if (hosts && method === 'GET' && path === '/api/operator/coding-capacity') return send(200, hosts.capacity);
    if (hosts && method === 'GET' && path === '/api/operator/hosts')
      return hosts.registry ? send(200, hosts.registry) : send(404, { error: 'not-found' });
    const runnerCapacity = path.match(/^\/api\/clients\/([^/]+)\/runner-capacity$/);
    if (hosts && runnerCapacity && method === 'PUT') {
      if (hosts.forbidCapacity) return send(403, { error: 'permission-denied', message: 'workspace.settings.write is required.' });
      const identity = hosts.clients.find(item => item.id === decodeURIComponent(runnerCapacity[1]));
      if (!identity) return send(404, { error: 'client-not-found-or-retired' });
      identity.runnerClaimMaxLoadPerCore = body?.clearClaimMaxLoadPerCore ? null : body?.claimMaxLoadPerCore;
      return send(200, identity);
    }
    const reprobe = path.match(/^\/api\/clients\/([^/]+)\/capabilities\/reprobe$/);
    if (hosts && reprobe && method === 'POST') {
      const role = hosts.registry?.runners.find(item => item.runnerId === decodeURIComponent(reprobe[1]));
      if (!role) return send(404, { error: 'runner-not-registered' });
      return (role.registered ?? []).includes(body?.capability)
        ? send(202, { runnerId: role.runnerId, capability: body.capability, requested: true })
        : send(400, { error: 'unknown-capability' });
    }
    if (method === 'POST' && /^\/api\/clients\/[^/]+\/(drain|resume)$/.test(path))
      return send(200, { id: decodeURIComponent(path.split('/')[3]) });
    if (method === 'GET' && /^\/api\/clients\/[^/]+\/drain-status$/.test(path))
      return send(200, { clientId: decodeURIComponent(path.split('/')[3]), draining: true, drained: false,
        reportedActiveSlots: 1, running: [{ kind: 'review', attemptId: 'review-1', taskKey: 'DEMO-4',
          acquiredAt: '2026-11-05T10:00:00Z' }],
        codingPause: hosts?.clients.find(item => item.id === decodeURIComponent(path.split('/')[3]))?.codingPause ?? null });
    if (method === 'GET' && path === '/api/operator/capacity')
      return send(200, { quota: [], activeFallbacks: [], waitingCards: [], modelRoutingPins: [] });
    // AGT-4780: the dispatch scenario behind queue, claims and why without a key.
    if (dispatch && method === 'GET' && path === '/api/tasks/ready-queue') {
      const project = url.searchParams.get('project');
      return send(200, { cards: dispatch.ready.filter(item => !project || item.project === project)
        .map((item, index) => ({ position: index + 1, projectPosition: index + 1, ...item })) });
    }
    if (dispatch && method === 'GET' && path === '/api/operator/coding-capacity') return send(200, dispatch.capacity);
    if (dispatch && method === 'GET' && path === '/api/operator/claim-decisions') {
      if (!dispatch.decisions) return send(404, { error: 'not-found' });
      const same = (left, right) => String(left ?? '').toLowerCase() === String(right ?? '').toLowerCase();
      const runner = url.searchParams.get('runner');
      const key = url.searchParams.get('card');
      const since = url.searchParams.get('sinceSeconds');
      const from = since === null ? null : Date.parse(dispatch.now) - Number(since) * 1000;
      const decisions = dispatch.decisions
        .filter(item => from === null || Date.parse(item.lastAtUtc) >= from)
        .filter(item => !runner || (!item.runnerName && !item.runnerId) || same(item.runnerName, runner) || same(item.runnerId, runner))
        .filter(item => !key || same(item.taskKey, key) || (item.causes ?? []).some(cause => same(cause.taskKey, key)))
        .sort((left, right) => Date.parse(left.lastAtUtc) - Date.parse(right.lastAtUtc));
      return send(200, { observedAtUtc: dispatch.now, retentionMinutes: 60, capacityPerRunner: 500, truncated: false, decisions });
    }
    if (method === 'GET' && path === '/api/security/posture')
      return send(200, { generatedAt: '2026-11-09T12:00:00Z',
        summary: { total: 2, critical: 1, high: 0, medium: 1, low: 0, info: 0, actionSoon: 1 },
        findings: [
          { id: 'second-factor:u1', rank: 1, score: 95, severity: 'critical', area: 'second-factor', title: 'Owner has no second factor',
            detail: 'Enroll TOTP or a passkey.', actionSoon: true, dueAt: null, subject: 'owner' },
          { id: 'credentials:token:t1:no-expiry', rank: 2, score: 50, severity: 'medium', area: 'credentials', title: 'API token ci never expires',
            detail: 'Replace it with one that expires.', actionSoon: false, dueAt: null, subject: 'ci' },
        ] });
    if (method === 'GET' && path === '/api/model-selection/policy')
      return send(200, { consumers: { review: { primary: { cli: 'codex', model: 'demo-model' } } } });
    if (method === 'POST' && /^\/api\/projects\/[^/]+\/operator-admission\/route-change\/requests$/.test(path))
      return send(200, {
        request: { id: 'preview-1', target: body.target, expiresAt: '2026-11-28T00:00:00Z',
          route: { cli: body.cli, model: body.model, thinking: body.thinking, pin: body.pin },
          host: { name: body.host } },
        applyDigest: 'frozen-request-digest',
      });

    // AGT-4746: a direct step route change answers its undo id and each step's previous route.
    if (method === 'POST' && /^\/api\/projects\/[^/]+\/step-routes$/.test(path))
      return send(200, { id: body.dryRun ? null : 'sr-0123456789ab', dryRun: Boolean(body.dryRun), modelAcceptanceWarnings: [],
        route: { cli: body.cliType, model: body.model, thinking: body.thinkingLevel, pin: body.pinMode },
        steps: (body.steps ?? []).map(stepId => ({ pipelineType: 'task', stepId,
          before: { cliType: null, model: null, thinkingLevel: null, pinMode: 'preference' },
          after: { cliType: body.cliType, model: body.model, thinkingLevel: body.thinkingLevel, pinMode: body.pinMode } })) });

    if (method === 'GET' && /^\/api\/operator\/preflight\/(restart|deploy)$/.test(path))
      return preflightBlockers.length
        ? send(409, { operation: path.split('/').pop(), allowed: false, blockers: preflightBlockers })
        : send(200, { operation: path.split('/').pop(), allowed: true, blockers: [] });
    // AGT-4760: the lift waits for the Owner; an operator token alone opens an approval request (level click, AGT-4747).
    if (method === 'POST' && /^\/api\/projects\/[^/]+\/develop-check\/lift-environment-stop$/.test(path))
      return req.headers['x-operator-approval'] === 'approval-1'
        ? send(200, { runId: body?.runId ?? 'red-run-1', tipSha: '2bc014b2'.padEnd(40, '0'), actor: 'operator-agent',
            reason: body?.reason, approvedBy: 'owner-1', approvalId: 'approval-1', resolvedIncidents: ['962d4bf10feb910b'] })
        : send(403, { error: 'approval-required', approvalId: 'approval-1', operation: 'post-merge.stop-lift', level: 'click',
            levelSwitch: 'Settings > Access > Confirmation levels',
            link: 'https://studio.example/#/workspace/settings/access?approval=approval-1',
            message: "'post-merge.stop-lift' is at confirmation level click (Settings > Access > Confirmation levels). The Owner decides approval request approval-1 in Studio." });
    // AGT-4747: the requesting principal reads its own approval while it waits.
    const ownApproval = path.match(/^\/api\/operator\/approvals\/([^/]+)$/);
    if (method === 'GET' && ownApproval) {
      const id = decodeURIComponent(ownApproval[1]);
      const state = approvalStates.get(id) ?? 'approved';
      return send(200, { id, operation: 'post-merge.stop-lift', level: 'click', state, decisionNote: state === 'rejected' ? 'Not tonight' : null,
        link: `https://studio.example/#/workspace/settings/access?approval=${id}` });
    }
    if (method === 'GET' && path === '/api/operator/access')
      return send(200, { actor: 'service-account:demo', kind: 'api-token', delegatedBy: 'human:owner-1',
        roles: [{ role: 'operator-agent', scope: 'project', project: 'Demo App' }],
        levels: [
          { operation: 'card.archive', level: 'free' }, { operation: 'card.accept', level: 'free' },
          { operation: 'card.accept-override', level: 'click' }, { operation: 'card.archive-override', level: 'click' },
          { operation: 'gate.bypass', level: 'second-factor' }, { operation: 'data.delete', level: 'second-factor' },
        ],
        switch: 'Settings > Access > Confirmation levels' });
    if (method === 'POST' && /^\/api\/projects\/[^/]+\/develop-check\/fresh-run$/.test(path))
      return send(200, { tipSha: '2bc014b2'.padEnd(40, '0'), requestedBy: 'operator-agent', reason: body?.reason });
    if (method === 'POST' && path === '/api/operator/deploy/integration-switch-window')
      return send(200, { gateBusy: true });
    if (method === 'POST' && path === '/api/operator/deploy/plan')
      return send(200, { createdAtUtc: '2026-11-05T10:00:00Z', expiresAtUtc: '2026-11-05T10:30:00Z',
        targetVersion: body?.targetVersion, steps: [
          { order: 1, kind: 'drain' }, { order: 2, kind: 'task-server' }, { order: 3, kind: 'readiness' },
          { order: 4, kind: 'engine' }, { order: 5, kind: 'hosts' }] });
    if (method === 'POST' && path === '/api/operator/log') {
      const entry = { cursor: log.length + 1, ...body };
      log.push(entry);
      return send(200, entry);
    }
    if (method === 'GET' && path === '/api/operator/log')
      return send(200, { entries: log, cursor: log.length });
    if (goalRoutes(goalState, method, path, body, send)) return;
    const article = path.match(/^\/api\/magazine\/([^/]+)\/([^/]+)$/);
    if (article) return magazine(req, method, decodeURIComponent(article[1]), decodeURIComponent(article[2]), body, send);
    if (method === 'POST' && /^\/api\/projects\/[^/]+\/batch-gate\/members\/[^/]+\/eject$/.test(path))
      return send(202, { accepted: true });
    // The live create route answers { id, routing } and no key (TaskCrudEndpoints.CreateTask, AGT-4734);
    // the card detail of that id carries the key.
    if (method === 'POST' && (path === '/api/tasks' || path === '/api/tasks/')) {
      const id = `demo-created-${++created}`;
      const entry = { card: card(`DEMO-${89 + created}`, { id, title: body?.title, state: body?.targetState,
        creationSource: body?.creationSource, createdAt: new Date().toISOString() }) };
      cards[id] = entry;
      cards[entry.card.key] = entry;
      return send(200, { id, routing: null });
    }
    // AGT-4782: the attempt authority's record of a card; a card without one has no attempts.
    const attempts = path.match(/^\/api\/attempts\/tasks\/([^/]+)$/);
    if (method === 'GET' && attempts) {
      const name = decodeURIComponent(attempts[1]);
      // A legacy card files its record under another key (attemptsKey).
      const entry = Object.values(cards).find(item => item.attempts && (item.attemptsKey ?? item.card.key) === name);
      return send(200, entry?.attempts ?? { taskKey: name, authorityEpoch: 1, currentRunAttempt: null, currentReviewSubject: null,
        currentReviewAttempt: null, runAttempts: [], reviewAttempts: [], legacyTask: true });
    }
    if (cardMatch) {
      const entry = cards[decodeURIComponent(cardMatch[1])];
      const rest = cardMatch[2] ?? '';
      if (!entry) return send(404, { error: 'not-found' });
      if (method === 'GET' && rest === '' && entry.warming > 0) {
        entry.warming -= 1;
        return send(202, { state: 'warming', reason: 'task-index-warming' });
      }
      if (method === 'GET' && rest === '') {
        Object.assign(entry.card, entry.detailReads?.shift());
        return send(200, { info: entry.card, promptMarkdown: entry.brief ?? '' });
      }
      if (method === 'GET' && rest === '/review-projection') return send(200, entry.projection ?? reviewProjection({ attempts: [] }));
      if (method === 'POST' && rest === '/attention')
        return send(200, { lease: { holder: 'service-account:demo' }, revision: `"r${revision}"` });
      if (req.headers['if-match'] !== `"r${revision}"`) return send(412, { error: 'stale-card-revision' });
      revision += 1;
      if (method === 'POST' && rest === '/move' && body?.targetState === '6-completed' && entry.contentGap)
        return send(409, { error: 'Completion refused: no content verdict (requirement-fit).', code: 'completion-content-gap' });
      if (method === 'POST' && rest === '/move' && body?.targetState === '7-archive' && entry.archiveNeedsOwner)
        return send(409, { error: 'archive-needs-owner', requested: true,
          message: `${entry.card.key ?? 'The card'} has delivered work that is not in the integration branch (pending).` });
      if (method === 'POST' && rest === '/move') { entry.card.state = body?.targetState; return send(200, entry.moveNotice ? { message: entry.moveNotice } : { moved: true }); }
      if (method === 'POST' && rest === '/continue')
        return send(202, { status: 'queued', base: { ref: 'refs/heads/agent-studio/results/run_demo/fence-1/abc', sha: 'b'.repeat(40), source: 'latest-result' } });
      if (method === 'PUT' && rest === '/title') { entry.card.title = body?.title; return send(200, { title: body?.title }); }
      // AGT-4782: the same refusals as Studio: a local CLI run blocks the brief, the summary and a park.
      const running = () => entry.liveRuns > 0 ? (entry.liveRuns -= 1, true) : false;
      if (method === 'PUT' && rest === '/files/prompt.md') {
        if (running()) return send(409, { message: 'Cannot edit while the CLI is running for this task - stop it first.' });
        entry.brief = body?.content; return send(200, {});
      }
      if (method === 'PUT' && rest === '/short-version') {
        entry.card.shortVersion = body.shortVersion;
        return send(200, { shortVersion: body.shortVersion });
      }
      if (method === 'PUT' && rest === '/summary') {
        if (running()) return send(409, { error: 'task-running', message: 'Stop the run before editing the summary.' });
        entry.card.summary = body?.summary; return send(200, { summary: body?.summary, revision: `"r${revision}"` });
      }
      if (method === 'POST' && rest === '/stop') { entry.stopped = true; return send(202, { state: 'stop-requested' }); }
      if (method === 'POST' && rest === '/park') {
        if (running()) return send(409, { error: 'run-live', message: 'The card has a live run; stop it before parking.' });
        entry.card.operatorPark = { reason: body?.reason, parkedAt: '2026-12-07T10:00:00Z', parkedBy: 'service-account:demo' };
        return send(200, { state: entry.card.state, operatorPark: entry.card.operatorPark, revision: `"r${revision}"` });
      }
      // AGT-5029: the exclusive mark, as Studio answers it.
      if (method === 'PUT' && rest === '/exclusive') {
        if (typeof body?.exclusive !== 'boolean') return send(400, { error: 'exclusive-required' });
        if (body.exclusive && !body.reason) return send(400, { error: 'exclusive-reason-required' });
        const before = entry.card.exclusive ?? null;
        entry.card.exclusive = body.exclusive ? { reason: body.reason, at: '2026-12-13T10:00:00Z', by: 'service-account:demo' } : null;
        return send(200, { key: entry.card.key, state: entry.card.state, exclusive: entry.card.exclusive,
          changed: body.exclusive ? before?.reason !== body.reason : before !== null, revision: `"r${revision}"` });
      }
      // AGT-5422: the improvement of a card, as Studio answers it.
      if (method === 'PUT' && rest === '/improvement') {
        if (body?.lossKey !== 'coding.build')
          return send(400, { error: `Unknown lossKey '${body?.lossKey}'. Known keys: coding.build.`, knownKeys: ['coding.build'] });
        entry.card.improvement = { ...body, startMinutesPerCard: 29.4, startDay: '2026-12-27', effect: null };
        return send(200, { improvement: entry.card.improvement });
      }
      if (method === 'DELETE' && rest === '/improvement') {
        entry.card.improvement = null;
        return send(200, { improvement: null });
      }
      if (method === 'POST' && rest === '/unpark') {
        const wasParked = Boolean(entry.card.operatorPark);
        entry.card.operatorPark = null;
        return send(200, { state: entry.card.state, wasParked, revision: `"r${revision}"` });
      }
      if (method === 'DELETE' && rest === '') {
        if (entry.deleteRefusal) return send(409, { error: 'card-delete-protected', message: entry.deleteRefusal });
        delete cards[decodeURIComponent(cardMatch[1])];
        res.writeHead(200); res.end(); return;
      }
    }
    return send(404, { error: 'not-found' });
  }

  function magazine(req, method, scope, slug, body, send) {
    if (!/^(installation|(workspace|project):[A-Za-z0-9._-]+)$/.test(scope))
      return send(400, { error: 'magazine-scope-invalid' });
    if (scope === 'project:FOREIGN') return send(403, { error: 'project-scope-denied' });
    const key = `${scope}/${slug}`;
    const existing = articles.get(key);
    if (method === 'GET') {
      if (!existing) return send(404, { error: 'magazine-article-not-found' });
      const latest = existing.at(-1);
      send(200, { ...latest, currentRevision: latest.revision });
      if (articleRaces.delete(key)) existing.push({ ...latest, revision: latest.revision + 1 });
      return;
    }
    if (method !== 'PUT') return send(405, { error: 'method-not-allowed' });
    if (Buffer.byteLength(body?.body ?? '', 'utf8') > 256 * 1024) return send(413, { error: 'magazine-body-too-large' });
    const header = req.headers['if-match'];
    const expected = header === undefined ? null : Number(String(header).replace(/^W\//, '').replace(/"/g, ''));
    const current = existing?.at(-1).revision ?? 0;
    if (existing && expected === null) return send(428, { error: 'if-match-required', currentRevision: current });
    if (expected !== null && expected !== current)
      return send(409, { error: 'revision-conflict', message: `Revision ${expected} is stale; the current revision is ${current}.`, currentRevision: current });
    const next = { scope, slug, revision: current + 1, ...body };
    articles.set(key, [...(existing ?? []), next]);
    return send(existing ? 200 : 201, { ...next, currentRevision: next.revision });
  }

  function writeEvent(res, event) {
    res.write(`id: ${event.cursor}\nevent: ${event.type}\ndata: ${JSON.stringify(event)}\n\n`);
  }

  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  return {
    url: `http://127.0.0.1:${server.address().port}`,
    requests,
    approvalStates,
    articles,
    articleRaces,
    goals: goalState,
    get lease() { return lease; },
    heartbeats,
    publish(type, overrides = {}) {
      const event = { id: `evt-${events.length + 1}`, cursor: String(events.length + 1), type,
        project: 'Demo App', cardKey: 'DEMO-1', reason: `Reason for ${type}`, suggestedOperations: [],
        evidence: [], ...overrides };
      events.push(event);
      for (const stream of streams) writeEvent(stream, event);
      return event;
    },
    get openStreams() { return streams.size; },
    close: () => new Promise(resolve => {
      for (const stream of streams) stream.destroy();
      server.closeAllConnections?.();
      server.close(() => resolve());
    }),
  };
}

function safeJson(text) {
  try { return JSON.parse(text); } catch { return text; }
}
