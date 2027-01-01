import { expect, test, type Locator, type Page, type Route, type TestInfo } from '@playwright/test';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { captureDecisionSurface, releaseDecision, stubDecisionDetail } from '../fixtures/decision-record';
import { contrastRatio } from '../helpers/contrast';
import { mockPortraits } from '../helpers/member-portraits';
import { purposeOf } from '../helpers/step-up';
import { sampleColours, setTheme } from '../helpers/theme';
import type { InstallationCost, InstallationDetail, InstallationRole } from '../../src/app/features/team-member-team/installation-team/installation-team.model';
import { openAreaView } from '../helpers/studio-nav';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';

const resultDir = process.env.JOB_RESULTS_DIR || 'test-results/team-member-team';
/** AGT-4976: the settings history of a team member with one model change by the Owner. */
const settingsHistoryFixture = {
  kind: 'team-member', id: 'prs_proj-003', current: '2',
  entries: [
    {
      version: '2', number: 2, atUtc: '2026-12-12T10:15:00Z',
      change: {
        decisionId: 'DEC-INST-41', kind: 'change', question: 'Change team member settings prs_proj-003',
        atUtc: '2026-12-12T10:15:00Z', actorKind: 'owner', actor: 'human:owner',
        reason: 'Reviews need the stronger model for the release week.', projectId: null,
        change: {
          objectKind: 'team-member', objectId: 'prs_proj-003', beforeVersion: '1', afterVersion: '2',
          actorKind: 'owner', actor: 'human:owner', diff: { fields: ['attributes.modelCategory'] },
        },
      },
    },
    { version: '1', number: 1, atUtc: '2026-11-20T08:00:00Z', change: null },
  ],
};
/** AGT-5408: the longest detail the server sends, without a place to break the line. */
const longAnswerDetail = `$.${'x'.repeat(283)}: unknown field`;
/** AGT-4977: the consequences of a model category change, shown before it is saved. */
const modelChangePreview = {
  id: 'b'.repeat(32), kind: 'team-member', objectId: 'mira', action: 'settings', atUtc: '2026-12-13T10:00:00Z',
  usedBy: [
    { kind: 'relation', id: 'reports-to:mira:aster', label: 'Mira reports to Aster', detail: 'workspace team' },
    { kind: 'goal', id: 'PROJ-002:DEMO-G2', label: 'Keep restore drills green', detail: 'Owner · DEMO-G2' },
  ],
  unheldRelations: [],
  openCards: [{ project: 'PROJ-002', key: 'DEMO-41', title: 'Add the off-host backup check', state: '1-ready', reason: 'claimed' }],
  runningDecisions: [{ id: 'DEC-DEMO-7', question: 'Requeue DEMO-41?', atUtc: '2026-12-13T09:00:00Z' }],
  weeklyCost: { beforeUsd: 0.84, afterUsd: 2.1, basis: 'measured' },
  violations: [], blocked: false,
};
const project = { sourceType: 'local-folder', id: 'PROJ-002', displayName: 'Demo Project', shortCode: 'DEMO',
  workspaceId: 'ws-demo', color: null, cliDefault: null, modelDefault: null, sortOrder: 0,
  storageLocation: '/tmp/demo-project', repositoryPath: null, rootPath: null, repositoryUrl: null,
  urls: [], archived: false, createdAt: '2026-11-10T00:00:00Z' };
const workspace = { id: 'ws-demo', displayName: 'Demo workspace', sortOrder: 0, isDefault: true,
  color: null, createdAt: '2026-11-10T00:00:00Z', projects: [project] };
const stamp = new Date().toISOString();
const attributes = { focus: { audits: 60, backups: 40 }, autonomy: 'A1', riskAppetite: 'low', thoroughness: 3, signalThreshold: 40 };
const makeEntry = (id: string, title: string, roleId: string, allowance: number) => ({ id, title,
  aspect: roleId, kind: 'team-member', revision: '1', adoptableRevision: null,
  descriptor: { charter: `Review ${roleId} evidence.`, cadence: { report: 'P1D' }, budget: { tokensPerWeek: allowance }, attributes },
  activation: { teamMemberId: id, roleId, state: 'active', descriptorRevision: '1', activationRevision: 1, attributes,
    allowance: { tokensPerWeek: allowance }, history: [{ at: stamp, action: 'activate', state: 'active', descriptorRevision: '1' }] } });
const qualityRole = {
  ...makeEntry('quality-lead', 'Quality lead', 'quality-lead', 120),
  source: 'catalogue',
  descriptor: { ...makeEntry('quality-lead', 'Quality lead', 'quality-lead', 120).descriptor,
    title: 'Quality lead', places: ['workspace', 'project'], maxPerPlace: 1 },
  activation: null,
};
const qualityInstance = (placeId: string, placeName: string, allowance: number, name?: string, code = placeName) => ({
  ...makeEntry(`prs_${placeId.toLowerCase()}`, placeName, qualityRole.id, allowance).activation,
  instanceId: `prs_${placeId.toLowerCase()}`,
  place: { kind: 'project', id: placeId }, name, displayName: name ?? `Quality · ${placeName}`,
  handle: `@${(name ?? 'quality').toLowerCase()}-${code.toLowerCase()}`, descriptor: qualityRole.descriptor,
  previousHandles: [] as string[],
  nameHistory: [] as { at: string; actor: string; action: 'rename'; oldName: string; newName: string }[],
});
/** AGT-5140: the Release manager role and its instance, placed in PROJ-002. */
const releaseManagerRole = {
  ...makeEntry('release-manager', 'Release manager', 'operations', 25),
  source: 'catalogue',
  descriptor: { ...makeEntry('release-manager', 'Release manager', 'operations', 25).descriptor,
    title: 'Release manager', places: ['workspace', 'project'], maxPerPlace: 1 },
  activation: null,
};
const releaseManagerInstance = {
  ...qualityInstance('PROJ-002', 'AGT', 25, 'Rhea'),
  teamMemberId: 'prs_release', instanceId: 'prs_release', roleId: 'release-manager', displayName: 'Rhea',
  handle: '@rhea-agt', descriptor: releaseManagerRole.descriptor,
};
const platformDescriptor: typeof releaseManagerRole.descriptor = JSON.parse(readFileSync(
  join(process.cwd(), '../backend/Policies/team-members/platform.team-member.json'), 'utf8'));
const platformRole = {
  ...makeEntry('platform', 'Platform', 'operations', 25),
  source: 'catalogue', descriptor: platformDescriptor, activation: null,
};
const platformInstance = {
  ...qualityInstance('PROJ-002', 'AGT', 25),
  teamMemberId: 'prs_platform', instanceId: 'prs_platform', roleId: 'platform', displayName: 'Platform', name: 'Platform',
  place: { kind: 'workspace', id: workspace.id }, handle: '@platform', descriptor: platformDescriptor,
};
const releaseKnowledgeContent = '# Release\n\n## How to deploy\n\nStart a stage run from Studio after a green check.\n\n'
  + '## What to watch for\n\nThe health check of the new digest.\n\n## How to verify\n\nOpen /healthz on stage.\n\n'
  + '## How to roll back\n\nRedeploy the previous release from the Deploy area.\n';
const profileFixture = {
  memberSinceUtc: '2026-10-19T08:00:00Z', runs: 32, activeDays: 26, notes: 14, lessons: 6,
  decisions: { count: 15, accepted: 9, overridden: 3, acceptancePercent: 75 },
  weeks: [
    { startUtc: '2026-11-16T00:00:00Z', notes: 2, acceptancePercent: 50, pricedUsd: .19, unknownPriceSessions: 0 },
    { startUtc: '2026-11-23T00:00:00Z', notes: 4, acceptancePercent: 75, pricedUsd: .31, unknownPriceSessions: 0 },
    { startUtc: '2026-11-30T00:00:00Z', notes: 3, acceptancePercent: 80, pricedUsd: .27, unknownPriceSessions: 0 },
    { startUtc: '2026-12-07T00:00:00Z', notes: 2, acceptancePercent: 100, pricedUsd: .23, unknownPriceSessions: 0 },
  ],
  models: [
    { model: 'gpt-5.3-codex', thinkingLevel: 'medium', fromUtc: '2026-12-02T09:00:00Z', toUtc: null, decisions: 5 },
    { model: 'gpt-5.2-codex', thinkingLevel: 'low', fromUtc: '2026-10-19T08:00:00Z', toUtc: '2026-12-02T09:00:00Z', decisions: 19 },
  ],
  lastContext: { atUtc: '2026-12-10T09:15:00Z', sources: [
    { kind: 'card', ref: 'card:WEB-14', revision: '4', tokenCount: 620 },
    { kind: 'note', ref: 'note:PROJ-003:N-14', revision: '1', tokenCount: 146 },
    { kind: 'history', ref: 'history:Review outcomes', revision: '2', tokenCount: 284 },
  ], omitted: ['card:WEB-6'] },
  costs: { lastSessionUsd: .041, averageSessionUsd: .052, thisWeekPricedUsd: .23,
    thisWeekUnknownPriceSessions: 0, thisWeekTokens: 16420, weeklyBudgetTokens: 40000 },
  names: [
    { name: 'River', handle: '@river-web', fromUtc: '2026-12-02T09:00:00Z', toUtc: null, actor: 'owner' },
    { name: 'Sage', handle: '@sage-web', fromUtc: '2026-10-19T08:00:00Z', toUtc: '2026-12-02T09:00:00Z', actor: 'owner' },
  ],
};
const qualityProjects = [
  { ...project, displayName: 'AGT', shortCode: 'AGT' },
  { ...project, id: 'PROJ-003', displayName: 'Website', shortCode: 'WEB' },
  { ...project, id: 'PROJ-004', displayName: 'Tools', shortCode: 'TOOLS' },
];
const baseItem = { teamMemberId: 'mira', roleId: 'security', createdAtUtc: stamp, impact: 4, urgency: 3, confidence: .8, floor: 0 };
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
  coverageLine: '2 team members reported · 2 items', periodStart: '2026-11-09', periodEnd: '2026-11-15',
  strapTotal: 2, lead: { id: 'pit_1', title: 'Backup gap', teamMember: 'Mira', role: 'Operations warden', importance: 97,
    teaser: null, recommendedOption: null, deadlineUtc: null }, leadParagraph: 'The backup is missing [pit_1].',
  sideStories: [{ id: 'pit_2', title: 'Credential expiry', teamMember: 'Aster', role: 'Security officer', importance: 95,
    teaser: 'Rotate the credential [pit_2].', recommendedOption: null, deadlineUtc: null }],
  decisionsNeeded: [], operationsWatch: Array.from({ length: 15 }, (_, index) => ({ id: `fact-${index}`, group: index < 8 ? 'Backups' : 'Security posture',
    label: `Fact ${index + 1}`, state: index === 0 ? 'finding' : 'passing', importance: index === 0 ? 97 : 20, itemCount: index === 0 ? 1 : 0 })),
  sections: [{ roleId: 'operations', role: 'Operations', count: 1, stories: [{ id: 'pit_1', title: 'Backup gap', teamMember: 'Mira', role: 'Operations warden', importance: 97, teaser: null }] },
    { roleId: 'security', role: 'Security', count: 1, stories: [{ id: 'pit_2', title: 'Credential expiry', teamMember: 'Aster', role: 'Security officer', importance: 95, teaser: null }] }],
  trends: [], corrections: [], colophon: [], editorSkipped: false,
  reviewMonth: '2026-10', monthlyReview: [{ teamMemberId: 'mira', teamMember: 'Mira', roleId: 'security',
    value: { weightedAcceptedPer100kTokens: 112.5, costPerAcceptedUsd: .12, noisePercent: 20,
      misses: [{ name: 'Credential incident', url: '#/tasks/INC-1' }], useful: 3, notUseful: 1,
      suggestions: [{ reason: 'Review scope or focus.' }] } }],
  articles: [{ scope: 'workspace:ws-demo', slug: 'operations-brief', revision: 2, title: 'Operations brief',
    summary: 'Backup status.', teamMember: 'Mira', teamMemberId: 'mira', role: 'Operations warden' }],
};
const priorIssue = { ...issue, id: 'weekly-2026-11-02', masthead: 'Studio Weekly 44',
  periodStart: '2026-11-02', periodEnd: '2026-11-08' };
const secondWorkspace = { ...workspace, id: 'ws-second', displayName: 'Second workspace', isDefault: false, projects: [] };
const reviewReports = [
  { slug: 'security', role: 'Security', title: 'Four security boundaries still need repair', score: 85,
    summary: 'Five of fourteen repair cards have reached integration. Nine still await integration.' },
  { slug: 'pipeline', role: 'Pipeline & gates', title: 'Deliveries outran the integration lane', score: 78,
    summary: 'The delivery rate exceeded the rate the integration lane could clear.' },
  { slug: 'reliability', role: 'Reliability', title: 'Four audit gaps went unreported', score: 74,
    summary: 'Four events lost audit history before the failures became visible.' },
  { slug: 'capacity', role: 'Capacity', title: 'A second coding host waits on the owner', score: 54 },
  { slug: 'quality', role: 'Quality & tests', title: '1,769 screenshot calls produced no image comparisons', score: 41 },
  { slug: 'tokens', role: 'Token economy', title: 'Four review prompts carried about 160,000 characters', score: 34 },
  { slug: 'operations', role: 'Operations', title: 'Twelve busy slots delivered 37 integrated cards', score: 31 },
  { slug: 'design', role: 'Design', title: 'Token sets shipped alongside 6,476 raw style values', score: 23 },
];

function reportIssue(workspaceId: string, date: string, masthead: string, reports: (typeof reviewReports[number] & { count?: number })[]) {
  const scope = `workspace:${workspaceId}`;
  const sections = reports.map((report, index) => {
    const reference = `${scope}/${report.slug}@2`;
    const stories = Array.from({ length: report.count ?? 1 }, (_, finding) => ({
      id: `${report.slug}-${finding + 1}`, title: `${report.role} finding ${finding + 1}`, teamMember: report.role,
      role: report.role, kind: 'finding', state: 'published', importance: report.score - finding,
      articleRef: reference, needsOwner: index < 4 && finding === 0,
      reason: 'The published report records the measured evidence.', evidence: ['Frozen evidence from the review'],
      proposal: `Review the ${report.role.toLowerCase()} recommendation.`,
    }));
    return { roleId: report.slug, role: report.role, count: stories.length, stories };
  });
  const articles = reports.map((report, index) => ({
    scope, slug: report.slug, revision: 2, title: report.title, summary: report.summary ?? report.title,
    teamMember: `${report.role} desk`, teamMemberId: report.slug, role: report.role, leadImportance: report.score,
    reference: `${scope}/${report.slug}@2`, storyIds: sections[index].stories.map(story => story.id),
  }));
  return {
    ...issue, id: `weekly-${date}`, workspaceId, masthead, periodStart: date, periodEnd: date,
    publishedAtUtc: `${date}T06:00:00Z`, lead: null, sideStories: [], leadParagraph: null,
    reviewMonth: null, monthlyReview: [], operationsWatch: [], colophon: [],
    strapTotal: sections.reduce((total, section) => total + section.count, 0), sections, articles,
    articleLead: articles[0]?.reference ?? null,
  };
}

const rankedIssue = reportIssue(workspace.id, '2026-11-30', 'Studio Weekly', [
  { slug: 'security', role: 'Security', title: 'Security review', score: 96, count: 8, summary: 'Eight findings from the weekly security review.' },
  { slug: 'quality', role: 'Quality', title: 'Quality review', score: 94, count: 3, summary: 'Three findings from the weekly quality review.' },
]);
const referenceIssue = reportIssue(workspace.id, '2026-11-27', 'Studio Review', reviewReports);
const singleIssue = reportIssue(secondWorkspace.id, '2026-11-30', 'Second workspace weekly', [reviewReports[2]]);
const emptyIssue = reportIssue(secondWorkspace.id, '2026-11-23', 'Quiet weekly', []);
const missingIssue = { ...reportIssue(secondWorkspace.id, '2026-11-16', 'Incomplete weekly', []),
  colophon: ['Report missing: Operations desk'] };

async function stubReportIssues(page: Page) {
  const dailies = [1, 2, 3].map(day => ({ ...emptyIssue, workspaceId: workspace.id,
    id: `daily-2026-12-0${day}`, kind: 'daily', masthead: 'Studio Daily' })).reverse();
  await page.route('**/api/workspaces/*/team-members/issues', route => route.fulfill({
    json: route.request().url().includes(secondWorkspace.id) ? [singleIssue, emptyIssue, missingIssue]
      : [...dailies, rankedIssue, referenceIssue, issue, priorIssue],
  }));
  await page.route(`**/api/workspaces/${secondWorkspace.id}/team-members**`, route => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith('/issues')) return route.fallback();
    return route.fulfill({ json: path.endsWith('/team-members') ? { teamMembers: [] } : path.endsWith('/budget') ? {} : [] });
  });
  await page.route(url => url.pathname === '/api/magazine' || url.pathname.startsWith('/api/magazine/'), route => {
    const url = new URL(route.request().url());
    const [, , , scope, slug, tail] = url.pathname.split('/').map(decodeURIComponent);
    if (!scope) return route.fulfill({ json: { articles: [] } });
    const edition = scope === singleIssue.articles[0].scope ? singleIssue
      : slug === 'pipeline' ? referenceIssue : rankedIssue;
    const article = edition.articles.find(entry => entry.slug === slug);
    if (!article) return route.fulfill({ status: 404, json: {} });
    if (tail === 'history') return route.fulfill({ json: { revisions: [] } });
    const revision = Number(url.searchParams.get('revision') ?? 3);
    const author = { principal: article.teamMember, teamMember: article.teamMember, roleId: article.teamMemberId };
    return route.fulfill({ json: {
      ...article, revision, currentRevision: 3, kind: 'report', author, authors: [author],
      title: revision === 2 ? article.title : 'Corrected article head', body: 'Published report body.',
      updatedAt: edition.publishedAtUtc, pinned: false, sources: [],
      items: edition.sections.find(section => section.roleId === slug)?.stories.map(story => ({
        id: story.id, headline: story.title, importance: story.importance,
        howDerived: 'Why this score: the frozen measurement supports the finding.',
        evidence: story.evidence, proposal: story.proposal, needsOwner: story.needsOwner,
      })),
    } });
  });
}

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

