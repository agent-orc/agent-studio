import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join } from 'node:path';
import {
  exampleBoard, exampleCostAccount, exampleDecisionDocument, exampleDecisions, exampleGoal, exampleJournal, examplePage,
  examplePageDocument, exampleProgressDocument, exampleStatus,
} from '../../src/app/features/goals/testing/goal-page.fixture';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import type { WorkbenchDecisionResponse } from '../../src/app/models/project-docs.model';
import { checkAccessibility } from '../helpers/accessibility';
import { setTheme } from '../helpers/theme';

// AGT-5288: the goal page U1 (header) and U2 (milestone timeline), and Goals in the Work group (U9).
// AGT-5289: U3 (cards by milestone) and U4 (problems and decisions, hard-limit escalations first).
// AGT-5290: U5 (journal with paging and kind filter), U6 (team) and U7 (costs).
const resultDir = process.env.JOB_RESULTS_DIR ?? 'test-results/goals';
test.use({ reducedMotion: 'reduce' });
const stamp = '2027-01-20T08:00:00Z';
const project = { sourceType: 'local-folder', id: 'PROJ-002', displayName: 'Demo Project', shortCode: 'MEMO',
  workspaceId: 'ws-goals', color: null, cliDefault: null, modelDefault: null, sortOrder: 0,
  storageLocation: '/tmp/demo-project', repositoryPath: null, rootPath: null, repositoryUrl: null,
  urls: [], archived: false, createdAt: '2026-11-10T00:00:00Z' };
const workspace = { id: 'ws-goals', displayName: 'Goals workspace', sortOrder: 0, isDefault: true, color: null,
  createdAt: '2026-11-10T00:00:00Z', projects: [project] };
const goal = exampleGoal();
const goalUrl = `/api/projects/${project.id}/goals/${goal.key}`;
const problems = [
  { kind: 'escalated', ref: 'MEMO-42', title: 'Verify the backup restore on Stage', since: '2027-01-19T06:00:00Z', onIt: 'hosting-lead' },
  { kind: 'milestone-overdue', ref: 'M3', title: 'Production switch-over', since: '2027-01-19T00:00:00Z', onIt: 'hosting-lead' },
];

const costUrl = `/api/workspaces/${workspace.id}/projects/${project.id}/quota/goals/${goal.key}`;
const journalFirst = exampleJournal(50);
const journalOlder = exampleJournal(4, undefined, 50);
const journalCursor = `${journalFirst[49].at}|${journalFirst[49].id}`;

interface MockOptions { pageDocument?: boolean; progress?: boolean; decisions?: boolean; demo?: boolean; confirms?: { responses: WorkbenchDecisionResponse[]; actor: string }[]; moves?: unknown[]; costAccount?: boolean; achieved?: boolean; journalBefore?: (string | null)[] }

