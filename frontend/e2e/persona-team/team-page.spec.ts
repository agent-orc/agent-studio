import { expect, test, type Page, type Route } from '@playwright/test';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { setTheme } from '../helpers/theme';
import type { InstallationCost, InstallationDetail, InstallationRole } from '../../src/app/features/persona-team/installation-team/installation-team.model';

const resultDir = process.env.JOB_RESULTS_DIR || 'test-results/persona-team';
const project = { sourceType: 'local-folder', id: 'PROJ-002', displayName: 'Demo Project', shortCode: 'DEMO',
  workspaceId: 'ws-demo', color: null, cliDefault: null, modelDefault: null, sortOrder: 0,
  storageLocation: '/tmp/demo-project', repositoryPath: null, rootPath: null, repositoryUrl: null,
  urls: [], archived: false, createdAt: '2026-11-10T00:00:00Z' };
const workspace = { id: 'ws-demo', displayName: 'Demo workspace', sortOrder: 0, isDefault: true,
  color: null, createdAt: '2026-11-10T00:00:00Z', projects: [project] };
const stamp = new Date().toISOString();
const attributes = { focus: { audits: 60, backups: 40 }, autonomy: 'A1', riskAppetite: 'low', thoroughness: 3, signalThreshold: 40 };
const makeEntry = (id: string, title: string, roleId: string, allowance: number) => ({ id, title,
  aspect: roleId, kind: 'persona', revision: '1', adoptableRevision: null,
  descriptor: { charter: `Review ${roleId} evidence.`, cadence: { report: 'P1D' }, budget: { tokensPerWeek: allowance }, attributes },
  activation: { personaId: id, roleId, state: 'active', descriptorRevision: '1', activationRevision: 1, attributes,
    allowance: { tokensPerWeek: allowance }, history: [{ at: stamp, action: 'activate', state: 'active', descriptorRevision: '1' }] } });
const baseItem = { personaId: 'mira', roleId: 'security', createdAtUtc: stamp, impact: 4, urgency: 3, confidence: .8, floor: 0 };
const initialItems = () => [
  { ...baseItem, id: 'item-critical', kind: 'finding', title: 'Backup gap', body: 'No scheduled off-host backup was found.',
    importance: 97, state: 'open', impact: 5, urgency: 5, confidence: .94, floor: 95 },
  { ...baseItem, id: 'item-token', kind: 'finding', title: 'Token nearing expiry', body: 'The deploy token expires in 9 days.',
    importance: 54, state: 'open' },
  { ...baseItem, id: 'prop-deferred', kind: 'proposal', title: 'Rotate the deploy token monthly',
    body: 'Add a monthly rotation step to the deploy runbook.', importance: 48, state: 'deferred',
    deferredUntilUtc: new Date(Date.now() + 7 * 86_400_000).toISOString(), dossierKey: 'AGT-3573', dossierSection: 'operations' },
  { ...baseItem, id: 'prop-draft', kind: 'proposal', title: 'Add an off-host backup check',
    body: 'Schedule a daily check that the latest backup left the host.', importance: 62, state: 'draft',
    dossierKey: 'AGT-3573', dossierSection: 'operations' },
];
const issue = {
  id: 'weekly-2026-11-09', workspaceId: 'ws-demo', kind: 'weekly', masthead: 'Studio Weekly',
  coverageLine: '2 personas reported · 2 items', periodStart: '2026-11-09', periodEnd: '2026-11-15',
  strapTotal: 2, lead: { id: 'pit_1', title: 'Backup gap', persona: 'Mira', role: 'Operations warden', importance: 97,
    teaser: null, recommendedOption: null, deadlineUtc: null }, leadParagraph: 'The backup is missing [pit_1].',
  sideStories: [{ id: 'pit_2', title: 'Credential expiry', persona: 'Aster', role: 'Security officer', importance: 95,
    teaser: 'Rotate the credential [pit_2].', recommendedOption: null, deadlineUtc: null }],
  decisionsNeeded: [], operationsWatch: Array.from({ length: 15 }, (_, index) => ({ id: `fact-${index}`, group: index < 8 ? 'Backups' : 'Security posture',
    label: `Fact ${index + 1}`, state: index === 0 ? 'finding' : 'passing', importance: index === 0 ? 97 : 20, itemCount: index === 0 ? 1 : 0 })),
  sections: [{ roleId: 'operations', role: 'Operations', count: 1, stories: [{ id: 'pit_1', title: 'Backup gap', persona: 'Mira', role: 'Operations warden', importance: 97, teaser: null }] },
    { roleId: 'security', role: 'Security', count: 1, stories: [{ id: 'pit_2', title: 'Credential expiry', persona: 'Aster', role: 'Security officer', importance: 95, teaser: null }] }],
  trends: [], corrections: [], colophon: [], editorSkipped: false,
  reviewMonth: '2026-10', monthlyReview: [{ personaId: 'mira', persona: 'Mira', roleId: 'security',
    value: { weightedAcceptedPer100kTokens: 112.5, costPerAcceptedUsd: .12, noisePercent: 20,
      misses: [{ name: 'Credential incident', url: '#/tasks/INC-1' }], useful: 3, notUseful: 1,
      suggestions: [{ reason: 'Review scope or focus.' }] } }],
  articles: [{ scope: 'workspace:ws-demo', slug: 'operations-brief', revision: 2, title: 'Operations brief',
    summary: 'Backup status.', persona: 'Mira', personaId: 'mira', role: 'Operations warden' }],
};
const priorIssue = { ...issue, id: 'weekly-2026-11-02', masthead: 'Studio Weekly 44',
  periodStart: '2026-11-02', periodEnd: '2026-11-08' };
const deck = { id: 'weekly-2026-11-09', workspaceId: 'ws-demo', kind: 'weekly', audience: 'owner',
  issueIds: ['weekly-2026-11-09'], slides: [
    { id: 'slide-1', layout: 'title', title: 'Weekly review', speakerNotes: null,
      blocks: [{ kind: 'item', label: 'Backup gap', itemId: 'pit_1', issueId: 'weekly-2026-11-09', sourceField: 'importance', value: '97', role: 'Operations warden' }] },
    { id: 'slide-2', layout: 'ranked-list', title: 'Priority items', speakerNotes: null,
      blocks: [{ kind: 'item', label: 'Credential expiry', itemId: 'pit_2', issueId: 'weekly-2026-11-09', sourceField: 'importance', value: '95', role: 'Security officer' }] },
  ] };
const exportFixture = join(resultDir, 'weekly-rendered.html');
const exportedHtml = existsSync(exportFixture) ? readFileSync(exportFixture, 'utf8') :
  '<!doctype html><html><head><meta charset="utf-8"><style data-article-template="v2">:root{color-scheme:light;background:white;color:black}@media(prefers-color-scheme:dark){:root{color-scheme:dark;background:#222;color:white}}@media print{@page{size:A4}body{background:white;color:black}}</style></head><body><h1>Studio Weekly</h1><h2>Backup gap</h2><p>97</p></body></html>';

interface Fixture { releaseStop(): void; releaseDecision(): void; decisions: { itemId: string; outcome: string }[] }