async function setup(page: Page, options: { failStop?: boolean; holdDecision?: boolean; inactiveTeamMembers?: Set<string>; researchCatalogue?: boolean; reportIssues?: boolean; retiredTeamMember?: boolean; owner?: boolean; operator?: boolean; instanceTeam?: boolean; names?: boolean; releaseManager?: boolean; platform?: boolean } = {}): Promise<Fixture> {
  await page.route(url => url.pathname === '/healthz', route => route.fulfill({ status: 200, contentType: 'text/plain', body: 'Healthy' }));
  let instances = options.names
    ? [qualityInstance('PROJ-002', 'AGT', 120, 'Quinn'), qualityInstance('PROJ-003', 'Website', 180, 'River', 'WEB')]
    : [qualityInstance('PROJ-002', 'AGT', 120), qualityInstance('PROJ-003', 'Website', 180)];
  if (options.releaseManager) instances = [...instances, releaseManagerInstance];
  if (options.platform) instances = [...instances, platformInstance];
  let items: (ReturnType<typeof initialItems>[number] & { environmentPaths?: string[] })[] = options.instanceTeam ? [
    { ...initialItems()[0], teamMemberId: 'prs_proj-002', title: 'AGT review gap' },
    { ...initialItems()[1], teamMemberId: 'prs_proj-003', title: 'Website review gap' },
  ] : initialItems();
  if (options.platform) items = [...items,
    { ...baseItem, id: 'platform-upgrade', teamMemberId: 'prs_platform', roleId: 'platform', kind: 'proposal',
      title: 'Update the hosting k3s plan', body: 'Pin the reviewed k3s version in the hosting upgrade plan.',
      importance: 67, state: 'draft', environmentPaths: ['clusters/hosting/infrastructure/k3s/upgrade.yaml'] },
    { ...baseItem, id: 'platform-family', teamMemberId: 'prs_platform', roleId: 'platform', kind: 'decision-request',
      title: 'Approve the Family manifest change', body: 'Update the pinned Family release. Without approval, nothing changes.',
      importance: 72, state: 'open', environmentPaths: ['clusters/hosting/apps/family/release.env'] },
  ];
  let ratings: { reportId: string; rating: string }[] = [];
  let releaseStop: (() => void) | undefined;
  let releaseDecision: (() => void) | undefined;
  const decisions: { itemId: string; outcome: string }[] = [];
  // A connected hub keeps the offline guard from blocking the page's POSTs.
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'team-mock', connectionToken: 'team-mock',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }] } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    let keepAlive: ReturnType<typeof setInterval> | undefined;
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) {
        socket.send('{}\u001e');
        keepAlive ??= setInterval(() => socket.send('{"type":6}\u001e'), 5000);
      }
    });
    socket.onClose(() => clearInterval(keepAlive));
  });
  // Hermetic fallback for the shell's background polls; the page routes below take precedence.
  await page.context().route('**/api/**', route => {
    const path = new URL(route.request().url()).pathname;
    const json = (body: unknown) => route.fulfill({ json: body });
    if (path === '/api/decision-records') return json([]);
    if (path.endsWith('/milestones')) return json(fixtureMilestoneList([]));
    if (path === '/api/auth/iam/operator-agents') return json([]);
    if (path.endsWith('/focus-graph')) return json({
      project: project.displayName, focus: new URL(route.request().url()).searchParams.get('focus'),
      nodes: [], edges: [], facets: { kinds: [], areas: [], states: [], owners: [] },
      metric: { name: 'none', fromMs: null, untilMs: null }, budget: 50, budgetExceeded: false, hasRelations: false,
    });
    if (path === '/api/magazine/owner-notifications') return json({ notices: [] });
    if (path.startsWith('/api/versions/history/team-member/')) return json(settingsHistoryFixture);
    if (path === '/api/changes/preview') {
      const request = route.request().postDataJSON() as { kind: string; id: string };
      return json({ ...modelChangePreview, id: 'c'.repeat(32), kind: request.kind, objectId: request.id, weeklyCost: null,
        usedBy: [{ kind: 'team-member', id: 'prs_proj-003', label: 'Quality · Website', detail: 'Reads them on every run' }],
        openCards: [], runningDecisions: [] });
    }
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
  await stubMockedStudioSession(page, { auth: false, shellReads: false });
  const projects = options.instanceTeam ? qualityProjects : options.researchCatalogue ? [project, { ...project, id: 'PROJ-003', displayName: 'Operations',
    shortCode: 'OPS', storageLocation: '/tmp/operations-project' }] : [project];
  await page.route(url => ['/api/v1/workspaces', '/api/workspaces'].includes(url.pathname),
    route => route.fulfill({ json: [{ ...workspace, projects }, ...(options.reportIssues ? [secondWorkspace] : [])] }));
  await page.route(url => url.pathname === '/api/v1/projects', route => route.fulfill({ json: projects }));
  await page.route('**/api/v1/studio/board*', route => route.fulfill({ json: { backlog: [], preparation: [], orchestratorPrep: [], ready: [], progress: [], failedPickup: [], codeNotComplete: [], review: [], autoReview: [], humanReview: [], escalated: [], completed: [], archive: [], gitStateAt: null, stale: false } }));
  const security = makeEntry('security-officer', 'Security officer', 'security', 160000);
  security.descriptor.charter = 'Find security weaknesses in what the team builds: code, dependencies, permissions, '
    + 'review security findings and injection paths in prompts and tools. Report each weakness with evidence and a fix proposal. '
    + 'Never exploit a weakness, read a secret value or change a permission yourself.';
  if (options.instanceTeam) {
    await page.route('**/api/admin/instructions/team-members/quality-lead', route => route.fulfill({
      json: { teamMemberId: 'quality-lead', title: 'Quality lead', owned: [], reads: [], history: { state: 'ready', refreshedAt: null, reason: null, releasesKnown: true } },
    }));
  }
  await page.route('**/api/workspaces/ws-demo/team-members**', (route: Route) => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith('/issues/weekly-2026-11-09/export')) return route.fulfill({ contentType: 'text/html', body: exportedHtml });
    if (path.endsWith('/decks')) return route.fulfill({ json: [deck] });
    if (path.endsWith('/decks/weekly-2026-11-09/export')) return route.fulfill({ contentType: 'text/html', body: '<html><body>Weekly review</body></html>' });
    if (path.endsWith('/issues')) return route.fulfill({ json: [issue, priorIssue] });
    if (path.endsWith('/decision-lessons')) return route.fulfill({ json: [] });
    if (path.endsWith('/sheet')) return route.fulfill({ json: { experience: 72.4, rank: 'Member',
      sessions: [
        { key: 's-3', wakeCause: 'base-rhythm', state: 'failed', reason: 'response-schema-invalid', createdAtUtc: '2026-12-27T04:00:00Z',
          lastNoCallAtUtc: null, noCalls: [], refusedAnswers: [{ id: 'answer-1', atUtc: '2026-12-27T04:01:00Z',
            detail: '$.figures[0].value: number expected', url: '/api/workspaces/ws-demo/team-members/mira/refused-answers/answer-1' },
            { id: 'answer-2', atUtc: '2026-12-27T04:02:00Z', detail: longAnswerDetail, url: null }] },
        { key: 's-2', wakeCause: 'base-rhythm', state: 'admitted', reason: null, createdAtUtc: '2026-12-27T03:00:00Z',
          lastNoCallAtUtc: '2026-12-27T03:05:00Z', noCalls: [{ atUtc: '2026-12-27T03:01:00Z', reason: 'member-not-onboarded' }] },
        { key: 's-1', wakeCause: 'base-rhythm', state: 'failed', reason: 'runner-lease-unclaimed', createdAtUtc: '2026-12-27T02:21:58Z',
          lastNoCallAtUtc: '2026-12-27T02:52:00Z', noCalls: [{ atUtc: '2026-12-27T02:22:00Z', reason: 'no-model-route' }] },
      ],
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
    if (options.instanceTeam && path.endsWith('/instances') && route.request().method() === 'POST') {
      expect(route.request().postDataJSON()).toEqual({ roleId: qualityRole.id, place: { kind: 'project', id: 'PROJ-004' } });
      const instance = qualityInstance('PROJ-004', 'Tools', 120, options.names ? 'Quinn' : undefined);
      instances = [...instances, instance];
      return route.fulfill({ status: 201, json: instance });
    }
    if (options.instanceTeam && path.endsWith('/instances/prs_proj-003/identity')) {
      const identity = route.request().postDataJSON();
      expect(identity).toEqual({ displayName: 'Harper' });
      const previous = instances[1];
      instances[1] = { ...previous, displayName: identity.displayName, name: identity.displayName,
        handle: '@harper-web', previousHandles: [previous.handle],
        nameHistory: [{ at: stamp, actor: 'owner', action: 'rename', oldName: 'River', newName: 'Harper' }] };
      return route.fulfill({ json: instances[1] });
    }
    if (path.endsWith('/profile')) {
      const current = instances.find(instance => path.endsWith(`/instances/${instance.instanceId}/profile`));
      const names = current?.name === 'Harper' ? [
        { name: 'Harper', handle: '@harper-web', fromUtc: stamp, toUtc: null, actor: 'owner' },
        { ...profileFixture.names[0], toUtc: stamp },
        profileFixture.names[1],
      ] : profileFixture.names;
      return route.fulfill({ json: { ...profileFixture, names } });
    }
    if (options.names && path.endsWith('/instances/prs_proj-003/log'))
      return route.fulfill({ json: { entries: [], nextBefore: null, nameHistory: instances[1].nameHistory } });
    if (path.endsWith('/attributes') && route.request().method() === 'PUT') return route.fulfill({ json: {} });
    if (path.endsWith('/reports/ratings')) return route.fulfill({ json: ratings });
    if (path.endsWith('/reports/r1/rating') && route.request().method() === 'POST') {
      if (!ratings.length) ratings = [{ reportId: 'r1', rating: (route.request().postDataJSON() as { rating: string }).rating }];
      return route.fulfill({ json: ratings[0] });
    }
    if (path.endsWith('/budget')) return route.fulfill({ json: { poolTokens: 400, usedTokens: 80, startUtc: stamp,
      endUtc: stamp, teamMembers: { mira: { allowanceTokens: 100, usedTokens: 30 }, aster: { allowanceTokens: 150, usedTokens: 50 } },
      goals: [{ instanceId: 'ws-demo:mira', teamMemberId: 'mira', project: project.id, key: 'AGT-G9', sessions: 5, tokens: 71_000 }] } });
    if (path.endsWith('/items')) return route.fulfill({ json: items });
    if (path.endsWith('/reports')) return route.fulfill({ json: [
      { id: 'r0', teamMemberId: 'mira', publishedAtUtc: new Date(Date.parse(stamp) - 3_600_000).toISOString(),
        state: 'stub', template: 'security-v1', reason: 'workspace-quota-warning',
        openItems: [{ itemId: 'prior', title: 'Prior finding', importance: 70 }], sourcesRead: [],
        sourcesMissing: ['cadence'], tokensUsed: 0, sessionsUsed: 0 },
      { id: 'r1', teamMemberId: 'mira', publishedAtUtc: stamp, state: 'published', template: 'security-v1',
        reason: 'completed', goalReports: [{ projectId: project.id, key: 'AGT-G2', state: 'healthy', trend: 'steady' }],
        openItems: [{ itemId: 'item-critical', title: 'Backup gap', importance: 97,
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
    if (options.instanceTeam)
      return route.fulfill({ json: { workspaceId: workspace.id,
        teamMembers: [qualityRole, ...(options.releaseManager ? [releaseManagerRole] : []),
          ...(options.platform ? [platformRole] : [])], instances } });
    if (options.researchCatalogue) return route.fulfill({ json: { workspaceId: 'ws-demo', teamMembers: [
      { ...security, source: 'catalogue', activation: null },
      ...(options.retiredTeamMember ? [{ ...makeEntry('retired', 'Retired officer', 'security', 100), source: 'catalogue',
        activation: { ...security.activation, state: 'retired' } }] : []),
    ] } });
    if (options.reportIssues) return route.fulfill({ json: { workspaceId: workspace.id, teamMembers: [] } });
    return route.fulfill({ json: { workspaceId: 'ws-demo', modelCategories: ['Economy', 'Balanced', 'Frontier'], teamMembers: [
      makeEntry('mira', 'Mira', 'security', 100), makeEntry('aster', 'Aster', 'security', 150),
      ...(options.operator ? [makeEntry('otto', 'Otto', 'fleet-operator', 100)] : [])]
      .map(entry => options.inactiveTeamMembers?.has(entry.id) ? { ...entry, activation: { ...entry.activation, state: 'inactive' } } : entry) } });
  });
  if (options.reportIssues) await stubReportIssues(page);
  await page.goto('/#/workspace/team?tab=people', { waitUntil: 'domcontentloaded', timeout: 60_000 });
  if (options.instanceTeam) {
    await expect(page.getByTestId('team-node-prs_proj-002')).toBeVisible({ timeout: 60_000 });
  } else if (options.retiredTeamMember) {
    await expect(page.getByTestId('team-node-retired')).toBeVisible({ timeout: 60_000 });
  } else if (options.researchCatalogue || options.reportIssues) {
    await expect(page.getByText('No team members are active in this workspace.')).toBeVisible({ timeout: 60_000 });
  } else {
    await expect(page.getByTestId('team-node-mira')).toBeVisible({ timeout: 60_000 });
  }
  return { releaseStop: () => releaseStop?.(), releaseDecision: () => releaseDecision?.(), decisions };
}

async function mockAssignmentFlow(page: Page): Promise<() => number> {
  const base = '/api/team-members/installation/assignments';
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
  await openManage(page);
  await page.getByRole('button', { name: 'Open assignments', exact: true }).click();
  await expect(panel).toContainText('Automated execution is unavailable.');
  await panel.getByRole('combobox', { name: 'Team member', exact: true }).selectOption('cost-controller');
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
  const base = '/api/team-members/installation/team';
  const date = '2026-11-28T08:00:00Z';
  const receiptKey = 'installation-model-watch/cost-controller/evidence-01';
  const period = { startUtc: '2026-11-23T08:00:00Z', endUtc: '2026-11-30T08:00:00Z', cutoffUtc: date, provisional: true };
  const makeRole = (id: string, title: string, state: string, grantState = 'standing'): InstallationRole => ({
    id, title, state, grantState, grantExpiresUtc: grantState === 'none' ? null : '2026-12-10T08:00:00Z',
    charter: 'Observe installation model routes and measure spend.', revision: grantState === 'none' ? null : 1,
    charterRevision: '2026.11.2', operations: state === 'shadow' || state === 'live' ? ['team-member.report.publish'] : [],
    available: id !== 'chief-of-staff',
  });
  const roster = [
    { ...makeRole('cost-controller', 'Cost controller', 'shadow'), instanceId: 'prs_cost', name: 'Sage', handle: '@sage-installation' },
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
    total: { id: 'cost-controller', title: 'Team member total', ceilingTokens: 180000, ceilingUsd: 6, spentTokens: 36000,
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
  await page.route('**/api/team-members/installation/instances/*/profile', route => route.fulfill({ json: profileFixture }));
  await page.route('**/api/team-members/installation/instances/prs_cost/identity', route => {
    expect(route.request().method()).toBe('PUT');
    expect(route.request().postDataJSON()).toEqual({ displayName: 'Robin' });
    roster[0] = { ...roster[0], name: 'Robin', handle: '@robin-installation' };
    return route.fulfill({ json: roster[0] });
  });
  mkdirSync(resultDir, { recursive: true });
  await page.screenshot({ path: join(resultDir, 'installation-team-workspace-entry.png') });
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  await openManage(page);
  await page.getByRole('button', { name: 'Open the team of the installation' }).click();
  const view = page.getByRole('article', { name: 'Sage · Cost controller · Installation', exact: true });
  await expect(view).toBeVisible();
  await expect(view).toContainText('@sage-installation');
  await expect(page.getByRole('navigation', { name: 'Installation roster' })).toContainText('Sage (Cost controller)');
  const headings = await view.getByRole('heading', { level: 3 }).allTextContents();
  // The member profile above the sections brings its own headings.
  expect(headings.slice(-5)).toEqual(['Goals', 'Open duties', 'Individual assignments', 'Last actions', 'Cost and tokens']);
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
  await expect(assignments.getByRole('combobox', { name: 'Team member', exact: true })).toHaveValue('cost-controller');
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
  await view.getByLabel('Name', { exact: true }).fill('Robin');
  await view.getByRole('button', { name: 'Rename', exact: true }).click();
  await expect(page.getByRole('article', { name: 'Robin · Cost controller · Installation', exact: true })).toContainText('@robin-installation');
  expect(pageErrors).toEqual([]);
  await page.getByRole('button', { name: '← Team' }).click();
  await expect(page.getByTestId('team-node-mira')).toBeVisible();
});

test('Owner rechecks a written card held under a cancelled assignment', async ({ page }) => {
  await setup(page, { owner: true });
  const base = '/api/team-members/installation/assignments';
  const roles = [{ id: 'quality-lead', title: 'Quality lead', areas: ['tests.flaky'], state: 'shadow' }];
  const draft = { teamMember: 'quality-lead', actionClass: 'research', scope: 'tests.flaky',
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
      reason: 'bounded-card-execution-unavailable', reservation: { card: 'team-member-assignment-1', project: 'PROJ-002' } }] } });
  });
  const panel = page.getByRole('region', { name: 'Installation assignments' });
  await openManage(page);
  await page.getByRole('button', { name: 'Open assignments', exact: true }).click();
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

const openMemberDetails = (page: Page) => page.getByTestId('team-member-details').getByRole('button', { name: 'Open member' }).click();
const openPage = (page: Page, name: 'People' | 'Manage') =>
  page.getByRole('group', { name: 'Team page' }).getByRole('button', { name, exact: true }).click();
const openManage = (page: Page) => openPage(page, 'Manage');
const openRoles = async (page: Page) => {
  await openManage(page);
  await page.getByRole('button', { name: 'Roles', exact: true }).click();
};
const openIssue = async (page: Page) => {
  await openManage(page);
  await page.getByRole('button', { name: 'Open the weekly issue' }).click();
};
const openMembersList = (page: Page) => page.getByRole('group', { name: 'Team views' }).getByRole('button', { name: 'List', exact: true }).click();
const openTeamMember = async (page: Page, id = 'mira') => {
  await page.getByTestId(`team-node-${id}`).click();
  await openMemberDetails(page);
  await expect(page.getByTestId('team-member-page')).toBeVisible();
};
/** The name opens the menu of the member and selects it; Escape leaves its details. */
const selectInList = async (page: Page, name: string | RegExp) => {
  await page.getByTestId('team-members-list').getByRole('button', { name }).click();
  await expect(page.getByTestId('member-menu-panel')).toBeVisible();
  await page.keyboard.press('Escape');
};
const openTab = (page: Page, name: string) => page.getByTestId('team-member-tabs').getByRole('button', { name }).click();

// The literal pre-token shorthand was invalid and left the browser button font intact.
// Assert each title directly: its regression occupied less than 0.1% of a viewport.
for (const width of [1440, 390]) {
  for (const theme of ['light', 'dark'] as const) {
    test(`Team roster member names use the shared type scale ${theme} ${width}`, async ({ page, browser }) => {
      await page.setViewportSize({ width, height: 900 });
      await setup(page);
      await openMembersList(page);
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
        expect.soft(actual.fontFamily, `${name} font`).toContain('Inter');
        expect.soft(Number.parseFloat(actual.fontSize), `${name} font size`).toBeGreaterThanOrEqual(11);
      }
      writeFileSync(join(resultDir, `team-title-${width}-${theme}.json`), JSON.stringify(measurements, null, 2));
    });
  }
}

test('Steering previews the scoped mandate and confirms with Owner verification', async ({ page }) => {
  let verified = false;
  let activated = false;
  const entry = makeEntry('steering', 'Steering', 'steering', 25000);
  await page.route('**/api/auth/status', route => route.fulfill({ json: {
    profile: 'networked', bootstrapRequired: false, authenticated: true,
    user: { id: 'owner', role: 'owner', hasFactor: true, hasPasskey: false, projects: [] },
  } }));
  await setup(page, { owner: true });
  await page.route('**/api/workspaces/ws-demo/team-members', route => route.fulfill({ json: {
    workspaceId: workspace.id,
    teamMembers: [{ ...entry, source: 'catalogue', activation: activated ? { ...entry.activation, state: 'shadow' } : null }],
  } }));
  await page.route('**/team-members/steering/activation-preview', route => route.fulfill({ json: {
    workspaceId: workspace.id, projectName: project.displayName, confirmation: 'scope-confirmation',
    scope: { projectId: project.id, repository: 'git.example.test/team/builds', area: 'build.gates',
      allowedPaths: ['.agent-studio/project.yml', '.agent-studio/build/canary.sh'],
      allowance: { tokensPerWeek: 25000, sessionsPerWeek: 1, proposalsPerWeek: 1, draftCardsPerWeek: 1, minutesPerSession: 15 },
      descriptorRevision: '2026.12.1', roleRevision: '2026.12.1', grantRevision: '2026.12.1' },
    evidence: [
      { source: 'gate-stage-receipts', status: 'retained-stage-receipts', retainedCount: 3, latestAtUtc: stamp },
      { source: 'verification-receipts', status: 'retained-green-receipts', retainedCount: 2, latestAtUtc: stamp },
      { source: 'fleet-operator-cases', status: 'retained-cases', retainedCount: 4, latestAtUtc: stamp },
      { source: 'reliability-reports', status: 'retained-reports', retainedCount: 1, latestAtUtc: stamp },
    ],
  } }));
  await page.route('**/api/auth/step-up', route => {
    expect(route.request().postDataJSON()).toMatchObject({ code: '123456', purpose: { action: 'team-member.change',
      path: `/api/workspaces/${workspace.id}/team-members/steering/activate`, body: '{"steeringConfirmation":"scope-confirmation"}' } });
    verified = true;
    return route.fulfill({ status: 204 });
  });
  await page.route('**/team-members/steering/activate', route => {
    expect(route.request().postDataJSON()).toEqual({ steeringConfirmation: 'scope-confirmation' });
    if (!verified) return route.fulfill({ status: 403, json: { error: 'step-up-required' } });
    verified = false;
    activated = true;
    return route.fulfill({ json: {} });
  });

  await page.reload({ waitUntil: 'domcontentloaded' });
  await openRoles(page);
  await page.getByRole('button', { name: 'Preview Steering activation' }).click();
  const preview = page.getByRole('region', { name: 'Steering activation preview' });
  await expect(preview).toContainText('Demo Project (PROJ-002)');
  await expect(preview).toContainText('.agent-studio/project.yml');
  await expect(preview).toContainText('25,000 tokens');
  await expect(preview).toContainText('3 receipts in the last seven UTC dates');
  await expect(preview).toContainText('2 retained green receipts');
  await expect(preview).toContainText('4 gate cases');
  await expect(preview).toContainText('1 report linked to this project');
  expect(activated).toBe(false);

  mkdirSync(resultDir, { recursive: true });
  for (const [width, height] of [[1440, 1000], [390, 844]]) {
    await page.setViewportSize({ width, height });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await preview.screenshot({ path: join(resultDir, `steering-preview-${width}-${theme}--mocked.png`) });
    }
  }

  const confirm = preview.getByRole('button', { name: 'Confirm Steering activation' });
  await confirm.click();
  await expect(page.getByRole('alert')).toContainText('Verify again');
  await expect(page.getByTestId('step-up-action')).toContainText('You confirm: activate Steering in');
  await page.getByLabel('Authenticator or recovery code').fill('123456');
  await page.getByRole('button', { name: 'Verify code' }).click();
  await expect(page.getByLabel('Authenticator or recovery code')).toHaveCount(0);
  await confirm.click();
  await page.getByRole('button', { name: '← Team' }).click();
  await openPage(page, 'People');
  await expect(page.getByTestId('team-node-steering')).toContainText('Shadow');
  expect(verified).toBe(false);
});

test('Owner verification for team member activation follows the server response', async ({ page }) => {
  const inactive = new Set(['mira', 'aster']);
  let verified = false;
  let verifications = 0;
  let passkeyRequests = 0;
  await page.route('**/api/auth/status', route => route.fulfill({ json: {
    profile: 'networked', bootstrapRequired: false, authenticated: true,
    user: { id: 'owner', role: 'owner', hasFactor: true, hasPasskey: false, projects: [] },
  } }));
  await setup(page, { inactiveTeamMembers: inactive });
  await page.route('**/api/auth/passkeys/step-up-options', route => {
    passkeyRequests++;
    return route.fulfill({ status: 400, json: {} });
  });
  await page.route('**/api/auth/step-up', route => {
    expect(route.request().postDataJSON()).toMatchObject({ code: '123456', purpose: { action: 'team-member.change', method: 'POST', body: '{}' } });
    verified = true;
    verifications++;
    return route.fulfill({ status: 204 });
  });
  await page.route('**/team-members/*/activate', route => {
    if (!verified) return route.fulfill({ status: 403, json: { error: 'step-up-required' } });
    const id = new URL(route.request().url()).pathname.split('/').at(-2)!;
    inactive.delete(id);
    verified = false; // The production activation route consumes the proof.
    return route.fulfill({ status: 200, json: {} });
  });
  await openRoles(page);
  const catalogue = page.getByRole('region', { name: 'Agent roles', exact: true });
  const activate = catalogue.getByRole('button', { name: 'Activate in workspace', exact: true });
  await expect(catalogue.getByRole('button', { name: 'Use passkey' })).toHaveCount(0);
  // The dialog opens for the refused action and names it; there is none before.
  await expect(catalogue.getByTestId('step-up-action')).toHaveCount(0);
  await activate.first().click();
  await expect(page.getByRole('alert')).toContainText('Verify again');
  await expect(catalogue.getByTestId('step-up-action')).toContainText('You confirm: activate ');
  expect(passkeyRequests).toBe(0);
  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await catalogue.screenshot({ path: join(resultDir, `team-member-verification-${theme}--mocked.png`) });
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

test('the budget row equals the visible cards; Stop all paints at once and rolls back on failure', async ({ page }) => {
  const fixture = await setup(page, { failStop: true });
  await openManage(page);
  await expect(page.getByTestId('team-used')).toHaveText('80');
  await expect(page.getByTestId('team-allocated')).toHaveText('250');
  await expect(page.getByTestId('team-pool')).toHaveText('400');
  await page.getByTestId('team-stop-all').click();
  await openPage(page, 'People');
  await expect(page.getByTestId('team-node-mira')).toContainText('Not activated');
  await expect(page.getByTestId('team-node-aster')).toContainText('Not activated');
  fixture.releaseStop();
  await expect(page.getByRole('alert')).toContainText('previous state has been restored');
  await expect(page.getByTestId('team-node-mira')).toContainText('Active');
});

test('the team renewal names the member without an access identity and links to its page', async ({ page }) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
  await setup(page, { instanceTeam: true, names: true });
  const expiresAt = new Date(2027, 0, 3, 10, 40).toISOString();
  await page.route('**/api/workspaces/ws-demo/team-members/renew-grants', route => route.fulfill({ json: {
    grants: [{ principalId: 'opa_quinn', expiresAt }],
    skipped: [{ instanceId: 'prs_proj-003', displayName: 'River', roleTitle: 'Quality lead', reason: 'team-member-principal-not-found' }],
  } }));
  await page.route('**/api/workspaces/ws-demo/skills', route => route.fulfill({ json: [] }));
  await page.route('**/api/versions/history/team/ws-demo', route => route.fulfill({ json: { kind: 'team', id: 'ws-demo', current: null, entries: [] } }));
  await openManage(page);
  const permission = page.getByTestId('manage-permission-row');
  await permission.getByRole('button', { name: 'Renew for 7 days' }).click();
  const status = permission.getByTestId('team-grant-renewal');
  await expect(status).toContainText('Renewed for 1 member until 3 January, 10:40.');
  await expect(status).toContainText('River (Quality lead) has no access identity. Deactivate and activate this member.');
  await expect(page.getByRole('alert')).toHaveCount(0);

  mkdirSync(resultDir, { recursive: true });
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      // The page around the row shows the distance to the next one.
      await permission.evaluate(element => element.scrollIntoView({ block: 'center' }));
      await page.screenshot({ path: join(resultDir, `team-grant-renewal-${theme}-${width}.png`) });
    }
    expect(await status.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
  }
  await status.getByRole('link', { name: 'River' }).click();
  await expect(page).toHaveURL(/#\/workspace\/team\/prs_proj-003/);
  await expect(page.getByTestId('team-member-page').getByRole('heading', { level: 1 })).toContainText('River');
  expect(errors).toEqual([]);
});

test('member sheet shows goal sessions below the weekly allowance only for a goal lead', async ({ page }) => {
  await setup(page);
  const details = page.getByTestId('team-member-details');
  await page.getByTestId('team-node-mira').click();
  const line = details.getByTestId('member-goal-budget');
  await expect(line).toHaveText('Goal AGT-G9: 5 sessions, 71,000 tokens this week');
  const allowance = details.getByText('Weekly allowance');
  expect((await line.boundingBox())!.y).toBeGreaterThan((await allowance.boundingBox())!.y);
  await page.getByTestId('team-node-aster').click();
  await expect(details.getByRole('heading', { name: 'Aster', exact: true })).toBeVisible();
  await expect(details.getByText('Weekly allowance')).toBeVisible();
  await expect(details.getByTestId('member-goal-budget')).toHaveCount(0);

  await page.setViewportSize({ width: 390, height: 844 });
  await page.getByTestId('team-node-mira').click();
  await expect(line).toBeVisible();
  const wrapped = await line.evaluate(element => ({ scroll: element.scrollWidth, client: element.clientWidth,
    right: element.getBoundingClientRect().right }));
  expect(wrapped.scroll).toBeLessThanOrEqual(wrapped.client);
  expect(wrapped.right).toBeLessThanOrEqual(390);
  mkdirSync(resultDir, { recursive: true });
  for (const [width, height] of [[1440, 900], [390, 844]]) {
    await page.setViewportSize({ width, height });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await line.scrollIntoViewIfNeeded();
      await expect(line).toBeVisible();
      await details.screenshot({ path: join(resultDir, `member-goal-budget-${width}-${theme}.png`) });
    }
  }
});

test('presenter deck shows two slides in both themes with readable contrast', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await setup(page);
  await openIssue(page);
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
  await page.keyboard.press('Escape');
  await expect(page.getByTestId('deck-viewer')).toBeHidden();
  await expect(page.getByTestId('deck-open')).toBeFocused();
  const download = page.waitForEvent('download');
  await page.getByRole('button', { name: 'Export deck HTML' }).click();
  expect((await download).suggestedFilename()).toBe('weekly-2026-11-09-owner.html');

});

test('a resolved Critical item loses acute styling immediately, without a reload', async ({ page }) => {
  const fixture = await setup(page, { holdDecision: true });
  await expect(page.getByTestId('team-member-details').getByText('97', { exact: true })).toBeVisible();
  await openTeamMember(page);
  await page.getByLabel('State').selectOption('all');
  const critical = page.getByTestId('team-member-item-item-critical');
  await expect(critical).toHaveClass(/team-item--critical/);
  const navigations: string[] = [];
  page.on('framenavigated', frame => { if (frame === page.mainFrame()) navigations.push(frame.url()); });
  await critical.getByRole('button', { name: 'Resolve' }).click();
  // The decision response is still held: the acute tone must already be gone.
  await expect(critical).not.toHaveClass(/team-item--critical/);
  await expect(critical.getByTestId('status-indicator')).toHaveText('Resolved');
  fixture.releaseDecision();
  await expect.poll(() => fixture.decisions).toEqual([{ itemId: 'item-critical', outcome: 'resolved' }]);
  await page.getByRole('button', { name: '← Team' }).click();
  await expect(page.getByTestId('team-member-details').getByText('62', { exact: true })).toBeVisible();
  expect(navigations.filter(url => !url.includes('#/workspace/team'))).toEqual([]);
});

test('a deferred proposal stays decidable and decisions post the scout outcome', async ({ page }) => {
  const fixture = await setup(page);
  await openTeamMember(page);
  await openTab(page, 'Proposals');
  await expect(page.getByTestId('team-member-tabs').getByRole('button', { name: 'Proposals' })).toHaveAttribute('aria-pressed', 'true');
  const deferred = page.getByRole('article').filter({ hasText: 'Rotate the deploy token monthly' });
  await expect(deferred.getByTestId('status-indicator')).toHaveText('Deferred');
  await expect(deferred).toContainText('until');
  await expect(deferred.getByRole('button', { name: 'Accept' })).toBeEnabled();
  await deferred.getByRole('button', { name: 'Accept' }).click();
  await expect.poll(() => fixture.decisions).toEqual([{ itemId: 'prop-deferred', outcome: 'accepted' }]);
  await expect(deferred.getByRole('button', { name: 'Accept' })).toHaveCount(0);
});

test('Ask opens the in-app chat for the team member', async ({ page }) => {
  await setup(page);
  await openTeamMember(page);
  await page.getByTestId('team-member-ask').click();
  await expect(page.getByTestId('orch-side-sheet')).toBeVisible();
});

test('team member page shows the next wake and its cause', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await setup(page);
  const atUtc = '2026-12-10T12:00:00Z';
  let cause = 'base-rhythm';
  await page.route('**/api/workspaces/*/team-members/*/sheet', route =>
    route.fulfill({ json: { nextWake: { atUtc, cause } } }));
  for (const [value, label] of [['base-rhythm', 'Base rhythm'], ['self-set', 'Self-set'], ['alarm', 'Alarm']]) {
    cause = value;
    if (value !== 'base-rhythm') await page.getByRole('button', { name: '← Team', exact: true }).click();
    await openTeamMember(page);
    const wake = page.getByTestId('team-member-next-wake');
    await expect(wake).toContainText(label);
    await expect(wake.locator('time')).toHaveAttribute('datetime', atUtc);
    if (value === 'alarm') {
      for (const width of [1280, 390]) {
        await page.setViewportSize({ width, height: 900 });
        for (const theme of ['light', 'dark'] as const) {
          await setTheme(page, theme);
          await page.getByTestId('team-member-page').screenshot({ path: join(resultDir, `team-member-next-wake-${theme}-${width}.png`) });
        }
      }
    }
  }
});

test('character sheet shows distinct time-window and revision statistics in both themes', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await page.setViewportSize({ width: 1280, height: 900 });
  await setup(page);
  await openTeamMember(page);
  await openTab(page, 'Sheet');
  const sheet = page.getByTestId('team-member-sheet');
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
  const sessions = sheet.getByTestId('team-member-sessions');
  await expect(sessions.getByText('No host took this session within 30 minutes.')).toBeVisible();
  await expect(sessions.getByText('The host offers no model that this member may use.')).toBeVisible();
  await expect(sessions.getByText('The hiring of this member is not finished.')).toBeVisible();
  await expect(sessions.getByText('The answer had the wrong format: $.figures[0].value: number expected')).toBeVisible();
  await expect(sessions.getByText(longAnswerDetail)).toBeVisible();
  await expect(sessions.getByTestId('team-member-refused-answer'))
    .toHaveAttribute('href', '/api/workspaces/ws-demo/team-members/mira/refused-answers/answer-1');
  await expect(sessions.getByTestId('status-indicator').nth(1)).toHaveAttribute('data-tone', 'neutral');
  await expect(sessions.getByTestId('status-indicator').last()).toHaveAttribute('data-tone', 'warning');
  for (const [size, width] of [['phone', 390], ['desktop', 1280]] as const) {
    await page.setViewportSize({ width, height: 900 });
    expect(await sessions.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await sessions.scrollIntoViewIfNeeded();
      await sessions.screenshot({ path: join(resultDir, `team-member-sheet-sessions-${size}-${theme}--mocked.png`) });
      await page.screenshot({ path: join(resultDir, `team-member-sheet-sessions-page-${size}-${theme}--mocked.png`) });
    }
  }
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ path: join(resultDir, `team-member-sheet-${theme}--mocked.png`), fullPage: true });
    await derivedRecord.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(resultDir, `team-member-sheet-stats-${theme}--mocked.png`), fullPage: true });
    await legacy.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(resultDir, `team-member-sheet-revisions-${theme}--mocked.png`), fullPage: true });
    await sheet.getByText('Character sheet').scrollIntoViewIfNeeded();
  }
});