async function mockStudio(page: Page, role: 'owner' | 'operator', options: MockOptions = {}) {
  const { moves = [], costAccount = true, journalBefore = [], decisions = false, demo = false, progress = false, pageDocument = decisions || progress, achieved = false, confirms = [] } = options;
  let recorded: WorkbenchDecisionResponse[] | undefined;
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    negotiateVersion: 1, connectionId: 'goal-mock', connectionToken: 'goal-mock',
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }] } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => {
    socket.onMessage(message => {
      if (typeof message === 'string' && message.includes('"protocol":"json"')) socket.send('{}\u001e');
    });
  });
  let current = pageDocument ? { ...goal, page: examplePage } : goal;
  if (achieved) current = { ...current, state: 'achieved', archivedAt: '2027-01-19T09:00:00Z',
    milestones: current.milestones?.map(milestone => ({ ...milestone, state: 'reached', displayState: 'reached', reachedAt: '2027-01-19T09:00:00Z',
      criteria: milestone.criteria.map(criterion => ({ ...criterion, done: true })) })),
    lastStateChange: { at: '2027-01-19T09:00:00Z', actor: 'Studio', reason: 'All milestones reached', from: 'active', to: 'achieved' } };
  await page.route('**/api/**', route => {
    const url = new URL(route.request().url());
    const path = decodeURIComponent(url.pathname);
    const json = (payload: unknown) => route.fulfill({ json: payload });
    if (path === '/api/v1/studio/auth/status' || path === '/api/auth/status') return json({
      profile: 'local', bootstrapRequired: false, authenticated: true, user: { id: role, role, displayName: `Studio ${role}` } });
    if (path === '/api/environment') return json({ isDev: false, devTools: {}, publicDemo: { active: demo, profile: null } });
    if (path === '/api/operator/attention') return json({ items: [], count: 0 });
    if (path.endsWith('/milestones')) return json(fixtureMilestoneList([]));
    if (path === `/api/workspaces/${workspace.id}/team-members`) return json({ teamMembers: [] });
    if (path === '/api/usage/cockpit') return json({ workspaceId: workspace.id, clis: [], cost: null });
    if (path === '/api/cli/usage') return json({ at: stamp, sessions: [] });
    if (path.endsWith('/runner/status')) return json({ projects: {} });
    if (path.endsWith('/cli/quota')) return json({ at: stamp, ttlSeconds: 600, snapshots: [] });
    if (path.endsWith('/quota/admission')) return json({ workspaceId: workspace.id, projects: [],
      workspace: { status: 'ok', reason: null, overrideActive: false, codingAllowed: true, hostingAllowed: true } });
    if (path === '/api/v1/workspaces' || path === '/api/workspaces') return json([workspace]);
    if (path === '/api/v1/projects') return json([project]);
    if (path === `/api/projects/${project.id}/goals`) return json({ projectName: project.id, folder: 'goals', count: 1, items: [current], invalid: [] });
    if (path === goalUrl) return json(current);
    if (path === `${goalUrl}/status`) return json(current.state === 'achieved' ? exampleStatus({ state: null, rule: null, forecast: null, continuesWhen: null })
      : current.state === 'paused'
      ? exampleStatus({ state: 'paused', continuesWhen: 'The Owner resumes the goal.', problems }) : exampleStatus({ problems }));
    if (path === `/api/projects/${project.id}/workbenches/${examplePage.id}`) return json(progress ? exampleProgressDocument() : decisions ? exampleDecisionDocument(recorded) : examplePageDocument());
    if (path.startsWith(`/api/projects/`) && path.endsWith('/decisions/prepare'))
      return json({ success: true, revision: null, fingerprint: 'f2', responses: route.request().postDataJSON().responses });
    if (path.startsWith(`/api/projects/`) && path.endsWith('/decisions/confirm')) {
      const body = route.request().postDataJSON();
      confirms.push(body);
      // As the server stores it: a comment is only extended, and each part has its name and time.
      const before = recorded ?? exampleDecisionDocument().workbench.recordedResponses!;
      recorded = (body.responses as WorkbenchDecisionResponse[]).map(response => {
        const earlier = before.find(candidate => candidate.decisionId === response.decisionId);
        const added = (response.comment ?? '').slice(earlier?.comment?.length ?? 0).trim();
        return { ...response, commentEntries: [...earlier?.commentEntries ?? [], ...(added ? [{ text: added, by: body.actor, at: stamp }] : [])] };
      });
      return json({ success: true, decisionStage: 'succeeded', responses: recorded });
    }
    if (path === `${goalUrl}/decisions`) return json(exampleDecisions());
    if (path === `${goalUrl}/journal`) {
      const before = url.searchParams.get('before');
      journalBefore.push(before);
      return json(before === journalCursor ? { entries: journalOlder, nextBefore: null } : { entries: journalFirst, nextBefore: journalCursor });
    }
    if (path === costUrl) return costAccount ? json(exampleCostAccount())
      : route.fulfill({ status: 404, json: { error: `Goal ${goal.key} has no cost account.` } });
    if (path === `${goalUrl}/move`) {
      const body = route.request().postDataJSON();
      moves.push(body);
      current = { ...current, state: body.to, archivedAt: null, pausedUntil: body.pausedUntil ?? null, revision: 'r8' };
      return json({ success: true, errorCode: null, error: null, goal: current });
    }
    if (path === `/api/projects/${project.id}/focus-graph`) return json({ project: project.displayName, focus: `goal:${goal.key}`,
      budget: 120, budgetExceeded: false, hasRelations: false, facets: { kinds: [], areas: [], states: [], owners: [] },
      metric: { name: 'none', fromMs: null, untilMs: null }, nodes: [], edges: [] });
    if (path.endsWith('/board')) return json({ ...exampleBoard(), gitStateAt: null, stale: false });
    if (path.startsWith('/api/tasks/archive')) return json({ items: [], total: 0, offset: 0, limit: 0 });
    return json(path.endsWith('/budget') ? {} : []);
  });
}