async function setup(page: Page, options: { failStop?: boolean; holdDecision?: boolean; inactivePersonas?: Set<string>; owner?: boolean } = {}): Promise<Fixture> {
  await page.route(url => url.pathname === '/healthz', route => route.fulfill({ status: 200, contentType: 'text/plain', body: 'Healthy' }));
  let items = initialItems();
  let ratings: { reportId: string; rating: string }[] = [];
  let releaseStop: (() => void) | undefined;
  let releaseDecision: (() => void) | undefined;
  const decisions: { itemId: string; outcome: string }[] = [];
  // A connected hub keeps the offline guard from blocking the page's POSTs.
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'team-mock', connectionToken: 'team-mock',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }] } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send('{}\u001e');
    });
  });
  // Hermetic fallback for the shell's background polls; the page routes below take precedence.
  await page.context().route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname;
    const json = (body: unknown) => route.fulfill({ json: body });
    if (path === '/api/auth/iam/operator-agents') return json([]);
    if (path === '/api/v1/studio/auth/status') return json({ profile: 'local', bootstrapRequired: false, authenticated: true, user: options.owner ? { id: 'owner', role: 'owner', displayName: 'Studio Owner' } : null });
    if (path === '/api/v1/management/remote-hosts' || path === '/api/deploy/run-hosts' || path.startsWith('/api/bus/')) return json([]);
    if (/\/api\/(tags|clients|watch-paths)\/?$/.test(path) || /\/api\/(?:tasks|jobs)$/.test(path)) return json([]);
    if (path.startsWith('/api/v1/management/') && !path.endsWith('/credential-inventory')) return json([]);
    if (path.endsWith('/runner/status')) return json({ projects: {} });
    if (path === '/api/usage/cockpit') return json({ workspaceId: 'ws-demo', clis: [], cost: null });
    if (path === '/api/cli/usage') return json({ at: stamp, sessions: [] });
    if (path.endsWith('/cli/quota')) return json({ at: stamp, ttlSeconds: 600, snapshots: [] });
    if (path.startsWith('/api/tasks/archive')) return json({ items: [], total: 0, offset: 0, limit: 0 });
    if (path.endsWith('/quota/admission')) return json({ workspaceId: 'ws-demo', projects: [],
      workspace: { projectId: null, project: null, status: 'ok', message: null, overrideActive: false,
        codingAllowed: true, hostingAllowed: true, limited: false } });
    return json({});
  });
  await page.route(url => ['/api/v1/workspaces', '/api/workspaces'].includes(url.pathname), route => route.fulfill({ json: [workspace] }));
  await page.route(url => url.pathname === '/api/v1/projects', route => route.fulfill({ json: [project] }));
  await page.route('**/api/v1/studio/board*', route => route.fulfill({ json: { backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], codeNotComplete: [], review: [], autoReview: [], humanReview: [], escalated: [], completed: [], archive: [], gitStateAt: null, stale: false } }));
  await page.route('**/api/workspaces/ws-demo/personas**', (route: Route) => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith('/issues/weekly-2026-11-09/export')) return route.fulfill({ contentType: 'text/html', body: exportedHtml });
    if (path.endsWith('/decks')) return route.fulfill({ json: [deck] });
    if (path.endsWith('/decks/weekly-2026-11-09/export')) return route.fulfill({ contentType: 'text/html', body: '<html><body>Weekly review</body></html>' });
    if (path.endsWith('/issues')) return route.fulfill({ json: [issue, priorIssue] });
    if (path.endsWith('/sheet')) return route.fulfill({ json: { experience: 72.4, rank: 'Member',
      eligibility: 'Rank does not change grants or allowance',
      value: { weightedAcceptedPer100kTokens: 112.5, costPerAcceptedUsd: .12,
        teamMedianWeightedPer100kTokens: 80, teamMedianCostPerAcceptedUsd: .1,
        noisePercent: 20, noiseNumerator: 1, raised: 5, useful: ratings.length, notUseful: 0,
        misses: [{ name: 'Credential incident', source: 'card', sourceId: 'INC-1', url: '#/tasks/INC-1', importance: 90 }],
        outcomes: [{ itemId: 'prop-1', taskKey: 'AGT-10', title: 'Fix backup', outcome: 'completed', url: '#/tasks/AGT-10' }],
        suggestions: [{ kind: 'focus', reason: 'Review scope or focus.' }], showRevisionComparison: true },
      windows: [{ window: '30 days', activationRevision: null, raised: 6, accepted: 4, rejected: 2,
        duplicate: 0, open: 0, acceptance: { numerator: 4, denominator: 6, percent: 66.7 },
        cards: { promoted: 1, completed: 0, open: 1, rejectedInReview: 0, archivedWithoutDelivery: 0 },
        tokens: 1200, pricedCostUsd: .493824, unknownPriceSessions: 0, costPerAcceptedUsd: .123456,
        medianResponseHours: 1.2, p90ResponseHours: 2.8,
        punctuality: { numerator: 5, denominator: 6, percent: 83.3 }, calibration: 4, misses: 0,
        tooFewDecisions: false }], revisions: [
          { window: 'lifetime', activationRevision: 1, raised: 3, accepted: 2, rejected: 1,
            duplicate: 0, open: 0, tokens: 600, acceptance: { numerator: 2, denominator: 3, percent: null },
            cards: { promoted: 0, completed: 0, open: 0, rejectedInReview: 0, archivedWithoutDelivery: 0 },
            pricedCostUsd: .17, unknownPriceSessions: 1, costPerAcceptedUsd: null,
            medianResponseHours: 1.2, p90ResponseHours: 2.8,
            punctuality: { numerator: 2, denominator: 3, percent: null }, calibration: 4, misses: 0,
            tooFewDecisions: true },
          { window: 'lifetime', activationRevision: 2, raised: 3, accepted: 2, rejected: 1,
            duplicate: 0, open: 0, tokens: 600, acceptance: { numerator: 2, denominator: 3, percent: null },
            cards: { promoted: 1, completed: 0, open: 1, rejectedInReview: 0, archivedWithoutDelivery: 0 },
            pricedCostUsd: .17, unknownPriceSessions: 0, costPerAcceptedUsd: null,
            medianResponseHours: 1.1, p90ResponseHours: 2.5,
            punctuality: { numerator: 3, denominator: 3, percent: null }, calibration: null, misses: 0,
            tooFewDecisions: true },
          { window: 'lifetime', activationRevision: null, raised: 5, accepted: 0, rejected: 5,
            duplicate: 0, open: 0, tokens: 0, acceptance: { numerator: 0, denominator: 5, percent: 0 },
            cards: { promoted: 0, completed: 0, open: 0, rejectedInReview: 0, archivedWithoutDelivery: 0 },
            pricedCostUsd: 0, unknownPriceSessions: 0, costPerAcceptedUsd: null,
            medianResponseHours: null, p90ResponseHours: null,
            punctuality: { numerator: 0, denominator: 5, percent: 0 }, calibration: null, misses: 2,
            tooFewDecisions: false }] } });
    if (path.endsWith('/attributes') && route.request().method() === 'PUT') return route.fulfill({ json: {} });
    if (path.endsWith('/reports/ratings')) return route.fulfill({ json: ratings });
    if (path.endsWith('/reports/r1/rating') && route.request().method() === 'POST') {
      if (!ratings.length) ratings = [{ reportId: 'r1', rating: (route.request().postDataJSON() as { rating: string }).rating }];
      return route.fulfill({ json: ratings[0] });
    }
    if (path.endsWith('/budget')) return route.fulfill({ json: { poolTokens: 400, usedTokens: 80, startUtc: stamp,
      endUtc: stamp, personas: { mira: { allowanceTokens: 100, usedTokens: 30 }, aster: { allowanceTokens: 150, usedTokens: 50 } } } });
    if (path.endsWith('/items')) return route.fulfill({ json: items });
    if (path.endsWith('/reports')) return route.fulfill({ json: [
      { id: 'r0', personaId: 'mira', publishedAtUtc: new Date(Date.parse(stamp) - 3_600_000).toISOString(),
        state: 'stub', template: 'security-v1', reason: 'workspace-quota-warning',
        openItems: [{ itemId: 'prior', title: 'Prior finding', importance: 70 }], sourcesRead: [],
        sourcesMissing: ['cadence'], tokensUsed: 0, sessionsUsed: 0 },
      { id: 'r1', personaId: 'mira', publishedAtUtc: stamp, state: 'published', template: 'security-v1',
        reason: 'completed', openItems: [{ itemId: 'item-critical', title: 'Backup gap', importance: 97,
          body: 'No scheduled off-host backup was found.' }], sourcesRead: ['audit'], sourcesMissing: [],
        tokensUsed: 30, sessionsUsed: 1 },
    ] });
    const decision = path.match(/\/items\/([^/]+)\/decision$/);
    if (decision) {
      const outcome = (route.request().postDataJSON() as { outcome: string }).outcome;
      decisions.push({ itemId: decision[1], outcome });
      const answer = () => {
        items = items.map(item => item.id === decision[1] ? { ...item, state: outcome } : item);
        void route.fulfill({ json: items.find(item => item.id === decision[1]) });
      };
      if (options.holdDecision) { releaseDecision = answer; return; }
      return answer();
    }
    if (path.endsWith('/stop-all')) return new Promise<void>(resolve => {
      releaseStop = () => { void route.fulfill({ status: options.failStop ? 500 : 200, json: options.failStop ? { error: 'test' } : {} }).then(resolve); };
    });
    return route.fulfill({ json: { workspaceId: 'ws-demo', personas: [
      makeEntry('mira', 'Mira', 'security', 100), makeEntry('aster', 'Aster', 'security', 150)]
      .map(entry => options.inactivePersonas?.has(entry.id) ? { ...entry, activation: { ...entry.activation, state: 'inactive' } } : entry) } });
  });
  await page.goto('/#/workspace/team', { waitUntil: 'domcontentloaded', timeout: 60_000 });
  await expect(page.getByTestId('team-card-mira')).toBeVisible({ timeout: 60_000 });
  return { releaseStop: () => releaseStop?.(), releaseDecision: () => releaseDecision?.(), decisions };
}

