import { expect, test, type Page } from '@playwright/test';
import { mkdirSync, readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { api } from '../helpers/api';
import { PROJECT, openCard, plantConcept, servePrototypes, type Planted } from '../helpers/concept-card';
import { createJob, getJob } from '../helpers/jobs';
import { setTheme, type Theme } from '../helpers/theme';

// AGT-5018 (owner decisions E3, E4) and UI-1 (UI-D1 to UI-D3): a finished concept card
// is reviewed on the card in the full-width Report and Decisions workspace. It waits in
// Human review under Concept review on the decision desk; a pick in the report shows in
// the decision rail and the other way round, stays marked until it is confirmed, section
// comments become one follow-up round, and approval creates its implementation cards once
// and accepts the card. The spec runs on the isolated demo stack with a real backend; no
// route is mocked.
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', '..', 'results', 'UI-1'));
const VIEWPORTS = [{ width: 1440, height: 900 }, { width: 390, height: 844 }] as const;
const THEMES: Theme[] = ['light', 'dark'];

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(300_000);

test.beforeEach(() => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
});

test('report and rail share one decision state; confirmed decisions approve the concept once', async ({ page }) => {
  const errors = collectConsoleErrors(page);
  const concept = await plantConcept('approve');
  await page.setViewportSize(VIEWPORTS[0]);
  await openCard(page, concept, 'light');

  // The card waits in Human review and opens on the full-width workspace: the report beside the rail.
  const tab = page.getByTestId('concept-review-tab');
  await expect(tab).toBeVisible({ timeout: 30_000 });
  await expect(tab.getByTestId('concept-review-state')).toContainText('Waits for your concept review');
  const workspace = tab.getByTestId('dossier-report-workspace');
  await expect(workspace).toBeVisible();
  await expect(tab.getByText('Delivered document')).toHaveCount(0);
  await expect(tab.getByTestId('concept-paragraph')).toHaveCount(0);
  await expectWorkspaceLayout(page, VIEWPORTS[0].width);
  const report = page.frameLocator('[data-testid="dossier-report-frame"]');
  await expect(report.locator('h1')).toHaveText('Export retention concept', { timeout: 30_000 });

  // Recommended is not confirmed: both recommendations are preselected, none is confirmed.
  const rows = tab.getByTestId('dossier-rail-item');
  await expect(rows).toHaveCount(2);
  await expect(rows.first().getByTestId('dossier-rail-recommendation')).toContainText('monthly reporting cycle');
  await expect(rows.nth(0)).toHaveAttribute('data-status', 'open');
  await expect(rows.nth(1)).toHaveAttribute('data-status', 'open');
  await expect(tab.getByTestId('concept-review-summary')).toContainText('0 of 2 decisions confirmed');
  await expect(tab.getByTestId('concept-review-approve')).toBeDisabled();
  expect((await getJob(concept.jobId, concept.watchPath)).state).toBe('5-human-review');

  // Report to rail: a pick in the report marks the rail row at once.
  const proofRow = tab.locator('[data-testid="dossier-rail-item"][data-question-id="proof"]');
  await report.locator('[data-option-id="proof-none"] input').check();
  await expect(proofRow).toHaveAttribute('data-status', 'marked');
  await expect(proofRow.locator('[data-option-id="proof-none"] input')).toBeChecked();
  await expect(workspace.getByTestId('dossier-decision-summary')).toContainText('1 marked');

  // Rail to report: a pick in the rail checks the report's control at once; back to the recommendation.
  const windowRow = tab.locator('[data-testid="dossier-rail-item"][data-question-id="window"]');
  await windowRow.locator('[data-option-id="window-7"] input').check();
  await expect(report.locator('[data-option-id="window-7"] input')).toBeChecked();
  await expect(windowRow).toHaveAttribute('data-status', 'marked');
  await capture(page, 'concept-review-marked-light-1440');
  await windowRow.locator('[data-option-id="window-30"] input').check();
  await expect(report.locator('[data-option-id="window-30"] input')).toBeChecked();
  // The chosen recommendation is an own answer now, still unconfirmed.
  await expect(windowRow).toHaveAttribute('data-status', 'marked');

  // The decision desk lists it under Concept review, not under Escalated.
  await captureDesk(page, concept, 'light', VIEWPORTS[0]);
  await openCard(page, concept, 'light');

  // The own pick survives the navigation; confirm both questions in the rail.
  await expect(proofRow).toHaveAttribute('data-status', 'marked');
  await confirm(page, 'window');
  await confirm(page, 'proof');
  await expect(tab.getByTestId('concept-review-summary')).toContainText('2 of 2 decisions confirmed');
  const recorded = await readWorkbench(concept.slug);
  expect(recorded.workbench.recordedResponses?.map(response => [response.decisionId, response.selectedOptionIds]))
    .toEqual([['window', ['window-30']], ['proof', ['proof-none']]]);
  await capture(page, 'concept-review-decided-light-1440');

  // Approve: the implementation card is created once and the card is accepted.
  const approve = tab.getByTestId('concept-review-approve');
  await expect(approve).toBeEnabled();
  const accepted = page.waitForResponse(response => response.url().includes('/human-review/accept'), { timeout: 60_000 });
  await approve.click();
  const answer = await accepted;
  expect(answer.status(), await answer.text()).toBe(200);
  await expect(tab.getByTestId('concept-review-state')).toHaveText('Approved', { timeout: 30_000 });
  await capture(page, 'concept-review-approved-light-1440');
  await expect(approve.and(page.getByRole('button', { disabled: false }))).toHaveCount(0);

  const after = await getJob(concept.jobId, concept.watchPath);
  expect(after.state).toBe('6-completed');
  const plan = await api<{ promoted?: { taskKey?: string | null; jobId: string }[] }>(
    `/api/tasks/${encodeURIComponent(concept.jobId)}/promote-concept?watchPath=${encodeURIComponent(concept.watchPath)}`);
  expect(plan.promoted ?? []).toHaveLength(1);
  const cardKey = plan.promoted![0].taskKey ?? plan.promoted![0].jobId;

  // A second approval creates nothing: promotion answers with the same card.
  const again = await api<{ created: { taskKey?: string | null; jobId: string }[] }>(
    `/api/tasks/${encodeURIComponent(concept.jobId)}/promote-concept?watchPath=${encodeURIComponent(concept.watchPath)}`,
    { method: 'POST', body: JSON.stringify({ itemIndexes: [] }) });
  expect(again.created.map(card => card.taskKey ?? card.jobId)).toEqual([cardKey]);
  expect((await boardTitles()).filter(title => title === 'Store the export retention window')).toHaveLength(1);
  expect(errors).toEqual([]);
});