for (const [device, viewport] of [
  ['desktop', { width: 1440, height: 900 }], ['phone', { width: 390, height: 844 }],
] as const) {
  test(`goal page shows the header, milestones, cards and problems on ${device}`, async ({ page }) => {
    await page.setViewportSize(viewport);
    const pageErrors: string[] = [];
    page.on('pageerror', error => pageErrors.push(error.message));
    // The fixture dates lie in January 2027; times in lane read from this clock.
    await page.clock.setFixedTime(new Date(stamp));
    await mockStudio(page, 'owner');

    await page.goto(`/#/goals/${project.id}/${goal.key}`, { waitUntil: 'domcontentloaded' });
    const view = page.getByTestId('goal-page');
    await expect(view.getByTestId('goal-page-title')).toHaveText('MemoWikis migration');
    await expect(view.getByTestId('goal-page-lifecycle')).toContainText('Active');
    await expect(view.getByTestId('goal-page-state')).toContainText('At risk');
    await expect(view.getByTestId('goal-page-continues')).toHaveText('M2 is moved, or MEMO-42 and MEMO-44 are accepted.');
    await expect(view.getByTestId('goal-page-responsible').getByTestId('goal-responsible-name')).toHaveText('Harper');
    await expect(view.getByTestId('goal-page-decides')).toHaveText('Ada Owner');
    await expect(view.getByTestId('goal-page-pause-toggle')).toBeVisible();
    await expect(view.locator('[data-testid^="goal-milestone-toggle-"]')).toHaveCount(3);

    const moved = view.getByTestId('goal-milestone-toggle-M2');
    await moved.click();
    await expect(moved).toHaveAttribute('aria-expanded', 'true');
    await expect(view.getByTestId('goal-milestone-moves-M2')).toContainText('Reason: Backup target not reachable.');

    const cards = view.getByTestId('goal-cards');
    await expect(cards.locator('[data-testid^="goal-cards-group-"]')).toHaveCount(4);
    await expect(cards.getByTestId('goal-cards-group-M2').locator('[data-testid^="goal-card-"]')).toHaveCount(2);
    await expect(cards.getByTestId('goal-cards-group-none')).toContainText('MEMO-39');
    await expect(cards.getByTestId('goal-card-MEMO-50')).toHaveCount(0);
    const u4 = view.getByTestId('goal-problems');
    await expect(u4.locator('[data-testid^="goal-escalation-DEC"], [data-testid^="goal-problem-"], [data-testid^="goal-decision-"]').first())
      .toHaveAttribute('data-testid', 'goal-escalation-DEC-MEMO-8');
    await expect(u4.getByTestId('goal-escalation-recommended-DEC-MEMO-8')).toContainText('Recommended: Hold the hard limit.');
    await expect(u4.getByTestId('goal-escalation-open-DEC-MEMO-8')).toHaveAttribute('href', '#/decisions/DEC-MEMO-8');
    await expect(u4.getByTestId('goal-problem-escalated-MEMO-42')).toContainText('on it: Hosting lead');
    if (device === 'phone') {
      // On a phone U4 follows the header, so an owner escalation stands before the timeline.
      const u4Top = (await u4.boundingBox())!.y;
      expect(u4Top).toBeLessThan((await view.getByTestId('goal-milestones').boundingBox())!.y);
    }
    if (device === 'desktop') {
      // Goals lives in the Work group (U9) and stays the active item on a goal page.
      const goalsItem = page.getByTestId('studio-nav-goals');
      await expect(goalsItem).toHaveAttribute('aria-current', 'page');
      await expect(page.getByTestId('studio-nav-group-work').getByTestId('studio-nav-goals')).toHaveCount(1);
    }

    expect(await view.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
    expect(await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth)).toBe(false);
    mkdirSync(resultDir, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect(view.getByTestId('goal-milestone-detail-M2')).toBeVisible();
      await page.screenshot({ animations: 'disabled', fullPage: true, path: join(resultDir, `goal-page-${device}-${theme}.png`) });
      // The page scrolls inside the shell, so U3 and U4 get their own capture.
      await view.getByTestId(device === 'phone' ? 'goal-cards' : 'goal-problems').scrollIntoViewIfNeeded();
      await page.screenshot({ animations: 'disabled', path: join(resultDir, `goal-page-u3-u4-${device}-${theme}.png`) });
      await view.getByTestId('goal-page-header').scrollIntoViewIfNeeded();
    }
    expect(pageErrors).toEqual([]);
  });
}