async function mockAssignmentFlow(page: Page): Promise<() => number> {
  const base = '/api/personas/installation/assignments';
  const roles = [{ id: 'cost-controller', title: 'Cost controller', areas: ['model.watch'], state: 'shadow' }];
  let confirmationRequests = 0;
  let preview: { id: string; revision: number; draft: Record<string, unknown> } | undefined;
  await page.route(url => url.pathname.startsWith(base), route => {
    const path = new URL(route.request().url()).pathname;
    if (path === base) return route.fulfill({ json: { roles, assignments: [], model: 'gpt-6.2-sol', thinking: 'medium' } });
    if (path === base + '/preview') {
      const request = route.request().postDataJSON();
      preview = { id: 'exact-draft', revision: 1, draft: {
        ...request, actionClass: 'research', costCapUsd: 1, dueAtUtc: request.dueAt, earliestAtUtc: request.dueAt,
      } };
      return route.fulfill({ json: preview });
    }
    expect(path).toBe(base + '/confirm/exact-draft');
    confirmationRequests++;
    return route.fulfill({ json: {
      id: 'assignment-test', state: 'active', nextDueUtc: preview!.draft['dueAtUtc'],
      revisions: [{ preview, requester: 'owner', confirmedAtUtc: stamp }], occurrences: [],
    } });
  });
  return () => confirmationRequests;
}

test('Owner previews exact installation research before it enters assignment history', async ({ page }) => {
  test.setTimeout(150_000);
  await setup(page, { owner: true });
  const confirmationRequests = await mockAssignmentFlow(page);
  const panel = page.getByRole('region', { name: 'Installation assignments' });
  await panel.getByRole('button', { name: 'Assignments', exact: true }).click();
  await expect(panel).toContainText('Automated execution is unavailable.');
  await panel.getByRole('combobox', { name: 'Persona', exact: true }).selectOption('cost-controller');
  await panel.getByRole('combobox', { name: 'Fact scope' }).selectOption('model.watch');
  await panel.getByLabel('Deliverable', { exact: true }).fill('Compare the cost and quality of the Codex review fallback.');
  await panel.getByLabel('Finish condition', { exact: true }).fill('Cite the effective route and list any evidence gaps.');
  await panel.getByLabel('First due').fill('2027-01-12T15:00');
  await panel.getByRole('button', { name: 'Preview assignment' }).click();
  const review = page.getByTestId('assignment-preview');
  await expect(review).toContainText('Cite the effective route and list any evidence gaps.');
  await expect(review).toContainText('USD 1');
  await expect(review).toContainText('once');
  expect(confirmationRequests()).toBe(0);
  mkdirSync(resultDir, { recursive: true });
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await review.screenshot({ path: join(resultDir, `assignment-preview-${theme}-${width}.png`) });
    }
  }
  await review.getByRole('button', { name: 'Confirm assignment' }).click();
  await expect(panel.getByText('Compare the cost and quality of the Codex review fallback. · active')).toBeVisible();
  expect(confirmationRequests()).toBe(1);
});