test('value panel links misses and outcomes; one report rating stays a count', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await setup(page);
  await openTeamMember(page);
  await openTab(page, 'Sheet');
  const value = page.getByTestId('team-member-value');
  await expect(value).toContainText('112.5 per 100,000 tokens');
  await expect(value).toContainText('team median 80');
  await expect(value.getByRole('link', { name: 'Credential incident' })).toHaveAttribute('href', '#/tasks/INC-1');
  await expect(value.getByRole('link', { name: 'Fix backup' })).toHaveAttribute('href', '#/tasks/AGT-10');
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await value.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(resultDir, `team-member-value-${theme}--mocked.png`), fullPage: true });
  }
  await page.setViewportSize({ width: 390, height: 844 });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await value.scrollIntoViewIfNeeded();
    await page.screenshot({ path: join(resultDir, `team-member-value-mobile-${theme}--mocked.png`), fullPage: true });
  }
  await openTab(page, 'Reports');
  const completed = page.getByTestId('team-member-report-r1');
  const refusal = page.getByTestId('team-member-report-r0');
  await expect(completed).toContainText('Published report');
  await expect(completed.getByRole('list', { name: 'Owned goals' })).toContainText('AGT-G2 · healthy · steady');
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
      await page.screenshot({ path: join(resultDir, `team-member-reports-${width}-${theme}.png`), fullPage: true });
    }
  }
  await openTab(page, 'Sheet');
  await expect(value).toContainText('1 Useful');
});

