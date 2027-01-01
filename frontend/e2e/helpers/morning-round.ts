/** Shared by the specs of the morning round (`#/apps/morning-round/...`): one project with a full team on a mocked backend, and the checks every page has to pass. */
import { expect, type Page } from '@playwright/test';
import { SUB_APPS } from '../../src/app/features/sub-apps/sub-app.registry';
import { PHONES, boardTraffic, json, mockBackend, phoneCapture } from './mobile-phone';

export const DESKTOP = { viewport: { width: 1440, height: 900 } };
export const PHONE = { viewport: PHONES[0], hasTouch: true, isMobile: true };
const NOW = '2026-12-28T08:10:00Z';
export const START = '/#/apps/morning-round/fixture-project/all';
export const MANIFEST = SUB_APPS.find(app => app.id === 'morning-round')!;

export const TEAM = [
  { role: 'chief-of-staff', name: 'Rowan', figure: 'questions', value: '2 questions', status: 'watch', at: '2026-12-28T05:12:00Z',
    says: 'Two questions wait for you, and one of them holds the next release.' },
  { role: 'release-manager', name: 'Casey', figure: 'deploys', value: '9', status: 'good', at: '2026-12-28T06:00:00Z',
    says: 'Nine deploys in seven days, one failed and was rolled back within four minutes.' },
  { role: 'deployment-hosting', name: 'Sam', figure: 'environments', value: '2 of 3', status: 'watch', at: '2026-12-28T06:30:00Z',
    says: 'The demo server stopped after the update and does not start by itself.' },
  { role: 'quality-lead', name: 'Jordan', figure: 'bugs', value: '4', status: 'bad', at: '2026-12-28T06:45:00Z',
    says: 'Two new bugs since Thursday, both in the sign-in, and neither has a test yet.' },
  { role: 'review-lead', name: 'Riley', figure: 'review', value: '7.1 h', status: 'watch', at: '2026-12-22T17:30:00Z',
    says: 'Cards waited seven hours for their review, twice as long as the week before.' },
  { role: 'cost-controller', name: 'Quinn', figure: 'quota', value: '64 %', status: 'good', at: '2026-12-28T07:00:00Z',
    says: 'The week will end below its limit when the pace of the last three days holds.' },
];

export function instances(absent: readonly string[] = []) {
  return TEAM.map((member, index) => ({
    teamMemberId: member.role, instanceId: `TMI-${index + 1}`, roleId: member.role, name: member.name, displayName: member.name,
    handle: member.name.toLowerCase(), previousHandles: [], state: 'active',
    place: index % 2 ? { kind: 'workspace', id: 'ws-default' } : { kind: 'project', id: 'PROJ-001' },
  })).filter(instance => !absent.includes(instance.roleId));
}

export const reports = TEAM.map((member, index) => ({
  id: `TMR-${index + 1}`, teamMemberId: member.role, instanceId: `TMI-${index + 1}`, state: 'published',
  publishedAtUtc: member.at, status: member.status, statusReason: member.says, openItems: [],
}));

/** One waiting item of the attention brief. */
export interface Question {
  occurrenceId: string; subjectKind: string; subjectKey: string; group: string; title: string; waitingSince: string;
  shortText?: string; project?: string; projectName?: string; cardKey?: string; decisionId?: string; heldCards?: number; dueAt?: string;
  member?: { workspaceId: string; instanceId: string; roleId: string; name: string; role: string }; options?: string[];
}

const known = <T>(value: T) => ({ state: 'known', value });
const unavailable = { state: 'unavailable' };
const link = { label: 'Source', href: '/api/operator/attention' };

/** The detail of a question, as `POST /api/operator/attention/detail` answers; without `options` it cannot be answered in the round. */
export function detailOf(item: Question, more: { options?: readonly { id: string; label: string; consequences?: string }[]; recommended?: string; revision?: string } = {}) {
  const { options = [], recommended, revision = 'r1' } = more;
  return {
    occurrenceId: item.occurrenceId, subjectKind: item.subjectKind, subjectKey: item.subjectKey, project: item.project ?? null, revision,
    title: item.title, shortText: item.shortText ?? '', question: item.title, whyNow: 'The decision is open.', decisionId: item.decisionId ?? null,
    owner: { label: 'Card', href: `/api/tasks/${item.subjectKey}?project=${item.project}` }, requester: known('Release team'), whatWaits: known([]),
    noAnswerOutcome: known('The work stays where it is.'), noAnswerAt: unavailable, safeChoice: unavailable, recordedChoice: unavailable, evidence: [],
    options, recommendation: recommended ? known({ optionId: recommended, reason: known('It costs the least time.'), provenance: link }) : unavailable,
    permittedActions: options.length ? [{ id: item.subjectKind === 'dossier' ? 'decide-in-dossier' : 'decide', owner: link, requiresReason: false }] : [],
    ...(item.subjectKind === 'card' ? { cardRevision: `card-${revision}`, requiredDecider: 'owner', dueState: 'unscheduled' } : {}),
  };
}