test('installation Team shows goals first with scoped evidence and budget in both themes and widths', async ({ page }) => {
  test.setTimeout(150_000);
  await setup(page, { owner: true });
  const confirmationRequests = await mockAssignmentFlow(page);
  const base = '/api/personas/installation/team';
  const date = '2026-11-28T08:00:00Z';
  const receiptKey = 'installation-model-watch/cost-controller/evidence-01';
  const period = { startUtc: '2026-11-23T08:00:00Z', endUtc: '2026-11-30T08:00:00Z', cutoffUtc: date, provisional: true };
  const makeRole = (id: string, title: string, state: string, grantState = 'standing'): InstallationRole => ({
    id, title, state, grantState, grantExpiresUtc: grantState === 'none' ? null : '2026-12-10T08:00:00Z',
    charter: 'Observe installation model routes and measure spend.', revision: grantState === 'none' ? null : 1,
    charterRevision: '2026.11.2', operations: state === 'shadow' || state === 'live' ? ['persona.report.publish'] : [],
    available: id !== 'chief-of-staff',
  });
  const roster = [
    makeRole('cost-controller', 'Cost controller', 'shadow'),
    makeRole('quality-lead', 'Quality lead', 'live'),
    makeRole('operations-warden', 'Operations warden', 'blocked', 'expired'),
    makeRole('chief-of-staff', 'Chief of staff', 'inactive', 'none'),
  ];
  const costs: InstallationCost[] = [
    { id: 'model-watch', title: 'Model watch', ceilingTokens: 100000, ceilingUsd: 3.5, spentTokens: 12000,
      pricedUsd: 0.8, reservedTokens: 0, reservedUsd: 0, remainingTokens: 88000, remainingUsd: null, missingPrice: 1, missingUsage: 0 },
    { id: 'spend-efficiency', title: 'Spend and efficiency', ceilingTokens: 50000, ceilingUsd: 1.5, spentTokens: 24000,
      pricedUsd: 1.25, reservedTokens: 12500, reservedUsd: 0.5, remainingTokens: 13500, remainingUsd: 0, missingPrice: 0, missingUsage: 0 },
  ];
  const detail: InstallationDetail = {
    role: roster[0], asOfUtc: date, budgetStartUtc: period.startUtc, model: 'gpt-6.2-sol', thinking: 'medium',
    goals: [{
      id: 'repeated-wait-calls', title: 'Repeated wait-only calls', duty: 'spend-efficiency',
      rule: { comparator: 'atMost', target: 5, unit: 'percent', cadence: 'weekly', minimumCoverage: 0.9,
        minimumSample: 1, version: 1, factSource: 'Model-call and process receipts', population: 'Provider invocations' },
      measurement: { period, observedAtUtc: date, value: 17, numerator: 17, denominator: 108, sample: 100, missing: 8,
        coverage: 100 / 108, status: 'missed', trend: 7, evidence: ['invocation-184', 'invocation-245'] },
      receiptKey, gaps: ['Eight invocations could not be classified.'],
    }, {
      id: 'unexplained-routes', title: 'Unexplained stale routes', duty: 'model-watch',
      rule: { comparator: 'atMost', target: 0, unit: 'routes', cadence: 'daily', minimumCoverage: 1, minimumSample: 1,
        version: 1, factSource: 'Route inventory', population: 'Installation routes' },
      measurement: null, receiptKey, gaps: ['Route disposition evidence is incomplete.'],
    }],
    duties: [{ id: 'model-watch', title: 'Model watch', state: 'partial', reason: 'release-feed-unavailable', nextDueUtc: date, receiptKey }],
    assignments: [{ id: 'compare', title: 'Compare review fallback cost', cadence: 'once', state: 'held',
      reason: 'budget-exhausted', nextDueUtc: date, capUsd: 0.5, card: null }],
    actions: [{ id: 'observation', kind: 'Model watch observation', actor: 'Cost controller', atUtc: date,
      result: 'Review fallback proposed for human decision', receiptKey, card: null, resultVersion: null }],
    costs, authorityHistory: [],
    total: { id: 'cost-controller', title: 'Persona total', ceilingTokens: 180000, ceilingUsd: 6, spentTokens: 36000,
      pricedUsd: 2.05, reservedTokens: 12500, reservedUsd: 0.5, remainingTokens: 131500, remainingUsd: null, missingPrice: 1, missingUsage: 0 },
  };
  await page.route(url => url.pathname.startsWith(base), route => {
    const path = new URL(route.request().url()).pathname;
    if (path === base) return route.fulfill({ json: roster });
    if (path === base + '/cost-controller/pause') {
      roster[0] = { ...roster[0], state: 'paused', grantState: 'suspended', operations: [] };
      return route.fulfill({ json: {} });
    }
    const role = roster.find(row => path.endsWith('/' + row.id));
    if (role?.id === detail.role.id) return route.fulfill({ json: { ...detail, role } });
    return route.fulfill({ json: { ...detail, role, goals: [], duties: [], assignments: [], actions: [], costs: [] } });
  });
  mkdirSync(resultDir, { recursive: true });
  await page.screenshot({ path: join(resultDir, 'installation-team-workspace-entry.png') });
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  await page.getByRole('button', { name: 'Open installation roster' }).click();
  const view = page.getByRole('article', { name: 'Cost controller' });
  await expect(view).toBeVisible();
  const headings = await view.getByRole('heading', { level: 3 }).allTextContents();
  expect(headings).toEqual(['Goals', 'Open duties', 'Individual assignments', 'Last actions', 'Cost and tokens']);
  const goal = view.locator('details.goal').filter({ hasText: 'Repeated wait-only calls' });
  await goal.locator('summary').first().click();
  const receipt = goal.getByRole('link', { name: 'Open measurement receipt' });
  await expect(receipt).toHaveAttribute('href', /\/cost-controller\/receipt\?key=/);
  expect(new URL((await receipt.getAttribute('href'))!, 'https://studio.test').searchParams.get('key')).toBe(receiptKey);
  await expect(goal.getByText('Eight invocations could not be classified.')).toBeVisible();
  await expect(view.getByRole('region', { name: 'Cost and tokens' })).toContainText('36,000 tokens');
  await expect(view.getByRole('region', { name: 'Cost and tokens' })).toContainText('12,500 tokens');
  await expect(view.getByRole('region', { name: 'Cost and tokens' })).toContainText('1 missing price');
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect(goal).toContainText('17%');
      await expect(goal).toContainText('≤ 5%');
      await expect(goal).toContainText('+7 pp');
      await expect(view.getByRole('region', { name: 'Last actions' })).toContainText('Review fallback proposed for human decision');
      expect(await view.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      await page.getByRole('heading', { name: 'Installation team' }).evaluate(el => el.scrollIntoView({ block: 'center' }));
      await page.screenshot({ path: join(resultDir, `installation-team-${theme}-${width}.png`) });
      await view.getByRole('heading', { name: 'Last actions' }).evaluate(el => el.scrollIntoView({ block: 'center' }));
      await page.screenshot({ path: join(resultDir, `installation-team-actions-${theme}-${width}.png`) });
      await view.getByRole('region', { name: 'Cost and tokens' }).evaluate(el => el.scrollIntoView({ block: 'end' }));
      await page.screenshot({ path: join(resultDir, `installation-team-cost-${theme}-${width}.png`) });
    }
  }
  const assignments = view.getByRole('region', { name: 'Installation assignments', exact: true });
  await assignments.getByRole('button', { name: 'Assignments', exact: true }).click();
  await expect(assignments.getByRole('combobox', { name: 'Persona', exact: true })).toHaveValue('cost-controller');
  await assignments.getByRole('combobox', { name: 'Fact scope' }).selectOption('model.watch');
  await assignments.getByLabel('Deliverable', { exact: true }).fill('Compare current fallback receipts.');
  await assignments.getByLabel('Finish condition').fill('Cite the effective route.');
  await assignments.getByLabel('First due').fill('2027-01-12T15:00');
  await assignments.getByRole('button', { name: 'Preview assignment' }).click();
  const preview = page.getByTestId('assignment-preview');
  await expect(preview).toContainText('Cite the effective route.');
  await preview.screenshot({ path: join(resultDir, 'installation-team-assignment-preview.png') });
  expect(confirmationRequests()).toBe(0);
  await preview.getByRole('button', { name: 'Confirm assignment' }).click();
  await expect(assignments.getByText('Compare current fallback receipts. · active')).toBeVisible();
  expect(confirmationRequests()).toBe(1);

  const nav = page.getByRole('navigation', { name: 'Installation roster' });
  await nav.getByRole('button', { name: /Chief of staff/ }).click();
  await expect(page.getByRole('article', { name: 'Chief of staff' })).toContainText('No evidence-backed actions recorded.');
  await expect(page.getByRole('article', { name: 'Chief of staff' })).not.toContainText('Compare review fallback');
  await nav.getByRole('button', { name: /Operations warden/ }).click();
  await expect(nav.getByRole('button', { name: /Operations warden/ })).toContainText('Expired grant');
  await nav.getByRole('button', { name: /Quality lead/ }).click();
  await expect(page.getByRole('article', { name: 'Quality lead' })).toContainText('Live');
  await nav.getByRole('button', { name: /Cost controller/ }).click();
  await view.getByText('Authority and audit', { exact: true }).click();
  await view.getByRole('button', { name: 'Pause', exact: true }).click();
  await expect(view.getByRole('button', { name: 'Resume', exact: true })).toBeVisible();
  expect(pageErrors).toEqual([]);
  await page.getByRole('button', { name: '← Team' }).click();
  await expect(page.getByTestId('team-card-mira')).toBeVisible();
});

