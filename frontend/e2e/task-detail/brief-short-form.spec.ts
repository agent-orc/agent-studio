import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { expect, test, type Page } from '@playwright/test';
import { fixtureMilestoneList } from '../../src/app/features/progress-story/testing/milestone-fixtures';
import { openPane } from '../helpers/task-panes';
import { setSettledTheme } from '../helpers/theme';

/**
 * AGT-5865: the Brief tab opens in the short form, and the full text is one click away. The spec
 * answers every API read itself. BRIEF_PICTURES=before takes the pictures of the view it replaces.
 */
const ID = 'short-brief-fixture';
const WATCH_PATH = '/tmp/short-brief-project';
const PROJECT = 'Reading room';
const STAGE = process.env['BRIEF_PICTURES'] === 'before' ? 'before' : 'after';

const BRIEF = `## Summary

Readers find their loans on one page.

## Goal

Readers see all their loans on one page. They can extend a loan without calling the desk.

## Why

The desk answered 214 calls about due dates in November 2026. Most callers only wanted to know a date.

## Do

1. Add the page with every open loan, the earliest due date first.
   - Show title, due date and branch.
   - Mark a loan that is overdue:
     - with a word
     - with a symbol
2. Add a button that extends a loan by 14 days.
3. Write the reason next to a loan that cannot be extended.
4. Store each extension in \`loans.json\`:

\`\`\`json
{ "loan": "L-204", "extendedUntil": "2027-01-18" }
\`\`\`

## Not in this card

- Reminders by mail: AGT-9102.
- Fees for late returns. No card is planned.

## Acceptance

| Case | Expected result |
| --- | --- |
| A reader with three loans | three rows, the earliest due date first |
| A loan reserved by someone else | no button, and the reason in words |
| A phone with 390 pixels | the page has no horizontal scroll |
| An extended loan | the new date after a reload |
`;

const SHORT = {
  goal: 'Readers see all their loans on one page. They can extend a loan without calling the desk.',
  built: [
    'A page with every open loan, the earliest due date first',
    'A clear mark on loans that are overdue',
    'A button that extends a loan by 14 days',
    'The reason next to a loan that cannot be extended',
  ],
  accepted: [
    'Three loans show as three rows, the earliest due date first',
    'A reserved loan has no button and says why',
    'The page fits on a phone without horizontal scroll',
    'An extended loan keeps its new date after a reload',
  ],
  leftOut: [
    { line: 'Reminders by mail', key: 'AGT-9102' },
    { line: 'Fees for late returns', key: null },
  ],
  briefHash: 'fixture', language: 'English', source: 'model', writtenAt: '2026-12-28T00:12:00Z',
};

const ORDERS = [
  { id: 'prompt-history-1', at: '2026-12-28T04:33:00Z', actor: 'operator', reason: 'Task extended', source: 'prompt-history',
    runIndex: null, markdown: 'Show the branch in the **first** column on phones.\n\n- Keep the order of the rows.' },
  { id: 'run-followup-3', at: '2026-12-29T09:05:00Z', actor: 'operator', reason: 'continue follow-up', source: 'run-log',
    runIndex: 3, markdown: 'Use the word "extend" on the button.' },
  { id: 'orchestrator-history-1', at: '2026-12-29T10:00:00Z', actor: 'system', reason: 'review-gap', source: 'orchestrator-history',
    runIndex: null, markdown: 'Add the missing screenshot.' },
];

const READY = { brief: SHORT, changed: false, waiting: false, canRequest: false, gaveUp: false };

const GAPS = {
  status: 'findings', checkedAt: '2026-12-28T00:09:00Z', model: 'claude-opus-5-5', thinkingLevel: 'medium',
  guideVersion: '1.0.0', costUsd: 0.0214,
  findings: [
    { item: '3', quote: 'Write the reason next to a loan that cannot be extended.',
      proposal: 'Name the possible reasons in Do, for example "reserved by someone else" or "extended twice already".' },
    { item: '5', quote: 'An extended loan | the new date after a reload',
      proposal: 'Say in Acceptance which date counts when the loan is already overdue.' },
  ],
};

