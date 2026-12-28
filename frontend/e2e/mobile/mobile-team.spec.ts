import { expect, test, type Page, type Route } from '@playwright/test';
import { mkdirSync } from 'fs';
import * as path from 'path';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { installOrchestratorChatBootstrap } from '../helpers/orchestrator-chat-bootstrap';
import { emptyCopy } from '../helpers/mobile-phone';
import { stubMockedStudioSession } from '../helpers/mocked-shell';
import { setTheme } from '../helpers/theme';

/**
 * AGT-5397: `#/m/team`. Does the team work, how far are the goals, and who did
 * what; the renewal of the permission with the second factor; one goal and one
 * member. The backend is fully mocked.
 *
 * Screenshots of every state at 390x844 in light and dark go to
 * `JOB_RESULTS_DIR/mobile-team/`.
 */

const RESULTS_DIR = path.join(process.env.JOB_RESULTS_DIR?.trim()
  ? path.resolve(process.env.JOB_RESULTS_DIR)
  : path.resolve('test-results'), 'mobile-team');
const BOARD_TRAFFIC = /\/api\/(?:v1\/)?tasks(?:[?]|$)|\/api\/v1\/studio\/board|\/hubs\//;
const TEAM = '/api/workspaces/ws-default/team-members';
const PROJECT = { project: 'PROJ-001', projectName: 'Fixture Project' };
/** The page reads its own clock, so the fixture dates stay in the same distance to it. */
const NOW = new Date('2026-12-27T10:00:00+01:00');
const at = (hours: number) => new Date(NOW.getTime() + hours * 3_600_000).toISOString();

type State = 'working' | 'partly' | 'ending' | 'ended' | 'paused' | 'idle' | 'partly-idle';

const goals = [
  { ...PROJECT, key: 'FIX-G1', title: 'The websites run on the new server', kind: 'goal', state: 'waiting-for-owner', steps: 4, stepsDone: 2,
    next: 'The websites move', waitsFor: 'When should the websites move?', since: at(-50) },
  { ...PROJECT, key: 'FIX-G2', title: 'A new version every day', kind: 'goal', state: 'running', steps: 5, stepsDone: 3,
    next: 'The check takes 20 minutes', since: at(-400) },
  { ...PROJECT, key: 'FIX-G3', title: 'The Studio stays fast', kind: 'limit', state: 'healthy', check: 'Time to open the board', threshold: '2 seconds',
    trend: 'improving', since: at(-90) },
  { ...PROJECT, key: 'FIX-G4', title: 'Every server can be restored', kind: 'limit', state: 'at-risk', check: 'The nightly restore test', threshold: 'One hour',
    trend: 'worsening', since: at(-20) },
];
const archived = [
  { project: PROJECT.project, key: 'FIX-G7', title: 'The old ticket system is switched off', state: 'closed', by: 'Quinn', at: at(-60) },
  { project: PROJECT.project, key: 'FIX-G5', title: 'Every server has a backup', state: 'achieved', by: 'Noah', at: at(-200) },
  { project: PROJECT.project, key: 'FIX-G6', title: 'A second office in another city with its own servers', state: 'dropped', by: 'The owner', at: at(-9_000) },
];
const people = [
  { id: 'prs_iris', name: 'Iris', role: 'Design lead', department: 'design', run: 'The phone pages follow the design rules.', hours: -3 },
  { id: 'prs_noah', name: 'Noah', role: 'Reliability engineer', department: 'reliability', run: 'All servers answer. One disk fills up in nine days.', hours: -26 },
  { id: 'prs_otto', name: 'Otto', role: 'Security officer', department: 'security', run: null, hours: 0 },
  { id: 'prs_quinn', name: 'Quinn', role: 'Product manager', department: 'product', run: 'Three cards wait for the same answer.', hours: -2 },
];
const target = (kind: string, title: string, key: string) => ({ kind, title, project: PROJECT.project, key });
const activity = [
  { at: at(-2), member: 'prs_quinn', text: 'Three cards wait for the same answer.', target: target('goal', 'The websites run on the new server', 'FIX-G1') },
  { at: at(-3), member: 'prs_iris', text: 'The phone pages follow the design rules.', target: target('document', 'The Studio on the phone', 'FIX-W4') },
  { at: at(-26), member: 'prs_noah', text: 'All servers answer. One disk fills up in nine days.', target: target('card', 'Move the backups to the new disk', 'FIX-9') },
  { at: at(-50), member: 'prs_iris', text: 'Checked everything and found nothing new.' },
  { at: at(-74), member: 'prs_quinn', text: 'The next five cards are in order.' },
  { at: at(-98), member: 'prs_noah', text: 'The restore test took 48 minutes.' },
  { at: at(-122), member: 'prs_quinn', text: 'One goal has no next step.' },
];