function question(key: string, title: string, waitingSince: string, project = 'PROJ-001'): Question {
  return { occurrenceId: `card:${key}`, subjectKind: 'card', subjectKey: key, cardKey: key, group: 'questions', title, waitingSince, project };
}

function run(id: number, environmentId: string, finishedAtUtc: string) {
  return { id: `run-${id}`, environmentId, trigger: 'deploy', createdAtUtc: finishedAtUtc, finishedAtUtc };
}

function environment(id: string, name: string, state: string) {
  return { environment: { id, name }, observed: { state }, runtimeIncident: null };
}

const bugDays = [
  { openBugCards: { count: 2, references: ['FIX-11', 'FIX-12'] }, bugCardsOpened: { references: [] } },
  { openBugCards: { count: 4, references: ['FIX-11', 'FIX-12', 'FIX-31', 'FIX-32'] }, bugCardsOpened: { references: ['FIX-31', 'FIX-32'] } },
];

export interface Traffic { requests: string[]; errors: string[]; sent: { method: string; path: string }[] }

/** `GET /api/secrets` with or without the Gemini key of the workspace. */
export function secretsAnswer(geminiKey: boolean) {
  return { store: 'builtin', keySource: 'key-file', canWriteWorkspace: true, unreadable: [], backends: [], backendHealth: [],
    secrets: geminiKey ? [{ reference: 'secret://workspace/gemini-api-key', scope: 'workspace', name: 'gemini-api-key', status: 'active', versions: [] }] : [] };
}

/** Answers for one project with a full team; `absent` roles have no member. The clock stands still unless `running`. */
export async function mockRound(page: Page, absent: readonly string[] = [], clock: 'fixed' | 'running' = 'fixed'): Promise<Traffic> {
  if (clock === 'fixed') await page.clock.setFixedTime(new Date(NOW));
  else await page.clock.install({ time: new Date(NOW) });
  const boot = await mockBackend(page);
  const sent: Traffic['sent'] = [];
  page.on('request', request => {
    const path = new URL(request.url()).pathname;
    if (path.startsWith('/api/')) sent.push({ method: request.method(), path });
  });
  await page.route('**/api/workspaces/*/team-members/instances?**', route => json(route, instances(absent)));
  await page.route('**/api/workspaces/*/team-members/reports', route => json(route, reports));
  await page.route('**/api/operator/attention/brief', route => json(route, {
    counts: { questions: 3, accept: 0, stuck: 0 }, unread: 0, items: [
      question('FIX-21', 'Which address does the public demo get?', '2026-12-28T04:00:00Z'),
      question('FIX-20', 'Does the next release wait for the new sign-in?', '2026-12-26T07:00:00Z'),
      question('OTH-1', 'A question of another project', '2026-12-20T07:00:00Z', 'PROJ-009'),
    ],
  }));
  await page.route('**/api/operator/attention/detail', route => {
    const query = route.request().postDataJSON() as Question;
    return json(route, detailOf({ ...query, title: 'A question of the round', waitingSince: NOW },
      { options: [{ id: 'yes', label: 'Yes', consequences: 'Work goes on today.' }, { id: 'no', label: 'No' }], recommended: 'yes' }));
  });
  await page.route('**/api/projects/*/deploy/deployments/page**', route => {
    const failed = new URL(route.request().url()).searchParams.get('state') === 'failed';
    return json(route, failed ? { items: [run(1, 'demo', '2026-12-26T14:20:00Z')], offset: 0, limit: 6, total: 1 }
      : { items: [run(9, 'production', '2026-12-28T06:55:00Z'), run(8, 'staging', '2026-12-27T16:10:00Z')], offset: 0, limit: 6, total: 8 });
  });
  await page.route('**/api/projects/*/deploy/operations', route => json(route, { environments: [
    environment('production', 'Production', 'running'), environment('staging', 'Staging', 'running'), environment('demo', 'Demo', 'stopped'),
  ] }));
  await page.route('**/api/projects/*/bugs?**', route => json(route, { days: bugDays }));
  await page.route('**/api/projects/*/cycle-time**', route => json(route, {
    aggregates: [{ stage: 'reviewWait', count: 14, p50: 25_560 }],
    tasks: [
      { taskKey: 'FIX-18', title: 'Sign in with a second device', stages: { reviewWait: 61_200 } },
      { taskKey: 'FIX-17', title: 'Show the size of an attachment before the upload starts', stages: { reviewWait: 25_560 } },
    ],
  }));
  await page.route('**/api/usage/cockpit**', route => json(route, { workspaceId: 'ws-default', cost: null, clis: [
    { cliId: 'claude', subscriptionKey: 'a', primary: true, fetchedAt: '2026-12-28T08:05:00Z', ttlSeconds: 600, suspicious: false, availability: { status: 'complete' },
      windows: [{ id: 'claude/weekly', label: 'Current week (all models)', usedPct: 64, resetAtUtc: '2026-12-31T08:00:00Z', resetLabel: null, suspiciousReason: null }] },
  ] }));
  // Every member can answer in the project chat.
  await page.route('**/api/runner/*/orchestrator-chat/recipient', route => json(route, { recipient: null, reason: 'multiple', unavailable: [],
    candidates: instances(absent).map(({ instanceId, name, handle, roleId }) => ({ instanceId, name, handle: `@${handle}`, role: roleId })) }));
  await page.route('**/api/secrets', route => json(route, secretsAnswer(true)));
  // A server without a round, a board, a schedule and runs; `mockBoard` adds them.
  await page.route(/\/morning-round(?:\?.*)?$/, route => json(route, { projectId: 'PROJ-001', date: null, members: [] }));
  await page.route(/\/api\/projects\/[^/]+\/morning-round\/(board|settings|runs)/, route => route.fulfill({ status: 404, body: '' }));
  await page.route('**/api/projects/*/morning-round/speech', route => json(route, { state: 'off', members: [] }));
  return { ...boot, sent };
}