test('monthly issue review shows each team member and Owner suggestions', async ({ page }) => {
  await setup(page);
  await openIssue(page);
  const review = page.getByTestId('monthly-team-review');
  await expect(review).toContainText('Monthly team review · 2026-10');
  await expect(review).toContainText('Mira · security');
  await expect(review.getByRole('link', { name: 'Credential incident' })).toHaveAttribute('href', '#/tasks/INC-1');
  await expect(review).toContainText('Suggestions require an Owner decision.');
});

test('shows project member names, renames by the owner and finds the old name', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  await setup(page, { owner: true, instanceTeam: true, names: true });
  await openMembersList(page);
  const group = page.getByTestId('team-members-list');
  await expect(group.getByRole('button', { name: 'Quinn (Quality)' })).toBeVisible();
  await expect(group.getByRole('button', { name: 'River (Quality)' })).toBeVisible();
  await expect(group.getByTestId('team-card-prs_proj-002')).toContainText('@quinn-agt');
  await expect(group.getByTestId('team-card-prs_proj-003')).toContainText('@river-web');

  for (const [size, width] of [['desktop', 1440], ['phone', 390]] as const) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      const fits = await group.evaluate(element => element.scrollWidth <= element.clientWidth);
      expect(fits).toBe(true);
      await group.scrollIntoViewIfNeeded();
      await page.screenshot({ path: join(resultDir, `naming-team-${size}-${theme}.png`) });

      await selectInList(page, 'Quinn (Quality)');
      await openMemberDetails(page);
      const heading = page.getByRole('heading', { name: 'Quinn · Quality lead · AGT', exact: true });
      await expect(heading).toBeVisible();
      await expect(page.getByTestId('team-member-page')).toContainText('@quinn-agt');
      await openTab(page, 'Charter');
      await expect(page.getByLabel('Name', { exact: true })).toHaveValue('Quinn');
      await page.getByTestId('team-member-page').screenshot({ path: join(resultDir, `naming-member-${size}-${theme}.png`) });
      await page.getByRole('button', { name: '← Team' }).click();
      await openMembersList(page);
      await expect(group.getByRole('button', { name: 'River (Quality)' })).toBeVisible();
    }
  }

  await selectInList(page, 'River (Quality)');
  await openMemberDetails(page);
  await expect(page.getByText('Website review gap')).toBeVisible();
  await expect(page.getByText('AGT review gap')).toHaveCount(0);
  await openTab(page, 'Charter');
  await page.getByLabel('Name', { exact: true }).fill('Harper');
  await page.getByRole('button', { name: 'Rename', exact: true }).click();
  await expect(page.getByRole('heading', { name: 'Harper · Quality lead · WEB', exact: true })).toBeVisible();
  await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);

  const names = page.getByRole('region', { name: 'Name history' }).getByRole('listitem');
  await expect(names.first()).toContainText('@harper-web');
  await expect(names.nth(1)).toContainText('@river-web');
  await page.getByRole('button', { name: '← Team' }).click();
  await openMembersList(page);
  const search = page.getByRole('searchbox', { name: 'Find a team member' });
  await search.fill('river');
  await expect(group.getByRole('button', { name: 'Harper (Quality)' })).toBeVisible();
  await expect(group.getByRole('button', { name: 'Quinn (Quality)' })).toHaveCount(0);
  await search.clear();

  await openRoles(page);
  const projectPicker = page.getByRole('combobox', { name: 'Project', exact: true });
  await expect(projectPicker.getByRole('option', { name: 'Tools' })).toHaveCount(1);
  await expect(projectPicker.getByRole('option', { name: 'Website' })).toHaveCount(0);
  await projectPicker.selectOption('PROJ-004');
  await page.getByRole('button', { name: 'Create project Team member' }).click();
  await expect(projectPicker.getByRole('option', { name: 'Tools' })).toHaveCount(0);
  await page.getByRole('button', { name: '← Team' }).click();
  await openPage(page, 'People');
  await openMembersList(page);
  await expect(group.getByTestId('team-card-prs_proj-004')).toContainText('Quinn (Quality)');
  expect(pageErrors).toEqual([]);
});

/** A member of the People page with its place and state. */
const agent = (id: string, name: string, role: string, state: string, projectId?: string) => {
  const base = makeEntry(id, name, id, 40_000);
  const descriptor = { ...base.descriptor, title: role, charter: 'Reviews evidence, records findings and proposes changes for the workspace.',
    model: { capabilityClass: 'Balanced', thinking: 'medium' } };
  return { ...base, title: role, descriptor, activation: { ...base.activation, instanceId: id, name, displayName: name,
    handle: '@' + name.toLowerCase(), state, activationRevision: 3, descriptor,
    place: projectId ? { kind: 'project', id: projectId } : { kind: 'workspace', id: workspace.id } } };
};
const reporting = (from: string, to: string) => ({ kind: 'reports-to', from, to });
const teamState = (roles: ReturnType<typeof agent>[], relations: { kind: string; from: string; to: string }[]) => ({
  scope: { workspaceId: workspace.id }, owner: 'Studio Owner', version: 'a'.repeat(40), roles: [], operations: [], workspaceMembers: [],
  members: roles.map(({ activation, descriptor }) => ({
    id: activation.instanceId, name: activation.name, handle: activation.handle, previousHandles: [],
    roleId: activation.roleId, role: descriptor.title, revision: '1', state: activation.state, place: activation.place, grantable: [],
  })),
  definition: { schemaVersion: 1, members: roles.map(role => role.id), relations, rights: [] as Record<string, unknown>[] },
});

test('People shows the saved chart, selects members, and opens existing Team workflows', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await setup(page, { owner: true });
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });

  const roles = [
    agent('quinn', 'Quinn', 'Quality lead', 'active'),
    agent('morgan', 'Morgan', 'Team lead', 'active'),
    agent('mara', 'Mara', 'Architecture lead', 'active'),
    agent('rowan', 'Rowan', 'Card steward', 'shadow'),
    agent('sam', 'Sam', 'Second opinion', 'active'),
    agent('avery', 'Avery', 'Design lead', 'active'),
    agent('ellis', 'Ellis', 'Organisation', 'inactive', project.id),
    agent('noa', 'Noa', 'Cost', 'active', project.id),
    agent('jules', 'Jules', 'Delivery flow', 'active', project.id),
  ];
  const newest = 'a'.repeat(40);
  const old = 'b'.repeat(40);
  const teamScope = { workspaceId: workspace.id };
  const team = teamState(roles, [
    reporting('morgan', 'owner'), ...roles.filter(role => role.id !== 'morgan' && role.activation.place.kind === 'workspace')
      .map(role => reporting(role.id, 'morgan')),
    { kind: 'second-opinion-for', from: 'sam', to: 'quinn' }]);
  team.definition.rights = [{ decisionKind: 'review.release', right: 'with-second-opinion', holder: '@quinn', team: teamScope }];
  const history = {
    kind: 'team', id: workspace.id, current: newest,
    entries: [
      { version: newest, number: 6, atUtc: '2026-12-12T10:15:00Z', change: { ...settingsHistoryFixture.entries[0].change,
        question: 'Update Team reporting lines', actor: 'Studio Owner' } },
      { version: old, number: 5, atUtc: '2026-11-20T08:00:00Z', change: null },
    ],
  };
  await page.route('**/api/workspaces/ws-demo/team/load', route => {
    expect(route.request().method()).toBe('POST');
    return route.fulfill({ json: team });
  });
  await page.route('**/api/projects/PROJ-002/team/load', route => route.fulfill({ json: {
    ...team, scope: { ...teamScope, projectId: project.id }, definition: {
      ...team.definition, rights: [], relations: roles.filter(role => role.activation.place.kind === 'project')
        .map(role => ({ ...reporting(role.id, 'morgan'), targetTeam: 'workspace' })),
    },
  } }));
  await page.route('**/api/versions/history/team/ws-demo', route => route.fulfill({ json: history }));
  let savedCategory: string | undefined;
  await page.route('**/api/workspaces/ws-demo/team-members', route => route.fulfill({
    json: { teamMembers: roles, modelCategories: ['Economy', 'Balanced', 'Frontier'],
      instances: roles.map(({ activation }) => activation.instanceId === 'mara' && savedCategory ? {
        ...activation, activationRevision: 4, settings: { attributes: { modelCategory: savedCategory } },
      } : activation),
    },
  }));
  await page.route('**/api/changes/preview', route => {
    expect(route.request().postDataJSON()).toEqual({ kind: 'team-member', id: 'mara', workspaceId: workspace.id,
      change: { action: 'settings', modelCategory: 'Frontier' } });
    return route.fulfill({ json: { ...modelChangePreview, objectId: 'mara' } });
  });
  await page.route('**/api/workspaces/ws-demo/team-members/mara/attributes', route => {
    expect(route.request().method()).toBe('PUT');
    expect(route.request().headers()['x-change-preview']).toBe(modelChangePreview.id);
    savedCategory = route.request().postDataJSON().attributes.modelCategory;
    return route.fulfill({ json: {} });
  });
  await page.route('**/api/workspaces/ws-demo/team-members/budget', route => {
    const instances = Object.fromEntries(roles.map((role, i) => [role.id, { allowanceTokens: 40_000, usedTokens: 16420 + i * 1200 }]));
    return route.fulfill({ json: { poolTokens: 400_000, teamMembers: {}, instances } });
  });
  await page.route('**/api/workspaces/ws-demo/team-members/departments', route => route.fulfill({ json: roles
    .filter(role => role.activation.place.kind === 'project').map(role => ({
      projectId: project.id, instanceId: role.id, name: role.activation.name, report: null, stubReason: null, lastRunAtUtc: null, nextWake: null,
    })) }));
  await page.route('**/api/workspaces/ws-demo/team-members/instances/*/profile', route => {
    const id = new URL(route.request().url()).pathname.split('/').at(-2);
    const index = roles.findIndex(role => role.id === id);
    const models = index % 2 ? [{ ...profileFixture.models[0], model: 'claude-sonnet-4-6' }] : profileFixture.models;
    return route.fulfill({ json: { ...profileFixture, models,
      runs: profileFixture.runs + index * 3,
      decisions: { count: 15 + index, accepted: 9 + index, overridden: 3, acceptancePercent: Math.round(100 * (9 + index) / (12 + index)) },
      costs: { ...profileFixture.costs, thisWeekPricedUsd: .23 + index / 10 },
    } });
  });
  await page.route('**/api/workspaces/ws-demo/team/hiring/brief', route => route.fulfill({
    json: { partner: 'People partner', gap: null, suggested: null, roles: [], places: [], managers: [], probations: [], pending: [] },
  }));
  await page.route('**/api/workspaces/ws-demo/team-templates**', route => route.fulfill({ json: { templates: [], places: [] } }));
  await page.reload({ waitUntil: 'domcontentloaded' });

  const view = page.getByTestId('team-page');
  const tabs = view.getByRole('group', { name: 'Team views' });
  const chart = view.getByTestId('team-chart');
  const details = view.getByTestId('team-member-details');
  await expect(view.getByRole('heading', { name: 'Team', level: 1, exact: true })).toBeVisible();
  await expect(tabs.getByRole('button')).toHaveText(['Chart', 'List', 'Departments']);
  await expect(chart.getByRole('region', { name: 'Owner', exact: true })).toContainText('Studio Owner');
  await expect(chart.getByRole('region', { name: 'Reports to Studio Owner', exact: true })).toContainText('Morgan');
  await expect(chart.getByRole('region', { name: 'Reports to Morgan', exact: true })).toContainText('Not activated');
  await expect(chart.getByTestId('team-node-rowan')).toContainText('Shadow');
  await chart.getByTestId('team-node-rowan').click();
  await expect(details.getByRole('heading', { name: 'Rowan', exact: true })).toBeVisible();
  await chart.getByTestId('team-node-noa').click();
  await expect(details).toContainText('Noa · Reports to · Morgan');
  await chart.getByTestId('team-node-quinn').click();
  await expect(details).toContainText('Morgan');
  await expect(details).toContainText('14 notes');
  await expect(details).toContainText('review.release');
  await expect(details).toContainText('Sam · Second opinion for · Quinn');
  await expect(details.getByRole('region', { name: 'Tokens read in last session' })).toContainText('1,050 estimated tokens');
  await expect(chart.getByTestId('team-node-quinn')).toContainText('$0.23 / wk');
  await expect(chart.getByTestId('team-node-jules')).toContainText('$1.03 / wk');
  const lastTier = await chart.getByTestId('team-node-jules').boundingBox();
  expect(lastTier!.y + lastTier!.height).toBeLessThan(870);
  await expect(details.getByRole('link', { name: 'Decision records' })).toHaveAttribute('href', '#/decisions/log');
  // A confirmation belongs to one named action, so the code field appears with the refused action.
  await expect(view.getByLabel('Authenticator or recovery code')).toHaveCount(0);
  await expect(view.getByTestId('team-stop-all')).toHaveCount(0);

  mkdirSync(resultDir, { recursive: true });
  // Nine members here, one more than the page has to hold on 1,100 px.
  expect(await view.evaluate(element => [...element.children].reduce((end, child) => Math.max(end, child.getBoundingClientRect().bottom), 0)
    - element.getBoundingClientRect().top)).toBeLessThanOrEqual(1100);
  for (const [size, viewport] of [['390x844', { width: 390, height: 844 }], ['1440x900', { width: 1440, height: 900 }]] as const) {
    await page.setViewportSize(viewport);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.evaluate(() => document.fonts.ready);
      await page.screenshot({ path: join(resultDir, `team-people-${size}-${theme}--mocked.png`) });
    }
  }
  const round = process.env.TEAM_CAPTURE_ROUND ?? 'final';
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.evaluate(() => document.fonts.ready);
    await page.screenshot({ path: join(resultDir, `team-chart-${round}-${theme}.png`) });
  }
  await openMembersList(page);
  const list = view.getByTestId('team-members-list');
  await expect(list.getByRole('row')).toHaveCount(11);
  await selectInList(page, 'Mara (Architecture lead)');
  await expect(details.getByRole('heading', { name: 'Mara', exact: true })).toBeVisible();
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ path: join(resultDir, `team-members-${round}-${theme}.png`) });
  }
  await list.getByRole('searchbox').fill('@quinn');
  await expect(list.getByRole('row')).toHaveCount(2);
  await tabs.getByRole('button', { name: 'Chart', exact: true }).click();
  await expect(details.getByRole('heading', { name: 'Mara', exact: true })).toBeVisible();

  await details.getByRole('button', { name: 'Change model', exact: true }).click();
  await details.getByTestId('team-member-model-category').selectOption('Frontier');
  await details.getByTestId('team-member-save-attributes').click();
  await expect(details.getByTestId('change-preview')).toBeVisible();
  expect(savedCategory).toBeUndefined();
  await details.getByTestId('change-preview-confirm').click();
  await expect(details).toContainText('Frontier');
  await expect(details.getByText('role 1', { exact: false })).toContainText('v4');
  const changes = view.getByRole('button', { name: 'Team changes', exact: true });
  await changes.click();
  await expect(view.getByRole('heading', { name: 'Changes since v5' })).toBeVisible();
  await expect(view.getByText('Version v6', { exact: false })).toContainText('Team data commit');
  await expect(view.getByRole('link', { name: 'Update Team reporting lines' })).toBeVisible();
  await changes.click();

  await view.getByRole('button', { name: 'Hire team member' }).click();
  await expect(view.getByRole('region', { name: 'People partner hiring' })).toBeVisible();
  await view.getByRole('button', { name: 'Return to team' }).click();
  await tabs.getByRole('button', { name: 'Departments' }).click();
  const departments = view.getByTestId('departments-view');
  await expect(departments.getByRole('button', { name: /^Ellis/ })).toBeVisible();
  await departments.getByRole('button', { name: /^Ellis/ }).click();
  await expect(departments.getByRole('region', { name: 'Ellis report details' })).toBeVisible();
  await page.setViewportSize({ width: 1024, height: 900 });
  const teamWidth = await view.evaluate(element => ({ scroll: element.scrollWidth, client: element.clientWidth }));
  expect(teamWidth.scroll).toBeLessThanOrEqual(teamWidth.client);
  await openRoles(page);
  await expect(page.getByTestId('team-member-page').getByRole('heading', { name: 'Agent roles', level: 1, exact: true })).toBeVisible();
  await expect(page.getByText('Version 1 · 1 member', { exact: false })).toHaveCount(9);
  await page.getByRole('button', { name: '← Team' }).click();
  await expect(page).toHaveURL(/#\/workspace\/team\?tab=manage/);
  await page.getByRole('button', { name: 'Templates', exact: true }).click();
  await expect(page.getByTestId('team-template-catalog').getByRole('heading', { name: 'Team catalog', exact: true })).toBeVisible();
  await expect(page).toHaveURL(/#\/workspace\/team\/catalog\?workspace=ws-demo/);
  expect(errors).toEqual([]);
});