interface Fixture { posts?: string[]; info?: Record<string, unknown>; brief?: string }

async function openCard(page: Page, answer: () => unknown = () => READY, { posts = [], info: changes, brief = BRIEF }: Fixture = {}): Promise<void> {
  const info = {
    id: ID, taskKey: `${WATCH_PATH}::${ID}`, key: 'AGT-9101', displayKey: 'AGT-9101',
    title: 'Readers see and extend their loans', state: '6-completed', watchPath: WATCH_PATH,
    projectName: PROJECT, agent: 'codex', order: 1, commits: [],
    briefCheck: { status: 'pass', checkedAt: '2026-12-28T00:09:00Z', model: 'claude-opus-5-5', findings: [] },
    ...changes,
  };
  const waits = info.state === '1-preparation';
  // A live connection, so a slow run does not show the offline banner in a picture.
  await page.route('**/hubs/v1/studio/negotiate**', route => route.fulfill({ json: {
    connectionId: 'brief', connectionToken: 'brief', negotiateVersion: 1,
    availableTransports: [{ transport: 'WebSockets', transferFormats: ['Text', 'Binary'] }],
  } }));
  await page.routeWebSocket('**/hubs/v1/studio**', socket => socket.onMessage(message => {
    if (message.toString().includes('"protocol":"json"')) socket.send('{}\u001e');
  }));
  await page.route('**/api/**', route => {
    // After a reload the page reads the card by the public key in its address.
    const pathname = decodeURIComponent(new URL(route.request().url()).pathname).replace('/tasks/AGT-9101', `/tasks/${ID}`);
    const json = (body: unknown) => route.fulfill({ json: body });
    if (pathname.endsWith(`/tasks/${ID}/short-brief`)) {
      if (route.request().method() === 'POST') posts.push(pathname);
      return json(answer());
    }
    if (pathname === '/api/v1/studio/auth/status') {
      return json({ profile: 'local', bootstrapRequired: false, authenticated: true,
        user: { id: 'owner', username: 'owner', role: 'owner', projects: [] } });
    }
    if (pathname === '/api/watch-paths') return json([{ name: PROJECT, path: WATCH_PATH, rootPath: WATCH_PATH }]);
    if (pathname === '/api/v1/studio/board') {
      return json({ backlog: [], preparation: waits ? [info] : [], ready: [], orchestratorPrep: [], progress: [], failedPickup: [],
        codeNotComplete: [], review: [], autoReview: [], humanReview: [], escalated: [], completed: waits ? [] : [info], archive: [] });
    }
    if (pathname.endsWith(`/tasks/${ID}`)) {
      return json({ info, promptMarkdown: brief, statusMarkdown: null, log: [], promptHistory: [],
        titleHistory: [], contextUsage: null, reviewEvidence: [], summaryState: null });
    }
    if (pathname.endsWith(`/tasks/${ID}/runs`)) return json({ runs: [], refinements: ORDERS });
    if (pathname.endsWith(`/tasks/${ID}/session-events`)) return json({ events: [], sessionChain: [] });
    if (pathname.endsWith(`/tasks/${ID}/pipeline`)) {
      return json({ pipeline: { id: 'fixture', displayName: 'Fixture', version: 1, pre: [], core: [], post: [], allSteps: [] },
        execution: null, cost: { steps: [], totalTokens: 0, totalCostUsd: 0 }, config: {} });
    }
    if (pathname.endsWith(`/tasks/${ID}/plan`)) return json({ hasPlan: false, items: [], unassignedSubActions: [] });
    if (pathname.endsWith(`/tasks/${ID}/agent-work-summary`)) return json({ calls: 0, toolCalls: 0, toolCounts: [], recovered: false });
    if (pathname === '/api/usage/cockpit') return json({ workspaceId: null, clis: [], cost: null });
    if (pathname === '/api/tasks/reference-status') return json({ items: [] });
    if (pathname.endsWith('/dossier-item-references')) return json({ projectName: PROJECT, prefixes: {}, dossiers: [] });
    if (pathname.endsWith('/milestones')) return json(fixtureMilestoneList([]));
    if (pathname.endsWith('/workbenches')) return json({ items: [] });
    if (pathname === '/api/tasks/archive') return json({ items: [], total: 0 });
    if (pathname === '/api/v1/studio/runner/status') return json({ projects: {} });
    if (pathname === '/api/environment') return json({ isDev: false, devTools: {} });
    return json([]);
  });
  await page.goto(`/?job=${ID}&watchPath=${encodeURIComponent(WATCH_PATH)}`);
  await openPane(page, 'brief');
}