for (const [device, viewport] of [
  ['desktop', { width: 1440, height: 900 }], ['phone', { width: 390, height: 844 }],
] as const) {
  test(`goal page shows the journal, team and costs on ${device}`, async ({ page }) => {
    await page.setViewportSize(viewport);
    const pageErrors: string[] = [];
    const journalBefore: (string | null)[] = [];
    page.on('pageerror', error => pageErrors.push(error.message));
    await mockStudio(page, 'owner', { journalBefore });

    await page.goto(`/#/goals/${project.id}/${goal.key}`, { waitUntil: 'domcontentloaded' });
    const view = page.getByTestId('goal-page');
    const journal = view.getByTestId('goal-journal');
    const entries = journal.locator('[data-testid^="goal-journal-entry-"]');
    await expect(entries).toHaveCount(50);
    await journal.getByTestId('goal-journal-older').click();
    await expect(entries).toHaveCount(54);
    await expect(journal.getByTestId('goal-journal-end')).toBeVisible();
    expect(journalBefore).toEqual([null, journalCursor]);

    await journal.getByTestId('goal-journal-filter-reports').click();
    await expect(entries).toHaveCount(11);
    await expect(journal.locator('[data-testid^="goal-journal-entry-"]:not([data-kind="team-lead-report"])')).toHaveCount(0);

    const team = view.getByTestId('goal-team');
    await expect(team.getByTestId('goal-team-owner')).toHaveText('Ada Owner');
    await expect(team.getByTestId('goal-team-mode')).toContainText('Shadow');
    await expect(team.getByTestId('goal-team-cadence')).toHaveText('daily 08:00 and on goal events');

    const costs = view.getByTestId('goal-costs');
    await expect(costs.getByTestId('goal-costs-spent')).toHaveText('At least 42.35 USD');
    await expect(costs.getByTestId('goal-costs-budget')).toHaveText('No budget set');
    await expect(costs.getByTestId('goal-costs-unpriced')).toContainText('3 entries have no price');

    expect(await view.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
    expect(await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth)).toBe(false);
    mkdirSync(resultDir, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await team.scrollIntoViewIfNeeded();
      await page.screenshot({ animations: 'disabled', fullPage: true, path: join(resultDir, `goal-page-u5-u7-${device}-${theme}.png`) });
      if (device === 'phone') {
        await journal.getByTestId('goal-journal-filter-all').scrollIntoViewIfNeeded();
        await page.screenshot({ animations: 'disabled', path: join(resultDir, `goal-page-u5-journal-${device}-${theme}.png`) });
      }
    }
    expect(pageErrors).toEqual([]);
  });
}