test('Owner rechecks a written card held under a cancelled assignment', async ({ page }) => {
  await setup(page, { owner: true });
  const base = '/api/personas/installation/assignments';
  const roles = [{ id: 'quality-lead', title: 'Quality lead', areas: ['tests.flaky'], state: 'shadow' }];
  const draft = { persona: 'quality-lead', actionClass: 'research', scope: 'tests.flaky',
    deliverable: 'Compare the retry evidence.', finishCondition: 'List matched failures and cite their receipts.',
    costCapUsd: 1, dueAtUtc: stamp, earliestAtUtc: stamp, cadence: 'once', count: null, endsAtUtc: null };
  const occurrence = { key: 'occurrence-1', revision: 1, dueAtUtc: stamp, state: 'held',
    reason: 'card-reconciliation-required', reservation: { card: null, project: 'PROJ-002' }, finish: null };
  const assignment = { id: 'assignment-cancelled', state: 'cancelled', nextDueUtc: null, remainingInRevision: 0,
    revisions: [{ preview: { id: 'draft', revision: 1, draft }, requester: 'owner', confirmedAtUtc: stamp }],
    occurrences: [occurrence] };
  const controls: unknown[] = [];
  await page.route(url => url.pathname.startsWith(base), route => {
    const path = new URL(route.request().url()).pathname;
    if (path === base) return route.fulfill({ json: { roles, assignments: [assignment], model: 'gpt-6.2-sol', thinking: 'medium' } });
    expect(path).toBe(`${base}/${assignment.id}/control`);
    controls.push(route.request().postDataJSON());
    return route.fulfill({ json: { ...assignment, occurrences: [{ ...occurrence, state: 'awaiting-evidence',
      reason: 'bounded-card-execution-unavailable', reservation: { card: 'persona-assignment-1', project: 'PROJ-002' } }] } });
  });
  const panel = page.getByRole('region', { name: 'Installation assignments' });
  await panel.getByRole('button', { name: 'Assignments', exact: true }).click();
  const entry = panel.locator('details').filter({ hasText: 'Compare the retry evidence.' });
  await entry.locator('summary').click();
  await expect(entry).toContainText('card-reconciliation-required');
  await expect(entry.getByRole('button', { name: 'Retry admission' })).toHaveCount(0);
  await expect(entry.getByRole('button', { name: 'Cancel assignment' })).toHaveCount(0);
  mkdirSync(resultDir, { recursive: true });
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await entry.screenshot({ path: join(resultDir, `assignment-cancelled-recheck-${theme}-${width}.png`) });
    }
  }
  await entry.getByRole('button', { name: 'Recheck written card' }).click();
  await expect(entry.getByRole('button', { name: 'Open assignment card' })).toBeVisible();
  expect(controls).toEqual([{ action: 'retry', revision: 1, occurrence: 'occurrence-1' }]);
});

const openPersona = async (page: Page) => {
  await page.getByTestId('team-card-mira').getByRole('button', { name: 'Mira' }).click();
  await expect(page.getByTestId('persona-page')).toBeVisible();
};
const openTab = (page: Page, name: string) => page.getByTestId('persona-tabs').getByRole('button', { name }).click();

// The literal pre-token shorthand was invalid and left the browser button font intact.
// Assert each title directly: its regression occupied less than 0.1% of a viewport.
for (const width of [1440, 390]) {
  for (const theme of ['light', 'dark'] as const) {
    test(`Team title typography preserves browser baseline ${theme} ${width}`, async ({ page, browser }) => {
      await page.setViewportSize({ width, height: 900 });
      await setup(page);
      await setTheme(page, theme);
      await page.evaluate(() => document.fonts.ready);
      mkdirSync(resultDir, { recursive: true });
      const measurements: Record<string, unknown> = { browser: browser.version(), width, theme };
      for (const [id, name] of [['mira', 'Mira'], ['aster', 'Aster']]) {
        const title = page.getByTestId(`team-card-${id}`).getByRole('button', { name, exact: true });
        const actual = await title.evaluate(element => {
          const style = getComputedStyle(element);
          return { fontSize: style.fontSize, lineHeight: style.lineHeight,
            fontWeight: style.fontWeight, fontFamily: style.fontFamily,
            compatibilitySize: style.getPropertyValue('--studio-compat-type-31').trim() };
        });
        measurements[id] = actual;
        await title.screenshot({ path: join(resultDir, `team-title-${id}-${width}-${theme}.png`) });
        // AGT-4142 Chromium baseline. Keep the shared token at 16px, independent of the button font.
        expect.soft(actual, `${name} title`).toEqual({ fontSize: '13.3333px', lineHeight: 'normal',
          fontWeight: '400', fontFamily: 'Inter, -apple-system, BlinkMacSystemFont, "Segoe UI", system-ui, sans-serif', compatibilitySize: '16px' });
      }
      writeFileSync(join(resultDir, `team-title-${width}-${theme}.json`), JSON.stringify(measurements, null, 2));
    });
  }
}