/** How far the last table of the full text stays away from the inner left and right edge of its panel. */
async function tableGaps(page: Page): Promise<number[]> {
  return page.getByTestId('brief-section').nth(5).evaluate(panel => {
    const outer = panel.getBoundingClientRect();
    const table = panel.querySelector('table')!.getBoundingClientRect();
    return [table.left - outer.left - panel.clientLeft, outer.right - panel.clientLeft - table.right].map(gap => Math.round(Math.abs(gap)));
  });
}

async function picture(page: Page, view: string, width: number, theme: 'light' | 'dark'): Promise<void> {
  const folder = join(process.env['JOB_RESULTS_DIR'] ?? resolve('test-results'), view);
  mkdirSync(folder, { recursive: true });
  await setSettledTheme(page, theme);
  await page.evaluate(() => document.fonts.ready);
  await page.mouse.move(0, 0);
  await page.screenshot({ path: join(folder, `${STAGE}-${width}-${theme}.png`), animations: 'disabled' });
}

for (const [width, height, themes] of [[1440, 1100, ['light', 'dark']], [390, 1500, ['light', 'dark']]] as const) {
  test(`pictures of the brief at ${width}`, async ({ page }) => {
    await page.setViewportSize({ width, height });
    await openCard(page);
    await expect(page.getByTestId('detail-panes')).toContainText('Readers see all their loans on one page.');
    for (const theme of themes) await picture(page, 'brief', width, theme);
  });
}

test('the tab opens in Short, shows the full text on request and opens in Short again after a reload', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 1100 });
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  await openCard(page);
  const short = page.getByTestId('brief-form-short');
  const full = page.getByTestId('brief-form-full');
  await expect(short).toHaveAttribute('aria-pressed', 'true');
  await expect(page.getByTestId('brief-head')).toContainText('checked by Opus 5.5, 28 Dec,');
  await expect(page.getByTestId('short-brief-built').getByRole('listitem')).toHaveCount(4);
  await expect(page.getByTestId('short-brief-accepted').getByRole('listitem')).toHaveCount(4);
  await expect(page.getByTestId('short-brief-goal')).toContainText('2 further orders came after the start.');
  const built = (await page.getByTestId('short-brief-built').boundingBox())!;
  const accepted = (await page.getByTestId('short-brief-accepted').boundingBox())!;
  expect(accepted.y).toBe(built.y);
  await expect(page.getByTestId('pane-prompt')).toHaveCount(0);

  await full.click();
  const sections = page.getByTestId('brief-section');
  await expect(sections.getByRole('heading', { level: 2 })).toHaveText(['Summary', 'Goal', 'Why', 'Do', 'Not in this card', 'Acceptance']);
  const tasks = sections.nth(3);
  await expect(tasks.locator('ol > li > ul > li > ul > li')).toHaveText(['with a word', 'with a symbol']);
  await expect(tasks.locator('pre')).toContainText('extendedUntil');
  await expect(sections.nth(5).getByRole('row')).toHaveCount(5);
  await expect(page.getByTestId('brief-order')).toHaveCount(2);
  await expect(page.getByTestId('brief-order').first()).toContainText('Use the word "extend" on the button.');
  await expect(page.getByTestId('pane-prompt')).toBeVisible();
  const document = page.getByTestId('file-card-prompt.md');
  if (STAGE === 'after') {
    expect(await tableGaps(page)).toEqual([0, 0]);
    await expect(document).not.toContainText('Readers find their loans on one page.');
    await expect(document.getByTestId('file-card-prompt-edit')).toBeVisible();
  }
  for (const theme of ['light', 'dark'] as const) await picture(page, 'brief-full', 1440, theme);
  await sections.nth(5).evaluate(element => element.scrollIntoView());
  await picture(page, 'brief-full-end', 1440, 'light');
  await document.getByRole('button', { name: /^Toggle document/ }).click();
  await expect(document).toContainText('Readers find their loans on one page.');

  await page.reload();
  await openPane(page, 'brief');
  await expect(short).toHaveAttribute('aria-pressed', 'true');
  await expect(page.getByTestId('short-brief-goal')).toBeVisible();
  expect(errors).toEqual([]);
});