for (const [device, viewport] of [
  ['1440', { width: 1440, height: 900 }], ['390', { width: 390, height: 844 }],
] as const) {
  test(`goal page shows its document below the header at ${device} px`, async ({ page }) => {
    await page.setViewportSize(viewport);
    const pageErrors: string[] = [];
    page.on('pageerror', error => {
      // Playwright's own `serviceWorkers: 'block'` script throws inside every sandboxed frame.
      if (!error.message.includes("Failed to read the 'serviceWorker' property")) pageErrors.push(error.message);
    });
    await page.clock.setFixedTime(new Date(stamp));
    await mockStudio(page, 'owner', { pageDocument: true });

    await page.goto(`/#/goals/${project.id}/${goal.key}`, { waitUntil: 'domcontentloaded' });
    const view = page.getByTestId('goal-page');
    const document = view.getByTestId('goal-document');
    await expect(document.getByTestId('goal-document-title')).toHaveText(examplePage.title);
    await expect(document.getByRole('link', { name: 'Open document' }))
      .toHaveAttribute('href', `#/projects/${project.id}/workbenches/${examplePage.id}`);
    const report = document.frameLocator('[data-testid="dossier-report-frame"]');
    await expect(report.getByRole('heading', { name: examplePage.title })).toBeVisible();
    const header = (await view.getByTestId('goal-page-header').boundingBox())!;
    const box = (await document.boundingBox())!;
    expect(box.y).toBeGreaterThanOrEqual(header.y + header.height);
    expect(box.y).toBeLessThan((await view.getByTestId('goal-problems').boundingBox())!.y);

    expect(await view.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
    expect(await page.evaluate(() => window.document.documentElement.scrollWidth > window.document.documentElement.clientWidth)).toBe(false);
    expect(await report.locator('html').evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
    mkdirSync(resultDir, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await expect(report.getByRole('heading', { name: examplePage.title })).toBeVisible();
      await view.getByTestId('goal-page-header').scrollIntoViewIfNeeded();
      await page.screenshot({ animations: 'disabled', path: join(resultDir, `goal-document-${device}-${theme}.png`) });
      await document.scrollIntoViewIfNeeded();
      await document.screenshot({ animations: 'disabled', path: join(resultDir, `goal-document-panel-${device}-${theme}.png`) });
    }
    await document.getByTestId('goal-document-open').click();
    // The shell writes the project's slug into the address once the document is open.
    await expect(page).toHaveURL(new RegExp(`#/projects/[^/]+/workbenches/${examplePage.id}$`));
    expect(pageErrors).toEqual([]);
  });
}

for (const [device, viewport] of [
  ['1440', { width: 1440, height: 900 }], ['390', { width: 390, height: 844 }],
] as const) {
  test(`the Owner answers the decisions of the goal at ${device} px with the keyboard only`, async ({ page }, testInfo) => {
    await page.setViewportSize(viewport);
    await page.clock.setFixedTime(new Date(stamp));
    const confirms: NonNullable<MockOptions['confirms']> = [];
    await mockStudio(page, 'owner', { decisions: true, confirms });
    await page.goto(`/#/goals/${project.id}/${goal.key}`, { waitUntil: 'domcontentloaded' });
    const view = page.getByTestId('goal-page');
    const rail = view.getByTestId('goal-decisions');
    const row = (id: string) => rail.locator(`[data-question-id="${id}"]`);
    const rows = rail.getByTestId('dossier-rail-item');
    const report = view.frameLocator('[data-testid="dossier-report-frame"]');
    await expect(rows).toHaveCount(3);
    const header = (await view.getByTestId('goal-page-header').boundingBox())!;
    const box = (await rail.boundingBox())!;
    expect(box.y - header.y - header.height).toBeLessThan(40);
    expect(box.y + box.height).toBeLessThanOrEqual((await view.getByTestId('goal-document').boundingBox())!.y);
    expect(await rows.evaluateAll(items => items.map(item => (item as HTMLElement).dataset['questionId']))).toEqual(['window', 'old-server', 'backup']);

    // The document marks the rail at once.
    await report.locator('[data-option-id="weekday"] input').check();
    await expect(row('window')).toHaveAttribute('data-status', 'marked');
    await expect(rail.getByTestId('dossier-rail-confirm-all')).toHaveCount(0);

    // From here on only the keyboard: the comment, the next question, then both answers together.
    await view.getByTestId('goal-page-title').click();
    await row('window').locator('input:checked').focus();
    await page.keyboard.press('Tab');
    const comment = row('window').getByTestId('dossier-rail-note');
    await expect(comment).toBeFocused();
    await expect(comment).toHaveAttribute('rows', '4');
    const fourRows = (await comment.boundingBox())!.height;
    expect(fourRows).toBeGreaterThan(80);
    await page.keyboard.type('A weekday evening has fewer readers.');
    for (const line of ['Tell the readers one week before.', 'Then:', '1. Make a backup.', '2. Move the smallest wiki first.', '3. Read ten pages in each wiki.',
      '4. Move the other wikis.', '5. Keep the old address for a month.']) {
      await page.keyboard.press('Enter');
      await page.keyboard.type(line);
    }
    await expect(comment).toHaveValue(/^A weekday evening has fewer readers\.\nTell the readers one week before\.\nThen:/);
    await expect(comment).toHaveAttribute('rows', '8');
    expect((await comment.boundingBox())!.height).toBeGreaterThan(fourRows * 1.7);
    await page.keyboard.press('Tab');
    await expect(row('window').getByTestId('dossier-rail-confirm')).toBeFocused();
    await page.keyboard.press('Tab');
    await page.keyboard.press('Tab');
    await expect(row('old-server').locator('[data-option-id="keep"] input')).toBeFocused();
    await expect(row('old-server')).toHaveAttribute('data-status', 'open');
    await page.keyboard.press('Space');
    await expect(row('old-server')).toHaveAttribute('data-status', 'marked');
    await page.keyboard.press('ArrowDown');
    await expect(report.locator('[data-option-id="stop"] input')).toBeChecked();
    await expect(rail.getByTestId('dossier-rail-confirm-all')).toHaveText('Confirm 2 answers');

    expect(await view.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
    mkdirSync(resultDir, { recursive: true });
    // Tall enough to show the whole rail in one picture.
    await page.setViewportSize({ ...viewport, height: 1500 });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await rail.screenshot({ animations: 'disabled', path: join(resultDir, `goal-decisions-open-${device}-${theme}.png`) });
      await checkAccessibility(page, testInfo, `goal-decisions-open-${device}-${theme}`, '[data-testid="goal-decisions"]');
    }

    await rail.getByTestId('dossier-rail-confirm-all').focus();
    await page.keyboard.press('Enter');
    await expect(rail.getByTestId('dossier-rail-progress')).toContainText('3 of 3 confirmed');
    expect(confirms[0].actor).toBe('Studio owner');
    expect(confirms[0].responses.map(response => [response.decisionId, response.selectedOptionIds[0]]))
      .toEqual([['backup', 'nightly'], ['window', 'weekday'], ['old-server', 'stop']]);
    await expect(row('window').getByTestId('dossier-rail-choice')).toHaveText('On a weekday evening');
    await expect(row('window').getByTestId('dossier-rail-comment')).toContainText('Studio owner');

    // A paragraph more; the earlier text has no field.
    await row('backup').getByTestId('dossier-rail-add').focus();
    await page.keyboard.press('Enter');
    await expect(row('backup').getByTestId('dossier-rail-add-text')).toBeFocused();
    await expect(row('backup').locator('textarea')).toHaveCount(1);
    await page.keyboard.type('Every hour once the shop is open.');
    await rail.screenshot({ animations: 'disabled', path: join(resultDir, `goal-decisions-add-${device}-dark.png`) });
    await page.keyboard.press('Tab');
    await page.keyboard.press('Enter');
    await expect(row('backup').getByTestId('dossier-rail-comment')).toHaveCount(2);
    await expect(row('backup').getByTestId('dossier-rail-add')).toBeFocused();
    expect(confirms[1].responses[0].comment).toBe('One day of edits is a loss we can explain.\n\nEvery hour once the shop is open.');

    // A confirmed answer can change; it waits as marked, and the focus stays on the choice.
    await row('backup').getByTestId('dossier-rail-toggle').focus();
    await page.keyboard.press('Enter');
    await page.keyboard.press('Tab');
    await page.keyboard.press('ArrowDown');
    await expect(row('backup')).toHaveAttribute('data-status', 'marked');
    await expect(row('backup').locator('[data-option-id="hourly"] input')).toBeFocused();
    await page.keyboard.press('ArrowUp');
    await expect(row('backup')).toHaveAttribute('data-status', 'confirmed');
    await page.keyboard.press('Shift+Tab');
    await page.keyboard.press('Enter');

    expect(await view.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
    expect(await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth)).toBe(false);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await rail.screenshot({ animations: 'disabled', path: join(resultDir, `goal-decisions-confirmed-${device}-${theme}.png`) });
    }
    await page.setViewportSize(viewport);
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await view.getByTestId('goal-page-header').scrollIntoViewIfNeeded();
      await page.screenshot({ animations: 'disabled', path: join(resultDir, `goal-decisions-page-${device}-${theme}.png`) });
      await checkAccessibility(page, testInfo, `goal-decisions-confirmed-${device}-${theme}`, '[data-testid="goal-decisions"]');
    }
  });

  test(`a person who may not decide reads the decisions at ${device} px`, async ({ page }, testInfo) => {
    await page.setViewportSize(viewport);
    await page.clock.setFixedTime(new Date(stamp));
    // The server keeps a networked viewer away from goals altogether; the public demo reads them.
    await mockStudio(page, 'operator', { decisions: true, demo: true });
    await page.goto(`/#/goals/${project.id}/${goal.key}`, { waitUntil: 'domcontentloaded' });
    const rail = page.getByTestId('goal-decisions');
    await expect(rail.getByTestId('dossier-rail-item')).toHaveCount(3);
    await expect(rail.locator('button, input, textarea')).toHaveCount(0);
    await expect(rail.locator('[data-question-id="backup"]').getByTestId('dossier-rail-comment')).toContainText('One day of edits');
    await expect(page.frameLocator('[data-testid="dossier-report-frame"]').locator('[data-option-id="weekend"] input')).toBeDisabled();
    expect(await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth)).toBe(false);
    mkdirSync(resultDir, { recursive: true });
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await rail.screenshot({ animations: 'disabled', path: join(resultDir, `goal-decisions-read-only-${device}-${theme}.png`) });
    }
    await checkAccessibility(page, testInfo, `goal-decisions-read-only-${device}`, '[data-testid="goal-decisions"]');
  });

  test(`an achieved goal says so and the Owner brings it back at ${device} px`, async ({ page }) => {
    await page.setViewportSize(viewport);
    const pageErrors: string[] = [];
    const moves: unknown[] = [];
    page.on('pageerror', error => pageErrors.push(error.message));
    await page.clock.setFixedTime(new Date(stamp));
    await mockStudio(page, 'owner', { achieved: true, moves });
    await page.goto(`/#/goals/${project.id}/${goal.key}`, { waitUntil: 'domcontentloaded' });
    const view = page.getByTestId('goal-page');
    await expect(view.getByTestId('goal-page-archived')).toHaveText('Achieved on 19 Jan 2027. All milestones are reached.');
    const shoot = async (name: string) => {
      expect(await view.evaluate(element => element.scrollWidth > element.clientWidth)).toBe(false);
      expect(await page.evaluate(() => document.documentElement.scrollWidth > document.documentElement.clientWidth)).toBe(false);
      mkdirSync(resultDir, { recursive: true });
      for (const theme of ['light', 'dark'] as const) {
        await setTheme(page, theme);
        await page.screenshot({ animations: 'disabled', path: join(resultDir, `${name}-${device}-${theme}.png`) });
      }
    };
    await shoot('goal-achieved');
    const sentence = await view.getByTestId('goal-page-archived').boundingBox();
    await view.getByRole('button', { name: 'Bring back' }).click();
    // Opening the form leaves the sentence in its place.
    expect(await view.getByTestId('goal-page-archived').boundingBox()).toMatchObject({ x: sentence!.x, y: sentence!.y });
    await shoot('goal-bring-back');
    await view.getByTestId('goal-page-move-reason').fill('One site still runs on the old server.');
    await view.getByTestId('goal-page-move-submit').click();
    await expect(view.getByTestId('goal-page-lifecycle')).toContainText('Active');
    await expect(view.getByTestId('goal-page-archived')).toHaveCount(0);
    await expect(view.getByTestId('goal-page-pause-toggle')).toBeVisible();
    expect(moves).toEqual([{ to: 'active', reason: 'One site still runs on the old server.', expectedRevision: goal.revision }]);
    expect(pageErrors).toEqual([]);
  });
}