test('Owner verification for persona activation follows the server response', async ({ page }) => {
  const inactive = new Set(['mira', 'aster']);
  let verified = false;
  let verifications = 0;
  let passkeyRequests = 0;
  await page.route('**/api/auth/status', route => route.fulfill({ json: {
    profile: 'networked', bootstrapRequired: false, authenticated: true,
    user: { id: 'owner', role: 'owner', hasFactor: true, hasPasskey: false, projects: [] },
  } }));
  await setup(page, { inactivePersonas: inactive });
  await page.route('**/api/auth/passkeys/step-up-options', route => {
    passkeyRequests++;
    return route.fulfill({ status: 400, json: {} });
  });
  await page.route('**/api/auth/step-up', route => {
    expect(route.request().postDataJSON()).toEqual({ code: '123456' });
    verified = true;
    verifications++;
    return route.fulfill({ status: 204 });
  });
  await page.route('**/personas/*/activate', route => {
    if (!verified) return route.fulfill({ status: 403, json: { error: 'step-up-required' } });
    const id = new URL(route.request().url()).pathname.split('/').at(-2)!;
    inactive.delete(id);
    verified = false; // The production activation route consumes the proof.
    return route.fulfill({ status: 200, json: {} });
  });
  await page.getByTestId('team-activate').click();
  const catalogue = page.getByTestId('team-page').locator('section').filter({ has: page.getByRole('heading', { name: 'Activate a persona' }) });
  const activate = catalogue.getByRole('button', { name: 'Activate', exact: true });
  await expect(catalogue.getByRole('button', { name: 'Use passkey' })).toHaveCount(0);
  await expect(catalogue.getByRole('button', { name: 'Verify code' })).toBeDisabled();
  await activate.first().click();
  await expect(page.getByRole('alert')).toContainText('Verify again');
  expect(passkeyRequests).toBe(0);
  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await catalogue.screenshot({ path: join(resultDir, `persona-verification-${theme}--mocked.png`) });
  }
  await catalogue.getByLabel('Authenticator or recovery code').fill('123456');
  await catalogue.getByRole('button', { name: 'Verify code' }).click();
  await expect(catalogue.getByLabel('Authenticator or recovery code')).toHaveCount(0);
  await activate.first().click();
  await expect(activate).toHaveCount(1);
  await activate.click();
  await expect(catalogue.getByLabel('Authenticator or recovery code')).toBeVisible();
  await expect(page.getByRole('alert')).toContainText('expired or been used');
  expect(verifications).toBe(1);
  expect(passkeyRequests).toBe(0);
});

test('pool totals equal the visible cards; Stop all paints at once and rolls back on failure', async ({ page }) => {
  const fixture = await setup(page, { failStop: true });
  await expect(page.getByTestId('team-used')).toHaveText('80');
  await expect(page.getByTestId('team-allocated')).toHaveText('250');
  await expect(page.getByTestId('team-unallocated')).toHaveText('150');
  await expect(page.getByTestId('team-pool')).toHaveText('400');
  await page.getByTestId('team-stop-all').click();
  await expect(page.getByTestId('team-card-mira')).toContainText('inactive');
  await expect(page.getByTestId('team-card-aster')).toContainText('inactive');
  fixture.releaseStop();
  await expect(page.getByRole('alert')).toContainText('previous state has been restored');
  await expect(page.getByTestId('team-card-mira')).toContainText('active');
});

test('presenter deck shows two slides in both themes with readable contrast', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await setup(page);
  await page.getByRole('button', { name: 'View magazine' }).click();
  await page.getByTestId('deck-open').click();
  const slide = page.getByTestId('deck-slide');
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    for (let index = 0; index < 2; index++) {
      await expect(slide).toContainText(index === 0 ? 'Backup gap' : 'Credential expiry');
      const contrasts = await slide.evaluate(element => {
        const parse = (color: string) => color.match(/[\d.]+/g)!.slice(0, 3).map(Number);
        const luminance = (values: number[]) => values.map(value => {
          const channel = value / 255;
          return channel <= .04045 ? channel / 12.92 : ((channel + .055) / 1.055) ** 2.4;
        }).reduce((sum, value, i) => sum + value * [.2126, .7152, .0722][i], 0);
        return [...element.querySelectorAll('h2,h3,.deck-type,.deck-source,.deck-value')].map(node => {
          const foreground = luminance(parse(getComputedStyle(node).color));
          const background = luminance(parse(getComputedStyle(node.closest('article') ?? element).backgroundColor));
          return (Math.max(foreground, background) + .05) / (Math.min(foreground, background) + .05);
        });
      });
      expect(Math.min(...contrasts)).toBeGreaterThanOrEqual(4.5);
      await slide.screenshot({ path: join(resultDir, `presenter-slide-${index + 1}-${theme}--mocked.png`) });
      if (index === 0) await page.keyboard.press('ArrowRight');
    }
    await page.keyboard.press('ArrowLeft');
  }
});

test('a resolved Critical item loses acute styling immediately, without a reload', async ({ page }) => {
  const fixture = await setup(page, { holdDecision: true });
  await expect(page.getByTestId('team-card-mira')).toHaveClass(/team-card--critical/);
  await openPersona(page);
  await page.getByLabel('State').selectOption('all');
  const critical = page.getByTestId('persona-item-item-critical');
  await expect(critical).toHaveClass(/team-item--critical/);
  const navigations: string[] = [];
  page.on('framenavigated', frame => { if (frame === page.mainFrame()) navigations.push(frame.url()); });
  await critical.getByRole('button', { name: 'Resolve' }).click();
  // The decision response is still held: the acute tone must already be gone.
  await expect(critical).not.toHaveClass(/team-item--critical/);
  await expect(critical).toContainText('resolved');
  fixture.releaseDecision();
  await expect.poll(() => fixture.decisions).toEqual([{ itemId: 'item-critical', outcome: 'resolved' }]);
  await page.getByRole('button', { name: '← Team' }).click();
  await expect(page.getByTestId('team-card-mira')).not.toHaveClass(/team-card--critical/);
  await expect(page.getByTestId('team-card-mira')).toContainText('62');
  expect(navigations.filter(url => !url.includes('#/workspace/team'))).toEqual([]);
});

test('a deferred proposal stays decidable and decisions post the scout outcome', async ({ page }) => {
  const fixture = await setup(page);
  await openPersona(page);
  await openTab(page, 'Proposals');
  await expect(page.getByTestId('persona-tabs').getByRole('button', { name: 'Proposals' })).toHaveAttribute('aria-pressed', 'true');
  const deferred = page.getByRole('article').filter({ hasText: 'Rotate the deploy token monthly' });
  await expect(deferred).toContainText('deferred until');
  await expect(deferred.getByRole('button', { name: 'Accept' })).toBeEnabled();
  await deferred.getByRole('button', { name: 'Accept' }).click();
  await expect.poll(() => fixture.decisions).toEqual([{ itemId: 'prop-deferred', outcome: 'accepted' }]);
  await expect(deferred.getByRole('button', { name: 'Accept' })).toHaveCount(0);
});

test('Ask opens the in-app chat for the persona', async ({ page }) => {
  await setup(page);
  await openPersona(page);
  await page.getByTestId('persona-ask').click();
  await expect(page.getByTestId('orch-side-sheet')).toBeVisible();
});