export async function openRound(page: Page, address = START): Promise<void> {
  await page.goto(address);
  await expect(page.getByTestId('morning-round')).toBeVisible();
  await expect(page.locator('[aria-busy="true"]')).toHaveCount(0);
}

/** Screenshots go to `JOB_RESULTS_DIR/<folder>/`, with every portrait on them. */
export function roundCapture(folder: string): (page: Page, name: string) => Promise<void> {
  const store = phoneCapture(folder);
  return async (page, name) => {
    await page.evaluate(() => Promise.all([...document.images].map(image => image.decode())));
    await store(page, name);
  };
}

function template(text: string): RegExp {
  const [method, path] = text.split(' ');
  return new RegExp(`^${method} ${path.replace(/[.*+?^$()|[\]\\]/g, '\\$&').replace(/\{[^}]+\}/g, '[^/]+')}$`);
}

export function unlisted(traffic: Traffic, routes: readonly string[]): string[] {
  // Only the shell's independent restart poll is outside the round manifest.
  const listed = [...routes, 'GET /api/system/restart'].map(template);
  return [...new Set(traffic.sent.map(request => `${request.method} ${request.path}`))].filter(sent => !listed.some(route => route.test(sent)));
}

/** The page asks the server only for what its manifest lists, and nothing on the board. */
export function expectOnlyListedRequests(traffic: Traffic): void {
  expect(traffic.sent.length).toBeGreaterThan(0);
  expect(unlisted(traffic, [...MANIFEST.reads, ...MANIFEST.actions]), 'every request is in the manifest').toEqual([]);
  expect(boardTraffic(traffic), 'board, task list or live board connection').toEqual([]);
  expect(traffic.errors).toEqual([]);
}

/** Without a conversation and without "Send" the page only reads. */
export function expectOnlyListedReads(traffic: Traffic): void {
  expect(unlisted(traffic, MANIFEST.reads), 'every request is in `reads` of the manifest').toEqual([]);
  expectOnlyListedRequests(traffic);
}

/**
 * Every control a finger can reach is at least 44 px high. The target of a radio button or checkbox is its label;
 * a link inside a sentence has the height of its line.
 */
export async function expectTouchTargets(page: Page, label: string): Promise<void> {
  const low = await page.locator('[data-testid="sub-app-root"]').locator('a, button, select, input:not([type="radio"], [type="checkbox"])').evaluateAll(controls => controls
    .filter(control => getComputedStyle(control).display !== 'inline')
    .map(control => ({ name: control.getAttribute('aria-label') ?? control.textContent?.trim(), box: control.getBoundingClientRect() }))
    .filter(({ box }) => box.width > 0 && box.height > 0 && box.height < 44)
    .map(({ name, box }) => `${name}: ${box.height}`));
  expect(low, `${label}: controls lower than 44 px`).toEqual([]);
}