interface Backend {
  state: State;
  /** What the Owner chose; undefined is an older server that does not name it. */
  duration: string | undefined;
  canRenew: boolean;
  empty: boolean;
  verified: boolean;
  briefStatus: number;
  renewals: number;
  /** What `GET /api/operator/attention/brief` lists for the person. */
  waiting: Record<string, unknown>[];
  requests: string[];
  errors: string[];
}

function team(backend: Backend): Record<string, unknown> {
  const facts: Record<State, Record<string, unknown>> = {
    working: { state: 'working', since: at(-90), permission: 'valid', permissionEndsAt: at(100), workingMembers: 4 },
    ending: { state: 'working', since: at(-90), permission: 'ending', permissionEndsAt: at(8), workingMembers: 4 },
    partly: { state: 'partly-working', since: at(-20), reason: 'permission-ended', permission: 'ended', permissionEndsAt: at(100), workingMembers: 3 },
    ended: { state: 'standing-still', since: at(-96), reason: 'permission-ended', permission: 'ended', permissionEndsAt: at(-96), workingMembers: 0 },
    paused: { state: 'standing-still', since: at(-50), reason: 'paused', workingMembers: 0 },
    idle: { state: 'standing-still', since: at(-96), reason: 'permission-paused', workingMembers: 0 },
    'partly-idle': { state: 'partly-working', since: at(-20), reason: 'permission-paused', permission: 'valid', workingMembers: 3 },
  };
  return { ...facts[backend.state], permissionDuration: backend.duration, canRenew: backend.canRenew, members: 4 };
}

function member(person: typeof people[number], backend: Backend): Record<string, unknown> {
  const stopped = backend.state === 'ended' || backend.state === 'partly' && person.id === 'prs_noah';
  const idle = backend.state === 'idle' || backend.state === 'partly-idle' && person.id === 'prs_noah';
  const state = backend.state === 'paused' ? 'paused' : idle ? 'permission-paused' : stopped ? 'permission-ended' : 'working';
  return { id: person.id, name: person.name, role: person.role, department: person.department, state,
    ...(person.run ? { lastRun: { at: at(person.hours), text: person.run } } : {}), ...(state === 'working' ? { nextRunAt: at(21) } : {}) };
}

function brief(backend: Backend): Record<string, unknown> {
  if (backend.empty) return { team: { ...team(backend), state: 'standing-still', reason: 'no-members', permission: undefined, members: 0, workingMembers: 0 }, goals: [], members: [], activity: [] };
  return { team: team(backend), goals, members: people.map(person => member(person, backend)), activity };
}

const goalDetail = {
  goal: goals[0], who: 'The owner',
  responsible: { handle: '@quinn', name: 'Quinn', role: 'product-manager', filled: true, instanceId: 'prs_quinn' },
  steps: [
    { title: 'The new server is ready', due: '2026-12-10', state: 'reached', reachedAt: at(-420) },
    { title: 'One website runs there as a test', due: '2026-12-18', state: 'reached', reachedAt: at(-200) },
    { title: 'The websites move', due: '2026-12-22', state: 'overdue' },
    { title: 'The old server is switched off', due: '2027-01-15', state: 'planned' },
  ],
  journal: [
    { at: at(-4), by: 'Quinn', text: 'The date of the move is the only open question.' },
    { at: at(-200), by: 'The owner', text: 'One website runs there as a test: Reached.' },
  ],
  documents: [{ project: PROJECT.project, key: 'FIX-W4', title: 'The plan for the move' }],
  page: { project: PROJECT.project, key: 'move-page', title: 'How the websites move' },
};
const noah = { handle: '@noah', name: 'Noah', role: 'reliability-engineer', filled: true, instanceId: 'prs_noah' };
const archivedDetail = { goal: { ...PROJECT, key: 'FIX-G5', title: archived[1].title, kind: 'goal', state: 'achieved', steps: 1, stepsDone: 1, since: at(-200) },
  who: 'Noah', responsible: noah, steps: [{ title: 'The last server is added', due: '2026-12-19', state: 'reached', reachedAt: at(-200) }], journal: [], documents: [] };
