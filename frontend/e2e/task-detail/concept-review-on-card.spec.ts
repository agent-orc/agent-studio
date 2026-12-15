import { expect, test, type Page } from '@playwright/test';
import { mkdirSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { api } from '../helpers/api';
import { PROJECT, openCard, plantConcept, servePrototypes, type Planted } from '../helpers/concept-card';
import { getJob } from '../helpers/jobs';
import { setTheme, type Theme } from '../helpers/theme';

// AGT-5018 (owner decisions E3, E4): a finished concept card is reviewed on the card.
// It waits in Human review under Concept review on the decision desk, its workbench
// decisions are decided as blocks, paragraph comments become one follow-up round,
// and approval creates its implementation cards once and accepts the card. The spec
// runs on the isolated demo stack with a real backend; no route is mocked.
const RESULTS = resolve(process.env['JOB_RESULTS_DIR'] ?? resolve(__dirname, '..', '..', '..', 'results', 'AGT-5018'));
const VIEWPORTS = [{ width: 1440, height: 900 }, { width: 390, height: 844 }] as const;
const THEMES: Theme[] = ['light', 'dark'];

test.use({ reducedMotion: 'reduce', video: 'off', trace: 'off' });
test.setTimeout(300_000);

test.beforeEach(() => {
  test.skip(process.env['PW_PREBUILT'] !== '1' || process.env['PW_E2E_PROFILE'] !== 'demo',
    'Runs on the isolated demo stack: npm run e2e with PW_E2E_PROFILE=demo.');
  mkdirSync(RESULTS, { recursive: true });
});

test('a concept card is decided, approved once and creates its cards on the card', async ({ page }) => {
  const concept = await plantConcept('approve');
  await page.setViewportSize(VIEWPORTS[0]);
  await openCard(page, concept, 'light');

  // The card waits in Human review, opens on its Concept tab and lists the decisions as blocks.
  const tab = page.getByTestId('concept-review-tab');
  await expect(tab).toBeVisible({ timeout: 30_000 });
  await expect(page.getByTestId('prompt-tab-concept')).toHaveAttribute('aria-selected', 'true');
  await expect(tab.getByTestId('concept-review-state')).toContainText('Waits for your concept review');
  const blocks = tab.getByTestId('concept-block');
  await expect(blocks).toHaveCount(2);
  await expect(blocks.first().getByTestId('concept-block-recommendation')).toContainText('monthly reporting cycle');
  await expect(tab.getByTestId('concept-review-approve')).toBeDisabled();
  expect((await getJob(concept.jobId, concept.watchPath)).state).toBe('5-human-review');

  // The decision desk lists it under Concept review, not under Escalated.
  await captureDesk(page, concept, 'light', VIEWPORTS[0]);
  await openCard(page, concept, 'light');

  // Decide both blocks: the recommendation, then a different option.
  await decide(page, 'window', null);
  await decide(page, 'proof', 'proof-none');
  await expect(tab.getByTestId('concept-review-summary')).toContainText('2 of 2');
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
  await expect(tab.getByTestId('concept-review-approved')).toBeVisible({ timeout: 30_000 });
  await capture(page, 'concept-review-approved-light-1440');
  await expect(approve).toHaveCount(0);

  const after = await getJob(concept.jobId, concept.watchPath);
  expect(after.state).toBe('6-completed');
  const plan = await api<{ promoted?: { taskKey?: string | null; jobId: string }[] }>(
    `/api/tasks/${encodeURIComponent(concept.jobId)}/promote-concept?watchPath=${encodeURIComponent(concept.watchPath)}`);
  expect(plan.promoted ?? []).toHaveLength(1);
  const cardKey = plan.promoted![0].taskKey ?? plan.promoted![0].jobId;
  await expect(tab.getByTestId('concept-review-approved')).toContainText(cardKey);

  // A second approval creates nothing: promotion answers with the same card.
  const again = await api<{ created: { taskKey?: string | null; jobId: string }[] }>(
    `/api/tasks/${encodeURIComponent(concept.jobId)}/promote-concept?watchPath=${encodeURIComponent(concept.watchPath)}`,
    { method: 'POST', body: JSON.stringify({ itemIndexes: [] }) });
  expect(again.created.map(card => card.taskKey ?? card.jobId)).toEqual([cardKey]);
  expect((await boardTitles()).filter(title => title === 'Store the export retention window')).toHaveLength(1);
});

test('paragraph comments go out as one concept follow-up round', async ({ page }) => {
  const concept = await plantConcept('comments');
  await page.setViewportSize(VIEWPORTS[0]);
  await openCard(page, concept, 'light');
  const tab = page.getByTestId('concept-review-tab');
  await expect(tab).toBeVisible({ timeout: 30_000 });

  const paragraphs = tab.getByTestId('concept-paragraph');
  const comments = [
    { index: 0, text: 'Name the data classes an export contains.' },
    { index: 2, text: 'Say who receives the deletion receipt.' },
  ];
  const quoted: string[] = [];
  for (const comment of comments) {
    const paragraph = paragraphs.nth(comment.index);
    quoted.push((await paragraph.locator('p').first().innerText()).trim());
    await paragraph.getByTestId('concept-paragraph-comment-open').click();
    await paragraph.getByTestId('concept-paragraph-comment-input').fill(comment.text);
    await paragraph.getByTestId('concept-paragraph-comment-done').click();
  }
  await expect(tab.getByTestId('concept-paragraph-comment')).toHaveCount(2);
  await capture(page, 'concept-review-comments-light-1440');

  // One continue round in concept mode whose prompt quotes each comment with its paragraph.
  const sent = page.waitForRequest(request => request.url().includes('/continue') && request.method() === 'POST');
  const answered = page.waitForResponse(response => response.url().includes('/continue')
    && response.request().method() === 'POST', { timeout: 60_000 });
  await tab.getByTestId('concept-review-send-comments').click();
  const body = (await sent).postDataJSON() as { prompt: string; modeOverride?: string };
  const answer = await answered;
  expect(answer.status(), await answer.text()).toBeLessThan(300);
  expect(body.modeOverride).toBe('concept');
  comments.forEach((comment, index) => {
    expect(body.prompt).toContain(`> ${quoted[index]}`);
    expect(body.prompt).toContain(`Comment: ${comment.text}`);
  });
  expect(body.prompt).toContain(`on top of the current delivery at \`docs/${concept.slug}/index.html\``);
  await expect(tab.getByTestId('concept-paragraph-comment')).toHaveCount(0, { timeout: 30_000 });
});

test('the concept review in light and dark at 1440 and 390 px beside the prototype', async ({ page }) => {
  const concept = await plantConcept('captures');
  const prototype = await servePrototypes();
  try {
    for (const theme of THEMES) {
      for (const viewport of VIEWPORTS) {
        await page.setViewportSize(viewport);
        await openCard(page, concept, theme);
        const tab = page.getByTestId('concept-review-tab');
        await expect(tab.getByTestId('concept-block')).toHaveCount(2, { timeout: 30_000 });
        await expectInsideViewport(page, tab, viewport.width);
        await capture(page, `concept-review-tab-${theme}-${viewport.width}`, true);
        await captureDesk(page, concept, theme, viewport);
        await capturePrototype(page, prototype.url, theme, viewport.width);
      }
    }
  } finally {
    await new Promise<void>(done => prototype.server.close(() => done()));
  }
});

async function decide(page: Page, blockId: string, optionId: string | null): Promise<void> {
  const block = page.locator(`[data-testid="concept-block"][data-block-id="${blockId}"]`);
  if (optionId) await block.locator(`[data-option-id="${optionId}"] input`).check();
  const confirmed = page.waitForResponse(response => response.url().includes('/decisions/confirm'), { timeout: 60_000 });
  await block.getByTestId('concept-block-decide').click();
  const answer = await confirmed;
  expect(answer.status(), await answer.text()).toBe(200);
  await expect(block).toHaveAttribute('data-decided', 'true', { timeout: 30_000 });
  await expect(block.getByTestId('concept-block-decision')).toContainText('decided by Owner');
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