test('the costs area says the cost account is not available yet on 404', async ({ page }) => {
  const pageErrors: string[] = [];
  page.on('pageerror', error => pageErrors.push(error.message));
  await mockStudio(page, 'owner', { costAccount: false });
  await page.goto(`/#/goals/${project.id}/${goal.key}`, { waitUntil: 'domcontentloaded' });
  const costs = page.getByTestId('goal-costs');
  await expect(costs.getByTestId('goal-costs-unavailable')).toHaveText('Cost account not available yet');
  await expect(costs.getByTestId('goal-costs-spent')).toHaveCount(0);
  mkdirSync(resultDir, { recursive: true });
  await costs.screenshot({ animations: 'disabled', path: join(resultDir, 'goal-page-costs-not-available-desktop-light.png') });
  expect(pageErrors).toEqual([]);
});

test('the Owner pauses a goal with a reason and resume date', async ({ page }) => {
  const moves: unknown[] = [];
  await mockStudio(page, 'owner', { moves });
  await page.goto(`/#/goals/${project.id}/${goal.key}`, { waitUntil: 'domcontentloaded' });
  const view = page.getByTestId('goal-page');
  await view.getByTestId('goal-page-pause-toggle').click();
  await view.getByTestId('goal-page-move-reason').fill('Hosting budget is spent this month.');
  await view.getByTestId('goal-page-move-until').fill('2099-02-01');
  await view.getByTestId('goal-page-move-submit').click();
  await expect(view.getByTestId('goal-page-lifecycle')).toContainText('Paused');
  await expect(view.getByTestId('goal-page-resume-toggle')).toBeVisible();
  expect(moves).toEqual([{ to: 'paused', reason: 'Hosting budget is spent this month.', pausedUntil: '2099-02-01', expectedRevision: 'r7' }]);
});