test('character sheet shows distinct time-window and revision statistics in both themes', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await page.setViewportSize({ width: 1280, height: 900 });
  await setup(page);
  await openPersona(page);
  await openTab(page, 'Sheet');
  const sheet = page.getByTestId('persona-sheet');
  const derivedRecord = sheet.getByRole('heading', { name: 'Derived record', exact: true });
  await expect(derivedRecord).toBeVisible();
  await expect(sheet.getByRole('heading', { name: 'Before and after by activation revision', exact: true })).toBeVisible();
  const statsCard = (heading: string) => sheet.getByRole('article').filter({
    has: page.getByRole('heading', { name: heading, exact: true }),
  });
  const recent = statsCard('30 days');
  await expect(recent.getByText('66.7% (4 / 6)', { exact: true })).toBeVisible();
  await expect(recent.getByText('83.3% (5 / 6 reports due)', { exact: true })).toBeVisible();
  await expect(recent.getByText('1,200', { exact: true })).toBeVisible();
  await expect(recent.getByText('$0.493824 priced · 0 price unknown sessions', { exact: true })).toBeVisible();
  await expect(recent.getByText('$0.123456 (4 accepted)', { exact: true })).toBeVisible();

  const firstRevision = statsCard('Revision 1');
  await expect(firstRevision.getByText('too few decisions (2 / 3)', { exact: true })).toBeVisible();
  await expect(firstRevision.getByText('too few decisions (2 / 3 reports due)', { exact: true })).toBeVisible();
  await expect(firstRevision.getByText('$0.17 priced · 1 price unknown sessions', { exact: true })).toBeVisible();
  await expect(firstRevision.getByText('too few decisions (2 accepted)', { exact: true })).toBeVisible();
  await expect(statsCard('Revision 2').getByText('No adjustments', { exact: true })).toBeVisible();

  const legacy = statsCard('Revision legacy');
  await expect(legacy.getByText('0% (0 / 5)', { exact: true })).toBeVisible();
  await expect(legacy.getByText('0% (0 / 5 reports due)', { exact: true })).toBeVisible();
  await expect(legacy.getByText('$0.00 priced · 0 price unknown sessions', { exact: true })).toBeVisible();
  await expect(legacy.getByText('Unavailable (0 accepted)', { exact: true })).toBeVisible();
  await expect(legacy.getByText('Median Unavailable h · p90 Unavailable h', { exact: true })).toBeVisible();
  await expect(legacy.getByText('2 recorded', { exact: true })).toBeVisible();
  await expect(sheet.getByText('Focus weights · 100 / 100')).toBeVisible();
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ path: join(resultDir, `persona-sheet-${theme}--mocked.png`), fullPage: true });
    await derivedRecord.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(resultDir, `persona-sheet-stats-${theme}--mocked.png`), fullPage: true });
    await legacy.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(resultDir, `persona-sheet-revisions-${theme}--mocked.png`), fullPage: true });
    await sheet.getByText('Character sheet').scrollIntoViewIfNeeded();
  }
});

test('value panel links misses and outcomes; one report rating stays a count', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await setup(page);
  await openPersona(page);
  await openTab(page, 'Sheet');
  const value = page.getByTestId('persona-value');
  await expect(value).toContainText('112.5 per 100,000 tokens');
  await expect(value).toContainText('team median 80');
  await expect(value.getByRole('link', { name: 'Credential incident' })).toHaveAttribute('href', '#/tasks/INC-1');
  await expect(value.getByRole('link', { name: 'Fix backup' })).toHaveAttribute('href', '#/tasks/AGT-10');
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await value.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(resultDir, `persona-value-${theme}--mocked.png`), fullPage: true });
  }
  await page.setViewportSize({ width: 390, height: 844 });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await value.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(resultDir, `persona-value-mobile-${theme}--mocked.png`), fullPage: true });
  }
  await openTab(page, 'Reports');
  const completed = page.getByTestId('persona-report-r1');
  const refusal = page.getByTestId('persona-report-r0');
  await expect(completed).toContainText('Published report');
  await expect(completed).toContainText('Backup gap');
  await expect(completed).toContainText('No scheduled off-host backup was found.');
  await expect(completed).toContainText('Sources read: audit');
  await expect(completed).toContainText('30 tokens · 1 session');
  await expect(refusal).toContainText('No model call');
  await expect(refusal).toContainText('Workspace quota warning');
  await expect(refusal).toContainText('Prior finding');
  await completed.getByRole('button', { name: 'Useful', exact: true }).click();
  await expect(completed.getByText('Owner rating: Useful')).toBeVisible();
  await expect(completed.getByRole('button', { name: 'Not useful' })).toHaveCount(0);
  await expect(refusal.getByRole('button', { name: 'Not useful' })).toBeVisible();
  for (const theme of ['light', 'dark'] as const) {
    for (const width of [390, 1440]) {
      await page.setViewportSize({ width, height: 900 });
      await setTheme(page, theme);
      await page.screenshot({ path: join(resultDir, `persona-reports-${width}-${theme}.png`), fullPage: true });
    }
  }
  await openTab(page, 'Sheet');
  await expect(value).toContainText('1 Useful');
});

test('monthly issue review shows each persona and Owner suggestions', async ({ page }) => {
  await setup(page);
  await page.getByRole('button', { name: 'View magazine' }).click();
  const review = page.getByTestId('monthly-team-review');
  await expect(review).toContainText('Monthly team review · 2026-10');
  await expect(review).toContainText('Mira · security');
  await expect(review.getByRole('link', { name: 'Credential incident' })).toHaveAttribute('href', '#/tasks/INC-1');
  await expect(review).toContainText('Suggestions require an Owner decision.');
});

test('team and persona pages render in light and dark', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await setup(page);
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await expect(page.getByTestId('team-page')).toBeVisible();
    await page.screenshot({ path: join(resultDir, `team-${theme}--mocked.png`), fullPage: true });
    await openPersona(page);
    await page.screenshot({ path: join(resultDir, `persona-feed-${theme}--mocked.png`), fullPage: true });
    await openTab(page, 'Proposals');
    await expect(page.getByTestId('persona-tabs').getByRole('button', { name: 'Proposals' })).toHaveAttribute('aria-pressed', 'true');
    await expect(page.getByRole('button', { name: 'Accept' }).first()).toBeVisible();
    await page.screenshot({ path: join(resultDir, `persona-proposals-${theme}--mocked.png`), fullPage: true });
    await page.getByRole('button', { name: '← Team' }).click();
  }
});

test('weekly issue renders in both themes and its HTML export prints to PDF', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await setup(page);
  await expect(page.getByRole('heading', { name: 'Latest issues' })).toBeVisible();
  await page.getByRole('button', { name: /Studio Weekly 44/ }).click();
  await expect(page.getByTestId('weekly-issue')).toContainText('Studio Weekly 44');
  await page.getByRole('button', { name: 'weekly-2026-11-09' }).click();
  await expect(page.getByTestId('weekly-issue')).toContainText('Studio Weekly');
  await page.getByRole('button', { name: '← Team' }).click();
  await page.getByRole('button', { name: 'View magazine' }).click();
  await expect(page.getByTestId('team-magazine-page')).toBeVisible();
  const viewer = page.getByTestId('weekly-issue');
  await expect(viewer.getByRole('heading', { name: 'Studio Weekly' })).toBeVisible();
  await expect(viewer.getByRole('heading', { name: 'Backup gap' }).first()).toBeVisible();
  await expect(viewer.getByRole('heading', { name: 'Operations brief' })).toBeVisible();
  await expect(viewer).toContainText('Mira · Operations warden · revision 2');
  await expect(viewer.getByTestId('weekly-watch-row')).toHaveCount(15);
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ path: join(resultDir, `weekly-view-${theme}--mocked.png`), fullPage: true });
  }
  const download = page.waitForEvent('download');
  await page.getByTestId('weekly-export').click();
  const file = join(resultDir, 'weekly-2026-11-09.html');
  await (await download).saveAs(file);
  const html = readFileSync(file, 'utf8');
  expect(html).toContain('data-article-template="v2"');
  expect(html).toContain('@media print');
  expect(html).toContain('prefers-color-scheme:dark');
  await page.setContent(html);
  for (const theme of ['light', 'dark'] as const) {
    await page.emulateMedia({ colorScheme: theme });
    await page.screenshot({ path: join(resultDir, `weekly-export-${theme}--mocked.png`), fullPage: true });
  }
  await page.pdf({ path: join(resultDir, 'weekly-export.pdf'), format: 'A4', printBackground: true });
});