test('an option names the cards it starts; confirming moves them to Ready and a changed answer takes them back', async ({ page }) => {
  const errors = collectConsoleErrors(page);
  const watchPath = (await api<{ name: string; path: string }[]>('/api/watch-paths')).find(item => item.name === PROJECT)!.path;
  const suffix = Date.now().toString(36);
  const plant = async (name: string, title: string, targetState: string) => {
    const { id } = await createJob({ id: `e2e-option-card-${name}-${suffix}`, title, watchPath, targetState,
      requiresIntegration: false, fixture: false, promptMarkdown: `# ${title}\n\nDeliver it with one test.` });
    const keyOf = async () => (await getJob(id, watchPath) as { key?: string | null }).key ?? null;
    await expect.poll(keyOf, { timeout: 30_000 }).not.toBeNull();
    return { id, key: (await keyOf())! };
  };
  const purge = await plant('purge', 'Purge exports after 30 days', '0-backlog');
  const receipt = await plant('receipt', 'Show the retention window in settings', '1-preparation');
  const short = await plant('short', 'Purge exports after 7 days', '0-backlog');
  const concept = await plantConcept('option-cards', {}, {
    'window-30': [purge.key, receipt.key, 'NONE-999999'], 'window-7': [short.key] });

  await page.setViewportSize(VIEWPORTS[0]);
  await openCard(page, concept, 'light');
  const row = page.locator('[data-testid="dossier-rail-item"][data-question-id="window"]');
  const starts = row.locator('[data-testid="dossier-rail-starts"][data-option-id="window-30"]');
  await expect(starts).toContainText(`Starts: ${purge.key} Purge exports after 30 days`);
  await expect(starts).toContainText('No such card');
  await expect(row.locator('[data-testid="dossier-rail-starts"][data-option-id="window-7"]')).toContainText(short.key);
  for (const theme of THEMES) for (const viewport of VIEWPORTS) {
    await page.setViewportSize(viewport);
    await setTheme(page, theme);
    await row.scrollIntoViewIfNeeded();
    await expectWorkspaceLayout(page, viewport.width);
    await capture(page, `option-cards-starts-${theme}-${viewport.width}`);
  }

  await page.setViewportSize(VIEWPORTS[0]);
  await row.getByTestId('dossier-rail-note').fill('Tell support before the first purge.');
  await confirm(page, 'window');
  const result = row.getByTestId('dossier-rail-card-result');
  await expect(result.locator('[data-status="started"]')).toHaveCount(2);
  await expect(result.locator('[data-status="refused"]')).toContainText('This project has no card with this key.');
  for (const card of [purge, receipt]) {
    const moved = await getJob(card.id, watchPath);
    expect(moved.state).toBe('2-ready');
    expect(readFileSync(join(moved.folderPath, 'prompt.md'), 'utf8')).toMatch(/## Owner decision[\s\S]*> Tell support before the first purge\./);
  }
  expect((await getJob(short.id, watchPath)).state).toBe('0-backlog');
  const captureResult = async (width: number) => {
    for (const theme of THEMES) {
      await setTheme(page, theme);
      await result.scrollIntoViewIfNeeded();
      await expectWorkspaceLayout(page, width);
      await capture(page, `option-cards-result-${theme}-${width}`);
    }
  };
  await captureResult(VIEWPORTS[0].width);

  // The phone layout mounts its own rail. A changed answer there takes back the waiting cards.
  await page.setViewportSize(VIEWPORTS[1]);
  await row.getByTestId('dossier-rail-toggle').click();
  await row.locator('[data-testid="dossier-rail-option"][data-option-id="window-7"] input').check();
  await confirm(page, 'window');
  await expect(result.locator('[data-status="started"]')).toContainText(short.key);
  await expect(result.locator('[data-status="returned"]')).toHaveCount(2);
  for (const [card, lane] of [[short, '2-ready'], [purge, '1-preparation'], [receipt, '1-preparation']] as const)
    expect((await getJob(card.id, watchPath)).state).toBe(lane);
  await captureResult(VIEWPORTS[1].width);
  expect(errors).toEqual([]);
});

test('section comments go out as one concept follow-up round', async ({ page }) => {
  const concept = await plantConcept('comments');
  await page.setViewportSize(VIEWPORTS[0]);
  await openCard(page, concept, 'light');
  const tab = page.getByTestId('concept-review-tab');
  await expect(tab).toBeVisible({ timeout: 30_000 });

  await tab.getByTestId('dossier-rail-tab-comments').click();
  const comments = [
    { section: 'Alternatives', text: 'Name the data classes an export contains.' },
    { section: 'Evidence', text: 'Say who receives the deletion receipt.' },
  ];
  for (const comment of comments) {
    await tab.getByTestId('concept-comment-section').selectOption(comment.section);
    await tab.getByTestId('concept-comment-input').fill(comment.text);
    await tab.getByTestId('concept-comment-add').click();
  }
  await expect(tab.getByTestId('concept-comment')).toHaveCount(2);
  await capture(page, 'concept-review-comments-light-1440');

  // One continue round in concept mode whose prompt names each comment's section.
  const sent = page.waitForRequest(request => request.url().includes('/continue') && request.method() === 'POST');
  const answered = page.waitForResponse(response => response.url().includes('/continue')
    && response.request().method() === 'POST', { timeout: 60_000 });
  await tab.getByTestId('concept-review-send-comments').click();
  const body = (await sent).postDataJSON() as { prompt: string; modeOverride?: string };
  const answer = await answered;
  expect(answer.status(), await answer.text()).toBeLessThan(300);
  expect(body.modeOverride).toBe('concept');
  for (const comment of comments) expect(body.prompt).toContain(`Section: ${comment.section}\n\nComment: ${comment.text}`);
  expect(body.prompt).toContain(`on top of the current delivery at \`docs/${concept.slug}/index.html\``);
  await expect(tab.getByTestId('concept-comment')).toHaveCount(0, { timeout: 30_000 });
});

test('the workspace in light and dark at 1440 and 390 px, with reading mode, beside the prototype', async ({ page }) => {
  const errors = collectConsoleErrors(page);
  const concept = await plantConcept('captures');
  const prototype = await servePrototypes();
  try {
    for (const theme of THEMES) {
      for (const viewport of VIEWPORTS) {
        await page.setViewportSize(viewport);
        await openCard(page, concept, theme);
        const tab = page.getByTestId('concept-review-tab');
        await expect(tab.getByTestId('dossier-rail-item')).toHaveCount(2, { timeout: 30_000 });
        await expect(page.frameLocator('[data-testid="dossier-report-frame"]').locator('h1'))
          .toHaveText('Export retention concept', { timeout: 30_000 });
        await expectInsideViewport(page, tab, viewport.width);
        await expectWorkspaceLayout(page, viewport.width);
        await tab.getByTestId('dossier-report-workspace').scrollIntoViewIfNeeded();
        await capture(page, `concept-workspace-${theme}-${viewport.width}`);
        await capture(page, `concept-review-tab-${theme}-${viewport.width}`, true);

        // Reading mode gives the report the full width; the rail comes back on request.
        await tab.getByTestId('dossier-reading-mode').click();
        await expect(tab.getByTestId('dossier-workspace-rail')).toBeHidden();
        const reader = await tab.getByTestId('dossier-report-frame').boundingBox();
        const surface = await tab.getByTestId('dossier-report-workspace').boundingBox();
        expect(reader!.width).toBeGreaterThan(surface!.width - 4);
        await capture(page, `concept-workspace-reading-${theme}-${viewport.width}`);
        await tab.getByTestId('dossier-reading-mode').click();
        await expect(tab.getByTestId('dossier-workspace-rail')).toBeVisible();

        await captureDesk(page, concept, theme, viewport);
        await capturePrototype(page, prototype.url, theme, viewport.width);
      }
    }
  } finally {
    await new Promise<void>(done => prototype.server.close(() => done()));
  }
  expect(errors).toEqual([]);
});

/**
 * The Studio's own console and page errors. Left out: the prototype pages served
 * beside it, and the sandboxed Dossier frame (`about:srcdoc`), where the shared
 * isolation wrapper's blocked `<base>` and Playwright's own frame hooks report
 * the sandbox refusing storage and service workers. The Studio page is never sandboxed.
 */
function collectConsoleErrors(page: Page): string[] {
  const errors: string[] = [];
  const sandboxed = /sandboxed and lacks the 'allow-same-origin' flag/;
  page.on('console', message => {
    const url = message.location().url;
    if (message.type() === 'error' && !url.includes('prototype-inc2') && url !== 'about:srcdoc')
      errors.push(`${message.text()} @ ${url || 'unknown'}`);
  });
  page.on('pageerror', error => { if (!sandboxed.test(error.message)) errors.push(error.message); });
  return errors;
}

/**
 * UI-1 layout gate: no horizontal page scroll; at desktop width the report takes
 * about two thirds beside the rail and the workspace uses the page width, with no
 * empty column beside it; on a phone the rail follows below the report.
 */
async function expectWorkspaceLayout(page: Page, width: number): Promise<void> {
  expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
  const surface = (await page.getByTestId('dossier-report-workspace').boundingBox())!;
  const reader = (await page.getByTestId('dossier-report-frame').boundingBox())!;
  const rail = (await page.getByTestId('dossier-workspace-rail').boundingBox())!;
  if (width >= 1024) {
    const detail = (await page.getByTestId('detail-panes').boundingBox())!;
    expect(surface.width).toBeGreaterThan(detail.width * 0.9);
    expect(reader.width / surface.width).toBeGreaterThan(0.6);
    expect(reader.width / surface.width).toBeLessThan(0.75);
    expect(rail.x).toBeGreaterThanOrEqual(reader.x + reader.width - 1);
    expect(reader.height).toBeGreaterThan(560);
  } else {
    expect(rail.y).toBeGreaterThanOrEqual(reader.y + reader.height - 1);
  }
  // Nothing in the workspace is wider than the workspace itself (no clipped rail rows).
  expect(rail.x + rail.width).toBeLessThanOrEqual(surface.x + surface.width + 1);
  expect(surface.x + surface.width).toBeLessThanOrEqual(width + 1);
  expect(await page.getByTestId('dossier-decision-rail').evaluate(element => element.scrollWidth - element.clientWidth))
    .toBeLessThanOrEqual(0);
}

async function confirm(page: Page, questionId: string): Promise<void> {
  const row = page.locator(`[data-testid="dossier-rail-item"][data-question-id="${questionId}"]`);
  const confirmed = page.waitForResponse(response => response.url().includes('/decisions/confirm'), { timeout: 60_000 });
  await row.getByTestId('dossier-rail-confirm').click();
  const answer = await confirmed;
  expect(answer.status(), await answer.text()).toBe(200);
  await expect(row).toHaveAttribute('data-status', 'confirmed', { timeout: 30_000 });
  await expect(row.getByTestId('dossier-rail-choice')).toBeVisible();
}

async function captureDesk(page: Page, concept: Planted, theme: Theme,
  viewport: { width: number; height: number }): Promise<void> {
  await page.goto('/#/decision-desk');
  await setTheme(page, theme);
  // A phone lists the queue in one select; a wide view lists it as rows.
  const selector = page.getByTestId('decision-mobile-selector');
  if (viewport.width < 600) {
    await expect(selector.locator('option', { hasText: concept.title })).toHaveCount(1, { timeout: 60_000 });
    await selector.selectOption({ label: concept.title });
  } else {
    const row = page.getByTestId('decision-queue-row').filter({ hasText: concept.title });
    await expect(row).toBeVisible({ timeout: 60_000 });
    await expect(page.getByRole('region', { name: 'Human review', exact: true })
      .getByRole('heading', { name: /Concept review/ })).toBeVisible();
    await row.click();
  }
  await expect(page.getByText(new RegExp(`Concept review\\s*·\\s*${concept.key}`)).first()).toBeVisible({ timeout: 30_000 });
  const desk = await api<{ items: { cardKey: string | null; type: string; conceptReview?: boolean }[] }>(
    '/api/operator/attention');
  const item = desk.items.find(candidate => candidate.cardKey === concept.key);
  expect(item?.type).toBe('human-review.ready');
  expect(item?.conceptReview).toBe(true);
  expect(desk.items.some(candidate => candidate.cardKey === concept.key && candidate.type === 'escalation.opened')).toBe(false);
  await page.screenshot({ path: join(RESULTS, `concept-review-desk-${theme}-${viewport.width}.png`) });
}

async function capturePrototype(page: Page, base: string, theme: Theme, width: number): Promise<void> {
  await page.goto(`${base}/prototype-inc2/index.html#tasks/AGT-5017`);
  await expect(page.locator('[data-cw-stage="concept-todo"]')).toBeVisible({ timeout: 30_000 });
  await page.locator('[data-cw-stage="concept-todo"]').click();
  if (theme === 'dark') await page.locator('#themeToggleBtn').click();
  await expect(page.locator('html')).toHaveAttribute('data-theme', theme);
  await page.screenshot({ path: join(RESULTS, `prototype-inc2-concept-review-${theme}-${width}.png`), fullPage: false });

  // The prototype's calm concept TODO column is the counterpart of the desk's Concept review group.
  await page.goto(`${base}/prototype-inc2/index.html#overview`);
  const inbox = page.locator('.todo-inbox-grid');
  await expect(inbox).toBeVisible({ timeout: 30_000 });
  await inbox.scrollIntoViewIfNeeded();
  await page.screenshot({ path: join(RESULTS, `prototype-inc2-concept-todo-${theme}-${width}.png`), fullPage: false });
}

async function expectInsideViewport(page: Page, locator: ReturnType<Page['getByTestId']>, width: number): Promise<void> {
  const box = await locator.boundingBox();
  expect(box).not.toBeNull();
  expect(box!.x).toBeGreaterThanOrEqual(0);
  expect(box!.x + box!.width).toBeLessThanOrEqual(width + 1);
}

async function capture(page: Page, name: string, fullPage = false): Promise<void> {
  await page.screenshot({ path: join(RESULTS, `${name}.png`), fullPage });
}

async function readWorkbench(slug: string): Promise<{ workbench: { recordedResponses?: { decisionId: string; selectedOptionIds: string[] }[] } }> {
  return api(`/api/projects/${encodeURIComponent(PROJECT)}/workbenches/${encodeURIComponent(slug)}`);
}

async function boardTitles(): Promise<string[]> {
  const board = await api<Record<string, { title?: string | null }[] | unknown>>('/api/v1/studio/board');
  return Object.values(board).filter((lane): lane is { title?: string | null }[] => Array.isArray(lane))
    .flat().map(card => card.title ?? '');
}