test('a card row opens the card', async ({ page }) => {
  await mockStudio(page, 'owner');
  await page.goto(`/#/goals/${project.id}/${goal.key}`, { waitUntil: 'domcontentloaded' });
  const row = page.getByTestId('goal-card-MEMO-44');
  await expect(row).toHaveAttribute('href', '#/tasks/MEMO-44');
  await row.click();
  await expect(page).toHaveURL(/#\/tasks\/MEMO-44/);
});

test('the Goals page selection panel shows the open hard-limit escalation', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await mockStudio(page, 'owner');
  await page.goto(`/#/workspace/team/goals:${project.id}`, { waitUntil: 'domcontentloaded' });
  const escalations = page.locator('#goal-detail').getByTestId('goal-escalations');
  await expect(escalations.getByTestId('goal-escalation-DEC-MEMO-8')).toContainText('Skip the restore drill to meet M2?');
  await expect(escalations.getByTestId('goal-escalation-recommended-DEC-MEMO-8')).toContainText('Hold the hard limit');
  mkdirSync(resultDir, { recursive: true });
  for (const theme of ['light', 'dark'] as const) {
    await setTheme(page, theme);
    await page.screenshot({ animations: 'disabled', path: join(resultDir, `goals-list-escalation-${theme}.png`) });
  }
});