const limitDetail = { goal: goals[3], who: 'Noah', responsible: noah, steps: [], journal: [], documents: [] };

function memberDetail(id: string, backend: Backend): Record<string, unknown> | null {
  const person = people.find(candidate => candidate.id === id);
  if (!person) return null;
  return {
    member: member(person, backend), purpose: 'Connects the work to the goals and names what blocks it.',
    results: activity.filter(result => result.member === id), budget: { used: 26_000, allowance: 100_000 },
    ...(backend.state === 'working' && id !== 'prs_otto' ? { chat: { handle: '@' + person.name.toLowerCase(), projectName: PROJECT.projectName } } : {}),
  };
}

function json(route: Route, body: unknown, status = 200): Promise<void> {
  return route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
}

/** Two questions of the goal's document between questions of other places. */
function goalDecisions(): Record<string, unknown>[] {
  const question = (subjectKey: string, decisionId: string, title: string) => ({ ...PROJECT, occurrenceId: `dossier|${subjectKey}|${decisionId}`,
    subjectKind: 'dossier', subjectKey, decisionId, group: 'questions', title, shortText: title, waitingSince: at(-5) });
  return [question('other-page', 'colour', 'Which colour has the logo?'), question('move-page', 'date', 'When do the websites move?'),
    question('move-page', 'old-server', 'What happens to the old server?')];
}

async function mockBackend(page: Page, state: State = 'working', options: Partial<Backend> = {}): Promise<Backend> {
  const backend: Backend = { state, duration: '7-days', canRenew: true, empty: false, verified: false, briefStatus: 200, renewals: 0, waiting: [], requests: [], errors: [], ...options };
  page.on('request', request => backend.requests.push(new URL(request.url()).pathname + new URL(request.url()).search));
  page.on('pageerror', error => backend.errors.push(error.stack ?? error.message));
  await page.clock.install({ time: NOW });
  await page.route('**/hubs/**', route => route.abort());
  // The full Studio behind "Write to" reads more than the phone page.
  await installOrchestratorChatBootstrap(page, PROJECT.projectName);
  await page.route('**/api/projects/*/**', route => json(route, { error: 'unavailable' }, 503));
  await page.route('**/api/projects/*/workbenches*', route => json(route, { projectName: PROJECT.projectName, items: [], count: 0, historyCount: 0 }));
  await page.route('**/api/projects/*/milestones*', route => json(route, fixtureMilestoneList([])));
  for (const list of ['/api/v1/management/links', '/api/deploy/run-hosts', '/api/auth/runners',
    '/api/v1/management/device-logins', '/api/v1/management/provider-refusals?days=14',
    '/api/v1/management/claim-gate-events?days=14', '/api/v1/management/runner-infrastructure-failures',
    '/api/v1/management/remote-hosts/provider-auth', '/api/runner/project-chat/usage']) {
    await page.route(`**${list}`, route => json(route, []));
  }
  await stubMockedStudioSession(page, { auth: true, workspaces: true });
  await page.route('**/api/environment**', route => json(route, { isDev: false, devTools: {} }));
  await page.route('**/api/operator/attention/brief', route => json(route, { counts: {}, items: backend.waiting, unread: 0 }));
  await page.route(`**${TEAM}/brief`, route => backend.briefStatus === 200 ? json(route, brief(backend)) : json(route, {}, backend.briefStatus));
  await page.route(`**${TEAM}/brief/archive`, route => json(route, { goals: backend.empty ? [] : archived }));
  await page.route(`**${TEAM}/brief/goals/PROJ-001/*`, route => {
    const key = new URL(route.request().url()).pathname.split('/').at(-1);
    return key === 'FIX-G1' ? json(route, goalDetail) : key === 'FIX-G4' ? json(route, limitDetail)
      : key === 'FIX-G5' ? json(route, archivedDetail) : json(route, { error: 'goal-not-found' }, 404);
  });
  await page.route(`**${TEAM}/brief/members/*`, route => {
    const detail = memberDetail(new URL(route.request().url()).pathname.split('/').at(-1)!, backend);
    return json(route, detail, detail ? 200 : 404);
  });
  await page.route(`**${TEAM}/renew-grants`, route => {
    if (!backend.verified) return json(route, { error: 'step-up-required', message: 'Verify again.' }, 403);
    backend.renewals += 1;
    backend.state = 'working';
    return json(route, { grants: [] });
  });
  await page.route('**/auth/step-up', route => {
    backend.verified = true;
    return json(route, { profile: 'local', bootstrapRequired: false, authenticated: true, user: null });
  });
  return backend;
}