for (const theme of ['light', 'dark'] as const) {
  for (const width of [1280, 390]) {
    test(`guardian review ${theme} ${width}`, async ({ page }) => {
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
      await setup(page);
      let live = false;
      const weights: Record<string, number> = { 'false-blames': 25, 'unusable-minutes': 20, escapes: 20, 'isolation-minutes': 15, 'repair-cost': 10, 'held-wait': 10 };
      const labels = ['False blames', 'Time develop was really unusable', 'Escapes', 'Time to isolate', 'Cost of repairs', 'Held-card wait'];
      const applied = [5, 120, 1, 30, 1.2, 90]; const guardian = [0, 60, 1, 15, .8, 45];
      await page.route('**/api/projects/PROJ-002/line-guardian/**', route => {
        const path = new URL(route.request().url()).pathname;
        if (path.endsWith('/mode')) { live = route.request().postDataJSON().live; return route.fulfill({ json: { live } }); }
        if (path.endsWith('/weights')) { Object.assign(weights, route.request().postDataJSON()); return route.fulfill({ json: weights }); }
        return route.fulfill({ json: { project: 'PROJ-002', template: 'guardian-v1', from: '2026-11-16T00:00:00Z', to: '2026-11-23T00:00:00Z', live,
          shadowSince: '2026-11-16T00:00:00Z', shadowWeekComplete: true, appliedValue: weights.escapes * 100 / Object.values(weights).reduce((a, b) => a + b, 0), guardianValue: 100,
          criteria: Object.entries(weights).map(([id, weight], i) => ({ id, label: labels[i], weight, applied: applied[i], guardian: guardian[i],
            appliedScore: i === 2 ? 100 : 0, guardianScore: 100, unit: ['per 10 incidents', 'min', 'events', 'min (p50 / p95)', 'relative to previous week', 'card-min'][i],
            target: ['0', 'Line stop < 60 min per incident; unrelated refusals 0', '0; includes relapses within 7 days', 'p50 15 min; p95 45 min', 'Falls week on week', 'Reported, used to tune scope'][i],
            provenance: ['incident:fixture-A', 'receipt:fixture-B'], window: '[2026-11-16, 2026-11-23) UTC',
            note: i === 3 ? 'Applied p50 30 min / p95 42 min; guardian fixture p50 15 min / p95 38 min. Two terminal red receipts.' : i === 4 ? 'Applied: 30,000 tokens, 120 core-min / 2 incidents. Guardian fixture: 20,000 tokens, 80 core-min / 2 incidents. Previous week: 25,000 tokens, 100 core-min / 2 incidents.' : 'Two incidents in the same comparison week. Lower is better.' })),
          disagreements: [{ id: 'decision:fixture-A', test: 'Tests.BackupRace', at: '2026-11-17T08:00:00Z', guardian: 'Flaky: StartReportOnly', applied: 'Regression: StartHeld', outcome: 'False blame withdrawn; control run failed.', provenance: ['receipt:control-A'] },
            { id: 'decision:fixture-B', test: 'Tests.Environment', at: '2026-11-18T09:00:00Z', guardian: 'Environment: StartReportOnly', applied: 'Ambiguous: StartHeld', outcome: null, provenance: ['receipt:fixture-B'] }], missingSources: [] } });
      });
      await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
      await setTheme(page, theme);
      await expect(page.getByRole('button', { name: 'Demo Project · Dispatch review' })).toBeVisible();
      await page.getByTestId('guardian-open').click();
      await expect(page.getByRole('heading', { name: 'Line guardian', exact: true })).toBeVisible();
      const review = page.getByTestId('guardian-review');
      await expect(review).toBeVisible();
      for (const id of Object.keys(weights)) await expect(page.getByTestId(`guardian-${id}`)).toBeVisible();
      await expect(page.getByTestId('guardian-disagreements')).toContainText('False blame withdrawn');
      await expect(page.getByTestId('guardian-disagreements')).toContainText('Pending evidence');
      await expect(page.getByTestId('guardian-switch-live')).toBeEnabled();
      await page.getByTestId('guardian-false-blames').getByRole('spinbutton').fill('30');
      await review.getByRole('button', { name: 'Save weights' }).click();
      await expect(page.getByTestId('guardian-false-blames').getByRole('spinbutton')).toHaveValue('30');
      await page.getByTestId('guardian-false-blames').getByRole('spinbutton').fill('25');
      await review.getByRole('button', { name: 'Save weights' }).click();
      await expect(page.getByTestId('guardian-false-blames').getByRole('spinbutton')).toHaveValue('25');
      const round = process.env.GUARDIAN_CAPTURE_ROUND || 'round2';
      mkdirSync(resultDir, { recursive: true });
      const capture = (part: string) => page.screenshot({ path: join(resultDir, `guardian-${theme}-${width}-${round}${part}--mocked.png`) });
      const frame = async (testId: string) => page.getByTestId(testId).evaluate(element => element.scrollIntoView({ block: 'start', behavior: 'instant' }));
      await page.getByTestId('guardian-false-blames').getByText('Window and provenance', { exact: false }).click();
      await expect(page.getByTestId('guardian-false-blames')).toContainText('receipt:fixture-B');
      await frame('guardian-false-blames');
      await capture('-provenance');
      await page.getByTestId('guardian-false-blames').getByText('Window and provenance', { exact: false }).click();
      await review.getByRole('heading', { name: 'Weekly evidence' }).evaluate(element => element.scrollIntoView({ block: 'start', behavior: 'instant' }));
      await capture('');
      await frame('guardian-unusable-minutes'); await capture('-criteria-2');
      await frame('guardian-isolation-minutes'); await capture('-isolation');
      await frame('guardian-repair-cost'); await capture('-criteria-3');
      await frame('guardian-disagreements'); await capture('-disagreements');
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth > window.innerWidth);
      expect(overflow).toBeFalsy();
      await page.getByTestId('guardian-switch-live').click();
      await expect(review.getByRole('heading', { name: 'Live authority' })).toBeVisible();
      await expect(page.getByTestId('guardian-switch-live')).toHaveText('Return to shadow');
      const downloadPromise = page.waitForEvent('download');
      await review.getByRole('button', { name: 'Download guardian-v1 report' }).click();
      expect((await downloadPromise).suggestedFilename()).toContain('guardian-v1-PROJ-002');
      writeFileSync(join(resultDir, `guardian-capture-${theme}-${width}-${round}.json`), JSON.stringify({ theme, width,
        height: width === 390 ? 844 : 900, provenance: 'API receipts mocked; application rendering real', errors, overflow }, null, 2));
      expect(errors).toEqual([]);
    });
  }
}