test('Run now shows the planned session, its host and its report without a reload', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await setup(page);
  let latest: Record<string, unknown> = { refusal: null, run: null };
  await page.route('**/api/workspaces/ws-demo/team-members/mira/latest-run', route => route.fulfill({ json: latest }));
  await page.route('**/api/workspaces/ws-demo/team-members/mira/run-now', route => {
    latest = { refusal: null, run: { state: 'planned', plannedAtUtc: stamp } };
    return route.fulfill({ status: 202, json: { state: 'planned', requestedAtUtc: stamp } });
  });
  await openTeamMember(page);
  const line = page.getByTestId('team-member-run-line');
  const button = page.getByTestId('team-member-run-now');
  await expect(line).toHaveText('');
  await button.click();
  await expect(line).toHaveText('Planned');
  await captureRunLine(page, 'planned');

  latest = { refusal: null, run: { state: 'waiting', plannedAtUtc: stamp, reason: 'model-route-wait',
    reasonText: 'No host offers the model of this role at the moment.' } };
  await expect(line).toHaveText('Waits: No host offers the model of this role at the moment.', { timeout: 15_000 });
  await expect(line).not.toContainText('model-route-wait');
  await captureRunLine(page, 'waits');

  latest = { refusal: null, run: { state: 'running', plannedAtUtc: stamp, host: 'Build host 1', startedAtUtc: stamp } };
  await expect(line).toHaveText(/^Runs on Build host 1 since \d{2}:\d{2}$/, { timeout: 15_000 });
  await captureRunLine(page, 'runs');

  latest = { refusal: null, run: { state: 'completed', plannedAtUtc: stamp, host: 'Build host 1', startedAtUtc: stamp,
    finishedAtUtc: stamp, reportTitle: 'Security report' } };
  await expect(line).toHaveText('Done: Security report', { timeout: 15_000 });
  await captureRunLine(page, 'done');
});

test('Run now is disabled for a role without sessions and a refusal names its reason', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await setup(page);
  const sentence = 'This role works on request only. It has no sessions of its own.';
  await page.route('**/api/workspaces/ws-demo/team-members/mira/latest-run', route => route.fulfill({ json: {
    refusal: { reason: 'role-without-sessions', reasonText: sentence }, run: null } }));
  await page.route('**/api/workspaces/ws-demo/team-members/aster/latest-run', route => route.fulfill({ json: { refusal: null, run: null } }));
  await page.route('**/api/workspaces/ws-demo/team-members/aster/run-now', route => route.fulfill({ status: 409, json: {
    reason: 'grant-not-live', reasonText: 'The permission of this member has ended.' } }));
  await openTeamMember(page);
  const line = page.getByTestId('team-member-run-line');
  await expect(page.getByTestId('team-member-run-now')).toBeDisabled();
  await expect(line).toHaveText(sentence);
  await captureRunLine(page, 'no-sessions');

  await page.getByRole('button', { name: '← Team', exact: true }).click();
  await openTeamMember(page, 'aster');
  await page.getByTestId('team-member-run-now').click();
  await expect(line).toHaveText('The permission of this member has ended.');
  await expect(page.getByTestId('team-member-run-now')).toBeEnabled();
});

/** AGT-5409: the line sits right below the button, takes one row at 1400 px and wraps inside 390 px. */
async function captureRunLine(page: Page, name: string): Promise<void> {
  const before = page.viewportSize()!;
  for (const width of [1400, 390]) {
    await page.setViewportSize({ width, height: 900 });
    const line = page.getByTestId('team-member-run-line');
    const box = (await line.boundingBox())!;
    const button = (await page.getByTestId('team-member-run-now').boundingBox())!;
    expect(box.y).toBeGreaterThanOrEqual(button.y + button.height);
    expect(box.x + box.width).toBeLessThanOrEqual(width);
    if (width === 1400) expect(box.height).toBeLessThan(30);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.getByTestId('team-member-page').screenshot({ path: join(resultDir, `run-now-${name}-${theme}-${width}.png`) });
    }
  }
  await page.setViewportSize(before);
}