test('an operator sees no Pause and reaches the page from the Goals list', async ({ page }) => {
  await mockStudio(page, 'operator');
  await page.goto(`/#/workspace/team/goals:${project.id}`, { waitUntil: 'domcontentloaded' });
  await page.getByTestId(`goal-page-link-${goal.key}`).click();
  await expect(page).toHaveURL(new RegExp(`#/goals/${project.id}/${goal.key}$`));
  const view = page.getByTestId('goal-page');
  await expect(view.getByTestId('goal-page-title')).toHaveText('MemoWikis migration');
  await expect(view.getByTestId('goal-page-pause')).toHaveCount(0);
});

// AGT-5557: what became of every answer. The Dossier reader has its own test in concept-accept-refusal.spec.ts.
// PICTURE_STAGE=before takes the pictures of a build without the feature and checks nothing else.
const pictureStage = process.env['PICTURE_STAGE'] === 'before' ? 'before' : 'after';
for (const [device, viewport] of [
  ['1440', { width: 1440, height: 900 }], ['390', { width: 390, height: 844 }],
] as const) {
  test(`every answer shows how far its cards are at ${device} px`, async ({ page }, testInfo) => {
    await page.setViewportSize(viewport);
    await page.clock.setFixedTime(new Date(stamp));
    await mockStudio(page, 'owner', { progress: true });
    const pictures = join(resultDir, 'decision-progress');
    mkdirSync(pictures, { recursive: true });
    const fits = async () => expect(await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)).toBeLessThanOrEqual(0);

    await page.goto(`/#/goals/${project.id}/${goal.key}`, { waitUntil: 'domcontentloaded' });
    const area = page.getByTestId('goal-decisions');
    await expect(area.getByTestId('dossier-rail-item')).toHaveCount(5);
    if (pictureStage === 'after') {
      await expect(area.getByTestId('goal-decision-counts')).toHaveText('4 decided, 1 in work, 1 live');
      const step = (id: string) => area.locator(`[data-question-id="${id}"]`).getByTestId('decision-progress-step');
      await expect(step('readers')).toHaveText('Step 1 of 4: Decided');
      await expect(step('window')).toHaveText('Step 2 of 4: In work');
      await expect(step('backup')).toHaveText('Step 3 of 4: Checked');
      await expect(step('address')).toHaveText('Step 4 of 4: Live');
      await expect(step('old-server')).toHaveCount(0);
      await expect(area.getByTestId('decision-progress-no-card')).toHaveText('No card yet. Harper plans it.');
      const window = area.locator('[data-question-id="window"]');
      await expect(window.getByTestId('decision-progress-held')).toContainText('MEMO-42 Verify the backup restore on Stage: The backup disk of Stage is full.');
      const toggle = window.getByTestId('decision-progress-toggle');
      await toggle.focus();
      await page.keyboard.press('Enter');
      await expect(toggle).toHaveAttribute('aria-expanded', 'true');
      await expect(window.getByTestId('decision-progress-card')).toHaveCount(2);
      await expect(window.getByTestId('decision-progress-card').first().getByRole('link')).toHaveAttribute('href', '#/tasks/MEMO-42');
      await toggle.blur();
    }
    // Tall enough to show every answer in one picture.
    await page.setViewportSize({ ...viewport, height: 2000 });
    await fits();
    for (const theme of ['light', 'dark'] as const) {
      await setTheme(page, theme);
      await area.screenshot({ animations: 'disabled', path: join(pictures, `goal-${pictureStage}-${device}-${theme}.png`) });
      if (pictureStage === 'after') await checkAccessibility(page, testInfo, `decision-progress-${device}-${theme}`, '[data-testid="goal-decisions"]');
    }
  });
}