test('the full text fits on a phone and its table scrolls inside the panel', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 1500 });
  await openCard(page);
  const built = (await page.getByTestId('short-brief-built').boundingBox())!;
  const accepted = (await page.getByTestId('short-brief-accepted').boundingBox())!;
  expect(accepted.y).toBeGreaterThan(built.y + built.height);
  await page.getByTestId('brief-form-full').click();
  await expect(page.getByTestId('brief-section')).toHaveCount(6);
  const detail = page.getByTestId('detail-panes');
  expect(await detail.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
  await picture(page, 'brief-full', 390, 'light');
  await page.getByTestId('brief-section').nth(5).evaluate(element => element.scrollIntoView());
  if (STAGE === 'after') expect(await tableGaps(page)).toEqual([0, 0]);
  await picture(page, 'brief-full-end', 390, 'light');
});

test('a table wider than a phone scrolls inside its panel', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 1500 });
  const row = (cell: string) => `| ${Array.from({ length: 5 }, (_, index) => `${cell}${index}`).join(' | ')} |`;
  await openCard(page, () => ({ ...READY, brief: null }), {
    brief: `## Acceptance\n\n${row('Condition')}\n${row('---').replace(/\d/g, '')}\n${row('UninterruptedValue')}\n`,
  });
  const text = page.getByTestId('brief-section').locator('cac-markdown');
  expect(await text.evaluate(element => element.scrollWidth - element.clientWidth)).toBeGreaterThan(50);
  const detail = page.getByTestId('detail-panes');
  expect(await detail.evaluate(element => element.scrollWidth - element.clientWidth)).toBeLessThanOrEqual(1);
});

for (const [width, height, themes] of [[1440, 1100, ['light', 'dark']], [390, 1500, ['light']]] as const) {
  test(`a brief with gaps shows its findings and actions at ${width}`, async ({ page }) => {
    await page.setViewportSize({ width, height });
    await openCard(page, () => READY, { info: { state: '1-preparation', briefCheck: GAPS } });
    await expect(page.getByTestId('brief-check-state')).toContainText('Has gaps');
    await expect(page.getByTestId('brief-head')).toContainText('2 findings');
    await expect(page.getByTestId('brief-check-findings').getByRole('listitem')).toHaveCount(2);
    await expect(page.getByTestId('brief-check-run-anyway')).toBeVisible();
    for (const theme of themes) await picture(page, 'brief-gaps', width, theme);
  });
}

test('a finished card without a short version asks once and offers Short when it is ready', async ({ page }) => {
  const posts: string[] = [];
  const none = { ...READY, brief: null };
  let reads = 0;
  await openCard(page, () => posts.length === 0 ? { ...none, canRequest: true }
    : reads++ < 2 ? { ...none, waiting: true } : READY, { posts });
  await expect(page.getByTestId('brief-note')).toHaveText('The short version is being written.');
  await expect(page.getByTestId('brief-form-short')).toHaveCount(0);
  await expect(page.getByTestId('brief-section')).toHaveCount(6);
  await expect(page.getByTestId('brief-form-short')).toBeVisible({ timeout: 15_000 });
  await expect(page.getByTestId('brief-form-full')).toHaveAttribute('aria-pressed', 'true');
  expect(posts).toHaveLength(1);
});