for (const [size, viewport] of [['1440x900', { width: 1440, height: 900 }], ['390x844', { width: 390, height: 844 }]] as const) {
  test(`Manage reaches every function of the team at ${size}`, async ({ page }) => {
    test.setTimeout(150_000);
    await page.setViewportSize(viewport);
    await page.emulateMedia({ reducedMotion: 'reduce' });
    const pageErrors: string[] = [];
    page.on('pageerror', error => pageErrors.push(error.message));
    await setup(page, { owner: true });
    await mockAssignmentFlow(page);
    const members = ['Quinn', 'Morgan', 'Mara', 'Rowan', 'Sam', 'Avery', 'Noa', 'Jules']
      .map(name => makeEntry(name.toLowerCase(), name, name.toLowerCase(), 61_875))
      .map(entry => ({ ...entry, activation: { ...entry.activation, instanceId: entry.id } }));
    let permissionEndsAtUtc: string | null = new Date(2027, 0, 3, 10, 40).toISOString();
    let permissionDuration = '7-days';
    let pausedPermissions: { instanceId: string; pausedAtUtc: string }[] = [];
    await page.route('**/api/workspaces/ws-demo/team-members', route => route.fulfill({
      json: { workspaceId: 'ws-demo', permissionEndsAtUtc, permissionDuration,
        permissionUntilEnded: permissionDuration === 'until-ended', pausedPermissions, modelCategories: ['Balanced'], teamMembers: members } }));
    await page.route('**/api/workspaces/ws-demo/team-members/budget', route => route.fulfill({ json: {
      poolTokens: 6_000_000, usedTokens: 29_135, startUtc: '2026-12-21T00:00:00Z', endUtc: '2026-12-28T00:00:00Z',
      teamMembers: Object.fromEntries(members.map((member, i) => [member.id, { allowanceTokens: 61_875, usedTokens: i ? 0 : 29_135 }])) } }));
    await page.route('**/api/workspaces/ws-demo/skills', route => route.fulfill({ json: [] }));
    await page.route('**/api/workspaces/ws-demo/team-templates**', route => route.fulfill({ json: { templates: [], places: [] } }));
    await page.route('**/api/workspaces/ws-demo/team-members/reviews', route => route.fulfill({ json: [] }));
    await page.route('**/api/versions/history/team/ws-demo', route => route.fulfill({ json: { kind: 'team', id: 'ws-demo', current: 'a',
      entries: [{ version: 'a', number: 6, atUtc: '2026-12-21T12:00:00Z', change: null }] } }));
    let verified = false;
    let purpose = purposeOf('team-grants.renew', '/api/workspaces/ws-demo/team-members/renew-grants', {});
    let renewals = 0;
    let stops = 0;
    await page.route(url => url.pathname.endsWith('/auth/step-up'), route => {
      expect(route.request().postDataJSON()).toEqual({ code: '123456', purpose });
      verified = true;
      return route.fulfill({ status: 204 });
    });
    await page.route('**/team-members/renew-grants', route => {
      if (!verified) return route.fulfill({ status: 403, json: { error: 'step-up-required' } });
      renewals++;
      if (permissionDuration === '7-days') permissionEndsAtUtc = new Date(2027, 0, 5, 9, 15).toISOString();
      pausedPermissions = [];
      return route.fulfill({ json: { grants: [{ principalId: 'opa_quinn', expiresAt: permissionEndsAtUtc ?? '2027-01-26T09:15:00Z',
        untilEnded: permissionDuration === 'until-ended' }], skipped: [] } });
    });
    await page.route('**/team-members/grant-duration', route => {
      if (!verified) return route.fulfill({ status: 403, json: { error: 'step-up-required' } });
      permissionDuration = route.request().postDataJSON().duration;
      permissionEndsAtUtc = null;
      return route.fulfill({ json: { duration: permissionDuration, skipped: [],
        grants: [{ principalId: 'opa_quinn', expiresAt: '2027-01-26T09:15:00Z', untilEnded: true }] } });
    });
    await page.route('**/team-members/stop-all', route => { stops++; return route.fulfill({ json: {} }); });

    // The pages behind the buttons have their own specs; here they only have to open at their address.
    await page.route(url => /\/team\/(load|evaluation)$|\/line-guardian\/|\/dispatch|\/team-members\/installation(?!\/assignments)/.test(url.pathname),
      route => route.fulfill({ status: 404, json: { error: 'not-in-this-fixture' } }));
    await page.goto('/#/workspace/team?tab=manage', { waitUntil: 'domcontentloaded' });
    await page.reload({ waitUntil: 'domcontentloaded' });
    const permission = page.getByTestId('manage-permission-row');
    await expect(permission).toContainText('Ends on 3 January, 10:40. Without it no member starts.');
    await expect(page.getByTestId('manage-workspace-row')).toContainText('8 members, last changed on 21 December');
    await expect(page.getByTestId('manage-budget-row')).toContainText('29,135 of 6,000,000 used, 495,000 allocated to members');
    await expect(page.getByRole('heading', { name: 'Goals by project' })).toHaveCount(0);
    await expect(page.getByLabel('Authenticator or recovery code')).toHaveCount(0);
    const view = page.getByTestId('team-page');
    const rights = page.getByTestId('team-rights');
    await expect(rights).toHaveText('Rights last until 3 January 2027, 10:40');
    expect(await view.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(0);
    mkdirSync(resultDir, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.evaluate(() => document.fonts.ready);
      await page.screenshot({ path: join(resultDir, `team-manage-${size}-${theme}--mocked.png`) });
      await page.getByTestId('manage-budget-row').scrollIntoViewIfNeeded();
      await page.screenshot({ path: join(resultDir, `team-manage-end-${size}-${theme}--mocked.png`) });
      await permission.scrollIntoViewIfNeeded();
    }

    await permission.getByRole('button', { name: 'Renew for 7 days' }).click();
    await expect(permission.getByTestId('step-up-action')).toContainText('You confirm: renew the team permission of ');
    await permission.getByLabel('Authenticator or recovery code').fill('123456');
    await permission.screenshot({ path: join(resultDir, `team-manage-code-${size}--mocked.png`) });
    await permission.getByRole('button', { name: 'Verify and renew' }).click();
    await expect(permission).toContainText('Ends on 5 January, 09:15.');
    await expect(page.getByLabel('Authenticator or recovery code')).toHaveCount(0);
    expect(renewals).toBe(1);

    verified = false;
    const duration = permission.getByLabel('How long the team permission lasts');
    purpose = purposeOf('team-grants.duration', '/api/workspaces/ws-demo/team-members/grant-duration', { duration: 'until-ended' }, 'PUT');
    await duration.selectOption('until-ended');
    await expect(permission.getByTestId('step-up-action')).toContainText('lasts: Until I end them.');
    await permission.getByLabel('Authenticator or recovery code').fill('123456');
    await expect(duration).toHaveValue('until-ended');
    pausedPermissions = [{ instanceId: members[0].id, pausedAtUtc: '2026-12-27T09:00:00Z' }];
    const headerShots = async (state: string) => {
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.evaluate(() => document.fonts.ready);
        await page.evaluate(() => window.scrollTo(0, 0));
        await rights.scrollIntoViewIfNeeded();
        await page.screenshot({ path: join(resultDir, `team-rights-${state}-${size}-${theme}--mocked.png`) });
      }
    };
    await permission.getByRole('button', { name: 'Verify and save' }).click();
    await expect(rights).toContainText('Rights paused for Quinn: no completed run for 30 days');
    await expect(permission).toContainText('Paused for Quinn: no completed run for 30 days.');
    expect(await view.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(0);
    // Manage continues in its own row; the header offers it on People only.
    await expect(rights.getByRole('button')).toHaveCount(0);
    await expect(permission.getByRole('button', { name: 'Continue' })).toBeVisible();
    await headerShots('paused-manage');
    await page.getByRole('group', { name: 'Team page' }).getByRole('button', { name: 'People' }).click();
    const proceed = rights.getByRole('button', { name: 'Continue' });
    await expect(proceed).toBeVisible();
    if (viewport.width < 700) expect((await proceed.boundingBox())!.height).toBeGreaterThanOrEqual(44);
    expect(await view.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(0);
    await headerShots('paused-people');
    await proceed.click();
    await expect(rights).toHaveText('Rights last until you end them');
    await expect(permission).toContainText('Lasts until you end it. A member without a completed run for 30 days pauses.');
    await headerShots('until-ended');
    expect(pageErrors).toEqual([]);
    expect(renewals).toBe(2);
    await page.getByRole('button', { name: 'Stop all members' }).click();
    await expect.poll(() => stops).toBe(1);

    await page.getByRole('button', { name: 'Open assignments' }).click();
    await expect(page.getByTestId('manage-assignments-row').getByRole('heading', { name: 'Installation assignments' })).toBeVisible();
    await page.getByRole('button', { name: 'Close assignments' }).click();
    await page.getByRole('button', { name: 'Open monthly reviews' }).click();
    await expect(page.getByTestId('manage-monthly-row').getByTestId('team-monthly-reviews')).toBeVisible();

    for (const [button, address, leadsBack] of [
      ['Edit the team of the workspace', 'editor', null], ['Evaluate the team of the workspace', 'evaluation', null],
      ['Edit the team of Demo Project', 'editor%3APROJ-002', null], ['Evaluate the team of Demo Project', 'evaluation%3APROJ-002', null],
      ['Dispatch review of Demo Project', 'dispatch%3APROJ-002', null], ['Open the team of the installation', 'installation', null],
      ['Open the weekly issue', 'magazine', null], ['Open limits', 'line-guardian', null],
      ['Roles', 'roles', 'team-member-page'], ['Templates', 'catalog', 'team-template-catalog'], ['Skills', 'skills', 'skill-library'],
    ] as const) {
      await page.goto('/#/workspace/team?tab=manage');
      await page.getByRole('button', { name: button, exact: true }).click();
      await expect(page).toHaveURL(new RegExp(`#/workspace/team/${address}(\\?|$)`));
      await expect(page.getByTestId('error-dialog-overlay')).toHaveCount(0);
      if (!leadsBack) continue;
      await page.getByTestId(leadsBack).getByRole('button', { name: /^(← )?Team$/ }).click();
      await expect(page).toHaveURL(/#\/workspace\/team\?tab=manage/);
    }
    await page.goBack();
    await expect(page).toHaveURL(/#\/workspace\/team\/skills/);
  });
}

test('a person without owner rights sees neither the owner rows nor their buttons', async ({ page }) => {
  await setup(page);
  await expect(page.getByRole('button', { name: 'Hire team member' })).toHaveCount(0);
  await openManage(page);
  await expect(page.getByTestId('manage-limits-row')).toBeVisible();
  for (const row of ['installation', 'assignments', 'monthly']) await expect(page.getByTestId(`manage-${row}-row`)).toHaveCount(0);
  for (const name of [/^Edit the team/, /^Evaluate the team/, /installation/, /assignments/, /monthly/]) {
    await expect(page.getByTestId('team-page').getByRole('button', { name })).toHaveCount(0);
  }
  await expect(page.getByRole('button', { name: 'Dispatch review of Demo Project' })).toBeVisible();
});

/** Eight members, five of them departments, in the reporting shapes the chart has to draw. */
const chartRoles = () => [
  agent('mara', 'Mara', 'Architecture lead', 'active'),
  agent('avery', 'Avery', 'Design lead', 'active'),
  agent('rowan', 'Rowan', 'Card steward', 'shadow'),
  agent('hosting', 'Deployment and hosting · DEMO', 'Deployment and hosting', 'active', project.id),
  agent('ellis', 'Ellis', 'Organisation', 'inactive', project.id),
  agent('noa', 'Noa', 'Cost', 'active', project.id),
  agent('jules', 'Jules', 'Delivery flow', 'active', project.id),
  agent('quinn', 'Quinn', 'Quality lead', 'paused', project.id),
];
const chartShapes = {
  flat: chartRoles().map(role => reporting(role.id, 'owner')),
  levels: [reporting('mara', 'owner'), reporting('avery', 'owner'), reporting('hosting', 'avery'), reporting('ellis', 'mara'),
    ...['noa', 'jules', 'quinn', 'rowan'].map(id => reporting(id, 'hosting'))],
  // Two managers with reports in one row, a cycle, and a member without a relation.
  mixed: [reporting('mara', 'owner'), reporting('avery', 'owner'), reporting('hosting', 'mara'), reporting('ellis', 'mara'),
    reporting('jules', 'avery'), reporting('noa', 'quinn'), reporting('quinn', 'noa')],
};

/** The lines that run through a card or a label, and the parts of card text that are cut off or broken inside a word. */
const chartGeometry = (chart: Locator) => chart.evaluate(element => {
  const boxes = [...element.querySelectorAll('h2, h3, [data-member-id]')].map(part => ({ name: part.textContent!.trim(), rect: part.getBoundingClientRect() }));
  const lines = [...element.querySelectorAll<SVGPathElement>('[data-testid="team-chart-line"]')];
  const crossings = lines.flatMap(line => {
    const matrix = line.getScreenCTM()!;
    const points = Array.from({ length: Math.ceil(line.getTotalLength()) + 1 }, (_, at) => line.getPointAtLength(at).matrixTransform(matrix));
    return boxes.filter(({ rect }) => points.some(point => point.x > rect.left + 1 && point.x < rect.right - 1
      && point.y > rect.top + 1 && point.y < rect.bottom - 1)).map(box => box.name);
  });
  const badText = [...element.querySelectorAll('[data-member-id] strong, [data-member-id] small, [data-member-id] span')].flatMap(part => {
    if (part.scrollWidth > part.clientWidth + 1 && getComputedStyle(part).display !== 'inline') return ['cut off: ' + part.textContent];
    if (part.scrollHeight > part.clientHeight + 1 && getComputedStyle(part).display !== 'inline') return ['cut off: ' + part.textContent];
    return [...part.childNodes].filter(node => node.nodeType === Node.TEXT_NODE).flatMap(node =>
      [...node.textContent!.matchAll(/[^\s·]+/g)].filter(word => {
        const range = document.createRange();
        range.setStart(node, word.index);
        range.setEnd(node, word.index + word[0].length);
        return new Set([...range.getClientRects()].map(rect => Math.round(rect.top))).size > 1;
      }).map(word => 'broken word: ' + word[0]));
  });
  const sizes = [...new Set([...element.querySelectorAll('[data-member-id]')].map(card => {
    const rect = card.getBoundingClientRect();
    return `${Math.round(rect.width)}x${Math.round(rect.height)}`;
  }))];
  const chartRect = element.getBoundingClientRect();
  return { lines: lines.length, crossings, badText, sizes, width: chartRect.width,
    overflow: boxes.filter(({ rect }) => rect.right > chartRect.right || rect.left < chartRect.left).map(box => box.name) };
});

for (const shape of ['flat', 'levels', 'mixed'] as const) {
  test(`the team chart draws ${shape} reporting lines only between the rows`, async ({ page }) => {
    await page.setViewportSize({ width: 1440, height: 900 });
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await setup(page, { owner: true });
    const errors: string[] = [];
    page.on('pageerror', error => errors.push(error.message));
    page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
    const roles = chartRoles();
    await page.route('**/api/workspaces/ws-demo/team/load', route => route.fulfill({
      json: teamState(roles, [...chartShapes[shape], { kind: 'second-opinion-for', from: 'mara', to: 'avery' },
        { kind: 'second-opinion-for', from: 'quinn', to: 'mara' }]) }));
    await page.route('**/api/projects/PROJ-002/team/load', route => route.fulfill({ json: teamState([], []) }));
    await page.route('**/api/workspaces/ws-demo/team-members', route => route.fulfill({
      json: { teamMembers: roles, instances: roles.map(role => role.activation) } }));
    await page.route('**/api/workspaces/ws-demo/team-members/departments', route => route.fulfill({ json: roles
      .filter(role => role.activation.place.kind === 'project').map(role => ({ projectId: project.id, instanceId: role.id,
        name: role.activation.name, report: null, stubReason: null, lastRunAtUtc: null, nextWake: null })) }));
    await page.route('**/api/workspaces/ws-demo/team-members/instances/*/profile', route => route.fulfill({ json: profileFixture }));
    await page.reload({ waitUntil: 'domcontentloaded' });

    const chart = page.getByTestId('team-chart');
    const hosting = chart.getByTestId('team-node-hosting');
    await expect(hosting).toContainText('Deployment and hosting · Department');
    await expect(hosting).not.toContainText('DEMO');
    await expect(hosting).toContainText('$0.23 / wk');
    await expect(chart.locator('[data-member-id]')).toHaveCount(9);
    await chart.getByTestId('team-node-mara').click();
    mkdirSync(resultDir, { recursive: true });
    for (const [width, height] of [[1440, 900], [1024, 768], [390, 844]]) {
      await page.setViewportSize({ width, height });
      await page.evaluate(() => document.fonts.ready);
      const lines = chart.getByTestId('team-chart-line');
      if (width === 390) await expect(lines).toHaveCount(0);
      else await expect(lines).not.toHaveCount(0);
      const geometry = await chartGeometry(chart);
      expect(geometry).toMatchObject({ crossings: [], badText: [], overflow: [] });
      expect(geometry.sizes).toHaveLength(1);
      if (width === 390) expect(parseInt(geometry.sizes[0], 10)).toBeGreaterThan(geometry.width - 40);
      else expect(geometry.sizes[0]).toMatch(/^208x/);
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.screenshot({ path: join(resultDir, `team-chart-${shape}-${width}x${height}-${theme}.png`) });
      }
      // The whole chart, also where the page scrolls.
      await page.setViewportSize({ width, height: 1900 });
      await setTheme(page, 'light');
      expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
      await chart.screenshot({ path: join(resultDir, `team-chart-${shape}-${width}-whole.png`) });
    }
    // Keyboard focus is visible on a card.
    await page.setViewportSize({ width: 1440, height: 900 });
    await expect(chart.getByTestId('team-chart-line')).not.toHaveCount(0);
    await chart.getByTestId('team-node-mara').getByTestId('member-button').focus();
    await page.keyboard.press('Tab');
    await expect(chart.locator('[data-member-id]:has(:focus-visible)')).toHaveCSS('outline-width', '2px');
    await page.screenshot({ path: join(resultDir, `team-chart-${shape}-focus.png`) });
    expect(errors).toEqual([]);
  });
}

test('the People chart shows the picture of the team file, and the monogram without one', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await setup(page, { owner: true });
  const portraits = await mockPortraits(page, 'ws-demo');
  const looks: Record<string, string> = { mara: portraits.first, noa: portraits.second, avery: portraits.missing };
  const roles = chartRoles().map(role => ({ ...role, activation: { ...role.activation,
    ...(looks[role.id] ? { presentation: { line: 'A line of the round.', portraitUrl: looks[role.id] } } : {}) } }));
  const team = teamState(roles, chartShapes.levels);
  await page.route('**/api/workspaces/ws-demo/team/load', route => route.fulfill({ json: { ...team, definition: { ...team.definition,
    presentationStyle: { set: 'flowers' }, memberSettings: { mara: { presentation: { answerLength: { chat: 2, alert: 2 } } } } } } }));
  await page.route('**/api/projects/PROJ-002/team/load', route => route.fulfill({ json: teamState([], []) }));
  await page.route('**/api/workspaces/ws-demo/team-members', route => route.fulfill({
    json: { teamMembers: roles, instances: roles.map(role => role.activation) } }));
  await page.route('**/api/workspaces/ws-demo/team-members/instances/*/profile', route => route.fulfill({ json: profileFixture }));
  await page.reload({ waitUntil: 'domcontentloaded' });

  const chart = page.getByTestId('team-chart');
  const inspector = page.getByTestId('team-member-details');
  await expect(chart.getByTestId('team-node-mara').getByTestId('member-picture')).toHaveAttribute('src', portraits.first);
  await expect(chart.getByTestId('team-node-noa').getByTestId('member-picture')).toHaveAttribute('src', portraits.second);
  await expect(chart.getByTestId('team-node-avery').locator('.initials'), 'a picture that does not load').toHaveText('AV');
  await expect(chart.getByTestId('team-node-quinn').locator('.initials')).toHaveText('QU');
  await chart.getByTestId('team-node-quinn').click();
  await expect(inspector.locator('.initials')).toHaveText('QU');
  await chart.getByTestId('team-node-mara').click();
  await expect(inspector.getByTestId('member-picture')).toHaveAttribute('src', portraits.first);
  // AGT-5550: the last row of the panel leads to the page "Look and voice" of this member.
  const look = inspector.getByTestId('team-member-look');
  await expect(look).toHaveText('Look and voiceFlowers · Short');
  await expect(look).toHaveAttribute('href', /#\/apps\/look-and-voice\/ws-demo\/mara$/);
  expect(await look.evaluate(row => row === row.closest('aside')!.lastElementChild)).toBe(true);
  mkdirSync(resultDir, { recursive: true });
  for (const [width, height] of [[1440, 900], [390, 844]]) {
    await page.setViewportSize({ width, height });
    expect(await chartGeometry(chart)).toMatchObject({ crossings: [], badText: [], overflow: [] });
    expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: join(resultDir, `team-look-${width}-${theme}.png`) });
      // The whole panel of a member, also below the fold.
      await page.setViewportSize({ width, height: 2400 });
      await inspector.screenshot({ path: join(resultDir, `team-look-panel-${width}-${theme}.png`) });
      await page.setViewportSize({ width, height });
    }
  }
});

test('team and team member pages render in light and dark', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await setup(page);
  for (const [size, viewport] of [
    ['desktop', { width: 1280, height: 900 }],
    ['phone', { width: 390, height: 844 }],
  ] as const) {
    await page.setViewportSize(viewport);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      const team = page.getByTestId('team-page');
      await expect(team.getByTestId('team-chart')).toBeVisible();
      await page.screenshot({ path: join(resultDir, `team-${size}-${theme}.png`), fullPage: true });

      await openTeamMember(page);
      const member = page.getByTestId('team-member-page');
      await expect(member.getByRole('heading', { name: 'Mira', exact: true })).toBeVisible();
      await page.screenshot({ path: join(resultDir, `team-member-${size}-${theme}.png`), fullPage: true });
      await openTab(page, 'Proposals');
      await expect(page.getByTestId('team-member-tabs').getByRole('button', { name: 'Proposals' })).toHaveAttribute('aria-pressed', 'true');
      await expect(page.getByRole('button', { name: 'Accept' }).first()).toBeVisible();
      await page.getByRole('button', { name: '← Team' }).click();
    }
  }
});

test('ranked issue opens from an empty Team and preserves its workspace and frozen revision', async ({ page }) => {
  await setup(page, { reportIssues: true });
  await openIssue(page);
  await expect(page.getByTestId('issue-cover').getByTestId('cover-score')).toHaveText(['96', '94']);
  const critical = page.getByRole('region', { name: 'Critical overflow' });
  await expect(critical.getByRole('link')).toHaveCount(10);
  await expect(page.getByRole('region', { name: 'Team member sections' }).getByRole('link')).toHaveCount(11);
  const report = page.getByTestId('issue-contents').getByRole('link', { name: 'Security review' });
  await report.focus();
  const frozenRequest = page.waitForRequest(request => new URL(request.url()).searchParams.get('revision') === '2');
  await page.keyboard.press('Enter');
  await frozenRequest;
  const reader = page.getByTestId('magazine-article');
  await expect(reader).toContainText('Revision 2 of 3');
  await expect(reader).toContainText('Why this score: the frozen measurement supports the finding.');
  await expect(reader).toContainText('Frozen evidence from the review');
  await reader.getByRole('link', { name: 'Read latest' }).click();
  await expect(reader.getByRole('heading', { name: 'Corrected article head' })).toBeVisible();
  await page.getByRole('link', { name: /Back to issue/ }).click();
  await expect(page.getByTestId('issue-cover').getByTestId('cover-score')).toHaveText(['96', '94']);
  await expect(page).toHaveURL(/workspace=ws-demo&issue=weekly-2026-11-30/);
  await page.getByRole('button', { name: '← Team' }).click();
  await page.getByTestId('team-workspace').selectOption(secondWorkspace.id);
  await openManage(page);
  await expect(page.getByTestId('manage-issue-row')).toContainText('Second workspace weekly');
  await page.getByRole('button', { name: 'Open the weekly issue' }).click();
  await expect(page.getByTestId('issue-cover').getByTestId('cover-score')).toHaveText(['74']);
  await expect(page).toHaveURL(/workspace=ws-second&issue=weekly-2026-11-30/);
  await page.reload();
  await expect(page.getByTestId('issue-contents').getByRole('link')).toHaveCount(1);
  await page.getByRole('button', { name: 'Issue archive' }).click();
  await expect(page.getByRole('heading', { name: 'Issue archive' })).toBeFocused();
  await page.getByRole('button', { name: emptyIssue.id }).click();
  await expect(page.getByTestId('weekly-issue')).toContainText('0 reports · 0 findings');
  await expect(page.getByTestId('weekly-issue')).toContainText('No front page stories were filed for this issue.');
  await page.getByRole('button', { name: missingIssue.id }).click();
  await expect(page.getByTestId('weekly-issue')).toContainText('Report missing: Operations desk');
});

test('workspace Magazine opens the eight-report Studio Review and links the owner index', async ({ page }) => {
  await setup(page, { reportIssues: true });
  await openAreaView(page, 'overview', 'magazine');
  await page.getByRole('button', { name: workspace.displayName, exact: true }).click();
  await page.getByRole('button', { name: /Studio Review.*8 reports · 8 findings/ }).click();
  const cover = page.getByTestId('issue-cover');
  const contents = page.getByTestId('issue-contents');
  await expect(cover.getByTestId('cover-score')).toHaveText(['85', '78', '74']);
  await expect(contents.getByRole('link')).toHaveText(reviewReports.map(report => report.title));
  const ownerJump = page.getByRole('button', { name: 'Owner requests (4)' });
  await ownerJump.focus();
  await page.keyboard.press('Enter');
  const owner = page.getByRole('region', { name: 'Owner requests' });
  await expect(owner.getByRole('heading', { name: 'Owner requests' })).toBeFocused();
  await expect(owner.getByRole('link')).toHaveCount(4);
  const pipeline = owner.getByRole('link', { name: 'Pipeline & gates finding 1' });
  await expect(pipeline).toHaveAttribute('href', /pipeline\/2\?/);
  await pipeline.click();
  await expect(page.getByTestId('magazine-article')).toContainText('Frozen evidence from the review');
  await page.goBack();
  await expect(contents.getByRole('link')).toHaveCount(8);
});

test('Studio Review cover and contents stay readable at desktop and phone widths', async ({ page }, testInfo: TestInfo) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
  await setup(page, { reportIssues: true });
  await openIssue(page);
  await page.getByRole('navigation', { name: 'Issues' }).getByRole('button', { name: referenceIssue.id }).click();
  const contents = page.getByTestId('issue-contents');
  const issueView = page.getByTestId('weekly-issue');
  mkdirSync(resultDir, { recursive: true });

  for (const [device, viewport] of [
    ['desktop', { width: 1440, height: 900 }], ['phone', { width: 390, height: 844 }],
  ] as const) {
    await page.setViewportSize(viewport);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect(contents.getByRole('link')).toHaveCount(8);
      for (let index = 0; index < 3; index++) {
        for (const selector of ['[data-testid="cover-score"]', '[data-testid="issue-cover"] h3 a']) {
          const { color, bg } = await sampleColours(page, selector, index);
          expect(contrastRatio(color, bg)).toBeGreaterThanOrEqual(4.5);
        }
      }
      const horizontalOverflow = (node: Element) => node.scrollWidth > node.clientWidth;
      expect(await issueView.evaluate(horizontalOverflow)).toBe(false);
      expect(await page.locator('html').evaluate(horizontalOverflow)).toBe(false);
      await page.screenshot({ path: join(resultDir, `studio-review-${device}-${theme}.png`) });
      const contentsJump = page.getByRole('button', { name: 'Contents', exact: true });
      await contentsJump.focus();
      await page.keyboard.press('Enter');
      await expect(page.getByRole('heading', { name: 'Contents' })).toBeFocused();
      await page.screenshot({ path: testInfo.outputPath(`contents-${device}-${theme}.png`) });
      await page.keyboard.press('Tab');
      await expect(contents.getByRole('link').first()).toBeFocused();
      await contents.getByRole('link', { name: reviewReports[1].title }).click();
      const reader = page.getByTestId('magazine-article');
      await expect(reader).toContainText('Frozen evidence from the review');
      expect(await reader.evaluate(horizontalOverflow)).toBe(false);
      await page.screenshot({ path: testInfo.outputPath(`reader-${device}-${theme}.png`) });
      await page.getByRole('link', { name: /Back to issue/ }).click();
    }
  }
  expect(errors).toEqual([]);
});