async function open(page: Page, address = '/#/m/team'): Promise<void> {
  await page.goto(address);
  await expect(page.getByTestId('mobile-root')).toBeVisible();
}

async function expectFits(page: Page): Promise<void> {
  expect(await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
  const small = await page.locator('.m-app button:visible, .m-app a.btn:visible').evaluateAll(elements => elements
    .filter(element => element.getBoundingClientRect().height < 42 && !element.classList.contains('m-sheet-backdrop')).map(element => element.textContent));
  expect(small, 'touch targets').toEqual([]);
}

test.use({ viewport: { width: 390, height: 844 }, hasTouch: true, isMobile: true, reducedMotion: 'reduce', timezoneId: 'Europe/Berlin' });

test('a working team shows its goals, limits, members and results', async ({ page }) => {
  const backend = await mockBackend(page);
  await open(page);
  await expect(page.getByTestId('mobile-page-title')).toHaveText('Team');
  await expect(page.locator('.m-lead')).toHaveText('4 members work on 2 goals.');
  await expect(page.getByTestId('team-notice')).toHaveCount(0);
  const cards = page.getByTestId('team-goal');
  await expect(cards).toHaveCount(2);
  await expect(cards.first()).toContainText('Waits for you');
  await expect(cards.first()).toContainText('since 25 December');
  await expect(cards.first()).toContainText('2 of 4 steps. Next: When should the websites move?');
  await expect(cards.nth(1)).toContainText('On track');
  await expect(cards.nth(1).locator('.m-steps i.done')).toHaveCount(3);
  await expect(page.getByTestId('team-limit').first()).toContainText('Now kept, getting better. Limit: 2 seconds');
  const members = page.getByTestId('team-member');
  await expect(members).toHaveCount(4);
  await expect(members.nth(1)).toContainText('Noah, reliability engineer');
  await expect(members.nth(1)).toContainText('Yesterday 08:00');
  await expect(members.nth(2)).toContainText('No result yet');
  await expect(page.getByTestId('team-result')).toHaveCount(5);
  await page.getByTestId('team-more').tap();
  await expect(page.getByTestId('team-result')).toHaveCount(7);
  await expect(page.locator('.m-app')).not.toContainText(/FIX-|prs_/);
  // A document opens in Read.
  await page.getByTestId('team-result').nth(1).getByRole('link').tap();
  await expect(page).toHaveURL(/#\/m\/read\/PROJ-001\/FIX-W4$/);
  expect(backend.requests.filter(url => BOARD_TRAFFIC.test(url))).toEqual([]);
  expect(backend.errors).toEqual([]);
});

test('a team that stands still says so first and works again after the second factor', async ({ page }) => {
  const backend = await mockBackend(page, 'ended');
  await open(page);
  const notice = page.getByTestId('team-notice');
  await expect(notice).toContainText('The team stands still since 23 December');
  await expect(notice).toContainText('They start again after you renew it.');
  expect((await notice.boundingBox())!.y).toBeLessThan(200);
  await expect(page.getByTestId('team-member').first()).toContainText('Stopped');
  await page.getByTestId('team-renew').tap();
  await expect(page.getByRole('dialog', { name: 'Second factor' })).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(page.getByRole('dialog', { name: 'Second factor' })).toHaveCount(0);
  expect(backend.renewals).toBe(0);
  await page.getByTestId('team-renew').tap();
  await expect(page.getByTestId('step-up-action')).toHaveText('You confirm: renew the permission of the team.');
  await page.getByTestId('team-factor-code').fill('123456');
  await page.getByRole('button', { name: 'Confirm', exact: true }).tap();
  await expect(page.getByTestId('team-renewed')).toHaveText('The permission is renewed for 7 days.');
  await expect(notice).toHaveCount(0);
  await expect(page.locator('.m-lead')).toHaveText('4 members work on 2 goals.');
  await expect(page).toHaveURL(/#\/m\/team$/);
  expect(backend.renewals).toBe(1);
  expect(backend.errors).toEqual([]);
});

test('a team that paused after 30 days without a run continues after the second factor', async ({ page }) => {
  const backend = await mockBackend(page, 'idle', { duration: 'until-ended' });
  await open(page);
  const notice = page.getByTestId('team-notice');
  await expect(notice.getByRole('heading')).toHaveText('The team stands still since 23 December');
  await expect(notice).toContainText('The members completed no run for 30 days, so they paused. They start again after you continue them.');
  await expect(page.getByTestId('team-member').first()).toContainText('Paused');
  await expect(page.getByTestId('team-renew')).toHaveText('Continue the team');
  await page.getByTestId('team-renew').tap();
  await expect(page.getByRole('dialog', { name: 'Second factor' }))
    .toContainText('The members may work until you end it. This needs your second factor.');
  await page.getByTestId('team-factor-code').fill('123456');
  await page.getByRole('button', { name: 'Confirm', exact: true }).tap();
  await expect(page.getByTestId('team-renewed')).toHaveText('The team works until you end it.');
  await expect(notice).toHaveCount(0);
  expect(backend.renewals).toBe(1);
  expect(backend.errors).toEqual([]);
});

test('the renewal names the chosen duration, and no number when the server does not name it', async ({ page }) => {
  const backend = await mockBackend(page, 'ended', { duration: '30-days', verified: true });
  await open(page);
  await expect(page.getByTestId('team-renew')).toHaveText('Renew for 30 days');
  await page.getByTestId('team-renew').tap();
  await expect(page.getByTestId('team-renewed')).toHaveText('The permission is renewed for 30 days.');
  Object.assign(backend, { state: 'ended', duration: undefined });
  await page.reload();
  await expect(page.getByTestId('team-renew')).toHaveText('Renew the permission');
});

test('a renewal that failed says so and can be repeated', async ({ page }) => {
  const backend = await mockBackend(page, 'partly', { verified: true });
  await page.route(`**${TEAM}/renew-grants`, route => json(route, { error: 'broken' }, 500), { times: 1 });
  await open(page);
  await expect(page.getByTestId('team-notice')).toContainText('Some members stand still since yesterday');
  await expect(page.locator('.m-lead')).toHaveText('3 of 4 members work on 2 goals.');
  await page.getByTestId('team-renew').tap();
  await expect(page.getByTestId('team-renew-error')).toHaveText('The permission was not renewed. Please try again.');
  await page.getByTestId('team-renew').tap();
  await expect(page.getByTestId('team-renewed')).toBeVisible();
  expect(backend.renewals).toBe(1);
});

test('a person without the right sees the notice without the button', async ({ page }) => {
  const backend = await mockBackend(page, 'ended', { canRenew: false });
  await open(page);
  await expect(page.getByTestId('team-notice')).toContainText('They start again after the owner renews it.');
  await expect(page.getByTestId('team-renew')).toHaveCount(0);
  await expect(page.getByTestId('team-goal').first()).toContainText('Waits for the owner');
  backend.state = 'ending';
  await page.reload();
  await expect(page.getByTestId('team-notice')).toContainText('The permission ends today 18:00');
  await expect(page.getByTestId('team-renew')).toHaveCount(0);
});

test('a paused team is not offered a renewal', async ({ page }) => {
  await mockBackend(page, 'paused');
  await open(page);
  await expect(page.getByTestId('team-notice')).toContainText('All members are paused.');
  await expect(page.getByTestId('team-renew')).toHaveCount(0);
});

test('no goals, no members and a server error say what is missing', async ({ page }) => {
  const backend = await mockBackend(page, 'working', { empty: true });
  await open(page);
  await expect(page.getByTestId('mobile-state-empty')).toHaveText([
    'There is no open goal. The owner creates goals on the desktop.',
    'There is no member yet. The owner adds members on the desktop.',
    'There is no result yet.',
  ]);
  await expect(page.getByTestId('team-notice')).toHaveCount(0);
  backend.briefStatus = 500;
  await emptyCopy(page);
  await page.reload();
  await expect(page.getByTestId('mobile-state-error')).toBeVisible();
  Object.assign(backend, { briefStatus: 200, empty: false });
  await page.getByTestId('mobile-state-retry').tap();
  await expect(page.getByTestId('team-goal')).toHaveCount(2);
});

test('one goal shows its steps, what happens next, its entries and its documents', async ({ page }) => {
  const backend = await mockBackend(page);
  await open(page);
  await page.getByTestId('team-goal').first().getByRole('link').tap();
  await expect(page).toHaveURL(/#\/m\/team\/goal\/PROJ-001\/FIX-G1$/);
  await expect(page.getByTestId('mobile-page-title')).toHaveText('The websites run on the new server');
  await expect(page.getByTestId('team-goal-state')).toContainText('2 of 4 steps are done');
  await expect(page.getByTestId('team-goal-next')).toContainText('When should the websites move?');
  await expect(page.getByTestId('team-goal-next')).toContainText('By you');
  await expect(page.getByTestId('team-step')).toHaveCount(4);
  await expect(page.getByTestId('team-step').nth(2)).toContainText('Planned for 22 December');
  await expect(page.getByTestId('team-step').nth(2)).toContainText('Late');
  await expect(page.getByTestId('team-step').nth(3)).toContainText('15 January 2027');
  await expect(page.getByTestId('team-journal').first()).toContainText('Quinn · today 06:00');
  await expect(page.getByTestId('team-document').getByRole('link')).toHaveAttribute('href', '#/m/read/PROJ-001/FIX-W4');
  await expect(page.getByTestId('team-goal-decisions')).toHaveCount(0);
  const goalPage = page.getByTestId('team-goal-page');
  await expect(goalPage).toContainText('How the websites move');
  await expect(goalPage.getByRole('link')).toHaveText('Open page');
  await goalPage.getByRole('link').tap();
  await expect(page).toHaveURL(/#\/m\/read\/PROJ-001\/move-page$/);
  await page.goBack();
  await expect(page.getByTestId('team-goal-state')).toBeVisible();
  await page.getByTestId('mobile-page-back').tap();
  await expect(page).toHaveURL(/#\/m\/team$/);
  // An address opened directly has no list behind it; a goal that is gone says so.
  await open(page, '/#/m/team/goal/PROJ-001/FIX-G9');
  await expect(page.getByTestId('mobile-state-empty')).toHaveText('This goal does not exist any more.');
  await page.getByTestId('mobile-page-back').tap();
  await expect(page.getByTestId('team-goal')).toHaveCount(2);
  expect(backend.errors).toEqual([]);
});

test('the goal page says how many decisions wait and walks through these only', async ({ page }) => {
  const backend = await mockBackend(page, 'working', { waiting: goalDecisions() });
  await page.route('**/api/operator/attention/detail', route => {
    const { occurrenceId } = route.request().postDataJSON() as { occurrenceId: string };
    const item = backend.waiting.find(candidate => candidate['occurrenceId'] === occurrenceId)!;
    return json(route, { ...item, revision: 'r1', owner: { label: 'Dossier', href: '#' }, question: item['title'], dueState: 'pending',
      decisionKind: 'single', dossierRevision: null, dossierFingerprint: 'f1', dossierResponses: [], evidence: [],
      options: [{ id: 'a', label: 'In December' }, { id: 'b', label: 'In January' }], recommendation: { state: 'unavailable' },
      requester: { state: 'unavailable' }, whatWaits: { state: 'known', value: [] }, noAnswerOutcome: { state: 'unavailable' },
      permittedActions: [{ id: 'decide-in-dossier', owner: { label: 'Dossier', href: '#' }, requiresReason: false }] });
  });
  await open(page, '/#/m/team/goal/PROJ-001/FIX-G1');
  const line = page.getByTestId('team-goal-decisions');
  await expect(line.getByRole('link')).toHaveText('2 decisions wait for you');
  await expectFits(page);
  mkdirSync(RESULTS_DIR, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ path: path.join(RESULTS_DIR, `20-goal-decisions--${theme}.png`) });
  }
  await line.getByRole('link').tap();
  await expect(page).toHaveURL(/#\/m\/decide\/dossier/);
  await expect(page.getByTestId('decide-title')).toHaveText('When do the websites move?');
  await expect(page.getByTestId('decide-place')).toHaveText('1 of 2');
  await expect(page.getByRole('textbox', { name: 'Comment' })).toBeVisible();
  await page.goBack();
  await expect(line).toBeVisible();
  expect(backend.errors).toEqual([]);
});

test('the link Archive leads to the ended goals and back', async ({ page }) => {
  const backend = await mockBackend(page);
  await open(page);
  await expect(page.getByTestId('team-goal')).toHaveCount(2);
  await page.getByTestId('team-archive-link').getByRole('link', { name: 'Archive' }).tap();
  await expect(page).toHaveURL(/#\/m\/team\/archive$/);
  await expect(page.getByTestId('mobile-page-title')).toHaveText('Archive');
  const rows = page.getByTestId('team-archived-goal');
  await expect(rows).toHaveCount(3);
  await expect(rows.nth(0)).toContainText('Quinn · 24 December');
  await expect(rows.nth(0)).toContainText('Closed');
  await expect(rows.nth(1)).toContainText('Reached');
  await expect(rows.nth(2)).toContainText('Given up');
  await expectFits(page);
  await rows.nth(1).getByRole('link').tap();
  await expect(page).toHaveURL(/#\/m\/team\/goal\/PROJ-001\/FIX-G5$/);
  await expect(page.getByTestId('team-goal-state')).toContainText('Reached');
  await page.getByTestId('mobile-page-back').tap();
  await expect(rows).toHaveCount(3);
  await page.getByTestId('mobile-page-back').tap();
  await expect(page).toHaveURL(/#\/m\/team$/);
  await expect(page.getByTestId('team-goal')).toHaveCount(2);
  expect(backend.errors).toEqual([]);
});

test('one member shows its purpose, results, next run and budget, and the chat opens for it', async ({ page }) => {
  const backend = await mockBackend(page);
  await open(page);
  await page.getByTestId('team-member').nth(3).getByRole('link').tap();
  await expect(page).toHaveURL(/#\/m\/team\/member\/prs_quinn$/);
  await expect(page.getByTestId('mobile-page-title')).toHaveText('Quinn');
  await expect(page.locator('.m-lead')).toHaveText('Connects the work to the goals and names what blocks it.');
  await expect(page.getByTestId('team-member-state')).toContainText('Next run: tomorrow 07:00');
  await expect(page.getByRole('progressbar', { name: 'Weekly budget' })).toHaveAttribute('aria-valuenow', '26');
  await expect(page.getByTestId('team-result')).toHaveCount(3);
  expect(backend.errors).toEqual([]);
  await page.getByTestId('team-member-write').tap();
  // The full Studio replaces the project name in the address by its id as soon as it knows the projects.
  await expect(page).toHaveURL(/#\/projects\/PROJ-001$/);
  await expect(page.locator('app-orchestrator-side-sheet').getByRole('textbox').first()).toHaveValue(/^@quinn/);
  await page.goBack();
  await expect(page.getByTestId('mobile-page-title')).toHaveText('Quinn');
});

async function gallery(page: Page, theme: 'light' | 'dark') {
  const backend = await mockBackend(page);
  await page.addInitScript(value => localStorage.setItem('atp.studio.theme', value), theme);
  mkdirSync(RESULTS_DIR, { recursive: true });
  const shoot = async (name: string) => {
    await expectFits(page);
    await page.evaluate(() => Promise.all(document.getAnimations()
      .filter(animation => animation.effect?.getComputedTiming().iterations !== Infinity).map(animation => animation.finished)));
    await page.screenshot({ path: path.join(RESULTS_DIR, `${name}--${theme}.png`) });
  };
  const show = async (state: State, canRenew = true) => {
    Object.assign(backend, { state, canRenew });
    await open(page);
    await page.reload();
    await expect(page.getByTestId('team-goal')).toHaveCount(2);
    // The copy of this device stands there first.
    await expect(page.getByTestId('team-copy-age')).toHaveCount(0);
  };
  return { backend, shoot, show };
}

for (const theme of ['light', 'dark'] as const) {
  test(`screenshots of the team in ${theme}`, async ({ page }) => {
    const { shoot, show } = await gallery(page, theme);
    await show('working');
    await shoot('01-working');
    await page.getByTestId('team-limit').first().scrollIntoViewIfNeeded();
    await page.getByText('Members', { exact: true }).evaluate(element => element.scrollIntoView());
    await shoot('02-members');
    await page.getByTestId('team-archive-link').scrollIntoViewIfNeeded();
    await shoot('02-archive-link');
    await page.getByTestId('team-archive-link').getByRole('link').tap();
    await expect(page.getByTestId('team-archived-goal')).toHaveCount(3);
    await shoot('02-archive');
    await page.getByTestId('mobile-page-back').tap();
    await page.getByTestId('team-more').scrollIntoViewIfNeeded();
    await shoot('03-what-the-team-did');
    await show('ended');
    await shoot('04-stands-still');
    await page.getByTestId('team-renew').tap();
    await expect(page.getByTestId('team-factor-code')).toBeVisible();
    await shoot('05-second-factor');
    await page.getByTestId('team-factor-code').fill('123456');
    await page.getByRole('button', { name: 'Confirm', exact: true }).tap();
    await expect(page.getByTestId('team-renewed')).toBeVisible();
    await shoot('06-renewed');
    await show('ended', false);
    await shoot('07-without-the-right');
    await show('ending');
    await shoot('08-ends-soon');
    await show('partly');
    await shoot('09-partly-working');
    await page.route(`**${TEAM}/renew-grants`, route => json(route, { error: 'broken' }, 500), { times: 1 });
    await page.getByTestId('team-renew').tap();
    await expect(page.getByTestId('team-renew-error')).toBeVisible();
    await shoot('09-renewal-failed');
    await show('paused');
    await shoot('10-paused');
  });

  test(`screenshots of the chosen permission in ${theme}`, async ({ page }) => {
    const { backend, shoot, show } = await gallery(page, theme);
    Object.assign(backend, { duration: 'until-ended', verified: false });
    await show('partly-idle');
    await shoot('10-some-members-paused');
    await show('idle', false);
    await shoot('10-paused-after-30-days-without-the-right');
    await show('idle');
    await shoot('10-paused-after-30-days');
    await page.getByTestId('team-renew').tap();
    await expect(page.getByTestId('team-factor-code')).toBeVisible();
    await shoot('10-until-ended-second-factor');
    await page.getByTestId('team-factor-code').fill('123456');
    await page.getByRole('button', { name: 'Confirm', exact: true }).tap();
    await expect(page.getByTestId('team-renewed')).toBeVisible();
    await shoot('10-until-ended-continued');
    backend.duration = '30-days';
    await show('ended');
    await shoot('10-renew-for-30-days');
  });

  test(`screenshots of goals, members and empty states in ${theme}`, async ({ page }) => {
    const { backend, shoot, show } = await gallery(page, theme);
    await show('working');
    await page.getByTestId('team-goal').first().getByRole('link').tap();
    await expect(page.getByTestId('team-step')).toHaveCount(4);
    await shoot('11-goal');
    await page.getByTestId('team-document').scrollIntoViewIfNeeded();
    await shoot('12-goal-documents');
    await open(page, '/#/m/team/goal/PROJ-001/FIX-G4');
    await expect(page.getByTestId('team-goal-state')).toContainText('One hour');
    await shoot('13-limit');
    await open(page, '/#/m/team/member/prs_quinn');
    await expect(page.getByTestId('team-member-write')).toBeVisible();
    await shoot('14-member');
    await page.getByTestId('team-member-write').tap();
    await expect(page.locator('app-orchestrator-side-sheet').getByRole('textbox').first()).toHaveValue(/^@quinn/);
    await page.screenshot({ path: path.join(RESULTS_DIR, `15-write-to-member--${theme}.png`) });
    await open(page, '/#/m/team/member/prs_otto');
    await expect(page.getByTestId('team-member-silent')).toBeVisible();
    await shoot('16-member-without-chat');
    await open(page, '/#/m/team/goal/PROJ-001/FIX-G9');
    await expect(page.getByTestId('mobile-state-empty')).toBeVisible();
    await shoot('17-goal-gone');
    backend.empty = true;
    await open(page);
    await page.reload();
    await expect(page.getByTestId('mobile-state-empty').first()).toBeVisible();
    await shoot('18-empty');
    backend.briefStatus = 500;
    await emptyCopy(page);
    await page.reload();
    await expect(page.getByTestId('mobile-state-error')).toBeVisible();
    await shoot('19-error');
  });
}