test('weekly issue renders in both themes and its HTML export prints to PDF', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await setup(page);
  await openIssue(page);
  await page.getByRole('button', { name: 'weekly-2026-11-02' }).click();
  await expect(page.getByTestId('weekly-issue')).toContainText('Studio Weekly 44');
  await page.getByRole('button', { name: 'weekly-2026-11-09' }).click();
  await expect(page.getByTestId('weekly-issue')).toContainText('Studio Weekly');
  await page.getByRole('button', { name: '← Team' }).click();
  await openIssue(page);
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
      await openManage(page);
      await expect(page.getByRole('button', { name: 'Dispatch review of Demo Project' })).toBeVisible();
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

async function openResearchCard(page: Page, options: { id: string; displayName: string }[]) {
  await page.route('**/team-members/research-card-projects', route => route.fulfill({ json: options }));
  if (!page.url().includes('/team/roles')) await openRoles(page);
  const action = page.getByRole('button', { name: 'Run as research card' });
  await expect(action).toHaveCount(1);
  await action.focus();
  await page.keyboard.press('Enter');
  const dialog = page.getByRole('dialog', { name: 'Run as research card' });
  await expect(dialog.getByText('Security officer')).toBeVisible();
  return dialog;
}

const researchProjects = [
  { id: project.id, displayName: project.displayName },
  { id: 'PROJ-003', displayName: 'Operations' },
];

test('research card retries an unconfirmed request after reopening the dialog', async ({ page }) => {
  await setup(page, { researchCatalogue: true });
  const requests: Record<string, string>[] = [];
  let releaseFailure = () => {};
  const heldFailure = new Promise<void>(resolve => { releaseFailure = resolve; });
  await page.route('**/team-members/security-officer/research-card', async route => {
    requests.push(route.request().postDataJSON());
    if (requests.length === 1) {
      await heldFailure;
      return route.fulfill({ status: 500, json: {} });
    }
    return route.fulfill({ json: { taskKey: requests.length === 2 ? 'OPS-42' : 'OPS-43' } });
  });
  const dialog = await openResearchCard(page, researchProjects);
  await expect(dialog.getByLabel('Project')).toHaveValue('');
  await expect(dialog.getByLabel('Project').locator('option')).toHaveCount(3);
  const fillSelection = async () => {
    await dialog.getByLabel('Project').selectOption('PROJ-003');
    await dialog.getByLabel('Start date').fill('2026-11-21');
    await dialog.getByLabel('End date (inclusive)').fill('2026-11-27');
  };
  await fillSelection();
  const queue = dialog.getByRole('button', { name: 'Queue research card' });
  await queue.focus();
  await page.keyboard.press('Enter');
  await expect(dialog.getByRole('button', { name: 'Queuing…' })).toBeDisabled();
  await page.keyboard.press('Enter');
  await page.keyboard.press('Escape');
  await expect(dialog).toBeVisible();
  releaseFailure();
  await expect(dialog.getByRole('alert')).toContainText('The card could not be confirmed');
  expect(requests).toHaveLength(1);

  await page.keyboard.press('Escape');
  await expect(dialog).toBeHidden();
  const action = page.getByRole('button', { name: 'Run as research card' });
  await action.click();
  await fillSelection();
  await queue.click();
  await expect(dialog.getByRole('link', { name: 'OPS-42' })).toHaveAttribute('href', '#/tasks/OPS-42');
  expect(requests).toHaveLength(2);
  expect(requests[0]).toMatchObject({ projectId: 'PROJ-003', start: '2026-11-21', end: '2026-11-27' });
  expect(requests[0].requestId).toMatch(/^[\da-f-]{36}$/);
  expect(requests[1]).toEqual(requests[0]);

  await dialog.getByRole('button', { name: 'Done' }).click();
  await expect(dialog).toBeHidden();
  await action.click();
  await fillSelection();
  await queue.click();
  const task = dialog.getByRole('link', { name: 'OPS-43' });
  await expect(task).toHaveAttribute('href', '#/tasks/OPS-43');
  expect(requests).toHaveLength(3);
  expect(requests[2].requestId).not.toBe(requests[0].requestId);
  await task.click();
  await expect(page).toHaveURL(/#\/tasks\/OPS-43$/);
  await expect(dialog).toBeHidden();
});

test('research card reports missing projects and denied publication', async ({ page }) => {
  await setup(page, { researchCatalogue: true, retiredTeamMember: true });
  const empty = await openResearchCard(page, []);
  await expect(empty.getByText('No writable projects are available in this workspace.')).toBeVisible();
  await expect(empty.getByRole('button', { name: 'Queue research card' })).toHaveCount(0);
  await page.keyboard.press('Escape');
  await expect(page.getByRole('button', { name: 'Run as research card' })).toBeFocused();

  await page.route('**/team-members/security-officer/research-card', route => route.fulfill({ status: 403,
    json: { error: 'magazine-scope-denied', message: 'Your role cannot publish to this workspace Magazine.' } }));
  const dialog = await openResearchCard(page, researchProjects.slice(0, 1));
  await expect(dialog.getByLabel('Project')).toHaveValue(project.id);
  await dialog.getByLabel('Start date').fill('2026-11-21');
  await dialog.getByLabel('End date (inclusive)').fill('2026-11-27');
  await dialog.getByRole('button', { name: 'Queue research card' }).click();
  await expect(dialog.getByRole('alert')).toHaveText('Your role cannot publish to this workspace Magazine.');
  await expect(dialog.getByRole('link')).toHaveCount(0);
});

for (const theme of ['light', 'dark'] as const) {
  for (const width of [1440, 390]) {
    test(`research card renders at ${width} in ${theme}`, async ({ page }) => {
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
      await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
      await page.emulateMedia({ reducedMotion: 'reduce' });
      await setup(page, { researchCatalogue: true });
      await setTheme(page, theme);
      const dialog = await openResearchCard(page, researchProjects);
      await dialog.getByLabel('Project').selectOption('PROJ-003');
      await dialog.getByLabel('Start date').fill('2026-11-21');
      await dialog.getByLabel('End date (inclusive)').fill('2026-11-27');
      await expect(dialog.getByRole('button', { name: 'Queue research card' })).toBeEnabled();
      await dialog.getByRole('button', { name: 'Queue research card' }).focus();
      expect(await dialog.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      mkdirSync(resultDir, { recursive: true });
      await page.screenshot({ path: join(resultDir,
        `team-member-research-card-${theme}-${width}-${process.env.RESEARCH_CARD_CAPTURE_ROUND || 'round2'}.png`) });
      expect(errors).toEqual([]);
    });
  }
}

test('operator team member detail links to the night decision brief in both themes', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await page.setViewportSize({ width: 1280, height: 900 });
  await setup(page, { operator: true });
  await openTeamMember(page, 'otto');
  await expect(page.getByTestId('team-member-page')).toBeVisible();
  const link = page.getByTestId('operator-brief-open');
  await expect(link).toHaveText('Night decision brief');
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.getByTestId('team-member-page').locator('header').screenshot({ path: join(resultDir, `operator-brief-link-${theme}.png`) });
  }
  const night = new Date(Date.now() - 86_400_000).toISOString().slice(0, 10);
  await link.click();
  await expect.poll(() => decodeURIComponent(page.url())).toContain(`operator-night-${night}`);
});

test('non-operator team member detail has no brief link', async ({ page }) => {
  await setup(page);
  await openTeamMember(page);
  await expect(page.getByTestId('operator-brief-open')).toHaveCount(0);
});

test('shared decision record links from team member memory and the log pages in both themes', async ({ page }, testInfo) => {
  mkdirSync(resultDir, { recursive: true });
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await setup(page, { owner: true, instanceTeam: true });
  const instance = 'prs_proj-003';
  const base = `**/api/workspaces/ws-demo/team-members/instances/${instance}`;
  await page.route(url => url.pathname === '/api/decision-records', route => {
    const params = new URL(route.request().url()).searchParams;
    expect(params.get('place')).toBe('team-member');
    expect(params.get('key')).toBe(instance);
    return route.fulfill({ json: [releaseDecision] });
  });
  await stubDecisionDetail(page);
  await page.route(base + '/decision-lessons', route => route.fulfill({ json: [{
    note: { id: 'N-42', kind: 'lesson', source: releaseDecision.id, created: '2026-12-10',
      expires: null, areas: [], text: 'Include screen-reader review in the next checklist.' },
    revision: '42', useCount: 0, lastUsedAtUtc: null,
  }] }));
  await page.route(base + '/decisions', route => route.fulfill({ json: [
    { id: 'pit_rejected', kind: 'draft-card', title: 'Add a second review checklist',
      text: 'Create a separate checklist for frontend changes.', decisionId: releaseDecision.id, state: 'rejected', createdAtUtc: stamp,
      ownerDecision: { outcome: 'rejected', reason: 'The existing review checklist covers frontend changes.',
        actor: 'owner', atUtc: stamp }, links: ['card:WEB-14', 'dossier:WEB-6'] },
    { id: 'pit_open', kind: 'decision-request', title: 'Choose the review evidence window',
      text: 'Use the last ten merged cards for the next quality report.', state: 'open', createdAtUtc: stamp,
      ownerDecision: null, links: ['card:WEB-14'] },
  ] }));
  const event = { atUtc: stamp, occurrenceKey: 'ws-demo|prs_proj-003|2026-12-09|1',
    triggers: ['manual.run'], triggerRefs: ['run-now:request-86'],
    model: 'gpt-5.3-codex', inputTokens: 620, outputTokens: 240, cacheReadTokens: 100, cacheWriteTokens: 0 };
  await page.route(url => url.pathname.endsWith(`/instances/${instance}/log`), route => {
    const before = new URL(route.request().url()).searchParams.get('before');
    const entry = before === '2'
      ? { sequence: 1, digest: 'c'.repeat(64), previousDigest: null,
        event: { ...event, kind: 'run-start', state: 'claimed', sourceIds: ['card:WEB-14', 'dossier:WEB-6'],
          outputIds: [], memoryWrites: [] } }
      : { sequence: 2, digest: 'd'.repeat(64), previousDigest: 'c'.repeat(64),
        event: { ...event, kind: 'run-end', state: 'completed', sourceIds: [],
          outputIds: ['report:quality-website-12', 'pit_open'], memoryWrites: ['pit_open'] } };
    return route.fulfill({ json: { entries: [entry], nextBefore: before ? null : 2 } });
  });

  await page.getByTestId('team-node-prs_proj-003').click();
  await openMemberDetails(page);
  await expect(page.getByText('Website review gap')).toBeVisible();
  for (const [size, width] of [['desktop', 1280], ['phone', 390]] as const) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await openTab(page, 'Decisions');
      const decisions = page.getByRole('region', { name: 'Team member decisions' });
      await expect(decisions.getByRole('heading', { name: 'Choose the review evidence window' })).toBeVisible();
      await expect(decisions.getByRole('heading', { name: 'Lesson' })).toBeVisible();
      await expect(decisions.getByTestId('decision-summary')).toContainText('Keep the existing checklist');
      expect(await decisions.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      await captureDecisionSurface(page.getByTestId('team-member-page'), testInfo, `team-member-${size}-${theme}.png`);
      await openTab(page, 'Log');
      const log = page.getByRole('region', { name: 'Team member log' });
      await expect(log.getByRole('heading')).toHaveText('Run end');
      await expect(log.getByText('report:quality-website-12, pit_open')).toBeVisible();
      await log.getByText('Chain details').click();
      expect(await log.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      await log.getByRole('button', { name: 'Older entries' }).click();
      await expect(log.getByRole('heading')).toHaveText('Run start');
      await expect(log.getByText('card:WEB-14, dossier:WEB-6')).toBeVisible();
      await log.getByRole('button', { name: 'Newest entries' }).click();
      await expect(log.getByRole('heading')).toHaveText('Run end');
    }
  }
  await openTab(page, 'Decisions');
  await page.getByTestId('decision-summary').getByRole('link', { name: releaseDecision.id }).click();
  await expect(page.getByRole('heading', { name: releaseDecision.question })).toBeVisible();
  expect(errors).toEqual([]);
});

test('team member settings show the consequences of a model change before saving in both themes', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await page.setViewportSize({ width: 1280, height: 900 });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await setup(page);
  const previews: unknown[] = [];
  let saved: { body: unknown; preview: string | undefined } | undefined;
  await page.route('**/api/changes/preview', route => {
    previews.push(route.request().postDataJSON());
    return route.fulfill({ json: modelChangePreview });
  });
  await page.route('**/api/workspaces/ws-demo/team-members/mira/attributes', route => {
    saved = { body: route.request().postDataJSON(), preview: route.request().headers()['x-change-preview'] };
    return route.fulfill({ json: {} });
  });
  await openTeamMember(page);
  await openTab(page, 'Sheet');
  const settings = page.getByTestId('team-member-settings');
  await settings.getByTestId('team-member-model-category').selectOption('Frontier');
  await settings.getByTestId('team-member-save-attributes').click();

  const preview = settings.getByTestId('change-preview');
  await expect(preview.getByTestId('change-cost-before')).toHaveText('$0.84');
  await expect(preview.getByTestId('change-cost-after')).toHaveText('$2.10');
  await expect(preview.getByTestId('change-used-by')).toContainText('Mira reports to Aster');
  await expect(preview.getByTestId('change-used-by')).toContainText('Keep restore drills green');
  await expect(preview.getByTestId('change-cards')).toContainText('DEMO-41');
  await expect(preview.getByTestId('change-decisions')).toContainText('finish on the version they started with');
  expect(previews).toEqual([{ kind: 'team-member', id: 'mira', workspaceId: 'ws-demo',
    change: { action: 'settings', modelCategory: 'Frontier' } }]);
  expect(saved).toBeUndefined();
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await settings.scrollIntoViewIfNeeded();
    await settings.screenshot({ path: join(resultDir, `team-member-settings-preview-${theme}--mocked.png`), animations: 'disabled' });
  }

  await preview.getByTestId('change-preview-confirm').click();
  await expect.poll(() => saved?.preview).toBe(modelChangePreview.id);
  expect(saved!.body).toMatchObject({ attributes: { modelCategory: 'Frontier', thoroughness: 3 } });
  await expect(settings.getByTestId('change-preview')).toHaveCount(0);
});

test('owner can edit, draft a rule from, and delete a Team member note', async ({ page }) => {
  mkdirSync(resultDir, { recursive: true });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await setup(page, { owner: true, instanceTeam: true });
  const base = '**/api/workspaces/ws-demo/team-members/instances/prs_proj-003/notes';
  let row = {
    note: {
      id: 'N-12', kind: 'owner-preference', source: 'owner', created: '2026-12-09',
      expires: null, areas: ['review.evidence'], text: 'Keep evidence summaries short and link the verification result.',
    },
    revision: 'original', useCount: 6, lastUsedAtUtc: stamp,
  };
  let deleted = false;
  await page.route(base, route => route.fulfill({ json: deleted ? [] : [row] }));
  await page.route(base + '/N-12*', async route => {
    if (route.request().method() === 'PUT') {
      const { revision, text }: { revision: string; text: string } = route.request().postDataJSON();
      expect(revision).toBe('original');
      row = { ...row, revision: 'updated', note: { ...row.note, text } };
    } else {
      expect(route.request().method()).toBe('DELETE');
      expect(new URL(route.request().url()).searchParams.get('revision')).toBe('updated');
      deleted = true;
    }
    await route.fulfill({ status: 204 });
  });
  await page.route(base + '/N-12/propose-rule', route => {
    expect(route.request().postDataJSON()).toEqual({ revision: 'updated' });
    return route.fulfill({ json: { id: 'evidence-summary', taskKey: 'WEB-38' } });
  });

  const notesLink = '#/workspace/team/prs_proj-003?workspace=ws-demo&section=notes';
  await page.goto('/' + notesLink);
  const memory = page.getByRole('region', { name: 'Team member notes' });
  await expect(memory.getByText('Owner preference')).toBeVisible();
  await openTab(page, 'Feed');
  await expect(memory).toHaveCount(0);
  await expect(page).toHaveURL(/#\/workspace\/team\/prs_proj-003\?workspace=ws-demo$/);
  await page.evaluate(link => { window.location.hash = link; }, notesLink);
  await expect(memory.getByText('Owner preference')).toBeVisible();
  await expect(memory.getByText(row.note.text)).toBeVisible();
  await expect(memory.getByText('6', { exact: true })).toBeVisible();
  await memory.getByRole('button', { name: 'Edit', exact: true }).click();
  await memory.getByRole('textbox', { name: 'Note', exact: true }).fill('Link the original verification result in each evidence summary.');
  await memory.getByRole('button', { name: 'Save note' }).click();
  // AGT-4977: an owner preference edit shows who reads the preferences before it is saved.
  await expect(memory.getByTestId('change-used-by')).toContainText('Quality · Website');
  await memory.getByTestId('change-preview-confirm').click();
  await expect(memory.getByRole('status')).toContainText('Edit queued');
  await expect(memory.getByText(row.note.text)).toBeVisible();

  for (const [size, width] of [['desktop', 1280], ['phone', 390]] as const) {
    await page.setViewportSize({ width, height: 900 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      expect(await memory.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      await page.getByTestId('team-member-page').screenshot({ path: join(resultDir, `team-member-notes-${size}-${theme}.png`) });
    }
  }

  await memory.getByRole('button', { name: 'Propose as project rule' }).click();
  await expect(memory.getByRole('status')).toContainText('Draft card WEB-38 created');
  await memory.getByRole('button', { name: 'Delete', exact: true }).click();
  await memory.getByRole('button', { name: 'Delete note' }).click();
  await memory.getByTestId('change-preview-confirm').click();
  await expect(memory.getByText('No notes recorded.')).toBeVisible();
});

for (const theme of ['light', 'dark'] as const) {
  for (const width of [1440, 390]) {
    test(`team member profile at ${width} in ${theme}`, async ({ page }) => {
      const errors: string[] = [];
      page.on('pageerror', error => errors.push(error.message));
      page.on('console', message => { if (message.type() === 'error') errors.push(message.text()); });
      await page.setViewportSize({ width, height: width === 390 ? 844 : 900 });
      await page.emulateMedia({ reducedMotion: 'reduce' });
      await setup(page, { owner: true, instanceTeam: true, names: true });
      await setTheme(page, theme);
      await openTeamMember(page, 'prs_proj-003');

      const header = page.getByTestId('team-member-page').locator('header').first();
      const profile = header.getByTestId('team-member-profile');
      await expect(profile.getByText('26 active days', { exact: false })).toBeVisible();
      await expect(profile.getByText('6 lessons')).toBeVisible();
      await expect(profile.getByText('75% acceptance')).toBeVisible();
      await expect(profile.getByRole('heading', { name: 'Weekly development' })).toBeVisible();
      await expect(profile.getByText('gpt-5.3-codex · medium')).toBeVisible();
      await expect(profile.getByText('620', { exact: true })).toBeVisible();
      await expect(profile.getByText('card:WEB-6')).toBeVisible();
      await expect(profile.getByText('16,420 / 40,000 tokens this week')).toBeVisible();
      await expect(header.getByRole('region', { name: 'Name history' }).getByRole('listitem').first()).toContainText('@river-web');
      const settings = header.getByRole('region', { name: 'Settings history' });
      const modelChange = settings.getByTestId('version-history-entry').first();
      await expect(modelChange).toContainText('v2 · 12.12.');
      await expect(modelChange).toContainText('Changed attributes.modelCategory');
      await expect(modelChange).toContainText('Owner');
      await expect(modelChange.getByRole('link', { name: 'Change team member settings prs_proj-003' }))
        .toHaveAttribute('href', '#/decisions/DEC-INST-41');
      expect(await header.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      if (width === 1440) {
        await page.setViewportSize({ width: 1024, height: 900 });
        expect(await header.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
        expect(await page.getByTestId('team-member-tabs').evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
        await page.setViewportSize({ width, height: 900 });
      }
      mkdirSync(resultDir, { recursive: true });
      const capture = `team-member-profile-${theme}-${width}-${process.env.PROFILE_CAPTURE_ROUND || 'round2'}`;
      await header.getByRole('heading', { level: 1 }).scrollIntoViewIfNeeded();
      await page.screenshot({ path: join(resultDir, capture + '.png') });
      if (width === 390) {
        await profile.getByRole('heading', { name: 'Model history' })
          .evaluate(element => element.scrollIntoView({ block: 'start' }));
        await page.screenshot({ path: join(resultDir, capture + '-continued.png') });
      }
      await settings.evaluate(element => element.scrollIntoView({ block: 'start' }));
      await page.screenshot({ path: join(resultDir, `team-member-settings-history-${theme}-${width}.png`) });
      expect(errors).toEqual([]);
    });
  }
}

test('Release manager page shows the deploy knowledge file or the create hint, and its deploy runs', async ({ page }) => {
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await setup(page, { owner: true, instanceTeam: true, releaseManager: true });
  let knowledge: Record<string, unknown> = { projectId: 'PROJ-002', path: '.agents/deploy/RELEASE.md', exists: false,
    content: null, digest: null, missingSections: ['How to deploy', 'What to watch for', 'How to verify', 'How to roll back'],
    hint: 'No deploy knowledge yet' };
  await page.route('**/api/projects/PROJ-002/deploy/release-knowledge', route => {
    if (route.request().method() === 'PUT') {
      const { content } = route.request().postDataJSON() as { content: string };
      knowledge = { ...knowledge, exists: true, content, digest: 'sha256:' + 'b'.repeat(64), missingSections: [], hint: null };
      return route.fulfill({ json: { ...knowledge, commitSha: 'c'.repeat(40) } });
    }
    return route.fulfill({ json: knowledge });
  });
  const run = (id: string, environmentId: string, state: string, createdAtUtc: string, responsible: string | null) => ({
    id, releaseId: 'rel-1', environmentId, state, startedAtUtc: createdAtUtc, finishedAtUtc: null, approvedBy: null,
    steps: [], trigger: 'deploy', requestedBy: 'owner', createdAtUtc,
    responsibleMemberId: responsible, responsibleMemberName: responsible ? 'Rhea' : null });
  await page.route('**/api/projects/PROJ-002/deploy/deployments', route => route.fulfill({ json: [
    run('run-1', 'stage', 'succeeded', '2026-12-15T09:00:00Z', 'prs_release'),
    run('run-2', 'production', 'awaiting-approval', '2026-12-16T08:00:00Z', 'prs_release'),
    run('run-3', 'stage', 'failed', '2026-12-16T09:00:00Z', null),
  ] }));
  await openMembersList(page);
  await selectInList(page, /^Rhea/);
  await openMemberDetails(page);
  const section = page.getByTestId('release-manager-knowledge');
  await expect(section.getByTestId('release-knowledge-hint')).toHaveText('No deploy knowledge yet');
  await expect(section.getByTestId('release-knowledge-runs').locator('li')).toHaveCount(2);
  mkdirSync(resultDir, { recursive: true });
  // Desktop and phone in both themes; the section must not overflow horizontally.
  const capture = async (state: string) => {
    for (const [size, width] of [['desktop', 1440], ['phone', 390]] as const) {
      await page.setViewportSize({ width, height: 900 });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await section.scrollIntoViewIfNeeded();
        expect(await section.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
        await section.screenshot({ path: join(resultDir, `release-manager-knowledge-${state}-${size}-${theme}.png`) });
      }
    }
    await page.setViewportSize({ width: 1440, height: 900 });
    await setTheme(page, 'light');
  };
  await capture('absent');

  await section.getByTestId('release-knowledge-create').click();
  await section.getByTestId('release-knowledge-draft').fill(releaseKnowledgeContent);
  await section.getByTestId('release-knowledge-save').click();
  await expect(section.getByTestId('release-knowledge-content')).toContainText('Start a stage run from Studio');
  await expect(section.getByTestId('release-knowledge-edit')).toBeVisible();
  await expect(section.getByTestId('release-knowledge-run-state').first()).toContainText('Awaiting approval');
  await capture('present');
  expect(pageErrors).toEqual([]);
});

test('Platform shows its workspace duties and proposed environment repository changes', async ({ page }) => {
  const pageErrors: string[] = [];
  page.on('console', message => { if (message.type() === 'error') pageErrors.push(message.text()); });
  page.on('pageerror', error => pageErrors.push(error.message));
  await page.emulateMedia({ reducedMotion: 'reduce' });
  const fixture = await setup(page, { owner: true, instanceTeam: true, platform: true });
  await page.route('**/api/workspaces/ws-demo/team-members/instances/prs_platform/profile', route => route.fulfill({
    json: { ...profileFixture, memberSinceUtc: stamp, runs: 1, activeDays: 1, notes: 0, lessons: 0, weeks: [],
      decisions: { count: 1, accepted: 1, overridden: 0, acceptancePercent: 100 }, models: [], lastContext: null,
      names: [{ name: 'Platform', handle: '@platform', fromUtc: stamp, toUtc: null, actor: 'owner' }],
      costs: { ...profileFixture.costs, thisWeekTokens: 1100, weeklyBudgetTokens: 25000 } },
  }));
  await page.route('**/api/versions/history/team-member/prs_platform', route => route.fulfill({
    json: { kind: 'team-member', id: 'prs_platform', current: '1',
      entries: [{ version: '1', number: 1, atUtc: stamp, change: null }] },
  }));
  await page.route('**/api/admin/instructions/team-members/platform', route => route.fulfill({
    json: { teamMemberId: 'platform', title: 'Platform', owned: [], reads: [],
      history: { state: 'ready', refreshedAt: null, reason: null, releasesKnown: true } },
  }));
  mkdirSync(resultDir, { recursive: true });
  const capture = async (target: Locator, name: string) => {
    for (const [size, width] of [['desktop', 1440], ['phone', 390]] as const) {
      await page.setViewportSize({ width, height: 900 });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await target.evaluate(element => element.scrollIntoView({ block: 'center' }));
        expect(await target.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
        await target.screenshot({ path: join(resultDir, `${name}-${size}-${theme}.png`) });
        if (name === 'platform' && size === 'desktop') {
          await page.screenshot({ path: join(resultDir, `platform-page-${theme}.png`) });
        }
      }
    }
    await page.setViewportSize({ width: 1440, height: 900 });
    await setTheme(page, 'light');
  };
  await openMembersList(page);
  await selectInList(page, /^Platform/);
  await openMemberDetails(page);
  const tabs = page.getByTestId('team-member-tabs');
  await tabs.getByRole('button', { name: 'Feed', exact: true }).click();
  const approval = page.getByTestId('team-member-item-platform-family');
  await expect(approval.getByRole('list', { name: 'Environment repository paths' }))
    .toContainText('clusters/hosting/apps/family/release.env');
  await expect(approval.getByTestId('status-indicator')).toHaveAttribute('data-tone', 'warning');
  await capture(approval, 'platform-approval');
  await approval.getByRole('button', { name: 'Accept', exact: true }).click();
  expect(fixture.decisions).toContainEqual({ itemId: 'platform-family', outcome: 'accepted' });
  await page.getByLabel('State').selectOption('all');
  await expect(approval.getByTestId('status-indicator')).toHaveText('Accepted');
  await expect(approval.getByTestId('status-indicator')).toHaveAttribute('data-tone', 'neutral');

  await tabs.getByRole('button', { name: 'Proposals', exact: true }).click();
  const proposal = page.getByTestId('team-member-proposal-platform-upgrade');
  await expect(proposal.getByRole('heading', { name: 'Update the hosting k3s plan' })).toBeVisible();
  await expect(proposal.getByRole('list', { name: 'Environment repository paths' }))
    .toContainText('clusters/hosting/infrastructure/k3s/upgrade.yaml');
  await capture(proposal, 'platform-proposal');

  await tabs.getByRole('button', { name: 'Charter', exact: true }).click();
  const charter = page.getByTestId('platform-charter');
  await expect(charter.getByRole('heading', { name: 'Infrastructure duties' })).toBeVisible();
  await expect(charter).toContainText('Google Drive and OneDrive');
  await expect(charter).toContainText('Report weekly to the Owner');
  await expect(charter).toContainText('Update the hosting k3s plan');
  await expect(page.getByTestId('team-member-instructions-owned')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Copy output', exact: true })).toHaveCount(0);
  await capture(charter, 'platform');
  expect(pageErrors).toEqual([]);
});

/** AGT-5634: Quinn belongs to the workspace, River to a project; the page follows what the stubbed server stores. */
async function setupControlledMembers(page: Page) {
  mkdirSync(join(resultDir, 'member-state'), { recursive: true });
  await page.emulateMedia({ reducedMotion: 'reduce' });
  await setup(page, { owner: true });
  const member = (id: string, name: string, place: { kind: string; id: string }) => {
    const entry = makeEntry(id, 'Cost controller', id, 100);
    return { ...entry, activation: { ...entry.activation, instanceId: `prs_${id}`, name, displayName: name, handle: `@${name.toLowerCase()}`, place } };
  };
  let members = [member('cost-controller', 'Quinn', { kind: 'workspace', id: workspace.id }),
    member('quality-lead', 'River', { kind: 'project', id: project.id })];
  const problems: string[] = [];
  page.on('pageerror', error => problems.push(error.message));
  // The browser itself logs each refused request; those are the failures these tests ask for.
  page.on('console', message => { if (message.type() === 'error' && !message.text().startsWith('Failed to load resource')) problems.push(message.text()); });
  const server = { fail: false, problems };
  const at = '2026-12-28T09:13:04Z';
  const root = '/api/workspaces/ws-demo/team-members';
  await page.route(url => url.pathname === root, route => route.fulfill({ json: { workspaceId: workspace.id, teamMembers: members } }));
  await page.route(url => url.pathname.startsWith(root) && url.pathname.endsWith('/latest-run'), route => route.fulfill({ json: {
    refusal: null, run: { state: 'waiting', plannedAtUtc: at, reason: 'grant-not-live', reasonText: 'The permission of this member has ended.' } } }));
  await page.route(url => url.pathname === `${root}/quality-lead/activate`, route => route.fulfill({ status: 403, json: { error: 'step-up-required' } }));
  await page.route(url => url.pathname.startsWith(root) && /\/(pause|resume|deactivate)$/.test(url.pathname), route => {
    if (server.fail) return route.fulfill({ status: 500, json: {} });
    const [id, verb] = new URL(route.request().url()).pathname.split('/').slice(-2);
    members = members.map(entry => entry.id !== id ? entry : { ...entry, activation: { ...entry.activation,
      state: verb === 'pause' ? 'paused' : verb === 'resume' ? 'active' : 'inactive',
      pausedAt: verb === 'pause' ? at : null, deactivatedAt: verb === 'deactivate' ? at : null } });
    return route.fulfill({ json: {} });
  });
  return server;
}

async function openControlledMember(page: Page, id: string): Promise<void> {
  await page.goto(`/#/workspace/team/${id}`);
  await expect(page.getByTestId('team-member-ask')).toBeVisible();
}

/** The page at both widths and themes; the first screen is what the Owner sees without scrolling. */
async function captureMemberState(page: Page, name: string): Promise<void> {
  for (const width of [1440, 390]) {
    await page.setViewportSize({ width, height: 900 });
    const view = page.getByTestId('team-member-page');
    expect(await view.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await page.screenshot({ path: join(resultDir, 'member-state', `${name}-${width}-${theme}.png`) });
    }
  }
  await page.setViewportSize({ width: 1440, height: 900 });
}

test('a workspace member says since when it is off, and a failed action shows below the buttons', async ({ page }) => {
  const server = await setupControlledMembers(page);
  await openControlledMember(page, 'cost-controller');
  const button = (name: string) => page.getByRole('button', { name, exact: true });
  const state = page.getByTestId('team-member-state');
  await expect(state).toHaveCount(0);

  server.fail = true;
  await button('Deactivate').click();
  const error = page.getByTestId('team-member-action-error');
  await expect(error).toHaveText('Deactivate failed. Try again.');
  await captureMemberState(page, 'after-failed');
  const below = (await error.boundingBox())!;
  const above = (await button('Deactivate').boundingBox())!;
  expect(below.y - above.y - above.height).toBeGreaterThanOrEqual(0);
  expect(below.y - above.y - above.height).toBeLessThan(16);

  server.fail = false;
  await button('Pause').click();
  await expect(state).toHaveText('Paused since Dec 28, 2026');
  await expect(error).toHaveCount(0);
  await captureMemberState(page, 'after-paused');

  await button('Deactivate').click();
  await expect(state).toHaveText('Deactivated since Dec 28, 2026');
  for (const name of ['Run now', 'Pause', 'Resume', 'Deactivate', 'Reactivate']) await expect(button(name)).toHaveCount(0);
  await expect(button('Ask')).toBeVisible();
  await expect(button('Retire')).toBeEnabled();
  await expect(page.getByTestId('team-member-run-line')).toHaveText('Does not run while deactivated.');
  await captureMemberState(page, 'after-deactivated');
  expect(server.problems).toEqual([]);
});

test('an inactive project member keeps Reactivate and reads its refusal below the buttons', async ({ page }) => {
  const server = await setupControlledMembers(page);
  await openControlledMember(page, 'quality-lead');
  await page.getByRole('button', { name: 'Deactivate', exact: true }).click();
  await expect(page.getByTestId('team-member-state')).toHaveText('Deactivated since Dec 28, 2026');
  await expect(page.getByRole('button', { name: 'Reactivate', exact: true })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Pause', exact: true })).toHaveCount(0);
  await captureMemberState(page, 'after-project-deactivated');

  await page.getByRole('button', { name: 'Reactivate', exact: true }).click();
  await expect(page.getByTestId('team-member-action-error')).toContainText('This action needs a fresh verification.');
  await captureMemberState(page, 'after-project-refused');
  expect(server.problems).toEqual([]);
});
